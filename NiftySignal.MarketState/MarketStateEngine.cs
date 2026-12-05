namespace NiftySignal.MarketState;

/// <summary>The session's DTE facts: calendar days from the trade date to the ACTUAL weekly expiry of the selected option universe. Null members mean it could not be established (fail closed for DTE-pooled metrics).</summary>
public sealed record DteInfo(int? Days, string? Bucket, string? Expiry)
{
    public static DteInfo From(DateOnly tradeDate, DateOnly? actualWeeklyExpiry)
    {
        if (actualWeeklyExpiry is not { } e || e < tradeDate) return new(null, null, null);
        var d = e.DayNumber - tradeDate.DayNumber;
        return new(d, d == 0 ? "DTE0" : d == 1 ? "DTE1" : "DTE2+", e.ToString("yyyy-MM-dd"));
    }
}

/// <summary>One completed bar as the engine needs it.</summary>
public sealed record BarInput(BarFacts Facts, double FuturesClose, double? BandCentre, string Fingerprint, DateTimeOffset PublishedAtUtc, SourceRef? Source = null);

/// <summary>
/// How the caller came to see the source bars of one ingest. <see cref="LiveEligible"/> is true ONLY when the service has been watching continuously (an unbroken chain of successful cycles with a healthy journal) since before
/// the bars were published. Startup/restart reconciliation, a failed cycle, a persistence outage and historical backfill are never live, whatever the age of the publication.
/// </summary>
public sealed record ObservationContext(bool LiveEligible, string? RecoveryReason, DateTimeOffset? ScorableSinceUtc = null)
{
    public static ObservationContext Live { get; } = new(true, null);
    public static ObservationContext Recovery(string reason) => new(false, reason);
}

/// <summary>Outcome of one ingest. <see cref="Complete"/> is false when any record could not be accepted (queue full) or the ingest was refused (journal failing or full): the caller must NOT advance its checkpoint and must retry.</summary>
public sealed record IngestResult(IReadOnlyList<ShadowRecord> Records, bool Complete, string? Blocked, long LastSeq);

public enum EngineState { Warmup, Available, Unavailable, Stale, Interrupted, Recovery, CalibrationFailure, PersistenceFailure }

public sealed record EngineHealth(EngineState State, int? LastBar, DateTimeOffset? LastBarEndUtc, int CleanRun, string? Detail, string ArtifactId, string ArtifactBodySha256, string MethodologyId, string? DteBucket);

/// <summary>
/// Per-session evaluation engine: bars in, shadow records out. Pure of I/O except the journal writer it is given. Single logical writer (callers serialise <see cref="Ingest"/>); readers use <see cref="Snapshot"/>.
/// Guarantees: strict complete case (no renormalisation), causal eligibility from the receipt tracker, deterministic ids, duplicates are no-ops, a changed bar re-evaluates the dependent windows (ends b..b+20 per window size: the window plus the Greek baseline bar) and
/// writes new REVISIONS (originals stay), a revision is written only when the content changed.
/// </summary>
public sealed class MarketStateEngine
{
    private readonly object _gate = new();
    private readonly CalibrationArtifact _artifact;
    private readonly ShadowWriter _writer;
    private readonly string _date;
    private readonly string _buildId;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<int, BarInput> _bars = new();
    private readonly Dictionary<int, BarFacts> _facts = new();      // kept in step with _bars so a window evaluation never rebuilds a session-sized map
    private readonly Dictionary<(int Bar, int Window), ShadowRecord> _latest = new();
    private HashSet<int> _multi = [];
    private readonly Dictionary<string, long> _seq = new(StringComparer.Ordinal);     // record id -> writer sequence (absent = restored from the journal, already durable)
    private readonly Dictionary<(int, int), ShadowRecord> _originals = new();       // revision 0 of every key that has a later revision (original-versus-latest inspection)
    private readonly HashSet<int> _uncommitted = [];                                 // trigger bars whose records were not all accepted: never short-circuited as duplicates
    private readonly Dictionary<int, (string Kind, DateTimeOffset? FirstSeen)> _avail = new();
    private ObservationContext _ctx = ObservationContext.Live;
    private long _lastSeq;
    private bool _incomplete;
    private string? _blocked;

