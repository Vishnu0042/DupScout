# DupScout 4.0 - Results and Compare UX

Code: `src/DupScout.App/Results/**`, `src/DupScout.App/Compare/**`, `Controls/ZoomPanViewer.cs`, `Controls/ThumbnailImage.cs`, `Controls/Imaging.cs`.
Tests: `tests/DupScout.Tests/Ui/ResultsLogicTests.cs`, `tests/DupScout.Tests/Compare/CompareUiLogicTests.cs`.

## 1. Results hub (rail item "Results", `ResultsHostPage` -> `ResultsHubPage`)
One page, no tab strip of eight pages. At the top a category navigation with a count and the recoverable size per kind:

| Tab (key) | Contents | Wording rule |
|---|---|---|
| Overview (`results`) | headline "You could recover X", per-category cards, scan report expander, pointer card to Photos | nothing is selected and nothing changed |
| Exact duplicates (`exact`) | SHA-256 confirmed copies of pictures, documents, media | |
| Modified copies (`modified`) | confirmed same photo: resized, re-compressed, cropped, rotated, mirrored, edited | |
| Possible matches (`possible`) | NeedsReview groups | "could NOT be confirmed", caution badge on every row, no bulk select |
| Similar documents (`documents`), Videos (`videos`), Audio (`audio`) | one kind each | |
| Other files (`allfiles`) | archives and other kinds that are exact copies | |

A group belongs to exactly one category (`ResultCategories.Primary`: needs-review wins, then the kind), so totals never double count.
"Visually similar photographs" (AI/semantic) is deliberately not a category; the overview and the Modified/Possible pages show a pointer card to the Photos page.

Category page: title + one-line description, search (name/path; the database answers path hits), folder filter, file type (Exact/Other/Possible), relation (Modified/Possible), minimum recoverable size, sort (recoverable size, number of files, name, best match score; ascending/descending), view switch Comfortable (cards with a keeper thumbnail, up to three more previews, badges) or Detailed (compact rows). Filtering and sorting run in memory over the lightweight group summaries (all groups of the scan are loaded once, about 100 bytes each); rows are created off the UI thread; the list is a recycling virtualised ListBox. Thumbnails are decoded lazily by `ThumbnailImage` (cancelled when the container is recycled) and the keeper lookup of a row runs through a newest-first queue of at most 80 pending rows (`RowPreviewLoader`), so fast scrolling drops work for rows that are gone. Empty states (per category and for "filters match nothing"), skeletons while loading, an error bar.

## 2. Decision view (opening a group)
Hero: the recommended copy first and large (preview 320 px high, decode 1100 px), with name, folder, size/resolution/format, dates, badges and "Why this copy" (Core `QualityAssessor` run on demand off the UI thread, cached per group: headline, Clear / Slight / "Too close to call" confidence, plain reasons, caveats). Below: the other copies as cards (preview, checkbox, name, folder, summary, dates, badges, relation, Compare, "Keep this one instead", "Why matched", "Why not recommended"). A quality comparison table (resolution, real detail, size, format, JPEG quality, sharpness, artefacts, metadata, integrity, modified, quality points) marks the better copy only where better is measurable.

Badges (`MemberBadges`, derived by comparing with the other copies, tooltips say what they come from): Recommended to keep, Your choice, Original-looking (estimate), Higher/Lower resolution, Smaller file, Older/Newer, Lower quality (measured JPEG quality/blockiness or estimated upscale), Possible damage.
"Why matched": scan evidence immediately (exact: SHA-256 and size, Measured; similar: scan relation/method, Measured; algorithm score only as an Estimate that says "not a probability and not proof"), plus pixel evidence from `ImageComparer` when the card is expanded (cached summary only).

