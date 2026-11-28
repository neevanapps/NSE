namespace NiftySignal.MarketSummary;

/// <summary>
/// One exact option contract over one completed bar (a plain mapping of an <c>adaptive_option_strike_bars</c> row; the mapper has already chosen v3 &gt; v2 &gt; v1 for this bar, so fields a version does not
/// carry are null). Delta / Vega are raw (unscaled) Black-Scholes values.
/// </summary>
public sealed record ContractBar(
    int BarSeq, string Token, bool IsCall,
    double? PriceStart, double? PriceEnd,
    long TotalQuantity, long StrictDelta, long EnrichedBuy, long EnrichedSell, long EnrichedUnknown, long EnrichedDelta,
    long? OiStart, long? OiEnd,
    double? IvStart, double? IvEnd,
    double? DeltaStart, double? DeltaEnd, double? VegaStart, double? VegaEnd,
    double? TobTimeWeighted, double? MicroDevTimeWeighted, double? TobUsableSeconds,
    long? NetOfi, long? GrossOfi);

/// <summary>Completed futures bar (core row + futures supplemental row; sidecar fields are null when no usable sidecar row exists).</summary>
public sealed record FuturesBar(
    int BarSeq, double DurationSeconds, double Open, double Close, long Volume, long StrictDelta,
    long EnrichedBuy, long EnrichedSell, long EnrichedUnknown, long EnrichedDelta, long? OiOpen, long? OiClose,
    double? TobTimeWeighted, double? MicroDevTimeWeighted, double? TobUsableSeconds, double? MicroDevUsableSeconds,
    long? Ofi, long? GrossOfi);

/// <summary>All stored per-bar rows of the basket's tokens (history included - Roll ΔPx needs bars before a window), plus each completed bar's duration. Completed bars only.</summary>
public sealed class ContractHistory
{
    readonly Dictionary<string, Dictionary<int, ContractBar>> _byToken = new(StringComparer.Ordinal);

    /// <param name="barTimes">Availability times of each completed bar's boundaries; used only to report when a Day baseline was observed, never in a calculation.</param>
    public ContractHistory(IEnumerable<ContractBar> bars, IReadOnlyDictionary<int, double> barDurationSeconds, IReadOnlyDictionary<int, (DateTimeOffset Start, DateTimeOffset End)>? barTimes = null)
    {
        foreach (var b in bars)
        {
            if (!_byToken.TryGetValue(b.Token, out var m)) _byToken[b.Token] = m = new();
            m[b.BarSeq] = b;
        }

        BarDurationSeconds = barDurationSeconds;
        BarTimes = barTimes;
    }

    public IReadOnlyDictionary<int, double> BarDurationSeconds { get; }

    public IReadOnlyDictionary<int, (DateTimeOffset Start, DateTimeOffset End)>? BarTimes { get; }

    public ContractBar? Get(string token, int barSeq) => _byToken.TryGetValue(token, out var m) && m.TryGetValue(barSeq, out var b) ? b : null;

    readonly Dictionary<string, ContractBar?[]> _series = new(StringComparer.Ordinal);

    /// <summary>The token's rows indexed by BarSeq (index 0 unused; null = no stored row). Built once per token, so window loops index an array instead of hashing per bar.</summary>
    public ContractBar?[] Series(string token)
    {
        if (_series.TryGetValue(token, out var cached)) return cached;
        var max = _byToken.TryGetValue(token, out var m) && m.Count > 0 ? m.Keys.Max() : 0;
        var arr = new ContractBar?[max + 1];
        if (m is not null) foreach (var kv in m) if (kv.Key >= 0) arr[kv.Key] = kv.Value;
        return _series[token] = arr;
    }
}
