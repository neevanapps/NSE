using NiftySignal.MarketSummary;

namespace NiftySignal.MarketState;

/// <summary>The production calculators' inputs for one session (bounded to the bars the caller loaded; all keyed by the real BarSeq).</summary>
public sealed record WindowSource(
    IReadOnlyDictionary<int, FuturesBar> Futures,
    IReadOnlyDictionary<int, DepthBar> FuturesDepth,
    ContractHistory History,
    DepthHistory DepthHistory,
    IReadOnlyList<ListedStrike> Listed,
    IReadOnlyDictionary<int, double> Durations);

public readonly record struct RawMetric(double? Raw, double? Num, double? Den);

/// <summary>The nine raw metric cells of one window and, per metric, why it cannot be scored (null = supported and defined).</summary>
public sealed record WindowInputs(
    IReadOnlyDictionary<string, RawMetric> Metrics,
    IReadOnlyDictionary<string, string?> Unavailable,
    IReadOnlyDictionary<string, int> Support,
    IReadOnlyList<string> BasketProblems,
    string BasketCeTokens,
    string BasketPeTokens);

/// <summary>
/// Reads the nine primary metrics of a window of N completed bars ending at `end` from the authoritative production calculators (NiftySignal.MarketSummary), never re-implementing a metric. Windows of
/// 5/10/20 bars are computed as the production Day row over the window's bars renumbered 1..N (the method of the research dataset exporter; production offers 5 and 10 natively, 20 only by this method,
/// and a test proves the method equals the production rows for 5 and 10). The options basket is the production Total basket (ATM +- 2, CE and PE) around the band centre chosen at the START of the window's
/// last bar. Support is metric specific and strict; missing is null, never zero.
/// </summary>
public static class WindowInputCalculator
{
    public const int ExpectedPerSide = 5;

