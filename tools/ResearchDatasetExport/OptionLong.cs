using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>
/// Out-of-engine computation of the per-strike projection for any option contract, with the SAME classes the engine uses (<see cref="AdaptiveInstrumentFlowAccumulator"/>,
/// <see cref="FuturesMicrostructureTracker"/>, <see cref="AdaptiveOptionBandCalculator"/>, <see cref="AdaptiveStrikeProjection"/>) over the same bar boundaries and the same clean tick order.
/// </summary>
public static class SidePath
{
    public static Dictionary<string, OptionStrikeBarMetrics[]> Compute(Collected col, IReadOnlyList<ObserverOptionInstrument> contracts)
    {
        var freeze = col.Freeze;
        var computeTokens = contracts.Select(c => c.Token).ToHashSet(StringComparer.Ordinal);
        var universeTokens = freeze.Options.Select(o => o.Token).ToHashSet(StringComparer.Ordinal);
        var flow = new AdaptiveInstrumentFlowAccumulator();
        var quotes = new Dictionary<string, OptionQuoteSnapshot>(StringComparer.Ordinal);
        var books = new Dictionary<string, FuturesMicrostructureTracker>(StringComparer.Ordinal);
        var ticks = col.CleanOptionTicks;
        var ti = 0;
        var result = contracts.ToDictionary(c => c.Token, _ => new OptionStrikeBarMetrics[col.Bars.Count], StringComparer.Ordinal);

        void Advance(DateTimeOffset upTo)
        {
            while (ti < ticks.Count && ticks[ti].Tick.AvailableAt <= upTo)
            {
                var (token, tick) = ticks[ti++];
                if (computeTokens.Contains(token))
                {
                    flow.Process(token, tick);
                    if (!books.TryGetValue(token, out var book))
                    {
                        books[token] = book = new FuturesMicrostructureTracker();
                    }

                    book.Observe(tick);
                }

                if (universeTokens.Contains(token))
                {
                    quotes[token] = new OptionQuoteSnapshot(token, tick.AvailableAt, tick.Last, tick.Bid, tick.Ask, tick.OpenInterest);
                }
            }
        }

        Dictionary<string, InstrumentFlowSnapshot>? startSnap = null;
        for (var k = 0; k < col.Bars.Count; k++)
        {
            var pkg = col.Bars[k].Pkg;
            var bar = pkg.FutureBar;
            if (k == 0)
            {
                Advance(bar.StartAvailableAtUtc);
                startSnap = computeTokens.ToDictionary(t => t, flow.Snapshot, StringComparer.Ordinal);
            }

            Advance(bar.EndAvailableAtUtc);
            var endUnderlying = AdaptiveOptionBandCalculator.Select(bar.EndAvailableAtUtc, freeze.WeeklyOptionExpiry, bar.Close, freeze.Options, quotes, freeze.RiskFreeRate)?.SyntheticUnderlying;
            var snapshotAtStart = startSnap!;
            var rows = AdaptiveStrikeProjection.Build(
                contracts, bar.StartAvailableAtUtc, bar.EndAvailableAtUtc, bar.DurationSeconds, freeze.RiskFreeRate,
                pkg.OptionBand.Selection?.SyntheticUnderlying, endUnderlying,
                token => snapshotAtStart.TryGetValue(token, out var s) ? s : null,
                flow.Snapshot,
                token => books.TryGetValue(token, out var tracker) ? tracker.Complete(bar.StartAvailableAtUtc, bar.EndAvailableAtUtc) : null);
            foreach (var row in rows)
            {
                result[row.Token][k] = row;
            }

            startSnap = computeTokens.ToDictionary(t => t, flow.Snapshot, StringComparer.Ordinal);
        }

        return result;
    }
}

