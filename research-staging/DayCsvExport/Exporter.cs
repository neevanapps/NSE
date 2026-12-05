using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.Trading.Adapters;

namespace DayCsvExport;

public sealed class ExportResult
{
    /// <summary>The base-bar-volume method of this export (set by the CLI after the build; null in tests means V1).</summary>
    public BarSizing? BarSizing { get; set; }

    public required IReadOnlyList<Col> Columns { get; init; }

    public required IReadOnlyList<BarCtx> Contexts { get; init; }

    public required CsvTable Wide { get; init; }

    public required CsvTable ContractBars { get; init; }

    public required CsvTable Baskets { get; init; }

    public required Collected Collected { get; init; }

    /// <summary>True when the long file lists every universe contract for every bar (not only basket members).</summary>
    public bool FullUniverse { get; init; }
}

public static class Exporter
{
    public static string Hash8(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8].ToLowerInvariant();

    public static string BandId(OptionBandSelection s)
        => string.Create(CultureInfo.InvariantCulture, $"BAND-{s.CenterStrike:0}-{s.ExpiryDate:yyyyMMdd}-{Hash8(string.Join(';', s.Calls.Select(x => x.Token)) + "|" + string.Join(';', s.Puts.Select(x => x.Token)))}");

    public static string ResidId(string tag, OptionResidualAnchor a, IEnumerable<OptionResidualAnchorComponent> comps)
        => string.Create(CultureInfo.InvariantCulture, $"RESID0930-{tag}-{a.CenterStrike:0}-{a.ExpiryDate:yyyyMMdd}-{Hash8(string.Join(';', comps.Select(x => x.Instrument.Token).OrderBy(x => x, StringComparer.Ordinal)))}");

    /// <summary>Pure function of the collected data: builds every table. Contexts are produced and consumed strictly in bar order.</summary>
    public static ExportResult Build(Collected col, bool fullUniverse = false)
    {
        var freeze = col.Freeze;
        var columns = Columns.Build(freeze);
        var state = new DayState(col);
        var ctxs = new List<BarCtx>();
        var prevPoint = new Dictionary<string, ResidualReadingPoint>(StringComparer.Ordinal);
        string? prevBand = null;
        var anchor = freeze.ResidualAnchor;
        var atmId = anchor is null ? null : ResidId("ATM", anchor, anchor.Calls.Concat(anchor.Puts).Where(x => x.IsCenterStrike));
        var bandResidId = anchor is null ? null : ResidId("BAND", anchor, anchor.Calls.Concat(anchor.Puts));

        // Fragment accounting: bars completed by the SAME source event (same availability instant and same closing tick id) share one timestamp; the fragment index orders them by bar sequence.
        var closers = col.Bars.GroupBy(b => (b.Pkg.FutureBar.EndAvailableAtUtc, b.Pkg.FutureBar.LastSourceTickId)).ToDictionary(g => g.Key, g => g.Select(x => x.Pkg.FutureBar.BarSeq).OrderBy(x => x).ToList());
        var futureById = new Dictionary<long, TickRec>();
        foreach (var ft in col.Futures.Ticks)
        {
            futureById[ft.Id] = ft;
        }

        foreach (var item in col.Bars)
        {
            var c = new BarCtx { Index = ctxs.Count, Pkg = item.Pkg, Translated = item.Translated, Rec = item.Rec, Freeze = freeze, Prev = ctxs.Count == 0 ? null : ctxs[^1] };
            {
                var fb = item.Pkg.FutureBar;
                var list = closers[(fb.EndAvailableAtUtc, fb.LastSourceTickId)];
                c.Extra["event_fragment_index"] = list.IndexOf(fb.BarSeq) + 1;
                c.Extra["event_bars_closed"] = list.Count;
                if (futureById.TryGetValue(fb.LastSourceTickId, out var closeTick))
                {
                    c.Extra["end_event_exchange_ts_ist"] = Fmt.Ist8601(closeTick.Exch);
                    c.Extra["end_event_received_utc"] = Fmt.Utc8601(closeTick.Recv);
                }
            }

            if (c.Band.Selection is { } sel)
            {
                var id = BandId(sel);
                c.Extra["band_basket_id"] = id;
                c.Extra["band_basket_changed"] = prevBand is not null && prevBand != id;
                prevBand = id;
            }
            else
            {
                prevBand = null;
            }

            c.Extra["resid_basket_atm_id"] = atmId;
            c.Extra["resid_basket_band_id"] = bandResidId;

            foreach (var (variant, tag) in new[] { (ResidualVariant.Atm, "atm"), (ResidualVariant.AtmPlusMinus2, "band") })
            {
                var r = Columns.Resid(c, variant);
                if (r is null)
                {
                    continue;
                }

                var rd = r.Reading;
                var point = new ResidualReadingPoint(c.Bar.BarSeq, r.IsAvailable, rd?.CEResidual ?? 0d, rd?.PEResidual ?? 0d, rd?.CEResidualPct ?? 0d, rd?.PEResidualPct ?? 0d, rd?.DirectionalResidualPct ?? 0d);
                var metrics = c.Translated.Metrics.Residuals.FirstOrDefault(x => x.Variant == variant.ToString());
                var bases = new ResidualBases(metrics?.CeBase ?? 0d, metrics?.PeBase ?? 0d);
                var points = prevPoint.TryGetValue(tag, out var pp) ? new[] { pp, point } : new[] { point };
                c.Extra["derived_" + tag] = AdaptiveResidualProjection.Derive(points, bases).Last(x => x.BarSeq == point.BarSeq);
                prevPoint[tag] = point;
            }

            state.Advance(c);
            ctxs.Add(c);
        }

        var wide = new CsvTable { Header = columns.Select(x => x.Name).ToList() };
        foreach (var c in ctxs)
        {
            wide.Rows.Add(columns.Select(x => Fmt.Cell(x.Get(c))).ToArray());
        }

        return new ExportResult
        {
            Columns = columns,
            Contexts = ctxs,
            Wide = wide,
            ContractBars = ContractBarTable(col, ctxs, fullUniverse),
            Baskets = BasketTable(col, ctxs, atmId, bandResidId),
            Collected = col,
            FullUniverse = fullUniverse,
        };
    }

