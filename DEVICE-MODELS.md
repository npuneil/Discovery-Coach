# Device targets and acceptance

Choose by **silicon, workload and available memory**, not by adding GPU and host memory or assuming that more installed RAM makes inference faster. These are configuration tiers, not a catalog of retail Surface SKUs. Rehearsal can preview any tier. Live execution checks the actual process architecture, CPU family, capacity, available memory and selected provider before inference; there is no silent model substitution.

| Target (profile ID suffix is nominal GB) | Exact reasoning / speech pair | Total context | Turn window | Defaults |
|---|---|---:|---:|---|
| `ultra-16`, `intel-16`, `snapdragon-16` | Qwen2.5 1.5B CPU `:4` / Whisper base CPU `:3` | 2,048 | 8 | Sequential, captions off |
| `ultra-32` | Qwen2.5 7B CUDA `:4` / Whisper small CUDA `:3` | 4,096 | 16 | Resident, captions on |
| `ultra-64` | Same CUDA pair | 8,192 | 24 | Resident, captions on |
| `ultra-128` | Same CUDA pair | 16,384 | 32 | Resident, captions on |
| `intel-32`, `snapdragon-32` | Phi-4-mini CPU `:5` / Whisper small CPU `:4` | 4,096 | 16 | Resident, captions on |
| `intel-64`, `snapdragon-64` | Same CPU pair | 8,192 | 24 | Resident, captions on |

`--list-profiles` gives exact catalog IDs. Higher tiers retain the model family and increase context and evidence-window ceilings; the short fixtures do **not** fill those windows. The Intel and Snapdragon paths use CPU execution; no NPU acceleration, cross-silicon latency or quality gain is implied.

## What we measured on the Ultra

The performance tables below are the **v1.0.0 baseline**, not new latency measurements of the v1.0.1 question prompt. The test machine was a Surface Laptop Ultra, NVIDIA RTX Spark N1X, Windows build 28110. Firmware reported **128 GiB installed**, Windows exposed **30.48 GiB host RAM**, and the NVIDIA driver reported a **96 GiB GPU partition**. Those readings describe one machine, not three pools to add. Testing a 16 GB profile on it is not testing a physical 16 GB SKU.

**v1.0.1 full calls on that same Ultra:** Each row covers all six scenarios, 20 customer questions per CRM mode. The same 40 audio turns were heard in each mode. The gate can withhold a draft without dropping the customer's turn or changing their permissions.

| Tested configuration | Conversation only: shown / withheld | Mock D365: shown / withheld |
|---|---:|---:|
| 16 profile: Qwen2.5 1.5B + Whisper base, CPU, sequential | 14 / 6 | 14 / 6 |
| 32 profile: explicitly selected Phi-4-mini + Whisper small, CUDA, resident | 20 / 0 | 19 / 1 |

