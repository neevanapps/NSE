using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace NiftySignal.MarketState;

/// <summary>Why the session pin was refused.</summary>
public sealed class PinMismatchException(string message) : Exception(message);

/// <summary>
/// Append-only JSONL journal of one trading day: <c>{root}/{yyyy-MM-dd}/session.json</c> (pin and metadata), <c>scores.jsonl</c> (one line per evaluation) and <c>publications.jsonl</c> (one marker per record once it was
/// durable and exposed). Lines are written whole and flushed to disk; a torn final line (crash mid-write) is detected, ignored by readers and trimmed before the next append. Nothing is ever rewritten or deleted:
/// corrections are new revisions. Append is idempotent per RecordId, so a retry after an ambiguous failure can never duplicate a line.
/// Research read path: every line is a self-contained JSON object (see <see cref="ShadowRecord"/>); <see cref="ReadAll"/> returns all revisions, <see cref="Latest"/> the newest revision per key.
/// </summary>
public sealed class ShadowJournal
{
    private readonly object _gate = new();
    private HashSet<string>? _ids;
    private readonly Func<DateTimeOffset> _now;
    public string Directory { get; }
    public string ScoresPath => Path.Combine(Directory, "scores.jsonl");
    public string MetaPath => Path.Combine(Directory, "session.json");
    /// <summary>The persisted-at stamp of the most recent successful append (the writer thread reads it right after the append).</summary>
    public DateTimeOffset? LastStamp { get; internal set; }
    public string PublicationsPath => Path.Combine(Directory, "publications.jsonl");

    public ShadowJournal(string root, DateOnly day, Func<DateTimeOffset>? now = null)
    {
        Directory = Path.Combine(root, day.ToString("yyyy-MM-dd")); _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Creates or verifies the pin. A different artifact hash, methodology or data source for the same session is refused (never overwritten).</summary>
    public SessionMeta Pin(SessionMeta wanted)
    {
        System.IO.Directory.CreateDirectory(Directory);
        lock (_gate)
        {
            if (File.Exists(MetaPath))
            {
                var existing = JsonSerializer.Deserialize<SessionMeta>(File.ReadAllText(MetaPath), ShadowRecord.Json) ?? throw new PinMismatchException("session.json is unreadable");
                if (existing.DataSource != wanted.DataSource)
                    throw new PinMismatchException($"session {existing.SessionDate} journal holds {existing.DataSource} data; {wanted.DataSource} data is refused (fixture and production records are never mixed)");
                if (existing.ArtifactBodySha256 != wanted.ArtifactBodySha256 || existing.ArtifactId != wanted.ArtifactId || existing.MethodologyId != wanted.MethodologyId)
                    throw new PinMismatchException($"session {existing.SessionDate} is pinned to {existing.ArtifactId} ({(existing.ArtifactBodySha256.Length > 12 ? existing.ArtifactBodySha256[..12] : existing.ArtifactBodySha256)}) / {existing.MethodologyId}; a mid-session change is refused");
                return existing;
            }
            var tmp = MetaPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(wanted, ShadowRecord.Json));
            File.Move(tmp, MetaPath, overwrite: false);
            return wanted;
        }
    }

    /// <summary>
    /// Appends one record durably (flushed to disk) and returns true; returns false when that RecordId is already in the file (idempotent retry; the file is flushed again so "already present" also means durable).
    /// Stamps <see cref="ShadowRecord.PersistedAtUtc"/> just before the write. Trims a torn final line first. Throws on I/O failure (the writer retries; nothing is acknowledged).
    /// </summary>
    public bool Append(ShadowRecord record)
    {
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(Directory);
            TrimTornTail();
            _ids ??= LoadIds();
            if (_ids.Contains(record.RecordId)) { FlushFile(ScoresPath); LastStamp = null; return false; }
            var stampAt = _now();
            var stamped = record with { PersistedAtUtc = stampAt };
            using (var fs = new FileStream(ScoresPath, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                var bytes = Encoding.UTF8.GetBytes(stamped.ToJsonLine() + "\n");
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            _ids.Add(record.RecordId); LastStamp = stampAt;
            return true;
        }
    }

    private HashSet<string> LoadIds() => ReadAll().Select(r => r.RecordId).ToHashSet(StringComparer.Ordinal);

    private static void FlushFile(string path) { if (!File.Exists(path)) return; using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); fs.Flush(true); }

