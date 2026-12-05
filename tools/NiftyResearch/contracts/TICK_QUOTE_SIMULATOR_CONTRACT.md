# Tick-quote long-option simulator - FROZEN INTERFACE AND EXECUTION CONTRACT (not implemented)

Status: interface frozen for review (NSE-SIM-CONTRACT/1). **No implementation exists or is authorised.** Nothing here changes the V2 paper engine,
strategy JSON or any production behaviour. The simulator is a later, separately approved phase; the prediction-only cycle never calls it.

## 1. Purpose and boundary
Answer one question after (and only after) an underlying-direction prediction has survived its registered screen:
*"Could a NIFTY option BUYER have been filled and exited at realistic executable quotes?"* It never optimises P&L, never selects among parameters
by outcome, and never runs on Intermediate/Forward partitions without a separate written approval of that evaluation.

## 2. Subcommand contract: `simulate-long-options`
Inputs (all required, all hashed into the output):
| input | rule |
|---|---|
| `registration_ref` | `reg_hash` of a hypothesis whose prediction stage is COMPLETED in the ledger; refused otherwise |
| `signals` | file of (session, decision `AvailableAt`, direction CE/PE) produced by the registered rule, uncapped; capped variants are reported separately |
| `partition` | `development` unless an approval id for another partition is supplied |
| `entry_rule` | `rule8-ask-100-150`: long CE/PE, exact token + expiry, **available ask in [100,150]** at the decision instant, premium-proximity-to-125 then centre-distance then strike then token ranking (V2 rank rule) |
| `exit_rule_set` | registered before the run; compared at the **same entries** before any sequential simulation |
| `cost_model` | brokerage/taxes/charges table version id; no cost omission |
| `tick_source` | exact-token tick-quote export (see 4); hash recorded |

Outputs: per-decision execution record, per-session results, union-time occupancy, uncapped vs capped (<=5 fills/IST day) results, a **fill-feasibility
report**, the hashes of every input, and an explicit NO EDGE result when warranted.

## 3. Execution assumptions (frozen)
* **Instrument identity**: exact token and expiry chosen at decision time and held to exit. No moving-strike splicing.
* **Quote validity**: a quote is usable only if its timestamp is <= the decision instant, age <= `maxQuoteAgeMs` (2000), bid>0, ask>bid, and spread <= 2% of ask
  (V2: `maxSpread` fraction 0.02). Rows without a trusted per-field timestamp are unavailable, not interpolated. Stale depth is never merged with L1.
* **Latency**: `latencyMs = 0` is the V2 configuration. The simulator must also run a **sensitivity set** {0, 250, 500, 1000} ms where the order becomes
  live at decision + latency and fills use quotes at or after that instant. Reporting only latency 0 is not acceptable.
* **Entry fill**: a BUY limit at the ask observed at order-live time (+ slippage 0.1 as in V2). It fills at the **first later valid executable quote at
  or below the limit** within the order lifetime. The lifetime is **60,000 ms and is NOT extended to improve fills**.
* **Exit**: SELL_TO_CLOSE at the bid of the first valid quote at/after the exit instant (minus slippage 0.1). Terminal flat time is parameterised
  (V2 attempts 15:00; research closure 15:10); both are reported and labelled.
* **Liquidity**: quantity is the lot size (65). A fill is feasible only if displayed quantity at the quote is >= the order quantity; partial fills are not
  assumed. Absent depth quantity => infeasible, not assumed deep.
* **LTP is not a trade marker for options** (43-59% of option rows have LTP outside L1). Fills never use LTP.
* **No lookahead**: strike/token selection uses only data with `AvailableAt <= decision`. The exit rule may use only information available at the time.

## 4. Fill-feasibility semantics (what this simulator must NOT claim)
Two distinct quantities are always reported separately and never conflated:
1. **Quote eligibility** - a valid, fresh, in-band, sufficiently liquid quote existed at the decision instant (observed 100% at tick level on 8 sessions).
2. **Executable fill** - the limit actually became marketable within the 60 s order life at a valid quote with sufficient size.
**100% eligible-quote availability does not imply 100% executable fills.** The simulator must report `eligible`, `order_live`, `marketable_within_life`,
`filled`, and the reason code of every non-fill, so the V2 bar-coupled expiry finding (52.6% bar-level vs 100% tick-level eligibility) is never read as a fill rate.

## 5. Data requirements
Exact-token tick quotes with per-row receipt time; option instrument master for expiry/lot; the frozen Fixed13650 bars only as the *decision clock*.
Production metric values are inputs, not recomputed. A session lacking a trusted quote stream is excluded and listed, never imputed.

## 6. Determinism and provenance
Same inputs => identical output hash. Output records the simulator version, cost-model id, input hashes, partition, approval id (if any), and
the tool-ledger registration it executes. Results are append-only in the ledger.

## 7. Explicit non-goals
No change to the V2 paper engine, order lifetime, risk values, strategy JSON, broker routing; no DB writes; no live/paper activation; no parameter search.
