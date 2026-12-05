using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>The wide-CSV column registry: existing dashboard/production metrics first, then the strictly causal day-to-date context (see <see cref="DayState"/>).</summary>
public static class Columns
{
    private const string SrcFuture = "ExactAdaptiveBar (NiftySignal.AdaptiveObserver) persisted by Host.AdaptiveObserverPersistence.MapFuture; Dashboard futures grid";
    private const string SrcRolling = "AdaptiveRollingState + AdaptiveFlowState (AdaptiveRollingStateTracker) persisted by Host.AdaptiveObserverPersistence.MapRolling; Dashboard futures grid";
    private const string SrcMicro = "FuturesMicrostructureBar (FuturesMicrostructureTracker, futures-micro-v2) -> sidecar AdaptiveFuturesSupplementalRow";
    private const string SrcBasis = "FuturesBasisBar (FuturesBasisTracker, futures-basis-v2) -> sidecar AdaptiveBasisSupplementalRow";
    private const string SrcBand = "OptionBandSideMetrics + OptionBandRollingMetrics (AdaptiveOptionBandCalculator / OptionBandRollingCalculator) persisted by Host.AdaptiveObserverPersistence.MapOptionBand; Dashboard options grid";
    private const string SrcResid = "OptionResidualReading (OptionResidualModel) + ResidualBarResult persisted by Host.AdaptiveObserverPersistence.MapResidual; AdaptiveResidualProjection (derived on read); Dashboard residual grid";
    private const string SrcSupp = "OptionsSupplementalBar (OptionsSupplementalCalculator, options-supp-v2) -> sidecar AdaptiveOptionsSupplementalRow";

