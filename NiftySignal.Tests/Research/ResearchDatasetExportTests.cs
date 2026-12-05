using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Enums;
using NiftySignal.Tests.Trading.Adapters;
using ResearchDatasetExport;

namespace NiftySignal.Tests.Research;

/// <summary>
/// Research dataset v2 exporter (tools/ResearchDatasetExport): frozen raw ticks, the production replay path, the Strong/Weak policy, the depth features, the out-of-universe side path and the full
/// Stage 2 pipeline with its own correctness checks, on a deterministic synthetic recorded session (Black-Scholes-consistent option quotes, see <see cref="SyntheticSession"/>).
/// </summary>
public sealed class ResearchDatasetExportTests
{
    static ResearchDatasetExportTests()
    {
        // The exporter authorizes a session only through the research manifest (deny by default). The synthetic session of 2026-09-22 is declared a development session
        // in a throw-away manifest for this test process; no real manifest or market data is read.
        var manifest = Path.Combine(Path.GetTempPath(), "research-manifest-test-" + Environment.ProcessId + ".json");
        File.WriteAllText(manifest, SessionRegistryTests.Manifest("2026-09-22"));
        Environment.SetEnvironmentVariable(ResearchSessionRegistry.EnvVar, manifest);
    }

    private static readonly DateOnly Day = SyntheticSession.Day;

    private static Book BookOf(decimal bid, decimal ask, long bidQty, long askQty, long seed)
    {
        var price = new double[10];
        var qty = new long[10];
        for (var l = 0; l < 5; l++)
        {
            price[l] = (double)(bid - (0.05m * l));
            qty[l] = bidQty + (l * 10) + (seed % 7);
            price[5 + l] = (double)(ask + (0.05m * l));
            qty[5 + l] = askQty + (l * 10) + (seed % 5);
        }

        return new Book(price, qty);
    }

    /// <summary>The synthetic recorded session as frozen raw rows (futures volume x20 so that 13,650-unit bars exist), with spot and VIX ticks and five-level books.</summary>
    internal static List<RawTick> Synthetic(DateTimeOffset from, DateTimeOffset to, int seed = 7)
    {
        var src = SyntheticSession.Rows(new SyntheticSession.Options { Windows = [(from, to)], Seed = seed });
        var items = new List<(DateTimeOffset At, int Order, RawTick Tick)>();
        var order = 0;
        foreach (var s in src)
        {
            var isFuture = s.Token == SyntheticSession.Future;
            items.Add((s.ReceivedAt, order++, new RawTick(0, s.Token, 1, s.ExchangeTimestamp, s.ReceivedAt, (double)s.Last, isFuture ? s.Volume * 20 : s.Volume, s.OpenInterest, BookOf(s.Bid, s.Ask, s.BidQty, s.AskQty, s.Id))));
        }

        var rng = new Random(seed + 1);
        var spot = 23_900d;
        for (var t = from; t < to; t = t.AddMilliseconds(500))
        {
            spot = Math.Round(spot + (rng.Next(-3, 4) * 0.05), 2);
            var exchange = new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second, TimeSpan.Zero);
            items.Add((t, order++, new RawTick(0, "26000", 0, exchange, t, spot, 0, null, null)));
            if (t.Second % 5 == 0 && t.Millisecond == 0)
            {
                items.Add((t, order++, new RawTick(0, "26017", 0, exchange, t, 13.5 + (rng.Next(0, 10) * 0.01), 0, null, null)));
            }
        }

