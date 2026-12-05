# Local Qwen3-14B probes on the unchanged V2.2 input — results

**Verdict.** After repairing Ollama, `qwen3:14b-q4_K_M` **can ingest the unchanged V2.2 request** (no truncation, ~21k prompt tokens, 100 % in VRAM, 32,768 context) **but not quickly enough to leave the current simulation policy unchanged**: measured latency was **34–73 s per answer**, and under the policy that supersedes any answer that arrives after the next bar completes, roughly **17–24 % of the day's bars would be superseded**, including the very first request when thinking is on. Three of the six answers were also rejected by the existing V2.2 provenance/length rules. Six probes on three snapshots say nothing about trading quality.
Scope kept: no cloud call, no full-day run, no prompt/engine change, no model download; the Cerebras evidence and the cloud `HALT.json` are untouched. Raw data: `docs/evidence/llm-local-probe/`.

## 1. Repair (within scope)

Official `OllamaSetup.exe` (ollama.com → GitHub release asset, 1,578,560,904 bytes, sha256 `E78EA4FF…5A9E`, Authenticode **Valid**, signer Ollama Inc.), **same version 0.40.2** — a repair of the incomplete install, not an upgrade. Before: no `llama-server.exe`, no CUDA backend, models could not load. After: `llama-server.exe`, `cuda_v12`, `cuda_v13` present; server log `CUDA0 NVIDIA GeForce RTX 5060 Ti compute 12.0, 15.9 GiB total, 14.8 GiB available`; a model loads (`runner: llamacpp`). Unchanged: localhost-only binding, all server settings, all five model tags, every manifest and blob (names and sizes identical). Details: `repair-record.md`.

## 2. Configuration of the probes

- Model `qwen3:14b-q4_K_M` (14.8 B, Q4_K_M, digest `bdbd181c33f2…`), Ollama 0.40.2, request-scoped options only: `num_ctx` 32,768, `num_predict` 8,000, `temperature` 0, `seed` 20261009; the saved response schema passed as the chat `format`; system and user messages byte-for-byte as saved. `think` true or false (the only thinking control Qwen3 has here).
- **Not supported / remapped, recorded:** `reasoning_effort: low` (no equivalent; both `think` values probed), `max_completion_tokens` → `num_predict`, strict schema → constrained decoding (no strict flag), `stream:false` → streamed to measure first-token time, top_p/top_k left at model defaults.
- **A real input difference:** the local prompt token count is exactly **897 tokens lower** than the Cerebras-reported count for all three snapshots (19,445 vs 20,342; 20,875 vs 21,772; 20,884 vs 21,781). That is consistent with the schema text being part of the prompt on the Cerebras side but enforced only as a grammar locally, i.e. the local model never *reads* the schema (inference from the constant difference; not otherwise verified).
- Snapshots (fixed before the first probe): Run A of the V2.2 fresh runs — r0001 (b26), r0074 (b99), r0109 (b134; the last request). They contain memory written by the Cerebras model (r0001 has none); no Cerebras answer is reused as an answer.
- Probes were sequential, each with a 300 s hard timeout and a GPU-idle check after a timeout (never needed). Before each probe a tiny unrelated request was sent to try to reset the prompt cache (see §4).

## 3. Measurements (thinking on vs off kept separate)

Cold model load: **21.2 s** (aborted first attempt, model unloaded; 14,915 MiB GPU memory afterwards). In the sequence reported below the model was already resident (a 3.4 s load call), so all six probes are warm-model. Effective context read back from `/api/ps`: **32,768**; Ollama reports `size = size_vram = 14,373,334,547 B` (13.4 GiB incl. KV cache) → **0 % CPU offload**; GPU memory used 14.9–15.0 GiB of 16.3 GiB (about 1.1 GiB of that is the desktop), i.e. ≈ 1.3 GiB headroom. Server log: `truncated = 0` on every request.

| Probe | Prompt tok (local) | Output tok (incl. thinking) | Σ vs ctx | Prefill s (tok/s) | Decode tok/s | First token s | First content s | **Total s** | Next-bar window s | Before next bar? |
|---|---|---|---|---|---|---|---|---|---|---|
| 1 r0001, think **on** | 19,445 | 1,467 | 20,912 / 32,768 | 16.3 (1,193) | 29.2 | 21.1 | 48.3 | **66.6** | 43.3 | **NO** |
| 2 r0001, think off | 19,451 | 993 | 20,444 | 2.6\* | 32.2 | 3.1 | 3.1 | **34.0** | 43.3 | yes\* |
| 3 b99, think **on** | 20,875 | 1,731 | 22,606 | 17.3 (1,204) | 31.6 | 18.0 | 43.8 | **72.7** | 443.2 | yes |
| 4 b99, think off | 20,881 | 1,264 | 22,145 | 0.05\* | 31.6 | 0.6 | 0.6 | **40.5** | 443.2 | yes\* |
| 5 last (r0109), think **on** | 20,884 | 1,467 | 22,351 | 18.6 (1,124) | 31.7 | 18.7 | 38.4 | **65.0** | 100.2 | yes |
| 6 last (r0109), think off | 20,890 | 1,289 | 22,179 | 0.05\* | 31.7 | 0.7 | 0.7 | **41.4** | 100.2 | yes\* |

