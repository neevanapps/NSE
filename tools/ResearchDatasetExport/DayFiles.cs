using System.Globalization;
using System.Text;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Domain.Enums;

namespace ResearchDatasetExport;

/// <summary>The per-date carry-over files of v1: partial bar, as-of boundary quotes, coverage and the volume-calibration inputs.</summary>
public static class DayFiles
{
    private static readonly string[] BoundaryHeader =
    {
        "session_date", "boundary", "boundary_ist", "token", "trading_symbol", "side", "strike", "expiry", "lot_size", "last_completed_bar_seq", "last_completed_bar_end_ist",
        "has_tick", "latest_tick_available_ist", "latest_tick_exchange_ts_ist", "latest_tick_received_utc", "latest_tick_age_s", "latest_book_state", "latest_bid", "latest_ask", "latest_bid_qty", "latest_ask_qty", "latest_last_price",
        "quote_missing", "quote_available_ist", "quote_exchange_ts_ist", "quote_received_utc", "quote_age_s", "bid", "ask", "bid_qty", "ask_qty", "mid",
        "last_trade_price", "last_trade_ts_ist", "last_trade_age_s", "oi", "oi_ts_ist", "oi_age_s",
    };

    private static readonly string[] PartialHeader =
    {
        "session_date", "partial_seq", "complete", "quantity", "q", "remaining_to_complete", "start_ist", "last_event_ist", "open", "high", "low", "close", "vwap", "trade_updates",
        "strict_buy_vol", "strict_sell_vol", "strict_unknown_vol", "enriched_buy_vol", "enriched_sell_vol", "enriched_unknown_vol", "first_source_tick_id", "last_source_tick_id", "note",
    };

    public static readonly string[] CalibrationHeader =
    {
        "session_date", "interval_start_ist", "interval_end_ist", "exact_volume_0930_1500", "trade_updates_0930_1500", "q", "interval_volume_over_q", "volume_before_0930_since_open", "volume_1500_to_1530",
        "volume_after_1530_not_exported", "completed_bars_total", "partial_quantity_at_end", "minutes_total", "minutes_with_futures_ticks", "minutes_with_trades", "longest_futures_tick_gap_s", "complete_minute_coverage", "endpoint_rule",
    };

    private static void WriteTable(string path, IEnumerable<string> header, IEnumerable<object?[]> rows)
    {
        var t = new CsvTable { Header = header.ToList() };
        foreach (var r in rows)
        {
            t.Rows.Add(r.Select(Fmt.Cell).ToArray());
        }

        Infra.WriteText(path, t.ToCsv());
    }

