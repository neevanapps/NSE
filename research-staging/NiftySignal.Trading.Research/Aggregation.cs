using System.Globalization;
using System.Text;

namespace NiftySignal.Trading.Research;

public sealed record Exclusion(string TradeDate, string Reason);

public sealed record VariantAggregate(
    string VariantId,
    string Metric,
    string Reference,
    string Interpretation,
    int Sessions,
    int SessionsWithTrades,
    int ZeroTradeSessions,
    int Opportunities,
    int EntryAttempts,
    int TradesOpened,
    int ClosedTrades,
    int UnresolvedPositions,
    decimal Gross,
    decimal Costs,
    decimal Net,
    decimal NetExcludingProvisionalComponents,
    decimal? Expectancy,
    double? WinRate,
    double? MeanHoldingSeconds,
    double MedianTradesPerSession,
    int MinTradesPerSession,
    int MaxTradesPerSession,
    decimal MaxDrawdown,
    decimal? MeanMfe,
    decimal? MeanMae,
    int ExpiryTrades,
    decimal ExpiryNet,
    int NonExpiryTrades,
    decimal NonExpiryNet,
    string? BestSession,
    decimal? BestSessionNet,
    decimal? NetExcludingBestSession,
    decimal? BestTradeNet,
    decimal? NetExcludingBestTrade,
    IReadOnlyDictionary<string, int> RejectionReasons);

public sealed record SensitivityRow(string Metric, string Interpretation, decimal Net10, decimal Net15, int Trades10, int Trades15, decimal? Expectancy10, decimal? Expectancy15);

public sealed record AggregateReport(
    IReadOnlyList<string> Sessions,
    IReadOnlyList<Exclusion> Exclusions,
    IReadOnlyList<VariantAggregate> Variants,
    IReadOnlyList<SensitivityRow> Sensitivity);

/// <summary>Cross-session aggregation of the per-session results. Pure arithmetic over the recorded numbers; nothing is filtered, dropped or re-weighted, and every variant appears.</summary>
public static class ResearchAggregator
{
    public static AggregateReport Aggregate(IReadOnlyList<SessionResult> sessions, IReadOnlyList<Exclusion>? exclusions = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var ordered = sessions.OrderBy(s => s.TradeDate, StringComparer.Ordinal).ToList();
        var ids = ordered.SelectMany(s => s.Variants.Select(v => v.VariantId)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var aggregates = ids.Select(id => AggregateVariant(id, ordered)).ToList();
        return new AggregateReport(ordered.Select(s => s.TradeDate).ToList(), exclusions ?? Array.Empty<Exclusion>(), aggregates, Sensitivity(aggregates));
    }

    private static VariantAggregate AggregateVariant(string id, IReadOnlyList<SessionResult> sessions)
    {
        var rows = sessions.Select(s => (Session: s, Stats: s.Variants.FirstOrDefault(v => v.VariantId == id))).Where(x => x.Stats is not null).Select(x => (x.Session, Stats: x.Stats!)).ToList();
        var first = rows[0].Stats;
        var closedTrades = rows
            .SelectMany(r => r.Stats.Trades.Where(t => t.State == "Closed" && t.NetPnl is not null).Select(t => (r.Session, Trade: t)))
            .OrderBy(x => x.Trade.ClosedAtUtc)
            .ThenBy(x => x.Trade.PositionId, StringComparer.Ordinal)
            .ToList();
        var net = rows.Sum(r => r.Stats.ClosedNetPnl);
        var closedCount = rows.Sum(r => r.Stats.ClosedTrades);
        var perSession = rows.Select(r => r.Stats.TradesOpened).Order().ToList();
        var sessionNets = rows.Select(r => (r.Session.TradeDate, Net: r.Stats.ClosedNetPnl)).ToList();
        var bestSession = sessionNets.Count == 0 ? default : sessionNets.MaxBy(x => x.Net);
        var tradeNets = closedTrades.Select(x => x.Trade.NetPnl!.Value).ToList();
        var bestTrade = tradeNets.Count == 0 ? (decimal?)null : tradeNets.Max();
        var holds = closedTrades.Where(x => x.Trade.HoldingSeconds is not null).Select(x => x.Trade.HoldingSeconds!.Value).ToList();
        var mfes = closedTrades.Where(x => x.Trade.Mfe is not null).Select(x => x.Trade.Mfe!.Value).ToList();
        var maes = closedTrades.Where(x => x.Trade.Mae is not null).Select(x => x.Trade.Mae!.Value).ToList();
        var rejections = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, stats) in rows)
        {
            foreach (var (reason, count) in stats.RejectionReasons)
            {
                rejections[reason] = rejections.GetValueOrDefault(reason) + count;
            }
        }

