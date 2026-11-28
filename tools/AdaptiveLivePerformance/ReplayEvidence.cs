// PRESERVATION of a replay run, and the guard that stops a later prepare / run from destroying an unpreserved one.
//
//   ADAPTIVE_PERF_STAGES=replay-preserve   pg_dump of the replay databases (read-only on the cluster), copies of the run logs and reports, and a SHA-256 manifest
//
//   ADAPTIVE_REPLAY_PGBIN                  folder with pg_dump.exe / pg_restore.exe
//   ADAPTIVE_REPLAY_PGLOG                  scratch cluster log to copy as well (optional)

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NiftySignal.AdaptiveObserverData;

static class ReplayEvidence
{
    const string Folder = "replay-evidence", ManifestName = "manifest.json";
    static readonly string[] Databases = ["replay_ledger", AdaptiveObserverDbContext.DatabaseName, "replay_trading", "replay_observer_priors"];

    sealed record Entry(string Path, long Bytes, string Sha256);

    sealed record Manifest(string Day, DateTimeOffset CreatedAt, string Fingerprint, List<Entry> Files);

    static async Task<bool> ExistsAsync(NpgsqlConnectionStringBuilder admin, string database)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = @n", c);
        cmd.Parameters.AddWithValue("n", database);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }

    /// <summary>Two numbers of the table when it exists, "0:0" when the database or table is absent. Any other failure propagates: what cannot be read is never treated as empty.</summary>
    static async Task<string> PairAsync(NpgsqlConnectionStringBuilder admin, string database, string table, string maxColumn)
    {
        if (!await ExistsAsync(admin, database)) return "0:0";
        var cs = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database, Pooling = false, Options = "-c default_transaction_read_only=on" }.ConnectionString;
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        try
        {
            await using var cmd = new NpgsqlCommand($"SELECT count(*), coalesce(max({maxColumn}), 0) FROM {table}", c) { CommandTimeout = 900 };
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            return $"{r.GetInt64(0)}:{r.GetInt64(1)}";
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return "0:0";
        }
    }

    /// <summary>What a run leaves behind: paper ledger events and the ticks fed to the services. "ledger 0:0; ticks 0:0" means there is nothing to lose.</summary>
    static async Task<string> FingerprintAsync(NpgsqlConnectionStringBuilder admin) =>
        $"ledger {await PairAsync(admin, "replay_ledger", "pev2.pev2_events", "at_utc_ticks")}; ticks {await PairAsync(admin, "replay_trading", "ticks", "\"Id\"")}";

    static string Hash(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    static bool Verifies(string directory, Manifest m) =>
        m.Files.Count > 0 && m.Files.All(f => File.Exists(Path.Combine(directory, f.Path)) && new FileInfo(Path.Combine(directory, f.Path)).Length == f.Bytes && Hash(Path.Combine(directory, f.Path)) == f.Sha256);

    /// <summary>False (with the instruction) when the replay databases hold a run that no verified evidence folder covers. Call before anything is dropped or truncated.</summary>
    public static async Task<bool> MayDestroyAsync(NpgsqlConnectionStringBuilder admin, string outDir)
    {
        var current = await FingerprintAsync(admin);
        if (current == "ledger 0:0; ticks 0:0") return true;
        var root = Path.Combine(outDir, Folder);
        if (Directory.Exists(root))
        {
            foreach (var directory in Directory.GetDirectories(root).OrderByDescending(x => x, StringComparer.Ordinal))
            {
                var path = Path.Combine(directory, ManifestName);
                if (!File.Exists(path)) continue;
                var m = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(path));
                if (m is not null && m.Fingerprint == current && Verifies(directory, m))
                {
                    Console.WriteLine($"Existing run is preserved in {directory}; it may be replaced.");
                    return true;
                }
            }
        }

        Console.Error.WriteLine($"Refusing: the replay databases hold a run ({current}) that is not preserved. Run -Action preserve first; nothing was changed.");
        return false;
    }

    static async Task RunToolAsync(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{exe} did not start");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await output;
        if (process.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(exe)} ended with exit code {process.ExitCode}: {await error}");
    }

    public static async Task<int> PreserveAsync(DateOnly day, NpgsqlConnectionStringBuilder admin, string outDir)
    {
        var bin = Environment.GetEnvironmentVariable("ADAPTIVE_REPLAY_PGBIN") is { Length: > 0 } b ? b : @"C:\Program Files\PostgreSQL\18\bin";
        var before = await FingerprintAsync(admin);
        var directory = Path.Combine(outDir, Folder, $"{day:yyyyMMdd}-{DateTime.Now:yyyyMMdd-HHmmss}");
        if (Directory.Exists(directory)) { Console.Error.WriteLine($"{directory} already exists."); return 1; }
        Directory.CreateDirectory(directory);

        foreach (var database in Databases)
        {
            if (!await ExistsAsync(admin, database)) { Console.WriteLine($"{database}: not present"); continue; }
            var file = Path.Combine(directory, database + ".dump");
            await RunToolAsync(Path.Combine(bin, "pg_dump.exe"), "-w", "-Fc", "-h", admin.Host!, "-p", admin.Port.ToString(), "-U", admin.Username!, "-f", file, database);
            await RunToolAsync(Path.Combine(bin, "pg_restore.exe"), "--list", file);          // the archive is readable
            Console.WriteLine($"{database}: {new FileInfo(file).Length:N0} bytes");
        }

        void Copy(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);       // logs may still be open
            using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
            source.CopyTo(target);
        }

        var logs = Path.Combine(outDir, "replay");
        if (Directory.Exists(logs))
            foreach (var file in Directory.GetFiles(logs, "*", SearchOption.AllDirectories)) Copy(file, Path.Combine(directory, "replay", Path.GetRelativePath(logs, file)));
        if (Environment.GetEnvironmentVariable("ADAPTIVE_REPLAY_PGLOG") is { Length: > 0 } pgLog && File.Exists(pgLog)) Copy(pgLog, Path.Combine(directory, "pg.log"));

        var after = await FingerprintAsync(admin);
        if (after != before) { Console.Error.WriteLine($"The databases changed while they were being preserved ({before} -> {after}). Stop the replay and preserve again; this folder is not marked complete."); return 1; }

        var files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => new Entry(Path.GetRelativePath(directory, f), new FileInfo(f).Length, Hash(f))).ToList();
        await File.WriteAllTextAsync(Path.Combine(directory, ManifestName), JsonSerializer.Serialize(new Manifest(day.ToString("yyyy-MM-dd"), DateTimeOffset.Now, before, files), new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PRESERVED {files.Count} file(s), {before}\n{directory}");
        return 0;
    }
}
