// Level-5 audit replay. Offline only: reads the exported CSVs, recalculates futures-depth5-v2 / options-depth5-v2 with the UNMODIFIED release assemblies (b2cfa740),
// compares with the exported rows and attestation, and evaluates the production window calculators. No database, no network.
// Usage: L5Replay <rawDir> <derivedDir>
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Enums;
using NiftySignal.Domain.ValueObjects;
using NiftySignal.Host;
using NiftySignal.MarketSummary;

var inv = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = inv;
var raw = args[0];
var outDir = args[1];
Directory.CreateDirectory(outDir);
var ist = TimeSpan.FromHours(5.5);

var sessions = Csv.Read(Path.Combine(raw, "adaptive_sessions.csv"));
var futureBars = Csv.Rows<AdaptiveFutureBarRow>(Path.Combine(raw, "adaptive_future_bars.csv"));
var atms = Csv.Rows<AdaptiveBarCloseAtmRow>(Path.Combine(raw, "adaptive_bar_close_atm.csv"));
var storedFut = Csv.Rows<AdaptiveFuturesDepth5Row>(Path.Combine(raw, "adaptive_futures_depth5_bars.csv"));
var storedOpt = Csv.Rows<AdaptiveOptionsDepth5Row>(Path.Combine(raw, "adaptive_options_depth5_bars.csv"));
var attest = Csv.Rows<AdaptiveOptionsDepth5AttestationRow>(Path.Combine(raw, "adaptive_options_depth5_attestation.csv"));

using var parity = Out("parity_summary.csv", "date,table,column,compared,mismatched,max_abs_diff");
using var mism = Out("parity_mismatches.csv", "date,table,bar,token,column,stored,replayed");
using var att = Out("attestation_check.csv", "date,bars,token_rows,stored_rows_matching_digest,replayed_rows_matching_digest,missing_digest");
using var barQ = Out("bar_quality.csv", "date,bar,instrument,token,start_ist,end_ist,duration_s,snapshots,superseded,invalid,repeats,nodepth,feedgaps,ofi_transitions,ofi_bridged,ofi_resets,ofi_state,micro_state,depth_state,usable_s,stale_s,invalid_s,superseded_s,nodepth_s,unobserved_s,last_snapshot_age_s,fresh_book_at_close,insert_lag_s");
using var rolling = Out("rolling_values.csv", "date,end_bar,end_ist,grid,window,centre,depthL5,ofi5,microdev5,ce_contracts,pe_contracts,ofi_contracts,micro_contracts,depth_events,naive_mean_depthL5");
using var rollPar = Out("rolling_parity.csv", "date,check,compared,mismatched,max_abs_diff");
using var tokenStats = Out("raw_token_stats.csv", "date,instrument,token,symbol,rows,rows_nodepth,first,identical,l1_only,deep_only,l1_and_deep," +
    string.Join(",", new[] { "bid", "ask" }.SelectMany(s => Enumerable.Range(1, 5).SelectMany(k => new[] { $"{s}{k}_empty", $"{s}{k}_zeroqty_priced", $"{s}{k}_price_chg", $"{s}{k}_qty_chg" }))) +
    ",snapshot_events,l1superseded_events,nodepth_events," + string.Join(",", Enum.GetNames<Depth5Validity>().Select(n => "validity_" + n)) +
    ",max_row_gap_s,rowgaps_over5s,max_snapshot_gap_s,snapshotgaps_over5s,latency_p50_s,latency_p99_s,latency_max_s");
using var minutes = Out("raw_minutes.csv", "date,minute_ist,all_rows,future_rows,universe_option_rows,future_snapshots,option_snapshots");
using var gaps = Out("raw_gaps.csv", "date,scope,from_ist,to_ist,gap_s");
using var meta = Out("session_replay_meta.csv", "date,session_id,bars,universe,raw_rows,first_received_ist,last_received_ist,not_before_ist,late_events_future,late_events_options,unknown_token_events,atm_changes,atm_unavailable_bars,atm_distinct,baskets_with_unresolved,zero_duration_bars,bar_gaps_in_sequence,bar_boundary_breaks,seconds");

