using System.Text.RegularExpressions;
using NiftySignal.Ingestion.FlatTrade.Connectivity;

namespace NiftySignal.Ingestion.FlatTrade;

/// <summary>A broker answer that is worth retrying (server error, throttling, or a non-JSON gateway page).</summary>
public sealed class FlatTradeTransientException(string message) : InvalidOperationException(message);

/// <summary>Makes broker text safe to log, show or send: response bodies are never repeated, only the broker's short message.</summary>
public static partial class FlatTradeRedaction
{
    const int MaxLength = 200;

    [GeneratedRegex(@"https?://\S+|wss?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Urls();

    [GeneratedRegex(@"\b(request_code|code|app_key|api_key|api_secret|jKey|accesstoken|susertoken|token|password)\b(\s*[""']?\s*[=:]\s*[""']?)[^\s&""',}]+", RegexOptions.IgnoreCase)]
    private static partial Regex NamedValues();

    [GeneratedRegex(@"[A-Za-z0-9_\-\.]{20,}")]
    private static partial Regex LongRuns();

    public static string Sanitize(string? brokerMessage)
    {
        if (string.IsNullOrWhiteSpace(brokerMessage)) return "no error message";
        var text = Urls().Replace(brokerMessage.Trim(), "[url]");
        text = NamedValues().Replace(text, "$1$2[redacted]");
        text = LongRuns().Replace(text, "[redacted]");
        return text.Length > MaxLength ? text[..MaxLength] + "..." : text;
    }

    /// <summary>True for the broker's own "your token or key is not accepted" messages.</summary>
    public static bool IsAuthenticationMessage(string? brokerMessage) =>
        brokerMessage is not null &&
        (brokerMessage.Contains("Session Expired", StringComparison.OrdinalIgnoreCase)
         || brokerMessage.Contains("Invalid Session", StringComparison.OrdinalIgnoreCase)
         || brokerMessage.Contains("Invalid Access Token", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Retry for the morning instrument resolution, so a network, proxy or broker outage does not stop the Host. After the
/// listed delays it gives up, unless the caller says to keep trying (the Host: until the market closes), in which case
/// the last delay repeats. Anything not transient is thrown at once.
/// </summary>
public static class FlatTradeStartupRetry
{
    /// <summary>Provisional: ten attempts spread over a little more than six minutes.</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultDelays =
        [.. new[] { 5, 10, 20, 40, 60, 60, 60, 60, 60 }.Select(s => TimeSpan.FromSeconds(s))];

    public static bool IsTransient(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested && ex switch
    {
        FlatTradeConnectivityException c => !c.IsPermanent,
        FlatTradeTransientException => true,
        HttpRequestException => true,
        OperationCanceledException => true, // an HTTP timeout: our own token is not cancelled
        IOException => true,
        _ => false,
    };

    public static async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        IReadOnlyList<TimeSpan> delays,
        Func<Exception, int, TimeSpan, Task> onRetry,
        CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<bool>? keepTrying = null)
    {
        delay ??= Task.Delay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(ct);
            }
            catch (Exception ex) when (IsTransient(ex, ct) && (attempt <= delays.Count || keepTrying?.Invoke() == true))
            {
                var wait = delays[Math.Min(attempt, delays.Count) - 1];
                await onRetry(ex, attempt, wait);
                await delay(wait, ct);
            }
        }
    }
}
