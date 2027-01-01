# DupScout 5.1.3: safety, data-integrity and hard-disk audit (before a 1 TB HDD scan)

Audit date 2026-12-08. Base: **5.1.2** (tag `v5.1.2`, the latest release, also the version installed on this machine). Branch `v5.1.3-safety-audit`, released as 5.1.3 (tag `v5.1.3`; release verification in PROJECT_STATUS.md).
Machine: Windows 11 Home 26300, i7-13645HX (20 logical processors), one NVMe SSD (`Get-PhysicalDisk`: KIOXIA, MediaType SSD). **No hard disk was attached, so nothing in this report was measured on an HDD.** Last-access updates on this machine: `fsutil behavior query disablelastaccess` = 1 (disabled).
Your data, your real hard disk and your installed DupScout were never touched: every test used generated files in `%TEMP%\dupscout-*` folders or a scratch folder, every packaged-app run used its own data folder (`DUPSCOUT_DATA`), and the real install's registry key, files and shortcuts were fingerprinted before and after (section F).

Status words: **Verified** (run and observed), **Automated** (a test fails if it breaks), **Code** (established by reading the code), **Not tested**.

---

## A. Safety assessment

| Question | Answer |
|---|---|
| Is the application safe for read-only scanning? | **Yes, on the evidence below.** The scan, the content analysers (pictures, video, audio, documents, archives), "Find similar to a file" and the Photos quality pass open the scanned files only with `FileMode.Open` + `FileAccess.Read` (shared read/write/delete), write nothing next to them, start ffmpeg only with output to a pipe, and keep their database, logs and caches in DupScout's own data folder. A scan made with write, delete and attribute rights **denied** on every scanned file and folder produced exactly the same duplicate groups as a normal scan (Automated): a scan needs no write access to your data at all. |
| Known risks? | (1) The drive itself: reading 1 TB end to end is a heavy job for any program, and a drive with weak sectors may fail during it. That is not caused by DupScout and cannot be prevented by it (see E). (2) Before 5.1.3, a power cut or Windows crash at a specific moment of a **user-confirmed cross-drive move or restore** could make the next start-up delete the only remaining copy of that file (F1, High, fixed). Scanning was never involved. (3) With default settings DupScout reads up to 10 files at once on this CPU and re-reads pictures with 19 threads in the verification step; on a hard disk this means much head movement (F2, fixed by the new hard-disk friendly mode). |
| Can original data be modified? | **Not by scanning** (Code + Automated + Verified on the packaged exe). Only the "Move to review folder" / "Restore" functions change files, and only after you confirm a summary dialog. Windows itself may update a file's *last-access* time when it is read, depending on a Windows setting (F7); that is not file content and DupScout cannot avoid it without opening files for writing, which would be worse. |
| Can scanning damage files? | No path found. Reading is the only operation; a failed, cancelled, paused, killed or crashed scan leaves the files byte-identical (Automated and Verified, section C). |
| Unnecessary stress on an HDD? | With 5.1.2 defaults: yes, unnecessary *head movement* (many files read in parallel, picture re-reads in parallel). It is not harmful to a healthy drive (drives are built for random access), but it is slower and noisier. 5.1.3 adds **hard-disk friendly reading** (one file at a time in every reading step), ticked automatically and visibly when a chosen folder is on a hard disk. One cost remains: a **first** scan with picture similarity re-reads pictures during verification (measured 17.9 x the picture bytes on a test set, F5); exact-only scans do not. |

---

## B. Findings

