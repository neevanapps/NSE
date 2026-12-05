using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.Trading.Adapters;

namespace DayCsvExport;

/// <summary>
/// Per-bar Level-1 book metrics of ONE instrument over a futures bar (start, end]. The core fields replicate <see cref="FuturesMicrostructureTracker.Complete"/> exactly (same
/// reference state, same collapse of identical consecutive books, same validity, same OFI formula and re-baselining), and additionally split the SAME sums into the requested
/// components. The equality of the core fields with the production tracker is asserted for every token and bar by the export's own checks.
/// </summary>
public sealed record BookBar(
    double? MicroDevTw, double MicroUsableS, double ValidBookS, double InvalidBookS, long? Ofi, int Transitions, int StateChanges, int InvalidEvents, bool ReferenceValid, bool HasAnyState,
    double PosS, double NegS, double ZeroS, double? SpreadTw, double? BidSizeTw, double? AskSizeTw, double? MicroDevOverHalfSpreadTw, double HalfSpreadUsableS,
    long OfiBidSide, long OfiAskSide, long OfiAbsSum, long OfiComponentAbsSum, int SignDisagreements);

/// <summary>One recorded book transition that contributed to OFI (used for the worked examples).</summary>
public sealed record OfiTransition(DateTimeOffset At, FuturesBookState Previous, FuturesBookState Next, long BidPart, long AskPart);

public static class BookCalc
{
    /// <summary>The collapsed unique-book list the production tracker builds (identical consecutive books are one state).</summary>
    public static List<FuturesBookState> UniqueStates(Series s)
    {
        var list = new List<FuturesBookState>();
        foreach (var t in s.Ticks)
        {
            var state = new FuturesBookState(t.At, t.Id, t.Bid, t.Ask, t.BidQty, t.AskQty);
            if (list.Count > 0 && list[^1].SameBook(state))
            {
                continue;
            }

            list.Add(state);
        }

        return list;
    }

    private static int UpperBound(List<FuturesBookState> states, DateTimeOffset instant)
    {
        int lo = 0, hi = states.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (states[mid].At <= instant)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>Bid-side and ask-side parts of the production OFI contribution; their sum equals <see cref="FuturesMicrostructureTracker.Contribution"/>.</summary>
    public static (long Bid, long Ask) Parts(FuturesBookState previous, FuturesBookState next)
    {
        long b = 0, a = 0;
        if (next.Bid >= previous.Bid)
        {
            b += next.BidQty;
        }

        if (next.Bid <= previous.Bid)
        {
            b -= previous.BidQty;
        }

        if (next.Ask <= previous.Ask)
        {
            a -= next.AskQty;
        }

        if (next.Ask >= previous.Ask)
        {
            a += previous.AskQty;
        }

        return (b, a);
    }

    /// <summary>Sign of MicroDev from exact integer quantities (no floating-point noise): +1 bid-heavy, -1 ask-heavy, 0 balanced or zero spread.</summary>
    public static int Sign(FuturesBookState s) => s.Ask - s.Bid <= 0d ? 0 : s.BidQty > s.AskQty ? 1 : s.BidQty < s.AskQty ? -1 : 0;

    public static BookBar Compute(List<FuturesBookState> states, DateTimeOffset start, DateTimeOffset end, List<OfiTransition>? transitionsOut = null)
    {
        var firstInside = UpperBound(states, start);
        var lastInside = UpperBound(states, end);
        FuturesBookState? current = firstInside > 0 ? states[firstInside - 1] : null;
        var reference = current;

        double validSeconds = 0d, invalidSeconds = 0d, microSeconds = 0d, microSum = 0d;
        double pos = 0d, neg = 0d, zero = 0d, spreadSum = 0d, bidSum = 0d, askSum = 0d, hsSum = 0d, hsSeconds = 0d;
        var disagree = 0;

        void Account(FuturesBookState? state, DateTimeOffset from, DateTimeOffset to)
        {
            var seconds = (to - from).TotalSeconds;
            if (seconds <= 0d)
            {
                return;
            }

            if (state is not { IsValid: true } valid)
            {
                invalidSeconds += seconds;
                return;
            }

            validSeconds += seconds;
            if (valid.MicroDev is { } micro)
            {
                microSeconds += seconds;
                microSum += micro * seconds;
                var sign = Sign(valid);
                if (sign > 0)
                {
                    pos += seconds;
                }
                else if (sign < 0)
                {
                    neg += seconds;
                }
                else
                {
                    zero += seconds;
                }

                if (Math.Sign(micro) != sign && Math.Abs(micro) > 1e-9)
                {
                    disagree++;
                }

                var spread = valid.Ask - valid.Bid;
                spreadSum += spread * seconds;
                bidSum += valid.BidQty * seconds;
                askSum += valid.AskQty * seconds;
                if (spread > 0d)
                {
                    hsSum += micro / (spread / 2d) * seconds;
                    hsSeconds += seconds;
                }
            }
        }

        var cursor = start;
        var baseline = reference is { IsValid: true } ? reference : null;
        var referenceValid = baseline is not null;
        long ofi = 0, ofiBid = 0, ofiAsk = 0, absSum = 0, compAbs = 0;
        var transitions = 0;
        var invalidEvents = 0;
        for (var i = firstInside; i < lastInside; i++)
        {
            var next = states[i];
            Account(current, cursor, next.At);
            if (!next.IsValid)
            {
                baseline = null;
                invalidEvents++;
            }
            else
            {
                if (baseline is { } previous)
                {
                    var (b, a) = Parts(previous, next);
                    ofi += b + a;
                    ofiBid += b;
                    ofiAsk += a;
                    absSum += Math.Abs(b + a);
                    compAbs += Math.Abs(b) + Math.Abs(a);
                    transitions++;
                    transitionsOut?.Add(new OfiTransition(next.At, previous, next, b, a));
                }

                baseline = next;
            }

            current = next;
            cursor = next.At;
        }

        Account(current, cursor, end);
        return new BookBar(
            microSeconds > 0d ? microSum / microSeconds : null, microSeconds, validSeconds, invalidSeconds, transitions > 0 ? ofi : null, transitions, lastInside - firstInside, invalidEvents, referenceValid, states.Count > 0 && states[0].At <= end,
            pos, neg, zero, microSeconds > 0d ? spreadSum / microSeconds : null, microSeconds > 0d ? bidSum / microSeconds : null, microSeconds > 0d ? askSum / microSeconds : null,
            hsSeconds > 0d ? hsSum / hsSeconds : null, hsSeconds, ofiBid, ofiAsk, absSum, compAbs, disagree);
    }
}

/// <summary>Everything exported for one option contract on one original futures bar.</summary>
public sealed class TokenBar
{
    public required int Index { get; init; }
    public required string Token { get; init; }
    public required ObserverOptionInstrument Instrument { get; init; }
    public required long TradeVolume { get; init; }
    public required int TradeUpdates { get; init; }
    public required long StrictBuy { get; init; }
    public required long StrictSell { get; init; }
    public required long StrictUnknown { get; init; }
    public required long EnrichedBuy { get; init; }
    public required long EnrichedSell { get; init; }
    public required long EnrichedUnknown { get; init; }
    public required bool Observed { get; init; }
    public required BookBar Book { get; init; }
    public required BookBar Library { get; init; }
    public long? OiOpen { get; init; }
    public long? OiClose { get; init; }
    public DateTimeOffset? OiOpenAt { get; init; }
    public DateTimeOffset? OiCloseAt { get; init; }
    public int OiObservations { get; init; }
    public int OiUpdates { get; init; }
    public TickRec? Quote { get; init; }
    public TickRec? Latest { get; init; }
    public TickRec? LastTrade { get; init; }

