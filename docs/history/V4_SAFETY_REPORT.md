# DupScout 4.0 safety report (safe file management, Phase 6)

Scope: the shared removal flow, the Review folder page and "Find copies of a file". The 3.x guarantees are unchanged and only tightened:
**DupScout never deletes a file. The only way a file leaves its place is an explicit "Move N files to the review folder" click; it is hash-verified, journaled and can be put back.**

## 1. The removal flow (one path for every screen)

`DupScout.Core.Quarantine.RemovalPlan` (pure logic, no WPF, unit-tested) + `DupScout.App.Controls.Removal.RemovalPlanDialog` (UI).

```csharp
// Core: build the plan from groups. A group = files that are copies of each other; Remove = true ONLY for files the user ticked.
var group = RemovalGroup.FromGroup(duplicateGroup, tickedPaths);          // library results
// or: new RemovalGroup(title, members)  with RemovalMember.From(fileRecord, remove, kind, reason)   (find copies: reference = Remove false)
RemovalPlan plan = RemovalPlan.Build(AppState.Services.Quarantine, label, new[] { group, ... },
                                     new RemovalPlanOptions { ScannedRoots = scannedFolders });   // options optional

// App: shows what moves / what stays / what is refused, asks, runs, reports. Returns what happened.
RemovalDecision d = RemovalPlanDialog.Show(ownerWindow, plan);
// d.Confirmed, d.Result (OpResult, null if nothing ran), d.Moved, d.Failed, d.OperationId (pass to QuarantineService.Restore to undo),
// d.MovedPaths, d.Summary (plain sentence), d.Result.Files = per-file FileOutcome(Kind, Headline, Guidance)
```

`RemovalPlan` members: `Items` (what moves, each with `Warnings`, `Kept`, `Reason`), `Refused` (path, `RefusalKind`, plain reason), `Groups` (kept files per group), `TotalBytes`, `HasCrossVolume`, `Blocker`, `CanExecute`, `ConfirmText` ("Move 3 files to the review folder"), `ToQuarantinePlan()`. `QuarantineService.Execute(RemovalPlan, progress, ct)` runs it.

### What the plan guarantees (all covered by `tests/DupScout.Tests/Safety/RemovalPlanTests.cs`)
| Guarantee | Where |
|---|---|
| Only files with `Remove = true` (the user's ticks) are candidates. Nothing is ever chosen by an algorithm. | `RemovalPlan.Build` |
| **Last-copy rule**: if no member of a group would remain (not ticked, still on disk, unchanged since the scan, outside the review folder) every removal of that group is refused (`LastCopy`). A file that is "kept" in one group but removed in another does not count as a survivor. | step 2 of `Build` |
| Protected places refused with a reason: Windows, Program Files, ProgramData, `$Recycle.Bin`/System Volume Information, top of the Windows drive, loose files in the user-profile root, `AppData\Roaming\Microsoft`, `AppData\Local\Microsoft`, `AppData\Local\Packages`, `.git/.svn/.hg/.ssh/.gnupg` folders, DupScout's own data folder, the review folder itself. | `ProtectedPaths.RemovalBlockReason` (stricter than the scan-skip list `IsProtected`, which is unchanged) |
| Files outside the scanned folders are refused when `ScannedRoots` is given. | `RemovalPlanOptions` |
| System-attribute files, links/reparse points, missing files are refused. | `Build` |
| **Changed since scan**: size or modified time (2 s tolerance, FAT) differs from the scan record -> refused ("Scan again"). Keepers that changed do not count as survivors. | `Build` and again in `MoveOne` |
| **Re-check right before each move** (the dialog may be open for minutes): size, mtime, keeper still present and unchanged, protected location, and for files with a scan SHA-256 the content hash must equal the scanned hash (`PlannedMove.ExpectedSha256`). Otherwise the file is left alone and reported as "Not moved". | `QuarantineService.MoveOne` |
| Same-volume: atomic rename, then hash compare, moved back on mismatch. | unchanged |
| **Cross-volume**: copy, SHA-256 verify, additionally the original must be unchanged *during* the copy (size + mtime) or our partial copy is removed and the original is untouched; only then the original is removed. Not enough free space on the review folder's drive -> plan `Blocker`, nothing runs. | `MoveOne`, `Build` |
| Warnings (not refusals): read-only, cloud-only (placeholder is not opened just to probe it), hidden, in use by another program, different drive. | `Build` |
| Explicit button, never default: Cancel is the default and focused control, Esc cancels, the confirm button reads "Move N files to the review folder" (never "Delete"), the text states nothing is deleted and files can be put back, disk space is not freed until the user removes files from the review folder. Closing is blocked while files move; Stop cancels after the current file. | `RemovalPlanDialog` |
| Per-file outcomes with recovery guidance: access denied, in use, path too long, disk full, verification failed, file gone, changed since scan, keeper missing, cancelled (cancelled items are marked, not left "Pending"). | `RemovalGuidance`, `OpResult.Files` |
| Interrupted moves are reconciled at startup; history can be rebuilt from the JSON manifests. | unchanged, existing tests green |

Not done on purpose: the keeper's *hash* is not re-computed before each move (the candidate's hash is compared to the scan hash and the keeper must be unchanged by size + mtime). Re-hashing a keeper for every candidate would double the I/O of a large move.