Safety rules enforced in `GroupDecision` / `GroupSelection` (unit tested):
* nothing is selected by default, ever; only the explicit buttons select ("Select the others for the review folder", Space on a card, Ctrl+A inside a group, the confirmed "Select the others in every group" on list pages);
* the keeper can never be ticked (also not by Ctrl+A or the bulk action);
* every recommendation is overridable ("Keep this one instead" changes the keeper and ticks nothing); "Keep both"/"keep all" protect copies;
* decisions live in `DecisionStore` for the session; files are only ever moved by `ResultsActions.MoveToReview` (review folder, never deleted, undoable).
Keyboard: arrows move between copies, Enter compares, Space toggles the tick, Ctrl+A ticks the others, PageUp/PageDown change group, Esc goes back.

## 3. Compare window (images)
Opened from the decision view (recommended copy = A) or Find copies. One `ImageComparer.Compare` run per pair, asynchronous with a cancel button and an analysis bar, computed once and reused by every view; the window releases all buffers on close. Views (mode bar, keys 1-8): Side by side (the real files; quick reduced decode first, then real pixels up to 40 megapixels; shared zoom/pan, Fit, 100% of real pixels, zoom slider, wheel zoom, drag, double-click fit), Overlay (opacity slider + blink), Difference (heat map + legend), Regions (outlined, clickable list zooms to a region, watermark regions labelled Estimate), Pixels (threshold slider re-analysed off-thread), Structure (SSIM map), Matches (lines between matched keypoints, inliers green, outliers red, toggle), Alignment (crop outline, rotated quad, mirror flag). Right panel "What we found": match strength (Weak/Moderate/Strong/Byte-identical), transformation sentence tagged Measured/Estimate, SSIM, overlap, changes, evidence list tagged Measured/Estimate, an explicit explanation when the pair is only weakly related, per-file info with Show in Explorer and Copy path, and a details table. Keep A / Keep B / Keep both only mark the choice. Prev/next pair navigation covers every pair of the group.
Non-images: documents = side-by-side text diff (`TextCompare`), video/audio = two muted players with synchronised play/seek, sample frames and the `MediaInfoCompare` table, everything else (PDFs, archives) = property table with "open with its program". Image modes are never offered for non-images.

## 4. Performance (20,000 groups)
Measured on the i7-13645HX laptop, Debug build, synthetic store of 20,000 groups / 70,000 members (`ResultsScaleTests` builds it; set `DUPSCOUT_BUILD_PERF_DB=<folder>` and `DUPSCOUT_PERF_ALL_EXACT=1` to write it as `dupscout.db` for the app):
* all summaries loaded from SQLite in 170-270 ms; summarise + filter + sort in 6-28 ms; database path search over all groups 94 ms;
* the in-app probe (`DUPSCOUT_DATA=<folder> DUPSCOUT_QA_PERF=<log> DupScout.exe --page exact`) opens the list (20,000 rows in one list, 525 ms to first rows), then scrolls it in 600 steps of 0.8 pages while real thumbnails load: average 15.7 ms, p95 25.7 ms, worst 45 ms per step, longest UI stall 37 ms; working set 208 MB at start and after scrolling, 306 MB after thumbnails settled (managed heap 12 -> 19 MB, thumbnail cache bounded to 192 MB of decoded pixels, 20.8 MB used); a search or size filter re-lists 20,000 groups in about 0.4-0.5 s without blocking the UI.

## 5. Hooks
* `ResultsActions.MoveToReview(Window? owner, IReadOnlyList<SelectedFile> files, string label) : Task<MoveOutcome>` is the only call that changes files (today: Plan + ReviewDialog + Execute). `ResultsActions.Undo(long opId)`, `OpenExternally(path)`.
* `Navigation.OpenResults(key)` keys: `exact`, `modified`, `possible`, `documents`, `videos`, `audio`, `allfiles`, anything else = overview; old keys `images`, `review` still work.
* `CompareWindow(DuplicateGroup, GroupMember a, GroupMember b, Action<string? keepPath, string otherPath>? onDecision = null)`.
* QA switches: `--page <key> --group <id|first>`, `--compare <fileA> <fileB> --mode sbs|overlay|heatmap|regions|pixels|ssim|matches|alignment`.