    public long StrictDelta => StrictBuy - StrictSell;
    public long EnrichedDelta => EnrichedBuy - EnrichedSell;
    public long? OiChange => OiOpen is { } o && OiClose is { } c ? c - o : null;
}

/// <summary>One fixed 09:30 basket (taken from the recorded anchor, never re-selected).</summary>
public sealed record FixedBasket(string Key, string Id, string[] CeTokens, string[] PeTokens, double CenterStrike, DateOnly Expiry, DateTimeOffset AnchorTimeUtc);

public sealed class ConfluenceResult
{
    public required List<TokenBar[]> Tokens { get; init; }                      // per bar, in universe order
    public required List<ObserverOptionInstrument> Universe { get; init; }
    public required FixedBasket? Atm { get; init; }
    public required FixedBasket? Band { get; init; }
    public required CsvTable Long { get; init; }
    public required CsvTable Wide { get; init; }
    public required CsvTable Anchor { get; init; }
    public required List<(string Name, string Family, string Units, string Definition, string Validity)> Dictionary { get; init; }
    public required List<object?[]> CoverageRows { get; init; }
    public required BookBar[] FuturesBooks { get; init; }
    public required BookBar[] FuturesLibrary { get; init; }
}

public static class Confluence
{
    public static readonly int[] Windows = { 3, 5, 10 };

    private static string? Num(double? v) => v is null ? null : v.Value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Pure function of the collected data and the existing export result (the original bars are taken from it unchanged).</summary>
    public static ConfluenceResult Build(Collected col, ExportResult result)
    {
        var freeze = col.Freeze;
        var ctxs = result.Contexts;
        var universe = freeze.Options.OrderBy(o => o.Strike).ThenBy(o => o.OptionType).ToList();
        var day = freeze.TradeDate;

        // ---------------------------------------------------------------- fixed baskets from the recorded anchor (never re-selected)
        FixedBasket? atm = null, band = null;
        var a = freeze.ResidualAnchor;
        if (a is not null)
        {
            var atmId = Exporter.ResidId("ATM", a, a.Calls.Concat(a.Puts).Where(x => x.IsCenterStrike));
            var bandId = Exporter.ResidId("BAND", a, a.Calls.Concat(a.Puts));
            atm = new FixedBasket("atm", atmId, a.Calls.Where(x => x.IsCenterStrike).Select(x => x.Instrument.Token).ToArray(), a.Puts.Where(x => x.IsCenterStrike).Select(x => x.Instrument.Token).ToArray(), a.CenterStrike, a.ExpiryDate, a.AnchorTimeUtc);
            band = new FixedBasket("band5", bandId, a.Calls.OrderBy(x => x.Instrument.Strike).Select(x => x.Instrument.Token).ToArray(), a.Puts.OrderBy(x => x.Instrument.Strike).Select(x => x.Instrument.Token).ToArray(), a.CenterStrike, a.ExpiryDate, a.AnchorTimeUtc);
        }

        var fixedAtm = new HashSet<string>(atm is null ? Array.Empty<string>() : atm.CeTokens.Concat(atm.PeTokens), StringComparer.Ordinal);
        var fixedBand = new HashSet<string>(band is null ? Array.Empty<string>() : band.CeTokens.Concat(band.PeTokens), StringComparer.Ordinal);

        // ---------------------------------------------------------------- per-token states and production trackers (for the exact-equality assertion)
        var states = new Dictionary<string, List<FuturesBookState>>(StringComparer.Ordinal);
        var production = new Dictionary<string, FuturesMicrostructureTracker>(StringComparer.Ordinal);
        foreach (var o in universe)
        {
            var series = col.OptionSeries[o.Token];
            states[o.Token] = BookCalc.UniqueStates(series);
            var tracker = new FuturesMicrostructureTracker();
            foreach (var t in series.Ticks)
            {
                tracker.Observe(new CleanObserverTick(t.Id, t.Exch, t.At, t.Last, t.Bid, t.Ask, t.BidQty, t.AskQty, t.CumVolume, t.Oi));
            }

            production[o.Token] = tracker;
        }

        var futStates = BookCalc.UniqueStates(col.Futures);
        var futProduction = new FuturesMicrostructureTracker();
        foreach (var t in col.Futures.Ticks)
        {
            futProduction.Observe(new CleanObserverTick(t.Id, t.Exch, t.At, t.Last, t.Bid, t.Ask, t.BidQty, t.AskQty, t.CumVolume, t.Oi));
        }

        var tokenBars = new List<TokenBar[]>();
        var futBooks = new BookBar[ctxs.Count];
        var futLib = new BookBar[ctxs.Count];
        for (var bi = 0; bi < ctxs.Count; bi++)
        {
            var bar = ctxs[bi].Bar;
            var start = bar.StartAvailableAtUtc;
            var end = bar.EndAvailableAtUtc;
            futBooks[bi] = BookCalc.Compute(futStates, start, end);
            var fm = futProduction.Complete(start, end);
            futLib[bi] = new BookBar(fm.MicroDevTimeWeighted, fm.MicroDevUsableSeconds, fm.ValidBookSeconds, fm.InvalidBookSeconds, fm.Ofi, fm.OfiTransitions, fm.BookStateChanges, fm.InvalidBookEvents, false, true, 0, 0, 0, null, null, null, null, 0, 0, 0, 0, 0, 0);
            var row = new TokenBar[universe.Count];
            for (var ui = 0; ui < universe.Count; ui++)
            {
                var o = universe[ui];
                var s = col.OptionSeries[o.Token];
                var lo = s.LastAtOrBefore(start) + 1;
                var hi = s.LastAtOrBefore(end);
                long vol = 0, sb = 0, ss = 0, su = 0, eb = 0, es = 0, eu = 0;
                var updates = 0;
                var oiObs = 0;
                var oiUpd = 0;
                long? prevOi = null;
                for (var i = lo - 1; i >= 0; i--)
                {
                    if (s.Ticks[i].Oi is { } po)
                    {
                        prevOi = po;
                        break;
                    }
                }

                for (var i = lo; i <= hi; i++)
                {
                    var t = s.Ticks[i];
                    if (t.TradeVol > 0)
                    {
                        vol += t.TradeVol;
                        updates++;
                        sb += t.Strict == ObserverTradeSide.Buy ? t.TradeVol : 0;
                        ss += t.Strict == ObserverTradeSide.Sell ? t.TradeVol : 0;
                        su += t.Strict == ObserverTradeSide.Unknown ? t.TradeVol : 0;
                        eb += t.Enriched == ObserverTradeSide.Buy ? t.TradeVol : 0;
                        es += t.Enriched == ObserverTradeSide.Sell ? t.TradeVol : 0;
                        eu += t.Enriched == ObserverTradeSide.Unknown ? t.TradeVol : 0;
                    }

                    if (t.Oi is { } oi)
                    {
                        oiObs++;
                        if (prevOi is null || prevOi.Value != oi)
                        {
                            oiUpd++;
                        }

                        prevOi = oi;
                    }
                }

                TickRec? quote = null;
                for (var i = hi; i >= 0; i--)
                {
                    if (s.Ticks[i].TwoSided)
                    {
                        quote = s.Ticks[i];
                        break;
                    }
                }

                TickRec? lastTrade = null;
                for (var i = hi; i >= 0; i--)
                {
                    if (s.Ticks[i].TradeVol > 0)
                    {
                        lastTrade = s.Ticks[i];
                        break;
                    }
                }

                var oiOpen = s.OiAtOrBefore(start);
                var oiClose = s.OiAtOrBefore(end);
                var lib = production[o.Token].Complete(start, end);
                row[ui] = new TokenBar
                {
                    Index = bi, Token = o.Token, Instrument = o, TradeVolume = vol, TradeUpdates = updates, StrictBuy = sb, StrictSell = ss, StrictUnknown = su, EnrichedBuy = eb, EnrichedSell = es, EnrichedUnknown = eu,
                    Observed = hi >= 0,
                    Book = BookCalc.Compute(states[o.Token], start, end),
                    Library = new BookBar(lib.MicroDevTimeWeighted, lib.MicroDevUsableSeconds, lib.ValidBookSeconds, lib.InvalidBookSeconds, lib.Ofi, lib.OfiTransitions, lib.BookStateChanges, lib.InvalidBookEvents, false, true, 0, 0, 0, null, null, null, null, 0, 0, 0, 0, 0, 0),
                    OiOpen = oiOpen?.Oi, OiClose = oiClose?.Oi, OiOpenAt = oiOpen?.At, OiCloseAt = oiClose?.At, OiObservations = oiObs, OiUpdates = oiUpd,
                    Quote = quote, Latest = hi >= 0 ? s.Ticks[hi] : null, LastTrade = lastTrade,
                };
            }

            tokenBars.Add(row);
        }

        var dict = new List<(string, string, string, string, string)>();
        var longTable = BuildLong(col, ctxs, universe, tokenBars, atm, band, fixedAtm, fixedBand, dict);
        var wide = BuildWide(col, result, universe, tokenBars, atm, band, futBooks, dict);
        var anchor = BuildAnchor(col, freeze, atm, band, universe);
        var cov = Coverage(col, ctxs, universe, tokenBars, atm, band);
        return new ConfluenceResult { Tokens = tokenBars, Universe = universe, Atm = atm, Band = band, Long = longTable, Wide = wide, Anchor = anchor, Dictionary = dict, CoverageRows = cov, FuturesBooks = futBooks, FuturesLibrary = futLib };
    }

