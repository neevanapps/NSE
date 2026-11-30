using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NiftySignal.Host;

/// <summary>
/// Where a slow live poll spent its time. Each stage adds elapsed time to a small table; nothing is allocated per tick and nothing is written to a database. One line is produced when a poll, or the pause before
/// it, is slow, or when a source row became visible late, at most once per <see cref="Interval"/>. Stage names with a dot are parts of the stage before the dot, so times are not additive across them.
/// </summary>
internal sealed class PollStageDiagnostics
{
    public static readonly TimeSpan Slow = TimeSpan.FromSeconds(1.5);
    public static readonly TimeSpan LateRow = TimeSpan.FromSeconds(3.5);
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    static readonly AsyncLocal<PollStageDiagnostics?> Current = new();

    readonly Dictionary<string, (long Total, long Longest, int Calls)> _stages = new(StringComparer.Ordinal);
    long _started, _previousEnd;
    TimeSpan _pause, _gcPauseAtStart, _oldestRow;
    int _gen2AtStart, _suppressed;
    long _rows;
    DateTimeOffset? _reported;

    /// <summary>Times a stage of the poll that is running on this asynchronous flow; does nothing outside one.</summary>
    public static Scope Time(string stage) => new(Current.Value, stage);

    public readonly struct Scope(PollStageDiagnostics? owner, string stage) : IDisposable
    {
        readonly long _from = owner is null ? 0 : Stopwatch.GetTimestamp();

        public void Dispose()
        {
            if (owner is null) return;
            var took = Stopwatch.GetTimestamp() - _from;
            var known = owner._stages.GetValueOrDefault(stage);
            owner._stages[stage] = (known.Total + took, Math.Max(known.Longest, took), known.Calls + 1);
        }
    }

    public void Begin()
    {
        _started = Stopwatch.GetTimestamp();
        _pause = _previousEnd == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_previousEnd, _started);
        _gcPauseAtStart = GC.GetTotalPauseDuration(); _gen2AtStart = GC.CollectionCount(2);
        _stages.Clear(); _rows = 0; _oldestRow = TimeSpan.Zero;
        Current.Value = this;
    }

    /// <summary>Rows just read from the source; <paramref name="oldestAge"/> is the time since the earliest of them was received.</summary>
    public void RowsRead(int count, TimeSpan oldestAge)
    {
        _rows += count;
        if (oldestAge > _oldestRow) _oldestRow = oldestAge;
    }

    /// <summary>Ends the poll. Returns the line to log, or null when nothing was slow or one was logged a short while ago.</summary>
    public string? End(DateTimeOffset now, long sessionId, int lastBarSeq, DateTimeOffset? processedThrough)
    {
        var ended = Stopwatch.GetTimestamp();
        var took = Stopwatch.GetElapsedTime(_started, ended);
        _previousEnd = ended;
        Current.Value = null;
        if (took < Slow && _pause < Slow && _oldestRow < LateRow) return null;
        if (_reported is { } last && now - last < Interval) { _suppressed++; return null; }
        _reported = now;
        var line = new StringBuilder();
        line.Append(CultureInfo.InvariantCulture, $"slow poll: session {sessionId}, last bar {lastBarSeq}, processed through {processedThrough:O}, poll {took.TotalMilliseconds:0} ms, pause before it {_pause.TotalMilliseconds:0} ms, ");
        line.Append(CultureInfo.InvariantCulture, $"{_rows} row(s) read, oldest received {_oldestRow.TotalMilliseconds:0} ms before the read, GC pause {(GC.GetTotalPauseDuration() - _gcPauseAtStart).TotalMilliseconds:0} ms, gen2 collections {GC.CollectionCount(2) - _gen2AtStart}, stages");
        foreach (var (name, s) in _stages.OrderByDescending(x => x.Value.Total))
            line.Append(CultureInfo.InvariantCulture, $" {name}={Milliseconds(s.Total):0}ms/{s.Calls}(longest {Milliseconds(s.Longest):0})");
        if (_suppressed > 0) line.Append(CultureInfo.InvariantCulture, $"; {_suppressed} earlier slow poll(s) not logged");
        _suppressed = 0;
        return line.ToString();
    }

    static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
