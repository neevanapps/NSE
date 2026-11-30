using Microsoft.EntityFrameworkCore;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Enums;
using NiftySignal.Persistence;

namespace NiftySignal.Host;

/// <summary>
/// Persists watch-only Weak2 observations and retrospectively finalizes their hypothetical H5
/// execution using the exact historical simulation policy. No method in this service places,
/// routes, modifies or cancels an order.
/// </summary>
public sealed class AdaptiveWeak2ObservationService(ILogger<AdaptiveWeak2ObservationService> logger)
{
    const double PremiumMin = 100d;
    const double PremiumMax = 150d;
    const double PremiumTarget = 125d;
    public const string SelectionPolicyV1 = "first-post-trigger-ask-100-150-nearest-125-strike-ascending-v1";

    sealed record QuotePoint(DateTimeOffset AvailableAt, long Id, double Bid, double Ask, double Last, long? Oi);
    sealed record EntryCandidate(ObserverOptionInstrument Instrument, QuotePoint Quote);

    public async Task ProcessPackageAsync(
        NiftySignalDbContext source,
        AdaptiveObserverDbContext observer,
        AdaptiveObserverSessionContext context,
        AdaptiveCompletedBarPackage package,
        CancellationToken ct,
        Func<CancellationToken, Task>? progress = null)
    {
        if (package.IsActionableWeak2)
        {
            await EnsureObservationAsync(observer, context, package, ct);
        }

        var due = await observer.Weak2Observations
            .Where(x => x.SessionId == context.Session.Id
                && x.Status == AdaptiveObservationStatus.PendingH5
                && x.H5TargetBarSeq <= package.FutureBar.BarSeq)
            .OrderBy(x => x.TriggerBarSeq)
            .ToListAsync(ct);

        foreach (var observation in due)
        {
            await TryFinalizeAsync(source, observer, context, observation, package.FutureBar.BarSeq, ct, progress: progress);
        }
    }

    /// <summary>
    /// Keeps the tick cache close to the head of the source between observations, so that a finalization after a long quiet gap does not have to read the whole gap at once. Reads at most one batch per call and
    /// releases what no pending or future observation can ask about. It only loads rows that a finalization would load later: results do not depend on it. Returns false while more rows are waiting.
    /// </summary>
    public async Task<bool> AdvanceAsync(NiftySignalDbContext source, AdaptiveObserverDbContext observer,
        AdaptiveObserverSessionContext context, CancellationToken ct)
    {
        var bars = observer.FutureBars.AsNoTracking().Where(x => x.SessionId == context.Session.Id);
        if (await bars.Select(x => (int?)x.BarSeq).MaxAsync(ct) is not { } lastBarSeq) return true;
        // The same floor as a finalization: the oldest base of a pending observation, or of one that could still trigger (its base is two bars before the trigger).
        var oldestPending = await observer.Weak2Observations.AsNoTracking()
            .Where(x => x.SessionId == context.Session.Id && x.Status == AdaptiveObservationStatus.PendingH5)
            .Select(x => (int?)x.StrongBaseBarSeq).MinAsync(ct);
        var floorSeq = Math.Max(1, lastBarSeq - 2);
        if (oldestPending is { } pending && pending < floorSeq) floorSeq = pending;
        var floor = await bars.Where(x => x.BarSeq >= floorSeq).OrderBy(x => x.BarSeq).Select(x => x.EndAvailableAtUtc).FirstAsync(ct);
        Position(context, floor);
        return await LoadBatchAsync(source, context, Tokens(context), _cachedFloor, ct);
    }

    public async Task FinalizeSessionAsync(
        NiftySignalDbContext source,
        AdaptiveObserverDbContext observer,
        AdaptiveObserverSessionContext context,
        CancellationToken ct)
    {
        var pending = await observer.Weak2Observations
            .Where(x => x.SessionId == context.Session.Id && x.Status == AdaptiveObservationStatus.PendingH5)
            .OrderBy(x => x.TriggerBarSeq)
            .ToListAsync(ct);

        var lastBarSeq = await observer.FutureBars.AsNoTracking()
            .Where(x => x.SessionId == context.Session.Id)
            .Select(x => (int?)x.BarSeq)
            .MaxAsync(ct) ?? 0;

        foreach (var observation in pending)
        {
            if (observation.H5TargetBarSeq <= lastBarSeq)
            {
                await TryFinalizeAsync(source, observer, context, observation, lastBarSeq, ct, sessionClosing: true);
            }

            if (observation.Status == AdaptiveObservationStatus.PendingH5)
            {
                MarkUnavailable(
                    observation,
                    observation.H5TargetBarSeq > lastBarSeq
                        ? "H5 did not complete before session close."
                        : "No executable H5 option exit was available before session close.");
            }
        }

        if (pending.Count > 0)
        {
            await observer.SaveChangesAsync(ct);
        }
    }