    // ===================================================================================================================== long table
    private static readonly string[] LongHeader =
    {
        "session_date", "bar_seq", "start_ist", "end_ist", "available_ist", "start_utc", "end_utc", "duration_s", "token", "trading_symbol", "side", "strike", "expiry", "lot_size", "dte_calendar_days",
        "fixed_atm_member", "fixed_band5_member", "fixed_basket_ids", "fixed_basket_known_at_bar_end", "token_observed_by_bar_end",
        "trade_volume", "trade_updates",
        "strict_buy", "strict_sell", "strict_unknown", "strict_delta", "strict_coverage", "strict_volume_conserved", "strict_valid", "strict_invalid_reason",
        "enriched_buy", "enriched_sell", "enriched_unknown", "enriched_delta", "enriched_coverage", "enriched_volume_conserved", "enriched_valid", "enriched_invalid_reason",
        "microdev_tw", "microdev_usable_s", "valid_book_s", "invalid_book_s", "microdev_pos_s", "microdev_neg_s", "microdev_zero_s", "spread_tw", "bid_size_tw", "ask_size_tw", "microdev_over_half_spread_tw", "half_spread_usable_s",
        "microdev_valid", "microdev_invalid_reason", "book_state_changes_in_bar", "invalid_book_events_in_bar",
        "ofi", "ofi_bid_side", "ofi_ask_side", "ofi_abs_sum", "ofi_component_abs_sum", "ofi_transitions", "ofi_reference_state_valid", "ofi_valid", "ofi_invalid_reason", "ofi_split_identity_ok",
        "oi_open", "oi_close", "oi_change", "oi_open_source_ts_ist", "oi_close_source_ts_ist", "oi_open_age_s", "oi_close_age_s", "oi_observations_in_bar", "oi_updates_in_bar", "oi_valid", "oi_status",
        "bid_asof", "ask_asof", "bid_qty_asof", "ask_qty_asof", "quote_source_exchange_ts_ist", "quote_source_received_utc", "quote_available_ist", "quote_age_s",
        "latest_tick_ltp", "latest_tick_available_ist", "latest_tick_age_s", "latest_book_state", "last_trade_price", "last_trade_available_ist", "last_trade_age_s",
        "interval_rule",
    };

    private static string StrictReason(TokenBar t, bool conserved) => !t.Observed ? "no_tick_observed_by_bar_end" : !conserved ? "volume_not_conserved" : "";

