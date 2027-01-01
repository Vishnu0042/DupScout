# Test report and known limits

Run: `dotnet test DupScout.sln -c Release`.

**5.3.0 (commit `b940a10`): 1,123 passed, 0 failed, 46 skipped.** Skipped tests need things a checkout does not have: downloaded AI
models, sample photo sets, old test databases, or an environment variable that opts in. With the models supplied
(`DUPSCOUT_TESTDATA` pointing at a folder with `models\<id>\`), 12 of the 46 ran and passed; the other 34 were not run for this release.
Installer and portable package checks are listed in the
[5.3.0 release notes](https://github.com/Vishnu0042/DupScout/releases/tag/v5.3.0).

## Earlier report (version 2.0.0, historical)

Everything below describes 2.0.0 and has not been re-counted since.

**Version 2.0.0, last full Release run (2026-12-06, clean rebuild): 350 tests: 349 passed, 1 skipped, 0 failed**
(about 3 minutes). New since 1.0.0 in the final validation: `PlatformRobustnessTests` (data-folder resolution incl. portable mode, first launch, v1->v2 migration, no-ffmpeg reference search, deny-ACL folder), a "search never modifies anything" test, and the harness memory-guard test. Per-area counts, the failures found and fixed on the way, the safety audit and the installer/portable checks are in
the version reports in [history](history/); measured detection accuracy is in [ACCURACY.md](ACCURACY.md), speed in
[BENCHMARKS.md](BENCHMARKS.md), network behaviour in [OFFLINE_VALIDATION.md](OFFLINE_VALIDATION.md). The area table below is the Phase-1 breakdown
(its counts are from the 1.0 run; the 2.0 additions are listed after it). The skipped test is
`Onnxruntime_is_not_loaded_by_discovery_and_inert_scan_path`: it skips itself when another test in the same process has already
loaded onnxruntime, and it passes when run alone (`--filter Onnxruntime_is_not_loaded`, re-checked for 2.0).

**Added in 2.0:** reference search end to end (16 tests: exact, renamed, resized/re-compressed/rotated/mirrored/cropped images, cross-format and edited
documents, unknown types, decoys with equal size/head/tail, empty folders, Unicode and long paths, missing/unreadable inputs, 300 MB streaming,
cancel/pause, concurrent searches with DB consistency, cache reuse and invalidation of a changed candidate, reference changed during the search,
separate volume root, audio/video, `Describe`, and "a search never modifies anything"), 10 calibration tests (trim class, document cut, archive data
verification, production thresholds), 34 reference-search page-logic tests, 69 accuracy-harness tests (metric maths, manifests, generators, document writers,
evaluator with checkpoint/resume), and the migration to schema v2.
The 30 required behaviour cases of the 2.0 specification map onto these tests plus the ground-truth evaluation (every transformation of the dataset is a case).

| Area | Tests | What is covered |
|---|---|---|
| Engine / scan (`Engine/ExactScanTests`) | 13 | exact duplicates across all extensions incl. unknown ones; same size + same samples but different middle is *not* grouped; empty files; Unicode names; >260-char paths; originals untouched (hash, mtime, attributes) and no temp files in scanned folders; cached-hash reuse on rescan (0 bytes re-hashed); cache invalidation when content changes under identical size+mtime; locked files; cancel then resume; pause/resume; exclusions, patterns, extension filter, hidden files; hard links not counted as wasted space; 1 thread + 128 MB budget; corrupt database recovery |
| Quarantine (`Engine/QuarantineTests`) | 8 | move + hash verify + manifest + restore with timestamps; name collisions never overwrite; restore never overwrites a re-created original; protected system files / files already in the review folder refused; **cross-volume copy-verify-remove path** (via a `subst` drive letter on the same disk); locked file fails gracefully with original intact; crash-interrupted operation reconciliation; history rebuilt from manifests after database loss |
| Safety (`Engine/SafetyTests`) | 3 | no delete/recycle APIs anywhere in `src/` except three audited calls in `QuarantineService`; no network APIs anywhere in `src/` |
| Integration (`Engine/IntegrationTests`) | 2 | real engine + all analyzers: exact copy, resized, rotated image groups with unrelated photos excluded, DOCX vs TXT same text, ZIPs with the same contents, second scan from cache; WAV vs MP3 same signal (needs ffmpeg) |
| Images | 40 | cross-format, resize, re-compression, brightness/contrast, rotations/mirrors (and off when disabled), crops, 20+ unrelated images with zero pairs, flat images, corrupt/truncated/zero-byte, decompression-bomb header guard, BK/multi-index correctness vs brute force, 20k-blob scale |
| Documents / Archives | 44 | same text across DOCX/PDF/TXT/RTF/ODT/â€¦, minor edits, unrelated texts, tiny docs, corrupt files, zip-bomb and XXE payloads, ZIP/TAR/GZ/BZ2/7Z/XZ listing, same-contents vs overlapping archives, 20k scale incl. a 10k-identical bucket |
| Video / Audio | 34 | re-encoded video at several codecs/resolutions, 10 distinct sources not matched, trimmed video (9 of 10 sources), WAV/MP3/FLAC/OGG/AAC same signal, gain changes, unrelated songs, junk files do not hang, missing-tools path, 20k scale |
| GPU / ONNX / hardware | 17 | hand-built ONNX models on CPU and DirectML (GPU/CPU embeddings agree), micro-batching under 64 concurrent calls, inert without a model, LSH recall, hardware enumeration, CPU/GPU benchmark |
| UI logic | 54 | diff algorithm, CSV escaping, selection helpers |

Other verification done: solution builds with 0 errors (a few xUnit analyzer style warnings remain in tests); published self-contained build launches and scans; the
installer was installed silently (per-user, no admin), launched and uninstalled; live scans of a generated demo tree (35 files)
and of a real 5,578-file tree (1.4 s, no errors); the running app opened **no TCP/UDP endpoints** during a scan
(`Get-NetTCPConnection` for its process was empty); screenshots of every page in light and dark were reviewed by the UI workers.

## Not executed / limited by this environment (reported honestly)
* **Real external/USB/network drives**: only a `subst` virtual drive on the system disk was available, so cross-volume logic is tested but
  not on physically separate volumes; network shares untested.
* **Low-memory conditions**: tested with a 128 MB soft budget on a small tree; no real memory-pressure/OOM test.
* **Permission denied by ACL**: locked files (sharing violations) are tested; files denied by NTFS ACLs were not.
* **WebP, HEIC, AVIF and camera RAW** decoding: this machine lacks the codecs/sample files; the code path (WIC) is generic but unverified.
  Files whose codec is missing are exact-hash only.
* **RAR**: only a hand-built stored RAR5 sample was tested (compressed, RAR4, multi-volume untested). 7z/xz/bz2 were tested with 7-Zip-made samples.
* **ARM64**: `build.ps1 -Arm64` compiles a win-arm64 publish; never executed on ARM hardware.
* **200% display scaling, drag and drop, Clear-index dialog, ONNX import dialog** were not exercised by hand. Scheduled-task registration was
  tested by the shell worker without admin.
* **Real-model GPU benefit**: measured only with synthetic ONNX models of two sizes; no downloadable production model was used.
* **Very large scale** (millions of files) was not run; 100k-file synthetic scans are in [BENCHMARKS.md](BENCHMARKS.md). Index records are
  held in memory (â‰ˆ1-2 KB/file), so ~1 M files need roughly 1-2 GB RAM.

## Known limits
* **2.0 measured weak spots** (details and numbers in [ACCURACY.md](ACCURACY.md)): crops below 80 % are rarely found, video trims from the start are found
  about half of the time, documents edited by more than a few percent or reduced to their first part are not found, archives with only partly overlapping
  contents are not found, audio can report a different excerpt of the same recording as a "trimmed" copy (2 of 12,648 decoys). The accuracy numbers come from
  synthetic transformations of public-domain material and thresholds were calibrated on that same dataset: there is no held-out set.
* HDD, USB and network drives, HEIC/AVIF/RAW and real ONNX models were not measured; running with the network disabled was not performed (see OFFLINE_VALIDATION.md).
* **Crops** are detected when they roughly align with the sampled crop windows (three window sizes on a grid) and keep the aspect ratio:
  in random tests 45 of 48 crops of 75-95 % were matched, ~40 % of 70 % crops. Different-aspect crops, crops that are also rotated,
  perspective changes and overlays are not detected.
* EXIF orientation is ignored (rotated copies are found through the rotation matcher instead); SVG and PSD are exact-hash only.
* **Video**: trimmed-version detection is best effort (12 sampled frames); fast-changing content may be missed. **Audio**: first 60 s only.
* **Documents**: legacy binary DOC/XLS/PPT are exact-only; encrypted files are skipped; PDF vs. Office formats usually yields *Similar text*
  rather than *Same text*. A pathological single PDF page can't be cancelled mid-page.
* **Cache**: a change confined to unsampled bytes with identical size *and* modified time is not noticed until the index is cleared.
* Similar-file groups are connected components of pairwise matches, so very large chained groups are flagged *Needs review* instead of being trusted.
* Similarity scores are algorithm-specific (hash distance, frame agreement, bit-error rate, Jaccard estimate, cosine) and are not probabilities.