    /// <summary>Writes partial_bar and boundary_quotes; returns the boundary rows (for coverage) and the calibration row.</summary>
    public static (List<object?[]> Boundary, object?[] Calibration) Write(ExportResult r, string outDir, string date)
    {
        var col = r.Collected;
        var freeze = col.Freeze;
        var day = freeze.TradeDate;
        var q = freeze.Definition.BaseBarVolume;
        var open = freeze.OpenUtc;
        var (full, partial, accepted, intervalStart, lastAt) = Tape.Allocate(col.Futures, open, q);
        var bars = r.Contexts.Select(c => c.Bar).ToList();

        WriteTable(Path.Combine(outDir, $"nifty_{date}_partial_bar.csv"), PartialHeader, new[]
        {
            new object?[]
            {
                date, bars.Count + 1, false, partial?.Volume ?? 0, q, q - (partial?.Volume ?? 0), Fmt.Ist8601(partial?.Start ?? intervalStart), Fmt.Ist8601(lastAt),
                partial?.Open, partial?.High, partial?.Low, partial?.Close, partial is { Volume: > 0 } ? partial.PriceVolume / partial.Volume : null, partial?.Updates ?? 0,
                partial?.StrictBuy ?? 0, partial?.StrictSell ?? 0, partial?.StrictUnknown ?? 0, partial?.EnrichedBuy ?? 0, partial?.EnrichedSell ?? 0, partial?.EnrichedUnknown ?? 0, partial?.FirstId, partial?.LastId,
                "INCOMPLETE session-end remainder: kept for volume reconciliation only; it is NOT in the completed-bar files and must not enter any strategy input",
            },
        });

        var boundaryRows = new List<object?[]>();
        var recorded = OptionLong.Recorded(col);
        foreach (var (label, boundary) in new[] { ("09:30:00", Infra.IstTime(day, 9, 30)), ("15:00:00", Infra.IstTime(day, 15, 0)) })
        {
            var lastBar = bars.LastOrDefault(b => b.EndAvailableAtUtc <= boundary);
            foreach (var o in recorded)
            {
                var s = col.OptionSeries[o.Token];
                var i = s.LastAtOrBefore(boundary);
                var latest = i >= 0 ? s.Ticks[i] : (TickRec?)null;
                TickRec? twoSided = null;
                for (var k = i; k >= 0; k--)
                {
                    if (s.Ticks[k].TwoSided)
                    {
                        twoSided = s.Ticks[k];
                        break;
                    }
                }

                TickRec? lastTrade = null;
                for (var k = i; k >= 0; k--)
                {
                    if (s.Ticks[k].TradeVol > 0)
                    {
                        lastTrade = s.Ticks[k];
                        break;
                    }
                }

                var oi = s.OiAtOrBefore(boundary);
                boundaryRows.Add(new object?[]
                {
                    date, label, Fmt.Ist8601(boundary), o.Token, o.TradingSymbol, o.OptionType == OptionType.Call ? "CE" : "PE", o.Strike, o.ExpiryDate, o.LotSize,
                    lastBar?.BarSeq, lastBar is null ? null : Fmt.Ist8601(lastBar.EndAvailableAtUtc),
                    latest is not null, latest is { } a1 ? Fmt.Ist8601(a1.At) : null, latest is { } a2 ? Fmt.Ist8601(a2.Exch) : null, latest is { } a3 ? Fmt.Utc8601(a3.Recv) : null, latest is { } a4 ? (boundary - a4.At).TotalSeconds : null,
                    latest?.BookState, latest?.Bid, latest?.Ask, latest?.BidQty, latest?.AskQty, latest?.Last,
                    twoSided is null, twoSided is { } b1 ? Fmt.Ist8601(b1.At) : null, twoSided is { } b2 ? Fmt.Ist8601(b2.Exch) : null, twoSided is { } b3 ? Fmt.Utc8601(b3.Recv) : null, twoSided is { } b4 ? (boundary - b4.At).TotalSeconds : null,
                    twoSided?.Bid, twoSided?.Ask, twoSided?.BidQty, twoSided?.AskQty, twoSided?.Mid,
                    lastTrade?.Last, lastTrade is { } c1 ? Fmt.Ist8601(c1.At) : null, lastTrade is { } c2 ? (boundary - c2.At).TotalSeconds : null, oi?.Oi, oi is { } c3 ? Fmt.Ist8601(c3.At) : null, oi is { } c4 ? (boundary - c4.At).TotalSeconds : null,
                });
            }
        }

        WriteTable(Path.Combine(outDir, $"nifty_{date}_boundary_quotes.csv"), BoundaryHeader, boundaryRows);

        // volume calibration inputs (as in v1): events with availability in (09:30:00, 15:00:00]
        var fut = col.Futures;
        var t0930 = Infra.IstTime(day, 9, 30);
        var t1500 = Infra.IstTime(day, 15, 0);
        var t1530 = Infra.IstTime(day, 15, 30);
        var inWindow = fut.Ticks.Where(t => t.At > t0930 && t.At <= t1500).ToList();
        var intervalVolume = inWindow.Sum(t => t.TradeVol);
        var updates = inWindow.Count(t => t.TradeVol > 0);
        var before0930 = fut.Ticks.Where(t => t.At >= open && t.At <= t0930).Sum(t => t.TradeVol);
        var to1530 = fut.Ticks.Where(t => t.At > t1500 && t.At <= t1530).Sum(t => t.TradeVol);
        var after1530 = fut.Ticks.Where(t => t.At > t1530).Sum(t => t.TradeVol);
        var minutesWithTicks = inWindow.Select(t => (int)Math.Ceiling((t.At - t0930).TotalMinutes)).Distinct().Count();
        var minutesWithTrades = inWindow.Where(t => t.TradeVol > 0).Select(t => (int)Math.Ceiling((t.At - t0930).TotalMinutes)).Distinct().Count();
        double longest = 0;
        var prev = t0930;
        foreach (var t in inWindow)
        {
            longest = Math.Max(longest, (t.At - prev).TotalSeconds);
            prev = t.At;
        }

        longest = Math.Max(longest, (t1500 - prev).TotalSeconds);
        var calibration = new object?[]
        {
            date, "09:30:00", "15:00:00", intervalVolume, updates, q, intervalVolume / (double)q, before0930, to1530, after1530, bars.Count, partial?.Volume ?? 0,
            330, minutesWithTicks, minutesWithTrades, longest, minutesWithTicks >= 330,
            "events with availability in (09:30:00.000, 15:00:00.000] IST: the upper endpoint is included, the lower endpoint belongs to the pre-09:30 side; derived from event allocations (cumulative futures trade volume), not from the last completed bar",
        };
        _ = full;
        _ = accepted;
        return (boundaryRows, calibration);
    }

    public static string Pct(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return "n/a";
        }

