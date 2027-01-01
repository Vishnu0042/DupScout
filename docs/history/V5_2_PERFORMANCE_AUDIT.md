# DupScout 5.2.0: performance, accuracy and pipeline audit

Audit 2026-12-08/09. Base: 5.1.3 (tag `v5.1.3`). Branch `v5.2-perf-audit`, released as 5.2.0 with your approval (tag `v5.2.0`; release verification in PROJECT_STATUS.md). Decisions D36, D37, D38 in TECHNICAL_DECISIONS.md. Raw benchmark output: benchmark-reports/5.2/ (raw outputs not published).
Machine: i7-13645HX (20 logical processors), 16 GB RAM, one NVMe SSD. **No hard disk was available: every "HDD-friendly" number below was measured on the SSD**, so it shows CPU and read-volume effects, not seek times. Measurements are labelled **M**; anything estimated is labelled **E**.

## 0. Short answer
**Yes, materially improved, with measured evidence. On picture-heavy libraries a first scan reads 36-55 % less data and needs about 21 % less CPU; hard-disk friendly mode is 4.7-4.9x faster. Exact-duplicate results were already correct and stay correct. Two false "confirmed" picture groups found in 5.1.3 are gone, and picture results are now the same from one run to the next.** Libraries without pictures (exact duplicates, documents, sound, video) scan as before: there the 5.1.3 pipeline was already close to the minimum work, and no change showed a measurable gain worth the risk.

| What | 5.1.3 | 5.2 candidate | Evidence |
|---|---|---|---|
| Exact groups vs an independent SHA-256 grouping (7 datasets, cold + warm) | correct | correct | M, `stagebench --truth` |
| False confirmed picture groups (1,127-photo collection C, 4 cold scans each) | 1 in every scan + 1 in 3 of 4 scans | 0 | M, ground truth by tile lineage |
| Same files, same result every cold scan | no (149 or 150 similar groups) | yes (148 every time) | M, 4 + 4 runs |
| photo3 TUNE (2,130 real-photo files): precision / recall | 100 % / 93.5 % | 100 % / 93.5 % | M |
| photo3 TEST (1,932 files, held out): precision / recall | 100 % / 95.5 % | 100 % / 95.4 % (-1 pair of 1,590) | M |
| Cold scan, look-alike-heavy photos (G, 2,130 files, 466 MB) | 40.6 s, 648 CPU-s, 5,431 MB read | 33.0 s, 512 CPU-s, 2,465 MB read | M |
| Cold scan, photo collection (C, 1,127 files, 314 MB) | 6.1 s, 72 CPU-s, 1,279 MB read | 5.4 s, 57 CPU-s, 821 MB read | M |
| HDD-friendly mode, G / C (on the SSD) | 164.0 s / 27.6 s | 33.4 s / 5.9 s | M |
| Picture stale-cache case (in-place edit, times restored) | reported as exact duplicate | not reported | M, `CacheTrustTests` |
| Peak memory, G / C | 743 / 618 MB | 1,038 / 759 MB | M |

## 1. Architecture (unchanged in shape)
Enumerate (metadata only, parallel folder walk) -> group by size -> 3 x 64 KB XxHash3 fingerprint for same-size files only -> full SHA-256 only where size and fingerprint both match -> content families (pictures, video, audio, documents, archives), each analysed once per unique content, features cached in SQLite -> matcher per family (pictures: 64-bit perceptual hash + colour + ORB-signature LSH candidates, then pixel verification and ORB/RANSAC geometry) -> star clustering into groups, low-confidence groups marked *needs review* -> save. This is already the staged "cheap filters first" pipeline you described (your stages 1-7 map 1:1); the audit found waste inside the picture stages, not in the order of the stages.

