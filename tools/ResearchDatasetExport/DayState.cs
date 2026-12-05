using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>
/// STRICTLY CAUSAL day-to-date context. <see cref="Advance"/> is called once per completed bar, in order, and reads only (a) the bars up to and including the current one and
/// (b) recorded ticks with availability at or before the current bar's end. No later row can change an earlier value (checked by truncating the input and comparing).
/// <para><c>session_*</c> = from the first completed bar (regular session opening, 09:15). <c>since0930_*</c> = from 09:30:00 IST. A bar that crosses 09:30:00 is split on the futures trade tape
/// (cumulative-volume slices, exact: pre + post = the bar's own totals); sub-bar facts that the bar-level sidecars cannot split (book metrics, option band flows) start with the first bar that
/// STARTS at or after 09:30:00 and say so in the dictionary.</para>
/// </summary>
public sealed class DayState
{
    private readonly Collected _col;
    private readonly DateTimeOffset _t0930;
    private readonly long _base;
    private readonly (long CumStart, TickRec Tick)[] _trades;

    // session accumulators
    private long _sVol, _sBuy, _sSell, _sUnk, _eBuy, _eSell, _eUnk, _sUpd;
    private double _sPv, _sPath;
    private double? _sOpen, _sHigh, _sLow, _sPrevClose;
    private DateTimeOffset? _sFirstStart;
    private int _sBars;
    private long? _sOiStart;

    // since-09:30 accumulators
    private long _zVol, _zBuy, _zSell, _zUnk, _zeBuy, _zeSell, _zeUnk, _zUpd;
    private double _zPv, _zPath;
    private double? _zOpen, _zHigh, _zLow, _zPrevClose;
    private int _zBars;
    private long? _zOiBaseline;
    private DateTimeOffset? _zOiBaselineAt;

    // microstructure (bar level)
    private double _sOfi, _zOfi, _sTobW, _sTobS, _zTobW, _zTobS, _sMdW, _sMdS, _zMdW, _zMdS, _sValid, _sInvalid, _zValid, _zInvalid;
    private int _sOfiBars, _zOfiBars;

    // changing band (bar level)
    private readonly Dictionary<string, double> _sBand = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _zBand = new(StringComparer.Ordinal);
    private int _sBandBars, _zBandBars, _sRecentres, _zRecentres;
    private readonly HashSet<string> _sBaskets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _zBaskets = new(StringComparer.Ordinal);

    // residual / IV expanding means
    private readonly Dictionary<string, (double Sum, double TimeSum, double TimeW, int N)> _means = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResidualReadingPoint> _prevResidual = new(StringComparer.Ordinal);

    public DayState(Collected col)
    {
        _col = col;
        _t0930 = col.Freeze.SignalStartUtc;
        _base = col.Freeze.Definition.BaseBarVolume;
        _trades = BuildTrades(col.Futures);
    }

    private static (long, TickRec)[] BuildTrades(Series futures)
    {
        var list = new List<(long, TickRec)>();
        long cum = 0;
        foreach (var t in futures.Ticks)
        {
            if (t.TradeVol > 0)
            {
                list.Add((cum, t));
                cum += t.TradeVol;
            }
        }

        return list.ToArray();
    }

    private sealed class Slice
    {
        public long Vol, StrictBuy, StrictSell, StrictUnk, EnrBuy, EnrSell, EnrUnk;
        public long Updates;
        public double Pv;
        public double? High, Low, First, Last;
    }

