using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.Persistence;

namespace ResearchDatasetExport;

/// <summary>Phase A: read-only discovery of what the database holds. Writes discovery.md; exports nothing.</summary>
public static class Discovery
{
    public sealed record DayFacts(
        DateOnly Day, string FutureToken, string FutureSymbol, DateOnly FutureExpiry, int FutureCount, DateOnly WeeklyExpiry, int Dte, bool OpeningComplete, int OpeningMinutes, long FuturesVolume, long ExpectedBarsX100,
        int CompleteBars, long PartialVolume, long FuturesTicks, bool HasSpot, long SpotTicks, string SpotFirst, string SpotLast, long VixTicks, string VixFirst, string VixLast,
        double[] FutDepthShare, double[] OptDepthShare, long OptTicks, int UniverseCount, int RecordedCount, string RecordedStrikes, string UniverseStrikes, string Unrecorded, string Gaps, string Silences);

    public static async Task<List<DayFacts>> CollectAsync(NiftySignalDbContext db, CancellationToken ct, Action<string>? log = null, ISet<DateOnly>? authorized = null)
    {
        var result = new List<DayFacts>();
        foreach (var day in authorized is null ? await Stage1.TradingDatesAsync(db, ct) : ResearchSessionRegistry.Allowed(await Stage1.TradingDatesAsync(db, ct), authorized))
        {
            log?.Invoke("discovering " + Infra.Date(day));
            var inst = await Stage1.ResolveAsync(db, day, ct);
            if (inst is null)
            {
                continue;
            }

            var lo = Infra.IstTime(day, 9, 14);
            var hi = Infra.IstTime(day, 15, 31);
            var open = Infra.IstTime(day, 9, 15);
            var cutoff = Infra.IstTime(day, 9, 30);
            var close = Infra.IstTime(day, 15, 30);

            // futures: clean + enrich exactly as production (per-token normalizer in Id order)
            var normalizer = new AdaptiveIncrementalTickNormalizer();
            var enricher = new AdaptiveTradeFlowEnricher();
            var definition = new AdaptiveSessionDefinition(day, inst.Future.Token, inst.Future.TradingSymbol, inst.Future.ExpiryDate ?? day, inst.Future.LotSize, AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars);
            var builder = new ExactAdaptiveFuturesBarBuilder(definition);
            var clean = new List<CleanObserverTick>();
            long futTicks = 0, futDepth = 0;
            var futLevel = new long[5];
            await foreach (var t in Stage1.ReadAsync(db, [inst.Future.Token], lo, hi, ct))
            {
                futTicks++;
                CountDepth(t, ref futDepth, futLevel);
                if (normalizer.Process(t.Token, t.ToObserver()) is { } c)
                {
                    clean.Add(c);
                }
            }

            clean.Sort((a, b) => a.AvailableAt != b.AvailableAt ? a.AvailableAt.CompareTo(b.AvailableAt) : a.Id.CompareTo(b.Id));
            var session = clean.Where(x => x.AvailableAt >= open && x.AvailableAt <= hi).ToList();
            long volume = 0;
            foreach (var c in session)
            {
                var e = enricher.Process(c);
                if (c.AvailableAt <= close)
                {
                    volume += e.TradeVolume;
                }

                builder.Add(e);
            }

            var minutes = AdaptiveOpeningCoverage.CoveredMinutes(session, open, cutoff);
            var silences = new List<(double Seconds, DateTimeOffset From)>();
            for (var i = 1; i < session.Count; i++)
            {
                if (session[i].AvailableAt > close)
                {
                    break;
                }

                var gap = (session[i].AvailableAt - session[i - 1].AvailableAt).TotalSeconds;
                if (gap >= 30)
                {
                    silences.Add((gap, session[i - 1].AvailableAt));
                }
            }

            // spot / vix
            async Task<(long, string, string)> Stat(string token)
            {
                var q = db.Ticks.AsNoTracking().Where(t => t.Token == token && t.ExchangeTimestamp >= lo && t.ReceivedAt >= lo && t.ExchangeTimestamp <= hi && t.ReceivedAt <= hi);
                var n = await q.LongCountAsync(ct);
                if (n == 0)
                {
                    return (0, "", "");
                }

                var min = await q.MinAsync(t => t.ExchangeTimestamp, ct);
                var max = await q.MaxAsync(t => t.ExchangeTimestamp, ct);
                return (n, Infra.IstText(min), Infra.IstText(max));
            }

            var spot = await Stat(Infra.SpotToken);
            var vix = await Stat(Infra.VixToken);

            // options: per-token counts + depth population by SQL aggregates
            var optTokens = inst.WeeklyOptions.Select(x => x.Token).ToArray();
            var perToken = await db.Ticks.AsNoTracking().Where(t => optTokens.Contains(t.Token) && t.ExchangeTimestamp >= lo && t.ReceivedAt >= lo && t.ExchangeTimestamp <= hi && t.ReceivedAt <= hi)
                .GroupBy(t => t.Token).Select(g => new { Token = g.Key, N = g.LongCount() }).ToListAsync(ct);
            var optQuery = db.Ticks.AsNoTracking().Where(t => optTokens.Contains(t.Token) && t.ExchangeTimestamp >= lo && t.ReceivedAt >= lo && t.ExchangeTimestamp <= hi && t.ReceivedAt <= hi);
            var optTotal = perToken.Sum(x => x.N);
            var optWithDepth = await optQuery.LongCountAsync(t => t.Depth != null, ct);
            var optLevels = new double[5];
            if (optTotal > 0)
            {
                optLevels[0] = await optQuery.LongCountAsync(t => t.Depth != null && t.Depth.Bid1Qty > 0 && t.Depth.Ask1Qty > 0, ct) / (double)optTotal;
                optLevels[1] = await optQuery.LongCountAsync(t => t.Depth != null && t.Depth.Bid2Qty > 0 && t.Depth.Ask2Qty > 0, ct) / (double)optTotal;
                optLevels[2] = await optQuery.LongCountAsync(t => t.Depth != null && t.Depth.Bid3Qty > 0 && t.Depth.Ask3Qty > 0, ct) / (double)optTotal;
                optLevels[3] = await optQuery.LongCountAsync(t => t.Depth != null && t.Depth.Bid4Qty > 0 && t.Depth.Ask4Qty > 0, ct) / (double)optTotal;
                optLevels[4] = await optQuery.LongCountAsync(t => t.Depth != null && t.Depth.Bid5Qty > 0 && t.Depth.Ask5Qty > 0, ct) / (double)optTotal;
            }

            var recorded = perToken.Where(x => x.N > 0).Select(x => x.Token).ToHashSet(StringComparer.Ordinal);
            string Strikes(IEnumerable<NiftySignal.Domain.Entities.Instrument> items)
            {
                var l = items.ToList();
                return l.Count == 0 ? "none" : $"{l.Min(x => x.StrikePrice):0}-{l.Max(x => x.StrikePrice):0} ({l.Select(x => x.StrikePrice).Distinct().Count()} strikes)";
            }

            var recordedInst = inst.WeeklyOptions.Where(x => recorded.Contains(x.Token)).ToList();
            var unrecorded = inst.WeeklyOptions.Where(x => !recorded.Contains(x.Token)).Select(x => $"{x.StrikePrice:0}{(x.OptionType == OptionType.Call ? "CE" : "PE")}").ToList();

            // data gaps overlapping the market window
            var gaps = await db.DataGaps.AsNoTracking().Where(g => g.StartedAt <= close && (g.EndedAt == null || g.EndedAt >= open)).OrderBy(g => g.StartedAt).ToListAsync(ct);
            var gapText = gaps.Count == 0
                ? "none"
                : string.Join("; ", gaps.Take(12).Select(g => $"{Infra.IstText(g.StartedAt)[11..19]}..{(g.EndedAt is { } e ? Infra.IstText(e)[11..19] : "open")} ({((g.EndedAt ?? close) - g.StartedAt).TotalSeconds:0}s)")) + (gaps.Count > 12 ? $"; +{gaps.Count - 12} more" : "");
            var silenceText = silences.Count == 0
                ? "none >= 30 s"
                : $"{silences.Count} gaps >= 30 s, longest {silences.Max(x => x.Seconds):0} s; " + string.Join(", ", silences.OrderByDescending(x => x.Seconds).Take(5).Select(x => $"{x.Seconds:0}s@{Infra.IstText(x.From)[11..19]}"));

            result.Add(new DayFacts(
                day, inst.Future.Token, inst.Future.TradingSymbol, inst.Future.ExpiryDate ?? day, inst.AllFutures.Count, inst.WeeklyExpiry, inst.WeeklyExpiry.DayNumber - day.DayNumber, minutes == 15, minutes, volume, volume * 100 / AdaptiveFixedClockV1.BarVolume,
                builder.Bars.Count(x => x.IsComplete), builder.PartialVolume, futTicks, spot.Item1 > 0, spot.Item1, spot.Item2, spot.Item3, vix.Item1, vix.Item2, vix.Item3,
                futLevel.Select(x => futTicks == 0 ? 0d : x / (double)futTicks).ToArray(), optLevels, optTotal, inst.WeeklyOptions.Count, recordedInst.Count, Strikes(recordedInst), Strikes(inst.WeeklyOptions),
                unrecorded.Count == 0 ? "none" : string.Join(' ', unrecorded.Take(40)) + (unrecorded.Count > 40 ? $" (+{unrecorded.Count - 40})" : ""), gapText, silenceText));
        }

        return result;
    }

