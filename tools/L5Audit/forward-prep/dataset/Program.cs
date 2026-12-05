// Level-5 research dataset builder. Offline only: reads exported CSVs and service logs, aggregates with the UNMODIFIED release calculators
// (b2cfa740) and writes CSVs. No database, no network, no strategy logic, no outcome analysis.
// Usage: Dataset <config.json> <outDir>
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Enums;
using NiftySignal.MarketSummary;

var inv = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = inv;
var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(args[0]), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
var outDir = args[1];
if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any()) throw new IOException($"output folder is not empty: {outDir}");
Directory.CreateDirectory(outDir);
var ist = TimeSpan.FromHours(5.5);
const double ShortGapSeconds = 5d, OutageSeconds = 60d;
int[] Windows = [1, 3, 5, 10, 0];   // 0 = Day

using var barsOut = Out("bars.csv", "date,session_id,build_commit,model_version,expiry_day,bar,start_ist,available_ist,duration_s,zero_duration,open,high,low,close,volume,trade_updates,strict_delta,strict_unknown_volume,enriched_delta,oi_open,oi_close," +
    "atm_strike,atm_unavailable_reason,strategy_centre,strategy_centre_source,longest_gap_overlap_s,gap_class,gap_detail,primary_clean,published_verified,futures_l5_row,option_l5_rows,option_l5_attested,option_strike_rows,l1_source,next_gap_start_ist,next_outage_start_ist,clean_bars_ahead");
using var rollOut = Out("rolling.csv", "date,end_bar,available_ist,window,from_bar,scope,centre,source_flow,source_l1,outage_in_window,short_gap_in_window,zero_duration_in_window,primary_clean," +
    "coverage_included,coverage_expected,coverage_status," + string.Join(",", MetricNames().Select(m => $"{m}_raw,{m}_num,{m}_den,{m}_pct")) +
    ",volume,strict_contracts,ofi_contracts,microdev_contracts,activity_contracts,delta_contracts,l5_ce_contracts,l5_pe_contracts,l5_ofi_contracts,l5_microdev_contracts,l5_depth_events,l5_microdev_events");
using var basketOut = Out("basket.csv", "date,bar,basket,centre,offset,strike,right,token,symbol,strike_row,total_qty,l1_usable_s,l1_ofi_transitions,l5_row,l5_attested,l5_depth_events,l5_ofi5_transitions,l5_microdev5_events");
using var checks = Out("parity.csv", "date,check,compared,mismatched,max_abs_diff");
using var contam = Out("contamination_manifest.csv", "date,bar,start_ist,end_ist,gap_class,gap_detail");
using var sess = Out("session_manifest.csv", "date,session_id,expiry_day,bars,clean_bars,short_gap_bars,outage_bars,after_1530_unassessed_bars,zero_duration_bars,atm_unavailable_bars,first_outage_bar,day_window_clean_through_bar,flow_rows_available,eligible_w1,eligible_w3,eligible_w5,eligible_w10,paper_source,session_grade");
using var eventsOut = Out("paper_events.csv", "date,source,at_ist,strategy,config_hash,bar,kind,token,quantity,fill_price,net_pnl,reason,detail");
using var decOut = Out("strategy_decisions.csv", "date,source,decided_ist,strategy,bar,direction,category,reason,detail,entries_allowed,position_state");
using var loggedOut = Out("logged_strategy_values.csv", "date,bar,strategy,metric,window,logged_value");
using var healthOut = Out("health_events.csv", "date,at_ist,service,level,message");