    /// <summary>A window of N bars ending at e reads bars e-N..e: the N window bars plus the previous bar, whose end value is the Greek Delta baseline (production GreekChangeCalculator). So a bar b is read by windows ending at b..b+20.</summary>
    public const int DependencyBars = 20;

    public DteInfo Dte { get; }
    public ReceiptGapTracker Tracker { get; }
    /// <summary>Earliest time for which receipt history is known (null = the whole session). Set after a restart that could not rebuild the receipts; earlier bars are unassessed.</summary>
    public DateTimeOffset? ReceiptCoverageFromUtc { get; set; }
    /// <summary>Supplementary check only: a first evaluation later than this after the bar became scorable (its source event proven closed) is RECOVERED even in a live chain. Age alone never makes a record live.</summary>
    public TimeSpan LiveLatency { get; init; } = TimeSpan.FromSeconds(90);
    public string DataSource { get; init; } = DataSources.ObserverDatabase;
    public string? CalibrationError { get; private set; }
    public long Rejected { get; private set; }
    public int? LastBar { get; private set; }
    public long Evaluations { get; private set; }
    public long Revisions { get; private set; }
    public long DuplicatesIgnored { get; private set; }

    public MarketStateEngine(CalibrationArtifact artifact, ShadowWriter writer, DateOnly day, DteInfo dte, string buildId, Func<DateTimeOffset>? now = null)
    {
        _artifact = artifact; _writer = writer; _date = day.ToString("yyyy-MM-dd"); Dte = dte; _buildId = buildId; _now = now ?? (() => DateTimeOffset.UtcNow);
        Tracker = new ReceiptGapTracker(day);
    }

    public void SetCalibrationFailure(string message) { lock (_gate) CalibrationError = message; }

    /// <summary>Loads previously persisted records (restart). Newest revision per key wins; nothing is re-written.</summary>
    public void Restore(IEnumerable<ShadowRecord> persisted)
    {
        lock (_gate)
        {
            var mine = persisted.Where(r => r.SessionDate == _date).ToList();
            foreach (var kv in ShadowJournal.Latest(mine)) _latest[kv.Key] = kv.Value;
            foreach (var r0 in mine.Where(r => r.Revision == 0 && _latest.TryGetValue((r.BarSeq, r.WindowBars), out var l) && l.Revision > 0)) _originals[(r0.BarSeq, r0.WindowBars)] = r0;
            if (_latest.Count > 0) LastBar = _latest.Keys.Max(k => k.Bar);
        }
    }

    public IReadOnlyList<ShadowRecord> Snapshot() { lock (_gate) return _latest.Values.OrderBy(r => r.BarSeq).ThenBy(r => r.WindowBars).ToList(); }

    public ShadowRecord? Latest(int bar, int window) { lock (_gate) return _latest.GetValueOrDefault((bar, window)); }

    public bool Knows(int bar) { lock (_gate) return _bars.ContainsKey(bar); }

    /// <summary>Ingest with the live context. Compatibility wrapper over <see cref="TryIngest"/>.</summary>
    public IReadOnlyList<ShadowRecord> Ingest(BarInput bar, WindowSource source) => TryIngest(bar, source, ObservationContext.Live).Records;

