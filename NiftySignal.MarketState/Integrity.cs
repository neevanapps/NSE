namespace NiftySignal.MarketState;

/// <summary>Facts about one completed Fixed13650 bar that integrity needs. All are known at bar close.</summary>
public sealed record BarFacts(
    int BarSeq,
    DateTimeOffset StartAvailableAtUtc,
    DateTimeOffset EndAvailableAtUtc,
    double DurationSeconds,
    long LastSourceTickId,
    bool Verified,
    bool GroupProven = true);

/// <summary>
/// Source-event group completeness. A source event (one futures tick) can complete several bars; the Observer persists and publishes them one bar at a time, in bar order. A bar is only known to be ALONE in its
/// event when a bar of a STRICTLY LATER event has been published (publication is in bar order, so every sibling of an earlier event was published before it). A settling delay proves nothing: a sibling can be
/// published later than any delay. The newest published bar therefore waits for its successor; at the close of the session a still-unproven bar is scored as unavailable, never as an ordinary bar.
/// </summary>
public static class EventGroups
{
    public static bool IsClosedBy(BarFacts bar, BarFacts laterPublished) =>
        laterPublished.BarSeq > bar.BarSeq && laterPublished.LastSourceTickId > bar.LastSourceTickId && laterPublished.EndAvailableAtUtc > bar.EndAvailableAtUtc;

    /// <summary>For each published bar (ordered by BarSeq) the sequence of the first later published bar that proves its event closed. Bars with no such successor are absent (unproven).</summary>
    public static IReadOnlyDictionary<int, int> Closers(IReadOnlyList<BarFacts> published)
    {
        var d = new Dictionary<int, int>();
        for (var i = 0; i < published.Count; i++)
            for (var j = i + 1; j < published.Count; j++)
                if (IsClosedBy(published[i], published[j])) { d[published[i].BarSeq] = published[j].BarSeq; break; }
        return d;
    }
}

/// <summary>Why a bar or window cannot be used. Fixed vocabulary; persisted verbatim.</summary>
public static class Reasons
{
    public const string GapOverlap = "gap_overlap";
    public const string CatchUp = "catch_up";
    public const string After1530 = "after_1530";
    public const string PreSignal = "closed_at_or_before_0930";
    public const string ZeroDuration = "zero_duration";
    public const string MultiBarEvent = "multi_bar_event";
    public const string Unverified = "bar_not_verified";
    public const string Incomplete = "window_incomplete";
    public const string MissingBar = "missing_bar";
    public const string Settling = "event_group_settling";
    public const string GroupUnproven = "event_group_unproven";
    public const string Restart = "unassessed_service_restart";
    public const string Stale = "stale_no_new_bar";
    public const string Interrupted = "futures_feed_interrupted";
    public const string BasketIncomplete = "basket_incomplete";
    public const string DteUnavailable = "dte_unavailable";
    public const string CalibrationFailure = "calibration_unavailable";
    public const string SidecarMissing = "sidecar_not_persisted";
    public static string Metric(string metric, string why) => $"{metric}:{why}";
}

/// <summary>
/// Receipt-gap tracker for the designated futures token (research eligibility rules v2, applied causally). A gap is a pause between consecutive receipt times STRICTLY greater than 5 s that touches the
/// 09:15-15:30 IST session. Receipts must be offered in tick-id order. The tracker holds only the gap list and the last receipt; it never stores ticks.
/// </summary>
public sealed class ReceiptGapTracker
{
    public const double GapSeconds = 5.0;
    public const double CatchUpSeconds = 1.0;
    private readonly List<(DateTimeOffset Start, DateTimeOffset End)> _gaps = [];
    private readonly DateTimeOffset _lo, _hi, _signalStart;

    public ReceiptGapTracker(DateOnly tradeDate)
    {
        var ist = TimeSpan.FromMinutes(330);
        _lo = new DateTimeOffset(tradeDate.ToDateTime(new TimeOnly(9, 15)), ist);
        _hi = new DateTimeOffset(tradeDate.ToDateTime(new TimeOnly(15, 30)), ist);
        _signalStart = new DateTimeOffset(tradeDate.ToDateTime(new TimeOnly(9, 30)), ist);
    }

    public DateTimeOffset? LastReceipt { get; private set; }
    public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> Gaps => _gaps;
    public long ReceiptsSeen { get; private set; }

    public void Observe(DateTimeOffset receivedAt)
    {
        ReceiptsSeen++;
        if (LastReceipt is { } prev && (receivedAt - prev).TotalSeconds > GapSeconds && receivedAt >= _lo && prev <= _hi)
            _gaps.Add((prev, receivedAt));
        LastReceipt = receivedAt;
    }