        var rank = p / 100d * (sorted.Count - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return (sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo)).ToString("0.###", CultureInfo.InvariantCulture);
    }

    public static void WriteCoverage(ExportResult r, string outDir, string date, List<object?[]> boundaryRows)
    {
        var wide = r.Wide;
        var cov = new List<object?[]>();
        for (var j = 0; j < r.Columns.Count; j++)
        {
            var nonEmpty = wide.Rows.Count(row => row[j].Length > 0);
            cov.Add(new object?[] { date, "wide_column", r.Columns[j].Name, wide.Rows.Count, nonEmpty, wide.Rows.Count - nonEmpty, wide.Rows.Count == 0 ? null : nonEmpty / (double)wide.Rows.Count, r.Columns[j].Missing });
        }

        var longRows = r.ContractBars.Rows;
        var header = r.ContractBars.Header.ToList();
        int Hx(string name) => header.IndexOf(name);
        var quoteMissing = longRows.Count(row => row[Hx("quote_missing_end")] == "true");
        var ages = longRows.Select(row => row[Hx("quote_age_end_s")]).Where(x => x.Length > 0).Select(x => double.Parse(x, CultureInfo.InvariantCulture)).OrderBy(x => x).ToList();
        var fresh = ages.Count(a => a <= 5d);
        var freeze = r.Collected.Freeze;
        cov.Add(new object?[] { date, "long_rows", "contract-bar rows", longRows.Count, longRows.Count, 0, 1d, "bars x recorded weekly contracts" });
        cov.Add(new object?[] { date, "long_quote", "rows with an observed two-sided quote at the bar end (any age)", longRows.Count, longRows.Count - quoteMissing, quoteMissing, (longRows.Count - quoteMissing) / (double)Math.Max(1, longRows.Count), "missing = no two-sided quote observed by the boundary; exposed as empty, never replaced by LTP/mid" });
        cov.Add(new object?[] { date, "long_quote_fresh", "rows whose last observed two-sided quote is <= 5 s old (descriptive; no freshness filter was applied to the export)", longRows.Count, fresh, longRows.Count - fresh, fresh / (double)Math.Max(1, longRows.Count), "age percentiles: p50 " + Pct(ages, 50) + " s, p90 " + Pct(ages, 90) + " s, max " + Pct(ages, 100) + " s" });
        cov.Add(new object?[] { date, "long_depth", "rows with a five-level book at/before the bar end", longRows.Count, longRows.Count(row => row[Hx("depth_bid_qty_l1")].Length > 0), longRows.Count(row => row[Hx("depth_bid_qty_l1")].Length == 0), longRows.Count(row => row[Hx("depth_bid_qty_l1")].Length > 0) / (double)Math.Max(1, longRows.Count), "depth from the frozen raw rows; a row without a snapshot stays empty" });
        var bandOk = r.Contexts.Count(c => c.Band.Call is not null && c.Band.Put is not null);
        cov.Add(new object?[] { date, "baskets", "bars with the changing ATM+-2 band available", r.Contexts.Count, bandOk, r.Contexts.Count - bandOk, bandOk / (double)Math.Max(1, r.Contexts.Count), "band members missing in the recorded universe or unavailable at that time are listed in basket_constituents (note column)" });
        var comps = (freeze.ResidualAnchor?.Calls.Count ?? 0) + (freeze.ResidualAnchor?.Puts.Count ?? 0);
        cov.Add(new object?[] { date, "baskets", "fixed 09:30 residual basket components", 10, comps, 10 - comps, comps / 10d, freeze.ResidualAnchor is null ? "anchor not built (futures or option quotes not fresh at 09:30)" : "anchor frozen by the engine at the first input after 09:30:00" });
        cov.Add(new object?[] { date, "boundary", "09:30 / 15:00 snapshot rows with a two-sided quote", boundaryRows.Count, boundaryRows.Count(row => !(bool)row[22]!), boundaryRows.Count(row => (bool)row[22]!), boundaryRows.Count(row => !(bool)row[22]!) / (double)Math.Max(1, boundaryRows.Count), "missing quotes stay missing" });
        var pb = r.PremiumBandTable;
        foreach (var side in new[] { "ce", "pe" })
        {
            var ix = pb.Header.ToList().IndexOf($"{side}_eligible");
            var has = pb.Rows.Count(row => int.Parse(row[ix], CultureInfo.InvariantCulture) > 0);
            cov.Add(new object?[] { date, "premium_band", $"bars with at least one {side.ToUpperInvariant()} contract whose ask is within 100-150 (fresh two-sided quote)", pb.Rows.Count, has, pb.Rows.Count - has, has / (double)Math.Max(1, pb.Rows.Count), "reasons per bar in nifty_<date>_premium_band_coverage.csv" });
        }

        var fs = r.FixedStrikeTable;
        var fix = fs.Header.ToList().IndexOf("auto_strike");
        var fixPresent = fs.Rows.Count(row => row[fix].Length > 0);
        cov.Add(new object?[] { date, "fixed_strike", "bars with an Auto-Follow strike", fs.Rows.Count, fixPresent, fs.Rows.Count - fixPresent, fixPresent / (double)Math.Max(1, fs.Rows.Count), "first bars have no centre strike until the band is available" });
        var f0 = fs.Header.ToList().IndexOf("f0930_strike");
        var f0Present = fs.Rows.Count(row => row[f0].Length > 0);
        cov.Add(new object?[] { date, "fixed_strike", "bars with the 09:30 frozen strike", fs.Rows.Count, f0Present, fs.Rows.Count - f0Present, f0Present / (double)Math.Max(1, fs.Rows.Count), "defined only for bars ending after the 09:30 anchor was frozen" });
        WriteTable(Path.Combine(outDir, "coverage.csv"), new[] { "session_date", "scope", "item", "total", "available", "missing", "share_available", "note" }, cov);
    }
}
