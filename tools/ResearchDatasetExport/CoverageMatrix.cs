using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ResearchDatasetExport;

/// <summary>
/// Offline reports over ALREADY EXPORTED dataset-v3 folders (files only: no database, no raw ticks, no manifest, no market-data replay). Two commands:
///   matrix     --root &lt;dataset root&gt; --out &lt;folder&gt;    consolidated session eligibility and metric coverage matrix from each session's session_metadata_v3.json and rolling_windows_v3.csv
///   compare-l5 --root &lt;dataset root&gt; --audit &lt;folder with adaptive_futures_depth5_bars.csv&gt; --date yyyy-MM-dd [--out &lt;folder&gt;]
///              parity of the replayed futures depth5 columns against the PERSISTED production sidecar rows of the same session (bar by bar, numbers only)
/// Coverage classes are measured counts, not thresholds: unavailable = none, complete = every bar/row, partial = some. "Reconstructed" = produced by replay of raw ticks
/// (all sessions before the persisted Level-5 sidecars existed, 2026-11-24, and every Greeks value of a session before the Greeks migration). Nothing here is an outcome or a score.
/// </summary>
public static class CoverageMatrix
{
    public static bool Handles(string command) => command is "matrix" or "compare-l5";

    public static readonly int[] Windows = [1, 3, 5, 10, 20];

