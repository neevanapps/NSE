using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NiftySignal.MarketState;

public sealed class ArtifactException(string message) : Exception(message);

/// <summary>Identity of the pinned calibration: what every persisted record carries.</summary>
public sealed record ArtifactIdentity(string ArtifactId, string BodySha256, string FileSha256, string MethodologyId);

/// <summary>
/// Validated nine-metric calibration artifact (nifty-market-state-calibration/2). Mirrors the research validator (nsr/artifact2.py) check for check; failure is fail-closed:
/// nothing falls back to another reference. The eight-metric artifact (schema /1) is rejected.
/// </summary>
public sealed class CalibrationArtifact
{
    private readonly Dictionary<(string Metric, int Window), (double Global, bool Pooled, Dictionary<string, double> Pooled_)> _refs = new();

    public ArtifactIdentity Identity { get; }
    public IReadOnlyList<string> Sessions { get; }
    public string ParentArtifactId { get; }

    private CalibrationArtifact(ArtifactIdentity id, IReadOnlyList<string> sessions, string parent)
    {
        Identity = id; Sessions = sessions; ParentArtifactId = parent;
    }

    public static CalibrationArtifact LoadFile(string path, IReadOnlyCollection<string>? authorizedSessions = null)
    {
        var bytes = File.ReadAllBytes(path);
        return Parse(bytes, authorizedSessions);
    }

    public static CalibrationArtifact Parse(byte[] fileBytes, IReadOnlyCollection<string>? authorizedSessions = null)
    {
        var fileSha = Hex(SHA256.HashData(fileBytes));
        JsonDocument doc;
        try { doc = JsonDocument.Parse(fileBytes); }
        catch (JsonException e) { throw new ArtifactException("artifact is not valid JSON: " + e.Message); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ArtifactException("unsupported schema");
            if (Str(root, "schema") != Methodology.ArtifactSchema) throw new ArtifactException("unsupported schema");
            var bodyJson = Str(root, "body_json") ?? throw new ArtifactException("missing body_json");
            var declared = Str(root, "body_sha256");
            var actual = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(bodyJson)));
            if (!string.Equals(declared, actual, StringComparison.Ordinal)) throw new ArtifactException("body hash mismatch");
            var artifactId = Str(root, "artifact_id") ?? throw new ArtifactException("missing artifact id");

            using var bodyDoc = JsonDocument.Parse(bodyJson);
            var b = bodyDoc.RootElement;
            var meth = Obj(b, "methodology");
            if (Str(meth, "id") != Methodology.Id) throw new ArtifactException("scoring methodology mismatch");
            if (Int(meth, "metric_count") != 9) throw new ArtifactException("metric count must be 9");

            var metrics = Obj(b, "metrics");
            var names = metrics.EnumerateObject().Select(p => p.Name).ToHashSet();
            if (!names.SetEquals(Methodology.Metrics)) throw new ArtifactException("metric identities differ from the approved nine");

            var weights = Obj(b, "weights");
            if (!Same(Obj(weights, "composite_twelfths"), Methodology.CompositeTwelfths) || !Same(Obj(weights, "futures_sixths"), Methodology.FuturesSixths) || !Same(Obj(weights, "options_sixths"), Methodology.OptionsSixths))
                throw new ArtifactException("weights differ from the approved methodology");
            if (Methodology.CompositeTwelfths.Values.Sum() != 12) throw new ArtifactException("weights do not sum to one");

            foreach (var k in Methodology.Metrics)
            {
                var mm = Obj(metrics, k);
                if (Str(mm, "score_input") != Methodology.ScoreInput(k) || Str(mm, "raw_unit") != Methodology.Units[k] || Str(mm, "sign_convention") != Methodology.SignConventions[k])
                    throw new ArtifactException($"{k}: input definition, unit or sign convention differs");
                if (Str(mm, "calibration") != Methodology.Calibration(k)) throw new ArtifactException($"{k}: wrong calibration assignment");
            }

            var cal = Obj(b, "calibration");
            var wins = cal.GetProperty("windows_bars").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            if (!wins.SequenceEqual(Methodology.Windows) || b.GetProperty("tanh_constant").GetDouble() != Methodology.TanhConstant)
                throw new ArtifactException("calibration parameters differ");

            var sessions = b.GetProperty("sessions").EnumerateArray().Select(e => e.GetString()!).ToList();
            if (sessions.Distinct().Count() != sessions.Count) throw new ArtifactException("duplicate sessions");
            if (authorizedSessions is not null && sessions.Any(s => !authorizedSessions.Contains(s))) throw new ArtifactException("unauthorized calibration session");

