# ResearchAnalysis (research only; no production dependency)

Offline Python package for the composite market-state research. Reads the frozen Dataset V3 through a loader that fails closed (mandatory eligibility mask v2, dataset identity and per-file hashes, authorized sessions only). Does not touch production, sealed sessions or any database.

Requirements: Python 3.12, pandas, numpy, scipy, matplotlib.

## Validate (repeatable)
```powershell
.\validate.ps1                       # Python unit tests
.\validate.ps1 -Artifact <file>      # plus calibration artifact hash/schema check
.\validate.ps1 -Full                 # plus the C# Research export tests
```
Equivalent without PowerShell: `python -W ignore -m unittest discover -s tests`.

## Modules
`nsr/eligibility.py` rules v2 (receipt gaps, catch-up, recorded exclusions) | `nsr/build_mask.py` mask sidecar | `nsr/loader.py` fail-closed loader | `nsr/normalize.py` | `nsr/composite.py` chronological calibration, composite, pressure, agreement | `nsr/artifact.py` calibration artifact build/validate.

## Phase 1 and refinement scripts (outputs under the dataset's `research_phase1*` folders)
`phase1_distributions.py`, `phase1_redundancy.py`, `phase1_normalization.py`, `phase1_composite.py` (Phase 1, preserved) | `phase1r_scores.py`, `phase1r_extras.py`, `phase1r_activity.py`, `phase1r_artifact.py`, `phase1r_charts.py` (refinement, run in this order after Phase 1).
Set `NSR_BASE` to relocate the data root.
