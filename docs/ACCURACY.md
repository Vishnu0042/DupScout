# Accuracy of "Find similar to file" (reference search)

Measured with the real `ReferenceSearchService` (not a re-implementation) against a ground-truth dataset.
The full evaluation was run twice on the 2.0.0 Release code: **2026-11-29** and again, from scratch with no checkpoints, on **2026-12-06** on the final rebuilt binary (all 156 references plus the 18 mixed-folder references: every TP/FP/FN/TN count was identical to the first run; only search times differ because the PC was busier). Default production settings, CPU only (no ONNX model is installed, so the GPU path is not exercised), ffmpeg 9.0.1 present, Windows 11, i7-13645HX (20 logical cores), 16 GB RAM, NVMe SSD.
Raw reports (every per-transform table, false-positive and false-negative lists; `*-2026-12-06` = latest run, `*-2026-11-29` = first run, [SUMMARY-2026-12-06.md](accuracy-reports/SUMMARY-2026-12-06.md) = the aggregate table): [accuracy-reports/](accuracy-reports/). Dataset description and licences: [datasets/](datasets/).

## What counts as a match (methodology)
* **Ground truth.** The generator (`DupScout.Accuracy generate`, seed 20260401) writes, for each reference file, a list of haystack files that *must* be found (`expected`, each with its transformation, the weakest acceptable class, and a support label *fully / best-effort / unsupported-expected-miss*) and every other haystack file as a *negative* (unrelated, same-size decoy, one-byte-changed, same head/tail, different excerpt of the same recording/film, lookalike photo...). Files carry hash names in nested folders, so nothing leaks through names.
* **Search.** For every reference the real service searches its haystack with default settings (mode *Exact + similar*, Balanced, recommended strictness). The result is scored per file:
  * **True positive (TP)**: an expected file returned at an acceptable class. **False negative (FN)**: an expected file missed, or returned only at a class weaker than acceptable. **False positive (FP)**: a negative (or unknown) file returned. **True negative (TN)**: a negative not returned.
  * **Strict** counts classes 1-3 as "found"; **loose** also counts 4 (partial) and 5 (possible). An expected case whose acceptable class is 4 (a crop, a trimmed video) can only be a strict hit if it came back at class 1-3, so strict recall under-states what the product promises for those; the per-transformation table shows the class-correct rate.
  * Precision = TP/(TP+FP); recall = TP/(TP+FN); F1 = harmonic mean; "accuracy" (TP+TN)/all is dominated by the huge number of true negatives (99.7 % overall) and is shown for completeness only.
* An **exact copy** counts only as TP if returned as class 1 *Identical copy*; any non-identical file returned as class 1 is an "exact violation" (there were none).
* No cases were skipped; 0 search errors; "unsupported-by-design" cases (e.g. 50 % crops, HTML copies) stay in the totals as FNs.

## How to read this
* **Strict** = a result counts as "found" only if it is class 1-3 (identical copy, same content, highly similar). **Loose** adds class 4 (partial match) and 5 (possible match).
  Every transformation in the dataset states the weakest class that is acceptable for it (for example a crop is acceptable as class 4); *class-correct* means it was returned at or above that class.
* Precision / recall / F1 are computed per category from the counts below. TN = files of the haystack that are neither expected nor listed as a similar-but-different decoy, and were correctly not returned.
* A transformation labelled `unsupported-expected-miss` is something the product does not claim to detect (for example a 50 % centre crop). It stays in the case counts so the numbers are not flattered; the "excluding expected misses" columns show what the product promises.
* Scores shown by the app are closeness measures of each algorithm, **not** probabilities. Nothing here says that a file at some score is "x % likely a duplicate".

## Dataset and configuration
Public-domain / Creative-Commons source files (Wikimedia Commons, Kodak, Blender open movies, Internet Archive, LibriVox, Project Gutenberg, Apache POI/Tika samples, NASA, UCI; see [datasets/LICENSES.md](datasets/LICENSES.md)) were transformed by `DupScout.Accuracy generate` (seed 20260401, deterministic) into hash-named files inside shared haystacks, together with decoys. Only the manifests know which file is a match.

| Haystack | Files | References | Expected matches | Negatives judged (sum over references) |
|---|---|---|---|---|
| images | 2,475 | 60 | 2,230 | 146,270 |
| videos | 296 | 14 | 280 | 3,864 |
| audio | 548 | 24 | 504 | 12,648 |
| documents | 530 | 25 | 383 | 12,867 |
| other (archives + other binaries) | 262 | 30 | 103 | 7,757 |
| fixtures (50,000 small files, Unicode / >260-char paths, 160 MB file) | 50,000+ | 3 | 513 | 49,514 |
| mixed (all types in one folder) | 503 | 18 | 348 | 8,706 |

