namespace NiftySignal.MarketState;

/// <summary>The one live methodology of V1: nine primary metrics, exact fractional weights, the approved tanh normalization. Unit and sign-convention texts must equal the calibration artifact byte for byte (generated from the research package).</summary>
public static class Methodology
{
    public const string Id = "market-state-composite-9m-v1";
    public const string ArtifactSchema = "nifty-market-state-calibration/2";
    public const double TanhConstant = 1.09861228866811;
    public static readonly int[] Windows = [5, 10, 20];
    public static readonly string[] Buckets = ["DTE0", "DTE1", "DTE2+"];
    public static readonly string[] Metrics = ["f_price", "f_enriched", "f_ofi5", "f_md5", "o_greek", "o_enriched", "o_activity", "o_ofi5", "o_md5"];
    public static readonly string[] FuturesMetrics = ["f_price", "f_enriched", "f_ofi5", "f_md5"];
    public static readonly string[] OptionsMetrics = ["o_greek", "o_enriched", "o_activity", "o_ofi5", "o_md5"];
    public static readonly string[] PooledMetrics = ["o_greek", "o_md5"];
    /// <summary>Overall weights in twelfths (sum 12). Integers keep the exact fractions; w = n / 12.</summary>
    public static readonly IReadOnlyDictionary<string, int> CompositeTwelfths = new Dictionary<string, int> { ["f_price"] = 2, ["f_enriched"] = 2, ["f_ofi5"] = 1, ["f_md5"] = 1, ["o_greek"] = 2, ["o_enriched"] = 1, ["o_activity"] = 1, ["o_ofi5"] = 1, ["o_md5"] = 1 };
    public static readonly IReadOnlyDictionary<string, int> FuturesSixths = new Dictionary<string, int> { ["f_price"] = 2, ["f_enriched"] = 2, ["f_ofi5"] = 1, ["f_md5"] = 1 };
    public static readonly IReadOnlyDictionary<string, int> OptionsSixths = new Dictionary<string, int> { ["o_greek"] = 2, ["o_enriched"] = 1, ["o_activity"] = 1, ["o_ofi5"] = 1, ["o_md5"] = 1 };
    public static double Weight(string metric) => CompositeTwelfths[metric] / 12d;
    public static readonly IReadOnlyDictionary<string, string> Units = new Dictionary<string, string>
    {
        ["f_price"] = "ratio %",
        ["f_enriched"] = "ratio %",
        ["f_ofi5"] = "ratio %",
        ["f_md5"] = "price units (rupees) per event",
        ["o_greek"] = "percentage points",
        ["o_enriched"] = "ratio %",
        ["o_activity"] = "ratio % of CE+PE rate",
        ["o_ofi5"] = "ratio %",
        ["o_md5"] = "price units (rupees) per event",
    };
    public static readonly IReadOnlyDictionary<string, string> SignConventions = new Dictionary<string, string>
    {
        ["f_price"] = "positive = futures price displacement up",
        ["f_enriched"] = "positive = net aggressor buy volume (quote-derived, tick-rule fallback)",
        ["f_ofi5"] = "positive = net bid-side queue addition / ask-side removal (buy pressure), raw production sign",
        ["f_md5"] = "RAW production sign: positive = bid side holds more top-5 quantity; NOT the Dashboard display inversion",
        ["o_greek"] = "CE delta change - PE delta change (percentage points of start |delta|), production sign",
        ["o_enriched"] = "CE net aggressor buy - PE net aggressor buy over combined traded volume; positive = more net call buying than put buying (bullish underlying evidence); production sign, not inverted",
        ["o_activity"] = "CE traded-quantity rate - PE traded-quantity rate; carries NO aggressor direction; provisional",
        ["o_ofi5"] = "CE net OFI5 - PE net OFI5 over combined gross; positive = more CE buy pressure than PE",
        ["o_md5"] = "RAW production sign: CE mean MicroDev5 - PE mean MicroDev5 (price units); NOT inverted",
    };
    /// <summary>"raw" = the calculator Metric.Raw; "ratio" = Metric.Num / Metric.Den x 100.</summary>
    public static string ScoreInput(string metric) => metric is "f_md5" or "o_greek" or "o_md5" ? "raw" : "ratio";
    public static string Calibration(string metric) => Array.IndexOf(PooledMetrics, metric) >= 0 ? "pooled_dte" : "global";
}
