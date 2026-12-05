using System.Globalization;
using NiftySignal.Trading.Adapters;

namespace NiftySignal.Trading.Llm;

/// <summary>
/// One completed adaptive bar as the experiment sees it: identity, TRUE availability instant (the bar's closing-tick availability, never earlier), readiness flags
/// and exactly the metrics the existing translator derives. Fields that do not exist in the pipeline (order-flow imbalance, basis, open-interest direction,
/// option positions) are NOT represented and are listed as unavailable in every request. Values are rounded only when written into a prompt; this record keeps full precision.
/// </summary>
/// <summary>The minimum a run writer needs from a bar of either input contract.</summary>
public interface IBarView
{
    string BarId { get; }

    DateTimeOffset EndUtcTime { get; }

    bool Ready { get; }
}

public sealed record BarRecord(
    string BarId,
    long Seq,
    string StartUtc,
    string EndUtc,
    string EndIst,
    double DurationSeconds,
    bool SignalStarted,
    bool Valid,
    bool Ready,
    int ConsecutiveValidBars,
    double Open,
    double High,
    double Low,
    double Close,
    long Volume,
    double BarStrictDeltaRatio,
    double? RollingReturnBps10,
    double? RollingStrictRatio10,
    double? CeResidualPct,
    double? PeResidualPct,
    double? DirectionalResidualPct,
    double? StraddleResidualPct,
    string? ResidualUnavailableReason,
    double? CallBandRollingRatio,
    double? PutBandRollingRatio,
    double? RelativeBandRatio,
    double? BandCenterStrike,
    bool BandRecentred,
    string? ResidualBasket,
    bool BasketChanged,
    IReadOnlyList<string> MissingFields) : IBarView
{
    public const string ResidualVariantName = "AtmPlusMinus2";

    public DateTimeOffset EndUtcTime => DateTimeOffset.Parse(EndUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    public static BarRecord From(TranslatedBar bar, string? previousBasket)
    {
        var info = bar.Event.Info!;
        var m = bar.Metrics;
        var residual = m.Residuals.FirstOrDefault(r => r.Variant == ResidualVariantName);
        double? call = m.Call is { Available: true } ? m.Call.NotionalRollingStrictDeltaRatioTotal : null;
        double? put = m.Put is { Available: true } ? m.Put.NotionalRollingStrictDeltaRatioTotal : null;
        double? relative = call is { } c && put is { } p ? c - p : null;
        var missing = new List<string>();
        void Check(string name, double? value)
        {
            if (value is not { } v || !double.IsFinite(v))
            {
                missing.Add(name);
            }
        }

        Check("roll_ret_bps", m.FuturesRollingReturnBps);
        Check("roll_ratio", m.FuturesRollingStrictDeltaRatioTotal);
        Check("ce_res_pct", residual?.CeResidualPct);
        Check("pe_res_pct", residual?.PeResidualPct);
        Check("dir_res_pct", residual?.DirectionalResidualPct);
        Check("str_res_pct", residual?.StraddleResidualPct);
        Check("call_band_ratio", call);
        Check("put_band_ratio", put);
        Check("rel_band_ratio", relative);
        var basket = residual?.BasketIdentity;
        return new BarRecord(
            "b" + bar.Event.BarSeq.ToString(CultureInfo.InvariantCulture),
            bar.Event.BarSeq,
            info.StartAvailableAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            info.EndAvailableAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            info.EndAvailableAt.ToOffset(FreezeBuilder.Ist).ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            (info.EndAvailableAt - info.StartAvailableAt).TotalSeconds,
            info.SignalStarted,
            info.IsValid,
            info.Ready,
            info.ConsecutiveValidBars,
            m.Open,
            m.High,
            m.Low,
            m.Close,
            m.Volume,
            m.BarStrictDeltaRatioTotal,
            m.FuturesRollingReturnBps,
            m.FuturesRollingStrictDeltaRatioTotal,
            residual?.CeResidualPct,
            residual?.PeResidualPct,
            residual?.DirectionalResidualPct,
            residual?.StraddleResidualPct,
            residual?.UnavailableReason,
            call,
            put,
            relative,
            bar.Band?.CenterStrike,
            bar.Band?.BandRolled ?? false,
            basket,
            previousBasket is not null && basket is not null && !string.Equals(previousBasket, basket, StringComparison.Ordinal),
            missing);
    }
}