// Only the Fixed13650 sessions carry depth5 sidecars; any other model row of the same date (e.g. an adaptive-v1 historical seed) is skipped.
foreach (var s in sessions.Where(x => x["ModelVersion"] == "adaptive-fixed13650-v1").OrderBy(x => x["TradeDate"]))
{
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var date = s["TradeDate"];
    var sid = long.Parse(s["Id"]);
    var futureToken = s["FutureToken"];
    var expiry = DateOnly.Parse(s["WeeklyOptionExpiry"], inv);
    var universe = JsonSerializer.Deserialize<List<Universe>>(s["OptionUniverseJson"])!
        .Select(o => new ObserverOptionInstrument(o.Token, o.TradingSymbol, (OptionType)o.OptionType, o.Strike, DateOnly.Parse(o.ExpiryDate, inv), o.LotSize)).ToList();
    var optionTokens = universe.Select(x => x.Token).ToHashSet(StringComparer.Ordinal);
    var bars = futureBars.Where(x => x.SessionId == sid).OrderBy(x => x.BarSeq).ToList();
    var marketOpen = new DateTimeOffset(DateOnly.Parse(date, inv).ToDateTime(new TimeOnly(9, 15)), ist).ToUniversalTime();
    var notBefore = s["ObservationStartUtc"].Length > 0 ? DateTimeOffset.Parse(s["ObservationStartUtc"], inv) : marketOpen;
    var open = marketOpen; var close = marketOpen.AddMinutes(375);

    var futFeed = new FuturesDepth5Feed();
    var optFeed = new FuturesDepth5Feed();
    var futTracker = new FuturesDepth5Tracker();
    var optTracker = new OptionsDepth5Tracker(universe);
    var lastEvent = new Dictionary<string, Depth5Observation>(StringComparer.Ordinal);
    var stats = new Dictionary<string, TokenStats>(StringComparer.Ordinal);
    var statsNorm = new AdaptiveDepthNormalizer();
    var mins = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
    long rawRows = 0; DateTimeOffset firstRec = default, maxRec = default, lastFutRec = default;

    using var source = new StreamReader(Path.Combine(raw, $"depth_ticks_{date}.csv"));
    var header = source.ReadLine()!.Split(',').Select((n, i) => (n, i)).ToDictionary(x => x.n.Trim('"'), x => x.i);
    var priceIx = new int[10]; var qtyIx = new int[10];
    for (var k = 0; k < 5; k++) { priceIx[k] = header[$"bid{k + 1}_price"]; qtyIx[k] = header[$"bid{k + 1}_qty"]; priceIx[k + 5] = header[$"ask{k + 1}_price"]; qtyIx[k + 5] = header[$"ask{k + 1}_qty"]; }
    int ixId = header["Id"], ixTok = header["Token"], ixEx = header["ExchangeTimestamp"], ixRec = header["ReceivedAt"];
    long previousId = 0; var eof = false;

    // Reads rows (Id order) until one was received after 'until'; a row's availability is never earlier than its received time.
    void ReadThrough(DateTimeOffset until)
    {
        while (!eof && (maxRec == default || maxRec <= until))
        {
            var line = source.ReadLine();
            if (line is null) { eof = true; break; }
            var v = line.Split(',');
            var id = long.Parse(v[ixId]);
            if (id <= previousId) throw new InvalidDataException("raw export is not in Id order");
            previousId = id;
            var token = v[ixTok];
            var ex = DateTimeOffset.Parse(v[ixEx], inv);
            var rec = DateTimeOffset.Parse(v[ixRec], inv);
            rawRows++;
            if (firstRec == default) firstRec = rec;
            var isFut = token == futureToken; var isOpt = optionTokens.Contains(token);
            var inMarket = rec >= open && rec < close;
            if (maxRec != default && rec > maxRec && inMarket && maxRec >= open && (rec - maxRec).TotalSeconds > 2) gaps.WriteLine($"{date},all_tokens,{T(maxRec)},{T(rec)},{(rec - maxRec).TotalSeconds:0.###}");
            if (rec > maxRec) maxRec = rec;
            if (isFut)
            {
                if (lastFutRec != default && inMarket && lastFutRec >= open && (rec - lastFutRec).TotalSeconds > 3) gaps.WriteLine($"{date},future,{T(lastFutRec)},{T(rec)},{(rec - lastFutRec).TotalSeconds:0.###}");
                if (rec > lastFutRec) lastFutRec = rec;
            }
            var minute = rec.ToOffset(ist).ToString("HH:mm", inv);
            if (!mins.TryGetValue(minute, out var m)) mins[minute] = m = new long[5];
            m[0]++; if (isFut) m[1]++; if (isOpt) m[2]++;
            if (!isFut && !isOpt) continue;

            MarketDepth? depth = null;
            if (v[priceIx[0]].Length > 0)
            {
                var p = new decimal[10]; var q = new long[10];
                for (var k = 0; k < 10; k++) { p[k] = decimal.Parse(v[priceIx[k]], inv); q[k] = long.Parse(v[qtyIx[k]], inv); }
                depth = new MarketDepth(p[0], q[0], p[1], q[1], p[2], q[2], p[3], q[3], p[4], q[4], p[5], q[5], p[6], q[6], p[7], q[7], p[8], q[8], p[9], q[9]);
            }
            var row = new DepthRawRow(token, id, ex, rec, depth);
            (isFut ? futFeed : optFeed).Ingest([row], notBefore);

            var observation = statsNorm.Process(row);
            if (!stats.TryGetValue(token, out var st)) stats[token] = st = new TokenStats();
            st.Add(row, inMarket);
            if (observation is { } o)
            {
                st.Event(o, inMarket);
                if (o.Kind == Depth5EventKind.Snapshot) m[isFut ? 3 : 4]++;
            }
        }
    }

    var replayFut = new Dictionary<int, AdaptiveFuturesDepth5Row>();
    var replayOpt = new Dictionary<(int, string), AdaptiveOptionsDepth5Row>();
    var attBar = attest.Where(x => x.SessionId == sid).ToDictionary(x => x.BarSeq);
    var sf = storedFut.Where(x => x.SessionId == sid && x.MetricsVersion == FuturesDepth5Bar.MetricsVersion).ToDictionary(x => x.BarSeq);
    var so = storedOpt.Where(x => x.SessionId == sid && x.MetricsVersion == OptionDepth5Bar.MetricsVersion).ToDictionary(x => (x.BarSeq, x.Token));
    var breaks = 0; var seqGaps = 0;
    for (var i = 0; i < bars.Count; i++)
    {
        var b = bars[i];
        if (b.BarSeq != i + 1) seqGaps++;
        if (i > 0 && bars[i - 1].EndAvailableAtUtc != b.StartAvailableAtUtc) breaks++;
        var end = b.EndAvailableAtUtc;
        ReadThrough(end.AddSeconds(60));
        foreach (var e in futFeed.DrainThrough(end)) { futTracker.Observe(e); lastEvent[e.Token] = e; }
        foreach (var e in optFeed.DrainThrough(end)) { optTracker.Observe(e); lastEvent[e.Token] = e; }
        var f = futTracker.Complete(b.StartAvailableAtUtc, end);
        replayFut[b.BarSeq] = AdaptiveSupplementalPersistence.MapFuturesDepth5(sid, b.BarSeq, f);
        foreach (var o in optTracker.Complete(b.StartAvailableAtUtc, end)) replayOpt[(b.BarSeq, o.Token)] = AdaptiveSupplementalPersistence.MapOptionsDepth5(sid, b.BarSeq, o);

        // quality rows from the STORED values; freshness at close from the replayed event stream
        double? lag = attBar.TryGetValue(b.BarSeq, out var a) ? (a.VerifiedAtUtc - end).TotalSeconds : null;
        if (sf.TryGetValue(b.BarSeq, out var x)) Quality("future", futureToken, b, x.SnapshotEvents, x.SupersededMarkers, x.InvalidSnapshots, x.RepeatSnapshotsIgnored, x.NoDepthEvents, x.FeedGapEvents, x.Ofi5Transitions, x.Ofi5BridgedTransitions, x.Ofi5BaselineResets,
            x.Ofi5, x.MicroDev5EventSum, x.ValidMicroDev5Events, x.BidNotionalEventSum, x.AskNotionalEventSum, x.ValidDepthEvents, [x.Depth5UsableSeconds, x.Depth5StaleSeconds, x.Depth5InvalidSeconds, x.Depth5SupersededSeconds, x.Depth5NoDepthSeconds, x.Depth5UnobservedSeconds], null);
        foreach (var u in universe)
            if (so.TryGetValue((b.BarSeq, u.Token), out var y)) Quality(u.OptionType == OptionType.Call ? "CE" : "PE", u.Token, b, y.SnapshotEvents, y.SupersededMarkers, y.InvalidSnapshots, y.RepeatSnapshotsIgnored, y.NoDepthEvents, y.FeedGapEvents, y.Ofi5Transitions, y.Ofi5BridgedTransitions, y.Ofi5BaselineResets,
                y.Ofi5, y.MicroDev5EventSum, y.ValidMicroDev5Events, y.BidNotionalEventSum, y.AskNotionalEventSum, y.ValidDepthEvents, [y.Depth5UsableSeconds, y.Depth5StaleSeconds, y.Depth5InvalidSeconds, y.Depth5SupersededSeconds, y.Depth5NoDepthSeconds, y.Depth5UnobservedSeconds], lag);

        void Quality(string kind, string token, AdaptiveFutureBarRow bar, int snaps, int sup, int invalid, int? repeats, int? nodepth, int? feedgap, int tr, int bridged, int resets,
            long? ofi, double? micro, int? microN, double? bid, double? ask, int? depthN, double[] secs, double? insertLag)
        {
            var has = lastEvent.TryGetValue(token, out var last);
            double? age = null;
            // age of the latest VALID snapshot delivered up to the close
            if (stats.TryGetValue(token, out var st) && st.ValidAt(bar.EndAvailableAtUtc) is { } at) age = (bar.EndAvailableAtUtc - at).TotalSeconds;
            var fresh = has && Depth5Freshness.IsFresh(last!, bar.EndAvailableAtUtc);
            barQ.WriteLine(string.Join(",", date, bar.BarSeq, kind, token, T(bar.StartAvailableAtUtc), T(bar.EndAvailableAtUtc), R(bar.DurationSeconds), snaps, sup, invalid, repeats, nodepth, feedgap, tr, bridged, resets,
                ofi is null ? "unavailable" : State(ofi.Value), microN is > 0 && micro is { } md ? State(md) : "unavailable", depthN is > 0 && bid is { } bv && ask is { } av ? State(bv - av) : "unavailable",
                string.Join(",", secs.Select(z => R(z))), R(age), fresh ? 1 : 0, R(insertLag)));
        }
    }
    ReadThrough(DateTimeOffset.MaxValue);

    // ---- parity: every column of every row
    Compare(date, "futures_depth5", sf.ToDictionary(k => (k.Key, futureToken), k => k.Value), replayFut.ToDictionary(k => (k.Key, futureToken), k => k.Value));
    Compare(date, "options_depth5", so, replayOpt.ToDictionary(k => (k.Key.Item1, k.Key.Item2), k => k.Value));

    // ---- attestation: digests recomputed with the release digest function
    int tokenRows = 0, storedOk = 0, replayOk = 0, missing = 0;
    foreach (var a in attBar.Values)
    {
        var d = OptionsDepth5Attestation.Parse(a.Digests);
        foreach (var u in universe)
        {
            tokenRows++;
            if (!d.TryGetValue(u.Token, out var h)) { missing++; continue; }
            if (so.TryGetValue((a.BarSeq, u.Token), out var s1) && OptionsDepth5Attestation.Digest(s1) == h) storedOk++;
            if (replayOpt.TryGetValue((a.BarSeq, u.Token), out var s2) && OptionsDepth5Attestation.Digest(s2) == h) replayOk++;
        }
    }
    att.WriteLine($"{date},{attBar.Count},{tokenRows},{storedOk},{replayOk},{missing}");

    // ---- production windows (release DepthSummaryCalculator) from stored rows and from replayed rows
    var catalog = new FixedStrikeCatalog(expiry, universe.Where(u => u.ExpiryDate == expiry).GroupBy(u => u.Strike).OrderBy(g => g.Key)
        .Select(g => new FixedStrikeContract(g.Key, g.FirstOrDefault(u => u.OptionType == OptionType.Call)?.Token, null, g.FirstOrDefault(u => u.OptionType == OptionType.Put)?.Token, null)).ToList());
    var listed = MarketSummaryMapper.Listed(catalog);
    var atm = atms.Where(x => x.SessionId == sid && x.Version == BarCloseAtm.Version).ToDictionary(x => x.BarSeq);
    var zero = ZeroDurationBars.Verified(bars.Select(b => new BarFormation(b.BarSeq, b.StartAvailableAtUtc, b.EndAvailableAtUtc, b.DurationSeconds, b.FirstSourceTickId, b.LastSourceTickId)));
    var served = so.Values.Where(r => attBar.TryGetValue(r.BarSeq, out var a) && OptionsDepth5Attestation.Parse(a.Digests).TryGetValue(r.Token, out var h) && h == OptionsDepth5Attestation.Digest(r)).ToList();
    var storedHist = new DepthHistory(served.Select(r => (r.Token, Depth5Ratios.ToDepthBar(r))));
    var replayHist = new DepthHistory(replayOpt.Values.Select(r => (r.Token, Depth5Ratios.ToDepthBar(r))));
    var storedFutBars = sf.Values.Select(r => Depth5Ratios.ToDepthBar(r)!).ToDictionary(r => r.BarSeq);
    var replayFutBars = replayFut.Values.Select(r => Depth5Ratios.ToDepthBar(r)!).ToDictionary(r => r.BarSeq);
    var checks = new SortedDictionary<string, (long n, long bad, double max)>(StringComparer.Ordinal);
    void Check(string name, double? a, double? b)
    {
        checks.TryGetValue(name, out var c);
        var diff = a is { } av && b is { } bv ? Math.Abs(av - bv) : 0d;
        var bad = (a is null) != (b is null) || diff > 1e-9;
        checks[name] = (c.n + 1, c.bad + (bad ? 1 : 0), Math.Max(c.max, diff));
    }
    var unresolved = 0;
    foreach (var bar in bars)
    {
        var end = bar.BarSeq;
        var prodFut = DepthSummaryCalculator.Futures(storedFutBars, end);
        var repFut = DepthSummaryCalculator.Futures(replayFutBars, end);
        for (var w = 0; w < prodFut.Count; w++)
        {
            var p = prodFut[w]; var q = repFut[w]; var n = p.Window.Name.Replace(" ", "");
            Check($"futures_{n}_depthL5_stored_vs_replay", p.Imbalance.Raw, q.Imbalance.Raw); Check($"futures_{n}_ofi5_stored_vs_replay", p.Ofi5.Raw, q.Ofi5.Raw); Check($"futures_{n}_microdev5_stored_vs_replay", p.MicroDev5.Raw, q.MicroDev5.Raw);
        }
        // 1 and 3 bar windows are research values: the release calculator's Day row over the window's bars renumbered 1..k
        foreach (var k in new[] { 1, 3, 5, 10, 50, 100, 0 })
        {
            var name = k == 0 ? "Day" : k.ToString(inv);
            var len = k == 0 ? end : k;
            if (end - len + 1 < 1) continue;
            var from = end - len + 1;
            var shifted = Enumerable.Range(1, len).Where(j => storedFutBars.ContainsKey(from + j - 1)).ToDictionary(j => j, j => storedFutBars[from + j - 1] with { BarSeq = j });
            var fw = DepthSummaryCalculator.Futures(shifted, len)[^1];
            if (k is 5 or 10 or 50 or 100)
            {
                var p = prodFut.Single(x => x.Window.Bars == k);
                Check($"futures_{k}_renumbered_vs_production_depthL5", p.Imbalance.Raw, fw.Imbalance.Raw); Check($"futures_{k}_renumbered_vs_production_ofi5", p.Ofi5.Raw, fw.Ofi5.Raw); Check($"futures_{k}_renumbered_vs_production_microdev5", p.MicroDev5.Raw, fw.MicroDev5.Raw);
            }
            var singles = Enumerable.Range(from, len).Select(j => storedFutBars.TryGetValue(j, out var one) ? DepthSummaryCalculator.Futures(new Dictionary<int, DepthBar> { [1] = one with { BarSeq = 1 } }, 1)[^1].Imbalance.Raw : null).Where(v => v is not null).Select(v => v!.Value).ToList();
            rolling.WriteLine(string.Join(",", date, end, T(bar.EndAvailableAtUtc), "futures", name, "", R(fw.Imbalance.Raw), R(fw.Ofi5.Raw), R(fw.MicroDev5.Raw), "", "", "", "", fw.DepthEvents, R(singles.Count > 0 ? singles.Average() : null)));
        }
        if (!atm.TryGetValue(end, out var centre) || centre.AtmStrike is not { } strike) continue;
        foreach (var (grid, shift) in new[] { ("total_lower", -1), ("total_atm", 0), ("total_upper", 1) })
        {
            var basket = NiftySignal.MarketSummary.BasketResolver.Resolve(expiry, strike, listed, shift);
            if (basket.Contracts.Any(c => c.Token is null)) unresolved++;
            var prod = DepthSummaryCalculator.Direction(basket, GridKind.Total, storedHist, end, zero);
            var rep = DepthSummaryCalculator.Direction(basket, GridKind.Total, replayHist, end, zero);
            for (var w = 0; w < prod.Count; w++)
            {
                var p = prod[w]; var q = rep[w]; var n = p.Window.Name.Replace(" ", "");
                Check($"{grid}_{n}_depthL5_stored_vs_replay", p.Direction.Raw, q.Direction.Raw); Check($"{grid}_{n}_ofi5_stored_vs_replay", p.Ofi5Dir.Raw, q.Ofi5Dir.Raw); Check($"{grid}_{n}_microdev5_stored_vs_replay", p.MicroDev5Dir.Raw, q.MicroDev5Dir.Raw);
            }
            foreach (var k in new[] { 1, 3, 5, 10, 50, 100, 0 })
            {
                var name = k == 0 ? "Day" : k.ToString(inv);
                var len = k == 0 ? end : k;
                if (end - len + 1 < 1) continue;
                var from = end - len + 1;
                DepthDirectionWindow dw;
                if (k == 0) dw = prod[^1];
                else
                {
                    var hist = new DepthHistory(basket.Contracts.Where(c => c.Token is not null).SelectMany(c => Enumerable.Range(1, len).Select(j => (c.Token!, b: storedHist.Get(c.Token!, from + j - 1), j)).Where(z => z.b is not null).Select(z => (z.Item1, z.b! with { BarSeq = z.j }))));
                    var z0 = Enumerable.Range(1, len).Where(j => zero.Contains(from + j - 1)).ToHashSet();
                    dw = DepthSummaryCalculator.Direction(basket, GridKind.Total, hist, len, z0)[^1];
                    if (k is 5 or 10 or 50 or 100)
                    {
                        var p = prod.Single(x => x.Window.Bars == k);
                        Check($"{grid}_{k}_renumbered_vs_production_depthL5", p.Direction.Raw, dw.Direction.Raw); Check($"{grid}_{k}_renumbered_vs_production_ofi5", p.Ofi5Dir.Raw, dw.Ofi5Dir.Raw); Check($"{grid}_{k}_renumbered_vs_production_microdev5", p.MicroDev5Dir.Raw, dw.MicroDev5Dir.Raw);
                    }
                }
                rolling.WriteLine(string.Join(",", date, end, T(bar.EndAvailableAtUtc), grid, name, R(basket.Center), R(dw.Direction.Raw), R(dw.Ofi5Dir.Raw), R(dw.MicroDev5Dir.Raw), dw.CeContracts, dw.PeContracts, dw.Ofi5Contracts, dw.MicroDev5Contracts, dw.DepthEvents, ""));
            }
        }
    }
    foreach (var (name, c) in checks) rollPar.WriteLine($"{date},{name},{c.n},{c.bad},{R(c.max)}");

    foreach (var (token, st) in stats.OrderBy(x => x.Key, StringComparer.Ordinal))
    {
        var u = universe.FirstOrDefault(x => x.Token == token);
        tokenStats.WriteLine(st.Line(date, u is null ? "future" : u.OptionType == OptionType.Call ? "CE" : "PE", token, u?.TradingSymbol ?? s["FutureSymbol"]));
    }
    foreach (var (minute, m) in mins) minutes.WriteLine($"{date},{minute},{string.Join(",", m)}");
    var seqAtm = bars.Select(b => atm.GetValueOrDefault(b.BarSeq)?.AtmStrike).ToList();
    var changes = seqAtm.Zip(seqAtm.Skip(1)).Count(z => z.First != z.Second);
    meta.WriteLine(string.Join(",", date, sid, bars.Count, universe.Count, rawRows, T(firstRec), T(maxRec), T(notBefore), futTracker.LateEvents, optTracker.LateEvents, optTracker.UnknownTokenEvents, changes, seqAtm.Count(z => z is null), seqAtm.Distinct().Count(), unresolved, zero.Count, seqGaps, breaks, R(watch.Elapsed.TotalSeconds)));
    Console.WriteLine($"{date}: {bars.Count} bars, {rawRows} raw rows, {watch.Elapsed.TotalSeconds:0}s");
}

