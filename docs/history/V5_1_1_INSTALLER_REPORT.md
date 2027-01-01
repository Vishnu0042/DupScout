# DupScout 5.1.1 installer validation report

Branch `v511-installer`. Scope: does the Inno Setup installer (`installer\DupScout.iss`, per-user, AppId `{6B0E9F2C-...-3F405161}`) install, upgrade in place and uninstall safely, and can `build.ps1` overwrite a shipped artifact. Everything below was run on this machine (Windows 11 Home 10.0.26300, not elevated, Inno Setup 6.7.3). Scratch evidence (logs, diffs, snapshots, scripts): `C:\dev\dupscout-v5\v511\installer\` (`snap\`, `scripts\`, `*.diff`).

## Limitation (read first)

**The real installers (`dist\DupScout-5.0.0-setup.exe`, `dist\DupScout-5.1.0-setup.exe`) were never run, and a real-AppId upgrade of a real 5.0.0 install was NOT executed.** This machine has a real DupScout under the shared AppId, and no isolated OS exists: Windows Sandbox is not installed (`C:\Windows\System32\WindowsSandbox.exe` missing), `vmms` (Hyper-V management) is absent, Windows 11 Home, process not elevated, only the `vmcompute` service runs (virtualization-based security). I did not try to enable features or elevate.

Instead the tests used **test-only installer variants** built from the real script with only identity strings changed (own AppId, own names, scratch install dir, own task folder). The install/upgrade/uninstall *logic* (file copy, Restart Manager, uninstall log, registry, shortcuts, tasks) is identical Inno code driven by identical sections, so the behaviour transfers; what does not transfer and remains untested: (a) interaction with the real key/shortcuts/dir (checked only by before/after snapshots proving I did not touch them), (b) the elevated "install for all users" path, (c) interactive (non-silent) wizard and message boxes, (d) Windows 10 / other machines, (e) SmartScreen on the unsigned installer.

Discrepancy with the brief: the real install on this machine is already **5.1.0**, not 5.0.0 (`DisplayVersion 5.1.0`, `InstallDate 20261208`, written by Inno 6.7.3, `DupScout.exe` 5.1.0+3df7d94, all 281 files byte-identical to the 5.1.0 portable ZIP, `unins000.exe` written 10:56 today, still present: three zero-byte `onnxruntime_profile__2026-12-07_*.json` files from 5.0.0 runs). So a real 5.0.0 to 5.1.0 in-place upgrade did happen on this machine before this task started (not by me); I only have its end state, not a trace of it.

## Method

1. Read-only snapshot of the real footprint before and after (`scripts\real-snapshot.ps1`): the `{6B0E9F2C-...}_is1` key values, install dir list with sizes, mtimes and file versions (286 files), Start Menu folder, both `.lnk` targets, all scheduled task names (298, none under `\DupScout\`), all Uninstall key names, Start Menu folders, Desktop. **Result after all tests: every one of these is byte-identical to before** (reg.json, installdir.csv, startmenu.txt, lnks.txt, tasks.txt, alltasks.txt, uninstallkeys.txt; zero differences in Start Menu folders, Desktop and Uninstall key names). The real app was running throughout (PID 18080); the real data folder `%LOCALAPPDATA%\DupScout` was never opened (only the process-wide guarantee: every test launch set `DUPSCOUT_DATA` to a scratch folder or ran in portable mode inside the scratch install).
2. Variant script `scripts\make-variant.ps1` does exact-string replacement on a copy of the product script and throws if a pattern is missing. Diff of variant vs the **original** (5.1.0) script, `git diff --no-index -U0`:

```
-AppId={{6B0E9F2C-5B7D-4E54-9C0B-1D2E3F405161}      +AppId={{A7D3C1E4-0F52-4B8A-9E61-7C2D5B3F9A10}
-AppName=DupScout                                    +AppName=DupScoutInstTest
-DefaultDirName={autopf}\DupScout                    +DefaultDirName=C:\dev\dupscout-v5\v511\installer\target\app
-DefaultGroupName=DupScout                           +DefaultGroupName=DupScoutInstTest
-OutputBaseFilename=DupScout-{#AppVersion}-setup     +OutputBaseFilename=DupScoutInstTest-{#AppVersion}-setup
-Name: "{group}\DupScout";                           +Name: "{group}\DupScoutInstTest";
-Name: "{autodesktop}\DupScout";                     +Name: "{autodesktop}\DupScoutInstTest";
-... /TN ""DupScout\*"" /F                           +... /TN ""DupScoutInstTest\*"" /F
```
   8 lines changed, nothing else. The same diff against the **fixed** script (this branch) shows the same identity lines plus the task path `-TaskPath '\DupScout\'` to `'\DupScoutInstTest\'` (9 lines); file `variant-fixed-vs-real-fixed.diff`.
3. Source files: variant A = `dist\DupScout-5.0.0-win-x64-portable.zip` extracted, variant B = the 5.1.0 zip extracted, `portable.txt` deleted in both (the installer's `{#SourceDir}` is `dist\publish-win-x64`, which has no `portable.txt`; the build adds it only to the zip). Built with `ISCC.exe` found as `build.ps1` does (`%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`): `ISCC /DAppVersion=<v> /DSourceDir=<extracted> /O<scratch>\out DupScoutInstTest.iss`. Both compile cleanly.
4. Data: copy of `C:\dev\dupscout-v5\qa2-data` (108 synthetic LFW photos: 108 files, 108 features, 14 people, 103 face links, user_version 5) plus a copy of the 108 photos; the 5.0.0 app added a scan (`--scan`), giving 216 files, 108 pair verdicts, 1 group. Models copied (SFace 38.7 MB, YuNet).

## Tests and results

### Round 1: original script (what ships today)

| Step | Command | Result |
|---|---|---|
| install A (5.0.0) | `DupScoutInstTest-5.0.0-setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=<scratch> /TASKS=desktopicon /LOG=...` | exit 0, 283 files (281 + `unins000.exe/.dat`), exe 5.0.0, Start Menu and Desktop `.lnk` exist and target the scratch exe, no `portable.txt` |
| launch A | `DUPSCOUT_DATA=<scratch data>`, `--scan <photos>` | alive and responding, scan completed in the scratch DB |
| upgrade B (5.1.0) **while A is running**, no `/TASKS` | same switches | exit 0 in 19 s. Log: `RestartManager found an application using one of our files: DupScout`, `Shutting down applications using our files`; A was closed by Setup (no prompt), not restarted. All 281 files byte-identical to the 5.1.0 source. Desktop icon task was **remembered** from A ("Selected Tasks: desktopicon") and the icon was recreated. |
| uninstall key | `HKCU\...\Uninstall\<guid>_is1` | `DisplayName "DupScoutInstTest version 5.1.0"`, `DisplayVersion 5.1.0`, `InstallLocation <scratch>\app\`, `UninstallString "<scratch>\app\unins000.exe"`, `QuietUninstallString ... /SILENT`, `MajorVersion 5 / MinorVersion 1`, `EstimatedSize 250017`; installer log: `Deleting uninstall key left over from previous non administrative install` then re-created |
| stale files | file sets of the 5.0.0 and 5.1.0 packages | **identical: 281 files in each, 276 byte-identical, 5 changed (`DupScout.exe`, `DupScout.dll`, `DupScout.Core.dll`, `DupScout.deps.json`, `README.md`); no file in 5.0.0 that 5.1.0 no longer ships, none new.** So there are no stale files from this upgrade. The script has no `[InstallDelete]`, so a future version that drops a file would leave it behind (harmless for DLLs because `deps.json` lists what loads, but unbounded growth). |
| 5.1.0 exe on 5.0.0 data | `DUPSCOUT_DATA=<scratch>`, `--page photos`, `DUPSCOUT_PHOTOS_SECTION=People` | alive, responding. All rows survive: files 216, features 216, people 14, face_links 103, pair_verdicts 108, groups 1; new table `ai_model_use` created; `csig` column added to `face_links` and `face_rejects` (lazily, when the People page loads, not at startup); user_version stays 5. Models folder hashes identical before and after. |
| uninstall **while app running** | `unins000.exe /VERYSILENT` | **DEFECT.** Exit code **0** after 2 s; the app kept running; the uninstaller deleted what it could, left **81 loaded DLLs** behind (`Failed to delete the file; it may be in use (5)`), already removed its own registry key and `unins000.exe` (so it cannot be re-run), removed the shortcuts. Result: a broken, orphaned install folder reported as success. |
| `schtasks` line | log: `Running Exec parameters: /Delete /TN "DupScoutInstTest\*" /F`, `Process exit code: 1`; run by hand against four probe tasks | **DEFECT (silent no-op).** `schtasks /Delete /TN "<folder>\*" /F` prints `ERROR: The system cannot find the file specified.` (exit 1): wildcards are not accepted. The line has **never deleted anything**, so the user's scheduled tasks (all in `\DupScout\`, created by Settings) are left behind after uninstall and keep launching a missing exe. It also **cannot delete anything else** (no match at all), so the worry that it could hit non-DupScout tasks does not apply to the script as written. |
| uninstall with app closed (baseline) | same | exit 0, key, shortcuts and tracked files removed; untracked files stay (a `user-note.txt` and a planted `onnxruntime_profile_*.json`), so the app folder stays |
| scratch data after uninstall | hashes | settings.json, models, DB rows identical; data folder never touched |

### Round 2: fixed script (this branch), old 5.0.0 variant upgraded by the fixed 5.1.0 variant

Build: `ISCC ... /O<scratch>\out-fixed DupScoutInstTest-fixed.iss` (clean compile, including the `[Code]` section).

| Step | Result |
|---|---|
| install A (original 5.0.0 installer) then run it | as above |
| plant sentinels in the app folder: zero-byte `onnxruntime_profile__2026-12-07_22-23-52.json` (what real 5.0.0 runs left), `user-note.txt`, `data\portable-style.db`; plus `target\sibling.txt` | |
| upgrade with fixed B while A runs | exit 0 in 18 s, A closed by Restart Manager, **no "Attempting to restart applications"** line any more (`RestartApplications=no`), 281/281 files identical, sentinels survive, previous task choice kept; B started, DB intact (216/14/103/108/1) |
| uninstall **while B is running** (fixed uninstaller) | **exit 1**, log `InitializeUninstall returned False; aborting.`; 286 files before and after, registry key, both shortcuts, tasks and the running app all untouched. Nothing is half-removed. |
| close B, uninstall | exit 0 in 3 s; key removed; Start Menu folder and Desktop `.lnk` removed (only those two entries differ); `\DupScoutInstTest\probe1` task **deleted** (PowerShell exit 0); the probe tasks `\DupScoutInstTest\sub\probe1b`, `\DupScoutInstTestOther\keep` and `\Other_InstTest\DupScoutInstTest` **survive** (exact folder only); `onnxruntime_profile_*.json` removed; `user-note.txt`, `data\portable-style.db`, `sibling.txt` and the non-empty app folder stay; scratch data listing (names and sizes), settings.json hash, models hashes and DB row counts identical |
| downgrade (5.0.0 installer over 5.1.0) | allowed silently (exit 0, files and `DisplayVersion` become 5.0.0). The 5.0.0 app then opened a database already touched by 5.1.0 (extra `csig` columns and `ai_model_use` table) alive and responding, same row counts, no errors in its log. |
| `portable.txt` | not shipped by the installer, never created, never removed. Install over a folder that contains one (portable unzip into the same folder): kept; the installed exe then keeps its data in `<app>\data` (verified: `dupscout.db`, `logs`, `models` created next to the exe), and after uninstall `portable.txt` and `data\` (with the DB) remain. Environment variable `DUPSCOUT_DATA` still overrides it. |
| leftovers of the tests | removed: test Uninstall keys, Start Menu folders, Desktop links, probe tasks and their (empty) task folders; scratch install folders |

(A test launch on fresh scratch data most likely shows the modal Welcome dialog, which would explain why `CloseMainWindow` did not end the process within 15 s (not confirmed); that is why one uninstall in the portable run correctly refused and I stopped that test process by PID, path-filtered to the scratch folder.)

## Static analysis of the real script

* **Upgrade while running.** `CloseApplications` defaults to `yes` in Inno 6; verified: Setup uses Restart Manager, closes the app without a prompt in silent mode (how it closes it, and whether unsaved work is lost, was not examined), and restarts nothing because DupScout does not call `RegisterApplicationRestart` (grep: no match). Locked files that Restart Manager cannot close (another session, elevated process) would fall to Inno's in-use handling; not reproducible here. Every file is rewritten (`ignoreversion`), including identical ones; this keeps the same names and has no downside except time.
* **Data and models can never be deleted by the installer.** `[Files]` only writes `{app}`; the uninstaller removes only what its log recorded plus the single `[UninstallDelete]` pattern added here; there is no recursive delete anywhere. `%LOCALAPPDATA%\DupScout` is outside `{app}`. Only if a user chose `{app}` = their data folder would data and program files share a folder, and even then only logged program files are removed (tested equivalent: `{app}\data` survives).
* **Scheduled tasks.** All tasks the app creates are `DupScout\<name>` (`ScheduleService.TaskFolder`), actions `"<exe>" --scheduled "<name>"`; they run without `DUPSCOUT_DATA`, i.e. on `%LOCALAPPDATA%\DupScout` (or the portable folder if the exe sits next to `portable.txt`). An in-place upgrade keeps the exe path, so tasks keep working. The shared folder name means a portable copy's tasks are removed too when the installed app is uninstalled (inherent to the existing design; the fix keeps that intent).
* **Per-user vs elevated install with the same AppId (not testable here, no elevation).** `PrivilegesRequiredOverridesAllowed=dialog` lets the user pick "all users": the elevated install goes to `C:\Program Files\DupScout` with an HKLM key, while an existing per-user install keeps `%LOCALAPPDATA%\Programs\DupScout` with its HKCU key. From Inno's documentation and the `Deleting uninstall key left over from previous non administrative install` / `Detected previous administrative ... install?` log lines, the mode switch is detected but the two installs are separate trees: you can end up with two copies of the program and one Add/Remove entry, and the per-user uninstaller no longer reachable. Data folder is per-user either way, so no data loss. I did NOT change this (it is a product decision: remove the `dialog` override to make DupScout per-user only, or leave it and document it).
* **Downgrade.** No check exists; an older setup installs over a newer one silently (tested, works, DB still opens). Acceptable; a `[Code]` version check would be a new behaviour.
* **Signing.** Installer and exe are unsigned: expect SmartScreen / "unknown publisher".
* **Uninstaller does not use Restart Manager** (Inno limitation), hence the defect above.

## Changes made (installer\DupScout.iss, AppId unchanged)

1. `CloseApplications=yes`, `RestartApplications=no` in `[Setup]`. First is the default made explicit; second only removes the (never triggered) automatic relaunch, which would start the app without the user's environment.
2. `[UninstallDelete]`: `Type: files; Name: "{app}\onnxruntime_profile_*.json"`. 5.0.0 wrote empty profiling files into the program folder (the real install has three); they are not in the install log, so the folder was left behind. File pattern, directly inside `{app}`, nothing else.
3. `[UninstallRun]`: replaced the non-functional `schtasks /Delete /TN "DupScout\*"` with `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "Get-ScheduledTask -TaskPath '\DupScout\' -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false"` (`{sys}\WindowsPowerShell\v1.0\powershell.exe`, hidden). Exact folder, no wildcard, per-user rights are enough (tested: only the folder's direct tasks removed; subfolder and similarly named tasks survive). If PowerShell is blocked it fails silently like before.
4. `[Code]`: `InitializeUninstall` refuses to start while `{app}\DupScout.exe` cannot be opened for writing (it is running). Silent: exit 1 with no changes; interactive: one message box ("Close it, then run the uninstaller again. Nothing has been removed."). Risk: a false "running" if the exe is read-only or ACL-locked (Inno would then fail to delete it anyway); the interactive message box itself was not exercised (silent only).

All four were validated by rebuilding the variants from the modified script (Round 2). Existing installs made by the old script keep their old uninstaller until upgraded: the new uninstall behaviour applies after the next install of a build that contains this script.

## build.ps1 overwrite guard

Before: `Publish` deletes and rewrites `dist\DupScout-<ver>-<rid>-portable.zip` (`if (Test-Path $zip) { Remove-Item $zip }`) and ISCC overwrites `DupScout-<ver>-setup.exe` without asking, so re-running a build after a missed version bump silently replaced a shipped artifact (the version comes only from `Directory.Build.props`). `SHA256SUMS-<ver>.txt` is not written by the script, but is a released artifact too.

After: right after reading the version, before restore/build/test, the script throws `Refusing to build <ver>: dist\ already holds <files>` if any of `DupScout-<ver>-setup.exe`, `DupScout-<ver>-win-x64-portable.zip`, `SHA256SUMS-<ver>.txt` (plus the `win-arm64` zip with `-Arm64`) exists. No override switch on purpose: to rebuild a never-released version delete its files by hand. `dist\publish-<rid>` stays unversioned scratch. Tested in a scratch copy of `build.ps1` with fake `dist\` contents (hash before and after): setup only, zip only, sums only, all three, arm64 zip with `-Arm64`: each refused and left `dist\` byte-identical; empty `dist\` is not refused. (My first test run falsely passed because the throw message contained `$version:`, a PowerShell parse error; fixed with `${version}` and re-run; the script parses with 0 errors.)

Not touched: any file under `dist\`, tags, other branches.

## Open items

* Run the real-AppId upgrade (5.0.0 to 5.1.1 over an existing install) on a clean VM or Windows Sandbox; verify the elevated "all users" path and the interactive wizard there.
* Decide on the `dialog` privilege override (see above).
* Consider `[InstallDelete]` for files a future version stops shipping.
* Sign the installer.

## Addendum: final 5.1.1 build (round 3)

Same method as above, using the final script and the final 5.1.1 files: variant A = 5.1.0 portable ZIP files, variant B = `dist\publish-win-x64` of the 5.1.1 build (the variant 5.1.1 setup is 31 bytes larger than the real `DupScout-5.1.1-setup.exe`: only the identity strings differ). Install A (exit 0), plant sentinels, start A, upgrade with B while A runs: exit 0 in 15 s, A closed by Restart Manager, 287/287 installed files identical to the source, sentinel kept. Uninstall while B runs: exit 1, app and files untouched. Uninstall after closing: exit 0, key and Start Menu folder removed, zero-byte `onnxruntime_profile_*.json` removed, the planted `user-note.txt` stays (by design). Snapshot of the real DupScout install (registry key, 286 files, Start Menu, shortcuts, tasks) before vs after: byte-identical. The real `DupScout-5.1.1-setup.exe` was not run.

## Addendum: 5.1.2 (round 4)

Same method with the 5.1.2 files: variant A = 5.1.1 zip files, variant B = `dist\publish-win-x64` of the 5.1.2 build. Upgrade while A runs: exit 0 in 15 s, A closed, 287/287 files identical, sentinel kept; uninstall while running refused (exit 1, nothing removed); uninstall after close exit 0 (only the planted `user-note.txt` remains); snapshot of the real DupScout install byte-identical before and after. The portable 5.1.2 zip launches, keeps its data in `data\` and exits 0 after the Welcome dialog is dismissed. UI Automation on the extracted portable apps (same copy of a synthetic photo catalog): the "Filter by technical quality" box is **disabled in 5.1.1 and enabled in 5.1.2**. The embedded build revision of 5.1.2 reads `+fb359e8` (the parent commit; the 5.1.2 changes were committed after the build). The real installers were not run.
