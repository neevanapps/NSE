using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;
using NiftySignal.Tests.Trading.Adapters;
using ResearchDatasetExport;

namespace NiftySignal.Tests.Research;

/// <summary>Dataset v3 depth5 parity: the exported columns equal the production trackers' own values, and tracking depth never changes a core row. Synthetic session only.</summary>
public sealed class Depth5ParityTests
{
    static Depth5ParityTests()
    {
        var manifest = Path.Combine(Path.GetTempPath(), "research-manifest-d5-test-" + Environment.ProcessId + ".json");
        File.WriteAllText(manifest, SessionRegistryTests.Manifest("2026-09-22"));
        Environment.SetEnvironmentVariable(ResearchSessionRegistry.EnvVar, manifest);
    }

    static SessionFreeze Freeze() => new()
    {
        TradeDate = SyntheticSession.Day,
        Definition = new AdaptiveSessionDefinition(SyntheticSession.Day, SyntheticSession.Future, SyntheticSession.Future, SyntheticSession.Day.AddDays(7), 65, AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars),
        WeeklyOptionExpiry = SyntheticSession.Expiry, Options = SyntheticSession.Chain(), OpenUtc = SyntheticSession.Ist(9, 15), SignalStartUtc = SyntheticSession.Ist(9, 30), SpotToken = "26000",
    };

    static readonly Lazy<List<RawTick>> Rows = new(() => ResearchDatasetExportTests.Synthetic(SyntheticSession.Ist(9, 15), SyntheticSession.Ist(11, 0)));

    static readonly Lazy<(Collected Col, ExportResult Result)> Run = new(() =>
    {
        var col = Replay.Run(Freeze(), Rows.Value);
        return (col, Exporter.Build(col));
    });

    [Fact]
    public void Book_ToMarketDepth_RoundTripsEveryPriceExactly()
    {
        foreach (var raw in Rows.Value.Where(r => r.Depth is not null).Take(5000))
        {
            var d = raw.Depth!.ToMarketDepth();
            Assert.Equal(raw.Depth.Price[0], (double)d.Bid1Price);
            Assert.Equal(raw.Depth.Price[4], (double)d.Bid5Price);
            Assert.Equal(raw.Depth.Price[5], (double)d.Ask1Price);
            Assert.Equal(raw.Depth.Price[9], (double)d.Ask5Price);
            Assert.Equal(raw.Depth.Qty[9], d.Ask5Qty);
        }
    }

    [Fact]
    public void TrackingDepth5_NeverChangesAnyCoreRow()
    {
        var off = Replay.Run(Freeze(), Rows.Value, depth5: false);
        var on = Run.Value.Col;
        Assert.Equal(off.Bars.Count, on.Bars.Count);
        for (var i = 0; i < off.Bars.Count; i++)
        {
            Assert.Equal(JsonSerializer.Serialize(off.Bars[i].Pkg), JsonSerializer.Serialize(on.Bars[i].Pkg with { Depth5 = null, OptionsDepth5 = null }));
        }
    }

    [Fact]
    public void ExportedFuturesDepth5_EqualsTheProductionTrackerValues_WithMissingStayingMissing()
    {
        var (col, result) = Run.Value;
        var t = result.FuturesDepth5;
        var ix = t.Header.ToList();
        var withDepth = col.Bars.Where(b => b.Pkg.Depth5 is not null).ToList();
        Assert.Equal(withDepth.Count, t.Rows.Count);
        Assert.True(t.Rows.Count > 20);
        var anyOfi = false;
        var anyMicro = false;
        for (var i = 0; i < t.Rows.Count; i++)
        {
            var d = withDepth[i].Pkg.Depth5!;
            string Cell(string c) => t.Rows[i][ix.IndexOf(c)];
            Assert.Equal(d.Ofi5?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", Cell("ofi5_net"));
            Assert.Equal(d.GrossOfi5?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", Cell("ofi5_gross"));
            Assert.Equal(d.Ofi5 is null, Cell("ofi5_ratio").Length == 0 || d.GrossOfi5 is null or 0);
            Assert.Equal(d.ValidMicroDev5Events.ToString(System.Globalization.CultureInfo.InvariantCulture), Cell("microdev5_valid_events"));
            Assert.Equal(d.ValidMicroDev5Events > 0, Cell("microdev5_mean").Length > 0);
            Assert.Equal(d.MicroDev5EventSum is null, Cell("microdev5_event_sum").Length == 0);
            anyOfi |= d.Ofi5 is not null;
            anyMicro |= d.MicroDev5EventSum is not null;
            if (d.BidNotionalEventSum is { } b && d.AskNotionalEventSum is { } a && b + a != 0d)
            {
                Assert.Equal((b - a) / (b + a), double.Parse(Cell("depth_l5_imbalance_event"), System.Globalization.CultureInfo.InvariantCulture), 12);
            }
        }

        Assert.True(anyOfi && anyMicro, "the synthetic session carries five-level books: OFI5 and MicroDev5 must exist in at least one bar");
    }

    [Fact]
    public void ExportedOptionsDepth5_HasOneRowPerBarAndUniverseContract_EqualToTheTracker()
    {
        var (col, result) = Run.Value;
        var t = result.OptionsDepth5;
        var ix = t.Header.ToList();
        var expectedRows = col.Bars.Sum(b => b.Pkg.OptionsDepth5?.Count ?? 0);
        Assert.Equal(expectedRows, t.Rows.Count);
        Assert.True(expectedRows > 0);
        var byKey = col.Bars.SelectMany(b => (b.Pkg.OptionsDepth5 ?? []).Select(o => (b.Pkg.FutureBar.BarSeq, o))).ToDictionary(x => (x.BarSeq, x.o.Token), x => x.o);
        foreach (var row in t.Rows)
        {
            var key = (int.Parse(row[ix.IndexOf("bar_seq")]), row[ix.IndexOf("token")]);
            var o = byKey[key];
            Assert.Equal(o.Side == OptionType.Call ? "CE" : "PE", row[ix.IndexOf("side")]);
            Assert.Equal(o.Depth.ValidDepthEvents.ToString(System.Globalization.CultureInfo.InvariantCulture), row[ix.IndexOf("depth_valid_events")]);
            Assert.Equal(o.Depth.Ofi5?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", row[ix.IndexOf("ofi5_net")]);
        }
    }
}
