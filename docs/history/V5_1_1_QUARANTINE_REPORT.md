# 5.1.1 quarantine report: the intermittent test, and an audit of duplicate -> review folder -> restore

Branch `v511-quarantine` (worktree of the repo), baseline tag v5.1.0. Every number below was measured on this machine unless marked ESTIMATED. No personal photos, no installed app, no real user data were touched; all filesystem tests use temp folders, drive letters come only from the `SubstDrive` mechanism described in part 1.

---

## Part 1. `QuarantineTests.Cross_volume_path_copies_verifies_then_removes_source`

### Root cause (reproduced, not just classified)

**Not a product defect and not Defender or file locking: a drive-letter race between tests.** Three tests in three different xUnit collections (so they run in parallel) each did the same thing:

```
letter = first of "XYZWVUT" for which Directory.Exists(letter + ":\") is false     // check
Process.Start("subst", "X: <my folder>").WaitForExit();                              // exit code never read
... test body ...
Process.Start("subst", "X: /D").WaitForExit();                                       // in finally
```

The three users were `QuarantineTests.Cross_volume_path_copies_verifies_then_removes_source`, `RemovalPlanTests.Not_enough_space_for_a_cross_drive_copy_blocks_the_plan` and `ReferenceSearchTests.Search_on_a_separate_volume_path_root`. The same code also races **across processes**: other agents' or other worktrees' `dotnet test` runs use the same machine-wide letters.

What happens when two of them overlap (check, then act, with nothing making the pair atomic):

