namespace NiftySignal.Tests.Trading.Research;

/// <summary>
/// The recorded-session harness cannot run without the user's database, so its wiring is guarded at the source level: a silently failed edit once left
/// <c>NSE_RUN_MODE=research</c> running the old CP5 comparison for 15 minutes. These checks fail if the research branch or its outputs disappear.
/// </summary>
public class HarnessWiringTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NiftySignal.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("repository root not found");
    }

    [Fact]
    public void TheHarness_RunsTheResearchMatrix_ForResearchMode_AndReturnsBeforeTheCp5Comparison()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "tools", "TradingRunDiff", "Program.cs"));

        var research = text.IndexOf("if (mode == \"research\")", StringComparison.Ordinal);
        var cp5 = text.IndexOf("RunDiff.Compare(Historical, Live", StringComparison.Ordinal);
        Assert.True(research > 0, "the research branch is missing");
        Assert.True(cp5 > research, "the research branch must come before the CP5 comparison");
        var branch = text[research..cp5];
        Assert.Contains("SessionRunner.Run(", branch, StringComparison.Ordinal);
        Assert.Contains("ResearchMatrix.Frozen()", branch, StringComparison.Ordinal);
        Assert.Contains("research-session-", branch, StringComparison.Ordinal);
        Assert.Contains("research-metrics-", branch, StringComparison.Ordinal);
        Assert.Contains("research-straddle-", branch, StringComparison.Ordinal);
        Assert.Contains("return 0;", branch, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHarness_RunsTheIndependentVerifier_ForVerifyMode_AndReportsMismatchesInTheExitCode()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "tools", "TradingRunDiff", "Program.cs"));

        var verify = text.IndexOf("if (mode == \"verify\")", StringComparison.Ordinal);
        var research = text.IndexOf("if (mode == \"research\")", StringComparison.Ordinal);
        Assert.True(verify > 0 && verify < research, "the verify branch is missing or misplaced");
        var branch = text[verify..research];
        Assert.Contains("IndependentVerifier.SampleBars(", branch, StringComparison.Ordinal);
        Assert.Contains("IndependentVerifier.Verify(", branch, StringComparison.Ordinal);
        Assert.Contains("verifyLines.Any(l => !l.Pass) ? 1 : 0", branch, StringComparison.Ordinal);
        Assert.Contains("NSE_RUN_MODE = 'verify'", File.ReadAllText(Path.Combine(Root(), "scripts", "research-verify.ps1")), StringComparison.Ordinal);
    }

    [Fact]
    public void TheHarness_RunsTheBaselineAndN2Together_ForPersistenceMode()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "tools", "TradingRunDiff", "Program.cs"));

        var persistence = text.IndexOf("if (mode == \"persistence\")", StringComparison.Ordinal);
        var verify = text.IndexOf("if (mode == \"verify\")", StringComparison.Ordinal);
        Assert.True(persistence > 0 && persistence < verify, "the persistence branch is missing or misplaced");
        var branch = text[persistence..verify];
        Assert.Contains("ResearchMatrix.PersistencePair()", branch, StringComparison.Ordinal);
        Assert.Contains("persistence-session-", branch, StringComparison.Ordinal);
        Assert.Contains("return 0;", branch, StringComparison.Ordinal);
        var script = File.ReadAllText(Path.Combine(Root(), "scripts", "persistence-run.ps1"));
        Assert.Contains("NSE_RUN_MODE = 'persistence'", script, StringComparison.Ordinal);
        Assert.Contains("Test-Path (Join-Path $resultDir \"persistence-session-$($job.Day).json\")", script, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRunScript_TreatsARunWithoutItsResultFileAsFailed()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "scripts", "research-run.ps1"));

        Assert.Contains("Test-Path (Join-Path $resultDir \"research-session-$($job.Day).json\")", text, StringComparison.Ordinal);
        Assert.Contains("$null = $p.Handle", text, StringComparison.Ordinal);
    }
}