    // Audit finding F67: completed execution projections must be verified, not skipped, on restart.
    public async Task VerifyCompletedAsync(NiftySignalDbContext source, AdaptiveObserverDbContext observer,
        AdaptiveObserverSessionContext context, CancellationToken ct, Func<CancellationToken, Task>? progress = null)
    {
        var completed = await observer.Weak2Observations.AsNoTracking()
            .Where(x => x.SessionId == context.Session.Id && x.Status == AdaptiveObservationStatus.Completed)
            .OrderBy(x => x.TriggerBarSeq).ToListAsync(ct);
        if (completed.Count == 0) return;
        var bars = await observer.FutureBars.AsNoTracking().Where(x => x.SessionId == context.Session.Id)
            .ToDictionaryAsync(x => x.BarSeq, ct);
        foreach (var actual in completed)
        {
            var expected = new AdaptiveWeak2ObservationRow
            {
                SessionId = actual.SessionId, StrongBaseBarSeq = actual.StrongBaseBarSeq,
                Weak1BarSeq = actual.Weak1BarSeq, TriggerBarSeq = actual.TriggerBarSeq,
                OldTrendDirection = actual.OldTrendDirection, ReversalDirection = actual.ReversalDirection,
                StrictNoTurnDiagnostic = actual.StrictNoTurnDiagnostic, TriggerTimestampUtc = actual.TriggerTimestampUtc,
                OptionSide = actual.OptionSide, AtmResidualDirectionalPct = actual.AtmResidualDirectionalPct,
                BandResidualDirectionalPct = actual.BandResidualDirectionalPct,
                ResidualSupportsReversalDiagnostic = actual.ResidualSupportsReversalDiagnostic,
                H5TargetBarSeq = actual.H5TargetBarSeq, Status = AdaptiveObservationStatus.PendingH5,
                SelectionPolicy = SelectionPolicyV1,
            };
            // Observations are verified in trigger order, so their bases only move forward and earlier ticks can be released.
            await FinalizeFromSourceAsync(source, context, expected, bars[actual.StrongBaseBarSeq].EndAvailableAtUtc, bars[actual.StrongBaseBarSeq].EndAvailableAtUtc,
                bars[actual.H5TargetBarSeq].EndAvailableAtUtc,
                bars[actual.H5TargetBarSeq].Close - bars[actual.TriggerBarSeq].Close, sessionClosing: true, ct, progress);
            foreach (var property in typeof(AdaptiveWeak2ObservationRow).GetProperties())
            {
                if (property.Name == nameof(AdaptiveWeak2ObservationRow.Id)) continue;
                var a = property.GetValue(actual); var e = property.GetValue(expected);
                if (a is double av && e is double ev && double.IsFinite(av) && double.IsFinite(ev)
                    && Math.Abs(av - ev) <= 1e-9) continue;
                if (Equals(a, e)) continue;
                throw new InvalidOperationException($"Adaptive observation restart parity mismatch at BarSeq {actual.TriggerBarSeq}: {property.Name}. Persisted history will not be overwritten.");
            }
        }
    }

