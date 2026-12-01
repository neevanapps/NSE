using System.Globalization;
using System.Text.Json;

namespace NiftySignal.Domain;

/// <summary>
/// Automatic end-of-session shutdown of one service (section "SessionShutdown"). Off unless <see cref="Enabled"/>. The intervals are starting values, not measured ones.
/// </summary>
public sealed record SessionShutdownOptions
{
    public const string SectionName = "SessionShutdown";

    public bool Enabled { get; init; }
    public TimeOnly EarliestShutdownIst { get; init; } = new(15, 35);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>A blocked shutdown is logged at this interval.</summary>
    public TimeSpan WarningInterval { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>A shutdown still blocked this long after <see cref="EarliestShutdownIst"/> is alerted.</summary>
    public TimeSpan AlertDelay { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan AlertReminder { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Folder of the per-service completion markers; the four services of one installation must use the same one.</summary>
    public string MarkerDirectory { get; init; } = DefaultMarkerDirectory;

    public static string DefaultMarkerDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NiftySignal", "session-completion");

    /// <summary>
    /// A marker certifies only the process that wrote it: a starting service removes the one an earlier instance left for today, whether or not the feature is enabled now.
    /// When enabled, a marker that cannot be removed stops the startup.
    /// </summary>
    public void RemoveOwnMarker(string service, TimeProvider clock)
    {
        try
        {
            SessionMarkers.Remove(MarkerDirectory, service, DateOnly.FromDateTime(clock.GetUtcNow().ToIst().DateTime));
        }
        catch (Exception ex) when (!Enabled && ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Reads the section through <paramref name="value"/> (key relative to the section). A present but unreadable or out-of-range value throws: a typo never silently becomes a default.</summary>
    public static SessionShutdownOptions Bind(Func<string, string?> value, TimeOnly defaultEarliest)
    {
        T Value<T>(string key, T fallback, Func<string, T> parse) => value(key) is { Length: > 0 } text ? parse(text) : fallback;
        TimeSpan Seconds(string key, TimeSpan fallback, int minimum)
        {
            var seconds = Value(key, (int)fallback.TotalSeconds, t => int.Parse(t, CultureInfo.InvariantCulture));
            return seconds >= minimum && seconds <= 3600 ? TimeSpan.FromSeconds(seconds) : throw new InvalidOperationException($"{SectionName}:{key} must be in [{minimum}, 3600].");
        }

        var d = new SessionShutdownOptions { EarliestShutdownIst = defaultEarliest };
        var options = d with
        {
            Enabled = Value("Enabled", false, bool.Parse),
            EarliestShutdownIst = Value("EarliestShutdownIst", defaultEarliest, t => TimeOnly.ParseExact(t, "HH:mm", CultureInfo.InvariantCulture)),
            PollInterval = Seconds("PollIntervalSeconds", d.PollInterval, 1),
            WarningInterval = Seconds("WarningIntervalSeconds", d.WarningInterval, 5),
            AlertDelay = Seconds("AlertDelaySeconds", d.AlertDelay, 0),
            AlertReminder = Seconds("AlertReminderSeconds", d.AlertReminder, 60),
            MarkerDirectory = Value("MarkerDirectory", d.MarkerDirectory, t => Path.IsPathFullyQualified(t) ? t : throw new InvalidOperationException($"{SectionName}:MarkerDirectory must be a full path.")),
        };
        // never earlier than the default of the service: a mistyped time must not stop a service inside its session
        if (options.EarliestShutdownIst < defaultEarliest)
            throw new InvalidOperationException($"{SectionName}:EarliestShutdownIst must not be before {defaultEarliest.ToString("HH:mm", CultureInfo.InvariantCulture)}.");
        return options;
    }
}

/// <summary>The record a service leaves when it has completed its session and asked to stop. One file per service and trade date; read by the services that depend on it.</summary>
public sealed record SessionMarker(string Service, DateOnly TradeDate, DateTimeOffset CompletedAtUtc, string CommitSha, string Detail);

public static class SessionMarkers
{
    public const string Host = "host", Observer = "observer", Execution = "execution", Dashboard = "dashboard";

    static string PathOf(string directory, string service, DateOnly day) =>
        Path.Combine(directory, $"{service}-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.json");

    public static void Remove(string directory, string service, DateOnly day)
    {
        var path = PathOf(directory, service, day);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>Written to a temporary file, flushed to disk, then renamed: a reader sees the whole marker or none.</summary>
    public static void Write(string directory, SessionMarker marker)
    {
        Directory.CreateDirectory(directory);
        var path = PathOf(directory, marker.Service, marker.TradeDate);
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, marker);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Null when there is no marker, or it cannot be read as one of that service and date: absence of proof means not completed.</summary>
    public static SessionMarker? Read(string directory, string service, DateOnly day)
    {
        try
        {
            var path = PathOf(directory, service, day);
            if (!File.Exists(path)) return null;
            var marker = JsonSerializer.Deserialize<SessionMarker>(File.ReadAllBytes(path));
            return marker is not null && marker.Service == service && marker.TradeDate == day ? marker : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// When a service may stop itself. Armed for a trade date only when the service was seen running on that weekday before <see cref="SessionEnd"/>, so one started afterwards (maintenance, review, a late restart)
/// is never stopped by the clock. The completion conditions are the service's own; this class only times the checks, rate-limits the reports and asks for the stop once. Single caller.
/// </summary>
public sealed class SessionShutdownGate(SessionShutdownOptions options, string service, TimeProvider clock, Action requestStop, Action<string> log)
{
    public static readonly TimeOnly SessionEnd = new(15, 30);

    DateOnly? _armedFor;
    DateTimeOffset? _checkedAt, _loggedAt, _alertedAt;

    public SessionShutdownOptions Options => options;

    /// <summary>The stop has been requested; nothing further is checked or written.</summary>
    public bool Completed { get; private set; }

    public DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().ToIst().DateTime);

    /// <summary>Called by the service's own loop. True when today's session is one this process may end.</summary>
    public bool Observe()
    {
        if (!options.Enabled) return false;
        var ist = clock.GetUtcNow().ToIst();
        var day = DateOnly.FromDateTime(ist.DateTime);
        if (ist.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && TimeOnly.FromDateTime(ist.DateTime) < SessionEnd) _armedFor = day;
        return _armedFor == day;
    }

    /// <summary>True when the completion conditions should be checked now.</summary>
    public bool IsDue()
    {
        if (Completed || !Observe()) return false;
        var now = clock.GetUtcNow();
        if (TimeOnly.FromDateTime(now.ToIst().DateTime) < options.EarliestShutdownIst) return false;
        if (_checkedAt is { } last && now - last < options.PollInterval) return false;
        _checkedAt = now;
        return true;
    }

    /// <summary>Logs what is outstanding (rate limited) and returns the alert text when one is due, otherwise null.</summary>
    public string? ReportBlocked(IReadOnlyList<string> reasons)
    {
        var now = clock.GetUtcNow();
        var text = $"{service} automatic shutdown is waiting: {string.Join("; ", reasons)}";
        if (_loggedAt is not { } logged || now - logged >= options.WarningInterval)
        {
            _loggedAt = now;
            log(text);
        }

        var ist = now.ToIst();
        if (ist.DateTime.TimeOfDay - options.EarliestShutdownIst.ToTimeSpan() < options.AlertDelay) return null;
        if (_alertedAt is { } alerted && now - alerted < options.AlertReminder) return null;
        _alertedAt = now;
        return $"NiftySignal {text}. The service stays running.";
    }

    /// <summary>Records the completion marker and requests the stop, once. False when the marker cannot be written: the service then stays running and tries again.</summary>
    public bool Complete(string detail)
    {
        if (Completed) return true;
        try
        {
            SessionMarkers.Write(options.MarkerDirectory, new SessionMarker(service, Today, clock.GetUtcNow(), BuildIdentity.Current().CommitSha, detail));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportBlocked([$"the completion marker cannot be written ({ex.GetType().Name})"]);
            return false;
        }

        Completed = true;
        log($"{service} session complete ({detail}): requesting a graceful stop.");
        requestStop();
        return true;
    }
}
