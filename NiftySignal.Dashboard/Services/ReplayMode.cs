using System.Net;
using Npgsql;

namespace NiftySignal.Dashboard.Services;

/// <summary>
/// Simulated market time of a historical replay: the system clock shifted by the amount the replay tool published. Real speed. Until something is published it shows the system clock and says so.
/// </summary>
public sealed class ReplayDashboardClock : DashboardClock
{
    readonly Func<DateTimeOffset> _system;
    readonly object _gate = new();
    TimeSpan? _shift;

    public ReplayDashboardClock() : this(() => DateTimeOffset.UtcNow) { }

    internal ReplayDashboardClock(Func<DateTimeOffset> system)
    {
        _system = system;
        AsTimeProvider = new Provider(this);
    }

    public override bool IsReplay => true;

    public override DateTimeOffset UtcNow { get { lock (_gate) return _system() - (_shift ?? TimeSpan.Zero); } }

    public bool Published { get { lock (_gate) return _shift is not null; } }

    /// <summary>Why the clock cannot be read; null while the published value is current.</summary>
    public string? Problem { get; set; } = "the replay clock has not been read yet";

    /// <summary>Simulated time moved backwards (a replay was restarted at an earlier instant): in-memory live state must be discarded.</summary>
    public event Action? Rewound;

    /// <summary>The same clock for the health monitors, which take a <see cref="TimeProvider"/>.</summary>
    public TimeProvider AsTimeProvider { get; }

    public void Apply(TimeSpan shift)
    {
        bool rewound;
        lock (_gate)
        {
            if (_shift == shift) return;
            rewound = shift > (_shift ?? TimeSpan.Zero) && _shift is not null;
            _shift = shift;
        }

        if (rewound) Rewound?.Invoke();
    }

    sealed class Provider(ReplayDashboardClock clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.UtcNow;
    }
}

/// <summary>Reads the clock the replay tool publishes in the replay tick database (read-only, once a second).</summary>
public sealed class ReplayClockReader(string connectionString, ReplayDashboardClock clock, ILogger<ReplayClockReader> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var readOnly = new NpgsqlConnectionStringBuilder(connectionString) { Options = "-c default_transaction_read_only=on -c statement_timeout=5000" }.ConnectionString;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                try
                {
                    await using var c = new NpgsqlConnection(readOnly);
                    await c.OpenAsync(stoppingToken);
                    await using var cmd = new NpgsqlCommand("SELECT shift_ticks FROM replay_clock WHERE id = 1", c);
                    if (await cmd.ExecuteScalarAsync(stoppingToken) is long ticks)
                    {
                        clock.Apply(TimeSpan.FromTicks(ticks));
                        clock.Problem = null;
                    }
                    else clock.Problem = "no replay run has published a clock yet";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var problem = ex is PostgresException { SqlState: PostgresErrorCodes.UndefinedTable } ? "no replay run has published a clock yet" : $"the replay clock cannot be read ({ex.GetType().Name})";
                    if (problem != clock.Problem) logger.LogWarning(ex, "Replay clock: {Problem}", problem);
                    clock.Problem = problem;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

/// <summary>
/// Historical market replay: <c>Replay:Enabled=true</c>. Off by default, and when off nothing here is registered. When on, the Dashboard refuses to start unless it points only at the replay's own scratch databases
/// and cannot message anyone; calls to the broker are blocked.
/// </summary>
public static class ReplayMode
{
    public const string TickDatabase = "replay_trading", LedgerDatabase = "replay_ledger";

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue("Replay:Enabled", false);

    /// <summary>Every reason this configuration may not run as a replay; empty when it may.</summary>
    public static IReadOnlyList<string> Violations(IConfiguration configuration)
    {
        var problems = new List<string>();
        var tick = Check(configuration, "NiftySignalDb", TickDatabase, problems);
        var ledger = Check(configuration, "TradingPaperLive", LedgerDatabase, problems);
        if (tick is not null && ledger is not null && tick.Port != ledger.Port) problems.Add("both replay databases must be on the same scratch cluster");
        if (!string.IsNullOrWhiteSpace(configuration["Telegram:BotToken"])) problems.Add("Telegram:BotToken must be empty");
        foreach (var key in new[] { "ObserverHealth:Telegram", "ExecutionHealth:Telegram" })
            if (configuration.GetValue(key, true)) problems.Add($"{key} must be false");
        if (configuration.GetValue("AdaptiveScreenshots:Enabled", false)) problems.Add("AdaptiveScreenshots:Enabled must be false");
        return problems;
    }

    static NpgsqlConnectionStringBuilder? Check(IConfiguration configuration, string name, string database, List<string> problems)
    {
        var text = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(text)) { problems.Add($"ConnectionStrings:{name} is not set"); return null; }
        var b = new NpgsqlConnectionStringBuilder(text);
        var loopback = string.Equals(b.Host, "localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(b.Host, out var ip) && IPAddress.IsLoopback(ip));
        if (!loopback) problems.Add($"ConnectionStrings:{name} must be a loopback host");
        if (b.Port == 5432) problems.Add($"ConnectionStrings:{name} must not use port 5432");
        if (b.Database != database) problems.Add($"ConnectionStrings:{name} must name the database {database}");
        return b;
    }

    /// <summary>Registers the replay clock when replay is enabled and does nothing otherwise. Throws when the configuration is not an isolated replay.</summary>
    public static bool Register(IServiceCollection services, IConfiguration configuration)
    {
        if (!IsEnabled(configuration)) return false;
        var problems = Violations(configuration);
        if (problems.Count > 0) throw new InvalidOperationException("Replay mode refused to start: " + string.Join("; ", problems) + ".");
        var tickConnection = configuration.GetConnectionString("NiftySignalDb")!;
        services.AddSingleton<ReplayDashboardClock>();
        services.AddSingleton<DashboardClock>(sp => sp.GetRequiredService<ReplayDashboardClock>());
        services.AddHostedService(sp => new ReplayClockReader(tickConnection, sp.GetRequiredService<ReplayDashboardClock>(), sp.GetRequiredService<ILogger<ReplayClockReader>>()));
        return true;
    }
}

/// <summary>Replay mode: no request leaves this process towards the broker.</summary>
public sealed class ReplayBlockedHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Broker requests are blocked in replay mode.");
}
