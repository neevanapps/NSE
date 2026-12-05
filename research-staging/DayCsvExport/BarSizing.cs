using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Trading.Llm;

namespace DayCsvExport;

/// <summary>
/// The base-bar-volume method of one export: V1 (the existing rule, default; nothing else in the package changes) or the leak-free prior-sessions rules M0 / M1
/// (<see cref="OpeningVolumeProjectionV2"/>). M0/M1 read volume_history.csv and use only sessions strictly before the trade date.
/// </summary>
public sealed class BarSizing
{
    public required string Method { get; init; }

    public double? Beta { get; init; }

    public string? HistoryPath { get; init; }

    public string? HistorySha256 { get; init; }

    public IReadOnlyList<VolumeHistoryRow> History { get; init; } = Array.Empty<VolumeHistoryRow>();

    public BarSizeDecision? Decision { get; private set; }

    /// <summary>Bar-scale multiplier of the research experiment (1.0 = none). ScaleGiven is true only when --bar-scale was passed, so a default run is unchanged.</summary>
    public double Scale { get; init; } = 1.0d;

    public bool ScaleGiven { get; init; }

    public bool IsV1 => Method == "V1";

    /// <summary>The fixed traded-volume bar of the dataset request (FIXED_Q13650_V1): one constant quantity Q on every date, no forecast, no history.</summary>
    public const string FixedMethod = "FIXED_Q13650_V1";

    /// <summary>Q in the same quantity units as fut_volume / base_bar_volume (underlying units, NOT lots): 210 lots x 65.</summary>
    public const long FixedQ = 13_650;

    public bool IsFixed => Method == FixedMethod;

    public static BarSizing Parse(string method, string? historyPath, double? scale = null, DateOnly? sessionDate = null)
    {
        if (scale is not null)
        {
            if (method != "M1")
            {
                throw new ArgumentException("--bar-scale multiplies the M1 target: it needs --bar-method M1.");
            }

            if (sessionDate is null)
            {
                throw new ArgumentException("--bar-scale needs --session-date yyyy-MM-dd (checked against the sealed-session guard before any session data is opened).");
            }

            SealedSessionGuard.Require(sessionDate.Value, Environment.GetEnvironmentVariable);
        }

        switch (method)
        {
            case FixedMethod:
                if (scale is not null)
                {
                    throw new ArgumentException("--bar-scale does not apply to the fixed-volume method.");
                }

                return new BarSizing { Method = FixedMethod };
            case "V1":
                return new BarSizing { Method = "V1" };
            case "M0":
            case "M1":
                if (historyPath is null)
                {
                    throw new ArgumentException($"--bar-method {method} needs --volume-history <volume_history.csv>.");
                }

                var history = VolumeHistory.ReadCsv(historyPath);
                if (scale is not null)
                {
                    SealedSessionGuard.RequireHistory(history.Select(h => h.Date), Environment.GetEnvironmentVariable);
                }

                return new BarSizing
                {
                    Scale = scale ?? 1.0d,
                    ScaleGiven = scale is not null,
                    Method = method,
                    Beta = method == "M0" ? OpeningVolumeProjectionV2.BetaM0 : OpeningVolumeProjectionV2.BetaM1,
                    HistoryPath = Path.GetFullPath(historyPath),
                    HistorySha256 = DatasetFiles.Sha256File(historyPath),
                    History = history,
                };
            default:
                throw new ArgumentException("--bar-method must be V1, M0 or M1.");
        }
    }

    /// <summary>The sizer handed to the existing freeze builder; null for V1 so the existing rule runs untouched. The decision is kept for the provenance fields.</summary>
    public Func<long, int, int, long>? Sizer(DateOnly day)
    {
        if (IsV1)
        {
            return null;
        }

        if (IsFixed)
        {
            return (opening, covered, lot) =>
            {
                if (lot <= 0 || FixedQ % lot != 0)
                {
                    throw new InvalidOperationException($"Units check failed: Q={FixedQ} is not a whole number of lots of {lot}; refusing to produce a misleading dataset.");
                }

                return FixedQ;
            };
        }

        var priors = VolumeHistory.Eligible(History);
        return (opening, covered, lot) =>
        {
            Decision = OpeningVolumeProjectionV2.Resolve(day, opening, covered == 15, priors, Beta!.Value, lot);
            if (ScaleGiven)
            {
                Decision = OpeningVolumeProjectionV2.ApplyScale(Decision, Scale, lot);
            }

            return Decision.BaseBar;
        };
    }

    public Dictionary<string, object?> Constants() => new()
    {
        ["TARGET_WINDOW_BARS"] = OpeningVolumeProjectionV2.TargetWindowBars,
        ["LOOKBACK"] = OpeningVolumeProjectionV2.Lookback,
        ["MIN_PRIOR"] = OpeningVolumeProjectionV2.MinPrior,
        ["BETA"] = Beta,
        ["CLAMP_LOW"] = OpeningVolumeProjectionV2.ClampLow,
        ["CLAMP_HIGH"] = OpeningVolumeProjectionV2.ClampHigh,
        ["ROUNDING_LOTS"] = OpeningVolumeProjectionV2.RoundingLots,
    };