    /// <summary>Records that these (already durable) records were exposed at <paramref name="at"/>. Returns false on I/O failure (the records stay durable; only the marker is missing).</summary>
    public bool MarkPublished(IEnumerable<string> recordIds, DateTimeOffset at)
    {
        try
        {
            lock (_gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                var sb = new StringBuilder();
                foreach (var id in recordIds) sb.Append(JsonSerializer.Serialize(new PublicationMarker(id, at), ShadowRecord.Json)).Append('\n');
                if (sb.Length == 0) return true;
                using var fs = new FileStream(PublicationsPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                fs.Write(bytes, 0, bytes.Length); fs.Flush(true);
                return true;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public IReadOnlyDictionary<string, DateTimeOffset> ReadPublications()
    {
        var d = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        if (!File.Exists(PublicationsPath)) return d;
        foreach (var line in File.ReadAllLines(PublicationsPath))
        {
            try { var m = JsonSerializer.Deserialize<PublicationMarker>(line, ShadowRecord.Json); if (m is not null) d.TryAdd(m.RecordId, m.PublishedAtUtc); } catch (JsonException) { }
        }
        return d;
    }

    /// <summary>Removes bytes after the last newline (a partially written record). Only the unterminated tail is removed; complete lines are untouched.</summary>
    public int TrimTornTail()
    {
        if (!File.Exists(ScoresPath)) return 0;
        using var fs = new FileStream(ScoresPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (fs.Length == 0) return 0;
        fs.Seek(-1, SeekOrigin.End);
        if (fs.ReadByte() == '\n') return 0;
        var pos = fs.Length - 1;
        while (pos >= 0) { fs.Seek(pos, SeekOrigin.Begin); if (fs.ReadByte() == '\n') break; pos--; }
        var keep = pos + 1;                                   // 0 when no newline at all
        var removed = (int)(fs.Length - keep);
        fs.SetLength(keep); fs.Flush(true);
        return removed;
    }

    /// <summary>All complete, parseable records in file order. A torn or corrupt line is skipped (counted in <paramref name="skipped"/>).</summary>
    public IReadOnlyList<ShadowRecord> ReadAll(out int skipped)
    {
        skipped = 0; var list = new List<ShadowRecord>();
        if (!File.Exists(ScoresPath)) return list;
        using var fs = new FileStream(ScoresPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        var text = sr.ReadToEnd();
        var parts = text.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            var isLast = i == parts.Length - 1;
            if (parts[i].Length == 0) continue;
            if (isLast) { skipped++; continue; }              // unterminated tail = torn
            var r = ShadowRecord.TryParse(parts[i]);
            if (r is null) skipped++; else list.Add(r);
        }
        return list;
    }

    public IReadOnlyList<ShadowRecord> ReadAll() => ReadAll(out _);

    /// <summary>The newest revision per (bar, window).</summary>
    public static IReadOnlyDictionary<(int Bar, int Window), ShadowRecord> Latest(IEnumerable<ShadowRecord> all)
    {
        var d = new Dictionary<(int, int), ShadowRecord>();
        foreach (var r in all) { var k = (r.BarSeq, r.WindowBars); if (!d.TryGetValue(k, out var cur) || r.Revision >= cur.Revision) d[k] = r; }
        return d;
    }
}

public enum PersistenceState { Healthy, Degraded, Failed }

/// <summary>
/// <c>Rejected</c> counts records the bounded queue refused (queue full): the caller keeps the observation uncommitted and retries it, so a rejection is never a loss.
/// <c>DurableSeq</c> is the highest accepted sequence number whose append was acknowledged by the journal (flushed to disk); <c>AcceptedSeq</c> the highest sequence ever accepted into the queue.
/// </summary>
public sealed record PersistenceHealth(PersistenceState State, long Written, long Rejected, int QueueDepth, string? LastError, DateTimeOffset? LastWriteUtc, long DurableSeq = 0, long AcceptedSeq = 0, int Capacity = 0);

/// <summary>
/// Bounded asynchronous writer with durable acknowledgement. <see cref="TryEnqueue"/> never blocks and never throws: it returns a sequence number, or 0 when the queue is full (the record was NOT accepted and the caller
/// must keep and retry the observation). An accepted record is retried with backoff until the journal acknowledges it (<see cref="PersistenceHealth.DurableSeq"/>); it is never discarded while the process lives.
/// Callers publish or advance their checkpoint only for sequences at or below DurableSeq (<see cref="WaitDurableAsync"/>). Nothing here can reach the Host, the Observer or Execution.
/// </summary>
public sealed class ShadowWriter : IAsyncDisposable
{
    private readonly Channel<(ShadowRecord Record, long Seq)> _ch;
    private readonly ShadowJournal _journal;
    private readonly Task _loop;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _retry;
    private readonly object _enqueueGate = new();
    private readonly int _capacity;
    private long _accepted, _durable, _written, _rejected, _rejectedSinceDrain;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTimeOffset> _persistedAt = new();
    private volatile string? _lastError;
    private long _lastWriteTicks;
    private volatile bool _failing;
    public Func<ShadowRecord, ShadowJournal, Task>? WriteOverride { get; init; }

    public ShadowWriter(ShadowJournal journal, int capacity = 4096, TimeSpan? retry = null)
    {
        _journal = journal; _retry = retry ?? TimeSpan.FromSeconds(1); _capacity = capacity;
        _ch = Channel.CreateBounded<(ShadowRecord, long)>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        _loop = Task.Run(RunAsync);
    }

    public int Capacity => _capacity;
    public bool Failing => _failing;
    public int Pending => (int)Math.Max(0, Interlocked.Read(ref _accepted) - Interlocked.Read(ref _durable));
    /// <summary>Room for <paramref name="n"/> more records and the journal is not failing: the precondition for computing a new live observation.</summary>
    public bool CanAccept(int n) => !_failing && _capacity - Pending >= n;
    public long AcceptedSeq => Interlocked.Read(ref _accepted);
    /// <summary>When the journal acknowledged the record with this sequence (its persisted-at stamp), or null if not durable.</summary>
    public DateTimeOffset? PersistedAt(long seq) => _persistedAt.TryGetValue(seq, out var t) ? t : null;
    public long DurableSeq => Interlocked.Read(ref _durable);

    /// <summary>Returns the record's sequence number (&gt; 0), or 0 when the queue is full.</summary>
    public long TryEnqueue(ShadowRecord r)
    {
        lock (_enqueueGate)
        {
            var seq = _accepted + 1;
            if (_ch.Writer.TryWrite((r, seq))) { Interlocked.Exchange(ref _accepted, seq); return seq; }
            Interlocked.Increment(ref _rejected); Interlocked.Increment(ref _rejectedSinceDrain);
            return 0;
        }
    }

    public PersistenceHealth Health
    {
        get
        {
            var state = _failing ? PersistenceState.Failed : Interlocked.Read(ref _rejectedSinceDrain) > 0 ? PersistenceState.Degraded : PersistenceState.Healthy;
            var ticks = Interlocked.Read(ref _lastWriteTicks);
            return new(state, Interlocked.Read(ref _written), Interlocked.Read(ref _rejected), Pending, _lastError, ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero), DurableSeq, AcceptedSeq, _capacity);
        }
    }

    /// <summary>True once every record up to <paramref name="seq"/> is durable; false on timeout (the records stay queued and are retried).</summary>
    public async Task<bool> WaitDurableAsync(long seq, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DurableSeq < seq) { if (DateTime.UtcNow >= until) return false; await Task.Delay(2); }
        return true;
    }

    public async Task FlushAsync(TimeSpan? timeout = null) => await WaitDurableAsync(AcceptedSeq, timeout ?? TimeSpan.FromSeconds(10));

    private async Task RunAsync()
    {
        try
        {
            await foreach (var (rec, seq) in _ch.Reader.ReadAllAsync(_cts.Token))
            {
                var done = false;
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        _journal.LastStamp = null;
                        if (WriteOverride is { } w) await w(rec, _journal); else _journal.Append(rec);
                        _persistedAt[seq] = _journal.LastStamp ?? DateTimeOffset.UtcNow;
                        Interlocked.Increment(ref _written); _failing = false; _lastError = null;
                        Interlocked.Exchange(ref _lastWriteTicks, DateTimeOffset.UtcNow.UtcTicks);
                        Interlocked.Exchange(ref _durable, seq);          // acknowledged: only now may anything depend on this record
                        done = true;
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _failing = true; _lastError = ex.GetType().Name + ": " + ex.Message;
                        try { await Task.Delay(_retry, _cts.Token); } catch (OperationCanceledException) { break; }
                    }
                }
                if (!done) break;                                           // disposed mid-retry: this record is NOT acknowledged
                if (Pending == 0) Interlocked.Exchange(ref _rejectedSinceDrain, 0);
            }
        }
        catch (OperationCanceledException) { }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _ch.Writer.TryComplete(); _cts.CancelAfter(TimeSpan.FromSeconds(2));
        // a write that cannot be cancelled (a hung disk) must not hang shutdown: wait a bounded time, then abandon the loop; unacknowledged records are simply not durable
        try { await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(4))); } catch { /* contained */ }
        _cts.Dispose();
    }
}