    private static CsvTable BuildLong(Collected col, IReadOnlyList<BarCtx> ctxs, List<ObserverOptionInstrument> universe, List<TokenBar[]> tokenBars, FixedBasket? atm, FixedBasket? band, HashSet<string> fixedAtm, HashSet<string> fixedBand,
        List<(string, string, string, string, string)> dict)
    {
        var t = new CsvTable { Header = LongHeader };
        var day = col.Freeze.TradeDate;
        const string rule = "tick owned by the bar iff start < availability <= end (group-atomic: every event of an availability instant is known when that group is processed); states with availability <= start form the reference state";
        foreach (var c in ctxs)
        {
            var end = c.Bar.EndAvailableAtUtc;
            var start = c.Bar.StartAvailableAtUtc;
            var known = atm is not null && end >= atm.AnchorTimeUtc;
            foreach (var tb in tokenBars[c.Index])
            {
                var o = tb.Instrument;
                var b = tb.Book;
                var ids = new List<string>();
                if (fixedAtm.Contains(tb.Token))
                {
                    ids.Add(atm!.Id);
                }

                if (fixedBand.Contains(tb.Token))
                {
                    ids.Add(band!.Id);
                }

                var strictCons = tb.StrictBuy + tb.StrictSell + tb.StrictUnknown == tb.TradeVolume;
                var enrCons = tb.EnrichedBuy + tb.EnrichedSell + tb.EnrichedUnknown == tb.TradeVolume;
                double? sc = tb.TradeVolume > 0 ? (tb.StrictBuy + tb.StrictSell) / (double)tb.TradeVolume : null;
                double? ec = tb.TradeVolume > 0 ? (tb.EnrichedBuy + tb.EnrichedSell) / (double)tb.TradeVolume : null;
                var microReason = !b.HasAnyState ? "no_book_observed_by_bar_end" : b.MicroUsableS > 0d ? "" : b.ValidBookS > 0d ? "zero_quantity_book_all_bar" : b.InvalidBookS > 0d ? "invalid_or_crossed_book_all_bar" : "zero_duration_bar";
                var ofiReason = b.Transitions > 0 ? "" : !b.HasAnyState ? "no_book_observed_by_bar_end" : !b.ReferenceValid && b.StateChanges == 0 ? "no_valid_reference_state_and_no_change" : b.StateChanges == 0 ? "no_book_change_in_bar" : "no_valid_baseline_to_next_transition";
                var oiStatus = tb.OiOpen is null ? "missing_open" : tb.OiClose is null ? "missing_close" : tb.OiClose != tb.OiOpen ? "changed" : tb.OiObservations > 0 ? "unchanged_observed_in_bar" : "unchanged_carried_no_observation_in_bar";
                var q = tb.Quote;
                t.Rows.Add(new object?[]
                {
                    day, c.Bar.BarSeq, Fmt.Ist8601(start), Fmt.Ist8601(end), Fmt.Ist8601(end), Fmt.Utc8601(start), Fmt.Utc8601(end), c.Bar.DurationSeconds,
                    tb.Token, o.TradingSymbol, o.OptionType == OptionType.Call ? "CE" : "PE", o.Strike, o.ExpiryDate, o.LotSize, o.ExpiryDate.DayNumber - day.DayNumber,
                    fixedAtm.Contains(tb.Token), fixedBand.Contains(tb.Token), string.Join('|', ids), known, tb.Observed,
                    tb.TradeVolume, tb.TradeUpdates,
                    tb.StrictBuy, tb.StrictSell, tb.StrictUnknown, tb.StrictDelta, sc, strictCons, tb.Observed && strictCons, StrictReason(tb, strictCons),
                    tb.EnrichedBuy, tb.EnrichedSell, tb.EnrichedUnknown, tb.EnrichedDelta, ec, enrCons, tb.Observed && enrCons, StrictReason(tb, enrCons),
                    b.MicroDevTw, b.MicroUsableS, b.ValidBookS, b.InvalidBookS, b.PosS, b.NegS, b.ZeroS, b.SpreadTw, b.BidSizeTw, b.AskSizeTw, b.MicroDevOverHalfSpreadTw, b.HalfSpreadUsableS,
                    b.MicroDevTw is not null, microReason, b.StateChanges, b.InvalidEvents,
                    b.Ofi, b.Ofi is null ? null : b.OfiBidSide, b.Ofi is null ? null : b.OfiAskSide, b.Ofi is null ? null : b.OfiAbsSum, b.Ofi is null ? null : b.OfiComponentAbsSum, b.Transitions, b.ReferenceValid, b.Ofi is not null, ofiReason,
                    b.Ofi is null ? null : b.OfiBidSide + b.OfiAskSide == b.Ofi,
                    tb.OiOpen, tb.OiClose, tb.OiChange, tb.OiOpenAt is { } oo ? Fmt.Ist8601(oo) : null, tb.OiCloseAt is { } oc ? Fmt.Ist8601(oc) : null,
                    tb.OiOpenAt is { } oa ? (start - oa).TotalSeconds : null, tb.OiCloseAt is { } ob ? (end - ob).TotalSeconds : null, tb.OiObservations, tb.OiUpdates, tb.OiChange is not null, oiStatus,
                    q?.Bid, q?.Ask, q?.BidQty, q?.AskQty, q is { } q1 ? Fmt.Ist8601(q1.Exch) : null, q is { } q2 ? Fmt.Utc8601(q2.Recv) : null, q is { } q3 ? Fmt.Ist8601(q3.At) : null, q is { } q4 ? (end - q4.At).TotalSeconds : null,
                    tb.Latest?.Last, tb.Latest is { } l1 ? Fmt.Ist8601(l1.At) : null, tb.Latest is { } l2 ? (end - l2.At).TotalSeconds : null, tb.Latest?.BookState,
                    tb.LastTrade?.Last, tb.LastTrade is { } k1 ? Fmt.Ist8601(k1.At) : null, tb.LastTrade is { } k2 ? (end - k2.At).TotalSeconds : null,
                    rule,
                }.Select(Fmt.Cell).ToArray());
            }
        }

        void D(string name, string family, string units, string def, string validity) => dict.Add((name, family, units, def, validity));
        D("fixed_contract_metrics_long.*", "long", "", "One row per original completed futures bar and universe option token (all recorded universe contracts, so execution contracts and fixed signal members are both present).", "n/a");
        D("strict_*", "strict flow", "quantity units", "Production strict classification (AdaptiveTradeFlowEnricher.ClassifyByQuote: last >= previous-or-current two-sided ask => buy, last <= bid => sell, else unknown) of the traded quantity of ticks owned by the bar. delta = buy - sell. coverage = (buy+sell)/volume.", "valid iff the token was observed by the bar end and buy+sell+unknown == volume");
        D("enriched_*", "enriched flow", "quantity units", "Production enriched classification: the strict side, falling back to the tick rule (price up => buy, down => sell, unchanged keeps the previous direction) when strict is unknown.", "valid iff the token was observed by the bar end and buy+sell+unknown == volume");
        D("microdev_tw", "microdev", "premium points", "Within-bar time-weighted MicroDev = sum(MicroDev_state * seconds)/usable seconds over the bar's book states (FuturesMicrostructureTracker.Complete). MicroDev = ((Ask*BidQty + Bid*AskQty)/(BidQty+AskQty)) - (Bid+Ask)/2. A book is usable when bid>0, ask>0, ask>=bid and quantities are non-negative; MicroDev additionally needs BidQty+AskQty>0. Identical consecutive books collapse; a state is effective from its availability instant to the next unique state, clipped to the bar; the reference state is the last state at/before the bar start.", "valid iff usable seconds > 0 (never replaced by an end snapshot)");
        D("microdev_pos_s / neg_s / zero_s", "microdev dwell", "seconds", "Usable seconds with MicroDev > 0 / < 0 / = 0, classified from exact integer quantities (BidQty > AskQty with ask > bid => positive; BidQty < AskQty => negative; equal quantities or ask == bid => zero) to avoid floating-point noise; the three sum to microdev_usable_s.", "same validity as microdev_tw");
        D("spread_tw, bid_size_tw, ask_size_tw", "book", "premium points / quantity units", "Time-weighted (over the same usable seconds) ask-bid, best-bid quantity and best-ask quantity.", "same validity as microdev_tw");
        D("microdev_over_half_spread_tw", "microdev", "ratio in [-1,1]", "Time-weighted mean of MicroDev/(spread/2) (= the top-of-book imbalance) over usable seconds with spread > 0 (seconds in half_spread_usable_s).", "valid iff half_spread_usable_s > 0");
        D("ofi", "ofi", "quantity units", "Signed L1 OFI summed over valid baseline-to-next book transitions inside the bar: e = I(Pb_n>=Pb_p)qb_n - I(Pb_n<=Pb_p)qb_p - I(Pa_n<=Pa_p)qa_n + I(Pa_n>=Pa_p)qa_p; an invalid/crossed book re-baselines (never bridged). Quantities are the recorded best-bid/ask sizes (underlying quantity units).", "valid iff at least one valid transition (a baseline alone is not evidence)");
        D("ofi_bid_side / ofi_ask_side", "ofi", "quantity units", "The two parts of the SAME sum: bid side = I(Pb_n>=Pb_p)qb_n - I(Pb_n<=Pb_p)qb_p; ask side = -I(Pa_n<=Pa_p)qa_n + I(Pa_n>=Pa_p)qa_p (each already signed as its contribution to net OFI). ofi = ofi_bid_side + ofi_ask_side exactly.", "same validity as ofi");
        D("ofi_abs_sum", "ofi", "quantity units", "Sum over transitions of |e_n| (absolute NET per-transition contribution): bounds the net ratio ofi/ofi_abs_sum within [-1,1]. ofi_component_abs_sum = sum(|bid part| + |ask part|) (alternative denominator).", "same validity as ofi");
        D("oi_*", "open interest", "quantity units", "oi_open / oi_close = latest observed OI at or before the bar start / end (same token, availability order) with source timestamps and ages; oi_change = oi_close - oi_open for the SAME token. oi_status separates 'changed', 'unchanged_observed_in_bar' (a fresh OI observation inside the bar repeated the same value) and 'unchanged_carried_no_observation_in_bar' (no observation in the bar: carried, not evidence).", "valid iff both observations exist");
        D("bid_asof..quote_age_s", "quote", "premium points / s", "Last observed TWO-SIDED quote available at or before the bar end (raw, may be stale; no freshness filter) with its exchange/receipt/availability timestamps and age. Bid and ask arrive as one snapshot so one timestamp/age applies to both.", "empty = no two-sided quote observed by the boundary");
        D("latest_tick_*, last_trade_*", "tick", "premium points / s", "The latest recorded tick (any book state) and the latest trade at or before the bar end with ages.", "empty = none observed");
        return t;
    }

    // ===================================================================================================================== wide table
    private sealed class Ser
    {
        public required string Name { get; init; }
        public required double?[] V { get; init; }
        public required string?[] Why { get; init; }
        public required bool[] Known { get; init; }
        public bool Mean { get; init; }
        public bool Sum { get; init; }
        public string Kind { get; init; } = "";
    }

