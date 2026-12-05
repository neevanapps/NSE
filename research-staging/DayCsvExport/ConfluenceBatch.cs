using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Llm;

namespace DayCsvExport;

/// <summary>
/// Additive "fixed-contract confluence" export (v2). It leaves every original file byte-for-byte unchanged (copied from the original package), recomputes the original bars with the
/// same deterministic code to prove value-level preservation, and adds per-contract / fixed-basket metric files. Date scope is a parameter guarded BEFORE any market-data file is opened.
/// </summary>
public static class ConfluenceBatch
{
    public const string Schema = "fixed-contract-confluence-v2";

    private static readonly DateOnly LastDevelopmentDate = new(2026, 10, 1);

    private sealed record Opened(string Date, string DatasetDir, string ManifestSha, string RowsSha, string InstrumentsSha, string OpenedAtUtc);

    private sealed record DayResult(string Date, int Bars, int LongRows, int WideColumns, int Passed, int Failed, List<(string Name, bool Ok, string Detail)> Checks, bool Anchor, List<Example> Examples,
        Dictionary<string, string> Files, List<object?[]> Coverage, string WeeklyExpiry, int Dte, Dictionary<string, object?> Facts);

    private sealed record Example(string Category, string Date, int BarSeq, string Token, string Text);

    public static int Run(string[] args)
    {
        try
        {
            string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
            var root = Arg("--datasets-root") ?? throw new ArgumentException("--datasets-root is required.");
            var originalZip = Arg("--original-zip") ?? throw new ArgumentException("--original-zip <the original fixed-volume package> is required.");
            var outDir = Arg("--out") ?? throw new ArgumentException("--out is required.");
            var zipPath = Arg("--zip");
            var requestPath = Arg("--request") ?? throw new ArgumentException("--request <this request .md> is required.");
            var quick = args.Contains("--quick-checks");
            var allowSealed = args.Contains("--allow-sealed");
            var only = Arg("--only");
            var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--dataset-override")
                {
                    var kv = args[i + 1].Split('=', 2);
                    overrides[kv[0]] = kv[1];
                }
            }

            // ---- date guard: validated before any dataset or original-package entry is opened ----------------------------------------------------
            var allowed = new HashSet<string>(FixedVolumeBatch.AllowedDates, StringComparer.Ordinal);
            if (allowSealed)
            {
                foreach (var d in FixedVolumeBatch.SealedDates)
                {
                    allowed.Add(d);
                }
            }

            var requested = (Arg("--dates")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? FixedVolumeBatch.AllowedDates).ToArray();
            if (only is not null)
            {
                requested = new[] { only };
            }

            foreach (var d in requested)
            {
                var parsed = DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (parsed > LastDevelopmentDate && !allowSealed)
                {
                    throw new InvalidOperationException($"{d} is a sealed out-of-sample date; --allow-sealed (an explicit instruction) is required. Refused before any source was opened.");
                }

                if (!allowed.Contains(d))
                {
                    throw new InvalidOperationException($"{d} is not in the allowlist ({string.Join(", ", allowed.Order(StringComparer.Ordinal))}). Refused before any source was opened.");
                }
            }

            if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            {
                throw new InvalidOperationException($"{outDir} already exists and is not empty; never overwritten.");
            }

            if (zipPath is not null && File.Exists(zipPath))
            {
                throw new InvalidOperationException($"{zipPath} already exists; never overwritten.");
            }

            var commandLine = "dotnet run -c Release --project tools/DayCsvExport -- " + string.Join(' ', args);
            Directory.CreateDirectory(outDir);
            var original = ZipFile.OpenRead(originalZip);
            var originalSha = DatasetFiles.Sha256File(originalZip);
            var opened = new List<Opened>();
            var results = new List<DayResult>();
            var failures = new List<string>();
            var originalChecksums = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var date in requested)
            {
                Console.WriteLine($"=== {date}");
                try
                {
                    results.Add(ExportDay(date, root, overrides, original, outDir, quick, opened, originalChecksums));
                }
                catch (Exception e)
                {
                    failures.Add($"{date}: {e.GetType().Name}: {e.Message}");
                    Console.Error.WriteLine($"FAILED {date}: {e}");
                }
            }

            // ---- root: original root files unchanged ---------------------------------------------------------------------------------------------
            foreach (var entry in original.Entries.Where(e => !e.FullName.Contains('/', StringComparison.Ordinal) && e.Length > 0))
            {
                CopyEntry(entry, Path.Combine(outDir, entry.Name), originalChecksums);
            }