    public static int Run(string[] args, Action<string>? output = null)
    {
        output ??= Console.WriteLine;
        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        var root = Arg("--root") ?? throw new ArgumentException("--root <dataset root> is required.");
        if (args[0] == "matrix")
        {
            var outDir = Arg("--out") ?? throw new ArgumentException("--out <folder> is required.");
            var rows = Collect(root);
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "session_coverage_matrix_v3.csv"), Csv(rows));
            File.WriteAllText(Path.Combine(outDir, "session_coverage_matrix_v3.md"), Markdown(rows));
            output($"matrix written: {rows.Count} sessions -> {outDir}");
            return 0;
        }

        var date = Arg("--date") ?? throw new ArgumentException("--date is required.");
        var audit = Arg("--audit") ?? throw new ArgumentException("--audit <folder> is required.");
        var report = CompareFuturesDepth5(root, audit, date);
        if (Arg("--out") is { } o)
        {
            Directory.CreateDirectory(o);
            File.WriteAllText(Path.Combine(o, $"l5_parity_futures_{date}.md"), report);
        }

        output(report);
        return 0;
    }

    public sealed record Row(string Date, string Source, int Bars, int ZeroDuration, double MaxGapS, int DepthBars, int OptionDepthRows, int OptionRows, int GreekRows,
        IReadOnlyDictionary<int, int> EligibleBySize, IReadOnlyDictionary<string, int> EligibleByBucket, string FuturesDepth, string OptionDepth, string Greeks, string Basis);

    public static string Class(int have, int of) => of <= 0 || have <= 0 ? "unavailable" : have >= of ? "complete" : "partial";

    public static string Bucket(int dte) => dte <= 0 ? "DTE0" : dte == 1 ? "DTE1" : "DTE2+";

    public static List<Row> Collect(string root)
    {
        var list = new List<Row>();
        foreach (var dir in Directory.EnumerateDirectories(Path.Combine(root, "days")).OrderBy(d => d, StringComparer.Ordinal))
        {
            var date = Path.GetFileName(dir);
            var metaPath = Path.Combine(dir, $"nifty_{date}_session_metadata_v3.json");
            if (!File.Exists(metaPath))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var m = doc.RootElement.GetProperty("measured_coverage");
            int I(string n) => m.GetProperty(n).GetInt32();
            var bars = I("completed_bars");
            var eligible = m.GetProperty("eligible_windows_by_size").EnumerateObject().ToDictionary(p => int.Parse(p.Name, CultureInfo.InvariantCulture), p => p.Value.GetInt32());
            var byBucket = new Dictionary<string, int>();
            var rolling = Path.Combine(dir, $"nifty_{date}_rolling_windows_v3.csv");
            if (File.Exists(rolling))
            {
                var table = ReadCsv(rolling);
                var h = table[0].ToList();
                foreach (var r in table.Skip(1).Where(r => r[h.IndexOf("window_eligible")] == "true" && r[h.IndexOf("dte_calendar_days")].Length > 0))
                {
                    var key = $"{Bucket((int)double.Parse(r[h.IndexOf("dte_calendar_days")], CultureInfo.InvariantCulture))}|N{r[h.IndexOf("window_bars")]}";
                    byBucket[key] = byBucket.GetValueOrDefault(key) + 1;
                }
            }

            var depthBars = I("futures_bars_with_valid_depth5_events");
            var optRows = I("option_contract_bar_rows");
            var optDepth = I("option_contract_bars_with_valid_depth5_events");
            var greek = I("rows_with_greek_delta_change");
            var persistedEra = string.CompareOrdinal(date, "2026-11-24") >= 0;
            list.Add(new Row(date, persistedEra ? "persisted L5 exists (compare); Greeks replayed or persisted per migration" : "reconstructed by replay (no persisted L5, no persisted Greeks)",
                bars, I("zero_duration_bars"), m.GetProperty("max_gap_from_previous_bar_s").GetDouble(), depthBars, optDepth, optRows, greek, eligible, byBucket,
                Class(depthBars, bars), Class(optDepth, optRows), Class(greek, optRows),
                "bar availability = max(ReceivedAt, ExchangeTimestamp) of the closing tick in the frozen raw rows: RECONSTRUCTED from recorded timestamps, not the live publication time"));
        }

        return list;
    }

    public static string Csv(IReadOnlyList<Row> rows)
    {
        var sb = new StringBuilder();
        sb.Append("date,source,completed_bars,zero_duration_bars,max_gap_s,futures_depth5_bars,futures_depth5_class,option_rows,option_depth5_rows,option_depth5_class,greek_delta_rows,greek_class");
        foreach (var w in Windows)
        {
            sb.Append($",eligible_N{w}");
        }

        foreach (var b in new[] { "DTE0", "DTE1", "DTE2+" })
        {
            foreach (var w in Windows)
            {
                sb.Append($",{b}_N{w}");
            }
        }

        sb.Append(",availability_basis\n");
        foreach (var r in rows)
        {
            sb.Append(string.Join(',', new object[] { r.Date, Quote(r.Source), r.Bars, r.ZeroDuration, r.MaxGapS.ToString("R", CultureInfo.InvariantCulture), r.DepthBars, r.FuturesDepth, r.OptionRows, r.OptionDepthRows, r.OptionDepth, r.GreekRows, r.Greeks }));
            foreach (var w in Windows)
            {
                sb.Append(',').Append(r.EligibleBySize.GetValueOrDefault(w));
            }

            foreach (var b in new[] { "DTE0", "DTE1", "DTE2+" })
            {
                foreach (var w in Windows)
                {
                    sb.Append(',').Append(r.EligibleByBucket.GetValueOrDefault($"{b}|N{w}"));
                }
            }

            sb.Append(',').Append(Quote(r.Basis)).Append('\n');
        }

        return sb.ToString();
    }

    public static string Markdown(IReadOnlyList<Row> rows)
    {
        var sb = new StringBuilder("# Dataset v3 session coverage matrix (measured from session_metadata_v3.json and rolling_windows_v3.csv)\n\n");
        sb.AppendLine("Classes are counts, not thresholds: complete = every bar/row, partial = some, unavailable = none. Windows counted are production-eligible windows (no zero-duration bar, no pre-09:30 bar, contiguous, complete).");
        sb.AppendLine();
        sb.AppendLine("| Date | Bars | Zero-dur | Max gap s | Futures depth5 | Option depth5 | Greek delta | Eligible N=1/3/5/10/20 | Source |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var r in rows)
        {
            sb.AppendLine($"| {r.Date} | {r.Bars} | {r.ZeroDuration} | {r.MaxGapS:0.#} | {r.FuturesDepth} ({r.DepthBars}/{r.Bars}) | {r.OptionDepth} ({r.OptionDepthRows}/{r.OptionRows}) | {r.Greeks} ({r.GreekRows}/{r.OptionRows}) | {string.Join('/', Windows.Select(w => r.EligibleBySize.GetValueOrDefault(w)))} | {r.Source} |");
        }

        sb.AppendLine().AppendLine("## Eligible windows by calendar-day DTE bucket (DTE0, DTE1, DTE2+), all sessions");
        sb.AppendLine("| Bucket | Sessions with any | " + string.Join(" | ", Windows.Select(w => $"N={w}")) + " |");
        sb.AppendLine("|---|---|" + string.Join("|", Windows.Select(_ => "---")) + "|");
        foreach (var b in new[] { "DTE0", "DTE1", "DTE2+" })
        {
            var sessions = rows.Count(r => Windows.Any(w => r.EligibleByBucket.GetValueOrDefault($"{b}|N{w}") > 0));
            sb.AppendLine($"| {b} | {sessions} | " + string.Join(" | ", Windows.Select(w => rows.Sum(r => r.EligibleByBucket.GetValueOrDefault($"{b}|N{w}")))) + " |");
        }

        sb.AppendLine().AppendLine("Bar availability basis: RECONSTRUCTED from recorded timestamps (max of ReceivedAt and ExchangeTimestamp of the closing tick); the live publication time is not in the frozen raw rows.");
        return sb.ToString();
    }

    /// <summary>Bar-by-bar parity of replayed futures depth5 columns against the persisted production sidecar (audit export <c>adaptive_futures_depth5_bars.csv</c>), matched by bar_seq.</summary>
    public static string CompareFuturesDepth5(string root, string auditDir, string date)
    {
        var ours = ReadCsv(Path.Combine(root, "days", date, $"nifty_{date}_futures_depth5_bars.csv"));
        var oh = ours[0].ToList();
        var theirs = ReadCsv(Path.Combine(auditDir, "adaptive_futures_depth5_bars.csv"));
        var th = theirs[0].ToList();
        var pairs = new (string Ours, string Theirs)[]
        {
            ("ofi5_net", "Ofi5"), ("ofi5_gross", "GrossOfi5"), ("ofi5_transitions", "Ofi5Transitions"), ("microdev5_event_sum", "MicroDev5EventSum"), ("tob5_event_sum", "Tob5EventSum"),
            ("bid_notional_event_sum", "BidNotionalEventSum"), ("ask_notional_event_sum", "AskNotionalEventSum"), ("depth_valid_events", "ValidDepthEvents"),
            ("microdev5_valid_events", "ValidMicroDev5Events"), ("snapshot_events", "SnapshotEvents"), ("invalid_snapshots", "InvalidSnapshots"), ("feed_gap_events", "FeedGapEvents"),
        };
        // the audit export holds several sessions: select this trade date's SessionId from the audit's own manifest (never guessed)
        var man = ReadCsv(Path.Combine(auditDir, "manifest_futures_depth5.csv"));
        var mh = man[0].ToList();
        var sessionId = man.Skip(1).Where(r => r[mh.IndexOf("TradeDate")] == date).Select(r => r[mh.IndexOf("SessionId")]).Distinct().ToList() is { Count: 1 } one
            ? one[0]
            : throw new InvalidOperationException($"manifest_futures_depth5.csv does not identify exactly one session for {date}.");
        var theirBars = theirs.Skip(1).Where(r => r[th.IndexOf("SessionId")] == sessionId).ToDictionary(r => int.Parse(r[th.IndexOf("BarSeq")], CultureInfo.InvariantCulture), r => r, EqualityComparer<int>.Default);
        var sb = new StringBuilder($"# Futures depth5: dataset v3 replay vs persisted production sidecar, {date}\n\n");
        var matchedBars = 0;
        var onlyOurs = 0;
        var cells = pairs.ToDictionary(p => p.Ours, _ => (Equal: 0, Diff: 0, BothEmpty: 0, OneEmpty: 0));
        foreach (var r in ours.Skip(1))
        {
            var seq = int.Parse(r[oh.IndexOf("bar_seq")], CultureInfo.InvariantCulture);
            if (!theirBars.TryGetValue(seq, out var t))
            {
                onlyOurs++;
                continue;
            }

            matchedBars++;
            foreach (var (o, p) in pairs)
            {
                var a = r[oh.IndexOf(o)];
                var b = t[th.IndexOf(p)];
                var c = cells[o];
                if (a.Length == 0 && b.Length == 0) c.BothEmpty++;
                else if (a.Length == 0 || b.Length == 0) c.OneEmpty++;
                else if (Math.Abs(double.Parse(a, CultureInfo.InvariantCulture) - double.Parse(b, CultureInfo.InvariantCulture)) <= 1e-6 * Math.Max(1d, Math.Abs(double.Parse(b, CultureInfo.InvariantCulture)))) c.Equal++;
                else c.Diff++;
                cells[o] = c;
            }
        }

        sb.AppendLine($"Bars in v3: {ours.Count - 1}; persisted bars: {theirBars.Count}; matched by bar_seq: {matchedBars}; only in v3: {onlyOurs}; only persisted: {theirBars.Count - matchedBars}.\n");
        sb.AppendLine("| Column (v3 = persisted) | Equal | Different | Both empty | One empty |\n|---|---|---|---|---|");
        foreach (var (o, p) in pairs)
        {
            var c = cells[o];
            sb.AppendLine($"| {o} = {p} | {c.Equal} | {c.Diff} | {c.BothEmpty} | {c.OneEmpty} |");
        }

        sb.AppendLine("\nDifferences are listed, never resolved by this report: investigate each before proceeding (persisted rows exist only where the live service attested them; the replay uses frozen raw rows).");
        return sb.ToString();
    }

    static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    /// <summary>Minimal RFC 4180 reader (quoted fields, doubled quotes, embedded commas and newlines).</summary>
    public static List<string[]> ReadCsv(string path)
    {
        var rows = new List<string[]>();
        var field = new StringBuilder();
        var row = new List<string>();
        var quoted = false;
        var text = File.ReadAllText(path);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else field.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\n' || ch == '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                if (row.Count > 1 || row[0].Length > 0) rows.Add(row.ToArray());
                row = [];
            }
            else field.Append(ch);
        }

        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }
}
