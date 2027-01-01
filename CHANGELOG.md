# Changelog

Versions before 5.3.0 were released privately; dates are those of the release builds.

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