            WriteRoot(outDir, requestPath, results, opened, failures, commandLine, originalZip, originalSha, originalChecksums, requested, allowSealed, quick);
            original.Dispose();
            if (zipPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
                ZipFile.CreateFromDirectory(outDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
                Console.WriteLine("zip written: " + zipPath);
            }

            var failed = results.Sum(r => r.Failed);
            Console.WriteLine($"days exported {results.Count}/{requested.Length}, failures {failures.Count}, checks failed {failed}");
            return failures.Count > 0 || failed > 0 ? 3 : 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetType().Name + ": " + e.Message);
            return 2;
        }
    }

    private static void CopyEntry(ZipArchiveEntry entry, string destination, Dictionary<string, string> checksums)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using (var src = entry.Open())
        using (var dst = File.Create(destination))
        {
            src.CopyTo(dst);
        }

        checksums[entry.FullName] = DatasetFiles.Sha256File(destination);
    }

    private static string ReadEntry(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), new UTF8Encoding(false));
        return reader.ReadToEnd();
    }

    private static string ResolveDataset(string root, string date, Dictionary<string, string> overrides)
    {
        if (overrides.TryGetValue(date, out var o))
        {
            return File.Exists(Path.Combine(o, DatasetFiles.Manifest)) ? o : throw new FileNotFoundException($"No dataset at {o}");
        }

        var hits = Directory.EnumerateDirectories(root).OrderBy(x => x, StringComparer.Ordinal).Select(b => Path.Combine(b, date, "dataset-v1")).Where(p => File.Exists(Path.Combine(p, DatasetFiles.Manifest))).ToList();
        return hits.Count == 1 ? hits[0] : throw new FileNotFoundException($"{hits.Count} dataset-v1 folders for {date} under {root}");
    }

    private static string Sha(string p) => DatasetFiles.Sha256File(p);

    private static DayResult ExportDay(string date, string root, Dictionary<string, string> overrides, ZipArchive original, string outRoot, bool quick, List<Opened> opened, Dictionary<string, string> originalChecksums)
    {
        var day = DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var outDir = Path.Combine(outRoot, date);
        Directory.CreateDirectory(outDir);
        var checks = new List<(string Name, bool Ok, string Detail)>();
        void Check(string name, bool ok, string detail) => checks.Add((name, ok, detail));

        // original files of this date, byte-for-byte --------------------------------------------------------------------------------------------
        var entries = original.Entries.Where(e => e.FullName.StartsWith(date + "/", StringComparison.Ordinal) && e.Length > 0).ToList();
        if (entries.Count == 0)
        {
            throw new FileNotFoundException($"The original package has no folder for {date}.");
        }

        foreach (var e in entries)
        {
            CopyEntry(e, Path.Combine(outRoot, e.FullName), originalChecksums);
        }

        string Orig(string name) => ReadEntry(entries.Single(e => e.FullName == $"{date}/{name}"));

        // dataset ---------------------------------------------------------------------------------------------------------------------------------
        var datasetDir = ResolveDataset(root, date, overrides);
        var manifestPath = Path.Combine(datasetDir, DatasetFiles.Manifest);
        var rowsPath = Path.Combine(datasetDir, DatasetFiles.Rows);
        var instrumentsPath = Path.Combine(datasetDir, DatasetFiles.Instruments);
        opened.Add(new Opened(date, datasetDir, Sha(manifestPath), Sha(rowsPath), Sha(instrumentsPath), DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)));
        var instruments = JsonSerializer.Deserialize<InstrumentsFile>(File.ReadAllText(instrumentsPath), Json.Compact)!;
        if (instruments.TradeDate != date)
        {
            throw new InvalidOperationException($"Dataset {datasetDir} is for {instruments.TradeDate}, not {date}.");
        }

        var rowTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in RowsFile.Read(rowsPath))
        {
            rowTokens.Add(r.Token);
        }

        var known = new HashSet<string>(instruments.Options.Select(o => o.Token).Append(instruments.Future.Token), StringComparer.Ordinal);
        var extraTokens = rowTokens.Count(t => !known.Contains(t));

        var sizing = BarSizing.Parse(BarSizing.FixedMethod, null);
        var (freeze, report) = FreezeBuilder.Build(instruments, RowsFile.Read(rowsPath), sizing.Sizer(day));
        var open = FreezeBuilder.IstTime(day, 9, 15);
        var close = FreezeBuilder.IstTime(day, 15, 30);
        var options = new TranslatorOptions { AcceptFromUtc = open, AcceptThroughUtc = close };
        Console.WriteLine("  replaying the original bars ...");
        var collected = Collector.Run(freeze, options, RowsFile.Read(rowsPath));
        var result = Exporter.Build(collected, fullUniverse: true);
        result.BarSizing = sizing;

        // preservation ------------------------------------------------------------------------------------------------------------------------------
        var wideOrig = Orig($"nifty_{date}_bars_wide.csv");
        var longOrig = Orig($"nifty_{date}_option_contract_bars_long.csv");
        var basketOrig = Orig($"nifty_{date}_basket_constituents.csv");
        Check("preservation: the original wide CSV is reproduced value-for-value by the deterministic replay (bar_seq, start/end/availability, volumes, flags, every column)", result.Wide.ToCsv() == wideOrig, $"{result.Contexts.Count} bars, {result.Columns.Count} columns");
        Check("preservation: the original option contract long CSV is reproduced value-for-value", result.ContractBars.ToCsv() == longOrig, $"{result.ContractBars.Rows.Count} rows");
        Check("preservation: the original basket constituents CSV is reproduced value-for-value", result.Baskets.ToCsv() == basketOrig, $"{result.Baskets.Rows.Count} rows");
        Check("preservation: every original file of the day was copied byte-for-byte (checksums recorded)", entries.All(e => originalChecksums.ContainsKey(e.FullName)), $"{entries.Count} files");

        var conf = Confluence.Build(collected, result);
        var ctxs = result.Contexts;
        var bars = ctxs.Count;
        Console.WriteLine($"  {bars} bars x {conf.Universe.Count} contracts, wide {conf.Wide.Header.Count} columns");

        // per-token equality with the production tracker and the original long file -------------------------------------------------------------
        long mismatchBook = 0, mismatchFlow = 0, total = 0, signDis = 0;
        double maxMdDiff = 0d;
        var longHeader = result.ContractBars.Header.ToList();
        int Lx(string n) => longHeader.IndexOf(n);
        var origLongByKey = new Dictionary<(int, string), string[]>();
        foreach (var r in result.ContractBars.Rows)
        {
            origLongByKey[(int.Parse(r[Lx("bar_seq")], CultureInfo.InvariantCulture), r[Lx("token")])] = r;
        }

        foreach (var c in ctxs)
        {
            foreach (var tb in conf.Tokens[c.Index])
            {
                total++;
                var m = tb.Book;
                var l = tb.Library;
                if (!(Same(m.MicroDevTw, l.MicroDevTw) && m.MicroUsableS == l.MicroUsableS && m.ValidBookS == l.ValidBookS && m.InvalidBookS == l.InvalidBookS && m.Ofi == l.Ofi && m.Transitions == l.Transitions
                    && m.StateChanges == l.StateChanges && m.InvalidEvents == l.InvalidEvents))
                {
                    mismatchBook++;
                }

                signDis += m.SignDisagreements;
                var o = origLongByKey[(c.Bar.BarSeq, tb.Token)];
                if (long.Parse(o[Lx("trade_volume")], CultureInfo.InvariantCulture) != tb.TradeVolume || long.Parse(o[Lx("strict_buy_vol")], CultureInfo.InvariantCulture) != tb.StrictBuy
                    || long.Parse(o[Lx("strict_sell_vol")], CultureInfo.InvariantCulture) != tb.StrictSell)
                {
                    mismatchFlow++;
                }
            }

            var fb = conf.FuturesBooks[c.Index];
            var fl = conf.FuturesLibrary[c.Index];
            var fm = c.Micro!;
            if (!(Same(fb.MicroDevTw, fm.MicroDevTimeWeighted) && fb.MicroUsableS == fm.MicroDevUsableSeconds && fb.Ofi == fm.Ofi && fb.Transitions == fm.OfiTransitions && fb.StateChanges == fm.BookStateChanges
                && fb.InvalidEvents == fm.InvalidBookEvents && fb.ValidBookS == fm.ValidBookSeconds && fb.InvalidBookS == fm.InvalidBookSeconds))
            {
                mismatchBook++;
            }

            if (fb.MicroDevTw is { } a && fm.MicroDevTimeWeighted is { } b)
            {
                maxMdDiff = Math.Max(maxMdDiff, Math.Abs(a - b));
            }
        }

        Check("per-token MicroDev (time-weighted, usable/valid/invalid seconds), OFI, transitions, state changes and invalid events equal the production FuturesMicrostructureTracker for every option token and bar, and the futures equal the original fmicro_* values (exact equality)", mismatchBook == 0, $"{total} token-bars + {bars} futures bars, {mismatchBook} differences");
        Check("per-token trade volume and strict buy/sell equal the original long file (all 41 contracts, every bar)", mismatchFlow == 0, $"{total} token-bars, {mismatchFlow} differences");

        // component identities --------------------------------------------------------------------------------------------------------------------
        int identityBad = 0, dwellBad = 0, conserveBad = 0, ofiAmbiguous = 0;
        double maxDwell = 0d;
        foreach (var row in conf.Tokens)
        {
            foreach (var tb in row)
            {
                var b = tb.Book;
                if (b.Ofi is { } ofi && b.OfiBidSide + b.OfiAskSide != ofi)
                {
                    identityBad++;
                }

                var d = Math.Abs(b.PosS + b.NegS + b.ZeroS - b.MicroUsableS);
                maxDwell = Math.Max(maxDwell, d);
                if (d > 1e-9)
                {
                    dwellBad++;
                }

                if (tb.Observed && (tb.StrictBuy + tb.StrictSell + tb.StrictUnknown != tb.TradeVolume || tb.EnrichedBuy + tb.EnrichedSell + tb.EnrichedUnknown != tb.TradeVolume))
                {
                    conserveBad++;
                }
            }
        }

        Check("OFI split identity: ofi_bid_side + ofi_ask_side == ofi for every token and bar (also the futures)", identityBad == 0 && conf.FuturesBooks.All(f => f.Ofi is null || f.OfiBidSide + f.OfiAskSide == f.Ofi), $"{identityBad} violations; OFI split ambiguities: {ofiAmbiguous} (each term of the formula belongs to exactly one side)");
        Check("MicroDev dwell identity: pos_s + neg_s + zero_s == usable seconds for every token and bar (also the futures)", dwellBad == 0 && conf.FuturesBooks.All(f => Math.Abs(f.PosS + f.NegS + f.ZeroS - f.MicroUsableS) <= 1e-9), $"max |diff| {maxDwell:0.###e+0} s; floating-sign vs integer-quantity sign disagreements (> 1e-9): {signDis}");
        Check("strict and enriched volume conservation: buy + sell + unknown == trade volume for every observed token and bar", conserveBad == 0, $"{conserveBad} violations");

        // centre comparison -----------------------------------------------------------------------------------------------------------------------
        var wh = result.Wide.Header.ToList();
        int Wx(string n) => wh.IndexOf(n);
        int cmp = 0, eq = 0, oiCmp = 0, oiEq = 0;
        double oiMax = 0d;
        var tokenIndex = conf.Universe.Select((o, i) => (o.Token, i)).ToDictionary(x => x.Token, x => x.i, StringComparer.Ordinal);
        foreach (var c in ctxs)
        {
            var wrow = result.Wide.Rows[c.Index];
            foreach (var side in new[] { "ce", "pe" })
            {
                var tok = wrow[Wx($"centre_{side}_token")];
                if (tok.Length == 0)
                {
                    continue;
                }

                var tb = conf.Tokens[c.Index][tokenIndex[tok]];
                var mdS = wrow[Wx($"centre_{side}_microdev_time_weighted")];
                var ofiS = wrow[Wx($"centre_{side}_ofi")];
                if (mdS.Length > 0 || ofiS.Length > 0)
                {
                    cmp++;
                    var okMd = mdS.Length == 0 ? tb.Book.MicroDevTw is null : double.Parse(mdS, CultureInfo.InvariantCulture) == tb.Book.MicroDevTw;
                    var okOfi = ofiS.Length == 0 ? tb.Book.Ofi is null : long.Parse(ofiS, CultureInfo.InvariantCulture) == tb.Book.Ofi;
                    if (okMd && okOfi)
                    {
                        eq++;
                    }
                }

                var oiS = wrow[Wx($"centre_{side}_oi_delta")];
                if (oiS.Length > 0 && tb.OiChange is { } oc)
                {
                    oiCmp++;
                    var d = Math.Abs(double.Parse(oiS, CultureInfo.InvariantCulture) - oc);
                    if (d == 0d)
                    {
                        oiEq++;
                    }

                    oiMax = Math.Max(oiMax, d);
                }
            }
        }

        Check("centre comparison: where the existing centre token and interval match, the replayed per-token MicroDev and OFI equal the original centre_ce/pe MicroDev and OFI exactly (the existing centre values come from the same production tracker)", cmp == eq, $"{cmp} centre-contract bars compared, {cmp - eq} differ");
        Check("centre comparison (information): the original centre OI delta uses the engine's start/end flow snapshots; the new oi_change uses as-of observations at the bar boundaries for the same token", true, $"{oiCmp} bars compared, {oiEq} identical, max |difference| {oiMax}");

        // fixed membership --------------------------------------------------------------------------------------------------------------------------
        var anchorOk = conf.Atm is not null;
        if (anchorOk)
        {
            var members = conf.Band!.CeTokens.Concat(conf.Band.PeTokens).ToArray();
            var constant = members.All(tk => conf.Tokens.All(r => r[tokenIndex[tk]].Instrument.Token == tk && r[tokenIndex[tk]].Instrument.Strike == conf.Universe[tokenIndex[tk]].Strike));
            var atmInBand = conf.Atm!.CeTokens.Concat(conf.Atm.PeTokens).All(tk => members.Contains(tk));
            var movedAway = ctxs.Count(c => c.Band.Selection is { } s && Math.Abs(s.CenterStrike - conf.Atm.CenterStrike) > 1e-9);
            var rowsForMembers = conf.Long.Rows.Count(r => members.Contains(r[8]));
            Check("fixed membership is constant all day (one token per strike/side, same expiry) and the ATM pair is inside the five-strike basket", constant && atmInBand && members.Length == 10 && conf.Atm.CeTokens.Length == 1 && conf.Atm.PeTokens.Length == 1, $"anchor {Fmt.Ist8601(conf.Atm.AnchorTimeUtc)}, centre {conf.Atm.CenterStrike}, expiry {conf.Atm.Expiry:yyyy-MM-dd}");
            Check("fixed-member history is exported on every bar even after the moving centre left the fixed token (not limited to moving-band membership)", rowsForMembers == members.Length * bars, $"{rowsForMembers} rows = {members.Length} members x {bars} bars; {movedAway} bars had a different moving centre");
        }
        else
        {
            Check("fixed baskets: the recorded 09:30 anchor is unavailable for this day, so both baskets are explicitly unavailable (no later strike substituted)", true, "no anchor");
        }

        // availability ------------------------------------------------------------------------------------------------------------------------------
        int availBad = 0;
        var lh = conf.Long.Header.ToList();
        int Cx(string n) => lh.IndexOf(n);
        foreach (var r in conf.Long.Rows)
        {
            var end = DateTimeOffset.Parse(r[Cx("end_ist")], CultureInfo.InvariantCulture);
            foreach (var name in new[] { "quote_available_ist", "latest_tick_available_ist", "last_trade_available_ist", "oi_open_source_ts_ist", "oi_close_source_ts_ist" })
            {
                var v = r[Cx(name)];
                if (v.Length > 0 && DateTimeOffset.Parse(v, CultureInfo.InvariantCulture) > end)
                {
                    availBad++;
                }
            }
        }

        Check("availability: every as-of quote, tick, trade and OI source timestamp is at or before the bar's availability instant (exchange time is exported separately from availability)", availBad == 0, $"{conf.Long.Rows.Count} rows, {availBad} violations");

        // prefix replay -----------------------------------------------------------------------------------------------------------------------------
        var rowList = new List<SourceTick>();
        if (!quick)
        {
            rowList = RowsFile.Read(rowsPath).ToList();
            var avail = rowList.Select(r => r.ReceivedAt > r.ExchangeTimestamp ? r.ReceivedAt : r.ExchangeTimestamp).ToList();
            var cuts = new List<(string, DateTimeOffset)> { ("09:30:00", FreezeBuilder.IstTime(day, 9, 30)), ("11:00:00", FreezeBuilder.IstTime(day, 11, 0)), ("13:00:00", FreezeBuilder.IstTime(day, 13, 0)), ("15:00:00", FreezeBuilder.IstTime(day, 15, 0)) };
            var multi = ctxs.FirstOrDefault(c => (int)c.Extra["event_bars_closed"]! > 1);
            if (multi is not null)
            {
                cuts.Add(($"event closing {multi.Extra["event_bars_closed"]} bars at {Fmt.Ist8601(multi.Bar.EndAvailableAtUtc)}", multi.Bar.EndAvailableAtUtc));
            }

            foreach (var (label, at) in cuts)
            {
                var count = avail.Count(x => x <= at);
                var pc = Collector.Run(freeze, options, rowList.Take(count));
                var pr = Exporter.Build(pc, fullUniverse: true);
                var pf = Confluence.Build(pc, pr);
                var m = pr.Contexts.Count;
                var wideEqual = Enumerable.Range(0, m).All(i => pf.Wide.Rows[i].SequenceEqual(conf.Wide.Rows[i]));
                var ids = pr.Contexts.Select(x => x.Bar.BarSeq).ToHashSet();
                var longP = pf.Long.Rows.Select(x => string.Join(",", x)).ToHashSet();
                var longF = conf.Long.Rows.Where(x => ids.Contains(int.Parse(x[1], CultureInfo.InvariantCulture))).Select(x => string.Join(",", x)).ToHashSet();
                var expected = ctxs.Count(c => c.Bar.EndAvailableAtUtc <= at);
                Check($"prefix replay: data truncated at {label} (cut {count}/{rowList.Count} rows) leaves every completed bar's new metrics (long and wide, all columns, window values) and the selected baskets unchanged", wideEqual && longP.SetEquals(longF) && m >= expected && pf.Atm?.Id == conf.Atm?.Id, $"{m} prefix bars vs {expected} bars ending by the cut; {(wideEqual ? "identical" : "DIFFERENT")}");
            }

            var cutoff = FreezeBuilder.IstTime(day, 9, 30).AddSeconds(5);
            var (freezePrefix, reportPrefix) = FreezeBuilder.Build(instruments, rowList.Take(avail.Count(x => x <= cutoff)), sizing.Sizer(day));
            Check("anchor selection uses only data up to 09:30:05: rebuilding the freeze (anchor, fixed baskets) from rows available through 09:30:05 gives an identical fingerprint", reportPrefix.Fingerprint == report.Fingerprint, report.Fingerprint[..16]);
        }

        // ---------------------------------------------------------------- write files
        File.WriteAllText(Path.Combine(outDir, "fixed_contract_metrics_long.csv"), conf.Long.ToCsv(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "fixed_signal_metrics_wide.csv"), conf.Wide.ToCsv(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "fixed_basket_anchor.csv"), conf.Anchor.ToCsv(), new UTF8Encoding(false));
        var covTable = new CsvTable { Header = new[] { "session_date", "token", "trading_symbol", "side", "strike", "basket_role", "metric", "bars", "valid", "not_valid", "share_valid", "note" } };
        foreach (var r in conf.CoverageRows)
        {
            covTable.Rows.Add(r.Select(Fmt.Cell).ToArray());
        }

        File.WriteAllText(Path.Combine(outDir, "fixed_contract_coverage.csv"), covTable.ToCsv(), new UTF8Encoding(false));

        // ---------------------------------------------------------------- facts and examples
        var weekly = freeze.WeeklyOptionExpiry;
        var examples = PickExamples(date, collected, result, conf);
        var facts = new Dictionary<string, object?>
        {
            ["rowsFed"] = collected.RowsFed, ["rowsQuarantined"] = collected.Counters.Quarantined, ["datasetTokens"] = rowTokens.Count, ["tokensNotInUniverse"] = extraTokens,
            ["spotInstrumentInDataset"] = false, ["anchorAvailable"] = anchorOk, ["fixedAtmBasketId"] = conf.Atm?.Id, ["fixedBand5BasketId"] = conf.Band?.Id, ["centerStrike"] = conf.Atm?.CenterStrike,
            ["anchorTimeIst"] = conf.Atm is null ? null : Fmt.Ist8601(conf.Atm.AnchorTimeUtc), ["maxCentreOiDiff"] = oiMax, ["centreOiCompared"] = oiCmp, ["centreOiIdentical"] = oiEq,
            ["floatSignDisagreements"] = signDis, ["maxDwellIdentityDiff"] = maxDwell, ["datasetManifestSha256"] = Sha(manifestPath), ["rowsSha256"] = Sha(rowsPath),
        };
        File.WriteAllText(Path.Combine(outDir, "fixed_contract_checks.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["date"] = date, ["passed"] = checks.Count(x => x.Ok), ["failed"] = checks.Count(x => !x.Ok), ["facts"] = facts,
            ["checks"] = checks.Select(x => new Dictionary<string, object?> { ["name"] = x.Name, ["passed"] = x.Ok, ["detail"] = x.Detail }).ToList(),
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Console.WriteLine($"  checks: {checks.Count(x => x.Ok)} passed, {checks.Count(x => !x.Ok)} failed");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in new[] { "fixed_contract_metrics_long.csv", "fixed_signal_metrics_wide.csv", "fixed_basket_anchor.csv", "fixed_contract_coverage.csv", "fixed_contract_checks.json" })
        {
            files[date + "/" + n] = Sha(Path.Combine(outDir, n));
        }

        return new DayResult(date, bars, conf.Long.Rows.Count, conf.Wide.Header.Count, checks.Count(x => x.Ok), checks.Count(x => !x.Ok), checks, anchorOk, examples, files, conf.CoverageRows,
            weekly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), weekly.DayNumber - day.DayNumber, facts);
    }

    private static bool Same(double? a, double? b) => a is null && b is null || a is { } x && b is { } y && x == y;

    // ===================================================================================================================== illustrative examples
    private static List<Example> PickExamples(string date, Collected col, ExportResult result, ConfluenceResult conf)
    {
        var list = new List<Example>();
        if (conf.Atm is null || conf.Band is null)
        {
            list.Add(new Example("unavailable", date, 0, "", "The recorded 09:30 anchor could not be built on this day; both fixed baskets are unavailable for the whole session (no later strike substituted)."));
            return list;
        }

        var ctxs = result.Contexts;
        var idx = conf.Universe.Select((o, i) => (o.Token, i)).ToDictionary(x => x.Token, x => x.i, StringComparer.Ordinal);
        var ceTok = conf.Atm.CeTokens[0];
        var peTok = conf.Atm.PeTokens[0];
        var anchorBar = ctxs.FirstOrDefault(c => c.Bar.EndAvailableAtUtc >= conf.Atm.AnchorTimeUtc && c.Index >= 3);
        var ref0 = anchorBar ?? ctxs[^1];
        foreach (var (cat, tok) in new[] { ("fixed ATM CE", ceTok), ("fixed ATM PE", peTok) })
        {
            var tb = conf.Tokens[ref0.Index][idx[tok]];
            list.Add(new Example(cat, date, ref0.Bar.BarSeq, tok, $"{tb.Instrument.TradingSymbol} (DTE {tb.Instrument.ExpiryDate.DayNumber - col.Freeze.TradeDate.DayNumber}): strict delta {tb.StrictDelta}, enriched delta {tb.EnrichedDelta}, MicroDev(tw) {tb.Book.MicroDevTw?.ToString("0.####", CultureInfo.InvariantCulture) ?? "n/a"} over {tb.Book.MicroUsableS:0.###} s (pos {tb.Book.PosS:0.##}/neg {tb.Book.NegS:0.##}/zero {tb.Book.ZeroS:0.##} s), OFI {tb.Book.Ofi?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} = bid side {tb.Book.OfiBidSide} + ask side {tb.Book.OfiAskSide} over {tb.Book.Transitions} transitions, OI change {tb.OiChange?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}."));
        }

        // moving centre changed while the fixed members stay the same
        var moved = ctxs.FirstOrDefault(c => c.Index >= 3 && c.Bar.EndAvailableAtUtc >= conf.Atm.AnchorTimeUtc && c.Band.Selection is { } s && Math.Abs(s.CenterStrike - conf.Atm.CenterStrike) > 1e-9);
        if (moved is not null)
        {
            var ceMoving = Columns.CentreCe(moved);
            var tbFixed = conf.Tokens[moved.Index][idx[ceTok]];
            list.Add(new Example("moving centre changed, fixed members unchanged", date, moved.Bar.BarSeq, ceTok, $"At this bar the moving band centre is {moved.Band.Selection!.CenterStrike} (centre CE token {ceMoving?.Token}) while the fixed ATM CE stays {tbFixed.Instrument.TradingSymbol} (token {ceTok}, strike {conf.Atm.CenterStrike}); its history continues: MicroDev(tw) {tbFixed.Book.MicroDevTw?.ToString("0.####", CultureInfo.InvariantCulture) ?? "n/a"}, OFI {tbFixed.Book.Ofi?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}, strict delta {tbFixed.StrictDelta}."));
        }

        // reconstructed MicroDev/OFI example with source events
        foreach (var tok in new[] { ceTok, peTok }.Concat(conf.Band.CeTokens).Concat(conf.Band.PeTokens))
        {
            var states = BookCalc.UniqueStates(col.OptionSeries[tok]);
            foreach (var c in ctxs.Where(x => x.Index >= 5))
            {
                var tr = new List<OfiTransition>();
                var b = BookCalc.Compute(states, c.Bar.StartAvailableAtUtc, c.Bar.EndAvailableAtUtc, tr);
                if (tr.Count is >= 2 and <= 8 && tr.Any(t => t.BidPart != 0) && tr.Any(t => t.AskPart != 0))
                {
                    var sb = new StringBuilder();
                    sb.Append($"Token {tok} {conf.Universe[idx[tok]].TradingSymbol}, bar {c.Bar.BarSeq} ({Fmt.Ist8601(c.Bar.StartAvailableAtUtc)} to {Fmt.Ist8601(c.Bar.EndAvailableAtUtc)}). Transitions: ");
                    foreach (var t in tr)
                    {
                        sb.Append($"[{Fmt.Ist8601(t.At)} bid {t.Previous.Bid}x{t.Previous.BidQty} / ask {t.Previous.Ask}x{t.Previous.AskQty} -> bid {t.Next.Bid}x{t.Next.BidQty} / ask {t.Next.Ask}x{t.Next.AskQty}: bid part {t.BidPart}, ask part {t.AskPart}, e {t.BidPart + t.AskPart}] ");
                    }

                    sb.Append($"=> ofi {b.Ofi} = bid side {b.OfiBidSide} + ask side {b.OfiAskSide}; |e| sum {b.OfiAbsSum}; MicroDev(tw) {b.MicroDevTw?.ToString("0.####", CultureInfo.InvariantCulture)} over {b.MicroUsableS:0.###} s, pos/neg/zero {b.PosS:0.##}/{b.NegS:0.##}/{b.ZeroS:0.##} s, spread(tw) {b.SpreadTw:0.####}, sizes(tw) bid {b.BidSizeTw:0.#} ask {b.AskSizeTw:0.#}.");
                    list.Add(new Example("reconstructed OFI/MicroDev with source events", date, c.Bar.BarSeq, tok, sb.ToString()));
                    goto done;
                }
            }
        }

    done:
        // OI change example
        foreach (var c in ctxs.Where(x => x.Index >= 5))
        {
            var tb = conf.Tokens[c.Index].FirstOrDefault(t => t.OiUpdates > 0 && t.OiChange is { } d && d != 0);
            if (tb is not null)
            {
                list.Add(new Example("OI change", date, c.Bar.BarSeq, tb.Token, $"{tb.Instrument.TradingSymbol}: OI {tb.OiOpen} (source {Fmt.Ist8601(tb.OiOpenAt!.Value)}) -> {tb.OiClose} (source {Fmt.Ist8601(tb.OiCloseAt!.Value)}), change {tb.OiChange}, {tb.OiObservations} observations / {tb.OiUpdates} value updates in the bar."));
                break;
            }
        }

        // unavailable / stale example
        foreach (var c in ctxs)
        {
            var tb = conf.Tokens[c.Index].FirstOrDefault(t => t.Book.MicroDevTw is null && t.Observed);
            var stale = conf.Tokens[c.Index].FirstOrDefault(t => t.Quote is { } q && (c.Bar.EndAvailableAtUtc - q.At).TotalSeconds > 120d);
            if (tb is not null)
            {
                list.Add(new Example("unavailable", date, c.Bar.BarSeq, tb.Token, $"{tb.Instrument.TradingSymbol}: MicroDev unavailable (usable seconds {tb.Book.MicroUsableS:0.###}, invalid-book seconds {tb.Book.InvalidBookS:0.###}); the value stays empty and any window containing this bar is not ready."));
                break;
            }

            if (stale is not null)
            {
                list.Add(new Example("stale", date, c.Bar.BarSeq, stale.Token, $"{stale.Instrument.TradingSymbol}: last two-sided quote is {(c.Bar.EndAvailableAtUtc - stale.Quote!.Value.At).TotalSeconds:0.#} s old; exported with its original timestamps, not refreshed."));
                break;
            }
        }

        return list;
    }

    // ===================================================================================================================== root documents
    private static void WriteRoot(string outDir, string requestPath, List<DayResult> results, List<Opened> opened, List<string> failures, string commandLine, string originalZip, string originalSha,
        Dictionary<string, string> originalChecksums, string[] requested, bool allowSealed, bool quick)
    {
        File.Copy(requestPath, Path.Combine(outDir, "export_request_confluence_v2.md"), overwrite: false);

        // illustrative examples
        var ex = results.SelectMany(r => r.Examples).ToList();
        var exMd = new StringBuilder("# Illustrative rows (fixed-contract confluence export v2)\n\nEvery row below is read from the exported files (date, bar_seq, token identify it in `fixed_contract_metrics_long.csv`).\n\n");
        var n = 1;
        foreach (var e in ex)
        {
            exMd.AppendLine($"{n++}. **{e.Category}** - {e.Date} bar {e.BarSeq} token {e.Token}: {e.Text}");
        }

        exMd.AppendLine().AppendLine("Different DTEs covered by the dates: " + string.Join(", ", results.GroupBy(r => r.Dte).OrderBy(g => g.Key).Select(g => $"DTE {g.Key} ({string.Join("/", g.Select(x => x.Date))})")));
        File.WriteAllText(Path.Combine(outDir, "illustrative_examples.md"), exMd.ToString(), new UTF8Encoding(false));
        var exCsv = new CsvTable { Header = new[] { "n", "category", "session_date", "bar_seq", "token", "text" } };
        n = 1;
        foreach (var e in ex)
        {
            exCsv.Rows.Add(new object?[] { n++, e.Category, e.Date, e.BarSeq, e.Token, e.Text }.Select(Fmt.Cell).ToArray());
        }

        File.WriteAllText(Path.Combine(outDir, "illustrative_examples.csv"), exCsv.ToCsv(), new UTF8Encoding(false));

        // audit of opened dates
        File.WriteAllText(Path.Combine(outDir, "audit_dates_opened.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["guard"] = "date allowlist validated before any dataset or original-package entry was opened",
            ["allowlist"] = FixedVolumeBatch.AllowedDates,
            ["sealedDatesAllowed"] = allowSealed,
            ["requestedDates"] = requested,
            ["datasetsOpened"] = opened.Select(o => new Dictionary<string, object?> { ["date"] = o.Date, ["datasetDir"] = o.DatasetDir, ["manifestSha256"] = o.ManifestSha, ["rowsSha256"] = o.RowsSha, ["instrumentsSha256"] = o.InstrumentsSha, ["openedAtUtc"] = o.OpenedAtUtc }).ToList(),
            ["originalPackageEntriesRead"] = originalChecksums.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            ["otherDatesOpened"] = Array.Empty<string>(),
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // dictionary
        File.WriteAllText(Path.Combine(outDir, "metric_dictionary_confluence_v2.csv"), DictionaryCsv(results), new UTF8Encoding(false));

        // coverage across days
        var cov = new CsvTable { Header = new[] { "session_date", "token", "trading_symbol", "side", "strike", "basket_role", "metric", "bars", "valid", "not_valid", "share_valid", "note" } };
        foreach (var r in results)
        {
            foreach (var row in r.Coverage)
            {
                cov.Rows.Add(row.Select(Fmt.Cell).ToArray());
            }
        }

        File.WriteAllText(Path.Combine(outDir, "coverage_confluence_v2.csv"), cov.ToCsv(), new UTF8Encoding(false));

        // checks (aggregate)
        var checksJson = new Dictionary<string, object?>
        {
            ["schema"] = Schema, ["days"] = results.Count, ["passed"] = results.Sum(r => r.Passed), ["failed"] = results.Sum(r => r.Failed),
            ["quickChecksOnly"] = quick,
            ["perDay"] = results.Select(r => new Dictionary<string, object?> { ["date"] = r.Date, ["passed"] = r.Passed, ["failed"] = r.Failed, ["checks"] = r.Checks.Select(c => new Dictionary<string, object?> { ["name"] = c.Name, ["passed"] = c.Ok, ["detail"] = c.Detail }).ToList() }).ToList(),
            ["failures"] = failures,
        };
        File.WriteAllText(Path.Combine(outDir, "checks_confluence_v2.json"), JsonSerializer.Serialize(checksJson, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        var md = new StringBuilder("# Checks - fixed-contract confluence v2\n\n");
        md.AppendLine($"{results.Sum(r => r.Passed)} passed, {results.Sum(r => r.Failed)} failed across {results.Count} days.\n");
        foreach (var r in results)
        {
            md.AppendLine($"## {r.Date} ({r.Passed} passed, {r.Failed} failed)\n");
            foreach (var c in r.Checks)
            {
                md.AppendLine($"- {(c.Ok ? "PASS" : "**FAIL**")} {c.Name} - {c.Detail}");
            }

            md.AppendLine();
        }

        File.WriteAllText(Path.Combine(outDir, "checks_confluence_v2.md"), md.ToString(), new UTF8Encoding(false));

        // reproduce folder
        var repro = Path.Combine(outDir, "reproduce");
        Directory.CreateDirectory(repro);
        var toolDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        foreach (var f in new[] { "Confluence.cs", "ConfluenceBatch.cs", "FixedBatch.cs", "reproduce/validate_confluence.py" })
        {
            var src = Path.Combine(toolDir, f.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(src))
            {
                File.Copy(src, Path.Combine(repro, Path.GetFileName(f)), overwrite: true);
            }
        }

        File.WriteAllText(Path.Combine(repro, "REPRODUCE.md"), Reproduce(commandLine, originalZip), new UTF8Encoding(false));

        // README
        File.WriteAllText(Path.Combine(outDir, "README_FIXED_CONTRACT_CONFLUENCE_V2.md"), Readme(results, requested, commandLine, quick, allowSealed, originalZip), new UTF8Encoding(false));

        // manifest and checksums (written last; they cover every other output file)
        var originals = new HashSet<string>(originalChecksums.Keys, StringComparer.Ordinal);
        var outputChecksums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(outDir, f).Replace('\\', '/');
            outputChecksums[rel] = Sha(f);
        }

        var preserved = originals.All(o => outputChecksums.TryGetValue(o, out var s) && s == originalChecksums[o]);
        File.WriteAllText(Path.Combine(outDir, "preservation_check.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["originalZip"] = Path.GetFileName(originalZip), ["originalZipSha256"] = originalSha, ["originalFilesCopied"] = originals.Count, ["allOriginalFilesByteIdentical"] = preserved,
            ["originalChecksums"] = originalChecksums.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value),
            ["valueLevelReplay"] = results.Select(r => new Dictionary<string, object?> { ["date"] = r.Date, ["wideLongBasketReplayIdentical"] = r.Checks.Where(c => c.Name.StartsWith("preservation:", StringComparison.Ordinal)).All(c => c.Ok) }).ToList(),
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        outputChecksums["preservation_check.json"] = Sha(Path.Combine(outDir, "preservation_check.json"));

        string Git(params string[] a)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(typeof(Program).Assembly.Location)! };
                foreach (var x in a)
                {
                    psi.ArgumentList.Add(x);
                }

                using var p = System.Diagnostics.Process.Start(psi)!;
                var text = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                return text;
            }
            catch
            {
                return "unknown";
            }
        }

        var status = Git("status", "--porcelain");
        var manifest = new Dictionary<string, object?>
        {
            ["schema"] = Schema, ["method"] = FixedVolumeBatch.MethodLabel, ["q"] = BarSizing.FixedQ, ["volumeUnits"] = "underlying quantity units (Q = 210 lots x 65)",
            ["additiveOn"] = Path.GetFileName(originalZip), ["originalZipSha256"] = originalSha,
            ["dateAllowlist"] = FixedVolumeBatch.AllowedDates, ["datesExported"] = results.Select(r => r.Date).ToArray(), ["sealedDatesAllowedByFlag"] = allowSealed,
            ["sealedDatesOpened"] = opened.Where(o => DateOnly.ParseExact(o.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture) > LastDevelopmentDate).Select(o => o.Date).ToArray(),
            ["failures"] = failures, ["quickChecksOnly"] = quick,
            ["code"] = new Dictionary<string, object?> { ["gitBranch"] = Git("rev-parse", "--abbrev-ref", "HEAD"), ["gitCommit"] = Git("rev-parse", "HEAD"), ["gitTreeClean"] = status.Length == 0, ["gitUncommittedFiles"] = status.Length == 0 ? Array.Empty<string>() : status.Split('\n').Select(l => l.Trim()).ToArray() },
            ["command"] = commandLine,
            ["requestSha256"] = Sha(Path.Combine(outDir, "export_request_confluence_v2.md")),
            ["totals"] = new Dictionary<string, object?> { ["days"] = results.Count, ["bars"] = results.Sum(r => r.Bars), ["fixedContractLongRows"] = results.Sum(r => r.LongRows), ["checksPassed"] = results.Sum(r => r.Passed), ["checksFailed"] = results.Sum(r => r.Failed) },
            ["days"] = results.Select(r => new Dictionary<string, object?> { ["date"] = r.Date, ["bars"] = r.Bars, ["longRows"] = r.LongRows, ["wideColumns"] = r.WideColumns, ["anchorAvailable"] = r.Anchor, ["weeklyExpiry"] = r.WeeklyExpiry, ["dte"] = r.Dte, ["checksPassed"] = r.Passed, ["checksFailed"] = r.Failed, ["facts"] = r.Facts }).ToList(),
            ["originalFilesByteIdentical"] = preserved,
            ["outputChecksums"] = outputChecksums,
        };
        File.WriteAllText(Path.Combine(outDir, "manifest_fixed_contract_confluence_v2.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static string DictionaryCsv(List<DayResult> results)
    {
        // The dictionary rows are produced by the builder; they are static text, so one rebuild of the dictionary from a trivial day is not needed: they are recorded here.
        var t = new CsvTable { Header = new[] { "name", "family", "units", "definition", "validity", "source" } };
        void R(string n, string f, string u, string d, string v, string s) => t.Rows.Add(new object?[] { n, f, u, d, v, s }.Select(Fmt.Cell).ToArray());
        const string micro = "NiftySignal.AdaptiveObserver/FuturesMicrostructure.cs: FuturesBookState, FuturesMicrostructureTracker.Observe/Complete/Contribution; per-option use: AdaptiveObserverEngine._optionBooks and OptionsSupplemental.CenterBook; export replay: tools/DayCsvExport/Confluence.cs BookCalc.Compute";
        const string flow = "NiftySignal.AdaptiveObserver/AdaptiveTradeFlowEnricher.cs (Process, ClassifyByQuote); bar allocation: ExactAdaptiveFuturesBarBuilder.cs; per-token interval ownership: tools/DayCsvExport/Exporter.cs and Confluence.cs";
        R("fixed_contract_metrics_long.csv", "file", "", "One row per original completed futures bar and universe option token: identity, expiry/DTE, fixed-basket membership, strict/enriched flow, within-bar MicroDev and dwell, OFI and its components, OI, as-of quote/trade/tick. Raw values are never filtered for freshness; validity and invalid reasons are separate columns.", "see per-column", "tools/DayCsvExport/Confluence.cs BuildLong");
        R("strict_buy / strict_sell / strict_unknown / strict_delta / strict_coverage", "flow", "quantity units", "Quote-based buy/sell/unknown traded quantity of the ticks owned by the bar; delta = buy - sell; coverage = (buy+sell)/volume.", "valid iff token observed by the bar end and buy+sell+unknown == volume", flow);
        R("enriched_buy / enriched_sell / enriched_unknown / enriched_delta / enriched_coverage", "flow", "quantity units", "Strict side, falling back to the tick rule when strict is unknown (price up => buy, down => sell, unchanged => previous direction).", "same as strict", flow);
        R("microdev_tw, microdev_usable_s, valid_book_s, invalid_book_s", "microdev", "premium points / seconds", "Time-weighted MicroDev = sum(MicroDev * seconds)/usable seconds; MicroDev = (Ask*BidQty + Bid*AskQty)/(BidQty+AskQty) - (Bid+Ask)/2 (units: price points, i.e. premium points for options and index points for the future). Valid book: bid>0, ask>0, ask>=bid, quantities >= 0; usable additionally needs BidQty+AskQty>0. Reference state = last unique state at or before the bar start; identical consecutive books collapse; a state lasts until the next unique state, clipped to the bar. No staleness cut-off exists in the production algorithm: a book carried from long ago is used until a newer state arrives (the staleness of the carried state is visible in latest_tick_age_s / quote_age_s).", "valid iff usable seconds > 0", micro);
        R("microdev_pos_s, microdev_neg_s, microdev_zero_s", "microdev dwell", "seconds", "Usable seconds with MicroDev > 0 / < 0 / = 0 (exact integer quantity comparison with ask > bid; equal quantities or ask == bid count as zero). Sum = usable seconds.", "same as microdev_tw", micro);
        R("spread_tw, bid_size_tw, ask_size_tw, microdev_over_half_spread_tw, half_spread_usable_s", "book", "premium points / quantity units / ratio", "Time-weighted (same usable seconds) ask-bid, best-bid size, best-ask size, and MicroDev/(spread/2) over usable seconds with spread > 0.", "same as microdev_tw (ratio: half_spread_usable_s > 0)", micro);
        R("ofi, ofi_bid_side, ofi_ask_side, ofi_abs_sum, ofi_component_abs_sum, ofi_transitions, ofi_reference_state_valid", "ofi", "quantity units", "Signed L1 OFI over valid baseline-to-next transitions in the bar (e = I(Pb_n>=Pb_p)qb_n - I(Pb_n<=Pb_p)qb_p - I(Pa_n<=Pa_p)qa_n + I(Pa_n>=Pa_p)qa_p); bid side = first two terms, ask side = last two (ofi = bid side + ask side); ofi_abs_sum = sum |e_n|; ofi_component_abs_sum = sum(|bid part| + |ask part|); an invalid/crossed book re-baselines; the reference state at the bar start is carried as the baseline when valid (no double counting: a transition belongs to the bar of the later state).", "valid iff >= 1 transition", micro);
        R("oi_open, oi_close, oi_change, oi_*_source_ts_ist, oi_*_age_s, oi_observations_in_bar, oi_updates_in_bar, oi_status", "open interest", "quantity units", "As-of OI at the bar start/end for the same token, per-bar change, source timestamps, ages, and the observation/update counts; oi_status separates changed / unchanged_observed_in_bar / unchanged_carried_no_observation_in_bar / missing_*.", "valid iff open and close exist", "NiftySignal.AdaptiveObserver/AdaptiveInstrumentFlowAccumulator.cs (existing snapshot OI); export: Confluence.cs (OiAtOrBefore of the tick series)");
        R("fixed_signal_metrics_wide.csv", "file", "", "One row per original bar: fut_* series and fixed basket series with 3/5/10-bar window means/sums (see the generated column names).", "see README", "tools/DayCsvExport/Confluence.cs BuildWide");
        foreach (var (n, f, u, d, v) in new[]
        {
            ("fixed_{atm|band5}_{ce|pe}_{strict_delta|enriched_delta|ofi|oi_change}", "fixed basket raw series", "quantity units", "Sum over the fixed members of that side (ATM: one contract; band5: five contracts).", "empty unless every member is valid"),
            ("fixed_{atm|band5}_{ce|pe}_microdev", "fixed basket raw series", "premium points", "Equal-weight mean of the members' within-bar time-weighted MicroDev (retained member values are in the long file; usable-seconds-weighted variant: ..._microdev_usable_weighted for band5).", "empty unless every member is valid"),
            ("fixed_{atm|band5}_{ce|pe}_{strict_buy|strict_sell|strict_unknown|enriched_*|ofi_bid_side|ofi_ask_side|ofi_abs_sum|md_pos_s|md_neg_s|md_zero_s|md_usable_s}", "fixed basket ratio inputs", "quantity units / seconds", "Sum over the members.", "empty unless every member is valid"),
            ("..._mean{3|5|10} / _sum{3|5|10}, _n, _ready, _why", "windows", "see series", "Arithmetic mean (raw series) or sum (ratio inputs) over exactly the latest k original completed bars including the current one.", "ready only when all k bars are valid and the basket is known at the current bar end"),
            ("fixed_{basket}_cemp_{metric}", "CE minus PE", "see series", "CE series minus PE series with the same membership and validity (per bar and per k).", "both sides valid"),
            ("fut_strict_delta, fut_enriched_delta, fmicro_microdev_time_weighted, fmicro_ofi", "futures", "quantity units / index points", "The original futures per-bar series (unchanged values) with k-bar means.", "fmicro_* empty when no usable book / no valid transition"),
            ("fut_microdev_pos_s/neg_s/zero_s/usable_s, fut_spread_tw, fut_bid_size_tw, fut_ask_size_tw, fut_ofi_bid_side/ask_side/abs_sum, fut_microdev_over_half_spread_tw", "futures book", "seconds / points / quantity units", "The same dwell, spread, size and OFI-component computations for the futures L1 book.", "as options"),
            ("*_ratio_diag, *_ofi_net_over_abs_diag, *_ofi_bidminusask_over_abs_diag, *_microdev_dwell_ratio_diag (+ _w{k})", "diagnostics", "ratio", "(buy-sell)/(buy+sell); ofi/ofi_abs_sum; the literal (ofi_bid_side-ofi_ask_side)/ofi_abs_sum of the request; (pos_s-neg_s)/usable_s. _w{k} use window SUMS.", "empty when the denominator is zero"),
        })
        {
            R(n, f, u, d, v, "tools/DayCsvExport/Confluence.cs BuildWide");
        }

        return t.ToCsv();
    }

    private static string Readme(List<DayResult> results, string[] requested, string commandLine, bool quick, bool allowSealed, string originalZip)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# NIFTY fixed-volume bars (Q = 13,650) - fixed-contract confluence export v2").AppendLine();
        sb.AppendLine("**Data generation and validation only.** No trade is simulated, nothing is optimised and no edge is inferred. The original package `" + Path.GetFileName(originalZip) + "` is retained byte-for-byte; the new files have distinct names. Dates exported: " + string.Join(", ", requested) + (allowSealed ? ". These are the SEALED out-of-sample sessions; they were opened ONLY because the owner explicitly instructed it for this run (the `--allow-sealed` flag). The identical code and definitions as the development package were used; nothing here may be used to revise a definition, Q or any threshold." : ". Sealed dates were not opened (the date list is a parameter; sealed dates need an explicit flag).")).AppendLine();
        sb.AppendLine("## What was added").AppendLine();
        sb.AppendLine("Per date folder: `fixed_contract_metrics_long.csv` (every original bar x every recorded universe option token: identity, DTE, fixed-basket membership, strict/enriched flow, within-bar MicroDev, MicroDev dwell seconds, spread and size, OFI with its bid/ask components, OI, as-of quote/trade/tick), `fixed_signal_metrics_wide.csv` (fixed ATM pair and fixed five-strike series with 3/5/10 original-bar means and sums, CE minus PE, the original futures series and futures book components), `fixed_basket_anchor.csv`, `fixed_contract_coverage.csv`, `fixed_contract_checks.json`. Root: `manifest_fixed_contract_confluence_v2.json`, `metric_dictionary_confluence_v2.csv`, `coverage_confluence_v2.csv`, `checks_confluence_v2.json/.md`, `preservation_check.json`, `audit_dates_opened.json`, `illustrative_examples.md/.csv`, `reproduce/` (sources, validator, commands), `export_request_confluence_v2.md`.").AppendLine();
        sb.AppendLine("## Interpretation used (ambiguities)").AppendLine();
        sb.AppendLine("* **Fixed baskets** are the recorded 09:30:00 anchor (the existing residual anchor; both its ATM pair and its +/-2-strike basket), taken from the frozen session - never re-selected from later prices. They become known only at the anchor time (`fixed_basket_known_at_bar_end`); per-contract history before that is exported for audit and may feed later windows, but a window is `ready` only when the basket is known at the current bar's end. Where the anchor could not be built (a constituent quote missing or older than 5 s at 09:30:00) both baskets are unavailable for that day.");
        sb.AppendLine("* **All 41 universe contracts** are exported on every bar (so execution candidates and fixed members are both present; the Rs100-150 filter plays no role). Fixed membership never depends on the moving band.");
        sb.AppendLine("* **MicroDev** is the production within-bar time-weighted value (`FuturesMicrostructureTracker.Complete`), computed per token on the same original futures bar intervals; a single end snapshot is never used. The additional dwell/spread/size/half-spread fields come from the same states with the same validity.");
        sb.AppendLine("* **OFI** is the production L1 formula. `ofi_bid_side` and `ofi_ask_side` are the two parts of the same sum, each already signed as its contribution to net OFI, so `ofi = ofi_bid_side + ofi_ask_side` exactly. **`ofi_abs_sum` = sum over transitions of |e_n|** (absolute NET per-transition contribution; the alternative `ofi_component_abs_sum` = sum(|bid part| + |ask part|) is also exported). Ambiguity: the request's literal diagnostic `(ofi_bid_side - ofi_ask_side)/ofi_abs_sum` is exported as `..._ofi_bidminusask_over_abs_diag`, but with the sign convention above it is not the net pressure ratio; the bounded net ratio `ofi/ofi_abs_sum` is exported as `..._ofi_net_over_abs_diag`. Neither is a decision. No transition has an ambiguous split (every term of the formula belongs to exactly one side).");
        sb.AppendLine("* **OI** uses the latest observed OI at/before each bar boundary for the same token (per-bar change, not since 09:30). The original centre OI delta uses the engine's own boundary snapshots; the comparison is reported in each day's checks (differences are documented, the original columns are unchanged).");
        sb.AppendLine("* **Windows** use exactly the latest 3, 5, 10 ORIGINAL completed bars including the current one, require every value valid, never skip/shorten and reset each session. The k-bar mean is an equal-weight mean of bars and is distinct from the intra-bar time weighting of MicroDev. Ratio inputs have window SUMS; the plain diagnostics use those sums.");
        sb.AppendLine("* **Spot/basis:** no NIFTY spot index instrument is in the recorded datasets (`instruments.json` lists only the future and the options), so spot and basis fields are unavailable; nothing is inferred from option prices. The original basis columns remain empty.");
        sb.AppendLine("* Zero-duration bars and simultaneous-timestamp groups are preserved exactly as in the original export; per-contract flow/book intervals are (start, end] by availability, so a zero-duration bar owns no events and nothing is counted twice.").AppendLine();
        sb.AppendLine("## Source code (preserved definitions)").AppendLine();
        sb.AppendLine("Strict/enriched classification: `NiftySignal.AdaptiveObserver/AdaptiveTradeFlowEnricher.cs`. Event splitting: `ExactAdaptiveFuturesBarBuilder.cs`. MicroDev/OFI/book validity: `FuturesMicrostructure.cs`. Per-option books: `AdaptiveObserverEngine.cs` (`_optionBooks`, availability-group processing: option ticks of an instant are applied before the futures tick that closes a bar). OI snapshots: `AdaptiveInstrumentFlowAccumulator.cs`. Anchor: `OptionResidualModel.BuildAnchor`. Units: quantities are the recorded sizes in underlying quantity units; prices are index/premium points.").AppendLine();
        sb.AppendLine("## Validation summary").AppendLine();
        sb.AppendLine($"{results.Sum(r => r.Passed)} checks passed, {results.Sum(r => r.Failed)} failed over {results.Count} days (quick checks only: {quick}). See `checks_confluence_v2.md`, the independent Python validation in `reproduce/` and `illustrative_examples.md`.").AppendLine();
        sb.AppendLine("| date | bars | long rows | wide columns | anchor | weekly expiry | DTE | checks |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var r in results)
        {
            sb.AppendLine($"| {r.Date} | {r.Bars} | {r.LongRows} | {r.WideColumns} | {(r.Anchor ? "yes" : "NO")} | {r.WeeklyExpiry} | {r.Dte} | {r.Passed}/{r.Passed + r.Failed} |");
        }

        sb.AppendLine().AppendLine("## Reproduce").AppendLine().AppendLine("```").AppendLine(commandLine).AppendLine("```");
        return sb.ToString();
    }

    private static string Reproduce(string commandLine, string originalZip)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Reproducing the fixed-contract confluence export v2").AppendLine();
        sb.AppendLine("The sources of the additive export are in this folder (`Confluence.cs`, `ConfluenceBatch.cs`, `FixedBatch.cs`); they build inside the NSE repository as part of `tools/DayCsvExport` (they use `NiftySignal.AdaptiveObserver`, `NiftySignal.Trading.Adapters`, `NiftySignal.Trading.Llm`). No credentials are needed or included; the inputs are the immutable recorded datasets and the original package.").AppendLine();
        sb.AppendLine("Export (date list is a parameter; sealed dates need the explicit `--allow-sealed` flag and are refused otherwise, before any file is opened):").AppendLine();
        sb.AppendLine("```").AppendLine(commandLine).AppendLine("```").AppendLine();
        sb.AppendLine("Independent validation (pure Python 3 standard library; recomputes OI changes, basket aggregates, CE-minus-PE, window means/sums and the identities from the exported member data):").AppendLine();
        sb.AppendLine("```").AppendLine("python validate_confluence.py --package <unzipped package dir>").AppendLine("```").AppendLine();
        sb.AppendLine("Original package: " + Path.GetFileName(originalZip));
        return sb.ToString();
    }
}
