using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;

namespace ResearchDatasetExport;

public sealed record CoverageEntry(string Surface, string Metric, bool Hidden, string[] Columns, string? Unavailable, string Note = "");

public static class Docs
{
    public static void Write(string outDir, string date, ExportResult r, BuildInfo info)
    {
        File.WriteAllText(Path.Combine(outDir, "export_info.json"), JsonSerializer.Serialize(info.Values, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_session_state.csv"), SessionState(r).ToCsv(), new UTF8Encoding(false));
        var availability = Availability(r);
        File.WriteAllText(Path.Combine(outDir, "metric_dictionary.csv"), Dictionary(r, availability).ToCsv(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "metric_dictionary.md"), DictionaryMarkdown(r, availability), new UTF8Encoding(false));
        UnknownColumns.Clear();
        var coverage = CoverageEntries(r);
        if (UnknownColumns.Count > 0 || coverage.Any(e => e.Unavailable?.StartsWith("UNMAPPED", StringComparison.Ordinal) == true))
        {
            throw new InvalidOperationException("Coverage report is incomplete: unknown exported columns [" + string.Join(", ", UnknownColumns) + "]; unmapped properties [" + string.Join(", ", coverage.Where(e => e.Unavailable?.StartsWith("UNMAPPED", StringComparison.Ordinal) == true).Select(e => e.Surface + "." + e.Metric)) + "]");
        }

        File.WriteAllText(Path.Combine(outDir, "dashboard_coverage.csv"), CoverageTable(coverage).ToCsv(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "dashboard_coverage.md"), CoverageMarkdown(coverage), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "README.md"), Readme(r, date, info, availability, coverage), new UTF8Encoding(false));
    }

    // ------------------------------------------------------------------ session state
    public static CsvTable SessionState(ExportResult r)
    {
        var col = r.Collected;
        var f = col.Freeze;
        var anchor = f.ResidualAnchor;
        var open = f.OpenUtc;
        var cutoff = f.SignalStartUtc;
        var minutes = col.Futures.Ticks.Where(x => x.At >= open && x.At < cutoff).Select(x => (int)(x.At - open).TotalMinutes).Distinct().Count();
        var lastBar = r.Contexts.Count == 0 ? null : r.Contexts[^1];
        var rows = new (string Name, string Source, object? Value, string? Reason)[]
        {
            ("trade_date", "AdaptiveSessionStateRow.TradeDate", f.TradeDate, null),
            ("model_version", "AdaptiveSessionStateRow.ModelVersion / dashboard 'Model'", AdaptiveFixedClockV1.ModelVersion, null),
            ("schema_version", "export", Infra.SchemaVersion, null),
            ("future_token", "AdaptiveSessionStateRow.FutureToken", f.FutureToken, null),
            ("future_symbol", "AdaptiveSessionStateRow.FutureSymbol", f.Definition.FutureSymbol, null),
            ("future_expiry", "AdaptiveSessionStateRow.FutureExpiry", f.Definition.FutureExpiry, null),
            ("futures_selection_rule", "AdaptiveSessionCoordinator.TryCreateFixedAsync", "nearest-expiry NIFTY future of the day's instrument master (ORDER BY ExpiryDate, first); chosen before the session, no roll inside it", null),
            ("lot_size", "AdaptiveSessionStateRow.LotSize", f.Definition.LotSize, null),
            ("risk_free_rate", "AdaptiveSessionStateRow.RiskFreeRate (Pricing:RiskFreeRate of the Host configuration)", f.RiskFreeRate, null),
            ("weekly_option_expiry", "AdaptiveSessionStateRow.WeeklyOptionExpiry", f.WeeklyOptionExpiry, null),
            ("option_expiry_dte_days", "calendar days to the expiry DATE", f.WeeklyOptionExpiry.DayNumber - f.TradeDate.DayNumber, null),
            ("option_expiry_timestamp", "instrument master", null, "only the expiry DATE is recorded; no time of day is assumed or invented"),
            ("option_universe_size", "AdaptiveSessionStateRow.OptionUniverseJson (count)", f.Options.Count, null),
            ("option_universe_rule", "AdaptiveSessionCoordinator.TryCreateFixedAsync", "every option of the smallest option expiry in the day's instrument master (frozen once, regardless of ticks)", null),
            ("recorded_weekly_contracts", "ticks", OptionLong.Recorded(col).Count, "contracts of the universe with at least one tick in the window"),
            ("base_bar_volume", "AdaptiveSessionStateRow.BaseBarVolume / dashboard 'Base bar'", f.Definition.BaseBarVolume, null),
            ("rolling_window_bars", "AdaptiveSessionStateRow.RollingWindowBars", f.Definition.RollingWindowBars, null),
            ("rolling_window_volume", "AdaptiveSessionStateRow.RollingWindowVolume / dashboard 'Rolling volume'", f.Definition.RollingWindowVolume, null),
            ("estimator_name", "AdaptiveSessionStateRow.EstimatorName", AdaptiveFixedClockV1.EstimatorName, null),
            ("clock_start_ist", "AdaptiveSessionStateRow.ObservationStartUtc", Fmt.Ist8601(open), null),
            ("signal_start_ist", "AdaptiveSessionStateRow.OpeningWindowEndUtc (09:30 anchor / signal boundary)", Fmt.Ist8601(cutoff), null),
            ("opening_coverage_minutes", "AdaptiveSessionStateRow.OpeningCoverageMinutes (futures minutes with a tick in 09:15-09:30)", minutes, minutes == 15 ? null : "INCOMPLETE opening coverage: this date cannot calibrate the Strong threshold of later dates (production rule)"),
            ("strong_quantile", "AdaptiveSessionStateRow.StrongQuantile", AdaptiveWeak2Classifier.StrongQuantile, null),
            ("strong_threshold", "AdaptiveSessionStateRow.StrongThreshold / dashboard 'Strong threshold'", f.StrongThreshold, f.StrongThreshold is null ? f.StrongReason : null),
            ("strong_threshold_prior_state_count", "AdaptiveSessionStateRow.StrongThresholdPriorStateCount", f.StrongThreshold is null ? null : f.StrongPriorStateCount, f.StrongThreshold is null ? "uncalibrated" : null),
            ("strong_eligible_prior_sessions", "AdaptiveSessionCoordinator.FixedClockStrongThresholdAsync (prior fixed-clock sessions passing the eligibility rules)", f.StrongEligiblePriorDates, null),
            ("strong_min_prior_sessions", "AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold", AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold, null),
            ("strong_status", "dashboard data-quality 'Strong/Weak uncalibrated'", f.StrongThreshold is null ? "uncalibrated" : "calibrated", null),
            ("future_at_0930", "AdaptiveSessionStateRow.Future0930 / dashboard 'Future at 09:30'", anchor?.Future0930, anchor is null ? "residual anchor not built (futures or option quotes not fresh at 09:30)" : null),
            ("synthetic_weekly_underlying_0930", "AdaptiveSessionStateRow.SyntheticWeeklyUnderlying0930", anchor?.SyntheticUnderlying0930, anchor is null ? "residual anchor not built" : null),
            ("residual_center_strike", "AdaptiveSessionStateRow.ResidualCenterStrike / dashboard 'Diagnostic center'", anchor?.CenterStrike, anchor is null ? "residual anchor not built" : null),
            ("residual_anchor_frozen_by", "AdaptiveObserverEngine.FreezeSelfAnchorIfDue", "the engine, causally, at the first input after 09:30:00 from the option quotes and the last futures tick it had already processed (max quote age 5 s)", null),
            ("residual_anchor_attempted", "AdaptiveObserverEngine.SelfAnchorAttempted", col.SelfAnchorAttempted, null),
            ("residual_components", "dashboard 'Components'", anchor is null ? null : $"{anchor.Calls.Count} CE + {anchor.Puts.Count} PE", anchor is null ? "residual anchor not built" : null),
            ("spot_instrument", "InstrumentUniverseResolver.NiftySpotToken", f.SpotToken is null ? null : "NSE:" + f.SpotToken + " (Nifty 50)", f.SpotToken is null ? "no spot ticks (NSE:26000) recorded on this date: basis_* columns are empty" : null),
            ("spot_ticks_fed", "frozen raw input", col.SpotTicks, null),
            ("spot_first_ist", "frozen raw input (availability)", col.SpotFirstAt is { } sf ? Fmt.Ist8601(sf) : null, col.SpotFirstAt is null ? "no spot ticks" : null),
            ("spot_last_ist", "frozen raw input (availability)", col.SpotLastAt is { } sl ? Fmt.Ist8601(sl) : null, col.SpotLastAt is null ? "no spot ticks" : null),
            ("spot_late_ticks", "FuturesBasisTracker.LateSpotTicks", col.LateSpotTicks, null),
            ("vix_instrument", "InstrumentUniverseResolver.IndiaVixToken", "NSE:" + Infra.VixToken + " (India VIX)", null),
            ("vix_ticks", "frozen raw input", col.Vix.Count, col.Vix.Count == 0 ? "no VIX ticks recorded on this date: vix_* columns are empty" : null),
            ("vix_first_ist", "frozen raw input (availability)", col.Vix.Count == 0 ? null : Fmt.Ist8601(col.Vix.Min(x => x.AvailableAt)), col.Vix.Count == 0 ? "no VIX ticks" : null),
            ("vix_last_ist", "frozen raw input (availability)", col.Vix.Count == 0 ? null : Fmt.Ist8601(col.Vix.Max(x => x.AvailableAt)), col.Vix.Count == 0 ? "no VIX ticks" : null),
            ("completed_bars", "export", r.Contexts.Count, null),
            ("partial_bar_quantity", "AdaptiveObserverEngine.PartialBar", col.Partial.AccumulatedVolume, "the unfinished remainder (see nifty_<date>_partial_bar.csv); never in the completed-bar files"),
            ("last_completed_bar_end_ist", "export", lastBar is null ? null : Fmt.Ist8601(lastBar.Bar.EndAvailableAtUtc), null),
            ("readiness_convention", "AdaptiveReadinessPolicy", "flag_ready = at least 10 consecutive valid completed bars AND the bar ended at/after 09:30:00 IST; pre-09:30 bars are completed bars and are kept", null),
            ("ordering_rule", "AdaptiveStateRecoveryService", "availability instant = max(ReceivedAt, ExchangeTimestamp); per-token duplicate drop in Id order; (AvailableAt, Id) sort; one stable availability group at a time", null),
            ("is_historical_seed", "AdaptiveSessionStateRow.IsHistoricalSeed", null, "storage flag of the live database; not a market metric"),
            ("source_branch_commit", "AdaptiveSessionStateRow.SourceBranch / SourceCommitSha / BuildUtc", null, "production build provenance of a live session; this dataset is an offline replay (the build identity of the export is in export_info.json)"),
        };
        var t = new CsvTable { Header = new[] { "name", "dashboard_or_row_source", "value", "unavailable_reason" } };
        foreach (var (n, src, v, why) in rows)
        {
            t.Rows.Add(new object?[] { n, src, v, why }.Select(Fmt.Cell).ToArray());
        }

        return t;
    }

    // ------------------------------------------------------------------ dictionary
    private sealed record Avail(int NonEmpty, int Rows, string? FirstBar, string Note);

    private static Dictionary<string, Avail> Availability(ExportResult r)
    {
        var map = new Dictionary<string, Avail>(StringComparer.Ordinal);
        for (var j = 0; j < r.Columns.Count; j++)
        {
            var n = 0;
            string? first = null;
            for (var i = 0; i < r.Wide.Rows.Count; i++)
            {
                if (r.Wide.Rows[i][j].Length > 0)
                {
                    n++;
                    first ??= r.Contexts[i].BarId;
                }
            }

            map[r.Columns[j].Name] = new Avail(n, r.Wide.Rows.Count, first, n == 0 ? "EMPTY on every row of this day: " + AlwaysEmptyReason(r.Columns[j]) : n < r.Wide.Rows.Count ? $"non-empty on {n}/{r.Wide.Rows.Count} rows from {first}" : $"non-empty on all {n} rows");
        }

        return map;
    }

    private static string AlwaysEmptyReason(Col c)
        => c.Name.StartsWith("basis_", StringComparison.Ordinal) ? "no spot ticks (NSE:26000) on this date, or the spot is older than 5 s at every bar boundary (futures-basis-v2 rule)"
            : c.Name.StartsWith("vix_", StringComparison.Ordinal) ? "no India VIX tick recorded before the bars of this date"
            : c.Name is "froll_strong_base_bar_seq" or "froll_weak1_bar_seq" ? "no bar reached a Strong state (or the Strong threshold is uncalibrated for this date, so no Strong/Weak label exists)"
            : c.Name is "strong_threshold" ? "uncalibrated: fewer than 10 eligible prior fixed-clock dates in this dataset (production rule)"
            : c.Name.EndsWith("unavailable_reason", StringComparison.Ordinal) ? "no unavailable bars of that kind occurred"
            : c.Missing;

    private static CsvTable Dictionary(ExportResult r, Dictionary<string, Avail> avail)
    {
        var t = new CsvTable
        {
            Header = new[] { "column", "family", "kind", "scope", "definition_formula", "units", "window_baseline", "instrument_or_basket_identity", "weighting", "missing_value_semantics", "source", "dashboard_row_properties", "day_to_date_treatment", "availability_this_day" },
        };
        foreach (var c in r.Columns)
        {
            t.Rows.Add(new[] { c.Name, c.Family, c.Kind, c.Scope, c.Definition, c.Units, c.Window, c.Identity, c.Weighting, c.Missing, c.Source, c.SourceProperties, c.DayTreatment, avail[c.Name].Note }.Select(Fmt.Csv).ToArray());
        }

        return t;
    }

    private static string DictionaryMarkdown(ExportResult r, Dictionary<string, Avail> avail)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Metric dictionary").AppendLine();
        sb.AppendLine("One block per column of `nifty_<date>_bars_wide.csv`, grouped by family. **kind**: `existing` = a production/dashboard value exactly as computed; `existing-on-read` = a value the dashboard derives on read from existing values; `derived-new` = added for this export (day-to-date context and basket identities); `context` = identifiers/flags. Empty cell = unavailable (never zero).");
        sb.AppendLine();
        foreach (var g in r.Columns.GroupBy(c => c.Family))
        {
            sb.AppendLine($"## {g.Key} ({g.Count()} columns)").AppendLine();
            sb.AppendLine("| column | kind | scope | definition / formula | units | window / baseline | identity / basket | weighting | missing | source | day-to-date treatment | availability this day |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (var c in g)
            {
                string E(string s) => s.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
                sb.AppendLine($"| `{c.Name}` | {c.Kind} | {c.Scope} | {E(c.Definition)} | {E(c.Units)} | {E(c.Window)} | {E(c.Identity)} | {E(c.Weighting)} | {E(c.Missing)} | {E(c.Source)}{(c.SourceProperties.Length > 0 ? " [" + E(c.SourceProperties) + "]" : "")} | {E(c.DayTreatment)} | {E(avail[c.Name].Note)} |");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    // ------------------------------------------------------------------ coverage
    private static readonly List<string> UnknownColumns = new();

    private static string[] Cols(ExportResult r, params string[] names)
    {
        foreach (var n in names.Where(n => r.Columns.All(c => c.Name != n)))
        {
            UnknownColumns.Add(n);
        }

        return names.Where(n => r.Columns.Any(c => c.Name == n)).ToArray();
    }

    public static List<CoverageEntry> CoverageEntries(ExportResult r)
    {
        const string basis = "empty when the date has no spot ticks or the spot is older than 5 s at the boundary (futures-basis-v2 rule)";
        var list = new List<CoverageEntry>();
        void E(string surface, string metric, bool hidden, string[] cols, string? why = null, string note = "") => list.Add(new CoverageEntry(surface, metric, hidden, cols, why, note));

        // ---- header metrics
        const string H = "Adaptive panel header";
        E(H, "Runtime (Calibrating/Rebuilding/Live/Degraded/Closed)", false, Array.Empty<string>(), "live process state of the running observer; not a property of the recorded bars");
        E(H, "Base bar", false, new[] { "nifty_<date>_session_state.csv: base_bar_volume", "fut_volume" });
        E(H, "Rolling volume", false, new[] { "session_state: rolling_window_volume", "froll_window_volume" });
        E(H, "Expected day volume", false, Array.Empty<string>(), "not applicable to the fixed 13,650 clock (no opening-volume estimate)");
        E(H, "Observed opening volume", false, new[] { "session_volume_cum", "since0930_volume_cum" });
        E(H, "Estimator input", false, Array.Empty<string>(), "not applicable to the fixed 13,650 clock");
        E(H, "Calibration (observed vs historical median)", false, Array.Empty<string>(), "not applicable to the fixed 13,650 clock: no opening estimator and no median fallback exist (opening coverage is in session_state: opening_coverage_minutes)");
        E(H, "Valid-bar warm-up (n/10)", false, Cols(r, "consecutive_valid_bars", "flag_ready"));
        E(H, "Strong threshold", false, new[] { "session_state: strong_threshold, strong_status, strong_threshold_prior_state_count", "strong_threshold", "strong_prior_state_count", "strong_status" }, null, "empty on uncalibrated dates (fewer than 10 eligible prior dates)");
        E(H, "Completed bars", false, Cols(r, "bar_seq"));
        E(H, "Observed volume", false, Cols(r, "session_volume_cum"));
        E(H, "Boundary IST / Last processed", false, Cols(r, "end_ist", "available_ist"));
        E(H, "Model", false, new[] { "session_state: model_version" });
        E(H, "Session source / Session build UTC", false, Array.Empty<string>(), "production build provenance of the live session is not part of the recorded ticks (the export's own build identity is in export_info.json)");
        E(H, "Current incomplete adaptive bar (progress, started, recovery)", false, Array.Empty<string>(), "live-only: the export contains completed bars only (the unfinished bar is excluded by design)");

        // ---- futures grid
        const string FC = "Futures grid (compact)";
        const string FD = "Futures grid (Diagnostic view)";
        E(FC, "Seq", false, Cols(r, "bar_seq", "bar_id"));
        E(FC, "End IST", false, Cols(r, "end_ist", "end_utc", "available_ist"));
        E(FC, "Dur s", false, Cols(r, "duration_s"));
        E(FC, "Urgency", false, Cols(r, "fut_urgency_vps"));
        E(FC, "Bar dPx", false, Cols(r, "fut_price_displacement"));
        E(FC, "Roll dPx", false, Cols(r, "froll_price_displacement"));
        E(FC, "Strict d", false, Cols(r, "fut_strict_delta"));
        E(FC, "Enriched d", false, Cols(r, "fut_enriched_delta"));
        E(FC, "Roll Strict", false, Cols(r, "froll_strict_delta"));
        E(FC, "Roll Enriched", false, Cols(r, "froll_enriched_delta"));
        E(FC, "|Strict| d", false, Cols(r, "froll_strict_abs_delta_change"));
        E(FC, "MicroDev", false, Cols(r, "fmicro_microdev_time_weighted"));
        E(FC, "OFI", false, Cols(r, "fmicro_ofi"));
        E(FC, "Roll OI d", false, Cols(r, "froll_oi_change"));
        E(FC, "dBasis", false, Cols(r, "basis_delta"), basis);
        E(FC, "Roll Efficiency", false, Cols(r, "froll_efficiency"));
        E(FC, "Evolution", false, Cols(r, "froll_strict_dominance_evolution"));
        E(FC, "State", false, Cols(r, "froll_state", "strong_threshold", "strong_status"), null, "uncalibrated dates carry no Strong/Weak labels (every label is Normal)");
        E(FD, "Strict ratio", true, Cols(r, "fut_strict_delta_ratio_total"));
        E(FD, "Strict cov", true, Cols(r, "fut_strict_coverage"));
        E(FD, "Enriched ratio", true, Cols(r, "fut_enriched_delta_ratio"));
        E(FD, "Updates", true, Cols(r, "fut_trade_updates"));
        E(FD, "Roll strict d / ratio / quote cov", true, Cols(r, "froll_strict_delta", "froll_strict_delta_ratio_total", "froll_strict_quote_coverage"));
        E(FD, "Roll enriched d / ratio", true, Cols(r, "froll_enriched_delta", "froll_enriched_delta_ratio"));
        E(FD, "Enriched dchg", true, Cols(r, "froll_enriched_delta_change"));
        E(FD, "Efficiency / Return bps", true, Cols(r, "froll_efficiency", "froll_return_bps"));
        E(FD, "Roll OI d%", true, Cols(r, "froll_oi_change_pct"));
        E(FD, "Vol/sec", true, Cols(r, "froll_volume_per_second"));
        E(FD, "Basis status / Spot age end s / Basis covered s", true, Cols(r, "basis_status", "basis_spot_age_end_s", "basis_covered_s"), basis);

        // ---- options grid
        const string OC = "Options grid (compact)";
        E(OC, "Center / Roll?", false, Cols(r, "band_center_strike", "band_rolled", "band_basket_id", "band_basket_changed"));
        E(OC, "CE/PE dPx", false, Cols(r, "band_ce_bar_price_change", "band_pe_bar_price_change"));
        E(OC, "CE/PE Roll dPx", false, Cols(r, "band_ce_roll_price_change", "band_pe_roll_price_change"));
        E(OC, "CE/PE Strict d (contract quantity)", false, Cols(r, "band_ce_contract_strict_delta", "band_pe_contract_strict_delta"));
        E(OC, "CE/PE Enriched d (contract quantity)", false, Cols(r, "band_ce_contract_enriched_delta", "band_pe_contract_enriched_delta"));
        E(OC, "CE/PE Roll Strict (contract quantity)", false, Cols(r, "band_ce_contract_roll_strict_delta", "band_pe_contract_roll_strict_delta"));
        E(OC, "CE/PE OI d", false, Cols(r, "centre_ce_oi_delta", "centre_pe_oi_delta"));
        E(OC, "CE/PE Position", false, Cols(r, "centre_ce_position", "centre_pe_position"));
        E(OC, "CE/PE dIV", false, Cols(r, "centre_ce_delta_iv", "centre_pe_delta_iv"));
        E(OC, "IV Skew", false, Cols(r, "centre_iv_skew_end"));
        E(OC, "Vol PCR / Roll Vol PCR", false, Cols(r, "band_vol_pcr_bar", "band_vol_pcr_roll10"));
        const string OD = "Options grid (Diagnostic view, BOTH, NOTIONAL/CONTRACT)";
        E(OD, "Dur s", true, Cols(r, "duration_s"));
        E(OD, "CE/PE strict r (both measurements)", true, Cols(r, "band_ce_contract_strict_delta_ratio_total", "band_pe_contract_strict_delta_ratio_total", "band_ce_notional_strict_delta_ratio_total", "band_pe_notional_strict_delta_ratio_total"));
        E(OD, "CE-PE strict", true, Cols(r, "band_rel_contract_strict_ratio", "band_rel_notional_strict_ratio"));
        E(OD, "CE/PE enrich r (both measurements)", true, Cols(r, "band_ce_contract_enriched_delta_ratio", "band_pe_contract_enriched_delta_ratio", "band_ce_notional_enriched_delta_ratio", "band_pe_notional_enriched_delta_ratio"));
        E(OD, "CE-PE enrich", true, Cols(r, "band_rel_contract_enriched_ratio", "band_rel_notional_enriched_ratio"));
        E(OD, "CE/PE cov", true, Cols(r, "band_ce_contract_strict_coverage", "band_pe_contract_strict_coverage", "band_ce_notional_strict_coverage", "band_pe_notional_strict_coverage"));
        E(OD, "CE/PE roll strict, Relative roll strict", true, Cols(r, "band_ce_contract_roll_strict_delta_ratio_total", "band_pe_contract_roll_strict_delta_ratio_total", "band_ce_notional_roll_strict_delta_ratio_total", "band_pe_notional_roll_strict_delta_ratio_total", "band_rel_contract_roll_strict_ratio", "band_rel_notional_roll_strict_ratio"));
        E(OD, "CE/PE roll enrich", true, Cols(r, "band_ce_contract_roll_enriched_delta_ratio", "band_pe_contract_roll_enriched_delta_ratio", "band_ce_notional_roll_enriched_delta_ratio", "band_pe_notional_roll_enriched_delta_ratio"));
        E(OD, "CE/PE OI d%, Relative OI d%", true, Cols(r, "band_ce_roll_oi_change_pct", "band_pe_roll_oi_change_pct", "band_rel_roll_oi_change_pct"));
        E(OD, "CE/PE activity/s", true, Cols(r, "band_ce_contract_roll_activity_per_s", "band_pe_contract_roll_activity_per_s", "band_ce_notional_roll_activity_per_s", "band_pe_notional_roll_activity_per_s"));
        const string OS = "Options grid (Diagnostic view, single side CE or PE)";
        E(OS, "Band dPx / Strict d / Strict ratio / Coverage / Enriched d / Enriched ratio / Updates", true, Cols(r, "band_ce_bar_price_change", "band_ce_contract_strict_delta", "band_ce_contract_strict_delta_ratio_total", "band_ce_contract_strict_coverage", "band_ce_contract_enriched_delta", "band_ce_contract_enriched_delta_ratio", "band_ce_bar_trade_updates"), null, "same columns exist with band_pe_ prefix and notional_ variants");
        E(OS, "Roll band dPx / Roll return % / Roll strict d / |Strict| dchg / Roll strict ratio / Roll coverage", true, Cols(r, "band_ce_roll_price_change", "band_ce_roll_return_pct", "band_ce_contract_roll_strict_delta", "band_ce_contract_roll_strict_abs_delta_change", "band_ce_contract_roll_strict_delta_ratio_total", "band_ce_contract_roll_strict_coverage"));
        E(OS, "Roll enriched d / Enriched dchg / Roll enriched ratio / Efficiency", true, Cols(r, "band_ce_contract_roll_enriched_delta", "band_ce_contract_roll_enriched_delta_change", "band_ce_contract_roll_enriched_delta_ratio", "band_ce_roll_efficiency"));
        E(OS, "OI d / OI d% / Activity/s", true, Cols(r, "band_ce_roll_oi_change", "band_ce_roll_oi_change_pct", "band_ce_contract_roll_activity_per_s"));
        E("Options grid header (Diagnostic view)", "Observer-Universe Day Vol PCR, CE vol, PE vol, tokens observed/universe, Since", true, Cols(r, "univ_day_vol_pcr", "univ_day_ce_volume", "univ_day_pe_volume", "univ_tokens_observed", "univ_token_count"));
        E("Options grid", "Hidden: band premium index, premium-notional OI, band OI, bar OI change, max quote age", true, Cols(r, "band_ce_premium_index_open", "band_ce_premium_index_close", "band_ce_oi_close", "band_ce_bar_oi_change", "band_ce_premium_notional_oi_close", "band_ce_max_quote_age_s"));

        // ---- residual grid
        foreach (var (tag, label) in new[] { ("band", "ATM+-2 view"), ("atm", "ATM view") })
        {
            string P(string n) => $"resid_{tag}_{n}";
            var rc = $"Residual grid compact ({label})";
            E(rc, "Future d09:30", false, Cols(r, P("future_change_from_0930")));
            E(rc, "CE Res %, CE Res d%", false, Cols(r, P("ce_residual_pct"), P("ce_residual_delta_pct")));
            E(rc, "PE Res %, PE Res d%", false, Cols(r, P("pe_residual_pct"), P("pe_residual_delta_pct")));
            E(rc, "Directional Res %, Adjacent Directional Res d", false, Cols(r, P("directional_residual_pct"), P("adjacent_directional_residual_delta")));
            E(rc, "Straddle Res %", false, Cols(r, P("straddle_residual_pct")));
            E(rc, "Direction, Relation", false, Cols(r, P("residual_direction"), P("relationship")));
            E(rc, "Quote Age", false, Cols(r, P("max_quote_age_s")));
            var rd = $"Residual grid diagnostic ({label})";
            E(rd, "Center / CE actual d / CE expected d / CE residual / CE residual % / PE ... / Directional residual %", true, Cols(r, P("center_strike"), P("ce_actual_change"), P("ce_expected_change"), P("ce_residual"), P("pe_actual_change"), P("pe_expected_change"), P("pe_residual"), P("directional_residual_pct")));
            E(rd, "Legacy Bridged Directional d / Future roll dir / Common residual %", true, Cols(r, P("residual_delta_legacy_bridged"), P("futures_rolling_direction"), P("common_residual_pct")));
            E(rd, "(not displayed) modeled underlying, actual/expected premiums", true, Cols(r, P("modeled_weekly_underlying"), P("ce_actual"), P("ce_expected"), P("pe_actual"), P("pe_expected"), P("straddle_normalized_directional_pct")));
        }

        E("Residual anchor header", "Future at 09:30, Synthetic weekly at 09:30, Diagnostic center, Components", false, new[] { "session_state: future_at_0930, synthetic_weekly_underlying_0930, residual_center_strike, residual_components", "basket_constituents.csv (RESID baskets with price_0930, iv_0930)" });

        // ---- sidecar-only (not in any grid)
        E("Sidecar futures supplemental (not in a grid)", "TOB start/tw/end/change/min/max, MicroDev start/end/change, OFI transitions, book state changes, invalid book events, valid/invalid book seconds, usable seconds", true, Cols(r, "fmicro_tob_start", "fmicro_tob_time_weighted", "fmicro_tob_end", "fmicro_tob_change", "fmicro_tob_min", "fmicro_tob_max", "fmicro_microdev_start", "fmicro_microdev_end", "fmicro_microdev_change", "fmicro_ofi_transitions", "fmicro_book_state_changes", "fmicro_invalid_book_events", "fmicro_valid_book_s", "fmicro_invalid_book_s", "fmicro_tob_usable_s", "fmicro_microdev_usable_s"));
        E("Sidecar options supplemental (not in a grid)", "centre OI start/end, mid start/end/delta, IV start/end, skew start/delta, centre microdev/OFI, activity/s, straddle mid", true, Cols(r, "centre_ce_oi_start", "centre_ce_oi_end", "centre_ce_mid_start", "centre_ce_mid_end", "centre_ce_mid_delta", "centre_pe_mid_delta", "centre_ce_iv_start", "centre_ce_iv_end", "centre_pe_iv_end", "centre_iv_skew_start", "centre_delta_skew", "centre_ce_microdev_time_weighted", "centre_ce_ofi", "centre_pe_ofi", "centre_straddle_mid_start", "centre_straddle_mid_end", "centre_straddle_delta", "band_bar_ce_qty", "band_bar_pe_qty", "band_roll_ce_qty", "band_roll_pe_qty"));
        E("Sidecar basis (dashboard futures grid: dBasis, Basis status, Spot age, Basis covered)", "BasisStart/TimeWeighted/End/DeltaBasis, spot ages, state changes, covered/uncovered seconds, status", true, Cols(r, "basis_start", "basis_time_weighted", "basis_end", "basis_delta", "basis_spot_age_start_s", "basis_spot_age_max_s", "basis_state_changes", "basis_uncovered_s"), basis);

        // ---- families named in the request but not implemented as dashboard/production metrics, or not reconstructable
        E("Requested family", "Book imbalance (futures)", false, Cols(r, "fut_book_imbalance_end", "fmicro_tob_time_weighted"));
        E("Requested family", "Microprice (futures)", false, Cols(r, "fut_microprice_end", "fmicro_microdev_time_weighted"));
        E("Requested family", "PCR - volume", false, Cols(r, "band_vol_pcr_bar", "band_vol_pcr_roll10", "univ_day_vol_pcr", "session_band_vol_pcr_cum", "session_univ_vol_pcr", "since0930_univ_vol_pcr"));
        E("Requested family", "PCR - open interest", false, Cols(r, "band_oi_pcr_close", "univ_oi_pcr", "resid_band_oi_pcr", "resid_atm_oi_pcr"), null, "no OI PCR exists as a dashboard column; these are NEW derived snapshots for explicitly defined baskets (band, observer universe, fixed 09:30 baskets)");
        E("Requested family", "IV (implied volatility)", false, Cols(r, "centre_ce_iv_end", "centre_pe_iv_end", "centre_iv_skew_end"), null, "dashboard exposes IV only for the centre CE/PE and the skew; per-contract IV is not a dashboard metric (frozen 09:30 IV per residual component is in basket_constituents.csv)");
        E("Requested family", "Greeks (delta, gamma, vega, theta)", false, Array.Empty<string>(), "no dashboard column and no persisted adaptive column; the Pricing library has OptionGreeks, but they are not part of the adaptive observer output and were not derived here (bounded scope)");
        E("Requested family", "Adaptive state labels", false, Cols(r, "froll_state", "froll_is_strong", "froll_weakening_sequence", "froll_abs_strict_delta_ratio_total"), null, "labels exist only on calibrated dates (strong_status); the raw |StrictDeltaRatioTotal| is exported so labels can be recomputed under any other policy");
        E("Requested family", "Per-contract option OHLC", false, new[] { "nifty_<date>_option_contract_bars_long.csv" }, null, "derived from recorded ticks per instrument (trade prices and quote mids); not a dashboard metric; contract identity explicit, never spliced across ATM changes");
        E("Legacy dashboard page (/legacy)", "14-component composite score, score badge, fast/slow score", false, Array.Empty<string>(), "belongs to the legacy score pipeline (score_snapshots/strike_snapshots tables of the live database); that data is not in this dataset");
        E("Legacy dashboard page (/legacy)", "Option chain panel (Strike, IV, OI, OI %, Diff, LTP, depth imbalance per strike)", false, Array.Empty<string>(), "full-chain strike snapshots are not recorded in this dataset (only the 40-contract observer universe, whose OI/volume/quotes are in the long CSV); the legacy IV/depth-imbalance definitions live in the live-data service and were not re-implemented here");
        E("Legacy dashboard page (/legacy)", "OI profile panel, live options score trades, futures crossover trades, positions/performance panels", false, Array.Empty<string>(), "legacy paper-trading/score panels; not adaptive-observer metrics and not reconstructable from the recorded ticks");
        E("Adaptive commentary / Weak2 observation rows", "commentary events, Weak2 trigger observations and their post-hoc outcomes", false, Array.Empty<string>(), "event/experiment rows with forward-looking outcome fields (H5 targets, PnL): excluded on purpose, they are not bar metrics and contain future information relative to the bar");

        // ---- v2: Dashboard surfaces added after the v1 export (ratio cells, CORE DIRECTION, OPTION CONTEXT, DAY AVG, Residual AVG, research header)
        const string FR = "Futures grid CORE cells (raw (ratio))";
        E(FR, "Strict Δ cell: StrictDelta (StrictDelta / Volume)", false, Cols(r, "fratio_strict_raw", "fratio_strict_num", "fratio_strict_den", "fratio_strict_pct"));
        E(FR, "Enriched Δ cell: EnrichedDelta (EnrichedDelta / (buy + sell + unknown))", false, Cols(r, "fratio_enriched_raw", "fratio_enriched_num", "fratio_enriched_den", "fratio_enriched_pct"));
        E(FR, "MicroDev cell: time-weighted MicroDev (time-weighted TOB x 100)", false, Cols(r, "fratio_microdev_raw", "fratio_microdev_num", "fratio_microdev_den", "fratio_microdev_pct", "fratio_microdev_weight"));
        E(FR, "OFI cell: NetOFI (NetOFI / GrossOFI)", false, Cols(r, "fratio_ofi_raw", "fratio_ofi_num", "fratio_ofi_den", "fratio_ofi_pct", "fmicro_gross_ofi"));
        E("Futures grid AVG (visible rows)", "AVG row of the visible bars", false, Array.Empty<string>(), "the AVG row aggregates a DISPLAY window; any window is rebuilt from the exported fratio_*_num / _den (SUM(num)/SUM(den), never a mean of percentages); the expanding aggregate from the session start is exported as dayavg_fut_*");
        const string DA = "Futures grid DAY AVG (expanding from the first bar)";
        E(DA, "Dur s, Urgency, Bar ΔPx, Roll ΔPx, Roll OI Δ, ΔBasis, Roll Efficiency (arithmetic means)", false, Cols(r, "dayavg_fut_duration_s", "dayavg_fut_urgency_vps", "dayavg_fut_bar_px", "dayavg_fut_roll_px", "dayavg_fut_roll_oi", "dayavg_fut_basis", "dayavg_fut_efficiency"));
        E(DA, "Strict Δ / Enriched Δ / MicroDev / OFI (SUM(num)/SUM(den); MicroDev usable-seconds weighted)", false, Cols(r, "dayavg_fut_strict_raw", "dayavg_fut_strict_num", "dayavg_fut_strict_den", "dayavg_fut_strict_pct", "dayavg_fut_enriched_pct", "dayavg_fut_microdev_raw", "dayavg_fut_microdev_pct", "dayavg_fut_ofi_raw", "dayavg_fut_ofi_pct"));
        const string CD = "Options CORE DIRECTION grid (fixed strike, Auto Follow ON)";
        const string FS = "nifty_<date>_fixed_strike_direction.csv";
        E(CD, "Strict Δ (CE, PE, Strict Dir)", false, new[] { FS + ": auto_core_strict_{ce,pe,dir}_{raw,num,den,pct}" });
        E(CD, "Enriched Δ (CE, PE, Enriched Dir)", false, new[] { FS + ": auto_core_enriched_{ce,pe,dir}_{raw,num,den,pct}" });
        E(CD, "OI Δ (CE, PE, OI Dir = PE−CE)", false, new[] { FS + ": auto_core_oi_{ce,pe,dir}_{raw,num,den,pct}" });
        E(CD, "MicroDev (CE, PE, MicroDev Dir)", false, new[] { FS + ": auto_core_microdev_{ce,pe,dir}_{raw,num,den,pct}" });
        E(CD, "OFI (CE, PE, OFI Dir)", false, new[] { FS + ": auto_core_ofi_{ce,pe,dir}_{raw,num,den,pct}" });
        E(CD, "Selected strike, centre, CE/PE tokens", false, new[] { FS + ": auto_strike, auto_ce_token, auto_pe_token, auto_ce_row_present, auto_pe_row_present, auto_unavailable_reason" });
        E(CD, "Same block for the 09:30 FROZEN centre strike (non-moving series)", false, new[] { FS + ": f0930_core_*, f0930_strike, f0930_ce_token, f0930_pe_token" });
        const string XC = "Options OPTION CONTEXT grid (fixed strike)";
        E(XC, "Price Δ (CE, PE, Price Dir)", false, new[] { FS + ": auto_core_price_{ce,pe,dir}_{raw,num,den,pct}" });
        E(XC, "Roll ΔPx (CE, PE, Roll Price Dir)", false, new[] { FS + ": auto_core_roll_price_{ce,pe,dir}_{raw,num,den,pct}" });
        E(XC, "ΔIV (CE, PE, IV Dir)", false, new[] { FS + ": auto_ctx_iv_{ce,pe,dir}_{raw,num,den,pct}" });
        E(XC, "Activity (CE, PE, Activity Dir)", false, new[] { FS + ": auto_ctx_activity_{ce,pe,dir}_{raw,num,den,pct}" });
        E(XC, "Same block for the 09:30 FROZEN centre strike", false, new[] { FS + ": f0930_ctx_*" });
        E("Options grids AVG (visible rows)", "AVG row of the visible bars", false, Array.Empty<string>(), "display-window aggregate: rebuild from the exported raw / num / den cells (SUM/SUM); the expanding aggregate is the DAY AVG below");
        E("Options grids DAY AVG (the same exact strike/contract pair, expanding)", "CORE DIRECTION and OPTION CONTEXT DAY AVG rows", false, new[] { FS + ": auto_dayavg_core_{strict,enriched,oi,microdev,ofi}_*, auto_dayavg_ctx_{price,roll_price,iv,activity}_*, and the f0930_dayavg_* counterparts" });
        const string RA = "Residual grid DAY AVG / AVG";
        E(RA, "Residual DAY AVG, ATM+-2 view (Future Δ09:30, CE/PE Res %, Res Δ%, Directional, Adjacent Directional Δ, Straddle %, Quote Age)", false, Cols(r, "dayavg_resid_band_available_rows", "dayavg_resid_band_future_change", "dayavg_resid_band_ce_pct", "dayavg_resid_band_ce_delta_pct", "dayavg_resid_band_pe_pct", "dayavg_resid_band_pe_delta_pct", "dayavg_resid_band_directional_pct", "dayavg_resid_band_adjacent_directional_delta", "dayavg_resid_band_straddle_pct", "dayavg_resid_band_quote_age_s"));
        E(RA, "Residual DAY AVG, ATM view", false, Cols(r, "dayavg_resid_atm_available_rows", "dayavg_resid_atm_future_change", "dayavg_resid_atm_ce_pct", "dayavg_resid_atm_ce_delta_pct", "dayavg_resid_atm_pe_pct", "dayavg_resid_atm_pe_delta_pct", "dayavg_resid_atm_directional_pct", "dayavg_resid_atm_adjacent_directional_delta", "dayavg_resid_atm_straddle_pct", "dayavg_resid_atm_quote_age_s"));
        E(RA, "Residual AVG (visible rows; Direction / Relation are not aggregated)", false, Array.Empty<string>(), "display-window aggregate: the arithmetic mean of the exported residual columns over any window; the expanding aggregate is dayavg_resid_*");
        const string RH = "Research header / data quality / live shell";
        E(RH, "Date, boundary IST, bar, clock, expiry, selected strike, centre, Auto Follow, completed boundary", false, new[] { "session_date", "bar_seq", "end_ist", FS + ": auto_strike", "session_state: model_version, weekly_option_expiry" });
        E(RH, "Data: line (failed projections, basis not usable, missing fixed-strike rows, unavailable residual rows, Strong/Weak uncalibrated)", false, Cols(r, "basis_status", "basis_unavailable_reason", "flag_residual_atm_available", "flag_residual_band_available", "strong_status"), null, "each component of the data-quality line is exported as its own flag/reason column");
        E(RH, "NPT1 strategy state as of the boundary, recent events, commentary events, toasts, Live Quote panel, screenshots", false, Array.Empty<string>(), "paper-trading / commentary / UI state of the live system; not market metrics and not reconstructable from ticks (this task produces no trading output)");
        E("Additions that are NOT Dashboard metrics (derived-new)", "India VIX at bar end, age, change", false, Cols(r, "vix_end", "vix_age_end_s", "vix_start", "vix_change"));
        E("Additions that are NOT Dashboard metrics (derived-new)", "Futures five-level depth: cumulative bid/ask qty L1..L5, imbalance depth 1/3/5, time-weighted depth-5 imbalance", false, Cols(r, "fdepth_bid_cum_l1", "fdepth_bid_cum_l5", "fdepth_ask_cum_l1", "fdepth_ask_cum_l5", "fdepth_imbalance_d1", "fdepth_imbalance_d3", "fdepth_imbalance_d5", "fdepth_imbalance_d5_time_weighted", "fdepth_imbalance_d5_usable_s", "fdepth_book_age_end_s", "fdepth_book_states"));
        E("Additions that are NOT Dashboard metrics (derived-new)", "Option five-level depth, depth imbalance, premium_in_100_150, premium_band_eligible, dte_days", false, new[] { "nifty_<date>_option_contract_bars_long.csv: depth_*, premium_in_100_150, premium_band_eligible, dte_days" });
        E("Additions that are NOT Dashboard metrics (derived-new)", "Premium-band coverage per bar (CE / PE, closest to 125, reasons)", false, new[] { "nifty_<date>_premium_band_coverage.csv" });
        E("Additions that are NOT Dashboard metrics (derived-new)", "Strong threshold, prior-state count, |rolling strict ratio| for label recomputation", false, Cols(r, "strong_threshold", "strong_prior_state_count", "strong_status", "froll_abs_strict_delta_ratio_total"));

        // ---- persisted row properties not shown in any grid, via reflection (completeness guard)
        var covered = r.Columns.Select(c => c.SourceProperties).Where(s => s.Length > 0).ToList();
        var infrastructure = new HashSet<string>(StringComparer.Ordinal) { "Id", "SessionId", "BarSeq", "StartBarSeq", "EndBarSeq", "Side", "Variant", "StartAvailableAtUtc", "EndAvailableAtUtc" };
        foreach (var type in new[] { typeof(AdaptiveFutureBarRow), typeof(AdaptiveRollingStateRow), typeof(AdaptiveOptionBandBarRow), typeof(AdaptiveOptionResidualBarRow), typeof(AdaptiveFuturesSupplementalRow), typeof(AdaptiveBasisSupplementalRow), typeof(AdaptiveOptionsSupplementalRow) })
        {
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var key = type.Name + "." + p.Name;
                var hit = r.Columns.Where(c => Mentions(c.SourceProperties, key)).Select(c => c.Name).ToArray();
                if (hit.Length > 0)
                {
                    E("Persisted row property: " + type.Name, p.Name, !IsDisplayed(type.Name, p.Name), hit.Take(6).Concat(hit.Length > 6 ? new[] { $"(+{hit.Length - 6} more)" } : Array.Empty<string>()).ToArray());
                }
                else if (infrastructure.Contains(p.Name) || p.Name is "MetricsVersion" or "DurationSeconds")
                {
                    var cols = p.Name switch
                    {
                        "BarSeq" or "EndBarSeq" => Cols(r, "bar_seq"),
                        "StartBarSeq" => Cols(r, "froll_start_bar_seq"),
                        "StartAvailableAtUtc" => Cols(r, "start_ist", "start_utc"),
                        "EndAvailableAtUtc" => Cols(r, "end_ist", "end_utc"),
                        "Side" => Cols(r, "band_ce_contract_total", "band_pe_contract_total"),
                        "Variant" => Cols(r, "resid_atm_available", "resid_band_available"),
                        "DurationSeconds" => Cols(r, "duration_s"),
                        _ => Array.Empty<string>(),
                    };
                    E("Persisted row property: " + type.Name, p.Name, true, cols, cols.Length == 0 ? "storage key / versioning field of the database row, not a metric" : null, cols.Length > 0 ? "identity/time field carried by the context columns or by the CE/PE column prefixes" : "");
                }
                else if (key == "AdaptiveOptionBandBarRow.BandAvailable")
                {
                    E("Persisted row property: " + type.Name, p.Name, true, Cols(r, "flag_band_available", "band_unavailable_reason"));
                }
                else if (key == "AdaptiveOptionsSupplementalRow.ObservationStartUtc")
                {
                    E("Persisted row property: " + type.Name, p.Name, true, new[] { "nifty_<date>_session_state.csv: observation_start_ist" }, null, "repeats the session observation start on every supplemental row");
                }
                else
                {
                    E("Persisted row property: " + type.Name, p.Name, true, Array.Empty<string>(), "UNMAPPED - completeness check failure");
                }
            }
        }

        var strikeMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PriceStart"] = "os2_price_start", ["PriceEnd"] = "os2_price_end", ["PriceChange"] = "os2_price_change", ["TotalQuantity"] = "os2_total_quantity", ["StrictBuy"] = "os2_strict_buy", ["StrictSell"] = "os2_strict_sell",
            ["StrictUnknown"] = "os2_strict_unknown", ["StrictDelta"] = "os2_strict_delta", ["EnrichedBuy"] = "os2_enriched_buy", ["EnrichedSell"] = "os2_enriched_sell", ["EnrichedUnknown"] = "os2_enriched_unknown",
            ["EnrichedDelta"] = "os2_enriched_delta", ["TradeUpdates"] = "os2_trade_updates", ["OiStart"] = "os2_oi_start", ["OiEnd"] = "os2_oi_end", ["OiDelta"] = "os2_oi_delta", ["IvStart"] = "os2_iv_start", ["IvEnd"] = "os2_iv_end",
            ["IvChange"] = "os2_iv_change", ["ActivityPerSecond"] = "os2_activity_per_s", ["QuoteAgeEndSeconds"] = "os2_quote_age_end_s", ["TobTimeWeighted"] = "os2_tob_time_weighted", ["MicroDevTimeWeighted"] = "os2_microdev_time_weighted",
            ["TobUsableSeconds"] = "os2_tob_usable_s", ["NetOfi"] = "os2_net_ofi", ["GrossOfi"] = "os2_gross_ofi", ["OfiTransitions"] = "os2_ofi_transitions",
            ["Token"] = "token", ["TradingSymbol"] = "trading_symbol", ["Expiry"] = "expiry", ["Strike"] = "strike", ["Side"] = "side", ["BarSeq"] = "bar_seq", ["EndAvailableAtUtc"] = "end_ist",
        };
        foreach (var p in typeof(AdaptiveOptionStrikeBarRow).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.Name is "Id" or "SessionId" or "MetricsVersion")
            {
                E("Persisted row property: AdaptiveOptionStrikeBarRow", p.Name, true, Array.Empty<string>(), "storage key / versioning field of the database row, not a metric");
            }
            else if (strikeMap.TryGetValue(p.Name, out var longColumn) && OptionLong.Header.Contains(longColumn))
            {
                E("Persisted row property: AdaptiveOptionStrikeBarRow", p.Name, true, new[] { "nifty_<date>_option_contract_bars_long.csv: " + longColumn });
            }
            else if (p.Name is "DeltaStart" or "DeltaEnd" or "DeltaChange" or "VegaStart" or "VegaEnd" or "VegaChange")
            {
                // Added to the production observer (option-strike-v3 Greeks) after this exporter's baseline. Declared as deliberately not exported; exporting them is a versioned
                // dataset change that needs owner approval. Every OTHER unmapped property still fails the completeness check.
                E("Persisted row property: AdaptiveOptionStrikeBarRow", p.Name, true, Array.Empty<string>(), "NOT EXPORTED (gap): production Greeks field (option-strike-v3), computed by the engine replay but not written by dataset v2. Required to rebuild the Dashboard Greek Delta Direction / Vega Direction at bar level; adding it is a versioned dataset change that needs owner approval");
            }
            else
            {
                E("Persisted row property: AdaptiveOptionStrikeBarRow", p.Name, true, Array.Empty<string>(), "UNMAPPED - completeness check failure");
            }
        }

        _ = covered;
        return list;
    }

    private static bool Mentions(string sourceProperties, string key)
    {
        var i = 0;
        while ((i = sourceProperties.IndexOf(key, i, StringComparison.Ordinal)) >= 0)
        {
            var end = i + key.Length;
            if (end >= sourceProperties.Length || !char.IsLetterOrDigit(sourceProperties[end]))
            {
                return true;
            }

            i = end;
        }

        return false;
    }

    private static bool IsDisplayed(string type, string prop)
        => (type, prop) switch
        {
            ("AdaptiveFutureBarRow", "StrictDelta" or "EnrichedDelta" or "BarPriceDisplacement" or "DurationSeconds" or "StrictDeltaRatioTotal" or "StrictCoverage" or "EnrichedDeltaRatio" or "TradeUpdates") => true,
            ("AdaptiveRollingStateRow", "PriceDisplacement" or "StrictDelta" or "EnrichedDelta" or "RollingStrictAbsDeltaChange" or "OiChange" or "Efficiency" or "StrictDominanceEvolution" or "State" or "StrictDeltaRatioTotal" or "StrictQuoteCoverage" or "EnrichedDeltaRatio" or "RollingEnrichedDeltaChange" or "ReturnBps" or "OiChangePct" or "VolumePerSecond") => true,
            ("AdaptiveFuturesSupplementalRow", "MicroDevTimeWeighted" or "Ofi") => true,
            ("AdaptiveBasisSupplementalRow", "DeltaBasis" or "Status" or "SpotAgeEndSeconds" or "CoveredSeconds") => true,
            ("AdaptiveOptionsSupplementalRow", "CeOiDelta" or "PeOiDelta" or "CePosition" or "PePosition" or "CeDeltaIv" or "PeDeltaIv" or "IvSkewEnd" or "VolPcr" or "RollVolPcr" or "DayCeVolume" or "DayPeVolume" or "TokensObserved" or "UniverseTokenCount") => true,
            ("AdaptiveOptionBandBarRow", "CenterStrike" or "BandRolled" or "BarBandPriceChange" or "RollingBandPriceChange" or "ContractStrictDelta" or "ContractEnrichedDelta" or "ContractRollingStrictDelta" or "ContractStrictDeltaRatioTotal" or "NotionalStrictDeltaRatioTotal" or "ContractEnrichedDeltaRatio" or "NotionalEnrichedDeltaRatio" or "ContractStrictCoverage" or "NotionalStrictCoverage" or "ContractRollingStrictDeltaRatioTotal" or "NotionalRollingStrictDeltaRatioTotal" or "ContractRollingEnrichedDeltaRatio" or "NotionalRollingEnrichedDeltaRatio" or "RollingOiChangePct" or "ContractRollingActivityPerSecond" or "NotionalRollingActivityPerSecond" or "RollingReturnPct" or "RollingEfficiency" or "RollingOiChange" or "ContractRollingStrictAbsDeltaChange" or "ContractRollingEnrichedDelta" or "ContractRollingEnrichedDeltaChange" or "ContractRollingStrictCoverage" or "BarTradeUpdates" or "ContractTotalQuantity") => true,
            ("AdaptiveOptionResidualBarRow", _) => true,
            _ => false,
        };

    private static CsvTable CoverageTable(List<CoverageEntry> entries)
    {
        var t = new CsvTable { Header = new[] { "dashboard_surface", "metric", "hidden_or_diagnostic_or_sidecar_only", "exported_columns", "status", "unavailable_reason", "note" } };
        foreach (var e in entries)
        {
            t.Rows.Add(new[] { e.Surface, e.Metric, e.Hidden ? "true" : "false", string.Join(" | ", e.Columns), e.Columns.Length > 0 && e.Unavailable is null ? "exported" : e.Columns.Length > 0 ? "exported (values unavailable on this day)" : "not exported", e.Unavailable ?? "", e.Note }.Select(Fmt.Csv).ToArray());
        }

        return t;
    }

    private static string CoverageMarkdown(List<CoverageEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Dashboard coverage report").AppendLine();
        sb.AppendLine("Every metric of the adaptive observer dashboard (compact grids, Diagnostic-view hidden columns, residual variants, side/measurement toggles, header, sidecar rows that no grid shows) mapped to the exported wide-CSV column(s), or to an explicit unavailable reason. The persisted row properties are enumerated by reflection over the row classes, so a metric added to a row class without a mapping shows up as UNMAPPED and fails the export.");
        sb.AppendLine();
        sb.AppendLine($"Entries: {entries.Count}; exported: {entries.Count(e => e.Columns.Length > 0)}; not exported (with reason): {entries.Count(e => e.Columns.Length == 0)}; UNMAPPED: {entries.Count(e => e.Unavailable?.StartsWith("UNMAPPED", StringComparison.Ordinal) == true)}.");
        sb.AppendLine();
        foreach (var g in entries.GroupBy(e => e.Surface))
        {
            sb.AppendLine($"## {g.Key}").AppendLine();
            sb.AppendLine("| metric | hidden / sidecar-only | exported column(s) | unavailable reason / note |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var e in g)
            {
                string E(string s) => s.Replace("|", "\\|", StringComparison.Ordinal);
                sb.AppendLine($"| {E(e.Metric)} | {(e.Hidden ? "yes" : "")} | {(e.Columns.Length > 0 ? string.Join(", ", e.Columns.Select(c => "`" + E(c) + "`")) : "—")} | {E((e.Unavailable ?? "") + (e.Note.Length > 0 ? (e.Unavailable is null ? "" : " ") + "(" + e.Note + ")" : ""))} |");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    // ------------------------------------------------------------------ README
    private static string Readme(ExportResult r, string date, BuildInfo info, Dictionary<string, Avail> avail, List<CoverageEntry> coverage)
    {
        var f = r.Collected.Freeze;
        var sb = new StringBuilder();
        sb.AppendLine($"# NIFTY research dataset v2 - {date}").AppendLine();
        sb.AppendLine("Offline export for research from ticks recorded in the local database, replayed through the EXISTING production adaptive observer engine on the fixed 13,650 clock (`adaptive-fixed13650-v1`) exactly as `AdaptiveStateRecoveryService` replays a session. Every ratio is produced by the EXISTING Dashboard classes. No inference, no simulation, no scoring, no database access at export time.").AppendLine();
        sb.AppendLine("## Files").AppendLine();
        sb.AppendLine($"- `nifty_{date}_bars_wide.csv` - one row per COMPLETED bar ({r.Contexts.Count} bars, {r.Columns.Count} columns): identity/flags, futures bar, Dashboard ratio cells (`fratio_*`), 10-bar rolling state, Strong/Weak policy, futures Level-1 microstructure, basis (populated from spot), India VIX, five-level futures depth (`fdepth_*`), the changing ATM+-2 option band, CE-minus-PE relatives, fixed-09:30 residual baskets, centre-contract supplemental, observer-universe volumes, Dashboard DAY AVG rows (`dayavg_*`), basket identities and the strictly causal day-to-date context (`session_*`, `since0930_*`).");
        sb.AppendLine($"- `nifty_{date}_option_contract_bars_long.csv` - per bar x EVERY recorded weekly contract ({r.ContractBars.Rows.Count} rows, {r.ContractBars.Header.Count} columns): identity, `in_observer_universe`, basket roles, trade OHLC and flows, quote-mid OHLC, bid/ask end, quote/OI ages, book flags, all `option-strike-v2` fields (`os2_*`), five-level bid/ask price and quantity at the bar end, depth imbalance 1/3/5, `premium_in_100_150` (ask_end within 100-150 inclusive), `premium_band_eligible`, `dte_days`.");
        sb.AppendLine($"- `nifty_{date}_fixed_strike_direction.csv` - per bar, the Dashboard's CORE DIRECTION and OPTION CONTEXT rows (Price, Roll dPx, Strict, Enriched, OI PE-CE, MicroDev, OFI, IV, Activity) as raw / numerator / denominator / ratio for the strike an Auto-Follow-ON Dashboard shows (`auto_*`) and for the 09:30 frozen centre strike (`f0930_*`), plus their DAY AVG rows.");
        sb.AppendLine($"- `nifty_{date}_premium_band_coverage.csv` - BACKTEST_RULES rule 8 coverage: per bar and side, how many recorded contracts have a fresh two-sided ask in 100-150, the one closest to 125, and the reason when none exists.");
        sb.AppendLine($"- `nifty_{date}_basket_constituents.csv`, `nifty_{date}_session_state.csv`, `nifty_{date}_boundary_quotes.csv` (as of exactly 09:30:00 and 15:00:00 IST, every recorded contract), `nifty_{date}_partial_bar.csv` (the unfinished remainder), `metric_dictionary.csv/.md`, `coverage.csv`, `dashboard_coverage.csv/.md`, `checks.json/.md`, `export_info.json`.").AppendLine();
        sb.AppendLine("## Conventions").AppendLine();
        sb.AppendLine("- Numbers use invariant formatting (round-trip precision). Timestamps are ISO-8601 with explicit offset. **Empty = unavailable, never zero**; 0 is a real observation. Contracts are never spliced, strikes never substituted, quotes never interpolated or repaired.");
        sb.AppendLine("- Bar `end_ist` is the availability instant: every value uses information at or before it; the unfinished bar is excluded (it is in the partial-bar file). Verified by truncated-input replays (see `checks.md`).");
        sb.AppendLine("- `*_pct` ratio columns are percentage points (numerator / denominator x 100) as `RatioPart.Ratio` of the Dashboard defines them.");
        sb.AppendLine("- Kinds in `metric_dictionary.csv`: `existing` (production value as computed), `existing-on-read` (derived by the Dashboard classes on read), `derived-new` (added here: day-to-date context, basket identities, depth, VIX, premium-band flags, `froll_abs_strict_delta_ratio_total`), `context`.").AppendLine();
        sb.AppendLine("## This date").AppendLine();
        sb.AppendLine($"- Model `{AdaptiveFixedClockV1.ModelVersion}`, Q = {f.Definition.BaseBarVolume:N0}, {r.Contexts.Count} completed bars, unfinished remainder {r.Collected.Partial.AccumulatedVolume}. Future {f.Definition.FutureSymbol} (token {f.FutureToken}), weekly expiry {f.WeeklyOptionExpiry:yyyy-MM-dd} (DTE {f.WeeklyOptionExpiry.DayNumber - f.TradeDate.DayNumber}), universe {f.Options.Count} contracts.");
        sb.AppendLine(f.StrongThreshold is { } th
            ? $"- Strong/Weak: CALIBRATED. Threshold {th.ToString("R", CultureInfo.InvariantCulture)} from {f.StrongPriorStateCount} pooled rolling states of prior eligible dates (production rule, minimum 10 eligible prior dates)."
            : $"- Strong/Weak: UNCALIBRATED ({f.StrongReason}). No Strong/Weak labels; the raw |StrictDeltaRatioTotal| is exported.");
        sb.AppendLine(f.SpotToken is null ? "- Spot: no spot ticks on this date, basis columns are empty with a reason." : $"- Spot (NSE:26000): {r.Collected.SpotTicks} ticks fed; basis uses the 5-second spot-freshness rule of `futures-basis-v2`.");
        sb.AppendLine(f.ResidualAnchor is null ? "- 09:30 residual anchor: NOT built (futures or option quotes not fresh at 09:30); residual columns are empty." : $"- 09:30 residual anchor: frozen causally by the engine after 09:30:00; centre strike {f.ResidualAnchor.CenterStrike:0}.").AppendLine();
        sb.AppendLine("## Source / build identity").AppendLine();
        sb.AppendLine("```json");
        sb.AppendLine(JsonSerializer.Serialize(info.Values, new JsonSerializerOptions { WriteIndented = true }));
        sb.AppendLine("```").AppendLine();
        sb.AppendLine("## Preview (selected columns)").AppendLine();
        var preview = new[] { "bar_id", "end_ist", "fut_close", "fratio_strict_pct", "fratio_microdev_pct", "fratio_ofi_pct", "froll_state", "strong_status", "vix_end", "fdepth_imbalance_d5", "basis_delta", "band_center_strike", "resid_band_directional_residual_pct", "session_volume_cum", "dayavg_fut_strict_pct" };
        var idx = preview.Select(p => r.Columns.ToList().FindIndex(c => c.Name == p)).Where(i => i >= 0).ToArray();
        sb.AppendLine("| " + string.Join(" | ", idx.Select(i => r.Columns[i].Name)) + " |");
        sb.AppendLine("|" + string.Concat(idx.Select(_ => "---|")));
        foreach (var i in new[] { 0, 1, 24, 25, 26, 27, 60, r.Contexts.Count - 1 }.Where(i => i >= 0 && i < r.Contexts.Count).Distinct())
        {
            sb.AppendLine("| " + string.Join(" | ", idx.Select(j => r.Wide.Rows[i][j])) + " |");
        }

        return sb.ToString();
    }
}