## 2. Where the time and the reads went (5.1.3, measured per step, `stagebench`)
| Dataset | Files / MB | Cold total | Biggest step | Read / dataset size |
|---|---|---|---|---|
| A many small files (2 % twins) | 60,000 / 249 | 1.9 s | fingerprints (every file <= 192 KB is read whole) | 1.2 x |
| B six 400 MB files (2 true pairs, 2 one-byte-different) | 6 / 2,200 | 0.4 s | SHA-256 of the 2 true pairs only | 0.64 x |
| C photo collection (public photos cut into 2x2 tiles + copies, half-size and q60 re-encodes) | 1,127 / 314 | 6.1 s | verifying candidate pairs | 4.1 x |
| D documents, audio, video, ZIP | 454 / 68 | 6.4 s | reading videos (11 s of 15 s in a cold OS cache run; ffmpeg) | 1.0 x |
| E half of the files are copies | 15,000 / 2,302 | 1.1 s | SHA-256 of copies | 1.3 x |
| F no copies, half share a size | 15,000 / 2,312 | 0.7 s | fingerprints | 0.47 x |
| G look-alike-heavy real photos (photo3 TUNE) | 2,130 / 466 | 40.6 s | verifying candidate pairs (36 s, 86 % of the machine's CPU) | 11.7 x |

Findings (all measured):
* **The picture analysis step decoded every picture twice from disk** (128 px for the hashes, 320 px for the local-feature signature): `iomicro` on one JPEG: 2.07 x the file, 246 read calls.
* **The picture verification step re-decoded the second picture of almost every pair that needed the geometric check** (24 feature sets cached per thread, 19 threads). Replaying G's real pair order (`readsim`): 14,048 picture reads = 7.4 x the pictures' bytes, versus 2.0 x if each picture were read once per step.
* **Hard-disk friendly mode serialised decoding along with reading**: 3.3-4 x slower than the default even on an SSD.
* The 18 x read figure in the 5.1.3 report came from synthetic drawn shapes that produce unusually many look-alike pairs; on real-photo collections it is 4.1 x (C) to 11.7 x (G).
* Non-picture stages: exact pipeline already minimal (unique sizes never opened; B reads only the true pairs); video reading is dominated by one ffmpeg launch per sampled frame (see 6).
* Progress bar: in every run (5.1.3 and 5.2, 40+ runs) the overall progress never went backwards and never reached 100 % before the scan was done (checked by `stagebench`).

## 3. Implemented (each with what changed and why)
| # | Change | Why / measured effect | Safety of results |
|---|---|---|---|
| 1 | **Pictures read once in the analysis step** (D36): the file is read into memory once (up to 64 MB; larger files keep the 5.1.3 path) and both decodes run from memory. | 2.07 x -> 1.00 x per picture, 246 -> 1 read call (M). | Stored features byte-identical to 5.1.3 for JPEG, EXIF-rotated JPEG, PNG, BMP, TIFF, GIF, flat, tiny (`ImageReadOnceTests`). No re-analysis needed. |
| 2 | **Shared feature cache in verification** (D36): immutable snapshots (keypoints, descriptors, 640-px gray picture) shared by all verification threads, bounded (memory limit / 16, 32-128 MB; Balanced 128 MB). | G: reads 5,431 -> 2,465 MB, CPU 648 -> 512 s, time 40.6 -> 33.0 s (M). 256 MB gave no further gain for +150 MB memory, so 128 MB. | Verdicts from snapshots equal fresh verdicts on 30 pairs (`ImageReadOnceTests`); photo3 TUNE identical line for line (M). |
| 3 | **HDD-friendly reads without serial decoding** (D36): only the read of a file holds the gate; decoding runs in parallel in both picture steps. Still exactly one file read at a time. | HDD-friendly G 164.0 -> 33.4 s, C 27.6 -> 5.9 s (M, SSD). On a real hard disk the gain depends on how much the drive or the CPU is the limit (not measured). | Same groups as the default mode on fresh indexes (`DataIntegrityAuditTests`). |
| 4 | **Change-time check on cached hashes** (D37): the fingerprint step also reads NTFS's change time through the handle it already holds; if it moved, the cached SHA-256 is discarded. | Reproduced in 5.1.3: an in-place edit outside the fingerprint windows with size and modified time restored was still reported as an exact duplicate (`CacheTrustTests` failed); fixed, test passes. No extra read; warm rescans unchanged (M). | Stricter only (can cause a re-hash, never a stale result). FAT/exFAT: no change time, 5.1.3 rule. |
| 5 | **A perspective match must hold in both directions** (D38, VerdictVersion 4). | Root cause of the non-repeatable cold scans: the geometric check is not symmetric and the direction followed file numbering (folder-walk timing). Removes 2 false confirmed groups on C (moth upperside vs underside, intermittent; two different photographs of Goa's Se Cathedral, always) and makes C's results identical in 4/4 runs (M). | TUNE recall unchanged, TEST -1 pair of 1,590, precision 100 % both (M). Cost: cached picture verdicts are dropped once after upgrading; +10 % verification time on look-alike-heavy sets. Requiring both directions for every fit was measured and rejected (+40 % time, lost crop matches). |

Also in 5.2.0 (asked for during the release): an original application icon and sidebar logo (`src/DupScout.App/Assets`, generated by `make-icon.ps1`; `AppIconTests`).

Also added (tooling, not shipped): `DupScout.Accuracy benchgen` (datasets A-F), `stagebench` (per-step time / CPU / bytes read and written / peak memory / progress checks / SHA-256 truth check), `readsim` (replays verification order against cache policies), `iomicro` (reads per call).

## 4. Accuracy assessment
* **Exact duplicates:** mathematically sound: same size, matching 3-window fingerprint, then full SHA-256 of both files; a file that changes during reading (size or modified time) is rejected, a read error excludes the file, so failed or partial hashes are never grouped. Different names, extensions, folders, times and metadata do not matter (only bytes). Hard links are recognised by NTFS file ID and not counted as space. A SHA-256 collision between two real files is not a practical risk (2^-128 per pair); a byte-by-byte comparison would double the reads of every candidate for no measurable benefit, so it was not added; before any move the file is hashed again and compared. Verified on 7 datasets against an independent SHA-256 grouping: 0 missing, 0 extra groups.
* **Pictures:** categories already exist and are kept: *Exact* (SHA-256), *modified copy* with the relation (Resized, Re-compressed / edited, Rotated, Mirrored, Cropped, Perspective, Partial overlap) confirmed only by pixel or geometric verification, and *Similar* -> **needs review**, never confirmed; look-alikes taken at different moments (EXIF capture time) are "Similar" (5.1). On real photographs: precision 100 % on TUNE and TEST; on collection C no confirmed group joins different photographs after change 5. Different photographs of one landmark (photo3 negatives) are never confirmed. What remains in *needs review* on C: adjacent quarters of a symmetric library ceiling, two crow photographs, and two unrelated pairs (a bridge vs an opera house, a fly vs a galaxy) with similar layouts: noise for review, never confirmed.
* **Recall limits (unchanged, documented; final engine, TUNE / TEST):** crops leaving 45 % of the picture: 65 % / 75 %; crops leaving 30 %: best effort, 12 % / 14 %; text watermarks: 64 % / 70 % (most others land in review); crop + rotation + resize combined: 92 % / 93 %; resize, recompression, brightness/contrast, mirror, rotation 5-15 deg, mild perspective, logo box: 96-100 %.
* **Techniques considered:** average/difference/wavelet hashes add nothing over the 64-bit DCT perceptual hash plus colour already used for candidates (they are weaker variants of the same idea and none of them survives rotation or crops, which ORB covers); multi-scale comparison is effectively done by the 128-px pixel check plus 640-px geometry; AI embeddings (DINOv2, already an optional model for "similar photos") find *same subject*, which is exactly what must NOT be called a duplicate, so they stay out of the duplicate decision. No change to candidate generation was justified: recall losses are in heavy crops and text watermarks, not in missed candidates.

## 5. Caching and incremental scans
* Warm rescans of unchanged libraries were already fast (G 1.2 s, C 0.4 s, A 1.8 s for 60,000 files) and stay so. They still re-read the 3 fingerprint windows of every same-size file (A: 311 MB, E: 1.2 GB per warm scan): that is the content check you asked to keep ("never trust name, size or time alone"), so it stays.
* Cache validity: SHA-256 and fingerprints: size + modified time + fingerprint + (new) NTFS change time. Picture/video/audio features of files with a unique size: size + modified time + stored fingerprint (not re-read) - an in-place edit that keeps size and restores the time is not seen there (D37 explains why it was not extended: it would open every media file on every rescan). Pair verdicts: both files' stamps + engine version.
* Moved / renamed files: caches are keyed by path, so a moved file is analysed again (correct, slower); People decisions follow content (5.1). Reusing results by NTFS file ID after a move was not implemented (needs a schema change and careful identity rules).

## 6. Measured but not implemented
| Idea | Measurement | Why not now |
|---|---|---|
| One ffmpeg process per video instead of one per frame | 1.7-2.7 x faster frame extraction | only 6 of 8 frames byte-identical -> video fingerprints change -> needs a new video accuracy validation |
| Quick fingerprint from the in-memory picture | saves one partial read per small picture (~6 % on camera-size photos, E) | small gain, couples two stages |
| Thumbnail map as LRU instead of "clear when full" | 0 fewer reads (readsim on C and G) | no effect |
| Shared cache 256 MB instead of 128 MB | same time, +150 MB memory | no gain |
| Both directions for every geometric fit | +40 % verification time, crop recall -3 | perspective-only gets the accuracy benefit |
| More threads on SSD | Power saver / Balanced / High on a photo set: 4.7 / 4.2 / 3.9 s, same CPU-seconds | already CPU-bound; "High" helps little, Balanced stays the default |

## 7. HDD and SSD
* Hard-disk friendly (5.1.3) kept: one folder-listing worker, one file read at a time in every step, one ffmpeg. 5.2 lets decoding run in parallel while reads stay serial. Auto-detection (seek penalty) unchanged.
* SSD: concurrency beyond Balanced gives little because the picture work is CPU-bound (table above). No change to defaults.
* Not measured: any real HDD, USB or network drive. Expect the 36-55 % fewer bytes read on picture libraries to matter more on an HDD than on this SSD (E).

## 8. Memory and CPU
* Peak working set: +141-295 MB on picture sets (the 128 MB shared cache plus large-object-heap slack); fixed budget, not proportional to the library. No leak: warm runs and repeated runs return to the same level. Non-picture sets unchanged (60,000 small files: 101-109 MB in both versions, 3 repeats each).
* CPU: -21 % (C) / -21 % (G) CPU-seconds on cold picture scans.

## 9. Results quality and grouping
Star clustering (each member directly verified against the group's anchor) avoids chained groups; exact copies ride with their representative; hard links count once. The one grouping defect found was the asymmetric direction (change 5). The only remaining non-determinism observed is cosmetic: within one group, which of two identical files is labelled "Exact copy of ..." can swap between runs (same members, same decision).

## 10. Tests
* Full suite on the final tree: **1,047 passed, 0 failed, 46 skipped** (skips: external AI models and old-database copies not on this machine, opt-in network/measurement tests; same set as 5.1.3 plus one network check that skipped itself). Includes all 5.1.3 safety tests: data integrity in 13 scan modes, write-denied scan, power-loss recovery, HDD-friendly.
* New: `CacheTrustTests` (2), `ImageReadOnceTests` (3: feature bytes, ORB features and verdicts from snapshots, read-all limits), the `CompareBoth` property inside it; `PairVerdictCacheTests` pins VerdictVersion 4 with the new source hash.
* Accuracy: photo3 TUNE before / after-each-step / final, TEST twice with 5.1.3 and once with the final engine; collection C scored against tile lineage, 4 + 4 + 4 cold scans.
* Test data: 265 public-domain / CC photographs re-downloaded from the sources listed in docs/datasets/LICENSES.md (56 could not be fetched: names with special characters returned 404), so photo3 here is not the same picture selection as the earlier reports; every before/after comparison above used the same files for both versions.

## 11. Remaining limitations
No real HDD measurement; picture features of unique-size files are validated by size + time (D37); moved files are re-analysed; video extraction still launches ffmpeg per frame; first scan after upgrading re-verifies picture pairs once (VerdictVersion 4); the photo datasets are public photographs and generated variants, not your library; one TEST pair less is recovered than in 5.1.3.

## 12. Repository state
Branch `v5.2-perf-audit` from tag `v5.1.3`; released as 5.2.0 (VerdictVersion 4 is why the minor version moved). Earlier releases in `dist\` were re-hashed after the build and are unchanged. Bench data outside the repository: `C:\dev\dupscout-bench\` (datasets A-G, frozen 5.1.3 and 5.2 harness builds, raw results), photos in `C:\dev\dupscout-testdata\`.
