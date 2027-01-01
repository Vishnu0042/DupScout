# DupScout 3.0 — audit, research, architecture and progress

Single working document for the 3.0 phase. Status of every roadmap item is at the bottom (update it each session so another
session can continue). Snapshot of the 2.0.0 source before any change: `C:\dev\dupscout-snapshots\dupscout-2.0.0-source-before-phase3.tgz`.

## 1. Audit of 2.0.0 (verified against the code, not the old docs)

### 1.1 Architecture (short)
WPF/.NET 10 app (`DupScout.App`, ~6.4k lines) over `DupScout.Core` (~6.4k lines): `ScanEngine` pipeline enumerate → size → quick hash →
SHA-256 → per-family analyzers (`IContentAnalyzer`: image, video, audio, document, archive, optional ONNX embeddings) → `GroupBuilder`
→ SQLite (`Store`). `ReferenceSearchService` ("find similar to one file") reuses the same analyzers; `QuarantineService` is the only code
that touches user files (review folder, no delete). 350 tests + a separate accuracy harness (`tests/DupScout.Accuracy`). Full description: [ARCHITECTURE.md](../ARCHITECTURE.md).

### 1.2 Feature status
| Area | Status |
|---|---|
| Exact duplicates (size → XxHash3 sample → SHA-256, change-during-scan check, hard-link detection) | **Working, verified** (973/973 in the accuracy run). Keep as is. |
| Safe cleanup (review folder, journal, restore, protected paths) | **Working.** No Recycle Bin: by design 2.0 never deletes (see 5.4). |
| Similar images (multi-hash + Hamming index) | **Working for candidates, wrong as a final answer** (1.3). |
| Similar documents / audio / video / archives | Working, best effort (ACCURACY.md); documents chain through the same union-find. |
| Embeddings (ONNX + DirectML) | Implemented, inert without a user-imported model; `image-embed` results are capped at "check yourself". |
| Scan summary | **Incomplete**: only `Errors` is counted; files filtered out by the enumerator (hidden, system, reparse points, cloud placeholders, size window, patterns, extension filter) vanish silently; analyzers that return `null` (unsupported/corrupt) are not reported. |
| UI | 14-item nav rail mixing pages and result filters; works, but not simple (see 4). |

### 1.3 Root causes of wrong similar-image results
Reproduced with a real library scan of 321 Wikimedia/Kodak photos (no synthetic data):
two **different** photographs of one moth (upperside vs underside, `commons-mixed\macro`) were returned as a group labelled
*Resized*, score 0.88, `NeedsReview = false`; two different Kosovo map GIFs likewise (score 0.97).
1. **Hash-only decision.** A pair is accepted on a 64-bit pHash (≤ 8 bits) + dHash (≤ 12) + loose aHash/wavelet gates (≤ 20 bits) — an 8×8
   low-frequency summary. Same subject / same background / same layout produces the same summary. Nothing looks at the pixels afterwards.
   `ImageAnalyzer.Match` (before) ended at "Hamming distance small enough ⇒ similar".
2. **Multiplicity.** Each image is tested in 8 orientations and 41 crop windows (≈ 50 chances of a coincidental hit per image) and a
   library scan compares *all pairs* (N²). The 2.0 accuracy run measured 0 FP in 146k judged pairs for a *single reference* against
   a haystack; in a library scan the same per-pair rate multiplies by N/2.
3. **Transitive chaining.** `GroupBuilder.BuildSimilar` used union-find: A≈B and B≈C put A and C in one group even when they are unrelated,
   and a single weak link merges two groups. Confirmed and "Similar" (weak) pairs were merged into the same component.
4. **Weak results not separated.** A weak relation only set `NeedsReview` on the *group*; it stayed listed together with confirmed matches.
5. **Calibration caveat (already in ACCURACY.md):** thresholds were tuned on the same synthetic dataset; no held-out set.

### 1.4 Other findings
* Scanning: the walk itself is sound (parallel, reparse points not followed + loop guard, inaccessible directories counted, cloud placeholders skipped).
  Gap = reporting (1.2). Network paths are scanned like local ones (no distinction, no warning). Resume = re-run (cached per file), documented.
