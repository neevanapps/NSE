namespace NiftySignal.MarketState;

/// <summary>
/// Decides whether a first evaluation was genuinely observed live. The service is "continuous" from the start of an unbroken chain of successful cycles with a healthy journal. A bar published BEFORE the chain
/// began (startup or restart reconciliation, a failed cycle, a persistence outage, a backfill) is recovered whatever its age; a bar published after it is live-eligible. Age is only a supplementary engine check.
/// Rules (the same text is in the report):
///  1. First cycle after a process start or session (re)initialisation starts a chain; bars published earlier: recovered / startup_reconciliation.
///  2. A cycle that throws, or a journal that fails or is full, breaks the chain (reasons service_outage / persistence_outage); the next successful cycle starts a new chain; bars published in between: recovered.
///  3. Within a chain, a bar's first evaluation is observed_live. A later change to it is a corrected revision (origin corrected, root origin preserved).
///  4. A record that already exists (journal or memory) is never re-labelled; repeated recovery re-evaluations are duplicates (no new line) or corrections.
/// </summary>
public sealed class ObservationContinuity(string initialReason = RecoveryReason.StartupReconciliation)
{
    private DateTimeOffset? _chainStart;
    private string _reason = initialReason;
    public DateTimeOffset? ChainStart => _chainStart;
    public string BreakReason => _reason;

    public void BeginCycle(DateTimeOffset now) => _chainStart ??= now;

    public void Break(string reason) { _chainStart = null; _reason = reason; }

    public ObservationContext ContextFor(DateTimeOffset publishedAt, DateTimeOffset scorableSince) =>
        _chainStart is { } c && publishedAt >= c ? new ObservationContext(true, null, scorableSince) : new ObservationContext(false, _reason, scorableSince);
}
