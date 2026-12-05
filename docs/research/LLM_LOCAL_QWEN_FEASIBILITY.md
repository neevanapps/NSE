# Local Qwen feasibility check for the unchanged V2.2 workload

**Verdict: the installed local runtime cannot start any model right now, so no probe was run and nothing about local speed, memory or answer quality was measured. The hardware and the model files are plausible for a 14B Q4 model, but the unchanged V2.2 workload is not demonstrated and, on the preconditions below, is unlikely to meet the shorter bar deadlines.**
Scope kept: no cloud call, no download, no upgrade or repair, no change to Ollama settings, prompt, schema, engine or any Cerebras artifact. The cloud halt marker `artifacts/llm/2026-10-09-v22b/HALT.json` and Run B's `experiment-status.json` are untouched, and run state stays provider-specific. Raw command output: `docs/evidence/llm-local-feasibility/inventory.txt`.

## 1. Hardware, runtime and model identity

| Item | Observed |
|---|---|
| GPU | NVIDIA GeForce RTX 5060 Ti, 16,311 MiB VRAM (≈ 1.1 GiB in use by the desktop), driver 610.88 (CUDA UMD 13.3), WDDM |
| CPU / RAM | Intel Core i5-14600K, 14 cores / 20 threads; 34,124,976,128 bytes = 31.8 GiB system RAM |
| Runtime | Ollama 0.40.2 (`ollama.exe` dated Oct 8), server `127.0.0.1:11434`, `OLLAMA_CONTEXT_LENGTH=0`, flash attention off, KV-cache type default (f16), parallel 1, keep-alive 5 min |
| Installed Qwen models | `qwen3:14b-q4_K_M` (id `bdbd181c33f2`, 9.3 GB) and `qwen3-14b-trading:latest` (id `bbbfacc47b9f`, 9.3 GB) — **both use the same weights blob** `sha256-a8cc1361f3145dc01f6d77c6c82c9116b9ffe3c97b34716fe20418455876c40e` (9,276,184,896 bytes; recomputed hash equals the file name, so the file is intact). Also present: `qwen3:8b`, `deepseek-r1:14b`, `mistral-small`. |
| Exact model | architecture `qwen3`, 14.8 B parameters, quantization **Q4_K_M** (GGUF file_type 15), 40 layers, 40 attention heads / 8 KV heads, embedding 5120, RoPE base 1e6 |
| `qwen3-14b-trading` | Same weights with a custom Modelfile: temperature 0, top_p 0.1, top_k 20, **num_ctx 8192, num_predict 500**. |

## 2. Context and structured output

- **Supported maximum (GGUF metadata, `qwen3.context_length`): 40,960 tokens.** This is the model file's declared limit, not what Ollama allocates.
- **Configured context:** `qwen3:14b-q4_K_M` sets no `num_ctx`, so it takes the server default (the server log recorded `default_num_ctx = 4096`, computed while no GPU was detected); `qwen3-14b-trading` is fixed at **8,192** with output capped at **500 tokens**. A V2.2 request is about 21–22k prompt tokens (Cerebras-reported: 20,342 / 21,772 / 21,781 for the three planned snapshots) plus 3.5–4.3k completion tokens, and up to 8,000 allowed. Either configured context would silently truncate the prompt, and the 500-token cap would cut the JSON; both would have to be overridden per request (`num_ctx` ≥ 32,768, `num_predict` 8000) and the real effective context read back, never assumed.
- **Structured JSON:** Ollama's chat API accepts a JSON-schema `format` (grammar-constrained decoding), and the model lists `completion`, `tools` and `thinking` capabilities. This was **not tested** here because the runtime cannot load a model.
- **Parameters that would not map one-to-one (to be recorded, not ignored, when a probe runs):** `reasoning_effort: low` has no equivalent (Qwen3 in Ollama has only `think` true/false); `max_completion_tokens` → `num_predict`; `response_format.strict` is not a flag in Ollama (the schema is enforced by the grammar); `seed` and `temperature` map to `options`; top_p/top_k stay at the model defaults. The hosted `qwen-3.8-27b` and a local Qwen3-14B Q4 are different models, so even a successful run would be a different experiment from the Cerebras one.

## 3. Why no probe was run

