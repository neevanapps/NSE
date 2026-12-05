using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

public sealed class ExportResult
{
    public required IReadOnlyList<Col> Columns { get; init; }

    public required IReadOnlyList<BarCtx> Contexts { get; init; }

    public required CsvTable Wide { get; init; }

    public required CsvTable ContractBars { get; init; }

    public required CsvTable Baskets { get; init; }

    public required CsvTable FixedStrikeTable { get; init; }

    public required CsvTable PremiumBandTable { get; init; }

    /// <summary>Dataset v3: production futures-depth5-v2 per bar.</summary>
    public required CsvTable FuturesDepth5 { get; init; }

    /// <summary>Dataset v3: production options-depth5-v2 per bar x universe contract.</summary>
    public required CsvTable OptionsDepth5 { get; init; }

    /// <summary>Dataset v3: rolling 1/3/5/10/20-bar windows through the production MarketSummary calculators.</summary>
    public required CsvTable Rolling { get; init; }

    public required Collected Collected { get; init; }

    public required IReadOnlyList<BarExtras> Extras { get; init; }

    public required Dictionary<(int Bar, string Token), OptionLong.ContractBarFacts> ContractFacts { get; init; }

    public required Dictionary<string, OptionStrikeBarMetrics[]> SidePath { get; init; }

    public required List<FixedStrike.BarResult> AutoStrike { get; init; }

    public required List<FixedStrike.BarResult> FrozenStrike { get; init; }
}

public static class Exporter
{
    public static string Hash8(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8].ToLowerInvariant();

    public static string BandId(OptionBandSelection s)
        => string.Create(CultureInfo.InvariantCulture, $"BAND-{s.CenterStrike:0}-{s.ExpiryDate:yyyyMMdd}-{Hash8(string.Join(';', s.Calls.Select(x => x.Token)) + "|" + string.Join(';', s.Puts.Select(x => x.Token)))}");

    public static string ResidId(string tag, OptionResidualAnchor a, IEnumerable<OptionResidualAnchorComponent> comps)
        => string.Create(CultureInfo.InvariantCulture, $"RESID0930-{tag}-{a.CenterStrike:0}-{a.ExpiryDate:yyyyMMdd}-{Hash8(string.Join(';', comps.Select(x => x.Instrument.Token).OrderBy(x => x, StringComparer.Ordinal)))}");

    /// <summary>Pure function of the collected data: builds every table. Contexts are produced and consumed strictly in bar order.</summary>
    public static ExportResult Build(Collected col)
    {
        var freeze = col.Freeze;
        var columns = Columns.Build(freeze);
        var state = new DayState(col);
        var extras = Extras.Build(col);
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
            var c = new BarCtx { Index = ctxs.Count, Pkg = item.Pkg, Rec = item.Rec, Freeze = freeze, Prev = ctxs.Count == 0 ? null : ctxs[^1] };
            c.Extra["extras"] = extras[ctxs.Count];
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

            // the fixed 09:30 baskets exist only once the engine has frozen the anchor (the first input after 09:30:00): a bar that ended earlier cannot carry their identity
            var anchorKnown = item.Pkg.FutureBar.EndAvailableAtUtc > freeze.SignalStartUtc;
            c.Extra["resid_basket_atm_id"] = anchorKnown ? atmId : null;
            c.Extra["resid_basket_band_id"] = anchorKnown ? bandResidId : null;

            foreach (var (variant, tag) in new[] { (ResidualVariant.Atm, "atm"), (ResidualVariant.AtmPlusMinus2, "band") })
            {
                var r = Columns.Resid(c, variant);
                if (r is null)
                {
                    continue;
                }

                var rd = r.Reading;
                var point = new ResidualReadingPoint(c.Bar.BarSeq, r.IsAvailable, rd?.CEResidual ?? 0d, rd?.PEResidual ?? 0d, rd?.CEResidualPct ?? 0d, rd?.PEResidualPct ?? 0d, rd?.DirectionalResidualPct ?? 0d);
                var chosen = anchor is null ? [] : variant == ResidualVariant.Atm ? anchor.Calls.Concat(anchor.Puts).Where(x => x.IsCenterStrike).ToList() : anchor.Calls.Concat(anchor.Puts).ToList();
                var bases = new ResidualBases(chosen.Where(x => x.Instrument.OptionType == OptionType.Call).Sum(x => x.Price0930), chosen.Where(x => x.Instrument.OptionType == OptionType.Put).Sum(x => x.Price0930));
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

        var longTable = OptionLong.Build(col, ctxs, out var facts, out var sidePath);
        var (auto, frozen) = FixedStrike.Compute(col);
        var (futuresDepth5, optionsDepth5) = Depth5Tables.Build(col, ctxs);
        return new ExportResult
        {
            Columns = columns,
            Contexts = ctxs,
            Wide = wide,
            ContractBars = longTable,
            Baskets = BasketTable(col, ctxs, atmId, bandResidId),
            FixedStrikeTable = FixedStrike.Table(col, ctxs, auto, frozen),
            PremiumBandTable = PremiumBand.Build(col, ctxs, facts),
            FuturesDepth5 = futuresDepth5,
            OptionsDepth5 = optionsDepth5,
            Rolling = RollingWindows.Build(col, ctxs),
            Collected = col,
            Extras = extras,
            ContractFacts = facts,
            SidePath = sidePath,
            AutoStrike = auto,
            FrozenStrike = frozen,
        };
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