/// <summary>nifty_&lt;date&gt;_option_contract_bars_long.csv: one row per completed bar x every recorded weekly-expiry contract.</summary>
public static class OptionLong
{
    public static readonly string[] Header =
    {
        "session_date", "bar_id", "bar_seq", "start_ist", "end_ist", "token", "trading_symbol", "side", "strike", "expiry", "lot_size", "roles", "band_basket_id",
        "ticks_in_bar", "trade_updates", "trade_volume", "strict_buy_vol", "strict_sell_vol", "trade_open", "trade_high", "trade_low", "trade_close",
        "last_price_end", "bid_end", "ask_end", "mid_open", "mid_high", "mid_low", "mid_close", "quote_age_end_s", "oi_end", "oi_age_end_s",
        // appended in v1 (full-universe table), names unchanged
        "strict_unknown_vol", "enriched_buy_vol", "enriched_sell_vol", "enriched_unknown_vol", "bid_qty_end", "ask_qty_end", "quote_available_end_ist", "quote_exchange_ts_end_ist", "quote_received_end_ist",
        "latest_tick_available_end_ist", "latest_tick_age_end_s", "latest_book_state_end", "last_trade_price_end", "last_trade_ts_end_ist", "last_trade_age_end_s", "oi_ts_end_ist",
        "quote_missing_end", "ticks_one_sided_in_bar", "ticks_crossed_in_bar",
        // v2
        "dte_days", "in_observer_universe", "strike_projection_source",
        "os2_price_start", "os2_price_end", "os2_price_change", "os2_total_quantity", "os2_strict_buy", "os2_strict_sell", "os2_strict_unknown", "os2_strict_delta",
        "os2_enriched_buy", "os2_enriched_sell", "os2_enriched_unknown", "os2_enriched_delta", "os2_trade_updates", "os2_oi_start", "os2_oi_end", "os2_oi_delta",
        "os2_iv_start", "os2_iv_end", "os2_iv_change", "os2_activity_per_s", "os2_quote_age_end_s", "os2_tob_time_weighted", "os2_microdev_time_weighted", "os2_tob_usable_s",
        "os2_net_ofi", "os2_gross_ofi", "os2_ofi_transitions",
        "depth_bid_price_l1", "depth_bid_price_l2", "depth_bid_price_l3", "depth_bid_price_l4", "depth_bid_price_l5", "depth_bid_qty_l1", "depth_bid_qty_l2", "depth_bid_qty_l3", "depth_bid_qty_l4", "depth_bid_qty_l5",
        "depth_ask_price_l1", "depth_ask_price_l2", "depth_ask_price_l3", "depth_ask_price_l4", "depth_ask_price_l5", "depth_ask_qty_l1", "depth_ask_qty_l2", "depth_ask_qty_l3", "depth_ask_qty_l4", "depth_ask_qty_l5",
        "depth_age_end_s", "depth_imbalance_d1", "depth_imbalance_d3", "depth_imbalance_d5", "premium_in_100_150", "premium_band_eligible",
        // dataset v3 (additive, appended last): the production option-strike-v3 Greeks. null = no fresh mid / no IV solution at that instant (never zero).
        "os3_delta_start", "os3_delta_end", "os3_delta_change", "os3_vega_start", "os3_vega_end", "os3_vega_change",
    };

    public sealed record ContractBarFacts(
        ObserverOptionInstrument Contract, bool InUniverse, string Source, OptionStrikeBarMetrics? Metrics, TickRec? MidEnd, TickRec? Latest, RawTick? Book, int TicksInBar,
        double AskEndForBand, bool FreshQuote, bool LatestTwoSided);

    public static IReadOnlyList<ObserverOptionInstrument> Recorded(Collected col) =>
        col.Freeze.Options.Where(o => col.Freeze.RecordedTokens?.Contains(o.Token) ?? true).OrderBy(o => o.Strike).ThenBy(o => o.OptionType).ToList();

