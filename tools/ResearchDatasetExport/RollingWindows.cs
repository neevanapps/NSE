using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.MarketSummary;

namespace ResearchDatasetExport;

/// <summary>
/// Dataset v3 rolling windows of 1, 3, 5, 10 and 20 completed bars. Production windows are 5, 10, 50, 100 and Day (<see cref="SummaryWindow.All"/>); 1, 3 and 20 are RESEARCH windows.
/// Every value comes from the PRODUCTION calculators (NiftySignal.MarketSummary: FuturesSummaryCalculator, DepthSummaryCalculator, OptionSummaryCalculator, GreekChangeCalculator) applied to the window's
/// bars renumbered 1..N and read at their Day row, the same method the Level-5 forward-prep dataset tool uses and checks against the production 5 and 10 bar rows. Ratios are rebuilt from pooled
/// numerators and denominators by those calculators; normalized percentages are never averaged here. The options basket is the production Total basket (ATM +- 2 strikes, CE and PE) around the
/// band centre chosen at the START of the window's last bar (decision time; no future ATM mapping).
/// A window is eligible only if it is complete and every bar is a valid, non-zero-duration, post-09:30 bar without a futures feed-gap event, of an unbroken sequence. CAUTION: a feed-gap event exists only when a caller supplies the production Depth5EventKind.FeedGap; the replay supplies none, so on real data this flag is always 0. Receipt-gap contamination is handled by the separately versioned research eligibility mask (tools/ResearchAnalysis, rules v2), not here. An ineligible window keeps its row and flags, and its values stay EMPTY:
/// contaminated windows are never bridged or compressed. No threshold is chosen here: the gap and duration facts are exported as numbers. Missing is empty, never zero.
/// </summary>
public static class RollingWindows
{
    public static readonly int[] Windows = [1, 3, 5, 10, 20];

    /// <summary>The first contamination found, in a fixed order; null = eligible. Never bridged, never compressed.</summary>
    public static string? Reason(bool complete, int invalid, int zeroDuration, int preSignal, int feedGapBars)
        => !complete ? "window not complete (fewer than N completed bars)"
            : invalid > 0 ? $"{invalid} bar(s) not valid under the production readiness policy"
            : zeroDuration > 0 ? $"{zeroDuration} zero-duration bar(s)"
            : preSignal > 0 ? $"{preSignal} bar(s) closed at or before 09:30"
            : feedGapBars > 0 ? $"{feedGapBars} bar(s) with a futures feed gap (only when a production FeedGap event was supplied; the replay supplies none)"
            : null;

    static readonly string[] FuturesMetrics = ["fut_price_dir", "fut_strict_dir", "fut_enriched_dir", "fut_ofi_l1", "fut_microdev_l1", "fut_ofi5", "fut_microdev5", "fut_depth_l5"];

    static readonly string[] OptionMetrics =
        ["opt_strict_dir", "opt_enriched_dir", "opt_activity_dir", "opt_ofi_l1_dir", "opt_microdev_l1_dir", "opt_greek_delta_dir", "opt_ofi5_dir", "opt_microdev5_dir", "opt_depth_l5_dir"];

    public static readonly string[] Header =
    [
        "trade_date", "bar_seq", "window_bars", "start_ist", "end_ist", "available_ist", "window_elapsed_s", "metric_versions",
        "window_complete", "window_all_bars_valid", "window_zero_duration_bars", "window_pre_signal_bars", "window_feed_gap_bars", "window_max_gap_from_previous_s", "window_eligible", "window_ineligible_reason",
        "expiry", "dte_calendar_days", "band_center_strike", "basket_ce_tokens", "basket_pe_tokens", "basket_problems",
        "fut_coverage", "fut_volume", "fut_activity_per_s", "fut_depth_events", "fut_microdev5_events",
        .. FuturesMetrics.SelectMany(m => new[] { m + "_raw", m + "_num", m + "_den" }),
        "opt_coverage_included", "opt_coverage_expected", "opt_coverage_status", "opt_ce_contracts", "opt_pe_contracts", "opt_greek_delta_valid", "opt_greek_delta_expected",
        "opt_depth_ofi5_contracts", "opt_depth_microdev5_contracts", "opt_depth_events",
        .. OptionMetrics.SelectMany(m => new[] { m + "_raw", m + "_num", m + "_den" }),
    ];

    static IEnumerable<object?> M(Metric? m) => [m?.Raw, m?.Num, m?.Den];

