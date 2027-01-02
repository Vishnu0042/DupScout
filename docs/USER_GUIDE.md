# DupScout user guide

Installing and first steps are described in the [README](../README.md#installation). To try DupScout safely, make a copy of a folder you know and practise on the copy.

## The safety model in one minute
* DupScout only **reads** your files while scanning. It never changes them.
* It never deletes. The most it does is **move** files you selected into a *review folder*
  (default `C:\Users\<you>\DuplicateReview`), after showing you exactly what will happen.
* Every move is verified by SHA-256, journaled, and can be undone from the **Quarantine** page.
  Nothing is ever overwritten; name collisions get a numbered name.
* "Suggested keeper" is a hint (folder, file name, resolution…), never a decision. Nothing is pre-selected.
* Files in Windows, Program Files and other system locations are not scanned by default and can never be moved.
* When you are happy with the result, empty the review folder yourself in File Explorer.

## Running a scan
1. **New scan** → *Add folder* / pick a drive (external, USB and network locations work when accessible).
2. Optional: exclude folders or patterns (`*.tmp`), restrict extensions, set min/max size, include hidden files,
   choose which content families to analyse, tune similarity strictness.
3. Pick a performance mode:
   * **Power Saver** – few threads, minimal disk pressure.
   * **Balanced** (default).
   * **High Performance** – all cores; best on SSDs.
   * **Custom** – threads, memory budget, concurrent files, external processes.
   * **Hard disk (HDD) friendly** (5.1.3, a check box under *Speed and computer load*, works with every mode): every reading step reads one file
     at a time, so a spinning disk's head does not jump between files. The matching rules do not change (same groups); it is slower on SSDs.
     It is ticked automatically, with a note, when a folder you add is on a drive Windows reports as a hard disk; USB adapters sometimes do not
     report it, so tick it yourself for an external hard disk.
   * Large photo collections on a hard disk: the **first** scan with picture similarity reads pictures more than once while it verifies
     look-alikes. 5.2 cut that roughly in half (measured on real photographs: 11.7 x -> 5.3 x the picture bytes on a look-alike-heavy set,
     4.1 x -> 2.6 x on an ordinary collection). A scan for **exact duplicates only** does not have this cost. Later scans reuse the results.
   * After upgrading to 5.2 the first scan checks picture pairs again once (the rule for "perspective" matches became stricter).
4. **Start scan**. You can pause, resume or cancel. Cancel keeps all finished work cached, so the next scan continues cheaply.

Second and later scans are **incremental**: unchanged files are not re-read in full. A file counts as unchanged only if its
size, modified time and a head/middle/tail fingerprint all still match.

Cloud-only placeholders (OneDrive "online only" files) are skipped so the scan never triggers a download.

## Find similar to a file (new in 2.0)
Have one file and want to know where else it lives, in any form? Use **Find similar to file** in the left navigation.
1. Choose the reference file (or drag it onto the page). The card shows what DupScout can do for that type
   ("Exact copies + visually similar images", "Exact copies only", …).
2. Add one or more folders or drives. Optional *Advanced*: subfolders, hidden files, include/exclude extensions,
   *Exact only* or *Exact + similar*, strictness, performance, GPU.
3. **Find matches**. Results stream in; pause, resume or cancel at any time.
4. Matches are grouped into five classes: **Identical copy**, **Same content, different file**, **Highly similar**,
   **Partial match**, **Possible match**. Use *Compare* for a side-by-side view (images, video frames, text differences, audio playback),
   open the file or its folder, export CSV/JSON, or tick files and *Add selected to review folder…* (same reversible review folder as scans).

Scores are closeness measures of the method used, **not** the probability that something is a duplicate. "No matches" means nothing
was found with the analysis available for that file type in those locations. Nothing is ever deleted or moved without your confirmation.
Measured accuracy per file type and per kind of change is in [ACCURACY.md](ACCURACY.md).

## Sort files one by one (new in 5.3)

*Sort files* in the left menu (Ctrl+T). Choose a folder, add destinations, press **Start sorting**: DupScout shows one file at a time; press a destination's key (or its button, or a mouse button you gave it) and the file is moved there and the next one appears.

**Set up.** Each destination has a name, a folder, a colour, a keyboard shortcut, an optional mouse button (middle, back, forward), *On* (in use) and *Button* (show it on screen). Click a shortcut button and press the new key; Delete clears it. Conflicts and keys used by DupScout or Windows are reported and block the start. *Restore default shortcuts* gives 1-9 again. Destinations and shortcuts are remembered. There is no built-in "delete": if you want a discard pile, make a destination called Discard and empty it yourself later, so nothing is destroyed by a key press.

| Default key | Does |
|---|---|
| 1 ... 9 (number row or pad) | move to destination 1 ... 9 |
| Space | skip |
| Ctrl+Z | undo the last move (repeat for earlier ones) |
| Left / Right | previous / next file |
| K, M | play or pause, mute |
| + / -, F, 0, R | zoom, fit, actual size, rotate (view only) |
| PageUp / PageDown | previous / next page, slide or worksheet |
| I, F11, P, Esc | file information, full screen, pause, leave full screen |

**What you can see.** Pictures (including EXIF rotation, animated GIF, multi-page TIFF), video and audio that Windows can play, PDF (up to 256 MB), Word, Excel and PowerPoint (.docx/.xlsx/.pptx: a readable approximation, not the original layout), text files (encoding detected), RTF/OpenDocument/EPUB (text only), archive listings. For anything else, including the old .doc/.xls/.ppt formats, damaged or password-protected files, a card says why and offers *Open in another program* and *Show in Explorer*. *Open in another program* starts only pictures, video, audio, ordinary documents and archives; for anything else use *Show in Explorer*. A video Windows has no codec for shows a still frame if ffmpeg is installed.

**Safety.** Files are moved, never overwritten. If the name is taken, the file gets a number (`name (1).ext`), or is skipped, or you are asked and shown both, as you choose. To another drive, the file is copied, checked byte for byte, and only then removed. A file that is locked, has changed since it was listed, or cannot be moved stays where it is and is listed under *needs attention*.

**Stop and continue.** *Pause* hides the file. *End session* (or closing DupScout) keeps the session; resume it from the *Sort files* page, including undo. After a crash, DupScout checks each interrupted move against the disk when the session is reopened and never moves a file twice.

**Not offered for sorting:** hidden and system files, online-only cloud files, and links and junctions; the completion screen says how many of these were left out. Files in subfolders are offered only when *Include subfolders* is on, and are not counted otherwise.

## Reading results
* **Exact duplicates** – byte-identical files of any type.
* **Similar images / videos / documents / audio** – groups show *why* each file matched (Resized, Cropped, Rotated,
  Mirrored, Re-encoded, Same text content, …). A score is shown only where the algorithm defines one, e.g. *hash
  similarity 94 %*. It is **not** a probability that the files are duplicates.
* **Needs review** – low-confidence or very large chained groups. Two similar photographs are not identical files:
  look at them in **Compare** before deciding.
* **Compare** – images: synchronized zoom/pan, before-and-after slider, difference highlighting; video and audio: players
  plus metadata; documents: metadata and highlighted text differences.
* Sort and filter by size, name, similarity, date, folder, type, resolution, duration; search paths; open file location.

## Moving files to the review folder
1. Tick the files you consider redundant (helper buttons such as *Select all except the suggested keeper* only tick boxes).
2. **Move selected to review folder…** shows every source → destination, total size, anything refused (protected, missing…),
   and a warning when a file is on another drive (it is then copied, verified, and only then removed from the source).
3. Confirm. Progress and any failures are reported; locked files stay where they are.
4. **Quarantine** page: restore single files or a whole operation. If something new now sits at the original path,
   the restored file is named `name (restored 1).ext`. *Re-import history* rebuilds the list from manifests if the database is lost.

## Photos and people (optional, 5.0)
The **Photos** page is separate from duplicate results: it never reports a copy and never suggests removing anything.
1. *AI models*: install YuNet (0.2 MB) and SFace (37 MB) to find and recognise faces; DINOv2, SigLIP 2 and YOLOX add look-alike photos, search by description and objects. Nothing is downloaded until you press Install.
2. *Photos > Library*: choose your photo folders. *People and pets*: switch **People features** on, press **Analyse photos** (or *Find faces and people*). It reads each photo once and can be stopped and resumed.
3. *People and pets > Recognised people*: each tile is a group of one person (two or more photos). Open one to see all its faces. Type a name and press Enter. Faces marked *check* sit loosely in the group.
   * **Not this person** takes faces out (they never rejoin); **Move to new person** / **Move to...** fix a group; **Merge with...** joins two groups of one person; **Not a face** hides a poster, statue or false detection (reversible).
   * Every correction of faces (*Not this person*, *Move to...*, *Assign*, *Not a face*, accepting a suggestion, and the **Delete** key, which removes the selected faces from the person, also for many faces at once) shows an **Undo** bar for 20 seconds. Undo puts back exactly the faces that were touched, or declines if something else has changed since. Only the latest correction can be undone, and it cannot be undone after you close DupScout. **Merge**, renaming, hiding a person and *Group again* are not covered by Undo (a merge can be split again with *Move to new person*). *Read faces again (keeps names)* repairs unreadable face data without losing names.
   * **Not sorted yet** lists faces DupScout could not place (small, turned away, blurred, seen once), with a *Maybe...* suggestion when one resembles a person; nothing is assigned until you say so.
   * **Group again** re-reads all faces after you analysed new photos; your names and corrections are kept.
4. Privacy: face templates are stored only on this computer, encrypted for your Windows account. *Erase all face and people data* removes face boxes, templates, groups, names and corrections (albums stay). It also deletes the older copies of the database that DupScout made next to it (`dupscout.db.bak-v*` from before updates, `dupscout.db.corrupt-*` set aside after damage), because they can hold the same data; whatever only those copies held goes with them. Copies you made yourself, under other names or elsewhere, are not touched. If the data could not be wiped from disk (for example another window holds the database), DupScout says so; erase again.
Close relatives and look-alikes can end up in one group (measured: two brothers did): use *Move to new person* to split them. Details and numbers: [V5_PEOPLE_REPORT.md](V5_PEOPLE_REPORT.md).

### Photo quality filter (Photos > Browse)
The quality box lists photos that look **blurry**, **too dark** or **over-exposed**, with a count for each. It only lists; nothing is moved or deleted. It is measured from the picture alone while photos are analysed (*Measure now* does it without the AI models). Treat it as a review list, not a verdict: it was tuned on generated test pictures (known degradations of about 110 photographs), not on human judgement. In those tests it raised very few false flags (under 2 %), but it still **missed about half of strongly over-exposed pictures** and most **motion blur**, and a white page or light screenshot can be listed as over-exposed. *This photo is fine* removes a picture from the lists (it follows the photo by content, the file is untouched).

## Optional components
* **ffmpeg / ffprobe** for similar video and audio. Settings shows whether it was found. Without it those files still get exact detection.
* **Windows image extensions** (HEIF, AV1, RAW) so HEIC/AVIF/RAW files can be compared visually.
* **AI embedding model (advanced):** Settings → import a local `.onnx` image-embedding model; choose CPU, Auto (DirectML GPU) or a
  specific adapter. Matches from this method always land in *Needs review*. Nothing is downloaded by the app.

## Scheduling
Save a scan as a *scheduled scan* (every N hours). It runs while DupScout is open, and you can additionally register a per-user
Windows Task Scheduler entry (no admin needed) that starts `DupScout.exe --scheduled "<name>"`. Everything stays offline.
The Task Scheduler entry is not offered when DupScout runs from a removable or network drive, or as a portable copy on another drive than Windows: another drive can later get the same letter. The schedule still runs while DupScout is open; an entry made earlier is not changed.

Since 5.1.1 a scheduled scan whose name contains \ / : * ? < > | % or a double quote cannot be registered with Windows Task Scheduler (rename it); an older schedule with such a name keeps working until you edit it. Files that run programs (for example .exe, .lnk, scripts and macro documents) are no longer opened from the results or compare windows; open them from Explorer if you really mean to.

## Where data lives
* **Installed app:** `%LOCALAPPDATA%\DupScout`: `dupscout.db` (index/cache/results), `settings.json`, `logs\`, `models\`.
* **Portable ZIP:** the same files in a `data\` folder **next to `DupScout.exe`**. The ZIP contains a marker file `portable.txt`; while it is present
  the program uses `data\` (if that folder cannot be created, e.g. a read-only location, it falls back to `%LOCALAPPDATA%\DupScout`).
  Delete the extracted folder and everything goes with it.
* The **review folder** (default `C:\Users\<you>\DuplicateReview`, Settings → Review folder) is separate in both cases.
* Settings → *Clear index and cache* wipes the scan index, results, history and cached fingerprints, and deletes the older database copies (`dupscout.db.bak-v*`, `dupscout.db.corrupt-*`). Albums, people names and corrections (with the photo paths they refer to) and the review folder history are kept. Nothing is written into scanned folders.

## Known limits (honest list)
If a safety copy of the database cannot be completed (for example the disk is full) a half-written `dupscout.db.bak-vN.partial` could be left next to the database in versions before 5.1.2; it contains file paths and can be deleted.
See [TESTING.md](TESTING.md#known-limits). Highlights: crops are found only when they roughly line up with the sampled crop
windows and keep the aspect ratio; EXIF rotation is ignored by duplicate matching (the Photos page and face detection do apply it); trimmed-video detection is best effort; audio compares the
first 60 s; legacy `.doc/.xls/.ppt` and SVG/PSD get exact-duplicate detection only; PDF vs. other formats usually reports
*Similar text* rather than identical.
