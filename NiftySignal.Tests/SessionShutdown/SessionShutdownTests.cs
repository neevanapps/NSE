using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain;
using NiftySignal.Domain.Entities;
using NiftySignal.Host;
using NiftySignal.Notifications;
using NiftySignal.PaperEngineV2.Data;
using NiftySignal.Tests.Trading.Data;

namespace NiftySignal.Tests.SessionShutdown;

/// <summary>A simulated clock, a private marker folder and a counted stop request.</summary>
internal sealed class ShutdownRig : IDisposable
{
    public static readonly DateOnly Day = new(2026, 10, 7);          // a Wednesday

    public sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public Clock Time { get; } = new();
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "nse-shutdown-" + Guid.NewGuid().ToString("N"));
    public int Stops;
    public List<string> Log { get; } = [];

    public static DateTimeOffset Ist(DateOnly day, int hour, int minute, int second = 0) =>
        new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, minute, second)), IstTime.Offset).ToUniversalTime();

    public void At(int hour, int minute, int second = 0) => Time.Now = Ist(Day, hour, minute, second);

    public SessionShutdownGate Gate(string service, TimeOnly earliest, bool enabled = true, string? directory = null) =>
        new(new SessionShutdownOptions { Enabled = enabled, EarliestShutdownIst = earliest, MarkerDirectory = directory ?? Directory }, service, Time, () => Stops++, Log.Add);

    /// <summary>A gate of a service that was running in the morning, now at its earliest time.</summary>
    public SessionShutdownGate Armed(string service, TimeOnly earliest)
    {
        var gate = Gate(service, earliest);
        At(9, 0);
        Assert.True(gate.Observe());
        Time.Now = Ist(Day, earliest.Hour, earliest.Minute);
        return gate;
    }

    public void Mark(string service, DateTimeOffset at) => SessionMarkers.Write(Directory, new SessionMarker(service, Day, at, "test", "test"));

    public void Dispose()
    {
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
    }
}

public class SessionShutdownGateTests
{
    static readonly TimeOnly At1535 = new(15, 35);

