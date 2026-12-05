# Research session eligibility and recorded exposure

Authority: ADR-004 (`NiftyResearcher/docs/decisions/ADR-004-sealed-from-2026-10-05.md`, owner-accepted 2026-11-24), `NiftyResearcher/config/holdout.json`
(`discovery_through` 2026-10-01, `sealed_from` 2026-10-05), mandate section 16 (`docs/NSE_EDGE_DISCOVERY_MANDATE.md`) and the research manifest of
`D:\Projects\Research-data\nifty_research_v1` (`nifty-research-dataset-manifest/1`). This file records what exists; it reclassifies nothing.

## How the exporter decides (single source of truth)
`ResearchDatasetExport` authorizes a session only if the manifest named by `NSE_RESEARCH_MANIFEST` lists it in `partitions.development`. Deny by default:
- not listed (including every session the manifest does not know), intermediate validation, forward validation candidates, restricted sessions: refused before any tick is read;
- missing, unreadable, malformed manifest, empty `development` list, governance dates different from ADR-004, a development date after 2026-10-01, or a session in two partitions: nothing is authorized (an empty list never means "unrestricted");
- there is no sealed-date list and no environment override.
The real manifest was checked (metadata only): 15 development sessions, last 2026-10-01, no overlaps; 2026-11-30, 12-01, 12-03, 12-04 appear in no partition.

## Metadata sufficiency
The manifest is sufficient to authorize **development** exports. It is NOT sufficient to authorize anything else:
- mandate 16.1 states `session_ledger` was never built, so non-exposure of 2026-10-12 onward is unprovable (classes `reserved_forward_incomplete_evidence`, `known_operational_exposure` for 11-04);
- no registry records prospective registration (before 09:15 IST) of new sessions, a strategy freeze, or an approved evaluation of a pre-registered hypothesis;
- the manifest has no entry for sessions after 2026-11-23.
To authorize any other session the owner must (a) add an approved manifest revision (ADR if governance dates move) listing the session in a named partition with its exposure class,
registration timestamp (before 09:15 IST for prospective sessions), the frozen pre-registered hypothesis and the approval reference, and (b) update `ResearchSessionRegistry` to honour that
new field in a reviewed change. Until then the exporter stays fail-closed.

## Recorded exposure of recent sessions (no classification changed)
| Session | Recorded exposure | Registry status |
|---|---|---|
| 2026-11-30, 2026-12-01 | Examined by the Level-5 availability audit (`docs/research/l5-audit-2026-12-01`, source `D:\NiftySignal\research\L5-audit\2026-12-01`), and 11-30 also by the Activity Dir Phase 3 research (`D:\NiftySignal\research\ActivityDir`). The audit looked at availability, parity and quality, not at predictive outcomes, but the sessions are exposed to exploratory examination and must be described that way. | Not in any manifest partition: denied by default. Authorized classification unchanged |
| 2026-12-03, 2026-12-04 | No recorded research examination found; eligibility unverified (the 4 Dec protective-exit investigation read production logs, not research datasets). | Not in any manifest partition: denied by default |