    /// <summary>
    /// Ingests one completed bar (and the production-calculator source covering at least the last 20 bars). Idempotent: the same bar with the same fingerprint is a no-op unless its records were not all accepted. A different
    /// fingerprint for a known bar is a correction of that bar. Records are committed to the engine's state only when the bounded writer ACCEPTS them; they are shown externally only when durable (see <see cref="DurableSnapshot"/>).
    /// Fails closed: when the journal is failing or has no room, nothing is computed (Complete=false, Blocked says why) and the bar is not registered, so it is retried and, being late, classified recovered by the caller's context.
    /// </summary>
    public IngestResult TryIngest(BarInput bar, WindowSource source, ObservationContext ctx)
    {
        lock (_gate)
        {
            if (CalibrationError is not null) return new([], true, null, _lastSeq);
            var seq = bar.Facts.BarSeq;
            if (_bars.TryGetValue(seq, out var known) && !_uncommitted.Contains(seq))
            {
                if (known.Fingerprint == bar.Fingerprint && known.Facts == bar.Facts) { DuplicatesIgnored++; return new([], true, null, _lastSeq); }
            }
            if (!_writer.CanAccept(Methodology.Windows.Length))
            {
                _blocked = _writer.Failing ? "journal append failing: no new live score is computed or published until it is durable again" : "journal queue full: no new live score is computed until it drains";
                return new([], false, _blocked, _lastSeq);
            }
            _blocked = null; _ctx = ctx; _incomplete = false;
            _bars[seq] = bar; _facts[seq] = bar.Facts;
            if (!_avail.ContainsKey(seq)) _avail[seq] = (ctx.LiveEligible ? AvailabilityKind.Observed : AvailabilityKind.Reconstructed, bar.Source?.FirstSeenUtc);
            var oldMulti = _multi;
            _multi = WindowChecks.MultiBarEvents(_bars.Values.Select(b => b.Facts));
            var written = new List<ShadowRecord>();

            // Ends to evaluate: the new bar itself; a corrected bar affects every window containing it (bar .. bar+19); a bar whose multi-bar status changed likewise.
            var ends = new SortedSet<int> { seq };
            // Later bars that are already known (out-of-order arrival, correction) depend on this one as well.
            for (var e = seq + 1; e <= seq + DependencyBars; e++) if (_bars.ContainsKey(e)) ends.Add(e);
            foreach (var changed in _multi.Except(oldMulti).Concat(oldMulti.Except(_multi)))
                for (var e = changed; e <= changed + DependencyBars; e++) if (_bars.ContainsKey(e)) ends.Add(e);

            foreach (var e in ends)
            {
                foreach (var n in Methodology.Windows)
                {
                    var rec = Evaluate(e, n, source);
                    if (rec is not null) { written.Add(rec); }
                }
            }
            if (_incomplete) _uncommitted.Add(seq); else { _uncommitted.Remove(seq); if (LastBar is null || seq > LastBar) LastBar = seq; }
            return new(written, !_incomplete, _incomplete ? "journal queue full: some records were not accepted and will be retried" : null, _lastSeq);
        }
    }

    private ShadowRecord? Evaluate(int end, int n, WindowSource source)
    {
        Evaluations++;
        var input = _bars[end];
        var facts = _facts;
        var from = end - n + 1;
        var reasons = new List<string>();
        var status = RecordStatus.Available;
        var cells = Methodology.Metrics.ToDictionary(m => m, m => new MetricCell(null, null, null, null, null, null, Methodology.Weight(m), null, null));
        WindowScore? score = null;

        if (from < 1)
        {
            status = RecordStatus.Warmup; reasons.Add(Reasons.Incomplete);
        }
        else
        {
            var integ = WindowChecks.Evaluate(facts, Tracker, end, n, _multi);
            reasons.AddRange(integ.Reasons);
            if (ReceiptCoverageFromUtc is { } cov && Enumerable.Range(from, n).Any(i => _bars.TryGetValue(i, out var bi) && bi.Facts.StartAvailableAtUtc < cov)) reasons.Add(Reasons.Restart);
            if (reasons.Contains(Reasons.Restart) && _latest.TryGetValue((end, n), out var kept) && !kept.Reasons.Contains(Reasons.Restart)) return null;   // receipts could not be rebuilt: an existing original is kept, not re-judged
            var integrityOk = reasons.Count == 0;
            var inputs = WindowInputCalculator.Compute(source, end, n, input.BandCentre, Dte.Expiry is { } ex ? DateOnly.Parse(ex) : null);
            var scores = new Dictionary<string, double?>();
            foreach (var m in Methodology.Metrics)
            {
                var raw = inputs.Metrics[m];
                var unavailable = inputs.Unavailable[m];
                if (Dte.Expiry is null && Array.IndexOf(Methodology.OptionsMetrics, m) >= 0) unavailable = Reasons.DteUnavailable;     // no actual weekly expiry: the options universe itself is unidentified
                double? x = MarketScoring.ScoreInput(m, raw.Raw, raw.Num, raw.Den);
                double? reference = null, s = null;
                if (Methodology.Calibration(m) == "pooled_dte" && Dte.Bucket is null) unavailable ??= Reasons.DteUnavailable;
                else
                {
                    try { reference = _artifact.ReferenceFor(m, n, Dte.Bucket); } catch (ArtifactException) { unavailable ??= Reasons.CalibrationFailure; }
                }
                if (integrityOk && unavailable is null && x is not null && reference is not null) s = MarketScoring.Squash(x, reference.Value);
                if (s is null && unavailable is null && integrityOk) unavailable = "value_undefined";
                scores[m] = s;
                var w = Methodology.Weight(m);
                cells[m] = new MetricCell(raw.Raw, raw.Num, raw.Den, x, reference, s, w, s is null ? null : w * s, unavailable ?? (integrityOk ? null : "window_integrity"));
            }
            score = MarketScoring.Combine(scores);
            foreach (var kv in cells.Where(c => c.Value.Unavailable is not null && c.Value.Unavailable != "window_integrity" && integrityOk)) reasons.Add(Reasons.Metric(kv.Key, kv.Value.Unavailable!));
            status = score.Composite is null ? RecordStatus.Unavailable : RecordStatus.Available;
            if (score.Composite is null && reasons.Count == 0) reasons.Add("composite_unavailable");
            return Finish(end, n, status, reasons, cells, score, integ.CleanRun, input);
        }
        return Finish(end, n, status, reasons, cells, score, 0, input);
    }

