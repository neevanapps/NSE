using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Tests.Trading.Adapters;
using ResearchDatasetExport;

namespace NiftySignal.Tests.Research;

/// <summary>
/// Dataset v3 parity tests. They compare the exporter's v3 columns with the values the PRODUCTION engine produced in the same replay (no re-implementation),
/// on the deterministic synthetic session. No real market data is read.
/// </summary>
public sealed class DatasetV3Tests
{
    static DatasetV3Tests()
    {
        var manifest = Path.Combine(Path.GetTempPath(), "research-manifest-v3-test-" + Environment.ProcessId + ".json");
        File.WriteAllText(manifest, SessionRegistryTests.Manifest("2026-09-22"));
        Environment.SetEnvironmentVariable(ResearchSessionRegistry.EnvVar, manifest);
    }

    static readonly Lazy<(Collected Col, ExportResult Result)> Run = new(() =>
    {
        var rows = ResearchDatasetExportTests.Synthetic(SyntheticSession.Ist(9, 15), SyntheticSession.Ist(11, 0));
        var freeze = new SessionFreeze
        {
            TradeDate = SyntheticSession.Day,
            Definition = new AdaptiveSessionDefinition(SyntheticSession.Day, SyntheticSession.Future, SyntheticSession.Future, SyntheticSession.Day.AddDays(7), 65, AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars),
            WeeklyOptionExpiry = SyntheticSession.Expiry, Options = SyntheticSession.Chain(), OpenUtc = SyntheticSession.Ist(9, 15), SignalStartUtc = SyntheticSession.Ist(9, 30), SpotToken = "26000",
        };
        var col = Replay.Run(freeze, rows);
        return (col, Exporter.Build(col));
    });

    static double? Cell(CsvTable t, int row, string column)
    {
        var text = t.Rows[row][t.Header.ToList().IndexOf(column)];
        return text.Length == 0 ? null : double.Parse(text, CultureInfo.InvariantCulture);
    }

    [Fact]
    public void GreeksColumns_EqualTheProductionEngineValues_AndMissingStaysMissing()
    {
        var (col, result) = Run.Value;
        var table = result.ContractBars;
        var ix = table.Header.ToList();
        var engine = col.Bars.SelectMany(b => (b.Pkg.OptionStrikes ?? []).Select(m => (b.Pkg.FutureBar.BarSeq, m.Token, m))).ToDictionary(x => (x.BarSeq, x.Token), x => x.m);
        var compared = 0;
        var populated = 0;
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var key = (((int)Cell(table, i, "bar_seq")!.Value), table.Rows[i][ix.IndexOf("token")]);
            if (!engine.TryGetValue(key, out var m))
            {
                continue; // contract outside the observer universe: handled by the side path, same classes
            }

            compared++;
            foreach (var (name, expected) in new[] { ("os3_delta_start", m.DeltaStart), ("os3_delta_end", m.DeltaEnd), ("os3_delta_change", m.DeltaChange), ("os3_vega_start", m.VegaStart), ("os3_vega_end", m.VegaEnd), ("os3_vega_change", m.VegaChange) })
            {
                var actual = Cell(table, i, name);
                Assert.Equal(expected is null, actual is null);   // a missing Greek is never written as zero
                if (expected is not null)
                {
                    populated++;
                    Assert.Equal(expected.Value, actual!.Value, 12);
                }
            }
        }

