using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;

namespace ResearchDatasetExport;

/// <summary>Stage 2: frozen raw input -> replay through the production engine -> per-date files -> root files. Never touches the database.</summary>
public static class ExportRun
{
    public sealed record DayOutput(
        string Date, int Bars, int ContractRows, int FixedStrikeRows, int PremiumRows, long RowsFed, long PartialQty, int ChecksPassed, int ChecksFailed, string Strong, int EligiblePrior, int? PriorStates, double? Threshold,
        bool HasSpot, long SpotTicks, long VixTicks, int ZeroDuration, double LongestBarGap, string FutureToken, string FutureExpiry, string WeeklyExpiry, int Universe, int Recorded,
        string RawSha, string RawManifestSha, long RawRows, Dictionary<string, string> Files, List<(string Name, bool Ok, string Detail)> Checks, object?[] Calibration, double[] Durations, bool AnchorBuilt, int OpeningMinutes);

    private static string Fp(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    public const string ExporterFormat = "dataset-v3-export-1";
    const string MarkerName = "day_complete.json";

    static readonly JsonSerializerOptions MarkerJson = new() { WriteIndented = true, IncludeFields = true };

    sealed record DayMarker(string Format, string AssemblyVersion, string RawSha256Gz, bool Quick, DayOutput Output);

    static string AssemblyVersion() => typeof(ExportRun).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unknown";

    /// <summary>Written LAST inside the day folder (before the folder is published): its presence means every file of the day was written.</summary>
    public static void WriteCompleteMarker(string dayDir, string rawDir, bool quick, DayOutput output)
    {
        var raw = JsonDocument.Parse(File.ReadAllText(Path.Combine(rawDir, "manifest.json"))).RootElement.GetProperty("sha256Gz").GetString()!;
        Infra.WriteText(Path.Combine(dayDir, MarkerName), JsonSerializer.Serialize(new DayMarker(ExporterFormat, AssemblyVersion(), raw, quick, output), MarkerJson));
    }

    /// <summary>Loads a completed day of an earlier run, or refuses (never overwrites, never silently accepts) when it has no marker or was made from other input, another exporter version or another mode.</summary>
    public static DayOutput ReadCompleteDay(string dayDir, string rawDir, bool quick)
    {
        var path = Path.Combine(dayDir, MarkerName);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"{dayDir} already exists and has no completion marker (an unknown or older export); exports are never overwritten: move it away to export this day.");
        }

        DayMarker? m;
        try { m = JsonSerializer.Deserialize<DayMarker>(File.ReadAllText(path), MarkerJson); }
        catch (JsonException) { m = null; }
        var raw = JsonDocument.Parse(File.ReadAllText(Path.Combine(rawDir, "manifest.json"))).RootElement.GetProperty("sha256Gz").GetString();
        if (m is null || m.Output is null || m.Format != ExporterFormat || m.AssemblyVersion != AssemblyVersion() || m.RawSha256Gz != raw || m.Quick != quick)
        {
            throw new InvalidOperationException($"{dayDir} was completed from different input, by another exporter version or in another mode (quick/full); it is not reused and not overwritten: move it away to export this day again.");
        }

