using System.Globalization;
using System.Text;

namespace NiftySignal.Trading.Research;

/// <summary>Audits that go with the results: the causal chain of every entry and exit, and the signals of the relative CE-PE ratio that sit near a basket re-centre.</summary>
public static class ResearchAudit
{
    public static string Markdown(IReadOnlyList<SessionResult> sessions)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        var allVariants = sessions.SelectMany(s => s.Variants.Select(v => (Session: s, Variant: v))).ToList();

        sb.AppendLine("## Causality audit (entries and signal exits)");
        sb.AppendLine();
        var entries = allVariants.SelectMany(x => x.Variant.Trades.Select(t => t.Entry)).Where(e => e is not null).ToList();
        var exits = allVariants.SelectMany(x => x.Variant.ExitTraces).ToList();
        sb.AppendLine(inv, $"- Entries traced: {entries.Count}; failing the causal check: {entries.Count(e => !e!.Causal)} (signal bar available <= opportunity <= intent; intent quote available <= intent; fill strictly after the intent and after the signal bar).");
        sb.AppendLine(inv, $"- Signal exits traced: {exits.Count}; failing: {exits.Count(e => !e.Causal)}; with an order: {exits.Count(e => e.OrderCreatedAtUtc is not null)}; with at least one fill: {exits.Count(e => e.FillAtUtc.Count > 0)} (request at/after the signal bar's availability; first attempt after it; every fill at/after the first attempt and strictly after the signal bar).");
        foreach (var bad in exits.Where(e => !e.Causal).Take(10))
        {
            sb.AppendLine($"  - FAILED: {bad.PositionId}: {bad.Note}");
        }

        sb.AppendLine();
        sb.AppendLine("## Relative CE-PE rolling ratio: signals near basket re-centres");
        sb.AppendLine();
        sb.AppendLine("The option band is re-centred on the futures price, so the 10-bar rolling ratio mixes bars of different bands. A crossing is flagged `affected` when the band was re-centred at the signal bar, inside the 10-bar rolling window, or inside the reference readings. The frozen rules were not changed.");
        sb.AppendLine();
        sb.AppendLine("| Variant | Crossings | Affected | Affected % | Closed trades from affected signals / net | from unaffected signals / net |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var g in allVariants.Where(x => x.Variant.Metric == nameof(ResearchMetric.RelativeRollingStrictRatio)).GroupBy(x => x.Variant.VariantId).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var crossings = g.SelectMany(x => x.Variant.Crossings).ToList();
            var trades = g.SelectMany(x => x.Variant.Trades).Where(t => t.State == "Closed" && t.NetPnl is not null).ToList();
            var aff = trades.Where(t => t.SignalAffectedByRecentre == true).ToList();
            var un = trades.Where(t => t.SignalAffectedByRecentre == false).ToList();
            var affected = crossings.Count(c => c.AffectedByRecentre);
            sb.AppendLine(inv, $"| {g.Key} | {crossings.Count} | {affected} | {(crossings.Count == 0 ? "n/a" : (100d * affected / crossings.Count).ToString("F1", inv))} | {aff.Count} / {aff.Sum(t => t.NetPnl!.Value):F2} | {un.Count} / {un.Sum(t => t.NetPnl!.Value):F2} |");
        }

        sb.AppendLine();
        sb.AppendLine("Per-crossing detail (bar, centre strike, previous centre, rolls in the 10-bar window, distinct centres in it, rolls among the reference readings) is in the per-session JSON files (`Crossings`).");
        return sb.ToString();
    }

    public static string PerSessionCsv(IReadOnlyList<SessionResult> sessions)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("trade_date,expiry_day,dte,variant,opportunities,attempts,opened,closed,unresolved,gross,costs,net,net_excl_provisional,mean_mfe,mean_mae,mean_hold_s");
        foreach (var s in sessions.OrderBy(s => s.TradeDate, StringComparer.Ordinal))
        {
            foreach (var v in s.Variants.OrderBy(v => v.VariantId, StringComparer.Ordinal))
            {
                var closed = v.Trades.Where(t => t.State == "Closed").ToList();
                var mfe = closed.Where(t => t.Mfe is not null).Select(t => t.Mfe!.Value).ToList();
                var mae = closed.Where(t => t.Mae is not null).Select(t => t.Mae!.Value).ToList();
                var hold = closed.Where(t => t.HoldingSeconds is not null).Select(t => t.HoldingSeconds!.Value).ToList();
                sb.AppendLine(string.Join(",", s.TradeDate, s.IsExpiryDay ? 1 : 0, s.DaysToExpiry, v.VariantId, v.Opportunities, v.EntryAttempts, v.TradesOpened, v.ClosedTrades, v.UnresolvedPositions,
                    v.ClosedGrossPnl.ToString(inv), v.ClosedCostsTotal.ToString(inv), v.ClosedNetPnl.ToString(inv), v.ClosedNetPnlExcludingProvisionalComponents.ToString(inv),
                    mfe.Count > 0 ? mfe.Average().ToString("F4", inv) : string.Empty, mae.Count > 0 ? mae.Average().ToString("F4", inv) : string.Empty, hold.Count > 0 ? hold.Average().ToString("F1", inv) : string.Empty));
            }
        }

        return sb.ToString();
    }
}
