namespace NiftySignal.Dashboard.Services.MarketState;

/// <summary>
/// Composite Market State (shadow only). Disabled by default: nothing runs, nothing is written, until an owner enables it for a session boundary
/// (<c>MarketState:Enabled=true</c> in appsettings.Local.json). No trading rule reads anything here.
/// </summary>
public sealed class MarketStateOptions
{
    public const string Section = "MarketState";
    public bool Enabled { get; set; }
    /// <summary>Daily journal root: <c>{JournalRoot}/{yyyy-MM-dd}/session.json</c> and <c>scores.jsonl</c>.</summary>
    public string JournalRoot { get; set; } = @"D:\NiftySignal\research\MarketState";
    /// <summary>Calibration artifact; relative paths resolve against the application folder. Exactly one artifact per session (pinned).</summary>
    public string ArtifactPath { get; set; } = Path.Combine("Calibration", "market-state-calibration-17dev-v2.json");
    public int PollSeconds { get; set; } = 2;
    /// <summary>How long one cycle waits for the journal to acknowledge new records as durable before it holds its checkpoint (and treats the journal as failing).</summary>
    public int DurableWaitSeconds { get; set; } = 5;
    /// <summary>How often the last <see cref="RecheckBars"/> bars are re-read to catch late sidecars, attestations and corrections.</summary>
    public int RecheckSeconds { get; set; } = 20;
    public int RecheckBars { get; set; } = 40;
    public int StaleAfterSeconds { get; set; } = 180;
    public int QueueCapacity { get; set; } = 4096;
    public string BuildId { get; set; } = typeof(MarketStateOptions).Assembly.GetName().Version?.ToString() ?? "unknown";
    /// <summary>The calibration sessions the artifact may contain (the 17 authorized development sessions). Anything else is refused.</summary>
    public string[] AuthorizedCalibrationSessions { get; set; } =
    [
        "2026-09-10", "2026-09-11", "2026-09-15", "2026-09-16", "2026-09-17", "2026-09-18", "2026-09-21", "2026-09-22", "2026-09-23", "2026-09-24", "2026-09-25", "2026-09-28", "2026-09-29", "2026-09-30", "2026-10-01",
        "2026-11-30", "2026-12-01",
    ];
    /// <summary>FIXTURE mode: replays a controlled SYNTHETIC session through the real engine (no database, no market data). Always labelled as a fixture on the page. For screenshots and demonstrations only.</summary>
    public bool Fixture { get; set; }
    public int FixtureBars { get; set; } = 70;
    /// <summary>Fixture journals NEVER go under <see cref="JournalRoot"/>: a fixture record cannot be mistaken for, or exported as, a production observation.</summary>
    public string FixtureJournalRoot { get; set; } = Path.Combine(Path.GetTempPath(), "NiftySignal-MarketState-FIXTURE");
    /// <summary>"main" (corrections, a receipt pause, an unverified bar), "persistence_failure" (the journal starts failing mid-session). A calibration failure fixture is produced by pointing ArtifactPath at an invalid artifact.</summary>
    public string FixtureScenario { get; set; } = "main";
    public int FixtureIntervalMs { get; set; } = 700;
}
