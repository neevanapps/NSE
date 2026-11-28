using NiftySignal.MarketSummary;

namespace NiftySignal.Dashboard.Services;

/// <summary>
/// Writes one structured log entry when a depth cell of the summary grids becomes unavailable, when the set of excluded contracts or causes behind it changes, and when it becomes available again.
/// Not repeated while nothing material changes (bar numbers and event counts alone are not material). Only the newest completed bar seen for a session drives the log, so opening a historical view writes
/// nothing; its reasons are in the cell tooltips. Diagnosis only: it never changes a value.
/// </summary>
public sealed class DepthDiagnosticsLog(ILogger logger)
{
    readonly object _gate = new();
    readonly Dictionary<(string Grid, string Window, DepthFamily Family), string> _state = [];
    long _session;
    int _bar;

    public void Observe(long sessionId, MarketSummaryView view, IReadOnlyDictionary<int, DateTimeOffset> startOf, IReadOnlyDictionary<int, DateTimeOffset> endOf)
    {
        lock (_gate)
        {
            if (sessionId < _session || (sessionId == _session && view.EndBarSeq < _bar)) return;
            if (sessionId != _session) { _state.Clear(); _session = sessionId; }
            _bar = view.EndBarSeq;

            foreach (var w in view.FuturesDepth ?? [])
                foreach (var family in Enum.GetValues<DepthFamily>())
                    Change(("futures", w.Window.Name, family), w.FromBar, w.ToBar, w.Unavailable(family), w.Issues?.Where(x => x.Family == family).ToList() ?? [], "future", startOf, endOf);

            foreach (var (grid, windows, basket) in new[]
                     {
                         ("total-itm-shifted", view.LowerDepth, view.LowerBasket),
                         ("total-atm", view.TotalDepth, view.Basket),
                         ("total-otm-shifted", view.UpperDepth, view.UpperBasket),
                     })
            {
                var tokens = basket is null ? "" : string.Join(",", basket.Contracts.Select(c => $"{(c.IsCall ? "CE" : "PE")}{c.Strike:0.##}={c.Token ?? "unresolved"}"));
                foreach (var w in windows ?? [])
                    foreach (var family in Enum.GetValues<DepthFamily>())
                    {
                        var issues = w.IssuesOf(family);
                        var contributing = $"CE {w.Expected / 2 - issues.Count(x => x.IsCall)}/{w.Expected / 2} PE {w.Expected / 2 - issues.Count(x => !x.IsCall)}/{w.Expected / 2}";
                        Change((grid, w.Window.Name, family), w.FromBar, w.ToBar, w.Unavailable(family), issues, $"{contributing}; basket {tokens}", startOf, endOf);
                    }
            }
        }
    }

    void Change((string Grid, string Window, DepthFamily Family) key, int? fromBar, int toBar, string? reason, IReadOnlyList<DepthContractIssue> issues, string contracts,
        IReadOnlyDictionary<int, DateTimeOffset> startOf, IReadOnlyDictionary<int, DateTimeOffset> endOf)
    {
        // Insufficient history is the expected state at the start of every session: shown in the tooltip, not logged.
        var unavailable = reason is not null && fromBar is not null;
        var signature = unavailable
            ? string.Join(";", issues.Select(x => $"{x.Token}:{string.Join(",", x.Causes.Select(c => c.Cause).Order(StringComparer.Ordinal))}").Order(StringComparer.Ordinal))
            : "";
        var had = _state.TryGetValue(key, out var previous);
        if (unavailable)
        {
            if (had && previous == signature) return;
            _state[key] = signature;
            logger.LogWarning(
                "Depth cell unavailable ({Change}): session={SessionId}, bar={BarSeq}, grid={Grid}, window={Window}, family={Family}, bars={FromBar}-{ToBar}, rawTicksFromUtc={FromUtc:O}, rawTicksToUtc={ToUtc:O}, contracts=[{Contracts}], reason={Reason}",
                had ? "changed" : "appeared", _session, toBar, key.Grid, key.Window, key.Family, fromBar, toBar,
                startOf.TryGetValue(fromBar!.Value, out var s) ? s : (DateTimeOffset?)null, endOf.TryGetValue(toBar, out var e) ? e : (DateTimeOffset?)null, contracts, reason);
        }
        else if (had && reason is null)
        {
            _state.Remove(key);
            logger.LogInformation("Depth cell available again: session={SessionId}, bar={BarSeq}, grid={Grid}, window={Window}, family={Family}", _session, toBar, key.Grid, key.Window, key.Family);
        }
    }
}
