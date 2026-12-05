using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>
/// nifty_&lt;date&gt;_fixed_strike_direction.csv: the Dashboard's CORE DIRECTION and OPTION CONTEXT rows per completed bar for (a) the strike an Auto-Follow-ON Dashboard shows at that bar (the selection
/// state machine <see cref="FixedStrikeSelection"/> fed with each completed bar's authoritative centre strike) and (b) the 09:30 frozen centre strike for the whole day. Every number is produced by the
/// Dashboard classes <see cref="FixedStrikeProjection"/> and <see cref="OptionDirectionRatios"/>.
/// </summary>
public static class FixedStrike
{
    private static readonly string[] CoreMetrics = ["price", "roll_price", "strict", "enriched", "oi", "microdev", "ofi"];
    private static readonly string[] ContextMetrics = ["iv", "activity"];
    private static readonly string[] Sides = ["ce", "pe", "dir"];
    private static readonly string[] Parts = ["raw", "num", "den", "pct"];

    public sealed record BarResult(double? Strike, FixedStrikeRow? Row, CoreDirectionRow? Core, OptionContextRow? Context, string? Why, FixedStrikeHistory? History = null);

    public static FixedStrikeCatalog Catalog(SessionFreeze freeze)
    {
        var strikes = freeze.Options.Where(o => o.ExpiryDate == freeze.WeeklyOptionExpiry).GroupBy(o => o.Strike).OrderBy(g => g.Key).Select(g =>
        {
            var ce = g.FirstOrDefault(o => o.OptionType == OptionType.Call);
            var pe = g.FirstOrDefault(o => o.OptionType == OptionType.Put);
            return new FixedStrikeContract(g.Key, ce?.Token, ce?.TradingSymbol, pe?.Token, pe?.TradingSymbol);
        }).ToList();
        return new FixedStrikeCatalog(freeze.WeeklyOptionExpiry, strikes);
    }

