using NiftySignal.Host;

namespace NiftySignal.Tests.AdaptiveObserver;

public sealed class PollStageDiagnosticsTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    static string? Poll(PollStageDiagnostics stages, DateTimeOffset now, TimeSpan? oldestRow = null)
    {
        stages.Begin();
        using (PollStageDiagnostics.Time("read")) { }
        using (PollStageDiagnostics.Time("engine")) { }
        using (PollStageDiagnostics.Time("engine")) { }
        if (oldestRow is { } age) stages.RowsRead(7, age);
        return stages.End(now, 42, 311, Now);
    }

    [Fact]
    public void An_ordinary_poll_logs_nothing()
    {
        var stages = new PollStageDiagnostics();
        Assert.Null(Poll(stages, Now));
        Assert.Null(Poll(stages, Now.AddSeconds(1), TimeSpan.FromSeconds(2.5)));
    }

    [Fact]
    public void A_late_row_logs_the_session_bar_watermark_and_stages()
    {
        var line = Poll(new PollStageDiagnostics(), Now, TimeSpan.FromSeconds(4));

        Assert.NotNull(line);
        Assert.Contains("session 42, last bar 311, processed through 2026-11-30T08:00:00", line);
        Assert.Contains("7 row(s) read, oldest received 4000 ms before the read", line);
        Assert.Contains("read=", line);
        Assert.Contains("engine=", line);
        Assert.Contains("ms/2(", line);
    }

    [Fact]
    public void Slow_polls_are_logged_at_most_once_per_interval_and_the_rest_are_counted()
    {
        var stages = new PollStageDiagnostics();
        var late = TimeSpan.FromSeconds(4);

        Assert.NotNull(Poll(stages, Now, late));
        Assert.Null(Poll(stages, Now.AddSeconds(1), late));
        Assert.Null(Poll(stages, Now.AddSeconds(9), late));
        var next = Poll(stages, Now + PollStageDiagnostics.Interval, late);

        Assert.Contains("2 earlier slow poll(s) not logged", next);
    }

    [Fact]
    public void Timing_outside_a_poll_is_ignored()
    {
        var stages = new PollStageDiagnostics();
        Assert.NotNull(Poll(stages, Now, TimeSpan.FromSeconds(4)));
        using (PollStageDiagnostics.Time("checkpoint")) { }

        stages.Begin();
        var line = stages.End(Now.AddMinutes(1), 42, 311, Now);

        Assert.Null(line);
    }
}
