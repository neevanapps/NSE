using NiftySignal.MarketState;

namespace NiftySignal.Dashboard.Services.MarketState;

public enum MarketStateMode { Disabled, NoSession, Running, Fixture }

/// <summary>Immutable snapshot for the page: a pointer swap, never mutated after publication.</summary>
public sealed record MarketStateView(
    MarketStateMode Mode, string? SessionDate, EngineHealth? Health, PersistenceHealth? Persistence, IReadOnlyList<ShadowRecord> Records,
    string? Message, string? DataSource, DateTimeOffset UpdatedAtUtc, long Evaluations, long Revisions, long DuplicatesIgnored,
    IReadOnlyList<ShadowRecord>? OriginalRevisions = null)
{
    /// <summary>Revision-0 records of every key that has a later revision (for the original-versus-latest view).</summary>
    public IReadOnlyList<ShadowRecord> Originals { get; init; } = OriginalRevisions ?? [];
    public static MarketStateView Disabled { get; } = new(MarketStateMode.Disabled, null, null, null, [], "Market State is disabled (MarketState:Enabled=false).", null, DateTimeOffset.MinValue, 0, 0, 0);
}

/// <summary>Latest view of the Market State service. The UI reads this; it never calls the service, never blocks it and never touches a database.</summary>
public sealed class MarketStateStore
{
    private volatile MarketStateView _view = MarketStateView.Disabled;
    public MarketStateView View => _view;
    public event Action? Updated;
    public void Publish(MarketStateView v) { _view = v; Updated?.Invoke(); }
}
