using System.Globalization;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Core.Execution;
using NiftySignal.Trading.Core.Instruments;
using NiftySignal.Trading.Core.Reporting;
using NiftySignal.Trading.Core.Variants;

namespace NiftySignal.Trading.Research;

public sealed record MetricRow(
    long BarSeq,
    DateTimeOffset EndAvailableAtUtc,
    bool SignalStarted,
    bool BarValid,
    bool Ready,
    double? DirectionalResidualPct,
    double? StraddleResidualPct,
    double? FuturesRollingStrictRatio,
    double? RelativeRollingStrictRatio,
    double? FuturesRollingReturnBps,
    string? ResidualBasket,
    string? ResidualUnavailableReason,
    double FuturesClose,
    double FuturesHigh,
    double FuturesLow,
    double? BandCenterStrike,
    bool BandRolled,
    int BandRollsInWindow);

/// <summary>
/// Causal chain of one entry: the signal bar's availability, the opportunity, the entry intent and its quote, the fill. Every link must be at or after the
/// previous one and the fill strictly after the intent (execution latency): <see cref="Causal"/> is that check, recorded for every trade.
/// </summary>
public sealed record EntryTrace(
    long SignalBarSeq,
    DateTimeOffset SignalBarAvailableAtUtc,
    string OpportunityId,
    DateTimeOffset OpportunityCreatedAtUtc,
    DateTimeOffset IntentAtUtc,
    DateTimeOffset IntentQuoteAvailableAtUtc,
    long IntentQuoteSourceId,
    DateTimeOffset FillAtUtc,
    long? FillQuoteSourceId,
    decimal FillPrice,
    bool Causal);

/// <summary>
/// Causal chain of one signal exit: opposite signal bar available, request issued after a completed unit, order created, first attempt (after latency), fills
/// on executable bids with the quote source ids used. No fill at or before the signal bar's availability; the fill is never in the same instant as the request.
/// </summary>
public sealed record ExitTrace(
    string PositionId,
    long SignalBarSeq,
    DateTimeOffset SignalBarAvailableAtUtc,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? OrderCreatedAtUtc,
    DateTimeOffset? FirstAttemptAtUtc,
    IReadOnlyList<DateTimeOffset> FillAtUtc,
    IReadOnlyList<long?> FillQuoteSourceIds,
    IReadOnlyList<decimal> FillPrices,
    bool Causal,
    string Note);

public sealed record TradeRecord(
    string PositionId,
    string Token,
    string Side,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset? ClosedAtUtc,
    double? HoldingSeconds,
    long Quantity,
    decimal AvgEntryPrice,
    decimal? GrossPnl,
    decimal? Costs,
    decimal? NetPnl,
    IReadOnlyList<string> ExitReasons,
    decimal? Mfe,
    decimal? Mae,
    decimal? MfePct,
    decimal? MaePct,
    string? ExcursionCoverage,
    string State,
    EntryTrace? Entry,
    bool? SignalAffectedByRecentre);

public sealed record VariantSessionStats(
    string VariantId,
    string Metric,
    string Reference,
    string Interpretation,
    int Opportunities,
    int EntryAttempts,
    int TradesOpened,
    int ClosedTrades,
    int UnresolvedPositions,
    int PartialEntries,
    IReadOnlyDictionary<string, int> RejectionReasons,
    IReadOnlyDictionary<string, int> OpportunityEnds,
    IReadOnlyDictionary<string, int> ExitFillsByReason,
    decimal ClosedGrossPnl,
    decimal ClosedCostsTotal,
    decimal ClosedBrokerage,
    decimal ClosedNetPnl,
    decimal ClosedNetPnlExcludingProvisionalComponents,
    decimal UnrealisedGrossMarked,
    int UnavailableValuations,
    IReadOnlyDictionary<string, int> SignalStateCounts,
    int MetricValidBars,
    IReadOnlyList<TradeRecord> Trades,
    IReadOnlyList<ExitTrace> ExitTraces,
    IReadOnlyList<CrossingRecord> Crossings);

