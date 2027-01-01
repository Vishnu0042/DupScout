# DupScout architecture

DupScout is an offline Windows desktop tool that finds exact duplicates and similar files, and helps the user move
redundant files to a reversible review folder. It never deletes anything.

## Technology decisions (and why)

| Question | Options weighed | Decision |
|---|---|---|
| UI | WinUI 3, WPF, Qt/C++ | **WPF on .NET 10.** Built-in Fluent theme (Windows 11 look, light/dark/system) with none of WinUI 3's packaging/MSIX/Windows App SDK runtime fragility. Self-contained publish works unpackaged. |
| Core language | C#, C++, Rust | **C# only.** Hot loops are I/O bound (hashing with `RandomAccess` + `IncrementalHash`, hardware SHA) or call native codecs (WIC, ffmpeg), so a native rewrite has no measurable payoff; one language keeps it maintainable. Benchmarks in `docs/BENCHMARKS.md` back this. |
| Index / cache | LiteDB, flat files, SQLite | **SQLite (WAL)** via `Microsoft.Data.Sqlite.Core` + `SQLitePCLRaw.bundle_e_sqlite3` 3.x. One writer connection + pooled readers, batched transactions, `quick_check` on open with move-aside recovery. |
| Image decode | ImageSharp, OpenCV, WIC | **WIC (Windows Imaging Component)**: scaled JPEG decode (DCT scaling) is far cheaper than decoding 12 MP, no licence/native-package baggage, and picks up HEIC/AVIF/WebP/RAW whenever the user has the Microsoft Store codecs installed. |
| Video / audio | managed decoders, Media Foundation, ffmpeg | **ffmpeg/ffprobe as an optional external tool** (not bundled; looked up in settings folder, `tools\`, then `PATH`). Without it, video/audio fall back to exact duplicates. |
| Documents | Office interop, IFilter | **Pure managed parsers** (ZIP+XML for OOXML/ODF/EPUB, PdfPig for PDF, own RTF stripper). No Office, nothing executed. Legacy binary DOC/XLS/PPT are exact-hash only. |
| Archives | extract to temp | **List-only** via SharpCompress (names, sizes, CRCs). Never extracted. |
| GPU | CUDA, DirectML | **Optional ONNX Runtime + DirectML** (vendor-neutral). Inert unless the user imports a local `.onnx` model. |

## Layers

```
DupScout.App (WPF, MVVM-light)          pages, windows, controls; talks only to AppServices
  └─ DupScout.Core
       AppServices                      composition root
       Scanning/   FileEnumerator → Hasher → ScanEngine → GroupBuilder / KeeperSuggester, ScanControl, ProtectedPaths,
                   FeaturePipeline (cached feature extraction shared by library scans and reference searches)
       Search/     ReferenceSearchService (find similar to one file), MatchClassifier (five match classes), ArchiveVerifier
       Analysis/   IContentAnalyzer + one analyzer per family (Images, Media(video/audio), Documents, Archives, Embeddings)
       Storage/    Database (schema, recovery), Store (all SQL)
       Quarantine/ QuarantineService (plan → execute → restore, journal + JSON manifests)
       Infrastructure/ AppPaths, AppSettings, ILog/FileLog, ToolLocator
       Hardware/   HardwareInfo (CPU/RAM/GPU adapters)
```

## Scan pipeline (`ScanEngine`)

1. **Enumerate** – parallel directory walk using `FileSystemEnumerable` (attributes, size and times arrive with the
   directory read; no per-file `stat`). Filters: roots, excluded folders, name patterns, extensions, size window, hidden,
   system folders (`ProtectedPaths`), reparse points (not followed by default, loop-guarded when enabled), cloud-only
   placeholder files (skipped: reading them would trigger a network download). Rows are upserted into SQLite in batches;
   rows that vanished under the scanned roots are pruned.
2. **Group by size** – only files sharing a size with another file can be exact duplicates.
3. **Quick hash** – XxHash3 over size + 64 KB head/middle/tail (also fetches the NTFS file identity to recognise hard links).
4. **Full SHA-256** – streamed with a 1 MB pooled buffer, only for files that survived 2+3; size/mtime re-checked after the
   read so files that change during the scan are dropped (counted as errors, never grouped).
5. **Analyzers** – per content family, once per *unique content* (exact copies ride along with a representative).
   Features are cached in SQLite keyed by `(file, kind, analyzer version)` and validated by size + mtime + quick hash.
6. **Match** – each analyzer returns similar pairs using sub-quadratic indexes (BK-tree, LSH, inverted indexes).
7. **Group** – union-find over pairs → clusters; exact copies re-attached; keeper suggestion (`KeeperSuggester`);
   low-confidence clusters flagged *needs review*.
8. **Persist** – groups, members and scan summary in SQLite; the UI pages through them.

Pause/resume: all workers pass through `ScanControl`. Cancel: `CancellationToken`. Resume after cancel or crash is
"run the scan again" – finished stages are cached per file, so only unfinished work is redone.

### Cache invalidation
A cached SHA-256 or feature blob is trusted only if **size and modified time match the index row, the quick hash
recomputed now equals the stored one, and (for features) the analyzer version matches.** Size+mtime alone is not enough:
a file rewritten in place with the same length and a restored timestamp changes its head/middle/tail samples, which the
quick hash catches (tested). Limit: a change confined to unsampled bytes *with* identical size and mtime is not detected until
"Clear index".

### Resource control
`PerformanceSettings.Resolve()` turns Power Saver / Balanced / High Performance / Custom into thread, memory and
external-process limits. Concurrency is bounded everywhere (`Parallel.ForEachAsync` DOP, a semaphore for ffmpeg
processes, bounded channel between enumerator and database writer). A soft memory budget throttles analysis workers when
managed allocations grow beyond it. Files are streamed; nothing loads whole files or drives into memory.

## Reference search (`ReferenceSearchService`, v2.0)
Same building blocks, different shape: *one* file is compared against many instead of everything against everything.
Details and the error model are in [REFERENCE_SEARCH.md](REFERENCE_SEARCH.md); the design decisions:

* **Staged, no full-drive deep analysis.** Enumerate (same walker, read-only) → two candidate sets:
  *exact candidates* = same size, any type; *similarity candidates* = same content family as the reference and supported by an analyzer.
  Size is never used to exclude similarity candidates (resized/re-encoded copies differ in size). Audio/video candidates are
  first filtered by duration (0.2×–5×, one ffprobe call) because decoding costs seconds per file.
* **Shared cache.** Features come from the same SQLite cache as library scans via `FeaturePipeline`
  (size + mtime + quick hash + analyzer version). A search never touches the library scan's bookkeeping (`touchScan=false`).
* **Matching reuses the analyzers' own indexed matchers** over *[reference + candidates]*; only pairs involving the reference are kept.
* **`MatchClassifier`** maps (analyzer relation, score, kept-duration fraction) to ExactBinary / ContentEquivalent / HighlySimilar /
  PartialContent / NeedsVerification. All thresholds are constants in that one file; they were calibrated on the accuracy dataset
  ([ACCURACY.md](ACCURACY.md)) and are conservative: precision first. Scores are algorithm-specific closeness numbers, never probabilities.
* **Data-level check for archives.** ZIP/7z/RAR listings only carry size+CRC32 from the archive directory, so "same contents"
  is only claimed after `ArchiveVerifier` has decompressed every member in memory and matched the listed CRCs (damaged or altered
  archives become *needs verification*).
* Persistence: `ref_searches` + `ref_matches` (schema v2) so earlier searches can be reopened. Searches are cancellable,
  pausable, run with bounded parallelism and can run concurrently.
* The accuracy harness (`tests/DupScout.Accuracy`) drives this exact service; it is not a re-implementation.

## Sort files (`DupScout.Core/Triage`, `DupScout.App/Triage`, 5.3)

- `TriageSession`: the queue of one session and **one worker thread** that performs every move, undo and database write in order. UI calls only change memory and enqueue. Events are raised on the worker.
- `QuarantineService.Transfer.cs`: the mover (same volume: `MoveFileExW` without replace or copy; other volume: copy to a temporary name, SHA-256 verify, publish, then remove the source). It is part of `QuarantineService` so it shares the operation lock and the one place allowed to delete.
- `TriageStore`: four additive tables (`triage_config`, `triage_sessions`, `triage_items`, `triage_moves`); no schema version change. The intent is written (`synchronous=FULL`) before a file is touched; recovery decides from size, time and a quick hash on disk, never from the path existing.
- `Bindings`: shortcut names, defaults, conflicts, resolution (pure).
- `Preview/`: parsers without UI (text/encoding, DOCX, XLSX, PPTX, archive listing). `App/Triage/Previews.cs` draws them; adding a format is one `PreviewView` subclass and one line in `Previews.LoadAsync`.

## Data location (installed vs portable)
`AppPaths.Resolve` decides where the database, settings, logs and imported models live: 1) the `DUPSCOUT_DATA` environment variable (tests, scripted use);
2) **portable mode** - a `portable.txt` next to `DupScout.exe` (added to the portable ZIP only, never to the installer's files) selects `<program folder>\data`,
falling back to 3) `%LOCALAPPDATA%\DupScout` if the portable folder cannot be created. The review (quarantine) folder is a setting, independent of this.
The schema is versioned with `PRAGMA user_version` (currently 2); `Database.Migrate` upgrades v1 databases in one transaction (tested), and a database that fails
`quick_check` is moved aside, never deleted.

## Safety model

* Scanning opens files **read-only** with `FileShare.ReadWrite | Delete`; temp data and the database live in
  `%LOCALAPPDATA%\DupScout`, never in scanned folders.
* No automatic selection, no automatic keeper, no action based on a similarity score. Suggestions are advisory text.
* `QuarantineService` is the only code allowed to touch files: **plan** (pure preview; refuses protected, missing,
  already-quarantined, system and reparse-point files) → **execute** (hash before, same-volume atomic rename or
  cross-volume copy + SHA-256 verify before the approved source removal, `CreateNew` so nothing is ever overwritten,
  collision-proof names, journal row + JSON manifest written *before* the first byte moves) → **restore** (never overwrites;
  `name (restored N).ext` on collision; hash re-verified).
* Startup `RecoverInterrupted()` reconciles half-finished operations; `ReimportManifests()` rebuilds undo history from the
  manifests if the database is lost.
* There is no delete/recycle feature. A test fails the build if delete APIs appear outside `QuarantineService`
  (and limits that file to three audited call sites), and another test forbids network APIs everywhere in the source tree except the optional model downloader.
* Parsers are bounded: input caps, zip-bomb ratio guards, XML with DTD processing prohibited, archives listed not extracted.

## Extending
Add a class implementing `IContentAnalyzer` in `DupScout.Core` – `AnalyzerRegistry` discovers it by reflection; the
engine, cache, matching, grouping and UI need no changes (set a new `Kind`, bump `Version` when the feature format changes).