    /// <summary>Appended (after the original columns, which keep their names, order and meaning) when the full-universe table is requested.</summary>
    public static readonly string[] ContractExtraHeader =
    {
        "strict_unknown_vol", "enriched_buy_vol", "enriched_sell_vol", "enriched_unknown_vol", "bid_qty_end", "ask_qty_end", "quote_available_end_ist", "quote_exchange_ts_end_ist", "quote_received_end_ist",
        "latest_tick_available_end_ist", "latest_tick_age_end_s", "latest_book_state_end", "last_trade_price_end", "last_trade_ts_end_ist", "last_trade_age_end_s", "oi_ts_end_ist",
        "quote_missing_end", "ticks_one_sided_in_bar", "ticks_crossed_in_bar",
    };

    private static readonly string[] ContractHeader =
    {
        "session_date", "bar_id", "bar_seq", "start_ist", "end_ist", "token", "trading_symbol", "side", "strike", "expiry", "lot_size", "roles", "band_basket_id",
        "ticks_in_bar", "trade_updates", "trade_volume", "strict_buy_vol", "strict_sell_vol", "trade_open", "trade_high", "trade_low", "trade_close",
        "last_price_end", "bid_end", "ask_end", "mid_open", "mid_high", "mid_low", "mid_close", "quote_age_end_s", "oi_end", "oi_age_end_s",
    };

