using NiftySignal.AdaptiveObserver;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.PaperEngineV2.Runtime;

namespace NiftySignal.ExecutionService;

public sealed record SessionRead(V2SessionInfo? Session, ObserverState Observer);

/// <summary><see cref="ProgressOnly"/> marks a tick (the session future) that only measures how far the Observer has processed: never a quote, never evidence of fresh option data.</summary>
public sealed record FeedTick(string Token, CleanObserverTick Tick, bool IsVix, bool ProgressOnly = false);

public sealed record PublishedBar(int BarSeq, bool Verified, string? UnverifiedReason);

/// <summary>
/// The raw material of the integrity gate. <see cref="ThroughTickId"/>: every stored tick up to this id has been read, so a bar built from newer ticks must wait for the next cycle.
/// <see cref="Problem"/>: a stored read failed, so integrity is unknown; the receipts already read are still delivered, so a failed query is never mistaken for a silent feed.
/// <see cref="HistoryRead"/> is false when the history asked for was not read (its query failed, or the disconnections could not be read).
/// </summary>
public sealed record IntegrityRead(IReadOnlyList<TickReceipt> Receipts, IReadOnlyList<FeedDisconnect> Disconnects, long ThroughTickId, bool HistoryRead = true, string? Problem = null);

/// <summary>Everything the execution service reads from other processes' data. Read-only; nothing here is written by the service.</summary>
public interface IExecutionFeed
{
    /// <summary>Today's fixed-clock Observer session (frozen option universe) and the Observer's runtime state.</summary>
    Task<SessionRead> ReadSessionAsync(DateOnly tradeDate, CancellationToken ct);

    /// <summary>Clean ticks of the session's options, future and India VIX stored since the previous call (the first call reads only a short look-back window).</summary>
    Task<IReadOnlyList<FeedTick>> ReadTicksAsync(V2SessionInfo session, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Called after <see cref="ReadTicksAsync"/>: the receive times of every raw future and option tick read since the previous call (with <paramref name="historyFrom"/>, also all stored since that instant) and
    /// the day's recorded disconnections.
    /// </summary>
    Task<IntegrityRead> ReadIntegrityAsync(V2SessionInfo session, DateTimeOffset? historyFrom, CancellationToken ct);

    Task<IReadOnlyList<PublishedBar>> ReadPublishedAsync(long sessionId, int afterBarSeq, int limit, CancellationToken ct);

    /// <summary>The frame of a published bar (without quotes), or the reason it cannot be assembled.</summary>
    Task<(MarketStateFrame? Frame, string? Problem)> BuildFrameAsync(V2SessionInfo session, PublishedBar bar, CancellationToken ct);

    Task<IReadOnlyList<ContractAverage>> ReadAveragesAsync(V2SessionInfo session, IReadOnlyCollection<string> tokens, int barSeq, CancellationToken ct);
}
