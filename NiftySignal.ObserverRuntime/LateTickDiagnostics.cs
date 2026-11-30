using NiftySignal.AdaptiveObserver;

namespace NiftySignal.Host;

/// <summary>
/// Diagnostics only (30 November 2026, 14:19:28): reports source rows that become visible to the live Observer after their availability instant was already processed. It changes nothing about how a tick is
/// handled. Late spot ticks (which force a recovery under spot-atm-v1) are reported at once; the others are counted and summarised at most once per <see cref="Interval"/>.
/// </summary>
internal sealed class LateTickDiagnostics(IEnumerable<string> optionTokens, string futureToken)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    readonly HashSet<string> _options = new(optionTokens, StringComparer.Ordinal);
    DateTimeOffset _reportedAt = DateTimeOffset.MinValue;
    int _count;
    double _worstMs;
    string _worstToken = "";

    /// <summary>A message to log now, or null.</summary>
    public string? Observe(string token, ObserverRawTick raw, DateTimeOffset availableAt, DateTimeOffset? processedThrough, DateTimeOffset now)
    {
        if (processedThrough is not { } through || availableAt > through) return null;
        // The live token set is the options, the future and, when frozen, the spot.
        var kind = token == futureToken ? "future" : _options.Contains(token) ? "option" : "spot";
        var behindMs = (through - availableAt).TotalMilliseconds;
        if (kind == "spot")
        {
            return FormattableString.Invariant($"late {kind} tick: token {token}, id {raw.Id}, available {availableAt:O}, exchange {raw.ExchangeTimestamp:O}, received {raw.ReceivedAt:O}, processed through {through:O}, behind by {behindMs:0} ms, first seen {(now - raw.ReceivedAt).TotalMilliseconds:0} ms after receipt");
        }

        _count++;
        if (behindMs >= _worstMs) (_worstMs, _worstToken) = (behindMs, token);
        return null;
    }

    /// <summary>The summary of the non-spot late ticks, when one is due.</summary>
    public string? Summary(DateTimeOffset now)
    {
        if (_count == 0 || now - _reportedAt < Interval) return null;
        var text = FormattableString.Invariant($"{_count} late future/option tick(s) since the last report; worst {_worstMs:0} ms behind the processed instant (token {_worstToken})");
        (_reportedAt, _count, _worstMs, _worstToken) = (now, 0, 0, "");
        return text;
    }
}
