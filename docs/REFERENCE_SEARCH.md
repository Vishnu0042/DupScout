# Find similar to file (reference search)

Pick **one file of any type** and one or more locations (folders, a whole drive). DupScout looks for files that are
byte-identical to it or related to it, and tells you *how* they are related. It never moves or changes anything by itself.

## Using it
1. **Find similar to file** in the left navigation.
2. *Select reference file* (or drag a file onto the page). The card shows type, size, dates, metadata, a preview and
   **what kind of matching is possible** for this file (e.g. "Exact copies + visually similar images", or "Exact copies only").
3. *Add folder / pick drive*. Several locations are fine; whole drives and removable drives work if accessible.
4. Optional **Advanced** settings (defaults are fine): recursive, hidden files, include/exclude extensions,
   *Exact only* vs *Exact + similar*, strictness (Strict / Recommended / Loose), performance mode, GPU hint.
5. **Find matches**. Results appear while the search runs; Pause / Resume / Cancel keep what was found so far.
6. Inspect (Compare), open the file or its folder, export CSV/JSON, or tick files and *Add selected to review folder…*
   which uses the normal reviewed, reversible quarantine flow.

## What the five classes mean
| Class | Meaning | Typical examples |
|---|---|---|
| **Identical copy** (ExactBinary) | same size and SHA-256; every byte equal | renamed copy, copy on another drive |
| **Same content, different file** (ContentEquivalent) | bytes differ, picture/sound/text is the same | re-saved/resized/converted image, MP3 vs FLAC of one recording, DOCX vs TXT with the same text, same archive contents |
| **Highly similar** (HighlySimilar) | clearly the same source with a visible/audible/textual change | rotated or mirrored image, lightly edited document, lower-quality re-encode |
| **Partial match** (PartialContent) | shares a substantial part | cropped image, trimmed video/audio, archive with overlapping contents |
| **Possible match** (NeedsVerification) | weak signal; look at it yourself | generic "similar", model-based matches |

Scores are shown only where the algorithm defines one ("hash similarity 94 %", "% of sampled frames agree", …). They are
closeness measures of that algorithm, **not** the probability that a file is a duplicate, and the UI says so.
"No matches found" means nothing was found *with the analysis available for this file type* in the locations searched.
It is never proof that no similar file exists (e.g. an image in a format whose Windows codec is not installed can only be matched byte-for-byte).

## How it works (staged, no full-drive deep analysis)
`ReferenceSearchService` (`src/DupScout.Core/Search`):
1. **Reference** – size, quick hash, streamed SHA-256, features from the matching analyzers (kept in memory only; no copies of the reference are made).
2. **Enumerate** – same walker as library scans (read-only, reparse points not followed, protected system folders and cloud placeholders skipped).
   Only two kinds of files survive: *exact candidates* (same size, **any** type) and *similarity candidates* (same content family as the reference and supported by an analyzer).
   Size is never used to rule out similarity (resized/cropped/re-encoded files differ in size).
3. **Exact** – quick hash on same-size files, SHA-256 only when the quick hash agrees.
4. **Similarity** – per compatible analyzer: features come from the shared SQLite cache (computed once by whichever scan or search saw the file first; invalidated by size+mtime+quick hash+analyzer version);
   video/audio are first filtered by duration (0.2×–5×, one cheap ffprobe call) because decoding costs seconds per file;
   the analyzer's own indexed matcher (Hamming index, MinHash LSH, inverted indexes) then runs over *reference + candidates*.
5. **Classify** – `MatchClassifier` maps analyzer relations/scores to the five classes with conservative thresholds (all in one file).
6. **Persist** – search and matches are stored (`ref_searches`, `ref_matches`; schema v2) so earlier searches can be reopened.

File-system rows written for candidates never touch the library scan's bookkeeping (`last_scan` is left alone), so the Dashboard is unaffected.

## Errors and edge cases
Missing reference → clear error; no readable search location → clear error; unreadable files/folders, missing ffmpeg, changed files and
an edited reference are **warnings** in the result; cancelling returns partial results flagged `Cancelled`. A reference that changes while
being read is re-read once. Concurrent searches are supported.

## Limits
See [ACCURACY.md](ACCURACY.md) for measured precision/recall per file type and transformation, and [TESTING.md](TESTING.md#known-limits).
