using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>Everything a per-date check needs to re-run the pipeline on truncated input.</summary>
public sealed class DayRun
{
    public required DateOnly Day { get; init; }

    public required string RawDayDir { get; init; }

    public required IReadOnlyList<RawTick> Rows { get; init; }

    public required StrongHistory.Policy Policy { get; init; }

    public required IReadOnlyList<StrongHistory.PriorDay> Analysed { get; init; }

    public required string FeatureNote { get; init; }
}

/// <summary>The checks added in dataset v2 (the v1 checks live in <see cref="Checks"/>).</summary>
public static class ChecksV2
{
    private static bool Near(double? a, double? b, double tol = 1e-9) =>
        a is null && b is null || a is { } x && b is { } y && Math.Abs(x - y) <= tol * Math.Max(1d, Math.Max(Math.Abs(x), Math.Abs(y)));

    public static string Sha(CsvTable t) => Infra.Sha256Text(t.ToCsv());

    public static void Run(ExportResult r, DayRun run, string outDir, string date, bool skipCausality, List<(string Name, bool Ok, string Detail)> results, List<string> notes)
    {
        void Check(string name, bool ok, string detail) => results.Add((name, ok, detail));
        var col = r.Collected;
        var freeze = col.Freeze;
        var q = freeze.Definition.BaseBarVolume;
        var bars = col.Bars.Select(b => b.Pkg.FutureBar).ToList();
        var t = Checks.Read(Path.Combine(outDir, $"nifty_{date}_bars_wide.csv"));
        var n = t.Rows.Count;

        // ---------------------------------------------------------------- bars
        Check($"fixed clock: every completed bar holds exactly {q} and the model is {AdaptiveFixedClockV1.ModelVersion}", bars.All(b => b.IsComplete && b.Volume == q) && freeze.Definition.BaseBarVolume == AdaptiveFixedClockV1.BarVolume, $"{bars.Count} bars");
        var starts0 = bars.Count > 0 ? bars[0].StartAvailableAtUtc : freeze.OpenUtc;
        Check("bars are contiguous: every bar starts at the previous bar's end", Enumerable.Range(1, bars.Count - 1).All(i => bars[i].StartAvailableAtUtc == bars[i - 1].EndAvailableAtUtc), $"first bar starts {Infra.IstText(starts0)}");
        var zero = bars.Count(b => b.DurationSeconds <= 0d);
        Check("zero-duration bars are reported (flag_zero_duration) and not repaired", Enumerable.Range(0, n).Count(i => t.S(i, "flag_zero_duration") == "true") == zero, $"{zero} zero-duration bars");

        // independent allocation of the futures trade tape to Q-sized containers (no code shared with the exact bar builder)
        var (allocated, partialAlloc, acc, _, _) = Tape.Allocate(col.Futures, freeze.OpenUtc, q);
        var vol = partialAlloc?.Volume ?? 0;
        Check("volume conservation: completed bars x Q + the unfinished remainder == the accepted futures tape (independently allocated)", bars.Count * q + col.Partial.AccumulatedVolume == acc && vol == col.Partial.AccumulatedVolume, $"{bars.Count} x {q} + {col.Partial.AccumulatedVolume} = {bars.Count * q + col.Partial.AccumulatedVolume} vs tape {acc}; independent remainder {vol}");
        var allocOk = allocated.Count == bars.Count;
        var allocWhere = "";
        for (var i = 0; i < Math.Min(allocated.Count, bars.Count) && allocOk; i++)
        {
            var a = allocated[i];
            var b = bars[i];
            if (!(a.Volume == b.Volume && a.Open == b.Open && a.High == b.High && a.Low == b.Low && a.Close == b.Close && Math.Abs(a.PriceVolume / a.Volume - b.Vwap) < 1e-9 && a.Updates == b.TradeUpdates && a.StrictBuy == b.StrictBuyVolume && a.StrictSell == b.StrictSellVolume
                  && a.StrictUnknown == b.StrictUnknownVolume && a.EnrichedBuy == b.EnrichedBuyVolume && a.EnrichedSell == b.EnrichedSellVolume && a.EnrichedUnknown == b.EnrichedUnknownVolume && a.FirstId == b.FirstSourceTickId && a.LastId == b.LastSourceTickId
                  && a.Start == b.StartAvailableAtUtc && a.End == b.EndAvailableAtUtc))
            {
                allocOk = false;
                allocWhere = $" first difference at bar {i + 1}";
            }
        }

        Check("independent allocation reproduces the engine's bars (count, OHLC, VWAP, flow splits, tick ids, start/end)", allocOk, $"{allocated.Count} independent vs {bars.Count} engine bars{allocWhere}");

        // ---------------------------------------------------------------- Dashboard parity for the futures ratio cells (CSV -> persisted-row projections -> Dashboard class -> compared with the exported cells)
        bool parity = true;
        string parityWhere = "";
        for (var i = 0; i < n && parity; i++)
        {
            var bar = new AdaptiveFutureBarRow
            {
                BarSeq = (int)t.D(i, "bar_seq")!.Value, StartAvailableAtUtc = DateTimeOffset.Parse(t.S(i, "start_utc"), CultureInfo.InvariantCulture), EndAvailableAtUtc = DateTimeOffset.Parse(t.S(i, "end_utc"), CultureInfo.InvariantCulture),
                Volume = (long)t.D(i, "fut_volume")!.Value, StrictDelta = (long)t.D(i, "fut_strict_delta")!.Value, EnrichedDelta = (long)t.D(i, "fut_enriched_delta")!.Value,
                EnrichedBuyVolume = (long)t.D(i, "fut_enriched_buy_vol")!.Value, EnrichedSellVolume = (long)t.D(i, "fut_enriched_sell_vol")!.Value, EnrichedUnknownVolume = (long)t.D(i, "fut_enriched_unknown_vol")!.Value,
            };
            AdaptiveFuturesSupplementalRow? micro = t.S(i, "flag_micro_available") == "true"
                ? new AdaptiveFuturesSupplementalRow
                {
                    MetricsVersion = FuturesMicrostructureBar.MetricsVersion, BarSeq = bar.BarSeq,
                    TobTimeWeighted = t.D(i, "fmicro_tob_time_weighted"), MicroDevTimeWeighted = t.D(i, "fmicro_microdev_time_weighted"), TobUsableSeconds = t.D(i, "fmicro_tob_usable_s") ?? 0d,
                    MicroDevUsableSeconds = t.D(i, "fmicro_microdev_usable_s") ?? 0d, Ofi = t.D(i, "fmicro_ofi") is { } of ? (long)of : null, GrossOfi = t.D(i, "fmicro_gross_ofi") is { } gf ? (long)gf : null,
                }
                : null;
            var built = FuturesRatios.Build(bar, micro);
            foreach (var (tag, part) in new[] { ("strict", built.Strict), ("enriched", built.Enriched), ("microdev", built.MicroDev), ("ofi", built.Ofi) })
            {
                var ok = Near(part.Raw, t.D(i, $"fratio_{tag}_raw")) && Near(part.Num, t.D(i, $"fratio_{tag}_num")) && Near(part.Den, t.D(i, $"fratio_{tag}_den")) && Near(part.Ratio, t.D(i, $"fratio_{tag}_pct"));
                // the exported ratio also equals the plain formula from the exported numerator and denominator
                ok &= t.D(i, $"fratio_{tag}_pct") is not { } pct || t.D(i, $"fratio_{tag}_num") is not { } num || t.D(i, $"fratio_{tag}_den") is not { } den || Near(num / den * 100d, pct);
                if (!ok)
                {
                    parity = false;
                    parityWhere = $"{t.S(i, "bar_id")} {tag}";
                    break;
                }
            }
        }

        Check("Dashboard parity (futures grid): Strict, Enriched, MicroDev and OFI cells (raw, numerator, denominator, ratio) equal FuturesRatios.Build re-run on the values read back from the CSV, on every row (<= 1e-9)", parity, parity ? $"{n} rows x 4 cells" : "first mismatch " + parityWhere);
        Check("MicroDev ratio == time-weighted TOB x 100 and OFI ratio == NetOFI / GrossOFI (the documented definitions)", Enumerable.Range(0, n).All(i =>
            (t.D(i, "fratio_microdev_pct") is not { } mp || Near(mp, t.D(i, "fmicro_tob_time_weighted") * 100d)) && (t.D(i, "fratio_ofi_pct") is not { } op || Near(op, t.D(i, "fmicro_ofi") / t.D(i, "fmicro_gross_ofi") * 100d))), "");

        // DAY AVG (futures grid): SUM(num)/SUM(den) rebuilt from the exported per-bar numerators and denominators; residual DAY AVG = mean of the exported available readings
        bool dayOk = true;
        string dayWhere = "";
        foreach (var tag in new[] { "strict", "enriched", "ofi", "microdev" })
        {
            double sn = 0, sd = 0;
            for (var i = 0; i < n && dayOk; i++)
            {
                if (t.D(i, $"fratio_{tag}_num") is { } nn && t.D(i, $"fratio_{tag}_den") is { } dd && dd > 0d)
                {
                    sn += nn;
                    sd += dd;
                }

                var expectedNum = sd > 0d ? sn : (double?)null;
                var expectedDen = sd > 0d ? sd : (double?)null;
                if (!Near(expectedNum, t.D(i, $"dayavg_fut_{tag}_num")) || !Near(expectedDen, t.D(i, $"dayavg_fut_{tag}_den")) || !Near(sd > 0d ? sn / sd * 100d : null, t.D(i, $"dayavg_fut_{tag}_pct")))
                {
                    dayOk = false;
                    dayWhere = $"{t.S(i, "bar_id")} {tag}";
                }
            }
        }

        foreach (var tag in new[] { "atm", "band" })
        {
            double sum = 0;
            var cnt = 0;
            for (var i = 0; i < n && dayOk; i++)
            {
                if (t.S(i, $"resid_{tag}_available") == "true" && t.D(i, $"resid_{tag}_directional_residual_pct") is { } v)
                {
                    sum += v;
                    cnt++;
                }

                if (!Near(cnt > 0 ? sum / cnt : null, t.D(i, $"dayavg_resid_{tag}_directional_pct")) || (int)(t.D(i, $"dayavg_resid_{tag}_available_rows") ?? 0) != cnt)
                {
                    dayOk = false;
                    dayWhere = $"{t.S(i, "bar_id")} resid_{tag}";
                }
            }
        }

        Check("Dashboard DAY AVG rows (futures Strict / Enriched / MicroDev / OFI as SUM(num)/SUM(den); residual directional mean and count) recomputed independently from the exported per-bar columns on every row", dayOk, dayOk ? $"{n} rows" : "first mismatch " + dayWhere);

        // ---------------------------------------------------------------- fixed-strike direction parity and long-file agreement
        var lt = Checks.Read(Path.Combine(outDir, $"nifty_{date}_option_contract_bars_long.csv"));
        var ft = Checks.Read(Path.Combine(outDir, $"nifty_{date}_fixed_strike_direction.csv"));
        var pt = Checks.Read(Path.Combine(outDir, $"nifty_{date}_premium_band_coverage.csv"));
        Check("long file: one row per completed bar x recorded weekly contract, unique (bar_seq, token)", lt.Rows.Count == bars.Count * OptionLong.Recorded(col).Count && lt.Rows.Select(x => x[lt.Ix("bar_seq")] + "|" + x[lt.Ix("token")]).Distinct().Count() == lt.Rows.Count, $"{lt.Rows.Count} rows = {bars.Count} bars x {OptionLong.Recorded(col).Count} contracts");
        Check("long file: header width equals every row width (no misaligned cells)", lt.Rows.All(x => x.Length == lt.Header.Length) && OptionLong.Header.Length == lt.Header.Length, $"{lt.Header.Length} columns");

        // side path == engine for every universe contract and every bar
        var universe = freeze.Options.Where(x => r.SidePath.ContainsKey(x.Token)).ToList();
        int mismatches = 0, compared = 0;
        string sideWhere = "";
        for (var k = 0; k < r.Contexts.Count; k++)
        {
            var engine = r.Contexts[k].Pkg.OptionStrikes?.ToDictionary(x => x.Token, StringComparer.Ordinal) ?? new Dictionary<string, OptionStrikeBarMetrics>();
            foreach (var inst in universe)
            {
                compared++;
                if (!engine.TryGetValue(inst.Token, out var e) || !Equals(e, r.SidePath[inst.Token][k]))
                {
                    mismatches++;
                    if (sideWhere.Length == 0)
                    {
                        sideWhere = $"bar {k + 1} token {inst.Token}";
                    }
                }
            }
        }

        Check("side path (out-of-universe computation with the same classes) reproduces the engine's option-strike-v2 output EXACTLY for every universe contract on every bar", mismatches == 0, $"{compared} contract-bars compared, {mismatches} mismatches {sideWhere}".Trim());
        Check("long file: the independently computed trade volume / strict / enriched flows equal option-strike-v2 (TotalQuantity, StrictBuy/Sell, EnrichedBuy/Sell) on every row", Enumerable.Range(0, lt.Rows.Count).All(i =>
            lt.D(i, "os2_total_quantity") is not { } tq || (Near(tq, lt.D(i, "trade_volume")) && Near(lt.D(i, "os2_strict_buy"), lt.D(i, "strict_buy_vol")) && Near(lt.D(i, "os2_strict_sell"), lt.D(i, "strict_sell_vol")) && Near(lt.D(i, "os2_enriched_buy"), lt.D(i, "enriched_buy_vol")) && Near(lt.D(i, "os2_enriched_sell"), lt.D(i, "enriched_sell_vol")))), "");
        Check("long file: premium_in_100_150 is exactly 100 <= ask_end <= 150 (inclusive) and empty when there is no two-sided quote", Enumerable.Range(0, lt.Rows.Count).All(i =>
            lt.D(i, "ask_end") is { } ask ? lt.S(i, "premium_in_100_150") == (ask >= 100d && ask <= 150d ? "true" : "false") : lt.S(i, "premium_in_100_150").Length == 0), "");
        Check("long file: dte_days is constant and equals expiry date - trade date", lt.Rows.All(x => x[lt.Ix("dte_days")] == (freeze.WeeklyOptionExpiry.DayNumber - freeze.TradeDate.DayNumber).ToString(CultureInfo.InvariantCulture)), "");
        Check("long file: depth imbalance columns equal the plain formula from the exported five levels", Enumerable.Range(0, lt.Rows.Count).All(i =>
        {
            if (lt.D(i, "depth_bid_qty_l1") is null)
            {
                return lt.S(i, "depth_imbalance_d5").Length == 0;
            }

            double Cum(string side, int levels) => Enumerable.Range(1, levels).Sum(L => lt.D(i, $"depth_{side}_qty_l{L}")!.Value);
            double? Imb(int d) => Cum("bid", d) + Cum("ask", d) > 0 ? (Cum("bid", d) - Cum("ask", d)) / (Cum("bid", d) + Cum("ask", d)) : null;
            return Near(Imb(1), lt.D(i, "depth_imbalance_d1")) && Near(Imb(3), lt.D(i, "depth_imbalance_d3")) && Near(Imb(5), lt.D(i, "depth_imbalance_d5"));
        }), "");

        // Dashboard parity of CORE DIRECTION / OPTION CONTEXT: rebuild the stored rows from the long CSV, re-run the selection state machine and the Dashboard classes, compare every cell
        var catalog = FixedStrike.Catalog(freeze);
        var strikeRows = new List<AdaptiveOptionStrikeBarRow>();
        for (var i = 0; i < lt.Rows.Count; i++)
        {
            if (lt.S(i, "os2_total_quantity").Length == 0 && lt.S(i, "os2_price_end").Length == 0 && lt.S(i, "os2_oi_end").Length == 0 && lt.S(i, "os2_tob_usable_s").Length == 0)
            {
                // the engine emits a row for every contract; an all-empty row is still a row (quantities are 0, not empty), so only skip when the columns are absent
            }

            if (lt.S(i, "os2_total_quantity").Length == 0)
            {
                continue;
            }

            strikeRows.Add(new AdaptiveOptionStrikeBarRow
            {
                BarSeq = (int)lt.D(i, "bar_seq")!.Value, MetricsVersion = OptionStrikeBarMetrics.MetricsVersion, EndAvailableAtUtc = DateTimeOffset.Parse(lt.S(i, "end_ist"), CultureInfo.InvariantCulture),
                Expiry = DateOnly.ParseExact(lt.S(i, "expiry"), "yyyy-MM-dd", CultureInfo.InvariantCulture), Strike = lt.D(i, "strike")!.Value, Side = lt.S(i, "side") == "CE" ? OptionType.Call : OptionType.Put,
                Token = lt.S(i, "token"), TradingSymbol = lt.S(i, "trading_symbol"), PriceStart = lt.D(i, "os2_price_start"), PriceEnd = lt.D(i, "os2_price_end"), PriceChange = lt.D(i, "os2_price_change"),
                TotalQuantity = (long)lt.D(i, "os2_total_quantity")!.Value, StrictBuy = (long)lt.D(i, "os2_strict_buy")!.Value, StrictSell = (long)lt.D(i, "os2_strict_sell")!.Value, StrictUnknown = (long)lt.D(i, "os2_strict_unknown")!.Value,
                StrictDelta = (long)lt.D(i, "os2_strict_delta")!.Value, EnrichedBuy = (long)lt.D(i, "os2_enriched_buy")!.Value, EnrichedSell = (long)lt.D(i, "os2_enriched_sell")!.Value, EnrichedUnknown = (long)lt.D(i, "os2_enriched_unknown")!.Value,
                EnrichedDelta = (long)lt.D(i, "os2_enriched_delta")!.Value, TradeUpdates = (long)lt.D(i, "os2_trade_updates")!.Value, OiStart = lt.D(i, "os2_oi_start") is { } a ? (long)a : null, OiEnd = lt.D(i, "os2_oi_end") is { } b ? (long)b : null,
                OiDelta = lt.D(i, "os2_oi_delta") is { } cc ? (long)cc : null, IvStart = lt.D(i, "os2_iv_start"), IvEnd = lt.D(i, "os2_iv_end"), IvChange = lt.D(i, "os2_iv_change"), ActivityPerSecond = lt.D(i, "os2_activity_per_s"),
                QuoteAgeEndSeconds = lt.D(i, "os2_quote_age_end_s"), TobTimeWeighted = lt.D(i, "os2_tob_time_weighted"), MicroDevTimeWeighted = lt.D(i, "os2_microdev_time_weighted"), TobUsableSeconds = lt.D(i, "os2_tob_usable_s"),
                NetOfi = lt.D(i, "os2_net_ofi") is { } d ? (long)d : null, GrossOfi = lt.D(i, "os2_gross_ofi") is { } e2 ? (long)e2 : null, OfiTransitions = lt.D(i, "os2_ofi_transitions") is { } f ? (int)f : null,
                DeltaStart = lt.D(i, "os3_delta_start"), DeltaEnd = lt.D(i, "os3_delta_end"), DeltaChange = lt.D(i, "os3_delta_change"),
                VegaStart = lt.D(i, "os3_vega_start"), VegaEnd = lt.D(i, "os3_vega_end"), VegaChange = lt.D(i, "os3_vega_change"),
            });
        }

        var barList = Enumerable.Range(0, n).Select(i => ((int)t.D(i, "bar_seq")!.Value, DateTimeOffset.Parse(t.S(i, "end_utc"), CultureInfo.InvariantCulture))).ToList();
        var selection = new FixedStrikeSelection();
        bool dirOk = true;
        string dirWhere = "";
        var cellsCompared = 0;
        for (var i = 0; i < n && dirOk; i++)
        {
            var centre = t.D(i, "band_center_strike") is { } cs && t.S(i, "flag_band_available") == "true" ? cs : (double?)null;
            selection.OnCompletedBar(barList[i].Item1, centre);
            foreach (var (prefix, strike) in new[] { ("auto_", selection.SelectedStrike), ("f0930_", ft.D(i, "f0930_strike")) })
            {
                var contract = strike is { } s ? catalog.Find(s) : null;
                CoreDirectionRow? core = null;
                OptionContextRow? ctx = null;
                List<object?>? dayAvg = null;
                if (contract is not null)
                {
                    var mine = strikeRows.Where(x => x.Strike == contract.Strike).ToList();
                    var history = FixedStrikeProjection.Assemble(catalog, contract, barList.Take(i + 1).ToList(), mine, AdaptiveFixedClockV1.RollingWindowBars);
                    var row = history.Rows.First(x => x.BarSeq == barList[i].Item1);
                    core = OptionDirectionRatios.Core(row);
                    ctx = OptionDirectionRatios.Context(row.Ce, row.Pe);
                    dayAvg = FixedStrike.DayCells(new FixedStrike.BarResult(strike, row, core, ctx, null, history)).ToList();
                }

                if (prefix == "f0930_" && ft.D(i, "f0930_strike") is null)
                {
                    core = null;
                    ctx = null;
                }

                var none = RatioPart.None;
                var empty = new SideDirection(none, none, none);
                var expectedSides = new Dictionary<string, SideDirection>
                {
                    ["core_price"] = core?.Price ?? empty, ["core_roll_price"] = core?.RollPrice ?? empty, ["core_strict"] = core?.Strict ?? empty, ["core_enriched"] = core?.Enriched ?? empty, ["core_oi"] = core?.Oi ?? empty,
                    ["core_microdev"] = core?.MicroDev ?? empty, ["core_ofi"] = core?.Ofi ?? empty, ["ctx_iv"] = ctx?.Iv ?? empty, ["ctx_activity"] = ctx?.Activity ?? empty,
                };
                foreach (var (key, sd) in expectedSides)
                {
                    foreach (var (side, part) in new[] { ("ce", sd.Ce), ("pe", sd.Pe), ("dir", sd.Direction) })
                    {
                        var stem = $"{prefix}{key}_{side}_";
                        cellsCompared += 4;
                        if (!(Near(part.Raw, ft.D(i, stem + "raw")) && Near(part.Num, ft.D(i, stem + "num")) && Near(part.Den, ft.D(i, stem + "den")) && Near(part.Ratio, ft.D(i, stem + "pct"))))
                        {
                            dirOk = false;
                            dirWhere = $"{t.S(i, "bar_id")} {stem}";
                        }
                    }
                }

                if (prefix == "f0930_" && ft.D(i, "f0930_strike") is null)
                {
                    dayAvg = null;
                }

                var dayNames = ft.Header.Where(h => h.StartsWith(prefix + "dayavg_", StringComparison.Ordinal)).ToArray();
                var expectedDay = dayAvg ?? FixedStrike.DayCells(new FixedStrike.BarResult(null, null, null, null, null)).ToList();
                for (var d = 0; d < dayNames.Length; d++)
                {
                    cellsCompared++;
                    var exp = expectedDay[d] is double dv ? (double?)dv : expectedDay[d] is long lv ? lv : null;
                    if (!Near(exp, ft.D(i, dayNames[d])))
                    {
                        dirOk = false;
                        dirWhere = $"{t.S(i, "bar_id")} {dayNames[d]}";
                        break;
                    }
                }

                if (prefix == "auto_" && !Near(selection.SelectedStrike, ft.D(i, "auto_strike")))
                {
                    dirOk = false;
                    dirWhere = $"{t.S(i, "bar_id")} auto strike";
                }
            }
        }

        Check("Dashboard parity (fixed strike): CORE DIRECTION (Price, Roll dPx, Strict, Enriched, OI PE-CE, MicroDev, OFI), OPTION CONTEXT (IV, Activity) and DAY AVG cells for the Auto-Follow strike and the 09:30 frozen strike equal FixedStrikeSelection + FixedStrikeProjection + OptionDirectionRatios re-run on the per-contract rows read back from the CSV (<= 1e-9)", dirOk, dirOk ? $"{n} bars, {cellsCompared} cells" : "first mismatch " + dirWhere);
        var causalFrozen = Enumerable.Range(0, n).All(i => ft.D(i, "f0930_strike") is null || DateTimeOffset.Parse(t.S(i, "end_utc"), CultureInfo.InvariantCulture) > freeze.SignalStartUtc);
        Check("the 09:30 frozen strike is empty on every bar that ended at/before 09:30:00 (the engine freezes it only after 09:30) and constant afterwards", causalFrozen && ft.Rows.Select((_, i) => ft.D(i, "f0930_strike")).Where(x => x is not null).Distinct().Count() <= 1, $"{ft.Rows.Count(x => x[ft.Ix("f0930_strike")].Length > 0)} bars with the frozen strike");

        // ---------------------------------------------------------------- premium band coverage recomputed from the long file
        bool pbOk = true;
        string pbWhere = "";
        var longByBar = Enumerable.Range(0, lt.Rows.Count).GroupBy(i => lt.S(i, "bar_seq")).ToDictionary(g => g.Key, g => g.ToList());
        for (var i = 0; i < pt.Rows.Count && pbOk; i++)
        {
            var seq = pt.S(i, "bar_seq");
            foreach (var side in new[] { "ce", "pe" })
            {
                var eligible = longByBar[seq].Where(k => lt.S(k, "side") == side.ToUpperInvariant() && lt.S(k, "premium_band_eligible") == "true").ToList();
                var best = eligible.OrderBy(k => Math.Abs(lt.D(k, "ask_end")!.Value - 125d)).ThenBy(k => lt.D(k, "strike")!.Value).FirstOrDefault(-1);
                var exportedCount = (int)pt.D(i, $"{side}_eligible")!.Value;
                var ok = exportedCount == eligible.Count && (eligible.Count == 0 ? pt.S(i, $"{side}_closest_token").Length == 0 && pt.S(i, $"{side}_none_reason").Length > 0 : pt.S(i, $"{side}_closest_token") == lt.S(best, "token") && Near(pt.D(i, $"{side}_closest_ask"), lt.D(best, "ask_end")) && pt.S(i, $"{side}_none_reason").Length == 0);
                if (!ok)
                {
                    pbOk = false;
                    pbWhere = $"bar {seq} {side}";
                    break;
                }
            }
        }

        Check("premium band coverage: eligible counts, the contract closest to 125 and the none-reason recomputed from the long file (ask in [100,150], quote <= 5 s old, latest tick two-sided)", pbOk, pbOk ? $"{pt.Rows.Count} bars x CE/PE" : "first mismatch " + pbWhere);

        // ---------------------------------------------------------------- Strong / Weak policy
        var policy = run.Policy;
        var prior = run.Analysed.Where(x => x.Day < run.Day).OrderBy(x => x.Day).TakeLast(AdaptiveFixedClockV1.MaxHistoryDaysToRebuild).Where(x => x.Eligible).ToList();
        Check("Strong threshold uses ONLY prior dates (every pool date < the trade date, the date itself is never in its pool)", policy.PoolDates.All(d => d < run.Day) && !policy.PoolDates.Contains(run.Day), $"{policy.PoolDates.Count} pool dates{(policy.PoolDates.Count > 0 ? ", latest " + Infra.Date(policy.PoolDates.Max()) : "")}");
        var expectedThreshold = prior.Count >= AdaptiveFixedClockV1.MinimumPriorSessionsForStrongThreshold ? AdaptiveWeak2Classifier.ComputeStrongThreshold(prior.SelectMany(x => x.AbsRatios)) : (double?)null;
        Check("Strong threshold equals the independent recomputation (quantile 2/3 of the pooled |StrictDeltaRatioTotal| of the eligible prior dates; minimum 10 eligible prior dates)", Near(expectedThreshold, freeze.StrongThreshold, 1e-12), $"eligible prior dates {prior.Count}, threshold {freeze.StrongThreshold?.ToString("R", CultureInfo.InvariantCulture) ?? "uncalibrated"}");
        if (freeze.StrongThreshold is null)
        {
            Check("uncalibrated date: no Strong/Weak labels (every state Normal, never strong) and an empty threshold", Enumerable.Range(0, n).All(i => t.S(i, "froll_state").Length == 0 || t.S(i, "froll_state") == "Normal") && Enumerable.Range(0, n).All(i => t.S(i, "froll_is_strong") != "true") && Enumerable.Range(0, n).All(i => t.S(i, "strong_threshold").Length == 0 && t.S(i, "strong_status") == "uncalibrated"), "");
        }
        else
        {
            Check("calibrated date: the exported threshold is identical on every row and labels follow the classifier (is_strong == |rolling strict ratio| >= the threshold AND price direction == strict-delta direction != 0)", Enumerable.Range(0, n).All(i => Near(freeze.StrongThreshold, t.D(i, "strong_threshold"), 1e-12) && t.S(i, "strong_status") == "calibrated")
                && Enumerable.Range(0, n).All(i => t.D(i, "froll_abs_strict_delta_ratio_total") is not { } a || (t.S(i, "froll_is_strong") == "true") == (Math.Round(a, 6, MidpointRounding.ToEven) >= freeze.StrongThreshold && t.D(i, "froll_price_direction") is { } pd && pd != 0 && pd == t.D(i, "froll_strict_delta_direction"))), "");
        }

        var self = run.Analysed.FirstOrDefault(x => x.Day == run.Day);
        var engineRatios = r.Contexts.Where(c => c.Roll is not null).Select(c => c.Roll!.StrictDeltaRatioTotal).ToList();
        Check("the history rebuild (futures-only, as production seeds prior days) reproduces this date's own engine rolling |StrictDeltaRatioTotal| exactly (so a later date pools exactly what the engine produced)", self is not null && self.RawRatios.SequenceEqual(engineRatios), $"{engineRatios.Count} rolling states");

        // ---------------------------------------------------------------- basis / spot / vix
        if (freeze.SpotToken is not null)
        {
            var usable = Enumerable.Range(0, n).Count(i => t.S(i, "basis_status") == "Usable");
            Check("basis columns are populated on a date with spot ticks (Usable boundaries have basis_start, basis_end and basis_delta; others carry a reason)", usable > 0 && Enumerable.Range(0, n).All(i => t.S(i, "basis_status") == "Usable" ? t.S(i, "basis_delta").Length > 0 && t.S(i, "basis_unavailable_reason").Length == 0 : t.S(i, "basis_unavailable_reason").Length > 0), $"{usable}/{n} bars with a usable basis");
        }
        else
        {
            Check("no spot on this date: every basis column is empty and each row says why", Enumerable.Range(0, n).All(i => t.S(i, "basis_delta").Length == 0 && t.S(i, "basis_unavailable_reason").Length > 0), "");
        }

        Check("VIX columns: age is non-negative and the change equals vix_end - vix_start", Enumerable.Range(0, n).All(i => (t.D(i, "vix_age_end_s") is not { } age || age >= 0) && (t.D(i, "vix_change") is not { } ch || Near(ch, t.D(i, "vix_end") - t.D(i, "vix_start")))), $"{Enumerable.Range(0, n).Count(i => t.S(i, "vix_end").Length > 0)}/{n} bars with a VIX value");

        // ---------------------------------------------------------------- persisted adaptive-observer sessions (read-only, optional)
        var (persisted, skipped) = AdaptiveCompare.CompareAsync(r, run.Day).GetAwaiter().GetResult();
        foreach (var p in persisted)
        {
            Check(p.Name, p.Ok, p.Detail);
        }

        if (skipped is not null)
        {
            notes.Add("Comparison with a persisted " + AdaptiveFixedClockV1.ModelVersion + " session SKIPPED: " + skipped + ".");
        }

        // ---------------------------------------------------------------- determinism and causality (re-run the full pipeline)
        var hashes = new[] { Sha(r.Wide), Sha(r.ContractBars), Sha(r.Baskets), Sha(r.FixedStrikeTable), Sha(r.PremiumBandTable), Sha(r.FuturesDepth5), Sha(r.OptionsDepth5) };
        var again = Exporter.Build(Replay.Run(freeze, run.Rows));
        var hashes2 = new[] { Sha(again.Wide), Sha(again.ContractBars), Sha(again.Baskets), Sha(again.FixedStrikeTable), Sha(again.PremiumBandTable), Sha(again.FuturesDepth5), Sha(again.OptionsDepth5) };
        Check("determinism: a second full replay of the frozen input yields byte-identical tables (wide, long, baskets, fixed-strike, premium band)", hashes.SequenceEqual(hashes2), string.Join(' ', hashes.Select(x => x[..8])));
        if (!skipCausality)
        {
            var ends = Enumerable.Range(0, n).Select(i => DateTimeOffset.Parse(t.S(i, "end_utc"), CultureInfo.InvariantCulture)).ToArray();
            var crossRow = Enumerable.Range(0, n).FirstOrDefault(i => t.S(i, "flag_crosses_0930") == "true", -1);
            var rng = new Random(date.Aggregate(17, (h, ch) => unchecked((h * 31) + ch)) ^ 0x5eed);       // a stable seed: string.GetHashCode is randomized per process
            var cuts = new List<int> { 12 };
            if (crossRow >= 0)
            {
                cuts.Add(crossRow + 1);
            }

            cuts.AddRange(Enumerable.Range(0, 3).Select(_ => rng.Next(13, Math.Max(14, n - 1))));
            foreach (var barNo in cuts.Distinct().Where(b => b >= 1 && b < n).OrderBy(b => b))
            {
                var cut = ends[barNo - 1];
                var prefix = Exporter.Build(Replay.Run(freeze, run.Rows, cut));
                var m = prefix.Contexts.Count;
                var equal = m >= barNo;
                var where = equal ? "" : $"prefix replay produced only {m} bars";
                void Compare(string label, CsvTable full, CsvTable pre, Func<string[], string> bar)
                {
                    var fullByBar = full.Rows.GroupBy(bar).ToDictionary(g => g.Key, g => g.Select(x => string.Join(",", x)).ToList());
                    foreach (var g in pre.Rows.GroupBy(bar))
                    {
                        if (!fullByBar.TryGetValue(g.Key, out var f) || !f.SequenceEqual(g.Select(x => string.Join(",", x))))
                        {
                            equal = false;
                            where = $"{label} bar {g.Key}";
                            var fullRow = full.Rows.FirstOrDefault(x => bar(x) == g.Key);
                            var preRow = g.First();
                            for (var j = 0; fullRow is not null && j < Math.Min(fullRow.Length, preRow.Length); j++)
                            {
                                if (fullRow[j] != preRow[j])
                                {
                                    where += $" column {full.Header.ElementAtOrDefault(j)}: prefix '{preRow[j]}' vs full '{fullRow[j]}'";
                                    break;
                                }
                            }

                            return;
                        }
                    }
                }

                if (equal)
                {
                    Compare("wide", r.Wide, prefix.Wide, x => x[Array.IndexOf(r.Wide.Header.ToArray(), "bar_seq")]);
                    Compare("long", r.ContractBars, prefix.ContractBars, x => x[Array.IndexOf(OptionLong.Header, "bar_seq")]);
                    Compare("fixed_strike", r.FixedStrikeTable, prefix.FixedStrikeTable, x => x[Array.IndexOf(r.FixedStrikeTable.Header.ToArray(), "bar_seq")]);
                    Compare("premium_band", r.PremiumBandTable, prefix.PremiumBandTable, x => x[Array.IndexOf(PremiumBand.Header, "bar_seq")]);
                    Compare("futures_depth5", r.FuturesDepth5, prefix.FuturesDepth5, x => x[2]);
                    Compare("options_depth5", r.OptionsDepth5, prefix.OptionsDepth5, x => x[2]);
                }

                Check($"causality: feeding only the rows available through bar {barNo}'s end ({Infra.IstText(cut)[11..19]} IST) reproduces rows 1..{m} of the wide, long, fixed-strike, premium-band and depth5 files exactly (every column)", equal, equal ? $"{m} bars, {prefix.Columns.Count} wide columns, identical" : where);
            }
        }
    }
}
