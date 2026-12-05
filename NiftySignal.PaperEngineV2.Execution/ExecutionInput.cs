using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Core.Pipeline;

namespace NiftySignal.PaperEngineV2.Execution;

/// <summary>India VIX as last observed, with the instant it became available.</summary>
public sealed record VixReading(double Value, DateTimeOffset ObservedAt);

/// <summary>The completed-bar average price of one exact contract ending at <see cref="BarSeq"/> (null = unavailable: no bridging, no zero-fill).</summary>
public sealed record ContractAverage(string Token, double? Average, int BarSeq);

/// <summary>
/// The safety verdict evaluated outside the strategy: <see cref="EntryBlock"/> (non-null) forbids new entries and fills and cancels an outstanding order; on its own it is TEMPORARY and a waiting Avg5 intent
/// survives it. <see cref="Invalidate"/> (non-null) means pending directional intents are no longer safe and are consumed. <see cref="Flatten"/> (non-null) additionally requests the exit of every open position
/// and always invalidates. Nothing here can ever prevent an exit.
/// </summary>
public sealed record SafetyState(string? EntryBlock = null, string? Flatten = null, string? Invalidate = null)
{
    public static readonly SafetyState Healthy = new();

    /// <summary>A <see cref="Flatten"/> reason that starts with this is the processing-lag limit: the exit it requests carries the reason in the ledger.</summary>
    public const string ProcessingLagPrefix = "observer processing lag reached";

    /// <summary>A <see cref="Flatten"/> reason that starts with this is the market-data interruption limit; the exit it requests carries the reason in the ledger.</summary>
    public const string InterruptionPrefix = "market data interruption reached";
}

/// <summary>
/// The market-data integrity mark journaled with an input, so a replay reaches the same verdicts. <see cref="BarContamination"/> says why the input's completed bar is affected (null = clean).
/// <see cref="EarlierBar"/> names a bar before it (already evaluated, or never evaluated) found to be affected (0 = none). An input WITHOUT a mark (journaled before this existed) changes nothing.
/// </summary>
public sealed record IntegrityState(string? BarContamination = null, int EarlierBar = 0, string? EarlierCause = null)
{
    public static readonly IntegrityState Clean = new();
}

/// <summary>
/// The state of an AVG5 strategy's ORIGINAL strategy as seen by the engine just before the AVG5 strategy steps (derived from the original runtime, which always steps first: its id sorts first). It is not journaled:
/// a replay rebuilds it identically because the original's state is itself rebuilt from the same inputs. <see cref="ActiveTradeId"/> is the position id of the original's single Open position, or null when it holds
/// none (flat, exit pending, closed, unresolved) or holds more than one (<see cref="Ambiguous"/>: no pairing is ever guessed).
/// </summary>
public sealed record ParentTradeView(string StrategyId, string? ActiveTradeId, OptionRight Right, string? Token, DateTimeOffset? EntryAt, bool Ambiguous = false);

/// <summary>
/// Everything one execution step may look at. A strategy decides from this input and its own state ONLY, so a journal of the inputs that changed state replays to the identical ledger.
/// <see cref="Now"/> is the decision instant: every fill needs a quote that became available strictly after the decision it fills.
/// </summary>
public sealed record ExecutionInput(
    DateTimeOffset Now, DateOnly TradeDate, long SessionId, IReadOnlyList<QuoteSnapshot> Quotes, VixReading? Vix, IReadOnlyList<ContractAverage> Averages, SafetyState Safety,
    MarketStateFrame? Frame = null, MarketStateFrame? Previous = null, FrameDisposition? Disposition = null, IntegrityState? Integrity = null)
{
    /// <summary>The original strategy's trade this input's AVG5 strategy is bound to; set by the engine per strategy, never part of the journaled input.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ParentTradeView? Parent { get; init; }

    /// <summary>The bar-driven form (replay and tests): the instant is the bar's end and the only quotes are the frame's own.</summary>
    public static ExecutionInput FromFrame(MarketStateFrame frame, MarketStateFrame? previous, FrameDisposition disposition) =>
        new(frame.Identity.BarEndAvailableAt, frame.Identity.TradeDate, frame.Identity.SessionId,
            frame.HeldQuotes.Count == 0 ? frame.Quotes : [.. frame.Quotes, .. frame.HeldQuotes], null, [], SafetyState.Healthy, frame, previous, disposition);
}
