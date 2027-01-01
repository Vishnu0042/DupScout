# File Triage & Rapid Sorting - design (v5.3.0)

Goal: pick folder -> see one file -> press key -> file moves -> next file. Fast, and never at the cost of a file.
Consolidated from six independent reviews (UX, architecture, file safety, preview, QA, code review).

## Approaches considered
1. **New module over audited primitives (chosen).** Own journal and queue; the mover is a `partial` of `QuarantineService`, so file
   removal stays in the one audited file.
2. Route moves through `QuarantineService.Execute`. Rejected: tied to the review root, renames to `0001_name`, hashes twice, manifest per operation.
3. WebView2 / shell preview handlers / LibVLC for rendering. Rejected: HWND hosting steals keyboard focus (breaks the core interaction), adds size.

## Layout
- `Core/Quarantine/QuarantineService.Transfer.cs` - stamp, probe, move one file (rename or verified copy).
- `Core/Triage/` - models, store, session (queue, worker, undo, recovery), bindings, preview parsers (pure, unit-testable).
- `App/Triage/` - page, setup, preview handlers + registry (WPF).

## Move rules
- Same volume: `MoveFileExW` with flags 0 (never overwrites, never silently copies). No hashing.
- `ERROR_NOT_SAME_DEVICE`: free-space check, `CopyFileExW` (keeps alternate streams) to `~tri-<16hex>.dupscout-partial`,
  SHA-256 verify, flush, publish by rename, then guarded removal of the source. Source removal fails: remove our copy; if that fails, keep both.
- Name taken: auto-rename `name (1).ext` (default), skip, or ask. Ask is resolved **before** the screen advances. There is no Replace.
- Every candidate destination name is journaled before it is tried.
- Refused: protected locations, links, online-only placeholders, names ending in dot or space, file already in that folder.
- Discard is an ordinary destination folder. No Recycle Bin, no delete.

## Identity and recovery
A stamp = size + write time (2 s tolerance) + quick hash. A path that merely exists is never trusted.

| Disk at start-up | Result |
|---|---|
| source matches, destination absent / foreign | not moved: back in queue, our temp removed |
| source absent, destination matches | moved |
| both match | keep both, needs attention, never auto-queued |
| both absent, temp matches SHA-256 | publish temp |
| drive offline / unreadable | unresolved, retried next time |
| anything else | needs attention; delete nothing |

## State
SQLite tables `triage_*`, `CREATE TABLE IF NOT EXISTS`, **no schema-version bump** (released versions still open the database).
`synchronous=FULL` for journal writes. Destinations and shortcuts live there too (older versions would drop unknown settings.json keys).
Each session snapshots its destinations.

## Queue and undo
One worker thread. The UI advances immediately; failures go to "needs attention" and never replace the file on screen.
Undo is newest-first and multi-step: queued move = cancel; done move = move back only if the destination still matches.
Original name taken = offer `(restored N)`. Missing or foreign file = flagged, does not block older undos.

## Input
Keys handled at window level while the page is visible; ignored in text inputs; auto-repeat ignored; armed only once the current
file is on screen; D1 = NumPad1; Ctrl+1..9, Ctrl+B, Ctrl+N, Ctrl+T, Tab, Esc reserved. Mouse: Middle, Back, Forward. Ctrl+T opens the page.

## Previews
Image (WIC, zoom, rotate, GIF frames), video/audio (Windows codecs, fallback card), PDF (`Windows.Data.Pdf`; App TFM becomes
`net10.0-windows10.0.19041.0`), DOCX (FlowDocument), XLSX (capped grid), PPTX (positioned text and pictures, approximate), text/RTF/ODF/EPUB
(text), archives (listing), everything else (card with reason and guarded "open externally").

## Not doing
Bundled codecs or ffmpeg; legacy binary DOC/XLS/PPT rendering; delete/recycle; editing files.
