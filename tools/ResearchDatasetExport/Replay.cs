using System.Globalization;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>The frozen identity of one fixed-clock session, rebuilt from the Stage 1 manifest (no database).</summary>
public sealed class SessionFreeze
{
    public required DateOnly TradeDate { get; init; }

    public required AdaptiveSessionDefinition Definition { get; init; }

    public required DateOnly WeeklyOptionExpiry { get; init; }

    public required IReadOnlyList<ObserverOptionInstrument> Options { get; init; }

    /// <summary>The engine's own causal 09:30 anchor (null when the engine could not build it). Filled after the replay.</summary>
    public OptionResidualAnchor? ResidualAnchor { get; set; }

    public required DateTimeOffset OpenUtc { get; init; }

    /// <summary>09:30:00 IST: the signal start and the engine's self-anchor cutoff (OpeningWindowEndUtc of the fixed-clock session).</summary>
    public required DateTimeOffset SignalStartUtc { get; init; }

    public double RiskFreeRate { get; init; } = Infra.RiskFreeRate;

    public double? StrongThreshold { get; init; }

    public int StrongPriorStateCount { get; init; }

    public int StrongEligiblePriorDates { get; init; }

    public string? StrongReason { get; init; }

    public string? SpotToken { get; init; }

    /// <summary>The weekly-expiry contracts that have at least one row in the frozen day (a property of the frozen input, identical for every truncated replay of it). Null = every universe contract.</summary>
    public IReadOnlySet<string>? RecordedTokens { get; init; }

    public string FutureToken => Definition.FutureToken;

    public SessionFreeze Clone() => (SessionFreeze)MemberwiseClone();

