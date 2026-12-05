using System.Globalization;
using System.Text.Json;
using NiftySignal.Trading.Adapters;

namespace NiftySignal.Trading.Llm;

public sealed record BarPassV2Result(IReadOnlyList<BarRecordV2> Bars, TranslatorCounters Counters, long Rows);

public sealed record FieldCoverage(string Key, int ReadyBarsWithValue, int ReadyBars, double Share, bool Required);

public sealed record CoverageReportV2(
    string TradeDate,
    long Rows,
    long RowsAccepted,
    long RowsQuarantined,
    int Bars,
    int PreSignalBars,
    int SignalStartedBars,
    int ReadyBars,
    string? FirstReadyBarIst,
    string? LastBarIst,
    double MaxGapBetweenBarsSeconds,
    int BarsWithGap,
    int BarsSpanningSignalStart,
    IReadOnlyList<FieldCoverage> Fields,
    IReadOnlyList<string> RequiredFailures,
    int OiChangeBars,
    int BarsWithCentreContractChange,
    int BandRecentredBars,
    FreezeReport Freeze,
    IReadOnlyList<string> Unavailable);

public static class BarPassV2
{
    /// <summary>Required fields (the V1 set plus the new flow / efficiency / urgency / session fields): each must be present on at least this share of ready bars.</summary>
    public const double RequiredShare = 0.80;

    private static readonly string[] RequiredKeys =
    {
        "o", "h", "l", "c", "chg", "rng", "dur", "tu", "sr", "sc", "er", "fb", "r_ret", "r_sr", "r_sc", "r_er", "r_fb", "r_eff", "r_seff", "r_vps", "r_el", "r_tu", "r_rng",
        "ce_res", "pe_res", "dir_res", "str_res", "cb", "pb", "rb", "bc", "foi",
    };

    public static BarPassV2Result Collect(SessionFreeze freeze, TranslatorOptions options, IEnumerable<SourceTick> rows, int pageSize = 5_000)
    {
        var translator = new AdaptiveEventTranslator(freeze, options);
        var bars = new List<BarRecordV2>();
        long count = 0;
        void Drain(IReadOnlyList<TranslatedGroup> groups)
        {
            foreach (var g in groups)
            {
                foreach (var b in g.Bars)
                {
                    bars.Add(BarRecordV2.From(b, bars.Count == 0 ? null : bars[^1].EndTime));
                }
            }
        }

        var inPage = 0;
        foreach (var row in rows)
        {
            translator.Offer(row);
            count++;
            if (++inPage >= pageSize)
            {
                Drain(translator.Release());
                inPage = 0;
            }
        }

        Drain(translator.Release());
        Drain(translator.Finish());
        return new BarPassV2Result(bars, translator.Counters, count);
    }

    public static CoverageReportV2 Describe(BarPassV2Result pass, FreezeReport freeze)
    {
        var bars = pass.Bars;
        var ready = bars.Where(b => b.Ready).ToList();
        var fields = new List<FieldCoverage>();
        foreach (var key in BarRecordV2.NumericKeys)
        {
            var have = ready.Count(b => b.Value(key) is not null);
            fields.Add(new FieldCoverage(key, have, ready.Count, ready.Count == 0 ? 0d : have / (double)ready.Count, RequiredKeys.Contains(key, StringComparer.Ordinal)));
        }

        var failures = new List<string>();
        if (ready.Count == 0)
        {
            failures.Add("no ready bar");
        }

        failures.AddRange(fields.Where(f => f.Required && f.Share < RequiredShare).Select(f => $"{f.Key} is present on only {f.Share:P0} of ready bars (required {RequiredShare:P0})"));
        if (freeze.AnchorCenterStrike is null)
        {
            failures.Add("no 09:30 residual anchor");
        }

        var gaps = bars.Select(b => b.GapSeconds ?? 0d).DefaultIfEmpty(0).Max();
        return new CoverageReportV2(
            freeze.TradeDate,
            pass.Rows,
            pass.Counters.Translated,
            pass.Counters.Quarantined,
            bars.Count,
            bars.Count(b => b.PreSignal),
            bars.Count(b => !b.PreSignal),
            ready.Count,
            ready.FirstOrDefault()?.EndIst,
            bars.LastOrDefault()?.EndIst,
            gaps,
            bars.Count(b => b.GapSeconds is > 0.0005),
            bars.Count(b => b.SpansSignalStart),
            fields,
            failures,
            bars.Count(b => b.FoiD is not null and not 0),
            bars.Count(b => b.CcChg == true),
            bars.Count(b => b.Bn == true),
            freeze,
            PromptSpecV2.Unavailable);
    }

    public static string Digest(IEnumerable<BarRecordV2> bars)
        => DatasetFiles.Sha256Text(string.Join('\n', bars.Select(b => JsonSerializer.Serialize(b, Json.Compact))));
}
