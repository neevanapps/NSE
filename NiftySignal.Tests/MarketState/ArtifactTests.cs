using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NiftySignal.MarketState;
using Xunit;

namespace NiftySignal.Tests.MarketState;

public class ArtifactTests
{
    private static JsonObject Root() => JsonNode.Parse(File.ReadAllBytes(Fx.ArtifactV2Path))!.AsObject();

    /// <summary>Mutates the body, re-serialises it as a string and re-hashes, so only the semantic check (not the hash) can reject it.</summary>
    private static byte[] Rebuild(Action<JsonObject> mutate)
    {
        var root = Root();
        var body = JsonNode.Parse(root["body_json"]!.GetValue<string>())!.AsObject();
        mutate(body);
        var text = body.ToJsonString();
        root["body_json"] = text;
        root["body_sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    private static string Fail(byte[] bytes, IReadOnlyCollection<string>? auth = null) => Assert.Throws<ArtifactException>(() => CalibrationArtifact.Parse(bytes, auth)).Message;

    [Fact]
    public void Valid_v2_loads_and_exposes_identity()
    {
        var a = Fx.ArtifactV2();
        Assert.Equal("market-state-calibration-17dev-v2", a.Identity.ArtifactId);
        Assert.Equal(64, a.Identity.BodySha256.Length); Assert.Equal(64, a.Identity.FileSha256.Length);
        Assert.Equal(17, a.Sessions.Count);
    }

    [Fact]
    public void Body_hash_in_python_artifact_verifies_in_csharp() =>
        Assert.Equal("964eeb940c41a2ad1e8efa85e153679a1514f7ef54a1a5463e8cf6118af45d5f", Fx.ArtifactV2().Identity.BodySha256);

    [Fact]
    public void The_eight_metric_v1_artifact_is_rejected() =>
        Assert.Contains("schema", Fail(File.ReadAllBytes(Fx.DataPath("market-state-calibration-17dev-v1.json"))));

    [Fact]
    public void Tampered_body_is_rejected()
    {
        var root = Root();
        root["body_json"] = root["body_json"]!.GetValue<string>().Replace("\"windows_bars\":[5,10,20]", "\"windows_bars\":[5,10,21]");
        Assert.Contains("hash", Fail(Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    [Fact]
    public void Wrong_methodology_is_rejected() =>
        Assert.Contains("methodology", Fail(Rebuild(b => b["methodology"]!["id"] = "market-state-composite-8m-v1")));

    [Fact]
    public void Altered_weights_are_rejected() =>
        Assert.Contains("weights", Fail(Rebuild(b => b["weights"]!["composite_twelfths"]!["o_enriched"] = 2)));

    [Fact]
    public void Missing_metric_is_rejected() =>
        Assert.Contains("metric", Fail(Rebuild(b => b["metrics"]!.AsObject().Remove("o_enriched"))));

    [Fact]
    public void Wrong_sign_convention_is_rejected() =>
        Assert.Contains("sign", Fail(Rebuild(b => b["metrics"]!["f_md5"]!["sign_convention"] = "inverted")));

    [Fact]
    public void Wrong_calibration_assignment_is_rejected() =>
        Assert.Contains("calibration", Fail(Rebuild(b => b["metrics"]!["o_enriched"]!["calibration"] = "pooled_dte")));

    [Fact]
    public void Non_positive_reference_is_rejected() =>
        Assert.Contains("global reference", Fail(Rebuild(b => b["references"]!["f_price"]!["5"]!["global_reference"] = 0.0)));

    [Fact]
    public void Missing_window_is_rejected() =>
        Assert.Contains("window", Fail(Rebuild(b => b["references"]!["f_price"]!.AsObject().Remove("20"))));

    [Fact]
    public void Altered_pooled_arithmetic_is_rejected() =>
        Assert.Contains("pooled", Fail(Rebuild(b => b["references"]!["o_greek"]!["5"]!["dte"]!["DTE0"]!["pooled_reference"] = 40.0)));

    [Fact]
    public void Duplicate_session_is_rejected() =>
        Assert.Contains("duplicate", Fail(Rebuild(b => b["sessions"]!.AsArray().Add("2026-09-10"))));

    [Fact]
    public void Unauthorized_session_is_rejected()
    {
        var a = Fx.ArtifactV2();
        var allButOne = a.Sessions.Skip(1).ToList();
        Assert.Contains("unauthorized", Fail(File.ReadAllBytes(Fx.ArtifactV2Path), allButOne));
    }

    [Fact]
    public void Missing_parent_identity_is_rejected() =>
        Assert.Contains("parent", Fail(Rebuild(b => b["parent"]!.AsObject().Remove("file_sha256"))));

    [Fact]
    public void Unknown_dte_bucket_fails_closed_for_pooled_but_global_ignores_it()
    {
        var a = Fx.ArtifactV2();
        Assert.Throws<ArtifactException>(() => a.ReferenceFor("o_greek", 5, "DTE9"));
        Assert.Throws<ArtifactException>(() => a.ReferenceFor("o_md5", 10, null));
        Assert.True(a.ReferenceFor("o_enriched", 20, null) > 0);
    }

    [Fact]
    public void Options_enriched_is_global_and_the_eight_references_equal_v1()
    {
        // identity of the eight pre-existing references against the preserved v1 body
        var v1 = JsonNode.Parse(File.ReadAllBytes(Fx.DataPath("market-state-calibration-17dev-v1.json")))!["body"]!;
        var v2 = JsonNode.Parse(Root()["body_json"]!.GetValue<string>())!;
        foreach (var m in new[] { "f_price", "f_enriched", "f_ofi5", "f_md5", "o_greek", "o_activity", "o_ofi5", "o_md5" })
            foreach (var n in new[] { "5", "10", "20" })
                Assert.Equal(v1["references"]![m]![n]!["global_reference"]!.GetValue<double>(), v2["references"]![m]![n]!["global_reference"]!.GetValue<double>());
        Assert.Equal("global", v2["metrics"]!["o_enriched"]!["calibration"]!.GetValue<string>());
    }
}
