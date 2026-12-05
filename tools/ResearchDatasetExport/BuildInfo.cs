using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;

namespace ResearchDatasetExport;

/// <summary>Source/build identity and export configuration recorded next to the CSVs (export_info.json).</summary>
public sealed class BuildInfo
{
    public required Dictionary<string, object?> Values { get; init; }

    public static BuildInfo Collect(string rawDayDir, string commandLine, SessionFreeze freeze, Collected col, StrongHistory.Policy policy)
    {
        string Git(params string[] a) => Infra.Git(a);

        string Sha(string path) => File.Exists(path) ? Infra.Sha256File(path) : "missing";
        var manifestPath = Path.Combine(rawDayDir, "manifest.json");
        var asm = typeof(Program).Assembly.Location;
        var dir = Path.GetDirectoryName(asm)!;
        var status = Git("status", "--porcelain");
        var manifest = File.Exists(manifestPath) ? JsonDocument.Parse(File.ReadAllText(manifestPath)).RootElement : default;
        string? M(string name) => manifest.ValueKind == JsonValueKind.Object && manifest.TryGetProperty(name, out var v) ? v.ToString() : null;
        var values = new Dictionary<string, object?>
        {
            ["command"] = commandLine,
            ["gitBranch"] = Git("rev-parse", "--abbrev-ref", "HEAD"),
            ["gitCommit"] = Git("rev-parse", "HEAD"),
            ["gitTreeClean"] = status != "unknown" && status.Length == 0,
            ["gitUncommittedFiles"] = status.Length == 0 || status == "unknown" ? Array.Empty<string>() : status.Split('\n').Select(l => l.Trim()).ToArray(),
            ["exporterAssemblySha256"] = Sha(asm),
            ["adaptiveObserverAssemblySha256"] = Sha(Path.Combine(dir, "NiftySignal.AdaptiveObserver.dll")),
            ["dashboardAssemblySha256"] = Sha(Path.Combine(dir, "NiftySignal.Dashboard.dll")),
            ["hostAssemblySha256"] = Sha(Path.Combine(dir, "NiftySignal.Host.dll")),
            ["pricingAssemblySha256"] = Sha(Path.Combine(dir, "NiftySignal.Pricing.dll")),
            ["schemaVersion"] = Infra.SchemaVersion,
            ["dotnetRuntime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            ["rawInput"] = new Dictionary<string, object?>
            {
                ["directory"] = Path.GetFullPath(rawDayDir),
                ["manifestSha256"] = Sha(manifestPath),
                ["ticksGzSha256"] = Sha(Path.Combine(rawDayDir, "ticks.jsonl.gz")),
                ["manifestSha256Gz"] = M("sha256Gz"),
                ["manifestSha256Uncompressed"] = M("sha256Uncompressed"),
                ["rowsInManifest"] = M("rows"),
                ["window"] = M("window"),
                ["rowsFedToEngine"] = col.RowsFed,
            },
            ["replay"] = new Dictionary<string, object?>
            {
                ["path"] = "AdaptiveStateRecoveryService.RecoverAsync: per-token AdaptiveIncrementalTickNormalizer in Id order -> (AvailableAt, Id) sort -> engine.ProcessAvailabilityGroup",
                ["engine"] = "AdaptiveObserverEngine(fixed-clock definition, weekly expiry, risk-free 0.065, strong threshold, signalStart 09:30, universe, anchor null, spot token, projectStrikes true, selfAnchorCutoff 09:30)",
                ["lateSpotTicks"] = col.LateSpotTicks,
                ["spotTicksFed"] = col.SpotTicks,
            },
            ["strongPolicy"] = new Dictionary<string, object?>
            {
                ["threshold"] = policy.Threshold,
                ["priorStateCount"] = policy.PriorStateCount,
                ["eligiblePriorDates"] = policy.EligiblePriorDates,
                ["poolDates"] = policy.PoolDates.Select(Infra.Date).ToArray(),
                ["status"] = policy.Threshold is null ? policy.Reason : "calibrated",
                ["minimumPriorSessions"] = AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold,
                ["quantile"] = AdaptiveWeak2Classifier.StrongQuantile,
            },
            ["session"] = new Dictionary<string, object?>
            {
                ["tradeDate"] = freeze.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["futureToken"] = freeze.FutureToken,
                ["baseBarVolume"] = freeze.Definition.BaseBarVolume,
                ["rollingWindowBars"] = freeze.Definition.RollingWindowBars,
                ["signalStartUtc"] = freeze.SignalStartUtc.ToString("O", CultureInfo.InvariantCulture),
                ["residualAnchorBuilt"] = freeze.ResidualAnchor is not null,
                ["strongThreshold"] = freeze.StrongThreshold,
                ["optionUniverseSize"] = freeze.Options.Count,
                ["spotInstrument"] = freeze.SpotToken is null ? "none (no spot ticks on this date)" : "NSE:" + freeze.SpotToken + " (Nifty 50), frozen as the basis spot",
                ["vixInstrument"] = "NSE:" + Infra.VixToken + " (India VIX), read for the vix_* columns only",
                ["modelVersion"] = AdaptiveFixedClockV1.ModelVersion,
                ["riskFreeRate"] = freeze.RiskFreeRate,
            },
            ["dayToDateConfiguration"] = new Dictionary<string, object?>
            {
                ["sessionAnchor"] = "first completed bar (regular session open 09:15 IST)",
                ["since0930Anchor"] = "09:30:00.000 IST (freeze.SignalStartUtc)",
                ["crossingBarTreatment"] = "futures flow, price, volume, VWAP and OI are split exactly on the futures trade tape by cumulative-volume slices; bar-level sidecar metrics (book, option band) start with the first bar that starts at/after 09:30",
                ["efficiencyGranularity"] = "bar-close path (same granularity as the 10-bar rolling efficiency)",
                ["oiRule"] = "OI is a snapshot: latest observation at/before the instant; changes are current minus baseline for the SAME contracts; OI is never summed over time",
                ["timeMeanRule"] = "bar-duration-weighted mean treats each bar-end reading as constant over the bar (an approximation, labelled _time_mean)",
                ["missingValueRule"] = "unavailable is an empty cell, never zero",
            },
        };
        return new BuildInfo { Values = values };
    }
}
