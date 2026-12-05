using ResearchDatasetExport;
using Xunit;

namespace NiftySignal.Tests.Research;

/// <summary>Offline coverage/parity report helpers over hand-built dataset files (no market data, no replay).</summary>
public sealed class CoverageMatrixTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "cov-matrix-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public void Classes_AreMeasuredCounts_NotThresholds()
    {
        Assert.Equal("unavailable", CoverageMatrix.Class(0, 10));
        Assert.Equal("unavailable", CoverageMatrix.Class(0, 0));
        Assert.Equal("partial", CoverageMatrix.Class(9, 10));
        Assert.Equal("complete", CoverageMatrix.Class(10, 10));
        Assert.Equal(["DTE0", "DTE1", "DTE2+", "DTE2+"], new[] { 0, 1, 2, 5 }.Select(CoverageMatrix.Bucket));
    }

    [Fact]
    public void Matrix_CountsEligibleWindowsByDteBucket_AndIgnoresIneligibleOnes()
    {
        var day = Directory.CreateDirectory(Path.Combine(_root, "days", "2026-09-22")).FullName;
        File.WriteAllText(Path.Combine(day, "nifty_2026-09-22_session_metadata_v3.json"),
            """{"measured_coverage":{"completed_bars":3,"zero_duration_bars":1,"max_gap_from_previous_bar_s":4.5,"eligible_windows_by_size":{"1":2,"3":0,"5":0,"10":0,"20":0},"futures_bars_with_valid_depth5_events":3,"option_contract_bars_with_valid_depth5_events":5,"option_contract_bar_rows":10,"rows_with_greek_delta_change":0,"recorded_ticks_fed":1}}""");
        File.WriteAllText(Path.Combine(day, "nifty_2026-09-22_rolling_windows_v3.csv"),
            "bar_seq,window_bars,window_eligible,dte_calendar_days\n1,1,true,0\n2,1,true,0\n3,1,false,0\n3,3,true,2\n");
        var row = Assert.Single(CoverageMatrix.Collect(_root));
        Assert.Equal("complete", row.FuturesDepth);
        Assert.Equal("partial", row.OptionDepth);
        Assert.Equal("unavailable", row.Greeks);                      // measured zero rows: unavailable, not "zero value"
        Assert.Equal(2, row.EligibleByBucket["DTE0|N1"]);
        Assert.Equal(1, row.EligibleByBucket["DTE2+|N3"]);
        Assert.Contains("RECONSTRUCTED", row.Basis);
        Assert.Contains("reconstructed by replay", row.Source);
        Assert.Contains("DTE0", CoverageMatrix.Markdown([row]));
    }

    [Fact]
    public void L5Parity_ReportsEqualDifferentAndEmptyCells_WithoutResolvingThem()
    {
        var day = Directory.CreateDirectory(Path.Combine(_root, "days", "2026-12-01")).FullName;
        var audit = Directory.CreateDirectory(Path.Combine(_root, "audit")).FullName;
        File.WriteAllText(Path.Combine(day, "nifty_2026-12-01_futures_depth5_bars.csv"),
            "bar_seq,ofi5_net,ofi5_gross,ofi5_transitions,microdev5_event_sum,tob5_event_sum,bid_notional_event_sum,ask_notional_event_sum,depth_valid_events,microdev5_valid_events,snapshot_events,invalid_snapshots,feed_gap_events\n" +
            "1,-1365,1365,1,-5.5,-0.98,100,200,1,1,2,0,0\n2,,,0,,,,,0,0,1,0,0\n");
        File.WriteAllText(Path.Combine(audit, "adaptive_futures_depth5_bars.csv"),
            "SessionId,BarSeq,Ofi5,GrossOfi5,Ofi5Transitions,MicroDev5EventSum,Tob5EventSum,BidNotionalEventSum,AskNotionalEventSum,ValidDepthEvents,ValidMicroDev5Events,SnapshotEvents,InvalidSnapshots,FeedGapEvents\n" +
            "70,1,-1365,1365,1,-5.6,-0.98,100,200,1,1,2,0,0\n70,2,,,0,,,,,0,0,1,0,0\n71,1,9,9,9,9,9,9,9,9,9,9,9,9\n");
        File.WriteAllText(Path.Combine(audit, "manifest_futures_depth5.csv"), "TradeDate,SessionId\n2026-11-30,69\n2026-12-01,70\n");
        var report = CoverageMatrix.CompareFuturesDepth5(_root, audit, "2026-12-01");
        Assert.Contains("matched by bar_seq: 2", report);
        Assert.Contains("| microdev5_event_sum = MicroDev5EventSum | 0 | 1 | 1 | 0 |", report);
        Assert.Contains("| ofi5_net = Ofi5 | 1 | 0 | 1 | 0 |", report);
    }

    [Fact]
    public async Task Export_RefusesARawRootThatHoldsAnUnauthorizedFrozenDate_BeforeOpeningAnything()
    {
        var manifest = Path.Combine(Path.GetTempPath(), "research-manifest-cov-test-" + Environment.ProcessId + ".json");
        File.WriteAllText(manifest, SessionRegistryTests.Manifest("2026-09-22"));
        Environment.SetEnvironmentVariable(ResearchSessionRegistry.EnvVar, manifest);
        var raw = Path.Combine(_root, "raw");
        foreach (var d in new[] { "2026-09-22", "2026-10-05" })
        {
            Directory.CreateDirectory(Path.Combine(raw, d));
            File.WriteAllText(Path.Combine(raw, d, "manifest.json"), "{}");
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ExportRun.RunAsync(Path.Combine(_root, "out"), raw, null, true, null, "test"));
        Assert.Contains("2026-10-05", ex.Message);
        Assert.Contains("nothing was opened", ex.Message);
    }

    [Fact]
    public void WindowEligibility_PropagatesEveryContaminationKind_InAFixedOrder_AndNeverBridges()
    {
        Assert.Null(RollingWindows.Reason(true, 0, 0, 0, 0));
        Assert.Contains("not complete", RollingWindows.Reason(false, 0, 0, 0, 0));
        Assert.Contains("not valid", RollingWindows.Reason(true, 1, 1, 1, 1));
        Assert.Contains("zero-duration", RollingWindows.Reason(true, 0, 2, 1, 1));
        Assert.Contains("09:30", RollingWindows.Reason(true, 0, 0, 3, 1));
        Assert.Contains("feed gap", RollingWindows.Reason(true, 0, 0, 0, 1));
    }
}
