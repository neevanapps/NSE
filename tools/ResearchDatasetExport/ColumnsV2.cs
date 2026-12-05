using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Dashboard.Services;

namespace ResearchDatasetExport;

/// <summary>Columns added in dataset v2 on top of the v1 families: Dashboard ratio cells, the Strong/Weak policy, India VIX and five-level futures depth.</summary>
public static class ColumnsV2
{
    private const string SrcRatio = "NiftySignal.Dashboard.Services.FuturesRatios.Build (AdaptiveRatioGrid.cs) over the persisted-row projections of the bar and its futures-micro-v3 sidecar";
    private const string SrcVix = "frozen India VIX ticks (NSE:26017); derived-new, read only for these columns";
    private const string SrcDepth = "frozen five-level futures book rows (ticks.bid1..5/ask1..5); derived-new";
    private const string SrcStrong = "StrongHistory (production rule of AdaptiveSessionCoordinator.FixedClockStrongThresholdAsync) + AdaptiveWeak2Classifier";

    public static BarExtras X(BarCtx c) => (BarExtras)c.Extra["extras"]!;

    public static List<Col> Build(SessionFreeze freeze)
    {
        var list = new List<Col>();

        void A(string name, string family, string kind, string scope, string def, string units, string source, string props, Func<BarCtx, object?> get, string window = "this completed bar",
            string identity = "", string weighting = "n/a", string? missing = null, string day = "")
            => list.Add(new Col
            {
                Name = name, Family = family, Kind = kind, Scope = scope, Definition = def, Units = units, Source = source, SourceProperties = props, Get = get, Window = window,
                Identity = identity.Length == 0 ? "futures " + freeze.FutureToken : identity, Weighting = weighting, Missing = missing ?? "empty = unavailable (never zero)", DayTreatment = day,
            });

        // ------------------------------------------------------------------ Dashboard futures ratio cells (CORE of the futures grid)
        void Part(string tag, string label, Func<BarCtx, RatioPart> get, string rawDef, string numDef, string denDef, string ratioDef, string weighted = "")
        {
            const string k = "existing-on-read";
            A($"fratio_{tag}_raw", "futures-ratio", k, "current-bar", $"{label} raw cell: {rawDef}.", "as the raw", SrcRatio, "RatioPart.Raw", c => get(c).Raw, weighting: weighted.Length == 0 ? "n/a" : weighted, day: "recomputed: SUM(num)/SUM(den) of the visible rows (RatioAverage.Aggregate); not an average of percentages");
            A($"fratio_{tag}_num", "futures-ratio", k, "current-bar", $"{label} ratio numerator: {numDef}.", "as the numerator", SrcRatio, "RatioPart.Num", c => get(c).Num, day: "cumulative numerator");
            A($"fratio_{tag}_den", "futures-ratio", k, "current-bar", $"{label} ratio denominator: {denDef}. The ratio exists only when it is positive.", "as the denominator", SrcRatio, "RatioPart.Den", c => get(c).Den, day: "cumulative denominator");
            A($"fratio_{tag}_pct", "futures-ratio", k, "current-bar", $"{label} ratio in percentage points = numerator / denominator x 100 ({ratioDef}); RatioPart.Ratio of the Dashboard.", "percentage points", SrcRatio, "RatioPart.Ratio", c => get(c).Ratio, day: "SUM(num)/SUM(den) x 100");
        }

        Part("strict", "Strict", c => X(c).Ratios.Strict, "StrictDelta (strict buy - strict sell volume)", "StrictDelta", "bar Volume", "= StrictDelta / Volume, the Dashboard 'Strict ratio'");
        Part("enriched", "Enriched", c => X(c).Ratios.Enriched, "EnrichedDelta", "EnrichedDelta", "EnrichedBuy + EnrichedSell + EnrichedUnknown volume", "the Dashboard 'Enriched ratio' (divided by buy+sell+unknown)");
        Part("microdev", "MicroDev", c => X(c).Ratios.MicroDev, "time-weighted MicroDev (price points)", "time-weighted TOB x TOB-usable seconds", "TOB-usable seconds", "= time-weighted TOB x 100 because MicroDev = Spread/2 x TOB", "MicroDev-usable seconds (RawWeight)");
        A("fratio_microdev_weight", "futures-ratio", "existing-on-read", "current-bar", "RawWeight of the MicroDev cell (MicroDev-usable seconds); the weight of its raw in a weighted average.", "seconds", SrcRatio, "RatioPart.RawWeight", c => X(c).Ratios.MicroDev.RawWeight, day: "weights the AVG of the raw");
        Part("ofi", "OFI", c => X(c).Ratios.Ofi, "NetOFI (Level-1 order-flow imbalance, contracts)", "NetOFI", "GrossOFI = SUM(|e_i|) over the same valid transitions", "= NetOFI / GrossOFI; GrossOFI 0 or no transition -> unavailable");

        // ------------------------------------------------------------------ Strong / Weak policy
        A("strong_threshold", "futures-state", "existing", "identity", "Daily Strong threshold in force for this session: the frozen 2/3 quantile of |StrictDeltaRatioTotal| over the rolling states of PRIOR eligible fixed-clock dates of this dataset (production rule). Empty when uncalibrated.", "ratio", SrcStrong, "AdaptiveSessionStateRow.StrongThreshold",
            c => c.Freeze.StrongThreshold, window: "frozen for the whole session", missing: "empty = uncalibrated (fewer than 10 eligible prior dates): no Strong/Weak labels exist");
        A("strong_prior_state_count", "futures-state", "existing", "identity", "Number of rolling states pooled into the threshold (AdaptiveSessionStateRow.StrongThresholdPriorStateCount).", "count", SrcStrong, "AdaptiveSessionStateRow.StrongThresholdPriorStateCount", c => c.Freeze.StrongPriorStateCount,
            window: "frozen for the whole session", missing: "never empty");
        A("strong_eligible_prior_sessions", "futures-state", "existing", "identity", "Number of PRIOR eligible dates of this dataset (complete 09:15-09:30 coverage, >= 10 complete bars) that fed the threshold; at least 10 are required for a calibrated date.", "count", SrcStrong, "", c => c.Freeze.StrongEligiblePriorDates, window: "frozen for the whole session", missing: "never empty");
        A("strong_status", "futures-state", "context", "identity", "calibrated | uncalibrated.", "label", SrcStrong, "", c => c.Freeze.StrongThreshold is null ? "uncalibrated" : "calibrated", window: "frozen for the whole session", missing: "never empty");
        A("froll_abs_strict_delta_ratio_total", "futures-rolling", "derived-new", "rolling-10-bars", "|froll_strict_delta_ratio_total|: the quantity the Strong threshold is a quantile of (exported so labels can be recomputed for any other threshold policy).", "ratio", SrcStrong, "",
            c => c.Roll is { } r ? Math.Abs(r.StrictDeltaRatioTotal) : null, window: "last 10 completed bars", missing: "empty = fewer than 10 completed bars");

        // ------------------------------------------------------------------ India VIX
        A("vix_end", "vix", "derived-new", "bar-end-snapshot", "India VIX (NSE:26017) last price of the latest VIX tick available at or before the bar end.", "index points", SrcVix, "", c => X(c).Vix.End, identity: "India VIX 26017", missing: "empty = no VIX tick yet");
        A("vix_age_end_s", "vix", "derived-new", "bar-end-snapshot", "Age of that VIX tick at the bar end (bar end - tick availability).", "seconds", SrcVix, "", c => X(c).Vix.AgeEndSeconds, identity: "India VIX 26017", missing: "empty = no VIX tick yet");
        A("vix_start", "vix", "derived-new", "bar-end-snapshot", "India VIX of the latest tick at or before the bar START.", "index points", SrcVix, "", c => X(c).Vix.Start, identity: "India VIX 26017", missing: "empty = no VIX tick yet");
        A("vix_change", "vix", "derived-new", "current-bar", "vix_end - vix_start (both required).", "index points", SrcVix, "", c => X(c).Vix.Change, identity: "India VIX 26017", missing: "empty = either end missing");

        // ------------------------------------------------------------------ futures five-level depth
        const string id = "futures book, five levels";
        for (var l = 1; l <= 5; l++)
        {
            var i = l - 1;
            A($"fdepth_bid_cum_l{l}", "futures-depth", "derived-new", "bar-end-snapshot", $"Cumulative bid quantity over levels 1..{l} of the book of the bar's closing source tick (latest book state with a depth snapshot at/before it).", "contracts", SrcDepth, "", c => X(c).Depth.CumBid[i], identity: id, missing: "empty = no depth snapshot recorded yet");
            A($"fdepth_ask_cum_l{l}", "futures-depth", "derived-new", "bar-end-snapshot", $"Cumulative ask quantity over levels 1..{l} at the bar end.", "contracts", SrcDepth, "", c => X(c).Depth.CumAsk[i], identity: id, missing: "empty = no depth snapshot recorded yet");
        }

        for (var k = 0; k < 3; k++)
        {
            var kk = k;
            var n = FuturesDepthBar.Levels[k];
            A($"fdepth_imbalance_d{n}", "futures-depth", "derived-new", "bar-end-snapshot", $"(cumulative bid - cumulative ask) / (cumulative bid + cumulative ask) over levels 1..{n} at the bar end.", "ratio -1..+1", SrcDepth, "", c => X(c).Depth.ImbalanceEnd[kk], identity: id, missing: "empty = no snapshot or zero total quantity");
        }

        A("fdepth_imbalance_d5_time_weighted", "futures-depth", "derived-new", "current-bar", "Time-weighted depth-5 imbalance over the bar (start, end]: each unique five-level book weighted by the seconds it was in force inside the bar (same convention as fmicro_tob_time_weighted); books that are crossed, one-sided or empty carry no weight.", "ratio -1..+1", SrcDepth, "",
            c => X(c).Depth.Imbalance5TimeWeighted, identity: id, weighting: "usable seconds of the bar", missing: "empty = no usable book in the bar");
        A("fdepth_imbalance_d5_usable_s", "futures-depth", "derived-new", "current-bar", "Seconds of the bar with a usable five-level book (the weight of fdepth_imbalance_d5_time_weighted).", "seconds", SrcDepth, "", c => X(c).Depth.Imbalance5UsableSeconds, identity: id, missing: "never empty");
        A("fdepth_book_age_end_s", "futures-depth", "derived-new", "bar-end-snapshot", "Age of the book used for the bar-end depth columns (bar end - its availability).", "seconds", SrcDepth, "", c => X(c).Depth.BookAgeEndSeconds, identity: id, missing: "empty = no depth snapshot recorded yet");
        A("fdepth_book_states", "futures-depth", "derived-new", "current-bar", "Number of NEW unique five-level books seen inside the bar (repeats collapsed).", "count", SrcDepth, "", c => X(c).Depth.BookStates, identity: id, missing: "never empty");
        // ------------------------------------------------------------------ DAY AVG of the Dashboard (expanding, session start -> this bar)
        const string SrcDay = "NiftySignal.Dashboard.Services.FuturesAverages.Compute / ResidualAverages.Compute over every completed bar of the session through this bar (DayAverageData semantics)";
        void DayPart(string tag, string label, Func<FuturesAvgRow, RatioPart> get)
        {
            A($"dayavg_fut_{tag}_raw", "dashboard-day-avg", "existing-on-read", "session-expanding", $"DAY AVG {label}: raw (arithmetic mean, or usable-seconds weighted for MicroDev).", "as the raw", SrcDay, "FuturesAvgRow." + label, c => get(X(c).DayAvg.Futures).Raw, window: "session start .. this bar", day: "this IS the day aggregate");
            A($"dayavg_fut_{tag}_num", "dashboard-day-avg", "existing-on-read", "session-expanding", $"DAY AVG {label}: SUM of the numerators.", "as the numerator", SrcDay, "FuturesAvgRow." + label, c => get(X(c).DayAvg.Futures).Num, window: "session start .. this bar", day: "this IS the day aggregate");
            A($"dayavg_fut_{tag}_den", "dashboard-day-avg", "existing-on-read", "session-expanding", $"DAY AVG {label}: SUM of the denominators.", "as the denominator", SrcDay, "FuturesAvgRow." + label, c => get(X(c).DayAvg.Futures).Den, window: "session start .. this bar", day: "this IS the day aggregate");
            A($"dayavg_fut_{tag}_pct", "dashboard-day-avg", "existing-on-read", "session-expanding", $"DAY AVG {label} ratio = SUM(num)/SUM(den) x 100 (never a mean of percentages).", "percentage points", SrcDay, "FuturesAvgRow." + label, c => get(X(c).DayAvg.Futures).Ratio, window: "session start .. this bar", day: "this IS the day aggregate");
        }

        DayPart("strict", "Strict", f => f.Strict);
        DayPart("enriched", "Enriched", f => f.Enriched);
        DayPart("microdev", "MicroDev", f => f.MicroDev);
        DayPart("ofi", "Ofi", f => f.Ofi);
        void DayNum(string tag, string def, string units, Func<FuturesAvgRow, double?> get)
            => A($"dayavg_fut_{tag}", "dashboard-day-avg", "existing-on-read", "session-expanding", "DAY AVG " + def, units, SrcDay, "FuturesAvgRow", c => get(X(c).DayAvg.Futures), window: "session start .. this bar", day: "this IS the day aggregate");
        DayNum("duration_s", "bar duration: arithmetic mean over the bars so far.", "seconds", f => f.Duration);
        DayNum("urgency_vps", "urgency (volume / duration): mean of the per-bar urgencies that exist (zero-duration bars excluded).", "contracts/second", f => f.Urgency);
        DayNum("bar_px", "bar price displacement: mean.", "index points", f => f.BarPx);
        DayNum("roll_px", "rolling 10-bar price displacement: mean over bars that have a rolling state.", "index points", f => f.RollPx);
        DayNum("roll_oi", "rolling OI change: mean over bars that have a rolling state.", "contracts", f => f.RollOi);
        DayNum("basis", "basis change (dBasis): mean over bars with a usable basis.", "index points", f => f.Basis);
        DayNum("efficiency", "rolling efficiency: mean over bars that have a rolling state.", "ratio 0..1", f => f.Efficiency);
        foreach (var (tag, pick) in new (string, Func<DayAvgBar, ResidualAverage>)[] { ("atm", x => x.ResidualAtm), ("band", x => x.ResidualBand) })
        {
            void R(string n, string def, string units, Func<ResidualAverage, double?> get)
                => A($"dayavg_resid_{tag}_{n}", "dashboard-day-avg", "existing-on-read", "session-expanding", $"Residual DAY AVG ({(tag == "atm" ? "ATM" : "ATM+-2")} variant): {def} Arithmetic mean over the AVAILABLE residual readings through this bar (unavailable rows excluded, never zero).", units, SrcDay, "ResidualAverage", c => get(pick(X(c).DayAvg)),
                    window: "09:30 anchor .. this bar", identity: "fixed 09:30 basket " + (tag == "atm" ? "ATM" : "ATM+-2"), missing: "empty = no available residual reading yet", day: "this IS the day aggregate");
            R("available_rows", "number of available readings.", "count", a => a.AvailableRows);
            R("future_change", "future change since 09:30.", "index points", a => a.FutureChange);
            R("ce_pct", "CE residual %.", "percent", a => a.CePct);
            R("ce_delta_pct", "CE residual delta % (adjacent bars).", "percent points", a => a.CeDeltaPct);
            R("pe_pct", "PE residual %.", "percent", a => a.PePct);
            R("pe_delta_pct", "PE residual delta % (adjacent bars).", "percent points", a => a.PeDeltaPct);
            R("directional_pct", "directional residual %.", "percent points", a => a.DirectionalPct);
            R("adjacent_directional_delta", "adjacent directional residual delta.", "percent points", a => a.AdjacentDirectionalDelta);
            R("straddle_pct", "straddle residual %.", "percent", a => a.StraddlePct);
            R("quote_age_s", "max quote age.", "seconds", a => a.QuoteAge);
        }

        return list;
    }
}
