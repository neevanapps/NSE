using Microsoft.EntityFrameworkCore;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.MarketSummary;
using NiftySignal.PaperEngineV2.Frames;
using NiftySignal.PaperEngineV2.Runtime;
using NiftySignal.Persistence;
using NiftySignal.Tests.AdaptiveObserver;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>
/// Item 7.4 on a REAL PostgreSQL (disposable database on the scratch cluster, migrated by the shipped migrations): the Execution frame source reads the Top-5 futures sidecar of the right session and bars. The
/// completed bar's sidecar can be persisted AFTER the bar row (publication ordering): until it arrives the windows containing that bar are PARTIAL (never zero, never a vote on the earlier bars) and they recover
/// once the authoritative row exists. The Dashboard and the Execution runtime map a stored row to the same DepthBar. The historical 2026-12-04 session 76 / bar 320 incident cannot be established from the
/// evidence available here (no December 4 database or logs); these tests reproduce the mechanism, not the incident.
/// </summary>
[Collection("PostgresTradingTests")]
public class DepthSidecarPostgresTests
{
    static AdaptiveFuturesDepth5Row Depth(long session, int seq, double bid, double ask) => new()
    {
        SessionId = session, BarSeq = seq, MetricsVersion = FuturesDepth5Bar.MetricsVersion, BarSeconds = 30,
        Ofi5 = 10, GrossOfi5 = 100, BidNotionalEventSum = bid, AskNotionalEventSum = ask, ValidDepthEvents = 3, SnapshotEvents = 3,
    };

    static async Task SeedSessionsAsync(TempAdaptiveDatabase pg, int count)
    {
        await using var db = pg.Context();
        for (var i = 1; i <= count; i++)
            db.Sessions.Add(new AdaptiveSessionStateRow
            {
                TradeDate = new DateOnly(2026, 12, i), ModelVersion = AdaptiveFixedClockV1.ModelVersion, SourceBranch = "t", SourceCommitSha = "t", BuildUtc = DateTimeOffset.UtcNow, FutureToken = "FUT", FutureSymbol = "FUT",
                FutureExpiry = new DateOnly(2026, 12, 29), OpeningWindowStartUtc = DateTimeOffset.UtcNow, OpeningWindowEndUtc = DateTimeOffset.UtcNow, EstimatorName = "E", CreatedAtUtc = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        Assert.Equal(Enumerable.Range(1, count).Select(i => (long)i), await db.Sessions.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync());      // a fresh database: ids 1..n
    }

    static async Task<FuturesDepthRows> LoadAsync(TempAdaptiveDatabase pg, int endBar)
    {
        var session = new V2SessionInfo(1, FrameFixtures.Day, "adaptive-fixed13650-v1", "spot-atm-v1", FrameFixtures.Expiry, FrameFixtures.Listed(), new Dictionary<string, int>());
        var bar = new BarInput(1, FrameFixtures.Day, "adaptive-fixed13650-v1", "spot-atm-v1", endBar, FrameFixtures.End(endBar - 1), FrameFixtures.End(endBar), 1000 + endBar, 60, true, null);
        var source = new DbFrameInputSource(() => pg.Context(), () => new NiftySignalDbContext(new DbContextOptionsBuilder<NiftySignalDbContext>().UseInMemoryDatabase("src-" + pg.Name).Options));
        var (inputs, problem) = await source.LoadAsync(new V2BarNotice(session, bar, 26_000, []), default);
        Assert.Null(problem);
        return new FuturesDepthRows(inputs!.FuturesDepth!);
    }

    sealed record FuturesDepthRows(IReadOnlyList<FuturesDepthWindow> Windows)
    {
        public FuturesDepthWindow Window(string name) => Windows.Single(w => w.Window.Name == name);
    }

    [ScratchPgFact]
    public async Task ALateSidecar_IsUnavailableNotZero_NeverBorrowsEarlierBarsOrAnotherSession_AndRecoversWhenTheRowArrives()
    {
        await using var pg = await TempAdaptiveDatabase.CreateAsync("niftysignal_depth_test_");
        await pg.MigrateAsync();
        await SeedSessionsAsync(pg, 2);
        await using (var db = pg.Context())
        {
            for (var seq = 1; seq <= 10; seq++)
                db.FutureBars.Add(new AdaptiveFutureBarRow { SessionId = 1, BarSeq = seq, StartAvailableAtUtc = FrameFixtures.End(seq - 1), EndAvailableAtUtc = FrameFixtures.End(seq) });
            for (var seq = 1; seq <= 9; seq++) db.FuturesDepth5.Add(Depth(1, seq, 950, 50));            // the sidecar of bar 10 is NOT persisted yet; bars 1-9 are bullish (+0.9)
            db.FuturesDepth5.Add(Depth(2, 10, 50, 950));                                                // another session's bar 10 (bearish): it must never be read
            await db.SaveChangesAsync();
        }

        var late = (await LoadAsync(pg, 10)).Window("5 Bars");
        Assert.Equal(10, late.ToBar);
        Assert.Equal(4, late.UsableBars);                                                              // only the earlier bars of the window exist
        Assert.Equal(5, late.Bars);
        Assert.Equal(CoverageStatus.Partial, late.Status);                                             // the Dashboard shows this honestly as partial; a strategy frame publishes NO value from it
        Assert.Equal(0.9, late.Imbalance.Raw!.Value, 9);                                               // (the summary's own partial figure is from bars 6-9 only, session 1: not session 2's -0.9)

        // the authoritative sidecar finally arrives: the window is complete and the value is the full-window value
        await using (var db = pg.Context()) { db.FuturesDepth5.Add(Depth(1, 10, 950, 50)); await db.SaveChangesAsync(); }
        var recovered = (await LoadAsync(pg, 10)).Window("5 Bars");
        Assert.Equal(CoverageStatus.Full, recovered.Status);
        Assert.Equal(5, recovered.UsableBars);
        Assert.Equal(0.9, recovered.Imbalance.Raw!.Value, 9);

        // no row at all for the session: unavailable (no value), never zero
        var empty = await TempAdaptiveDatabase.CreateAsync("niftysignal_depth_test_");
        await using (empty)
        {
            await empty.MigrateAsync();
            await SeedSessionsAsync(empty, 1);
            await using (var db = empty.Context())
            {
                for (var seq = 1; seq <= 10; seq++) db.FutureBars.Add(new AdaptiveFutureBarRow { SessionId = 1, BarSeq = seq, StartAvailableAtUtc = FrameFixtures.End(seq - 1), EndAvailableAtUtc = FrameFixtures.End(seq) });
                await db.SaveChangesAsync();
            }

            var none = (await LoadAsync(empty, 10)).Window("5 Bars");
            Assert.Null(none.Imbalance.Raw);
            Assert.Equal(CoverageStatus.Insufficient, none.Status);
        }
    }

    [Fact]
    public void TheDashboardAndTheExecutionRuntime_MapAStoredRowToTheSameDepthBar()
    {
        var row = Depth(1, 7, 951.5, 48.5);
        row.MicroDev5EventSum = 12.25; row.Tob5EventSum = 3.5; row.ValidMicroDev5Events = 2; row.RepeatSnapshotsIgnored = 1; row.NoDepthEvents = 0; row.FeedGapEvents = 0; row.InvalidSnapshots = 1;
        Assert.Equal(Depth5Ratios.ToDepthBar(row), DbFrameInputSource.DepthBarOf(row));
    }
}
