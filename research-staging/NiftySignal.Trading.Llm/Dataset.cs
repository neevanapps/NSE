using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.Trading.Adapters;

namespace NiftySignal.Trading.Llm;

/// <summary>Instrument-master row of the trade date (effective-date metadata), as stored in the immutable dataset.</summary>
public sealed record InstrumentSnapshot(string Token, string TradingSymbol, string Kind, double Strike, string Expiry, int LotSize, decimal TickSize);

public sealed record InstrumentsFile(string TradeDate, string WeeklyExpiry, InstrumentSnapshot Future, IReadOnlyList<InstrumentSnapshot> Options);

/// <summary>Facts about the session freeze, recorded in the manifest and compared at run time (the run rebuilds the freeze from the stored rows).</summary>
public sealed record FreezeReport(
    string TradeDate,
    string WeeklyExpiry,
    bool IsExpiryDay,
    int OpeningCoveredMinutes,
    long OpeningVolume,
    long BaseBarVolume,
    string SignalStartUtc,
    string ObservationStartUtc,
    int OptionContracts,
    string? AnchorCenterStrike,
    int AnchorCalls,
    int AnchorPuts,
    string Fingerprint);

public static class DatasetFiles
{
    public const string Rows = "rows.jsonl.gz";
    public const string Instruments = "instruments.json";
    public const string Bars = "bars.jsonl";
    public const string Manifest = "manifest.json";
    public const string Coverage = "coverage.json";

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static string Sha256Text(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

/// <summary>
/// Lossless local replay source: every recorded source row the trading harness would read, one JSON array per line
/// <c>[token, id, exchangeUtcTicks, receivedUtcTicks, last, bid, ask, bidQty, askQty, volume, openInterest|null]</c>, gzip-compressed. Decimals are written
/// as JSON numbers and read back as decimals, so the row round-trips exactly. Read by the run and the replay; never modified after the export.
/// </summary>
public static class RowsFile
{
    public static long Write(string path, IEnumerable<SourceTick> rows)
    {
        long count = 0;
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Optimal);
        using var buffer = new MemoryStream();
        foreach (var r in rows)
        {
            buffer.SetLength(0);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartArray();
                w.WriteStringValue(r.Token);
                w.WriteNumberValue(r.Id);
                w.WriteNumberValue(r.ExchangeTimestamp.UtcTicks);
                w.WriteNumberValue(r.ReceivedAt.UtcTicks);
                w.WriteNumberValue(r.Last);
                w.WriteNumberValue(r.Bid);
                w.WriteNumberValue(r.Ask);
                w.WriteNumberValue(r.BidQty);
                w.WriteNumberValue(r.AskQty);
                w.WriteNumberValue(r.Volume);
                if (r.OpenInterest is { } oi)
                {
                    w.WriteNumberValue(oi);
                }
                else
                {
                    w.WriteNullValue();
                }

                w.WriteEndArray();
            }

            gzip.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
            gzip.WriteByte((byte)'\n');
            count++;
        }

        return count;
    }

    public static IEnumerable<SourceTick> Read(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            var a = doc.RootElement;
            yield return new SourceTick(
                a[0].GetString()!,
                a[1].GetInt64(),
                new DateTimeOffset(a[2].GetInt64(), TimeSpan.Zero),
                new DateTimeOffset(a[3].GetInt64(), TimeSpan.Zero),
                a[4].GetDecimal(),
                a[5].GetDecimal(),
                a[6].GetDecimal(),
                a[7].GetInt64(),
                a[8].GetInt64(),
                a[9].GetInt64(),
                a[10].ValueKind == JsonValueKind.Null ? null : a[10].GetInt64());
        }
    }
}

/// <summary>
/// Rebuilds the frozen adaptive session from the instrument snapshot and the STORED rows with exactly the logic of the existing recorded-session harness
/// (tools/TradingRunDiff): the same pure helpers, the same filters. The run never touches a database; the export and the run therefore agree by construction,
/// and the fingerprint recorded in the manifest proves it.
/// </summary>
public static class FreezeBuilder
{
    public const double RiskFreeRate = 0.065;                    // Pricing:RiskFreeRate of the Host configuration (same as the harness)

    public static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    public static DateTimeOffset IstTime(DateOnly day, int h, int m, int s = 0) => new DateTimeOffset(day.ToDateTime(new TimeOnly(h, m, s)), Ist).ToUniversalTime();

    public static IReadOnlyList<ObserverOptionInstrument> Descriptors(InstrumentsFile instruments)
        => instruments.Options
            .Select(i => new ObserverOptionInstrument(i.Token, i.TradingSymbol, i.Kind == "CE" ? OptionType.Call : OptionType.Put, i.Strike, DateOnly.ParseExact(i.Expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture), i.LotSize))
            .ToList();

