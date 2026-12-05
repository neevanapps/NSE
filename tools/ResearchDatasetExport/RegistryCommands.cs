using System.Globalization;

namespace ResearchDatasetExport;

/// <summary>
/// Operator commands of the prospective session registry. They read the manifest and the registry file only (never market data, never the database):
///   dotnet run -c Release --project tools/ResearchDatasetExport -- register --date 2026-12-08 --purpose "text" --protocol-version v1 [--partition development] [--expiry yyyy-MM-dd] [--dte n]
///   dotnet run -c Release --project tools/ResearchDatasetExport -- verify   --date 2026-12-08[,2026-12-09,...]
/// Environment: NSE_RESEARCH_MANIFEST (the existing manifest) and NSE_RESEARCH_SESSION_REGISTRY (the registry file; created by the first registration).
/// The registration time is the machine clock converted to IST; there is no option to set it.
/// </summary>
public static class RegistryCommands
{
    public static bool Handles(string command) => command is "register" or "register-retroactive" or "verify";

    public static int Run(string[] args, Func<DateTimeOffset>? clock = null, Action<string>? output = null)
    {
        output ??= Console.WriteLine;
        clock ??= () => DateTimeOffset.Now;
        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        var manifestPath = Environment.GetEnvironmentVariable(ResearchSessionRegistry.EnvVar);
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new InvalidOperationException($"{ResearchSessionRegistry.EnvVar} is not set; no session can be registered or verified without the manifest.");
        }

        var manifest = ResearchSessionRegistry.ParseManifest(ResearchSessionRegistry.ReadRegistry(manifestPath));
        var registryPath = Arg("--registry") ?? Environment.GetEnvironmentVariable(ProspectiveSessionRegistry.EnvVar);
        var existing = !string.IsNullOrWhiteSpace(registryPath) && File.Exists(registryPath) ? File.ReadAllText(registryPath) : "";
        var dates = (Arg("--date") ?? throw new ArgumentException("--date yyyy-MM-dd[,...] is required.")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();

        if (args[0] == "verify")
        {
            var entries = existing.Length == 0 ? null : ProspectiveSessionRegistry.ParseEntries(existing, manifest);
            foreach (var d in dates)
            {
                var decision = ProspectiveSessionRegistry.Describe(d, manifest, entries);
                output($"{d:yyyy-MM-dd}  {(decision.Authorized ? "ELIGIBLE" : "DENIED")}  source={decision.Source}  partition={decision.Partition}  {decision.Reason}");
            }

            return 0;
        }

        if (string.IsNullOrWhiteSpace(registryPath))
        {
            throw new InvalidOperationException($"{ProspectiveSessionRegistry.EnvVar} (or --registry <file>) is required to register a session.");
        }

        if (dates.Count != 1)
        {
            throw new ArgumentException("register takes exactly one --date.");
        }

        if (args[0] == "register-retroactive")
        {
            string Need(string n) => Arg(n) ?? throw new ArgumentException($"{n} is required for a retroactive authorization.");
            var rtext = ProspectiveSessionRegistry.RegisterRetroactive(existing, manifest, dates[0], Need("--purpose"), Need("--protocol-version"), clock(), Need("--approval-ref"),
                Need("--previous-exposure"), Need("--source"), Need("--quality"), Need("--contamination"), Arg("--metric-coverage") ?? "to be measured by the dataset v3 export",
                Arg("--expiry") is { } rx ? DateOnly.ParseExact(rx, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
                Arg("--dte") is { } rn ? int.Parse(rn, CultureInfo.InvariantCulture) : null);
            var rtemp = registryPath + ".tmp";
            File.WriteAllText(rtemp, rtext);
            File.Move(rtemp, registryPath, overwrite: true);
            output($"retroactive development authorization recorded for {dates[0]:yyyy-MM-dd} at {clock().ToOffset(ProspectiveSessionRegistry.Ist):yyyy-MM-dd HH:mm:ss} IST (not prospective)");
            return 0;
        }

        var purpose = Arg("--purpose") ?? throw new ArgumentException("--purpose \"intended research purpose\" is required.");
        var protocol = Arg("--protocol-version") ?? throw new ArgumentException("--protocol-version is required (the research protocol version that applies).");
        var partition = Arg("--partition") ?? "development";
        var text = ProspectiveSessionRegistry.Register(existing, registryPath, manifest, dates[0], partition, purpose, protocol, clock(),
            Arg("--expiry") is { } x ? DateOnly.ParseExact(x, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            Arg("--dte") is { } n ? int.Parse(n, CultureInfo.InvariantCulture) : null);
        var temp = registryPath + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, registryPath, overwrite: true);
        output($"registered {dates[0]:yyyy-MM-dd} as {partition} at {clock().ToOffset(ProspectiveSessionRegistry.Ist):yyyy-MM-dd HH:mm:ss} IST");
        return 0;
    }
}