    [Fact]
    public void NormalCompletion_WritesTheMarker_AndRequestsTheStopExactlyOnce()
    {
        using var rig = new ShutdownRig();
        var gate = rig.Armed(SessionMarkers.Host, At1535);
        Assert.True(gate.IsDue());
        Assert.True(gate.Complete("done"));
        Assert.True(gate.Complete("again"));
        rig.Time.Now = rig.Time.Now.AddMinutes(1);
        Assert.False(gate.IsDue());
        Assert.Equal(1, rig.Stops);
        Assert.Equal("done", SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day)!.Detail);
    }

    [Fact]
    public void Disabled_IsNeverDue()
    {
        using var rig = new ShutdownRig();
        var gate = rig.Gate(SessionMarkers.Host, At1535, enabled: false);
        rig.At(9, 0);
        Assert.False(gate.Observe());
        rig.At(16, 0);
        Assert.False(gate.IsDue());
        Assert.Equal(0, rig.Stops);
    }

    [Theory]
    [InlineData(2026, 10, 7, 15, 30)]      // restarted as the session ends
    [InlineData(2026, 10, 7, 20, 0)]       // after-hours maintenance
    [InlineData(2026, 10, 10, 10, 0)]      // Saturday
    [InlineData(2026, 10, 11, 10, 0)]      // Sunday
    public void StartedOutsideASession_IsNeverStoppedByTheClock(int year, int month, int day, int hour, int minute)
    {
        using var rig = new ShutdownRig();
        var gate = rig.Gate(SessionMarkers.Host, At1535);
        var date = new DateOnly(year, month, day);
        rig.Time.Now = ShutdownRig.Ist(date, hour, minute);
        Assert.False(gate.IsDue());
        rig.Time.Now = ShutdownRig.Ist(date, 23, 59);
        Assert.False(gate.IsDue());
    }

    [Fact]
    public void NotDueBeforeTheEarliestTime_AndCheckedAtThePollInterval()
    {
        using var rig = new ShutdownRig();
        var gate = rig.Gate(SessionMarkers.Execution, new(15, 25));
        rig.At(15, 24, 59);
        Assert.False(gate.IsDue());
        rig.At(15, 25);
        Assert.True(gate.IsDue());
        rig.At(15, 25, 4);
        Assert.False(gate.IsDue());
        rig.At(15, 25, 5);
        Assert.True(gate.IsDue());
    }

    [Fact]
    public void ArmingIsPerDay_AMaintenanceStartYesterdayStopsOnlyAfterTodaysSession()
    {
        using var rig = new ShutdownRig();
        var gate = rig.Gate(SessionMarkers.Host, At1535);
        rig.Time.Now = ShutdownRig.Ist(ShutdownRig.Day.AddDays(-1), 20, 0);
        Assert.False(gate.IsDue());
        rig.At(10, 0);
        Assert.False(gate.IsDue());
        rig.At(15, 35);
        Assert.True(gate.IsDue());
    }

    [Fact]
    public void ABlockedShutdown_IsLoggedAndAlertedAtLimitedRates()
    {
        using var rig = new ShutdownRig();
        var gate = rig.Armed(SessionMarkers.Host, At1535);
        var alerts = new List<string>();
        for (var second = 0; second < 40 * 60; second += 5)
        {
            rig.Time.Now = ShutdownRig.Ist(ShutdownRig.Day, 15, 35).AddSeconds(second);
            if (gate.ReportBlocked(["x"]) is { } alert) alerts.Add(alert);
        }

        Assert.Equal(3, alerts.Count);          // after 3 minutes, then every 15
        Assert.Equal(40, rig.Log.Count);        // once a minute
        Assert.Equal(0, rig.Stops);
    }

    [Fact]
    public void AMarkerThatCannotBeWritten_KeepsTheServiceRunning()
    {
        using var rig = new ShutdownRig();
        System.IO.Directory.CreateDirectory(rig.Directory);
        var blocker = Path.Combine(rig.Directory, "a-file");
        File.WriteAllText(blocker, "");
        var gate = rig.Gate(SessionMarkers.Host, At1535, directory: Path.Combine(blocker, "sub"));
        rig.At(9, 0);
        gate.Observe();
        rig.At(15, 35);
        Assert.False(gate.Complete("done"));
        Assert.False(gate.Completed);
        Assert.Equal(0, rig.Stops);
    }

    [Fact]
    public void DamagedOrOtherDayMarkers_ProveNothing()
    {
        using var rig = new ShutdownRig();
        rig.Mark(SessionMarkers.Host, ShutdownRig.Ist(ShutdownRig.Day, 15, 36));
        Assert.Null(SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day.AddDays(1)));
        Assert.Null(SessionMarkers.Read(rig.Directory, SessionMarkers.Observer, ShutdownRig.Day));
        File.WriteAllText(Path.Combine(rig.Directory, "host-2026-10-07.json"), "{ not json");
        Assert.Null(SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day));
    }

    [Theory]
    [InlineData("NiftySignal.Host", 15, 35)]
    [InlineData("NiftySignal.Observer", 15, 35)]
    [InlineData("NiftySignal.ExecutionService", 15, 25)]
    [InlineData("NiftySignal.Dashboard", 15, 45)]
    public void ShippedSettings_AreDisabled_AtTheServiceDefaults(string project, int hour, int minute)
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(TradingModelTests.RepoRoot(), project, "appsettings.json")).Build();
        Assert.Equal($"{hour:00}:{minute:00}", configuration["SessionShutdown:EarliestShutdownIst"]);
        var options = SessionShutdownOptions.Bind(k => configuration[$"SessionShutdown:{k}"], new TimeOnly(hour, minute));
        Assert.False(options.Enabled);
        if (project == "NiftySignal.Dashboard") Assert.Equal(3, DashboardShutdownOptions.Bind(k => configuration[$"SessionShutdown:{k}"]).RequiredServices.Count);
    }

    [Theory]
    [InlineData("Enabled", "yes")]
    [InlineData("EarliestShutdownIst", "15:00")]
    [InlineData("PollIntervalSeconds", "0")]
    [InlineData("MarkerDirectory", "relative")]
    public void BadSettings_AreRefused(string key, string value) =>
        Assert.ThrowsAny<Exception>(() => SessionShutdownOptions.Bind(k => k == key ? value : null, new TimeOnly(15, 25)));
}

public class HostShutdownTests
{
    static List<Tick> Two() => Enumerable.Range(1, 2).Select(i => new Tick
    {
        Token = "T" + i, Exchange = NiftySignal.Domain.Enums.Exchange.Nfo, ExchangeTimestamp = DateTimeOffset.UnixEpoch, ReceivedAt = DateTimeOffset.UnixEpoch, LastPrice = 1,
    }).ToList();

    sealed class Telegram : ITelegramNotifier
    {
        public List<string> Sent { get; } = [];
        public Task SendAsync(NotificationCategory category, string message, CancellationToken ct = default) { Sent.Add(message); return Task.CompletedTask; }
    }