    private static CsvTable ContractBarTable(Collected col, IReadOnlyList<BarCtx> ctxs, bool fullUniverse)
    {
        var table = new CsvTable { Header = fullUniverse ? ContractHeader.Concat(ContractExtraHeader).ToArray() : ContractHeader };
        var byToken = col.Freeze.Options.ToDictionary(o => o.Token, StringComparer.Ordinal);
        var anchor = col.Freeze.ResidualAnchor;
        foreach (var c in ctxs)
        {
            var roles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Role(string token, string role)
            {
                if (!roles.TryGetValue(token, out var l))
                {
                    roles[token] = l = new List<string>();
                }

                if (!l.Contains(role))
                {
                    l.Add(role);
                }
            }

            if (c.Band.Selection is { } sel)
            {
                foreach (var i in sel.Calls.Concat(sel.Puts))
                {
                    Role(i.Token, "band");
                }

                if (Columns.CentreCe(c) is { } ce)
                {
                    Role(ce.Token, "band_centre");
                }

                if (Columns.CentrePe(c) is { } pe)
                {
                    Role(pe.Token, "band_centre");
                }
            }

            if (anchor is not null)
            {
                foreach (var x in anchor.Calls.Concat(anchor.Puts))
                {
                    Role(x.Instrument.Token, "resid_band");
                    if (x.IsCenterStrike)
                    {
                        Role(x.Instrument.Token, "resid_atm");
                    }
                }
            }

            if (fullUniverse)
            {
                foreach (var o in col.Freeze.Options)
                {
                    if (!roles.ContainsKey(o.Token))
                    {
                        roles[o.Token] = new List<string>();
                    }
                }
            }

            foreach (var (token, roleList) in roles.OrderBy(kv => byToken[kv.Key].Strike).ThenBy(kv => byToken[kv.Key].OptionType))
            {
                var inst = byToken[token];
                var s = col.OptionSeries[token];
                var start = c.Bar.StartAvailableAtUtc;
                var end = c.Bar.EndAvailableAtUtc;
                var lo = s.LastAtOrBefore(start) + 1;
                var hi = s.LastAtOrBefore(end);
                long vol = 0, sb = 0, ss = 0, su = 0, eb = 0, es = 0, eu = 0;
                var updates = 0;
                var oneSided = 0;
                var crossed = 0;
                double? to = null, th = null, tl = null, tc = null;
                double? mh = null, ml = null;
                for (var i = lo; i <= hi; i++)
                {
                    var t = s.Ticks[i];
                    if (t.BookState is "one_sided_bid" or "one_sided_ask")
                    {
                        oneSided++;
                    }
                    else if (t.BookState == "crossed")
                    {
                        crossed++;
                    }

                    if (t.TradeVol > 0)
                    {
                        vol += t.TradeVol;
                        updates++;
                        su += t.Strict == ObserverTradeSide.Unknown ? t.TradeVol : 0;
                        eb += t.Enriched == ObserverTradeSide.Buy ? t.TradeVol : 0;
                        es += t.Enriched == ObserverTradeSide.Sell ? t.TradeVol : 0;
                        eu += t.Enriched == ObserverTradeSide.Unknown ? t.TradeVol : 0;
                        if (t.Strict == ObserverTradeSide.Buy)
                        {
                            sb += t.TradeVol;
                        }
                        else if (t.Strict == ObserverTradeSide.Sell)
                        {
                            ss += t.TradeVol;
                        }

                        to ??= t.Last;
                        th = th is null ? t.Last : Math.Max(th.Value, t.Last);
                        tl = tl is null ? t.Last : Math.Min(tl.Value, t.Last);
                        tc = t.Last;
                    }

                    if (t.Mid is { } m)
                    {
                        mh = mh is null ? m : Math.Max(mh.Value, m);
                        ml = ml is null ? m : Math.Min(ml.Value, m);
                    }
                }

                TickRec? LastTwoSided(int fromIndex)
                {
                    for (var i = fromIndex; i >= 0; i--)
                    {
                        if (s.Ticks[i].TwoSided)
                        {
                            return s.Ticks[i];
                        }
                    }

                    return null;
                }

                var midStart = LastTwoSided(lo - 1);
                var midEnd = LastTwoSided(hi);
                if (midStart?.Mid is { } ms)
                {
                    mh = mh is null ? ms : Math.Max(mh.Value, ms);
                    ml = ml is null ? ms : Math.Min(ml.Value, ms);
                }

                var oi = s.OiAtOrBefore(end);
                var last = hi >= 0 ? s.Ticks[hi] : (TickRec?)null;
                TickRec? lastTrade = null;
                for (var i = hi; i >= 0; i--)
                {
                    if (s.Ticks[i].TradeVol > 0)
                    {
                        lastTrade = s.Ticks[i];
                        break;
                    }
                }

                var extras = fullUniverse
                    ? new object?[]
                    {
                        su, eb, es, eu, midEnd?.BidQty, midEnd?.AskQty, midEnd is { } q1 ? Fmt.Ist8601(q1.At) : null, midEnd is { } q2 ? Fmt.Ist8601(q2.Exch) : null, midEnd is { } q3 ? Fmt.Ist8601(q3.Recv) : null,
                        last is { } l1 ? Fmt.Ist8601(l1.At) : null, last is { } l2 ? (end - l2.At).TotalSeconds : null, last?.BookState, lastTrade?.Last, lastTrade is { } t1 ? Fmt.Ist8601(t1.At) : null,
                        lastTrade is { } t2 ? (end - t2.At).TotalSeconds : null, oi is { } o1 ? Fmt.Ist8601(o1.At) : null, midEnd is null, oneSided, crossed,
                    }
                    : Array.Empty<object?>();
                table.Rows.Add(new object?[]
                {
                    c.Freeze.TradeDate, c.BarId, c.Bar.BarSeq, Fmt.Ist8601(start), Fmt.Ist8601(end), token, inst.TradingSymbol, inst.OptionType == OptionType.Call ? "CE" : "PE", inst.Strike, inst.ExpiryDate, inst.LotSize,
                    string.Join('|', roleList), c.Extra.TryGetValue("band_basket_id", out var bid) ? bid : null,
                    Math.Max(0, hi - lo + 1), updates, vol, sb, ss, to, th, tl, tc,
                    last?.Last, midEnd?.Bid, midEnd?.Ask, midStart?.Mid, mh, ml, midEnd?.Mid, midEnd is { } me ? (end - me.At).TotalSeconds : null, oi?.Oi, oi is { } o ? (end - o.At).TotalSeconds : null,
                }.Concat(extras).Select(Fmt.Cell).ToArray());
            }
        }

        return table;
    }

