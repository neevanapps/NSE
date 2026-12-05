using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>
/// nifty_&lt;date&gt;_premium_band_coverage.csv (BACKTEST_RULES rule 8): per bar, for CE and PE separately, how many recorded contracts could be bought at a premium of 100-150 using ONLY the quote known at
/// the bar end, which one is closest to 125, and why none exists when none does.
/// <para>A contract is eligible when (a) its last two-sided quote at/before the bar end has an ask in [100, 150], (b) that quote is at most 5 s old (the existing option-quote freshness convention,
/// <c>OptionsSupplementalBar.QuoteFreshnessSeconds</c>) and (c) the latest tick of the contract at/before the bar end is itself two-sided. Closest to 125 = smallest |ask - 125|, ties to the lower strike.
/// No fallback contract is ever substituted.</para>
/// </summary>
public static class PremiumBand
{
    public const double Low = 100d;
    public const double High = 150d;
    public const double Target = 125d;

    public static readonly string[] Header =
    {
        "session_date", "bar_id", "bar_seq", "end_ist",
        "ce_recorded", "ce_eligible", "ce_closest_token", "ce_closest_strike", "ce_closest_bid", "ce_closest_ask", "ce_closest_quote_age_s", "ce_none_reason", "ce_n_no_quote", "ce_n_stale", "ce_n_one_sided_now", "ce_n_ask_below_100", "ce_n_ask_above_150", "ce_n_in_band_but_stale", "ce_n_in_band_but_one_sided_now",
        "pe_recorded", "pe_eligible", "pe_closest_token", "pe_closest_strike", "pe_closest_bid", "pe_closest_ask", "pe_closest_quote_age_s", "pe_none_reason", "pe_n_no_quote", "pe_n_stale", "pe_n_one_sided_now", "pe_n_ask_below_100", "pe_n_ask_above_150", "pe_n_in_band_but_stale", "pe_n_in_band_but_one_sided_now",
    };

    public static CsvTable Build(Collected col, IReadOnlyList<BarCtx> ctxs, Dictionary<(int Bar, string Token), OptionLong.ContractBarFacts> facts)
    {
        var table = new CsvTable { Header = Header };
        foreach (var c in ctxs)
        {
            var cells = new List<object?> { col.Freeze.TradeDate, c.BarId, c.Bar.BarSeq, Fmt.Ist8601(c.Bar.EndAvailableAtUtc) };
            foreach (var side in new[] { OptionType.Call, OptionType.Put })
            {
                var mine = facts.Where(kv => kv.Key.Bar == c.Bar.BarSeq && kv.Value.Contract.OptionType == side).Select(kv => kv.Value).ToList();
                int noQuote = 0, stale = 0, oneSided = 0, below = 0, above = 0, inBandStale = 0, inBandOneSided = 0;
                var eligible = new List<(OptionLong.ContractBarFacts F, double Age)>();
                foreach (var f in mine)
                {
                    if (f.MidEnd is not { } q)
                    {
                        noQuote++;
                        continue;
                    }

                    var age = (c.Bar.EndAvailableAtUtc - q.At).TotalSeconds;
                    var inBand = q.Ask is >= Low and <= High;
                    if (!f.FreshQuote)
                    {
                        stale++;
                        if (inBand)
                        {
                            inBandStale++;
                        }

                        continue;
                    }

                    if (!f.LatestTwoSided)
                    {
                        oneSided++;
                        if (inBand)
                        {
                            inBandOneSided++;
                        }

                        continue;
                    }

                    if (q.Ask < Low)
                    {
                        below++;
                    }
                    else if (q.Ask > High)
                    {
                        above++;
                    }
                    else
                    {
                        eligible.Add((f, age));
                    }
                }

                var best = eligible.OrderBy(x => Math.Abs(x.F.MidEnd!.Value.Ask - Target)).ThenBy(x => x.F.Contract.Strike).Cast<(OptionLong.ContractBarFacts F, double Age)?>().FirstOrDefault();
                string? reason = null;
                if (best is null)
                {
                    reason = mine.Count == 0 ? "no_recorded_contract_of_side"
                        : inBandStale > 0 ? "in_band_but_stale"
                        : inBandOneSided > 0 ? "in_band_but_one_sided_now"
                        : below + above > 0 ? "outside_recorded_strikes"
                        : "no_usable_quote";
                }

                var q2 = best?.F.MidEnd;
                cells.AddRange([mine.Count, eligible.Count, best?.F.Contract.Token, best?.F.Contract.Strike, q2?.Bid, q2?.Ask, best?.Age, reason, noQuote, stale, oneSided, below, above, inBandStale, inBandOneSided]);
            }

            table.Rows.Add(cells.Select(Fmt.Cell).ToArray());
        }

        return table;
    }
}