    async Task EnsureObservationAsync(
        AdaptiveObserverDbContext db,
        AdaptiveObserverSessionContext context,
        AdaptiveCompletedBarPackage package,
        CancellationToken ct)
    {
        var flow = package.FlowState;
        if (flow.StrongBaseBarSeq is not { } strongSeq || flow.Weak1BarSeq is not { } weak1Seq || flow.Rolling is null)
        {
            throw new InvalidOperationException($"Weak2 BarSeq {package.FutureBar.BarSeq} has no strong-base/weak1 identity.");
        }

        var existing = await db.Weak2Observations.SingleOrDefaultAsync(
            x => x.SessionId == context.Session.Id && x.TriggerBarSeq == package.FutureBar.BarSeq, ct);

        var bars = await db.FutureBars.AsNoTracking()
            .Where(x => x.SessionId == context.Session.Id
                && (x.BarSeq == strongSeq || x.BarSeq == weak1Seq || x.BarSeq == package.FutureBar.BarSeq))
            .ToListAsync(ct);
        var baseBar = bars.Single(x => x.BarSeq == strongSeq);
        var weak1Bar = bars.Single(x => x.BarSeq == weak1Seq);
        var triggerBar = bars.Single(x => x.BarSeq == package.FutureBar.BarSeq);

        var oldDirection = flow.Rolling.PriceDirection;
        var strictNoTurn =
            oldDirection * (weak1Bar.Close - baseBar.Close) >= 0d
            && oldDirection * (triggerBar.Close - weak1Bar.Close) >= 0d;

        var residualAtm = package.Residuals.FirstOrDefault(x => x.Variant == ResidualVariant.Atm)?.Reading?.DirectionalResidualPct;
        var residualBand = package.Residuals.FirstOrDefault(x => x.Variant == ResidualVariant.AtmPlusMinus2)?.Reading?.DirectionalResidualPct;
        var reversal = -oldDirection;

        var expected = new AdaptiveWeak2ObservationRow
        {
            SessionId = context.Session.Id,
            StrongBaseBarSeq = strongSeq,
            Weak1BarSeq = weak1Seq,
            TriggerBarSeq = package.FutureBar.BarSeq,
            OldTrendDirection = oldDirection,
            ReversalDirection = reversal,
            StrictNoTurnDiagnostic = strictNoTurn,
            TriggerTimestampUtc = AdaptiveResearchClock.DiagnosticTime(package.FutureBar.EndAvailableAtUtc),
            OptionSide = reversal > 0 ? OptionType.Call : OptionType.Put,
            AtmResidualDirectionalPct = residualAtm,
            BandResidualDirectionalPct = residualBand,
            ResidualSupportsReversalDiagnostic = residualBand.HasValue
                ? Math.Sign(residualBand.Value) == reversal
                : null,
            H5TargetBarSeq = package.FutureBar.BarSeq + 5,
            Status = AdaptiveObservationStatus.PendingH5,
            SelectionPolicy = SelectionPolicyV1,
        };
        if (existing is not null)
        {
            foreach (var name in IdentityFields)
            {
                var property = typeof(AdaptiveWeak2ObservationRow).GetProperty(name)!;
                var actualValue = property.GetValue(existing); var expectedValue = property.GetValue(expected);
                if (actualValue is double av && expectedValue is double ev && double.IsFinite(av) && double.IsFinite(ev)
                    && Math.Abs(av - ev) <= 1e-9) continue;
                if (Equals(actualValue, expectedValue)) continue;
                throw new InvalidOperationException($"Adaptive observation restart identity mismatch at BarSeq {package.FutureBar.BarSeq}: {name}. Persisted history will not be overwritten.");
            }
            return;
        }
        db.Weak2Observations.Add(expected);
        await db.SaveChangesAsync(ct);
    }

    static readonly string[] IdentityFields = [
        nameof(AdaptiveWeak2ObservationRow.SessionId), nameof(AdaptiveWeak2ObservationRow.StrongBaseBarSeq),
        nameof(AdaptiveWeak2ObservationRow.Weak1BarSeq), nameof(AdaptiveWeak2ObservationRow.TriggerBarSeq),
        nameof(AdaptiveWeak2ObservationRow.OldTrendDirection), nameof(AdaptiveWeak2ObservationRow.ReversalDirection),
        nameof(AdaptiveWeak2ObservationRow.StrictNoTurnDiagnostic), nameof(AdaptiveWeak2ObservationRow.TriggerTimestampUtc),
        nameof(AdaptiveWeak2ObservationRow.OptionSide), nameof(AdaptiveWeak2ObservationRow.AtmResidualDirectionalPct),
        nameof(AdaptiveWeak2ObservationRow.BandResidualDirectionalPct), nameof(AdaptiveWeak2ObservationRow.ResidualSupportsReversalDiagnostic),
        nameof(AdaptiveWeak2ObservationRow.H5TargetBarSeq), nameof(AdaptiveWeak2ObservationRow.SelectionPolicy) ];

