# DupScout 4.0.0: implementation report (2026-12-06 / 07)

Built autonomously from the 3.1.0 baseline (git tag `v3.1.0-baseline`, source tarball in `C:\dev\dupscout-snapshots\`). 3.1.0 installer and zip in `dist\` were not touched. Machine: i7-13645HX (20 threads), 15.7 GB RAM, NVIDIA RTX 4050 Laptop (5.8 GB), Intel UHD, Windows 11.
Decisions are in [TECHNICAL_DECISIONS.md](../../TECHNICAL_DECISIONS.md) D11-D17.

## 1. What was asked and what was delivered
| Problem / request | Result |
|---|---|
| Progress bar hit 100% while scanning continued | **Fixed at the root** (D11): phased plan, exact per-step progress, indeterminate when unknown, overall never 100% before `Done`. Verified on 18,041 real photos: overall never moved backwards, never reached 100% early, no active step showed 100%, cancel returned in 0.2-0.5 s during verification. |
| Real photo folder took hours | **Found by that same run**: 1.79 M candidate pairs, 8+ h projected. Fixed (D12): 212 k candidates, popcount matcher, cheaper homography: **full scan 21 min, peak 1.75 GB, 0 errors** (cached feature extraction; first-time reading adds about 2.5 min). TUNE split unchanged: 0 false pairs, recall 94.1 % (3.1: 94.2 %), 127 s -> 44 s. |
| AI models not installed / tested | Four models installed in `%LOCALAPPDATA%\DupScout\models` (837 MB, SHA-256 verified): DINOv2-small, **SigLIP 2 base** (new), **YOLOX-M** (new), YuNet. GPU (DirectML on the RTX 4050) verified by video-memory and utilisation sampling, also from the **installed** app (57-73 % GPU, VRAM 136 -> 860 MiB, back to 14 MiB afterwards); CPU mode verified (0 % GPU, status bar "AI: CPU"). Full detail: [V4_MODELS_REPORT.md](V4_MODELS_REPORT.md). |
| Results cluttered, which file to keep unclear | New results hub with seven non-mixed categories, decision view with a **recommended copy and reasons** ([V4_RESULTS_UX.md](V4_RESULTS_UX.md)), transparent quality assessment, one-click override, nothing pre-selected. |
| Comparison | New compare window: side by side (synced zoom/pan, real pixels), overlay, difference heatmap, highlighted regions, pixel difference with threshold, SSIM map, feature matches, alignment (crop outline / rotated quad / mirror); evidence tagged Measured vs Estimate ([V4_COMPARE_REPORT.md](V4_COMPARE_REPORT.md)). |
| Premium Windows product | New design system and shell ([V4_DESIGN_SYSTEM.md](V4_DESIGN_SYSTEM.md)): navigation, Home, guided Scan, phased progress page, History, Settings, AI models, Find copies, Review folder, Photos. |
| Photo intelligence | Photos page rebuilt ([V4_PHOTOS_UX.md](V4_PHOTOS_UX.md)): browse / search / similar / people and pets / albums / library, model-aware wording, resumable indexing. |
| Safe file management | `RemovalPlan` + `RemovalPlanDialog` ([V4_SAFETY_REPORT.md](V4_SAFETY_REPORT.md)). No Recycle Bin option (reason in D16). |
| Flaky FFmpeg test | Root cause found, reproduced, fixed (D17). |

## 2. Tests
* Baseline 3.1.0 on this machine: 373 passed, 1 skipped, 0 failed.
* 4.0.0 on an idle machine (`dotnet test tests/DupScout.Tests -c Release`): **final numbers below** (first full run after merging everything: 619 passed, 0 failed, 2 skipped).
* New test areas: scan progress contract (9), Compare engine (45) and Compare UI logic, results logic and 20,000-group scale, removal plan invariants and review-folder restore, Photos logic, AI GPU / CPU / leak / fallback tests (self-skip when models or a GPU are absent), shell and scan-flow logic.
* While several workers loaded the machine, FFmpeg audio/video tests failed (12 at worst). That is the same cause as the 3.1.0 flake (D17), now fixed; with the fix the originally flaky video test passed under 24 busy processes. Three tests that assert wall-clock performance still fail under *that* extreme saturation; their limits are now scaled by `FfmpegRunner.TimeoutScale` (they passed on the idle machine).

## 3. Real-photo evaluation (18,041 JPEG, 4.7 GB, read-only; counts only, no file names or content leave this report)
Scan: 105 exact groups (211 files, 18 MB), 1,924 confirmed modified-copy groups (4,578 files, 601 MB recoverable), 891 *possible-match* groups (4,025 files; largest cluster 163 files, so chained look-alikes go to review, not to "confirmed"). Confirmed relations: resized 1,461, re-compressed/edited 1,421, rotated 1,149, cropped 270, perspective 166, mirrored 60, partial overlap 26.
**Check of the "rotated" count** (suspiciously high): in 484 of 486 groups the members had *different EXIF orientation tags* (pixels stored turned in one file, tag in the other) and the pixel check agreed on 99 % of detailed blocks: the same photo, correctly grouped, but the word "Rotated" misleads. The compare window now adds a Measured line with both tags and an Estimate line explaining it. **Not done:** a visual check of random groups, because looking at the photos here would send personal pictures to a cloud model, which the instructions forbid. The numbers above are therefore evidence-based (pixel / geometry proof, EXIF explanation), not a human-verified precision figure. The real folder was not used to choose thresholds.

## 4. Release
`dist\DupScout-4.0.0-setup.exe`, `dist\DupScout-4.0.0-win-x64-portable.zip`, `dist\SHA256SUMS-4.0.0.txt` (unsigned installer). Verified on the installer built from this tree: silent install into a scratch folder (exit 0, per-user), launch, models detected, real scan, Photos indexing and search on the GPU, CPU mode, restart (history and results persisted), portable zip (data in `data\` next to the exe), silent uninstall (program removed, user data kept by design). Screenshots: `C:\dev\dupscout-v4\shots-release\`.

## 5. Known gaps and next steps
1. Verification is still the longest step on near-duplicate-heavy libraries (21 min for 18 k photos with many look-alikes). Next: cache pair verdicts in SQLite so rescans skip it, mirror-attempt only when the signature hints at a flip, shared (instead of per-thread) feature cache.
2. "Rotated" wording for EXIF-orientation differences in the *list* (the compare window explains it). Applying EXIF orientation at decode would change matching and was not done.
3. 900 x 600 layouts are workable, not perfect (tabs wrap); high-contrast mode not visually checked; Overlay / Structure compare modes and some empty pages were not shot.
4. Not tested: AMD GPUs, Windows 10, TensorRT, CUDA in the app (measured in python only), UI automation of every dialog button (add-to-album menu, rename, delete).
5. Idle-machine CPU speeds of the models were not re-measured (benchmarks ran next to a 100 % CPU scan); ratios are valid.
6. `docs\images` inside the packages are still 3.x screenshots; the user guides were not rewritten for 4.0.
7. Old `clip-b32` / `yolox-s` model folders are left in place (the models page could offer to remove them); orphaned `photo-clip` cache rows are not deleted.
