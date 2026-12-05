using System.Globalization;
using System.Text.Json.Serialization;
using NiftySignal.Trading.Adapters;

namespace NiftySignal.Trading.Llm;

/// <summary>A session extreme with its source: price, availability instant of the first trade update that printed it, and the completed bar containing it.</summary>
public sealed record ExtremeV2(double Price, string AtUtc, string AtIst, string? BarId);

public sealed record OpeningRangeV2(ExtremeV2? High, ExtremeV2? Low, string FromIst, string ToIst, bool Complete, int TradeUpdates);

/// <summary>Session open/high/low as of the bar's end (completed bars only) and the 09:15-09:30 opening range resolved on the trade-update tape.</summary>
public sealed record SessionV2(double? Open, string? OpenBarId, ExtremeV2? High, ExtremeV2? Low, OpeningRangeV2 OpeningRange);

/// <summary>
/// One completed futures bar for input contract V2. Every value is either present, explicitly null (not available / not yet defined), or zero because it IS zero.
/// <see cref="NotDefined"/> lists keys that are null by design at this bar (rolling statistics before 10 bars, residuals before the signal start);
/// <see cref="Missing"/> lists keys that are null although they should exist. Nothing is replaced by zero.
/// </summary>
public sealed class BarRecordV2 : IBarView
{
    public required string BarId { get; init; }
    public required long Seq { get; init; }
    public required string StartUtc { get; init; }
    public required string EndUtc { get; init; }
    public required string StartIst { get; init; }
    public required string EndIst { get; init; }
    public required double DurationSeconds { get; init; }
    public double? GapSeconds { get; init; }
    public required bool PreSignal { get; init; }
    public required bool SpansSignalStart { get; init; }
    public required bool Valid { get; init; }
    public required bool Ready { get; init; }

    // price (deterministic arithmetic on this bar)
    public required double O { get; init; }
    public required double H { get; init; }
    public required double L { get; init; }
    public required double C { get; init; }
    public required double Chg { get; init; }
    public required double Rng { get; init; }
    public double? Cl { get; init; }
    public double? Vwap { get; init; }

    // current-bar flow
    public required double Sr { get; init; }
    public required double Sc { get; init; }
    public required double Er { get; init; }
    public required double Fb { get; init; }
    public required int Tu { get; init; }
    public double? Vps { get; init; }

    // rolling 10 bars (null until 10 complete bars exist)
    public double? RRet { get; init; }
    public double? RSr { get; init; }
    public double? RSc { get; init; }
    public double? RSrc { get; init; }
    public double? REr { get; init; }
    public double? RFb { get; init; }
    public double? REff { get; init; }
    public double? RSeff { get; init; }
    public double? RVps { get; init; }
    public double? REl { get; init; }
    public int? RTu { get; init; }
    public double? RRng { get; init; }

    // option residuals (fixed 09:30 basket) and re-centred band flow
    public double? CeRes { get; init; }
    public double? PeRes { get; init; }
    public double? DirRes { get; init; }
    public double? StrRes { get; init; }
    public double? Cb { get; init; }
    public double? Pb { get; init; }
    public double? Rb { get; init; }
    public double? Bc { get; init; }
    public bool? Bn { get; init; }
    public long? CbOi { get; init; }
    public long? PbOi { get; init; }

    // futures open interest
    public long? Foi { get; init; }
    public long? FoiD { get; init; }
    public int? FoiN { get; init; }
    public int? FoiC { get; init; }
    public double? FoiAge { get; init; }
    public double? FoiChg { get; init; }
    public long? RFoi { get; init; }
    public double? RFoiP { get; init; }

    // futures level-1 microstructure (supporting)
    public long? Ofi { get; init; }
    public int? OfiN { get; init; }
    public double? Tob { get; init; }
    public double? Mdev { get; init; }
    public double? Bkc { get; init; }

    // centre contract of the bar (supplemental; the contract can change every bar)
    public double? CcK { get; init; }
    public string? CcExp { get; init; }
    public bool? CcChg { get; init; }
    public long? CeOiD { get; init; }
    public long? PeOiD { get; init; }
    public double? CeOiAge { get; init; }
    public double? PeOiAge { get; init; }
    public double? CeOiChg { get; init; }
    public double? PeOiChg { get; init; }
    public double? CeMidD { get; init; }
    public double? PeMidD { get; init; }
    public string? CePos { get; init; }
    public string? PePos { get; init; }
    public long? CeOfi { get; init; }
    public long? PeOfi { get; init; }
    public string? CeTok { get; init; }
    public string? PeTok { get; init; }