    private static void CountDepth(RawTick t, ref long withDepth, long[] level)
    {
        if (t.Depth is not { } d)
        {
            return;
        }

        withDepth++;
        for (var i = 0; i < 5; i++)
        {
            if (d.Qty[i] > 0 && d.Qty[5 + i] > 0)
            {
                level[i]++;
            }
        }
    }

    public static string Markdown(IReadOnlyList<DayFacts> facts)
    {
        string P(double v) => (v * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        var sb = new StringBuilder();
        sb.AppendLine("# Research dataset v2 - Phase A discovery").AppendLine();
        sb.AppendLine("Read-only discovery of the local database (`niftysignal_vm_copy`). Window per date: 09:14-15:31 IST on ExchangeTimestamp and ReceivedAt. Nothing was written to the database.").AppendLine();
        sb.AppendLine($"Trading dates with NIFTY futures instruments: **{facts.Count}** ({(facts.Count == 0 ? "-" : Infra.Date(facts[0].Day) + " .. " + Infra.Date(facts[^1].Day))}).").AppendLine();
        sb.AppendLine("## 1. Dates, futures and expiries").AppendLine();
        sb.AppendLine("Future = nearest-expiry NIFTY future of the day (`ORDER BY ExpiryDate`, first), weekly option expiry = smallest option expiry in that day's instrument master (the rules of `AdaptiveSessionCoordinator.TryCreateFixedAsync`). Volume = sum of traded-quantity increments of the cleaned futures tape with availability in [09:15, 15:30] (units of the observer, see `fut_volume`). Complete bars come from `ExactAdaptiveFuturesBarBuilder` with Q = 13,650 over [09:15, 15:31].").AppendLine();
        sb.AppendLine("| date | fut token | fut symbol | fut expiry | weekly expiry | DTE | 09:15-09:30 coverage (min of 15) | futures volume 09:15-15:30 | volume / 13,650 | complete bars | partial qty | futures ticks |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var f in facts)
        {
            sb.AppendLine($"| {Infra.Date(f.Day)} | {f.FutureToken} | {f.FutureSymbol} | {Infra.Date(f.FutureExpiry)} | {Infra.Date(f.WeeklyExpiry)} | {f.Dte} | {(f.OpeningComplete ? "complete" : "**INCOMPLETE**")} ({f.OpeningMinutes}) | {f.FuturesVolume} | {f.ExpectedBarsX100 / 100.0:0.00} | {f.CompleteBars} | {f.PartialVolume} | {f.FuturesTicks} |");
        }

        sb.AppendLine().AppendLine("## 2. Spot (26000) and India VIX (26017)").AppendLine();
        sb.AppendLine("| date | spot ticks | spot first | spot last | VIX ticks | VIX first | VIX last | flag |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var f in facts)
        {
            sb.AppendLine($"| {Infra.Date(f.Day)} | {f.SpotTicks} | {f.SpotFirst} | {f.SpotLast} | {f.VixTicks} | {f.VixFirst} | {f.VixLast} | {(f.HasSpot ? "" : "**NO SPOT**")}{(f.VixTicks == 0 ? " **NO VIX**" : "")} |");
        }

        sb.AppendLine().AppendLine("## 3. Depth population").AppendLine();
        sb.AppendLine("Share of ticks whose level L carries a populated book (bid qty > 0 and ask qty > 0), over ALL ticks of the instrument group in the window (a tick with no depth snapshot counts as unpopulated).").AppendLine();
        sb.AppendLine("| date | futures L1 | L2 | L3 | L4 | L5 | options ticks | options L1 | L2 | L3 | L4 | L5 |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var f in facts)
        {
            sb.AppendLine($"| {Infra.Date(f.Day)} | {string.Join(" | ", f.FutDepthShare.Select(P))} | {f.OptTicks} | {string.Join(" | ", f.OptDepthShare.Select(P))} |");
        }

        sb.AppendLine().AppendLine("## 4. Recorded option contracts versus the production universe").AppendLine();
        sb.AppendLine("Production freezes the universe from the instrument master (every option of the weekly expiry, regardless of ticks). \"Recorded\" = universe contracts with at least one tick in the window.").AppendLine();
        sb.AppendLine("| date | universe contracts | recorded contracts | universe strikes | recorded strikes | in universe, no ticks |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var f in facts)
        {
            sb.AppendLine($"| {Infra.Date(f.Day)} | {f.UniverseCount} | {f.RecordedCount} | {f.UniverseStrikes} | {f.RecordedStrikes} | {f.Unrecorded} |");
        }

        sb.AppendLine().AppendLine("## 5. Data gaps and futures silences").AppendLine();
        sb.AppendLine("| date | data_gaps rows overlapping 09:15-15:30 | futures tick silences (availability gaps >= 30 s inside the session) |");
        sb.AppendLine("|---|---|---|");
        foreach (var f in facts)
        {
            sb.AppendLine($"| {Infra.Date(f.Day)} | {f.Gaps} | {f.Silences} |");
        }

        sb.AppendLine().AppendLine("## 6. Usability for a fixed-clock session").AppendLine();
        var usable = facts.Count(f => f.OpeningComplete && f.CompleteBars >= AdaptiveFixedClockV1.RollingWindowBars);
        sb.AppendLine($"* Dates that pass the production eligibility for Strong-threshold calibration (complete 09:15-09:30 coverage and >= 10 complete bars): **{usable} of {facts.Count}**.");
        foreach (var f in facts.Where(f => !f.OpeningComplete || f.CompleteBars < AdaptiveFixedClockV1.RollingWindowBars))
        {
            sb.AppendLine($"* {Infra.Date(f.Day)}: flagged - opening coverage {f.OpeningMinutes}/15 min, {f.CompleteBars} complete bars (kept in the dataset, excluded from the Strong calibration pool).");
        }

        foreach (var f in facts.Where(f => !f.HasSpot))
        {
            sb.AppendLine($"* {Infra.Date(f.Day)}: no spot ticks - basis columns will be empty with a reason.");
        }

        return sb.ToString();
    }
}