Worst case if the 8,000-token cap were used: 20.9k + 8,000 = 28.9k < 32,768, so the unchanged input and output allowance both fit.

## 4. The think-off numbers are optimistic (cache reuse)

Probes 2, 4 and 6 re-sent the same prompt as the probe immediately before them (only the think flag differs), and the llama.cpp prompt cache served almost all of it despite the intervening small request (prefill 0.05–2.6 s). A real simulation never sends the same prompt twice, so **their total times understate steady state**. Cold prefill was measured in the think-on probes at ~1,120–1,200 tok/s (16–19 s for ~20k tokens). Adding that to the think-off decode (≈ 1,000–1,300 tokens at ~32 tok/s) gives an **estimated ≈ 50–60 s steady-state for thinking off** (an estimate, not a measurement) versus **65–73 s measured for thinking on**. Only the system prompt (~6k tokens) is common to different requests, and no benefit from it appeared in probe 3 (full-speed prefill).

## 5. Policy check against bar timing

A response arriving after the next bar completes is superseded and its action is dropped. The windows for the three snapshots were 43.3 s, 443.2 s and 100.2 s. Across the day's 109 following-bar windows (b27–b135): 9 % are under 34 s, 17 % under 50 s, 23 % under 65 s, 24 % under 73 s, 38 % under 100 s. So at ~50–60 s (thinking off, estimated) about 17–20 % of bars, and at ~65–73 s (thinking on) about 23–24 %, would be superseded — versus **zero** superseded responses in the Cerebras runs (p50 latency ≈ 3 s). The first request (43.3 s window) already misses with thinking on. The set of assessed bars, and hence the experiment, would differ from the cloud runs.

## 6. Existing V2.2 checks on the six answers (no repair applied)

All six answers are well-formed JSON in the schema (constrained decoding). Under the existing validator (`probe-validate`, reference registry rebuilt from the windows of all ready bars up to the assessed bar):

| Probe | Result |
|---|---|
| 1 r0001 on | **valid** — `enter_ce`, `replace`; one diagnostic evidence-field error (“unknown field 'high' (bar b26)”) |
| 2 r0001 off | **provenance-rejected** — bar-field levels carried engine `ref_id`s, and b1 was cited although it was never supplied |
| 3 b99 on | **provenance-rejected** — level “b99 high” = 22570, actual high of b99 = 22578.1 |
| 4 b99 off | **valid** — `hold`, `maintain`; one counted inconsistency (repeated hypothesis differs from the standing one) |
| 5 last on | **valid** — `exit`, `invalidate`; one diagnostic evidence error (“unknown bar id 'b113'”) |
| 6 last off | **invalid** — `action_rationale` 401 characters (limit 400), two `ref` levels without a valid `ref_id`, one evidence value mismatch |

So 3 of 6 would have been accepted (2 of 3 with thinking on, 1 of 3 off), against a high acceptance rate in the Cerebras runs (Run A 105/109). Three snapshots are far too few to infer a rate or any decision quality; this is only a compatibility signal that the local model finds the provenance and length rules harder. The registry rebuild is slightly more lenient than a live run, never stricter.

## 7. Conclusions and recommendation

- **Fits and processes correctly:** yes — unchanged V2.2 input, ~21k tokens, no truncation, whole model on the GPU, schema respected, effective context 32,768.
- **Fast enough for the current policy:** **no.** Measured 34–73 s (≈ 50–60 s steady-state estimated for thinking off); one answer in six misses its own bar, and ≈ 17–24 % of the day's bars would be superseded.
- **Same experiment as the cloud:** no (different model and size, no reasoning-effort setting, schema not shown to the model, different acceptance behaviour).
- **Recommendation:** do not start a full-day local run under the unchanged policy. If a local run is still wanted, the decisions are yours: (a) accept superseding as the cost of local latency and label it a different experiment (thinking **off** is the only configuration with a chance on short bars, and even then marginal), (b) decide whether the schema text should be added to the local prompt (+897 tokens, +~1 s prefill, but a change of input), or (c) evaluate the smaller `qwen3:8b` (already installed; not tested, not authorised here). The GPU has ~1.3 GiB of VRAM headroom at this context, so larger contexts or models will not fit.
- **Adapter work for a full local simulation:** an `IInferenceSource` for the Ollama chat API (stream, `think`, `format`, request-scoped options), token accounting from `prompt_eval_count`/`eval_count`, effective-context verification with a refusal to truncate, provider-specific run state/halt separate from the cloud one, capture of the `thinking` field, and explicit treatment of prompt-cache effects in latency.

## 8. Notes on the first attempt and commits

The first run of the harness stopped after 10 s because my script's socket timeout expired while Ollama was still prefilling (a harness defect, not a model failure); it was fixed so the header wait follows the 5-minute probe timeout and the whole sequence was rerun. The aborted attempt is kept as evidence (`attempt1-harness-header-timeout/`; its 21.2 s cold load is the only true cold-load measurement). Tooling (`tools/local_probe/probe_ollama.py`, the offline `probe-validate` command) is committed separately from this documentation. CP6.2 remains paused.
