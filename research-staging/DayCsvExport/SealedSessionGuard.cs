using System.Globalization;

namespace DayCsvExport;

/// <summary>
/// The bar-scale experiment is restricted to development sessions. Any session after <see cref="CutoffDate"/> is sealed out-of-sample data and is refused
/// (before its dataset is opened) unless the explicit environment variable <see cref="EnvVar"/> is set.
/// </summary>
public static class SealedSessionGuard
{
    public const string CutoffDate = "2026-10-01";

    public const string EnvVar = "NSE_ALLOW_SEALED_SESSIONS";

    private static readonly DateOnly Cutoff = DateOnly.ParseExact(CutoffDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static bool IsSealed(DateOnly date) => date > Cutoff;

    public static void Require(DateOnly date, Func<string, string?> env)
    {
        if (IsSealed(date) && string.IsNullOrEmpty(env(EnvVar)))
        {
            throw new InvalidOperationException($"{date:yyyy-MM-dd} is after {CutoffDate}: sealed out-of-sample session, refused (nothing was opened). Set {EnvVar} only with an explicit decision to unseal.");
        }
    }

    /// <summary>The volume-history file must not carry sealed sessions either, otherwise this run would read them.</summary>
    public static void RequireHistory(IEnumerable<DateOnly> historyDates, Func<string, string?> env)
    {
        if (historyDates.Any(IsSealed) && string.IsNullOrEmpty(env(EnvVar)))
        {
            throw new InvalidOperationException($"The volume history contains sessions after {CutoffDate} (sealed): use a development-only history file. Refused.");
        }
    }
}
