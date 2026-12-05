// Research dataset v2 (fixed 13,650 clock, dashboard-exact). Offline: the database is touched ONLY by the 'discover' and 'freeze' commands, through a READ ONLY transaction.
//
//   dotnet run -c Release --project tools/ResearchDatasetExport -- discover --out <dataset root>
//   dotnet run -c Release --project tools/ResearchDatasetExport -- freeze   --out <dataset root> [--dates yyyy-MM-dd,...]
//   dotnet run -c Release --project tools/ResearchDatasetExport -- export   --out <dataset root> [--dates ...] [--zip <file.zip>] [--quick]
//
// The connection string comes from the environment variable ConnectionStrings__NiftySignalDb and is never printed.
using System.Globalization;

namespace ResearchDatasetExport;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var command = args.Length > 0 ? args[0] : "";
            if (RegistryCommands.Handles(command))
            {
                return RegistryCommands.Run(args); // registry operator commands: manifest and registry files only, no market data
            }

            if (CoverageMatrix.Handles(command))
            {
                return CoverageMatrix.Run(args); // offline reports over already exported dataset files: no database, no raw ticks
            }

            // Fail closed before anything is created or opened: no valid research manifest, no session.
            var eligible = ResearchSessionRegistry.Load();
            string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
            var root = Arg("--out") ?? (command == "probe" ? "" : throw new ArgumentException("--out <dataset root directory> is required."));
            var only = Arg("--dates")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet();
            ResearchSessionRegistry.Allowed(Array.Empty<DateOnly>(), eligible, only);
            switch (command)
            {
                case "discover":
                {
                    var path = Path.Combine(root, "discovery.md");
                    if (File.Exists(path))
                    {
                        throw new InvalidOperationException($"{path} already exists; never overwritten.");
                    }

                    Directory.CreateDirectory(root);
                    await using var ro = await Infra.ReadOnlyDb.OpenAsync();
                    var facts = await Discovery.CollectAsync(ro.Db, CancellationToken.None, Console.WriteLine, eligible);
                    Infra.WriteText(path, Discovery.Markdown(facts));
                    Console.WriteLine($"discovery written: {path} ({facts.Count} dates)");
                    return 0;
                }

                case "freeze":
                {
                    var rawDir = Path.Combine(root, "raw");
                    Directory.CreateDirectory(rawDir);
                    await using var ro = await Infra.ReadOnlyDb.OpenAsync();
                    foreach (var day in ResearchSessionRegistry.Allowed(await Stage1.TradingDatesAsync(ro.Db, CancellationToken.None), eligible)) // never a date outside the authorized set, with or without --dates
                    {
                        if (only is not null && !only.Contains(day))
                        {
                            continue;
                        }

                        var inst = await Stage1.ResolveAsync(ro.Db, day, CancellationToken.None);
                        if (inst is null)
                        {
                            Console.WriteLine($"{Infra.Date(day)}: no future/weekly options in the instrument master, skipped");
                            continue;
                        }

                        var dir = await Stage1.FreezeAsync(ro.Db, inst, rawDir, CancellationToken.None);
                        Console.WriteLine($"{Infra.Date(day)}: frozen -> {dir}");
                    }

                    return 0;
                }

                case "probe":
                {
                    foreach (var name in await AdaptiveCompare.ListDatabasesAsync())
                    {
                        Console.WriteLine(name);
                    }

                    return 0;
                }

                case "export":
                {
                    var rawRoot = Arg("--raw") ?? Path.Combine(root, "raw");
                    var commandLine = "dotnet run -c Release --project tools/ResearchDatasetExport -- " + string.Join(' ', args);
                    return await ExportRun.RunAsync(root, rawRoot, only, args.Contains("--quick"), Arg("--zip"), commandLine);
                }

                default:
                    throw new ArgumentException("Unknown command '" + command + "'. Use discover | freeze | export.");
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetType().Name + ": " + e.Message);
            return 2;
        }
    }
}