    const int SourceBatch = 10000;
    /// <summary>A later source row is never received more than this long before an earlier one (the recovery read-ahead). A result found while rows remain unread is accepted only once this much data beyond its exit is loaded.</summary>
    static readonly TimeSpan ReadAhead = TimeSpan.FromSeconds(120);
    long _cachedSessionId;
    DateOnly _cachedDay;
    long _cachedRawId;
    DateTimeOffset _cachedFloor = DateTimeOffset.MinValue;
    DateTimeOffset _cachedReceived = DateTimeOffset.MinValue;
    AdaptiveIncrementalTickNormalizer _cacheNormalizer = new();
    readonly Dictionary<string,List<CleanObserverTick>> _cachedTicks = new(StringComparer.Ordinal);

    /// <summary>Largest number of option ticks ever held at once (bounded-memory diagnostic).</summary>
    public int PeakCachedTicks { get; private set; }

    /// <summary>Source batches read so far, by finalization, verification and <see cref="AdvanceAsync"/> together (diagnostic).</summary>
    public int SourceBatchesRead { get; private set; }

    void Reset(AdaptiveObserverSessionContext context)
    {
        _cachedSessionId=context.Session.Id;_cachedDay=context.Session.TradeDate;_cachedRawId=0;
        _cachedFloor=DateTimeOffset.MinValue;_cachedReceived=DateTimeOffset.MinValue;
        _cacheNormalizer=new();_cachedTicks.Clear();
    }

    /// <summary>
    /// Finalizes one observation from the option ticks, loading them in batches and only as far as needed. Held in memory: the ticks from <paramref name="floor"/> (the earliest instant any open observation can still
    /// ask about) plus, per token, the last tick and the last tick carrying open interest before it, which is everything <see cref="FinalizeFromCleanTicks"/> can read, so the result equals a whole-day load.
    /// </summary>
    async Task FinalizeFromSourceAsync(NiftySignalDbContext source,AdaptiveObserverSessionContext context,AdaptiveWeak2ObservationRow observation,
        DateTimeOffset floor,DateTimeOffset baseEndUtc,DateTimeOffset targetEndUtc,double futuresH5Move,bool sessionClosing,CancellationToken ct,
        Func<CancellationToken,Task>? progress=null)
    {
        floor=Position(context,floor);
        var tokens=Tokens(context);
        while(true)
        {
            var exhausted=await LoadBatchAsync(source,context,tokens,floor,ct);
            // A long read reports that it is moving (runtime heartbeat), from this loop and never from a timer.
            if(progress is not null)await progress(ct);

            var candidate=Copy(observation);
            FinalizeFromCleanTicks(context,candidate,baseEndUtc,targetEndUtc,futuresH5Move,_cachedTicks,sessionClosing && exhausted);
            var decided=candidate.Status!=observation.Status
                && (exhausted || (candidate.ExitTimestampUtc is { } exit && _cachedReceived-ReadAhead>=exit));
            if(decided || exhausted)
            {
                CopyOnto(candidate,observation);
                return;
            }
        }
    }

    static string[] Tokens(AdaptiveObserverSessionContext context) => context.Options.Select(x=>x.Token).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Moves the cache to a new floor and releases what lies before it.</summary>
    DateTimeOffset Position(AdaptiveObserverSessionContext context,DateTimeOffset floor)
    {
        floor=AdaptiveResearchClock.DiagnosticTime(floor);
        // A request older than what has been released needs the rows again.
        if (_cachedSessionId!=context.Session.Id || _cachedDay!=context.Session.TradeDate || floor<_cachedFloor) Reset(context);
        _cachedFloor=floor;
        foreach(var series in _cachedTicks.Values) Release(series,floor);
        return floor;
    }