void Compare<TRow>(string date, string table, Dictionary<(int, string), TRow> stored, Dictionary<(int, string), TRow> replayed) where TRow : class
{
    var props = typeof(TRow).GetProperties().Where(p => p.Name != "Id").ToArray();
    var keys = stored.Keys.Union(replayed.Keys).ToList();
    var missing = keys.Count(k => !stored.ContainsKey(k) || !replayed.ContainsKey(k));
    parity.WriteLine($"{date},{table},(row presence),{keys.Count},{missing},");
    var written = 0;
    foreach (var p in props)
    {
        long n = 0, bad = 0; double max = 0;
        foreach (var k in keys)
        {
            if (!stored.TryGetValue(k, out var s) || !replayed.TryGetValue(k, out var r)) continue;
            n++;
            object? a = p.GetValue(s), b = p.GetValue(r);
            bool same;
            if (a is double x && b is double y) { var d = Math.Abs(x - y); max = Math.Max(max, d); same = d <= 1e-9; }
            else same = Equals(a, b);
            if (!same) { bad++; if (written++ < 2000) mism.WriteLine($"{date},{table},{k.Item1},{k.Item2},{p.Name},{a},{b}"); }
        }
        parity.WriteLine($"{date},{table},{p.Name},{n},{bad},{R(max)}");
    }
}

