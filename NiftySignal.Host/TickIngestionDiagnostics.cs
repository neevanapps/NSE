namespace NiftySignal.Host;

/// <summary>
/// Diagnostics only: how long a received tick waits before it is committed, and where the tick loop spends that time. The Observer processes up to two seconds behind the clock, so a row committed later than
/// that after its receipt can arrive behind the Observer. Nothing here changes buffering or flushing. Used by the single tick loop only; at most one report per <see cref="Interval"/>.
/// </summary>
internal sealed class TickIngestionDiagnostics
{
    /// <summary>Commit age of the oldest buffered tick above which a flush counts as late.</summary>
    internal static readonly TimeSpan SlowCommitAge = TimeSpan.FromSeconds(1.5);
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    DateTimeOffset _reportedAt = DateTimeOffset.MinValue;
    TimeSpan _lockWait, _engine, _push;
    int _slow;
    TimeSpan _age, _waitedBeforeWrite, _write;
    int _rows;
    TimeSpan _lockAtWorst, _engineAtWorst, _pushAtWorst;

    /// <summary>Longest single wait per stage since the last completed flush.</summary>
    public void Tick(TimeSpan lockWait, TimeSpan engine, TimeSpan push)
    {
        if (lockWait > _lockWait) _lockWait = lockWait;
        if (engine > _engine) _engine = engine;
        if (push > _push) _push = push;
    }

    /// <summary>Records a committed flush; returns the message to log now, or null.</summary>
    public string? Flushed(int rows, DateTimeOffset oldestReceived, DateTimeOffset writeStarted, DateTimeOffset committed)
    {
        var age = committed - oldestReceived;
        if (age > SlowCommitAge)
        {
            _slow++;
            if (age > _age)
            {
                (_age, _waitedBeforeWrite, _write, _rows) = (age, writeStarted - oldestReceived, committed - writeStarted, rows);
                (_lockAtWorst, _engineAtWorst, _pushAtWorst) = (_lockWait, _engine, _push);
            }
        }

        (_lockWait, _engine, _push) = (default, default, default);
        if (_slow == 0 || committed - _reportedAt < Interval) return null;
        var text = FormattableString.Invariant($"{_slow} late tick flush(es) since the last report; worst: oldest of {_rows} tick(s) committed {_age.TotalMilliseconds:0} ms after receipt ({_waitedBeforeWrite.TotalMilliseconds:0} ms before the write, {_write.TotalMilliseconds:0} ms writing); longest single waits during that buffer: engine lock {_lockAtWorst.TotalMilliseconds:0} ms, engine {_engineAtWorst.TotalMilliseconds:0} ms, Dashboard push {_pushAtWorst.TotalMilliseconds:0} ms");
        (_reportedAt, _slow, _age) = (committed, 0, default);
        return text;
    }
}
