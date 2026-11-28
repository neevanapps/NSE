# Paper execution: Level-1 quantity limitation (known, unchanged)

Status 2026-11-28: **the execution model is unchanged.** Depth-aware paper fills are not implemented. The daily loss limit, stops, strategy thresholds and position sizing are unchanged.

## What a paper fill does today

| Fill | Price | Displayed quantity |
|---|---|---|
| Entry | best ask + 0.10 | not checked: the whole order fills |
| Partial exit | best bid − 0.10 | not checked |
| Full exit (opposite signal, stop, risk, protective, terminal) | best bid − 0.10 | not checked |

* `fillMode: AllOrNone` only forbids partial fills. It never compares the order with the size on the book; the displayed quantity is recorded as evidence only.
* Execution reads Level 1 only. Levels 2 to 5 do not take part in any fill.

## Consequence

A paper order larger than the best level is filled in full at the best price plus or minus the fixed slippage. A real order could fill at a worse average price, fill partly, or not fill. **Paper results can therefore be better than achievable results, and more so for larger orders and thinner strikes.** Several strategies filling on the same tick each assume the same displayed quantity.

## Measured on the replay of 2026-11-23

From the diagnose report taken during the run (about 11:11 wall time; later trades are not included): 12 entry fills were all best ask + 0.10, and **2 of 20 fills were larger than the best level**. Both were the two AVG5 strategies on the 25700 PE at tick 287317192. A usable five-level book covered them (volume-weighted price 129.775 over two levels). One day at the configured size is not an estimate of the long-run rate.

## When reading paper results

Treat net P&L as an upper-leaning estimate. Before any real-money consideration, fills need a quantity-aware rule (a separate proposal exists and needs the owner's decisions) and new execution certification.
