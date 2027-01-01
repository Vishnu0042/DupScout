# DupScout 4.0 - AI models, GPU and hardware report (Phase 2)

Written 2026-12-07 on the user's laptop. Everything marked "measured" was run on this machine; everything marked "not verified" was not. Scratch material (venvs, candidate downloads, raw logs, COCO subset) is in `C:\dev\dupscout-v4\models-work\` (outside the repository).

## 1. The machine (inspected, not assumed)
| Item | Value |
|---|---|
| CPU | Intel i7-13645HX, 14 cores / 20 threads |
| RAM | 16,092 MB total; 3.2-4.6 GB free during the runs (other agents were building and scanning at the same time) |
| Disk | C: 59 GB free at start |
| GPU 1 | NVIDIA GeForce RTX 4050 Laptop, 6,141 MiB (DXGI: 5,920 MB dedicated; Windows grants one process a budget of about 5,152 MB), driver 621.40 (WDDM), CUDA UMD 13.5 |
| GPU 2 | Intel UHD Graphics (128 MB dedicated + shared; budget 7,387 MB), driver 32.0.101.7095 |
| OS | Windows 11 Home 10.0.26300; system `DirectML.dll` 1.15.6 (Windows component) |
| Python | 3.12.10, only `pip` installed (no onnxruntime/torch before this work; scratch venvs created outside the repo) |
| ONNX Runtime | .NET package `Microsoft.ML.OnnxRuntime.DirectML` 1.24.4 = the newest DirectML package on NuGet and PyPI (the DML EP is in maintenance; Microsoft's successor is Windows ML) |

**Machine-wide caveat for all CPU numbers:** another process (a real-photo scan run by another worker) kept the CPU at 100 % for most of the session. Absolute CPU speeds below are therefore pessimistic (DINOv2 on the CPU measured 13.4 photos/s on an idle machine in 3.1.0 and 2.6-4.3 photos/s now). Ratios between models measured back to back under the same load are meaningful; GPU numbers are much less affected.

## 2. What 3.1.0 had (read from the code)
DINOv2-small (fp32, DirectML allowed), CLIP ViT-B/32 (OpenAI weights, int8 image+text, CPU only), YOLOX-S (OpenCV zoo, DirectML allowed), YuNet 2023mar (OpenCV DNN, CPU). One `AiSession` per model with DirectML or CPU, GPU runs serialised per session, CPU fallback when GPU session creation or a run throws. VRAM figures in the catalogue were estimates ("VRAM was not measured"). Nothing was installed in `%LOCALAPPDATA%\DupScout\models` (the folder was empty). Gaps found: no check that a GPU returns *correct* numbers, no video-memory guard, no model unloading under pressure, a re-index with all results cached crashed with a `NullReferenceException` once the engines had been released (fixed: `PhotoIntelligence.IndexAsync`).

## 3. Choice per task
Criteria: accuracy on a held-out public set, real-world usefulness, size, speed, VRAM/RAM on the 6 GB card, Windows/offline, licence for commercial use, maintainability. A 3.1.0 model is replaced only where a measurement showed a gain.

| Task | 3.1.0 | 4.0 | Decision and why |
|---|---|---|---|
| (a) Visual similarity | DINOv2-small | **DINOv2-small (kept)** | SigLIP 2's image embedding scored 84.3 % vs DINOv2's 80.2 % nearest-neighbour folder purity on `commons-mixed` and 76.3 vs 75.1 % on `commons-similar-looking` (python, same preprocessing) - within noise for n = 112 / 49, and the SigLIP 2 image model is 4.2x larger and ~2x slower, so one model for both tasks was not justified. DINOv3 not used: custom Meta licence needs legal review. |
| (b) Search by description | CLIP B/32 int8 (OpenAI) | **SigLIP 2 base/16-224** (Google, Apache-2.0): fp32 image side (GPU-capable), int8 text side (CPU) | Held-out gains: zero-shot category accuracy 83.3 -> 90.3 % mean (architecture 63 -> 81, people 63 -> 75, street 75 -> 88, macro 88 -> 100) in the production code path; "people" query precision@10 3/10 -> 7/10; retrieval mAP over 42 mixed queries 0.742 -> 0.791 and over 48 similar-looking queries 0.940 -> 0.948 (python). Precision@10 over the original 7 queries is a tie (50/70 vs 52/70, one query each way). Costs: download 148 -> 690 MB, CPU about 3.9x slower (ratio measured), +0.35 GB RAM when the first description is typed. MobileCLIP2 rejected (Apple AMLR licence = research purposes only); OpenCLIP LAION B/32 not evaluated (no official ONNX export; would need a torch conversion). int8 image side rejected by measurement (zero-shot 92 -> 73 %), fp16 files do not load on the ONNX Runtime CPU provider (optimizer error in 1.24.4), so fp32 image + int8 text. |
| (c) Object detection, (d) person, (e) pet/animal | YOLOX-S | **YOLOX-M** (official Megvii release 0.1.1rc0, Apache-2.0) | 150 held-out COCO val2017 photos, same decode: AP50-95 YOLOX-S 0.422 -> **M 0.482** (L 0.521); mAP50 0.605 -> 0.661; person F1 at the product threshold 0.40: 0.73 -> 0.79. Same input/output as S, so the existing decoder and DirectML path are unchanged (GPU and CPU mAP identical to 3 digits). Persons and pets/animals (cat, dog, bird, horse, sheep, cow, elephant, bear, zebra, giraffe) are COCO classes of this one detector: no second model (a separate person or pet model would be redundant). YOLOX-L is +3.9 AP for +116 MB and ~2x CPU time: not chosen. D-FINE-S (Apache-2.0, 0.487 AP, better than M) **rejected: on DirectML it loads and runs without any error but returns wrong numbers** (mAP 0.000 on this NVIDIA driver, at every graph-optimisation level), so it would be CPU-only (433 ms vs 247 ms for YOLOX-S under the same load) - or CUDA-only. RT-DETR-R18 (0.473 AP, DML-correct) is below YOLOX-M. Ultralytics YOLO is AGPL-3.0. RF-DETR and DEIMv2 were not evaluated. |
| (f) Faces (boxes only) | YuNet 2023mar | **YuNet 2023mar (kept)** | MIT, 0.2 MB, CPU in milliseconds; the OpenCV zoo has no newer release (checked 2026-12-07, last change 2025-06). No face-box ground truth was available locally and the permissively licensed alternatives are not clearly better, so no replacement was attempted. Boxes only, no embeddings or landmarks stored. |
| (g) Other cheap capability | - | none added | Blur/sharpness/quality are already computed without a model (Phase 4 uses them for "recommended to keep"); an aesthetic/NSFW model is not clearly worth another download. |

### 3.1 Held-out measurements in detail
Detection (python, 150 images from COCO val2017 seed 7, not used for any training of the compared models in the sense that all candidates were trained on train2017; no thresholds tuned on private photos; Flickr photos CC BY 2.0):

| Model | mAP50 | AP50-95 | person R / P at 0.4 | file |
|---|---|---|---|---|
| YOLOX-S (3.1.0) | 0.605 | 0.422 | 0.66 / 0.82 | 34 MB |
| **YOLOX-M** | **0.661** | **0.482** | 0.73 / 0.85 | 97 MB |
| YOLOX-L | 0.699 | 0.521 | 0.73 / 0.84 | 207 MB |
| RT-DETR-R18vd | 0.639 | 0.473 | 0.74 / 0.77 | 79 MB |
| D-FINE-S (CPU / CUDA) | 0.647 | 0.487 | 0.80 / 0.65 | 40 MB |
| D-FINE-S (DirectML, NVIDIA) | **0.000** | 0.000 | - | wrong output |
| YOLOX-M on the Intel UHD via DirectML | 0.495 | 0.359 | person recall 0.00 | wrong output |

Text/image (python, CPU, identical preprocessing logic; production code path numbers in section 6):

| Metric | CLIP B/32 int8 | SigLIP 2 B/16 (fp32 image, int8 text) |
|---|---|---|
| zero-shot top-1 over 10 fixed prompts, mean of 7 folders (python) | 83.3 % | 92.0 % |
| same, production code on the GPU (`aieval`) | 83.3 % | 90.3 % |
| retrieval, `commons-mixed`, 42 queries: P@10 / mAP | 0.764 / 0.742 | 0.795 / 0.791 |
| retrieval, `commons-similar-looking`, 48 queries: P@5 / mAP | 0.929 / 0.940 | 0.946 / 0.948 |
| nearest-neighbour folder purity of the image embedding | - | 84.3 % (DINOv2: 80.2 %) |
| SigLIP 2 vision int8 instead of fp32 | | zero-shot 73.2 %, purity 72.3 %: rejected |

## 4. Files, sources, checksums, licences (all installed and verified)
All downloads are pinned to a commit or release tag; every file was downloaded again through `ModelDownloader` (SHA-256 and size verified) in a test.

| Model id | File | Bytes | SHA-256 | Source |
|---|---|---|---|---|
| dinov2-small | model.onnx | 88,459,888 | 83141175ec78b4ff9a2bb58a4c7c264ba0054d1c2e122e5a8114b79a8d4179ea | huggingface.co/Xenova/dinov2-small @ c2bb04a (export of facebook/dinov2-small, **Apache-2.0** on the model card ed25f3a; the "non-commercial" statement of an older README copy is not on the card) |
| siglip2-b16 | vision_model.onnx (fp32) | 371,807,752 | c0573e3f4140c3a7c4e9cc5912bd6b26a033b46a6a8e8af26cbea262b163bcad | huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX @ ba1f3b0843f2 (export of google/siglip2-base-patch16-224, **Apache-2.0** on Google's card; the ONNX repo carries no licence field, it is derived weights) |
| siglip2-b16 | text_model_int8.onnx | 283,438,275 | 3a0603d3a00c05a80a6ded4743c16aaac7b1e62cdcc7e362e7ce418659b96400 | same repo and commit |
| siglip2-b16 | tokenizer.json | 34,363,039 | cb9140fae3ac5122c972d37adf83e1248471a38147ad76f8215c8872c6fd8322 | same repo and commit (Gemma-style BPE; our C# tokenizer is checked against the reference `tokenizers` output) |
| yolox-m | yolox_m.onnx | 101,259,744 | 21ff6cfdeb53b013bac2249599e55f00bff3cfdfdab37ed7a4620818c1d15b3f | Megvii-BaseDetection/YOLOX release 0.1.1rc0 (2021-08-18), **Apache-2.0** (repository LICENSE) |
| yunet | face_detection_yunet_2023mar.onnx | 232,589 | 8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4 | huggingface.co/opencv/face_detection_yunet @ 3cc26e7, **MIT** (LICENSE in the repo) |

Removed from the catalogue (3.1.0 only): `clip-b32` (MIT, OpenAI) and `yolox-s`. Their folders are never deleted automatically; `ModelStore.LegacyInstalled()/RemoveLegacy()` exist for the models page to offer it.

**Install locations.** Dev copies: `C:\dev\dupscout-testdata\models\<catalogue id>\<files>` (old `clip-b32` and `yolox` folders left in place for other branches' tests). Installed for the app: `%USERPROFILE%\AppData\Local\DupScout\models\{dinov2-small,siglip2-b16,yolox-m,yunet}\` (installed with `ModelStore.Import`, SHA-256 verified after the copy; 4 models, 837 MB). The published win-x64 app, started with its data folder pointing (junction) at that models folder, shows DINOv2 as "Installed (84.4 MB). Ready to use." (screenshot `models-work\models-page.png`, rendered by the app's own `--screenshot`).

## 5. GPU decision: stay on DirectML (no CUDA flavour)
Python, same machine, batch 1 / per-image time at batch 8, model only, random input (ORT 1.24.4 DirectML vs ORT 1.32 CUDA 12.9 + cuDNN 9.29; VRAM = nvidia-smi total delta, so it includes runtime overhead):

| Model | CPU (loaded machine) | DirectML | CUDA EP | VRAM DML / CUDA |
|---|---|---|---|---|
| DINOv2-small fp32 | 127 / 101 ms | 11.5 / 14.0 ms | 6.9 / 3.1 ms | 196 / 349 MB |
| SigLIP 2 vision fp32 | 366 / 287 ms | 26.0 / 23.2 ms | 11.9 / 7.7 ms | 585 / 1042 MB |
| SigLIP 2 vision fp16 | does not load | 21.5 / 23.8 ms | 15.6 / 4.4 ms | 352 / 536 MB |
| SigLIP 2 vision int8 | 250 / 186 ms | 53.7 / 46.5 ms | not run | 1333 MB on DML |
| YOLOX-S | 248 ms | 14.1 ms | 15.3 ms | 144 / 146 MB |
| D-FINE-S fp32 | 433 / 410 ms | 45.9 / 69.6 ms (**wrong output**) | 25.6 / 14.2 ms | 1169 / 2064 MB |
| D-FINE-S fp16 | does not load | 63.5 / 85.6 ms | 124.8 / 48.8 ms | 800 / 1048 MB |
| CLIP B/32 int8 | 75 ms | **process crashed** (known, 3.1.0 D10) | not run | - |

* CUDA is 1.5-2x faster at batch 1 and 2-4x at batch 8 on the heavier models, and it ran D-FINE correctly. But the CUDA flavour needs `onnxruntime_providers_cuda.dll` (187 MB) plus cuDNN (1.0 GB), cuBLAS (0.74 GB), cuFFT/NVRTC/cuRAND/nvJitLink (0.6 GB): **2.4 GB of NVIDIA DLLs + 232 MB of ONNX Runtime versus 73 MB for DirectML**, works on NVIDIA only (no AMD/Intel), and cannot share `onnxruntime.dll` with the DirectML package. A whole 18,000-photo library costs roughly 25 min of GPU model time on DirectML (DINOv2 + SigLIP 2 + YOLOX-M, 83 ms per photo) versus about 13 min on CUDA; the preprocessing on the CPU (WIC decode, resize) is the same for both and is the real bottleneck of the pipeline. A 2.5 GB larger installer to save ~12 minutes once per library is not justified. TensorRT EP: not tried (engine build time, same DLL cost, no gain that matters here).
* **DirectML is not "free" either: it can silently compute wrong results** (D-FINE-S everywhere on the RTX 4050, YOLOX-M on the Intel UHD: person recall 0.00). Hence the new **GPU probe** (`AiSession.Create(..., GpuProbe)`): once per model file and graphics card the GPU result for a fixed pseudo-random input is compared with a CPU session (cosine >= 0.995, all finite); on a mismatch the model runs on the CPU and says why (`FallbackReason`, shown in the engine report). Measured: DINOv2, SigLIP 2 and YOLOX-M pass on the RTX 4050; DINOv2 and SigLIP 2 pass on the Intel UHD; **YOLOX-M on the Intel UHD is rejected** (similarity 0.983) and runs on the CPU.
* Batches: on DirectML a batch of 8 is not faster per picture than single calls (DINOv2 14.0 vs 11.5 ms, SigLIP 23.2 vs 26.0 ms, D-FINE slower); on the CPU it is 15-30 % faster; only CUDA gains a lot. So the pipeline keeps one picture per call with several decode workers feeding one serialised GPU session; batch APIs exist (`DinoEmbedder.EmbedBatch`, `SigLipEmbedder.EmbedImages`) and are tested for equality with single calls, but are not wired into the index loop because they give no measured speed-up on the shipped provider.
* fp16 helps little on DirectML (SigLIP 21.5 vs 26.0 ms, half the VRAM) and the fp16 files cannot run on the CPU provider, so fp32 stays.

## 6. Measured speed, memory and GPU proof (production code path, `DupScout.Accuracy aibench`)
Single thread, decoding included, 40 public photos (published self-contained win-x64 build gave the same behaviour on 12 and on 30 photos). "VRAM" is what Windows accounts to the process (DXGI `QueryVideoMemoryInfo`), peak including a batch of 8; the nvidia-smi columns are whole-GPU samples taken every 100 ms during the run.

| Model | CPU (loaded machine) | RTX 4050 via DirectML | Intel UHD via DirectML | RAM added | VRAM (process) | nvidia-smi peak total / util |
|---|---|---|---|---|---|---|
| DINOv2-small | 3.8 ph/s (13.4 idle, 3.1.0) | 16.5 ph/s; model 12.6 ms | 6.6 ph/s | 135 MB CPU / 214 MB GPU | 133 MB (193 with batch 8) | 232 MB / 45 % |
| SigLIP 2 image | 1.9 ph/s (model 421 ms) | 14.5 ph/s; model 19.2 ms | 4.2 ph/s | 414 MB CPU (+354 MB when text is first used) | 425 MB (626 batch 8) | 703 MB / 86 % |
| YOLOX-M | 1.3 ph/s (model 663 ms) | 6.1 ph/s; model 27 ms | rejected by probe, CPU 1.0 ph/s | 178 MB CPU / 228 MB GPU | 373 MB | 450 MB / 100 % |
| YuNet | 6.0 ph/s | - | - | 49 MB | - | - |
| SigLIP 2 text query | 14-100 ms (int8, CPU, loaded machine; 4-6 ms for CLIP in 3.1.0) | | | | | |

Smoke test on 30 sparse photos of a real photo folder (read-only; nothing copied, only counts and timings kept): all four models ran; RTX 4050 single-thread rates DINOv2 10.0, SigLIP 2 12.1, YOLOX-M 7.6 photos/s.

**Proof of GPU execution:** (1) the session reports `GPU (DirectML #1, NVIDIA GeForce RTX 4050 Laptop GPU)` after the probe passed; (2) Windows' per-process video memory rises by the model's size on load and returns to baseline after `Dispose` (test `Dino_runs_on_the_gpu_for_real...`); (3) nvidia-smi shows 45-100 % utilisation and the memory rise during the run; (4) GPU and CPU outputs agree (cosine > 0.995 on real photos; same detections).
**Leaks:** 300 repeated inferences per model, GPU and CPU: working set and VRAM identical at runs 1, 151 and 300 (e.g. SigLIP 2 GPU RAM 876 -> 795 -> 795 MB, VRAM 626 MB constant; DINOv2 CPU RAM 267 -> 269 -> 270 MB); also enforced by tests.

## 7. What was built (all inside the allowed paths)
* `AiSession`: GPU probe, missing-file error, disposal guard, test hook to simulate a GPU failure, adapter index; CPU fallback and per-session GPU serialisation kept.
* `GpuMemoryGuard` + `PhotoIntelligence` integration: before a model goes to the GPU the guard checks the video memory Windows still grants the process (DXGI budget minus use), unloads the least recently used model(s) if needed, or runs the new model on the CPU if nothing helps; optional ceiling `PhotoIntelligence.VideoMemoryLimitBytes`. `HardwareInfo.GetVideoMemory`, `GetAvailableRamBytes`.
* `SigLipTokenizer` (pure C#, matches the reference tokenizer), `SigLipEmbedder` (text side loaded lazily), `DinoEmbedder.EmbedBatch`, new `Preprocess.SquashChw`.
* Catalogue: `siglip2-b16`, `yolox-m` replace `clip-b32`, `yolox-s`; all URLs pinned; RAM/VRAM measured; feature kind `photo-siglip2` (new embedding space, never mixed with old CLIP vectors) and objects analyzer version 2. Old `photo-clip` rows in the database are orphaned, not deleted.
* `ModelsPage.cs`: one string ("estimated" -> "measured").
* `aibench` rewritten (CPU and every GPU: load time, per-photo and model-only time, batch of 8, RAM, DXGI VRAM, nvidia-smi sampling, `--leak N`, `--photo-dir`, `--install`); `aieval` updated.
* Fixed a real 3.1.0 bug: re-indexing when every result was cached and the engines had been released threw `NullReferenceException`.

## 8. Tests (all self-skip when models, photos or a GPU are missing)
New/changed: `AiGpuTests` (GPU execution + video memory rise and release, GPU = CPU on real photos for the three GPU models, SigLIP text ranking, 300-run leak checks on GPU and CPU, batch = single, unreadable pictures, GPU failure mid-run falls back to CPU, 12 threads on one GPU session, missing/truncated/garbage/bit-flipped model files, installed models in the app data folder, guard LRU/refusal/replacement, Photo Intelligence on the GPU with video-memory accounting and release, a 1,000 MB ceiling forcing unloading, catalogue figures), `AiModelsTests` (SigLIP tokenizer against reference ids), `ModelManagementTests` (every catalogue URL reachable with the catalogued size; full real download of any model via `DUPSCOUT_DOWNLOAD_MODEL=<id>` - run for yolox-m, siglip2-b16, dinov2-small; legacy models), `PhotoIntelligenceTests` (new ids). Final full-suite result: see section 10.

## 9. Not done / not verified
* CPU absolute speeds on an idle machine were not re-measured (the CPU was saturated by another process); CPU ratios are from back-to-back runs. 
* No AMD GPU, no Windows 10, no TensorRT. CUDA only measured in python, not in the .NET app (by decision).
* The published *App* was not run end to end for a scan; what was verified: the published self-contained Accuracy tool (same Core + ONNX Runtime packaging) ran all four models on CPU, Intel and NVIDIA GPU; the published App starts with a data folder junctioned to the installed models, the models page lists them as installed (screenshot); `onnxruntime.dll` and OpenCV natives are in the publish folder. `DirectML.dll` is *not* shipped (the app relies on Windows' System32 copy, as in 3.1.0).
* Installing a model through the UI button was not clicked; the downloader class was tested for every model instead.
* Classification confidence in `PhotoIntelligence.Classify` still uses CLIP's temperature (100) for the softmax; accuracy was measured with it (90.3 %), not tuned.
* UI strings outside my files still say CLIP/DINOv2/YOLOX in `PhotosPage.xaml.cs` ("needs the CLIP model ... about 150 MB", "Similar photos needs the DINOv2 model"): change to "SigLIP 2 (about 690 MB)" and "YOLOX-M"; `PhotoIntelligence` notes already say SigLIP 2 / YOLOX-M. The models page could offer `RemoveLegacy()`.
* DINOv3, RF-DETR, DEIMv2, OpenCLIP-LAION were not evaluated (licence or time); SCRFD/insightface not evaluated for licence reasons (not re-verified today).

## 10. Full test suite (`dotnet test tests/DupScout.Tests -c Release`, run once at the end, on the committed state of this branch)
**395 tests: 392 passed, 1 failed, 2 skipped** (3 min 24 s).
* Failed: `Media.AudioAnalyzerTests.Extract_HonoursCancellation` - the test expects `OperationCanceledException` but `Extract` returned null for an mp3 because the ffmpeg child process produced nothing within the machine's load (another process kept the CPU at 100 %); this is the known FFmpeg timing-sensitive area (Phase 10 of the requirements), unrelated to the AI code. In an earlier, aborted full run (killed by the system for low memory, so no counts) three `FfmpegRunnerTests` and `MediaPerfTests.Timing_FourMinuteMp3_Extract` failed the same way (ffmpeg under CPU saturation), and my own `Repeated_inference_does_not_leak_memory_or_video_memory` failed because it compared one process-wide working-set reading while other tests ran in parallel; it now compares the floor of early and late windows and joins the `EmbeddingConfig` collection, and passed in the final run.
* Skipped: `ModelDownloadTests.Downloader_installs_the_model_named_by_the_environment_variable` (needs `DUPSCOUT_DOWNLOAD_MODEL`; run separately for yolox-m, siglip2-b16 and dinov2-small: passed) and `ImageEmbeddingTests.Onnxruntime_is_not_loaded_by_discovery_and_inert_scan_path` (skips itself because the AI tests had already loaded onnxruntime in the same test process; it checks "not loaded by discovery", which needs a fresh process - run it alone with `--filter` to exercise it).
* Test project `tests/DupScout.Tests/Ai` alone (before the last edits): 29 passed, 1 skipped; the new GPU/guard/catalogue tests passed individually on this machine.