* Performance: staged, bounded, cached; analysis memory budget; fine on the test machine. Verification stage (new) decodes only files that appear in candidate pairs.
* Technical debt: `ImageAnalyzer` mixes candidate generation and decision (fixed by the verifier stage); `Store.cs` 420 lines of SQL is acceptable; no dead code found worth deleting.
* Tests: strong for exact/safety; no library-scan test with realistic *look-alike* negatives; the accuracy harness only exercises reference search.

## 2. Technology research and decisions

Licences checked 2026-12-06 from the projects' own pages where reachable; anything marked **verify** must be re-checked against the exact
checkpoint before it is bundled.

| Technology | Solves | Licence / commercial redistribution | CPU/GPU, Windows, offline | Decision |
|---|---|---|---|---|
| **WIC** (in Windows) | decoding incl. DCT-scaled JPEG | OS component | yes / yes | **Keep.** |
| pHash/dHash/aHash/wavelet (own C#) | cheap *candidate* generation | own code | CPU, µs per image | **Keep as stage 1 only** (never the final decision). |
| **Block-wise normalised correlation + SSIM** (own C#, `ImageVerifier`) | tells "same picture" from "same layout" | own code | CPU, ~50 µs per pair | **Add (stage 2).** No dependency. |
| OpenCV / OpenCvSharp (ORB + RANSAC) | crops of any aspect, small rotations, overlays | OpenCV Apache-2.0, OpenCvSharp BSD-3 (native binaries: **verify**) | CPU / yes / yes; adds tens of MB | **Deferred**: only worth it if the measured crop/rotation recall gap (ACCURACY.md) matters to users; not needed to fix false positives. |
| ONNX Runtime | run embedding models | MIT | CPU, CUDA, DirectML / yes / yes | **Keep** (already integrated). |
| **DirectML EP** | GPU for ONNX on any Windows GPU | MIT; Microsoft says DirectML is in *sustained engineering* and recommends Windows ML for new work | GPU (NVIDIA/AMD/Intel) | **Keep as the vendor-neutral path, CPU fallback always**; revisit Windows ML later. |
| CUDA EP | NVIDIA only | ORT MIT, but needs user-installed CUDA/cuDNN (not redistributable in our installer) | NVIDIA GPU | **Not bundled**; DirectML covers NVIDIA. |
| DINOv2 | embeddings that group *visually similar* images (a recall/"look-alike" tool, not an identity test) | **Conflicting statements found** (Apache-2.0 per Meta's announcement and some model cards, non-commercial text in other README copies) — **verify per checkpoint** | CPU slow (~0.1–0.3 s/img ViT-S), GPU fast; 85–350 MB | **Optional download only**, never bundled, off by default. |
| OpenCLIP | semantic similarity ("two photos of cats") — wrong signal for duplicates | MIT code; weights vary (**verify**) | as above | **Rejected** for duplicates: it *encourages* the false positives the user complains about. |
| FAISS | ANN over millions of vectors | MIT | CPU/GPU, native build pain on Windows | **Rejected**: our `HammingIndex` + brute-force cosine over ≤100k vectors is enough. |
| MinHash/SimHash/LSH (own C#) | similar text | own | CPU | **Keep** (documents). |
| PdfPig | PDF text | Apache-2.0 | CPU, pure managed | **Keep.** |
| PyMuPDF | PDF text/render | **AGPL** (or paid Artifex licence) | — | **Rejected** (licence). |
| Apache Tika | many formats | Apache-2.0 | needs Java runtime | **Rejected**: managed parsers cover the supported formats without a JRE. |
| Tesseract | OCR of scanned PDFs/images | Apache-2.0 | CPU, ~30 MB + language data | **Deferred**: OCR is slow and only helps scanned documents. |

**Recommended combination:** WIC + hashes (candidates) → `ImageVerifier` (decision) → optional ONNX embeddings (look-alike discovery, flagged
"possible"), CPU by default, DirectML when the user opts in or "Auto" finds a GPU. Everything core works offline and on CPU.

## 3. Detection-engine architecture (3.0)

```
exact:   size → XxHash3 sample → SHA-256 → group only on full-hash equality      (unchanged)
images:  decode once → 5 hashes (stage 1, candidate generation, recall-oriented, unchanged thresholds)
         → ImageVerifier on the pixels of each candidate pair (stage 2: decision)
              verified   → relation Resized / Re-compressed / Rotated / Mirrored / Cropped  (confirmed)
              not verified → relation "Similar" = look-alike, "Possible match", own groups, never merged with confirmed ones
         → star clustering (anchor + direct matches) instead of connected components
         → every pair carries its evidence string (hash distances, structure, % blocks agreeing, SSIM)
optional: ONNX embeddings → only ever "Possible match"
documents/audio/video/archives: unchanged analyzers, but star clustering + confirmed/possible separation apply to all
```
Match classes shown to the user: **Identical copy** (SHA-256) · **Near-identical / same picture re-saved** · **Modified or transformed version**
(verified edit, rotation, mirror, crop) · **Possible match / look-alike** (not verified).

## 4. UI / UX assessment and new navigation
Current: 14 nav items (dashboard, new scan, find-similar, 5 result filters, all results, review folder, history, performance, settings);
result kinds are navigation instead of filters; the beginner has to know what "Quarantine" or "Performance" mean; no summary of what was
skipped; 5 pages share one visual weight.

New structure (5 sections): **Home** (storage overview, recoverable space, quick scan, recent scans, find-similar entry) · **Scan**
(folders, simple options, progress, scan report) · **Results** (one page, tabs: Exact · Similar images · Documents · Other · Possible matches; sort/filter/search)
· **Review** (side-by-side compare, explicit keeper, move to review folder, restore) · **Settings** (general, performance & CPU/GPU, AI models, exclusions, privacy/data).

## 5. Decisions on points where the brief and the product's safety model meet
1. **Recycle Bin.** 2.0's contract is "never deletes; reversible review folder", enforced by a test. The brief asks for Recycle Bin integration. Plan:
   keep the review folder as the default (it also restores to the original path), and add an *optional* "send to Recycle Bin" action routed through
   the same `QuarantineService` plan/confirm flow, with the audited-call-site test updated deliberately. (Roadmap item R9.)
2. **GPU**: Off by default today; 3.0 adds detection report + Auto/Manual/Off in Settings (the backend exists).
3. **Models**: no model is bundled; a model manager lists optional models with size/licence/benefit and imports a local file (download only on explicit click).

## 6. Measured results of the 3.0 image engine (2026-12-06)

Tool: `DupScout.Accuracy libeval [--no-verify] [--only-supported]` scans the whole generated image haystack (2,475 files: 60 pictures x ~37
variants + decoys, all mixed as in a real library) with the production `ScanEngine` and judges the *groups*. Truth = the generator's manifests.
Same dataset and same caveat as ACCURACY.md: thresholds were set while looking at it (no held-out set); two real-photo checks below were not used for tuning.

| Run | Confirmed groups | Impure confirmed groups | False pairs in confirmed groups | Pair precision | Pair recall (supported transforms) | Scan time |
|---|---|---|---|---|---|---|
| 2.0 engine (hash only, `--no-verify`, but with star clustering) | 82 | 2 | 34 | 99.88 % | 68.1 % of all / n.a. | 7 s |
| **3.0** (hash candidates + pixel verification) | 82 | **0** | **0** | **100.00 %** | **89.1 %** of 30,503 pairs | 28 s |

* Per transform (confirmed, of 60 sets): resize 25/50/75 %, JPEG q30-q90, WebP, BMP/TIFF/GIF/PNG, brightness/contrast +-10/20, hue shift, mirror, rotate 90/180/270,
  upscale: **100 %**; centre crop 90 %: 97 %; corner crop 80 %: 100 %; centre crop 80 %: 70 %; crop 80 % + resize: 73 %; minor edit: 68 %; centre crop 70 %: 13 %.
  Not found (documented limits): rotate 5 deg (0 %, 12/60 only as *possible*), crops <= 60 %, edge crops, files **without an image extension** (they are only checked for exact copies).
* Reference search (`evaluate --category images`, 146,270 judged negatives): precision 100 %, strict recall 73.0 % (2.0: 73.9 %), loose recall 83.2 % (unchanged).
  Reference search was first 10-30x slower because it verified pairs it then discarded; `MatchContext.FocusFileId` fixed that (verifies only pairs with the reference).
* The two real-photo failures that started this work, both fixed: moth upperside/underside (structure 0.51, 49 % of blocks agree -> *possible*, not a group of "Resized");
  and it is why block resolution is 128 px (at 64 px the same pair scored 84 % and would have been confirmed).
* Remaining known weak spot: the Kosovo-maps pair (same base map, different labels) is still confirmed as an *edited version* (structure 0.90, 91 % agree). That is arguably correct.
* Cost: verification decodes only files that appear in candidate pairs (bounded cache of 3,000 thumbnails). Crop alignment is a search over positions and scales per crop candidate and is the costliest step per pair.
  Ceiling/upgrade path: a library of 100k photos with many near-duplicate sets would verify O(pairs in sets); cap or sample pairs inside very large sets if that becomes slow.

## 7. Roadmap and progress (update me)
| # | Item | Status |
|---|---|---|
| R1 | Audit + reproduction of FP | **done** (1.3) |
| R2 | `ImageVerifier` stage 2 + star clustering + confirmed/possible split | **done**, tests: `ImageVerifierTests` (7), library eval above |
| R3 | Calibration + negative sets + precision/recall report | **done for images** (section 6). Screenshots/similar layouts are covered by a synthetic unit test only; no real screenshot corpus yet |
| R4 | Evidence strings in UI | **done** (method text per member already shown; now carries structure / % blocks / SSIM). Label "Possible match" for look-alikes |
| R5 | Scan report (discovered / analysed / skipped by reason / inaccessible / unreadable / errors), persisted (schema v3) | **done**, shown on the completion card ("What was scanned, and what was not"); `ScanReportTests` (2). History page does not show it yet |
| R6 | Navigation simplified: 14 items -> 6 (Home, Scan, Find copies of a file, Results [tabs: Overview, Exact, Images, Documents, Videos, Audio, Other, Possible matches], Review folder, Settings) | **done** (structure); no visual redesign of individual pages beyond that |
| R7 | GPU: detection, CPU/GPU selection, DirectML, CPU fallback already existed; Settings now links to it and explains the optional model | done (no new engine work). A downloadable model catalogue is **not** built: the source tree forbids network APIs by test |
| R8 | Document containment measure for partial documents | not done (documented limit) |
| R9 | Optional Recycle Bin action | **not done on purpose**: needs a decision, see section 5.1 |
| R10 | Installer + portable ZIP + install/uninstall tests | see progress notes below |

## 8. Release and verification notes (2026-12-06)
* Version 3.0.0. `dist\DupScout-3.0.0-setup.exe` and `dist\DupScout-3.0.0-win-x64-portable.zip`, checksums in `dist\SHA256SUMS-3.0.0.txt` (installer still unsigned).
* Tests: 358 passed, 1 skipped (self-skipping ONNX model test), 0 failed (`dotnet test DupScout.sln -c Release`; baseline before the work: 349 + 1 skipped). New: `ImageVerifierTests` (7), `ScanReportTests` (2).
  Existing tests changed on purpose: schema version 2 -> 3 (2 assertions), the 20k-image candidate-speed test now runs with `VerifyImages = false` (its planted features have no files to verify).
* Installer tested: silent install into a scratch folder -> launch -> scan of public sample photos -> data created -> silent uninstall (program files removed, user data kept by design). Portable ZIP tested: `portable.txt` present, data in `data\` next to the exe, scan completed.
  Screenshots were taken with the app's own off-screen renderer on public sample images, not from the desktop.
* Not verified: network-disabled run, HDD/USB/network drives, a real ONNX model on GPU (no model was available), HEIC/AVIF/RAW, high-DPI/ARM.
* Test data: `C:\dev\dupscout-testdata\haystacks`, `manifests`, `variants` (about 1.3 GB) were regenerated for `libeval`; delete them or regenerate with `DupScout.Accuracy generate --category images`.
* Open decisions for the owner: (1) Recycle Bin action (section 5.1); (2) whether crops <= 70 % / small rotations justify adding OpenCV feature matching (+tens of MB); (3) an extension-less image sniffing pass.
