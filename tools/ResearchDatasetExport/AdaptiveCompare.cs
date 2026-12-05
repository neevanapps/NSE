using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;

namespace ResearchDatasetExport;

/// <summary>
/// Optional, read-only comparison with persisted <c>adaptive-fixed13650-v1</c> sessions of a local adaptive-observer database (default name <c>niftysignal_adaptive_observer</c>, override with
/// <c>NIFTY_ADAPTIVE_DB</c>). Skipped with a note when the database or a persisted fixed-clock session for the date does not exist.
/// </summary>
public static class AdaptiveCompare
{
    public const string DefaultDatabase = "niftysignal_adaptive_observer";

    private static string WithDatabase(string database)
    {
        var b = new NpgsqlConnectionStringBuilder(Infra.ConnectionString()) { Database = database };
        return b.ConnectionString;
    }

    public static async Task<List<string>> ListDatabasesAsync()
    {
        await using var conn = new NpgsqlConnection(WithDatabase("postgres"));
        await conn.OpenAsync();
        await using (var ro = new NpgsqlCommand("SET default_transaction_read_only = on", conn))
        {
            await ro.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand("SELECT datname FROM pg_database WHERE datistemplate = false ORDER BY datname", conn);
        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>Returns (checks, note). The note explains a skip.</summary>
    public static async Task<(List<(string Name, bool Ok, string Detail)> Checks, string? Skip)> CompareAsync(ExportResult r, DateOnly day)
    {
        var checks = new List<(string, bool, string)>();
        var name = Environment.GetEnvironmentVariable("NIFTY_ADAPTIVE_DB") is { Length: > 0 } e ? e : DefaultDatabase;
        try
        {
            if (!(await ListDatabasesAsync()).Contains(name, StringComparer.Ordinal))
            {
                return (checks, $"database '{name}' does not exist locally");
            }

            var options = new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(WithDatabase(name)).Options;
            await using var db = new AdaptiveObserverDbContext(options);
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
            var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.TradeDate == day && x.ModelVersion == AdaptiveFixedClockV1.ModelVersion && !x.IsHistoricalSeed);
            if (session is null)
            {
                return (checks, $"no persisted live {AdaptiveFixedClockV1.ModelVersion} session for {Infra.Date(day)} in '{name}'");
            }

            var persisted = await db.FutureBars.AsNoTracking().Where(x => x.SessionId == session.Id).OrderBy(x => x.BarSeq).ToListAsync();
            var mine = r.Contexts.Select(c => Rows.Future(c.Bar)).ToList();
            var n = Math.Min(persisted.Count, mine.Count);
            var agree = 0;
            for (var i = 0; i < n; i++)
            {
                var p = persisted[i];
                var m = mine[i];
                if (p.BarSeq == m.BarSeq && p.Volume == m.Volume && p.Open == m.Open && p.High == m.High && p.Low == m.Low && p.Close == m.Close && p.StrictDelta == m.StrictDelta && p.EnrichedDelta == m.EnrichedDelta
                    && p.StartAvailableAtUtc == m.StartAvailableAtUtc && p.EndAvailableAtUtc == m.EndAvailableAtUtc && p.LastSourceTickId == m.LastSourceTickId)
                {
                    agree++;
                }
            }

            checks.Add(($"persisted {AdaptiveFixedClockV1.ModelVersion} session of {Infra.Date(day)} (id {session.Id}): the first {n} completed bars agree with the persisted futures bars (volume, OHLC, strict/enriched delta, times, last tick id)", agree == n && n > 0, $"{agree}/{n} agree; persisted {persisted.Count} bars, replay {mine.Count} bars"));
            var strikes = await db.OptionStrikeBars.AsNoTracking().Where(x => x.SessionId == session.Id && x.MetricsVersion == OptionStrikeBarMetrics.MetricsVersion).ToListAsync();
            var wanted = r.Contexts.SelectMany(c => (c.Pkg.OptionStrikes ?? []).Select(m => Rows.Strike(c.Bar.BarSeq, c.Bar.EndAvailableAtUtc, m))).ToDictionary(x => (x.BarSeq, x.Token));
            int sAgree = 0, sCompared = 0;
            foreach (var row in strikes)
            {
                if (!wanted.TryGetValue((row.BarSeq, row.Token), out var w))
                {
                    continue;
                }

                sCompared++;
                if (row.TotalQuantity == w.TotalQuantity && row.StrictDelta == w.StrictDelta && row.EnrichedDelta == w.EnrichedDelta && row.OiDelta == w.OiDelta && row.NetOfi == w.NetOfi && row.GrossOfi == w.GrossOfi
                    && Equals(row.PriceEnd, w.PriceEnd) && Equals(row.IvEnd, w.IvEnd))
                {
                    sAgree++;
                }
            }

            checks.Add(("persisted option-strike-v2 sidecar rows agree with the replay (flow, OI, OFI, price end, IV end)", sCompared > 0 && sAgree == sCompared, $"{sAgree}/{sCompared} rows agree"));
            return (checks, null);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or PostgresException)
        {
            return (checks, "persisted-session comparison skipped: " + ex.GetType().Name);
        }
    }
}
