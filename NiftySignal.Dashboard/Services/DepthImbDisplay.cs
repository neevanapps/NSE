using NiftySignal.MarketSummary;

namespace NiftySignal.Dashboard.Services;

/// <summary>
/// Display convention for the FUTURES Depth Imb L5 column only (NSE Improvement Plan 2026-12-05, item 4): displayed = −raw, applied exactly once at render time
/// to the value, the signed numerator (hence the signed percentage) and the colour/sign class. Raw, stored, research, strategy-input and OPTIONS depth values are untouched.
/// Zero stays +0 (never "-0").
/// </summary>
public static class DepthImbDisplay
{
    public const string Label = "Depth Imb L5 (Inv)";

    public const string Legend = "Futures Depth Imb L5 is shown INVERTED (displayed = −raw imbalance, % and colour); the options Depth L5 Dir columns are NOT inverted: a display convention only.";

    public static RatioPart Invert(RatioPart p) => MicroDevDisplay.Invert(p);
}