        var sorted = items.OrderBy(x => x.At).ThenBy(x => x.Order).Select((x, i) => x.Tick with { Id = i + 1 }).ToList();
        return sorted;
    }

    private static SessionFreeze Freeze(bool spot = true) => new()
    {
        TradeDate = Day,
        Definition = new AdaptiveSessionDefinition(Day, SyntheticSession.Future, SyntheticSession.Future, Day.AddDays(7), 65, AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars),
        WeeklyOptionExpiry = SyntheticSession.Expiry,
        Options = SyntheticSession.Chain(),
        OpenUtc = SyntheticSession.Ist(9, 15),
        SignalStartUtc = SyntheticSession.Ist(9, 30),
        SpotToken = spot ? "26000" : null,
    };

    private static readonly Lazy<List<RawTick>> Session = new(() => Synthetic(SyntheticSession.Ist(9, 15), SyntheticSession.Ist(11, 0)));

    private static readonly Lazy<Collected> Replayed = new(() => Replay.Run(Freeze(), Session.Value));

    // ---- raw file ----

    [Fact]
    public void RawTickJson_RoundTrips_EveryField_IncludingAMissingDepthSnapshot()
    {
        var withBook = new RawTick(42, "123", 1, DateTimeOffset.Parse("2026-09-22T03:45:01Z"), DateTimeOffset.Parse("2026-09-22T03:45:01.1234567Z"), 123.45, 99, 7, BookOf(100.05m, 100.1m, 10, 20, 3));
        var noBook = new RawTick(43, "26000", 0, withBook.ExchangeTimestamp, withBook.ReceivedAt, 23900.55, 0, null, null);
        foreach (var t in new[] { withBook, noBook })
        {
            var back = RawTickFile.Parse(RawTickFile.ToJson(t));
            Assert.Equal(t with { Depth = null }, back with { Depth = null });
            Assert.Equal(t.Depth is null, back.Depth is null);
            if (t.Depth is { } d)
            {
                Assert.True(d.SameBook(back.Depth!));
            }
        }

        Assert.Equal(0d, noBook.ToObserver().Bid);                                         // a tick without depth is an empty book for the observer, exactly like the production reader
        Assert.Equal(100.05, withBook.ToObserver().Bid);
        Assert.Equal(100.1, withBook.ToObserver().Ask);
    }

    // ---- production replay path ----

    [Fact]
    public void Replay_IsTheProductionRecoveryPath_PerTokenNormalizerThenGlobalSortThenAvailabilityGroups()
    {
        var freeze = Freeze();
        var normalizer = new AdaptiveIncrementalTickNormalizer();
        var tokens = freeze.Options.Select(o => o.Token).Append(freeze.FutureToken).Append("26000").ToHashSet();
        var clean = new List<(string Token, CleanObserverTick Tick)>();
        foreach (var r in Session.Value.Where(r => tokens.Contains(r.Token)))
        {
            if (normalizer.Process(r.Token, r.ToObserver()) is { } t && t.AvailableAt >= freeze.OpenUtc)
            {
                clean.Add((r.Token, t));
            }
        }

        clean.Sort((a, b) => a.Tick.AvailableAt != b.Tick.AvailableAt ? a.Tick.AvailableAt.CompareTo(b.Tick.AvailableAt) : a.Tick.Id.CompareTo(b.Tick.Id));
        var engine = new AdaptiveObserverEngine(freeze.Definition, freeze.WeeklyOptionExpiry, freeze.RiskFreeRate, null, freeze.SignalStartUtc, freeze.Options, null, "26000", true, freeze.SignalStartUtc);
        var expected = new List<AdaptiveCompletedBarPackage>();
        foreach (var g in clean.GroupBy(x => x.Tick.AvailableAt))
        {
            expected.AddRange(engine.ProcessAvailabilityGroup(g.ToArray()));
        }

        var actual = Replayed.Value.Bars.Select(b => b.Pkg).ToList();
        Assert.True(actual.Count > 20, "the synthetic session must complete a meaningful number of 13,650-unit bars");
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            // dataset v3 replays the production depth5 sidecars as well; they are never part of the parity-protected core rows, so they are removed for this core comparison
            Assert.Equal(JsonSerializer.Serialize(expected[i]), JsonSerializer.Serialize(actual[i] with { Depth5 = null, OptionsDepth5 = null }));
        }

        Assert.NotNull(engine.ResidualAnchor);                                           // frozen by the engine itself, causally, after 09:30
        Assert.Equal(engine.ResidualAnchor!.CenterStrike, Replayed.Value.Freeze.ResidualAnchor!.CenterStrike);
        Assert.Null(Freeze().ResidualAnchor);                                            // the shared identity object is never mutated by a replay
    }

    [Fact]
    public void Replay_OnTruncatedInput_ReproducesEveryEarlierBarExactly()
    {
        var full = Replayed.Value;
        var cut = full.Bars[40].Pkg.FutureBar.EndAvailableAtUtc;
        var prefix = Replay.Run(Freeze(), Session.Value, cut);
        Assert.True(prefix.Bars.Count >= 41);
        for (var i = 0; i < prefix.Bars.Count; i++)
        {
            Assert.Equal(JsonSerializer.Serialize(full.Bars[i].Pkg), JsonSerializer.Serialize(prefix.Bars[i].Pkg));
        }
    }

    [Fact]
    public void EveryCompletedBar_HoldsExactlyQ_AndTheIndependentAllocationReproducesThem()
    {
        var col = Replayed.Value;
        Assert.All(col.Bars, b => Assert.Equal(AdaptiveFixedClockV1.BarVolume, b.Pkg.FutureBar.Volume));
        var (full, partial, accepted, _, _) = Tape.Allocate(col.Futures, col.Freeze.OpenUtc, AdaptiveFixedClockV1.BarVolume);
        Assert.Equal(col.Bars.Count, full.Count);
        Assert.Equal((col.Bars.Count * AdaptiveFixedClockV1.BarVolume) + (partial?.Volume ?? 0), accepted);
        Assert.Equal(col.Partial.AccumulatedVolume, partial?.Volume ?? 0);
        for (var i = 0; i < full.Count; i++)
        {
            Assert.Equal(col.Bars[i].Pkg.FutureBar.FirstSourceTickId, full[i].FirstId);
            Assert.Equal(col.Bars[i].Pkg.FutureBar.Close, full[i].Close);
        }
    }

    // ---- side path ----

    [Fact]
    public void SidePath_ReproducesTheEnginesOptionStrikeV2Output_ExactlyForEveryUniverseContractAndBar()
    {
        var col = Replayed.Value;
        var side = SidePath.Compute(col, col.Freeze.Options);
        var compared = 0;
        for (var k = 0; k < col.Bars.Count; k++)
        {
            foreach (var engine in col.Bars[k].Pkg.OptionStrikes!)
            {
                Assert.Equal(engine, side[engine.Token][k]);
                compared++;
            }
        }

        Assert.Equal(col.Bars.Count * col.Freeze.Options.Count, compared);
        Assert.Contains(col.Bars.SelectMany(b => b.Pkg.OptionStrikes!), s => s.IvEnd is not null);                       // IV genuinely exercised
        Assert.Contains(col.Bars.SelectMany(b => b.Pkg.OptionStrikes!), s => s.NetOfi is not null && s.TobTimeWeighted is not null);
    }

    // ---- depth ----

    [Fact]
    public void DepthImbalance_IsCumulativeBidMinusAskOverTheirSum_AndEmptyWithoutQuantity()
    {
        var b = new Book([100, 99.95, 99.9, 99.85, 99.8, 100.05, 100.1, 100.15, 100.2, 100.25], [10, 20, 30, 40, 50, 5, 5, 5, 5, 5]);
        Assert.Equal((10, 5), Depth.Cumulative(b, 1));
        Assert.Equal((150, 25), Depth.Cumulative(b, 5));
        Assert.Equal((10d - 5d) / 15d, Depth.Imbalance(b, 1));
        Assert.Equal((60d - 15d) / 75d, Depth.Imbalance(b, 3));
        Assert.Equal((150d - 25d) / 175d, Depth.Imbalance(b, 5));
        Assert.Null(Depth.Imbalance(new Book(new double[10], new long[10]), 5));
        Assert.False(Depth.Usable(new Book([100, 0, 0, 0, 0, 99, 0, 0, 0, 0], [5, 0, 0, 0, 0, 5, 0, 0, 0, 0])));       // crossed
        Assert.True(Depth.Usable(b));
    }

    [Fact]
    public void FuturesDepth_TimeWeightsEachUniqueBookBySecondsInForce_AndCollapsesRepeats()
    {
        var t0 = SyntheticSession.Ist(9, 15);
        Book Of(long bid, long ask) => new([100, 99.95, 99.9, 99.85, 99.8, 100.05, 100.1, 100.15, 100.2, 100.25], [bid, 0, 0, 0, 0, ask, 0, 0, 0, 0]);
        RawTick R(long id, double sec, Book? book) => new(id, "FUT", 1, t0.AddSeconds(sec), t0.AddSeconds(sec), 100, 0, null, book);
        var rows = new List<RawTick> { R(1, 0, Of(30, 10)), R(2, 4, Of(30, 10)), R(3, 6, Of(10, 30)), R(4, 8, null), R(5, 9, Of(10, 30)) };
        var bar = new ExactAdaptiveBar
        {
            TradeDate = Day, BarSeq = 1, Symbol = "FUT", IsComplete = true, StartAvailableAtUtc = t0, EndAvailableAtUtc = t0.AddSeconds(10), Open = 100, High = 100, Low = 100, Close = 100, Vwap = 100, Volume = 1, TradeUpdates = 1,
            FirstSourceTickId = 1, LastSourceTickId = 5, StrictBuyVolume = 0, StrictSellVolume = 0, StrictUnknownVolume = 0, EnrichedBuyVolume = 0, EnrichedSellVolume = 0, EnrichedUnknownVolume = 0, OiOpen = null, OiClose = null,
            Bid = null, Ask = null, BidQty = null, AskQty = null, Spread = null, BookImbalance = null, Microprice = null,
        };
        var d = FuturesDepth.Compute(rows, bar);
        // book A (30 vs 10 -> +0.5) in force 0..6 s, book B (10 vs 30 -> -0.5) in force 6..10 s; the repeat at 4 s and the depth-less row at 8 s change nothing
        Assert.Equal(10d, d.Imbalance5UsableSeconds, 9);
        Assert.Equal(((0.5 * 6) + (-0.5 * 4)) / 10d, d.Imbalance5TimeWeighted!.Value, 9);
        Assert.Equal(1, d.BookStates);                                                    // one NEW unique book inside the bar (B)
        Assert.Equal(-0.5, d.ImbalanceEnd[2]!.Value, 9);
        Assert.Equal(1d, d.BookAgeEndSeconds!.Value, 9);                                  // the latest depth snapshot is the one at 9 s
    }

    [Fact]
    public void Vix_UsesTheLatestTickAtOrBeforeTheInstant_AndTheChangeNeedsBothEnds()
    {
        var t0 = SyntheticSession.Ist(9, 15);
        RawTick V(long id, double sec, double value) => new(id, "26017", 0, t0.AddSeconds(sec), t0.AddSeconds(sec), value, 0, null, null);
        var vix = new List<RawTick> { V(1, 1, 13.0), V(2, 5, 13.2), V(3, 12, 13.6) };
        var bar = VixBar.Compute(vix, t0.AddSeconds(4), t0.AddSeconds(10));
        Assert.Equal(13.2, bar.End);
        Assert.Equal(5d, bar.AgeEndSeconds);
        Assert.Equal(13.0, bar.Start);
        Assert.Equal(13.2 - 13.0, bar.Change!.Value, 12);
        var early = VixBar.Compute(vix, t0, t0.AddSeconds(0.5));
        Assert.Null(early.End);
        Assert.Null(early.Change);
    }

    // ---- Strong / Weak policy ----

    private static StrongHistory.PriorDay Prior(int dayOffset, bool eligible, double[] abs) =>
        new(new DateOnly(2026, 9, 1).AddDays(dayOffset), eligible, eligible ? "eligible" : "incomplete 09:15-09:30 coverage", eligible ? 15 : 5, eligible ? 100 : 20, eligible ? abs : [], abs);

    [Fact]
    public void StrongPolicy_NeedsTenEligiblePriorDates_UsesOnlyPriorDates_AndSkipsIneligibleOnes()
    {
        var days = Enumerable.Range(0, 14).Select(i => Prior(i, i != 3, [0.1 + (i * 0.01), 0.2, 0.3])).ToList();
        // day index 9: eligible prior = indexes 0..8 minus the ineligible 3 -> 8 eligible -> uncalibrated
        var p9 = StrongHistory.For(days[9].Day, days);
        Assert.Null(p9.Threshold);
        Assert.Equal(8, p9.EligiblePriorDates);
        Assert.Contains("uncalibrated", p9.Reason);
        // day index 12: eligible prior = 0..11 minus 3 -> 11 eligible -> calibrated from exactly those dates
        var p12 = StrongHistory.For(days[12].Day, days);
        Assert.NotNull(p12.Threshold);
        Assert.Equal(11, p12.EligiblePriorDates);
        Assert.DoesNotContain(days[3].Day, p12.PoolDates);
        Assert.All(p12.PoolDates, d => Assert.True(d < days[12].Day));
        Assert.Equal(AdaptiveWeak2Classifier.ComputeStrongThreshold(days.Take(12).Where(d => d.Eligible).SelectMany(d => d.AbsRatios)), p12.Threshold!.Value);
        Assert.Equal(11 * 3, p12.PriorStateCount);
        // the date itself and later dates can never change an earlier threshold
        var mutated = days.Select(d => d.Day >= days[12].Day ? d with { AbsRatios = [9d, 9d, 9d] } : d).ToList();
        Assert.Equal(p12.Threshold, StrongHistory.For(days[12].Day, mutated).Threshold);
    }

    [Fact]
    public void StrongPolicy_RebuildsAtMostTheThirtyMostRecentPriorDays()
    {
        var days = Enumerable.Range(0, 40).Select(i => Prior(i, true, [i == 0 ? 50d : 0.2, 0.3])).ToList();
        var p = StrongHistory.For(days[39].Day, days);
        Assert.Equal(30, p.EligiblePriorDates);
        Assert.DoesNotContain(days[0].Day, p.PoolDates);                                    // the oldest day fell out of the 30-day window
    }

    [Fact]
    public void Analyse_ExcludesADayWithoutCompleteOpeningCoverage_OrFewerThanTenBars()
    {
        var rows = Session.Value.Where(r => r.Token == SyntheticSession.Future).ToList();
        var full = StrongHistory.Analyse(Day, SyntheticSession.Future, SyntheticSession.Future, Day.AddDays(7), 65, rows);
        Assert.True(full.Eligible);
        Assert.Equal(15, full.CoverageMinutes);
        Assert.True(full.CompleteBars >= 10);
        Assert.Equal(full.CompleteBars - 9, full.AbsRatios.Count);
        var late = StrongHistory.Analyse(Day, SyntheticSession.Future, SyntheticSession.Future, Day.AddDays(7), 65, rows.Where(r => r.AvailableAt >= SyntheticSession.Ist(9, 25)));
        Assert.False(late.Eligible);
        Assert.Contains("coverage", late.Reason);
        // the history rebuild equals this day's own engine rolling states (what a later day pools is what the engine produced)
        Assert.Equal(full.RawRatios, Replayed.Value.Bars.Where(b => b.Pkg.FlowState.Rolling is not null).Select(b => b.Pkg.FlowState.Rolling!.StrictDeltaRatioTotal).ToList());
    }

    // ---- dashboard parity of the derived ratio cells ----

    [Fact]
    public void FuturesRatioCells_AreExactlyTheDashboardClassOutput_AndMicroDevIsTobTimes100()
    {
        var col = Replayed.Value;
        var any = false;
        foreach (var b in col.Bars)
        {
            var cells = Rows.FuturesRatio(b.Pkg);
            Assert.Equal(b.Pkg.FutureBar.StrictDelta, cells.Strict.Raw);
            Assert.Equal(b.Pkg.FutureBar.StrictDelta / (double)b.Pkg.FutureBar.Volume * 100d, cells.Strict.Ratio!.Value, 12);
            if (b.Pkg.Microstructure is { TobTimeWeighted: { } tob, TobUsableSeconds: > 0 })
            {
                Assert.Equal(tob * 100d, cells.MicroDev.Ratio!.Value, 9);
                any = true;
            }

            if (b.Pkg.Microstructure is { Ofi: { } ofi, GrossOfi: > 0 } m)
            {
                Assert.Equal((double)ofi / m.GrossOfi!.Value * 100d, cells.Ofi.Ratio!.Value, 12);
            }
        }

        Assert.True(any);
    }

    // ---- the whole Stage 2 pipeline, from frozen files, with its own checks ----

    private static async Task<string> WriteRawAsync(string root, IReadOnlyList<RawTick> rows)
    {
        var raw = Path.Combine(root, "raw");
        var dir = Path.Combine(raw, Infra.Date(Day));
        Directory.CreateDirectory(dir);
        var gz = Path.Combine(dir, "ticks.jsonl.gz");
        await using (var fs = File.Create(gz))
        await using (var z = new GZipStream(fs, CompressionLevel.Fastest))
        await using (var w = new StreamWriter(z, new UTF8Encoding(false)))
        {
            foreach (var r in rows)
            {
                await w.WriteAsync(RawTickFile.ToJson(r) + "\n");
            }
        }

        var perToken = rows.GroupBy(r => r.Token).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.LongCount());
        var manifest = new Dictionary<string, object?>
        {
            ["date"] = Infra.Date(Day), ["rows"] = rows.Count, ["sha256Gz"] = Infra.Sha256File(gz), ["sha256Uncompressed"] = "n/a", ["window"] = "synthetic",
            ["futureToken"] = SyntheticSession.Future, ["futureSymbol"] = SyntheticSession.Future, ["futureLotSize"] = 65, ["futureExpiry"] = Infra.Date(Day.AddDays(7)), ["weeklyOptionExpiry"] = Infra.Date(SyntheticSession.Expiry),
            ["rowsPerToken"] = perToken,
            ["optionUniverse"] = SyntheticSession.Chain().Select(o => new Dictionary<string, object?> { ["token"] = o.Token, ["symbol"] = o.TradingSymbol, ["side"] = o.OptionType.ToString(), ["strike"] = (decimal)o.Strike, ["expiry"] = Infra.Date(o.ExpiryDate), ["lotSize"] = o.LotSize }).ToList(),
        };
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest));
        return raw;
    }

    [Fact]
    public async Task Stage2_ToleratesAUniverseContractThatOnlyTickedBeforeTheOpen_AndOneThatNeverTicked()
    {
        var root = Path.Combine(Path.GetTempPath(), "rde-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rows = Session.Value.Where(r => r.Token != "CE23800" && r.Token != "PE24000").ToList();
            rows.Add(new RawTick(0, "CE23800", 1, SyntheticSession.Ist(9, 14, 30), SyntheticSession.Ist(9, 14, 30), 120.5, 10, 100, BookOf(120m, 121m, 50, 60, 1)));
            rows = rows.OrderBy(r => r.AvailableAt).ThenBy(r => r.Id).Select((r, i) => r with { Id = i + 1 }).ToList();
            var raw = await WriteRawAsync(root, rows);
            var exit = await ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, quick: true, zipPath: null, commandLine: "test");
            var day = Path.Combine(root, "out", "days", Infra.Date(Day));
            var checks = JsonDocument.Parse(File.ReadAllText(Path.Combine(day, "checks.json"))).RootElement;
            var failed = checks.GetProperty("checks").EnumerateArray().Where(c => !c.GetProperty("passed").GetBoolean()).Select(c => c.GetProperty("name").GetString() + " :: " + c.GetProperty("detail").GetString()).ToList();
            Assert.True(failed.Count == 0, string.Join(Environment.NewLine, failed));
            Assert.Equal(0, exit);
            var lt = Checks.Read(Path.Combine(day, $"nifty_{Infra.Date(Day)}_option_contract_bars_long.csv"));
            var tokens = Enumerable.Range(0, lt.Rows.Count).Select(i => lt.S(i, "token")).Distinct().ToList();
            Assert.Contains("CE23800", tokens);                                                        // recorded (it has a frozen row), although it never traded inside the session
            Assert.DoesNotContain("PE24000", tokens);                                                  // never ticked: not a recorded contract
            var quiet = Enumerable.Range(0, lt.Rows.Count).Where(i => lt.S(i, "token") == "CE23800").ToList();
            Assert.All(quiet, i => Assert.Equal("true", lt.S(i, "quote_missing_end")));                // nothing before 09:15 enters any column
            Assert.All(quiet, i => Assert.Equal(string.Empty, lt.S(i, "depth_bid_qty_l1")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task Stage2_FromFrozenFiles_WritesEveryFile_AndEveryCorrectnessCheckPasses()
    {
        var root = Path.Combine(Path.GetTempPath(), "rde-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rows = Session.Value;
            var raw = await WriteRawAsync(root, rows);

            var exit = await ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, quick: false, zipPath: Path.Combine(root, "x.zip"), commandLine: "test");
            var day = Path.Combine(root, "out", "days", Infra.Date(Day));
            var checks = JsonDocument.Parse(File.ReadAllText(Path.Combine(day, "checks.json"))).RootElement;
            var failed = checks.GetProperty("checks").EnumerateArray().Where(c => !c.GetProperty("passed").GetBoolean()).Select(c => c.GetProperty("name").GetString() + " :: " + c.GetProperty("detail").GetString()).ToList();
            Assert.True(failed.Count == 0, string.Join(Environment.NewLine, failed));
            Assert.Equal(0, exit);
            Assert.True(checks.GetProperty("passed").GetInt32() > 50);

            foreach (var name in new[]
            {
                "bars_wide", "option_contract_bars_long", "fixed_strike_direction", "premium_band_coverage", "basket_constituents", "session_state", "boundary_quotes", "partial_bar",
            })
            {
                Assert.True(File.Exists(Path.Combine(day, $"nifty_{Infra.Date(Day)}_{name}.csv")), name);
            }

            foreach (var name in new[] { "metric_dictionary.csv", "metric_dictionary.md", "coverage.csv", "dashboard_coverage.csv", "dashboard_coverage.md", "checks.json", "checks.md", "export_info.json", "README.md" })
            {
                Assert.True(File.Exists(Path.Combine(day, name)), name);
            }

            foreach (var name in new[] { "manifest.json", "strong_threshold_history.csv", "volume_calibration.csv", "README.md" })
            {
                Assert.True(File.Exists(Path.Combine(root, "out", name)), name);
            }

            Assert.True(File.Exists(Path.Combine(root, "x.zip")));
            // uncalibrated by policy (no prior dates): no label may exist
            var wide = Checks.Read(Path.Combine(day, $"nifty_{Infra.Date(Day)}_bars_wide.csv"));
            Assert.All(Enumerable.Range(0, wide.Rows.Count), i => Assert.Equal("uncalibrated", wide.S(i, "strong_status")));
            Assert.All(Enumerable.Range(0, wide.Rows.Count), i => Assert.True(wide.S(i, "froll_state").Length == 0 || wide.S(i, "froll_state") == "Normal"));
            // exports are never overwritten
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, true, null, "test"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExportRun.RunAsync(Path.Combine(root, "out2"), raw, null, true, Path.Combine(root, "x.zip"), "test"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void ConnectionString_ComesFromTheEnvironmentOnly_AndIsNeverPartOfAnyMessage()
    {
        var old = Environment.GetEnvironmentVariable(Infra.ConnectionEnv);
        try
        {
            Environment.SetEnvironmentVariable(Infra.ConnectionEnv, null);
            var e = Assert.Throws<InvalidOperationException>(() => Infra.ConnectionString());
            Assert.Contains(Infra.ConnectionEnv, e.Message);
            Environment.SetEnvironmentVariable(Infra.ConnectionEnv, "Host=h;Password=secret-value");
            Assert.Equal("Host=h;Password=secret-value", Infra.ConnectionString());
            Assert.DoesNotContain("secret-value", Infra.SchemaVersion);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Infra.ConnectionEnv, old);
        }
    }

    // ---- interruption and resume of the day-by-day publication ----

    static string DayDir(string root) => Path.Combine(root, "out", "days", Infra.Date(Day));

    static async Task<(string Root, string Raw)> ExportedOnce(bool quick = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "rde-" + Guid.NewGuid().ToString("N"));
        var raw = await WriteRawAsync(root, Session.Value);
        Assert.Equal(0, await ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, quick, null, "test"));
        return (root, raw);
    }

    [Fact]
    public async Task Resume_CompletedDayIsPublishedWithAMarker_AndNoPartialFolderRemains()
    {
        var (root, _) = await ExportedOnce();
        try
        {
            Assert.True(File.Exists(Path.Combine(DayDir(root), "day_complete.json")));
            Assert.Empty(Directory.GetDirectories(Path.Combine(root, "out", "days"), "*.partial"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Resume_AnInterruptedPartialDay_IsReplacedOnRetry_AndNeverReachesTheZipOrTheManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "rde-" + Guid.NewGuid().ToString("N"));
        try
        {
            var raw = await WriteRawAsync(root, Session.Value);
            var partial = Path.Combine(root, "out", "days", Infra.Date(Day) + ".partial");
            var stray = Path.Combine(root, "out", "days", "2099-01-01.partial");
            Directory.CreateDirectory(partial); File.WriteAllText(Path.Combine(partial, "half.csv"), "interrupted");
            Directory.CreateDirectory(stray); File.WriteAllText(Path.Combine(stray, "half.csv"), "interrupted");
            var zip = Path.Combine(root, "x.zip");
            Assert.Equal(0, await ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, true, zip, "test"));
            Assert.False(File.Exists(Path.Combine(DayDir(root), "half.csv")));
            Assert.False(Directory.Exists(partial));
            using var archive = ZipFile.OpenRead(zip);
            Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains(".partial", StringComparison.Ordinal));
            var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "out", "manifest.json"))).RootElement;
            Assert.Single(manifest.GetProperty("days").EnumerateArray());                               // coverage lists completed days only
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Resume_AFailedDayWritesNoRootFiles_SoTheSameCommandCanRetry()
    {
        var root = Path.Combine(Path.GetTempPath(), "rde-" + Guid.NewGuid().ToString("N"));
        try
        {
            var raw = await WriteRawAsync(root, Session.Value);
            var manifestPath = Path.Combine(raw, Infra.Date(Day), "manifest.json");
            var good = File.ReadAllText(manifestPath);
            File.WriteAllText(manifestPath, good.Replace("\"rows\":" + Session.Value.Count, "\"rows\":" + (Session.Value.Count + 1)));   // the frozen file no longer matches its manifest
            Assert.Equal(3, await ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, true, null, "test"));
            Assert.False(File.Exists(Path.Combine(root, "out", "manifest.json")));                  // a failed run is not a finished export
            Assert.False(Directory.Exists(DayDir(root)));
            File.WriteAllText(manifestPath, good);
            Assert.Equal(0, await ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, true, null, "test"));   // retried by the same command
            Assert.True(File.Exists(Path.Combine(root, "out", "manifest.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Resume_ACompletedCompatibleDayIsKeptUntouched_WhenTheRunDidNotFinishTheRootFiles()
    {
        var (root, raw) = await ExportedOnce();
        try
        {
            var marker = Path.Combine(DayDir(root), "day_complete.json");
            var before = (File.GetLastWriteTimeUtc(marker), File.ReadAllText(marker), File.ReadAllText(Path.Combine(DayDir(root), $"nifty_{Infra.Date(Day)}_bars_wide.csv")));
            foreach (var f in new[] { "manifest.json", "strong_threshold_history.csv", "volume_calibration.csv", "README.md" })
            {
                File.Delete(Path.Combine(root, "out", f));                                           // the earlier run died before its root files
            }

            Assert.Equal(0, await ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, true, null, "test"));
            Assert.Equal(before.Item1, File.GetLastWriteTimeUtc(marker));                            // not rewritten
            Assert.Equal(before.Item3, File.ReadAllText(Path.Combine(DayDir(root), $"nifty_{Infra.Date(Day)}_bars_wide.csv")));
            Assert.True(File.Exists(Path.Combine(root, "out", "manifest.json")));
            Assert.Single(JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "out", "manifest.json"))).RootElement.GetProperty("days").EnumerateArray());
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("other-input")]
    [InlineData("other-exporter")]
    [InlineData("other-mode")]
    [InlineData("no-marker")]
    public async Task Resume_ACompletedDayFromIncompatibleInputsOrExporterIsNeverSilentlyAcceptedOrOverwritten(string kind)
    {
        var (root, raw) = await ExportedOnce();
        try
        {
            var marker = Path.Combine(DayDir(root), "day_complete.json");
            foreach (var f in new[] { "manifest.json", "strong_threshold_history.csv", "volume_calibration.csv", "README.md" })
            {
                File.Delete(Path.Combine(root, "out", f));
            }

            var quick = true;
            switch (kind)
            {
                case "other-input": File.WriteAllText(marker, File.ReadAllText(marker).Replace("\"RawSha256Gz\": \"", "\"RawSha256Gz\": \"00")); break;
                case "other-exporter": File.WriteAllText(marker, File.ReadAllText(marker).Replace(ExportRun.ExporterFormat, "dataset-v3-export-0")); break;
                case "other-mode": quick = false; break;
                default: File.Delete(marker); break;
            }

            var wide = Path.Combine(DayDir(root), $"nifty_{Infra.Date(Day)}_bars_wide.csv");
            var before = File.ReadAllText(wide);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ExportRun.RunAsync(Path.Combine(root, "out"), raw, null, quick, null, "test"));
            Assert.Contains("move it away", ex.Message);
            Assert.Equal(before, File.ReadAllText(wide));                                            // refused, not overwritten
            Assert.False(File.Exists(Path.Combine(root, "out", "manifest.json")));
        }
        finally { Directory.Delete(root, true); }
    }
}
