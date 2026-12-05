using NiftySignal.AdaptiveObserverData;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NiftySignal.Dashboard.Components;
using NiftySignal.Dashboard.Hubs;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain;
using NiftySignal.Domain.Configuration;
using NiftySignal.Ingestion.FlatTrade;
using NiftySignal.Ingestion.FlatTrade.Connectivity;
using NiftySignal.Persistence;
using NiftySignal.VolumeBarData;
using Npgsql;
using NiftySignal.Notifications;
using Serilog;

Environment.SetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH", Path.Combine(AppContext.BaseDirectory, ".playwright-browsers"));
if (args.Contains("--install-screenshot-browser"))
{
    // ExecutablePath is version-specific: retain a matching install, install again on upgrade.
    using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
    if (File.Exists(playwright.Chromium.ExecutablePath))
    {
        Console.WriteLine("Screenshot Chromium already installed for this Playwright version.");
        return;
    }
    Environment.ExitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);
    return;
}

// Windows Services start with their working directory at C:\Windows\System32, not the
// exe's own folder -- any future relative path (log files, etc.) would silently land there
// without this. Cheap insurance; see NiftySignal.Host/Program.cs for where this actually
// bit us (Serilog's file sink).
Directory.SetCurrentDirectory(AppContext.BaseDirectory);

Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Console()
    // keeps a failure that happens before the host is configured (a Windows service has no console)
    .WriteTo.File("logs/niftysignal-dashboard-startup-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
    .CreateBootstrapLogger();
// records a crash on any thread; it does not handle it: the process still terminates
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Log.Fatal(e.ExceptionObject as Exception, "NiftySignalDashboard unhandled exception (terminating: {Terminating})", e.IsTerminating);
    if (e.IsTerminating) Log.CloseAndFlush();
};

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

builder.Services.AddWindowsService(options => options.ServiceName = "NiftySignalDashboard");
// the same daily rolling file logging as the other three services (levels and path: the "Serilog" section)
builder.Services.AddSerilog((services, configuration) => configuration.ReadFrom.Configuration(builder.Configuration).ReadFrom.Services(services).Enrich.FromLogContext());

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Host -> Dashboard live push (see Hubs/MarketDataHub.cs). Browsers never connect to this
// hub directly -- only Host does, as a SignalR client.
builder.Services.AddSignalR();

// Historical market replay (Replay:Enabled, off by default): a simulated clock for the live pages, over the replay's own scratch databases only. Refuses to start on anything else.
var replay = ReplayMode.Register(builder.Services, builder.Configuration);

// Factory, not AddDbContext: Blazor Server runs sibling components' OnInitializedAsync
// concurrently within one circuit, and they'd otherwise share one scoped DbContext
// instance -- two components touching it at once throws (DbContext isn't thread-safe).
// Each component creates its own short-lived context per operation instead.
builder.Services.AddDbContextFactory<NiftySignalDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("NiftySignalDb")));

