using System.Globalization;

namespace ResearchDatasetExport;

/// <summary>
/// Fail-closed protection of sealed out-of-sample sessions. The dates that are sealed are a research-governance decision and are NOT committed: they are listed
/// (one yyyy-MM-dd per line, '#' comments allowed, an empty file means none) in the file named by <see cref="EnvVar"/>. When the variable is not set, or the file is
/// missing or unreadable, every date enumeration and export refuses to run, so that a forgotten configuration can never expose a sealed session.
/// Sealed dates are removed from enumerations and refused by name; the check runs before any tick of a date is read or frozen.
/// </summary>
public static class SealedDates
{
    public const string EnvVar = "NSE_SEALED_DATES_FILE";

    public static HashSet<DateOnly> Load(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var path = env(EnvVar);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"{EnvVar} is not set: the list of sealed out-of-sample dates is required (an empty file means none). Refused; nothing was opened.");
        }

        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"{EnvVar} points to a file that does not exist. Refused; nothing was opened.");
        }

        var dates = new HashSet<DateOnly>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            dates.Add(DateOnly.ParseExact(line, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        return dates;
    }

    /// <summary>Removes the sealed dates and refuses a requested date that is sealed.</summary>
    public static List<DateOnly> Allowed(IEnumerable<DateOnly> days, ISet<DateOnly> sealedDates, ISet<DateOnly>? requested = null)
    {
        if (requested is not null && requested.FirstOrDefault(sealedDates.Contains) is { } hit && sealedDates.Contains(hit))
        {
            throw new InvalidOperationException($"{hit:yyyy-MM-dd} is a sealed out-of-sample session: refused.");
        }

        return days.Where(d => !sealedDates.Contains(d)).ToList();
    }
}
