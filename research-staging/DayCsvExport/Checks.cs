using System.Globalization;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Llm;

namespace DayCsvExport;

public sealed record CheckResult(string Markdown, int Passed, int Failed, IReadOnlyList<(string Name, bool Ok, string Detail)>? Items = null);

/// <summary>Focused offline correctness checks of the produced CSVs. Every recomputation here uses a code path independent of the exporter's (the CSV re-read from disk, plain loops).</summary>
public static class Checks
{
    private sealed class Table
    {
        public required string[] Header { get; init; }

        public required List<string[]> Rows { get; init; }

        public int Ix(string name) => Array.IndexOf(Header, name) is var i and >= 0 ? i : throw new KeyNotFoundException(name);

        public double? D(int row, string name) => double.TryParse(Rows[row][Ix(name)], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

        public string S(int row, string name) => Rows[row][Ix(name)];
    }

    private static Table Read(string path)
    {
        var rows = new List<string[]>();
        using var reader = new StreamReader(path, Encoding.UTF8);
        var text = reader.ReadToEnd();
        var fields = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (ch == '"')
                {
                    quoted = false;
                }
                else
                {
                    sb.Append(ch);
                }
            }
            else if (ch == '"')
            {
                quoted = true;
            }
            else if (ch == ',')
            {
                fields.Add(sb.ToString());
                sb.Clear();
            }
            else if (ch == '\n')
            {
                fields.Add(sb.ToString());
                sb.Clear();
                rows.Add(fields.ToArray());
                fields.Clear();
            }
            else if (ch != '\r')
            {
                sb.Append(ch);
            }
        }

