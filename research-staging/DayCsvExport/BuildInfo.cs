using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Llm;

namespace DayCsvExport;

/// <summary>Source/build identity and export configuration recorded next to the CSVs (export_info.json).</summary>
public sealed class BuildInfo
{
    public required Dictionary<string, object?> Values { get; init; }

    public static BuildInfo Collect(string datasetDir, string manifestPath, string commandLine, SessionFreeze freeze, FreezeReport report, Collected col, BarSizing sizing)
    {
        string Git(params string[] a)
        {
            try
            {
                // git is asked about the repository this executable was built from, not about whatever directory the export happens to be started in
                var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(typeof(Program).Assembly.Location)! };
                foreach (var x in a)
                {
                    psi.ArgumentList.Add(x);
                }

                using var p = Process.Start(psi)!;
                var text = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                return text;
            }
            catch
            {
                return "unknown";
            }
        }

        string Sha(string path) => File.Exists(path) ? DatasetFiles.Sha256File(path) : "missing";
        var asm = typeof(Program).Assembly.Location;
        var dir = Path.GetDirectoryName(asm)!;
        var status = Git("status", "--porcelain");
        var manifest = File.Exists(manifestPath) ? JsonDocument.Parse(File.ReadAllText(manifestPath)).RootElement : default;
        string? M(string name) => manifest.ValueKind == JsonValueKind.Object && manifest.TryGetProperty(name, out var v) ? v.ToString() : null;
        var values = new Dictionary<string, object?>
        {
            ["exportedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["command"] = commandLine,
            ["gitBranch"] = Git("rev-parse", "--abbrev-ref", "HEAD"),
            ["gitCommit"] = Git("rev-parse", "HEAD"),
            ["gitTreeClean"] = status.Length == 0,
            ["gitUncommittedFiles"] = status.Length == 0 ? Array.Empty<string>() : status.Split('\n').Select(l => l.Trim()).ToArray(),
            ["exporterAssemblySha256"] = Sha(asm),
            ["adaptiveObserverAssemblySha256"] = Sha(Path.Combine(dir, "NiftySignal.AdaptiveObserver.dll")),
            ["tradingAdaptersAssemblySha256"] = Sha(Path.Combine(dir, "NiftySignal.Trading.Adapters.dll")),
            ["tradingLlmAssemblySha256"] = Sha(Path.Combine(dir, "NiftySignal.Trading.Llm.dll")),
            ["dotnetRuntime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            ["dataset"] = new Dictionary<string, object?>
            {
                ["directory"] = Path.GetFullPath(datasetDir),
                ["manifestSha256"] = Sha(manifestPath),
                ["rowsFileSha256"] = Sha(Path.Combine(datasetDir, DatasetFiles.Rows)),
                ["instrumentsSha256"] = Sha(Path.Combine(datasetDir, DatasetFiles.Instruments)),
                ["manifestVersion"] = M("version"),
                ["manifestCreatedUtc"] = M("createdUtc"),
                ["manifestSource"] = M("source"),
                ["rowsInManifest"] = M("rows"),
                ["rowsFed"] = col.RowsFed,
                ["freezeFingerprint"] = report.Fingerprint,
            },
            ["translator"] = new Dictionary<string, object?>
            {
                ["acceptFromUtc"] = col.Options.AcceptFromUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["acceptThroughUtc"] = col.Options.AcceptThroughUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["rowsTranslated"] = col.Counters.Translated,
                ["rowsQuarantined"] = col.Counters.Quarantined,
            },
            ["barSizing"] = sizing.InfoValues(),
            ["session"] = new Dictionary<string, object?>
            {
                ["tradeDate"] = freeze.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["futureToken"] = freeze.FutureToken,
                ["baseBarVolume"] = freeze.Definition.BaseBarVolume,
                ["rollingWindowBars"] = freeze.Definition.RollingWindowBars,
                ["signalStartUtc"] = freeze.SignalStartUtc.ToString("O", CultureInfo.InvariantCulture),
                ["strongThreshold"] = freeze.StrongThreshold,
                ["optionUniverseSize"] = freeze.Options.Count,
                ["spotInstrument"] = "none (no spot ticks in the dataset)",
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