StreamWriter Out(string name, string head) { var w = new StreamWriter(Path.Combine(outDir, name), false, new UTF8Encoding(false)); w.WriteLine(head); return w; }
string T(DateTimeOffset t) => t.ToOffset(ist).ToString("yyyy-MM-dd HH:mm:ss.fff", inv);
static string R(double? v) => v is { } x ? x.ToString("R", CultureInfo.InvariantCulture) : "";
static string State(double v) => v > 0 ? "positive" : v < 0 ? "negative" : "zero";

record Universe(string Token, string TradingSymbol, int OptionType, double Strike, string ExpiryDate, int LotSize);

/// <summary>Raw-row facts of one token (descriptive only; no metric is calculated here).</summary>
sealed class TokenStats
{
    long _rows, _noDepth, _first, _identical, _l1Only, _deepOnly, _both, _snap, _sup, _nd;
    readonly long[] _empty = new long[10], _zeroQty = new long[10], _priceChg = new long[10], _qtyChg = new long[10];
    readonly long[] _validity = new long[Enum.GetValues<Depth5Validity>().Length];
    Depth5Book? _prev; DateTimeOffset? _lastRow, _lastSnap; double _maxRow, _maxSnap; long _rowOver, _snapOver;
    readonly List<float> _latency = [];
    readonly List<DateTimeOffset> _validTimes = [];

