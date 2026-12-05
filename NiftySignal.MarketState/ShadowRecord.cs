using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NiftySignal.MarketState;

/// <summary>
/// Why a record exists, fixed vocabulary.
/// observed_live: first evaluation of a bar by a service that had been watching continuously, durable-persisted before it was shown. Never assigned by age alone.
/// recovered: first evaluation of a bar the service did not observe live (startup/restart reconciliation, a cycle or persistence outage, or a publication older than the live-latency check). Reconstructed, not originally observed.
/// corrected: a later revision of an existing record (r1, r2, ...). The original line is never rewritten; <see cref="ShadowRecord.RootOrigin"/> keeps the origin of revision 0.
/// </summary>
public static class RecordOrigin
{
    public const string ObservedLive = "observed_live";
    public const string Recovered = "recovered";
    public const string Corrected = "corrected";
}

/// <summary>Why a first evaluation is <c>recovered</c>.</summary>
public static class RecoveryReason
{
    public const string StartupReconciliation = "startup_reconciliation";
    public const string ServiceOutage = "service_outage";
    public const string PersistenceOutage = "persistence_outage";
    public const string AgeOverThreshold = "age_over_threshold";
    public const string HistoricalBackfill = "historical_backfill";
}

public static class RecordStatus
{
    public const string Available = "available";
    public const string Unavailable = "unavailable";
    public const string Warmup = "warmup";
}

public static class DataSources
{
    public const string ObserverDatabase = "observer_database";
    public const string Fixture = "fixture";
}

/// <summary>"observed": the service itself read the source at that time. "reconstructed": taken later from a persisted row; the instant the service could have seen it live is NOT known and is not invented. "unknown": no timestamp could be established.</summary>
public static class AvailabilityKind
{
    public const string Observed = "observed";
    public const string Reconstructed = "reconstructed";
    public const string Unknown = "unknown";
}

/// <summary>One metric of one window: the raw cell, the score input, the artifact reference, the score, the weight and the contribution. Missing is null, never 0.</summary>
public sealed record MetricCell(double? Raw, double? Num, double? Den, double? Input, double? Reference, double? Score, double Weight, double? Contribution, string? Unavailable);

/// <summary>Identity of the authoritative source of one bar: the Observer's persisted bar publication (session id + bar sequence) and the bar row it publishes.</summary>
public sealed record SourceRef(string PublicationId, long? BarRowId, long? FirstSourceTickId, DateTimeOffset? FirstSeenUtc);

