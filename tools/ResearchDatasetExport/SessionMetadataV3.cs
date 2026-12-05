using System.Reflection;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;

namespace ResearchDatasetExport;

/// <summary>
/// Dataset v3 per-session metadata written next to the data files: authorization, build and formula versions, conventions, and the measured coverage of this session. Everything is a measured fact of
/// the export; nothing is estimated and no outcome is looked at. Authorization is the fact that the guard (<see cref="ResearchSessionRegistry"/>) admitted the session: nothing else is claimed.
/// </summary>
public static class SessionMetadataV3
{
    public static string Json(ExportResult result, Collected col, string date)
    {
        var rolling = result.Rolling;
        var ix = rolling.Header.ToList();
        var eligibleByWindow = RollingWindows.Windows.ToDictionary(w => w.ToString(), w => rolling.Rows.Count(r => r[ix.IndexOf("window_bars")] == w.ToString() && r[ix.IndexOf("window_eligible")] == "true"));
        var longIx = result.ContractBars.Header.ToList();
        var greekRows = result.ContractBars.Rows.Count(r => r[longIx.IndexOf("os3_delta_change")].Length > 0);
        var depthBars = result.Contexts.Count(c => c.Pkg.Depth5 is { ValidDepthEvents: > 0 });
        var optionDepthRows = result.Contexts.Sum(c => c.Pkg.OptionsDepth5?.Count(o => o.Depth.ValidDepthEvents > 0) ?? 0);
        var meta = new Dictionary<string, object?>
        {
            ["dataset_version"] = "v3 (v2 files are unchanged and v3 columns/files are additive; dataset v2 remains reproducible from commit 72615af and the earlier release)",
            ["trade_date"] = date,
            ["authorization"] = new Dictionary<string, object?>
            {
                ["admitted_by"] = "ResearchSessionRegistry.Load (manifest development partition, ADR-004; prospective registry may only add sessions the manifest does not classify)",
                ["partition"] = "development",
                ["note"] = "development use only; exposure is as recorded in the manifest and docs/research/SESSION_ELIGIBILITY_AND_EXPOSURE.md",
            },
            ["exporter_assembly"] = typeof(SessionMetadataV3).Assembly.GetName().Version?.ToString(),
            ["exporter_informational_version"] = typeof(SessionMetadataV3).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            ["metric_versions"] = new Dictionary<string, object?>
            {
                ["futures_depth5"] = FuturesDepth5Bar.MetricsVersion,
                ["options_depth5"] = OptionDepth5Bar.MetricsVersion,
                ["option_strike"] = OptionStrikeBarMetrics.MetricsVersion,
                ["futures_microstructure"] = FuturesMicrostructureBar.MetricsVersion,
                ["rolling_windows"] = "dataset-v3-rolling-1 (production MarketSummary calculators over renumbered windows)",
            },
            ["conventions"] = new Dictionary<string, object?>
            {
                ["clock"] = "Fixed13650 futures volume bars",
                ["dte_calendar_days"] = "expiry date minus trade date in calendar days (0 on expiry day); the actual option expiry date is exported beside it",
                ["dte_trading_sessions"] = "NOT exported: no exchange holiday calendar is recorded in the data; trading-session DTE needs an owner-approved holiday source",
                ["band_centre"] = "centre of the band chosen at the START of the window's last bar (decision time); no future ATM mapping",
                ["direction"] = "CE minus PE for options (OI: PE minus CE); futures +1 up; OFI positive = buy pressure; MicroDev raw positive = bid-heavy (display inversion is a Dashboard concern)",
            },
            ["measured_coverage"] = new Dictionary<string, object?>
            {
                ["completed_bars"] = result.Contexts.Count,
                ["zero_duration_bars"] = result.Contexts.Count(c => c.Bar.DurationSeconds <= 0d),
                ["max_gap_from_previous_bar_s"] = result.Contexts.Select(c => c.Rec.GapSeconds ?? 0d).DefaultIfEmpty(0d).Max(),
                ["eligible_windows_by_size"] = eligibleByWindow,
                ["futures_bars_with_valid_depth5_events"] = depthBars,
                ["option_contract_bars_with_valid_depth5_events"] = optionDepthRows,
                ["option_contract_bar_rows"] = result.ContractBars.Rows.Count,
                ["rows_with_greek_delta_change"] = greekRows,
                ["recorded_ticks_fed"] = col.RowsFed,
            },
        };
        return JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true });
    }
}
