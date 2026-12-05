// Standalone one-day CSV export for manual research (offline; no inference, no simulation, no database, no broker).
//
//   dotnet run --project tools/DayCsvExport -- --dataset <dataset dir> --out <output dir> [--zip <file.zip>] [--no-checks]
//
// The dataset directory is the immutable local tick dataset (rows.jsonl.gz, instruments.json, manifest.json). The export runs the EXISTING adaptive-observer calculations through the trading
// adapter's translator (whose tap exposes each completed bar's package), adds strictly causal day-to-date context, and writes the CSV package described in the generated README.
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Llm;

namespace DayCsvExport;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Contains("--confluence-batch"))
        {
            return ConfluenceBatch.Run(args);
        }

        if (args.Contains("--fixed-volume-batch"))
        {
            return FixedVolumeBatch.Run(args);
        }

        try
        {
            string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
            var datasetDir = Arg("--dataset") ?? throw new ArgumentException("--dataset <directory> is required.");
            var outDir = Arg("--out") ?? throw new ArgumentException("--out <directory> is required.");
            var zipPath = Arg("--zip");
            var runChecks = !args.Contains("--no-checks");
            var skipCausality = args.Contains("--quick-checks");
            var barMethod = Arg("--bar-method") ?? "V1";
            double? barScale = Arg("--bar-scale") is { } scaleText ? double.Parse(scaleText, CultureInfo.InvariantCulture) : null;
            DateOnly? sessionDate = Arg("--session-date") is { } dateText ? DateOnly.ParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
            var volumeHistoryPath = Arg("--volume-history");
            var sizing = BarSizing.Parse(barMethod, volumeHistoryPath, barScale, sessionDate);
            var commandLine = "dotnet run --project tools/DayCsvExport -- " + string.Join(' ', args);
            if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            {
                throw new InvalidOperationException($"{outDir} already exists and is not empty; exports are never overwritten.");
            }

            var manifestPath = Path.Combine(datasetDir, DatasetFiles.Manifest);
            var instruments = JsonSerializer.Deserialize<InstrumentsFile>(File.ReadAllText(Path.Combine(datasetDir, DatasetFiles.Instruments)), Json.Compact)!;
            var rowsPath = Path.Combine(datasetDir, DatasetFiles.Rows);
            Console.WriteLine("building the session freeze from the stored rows ...");
            var tradeDay = DateOnly.ParseExact(instruments.TradeDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (sessionDate is not null && sessionDate != tradeDay)
            {
                throw new InvalidOperationException($"--session-date {sessionDate:yyyy-MM-dd} does not match the dataset trade date {tradeDay:yyyy-MM-dd}; nothing was exported.");
            }

            var (freeze, report) = FreezeBuilder.Build(instruments, RowsFile.Read(rowsPath), sizing.Sizer(tradeDay));
            var options = new TranslatorOptions { AcceptFromUtc = FreezeBuilder.IstTime(freeze.TradeDate, 9, 15), AcceptThroughUtc = FreezeBuilder.IstTime(freeze.TradeDate, 15, 35) };
            Console.WriteLine("running the existing adaptive observer over the recorded rows ...");
            var collected = Collector.Run(freeze, options, RowsFile.Read(rowsPath));
            var result = Exporter.Build(collected);
            result.BarSizing = sizing;
            Console.WriteLine($"{result.Contexts.Count} completed bars, {result.Columns.Count} columns, {result.ContractBars.Rows.Count} contract-bar rows, {result.Baskets.Rows.Count} basket constituent rows");

            Directory.CreateDirectory(outDir);
            var date = freeze.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_bars_wide.csv"), result.Wide.ToCsv(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_option_contract_bars_long.csv"), result.ContractBars.ToCsv(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_basket_constituents.csv"), result.Baskets.ToCsv(), new UTF8Encoding(false));

            var info = BuildInfo.Collect(datasetDir, manifestPath, commandLine, freeze, report, collected, sizing);
            var barsPath = Path.Combine(datasetDir, DatasetFiles.Bars);
            if (!sizing.IsV1)
            {
                // The dataset bars.jsonl was derived with the V1 base bar volume; for M0/M1 the SAME existing research pipeline (BarPassV2) re-derives the research values at the chosen bar size.
                barsPath = Path.Combine(outDir, $"research_bars_{sizing.Method}.jsonl");
                var pass = BarPassV2.Collect(freeze, options, RowsFile.Read(rowsPath));
                File.WriteAllLines(barsPath, pass.Bars.Select(b => JsonSerializer.Serialize(b, Json.Compact)));
            }

            Docs.Write(outDir, date, result, info);
            if (runChecks)
            {
                var checks = Checks.Run(result, freeze, options, RowsFile.Read(rowsPath), outDir, date, datasetDir, skipCausality, barsPath, sizing);
                File.WriteAllText(Path.Combine(outDir, "checks.md"), checks.Markdown, new UTF8Encoding(false));
                Console.WriteLine($"checks: {checks.Passed} passed, {checks.Failed} failed");
                if (checks.Failed > 0)
                {
                    Console.Error.WriteLine("CHECK FAILURES - see checks.md");
                    return 3;
                }
            }

            if (zipPath is not null)
            {
                if (File.Exists(zipPath))
                {
                    throw new InvalidOperationException($"{zipPath} already exists; never overwritten.");
                }

                ZipFile.CreateFromDirectory(outDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
                Console.WriteLine("zip written: " + zipPath);
            }

            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetType().Name + ": " + e.Message);
            return 2;
        }
    }
}
