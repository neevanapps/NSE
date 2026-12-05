# D8: MicroDev5 formula comparison (no change approved; production unchanged)

Status: the production formula stays the primary research input. The alternative is described only; nothing is implemented as a column and no production code, version or stored row changes.
Note: an earlier readiness note in this branch called D8 "pending". The design document (`docs/TOP5_MICROSTRUCTURE_DESIGN.md`, section 3.3 and the owner response "Approve all", D2 to D9 as recommended) records formula A as the approved production contract, and production implements it. This comparison is therefore between production (A) and the alternative (B) that the design rejected.

## Exact current production formula (A)
Per distinct, coherent, valid five-level event (`Depth5Metrics.MicroDev5Proxy`, futures-depth5-v2 / options-depth5-v2):
`MicroDev5 = ((Ask1 - Bid1) / 2) x ((Qb - Qa) / (Qb + Qa))`, Qb and Qa = sums of the bid and ask quantities of levels 1 to 5 (non-empty levels). Null if the book is not valid or Qb + Qa is not positive.
Per bar the sidecar stores the EVENT sum `MicroDev5EventSum`, the count `ValidMicroDev5Events` and `Tob5EventSum` (sum of `(Qb-Qa)/(Qb+Qa)`). The value is `MicroDev5EventSum / ValidMicroDev5Events` (price units); the ratio is `Tob5EventSum / events x 100`.
Windows pool sums and counts (ratio of sums); Dashboard AVG rows weight by event count. At one level it equals the Level-1 MicroDev (half spread x TOB), so units and scale are shared with the stored L1 value. Raw positive = bid-heavy; display is inverted once at render time.

## Proposed alternative (B, from the design document, rejected there)
`B = ((Va - Vb) / 2) x ((Qb - Qa) / (Qb + Qa))` with Vb and Va the quantity-weighted average prices of the five bid and five ask levels (it equals Micro5 - Mid5). Same Tob5, different width.

## Comparison
| Aspect | A (production) | B (alternative) |
|---|---|---|
| width factor | best-level half spread (the quoted touch) | depth-VWAP half width (dispersion of the five levels) |
| sign | sign of Tob5 | same sign as A for the same book, always |
| units | price points (INR) | price points (INR) |
| numerator / denominator in a window | sum of per-event values / event count (mean per event) | same structure would apply |
| magnitude | anchored to the quoted spread | design worked examples: B/A between 1.4 and 23 (synthetic books, arithmetic only); dominated by deep-level price spread, a book-slope concept, noisy for sparse option books |
| relation to Depth L5 | MicroDev5 is approximately HS1 x Depth L5 for futures; largely redundant next to Tob5 and Depth L5 (stated limitation in the design) | similar redundancy, larger magnitude |

## Event-weighted versus time-weighted
Production v2 is EVENT based: each distinct valid snapshot counts once, no elapsed time anywhere (`MicroDev5EventSum / events`). The v1 variants (`Tob5TimeWeighted`, `MicroDev5TimeWeighted`, weighted by `Depth5UsableSeconds`) remain stored and are exported in dataset v3 only under separate `tw_` names. Event weighting gives a burst of quote updates more weight than a quiet period; time weighting weights by how long a book state persisted. Depth L5 stays event based (notional sums over events); it is not replaced by a time-weighted calculation anywhere in dataset v3.

## Units and denominators
A: numerator = sum of per-event price-unit values, denominator = event count; ratio numerator = sum of Tob5, denominator = event count (x 100). B would need the same denominators but a different numerator width.
A time-weighted variant would use usable seconds as the denominator (legacy v1).

## Impact on existing values
Not measured on real data: no authorized real development session was run in this task (see `SESSION_METRIC_AVAILABILITY_MATRIX.md`). On books with a tight touch and spread-out deeper levels B would be several times larger than A with the same sign; on wide-touch, tight-depth books they are similar. A real-data comparison needs an owner-approved run of the exporter over the frozen development sessions plus an experimental column computed offline from the raw five-level books.

## Dashboard parity
A is what the Dashboard and the stored sidecar show (after the single display inversion). Any value built from B would not reproduce a stored or displayed value and could not be reconciled against the Dashboard or production logs. Dataset v3 therefore exports only A as the primary input and the `tw_` legacy values as comparison.

## Additional production recording
A: none (already recorded per bar). B: the sidecar does not record Va and Vb, so B cannot be rebuilt from stored sidecar rows. It can be computed offline from the raw five-level books of the recorded ticks (development sessions retain them), by replaying the same event stream; for live use it would need new sidecar columns (a new metric version). Time-weighted A needs nothing (stored as v1).
If an experimental B is ever added it must be named distinctly (for example `microdev5_proxy_b_exp`), versioned separately and never replace A.