foreach (var day in cfg.Days)
{
    var date = day.Date;
    var sessions = Csv.Read(Path.Combine(cfg.L5Raw, "adaptive_sessions.csv"));
    var s = sessions.Single(x => x["TradeDate"] == date && x["ModelVersion"] == "adaptive-fixed13650-v1");
    var sid = long.Parse(s["Id"]);
    var expiry = DateOnly.Parse(s["WeeklyOptionExpiry"], inv);
    var expiryDay = expiry == DateOnly.Parse(date, inv);
    var futureToken = s["FutureToken"];
    var universe = JsonSerializer.Deserialize<List<Universe>>(s["OptionUniverseJson"])!;
    var bySymbol = universe.ToDictionary(u => u.Token, u => u.TradingSymbol);
    var bars = Csv.Rows<AdaptiveFutureBarRow>(Path.Combine(cfg.L5Raw, "adaptive_future_bars.csv")).Where(x => x.SessionId == sid).OrderBy(x => x.BarSeq).ToList();
    var barBy = bars.ToDictionary(b => b.BarSeq);
    var atm = Csv.Rows<AdaptiveBarCloseAtmRow>(Path.Combine(cfg.L5Raw, "adaptive_bar_close_atm.csv")).Where(x => x.SessionId == sid && x.Version == BarCloseAtm.Version).ToDictionary(x => x.BarSeq);
    var zero = ZeroDurationBars.Verified(bars.Select(b => new BarFormation(b.BarSeq, b.StartAvailableAtUtc, b.EndAvailableAtUtc, b.DurationSeconds, b.FirstSourceTickId, b.LastSourceTickId)));

    // ---- receive gaps and bar classification (fixed before any outcome work) ------------------------------------------------------
    var gapList = Csv.Read(cfg.RawGaps).Where(g => g["date"] == date && double.Parse(g["gap_s"], inv) > ShortGapSeconds)
        .Select(g => (From: Ist(g["from_ist"]), To: Ist(g["to_ist"]), Seconds: double.Parse(g["gap_s"], inv), Scope: g["scope"])).OrderBy(g => g.From).ToList();
    var cls = new Dictionary<int, (string Class, string Detail, double Longest)>();
    foreach (var b in bars)
    {
        // a gap also touches the bar that receives the first post-gap ticks (the futures volume overflow and the option catch-up), within 1 s of the gap end
        var hits = gapList.Where(g => b.StartAvailableAtUtc < g.To.AddSeconds(1) && b.EndAvailableAtUtc > g.From).ToList();
        var longest = hits.Count == 0 ? 0d : hits.Max(h => h.Seconds);
        // receive gaps were measured for 09:15-15:30 only; a bar ending later is not assessed and never part of the clean set
        var unassessed = b.EndAvailableAtUtc > new DateTimeOffset(DateOnly.Parse(date, inv).ToDateTime(new TimeOnly(15, 30)), ist);
        var c = longest > OutageSeconds ? "outage" : hits.Count > 0 ? "short_gap" : unassessed ? "after_1530_unassessed" : "clean";
        var detail = string.Join(" | ", hits.OrderByDescending(h => h.Seconds).Take(2).Select(h =>
            $"{h.Scope} {h.Seconds:0.###}s {T(h.From)[11..]}-{T(h.To)[11..]}{(b.StartAvailableAtUtc >= h.To.AddMilliseconds(-1) ? " (receives first post-gap data)" : "")}"));
        cls[b.BarSeq] = (c, detail, longest);
        if (c != "clean") contam.WriteLine(string.Join(",", date, b.BarSeq, T(b.StartAvailableAtUtc), T(b.EndAvailableAtUtc), c, Q(detail)));
    }
    var firstOutage = cls.Where(x => x.Value.Class == "outage").Select(x => (int?)x.Key).Min();
    var firstNotClean = cls.Where(x => x.Value.Class != "clean").Select(x => (int?)x.Key).Min();

    // ---- Level-1 books from the depth export (quote only), release tracker -----------------------------------------------------------
    var l1 = ReconstructLevelOne(Path.Combine(cfg.L5Raw, $"depth_ticks_{date}.csv"), futureToken, universe.Select(u => u.Token).ToHashSet(), bars,
        s["ObservationStartUtc"].Length > 0 ? DateTimeOffset.Parse(s["ObservationStartUtc"], inv) : new DateTimeOffset(DateOnly.Parse(date, inv).ToDateTime(new TimeOnly(9, 15)), ist));

    // ---- option rows ----------------------------------------------------------------------------------------------------------------
    var catalog = new FixedStrikeCatalog(expiry, universe.Where(u => DateOnly.Parse(u.ExpiryDate, inv) == expiry).GroupBy(u => u.Strike).OrderBy(g => g.Key)
        .Select(g => new FixedStrikeContract(g.Key, g.FirstOrDefault(u => u.OptionType == (int)OptionType.Call)?.Token, null, g.FirstOrDefault(u => u.OptionType == (int)OptionType.Put)?.Token, null)).ToList());
    var listed = MarketSummaryMapper.Listed(catalog);
    var tokens = universe.Select(u => u.Token).ToHashSet(StringComparer.Ordinal);
    var barTimes = bars.ToDictionary(b => b.BarSeq, b => (b.StartAvailableAtUtc, b.EndAvailableAtUtc));
    var durations = bars.ToDictionary(b => b.BarSeq, b => b.DurationSeconds);
    var persisted = day.StrikeDir is not null;
    List<ContractBar> contractBars;
    var published = new Dictionary<int, string>();
    if (persisted)
    {
        var rows = Csv.Rows<AdaptiveOptionStrikeBarRow>(Path.Combine(day.StrikeDir!, "adaptive_option_strike_bars.csv")).Where(r => r.SessionId == sid).ToList();
        contractBars = MarketSummaryMapper.ContractBars(rows, tokens, expiry, bars[^1].BarSeq).ToList();
        foreach (var p in Csv.Read(Path.Combine(day.StrikeDir!, "adaptive_bar_publications.csv")).Where(p => p["SessionId"] == s["Id"])) published[int.Parse(p["BarSeq"])] = p["Verified"] is "t" or "true" ? "1" : "0";
        // parity of the Level-1 reconstruction against the persisted rows
        var par = new SortedDictionary<string, Tally>();
        foreach (var r in contractBars)
        {
            var m = l1.Options.GetValueOrDefault((r.BarSeq, r.Token));
            Check(par, "l1_reconstruction_vs_persisted_net_ofi", r.NetOfi, m?.Ofi);
            Check(par, "l1_reconstruction_vs_persisted_gross_ofi", r.GrossOfi, m?.GrossOfi);
            Check(par, "l1_reconstruction_vs_persisted_tob_tw", r.TobTimeWeighted, m?.TobTimeWeighted, 1e-6);
            Check(par, "l1_reconstruction_vs_persisted_microdev_tw", r.MicroDevTimeWeighted, m?.MicroDevTimeWeighted, 1e-6);
        }
        Flush(date, par);
    }
    else
    {
        // No persisted strike rows exported for this date: only the quote-based Level-1 families can be formed. Every other field is left empty in the output.
        contractBars = l1.Options.Select(kv => new ContractBar(kv.Key.Item1, kv.Key.Item2, universe.Single(u => u.Token == kv.Key.Item2).OptionType == (int)OptionType.Call,
            null, null, 0, 0, 0, 0, 0, 0, null, null, null, null, null, null, null, null,
            kv.Value.TobTimeWeighted, kv.Value.MicroDevTimeWeighted, kv.Value.TobUsableSeconds, kv.Value.Ofi, kv.Value.GrossOfi)).ToList();
    }
    var history = new ContractHistory(contractBars, durations, barTimes);

    var futBars = bars.ToDictionary(b => b.BarSeq, b =>
    {
        var m = l1.Future[b.BarSeq];
        return new FuturesBar(b.BarSeq, b.DurationSeconds, b.Open, b.Close, b.Volume, b.StrictDelta, b.EnrichedBuyVolume, b.EnrichedSellVolume, b.EnrichedUnknownVolume, b.EnrichedDelta, b.OiOpen, b.OiClose,
            m.TobTimeWeighted, m.MicroDevTimeWeighted, m.TobUsableSeconds, m.MicroDevUsableSeconds, m.Ofi, m.GrossOfi);
    });

    // ---- five-level rows (persisted; options only when attested) --------------------------------------------------------------------
    var futL5 = Csv.Rows<AdaptiveFuturesDepth5Row>(Path.Combine(cfg.L5Raw, "adaptive_futures_depth5_bars.csv")).Where(x => x.SessionId == sid && x.MetricsVersion == FuturesDepth5Bar.MetricsVersion).ToDictionary(x => x.BarSeq);
    var optL5 = Csv.Rows<AdaptiveOptionsDepth5Row>(Path.Combine(cfg.L5Raw, "adaptive_options_depth5_bars.csv")).Where(x => x.SessionId == sid && x.MetricsVersion == OptionDepth5Bar.MetricsVersion).ToDictionary(x => (x.BarSeq, x.Token));
    var attest = Csv.Rows<AdaptiveOptionsDepth5AttestationRow>(Path.Combine(cfg.L5Raw, "adaptive_options_depth5_attestation.csv")).Where(x => x.SessionId == sid).ToDictionary(x => x.BarSeq, x => OptionsDepth5Attestation.Parse(x.Digests));
    var served = optL5.Values.Where(r => attest.TryGetValue(r.BarSeq, out var d) && d.TryGetValue(r.Token, out var h) && h == OptionsDepth5Attestation.Digest(r)).ToList();
    var servedKeys = served.Select(r => (r.BarSeq, r.Token)).ToHashSet();
    var depthHist = new DepthHistory(served.Select(r => (r.Token, Depth5Ratios.ToDepthBar(r))));
    var futDepth = futL5.Values.Select(r => Depth5Ratios.ToDepthBar(r)!).ToDictionary(r => r.BarSeq);

    // The strategies do not use the bar-close ATM: DbExecutionFeed passes the bar's option-band centre (selected at the bar's START) to the frame builder.
    var bandCentre = new Dictionary<int, double>();
    string centreSource;
    var bandFile = day.StrikeDir is null ? null : Path.Combine(day.StrikeDir, "adaptive_option_band_bars.csv");
    if (bandFile is not null)
    {
        centreSource = "persisted_option_band_bars";
        foreach (var r in Csv.Read(bandFile).Where(r => r["SessionId"] == s["Id"] && r["CenterStrike"].Length > 0 && double.Parse(r["CenterStrike"], inv) > 0)) bandCentre.TryAdd(int.Parse(r["BarSeq"]), double.Parse(r["CenterStrike"], inv));
        var derived = new SortedDictionary<string, Tally>();
        foreach (var b in bars.Where(b => b.BarSeq > 1)) Check(derived, "strategy_centre_stored_vs_previous_bar_close_atm", bandCentre.TryGetValue(b.BarSeq, out var c1) ? c1 : null, atm.GetValueOrDefault(b.BarSeq - 1)?.AtmStrike);
        Flush(date, derived);
    }
    else
    {
        centreSource = "derived_previous_bar_close_atm";
        foreach (var b in bars) if (atm.GetValueOrDefault(b.BarSeq - 1)?.AtmStrike is { } c2) bandCentre[b.BarSeq] = c2;
        // the derivation is not valid where production itself reported that the bar had no band centre
        if (day.ExecutionLog is not null)
            foreach (var line in ReadShared(day.ExecutionLog))
                if (Regex.Match(line, $@"Bar (\d+) of session {sid} cannot be assembled.*no centre strike") is { Success: true } nm) bandCentre.Remove(int.Parse(nm.Groups[1].Value));
    }

    // ---- bar table ------------------------------------------------------------------------------------------------------------------
    foreach (var b in bars)
    {
        var a = atm.GetValueOrDefault(b.BarSeq);
        var nextGap = gapList.Where(g => g.From >= b.EndAvailableAtUtc).Select(g => (DateTimeOffset?)g.From).FirstOrDefault();
        var nextOutage = gapList.Where(g => g.Seconds > OutageSeconds && g.From >= b.EndAvailableAtUtc).Select(g => (DateTimeOffset?)g.From).FirstOrDefault();
        var ahead = 0; while (cls.TryGetValue(b.BarSeq + ahead + 1, out var n) && n.Class == "clean") ahead++;
        var c = cls[b.BarSeq];
        barsOut.WriteLine(string.Join(",", date, sid, s["SourceCommitSha"], s["ModelVersion"], B(expiryDay), b.BarSeq, T(b.StartAvailableAtUtc), T(b.EndAvailableAtUtc), R(b.DurationSeconds), B(zero.Contains(b.BarSeq)),
            R(b.Open), R(b.High), R(b.Low), R(b.Close), b.Volume, b.TradeUpdates, b.StrictDelta, b.StrictUnknownVolume, b.EnrichedDelta, b.OiOpen, b.OiClose,
            R(a?.AtmStrike), Q(a is null ? "no ATM row" : a.UnavailableReason ?? ""), bandCentre.TryGetValue(b.BarSeq, out var bc) ? R(bc) : "", centreSource, R(c.Longest), c.Class, Q(c.Detail), B(c.Class == "clean"), published.GetValueOrDefault(b.BarSeq, ""),
            B(futL5.ContainsKey(b.BarSeq)), optL5.Keys.Count(k => k.BarSeq == b.BarSeq), servedKeys.Count(k => k.BarSeq == b.BarSeq), persisted ? contractBars.Count(x => x.BarSeq == b.BarSeq).ToString() : "",
            "reconstructed_from_depth_export", nextGap is { } ng ? T(ng) : "", nextOutage is { } no ? T(no) : "", ahead));
    }

    // ---- rolling windows ------------------------------------------------------------------------------------------------------------
    var agg = new SortedDictionary<string, Tally>();
    var eligible = new Dictionary<int, int>();
    foreach (var bar in bars)
    {
        var end = bar.BarSeq;
        var prodFut = FuturesSummaryCalculator.Compute(futBars, end);
        var baskets = new (string Name, double? Centre)[] { ("total_options_close_atm", atm.GetValueOrDefault(end)?.AtmStrike), ("total_options_strategy", bandCentre.TryGetValue(end, out var sc) ? sc : null) }
            .Where(x => x.Centre is not null).Select(x => (x.Name, Basket: BasketResolver.Resolve(expiry, x.Centre!.Value, listed, 0))).ToList();
        foreach (var (scope, basket) in baskets)
            foreach (var c in basket.Contracts.Where(c => c.Token is not null))
            {
                var row = history.Get(c.Token!, end); var l5 = optL5.GetValueOrDefault((end, c.Token!)); var m = l1.Options.GetValueOrDefault((end, c.Token!));
                basketOut.WriteLine(string.Join(",", date, end, scope, R(basket.Center), c.Offset, R(c.Strike), c.IsCall ? "CE" : "PE", c.Token, bySymbol[c.Token!], persisted ? B(row is not null) : "", persisted && row is not null ? row.TotalQuantity.ToString() : "",
                    R(m?.TobUsableSeconds), m?.OfiTransitions, B(l5 is not null), B(servedKeys.Contains((end, c.Token!))), l5?.ValidDepthEvents, l5?.Ofi5Transitions, l5?.ValidMicroDev5Events));
            }

        foreach (var w in Windows)
        {
            var len = w == 0 ? end : w;
            var from = end - len + 1;
            if (from < 1) continue;
            var name = w == 0 ? "Day" : w.ToString();
            var range = Enumerable.Range(from, len).ToList();
            var outage = range.Any(i => cls[i].Class == "outage");
            // brief: on a date with an outage, Day values are excluded from the first outage bar onward (every Day window ending there contains it)
            var shortGap = range.Any(i => cls[i].Class == "short_gap");
            var zeros = range.Count(zero.Contains);
            var late = range.Any(i => cls[i].Class == "after_1530_unassessed");
            var clean = !outage && !shortGap && !late;
            if (clean && w != 0) eligible[w] = eligible.GetValueOrDefault(w) + 1;
            var common = new[] { date, end.ToString(), T(bar.EndAvailableAtUtc), name, from.ToString() };

            // futures: the release calculator's Day row over the window's bars renumbered 1..k
            var fw = FuturesSummaryCalculator.Compute(range.ToDictionary(i => i - from + 1, i => futBars[i] with { BarSeq = i - from + 1 }), len)[^1];
            if (w is 5 or 10) { var p = prodFut.Single(x => x.Window.Bars == w); foreach (var (n, x, y) in new[] { ("price", p.Price, fw.Price), ("strict", p.Strict, fw.Strict), ("enriched", p.Enriched, fw.Enriched), ("ofi", p.Ofi, fw.Ofi), ("microdev", p.MicroDev, fw.MicroDev) }) Check(agg, $"futures_renumbered_vs_production_{n}", x.Raw, y.Raw); Check(agg, "futures_renumbered_vs_production_activity", p.Activity, fw.Activity); }
            var fd = DepthSummaryCalculator.Futures(range.Where(futDepth.ContainsKey).ToDictionary(i => i - from + 1, i => futDepth[i] with { BarSeq = i - from + 1 }), len)[^1];
            var futMetrics = new Metric?[] { fw.Price, fw.Strict, fw.Enriched, fw.Ofi, fw.MicroDev, fw.Activity is { } fa ? new Metric(fa, fw.Volume, range.Sum(i => barBy[i].DurationSeconds)) : Metric.None, null, fw.Oi, fd.Ofi5, fd.MicroDev5, fd.Imbalance };
            rollOut.WriteLine(string.Join(",", common.Concat(new[] { "futures", "", "persisted_future_bars", "reconstructed_from_depth_export", B(outage), B(shortGap), zeros.ToString(), B(clean), fw.Coverage.Included.ToString(), fw.Coverage.Expected.ToString(), fw.Coverage.Status.ToString() })
                .Concat(futMetrics.Select(m => M(m, activity: false))).Concat(new[] { fw.Volume.ToString(), "", "", "", "", "", "", "", "", "", fd.DepthEvents.ToString(), fd.MicroDev5Events.ToString() })));

            foreach (var (scope, basket) in baskets)
            {
            var prodOpt = OptionSummaryCalculator.Compute(basket, GridKind.Total, history, end);
            // options: flow families from the Day row of the renumbered window; Greek changes from the original history with the fixed-window rule
            var shifted = new ContractHistory(basket.Contracts.Where(c => c.Token is not null).SelectMany(c => range.Select(i => (i, row: history.Get(c.Token!, i)))).Where(z => z.row is not null).Select(z => z.row! with { BarSeq = z.i - from + 1 }),
                range.ToDictionary(i => i - from + 1, i => barBy[i].DurationSeconds));
            var ow = OptionSummaryCalculator.Compute(basket, GridKind.Total, shifted, len).Rows[^1];
            var greeks = w == 0 ? prodOpt.Rows[^1].Greeks : GreekChangeCalculator.Compute(basket.Contracts, history, from, end);
            if (w is 5 or 10)
            {
                var p = prodOpt.Rows.Single(x => x.Window.Bars == w);
                Check(agg, "options_renumbered_vs_production_strict", p.Direction?.Strict.Raw, ow.Direction?.Strict.Raw); Check(agg, "options_renumbered_vs_production_enriched", p.Direction?.Enriched.Raw, ow.Direction?.Enriched.Raw);
                Check(agg, "options_renumbered_vs_production_ofi", p.Direction?.Ofi.Raw, ow.Direction?.Ofi.Raw); Check(agg, "options_renumbered_vs_production_microdev", p.Direction?.MicroDev.Raw, ow.Direction?.MicroDev.Raw);
                Check(agg, "options_renumbered_vs_production_activity", p.Direction?.Activity.Raw, ow.Direction?.Activity.Raw); Check(agg, "options_greeks_direct_vs_production_delta", p.Greeks?.Delta.Direction.Raw, greeks?.Delta.Direction.Raw);
            }
            var zshift = range.Where(zero.Contains).Select(i => i - from + 1).ToHashSet();
            DepthDirectionWindow dw;
            if (w == 0) dw = DepthSummaryCalculator.Direction(basket, GridKind.Total, depthHist, end, zero)[^1];
            else
            {
                var dh = new DepthHistory(basket.Contracts.Where(c => c.Token is not null).SelectMany(c => range.Select(i => (c.Token!, b: depthHist.Get(c.Token!, i), j: i - from + 1))).Where(z => z.b is not null).Select(z => (z.Item1, z.b! with { BarSeq = z.j })));
                dw = DepthSummaryCalculator.Direction(basket, GridKind.Total, dh, len, zshift)[^1];
            }
            var d = ow.Direction;
            var optMetrics = new Metric?[] { persisted ? d?.Price : null, persisted ? d?.Strict : null, persisted ? d?.Enriched : null, d?.Ofi, d?.MicroDev, persisted ? d?.Activity : null, persisted ? greeks?.Delta.Direction : null, persisted ? d?.Oi : null, dw.Ofi5Dir, dw.MicroDev5Dir, dw.Direction };
            var fam = ow.Coverage;
            rollOut.WriteLine(string.Join(",", common.Concat(new[] { scope, R(basket.Center), persisted ? "persisted_strike_rows" : "unavailable", persisted ? "persisted_strike_rows" : "reconstructed_from_depth_export", B(outage), B(shortGap), zeros.ToString(), B(clean), fam.Included.ToString(), fam.Expected.ToString(), fam.Status.ToString() })
                .Concat(optMetrics.Select(m => M(m, activity: false))).Concat(new[] { persisted && ow.Ce is not null && ow.Pe is not null ? (ow.Ce.Volume + ow.Pe.Volume).ToString()! : "", persisted ? fam.FamilyCount("Strict").ToString() : "", fam.FamilyCount("Ofi").ToString(), fam.FamilyCount("MicroDev").ToString(),
                    persisted ? fam.FamilyCount("Activity").ToString() : "", persisted ? greeks?.Delta.Valid.ToString() ?? "" : "", dw.CeContracts.ToString(), dw.PeContracts.ToString(), dw.Ofi5Contracts.ToString(), dw.MicroDev5Contracts.ToString(), dw.DepthEvents.ToString(), "" })));
            }
        }
    }
    Flush(date, agg);

    // ---- paper events, decisions, health and the values production logged at decision time ------------------------------------------
    var logged = new Dictionary<(int Bar, string Metric, int Window), string>();
    if (day.PaperDir is not null) PaperFromExport(date, day.PaperDir);
    if (day.ExecutionLog is not null) PaperFromLog(date, day.ExecutionLog, sid, day.PaperDir is null, logged);
    // independent check of this dataset against production values logged by the running Execution service (logs carry 6 significant digits)
    var cmp = new SortedDictionary<string, Tally>();
    foreach (var ((end, metric, w), text) in logged)
    {
        if (!barBy.ContainsKey(end) || end - w + 1 < 1 || !bandCentre.TryGetValue(end, out var k1)) continue;
        if (!double.TryParse(text, NumberStyles.Float, inv, out var value)) continue;
        var basket = BasketResolver.Resolve(expiry, k1, listed, 0);
        var row = OptionSummaryCalculator.Compute(basket, GridKind.Total, history, end).Rows.Single(x => x.Window.Bars == w);
        var f = FuturesSummaryCalculator.Compute(futBars, end).Single(x => x.Window.Bars == w);
        double? mine = metric switch
        {
            "opt.total.ofi.dir:raw" => row.Direction?.Ofi.Raw,
            "opt.total.microdev_inv.dir:raw" => row.Direction?.MicroDev.Raw is { } md ? md : null,
            "opt.total.activity.dir:raw" => persisted ? row.Direction?.Activity.Raw : null,
            "opt.total.enriched.dir:raw" => persisted ? row.Direction?.Enriched.Raw : null,
            "opt.total.price.dir:raw" => persisted ? row.Direction?.Price.Raw : null,
            "opt.total.oi.dir:raw" => persisted ? row.Direction?.Oi.Raw : null,
            "opt.total.delta.dir:raw" => persisted ? row.Greeks?.Delta.Direction.Raw : null,
            "fut.enriched:raw" => f.Enriched.Raw,
            "fut.price_change:raw" => f.Price.Raw,
            _ => null,
        };
        if (mine is null) continue;
        // the strategy metric "microdev_inv" is the sign-inverted summary MicroDev direction
        if (metric == "opt.total.microdev_inv.dir:raw") Compare6(cmp, "logged_vs_dataset_" + metric + "_negated", value, -mine.Value);
        else Compare6(cmp, "logged_vs_dataset_" + metric, value, mine.Value);
    }
    Flush(date, cmp);

    var counts = cls.Values.GroupBy(x => x.Class).ToDictionary(g => g.Key, g => g.Count());
    var grade = counts.GetValueOrDefault("outage") > 0 ? "degraded_outage" : counts.GetValueOrDefault("short_gap") > 0 ? "degraded_short_gaps" : "complete";
    sess.WriteLine(string.Join(",", date, sid, B(expiryDay), bars.Count, counts.GetValueOrDefault("clean"), counts.GetValueOrDefault("short_gap"), counts.GetValueOrDefault("outage"), counts.GetValueOrDefault("after_1530_unassessed"), zero.Count, bars.Count(b => atm.GetValueOrDefault(b.BarSeq)?.AtmStrike is null),
        firstOutage, firstNotClean is { } nc ? nc - 1 : bars[^1].BarSeq, persisted ? "all" : "futures_flow;options_L1_quotes;L5", eligible.GetValueOrDefault(1), eligible.GetValueOrDefault(3), eligible.GetValueOrDefault(5), eligible.GetValueOrDefault(10),
        day.PaperDir is null ? "service_log" : "database_export", grade));
    Console.WriteLine($"{date}: {bars.Count} bars, {contractBars.Count} option rows ({(persisted ? "persisted" : "reconstructed L1 only")}), grade {grade}");
}

