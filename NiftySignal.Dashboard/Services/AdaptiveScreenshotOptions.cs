namespace NiftySignal.Dashboard.Services;

public sealed class AdaptiveScreenshotOptions
{
    public const string SectionName = "AdaptiveScreenshots";
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "http://localhost:5210";
    public string OutputDirectory { get; set; } = "screenshots";
    /// <summary>Capture attempts before a job becomes terminal (Failed). Telegram rejections are not capture attempts' failures but share the counter, so the bound is generous.</summary>
    public int MaxCaptureAttempts { get; set; } = 8;
    public int RetryBackoffBaseSeconds { get; set; } = 60;
    public int RetryBackoffMaxSeconds { get; set; } = 900;

    /// <summary>Exponential backoff after the given (1-based) failed attempt, capped.</summary>
    public int BackoffSeconds(int attempt) => (int)Math.Min(Math.Max(1, RetryBackoffMaxSeconds), Math.Max(1, RetryBackoffBaseSeconds) * Math.Pow(2, Math.Clamp(attempt - 1, 0, 20)));

    public Uri LocalUri()
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            || !uri.IsLoopback || (uri.Scheme != "http" && uri.Scheme != "https")
            || !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Screenshot BaseUrl must be a loopback HTTP(S) origin.");
        return uri;
    }

    public string FilePath(NiftySignal.AdaptiveObserverData.AdaptiveScreenshotJobRow job) =>
        Path.Combine(Path.GetFullPath(OutputDirectory, AppContext.BaseDirectory),
            job.TradeDate.ToString("yyyy-MM-dd"), $"adaptive-{job.Id}-{job.Kind}-bar-{job.TargetBarSeq}.png");
}