    private ShadowRecord? Finish(int end, int n, string status, List<string> reasons, Dictionary<string, MetricCell> cells, WindowScore? score, int cleanRun, BarInput input)
    {
        var key = (end, n);
        var now = _now();
        _latest.TryGetValue(key, out var prior);
        string origin; string? why = null;
        if (prior is not null) origin = RecordOrigin.Corrected;
        else if (!_ctx.LiveEligible) { origin = RecordOrigin.Recovered; why = _ctx.RecoveryReason ?? RecoveryReason.StartupReconciliation; }
        else if ((now - (_ctx.ScorableSinceUtc ?? input.PublishedAtUtc)) > LiveLatency) { origin = RecordOrigin.Recovered; why = RecoveryReason.AgeOverThreshold; }   // supplementary check only
        else origin = RecordOrigin.ObservedLive;
        var revision = prior is null ? 0 : prior.Revision + 1;
        if (!_avail.TryGetValue(end, out var avail)) avail = (AvailabilityKind.Unknown, null);
        var kind = origin == RecordOrigin.Recovered && avail.Kind == AvailabilityKind.Observed ? AvailabilityKind.Reconstructed : avail.Kind;
        var draft = new ShadowRecord(ShadowRecord.IdFor(_date, end, n, revision), ShadowRecord.Schema, _date, end, n, revision, origin, status,
            input.Facts.StartAvailableAtUtc.ToUniversalTime(), input.Facts.EndAvailableAtUtc.ToUniversalTime(), input.FuturesClose,
            _artifact.Identity.ArtifactId, _artifact.Identity.BodySha256, _artifact.Identity.MethodologyId, _buildId, Dte.Days, Dte.Bucket, Dte.Expiry,
            cells, score?.Futures, score?.Options, score?.Composite, score?.Pressure, score?.MagnitudeAgreement, score?.SignConsensus,
            reasons.Distinct().OrderBy(r => r, StringComparer.Ordinal).ToList(), cleanRun, "")
        {
            ArtifactFileSha256 = _artifact.Identity.FileSha256, DataSource = DataSource,
            RootOrigin = prior is null ? origin : prior.RootOrigin ?? prior.Origin, RecoveryReason = why, Supersedes = prior?.RecordId,
            SourcePublicationId = input.Source?.PublicationId, SourceBarRowId = input.Source?.BarRowId, SourceFingerprint = input.Fingerprint, SourceVerified = input.Facts.Verified,
            SourceLastTickId = input.Facts.LastSourceTickId, SourceEventGroupProven = input.Facts.GroupProven,
            SourcePublishedAtUtc = input.PublishedAtUtc.ToUniversalTime(), SourceAvailabilityKind = kind, SourceFirstSeenUtc = avail.FirstSeen?.ToUniversalTime(),
            ComputedAtUtc = now.ToUniversalTime(), PersistedAtUtc = null,
        };
        var hash = ShadowRecord.HashContent(draft);
        if (prior is not null && prior.ContentHash == hash) { DuplicatesIgnored++; return null; }
        var rec = draft with { ContentHash = hash };
        var seq = _writer.TryEnqueue(rec);
        if (seq == 0) { Rejected++; _incomplete = true; return null; }          // not accepted: NOT committed, so the retry recomputes it
        _seq[rec.RecordId] = seq; _lastSeq = seq;
        if (prior is not null) Revisions++;
        if (prior is { Revision: 0 }) _originals[key] = prior;
        _latest[key] = rec;
        return rec;
    }