    /// <summary>Per bar: the Auto-Follow strike result and the frozen-09:30 strike result.</summary>
    public static (List<BarResult> Auto, List<BarResult> Frozen) Compute(Collected col)
    {
        var freeze = col.Freeze;
        var catalog = Catalog(freeze);
        var stored = col.Bars.SelectMany(b => (b.Pkg.OptionStrikes ?? []).Select(m => Rows.Strike(b.Pkg.FutureBar.BarSeq, b.Pkg.FutureBar.EndAvailableAtUtc, m))).ToList();
        var byToken = stored.GroupBy(r => r.Token, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var barList = col.Bars.Select(b => (b.Pkg.FutureBar.BarSeq, b.Pkg.FutureBar.EndAvailableAtUtc)).ToList();
        var selection = new FixedStrikeSelection();
        var auto = new List<BarResult>(col.Bars.Count);
        var frozen = new List<BarResult>(col.Bars.Count);
        var anchorStrike = freeze.ResidualAnchor?.CenterStrike;

        BarResult For(double? strike, int index, string missingWhy)
        {
            if (strike is not { } s)
            {
                return new BarResult(null, null, null, null, missingWhy);
            }

            var contract = catalog.Find(s);
            if (contract is null)
            {
                return new BarResult(s, null, null, null, "strike is not in the frozen universe");
            }

            var rows = new List<AdaptiveOptionStrikeBarRow>();
            if (contract.CeToken is { } ct && byToken.TryGetValue(ct, out var a))
            {
                rows.AddRange(a);
            }

            if (contract.PeToken is { } pt && byToken.TryGetValue(pt, out var b))
            {
                rows.AddRange(b);
            }

            var history = FixedStrikeProjection.Assemble(catalog, contract, barList.Take(index + 1).ToList(), rows, AdaptiveFixedClockV1.RollingWindowBars);
            var row = history.Rows.First(r => r.BarSeq == barList[index].BarSeq);
            return new BarResult(s, row, OptionDirectionRatios.Core(row), OptionDirectionRatios.Context(row.Ce, row.Pe), null, history);
        }

        for (var i = 0; i < col.Bars.Count; i++)
        {
            var p = col.Bars[i].Pkg;
            // the Dashboard's rule: the authoritative CenterStrike of the completed bar is the band row's centre (Call/Put metrics present)
            double? centre = p.OptionBand.Call is not null || p.OptionBand.Put is not null ? p.OptionBand.Selection?.CenterStrike : null;
            selection.OnCompletedBar(p.FutureBar.BarSeq, centre);
            auto.Add(For(selection.SelectedStrike, i, "no centre strike yet (the band was never available)"));
            frozen.Add(p.FutureBar.EndAvailableAtUtc > freeze.SignalStartUtc && anchorStrike is { } fs
                ? For(fs, i, "")
                : new BarResult(null, null, null, null, p.FutureBar.EndAvailableAtUtc <= freeze.SignalStartUtc ? "bar ended at/before 09:30:00, before the engine froze the 09:30 anchor" : "the engine could not build the 09:30 anchor (futures or option quotes not fresh at 09:30)"));
        }

        return (auto, frozen);
    }

    private static IEnumerable<string> BlockHeader(string prefix) =>
        CoreMetrics.SelectMany(m => Sides.SelectMany(s => Parts.Select(p => $"{prefix}core_{m}_{s}_{p}")))
            .Concat(ContextMetrics.SelectMany(m => Sides.SelectMany(s => Parts.Select(p => $"{prefix}ctx_{m}_{s}_{p}"))));

    private static readonly string[] DayCore = ["strict", "enriched", "oi", "microdev", "ofi"];
    private static readonly string[] DayCtx = ["price", "roll_price", "iv", "activity"];

    private static IEnumerable<string> DayHeader(string prefix) =>
        DayCore.SelectMany(m => Sides.SelectMany(s => Parts.Select(p => $"{prefix}dayavg_core_{m}_{s}_{p}")))
            .Concat(DayCtx.SelectMany(m => Sides.SelectMany(s => Parts.Select(p => $"{prefix}dayavg_ctx_{m}_{s}_{p}"))));

    /// <summary>The DAY AVG of the exact strike's history through the bar (the Dashboard's <see cref="OptionAverages.Of"/>).</summary>
    public static IEnumerable<object?> DayCells(BarResult r)
    {
        var none = RatioPart.None;
        var empty = new SideDirection(none, none, none);
        if (r.History is null)
        {
            return DayCore.Concat(DayCtx).SelectMany(_ => SideCells(empty));
        }

        var (core, ctx) = OptionAverages.Of(r.History);
        return new[] { core.Strict, core.Enriched, core.Oi, core.MicroDev, core.Ofi, ctx.Price, ctx.RollPrice, ctx.Iv, ctx.Activity }.SelectMany(SideCells);
    }

    private static IEnumerable<object?> PartCells(RatioPart p) => [p.Raw, p.Num, p.Den, p.Ratio];

    private static IEnumerable<object?> SideCells(SideDirection s) => PartCells(s.Ce).Concat(PartCells(s.Pe)).Concat(PartCells(s.Direction));

    private static IEnumerable<object?> BlockCells(BarResult r)
    {
        var none = RatioPart.None;
        var empty = new SideDirection(none, none, none);
        var core = r.Core;
        IEnumerable<SideDirection> coreSides = core is null
            ? CoreMetrics.Select(_ => empty)
            : [core.Price, core.RollPrice, core.Strict, core.Enriched, core.Oi, core.MicroDev, core.Ofi];
        IEnumerable<SideDirection> ctxSides = r.Context is null ? ContextMetrics.Select(_ => empty) : [r.Context.Iv, r.Context.Activity];
        return coreSides.Concat(ctxSides).SelectMany(SideCells);
    }

    public static CsvTable Table(Collected col, IReadOnlyList<BarCtx> ctxs, List<BarResult> auto, List<BarResult> frozen)
    {
        var header = new List<string> { "session_date", "bar_id", "bar_seq", "end_ist", "auto_strike", "auto_ce_token", "auto_pe_token", "auto_ce_row_present", "auto_pe_row_present", "auto_unavailable_reason", "f0930_strike", "f0930_ce_token", "f0930_pe_token", "f0930_ce_row_present", "f0930_pe_row_present", "f0930_unavailable_reason" };
        header.AddRange(BlockHeader("auto_"));
        header.AddRange(BlockHeader("f0930_"));
        header.AddRange(DayHeader("auto_"));
        header.AddRange(DayHeader("f0930_"));
        var catalog = Catalog(col.Freeze);
        var t = new CsvTable { Header = header };
        for (var i = 0; i < ctxs.Count; i++)
        {
            var c = ctxs[i];
            var cells = new List<object?> { col.Freeze.TradeDate, c.BarId, c.Bar.BarSeq, Fmt.Ist8601(c.Bar.EndAvailableAtUtc) };
            foreach (var r in new[] { auto[i], frozen[i] })
            {
                var contract = r.Strike is { } s ? catalog.Find(s) : null;
                cells.AddRange([r.Strike, contract?.CeToken, contract?.PeToken, r.Row is null ? null : r.Row.Ce is not null, r.Row is null ? null : r.Row.Pe is not null, r.Why]);
            }

            cells.AddRange(BlockCells(auto[i]));
            cells.AddRange(BlockCells(frozen[i]));
            cells.AddRange(DayCells(auto[i]));
            cells.AddRange(DayCells(frozen[i]));
            t.Rows.Add(cells.Select(Fmt.Cell).ToArray());
        }

        return t;
    }
}