    public required IReadOnlyList<string> NotDefined { get; init; }
    public required IReadOnlyList<string> Missing { get; init; }
    public required SessionV2 Session { get; init; }
    public IReadOnlyList<double> BandStrikes { get; init; } = Array.Empty<double>();

    [JsonIgnore]
    public DateTimeOffset EndUtcTime => EndTime;

    string IBarView.BarId => BarId;

    bool IBarView.Ready => Ready;

    [JsonIgnore]
    public DateTimeOffset EndTime => DateTimeOffset.Parse(EndUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [JsonIgnore]
    public DateTimeOffset StartTime => DateTimeOffset.Parse(StartUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string Ist(DateTimeOffset t) => t.ToOffset(FreezeBuilder.Ist).ToString("HH:mm:ss.f", CultureInfo.InvariantCulture);

    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static BarRecordV2 From(TranslatedBar bar, DateTimeOffset? previousEnd)
    {
        var x = bar.Extras ?? throw new ArgumentException("The translated bar carries no extras (input contract V2 needs them).", nameof(bar));
        var ev = bar.Event.Info!;
        var m = bar.Metrics;
        var residual = m.Residuals.FirstOrDefault(r => r.Variant == BarRecord.ResidualVariantName);
        double? call = m.Call is { Available: true } ? m.Call.NotionalRollingStrictDeltaRatioTotal : null;
        double? put = m.Put is { Available: true } ? m.Put.NotionalRollingStrictDeltaRatioTotal : null;
        var rolling = x.Rolling;
        var pre = !ev.SignalStarted;
        var notDefined = new List<string>();
        var missing = new List<string>();
        void Track(string key, object? value, bool definedHere)
        {
            if (value is null)
            {
                (definedHere ? missing : notDefined).Add(key);
            }
        }

        Track("r_ret", m.FuturesRollingReturnBps, rolling is not null);
        Track("r_sr", m.FuturesRollingStrictDeltaRatioTotal, rolling is not null);
        foreach (var (key, value) in new (string, object?)[] { ("r_sc", rolling?.StrictCoverage), ("r_er", rolling?.EnrichedDeltaRatio), ("r_fb", rolling?.FallbackShare), ("r_eff", rolling?.Efficiency), ("r_seff", rolling?.SignedEfficiency), ("r_el", rolling?.ElapsedSeconds), ("r_tu", rolling?.TradeUpdates), ("r_rng", rolling?.WindowRange) })
        {
            Track(key, value, rolling is not null);
        }

        var residualDefined = !pre;
        Track("ce_res", residual?.CeResidualPct, residualDefined);
        Track("pe_res", residual?.PeResidualPct, residualDefined);
        Track("dir_res", residual?.DirectionalResidualPct, residualDefined);
        Track("str_res", residual?.StraddleResidualPct, residualDefined);
        var rb = call is { } c && put is { } p ? c - p : (double?)null;
        Track("cb", call, rolling is not null);
        Track("pb", put, rolling is not null);
        Track("rb", rb, rolling is not null);
        Track("foi", x.FuturesOi.OiClose, true);
        Track("ofi", x.Microstructure?.Ofi, true);
        Track("cc_k", x.CentreContract.CenterStrike, !pre);
        Track("ce_oi_d", x.CentreContract.CeOiDelta, !pre && x.CentreContract.CeToken is not null);
        Track("pe_oi_d", x.CentreContract.PeOiDelta, !pre && x.CentreContract.PeToken is not null);

        ExtremeV2? Ex(PriceExtreme? e) => e is null
            ? null
            : new ExtremeV2(e.Price, Iso(e.At), Ist(e.At), e.BarSeq is { } s ? "b" + s.ToString(CultureInfo.InvariantCulture) : null);
        var s = x.Session;
        var or = s.OpeningRange;
        var session = new SessionV2(
            s.Open,
            s.OpenBarSeq is { } ob ? "b" + ob.ToString(CultureInfo.InvariantCulture) : null,
            Ex(s.High),
            Ex(s.Low),
            new OpeningRangeV2(Ex(or.High), Ex(or.Low), Ist(or.From), Ist(or.To), or.Complete, or.TradeUpdates));

        var rng = m.High - m.Low;
        var f = x.Flow;
        var bkcDenominator = x.Microstructure is { } mm ? mm.ValidBookSeconds + mm.InvalidBookSeconds : 0d;
        return new BarRecordV2
        {
            BarId = "b" + bar.Event.BarSeq.ToString(CultureInfo.InvariantCulture),
            Seq = bar.Event.BarSeq,
            StartUtc = Iso(ev.StartAvailableAt),
            EndUtc = Iso(ev.EndAvailableAt),
            StartIst = Ist(ev.StartAvailableAt),
            EndIst = Ist(ev.EndAvailableAt),
            DurationSeconds = f.DurationSeconds,
            GapSeconds = previousEnd is { } pe ? (ev.StartAvailableAt - pe).TotalSeconds : null,
            PreSignal = pre,
            SpansSignalStart = s.BarSpansSignalStart,
            Valid = ev.IsValid,
            Ready = ev.Ready,
            O = m.Open,
            H = m.High,
            L = m.Low,
            C = m.Close,
            Chg = m.Close - m.Open,
            Rng = rng,
            Cl = rng > 0d ? (m.Close - m.Low) / rng : null,
            Vwap = f.Vwap,
            Sr = m.BarStrictDeltaRatioTotal,
            Sc = f.StrictCoverage,
            Er = f.EnrichedDeltaRatio,
            Fb = f.FallbackShare,
            Tu = f.TradeUpdates,
            Vps = f.VolumePerSecond,
            RRet = m.FuturesRollingReturnBps,
            RSr = m.FuturesRollingStrictDeltaRatioTotal,
            RSc = rolling?.StrictCoverage,
            RSrc = rolling?.StrictRatioClassified,
            REr = rolling?.EnrichedDeltaRatio,
            RFb = rolling?.FallbackShare,
            REff = rolling?.Efficiency,
            RSeff = rolling?.SignedEfficiency,
            RVps = rolling?.VolumePerSecond,
            REl = rolling?.ElapsedSeconds,
            RTu = rolling?.TradeUpdates,
            RRng = rolling?.WindowRange,
            CeRes = residual?.CeResidualPct,
            PeRes = residual?.PeResidualPct,
            DirRes = residual?.DirectionalResidualPct,
            StrRes = residual?.StraddleResidualPct,
            Cb = call,
            Pb = put,
            Rb = rb,
            Bc = x.Band.CenterStrike,
            Bn = x.Band.CenterStrike is null ? null : x.Band.Recentred,
            CbOi = x.Band.CallRollingOiChange,
            PbOi = x.Band.PutRollingOiChange,
            Foi = x.FuturesOi.OiClose,
            FoiD = x.FuturesOi.OiChange,
            FoiN = x.FuturesOi.ObservationsInBar,
            FoiC = x.FuturesOi.ChangesInBar,
            FoiAge = x.FuturesOi.ObservationAgeSeconds,
            FoiChg = x.FuturesOi.SecondsSinceLastChange,
            RFoi = rolling?.OiChange,
            RFoiP = rolling?.OiChangePct,
            Ofi = x.Microstructure?.Ofi,
            OfiN = x.Microstructure?.OfiTransitions,
            Tob = x.Microstructure?.TobEnd,
            Mdev = x.Microstructure?.MicroDevTimeWeighted,
            Bkc = bkcDenominator > 0d ? x.Microstructure!.ValidBookSeconds / bkcDenominator : null,
            CcK = x.CentreContract.CenterStrike,
            CcExp = x.CentreContract.Expiry,
            CcChg = x.CentreContract.CeToken is null ? null : x.CentreContract.ChangedFromPreviousBar,
            CeOiD = x.CentreContract.CeOiDelta,
            PeOiD = x.CentreContract.PeOiDelta,
            CeOiAge = x.CentreContract.CeOiObservationAgeSeconds,
            PeOiAge = x.CentreContract.PeOiObservationAgeSeconds,
            CeOiChg = x.CentreContract.CeOiSecondsSinceChange,
            PeOiChg = x.CentreContract.PeOiSecondsSinceChange,
            CeMidD = x.CentreContract.CeMidDelta,
            PeMidD = x.CentreContract.PeMidDelta,
            CePos = x.CentreContract.CePosition,
            PePos = x.CentreContract.PePosition,
            CeOfi = x.CentreContract.CeOfi,
            PeOfi = x.CentreContract.PeOfi,
            CeTok = x.CentreContract.CeToken,
            PeTok = x.CentreContract.PeToken,
            NotDefined = notDefined,
            Missing = missing,
            Session = session,
            BandStrikes = x.Band.Strikes,
        };
    }

    /// <summary>Numeric value of a bar field by its prompt key (null when the field is null / not numeric). Used to verify evidence citations.</summary>
    public double? Value(string key) => key switch
    {
        "dur" => Math.Round(DurationSeconds, 1),
        "gap" => GapSeconds is { } g ? Math.Round(g, 1) : null,
        "o" => Math.Round(O, 2),
        "h" => Math.Round(H, 2),
        "l" => Math.Round(L, 2),
        "c" => Math.Round(C, 2),
        "chg" => Math.Round(Chg, 2),
        "rng" => Math.Round(Rng, 2),
        "cl" => Round(Cl, 3),
        "vwap" => Round(Vwap, 2),
        "sr" => Round(Sr, 4),
        "sc" => Round(Sc, 4),
        "er" => Round(Er, 4),
        "fb" => Round(Fb, 4),
        "tu" => Tu,
        "vps" => Round(Vps, 1),
        "r_ret" => Round(RRet, 2),
        "r_sr" => Round(RSr, 4),
        "r_sc" => Round(RSc, 4),
        "r_src" => Round(RSrc, 4),
        "r_er" => Round(REr, 4),
        "r_fb" => Round(RFb, 4),
        "r_eff" => Round(REff, 3),
        "r_seff" => Round(RSeff, 3),
        "r_vps" => Round(RVps, 1),
        "r_el" => Round(REl, 1),
        "r_tu" => RTu,
        "r_rng" => Round(RRng, 2),
        "ce_res" => Round(CeRes, 3),
        "pe_res" => Round(PeRes, 3),
        "dir_res" => Round(DirRes, 3),
        "str_res" => Round(StrRes, 3),
        "cb" => Round(Cb, 4),
        "pb" => Round(Pb, 4),
        "rb" => Round(Rb, 4),
        "bc" => Bc,
        "cb_oi" => CbOi,
        "pb_oi" => PbOi,
        "foi" => Foi,
        "foi_d" => FoiD,
        "foi_n" => FoiN,
        "foi_c" => FoiC,
        "foi_age" => Round(FoiAge, 1),
        "foi_chg" => Round(FoiChg, 1),
        "r_foi" => RFoi,
        "r_foip" => Round(RFoiP, 6),
        "ofi" => Ofi,
        "ofi_n" => OfiN,
        "tob" => Round(Tob, 3),
        "mdev" => Round(Mdev, 4),
        "bkc" => Round(Bkc, 3),
        "cc_k" => CcK,
        "ce_oi_d" => CeOiD,
        "pe_oi_d" => PeOiD,
        "ce_oi_age" => Round(CeOiAge, 1),
        "pe_oi_age" => Round(PeOiAge, 1),
        "ce_oi_chg" => Round(CeOiChg, 1),
        "pe_oi_chg" => Round(PeOiChg, 1),
        "ce_mid_d" => Round(CeMidD, 3),
        "pe_mid_d" => Round(PeMidD, 3),
        "ce_ofi" => CeOfi,
        "pe_ofi" => PeOfi,
        _ => null,
    };

    /// <summary>Every numeric prompt key (the keys an evidence item may cite).</summary>
    public static readonly IReadOnlyList<string> NumericKeys = new[]
    {
        "dur", "gap", "o", "h", "l", "c", "chg", "rng", "cl", "vwap", "sr", "sc", "er", "fb", "tu", "vps",
        "r_ret", "r_sr", "r_sc", "r_src", "r_er", "r_fb", "r_eff", "r_seff", "r_vps", "r_el", "r_tu", "r_rng",
        "ce_res", "pe_res", "dir_res", "str_res", "cb", "pb", "rb", "bc", "cb_oi", "pb_oi",
        "foi", "foi_d", "foi_n", "foi_c", "foi_age", "foi_chg", "r_foi", "r_foip",
        "ofi", "ofi_n", "tob", "mdev", "bkc",
        "cc_k", "ce_oi_d", "pe_oi_d", "ce_oi_age", "pe_oi_age", "ce_oi_chg", "pe_oi_chg", "ce_mid_d", "pe_mid_d", "ce_ofi", "pe_ofi",
    };

    private static double? Round(double? v, int digits) => v is { } x && double.IsFinite(x) ? Math.Round(x, digits) : null;
}
