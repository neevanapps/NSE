using Microsoft.EntityFrameworkCore;
using Npgsql;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Enums;
using NiftySignal.MarketSummary;
using NiftySignal.Persistence;

namespace NiftySignal.PaperEngineV2.Runtime;

/// <summary>
/// Assembles a bar's Market Summary inputs from the rows the Observer has ALREADY persisted and verified (futures bars, futures sidecar, per-strike option bars, the India VIX ticks) - the same sources and rules as
/// the Dashboard's Market Summary (v3/v2/v1 per-strike precedence, invalid-sidecar exclusion, as-of VIX with the 60 s freshness limit), pinned at the notice's bar so nothing after it can be read. Read-only.
/// A missing table or row leaves a coverage gap in the summary; it is never filled from another bar, strike or fabricated value.
/// </summary>
public sealed class DbFrameInputSource(Func<AdaptiveObserverDbContext> observerDb, Func<NiftySignalDbContext> sourceDb, Microsoft.Extensions.Logging.ILogger? log = null) : IV2FrameInputSource
{
    public async Task<(V2FrameInputs? Inputs, string? Problem)> LoadAsync(V2BarNotice notice, CancellationToken ct)
    {
        var session = notice.Session;
        if (notice.CenterStrike is not { } centre) return (null, "no centre strike for this bar");
        if (session.Strikes.Count == 0) return (null, "no frozen option universe for this session");

        var basket = BasketResolver.Resolve(session.Expiry, centre, session.Strikes);
        var tokens = basket.Contracts.Where(c => c.Token is not null).Select(c => c.Token!).ToHashSet(StringComparer.Ordinal);
        var endBar = notice.Bar.BarSeq;
        List<AdaptiveFutureBarRow> bars;
        Dictionary<int, AdaptiveFuturesSupplementalRow> sup;
        List<AdaptiveOptionStrikeBarRow> stored = [];
        var unverified = UnverifiedStrikeBars.None;
        await using (var db = observerDb())
        {
            unverified = await UnverifiedStrikeBars.LoadAsync(db, session.SessionId, endBar, ct);
            bars = await db.FutureBars.AsNoTracking().Where(x => x.SessionId == session.SessionId && x.BarSeq <= endBar).OrderBy(x => x.BarSeq).ToListAsync(ct);
            var seqs = bars.Select(x => x.BarSeq).ToArray();
            if (!bars.Any(b => b.BarSeq == endBar)) return (null, $"bar {endBar} is not persisted yet");
            var invalid = await InvalidBarsAsync(db, session.SessionId, AdaptiveProjectionComponents.FuturesSupplemental, FuturesMicrostructureBar.MetricsVersion, seqs, ct);
            sup = (await FuturesSupplementalAsync(db, session.SessionId, seqs, ct)).Where(x => !invalid.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
            if (tokens.Count > 0)
            {
                var strikeArray = basket.Contracts.Where(c => c.Strike is not null).Select(c => c.Strike!.Value).Distinct().ToArray();
                var expiry = session.Expiry;
                try
                {
                    stored = await db.OptionStrikeBars.AsNoTracking()
                        .Where(x => x.SessionId == session.SessionId && x.Expiry == expiry && strikeArray.Contains(x.Strike) && x.BarSeq <= endBar)
                        .ToListAsync(ct);
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable) { }
            }
        }

        // A4 (AWAITING OWNER CONFIRMATION - isolated commit, easy to drop): a strike bar that recovery durably marked UNVERIFIED is a MISSING observation. It is removed here, so the
        // window coverage shrinks (never zero-filled) and the existing full-coverage requirement suppresses entries that depend on it.
        stored = unverified.Exclude(stored).ToList();
        var futuresBars = bars.ToDictionary(b => b.BarSeq, b => FuturesBarOf(b, sup.GetValueOrDefault(b.BarSeq)));
        var history = new ContractHistory(ContractBars(stored, tokens, session.Expiry, endBar), bars.ToDictionary(b => b.BarSeq, b => b.DurationSeconds));
        var startOf = bars.ToDictionary(b => b.BarSeq, b => b.StartAvailableAtUtc);
        var endOf = bars.ToDictionary(b => b.BarSeq, b => b.EndAvailableAtUtc);
        var instants = SummaryWindow.All.Select(w =>
        {
            var from = w.Bars is { } n ? endBar - n + 1 : 1;
            return new WindowInstant(w, from >= 1 && startOf.TryGetValue(from, out var s) ? s : null, endOf.TryGetValue(endBar, out var e) ? e : null);
        }).ToList();

        var futures = FuturesSummaryCalculator.Compute(futuresBars, endBar);
        var grids = OptionSummaryCalculator.ComputeAll(basket, history, endBar);
        var vix = await VixAsync(session.TradeDate, instants, ct);
        var (futuresDepth, totalDepth) = await DepthAsync(session.SessionId, basket, tokens, endBar, bars.Select(b => b.BarSeq).ToArray(),
            ZeroDurationBars.Verified(bars.Select(b => new BarFormation(b.BarSeq, b.StartAvailableAtUtc, b.EndAvailableAtUtc, b.DurationSeconds, b.FirstSourceTickId, b.LastSourceTickId))), ct);
        return (new V2FrameInputs(basket, futures, grids, vix, futuresDepth, totalDepth), null);
    }

    /// <summary>Depth bars read per frame: the 100-bar window is the longest window the depth metrics are published for.</summary>
    const int DepthBars = 100;

    /// <summary>
    /// Top-5 depth of the last <see cref="DepthBars"/> bars (futures sidecar through the futures trust model; option rows only through the attestation, fail-closed), summarised by the Market Summary's own
    /// calculators so the values are the Dashboard's. Any failure or absence leaves the depth metrics Unknown (no depth value is ever manufactured): the strategies that need them then do not enter.
    /// </summary>
    async Task<(IReadOnlyList<FuturesDepthWindow>?, IReadOnlyList<DepthDirectionWindow>?)> DepthAsync(long sessionId, Basket basket, IReadOnlySet<string> tokens, int endBar, int[] barSeqs, IReadOnlySet<int> zeroDuration, CancellationToken ct)
    {
        try
        {
            var from = Math.Max(1, endBar - DepthBars + 1);
            await using var db = observerDb();
            var seqs = barSeqs.Where(b => b >= from && b <= endBar).ToArray();
            var withheldFutures = new Dictionary<int, string>();
            var futuresRows = await FuturesDepthAsync(db, sessionId, seqs, withheldFutures, ct);
            var futuresBars = futuresRows.Values.Select(DepthBarOf).ToDictionary(x => x.BarSeq, x => x);
            var withheld = new List<(string Token, int BarSeq, string Reason)>();
            var optionRows = tokens.Count == 0 ? [] : await VerifiedOptionsDepth5.LoadServedRowsAsync(db, sessionId, from, endBar, ct, tokens, withheld);
            var history = new DepthHistory(optionRows.Select(r => (r.Token, DepthBarOf(r))), withheld);
            return (DepthSummaryCalculator.Futures(futuresBars, endBar, withheldFutures), DepthSummaryCalculator.Direction(basket, GridKind.Total, history, endBar, zeroDuration));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (log is not null) Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, ex, "Top-5 depth could not be read for session {SessionId} bar {BarSeq}: the depth metrics are unavailable in this frame (no vote is manufactured).", sessionId, endBar);
            return (null, null);
        }
    }

