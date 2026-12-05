using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.PaperEngineV2.Alerts;
using NiftySignal.PaperEngineV2.Core.Config;
using NiftySignal.PaperEngineV2.Core.Evaluation;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Core.Pipeline;
using NiftySignal.PaperEngineV2.Data;
using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.PaperEngineV2.Runtime;

namespace NiftySignal.ExecutionService;

/// <summary>
/// One cycle of the execution service: ownership, Observer health, new ticks, newly published bars (in order), then the timer step. An input that carries a bar, or that changes state, is committed with its
/// ledger events in one fenced transaction; if that fails the engine is discarded and rebuilt from the journal, so memory is never ahead of the database. Single-threaded: only the service loop calls it.
/// </summary>
public sealed class ExecutionCoordinator(
    ExecutionServiceOptions options, NpgsqlDataSource db, IExecutionFeed feed, IReadOnlyList<CompiledStrategy> strategies, ExecutionOptions execution, SessionLotSizes lots,
    ServiceAlerts alerts, TimeProvider clock, ILogger? log = null, IReadOnlyList<StrategyConfig>? disabled = null,
    Func<CancellationToken, Task>? beforeCommit = null) : IAsyncDisposable          // beforeCommit: failure injection for tests only
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static readonly TimeOnly ObserverRequiredFrom = new(9, 20), MarketTo = new(15, 30);
    const int BarBatch = 200;
    static readonly TimeSpan LagLogInterval = TimeSpan.FromMinutes(1);
    static readonly TimeSpan SlowCycle = TimeSpan.FromSeconds(2), SlowCycleLogInterval = TimeSpan.FromSeconds(10);

    readonly ExecutionStore _store = new(db);
    readonly Dictionary<string, QuoteSnapshot> _quotes = new(StringComparer.Ordinal);
    readonly Dictionary<(int Bar, string Token), ContractAverage> _averages = [];
    readonly Dictionary<string, DateTimeOffset> _exitSince = new(StringComparer.Ordinal);
    readonly Capture _capture = new();
    ExecutionOwnership? _ownership;
    long _epoch;
    PaperEngine? _engine;
    FrameConsumer? _consumer;
    V2SessionInfo? _session;
    long? _consumerSession;
    DateOnly _day;
    int _skippedThrough;
    int _failedBar, _failedAttempts;
    string? _frameProblem;
    bool _reconciled;
    string? _reconcileDetail;
    string? _earlierDayOutstanding;
    VixReading? _vix;
    DateTimeOffset? _marketDataAt;
    DateTimeOffset? _notLiveSince;
    // Observer progress: option and future ticks read here that its watermark has not passed (oldest first), where that reading began, and how long a completed bar has been waiting for evaluation.
    readonly PriorityQueue<DateTimeOffset, DateTimeOffset> _unprocessed = new();
    DateTimeOffset? _ticksReadFrom, _barsBehindSince, _lagLoggedAt, _slowCycleLoggedAt;
    bool _barsWereCurrent;
    DateTimeOffset _heartbeatAt, _marksAt;
    LiveMarkBoard? _board;
    long? _boardSession;
    LiveMarkPublisher? _marks;
    CommittedOpportunities? _opportunities;
    readonly DecisionLog _decisions = new(log, clock, strategies);
    readonly FailureEpisode _opportunityFailures = new(log, clock, "Opportunity log insert", "The ledger and the simulation are unaffected; the decision is in this log file.");
    int _unassembledBar, _unacceptedBar;
    DateTimeOffset? _progressThrough;
    DateTimeOffset _observerReadAt;                  // when the Observer state in use was read: the protective processing-lag limit is measured up to here
    int? _observerBar;
    // market-data integrity: one gate for every strategy, rebuilt from stored data after a start, a rebuild or a new session
    static readonly TimeOnly SessionOpen = new(9, 15);
    readonly FeedIntegrityGate _integrity = new(options, clock);
    long? _integritySession;
    static readonly TimeSpan HistoryMargin = TimeSpan.FromSeconds(60), HistoryRetry = TimeSpan.FromSeconds(5);
    DateTimeOffset? _historyFrom;                    // set until the stored history has been read once
    DateTimeOffset _historyRetryAt;                  // a failed history read is not repeated on every cycle
    string? _historyProblem, _integrityProblem;
    long _integrityThrough;                          // stored ticks read up to this id: a bar built from newer ticks waits
    readonly List<(long SessionId, int BarSeq, DateTimeOffset Start, DateTimeOffset End, string[] Tokens)> _journaled = [];    // bars replayed by the last rebuild
    bool _journalUnmarked;                           // the replayed journal holds a bar without an integrity mark
    (long SessionId, int BarSeq, DateTimeOffset End)? _lastBar;      // the newest bar the engine has evaluated
    (int Bar, string Cause)? _earlier;               // a bar before the next input found affected: carried until an input with it is applied
    string? _integrityText;

    public ExecutionSnapshot? Snapshot { get; private set; }

    public PaperEngine? Engine => _engine;

    public bool IsOwner => _ownership is not null;

    public long Epoch => _epoch;

    /// <summary>Runs one cycle. A failure leaves no partial state behind and is rethrown to the service loop, which alerts and runs the next cycle.</summary>
    public async Task RunCycleAsync(CancellationToken ct)
    {
        try
        {
            await CycleAsync(ct);
        }
        catch (OwnershipLostException)
        {
            await ReleaseAsync();
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _engine = null;                      // whatever was in memory may not be in the database
            throw;
        }
    }

    async Task CycleAsync(CancellationToken ct)
    {
        if (_ownership is not null && !await _ownership.IsHeldAsync(ct))
        {
            log?.LogWarning("Execution ownership (epoch {Epoch}) is no longer held: the engine is released and ownership is requested again.", _epoch);
            await ReleaseAsync();
        }

        if (_ownership is null && !await TakeOwnershipAsync(ct)) return;

        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime((now + Ist).DateTime);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var read = await feed.ReadSessionAsync(today, ct);
        _observerReadAt = clock.GetUtcNow();
        var sessionRead = System.Diagnostics.Stopwatch.GetTimestamp();
        long ticksRead = sessionRead, barsDone = sessionRead;
        if (_day != today) ResetDay(today);
        if (read.Session is not null) { _session = read.Session; lots.Set(read.Session); }
        if (_engine is null) await RebuildAsync(ct);
        if (_engine is null)
        {
            const string waiting = "execution state cannot be rebuilt yet (the Observer session is unreadable): entries and exits wait";
            alerts.Update(new Dictionary<string, string> { ["recovery"] = waiting });
            await WriteHeartbeatAsync(new ExecutionSnapshot(now, "Recovering", today, null, null, false, waiting, null, [], [], [waiting]), ct);
            return;
        }

        if (_session is { } known)
        {
            if (_boardSession != known.SessionId)
            {
                _board = new LiveMarkBoard(known.LotSizes.Keys); _boardSession = known.SessionId;
                ResetProgress();
            }

            // ticks come from the trading database: protective exits keep their quotes even while the Observer database is unreadable
            var readAt = clock.GetUtcNow();
            foreach (var t in await feed.ReadTicksAsync(known, readAt, ct)) Observe(t);
            await ReadIntegrityAsync(known, ct);          // after the ticks and before any bar: the verdict is never older than a bar it judges
            ticksRead = barsDone = System.Diagnostics.Stopwatch.GetTimestamp();
            _ticksReadFrom ??= readAt - options.StartupQuoteLookback;       // only once a first read has succeeded
        }

        if (read.Observer.ProcessedThroughUtc is { } through && through <= clock.GetUtcNow())
            while (_unprocessed.TryPeek(out var oldest, out _) && oldest <= through) _unprocessed.Dequeue();

        var observer = read.Observer;
        (_progressThrough, _observerBar) = (observer.ProcessedThroughUtc, observer.LastCompletedBarSeq);
        _notLiveSince = observer is { SessionExists: true, Status: AdaptiveRuntimeStatus.Live } ? null : _notLiveSince ?? clock.GetUtcNow();

        if (_session is { } session)
        {
            if (read.Session is not null) await ProcessBarsAsync(session, observer, ct);
            barsDone = System.Diagnostics.Stopwatch.GetTimestamp();
            var watched = _engine.WatchedTokens();
            var references = _engine.Statuses().Select(s => s.Pending?.ReferenceToken).OfType<string>().Distinct().ToList();
            // an AVG5 intent bound to an original trade (Item 2) chooses its contract among the whole basket at every evaluation, so every watched contract needs its average while one is pending
            if (strategies.Any(s => s.Config.Avg5Parent is not null) && _engine.Statuses().Any(s => s.Pending is not null)) references = references.Concat(watched).Distinct().ToList();
            var averages = read.Session is null ? [] : await AveragesAsync(session, references, _consumer?.Status.LastBarSeq ?? 0, ct);
            var at = clock.GetUtcNow();
            await ApplyAsync(new ExecutionInput(at, today, session.SessionId, QuotesOf(watched), _vix, averages, Safety(observer, at), Integrity: Mark(null)), ct);
            await PublishMarksAsync(at, ct);
        }

        var end = clock.GetUtcNow();
        var safety = Safety(observer, end);
        if (safety.EntryBlock is { } blocked && blocked.StartsWith(ProtectionPolicy.ProcessingPrefix, StringComparison.Ordinal) && (_lagLoggedAt is not { } logged || end - logged >= LagLogInterval))
        {
            _lagLoggedAt = end;
            // the age of the Observer state and the length of this cycle tell a late Observer from a slow cycle of this service
            log?.LogWarning("Paper entries are blocked: {Reason} (processed through {ProcessedThrough}, oldest waiting tick {Waiting}, last completed bar {Bar}; Observer state read {ReadAge:0} ms ago, cycle running {Cycle:0} ms). Exits continue.",
                blocked, observer.ProcessedThroughUtc, _unprocessed.TryPeek(out var first, out _) ? first : null, observer.LastCompletedBarSeq,
                (end - _observerReadAt).TotalMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        if (took >= SlowCycle && (_slowCycleLoggedAt is not { } slowAt || end - slowAt >= SlowCycleLogInterval))
        {
            _slowCycleLoggedAt = end;
            log?.LogWarning("Execution diagnostic: slow cycle: {Total:0} ms (Observer state {Session:0} ms, ticks {Ticks:0} ms, bars {Bars:0} ms, step and marks {Step:0} ms), session {SessionId}, processed through {ProcessedThrough}, last completed bar {Bar}.",
                took.TotalMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(started, sessionRead).TotalMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(sessionRead, ticksRead).TotalMilliseconds,
                System.Diagnostics.Stopwatch.GetElapsedTime(ticksRead, barsDone).TotalMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(barsDone).TotalMilliseconds,
                _session?.SessionId, observer.ProcessedThroughUtc, observer.LastCompletedBarSeq);
        }

        var conditions = Describe(observer, safety, end);
        LogProtectionEpisode(safety, end);
        alerts.Update(conditions);
        if (end - _heartbeatAt < options.HeartbeatInterval) return;
        var engine = _engine;
        await WriteHeartbeatAsync(new ExecutionSnapshot(end, !_reconciled ? "Unreconciled" : safety.Flatten is not null ? "Protecting" : safety.EntryBlock is not null ? "EntriesBlocked" : "Running", today,
            _session?.SessionId, _consumer?.Status.LastBarSeq, _reconciled, safety.EntryBlock, safety.Flatten, engine.Statuses(), engine.Runtimes.SelectMany(r => r.Positions()).ToList(), conditions.Values.ToArray()), ct);
    }

    /// <summary>
    /// What still keeps today's session from being complete for the automatic shutdown; empty only when entries are closed, nothing is open or pending and a fresh reconciliation of the stored ledger is clean.
    /// Read only: it neither steps the engine nor writes. Called by the service loop between cycles.
    /// </summary>
    public async Task<IReadOnlyList<string>> SessionCompletionBlockersAsync(CancellationToken ct)
    {
        if (_ownership is null) return ["this instance does not hold the paper ledger"];
        if (_engine is not { } engine) return ["the execution state is not rebuilt"];
        var ist = (clock.GetUtcNow() + Ist).DateTime;
        if (_day != DateOnly.FromDateTime(ist) || _session is null) return ["there is no Observer session for today"];
        var blockers = new List<string>();
        var time = TimeOnly.FromDateTime(ist);
        if (time < options.Times.EntryCutoff || time < options.Times.LiquidationDeadline) blockers.Add("the entry and liquidation window is not over");
        if (!_reconciled) blockers.Add($"the ledger is not reconciled ({_reconcileDetail})");
        foreach (var p in engine.Runtimes.SelectMany(r => r.Positions()).Where(p => p.State != PositionState.Closed))
            blockers.Add($"{p.StrategyId}: position {p.State}, {p.RemainingQuantity} {p.Token} not exited");
        foreach (var s in engine.Statuses().Where(s => s.Pending is not null))
            blockers.Add($"{s.StrategyId}: pending entry {(s.Pending!.OrderPlaced ? "order" : "intent")}");
        if (_earlierDayOutstanding is { } earlier) blockers.Add(earlier);
        if (blockers.Count > 0) return blockers;

        try
        {
            var from = new DateTimeOffset(_day.ToDateTime(TimeOnly.MinValue), Ist).ToUniversalTime();
            var report = await LedgerReconciler.ReconcileAsync(engine.Events, new PostgresEventStore(db), from, from.AddDays(1), ct);
            if (!report.Clean) blockers.Add($"the stored ledger differs from the engine (missing {report.MissingInStore}, extra {report.ExtraInStore}, different {report.Different})");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            blockers.Add($"the stored ledger cannot be verified ({ex.GetType().Name})");
        }

        return blockers;
    }

    async Task<bool> TakeOwnershipAsync(CancellationToken ct)
    {
        var verdict = await V2SchemaCheck.CheckAsync(db, ct);
        if (!verdict.Compatible || !await _store.IsInstalledAsync(ct))
        {
            var why = verdict.Compatible ? "the execution tables are missing" : string.Join("; ", verdict.Problems);
            alerts.Update(new Dictionary<string, string> { ["schema"] = $"the paper ledger schema is not ready ({why}; owner-run database script): NOTHING is executed" });
            return false;
        }

        _ownership = await ExecutionOwnership.TryAcquireAsync(db, ct, $"{Environment.MachineName}:{Environment.ProcessId}", clock.GetUtcNow());
        if (_ownership is null)
        {
            alerts.Update(new Dictionary<string, string> { ["writer"] = "another execution writer holds the ledger: this instance does nothing" });
            return false;
        }

        _engine = null;
        var previous = await _store.ReadStateAsync(ct);
        _epoch = _ownership.Epoch ?? throw new InvalidOperationException("the execution ownership carries no epoch");
        _earlierDayOutstanding = Outstanding(previous, DateOnly.FromDateTime((clock.GetUtcNow() + Ist).DateTime));
        var events = new PostgresEventStore(db, _ownership);
        foreach (var config in strategies.Select(s => s.Config).Concat(disabled ?? [])) await events.RecordConfigAsync(config, clock.GetUtcNow(), ct);
        log?.LogInformation("Execution ownership taken with epoch {Epoch}.", _epoch);
        return true;
    }

    static string? Outstanding(ExecutionStateView? previous, DateOnly today)
    {
        if (previous is null || ExecutionStore.ReadSnapshot(previous.SnapshotJson) is not { } s || s.TradeDate >= today) return null;
        var open = s.Positions.Where(p => p.State != PositionState.Closed).ToList();
        return open.Count == 0 ? null : $"{open.Count} position(s) from {s.TradeDate:yyyy-MM-dd} were never closed ({string.Join(", ", open.Select(p => $"{p.StrategyId} {p.Token} x{p.RemainingQuantity}"))}): no exit fill is recorded";
    }

    void ResetDay(DateOnly today)
    {
        _day = today; _engine = null; _session = null; _board = null; _boardSession = null; _vix = null; _marketDataAt = null; _notLiveSince = null;
        _quotes.Clear(); _averages.Clear(); _exitSince.Clear();
        _unassembledBar = _unacceptedBar = 0; _decisions.Reset();
        _integritySession = null; _integrityThrough = 0; _earlier = null; _lastBar = null; _integrityText = null; _integrityProblem = null; _journaled.Clear(); _journalUnmarked = false;
        ResetProgress();
    }

    void ResetProgress()
    {
        _unprocessed.Clear(); _ticksReadFrom = null; _barsBehindSince = null; _barsWereCurrent = false;
    }

    /// <summary>
    /// Feeds the gate with the raw receive times and the recorded disconnections. The first read after a start or a rebuild goes back far enough to judge every bar not yet judged: to the session open when the
    /// journal is empty or holds unmarked bars, otherwise to shortly before the start of the last journaled bar. Anything that cannot be read leaves integrity UNKNOWN (entries blocked, bars marked), never
    /// healthy; receive times already read still reach the gate, so a failing query is not mistaken for a silent feed.
    /// </summary>
    async Task ReadIntegrityAsync(V2SessionInfo session, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_integritySession != session.SessionId)
        {
            var open = new DateTimeOffset(session.TradeDate.ToDateTime(SessionOpen), Ist).ToUniversalTime();
            var last = _journaled.LastOrDefault(b => b.SessionId == session.SessionId);
            _historyFrom = !_journalUnmarked && last.BarSeq > 0 && last.Start - HistoryMargin > open ? last.Start - HistoryMargin : open;
            _integrity.Reset(_historyFrom.Value);
            _integritySession = session.SessionId; _integrityThrough = 0; _earlier = null; _historyRetryAt = default; _historyProblem = null;
        }

        try
        {
            var asked = _historyFrom is not null && now >= _historyRetryAt ? _historyFrom : null;
            var read = await feed.ReadIntegrityAsync(session, asked, ct);
            if (asked is { } requested)
            {
                if (read.HistoryRead) { _integrity.Reset(requested); _historyFrom = null; _historyProblem = null; }      // what was seen while waiting is part of the history: judge it afresh, in order
                else { _historyRetryAt = now + HistoryRetry; _historyProblem = read.Problem ?? "the stored tick history cannot be read"; }
            }

            _integrity.Observe(read.Receipts, read.Disconnects);
            _integrityThrough = read.ThroughTickId;
            SetIntegrityProblem(session, _historyFrom is not null ? _historyProblem ?? "the stored tick history has not been read" : read.Problem);
            if (asked is not { } from || !read.HistoryRead) return;
            // bars already evaluated before the restart, judged again from the stored data
            var opened = from == new DateTimeOffset(session.TradeDate.ToDateTime(SessionOpen), Ist).ToUniversalTime();
            var judged = opened ? from : from + HistoryMargin;           // the margin before the first judged bar only supplies the gap's beginning
            foreach (var b in _journaled.Where(b => b.SessionId == session.SessionId && b.End > judged))
                if (_integrity.ContaminationOf(b.Start, b.End, b.Tokens) is { } why) Earlier(b.BarSeq, why);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_integrityProblem is null) log?.LogError(ex, "Market-data integrity cannot be established for session {SessionId}.", session.SessionId);
            SetIntegrityProblem(session, "the stored feed data cannot be read");
        }
    }

    void SetIntegrityProblem(V2SessionInfo session, string? problem)
    {
        if (problem is null) _integrity.Known();
        else
        {
            _integrity.Unknown(problem);
            if (_integrityProblem != problem) log?.LogError("Market-data integrity is unknown for session {SessionId}: {Problem}. Entries stay blocked; exits continue.", session.SessionId, problem);
        }

        _integrityProblem = problem;
    }

    void Earlier(int bar, string cause)
    {
        if (_earlier is not { } e || bar > e.Bar) _earlier = (bar, cause);
    }

    /// <summary>The integrity mark of the next input: the verdict on its bar, and any earlier bar still to be announced (including bars between this one and the last evaluated one that were never evaluated).</summary>
    IntegrityState Mark(MarketStateFrame? frame)
    {
        string? contamination = null;
        if (frame is { Identity: var id })
        {
            contamination = _integrity.ContaminationOf(id.BarStartAvailableAt, id.BarEndAvailableAt, TokensOf(frame));
            if (_lastBar is { } p && p.SessionId == id.SessionId && id.BarSeq > p.BarSeq + 1 && _integrity.ContaminationOf(p.End, id.BarStartAvailableAt, []) is { } hole)
                Earlier(id.BarSeq - 1, hole);
        }

        return _earlier is { } e ? new IntegrityState(contamination, e.Bar, e.Cause) : contamination is null ? IntegrityState.Clean : new IntegrityState(contamination);
    }

    static string[] TokensOf(MarketStateFrame frame) => frame.Basket.Slots.Select(s => s.Token).OfType<string>().ToArray();

    SafetyState Safety(ObserverState observer, DateTimeOffset now)
    {
        // A bar the Observer completed a moment ago is normally still being published: it gets the processing-lag allowance. After a start or a rebuild there is none until execution has caught up once.
        var behind = observer.LastCompletedBarSeq > Math.Max(_consumer?.Status.LastBarSeq ?? 0, _skippedThrough);
        if (!behind) { _barsWereCurrent = true; _barsBehindSince = null; }
        else _barsBehindSince ??= now;
        var overdue = behind && (!_barsWereCurrent || now - _barsBehindSince > options.MaxProcessingLag);

        var health = _integrity.Health();
        return ProtectionPolicy.Evaluate(new ProtectionContext(
            now, TimeOnly.FromDateTime((now + Ist).DateTime), observer, _engine?.HeldTokens.Count > 0, _notLiveSince is { } since ? now - since : TimeSpan.Zero, _marketDataAt, _reconciled, _frameProblem,
            _unprocessed.TryPeek(out var oldest, out _) ? oldest : null, _ticksReadFrom, overdue, _observerReadAt, _barsBehindSince, health.Interruption, health.ProtectiveInterruption), options);
    }

    void Observe(FeedTick t)
    {
        var tick = t.Tick;
        if (!t.IsVix) _unprocessed.Enqueue(tick.AvailableAt, tick.AvailableAt);
        if (t.ProgressOnly) return;
        if (_marketDataAt is not { } latest || tick.AvailableAt > latest) _marketDataAt = tick.AvailableAt;
        if (t.IsVix)
        {
            if (tick.Last > 0d && (_vix is null || tick.AvailableAt >= _vix.ObservedAt)) _vix = new VixReading(tick.Last, tick.AvailableAt);
            return;
        }

        _board?.Observe(t.Token, in tick);
        if (_quotes.TryGetValue(t.Token, out var q) && (tick.AvailableAt < q.AvailableAt || (tick.AvailableAt == q.AvailableAt && tick.Id <= q.SourceTickId))) return;
        _quotes[t.Token] = new QuoteSnapshot(t.Token, tick.Bid, tick.Ask, tick.BidQty, tick.AskQty, tick.AvailableAt, tick.Id,
            tick.Last > 0d && double.IsFinite(tick.Last) ? tick.Last : null);
    }

    IReadOnlyList<QuoteSnapshot> QuotesOf(IEnumerable<string> tokens) =>
        tokens.Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).Select(t => _quotes.GetValueOrDefault(t)).OfType<QuoteSnapshot>().ToList();

    async Task<IReadOnlyList<ContractAverage>> AveragesAsync(V2SessionInfo session, IReadOnlyCollection<string> tokens, int bar, CancellationToken ct)
    {
        if (bar < 1 || tokens.Count == 0) return [];
        var missing = tokens.Where(t => !_averages.ContainsKey((bar, t))).ToList();
        if (missing.Count > 0)
        {
            foreach (var key in _averages.Keys.Where(k => k.Bar != bar).ToArray()) _averages.Remove(key);
            foreach (var a in await feed.ReadAveragesAsync(session, missing, bar, ct)) _averages[(bar, a.Token)] = a;
        }

        return tokens.Select(t => _averages.GetValueOrDefault((bar, t))).OfType<ContractAverage>().ToList();
    }

    async Task ProcessBarsAsync(V2SessionInfo session, ObserverState observer, CancellationToken ct)
    {
        if (_consumerSession != session.SessionId) { _consumer = null; _consumerSession = session.SessionId; _skippedThrough = 0; _frameProblem = null; }
        var after = Math.Max(_consumer?.Status.LastBarSeq ?? 0, _skippedThrough);
        foreach (var bar in await feed.ReadPublishedAsync(session.SessionId, after, BarBatch, ct))
        {
            var (frame, problem) = await feed.BuildFrameAsync(session, bar, ct);
            if (frame is null)
            {
                if (_failedBar != bar.BarSeq) { _failedBar = bar.BarSeq; _failedAttempts = 0; }
                _frameProblem = $"bar {bar.BarSeq} cannot be assembled: {problem}";
                if (_unassembledBar != bar.BarSeq)
                {
                    _unassembledBar = bar.BarSeq;
                    log?.LogWarning("Bar {Bar} of session {SessionId} cannot be assembled yet (attempt {Attempt} of {Attempts}): {Problem}", bar.BarSeq, session.SessionId, _failedAttempts + 1, options.FrameBuildAttempts, problem);
                }

                if (++_failedAttempts < options.FrameBuildAttempts) return;
                log?.LogError("Skipping bar {Bar} after {Attempts} attempts: {Problem}. It is a gap; entries stay blocked until clean bars resume.", bar.BarSeq, _failedAttempts, problem);
                _skippedThrough = bar.BarSeq;
                _decisions.NotEvaluated(session.SessionId, bar.BarSeq, $"evaluation skipped: the frame could not be assembled: {problem}");
                continue;
            }

            _frameProblem = null;
            // the bar must not outrun the ticks the gate has seen: it is evaluated next cycle, with the newer ticks read. With integrity unknown it is evaluated, marked
            if (_integrity.IsKnown && frame.Identity.LastSourceTickId > _integrityThrough) return;
            _consumer ??= NewConsumer();
            _capture.Next = null;
            await _consumer.HandleAsync(frame, ct);
            if (_consumer.Status.Faulted) throw new InvalidOperationException($"frame consumer faulted at bar {bar.BarSeq} of session {session.SessionId}: {_consumer.Status.FaultMessage}", _consumer.Fault);
            if (_capture.Next is not { } accepted)
            {
                if (_unacceptedBar != bar.BarSeq) { _unacceptedBar = bar.BarSeq; _decisions.NotEvaluated(session.SessionId, bar.BarSeq, "evaluation skipped: the frame consumer did not accept the bar (repeat or out of sequence)"); }
                continue;
            }

            // the references include the basket centre so that an intent created by this very bar has its contract average; a captured-average strategy may select any basket contract
            var wholeBasket = strategies.Any(s => s.Config.Avg5Rule == Avg5Rule.LtpBelowCapturedAverage || s.Config.Avg5Parent is not null);
            var centre = accepted.Frame.Basket.Slots.Where(s => (wholeBasket || s.Offset == 0) && s.Token is not null).Select(s => s.Token!);
            var references = _engine!.Statuses().Select(s => s.Pending?.ReferenceToken).OfType<string>().Concat(centre).Distinct().ToList();
            var tokens = _engine.WatchedTokens().Concat(accepted.Frame.Basket.Slots.Select(s => s.Token).OfType<string>());
            var averages = await AveragesAsync(session, references, accepted.Frame.Identity.BarSeq, ct);
            var now = clock.GetUtcNow();
            await ApplyAsync(new ExecutionInput(now, accepted.Frame.Identity.TradeDate, session.SessionId, QuotesOf(tokens), _vix, averages, Safety(observer, now), accepted.Frame, accepted.Previous, accepted.Disposition, Mark(accepted.Frame)), ct);
        }
    }

    async Task ApplyAsync(ExecutionInput input, CancellationToken ct)
    {
        _opportunities?.Discard();
        var (changed, events) = _engine!.Step(input);
        // every bar is journaled: the replayed previous-frame link and sequence must match the live ones
        if (!changed && input.Frame is null) { Acknowledge(input); Committed(input); return; }
        var queued = new List<(string, string, PaperEvent, string)>();
        foreach (var e in events)
            if (AlertFormatter.ClassOf(e) is { } c && options.Alerts.Enabled(c))
                queued.Add((AlertFormatter.AlertId(e, c), c.ToString(), e, AlertFormatter.Format(e, VersionOf(e.StrategyId), EntryContextLookup.Resolve(db, e))));
        if (beforeCommit is not null) await beforeCommit(ct);
        await _store.CommitAsync(Owner, input, events, queued, ct);
        Acknowledge(input);
        Committed(input);
        // the detailed trade commentary: one structured line per committed ledger event (the Dashboard shows positions and totals only)
        foreach (var e in events)
            log?.LogInformation("Paper ledger {Kind} {StrategyId} bar {BarSeq} at {At}: {EventJson}", e.Kind, e.StrategyId, e.BarSeq, e.At, EventSerializer.Serialize(e));
        // failures are also sent directly, whatever the outbox opt-ins are
        foreach (var e in events)
            if (e is LiquidationFailed or StrategyFaulted or PositionUnresolved) alerts.Raise(AlertFormatter.Format(e, VersionOf(e.StrategyId)));
    }

    /// <summary>The input's verdicts are applied (and durable where they changed anything).</summary>
    void Acknowledge(ExecutionInput input)
    {
        _integrity.Acknowledge();
        if (input.Integrity is { EarlierBar: > 0 }) _earlier = null;
        if (input.Frame is { Identity: var id }) _lastBar = (id.SessionId, id.BarSeq, id.BarEndAvailableAt);
    }

    /// <summary>After the input is durable (or needed no commit): the held opportunity rows go to their table and the decision lines to the log file.</summary>
    void Committed(ExecutionInput input)
    {
        var records = _opportunities?.Flush() ?? [];
        _decisions.Committed(_engine!, input, records, new DecisionLog.Progress(_progressThrough, _unprocessed.TryPeek(out var oldest, out _) ? oldest : null, _observerBar));
    }

    ExecutionOwnership Owner => _ownership ?? throw new OwnershipLostException("this instance does not hold the paper ledger");

    int? VersionOf(string strategyId) => strategies.FirstOrDefault(s => s.Config.Identity.StrategyId == strategyId)?.Config.Identity.Version;

    FrameConsumer NewConsumer() =>
        new(null, new HandoffOptions(1, options.MaxProcessingLag, options.FramesToClearGap), new UnkeptFrameJournal(), _capture, clock);

    static bool IsReplayFailure(Exception ex) => ex is ReplayIntegrityException or FrameValidationException or JsonException or InvalidOperationException;

    /// <summary>Replays today's journal into a fresh engine and compares the regenerated events with the stored ledger. A difference leaves the state unreconciled: entries blocked, exits and protection continue.</summary>
    async Task RebuildAsync(CancellationToken ct)
    {
        _consumer = null; _consumerSession = null; _skippedThrough = 0; _frameProblem = null; _reconciled = false; _reconcileDetail = null;
        _barsBehindSince = null; _barsWereCurrent = false;
        _integritySession = null; _lastBar = null; _journaled.Clear(); _journalUnmarked = false;
        var page = await _store.ReadJournalPageAsync(_day, 0, options.JournalReplayBatchSize, ct);
        // the lot sizes of the frozen session are needed to reproduce the day's orders
        if (page.Count > 0 && _session is null) return;

        var installed = await ObservabilitySchema.HasAsync(db, "pev2_opportunities", ct);
        if (!installed) log?.LogWarning("The opportunity table pev2.pev2_opportunities is not available: opportunity rows are NOT stored in the database; trade decisions are still written to this log file.");
        var opportunities = new CommittedOpportunities(installed ? new PostgresOpportunityStore(db, clock, Owner) : null, _opportunityFailures);
        var engine = new PaperEngine(strategies, execution, null, opportunities);
        // Of the replayed frames only the sequence guard's memory (bar number and hash) and the newest frame are kept: the day is never held in memory as a whole.
        var hashes = new Dictionary<long, Dictionary<int, string>>();
        MarketStateFrame? previous = null;
        long inputs = 0;
        var replayed = true;
        while (page.Count > 0 && replayed)
        {
            try
            {
                foreach (var (_, row) in page)
                {
                    var input = row.ToInput(previous);
                    engine.Step(input);
                    inputs++;
                    if (input.Frame is not { } frame) continue;
                    previous = frame;
                    _journaled.Add((frame.Identity.SessionId, frame.Identity.BarSeq, frame.Identity.BarStartAvailableAt, frame.Identity.BarEndAvailableAt, TokensOf(frame)));
                    _journalUnmarked |= input.Integrity is null;
                    _lastBar = (frame.Identity.SessionId, frame.Identity.BarSeq, frame.Identity.BarEndAvailableAt);
                    if (!hashes.TryGetValue(frame.Identity.SessionId, out var bars)) bars = hashes[frame.Identity.SessionId] = [];
                    bars.TryAdd(frame.Identity.BarSeq, frame.Hash);
                }
            }
            catch (Exception ex) when (IsReplayFailure(ex))
            {
                replayed = false;
                _reconcileDetail = $"the execution journal cannot be replayed: {ex.GetType().Name}: {ex.Message}";
                log?.LogError(ex, "Journal replay failed for {Day} after {Inputs} inputs (session {SessionId}): entries stay blocked, exits continue.", _day, inputs, _session?.SessionId);
                continue;
            }

            page = await _store.ReadJournalPageAsync(_day, page[^1].Id, options.JournalReplayBatchSize, ct);
        }

        if (replayed)
        {
            try
            {
                var from = new DateTimeOffset(_day.ToDateTime(TimeOnly.MinValue), Ist).ToUniversalTime();
                var report = await LedgerReconciler.ReconcileAsync(engine.Events, new PostgresEventStore(db), from, from.AddDays(1), ct);
                _reconciled = report.Clean;
                if (!report.Clean) _reconcileDetail = $"replay differs from the ledger (missing {report.MissingInStore}, extra {report.ExtraInStore}, different {report.Different})";
            }
            catch (Exception ex) when (IsReplayFailure(ex))
            {
                _reconcileDetail = $"the execution journal cannot be replayed: {ex.GetType().Name}: {ex.Message}";
                log?.LogError(ex, "Ledger reconciliation failed for {Day} (session {SessionId}): entries stay blocked, exits continue.", _day, _session?.SessionId);
            }
        }

        if (previous is not null && _session is { } s && previous.Identity.SessionId == s.SessionId)
        {
            _consumer = NewConsumer();
            _consumerSession = s.SessionId;
            _consumer.Resume(previous, hashes[s.SessionId]);
        }

        opportunities.HoldUntilCommit = true;      // replayed inputs were already committed; from here a row follows its input
        _decisions.Reset();
        _opportunities = opportunities;
        _engine = engine;
        _marks = options.LiveMarksEnabled && await ObservabilitySchema.HasAsync(db, "pev2_live_marks", ct)
            ? new LiveMarkPublisher(() => _engine?.MarkPositions ?? [], () => _board, new PostgresLiveMarkStore(db, () => _ownership), clock, TimeSpan.FromSeconds(1), log) : null;
        log?.LogInformation("Execution state for {Day} rebuilt from {Inputs} journaled inputs; reconciled: {Reconciled} {Detail}", _day, inputs, _reconciled, _reconcileDetail);
    }

    async Task PublishMarksAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (_marks is null || now - _marksAt < TimeSpan.FromSeconds(1)) return;
        _marksAt = now;
        await _marks.TickAsync(ct);                 // contains its own failures
    }

    string? _episodeReason;
    DateTimeOffset _episodeStart;
    HashSet<string> _episodeOpen = new(StringComparer.Ordinal);

    /// <summary>
    /// Item 7.1 diagnostics. A protective flatten episode (the engine is asked to exit every open position) is logged when it starts, when each position it covers leaves the open set (with the time since the request)
    /// and when it ends, so an operator can prove from the log that a dashboard "ProtectionOutstanding" interval was a transient episode that resolved (every covered position closed) and not a stuck exit.
    /// One line per transition, never per cycle. Read only.
    /// </summary>
    void LogProtectionEpisode(SafetyState safety, DateTimeOffset now)
    {
        var engine = _engine;
        if (engine is null) return;
        var open = engine.Runtimes.SelectMany(r => r.Positions()).Where(p => p.State is PositionState.Open or PositionState.ExitPending or PositionState.Unresolved).ToList();
        if (safety.Flatten is { } reason)
        {
            if (_episodeReason is null)
            {
                _episodeReason = reason; _episodeStart = now; _episodeOpen = open.Select(p => p.PositionId).ToHashSet(StringComparer.Ordinal);
                log?.LogWarning("ProtectionEpisode started reason={Reason} positions={Count} [{Positions}]", reason, open.Count,
                    string.Join("; ", open.Select(p => $"{p.StrategyId} {p.PositionId} {p.Token} x{p.RemainingQuantity} {p.State} exit={p.ExitReason}")));
            }
            else
            {
                if (_episodeReason != reason) { log?.LogWarning("ProtectionEpisode reason changed from {Old} to {New} after {Seconds:0.0}s", _episodeReason, reason, (now - _episodeStart).TotalSeconds); _episodeReason = reason; }
                var now_open = open.Select(p => p.PositionId).ToHashSet(StringComparer.Ordinal);
                foreach (var gone in _episodeOpen.Where(id => !now_open.Contains(id)).ToList())
                {
                    log?.LogInformation("ProtectionEpisode position {PositionId} closed {Seconds:0.0}s after the flatten request (reason {Reason})", gone, (now - _episodeStart).TotalSeconds, reason);
                    _episodeOpen.Remove(gone);
                }
            }
        }
        else if (_episodeReason is { } ended)
        {
            log?.LogInformation("ProtectionEpisode ended after {Seconds:0.0}s (reason was {Reason}); positions still open: {Remaining} [{Positions}]", (now - _episodeStart).TotalSeconds, ended, open.Count,
                string.Join("; ", open.Select(p => $"{p.StrategyId} {p.PositionId} {p.State}")));
            _episodeReason = null; _episodeOpen.Clear();
        }
    }

    Dictionary<string, string> Describe(ObserverState observer, SafetyState safety, DateTimeOffset now)
    {
        var conditions = new Dictionary<string, string>(StringComparer.Ordinal);
        var engine = _engine!;
        var all = engine.Runtimes.SelectMany(r => r.Positions()).ToList();
        var positions = all.Where(p => p.State is PositionState.Open or PositionState.ExitPending).ToList();
        var ist = (now + Ist).DateTime;
        var time = TimeOnly.FromDateTime(ist);
        var marketDay = ist.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        var marketHours = marketDay && time >= ObserverRequiredFrom && time < MarketTo;

        if (!_reconciled) conditions["reconciliation"] = $"reconciliation failed: {_reconcileDetail}. Entries are blocked; exits continue";
        if (safety.Flatten is { } why && positions.Count > 0) conditions["protection"] = $"protective flatten ({why}): {positions.Count} position(s) outstanding";
        if (marketHours && (observer.ReadFailed || !observer.SessionExists || observer.Status != AdaptiveRuntimeStatus.Live || observer.HeartbeatUtc is not { } beat || now - beat > options.ObserverHeartbeatStale))
            conditions["observer"] = $"Observer unavailable, entries blocked: {safety.EntryBlock}";
        if (marketDay && safety.Flatten is { } lag && lag.StartsWith(SafetyState.ProcessingLagPrefix, StringComparison.Ordinal))
            conditions["processing-lag"] = $"{lag}: entries are blocked and the exit of every open position is requested";
        if (_frameProblem is { } frame) conditions["frames"] = frame;
        DescribeIntegrity(conditions, positions, marketDay && time < MarketTo, now);
        foreach (var key in _exitSince.Keys.Where(k => positions.All(p => p.PositionId != k)).ToArray()) _exitSince.Remove(key);
        foreach (var p in positions.Where(p => p.State == PositionState.ExitPending && p.ExitReason is ExitReason.Protective or ExitReason.Terminal or ExitReason.RiskLiquidation))
        {
            if (!_exitSince.TryGetValue(p.PositionId, out var since)) since = _exitSince[p.PositionId] = now;
            if (now - since >= options.ExitStuckAfter) conditions["exit:" + p.PositionId] = $"{p.StrategyId}: {p.ExitReason} exit of {p.RemainingQuantity} {p.Token} is NOT filled";
        }

        if (time >= options.Times.LiquidationDeadline && positions.Count > 0) conditions["liquidation"] = $"session liquidation incomplete: {positions.Count} position(s) still open";
        var unresolved = all.Count(p => p.State == PositionState.Unresolved);
        if (unresolved > 0) conditions["unresolved"] = $"{unresolved} position(s) UNRESOLVED: no exit fill was recorded";
        if (_earlierDayOutstanding is { } earlier) conditions["earlier-day"] = earlier;
        if (engine.ActivationFailures.Count > 0) conditions["activation"] = "strategies not activated: " + string.Join("; ", engine.ActivationFailures.Select(a => $"{a.StrategyId} {a.Detail}"));
        return conditions;
    }

    /// <summary>
    /// The integrity diagnostics, in the existing condition channel (heartbeat, Dashboard, one alert per episode and one when it clears): interrupted, or recovering with the affected bar and the clean bars each
    /// strategy still needs; and a held contract that is not being heard.
    /// </summary>
    void DescribeIntegrity(Dictionary<string, string> conditions, IReadOnlyList<PositionView> positions, bool sessionOpen, DateTimeOffset now)
    {
        var interruption = sessionOpen && _integrity.Started ? _integrity.Health().Interruption : null;
        var recovering = _engine!.Runtimes.Select(r => (r.StrategyId, r.Recovery.Bar, r.Recovery.CleanBarsRequired)).Where(r => r.CleanBarsRequired > 0).ToList();
        var text = interruption is not null ? $"market data integrity: {interruption}. Entries are blocked for every strategy"
            : recovering.Count > 0
                ? $"market data integrity recovery in progress: bar {recovering.Max(r => r.Bar)} is contaminated; entries blocked until clean bars complete ({string.Join(", ", recovering.Select(r => $"{r.StrategyId} {r.CleanBarsRequired}"))})"
                : null;
        if (text is not null) conditions["integrity"] = text;
        // logged when the state changes, not on every cycle
        var state = text is null ? null : interruption ?? $"recovering from bar {recovering.Max(r => r.Bar)}";
        if (state != _integrityText)
        {
            if (state is null) log?.LogInformation("Market data integrity restored.");
            else log?.LogWarning("{Integrity}", text);
            _integrityText = state;
        }

        if (!sessionOpen) return;
        foreach (var token in _integrity.Unheard(positions.Select(p => p.Token)))
            conditions["held:" + token] = $"held contract {token} is not being received: its exit cannot fill until a fresh quote arrives";
    }

    async Task WriteHeartbeatAsync(ExecutionSnapshot snapshot, CancellationToken ct)
    {
        Snapshot = snapshot;
        if (snapshot.At - _heartbeatAt < options.HeartbeatInterval) return;
        await _store.HeartbeatAsync(Owner, snapshot, ct);
        _heartbeatAt = snapshot.At;
    }

    async Task ReleaseAsync()
    {
        _engine = null;
        if (_ownership is { } o) { _ownership = null; await o.DisposeAsync(); }
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync();

    /// <summary>
    /// The opportunity log is written by the engine while it evaluates, before the input is committed. Held back until the commit, so no row describes a decision that was never stored; a stop between the
    /// two loses nothing, because the replay of the committed input writes the same row (idempotent).
    /// </summary>
    internal sealed class CommittedOpportunities(IOpportunitySink? store, FailureEpisode failures) : IOpportunitySink
    {
        readonly List<OpportunityRecord> _held = [];

        public bool HoldUntilCommit { get; set; }

        public void Append(OpportunityRecord record)
        {
            if (HoldUntilCommit) _held.Add(record); else Write(record);
        }

        public void Discard() => _held.Clear();

        /// <summary>Writes the held rows and returns them. A failed insert never fails the cycle: the input is already committed.</summary>
        public IReadOnlyList<OpportunityRecord> Flush()
        {
            if (_held.Count == 0) return [];
            var rows = _held.ToArray();
            _held.Clear();
            foreach (var record in rows) Write(record);
            return rows;
        }

        void Write(OpportunityRecord record)
        {
            if (store is null) return;
            try
            {
                var disabled = (store as PostgresOpportunityStore)?.DisabledReason;
                store.Append(record);
                if (disabled is null) failures.Succeeded();
            }
            catch (Exception ex)
            {
                failures.Failed(ex, $"row {record.OpportunityId}{((store as PostgresOpportunityStore)?.DisabledReason is { } reason ? $"; the store is now disabled: {reason}" : "")}");
            }
        }
    }

    /// <summary>
    /// The consumer's journal port in this service keeps nothing: the durable record of every frame and disposition is the execution journal (committed with the ledger), and a repeated bar is recognised by
    /// the consumer's sequence guard before the journal is asked.
    /// </summary>
    sealed class UnkeptFrameJournal : IFrameJournal
    {
        public bool IsDurable => false;
        public ValueTask<AppendOutcome> AppendFrameAsync(FrameRecord record, CancellationToken ct) => ValueTask.FromResult(AppendOutcome.Appended);
        public ValueTask<AppendOutcome> AppendDispositionAsync(DispositionRecord record, CancellationToken ct) => ValueTask.FromResult(AppendOutcome.Appended);
        public ValueTask AppendGapAsync(GapRecord record, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask<JournalSession> ReadSessionAsync(long sessionId, CancellationToken ct) => ValueTask.FromResult(new JournalSession([], [], []));
    }

    /// <summary>Receives what the frame consumer accepted, so the coordinator can add the quotes and the safety verdict before the engine sees it.</summary>
    sealed class Capture : IFrameProcessor
    {
        public (MarketStateFrame Frame, MarketStateFrame? Previous, FrameDisposition Disposition)? Next;

        public ValueTask ProcessAsync(MarketStateFrame frame, MarketStateFrame? previous, FrameDisposition disposition, CancellationToken ct)
        {
            if (!disposition.IsReplay) Next = (frame, previous, disposition);
            return ValueTask.CompletedTask;
        }
    }
}