    public void Add(DepthRawRow row, bool inMarket)
    {
        var book = row.Depth is { } d ? Depth5Mapping.FromMarketDepth(d) : null;
        var prev = _prev; _prev = book;
        if (!inMarket) return;
        _rows++;
        _latency.Add((float)(row.ReceivedAt - row.ExchangeTimestamp).TotalSeconds);
        if (_lastRow is { } l) { var g = (row.ReceivedAt - l).TotalSeconds; _maxRow = Math.Max(_maxRow, g); if (g > 5) _rowOver++; }
        _lastRow = row.ReceivedAt;
        if (book is null) { _noDepth++; return; }
        _validity[(int)book.Validity]++;
        for (var k = 0; k < 10; k++)
        {
            var level = k < 5 ? book.Bids[k] : book.Asks[k - 5];
            if (level.IsEmpty) _empty[k]++;
            if (level.Price > 0 && level.Qty == 0) _zeroQty[k]++;
            if (prev is null) continue;
            var old = k < 5 ? prev.Bids[k] : prev.Asks[k - 5];
            if (old.Price != level.Price) _priceChg[k]++;
            if (old.Qty != level.Qty) _qtyChg[k]++;
        }
        if (prev is null) _first++;
        else
        {
            bool one = !book.SameLevelOne(prev), deep = !book.SameDeepLevels(prev);
            if (one && deep) _both++; else if (one) _l1Only++; else if (deep) _deepOnly++; else _identical++;
        }
    }