| ID | Severity | Where | Finding | Reproduction | Status |
|---|---|---|---|---|---|
| F1 | **High** (data loss, needs a confirmed cross-drive move or restore **and** a power cut / OS crash in a seconds-wide window) | `QuarantineService.RecoverCore`, `SweepStalePartials` (start-up recovery) | A cross-drive move copies to `name.dupscout-partial`, verifies SHA-256, renames, then deletes the original. Each drive commits its own file-system journal lazily, so after a power cut the original's deletion can be on disk while the review drive lost the rename: the verified copy is left under the temporary name and is the **only** copy. At the next start, `SweepStalePartials` deleted every such file older than 10 minutes, and the copy carries the original's (old) modification time, so it was deleted at once; `RecoverCore` also deleted it unconditionally. The same applied to cross-drive **restores** (`~xxxxxxxx.dupscout-partial` in the original folder after the review copy was removed), and to temporary copies the journal did not know (the database can lose its last seconds in the same power cut). | `PowerLossRecoveryTests`: recreates the exact disk + journal state. On the 5.1.2 code 3 of 5 tests fail (copy deleted, restore copy deleted, unexplained copy deleted). | **Fixed.** A temporary copy is removed only when the file provably exists elsewhere (original still in place, or the copy is not the verified one: the original is only ever removed after the copy's SHA-256 equalled the journal's). A verified copy with no original and no final copy is **completed** (renamed; the item becomes "Moved", restorable). A restore copy matching an item whose file exists nowhere else is put back under the original name (never over an existing file). Anything else that could be a last copy is **kept** and logged. 5 tests, all pass. |
| F2 | Medium (HDD efficiency / wear, not data) | `PerformanceSettings.Resolve`, `FileEnumerator.RunAsync`, `ImageAnalyzer` verification | Concurrent reads with the shipped default (Balanced) on this 20-thread CPU: folder listing 8 workers; fingerprints, SHA-256 and content reading **10 files at once**; picture verification re-reads candidate pictures on **19 threads** (`ProcessorCount - 1`), ignoring the speed mode and the "files at a time" setting. Power saver still reads 5 at once. On a mechanical disk this makes the head jump between files continuously. | Code; numbers in section D. | **Fixed (opt-in, auto-suggested):** new *Hard disk (HDD) friendly: read one file at a time* (New scan > Speed and computer load). It reads one file at a time in every reading step: folder listing (1 worker), fingerprints, SHA-256, content reading, the picture re-reads of verification (a read gate; CPU work keeps its threads) and ffmpeg (1). It is ticked automatically, with a visible note, when a chosen folder is on a drive Windows reports as having a seek penalty (`IOCTL_STORAGE_QUERY_PROPERTY`, opened with no access rights, no administrator). Default behaviour on SSDs is unchanged. Same groups in both modes (Automated, fresh indexes). |
| F3 | Low | `ImageAnalyzer.Match` verification loop | **Pause** did not hold the picture verification step: CPU work and picture re-reads continued while the window said "Paused". | Code. | **Fixed:** the loop waits at Pause (between ranges of 16 pairs). Other matchers work on cached data only (no file reads). |
| F4 | Low (HDD efficiency) | `PhotoIntelligence.IndexCoreAsync` (Photos page, user-started) | Each AI feature you tick (similar photos, description search, objects, faces, quality) reads **every** picture again: up to five full passes. It honours Cancel but not Pause (`new ScanControl()`). | Code. | Not changed. It now inherits hard-disk friendly reading from the last scan's settings. Recommendation: on the HDD, run only the features you need, and not in the same session as the first scan. |
| F5 | **Medium** (HDD time and load on a FIRST picture scan, not data) | `ImageAnalyzer` verification (`FeatCache`: 24 ORB feature sets per thread, about 0.6 MB native each) | Measured: a cold scan of 336 JPEGs (65.9 MB) asked Windows for **1,177 MB of reads = 17.9 x the pictures**; **956 MB (81 %) in "Verifying candidate matches"**, 168 MB (2.5 x) in "Reading images". Candidate pairs are sorted by their first picture, so that one stays cached; the *second* picture of every pair that needs the geometric (ORB) check is decoded again from the file, roughly one full picture read per such pair. D34 measured 22.6 candidate pairs per picture on a 100,000-picture library, so a first scan of a large photo collection can read each photo roughly 10-20 times (ESTIMATE from these two measurements; not measured on real photos or on an HDD). On an SSD this is mostly served from Windows' cache; on an HDD with a collection larger than the cache it means many extra random reads and hours. Warm rescans re-verify nothing (verdict cache), so it is a first-scan cost. | `ReadAmplificationTests` (opt-in), per-stage numbers in section D. | **Not fixed** (it needs a redesign of the pinned verification code: keeping compact features for all candidates; too risky for this audit). Mitigations: an *exact-duplicates-only* first scan does not run this step at all; HDD-friendly mode makes the re-reads strictly one at a time; scan picture folders in parts. |
| F6 | Info | `AppPaths` (portable mode) | The portable ZIP keeps its database and logs in `data\` next to `DupScout.exe`. Unzipped onto the drive being scanned, DupScout writes its index (about 10 KB per picture, ~1 GB at 100,000 pictures) to that drive, and if that folder is inside a scanned folder it indexes its own files. | Code. | Recommendation: use the installed app (data in `%LOCALAPPDATA%` on C:) or unzip the portable copy on C:. |
| F7 | Info | Windows | Reading a file can update its last-access time (NTFS: only when `disablelastaccess` allows it; FAT/exFAT keep a last-access date). This is metadata, not content. DupScout could only suppress it by opening files with write-attribute access, which is worse. | `fsutil behavior query disablelastaccess` (read-only). The integrity tests compare last-access times and report them: 0 changes on this machine. | Documented. |
| F8 | Info | `Database.Open` (`synchronous=NORMAL`, WAL) | A power cut can roll back the last seconds of the index / results database. It is a cache; scanned files are not affected; the quarantine journal is also written to JSON manifests. | Code; `MigrationSafetyTests` cover damaged / truncated / WAL-damaged databases. | Documented. |
| F9 | Low | `App/Controls/Imaging.cs:126` (video thumbnails in the UI) | ffmpeg gets `-i <path>` without the `file:` prefix the analysers use. Paths are always absolute (`C:\...`, `\\server\...`), so ffmpeg cannot read them as a protocol; output goes to `pipe:1`. | Code. | Not changed (no practical risk). |
| F10 | Info | `FileEnumerator` / `RemovalPlan` | With *follow folder links* switched on, a link back to a parent lists files a second time (the loop guard stops it after one level: 3,098 entries for 1,549 files in the test). The removal planner refuses the second path of the same directory entry, so it can never be "moved as a duplicate of itself" (`QuarantineAuditTests`). Default: links are not followed. | `DataIntegrityAuditTests` run 2. | Documented; keep the default. |
| F11 | Low | `WicDecoder.MaxPixels` | Decompression-bomb guard by header (300 megapixels). A huge PNG can still need a large native buffer while it is scaled (not measured). | Code. | Not changed; hard-disk friendly mode decodes one picture at a time. |
| F12 | Info | earlier versions | Zero-byte `onnxruntime_profile__*.json` files in the repository root and the install folder come from the 5.0.0 GPU-diagnostics bug (profiling wrote into the working directory). Fixed in 5.0.x and guarded by `OnnxProfilingTests`; the GPU diagnostics run only from the Performance page, never in a scan. | Code + test. | Already fixed. |

No finding concerns the scan writing to, renaming, moving, deleting, truncating or changing the attributes, permissions, timestamps or streams of scanned files.

---

## C. Evidence

### C1. Every place the program can write (static inventory of `src`, excluding generated `obj`)
| Writer | What it writes | Can it touch scanned data? |
|---|---|---|
| `Database`, `Store*` | `dupscout.db` (+ `-wal`, `-shm`, `.bak-vN`, `.corrupt-*`) in the data folder | No: fixed path in the data folder. |
| `FileLog` | `logs\dupscout-yyyyMMdd.log` (append); logs older than 30 days are emptied (truncate, links skipped) | No: data folder only. |
| `AppSettings` | `settings.json` (temp + rename) | No. |
| `ModelStore`, `ModelDownloader`, `SettingsPage` model import | `models\` in the data folder (staging, verify, swap) | No: path-confined, tested. |
| `QuarantineService` | review folder, `_manifests\`; and the *user-confirmed* move/restore of selected files | Only after the confirmation dialog (`ReviewDialog`, `RemovalPlanDialog` are the only callers of `Execute`; `Restore` only from the Review page / Undo). Never from a scan, a schedule, or start-up (start-up recovery only settles DupScout's own `.dupscout-partial` copies, see F1). |
| `RefSearchExport`, `CsvWriter`, `ResultsPerfProbe` | file chosen in a Save dialog / QA switch | User-chosen target. |
| `App.xaml.cs` `--screenshot`, `--gpu-diag`, QA key logs | only with developer command-line switches or `DUPSCOUT_QA_*` variables | Not in normal use. |
| `GpuDiagnostics` | ONNX profile in `%TEMP%` (truncated afterwards) | No. |
| `Process.Start` | ffmpeg/ffprobe (argument list, `file:` input, `pipe:1` output, no `-y`, below-normal priority, killed on timeout); `explorer.exe`; shell-open of a result you double-click (programs/scripts ask first); `schtasks`/PowerShell for schedules you register | No write to scanned folders. |

Read sites (all `FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete` unless noted): `Hasher.OpenRead` (quick fingerprint, SHA-256, identity, final path), `WicDecoder`, `ImageProbe`, `JpegInfo` (EXIF), `EmbeddingImage`, `DocumentAnalyzer`, `DocumentText`, `ArchiveAnalyzer`, `ArchiveVerifier` (in-memory decompression, byte caps), `TextCompare`, `ImageComparer`, `CompareHelpers`, UI `Imaging` thumbnails. `RemovalPlan` opens a selected file with `FileShare.None`, read-only, only to tell you it is locked before a move. No `FileMode.Create/OpenOrCreate/Truncate/Append`, `FileAccess.Write` or `DeleteOnClose` exists on any path that can receive a scanned file outside `QuarantineService`'s confirmed move/restore (guard tests `SafetyTests`, `LinkAndWriteSafetyTests` pin the delete and move sites).

Folder walk (`FileEnumerator`): folder links/junctions are not followed unless you switch it on (then a loop guard by real target); cloud "online-only" files are skipped (no download is triggered); unreadable folders are skipped and counted; Windows/system folders, `System Volume Information`, `$Recycle.Bin` are skipped by default; hidden files are skipped by default.

### C2. Automated tests added in 5.1.3
| Test | What it proves |
|---|---|
| `DataIntegrityAuditTests.Every_scan_mode_...` | A disposable dataset (1,619 entries: 13 pictures incl. EXIF-rotated, resized, rotated, re-compressed, PNG, damaged; DOCX/PDF/TXT; ZIP; WAV/MP3/MP4 made by ffmpeg; 1,500 small files with 150 twin pairs; three 48 MB files of which one differs by a single byte; empty, read-only, hidden, system, unicode/emoji, >260-character, 30-level-deep names; a file with an alternate data stream; a file you may not read; a junction back to the top) is snapshotted (entry list, SHA-256, size, creation and write time, attributes, owner + ACL, alternate streams; last-access reported) and re-checked after **13 runs**: defaults while another program holds a file exclusively, one file keeps growing and one vanishes mid-scan; HDD-friendly + hidden + system + following links; Power saver; High performance; warm rescan; cancelled; paused and resumed; Find similar to a file; Photos quality pass; two scans at the same moment. All analysers ran (pictures 12, documents 4, archives 2, audio 2, video 2 analysed). Result: **0 added, 0 removed, 0 changed** after every run; last-access: 0 changed. Also asserts: the same-size file that differs in one byte is never grouped; the locked file is never grouped on a guess. |
| `...A_scan_with_write_delete_and_attribute_rights_denied...` | Deny ACE (write data, append, write attributes / extended attributes, delete, delete children) on every file and folder, checked in force; the scan (default and HDD-friendly) finds **exactly the same groups** as an unrestricted scan and the dataset is unchanged. |
| `...Hard_disk_friendly_reading_finds_exactly_the_same_groups...` | Fresh index each: Balanced vs HDD-friendly give identical group lists (158 exact, 6 similar). |
| `...A_database_that_fails_in_the_middle...` | The index loses a table while the scan writes (`DROP TABLE features`): the scan stops with an error; the dataset is unchanged. |
| `...Read_errors_and_a_crashing_analyzer...` | An analyser that throws on every file and in matching: errors are reported, exact duplicates are still found, the dataset is unchanged. |
| `PowerLossRecoveryTests` (5) | F1 (see B). |
| `HddFriendlyTests` (6) | one file / one ffmpeg in every speed mode, threads kept; old settings files read as "off"; drive detection never throws (network path, invalid path: unknown). |
| `ReadAmplificationTests` (opt-in, `DUPSCOUT_IO_AUDIT=1`) | bytes read and written per byte of pictures, cold scan, default vs HDD-friendly (section D). |

Changed existing tests (deliberately): `QuarantineReviewFixTests.Startup_sweep_removes_only_old_unfinished_copies_of_our_own_pattern` now expects an unexplained `.dupscout-partial` in the review folder to be **kept** (it could be the last copy, F1); `LinkAndWriteSafetyTests` allows 2 more `File.Move` sites in `QuarantineService` (the two recovery renames); `PairVerdictCacheTests` pinned verifier hash updated without a `VerdictVersion` bump (D35: read scheduling only, no decision change; cached verdicts stay valid).

### C3. Results
| Run | Total | Passed | Failed | Skipped |
|---|---|---|---|---|
| Full suite, final tree (`dotnet test tests/DupScout.Tests -c Release`) | 1,088 | **1,043** | **0** | 45 |
| Full suite, first run (before the fixes below) | 1,087 | 1,042 | 5 | 40 |
| Full suite, second run | 1,088 | 1,041 | 2 | 45 |
| New safety tests alone (`DataIntegrityAuditTests`, `PowerLossRecoveryTests`, `HddFriendlyTests`) | 16 | 16 | 0 | 0 |

* First run, 5 failures: the expected pinned-verifier hash guard (resolved by D35), and 4 `AiModelsTests` that used `Skip.IfNot` inside `[Fact]` and so failed instead of skipping because the external model folder `C:\dev\dupscout-testdata` is no longer on this machine (pre-existing test defect, fixed with `[SkippableFact]`).
* Second run, 2 failures: `QualityAssessorTests.Ten_twelve_megapixel_jpegs_are_assessed_quickly` (4,863 ms) and `ScaleAndIndexTests.Match_20k_synthetic_images_is_fast...` (20,961 ms), wall-clock limits under parallel test load; both passed alone twice and in the final full run (the same two tests are named as load-sensitive in the 5.0 notes).
* **45 skipped, and why (coverage is LOWER than the 5.1.2 run, which skipped 3):** the external test data used by earlier releases (`C:\dev\dupscout-testdata` with the AI models and sample photos, `C:\dev\dupscout-v4\*` and `C:\dev\dupscout-v5\*` with copies of earlier databases) is no longer on this machine, so the real-model AI/GPU/face tests (about 33) and the copies-of-real-old-databases migration tests (9) skip themselves; plus the opt-in model download, the order-dependent ONNX discovery test and the opt-in read-volume measurement. None of the skipped tests exercise the scan read path or the quarantine; the synthetic migration tests (every earlier layout) did run and passed.
* **Packaged exe, end to end** (`C:\dev\dupscout-5.1.3-candidate\publish-win-x64\DupScout.exe`, isolated `DUPSCOUT_DATA`, independent PowerShell snapshot: SHA-256, size, creation/write time, attributes, alternate streams of 30 entries incl. pictures, WAV/MP4, ZIPs, 20 MB twins, unicode folder, read-only, hidden, a Zone.Identifier stream): a headless scan **killed after 1.5 s** -> 0 differences; then a default scan (exit 0, 24 files, 5 exact groups) and an HDD-friendly + hidden scan (exit 0, 25 files) -> **0 differences**. DupScout wrote only `dupscout.db`, `settings.json` and one log, all in its own data folder.
* **Data-integrity verification result: no file, folder, time, attribute, permission or stream of any test dataset changed in any run (19 compared runs in total).** Last-access times: 0 changed (Windows setting on this machine: disabled).

**Not performed (and why):** real HDD (none attached), real 1 TB volume, real photo library (rule: no personal data), exFAT/FAT32 and network volumes (none available; creating a test volume needs administrator rights), real USB unplugging and real power loss (simulated by recreating the disk state, F1, and by killing the process), disk-full of the data folder (needs a small volume: administrator rights; code: SQLite reports "disk full", the scan stops, nothing is written elsewhere), Windows shutdown during a scan (equivalent to the kill test from the files' point of view), the real installer (same AppId as your install), AI-model passes of the Photos page (models not on this machine; they use the same read-only decoders).

---

## D. Performance and hard-disk behaviour

**Concurrency (files read at the same time), this 20-thread CPU** (`PerformanceSettings.Resolve`):

| Step | Power saver | Balanced (default) | High performance | **HDD-friendly (any mode)** |
|---|---|---|---|---|
| Folder listing | 5 | 8 | 8 | **1** |
| Quick fingerprint (3 x 64 KB per same-size file), SHA-256 (survivors only) | 5 | 10 | 20 | **1** |
| Content reading (decode pictures, read documents/archives/audio) | 5 | 10 (memory budget 2 GB / 96 MB) | 20 | **1** |
| Picture re-reads in verification | 19 | 19 | 19 | **1** (19 CPU threads keep matching) |
| ffmpeg / ffprobe processes | 1 | 3 | 10 | **1** |

**What is read.** Folder entries once. Files with a unique size: never opened by the exact check. Same-size files: 3 x 64 KB (head/middle/tail). Full SHA-256 only for files whose size and fingerprint both match another file. Pictures: decoded once at about 128 px (JPEG decodes at reduced size, but the whole file is read), then candidate pairs are decoded again in verification on a first scan (F5). Documents: text extraction; archives: the central directory / headers (7z/RAR headers only, ZIP/TAR streams up to 1 GB through CRC); audio: first 60 s; video: ffprobe + 6-12 single-frame seeks. Warm rescans: unchanged files (size, time, 3-window fingerprint) are not read in full again and verified pairs are not re-verified.

**Read volume (cold scan, measured, `ReadAmplificationTests`, 336 JPEGs, 65.9 MB, 48 exact copies and 48 resized copies; counted with `GetProcessIoCounters`, which includes reads Windows served from its cache):**

| Stage | Default (Balanced) | HDD-friendly |
|---|---|---|
| Finding files | 0 MB | 0 MB |
| Quick fingerprints (same-size files) | 18.6 MB | 18.6 MB |
| SHA-256 (fingerprint matches only) | 21.4 MB | 21.4 MB |
| Reading images (decode + header) | 168.1 MB | 158.8 MB |
| Finding candidate pairs (index) | 13.0 MB | 12.9 MB |
| **Verifying candidate matches** | **956.1 MB** | **985.0 MB** |
| Total | 1,177 MB = 17.9 x, 295,392 read calls | 1,197 MB = 18.2 x, 302,943 read calls |
| Written (own data folder only) | 7.1 MB | 7.0 MB |
| Time on this SSD | 7.4 s | 38.4 s |

Same groups in both (48 exact, 48 similar). HDD-friendly does not reduce the volume, it serialises it; F5 explains where it comes from. For **non-picture** files the volume is small: unique sizes are never opened, same-size files cost 192 KB, and only true candidates are read completely once.

**Writes.** Only to the data folder: the index (5.1.1 measurement: 996 MB for 100,000 pictures; about 10 KB per picture, less for other files), the daily log (one line per unreadable file), settings. Nothing in scanned folders, no temporary files (no scan code uses the temp folder).

**Memory.** Measured in 5.1.1 (V5_1_1_SCALE_REPORT): 100,000 pictures, peak 3.0-3.3 GB private, no leak; feature blobs are read lazily; a memory governor compacts at large sizes. The file list itself is kept in memory (about 0.3-0.5 KB per file, ESTIMATED, so roughly 0.5-1 GB at one or two million files); not measured above 100,000 files. Large files: streamed with 1 MB (SHA-256) / 64 KB buffers, never loaded whole.

**Recommended settings for your 1 TB HDD**
1. Tick **Hard disk (HDD) friendly** (it ticks itself if Windows reports the drive as a hard disk; USB adapters sometimes do not report it: then tick it yourself).
2. Keep Balanced (CPU work stays parallel; disk reading is one file at a time anyway). Leave *Skip Windows and system folders* on, *Follow folder links* off, *Include hidden files* off unless needed.
3. First run: only the families you need (for example Exact + Pictures). Video/audio/documents/archives each add their own reading.
4. Use the installed app, not a portable copy on that drive (F6).
5. Photos page AI features: later, one at a time (F4).
6. Pause and Cancel are safe at any time; cancelled work is kept and the next scan continues.

---

## E. Final recommendation

**Would I consider 5.1.3 sufficiently safe for a detailed read-only scan of about 1 TB of important data on a mechanical HDD? Yes, for the scan itself, with the conditions below.** I would not say the same about 5.1.2 without the conditions, and nothing here replaces a backup.

What the evidence supports:
* No code path from scanning, matching, reference search or the Photos quality pass opens a scanned file for anything but reading, creates anything in a scanned folder, or changes a name, time, attribute, permission or stream (C1, static).
* 13 scan modes over a 1,619-entry dataset with every analyser, including cancel, pause, a killed packaged process, a failing database, a crashing analyser and two simultaneous scans: zero changes (C2, C3). A scan with write rights **denied** on every file and folder gave identical results, so the scan does not need write access at all.
* Moving and restoring happen only after your confirmation; the power-cut weakness in that path (F1) is fixed and tested.

What the evidence does NOT cover (so the "yes" is not unconditional):
* **No real HDD, no 1 TB volume, no real photo library, no exFAT/FAT32 or network volume, no real USB disconnection, no real power loss** were tested on this machine. Behaviour on those is established by code reading and by simulations (vanishing files, locked/denied files, killed process).
* The drive's own health. A full read of 1 TB is the heaviest job an old drive may get; if it has weak sectors, reading may fail or worsen them whatever program reads. DupScout does not repair, write, retry endlessly or "fix" anything; it records the file as unreadable and moves on.
* First-scan picture verification costs many extra reads (F5): expect hours on a large photo collection on an HDD.

Conditions I would apply before your scan:
1. **Have a backup of the 1 TB, or at least of what you cannot lose, before the first full read**, and check the drive's health first (for example CrystalDiskInfo, or the read-only `Get-PhysicalDisk | Get-StorageReliabilityCounter` in PowerShell). If health is "Caution"/"Bad", copy your data off before anything else.
2. Use **5.1.3**, installed (data folder on C:), with **Hard disk (HDD) friendly** ticked.
3. First pass: **exact duplicates only** (untick pictures/video/audio/documents/archives). That reads only same-size files and is the gentlest useful scan. Add picture similarity afterwards, folder by folder if the collection is large.
4. Do not use *Move to review folder* until you have read the groups. Nothing moves without the summary dialog, and moves are reversible, but your data is better left where it is until you are sure.
5. Keep the drive on a stable connection (a rear USB port or SATA) and do not let the PC sleep mid-scan; Pause and Cancel are safe at any time.

---

## F. Changes in this branch and release status
| File | Change |
|---|---|
| `src/DupScout.Core/Quarantine/QuarantineService.cs` | F1: `SettleItemPartial`, `SettleRestoreTemp`; `SweepStalePartials` and `RecoverCore` only remove a temporary copy when the file provably exists elsewhere, complete a verified last copy, keep anything else. |
| `src/DupScout.Core/Models/Options.cs` | `PerformanceSettings.HddFriendly` (default off): `Resolve()` gives 1 file and 1 ffmpeg at a time. |
| `src/DupScout.Core/Scanning/FileEnumerator.cs` | 1 folder-listing worker when HDD-friendly. |
| `src/DupScout.Core/Analysis/IContentAnalyzer.cs`, `Scanning/ScanEngine.cs` | `MatchContext.FileReadGate`, `MatchContext.WaitIfPaused`, set by the scan. |
| `src/DupScout.Core/Analysis/Images/ImageAnalyzer.cs` | read gate around the two picture decodes of verification; Pause between ranges (F2, F3). No threshold, decode size or decision changed; `VerdictVersion` stays 3 (D35). |
| `src/DupScout.Core/Hardware/DriveKind.cs` (new) | HDD detection (seek-penalty query, no access rights, no admin). |
| `src/DupScout.App/Pages/NewScanViewModel.cs`, `NewScanPage.xaml` | check box *Hard disk (HDD) friendly: read one file at a time* with explanation; auto-ticked with a note when a chosen folder is on an HDD (unless you changed it); shown in the scan summary; saved with the last scan (the Photos page uses it too). |
| `Directory.Build.props` | Version 5.1.3. |
| Tests | new: `DataIntegrityAuditTests` (5), `PowerLossRecoveryTests` (5), `HddFriendlyTests` (6), `ReadAmplificationTests` (1, opt-in). Changed: see C2. `AiModelsTests`: 4 tests marked `[SkippableFact]` (they called `Skip.IfNot` inside `[Fact]` and therefore FAILED instead of skipping when the external model folder is absent; pre-existing test defect). |
| Docs | this report; `PROJECT_STATUS.md`, `TECHNICAL_DECISIONS.md` (D35), `USER_GUIDE.md` (HDD option, F5 advice). |

**Release status: no release was made.** Nothing was committed, tagged or pushed; `dist\` was not written (the 5.1.2, 5.1.1 and 5.1.0 files were re-hashed afterwards and match `SHA256SUMS-5.1.2.txt` / earlier hashes). A **candidate** was built outside the repository in `C:\dev\dupscout-5.1.3-candidate\` (not in `dist\`):

| Check | Result |
|---|---|
| `DupScout-5.1.3-setup.exe` (real script, unsigned) | compiles (ISCC 37 s). **Not run** (same AppId as your installed 5.1.2). SHA-256 `C5EC0092779D8AC43BB33F7BD74F2E3DB831F0AA92D4B433D712C213DDBCFA30` |
| `DupScout-5.1.3-win-x64-portable.zip` | builds (with `portable.txt`); extracted to a scratch folder it starts, responds, creates `data\` next to the exe; stopped by PID (the first-run Welcome dialog is modal, as in 5.1.x). SHA-256 `0A36DE7E70CA1E8657BD5A8ECB253F5ADEF195FE01300C45DFB500AACFFEDCF3` |
| Test-only installer variant (own AppId `{A7D3C1E4-...}`, own name and task folder; 8 identity strings changed) | silent install to a scratch folder: exit 0, 289 files, exe 5.1.3, uninstall key written; app starts and responds (isolated data folder); uninstall **while running refused** (exit 1, nothing removed); after closing: uninstall exit 0, key removed, 0 program files left, Start-menu entry removed, data folder kept. |
| Packaged exe end to end | see C3. |
| Your installed 5.1.2 | registry key, 292 files (size + time), Start-menu shortcut and all scheduled tasks identical before and after. Your data folder `%LOCALAPPDATA%\DupScout` was not used by anything I ran (its recent changes, 20:58-21:31, are your own session: a GPU check and a manual scan you cancelled, before my first test). |

To release: commit the branch, build with `build.ps1` (it writes `dist\` and refuses to overwrite existing versions), write `SHA256SUMS-5.1.3.txt`, tag `v5.1.3`. I did not do these steps because you asked for no release before verification and they are publishing actions for you to approve.
