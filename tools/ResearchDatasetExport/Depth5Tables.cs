using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>
/// Dataset v3: the production Top-5 depth metrics per completed bar, exactly as the production trackers computed them in the replay (futures-depth5-v2 and options-depth5-v2, EVENT-BASED).
/// Nothing is recomputed here: every column is a field of <see cref="FuturesDepth5Bar"/> or a plain quotient of two of its fields, written with its numerator and denominator.
/// Missing is empty (null), never zero. The legacy TIME-WEIGHTED fields are exported under separate <c>tw_</c> names and are NOT the primary research inputs.
/// </summary>
public static class Depth5Tables
{
    public static readonly string[] MetricColumns =
    [
        "bar_seconds",
        // OFI5 (price-aligned, D10 conditional bridging): numerator = net, denominator = gross; ratio = net / gross
        "ofi5_net", "ofi5_gross", "ofi5_ratio", "ofi5_transitions", "ofi5_direct_transitions", "ofi5_bridged_transitions", "ofi5_bridged_net", "ofi5_bridged_gap_s", "ofi5_baseline_resets",
        // MicroDev5Proxy (event based): per-event half spread x (Qb - Qa) / (Qb + Qa); mean = sum / events. TOB5 per event = (Qb - Qa) / (Qb + Qa)
        "microdev5_event_sum", "microdev5_valid_events", "microdev5_mean", "tob5_event_sum", "tob5_mean",
        // Depth L5 (event based): notional imbalance of the summed distinct valid events = (sumBid - sumAsk) / (sumBid + sumAsk)
        "bid_notional_event_sum", "ask_notional_event_sum", "depth_valid_events", "depth_l5_imbalance_event",
        // quality: event counts and the seconds of each book state
        "snapshot_events", "superseded_markers", "invalid_snapshots", "repeat_snapshots_ignored", "no_depth_events", "feed_gap_events",
        "usable_s", "stale_s", "invalid_s", "superseded_s", "no_depth_s", "unobserved_s",
        // legacy time-weighted values (separate, not primary)
        "tw_tob5", "tw_microdev5", "tw_depth_imbalance", "tw_bid_notional", "tw_ask_notional",
    ];

    public static readonly string[] FuturesHeader = ["trade_date", "bar_id", "bar_seq", "start_ist", "end_ist", "depth5_metrics_version", .. MetricColumns];

    public static readonly string[] OptionsHeader =
        ["trade_date", "bar_id", "bar_seq", "start_ist", "end_ist", "depth5_metrics_version", "token", "trading_symbol", "side", "strike", "expiry", "dte_days", .. MetricColumns];

    static double? Ratio(double? numerator, double? denominator) => numerator is { } n && denominator is { } d && d != 0d && double.IsFinite(n) && double.IsFinite(d) ? n / d : null;

    static IEnumerable<object?> Cells(FuturesDepth5Bar d) =>
    [
        d.BarSeconds,
        d.Ofi5, d.GrossOfi5, Ratio(d.Ofi5, d.GrossOfi5), d.Ofi5Transitions, d.Ofi5DirectTransitions, d.Ofi5BridgedTransitions, d.Ofi5BridgedNet, d.Ofi5BridgedGapSeconds, d.Ofi5BaselineResets,
        d.MicroDev5EventSum, d.ValidMicroDev5Events, d.ValidMicroDev5Events > 0 ? Ratio(d.MicroDev5EventSum, d.ValidMicroDev5Events) : null, d.Tob5EventSum, d.ValidMicroDev5Events > 0 ? Ratio(d.Tob5EventSum, d.ValidMicroDev5Events) : null,
        d.BidNotionalEventSum, d.AskNotionalEventSum, d.ValidDepthEvents,
        d.BidNotionalEventSum is { } b && d.AskNotionalEventSum is { } a ? Ratio(b - a, b + a) : null,
        d.SnapshotEvents, d.SupersededMarkers, d.InvalidSnapshots, d.RepeatSnapshotsIgnored, d.NoDepthEvents, d.FeedGapEvents,
        d.Depth5UsableSeconds, d.Depth5StaleSeconds, d.Depth5InvalidSeconds, d.Depth5SupersededSeconds, d.Depth5NoDepthSeconds, d.Depth5UnobservedSeconds,
        d.Tob5TimeWeighted, d.MicroDev5TimeWeighted, d.DepthImb5TimeWeighted, d.BidNotionalTimeWeighted, d.AskNotionalTimeWeighted,
    ];

    /// <summary>Futures (one row per bar) and options (one row per bar x universe contract). Rows exist only for bars whose package carried the depth sidecar (depth tracking was on).</summary>
    public static (CsvTable Futures, CsvTable Options) Build(Collected col, IReadOnlyList<BarCtx> ctxs)
    {
        var futures = new CsvTable { Header = FuturesHeader };
        var options = new CsvTable { Header = OptionsHeader };
        foreach (var c in ctxs)
        {
            var bar = c.Pkg.FutureBar;
            var start = Fmt.Ist8601(bar.StartAvailableAtUtc);
            var end = Fmt.Ist8601(bar.EndAvailableAtUtc);
            var barId = c.BarId;
            if (c.Pkg.Depth5 is { } f)
            {
                futures.Rows.Add(new object?[] { col.Freeze.TradeDate, barId, bar.BarSeq, start, end, FuturesDepth5Bar.MetricsVersion }.Concat(Cells(f)).Select(Fmt.Cell).ToArray());
            }

            foreach (var o in c.Pkg.OptionsDepth5 ?? [])
            {
                var dte = (o.Expiry.ToDateTime(TimeOnly.MinValue) - col.Freeze.TradeDate.ToDateTime(TimeOnly.MinValue)).TotalDays;
                options.Rows.Add(new object?[] { col.Freeze.TradeDate, barId, bar.BarSeq, start, end, OptionDepth5Bar.MetricsVersion, o.Token, o.TradingSymbol, o.Side == OptionType.Call ? "CE" : "PE", o.Strike, o.Expiry, dte }
                    .Concat(Cells(o.Depth)).Select(Fmt.Cell).ToArray());
            }
        }

        return (futures, options);
    }
}
