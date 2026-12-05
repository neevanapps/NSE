using System.Text.Json;
using NiftySignal.MarketState;
using Xunit;

namespace NiftySignal.Tests.MarketState;

internal static class Fx
{
    public static string DataPath(string name) => Path.Combine(AppContext.BaseDirectory, "MarketState", "Data", name);
    public static string ArtifactV2Path => Path.Combine(AppContext.BaseDirectory, "Calibration", "market-state-calibration-17dev-v2.json");
    public static CalibrationArtifact ArtifactV2() => CalibrationArtifact.LoadFile(ArtifactV2Path);
    public static JsonDocument Golden() => JsonDocument.Parse(File.ReadAllBytes(DataPath("golden_nine_metric_v1.json")));
}

public class GoldenParityTests
{
    private const double Tol = 1e-9;

    [Fact]
    public void Squash_and_combination_reproduce_the_python_golden_observations()
    {
        using var g = Fx.Golden();
        var n = 0;
        foreach (var o in g.RootElement.GetProperty("observations").EnumerateArray())
        {
            var x = o.GetProperty("x"); var r = o.GetProperty("ref"); var s = o.GetProperty("S");
            var scores = new Dictionary<string, double?>();
            foreach (var m in Methodology.Metrics)
            {
                var sv = MarketScoring.Squash(x.GetProperty(m).GetDouble(), r.GetProperty(m).GetDouble());
                Assert.True(Math.Abs(sv!.Value - s.GetProperty(m).GetDouble()) < Tol, $"S {m}");
                scores[m] = sv;
            }
            var w = MarketScoring.Combine(scores);
            Assert.True(Math.Abs(w.Futures!.Value - o.GetProperty("F").GetDouble()) < Tol);
            Assert.True(Math.Abs(w.Options!.Value - o.GetProperty("O").GetDouble()) < Tol);
            Assert.True(Math.Abs(w.Composite!.Value - o.GetProperty("C").GetDouble()) < Tol);
            Assert.True(Math.Abs(w.Pressure!.Value - o.GetProperty("pressure").GetDouble()) < Tol);
            if (o.GetProperty("magnitude_agreement").ValueKind == JsonValueKind.Null) Assert.Null(w.MagnitudeAgreement);
            else Assert.True(Math.Abs(w.MagnitudeAgreement!.Value - o.GetProperty("magnitude_agreement").GetDouble()) < Tol);
            Assert.True(Math.Abs(w.SignConsensus!.Value - o.GetProperty("sign_consensus").GetDouble()) < Tol);
            n++;
        }
        Assert.Equal(279, n);
    }

    [Fact]
    public void Artifact_lookups_match_the_python_reference_for()
    {
        var a = Fx.ArtifactV2();
        using var g = Fx.Golden();
        var n = 0;
        foreach (var l in g.RootElement.GetProperty("artifact_lookups").EnumerateArray())
        {
            var got = a.ReferenceFor(l.GetProperty("metric").GetString()!, l.GetProperty("window").GetInt32(), l.GetProperty("bucket").GetString());
            Assert.Equal(l.GetProperty("reference").GetDouble(), got, 12);
            n++;
        }
        Assert.Equal(81, n);
        Assert.Equal("market-state-calibration-17dev-v2", a.Identity.ArtifactId);
        Assert.Equal("market-state-calibration-17dev-v1", a.ParentArtifactId);
    }

    [Fact]
    public void Missing_value_is_unavailable_never_zero_and_no_renormalization()
    {
        var s = Methodology.Metrics.ToDictionary(m => m, m => (double?)10.0);
        s["o_enriched"] = null;
        var w = MarketScoring.Combine(s);
        Assert.NotNull(w.Futures); Assert.Null(w.Options); Assert.Null(w.Composite); Assert.Null(w.Pressure); Assert.Null(w.MagnitudeAgreement); Assert.Null(w.SignConsensus);
        s["o_enriched"] = 10.0; s["f_price"] = null;
        w = MarketScoring.Combine(s);
        Assert.Null(w.Futures); Assert.NotNull(w.Options); Assert.Null(w.Composite);
    }

    [Fact]
    public void Weights_are_exact_and_sum_to_one()
    {
        Assert.Equal(12, Methodology.CompositeTwelfths.Values.Sum());
        Assert.Equal(1.0, Methodology.Metrics.Sum(Methodology.Weight), 15);
        Assert.Equal(1 / 6d, Methodology.Weight("f_price")); Assert.Equal(1 / 12d, Methodology.Weight("o_enriched"));
        Assert.Equal(1 / 6d, Methodology.Weight("o_greek")); Assert.Equal(1 / 12d, Methodology.Weight("o_activity"));
    }

    [Fact]
    public void Zero_pressure_makes_magnitude_agreement_unavailable()
    {
        var s = Methodology.Metrics.ToDictionary(m => m, m => (double?)0.0);
        var w = MarketScoring.Combine(s);
        Assert.Equal(0.0, w.Composite); Assert.Equal(0.0, w.Pressure); Assert.Null(w.MagnitudeAgreement);
    }

    [Fact]
    public void Score_input_uses_raw_only_for_the_three_raw_metrics_and_requires_positive_denominator()
    {
        Assert.Equal(0.5, MarketScoring.ScoreInput("f_md5", 0.5, 99, 1));
        Assert.Equal(25.0, MarketScoring.ScoreInput("o_enriched", 99, 1, 4));
        Assert.Null(MarketScoring.ScoreInput("o_enriched", 1, 1, 0));
        Assert.Null(MarketScoring.ScoreInput("f_price", 1, null, 4));
        Assert.Null(MarketScoring.ScoreInput("o_greek", double.NaN, null, null));
    }
}