// Read-only view of the live PAPER trading ledger (the "trading" schema). Registered only when its connection string exists; the connection itself is opened
// read-only, so this process cannot change the ledger even by mistake. There is no write path and no broker/order code behind this registration.
{
    var paperLiveConnection = builder.Configuration.GetConnectionString("TradingPaperLive");
    if (!replay && !string.IsNullOrWhiteSpace(paperLiveConnection))        // the replay ledger holds only the pev2 schema
    {
        var readOnly = new NpgsqlConnectionStringBuilder(paperLiveConnection) { Options = "-c default_transaction_read_only=on" }.ConnectionString;
        builder.Services.AddDbContextFactory<NiftySignal.Trading.Data.TradingDbContext>(options =>
            options.UseNpgsql(readOnly, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", NiftySignal.Trading.Data.TradingDbContext.SchemaName)));
    }
}

// Read-only view of the NPT1 M1 producer's own schema (npt1m1) on the same paper-live database: stream health only; absent or unreadable it simply shows nothing.
{
    var paperLiveConnection = builder.Configuration.GetConnectionString("TradingPaperLive");
    if (!replay && !string.IsNullOrWhiteSpace(paperLiveConnection))
    {
        var readOnly = new NpgsqlConnectionStringBuilder(paperLiveConnection) { Options = "-c default_transaction_read_only=on" }.ConnectionString;
        builder.Services.AddDbContextFactory<NiftySignal.Npt1M1.Data.Npt1M1DbContext>(options =>
            options.UseNpgsql(readOnly, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", NiftySignal.Npt1M1.Data.Npt1M1DbContext.Schema)));
    }
}

// Paper Engine V2 SHADOW view (schema "pev2", same paper-live database): registered only when the connection string exists; read-only connection, SELECT-only service. When V2 is not installed the Home section says so.
{
    var v2Connection = builder.Configuration.GetConnectionString("TradingPaperLive");
    if (!string.IsNullOrWhiteSpace(v2Connection))
        builder.Services.AddSingleton(sp => new PaperEngineV2DataService(v2Connection, sp.GetService<PollingFailureLogger>()));
}

builder.Services.AddSingleton<Npt1LiveQuotes>();
builder.Services.AddSingleton(sp => new PaperLiveDataService(sp.GetService<IDbContextFactory<NiftySignal.Trading.Data.TradingDbContext>>(), null, sp.GetService<IDbContextFactory<NiftySignal.Npt1M1.Data.Npt1M1DbContext>>(), sp.GetService<PollingFailureLogger>()));

// Phase F of docs/LIVE_PARITY_PLAN.md: same separate-database override NiftySignal.Host's own
// VolumeBarDbContext registration already uses (see NiftySignal.Host/Program.cs) -- same
// server/credentials as NiftySignalDb, different Database= override
// (VolumeBarPopulator.VolumeBarDatabaseName). Read-only from this Dashboard's side: the
// /live-options-score page never writes to it. Factory, not AddDbContext, for the same
// concurrent-sibling-component reason NiftySignalDbContext above already documents.
builder.Services.AddDbContextFactory<VolumeBarDbContext>(options =>
{
    var baseConnectionString = builder.Configuration.GetConnectionString("NiftySignalDb")
        ?? throw new InvalidOperationException("ConnectionStrings:NiftySignalDb is not set.");
    var volumeBarConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
    {
        Database = VolumeBarPopulator.VolumeBarDatabaseName,
    }.ConnectionString;
    options.UseNpgsql(volumeBarConnectionString);
});

builder.Services.AddDbContextFactory<AdaptiveObserverDbContext>(options =>
{
    var baseConnectionString = builder.Configuration.GetConnectionString("NiftySignalDb")
        ?? throw new InvalidOperationException("ConnectionStrings:NiftySignalDb is not set.");
    var adaptiveConnectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
    {
        Database = AdaptiveObserverDbContext.DatabaseName,
    }.ConnectionString;
    options.UseNpgsql(adaptiveConnectionString);
});

builder.Services.Configure<FlatTradeOptions>(builder.Configuration.GetSection(FlatTradeOptions.SectionName));
builder.Services.Configure<PricingOptions>(builder.Configuration.GetSection(PricingOptions.SectionName));
// Authenticated broker traffic (token exchange, option chain) goes through the shared transport (FlatTrade:Proxy).
builder.Services.AddFlatTradeBrokerClient();
// Replay: configured after the broker client so that this handler wins (the shared transport refuses in replay as well).
if (replay) builder.Services.AddHttpClient<FlatTradeAuthClient>().ConfigurePrimaryHttpMessageHandler(() => new ReplayBlockedHandler());
builder.Services.AddSingleton<FlatTradeConnectivityStore>();

builder.Services.AddSingleton<LiveDataService>();
builder.Services.AddSingleton<AdaptiveObserverDataService>();
builder.Services.AddSingleton<AdaptiveQuoteAsOfService>();
builder.Services.AddSingleton<VixSummaryService>();
builder.Services.AddSingleton<PollingFailureLogger>();
builder.Services.AddSingleton<AdaptiveBarProgressService>();
builder.Services.AddSingleton<AdaptiveResearchService>();
// Read-only agent feed (GET /api/agent/snapshot on loopback + <AgentFeed:RootDirectory>/agent-feed/yyyy-MM-dd.jsonl). A projection of the same adaptive rows the grids render; no Host, trading or write path.
builder.Services.Configure<AgentFeedOptions>(builder.Configuration.GetSection(AgentFeedOptions.SectionName));
builder.Services.AddSingleton<AgentSnapshotService>();
builder.Services.AddHostedService<AgentFeedWriter>();

// Composite Market State (shadow only, disabled by default: MarketState:Enabled). Reads persisted completed-bar publications read-only; appends to its own JSONL journal; no trading rule reads it.
builder.Services.Configure<NiftySignal.Dashboard.Services.MarketState.MarketStateOptions>(builder.Configuration.GetSection(NiftySignal.Dashboard.Services.MarketState.MarketStateOptions.Section));
builder.Services.AddSingleton<NiftySignal.Dashboard.Services.MarketState.MarketStateStore>();
builder.Services.AddHostedService<NiftySignal.Dashboard.Services.MarketState.MarketStateService>();
builder.Services.Configure<AdaptiveScreenshotOptions>(builder.Configuration.GetSection(AdaptiveScreenshotOptions.SectionName));
builder.Services.Configure<TelegramOptions>(builder.Configuration.GetSection(TelegramOptions.SectionName));
builder.Services.AddSingleton<IAdaptiveScreenshotRenderer, AdaptiveScreenshotRenderer>();
builder.Services.AddSingleton<ITelegramDocumentSender>(sp =>
{
    // No HTTP logging handler: request URLs contain the bot token. Optional loopback emulator is Development-only.
    Uri? emulator = null;
    var testUrl = builder.Configuration["AdaptiveScreenshotValidationApiUrl"];
    if (builder.Environment.IsDevelopment() && !string.IsNullOrEmpty(testUrl))
    {
        emulator = new Uri(testUrl);
        if (!emulator.IsLoopback || emulator.Scheme != "http") throw new InvalidOperationException("Validation API must be loopback HTTP.");
    }
    return new TelegramDocumentSender(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(30) },
        sp.GetRequiredService<IOptions<TelegramOptions>>(), emulator);
});
builder.Services.AddSingleton<AdaptiveScreenshotProcessor>();
builder.Services.AddSingleton<ScreenshotCycleState>();
builder.Services.AddHostedService<AdaptiveScreenshotWorker>();

var shutdown = SessionShutdownOptions.Bind(k => builder.Configuration[$"{SessionShutdownOptions.SectionName}:{k}"], new TimeOnly(15, 45));

// Critical Observer alerts. The watcher lives here, outside the Host process it watches.
builder.Services.Configure<ObserverHealthOptions>(builder.Configuration.GetSection(ObserverHealthOptions.SectionName));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new ObserverHealthMonitor(
    sp.GetRequiredService<AdaptiveObserverDataService>(),
    // No HTTP logging handler: request URLs contain the bot token.
    new TelegramTextSender(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(15) },
        sp.GetRequiredService<IOptions<TelegramOptions>>()),
    sp.GetRequiredService<IOptions<ObserverHealthOptions>>(),
    sp.GetService<ReplayDashboardClock>()?.AsTimeProvider ?? sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<ObserverHealthMonitor>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<ObserverHealthMonitor>());

// The paper execution service is watched from here too: a dead or hung service cannot report itself.
builder.Services.Configure<ExecutionHealthOptions>(builder.Configuration.GetSection(ExecutionHealthOptions.SectionName));
builder.Services.AddSingleton(sp =>
{
    var ledger = sp.GetService<PaperEngineV2DataService>();
    return new ExecutionHealthMonitor(
        ledger is null ? null : ledger.ReadExecutionStateAsync,
        new TelegramTextSender(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(15) },
            sp.GetRequiredService<IOptions<TelegramOptions>>()),
        sp.GetRequiredService<IOptions<ExecutionHealthOptions>>(),
        sp.GetService<ReplayDashboardClock>()?.AsTimeProvider ?? sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<ExecutionHealthMonitor>>(),
        day => SessionMarkers.Read(shutdown.MarkerDirectory, SessionMarkers.Execution, day)?.CompletedAtUtc);
});
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExecutionHealthMonitor>());

