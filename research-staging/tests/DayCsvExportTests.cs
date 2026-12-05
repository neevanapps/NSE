using DayCsvExport;
using NiftySignal.Tests.Trading.Llm;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Llm;

namespace NiftySignal.Tests.Trading.Adapters;

public class DayCsvExportTests
{
    private static ExportResult Build(long? stopAfterRows = null)
    {
        var rows = LlmTestKit.Rows;
        var freeze = LlmTestKit.Freeze;
        return Exporter.Build(Collector.Run(freeze, SyntheticSession.Translator(freeze), rows, stopAfterRows));
    }

    [Fact]
    public void TheWideTable_HasOneRowPerCompletedBar_UniqueColumnNames_AndConsistentSessionAggregates()
    {
        var r = Build();
        var names = r.Columns.Select(c => c.Name).ToList();

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(r.Collected.Bars.Count, r.Wide.Rows.Count);
        Assert.All(r.Wide.Rows, row => Assert.Equal(names.Count, row.Length));
        var vol = names.IndexOf("session_volume_cum");
        var baseVolume = r.Collected.Freeze.Definition.BaseBarVolume;
        for (var i = 0; i < r.Wide.Rows.Count; i++)
        {
            Assert.Equal(((i + 1L) * baseVolume).ToString(System.Globalization.CultureInfo.InvariantCulture), r.Wide.Rows[i][vol]);
        }

        // every column has a dictionary definition (the dictionary is generated from the same list)
        Assert.All(r.Columns, c => Assert.False(string.IsNullOrWhiteSpace(c.Definition), c.Name));
    }

    [Fact]
    public void Truncating_TheInput_NeverChangesAnEarlierRow_Causality()
    {
        var full = Build();
        var cut = Build(stopAfterRows: LlmTestKit.Rows.Count * 2 / 3);

        Assert.True(cut.Contexts.Count > 3 && cut.Contexts.Count < full.Contexts.Count);
        for (var i = 0; i < cut.Contexts.Count; i++)
        {
            Assert.Equal(full.Wide.Rows[i], cut.Wide.Rows[i]);
        }
    }

    [Fact]
    public void Unavailable_IsAnEmptyCell_NeverZero()
    {
        var r = Build();
        var names = r.Columns.Select(c => c.Name).ToList();
        var basis = names.IndexOf("basis_delta");

        Assert.All(r.Wide.Rows, row => Assert.Equal(string.Empty, row[basis]));          // the synthetic session has no spot
        Assert.Equal("Unavailable", r.Wide.Rows[0][names.IndexOf("basis_status")]);
        var rolling = names.IndexOf("froll_efficiency");
        Assert.All(r.Wide.Rows.Take(9), row => Assert.Equal(string.Empty, row[rolling]));  // fewer than 10 bars: empty, not 0
    }
}