    /// <summary>Totals of the tape volume in (<paramref name="fromExclusive"/>, <paramref name="toInclusive"/>] cumulative contracts (a trade straddling a boundary is split pro rata, classification unchanged).</summary>
    private Slice TapeSlice(long fromExclusive, long toInclusive)
    {
        var s = new Slice();
        if (toInclusive <= fromExclusive)
        {
            return s;
        }

        // binary search for the first trade whose end > fromExclusive
        int lo = 0, hi = _trades.Length - 1, first = _trades.Length;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var (cs, t) = _trades[mid];
            if (cs + t.TradeVol > fromExclusive)
            {
                first = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        for (var i = first; i < _trades.Length; i++)
        {
            var (cs, t) = _trades[i];
            if (cs >= toInclusive)
            {
                break;
            }

            var v = Math.Min(cs + t.TradeVol, toInclusive) - Math.Max(cs, fromExclusive);
            if (v <= 0)
            {
                continue;
            }

            s.Vol += v;
            s.Updates++;
            s.Pv += v * t.Last;
            s.High = s.High is null ? t.Last : Math.Max(s.High.Value, t.Last);
            s.Low = s.Low is null ? t.Last : Math.Min(s.Low.Value, t.Last);
            s.First ??= t.Last;
            s.Last = t.Last;
            switch (t.Strict)
            {
                case ObserverTradeSide.Buy: s.StrictBuy += v; break;
                case ObserverTradeSide.Sell: s.StrictSell += v; break;
                default: s.StrictUnk += v; break;
            }

            switch (t.Enriched)
            {
                case ObserverTradeSide.Buy: s.EnrBuy += v; break;
                case ObserverTradeSide.Sell: s.EnrSell += v; break;
                default: s.EnrUnk += v; break;
            }
        }

        return s;
    }

    /// <summary>The exact pre/post-09:30 split of the crossing bar, or null when the bar does not cross.</summary>
    private (Slice Pre, Slice Post, long PreVol)? Split(ExactAdaptiveBar bar)
    {
        if (!(bar.StartAvailableAtUtc < _t0930 && bar.EndAvailableAtUtc > _t0930))
        {
            return null;
        }

        var l = (bar.BarSeq - 1L) * _base;
        var u = bar.BarSeq * _base;
        var v0 = Math.Clamp(_col.Futures.CumBefore(_t0930), l, u);
        return (TapeSlice(l, v0), TapeSlice(v0, u), v0 - l);
    }

    public void Advance(BarCtx c)
    {
        var bar = c.Bar;
        var d = c.Day;
        var isPre = bar.EndAvailableAtUtc <= _t0930;
        var crossing = Split(bar);
        var startsPost = bar.StartAvailableAtUtc >= _t0930;

        // ---------------- session accumulation (bar level, exact)
        _sFirstStart ??= bar.StartAvailableAtUtc;
        _sOpen ??= bar.Open;
        _sHigh = _sHigh is null ? bar.High : Math.Max(_sHigh.Value, bar.High);
        _sLow = _sLow is null ? bar.Low : Math.Min(_sLow.Value, bar.Low);
        _sVol += bar.Volume;
        _sUpd += bar.TradeUpdates;
        _sBuy += bar.StrictBuyVolume;
        _sSell += bar.StrictSellVolume;
        _sUnk += bar.StrictUnknownVolume;
        _eBuy += bar.EnrichedBuyVolume;
        _eSell += bar.EnrichedSellVolume;
        _eUnk += bar.EnrichedUnknownVolume;
        _sPv += bar.Vwap * bar.Volume;
        _sPath += Math.Abs(bar.Close - (_sPrevClose ?? _sOpen!.Value));
        _sPrevClose = bar.Close;
        _sBars++;
        _sOiStart ??= bar.OiOpen;

        // ---------------- since-09:30 accumulation (crossing bar split on the tape)
        long postVol = 0;
        if (!isPre)
        {
            if (crossing is { } x)
            {
                var post = x.Post;
                postVol = bar.Volume - x.PreVol;
                _zOpen ??= post.First ?? bar.Open;
                _zHigh = post.High is null ? _zHigh : (_zHigh is null ? post.High : Math.Max(_zHigh.Value, post.High.Value));
                _zLow = post.Low is null ? _zLow : (_zLow is null ? post.Low : Math.Min(_zLow.Value, post.Low.Value));
                _zVol += postVol;
                _zUpd += post.Updates;
                _zBuy += bar.StrictBuyVolume - x.Pre.StrictBuy;
                _zSell += bar.StrictSellVolume - x.Pre.StrictSell;
                _zUnk += bar.StrictUnknownVolume - x.Pre.StrictUnk;
                _zeBuy += bar.EnrichedBuyVolume - x.Pre.EnrBuy;
                _zeSell += bar.EnrichedSellVolume - x.Pre.EnrSell;
                _zeUnk += bar.EnrichedUnknownVolume - x.Pre.EnrUnk;
                _zPv += bar.Vwap * bar.Volume - x.Pre.Pv;
            }
            else
            {
                postVol = bar.Volume;
                _zOpen ??= bar.Open;
                _zHigh = _zHigh is null ? bar.High : Math.Max(_zHigh.Value, bar.High);
                _zLow = _zLow is null ? bar.Low : Math.Min(_zLow.Value, bar.Low);
                _zVol += bar.Volume;
                _zUpd += bar.TradeUpdates;
                _zBuy += bar.StrictBuyVolume;
                _zSell += bar.StrictSellVolume;
                _zUnk += bar.StrictUnknownVolume;
                _zeBuy += bar.EnrichedBuyVolume;
                _zeSell += bar.EnrichedSellVolume;
                _zeUnk += bar.EnrichedUnknownVolume;
                _zPv += bar.Vwap * bar.Volume;
            }

            _zPath += Math.Abs(bar.Close - (_zPrevClose ?? _zOpen!.Value));
            _zPrevClose = bar.Close;
            _zBars++;
            if (_zOiBaseline is null && _col.Futures.OiAtOrBefore(_t0930) is { } b0)
            {
                _zOiBaseline = b0.Oi;
                _zOiBaselineAt = b0.At;
            }
        }

        // ---------------- futures prefixed outputs
        void Emit(string p, long vol, long buy, long sell, long unk, long eBuy, long eSell, long eUnk, long upd, double pv, double? open, double? high, double? low, double path, double? close, int bars, DateTimeOffset? start, bool has)
        {
            object? V(Func<object?> f) => has ? f() : null;
            d[p + "open"] = V(() => open);
            d[p + "high"] = V(() => high);
            d[p + "low"] = V(() => low);
            d[p + "close"] = V(() => close);
            d[p + "change_pts"] = V(() => close - open);
            d[p + "range"] = V(() => high - low);
            d[p + "close_location"] = V(() => high - low > 0 ? (close - low) / (high - low) : null);
            d[p + "return_bps"] = V(() => open is > 0 ? (close - open) / open * 10_000d : null);
            d[p + "vwap"] = V(() => vol > 0 ? pv / vol : null);
            d[p + "volume_cum"] = V(() => vol);
            d[p + "trade_updates_cum"] = V(() => upd);
            d[p + "bars_completed"] = V(() => bars);
            var elapsed = start is { } st ? (bar.EndAvailableAtUtc - st).TotalSeconds : (double?)null;
            d[p + "elapsed_s"] = V(() => elapsed);
            d[p + "urgency_vps"] = V(() => elapsed is > 0 ? vol / elapsed : null);
            d[p + "strict_buy_cum"] = V(() => buy);
            d[p + "strict_sell_cum"] = V(() => sell);
            d[p + "strict_unknown_cum"] = V(() => unk);
            d[p + "strict_delta_cum"] = V(() => buy - sell);
            d[p + "strict_delta_ratio_total"] = V(() => vol > 0 ? (double)(buy - sell) / vol : null);
            d[p + "strict_coverage"] = V(() => vol > 0 ? (double)(buy + sell) / vol : null);
            d[p + "enriched_buy_cum"] = V(() => eBuy);
            d[p + "enriched_sell_cum"] = V(() => eSell);
            d[p + "enriched_unknown_cum"] = V(() => eUnk);
            d[p + "enriched_delta_cum"] = V(() => eBuy - eSell);
            d[p + "enriched_delta_ratio"] = V(() => vol > 0 ? (double)(eBuy - eSell) / vol : null);
            d[p + "fallback_share"] = V(() => vol > 0 ? (double)(unk - eUnk) / vol : null);
            d[p + "path_length"] = V(() => path);
            var eff = open is { } o && close is { } cl && path > 0 ? Math.Min(1d, Math.Abs(cl - o) / path) : 0d;
            d[p + "efficiency"] = V(() => eff);
            d[p + "signed_efficiency"] = V(() => open is { } o2 && close is { } c2 ? Math.Sign(c2 - o2) * eff : null);
        }

        Emit("session_", _sVol, _sBuy, _sSell, _sUnk, _eBuy, _eSell, _eUnk, _sUpd, _sPv, _sOpen, _sHigh, _sLow, _sPath, _sPrevClose, _sBars, _sFirstStart, true);
        var hasZ = !isPre;
        Emit("since0930_", _zVol, _zBuy, _zSell, _zUnk, _zeBuy, _zeSell, _zeUnk, _zUpd, _zPv, _zOpen, _zHigh, _zLow, _zPath, _zPrevClose, _zBars, _t0930, hasZ);
        d["since0930_crossing_bar_split"] = hasZ ? (crossing is not null ? $"split on the futures trade tape: pre-09:30 {crossing.Value.PreVol} contracts, post-09:30 {postVol} contracts" : "no crossing bar at or before this bar") : null;
        if (crossing is { } xx)
        {
            d["crossing_bar_pre_volume"] = xx.PreVol;
            d["crossing_bar_post_volume"] = bar.Volume - xx.PreVol;
        }

        // futures OI
        d["session_oi_start"] = _sOiStart;
        d["session_oi_change"] = _sOiStart is { } s0 && bar.OiClose is { } s1 ? s1 - s0 : null;
        d["since0930_oi_baseline"] = hasZ ? _zOiBaseline : null;
        d["since0930_oi_baseline_observed_ist"] = hasZ && _zOiBaselineAt is { } at ? Fmt.Ist8601(at) : null;
        d["since0930_oi_change"] = hasZ && _zOiBaseline is { } z0 && bar.OiClose is { } z1 ? z1 - z0 : null;

        // ---------------- microstructure
        var m = c.Micro;
        if (m is not null)
        {
            if (m.Ofi is { } ofi)
            {
                _sOfi += ofi;
                _sOfiBars++;
                if (startsPost)
                {
                    _zOfi += ofi;
                    _zOfiBars++;
                }
            }

            if (m.TobTimeWeighted is { } tw && m.TobUsableSeconds > 0)
            {
                _sTobW += tw * m.TobUsableSeconds;
                _sTobS += m.TobUsableSeconds;
                if (startsPost)
                {
                    _zTobW += tw * m.TobUsableSeconds;
                    _zTobS += m.TobUsableSeconds;
                }
            }

            if (m.MicroDevTimeWeighted is { } mw && m.MicroDevUsableSeconds > 0)
            {
                _sMdW += mw * m.MicroDevUsableSeconds;
                _sMdS += m.MicroDevUsableSeconds;
                if (startsPost)
                {
                    _zMdW += mw * m.MicroDevUsableSeconds;
                    _zMdS += m.MicroDevUsableSeconds;
                }
            }

            _sValid += m.ValidBookSeconds;
            _sInvalid += m.InvalidBookSeconds;
            if (startsPost)
            {
                _zValid += m.ValidBookSeconds;
                _zInvalid += m.InvalidBookSeconds;
            }
        }

        d["session_ofi_cum"] = _sOfiBars > 0 ? _sOfi : null;
        d["session_ofi_bars"] = _sOfiBars;
        d["session_tob_time_mean"] = _sTobS > 0 ? _sTobW / _sTobS : null;
        d["session_microdev_time_mean"] = _sMdS > 0 ? _sMdW / _sMdS : null;
        d["session_valid_book_share"] = _sValid + _sInvalid > 0 ? _sValid / (_sValid + _sInvalid) : null;
        d["since0930_ofi_cum"] = hasZ && _zOfiBars > 0 ? _zOfi : null;
        d["since0930_ofi_bars"] = hasZ ? _zOfiBars : null;
        d["since0930_tob_time_mean"] = hasZ && _zTobS > 0 ? _zTobW / _zTobS : null;
        d["since0930_microdev_time_mean"] = hasZ && _zMdS > 0 ? _zMdW / _zMdS : null;
        d["since0930_valid_book_share"] = hasZ && _zValid + _zInvalid > 0 ? _zValid / (_zValid + _zInvalid) : null;
        d["since0930_micro_scope"] = hasZ ? "bars that START at or after 09:30:00 only (the crossing bar's book metrics cannot be split)" : null;

        // ---------------- changing band
        var call = c.Band.Call;
        var put = c.Band.Put;
        var basketId = c.Extra.TryGetValue("band_basket_id", out var bid) ? bid as string : null;
        if (call is not null && put is not null)
        {
            void Add(Dictionary<string, double> dict, string key, double v) => dict[key] = dict.GetValueOrDefault(key) + v;
            foreach (var (dict, on) in new[] { (_sBand, true), (_zBand, startsPost) })
            {
                if (!on)
                {
                    continue;
                }

                foreach (var (side, x) in new[] { ("ce", call), ("pe", put) })
                {
                    Add(dict, $"{side}_contract_total", x.ContractTotalQuantity);
                    Add(dict, $"{side}_contract_strict_buy", x.ContractStrictBuy);
                    Add(dict, $"{side}_contract_strict_sell", x.ContractStrictSell);
                    Add(dict, $"{side}_contract_enriched_delta", x.ContractEnrichedDelta);
                    Add(dict, $"{side}_contract_enriched_total", x.ContractEnrichedBuy + x.ContractEnrichedSell + x.ContractEnrichedUnknown);
                    Add(dict, $"{side}_notional_total", x.NotionalTotal);
                    Add(dict, $"{side}_notional_strict_buy", x.NotionalStrictBuy);
                    Add(dict, $"{side}_notional_strict_sell", x.NotionalStrictSell);
                    Add(dict, $"{side}_notional_enriched_delta", x.NotionalEnrichedDelta);
                    Add(dict, $"{side}_notional_enriched_total", x.NotionalEnrichedBuy + x.NotionalEnrichedSell + x.NotionalEnrichedUnknown);
                }
            }

            _sBandBars++;
            if (c.Band.BandRolled)
            {
                _sRecentres++;
            }

            if (basketId is not null)
            {
                _sBaskets.Add(basketId);
            }

            if (startsPost)
            {
                _zBandBars++;
                if (c.Band.BandRolled)
                {
                    _zRecentres++;
                }

                if (basketId is not null)
                {
                    _zBaskets.Add(basketId);
                }
            }
        }

        void BandOut(string p, Dictionary<string, double> sums, int bars, int recentres, HashSet<string> baskets, bool on)
        {
            d[p + "band_bars_used"] = on ? bars : null;
            d[p + "band_recentres_count"] = on ? recentres : null;
            d[p + "band_distinct_baskets"] = on ? baskets.Count : null;
            double G(string k) => sums.GetValueOrDefault(k);
            foreach (var side in new[] { "ce", "pe" })
            {
                foreach (var meas in new[] { "contract", "notional" })
                {
                    var tot = G($"{side}_{meas}_total");
                    var sb = G($"{side}_{meas}_strict_buy");
                    var ss = G($"{side}_{meas}_strict_sell");
                    var ed = G($"{side}_{meas}_enriched_delta");
                    var et = G($"{side}_{meas}_enriched_total");
                    var has = on && bars > 0;
                    d[$"{p}band_{side}_{meas}_total_cum"] = has ? tot : null;
                    d[$"{p}band_{side}_{meas}_strict_delta_cum"] = has ? sb - ss : null;
                    d[$"{p}band_{side}_{meas}_strict_ratio"] = has && tot > 0 ? (sb - ss) / tot : null;
                    d[$"{p}band_{side}_{meas}_strict_coverage"] = has && tot > 0 ? (sb + ss) / tot : null;
                    d[$"{p}band_{side}_{meas}_enriched_delta_cum"] = has ? ed : null;
                    d[$"{p}band_{side}_{meas}_enriched_ratio"] = has && et > 0 ? ed / et : null;
                }
            }

            foreach (var meas in new[] { "contract", "notional" })
            {
                d[$"{p}band_rel_{meas}_strict_ratio"] = d[$"{p}band_ce_{meas}_strict_ratio"] is double a && d[$"{p}band_pe_{meas}_strict_ratio"] is double b ? a - b : null;
                d[$"{p}band_rel_{meas}_enriched_ratio"] = d[$"{p}band_ce_{meas}_enriched_ratio"] is double a2 && d[$"{p}band_pe_{meas}_enriched_ratio"] is double b2 ? a2 - b2 : null;
            }

            var ce = G("ce_contract_total");
            var pe = G("pe_contract_total");
            d[p + "band_vol_pcr_cum"] = on && bars > 0 && ce > 0 ? pe / ce : null;
        }

        BandOut("session_", _sBand, _sBandBars, _sRecentres, _sBaskets, true);
        BandOut("since0930_", _zBand, _zBandBars, _zRecentres, _zBaskets, hasZ);
        d["since0930_band_scope"] = hasZ ? "bars that START at or after 09:30:00 only; the band is a CHANGING basket (cumulative sums of whichever contracts formed the band on each bar)" : null;

        // band OI snapshot and same-token change since 09:30
        d["band_oi_pcr_close"] = call?.OiClose is { } ceOi && put?.OiClose is { } peOi && ceOi > 0 ? (double)peOi / ceOi : null;
        if (hasZ && c.Band.Selection is { } sel)
        {
            long? Change(IEnumerable<ObserverOptionInstrument> tokens)
            {
                long total = 0;
                foreach (var t in tokens)
                {
                    var s = _col.OptionSeries[t.Token];
                    if (s.OiAtOrBefore(bar.EndAvailableAtUtc) is not { } now || s.OiAtOrBefore(_t0930) is not { } then)
                    {
                        return null;
                    }

                    total += now.Oi - then.Oi;
                }

                return total;
            }

            d["since0930_band_ce_oi_change_same_tokens"] = Change(sel.Calls);
            d["since0930_band_pe_oi_change_same_tokens"] = Change(sel.Puts);
        }
        else
        {
            d["since0930_band_ce_oi_change_same_tokens"] = null;
            d["since0930_band_pe_oi_change_same_tokens"] = null;
        }

        // ---------------- observer universe and fixed baskets: latest OI per token (snapshots, never summed over time) and traded volume from the tick series
        var universe = _col.Freeze.Options;
        OiAgg(d, "univ_", universe.Where(o => o.OptionType == OptionType.Call), universe.Where(o => o.OptionType == OptionType.Put), bar.EndAvailableAtUtc, hasZ);
        var anchor = bar.EndAvailableAtUtc > _t0930 ? _col.Freeze.ResidualAnchor : null;       // the fixed baskets are known only after the engine froze the anchor (first input after 09:30:00)
        if (anchor is not null)
        {
            OiAgg(d, "resid_band_", anchor.Calls.Select(x => x.Instrument), anchor.Puts.Select(x => x.Instrument), bar.EndAvailableAtUtc, hasZ);
            OiAgg(d, "resid_atm_", anchor.Calls.Where(x => x.IsCenterStrike).Select(x => x.Instrument), anchor.Puts.Where(x => x.IsCenterStrike).Select(x => x.Instrument), bar.EndAvailableAtUtc, hasZ);
        }

        double UniVol(OptionType t, DateTimeOffset at) => universe.Where(o => o.OptionType == t).Sum(o => (double)_col.OptionSeries[o.Token].CumAtOrBefore(at));
        double UniVolBefore(OptionType t, DateTimeOffset at) => universe.Where(o => o.OptionType == t).Sum(o => (double)_col.OptionSeries[o.Token].CumBefore(at));
        var ceV = UniVol(OptionType.Call, bar.EndAvailableAtUtc);
        var peV = UniVol(OptionType.Put, bar.EndAvailableAtUtc);
        d["session_univ_ce_volume_cum"] = ceV;
        d["session_univ_pe_volume_cum"] = peV;
        d["session_univ_vol_pcr"] = ceV > 0 ? peV / ceV : null;
        if (hasZ)
        {
            var ceZ = ceV - UniVolBefore(OptionType.Call, _t0930);
            var peZ = peV - UniVolBefore(OptionType.Put, _t0930);
            d["since0930_univ_ce_volume_cum"] = ceZ;
            d["since0930_univ_pe_volume_cum"] = peZ;
            d["since0930_univ_vol_pcr"] = ceZ > 0 ? peZ / ceZ : null;
        }

        // ---------------- expanding means (valid completed-bar readings only)
        void Mean(string key, double? v)
        {
            if (v is not { } x || !double.IsFinite(x))
            {
                return;
            }

            var cur = _means.GetValueOrDefault(key);
            _means[key] = (cur.Sum + x, cur.TimeSum + x * bar.DurationSeconds, cur.TimeW + bar.DurationSeconds, cur.N + 1);
        }

        foreach (var (variant, tag) in new[] { (ResidualVariant.Atm, "atm"), (ResidualVariant.AtmPlusMinus2, "band") })
        {
            if (isPre)
            {
                break;                                                  // since-09:30 means only contain bar-end readings from bars that end after 09:30:00
            }

            var r = Columns.Resid(c, variant);
            var derived = c.Extra.TryGetValue("derived_" + tag, out var dv) ? dv as ResidualDerivedPoint : null;
            if (r?.Reading is { } rd)
            {
                Mean($"resid_{tag}_ce_residual_pct", rd.CEResidualPct);
                Mean($"resid_{tag}_pe_residual_pct", rd.PEResidualPct);
                Mean($"resid_{tag}_directional_residual_pct", rd.DirectionalResidualPct);
                Mean($"resid_{tag}_common_residual_pct", rd.CommonResidualPct);
                Mean($"resid_{tag}_straddle_residual_pct", derived?.StraddleResidualPct);
            }
        }

        if (!isPre && c.Supp is { UnavailableReason: null } sp)
        {
            Mean("centre_ce_iv_end", sp.CeIvEnd);
            Mean("centre_pe_iv_end", sp.PeIvEnd);
            Mean("centre_iv_skew_end", sp.IvSkewEnd);
        }

        foreach (var (key, v) in _means)
        {
            d[$"since0930_{key}_bar_mean"] = v.N > 0 ? v.Sum / v.N : null;
            d[$"since0930_{key}_time_mean"] = v.TimeW > 0 ? v.TimeSum / v.TimeW : null;
            d[$"since0930_{key}_n"] = v.N;
        }
    }

    private void OiAgg(Dictionary<string, object?> d, string p, IEnumerable<ObserverOptionInstrument> calls, IEnumerable<ObserverOptionInstrument> puts, DateTimeOffset at, bool hasZ)
    {
        var cl = calls.ToList();
        var pl = puts.ToList();
        (long Sum, int N) Latest(List<ObserverOptionInstrument> xs, DateTimeOffset t)
        {
            long sum = 0;
            var n = 0;
            foreach (var x in xs)
            {
                if (_col.OptionSeries[x.Token].OiAtOrBefore(t) is { } o)
                {
                    sum += o.Oi;
                    n++;
                }
            }

            return (sum, n);
        }

        var ce = Latest(cl, at);
        var pe = Latest(pl, at);
        var complete = ce.N == cl.Count && pe.N == pl.Count && cl.Count > 0;
        d[p + "ce_oi_sum"] = ce.N > 0 ? ce.Sum : null;
        d[p + "pe_oi_sum"] = pe.N > 0 ? pe.Sum : null;
        d[p + "oi_tokens_with_value"] = ce.N + pe.N;
        d[p + "oi_tokens_total"] = cl.Count + pl.Count;
        d[p + "oi_pcr"] = complete && ce.Sum > 0 ? (double)pe.Sum / ce.Sum : null;
        if (hasZ)
        {
            var ce0 = Latest(cl, _t0930);
            var pe0 = Latest(pl, _t0930);
            var comp0 = complete && ce0.N == cl.Count && pe0.N == pl.Count;
            d[p + "ce_oi_change_since0930"] = comp0 ? ce.Sum - ce0.Sum : null;
            d[p + "pe_oi_change_since0930"] = comp0 ? pe.Sum - pe0.Sum : null;
        }
        else
        {
            d[p + "ce_oi_change_since0930"] = null;
            d[p + "pe_oi_change_since0930"] = null;
        }
    }

    // ------------------------------------------------------------------ column definitions
    public static List<Col> BuildColumns(SessionFreeze freeze)
    {
        var cols = new List<Col>();
        const string src = "derived for this export (DayState); inputs are the existing bar/rolling/sidecar values and recorded ticks";

        void D(string name, string family, string scope, string def, string units, string window, string identity, string weighting, string missing, string? key = null, string kind = "derived-new", string day = "")
        {
            var k = key ?? name;
            cols.Add(new Col
            {
                Name = name,
                Family = "day-to-date",
                Kind = kind,
                Scope = scope,
                Definition = def,
                Units = units,
                Window = window,
                Identity = identity,
                Weighting = weighting,
                Missing = missing,
                Source = src,
                DayTreatment = day.Length > 0 ? day : "this is the day-to-date metric",
                Get = c => c.Day.TryGetValue(k, out var v) ? v : null,
            });
            _ = family;
        }

        var fid = "futures " + freeze.FutureToken;
        foreach (var (p, scope, anchor, win, miss) in new[]
        {
            ("session_", "session-expanding", "regular session opening (first completed bar, 09:15)", "from the first completed bar through this bar's end", "never empty after the first bar"),
            ("since0930_", "since0930-expanding", "09:30:00 IST anchor (the crossing bar is split on the futures trade tape)", "from 09:30:00 through this bar's end", "empty on bars that end at or before 09:30:00"),
        })
        {
            void P(string suffix, string def, string units, string weighting = "n/a", string? missingOverride = null)
                => D(p + suffix, "day-to-date", scope, def, units, win, fid, weighting, missingOverride ?? miss);

            P("open", p == "session_" ? "First trade price of the session (open of the first completed bar)." : "First futures trade price at/after 09:30:00 (tape for a crossing bar, else the open of the first bar starting at/after 09:30).", "index points");
            P("high", "Running highest bar high " + (p == "session_" ? "since the session open." : "since 09:30 (crossing bar: tape trades after 09:30:00 only)."), "index points");
            P("low", "Running lowest bar low since the anchor.", "index points");
            P("close", "Close of the current bar (running close).", "index points");
            P("change_pts", "current close - anchor open.", "index points");
            P("range", "running high - running low.", "index points");
            P("close_location", "(close - low)/(high - low) of the running range; empty if the range is zero.", "ratio 0..1");
            P("return_bps", "(close - open)/open x 10,000.", "basis points");
            P("vwap", "Volume-weighted average price since the anchor = sum(bar vwap x volume)/sum(volume) (crossing bar: post-09:30 part = bar value minus tape pre-09:30 part).", "index points", "volume");
            P("volume_cum", "Cumulative futures volume since the anchor.", "contracts");
            P("trade_updates_cum", "Cumulative trade updates since the anchor.", "count");
            P("bars_completed", "Completed bars counted since the anchor (since0930: includes the crossing bar's post-09:30 part).", "bars");
            P("elapsed_s", p == "session_" ? "Wall seconds from the first bar's start to this bar's end (includes any gap between bars; here bars are contiguous)." : "Wall seconds from 09:30:00 to this bar's end.", "seconds");
            P("urgency_vps", "Urgency = cumulative volume / elapsed seconds (NOT an average of bar urgencies).", "contracts/second", "time (elapsed seconds)");
            P("strict_buy_cum", "Cumulative strict-buy volume.", "contracts");
            P("strict_sell_cum", "Cumulative strict-sell volume.", "contracts");
            P("strict_unknown_cum", "Cumulative strict-unclassified volume.", "contracts");
            P("strict_delta_cum", "Cumulative strict buy - sell volume.", "contracts");
            P("strict_delta_ratio_total", "Cumulative strict delta / cumulative volume (recomputed from the cumulative numerator and denominator).", "ratio", "volume");
            P("strict_coverage", "(cumulative strict buy + sell)/cumulative volume.", "ratio 0..1", "volume");
            P("enriched_buy_cum", "Cumulative enriched-buy volume.", "contracts");
            P("enriched_sell_cum", "Cumulative enriched-sell volume.", "contracts");
            P("enriched_unknown_cum", "Cumulative enriched-unclassified volume.", "contracts");
            P("enriched_delta_cum", "Cumulative enriched buy - sell volume.", "contracts");
            P("enriched_delta_ratio", "Cumulative enriched delta / cumulative volume.", "ratio", "volume");
            P("fallback_share", "(cumulative strict unknown - enriched unknown)/cumulative volume.", "ratio", "volume");
            P("path_length", "Sum of |close-to-close moves| over completed bars from the anchor open (bar-close path, the same granularity as the 10-bar rolling efficiency).", "index points");
            P("efficiency", "min(1, |close - open| / path length) from the anchor; 0 if the path is zero.", "ratio 0..1");
            P("signed_efficiency", "sign(close - open) x efficiency.", "ratio -1..+1");
        }

        D("since0930_crossing_bar_split", "day-to-date", "since0930-expanding", "Disclosure of how the bar that crosses 09:30:00 was apportioned (exact, on the futures trade tape).", "text", "from 09:30:00", fid, "n/a", "empty before 09:30");
        D("crossing_bar_pre_volume", "day-to-date", "identity", "On the crossing bar only: contracts traded before 09:30:00 inside that bar.", "contracts", "crossing bar", fid, "n/a", "empty except on the crossing bar");
        D("crossing_bar_post_volume", "day-to-date", "identity", "On the crossing bar only: contracts traded at/after 09:30:00 inside that bar.", "contracts", "crossing bar", fid, "n/a", "empty except on the crossing bar");
        D("session_oi_start", "day-to-date", "session-expanding", "Futures OI at the open of the first bar.", "contracts", "snapshot at the session start", fid, "n/a", "empty = no OI observation");
        D("session_oi_change", "day-to-date", "session-expanding", "Current futures OI close minus the session-start OI (one contract, unchanged identity).", "contracts", "session", fid, "n/a", "empty = either end missing");
        D("since0930_oi_baseline", "day-to-date", "since0930-expanding", "Latest futures OI observation at or before 09:30:00.", "contracts", "snapshot at 09:30", fid, "n/a", "empty before 09:30 or no observation");
        D("since0930_oi_baseline_observed_ist", "day-to-date", "since0930-expanding", "Time of that OI observation.", "ISO-8601 +05:30", "snapshot at 09:30", fid, "n/a", "empty before 09:30");
        D("since0930_oi_change", "day-to-date", "since0930-expanding", "Current futures OI close minus the 09:30 baseline.", "contracts", "since 09:30", fid, "n/a", "empty = baseline or current missing");

        foreach (var p in new[] { "session_", "since0930_" })
        {
            var z = p == "since0930_";
            var scope = z ? "since0930-expanding" : "session-expanding";
            var win = z ? "bars that START at or after 09:30:00" : "all completed bars";
            D(p + "ofi_cum", "day-to-date", scope, "Sum of futures level-1 OFI over bars that have an OFI value.", "contracts", win, fid + " level-1 book", "n/a", "empty until a bar has an OFI value", day: "this is the day-to-date metric (bar OFI values are additive flow)");
            D(p + "ofi_bars", "day-to-date", scope, "Number of bars that contributed an OFI value.", "bars", win, fid, "n/a", "never empty after the anchor");
            D(p + "tob_time_mean", "day-to-date", scope, "Usable-seconds-weighted mean of bar time-weighted top-of-book imbalance.", "ratio -1..+1", win, fid + " level-1 book", "usable seconds of each bar", "empty until usable seconds exist");
            D(p + "microdev_time_mean", "day-to-date", scope, "Usable-seconds-weighted mean of bar time-weighted micro-deviation (micro price minus mid).", "index points", win, fid + " level-1 book", "usable seconds of each bar", "empty until usable seconds exist");
            D(p + "valid_book_share", "day-to-date", scope, "Valid-book seconds / (valid + invalid book seconds): quality of the book data behind the means.", "ratio 0..1", win, fid, "seconds", "empty until book seconds exist");
        }

        D("since0930_micro_scope", "day-to-date", "since0930-expanding", "Disclosure: which bars the since-09:30 book metrics use.", "text", "since 09:30", fid, "n/a", "empty before 09:30");

        foreach (var p in new[] { "session_", "since0930_" })
        {
            var z = p == "since0930_";
            var scope = z ? "since0930-expanding" : "session-expanding";
            var win = z ? "bars that START at or after 09:30:00 with an available band" : "all completed bars with an available band";
            const string id = "CHANGING ATM+-2 band (re-centres): cumulative sums of whichever contracts formed the band on each bar; NOT a fixed basket";
            D(p + "band_bars_used", "day-to-date", scope, "Bars with an available band that entered the cumulative band sums.", "bars", win, id, "n/a", "empty before the anchor");
            D(p + "band_recentres_count", "day-to-date", scope, "Number of bars on which the band re-centred.", "bars", win, id, "n/a", "empty before the anchor");
            D(p + "band_distinct_baskets", "day-to-date", scope, "Number of distinct band baskets (centre + member tokens) seen so far.", "count", win, id, "n/a", "empty before the anchor");
            foreach (var side in new[] { "ce", "pe" })
            {
                foreach (var meas in new[] { "contract", "notional" })
                {
                    var u = meas == "contract" ? "contracts" : "premium x contracts";
                    D($"{p}band_{side}_{meas}_total_cum", "day-to-date", scope, $"Cumulative {side.ToUpperInvariant()} band traded {meas} quantity.", u, win, id, "n/a", "empty until a band exists");
                    D($"{p}band_{side}_{meas}_strict_delta_cum", "day-to-date", scope, $"Cumulative {side.ToUpperInvariant()} band strict buy - sell ({meas}).", u, win, id, "n/a", "empty until a band exists");
                    D($"{p}band_{side}_{meas}_strict_ratio", "day-to-date", scope, "Cumulative strict delta / cumulative total (recomputed from sums).", "ratio", win, id, meas == "contract" ? "contracts" : "premium notional", "empty until a band exists");
                    D($"{p}band_{side}_{meas}_strict_coverage", "day-to-date", scope, "(cumulative strict buy + sell)/cumulative total.", "ratio 0..1", win, id, meas == "contract" ? "contracts" : "premium notional", "empty until a band exists");
                    D($"{p}band_{side}_{meas}_enriched_delta_cum", "day-to-date", scope, "Cumulative enriched buy - sell.", u, win, id, "n/a", "empty until a band exists");
                    D($"{p}band_{side}_{meas}_enriched_ratio", "day-to-date", scope, "Cumulative enriched delta / cumulative enriched total.", "ratio", win, id, meas == "contract" ? "contracts" : "premium notional", "empty until a band exists");
                }
            }

            foreach (var meas in new[] { "contract", "notional" })
            {
                D($"{p}band_rel_{meas}_strict_ratio", "day-to-date", scope, "CE cumulative strict ratio minus PE cumulative strict ratio (a RELATIVE difference of two ratios; read the component ratios separately).", "ratio", win, id, "n/a", "empty until a band exists");
                D($"{p}band_rel_{meas}_enriched_ratio", "day-to-date", scope, "CE cumulative enriched ratio minus PE cumulative enriched ratio.", "ratio", win, id, "n/a", "empty until a band exists");
            }

            D(p + "band_vol_pcr_cum", "day-to-date", scope, "Volume PCR of the CHANGING ATM+-2 band = cumulative PE contract quantity / cumulative CE contract quantity (recomputed from sums, never an average of bar PCRs).", "ratio", win, id, "contracts", "empty until CE quantity exists");
        }

        D("since0930_band_scope", "day-to-date", "since0930-expanding", "Disclosure: how the since-09:30 band sums are built.", "text", "since 09:30", "CHANGING ATM+-2 band", "n/a", "empty before 09:30");
        D("band_oi_pcr_close", "day-to-date", "bar-end-snapshot", "OI PCR of the current band at the bar end = band PE OI close / band CE OI close (latest snapshot of the CURRENT band; never summed over time).", "ratio", "bar-end snapshot", "CHANGING ATM+-2 band", "contracts (OI)", "empty = band OI incomplete");
        D("since0930_band_ce_oi_change_same_tokens", "day-to-date", "since0930-expanding", "Sum over the CURRENT band's five calls of (latest OI at the bar end - latest OI at/before 09:30) - identity-matched per token; compare band_basket_changed for composition changes.", "contracts", "since 09:30", "current band tokens (token-matched baseline)", "n/a", "empty = a token lacks OI at either time");
        D("since0930_band_pe_oi_change_same_tokens", "day-to-date", "since0930-expanding", "Same for the CURRENT band's five puts.", "contracts", "since 09:30", "current band tokens (token-matched baseline)", "n/a", "empty = a token lacks OI at either time");

        foreach (var (p, name, id) in new[]
        {
            ("univ_", "observer universe", "frozen observer option universe (all 40 recorded contracts, not the full chain)"),
            ("resid_band_", "fixed 09:30 ATM+-2 residual basket", "fixed 09:30 ATM+-2 basket (10 contracts, never changes)"),
            ("resid_atm_", "fixed 09:30 ATM residual basket", "fixed 09:30 ATM pair (2 contracts, never changes)"),
        })
        {
            D(p + "ce_oi_sum", "day-to-date", "bar-end-snapshot", $"Sum of the latest known call open interest of the {name} (latest OI observation at/before the bar end per contract; a snapshot, never summed over time).", "contracts", "bar-end snapshot", id, "n/a", "empty = no contract has an OI observation");
            D(p + "pe_oi_sum", "day-to-date", "bar-end-snapshot", $"Sum of the latest known put open interest of the {name}.", "contracts", "bar-end snapshot", id, "n/a", "empty = no contract has an OI observation");
            D(p + "oi_tokens_with_value", "day-to-date", "bar-end-snapshot", $"Contracts of the {name} with an OI observation by this bar.", "count", "bar-end snapshot", id, "n/a", "never empty");
            D(p + "oi_tokens_total", "day-to-date", "identity", $"Contracts in the {name}.", "count", "constant", id, "n/a", "never empty");
            D(p + "oi_pcr", "day-to-date", "bar-end-snapshot", $"OI PCR of the {name} = sum put OI / sum call OI, only when EVERY contract has an OI value.", "ratio", "bar-end snapshot", id, "contracts (OI)", "empty = a contract lacks OI");
            D(p + "ce_oi_change_since0930", "day-to-date", "since0930-expanding", $"Sum call OI now minus sum call OI at/before 09:30 for the SAME contracts ({name}).", "contracts", "since 09:30", id, "n/a", "empty = a contract lacks OI now or at 09:30");
            D(p + "pe_oi_change_since0930", "day-to-date", "since0930-expanding", $"Sum put OI now minus sum put OI at/before 09:30 for the SAME contracts ({name}).", "contracts", "since 09:30", id, "n/a", "empty = a contract lacks OI now or at 09:30");
        }

        D("session_univ_ce_volume_cum", "day-to-date", "session-expanding", "Cumulative traded CE quantity of the observer universe recomputed from the tick series (equals univ_day_ce_volume).", "contracts", "since the observation start", "frozen observer option universe", "n/a", "never empty");
        D("session_univ_pe_volume_cum", "day-to-date", "session-expanding", "Cumulative traded PE quantity of the observer universe recomputed from the tick series.", "contracts", "since the observation start", "frozen observer option universe", "n/a", "never empty");
        D("session_univ_vol_pcr", "day-to-date", "session-expanding", "Observer-universe cumulative volume PCR = PE / CE (recomputed from the tick series).", "ratio", "since the observation start", "frozen observer option universe", "contracts", "empty until CE volume exists");
        D("since0930_univ_ce_volume_cum", "day-to-date", "since0930-expanding", "Observer-universe CE quantity traded at/after 09:30:00 (tick-level split).", "contracts", "since 09:30", "frozen observer option universe", "n/a", "empty before 09:30");
        D("since0930_univ_pe_volume_cum", "day-to-date", "since0930-expanding", "Observer-universe PE quantity traded at/after 09:30:00.", "contracts", "since 09:30", "frozen observer option universe", "n/a", "empty before 09:30");
        D("since0930_univ_vol_pcr", "day-to-date", "since0930-expanding", "Observer-universe volume PCR since 09:30 = PE / CE.", "ratio", "since 09:30", "frozen observer option universe", "contracts", "empty before 09:30 or no CE volume");

        foreach (var tag in new[] { "atm", "band" })
        {
            var id = tag == "atm" ? "fixed 09:30 ATM pair" : "fixed 09:30 ATM+-2 basket";
            foreach (var key in new[] { "ce_residual_pct", "pe_residual_pct", "directional_residual_pct", "common_residual_pct", "straddle_residual_pct" })
            {
                var full = $"resid_{tag}_{key}";
                D($"since0930_{full}_bar_mean", "day-to-date", "since0930-expanding", $"Expanding mean of the valid completed-bar readings of {full} since the 09:30 anchor (missing readings excluded).", "percent", "valid bar-end readings since 09:30", id, "equal weight per valid bar", "empty until a valid reading exists", key: $"since0930_{full}_bar_mean");
                D($"since0930_{full}_time_mean", "day-to-date", "since0930-expanding", $"Bar-duration-weighted expanding mean of {full} (each reading is held constant for the bar's duration - an approximation).", "percent", "valid bar-end readings since 09:30", id, "bar duration seconds", "empty until a valid reading exists", key: $"since0930_{full}_time_mean");
                D($"since0930_{full}_n", "day-to-date", "since0930-expanding", $"Number of valid readings behind the means of {full}.", "count", "since 09:30", id, "n/a", "never empty after the anchor", key: $"since0930_{full}_n");
            }
        }

        foreach (var key in new[] { "centre_ce_iv_end", "centre_pe_iv_end", "centre_iv_skew_end" })
        {
            D($"since0930_{key}_bar_mean", "day-to-date", "since0930-expanding", $"Expanding mean of the valid bar-end readings of {key} (centre contracts / wings CHANGE with the ATM: this is a mean over a changing contract set, not a single-contract mean).", "vol points (%)", "valid readings since 09:30", "changing ATM centre contracts", "equal weight per valid bar", "empty until a valid reading exists", key: $"since0930_{key}_bar_mean");
            D($"since0930_{key}_time_mean", "day-to-date", "since0930-expanding", $"Bar-duration-weighted expanding mean of {key} (same caveat).", "vol points (%)", "valid readings since 09:30", "changing ATM centre contracts", "bar duration seconds", "empty until a valid reading exists", key: $"since0930_{key}_time_mean");
            D($"since0930_{key}_n", "day-to-date", "since0930-expanding", $"Number of valid readings behind the means of {key}.", "count", "since 09:30", "changing ATM centre contracts", "n/a", "never empty after the anchor", key: $"since0930_{key}_n");
        }

        return cols;
    }
}