        return m.Output with { Calibration = m.Output.Calibration.Select(Plain).ToArray() };
    }

    static object? Plain(object? v) => v is JsonElement e
        ? e.ValueKind switch { JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(), JsonValueKind.String => e.GetString(), JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
        : v;

    public static List<(DateOnly Day, string Dir)> RawDates(string rawRoot) =>
        Directory.EnumerateDirectories(rawRoot).Select(d => (Day: DateOnly.ParseExact(Path.GetFileName(d), "yyyy-MM-dd", CultureInfo.InvariantCulture), Dir: d))
            .Where(x => File.Exists(Path.Combine(x.Dir, "manifest.json"))).OrderBy(x => x.Day).ToList();

    public static IEnumerable<RawTick> ReadFiltered(string gz, Func<string, bool> lineFilter)
    {
        using var fs = File.OpenRead(gz);
        using var z = new GZipStream(fs, CompressionMode.Decompress);
        using var sr = new StreamReader(z, Encoding.UTF8);
        while (sr.ReadLine() is { } line)
        {
            if (line.Length > 0 && lineFilter(line))
            {
                yield return RawTickFile.Parse(line);
            }
        }
    }

    public static async Task<int> RunAsync(string root, string rawRoot, HashSet<DateOnly>? only, bool quick, string? zipPath, string commandLine)
    {
        var daysDir = Path.Combine(root, "days");
        if (zipPath is not null && File.Exists(zipPath))
        {
            throw new InvalidOperationException($"{zipPath} already exists; never overwritten.");
        }

        foreach (var rootFile in new[] { "manifest.json", "strong_threshold_history.csv", "volume_calibration.csv", "README.md" })
        {
            if (File.Exists(Path.Combine(root, rootFile)))
            {
                throw new InvalidOperationException($"{Path.Combine(root, rootFile)} already exists; exports are never overwritten.");
            }
        }

        var authorized = ResearchSessionRegistry.Load();
        var raws = RawDates(rawRoot);
        var unauthorizedRaw = raws.Where(x => !authorized.Contains(x.Day)).Select(x => x.Day).ToList();
        if (unauthorizedRaw.Count > 0)
        {
            // never open a frozen date that is not authorized, not even for the history pass: the raw root itself is refused
            throw new InvalidOperationException($"Research session eligibility: refused, the raw root holds {unauthorizedRaw.Count} frozen date(s) that are not authorized (first: {unauthorizedRaw.Min():yyyy-MM-dd}); nothing was opened. Use a raw root that holds authorized sessions only.");
        }

        if (raws.Count == 0)
        {
            throw new InvalidOperationException($"No frozen raw input under {rawRoot}. Run the 'freeze' command first.");
        }

        ResearchSessionRegistry.Allowed(Array.Empty<DateOnly>(), authorized, only);
        var exportDays = raws.Where(x => authorized.Contains(x.Day) && (only is null || only.Contains(x.Day))).ToList();
        var reusable = new Dictionary<DateOnly, DayOutput>();
        foreach (var (day, rawDir) in exportDays)
        {
            var target = Path.Combine(daysDir, Infra.Date(day));
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                // a completed day from an earlier (interrupted or failed) run: kept and reused only if it was produced from the same frozen input by the same exporter; otherwise refused, never overwritten, never silently accepted
                reusable[day] = ReadCompleteDay(target, rawDir, quick);
            }
        }

        // ---- history pass (futures-only, exactly how production seeds prior fixed-clock days)
        Console.WriteLine($"history pass over {raws.Count} frozen dates ...");
        var analysed = new List<StrongHistory.PriorDay>();
        var manifests = new Dictionary<DateOnly, JsonElement>();
        foreach (var (day, dir) in raws)
        {
            var m = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json"))).RootElement.Clone();
            manifests[day] = m;
            var fut = m.GetProperty("futureToken").GetString()!;
            var marker = $"\"tok\":\"{fut}\"";
            var prior = StrongHistory.Analyse(
                day, fut, m.GetProperty("futureSymbol").GetString()!, DateOnly.ParseExact(m.GetProperty("futureExpiry").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture), m.GetProperty("futureLotSize").GetInt32(),
                ReadFiltered(Path.Combine(dir, "ticks.jsonl.gz"), line => line.Contains(marker, StringComparison.Ordinal)));
            analysed.Add(prior);
            Console.WriteLine($"  {Infra.Date(day)}: {StrongHistory.DayReason(prior)} (coverage {prior.CoverageMinutes}/15, {prior.CompleteBars} bars, {prior.RawRatios.Count} rolling states)");
        }

        var policies = raws.Select(x => StrongHistory.For(x.Day, analysed)).ToList();
        Directory.CreateDirectory(root);
        var outputs = new List<DayOutput>();
        var failures = new List<string>();
        foreach (var (day, dir) in exportDays)
        {
            var date = Infra.Date(day);
            Console.WriteLine($"=== {date}");
            if (reusable.TryGetValue(day, out var kept))
            {
                Console.WriteLine("  completed and compatible from an earlier run: kept");
                outputs.Add(kept);
                continue;
            }

            try
            {
                // Written to <date>.partial and renamed only when the day finished: an interrupted run leaves a .partial folder (never a result, removed on the next run), not a blocking half-day.
                var finalDir = Path.Combine(daysDir, date);
                var tempDir = finalDir + ".partial";
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }

                var done = ExportDay(day, dir, tempDir, analysed, policies.First(p => p.Day == day), quick, commandLine);
                WriteCompleteMarker(tempDir, dir, quick, done);
                Directory.Move(tempDir, finalDir);
                outputs.Add(done);
            }
            catch (Exception e)
            {
                failures.Add($"{date}: {e.GetType().Name}: {e.Message}");
                Console.Error.WriteLine($"FAILED {date}: {e}");
            }
        }

        if (failures.Count > 0)
        {
            // root files are written only by a run that finished every day, so a retry is never blocked by them; finished days stay and are reused
            Console.Error.WriteLine($"{failures.Count} day(s) failed; no root files were written. Completed days are kept: re-run the same command to resume.");
            return 3;
        }

        WriteRoot(root, rawRoot, outputs, failures, analysed, policies.Where(p => exportDays.Any(x => x.Day == p.Day)).ToList(), commandLine, quick, zipPath);
        var failedChecks = outputs.Sum(o => o.ChecksFailed);
        Console.WriteLine($"dates exported {outputs.Count}/{exportDays.Count}, failures {failures.Count}, checks failed {failedChecks}");
        await Task.CompletedTask;
        return failures.Count > 0 || failedChecks > 0 ? 3 : 0;
    }

    private static DayOutput ExportDay(DateOnly day, string rawDir, string outDir, IReadOnlyList<StrongHistory.PriorDay> analysed, StrongHistory.Policy policy, bool quick, string commandLine)
    {
        var date = Infra.Date(day);
        var manifestPath = Path.Combine(rawDir, "manifest.json");
        var gz = Path.Combine(rawDir, "ticks.jsonl.gz");
        var m = JsonDocument.Parse(File.ReadAllText(manifestPath)).RootElement;
        if (Infra.Sha256File(gz) != m.GetProperty("sha256Gz").GetString())
        {
            throw new InvalidOperationException($"{gz} does not match its manifest.");
        }

        Console.WriteLine("  reading frozen rows ...");
        var rows = RawTickFile.Read(gz).ToList();
        if (rows.Count != m.GetProperty("rows").GetInt64() || rows.Zip(rows.Skip(1)).Any(p => p.First.Id >= p.Second.Id))
        {
            throw new InvalidOperationException("frozen rows are not in strictly increasing Id order or their count differs from the manifest.");
        }

        var hasSpot = m.GetProperty("rowsPerToken").TryGetProperty(Infra.SpotToken, out var sc) && sc.GetInt64() > 0;
        var freeze = SessionFreeze.FromManifest(manifestPath, policy.Threshold, policy.PriorStateCount, policy.Reason, hasSpot, policy.EligiblePriorDates);
        Console.WriteLine($"  replaying {rows.Count} rows through AdaptiveObserverEngine (strong threshold {(policy.Threshold is { } th ? Fp(th) : "uncalibrated")}) ...");
        var col = Replay.Run(freeze, rows);
        var result = Exporter.Build(col);
        Console.WriteLine($"  {result.Contexts.Count} completed bars, {result.Columns.Count} wide columns, {result.ContractBars.Rows.Count} long rows");

        Directory.CreateDirectory(outDir);
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_bars_wide.csv"), result.Wide.ToCsv());
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_option_contract_bars_long.csv"), result.ContractBars.ToCsv());
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_futures_depth5_bars.csv"), result.FuturesDepth5.ToCsv());
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_options_depth5_bars_long.csv"), result.OptionsDepth5.ToCsv());
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_rolling_windows_v3.csv"), result.Rolling.ToCsv());
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_session_metadata_v3.json"), SessionMetadataV3.Json(result, col, date));
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_basket_constituents.csv"), result.Baskets.ToCsv());
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_fixed_strike_direction.csv"), result.FixedStrikeTable.ToCsv());
        Infra.WriteText(Path.Combine(outDir, $"nifty_{date}_premium_band_coverage.csv"), result.PremiumBandTable.ToCsv());
        var (boundary, calibration) = DayFiles.Write(result, outDir, date);
        var info = BuildInfo.Collect(rawDir, commandLine, col.Freeze, col, policy);
        Docs.Write(outDir, date, result, info);
        DayFiles.WriteCoverage(result, outDir, date, boundary);

        var run = new DayRun { Day = day, RawDayDir = rawDir, Rows = rows, Policy = policy, Analysed = analysed, FeatureNote = "" };
        var checks = Checks.Run(result, run, outDir, date, skipCausality: quick);
        Infra.WriteText(Path.Combine(outDir, "checks.md"), checks.Markdown);
        var json = new Dictionary<string, object?>
        {
            ["date"] = date,
            ["schema"] = Infra.SchemaVersion,
            ["passed"] = checks.Passed,
            ["failed"] = checks.Failed,
            ["quickChecksOnly"] = quick,
            ["notes"] = checks.Notes ?? [],
            ["checks"] = (checks.Items ?? []).Select(x => new Dictionary<string, object?> { ["name"] = x.Name, ["passed"] = x.Ok, ["detail"] = x.Detail }).ToList(),
        };
        Infra.WriteText(Path.Combine(outDir, "checks.json"), JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"  checks: {checks.Passed} passed, {checks.Failed} failed");
        foreach (var bad in (checks.Items ?? []).Where(x => !x.Ok))
        {
            Console.Error.WriteLine($"  FAILED CHECK: {bad.Name} -- {bad.Detail}");
        }

        var files = Directory.EnumerateFiles(outDir).OrderBy(x => x, StringComparer.Ordinal).ToDictionary(f => Path.GetFileName(f)!, Infra.Sha256File);
        var durations = result.Contexts.Select(c => c.Bar.DurationSeconds).ToArray();
        var opening = col.Futures.Ticks.Where(x => x.At >= freeze.OpenUtc && x.At < freeze.SignalStartUtc).Select(x => (int)(x.At - freeze.OpenUtc).TotalMinutes).Distinct().Count();
        return new DayOutput(
            date, result.Contexts.Count, result.ContractBars.Rows.Count, result.FixedStrikeTable.Rows.Count, result.PremiumBandTable.Rows.Count, col.RowsFed, col.Partial.AccumulatedVolume, checks.Passed, checks.Failed,
            policy.Threshold is null ? "uncalibrated" : "calibrated", policy.EligiblePriorDates, policy.Threshold is null ? null : policy.PriorStateCount, policy.Threshold, hasSpot, col.SpotTicks, col.Vix.Count,
            durations.Count(d => d <= 0d), result.Contexts.Select(c => c.Rec.GapSeconds ?? 0d).DefaultIfEmpty(0d).Max(), freeze.FutureToken, Infra.Date(freeze.Definition.FutureExpiry), Infra.Date(freeze.WeeklyOptionExpiry),
            freeze.Options.Count, OptionLong.Recorded(col).Count, m.GetProperty("sha256Gz").GetString()!, Infra.Sha256File(manifestPath), m.GetProperty("rows").GetInt64(), files, (checks.Items ?? []).ToList(), calibration, durations, col.Freeze.ResidualAnchor is not null, opening);
    }

    private static void WriteRoot(string root, string rawRoot, List<DayOutput> outputs, List<string> failures, IReadOnlyList<StrongHistory.PriorDay> analysed, List<StrongHistory.Policy> policies, string commandLine, bool quick, string? zipPath)
    {
        Infra.WriteText(Path.Combine(root, "strong_threshold_history.csv"), StrongHistory.HistoryCsv(analysed, policies));
        var calHeader = new CsvTable { Header = DayFiles.CalibrationHeader };
        foreach (var o in outputs)
        {
            calHeader.Rows.Add(o.Calibration.Select(Fmt.Cell).ToArray());
        }

        Infra.WriteText(Path.Combine(root, "volume_calibration.csv"), calHeader.ToCsv());

        string Git(params string[] a) => Infra.Git(a);

        var status = Git("status", "--porcelain");
        var manifest = new Dictionary<string, object?>
        {
            ["schemaVersion"] = Infra.SchemaVersion,
            ["exportedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["model"] = AdaptiveFixedClockV1.ModelVersion,
            ["barVolume"] = AdaptiveFixedClockV1.BarVolume,
            ["datesExported"] = outputs.Select(o => o.Date).ToArray(),
            ["failures"] = failures,
            ["quickChecksOnly"] = quick,
            ["code"] = new Dictionary<string, object?> { ["gitBranch"] = Git("rev-parse", "--abbrev-ref", "HEAD"), ["gitCommit"] = Git("rev-parse", "HEAD"), ["gitTreeClean"] = status != "unknown" && status.Length == 0, ["gitUncommittedFiles"] = status.Length == 0 || status == "unknown" ? Array.Empty<string>() : status.Split('\n').Select(l => l.Trim()).ToArray() },
            ["command"] = commandLine,
            ["rawInput"] = new Dictionary<string, object?> { ["note"] = "frozen immutable tick files, kept OUTSIDE the zip", ["directory"] = Path.GetFullPath(rawRoot) },
            ["totals"] = new Dictionary<string, object?> { ["days"] = outputs.Count, ["completedBars"] = outputs.Sum(o => o.Bars), ["optionContractBarRows"] = outputs.Sum(o => o.ContractRows), ["checksPassed"] = outputs.Sum(o => o.ChecksPassed), ["checksFailed"] = outputs.Sum(o => o.ChecksFailed) },
            ["days"] = outputs.Select(o => new Dictionary<string, object?>
            {
                ["date"] = o.Date,
                ["futureToken"] = o.FutureToken,
                ["futureExpiry"] = o.FutureExpiry,
                ["weeklyOptionExpiry"] = o.WeeklyExpiry,
                ["universeContracts"] = o.Universe,
                ["recordedContracts"] = o.Recorded,
                ["rawRows"] = o.RawRows,
                ["rawTicksGzSha256"] = o.RawSha,
                ["rawManifestSha256"] = o.RawManifestSha,
                ["rowsFedToEngine"] = o.RowsFed,
                ["completedBars"] = o.Bars,
                ["optionContractBarRows"] = o.ContractRows,
                ["partialQuantity"] = o.PartialQty,
                ["zeroDurationBars"] = o.ZeroDuration,
                ["strongStatus"] = o.Strong,
                ["strongThreshold"] = o.Threshold,
                ["strongThresholdPriorStateCount"] = o.PriorStates,
                ["eligiblePriorDates"] = o.EligiblePrior,
                ["openingCoverageMinutes"] = o.OpeningMinutes,
                ["hasSpot"] = o.HasSpot,
                ["spotTicksFed"] = o.SpotTicks,
                ["vixTicks"] = o.VixTicks,
                ["residualAnchorBuilt"] = o.AnchorBuilt,
                ["checksPassed"] = o.ChecksPassed,
                ["checksFailed"] = o.ChecksFailed,
                ["files"] = o.Files,
            }).ToList(),
        };
        Infra.WriteText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        Infra.WriteText(Path.Combine(root, "README.md"), RootReadme(outputs, failures, commandLine, rawRoot));

        if (zipPath is not null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(zipPath));
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            void Add(string path, string entry) => zip.CreateEntryFromFile(path, entry, CompressionLevel.Optimal);
            foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "days"), "*", SearchOption.AllDirectories).Where(x => !x.Contains(".partial" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).OrderBy(x => x, StringComparer.Ordinal))
            {
                Add(f, Path.GetRelativePath(root, f).Replace('\\', '/'));
            }

            foreach (var name in new[] { "manifest.json", "strong_threshold_history.csv", "volume_calibration.csv", "README.md", "discovery.md" })
            {
                if (File.Exists(Path.Combine(root, name)))
                {
                    Add(Path.Combine(root, name), name);
                }
            }

            Console.WriteLine("zip written: " + zipPath);
        }
    }

    private static string RootReadme(List<DayOutput> outputs, List<string> failures, string commandLine, string rawRoot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# NIFTY research dataset v2 - fixed 13,650-contract clock, dashboard-exact").AppendLine();
        sb.AppendLine("This package is a **dataset, not a trading result**. It was produced offline from ticks recorded in the local PostgreSQL database by replaying them through the EXISTING production `AdaptiveObserverEngine` exactly as `AdaptiveStateRecoveryService` does, and by calling the EXISTING Dashboard classes (`FuturesRatios`, `FixedStrikeSelection`, `FixedStrikeProjection`, `OptionDirectionRatios`, `FuturesAverages`, `OptionAverages`, `ResidualAverages`) for every ratio. No score, threshold optimisation or simulation is in it.").AppendLine();
        sb.AppendLine("## The clock").AppendLine();
        sb.AppendLine($"* Model `{AdaptiveFixedClockV1.ModelVersion}`: every completed bar holds exactly {AdaptiveFixedClockV1.BarVolume:N0} futures contract units (quantity units; lot 65 = 210 lots), the clock starts at the 09:15 IST open (09:15-09:30 volume forms bars, nothing is discarded), rolling window 10 bars. The unfinished remainder is in `nifty_<date>_partial_bar.csv` and in no completed-bar file.");
        sb.AppendLine("* The 09:30 residual anchor is frozen by the engine itself, causally, at the first input after 09:30:00; bars ending before it carry no residual rows (empty, never invented).");
        sb.AppendLine("* Availability instant = max(ReceivedAt, ExchangeTimestamp); a bar is known only at its end; nothing in a row uses later information (verified by truncated-input replays).").AppendLine();
        sb.AppendLine("## Strong / Weak policy (production rule, unchanged)").AppendLine();
        sb.AppendLine($"For each date the Strong threshold is the frozen quantile {AdaptiveWeak2Classifier.StrongQuantile:0.0000} of |StrictDeltaRatioTotal| over the rolling states of PRIOR dates of this dataset that pass the production eligibility rules (complete 09:15-09:30 futures coverage, at least 10 complete bars; at most the 30 most recent prior days). With fewer than {AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold} eligible prior dates the date is `uncalibrated`: no Strong/Weak labels, threshold empty. `froll_abs_strict_delta_ratio_total` is exported so labels can be recomputed. See `strong_threshold_history.csv`.").AppendLine();
        sb.AppendLine("## Conventions").AppendLine();
        sb.AppendLine("* **An empty cell means unavailable - never zero.** A numeric 0 is a real observation. Contracts are never spliced, strikes never substituted, quotes never interpolated or repaired.");
        sb.AppendLine("* Ratio columns named `*_pct` are in percentage points (numerator / denominator x 100) exactly as the Dashboard computes them; raw, numerator and denominator are exported next to them so an average can be rebuilt as SUM(num)/SUM(den).");
        sb.AppendLine("* Columns marked `derived-new` in `metric_dictionary.csv` are not Dashboard values: day-to-date context, basket identities, five-level depth, India VIX, premium-band eligibility and `froll_abs_strict_delta_ratio_total`.").AppendLine();
        sb.AppendLine("## Files per date (`days/<date>/`)").AppendLine();
        sb.AppendLine("`nifty_<date>_bars_wide.csv`, `nifty_<date>_option_contract_bars_long.csv` (every recorded weekly contract), `nifty_<date>_fixed_strike_direction.csv` (CORE DIRECTION + OPTION CONTEXT for the Auto-Follow strike and the 09:30 frozen strike), `nifty_<date>_premium_band_coverage.csv`, `nifty_<date>_basket_constituents.csv`, `nifty_<date>_session_state.csv`, `nifty_<date>_boundary_quotes.csv`, `nifty_<date>_partial_bar.csv`, `metric_dictionary.csv/.md`, `coverage.csv`, `dashboard_coverage.csv/.md`, `checks.json/.md`, `export_info.json`, `README.md`. Root: `manifest.json`, `strong_threshold_history.csv`, `volume_calibration.csv`, `discovery.md`, this file. The frozen raw tick files (`raw/<date>/ticks.jsonl.gz` + manifest with row counts, SHA-256, query text) stay OUTSIDE the zip; their hashes are in `manifest.json`.").AppendLine();
        sb.AppendLine("## Dates").AppendLine();
        sb.AppendLine("| date | bars | long rows | partial qty | strong | eligible prior | spot ticks | VIX ticks | anchor | opening min | checks |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var o in outputs)
        {
            sb.AppendLine($"| {o.Date} | {o.Bars} | {o.ContractRows} | {o.PartialQty} | {o.Strong} | {o.EligiblePrior} | {o.SpotTicks} | {o.VixTicks} | {(o.AnchorBuilt ? "built" : "NOT built")} | {o.OpeningMinutes}/15 | {o.ChecksPassed}/{o.ChecksPassed + o.ChecksFailed} |");
        }

        sb.AppendLine();
        if (failures.Count > 0)
        {
            sb.AppendLine("## FAILURES").AppendLine();
            foreach (var f in failures)
            {
                sb.AppendLine("* " + f);
            }

            sb.AppendLine();
        }

        sb.AppendLine("## Rebuild").AppendLine();
        sb.AppendLine("```");
        sb.AppendLine(commandLine);
        sb.AppendLine("```");
        sb.AppendLine($"The frozen input lives in `{rawRoot}` (immutable, checksummed). The database is read only by the `discover` and `freeze` commands, inside a READ ONLY transaction, using the connection string from the `{Infra.ConnectionEnv}` environment variable (never stored or printed).");
        return sb.ToString();
    }
}
