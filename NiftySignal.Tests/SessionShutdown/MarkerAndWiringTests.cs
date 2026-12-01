using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NiftySignal.Domain;
using NiftySignal.ExecutionService;
using NiftySignal.Notifications;
using NiftySignal.Tests.PaperEngineV2;
using NiftySignal.Tests.Trading.Data;
using Rig = NiftySignal.Tests.PaperEngineV2.ExecutionServicePostgresTests.Rig;

namespace NiftySignal.Tests.SessionShutdown;

public class RestartMarkerTests
{
    static SessionShutdownOptions Options(ShutdownRig rig, bool enabled) => new() { Enabled = enabled, MarkerDirectory = rig.Directory };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStartingService_RemovesOnlyItsOwnMarkerOfToday(bool enabled)
    {
        using var rig = new ShutdownRig();
        rig.At(15, 27);
        Options(rig, enabled).RemoveOwnMarker(SessionMarkers.Execution, rig.Time);       // no folder yet: nothing to do
        var yesterday = new SessionMarker(SessionMarkers.Execution, ShutdownRig.Day.AddDays(-1), rig.Time.Now, "test", "test");
        SessionMarkers.Write(rig.Directory, yesterday);
        rig.Mark(SessionMarkers.Execution, rig.Time.Now);
        rig.Mark(SessionMarkers.Host, rig.Time.Now);

        Options(rig, enabled).RemoveOwnMarker(SessionMarkers.Execution, rig.Time);
        Options(rig, enabled).RemoveOwnMarker(SessionMarkers.Execution, rig.Time);

        Assert.Null(SessionMarkers.Read(rig.Directory, SessionMarkers.Execution, ShutdownRig.Day));
        Assert.NotNull(SessionMarkers.Read(rig.Directory, SessionMarkers.Execution, yesterday.TradeDate));
        Assert.NotNull(SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day));
    }

    [Fact]
    public void AMarkerThatCannotBeRemoved_StopsAnEnabledStartup()
    {
        using var rig = new ShutdownRig();
        rig.At(9, 0);
        rig.Mark(SessionMarkers.Host, rig.Time.Now);
        using var held = new FileStream(Path.Combine(rig.Directory, "host-2026-10-07.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<IOException>(() => Options(rig, true).RemoveOwnMarker(SessionMarkers.Host, rig.Time));
        Options(rig, false).RemoveOwnMarker(SessionMarkers.Host, rig.Time);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{\"Service\":\"observer\",\"TradeDate\":\"2026-10-07\"}")]
    [InlineData("{\"Service\":\"host\",\"TradeDate\":\"2026-10-06\"}")]
    public void AnIncompleteOrMismatchedMarker_ProvesNothing(string content)
    {
        using var rig = new ShutdownRig();
        Directory.CreateDirectory(rig.Directory);
        File.WriteAllText(Path.Combine(rig.Directory, "host-2026-10-07.json"), content);
        Assert.Null(SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day));
    }

    [Theory]
    [InlineData("NiftySignal.Host", "RemoveOwnMarker(SessionMarkers.Host", "AddHostSessionShutdown(shutdown)")]
    [InlineData("NiftySignal.ExecutionService", "RemoveOwnMarker(SessionMarkers.Execution", "AddExecutionService(shutdown)")]
    [InlineData("NiftySignal.Observer", "RemoveOwnMarker(SessionMarkers.Observer", "StopApplication")]
    public void TheServicePrograms_RemoveTheirMarkerAtStartup_AndRegisterTheStop(string project, string removal, string registration)
    {
        var program = File.ReadAllText(Path.Combine(TradingModelTests.RepoRoot(), project, "Program.cs"));
        Assert.Contains(removal, program);
        Assert.Contains(registration, program);
    }
}

/// <summary>The real execution service loop in a real Generic Host, on the real ledger schema; only the Observer's data is supplied by the test.</summary>
[Collection("PostgresTradingTests")]
public class ExecutionWorkerShutdownWiringTests
{
    [NiftySignal.Tests.Trading.Data.PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheServiceLoop_StopsTheHost_OnlyWhenTheSessionIsComplete(bool complete)
    {
        await using var ledger = await Rig.CreateAsync();
        using var rig = new ShutdownRig();
        var feed = new ExecutionServicePostgresTests.FakeFeed();
        if (!complete) feed.Session = null;                        // no Observer session for today: never complete
        var connection = PostgresTestDatabase.ConnectionString!;
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:NiftySignalDb"] = connection, ["ConnectionStrings:TradingPaperLive"] = connection });
        builder.Services.AddSingleton<TimeProvider>(rig.Time);
        builder.Services.AddSingleton<ITelegramTextSender>(new RecordingTelegram());
        builder.Services.AddSingleton(new ExecutionServiceOptions
        {
            Enabled = true, StrategyDirectory = "paper-engine-v2-strategies/execution-service", CostScheduleVersion = "npt1-frozen-fees-v1", BrokeragePerOrder = 0m, LiveMarksEnabled = false,
        });
        builder.Services.AddSingleton<Func<IExecutionFeed>>(() => feed);
        builder.Services.AddExecutionService(new SessionShutdownOptions { Enabled = true, EarliestShutdownIst = new(15, 25), MarkerDirectory = rig.Directory, PollInterval = TimeSpan.FromSeconds(1) });
        using var host = builder.Build();
        rig.At(9, 0);
        feed.Observer = feed.Observer with { HeartbeatUtc = rig.Time.Now };
        await host.StartAsync();
        var stopped = host.WaitForShutdownAsync();
        await Task.Delay(2000);
        Assert.False(stopped.IsCompleted);

        rig.At(15, 25);
        if (complete)
        {
            await stopped.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(SessionMarkers.Read(rig.Directory, SessionMarkers.Execution, ShutdownRig.Day));
        }
        else
        {
            await Task.Delay(4000);
            Assert.False(stopped.IsCompleted);
            Assert.Null(SessionMarkers.Read(rig.Directory, SessionMarkers.Execution, ShutdownRig.Day));
            await host.StopAsync();
        }
    }
}