    [Fact]
    public async Task NormalCompletion_StopsAfterTicksAndFinalBarsAreStored()
    {
        using var rig = new ShutdownRig();
        var progress = new HostSessionProgress(true);
        var service = new HostSessionShutdownService(progress, rig.Armed(SessionMarkers.Host, new(15, 35)), new Telegram());
        await service.CheckAsync(default);
        Assert.Equal(0, rig.Stops);

        progress.Stored(2);
        progress.CollectionCompleted(ShutdownRig.Day);
        rig.At(15, 35, 10);
        await service.CheckAsync(default);
        Assert.Equal(0, rig.Stops);                 // the final volume bars are outstanding
        Assert.True(progress.AwaitsFinalBars(ShutdownRig.Day));

        progress.FinalBarsWritten(ShutdownRig.Day);
        rig.At(15, 35, 20);
        await service.CheckAsync(default);
        Assert.Equal(1, rig.Stops);
        Assert.NotNull(SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day));
    }

    [Fact]
    public async Task AFailedTickFlush_IsRetried_AndCollectionIsIncompleteUntilItSucceeds()
    {
        var progress = new HostSessionProgress(true);
        var attempts = 0;
        var stored = 0;
        var ticks = Two();
        var ok = await progress.StoreRemainingAsync(ticks, (batch, _) =>
        {
            if (++attempts < 3)
            {
                Assert.Contains("2 buffered ticks are not stored", progress.Blockers(ShutdownRig.Day).Single());
                throw new TimeoutException();
            }

            stored += batch.Count;
            return Task.CompletedTask;
        }, NullLogger.Instance, default, TimeSpan.FromMilliseconds(1));
        Assert.True(ok);
        Assert.Equal((3, 2), (attempts, stored));
    }

    [Fact]
    public async Task AStopWhileTheFlushKeepsFailing_ReportsTheTicksAsNotStored()
    {
        var progress = new HostSessionProgress(true);
        using var stop = new CancellationTokenSource();
        var ok = await progress.StoreRemainingAsync(Two(), (_, _) => { stop.Cancel(); throw new TimeoutException(); }, NullLogger.Instance, stop.Token, TimeSpan.FromMilliseconds(1));
        Assert.False(ok);
        Assert.NotEmpty(progress.Blockers(ShutdownRig.Day));
    }

    [Fact]
    public async Task ASessionWithoutASingleTick_StaysRunning_AndIsAlerted()
    {
        using var rig = new ShutdownRig();
        var progress = new HostSessionProgress(true);
        var telegram = new Telegram();
        var service = new HostSessionShutdownService(progress, rig.Armed(SessionMarkers.Host, new(15, 35)), telegram);
        progress.CollectionCompleted(ShutdownRig.Day);
        progress.FinalBarsWritten(ShutdownRig.Day);
        rig.At(15, 39);
        await service.CheckAsync(default);
        Assert.Equal(0, rig.Stops);
        Assert.Contains("no tick was stored", Assert.Single(telegram.Sent));
    }
}

public class DashboardShutdownTests
{
    sealed class Telegram : ITelegramTextSender
    {
        public TelegramDocumentOutcome Outcome = TelegramDocumentOutcome.Sent;
        public List<string> Sent { get; } = [];
        public Task<TelegramDocumentResult> SendAsync(string text, CancellationToken ct) { Sent.Add(text); return Task.FromResult(new TelegramDocumentResult(Outcome, 1)); }
    }

    sealed class Case : IDisposable
    {
        public ShutdownRig Rig { get; } = new();
        public Telegram Telegram { get; } = new();
        public ScreenshotCycleState Cycle { get; } = new();
        public ScreenshotBacklog Backlog = new(0, 0);
        public DashboardSessionShutdownService Service { get; }

        public Case() => Service = New(Rig.Armed(SessionMarkers.Dashboard, new(15, 45)));

        public DashboardSessionShutdownService New(SessionShutdownGate gate) =>
            new(gate, new DashboardShutdownOptions(), Telegram, Rig.Time, Cycle, (_, _) => Task.FromResult(Backlog), NullLogger<DashboardSessionShutdownService>.Instance);

        public void ServicesComplete()
        {
            foreach (var s in new[] { SessionMarkers.Host, SessionMarkers.Observer, SessionMarkers.Execution }) Rig.Mark(s, ShutdownRig.Ist(ShutdownRig.Day, 15, 36));
        }

        public async Task CheckAt(int minute, int second = 0)
        {
            Rig.At(15, minute, second);
            Cycle.Scheduled(Rig.Time.Now);
            await Service.CheckAsync(default);
        }