    public static CsvTable Build(Collected col, IReadOnlyList<BarCtx> ctxs)
    {
        var table = new CsvTable { Header = Header };
        var freeze = col.Freeze;
        var barsBySeq = ctxs.ToDictionary(c => c.Bar.BarSeq);

        var inp = Inputs(col, ctxs);
        var (futBars, futDepth, history, depthHistory, listed, durations) = (inp.Futures, inp.FuturesDepth, inp.History, inp.DepthHistory, inp.Listed, inp.Durations);

        foreach (var c in ctxs)
        {
            var end = c.Bar.BarSeq;
            foreach (var w in Windows)
            {
                var from = end - w + 1;
                var range = from >= 1 ? Enumerable.Range(from, w).ToList() : [];
                var complete = range.Count == w && range.All(barsBySeq.ContainsKey);
                var recs = complete ? range.Select(i => barsBySeq[i]).ToList() : [];
                var invalid = recs.Count(r => !r.Rec.Valid);
                var zero = recs.Count(r => r.Bar.DurationSeconds <= 0d);
                var pre = recs.Count(r => r.Rec.PreSignal);
                var maxGap = recs.Select(r => r.Rec.GapSeconds).Where(g => g is not null).Select(g => g!.Value).DefaultIfEmpty().Max();
                // a bar with a futures feed-gap event: only counted when the caller supplied a production FeedGap event (the replay does not), so this is 0 on real data; see the research eligibility mask v2
                var feedGap = recs.Count(r => r.Pkg.Depth5 is { FeedGapEvents: > 0 });
                string? reason = Reason(complete, invalid, zero, pre, feedGap);
                var eligible = reason is null;
                var centre = c.Band.Selection?.CenterStrike;
                var expiry = c.Band.Selection?.ExpiryDate ?? freeze.WeeklyOptionExpiry;
                var common = new List<object?>
                {
                    freeze.TradeDate, end, w, complete ? Fmt.Ist8601(recs[0].Bar.StartAvailableAtUtc) : null, Fmt.Ist8601(c.Bar.EndAvailableAtUtc), Fmt.Ist8601(c.Bar.EndAvailableAtUtc),
                    complete ? recs.Sum(r => r.Bar.DurationSeconds) : null,
                    "MarketSummary production calculators; futures-depth5-v2/options-depth5-v2; option-strike-v3",
                    complete, complete && invalid == 0, complete ? zero : null, complete ? pre : null, complete ? feedGap : null, complete ? maxGap : null, eligible, reason,
                    expiry, (expiry.ToDateTime(TimeOnly.MinValue) - freeze.TradeDate.ToDateTime(TimeOnly.MinValue)).TotalDays,
                };

                var futureCells = new List<object?>();
                var optionCells = new List<object?>();
                var basketCe = "";
                var basketPe = "";
                var basketProblems = "";
                if (eligible)
                {
                    var window = range.ToDictionary(i => i - from + 1, i => futBars[i] with { BarSeq = i - from + 1 });
                    var fw = FuturesSummaryCalculator.Compute(window, w)[^1];
                    var fd = DepthSummaryCalculator.Futures(range.Where(futDepth.ContainsKey).ToDictionary(i => i - from + 1, i => futDepth[i] with { BarSeq = i - from + 1 }), w)[^1];
                    futureCells.AddRange([fw.Coverage.Included + "/" + fw.Coverage.Expected + " " + fw.Coverage.Status, fw.Volume, fw.Activity, fd.DepthEvents, fd.MicroDev5Events]);
                    foreach (var m in new Metric?[] { fw.Price, fw.Strict, fw.Enriched, fw.Ofi, fw.MicroDev, fd.Ofi5, fd.MicroDev5, fd.Imbalance })
                    {
                        futureCells.AddRange(M(m));
                    }

                    if (centre is { } k && k > 0d)
                    {
                        var basket = BasketResolver.Resolve(expiry, k, listed, 0);
                        basketCe = string.Join('|', basket.Contracts.Where(x => x.IsCall && x.Token is not null).Select(x => x.Token));
                        basketPe = string.Join('|', basket.Contracts.Where(x => !x.IsCall && x.Token is not null).Select(x => x.Token));
                        basketProblems = string.Join(';', basket.Problems);
                        var shifted = new ContractHistory(basket.Contracts.Where(x => x.Token is not null).SelectMany(x => range.Select(i => history.Get(x.Token!, i))).Where(r => r is not null).Select(r => r! with { BarSeq = r!.BarSeq - from + 1 }),
                            range.ToDictionary(i => i - from + 1, i => durations[i]));
                        var ow = OptionSummaryCalculator.Compute(basket, GridKind.Total, shifted, w).Rows[^1];
                        var greeks = GreekChangeCalculator.Compute(basket.Contracts, history, from, end);
                        var dh = new DepthHistory(basket.Contracts.Where(x => x.Token is not null).SelectMany(x => range.Select(i => (Token: x.Token!, Bar: depthHistory.Get(x.Token!, i), I: i)))
                            .Where(z => z.Bar is not null).Select(z => (z.Token, z.Bar! with { BarSeq = z.I - from + 1 })));
                        var dw = DepthSummaryCalculator.Direction(basket, GridKind.Total, dh, w)[^1];
                        var d = ow.Direction;
                        optionCells.AddRange([ow.Coverage.Included, ow.Coverage.Expected, ow.Coverage.Status.ToString(), dw.CeContracts, dw.PeContracts, greeks.Delta.Valid, greeks.Delta.Expected, dw.Ofi5Contracts, dw.MicroDev5Contracts, dw.DepthEvents]);
                        foreach (var m in new Metric?[] { d?.Strict, d?.Enriched, d?.Activity, d?.Ofi, d?.MicroDev, greeks.Delta.Direction, dw.Ofi5Dir, dw.MicroDev5Dir, dw.Direction })
                        {
                            optionCells.AddRange(M(m));
                        }
                    }
                }

                common.AddRange([centre, basketCe, basketPe, basketProblems]);
                futureCells = futureCells.Count == 0 ? Enumerable.Repeat<object?>(null, 5 + (FuturesMetrics.Length * 3)).ToList() : futureCells;
                optionCells = optionCells.Count == 0 ? Enumerable.Repeat<object?>(null, 10 + (OptionMetrics.Length * 3)).ToList() : optionCells;
                // column order: identity..., expiry, dte, centre, tokens, problems, futures block, options block (see Header)
                table.Rows.Add(common.Concat(futureCells).Concat(optionCells).Select(Fmt.Cell).ToArray());
            }
        }

        return table;
    }