Decoys include: same size + same timestamp, same head/tail with different middle, one byte changed, same name different content, different photos of the same landmark, different excerpts of the same recording or film, archives whose directory is intact but whose data is altered.
Settings: `ReferenceSearchOptions` defaults, mode *Exact + similar*; nothing is overridden by the harness. Production thresholds in effect (also pinned by `CalibrationTests.Production_defaults_use_the_calibrated_thresholds`): image Hamming â‰¤ 8 of 64, video 0.85, audio 0.80, document 0.70 for reference search (library scans keep 0.80), audio/video trims keeping â‰¥ 80 % of the longer duration â†’ *Highly similar*, ZIP/7z/RAR "same contents" only after member data verification.

## Results per category (strict / loose)

| Category | Refs | Cases (expected) | Unsupported-by-design cases | Strict TP | FP | FN | TN | Precision | Recall | F1 | Loose recall | Loose FP |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| images | 60 | 2,230 | 299 | 1,649 | 0 | 581 | 146,270 | 100.0 % | 73.9 % | 0.850 | 83.2 % | 0 |
| videos | 14 | 280 | 0 | 252 | 0 | 28 | 3,864 | 100.0 % | 90.0 % | 0.947 | 90.4 % | 0 |
| audio | 24 | 504 | 0 | 504 | **2** | 0 | 12,646 | 99.6 % | 100.0 % | 0.998 | 100.0 % | 2 |
| documents | 25 | 383 | 38 | 284 | 0 | 99 | 12,867 | 100.0 % | 74.2 % | 0.852 | 74.2 % | 0 |
| archives (zip, 7z, gz...) | 11 | 45 | 0 | 38 | 0 | 7 | 2,837 | 100.0 % | 84.4 % | 0.916 | 84.4 % | **18** (all class 5) |
| other file types (programs, ISO, data files) | 19 | 58 | 0 | 58 | 0 | 0 | 4,920 | 100.0 % | 100.0 % | 1.000 | 100.0 % | 0 |
| fixtures | 3 | 513 | 0 | 513 | 0 | 0 | 49,514 | 100.0 % | 100.0 % | 1.000 | 100.0 % | 0 |
| **Overall** (6 haystacks, mixed folder excluded) | 156 | 4,013 | 337 | 3,298 | **2** | 715 | 232,918 | 99.9 % | 82.2 % | 0.902 | 87.4 % | 20 |
| mixed folder (5 types) | 18 | 348 | - | see [mixed-relabelled](accuracy-reports/mixed-relabelled-2026-12-06.md) | 0 strict | | | 100 % | audio 100 %, images 74.6 %, videos 77.5 %, documents 74.0 %, other 95.2 % | | | 2 (class 5, archives) |

Loose precision: images 100 %, videos 100 %, audio 99.6 %, documents 100 %, other 84.2 % (the 18 class-5 results, see Archives), fixtures 100 %.
Excluding the expected misses (what the product promises): images recall 83.2 % strict / 93.6 % loose, documents 82.3 %, other 93.2 %; videos and audio are unchanged (no expected misses).
**Exact copies:** every byte-identical file (973 across the run counting the mixed folder, including renamed copies, copies with a changed extension, 500 copies among 50,000 files, a 160 MB file, Unicode and >260-character paths) came back as class 1 *Identical copy*; no non-identical file was ever returned as class 1, including the one-byte-changed 160 MB file and the same-size/same-timestamp/same-head-tail decoys.
Failed cases (search errors): 0.
Average search time per reference and evaluator peak working set (includes the harness; each category ran in its own process, one at a time). 2026-11-29 run: images 0.2 s / 269 MB, videos 13.7 s / 139 MB, audio 9.1 s / 140 MB, documents 0.7 s / 328 MB, other 0.1 s / 184 MB, fixtures 0.6 s / 168 MB. 2026-12-06 run on a busier PC (Windows Update was running): images 0.6 s / 271 MB, videos 29.1 s / 136 MB, audio 12.9 s / 138 MB, documents 0.7 s / 321 MB, other 0.1 s / 174 MB, fixtures 1.1 s / 135 MB, mixed 194 MB. The 2.9-5.0 s average per reference over a whole run is dominated by ffmpeg for video and audio.

## Production thresholds in force and how each rule was verified
No threshold was changed during or after the evaluations on 2026-11-29 and 2026-12-06 (the harness overrides nothing: `ReferenceSearchOptions` defaults are used). The rules, the code that enforces them and the automated check:

