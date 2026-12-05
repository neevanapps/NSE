using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>
/// Five-level book exactly as recorded: index 0..4 = bid levels 1..5, 5..9 = ask levels 1..5 (price and quantity). Prices are held as doubles converted from the stored decimals exactly as the
/// production reader does (<c>(double)decimal</c>), so the replay sees the same numbers production saw.
/// </summary>
public sealed class Book
{
    public Book(double[] price, long[] qty)
    {
        Price = price;
        Qty = qty;
    }

    public double[] Price { get; }

    public long[] Qty { get; }

    public double BidPrice(int level) => Price[level - 1];

    public double AskPrice(int level) => Price[4 + level];

    public long BidQty(int level) => Qty[level - 1];

    public long AskQty(int level) => Qty[4 + level];

    public bool SameBook(Book other) => Price.AsSpan().SequenceEqual(other.Price) && Qty.AsSpan().SequenceEqual(other.Qty);

    /// <summary>
    /// The five-level book as the production depth feed receives it. The frozen prices are doubles produced by <c>(double)decimal</c> (as the production reader does); the explicit cast back is exact for
    /// prices with up to 15 significant digits (exchange prices have two decimals), which a unit test asserts. Nothing is repaired: crossed or empty levels stay as recorded.
    /// </summary>
    public NiftySignal.Domain.ValueObjects.MarketDepth ToMarketDepth() => new(
        (decimal)Price[0], Qty[0], (decimal)Price[1], Qty[1], (decimal)Price[2], Qty[2], (decimal)Price[3], Qty[3], (decimal)Price[4], Qty[4],
        (decimal)Price[5], Qty[5], (decimal)Price[6], Qty[6], (decimal)Price[7], Qty[7], (decimal)Price[8], Qty[8], (decimal)Price[9], Qty[9]);
}

/// <summary>One recorded <c>ticks</c> row with every field (frozen Stage 1 input).</summary>
public sealed record RawTick(long Id, string Token, int Exchange, DateTimeOffset ExchangeTimestamp, DateTimeOffset ReceivedAt, double LastPrice, long Volume, long? OpenInterest, Book? Depth)
{
    public DateTimeOffset AvailableAt => ReceivedAt < ExchangeTimestamp ? ExchangeTimestamp : ReceivedAt;

    /// <summary>The level-1 payload the production reader (<c>AdaptiveSourceTickReader.ReadProjectionAsync</c>) hands to the observer: a tick without depth has bid = ask = 0 and quantities 0.</summary>
    public ObserverRawTick ToObserver() => new(
        Id, ExchangeTimestamp, ReceivedAt, LastPrice,
        Depth is null ? 0d : Depth.Price[0], Depth is null ? 0d : Depth.Price[5],
        Depth?.Qty[0] ?? 0, Depth?.Qty[5] ?? 0, Volume, OpenInterest);
}

public static class RawTickFile
{
    public static string ToJson(RawTick t)
    {
        var sb = new StringBuilder(256);
        sb.Append("{\"id\":").Append(t.Id.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"tok\":\"").Append(t.Token).Append('"');
        sb.Append(",\"ex\":").Append(t.Exchange.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"xts\":\"").Append(Infra.UtcText(t.ExchangeTimestamp)).Append('"');
        sb.Append(",\"rcv\":\"").Append(Infra.UtcText(t.ReceivedAt)).Append('"');
        sb.Append(",\"ltp\":").Append(t.LastPrice.ToString("R", CultureInfo.InvariantCulture));
        sb.Append(",\"vol\":").Append(t.Volume.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"oi\":").Append(t.OpenInterest is { } oi ? oi.ToString(CultureInfo.InvariantCulture) : "null");
        if (t.Depth is { } d)
        {
            sb.Append(",\"p\":[").Append(string.Join(',', d.Price.Select(x => x.ToString("R", CultureInfo.InvariantCulture)))).Append(']');
            sb.Append(",\"q\":[").Append(string.Join(',', d.Qty.Select(x => x.ToString(CultureInfo.InvariantCulture)))).Append(']');
        }
        else
        {
            sb.Append(",\"p\":null");
        }

        return sb.Append('}').ToString();
    }

