# Changelog

Versions before 5.3.0 were released privately; dates are those of the release builds.

## 5.3.2 (in the source, not yet released as a download)

Closes most of what 5.3.1 left open from its security review.

### Security and data safety
* A file moved to another drive is removed only through the same open handle that checked it, and only if it is still the very file that was copied.
* A file that was changed in the review folder is no longer put back without asking.
* A saved duplicate group or reference search keeps the size, time and fingerprint it saw, so a later search can no longer refresh what you are about to act on.
* Cached picture, video, audio and document analysis is reused only while the file's NTFS change time is unchanged, so an edit with the old date put back is noticed. (An analysis cached by an older version can only be checked against what that version recorded.)
* *Sort files* no longer follows a folder that was turned into a link after the folder was listed, also not on *Undo*.
* Reading a PDF stops waiting at the time limit even when a single page never finishes. (The abandoned read keeps running at low priority until it ends or you close the app.)
* Extra NTFS information of a file (NTFS streams) now travels with it to another drive. Permissions are those of the destination folder, as with a copy in Explorer.

### Changed
* The first scan after updating checks cached analysis against each file; files whose change time has moved since are analysed again.
* On FAT and exFAT drives, which record no change time, rescans take longer: exact-duplicate candidates are hashed again on every scan, and every cached picture, video, audio file and document has its quick fingerprint read again, one file at a time, before progress is shown.
* At most four PDFs are read at once. If four of them never finish, later PDFs are skipped until DupScout is restarted.
* Restoring a file that was changed in the review folder now asks first.

### Fixed
* Screen readers read the file or batch in the review folder list instead of an internal type name.

## 5.3.1

A security and bug-fix release. Everyone on 5.3.0 should update.

### Security
* *Open* actions hand only known harmless file types to Windows (*Match a reference* asks before opening anything else), and a name Windows could complete with another extension is never opened. A crafted file name could otherwise run a program.
* Windows programs (schtasks, Explorer) are started by their full path.
* Review-folder records are no longer trusted: an imported or edited record cannot restore a file into a startup or system folder, move files from outside the review folder (also through folder links), or make the program contact another computer without you asking.
* An exact duplicate is moved only after the copy that stays has been read again and still has the same content.
* Files and folders whose names end in a dot or a space are skipped, so one can no longer stand in for its neighbour.
* Shortening a long file name for the review folder keeps its extension.
* Copies to another drive keep the "downloaded from the internet" mark.
* Many crafted documents, archives, PDFs and pictures that could use gigabytes of memory or hang a scan or preview are now limited, cut (and marked as cut) or refused. Some crafted PDFs can still keep one scan busy.
* Archives are reported as having the same content only after the file data inside them has been compared.
* *Erase* and *Clear* also remove old database copies that still held the erased data.
* Model import, downloads and scheduled scans refuse links and removable drives that could redirect them.
* Comparing documents no longer calls them identical when only the first part was read.
* The bundled .NET runtime is 10.0.16.

### Changed
* The first scan after updating reads documents and archives again.
* Scans that find matching archives take longer, because the files inside are compared. An archive that cannot be opened is shown as a possible match.
* Moving exact duplicates reads the kept copy once more.
* An earlier review folder on a network share that was replaced before this update needs to be selected once in Settings to put its files back; later changes are remembered.
* With *Follow shortcuts* on, links that lead to another computer are no longer followed.
* A portable copy that is not on the Windows drive cannot register a scheduled task; the schedule still runs while DupScout is open.

### Fixed
* Audio files stayed on "0:00 / 0:00" in previews for as long as the recording lasts.

## 5.3.0

### Added
* **Sort files** (Ctrl+T): review a folder one file at a time and move each file with a key, a button or a mouse button.
  * Previews for pictures, video, audio, PDF, DOCX, XLSX, PPTX, text, RTF, OpenDocument, EPUB and archive listings, with a clear fallback card for everything else.
  * Custom destinations with colours, shortcuts and mouse buttons; conflict detection; restore defaults.
  * Queue, progress, type filter, jump, pause, full screen, file information panel.
  * Undo (also after restarting), session resume, crash recovery, never-overwrite conflict handling, verified drive-to-drive moves.
* Volume control in the media player.
* Third-party licence texts and terms in the installer and portable package.

### Changed
* Requires Windows 10 version 1809 or later (the PDF preview uses the renderer built into Windows).
* The packages are about 9 MB larger.

### Fixed
* The program could stay running after it was closed, on some graphics drivers (found while building the PDF preview; audio playback was also affected).

## 5.2.0
* Faster picture scans (much less re-reading on hard disks), a stricter rule for perspective matches, safer cache reuse, new application icon.

## 5.1.3
* Hard-disk friendly scanning mode and safety-audit fixes.

## 5.1.1 and 5.1.2
* Undo for face corrections, lower memory use on very large libraries, smaller databases, safer review-folder moves and database upgrades, high-contrast fallback theme.

## 5.1.0
* Face and people corrections follow moved photos; burst frames are no longer called copies; blurry, dark and over-exposed filters.

## 5.0.0
* People: optional local face finding and grouping.

## 4.x
* Redesigned interface, graphics-card support for the AI models, richer compare views.

## 3.x
* Pixel-verified similar-image matching, Photos page, optional AI models.

## 2.0.0
* Find copies of a chosen file.

## 1.0.0
* First version: exact and similar duplicate detection with a reversible review folder.