| Rule | Where | Verified by |
|---|---|---|
| Audio/video trim keeping >= 80 % of the longer file's duration -> **Highly similar**; below 80 % (or durations unknown) -> **Partial match** | `MatchClassifier.TrimHighlySimilarMinKept = 0.80` | `CalibrationTests.Trim_class_depends_on_how_much_is_kept`, `Trim_without_known_durations_stays_partial`; audio recall 100 % in the dataset |
| Document reference search uses 0.70; text >= 0.70 -> Highly similar, below -> Possible match | `SimilaritySettings.ForReferenceSearch()` (UI "Recommended" and the harness use it), `MatchClassifier.DocSimilarMinScore = 0.70` | `CalibrationTests.Document_similar_text_cut`, `Production_defaults_use_the_calibrated_thresholds` |
| Normal library scans keep 0.80 | `SimilaritySettings.DocumentMinSimilarity = 0.80` | same test; `DocKit` scan tests |
| ZIP/7z/RAR "same contents" only after every member was decompressed in memory and matched its listed size + CRC-32; otherwise **Possible match** with an explanation | `ArchiveVerifier` + `ReferenceSearchService` | `CalibrationTests.Intact_zip_verifies_and_altered_data_does_not`; dataset: 18 altered archives -> class 5, 0 strict false positives |
Caveat repeated: these thresholds were chosen after the first run on this same dataset, so the improvement they brought is calibration, not independent confirmation.

## Memory-constrained evaluation
The evaluation harness runs one category per process, writes a checkpoint per finished reference and can resume (`--resume`); it waits (never kills anything) when free RAM drops below 1.2 GB and stops gracefully with exit code 4 if it stays low. Peak working set was 135-321 MB per category. As an extra check the first 8 references of images and documents were re-run with the .NET GC heap capped at 400, 256 and 160 MB (`DOTNET_GCHeapHardLimit`, PowerSaver mode): results were identical to the unconstrained run (images 191/259 strict, documents 120/160 strict, 0 false positives) with a peak working set of 229-296 MB (native memory of the image decoder and SQLite is outside the GC heap).
## Per transformation
Transformations not listed in the table were found in 100 % of cases (strict and loose) at an acceptable class. The dataset's names, by category:
images - bmp, brightness -10/-20, contrast -10/-20, downscale 25/50/75, upscale 150/200, gif-256, hue-shift-10, jpeg q30/q60/q90, jpeg-q95-from-png, mirror-h/-v, mirror-resize75-jpeg75, png-convert, resize50-jpeg60, rotate 90/180/270, tiff-lzw, webp-q90, extension-changed, extension-hidden, renamed-copy, exact-copy;
videos - audio-removed, bitrate 300k/1000k, container avi/mkv/mov (avi below 100 %), metadata-only, mpeg4-avi, res-240p/360p, vp9-webm, x264 crf18/crf28, x265-crf26, renamed-copy, exact-copy;
audio - MP3 128/192/320, AAC m4a 64/128, OGG q3, FLAC, 22.05/48 kHz, mono down-mix, Â±6 dB volume, 2 s and 5 s trims at start and end, 20 % trims (class 4 as labelled), MP3-mono-trim, renamed-copy, exact-copy;
documents - TXT/DOCX/PDF/ODT/RTF/EPUB/PPTX/XLSX/ODP/ODS/CSV cross-format copies, reformat-1/-2, 1 % word edits, renamed-copy, exact-copy.

| Category | Transformation | Label | Cases | Found at acceptable class | Notes |
|---|---|---|---|---|---|
| images | brightness +10 / +20, contrast +10 | fully | 60 / 41 / 60 | 98.3 % / 97.6 % / 98.3 % | one miss each |
| images | crop centre 90 % | fully | 60 | 98.3 % | returned as class 4 (partial match) |
| images | crop centre 80 % | fully | 60 | **61.7 %** | class 4; the other 38 % are not found |
| images | crop centre 70 % | best effort | 60 | 6.7 % | effectively unsupported |
| images | crop corner 80 % | best effort | 60 | 100 % | class 4 |
| images | crop 80 % then resize 60 % | best effort | 60 | 63.3 % | |
| images | minor edit | best effort | 60 | 63.3 % strict / 68.3 % loose | |
| images | crop centre 50 %, corner 60 %, edge 60/80 % | expected miss | 60/60/41/41 | 0 % | not claimed |
| images | rotate 5Â° | expected miss | 60 | 20 % | not claimed |
| videos | container AVI | best effort | 14 | 85.7 % | |
| videos | trim 5 % / 10 % / 20 % from the start | best effort | 14 each | 50.0 % / 57.1 % / 50.0 % | |
| videos | trim 10 % from the end | best effort | 14 | 64.3 % | |
| audio | all 21 transformations | fully / best effort | 24 each | 100 % | |
| documents | 3 % word edits | best effort | 19 | 94.7 % | threshold change 0.80 â†’ 0.70 |
| documents | reordered paragraphs | best effort | 19 | 84.2 % | |
| documents | 15 % word edits | best effort | 19 | **0 %** | |
| documents | first 30 % / 60 % of the text only | best effort | 19 each | **0 %** | no containment measure |
| documents | 25 % edits, HTML copies | expected miss | 19 each | 0 % | no HTML extractor |
| archives | repacked with the same files, extension changed, renamed | best effort / fully | 5 / 30 / 30 | 100 % | |
| archives | overlapping half of the members | best effort | 7 | **0 %** | |
| archives | one char edit in a text file | best effort | 1 | 100 % | |