// Automatic end-of-session shutdown of the Dashboard (off by default, independent of the other services' switch; leave it off to review after market hours). Never in replay.
if (shutdown.Enabled && !replay)
{
    var own = DashboardShutdownOptions.Bind(k => builder.Configuration[$"{SessionShutdownOptions.SectionName}:{k}"]);
    builder.Services.AddHostedService(sp =>
    {
        var shots = sp.GetRequiredService<IOptions<AdaptiveScreenshotOptions>>().Value;
        var chat = sp.GetRequiredService<IOptions<TelegramOptions>>().Value;
        var producing = shots.Enabled && !string.IsNullOrWhiteSpace(chat.BotToken) && !string.IsNullOrWhiteSpace(chat.ChatId);
        var observer = sp.GetRequiredService<IDbContextFactory<AdaptiveObserverDbContext>>();
        var clock = sp.GetRequiredService<TimeProvider>();
        var logger = sp.GetRequiredService<ILogger<DashboardSessionShutdownService>>();
        return new DashboardSessionShutdownService(
            new SessionShutdownGate(shutdown, SessionMarkers.Dashboard, clock, sp.GetRequiredService<IHostApplicationLifetime>().StopApplication, text => logger.LogWarning("{SessionShutdown}", text)),
            own,
            new TelegramTextSender(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(15) },
                sp.GetRequiredService<IOptions<TelegramOptions>>()),
            clock,
            sp.GetRequiredService<ScreenshotCycleState>(),
            producing ? (day, ct) => DashboardSessionShutdownService.ReadBacklogAsync(observer, day, ct) : null,
            logger);
    });
}

