using NiftySignal.AdaptiveObserver;
using NiftySignal.Host;

namespace NiftySignal.Tests.AdaptiveObserver;

public sealed class TickLatenessDiagnosticsTests
{
    static readonly DateTimeOffset T = new(2026, 11, 30, 8, 49, 0, TimeSpan.Zero);
    static ObserverRawTick Raw(long id) => new(id, T, T.AddMilliseconds(100), 1, 1, 1, 1, 1, 1, null);

    [Fact]
    public void ALateSpotTickIsReportedAtOnce_OtherLateTicksAreSummarised_AndTimelyTicksAreSilent()
    {
        var late = new LateTickDiagnostics(["CE"], "FUT");
        Assert.Null(late.Observe("SPOT", Raw(1), T.AddSeconds(2), T.AddSeconds(1), T));
        Assert.Null(late.Observe("SPOT", Raw(1), T, null, T));
        var spot = late.Observe("SPOT", Raw(7), T, T, T.AddSeconds(3));          // the same instant counts as late, as in the engine
        Assert.Contains("token SPOT, id 7", spot);
        Assert.Contains("behind by 0 ms", spot);
        Assert.Contains("2900 ms after receipt", spot);

        Assert.Null(late.Summary(T));
        Assert.Null(late.Observe("CE", Raw(8), T, T.AddMilliseconds(500), T));
        Assert.Null(late.Observe("FUT", Raw(9), T, T.AddMilliseconds(900), T));
        var summary = late.Summary(T);
        Assert.Contains("2 late future/option tick(s)", summary);
        Assert.Contains("worst 900 ms", summary);
        Assert.Null(late.Observe("CE", Raw(10), T, T.AddSeconds(1), T));
        Assert.Null(late.Summary(T + LateTickDiagnostics.Interval - TimeSpan.FromSeconds(1)));
        Assert.Contains("1 late", late.Summary(T + LateTickDiagnostics.Interval));
    }

    [Fact]
    public void SlowFlushesAreReportedAtMostOncePerInterval_WithTheWorstOne()
    {
        var ingestion = new TickIngestionDiagnostics();
        ingestion.Tick(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2));
        Assert.Null(ingestion.Flushed(10, T, T.AddSeconds(1), T.AddSeconds(1.2)));                  // within 1.5 s

        ingestion.Tick(TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(4));
        var first = ingestion.Flushed(20, T, T.AddSeconds(1.9), T.AddSeconds(2));
        Assert.Contains("1 late tick flush(es)", first);
        Assert.Contains("2000 ms after receipt (1900 ms before the write, 100 ms writing)", first);
        Assert.Contains("engine lock 900 ms", first);

        Assert.Null(ingestion.Flushed(5, T.AddSeconds(3), T.AddSeconds(4), T.AddSeconds(6)));
        Assert.Null(ingestion.Flushed(5, T.AddSeconds(7), T.AddSeconds(8), T.AddSeconds(9.6)));
        var later = ingestion.Flushed(1, T.AddSeconds(33), T.AddSeconds(33.1), T.AddSeconds(33.2));
        Assert.Contains("2 late tick flush(es)", later);
        Assert.Contains("3000 ms after receipt", later);
    }
}
