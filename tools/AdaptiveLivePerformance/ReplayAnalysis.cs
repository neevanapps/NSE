// ANALYSIS of a replayed session (read-only on the replay observer database).
//
//   ADAPTIVE_PERF_STAGES=replay-analyze
//
//   1. Greek check: for every completed bar, the three Total option grids (ITM-shifted, ATM, OTM-shifted) and the five windows, the IV / Delta / Vega changes served by the Dashboard's production
//      query are compared with a second, separately written calculation over the stored per-strike rows.
//   2. Depth L5 coverage: why contract bars have no usable evidence, why direction cells are unavailable, and what the all-bars rule leaves out. The "if the rule were different" figures are counts
//      only: nothing is implemented and no value is computed under another rule.

using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.MarketSummary;

static class ReplayAnalysis
{
    const double Tolerance = 1e-9;

    sealed class Factory(DbContextOptions<AdaptiveObserverDbContext> options) : IDbContextFactory<AdaptiveObserverDbContext>
    {
        public AdaptiveObserverDbContext CreateDbContext() => new(options);
    }

    sealed class Tally : Dictionary<string, int>
    {
        public Tally() : base(StringComparer.Ordinal) { }
        public void Hit(string key) => this[key] = this.GetValueOrDefault(key) + 1;
    }

    static string F(double? v) => v is { } x ? x.ToString("0.########", CultureInfo.InvariantCulture) : "unavailable";

    static double? Start(string greek, AdaptiveOptionStrikeBarRow r) => greek == "IV" ? r.IvStart : greek == "Delta" ? r.DeltaStart : r.VegaStart;

    static double? End(string greek, AdaptiveOptionStrikeBarRow r) => greek == "IV" ? r.IvEnd : greek == "Delta" ? r.DeltaEnd : r.VegaEnd;

    /// <summary>Distinct contracts per (Greek, baseline position).</summary>
    sealed class Distinct : Dictionary<string, HashSet<string>>
    {
        public Distinct() : base(StringComparer.Ordinal) { }
        public void Hit(string key, string item) { if (!TryGetValue(key, out var set)) this[key] = set = []; set.Add(item); }
    }

    static string Pct(int n, int of) => of == 0 ? "-" : (100d * n / of).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    public static async Task<int> RunAsync(DateOnly day, NpgsqlConnectionStringBuilder admin, string outDir)
    {
        var cs = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = AdaptiveObserverDbContext.DatabaseName, Options = "-c default_transaction_read_only=on" }.ConnectionString;
        var options = new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(cs).Options;
        var service = new AdaptiveObserverDataService(new Factory(options), NullLogger<AdaptiveObserverDataService>.Instance);

        AdaptiveSessionStateRow? session;
        int last;
        List<AdaptiveFutureBarRow> bars;
        List<AdaptiveOptionStrikeBarRow> strikeRows;
        List<AdaptiveOptionStrikeBarRow> served;
        Dictionary<(string Token, int Bar), AdaptiveOptionsDepth5Row> depthStored;
        Dictionary<(string Token, int Bar), DepthBar> depthServed;
        var depthWithheld = new List<(string Token, int BarSeq, string Reason)>();
        await using (var db = new AdaptiveObserverDbContext(options))
        {
            session = await db.Sessions.AsNoTracking().Where(x => x.TradeDate == day && (x.ModelVersion == OpeningVolumeProjectionV1.ModelVersion || x.ModelVersion == AdaptiveFixedClockV1.ModelVersion))
                .OrderByDescending(x => x.Id).FirstOrDefaultAsync();
            if (session is null) { Console.Error.WriteLine($"No session for {day:yyyy-MM-dd} in the replay observer database. Run the replay first."); return 1; }
            bars = await db.FutureBars.AsNoTracking().Where(x => x.SessionId == session.Id).OrderBy(x => x.BarSeq).ToListAsync();
            last = bars.Count == 0 ? 0 : bars[^1].BarSeq;
            if (last == 0) { Console.Error.WriteLine("The session has no completed bar."); return 1; }
            strikeRows = await db.OptionStrikeBars.AsNoTracking().Where(x => x.SessionId == session.Id && x.BarSeq <= last).ToListAsync();
            var unverified = await UnverifiedStrikeBars.LoadAsync(db, session.Id, last, default);
            served = unverified.Exclude(strikeRows).ToList();
            depthStored = (await db.OptionsDepth5.AsNoTracking().Where(x => x.SessionId == session.Id && x.MetricsVersion == OptionDepth5Bar.MetricsVersion && x.BarSeq <= last).ToListAsync())
                .ToDictionary(x => (x.Token, x.BarSeq));
            depthServed = (await VerifiedOptionsDepth5.LoadServedRowsAsync(db, session.Id, 1, last, default, null, depthWithheld))
                .ToDictionary(x => (x.Token, x.BarSeq), Depth5Ratios.ToDepthBar);
        }