    /// <summary>Ongoing silence before the next tick arrives: true when the session is open and the last receipt is older than the gap threshold. The bar that will span it does not exist yet, so the latest score is stale/interrupted, never fabricated.</summary>
    public bool SilentNow(DateTimeOffset now) => LastReceipt is { } last && now >= _lo && now <= _hi && (now - last).TotalSeconds > GapSeconds;

    public double? SilenceSeconds(DateTimeOffset now) => LastReceipt is { } last ? (now - last).TotalSeconds : null;

    /// <summary>Non-clean reasons of one bar from the gaps known so far (closed-interval overlap, catch-up within 1 s after a gap, closing after 15:30).</summary>
    public IReadOnlyList<string> Classify(BarFacts bar)
    {
        var r = new List<string>(2);
        foreach (var (gs, ge) in _gaps)
        {
            if (bar.StartAvailableAtUtc <= ge && bar.EndAvailableAtUtc >= gs) { if (!r.Contains(Reasons.GapOverlap)) r.Add(Reasons.GapOverlap); }
            else if (ge <= bar.StartAvailableAtUtc && (bar.StartAvailableAtUtc - ge).TotalSeconds <= CatchUpSeconds) { if (!r.Contains(Reasons.CatchUp)) r.Add(Reasons.CatchUp); }
        }
        if (bar.EndAvailableAtUtc > _hi) r.Add(Reasons.After1530);
        return r;
    }

    public bool ClosesAtOrBefore0930(BarFacts bar) => bar.EndAvailableAtUtc <= _signalStart;
}

public sealed record WindowIntegrity(bool Clean, IReadOnlyList<string> Reasons, int CleanRun);

public static class WindowChecks
{
    /// <summary>
    /// Window integrity for the N bars ending at <paramref name="end"/>. Windows are complete and consecutive or unavailable (never bridged, never renumbered). `bars` holds every known bar of the session.
    /// A bar is in a multi-bar source event when another bar shares its (EndAvailableAtUtc, LastSourceTickId).
    /// </summary>
    public static WindowIntegrity Evaluate(IReadOnlyDictionary<int, BarFacts> bars, ReceiptGapTracker tracker, int end, int n, ISet<int>? multiBar = null)
    {
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        var from = end - n + 1;
        if (from < 1) return new(false, [Reasons.Incomplete], CleanRunLength(bars, tracker, end, multiBar));
        for (var i = from; i <= end; i++)
        {
            if (!bars.TryGetValue(i, out var b)) { reasons.Add(Reasons.MissingBar); continue; }
            foreach (var r in BarReasons(b, tracker, multiBar)) reasons.Add(r);
        }
        return new(reasons.Count == 0, reasons.ToList(), CleanRunLength(bars, tracker, end, multiBar));
    }

    public static IReadOnlyList<string> BarReasons(BarFacts b, ReceiptGapTracker tracker, ISet<int>? multiBar)
    {
        var r = new List<string>(tracker.Classify(b));
        if (!b.Verified) r.Add(Reasons.Unverified);
        if (!b.GroupProven) r.Add(Reasons.GroupUnproven);
        if (b.DurationSeconds <= 0d) r.Add(Reasons.ZeroDuration);
        if (tracker.ClosesAtOrBefore0930(b)) r.Add(Reasons.PreSignal);
        if (multiBar is not null && multiBar.Contains(b.BarSeq)) r.Add(Reasons.MultiBarEvent);
        return r;
    }

    /// <summary>Bars sharing one source event: same close time and last source tick. Returns the seqs of every bar in a group of two or more.</summary>
    public static HashSet<int> MultiBarEvents(IEnumerable<BarFacts> bars) =>
        bars.GroupBy(b => (b.EndAvailableAtUtc, b.LastSourceTickId)).Where(g => g.Count() > 1).SelectMany(g => g.Select(b => b.BarSeq)).ToHashSet();

    /// <summary>Recovery progress is capped at the longest window (20): beyond that nothing depends on it, which also keeps late-arriving bars from changing records they cannot affect.</summary>
    public const int MaxRun = 20;

    /// <summary>Consecutive clean bars ending at `end` (clean-window recovery progress), at most <see cref="MaxRun"/>.</summary>
    public static int CleanRunLength(IReadOnlyDictionary<int, BarFacts> bars, ReceiptGapTracker tracker, int end, ISet<int>? multiBar)
    {
        var run = 0;
        for (var i = end; i >= 1 && run < MaxRun && bars.TryGetValue(i, out var b) && BarReasons(b, tracker, multiBar).Count == 0; i--) run++;
        return run;
    }
}
