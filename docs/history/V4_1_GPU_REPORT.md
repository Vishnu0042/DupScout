# DupScout 4.0.1: "Dedicated GPU only" fix (2026-12-07)

User report: with *Dedicated GPU only* selected, AI analysis appeared to run on the Intel graphics instead of the RTX 4050, although the 4.0.0 report said NVIDIA worked. The 4.0.0 measurements were true for what was measured (Automatic mode, a console tool) but did not cover the failing path. This is what was actually wrong and what was proven.

## 1. Machine (inspected, not assumed)
i7-13645HX; NVIDIA GeForce RTX 4050 Laptop GPU (PCI 10DE:28E1, subsystem 3D0617AA, 6,141 MiB, 5,920 MB dedicated per DXGI, driver 621.40 / 32.0.16.2140, CUDA UMD 13.5); Intel UHD Graphics (PCI 8086:A788, 128 MB dedicated, shared memory); Microsoft Basic Render Driver (software). ONNX Runtime 1.24.4 with only `DmlExecutionProvider` and `CPUExecutionProvider` in the shipped app. The RTX 4050 is visible to the app (DXGI), to DirectML and to nvidia-smi.

## 2. Root cause (reproduced)
The 4.0.0 setting stored an **adapter ordinal** (`AiDevice: "Gpu"`, `AiAdapterIndex: 1`) and passed it as the DirectML device id. On this hybrid-graphics laptop **the adapter order is not stable between launches**: the installed app's AI-models page listed *Intel first, NVIDIA second* in one launch (screenshot of the 4.0.0 install), while another launch of the same executable enumerates *NVIDIA #0, Intel #1*. The saved `1` was NVIDIA in the first order and **Intel** in the second.
Reproduction with the user's real saved settings in the real GUI process (log line added for the diagnosis): `AI session model.onnx: requested Manual #1; DXGI adapters [#0 NVIDIA...; #1 Intel...] -> GPU (DirectML #1, Intel(R) UHD Graphics)`; SigLIP 2 likewise on Intel; **YOLOX-M failed its Intel result check and silently ran on the CPU**.
Contributing defects, all fixed:
1. Two unrelated GPU settings: Settings > *Graphics card for scans* (Off/Auto/Choose, registry order ordinal, only for the optional embedding model) did not affect Photos analysis, which reads `AiDevice` set only on the AI models page. Three pages each had their own picker.
2. Silent fallbacks: GPU session creation errors, result-check failures, video-memory shortage (`DeviceFor`) and runtime GPU errors all continued on the CPU / another card with only a log line.
3. Status text (`AI: GPU`, "GPU: name") came from the *settings*, not from what was loaded.
4. `AiSession` treated **any** exception on a GPU session (even a bad input shape) as a GPU failure and permanently moved the session to the CPU (found by the new test: YOLOX-M in Automatic mode after a batch-of-4 probe).
5. After indexing, typing a description loaded a second 425 MB SigLIP *picture* session on the GPU although only the text side was needed.

## 3. What changed
* **Stable identity**: `GpuAdapter.StableId` (PCI vendor:device:subsystem), LUID, `IsDiscrete`. Settings store `AiAdapterId`, never an ordinal; old files migrate (`Gpu` + ordinal -> *Dedicated GPU only* with the best discrete card). Ordinals are re-read at every session creation.
* **Three modes in one place (Settings > AI and graphics)**: Automatic (best card, CPU if none works), CPU only, **Dedicated GPU only** (strict: the selected discrete card, never Intel, never CPU; clear error otherwise). The AI-models page uses the same control; the other pickers are replaced by a pointer; scans follow the same choice.
* **Measured binding** (`AiSession.OpenBound`): after loading and running the probe, the video memory of this process is read on every adapter; it must grow on the chosen card and not elsewhere. If DirectML's device id lands on another card the other ids are tried and the correct one is remembered (test seeds a wrong id and proves the correction). Strict mode throws `GpuUnavailableException` for: no discrete card, missing saved card, session creation failure, result mismatch, not enough video memory, a failure during work.
* **GPU test** (button in Settings; also `DupScout.Accuracy gpudiag --full`): every installed model is loaded on the selected card and measured: the session's own record, the execution provider of every operation (ONNX Runtime profile), video memory per card, nvidia-smi, speed vs CPU, 150-run stability, batch behaviour, release on unload. Statuses are shown only from such measurements or from live engine records; a selection alone is labelled "selected". "Copy report" for support.
* Strict preflight: Dedicated analysis loads the models first so an unusable card gives one error, not hundreds of "picture could not be processed".