    public static string Num(double? v) => v is null ? "" : v.Value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Provenance for export_info.json.</summary>
    public Dictionary<string, object?> InfoValues()
    {
        var d = new Dictionary<string, object?> { ["barMethod"] = Method };
        if (IsFixed)
        {
            d["constants"] = new Dictionary<string, object?> { ["Q"] = FixedQ, ["UNITS"] = "underlying quantity units (same as fut_volume and baseBarVolume), not lots", ["Q_LOTS_OF_65"] = FixedQ / 65 };
            d["note"] = "fixed traded-volume bar: every completed bar holds exactly Q units; no opening-volume forecast, no volume history, no per-day or intraday resizing";
            return d;
        }

        if (IsV1)
        {
            d["note"] = "V1 live rule OpeningVolumeProjectionV1.SelectBaseBarVolume (the default); no volume history is used";
            return d;
        }

        var x = Decision!;
        d["constants"] = Constants();
        d["volumeHistoryFile"] = HistoryPath;
        d["volumeHistorySha256"] = HistorySha256;
        d["methodStatus"] = x.MethodStatus;
        d["openingFallback"] = x.OpeningFallback;
        d["fallbackSource"] = x.FallbackSource;
        d["baselineSessions"] = x.BaselineSessions.Select(s => s.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
        d["baseline"] = x.Baseline;
        d["openRef"] = x.OpenRef;
        d["openingVolume"] = x.OpeningVolume;
        d["relOpen"] = x.RelOpen;
        d["adj"] = x.Adj;
        d["clampHit"] = x.ClampHit;
        d["rawBar"] = x.RawBar;
        d["baseBar"] = x.BaseBar;
        if (ScaleGiven)
        {
            d["barScale"] = Scale;
            d["targetContractsBeforeScale"] = x.TargetBeforeScale;
            d["targetContractsAfterScaleUnrounded"] = x.TargetAfterScale;
            d["targetContractsAfterScaleAndRounding"] = x.BaseBar;
            d["sealedSessionGuard"] = new Dictionary<string, object?>
            {
                ["cutoffDate"] = SealedSessionGuard.CutoffDate,
                ["overrideEnvironmentVariable"] = SealedSessionGuard.EnvVar,
                ["overrideSet"] = false,
                ["latestSessionInVolumeHistory"] = History.Max(h => h.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["statement"] = "no session after " + SealedSessionGuard.CutoffDate + " was read by this export (the guard refuses it unless the override variable is set, which it was not)",
            };
        }

        return d;
    }

    /// <summary>Rows appended to session_state.csv: (name, source, value, reason).</summary>
    public IEnumerable<(string Name, string Source, object? Value, string? Reason)> SessionRows()
    {
        if (IsFixed)
        {
            yield return ("bar_method", "export method", Method, null);
            yield return ("bar_q", "fixed request constant", FixedQ, null);
            yield return ("bar_q_units", "units of fut_volume / base_bar_volume", "underlying quantity units (not lots); Q / lot_size = 210 lots of 65", null);
            yield return ("bar_method_base_bar", "equals Q on every date", FixedQ, null);
            yield break;
        }

        var x = Decision!;
        string? ReasonIf(bool unavailable, string why) => unavailable ? why : null;
        var insufficient = x.MethodStatus != OpeningVolumeProjectionV2.StatusOk;
        yield return ("bar_method", "export option --bar-method", Method, null);
        yield return ("bar_method_constants", "OpeningVolumeProjectionV2", string.Join(';', Constants().Select(kv => $"{kv.Key}={Convert.ToString(kv.Value, CultureInfo.InvariantCulture)}")), null);
        yield return ("bar_method_status", "OpeningVolumeProjectionV2", x.MethodStatus, null);
        yield return ("bar_method_opening_fallback", "OpeningVolumeProjectionV2", x.OpeningFallback, null);
        yield return ("bar_method_fallback_source", "OpeningVolumeProjectionV2 (V1 fallback when history is insufficient)", string.IsNullOrEmpty(x.FallbackSource) ? null : x.FallbackSource, string.IsNullOrEmpty(x.FallbackSource) ? "no fallback: enough prior sessions" : null);
        yield return ("baseline_sessions", "volume_history.csv (prior sessions only)", string.Join(';', x.BaselineSessions.Select(s => s.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))), null);
        yield return ("baseline", "median window volume 09:30-15:00 of the baseline sessions", x.Baseline, ReasonIf(insufficient, "insufficient prior sessions"));
        yield return ("open_ref", "median opening volume of the same sessions", x.OpenRef, ReasonIf(insufficient, "insufficient prior sessions"));
        yield return ("bar_method_opening_volume", "opening volume of the trade date (09:15-09:30)", x.OpeningVolume, null);
        yield return ("rel_open", "opening volume / open_ref", x.RelOpen, ReasonIf(insufficient, "insufficient prior sessions"));
        yield return ("adj", "clamp(rel_open ^ BETA, CLAMP_LOW, CLAMP_HIGH)", x.Adj, ReasonIf(insufficient, "insufficient prior sessions"));
        yield return ("clamp_hit", "adj differs from the unclamped rel_open ^ BETA", insufficient ? null : x.ClampHit, ReasonIf(insufficient, "insufficient prior sessions"));
        yield return ("raw_bar", "baseline / TARGET_WINDOW_BARS * adj", x.RawBar, ReasonIf(insufficient, "insufficient prior sessions"));
        if (ScaleGiven)
        {
            yield return ("bar_scale", "export option --bar-scale (research experiment)", Scale, null);
            yield return ("bar_target_before_scale", "M1 target before the scale: raw_bar, or the V1 fallback value when history is insufficient", x.TargetBeforeScale, null);
            yield return ("bar_target_after_scale_unrounded", "target before scale * bar scale", x.TargetAfterScale, null);
        }

        yield return ("bar_method_base_bar", "round(raw_bar / lot) * lot (or the V1 fallback value)", x.BaseBar, null);
    }
}