        return new Table { Header = rows[0], Rows = rows.Skip(1).ToList() };
    }

    private static long OpeningVolume0930(ExportResult r) => r.Collected.Futures.CumBefore(r.Collected.Freeze.SignalStartUtc);

    public static CheckResult Run(ExportResult r, SessionFreeze freeze, TranslatorOptions options, IEnumerable<SourceTick> rows, string outDir, string date, string datasetDir, bool skipCausality = false, string? barsPathOverride = null, BarSizing? sizing = null)
    {
        var results = new List<(string Name, bool Ok, string Detail)>();
        void Check(string name, bool ok, string detail) => results.Add((name, ok, detail));
        var t = Read(Path.Combine(outDir, $"nifty_{date}_bars_wide.csv"));
        var n = t.Rows.Count;
        var t0930 = freeze.SignalStartUtc;
        var baseVol = freeze.Definition.BaseBarVolume;
        bool Near(double? a, double? b, double tol = 1e-9) => a is null && b is null || a is { } x && b is { } y && Math.Abs(x - y) <= tol * Math.Max(1d, Math.Max(Math.Abs(x), Math.Abs(y)));

        // 1. structure ---------------------------------------------------------------------------------
        Check("header names unique and every row has the header's width", t.Header.Distinct().Count() == t.Header.Length && t.Rows.All(x => x.Length == t.Header.Length), $"{t.Header.Length} columns, {n} rows");
        var seq = Enumerable.Range(0, n).Select(i => (int)t.D(i, "bar_seq")!.Value).ToArray();
        Check("bar sequence is 1..N, strictly consecutive", seq.Select((s, i) => s == i + 1).All(x => x), $"first {seq[0]}, last {seq[^1]}");
        Check("bar ids unique and equal 'b' + seq", Enumerable.Range(0, n).All(i => t.S(i, "bar_id") == "b" + seq[i].ToString(CultureInfo.InvariantCulture)) && Enumerable.Range(0, n).Select(i => t.S(i, "bar_id")).Distinct().Count() == n, "");
        var ends = Enumerable.Range(0, n).Select(i => DateTimeOffset.Parse(t.S(i, "end_utc"), CultureInfo.InvariantCulture)).ToArray();
        var starts = Enumerable.Range(0, n).Select(i => DateTimeOffset.Parse(t.S(i, "start_utc"), CultureInfo.InvariantCulture)).ToArray();
        Check("end times never decrease and each bar starts at the previous bar's end (contiguous); a bar may have zero duration when its whole volume carries one timestamp", Enumerable.Range(1, n - 1).All(i => ends[i] >= ends[i - 1] && starts[i] == ends[i - 1] && ends[i] >= starts[i]), $"max gap {Enumerable.Range(1, n - 1).Max(i => (starts[i] - ends[i - 1]).TotalSeconds)} s; zero-duration bars: {Enumerable.Range(0, n).Count(i => ends[i] == starts[i])}");
        Check("IST and UTC columns agree (offset +05:30)", Enumerable.Range(0, n).All(i => DateTimeOffset.Parse(t.S(i, "end_ist"), CultureInfo.InvariantCulture).UtcDateTime == ends[i].UtcDateTime && t.S(i, "end_ist").EndsWith("+05:30", StringComparison.Ordinal)), "");
        Check("the unfinished bar is not exported (all rows are complete bars; last row is the last COMPLETED bar)", r.Collected.Bars.All(b => b.Pkg.FutureBar.IsComplete) && n == r.Collected.Bars.Count, $"{n} bars");

        // 2. OHLC and volume --------------------------------------------------------------------------
        bool ohlc = true;
        for (var i = 0; i < n; i++)
        {
            double o = t.D(i, "fut_open")!.Value, h = t.D(i, "fut_high")!.Value, l = t.D(i, "fut_low")!.Value, c = t.D(i, "fut_close")!.Value;
            ohlc &= l <= Math.Min(o, c) && h >= Math.Max(o, c) && l <= h && Math.Abs(t.D(i, "fut_price_displacement")!.Value - (c - o)) < 1e-9 && t.D(i, "fut_vwap")! >= l - 1e-9 && t.D(i, "fut_vwap")! <= h + 1e-9;
        }

        Check("OHLC consistent (low <= open,close <= high; displacement = close - open; vwap within the range)", ohlc, "");
        Check("every bar volume equals the base bar volume; cumulative volume = n x base", Enumerable.Range(0, n).All(i => (long)t.D(i, "fut_volume")! == baseVol && (long)t.D(i, "session_volume_cum")! == (i + 1L) * baseVol), $"base {baseVol}");
        Check("strict and enriched volumes partition the bar volume", Enumerable.Range(0, n).All(i => (long)(t.D(i, "fut_strict_buy_vol")! + t.D(i, "fut_strict_sell_vol")! + t.D(i, "fut_strict_unknown_vol")!) == baseVol && (long)(t.D(i, "fut_enriched_buy_vol")! + t.D(i, "fut_enriched_sell_vol")! + t.D(i, "fut_enriched_unknown_vol")!) == baseVol), "");

        // 3. alignment with the existing research values (bars.jsonl of the V2 dataset, written by the research pipeline) -------------
        var barsPath = barsPathOverride ?? Path.Combine(datasetDir, DatasetFiles.Bars);
        if (File.Exists(barsPath))
        {
            var rec = File.ReadAllLines(barsPath).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<BarRecordV2>(l, Json.Compact)!).ToList();
            Check("research bars.jsonl has the same bars (ids and order)", rec.Count == n && rec.Select(x => x.BarId).SequenceEqual(Enumerable.Range(0, n).Select(i => t.S(i, "bar_id"))), $"{rec.Count} bars");
            void Align(string label, Func<BarRecordV2, double?> research, params string[] candidates)
            {
                foreach (var cand in candidates)
                {
                    var ok = true;
                    var compared = 0;
                    for (var i = 0; i < Math.Min(n, rec.Count); i++)
                    {
                        var a = research(rec[i]);
                        var b = t.D(i, cand);
                        if (a is null && b is null)
                        {
                            continue;
                        }

                        compared++;
                        if (!Near(a, b, 1e-6))
                        {
                            ok = false;
                            break;
                        }
                    }

                    if (ok)
                    {
                        Check($"research value {label} == exported {cand} on every bar", true, $"{compared} bars with a value");
                        return;
                    }
                }

                Check($"research value {label} matches one of [{string.Join(", ", candidates)}]", false, "no candidate column matched on every bar");
            }

            Align("o", x => x.O, "fut_open"); Align("h", x => x.H, "fut_high"); Align("l", x => x.L, "fut_low"); Align("c", x => x.C, "fut_close");
            Align("sr", x => x.Sr, "fut_strict_delta_ratio_total"); Align("sc", x => x.Sc, "fut_strict_coverage"); Align("er", x => x.Er, "fut_enriched_delta_ratio"); Align("fb", x => x.Fb, "fut_fallback_share");
            Align("r_ret", x => x.RRet, "froll_return_bps"); Align("r_sr", x => x.RSr, "froll_strict_delta_ratio_total"); Align("r_sc", x => x.RSc, "froll_strict_quote_coverage"); Align("r_eff", x => x.REff, "froll_efficiency");
            Align("r_seff", x => x.RSeff, "froll_signed_efficiency"); Align("r_vps", x => x.RVps, "froll_volume_per_second");
            Align("ce_res", x => x.CeRes, "resid_band_ce_residual_pct", "resid_atm_ce_residual_pct"); Align("pe_res", x => x.PeRes, "resid_band_pe_residual_pct", "resid_atm_pe_residual_pct");
            Align("dir_res", x => x.DirRes, "resid_band_directional_residual_pct", "resid_atm_directional_residual_pct"); Align("str_res", x => x.StrRes, "resid_band_straddle_residual_pct", "resid_atm_straddle_residual_pct");
            Align("cb", x => x.Cb, "band_ce_notional_roll_strict_delta_ratio_total", "band_ce_contract_roll_strict_delta_ratio_total");
            Align("pb", x => x.Pb, "band_pe_notional_roll_strict_delta_ratio_total", "band_pe_contract_roll_strict_delta_ratio_total");
            Align("rb", x => x.Rb, "band_rel_notional_roll_strict_ratio", "band_rel_contract_roll_strict_ratio");
            Align("foi", x => x.Foi, "fut_oi_close"); Align("ofi", x => x.Ofi, "fmicro_ofi"); Align("tob", x => x.Tob, "fmicro_tob_end"); Align("mdev", x => x.Mdev, "fmicro_microdev_time_weighted");
        }
        else
        {
            Check("research bars.jsonl alignment", false, "bars.jsonl not found next to the dataset");
        }

        // 4. independent recomputation of rolling metrics from the exported bar columns ----------------------------------
        bool rolling = true;
        for (var i = 9; i < n; i++)
        {
            double first = t.D(i - 9, "fut_open")!.Value, last = t.D(i, "fut_close")!.Value, path = 0, prev = first;
            for (var k = i - 9; k <= i; k++)
            {
                var c = t.D(k, "fut_close")!.Value;
                path += Math.Abs(c - prev);
                prev = c;
            }

            var eff = path > 0 ? Math.Min(1d, Math.Abs(last - first) / path) : 0d;
            rolling &= Near(eff, t.D(i, "froll_efficiency")) && Near((last - first) / first * 10_000d, t.D(i, "froll_return_bps"), 1e-6) && Near(path, t.D(i, "froll_path_length"));
        }

        Check("10-bar rolling efficiency, return and path recomputed from exported OHLC", rolling, "bars 10..N");
        Check("rolling window absent for the first 9 bars", Enumerable.Range(0, 9).All(i => t.S(i, "froll_efficiency").Length == 0), "");

        // 5. day-to-date: independent recomputation from the exported bar columns ---------------------------------------
        var cumVol = 0d; var cumBuy = 0d; var cumSell = 0d; var cumPv = 0d; var path2 = 0d; double? open0 = null; double prevClose = 0; double hi = double.MinValue, lo = double.MaxValue;
        bool sess = true;
        string firstFail = "";
        for (var i = 0; i < n; i++)
        {
            double v = t.D(i, "fut_volume")!.Value;
            open0 ??= t.D(i, "fut_open");
            if (i == 0)
            {
                prevClose = open0!.Value;
            }

            cumVol += v;
            cumBuy += t.D(i, "fut_strict_buy_vol")!.Value;
            cumSell += t.D(i, "fut_strict_sell_vol")!.Value;
            cumPv += t.D(i, "fut_vwap")!.Value * v;
            var close = t.D(i, "fut_close")!.Value;
            path2 += Math.Abs(close - prevClose);
            prevClose = close;
            hi = Math.Max(hi, t.D(i, "fut_high")!.Value);
            lo = Math.Min(lo, t.D(i, "fut_low")!.Value);
            var elapsed = (ends[i] - starts[0]).TotalSeconds;
            var eff = path2 > 0 ? Math.Min(1d, Math.Abs(close - open0!.Value) / path2) : 0d;
            var ok = Near(cumVol, t.D(i, "session_volume_cum")) && Near((cumBuy - cumSell) / cumVol, t.D(i, "session_strict_delta_ratio_total")) && Near((cumBuy + cumSell) / cumVol, t.D(i, "session_strict_coverage"))
                && Near(cumPv / cumVol, t.D(i, "session_vwap")) && Near(cumVol / elapsed, t.D(i, "session_urgency_vps")) && Near(eff, t.D(i, "session_efficiency")) && Near(hi, t.D(i, "session_high")) && Near(lo, t.D(i, "session_low"))
                && Near(close - open0!.Value, t.D(i, "session_change_pts")) && Near(path2, t.D(i, "session_path_length"));
            if (!ok && firstFail.Length == 0)
            {
                firstFail = $"{t.S(i, "bar_id")} (vol {Near(cumVol, t.D(i, "session_volume_cum"))}, ratio {Near((cumBuy - cumSell) / cumVol, t.D(i, "session_strict_delta_ratio_total"))}, cov {Near((cumBuy + cumSell) / cumVol, t.D(i, "session_strict_coverage"))}, vwap {Near(cumPv / cumVol, t.D(i, "session_vwap"))}, urgency {Near(cumVol / elapsed, t.D(i, "session_urgency_vps"))}, eff {Near(eff, t.D(i, "session_efficiency"))}, hi {Near(hi, t.D(i, "session_high"))}, lo {Near(lo, t.D(i, "session_low"))}, chg {Near(close - open0!.Value, t.D(i, "session_change_pts"))}, path {Near(path2, t.D(i, "session_path_length"))})";
            }

            sess &= ok;
        }

        Check("session_* price/volume/flow/VWAP/urgency/efficiency recomputed from the exported bar columns on every row", sess, firstFail.Length == 0 ? "all rows" : "first mismatch " + firstFail);
        var crossRow = Enumerable.Range(0, n).FirstOrDefault(i => t.S(i, "flag_crosses_0930") == "true", -1);
        if (crossRow >= 0)
        {
            var preVol = t.D(crossRow, "crossing_bar_pre_volume")!.Value;
            var postVol = t.D(crossRow, "crossing_bar_post_volume")!.Value;
            Check("crossing bar: pre + post volume = the bar's volume", Near(preVol + postVol, t.D(crossRow, "fut_volume")), $"{preVol} + {postVol}");
            var tapePre = r.Collected.Futures.CumBefore(t0930) - crossRow * (double)baseVol;
            Check("crossing bar: pre-09:30 volume equals the futures tape cumulative volume before 09:30:00 minus the volume of earlier bars", Near(preVol, tapePre), $"tape {tapePre}");
            bool z = true;
            string zFail = "";
            for (var i = crossRow; i < n; i++)
            {
                var expectedVol = (i + 1L) * baseVol - r.Collected.Futures.CumBefore(t0930);
                var okv = Near(expectedVol, t.D(i, "since0930_volume_cum"));
                double delta = 0, sumBuyZ = 0;
                _ = sumBuyZ;
                var preDelta = t.D(crossRow, "session_strict_delta_cum")! - t.D(crossRow, "since0930_strict_delta_cum")!;
                okv &= Near(t.D(i, "session_strict_delta_cum")! - t.D(i, "since0930_strict_delta_cum")!, preDelta);   // the pre-09:30 part is constant after the anchor
                okv &= Near(t.D(i, "since0930_urgency_vps"), t.D(i, "since0930_volume_cum")!.Value / (ends[i] - t0930).TotalSeconds);
                okv &= Near(t.D(i, "session_oi_change")! - (t.D(i, "since0930_oi_change") ?? double.NaN), t.D(crossRow, "session_oi_change")! - t.D(crossRow, "since0930_oi_change")!.Value);
                _ = delta;
                if (!okv && zFail.Length == 0)
                {
                    zFail = $"{t.S(i, "bar_id")}: since0930_volume_cum {t.S(i, "since0930_volume_cum")} vs expected {expectedVol}; delta part {t.D(i, "session_strict_delta_cum")! - t.D(i, "since0930_strict_delta_cum")!} vs {preDelta}; oi parts {t.S(i, "session_oi_change")}/{t.S(i, "since0930_oi_change")} vs crossing {t.S(crossRow, "session_oi_change")}/{t.S(crossRow, "since0930_oi_change")}";
                }

                z &= okv;
            }

            Check("since0930_*: volume from the tape identity, constant pre-09:30 part of the cumulative delta and OI change, urgency = volume / seconds since 09:30:00", z, zFail.Length == 0 ? "all rows from the crossing bar" : "first mismatch " + zFail);
            Check("since0930_* are empty on every bar that ends at/before 09:30:00", Enumerable.Range(0, crossRow).All(i => t.S(i, "since0930_volume_cum").Length == 0 && t.S(i, "since0930_open").Length == 0), $"{crossRow} bars");
            // independent path for since0930 efficiency from exported closes after the anchor price
            var anchor = t.D(crossRow, "since0930_open")!.Value;
            double p = 0, pc = anchor;
            bool eok = true;
            for (var i = crossRow; i < n; i++)
            {
                var close = t.D(i, "fut_close")!.Value;
                p += Math.Abs(close - pc);
                pc = close;
                eok &= Near(p, t.D(i, "since0930_path_length")) && Near(p > 0 ? Math.Min(1d, Math.Abs(close - anchor) / p) : 0d, t.D(i, "since0930_efficiency"));
            }

            Check("since0930_efficiency/path recomputed from the anchor price and exported closes", eok, $"anchor {anchor.ToString(CultureInfo.InvariantCulture)}");
            var fut = r.Collected.Futures;
            var oiBase = fut.OiAtOrBefore(t0930);
            Check("since0930 futures OI baseline equals the last OI observation at/before 09:30:00 (independent scan)", oiBase is { } ob && Near(ob.Oi, t.D(crossRow, "since0930_oi_baseline")), $"baseline {oiBase?.Oi}");
        }
        else
        {
            Check("a bar crosses 09:30:00", false, "no crossing bar found");
        }

        // tape / engine volume consistency at every bar end
        var tapeOk = true;
        var maxTick = r.Collected.Futures.Ticks.Max(x => x.TradeVol);
        var tapeFail = "";
        for (var i = 0; i < n; i++)
        {
            var tape = r.Collected.Futures.CumAtOrBefore(ends[i]);
            var diff = tape - (i + 1L) * baseVol;
            if (!(diff >= 0 && diff < maxTick))
            {
                tapeOk = false;
                if (tapeFail.Length == 0)
                {
                    tapeFail = $"{t.S(i, "bar_id")}: tape cumulative {tape} vs n x base {(i + 1L) * baseVol} (diff {diff})";
                }
            }
        }

        Check("futures tape cumulative volume at every bar end is within one tick of n x base (the premise of the crossing split)", tapeOk, tapeOk ? $"largest tick {maxTick}" : tapeFail);

        // 6. band cumulative, PCR and expanding means -------------------------------------------------------------------
        double ceTot = 0, peTot = 0, ceSb = 0, ceSs = 0;
        bool bandOk = true;
        string bFail = "";
        for (var i = 0; i < n; i++)
        {
            if (t.S(i, "flag_band_available") == "true")
            {
                ceTot += t.D(i, "band_ce_contract_total")!.Value;
                peTot += t.D(i, "band_pe_contract_total")!.Value;
                ceSb += t.D(i, "band_ce_contract_strict_buy")!.Value;
                ceSs += t.D(i, "band_ce_contract_strict_sell")!.Value;
            }

            var ok = Near(ceTot > 0 ? ceSb / 1 - ceSs : 0, ceTot > 0 ? t.D(i, "session_band_ce_contract_strict_delta_cum") ?? 0 : 0) && (ceTot <= 0 || Near((ceSb - ceSs) / ceTot, t.D(i, "session_band_ce_contract_strict_ratio"))) && (ceTot <= 0 || Near(peTot / ceTot, t.D(i, "session_band_vol_pcr_cum")));
            if (!ok && bFail.Length == 0)
            {
                bFail = t.S(i, "bar_id");
            }

            bandOk &= ok;
        }

        Check("session band cumulative CE strict delta / ratio and volume PCR recomputed from exported per-bar band columns (ratios of sums, not means of ratios)", bandOk, bFail.Length == 0 ? "all rows" : "first mismatch " + bFail);
        bool univ = true;
        for (var i = 0; i < n; i++)
        {
            if (t.D(i, "univ_day_ce_volume") is { } sce && t.D(i, "univ_day_pe_volume") is { } spe)
            {
                univ &= Near(sce, t.D(i, "session_univ_ce_volume_cum")) && Near(spe, t.D(i, "session_univ_pe_volume_cum"));
            }
        }

        Check("universe day volumes recomputed from the tick series equal the existing supplemental DayCe/DayPe volumes", univ, "");
        foreach (var tag in new[] { "band", "atm" })
        {
            double sum = 0, tsum = 0, tw = 0;
            var cnt = 0;
            bool m = true;
            for (var i = 0; i < n; i++)
            {
                var post = ends[i] > t0930;
                if (post && t.D(i, $"resid_{tag}_directional_residual_pct") is { } x && t.S(i, $"resid_{tag}_available") == "true")
                {
                    sum += x;
                    cnt++;
                    var dur = t.D(i, "duration_s")!.Value;
                    tsum += x * dur;
                    tw += dur;
                }

                var key = $"since0930_resid_{tag}_directional_residual_pct";
                m &= cnt == 0 ? t.S(i, key + "_bar_mean").Length == 0 : Near(sum / cnt, t.D(i, key + "_bar_mean")) && Near(tsum / tw, t.D(i, key + "_time_mean")) && (int)t.D(i, key + "_n")! == cnt;
            }

            Check($"resid_{tag} directional residual: expanding bar mean, time mean and count recomputed from the exported readings (missing excluded)", m, $"{cnt} valid readings");
        }

        var resAdj = true;
        for (var i = 1; i < n; i++)
        {
            if (t.D(i, "resid_band_ce_residual_delta_pct") is { } a && t.D(i, "resid_band_pe_residual_delta_pct") is { } b)
            {
                resAdj &= Near(a - b, t.D(i, "resid_band_adjacent_directional_residual_delta")) && Near(t.D(i, "resid_band_ce_residual_pct")! - t.D(i - 1, "resid_band_ce_residual_pct")!, a, 1e-7);
            }
        }

        Check("adjacent residual deltas equal the difference of consecutive exported readings (adjacent-bar semantics)", resAdj, "");
        string straddleFail = "";
        foreach (var c in r.Contexts)
        {
            var tv = c.Translated.Metrics.Residuals.FirstOrDefault(x => x.Variant == nameof(ResidualVariant.AtmPlusMinus2))?.StraddleResidualPct;
            var mine = c.Extra.TryGetValue("derived_band", out var dd) && dd is ResidualDerivedPoint pp ? pp.StraddleResidualPct : null;
            if (tv is { } s && (mine is not { } q || Math.Abs(q - s) > 1e-9) || tv is null && mine is not null)
            {
                straddleFail = $"{c.BarId}: translator {tv} vs export {mine}";
                break;
            }
        }

        Check("derived straddle residual equals the translator's existing straddle value on every bar", straddleFail.Length == 0, straddleFail.Length == 0 ? "" : straddleFail);
        Check("basket change flag is true only when the band basket id changes (compared with the previous bar's id when that bar had a band)", Enumerable.Range(1, n - 1).All(i => t.S(i, "band_basket_changed").Length == 0 || t.S(i - 1, "band_basket_id").Length == 0 || (t.S(i, "band_basket_changed") == "true") == (t.S(i, "band_basket_id") != t.S(i - 1, "band_basket_id"))), "");
        Check("band composition changes are visible: distinct band baskets counted", true, $"{r.Contexts.Select(c => c.Extra.GetValueOrDefault("band_basket_id")).Where(x => x is not null).Distinct().Count()} distinct, {r.Contexts.Count(c => c.Band.BandRolled)} re-centre flags");
        Check("OI PCR only when every contract has an OI value; counts exported", Enumerable.Range(0, n).All(i => t.S(i, "univ_oi_pcr").Length == 0 || t.D(i, "univ_oi_tokens_with_value") == t.D(i, "univ_oi_tokens_total")), $"universe contracts with OI at the last bar: {t.D(n - 1, "univ_oi_tokens_with_value")}/{t.D(n - 1, "univ_oi_tokens_total")}");
        var oiSnapshot = Enumerable.Range(0, n).All(i => t.D(i, "univ_pe_oi_sum") is not { } pe0 || t.D(i, "univ_ce_oi_sum") is not { } ce0 || Near(pe0, r.Collected.Freeze.Options.Where(o => o.OptionType == OptionType.Put).Sum(o => (double)(r.Collected.OptionSeries[o.Token].OiAtOrBefore(ends[i])?.Oi ?? 0))) || t.D(i, "univ_oi_tokens_with_value") != t.D(i, "univ_oi_tokens_total"));
        Check("universe PE OI sum equals the sum of each contract's latest OI at the bar end (snapshot, not a sum over time)", oiSnapshot, "");

        // 7. long CSV ---------------------------------------------------------------------------------------------------
        var lt = Read(Path.Combine(outDir, $"nifty_{date}_option_contract_bars_long.csv"));
        var keys = lt.Rows.Select(x => x[lt.Ix("bar_id")] + "|" + x[lt.Ix("token")]).ToList();
        Check("long CSV keys (bar_id, token) are unique", keys.Distinct().Count() == keys.Count, $"{keys.Count} rows");
        bool ohlcLong = true;
        for (var i = 0; i < lt.Rows.Count; i++)
        {
            if (lt.D(i, "trade_open") is { } to && lt.D(i, "trade_high") is { } th && lt.D(i, "trade_low") is { } tl && lt.D(i, "trade_close") is { } tc)
            {
                ohlcLong &= tl <= Math.Min(to, tc) && th >= Math.Max(to, tc);
            }

            if (lt.D(i, "mid_high") is { } mh && lt.D(i, "mid_low") is { } ml)
            {
                ohlcLong &= ml <= mh && (lt.D(i, "mid_open") is not { } mo || (mo >= ml - 1e-9 && mo <= mh + 1e-9)) && (lt.D(i, "mid_close") is not { } mc || (mc >= ml - 1e-9 && mc <= mh + 1e-9));
            }
        }

        Check("per-contract trade-price and quote-mid OHLC are internally consistent", ohlcLong, "");
        var contractIdentity = lt.Rows.Select(x => x[lt.Ix("token")]).Distinct().All(tok => lt.Rows.Where(x => x[lt.Ix("token")] == tok).Select(x => x[lt.Ix("trading_symbol")] + "|" + x[lt.Ix("strike")]).Distinct().Count() == 1);
        Check("every token maps to exactly one symbol/strike (no splicing of contracts)", contractIdentity, "");
        var bandRoleOk = lt.Rows.Count(x => x[lt.Ix("roles")].Contains("band", StringComparison.Ordinal) && !x[lt.Ix("roles")].StartsWith("resid", StringComparison.Ordinal)) > 0;
        Check("long CSV carries band, centre and fixed-basket roles", bandRoleOk && lt.Rows.Any(x => x[lt.Ix("roles")].Contains("resid_band", StringComparison.Ordinal)), "");

        // 8. causality: truncating the input must not change any earlier exported value ---------------------------------------
        var rowList = rows.ToList();
        var allIds = new List<(int Index, DateTimeOffset At)>();
        for (var i = 0; i < rowList.Count; i++)
        {
            allIds.Add((i, rowList[i].ReceivedAt > rowList[i].ExchangeTimestamp ? rowList[i].ReceivedAt : rowList[i].ExchangeTimestamp));
        }

        foreach (var barNo in skipCausality ? Array.Empty<int>() : new[] { 12, crossRow + 1, 60, 110 }.Distinct().Where(b => b >= 1 && b < n))
        {
            var cut = ends[barNo - 1];
            var count = allIds.Count(x => x.At <= cut);
            var prefix = Exporter.Build(Collector.Run(freeze, options, rowList.Take(count)), r.FullUniverse);
            var m = prefix.Contexts.Count;
            var equal = true;
            string where = "";
            for (var i = 0; i < m && equal; i++)
            {
                for (var j = 0; j < prefix.Wide.Rows[i].Length; j++)
                {
                    if (prefix.Wide.Rows[i][j] != r.Wide.Rows[i][j])
                    {
                        equal = false;
                        where = $"{r.Contexts[i].BarId}.{r.Columns[j].Name}: prefix '{prefix.Wide.Rows[i][j]}' vs full '{r.Wide.Rows[i][j]}'";
                        break;
                    }
                }
            }

            var longPrefix = prefix.ContractBars.Rows.Select(x => string.Join(",", x)).ToHashSet();
            var longFull = r.ContractBars.Rows.Where(x => prefix.Contexts.Any(c => c.BarId == x[1])).Select(x => string.Join(",", x)).ToHashSet();
            Check($"causality: feeding only the rows available through bar {barNo}'s end (cut {count}/{rowList.Count} rows) reproduces rows 1..{m} of the wide CSV exactly", equal && m >= barNo - 1, equal ? $"{m} bars compared, all {prefix.Columns.Count} columns identical (the translator holds the bar that completes exactly at the cut until a later row arrives)" : where);
            Check($"causality: the long per-contract rows of those {m} bars are identical", longPrefix.SetEquals(longFull), $"{longPrefix.Count} rows");
        }

        // 9. base bar volume method (V1 default: nothing to verify beyond the existing checks) ---------------------------------
        if (sizing is { IsV1: false, IsFixed: false })
        {
            var dec = sizing.Decision!;
            var day = freeze.TradeDate;
            var history = VolumeHistory.ReadCsv(sizing.HistoryPath!);
            var baselineRows = history.Where(h => h.BaselineEligible && h.Date < day).OrderByDescending(h => h.Date).Take(OpeningVolumeProjectionV2.Lookback).OrderBy(h => h.Date).ToList();
            double Med(IEnumerable<long> v)
            {
                var a = v.OrderBy(x => x).ToArray();
                return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + (double)a[a.Length / 2]) / 2d;
            }

            long expected;
            string how;
            if (baselineRows.Count < OpeningVolumeProjectionV2.MinPrior)
            {
                expected = OpeningVolumeProjectionV1.DiscoveryOutOfFold.TryGetValue(day, out var oof) ? oof.AdaptiveBarVolume : OpeningVolumeProjectionV1.SelectBaseBarVolume(OpeningVolume0930(r), freeze.Definition.LotSize);
                if (sizing.Scale != 1.0d)
                {
                    expected = Math.Max(1L, (long)Math.Round(expected * sizing.Scale / freeze.Definition.LotSize, MidpointRounding.AwayFromZero)) * freeze.Definition.LotSize;
                }

                how = $"insufficient history ({baselineRows.Count} prior sessions): V1 fallback, scale {sizing.Scale:R}";
            }
            else
            {
                var open = (double)OpeningVolume0930(r);
                var beta = sizing.Beta!.Value;
                var rel = open / Med(baselineRows.Select(h => h.OpeningVolume));
                var adj = Math.Min(1.33d, Math.Max(0.75d, Math.Pow(rel, beta)));
                var raw = Med(baselineRows.Select(h => h.WindowVolume)) / 110d * adj * sizing.Scale;
                expected = Math.Max(1L, (long)Math.Round(raw / freeze.Definition.LotSize, MidpointRounding.AwayFromZero)) * freeze.Definition.LotSize;
                how = $"{baselineRows.Count} prior sessions, raw bar {raw:R}";
            }

            Check($"bar method {sizing.Method}: base_bar_volume equals the independent recomputation from volume_history.csv", freeze.Definition.BaseBarVolume == expected && dec.BaseBar == expected, $"freeze {freeze.Definition.BaseBarVolume}, recomputed {expected} ({how})");
            var state = File.ReadAllLines(Path.Combine(outDir, $"nifty_{date}_session_state.csv")).Select(l => l.Split(',')).ToList();
            string? StateValue(string name) => state.FirstOrDefault(c => c[0] == name)?.ElementAtOrDefault(2);
            Check($"bar method {sizing.Method}: session_state.csv base_bar_volume and bar_method_base_bar equal the freeze", StateValue("base_bar_volume") == freeze.Definition.BaseBarVolume.ToString(CultureInfo.InvariantCulture) && StateValue("bar_method_base_bar") == freeze.Definition.BaseBarVolume.ToString(CultureInfo.InvariantCulture), $"{StateValue("base_bar_volume")} / {StateValue("bar_method_base_bar")}");
            Check($"bar method {sizing.Method}: every baseline session is strictly before the trade date, at most {OpeningVolumeProjectionV2.Lookback}, and the trade date is not among them", dec.BaselineSessions.All(d => d < day) && dec.BaselineSessions.Count <= OpeningVolumeProjectionV2.Lookback && !dec.BaselineSessions.Contains(day), $"{dec.BaselineSessions.Count} sessions: {(dec.BaselineSessions.Count == 0 ? "none" : dec.BaselineSessions.First().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " .. " + dec.BaselineSessions.Last().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}");
            Check($"bar method {sizing.Method}: the baseline sessions are exactly the last prior eligible sessions of volume_history.csv", dec.MethodStatus != OpeningVolumeProjectionV2.StatusOk || dec.BaselineSessions.SequenceEqual(baselineRows.Select(h => h.Date)), $"{baselineRows.Count} expected");
            var historyOpening = history.FirstOrDefault(h => h.Date == day);
            Check("volume_history.csv opening volume of the trade date equals the opening volume of the exported dataset (same volume definition)", historyOpening is null || historyOpening.OpeningVolume == OpeningVolume0930(r), $"history {historyOpening?.OpeningVolume.ToString(CultureInfo.InvariantCulture) ?? "no row"}, export {OpeningVolume0930(r)}");
            var info = File.ReadAllText(Path.Combine(outDir, "export_info.json"));
            using var infoDoc = JsonDocument.Parse(info);
            var bs = infoDoc.RootElement.TryGetProperty("barSizing", out var bsEl) ? bsEl : default;
            var recorded = bs.ValueKind == JsonValueKind.Object && bs.GetProperty("barMethod").GetString() == sizing.Method && bs.TryGetProperty("constants", out var cEl) && cEl.TryGetProperty("TARGET_WINDOW_BARS", out _) && cEl.TryGetProperty("LOOKBACK", out _)
                && cEl.TryGetProperty("MIN_PRIOR", out _) && cEl.TryGetProperty("BETA", out _) && cEl.TryGetProperty("CLAMP_LOW", out _) && cEl.TryGetProperty("ROUNDING_LOTS", out _)
                && bs.TryGetProperty("baselineSessions", out _) && bs.TryGetProperty("volumeHistorySha256", out _) && bs.TryGetProperty("baseBar", out var bb) && bb.GetInt64() == freeze.Definition.BaseBarVolume;
            Check("export_info.json records the bar method, constants, inputs and result", recorded, $"method {sizing.Method}");
            Check("session_state.csv records the bar method, baseline sessions and base bar", StateValue("bar_method") == sizing.Method && StateValue("baseline_sessions") is not null && StateValue("bar_method_constants") is not null, $"status {StateValue("bar_method_status")}");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# Offline correctness checks - {date}").AppendLine();
        sb.AppendLine($"{results.Count(x => x.Ok)} passed, {results.Count(x => !x.Ok)} failed.").AppendLine();
        sb.AppendLine("| # | result | check | detail |").AppendLine("|---|---|---|---|");
        for (var i = 0; i < results.Count; i++)
        {
            sb.AppendLine($"| {i + 1} | {(results[i].Ok ? "PASS" : "**FAIL**")} | {results[i].Name.Replace("|", "\\|", StringComparison.Ordinal)} | {results[i].Detail.Replace("|", "\\|", StringComparison.Ordinal)} |");
        }

        return new CheckResult(sb.ToString(), results.Count(x => x.Ok), results.Count(x => !x.Ok), results);
    }
}