## 2. Windows Recycle Bin option: evaluated, NOT implemented
Sending files to the Recycle Bin (`SHFileOperation`/`IFileOperation` with `FOF_ALLOWUNDO`) was rejected:
1. It is a delete API. The product's strongest promise, enforced by `SafetyTests.No_delete_apis_outside_quarantine_service` and `..._only_in_the_three_audited_places`, is that no code path can delete. A shell call would need an exemption from exactly the test that protects users.
2. It cannot keep our guarantees: no SHA-256 verification, no journal/manifest, no per-file restore from DupScout, no cross-volume copy+verify. The shell decides what happens.
3. The shell silently falls back to **permanent deletion** when a file is too large for the bin, on network drives and on many removable drives. That is the opposite of reversible.
4. The review folder already gives "undo with one click"; the Recycle Bin adds nothing the user needs, and Windows may purge it automatically under disk pressure.
No setting was added. If a user wants Windows' own bin they can delete from the review folder in Explorer, which is an explicit act of theirs.

## 3. Review folder page
Groups every move (batch) with its files, thumbnails for images/videos, original location, size, date moved, state ("In the review folder", "Put back", "Removed from the folder", "Not moved"), search, sort (newest, oldest, largest, name), filter (in the folder / put back / problems / all), empty state, summary strip and the folder's real disk use.
* Restore: single, selection or whole move. `RestoreDialog` previews the exact target of every file and what is in the way: name taken (gets "(restored N)", never overwrites), original folder gone (re-created), original drive not connected or protected place (must choose another folder), file removed from the review folder in Explorer (reported, cannot be restored). The user can restore into a chosen folder instead (`QuarantineService.Restore(..., alternateFolder)`; protected folders are refused). Each restore is hash-verified.
* **No permanent delete / "Empty review folder" button.** The brief allowed one behind a separate irreversible confirmation; we kept the 3.x rule instead (`SafetyTests` pins exactly three audited `File.Delete` calls, none of them user-driven deletion). The page tells users that disk space comes back only when *they* remove files from the folder in Explorer ("Open folder"), and files removed there are shown as "Removed from the folder" instead of causing errors. If a delete is wanted later it needs its own design (typed confirmation, per-batch, irreversible wording) and a conscious change to those safety tests.

## 4. Find copies of a file
Drop or choose a file, choose places, choose "exact + similar" or "exact only" (strictness under Advanced). Results are grouped (identical copies, modified copies: same content / same source with changes, partial matches, possible matches) with a "why matched" box on every row:
* identical = **"Measured: identical file"** (same size + SHA-256);
* everything else = **"Estimate: ..."** naming the method and, when the method defines one, a closeness score explicitly "not proof"; weak signals say "please check it yourself". No "confidence", "probability" or "certain" wording anywhere (`RefSearchWhyTests`).
* "Compare" opens `App.Compare.CompareWindow(group, reference, match)` exactly as before (reference first).
* Moving goes through `RemovalPlan`/`RemovalPlanDialog`: the reference is the kept copy of the group and can never be moved from this page; identical matches carry their SHA-256 so the content is re-verified before the move. CSV/JSON export unchanged.
* `RefSearchViewModel` no longer depends on `Results.SelectionState`/`ReviewDialog` (own `RefSelection`), so the results page redesign cannot break it.

## 5. Tests
`dotnet test tests/DupScout.Tests --filter "FullyQualifiedName~Quarantine|FullyQualifiedName~Safety|FullyQualifiedName~Search"`: existing QuarantineTests/SafetyTests unchanged and green; new `Safety/RemovalPlanTests`, `Engine/QuarantineRestoreTests`, `Engine/QuarantinePageLogicTests`, `Search/RefSearchWhyTests`. Cross-drive tests map a spare drive letter with `subst` (skipped when none is free).

## 6. QA switches added (screenshots only, never act on files)
`DUPSCOUT_QA_FILTER=all|problems|restored`, `DUPSCOUT_QA_RESTORE=1` (Review folder page: opens the put-back dialog), `DUPSCOUT_QA_TICK=1` (Find copies: ticks all matches and opens the review dialog; it is never confirmed automatically), `DUPSCOUT_QA_DONE_PREVIEW=1` (renders the dialog's "done" layout with synthetic outcomes; no file is touched).

## 7. Known gaps
* The results page (owned by another developer) still uses the old `ReviewDialog`; it should switch to `RemovalGroup.FromGroup` + `RemovalPlanDialog.Show`. The old `QuarantineService.Plan(...)` stays for compatibility but has no group/keeper information, so only the location-based and (new) protected-path checks apply to it.
* Cross-volume restore that fails verification leaves the unverified copy at the target (as in 3.x); the quarantined original is kept.
* Thumbnails of videos in the review list need ffmpeg (glyph otherwise).