// ------------------------------------------------------------------------------------------------------------------------------------
IEnumerable<string> MetricNames() => ["price", "strict", "enriched", "ofi", "microdev", "activity", "delta", "oi", "ofi5", "microdev5", "depthL5"];

string M(Metric? m, bool activity) => m is { } x ? $"{R(x.Raw)},{R(x.Num)},{R(x.Den)},{R(x.Ratio)}" : ",,,";

(Dictionary<int, FuturesMicrostructureBar> Future, Dictionary<(int, string), FuturesMicrostructureBar> Options) ReconstructLevelOne(string path, string futureToken, HashSet<string> options, List<AdaptiveFutureBarRow> bars, DateTimeOffset notBefore)
{
    var norm = new AdaptiveIncrementalTickNormalizer();
    var ticks = new Dictionary<string, List<CleanObserverTick>>(StringComparer.Ordinal);
    using (var r = new StreamReader(path))
    {
        var h = r.ReadLine()!.Split(',').Select((n, i) => (n, i)).ToDictionary(x => x.n.Trim('"'), x => x.i);
        int id = h["Id"], tk = h["Token"], ex = h["ExchangeTimestamp"], rc = h["ReceivedAt"], bp = h["bid1_price"], bq = h["bid1_qty"], ap = h["ask1_price"], aq = h["ask1_qty"];
        string? line;
        while ((line = r.ReadLine()) is not null)
        {
            var v = line.Split(',');
            var token = v[tk];
            if (token != futureToken && !options.Contains(token)) continue;
            var exchange = DateTimeOffset.Parse(v[ex], inv);
            if (exchange < notBefore) continue;
            double D(int i) => v[i].Length == 0 ? 0d : (double)decimal.Parse(v[i], inv);
            long L(int i) => v[i].Length == 0 ? 0L : long.Parse(v[i], inv);
            var raw = new ObserverRawTick(long.Parse(v[id]), exchange, DateTimeOffset.Parse(v[rc], inv), 0d, D(bp), D(ap), L(bq), L(aq), default, default);
            if (norm.Process(token, raw) is not { } clean) continue;
            if (!ticks.TryGetValue(token, out var list)) ticks[token] = list = new();
            list.Add(clean);
        }
    }

    var fut = new Dictionary<int, FuturesMicrostructureBar>();
    var opt = new Dictionary<(int, string), FuturesMicrostructureBar>();
    foreach (var token in options.Append(futureToken))
    {
        var list = ticks.GetValueOrDefault(token)?.OrderBy(t => t.AvailableAt).ThenBy(t => t.Id).ToList() ?? new();
        var tracker = new FuturesMicrostructureTracker();
        var i = 0;
        foreach (var b in bars)
        {
            while (i < list.Count && list[i].AvailableAt <= b.EndAvailableAtUtc) tracker.Observe(list[i++]);
            var m = tracker.Complete(b.StartAvailableAtUtc, b.EndAvailableAtUtc);
            if (token == futureToken) fut[b.BarSeq] = m; else opt[(b.BarSeq, token)] = m;
            tracker.ReleaseBefore(b.EndAvailableAtUtc);
        }
    }
    return (fut, opt);
}