public sealed record SessionResult(
    string TradeDate,
    string WeeklyExpiry,
    bool IsExpiryDay,
    int DaysToExpiry,
    string Label,
    long RowsOffered,
    long RowsQuarantined,
    int Bars,
    int ValidBars,
    int SignalStartedBars,
    int ReadyBars,
    string? FirstReadyBarEndIst,
    IReadOnlyDictionary<string, int> MetricAvailableBars,
    int EngineOutputs,
    string ConfigVersion,
    string ConfigHash,
    string LiquidationConfiguration,
    string CostConfiguration,
    IReadOnlyList<string> Notes,
    IReadOnlyList<VariantSessionStats> Variants);

public sealed record SessionRun(SessionResult Result, IReadOnlyList<MetricRow> MetricRows, RunResult Engine, IReadOnlyList<EngineOutput> Outputs, StraddleStudyResult Straddle);

/// <summary>
/// Runs ONE recorded (or synthetic) session through the existing shared engine with every variant of the matrix as an independent book (contract
/// section A.16), executes the opposite-crossing exit, and condenses the outputs into <see cref="SessionResult"/>. No result is tuned, filtered or
/// dropped: every variant is returned whatever it did.
/// </summary>
public static class SessionRunner
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    public static SessionRun Run(SessionFreeze freeze, TranslatorOptions translator, IEnumerable<SourceTick> rows, IReadOnlyList<ResearchVariant> variants, string label, int pageSize = 5_000)
    {
        ArgumentNullException.ThrowIfNull(freeze);
        ArgumentNullException.ThrowIfNull(rows);
        var config = HarnessSettings.Config("research-standalone", variants.Select(v => v.ToSpec()));
        var feed = new BarMetricsFeed();
        var strategies = variants.ToDictionary(v => v.Id, v => new ResearchSignalStrategy(v, feed), StringComparer.Ordinal);
        var run = new TradingRun(
            freeze,
            translator,
            config,
            strategies.ToDictionary(s => s.Key, s => (IBaseStrategy)s.Value, StringComparer.Ordinal),
            new RunSettings { RunId = "research-" + freeze.TradeDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture), RunMode = "Historical" },
            new RecorderOptions { CheckpointEvery = 5_000 });

        var metricRows = new List<MetricRow>();
        var barAvailability = new Dictionary<long, DateTimeOffset>();
        var metricAvailable = Enum.GetValues<ResearchMetric>().ToDictionary(m => m, _ => 0);
        run.BarObserver = bar =>
        {
            feed.Add(bar);
            barAvailability[bar.Event.BarSeq] = bar.Event.AvailableAt;
            var info = bar.Event.Info;
            var residual = MetricExtractor.Residual(bar.Metrics);
            var row = new MetricRow(
                bar.Event.BarSeq,
                bar.Event.AvailableAt,
                info?.SignalStarted ?? false,
                info?.IsValid ?? false,
                info?.Ready ?? false,
                MetricExtractor.Read(ResearchMetric.DirectionalResidualPct, bar.Metrics),
                MetricExtractor.Read(ResearchMetric.StraddleResidualPct, bar.Metrics),
                MetricExtractor.Read(ResearchMetric.FuturesRollingStrictRatio, bar.Metrics),
                MetricExtractor.Read(ResearchMetric.RelativeRollingStrictRatio, bar.Metrics),
                MetricExtractor.Read(ResearchMetric.FuturesRollingReturnBps, bar.Metrics),
                residual?.BasketIdentity,
                residual?.UnavailableReason,
                bar.Metrics.Close,
                bar.Metrics.High,
                bar.Metrics.Low,
                bar.Band?.CenterStrike,
                bar.Band?.BandRolled ?? false,
                bar.Band?.RollsInWindow ?? 0);
            metricRows.Add(row);
            if (row.SignalStarted && row.BarValid)
            {
                Count(metricAvailable, ResearchMetric.DirectionalResidualPct, row.DirectionalResidualPct);
                Count(metricAvailable, ResearchMetric.StraddleResidualPct, row.StraddleResidualPct);
                Count(metricAvailable, ResearchMetric.FuturesRollingStrictRatio, row.FuturesRollingStrictRatio);
                Count(metricAvailable, ResearchMetric.RelativeRollingStrictRatio, row.RelativeRollingStrictRatio);
                Count(metricAvailable, ResearchMetric.FuturesRollingReturnBps, row.FuturesRollingReturnBps);
            }
        };

        var driver = new OppositeCrossingExitDriver(run, strategies);
        run.UnitObserver = driver.OnUnit;
        var engine = HistoricalAdapter.Run(run, rows, new HistoricalOptions { PageSize = pageSize });

        var summaries = run.Engine.DailySummaries(run.Horizon).ToDictionary(s => s.VariantId, StringComparer.Ordinal);
        var outputs = run.Engine.Outputs.ToList();
        var stats = variants.Select(v => StatsOf(v, strategies[v.Id], summaries[v.Id], run, outputs, driver, barAvailability)).ToList();
        var notes = new List<string>
        {
            "Development data. No profitability claim.",
            $"Exit-driver requests: {driver.Requests.Count}; requests skipped because the position had no unreserved quantity: {driver.SkippedNoUnreserved}.",
            $"Trades whose causal chain check failed: entries {stats.Sum(s => s.Trades.Count(t => t.Entry is { Causal: false }))}, exits {stats.Sum(s => s.ExitTraces.Count(t => !t.Causal))} (must be 0).",
        };
        var isExpiry = freeze.WeeklyOptionExpiry == freeze.TradeDate;
        var result = new SessionResult(
            freeze.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            freeze.WeeklyOptionExpiry.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            isExpiry,
            freeze.WeeklyOptionExpiry.DayNumber - freeze.TradeDate.DayNumber,
            label,
            engine.Translator.Input,
            engine.Translator.Quarantined,
            engine.Readiness.Bars,
            engine.Readiness.ValidBars,
            engine.Readiness.SignalStartedBars,
            engine.Readiness.ReadyBars,
            engine.Readiness.FirstReadyBarEnd is { } t ? t.ToOffset(Ist).ToString("HH:mm:ss", CultureInfo.InvariantCulture) : null,
            metricAvailable.ToDictionary(k => k.Key.ToString(), k => k.Value, StringComparer.Ordinal),
            engine.Outputs,
            config.ConfigVersion,
            config.ComputeHash().Value,
            $"HARNESS TEST-ONLY liquidation start {HarnessSettings.LiquidationStart:HH\\:mm\\:ss} IST ({HarnessSettings.LiquidationProvenance}); entries [09:30:00, 15:00:00) IST; target flat by 15:10 IST; session end per configuration; positions still open at the end are reported UnresolvedAtClose, never closed in the books",
            $"cost schedule {summaries.Values.First().CostScheduleVersion} ({summaries.Values.First().CostSourceStatus}); provisional components: {string.Join(",", summaries.Values.First().ProvisionalComponents)}; brokerage {HarnessSettings.BrokerageProvenance}",
            notes,
            stats);
        var straddle = StraddleStudy.Compute(result.TradeDate, isExpiry, metricRows);
        return new SessionRun(result, metricRows, engine, outputs, straddle);
    }

    private static void Count(Dictionary<ResearchMetric, int> counts, ResearchMetric metric, double? value)
    {
        if (value is { } v && double.IsFinite(v))
        {
            counts[metric]++;
        }
    }

    private static VariantSessionStats StatsOf(
        ResearchVariant v,
        ResearchSignalStrategy strategy,
        VariantDailySummary s,
        TradingRun run,
        IReadOnlyList<EngineOutput> allOutputs,
        OppositeCrossingExitDriver driver,
        IReadOnlyDictionary<long, DateTimeOffset> barAvailability)
    {
        var outputs = allOutputs.Where(o => o.VariantId == v.Id).ToList();
        var closedByPosition = outputs.OfType<PositionClosed>().ToDictionary(c => c.PositionId, StringComparer.Ordinal);
        var fills = outputs.OfType<FillRecord>().ToList();
        var sellReasons = fills.Where(f => f.Side == NiftySignal.Trading.Core.Costs.TradeSide.Sell)
            .GroupBy(f => f.PositionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(f => f.Reason?.ToString() ?? "Unspecified").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var excursions = s.Excursions.ToDictionary(e => e.PositionId, StringComparer.Ordinal);
        var intents = outputs.OfType<EntryIntent>().ToDictionary(i => i.IntentId, StringComparer.Ordinal);
        var opportunities = run.Engine.Variants.AllOpportunities.Where(o => o.VariantId == v.Id).ToDictionary(o => o.Id, StringComparer.Ordinal);
        var trades = new List<TradeRecord>();
        foreach (var p in run.Engine.Execution.PositionsOf(v.Id).OrderBy(p => p.OpenedAt).ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            closedByPosition.TryGetValue(p.Id, out var closed);
            excursions.TryGetValue(p.Id, out var ex);
            var firstBuy = fills.Where(f => f.PositionId == p.Id && f.Side == NiftySignal.Trading.Core.Costs.TradeSide.Buy).OrderBy(f => f.At).FirstOrDefault();
            EntryTrace? entry = null;
            bool? affected = null;
            if (firstBuy is not null && intents.TryGetValue(firstBuy.OrderId, out var intent) && opportunities.TryGetValue(intent.OpportunityId, out var opportunity))
            {
                var signalBar = opportunity.EpisodeStartBarSeq;
                var signalAt = barAvailability.TryGetValue(signalBar, out var at) ? at : opportunity.CreatedAt;
                var causal = opportunity.CreatedAt >= signalAt && intent.At >= opportunity.CreatedAt && intent.QuoteAvailableAt <= intent.At && firstBuy.At > intent.At && firstBuy.At > signalAt;
                entry = new EntryTrace(signalBar, signalAt, opportunity.Id, opportunity.CreatedAt, intent.At, intent.QuoteAvailableAt, intent.QuoteSourceId, firstBuy.At, firstBuy.QuoteSourceId, firstBuy.Price, causal);
                var crossing = strategy.Crossings.Where(c => c.BarSeq <= signalBar).OrderByDescending(c => c.BarSeq).FirstOrDefault();
                affected = v.Metric == ResearchMetric.RelativeRollingStrictRatio ? crossing?.AffectedByRecentre : null;
            }

            trades.Add(new TradeRecord(
                p.Id,
                p.Contract.Token,
                p.Contract.Side == OptionSide.Call ? "CE" : "PE",
                p.OpenedAt,
                closed?.At,
                closed is null ? null : (closed.At - p.OpenedAt).TotalSeconds,
                p.EntryQuantity,
                p.AvgEntryPrice,
                closed?.GrossPnl,
                closed?.TotalCosts,
                closed?.NetPnl,
                sellReasons.TryGetValue(p.Id, out var reasons) ? reasons : new List<string>(),
                ex?.Mfe,
                ex?.Mae,
                ex?.MfePct,
                ex?.MaePct,
                ex?.Coverage.ToString(),
                p.State.ToString(),
                entry,
                affected));
        }

        var exitTraces = new List<ExitTrace>();
        foreach (var request in driver.Requests.Where(r => r.VariantId == v.Id))
        {
            var order = outputs.OfType<ExitOrderCreated>()
                .Where(o => o.PositionId == request.PositionId && o.Reason == ExitReason.StrategyExit && o.At >= request.RequestedAt)
                .OrderBy(o => o.At).FirstOrDefault();
            var exitFills = order is null
                ? new List<FillRecord>()
                : fills.Where(f => f.OrderId == order.OrderId).OrderBy(f => f.At).ToList();
            var notes = new List<string>();
            var causal = request.RequestedAt >= request.SignalBarAvailableAt;
            if (!causal)
            {
                notes.Add("request earlier than the signal bar's availability");
            }

            if (order is not null)
            {
                if (order.At < request.RequestedAt || order.FirstAttemptAt <= request.SignalBarAvailableAt)
                {
                    causal = false;
                    notes.Add("order created before the request or first attempt not after the signal bar");
                }

                if (exitFills.Any(f => f.At < order.FirstAttemptAt || f.At <= request.SignalBarAvailableAt))
                {
                    causal = false;
                    notes.Add("a fill at or before the first attempt / the signal bar's availability");
                }
            }
            else
            {
                notes.Add("no order recorded for the request (position may have been closed by liquidation first)");
            }

            exitTraces.Add(new ExitTrace(
                request.PositionId,
                request.SignalBarSeq,
                request.SignalBarAvailableAt,
                request.RequestedAt,
                order?.At,
                order?.FirstAttemptAt,
                exitFills.Select(f => f.At).ToList(),
                exitFills.Select(f => f.QuoteSourceId).ToList(),
                exitFills.Select(f => f.Price).ToList(),
                causal,
                string.Join("; ", notes)));
        }

        return new VariantSessionStats(
            v.Id,
            v.Metric.ToString(),
            v.Reference.ToString(),
            v.Interpretation.ToString(),
            s.OpportunitiesCreated,
            s.EntryAttempts,
            s.TradesOpened,
            s.ClosedTrades,
            s.UnresolvedPositions,
            s.PartialEntries,
            new SortedDictionary<string, int>(s.RejectionReasons.ToDictionary(k => k.Key, k => k.Value), StringComparer.Ordinal),
            new SortedDictionary<string, int>(s.OpportunityEnds.ToDictionary(k => k.Key, k => k.Value), StringComparer.Ordinal),
            new SortedDictionary<string, int>(s.ExitFillsByReason.ToDictionary(k => k.Key, k => k.Value), StringComparer.Ordinal),
            s.ClosedGrossPnl,
            s.ClosedTradeCosts.Total,
            s.ClosedTradeCosts.Brokerage,
            s.ClosedNetPnl,
            s.ClosedNetPnlExcludingProvisionalComponents,
            s.UnrealisedGrossMarked,
            s.UnavailableValuations,
            strategy.StateCounts.ToDictionary(k => k.Key.ToString(), k => k.Value, StringComparer.Ordinal),
            strategy.ValidReadings,
            trades,
            exitTraces,
            strategy.Crossings);
    }
}

