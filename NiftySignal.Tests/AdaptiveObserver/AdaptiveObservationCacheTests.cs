using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Entities;
using NiftySignal.Domain.Enums;
using NiftySignal.Domain.ValueObjects;
using NiftySignal.Host;
using NiftySignal.Persistence;
using Xunit.Abstractions;

namespace NiftySignal.Tests.AdaptiveObserver;

/// <summary>
/// 30 November 2026 incident: a finalization after a long quiet gap read every option tick of the gap inside the live poll, without a heartbeat, and the execution service flattened on a stale heartbeat.
/// Synthetic data only.
/// </summary>
public sealed class AdaptiveObservationCacheTests(ITestOutputHelper output)
{
    const int Chunks = 24, ChunkRows = 5000, Trigger = 18;
    static readonly DateTimeOffset At = new(2026, 9, 25, 4, 0, 0, TimeSpan.Zero);
    static DateTimeOffset BarEnd(int seq) => At.AddSeconds(seq * ChunkRows / 10);

    static Tick Row(int i)
    {
        var token = i % 2 == 0 ? "C" : "P";
        var at = At.AddSeconds(i / 10.0);
        // Open interest long before the base bar and once between base and trigger.
        long? oi = i is 11 or 12 ? 500 : i == (Trigger - 1) * ChunkRows + 51 ? 540 : null;
        var ask = 125m + (i % 7);
        return new Tick
        {
            Id = i, Token = token, Exchange = Exchange.Nfo, ExchangeTimestamp = at, ReceivedAt = at, LastPrice = 125, Volume = i, OpenInterest = oi,
            Depth = new MarketDepth(ask - 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, ask, 1, 0, 0, 0, 0, 0, 0, 0, 0),
        };
    }

    static AdaptiveObserverSessionContext Context()
    {
        var original = AdaptiveWeak2ObservationServiceTests.Context();
        return original with
        {
            Options =
            [
                new ObserverOptionInstrument("C", "CALL", OptionType.Call, 23000, original.WeeklyOptionExpiry, 65),
                new ObserverOptionInstrument("P", "PUT", OptionType.Put, 23000, original.WeeklyOptionExpiry, 65),
            ],
        };
    }

    static AdaptiveWeak2ObservationRow Pending() => new()
    {
        SessionId = 1, StrongBaseBarSeq = Trigger - 2, Weak1BarSeq = Trigger - 1, TriggerBarSeq = Trigger, H5TargetBarSeq = Trigger + 5, OptionSide = OptionType.Put,
        TriggerTimestampUtc = BarEnd(Trigger), ReversalDirection = -1, OldTrendDirection = 1, Status = AdaptiveObservationStatus.PendingH5,
        SelectionPolicy = AdaptiveWeak2ObservationService.SelectionPolicyV1,
    };

    sealed record Run(AdaptiveWeak2ObservationService Service, AdaptiveObserverDbContext Observer, NiftySignalDbContext Source, int LargestFinalizationRead, int LargestAdvancePeak);