void PaperFromExport(string date, string dir)
{
    foreach (var e in Csv.Read(Path.Combine(dir, "pev2_events.csv")))
    {
        using var j = JsonDocument.Parse(e["payload_json"]);
        var at = new DateTimeOffset(long.Parse(e["at_utc_ticks"]), TimeSpan.Zero);
        if (T(at)[..10] != date) continue;
        eventsOut.WriteLine(string.Join(",", date, "database_export", T(at), e["strategy_id"], e["config_hash"], e["bar_seq"], e["kind"], J(j, "Token"), J(j, "Quantity"), J(j, "FillPrice"), J(j, "NetPnl"), Q(J(j, "Reason")), Q(J(j, "Detail"))));
    }
    foreach (var o in Csv.Read(Path.Combine(dir, "pev2_opportunities.csv")))
    {
        if (!o["trade_date"].StartsWith(date)) continue;
        decOut.WriteLine(string.Join(",", date, "database_export", T(new DateTimeOffset(long.Parse(o["decision_utc_ticks"]), TimeSpan.Zero)), o["strategy_id"], o["bar_seq"], o["direction"], o["category_name"], o["reason"], Q(o["detail"]), o["entries_allowed"], o["in_position"]));
    }
    var health = Path.Combine(dir, "log_health.csv");
    if (File.Exists(health))
        foreach (var h in Csv.Read(health))
            if (Regex.Match(h["line"], @"^(\S+ \S+) \+05:30 \[(\w+)\] (.*)$") is { Success: true } m && m.Groups[1].Value.StartsWith(date))
                healthOut.WriteLine(string.Join(",", date, m.Groups[1].Value, h["service"], m.Groups[2].Value, Q(Cut(m.Groups[3].Value))));
}