## 4. Backend evaluation (same RTX 4050, per picture, model only)
| Model | CPU | DirectML (NVIDIA) | CUDA EP (python, ORT 1.32) |
|---|---|---|---|
| DINOv2-small | 26.7 ms | 8.5-9.2 ms | 4.7 ms |
| SigLIP 2 vision | 66-75 ms | 17.0-17.7 ms | 7.0 ms |
| YOLOX-M | 128-143 ms | 15.6-16.4 ms | 14.6 ms |
CUDA is faster per model (1.1-2.4x), but it needs about 2.4 GB of NVIDIA DLLs plus a 232 MB ONNX Runtime (DirectML: 73 MB), is NVIDIA-only, cannot share `onnxruntime.dll` with the DirectML package, and the saving is about 15 ms per photo, small next to CPU-side decoding. **Decision unchanged: DirectML is the bundled backend** (also the only one that works on AMD/Intel); TensorRT not tried (same DLL cost). The defect was selection, not the backend; DirectML on the selected NVIDIA card is verified below.

## 5. Per-model result on the packaged app, Dedicated GPU only (RTX 4050)
| Model | Runs on | Evidence (this run) |
|---|---|---|
| DINOv2-small | **NVIDIA** | video memory +133 MB on NVIDIA, 0 elsewhere; 360 operation groups on DirectML, 11 on CPU (shape ops): 99% of kernel time on DirectML; 8.5-9.2 ms vs CPU 26.7 ms; 150 runs stable; released on unload |
| SigLIP 2 base, picture side | **NVIDIA** | +424 MB; 470 DirectML / 3 CPU groups: 100%; 17.0-17.7 ms vs 66-75 ms; stable; released |
| YOLOX-M (objects, people, pets) | **NVIDIA** | +373 MB; whole graph fused into one DirectML group: 100%; 15.6-16.4 ms vs 128-143 ms; stable; released (batch > 1 is not supported by this export; one picture per call) |
| SigLIP 2, typed-text side | CPU, by design | int8 model; DirectML cannot run integer operations (native crash measured); a query is 12 tokens, milliseconds |
| YuNet face boxes | CPU, by design | 0.2 MB model executed by OpenCV's DNN module, which has no graphics-card path in DupScout; off unless people features are on |
Reported as limitations in the app, never hidden. Image decoding, resizing and database work run on the CPU in every mode.

## 6. Independent verification on the **installed** and **portable** builds (UI Automation clicks, no screen capture; Windows per-process GPU counters by adapter LUID: NVIDIA ...1356B, Intel ...10368)
| Scenario | Result |
|---|---|
| Fresh launch, click *Dedicated GPU only*, restart | saved as `Dedicated` (+ no ordinal); selected again after restart (installed and portable; portable keeps it in its `data` folder) |
| GPU test, Dedicated | Verified on NVIDIA. Windows counters: NVIDIA dedicated memory 448-920 MB, graphics engine 46-88%; **Intel 0 MB, no engine use** |
| CPU only | models ran on CPU (26.7 / 68.4 / 134.5 ms); NVIDIA graphics engine not used by inference; Intel 0 |
| Automatic | all three verified on NVIDIA (after the caller-error fix; before it YOLOX was wrongly demoted) |
| Mode switching in one running app | CPU only -> Automatic -> Dedicated, each with its own verified result |
| Selected card unavailable | Settings and Photos show "The graphics card you selected (...) is not available right now ..."; **0 AI sessions created**; test says "Not run" |
| Real analysis, run twice | every session `GPU (DirectML #0, NVIDIA ...); binding Verified`; Intel 0 MB; memory after each run 445 -> **23 MB** once the lazy picture side was added (stable between runs); NVIDIA graphics engine 59-86%; nvidia-smi 76-84% busy while running |
| Live status | Settings lists each loaded model with "running on NVIDIA ... Verified: video memory grew by N MB on this card, not on any other"; selection controls lock during an analysis |
| The user's exact 4.0.0 settings (`Gpu`, 1) | opens as *Dedicated GPU only*, selected card NVIDIA RTX 4050, test verified |
| GPU failure during work | strict: `GpuUnavailableException` ("does not continue on the CPU"), session stays GPU; Automatic: continues on CPU with a reason (unit test) |

## 7. Tests
New `GpuSelectionTests` (14): selection by identity under both adapter orders, no integrated GPU in Dedicated, missing saved card, legacy migration, settings round trip, strict throw, per-model dedicated-only runs with Intel video-memory check, wrong DirectML id corrected, caller error does not demote a session, failure during work (strict vs Automatic), full GPU test. Full suite on the final tree: see PROJECT_STATUS.md.

## 8. Limits
Not tested: AMD cards, a second discrete card, Windows 10, TensorRT, CUDA inside the app. DirectML is Windows' component (`DirectML.dll` in System32); an old Windows without it falls back to CPU in Automatic and errors in Dedicated. Settings > AI and graphics changes apply to the next analysis (models reload).
