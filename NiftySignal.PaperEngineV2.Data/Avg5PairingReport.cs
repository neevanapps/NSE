using System.Globalization;
using System.Text;
using NiftySignal.PaperEngineV2.Execution;

namespace NiftySignal.PaperEngineV2.Data;

/// <summary>One line of the original-versus-AVG5 comparison: the original trade and, when it was paired, the AVG5 trade bound to it.</summary>
public sealed record Avg5PairRow(
    string Status, string OriginalStrategy, string OriginalTradeId, string OriginalContract, string OriginalRight, double? OriginalStrike, DateOnly? OriginalExpiry, int OriginalQuantity,
    DateTimeOffset OriginalEntryAt, decimal OriginalEntryPrice, DateTimeOffset? OriginalExitAt, decimal? OriginalExitPrice, string? OriginalExitReason, decimal? OriginalNetPnl,
    string? Avg5Strategy, string? Avg5TradeId, string? Avg5Contract, double? Avg5Strike, DateOnly? Avg5Expiry, int? Avg5Quantity, DateTimeOffset? Avg5EntryAt, decimal? Avg5EntryPrice, double? EntryDelaySeconds,
    DateTimeOffset? Avg5ExitAt, decimal? Avg5ExitPrice, string? Avg5ExitReason, decimal? Avg5NetPnl);

/// <summary>
/// The agreed original-versus-AVG5 report (Item 2), derived ONLY from the append-only paper ledger events (read-only; nothing is written or recomputed): one row per original trade of a strategy that has a parent-bound
/// AVG5 variant, with the paired AVG5 trade (contract, strike, expiry, quantity, entry time and price, entry delay, actual exit time and price, realized net P&amp;L, which already includes any booked partial) or the status
/// <c>UnmatchedOriginal</c> when the original never had an AVG5 trade. Times are exported as IST.
/// </summary>
public static class Avg5PairingReport
{
    public const string AvgSuffix = "_AVG5";
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    /// <param name="events">Ledger events of the period (any order).</param>
    /// <param name="originals">Original strategy ids known to have an AVG5 variant (for example from the configuration); ids seen as <c>ParentStrategyId</c> or as <c>X</c> of an <c>X_AVG5</c> strategy are always included.</param>
    public static IReadOnlyList<Avg5PairRow> Build(IEnumerable<PaperEvent> events, IEnumerable<string>? originals = null)
    {
        var all = events.OrderBy(e => e.At).ToList();
        var pairs = all.OfType<Avg5ParentPaired>().ToList();
        var parentIds = new HashSet<string>(originals ?? [], StringComparer.Ordinal);
        foreach (var p in pairs) parentIds.Add(p.ParentStrategyId);
        foreach (var s in all.Select(e => e.StrategyId).Distinct().Where(s => s.EndsWith(AvgSuffix, StringComparison.Ordinal))) parentIds.Add(s[..^AvgSuffix.Length]);

        var orders = all.OfType<EntryOrderPlaced>().GroupBy(o => (o.StrategyId, o.IntentId)).ToDictionary(g => g.Key, g => g.First());
        var fills = all.OfType<EntryFilled>().ToDictionary(f => (f.StrategyId, f.PositionId), f => f);
        var exits = all.OfType<ExitFilled>().GroupBy(x => (x.StrategyId, x.PositionId)).ToDictionary(g => g.Key, g => g.Last());
        var pairByParent = pairs.GroupBy(p => (p.ParentStrategyId, p.ParentTradeId)).ToDictionary(g => g.Key, g => g.First());

        var rows = new List<Avg5PairRow>();
        foreach (var parent in all.OfType<EntryFilled>().Where(f => parentIds.Contains(f.StrategyId)))
        {
            orders.TryGetValue((parent.StrategyId, parent.IntentId), out var order);
            exits.TryGetValue((parent.StrategyId, parent.PositionId), out var parentExit);
            Avg5PairRow Row(string status, Avg5ParentPaired? pair)
            {
                EntryFilled? childFill = null; ExitFilled? childExit = null;
                if (pair is not null) { fills.TryGetValue((pair.StrategyId, pair.PositionId), out childFill); exits.TryGetValue((pair.StrategyId, pair.PositionId), out childExit); }
                return new Avg5PairRow(status, parent.StrategyId, parent.PositionId, parent.Token, parent.Right.ToString(), order?.Strike, order?.Expiry, parent.Quantity,
                    parent.At, parent.FillPrice, parentExit?.At, parentExit?.FillPrice, parentExit?.Reason.ToString(), parentExit?.NetPnl,
                    pair?.StrategyId, pair?.PositionId, pair?.ExecutionToken, pair?.Strike, pair?.Expiry, pair?.Quantity, childFill?.At, childFill?.FillPrice, pair?.EntryDelaySeconds,
                    childExit?.At, childExit?.FillPrice, childExit?.Reason.ToString(), childExit?.NetPnl);
            }

            if (pairByParent.TryGetValue((parent.StrategyId, parent.PositionId), out var paired))
                rows.Add(Row(exits.ContainsKey((paired.StrategyId, paired.PositionId)) ? "Paired" : "PairedOpen", paired));
            else rows.Add(Row("UnmatchedOriginal", null));
        }

        return rows;
    }

    static string Cell(object? value) => value switch
    {
        null => "",
        DateTimeOffset t => t.ToOffset(Ist).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => Quote(value.ToString() ?? ""),
    };

    static string Quote(string s) => s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    public static string ToCsv(IEnumerable<Avg5PairRow> rows)
    {
        var props = typeof(Avg5PairRow).GetProperties();
        var sb = new StringBuilder().AppendLine(string.Join(',', props.Select(p => p.Name)));
        foreach (var row in rows) sb.AppendLine(string.Join(',', props.Select(p => Cell(p.GetValue(row)))));
        return sb.ToString();
    }

    /// <summary>Reads the ledger events of [<paramref name="fromInclusive"/>, <paramref name="toExclusive"/>) in 10-minute windows (each read is bounded); a window that fills the bound throws instead of silently truncating.</summary>
    public static async Task<IReadOnlyList<Avg5PairRow>> ReadAsync(PostgresEventStore store, DateTimeOffset fromInclusive, DateTimeOffset toExclusive, IEnumerable<string>? originals, CancellationToken ct)
    {
        var events = new List<PaperEvent>();
        for (var from = fromInclusive; from < toExclusive; from = from.AddMinutes(10))
        {
            var to = from.AddMinutes(10) < toExclusive ? from.AddMinutes(10) : toExclusive;
            var page = await store.ReadAsync(from, to, null, PostgresEventStore.MaxRead, ct);
            if (page.Count >= PostgresEventStore.MaxRead) throw new InvalidOperationException($"more than {PostgresEventStore.MaxRead} ledger events in one 10-minute window starting {from:O}: the report refuses to truncate");
            events.AddRange(page);
        }

        return Build(events, originals);
    }
}
