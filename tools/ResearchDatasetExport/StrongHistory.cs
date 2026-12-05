using System.Globalization;
using System.Text;
using NiftySignal.AdaptiveObserver;

namespace ResearchDatasetExport;

/// <summary>
/// The fixed-clock Strong threshold policy of production (<c>AdaptiveHistoricalBootstrapService.SeedFixedOneAsync</c> + <c>AdaptiveSessionCoordinator.FixedClockStrongThresholdAsync</c>), applied to the dates
/// of this dataset: a prior date calibrates only when its 09:15-09:30 futures coverage is complete (15 of 15 minutes) and it has at least 10 complete bars; the threshold is the frozen Strong quantile
/// of |StrictDeltaRatioTotal| over the pooled rolling states of PRIOR eligible dates, and exists only with at least <see cref="AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold"/> of them.
/// </summary>
public static class StrongHistory
{
    public sealed record PriorDay(DateOnly Day, bool Eligible, string Reason, int CoverageMinutes, int CompleteBars, IReadOnlyList<double> AbsRatios, IReadOnlyList<double> RawRatios);

    public sealed record Policy(DateOnly Day, double? Threshold, int PriorStateCount, int EligiblePriorDates, IReadOnlyList<DateOnly> PoolDates, string? Reason);

    /// <summary>Futures-only rebuild of one date, exactly as the production history seeding does it (future token only, clean ticks from 09:15, no options).</summary>
    public static PriorDay Analyse(DateOnly day, string futureToken, string futureSymbol, DateOnly futureExpiry, int lotSize, IEnumerable<RawTick> futureRows)
    {
        var open = Infra.IstTime(day, 9, 15);
        var cutoff = Infra.IstTime(day, 9, 30);
        var normalizer = new AdaptiveIncrementalTickNormalizer();
        var clean = new List<CleanObserverTick>();
        foreach (var r in futureRows)
        {
            if (r.Token == futureToken && normalizer.Process(r.Token, r.ToObserver()) is { } t)
            {
                clean.Add(t);
            }
        }

        clean.Sort(static (a, b) => a.AvailableAt != b.AvailableAt ? a.AvailableAt.CompareTo(b.AvailableAt) : a.Id.CompareTo(b.Id));
        var ticks = clean.Where(x => x.AvailableAt >= open).ToArray();
        if (ticks.Length < 2)
        {
            return new PriorDay(day, false, "fewer than 2 futures ticks", 0, 0, [], []);
        }

        var minutes = AdaptiveOpeningCoverage.CoveredMinutes(ticks, open, cutoff);
        var definition = new AdaptiveSessionDefinition(day, futureToken, futureSymbol, futureExpiry, lotSize, AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars);
        var enricher = new AdaptiveTradeFlowEnricher();
        var builder = new ExactAdaptiveFuturesBarBuilder(definition);
        foreach (var t in ticks)
        {
            builder.Add(enricher.Process(t));
        }

        var complete = builder.Bars.Where(x => x.IsComplete).ToArray();
        var flow = complete.Length == 0 ? [] : AdaptiveFlowEvolutionTracker.Build(complete);
        var raw = flow.Where(x => x.Rolling is not null).Select(x => x.Rolling!.StrictDeltaRatioTotal).ToList();
        if (minutes != 15)
        {
            return new PriorDay(day, false, $"incomplete 09:15-09:30 coverage ({minutes}/15 minutes)", minutes, complete.Length, [], raw);
        }

        if (complete.Length < definition.RollingWindowBars)
        {
            return new PriorDay(day, false, $"only {complete.Length} complete bars (< {definition.RollingWindowBars})", minutes, complete.Length, [], raw);
        }

        return new PriorDay(day, true, "eligible", minutes, complete.Length, raw.Select(Math.Abs).ToList(), raw);
    }

    /// <summary>Policy for <paramref name="day"/> from the analysed dates strictly before it. Production rebuilds at most the last 30 candidate days.</summary>
    public static Policy For(DateOnly day, IReadOnlyList<PriorDay> analysed)
    {
        var candidates = analysed.Where(x => x.Day < day).OrderBy(x => x.Day).TakeLast(AdaptiveFixedClockV1.MaxHistoryDaysToRebuild).ToList();
        var eligible = candidates.Where(x => x.Eligible).ToList();
        if (eligible.Count < AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold)
        {
            return new Policy(day, null, 0, eligible.Count, eligible.Select(x => x.Day).ToList(),
                $"uncalibrated: {eligible.Count} eligible prior fixed-clock dates (< {AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold} required); no Strong/Weak labels");
        }

        var pooled = eligible.SelectMany(x => x.AbsRatios).ToList();
        if (pooled.Count == 0)
        {
            return new Policy(day, null, 0, eligible.Count, eligible.Select(x => x.Day).ToList(), "uncalibrated: no rolling states in the eligible prior dates");
        }

        return new Policy(day, AdaptiveWeak2Classifier.ComputeStrongThreshold(pooled), pooled.Count, eligible.Count, eligible.Select(x => x.Day).ToList(), null);
    }

    public static string HistoryCsv(IReadOnlyList<PriorDay> analysed, IReadOnlyList<Policy> policies)
    {
        var t = new CsvTable { Header = ["session_date", "eligible_prior_dates", "pooled_state_count", "strong_quantile", "strong_threshold", "status", "this_date_eligible_for_later_pools", "this_date_coverage_minutes", "this_date_complete_bars", "this_date_rolling_states", "pool_dates"] };
        foreach (var p in policies)
        {
            var self = analysed.FirstOrDefault(x => x.Day == p.Day);
            t.Rows.Add(
            [
                Infra.Date(p.Day), p.EligiblePriorDates.ToString(CultureInfo.InvariantCulture), p.PriorStateCount.ToString(CultureInfo.InvariantCulture), AdaptiveWeak2Classifier.StrongQuantile.ToString("R", CultureInfo.InvariantCulture),
                p.Threshold is { } v ? v.ToString("R", CultureInfo.InvariantCulture) : "", p.Threshold is null ? "uncalibrated" : "calibrated", self is null ? "" : self.Eligible ? "true" : "false",
                self is null ? "" : self.CoverageMinutes.ToString(CultureInfo.InvariantCulture), self is null ? "" : self.CompleteBars.ToString(CultureInfo.InvariantCulture),
                self is null ? "" : self.RawRatios.Count.ToString(CultureInfo.InvariantCulture), Fmt.Csv(string.Join(';', p.PoolDates.Select(Infra.Date))),
            ]);
        }

        return t.ToCsv();
    }

    public static string DayReason(PriorDay d) => d.Eligible ? "eligible" : d.Reason;

    public static string Describe(IReadOnlyList<PriorDay> analysed)
    {
        var sb = new StringBuilder();
        foreach (var d in analysed)
        {
            sb.AppendLine($"{Infra.Date(d.Day)}: {DayReason(d)}, rolling states {d.RawRatios.Count}");
        }

        return sb.ToString();
    }
}