public sealed record ExitRequest(string VariantId, string PositionId, long SignalBarSeq, DateTimeOffset SignalBarAvailableAt, DateTimeOffset RequestedAt);

/// <summary>
/// Executes the "exit on the defined opposite crossing" rule through the engine's existing strategy-exit path
/// (<see cref="ExecutionEngine.RequestStrategyExit"/>): after each completed unit, a variant whose open position is on one option side while its signal
/// now asks, strictly, for the other side gets a whole-position exit request. An undefined or neutral signal never exits (no data is not a signal), and
/// nothing is closed in the books without a fill: the exit is a normal order that fills on executable bids or stays working.
/// <para>
/// Causality: the signal state is computed by the strategy when the completed bar is processed, so the request is made at the earliest AFTER that bar's
/// availability (the engine clock then equals the bar's group instant); the order's first attempt is a configured latency later and a fill needs a quote
/// at or after that attempt. Each request is recorded with the signal bar and the engine time so that the chain can be audited (<see cref="ExitTrace"/>).
/// The driver only calls the public engine method and changes no engine code.
/// </para>
/// </summary>
public sealed class OppositeCrossingExitDriver(TradingRun run, IReadOnlyDictionary<string, ResearchSignalStrategy> strategies)
{
    public List<ExitRequest> Requests { get; } = new();

    public int SkippedNoUnreserved { get; private set; }

    public void OnUnit(UnitInfo unit)
    {
        if (unit.Kind == UnitKind.Finish)
        {
            return;
        }

        foreach (var (variantId, strategy) in strategies)
        {
            if (strategy.WantedSide is not { } wanted)
            {
                continue;
            }

            foreach (var position in run.Engine.Execution.PositionsOf(variantId).Where(p => p.State == PositionState.Open && p.Contract.Side != wanted))
            {
                if (position.OpenQuantity - position.ReservedExitQuantity <= 0)
                {
                    SkippedNoUnreserved++;
                    continue;
                }

                var now = run.Loop.Now;
                run.Engine.Execution.RequestStrategyExit(variantId, position.Id, null, run.Loop);
                Requests.Add(new ExitRequest(variantId, position.Id, strategy.LastBarSeq, strategy.LastBarAvailableAt, now));
            }
        }
    }
}
