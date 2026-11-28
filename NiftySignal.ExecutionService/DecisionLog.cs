using System.Globalization;
using Microsoft.Extensions.Logging;
using NiftySignal.PaperEngineV2.Core.Evaluation;
using NiftySignal.PaperEngineV2.Core.Conditions;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Execution;

namespace NiftySignal.ExecutionService;

/// <summary>
/// The trade-decision log in the service's daily log file: for every completed bar and strategy one TradeDecision line (or TradeNotEvaluated with the reason), one TradeOutcome line when a placed order
/// resolves, and TradeWaiting lines when what a pending entry waits for changes. Written only AFTER the input is committed, so no line describes a decision that was never stored; inputs replayed during a
/// rebuild are not written again. Observation only: it reads the engine and the input and feeds nothing back; any failure in it is itself logged and contained.
/// </summary>
public sealed class DecisionLog(ILogger? log, TimeProvider clock, IReadOnlyList<CompiledStrategy> strategies)
{
    readonly Dictionary<string, (string Reason, DateTimeOffset Since, int Cycles)> _waiting = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _faults = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _classification = new(StringComparer.Ordinal);
    readonly FailureEpisode _own = new(log, clock, "Trade decision logging", "The ledger and the simulation are unaffected.");

    /// <summary>Processing position at the time of the input, for the decision lines.</summary>
    public sealed record Progress(DateTimeOffset? ProcessedThroughUtc, DateTimeOffset? OldestUnprocessedTickUtc, int? ObserverLastCompletedBar);

    /// <summary>A completed bar that no strategy evaluated.</summary>
    public void NotEvaluated(long sessionId, int barSeq, string reason)
    {
        foreach (var s in strategies)
            log?.LogWarning("TradeNotEvaluated session={SessionId} bar={BarSeq} strategy={StrategyId} v{Version}: {Reason}", sessionId, barSeq, s.Identity.StrategyId, s.Identity.Version, reason);
    }

    /// <summary>A new day or a rebuilt engine: waiting and fault states are described afresh.</summary>
    public void Reset()
    {
        _waiting.Clear(); _faults.Clear(); _classification.Clear();
    }

    /// <summary>Called after the input was committed (or needed no commit), with the opportunity rows that input produced.</summary>
    public void Committed(PaperEngine engine, ExecutionInput input, IReadOnlyList<OpportunityRecord> records, Progress progress)
    {
        try
        {
            foreach (var r in records.Where(r => r.Stage == OpportunityStage.Outcome))
                log?.LogInformation("TradeOutcome session={SessionId} decisionBar={BarSeq} resolvedBar={ResolvedBar} strategy={StrategyId} v{Version} at={At:O} direction={Direction} category={Category} reason={Reason} detail={Detail} result={Result} intent={IntentId} token={Token} event={EventRef}",
                    r.SessionId, r.BarSeq, r.ResolvedBarSeq, r.StrategyId, r.Version, input.Now, r.Direction, r.Category, r.Reason, r.Detail, r.OrderResult, r.IntentId, r.Token, r.EventRef);

            Faults(engine, input);
            if (input.Frame is { } frame)
            {
                foreach (var s in strategies) Bar(engine, s, input, frame, records, progress);
            }

            Waiting(engine, input.Now);
            _own.Succeeded();
        }
        catch (Exception ex)
        {
            _own.Failed(ex, $"session {input.SessionId}, bar {input.Frame?.Identity.BarSeq}");
        }
    }

    void Faults(PaperEngine engine, ExecutionInput input)
    {
        foreach (var r in engine.Runtimes)
        {
            if (r.FaultDetail is { } fault && !_faults.ContainsKey(r.StrategyId))
            {
                _faults[r.StrategyId] = fault;
                log?.LogError("Strategy FAULTED session={SessionId} bar={BarSeq} strategy={StrategyId}: it evaluates nothing further today and its open positions are Unresolved. {Fault}", input.SessionId, input.Frame?.Identity.BarSeq, r.StrategyId, fault);
            }

            if (r.ClassificationFailures > _classification.GetValueOrDefault(r.StrategyId))
            {
                _classification[r.StrategyId] = r.ClassificationFailures;
                log?.LogError(r.LastClassificationError, "Opportunity classification failed session={SessionId} strategy={StrategyId} ({Failures} so far): the decision stands, its opportunity row is missing.", input.SessionId, r.StrategyId, r.ClassificationFailures);
            }
        }
    }

