using Microsoft.EntityFrameworkCore;
using Npgsql;
using NiftySignal.Dashboard.Services;
using NiftySignal.Trading.Data;

namespace NiftySignal.Tests.Trading.Data;

/// <summary>
/// Item 7.2 on a REAL PostgreSQL: the legacy "trading" ledger is absent on a Paper Engine V2 deployment. The cached probe must (a) stop the SQLSTATE 42P01 query storm, (b) NOT hide the data once the schema exists
/// (it is re-probed), and (c) never swallow any other failure. The authoritative ledger is the pev2 schema (PaperEngineV2DataService); the legacy readers (ToastHost, the Research strip, trade-event screenshot candidates)
/// filter on the retired NPT1 strategies only, so an absent legacy ledger loses no V2 information.
/// </summary>
[Collection("PostgresTradingTests")]
public class LegacyLedgerProbeTests
{
    sealed class Factory(string connection) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection, n => n.MigrationsHistoryTable("__ef_migrations_history", TradingDbContext.SchemaName)).Options);
    }

    static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    public async Task AnAbsentLegacySchema_IsProbedOnce_ReturnsNothing_AndIsPickedUpWhenInstalledLater()
    {
        try
        {
            await ExecAsync("DROP SCHEMA IF EXISTS trading CASCADE");
            var now = new DateTimeOffset(2026, 12, 7, 4, 0, 0, TimeSpan.Zero);
            var service = new PaperLiveDataService(new Factory(PostgresTestDatabase.ConnectionString!), () => new DateOnly(2026, 12, 7)) { ProbeClock = () => now };

            for (var i = 0; i < 5; i++) Assert.Null(await service.LoadLatestAsync());        // no 42P01 reaches the caller
            Assert.False(service.LegacyLedgerPresent);

            await PostgresTestDatabase.ResetAsync();                                          // the schema appears
            now = now.AddMinutes(1);
            Assert.Null(await service.LoadLatestAsync());                                     // still inside the 5-minute window: the cached verdict stands
            Assert.False(service.LegacyLedgerPresent);

            now = now.Add(PaperLiveDataService.AbsentRecheck).AddSeconds(1);
            Assert.Null(await service.LoadLatestAsync());                                     // re-probed: present, no run recorded yet
            Assert.True(service.LegacyLedgerPresent);

            // the schema disappears AFTER a positive probe: the mid-run 42P01 is contained, flips the cache to absent, and nothing is thrown
            await ExecAsync("DROP SCHEMA trading CASCADE");
            Assert.Null(await service.LoadLatestAsync());
            Assert.False(service.LegacyLedgerPresent);
        }
        finally
        {
            await PostgresTestDatabase.ResetAsync();
        }
    }

    [Fact]
    public void TheLegacyReaders_HaveNothingToShowWithoutALedgerView_AndNeverThrow()
    {
        Assert.Empty(ResearchEvents.FromLedger(null));
        Assert.Empty(ToastFactory.FromLedger(null, new DateOnly(2026, 12, 7)));
    }
}