void PaperFromLog(string date, string path, long sid, bool writePaper, Dictionary<(int, string, int), string> logged)
{
    var decision = new Regex(@"^(\S+ \S+) .*TradeDecision session=(\d+) bar=(\d+) strategy=(\S+) .*? at=\S+ direction=(\w+) category=""(\w+)"" reason=(\w+) detail=(.*?) orderEligible=.*? entriesAllowed=(\w+) .*? position=(.*?) trades=.*?conditions=(.*)$");
    var ledger = new Regex(@"^(\S+ \S+) .*Paper ledger (\w+) (\S+) bar (\d+) at \S+: (\{.*\})");
    var value = new Regex(@"((?:fut|opt)\.[a-z_.]+(?::raw)?)\[W(\d+)\]=(-?[\d.]+(?:E[+-]?\d+)?)");
    var health = new Regex(@"^(\S+ \S+) \+05:30 \[(WRN|ERR|FTL)\] (.*)$");
    foreach (var line in ReadShared(path))
    {
        if (!line.StartsWith(date)) continue;
        var m = decision.Match(line);
        if (m.Success && long.Parse(m.Groups[2].Value) == sid)
        {
            var bar = int.Parse(m.Groups[3].Value);
            if (writePaper) decOut.WriteLine(string.Join(",", date, "service_log", m.Groups[1].Value, m.Groups[4].Value, bar, m.Groups[5].Value, m.Groups[6].Value, m.Groups[7].Value, Q(m.Groups[8].Value), m.Groups[9].Value, Q(m.Groups[10].Value)));
            foreach (Match v in value.Matches(m.Groups[11].Value))
            {
                var key = (bar, v.Groups[1].Value, int.Parse(v.Groups[2].Value));
                if (!logged.ContainsKey(key)) { logged[key] = v.Groups[3].Value; loggedOut.WriteLine(string.Join(",", date, bar, m.Groups[4].Value, key.Item2, key.Item3, v.Groups[3].Value)); }
            }
            continue;
        }
        if (!writePaper) continue;
        var l = ledger.Match(line);
        if (l.Success)
        {
            using var j = JsonDocument.Parse(l.Groups[5].Value);
            eventsOut.WriteLine(string.Join(",", date, "service_log", l.Groups[1].Value, l.Groups[3].Value, "", l.Groups[4].Value, l.Groups[2].Value, J(j, "Token"), J(j, "Quantity"), J(j, "FillPrice"), J(j, "NetPnl"), Q(J(j, "Reason")), Q(J(j, "Detail"))));
            continue;
        }
        var h = health.Match(line);
        if (h.Success) healthOut.WriteLine(string.Join(",", date, h.Groups[1].Value, "Execution", h.Groups[2].Value, Q(Cut(h.Groups[3].Value))));
    }
}

