using Microsoft.Extensions.Logging;

namespace NiftySignal.ExecutionService;

/// <summary>
/// Rate-limited logging of one repeating operation: the first failure of an episode is logged with its exception, later ones every <c>every</c>-th time with the repeat count and duration, and the recovery
/// once with both. It only writes to the log; the caller's retry behaviour is untouched.
/// </summary>
public sealed class FailureEpisode(ILogger? log, TimeProvider clock, string operation, string onFailure, LogLevel level = LogLevel.Error, int every = 60)
{
    int _count;
    DateTimeOffset _since;

    public int Count => _count;

    public void Failed(Exception ex, string context = "")
    {
        if (_count++ == 0) _since = clock.GetUtcNow();
        if (_count <= 3 || _count % every == 0)
            log?.Log(level, ex, "{Operation} failed ({Failures} in a row since {SinceUtc:O}, {Seconds:0}s). {Recovery} {Context}", operation, _count, _since, (clock.GetUtcNow() - _since).TotalSeconds, onFailure, context);
    }

    public void Succeeded()
    {
        if (_count == 0) return;
        log?.LogInformation("{Operation} recovered after {Failures} failure(s) over {Seconds:0}s (since {SinceUtc:O}).", operation, _count, (clock.GetUtcNow() - _since).TotalSeconds, _since);
        _count = 0;
    }
}