        var expiryRows = rows.Where(r => r.Session.IsExpiryDay).ToList();
        var otherRows = rows.Where(r => !r.Session.IsExpiryDay).ToList();
        return new VariantAggregate(
            id,
            first.Metric,
            first.Reference,
            first.Interpretation,
            rows.Count,
            rows.Count(r => r.Stats.TradesOpened > 0),
            rows.Count(r => r.Stats.TradesOpened == 0),
            rows.Sum(r => r.Stats.Opportunities),
            rows.Sum(r => r.Stats.EntryAttempts),
            rows.Sum(r => r.Stats.TradesOpened),
            closedCount,
            rows.Sum(r => r.Stats.UnresolvedPositions),
            rows.Sum(r => r.Stats.ClosedGrossPnl),
            rows.Sum(r => r.Stats.ClosedCostsTotal),
            net,
            rows.Sum(r => r.Stats.ClosedNetPnlExcludingProvisionalComponents),
            closedCount > 0 ? net / closedCount : null,
            tradeNets.Count > 0 ? tradeNets.Count(n => n > 0m) / (double)tradeNets.Count : null,
            holds.Count > 0 ? holds.Average() : null,
            Median(perSession),
            perSession.Count > 0 ? perSession[0] : 0,
            perSession.Count > 0 ? perSession[^1] : 0,
            MaxDrawdown(tradeNets),
            mfes.Count > 0 ? mfes.Average() : null,
            maes.Count > 0 ? maes.Average() : null,
            expiryRows.Sum(r => r.Stats.ClosedTrades),
            expiryRows.Sum(r => r.Stats.ClosedNetPnl),
            otherRows.Sum(r => r.Stats.ClosedTrades),
            otherRows.Sum(r => r.Stats.ClosedNetPnl),
            sessionNets.Count == 0 ? null : bestSession.TradeDate,
            sessionNets.Count == 0 ? null : bestSession.Net,
            sessionNets.Count == 0 ? null : net - bestSession.Net,
            bestTrade,
            bestTrade is null ? null : net - bestTrade.Value,
            rejections);
    }

    /// <summary>Maximum peak-to-trough fall of the cumulative closed net P&amp;L over the trades in closing order (0 when the curve never falls below an earlier peak, starting from 0).</summary>
    public static decimal MaxDrawdown(IEnumerable<decimal> tradeNets)
    {
        decimal cumulative = 0m;
        decimal peak = 0m;
        decimal worst = 0m;
        foreach (var n in tradeNets)
        {
            cumulative += n;
            peak = Math.Max(peak, cumulative);
            worst = Math.Max(worst, peak - cumulative);
        }

        return worst;
    }

    public static double Median(IReadOnlyList<int> sorted)
        => sorted.Count == 0 ? 0d : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2d;

    private static IReadOnlyList<SensitivityRow> Sensitivity(IReadOnlyList<VariantAggregate> aggregates)
        => aggregates
            .Where(a => a.Reference == nameof(ReferenceMode.Prev10))
            .Select(a => (Ten: a, Fifteen: aggregates.FirstOrDefault(b => b.Metric == a.Metric && b.Interpretation == a.Interpretation && b.Reference == nameof(ReferenceMode.Prev15))))
            .Where(x => x.Fifteen is not null)
            .Select(x => new SensitivityRow(x.Ten.Metric, x.Ten.Interpretation, x.Ten.Net, x.Fifteen!.Net, x.Ten.ClosedTrades, x.Fifteen.ClosedTrades, x.Ten.Expectancy, x.Fifteen.Expectancy))
            .ToList();
}