- `ollama list`/`show` work, but **loading any model fails**: the API answered *“error starting llama-server: llama-server binary not found (checked …\Ollama\lib\ollama\llama-server.exe …)”* (a minimal 8-token request on `qwen3:14b-q4_K_M`, `num_ctx` 2048; `ollama ps` shows nothing loaded).
- The cause is visible on disk: `lib\ollama` has 30 entries, **no `llama-server.exe` and no CUDA backend directory**, and Inno-Setup leftovers (`is-*.tmp`) sit in the install folder — consistent with an interrupted update of Ollama to 0.40.2. The server log at startup reports *“failure during llama-server GPU discovery”* and then `inference compute id=cpu` (no GPU found).
- No other runtime exists on this machine (no LM Studio, llama.cpp, vLLM, PyTorch/Transformers or ONNX packages found).
- Consequently nothing could be measured: **load time, input/output token counts, effective context, time to first token, total response time, GPU memory use, CPU offload, and schema/length/provenance/evidence-validation results are all “not measured”.**

## 4. What can be said without measuring (arithmetic from the model metadata, not results)

- Weights: 8.64 GiB. KV cache per token = 2 × 40 layers × 8 KV heads × 128 head-dim × 2 bytes (f16) = 163,840 bytes. At 32,768 tokens that is ≈ 5.0 GiB. Weights + KV ≈ 13.6 GiB, plus a compute buffer of unknown size, against ≈ 15 GiB of free VRAM: **tight but not impossible**; q8 KV cache or flash attention would roughly halve the KV share. This must be measured, not assumed.
- **Deadlines the answer must beat.** In the simulator a response is superseded if another bar completes first. The three snapshots fixed in advance for the probe (V2.2 Run A's first request r0001/b26, its b99 request r0074, and its last request r0109/b134) leave **43.3 s, 443.2 s and 100.2 s** respectively until the next bar completes. Across the day, bar durations are: 8 % of ready bars under 30 s, 20 % under 60 s, 44 % under 120 s, 59 % under 180 s, 88 % under 300 s (median 144 s). The hosted model answered in about 3.2–3.6 s at p50. A local 14B must ingest ≈ 21–22k tokens and, if thinking is on, decode thousands more; whether that fits in tens of seconds on this GPU is exactly what the probe would have measured. With a single GPU and no parallelism, a slow answer also delays the next request (as in the cloud design, one request in flight).
- Even if the runtime is repaired, the workload is not "unchanged": a different model, no reasoning-effort level, a local tokenizer and different structured-output machinery, so results could not be compared with the Cerebras runs as repeats.

## 5. Adapter work needed for a full local simulation

1. A local inference source (Ollama `/api/chat`, streaming) behind the existing `IInferenceSource`: map the V2.2 request body to `messages`, `format = response schema`, `options` (`temperature`, `seed`, `num_ctx`, `num_predict`) and `think`; return `usage` from `prompt_eval_count`/`eval_count`, and the real wall latency (latency-v2 rule).
2. Read back the effective context and refuse to run if the prompt would not fit (never rely on Ollama's silent truncation); record every unsupported parameter explicitly in the run configuration.
3. A separate provider identity and run state (its own run directory, budget and halt handling), so a cloud billing halt can neither be reused nor bypassed.
4. Validation of local responses through the existing V2.2 validator (schema, bounds, provenance, evidence), unchanged.

## 6. Recommendation

1. **Do not plan on this installed model for the V2.2 workload until the runtime works and the three probes are run.** At present Ollama here cannot load any model, so the answer to “can it run the unchanged workload” is *no, not as installed*.
2. What is needed to proceed (nothing has been done; each needs your approval): repair or reinstall Ollama so that `lib\ollama` contains `llama-server.exe` and the CUDA backend (a download of the installer; models in `%USERPROFILE%\.ollama` should be untouched), or install another runtime such as a llama.cpp CUDA build or LM Studio (also a download). A Blackwell card (RTX 5060 Ti) needs a CUDA 12.8+/13 capable build.
3. If you approve the repair, I would run exactly the three pre-selected probes (r0001, r0074, r0109 of Run A) with `qwen3:14b-q4_K_M` (not the `-trading` variant, whose 8k/500 limits are wrong for this prompt), `num_ctx` 32,768, `num_predict` 8000, temperature 0, seed 20261009, the V2.2 prompt and schema unchanged and no truncation, once with thinking on and once off to record the unsupported `reasoning_effort`, each bounded by a timeout, and report the table in §5 of your request. A realistic expectation to set in advance: the short bars (≈ 20 % under a minute) are likely to be superseded if the local answer takes minutes.
4. Cheaper alternatives to consider instead: `qwen3:8b` (smaller, faster, weaker), or a hosted Qwen once billing is fixed.

State: no commit of code; this note and the inventory are the only additions. CP6.2 remains paused. No full-day run was started.