static IEnumerable<string> ReadShared(string path)
{
    using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    string? l; while ((l = r.ReadLine()) is not null) yield return l;
}
static string Cut(string s) => s.Length > 300 ? s[..300] : s;
static string J(JsonDocument d, string name)
{
    foreach (var p in d.RootElement.EnumerateObject())
        if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value.ValueKind == JsonValueKind.Null ? "" : p.Value.ToString();
    return "";
}
static void Check(SortedDictionary<string, Tally> t, string name, double? a, double? b, double tol = 1e-9)
{
    if (!t.TryGetValue(name, out var x)) t[name] = x = new Tally();
    x.N++;
    var diff = a is { } av && b is { } bv ? Math.Abs(av - bv) : 0d;
    if ((a is null) != (b is null) || diff > tol) x.Bad++;
    x.Max = Math.Max(x.Max, diff);
}
static void Compare6(SortedDictionary<string, Tally> t, string name, double logged, double mine) => Check(t, name, logged, mine, Math.Max(1e-9, Math.Abs(logged) * 1e-5));
void Flush(string date, SortedDictionary<string, Tally> t) { foreach (var (n, x) in t) checks.WriteLine($"{date},{n},{x.N},{x.Bad},{R(x.Max)}"); }
DateTimeOffset Ist(string t) => new(DateTime.ParseExact(t, "yyyy-MM-dd HH:mm:ss.fff", inv), ist);
StreamWriter Out(string name, string head) { var w = new StreamWriter(Path.Combine(outDir, name), false, new UTF8Encoding(false)); w.WriteLine(head); return w; }
string T(DateTimeOffset t) => t.ToOffset(ist).ToString("yyyy-MM-dd HH:mm:ss.fff", inv);
static string R(double? v) => v is { } x ? x.ToString("R", CultureInfo.InvariantCulture) : "";
static string B(bool v) => v ? "1" : "0";
static string Q(string s) => s.IndexOfAny([',', '"', '\n']) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";

record Config(string L5Raw, string RawGaps, List<Day> Days);
record Day(string Date, string? StrikeDir, string? PaperDir, string? ExecutionLog);
record Universe(string Token, string TradingSymbol, int OptionType, double Strike, string ExpiryDate, int LotSize);
sealed class Tally { public long N, Bad; public double Max; }

static class Csv
{
    public static List<Dictionary<string, string>> Read(string path)
    {
        var rows = Parse(File.ReadAllText(path));
        var head = rows[0];
        return rows.Skip(1).Where(r => r.Count == head.Count).Select(r => head.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => r[x.i])).ToList();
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