/// <summary>Markdown rendering of the aggregate report. Every number is copied from the aggregate; the text only labels it.</summary>
public static class ReportWriter
{
    public static string Markdown(AggregateReport report, IReadOnlyList<SessionResult> sessions)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("# Standalone metric research checkpoint: results");
        sb.AppendLine();
        sb.AppendLine("**All sessions are Development data. Nothing below is validation, and no profitability claim follows from it.** Rules: docs/research/STANDALONE_METRICS_PREREGISTRATION.md (frozen before any session was run).");
        sb.AppendLine();
        sb.AppendLine($"Sessions included ({report.Sessions.Count}): {string.Join(", ", report.Sessions)}");
        sb.AppendLine();
        sb.AppendLine("## Coverage");
        sb.AppendLine();
        sb.AppendLine("| Session | Expiry day | DTE | Rows | Quarantined | Bars | Valid | Ready | First ready bar | Dir. residual bars | Fut. strict bars | Rel. strict bars | Fut. return bars |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var s in sessions.OrderBy(s => s.TradeDate, StringComparer.Ordinal))
        {
            sb.AppendLine(inv, $"| {s.TradeDate} | {(s.IsExpiryDay ? "yes" : "no")} | {s.DaysToExpiry} | {s.RowsOffered} | {s.RowsQuarantined} | {s.Bars} | {s.ValidBars} | {s.ReadyBars} | {s.FirstReadyBarEndIst ?? "n/a"} | {s.MetricAvailableBars.GetValueOrDefault("DirectionalResidualPct")} | {s.MetricAvailableBars.GetValueOrDefault("FuturesRollingStrictRatio")} | {s.MetricAvailableBars.GetValueOrDefault("RelativeRollingStrictRatio")} | {s.MetricAvailableBars.GetValueOrDefault("FuturesRollingReturnBps")} |");
        }

        sb.AppendLine();
        sb.AppendLine("Coverage exclusions:");
        if (report.Exclusions.Count == 0)
        {
            sb.AppendLine("- none recorded");
        }

        foreach (var e in report.Exclusions)
        {
            sb.AppendLine($"- {e.TradeDate}: {e.Reason}");
        }

        sb.AppendLine();
        sb.AppendLine("## All variants (none omitted)");
        sb.AppendLine();
        sb.AppendLine("Money in rupees for 650 units. Expectancy = closed net / closed trades. Drawdown = max peak-to-trough of the cumulative closed net in closing order across sessions.");
        sb.AppendLine();
        sb.AppendLine("| Variant | Sessions with trades / zero-trade | Opp. | Attempts | Opened | Closed | Unresolved | Gross | Costs | Net | Net excl. provisional | Expectancy | Win rate | Mean hold s | Trades/session median (min-max) | Max DD | Mean MFE | Mean MAE |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var a in report.Variants)
        {
            sb.AppendLine(inv, $"| {a.VariantId} | {a.SessionsWithTrades} / {a.ZeroTradeSessions} | {a.Opportunities} | {a.EntryAttempts} | {a.TradesOpened} | {a.ClosedTrades} | {a.UnresolvedPositions} | {a.Gross:F2} | {a.Costs:F2} | {a.Net:F2} | {a.NetExcludingProvisionalComponents:F2} | {Fmt(a.Expectancy)} | {Fmt(a.WinRate)} | {Fmt(a.MeanHoldingSeconds)} | {a.MedianTradesPerSession:F1} ({a.MinTradesPerSession}-{a.MaxTradesPerSession}) | {a.MaxDrawdown:F2} | {Fmt(a.MeanMfe)} | {Fmt(a.MeanMae)} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Expiry versus non-expiry, and concentration");
        sb.AppendLine();
        sb.AppendLine("| Variant | Expiry closed / net | Non-expiry closed / net | Best session (net) | Net without best session | Best trade net | Net without best trade |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var a in report.Variants)
        {
            sb.AppendLine(inv, $"| {a.VariantId} | {a.ExpiryTrades} / {a.ExpiryNet:F2} | {a.NonExpiryTrades} / {a.NonExpiryNet:F2} | {a.BestSession} ({Fmt(a.BestSessionNet)}) | {Fmt(a.NetExcludingBestSession)} | {Fmt(a.BestTradeNet)} | {Fmt(a.NetExcludingBestTrade)} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Reference-window sensitivity (Prev10 versus Prev15)");
        sb.AppendLine();
        sb.AppendLine("| Metric | Interpretation | Net (10) | Net (15) | Closed (10) | Closed (15) | Expectancy (10) | Expectancy (15) |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var r in report.Sensitivity)
        {
            sb.AppendLine(inv, $"| {r.Metric} | {r.Interpretation} | {r.Net10:F2} | {r.Net15:F2} | {r.Trades10} | {r.Trades15} | {Fmt(r.Expectancy10)} | {Fmt(r.Expectancy15)} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Rejection and blocking reasons (summed over sessions)");
        foreach (var a in report.Variants)
        {
            sb.AppendLine();
            sb.AppendLine($"- **{a.VariantId}**: {(a.RejectionReasons.Count == 0 ? "none" : string.Join("; ", a.RejectionReasons.Select(r => $"{r.Key}={r.Value}")))}");
        }

        return sb.ToString();
    }

    private static string Fmt(decimal? v) => v is null ? "n/a" : v.Value.ToString("F2", CultureInfo.InvariantCulture);

    private static string Fmt(double? v) => v is null ? "n/a" : v.Value.ToString("F2", CultureInfo.InvariantCulture);
}

/// <summary>CSV of the per-bar metric series of one session: the data for independent re-computation and for the later straddle (expansion / contraction) study.</summary>
public static class MetricCsv
{
    public static string Render(IReadOnlyList<MetricRow> rows)
    {
        var inv = CultureInfo.InvariantCulture;
        string F(double? v) => v is null ? string.Empty : v.Value.ToString("R", inv);
        var sb = new StringBuilder();
        sb.AppendLine("bar_seq,end_available_at_utc,signal_started,bar_valid,ready,directional_residual_pct,straddle_residual_pct,futures_rolling_strict_ratio,relative_rolling_strict_ratio_notional,futures_rolling_return_bps,residual_basket,residual_unavailable_reason,futures_close,futures_high,futures_low,band_center_strike,band_rolled,band_rolls_in_window");
        foreach (var r in rows)
        {
            sb.Append(r.BarSeq.ToString(inv)).Append(',')
                .Append(r.EndAvailableAtUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", inv)).Append(',')
                .Append(r.SignalStarted ? 1 : 0).Append(',').Append(r.BarValid ? 1 : 0).Append(',').Append(r.Ready ? 1 : 0).Append(',')
                .Append(F(r.DirectionalResidualPct)).Append(',').Append(F(r.StraddleResidualPct)).Append(',').Append(F(r.FuturesRollingStrictRatio)).Append(',')
                .Append(F(r.RelativeRollingStrictRatio)).Append(',').Append(F(r.FuturesRollingReturnBps)).Append(',')
                .Append('"').Append((r.ResidualBasket ?? string.Empty).Replace("\"", "\"\"")).Append('"').Append(',')
                .Append('"').Append((r.ResidualUnavailableReason ?? string.Empty).Replace("\"", "\"\"")).Append('"').Append(',')
                .Append(r.FuturesClose.ToString("R", inv)).Append(',').Append(r.FuturesHigh.ToString("R", inv)).Append(',').Append(r.FuturesLow.ToString("R", inv)).Append(',')
                .Append(F(r.BandCenterStrike)).Append(',').Append(r.BandRolled ? 1 : 0).Append(',').Append(r.BandRollsInWindow.ToString(inv)).AppendLine();
        }

        return sb.ToString();
    }
}