Not measured separately by this dataset: archives with renamed *members* or different metadata only, corrupt-but-listing-intact archives with *unaltered* hashes elsewhere, nested archives of >1 GB, RAR. Unit tests (`ArchiveAnalyzerTests`, `CalibrationTests`) cover intact vs altered ZIP data; the dataset covers altered ZIP/7z.

## Support level per file type (computed from the numbers, not asserted)
| Type | Level | Basis |
|---|---|---|
| Any file, exact copies | **Fully supported** | 973 / 973 exact copies as class 1, 0 non-identical files as class 1 |
| Audio | **Fully supported** (up to class 4) | recall 100 %, precision 99.6 % (2 FPs of 12,648 negatives; each is a different excerpt of the same source recording) |
| Images | Best effort | precision 100 %; resize/recompress/rotate/mirror/format/brightness/contrast â‰¥ 97.6 %; crops weak |
| Video | Best effort | precision 100 %; re-encodes/resolution/bitrate 100 %; trims 50-64 % |
| Documents | Best effort | precision 100 %; cross-format 100 %; 1-3 % edits 94-100 %; larger edits and partial documents not found |
| Archives | Best effort | no strict FP; same contents repacked 100 %; overlapping archives not found |
| HTML, HEIC, AVIF, camera RAW, legacy DOC/XLS/PPT | Exact only / **untested** | HEIC/AVIF/RAW need optional Windows codecs and were not generated |

## What changed since the first run (2026-11-27) - and an honest caveat
The first run found these problems, and thresholds were adjusted **after seeing those results on this same dataset**: so the improvement below is calibration, not an independent test, and there is no held-out dataset. Real-world performance on other material can be lower.

| Change | Before â†’ after |
|---|---|
| Archive "same contents" requires member data verification (`ArchiveVerifier`) | 18 strict false positives (class 2, score 1.00, altered archives with intact directory) â†’ 0 strict; the same 18 now appear as class 5 *Possible match* with an explanation |
| Audio/video trims keeping â‰¥ 80 % of the duration â†’ *Highly similar* | audio strict recall 81.0 % â†’ 100.0 %; video 79.3 % â†’ 90.0 % |
| Document cut 0.80 â†’ 0.70, "similar text" â‰¥ 0.70 â†’ *Highly similar* | documents strict recall 65.0 % â†’ 74.2 %; 3 % edits 0 % â†’ 94.7 % |
| (side effect) | audio strict precision 100 % â†’ 99.6 %: two decoys (a different excerpt of the same source recording, fingerprint agreement 0.81 and 0.86) now fall into the "trimmed, â‰¥ 80 % kept" rule |
| Images | unchanged: 73.9 % / 100 % |

A ground-truth defect was also found and corrected: three `.ods` files in the *mixed* haystack were labelled as reformatted documents but are byte-identical to the reference (SHA-256 verified), so the product's class-1 answer was right; labels were corrected and the original manifest kept in the test workspace (`records\label-corrections`). No label was changed to make a result look better in any other way.

## Known weaknesses revealed by the numbers
* Crops: only large, roughly centred or corner crops (â‰¥ 80 %) are found, as class 4; 70 % crops almost never.
* Video trims from the start are found only about half of the time (12 sampled frames).
* Documents: edits above ~5 % of the words and "first part of a document" are not found. Document similarity is a shingle Jaccard estimate; a containment measure would be needed for partial documents.
* Archives: only the member list (size + CRC) is compared; archives with partial overlap are not found.
* Audio: the first 60 s are fingerprinted; two different recordings with similar openings can be reported as "trimmed" (see the two false positives).
* The harness cannot measure rare real-world failure modes (damaged media, exotic codecs, huge collections); see [TESTING.md](TESTING.md#known-limits).

## Reproduce
```
dotnet build tests\DupScout.Accuracy -c Release
tests\DupScout.Accuracy\run-evaluation.ps1          # one category per process, per-reference checkpoints, resumes automatically
DupScout.Accuracy.exe perf --warm --cpu-only        # reference-search benchmark
DupScout.Accuracy.exe libscan                       # library-scan benchmark on the same haystacks
```