    /// <summary>Records that may be shown or counted as published: restored from the journal, or accepted AND acknowledged durable by the writer.</summary>
    public IReadOnlyList<ShadowRecord> DurableSnapshot()
    {
        lock (_gate)
        {
            var durable = _writer.DurableSeq;
            return _latest.Values.Where(r => !_seq.TryGetValue(r.RecordId, out var s) || s <= durable).OrderBy(r => r.BarSeq).ThenBy(r => r.WindowBars)
                .Select(r => r.PersistedAtUtc is null && _seq.TryGetValue(r.RecordId, out var q) && _writer.PersistedAt(q) is { } at ? r with { PersistedAtUtc = at } : r).ToList();
        }
    }

    /// <summary>Revision-0 records of keys that were later corrected (durable ones only).</summary>
    public IReadOnlyList<ShadowRecord> Originals() { lock (_gate) return _originals.Values.OrderBy(r => r.BarSeq).ThenBy(r => r.WindowBars).Select(r => r.PersistedAtUtc is null && _seq.TryGetValue(r.RecordId, out var q) && _writer.PersistedAt(q) is { } at ? r with { PersistedAtUtc = at } : r).ToList(); }

    /// <summary>Highest writer sequence this engine has accepted (what the caller must see acknowledged before it advances a checkpoint).</summary>
    public long LastAcceptedSeq { get { lock (_gate) return _lastSeq; } }

    /// <summary>Health for the Dashboard header. `now` is passed in so staleness is testable. Never reports an unavailable composite as neutral.</summary>
    public EngineHealth Health(DateTimeOffset now, TimeSpan staleAfter)
    {
        lock (_gate)
        {
            string Id() => _artifact.Identity.ArtifactId;
            if (CalibrationError is not null) return new(EngineState.CalibrationFailure, LastBar, null, 0, CalibrationError, Id(), _artifact.Identity.BodySha256, _artifact.Identity.MethodologyId, Dte.Bucket);
            if (LastBar is null) return new(EngineState.Warmup, null, null, 0, "no completed bar yet", Id(), _artifact.Identity.BodySha256, _artifact.Identity.MethodologyId, Dte.Bucket);
            var last = _bars.GetValueOrDefault(LastBar.Value);
            var rec5 = _latest.GetValueOrDefault((LastBar.Value, 5));
            var clean = rec5?.CleanRun ?? 0;
            var end = last?.Facts.EndAvailableAtUtc;
            EngineState st;
            string? detail = null;
            if (_writer.Failing || _blocked is not null) { st = EngineState.PersistenceFailure; detail = _blocked ?? ("journal append failing: " + _writer.Health.LastError); return new(st, LastBar, end, clean, detail, Id(), _artifact.Identity.BodySha256, _artifact.Identity.MethodologyId, Dte.Bucket); }
            if (Tracker.SilentNow(now)) { st = EngineState.Interrupted; detail = $"futures feed silent {Tracker.SilenceSeconds(now):0.#} s; the latest score is not current"; }
            else if (end is { } e && now - e > staleAfter && now >= e && Tracker.LastReceipt is not null && IsSessionOpen(now)) { st = EngineState.Stale; detail = "no new completed bar within the staleness limit"; }
            else if (clean < Methodology.Windows.Min() && rec5 is { Available: false } && rec5.Reasons.Any(r => r is Reasons.GapOverlap or Reasons.CatchUp or Reasons.MultiBarEvent or Reasons.ZeroDuration or Reasons.Unverified or Reasons.Restart)) { st = EngineState.Recovery; detail = $"clean-window recovery: {clean} clean bar(s) since the last contamination"; }
            else if (rec5 is { Available: true }) st = EngineState.Available;
            else if (rec5 is { Status: RecordStatus.Warmup }) st = EngineState.Warmup;
            else st = EngineState.Unavailable;
            return new(st, LastBar, end, clean, detail, Id(), _artifact.Identity.BodySha256, _artifact.Identity.MethodologyId, Dte.Bucket);
        }
    }

    private bool IsSessionOpen(DateTimeOffset now)
    {
        var ist = now.ToOffset(TimeSpan.FromMinutes(330)).TimeOfDay;
        return ist >= new TimeSpan(9, 15, 0) && ist <= new TimeSpan(15, 30, 0);
    }
}