    private static CsvTable BuildWide(Collected col, ExportResult result, List<ObserverOptionInstrument> universe, List<TokenBar[]> tokenBars, FixedBasket? atm, FixedBasket? band, BookBar[] futBooks,
        List<(string, string, string, string, string)> dict)
    {
        var ctxs = result.Contexts;
        var n = ctxs.Count;
        var all = new bool[n];
        Array.Fill(all, true);
        var tokenIndex = universe.Select((o, i) => (o.Token, i)).ToDictionary(x => x.Token, x => x.i, StringComparer.Ordinal);
        var known = Enumerable.Range(0, n).Select(i => atm is not null && ctxs[i].Bar.EndAvailableAtUtc >= atm.AnchorTimeUtc).ToArray();
        var seriesList = new List<Ser>();

        // ---- generic series builders
        Ser Make(string name, Func<int, (double? V, string? Why)> f, bool[] k, bool mean, bool sum, string kind)
        {
            var v = new double?[n];
            var w = new string?[n];
            for (var i = 0; i < n; i++)
            {
                var (x, why) = f(i);
                v[i] = x;
                w[i] = x is null ? why ?? "unavailable" : null;
            }

            var s = new Ser { Name = name, V = v, Why = w, Known = k, Mean = mean, Sum = sum, Kind = kind };
            seriesList.Add(s);
            return s;
        }

        // ---- per-member value accessors
        (double? V, string? Why) Member(string token, int bar, string metric)
        {
            var tb = tokenBars[bar][tokenIndex[token]];
            var b = tb.Book;
            switch (metric)
            {
                case "strict_delta": return tb.Observed ? (tb.StrictDelta, null) : (null, "no_tick_observed_by_bar_end");
                case "enriched_delta": return tb.Observed ? (tb.EnrichedDelta, null) : (null, "no_tick_observed_by_bar_end");
                case "strict_buy": return tb.Observed ? (tb.StrictBuy, null) : (null, "no_tick_observed_by_bar_end");
                case "strict_sell": return tb.Observed ? (tb.StrictSell, null) : (null, "no_tick_observed_by_bar_end");
                case "strict_unknown": return tb.Observed ? (tb.StrictUnknown, null) : (null, "no_tick_observed_by_bar_end");
                case "enriched_buy": return tb.Observed ? (tb.EnrichedBuy, null) : (null, "no_tick_observed_by_bar_end");
                case "enriched_sell": return tb.Observed ? (tb.EnrichedSell, null) : (null, "no_tick_observed_by_bar_end");
                case "enriched_unknown": return tb.Observed ? (tb.EnrichedUnknown, null) : (null, "no_tick_observed_by_bar_end");
                case "microdev": return b.MicroDevTw is { } m ? (m, null) : (null, "microdev_unusable");
                case "ofi": return b.Ofi is { } o ? (o, null) : (null, "ofi_no_valid_transition");
                case "ofi_bid_side": return b.Ofi is null ? (null, "ofi_no_valid_transition") : (b.OfiBidSide, null);
                case "ofi_ask_side": return b.Ofi is null ? (null, "ofi_no_valid_transition") : (b.OfiAskSide, null);
                case "ofi_abs_sum": return b.Ofi is null ? (null, "ofi_no_valid_transition") : (b.OfiAbsSum, null);
                case "oi_change": return tb.OiChange is { } oi ? (oi, null) : (null, "oi_missing_open_or_close");
                case "md_pos_s": return b.MicroDevTw is null ? (null, "microdev_unusable") : (b.PosS, null);
                case "md_neg_s": return b.MicroDevTw is null ? (null, "microdev_unusable") : (b.NegS, null);
                case "md_zero_s": return b.MicroDevTw is null ? (null, "microdev_unusable") : (b.ZeroS, null);
                case "md_usable_s": return b.MicroDevTw is null ? (null, "microdev_unusable") : (b.MicroUsableS, null);
                default: throw new ArgumentException(metric);
            }
        }

        var rawMetrics = new[] { "strict_delta", "enriched_delta", "microdev", "ofi", "oi_change" };
        var sumMetrics = new[] { "strict_buy", "strict_sell", "strict_unknown", "enriched_buy", "enriched_sell", "enriched_unknown", "ofi_bid_side", "ofi_ask_side", "ofi_abs_sum", "md_pos_s", "md_neg_s", "md_zero_s", "md_usable_s" };
        var additive = new HashSet<string> { "strict_delta", "enriched_delta", "ofi", "oi_change" };

        // ---- basket sides
        var sideSeries = new Dictionary<string, Ser>(StringComparer.Ordinal);
        foreach (var basket in new[] { atm, band }.Where(x => x is not null).Cast<FixedBasket>())
        {
            foreach (var (side, tokens) in new[] { ("ce", basket.CeTokens), ("pe", basket.PeTokens) })
            {
                foreach (var metric in rawMetrics.Concat(sumMetrics))
                {
                    var prefix = $"fixed_{basket.Key}_{side}_{metric}";
                    var isRaw = rawMetrics.Contains(metric);
                    var ser = Make(prefix, i =>
                    {
                        double sum = 0d;
                        var cnt = 0;
                        foreach (var tk in tokens)
                        {
                            var (v, why) = Member(tk, i, metric);
                            if (v is null)
                            {
                                return (null, "member_invalid:" + tk + ":" + why);
                            }

                            sum += v.Value;
                            cnt++;
                        }

                        if (metric == "microdev")
                        {
                            return (sum / cnt, null);                      // equal-weight mean of the members' time-weighted MicroDev
                        }

                        return (sum, null);
                    }, known, isRaw, !isRaw, "basket");
                    sideSeries[prefix] = ser;
                }

                if (basket.Key == "band5")
                {
                    // usable-seconds-weighted alternative (retained so other weightings can be reviewed later)
                    var prefix = $"fixed_{basket.Key}_{side}_microdev_usable_weighted";
                    Make(prefix, i =>
                    {
                        double num = 0d, den = 0d;
                        foreach (var tk in tokens)
                        {
                            var tb = tokenBars[i][tokenIndex[tk]];
                            if (tb.Book.MicroDevTw is not { } m)
                            {
                                return (null, "member_invalid:" + tk + ":microdev_unusable");
                            }

                            num += m * tb.Book.MicroUsableS;
                            den += tb.Book.MicroUsableS;
                        }

                        return den > 0d ? (num / den, null) : (null, "zero_usable_seconds");
                    }, known, false, false, "basket");
                }

                // member counts (diagnostic, never replacing the primary series)
                foreach (var metric in new[] { "strict_delta", "microdev", "ofi", "oi_change" })
                {
                    var name = $"fixed_{basket.Key}_{side}_{metric}_valid_members";
                    Make(name, i => (tokens.Count(tk => Member(tk, i, metric).V is not null), null), all, false, false, "count");
                }
            }
        }

        // ---- CE minus PE (same fixed membership and validity)
        foreach (var basket in new[] { atm, band }.Where(x => x is not null).Cast<FixedBasket>())
        {
            foreach (var metric in rawMetrics)
            {
                var ce = sideSeries[$"fixed_{basket.Key}_ce_{metric}"];
                var pe = sideSeries[$"fixed_{basket.Key}_pe_{metric}"];
                Make($"fixed_{basket.Key}_cemp_{metric}", i => ce.V[i] is { } a && pe.V[i] is { } b ? (a - b, null) : (null, (ce.Why[i] ?? "") + "|" + (pe.Why[i] ?? "")), known, true, false, "cemp");
            }
        }

        // ---- futures (original per-bar series and new fut_ book components)
        double? FutRaw(int i, string m)
        {
            var c = ctxs[i];
            return m switch
            {
                "strict_delta" => c.Bar.StrictBuyVolume - c.Bar.StrictSellVolume,
                "enriched_delta" => c.Bar.EnrichedBuyVolume - c.Bar.EnrichedSellVolume,
                "microdev" => c.Micro?.MicroDevTimeWeighted,
                "ofi" => c.Micro?.Ofi,
                _ => null,
            };
        }

        var futNames = new Dictionary<string, string> { ["strict_delta"] = "fut_strict_delta", ["enriched_delta"] = "fut_enriched_delta", ["microdev"] = "fmicro_microdev_time_weighted", ["ofi"] = "fmicro_ofi" };
        foreach (var m in rawMetrics.Where(x => futNames.ContainsKey(x)))
        {
            Make(futNames[m], i => FutRaw(i, m) is { } v ? (v, null) : (null, m + "_unavailable"), all, true, false, "futures");
        }

        double? FutSum(int i, string m)
        {
            var c = ctxs[i];
            var b = futBooks[i];
            return m switch
            {
                "strict_buy" => c.Bar.StrictBuyVolume,
                "strict_sell" => c.Bar.StrictSellVolume,
                "strict_unknown" => c.Bar.StrictUnknownVolume,
                "enriched_buy" => c.Bar.EnrichedBuyVolume,
                "enriched_sell" => c.Bar.EnrichedSellVolume,
                "enriched_unknown" => c.Bar.EnrichedUnknownVolume,
                "ofi_bid_side" => b.Ofi is null ? null : b.OfiBidSide,
                "ofi_ask_side" => b.Ofi is null ? null : b.OfiAskSide,
                "ofi_abs_sum" => b.Ofi is null ? null : b.OfiAbsSum,
                "md_pos_s" => b.MicroDevTw is null ? null : b.PosS,
                "md_neg_s" => b.MicroDevTw is null ? null : b.NegS,
                "md_zero_s" => b.MicroDevTw is null ? null : b.ZeroS,
                "md_usable_s" => b.MicroDevTw is null ? null : b.MicroUsableS,
                _ => null,
            };
        }

        var futSumNames = new Dictionary<string, string>
        {
            ["strict_buy"] = "fut_strict_buy_vol", ["strict_sell"] = "fut_strict_sell_vol", ["strict_unknown"] = "fut_strict_unknown_vol", ["enriched_buy"] = "fut_enriched_buy_vol", ["enriched_sell"] = "fut_enriched_sell_vol",
            ["enriched_unknown"] = "fut_enriched_unknown_vol", ["ofi_bid_side"] = "fut_ofi_bid_side", ["ofi_ask_side"] = "fut_ofi_ask_side", ["ofi_abs_sum"] = "fut_ofi_abs_sum", ["md_pos_s"] = "fut_microdev_pos_s",
            ["md_neg_s"] = "fut_microdev_neg_s", ["md_zero_s"] = "fut_microdev_zero_s", ["md_usable_s"] = "fut_microdev_usable_s",
        };
        foreach (var m in sumMetrics)
        {
            Make(futSumNames[m], i => FutSum(i, m) is { } v ? (v, null) : (null, m + "_unavailable"), all, false, true, "futures");
        }

        // ---------------------------------------------------------------- columns
        var cols = new List<(string Name, Func<int, object?> Get)>();
        void C(string name, Func<int, object?> get) => cols.Add((name, get));
        C("session_date", i => col.Freeze.TradeDate);
        C("bar_seq", i => ctxs[i].Bar.BarSeq);
        C("bar_id", i => ctxs[i].BarId);
        C("start_ist", i => Fmt.Ist8601(ctxs[i].Bar.StartAvailableAtUtc));
        C("end_ist", i => Fmt.Ist8601(ctxs[i].Bar.EndAvailableAtUtc));
        C("available_ist", i => Fmt.Ist8601(ctxs[i].Bar.EndAvailableAtUtc));
        C("start_utc", i => Fmt.Utc8601(ctxs[i].Bar.StartAvailableAtUtc));
        C("end_utc", i => Fmt.Utc8601(ctxs[i].Bar.EndAvailableAtUtc));
        C("duration_s", i => ctxs[i].Bar.DurationSeconds);
        C("flag_zero_duration", i => ctxs[i].Bar.DurationSeconds <= 0d);
        C("fut_volume", i => ctxs[i].Bar.Volume);
        C("fut_volume_per_s", i => ctxs[i].Bar.DurationSeconds > 0d ? ctxs[i].Bar.Volume / ctxs[i].Bar.DurationSeconds : null);
        C("flag_ready", i => ctxs[i].Rec.Ready);
        C("flag_pre_0930", i => ctxs[i].Rec.PreSignal);
        C("flag_crosses_0930", i => ctxs[i].Rec.SpansSignalStart);
        C("event_fragment_index", i => ctxs[i].Extra["event_fragment_index"]);
        C("event_bars_closed", i => ctxs[i].Extra["event_bars_closed"]);
        C("last_source_tick_id", i => ctxs[i].Bar.LastSourceTickId);
        C("bar_complete", i => ctxs[i].Bar.IsComplete);
        C("fixed_basket_known_at_bar_end", i => known[i]);
        C("fixed_atm_basket_id", i => atm?.Id);
        C("fixed_band5_basket_id", i => band?.Id);
        C("fixed_anchor_time_ist", i => atm is null ? null : Fmt.Ist8601(atm.AnchorTimeUtc));
        C("fixed_center_strike", i => atm?.CenterStrike);
        C("fixed_expiry", i => atm?.Expiry);
        C("fixed_dte_calendar_days", i => atm is null ? null : atm.Expiry.DayNumber - col.Freeze.TradeDate.DayNumber);
        C("fut_microdev_usable_s_check", i => futBooks[i].MicroUsableS);
        C("fut_microdev_over_half_spread_tw", i => futBooks[i].MicroDevOverHalfSpreadTw);
        C("fut_spread_tw", i => futBooks[i].SpreadTw);
        C("fut_bid_size_tw", i => futBooks[i].BidSizeTw);
        C("fut_ask_size_tw", i => futBooks[i].AskSizeTw);
        C("fut_ofi_component_abs_sum", i => futBooks[i].Ofi is null ? null : futBooks[i].OfiComponentAbsSum);

        foreach (var s in seriesList)
        {
            var ser = s;
            C(ser.Name, i => ser.V[i]);
            if (ser.Kind is "count")
            {
                continue;
            }

            if (!ser.Mean && !ser.Sum)
            {
                continue;
            }

            foreach (var k in Windows)
            {
                var kk = k;
                var tag = ser.Mean ? "mean" : "sum";
                C($"{ser.Name}_{tag}{kk}", i => Window(ser, i, kk, ser.Mean).Value);
                C($"{ser.Name}_n{kk}", i => Window(ser, i, kk, ser.Mean).N);
                C($"{ser.Name}_ready{kk}", i => Window(ser, i, kk, ser.Mean).Ready);
                C($"{ser.Name}_why{kk}", i => Window(ser, i, kk, ser.Mean).Why);
            }
        }

        // ---- plain algebraic diagnostics (NOT decisions)
        Ser? Get(string name) => seriesList.FirstOrDefault(x => x.Name == name);
        void Ratio(string name, string pos, string neg, Func<double, double, double?> f, string baseName)
        {
            var p = Get(baseName + pos);
            var q = Get(baseName + neg);
            if (p is null || q is null)
            {
                return;
            }

            C(name, i => p.V[i] is { } a && q.V[i] is { } b ? f(a, b) : null);
            foreach (var k in Windows)
            {
                var kk = k;
                C($"{name}_w{kk}", i =>
                {
                    var a = Window(p, i, kk, false);
                    var b = Window(q, i, kk, false);
                    return a.Ready && b.Ready && a.Value is { } av && b.Value is { } bv ? f(av, bv) : null;
                });
            }
        }

        double? Diff(double a, double b) => a + b == 0d ? null : (a - b) / (a + b);
        foreach (var scope in seriesList.Where(x => x.Name.EndsWith("_strict_buy", StringComparison.Ordinal) || x.Name == "fut_strict_buy_vol").Select(x => x.Name))
        {
            var basePrefix = scope.EndsWith("_strict_buy", StringComparison.Ordinal) ? scope[..^"strict_buy".Length] : "fut_";
            var buyName = scope;
            var sellName = scope.EndsWith("_strict_buy", StringComparison.Ordinal) ? scope.Replace("_strict_buy", "_strict_sell", StringComparison.Ordinal) : "fut_strict_sell_vol";
            var b = Get(buyName);
            var s = Get(sellName);
            if (b is null || s is null)
            {
                continue;
            }

            var label = scope.EndsWith("_strict_buy", StringComparison.Ordinal) ? scope.Replace("_strict_buy", "_strict_ratio_diag", StringComparison.Ordinal) : "fut_strict_ratio_diag";
            C(label, i => b.V[i] is { } x && s.V[i] is { } y ? Diff(x, y) : null);
            foreach (var k in Windows)
            {
                var kk = k;
                C($"{label}_w{kk}", i =>
                {
                    var x = Window(b, i, kk, false);
                    var y = Window(s, i, kk, false);
                    return x.Ready && y.Ready && x.Value is { } xv && y.Value is { } yv ? Diff(xv, yv) : null;
                });
            }
        }

        foreach (var scope in seriesList.Where(x => x.Name.EndsWith("_enriched_buy", StringComparison.Ordinal) || x.Name == "fut_enriched_buy_vol").Select(x => x.Name))
        {
            var buyName = scope;
            var sellName = scope.EndsWith("_enriched_buy", StringComparison.Ordinal) ? scope.Replace("_enriched_buy", "_enriched_sell", StringComparison.Ordinal) : "fut_enriched_sell_vol";
            var b = Get(buyName);
            var s = Get(sellName);
            if (b is null || s is null)
            {
                continue;
            }

            var label = scope.EndsWith("_enriched_buy", StringComparison.Ordinal) ? scope.Replace("_enriched_buy", "_enriched_ratio_diag", StringComparison.Ordinal) : "fut_enriched_ratio_diag";
            C(label, i => b.V[i] is { } x && s.V[i] is { } y ? Diff(x, y) : null);
            foreach (var k in Windows)
            {
                var kk = k;
                C($"{label}_w{kk}", i =>
                {
                    var x = Window(b, i, kk, false);
                    var y = Window(s, i, kk, false);
                    return x.Ready && y.Ready && x.Value is { } xv && y.Value is { } yv ? Diff(xv, yv) : null;
                });
            }
        }

        // OFI: net/abs (bounded, consistent with ofi = bid + ask) and the literal (bid - ask)/abs formula of the request, both diagnostics
        foreach (var scope in seriesList.Where(x => x.Name.EndsWith("_ofi_abs_sum", StringComparison.Ordinal) || x.Name == "fut_ofi_abs_sum").Select(x => x.Name))
        {
            var baseName = scope[..^"abs_sum".Length];
            var bid = Get(baseName + "bid_side");
            var ask = Get(baseName + "ask_side");
            var abs = Get(scope);
            if (bid is null || ask is null || abs is null)
            {
                continue;
            }

            double? NetOverAbs(double? b, double? a, double? d) => b is { } bv && a is { } av && d is { } dv && dv != 0d ? (bv + av) / dv : null;
            double? LiteralOverAbs(double? b, double? a, double? d) => b is { } bv && a is { } av && d is { } dv && dv != 0d ? (bv - av) / dv : null;
            var label = baseName + "ofi_net_over_abs_diag";
            var literal = baseName + "ofi_bidminusask_over_abs_diag";
            C(label, i => NetOverAbs(bid.V[i], ask.V[i], abs.V[i]));
            C(literal, i => LiteralOverAbs(bid.V[i], ask.V[i], abs.V[i]));
            foreach (var k in Windows)
            {
                var kk = k;
                (double? B, double? A, double? D) W(int i)
                {
                    var wb = Window(bid, i, kk, false);
                    var wa = Window(ask, i, kk, false);
                    var wd = Window(abs, i, kk, false);
                    return wb.Ready && wa.Ready && wd.Ready ? (wb.Value, wa.Value, wd.Value) : (null, null, null);
                }

                C($"{label}_w{kk}", i => { var (b, a, d) = W(i); return NetOverAbs(b, a, d); });
                C($"{literal}_w{kk}", i => { var (b, a, d) = W(i); return LiteralOverAbs(b, a, d); });
            }
        }

        // MicroDev dwell: (pos_s - neg_s) / usable_s
        foreach (var scope in seriesList.Where(x => x.Name.EndsWith("_md_pos_s", StringComparison.Ordinal) || x.Name == "fut_microdev_pos_s").Select(x => x.Name))
        {
            var isFut = scope == "fut_microdev_pos_s";
            var pos = Get(scope);
            var neg = Get(isFut ? "fut_microdev_neg_s" : scope.Replace("_md_pos_s", "_md_neg_s", StringComparison.Ordinal));
            var use = Get(isFut ? "fut_microdev_usable_s" : scope.Replace("_md_pos_s", "_md_usable_s", StringComparison.Ordinal));
            if (pos is null || neg is null || use is null)
            {
                continue;
            }

            var label = isFut ? "fut_microdev_dwell_ratio_diag" : scope.Replace("_md_pos_s", "_microdev_dwell_ratio_diag", StringComparison.Ordinal);
            double? Dw(double? p, double? q, double? u) => p is { } pv && q is { } qv && u is { } uv && uv > 0d ? (pv - qv) / uv : null;
            C(label, i => Dw(pos.V[i], neg.V[i], use.V[i]));
            foreach (var k in Windows)
            {
                var kk = k;
                C($"{label}_w{kk}", i =>
                {
                    var wp = Window(pos, i, kk, false);
                    var wn = Window(neg, i, kk, false);
                    var wu = Window(use, i, kk, false);
                    return wp.Ready && wn.Ready && wu.Ready ? Dw(wp.Value, wn.Value, wu.Value) : null;
                });
            }
        }

        var table = new CsvTable { Header = cols.Select(x => x.Name).ToList() };
        for (var i = 0; i < n; i++)
        {
            var ix = i;
            table.Rows.Add(cols.Select(x => Fmt.Cell(x.Get(ix))).ToArray());
        }

        dict.Add(("fixed_signal_metrics_wide.*", "wide", "", "One row per original completed futures bar: original futures series, fixed ATM pair and fixed five-strike CE/PE series (additive sums of fixed members; MicroDev = equal-weight mean of member time-weighted values), CE-minus-PE, window means/sums over exactly 3/5/10 ORIGINAL bars.", "primary basket value is empty if any required member is invalid; windows require all k consecutive bars valid, the current bar included; reset each session"));
        dict.Add(("fixed_{basket}_{side}_{metric}", "wide", "see long", "basket in {atm, band5}; side in {ce, pe}; additive for strict/enriched delta, buy/sell/unknown, ofi and its parts, oi_change, dwell seconds; microdev = equal-weight mean of members' within-bar time-weighted MicroDev.", "empty with member_invalid:<token>:<reason> when any member is invalid"));
        dict.Add(("..._mean{k}, ..._sum{k}", "wide", "see series", "Arithmetic mean (raw series) or sum (ratio-input series) over the latest exactly k = 3, 5, 10 original completed bars including the current one; intra-bar MicroDev time weighting is distinct from this equal weighting of bars.", "ready only if all k values are valid and the fixed basket is known at the current bar's end (basket anchor time reached); no shortened windows"));
        dict.Add(("..._n{k}, ..._ready{k}, ..._why{k}", "wide", "count/bool/text", "Number of valid bars among the latest k, readiness, and the first missing reason (insufficient_history, basket_not_known_at_bar_end, invalid_value_in_window:bar_seq=<n>:<reason>).", "n/a"));
        dict.Add(("fixed_{basket}_cemp_{metric}", "wide", "see series", "CE minus PE of the same metric with the same fixed membership and validity (per bar and for each k mean).", "valid iff both sides valid"));
        dict.Add(("..._ratio_diag, ..._ofi_net_over_abs_diag, ..._ofi_bidminusask_over_abs_diag, ..._dwell_ratio_diag (and _w{k})", "wide", "ratio", "Plain algebraic diagnostics, not decisions: (buy-sell)/(buy+sell); ofi/ofi_abs_sum (net; bounded in [-1,1]); the LITERAL requested (ofi_bid_side-ofi_ask_side)/ofi_abs_sum (see README: with ofi = bid_side + ask_side this literal form is not the net pressure ratio); (pos_s-neg_s)/usable_s. _w{k} versions use the window SUMS (not means of per-bar ratios).", "undefined (empty) when the denominator is zero"));
        dict.Add(("fut_ofi_*, fut_microdev_*, fut_spread_tw, fut_bid_size_tw, fut_ask_size_tw", "futures", "see long", "The same book computations applied to the futures contract's L1 book; the original fmicro_* columns are unchanged in the original wide file.", "as for options"));
        return table;
    }

