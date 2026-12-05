using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NiftySignal.Persistence;

namespace ResearchDatasetExport;

/// <summary>Constants and helpers shared by every stage. Nothing here touches production behaviour.</summary>
public static class Infra
{
    public const string SpotToken = "26000";       // NiftySignal.Ingestion InstrumentUniverseResolver.NiftySpotToken ("Nifty 50")
    public const string VixToken = "26017";        // InstrumentUniverseResolver.IndiaVixToken
    public const double RiskFreeRate = 0.065;      // Pricing:RiskFreeRate of the Host configuration (appsettings.json), as used by AdaptiveSessionCoordinator for the live session
    public const string SchemaVersion = "research-dataset-v2";
    public const string ConnectionEnv = "ConnectionStrings__NiftySignalDb";

    public static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    public static DateTimeOffset IstTime(DateOnly day, int h, int m, int s = 0) => new DateTimeOffset(day.ToDateTime(new TimeOnly(h, m, s)), Ist).ToUniversalTime();

    public static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string IstText(DateTimeOffset t) => t.ToOffset(Ist).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture);

    public static string UtcText(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The connection string comes from the environment only. It is never printed, logged or written.</summary>
    public static string ConnectionString()
        => Environment.GetEnvironmentVariable(ConnectionEnv) is { Length: > 0 } v
            ? v
            : throw new InvalidOperationException($"Environment variable {ConnectionEnv} is not set (database access is read-only; the value is never printed or stored).");

    /// <summary>A read-only unit of work: one transaction that is switched to READ ONLY before anything else runs, and rolled back at the end.</summary>
    public sealed class ReadOnlyDb : IAsyncDisposable
    {
        public NiftySignalDbContext Db { get; }

        private readonly Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction _tx;

        private ReadOnlyDb(NiftySignalDbContext db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx)
        {
            Db = db;
            _tx = tx;
        }

        public static async Task<ReadOnlyDb> OpenAsync(CancellationToken ct = default)
        {
            var options = new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(ConnectionString(), o => o.CommandTimeout(600)).Options;
            var db = new NiftySignalDbContext(options);
            var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            return new ReadOnlyDb(db, tx);
        }

        public async ValueTask DisposeAsync()
        {
            await _tx.RollbackAsync();
            await _tx.DisposeAsync();
            await Db.DisposeAsync();
        }
    }

    /// <summary>Runs git for the repository this tool was built from: first beside the executable, then in the current directory (the exporter may run from a copied bin folder). Returns "unknown" when neither is a repository.</summary>
    public static string Git(params string[] args)
    {
        foreach (var dir in new[] { Path.GetDirectoryName(typeof(Infra).Assembly.Location)!, Directory.GetCurrentDirectory() })
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = dir };
                foreach (var a in args)
                {
                    psi.ArgumentList.Add(a);
                }

                using var p = System.Diagnostics.Process.Start(psi)!;
                var text = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                if (p.ExitCode == 0)
                {
                    return text;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        return "unknown";
    }

    public static string Sha256File(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s)).ToLowerInvariant();
    }

    public static string Sha256Text(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static void WriteText(string path, string text) => File.WriteAllText(path, text, new UTF8Encoding(false));
}
