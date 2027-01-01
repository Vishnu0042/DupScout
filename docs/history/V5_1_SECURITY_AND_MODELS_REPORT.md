# 5.1 security audit and model management (what was checked, found, changed)

Everything below was read from the code or produced by a command/test in this branch. "Not verified" says what was not.

## 1. Dependencies
`dotnet list DupScout.sln package --vulnerable --include-transitive` (nuget.org, 2026-12-07): **no vulnerable package in any of the five projects** (Core, App, Tests, Bench, Accuracy). Nothing was updated.
NU1510 ("ProtectedData will not be pruned"): the explicit `System.Security.Cryptography.ProtectedData` reference was removed (the type is in the .NET 10 shared framework). Core, App and tests build; the DPAPI face-template round trip tests pass.

## 2. Everything the app writes to disk
| Where | What | Sensitive? |
|---|---|---|
| `<data>\dupscout.db` (+ -wal/-shm) | files, features, groups, people, model provenance | paths, names and which face is whom in plain text; **face templates DPAPI-encrypted**; erase button removes people data and VACUUMs |
| `<data>\settings.json` (+ .tmp then rename) | settings, folders | folder paths |
| `<data>\logs\dupscout-yyyyMMdd.log` | scan roots, failed file paths, exception text | **paths**; no names, templates or landmarks (test pins the people code). New: logs older than 30 days are emptied at start (truncated, not deleted) |
| `<data>\models\` | models, `<id>.download` (partial downloads, never listed as installed, removed after 14 days idle), `.dupscout-model.json` receipts | no |
| review folder + `_manifests` | moved files, JSON journal of original paths | paths (by design: needed to restore) |
| user-chosen CSV / JSON exports | group lists with paths | by the user's action; CSV neutralises formula prefixes |
| `%TEMP%\dupscout-ortprofile-*` | ONNX Runtime node timings of the diagnostic GPU test (truncated afterwards) | operator names only, no paths (test) |
| QA switches `--screenshot`, `--gpu-diag`, `DUPSCOUT_QA_PERF` | window PNG / probe text to a path the caller gives | the screenshot shows what is on screen; only when asked |
Not written anywhere: thumbnails (memory-only LRU), face crops, pictures. Clipboard only on explicit "Copy path" / "Copy report" (the GPU report has adapter names and timings, no paths). No custom crash dump writer; Windows Error Reporting / LocalDumps are Windows settings the app does not change (a native crash dump would contain process memory, including whatever was loaded: not verified, not controllable from the app).

**Found and fixed: ONNX Runtime profiling files in the working directory.** `AiSession.OpenProfiled` set `EnableProfiling = true` before `ProfileOutputPathPrefix` in one initialiser; the setter passes the prefix to the native library at that moment, so the default prefix was used and `onnxruntime_profile_<time>.json` was written to the current directory (the 0-byte files seen in the repository root). Reproduced with a hand-built ONNX model on the CPU (old order: file name `onnxruntime_profile__<time>.json`, not under the prefix), fixed (`AiSession.ProfilingOptions`: prefix first), file truncated in `finally`, tests pin the order and that no other code enables profiling. Only the diagnostic GPU test used it (never a scan); the profile holds operator names and timings, no photo or model path.

## 3. Face templates at rest (DPAPI): per-database entropy evaluated, **not added** (D23)
Entropy next to the data (settings or database) protects nothing: any process of the same Windows user can read both and call `Unprotect`, exactly as DupScout does; the constant entropy already in use is equally public. An offline copy of the database is already unreadable without the user's Windows credentials. Cost of adding it: a lost or regenerated entropy value silently makes every template unreadable. Keeping the key somewhere the same user cannot read does not exist for a desktop app. Verified instead: production default is encrypted, tampered / foreign-account / unknown-tag blobs read as "not analysed" and never as data (tests).

## 4. Filesystem safety
* `SafetyTests` still pin: no delete API outside QuarantineService (3 audited `File.Delete`) and ModelStore (`DeleteDir`, confined to the models folder, refuses everything else); this branch added **no** delete (truncation only). New test pins every `File.Move / File.Copy / Directory.Move` site by file and count.
* **Found and fixed: folder links.** Protected-place checks judged the lexical path, so with "follow links" on, a junction inside a scanned folder to a `.git`, Windows or key folder made a protected file look like an ordinary photo. `QuarantineService.Refusal` now also judges the resolved location; the same-drive decision (rename versus verified copy) uses real locations; restore refuses a protected real target. Test with a real junction (created with `mklink /J`), including a hand-forced move. The old behaviour is argued from the code, not run.
* **Found and fixed: unusable review folder.** A review folder inside Windows / Program Files / ProgramData (or a link into them) now blocks the plan (`RemovalPlan.Blocker`) and `Execute` throws before anything is journaled or written.
* No path traversal found: names in the review folder are sanitised and numbered; model file names come from the compiled-in catalogue; imported .onnx files are copied by file name only.
* Nothing writes inside scanned folders: a scan and a plan leave a scanned tree byte-for-byte unchanged (test), a move only takes the chosen file out, review data lives in the review folder.
* Tools (ffmpeg) are searched in: configured folder, app\tools, app folder, PATH; relative PATH entries are now ignored (they would depend on the working directory).

## 5. Network
`ModelDownloader` is the only user of network APIs (source-scan test, unchanged). Hardened: https only (a catalogue address elsewhere is refused before any request), start host must be huggingface.co or github.com, redirects followed by hand (max 5, https, only huggingface.co / hf.co / github.com / githubusercontent.com and subdomains; anything else is refused and never requested), TLS 1.2/1.3 with normal certificate checks, no cookies, generic User-Agent, no automatic redirect. Redirect hosts seen: `us.aws.cdn.hf.co` (HF), `release-assets.githubusercontent.com` (GitHub; headers only). Every file is SHA-256 and size checked regardless of host. The real download test for the smallest model passed through the production policy; the large GitHub download was not run in this session (a header-only check showed the redirect host).

## 6. Model management (D24, D25)
Interrupted downloads resume (HTTP range) into `<id>.download\<file>.<sha8>.part`; retries with exponential backoff (5 attempts, 2 s doubling to 30 s, 60 s stall timeout); free space check (remaining x 1.2); progress counts bytes of the whole model including resumed bytes, never moves backwards; clear messages for offline / 404 / checksum / low disk / blocked redirect; Verify gives a per-file result with date; installed models carry a receipt (catalogue fingerprint, sizes, hashes, time stamps) so damaged, touched and outdated models are noticed cheaply; unverified models are hash-checked once before indexing and a failing one is switched off. Results of a replaced model are dropped (table `ai_model_use`, created lazily, no schema-version change).

## 7. The three skipped tests
1. `ModelDownloadTests.Downloader_installs_the_model_named_by_the_environment_variable`: skips unless `DUPSCOUT_DOWNLOAD_MODEL=<id>` (downloads 0.2 to 690 MB from the real servers). Kept as is. Everything it proves about the downloader except "the real servers still serve these files" is now covered by `ModelDownloaderLocalTests` against 127.0.0.1 (no network, always runs); the smallest real model is downloaded by another test that runs by default.
2. `AiGpuTests.Installed_models_in_the_app_data_folder_are_complete_and_load_on_the_gpu`: skips unless all five models are installed in `AppPaths.ModelDir`, which is the user's real data folder (or whatever `DUPSCOUT_DATA` points to, which `AppServices` sets process-wide: the result depends on test order). It is an install check for a user's machine, not a unit test; it should not run on a shared/build machine. Its claim is now also tested against the test-data models read in place: `Test_data_models_are_complete_and_load_on_the_gpu` (passes on the RTX 4050 here).
3. `ImageEmbeddingTests.Onnxruntime_is_not_loaded_by_discovery_and_inert_scan_path`: skips when `Microsoft.ML.OnnxRuntime` is already loaded in the test process, which is almost always in a full run. Replaced by `OrtIsolationTests`, which runs the same check in a private collectible load context with its own copy of DupScout.Core, plus a positive control (the same detection sees the library once it is used). The original stays (it is now a redundant cheap check that runs when the process is clean).

## 8. Not done / residual risks
* Paths, names and which-face-is-whom are plaintext in the database; logs hold paths (30-day retention only). Windows crash dumps are outside the app's control.
* A malicious `.onnx` imported by the user through Settings is parsed by ONNX Runtime (user's own choice; no sandbox).
* `FaceBlob.Encrypt` is a public static switch for evaluation tools; no production code sets it.
* Provenance covers the five catalogue kinds; the optional user-imported embedding model of the duplicate scan (Settings) has its own cache kind and is not tracked here.
* Results saved by 5.0.0 are adopted as made by the currently installed model (the catalogue has not changed since 5.0); if a model file was replaced by hand with a same-size different file, only Verify finds it.