    void Bar(PaperEngine engine, CompiledStrategy strategy, ExecutionInput input, MarketStateFrame frame, IReadOnlyList<OpportunityRecord> records, Progress progress)
    {
        var id = strategy.Identity.StrategyId;
        var bar = frame.Identity.BarSeq;
        var runtime = engine.Runtimes.FirstOrDefault(r => r.StrategyId == id);
        var decision = records.FirstOrDefault(r => r.Stage == OpportunityStage.Decision && r.StrategyId == id && r.BarSeq == bar);
        if (runtime is null || decision is null)
        {
            var why = runtime is null ? "the strategy is not activated: " + (engine.ActivationFailures.FirstOrDefault(a => a.StrategyId == id)?.Detail ?? "no runtime")
                : runtime.Faulted ? "the strategy is faulted"
                : !frame.Identity.Verified ? $"unverified frame ({input.Disposition?.BlockReasons}): signals are only evaluated on verified bars"
                : "no decision was recorded (bar already processed, or its classification failed)";
            log?.LogWarning("TradeNotEvaluated session={SessionId} bar={BarSeq} strategy={StrategyId} v{Version}: {Reason}", input.SessionId, bar, id, strategy.Identity.Version, why);
            return;
        }

        var status = runtime.Status();
        var positions = runtime.Positions().Where(p => p.State is not PositionState.Closed).Select(p => $"{p.PositionId} {p.Token} x{p.RemainingQuantity} {p.State}").ToList();
        var signalled = decision.Direction is "CE" or "PE";
        log?.LogInformation(
            "TradeDecision session={SessionId} bar={BarSeq} strategy={StrategyId} v{Version} barEnd={BarEnd:O} at={At:O} direction={Direction} category={Category} reason={Reason} detail={Detail} orderEligible={OrderEligible} orderAttempted={OrderAttempted} result={Result} intent={IntentId} token={Token} event={EventRef} "
            + "entriesAllowed={EntriesAllowed} entryBlock={EntryBlock} barBlock={BarBlock} waiting={Waiting} position={Positions} trades={Trades}/{MaxTrades} realizedToday={Realized} dailyLossLimit={LossLimit} riskBreached={RiskBreached} cash={Cash} verifiedBars={VerifiedBars} "
            + "processedThrough={ProcessedThrough:O} observerLastBar={ObserverBar} oldestUnprocessedTickAgeMs={LagMs} candidates={Candidates} conditions={Conditions}",
            input.SessionId, bar, id, strategy.Identity.Version, frame.Identity.BarEndAvailableAt, input.Now, decision.Direction, decision.Category, decision.Reason, decision.Detail, decision.OrderEligible, decision.OrderAttempted, decision.OrderResult, decision.IntentId, decision.Token, decision.EventRef,
            decision.EntriesAllowed, input.Safety.EntryBlock ?? "none", decision.Coverage, runtime.WaitReason ?? "nothing", positions.Count == 0 ? "flat" : string.Join(", ", positions), status.TradesToday, status.MaxDailyTrades, status.RealizedNetToday, strategy.Config.Risk.MaxDailyLoss, status.RiskBreached, status.Cash, status.VerifiedBars,
            progress.ProcessedThroughUtc, progress.ObserverLastCompletedBar, progress.OldestUnprocessedTickUtc is { } oldest ? (input.Now - oldest).TotalMilliseconds : 0d,
            signalled ? Candidates(strategy, frame, input, decision.Direction == "CE", status.Pending?.ReferenceToken) : "no signal side",
            ConditionTrace.Entry(strategy.Config, new EvaluationContext(frame, input.Previous)));
    }

    /// <summary>Every basket contract of the signalled side with the quote the decision could see, plus the Avg5 reference with its average.</summary>
    static string Candidates(CompiledStrategy strategy, MarketStateFrame frame, ExecutionInput input, bool call, string? reference)
    {
        string Quote(string token)
        {
            var q = input.Quotes.FirstOrDefault(x => x.Token == token);
            if (q is null) return "no quote";
            var mid = (q.Bid + q.Ask) / 2d;
            return string.Create(CultureInfo.InvariantCulture, $"bid {q.Bid} ask {q.Ask} mid {mid:0.###} spread {q.Ask - q.Bid:0.###} age {(input.Now - q.AvailableAt).TotalMilliseconds:0}ms");
        }

        var limits = string.Create(CultureInfo.InvariantCulture,
            $"premium [{strategy.Config.Premium.Min},{strategy.Config.Premium.Max}] maxQuoteAge {strategy.Config.Execution.MaxQuoteAgeMs}ms maxSpread {strategy.Config.Execution.MaxSpreadAbsolute?.ToString(CultureInfo.InvariantCulture) ?? "-"}/{strategy.Config.Execution.MaxSpreadFraction?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
        var slots = frame.Basket.Slots.Where(s => s.IsCall == call && s.Token is not null).Select(s => $"{s.Strike:0.##}{(s.Offset == 0 ? "(ATM)" : "")} [{s.Token}] {Quote(s.Token!)}");
        var avg5 = "";
        if (reference is not null)
        {
            var average = input.Averages.FirstOrDefault(a => a.Token == reference && a.BarSeq == frame.Identity.BarSeq)?.Average;
            avg5 = $" | avg5 reference [{reference}] {Quote(reference)} average {average?.ToString("0.###", CultureInfo.InvariantCulture) ?? "unavailable"}";
        }

        return $"{limits}: {string.Join("; ", slots)}{avg5}";
    }

    /// <summary>One line when a strategy starts waiting, when the reason changes and when it ends; identical cycles are only counted.</summary>
    void Waiting(PaperEngine engine, DateTimeOffset now)
    {
        foreach (var r in engine.Runtimes)
        {
            var reason = r.Status().Pending is null ? null : r.WaitReason;
            var had = _waiting.TryGetValue(r.StrategyId, out var known);
            if (had && known.Reason == reason) { _waiting[r.StrategyId] = known with { Cycles = known.Cycles + 1 }; continue; }
            if (had)
                log?.LogInformation("TradeWaiting ended strategy={StrategyId} reason={Reason} after {Seconds:0.0}s over {Cycles} cycle(s)", r.StrategyId, known.Reason, (now - known.Since).TotalSeconds, known.Cycles);
            if (reason is null) _waiting.Remove(r.StrategyId);
            else
            {
                _waiting[r.StrategyId] = (reason, now, 1);
                log?.LogInformation("TradeWaiting strategy={StrategyId} intent={IntentId} at={At:O}: {Reason}", r.StrategyId, r.Status().Pending!.IntentId, now, reason);
            }
        }
    }
}