    public static RawTick Parse(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var r = doc.RootElement;
        Book? book = null;
        if (r.GetProperty("p").ValueKind != JsonValueKind.Null)
        {
            book = new Book(r.GetProperty("p").EnumerateArray().Select(x => x.GetDouble()).ToArray(), r.GetProperty("q").EnumerateArray().Select(x => x.GetInt64()).ToArray());
        }

        return new RawTick(
            r.GetProperty("id").GetInt64(), r.GetProperty("tok").GetString()!, r.GetProperty("ex").GetInt32(),
            DateTimeOffset.Parse(r.GetProperty("xts").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            DateTimeOffset.Parse(r.GetProperty("rcv").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            r.GetProperty("ltp").GetDouble(), r.GetProperty("vol").GetInt64(),
            r.GetProperty("oi").ValueKind == JsonValueKind.Null ? null : r.GetProperty("oi").GetInt64(), book);
    }

    public static IEnumerable<RawTick> Read(string gzPath)
    {
        using var fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var sr = new StreamReader(gz, Encoding.UTF8);
        while (sr.ReadLine() is { } line)
        {
            if (line.Length > 0)
            {
                yield return Parse(line);
            }
        }
    }
}

/// <summary>The instruments of one date as the production session freeze reads them (<c>AdaptiveSessionCoordinator.TryCreateFixedAsync</c>).</summary>
public sealed record DayInstruments(
    DateOnly Day,
    NiftySignal.Domain.Entities.Instrument Future,
    DateOnly WeeklyExpiry,
    IReadOnlyList<NiftySignal.Domain.Entities.Instrument> WeeklyOptions,
    IReadOnlyList<NiftySignal.Domain.Entities.Instrument> AllFutures);

public static class Stage1
{
    public const string WindowText = "09:14:00-15:31:00 IST (ExchangeTimestamp and ReceivedAt both inside, the predicate of AdaptiveSourceTickReader.ReadRawSessionAsync)";

    /// <summary>Trading dates of the database restricted to the authorized research sessions (see <see cref="ResearchSessionRegistry"/>; deny by default, fails closed without the manifest).</summary>
    public static async Task<List<DateOnly>> TradingDatesAsync(NiftySignal.Persistence.NiftySignalDbContext db, CancellationToken ct) =>
        ResearchSessionRegistry.Allowed(
            await db.Instruments.AsNoTracking()
                .Where(x => x.Underlying == "NIFTY" && x.InstrumentType == InstrumentType.Future).Select(x => x.AsOfDate).Distinct().OrderBy(x => x).ToListAsync(ct),
            ResearchSessionRegistry.Load());

    /// <summary>The deterministic production rule: nearest-expiry NIFTY future of the day; weekly expiry = the smallest option expiry in the instrument master of the day; universe = every option of that expiry.</summary>
    public static async Task<DayInstruments?> ResolveAsync(NiftySignal.Persistence.NiftySignalDbContext db, DateOnly day, CancellationToken ct)
    {
        var futures = await db.Instruments.AsNoTracking().Where(i => i.AsOfDate == day && i.Underlying == "NIFTY" && i.InstrumentType == InstrumentType.Future).OrderBy(i => i.ExpiryDate).ToListAsync(ct);
        if (futures.Count == 0)
        {
            return null;
        }

        var optionRows = await db.Instruments.AsNoTracking()
            .Where(i => i.AsOfDate == day && i.Underlying == "NIFTY" && i.InstrumentType == InstrumentType.Option && i.ExpiryDate != null && i.StrikePrice != null)
            .OrderBy(i => i.ExpiryDate).ThenBy(i => i.StrikePrice).ToListAsync(ct);
        var weekly = optionRows.Select(x => x.ExpiryDate!.Value).Distinct().OrderBy(x => x).FirstOrDefault();
        if (weekly == default)
        {
            return null;
        }

        return new DayInstruments(day, futures[0], weekly, optionRows.Where(x => x.ExpiryDate == weekly).ToList(), futures);
    }

    /// <summary>All ticks of the given tokens in the window, in Id order (the production read order). Streams; never materializes the day.</summary>
    public static async IAsyncEnumerable<RawTick> ReadAsync(NiftySignal.Persistence.NiftySignalDbContext db, IReadOnlyCollection<string> tokens, DateTimeOffset lo, DateTimeOffset hi,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var tokenArray = tokens.ToArray();
        var query = db.Ticks.AsNoTracking()
            .Where(t => tokenArray.Contains(t.Token) && t.ExchangeTimestamp >= lo && t.ReceivedAt >= lo && t.ExchangeTimestamp <= hi && t.ReceivedAt <= hi)
            .OrderBy(t => t.Id)
            .Select(t => new
            {
                t.Id, t.Token, Ex = (int)t.Exchange, t.ExchangeTimestamp, t.ReceivedAt, t.LastPrice, t.Volume, t.OpenInterest,
                HasDepth = t.Depth != null,
                B1p = (decimal?)t.Depth!.Bid1Price, B1q = (long?)t.Depth!.Bid1Qty, B2p = (decimal?)t.Depth!.Bid2Price, B2q = (long?)t.Depth!.Bid2Qty, B3p = (decimal?)t.Depth!.Bid3Price, B3q = (long?)t.Depth!.Bid3Qty,
                B4p = (decimal?)t.Depth!.Bid4Price, B4q = (long?)t.Depth!.Bid4Qty, B5p = (decimal?)t.Depth!.Bid5Price, B5q = (long?)t.Depth!.Bid5Qty,
                A1p = (decimal?)t.Depth!.Ask1Price, A1q = (long?)t.Depth!.Ask1Qty, A2p = (decimal?)t.Depth!.Ask2Price, A2q = (long?)t.Depth!.Ask2Qty, A3p = (decimal?)t.Depth!.Ask3Price, A3q = (long?)t.Depth!.Ask3Qty,
                A4p = (decimal?)t.Depth!.Ask4Price, A4q = (long?)t.Depth!.Ask4Qty, A5p = (decimal?)t.Depth!.Ask5Price, A5q = (long?)t.Depth!.Ask5Qty,
            });

        await foreach (var r in query.AsAsyncEnumerable().WithCancellation(ct))
        {
            var book = r.HasDepth
                ? new Book(
                    [(double)(r.B1p ?? 0m), (double)(r.B2p ?? 0m), (double)(r.B3p ?? 0m), (double)(r.B4p ?? 0m), (double)(r.B5p ?? 0m), (double)(r.A1p ?? 0m), (double)(r.A2p ?? 0m), (double)(r.A3p ?? 0m), (double)(r.A4p ?? 0m), (double)(r.A5p ?? 0m)],
                    [r.B1q ?? 0, r.B2q ?? 0, r.B3q ?? 0, r.B4q ?? 0, r.B5q ?? 0, r.A1q ?? 0, r.A2q ?? 0, r.A3q ?? 0, r.A4q ?? 0, r.A5q ?? 0])
                : null;
            yield return new RawTick(r.Id, r.Token, r.Ex, r.ExchangeTimestamp, r.ReceivedAt, (double)r.LastPrice, r.Volume, r.OpenInterest, book);
        }
    }

    public static string QueryText(IReadOnlyCollection<string> tokens, DateOnly day) =>
        $"SELECT * FROM ticks WHERE Token IN ({string.Join(',', tokens.OrderBy(x => x, StringComparer.Ordinal))}) AND ExchangeTimestamp >= {Infra.UtcText(Infra.IstTime(day, 9, 14))} AND ReceivedAt >= {Infra.UtcText(Infra.IstTime(day, 9, 14))} AND ExchangeTimestamp <= {Infra.UtcText(Infra.IstTime(day, 15, 31))} AND ReceivedAt <= {Infra.UtcText(Infra.IstTime(day, 15, 31))} ORDER BY Id";

    /// <summary>Freezes one date. Never overwrites: an existing folder is verified against its manifest instead.</summary>
    public static async Task<string> FreezeAsync(NiftySignal.Persistence.NiftySignalDbContext db, DayInstruments inst, string rawDir, CancellationToken ct)
    {
        var date = Infra.Date(inst.Day);
        var dir = Path.Combine(rawDir, date);
        var gz = Path.Combine(dir, "ticks.jsonl.gz");
        var manifestPath = Path.Combine(dir, "manifest.json");
        if (File.Exists(manifestPath))
        {
            var m = JsonDocument.Parse(File.ReadAllText(manifestPath)).RootElement;
            if (Infra.Sha256File(gz) != m.GetProperty("sha256Gz").GetString())
            {
                throw new InvalidOperationException($"{gz} does not match its manifest; the frozen raw input is immutable.");
            }

            return dir;
        }

        // The frozen token set: the chosen future, spot, VIX and EVERY weekly-expiry option contract of the instrument master of the day.
        var tokens = new List<string> { inst.Future.Token, Infra.SpotToken, Infra.VixToken };
        tokens.AddRange(inst.WeeklyOptions.Select(x => x.Token));
        tokens = tokens.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var lo = Infra.IstTime(inst.Day, 9, 14);
        var hi = Infra.IstTime(inst.Day, 15, 31);
        Directory.CreateDirectory(dir);
        var query = ReadAsync(db, tokens, lo, hi);

        long rows = 0;
        var perToken = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var sha = SHA256.Create();
        long minId = long.MaxValue, maxId = long.MinValue;
        await using (var fs = File.Create(gz))
        await using (var gzs = new GZipStream(fs, CompressionLevel.Optimal))
        await using (var cs = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
        {
            await foreach (var r in query.WithCancellation(ct))
            {
                var json = RawTickFile.ToJson(r) + "\n";
                var bytes = Encoding.UTF8.GetBytes(json);
                await gzs.WriteAsync(bytes, ct);
                await cs.WriteAsync(bytes, ct);
                rows++;
                perToken[r.Token] = perToken.GetValueOrDefault(r.Token) + 1;
                minId = Math.Min(minId, r.Id);
                maxId = Math.Max(maxId, r.Id);
            }

            await cs.FlushFinalBlockAsync(ct);
        }

        var manifest = new Dictionary<string, object?>
        {
            ["schema"] = "research-dataset-v2/raw-ticks-v1",
            ["date"] = date,
            ["window"] = WindowText,
            ["windowStartUtc"] = Infra.UtcText(lo),
            ["windowEndUtc"] = Infra.UtcText(hi),
            ["rows"] = rows,
            ["minId"] = rows == 0 ? null : minId,
            ["maxId"] = rows == 0 ? null : maxId,
            ["sha256Gz"] = Infra.Sha256File(gz),
            ["sha256Uncompressed"] = Convert.ToHexString(sha.Hash!).ToLowerInvariant(),
            ["query"] = QueryText(tokens, inst.Day),
            ["fields"] = "Id, Token, Exchange, ExchangeTimestamp, ReceivedAt, LastPrice, Volume, OpenInterest, bid1..5 price/qty, ask1..5 price/qty (all fields of the ticks row; p:null = the row carried no depth snapshot; p/q = bid1..5 then ask1..5, prices stored as the doubles production derives from the stored decimals)",
            ["futureToken"] = inst.Future.Token,
            ["futureSymbol"] = inst.Future.TradingSymbol,
            ["futureLotSize"] = inst.Future.LotSize,
            ["futureExpiry"] = Infra.Date(inst.Future.ExpiryDate ?? inst.Day),
            ["weeklyOptionExpiry"] = Infra.Date(inst.WeeklyExpiry),
            ["spotToken"] = Infra.SpotToken,
            ["vixToken"] = Infra.VixToken,
            ["tokens"] = tokens,
            ["rowsPerToken"] = perToken,
            ["optionUniverse"] = inst.WeeklyOptions.Select(x => new Dictionary<string, object?> { ["token"] = x.Token, ["symbol"] = x.TradingSymbol, ["side"] = x.OptionType.ToString(), ["strike"] = x.StrikePrice, ["expiry"] = Infra.Date(x.ExpiryDate!.Value), ["lotSize"] = x.LotSize, ["subscribed"] = x.Subscribed }).ToList(),
        };
        Infra.WriteText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return dir;
    }
}