    private readonly record struct Win(double? Value, int N, bool Ready, string? Why);

    private static Win Window(Ser s, int i, int k, bool mean)
    {
        var lo = Math.Max(0, i - k + 1);
        var cnt = 0;
        double sum = 0d;
        string? first = null;
        for (var j = lo; j <= i; j++)
        {
            if (s.V[j] is { } v)
            {
                sum += v;
                cnt++;
            }
            else if (first is null)
            {
                first = $"invalid_value_in_window:bar_seq={j + 1}:{s.Why[j]}";
            }
        }

        if (i < k - 1)
        {
            return new Win(null, cnt, false, "insufficient_history");
        }

        if (!s.Known[i])
        {
            return new Win(null, cnt, false, "basket_not_known_at_bar_end");
        }

        if (cnt < k)
        {
            return new Win(null, cnt, false, first);
        }

        return new Win(mean ? sum / k : sum, cnt, true, null);
    }

    // ===================================================================================================================== anchor table
    private static CsvTable BuildAnchor(Collected col, SessionFreeze freeze, FixedBasket? atm, FixedBasket? band, List<ObserverOptionInstrument> universe)
    {
        var t = new CsvTable { Header = new[] { "session_date", "basket", "basket_id", "role", "side", "token", "trading_symbol", "strike", "expiry", "dte_calendar_days", "anchor_time_ist", "anchor_center_strike", "anchor_quote_available_ist", "anchor_quote_age_s", "anchor_mid_0930", "available", "note" } };
        var a = freeze.ResidualAnchor;
        var day = freeze.TradeDate;
        if (a is null)
        {
            t.Rows.Add(new object?[] { day, "all", null, null, null, null, null, null, null, null, null, null, null, null, null, false, "the recorded 09:30 residual anchor could not be built (a constituent quote missing or older than 5 s at 09:30:00); both fixed baskets are UNAVAILABLE for this day and no later strike is substituted" }.Select(Fmt.Cell).ToArray());
            return t;
        }

        foreach (var (basket, role) in new[] { (atm!, "fixed_atm_pair"), (band!, "fixed_five_strike") })
        {
            foreach (var comp in a.Calls.Concat(a.Puts).OrderBy(x => x.Instrument.OptionType).ThenBy(x => x.Instrument.Strike))
            {
                var inBasket = basket.CeTokens.Concat(basket.PeTokens).Contains(comp.Instrument.Token);
                if (!inBasket)
                {
                    continue;
                }

                t.Rows.Add(new object?[]
                {
                    day, basket.Key, basket.Id, role, comp.Instrument.OptionType == OptionType.Call ? "CE" : "PE", comp.Instrument.Token, comp.Instrument.TradingSymbol, comp.Instrument.Strike, comp.Instrument.ExpiryDate,
                    comp.Instrument.ExpiryDate.DayNumber - day.DayNumber, Fmt.Ist8601(a.AnchorTimeUtc), a.CenterStrike, Fmt.Ist8601(comp.QuoteTimestampUtc), comp.QuoteAgeSeconds, comp.Price0930, true,
                    "recorded anchor selection (existing OptionResidualModel.BuildAnchor); membership is frozen for the whole session and was known only from the anchor time",
                }.Select(Fmt.Cell).ToArray());
            }
        }

        return t;
    }

