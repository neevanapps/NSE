using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NiftySignal.Domain;
using NiftySignal.ExecutionService;
using NiftySignal.Notifications;
using Serilog;

// A Windows Service starts in C:\Windows\System32: relative paths (logs, strategy files) are resolved against the exe's folder.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);

// the file sink here keeps a failure that happens before the host is configured (a Windows service has no console)
Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Console()
    .WriteTo.File("logs/niftysignal-execution-startup-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
    .CreateBootstrapLogger();

// read-only report: --export-avg5-pairs <from yyyy-MM-dd IST> <to yyyy-MM-dd IST, exclusive> <output.csv>; reads the ledger, writes only the CSV, starts no service
if (args is ["--export-avg5-pairs", var fromText, var toText, var csvPath])
{
    var cfg = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false).AddJsonFile("appsettings.Local.json", optional: true).Build();
    var ist = TimeSpan.FromHours(5.5);
    var from = new DateTimeOffset(DateTime.ParseExact(fromText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ist);
    var to = new DateTimeOffset(DateTime.ParseExact(toText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ist);
    var setup = ExecutionSetup.Load(ExecutionServiceOptions.Bind(cfg), AppContext.BaseDirectory);
    var originals = setup.Strategies.Select(s => s.Config.Avg5Parent).Where(p => p is not null).Select(p => p!).Distinct();
    var ledger = cfg.GetConnectionString("TradingPaperLive") ?? throw new InvalidOperationException("ConnectionStrings:TradingPaperLive is not set.");
    await using var db = Npgsql.NpgsqlDataSource.Create(new Npgsql.NpgsqlConnectionStringBuilder(ledger) { Timeout = 5, CommandTimeout = 30 }.ConnectionString);
    var rows = await NiftySignal.PaperEngineV2.Data.Avg5PairingReport.ReadAsync(new NiftySignal.PaperEngineV2.Data.PostgresEventStore(db), from, to, originals, CancellationToken.None);
    await File.WriteAllTextAsync(csvPath, NiftySignal.PaperEngineV2.Data.Avg5PairingReport.ToCsv(rows));
    Console.WriteLine($"{rows.Count} original trade(s): {rows.Count(r => r.Status.StartsWith("Paired"))} paired, {rows.Count(r => r.Status == "UnmatchedOriginal")} unmatched -> {csvPath}");
    return;
}

// read-only: --list-strategies prints one JSON object per strategy file of the configured strategy folder (identity, version, enabled, config hash, quantity, capital, risk, AVG5 parent); no database, no service
if (args is ["--list-strategies"])
{
    var cfg = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false).AddJsonFile("appsettings.Local.json", optional: true).Build();
    var setup = ExecutionSetup.Load(ExecutionServiceOptions.Bind(cfg), AppContext.BaseDirectory);
    foreach (var c in setup.Strategies.Select(s => s.Config).Concat(setup.Disabled).OrderBy(c => c.Identity.StrategyId, StringComparer.Ordinal))
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { id = c.Identity.StrategyId, version = c.Identity.Version, enabled = c.Enabled, hash = c.Identity.Hash, lots = c.Lots, capital = c.VirtualCapital, maxDailyTrades = c.Risk.MaxDailyTrades, maxDailyLoss = c.Risk.MaxDailyLoss, avg5Parent = c.Avg5Parent }));
    return;
}

try
{
    // the post-deploy verification looks for this line: it proves which source revision the running process was built from
    var build = BuildIdentity.Current();
    Log.Information("Build identity: {SourceBranch} @ {CommitSha}, build UTC {BuildUtc}", build.SourceBranch, build.CommitSha, build.BuildUtc);

    var builder = Host.CreateApplicationBuilder(args);
    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
    builder.Services.AddWindowsService(o => o.ServiceName = "NiftySignalExecution");
    builder.Services.AddSerilog((services, configuration) => configuration.ReadFrom.Configuration(builder.Configuration).ReadFrom.Services(services).Enrich.FromLogContext());
    builder.Services.Configure<TelegramOptions>(builder.Configuration.GetSection(TelegramOptions.SectionName));
    builder.Services.AddHttpClient<ITelegramTextSender, TelegramTextSender>(c => c.Timeout = TimeSpan.FromSeconds(10));
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton(ExecutionServiceOptions.Bind(builder.Configuration));
    var shutdown = SessionShutdownOptions.Bind(k => builder.Configuration[$"{SessionShutdownOptions.SectionName}:{k}"], new TimeOnly(15, 25));
    shutdown.RemoveOwnMarker(SessionMarkers.Execution, TimeProvider.System);
    builder.Services.AddExecutionService(shutdown);
    await builder.Build().RunAsync();
}
catch (OperationCanceledException)
{
    // a service stop that arrives while the host is still shutting down: not a failure, so no exit code that would restart the service
}
catch (Exception ex)
{
    Log.Fatal(ex, "NiftySignalExecution terminated unexpectedly");
    Environment.ExitCode = 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