    public static List<Col> Build(SessionFreeze freeze)
    {
        var list = new List<Col>();

        void A(string name, string family, string kind, string scope, string def, string units, string source, string props, Func<BarCtx, object?> get,
            string window = "", string identity = "", string weighting = "n/a", string? missing = null, string day = "")
            => list.Add(new Col
            {
                Name = name,
                Family = family,
                Kind = kind,
                Scope = scope,
                Definition = def,
                Units = units,
                Source = source,
                SourceProperties = props,
                Get = get,
                Window = window,
                Identity = identity,
                Weighting = weighting,
                Missing = missing ?? "empty cell = unavailable (never zero)",
                DayTreatment = day,
            });

        // ------------------------------------------------------------------ identity, time, flags
        const string ctx = "export context";
        void C(string name, string def, string units, Func<BarCtx, object?> get, string scope = "identity", string kind = "context", string family = "context-flags", string source = ctx, string props = "")
            => A(name, family, kind, scope, def, units, source, props, get, missing: "never empty");

        C("session_date", "Trade date (IST).", "yyyy-MM-dd", c => c.Freeze.TradeDate);
        C("bar_id", "Bar id used by the research pipeline: 'b' + bar sequence.", "text", c => c.BarId);
        C("bar_seq", $"Completed adaptive futures bar sequence number (1-based; every completed bar holds exactly {freeze.Definition.BaseBarVolume} underlying quantity units on this day).", "integer", c => c.Bar.BarSeq, props: "AdaptiveFutureBarRow.BarSeq");
        C("start_ist", "Bar start (availability instant of the bar's first tick), IST with offset.", "ISO-8601 +05:30", c => Fmt.Ist8601(c.Bar.StartAvailableAtUtc), props: "AdaptiveFutureBarRow.StartAvailableAtUtc");
        C("end_ist", "Bar end (availability instant of the completing tick), IST with offset. The bar is known from this instant on.", "ISO-8601 +05:30", c => Fmt.Ist8601(c.Bar.EndAvailableAtUtc), props: "AdaptiveFutureBarRow.EndAvailableAtUtc");
        C("available_ist", "Availability instant of every value in the row (= end_ist). Nothing in the row uses information after it.", "ISO-8601 +05:30", c => Fmt.Ist8601(c.Bar.EndAvailableAtUtc));
        C("start_utc", "Bar start in UTC.", "ISO-8601 Z", c => Fmt.Utc8601(c.Bar.StartAvailableAtUtc));
        C("end_utc", "Bar end in UTC.", "ISO-8601 Z", c => Fmt.Utc8601(c.Bar.EndAvailableAtUtc));
        C("duration_s", "end - start in seconds (how long it took to trade the bar volume).", "seconds", c => c.Bar.DurationSeconds, scope: "current-bar", props: "AdaptiveFutureBarRow.DurationSeconds", kind: "existing", family: "futures-bar", source: SrcFuture);
        C("gap_from_previous_s", "Seconds between the previous bar's end and this bar's start (0 = contiguous); empty for the first bar.", "seconds", c => c.Rec.GapSeconds, scope: "current-bar");
        C("first_source_tick_id", "Id of the first recorded tick that fed the bar.", "id", c => c.Bar.FirstSourceTickId, props: "AdaptiveFutureBarRow.FirstSourceTickId");
        C("last_source_tick_id", "Id of the last recorded tick that fed the bar.", "id", c => c.Bar.LastSourceTickId, props: "AdaptiveFutureBarRow.LastSourceTickId");
        C("bar_q", "Fixed bar quantity Q of the adaptive-fixed13650-v1 clock in underlying quantity units; every completed bar holds exactly this much allocated futures trade volume.", "quantity units", c => c.Freeze.Definition.BaseBarVolume, scope: "identity");
        C("bar_complete", "True for every row of this file: only completed bars are exported (the unfinished remainder is in nifty_<date>_partial_bar.csv).", "boolean", c => c.Bar.IsComplete, scope: "flag");
        C("flag_zero_duration", "The bar's end equals its start (its whole volume carried one availability timestamp). Reported, never repaired with an invented duration.", "boolean", c => c.Bar.DurationSeconds <= 0d, scope: "flag");
        C("event_fragment_index", "Order (1-based, by bar sequence) of this bar among the bars completed by the same source event (same availability instant and same closing tick id). 1 when the event completed only this bar.", "integer", c => c.Extra["event_fragment_index"], scope: "identity");
        C("event_bars_closed", "How many completed bars the closing source event completed (>1 means one event carried several bars' volume; they share end timestamp and closing tick id).", "count", c => c.Extra["event_bars_closed"], scope: "identity");
        A("end_event_exchange_ts_ist", "context-flags", "context", "identity", "Exchange timestamp (second granularity) of the futures tick that completed the bar, IST.", "ISO-8601 +05:30", ctx, "", c => c.Extra.GetValueOrDefault("end_event_exchange_ts_ist"), missing: "empty only if the closing tick is not in the tick series");
        A("end_event_received_utc", "context-flags", "context", "identity", "Receipt timestamp (ReceivedAt, microsecond) of the futures tick that completed the bar, UTC. Kept separately from the exchange timestamp; the availability instant is max(received, exchange).", "ISO-8601 Z", ctx, "", c => c.Extra.GetValueOrDefault("end_event_received_utc"), missing: "empty only if the closing tick is not in the tick series");
        C("flag_bar_valid", "Bar passed AdaptiveReadinessPolicy.IsValid (complete, exact volume, sane OHLC, positive trade updates, ordered times).", "boolean", c => c.Rec.Valid, scope: "flag");
        C("consecutive_valid_bars", "Run length of consecutive valid bars ending at this bar (AdaptiveReadinessPolicy.ConsecutiveValidBars).", "integer", c => c.Rec.ConsecutiveValid, scope: "flag");
        C("flag_ready", "Readiness gate used by the trading research: >= 10 consecutive valid bars AND the bar ended at/after 09:30:00.", "boolean", c => c.Rec.Ready, scope: "flag");
        C("flag_pre_0930", "The bar ended before 09:30:00 IST (a 'pre-signal' bar).", "boolean", c => c.Rec.PreSignal, scope: "flag");
        C("flag_crosses_0930", "The bar started before and ended after 09:30:00 IST (contains pre- and post-09:30 trading).", "boolean", c => c.Rec.SpansSignalStart, scope: "flag");
        C("flag_rolling_available", "The 10-bar rolling state exists for this bar.", "boolean", c => c.Roll is not null, scope: "flag");
        C("flag_band_available", "The ATM+-2 option band metrics exist for this bar (both sides).", "boolean", c => c.Band.Call is not null && c.Band.Put is not null, scope: "flag");
        C("flag_residual_atm_available", "The fixed-09:30 ATM residual reading exists for this bar.", "boolean", c => Resid(c, ResidualVariant.Atm)?.IsAvailable ?? false, scope: "flag");
        C("flag_residual_band_available", "The fixed-09:30 ATM+-2 residual reading exists for this bar.", "boolean", c => Resid(c, ResidualVariant.AtmPlusMinus2)?.IsAvailable ?? false, scope: "flag");
        C("flag_centre_supplemental_available", "The centre-contract options supplemental exists (no unavailable reason).", "boolean", c => c.Supp is { UnavailableReason: null }, scope: "flag");
        C("flag_micro_available", "The futures Level-1 microstructure sidecar exists for this bar.", "boolean", c => c.Micro is not null, scope: "flag");
        C("flag_basis_available", "A futures-minus-spot basis observation exists (needs a frozen spot instrument).", "boolean", c => c.Basis is not null, scope: "flag");

        // ------------------------------------------------------------------ futures bar (current-bar)
        void F(string name, string def, string units, Func<BarCtx, object?> get, string props, string kind = "existing", string missing = "", string day = "", string weighting = "n/a")
            => A("fut_" + name, "futures-bar", kind, "current-bar", def, units, SrcFuture, props, get, window: "this completed bar", identity: "futures " + freeze.FutureToken, weighting: weighting,
                missing: missing.Length == 0 ? null : missing, day: day);

        F("open", "First trade price of the bar.", "index points", c => c.Bar.Open, "AdaptiveFutureBarRow.Open", day: "session_open / since0930_open");
        F("high", "Highest trade price of the bar.", "index points", c => c.Bar.High, "AdaptiveFutureBarRow.High", day: "session_high / since0930_high (running max)");
        F("low", "Lowest trade price of the bar.", "index points", c => c.Bar.Low, "AdaptiveFutureBarRow.Low", day: "session_low / since0930_low (running min)");
        F("close", "Last trade price of the bar.", "index points", c => c.Bar.Close, "AdaptiveFutureBarRow.Close", day: "session_close = current close");
        F("price_displacement", "close - open (AdaptiveFutureBarRow.BarPriceDisplacement; the dashboard 'Bar dPx').", "index points", c => c.Bar.BarPriceDisplacement, "AdaptiveFutureBarRow.BarPriceDisplacement", day: "session_change_pts = close - session open");
        F("vwap", "Volume-weighted average trade price of the bar.", "index points", c => c.Bar.Vwap, "AdaptiveFutureBarRow.Vwap", weighting: "volume", day: "session_vwap / since0930_vwap = sum(bar vwap x volume)/sum(volume)");
        F("volume", "Contracts traded in the bar (exactly the base bar volume).", "contracts", c => c.Bar.Volume, "AdaptiveFutureBarRow.Volume", day: "session_volume_cum / since0930_volume_cum");
        F("trade_updates", "Number of trade updates (prints with volume) in the bar.", "count", c => c.Bar.TradeUpdates, "AdaptiveFutureBarRow.TradeUpdates", day: "session_trade_updates_cum");
        F("strict_buy_vol", "Volume strictly classified as buy (price at/above the previous tick's ask).", "contracts", c => c.Bar.StrictBuyVolume, "AdaptiveFutureBarRow.StrictBuyVolume", day: "cumulative numerator");
        F("strict_sell_vol", "Volume strictly classified as sell (price at/below the previous tick's bid).", "contracts", c => c.Bar.StrictSellVolume, "AdaptiveFutureBarRow.StrictSellVolume", day: "cumulative numerator");
        F("strict_unknown_vol", "Volume the strict rule could not classify.", "contracts", c => c.Bar.StrictUnknownVolume, "AdaptiveFutureBarRow.StrictUnknownVolume", day: "cumulative numerator");
        F("strict_delta", "strict buy - strict sell volume.", "contracts", c => c.Bar.StrictDelta, "AdaptiveFutureBarRow.StrictDelta", day: "session_strict_delta_cum");
        F("strict_delta_ratio_total", "strict delta / total bar volume (range -1..+1).", "ratio", c => c.Bar.StrictDeltaRatioTotal, "AdaptiveFutureBarRow.StrictDeltaRatioTotal", day: "recomputed from cumulative numerator/denominator, not averaged");
        F("strict_coverage", "(strict buy + strict sell) / total volume: share of volume the strict rule classified.", "ratio 0..1", c => c.Bar.StrictCoverage, "AdaptiveFutureBarRow.StrictCoverage", day: "recomputed from cumulative classified volume");
        F("enriched_buy_vol", "Volume classified as buy by strict rule plus tick-rule fallback.", "contracts", c => c.Bar.EnrichedBuyVolume, "AdaptiveFutureBarRow.EnrichedBuyVolume", day: "cumulative numerator");
        F("enriched_sell_vol", "Volume classified as sell by strict rule plus tick-rule fallback.", "contracts", c => c.Bar.EnrichedSellVolume, "AdaptiveFutureBarRow.EnrichedSellVolume", day: "cumulative numerator");
        F("enriched_unknown_vol", "Volume still unclassified after the fallback.", "contracts", c => c.Bar.EnrichedUnknownVolume, "AdaptiveFutureBarRow.EnrichedUnknownVolume", day: "cumulative numerator");
        F("enriched_delta", "enriched buy - enriched sell volume.", "contracts", c => c.Bar.EnrichedDelta, "AdaptiveFutureBarRow.EnrichedDelta", day: "session_enriched_delta_cum");
        F("enriched_delta_ratio", "enriched delta / total bar volume.", "ratio", c => c.Bar.EnrichedDeltaRatio, "AdaptiveFutureBarRow.EnrichedDeltaRatio", day: "recomputed from cumulative numerator/denominator");
        F("fallback_share", "(strict unknown - enriched unknown) / bar volume: share classified only by the tick-rule fallback.", "ratio", c => c.Bar.Volume > 0 ? (double)(c.Bar.StrictUnknownVolume - c.Bar.EnrichedUnknownVolume) / c.Bar.Volume : null, "AdaptiveRollingStateRow.FallbackShare (bar-level analogue)", kind: "existing-on-read", day: "recomputed from cumulative unknown volumes");
        F("oi_open", "Futures open interest at the bar start (latest observation).", "contracts", c => c.Bar.OiOpen, "AdaptiveFutureBarRow.OiOpen", missing: "empty = no OI observation yet", day: "session_oi_start");
        F("oi_close", "Futures open interest at the bar end (latest observation).", "contracts", c => c.Bar.OiClose, "AdaptiveFutureBarRow.OiClose", missing: "empty = no OI observation", day: "latest value (a snapshot; never summed)");
        F("oi_change", "oi_close - oi_open.", "contracts", c => c.Bar.OiChange, "AdaptiveFutureBarRow.OiChange", missing: "empty = either end missing; 0 = measured zero change", day: "session_oi_change / since0930_oi_change = current - baseline");
        F("bid_end", "Best bid at the bar's last tick.", "index points", c => c.Bar.Bid, "AdaptiveFutureBarRow.Bid", missing: "empty = no quote", day: "not meaningful (snapshot quote)");
        F("ask_end", "Best ask at the bar's last tick.", "index points", c => c.Bar.Ask, "AdaptiveFutureBarRow.Ask", missing: "empty = no quote", day: "not meaningful (snapshot quote)");
        F("bid_qty_end", "Best bid quantity at the bar's last tick.", "contracts", c => c.Bar.BidQty, "AdaptiveFutureBarRow.BidQty", missing: "empty = no quote", day: "not meaningful (snapshot)");
        F("ask_qty_end", "Best ask quantity at the bar's last tick.", "contracts", c => c.Bar.AskQty, "AdaptiveFutureBarRow.AskQty", missing: "empty = no quote", day: "not meaningful (snapshot)");
        F("spread_end", "ask - bid at the bar's last tick.", "index points", c => c.Bar.Spread, "AdaptiveFutureBarRow.Spread", missing: "empty = no two-sided quote", day: "see fmicro_* for time-weighted book metrics");
        F("book_imbalance_end", "Level-1 book imbalance (bid qty - ask qty)/(bid qty + ask qty) at the bar's last tick (ExactAdaptiveBar.BookImbalance).", "ratio -1..+1", c => c.Bar.BookImbalance, "AdaptiveFutureBarRow.BookImbalance", missing: "empty = no quote", day: "time-weighted version: session_tob_time_mean (fmicro_tob_*)");
        F("microprice_end", "Cross-weighted micro price (ask x bidQty + bid x askQty)/(bidQty + askQty) at the bar's last tick.", "index points", c => c.Bar.Microprice, "AdaptiveFutureBarRow.Microprice", missing: "empty = no quote", day: "see fmicro_microdev_*");
        F("urgency_vps", "Urgency = bar volume / duration (contracts per second); undefined for zero duration. Derived on read by the dashboard, not persisted.", "contracts/second", c => AdaptiveMetricMath.Urgency(c.Bar.Volume, c.Bar.DurationSeconds), "(derived on read) AdaptiveGridProjection.Urgency", kind: "existing-on-read", missing: "empty = non-positive duration", weighting: "n/a", day: "session_urgency_vps = cumulative volume / elapsed seconds (not a mean of bar urgencies)");

        // ------------------------------------------------------------------ futures rolling
        void R(string name, string def, string units, Func<BarCtx, AdaptiveRollingState, object?> get, string props, string day = "", string kind = "existing")
            => A("froll_" + name, "futures-rolling", kind, "rolling-10-bars", def, units, SrcRolling, props, c => c.Roll is { } r ? get(c, r) : null,
                window: $"last 10 completed bars ({freeze.Definition.RollingWindowVolume} underlying quantity units = rolling window volume), including pre-09:30 bars", identity: "futures " + freeze.FutureToken,
                missing: "empty = fewer than 10 completed bars", day: day.Length == 0 ? "window metric: not averaged; day-to-date equivalent recomputed from the session price/flow path where meaningful" : day);

        R("window_bars", "Bars in the rolling window.", "bars", (c, r) => r.WindowBars, "AdaptiveRollingStateRow.WindowBars");
        R("window_volume", "Contracts in the rolling window.", "contracts", (c, r) => r.WindowVolume, "AdaptiveRollingStateRow.WindowVolume");
        R("elapsed_s", "End of the last bar minus start of the first bar of the window.", "seconds", (c, r) => r.ElapsedSeconds, "AdaptiveRollingStateRow.ElapsedSeconds");
        R("start_bar_seq", "First bar of the window.", "bar seq", (c, r) => r.StartBarSeq, "AdaptiveRollingStateRow.StartBarSeq");
        R("end_bar_seq", "Last bar of the window.", "bar seq", (c, r) => r.EndBarSeq, "AdaptiveRollingStateRow.EndBarSeq");
        R("start_price", "Open of the first bar of the window.", "index points", (c, r) => r.StartPrice, "AdaptiveRollingStateRow.StartPrice");
        R("end_price", "Close of the last bar of the window.", "index points", (c, r) => r.EndPrice, "AdaptiveRollingStateRow.EndPrice");
        R("high", "Highest high of the window.", "index points", (c, r) => r.High, "AdaptiveRollingStateRow.High");
        R("low", "Lowest low of the window.", "index points", (c, r) => r.Low, "AdaptiveRollingStateRow.Low");
        R("price_displacement", "end price - start price (dashboard 'Roll dPx').", "index points", (c, r) => r.PriceDisplacement, "AdaptiveRollingStateRow.PriceDisplacement");
        R("return_bps", "price displacement / start price x 10,000 (dashboard 'Return bps').", "basis points", (c, r) => r.ReturnBps, "AdaptiveRollingStateRow.ReturnBps");
        R("path_length", "Sum of |close-to-close moves| over the window starting from the first open.", "index points", (c, r) => r.PathLength, "AdaptiveRollingStateRow.PathLength");
        R("efficiency", "min(1, |displacement| / path length); 0 when the path is zero (dashboard 'Efficiency').", "ratio 0..1", (c, r) => r.Efficiency, "AdaptiveRollingStateRow.Efficiency", day: "session_efficiency / since0930_efficiency recomputed from the applicable bar-close path");
        R("signed_efficiency", "sign(displacement) x efficiency.", "ratio -1..+1", (c, r) => r.SignedEfficiency, "AdaptiveRollingStateRow.SignedEfficiency", day: "session_signed_efficiency / since0930_signed_efficiency");
        R("strict_buy_vol", "Window strict buy volume.", "contracts", (c, r) => r.StrictBuyVolume, "AdaptiveRollingStateRow.StrictBuyVolume");
        R("strict_sell_vol", "Window strict sell volume.", "contracts", (c, r) => r.StrictSellVolume, "AdaptiveRollingStateRow.StrictSellVolume");
        R("strict_unknown_vol", "Window strict unclassified volume.", "contracts", (c, r) => r.StrictUnknownVolume, "AdaptiveRollingStateRow.StrictUnknownVolume");
        R("strict_delta", "Window strict delta.", "contracts", (c, r) => r.StrictDelta, "AdaptiveRollingStateRow.StrictDelta");
        R("strict_quote_coverage", "(strict buy + sell)/window volume ('Roll quote cov').", "ratio 0..1", (c, r) => r.StrictQuoteCoverage, "AdaptiveRollingStateRow.StrictQuoteCoverage");
        R("strict_delta_ratio_total", "Window strict delta / window volume.", "ratio", (c, r) => r.StrictDeltaRatioTotal, "AdaptiveRollingStateRow.StrictDeltaRatioTotal");
        R("strict_delta_ratio_classified", "Window strict delta / classified volume; empty when nothing was classified.", "ratio", (c, r) => r.StrictDeltaRatioClassified, "AdaptiveRollingStateRow.StrictDeltaRatioClassified");
        R("enriched_buy_vol", "Window enriched buy volume.", "contracts", (c, r) => r.EnrichedBuyVolume, "AdaptiveRollingStateRow.EnrichedBuyVolume");
        R("enriched_sell_vol", "Window enriched sell volume.", "contracts", (c, r) => r.EnrichedSellVolume, "AdaptiveRollingStateRow.EnrichedSellVolume");
        R("enriched_unknown_vol", "Window enriched unclassified volume.", "contracts", (c, r) => r.EnrichedUnknownVolume, "AdaptiveRollingStateRow.EnrichedUnknownVolume");
        R("enriched_delta", "Window enriched delta.", "contracts", (c, r) => r.EnrichedDelta, "AdaptiveRollingStateRow.EnrichedDelta");
        R("enriched_delta_ratio", "Window enriched delta / window volume.", "ratio", (c, r) => r.EnrichedDeltaRatio, "AdaptiveRollingStateRow.EnrichedDeltaRatio");
        R("fallback_share", "(strict unknown - enriched unknown)/window volume.", "ratio", (c, r) => r.FallbackShare, "AdaptiveRollingStateRow.FallbackShare");
        R("oi_start", "OI at the window start (open interest of the first bar's open).", "contracts", (c, r) => r.OiStart, "AdaptiveRollingStateRow.OiStart");
        R("oi_end", "OI at the window end.", "contracts", (c, r) => r.OiEnd, "AdaptiveRollingStateRow.OiEnd");
        R("oi_change", "OI end - OI start ('Roll OI delta').", "contracts", (c, r) => r.OiChange, "AdaptiveRollingStateRow.OiChange");
        R("oi_change_pct", "OI change / OI start (fraction, not percent).", "fraction", (c, r) => r.OiChangePct, "AdaptiveRollingStateRow.OiChangePct");
        R("volume_per_second", "Window volume / elapsed seconds ('Vol/sec').", "contracts/second", (c, r) => r.VolumePerSecond, "AdaptiveRollingStateRow.VolumePerSecond", day: "session_urgency_vps / since0930_urgency_vps");
        R("trade_updates", "Trade updates in the window.", "count", (c, r) => r.TradeUpdates, "AdaptiveRollingStateRow.TradeUpdates");
        R("window_range", "High - low of the window.", "index points", (c, r) => r.WindowRange, "AdaptiveRollingStateRow.WindowRange");
        R("price_direction", "Sign of the window displacement.", "-1/0/+1", (c, r) => r.PriceDirection, "AdaptiveRollingStateRow.PriceDirection");
        R("strict_delta_direction", "Sign of the window strict delta.", "-1/0/+1", (c, r) => r.StrictDeltaDirection, "AdaptiveRollingStateRow.StrictDeltaDirection");
        R("enriched_delta_direction", "Sign of the window enriched delta.", "-1/0/+1", (c, r) => r.EnrichedDeltaDirection, "AdaptiveRollingStateRow.EnrichedDeltaDirection");
        R("price_strict_agree", "Price direction and strict-delta direction agree (empty when either is zero).", "boolean", (c, r) => r.PriceStrictDeltaAgree, "AdaptiveRollingStateRow.PriceStrictDeltaAgree");
        R("price_enriched_agree", "Price direction and enriched-delta direction agree.", "boolean", (c, r) => r.PriceEnrichedDeltaAgree, "AdaptiveRollingStateRow.PriceEnrichedDeltaAgree");

        void FlowCol(string name, string def, string units, Func<BarCtx, object?> get, string props, string day = "")
            => A("froll_" + name, "futures-rolling", "existing", "rolling-10-bars", def, units, SrcRolling, props, get, window: "current window versus the previous window (one bar earlier)",
                identity: "futures " + freeze.FutureToken, missing: "empty = needs two consecutive rolling windows", day: day.Length == 0 ? "change between consecutive windows: not averaged" : day);

        FlowCol("strict_delta_change", "Rolling strict delta minus the previous window's.", "contracts", c => c.Flow.RollingStrictDeltaChange, "AdaptiveRollingStateRow.RollingStrictDeltaChange");
        FlowCol("strict_abs_delta_change", "|rolling strict delta| minus the previous window's ('|Strict| delta').", "contracts", c => c.Flow.RollingStrictAbsDeltaChange, "AdaptiveRollingStateRow.RollingStrictAbsDeltaChange");
        FlowCol("enriched_delta_change", "Rolling enriched delta minus the previous window's ('Enriched dchg').", "contracts", c => c.Flow.RollingEnrichedDeltaChange, "AdaptiveRollingStateRow.RollingEnrichedDeltaChange");
        FlowCol("oi_change_pct_change", "Rolling OI change % minus the previous window's.", "fraction", c => c.Flow.RollingOiChangePctChange, "AdaptiveRollingStateRow.RollingOiChangePctChange");
        FlowCol("strict_dominance_evolution", "Label describing how strict-delta dominance evolved ('Evolution').", "label", c => c.Flow.StrictDominanceEvolution, "AdaptiveRollingStateRow.StrictDominanceEvolution", day: "categorical: exported as a label, no numeric average");
        FlowCol("is_strong", "Strong-state flag from the adaptive state machine (needs the strong threshold).", "boolean", c => c.Flow.IsStrong, "AdaptiveRollingStateRow.IsStrong", day: "categorical state: label only");
        FlowCol("weakening_sequence", "Weakening sequence counter of the state machine.", "integer", c => c.Flow.WeakeningSequence, "AdaptiveRollingStateRow.WeakeningSequence", day: "categorical state: label only");
        FlowCol("strong_base_bar_seq", "Bar that established the strong base.", "bar seq", c => c.Flow.StrongBaseBarSeq, "AdaptiveRollingStateRow.StrongBaseBarSeq");
        FlowCol("weak1_bar_seq", "Bar of the first weakening.", "bar seq", c => c.Flow.Weak1BarSeq, "AdaptiveRollingStateRow.Weak1BarSeq");
        FlowCol("state", "Adaptive state label (Normal / Strong / Weak1 / Weak2). With no frozen strong threshold (strong_status = uncalibrated) every label is Normal and carries no information.", "label", c => c.Flow.State.ToString(), "AdaptiveRollingStateRow.State", day: "categorical state: label only");

        // ------------------------------------------------------------------ futures microstructure sidecar
        void M(string name, string def, string units, Func<FuturesMicrostructureBar, object?> get, string props, string day = "", string weighting = "n/a")
            => A("fmicro_" + name, "futures-microstructure", "existing", "current-bar", def, units, SrcMicro, props, c => c.Micro is { } m ? get(m) : null, window: "this completed bar (start, end]",
                identity: "futures " + freeze.FutureToken + " level-1 book", weighting: weighting, missing: "empty = no valid book data in the bar (never zero)", day: day);

        M("tob_start", "Top-of-book imbalance (bidQty-askQty)/(bidQty+askQty) at the bar start state.", "ratio -1..+1", m => m.TobStart, "AdaptiveFuturesSupplementalRow.TobStart");
        M("tob_time_weighted", "Time-weighted mean top-of-book imbalance over the bar.", "ratio -1..+1", m => m.TobTimeWeighted, "AdaptiveFuturesSupplementalRow.TobTimeWeighted", day: "session_tob_time_mean = sum(value x usable seconds)/sum(usable seconds)", weighting: "usable seconds of the bar");
        M("tob_end", "Top-of-book imbalance at the bar end state.", "ratio -1..+1", m => m.TobEnd, "AdaptiveFuturesSupplementalRow.TobEnd");
        M("tob_change", "tob_end - tob_start.", "ratio", m => m.TobChange, "AdaptiveFuturesSupplementalRow.TobChange", day: "not meaningful as a day sum");
        M("tob_min", "Minimum top-of-book imbalance during the bar.", "ratio", m => m.TobMin, "AdaptiveFuturesSupplementalRow.TobMin");
        M("tob_max", "Maximum top-of-book imbalance during the bar.", "ratio", m => m.TobMax, "AdaptiveFuturesSupplementalRow.TobMax");
        M("microdev_start", "Micro price minus mid at the bar start state.", "index points", m => m.MicroDevStart, "AdaptiveFuturesSupplementalRow.MicroDevStart");
        M("microdev_time_weighted", "Time-weighted micro price minus mid over the bar.", "index points", m => m.MicroDevTimeWeighted, "AdaptiveFuturesSupplementalRow.MicroDevTimeWeighted", day: "session_microdev_time_mean", weighting: "usable seconds of the bar");
        M("microdev_end", "Micro price minus mid at the bar end state.", "index points", m => m.MicroDevEnd, "AdaptiveFuturesSupplementalRow.MicroDevEnd");
        M("microdev_change", "microdev_end - microdev_start.", "index points", m => m.MicroDevChange, "AdaptiveFuturesSupplementalRow.MicroDevChange", day: "not meaningful as a day sum");
        M("ofi", "Order-flow imbalance of the futures level-1 book over the bar (contracts); empty unless a valid book transition occurred.", "contracts", m => m.Ofi, "AdaptiveFuturesSupplementalRow.Ofi", day: "session_ofi_cum = sum over bars with a value");
        M("gross_ofi", "SUM of |e_i| over the same valid book transitions as fmicro_ofi (futures-micro-v3 GrossOfi); the denominator of the OFI ratio.", "contracts", m => m.GrossOfi, "AdaptiveFuturesSupplementalRow.GrossOfi", day: "cumulative denominator of the OFI ratio");
        M("ofi_transitions", "Number of valid book transitions used for OFI.", "count", m => m.OfiTransitions, "AdaptiveFuturesSupplementalRow.OfiTransitions");
        M("book_state_changes", "Unique book states seen in the bar.", "count", m => m.BookStateChanges, "AdaptiveFuturesSupplementalRow.BookStateChanges");
        M("invalid_book_events", "Book events rejected as invalid.", "count", m => m.InvalidBookEvents, "AdaptiveFuturesSupplementalRow.InvalidBookEvents");
        M("valid_book_s", "Seconds of the bar with a structurally valid book.", "seconds", m => m.ValidBookSeconds, "AdaptiveFuturesSupplementalRow.ValidBookSeconds", day: "session_valid_book_share");
        M("invalid_book_s", "Seconds of the bar with an invalid book.", "seconds", m => m.InvalidBookSeconds, "AdaptiveFuturesSupplementalRow.InvalidBookSeconds");
        M("tob_usable_s", "Seconds with a usable TOB value.", "seconds", m => m.TobUsableSeconds, "AdaptiveFuturesSupplementalRow.TobUsableSeconds");
        M("microdev_usable_s", "Seconds with a usable micro-deviation value.", "seconds", m => m.MicroDevUsableSeconds, "AdaptiveFuturesSupplementalRow.MicroDevUsableSeconds");

        // ------------------------------------------------------------------ basis (no spot instrument in this dataset)
        const string basisReason = "futures-minus-spot basis needs the frozen spot instrument (NSE:26000) and a spot tick at most 5 s old at the bar boundary";
        void B(string name, string def, string units, Func<FuturesBasisBar, object?> get, string props)
            => A("basis_" + name, "futures-basis", "existing", "current-bar", def, units, SrcBasis, props, c => c.Basis is { } b ? get(b) : null, window: "this completed bar", identity: "futures minus NIFTY spot",
                missing: "empty = no spot on this date, or the spot is older than 5 s at the boundary (never zero): " + basisReason, day: "mean of the usable per-bar deltas where meaningful");

        B("start", "Basis at the bar start state (usable only with a spot at most 5 s old).", "index points", b => b.BasisStart, "AdaptiveBasisSupplementalRow.BasisStart");
        B("time_weighted", "Time-weighted basis over the bar.", "index points", b => b.BasisTimeWeighted, "AdaptiveBasisSupplementalRow.BasisTimeWeighted");
        B("end", "Basis at the bar end state.", "index points", b => b.BasisEnd, "AdaptiveBasisSupplementalRow.BasisEnd");
        B("delta", "Change of basis over the bar (dashboard 'dBasis').", "index points", b => b.DeltaBasis, "AdaptiveBasisSupplementalRow.DeltaBasis");
        B("spot_age_start_s", "Age of the spot at the bar start.", "seconds", b => b.SpotAgeStartSeconds, "AdaptiveBasisSupplementalRow.SpotAgeStartSeconds");
        B("spot_age_end_s", "Age of the spot at the bar end ('Spot age end s').", "seconds", b => b.SpotAgeEndSeconds, "AdaptiveBasisSupplementalRow.SpotAgeEndSeconds");
        B("spot_age_max_s", "Maximum spot age in the bar.", "seconds", b => b.SpotAgeMaxSeconds, "AdaptiveBasisSupplementalRow.SpotAgeMaxSeconds");
        B("state_changes", "Basis state changes in the bar.", "count", b => b.BasisStateChanges, "AdaptiveBasisSupplementalRow.BasisStateChanges");
        B("covered_s", "Seconds covered by a usable basis ('Basis covered s').", "seconds", b => b.CoveredSeconds, "AdaptiveBasisSupplementalRow.CoveredSeconds");
        B("uncovered_s", "Seconds without a usable basis.", "seconds", b => b.UncoveredSeconds, "AdaptiveBasisSupplementalRow.UncoveredSeconds");
        A("basis_status", "futures-basis", "existing", "current-bar", "Boundary status of the basis observation (Usable / NoState / StaleStart / StaleEnd / StaleBoth); 'Unavailable' when no basis observation exists.", "label", SrcBasis,
            "AdaptiveBasisSupplementalRow.Status", c => c.Basis?.Status ?? "Unavailable", missing: "never empty", day: "categorical");
        A("basis_unavailable_reason", "futures-basis", "context", "identity", "Why the basis columns are empty (or partly empty).", "text", ctx, "", c => c.Freeze.SpotToken is null ? "no spot ticks (NSE:26000) recorded on this date: " + basisReason : c.Basis is null ? "no basis observation" : c.Basis.Status == FuturesBasisBar.StatusUsable ? null : "boundary not usable (" + c.Basis.Status + "): " + basisReason, missing: "empty = usable boundaries");

        // ------------------------------------------------------------------ option band (changing ATM +-2), per side
        const string bandIdentity = "ATM+-2 band: 5 strikes of the side around the synthetic ATM strike chosen at the bar start; RE-CENTRES between bars (a changing basket)";
        void Band(string side, OptionType type)
        {
            var p = side == "ce" ? "band_ce_" : "band_pe_";
            Func<BarCtx, OptionBandSideMetrics?> m = c => type == OptionType.Call ? c.Band.Call : c.Band.Put;
            Func<BarCtx, OptionBandRollingMetrics?> r = c => type == OptionType.Call ? c.Band.CallRolling : c.Band.PutRolling;
            var name = side.ToUpperInvariant();

            void X(string n, string def, string units, Func<BarCtx, object?> get, string props, string scope = "current-bar", string window = "this completed bar", string day = "", string kind = "existing", string weighting = "n/a")
                => A(p + n, "options-band", kind, scope, name + " band: " + def, units, SrcBand, props, get, window: window, identity: bandIdentity, weighting: weighting,
                    missing: scope == "rolling-10-bars" ? "empty = band unavailable or fewer than 10 consecutive bars with a band" : "empty = band unavailable for this bar (the persisted row stores 0; the export never fills zero)",
                    day: day.Length == 0 ? "changing basket: cumulative numerators/ratios provided as session_band_* (explicitly not a fixed basket)" : day);

            var rowProp = "AdaptiveOptionBandBarRow.";
            X("premium_index_open", "sum of the five contract mids at the bar start (the 'premium index').", "premium points", c => m(c)?.PremiumIndexOpen, rowProp + "BandPremiumIndexOpen", day: "not meaningful across re-centres");
            X("premium_index_close", "sum of the five contract mids at the bar end.", "premium points", c => m(c)?.PremiumIndexClose, rowProp + "BandPremiumIndexClose", day: "not meaningful across re-centres");
            X("bar_price_change", "close - open of the premium index (dashboard 'ΔPx').", "premium points", c => m(c)?.BarPriceChange, rowProp + "BarBandPriceChange", day: "not meaningful across re-centres (different contracts)");
            X("bar_return_pct", "100 x price change / premium index open.", "percent", c => m(c)?.PremiumIndexOpen is > 0 && m(c)?.BarPriceChange is { } d ? 100d * d / m(c)!.PremiumIndexOpen!.Value : null, rowProp + "BarBandReturnPct", kind: "existing-on-read", day: "not meaningful across re-centres");
            X("roll_price_change", "sum of the last 10 bars' price changes.", "premium points", c => r(c)?.RollingBandPriceChange, rowProp + "RollingBandPriceChange", scope: "rolling-10-bars", window: "last 10 bars of the band (each bar's own band)");
            X("roll_return_pct", "sum of 100 x bar change / premium index open over 10 bars.", "percent", c => r(c)?.RollingReturnPct, rowProp + "RollingReturnPct", scope: "rolling-10-bars", window: "last 10 bars of the band");
            X("roll_efficiency", "min(1, |rolling price change| / sum |bar changes|).", "ratio 0..1", c => r(c)?.RollingEfficiency, rowProp + "RollingEfficiency", scope: "rolling-10-bars", window: "last 10 bars of the band");

            foreach (var (meas, label) in new[] { ("contract", "contract quantity"), ("notional", "premium notional (price x quantity)") })
            {
                bool k = meas == "contract";
                var u = k ? "contracts" : "premium x contracts";
                var rp = rowProp + (k ? "Contract" : "Notional");
                X(meas + "_total", $"total traded {label} of the five contracts.", u, c => k ? m(c)?.ContractTotalQuantity : m(c)?.NotionalTotal, rp + (k ? "TotalQuantity" : "Total"), day: $"session_band_{side}_{meas}_total_cum");
                X(meas + "_strict_buy", $"strict-buy {label}.", u, c => k ? m(c)?.ContractStrictBuy : m(c)?.NotionalStrictBuy, rp + "StrictBuy", day: "cumulative numerator");
                X(meas + "_strict_sell", $"strict-sell {label}.", u, c => k ? m(c)?.ContractStrictSell : m(c)?.NotionalStrictSell, rp + "StrictSell", day: "cumulative numerator");
                X(meas + "_strict_unknown", $"strict-unclassified {label}.", u, c => k ? m(c)?.ContractStrictUnknown : m(c)?.NotionalStrictUnknown, rp + "StrictUnknown");
                X(meas + "_strict_delta", $"strict buy - strict sell {label}.", u, c => k ? m(c)?.ContractStrictDelta : m(c)?.NotionalStrictDelta, rp + "StrictDelta", day: $"session_band_{side}_{meas}_strict_delta_cum");
                X(meas + "_strict_delta_ratio_total", "strict delta / total (dashboard 'strict r').", "ratio", c => k ? m(c)?.ContractStrictDeltaRatioTotal : m(c)?.NotionalStrictDeltaRatioTotal, rp + "StrictDeltaRatioTotal", day: "recomputed from cumulative numerator/denominator");
                X(meas + "_strict_coverage", "classified share of the total (dashboard 'cov').", "ratio 0..1", c => k ? m(c)?.ContractStrictCoverage : m(c)?.NotionalStrictCoverage, rp + "StrictCoverage", day: "recomputed from cumulative classified/total");
                X(meas + "_enriched_buy", $"enriched-buy {label}.", u, c => k ? m(c)?.ContractEnrichedBuy : m(c)?.NotionalEnrichedBuy, rp + "EnrichedBuy", day: "cumulative numerator");
                X(meas + "_enriched_sell", $"enriched-sell {label}.", u, c => k ? m(c)?.ContractEnrichedSell : m(c)?.NotionalEnrichedSell, rp + "EnrichedSell", day: "cumulative numerator");
                X(meas + "_enriched_unknown", $"enriched-unclassified {label}.", u, c => k ? m(c)?.ContractEnrichedUnknown : m(c)?.NotionalEnrichedUnknown, rp + "EnrichedUnknown");
                X(meas + "_enriched_delta", $"enriched buy - sell {label}.", u, c => k ? m(c)?.ContractEnrichedDelta : m(c)?.NotionalEnrichedDelta, rp + "EnrichedDelta", day: $"session_band_{side}_{meas}_enriched_delta_cum");
                X(meas + "_enriched_delta_ratio", "enriched delta / total (dashboard 'enrich r').", "ratio", c => k ? m(c)?.ContractEnrichedDeltaRatio : m(c)?.NotionalEnrichedDeltaRatio, rp + "EnrichedDeltaRatio", day: "recomputed from cumulative numerator/denominator");
                X(meas + "_roll_strict_delta", "rolling-10 strict delta.", u, c => k ? r(c)?.ContractStrictDelta : r(c)?.NotionalStrictDelta, rp + "RollingStrictDelta", scope: "rolling-10-bars", window: "last 10 bars of the band");
                X(meas + "_roll_strict_abs_delta_change", "change of |rolling strict delta| versus the previous window.", u, c => k ? r(c)?.ContractStrictAbsDeltaChange : r(c)?.NotionalStrictAbsDeltaChange, rp + "RollingStrictAbsDeltaChange", scope: "rolling-10-bars", window: "last 10 bars of the band");
                X(meas + "_roll_strict_delta_ratio_total", "rolling-10 strict delta / rolling total (dashboard 'roll strict').", "ratio", c => k ? r(c)?.ContractStrictDeltaRatioTotal : r(c)?.NotionalStrictDeltaRatioTotal, rp + "RollingStrictDeltaRatioTotal", scope: "rolling-10-bars", window: "last 10 bars of the band");
                X(meas + "_roll_strict_coverage", "rolling-10 classified share.", "ratio 0..1", c => k ? r(c)?.ContractStrictCoverage : r(c)?.NotionalStrictCoverage, rp + "RollingStrictCoverage", scope: "rolling-10-bars", window: "last 10 bars of the band");
                X(meas + "_roll_enriched_delta", "rolling-10 enriched delta.", u, c => k ? r(c)?.ContractEnrichedDelta : r(c)?.NotionalEnrichedDelta, rp + "RollingEnrichedDelta", scope: "rolling-10-bars", window: "last 10 bars of the band");
                X(meas + "_roll_enriched_delta_change", "change of rolling enriched delta versus the previous window.", u, c => k ? r(c)?.ContractEnrichedDeltaChange : r(c)?.NotionalEnrichedDeltaChange, rp + "RollingEnrichedDeltaChange", scope: "rolling-10-bars", window: "last 10 bars of the band");
                X(meas + "_roll_enriched_delta_ratio", "rolling-10 enriched delta / rolling total (dashboard 'roll enrich').", "ratio", c => k ? r(c)?.ContractEnrichedDeltaRatio : r(c)?.NotionalEnrichedDeltaRatio, rp + "RollingEnrichedDeltaRatio", scope: "rolling-10-bars", window: "last 10 bars of the band");
                X(meas + "_roll_activity_per_s", "rolling-10 traded quantity per second ('activity/s').", k ? "contracts/second" : "premium x contracts/second", c => k ? r(c)?.ContractActivityPerSecond : r(c)?.NotionalActivityPerSecond, rp + "RollingActivityPerSecond", scope: "rolling-10-bars", window: "last 10 bars of the band");
            }

            X("bar_trade_updates", "trade updates across the five contracts in the bar.", "count", c => m(c)?.TradeUpdates, rowProp + "BarTradeUpdates");
            X("roll_trade_updates", "trade updates across the five contracts in the rolling window.", "count", c => r(c)?.TradeUpdates, rowProp + "RollingTradeUpdates", scope: "rolling-10-bars", window: "last 10 bars of the band");
            X("oi_open", "sum of the five contracts' open interest at the bar start; empty unless all five have a value.", "contracts", c => m(c)?.OiOpen, rowProp + "BandOiOpen", scope: "bar-end-snapshot", day: "OI snapshot: latest value only (never summed over time); see since0930_band_*_oi_change_same_tokens");
            X("oi_close", "sum of the five contracts' open interest at the bar end; empty unless all five have a value.", "contracts", c => m(c)?.OiClose, rowProp + "BandOiClose", scope: "bar-end-snapshot", day: "OI snapshot: latest value only (never summed over time)");
            X("bar_oi_change", "oi_close - oi_open of the band.", "contracts", c => m(c)?.OiChange, rowProp + "BarOiChange", day: "not summed across re-centres; see same-token OI change since 09:30");
            X("bar_oi_change_pct", "bar OI change / OI open (fraction).", "fraction", c => m(c)?.OiChangePct, rowProp + "BarOiChangePct", day: "not meaningful across re-centres");
            X("roll_oi_change", "rolling-10 band OI change.", "contracts", c => r(c)?.OiChange, rowProp + "RollingOiChange", scope: "rolling-10-bars", window: "last 10 bars of the band");
            X("roll_oi_change_pct", "rolling-10 band OI change / its starting OI (fraction).", "fraction", c => r(c)?.OiChangePct, rowProp + "RollingOiChangePct", scope: "rolling-10-bars", window: "last 10 bars of the band");
            X("premium_notional_oi_close", "sum over the five contracts of OI x lot size x mid at the bar end.", "premium x contracts", c => m(c)?.PremiumNotionalOiClose, rowProp + "PremiumNotionalOiAtClose", scope: "bar-end-snapshot", day: "snapshot: never summed over time");
            X("premium_notional_oi_change", "premium-notional OI close - open.", "premium x contracts", c => m(c)?.PremiumNotionalOiChange, rowProp + "PremiumNotionalOiChange", day: "not meaningful across re-centres");
            X("max_quote_age_s", "oldest quote used for the band at the bar end (OptionBandSideMetrics.MaxQuoteAgeSeconds).", "seconds", c => m(c)?.MaxQuoteAgeSeconds, "(OptionBandSideMetrics.MaxQuoteAgeSeconds; not persisted in the band row)", scope: "bar-end-snapshot", day: "freshness indicator: not averaged");
        }

        Band("ce", OptionType.Call);
        Band("pe", OptionType.Put);

        A("band_unavailable_reason", "options-band", "existing", "current-bar", "Why the band metrics are unavailable for this bar (OptionBandBarResult.UnavailableReason).", "text", SrcBand, "AdaptiveOptionBandBarRow.UnavailableReason", c => c.Band.Call is null || c.Band.Put is null ? c.Band.UnavailableReason : null, missing: "empty = band available");
        A("band_center_strike", "options-band", "existing", "current-bar", "Centre (synthetic ATM) strike of the band chosen at the bar start.", "index points", SrcBand, "AdaptiveOptionBandBarRow.CenterStrike", c => c.Band.Selection?.CenterStrike, identity: "ATM+-2 band", missing: "empty = no band", day: "changing basket: see band_basket_id");
        A("band_strikes", "options-band", "existing", "current-bar", "The five strikes of the band, ascending, semicolon separated.", "list", SrcBand, "AdaptiveOptionBandBarRow.BandStrikes", c => c.Band.Selection is { } s ? string.Join(';', s.Strikes.Select(x => x.ToString("R", CultureInfo.InvariantCulture))) : null, identity: "ATM+-2 band", missing: "empty = no band");
        A("band_rolled", "options-band", "existing", "current-bar", "The band centre differs from the previous bar's band (re-centred).", "boolean", SrcBand, "AdaptiveOptionBandBarRow.BandRolled", c => c.Band.Selection is null ? null : c.Band.BandRolled, identity: "ATM+-2 band", missing: "empty = no band", day: "session_band_recentres_count");
        A("band_synthetic_underlying", "options-band", "existing", "current-bar", "Synthetic weekly underlying (put-call parity forward) used to choose the band at the bar start.", "index points", SrcBand, "OptionBandSelection.SyntheticUnderlying (not persisted)", c => c.Band.Selection?.SyntheticUnderlying, missing: "empty = no band");

        // relative CE - PE (dashboard BOTH view)
        void Rel(string name, string def, string units, Func<BarCtx, double?> ce, Func<BarCtx, double?> pe, string scope = "current-bar", string day = "")
            => A("band_rel_" + name, "options-band-relative", "existing-on-read", scope, "CE minus PE: " + def + " (a RELATIVE difference of two ratios, not an absolute flow; interpret the component signs separately).", units, "Dashboard AdaptiveObserverPanel Relative(a,b)", "(derived on read)",
                c => ce(c) is { } a && pe(c) is { } b ? a - b : null, window: scope == "rolling-10-bars" ? "last 10 bars of the band" : "this completed bar", identity: bandIdentity, missing: "empty = either side unavailable", day: day.Length == 0 ? "recomputed from the cumulative per-side ratios (session_band_rel_*)" : day);

        Rel("contract_strict_ratio", "contract strict delta ratio", "ratio", c => c.Band.Call?.ContractStrictDeltaRatioTotal, c => c.Band.Put?.ContractStrictDeltaRatioTotal);
        Rel("notional_strict_ratio", "notional strict delta ratio", "ratio", c => c.Band.Call?.NotionalStrictDeltaRatioTotal, c => c.Band.Put?.NotionalStrictDeltaRatioTotal);
        Rel("contract_enriched_ratio", "contract enriched delta ratio", "ratio", c => c.Band.Call?.ContractEnrichedDeltaRatio, c => c.Band.Put?.ContractEnrichedDeltaRatio);
        Rel("notional_enriched_ratio", "notional enriched delta ratio", "ratio", c => c.Band.Call?.NotionalEnrichedDeltaRatio, c => c.Band.Put?.NotionalEnrichedDeltaRatio);
        Rel("contract_roll_strict_ratio", "rolling contract strict ratio", "ratio", c => c.Band.CallRolling?.ContractStrictDeltaRatioTotal, c => c.Band.PutRolling?.ContractStrictDeltaRatioTotal, "rolling-10-bars");
        Rel("notional_roll_strict_ratio", "rolling notional strict ratio", "ratio", c => c.Band.CallRolling?.NotionalStrictDeltaRatioTotal, c => c.Band.PutRolling?.NotionalStrictDeltaRatioTotal, "rolling-10-bars");
        Rel("roll_oi_change_pct", "rolling band OI change fraction", "fraction", c => c.Band.CallRolling?.OiChangePct, c => c.Band.PutRolling?.OiChangePct, "rolling-10-bars", "not summed; OI snapshot logic");
        Rel("bar_coverage_contract", "contract strict coverage", "ratio", c => c.Band.Call?.ContractStrictCoverage, c => c.Band.Put?.ContractStrictCoverage);

        // ------------------------------------------------------------------ residual (fixed 09:30 baskets)
        foreach (var (variant, tag, label) in new[] { (ResidualVariant.Atm, "atm", "ATM (centre CE + centre PE frozen at 09:30)"), (ResidualVariant.AtmPlusMinus2, "band", "ATM+-2 (5 CE + 5 PE frozen at 09:30)") })
        {
            var pr = "resid_" + tag + "_";
            var identity = $"fixed 09:30 basket {label}; strikes/contracts NEVER change during the session";

            void Z(string n, string def, string units, Func<BarCtx, ResidualBarResult?, object?> get, string props, string kind = "existing", string day = "", string weighting = "n/a")
                => A(pr + n, "residual-fixed-0930", kind, "since-anchor-0930", def, units, SrcResid, props, c => get(c, Resid(c, variant)), window: "bar-end snapshot relative to the frozen 09:30 anchor",
                    identity: identity, weighting: weighting, missing: "empty = residual unavailable (anchor not complete, stale/missing quotes); the persisted row stores 0 for unavailable readings, the export never does",
                    day: day.Length == 0 ? $"since0930_resid_{tag}_* expanding bar mean and time mean of valid readings, with observation counts" : day);

            var rr = "AdaptiveOptionResidualBarRow.";
            A(pr + "available", "residual-fixed-0930", "existing", "since-anchor-0930", "Residual reading exists for this bar and variant.", "boolean", SrcResid, rr + "IsAvailable", c => Resid(c, variant)?.IsAvailable ?? false, identity: identity, missing: "never empty");
            A(pr + "unavailable_reason", "residual-fixed-0930", "existing", "since-anchor-0930", "Reason the residual is unavailable (the observer emits no residual result at all before the 09:30 anchor completes).", "text", SrcResid, rr + "UnavailableReason", c => Resid(c, variant) is { } x ? x.UnavailableReason : "no residual result before the 09:30 anchor completes", identity: identity, missing: "empty = available");
            Z("center_strike", "centre strike of the frozen basket.", "index points", (c, x) => x?.Reading?.CenterStrike, rr + "CenterStrike", day: "constant");
            Z("future_change_from_0930", "futures price now minus the futures price at 09:30 ('Future d09:30').", "index points", (c, x) => x?.Reading?.FutureChangeFrom0930, rr + "FutureChangeFrom0930", day: "equals session price change since the 09:30 anchor (see since0930_change_pts)");
            Z("modeled_weekly_underlying", "synthetic weekly underlying = synthetic at 09:30 + futures change since 09:30.", "index points", (c, x) => x?.Reading?.ModeledWeeklyUnderlying, rr + "ModeledWeeklyUnderlying");
            Z("ce_actual", "actual call basket premium (sum of two-sided mids).", "premium points", (c, x) => x?.Reading?.CEActual, rr + "CEActual", day: "snapshot");
            Z("ce_expected", "model call basket premium (futures-implied underlying, IV frozen at 09:30, decayed time).", "premium points", (c, x) => x?.Reading?.CEExpected, rr + "CEExpected", day: "snapshot");
            Z("ce_actual_change", "actual call premium minus its 09:30 value.", "premium points", (c, x) => x?.Reading?.CEActualChange, rr + "CEActualChange");
            Z("ce_expected_change", "model call premium minus its 09:30 value.", "premium points", (c, x) => x?.Reading?.CEExpectedChange, rr + "CEExpectedChange");
            Z("ce_residual", "actual - model change for the call basket.", "premium points", (c, x) => x?.Reading?.CEResidual, rr + "CEResidual");
            Z("ce_residual_pct", "call residual as percent of the basket's summed 09:30 premium ('CE Res %').", "percent", (c, x) => x?.Reading?.CEResidualPct, rr + "CEResidualPct", weighting: "expanding bar mean and bar-duration-weighted mean provided");
            Z("pe_actual", "actual put basket premium.", "premium points", (c, x) => x?.Reading?.PEActual, rr + "PEActual", day: "snapshot");
            Z("pe_expected", "model put basket premium.", "premium points", (c, x) => x?.Reading?.PEExpected, rr + "PEExpected", day: "snapshot");
            Z("pe_actual_change", "actual put premium minus its 09:30 value.", "premium points", (c, x) => x?.Reading?.PEActualChange, rr + "PEActualChange");
            Z("pe_expected_change", "model put premium minus its 09:30 value.", "premium points", (c, x) => x?.Reading?.PEExpectedChange, rr + "PEExpectedChange");
            Z("pe_residual", "actual - model change for the put basket.", "premium points", (c, x) => x?.Reading?.PEResidual, rr + "PEResidual");
            Z("pe_residual_pct", "put residual as percent of the basket's summed 09:30 premium ('PE Res %').", "percent", (c, x) => x?.Reading?.PEResidualPct, rr + "PEResidualPct");
            Z("directional_residual_pct", "CE residual % - PE residual % ('Directional Res %'; positive = calls richer than puts).", "percent points", (c, x) => x?.Reading?.DirectionalResidualPct, rr + "DirectionalResidualPct");
            Z("residual_delta_legacy_bridged", "legacy persisted directional residual delta; BRIDGES unavailable bars (dashboard diagnostic 'Legacy Bridged Directional Delta').", "percent points", (c, x) => x?.ResidualDelta, rr + "ResidualDelta", day: "not meaningful (gap-bridged); use the adjacent-bar delta");
            Z("residual_direction", "sign of the directional residual delta (-1/0/+1; UP/DOWN/NEUTRAL).", "-1/0/+1", (c, x) => x?.IsAvailable == true ? x.ResidualDirection : null, rr + "ResidualDirection", day: "categorical: label only");
            Z("futures_rolling_direction", "sign of the futures rolling displacement at this bar.", "-1/0/+1", (c, x) => x?.IsAvailable == true ? x.FuturesRollingDirection : null, rr + "FuturesRollingDirection", day: "categorical: label only");
            Z("relationship", "relation between residual direction and futures direction (dashboard 'Relation').", "label", (c, x) => x?.IsAvailable == true ? x.Relationship : null, rr + "Relationship", day: "categorical: label only");
            Z("common_residual_pct", "common (CE+PE) residual percent (dashboard diagnostic 'Common residual %').", "percent", (c, x) => x?.Reading?.CommonResidualPct, rr + "CommonResidualPct");
            Z("max_quote_age_s", "oldest quote among the basket at the bar end ('Quote Age').", "seconds", (c, x) => x?.Reading?.MaxQuoteAgeSeconds, rr + "MaxQuoteAgeSeconds", day: "freshness indicator: not averaged");

            void D(string n, string def, string units, Func<ResidualDerivedPoint, double?> sel, string day = "")
                => A(pr + n, "residual-fixed-0930", "existing-on-read", "since-anchor-0930", def + " (AdaptiveResidualProjection: ADJACENT-bar semantics, empty unless the previous bar had an available residual).", units,
                    "AdaptiveResidualProjection.Derive (Dashboard 'Res d%' columns)", "(derived on read)", c => c.Extra.TryGetValue("derived_" + tag, out var o) && o is ResidualDerivedPoint p ? sel(p) : null,
                    window: "adjacent bars", identity: identity, missing: "empty = previous bar unavailable or baselines missing", day: day.Length == 0 ? $"since0930_resid_{tag}_* expanding means where a mean is meaningful" : day);

            D("ce_residual_delta_pct", "CE residual % minus the previous bar's", "percent points", p => p.CeResidualDeltaPct, "expanding bar mean provided for the level, not for the delta; a cumulative sum of deltas telescopes to the level change");
            D("pe_residual_delta_pct", "PE residual % minus the previous bar's", "percent points", p => p.PeResidualDeltaPct, "as above");
            D("adjacent_directional_residual_delta", "directional residual % minus the previous bar's ('Adjacent Directional Res d')", "percent points", p => p.AdjacentDirectionalResidualDelta, "as above");
            D("straddle_residual_pct", "(CE residual + PE residual) / (CE base + PE base) x 100 ('Straddle Res %')", "percent", p => p.StraddleResidualPct);
            D("straddle_normalized_directional_pct", "directional residual normalised by the straddle base", "percent", p => p.StraddleNormalizedDirectionalPct);
        }

        // ------------------------------------------------------------------ centre-contract supplemental (options-supp-v2)
        const string centreIdentity = "centre CE and centre PE of THIS bar's ATM+-2 band (a changing pair: tokens in centre_ce_token / centre_pe_token)";
        void S(string name, string def, string units, Func<OptionsSupplementalBar, object?> get, string props, string day = "", string scope = "current-bar", string window = "this completed bar", string family = "options-centre-contract", string identity = centreIdentity)
            => A(name, family, "existing", scope, def, units, SrcSupp, props, c => c.Supp is { } s ? get(s) : null, window: window, identity: identity,
                missing: "empty = centre contracts/quotes unavailable (stale > 5 s, missing, or band unavailable); never zero", day: day.Length == 0 ? "changing pair: only per-bar values; expanding means where stated" : day);

        S("centre_unavailable_reason", "Why the centre-contract supplemental is unavailable.", "text", s => s.UnavailableReason, "AdaptiveOptionsSupplementalRow.UnavailableReason");
        S("centre_strike", "Centre strike of the supplemental.", "index points", s => s.CenterStrike, "AdaptiveOptionsSupplementalRow.CenterStrike");
        A("centre_ce_token", "options-centre-contract", "derived-new", "identity", "Instrument token of the centre CE of this bar.", "token", ctx, "", c => CentreCe(c)?.Token, identity: centreIdentity);
        A("centre_pe_token", "options-centre-contract", "derived-new", "identity", "Instrument token of the centre PE of this bar.", "token", ctx, "", c => CentrePe(c)?.Token, identity: centreIdentity);
        A("centre_ce_symbol", "options-centre-contract", "derived-new", "identity", "Trading symbol of the centre CE.", "text", ctx, "", c => CentreCe(c)?.TradingSymbol, identity: centreIdentity);
        A("centre_pe_symbol", "options-centre-contract", "derived-new", "identity", "Trading symbol of the centre PE.", "text", ctx, "", c => CentrePe(c)?.TradingSymbol, identity: centreIdentity);
        S("centre_ce_oi_start", "Centre CE open interest at the bar start.", "contracts", s => s.CeOiStart, "AdaptiveOptionsSupplementalRow.CeOiStart", scope: "bar-end-snapshot");
        S("centre_ce_oi_end", "Centre CE open interest at the bar end.", "contracts", s => s.CeOiEnd, "AdaptiveOptionsSupplementalRow.CeOiEnd", scope: "bar-end-snapshot");
        S("centre_ce_oi_delta", "Centre CE OI end - start ('CE OI d').", "contracts", s => s.CeOiDelta, "AdaptiveOptionsSupplementalRow.CeOiDelta", day: "not summed across changing contracts");
        S("centre_pe_oi_start", "Centre PE open interest at the bar start.", "contracts", s => s.PeOiStart, "AdaptiveOptionsSupplementalRow.PeOiStart", scope: "bar-end-snapshot");
        S("centre_pe_oi_end", "Centre PE open interest at the bar end.", "contracts", s => s.PeOiEnd, "AdaptiveOptionsSupplementalRow.PeOiEnd", scope: "bar-end-snapshot");
        S("centre_pe_oi_delta", "Centre PE OI end - start ('PE OI d').", "contracts", s => s.PeOiDelta, "AdaptiveOptionsSupplementalRow.PeOiDelta", day: "not summed across changing contracts");
        S("centre_ce_mid_start", "Centre CE two-sided mid at the bar start (quote at most 5 s old).", "premium points", s => s.CeMidStart, "AdaptiveOptionsSupplementalRow.CeMidStart", scope: "bar-end-snapshot");
        S("centre_ce_mid_end", "Centre CE two-sided mid at the bar end.", "premium points", s => s.CeMidEnd, "AdaptiveOptionsSupplementalRow.CeMidEnd", scope: "bar-end-snapshot");
        S("centre_ce_mid_delta", "Centre CE mid change over the bar.", "premium points", s => s.CeMidDelta, "AdaptiveOptionsSupplementalRow.CeMidDelta");
        S("centre_pe_mid_start", "Centre PE two-sided mid at the bar start.", "premium points", s => s.PeMidStart, "AdaptiveOptionsSupplementalRow.PeMidStart", scope: "bar-end-snapshot");
        S("centre_pe_mid_end", "Centre PE two-sided mid at the bar end.", "premium points", s => s.PeMidEnd, "AdaptiveOptionsSupplementalRow.PeMidEnd", scope: "bar-end-snapshot");
        S("centre_pe_mid_delta", "Centre PE mid change over the bar.", "premium points", s => s.PeMidDelta, "AdaptiveOptionsSupplementalRow.PeMidDelta");
        S("centre_ce_position", "Price/OI position label for the centre CE (CallWriting / CallLongBuild / CallShortCover / CallLongUnwind / Neutral) from the OI change and the mid change. A classification, not participant identity.", "label", s => s.CePosition, "AdaptiveOptionsSupplementalRow.CePosition", day: "categorical: label only");
        S("centre_pe_position", "Position label for the centre PE (PutWriting / PutLongBuild / PutShortCover / PutLongUnwind / Neutral).", "label", s => s.PePosition, "AdaptiveOptionsSupplementalRow.PePosition", day: "categorical: label only");
        S("centre_ce_iv_start", "Implied volatility of the centre CE at the bar start (futures-implied underlying, bisection solver).", "vol points (%)", s => s.CeIvStart, "AdaptiveOptionsSupplementalRow.CeIvStart", scope: "bar-end-snapshot");
        S("centre_ce_iv_end", "Implied volatility of the centre CE at the bar end.", "vol points (%)", s => s.CeIvEnd, "AdaptiveOptionsSupplementalRow.CeIvEnd", scope: "bar-end-snapshot", day: "since0930_centre_ce_iv_end_bar_mean (mean over a CHANGING ATM contract; stated, not a single-contract mean)");
        S("centre_ce_delta_iv", "Centre CE IV change over the bar ('CE dIV').", "vol points (%)", s => s.CeDeltaIv, "AdaptiveOptionsSupplementalRow.CeDeltaIv", day: "not summed (contract changes)");
        S("centre_pe_iv_start", "Implied volatility of the centre PE at the bar start.", "vol points (%)", s => s.PeIvStart, "AdaptiveOptionsSupplementalRow.PeIvStart", scope: "bar-end-snapshot");
        S("centre_pe_iv_end", "Implied volatility of the centre PE at the bar end.", "vol points (%)", s => s.PeIvEnd, "AdaptiveOptionsSupplementalRow.PeIvEnd", scope: "bar-end-snapshot", day: "since0930_centre_pe_iv_end_bar_mean (changing contract; stated)");
        S("centre_pe_delta_iv", "Centre PE IV change over the bar ('PE dIV').", "vol points (%)", s => s.PeDeltaIv, "AdaptiveOptionsSupplementalRow.PeDeltaIv", day: "not summed (contract changes)");
        S("centre_iv_skew_start", "IV skew at the bar start = [(IV put-1 - IV call+1) + (IV put-2 - IV call+2)]/2 over the OTM wings (all four IVs required).", "vol points (%)", s => s.IvSkewStart, "AdaptiveOptionsSupplementalRow.IvSkewStart", scope: "bar-end-snapshot", identity: "OTM wings of the centre ATM (a changing set)");
        S("centre_iv_skew_end", "IV skew at the bar end ('IV Skew').", "vol points (%)", s => s.IvSkewEnd, "AdaptiveOptionsSupplementalRow.IvSkewEnd", scope: "bar-end-snapshot", identity: "OTM wings of the centre ATM (a changing set)", day: "since0930_centre_iv_skew_end_bar_mean (changing wings; stated)");
        S("centre_delta_skew", "IV skew change over the bar.", "vol points (%)", s => s.DeltaSkew, "AdaptiveOptionsSupplementalRow.DeltaSkew", day: "not summed");
        S("centre_ce_microdev_time_weighted", "Time-weighted micro-deviation of the centre CE book over the bar.", "premium points", s => s.CeMicroDevTimeWeighted, "AdaptiveOptionsSupplementalRow.CeMicroDevTimeWeighted", day: "not averaged across changing contracts");
        S("centre_ce_ofi", "Level-1 OFI of the centre CE over the bar.", "contracts", s => s.CeOfi, "AdaptiveOptionsSupplementalRow.CeOfi", day: "not summed across changing contracts");
        S("centre_pe_microdev_time_weighted", "Time-weighted micro-deviation of the centre PE book over the bar.", "premium points", s => s.PeMicroDevTimeWeighted, "AdaptiveOptionsSupplementalRow.PeMicroDevTimeWeighted", day: "not averaged across changing contracts");
        S("centre_pe_ofi", "Level-1 OFI of the centre PE over the bar.", "contracts", s => s.PeOfi, "AdaptiveOptionsSupplementalRow.PeOfi", day: "not summed across changing contracts");
        S("centre_ce_activity_per_s", "Centre CE-side band quantity per second (uses the BAND's CE total quantity / bar duration; dashboard 'CE activity/s' in the supplemental).", "contracts/second", s => s.CeActivityPerSecond, "AdaptiveOptionsSupplementalRow.CeActivityPerSecond", identity: bandIdentity);
        S("centre_pe_activity_per_s", "Band PE quantity per second.", "contracts/second", s => s.PeActivityPerSecond, "AdaptiveOptionsSupplementalRow.PeActivityPerSecond", identity: bandIdentity);
        S("centre_straddle_mid_start", "Centre CE mid + centre PE mid at the bar start.", "premium points", s => s.StraddleMidStart, "AdaptiveOptionsSupplementalRow.StraddleMidStart", scope: "bar-end-snapshot", day: "changing straddle: no day aggregate");
        S("centre_straddle_mid_end", "Centre CE mid + centre PE mid at the bar end.", "premium points", s => s.StraddleMidEnd, "AdaptiveOptionsSupplementalRow.StraddleMidEnd", scope: "bar-end-snapshot", day: "changing straddle: no day aggregate");
        S("centre_straddle_delta", "Straddle mid change over the bar.", "premium points", s => s.StraddleDelta, "AdaptiveOptionsSupplementalRow.StraddleDelta", day: "not summed (contract changes)");

        // band volume PCR (supplemental, uses the CHANGING ATM band quantities) and the observer-universe day volumes
        S("band_bar_ce_qty", "CE band traded quantity in the bar (ATM+-2 band).", "contracts", s => s.BarCeQuantity, "AdaptiveOptionsSupplementalRow.BarCeQuantity", family: "options-band", identity: bandIdentity, day: "session_band_ce_contract_total_cum");
        S("band_bar_pe_qty", "PE band traded quantity in the bar.", "contracts", s => s.BarPeQuantity, "AdaptiveOptionsSupplementalRow.BarPeQuantity", family: "options-band", identity: bandIdentity, day: "session_band_pe_contract_total_cum");
        S("band_vol_pcr_bar", "Volume PCR of the bar = PE band quantity / CE band quantity ('Vol PCR').", "ratio", s => s.VolPcr, "AdaptiveOptionsSupplementalRow.VolPcr", family: "options-band", identity: bandIdentity, day: "session_band_vol_pcr_cum = cumulative PE qty / cumulative CE qty (recomputed, never an average of ratios)");
        S("band_roll_ce_qty", "CE band quantity over the last 10 bars.", "contracts", s => s.RollCeQuantity, "AdaptiveOptionsSupplementalRow.RollCeQuantity", family: "options-band", identity: bandIdentity, scope: "rolling-10-bars", window: "last 10 bars of the band");
        S("band_roll_pe_qty", "PE band quantity over the last 10 bars.", "contracts", s => s.RollPeQuantity, "AdaptiveOptionsSupplementalRow.RollPeQuantity", family: "options-band", identity: bandIdentity, scope: "rolling-10-bars", window: "last 10 bars of the band");
        S("band_vol_pcr_roll10", "Rolling-10 volume PCR = rolling PE / rolling CE band quantity ('Roll Vol PCR').", "ratio", s => s.RollVolPcr, "AdaptiveOptionsSupplementalRow.RollVolPcr", family: "options-band", identity: bandIdentity, scope: "rolling-10-bars", window: "last 10 bars of the band");
        S("univ_day_ce_volume", "Cumulative traded CE quantity across the frozen observer option universe since the observation start (strict buy + sell + unknown).", "contracts", s => s.DayCeVolume, "AdaptiveOptionsSupplementalRow.DayCeVolume", family: "observer-universe", identity: "frozen observer option universe (the frozen weekly-expiry universe, not the full chain)", scope: "session-expanding", window: "since observation start", day: "this IS the cumulative metric; see univ_day_vol_pcr");
        S("univ_day_pe_volume", "Cumulative traded PE quantity across the frozen observer option universe.", "contracts", s => s.DayPeVolume, "AdaptiveOptionsSupplementalRow.DayPeVolume", family: "observer-universe", identity: "frozen observer option universe (the frozen weekly-expiry universe, not the full chain)", scope: "session-expanding", window: "since observation start", day: "this IS the cumulative metric");
        S("univ_token_count", "Number of contracts in the frozen observer universe.", "count", s => s.UniverseTokenCount, "AdaptiveOptionsSupplementalRow.UniverseTokenCount", family: "observer-universe", identity: "frozen observer option universe", scope: "session-expanding");
        S("univ_tokens_observed", "Contracts with at least one tick so far.", "count", s => s.TokensObserved, "AdaptiveOptionsSupplementalRow.TokensObserved", family: "observer-universe", identity: "frozen observer option universe", scope: "session-expanding");
        A("univ_day_vol_pcr", "observer-universe", "existing-on-read", "session-expanding", "Observer-Universe Day Volume PCR = cumulative PE quantity / cumulative CE quantity (dashboard 'Observer-Universe Day Vol PCR').", "ratio", "Dashboard AdaptiveObserverPanel (diagnostic view header)", "(derived on read from DayPeVolume/DayCeVolume)",
            c => c.Supp is { } s && s.DayCeVolume > 0 ? (double)s.DayPeVolume / s.DayCeVolume : null, window: "since observation start (09:15 + warm-up)", identity: "frozen observer option universe, not the full chain", missing: "empty = no CE volume yet", day: "already cumulative");

        // ------------------------------------------------------------------ baskets
        A("band_basket_id", "baskets", "derived-new", "identity", "Identifier of this bar's ATM+-2 band (expiry, centre, member tokens). Members are listed in basket_constituents.csv.", "text", ctx, "", c => c.Extra.TryGetValue("band_basket_id", out var v) ? v : null, identity: bandIdentity, missing: "empty = no band");
        A("band_basket_changed", "baskets", "derived-new", "flag", "The band basket id differs from the previous bar's (composition changed).", "boolean", ctx, "", c => c.Extra.TryGetValue("band_basket_changed", out var v) ? v : null, identity: bandIdentity, missing: "empty = no band");
        A("band_expiry", "baskets", "derived-new", "identity", "Expiry of the band contracts.", "date", ctx, "", c => c.Band.Selection?.ExpiryDate, identity: bandIdentity, missing: "empty = no band");
        A("band_ce_tokens", "baskets", "derived-new", "identity", "Tokens of the five band calls, ascending strike, semicolon separated.", "list", ctx, "", c => c.Band.Selection is { } s ? string.Join(';', s.Calls.Select(x => x.Token)) : null, identity: bandIdentity, missing: "empty = no band");
        A("band_pe_tokens", "baskets", "derived-new", "identity", "Tokens of the five band puts, ascending strike, semicolon separated.", "list", ctx, "", c => c.Band.Selection is { } s ? string.Join(';', s.Puts.Select(x => x.Token)) : null, identity: bandIdentity, missing: "empty = no band");
        A("resid_basket_atm_id", "baskets", "derived-new", "identity", "Identifier of the FIXED 09:30 ATM residual basket (never changes).", "text", ctx, "", c => c.Extra.TryGetValue("resid_basket_atm_id", out var v) ? v : null, identity: "fixed 09:30 ATM pair", missing: "empty = anchor not frozen yet (bar ended at/before 09:30:00) or unavailable");
        A("resid_basket_band_id", "baskets", "derived-new", "identity", "Identifier of the FIXED 09:30 ATM+-2 residual basket (never changes).", "text", ctx, "", c => c.Extra.TryGetValue("resid_basket_band_id", out var v) ? v : null, identity: "fixed 09:30 ATM+-2 basket", missing: "empty = anchor not frozen yet (bar ended at/before 09:30:00) or unavailable");
        A("resid_anchor_center_strike", "baskets", "existing", "since-anchor-0930", "Centre strike frozen at 09:30.", "index points", "AdaptiveSessionStateRow.ResidualCenterStrike", "AdaptiveSessionStateRow.ResidualCenterStrike", c => c.Bar.EndAvailableAtUtc > c.Freeze.SignalStartUtc ? c.Freeze.ResidualAnchor?.CenterStrike : null, identity: "fixed 09:30 basket", missing: "empty = anchor not frozen yet (bar ended at/before 09:30:00) or unavailable");

        list.AddRange(ColumnsV2.Build(freeze));
        list.AddRange(DayState.BuildColumns(freeze));
        return list;
    }

    internal static ResidualBarResult? Resid(BarCtx c, ResidualVariant v) => c.Pkg.Residuals.FirstOrDefault(r => r.Variant == v);

    internal static int CentreIndex(OptionBandSelection s)
    {
        for (var i = 0; i < s.Strikes.Count; i++)
        {
            if (Math.Abs(s.Strikes[i] - s.CenterStrike) < 1e-9)
            {
                return i;
            }
        }

        return -1;
    }

    internal static ObserverOptionInstrument? CentreCe(BarCtx c) => c.Band.Selection is { } s && CentreIndex(s) is var i and >= 0 ? s.Calls[i] : null;

    internal static ObserverOptionInstrument? CentrePe(BarCtx c) => c.Band.Selection is { } s && CentreIndex(s) is var i and >= 0 ? s.Puts[i] : null;
}