    // ===================================================================================================================== coverage
    private static List<object?[]> Coverage(Collected col, IReadOnlyList<BarCtx> ctxs, List<ObserverOptionInstrument> universe, List<TokenBar[]> tokenBars, FixedBasket? atm, FixedBasket? band)
    {
        var rows = new List<object?[]>();
        var date = col.Freeze.TradeDate;
        var bars = ctxs.Count;
        var anchorBars = atm is null ? 0 : ctxs.Count(c => c.Bar.EndAvailableAtUtc >= atm.AnchorTimeUtc);
        for (var ui = 0; ui < universe.Count; ui++)
        {
            var o = universe[ui];
            var role = (atm?.CeTokens.Concat(atm.PeTokens).Contains(o.Token) ?? false ? "atm|" : "") + (band?.CeTokens.Concat(band.PeTokens).Contains(o.Token) ?? false ? "band5" : "");
            var tbs = tokenBars.Select(r => r[ui]).ToArray();
            int Count(Func<TokenBar, bool> p) => tbs.Count(p);
            void R(string metric, int valid, string stale) => rows.Add(new object?[] { date, o.Token, o.TradingSymbol, o.OptionType == OptionType.Call ? "CE" : "PE", o.Strike, role, metric, bars, valid, bars - valid, bars == 0 ? null : valid / (double)bars, stale });
            R("strict_valid", Count(t => t.Observed), "valid iff token observed by bar end");
            R("enriched_valid", Count(t => t.Observed), "valid iff token observed by bar end");
            R("microdev_valid", Count(t => t.Book.MicroDevTw is not null), "valid iff usable book seconds > 0 in the bar");
            R("ofi_valid", Count(t => t.Book.Ofi is not null), "valid iff >= 1 valid transition in the bar");
            R("oi_valid", Count(t => t.OiChange is not null), "valid iff OI observed at both bar boundaries");
            R("oi_updated_in_bar", Count(t => t.OiUpdates > 0), "informational: OI value changed inside the bar");
            R("quote_asof_present", Count(t => t.Quote is not null), "two-sided quote observed by the bar end (age not filtered)");
            R("quote_asof_age_le_5s", Count(t => t.Quote is not null && (ctxs[t.Index].Bar.EndAvailableAtUtc - t.Quote.Value.At).TotalSeconds <= 5d), "descriptive only; no freshness filter applied");
        }

        foreach (var basket in new[] { atm, band }.Where(x => x is not null).Cast<FixedBasket>())
        {
            foreach (var (side, tokens) in new[] { ("ce", basket.CeTokens), ("pe", basket.PeTokens) })
            {
                var idx = tokens.Select(tk => universe.FindIndex(u => u.Token == tk)).ToArray();
                foreach (var (metric, valid) in new (string, Func<TokenBar, bool>)[]
                {
                    ("strict", t => t.Observed), ("enriched", t => t.Observed), ("microdev", t => t.Book.MicroDevTw is not null), ("ofi", t => t.Book.Ofi is not null), ("oi_change", t => t.OiChange is not null),
                })
                {
                    var allValid = Enumerable.Range(0, bars).Count(i => idx.All(ix => valid(tokenBars[i][ix])));
                    var allValidKnown = Enumerable.Range(0, bars).Count(i => ctxs[i].Bar.EndAvailableAtUtc >= basket.AnchorTimeUtc && idx.All(ix => valid(tokenBars[i][ix])));
                    rows.Add(new object?[] { date, "", "", side.ToUpperInvariant(), null, basket.Key, "basket_primary_valid:" + metric, bars, allValid, bars - allValid, bars == 0 ? null : allValid / (double)bars, $"all {tokens.Length} members valid; of which after the anchor: {allValidKnown}/{anchorBars}" });
                }
            }
        }

        if (atm is null)
        {
            rows.Add(new object?[] { date, "", "", "", null, "none", "fixed_baskets", bars, 0, bars, 0d, "anchor unavailable: fixed baskets UNAVAILABLE all day" });
        }

        return rows;
    }
}
