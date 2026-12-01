using System.Globalization;

namespace NiftySignal.ExecutionService;

/// <summary>When one raw tick of the session's future or of one of its options was received. Taken before any de-duplication: a repeated payload still shows that the feed is alive.</summary>
public readonly record struct TickReceipt(string Token, DateTimeOffset ReceivedAt, bool IsFuture);

/// <summary>A broker feed disconnection the Host recorded (<c>data_gaps</c>); <see cref="EndedAt"/> is null while it is still open.</summary>
public sealed record FeedDisconnect(long Id, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);

/// <summary>What the integrity gate says about the feed at one instant. The texts are journaled, so they carry no figure that changes from cycle to cycle.</summary>
public sealed record FeedHealth(string? Interruption, string? ProtectiveInterruption)
{
    public static readonly FeedHealth Healthy = new(null, null);
}

/// <summary>
/// The one market-data integrity gate of the execution service (all strategies share it). It sees raw receive times and recorded disconnections and answers two questions: is the data required for a decision
/// interrupted NOW, and was a given completed bar affected. It changes no data and decides no trade. Live silence is measured with the monotonic clock from the instant a receipt was seen (its age at that instant
/// included), so a wall-clock step cannot hide or create a timeout. Single-threaded: only the service loop calls it.
/// </summary>
public sealed class FeedIntegrityGate(ExecutionServiceOptions options, TimeProvider clock)
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static readonly TimeOnly Open = new(9, 15), Close = new(15, 30);

    enum Source { Futures, Options, Contract, Disconnect }

    readonly record struct Interval(Source Source, DateTimeOffset From, DateTimeOffset To, string? Token);

    /// <summary>The last receipt of one stream and how old it already was, by the monotonic clock, when it was seen.</summary>
    sealed class Stream
    {
        public required DateTimeOffset Last;
        public required long SeenStamp;
        public required TimeSpan AgeWhenSeen;
    }

    readonly List<Interval> _intervals = [];
    readonly Dictionary<string, DateTimeOffset> _contracts = new(StringComparer.Ordinal);
    readonly Dictionary<long, FeedDisconnect> _disconnects = [];
    Stream? _futures, _options;
    DateTimeOffset _from;
    long _startStamp;
    bool _started, _latched;
    string? _unknown;

    /// <summary>Forgets everything; receipts are then expected from <paramref name="from"/> on (the start of the stored history that is read back, never before the session open).</summary>
    public void Reset(DateTimeOffset from)
    {
        _intervals.Clear(); _contracts.Clear(); _disconnects.Clear();
        _futures = _options = null; _latched = false; _unknown = null;
        _from = Later(from, OpenOf(from));
        _startStamp = clock.GetTimestamp();
        _started = true;
    }

    public bool Started => _started;

    /// <summary>The integrity of the stored feed could not be established: nothing is treated as healthy until it is read again.</summary>
    public void Unknown(string why) => _unknown = why;

    public void Known() => _unknown = null;

    public bool IsKnown => _started && _unknown is null;

    public void Observe(IReadOnlyList<TickReceipt> receipts, IReadOnlyList<FeedDisconnect> disconnects)
    {
        var now = clock.GetUtcNow();
        var stamp = clock.GetTimestamp();
        // receipts arrive in storage order; sorting makes a late batch (stored after a reconnect with its old receive times) unable to hide or invent a gap inside one read
        foreach (var r in receipts.OrderBy(r => r.ReceivedAt))
        {
            if (r.IsFuture) _futures = Advance(_futures, Source.Futures, options.FuturesSilence, r, now, stamp);
            else
            {
                _options = Advance(_options, Source.Options, options.OptionSilence, r, now, stamp);
                if (options.BasketContractSilence > TimeSpan.Zero)
                {
                    if (_contracts.TryGetValue(r.Token, out var last) && r.ReceivedAt > last && Material(last, r.ReceivedAt, options.BasketContractSilence))
                        _intervals.Add(new Interval(Source.Contract, last, r.ReceivedAt, r.Token));       // one contract: judged only against a bar that requires it, never a feed interruption
                    if (!_contracts.TryGetValue(r.Token, out var known) || r.ReceivedAt > known) _contracts[r.Token] = r.ReceivedAt;
                }
            }
        }

        foreach (var d in disconnects)
        {
            if (!_disconnects.ContainsKey(d.Id)) _latched = true;
            _disconnects[d.Id] = d;
        }
    }

    Stream Advance(Stream? s, Source source, TimeSpan limit, TickReceipt r, DateTimeOffset now, long stamp)
    {
        if (s is not null && r.ReceivedAt <= s.Last) return s;
        var previous = s?.Last ?? _from;
        if (r.ReceivedAt > previous && Material(previous, r.ReceivedAt, limit))
        {
            _intervals.Add(new Interval(source, previous, r.ReceivedAt, null));
            _latched = true;      // intents that were pending across a gap are consumed even when it is only seen after the data resumed
        }

        var age = now - r.ReceivedAt;
        return new Stream { Last = r.ReceivedAt, SeenStamp = stamp, AgeWhenSeen = age > TimeSpan.Zero ? age : TimeSpan.Zero };
    }

    /// <summary>True when the part of the pause that lies inside market hours reaches the limit.</summary>
    static bool Material(DateTimeOffset from, DateTimeOffset to, TimeSpan limit) => limit > TimeSpan.Zero && Earlier(to, CloseOf(to)) - Later(from, OpenOf(to)) >= limit;

    /// <summary>How long a stream has been silent inside market hours; zero outside them.</summary>
    TimeSpan SilenceOf(Stream? s, DateTimeOffset now)
    {
        var time = TimeOnly.FromDateTime(now.ToOffset(Ist).DateTime);
        if (!_started || time < Open || time >= Close) return TimeSpan.Zero;
        var silent = s is null ? clock.GetElapsedTime(_startStamp) : s.AgeWhenSeen + clock.GetElapsedTime(s.SeenStamp);
        var sinceOpen = now - OpenOf(now);
        return silent < sinceOpen ? silent : sinceOpen;
    }

    /// <summary>The state of the feed now. A disconnection the Host recorded counts at once; silence counts when it reaches its limit.</summary>
    public FeedHealth Health()
    {
        var now = clock.GetUtcNow();
        var time = TimeOnly.FromDateTime(now.ToOffset(Ist).DateTime);
        if (!_started) return new FeedHealth("market data integrity is unknown: no feed history has been read", null);
        if (time < Open || time >= Close) return FeedHealth.Healthy;

        var futures = SilenceOf(_futures, now);
        var optionSilence = SilenceOf(_options, now);
        var open = _disconnects.Values.Where(d => d.EndedAt is null).Select(d => (DateTimeOffset?)d.StartedAt).Min();
        var futuresDown = futures >= options.FuturesSilence;
        var optionsDown = optionSilence >= options.OptionSilence;
        var what = open is not null ? "feed interrupted: the broker connection is down"
            : futuresDown && optionsDown ? "feed interrupted: no futures or option data"
            : futuresDown ? "feed interrupted: no futures data"
            : optionsDown ? "feed interrupted: no option data"
            : _unknown is { } why ? $"market data integrity is unknown: {why}"
            : _latched ? "feed interrupted: a data gap or disconnection has just been detected"
            : null;

        var limit = options.InterruptionProtectiveAfter;
        var protective = limit > TimeSpan.Zero && (futures >= limit || optionSilence >= limit || (open is { } since && now - since >= limit))
            ? FormattableString.Invariant($"{NiftySignal.PaperEngineV2.Execution.SafetyState.InterruptionPrefix} the protective limit of {limit.TotalSeconds:0} s")
            : null;
        return new FeedHealth(what, protective);
    }

    /// <summary>The caller has applied (and, where it changed anything, committed) an input carrying the current verdict: a gap already over no longer needs to be announced.</summary>
    public void Acknowledge() => _latched = false;

    /// <summary>
    /// Why a completed bar is contaminated, or null. A bar is affected when it overlaps a pause (or a recorded disconnection) extended by the catch-up settle time; one that closed on the last tick before a pause is
    /// complete. <paramref name="requiredContracts"/> are the contracts of the bar's basket: only their own silence counts against it.
    /// </summary>
    public string? ContaminationOf(DateTimeOffset barStart, DateTimeOffset barEnd, IReadOnlyCollection<string> requiredContracts)
    {
        if (!_started) return "market data integrity is unknown";
        if (_unknown is { } why) return $"market data integrity is unknown: {why}";
        var settle = options.CatchUpSettle;
        bool Overlaps(DateTimeOffset from, DateTimeOffset? to) => barEnd > from && (to is not { } end || barStart < end + settle);

        var now = clock.GetUtcNow();
        var causes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var i in _intervals)
        {
            if (!Overlaps(i.From, i.To) || (i.Source == Source.Contract && !requiredContracts.Contains(i.Token!))) continue;
            causes.Add(i.Source switch { Source.Futures => "futures data gap", Source.Options => "option data gap", _ => $"required contract {i.Token} data gap" });
        }

        foreach (var d in _disconnects.Values)
            if (Overlaps(d.StartedAt, d.EndedAt)) causes.Add("broker disconnection");
        // a pause that has not ended yet
        if (_futures is { } f && SilenceOf(f, now) >= options.FuturesSilence && Overlaps(f.Last, null)) causes.Add("futures data gap");
        if (_options is { } o && SilenceOf(o, now) >= options.OptionSilence && Overlaps(o.Last, null)) causes.Add("option data gap");
        // a required contract that has not been heard for the limit at the bar's end (it may never resume)
        if (options.BasketContractSilence > TimeSpan.Zero)
            foreach (var token in requiredContracts)
                if (_contracts.TryGetValue(token, out var last) && last < barEnd && Material(last, barEnd, options.BasketContractSilence)) causes.Add($"required contract {token} data gap");

        return causes.Count == 0 ? null : string.Join(", ", causes);
    }

    /// <summary>Contracts not heard for the limit now (a diagnostic; held-contract availability is otherwise enforced by the quote age rule of every fill).</summary>
    public IReadOnlyList<string> Unheard(IEnumerable<string> tokens)
    {
        var now = clock.GetUtcNow();
        return options.MarketDataStale <= TimeSpan.Zero ? [] : tokens.Where(t => _contracts.TryGetValue(t, out var last) && Material(last, now, options.MarketDataStale)).Distinct().Order(StringComparer.Ordinal).ToList();
    }

    static DateTimeOffset At(DateTimeOffset of, TimeOnly time) => new(DateOnly.FromDateTime(of.ToOffset(Ist).DateTime).ToDateTime(time), Ist);

    static DateTimeOffset OpenOf(DateTimeOffset of) => At(of, Open).ToUniversalTime();

    static DateTimeOffset CloseOf(DateTimeOffset of) => At(of, Close).ToUniversalTime();

    static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
