using System.Text.Json.Nodes;
using NiftySignal.PaperEngineV2.Core.Config;
using NiftySignal.PaperEngineV2.Core.Evaluation;
using NiftySignal.PaperEngineV2.Execution;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>Decisions A3 / A4 / A7: the strategy set the execution service loads.</summary>
public class ExecutionServiceStrategyTests
{
    static readonly string[] Enabled = ["TOTAL_ACTIVITY_5_10", "TOTAL_ACTIVITY_5_10_AVG5", "TOTAL_VOTE_5_OF_6", "TOTAL_VOTE_5_OF_6_AVG5"];

    // the four strategies added by the 2026-12-05 improvement plan (Item 5)
    static readonly string[] Added = ["FUT_OPT_VOTE_7_OF_9", "FUT_OPT_VOTE_7_OF_9_AVG5", "FUT_DEPTH_L5_5_10", "FUT_DEPTH_L5_5_10_AVG5"];

    static readonly string[] AllEnabled = new[] { "PRICE_FLOW_DELTA_5_10", "PRICE_FLOW_DELTA_5_10_AVG5" }.Concat(Enabled).Concat(Added).Order(StringComparer.Ordinal).ToArray();

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        // the repository folder, not the copy of the shipped execution-service files in the test output
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "NiftySignal.slnx"))) d = d.Parent;
        return Path.Combine(d!.FullName, "paper-engine-v2-strategies");
    }

    static string Json(string id, string set = "execution-service") => File.ReadAllText(Path.Combine(Root(), set, id + ".json"));

    static StrategyConfig Load(string id)
    {
        var r = StrategyConfigParser.Parse(Json(id));
        Assert.True(r.IsValid, id + ": " + string.Join("; ", r.Errors));
        return r.Config!;
    }

    static StrategyConfig[] All() => Directory.GetFiles(Path.Combine(Root(), "execution-service"), "*.json").Select(f => Load(Path.GetFileNameWithoutExtension(f))).ToArray();

    [Fact]
    public void ExactlyTenStrategiesAreEnabled_AndTheFourOfSixVoteIsPreservedButDisabled()
    {
        var all = All();
        Assert.Equal(AllEnabled, all.Where(c => c.Enabled).Select(c => c.Identity.StrategyId).Order(StringComparer.Ordinal));
        Assert.False(all.Single(c => c.Identity.StrategyId == "TOTAL_VOTE_4_OF_6").Enabled);
        var engine = new PaperEngine(all.Select(CompiledStrategy.Compile), ExecFixtures.Options());
        Assert.Empty(engine.ActivationFailures);
        Assert.Equal(AllEnabled, engine.Runtimes.Select(r => r.StrategyId));
    }

    [Fact]
    public void ImmediateAndAvg5Variants_DifferOnlyInIdentityAndEntryTiming()
    {
        foreach (var id in new[] { "TOTAL_ACTIVITY_5_10", "TOTAL_VOTE_5_OF_6", "FUT_OPT_VOTE_7_OF_9", "FUT_DEPTH_L5_5_10" })
        {
            var a = JsonNode.Parse(Json(id))!.AsObject();
            var b = JsonNode.Parse(Json(id + "_AVG5"))!.AsObject();
            Assert.Equal(EntryTiming.Immediate, Load(id).Timing);
            Assert.Equal(EntryTiming.Avg5Pullback, Load(id + "_AVG5").Timing);
            Assert.Null(Load(id).Avg5Parent);
            Assert.Equal(id, Load(id + "_AVG5").Avg5Parent);                 // Item 2: the AVG5 variant is bound to the active trade of its original
            foreach (var o in new[] { a, b }) { o.Remove("strategyId"); o.Remove("version"); o.Remove("entryTiming"); o.Remove("avg5Parent"); }
            Assert.Equal(a.ToJsonString(), b.ToJsonString());
        }
    }

    [Fact]
    public void EveryEnabledStrategy_KeepsTheSignalDefinition_AndCarriesTheApprovedRules()
    {
        foreach (var id in AllEnabled.Where(i => !i.StartsWith("PRICE_FLOW", StringComparison.Ordinal)))
        {
            var c = Load(id);
            // TOTAL_VOTE_5_OF_6 (Item 3) and the strategies added by Item 5 have new entry definitions: they have no next-0920 source to equal
            if (!id.StartsWith("TOTAL_VOTE_5_OF_6", StringComparison.Ordinal) && !Added.Contains(id))
            {
                var source = JsonNode.Parse(Json(id.Replace("_AVG5", "", StringComparison.Ordinal), "next-0920"))!;
                Assert.Equal(source["entry"]!.ToJsonString(), JsonNode.Parse(Json(id))!["entry"]!.ToJsonString());
            }
            Assert.Equal(20, c.Filters.MinCompletedBars);
            Assert.Equal(OnOppositeEntrySignal.ExitThenEnterOpposite, c.OnOppositeEntrySignal);
            Assert.Equal((2, 50_000d, 10_000d, 20, 1), (c.Lots, c.VirtualCapital, c.Risk.MaxDailyLoss, c.Risk.MaxDailyTrades, c.MaxConcurrent));
            Assert.Equal((100d, 150d), (c.Premium.Min, c.Premium.Max));
            Assert.Equal((0.02, 2000, 60_000), (c.Execution.MaxSpreadFraction!.Value, c.Execution.MaxQuoteAgeMs, c.Execution.EntryOrderLifetimeMs));
            var p = c.PartialProfit!;
            Assert.Equal((50d, 16d), (p.ExitQuantityPercent, p.VixThreshold));
            var matrix = p.Targets.SelectMany(t => t.Dte.Select(d => (d, t.BelowVixPercent, t.AtOrAboveVixPercent))).OrderByDescending(x => x.d).ToArray();
            Assert.Equal([(6, 20d, 25d), (5, 20d, 25d), (4, 25d, 30d), (3, 25d, 30d), (2, 25d, 30d), (1, 30d, 40d), (0, 40d, 50d)], matrix);
        }
    }
}