        Assert.True(compared > 0 && populated > 0, $"compared {compared} rows, {populated} populated Greek cells");
    }

    [Fact]
    public void GreeksChange_IsEndMinusStart_WhereBothExist()
    {
        var table = Run.Value.Result.ContractBars;
        var checkedRows = 0;
        for (var i = 0; i < table.Rows.Count; i++)
        {
            if (Cell(table, i, "os3_delta_start") is { } s && Cell(table, i, "os3_delta_end") is { } e && Cell(table, i, "os3_delta_change") is { } c)
            {
                Assert.Equal(e - s, c, 9);
                checkedRows++;
            }
        }

        Assert.True(checkedRows > 0);
    }

    [Fact]
    public void ProductionGreekDeltaDirection_IsIdentical_WhenRebuiltFromTheExportedColumns_ThroughTheProductionCalculator()
    {
        // The PRODUCTION calculators are used on both sides (NiftySignal.Dashboard OptionDirectionRatios.Context per strike pair, RatioAverage.Aggregate across strikes). Only the SOURCE of
        // the six Greek fields differs: the engine's own rows versus the exported os3_* columns read back from the file text. Equality proves the export is lossless for the aggregate.
        // No weights, no thresholds, no outcomes.
        var (col, result) = Run.Value;
        var table = result.ContractBars;
        var ix = table.Header.ToList();
        var engine = col.Bars.SelectMany(b => (b.Pkg.OptionStrikes ?? []).Select(m => (b.Pkg.FutureBar.BarSeq, m))).ToLookup(x => x.BarSeq, x => x.m);
        var rowsByBar = Enumerable.Range(0, table.Rows.Count).GroupBy(i => (int)Cell(table, i, "bar_seq")!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var compared = 0;
        foreach (var (seq, rows) in rowsByBar)
        {
            var fromFile = new List<NiftySignal.Dashboard.Services.SideDirection>();
            var fromEngine = new List<NiftySignal.Dashboard.Services.SideDirection>();
            foreach (var strike in engine[seq].Select(m => m.Strike).Distinct())
            {
                var ce = engine[seq].FirstOrDefault(m => m.Strike == strike && m.Side == NiftySignal.Domain.Enums.OptionType.Call);
                var pe = engine[seq].FirstOrDefault(m => m.Strike == strike && m.Side == NiftySignal.Domain.Enums.OptionType.Put);
                if (ce is null || pe is null)
                {
                    continue;
                }

                NiftySignal.AdaptiveObserverData.AdaptiveOptionStrikeBarRow FromEngine(OptionStrikeBarMetrics m) => new()
                {
                    Token = m.Token, TradingSymbol = m.Token, MetricsVersion = OptionStrikeBarMetrics.MetricsVersion, Strike = m.Strike, Side = m.Side, DeltaStart = m.DeltaStart, DeltaChange = m.DeltaChange, VegaStart = m.VegaStart, VegaChange = m.VegaChange,
                    IvStart = m.IvStart, IvChange = m.IvChange, ActivityPerSecond = m.ActivityPerSecond,
                };

                NiftySignal.AdaptiveObserverData.AdaptiveOptionStrikeBarRow FromFile(OptionStrikeBarMetrics m)
                {
                    var i = rows.First(r => table.Rows[r][ix.IndexOf("token")] == m.Token);
                    return new()
                    {
                        Token = m.Token, TradingSymbol = m.Token, MetricsVersion = OptionStrikeBarMetrics.MetricsVersion, Strike = m.Strike, Side = m.Side, DeltaStart = Cell(table, i, "os3_delta_start"), DeltaChange = Cell(table, i, "os3_delta_change"),
                        VegaStart = Cell(table, i, "os3_vega_start"), VegaChange = Cell(table, i, "os3_vega_change"), IvStart = Cell(table, i, "os2_iv_start"),
                        IvChange = Cell(table, i, "os2_iv_change"), ActivityPerSecond = Cell(table, i, "os2_activity_per_s"),
                    };
                }

                fromEngine.Add(NiftySignal.Dashboard.Services.OptionDirectionRatios.Context(FromEngine(ce), FromEngine(pe)).Delta);
                fromFile.Add(NiftySignal.Dashboard.Services.OptionDirectionRatios.Context(FromFile(ce), FromFile(pe)).Delta);
            }

            if (fromEngine.Count == 0)
            {
                continue;
            }

            var a = NiftySignal.Dashboard.Services.OptionDirectionRatios.Average(fromEngine);
            var b = NiftySignal.Dashboard.Services.OptionDirectionRatios.Average(fromFile);
            Assert.Equal(a, b);
            compared++;
        }

        Assert.True(compared > 0, "no bar had strike pairs in the synthetic session");
    }
}