    /// <summary>Reads the next source batch into the cache. True when no further row was waiting. A failed read changes nothing.</summary>
    async Task<bool> LoadBatchAsync(NiftySignalDbContext source,AdaptiveObserverSessionContext context,string[] tokens,DateTimeOffset floor,CancellationToken ct)
    {
        var reader=new AdaptiveSourceTickReader();
        long? after=_cachedRawId>0?_cachedRawId:await AdaptiveSourceTickReader.FindStartCursorAsync(source,tokens,context.Session.TradeDate,ReadAhead,ct);
        IReadOnlyList<(string Token,ObserverRawTick Tick)> batch=after is { } from
            ? await reader.ReadRawAfterIdAsync(source,tokens,from,ct,context.Session.TradeDate,batchSize:SourceBatch)
            : [];
        SourceBatchesRead++;
        var dirty=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in batch)
        {
            _cachedRawId=Math.Max(_cachedRawId,item.Tick.Id);
            if(item.Tick.ReceivedAt>_cachedReceived)_cachedReceived=item.Tick.ReceivedAt;
            if(_cacheNormalizer.Process(item.Token,item.Tick) is not { } clean)continue;
            if(!_cachedTicks.TryGetValue(item.Token,out var series))_cachedTicks[item.Token]=series=[];
            series.Add(clean);dirty.Add(item.Token);
        }
        foreach(var token in dirty)
        {
            _cachedTicks[token].Sort(static (a,b)=> {
                var time=a.AvailableAt.CompareTo(b.AvailableAt);return time!=0?time:a.Id.CompareTo(b.Id); });
        }
        PeakCachedTicks=Math.Max(PeakCachedTicks,_cachedTicks.Values.Sum(x=>x.Count));
        foreach(var token in dirty)Release(_cachedTicks[token],floor);
        return batch.Count<SourceBatch;
    }

    /// <summary>Drops the ticks before the floor except the last one and the last one carrying open interest.</summary>
    static void Release(List<CleanObserverTick> series,DateTimeOffset floor)
    {
        var lo=0;var hi=series.Count;
        while(lo<hi) { var mid=(lo+hi)/2;if(series[mid].AvailableAt<floor)lo=mid+1;else hi=mid; }
        if(lo<=1)return;
        var interest=lo-1;
        while(interest>=0 && series[interest].OpenInterest is null)interest--;
        var last=series[lo-1];
        var keep=new List<CleanObserverTick>(2);
        if(interest>=0 && interest!=lo-1)keep.Add(series[interest]);
        keep.Add(last);
        if(lo==keep.Count)return;
        series.RemoveRange(0,lo);
        series.InsertRange(0,keep);
    }

    static readonly System.Reflection.PropertyInfo[] RowProperties =
        typeof(AdaptiveWeak2ObservationRow).GetProperties().Where(p=>p.CanRead && p.CanWrite).ToArray();

    static AdaptiveWeak2ObservationRow Copy(AdaptiveWeak2ObservationRow row)
    {
        var copy=new AdaptiveWeak2ObservationRow { SelectionPolicy=row.SelectionPolicy,TriggerTimestampUtc=row.TriggerTimestampUtc };
        CopyOnto(row,copy);
        return copy;
    }

    static void CopyOnto(AdaptiveWeak2ObservationRow from,AdaptiveWeak2ObservationRow to)
    {
        foreach(var property in RowProperties)
        {
            var value=property.GetValue(from);
            if(!Equals(property.GetValue(to),value))property.SetValue(to,value);
        }
    }

    async Task TryFinalizeAsync(NiftySignalDbContext source,AdaptiveObserverDbContext observer,
        AdaptiveObserverSessionContext context,AdaptiveWeak2ObservationRow observation,int currentBarSeq,
        CancellationToken ct,bool sessionClosing=false,Func<CancellationToken,Task>? progress=null)
    {
        var target=await observer.FutureBars.AsNoTracking().SingleOrDefaultAsync(x=>x.SessionId==context.Session.Id && x.BarSeq==observation.H5TargetBarSeq,ct);
        if(target is null)return;
        var baseBar=await observer.FutureBars.AsNoTracking().SingleAsync(x=>x.SessionId==context.Session.Id && x.BarSeq==observation.StrongBaseBarSeq,ct);
        var trigger=await observer.FutureBars.AsNoTracking().SingleAsync(x=>x.SessionId==context.Session.Id && x.BarSeq==observation.TriggerBarSeq,ct);
        // The earliest instant still needed: the oldest base of a pending observation, or of one that could trigger on the current bar (its base is two bars back).
        var oldestPending=await observer.Weak2Observations.AsNoTracking()
            .Where(x=>x.SessionId==context.Session.Id && x.Status==AdaptiveObservationStatus.PendingH5)
            .Select(x=>(int?)x.StrongBaseBarSeq).MinAsync(ct) ?? observation.StrongBaseBarSeq;
        var floorSeq=Math.Min(Math.Min(oldestPending,observation.StrongBaseBarSeq),Math.Max(1,currentBarSeq-2));
        var floor=await observer.FutureBars.AsNoTracking().Where(x=>x.SessionId==context.Session.Id && x.BarSeq>=floorSeq)
            .OrderBy(x=>x.BarSeq).Select(x=>x.EndAvailableAtUtc).FirstAsync(ct);
        if(baseBar.EndAvailableAtUtc<floor)floor=baseBar.EndAvailableAtUtc;
        await FinalizeFromSourceAsync(source,context,observation,floor,baseBar.EndAvailableAtUtc,target.EndAvailableAtUtc,target.Close-trigger.Close,sessionClosing,ct,progress);
        await observer.SaveChangesAsync(ct);
        if(observation.Status==AdaptiveObservationStatus.Completed)
            logger.LogInformation("Adaptive Weak2 observation finalized: session={SessionId}, trigger={Trigger}, OI={OiGate}, H5PnL={Pnl:F2}",
                observation.SessionId,observation.TriggerBarSeq,observation.OiGatePassed,observation.PnlPoints);
    }

    /// <summary>Pure watch-only execution/OI/H5 calculation used by live persistence and independent research parity.</summary>
    public static void FinalizeFromCleanTicks(AdaptiveObserverSessionContext context,AdaptiveWeak2ObservationRow observation,
        DateTimeOffset baseEndUtc,DateTimeOffset targetEndUtc,double futuresH5Move,
        IReadOnlyDictionary<string,List<CleanObserverTick>> ticks,bool sessionClosing)
    {
        baseEndUtc=AdaptiveResearchClock.DiagnosticTime(baseEndUtc);
        targetEndUtc=AdaptiveResearchClock.DiagnosticTime(targetEndUtc);
        observation.TriggerTimestampUtc=AdaptiveResearchClock.DiagnosticTime(observation.TriggerTimestampUtc);
        var sideInstruments=context.Options.Where(x=>x.OptionType==observation.OptionSide).OrderBy(x=>x.Strike).ToArray();
        if(sideInstruments.Length==0) { MarkUnavailable(observation,"No weekly option instruments available for reversal side.");return; }
        var latest=ticks.Values.Where(x=>x.Count>0).Select(x=>x[^1].AvailableAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        if(latest<targetEndUtc)return;
        var firstByToken=new Dictionary<string,QuotePoint>(StringComparer.Ordinal);
        foreach(var instrument in sideInstruments)
        {
            if(!ticks.TryGetValue(instrument.Token,out var series))continue;
            var lo=0;var hi=series.Count;
            while(lo<hi) { var mid=(lo+hi)/2;if(series[mid].AvailableAt<observation.TriggerTimestampUtc)lo=mid+1;else hi=mid; }
            for(var index=lo;index<series.Count;index++)
            {
                if(ToQuote(instrument.Token,series[index]) is not { } quote)continue;
                firstByToken[instrument.Token]=quote.Point;break;
            }
        }
        // No unquoted candidate may silently change the eventual nearest-125 selection.
        if(!sessionClosing && firstByToken.Count<sideInstruments.Length)return;
        var selected=sideInstruments.Where(i=>firstByToken.TryGetValue(i.Token,out var q) && q.Ask>=PremiumMin && q.Ask<=PremiumMax)
            .Select(i=>new EntryCandidate(i,firstByToken[i.Token])).OrderBy(x=>Math.Abs(x.Quote.Ask-PremiumTarget)).ThenBy(x=>x.Instrument.Strike).FirstOrDefault();
        if(selected is null) { MarkUnavailable(observation,"No reversal-side option had first post-trigger executable Ask in ₹100–₹150.");return; }
        var call=context.Options.SingleOrDefault(x=>x.Strike==selected.Instrument.Strike && x.OptionType==OptionType.Call);
        var put=context.Options.SingleOrDefault(x=>x.Strike==selected.Instrument.Strike && x.OptionType==OptionType.Put);
        if(call is null || put is null) { MarkUnavailable(observation,"Selected strike did not have a complete CE/PE pair.");return; }
        var callClean=ticks.GetValueOrDefault(call.Token)??[];
        var putClean=ticks.GetValueOrDefault(put.Token)??[];
        var ceBase=OiAtOrBefore(callClean,baseEndUtc);var peBase=OiAtOrBefore(putClean,baseEndUtc);
        var ceTrigger=OiAtOrBefore(callClean,observation.TriggerTimestampUtc);var peTrigger=OiAtOrBefore(putClean,observation.TriggerTimestampUtc);
        var selectedClean=selected.Instrument.OptionType==OptionType.Call?callClean:putClean;
        var selectedQuotes=selectedClean.Select(x=>ToQuote(selected.Instrument.Token,x)).Where(x=>x is not null).Select(x=>x!.Value.Point).ToArray();
        var exit=selectedQuotes.FirstOrDefault(x=>x.AvailableAt>=targetEndUtc && x.Bid>0);
        if(exit is null)return;
        var bidPath=selectedQuotes.Where(x=>x.AvailableAt>=selected.Quote.AvailableAt && x.AvailableAt<=exit.AvailableAt && x.Bid>0).Select(x=>x.Bid).ToArray();
        if(bidPath.Length==0)return;
        observation.ExpiryDate = selected.Instrument.ExpiryDate;
        observation.Strike = selected.Instrument.Strike;
        observation.Token = selected.Instrument.Token;
        observation.TradingSymbol = selected.Instrument.TradingSymbol;
        observation.EntryAsk = selected.Quote.Ask;
        observation.EntryBid = selected.Quote.Bid;
        observation.EntryQuoteTimestampUtc = selected.Quote.AvailableAt;
        observation.EntryQuoteLatencySeconds = (selected.Quote.AvailableAt - observation.TriggerTimestampUtc).TotalSeconds;

        observation.CEOiStrongBase = ceBase;
        observation.PEOiStrongBase = peBase;
        observation.CEOiTrigger = ceTrigger;
        observation.PEOiTrigger = peTrigger;

        if (ceBase.HasValue && peBase.HasValue && ceTrigger.HasValue && peTrigger.HasValue)
        {
            observation.PairOiStrongBase = ceBase.Value + peBase.Value;
            observation.PairOiTrigger = ceTrigger.Value + peTrigger.Value;
            observation.PairOiChange = observation.PairOiTrigger.Value - observation.PairOiStrongBase.Value;
            observation.PairOiChangePct = observation.PairOiStrongBase.Value != 0
                ? (double)observation.PairOiChange.Value / observation.PairOiStrongBase.Value
                : null;
            observation.OiGatePassed = observation.PairOiTrigger.Value > observation.PairOiStrongBase.Value;
        }

        observation.ExitBid = exit.Bid;
        observation.ExitAsk = exit.Ask;
        observation.ExitTimestampUtc = exit.AvailableAt;
        observation.ExitLatencySeconds = (exit.AvailableAt - targetEndUtc).TotalSeconds;
        observation.HoldingSeconds = (exit.AvailableAt - selected.Quote.AvailableAt).TotalSeconds;
        observation.PnlPoints = exit.Bid - selected.Quote.Ask;
        observation.ReturnPct = selected.Quote.Ask != 0d
            ? 100d * observation.PnlPoints.Value / selected.Quote.Ask
            : null;
        observation.MfePointsExecutableBid = bidPath.Max() - selected.Quote.Ask;
        observation.MaePointsExecutableBid = bidPath.Min() - selected.Quote.Ask;
        observation.FuturesH5Move = futuresH5Move;
        observation.Status = AdaptiveObservationStatus.Completed;

    }

    static void MarkUnavailable(AdaptiveWeak2ObservationRow row, string reason)
    {
        row.Status = AdaptiveObservationStatus.Unavailable;
        row.UnavailableReason = reason;
    }

    static (string Token, QuotePoint Point)? ToQuote(ObserverTokenTick item) =>
        ToQuote(item.Token, item.Tick);

    static (string Token, QuotePoint Point)? ToQuote(string token, CleanObserverTick tick)
    {
        // Execution research accepts locked quotes; strict aggressor classification does not.
        if (!(tick.Bid > 0d && tick.Ask >= tick.Bid))
        {
            return null;
        }

        return (token, new QuotePoint(
            tick.AvailableAt,
            tick.Id,
            tick.Bid,
            tick.Ask,
            tick.Last,
            tick.OpenInterest));
    }

    static long? OiAtOrBefore(IReadOnlyList<CleanObserverTick> ticks, DateTimeOffset at)
    {
        var lo=0;var hi=ticks.Count;
        while(lo<hi) { var mid=(lo+hi)/2;if(ticks[mid].AvailableAt<=at)lo=mid+1;else hi=mid; }
        for(var i=lo-1;i>=0;i--)if(ticks[i].OpenInterest is { } oi)return oi;
        return null;
    }
}
