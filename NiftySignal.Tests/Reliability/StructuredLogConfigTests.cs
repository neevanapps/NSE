using Microsoft.Extensions.Configuration;
using Serilog;
using Xunit;

namespace NiftySignal.Tests.Reliability;

/// <summary>NSE Improvement Plan 7.5: every service's shipped appsettings produces a rolling plain-text log AND a rolling structured (JSON) log tagged with its Application.</summary>
public sealed class StructuredLogConfigTests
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
}
