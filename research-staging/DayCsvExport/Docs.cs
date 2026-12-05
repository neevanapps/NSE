using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Trading.Adapters;

namespace DayCsvExport;

public sealed record CoverageEntry(string Surface, string Metric, bool Hidden, string[] Columns, string? Unavailable, string Note = "");

public static class Docs
{
    public static void Write(string outDir, string date, ExportResult r, BuildInfo info)
    {
        File.WriteAllText(Path.Combine(outDir, "export_info.json"), JsonSerializer.Serialize(info.Values, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_session_state.csv"), SessionState(r, r.BarSizing).ToCsv(), new UTF8Encoding(false));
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

    // ------------------------------------------------------------------ session state (one row)
    public static CsvTable SessionState(ExportResult r, BarSizing? sizing = null)
    {
        var f = r.Collected.Freeze;
        var anchor = f.ResidualAnchor;
        var rows = new (string Name, string Dashboard, object? Value, string? Reason)[]
        {
            ("trade_date", "AdaptiveSessionStateRow.TradeDate", f.TradeDate, null),
            ("model_version", "AdaptiveSessionStateRow.ModelVersion / dashboard 'Model'", f.ModelVersion, null),
            ("future_token", "AdaptiveSessionStateRow.FutureToken", f.FutureToken, null),
            ("future_symbol", "AdaptiveSessionStateRow.FutureSymbol", f.Definition.FutureSymbol, null),
            ("future_expiry", "AdaptiveSessionStateRow.FutureExpiry", f.Definition.FutureExpiry, null),
            ("lot_size", "AdaptiveSessionStateRow.LotSize", f.Definition.LotSize, null),
            ("risk_free_rate", "AdaptiveSessionStateRow.RiskFreeRate", f.RiskFreeRate, null),
            ("weekly_option_expiry", "AdaptiveSessionStateRow.WeeklyOptionExpiry", f.WeeklyOptionExpiry, null),
            ("option_universe_size", "AdaptiveSessionStateRow.OptionUniverseJson (count)", f.Options.Count, null),
            ("base_bar_volume", "AdaptiveSessionStateRow.BaseBarVolume / dashboard 'Base bar'", f.Definition.BaseBarVolume, null),
            ("rolling_window_bars", "AdaptiveSessionStateRow.RollingWindowBars", f.Definition.RollingWindowBars, null),
            ("rolling_window_volume", "AdaptiveSessionStateRow.RollingWindowVolume / dashboard 'Rolling volume'", f.Definition.RollingWindowVolume, null),
            ("signal_start_ist", "(09:30 anchor instant)", Fmt.Ist8601(f.SignalStartUtc), null),
            ("observation_start_ist", "AdaptiveSessionStateRow.ObservationStartUtc", Fmt.Ist8601(f.ObservationStartUtc), null),
            ("strong_threshold", "AdaptiveSessionStateRow.StrongThreshold / dashboard 'Strong threshold'", f.StrongThreshold, f.StrongThreshold is null ? "the strong threshold needs the historical discovery state of prior sessions, which this dataset does not contain; every adaptive state label is therefore Normal" : null),
            ("future_at_0930", "AdaptiveSessionStateRow.Future0930 / dashboard 'Future at 09:30'", anchor?.Future0930, anchor is null ? "residual anchor not completed" : null),
            ("synthetic_weekly_underlying_0930", "AdaptiveSessionStateRow.SyntheticWeeklyUnderlying0930", anchor?.SyntheticUnderlying0930, anchor is null ? "residual anchor not completed" : null),
            ("residual_center_strike", "AdaptiveSessionStateRow.ResidualCenterStrike / dashboard 'Diagnostic center'", anchor?.CenterStrike, anchor is null ? "residual anchor not completed" : null),
            ("residual_anchor_completed_ist", "AdaptiveSessionStateRow.ResidualAnchorCompletedAtUtc", anchor is null ? null : Fmt.Ist8601(anchor.AnchorTimeUtc), anchor is null ? "residual anchor not completed" : null),
            ("residual_components", "dashboard 'Components'", anchor is null ? null : $"{anchor.Calls.Count} CE + {anchor.Puts.Count} PE", null),
            ("opening_window_start_ist", "AdaptiveSessionStateRow.OpeningWindowStartUtc", Fmt.Ist8601(new DateTimeOffset(f.TradeDate.ToDateTime(new TimeOnly(9, 15)), Fmt.Ist)), null),
            ("opening_window_end_ist", "AdaptiveSessionStateRow.OpeningWindowEndUtc", Fmt.Ist8601(new DateTimeOffset(f.TradeDate.ToDateTime(new TimeOnly(9, 30)), Fmt.Ist)), null),
            ("opening_volume", "AdaptiveSessionStateRow.OpeningVolume / dashboard 'Observed opening volume'", OpeningVolume(r), null),
            ("estimator_input_opening_volume", "AdaptiveSessionStateRow.EstimatorInputOpeningVolume / dashboard 'Estimator input'", OpeningVolume(r), "equals the observed opening volume (no median fallback was needed: the opening was fully covered)"),
            ("uses_median_opening_fallback", "AdaptiveSessionStateRow.UsesMedianOpeningFallback / dashboard 'Calibration'", false, null),
            ("opening_coverage_minutes", "AdaptiveSessionStateRow.OpeningCoverageMinutes", 15, null),
            ("median_opening_sample_count", "AdaptiveSessionStateRow.MedianOpeningSampleCount", null, "not applicable: no fallback used"),
            ("estimator_name", "AdaptiveSessionStateRow.EstimatorName", nameof(OpeningVolumeProjectionV1), null),
            ("estimator_intercept", "AdaptiveSessionStateRow.EstimatorIntercept", OpeningVolumeProjectionV1.Intercept, null),
            ("estimator_slope", "AdaptiveSessionStateRow.EstimatorSlope", OpeningVolumeProjectionV1.Slope, null),
            ("target_bars_per_day", "AdaptiveSessionStateRow.TargetBarsPerDay", OpeningVolumeProjectionV1.TargetBarsPerDay, null),
            ("rounding_lots", "AdaptiveSessionStateRow.RoundingLots", OpeningVolumeProjectionV1.RoundingLots, null),
            ("estimated_full_day_volume", "AdaptiveSessionStateRow.EstimatedFullDayVolume / dashboard 'Expected day volume'", OpeningVolumeProjectionV1.PredictFullDayVolume(OpeningVolume(r)), null),
            ("strong_quantile", "AdaptiveSessionStateRow.StrongQuantile", null, "needs the historical discovery state; not in the dataset"),
            ("strong_threshold_prior_state_count", "AdaptiveSessionStateRow.StrongThresholdPriorStateCount", null, "needs the historical discovery state; not in the dataset"),
            ("is_historical_seed", "AdaptiveSessionStateRow.IsHistoricalSeed", null, "storage flag of the live database; not a market metric"),
            ("source_branch_commit", "AdaptiveSessionStateRow.SourceBranch / SourceCommitSha / BuildUtc", null, "production build provenance of the live session; the recorded dataset has none (the export's own build identity is in export_info.json)"),
        };
        var t = new CsvTable { Header = new[] { "name", "dashboard_or_row_source", "value", "unavailable_reason" } };
        var v1Only = new HashSet<string> { "estimator_name", "estimator_intercept", "estimator_slope", "target_bars_per_day", "rounding_lots", "estimated_full_day_volume" };
        var methodRows = sizing is { IsV1: false } ? sizing.SessionRows().ToArray() : Array.Empty<(string Name, string Source, object? Value, string? Reason)>();
        if (methodRows.Length > 0)
        {
            rows = rows.Select(x => v1Only.Contains(x.Name) ? (x.Name, x.Dashboard, (object?)null, (string?)$"not applicable: the base bar volume was chosen by method {sizing!.Method}, not by the V1 estimator") : x).ToArray();
        }

        foreach (var (n, s, v, why) in rows.Concat(methodRows.Select(x => (x.Name, x.Source, x.Value, x.Reason))))
        {
            t.Rows.Add(new object?[] { n, s, v, why }.Select(Fmt.Cell).ToArray());
        }

        return t;
    }

    private static long OpeningVolume(ExportResult r) => r.Collected.Futures.CumBefore(r.Collected.Freeze.SignalStartUtc);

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
        => c.Name.StartsWith("basis_", StringComparison.Ordinal) ? "no spot instrument or spot ticks in the dataset (futures-minus-spot basis cannot be computed)"
            : c.Name is "froll_strong_base_bar_seq" or "froll_weak1_bar_seq" ? "the adaptive state machine never left Normal because the strong threshold is unavailable for this dataset (needs prior-session discovery state)"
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
        const string basis = "no spot instrument/ticks in the dataset (the production metric exists, futures-basis-v2)";
        var list = new List<CoverageEntry>();
        void E(string surface, string metric, bool hidden, string[] cols, string? why = null, string note = "") => list.Add(new CoverageEntry(surface, metric, hidden, cols, why, note));

        // ---- header metrics
        const string H = "Adaptive panel header";
        E(H, "Runtime (Calibrating/Rebuilding/Live/Degraded/Closed)", false, Array.Empty<string>(), "live process state of the running observer; not a property of the recorded bars");
        E(H, "Base bar", false, new[] { "nifty_<date>_session_state.csv: base_bar_volume", "fut_volume" });
        E(H, "Rolling volume", false, new[] { "session_state: rolling_window_volume", "froll_window_volume" });
        E(H, "Expected day volume", false, new[] { "session_state: estimated_full_day_volume" });
        E(H, "Observed opening volume", false, new[] { "session_state: opening_volume" });
        E(H, "Estimator input", false, new[] { "session_state: estimator_input_opening_volume" });
        E(H, "Calibration (observed vs historical median)", false, new[] { "session_state: uses_median_opening_fallback" });
        E(H, "Valid-bar warm-up (n/10)", false, Cols(r, "consecutive_valid_bars", "flag_ready"));
        E(H, "Strong threshold", false, new[] { "session_state: strong_threshold" }, "needs prior-session discovery state; unavailable in this dataset (exported as empty with that reason)");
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
        E(FC, "State", false, Cols(r, "froll_state"), null, "with no strong threshold every label is Normal");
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
        E("Requested family", "Adaptive state labels", false, Cols(r, "froll_state", "froll_is_strong", "froll_weakening_sequence"), null, "exported, but every label is Normal: the strong threshold is unavailable for this dataset");
        E("Requested family", "Per-contract option OHLC", false, new[] { "nifty_<date>_option_contract_bars_long.csv" }, null, "derived from recorded ticks per instrument (trade prices and quote mids); not a dashboard metric; contract identity explicit, never spliced across ATM changes");
        E("Legacy dashboard page (/legacy)", "14-component composite score, score badge, fast/slow score", false, Array.Empty<string>(), "belongs to the legacy score pipeline (score_snapshots/strike_snapshots tables of the live database); that data is not in this dataset");
        E("Legacy dashboard page (/legacy)", "Option chain panel (Strike, IV, OI, OI %, Diff, LTP, depth imbalance per strike)", false, Array.Empty<string>(), "full-chain strike snapshots are not recorded in this dataset (only the 40-contract observer universe, whose OI/volume/quotes are in the long CSV); the legacy IV/depth-imbalance definitions live in the live-data service and were not re-implemented here");
        E("Legacy dashboard page (/legacy)", "OI profile panel, live options score trades, futures crossover trades, positions/performance panels", false, Array.Empty<string>(), "legacy paper-trading/score panels; not adaptive-observer metrics and not reconstructable from the recorded ticks");
        E("Adaptive commentary / Weak2 observation rows", "commentary events, Weak2 trigger observations and their post-hoc outcomes", false, Array.Empty<string>(), "event/experiment rows with forward-looking outcome fields (H5 targets, PnL): excluded on purpose, they are not bar metrics and contain future information relative to the bar");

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
        sb.AppendLine($"# NIFTY one-day CSV export - {date}").AppendLine();
        sb.AppendLine("Offline export for manual research from the immutable recorded tick dataset of the day, using the EXISTING adaptive observer calculations (no inference, no simulation, no database, no broker). October 9 is Development data.").AppendLine();
        sb.AppendLine("## Files").AppendLine();
        sb.AppendLine($"- `nifty_{date}_bars_wide.csv` - one row per COMPLETED adaptive futures bar ({r.Contexts.Count} bars, {r.Columns.Count} columns): identity/flags, futures bar, 10-bar rolling state, futures microstructure, basis (empty: no spot), changing ATM+-2 option band (CE and PE), CE-minus-PE relatives, fixed-09:30 residual baskets (ATM and ATM+-2), centre-contract supplemental, observer-universe volumes, basket identities, and the day-to-date context (`session_*`, `since0930_*`).");
        sb.AppendLine($"- `nifty_{date}_option_contract_bars_long.csv` - per bar x option contract ({r.ContractBars.Rows.Count} rows): explicit instrument identity, roles in the baskets, trade-price OHLC and volume, quote-mid OHLC, last bid/ask, OI. Contract identity is never spliced across ATM changes.");
        sb.AppendLine($"- `nifty_{date}_basket_constituents.csv` - members of every band basket (by `band_basket_id`) and of the two FIXED 09:30 residual baskets with their 09:30 price and IV.");
        sb.AppendLine($"- `nifty_{date}_session_state.csv` - the session header metrics (base bar volume, expected day volume, anchors, thresholds) with unavailable reasons.");
        sb.AppendLine("- `metric_dictionary.csv` / `.md` - formula, units, scope, baseline, identity, weighting, missing-value semantics, source and per-day availability of every column.");
        sb.AppendLine("- `dashboard_coverage.csv` / `.md` - every dashboard metric incl. hidden columns mapped to exported columns or an explicit unavailable reason.");
        sb.AppendLine("- `checks.md` - the offline correctness checks and their results.");
        sb.AppendLine("- `export_info.json` - source/build identity and export configuration.").AppendLine();
        sb.AppendLine("## Conventions").AppendLine();
        sb.AppendLine("- Numbers use invariant formatting (`.` decimal, no thousands separators, round-trip precision). Timestamps are ISO-8601 with explicit offset (`+05:30` IST columns, `Z` UTC columns). **An empty cell means unavailable - never zero** (the production database rows store 0 for unavailable option/residual readings; this export does not).");
        sb.AppendLine("- Bar `end_ist` is the availability instant: every value in a row uses information at or before it. The live unfinished bar is excluded.");
        sb.AppendLine("- Prefixes: `fut_` futures bar, `froll_` 10-bar rolling, `fmicro_` level-1 book sidecar, `basis_`, `band_ce_/band_pe_` the CHANGING ATM+-2 band, `band_rel_` CE minus PE (relative differences, not absolute flow), `resid_atm_/resid_band_` FIXED 09:30 baskets, `centre_` centre-contract supplemental (changing pair), `univ_` frozen observer option universe (40 contracts, not the full chain), `session_*` from the 09:15 session open, `since0930_*` from 09:30:00.");
        sb.AppendLine("- Changing-band measurements (cumulative or otherwise) and fixed-basket measurements are different quantities and are named so; never treat `band_*` cumulative sums as a fixed basket.").AppendLine();
        sb.AppendLine("## Day-to-date context (strictly causal)").AppendLine();
        sb.AppendLine("Every `session_*`/`since0930_*` value in a row is computed only from bars up to that row and recorded ticks available at or before the row's end (verified by truncating the input and comparing - see `checks.md`). The bar that crosses 09:30:00 is split EXACTLY on the futures trade tape (cumulative-volume slices, classification unchanged) for price, volume, VWAP, flow, trade updates and OI; bar-level sidecar metrics that cannot be split (futures book, option band flows) start with the first bar that STARTS at/after 09:30:00, and each such column group says so. Ratios and means are recomputed from cumulative numerators/denominators (never an average of ratios); OI is a snapshot (changes are current minus baseline for the same contracts); residual and IV means are expanding means over valid readings with observation counts.").AppendLine();
        sb.AppendLine("## Known gaps (documented, not hidden)").AppendLine();
        sb.AppendLine("- **Basis** (futures minus spot): no spot instrument/ticks in the dataset -> all `basis_*` empty (the production metric exists).");
        sb.AppendLine("- **Strong threshold / adaptive state**: needs prior-session discovery state -> every state label is `Normal`; `froll_strong_base_bar_seq`, `froll_weak1_bar_seq` empty.");
        sb.AppendLine("- **Greeks**: not an adaptive-observer or dashboard metric; not derived. IV exists only for the centre CE/PE and the skew (dashboard definition).");
        sb.AppendLine("- **Legacy `/legacy` page** (14-component score, full option chain, OI profile): needs live-database tables not in this dataset.");
        sb.AppendLine($"- Observer universe is {f.Options.Count} contracts; universe PCR/OI are for that universe, not the full chain.");
        sb.AppendLine();
        sb.AppendLine("## Source / build identity").AppendLine();
        sb.AppendLine("```json");
        sb.AppendLine(JsonSerializer.Serialize(info.Values, new JsonSerializerOptions { WriteIndented = true }));
        sb.AppendLine("```").AppendLine();
        sb.AppendLine("## Preview (selected columns, first rows, around 09:30 and the last rows)").AppendLine();
        var preview = new[] { "bar_id", "end_ist", "flag_pre_0930", "flag_crosses_0930", "fut_close", "fut_volume", "froll_efficiency", "froll_strict_delta_ratio_total", "fmicro_ofi", "band_center_strike", "band_vol_pcr_bar", "resid_band_directional_residual_pct", "session_volume_cum", "session_vwap", "session_strict_delta_ratio_total", "since0930_volume_cum", "since0930_efficiency", "since0930_univ_vol_pcr" };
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