    /// <param name="baseBarSizer">Optional base-bar-volume rule (opening volume, covered opening minutes, lot size) -> base bar volume. Null keeps the V1 rule, so every existing caller is unchanged.</param>
    public static (SessionFreeze Freeze, FreezeReport Report) Build(InstrumentsFile instruments, IEnumerable<SourceTick> rows, Func<long, int, int, long>? baseBarSizer = null)
    {
        var day = DateOnly.ParseExact(instruments.TradeDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var weekly = DateOnly.ParseExact(instruments.WeeklyExpiry, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var open = IstTime(day, 9, 15);
        var cutoff = IstTime(day, 9, 30);
        var through = cutoff.AddSeconds(5);
        var future = instruments.Future;
        var descriptors = Descriptors(instruments);
        var tickSizes = instruments.Options.ToDictionary(i => i.Token, i => i.TickSize, StringComparer.Ordinal);

        var normalizer = new AdaptiveIncrementalTickNormalizer();
        var preClean = new List<(string Token, CleanObserverTick Tick)>();
        foreach (var row in rows)
        {
            if (row.ExchangeTimestamp > through || row.ReceivedAt > through)
            {
                continue;                                         // the harness reads Stream(cutoff + 5 s): rows are in id order, later ids may still be early rows
            }

            if (normalizer.Process(row.Token, row.ToRaw()) is { } tick && tick.AvailableAt >= open && tick.AvailableAt <= through)
            {
                preClean.Add((row.Token, tick));
            }
        }

        preClean.Sort((a, b) => a.Tick.AvailableAt != b.Tick.AvailableAt ? a.Tick.AvailableAt.CompareTo(b.Tick.AvailableAt) : a.Tick.Id.CompareTo(b.Tick.Id));
        var futureTicks = preClean.Where(x => x.Token == future.Token).Select(x => x.Tick).ToList();
        if (!futureTicks.Any(x => x.AvailableAt >= cutoff))
        {
            throw new InvalidOperationException("The stored futures stream does not cross 09:30 for this day.");
        }

        var enricher = new AdaptiveTradeFlowEnricher();
        long openingVolume = 0;
        foreach (var tick in futureTicks)
        {
            var e = enricher.Process(tick);
            if (tick.AvailableAt < cutoff)
            {
                openingVolume += e.TradeVolume;
            }
        }

        var covered = AdaptiveOpeningCoverage.CoveredMinutes(futureTicks, open, cutoff);
        if (covered != 15 || openingVolume <= 0)
        {
            throw new InvalidOperationException($"Late-start / partial-opening session (covered minutes {covered}, opening volume {openingVolume}): the freeze cannot be reconstructed from this data.");
        }

        var baseVolume = baseBarSizer is null ? OpeningVolumeProjectionV1.SelectBaseBarVolume(openingVolume, future.LotSize) : baseBarSizer(openingVolume, covered, future.LotSize);
        OptionResidualAnchor? anchor = null;
        var future0930 = futureTicks.Where(x => x.AvailableAt <= cutoff).OrderByDescending(x => x.AvailableAt).ThenByDescending(x => x.Id).Cast<CleanObserverTick?>().FirstOrDefault();
        if (future0930 is { } f0 && (cutoff - f0.AvailableAt).TotalSeconds <= 5d)
        {
            var wanted = descriptors.Select(d => d.Token).ToHashSet(StringComparer.Ordinal);
            var latest = new Dictionary<string, OptionQuoteSnapshot>(StringComparer.Ordinal);
            foreach (var (token, t) in preClean)
            {
                if (wanted.Contains(token) && t.AvailableAt <= cutoff)
                {
                    latest[token] = new OptionQuoteSnapshot(token, t.AvailableAt, t.Last, t.Bid, t.Ask, t.OpenInterest);
                }
            }

            anchor = OptionResidualModel.BuildAnchor(cutoff, weekly, f0.Last, descriptors, latest, RiskFreeRate, 5d);
        }

        var freeze = new SessionFreeze(
            new AdaptiveSessionDefinition(day, future.Token, future.TradingSymbol, DateOnly.ParseExact(future.Expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture), future.LotSize, baseVolume),
            weekly,
            RiskFreeRate,
            null,
            cutoff,
            open,
            descriptors,
            anchor,
            tickSizes,
            OpeningVolumeProjectionV1.ModelVersion + "+harness-reconstructed-freeze");

        var fingerprintText = new StringBuilder();
        fingerprintText.Append(CultureInfo.InvariantCulture, $"{day:yyyy-MM-dd}|{weekly:yyyy-MM-dd}|{future.Token}|{future.LotSize}|{baseVolume}|{openingVolume}|{covered}|{cutoff:O}|{open:O}|{freeze.ModelVersion}\n");
        foreach (var o in descriptors.OrderBy(d => d.Token, StringComparer.Ordinal))
        {
            fingerprintText.Append(CultureInfo.InvariantCulture, $"{o.Token}|{o.OptionType}|{o.Strike:R}|{o.ExpiryDate:yyyy-MM-dd}|{o.LotSize}|{tickSizes[o.Token]}\n");
        }

        if (anchor is not null)
        {
            fingerprintText.Append(CultureInfo.InvariantCulture, $"anchor|{anchor.CenterStrike:R}|{anchor.Future0930:R}|{anchor.SyntheticUnderlying0930:R}\n");
            foreach (var c in anchor.Calls.Concat(anchor.Puts).OrderBy(c => c.Instrument.Token, StringComparer.Ordinal))
            {
                fingerprintText.Append(CultureInfo.InvariantCulture, $"{c.Instrument.Token}|{c.Price0930:R}|{c.ImpliedVolatility0930:R}\n");
            }
        }

        var report = new FreezeReport(
            instruments.TradeDate,
            instruments.WeeklyExpiry,
            weekly == day,
            covered,
            openingVolume,
            baseVolume,
            cutoff.ToString("O", CultureInfo.InvariantCulture),
            open.ToString("O", CultureInfo.InvariantCulture),
            descriptors.Count,
            anchor?.CenterStrike.ToString("R", CultureInfo.InvariantCulture),
            anchor?.Calls.Count ?? 0,
            anchor?.Puts.Count ?? 0,
            DatasetFiles.Sha256Text(fingerprintText.ToString()));
        return (freeze, report);
    }
}
