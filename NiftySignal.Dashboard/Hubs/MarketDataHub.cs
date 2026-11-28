using Microsoft.AspNetCore.SignalR;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Entities;

namespace NiftySignal.Dashboard.Hubs;

/// <summary>
/// The Host-to-Dashboard push channel (plan-adjacent decision, 2026-09-04): Host is the
/// only SignalR *client* here -- browsers never connect to this hub directly. Blazor
/// Server components already get pushed to the browser over the framework's own
/// connection the moment <see cref="LiveDataService"/> raises its update events, so this
/// hub's only job is "receive a tick from Host, hand it to LiveDataService, done." Ticks
/// no longer have to round-trip through Postgres and a poll timer to reach the Live Quote
/// panel.
/// </summary>
public sealed class MarketDataHub(LiveDataService liveData, AdaptiveObserverDataService adaptiveObserver, Npt1LiveQuotes npt1Quotes) : Hub
{
    public void PushTick(Tick tick)
    {
        liveData.ApplyPushedTick(tick);
        npt1Quotes.Apply(tick);                              // in-memory only: ticks of the options held by the NPT1 paper strategies feed the live bid P&L
    }

    /// <summary>
    /// Signal-only (2026-09-07, no payload) -- a paper trade changed (entry/partial-book/exit)
    /// on Host. Positions/closed trades previously only ever reached the Dashboard via the 5s
    /// poll; this just triggers that same DB read immediately instead of waiting up to 5s for
    /// the next tick. Trade events are single digits per day, so this never meaningfully adds
    /// load -- unlike ticks, there's no need to carry the row itself over the wire.
    /// </summary>
    public Task PushTradesChanged()
    {
        npt1Quotes.NotifyTradesChanged();                    // the paper page re-reads the durable open positions
        return liveData.RefreshTradesAsync();
    }

    /// <summary>Host's FlatTrade connectivity state, held in memory for the compact panel.</summary>
    public void PushFlatTradeConnectivity(
        NiftySignal.Domain.FlatTradeConnectivitySnapshot snapshot,
        [Microsoft.AspNetCore.Mvc.FromServices] FlatTradeConnectivityStore store) => store.ApplyHost(snapshot);

    /// <summary>
    /// Host calls this only after a completed adaptive-bar package commits. The payload is an
    /// invalidation key, not market state; Blazor reads the authoritative adaptive DB immediately.
    /// </summary>
    public void PushAdaptiveStateChanged(long sessionId, int barSeq) =>
        adaptiveObserver.NotifyStateChanged(sessionId, barSeq);
}
