using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ResearchDatasetExport;

/// <summary>
/// Prospective session registry (task approved 2026-12-05). It EXTENDS the single authority of research eligibility; it never replaces or overrides it.
/// Authority order: (1) ADR-004 dates and the owner-approved research manifest decide everything the manifest knows; (2) this registry can only ADD sessions that the manifest
/// does not know, and only after the last date the manifest classifies. A registry entry can never authorize a date that is in any manifest partition, on or before
/// 2026-10-01, in the sealed range, or on or before the last manifest date; a conflict refuses the whole registry (fail closed), it is never resolved silently.
/// An unset registry variable means "no registry": only the manifest applies. A set but missing, unreadable, empty, malformed or inconsistent registry refuses everything.
/// Nothing here reclassifies a historical session and no sealed data is read: only dates and metadata are handled.
/// </summary>
public static class ProspectiveSessionRegistry
{
    public const string EnvVar = "NSE_RESEARCH_SESSION_REGISTRY";
    public const string Schema = "nifty-research-session-registry/1";
    public static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    public static readonly TimeSpan RegistrationDeadline = new(9, 15, 0);

    public static readonly string[] Partitions = ["development", "intermediate_validation", "forward_validation", "sealed"];
    public static readonly string[] Authorizations = ["authorized", "proposed", "denied"];
    public static readonly string[] Kinds = ["prospective", "retroactive_proposal"];

    /// <summary>Metadata recorded separately per session (all required, free text except where typed).</summary>
    public sealed record Entry(
        DateOnly Date, string Partition, string Authorization, string Kind, DateTimeOffset RegisteredAt, string Purpose, string PreviousExposure,
        string SourceAvailability, string DataQuality, string Contamination, string MetricCoverage, DateOnly? Expiry, int? Dte, string ProtocolVersion, string ApprovalRef);

    public sealed record Decision(DateOnly Date, bool Authorized, string Source, string Partition, string Reason);

    /// <summary>Returns the registry's contribution: the sessions it authorizes for DEVELOPMENT use. Validates every entry against the manifest.</summary>
    public static HashSet<DateOnly> Authorized(string registryJson, ResearchSessionRegistry.ManifestView manifest)
    {
        var entries = ParseEntries(registryJson, manifest);
        return entries.Where(e => e.Authorization == "authorized" && e.Partition == "development").Select(e => e.Date).ToHashSet();
    }