    /// <summary>The production calculators' inputs, built only from the engine's own rows of the replay (public so tests can recompute the production windows directly).</summary>
    public sealed record ProductionInputs(Dictionary<int, FuturesBar> Futures, Dictionary<int, NiftySignal.MarketSummary.DepthBar> FuturesDepth, ContractHistory History, DepthHistory DepthHistory,
        List<ListedStrike> Listed, Dictionary<int, double> Durations);

    public static ProductionInputs Inputs(Collected col, IReadOnlyList<BarCtx> ctxs)
    {
        var freeze = col.Freeze;
        // production inputs from the engine's own rows of this replay
        var futBars = ctxs.ToDictionary(c => c.Bar.BarSeq, c =>
        {
            var b = c.Bar;
            var m = c.Micro;
            return new FuturesBar(b.BarSeq, b.DurationSeconds, b.Open, b.Close, b.Volume, b.StrictDelta, b.EnrichedBuyVolume, b.EnrichedSellVolume, b.EnrichedUnknownVolume, b.EnrichedDelta, b.OiOpen, b.OiClose,
                m?.TobTimeWeighted, m?.MicroDevTimeWeighted, m?.TobUsableSeconds, m?.MicroDevUsableSeconds, m?.Ofi, m?.GrossOfi);
        });
        var optionRows = new List<ContractBar>();
        var optionDepth = new List<(string, NiftySignal.MarketSummary.DepthBar)>();
        var futDepth = new Dictionary<int, NiftySignal.MarketSummary.DepthBar>();
        foreach (var c in ctxs)
        {
            foreach (var m in c.Pkg.OptionStrikes ?? [])
            {
                optionRows.Add(new ContractBar(c.Bar.BarSeq, m.Token, m.Side == OptionType.Call, m.PriceStart, m.PriceEnd, m.TotalQuantity, m.StrictDelta, m.EnrichedBuy, m.EnrichedSell, m.EnrichedUnknown, m.EnrichedDelta,
                    m.OiStart, m.OiEnd, m.IvStart, m.IvEnd, m.DeltaStart, m.DeltaEnd, m.VegaStart, m.VegaEnd, m.TobTimeWeighted, m.MicroDevTimeWeighted, m.TobUsableSeconds, m.NetOfi, m.GrossOfi));
            }

            if (c.Pkg.Depth5 is { } f)
            {
                futDepth[c.Bar.BarSeq] = ToDepthBar(c.Bar.BarSeq, f);
            }

            foreach (var o in c.Pkg.OptionsDepth5 ?? [])
            {
                optionDepth.Add((o.Token, ToDepthBar(c.Bar.BarSeq, o.Depth)));
            }
        }

        var durations = ctxs.ToDictionary(c => c.Bar.BarSeq, c => c.Bar.DurationSeconds);
        var history = new ContractHistory(optionRows, durations);
        var depthHistory = new DepthHistory(optionDepth);
        var listed = freeze.Options.GroupBy(o => o.Strike).OrderBy(g => g.Key)
            .Select(g => new ListedStrike(g.Key, g.FirstOrDefault(x => x.OptionType == OptionType.Call)?.Token, g.FirstOrDefault(x => x.OptionType == OptionType.Put)?.Token)).ToList();

        return new ProductionInputs(futBars, futDepth, history, depthHistory, listed, durations);
    }

    static NiftySignal.MarketSummary.DepthBar ToDepthBar(int barSeq, FuturesDepth5Bar d)
        => new(barSeq, d.BidNotionalEventSum, d.AskNotionalEventSum, d.ValidDepthEvents, d.MicroDev5EventSum, d.Tob5EventSum, d.ValidMicroDev5Events, d.Ofi5, d.GrossOfi5,
            d.SnapshotEvents, d.InvalidSnapshots, d.RepeatSnapshotsIgnored, d.NoDepthEvents, d.FeedGapEvents);

}