    static async Task<IReadOnlyDictionary<int, AdaptiveFuturesDepth5Row>> FuturesDepthAsync(AdaptiveObserverDbContext db, long sessionId, int[] seqs, IDictionary<int, string> withheld, CancellationToken ct)
    {
        if (seqs.Length == 0) return new Dictionary<int, AdaptiveFuturesDepth5Row>();
        try
        {
            var version = FuturesDepth5Bar.MetricsVersion;
            var invalid = await InvalidBarsAsync(db, sessionId, AdaptiveProjectionComponents.FuturesDepth5, version, seqs, ct);
            var rows = await db.FuturesDepth5.AsNoTracking().Where(x => x.SessionId == sessionId && x.MetricsVersion == version && seqs.Contains(x.BarSeq)).ToListAsync(ct);
            foreach (var row in rows.Where(x => invalid.Contains(x.BarSeq))) withheld[row.BarSeq] = "marked unverified";
            return rows.Where(x => !invalid.Contains(x.BarSeq)).GroupBy(x => x.BarSeq).ToDictionary(g => g.Key, g => g.First());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable) { return new Dictionary<int, AdaptiveFuturesDepth5Row>(); }
    }

    // the same row-to-bar mapping as the Dashboard's Depth5Ratios.ToDepthBar (kept in step by a parity test)
    internal static DepthBar DepthBarOf(AdaptiveFuturesDepth5Row r) =>
        new(r.BarSeq, r.BidNotionalEventSum, r.AskNotionalEventSum, r.ValidDepthEvents ?? 0, r.MicroDev5EventSum, r.Tob5EventSum, r.ValidMicroDev5Events ?? 0, r.Ofi5, r.GrossOfi5,
            r.SnapshotEvents, r.InvalidSnapshots, r.RepeatSnapshotsIgnored ?? 0, r.NoDepthEvents ?? 0, r.FeedGapEvents ?? 0);