    public void Event(Depth5Observation o, bool inMarket)
    {
        if (o.Kind == Depth5EventKind.Snapshot && o.Book is { IsValid: true }) _validTimes.Add(o.AvailableAt);
        if (!inMarket) return;
        if (o.Kind == Depth5EventKind.Snapshot)
        {
            _snap++;
            if (_lastSnap is { } l) { var g = (o.AvailableAt - l).TotalSeconds; _maxSnap = Math.Max(_maxSnap, g); if (g > 5) _snapOver++; }
            _lastSnap = o.AvailableAt;
        }
        else if (o.Kind == Depth5EventKind.L1Superseded) _sup++;
        else _nd++;
    }

    /// <summary>The latest valid snapshot available at or before the instant (availability times arrive almost sorted; a short backward scan handles the few that are not).</summary>
    public DateTimeOffset? ValidAt(DateTimeOffset instant)
    {
        for (var i = _validTimes.Count - 1; i >= 0; i--) if (_validTimes[i] <= instant) return _validTimes[i];
        return null;
    }

    public string Line(string date, string kind, string token, string symbol)
    {
        _latency.Sort();
        double Q(double q) => _latency.Count == 0 ? 0 : _latency[(int)Math.Min(_latency.Count - 1, q * _latency.Count)];
        var levels = string.Join(",", Enumerable.Range(0, 10).Select(k => $"{_empty[k]},{_zeroQty[k]},{_priceChg[k]},{_qtyChg[k]}"));
        return string.Create(CultureInfo.InvariantCulture, $"{date},{kind},{token},{symbol},{_rows},{_noDepth},{_first},{_identical},{_l1Only},{_deepOnly},{_both},{levels},{_snap},{_sup},{_nd},{string.Join(",", _validity)},{_maxRow:0.###},{_rowOver},{_maxSnap:0.###},{_snapOver},{Q(.5):0.###},{Q(.99):0.###},{Q(1):0.###}");
    }
}

