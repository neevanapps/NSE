// DIAGNOSTICS of a replayed day. Every connection is opened read-only.
//
//   ADAPTIVE_PERF_STAGES=replay-diagnose
//
//   1. Session manifest: every calendar date of the source before the replayed day, what the source holds for it, whether the staged replay history holds it, and why not.
//   2. Session-open Greeks: what bar 1 stored, each contract's first valid IV / Delta / Vega observation, and the raw quotes around the start of bar 1.
//   3. Paper entries: each fill against the recorded tick it names, and each Avg5 average recomputed from the stored strike rows.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Enums;
using NiftySignal.Host;
using NiftySignal.Persistence;

static class ReplayDiagnose
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    static DateTimeOffset At(DateOnly day, int hour, int minute) => new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, minute)), Ist).ToUniversalTime();

    static string T(DateTimeOffset? at) => at is { } a ? a.ToOffset(Ist).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) : "-";

    static string F(double? v) => v is { } x ? x.ToString("0.########", CultureInfo.InvariantCulture) : "null";

    static string ReadOnly(NpgsqlConnectionStringBuilder from, string? database = null)
    {
        var b = new NpgsqlConnectionStringBuilder(from.ConnectionString) { Options = "-c default_transaction_read_only=on", CommandTimeout = 900 };
        if (database is not null) b.Database = database;
        return b.ConnectionString;
    }

    static NiftySignalDbContext Ticks(string cs) => new(new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(cs).Options);

    static AdaptiveObserverDbContext Observer(string cs) => new(new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(cs).Options);

    public static async Task<int> RunAsync(DateOnly day, NpgsqlConnectionStringBuilder source, NpgsqlConnectionStringBuilder admin, string outDir)
    {
        var report = new StringBuilder();
        report.AppendLine($"# Replay diagnostics {day:yyyy-MM-dd}").AppendLine();
        var failed = 0;

        // each section stands alone: a failure is reported and the others still run
        async Task Section(string title, Func<Task> body)
        {
            report.AppendLine().AppendLine($"## {title}").AppendLine();
            Console.WriteLine(title);
            try { await body(); }
            catch (Exception ex) { failed++; report.AppendLine($"SECTION FAILED: {ex.GetType().Name}: {ex.Message}"); Console.Error.WriteLine($"{title} failed: {ex.Message}"); }
        }

        await Section("1. Session manifest", () => ManifestAsync(day, source, admin, report));
        await Section("2. Session-open Greeks", () => OpenGreeksAsync(day, admin, report));
        await Section("3. Paper entries against the recorded ticks", () => EntriesAsync(day, admin, report));
        await Section("4. Paper fills against the recorded Top-5 depth (analysis only)", () => DepthFillsAsync(admin, report));

        var file = Path.Combine(outDir, "replay", $"diagnose-{day:yyyyMMdd}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, report.ToString());
        Console.WriteLine($"Report: {file}");
        return failed == 0 ? 0 : 3;
    }

    // ------------------------------------------------------------------------------------------------ 1. manifest

    static async Task ManifestAsync(DateOnly day, NpgsqlConnectionStringBuilder source, NpgsqlConnectionStringBuilder admin, StringBuilder report)
    {
        await using var src = Ticks(ReadOnly(source));
        var master = (await src.Instruments.AsNoTracking().Where(x => x.AsOfDate < day)
                .GroupBy(x => x.AsOfDate).Select(g => new { Date = g.Key, Rows = g.Count() }).ToListAsync())
            .ToDictionary(x => x.Date, x => x.Rows);
        var futureDays = (await src.Instruments.AsNoTracking()
                .Where(x => x.Underlying == "NIFTY" && x.InstrumentType == InstrumentType.Future && x.AsOfDate < day)
                .Select(x => x.AsOfDate).Distinct().ToListAsync())
            .OrderBy(x => x).ToList();
        var candidates = futureDays.TakeLast(AdaptiveFixedClockV1.MaxHistoryDaysToRebuild).ToHashSet();

        HashSet<DateOnly> fixedStaged, v1Staged;
        await using (var priors = Observer(ReadOnly(admin, "replay_observer_priors")))
        {
            var sessions = await priors.Sessions.AsNoTracking().Where(x => x.TradeDate < day).Select(x => new { x.TradeDate, x.ModelVersion }).ToListAsync();
            fixedStaged = sessions.Where(x => x.ModelVersion == AdaptiveFixedClockV1.ModelVersion).Select(x => x.TradeDate).ToHashSet();
            v1Staged = sessions.Where(x => x.ModelVersion == OpeningVolumeProjectionV1.ModelVersion).Select(x => x.TradeDate).ToHashSet();
        }

        if (master.Count == 0) { report.AppendLine("The source has no instrument master before the replayed day."); return; }
        report.AppendLine($"Source instrument master: {master.Count} date(s) before {day:yyyy-MM-dd}, {futureDays.Count} with a NIFTY future. The fixed-clock history takes the last {AdaptiveFixedClockV1.MaxHistoryDaysToRebuild} of those.");
        report.AppendLine($"Staged: {fixedStaged.Count} fixed-clock day(s), {v1Staged.Count} adaptive-v1 day(s).").AppendLine();
        report.AppendLine("| date | day | instrument rows | NIFTY future | any tick | future ticks | first / last (IST) | opening minutes | complete bars | fixed staged | v1 staged | explanation |");
        report.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");

        var reader = new AdaptiveSourceTickReader();
        for (var date = master.Keys.Min(); date < day; date = date.AddDays(1))
        {
            var from = At(date, 0, 0);
            var to = At(date.AddDays(1), 0, 0);
            var rows = master.GetValueOrDefault(date);
            var anyTick = await src.Ticks.AsNoTracking().AnyAsync(t => t.ReceivedAt >= from && t.ReceivedAt < to);
            var weekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            if (rows == 0 && !anyTick && weekend && !fixedStaged.Contains(date) && !v1Staged.Contains(date)) continue;

            var future = await src.Instruments.AsNoTracking()
                .Where(x => x.AsOfDate == date && x.Underlying == "NIFTY" && x.InstrumentType == InstrumentType.Future)
                .OrderBy(x => x.ExpiryDate).FirstOrDefaultAsync();
            long futureTicks = 0; DateTimeOffset? first = null, last = null; int? minutes = null, bars = null;
            if (future is not null && anyTick)
            {
                var own = src.Ticks.AsNoTracking().Where(t => t.Token == future.Token && t.ReceivedAt >= from && t.ReceivedAt < to);
                futureTicks = await own.LongCountAsync();
                if (futureTicks > 0)
                {
                    first = await own.MinAsync(t => t.ReceivedAt);
                    last = await own.MaxAsync(t => t.ReceivedAt);
                    // the production bootstrap's own reading and bar building
                    var open = At(date, 9, 15);
                    var ticks = (await reader.ReadCleanSessionAsync(src, date, new[] { future.Token }, At(date, 15, 35), default)).Select(x => x.Tick).Where(x => x.AvailableAt >= open).ToArray();
                    minutes = AdaptiveOpeningCoverage.CoveredMinutes(ticks, open, At(date, 9, 30));
                    var definition = new AdaptiveSessionDefinition(date, future.Token, future.TradingSymbol, future.ExpiryDate ?? date, future.LotSize, AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars);
                    var enricher = new AdaptiveTradeFlowEnricher();
                    var builder = new ExactAdaptiveFuturesBarBuilder(definition);
                    foreach (var tick in ticks) builder.Add(enricher.Process(tick));
                    bars = builder.Bars.Count(x => x.IsComplete);
                }
            }

            var why = fixedStaged.Contains(date) ? "staged"
                : rows == 0 && !anyTick ? "not in the source: no instrument master and no tick (holiday, or not recorded / not copied)"
                : future is null ? (anyTick ? "excluded: ticks exist but the source has no NIFTY future instrument for the date, so it is never a candidate" : "excluded: no NIFTY future instrument and no tick")
                : !candidates.Contains(date) ? $"outside the last {AdaptiveFixedClockV1.MaxHistoryDaysToRebuild} candidate dates"
                : !anyTick || futureTicks == 0 ? "excluded: no tick for the future (the date still uses one candidate slot)"
                : minutes != 15 ? $"excluded: {minutes ?? 0} of 15 opening minutes covered"
                : bars < AdaptiveFixedClockV1.RollingWindowBars ? $"excluded: {bars} complete bars, {AdaptiveFixedClockV1.RollingWindowBars} needed"
                : "UNEXPLAINED: eligible by these checks but not staged";
            report.AppendLine($"| {date:yyyy-MM-dd} | {date.DayOfWeek.ToString()[..3]} | {rows} | {future?.TradingSymbol ?? "-"} | {(anyTick ? "yes" : "no")} | {futureTicks} | {T(first)} / {T(last)} | {minutes?.ToString() ?? "-"} | {bars?.ToString() ?? "-"} | {(fixedStaged.Contains(date) ? "yes" : "no")} | {(v1Staged.Contains(date) ? "yes" : "no")} | {why} |");
            Console.WriteLine($"  {date:yyyy-MM-dd}: {why}");
        }
    }

    // ------------------------------------------------------------------------------------------------ 2. Greeks at the open

    static async Task OpenGreeksAsync(DateOnly day, NpgsqlConnectionStringBuilder admin, StringBuilder report)
    {
        await using var observer = Observer(ReadOnly(admin, AdaptiveObserverDbContext.DatabaseName));
        var session = await observer.Sessions.AsNoTracking().Where(x => x.TradeDate == day && x.ModelVersion == AdaptiveFixedClockV1.ModelVersion).OrderByDescending(x => x.Id).FirstOrDefaultAsync()
            ?? await observer.Sessions.AsNoTracking().Where(x => x.TradeDate == day).OrderByDescending(x => x.Id).FirstOrDefaultAsync();
        if (session is null) { report.AppendLine("No session for the day in the replay observer database."); return; }
        var bar1 = await observer.FutureBars.AsNoTracking().FirstOrDefaultAsync(x => x.SessionId == session.Id && x.BarSeq == 1);
        if (bar1 is null) { report.AppendLine("Bar 1 is not stored."); return; }
        report.AppendLine($"Session {session.Id} ({session.ModelVersion}). Bar 1: {T(bar1.StartAvailableAtUtc)} to {T(bar1.EndAvailableAtUtc)} IST.").AppendLine();

        var bands = await observer.OptionBandBars.AsNoTracking().Where(x => x.SessionId == session.Id && x.BarSeq <= 3).OrderBy(x => x.BarSeq).ThenBy(x => x.Side).ToListAsync();
        report.AppendLine("Band rows, bars 1-3:").AppendLine().AppendLine("| bar | side | available | centre | reason |").AppendLine("|---|---|---|---|---|");
        foreach (var b in bands) report.AppendLine($"| {b.BarSeq} | {b.Side} | {b.BandAvailable} | {F(b.CenterStrike)} | {b.UnavailableReason ?? "-"} |");
        var atm = await observer.BarCloseAtm.AsNoTracking().Where(x => x.SessionId == session.Id && x.BarSeq <= 3).OrderBy(x => x.BarSeq).ToListAsync();
        report.AppendLine().AppendLine("Close ATM, bars 1-3: " + (atm.Count == 0 ? "no row" : string.Join("; ", atm.Select(a => $"bar {a.BarSeq} strike {F(a.AtmStrike)} spot {F(a.Spot)} {a.UnavailableReason}"))));

        var rows = (await observer.OptionStrikeBars.AsNoTracking().Where(x => x.SessionId == session.Id).ToListAsync())
            .GroupBy(x => (x.Token, x.BarSeq))
            .Select(g => g.OrderByDescending(r => r.MetricsVersion == OptionStrikeBarMetrics.MetricsVersion).ThenByDescending(r => r.MetricsVersion, StringComparer.Ordinal).First())
            .ToList();
        var first = rows.Where(x => x.BarSeq == 1).ToList();
        report.AppendLine().AppendLine($"Bar 1 strike rows: {first.Count}. Null values: PriceStart {first.Count(x => x.PriceStart is null)}, PriceEnd {first.Count(x => x.PriceEnd is null)}, "
            + $"IvStart {first.Count(x => x.IvStart is null)}, IvEnd {first.Count(x => x.IvEnd is null)}, DeltaStart {first.Count(x => x.DeltaStart is null)}, DeltaEnd {first.Count(x => x.DeltaEnd is null)}, VegaStart {first.Count(x => x.VegaStart is null)}, VegaEnd {first.Count(x => x.VegaEnd is null)}.");

        await using var ticks = Ticks(ReadOnly(admin, "replay_trading"));
        var reader = new AdaptiveSourceTickReader();
        var tokens = rows.Select(x => x.Token).Distinct().ToList();
        var spot = await ticks.Instruments.AsNoTracking().Where(x => x.AsOfDate == day && x.Underlying == "NIFTY" && x.InstrumentType == InstrumentType.Index).Select(x => x.Token).FirstOrDefaultAsync();
        if (spot is not null) tokens.Add(spot);
        var raw = (await reader.ReadRawSessionAsync(ticks, day, tokens, bar1.StartAvailableAtUtc.AddMinutes(5), default))
            .GroupBy(x => x.Token).ToDictionary(g => g.Key, g => g.Select(x => x.Tick).OrderBy(x => x.Id).ToList());
        static DateTimeOffset Available(ObserverRawTick t) => t.ReceivedAt > t.ExchangeTimestamp ? t.ReceivedAt : t.ExchangeTimestamp;
        if (spot is not null)
        {
            var s = raw.GetValueOrDefault(spot) ?? [];
            var before = s.Where(t => Available(t) <= bar1.StartAvailableAtUtc && t.Last > 0d).OrderBy(Available).LastOrDefault();
            var any = s.Where(t => Available(t) >= At(day, 9, 15) && t.Last > 0d).OrderBy(Available).FirstOrDefault();
            report.AppendLine().AppendLine($"Spot [{spot}]: latest tick at or before the start of bar 1: {(before.Id == 0 ? "none since 09:14" : $"{T(Available(before))} ({(bar1.StartAvailableAtUtc - Available(before)).TotalSeconds:0.0}s old)")}; first tick from 09:15: {(any.Id == 0 ? "none" : T(Available(any)))}.");
        }

        string Baseline(List<AdaptiveOptionStrikeBarRow> mine, Func<AdaptiveOptionStrikeBarRow, double?> start, Func<AdaptiveOptionStrikeBarRow, double?> end, bool delta)
        {
            bool Ok(double? v) => v is { } x && double.IsFinite(x) && (delta ? Math.Abs(x) : x) > 0d;
            var expected = 1;
            foreach (var r in mine)
            {
                if (r.BarSeq != expected++) return $"gap before bar {r.BarSeq}";
                if (Ok(start(r))) return $"bar {r.BarSeq} start";
                if (Ok(end(r))) return $"bar {r.BarSeq} end";
            }
            return "none";
        }

        report.AppendLine().AppendLine("Per contract (stored rows only, before the served-row attestation):").AppendLine()
            .AppendLine("| strike | side | token | first tick from 09:15 | first two-sided quote | quote at bar 1 start (age s) | bar 1 PriceStart | IV baseline | Delta baseline | Vega baseline |")
            .AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var g in rows.GroupBy(x => x.Token).OrderBy(g => g.First().Strike).ThenBy(g => g.First().Side))
        {
            var mine = g.OrderBy(x => x.BarSeq).ToList();
            var q = (raw.GetValueOrDefault(g.Key) ?? []).OrderBy(Available).ToList();
            var firstTick = q.FirstOrDefault(t => Available(t) >= At(day, 9, 15));
            var firstTwo = q.FirstOrDefault(t => Available(t) >= At(day, 9, 15) && t.Bid > 0d && t.Ask >= t.Bid);
            var atStart = q.LastOrDefault(t => Available(t) <= bar1.StartAvailableAtUtc && t.Bid > 0d && t.Ask >= t.Bid);
            report.AppendLine($"| {mine[0].Strike:0} | {mine[0].Side} | {g.Key} | {(firstTick.Id == 0 ? "none" : T(Available(firstTick)))} | {(firstTwo.Id == 0 ? "none" : T(Available(firstTwo)))} | "
                + $"{(atStart.Id == 0 ? "none" : (bar1.StartAvailableAtUtc - Available(atStart)).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture))} | {F(mine.FirstOrDefault(x => x.BarSeq == 1)?.PriceStart)} | "
                + $"{Baseline(mine, r => r.IvStart, r => r.IvEnd, false)} | {Baseline(mine, r => r.DeltaStart, r => r.DeltaEnd, true)} | {Baseline(mine, r => r.VegaStart, r => r.VegaEnd, false)} |");
        }
    }

    // ------------------------------------------------------------------------------------------------ 4. fills against Top-5 depth

    // the four strategies' configured values (premium band maximum, entry and exit slippage); this section only reports, it changes nothing
    const double PremiumMax = 150d, Slippage = 0.1d;
    const int EntryLifetimeSeconds = 60;

    /// <summary>Walks the eligible levels of one side, best first, for the whole quantity. Nothing beyond the recorded five levels is assumed.</summary>
    static (long Available, double? Vwap, int Levels) Walk(Depth5Book book, bool buy, long quantity)
    {
        long available = 0, left = quantity; var value = 0d; var used = 0;
        foreach (var level in (buy ? book.Asks : book.Bids).Where(l => !l.IsEmpty))
        {
            if (buy && level.Price > PremiumMax + 1e-9) break;
            available += level.Qty;
            if (left <= 0) continue;
            var take = Math.Min(left, level.Qty);
            value += take * level.Price; left -= take; used++;
        }

        return (available, left <= 0 ? value / quantity : null, used);
    }

    static string Describe(Depth5Book? book, bool buy, long quantity)
    {
        if (book is null) return "no usable book";
        var (available, vwap, levels) = Walk(book, buy, quantity);
        if (vwap is not { } v) return $"INSUFFICIENT: {available} of {quantity} on eligible levels";
        var best = (buy ? book.Asks : book.Bids)[0].Price;
        var floored = buy ? Math.Max(v, best + Slippage) : Math.Min(v, best - Slippage);
        var added = buy ? v + Slippage : v - Slippage;
        return $"{available} eligible, {levels} level(s), VWAP {v:0.####}; worse of VWAP and best{(buy ? "+" : "-")}slip {floored:0.####}; VWAP{(buy ? "+" : "-")}slip {added:0.####}";
    }

    static async Task DepthFillsAsync(NpgsqlConnectionStringBuilder admin, StringBuilder report)
    {
        var events = new List<(string Strategy, string Kind, JsonElement Payload)>();
        await using (var c = new NpgsqlConnection(ReadOnly(admin, "replay_ledger")))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT strategy_id, kind, payload_json FROM pev2.pev2_events WHERE kind IN ('EntryOrderPlaced', 'EntryFilled', 'ExitRequested', 'ExitFilled', 'PartialExitRequested', 'PartialExitFilled') ORDER BY at_utc_ticks, event_id", c);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) events.Add((r.GetString(0), r.GetString(1), JsonDocument.Parse(r.GetString(2)).RootElement.Clone()));
        }

        var fills = events.Where(e => e.Kind.EndsWith("Filled", StringComparison.Ordinal)).ToList();
        if (fills.Count == 0) { report.AppendLine("The ledger has no fill."); return; }
        await using var ticks = Ticks(ReadOnly(admin, "replay_trading"));
        var tokenOf = new Dictionary<string, string>(StringComparer.Ordinal);      // position id -> token (exit events carry only the position)
        foreach (var e in events.Where(e => e.Kind == "EntryFilled")) tokenOf[e.Payload.GetProperty("PositionId").GetString()!] = e.Payload.GetProperty("Token").GetString()!;

        report.AppendLine($"Eligible levels: every recorded bid for a sell; asks up to {PremiumMax} for a buy. A usable book is the production depth rule: all five levels from one depth update, not since superseded by a Level-1 change, at most {Depth5Freshness.Limit.TotalSeconds:0} s old.");
        report.AppendLine("\"Same row\" takes the five levels stored on the fill tick as they are; on a Level-1-only row the deeper levels are older, so that column is not evidence of liquidity.").AppendLine();
        report.AppendLine("| strategy | fill | token | quantity | best level at the fill tick | same row, all levels | usable book at the fill tick | first usable book after the decision | recorded price |");
        report.AppendLine("|---|---|---|---|---|---|---|---|---|");

        int total = 0, beyondBest = 0, usableEnough = 0, usableShort = 0, noUsable = 0;
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (strategy, kind, p) in fills)
        {
            var buy = kind == "EntryFilled";
            var token = buy ? p.GetProperty("Token").GetString()! : tokenOf.GetValueOrDefault(p.GetProperty("PositionId").GetString()!);
            if (token is null) { report.AppendLine($"| {strategy} | {kind} | unknown position | | | | | | |"); continue; }
            tokens.Add(token);
            var quantity = p.GetProperty("Quantity").GetInt64();
            var tickId = p.GetProperty("QuoteTickId").GetInt64();
            var quoteAt = p.GetProperty("QuoteAvailableAt").GetDateTimeOffset();
            var request = events.Where(e => e.Strategy == strategy && e.Kind == (buy ? "EntryOrderPlaced" : kind == "ExitFilled" ? "ExitRequested" : "PartialExitRequested"))
                .Select(e => e.Payload).Where(q => q.GetProperty("At").GetDateTimeOffset() <= p.GetProperty("At").GetDateTimeOffset()
                    && q.GetProperty(buy ? "IntentId" : "PositionId").GetString() == p.GetProperty(buy ? "IntentId" : "PositionId").GetString()).LastOrDefault();
            var decided = request.ValueKind == JsonValueKind.Object ? request.GetProperty("Decision").GetProperty("AvailableAt").GetDateTimeOffset() : quoteAt;

            var from = decided.AddMinutes(-2); var to = decided.AddSeconds(EntryLifetimeSeconds + 10);
            if (to < quoteAt.AddSeconds(10)) to = quoteAt.AddSeconds(10);
            var rows = await ticks.Ticks.AsNoTracking().Where(t => t.Token == token && t.ReceivedAt >= from && t.ReceivedAt <= to).OrderBy(t => t.Id)
                .Select(t => new { t.Id, t.ExchangeTimestamp, t.ReceivedAt, t.Depth }).ToListAsync();
            var normalizer = new AdaptiveDepthNormalizer();
            var observations = rows.Select(t => normalizer.Process(new DepthRawRow(token, t.Id, t.ExchangeTimestamp, t.ReceivedAt, t.Depth))).OfType<Depth5Observation>()
                .OrderBy(o => o.AvailableAt).ThenBy(o => o.Id).ToList();

            var own = rows.FirstOrDefault(t => t.Id == tickId)?.Depth;
            var sameRow = own is null ? null : Depth5Mapping.FromMarketDepth(own);
            var best = sameRow is null ? (long?)null : (buy ? sameRow.Asks : sameRow.Bids)[0].Qty;
            var usable = Depth5Freshness.BookAt(observations, quoteAt);
            var next = observations.FirstOrDefault(o => o.AvailableAt > decided && o.Book is { IsValid: true } && o.AvailableAt <= decided.AddSeconds(EntryLifetimeSeconds));

            total++;
            if (best is { } b && b < quantity)
            {
                beyondBest++;
                if (usable is null) noUsable++; else if (Walk(usable, buy, quantity).Vwap is null) usableShort++; else usableEnough++;
            }

            report.AppendLine($"| {strategy} | {kind} {T(quoteAt)} | {token} | {quantity} | {best?.ToString() ?? "?"}{(best < quantity ? " SHORT" : "")} | {(sameRow is { IsValid: true } ? Describe(sameRow, buy, quantity) : $"invalid ({sameRow?.Validity.ToString() ?? "no depth"})")} | "
                + $"{Describe(usable, buy, quantity)} | {(next is null ? "none within 60 s" : $"{T(next.AvailableAt)} (+{(next.AvailableAt - decided).TotalSeconds:0.000}s): {Describe(next.Book, buy, quantity)}")} | {p.GetProperty("FillPrice")} |");
        }

        report.AppendLine().AppendLine($"Fills: {total}. Larger than the best level on the fill tick: {beyondBest}. Of those, the usable book at that instant covers the quantity: {usableEnough}; does not cover it: {usableShort}; no usable book at that instant: {noUsable}.");

        // quantity units: if recorded depth quantities are whole multiples of the lot size they are contract units, comparable with the order quantity
        long levels = 0, notMultiple = 0;
        foreach (var token in tokens)
        {
            var sample = await ticks.Ticks.AsNoTracking().Where(t => t.Token == token).OrderBy(t => t.Id).Select(t => t.Depth).Take(5000).ToListAsync();
            foreach (var d in sample)
            {
                if (d is null) continue;
                var book = Depth5Mapping.FromMarketDepth(d);
                foreach (var l in book.Bids.Concat(book.Asks).Where(l => !l.IsEmpty)) { levels++; if (l.Qty % 65 != 0) notMultiple++; }
            }
        }

        report.AppendLine($"Quantity units: {levels} non-empty levels sampled over {tokens.Count} token(s); {notMultiple} are not a multiple of the lot size 65.");
    }

    // ------------------------------------------------------------------------------------------------ 3. paper entries

    static async Task EntriesAsync(DateOnly day, NpgsqlConnectionStringBuilder admin, StringBuilder report)
    {
        var events = new List<(string Strategy, string Kind, int Bar, JsonElement Payload)>();
        await using (var c = new NpgsqlConnection(ReadOnly(admin, "replay_ledger")))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT strategy_id, kind, bar_seq, payload_json FROM pev2.pev2_events WHERE kind IN ('EntryOrderPlaced', 'EntryFilled', 'Avg5EntryEvidence') ORDER BY at_utc_ticks, event_id", c);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) events.Add((r.GetString(0), r.GetString(1), r.GetInt32(2), JsonDocument.Parse(r.GetString(3)).RootElement.Clone()));
        }

        report.AppendLine($"Entry events in the ledger: {events.Count}.");
        await using var ticks = Ticks(ReadOnly(admin, "replay_trading"));
        await using var observer = Observer(ReadOnly(admin, AdaptiveObserverDbContext.DatabaseName));
        var session = await observer.Sessions.AsNoTracking().Where(x => x.TradeDate == day && x.ModelVersion == AdaptiveFixedClockV1.ModelVersion).OrderByDescending(x => x.Id).FirstOrDefaultAsync();
        string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : "-";

        async Task<string> TickText(long id, string token, DateTimeOffset notAfter, Func<double, double, string> check)
        {
            var found = (await ticks.Ticks.AsNoTracking().Where(t => t.Id == id)
                .Select(t => new { t.Token, t.ReceivedAt, Bid = t.Depth == null ? 0m : t.Depth.Bid1Price, Ask = t.Depth == null ? 0m : t.Depth.Ask1Price, AskQty = t.Depth == null ? 0L : t.Depth.Ask1Qty }).ToListAsync()).FirstOrDefault();
            if (found is null) return $"tick {id}: NOT FOUND";
            var newer = await ticks.Ticks.AsNoTracking().CountAsync(t => t.Token == token && t.Id > id && t.ReceivedAt <= notAfter);
            return $"tick {id}: token {found.Token}{(found.Token == token ? "" : " MISMATCH")}, received {T(found.ReceivedAt)}, bid {found.Bid}, ask {found.Ask}, ask quantity {found.AskQty}; later ticks of the token received up to {T(notAfter)}: {newer}; {check((double)found.Bid, (double)found.Ask)}";
        }

        foreach (var (strategy, kind, bar, p) in events)
        {
            report.AppendLine().AppendLine($"### {strategy} {kind}, bar {bar}");
            if (kind == "EntryOrderPlaced")
            {
                var decision = p.GetProperty("Decision");
                report.AppendLine($"- order: token {S(p, "Token")} strike {S(p, "Strike")} {S(p, "Right")} quantity {S(p, "Quantity")}, selected ask {S(p, "SelectedAsk")}, decided {T(decision.GetProperty("AvailableAt").GetDateTimeOffset())}");
            }
            else if (kind == "EntryFilled")
            {
                var price = p.GetProperty("FillPrice").GetDouble();
                var at = p.GetProperty("At").GetDateTimeOffset();
                report.AppendLine($"- fill: token {S(p, "Token")} quantity {S(p, "Quantity")} price {S(p, "FillPrice")} at {T(at)}, recorded displayed quantity {S(p, "DisplayedQuantity")}");
                report.AppendLine("- " + await TickText(p.GetProperty("QuoteTickId").GetInt64(), S(p, "Token"), at, (_, ask) => $"ask + 0.10 = {F(ask + 0.1)}: {(Math.Abs(ask + 0.1 - price) < 1e-6 ? "matches the fill price" : "DOES NOT MATCH the fill price")}"));
            }
            else
            {
                var token = S(p, "ReferenceToken");
                var through = p.GetProperty("AverageBarSeq").GetInt32();
                var average = p.GetProperty("Average").GetDouble();
                var mid = p.GetProperty("ReferenceMid").GetDouble();
                report.AppendLine($"- Avg5: reference {token}, mid {F(mid)}, average {F(average)} through bar {through}, signal {S(p, "SignalAt")}, execution token {S(p, "ExecutionToken")}, delay {S(p, "EntryDelaySeconds")}s");
                if (session is null) { report.AppendLine("- no session: average not recomputed"); continue; }
                var prices = (await observer.OptionStrikeBars.AsNoTracking().Where(x => x.SessionId == session.Id && x.Token == token && x.BarSeq > through - 5 && x.BarSeq <= through).ToListAsync())
                    .GroupBy(x => x.BarSeq).OrderBy(g => g.Key)
                    .Select(g => g.OrderByDescending(r => r.MetricsVersion == OptionStrikeBarMetrics.MetricsVersion).First()).Select(x => (x.BarSeq, x.PriceEnd)).ToList();
                var again = prices.Count == 5 && prices.All(x => x.PriceEnd is > 0d) ? prices.Average(x => x.PriceEnd!.Value) : (double?)null;
                report.AppendLine($"- recomputed from stored PriceEnd ({string.Join(", ", prices.Select(x => $"bar {x.BarSeq}: {F(x.PriceEnd)}"))}): {F(again)} {(again is { } a && Math.Abs(a - average) < 1e-6 ? "matches" : "DOES NOT MATCH")}; mid below average: {mid < average}");
                var at = p.GetProperty("At").GetDateTimeOffset();
                var quote = (await ticks.Ticks.AsNoTracking().Where(t => t.Token == token && t.ReceivedAt <= at && t.ReceivedAt >= at.AddSeconds(-10))
                    .Select(t => new { t.Id, t.ReceivedAt, Bid = t.Depth == null ? 0m : t.Depth.Bid1Price, Ask = t.Depth == null ? 0m : t.Depth.Ask1Price }).ToListAsync())
                    .Where(t => t.Bid > 0m && t.Ask >= t.Bid && Math.Abs((double)(t.Bid + t.Ask) / 2d - mid) < 1e-6).OrderByDescending(t => t.ReceivedAt).FirstOrDefault();
                report.AppendLine(quote is null ? "- no recorded quote of the reference with that mid in the 10 s before the fill" : $"- recorded quote with that mid: tick {quote.Id} received {T(quote.ReceivedAt)}, {(at - quote.ReceivedAt).TotalSeconds:0.000}s before the fill");
            }
        }
    }
}
