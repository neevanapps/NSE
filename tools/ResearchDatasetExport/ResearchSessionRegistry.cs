using System.Globalization;
using System.Text.Json;

namespace ResearchDatasetExport;

/// <summary>
/// Fail-closed, allowlist-only eligibility of research sessions. There is NO list of sealed dates here and none is invented: the single source of truth is the
/// research dataset manifest of the owner-approved research store (<c>nifty-research-dataset-manifest/1</c>, ADR-004; the manifest-driven allowlist required by
/// docs/NSE_EDGE_DISCOVERY_MANDATE.md 16.1). The exporter may touch a session only when that manifest lists it in its <c>development</c> partition.
/// Everything else is denied by default: intermediate and forward validation sessions, restricted sessions, consumed-but-unlisted dates, and every session the
/// manifest does not know (including all sessions after 2026-11-23). An empty, missing, unreadable, malformed or inconsistent manifest authorizes nothing and aborts.
/// Widening access (a pre-registered, owner-approved evaluation, or prospective registration of a new session before 09:15 IST) needs an owner-approved change of the
/// manifest itself; this class never grants it.
/// </summary>
public static class ResearchSessionRegistry
{
    public const string EnvVar = "NSE_RESEARCH_MANIFEST";

    /// <summary>ADR-004. A manifest that disagrees refuses to authorize anything (moving these dates needs an ADR and a reviewed change here).</summary>
    public static readonly DateOnly DiscoveryThrough = new(2026, 10, 1);

    public static readonly DateOnly SealedFrom = new(2026, 10, 5);

    public static HashSet<DateOnly> Load(Func<string, string?>? env = null, Func<string, string>? readAllText = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        readAllText ??= File.ReadAllText;
        var path = env(EnvVar);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw Refuse($"{EnvVar} is not set (path of the research dataset manifest)");
        }

        string text;
        try
        {
            text = readAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refuse($"the manifest named by {EnvVar} cannot be read");
        }

        var manifest = ParseManifest(text);
        var authorized = new HashSet<DateOnly>(manifest.Development);
        // The prospective registry (if configured) can only ADD sessions the manifest does not classify; see ProspectiveSessionRegistry.
        var registryPath = env(ProspectiveSessionRegistry.EnvVar);
        if (!string.IsNullOrWhiteSpace(registryPath))
        {
            authorized.UnionWith(ProspectiveSessionRegistry.Authorized(ReadRegistry(registryPath, readAllText), manifest));
        }

        return authorized;
    }

    public static string ReadRegistry(string path, Func<string, string>? readAllText = null)
    {
        try
        {
            return (readAllText ?? File.ReadAllText)(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refuse($"the session registry named by {ProspectiveSessionRegistry.EnvVar} cannot be read");
        }
    }

    /// <summary>The manifest facts the guard needs: development sessions, every classified date, the last classified date.</summary>
    public sealed record ManifestView(HashSet<DateOnly> Development, Dictionary<DateOnly, string> Classified)
    {
        public HashSet<DateOnly> AllKnown => Classified.Keys.ToHashSet();

        public DateOnly LastKnown => Classified.Count == 0 ? default : Classified.Keys.Max();

        public string PartitionOf(DateOnly d) => Classified.TryGetValue(d, out var p) ? p : "unclassified";
    }

    public static HashSet<DateOnly> Parse(string manifestJson) => ParseManifest(manifestJson).Development;

    public static ManifestView ParseManifest(string manifestJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(manifestJson);
            var root = doc.RootElement;
            if (!(root.TryGetProperty("schema", out var schema) && schema.GetString() is { } s && s.StartsWith("nifty-research-dataset-manifest/", StringComparison.Ordinal)))
            {
                throw Refuse("unrecognized manifest schema");
            }

            var governance = root.GetProperty("governance");
            if (Date(governance.GetProperty("discovery_through")) != DiscoveryThrough || Date(governance.GetProperty("sealed_from")) != SealedFrom)
            {
                throw Refuse("the manifest governance dates differ from ADR-004 (discovery through 2026-10-01, sealed from 2026-10-05)");
            }

            var partitions = root.GetProperty("partitions");
            var development = Dates(partitions.GetProperty("development"));
            if (development.Count == 0)
            {
                throw Refuse("the manifest lists no development sessions");
            }

            var late = development.FirstOrDefault(d => d > DiscoveryThrough || d >= SealedFrom);
            if (late != default)
            {
                throw Refuse($"development partition contains {late:yyyy-MM-dd}, which is after the ADR-004 discovery limit");
            }

            var classified = development.ToDictionary(d => d, _ => "development");
            foreach (var other in partitions.EnumerateObject().Where(p => p.Name != "development" && p.Value.ValueKind == JsonValueKind.Array))
            {
                var dates = Dates(other.Value);
                if (dates.Overlaps(development))
                {
                    throw Refuse($"a development session is also listed in partition '{other.Name}'");
                }

                foreach (var d in dates)
                {
                    classified.TryAdd(d, other.Name);
                }
            }

            return new ManifestView(development, classified);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            if (ex is InvalidOperationException { Message: var m } && m.StartsWith("Research session eligibility", StringComparison.Ordinal))
            {
                throw;
            }

            throw Refuse("the manifest is malformed");
        }
    }

    /// <summary>Keeps only authorized sessions, and refuses a REQUESTED session that is not authorized (it is never opened).</summary>
    public static List<DateOnly> Allowed(IEnumerable<DateOnly> days, ISet<DateOnly> authorized, ISet<DateOnly>? requested = null)
    {
        if (requested is not null && requested.Where(d => !authorized.Contains(d)).OrderBy(d => d).FirstOrDefault() is var denied && denied != default)
        {
            throw Refuse($"{denied:yyyy-MM-dd} is not an authorized research session (not in the manifest's development partition); nothing was opened");
        }

        return days.Where(authorized.Contains).ToList();
    }

    static InvalidOperationException Refuse(string reason)
        => new($"Research session eligibility: refused, {reason}. Nothing was opened. No sessions are authorized without a valid manifest (deny by default).");

    static DateOnly Date(JsonElement e) => DateOnly.ParseExact(e.GetString() ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture);

    static HashSet<DateOnly> Dates(JsonElement array) => array.EnumerateArray().Select(Date).ToHashSet();
}