    private static readonly string[] BasketHeader =
    {
        "basket_id", "basket_type", "first_bar_id", "last_bar_id", "bars_active", "expiry", "centre_strike", "position_in_basket", "is_centre", "side", "strike", "token", "trading_symbol", "lot_size",
        "anchor_price_0930", "anchor_iv_0930", "anchor_quote_utc", "anchor_quote_age_s", "note",
    };

    private static CsvTable BasketTable(Collected col, IReadOnlyList<BarCtx> ctxs, string? atmId, string? bandResidId)
    {
        var table = new CsvTable { Header = BasketHeader };
        var seen = new Dictionary<string, (string First, string Last, int Count, OptionBandSelection Sel)>(StringComparer.Ordinal);
        foreach (var c in ctxs)
        {
            if (c.Band.Selection is { } sel && c.Extra["band_basket_id"] is string id)
            {
                seen[id] = seen.TryGetValue(id, out var v) ? (v.First, c.BarId, v.Count + 1, sel) : (c.BarId, c.BarId, 1, sel);
            }
        }

        foreach (var (id, v) in seen.OrderBy(kv => int.Parse(kv.Value.First.AsSpan(1), CultureInfo.InvariantCulture)))
        {
            var sel = v.Sel;
            foreach (var (side, list) in new[] { ("CE", sel.Calls), ("PE", sel.Puts) })
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var x = list[i];
                    table.Rows.Add(new object?[] { id, "BAND_ATM_PM2 (changing: re-centres between bars)", v.First, v.Last, v.Count, sel.ExpiryDate, sel.CenterStrike, i + 1, Math.Abs(x.Strike - sel.CenterStrike) < 1e-9, side, x.Strike, x.Token, x.TradingSymbol, x.LotSize, null, null, null, null, "member of the ATM+-2 band chosen at the start of the listed bars" }.Select(Fmt.Cell).ToArray());
                }
            }
        }

        var a = col.Freeze.ResidualAnchor;
        if (a is not null)
        {
            var firstResidual = ctxs.FirstOrDefault(c => Columns.Resid(c, ResidualVariant.AtmPlusMinus2)?.IsAvailable == true)?.BarId;
            var lastBar = ctxs.LastOrDefault()?.BarId;
            var active = ctxs.Count(c => Columns.Resid(c, ResidualVariant.AtmPlusMinus2)?.IsAvailable == true);
            foreach (var (id, type, comps) in new[]
            {
                (bandResidId!, "RESID_BAND_FIXED_0930 (never changes)", a.Calls.Concat(a.Puts).ToList()),
                (atmId!, "RESID_ATM_FIXED_0930 (never changes)", a.Calls.Concat(a.Puts).Where(x => x.IsCenterStrike).ToList()),
            })
            {
                var i = 0;
                foreach (var x in comps.OrderBy(x => x.Instrument.OptionType).ThenBy(x => x.Instrument.Strike))
                {
                    i++;
                    table.Rows.Add(new object?[]
                    {
                        id, type, firstResidual, lastBar, active, a.ExpiryDate, a.CenterStrike, i, x.IsCenterStrike, x.Instrument.OptionType == OptionType.Call ? "CE" : "PE", x.Instrument.Strike, x.Instrument.Token,
                        x.Instrument.TradingSymbol, x.Instrument.LotSize, x.Price0930, x.ImpliedVolatility0930, Fmt.Utc8601(x.QuoteTimestampUtc), x.QuoteAgeSeconds,
                        "frozen at 09:30:00 IST; synthetic underlying at 09:30 = " + a.SyntheticUnderlying0930.ToString("R", CultureInfo.InvariantCulture) + ", futures at 09:30 = " + a.Future0930.ToString("R", CultureInfo.InvariantCulture),
                    }.Select(Fmt.Cell).ToArray());
                }
            }
        }

        return table;
    }
}