        var catalog = FixedStrikeCatalog.FromSession(session);
        if (catalog is null) { Console.Error.WriteLine("The session has no frozen option universe."); return 1; }
        var withheldBy = depthWithheld.ToDictionary(x => (x.Token, x.BarSeq), x => x.Reason);

        // one row per (token, bar), the current metrics version first
        var rows = served.Where(x => x.Expiry == catalog.Expiry).GroupBy(x => (x.Token, x.BarSeq))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.MetricsVersion == OptionStrikeBarMetrics.MetricsVersion).ThenByDescending(r => r.MetricsVersion, StringComparer.Ordinal).First());

        var compared = 0; var availableCells = 0; var mismatches = new List<string>();
        var extremes = new List<(string Greek, double Pct, double Start, double End, string Where)>();
        var distribution = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        string? worked = null;

        var rowCauses = new Tally(); var rowTotal = 0; var zeroDuration = bars.Where(b => b.DurationSeconds <= 0d).Select(b => b.BarSeq).ToHashSet();
        var cells = new Tally(); var exclusions = new Tally(); var primary = new Tally(); var fraction = new Tally();
        var whatIf = new Tally();
        var correction = new Tally();
        var history = new DepthHistory(depthServed.Select(x => (x.Key.Token, x.Value)), depthWithheld);
        var noAtm = 0;
        var baselineAt = new Distinct();

        for (var bar = 1; bar <= last; bar++)
        {
            var close = await service.LoadCloseAtmAsync(session.Id, bar);
            if (close.Strike is not { } centre) { noAtm++; continue; }
            var view = await service.LoadMarketSummaryAsync(session.Id, bar, catalog, centre, default, close.Source, close.Reason);
            var grids = new (string Name, Basket? Basket, GridSummary? Options, IReadOnlyList<DepthDirectionWindow>? Depth)[]
            {
                ("ITM-shifted", view.LowerBasket, view.Lower, view.LowerDepth),
                ("ATM", view.Basket, view.Grids.FirstOrDefault(g => g.Kind == GridKind.Total), view.TotalDepth),
                ("OTM-shifted", view.UpperBasket, view.Upper, view.UpperDepth),
            };

            // ---- row-level depth evidence: the contracts of the three grids of this bar, this bar only
            foreach (var token in grids.Where(g => g.Basket is not null).SelectMany(g => g.Basket!.Contracts).Where(c => c.Token is not null).Select(c => c.Token!).Distinct(StringComparer.Ordinal))
            {
                rowTotal++;
                if (depthServed.TryGetValue((token, bar), out var d))
                {
                    var cause = d.Usable ? "usable for Depth L5" : "stored, not usable: " + DepthCause.Of(d, DepthFamily.DepthL5);
                    if (!d.Usable && zeroDuration.Contains(bar)) cause += " (zero-duration bar)";
                    rowCauses.Hit(cause);
                }
                else if (depthStored.ContainsKey((token, bar))) rowCauses.Hit("unverified row withheld: " + withheldBy.GetValueOrDefault((token, bar), "reason not reported"));
                else rowCauses.Hit("no sidecar row stored");
            }

            foreach (var grid in grids)
            {
                // ---- Greeks: independent calculation against the served view
                if (grid.Basket is { } basket && grid.Options is { } summary)
                {
                    foreach (var w in summary.Rows)
                    {
                        if (w.FromBar is not { } from || w.Greeks is not { } served5) continue;
                        foreach (var (greek, actual) in new[] { ("IV", served5.Iv), ("Delta", served5.Delta), ("Vega", served5.Vega) })
                        {
                            var sides = new double?[2]; var counts = new int[2];
                            var trace = new StringBuilder();
                            for (var side = 0; side < 2; side++)
                            {
                                var values = new List<double>();
                                foreach (var c in basket.Contracts.Where(c => c.IsCall == (side == 0)))
                                {
                                    if (c.Token is null || !rows.TryGetValue((c.Token, bar), out var b)) continue;
                                    double? p = null;
                                    if (w.Window.Bars is null)
                                    {
                                        // Day: the contract's first valid observation, read from the observations laid out in time order; a missing row ends the search
                                        var series = Enumerable.Range(1, bar).TakeWhile(k => rows.ContainsKey((c.Token, k))).Select(k => rows[(c.Token, k)])
                                            .SelectMany(r => new[] { (r.BarSeq, AtStart: true, Value: Start(greek, r)), (r.BarSeq, AtStart: false, Value: End(greek, r)) });
                                        var found = series.FirstOrDefault(o => o.Value is { } v && double.IsFinite(v) && (greek == "Delta" ? v != 0d : v > 0d));
                                        if (found.Value is not null && !(found.BarSeq == bar && !found.AtStart))
                                        {
                                            p = found.Value;
                                            baselineAt.Hit($"{greek} | {(found.BarSeq == 1 && found.AtStart ? "session opening observation" : $"bar {found.BarSeq} {(found.AtStart ? "start" : "end")}")}", $"{c.Token}");
                                        }
                                    }
                                    else
                                    {
                                        var startBar = from > 1 ? from - 1 : 1;
                                        if (rows.TryGetValue((c.Token, startBar), out var a)) p = from > 1 ? End(greek, a) : Start(greek, a);
                                    }
                                    var q = End(greek, b);
                                    if (p is not { } previous || q is not { } current || !double.IsFinite(previous) || !double.IsFinite(current)) continue;
                                    if (greek == "Delta") { previous = Math.Abs(previous); current = Math.Abs(current); }
                                    if (!(previous > 0d) || current < 0d) continue;
                                    var change = (current / previous - 1d) * 100d;
                                    if (!double.IsFinite(change)) continue;
                                    values.Add(change);
                                    trace.AppendLine($"| {(c.IsCall ? "CE" : "PE")} | {c.Strike:0} | {c.Token} | {F(previous)} | {F(current)} | {F(change)} |");
                                    if (grid.Name == "ATM" && w.Window.Bars == 10)
                                    {
                                        if (!distribution.TryGetValue(greek, out var list)) distribution[greek] = list = [];
                                        list.Add(Math.Abs(change));
                                        extremes.Add((greek, change, previous, current, $"bar {bar}, {(c.IsCall ? "CE" : "PE")} {c.Strike:0}"));
                                    }
                                }

                                counts[side] = values.Count;
                                sides[side] = values.Count == 0 ? null : values.Sum() / values.Count;
                            }

                            double? direction = sides[0] is { } ce && sides[1] is { } pe ? ce - pe : null;
                            compared++;
                            if (direction is not null) availableCells++;
                            bool Same(double? x, double? y) => x is null ? y is null : y is { } v && Math.Abs(x.Value - v) <= Tolerance * Math.Max(1d, Math.Abs(v));
                            if (!Same(sides[0], actual.Ce.Change.Raw) || !Same(sides[1], actual.Pe.Change.Raw) || !Same(direction, actual.Direction.Raw) || counts[0] != actual.Ce.Valid || counts[1] != actual.Pe.Valid)
                                mismatches.Add($"bar {bar} {grid.Name} {w.Window.Name} {greek}: dashboard CE {F(actual.Ce.Change.Raw)} ({actual.Ce.Valid}) PE {F(actual.Pe.Change.Raw)} ({actual.Pe.Valid}) dir {F(actual.Direction.Raw)}; check CE {F(sides[0])} ({counts[0]}) PE {F(sides[1])} ({counts[1]}) dir {F(direction)}");
                            if (bar == last && grid.Name == "ATM" && w.Window.Bars == 10)
                                worked += $"\n### {greek}, ATM grid, 10 bars ending at bar {bar} (start = end of bar {from - 1})\n\n| side | strike | token | previous | current | change % |\n|---|---|---|---|---|---|\n{trace}\nCE mean {F(sides[0])}, PE mean {F(sides[1])}, direction {F(direction)}; Dashboard shows {F(actual.Direction.Raw)}.\n";
                        }
                    }
                }

                // ---- the zero-duration correction: the same cells without it (every-bar rule on all bars) against what the Dashboard now serves
                if (grid.Basket is { } gridBasket && grid.Depth is { } now)
                {
                    foreach (var (was, w) in DepthSummaryCalculator.Direction(gridBasket, GridKind.Total, history, bar).Zip(now))
                    {
                        foreach (var (metric, old, current) in new[] { ("Depth L5", was.Direction.Raw, w.Direction.Raw), ("MicroDev5", was.MicroDev5Dir.Raw, w.MicroDev5Dir.Raw), ("OFI5", was.Ofi5Dir.Raw, w.Ofi5Dir.Raw) })
                        {
                            if (old is null && current is not null) correction.Hit($"{w.Window.Name} {metric} | unavailable before, available now");
                            else if (old is not null && current is null) correction.Hit($"{w.Window.Name} {metric} | available before, unavailable now");
                            else if (old is { } o && current is { } c && o != c) correction.Hit($"{w.Window.Name} {metric} | value changed (more contracts qualify)");
                        }
                    }
                }

                // ---- depth direction cells of this grid
                foreach (var w in grid.Depth ?? [])
                {
                    var window = w.Window.Name;
                    if (w.FromBar is not { } from) { cells.Hit($"{window} | insufficient history"); continue; }
                    if (w.Direction.Raw is not null) cells.Hit($"{window} | available");
                    else cells.Hit($"{window} | unavailable");
                    var issues = w.IssuesOf(DepthFamily.DepthL5);
                    foreach (var issue in issues)
                    {
                        exclusions.Hit(window);
                        if (issue.Token is null) { primary.Hit($"{window} | contract not resolved"); continue; }
                        // every distinct cause among the excluded contract's bars, once per contract and window
                        foreach (var cause in issue.Causes) primary.Hit($"{window} | {cause.Cause}");
                        var share = (double)issue.QualifyingBars / issue.ExpectedBars;
                        fraction.Hit($"{window} | " + (issue.QualifyingBars == 0 ? "no usable bar" : share < 0.5 ? "under 50% of bars usable" : share < 0.9 ? "50-90% usable" : share < 1d ? "90% to under 100% usable" : "every bar usable (excluded by pooled denominator)"));
                        if (issue.Causes.SelectMany(c => c.Bars).Any() && issue.Causes.SelectMany(c => c.Bars).All(zeroDuration.Contains)) fraction.Hit($"{window} | of these: only zero-duration bars missing");
                    }

                    if (w.Direction.Raw is null)
                    {
                        // would both sides keep at least one contract under another coverage rule? (counts only)
                        bool Sides(Func<DepthContractIssue, bool> kept) => new[] { true, false }.All(call => w.Expected / 2 - issues.Count(x => x.IsCall == call && !(x.Token is not null && kept(x))) > 0);
                        if (Sides(x => x.QualifyingBars > 0 && x.Causes.SelectMany(c => c.Bars).All(zeroDuration.Contains))) whatIf.Hit($"{window} | zero-duration bars not required");
                        if (Sides(x => x.QualifyingBars >= 0.9 * x.ExpectedBars)) whatIf.Hit($"{window} | at least 90% of bars usable");
                        if (Sides(x => x.QualifyingBars > 0)) whatIf.Hit($"{window} | at least one usable bar");
                    }
                }
            }

            if (bar % 50 == 0) Console.WriteLine($"analysed bar {bar}/{last}");
        }

        var report = new StringBuilder();
        report.AppendLine($"# Replay analysis {day:yyyy-MM-dd}").AppendLine();
        report.AppendLine($"Session {session.Id}, {last} completed bars ({zeroDuration.Count} of zero duration), {noAtm} without a close ATM, expiry {catalog.Expiry:yyyy-MM-dd}.");
        report.AppendLine($"Stored strike rows {strikeRows.Count}, served {served.Count}, withheld {strikeRows.Count - served.Count}.").AppendLine();
        report.AppendLine("## 1. IV / Delta / Vega percentage changes").AppendLine();
        report.AppendLine($"Cells compared (bar x grid x window x Greek): {compared}; with a direction value: {availableCells}; **mismatches: {mismatches.Count}**. Tolerance {Tolerance:0.#e+0} relative.");
        foreach (var m in mismatches.Take(100)) report.AppendLine($"- {m}");
        report.AppendLine().AppendLine("Absolute per-contract change, ATM grid, 10 bars (percent):").AppendLine().AppendLine("| Greek | contracts | median | p99 | maximum |").AppendLine("|---|---|---|---|---|");
        foreach (var (greek, list) in distribution)
        {
            list.Sort();
            report.AppendLine($"| {greek} | {list.Count} | {F(list[list.Count / 2])} | {F(list[(int)((list.Count - 1) * 0.99)])} | {F(list[^1])} |");
        }

        report.AppendLine().AppendLine("Day window baselines used by the check (distinct contracts):").AppendLine().AppendLine("| Greek / baseline | contracts |").AppendLine("|---|---|");
        foreach (var (key, set) in baselineAt.OrderBy(x => x.Key, StringComparer.Ordinal)) report.AppendLine($"| {key.Replace(" | ", " / ")} | {set.Count} |");

        report.AppendLine().AppendLine("Largest changes (small starting values):").AppendLine().AppendLine("| Greek | change % | previous | current | where |").AppendLine("|---|---|---|---|---|");
        foreach (var group in extremes.GroupBy(x => x.Greek))
            foreach (var x in group.OrderByDescending(x => Math.Abs(x.Pct)).Take(8))
                report.AppendLine($"| {x.Greek} | {F(x.Pct)} | {F(x.Start)} | {F(x.End)} | {x.Where} |");
        report.AppendLine().AppendLine("## Worked example for hand checking").AppendLine(worked ?? "The last bar has no 10-bar window.");

        void Table(string title, Tally tally, string first, int total = 0)
        {
            report.AppendLine().AppendLine(title).AppendLine().AppendLine($"| {first} | count |{(total > 0 ? " share |" : "")}").AppendLine($"|---|---|{(total > 0 ? "---|" : "")}");
            foreach (var (key, n) in tally.OrderBy(x => x.Key, StringComparer.Ordinal))
                report.AppendLine($"| {key.Replace(" | ", " / ")} | {n} |{(total > 0 ? $" {Pct(n, total)} |" : "")}");
        }

        report.AppendLine().AppendLine("## Zero-duration bars: recorded ticks");
        var verified = ZeroDurationBars.Verified(bars.Select(b => new BarFormation(b.BarSeq, b.StartAvailableAtUtc, b.EndAvailableAtUtc, b.DurationSeconds, b.FirstSourceTickId, b.LastSourceTickId)));
        report.AppendLine().AppendLine("| bar | verified follow-on | closing instant (UTC) | first/last tick | previous bar's last tick | bar volume | volume traded by that tick |").AppendLine("|---|---|---|---|---|---|---|");
        await using (var ticks = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = "replay_trading", Options = "-c default_transaction_read_only=on" }.ConnectionString))
        {
            await ticks.OpenAsync();
            foreach (var b in bars.Where(b => b.DurationSeconds <= 0d))
            {
                // cumulative day volume of the closing tick minus that of the same token's previous recorded tick
                await using var cmd = new NpgsqlCommand("SELECT t.\"Volume\" - (SELECT p.\"Volume\" FROM ticks p WHERE p.\"Token\" = t.\"Token\" AND p.\"Id\" < t.\"Id\" ORDER BY p.\"Id\" DESC LIMIT 1) FROM ticks t WHERE t.\"Id\" = @id", ticks) { CommandTimeout = 900 };
                cmd.Parameters.AddWithValue("id", b.FirstSourceTickId);
                var traded = await cmd.ExecuteScalarAsync() is long v ? v.ToString(CultureInfo.InvariantCulture) : "tick not found";
                var previous = bars.FirstOrDefault(x => x.BarSeq == b.BarSeq - 1);
                report.AppendLine($"| {b.BarSeq} | {(verified.Contains(b.BarSeq) ? "yes" : "NO")} | {b.EndAvailableAtUtc:O} | {b.FirstSourceTickId}/{b.LastSourceTickId} | {previous?.LastSourceTickId} (ended {previous?.EndAvailableAtUtc:O}) | {b.Volume} | {traded} |");
            }
        }

        Table("Depth direction cells changed by the zero-duration correction (three grids x every bar)", correction, "window / metric / change");

        report.AppendLine().AppendLine("## 2. Depth L5 coverage");
        Table($"Contract bars (contracts of the three grids at each bar; {rowTotal} in total)", rowCauses, "evidence", rowTotal);
        Table("Direction cells (three grids x every bar)", cells, "window / state");
        Table("Excluded contract windows", exclusions, "window");
        Table("Causes among the excluded contracts (a contract can have several)", primary, "window / cause");
        Table("How much usable evidence the excluded contracts had", fraction, "window / usable bars");
        Table("Unavailable cells that would have both sides under another rule (NOT implemented, counts only)", whatIf, "window / rule");

        var file = Path.Combine(outDir, "replay", $"analysis-{day:yyyyMMdd}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, report.ToString());
        Console.WriteLine($"Greek cells compared {compared}, mismatches {mismatches.Count}.");
        Console.WriteLine($"Report: {file}");
        return mismatches.Count == 0 ? 0 : 3;
    }
}
