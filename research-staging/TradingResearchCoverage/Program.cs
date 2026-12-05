// Lists the development sessions: every AsOfDate that has a NIFTY instrument snapshot, with the weekly expiry, DTE, expiry-day flag, option count and the
// futures contract. Output: one line per date on stdout and "sessions.tsv" in NSE_OUT. Read-only; the connection string is never printed.
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NiftySignal.Domain.Enums;
using NiftySignal.Persistence;

var source = Environment.GetEnvironmentVariable("NSE_RECORDED_SOURCE");
if (string.IsNullOrEmpty(source))
{
    Console.Error.WriteLine("Set NSE_RECORDED_SOURCE (read-only tick database).");
    return 2;
}

var outDir = Environment.GetEnvironmentVariable("NSE_OUT") is { Length: > 0 } o ? o : Path.Combine("artifacts", "research");
Directory.CreateDirectory(outDir);
var csb = new NpgsqlConnectionStringBuilder(source) { Options = "-c default_transaction_read_only=on", CommandTimeout = 600 };
var options = new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(csb.ConnectionString).Options;

await using var db = new NiftySignalDbContext(options);
var rows = await db.Instruments.AsNoTracking()
    .Where(i => i.Underlying == "NIFTY")
    .Select(i => new { i.AsOfDate, i.InstrumentType, i.ExpiryDate, i.TradingSymbol, i.LotSize, i.TickSize })
    .ToListAsync();

var lines = new List<string> { "date\tweekly_expiry\tdte\texpiry_day\toptions_nearest_expiry\tfuture\tlot\ttick" };
foreach (var group in rows.GroupBy(r => r.AsOfDate).OrderBy(g => g.Key))
{
    var options2 = group.Where(r => r.InstrumentType == InstrumentType.Option && r.ExpiryDate != null).ToList();
    if (options2.Count == 0)
    {
        continue;
    }

    var weekly = options2.Min(r => r.ExpiryDate!.Value);
    var future = group.Where(r => r.InstrumentType == InstrumentType.Future).OrderBy(r => r.ExpiryDate).FirstOrDefault();
    var dte = weekly.DayNumber - group.Key.DayNumber;
    lines.Add(string.Join("\t", group.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), weekly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), dte, dte == 0 ? "yes" : "no",
        options2.Count(r => r.ExpiryDate == weekly), future?.TradingSymbol ?? "none", future?.LotSize ?? 0, future?.TickSize ?? 0m));
}

File.WriteAllLines(Path.Combine(outDir, "sessions.tsv"), lines);
foreach (var l in lines)
{
    Console.WriteLine(l);
}

Console.WriteLine($"{lines.Count - 1} snapshot date(s) with NIFTY weekly options; written to {Path.Combine(outDir, "sessions.tsv")}");
return 0;