    /// <summary>Feeds the session bar by bar as live processing does; optionally keeps the cache current between bars.</summary>
    static async Task<Run> Live(bool advance)
    {
        var context = Context();
        var source = new NiftySignalDbContext(new DbContextOptionsBuilder<NiftySignalDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var observer = new AdaptiveObserverDbContext(new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var service = new AdaptiveWeak2ObservationService(NullLogger<AdaptiveWeak2ObservationService>.Instance);
        var largest = 0;
        for (var seq = 1; seq <= Chunks; seq++)
        {
            source.Ticks.AddRange(Enumerable.Range((seq - 1) * ChunkRows + 1, ChunkRows).Select(Row));
            await source.SaveChangesAsync();
            source.ChangeTracker.Clear();
            observer.FutureBars.Add(new AdaptiveFutureBarRow { SessionId = 1, BarSeq = seq, StartAvailableAtUtc = BarEnd(seq - 1), EndAvailableAtUtc = BarEnd(seq), Close = 23000 + seq });
            if (seq == Trigger) observer.Weak2Observations.Add(Pending());
            await observer.SaveChangesAsync();

            var flow = AdaptiveCoreParityTests.MakeFlowState(seq, .1, 1, 1, null);
            var before = service.SourceBatchesRead;
            await service.ProcessPackageAsync(source, observer, context,
                new(flow.Bar, flow, new OptionBandBarResult(null, false, null, null, null, null, "unavailable"), [], false), default);
            largest = Math.Max(largest, service.SourceBatchesRead - before);
            if (!advance) continue;
            for (var guard = 0; !await service.AdvanceAsync(source, observer, context, default); guard++) Assert.True(guard < 100);
        }

        return new Run(service, observer, source, largest, service.PeakCachedTicks);
    }

    static AdaptiveWeak2ObservationRow WholeDay()
    {
        var normalizer = new AdaptiveIncrementalTickNormalizer();
        var all = new Dictionary<string, List<CleanObserverTick>> { ["C"] = [], ["P"] = [] };
        foreach (var tick in Enumerable.Range(1, Chunks * ChunkRows).Select(Row))
            if (normalizer.Process(tick.Token, AdaptiveSourceTickReader.ToRaw(tick)) is { } clean) all[tick.Token].Add(clean);
        var expected = Pending();
        AdaptiveWeak2ObservationService.FinalizeFromCleanTicks(Context(), expected, BarEnd(Trigger - 2), BarEnd(Trigger + 5), 5, all, sessionClosing: false);
        Assert.Equal(AdaptiveObservationStatus.Completed, expected.Status);
        return expected;
    }

    static void AssertSame(AdaptiveWeak2ObservationRow expected, AdaptiveWeak2ObservationRow actual)
    {
        foreach (var property in typeof(AdaptiveWeak2ObservationRow).GetProperties().Where(p => p.Name != nameof(AdaptiveWeak2ObservationRow.Id)))
            Assert.True(Equals(property.GetValue(expected), property.GetValue(actual)), $"{property.Name}: {property.GetValue(expected)} != {property.GetValue(actual)}");
    }

    [Fact]
    public async Task FinalizationAfterAQuietGap_ReadsTheWholeGapUnlessTheCacheWasKeptCurrent_WithTheSameResult()
    {
        var expected = WholeDay();
        var cold = await Live(advance: false);
        var warm = await Live(advance: true);
        output.WriteLine($"largest read inside one bar: without advance {cold.LargestFinalizationRead} batches, with advance {warm.LargestFinalizationRead}");

        Assert.True(cold.LargestFinalizationRead >= 8, $"the reproduction needs a long read, got {cold.LargestFinalizationRead}");
        Assert.True(warm.LargestFinalizationRead <= 2, $"{warm.LargestFinalizationRead} batches read inside one bar");
        AssertSame(expected, await cold.Observer.Weak2Observations.AsNoTracking().SingleAsync());
        AssertSame(expected, await warm.Observer.Weak2Observations.AsNoTracking().SingleAsync());
        Assert.True(warm.LargestAdvancePeak < ChunkRows * 10, $"peak {warm.LargestAdvancePeak}");
    }

    [Fact]
    public async Task LongReads_ReportProgressAfterEveryBatch_AndVerificationStillRejectsAChangedRow()
    {
        var run = await Live(advance: false);
        var context = Context();
        var calls = 0;
        var before = run.Service.SourceBatchesRead;
        await run.Service.VerifyCompletedAsync(run.Source, run.Observer, context, default, _ => { calls++; return Task.CompletedTask; });
        // One report per batch read, whether the cache is warm (here) or the whole day is read again (below, the case seen on restart).
        Assert.Equal(run.Service.SourceBatchesRead - before, calls);

        var fresh = new AdaptiveWeak2ObservationService(NullLogger<AdaptiveWeak2ObservationService>.Instance);
        calls = 0;
        await fresh.VerifyCompletedAsync(run.Source, run.Observer, context, default, _ => { calls++; return Task.CompletedTask; });
        Assert.True(calls >= 8, $"{calls} progress reports");
        Assert.Equal(fresh.SourceBatchesRead, calls);

        // Verification is as strict as before, also after the cache was advanced past the observation.
        while (!await fresh.AdvanceAsync(run.Source, run.Observer, context, default)) { }
        await fresh.VerifyCompletedAsync(run.Source, run.Observer, context, default);
        var row = await run.Observer.Weak2Observations.SingleAsync();
        row.PnlPoints = 999d;
        await run.Observer.SaveChangesAsync();
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.VerifyCompletedAsync(run.Source, run.Observer, context, default));
        Assert.Contains("PnlPoints", mismatch.Message);
    }
}