    public static CsvTable Build(Collected col, IReadOnlyList<BarCtx> ctxs, out Dictionary<(int Bar, string Token), ContractBarFacts> facts, out Dictionary<string, OptionStrikeBarMetrics[]> sidePathAll)
    {
        var freeze = col.Freeze;
        var recorded = Recorded(col);
        var universeTokens = freeze.Options.Select(o => o.Token).ToHashSet(StringComparer.Ordinal);
        var outside = recorded.Where(o => !universeTokens.Contains(o.Token)).ToList();
        // the side path is computed for EVERY recorded contract (the equality check against the engine needs the universe ones, the long file uses it for the ones outside)
        sidePathAll = SidePath.Compute(col, recorded);
        var table = new CsvTable { Header = Header };
        facts = new Dictionary<(int, string), ContractBarFacts>();
        var anchor = freeze.ResidualAnchor;
        var dte = freeze.WeeklyOptionExpiry.DayNumber - freeze.TradeDate.DayNumber;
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

            if (anchor is not null && c.Bar.EndAvailableAtUtc > freeze.SignalStartUtc)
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

            var engineRows = c.Pkg.OptionStrikes?.ToDictionary(x => x.Token, StringComparer.Ordinal) ?? new Dictionary<string, OptionStrikeBarMetrics>();
            foreach (var inst in recorded)
            {
                var token = inst.Token;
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

                var inUniverse = universeTokens.Contains(token);
                OptionStrikeBarMetrics? m2 = inUniverse ? engineRows.GetValueOrDefault(token) : sidePathAll[token][c.Index];
                var rawBook = col.RawByToken.TryGetValue(token, out var rawList) ? Depth.LastBook(rawList, end) : null;
                var book = rawBook?.Depth;
                var ask = midEnd?.Ask;
                var inBand = ask is >= 100d and <= 150d;
                var freshQuote = midEnd is { } q0 && (end - q0.At).TotalSeconds <= OptionsSupplementalBar.QuoteFreshnessSeconds;
                var latestTwoSided = last is { TwoSided: true };
                var eligible = inBand && freshQuote && latestTwoSided;
                facts[(c.Bar.BarSeq, token)] = new ContractBarFacts(inst, inUniverse, inUniverse ? "engine" : "side_path", m2, midEnd, last, rawBook, Math.Max(0, hi - lo + 1), ask ?? double.NaN, freshQuote, latestTwoSided);

                object?[] Levels()
                {
                    var o = new object?[20];
                    if (book is null)
                    {
                        return o;
                    }

                    for (var l = 1; l <= 5; l++)
                    {
                        o[l - 1] = book.BidPrice(l);
                        o[5 + l - 1] = book.BidQty(l);
                        o[10 + l - 1] = book.AskPrice(l);
                        o[15 + l - 1] = book.AskQty(l);
                    }

                    return o;
                }

                var cells = new List<object?>
                {
                    freeze.TradeDate, c.BarId, c.Bar.BarSeq, Fmt.Ist8601(start), Fmt.Ist8601(end), token, inst.TradingSymbol, inst.OptionType == OptionType.Call ? "CE" : "PE", inst.Strike, inst.ExpiryDate, inst.LotSize,
                    roles.TryGetValue(token, out var rl) ? string.Join('|', rl) : "", c.Extra.TryGetValue("band_basket_id", out var bid) ? bid : null,
                    Math.Max(0, hi - lo + 1), updates, vol, sb, ss, to, th, tl, tc,
                    last?.Last, midEnd?.Bid, midEnd?.Ask, midStart?.Mid, mh, ml, midEnd?.Mid, midEnd is { } me ? (end - me.At).TotalSeconds : null, oi?.Oi, oi is { } o ? (end - o.At).TotalSeconds : null,
                    su, eb, es, eu, midEnd?.BidQty, midEnd?.AskQty, midEnd is { } q1 ? Fmt.Ist8601(q1.At) : null, midEnd is { } q2 ? Fmt.Ist8601(q2.Exch) : null, midEnd is { } q3 ? Fmt.Ist8601(q3.Recv) : null,
                    last is { } l1 ? Fmt.Ist8601(l1.At) : null, last is { } l2 ? (end - l2.At).TotalSeconds : null, last?.BookState, lastTrade?.Last, lastTrade is { } t1 ? Fmt.Ist8601(t1.At) : null,
                    lastTrade is { } t2 ? (end - t2.At).TotalSeconds : null, oi is { } o1 ? Fmt.Ist8601(o1.At) : null, midEnd is null, oneSided, crossed,
                    dte, inUniverse, inUniverse ? "engine (AdaptiveObserverEngine projectStrikes)" : "side path (same classes, same bar boundaries)",
                    m2?.PriceStart, m2?.PriceEnd, m2?.PriceChange, m2?.TotalQuantity, m2?.StrictBuy, m2?.StrictSell, m2?.StrictUnknown, m2?.StrictDelta,
                    m2?.EnrichedBuy, m2?.EnrichedSell, m2?.EnrichedUnknown, m2?.EnrichedDelta, m2?.TradeUpdates, m2?.OiStart, m2?.OiEnd, m2?.OiDelta,
                    m2?.IvStart, m2?.IvEnd, m2?.IvChange, m2?.ActivityPerSecond, m2?.QuoteAgeEndSeconds, m2?.TobTimeWeighted, m2?.MicroDevTimeWeighted, m2?.TobUsableSeconds,
                    m2?.NetOfi, m2?.GrossOfi, m2?.OfiTransitions,
                };
                cells.AddRange(Levels());
                cells.Add(rawBook is null ? null : (end - rawBook.AvailableAt).TotalSeconds);
                cells.Add(book is null ? null : Depth.Imbalance(book, 1));
                cells.Add(book is null ? null : Depth.Imbalance(book, 3));
                cells.Add(book is null ? null : Depth.Imbalance(book, 5));
                cells.Add(midEnd is null ? null : inBand);
                cells.Add(eligible);
                cells.Add(m2?.DeltaStart);
                cells.Add(m2?.DeltaEnd);
                cells.Add(m2?.DeltaChange);
                cells.Add(m2?.VegaStart);
                cells.Add(m2?.VegaEnd);
                cells.Add(m2?.VegaChange);
                table.Rows.Add(cells.Select(Fmt.Cell).ToArray());
            }
        }

        _ = outside;
        return table;
    }
}
