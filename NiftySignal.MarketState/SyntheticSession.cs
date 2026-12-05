using NiftySignal.MarketSummary;

namespace NiftySignal.MarketState;

/// <summary>Deterministic SYNTHETIC session (ten ATM+-2 contracts, futures bars with depth, listed strikes). Used by tests and by the Dashboard's fixture mode; never market data and always labelled as a fixture.</summary>
public static class Synth
{
    public const double Centre = 24200;
    public static readonly double[] Strikes = [24000, 24100, 24200, 24300, 24400];
    public static string Ce(double k) => $"CE{k}"; public static string Pe(double k) => $"PE{k}";
    public static readonly DateOnly Expiry = new(2026, 12, 8);

    public static IReadOnlyList<ListedStrike> Listed => Strikes.Select(k => new ListedStrike(k, Ce(k), Pe(k))).ToList();

    public static WindowSource Build(int bars, int seed = 7, Func<int, string, bool>? dropContractRow = null, Func<int, bool>? dropFuturesDepth = null, Func<int, string, ContractBar, ContractBar>? mutateRow = null)
    {
        var rnd = new Random(seed);
        var fut = new Dictionary<int, FuturesBar>();
        var fdepth = new Dictionary<int, DepthBar>();
        var rows = new List<ContractBar>();
        var odepth = new List<(string, DepthBar)>();
        var dur = new Dictionary<int, double>();
        double px = 24200;
        for (var i = 1; i <= bars; i++)
        {
            dur[i] = 20 + rnd.Next(0, 40);
            var open = px; px += rnd.NextDouble() * 10 - 5;
            var buy = rnd.Next(100, 900); var sell = rnd.Next(100, 900); var unk = rnd.Next(0, 50);
            fut[i] = new FuturesBar(i, dur[i], open, px, 13650, rnd.Next(-500, 500), buy, sell, unk, buy - sell, 1000 + i, 1010 + i,
                20 + rnd.NextDouble(), (rnd.NextDouble() - 0.5), dur[i], dur[i], rnd.Next(-300, 300), rnd.Next(500, 1500));
            var fd = new DepthBar(i, rnd.Next(1_000_000, 2_000_000), rnd.Next(1_000_000, 2_000_000), rnd.Next(5, 40), rnd.NextDouble() - 0.5, 10 + rnd.NextDouble(), rnd.Next(5, 40), rnd.Next(-200, 200), rnd.Next(300, 900));
            if (dropFuturesDepth?.Invoke(i) != true) fdepth[i] = fd;
            foreach (var k in Strikes)
                foreach (var call in new[] { true, false })
                {
                    var tok = call ? Ce(k) : Pe(k);
                    var b = rnd.Next(10, 400); var s = rnd.Next(10, 400); var u = rnd.Next(0, 30);
                    var d0 = (call ? 1 : -1) * (0.3 + 0.1 * rnd.NextDouble());
                    var row = new ContractBar(i, tok, call, 100 + rnd.NextDouble() * 5, 100 + rnd.NextDouble() * 5, b + s + u, rnd.Next(-100, 100), b, s, u, b - s, 5000, 5000 + rnd.Next(-50, 50),
                        0.15 + rnd.NextDouble() * 0.01, 0.15 + rnd.NextDouble() * 0.01, d0, d0 + (rnd.NextDouble() - 0.5) * 0.02, 3 + rnd.NextDouble(), 3 + rnd.NextDouble(),
                        2 + rnd.NextDouble(), rnd.NextDouble() - 0.5, dur[i], rnd.Next(-80, 80), rnd.Next(100, 400));
                    var depth = new DepthBar(i, rnd.Next(100_000, 200_000), rnd.Next(100_000, 200_000), rnd.Next(3, 30), rnd.NextDouble() - 0.5, 1 + rnd.NextDouble(), rnd.Next(3, 30), rnd.Next(-50, 50), rnd.Next(100, 300));
                    // every random draw happens BEFORE the drop decision, so dropping one row never changes any other row (a fixture that only removes what it says it removes)
                    if (dropContractRow?.Invoke(i, tok) == true) continue;
                    rows.Add(mutateRow is null ? row : mutateRow(i, tok, row)); odepth.Add((tok, depth));
                }
        }
        return new WindowSource(fut, fdepth, new ContractHistory(rows, dur), new DepthHistory(odepth), Listed, dur);
    }
}