        public void Dispose() => Rig.Dispose();
    }

    [Fact]
    public async Task WaitsForEveryService_ThenSendsOneMessageAndStops()
    {
        using var c = new Case();
        c.Rig.Mark(SessionMarkers.Host, ShutdownRig.Ist(ShutdownRig.Day, 15, 36));
        await c.CheckAt(45);
        Assert.Equal(0, c.Rig.Stops);
        c.ServicesComplete();
        await c.CheckAt(46);
        await c.CheckAt(47);
        Assert.Equal(1, c.Rig.Stops);
        Assert.Contains("session 07-Oct-2026 complete", Assert.Single(c.Telegram.Sent));
    }

    [Fact]
    public async Task ScreenshotsAreScheduledAndGivenTheGraceTime_AndAFailingOneIsThenRetained()
    {
        using var c = new Case();
        c.ServicesComplete();
        c.Rig.At(15, 45);
        await c.Service.CheckAsync(default);                       // no scheduling pass since the services completed
        Assert.Equal(0, c.Rig.Stops);
        c.Backlog = new(0, 2);                                     // a failed capture stays queued
        await c.CheckAt(45, 10);
        Assert.Equal(0, c.Rig.Stops);
        c.Backlog = new(1, 1);
        await c.CheckAt(50);                                       // past the grace time, but one is being sent
        Assert.Equal(0, c.Rig.Stops);
        c.Backlog = new(0, 2);
        await c.CheckAt(50, 10);
        Assert.Equal(1, c.Rig.Stops);
        Assert.Contains("2 screenshot(s) retained", c.Telegram.Sent.Last());
    }

    [Fact]
    public async Task ARejectedMessage_IsRetainedAfterTheGraceTime_AndSentAtTheNextStart()
    {
        using var c = new Case();
        c.ServicesComplete();
        c.Telegram.Outcome = TelegramDocumentOutcome.Rejected;
        await c.CheckAt(45);
        Assert.Equal(0, c.Rig.Stops);
        await c.CheckAt(47);
        Assert.Equal(1, c.Rig.Stops);
        var retained = Path.Combine(c.Rig.Directory, "dashboard-pending-notice.txt");
        Assert.True(File.Exists(retained));

        var next = c.New(c.Rig.Gate(SessionMarkers.Dashboard, new(15, 45)));
        await next.SendRetainedNoticeAsync(default);
        Assert.True(File.Exists(retained));                        // still rejected: kept
        c.Telegram.Outcome = TelegramDocumentOutcome.Sent;
        await next.SendRetainedNoticeAsync(default);
        Assert.False(File.Exists(retained));
        Assert.StartsWith("(delayed) ", c.Telegram.Sent.Last());
    }
}

public class IntentionalStopHealthTests
{
    static ExecutionStateView State(DateTimeOffset heartbeat) => new(1, "test", heartbeat, "2026-10-07", "Running", "null");

    [Fact]
    public void ACompletedExecutionSession_IsNotAnOutage_ButAnythingElseStillIs()
    {
        var options = new ExecutionHealthOptions { Required = true };
        var marker = ShutdownRig.Ist(ShutdownRig.Day, 15, 25, 5);
        var now = ShutdownRig.Ist(ShutdownRig.Day, 15, 28);
        var stopped = ExecutionHealth.Evaluate(State(marker.AddSeconds(-1)), null, now, options, marker);
        Assert.Equal(ExecutionCondition.SessionComplete, stopped.Condition);
        Assert.False(stopped.ShowBanner);
        Assert.Null(new ExecutionAlertTracker(options).Due(stopped));
        // no marker, or a report after it (the service runs again): judged as before
        Assert.Equal(ExecutionCondition.Silent, ExecutionHealth.Evaluate(State(marker.AddSeconds(-1)), null, now, options).Condition);
        Assert.Equal(ExecutionCondition.Silent, ExecutionHealth.Evaluate(State(marker.AddSeconds(20)), null, now, options, marker).Condition);
    }

    [Fact]
    public void TheObserverStoppingAfterItsEarliestTime_IsOutsideTheMonitoredHours()
    {
        var runtime = new AdaptiveObserverRuntimeRow { SessionId = 1, RuntimeStatus = AdaptiveRuntimeStatus.Closed, LastHeartbeatUtc = ShutdownRig.Ist(ShutdownRig.Day, 15, 36) };
        var state = ObserverHealth.Evaluate(runtime, null, ShutdownRig.Ist(ShutdownRig.Day, 15, 40), new ObserverHealthOptions());
        Assert.False(state.IsCritical);
    }
}