    public static SessionFreeze FromManifest(string manifestPath, double? strongThreshold, int priorStateCount, string? strongReason, bool hasSpot, int eligiblePriorDates = 0)
    {
        var m = JsonDocument.Parse(File.ReadAllText(manifestPath)).RootElement;
        var day = DateOnly.ParseExact(m.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var weekly = DateOnly.ParseExact(m.GetProperty("weeklyOptionExpiry").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var options = m.GetProperty("optionUniverse").EnumerateArray().Select(o => new ObserverOptionInstrument(
            o.GetProperty("token").GetString()!, o.GetProperty("symbol").GetString()!, Enum.Parse<OptionType>(o.GetProperty("side").GetString()!),
            (double)o.GetProperty("strike").GetDecimal(), DateOnly.ParseExact(o.GetProperty("expiry").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture), o.GetProperty("lotSize").GetInt32())).ToList();
        var definition = new AdaptiveSessionDefinition(
            day, m.GetProperty("futureToken").GetString()!, m.GetProperty("futureSymbol").GetString()!,
            DateOnly.ParseExact(m.GetProperty("futureExpiry").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture), m.GetProperty("futureLotSize").GetInt32(),
            AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars);
        return new SessionFreeze
        {
            TradeDate = day, Definition = definition, WeeklyOptionExpiry = weekly, Options = options,
            OpenUtc = Infra.IstTime(day, 9, 15), SignalStartUtc = Infra.IstTime(day, 9, 30),
            StrongThreshold = strongThreshold, StrongPriorStateCount = priorStateCount, StrongEligiblePriorDates = eligiblePriorDates, StrongReason = strongReason,
            RecordedTokens = m.GetProperty("rowsPerToken").EnumerateObject().Where(p => p.Value.GetInt64() > 0).Select(p => p.Name).ToHashSet(StringComparer.Ordinal),
            SpotToken = hasSpot ? Infra.SpotToken : null,
        };
    }
}

/// <summary>Per-bar readiness facts computed with the production <see cref="AdaptiveReadinessPolicy"/>.</summary>
public sealed record BarRec(double? GapSeconds, bool Valid, int ConsecutiveValid, bool Ready, bool PreSignal, bool SpansSignalStart);

public sealed record BarItem(AdaptiveCompletedBarPackage Pkg, BarRec Rec);

public sealed class Collected
{
    public required SessionFreeze Freeze { get; init; }

    public required List<BarItem> Bars { get; init; }

    /// <summary>Cleaned, classified futures tape (same normalizer and enricher as production).</summary>
    public required Series Futures { get; init; }

    /// <summary>Cleaned, classified tape of every option token that has ticks (the observer universe and any other recorded weekly contract).</summary>
    public required Dictionary<string, Series> OptionSeries { get; init; }

    /// <summary>Every raw row of the tokens that feed depth-based columns, per token, in (availability, Id) order.</summary>
    public required Dictionary<string, List<RawTick>> RawByToken { get; init; }

    public required List<RawTick> Vix { get; init; }

    public required long RowsFed { get; init; }

    public required AdaptivePartialBarStatus Partial { get; init; }

    public required int LateSpotTicks { get; init; }

    public required long SpotTicks { get; init; }

    public DateTimeOffset? SpotFirstAt { get; init; }

    public DateTimeOffset? SpotLastAt { get; init; }

    public required bool SelfAnchorAttempted { get; init; }

    /// <summary>Clean option ticks in engine order (for the out-of-universe side path).</summary>
    public required List<(string Token, CleanObserverTick Tick)> CleanOptionTicks { get; init; }
}

/// <summary>
/// The production replay (<c>AdaptiveStateRecoveryService.RecoverAsync</c>) over frozen rows: per-token normalizer in Id order, global (AvailableAt, Id) sort, availability groups
/// into <see cref="AdaptiveObserverEngine.ProcessAvailabilityGroup"/>, with the fixed-clock engine arguments (<c>projectStrikes: true</c>, causal 09:30 self-anchor).
/// </summary>
public static class Replay
{
    public static Collected Run(SessionFreeze baseFreeze, IReadOnlyList<RawTick> rows, DateTimeOffset? availableThrough = null, bool depth5 = true)
    {
        var freeze = baseFreeze.Clone();       // the replay fills in the engine's own anchor; never mutate the shared identity
        freeze.ResidualAnchor = null;
        var tokens = freeze.Options.Select(x => x.Token).Append(freeze.FutureToken).Concat(freeze.SpotToken is null ? [] : [freeze.SpotToken]).ToHashSet(StringComparer.Ordinal);
        var optionTokens = freeze.Options.Select(x => x.Token).ToHashSet(StringComparer.Ordinal);
        var normalizer = new AdaptiveIncrementalTickNormalizer();
        var clean = new List<(string Token, CleanObserverTick Tick, RawTick Raw)>(rows.Count);
        var raws = new Dictionary<string, List<RawTick>>(StringComparer.Ordinal);
        var vix = new List<RawTick>();
        // Dataset v3: the production Top-5 depth sidecars (futures-depth5-v2 / options-depth5-v2) are replayed with the production feed, normalizer and trackers, exactly as the L5 audit replay does.
        // Raw rows are fed in Id order; the engine receives every depth event with AvailableAt <= the availability group's instant BEFORE that group (causal, same contract as live and recovery).
        var futureDepthFeed = depth5 ? new FuturesDepth5Feed() : null;
        var optionDepthFeed = depth5 ? new FuturesDepth5Feed() : null;
        long fed = 0;
        long spotTicks = 0;
        DateTimeOffset? spotFirst = null, spotLast = null;
        foreach (var raw in rows)
        {
            if (availableThrough is { } cut && raw.AvailableAt > cut)
            {
                continue;
            }

            if (raw.Token == Infra.VixToken)
            {
                vix.Add(raw);
                continue;
            }

            if (!tokens.Contains(raw.Token))
            {
                continue;
            }

            fed++;
            if (depth5 && raw.Token != freeze.SpotToken)
            {
                (raw.Token == freeze.FutureToken ? futureDepthFeed! : optionDepthFeed!).Ingest([new DepthRawRow(raw.Token, raw.Id, raw.ExchangeTimestamp, raw.ReceivedAt, raw.Depth?.ToMarketDepth())], freeze.OpenUtc);
            }

            if (raw.Token == freeze.SpotToken)
            {
                spotTicks++;
                spotFirst ??= raw.AvailableAt;
                spotLast = raw.AvailableAt;
            }

            if (raw.Token != freeze.SpotToken && raw.AvailableAt >= freeze.OpenUtc)
            {
                if (!raws.TryGetValue(raw.Token, out var list))
                {
                    raws[raw.Token] = list = [];
                }

                list.Add(raw);
            }

            if (normalizer.Process(raw.Token, raw.ToObserver()) is { } tick && tick.AvailableAt >= freeze.OpenUtc)
            {
                clean.Add((raw.Token, tick, raw));
            }
        }

        clean.Sort(static (a, b) =>
        {
            var byTime = a.Tick.AvailableAt.CompareTo(b.Tick.AvailableAt);
            return byTime != 0 ? byTime : a.Tick.Id.CompareTo(b.Tick.Id);
        });
        foreach (var l in raws.Values)
        {
            l.Sort(static (a, b) => a.AvailableAt != b.AvailableAt ? a.AvailableAt.CompareTo(b.AvailableAt) : a.Id.CompareTo(b.Id));
        }

        vix.Sort(static (a, b) => a.AvailableAt != b.AvailableAt ? a.AvailableAt.CompareTo(b.AvailableAt) : a.Id.CompareTo(b.Id));

        var engine = new AdaptiveObserverEngine(
            freeze.Definition, freeze.WeeklyOptionExpiry, freeze.RiskFreeRate, freeze.StrongThreshold, freeze.SignalStartUtc, freeze.Options,
            residualAnchor: null, spotToken: freeze.SpotToken, projectStrikes: true, selfAnchorCutoffUtc: freeze.SignalStartUtc,
            trackFuturesDepth5: depth5, trackOptionsDepth5: depth5);
        var packages = new List<AdaptiveCompletedBarPackage>();
        foreach (var group in clean.GroupBy(x => x.Tick.AvailableAt))
        {
            if (depth5)
            {
                foreach (var e in futureDepthFeed!.DrainThrough(group.Key)) engine.ObserveDepth(e);
                foreach (var e in optionDepthFeed!.DrainThrough(group.Key)) engine.ObserveDepth(e);
            }

            packages.AddRange(engine.ProcessAvailabilityGroup(group.Select(x => (x.Token, x.Tick)).ToArray()));
        }

        freeze.ResidualAnchor = engine.ResidualAnchor;

        // classified tapes
        var futures = new Series();
        var futureEnricher = new AdaptiveTradeFlowEnricher();
        var optionSeries = new Dictionary<string, Series>(StringComparer.Ordinal);
        var enrichers = new Dictionary<string, AdaptiveTradeFlowEnricher>(StringComparer.Ordinal);
        var optionTicks = new List<(string, CleanObserverTick)>();
        foreach (var (token, tick, raw) in clean)
        {
            if (token == freeze.SpotToken)
            {
                continue;
            }

            if (token == freeze.FutureToken)
            {
                var e = futureEnricher.Process(tick);
                futures.Ticks.Add(new TickRec(tick.AvailableAt, tick.Id, tick.Last, tick.Bid, tick.Ask, tick.BidQty, tick.AskQty, tick.OpenInterest, e.TradeVolume, e.StrictSide, e.EnrichedSide, tick.ExchangeTimestamp, raw.ReceivedAt, tick.Volume));
            }
            else
            {
                if (!optionSeries.TryGetValue(token, out var s))
                {
                    optionSeries[token] = s = new Series();
                    enrichers[token] = new AdaptiveTradeFlowEnricher();
                }

                var e = enrichers[token].Process(tick);
                s.Ticks.Add(new TickRec(tick.AvailableAt, tick.Id, tick.Last, tick.Bid, tick.Ask, tick.BidQty, tick.AskQty, tick.OpenInterest, e.TradeVolume, e.StrictSide, e.EnrichedSide, tick.ExchangeTimestamp, raw.ReceivedAt, tick.Volume));
                optionTicks.Add((token, tick));
            }
        }

        // every universe contract has a (possibly empty) series: a contract whose only ticks precede the 09:15 observation start, or that never ticked, simply has no event
        foreach (var o in freeze.Options)
        {
            if (!optionSeries.ContainsKey(o.Token))
            {
                optionSeries[o.Token] = new Series();
            }
        }

        futures.Finish();
        foreach (var s in optionSeries.Values)
        {
            s.Finish();
        }

        var bars = new List<BarItem>(packages.Count);
        var allBars = engine.FutureBars;
        ExactAdaptiveBar? previous = null;
        foreach (var p in packages)
        {
            var b = p.FutureBar;
            var valid = b.IsComplete && AdaptiveReadinessPolicy.IsValid(b.Volume, freeze.Definition.BaseBarVolume, b.Open, b.High, b.Low, b.Close, b.TradeUpdates, b.StartAvailableAtUtc, b.EndAvailableAtUtc);
            var consecutive = AdaptiveReadinessPolicy.ConsecutiveValidBars(allBars, freeze.Definition.BaseBarVolume, b.BarSeq);
            bars.Add(new BarItem(p, new BarRec(
                previous is null ? null : (b.StartAvailableAtUtc - previous.EndAvailableAtUtc).TotalSeconds,
                valid, consecutive, consecutive >= AdaptiveReadinessPolicy.RequiredBars && b.EndAvailableAtUtc >= freeze.SignalStartUtc,
                b.EndAvailableAtUtc <= freeze.SignalStartUtc, b.StartAvailableAtUtc < freeze.SignalStartUtc && b.EndAvailableAtUtc > freeze.SignalStartUtc)));
            previous = b;
        }

        return new Collected
        {
            Freeze = freeze, Bars = bars, Futures = futures, OptionSeries = optionSeries, RawByToken = raws, Vix = vix, RowsFed = fed, Partial = engine.PartialBar, LateSpotTicks = engine.LateSpotTicks,
            SpotTicks = spotTicks, SpotFirstAt = spotFirst, SpotLastAt = spotLast, SelfAnchorAttempted = engine.SelfAnchorAttempted, CleanOptionTicks = optionTicks,
        };
    }
}
