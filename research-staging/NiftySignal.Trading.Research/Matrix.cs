using NiftySignal.Trading.Core.Entry;
using NiftySignal.Trading.Core.Exits;
using NiftySignal.Trading.Core.Variants;

namespace NiftySignal.Trading.Research;

/// <summary>One cell of the frozen experiment matrix: a metric, a reference form and a directional interpretation.</summary>
public sealed record ResearchVariant(ResearchMetric Metric, ReferenceMode Reference, Interpretation Interpretation, int Persistence = 1)
{
    /// <summary>Persistence 1 is the frozen standalone variant (id unchanged); N &gt; 1 appends ".pN" (exploratory persistence experiment).</summary>
    public string Id => $"{Short(Metric)}.{Reference.ToString().ToLowerInvariant()}.{(Interpretation == Interpretation.Continuation ? "cont" : "rev")}{(Persistence > 1 ? $".p{Persistence}" : string.Empty)}";

    public static string Short(ResearchMetric metric) => metric switch
    {
        ResearchMetric.DirectionalResidualPct => "dirres",
        ResearchMetric.StraddleResidualPct => "strres",
        ResearchMetric.FuturesRollingStrictRatio => "futstrict",
        ResearchMetric.RelativeRollingStrictRatio => "relstrict",
        ResearchMetric.FuturesRollingReturnBps => "futret",
        _ => throw new ArgumentOutOfRangeException(nameof(metric)),
    };

    /// <summary>The variant as the engine sees it: immediate entry, 650 units (the default fixed sizing), every optional exit disabled, and an opposite-side opportunity waits for the slot instead of being rejected.</summary>
    public VariantSpec ToSpec()
        => new()
        {
            VariantId = Id,
            StrategyId = Id,
            EntryCondition = new ImmediateEntrySpec(),
            Exit = new ExitSpec(),
            OnCapacityBlocked = CapacityBlockedPolicy.Wait,
        };
}

public static class ResearchMatrix
{
    /// <summary>Metrics that can be traded standalone (they carry a direction). The straddle residual does not: it is observational only until a directional gate is defined.</summary>
    public static readonly IReadOnlyList<ResearchMetric> TradedMetrics = new[]
    {
        ResearchMetric.DirectionalResidualPct,
        ResearchMetric.FuturesRollingStrictRatio,
        ResearchMetric.RelativeRollingStrictRatio,
        ResearchMetric.FuturesRollingReturnBps,
    };

    /// <summary>The exploratory persistence pair: the baseline (N=1) and N=2 of futures strict ratio, Prev15 reference, continuation. Nothing else.</summary>
    public static IReadOnlyList<ResearchVariant> PersistencePair()
        => new[]
        {
            new ResearchVariant(ResearchMetric.FuturesRollingStrictRatio, ReferenceMode.Prev15, Interpretation.Continuation),
            new ResearchVariant(ResearchMetric.FuturesRollingStrictRatio, ReferenceMode.Prev15, Interpretation.Continuation, 2),
        };

    /// <summary>The frozen standalone matrix: 4 traded metrics x 4 reference forms x 2 interpretations = 32 variants, all recorded whatever their result.</summary>
    public static IReadOnlyList<ResearchVariant> Frozen()
        => (from metric in TradedMetrics
            from reference in Enum.GetValues<ReferenceMode>()
            from interpretation in Enum.GetValues<Interpretation>()
            select new ResearchVariant(metric, reference, interpretation)).ToList();
}
