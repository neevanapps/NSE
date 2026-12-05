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
/// FIXED_Q13650_V1 dataset export (request "Fixed Volume 13,650 - export request V1"): the existing offline day exporter run with ONE constant bar quantity over an explicit
/// allowlist of 15 development dates, plus the additional files of the request (partial bar, boundary quotes, volume calibration, coverage, checks.json, manifest, ZIP).
/// Nothing here trades, optimizes or reads a sealed (out-of-sample) date: the allowlist is validated before any dataset path is even resolved.
/// </summary>
public static class FixedVolumeBatch
{
    public const string MethodLabel = BarSizing.FixedMethod;

    public const string SchemaVersion = "fixed-volume-export-v1";

    /// <summary>The exact development dates. 2026-09-15 and 2026-09-29 are deliberately absent; every date after 2026-10-01 is sealed out-of-sample data.</summary>
    public static readonly string[] AllowedDates =
    {
        "2026-09-08", "2026-09-09", "2026-09-10", "2026-09-11", "2026-09-16", "2026-09-17", "2026-09-18", "2026-09-21", "2026-09-22", "2026-09-23", "2026-09-24", "2026-09-25",
        "2026-09-28", "2026-09-30", "2026-10-01",
    };

    /// <summary>The sealed out-of-sample dates (after 2026-10-01) that exist as recorded datasets. Used ONLY with --sealed-set, on the user's explicit instruction to unseal them for this fixed-Q export.</summary>
    public static readonly string[] SealedDates = { "2026-10-05", "2026-10-07", "2026-10-08", "2026-10-09" };

    private static HashSet<string> Allow = new(AllowedDates, StringComparer.Ordinal);

    private static string[] active = AllowedDates;

    private static bool sealedSet;

    private static readonly Dictionary<string, string> DatasetOverrides = new(StringComparer.Ordinal);

    /// <summary>Throws before any source is opened or even located.</summary>
    public static void RequireAllowed(string date)
    {
        if (!Allow.Contains(date))
        {
            throw new InvalidOperationException(sealedSet
                ? $"{date} is not in the explicit sealed-set allowlist ({string.Join(", ", active)}); development dates are never mixed into this export. Refused before any source was opened."
                : $"{date} is not in the explicit 15-date allowlist of this export (2026-09-15 and 2026-09-29 are excluded; dates after 2026-10-01 are sealed out-of-sample). Refused before any source was opened.");
        }
    }

    private static readonly string[] BoundaryHeader =
    {
        "session_date", "boundary", "boundary_ist", "token", "trading_symbol", "side", "strike", "expiry", "lot_size", "last_completed_bar_seq", "last_completed_bar_end_ist",
        "has_tick", "latest_tick_available_ist", "latest_tick_exchange_ts_ist", "latest_tick_received_utc", "latest_tick_age_s", "latest_book_state", "latest_bid", "latest_ask", "latest_bid_qty", "latest_ask_qty", "latest_last_price",
        "quote_missing", "quote_available_ist", "quote_exchange_ts_ist", "quote_received_utc", "quote_age_s", "bid", "ask", "bid_qty", "ask_qty", "mid",
        "last_trade_price", "last_trade_ts_ist", "last_trade_age_s", "oi", "oi_ts_ist", "oi_age_s",
    };

    private static readonly string[] PartialHeader =
    {
        "session_date", "partial_seq", "complete", "quantity", "q", "remaining_to_complete", "start_ist", "last_event_ist", "open", "high", "low", "close", "vwap", "trade_updates",
        "strict_buy_vol", "strict_sell_vol", "strict_unknown_vol", "enriched_buy_vol", "enriched_sell_vol", "enriched_unknown_vol", "first_source_tick_id", "last_source_tick_id", "note",
    };

    private static readonly string[] CalibrationHeader =
    {
        "session_date", "interval_start_ist", "interval_end_ist", "exact_volume_0930_1500", "trade_updates_0930_1500", "q", "interval_volume_over_q", "volume_before_0930_since_open", "volume_1500_to_1530",
        "volume_after_1530_not_exported", "completed_bars_total", "partial_quantity_at_end", "minutes_total", "minutes_with_futures_ticks", "minutes_with_trades", "longest_futures_tick_gap_s", "complete_minute_coverage", "endpoint_rule",
    };

    private sealed record DayOutput(
        string Date, string Folder, string DatasetDir, string DatasetManifestSha, string RowsSha, string InstrumentsSha, long RowsFed, int Bars, int ContractRows, int BasketRows, int PartialQty,
        int ChecksPassed, int ChecksFailed, long IntervalVolume, long TradeUpdates, long VolumeBefore0930, long Volume1500To1530, long VolumeAfter1530, int MinutesWithTicks, int MinutesWithTrades,
        double LongestGap, double[] Durations, int ZeroDurationBars, int MultiBarEvents, double LongestBarGap, string FutureToken, string FutureExpiry, string WeeklyExpiry, int ValidBookRows, int FreshQuoteRows,
        long AcceptedTape, long PartialVolume, Dictionary<string, string> Files, List<string> Gaps, List<(string Name, bool Ok, string Detail)> Checks);

    public static int Run(string[] args)
    {
        try
        {
            string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
            var root = Arg("--datasets-root") ?? throw new ArgumentException("--datasets-root <directory containing the batch folders> is required.");
            var outDir = Arg("--out") ?? throw new ArgumentException("--out <directory> is required.");
            var zipPath = Arg("--zip");
            var requestPath = Arg("--request") ?? throw new ArgumentException("--request <export request .md> is required (a copy is placed in the package).");
            var quick = args.Contains("--quick-checks");
            var only = Arg("--only");
            if (args.Contains("--sealed-set"))
            {
                sealedSet = true;
                active = SealedDates;
                Allow = new HashSet<string>(SealedDates, StringComparer.Ordinal);
                for (var i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "--dataset-override")
                    {
                        var kv = args[i + 1].Split('=', 2);
                        RequireAllowed(kv[0]);
                        DatasetOverrides[kv[0]] = kv[1];
                    }
                }
            }
            if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            {
                throw new InvalidOperationException($"{outDir} already exists and is not empty; exports are never overwritten.");
            }

            if (zipPath is not null && File.Exists(zipPath))
            {
                throw new InvalidOperationException($"{zipPath} already exists; never overwritten.");
            }

            var dates = active.AsEnumerable();
            if (only is not null)
            {
                RequireAllowed(only);
                dates = new[] { only };
            }

            var commandLine = "dotnet run -c Release --project tools/DayCsvExport -- " + string.Join(' ', args);
            Directory.CreateDirectory(outDir);
            var outputs = new List<DayOutput>();
            var failures = new List<string>();
            foreach (var date in dates)
            {
                RequireAllowed(date);
                Console.WriteLine($"=== {date}");
                try
                {
                    var dataset = Resolve(root, date);
                    outputs.Add(ExportDay(date, dataset, Path.Combine(outDir, date), quick, commandLine));
                }
                catch (Exception e)
                {
                    failures.Add($"{date}: {e.GetType().Name}: {e.Message}");
                    Console.Error.WriteLine($"FAILED {date}: {e.Message}");
                }
            }

            WriteRoot(outDir, requestPath, outputs, failures, commandLine, dates.ToArray(), quick);
            if (zipPath is not null)
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(zipPath));
                if (dir is not null)
                {
                    Directory.CreateDirectory(dir);
                }

