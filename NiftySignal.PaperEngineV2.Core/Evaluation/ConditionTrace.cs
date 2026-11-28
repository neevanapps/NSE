using System.Globalization;
using NiftySignal.PaperEngineV2.Core.Conditions;
using NiftySignal.PaperEngineV2.Core.Config;
using NiftySignal.PaperEngineV2.Core.Metrics;

namespace NiftySignal.PaperEngineV2.Core.Evaluation;

/// <summary>
/// The entry conditions of a strategy as text, with the metric values they read and each node's result, for the decision log. DIAGNOSIS ONLY: it re-reads the frame with the same compiled nodes
/// (<see cref="CompiledStrategy"/>) and nothing it returns is used by any decision.
/// </summary>
public static class ConditionTrace
{
    public static string Entry(StrategyConfig config, in EvaluationContext context)
    {
        var call = config.BuyCall is { } c ? $"buyCall: {Node(c, context)}" : "buyCall: not configured";
        var put = config.BuyPut is { } p ? $"buyPut: {Node(p, context)}" : "buyPut: not configured";
        var vix = config.Filters.RequireFreshVix ? " | requires fresh VIX" : "";
        return $"{call} | {put}{vix}";
    }

    static string Node(ConditionSpec spec, in EvaluationContext context)
    {
        var result = CompiledStrategy.Build(spec).Evaluate(context);
        switch (spec)
        {
            case GroupSpec g:
                return $"{(g.IsAnd ? "all" : "any")}[{Items(g.Items, context)}]={result}";
            case AtLeastSpec a:
                return $"atLeast {a.Min} of {a.Items.Count}[{Items(a.Items, context)}]={result}";
            case ThresholdSpec t:
                return $"{Value(t.Metric, t.Window, context)} {t.Cmp} {Number(t.A)}{(t.Cmp == Comparison.Between ? ".." + Number(t.B) : "")}={result}";
            case MetricPairSpec m:
                return $"{Value(m.MetricA, m.WindowA, context)} {m.Cmp} {Value(m.MetricB, m.WindowB, context)}={result}";
            case CrossSpec x:
                return $"{Value(x.Metric, x.Window, context)} {x.Direction} {(x.LevelMetric is { } l ? Value(l, x.LevelWindow, context) : Number(x.ConstantLevel ?? 0d))}={result}";
            default:
                return $"{spec.GetType().Name}={result}";
        }
    }

    static string Items(IReadOnlyList<ConditionSpec> items, in EvaluationContext context)
    {
        var parts = new string[items.Count];
        for (var i = 0; i < items.Count; i++) parts[i] = Node(items[i], context);
        return string.Join("; ", parts);
    }

    static string Value(MetricSpec metric, SummaryWindowId window, in EvaluationContext context) =>
        $"{metric.Id}[{window}]={(context.Current.TryRead(metric.Handle, window, out var v) ? Number(v) : "unavailable")}";

    static string Number(double v) => v.ToString("G6", CultureInfo.InvariantCulture);
}