/// <summary>
/// One persisted evaluation of one (session, bar, window), schema 2. Every evaluated bar and window is recorded, available or not. Records are immutable: a correction is a NEW revision of the same logical key,
/// the original line stays in the file. <see cref="ContentHash"/> covers the scoring content only so identical re-evaluations are recognised as duplicates.
/// Every field named *Utc is an actual UTC instant serialised with a trailing Z (see <see cref="Json"/>). Event order of one record:
/// source bar published (SourcePublishedAtUtc) -> service first reads it (SourceFirstSeenUtc) -> score computed (ComputedAtUtc) -> durable append acknowledged (PersistedAtUtc, stamped by the journal)
/// -> externally published (publications.jsonl marker, then the Dashboard view). Nothing is shown or counted as published before it is durable.
/// </summary>
public sealed record ShadowRecord(
    string RecordId, int SchemaVersion, string SessionDate, int BarSeq, int WindowBars, int Revision, string Origin, string Status,
    DateTimeOffset? BarStartAvailableAtUtc, DateTimeOffset? BarEndAvailableAtUtc, double? FuturesClose,
    string ArtifactId, string ArtifactBodySha256, string MethodologyId, string BuildId,
    int? DteDays, string? DteBucket, string? Expiry,
    IReadOnlyDictionary<string, MetricCell> Metrics,
    double? Futures, double? Options, double? Composite, double? Pressure, double? MagnitudeAgreement, double? SignConsensus,
    IReadOnlyList<string> Reasons, int CleanRun, string ContentHash,
    // ---- provenance (schema 2) ----
    string? ArtifactFileSha256 = null,
    string DataSource = DataSources.ObserverDatabase,
    string? RootOrigin = null,
    string? RecoveryReason = null,
    string? Supersedes = null,
    string? SourcePublicationId = null,
    long? SourceBarRowId = null,
    string? SourceFingerprint = null,
    bool? SourceVerified = null,
    long? SourceLastTickId = null,
    bool? SourceEventGroupProven = null,
    DateTimeOffset? SourcePublishedAtUtc = null,
    string SourceAvailabilityKind = AvailabilityKind.Unknown,
    DateTimeOffset? SourceFirstSeenUtc = null,
    DateTimeOffset? ComputedAtUtc = null,
    DateTimeOffset? PersistedAtUtc = null)
{
    public const int Schema = 2;
    [JsonIgnore] public (string Date, int Bar, int Window) Key => (SessionDate, BarSeq, WindowBars);
    public static string IdFor(string date, int bar, int window, int revision) => $"{date}:{bar}:{window}:r{revision}";
    [JsonIgnore] public bool Available => Status == RecordStatus.Available;

    public static readonly JsonSerializerOptions Json = Build();

    private static JsonSerializerOptions Build()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,    // null is explicit: an unavailable value is written as null, never omitted and never 0
            WriteIndented = false,
        };
        o.Converters.Add(new UtcConverter());
        o.Converters.Add(new UtcNullableConverter());
        return o;
    }

    /// <summary>Writes every instant as UTC with a trailing Z (offset-aware inputs are converted); reads any ISO-8601 instant.</summary>
    private sealed class UtcConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => DateTimeOffset.Parse(r.GetString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        public override void Write(Utf8JsonWriter w, DateTimeOffset v, JsonSerializerOptions o) => w.WriteStringValue(v.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed class UtcNullableConverter : JsonConverter<DateTimeOffset?>
    {
        public override DateTimeOffset? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType == JsonTokenType.Null ? null : DateTimeOffset.Parse(r.GetString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        public override void Write(Utf8JsonWriter w, DateTimeOffset? v, JsonSerializerOptions o) { if (v is null) w.WriteNullValue(); else w.WriteStringValue(v.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture)); }
    }

    public string ToJsonLine() => JsonSerializer.Serialize(this, Json);

    public static ShadowRecord? TryParse(string line)
    {
        try { return JsonSerializer.Deserialize<ShadowRecord>(line, Json); } catch (JsonException) { return null; }
    }

    /// <summary>Hash of the scoring content only: bar identity and times, artifact, scores, reasons. Not identity, revision, origin, provenance, build or any write/compute time.</summary>
    public static string HashContent(ShadowRecord r)
    {
        var content = new
        {
            r.SessionDate, r.BarSeq, r.WindowBars, r.Status, r.BarStartAvailableAtUtc, r.BarEndAvailableAtUtc, r.FuturesClose, r.ArtifactId, r.ArtifactBodySha256, r.MethodologyId,
            r.DteDays, r.DteBucket, r.Expiry, r.Metrics, r.Futures, r.Options, r.Composite, r.Pressure, r.MagnitudeAgreement, r.SignConsensus, r.Reasons, r.CleanRun,
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(content, Json)))).ToLowerInvariant()[..32];
    }
}

/// <summary>Session metadata file (one per session directory). Doubles as the session pin: one validated artifact, methodology and data source per session.</summary>
public sealed record SessionMeta(
    int SchemaVersion, string SessionDate, string ArtifactId, string ArtifactBodySha256, string ArtifactFileSha256, string MethodologyId, string BuildId,
    int? DteDays, string? DteBucket, string? Expiry, DateTimeOffset PinnedAtUtc, string DataSource = DataSources.ObserverDatabase);

/// <summary>Written (append-only) once a record is durable and has been exposed: the externally visible publication instant of that record.</summary>
public sealed record PublicationMarker(string RecordId, DateTimeOffset PublishedAtUtc);