    public static List<Entry> ParseEntries(string registryJson, ResearchSessionRegistry.ManifestView manifest)
    {
        try
        {
            var root = JsonNode.Parse(registryJson)?.AsObject() ?? throw Refuse("the registry is not a JSON object");
            if (root["schema"]?.GetValue<string>() != Schema)
            {
                throw Refuse("unrecognized registry schema");
            }

            var gov = root["governance"]?.AsObject() ?? throw Refuse("governance is missing");
            if (D(gov["discovery_through"]) != ResearchSessionRegistry.DiscoveryThrough || D(gov["sealed_from"]) != ResearchSessionRegistry.SealedFrom)
            {
                throw Refuse("the registry governance dates differ from ADR-004");
            }

            var array = root["sessions"]?.AsArray() ?? throw Refuse("sessions is missing");
            if (array.Count == 0)
            {
                throw Refuse("the registry lists no sessions (an empty registry authorizes nothing and is refused)");
            }

            var entries = new List<Entry>();
            foreach (var node in array)
            {
                var o = node?.AsObject() ?? throw Refuse("a session entry is not an object");
                string S(string name) => o[name]?.GetValue<string>() is { Length: > 0 } v ? v : throw Refuse($"session entry field '{name}' is missing or empty");
                var date = D(o["date"]);
                var e = new Entry(date, S("partition"), S("authorization"), S("registration_kind"), DateTimeOffset.Parse(S("registered_at"), CultureInfo.InvariantCulture),
                    S("purpose"), S("previous_exposure"), S("source_availability"), S("data_quality"), S("contamination"), S("metric_coverage"),
                    o["expiry"] is { } ex ? D(ex) : null, o["dte"] is { } dt ? dt.GetValue<int>() : null, S("protocol_version"),
                    o["approval_ref"]?.GetValue<string>() ?? "");
                Validate(e, manifest);
                if (entries.Any(x => x.Date == e.Date))
                {
                    throw Refuse($"{e.Date:yyyy-MM-dd} is registered twice");
                }

                entries.Add(e);
            }

            return entries;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        {
            if (ex is InvalidOperationException { Message: var m } && m.StartsWith("Research session registry", StringComparison.Ordinal))
            {
                throw;
            }

            throw Refuse("the registry is malformed");
        }
    }

    static void Validate(Entry e, ResearchSessionRegistry.ManifestView manifest)
    {
        if (!Partitions.Contains(e.Partition) || !Authorizations.Contains(e.Authorization) || !Kinds.Contains(e.Kind))
        {
            throw Refuse($"{e.Date:yyyy-MM-dd}: unknown partition, authorization or kind");
        }

        if (manifest.AllKnown.Contains(e.Date) || e.Date <= ResearchSessionRegistry.DiscoveryThrough || e.Date <= manifest.LastKnown)
        {
            throw Refuse($"{e.Date:yyyy-MM-dd} is already classified by the manifest or precedes its last classified date ({manifest.LastKnown:yyyy-MM-dd}); the registry never overrides it");
        }

        if (e.Authorization != "authorized")
        {
            return; // proposed and denied entries record metadata and grant nothing
        }

        if (e.Partition == "sealed")
        {
            throw Refuse($"{e.Date:yyyy-MM-dd}: a sealed session cannot be authorized");
        }

        if (e.Kind == "prospective")
        {
            var deadline = new DateTimeOffset(e.Date.ToDateTime(TimeOnly.FromTimeSpan(RegistrationDeadline)), Ist);
            if (e.RegisteredAt >= deadline)
            {
                throw Refuse($"{e.Date:yyyy-MM-dd}: registered at {e.RegisteredAt:O}, not before 09:15 IST of the session date");
            }
        }
        else if (e.Partition != "development" || string.IsNullOrWhiteSpace(e.ApprovalRef))
        {
            throw Refuse($"{e.Date:yyyy-MM-dd}: a retroactive authorization is development-only and needs an approval reference");
        }
    }

    /// <summary>Read-only description of one date: who decides and why. Used by the verify command.</summary>
    public static Decision Describe(DateOnly date, ResearchSessionRegistry.ManifestView manifest, IReadOnlyList<Entry>? registry)
    {
        if (manifest.Development.Contains(date))
        {
            return new(date, true, "manifest", "development", "listed in the manifest development partition (consumed; discovery use only)");
        }

        if (manifest.AllKnown.Contains(date))
        {
            return new(date, false, "manifest", manifest.PartitionOf(date), "classified by the manifest in a non-development partition: denied");
        }

        var entry = registry?.FirstOrDefault(x => x.Date == date);
        if (entry is null)
        {
            return new(date, false, "none", "unregistered", "not in the manifest and not registered: denied by default");
        }

        var granted = entry.Authorization == "authorized" && entry.Partition == "development";
        var reason = entry.Authorization != "authorized"
            ? $"registry entry is '{entry.Authorization}': grants nothing"
            : entry.Partition != "development"
                ? $"authorized for '{entry.Partition}' only; the exporter serves development sessions only"
                : $"registered {entry.RegisteredAt:O} ({entry.Kind}) for development";
        return new(date, granted, "registry", entry.Partition, reason);
    }

    /// <summary>Appends one prospective registration (never edits or removes an entry). Refuses at or after 09:15 IST of the session date, and any conflict.</summary>
    public static string Register(string existingJson, string? existingPathForMessages, ResearchSessionRegistry.ManifestView manifest, DateOnly date, string partition, string purpose,
        string protocolVersion, DateTimeOffset now, DateOnly? expiry, int? dte)
    {
        if (partition == "sealed")
        {
            throw Refuse("a session cannot be registered as sealed by this command");
        }

        var nowIst = now.ToOffset(Ist);
        var entry = new JsonObject
        {
            ["date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["partition"] = partition,
            ["authorization"] = "authorized",
            ["registration_kind"] = "prospective",
            ["registered_at"] = nowIst.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            ["purpose"] = purpose,
            ["previous_exposure"] = "none known at registration (registered before the session opened)",
            ["source_availability"] = "not yet assessed",
            ["data_quality"] = "not yet assessed",
            ["contamination"] = "none known at registration",
            ["metric_coverage"] = "not yet assessed",
            ["protocol_version"] = protocolVersion,
        };
        if (expiry is not null)
        {
            entry["expiry"] = expiry.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (dte is not null)
        {
            entry["dte"] = dte.Value;
        }

        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            root = new JsonObject
            {
                ["schema"] = Schema,
                ["governance"] = new JsonObject { ["discovery_through"] = "2026-10-01", ["sealed_from"] = "2026-10-05" },
                ["sessions"] = new JsonArray(),
            };
        }
        else
        {
            ParseEntries(existingJson, manifest); // a registry that is already invalid is never extended
            root = JsonNode.Parse(existingJson)!.AsObject();
        }

        root["sessions"]!.AsArray().Add(entry);
        var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        ParseEntries(text, manifest); // the result must itself be valid: this is what refuses late, conflicting or duplicate registrations
        return text;
    }

    /// <summary>
    /// Appends one RETROACTIVE development authorization for a session that was examined before authorization. It is recorded as kind "retroactive_proposal" with the machine clock
    /// as the registration time (never backdated, never represented as prospective); it needs an owner approval reference and states the previous exposure, quality and contamination.
    /// Refuses a session that has not finished (the date must be before today in IST), anything the manifest classifies, and anything but development.
    /// </summary>
    public static string RegisterRetroactive(string existingJson, ResearchSessionRegistry.ManifestView manifest, DateOnly date, string purpose, string protocolVersion, DateTimeOffset now,
        string approvalRef, string previousExposure, string sourceAvailability, string dataQuality, string contamination, string metricCoverage, DateOnly? expiry, int? dte)
    {
        var nowIst = now.ToOffset(Ist);
        if (date >= DateOnly.FromDateTime(nowIst.DateTime))
        {
            throw Refuse($"{date:yyyy-MM-dd}: a retroactive authorization applies to a finished session only; use the prospective registration before 09:15 IST");
        }

        var entry = new JsonObject
        {
            ["date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["partition"] = "development",
            ["authorization"] = "authorized",
            ["registration_kind"] = "retroactive_proposal",
            ["registered_at"] = nowIst.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            ["purpose"] = purpose,
            ["previous_exposure"] = previousExposure,
            ["source_availability"] = sourceAvailability,
            ["data_quality"] = dataQuality,
            ["contamination"] = contamination,
            ["metric_coverage"] = metricCoverage,
            ["protocol_version"] = protocolVersion,
            ["approval_ref"] = approvalRef,
        };
        if (expiry is not null)
        {
            entry["expiry"] = expiry.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (dte is not null)
        {
            entry["dte"] = dte.Value;
        }

        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            root = new JsonObject
            {
                ["schema"] = Schema,
                ["governance"] = new JsonObject { ["discovery_through"] = "2026-10-01", ["sealed_from"] = "2026-10-05" },
                ["sessions"] = new JsonArray(),
            };
        }
        else
        {
            ParseEntries(existingJson, manifest);
            root = JsonNode.Parse(existingJson)!.AsObject();
        }

        root["sessions"]!.AsArray().Add(entry);
        var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        ParseEntries(text, manifest);
        return text;
    }

    static InvalidOperationException Refuse(string reason) => new($"Research session registry: refused, {reason}. Nothing was opened or written. Unregistered sessions are denied by default.");

    static DateOnly D(JsonNode? n) => DateOnly.ParseExact(n?.GetValue<string>() ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