static class Csv
{
    public static List<Dictionary<string, string>> Read(string path)
    {
        var rows = Parse(File.ReadAllText(path));
        var head = rows[0];
        return rows.Skip(1).Select(r => head.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => r[x.i])).ToList();
    }

    public static List<T> Rows<T>(string path) where T : class
    {
        var result = new List<T>();
        var props = typeof(T).GetProperties().ToDictionary(p => p.Name);
        foreach (var row in Read(path))
        {
            var o = (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));
            foreach (var (name, text) in row)
            {
                if (!props.TryGetValue(name, out var p)) continue;
                var type = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                object? value =
                    text.Length == 0 ? (type == typeof(string) && !new NullabilityInfoContext().Create(p).WriteState.Equals(NullabilityState.Nullable) ? "" : null) :
                    type == typeof(string) ? text :
                    type == typeof(DateOnly) ? DateOnly.Parse(text, CultureInfo.InvariantCulture) :
                    type == typeof(DateTimeOffset) ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture) :
                    type == typeof(bool) ? text is "t" or "true" :
                    type.IsEnum ? Enum.Parse(type, text) :
                    Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
                p.SetValue(o, value);
            }
            result.Add(o);
        }
        return result;
    }

    static List<List<string>> Parse(string text)
    {
        var rows = new List<List<string>>(); var row = new List<string>(); var cell = new StringBuilder(); var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted) { if (c != '"') cell.Append(c); else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; } else quoted = false; }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = []; }
            else if (c != '\r' && c != '﻿') cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }
}
