using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.MarketState;
using NiftySignal.Persistence;

namespace NiftySignal.Dashboard.Services.MarketState;

/// <summary>
/// Composite Market State, shadow only. A Dashboard-hosted background service: it runs whether or not any browser tab is open, reads the Observer's persisted completed-bar publications and the existing
/// Market Summary inputs (read-only, bounded), scores each completed bar with <see cref="MarketStateEngine"/> and appends the result to the daily journal. It never writes to a database, never talks to the Host,
/// the Observer or Execution, and no trading rule reads it.
/// <list type="bullet">
/// <item>Wake-ups (<see cref="AdaptiveObserverDataService.Updated"/>) only shorten the poll; every cycle reconciles against the persisted publications, so a missed, duplicated or reordered notification changes nothing.</item>
/// <item>A bar is scored only once its source event is PROVEN closed: a bar of a strictly later source event has been published (publication is in bar order). A delay proves nothing, so there is no settle timer. At the session close a still-unproven bar is scored unavailable (event_group_unproven). A later change to a bar is a correction (new revision).</item>
/// <item>Persistence is acknowledged: a record is shown and the checkpoint advances only after the journal acknowledged it durable. If the journal fails or is full, no new live score is computed or published (persistence failure is shown); bars missed that way are later reconstructed and labelled recovered.</item>
/// <item>Every <see cref="MarketStateOptions.RecheckSeconds"/> the last <see cref="MarketStateOptions.RecheckBars"/> bars are re-read to catch late sidecars and attestations.</item>
/// <item>Any failure is contained: it is shown on the page and logged, and the next cycle retries.</item>
/// </list>
/// </summary>
public sealed class MarketStateService(
    AdaptiveObserverDataService data,
    IDbContextFactory<NiftySignalDbContext> tickDb,
    IOptions<MarketStateOptions> options,
    MarketStateStore store,
    ILogger<MarketStateService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private MarketStateOptions O => options.Value;

    private CalibrationArtifact? _artifact;
    private string? _artifactError;
    private long _sessionId;
    private DateOnly _day;
    private ShadowJournal? _journal;
    private ShadowWriter? _writer;
    private MarketStateEngine? _engine;
    private FixedStrikeCatalog? _catalog;
    private string? _futureToken;
    private long _lastTickId;
    private int _processedThrough;
    private int _seenPubThrough;                 // highest publication already looked at (an unclosed newest bar is seen once, not re-read every poll)
    private bool _retry;                         // a batch was blocked or not yet durable: the next cycle must try again even without a new publication
    private DateTimeOffset _lastRecheck;
    private string? _sessionNote;
    private readonly Dictionary<int, DateTimeOffset> _firstSeen = [];
    private ObservationContinuity _chain = new();
    private readonly HashSet<string> _published = new(StringComparer.Ordinal);
    public const int CloseGraceSeconds = 120;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!O.Enabled) { store.Publish(MarketStateView.Disabled); logger.LogInformation("Market State shadow service is disabled (MarketState:Enabled=false)."); return; }
        LoadArtifact();
        if (O.Fixture) { await RunFixtureAsync(ct); return; }
        data.Updated += Wake;
        logger.LogInformation("Market State shadow service started: journal {Root}, artifact {Artifact}", O.JournalRoot, _artifact?.Identity.ArtifactId ?? "(failed)");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await CycleAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Market State cycle failed; retrying. The Observer, Host and Execution are unaffected.");
                    PublishView(MarketStateMode.Running, $"cycle failed: {ex.GetType().Name}: {ex.Message}");
                }
                try { await _wake.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, O.PollSeconds)), ct); } catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            data.Updated -= Wake;
            if (_writer is not null) await _writer.DisposeAsync();
        }
    }

    private void Wake() { if (_wake.CurrentCount == 0) try { _wake.Release(); } catch (SemaphoreFullException) { } }

    private void LoadArtifact()
    {
        try
        {
            var path = Path.IsPathRooted(O.ArtifactPath) ? O.ArtifactPath : Path.Combine(AppContext.BaseDirectory, O.ArtifactPath);
            _artifact = CalibrationArtifact.LoadFile(path, O.AuthorizedCalibrationSessions);
            _artifactError = null;
        }
        catch (Exception ex) when (ex is ArtifactException or IOException or UnauthorizedAccessException)
        {
            _artifact = null; _artifactError = "calibration unavailable: " + ex.Message;
            logger.LogError("Market State calibration artifact refused: {Reason}", ex.Message);
        }
    }

    // ------------------------------------------------------------------ live cycle

    private async Task CycleAsync(CancellationToken ct)
    {
        if (_artifact is null) { PublishView(MarketStateMode.Running, _artifactError); return; }
        var cycleNow = _clock.GetUtcNow();
        _chain.BeginCycle(cycleNow);
        var header = await data.LoadHeaderAsync(ct);
        if (header is null) { PublishView(MarketStateMode.NoSession, "no Observer session for today"); return; }
        if (header.Session.Id != _sessionId || _engine is null) { if (!await InitSessionAsync(header, ct)) return; }
        var engine = _engine!;
        await ReadReceiptsAsync(engine, ct);

        var now = _clock.GetUtcNow();
        var newPubs = await data.LoadBarPublicationsAsync(_sessionId, _processedThrough, ct);
        foreach (var p in newPubs) _firstSeen.TryAdd(p.BarSeq, now);
        var recheck = now - _lastRecheck >= TimeSpan.FromSeconds(O.RecheckSeconds) && _processedThrough > 0;
        // Work only when something can have changed: a publication not seen before, the periodic recheck, a held/blocked batch, or the session having just closed with an unproven tail.
        // The newest bar waits for its successor (event-group proof); without this guard it would be re-read, with its 40-bar window, on every poll for the whole time it waits.
        var closedNow = now > new DateTimeOffset(_day.ToDateTime(new TimeOnly(15, 30)), TimeSpan.FromMinutes(330)).AddSeconds(CloseGraceSeconds);
        var freshPub = newPubs.Any(p => p.BarSeq > _seenPubThrough);
        if (freshPub || recheck || _retry || (closedNow && newPubs.Count > 0))
        {
            if (newPubs.Count > 0) _seenPubThrough = Math.Max(_seenPubThrough, newPubs[^1].BarSeq);
            // first pass after a start/restart: the whole session once (backfill, deduplicated by content hash); afterwards only the last RecheckBars bars plus the new ones
            var backfill = _processedThrough == 0;
            var from = backfill ? 1 : Math.Max(1, Math.Min(newPubs.Count > 0 ? newPubs[0].BarSeq : int.MaxValue, _processedThrough) - O.RecheckBars);
            var to = newPubs.Count > 0 ? newPubs[^1].BarSeq : _processedThrough;
            var all = (await data.LoadBarPublicationsAsync(_sessionId, from - 1, ct)).Where(p => p.BarSeq <= to).OrderBy(p => p.BarSeq).ToList();
            // the engine already knows the bars before `from`; their rows are re-read only because a window of up to 20 bars needs them as calculator input
            var window = await data.LoadMarketStateWindowAsync(_sessionId, _catalog!, backfill ? 1 : from - 20, to, ct);
            var rows = window.Bars.ToDictionary(b => b.BarSeq);
            var facts = new Dictionary<int, BarFacts>();
            foreach (var p in all) if (rows.TryGetValue(p.BarSeq, out var r)) facts[p.BarSeq] = new BarFacts(r.BarSeq, r.StartAvailableAtUtc, r.EndAvailableAtUtc, r.DurationSeconds, r.LastSourceTickId, p.Verified);
            var newest = all.Count > 0 && facts.TryGetValue(all[^1].BarSeq, out var nf) ? nf : null;
            // session over (close + grace): the event of the last bars can no longer grow; anything still unproven is scored unavailable (event_group_unproven), never as an ordinary bar
            var sessionClose = new DateTimeOffset(_day.ToDateTime(new TimeOnly(15, 30)), TimeSpan.FromMinutes(330));
            var closed = now > sessionClose.AddSeconds(CloseGraceSeconds);
            var closers = EventGroups.Closers(all.Where(p => facts.ContainsKey(p.BarSeq)).Select(p => facts[p.BarSeq]).ToList());
            var pubAt = all.ToDictionary(p => p.BarSeq, p => p.PublishedAtUtc);
            var blocked = false; var highestDone = _processedThrough;
            foreach (var p in all)
            {
                if (!rows.TryGetValue(p.BarSeq, out var row) || !facts.TryGetValue(p.BarSeq, out var f)) continue;
                // the first published bar of a strictly later source event proves this bar's event is complete
                var proven = closers.TryGetValue(p.BarSeq, out var closerSeq);
                if (!proven && !closed) break;                                              // later bars cannot be proven either: wait
                var scorable = proven ? pubAt[closerSeq] : now;
                var withFlag = proven ? f : f with { GroupProven = false };
                var centre = window.BandCentre.GetValueOrDefault(p.BarSeq);
                var src = new SourceRef($"{_sessionId}:{p.BarSeq}", row.Id, row.FirstSourceTickId, _firstSeen.GetValueOrDefault(p.BarSeq));
                var res = engine.TryIngest(new BarInput(withFlag, row.Close, centre, window.Fingerprints[p.BarSeq] + "|" + p.Verified, p.PublishedAtUtc, src), window.Source, _chain.ContextFor(p.PublishedAtUtc, scorable));
                if (!res.Complete) { blocked = true; break; }
                if (p.BarSeq > highestDone && p.BarSeq <= to) highestDone = p.BarSeq;
            }
            _retry = blocked;
            if (blocked) { _chain.Break(RecoveryReason.PersistenceOutage); _sessionNote = "persistence failure: no new live score is computed until the journal accepts records again"; }
            else
            {
                // durable acknowledgement before the checkpoint moves and before anything is shown
                var ok = await _writer!.WaitDurableAsync(engine.LastAcceptedSeq, TimeSpan.FromSeconds(Math.Max(1, O.DurableWaitSeconds)));
                _retry = !ok;
                if (!ok) { _chain.Break(RecoveryReason.PersistenceOutage); _sessionNote = "persistence failure: the journal has not acknowledged the latest records; the checkpoint is held"; }
                else { _sessionNote = null; _processedThrough = Math.Max(_processedThrough, highestDone); }
            }
            _lastRecheck = now;
        }
        PublishView(MarketStateMode.Running, _sessionNote);
    }

    private async Task<bool> InitSessionAsync(AdaptiveObserverHeaderSnapshot header, CancellationToken ct)
    {
        var s = header.Session;
        if (_writer is not null) { await _writer.DisposeAsync(); _writer = null; }
        _engine = null; _sessionId = s.Id; _day = s.TradeDate; _processedThrough = 0; _seenPubThrough = 0; _retry = false; _lastTickId = 0; _firstSeen.Clear(); _sessionNote = null; _published.Clear();
        _chain = new ObservationContinuity(RecoveryReason.StartupReconciliation); _chain.BeginCycle(_clock.GetUtcNow());
        _catalog = FixedStrikeCatalog.FromSession(s);
        _futureToken = s.FutureToken;
        if (_catalog is null) { PublishView(MarketStateMode.Running, "no frozen option universe for this session; nothing is scored"); _sessionId = 0; return false; }
        // DTE: calendar days to the ACTUAL weekly expiry the Observer froze for this session. A session that fell back to "earliest expiry" has no explicit weekly expiry: ambiguous, so fail closed.
        var dte = DteInfo.From(s.TradeDate, s.WeeklyOptionExpiry);
        _journal = new ShadowJournal(O.JournalRoot, _day);
        try
        {
            _journal.Pin(new SessionMeta(1, _day.ToString("yyyy-MM-dd"), _artifact!.Identity.ArtifactId, _artifact.Identity.BodySha256, _artifact.Identity.FileSha256, _artifact.Identity.MethodologyId, O.BuildId,
                dte.Days, dte.Bucket, dte.Expiry, _clock.GetUtcNow(), DataSources.ObserverDatabase));
        }
        catch (PinMismatchException ex)
        {
            logger.LogError("Market State session pin refused: {Reason}", ex.Message);
            PublishView(MarketStateMode.Running, "calibration failure: " + ex.Message);
            _sessionId = 0;
            return false;
        }
        _writer = new ShadowWriter(_journal, O.QueueCapacity);
        _engine = new MarketStateEngine(_artifact, _writer, _day, dte, O.BuildId, () => _clock.GetUtcNow()) { DataSource = DataSources.ObserverDatabase };
        _engine.Restore(_journal.ReadAll());
        foreach (var id in _journal.ReadPublications().Keys) _published.Add(id);
        // receipt state: rebuilt from today's persisted futures receipts (read-only, one column). If that cannot be done, earlier bars are unassessed, never assumed clean.
        try { await RebuildReceiptsAsync(_engine, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _engine.ReceiptCoverageFromUtc = _clock.GetUtcNow();
            _sessionNote = "receipt history could not be rebuilt after a restart; earlier bars are unassessed (" + ex.GetType().Name + ")";
            logger.LogWarning(ex, "Market State could not rebuild the futures receipt history.");
        }
        return true;
    }

    private async Task RebuildReceiptsAsync(MarketStateEngine engine, CancellationToken ct)
    {
        _lastTickId = 0;
        while (true) { var n = await ReadReceiptsAsync(engine, ct); if (n < 20000) break; }
    }

    /// <summary>Reads new futures receipts after the last seen tick id (one narrow indexed column pair) into the gap tracker.</summary>
    private async Task<int> ReadReceiptsAsync(MarketStateEngine engine, CancellationToken ct)
    {
        if (_futureToken is null) return 0;
        var dayStart = new DateTimeOffset(_day.ToDateTime(new TimeOnly(0, 0)), TimeSpan.FromMinutes(330)).ToUniversalTime();   // Npgsql accepts only UTC offsets as parameters
        await using var db = await tickDb.CreateDbContextAsync(ct);
        var token = _futureToken; var after = _lastTickId;
        var rows = await db.Ticks.AsNoTracking().Where(t => t.Token == token && t.Id > after && t.ReceivedAt >= dayStart).OrderBy(t => t.Id).Select(t => new { t.Id, t.ReceivedAt }).Take(20000).ToListAsync(ct);
        foreach (var r in rows) { engine.Tracker.Observe(r.ReceivedAt); _lastTickId = r.Id; }
        return rows.Count;
    }

    private void PublishView(MarketStateMode mode, string? message)
    {
        var now = _clock.GetUtcNow();
        if (_engine is null || _artifact is null)
        {
            var failed = _artifact is null && _artifactError is not null
                ? new EngineHealth(EngineState.CalibrationFailure, null, null, 0, _artifactError, "(none)", "(none)", "(none)", null) : null;
            store.Publish(new MarketStateView(mode, _day == default ? null : _day.ToString("yyyy-MM-dd"), failed, null, [], message ?? _artifactError, "database", now, 0, 0, 0));
            return;
        }
        var shown = ExposeDurable(_engine);
        var health = _engine.Health(now, TimeSpan.FromSeconds(O.StaleAfterSeconds));
        store.Publish(new MarketStateView(mode, _day.ToString("yyyy-MM-dd"), health, _writer?.Health, shown, message, "database", now, _engine.Evaluations, _engine.Revisions, _engine.DuplicatesIgnored)
        { Originals = _engine.Originals().Where(r => shown.Any(x => x.BarSeq == r.BarSeq && x.WindowBars == r.WindowBars)).ToList() });
    }

    /// <summary>
    /// The records that may be shown: durable AND with a publication marker. Order of events for one record: computed -> durable append acknowledged -> publication marker written -> shown. If the marker cannot be
    /// written the record is not shown and the journal is treated as failing (fail closed); it is retried next cycle, so the marker time is the real first exposure.
    /// </summary>
    private IReadOnlyList<ShadowRecord> ExposeDurable(MarketStateEngine engine)
    {
        var durable = engine.DurableSnapshot();
        var fresh = durable.Where(r => !_published.Contains(r.RecordId)).Select(r => r.RecordId).ToList();
        if (fresh.Count > 0 && _journal is not null)
        {
            if (_journal.MarkPublished(fresh, _clock.GetUtcNow())) foreach (var id in fresh) _published.Add(id);
            else { _sessionNote = "persistence failure: the publication marker could not be written; new records are withheld"; }
        }
        return durable.Where(r => _published.Contains(r.RecordId)).ToList();
    }

    // ------------------------------------------------------------------ fixture mode (synthetic, labelled)

    /// <summary>
    /// FIXTURE: replays a controlled synthetic session through the REAL engine, journal and view so the page can be exercised and photographed without a database or market data.
    /// Controlled events: a receipt pause (bars 28-29), an unverified bar (46), a missing options contract row (58) and a late contract row for bar 20 that revises the windows of bars 20-39.
    /// </summary>
    private async Task RunFixtureAsync(CancellationToken ct)
    {
        const string fixtureNote = "FIXTURE: synthetic data replayed through the real engine. Not market data.";
        if (_artifact is null)
        {
            store.Publish(new MarketStateView(MarketStateMode.Fixture, null, new EngineHealth(EngineState.CalibrationFailure, null, null, 0, _artifactError, "(none)", "(none)", "(none)", null), null, [], fixtureNote, "FIXTURE (synthetic)", _clock.GetUtcNow(), 0, 0, 0));
            return;
        }
        var failScenario = string.Equals(O.FixtureScenario, "persistence_failure", StringComparison.OrdinalIgnoreCase);
        var day = new DateOnly(2026, 12, 1);
        var ist = TimeSpan.FromMinutes(330);
        DateTimeOffset T(int bar, double sec = 0) => new DateTimeOffset(day.ToDateTime(new TimeOnly(10, 0)), ist).AddSeconds(bar * 45 + sec);
        _journal = new ShadowJournal(O.FixtureJournalRoot, day);                       // never under the production JournalRoot
        if (Directory.Exists(_journal.Directory)) try { Directory.Delete(_journal.Directory, true); } catch { /* best effort: a stale fixture journal is only a fixture */ }
        _journal.Pin(new SessionMeta(1, day.ToString("yyyy-MM-dd"), _artifact.Identity.ArtifactId, _artifact.Identity.BodySha256, _artifact.Identity.FileSha256, _artifact.Identity.MethodologyId, O.BuildId, 7, "DTE2+", "2026-12-08", _clock.GetUtcNow(), DataSources.Fixture));
        var failing = false;
        _writer = new ShadowWriter(_journal, O.QueueCapacity, TimeSpan.FromMilliseconds(500))
        {
            WriteOverride = (rec, j) => failing ? throw new IOException("FIXTURE: simulated disk failure (the journal volume is unavailable)") : Task.Run(() => j.Append(rec)),
        };
        _published.Clear();
        var clock = new FixtureClock(T(0));
        var engine = new MarketStateEngine(_artifact, _writer, day, DteInfo.From(day, new DateOnly(2026, 12, 8)), O.BuildId + "+fixture", () => clock.Now) { DataSource = DataSources.Fixture };
        _engine = engine; _day = day;
        var n = O.FixtureBars;
        var late = Synth.Build(n, seed: 11, dropContractRow: (bar, tok) => bar == 58 && tok == Synth.Pe(24100));                                  // bar 20's contract row arrives late (below)
        var src = Synth.Build(n, seed: 11, dropContractRow: (bar, tok) => (bar == 58 || bar == 20) && tok == Synth.Pe(24100));
        var feedSec = 0.0;
        void Show() => store.Publish(new MarketStateView(MarketStateMode.Fixture, day.ToString("yyyy-MM-dd"), engine.Health(clock.Now, TimeSpan.FromSeconds(O.StaleAfterSeconds)), _writer.Health, ExposeDurable(engine),
            _sessionNote is null ? fixtureNote : fixtureNote + " " + _sessionNote, "FIXTURE (synthetic)", _clock.GetUtcNow(), engine.Evaluations, engine.Revisions, engine.DuplicatesIgnored)
        { Originals = engine.Originals() });
        try
        {
            for (var i = 1; i <= n && !ct.IsCancellationRequested; i++)
            {
                var start = T(i - 1); var end = T(i);
                // steady one-second feed; bars 28 and 29: the feed pauses for 12 seconds
                for (var s = feedSec; s <= (i * 45); s += 1) { if (s > 27 * 45 + 10 && s < 27 * 45 + 22) continue; engine.Tracker.Observe(T(0).AddSeconds(s)); }
                feedSec = i * 45 + 1;
                clock.Now = end.AddSeconds(2);
                if (failScenario && i == 45) failing = true;                                                 // the journal volume fails: from here nothing new may be computed or shown
                var verified = i != 46;
                // bars 50-52 stand for publications the service missed (an outage): reconstructed afterwards, labelled recovered
                var ctx = i is >= 50 and <= 52 ? ObservationContext.Recovery(RecoveryReason.ServiceOutage) : ObservationContext.Live;
                var res = engine.TryIngest(new BarInput(new BarFacts(i, start, end, 45, 5000 + i, verified), 24200 + (Math.Sin(i / 6.0) * 30) + i * 0.4, Synth.Centre, "fx1", end, new SourceRef($"fixture:{i}", i, 5000 + i, clock.Now)), src, ctx);
                if (i == 40 && !failing) { src = late; engine.TryIngest(new BarInput(new BarFacts(20, T(19), T(20), 45, 5020, true), 24200 + (Math.Sin(20 / 6.0) * 30) + 8, Synth.Centre, "fx2-late-sidecar", end, new SourceRef("fixture:20", 20, 5020, clock.Now)), src, ObservationContext.Live); }   // the late row arrives: windows of bars 20..39 are revised
                if (res.Complete) await _writer.WaitDurableAsync(engine.LastAcceptedSeq, TimeSpan.FromSeconds(2));
                _sessionNote = res.Complete ? null : res.Blocked;
                Show();
                try { await Task.Delay(O.FixtureIntervalMs, ct); } catch (OperationCanceledException) { break; }
            }
            // publish the final view once the writer has drained, then stay alive so the page keeps it
            if (!failing) await _writer.FlushAsync();
            Show();
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { }
        finally { failing = false; await _writer.DisposeAsync(); }
    }

    private sealed class FixtureClock(DateTimeOffset start) { public DateTimeOffset Now { get; set; } = start; }
}
