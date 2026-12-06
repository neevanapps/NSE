using Microsoft.Extensions.Configuration;
using Serilog;
using Xunit;

namespace NiftySignal.Tests.Reliability;

/// <summary>NSE Improvement Plan 7.5: every service's shipped appsettings produces a rolling plain-text log AND a rolling structured (JSON) log tagged with its Application.</summary>
public sealed class StructuredLogConfigTests(Xunit.Abstractions.ITestOutputHelper output)
{
    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "NiftySignal.Host", "appsettings.json"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    [Theory]
    [InlineData("NiftySignal.Host", "Host")]
    [InlineData("NiftySignal.Observer", "Observer")]
    [InlineData("NiftySignal.ExecutionService", "Execution")]
    [InlineData("NiftySignal.Dashboard", "Dashboard")]
    public void ShippedConfig_WritesTextAndJsonRollingLogs(string project, string application)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nsl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var json = File.ReadAllText(Path.Combine(Root(), project, "appsettings.json"));
            // redirect the relative log paths into the temp folder; everything else is the shipped configuration
            json = json.Replace("\"path\": \"logs/", "\"path\": \"" + dir.Replace("\\", "/") + "/");
            var cfg = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build();
            using (var log = new LoggerConfiguration().ReadFrom.Configuration(cfg).CreateLogger())
                log.Information("probe {Value}", 42);
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
            var text = files.Single(f => f.EndsWith(".log"));
            var structured = files.Single(f => f.EndsWith(".json"));
            Assert.Contains("probe 42", File.ReadAllText(text));
            var line = File.ReadAllLines(structured).Single(l => l.Contains("probe"));
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            Assert.Equal("Information", doc.RootElement.GetProperty("Level").GetString());
            Assert.Equal(application, doc.RootElement.GetProperty("Properties").GetProperty("Application").GetString());
            Assert.Equal(42, doc.RootElement.GetProperty("Properties").GetProperty("Value").GetInt32());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("NiftySignal.Host")]
    [InlineData("NiftySignal.Observer")]
    [InlineData("NiftySignal.ExecutionService")]
    [InlineData("NiftySignal.Dashboard")]
    public void ShippedConfig_KeepsErrorsAndExceptionsVisible_CarriesCorrelationProperties_AndNeverLogsHttpClientUrls(string project)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nsl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var json = File.ReadAllText(Path.Combine(Root(), project, "appsettings.json"));
            json = json.Replace("\"path\": \"logs/", "\"path\": \"" + dir.Replace("\\", "/") + "/");
            var cfg = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build();
            using (var log = new LoggerConfiguration().ReadFrom.Configuration(cfg).CreateLogger())
            {
                // the typed-client HTTP logger would carry the bot URL (and token): its category starts with System.Net.Http and is held at Warning
                log.ForContext("SourceContext", "System.Net.Http.HttpClient.ITelegramTextSender.ClientHandler").Information("Sending HTTP request POST https://api.telegram.org/bot123:SECRETTOKEN/sendMessage");
                log.ForContext("SourceContext", "Microsoft.EntityFrameworkCore.Database.Command").Information("Executed DbCommand");
                using (Serilog.Context.LogContext.PushProperty("PositionId", "P-1"))
                    log.Error(new InvalidOperationException("boom"), "ProtectionEpisode failed for {StrategyId} {PositionId}", "S01", "P-1");
            }

            var all = string.Join("\n", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
            Assert.DoesNotContain("SECRETTOKEN", all);
            Assert.DoesNotContain("Executed DbCommand", all);
            var structured = Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories).Single();
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllLines(structured).Single(l => l.Contains("ProtectionEpisode failed")));
            Assert.Equal("Error", doc.RootElement.GetProperty("Level").GetString());
            Assert.Contains("boom", doc.RootElement.GetProperty("Exception").GetString());
            Assert.Equal("P-1", doc.RootElement.GetProperty("Properties").GetProperty("PositionId").GetString());
            Assert.Equal("S01", doc.RootElement.GetProperty("Properties").GetProperty("StrategyId").GetString());
            Assert.Contains("InvalidOperationException", File.ReadAllText(Directory.GetFiles(dir, "*.log", SearchOption.AllDirectories).Single()));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TheDiskBound_IsFinite_PerSink_AndDocumented()
    {
        // 30 retained files x 256 MiB per sink: the hard ceiling per sink and per application (two sinks); real daily volumes are far below it
        foreach (var project in new[] { "NiftySignal.Host", "NiftySignal.Observer", "NiftySignal.ExecutionService", "NiftySignal.Dashboard" })
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), project, "appsettings.json")), new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
            var sinks = doc.RootElement.GetProperty("Serilog").GetProperty("WriteTo").EnumerateArray().Where(w => w.GetProperty("Name").GetString() == "File").ToList();
            Assert.Equal(2, sinks.Count);
            foreach (var sink in sinks)
            {
                var args = sink.GetProperty("Args");
                Assert.InRange(args.GetProperty("retainedFileCountLimit").GetInt32(), 1, 30);
                Assert.InRange(args.GetProperty("fileSizeLimitBytes").GetInt64(), 1, 268_435_456L);
                Assert.True(args.GetProperty("rollOnFileSizeLimit").GetBoolean());
            }
        }
    }

    [Fact]
    public void BothSinks_HandleAHeavyDay_WithinAGenerousBudget_AndStayUnderTheSizeCap()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nsl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var json = File.ReadAllText(Path.Combine(Root(), "NiftySignal.ExecutionService", "appsettings.json")).Replace("\"path\": \"logs/", "\"path\": \"" + dir.Replace("\\", "/") + "/");
            var cfg = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build();
            const int events = 50_000;                                                      // a single Execution day is ~10 strategies x ~750 bars of decision lines plus protection lines: far fewer
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using (var log = new LoggerConfiguration().ReadFrom.Configuration(cfg).CreateLogger())
                for (var i = 0; i < events; i++) log.Information("TradeDecision bar={Bar} strategy={Strategy} verdict={Verdict}", i, "S01", "NoSignal");
            sw.Stop();
            var bytes = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            output.WriteLine($"logging: {events} events through the text and JSON sinks in {sw.ElapsedMilliseconds} ms ({sw.Elapsed.TotalMilliseconds * 1000d / events:0.0} us/event), {bytes / 1024d / 1024d:0.0} MiB written");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"{sw.Elapsed}");
            Assert.All(Directory.GetFiles(dir, "*", SearchOption.AllDirectories), f => Assert.True(new FileInfo(f).Length <= 268_435_456L));
        }
        finally { Directory.Delete(dir, true); }
    }
}