    internal static DepthBar DepthBarOf(AdaptiveOptionsDepth5Row r) =>
        new(r.BarSeq, r.BidNotionalEventSum, r.AskNotionalEventSum, r.ValidDepthEvents ?? 0, r.MicroDev5EventSum, r.Tob5EventSum, r.ValidMicroDev5Events ?? 0, r.Ofi5, r.GrossOfi5,
            r.SnapshotEvents, r.InvalidSnapshots, r.RepeatSnapshotsIgnored ?? 0, r.NoDepthEvents ?? 0, r.FeedGapEvents ?? 0);

    async Task<IReadOnlyList<VixWindowSummary>?> VixAsync(DateOnly tradeDate, IReadOnlyList<WindowInstant> instants, CancellationToken ct)
    {
        var starts = instants.Where(i => i.Start is not null).Select(i => i.Start!.Value).ToList();
        var ends = instants.Where(i => i.End is not null).Select(i => i.End!.Value).ToList();
        if (starts.Count == 0 || ends.Count == 0) return null;
        try
        {
            await using var db = sourceDb();
            var tokens = await db.Instruments.AsNoTracking().Where(i => i.AsOfDate == tradeDate && i.InstrumentType == InstrumentType.Vix).Select(i => i.Token).Distinct().ToListAsync(ct);
            if (tokens.Count != 1) return null;                       // no unique India VIX: the frame says "Unavailable" (never a guessed instrument)
            var token = tokens[0];
            var lo = starts.Min() - VixSummaryCalculator.FreshnessLimit;
            var hi = ends.Max();
            var rows = await db.Ticks.AsNoTracking()
                .Where(t => t.Token == token && t.LastPrice > 0m && t.ExchangeTimestamp >= lo && t.ExchangeTimestamp <= hi && t.ReceivedAt <= hi)
                .Select(t => new { t.ExchangeTimestamp, t.ReceivedAt, t.LastPrice, t.Id }).ToListAsync(ct);
            var observations = rows
                .Select(t => (At: t.ReceivedAt < t.ExchangeTimestamp ? t.ExchangeTimestamp : t.ReceivedAt, t.Id, Value: (double)t.LastPrice))
                .OrderBy(x => x.At).ThenBy(x => x.Id)
                .Select(x => new VixObservation(x.At, x.Value)).ToList();
            return VixSummaryCalculator.Compute(observations, instants, VixSummaryCalculator.FreshnessLimit);
        }
        catch (PostgresException ex)
        {
            if (log is not null) Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, ex, "India VIX could not be read for trade date {TradeDate}: the frame reports VIX as unavailable.", tradeDate);
            return null;
        }
    }

    public const int AverageWindow = 5;

    /// <summary>
    /// The completed-bar average of each exact contract over the <see cref="AverageWindow"/> bars ending at <paramref name="barSeq"/>, from the same verified rows the frame uses. An incomplete window is
    /// reported as unavailable (null), never bridged or zero-filled.
    /// </summary>
    public static async Task<IReadOnlyList<Execution.ContractAverage>> AveragesAsync(AdaptiveObserverDbContext db, long sessionId, DateOnly expiry, IReadOnlyCollection<string> tokens, int barSeq, CancellationToken ct)
    {
        if (tokens.Count == 0 || barSeq < 1) return [];
        var wanted = tokens.Distinct(StringComparer.Ordinal).ToArray();
        var from = barSeq - AverageWindow + 1;
        var unverified = await UnverifiedStrikeBars.LoadAsync(db, sessionId, barSeq, ct);
        var rows = await db.OptionStrikeBars.AsNoTracking()
            .Where(x => x.SessionId == sessionId && x.Expiry == expiry && wanted.Contains(x.Token) && x.BarSeq >= from && x.BarSeq <= barSeq)
            .ToListAsync(ct);
        var bars = ContractBars(unverified.Exclude(rows), wanted.ToHashSet(StringComparer.Ordinal), expiry, barSeq).ToDictionary(b => (b.Token, b.BarSeq));
        return wanted.Select(token => new Execution.ContractAverage(token,
            CompletedBarAverage.Compute(seq => bars.TryGetValue((token, seq), out var b) ? (true, b.PriceEnd) : (false, null), barSeq, AverageWindow).Value, barSeq)).ToList();
    }

    static int VersionRank(string version) =>
        version == OptionStrikeBarMetrics.MetricsVersion ? 3 : version == OptionStrikeBarMetrics.PreviousMetricsVersion ? 2 : version == OptionStrikeBarMetrics.LegacyMetricsVersion ? 1 : 0;

    internal static IReadOnlyList<ContractBar> ContractBars(IEnumerable<AdaptiveOptionStrikeBarRow> rows, IReadOnlySet<string> tokens, DateOnly expiry, int throughBarSeq) =>
        rows.Where(r => r.BarSeq >= 1 && r.BarSeq <= throughBarSeq && r.Expiry == expiry && tokens.Contains(r.Token) && VersionRank(r.MetricsVersion) > 0)
            .GroupBy(r => (r.BarSeq, r.Token))
            .Select(g => g.OrderByDescending(r => VersionRank(r.MetricsVersion)).First())
            .Select(r => new ContractBar(
                r.BarSeq, r.Token, r.Side == OptionType.Call,
                r.PriceStart, r.PriceEnd,
                r.TotalQuantity, r.StrictDelta, r.EnrichedBuy, r.EnrichedSell, r.EnrichedUnknown, r.EnrichedDelta,
                r.OiStart, r.OiEnd, r.IvStart, r.IvEnd,
                r.DeltaStart, r.DeltaEnd, r.VegaStart, r.VegaEnd,
                r.TobTimeWeighted, r.MicroDevTimeWeighted, r.TobUsableSeconds,
                r.NetOfi, r.GrossOfi))
            .ToList();

    internal static FuturesBar FuturesBarOf(AdaptiveFutureBarRow bar, AdaptiveFuturesSupplementalRow? s) => new(
        bar.BarSeq, bar.DurationSeconds, bar.Open, bar.Close, bar.Volume, bar.StrictDelta,
        bar.EnrichedBuyVolume, bar.EnrichedSellVolume, bar.EnrichedUnknownVolume, bar.EnrichedDelta, bar.OiOpen, bar.OiClose,
        s?.TobTimeWeighted, s?.MicroDevTimeWeighted, s?.TobUsableSeconds, s?.MicroDevUsableSeconds, s?.Ofi, s?.GrossOfi);

    static async Task<IReadOnlySet<int>> InvalidBarsAsync(AdaptiveObserverDbContext db, long sessionId, string component, string version, int[] seqs, CancellationToken ct)
    {
        if (seqs.Length == 0) return new HashSet<int>();
        try
        {
            var bars = await db.ProjectionHealth.AsNoTracking()
                .Where(x => x.SessionId == sessionId && x.Component == component && x.Version == version && seqs.Contains(x.BarSeq))
                .Select(x => x.BarSeq).ToListAsync(ct);
            return bars.ToHashSet();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable) { return new HashSet<int>(); }
    }

    static async Task<IReadOnlyDictionary<int, AdaptiveFuturesSupplementalRow>> FuturesSupplementalAsync(AdaptiveObserverDbContext db, long sessionId, int[] seqs, CancellationToken ct)
    {
        if (seqs.Length == 0) return new Dictionary<int, AdaptiveFuturesSupplementalRow>();
        try
        {
            var version = FuturesMicrostructureBar.MetricsVersion;
            var legacy = FuturesMicrostructureBar.LegacyMetricsVersion;
            var rows = await db.FuturesSupplemental.AsNoTracking()
                .Where(x => x.SessionId == sessionId && (x.MetricsVersion == version || x.MetricsVersion == legacy) && seqs.Contains(x.BarSeq))
                .ToListAsync(ct);
            return rows.GroupBy(x => x.BarSeq).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.MetricsVersion == version).First());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable) { return new Dictionary<int, AdaptiveFuturesSupplementalRow>(); }
    }
}