    public static WindowInputs Compute(WindowSource src, int end, int n, double? bandCentre, DateOnly? expiry)
    {
        var from = end - n + 1;
        var range = Enumerable.Range(from, n).ToList();
        var metrics = Methodology.Metrics.ToDictionary(m => m, _ => default(RawMetric));
        var why = Methodology.Metrics.ToDictionary(m => m, _ => (string?)"not_computed");
        var support = new Dictionary<string, int>();
        var problems = new List<string>();
        string ce = "", pe = "";

        // ---------------- Futures ----------------
        if (range.All(src.Futures.ContainsKey))
        {
            var window = range.ToDictionary(i => i - from + 1, i => src.Futures[i] with { BarSeq = i - from + 1 });
            var fw = FuturesSummaryCalculator.Compute(window, n)[^1];
            Set("f_price", fw.Price, null);
            Set("f_enriched", fw.Enriched, null);
            var depthRange = range.Where(src.FuturesDepth.ContainsKey).ToList();
            var fd = DepthSummaryCalculator.Futures(depthRange.ToDictionary(i => i - from + 1, i => src.FuturesDepth[i] with { BarSeq = i - from + 1 }), n)[^1];
            var allOfi = range.All(i => src.FuturesDepth.TryGetValue(i, out var d) && d.Ofi5Usable);
            var allMd = range.All(i => src.FuturesDepth.TryGetValue(i, out var d) && d.MicroDev5Events > 0);
            Set("f_ofi5", fd.Ofi5, allOfi ? null : "constituent_bars_without_ofi5");
            Set("f_md5", fd.MicroDev5, allMd ? null : "constituent_bars_without_microdev5");
            support["f_depth_events"] = fd.DepthEvents; support["f_md5_events"] = fd.MicroDev5Events;
        }
        else foreach (var m in Methodology.FuturesMetrics) why[m] = Reasons.MissingBar;

        // ---------------- Options (Total basket) ----------------
        if (bandCentre is not { } k || k <= 0d || expiry is not { } ex)
        {
            foreach (var m in Methodology.OptionsMetrics) why[m] = Reasons.BasketIncomplete;
            problems.Add(expiry is null ? "no actual weekly expiry for the selected universe" : "no band centre at the start of the window's last bar");
        }
        else
        {
            var basket = BasketResolver.Resolve(ex, k, src.Listed, 0);
            problems.AddRange(basket.Problems);
            var tokens = basket.Contracts.Where(x => x.Token is not null).ToList();
            ce = string.Join('|', tokens.Where(x => x.IsCall).Select(x => x.Token));
            pe = string.Join('|', tokens.Where(x => !x.IsCall).Select(x => x.Token));
            var ceN = tokens.Count(x => x.IsCall); var peN = tokens.Count(x => !x.IsCall);
            support["basket_ce"] = ceN; support["basket_pe"] = peN;
            var basketOk = basket.Problems.Count == 0 && ceN == ExpectedPerSide && peN == ExpectedPerSide;
            if (!basketOk) foreach (var m in Methodology.OptionsMetrics) why[m] = Reasons.BasketIncomplete;
            else
            {
                var shifted = new ContractHistory(tokens.SelectMany(x => range.Select(i => src.History.Get(x.Token!, i))).Where(r => r is not null).Select(r => r! with { BarSeq = r!.BarSeq - from + 1 }),
                    range.ToDictionary(i => i - from + 1, i => src.Durations.TryGetValue(i, out var d) ? d : 0d));
                var ow = OptionSummaryCalculator.Compute(basket, GridKind.Total, shifted, n).Rows[^1];
                var greeks = GreekChangeCalculator.Compute(basket.Contracts, src.History, from, end);
                var dh = new DepthHistory(tokens.SelectMany(x => range.Select(i => (Token: x.Token!, Bar: src.DepthHistory.Get(x.Token!, i), I: i))).Where(z => z.Bar is not null).Select(z => (z.Token, z.Bar! with { BarSeq = z.I - from + 1 })));
                var dw = DepthSummaryCalculator.Direction(basket, GridKind.Total, dh, n)[^1];
                var d = ow.Direction;
                support["flow_included"] = ow.Coverage.Included; support["flow_expected"] = ow.Coverage.Expected;
                support["greek_valid"] = greeks.Delta.Valid; support["greek_expected"] = greeks.Delta.Expected;
                support["ofi5_contracts"] = dw.Ofi5Contracts; support["md5_contracts"] = dw.MicroDev5Contracts;
                var flowFull = ow.Coverage.Included == Basket.Expected(GridKind.Total) && ow.Coverage.Expected == Basket.Expected(GridKind.Total);
                var flowWhy = flowFull ? null : "flow_not_complete_for_every_contract";
                Set("o_greek", greeks.Delta.Direction, greeks.Delta.Valid == 10 && greeks.Delta.Expected == 10 && greeks.Delta.Ce.Valid == ExpectedPerSide && greeks.Delta.Pe.Valid == ExpectedPerSide ? null : "greek_delta_not_valid_for_every_contract");
                Set("o_enriched", d?.Enriched ?? default, flowWhy);
                Set("o_activity", d?.Activity ?? default, flowWhy);
                Set("o_ofi5", dw.Ofi5Dir, dw.Ofi5Contracts == 10 ? null : "ofi5_not_valid_for_every_contract");
                Set("o_md5", dw.MicroDev5Dir, dw.MicroDev5Contracts == 10 && dw.CeContracts >= 0 ? null : "microdev5_not_valid_for_every_contract");
            }
        }
        return new WindowInputs(metrics, why, support, problems, ce, pe);

        void Set(string id, Metric m, string? supportWhy)
        {
            metrics[id] = new RawMetric(m.Raw, m.Num, m.Den);
            if (supportWhy is not null) { why[id] = supportWhy; return; }
            var x = MarketScoring.ScoreInput(id, m.Raw, m.Num, m.Den);
            why[id] = x is null ? "value_undefined" : null;
        }
    }
}