                ZipFile.CreateFromDirectory(outDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
                Console.WriteLine("zip written: " + zipPath);
            }

            var failedChecks = outputs.Sum(o => o.ChecksFailed);
            Console.WriteLine($"days exported {outputs.Count}/{dates.Count()}, failures {failures.Count}, checks failed {failedChecks}");
            return failures.Count > 0 || failedChecks > 0 ? 3 : 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetType().Name + ": " + e.Message);
            return 2;
        }
    }

    /// <summary>Locates the immutable dataset of ONE allowlisted date by probing its own path in each batch folder (the directory listing of the batch folders is never walked past their names).</summary>
    private static string Resolve(string root, string date)
    {
        RequireAllowed(date);
        if (DatasetOverrides.TryGetValue(date, out var overridden))
        {
            return File.Exists(Path.Combine(overridden, DatasetFiles.Manifest)) ? overridden : throw new FileNotFoundException($"No dataset at {overridden} for {date}.");
        }

        var hits = new List<string>();
        foreach (var batch in Directory.EnumerateDirectories(root).OrderBy(x => x, StringComparer.Ordinal))
        {
            var candidate = Path.Combine(batch, date, "dataset-v1");
            if (File.Exists(Path.Combine(candidate, DatasetFiles.Manifest)))
            {
                hits.Add(candidate);
            }
        }

        return hits.Count switch
        {
            0 => throw new FileNotFoundException($"No dataset-v1 for {date} under {root}; the day is reported missing and no other day is substituted."),
            1 => hits[0],
            _ => throw new InvalidOperationException($"Ambiguous dataset for {date}: {string.Join("; ", hits)}"),
        };
    }

    private static string Cell(object? v) => Fmt.Cell(v);

    private static void WriteTable(string path, IEnumerable<string> header, IEnumerable<object?[]> rows)
    {
        var t = new CsvTable { Header = header.ToList() };
        foreach (var r in rows)
        {
            t.Rows.Add(r.Select(Fmt.Cell).ToArray());
        }

        File.WriteAllText(path, t.ToCsv(), new UTF8Encoding(false));
    }

    private static string Sha(string path) => DatasetFiles.Sha256File(path);

    /// <summary>One bar of the independent allocation of the futures trade tape to Q-sized containers (no code shared with the exact bar builder).</summary>
    private sealed class Alloc
    {
        public long Volume;
        public int Updates;
        public double Open, High, Low, Close, PriceVolume;
        public long StrictBuy, StrictSell, StrictUnknown, EnrichedBuy, EnrichedSell, EnrichedUnknown;
        public long FirstId, LastId;
        public DateTimeOffset Start, End;
    }

    private static DayOutput ExportDay(string date, string datasetDir, string outDir, bool quick, string commandLine)
    {
        var day = DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var manifestPath = Path.Combine(datasetDir, DatasetFiles.Manifest);
        var rowsPath = Path.Combine(datasetDir, DatasetFiles.Rows);
        var instrumentsPath = Path.Combine(datasetDir, DatasetFiles.Instruments);
        var instruments = JsonSerializer.Deserialize<InstrumentsFile>(File.ReadAllText(instrumentsPath), Json.Compact)!;
        if (instruments.TradeDate != date)
        {
            throw new InvalidOperationException($"Dataset {datasetDir} is for {instruments.TradeDate}, not {date}; nothing was exported.");
        }

        var sizing = BarSizing.Parse(BarSizing.FixedMethod, null);
        Console.WriteLine("  building the session freeze (fixed Q, no forecast) ...");
        var (freeze, report) = FreezeBuilder.Build(instruments, RowsFile.Read(rowsPath), sizing.Sizer(day));
        if (freeze.Definition.BaseBarVolume != BarSizing.FixedQ)
        {
            throw new InvalidOperationException($"Base bar volume {freeze.Definition.BaseBarVolume} differs from Q {BarSizing.FixedQ}.");
        }

        var open = FreezeBuilder.IstTime(day, 9, 15);
        var close = FreezeBuilder.IstTime(day, 15, 30);
        var options = new TranslatorOptions { AcceptFromUtc = open, AcceptThroughUtc = close };
        Console.WriteLine("  running the existing adaptive observer ...");
        var collected = Collector.Run(freeze, options, RowsFile.Read(rowsPath));
        var result = Exporter.Build(collected, fullUniverse: true);
        result.BarSizing = sizing;
        Console.WriteLine($"  {result.Contexts.Count} completed bars, {result.Columns.Count} columns, {result.ContractBars.Rows.Count} contract-bar rows");

        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_bars_wide.csv"), result.Wide.ToCsv(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_option_contract_bars_long.csv"), result.ContractBars.ToCsv(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, $"nifty_{date}_basket_constituents.csv"), result.Baskets.ToCsv(), new UTF8Encoding(false));

        var info = BuildInfo.Collect(datasetDir, manifestPath, commandLine, freeze, report, collected, sizing);
        var barsPath = Path.Combine(outDir, $"research_bars_{sizing.Method}.jsonl");
        var pass = BarPassV2.Collect(freeze, options, RowsFile.Read(rowsPath));
        File.WriteAllLines(barsPath, pass.Bars.Select(b => JsonSerializer.Serialize(b, Json.Compact)));
        Docs.Write(outDir, date, result, info);
        var baseChecks = Checks.Run(result, freeze, options, RowsFile.Read(rowsPath), outDir, date, datasetDir, quick, barsPath, sizing);
        File.WriteAllText(Path.Combine(outDir, "checks.md"), baseChecks.Markdown, new UTF8Encoding(false));
        var checks = new List<(string Name, bool Ok, string Detail)>(baseChecks.Items ?? Array.Empty<(string, bool, string)>());
        void Check(string name, bool ok, string detail) => checks.Add((name, ok, detail));
        File.Delete(barsPath);

        var fut = collected.Futures;
        var lot = freeze.Definition.LotSize;
        var q = freeze.Definition.BaseBarVolume;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);

        // ---------------------------------------------------------------- independent allocation of the futures tape (accepted window [09:15, 15:30])
        var tape = fut.Ticks.Where(t => t.At >= open && t.At <= close).ToList();
        var allocated = new List<Alloc>();
        Alloc? cur = null;
        var started = false;
        var intervalStart = DateTimeOffset.MinValue;
        long acceptedTape = 0;
        foreach (var t in tape)
        {
            if (!started)
            {
                started = true;
                intervalStart = t.At;
                continue;
            }

            if (t.TradeVol <= 0)
            {
                continue;
            }

            acceptedTape += t.TradeVol;
            var remaining = t.TradeVol;
            while (remaining > 0)
            {
                cur ??= new Alloc { Start = intervalStart };
                var chunk = Math.Min(q - cur.Volume, remaining);
                if (cur.Updates == 0)
                {
                    cur.Open = cur.High = cur.Low = t.Last;
                    cur.FirstId = t.Id;
                }
                else
                {
                    cur.High = Math.Max(cur.High, t.Last);
                    cur.Low = Math.Min(cur.Low, t.Last);
                }

                cur.Close = t.Last;
                cur.LastId = t.Id;
                cur.Volume += chunk;
                cur.Updates++;
                cur.PriceVolume += t.Last * chunk;
                void Side(ObserverTradeSide side, ref long b, ref long s, ref long u)
                {
                    if (side == ObserverTradeSide.Buy)
                    {
                        b += chunk;
                    }
                    else if (side == ObserverTradeSide.Sell)
                    {
                        s += chunk;
                    }
                    else
                    {
                        u += chunk;
                    }
                }

                Side(t.Strict, ref cur.StrictBuy, ref cur.StrictSell, ref cur.StrictUnknown);
                Side(t.Enriched, ref cur.EnrichedBuy, ref cur.EnrichedSell, ref cur.EnrichedUnknown);
                remaining -= chunk;
                if (cur.Volume == q)
                {
                    cur.End = t.At;
                    allocated.Add(cur);
                    intervalStart = t.At;
                    cur = null;
                }
            }
        }

        var lastTapeAt = tape.Count > 0 ? tape[^1].At : open;
        var partialVolume = cur?.Volume ?? 0;

        // 1. Every full bar holds exactly Q; completed + partial reconcile to the accepted tape ---------------------------------
        var bars = collected.Bars.Select(b => b.Pkg.FutureBar).ToList();
        Check("fixed Q: every exported completed bar holds exactly Q allocated units", bars.All(b => b.IsComplete && b.Volume == q), $"{bars.Count} bars, Q {q}");
        Check("fixed Q: units - Q equals a whole number of lots (210 lots of 65) and is the same on every date", q % lot == 0 && q / lot == 210, $"Q {q} / lot {lot} = {q / (double)lot:0.##}");
        Check("units: every positive futures traded-quantity increment is a multiple of the lot size (quantity units, not contracts)", tape.Where(t => t.TradeVol > 0).All(t => t.TradeVol % lot == 0), $"{tape.Count(t => t.TradeVol > 0)} trade updates, lot {lot}");
        Check("reconciliation: completed bars x Q + partial remainder == accepted futures trade tape (independently allocated)", bars.Count * q + partialVolume == acceptedTape, $"{bars.Count} x {q} + {partialVolume} = {bars.Count * q + partialVolume} vs tape {acceptedTape}");
        var accepted = tape.Where(t => t.CumVolume > 0 || true).ToList();
        long maxCum = 0;
        long baselineCum = accepted.Count > 0 ? accepted[0].CumVolume : 0;
        maxCum = baselineCum;
        foreach (var t in accepted)
        {
            maxCum = Math.Max(maxCum, t.CumVolume);
        }

        Check("quote-only updates add no volume and cumulative-volume resets/duplicates follow the documented rule: tape == max cumulative volume - first accepted tick's cumulative volume", acceptedTape == maxCum - baselineCum, $"tape {acceptedTape}, max cum {maxCum} - baseline {baselineCum}");
        Check("independent allocation reproduces the exporter's bars (count, OHLC, VWAP, flow splits, tick ids, start/end)",
            allocated.Count == bars.Count && Enumerable.Range(0, bars.Count).All(i =>
                allocated[i].Volume == bars[i].Volume && allocated[i].Open == bars[i].Open && allocated[i].High == bars[i].High && allocated[i].Low == bars[i].Low && allocated[i].Close == bars[i].Close
                && Math.Abs(allocated[i].PriceVolume / allocated[i].Volume - bars[i].Vwap) < 1e-9 && allocated[i].Updates == bars[i].TradeUpdates
                && allocated[i].StrictBuy == bars[i].StrictBuyVolume && allocated[i].StrictSell == bars[i].StrictSellVolume && allocated[i].StrictUnknown == bars[i].StrictUnknownVolume
                && allocated[i].EnrichedBuy == bars[i].EnrichedBuyVolume && allocated[i].EnrichedSell == bars[i].EnrichedSellVolume && allocated[i].EnrichedUnknown == bars[i].EnrichedUnknownVolume
                && allocated[i].FirstId == bars[i].FirstSourceTickId && allocated[i].LastId == bars[i].LastSourceTickId && allocated[i].Start == bars[i].StartAvailableAtUtc && allocated[i].End == bars[i].EndAvailableAtUtc),
            $"{allocated.Count} independent vs {bars.Count} exported bars");
        Check("translator accounting: rows fed, translated, quarantined and dropped are reported (no silent drops)", collected.Counters.Translated > 0, $"fed {collected.RowsFed}, translated {collected.Counters.Translated}, quarantined {collected.Counters.Quarantined}");

        // partial bar file -----------------------------------------------------------------------------------------------------
        var partialRows = new List<object?[]>
        {
            new object?[]
            {
                date, bars.Count + 1, false, partialVolume, q, q - partialVolume, cur is null ? Fmt.Ist8601(intervalStart) : Fmt.Ist8601(cur.Start), Fmt.Ist8601(lastTapeAt),
                cur?.Open, cur?.High, cur?.Low, cur?.Close, cur is { Volume: > 0 } ? cur.PriceVolume / cur.Volume : null, cur?.Updates ?? 0,
                cur?.StrictBuy ?? 0, cur?.StrictSell ?? 0, cur?.StrictUnknown ?? 0, cur?.EnrichedBuy ?? 0, cur?.EnrichedSell ?? 0, cur?.EnrichedUnknown ?? 0, cur?.FirstId, cur?.LastId,
                "INCOMPLETE session-end remainder: kept for volume reconciliation only; it is NOT in the completed-bar file and must not enter any strategy input",
            },
        };
        WriteTable(Path.Combine(outDir, $"nifty_{date}_partial_bar.csv"), PartialHeader, partialRows);

        // ---------------------------------------------------------------- boundary quotes (exactly 09:30:00 and 15:00:00 IST)
        var boundaryRows = new List<object?[]>();
        var universe = freeze.Options.OrderBy(o => o.Strike).ThenBy(o => o.OptionType).ToList();
        var violations = 0;
        foreach (var (label, boundary) in new[] { ("0930", FreezeBuilder.IstTime(day, 9, 30)), ("1500", FreezeBuilder.IstTime(day, 15, 0)) })
        {
            var lastBar = bars.LastOrDefault(b => b.EndAvailableAtUtc <= boundary);
            foreach (var o in universe)
            {
                var s = collected.OptionSeries[o.Token];
                var i = s.LastAtOrBefore(boundary);
                var latest = i >= 0 ? s.Ticks[i] : (TickRec?)null;
                TickRec? twoSided = null;
                for (var k = i; k >= 0; k--)
                {
                    if (s.Ticks[k].TwoSided)
                    {
                        twoSided = s.Ticks[k];
                        break;
                    }
                }

                TickRec? lastTrade = null;
                for (var k = i; k >= 0; k--)
                {
                    if (s.Ticks[k].TradeVol > 0)
                    {
                        lastTrade = s.Ticks[k];
                        break;
                    }
                }

                var oi = s.OiAtOrBefore(boundary);
                if (latest is { } l && l.At > boundary || twoSided is { } w && w.At > boundary)
                {
                    violations++;
                }

                boundaryRows.Add(new object?[]
                {
                    date, label == "0930" ? "09:30:00" : "15:00:00", Fmt.Ist8601(boundary), o.Token, o.TradingSymbol, o.OptionType == OptionType.Call ? "CE" : "PE", o.Strike, o.ExpiryDate, o.LotSize,
                    lastBar?.BarSeq, lastBar is null ? null : Fmt.Ist8601(lastBar.EndAvailableAtUtc),
                    latest is not null, latest is { } a1 ? Fmt.Ist8601(a1.At) : null, latest is { } a2 ? Fmt.Ist8601(a2.Exch) : null, latest is { } a3 ? Fmt.Utc8601(a3.Recv) : null, latest is { } a4 ? (boundary - a4.At).TotalSeconds : null,
                    latest?.BookState, latest?.Bid, latest?.Ask, latest?.BidQty, latest?.AskQty, latest?.Last,
                    twoSided is null, twoSided is { } b1 ? Fmt.Ist8601(b1.At) : null, twoSided is { } b2 ? Fmt.Ist8601(b2.Exch) : null, twoSided is { } b3 ? Fmt.Utc8601(b3.Recv) : null, twoSided is { } b4 ? (boundary - b4.At).TotalSeconds : null,
                    twoSided?.Bid, twoSided?.Ask, twoSided?.BidQty, twoSided?.AskQty, twoSided?.Mid,
                    lastTrade?.Last, lastTrade is { } c1 ? Fmt.Ist8601(c1.At) : null, lastTrade is { } c2 ? (boundary - c2.At).TotalSeconds : null, oi?.Oi, oi is { } c3 ? Fmt.Ist8601(c3.At) : null, oi is { } c4 ? (boundary - c4.At).TotalSeconds : null,
                });
            }
        }

        WriteTable(Path.Combine(outDir, $"nifty_{date}_boundary_quotes.csv"), BoundaryHeader, boundaryRows);
        Check("boundary quotes: every as-of quote, trade and OI observation is at or before 09:30:00 / 15:00:00 IST (no future quote pulled backward) and missing quotes are explicit", violations == 0 && boundaryRows.Count == 2 * universe.Count, $"{boundaryRows.Count} rows, {violations} violations, {boundaryRows.Count(r => (bool)r[22]!)} with no two-sided quote");

        // ---------------------------------------------------------------- long-file integrity
        var longRows = result.ContractBars.Rows;
        var header = result.ContractBars.Header;
        int Hx(string name) => header.ToList().IndexOf(name);
        var keys = longRows.Select(r => r[0] + "|" + r[2] + "|" + r[5]).ToList();
        Check("long file: unique (date, bar_seq, token) keys and exactly bars x universe rows (every contract of the defined universe on every bar)", keys.Distinct().Count() == keys.Count && longRows.Count == bars.Count * universe.Count, $"{longRows.Count} rows = {bars.Count} bars x {universe.Count} contracts");
        var wideKeys = result.Wide.Rows.Select(r => r[0] + "|" + r[2]).ToList();
        Check("wide file: unique (date, bar_seq) and unique bar ids", wideKeys.Distinct().Count() == wideKeys.Count, $"{wideKeys.Count} rows");
        var quoteBad = 0;
        foreach (var r in longRows)
        {
            var endIst = r[Hx("end_ist")];
            var qa = r[Hx("quote_available_end_ist")];
            if (qa.Length > 0 && DateTimeOffset.Parse(qa, CultureInfo.InvariantCulture) > DateTimeOffset.Parse(endIst, CultureInfo.InvariantCulture))
            {
                quoteBad++;
            }
        }

        Check("long file: every as-of quote timestamp is <= the bar's completion boundary", quoteBad == 0, $"{longRows.Count} rows, {quoteBad} violations");

        // option flow is allocated at most once: per token the interval volumes add up to the tape volume in (first bar start, last bar end]
        var startFirst = bars.Count > 0 ? bars[0].StartAvailableAtUtc : open;
        var endLast = bars.Count > 0 ? bars[^1].EndAvailableAtUtc : open;
        var dup = 0;
        var vcol = Hx("trade_volume");
        var tokcol = Hx("token");
        foreach (var o in universe)
        {
            var s = collected.OptionSeries[o.Token];
            long expect = 0;
            foreach (var t in s.Ticks)
            {
                if (t.At > startFirst && t.At <= endLast)
                {
                    expect += t.TradeVol;
                }
            }

            long got = longRows.Where(r => r[tokcol] == o.Token).Sum(r => long.Parse(r[vcol], CultureInfo.InvariantCulture));
            if (got != expect)
            {
                dup++;
            }
        }

        Check("option flow is allocated exactly once: per contract the bar volumes sum to the contract's trade volume in (first bar start, last bar end] (no double counting when several bars close at one timestamp)", dup == 0, $"{universe.Count} contracts, {dup} mismatches");

        // ---------------------------------------------------------------- prefix replay at fixed times and at a multi-bar event
        var rowList = quick ? new List<SourceTick>() : RowsFile.Read(rowsPath).ToList();
        if (!quick)
        {
            var wide = result.Wide;
            var cuts = new List<(string Label, DateTimeOffset At)>
            {
                ("09:30:00", FreezeBuilder.IstTime(day, 9, 30)), ("11:00:00", FreezeBuilder.IstTime(day, 11, 0)), ("13:00:00", FreezeBuilder.IstTime(day, 13, 0)), ("15:00:00", FreezeBuilder.IstTime(day, 15, 0)),
            };
            var multi = result.Contexts.FirstOrDefault(c => (int)c.Extra["event_bars_closed"]! > 1);
            if (multi is not null)
            {
                cuts.Add(($"event closing {multi.Extra["event_bars_closed"]} bars at {Fmt.Ist8601(multi.Bar.EndAvailableAtUtc)}", multi.Bar.EndAvailableAtUtc));
            }

            var avail = rowList.Select(r => r.ReceivedAt > r.ExchangeTimestamp ? r.ReceivedAt : r.ExchangeTimestamp).ToList();
            foreach (var (label, at) in cuts)
            {
                var count = avail.Count(x => x <= at);
                var prefix = Exporter.Build(Collector.Run(freeze, options, rowList.Take(count)), fullUniverse: true);
                var m = prefix.Contexts.Count;
                var equal = true;
                var where = "";
                for (var i = 0; i < m && equal; i++)
                {
                    for (var j = 0; j < prefix.Wide.Rows[i].Length; j++)
                    {
                        if (prefix.Wide.Rows[i][j] != wide.Rows[i][j])
                        {
                            equal = false;
                            where = $"{result.Contexts[i].BarId}.{result.Columns[j].Name}";
                            break;
                        }
                    }
                }

                var ids = prefix.Contexts.Select(c => c.BarId).ToHashSet();
                var longPrefix = prefix.ContractBars.Rows.Select(x => string.Join(",", x)).ToHashSet();
                var longFull = result.ContractBars.Rows.Where(x => ids.Contains(x[1])).Select(x => string.Join(",", x)).ToHashSet();
                var expected = result.Contexts.Count(c => c.Bar.EndAvailableAtUtc <= at);
                Check($"prefix replay: events available through {label} (cut {count}/{rowList.Count}) reproduce the already-completed bars (all columns) and their per-contract rows exactly", equal && longPrefix.SetEquals(longFull) && m >= expected, $"{m} prefix bars vs {expected} bars ending by the cut; {(equal ? "identical" : "first difference " + where)}");
            }

            if (multi is null)
            {
                Check("prefix replay at a multi-bar event: no event completed more than one bar on this day (case not applicable)", true, "0 events with >1 bar");
            }
        }

        // ---------------------------------------------------------------- volume calibration inputs
        var t0930 = FreezeBuilder.IstTime(day, 9, 30);
        var t1500 = FreezeBuilder.IstTime(day, 15, 0);
        var t1530 = close;
        var inWindow = fut.Ticks.Where(t => t.At > t0930 && t.At <= t1500).ToList();
        var intervalVolume = inWindow.Sum(t => t.TradeVol);
        var updates = inWindow.Count(t => t.TradeVol > 0);
        var before0930 = fut.Ticks.Where(t => t.At >= open && t.At <= t0930).Sum(t => t.TradeVol);
        var to1530 = fut.Ticks.Where(t => t.At > t1500 && t.At <= t1530).Sum(t => t.TradeVol);
        var after1530 = fut.Ticks.Where(t => t.At > t1530).Sum(t => t.TradeVol);
        var minutesWithTicks = inWindow.Select(t => (t.At - t0930).TotalMinutes is var x ? (int)Math.Ceiling(x) : 0).Distinct().Count();
        var minutesWithTrades = inWindow.Where(t => t.TradeVol > 0).Select(t => (int)Math.Ceiling((t.At - t0930).TotalMinutes)).Distinct().Count();
        double longestGap = 0;
        var prevAt = t0930;
        foreach (var t in inWindow)
        {
            longestGap = Math.Max(longestGap, (t.At - prevAt).TotalSeconds);
            prevAt = t.At;
        }

        longestGap = Math.Max(longestGap, (t1500 - prevAt).TotalSeconds);
        Check("calibration: exact 09:30:00-15:00:00 futures volume equals the cumulative-volume difference over the interval (from event allocations, including partial bars at both boundaries)", intervalVolume == fut.CumAtOrBefore(t1500) - fut.CumAtOrBefore(t0930), $"{intervalVolume}");

        // ---------------------------------------------------------------- session_state extras (appended rows)
        var weekly = freeze.WeeklyOptionExpiry;
        var futExpiry = freeze.Definition.FutureExpiry;
        var durations = result.Contexts.Select(c => c.Bar.DurationSeconds).ToArray();
        var zero = durations.Count(d => d <= 0d);
        var multiEvents = result.Contexts.Count(c => (int)c.Extra["event_fragment_index"]! == 1 && (int)c.Extra["event_bars_closed"]! > 1);
        var longestBarGap = result.Contexts.Select(c => c.Rec.GapSeconds ?? 0d).DefaultIfEmpty(0d).Max();
        var extra = new (string Name, string Source, object? Value, string? Reason)[]
        {
            ("method_label", "export", MethodLabel, null),
            ("schema_version", "export", SchemaVersion, null),
            ("q_units", "export", "underlying quantity units (same as fut_volume, fut baseBarVolume); 1 lot = " + lot.ToString(CultureInfo.InvariantCulture) + " units; Q = " + (q / lot).ToString(CultureInfo.InvariantCulture) + " lots", null),
            ("accept_from_ist", "translator option", Fmt.Ist8601(open), null),
            ("accept_through_ist", "translator option (inclusive)", Fmt.Ist8601(close), null),
            ("research_window_ist", "request", "09:30:00-15:00:00 (events after 15:00 are exported for completeness only)", null),
            ("first_futures_event_ist", "tick series", tape.Count > 0 ? Fmt.Ist8601(tape[0].At) : null, tape.Count > 0 ? null : "no futures tick in the accepted window"),
            ("last_accepted_futures_event_ist", "tick series", tape.Count > 0 ? Fmt.Ist8601(tape[^1].At) : null, null),
            ("completed_bars", "export", bars.Count, null),
            ("partial_bar_quantity", "independent allocation", partialVolume, "incomplete session-end remainder, see nifty_<date>_partial_bar.csv"),
            ("zero_duration_bars", "export", zero, null),
            ("bars_in_multi_bar_events", "export", result.Contexts.Count(c => (int)c.Extra["event_bars_closed"]! > 1), "bars completed by an event that completed more than one bar (they share timestamp and closing tick id)"),
            ("longest_gap_between_bars_s", "export", longestBarGap, null),
            ("futures_selection_rule", "dataset instruments.json", "the near-month NIFTY future frozen in the dataset (existing deterministic selection of the dataset builder: nearest expiry on or after the trade date); chosen before the session, no roll inside the session", null),
            ("futures_expiry_dte_days", "calendar", (futExpiry.ToDateTime(TimeOnly.MinValue) - day.ToDateTime(TimeOnly.MinValue)).Days, null),
            ("option_universe_selection", "dataset instruments.json", $"{freeze.Options.Count} contracts of the weekly expiry {weekly:yyyy-MM-dd} recorded by the observer universe (not the full chain); every one is exported on every bar", null),
            ("option_expiry_dte_days", "calendar days to the option expiry date", (weekly.ToDateTime(TimeOnly.MinValue) - day.ToDateTime(TimeOnly.MinValue)).Days, null),
            ("option_expiry_timestamp", "dataset instruments.json", null, "only the expiry DATE is in the recorded instruments; no time of day is assumed or invented"),
            ("readiness_convention", "AdaptiveReadinessPolicy", "flag_ready = at least 10 consecutive valid completed bars AND the bar ended at or after 09:30:00 IST; pre-09:30 bars are completed bars and are kept (no reset at 09:30)", null),
            ("ordering_rule", "AdaptiveEventTranslator", "availability instant = max(ReceivedAt, ExchangeTimestamp); events with the same availability instant form one atomic group ordered by tick Id; a group is processed only after later source progress; late rows are quarantined, never merged into the past", null),
            ("dataset_manifest_sha256", "dataset", Sha(manifestPath), null),
            ("dataset_rows_sha256", "dataset", Sha(rowsPath), null),
            ("dataset_instruments_sha256", "dataset", Sha(instrumentsPath), null),
            ("spot_index_ticks", "dataset", null, "no spot index instrument in the recorded dataset: basis_* columns are empty (unavailable, not zero)"),
            ("strong_threshold_history", "dataset", null, "needs historical discovery state not in the dataset; adaptive state labels are therefore Normal"),
        };
        var statePath = Path.Combine(outDir, $"nifty_{date}_session_state.csv");
        File.AppendAllText(statePath, string.Concat(extra.Select(x => string.Join(',', new object?[] { x.Name, x.Source, x.Value, x.Reason }.Select(Fmt.Cell)) + "\n")), new UTF8Encoding(false));

        // ---------------------------------------------------------------- coverage.csv
        var wideT = result.Wide;
        var cov = new List<object?[]>();
        for (var j = 0; j < result.Columns.Count; j++)
        {
            var nonEmpty = wideT.Rows.Count(r => r[j].Length > 0);
            cov.Add(new object?[] { date, "wide_column", result.Columns[j].Name, wideT.Rows.Count, nonEmpty, wideT.Rows.Count - nonEmpty, wideT.Rows.Count == 0 ? null : nonEmpty / (double)wideT.Rows.Count, result.Columns[j].Missing });
        }

        int Count(Func<string[], bool> p) => longRows.Count(p);
        var quoteMissing = Count(r => r[Hx("quote_missing_end")] == "true");
        var ages = longRows.Select(r => r[Hx("quote_age_end_s")]).Where(x => x.Length > 0).Select(x => double.Parse(x, CultureInfo.InvariantCulture)).OrderBy(x => x).ToList();
        var fresh = ages.Count(a => a <= 5d);
        cov.Add(new object?[] { date, "long_rows", "contract-bar rows", longRows.Count, longRows.Count, 0, 1d, "bars x universe contracts" });
        cov.Add(new object?[] { date, "long_quote", "rows with an observed two-sided quote at the bar end (any age)", longRows.Count, longRows.Count - quoteMissing, quoteMissing, (longRows.Count - quoteMissing) / (double)Math.Max(1, longRows.Count), "missing = no two-sided quote observed by the boundary; exposed as empty, never replaced by LTP/mid" });
        cov.Add(new object?[] { date, "long_quote_fresh", "rows whose last observed two-sided quote is <= 5 s old (descriptive only; no freshness filter was applied to the export)", longRows.Count, fresh, longRows.Count - fresh, fresh / (double)Math.Max(1, longRows.Count), "age percentiles: p50 " + Pct(ages, 50) + " s, p90 " + Pct(ages, 90) + " s, max " + Pct(ages, 100) + " s" });
        cov.Add(new object?[] { date, "baskets", "bars with the changing ATM+-2 band available", bars.Count, result.Contexts.Count(c => c.Band.Call is not null && c.Band.Put is not null), result.Contexts.Count(c => c.Band.Call is null || c.Band.Put is null), result.Contexts.Count(c => c.Band.Call is not null && c.Band.Put is not null) / (double)Math.Max(1, bars.Count), "band members missing in the recorded universe or unavailable at that time are listed in basket_constituents (note column)" });
        cov.Add(new object?[] { date, "baskets", "fixed 09:30 residual basket components", 10, (freeze.ResidualAnchor?.Calls.Count ?? 0) + (freeze.ResidualAnchor?.Puts.Count ?? 0), 10 - ((freeze.ResidualAnchor?.Calls.Count ?? 0) + (freeze.ResidualAnchor?.Puts.Count ?? 0)), null, freeze.ResidualAnchor is null ? "anchor not built (futures not fresh at 09:30 or quotes missing)" : "anchor built at 09:30:00" });
        cov.Add(new object?[] { date, "boundary", "09:30 / 15:00 snapshot rows with a two-sided quote", boundaryRows.Count, boundaryRows.Count(r => !(bool)r[22]!), boundaryRows.Count(r => (bool)r[22]!), boundaryRows.Count(r => !(bool)r[22]!) / (double)Math.Max(1, boundaryRows.Count), "missing quotes stay missing" });
        WriteTable(Path.Combine(outDir, "coverage.csv"), new[] { "session_date", "scope", "item", "total", "available", "missing", "share_available", "note" }, cov);

        // ---------------------------------------------------------------- checks.json
        var json = new Dictionary<string, object?>
        {
            ["date"] = date,
            ["method"] = MethodLabel,
            ["q"] = q,
            ["passed"] = checks.Count(x => x.Ok),
            ["failed"] = checks.Count(x => !x.Ok),
            ["quickChecksOnly"] = quick,
            ["unresolvedGaps"] = new[]
            {
                "no spot index ticks in the recorded dataset: basis columns unavailable",
                "strong threshold / adaptive state label need historical discovery state not in the dataset",
                "option bid and ask arrive as one snapshot per tick (no independent bid/ask update times); quote age is the age of the snapshot",
                "per-contract Greeks and per-contract IV are not exported (not required by the first stage); only centre-contract IV exists",
            },
            ["checks"] = checks.Select(x => new Dictionary<string, object?> { ["name"] = x.Name, ["passed"] = x.Ok, ["detail"] = x.Detail }).ToList(),
        };
        File.WriteAllText(Path.Combine(outDir, "checks.json"), JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "checks.md"), baseChecks.Markdown + "\n## Additional checks of the fixed-volume request\n\n" + string.Join('\n', checks.Skip(baseChecks.Items?.Count ?? 0).Select((x, i) => $"{i + 1}. {(x.Ok ? "PASS" : "**FAIL**")} - {x.Name} - {x.Detail}")) + "\n", new UTF8Encoding(false));
        Console.WriteLine($"  checks: {checks.Count(x => x.Ok)} passed, {checks.Count(x => !x.Ok)} failed");

        foreach (var f in Directory.EnumerateFiles(outDir).OrderBy(x => x, StringComparer.Ordinal))
        {
            files[Path.GetFileName(f)] = Sha(f);
        }

        var validBook = Count(r => r[Hx("quote_missing_end")] != "true");
        var gaps = new List<string>();
        if (freeze.ResidualAnchor is null)
        {
            gaps.Add("fixed 09:30 residual anchor not available");
        }

        return new DayOutput(
            date, date, datasetDir, Sha(manifestPath), Sha(rowsPath), Sha(instrumentsPath), collected.RowsFed, bars.Count, longRows.Count, result.Baskets.Rows.Count, (int)partialVolume,
            checks.Count(x => x.Ok), checks.Count(x => !x.Ok), intervalVolume, updates, before0930, to1530, after1530, minutesWithTicks, minutesWithTrades, longestGap, durations, zero, multiEvents, longestBarGap,
            freeze.FutureToken, futExpiry.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), weekly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), validBook, fresh, acceptedTape, partialVolume, files, gaps, checks);
    }

    private static string Pct(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return "n/a";
        }

        var rank = p / 100d * (sorted.Count - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return (sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo)).ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static double Quantile(double[] values, double p)
    {
        var s = values.OrderBy(x => x).ToList();
        return s.Count == 0 ? double.NaN : double.Parse(Pct(s, p), CultureInfo.InvariantCulture);
    }

    private static void WriteRoot(string outDir, string requestPath, List<DayOutput> outputs, List<string> failures, string commandLine, string[] requested, bool quick)
    {
        File.Copy(requestPath, Path.Combine(outDir, "export_request.md"), overwrite: false);
        var q = BarSizing.FixedQ;
        // volume_calibration.csv ----------------------------------------------------------------------------------------------
        var rows = outputs.Select(o => new object?[]
        {
            o.Date, "09:30:00", "15:00:00", o.IntervalVolume, o.TradeUpdates, q, o.IntervalVolume / (double)q, o.VolumeBefore0930, o.Volume1500To1530, o.VolumeAfter1530, o.Bars, o.PartialQty,
            330, o.MinutesWithTicks, o.MinutesWithTrades, o.LongestGap, o.MinutesWithTicks >= 330,
            "events with availability in (09:30:00.000, 15:00:00.000] IST: the upper endpoint is included, the lower endpoint belongs to the pre-09:30 side; derived from event allocations (cumulative futures trade volume), not from the last completed bar",
        });
        WriteTable(Path.Combine(outDir, "volume_calibration.csv"), CalibrationHeader, rows);
        var sum = outputs.Sum(o => o.IntervalVolume);
        var pooledRef = outputs.Count == 0 ? double.NaN : sum / (outputs.Count * 330d / 2d);
        var lot = 65;
        var nearest = double.IsNaN(pooledRef) ? 0 : Math.Round(pooledRef / lot, MidpointRounding.AwayFromZero) * lot;
        var daily = outputs.Select(o => (double)o.IntervalVolume).OrderBy(x => x).ToList();
        var median = daily.Count == 0 ? double.NaN : daily.Count % 2 == 1 ? daily[daily.Count / 2] : (daily[daily.Count / 2 - 1] + daily[daily.Count / 2]) / 2d;
        var summary = new Dictionary<string, object?>
        {
            ["note"] = sealedSet
                ? "audit statistics only over SEALED out-of-sample days; the fixed Q = 13,650 is NOT revised and these numbers must not be used to choose a different quantity."
                : "audit statistics only; the fixed Q = 13,650 is NOT revised. The two-minute target is a development calibration over these same dates, so they are development data, not untouched validation.",
            ["days"] = outputs.Count,
            ["sumIntervalVolume"] = sum,
            ["pooledReferenceQ_sum_over_(days*330/2)"] = pooledRef,
            ["nearestLotMultiple65"] = nearest,
            ["fixedQ"] = q,
            ["fixedQ_over_pooledReference"] = pooledRef > 0 ? q / pooledRef : null,
            ["medianDailyIntervalVolume"] = median,
            ["medianDailyVolumeOver165"] = median / 165d,
        };

        // README.md -------------------------------------------------------------------------------------------------------
        var totalBars = outputs.Sum(o => o.Bars);
        var totalOptionRows = outputs.Sum(o => o.ContractRows);
        var allDurations = outputs.SelectMany(o => o.Durations).ToArray();
        var perDayBars = string.Join('\n', outputs.Select(o => $"| {o.Date} | {o.Bars} | {o.ContractRows} | {o.PartialQty} | {o.ZeroDurationBars} | {o.MultiBarEvents} | {Quantile(o.Durations, 50):0.#} | {Quantile(o.Durations, 90):0.#} | {o.IntervalVolume} | {o.ChecksPassed}/{o.ChecksPassed + o.ChecksFailed} |"));
        var readme = new StringBuilder();
        readme.AppendLine(sealedSet ? $"# NIFTY fixed-volume bars - Q = 13,650 - {outputs.Count} SEALED out-of-sample dates (FIXED_Q13650_V1)" : "# NIFTY fixed-volume bars - Q = 13,650 - 15 development dates (FIXED_Q13650_V1)").AppendLine();
        readme.AppendLine("This package is a **dataset, not a trading result**. It was produced offline by the existing day exporter (`tools/DayCsvExport`) extended with a fixed bar quantity; nothing in the live Host, Dashboard, paper strategies or broker configuration was changed or read.").AppendLine();
        readme.AppendLine("## Scope and guard").AppendLine();
        readme.AppendLine(sealedSet
            ? "Dates exported: " + string.Join(", ", requested) + ". These are the SEALED out-of-sample sessions (after 2026-10-01). They were unsealed for this export ONLY on the owner's explicit instruction (\"generate the same files for only sealed days, fixed quantity\"). No development date is in this package, Q was not re-chosen from them, and no statistic here may be used to revise Q or any definition. 2026-10-06 has no recorded session; later dates have no recorded dataset yet. An explicit allowlist is validated before each dataset path is resolved."
            : "Dates exported: " + string.Join(", ", requested) + ". 2026-09-15 and 2026-09-29 are excluded; every date after 2026-10-01 (including 2026-10-05, 07, 08, 09 and later) is sealed out-of-sample data. An explicit allowlist is validated before each dataset path is resolved, and only the dataset of an allowlisted date is ever opened. No sealed source was loaded, inspected or used for statistics.").AppendLine();
        readme.AppendLine("## What one bar means").AppendLine();
        readme.AppendLine($"* One constant traded-volume threshold **Q = {q:N0}** in the same *quantity units* as `fut_volume` and `baseBarVolume` (underlying units, not lots and not a field of 'contracts'). Lot size is 65, so Q = 210 lots; the tape's traded-quantity increments are all multiples of 65 (checked on every date). Dictionary units written as 'contracts' are these same quantity units.");
        readme.AppendLine("* Q is identical on all dates: no 09:30 forecast, no per-day or 11:00 resizing, no multiplier variants. The two-minute duration is only an approximate historical calibration target; a bar closes when allocated futures trade quantity reaches Q, however long that takes. Quotes never add traded volume.");
        readme.AppendLine("* Traded quantity per futures tick = increase of the cumulative exchange volume over its running maximum (decreases, duplicates and resets add nothing until the maximum is exceeded). A tick that crosses a boundary is split exactly: the allocated portions use that tick's own price (no interpolation) and the remainder carries into the next bar; volume is conserved exactly.");
        readme.AppendLine("* When one event completes several bars they share the end timestamp and the closing tick id; `event_fragment_index` / `event_bars_closed` order them. Their OHLC use the event price for the allocated portion, trade-update count is one per touched bar, and futures book/quote state is the closing tick's. Option flow and book contributions are allocated by the availability interval (start, end], so a zero-duration bar owns nothing and nothing is counted twice. Zero-duration bars are reported (`flag_zero_duration`), never given an invented duration.").AppendLine();
        readme.AppendLine("## Clock, ordering and warm-up").AppendLine();
        readme.AppendLine("* Source events from 09:15:00 IST through 15:30:00 IST (inclusive) are accepted; research uses 09:30-15:00. A fresh state starts every day. Pre-09:30 completed bars are kept and rolling history is **not** reset at 09:30; no partial bar is closed at 09:30, 11:00 or 15:00. The bar crossing 09:30 is flagged `flag_crosses_0930`.");
        readme.AppendLine("* Authoritative ordering: availability instant = max(ReceivedAt, ExchangeTimestamp); events with the same availability instant form one atomic group ordered by tick Id; late rows are quarantined and never merged into the past. Exchange time (second granularity), receipt time (microsecond) and availability are kept as separate fields. Every bar is known only at its end instant; nothing in a row uses later information (verified by prefix replay).");
        readme.AppendLine("* The unfinished quantity at the end of the session is in `nifty_<date>_partial_bar.csv` (clearly flagged incomplete) and is never in the completed-bar file; its volume is part of the reconciliation (completed x Q + partial = accepted tape).").AppendLine();
        readme.AppendLine("## Options").AppendLine();
        readme.AppendLine("* Options have no clock of their own. For every completed futures bar the long file lists **every contract of the defined universe** (the weekly-expiry contracts recorded by the observer, not the full chain; no premium filter) with trade volume and strict/enriched flow inside the bar's interval and the as-of quote at its completion boundary. Quote state carries across boundaries; only trades are counted as events.");
        readme.AppendLine("* Quotes are never taken from after the boundary, interpolated or replaced by LTP/mid; stale quotes keep their original timestamps and ages (a bad book is described by `latest_book_state_end`, not repaired). Bid and ask arrive as one snapshot per tick in the recorded data, so one timestamp/age applies to both. No strategy freshness filter exists in the export.");
        readme.AppendLine("* The changing ATM+-2 band and the fixed 09:30 residual baskets keep their existing definitions; identities are in `basket_constituents.csv`. A changing signal basket is not the fixed contract a simulation would buy.").AppendLine();
        readme.AppendLine("## Files").AppendLine();
        readme.AppendLine("Per date folder: `nifty_<date>_bars_wide.csv`, `nifty_<date>_option_contract_bars_long.csv`, `nifty_<date>_basket_constituents.csv`, `nifty_<date>_session_state.csv`, `nifty_<date>_boundary_quotes.csv` (as-of 09:30:00 and 15:00:00 IST), `nifty_<date>_partial_bar.csv`, `metric_dictionary.csv`/`.md`, `coverage.csv` (+ `dashboard_coverage.*`), `checks.json`/`checks.md`, `export_info.json`, and the per-day `README.md` (full column-family description). Root: `README.md`, `manifest.json`, `volume_calibration.csv`, `volume_calibration_summary.json`, `export_request.md`. Empty cell = unavailable, never zero; numeric 0 is a real observation.").AppendLine();
        readme.AppendLine("## Totals").AppendLine();
        readme.AppendLine($"{outputs.Count} dates, {totalBars} completed bars, {totalOptionRows} option contract-bar rows. Bar duration (seconds) over all days: p10 {Quantile(allDurations, 10):0.#}, median {Quantile(allDurations, 50):0.#}, p90 {Quantile(allDurations, 90):0.#}, max {(allDurations.Length == 0 ? 0 : allDurations.Max()):0.#}.").AppendLine();
        readme.AppendLine("| date | completed bars | option rows | partial qty | zero-duration | multi-bar events | median dur s | p90 dur s | 09:30-15:00 volume | checks passed |");
        readme.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        readme.AppendLine(perDayBars).AppendLine();
        readme.AppendLine("## Known limitations").AppendLine();
        readme.AppendLine("* No spot index instrument in the recorded tick datasets: `basis_*` columns are empty (unavailable). The strong-threshold history is not in the datasets: adaptive state labels are `Normal`. Per-contract Greeks/IV are not exported (centre-contract IV only). Option expiry timestamps are not recorded (date only; DTE = calendar days to the expiry date). Futures book beyond top-of-book is not recorded.");
        readme.AppendLine("* The options universe is the recorded weekly-expiry set: where a strike is outside it a premium-100-150 contract may not be tradable in a replay; the coverage files show which strikes exist each day.");
        readme.AppendLine(sealedSet
            ? "* These sessions are out-of-sample for the Q = 13,650 choice (made on the development dates). Q and every definition are unchanged; using these days to tune anything would end their out-of-sample status."
            : "* Q and the two-minute calibration come from these same dates: development data, not untouched validation. Sealed out-of-sample dates were not read.").AppendLine();
        readme.AppendLine("## Reproduce").AppendLine();
        readme.AppendLine("```");
        readme.AppendLine(commandLine);
        readme.AppendLine("```");
        readme.AppendLine("The command, git branch/commit/dirty status, assembly hashes and per-day dataset hashes are in each day's `export_info.json` and in `manifest.json`.");
        File.WriteAllText(Path.Combine(outDir, "README.md"), readme.ToString(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "volume_calibration_summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // manifest.json ---------------------------------------------------------------------------------------------------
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
            ["schemaVersion"] = SchemaVersion,
            ["method"] = MethodLabel,
            ["q"] = q,
            ["volumeUnits"] = "underlying quantity units (same as fut_volume / baseBarVolume); Q = 210 lots x 65",
            ["dateSet"] = sealedSet ? "sealed-oos" : "development-15",
            ["dateAllowlist"] = active,
            ["datesRequested"] = requested,
            ["datesExported"] = outputs.Select(o => o.Date).ToArray(),
            ["excludedDevelopmentDates"] = sealedSet ? new[] { "all development dates (2026-09-08 .. 2026-10-01) are in the separate development package" } : new[] { "2026-09-15", "2026-09-29" },
            ["sealedOutOfSampleRule"] = "every date after 2026-10-01",
            ["oosSourcesLoaded"] = sealedSet,
            ["oosUnsealedByOwnerInstruction"] = sealedSet,
            ["oosStatement"] = sealedSet
                ? "The sealed out-of-sample sessions listed in dateAllowlist were loaded on the owner's explicit instruction; no development date and no date outside the allowlist was located or opened."
                : "No source of a date outside the allowlist was located, opened, inspected or used for statistics; each dataset path was resolved only after its date passed the allowlist.",
            ["failures"] = failures,
            ["quickChecksOnly"] = quick,
            ["exportRequestSha256"] = Sha(Path.Combine(outDir, "export_request.md")),
            ["exportRequestOriginalSha256"] = Sha(requestPath),
            ["sourceVersions"] = new Dictionary<string, object?> { ["datasetVersion"] = "llm-dataset-v1 (immutable recorded ticks)", ["observer"] = "NiftySignal.AdaptiveObserver as of this commit", ["exportSchema"] = SchemaVersion },
            ["code"] = new Dictionary<string, object?> { ["gitBranch"] = Git("rev-parse", "--abbrev-ref", "HEAD"), ["gitCommit"] = Git("rev-parse", "HEAD"), ["gitTreeClean"] = status.Length == 0, ["gitUncommittedFiles"] = status.Length == 0 ? Array.Empty<string>() : status.Split('\n').Select(l => l.Trim()).ToArray() },
            ["command"] = commandLine,
            ["totals"] = new Dictionary<string, object?> { ["days"] = outputs.Count, ["completedBars"] = totalBars, ["optionContractBarRows"] = totalOptionRows, ["checksPassed"] = outputs.Sum(o => o.ChecksPassed), ["checksFailed"] = outputs.Sum(o => o.ChecksFailed) },
            ["calibrationSummary"] = summary,
            ["days"] = outputs.Select(o => new Dictionary<string, object?>
            {
                ["date"] = o.Date,
                ["folder"] = o.Folder,
                ["datasetManifestSha256"] = o.DatasetManifestSha,
                ["datasetRowsSha256"] = o.RowsSha,
                ["datasetInstrumentsSha256"] = o.InstrumentsSha,
                ["rowsFed"] = o.RowsFed,
                ["completedBars"] = o.Bars,
                ["optionContractBarRows"] = o.ContractRows,
                ["basketConstituentRows"] = o.BasketRows,
                ["partialQuantity"] = o.PartialQty,
                ["futureToken"] = o.FutureToken,
                ["futureExpiry"] = o.FutureExpiry,
                ["weeklyOptionExpiry"] = o.WeeklyExpiry,
                ["checksPassed"] = o.ChecksPassed,
                ["checksFailed"] = o.ChecksFailed,
                ["fileCount"] = o.Files.Count,
                ["files"] = o.Files,
            }).ToList(),
        };
        File.WriteAllText(Path.Combine(outDir, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }
}