            var refs = Obj(b, "references");
            var parsed = new Dictionary<(string, int), (double, bool, Dictionary<string, double>)>();
            foreach (var k in Methodology.Metrics)
            {
                if (!refs.TryGetProperty(k, out var rk)) throw new ArtifactException($"{k}: missing window references");
                var have = rk.EnumerateObject().Select(p => p.Name).ToHashSet();
                if (!have.SetEquals(Methodology.Windows.Select(w => w.ToString()))) throw new ArtifactException($"{k}: missing window references");
                foreach (var n in Methodology.Windows)
                {
                    var r = rk.GetProperty(n.ToString());
                    var g = r.GetProperty("global_reference").GetDouble();
                    if (!(g > 0) || double.IsInfinity(g) || double.IsNaN(g)) throw new ArtifactException($"{k}/{n}: invalid global reference");
                    if (!r.GetProperty("sessions").EnumerateArray().All(e => sessions.Contains(e.GetString()!))) throw new ArtifactException($"{k}/{n}: sessions outside calibration set");
                    var applied = Str(r, "applied_calibration");
                    if (applied != Str(Obj(metrics, k), "calibration")) throw new ArtifactException($"{k}/{n}: applied calibration differs from metric assignment");
                    var sessionCount = r.GetProperty("session_count").GetInt32();
                    var pooled = new Dictionary<string, double>();
                    foreach (var bk in r.GetProperty("dte").EnumerateObject())
                    {
                        var e = bk.Value;
                        if (!Methodology.Buckets.Contains(bk.Name)) throw new ArtifactException($"{k}/{n}/{bk.Name}: invalid pooled reference");
                        var pr = e.GetProperty("pooled_reference").GetDouble();
                        if (!(pr > 0)) throw new ArtifactException($"{k}/{n}/{bk.Name}: invalid pooled reference");
                        if (e.GetProperty("reference").ValueKind != JsonValueKind.Null)
                        {
                            var rb = e.GetProperty("reference").GetDouble();
                            if (!(rb > 0)) throw new ArtifactException($"{k}/{n}/{bk.Name}: invalid bucket reference");
                            var w = e.GetProperty("pooling_weight").GetDouble();
                            if (Math.Abs(w - (double)e.GetProperty("session_count").GetInt32() / sessionCount) > 1e-12) throw new ArtifactException($"{k}/{n}/{bk.Name}: pooling weight is not bucket sessions / all sessions");
                            if (Math.Abs(pr - (w * rb + (1 - w) * g)) > 1e-12 * Math.Max(1.0, g)) throw new ArtifactException($"{k}/{n}/{bk.Name}: pooled reference arithmetic");
                        }
                        pooled[bk.Name] = pr;
                    }
                    parsed[(k, n)] = (g, applied == "pooled_dte", pooled);
                }
            }

            var parent = Obj(b, "parent");
            if (string.IsNullOrEmpty(Str(parent, "body_sha256")) || string.IsNullOrEmpty(Str(parent, "file_sha256")) || string.IsNullOrEmpty(Str(parent, "artifact_id")))
                throw new ArtifactException("missing parent identity");

            var a = new CalibrationArtifact(new ArtifactIdentity(artifactId, actual, fileSha, Methodology.Id), sessions, Str(parent, "artifact_id")!);
            foreach (var kv in parsed) a._refs[kv.Key] = kv.Value;
            return a;
        }
    }

    /// <summary>The reference for one metric and window. Pooled metrics need a known DTE bucket; unknown means fail closed (null never means "use another reference").</summary>
    public double ReferenceFor(string metric, int window, string? dteBucket)
    {
        if (!_refs.TryGetValue((metric, window), out var r)) throw new ArtifactException($"no reference for {metric}/{window}");
        if (!r.Pooled) return r.Global;
        if (dteBucket is null || !r.Pooled_.TryGetValue(dteBucket, out var p)) throw new ArtifactException($"unknown DTE bucket {dteBucket}");
        return p;
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : -1;
    private static JsonElement Obj(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : throw new ArtifactException($"missing {name}");
    private static bool Same(JsonElement e, IReadOnlyDictionary<string, int> expected)
    {
        var props = e.EnumerateObject().ToList();
        return props.Count == expected.Count && props.All(p => expected.TryGetValue(p.Name, out var v) && p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() == v);
    }
}