// Single-user cookie auth (2026-09-05) -- see DashboardAuthOptions for why this is deliberately
// minimal. Sliding expiration so a phone left on the dashboard doesn't get logged out mid-session.
builder.Services.Configure<DashboardAuthOptions>(builder.Configuration.GetSection(DashboardAuthOptions.SectionName));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.LogoutPath = "/auth/logout";
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
    })
    .AddCookie(AdaptiveScreenshotRenderer.AuthenticationScheme, options =>
    {
        options.LoginPath = "/login";
        options.Cookie.Name = ".NiftySignal.AdaptiveCapture";
        options.Cookie.Path = "/adaptive-screenshot";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.ExpireTimeSpan = TimeSpan.FromMinutes(2);
        options.SlidingExpiration = false;
    });
builder.Services.AddAuthorization(options => options.AddPolicy("AdaptiveScreenshotRead", policy =>
    policy.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme, AdaptiveScreenshotRenderer.AuthenticationScheme)
        .RequireAuthenticatedUser()));
builder.Services.AddCascadingAuthenticationState();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
// 7.7: redirect only where an HTTPS endpoint exists; on the plain-HTTP localhost deployment the middleware could only log a warning per request
if (HttpsEndpoint.IsConfigured(app.Configuration)) app.UseHttpsRedirection();
else app.Logger.LogInformation("HTTPS redirection is not enabled: the Dashboard has no HTTPS endpoint configured (Urls={Urls})", app.Configuration["Urls"]);

app.UseAuthentication();
app.UseAuthorization();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Deliberately NOT behind RequireAuthorization: Host connects to this hub as an
// unauthenticated SignalR client to push ticks, so gating it would silently kill live
// ingestion into the dashboard. The hub is only reachable on the VM's own network anyway --
// no public firewall rule exposes this port.
app.MapHub<MarketDataHub>("/hubs/market-data");

// Read-only agent feed: loopback callers only, deliberately outside the cookie login (see AgentFeedEndpoint).
AgentFeedEndpoint.Map(app);

// Static form POST rather than an interactive component: a Blazor circuit can't write an auth
// cookie (response headers are already flushed by the time component code runs).
app.MapPost("/auth/login", async (HttpContext context, IAntiforgery antiforgery, IOptions<DashboardAuthOptions> auth) =>
{
    // Validated explicitly -- the antiforgery middleware only auto-validates endpoints that
    // opt in via [FromForm] binding metadata, which reading the form directly doesn't do.
    await antiforgery.ValidateRequestAsync(context);

    var form = await context.Request.ReadFormAsync();
    if (!auth.Value.Matches(form["username"], form["password"]))
    {
        return Results.Redirect("/login?failed=true");
    }

    var identity = new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, auth.Value.Username)],
        CookieAuthenticationDefaults.AuthenticationScheme);

    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    return Results.Redirect("/");
});

app.MapPost("/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    await antiforgery.ValidateRequestAsync(context);
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
});

try
{
    app.Run();
}
catch (OperationCanceledException)
{
    // WindowsServiceLifetime.StopAsync throws this when the Windows Service stop request
    // arrives while the host is still mid-shutdown -- benign (the service does stop cleanly
    // immediately after), but otherwise escapes as an unhandled exception and gets logged as
    // an Application Error / WER crash in Event Viewer on every single stop.
}
catch (Exception ex)
{
    Log.Fatal(ex, "NiftySignalDashboard terminated unexpectedly");
    throw;
}
finally
{
    Log.CloseAndFlush();
}