1. Both see `X:\` free. The first `subst X: <folder A>` succeeds. The second prints `Drive already SUBSTed` and exits with code 1 (verified by hand: `subst X: a` rc=0, `subst X: b` rc=1). The test ignores the exit code.
2. The second test now believes `X:\` is its folder, but `X:\` is test A's folder. It writes `X:\big.bin` into **A's** folder.
3. When A finishes, its `finally` runs `subst X: /D`, and `X:\` disappears under the second test, between its `Execute` and its `Restore`. Restore then cannot create the original folder and returns 0 successes. That is exactly the 5.1.0 failure: line 98, `Assert.Equal(1, rr.Succeeded)`, 0 actual.

Other symptoms of the same race, all seen in the reproduction: `Execute` failing (line 94), `FileNotFoundException: X:\big.bin`, `DirectoryNotFoundException: X:\keep.bin`, `IOException ... 'X:\keep.bin' is being used by another process` (the other test deleting its folder).

### Reproduction

* Alone: the three tests passed 6 of 6 consecutive runs (a test takes about 100 ms, so overlap is rare). Same as the 3 of 3 in the 5.1.0 notes.
* Overlapping on purpose (4 `dotnet test` processes started together, the three subst tests each, 15 waves = 60 processes, unmodified 5.1.0 code): **43 of 60 processes failed**, 82 failed test runs. `Cross_volume_...` failed 41 times (33 at line 94 = Execute, 2 at line 98 = Restore as in the original report, the rest at lines 89 and 99), `Not_enough_space_...` 37 times. Evidence: `C:\dev\dupscout-v5\v511\quarantine\rep-*.txt`.
* After the fix, the identical stress (same 60 processes): **60 of 60 passed**. Evidence: `...\quarantine\fixed\rep-*.txt`.
* After the final mechanism (lock file instead of the first draft's named semaphore, which a killed run could have left locked) and with 6 CPU burner processes running: 4 concurrent `dotnet test` processes x 10 waves = **40 of 40 processes passed**, each running `QuarantineTests`, the 20 new `QuarantineAuditTests`, `Not_enough_space_...` and `Search_on_a_separate_volume_...` (30 tests each, 1,200 test executions, 480 of them using `subst`). Evidence: `...\quarantine\stress2\s-*.txt`.
* A first, heavier stress (32 processes each running every Search/Quarantine/RemovalPlan test under 8 burners) never finished in a reasonable time on this machine (the reference-search tests alone are heavy); it was abandoned and its processes killed. It is not counted as evidence either way.
* Alone x100 (new code, one `dotnet test` per run, `--no-build`): **100 of 100 passed**. Alone it never failed before either (nothing to collide with), which is why 5.1.0 could not reproduce it.
* Full suite on the final tree (busy machine, another agent building at the same time): **806 passed, 2 failed, 3 skipped** (811 = 791 + 20 new). The 2 failures are described below (a timing bound and the data-folder race); the data-folder one is fixed afterwards, and both pass in the focused re-run (88/88). The full suite was not re-run a second time (shared machine).

Not the cause (checked): Defender/locking of the 2 MB file (the failures are path-not-found, not sharing violations on the product's own files; the one sharing violation seen is the other test's folder being deleted); `Restore` treating `X:\` as same/cross volume wrongly (it correctly goes the copy+verify way when the drive letter differs, and falls back to a rename only when `SameRealVolume` agrees); `ResolveLinks` / `SameRealVolume` from 5.1 (never involved); TestEnv dispose (each test has its own random temp folder); an un-awaited `subst` (`WaitForExit` was called; the failure is the ignored exit code).

### What changed

* `tests\DupScout.Tests\Engine\SubstDrive.cs` (new): the only place that runs `subst`.
  * a machine-wide lock for the whole life of a mapping (an exclusively opened lock file in the temp folder: works across xUnit collections and across processes, and the OS drops it if a test run is killed, so a crash cannot jam later runs);
  * a letter is only used when it is really free (not an existing drive, not an existing subst mapping), **and the exit code of `subst` is checked**; a letter lost to something else makes it try the next one;
  * the mapping is proven usable (a probe file written in the folder must be visible through the drive) before the test continues;
  * `Dispose` unmaps (checked, with retries) and releases the lock; `Map` skips the test (SkippableFact) when no letter can be used instead of silently returning.
* The three tests now use it (`using var sd = SubstDrive.Map(e.Files)`); the first two became `SkippableFact`. No assertion was weakened or removed.
* `QuarantineDiag.Explain`: the failing assertions of those tests now print what the service reported (messages, per-file outcome, the journal rows with state and error, and the current subst letters), so a future failure explains itself. (The product keeps showing a short headline; the technical error text is in the journal's `error` column.)
* Product: Restore reported a missing drive/folder (`DirectoryNotFoundException`) as "The file is no longer there. Nothing needs to be done", which hid this very failure. It now says "The original folder or drive is not available" with advice to reconnect or choose another folder (test `Restore_to_a_drive_that_is_gone_...`).

### A second intermittent failure found on the way (and fixed in the product)

In the full-suite run made for this report, `RemovalPlanTests.Protected_locations_are_refused_with_a_reason` failed once: the plan contained the **real** `%LOCALAPPDATA%\DupScout\dupscout.db` instead of refusing it (a plan only: nothing was moved; planning opens the file read-only for an "in use" probe). Cause: `ProtectedPaths.RemovalBlockReason` found "DupScout's own data folder" through the process-wide environment variable `DUPSCOUT_DATA`, and `new AppServices(dataDir)` sets that variable for the life of the object; `FaceRecognitionTests` (line 448) and `PhotoQualityTests` (line 69) do that in xUnit collections that run in parallel with `RemovalPlanTests`. While one of them is alive, the data folder resolves to its scratch folder and the real default folder is unprotected. It passed in every focused run, so the overlap is timing-dependent. Not reproduced on demand (reproducing it would deliberately plan the user's real database path); the explanation rests on the failure output (the planned item is exactly that path) and the code path above.

Fix (product hardening, not a test change): the standard per-user data folder `%LOCALAPPDATA%\DupScout` is now **always** protected for removals, in addition to whatever `DUPSCOUT_DATA` / portable mode resolves to. A user who overrides the data folder keeps the old folder (which may hold a real index and history) guarded, and the answer no longer depends on a process-wide variable that another thread is switching.

### Other test in the 5.1.1 full run

`ScaleAndIndexTests.Match_20k_synthetic_images_is_fast_and_finds_planted_pairs` failed in the same full run (a wall-clock bound; another agent was building and running tests at the time, CPU at 100 %). It passed alone in the follow-up run. Timing-sensitive under load, not related to this work; the bound was not loosened.

---

## Part 2. Audit of duplicate -> review folder -> restore

Scope read: `Core\Quarantine\*` (service, plan, outcomes), `Core\Scanning` (GroupBuilder, KeeperSuggester, FileEnumerator, Hasher), `Core\Storage` (journal tables), `App\Results` (categories, bulk select, MoveToReview), callers of Execute/Restore.

### A. Confirmed copies versus similar photographs (UI and bulk actions)

* The classification is one function (`ResultCategories.Primary`): a group that `NeedsReview` is **Possible matches** whatever its kind; otherwise Exact (SHA-256), Modified (confirmed same picture: resized, cropped, ...), Documents, Videos, Audio, Other. Every group is on exactly one page; each page has its own plain-language description (Exact: "byte-for-byte identical, confirmed by SHA-256"; Possible: "could NOT be confirmed ... nothing is selected for you") and the group rows carry a "Possible match, not confirmed" badge.
* `GroupBuilder.BuildSimilar` never puts a generic "Similar" look-alike pair into a confirmed group (separate pass; `NeedsReview` is true for any "Similar" relation, weak score or a large chained cluster). Existing tests pin both (`ResultCategoryTests`, `ImageVerifierTests.Clusters_do_not_chain_...`).
* The bulk action "select the others in every group" is **not offered on the Possible page** (`ShowBulkSelect = Category != Possible`), is scoped to the page's filtered list, never selects the keeper, skips groups the user marked "keep all", and only ticks checkboxes: moving needs the separate plan dialog. So a Similar-only group cannot be removed by a confirmed-copies bulk action; it can only be ticked file by file by the user on its own page.
* The AI "visually similar photographs" feature lives on the Photos page and has no removal path at all. `RemovalPlan.Build` has exactly two callers (Results `MoveToReview`, reference search); `QuarantineService.Execute` is reached only through them.
* Residual: the default reason text in the plan dialog for a Modified-page file is the generic "You selected this copy to review"; the page it came from carries the distinction, the dialog does not repeat it. Left as is (UX wording, no data risk).

### B. Permanent deletion: every delete call, justified

`grep` over `src` for `File.Delete`, `Directory.Delete`, `FileSystem.DeleteFile`, `RecycleOption`, `SHFileOperation`, `.Delete()`, `File.Move/Copy(... overwrite)`, `FileMode.Create/Truncate`, `SetLength`: only these exist.

| Where | What | Why it cannot hit a user file |
|---|---|---|
| `QuarantineService.ExecuteCore/MoveOne` `File.Delete(src)` | the source of an approved **cross-drive** move | only after the copy was written under a temp name, size/time re-checked, SHA-256 equal to the pre-copy hash, renamed to its final name, and the source re-checked **again** immediately before (5.1.1) |
| `QuarantineService.RemoveOwn` | our own temp file (`*.dupscout-partial`) or our own copy inside the review folder | path guard: refuses anything that is neither a reserved-suffix temp nor inside the review folder; temp files are created with `CreateNew` and only removed if this call created them (5.1.1: replaces `TryRemoveOwnPartial`, which only covered the review folder) |
| `QuarantineService.RestoreCore` `File.Delete(quarantine copy)` | our review-folder copy after a verified cross-drive restore | the restored copy was hash-verified first; if the delete fails the restore still counts (5.1.1) |
| `ModelStore.DeleteDir` (`Directory.Delete(full, true)`) and the receipt `File.Delete` | model download folders/receipts | `DeleteDir` refuses anything outside the models folder; .NET removes a directory junction itself, it does not recurse through it |
| `ILog.PruneOld` | `FileMode.Truncate` of old `dupscout-*.log` | empties log files in the data folder only |
| `Database.cs` `File.Move(aside)` | damaged database set aside | a move, never a delete |
| `SettingsPage` `File.Copy(..., overwrite: true)` | user-chosen `.onnx` into DupScout's own models folder | copies into DupScout's folder; skipped when source == destination |

Source-scanning tests keep this pinned: `No_delete_apis_outside_quarantine_service`, `Quarantine_service_deletes_only_in_the_three_audited_places` (still 3 `File.Delete(` calls), `Quarantine_and_other_file_writers_are_limited_to_the_audited_places` (QuarantineService `File.Move` lines 5 -> 6: the two temp-name renames added, the old "move back after a failed restore check" removed; the comment names each). There is no Recycle-Bin or permanent-delete feature.

### C. Defects found in the audit (fixed, each with tests)

| # | Defect | Evidence (old code) | Fix |
|---|---|---|---|
| 1 | **A read-only file could never be moved across drives**: the verified copy was made, then `File.Delete(src)` threw `UnauthorizedAccessException`. The user got "Access denied", and a stray verified copy stayed in the review folder; the plan dialog had promised "It is moved anyway". | test run on the old code: `execute: succeeded=0 failed=1 ... Access denied` | the read-only flag is cleared on the source only right before the approved removal (put back if the removal fails), the review copy keeps the flag, restore re-applies it |
| 2 | **Half-written files under the real name.** Cross-drive copy and cross-drive restore wrote straight to the final path. A crash/kill left a truncated file in the review folder, or **a truncated file at the user's original path** (which a later restore then treated as "the name is taken" and restored next to it as "(restored 1)", leaving the broken file looking like the original). | code reading + hand-built crash state | copy goes to `<name>.dupscout-partial` (unique suffix for restores), is SHA-256 verified, then renamed; startup recovery removes a stale partial; a test freezes the copy mid-way and proves no file has the final name |
| 3 | **Failed or cancelled copy could not be interrupted**: `Stream.CopyTo` ignored the cancellation token (cancel only worked between files; a 50 GB cross-drive copy could not be stopped). | code reading | 1 MB chunk loop that checks the token; temp file removed on cancel |
| 4 | **Failed restore verification left the bad copy at the original path** ("quarantine copy kept" but the corrupt target stayed). | code reading | the temp copy is removed; the review copy is kept; the item stays restorable |
| 5 | **A file edited in the review folder could never be restored** ("Hash mismatch after restore; file returned to quarantine", and it kept failing) and the message called it a copy problem. | old-code test: `restore: succeeded=0 failed=1 ... Hash mismatch` | restore uses what is in the review folder now (verified against that), and tells the user the file had been changed (`Restored (it had been changed in the review folder)`); journal keeps a note; nothing is lost either way |
| 6 | **One file under two paths counted as two copies.** Scanning a folder plus its drive-letter (or a junction) lists the same directory entry twice; the scanner correctly treats it as one physical file, but the removal plan counted the other path as a surviving copy. "Select the others" could tick the alias of the keeper, and (order dependent) every copy could leave its place. Nothing was lost (all go to the review folder), but "always keep one copy in place" was false. | scan-based test with a subst alias | plan step 1b: names that resolve to the same directory entry (`GetFinalPathNameByHandle`, only looked up for same-name files in the same group) are refused (`RefusalKind.SameFile`), are not counted as survivors, and of two ticked names only one is planned. Hard links (separate entries) are unaffected and still movable (test) |
| 7 | **A locked file (cross-drive) failed but left the verified copy in the review folder** (an orphan duplicate with no journal meaning). | old-code test | the copy is removed when the original is still in place |
| 8 | **Source could change between verification and removal** (tiny window). | code reading | re-check size and time immediately before the delete; copy dropped if different |
| 9 | **Two overlapping operations** (double click on Undo, restore while a move runs) could both act on one file; the second failure overwrote "Restored" with "Moved" in the journal. | code reading, test | `Execute` and `Restore` take a per-service lock; a restore that has nothing to do returns 0/0 without a journal entry |
| 10 | Misleading restore messages (missing drive said "nothing needs to be done"; see part 1). | old-code test | specific headline and advice |

### D. Behaviour checked and found correct (tests pin them)

| Scenario | Result | Test |
|---|---|---|
| name collisions inside the review folder | numbered `0001_name`, never overwritten, same-named files from different folders both kept | `Same_filename_from_different_folders_never_overwrites` |
| restoring when the original folder is gone | folder recreated; drive missing -> asks for another folder, file stays in review | `Missing_original_folder_is_recreated_on_restore`, `Disconnected_drive_...` |
| original path now holds another file | restored as `name (restored N).ext`, nothing overwritten | `Restore_does_not_overwrite_...` |
| restoring twice | the second does nothing (0/0), no `(restored 1)` twin, no journal clutter | `Restoring_twice_does_nothing_the_second_time`, `Two_restores_started_at_the_same_time_...` |
| file removed from the review folder in Explorer | reported ("no longer in the review folder"), no crash | `A_file_removed_from_the_review_folder_in_explorer_is_reported_not_crashed` |
| cross-drive: verification fails | source untouched, copy discarded, nothing left | `A_copy_that_fails_hash_verification_...` |
| destination disk full (injected `ERROR_DISK_FULL` mid-copy) | plain "not enough free space" outcome, source intact, no partial | `A_full_destination_disk_...` |
| source grows while being copied | copy discarded, original (with its new bytes) stays | `A_file_that_grows_while_...` |
| source edited after verification | original kept | `A_file_changed_after_the_copy_was_verified_...` |
| cancel in the middle of a copy | stops at the next chunk, source intact, no file left | `Cancelling_in_the_middle_...` |
| crash in the middle of a copy (operation frozen mid-copy) | original intact and hash-equal; journal `Running/Pending` and manifest already on disk; final name absent | `A_crash_in_the_middle_...` |
| startup after a crash | `RecoverInterrupted` removes stale partials and marks the item "interrupted before the move; original untouched"; completed moves become `Moved`; both-exist case is marked Failed with a safe-to-ignore note | `Startup_recovery_removes_...`, `Interrupted_operations_are_reconciled_on_startup` |
| database lost | history rebuilt from the JSON manifests | `History_can_be_rebuilt_from_manifests_after_database_loss` |
| identical content on C: and a mapped drive | one group; the alias rule above; a real cross-drive copy is flagged "Different drive" and its space is checked first | `Cross_volume_...`, `Not_enough_space_...`, `A_path_that_is_only_another_name_...`, `Scanning_a_folder_together_with_its_drive_letter_...` |
| missing / changed / protected / link / system / review-folder files | refused with a reason in the plan; re-checked right before each move | existing `RemovalPlanTests` (19) |

### E. Not covered / residual risks (honest)

* **No real process kill.** Crash behaviour is simulated by freezing the operation inside the fault hook (what is on disk and in the journal at that instant) and by reconstructing the state; the frozen copy still holds its handle, so deleting the stale partial is tested on the reconstructed state, not on the frozen one. A kill during a **restore** copy leaves a `*.dupscout-partial` next to the original place (not tracked by the journal; the review copy is intact and the item stays restorable); it is clearly named and is not picked up as the original.
* The move manifest is rewritten at the start and the end of an operation, not after each file; after a crash AND database loss, items are imported in their last written state (recovery then reconciles from disk). A restore interrupted by a crash is therefore re-attemptable, never lost.
* A crash after the verified copy got its final name but before the original was removed leaves both (marked Failed, "safe to ignore"); the extra copy in the review folder is not removed automatically (DupScout does not delete a verified file on its own).
* The cancelled-everything operation is still stored as state `Completed` (0 moved); cosmetic.
* Real full-disk behaviour (`ERROR_DISK_FULL` from Windows), a real unplugged USB drive during a copy, network shares/OneDrive placeholders and antivirus holding a freshly written file were **not** exercised (the first is injected, the others are not testable here).
* `Directory.Delete(recursive)` on a model junction was reasoned from .NET behaviour, not run (hard constraint: never recurse-delete a junction under `...\models`).

## Files changed

`src\DupScout.Core\Quarantine\QuarantineService.cs`, `...\RemovalPlan.cs`, `src\DupScout.Core\Scanning\Hasher.cs` (`FinalPath`), `src\DupScout.Core\Scanning\ProtectedPaths.cs` (default data folder always protected); tests: `Engine\SubstDrive.cs` (new), `Engine\QuarantineAuditTests.cs` (new, 20 tests), `Engine\QuarantineTests.cs`, `Safety\RemovalPlanTests.cs`, `Search\ReferenceSearchTests.cs`, `Safety\LinkAndWriteSafetyTests.cs` (pinned count 5 -> 6 with reason); this report.

---

## Addendum: follow-up fixes after the independent review (branch `v511-quarantine-fixes`)

Each item was verified against the merged code first. New tests: `Engine\QuarantineReviewFixTests.cs` (11) plus a theory in `Ui\RefSearchLogicTests.cs`.

| # | Finding | Verdict | Change |
|---|---|---|---|
| 1 | cross-drive source delete trusts size/time, which NTFS updates lazily while a writer holds a handle | **confirmed** | `DeleteIfUnchanged`: opens the source with `FileShare.Read|Delete` (fails while any program still has it open for writing, and nobody can start writing meanwhile), re-checks length through the handle, re-hashes through it up to 64 MB, then deletes. If the open fails or it changed: original kept, our verified copy removed, item Failed ("in use by another program" / "changed after it was copied"). Test: a logger appends and keeps the handle open at the moment of removal; the late bytes are in the file afterwards |
| 2 | same-drive rename: the post-move hash could throw (cancel, antivirus lock) and the item was recorded Failed/"not touched" though the file was in the review folder | **confirmed** | after a successful rename nothing can mark the item failed: the check is not cancellable, a failing check records `Moved` with a note ("moved, the check afterwards could not be completed ... can be restored"), a mismatch is moved back, or, if that fails, recorded `Moved` with a note. The note is the outcome's guidance. Tests: exclusive lock after the rename; cancel right after the rename |
| 3 | `--scheduled` run showed a modal MessageBox when the database could not be opened | **confirmed** | when scheduled: log, `Shutdown(3)` (`App.ScheduledDatabaseFailureExitCode`, distinct from 1 = scan failed, 2 = schedule not found), no dialog. The unrelated "profile folder is writable" sentence is no longer added to database problems (too new / busy / read-only). Verified by a source-order test and a build; the WPF startup itself was not run |
| 4 | startup recovery in a second window treated the first window's `Running` operation as crashed | **confirmed** | no schema change: a per-database named mutex is held while a move/restore runs; `RecoverInterrupted` skips everything when it cannot take it (or the in-process lock). An abandoned mutex (holder died) counts as a crash. Tests: second service object next to a frozen move; a mutex held on another thread (stands in for another process), then recovery works after release |
| 5 | restore temp file `<target>.<guid>.dupscout-partial` stays in the user's folder after a crash, is indexed by scans, and `name + 25` overflows long names | **confirmed** | restore temp is now `~<8 hex>.dupscout-partial` in the target's folder (fixed 26 characters, independent of the name length). `SweepStalePartials` (run by startup recovery) removes `*.dupscout-partial` older than 10 minutes in the review folder, and in the folders of recent restored/restorable items only names matching exactly `~<8 hex>.dupscout-partial`; other `*.dupscout-partial` names and young files are untouched. The scanner now skips names ending in `.dupscout-partial`. Tests: sweep pattern/age, scan ignores temp copies, 251-character file name restores across drives |
| 6 | cross-drive restore deletes the review copy without a re-check | **confirmed** | uses `DeleteIfUnchanged` too; if the review copy is in use or changed during the restore it is left in the review folder, the item is Restored, and the outcome says so. Test: a writer on the review copy during the restore |
| 8 | `ApplySettings` makes a new `QuarantineService`, so the per-instance lock was not shared | **confirmed** | the in-process lock is static, keyed by database path (and the named mutex is keyed the same way, so it also spans processes). Test: a second service object's Restore waits for a running move |
| 9 | open-with-program deny list | **partly confirmed**: `ResultsActions` and `RefSearchPage` already guarded; the extension list was short and trailing dots/spaces and alternate streams were not handled | `RefSearchRules.IsRiskyToOpen` takes an extension or a whole path, strips trailing dots/spaces, judges alternate data streams (`a.txt:run.exe`), and the list now includes .msc .scf .py .pyw .pyz .rb .pl .sh .vb .ws .wsc .sct .jnlp .settingcontent-ms .appref-ms .diagcab .xll .xla .xlam .rdp .ps1xml .iqy .slk .docm/.dotm/.xlsm/.xltm/.pptm/.potm/.ppam/.ppsm/.sldm .mst .ocx .drv .msh* .ps2 .psc1 .library-ms .searchconnector-ms .website and more (the existing ones stay). Both callers (Compare `OpenExternally`; RefSearchPage row Open, which asks for confirmation) now pass the full path. About 50 theory rows |
| 10 | `.bak-v*` backups never removed | **confirmed** | "Erase all face and people data" now also removes `dupscout.db.bak-v5-people` (and a `.partial`) through `Database.DeletePeopleBackup` (the only added delete: two exact names next to the database; the source-scan test lists it explicitly). The confirmation text says so. `.bak-v1..v4` predate face data, are not removed and are documented in `USER_GUIDE.md` (delete them yourself). Test included |
| 12 | confirmation when closing during a move/restore | **done** (small): `QuarantineService.AnyOperationRunning`; `MainWindow.OnClosing` asks before closing while a move or restore runs. UI not exercised |
| 7, 11 | skipped as instructed | | |

Pinned-count changes: `Quarantine_service_deletes_only_in_the_audited_places` now expects **2** `File.Delete(` in QuarantineService (was 3): the user's file is removed only inside `DeleteIfUnchanged`, our own temp files only in `RemoveOwn`. `No_delete_apis_outside_quarantine_service` exempts `Database.cs` only while it contains exactly one `File.Delete(` and the `bak-v5-people` name.

Not tested: a real second DupScout process (the named mutex is exercised from another thread of the test process); real antivirus locks (simulated with an exclusive handle); the WPF paths in items 3 and 12 (build and source-order test only).
