namespace NiftySignal.Dashboard.Services;

/// <summary>
/// "Now" as the live Dashboard pages see it. Normal operation never registers this service: every consumer then falls back to <see cref="Live"/>, which is the system clock.
/// Only the historical replay mode (<see cref="ReplayMode"/>) registers a different one. Cookie, antiforgery and other framework clocks are never affected.
/// </summary>
public class DashboardClock
{
    public static readonly DashboardClock Live = new();

    protected DashboardClock() { }

    public virtual DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public virtual bool IsReplay => false;

    public DateOnly TodayIst => DateOnly.FromDateTime(UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);

    public static DashboardClock From(IServiceProvider services) => services.GetService(typeof(DashboardClock)) as DashboardClock ?? Live;
}