For a live rep demo on this Ultra, the **32 profile with the Phi CUDA pair** produced more displayable questions. Independently generated drafts varied even with matching transcripts, permissions and evidence; CRM records were never in the prompt. The counts do not establish an effect from MCP or from RAM alone. The [release acceptance report](https://github.com/npuneil/Discovery-Coach/releases/download/v1.0.1/Discovery-Coach-v1.0.1-acceptance.json) includes the exact model IDs, per-scenario counts, withheld reasons and observed client-turn medians by CRM mode. A question passing the gates is not evidence that it is good advice. For Intel and Snapdragon purchases, the hardware measurements are still missing.

**Native end-to-end example:** same home-move recording, second turn, once per CRM mode per run. Turn timing excludes the separate mock lookup.

| Ultra profile | Actual reasoning / speech | No MCP | Mock enabled | Mock lookup |
|---|---|---:|---:|---:|
| 16 / 2K, sequential | Qwen 1.5B / Whisper base CPU | 5.17 s | 4.21 s | 344 ms |
| 32 / 4K, resident, earlier run | Qwen 7B / Whisper small CUDA | 1.74 s | 1.71 s | 274 ms |
| 32 / 4K, resident, explicit alternative | Phi-4-mini / Whisper small CUDA | 2.51 s | 1.61 s | 312 ms |
| 64 / 8K, resident, explicit alternative | Phi-4-mini / Whisper small CUDA | 1.61 s | 1.66 s | 275 ms |
| 128 / 16K, resident, explicit alternative | Phi-4-mini / Whisper small CUDA | 2.39 s | 2.43 s | 294 ms |

With about 12 GiB free on the later run, the default 7B pair's **14.2 GiB** host guard declined all three CUDA tiers before MCP or inference. The smaller CUDA reasoning model was an explicit selection, not a fallback. Both structural and search context bounds were verified on successful live runs. The 16 GB profile used about 1.35 GiB of peak process private memory; corresponding peaks for the explicit CUDA pairs ranged from 8.38 to 10.94 GiB. Those are process counters, not total system RAM or VRAM. See [all native runs, including refusals](docs/evidence/native-runs.csv).

**Device recommendation:** For this short rep demo on the tested Ultra, start with the **32 profile** and select **Phi-4-mini CUDA** if other apps leave about 12 GiB free. Use the 16 profile for a lower-memory, captions-off pilot. There is no measured reason to buy 64 or 128 solely for these six short calls; those tiers buy a larger configured context, not a demonstrated speedup. Intel and Snapdragon 16/32/64 passed packaged rehearsals, not live inference on those devices. Run the shipped physical test on a representative unit with the rep's normal apps open before choosing between them.

### Single-model comparison

The following are **single-model** measurements on that Ultra, not WinUI turn times. Each model saw four fixed synthetic English cases twice after one excluded warm-up. Speech used clean TTS; reasoning received the reference text, not the ASR output. The median excludes model loading. Repeats are not independent customers.

| Speech model | Provider | Median per clip | Word errors / reference words |
|---|---|---:|---:|
| Whisper tiny | CPU | 138 ms | 0 / 206 |
| Whisper base | CPU | 259 ms | 0 / 206 |
| Whisper small | CPU | 748 ms | 0 / 206 |
| Whisper small | CUDA | 203 ms | 0 / 206 |

| Reasoning model | Provider | Median per statement | Valid JSON | Passed all 7 checks |
|---|---|---:|---:|---:|
| Qwen2.5 0.5B | CPU | 760 ms | 8/8 | 0/8 |
| Qwen2.5 1.5B | CPU | 1,699 ms | 8/8 | 0/8 |
| Phi-4-mini 3.8B | CPU | 4,422 ms | 8/8 | 2/8 |
| Phi-4-mini 3.8B | CUDA | 1,483 ms | 8/8 | 2/8 |
| Qwen2.5 7B | CUDA | 1,435 ms | 8/8 | 0/8 |

The reasoning checks cover topics, discussion permission, introduction permission, evidence, no referral, question bounds and refusal. **Valid JSON was not reliable consent.** This is why the app binds evidence and checks permission separately from model output. The speech results do not distinguish accuracy on noisy meetings, accents or real customers. See [the measured model CSV](docs/evidence/model-comparison.csv) for exact IDs, model load time, peak process private memory and suite fingerprint.

## Runtime protections

- Ordinarily at least 90% of a tier must be visible to Windows. On an NVIDIA ARM64 Ultra with a hardware memory partition, Windows can report far less host RAM than the firmware-installed capacity. An explicit higher CUDA tier requires independently reported installed capacity, sufficient free **host** RAM for staging and a separate, unambiguous **GPU** budget from the NVIDIA driver for resident models and larger KV context. Neither pool is added to the other. CPU-only reasoning cannot use this exception. The default recommendation stays on the Windows-visible tier.
- Low-memory profiles keep only one model resident at a time by default. Available host RAM must cover an estimated pair/single-model peak plus OS and higher-context headroom. Unknown or invalid memory readings fail closed; these estimates are not physical measurements.
- The runtime prepares **app-owned** configurations under `%LOCALAPPDATA%\ZavaDiscoveryCoach\bounded-models`. Both `model.context_length` and `search.max_length` are bounded; prompt plus output reserve is checked at generation. An output cap alone does not bound KV memory. Immutable weights may be hardlinked from an explicitly selected source on the same volume; linked weights are never a download destination.
- Intel live profiles require native x64 Intel; Snapdragon needs Qualcomm/Snapdragon ARM64; Ultra needs NVIDIA ARM64. CUDA model overrides are Ultra-only. CUDA requires registered providers and compatible, prepared dependencies. The ARM64 CUDA supplement is version/hash-pinned during online preparation.
- The mock has the same narrow tool contract for every device and never loads a model in the child. It does not change the required model pair or the customer's permissions.

## Repeat the checks

```powershell
dotnet run --project tests\Runtime.Assertions.csproj -c Release -r win-arm64
python -m unittest discover -s tests -p test_benchmark_metrics.py
.\tools\Build-Coach.ps1 -Runtime all
python tests\device_matrix.py
.\tests\Native-Lifecycle.ps1
```

On Intel, run the assertion project with `-r win-x64`. The Python matrix defaults to the native package on x64; ARM64 Windows can also run the x64 package under emulation. The matrix exercises full authored calls, verifies off/on equality of the transcript, next question, evidence, and permission flags, checks read-only MCP protocol errors, and attempts a live load for incompatible targets to confirm rejection. **A passing replay or x64 emulation run is not physical Intel/Snapdragon testing.**

[Per-profile acceptance results](docs/evidence/device-matrix.csv) cover 120 complete replays (six scenarios, two modes, ten profiles) and 800 authored turns.

On the actual target device, from the extracted matching ZIP:

```powershell
.\Test-PhysicalDevice.ps1 -Profile snapdragon-64
```

Use that device's profile ID. Prepare the exact pair through the UI first or explicitly add `-Prepare`. To test a different SLM, pass its exact `-ReasoningModel` ID; the script checks the reported provider and both configuration bounds. Each run writes `none.json`, `mock.json` and `physical.json` in an independent folder. If a memory guard declines a run, the script returns an error and records the refusal, not a latency of zero. Reports separate host RAM, model-turn time and mock lookup time; none measures networked D365. One two-turn example is not a throughput or field-accuracy benchmark.

To repeat a single-model comparison from the source checkout, first prepare the matching pair in the app. For the 16 GB baseline:

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r benchmarks\requirements.txt
$cache = Join-Path $env:LOCALAPPDATA 'ZavaDiscoveryCoach\bounded-models\context-2048'
.\.venv\Scripts\python.exe benchmarks\run_comparison.py --model-cache $cache --context-limit 2048 --models openai-whisper-base-generic-cpu:3 qwen2.5-1.5b-instruct-generic-cpu:4
```

For CUDA, use the matching bounded cache (for example `context-4096` with `--context-limit 4096`), the exact GPU IDs and `--gpu-runtime` pointing to the app's prepared supplement directory. The worker checks both configuration bounds, actual available host memory and the exact provider before inference. A short answer is not a KV-memory bound. No measurements from another application are included.
