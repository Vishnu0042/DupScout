# DupScout 5.1: faces, photo identity, quality and burst safety

All numbers below were produced on this machine by the commands named next to them. Where something could not be measured it says so.

## 1. Difficult faces: a ground-truth test (`DupScout.Accuracy facedifficult`)
LFW has no group photos, profiles or tiny faces, so 5.0 could not say anything about them. 5.1 adds a **synthetic composite with exact ground truth**: 60 real LFW faces (TEST identities) are pasted at known sizes (24, 36, 48, 72, 110, 170 px face width) onto big real Commons landscapes (3600 x 2400, no faces in the background), 6 faces per canvas, 8 canvases per condition, then degraded. Recall = pasted faces found (IoU >= 0.4); false = boxes at score >= 0.80 on no pasted face; identity = the degraded face's template is closest to the clean template of the same person among the 6 on the canvas and its cosine is at least 0.36. This measures size and degradation robustness; it is **not** natural group-photo statistics (the paste has soft edges and uniform lighting).

Recall of 5.0 (decode 1200 px short side, detection <= 1600 px) versus the 5.1 default (decode 1800, detection <= 2700), by face width on a 3600-px-wide photo:

| condition | config | 24 px | 36 px | 48 px | 72 px | 110 px | 170 px | false/img | ms/img |
|---|---|---|---|---|---|---|---|---|---|
| clean | 5.0 | 0 % | 88 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 170 |
| clean | **5.1** | 88 % | 100 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 367 |
| blur (sigma 2) | 5.0 | 0 % | 50 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 143 |
| blur (sigma 2) | **5.1** | 63 % | 100 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 330 |
| half resolution | 5.0 | 0 % | 75 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 145 |
| half resolution | **5.1** | 88 % | 100 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 338 |
| dark (x0.35) | 5.0 | 0 % | 50 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 145 |
| dark (x0.35) | **5.1** | 63 % | 100 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 330 |
| JPEG q25 / noise | 5.0 | 0 % | 75-88 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 135-176 |
| JPEG q25 / noise | **5.1** | 100 % | 100 % | 100 % | 100 % | 100 % | 100 % | 0.0 | 319-364 |
| lower half hidden | 5.0 | 0 % | 0 % | 0 % | 38 % | 75 % | 100 % | 0.0 | 139 |
| lower half hidden | **5.1** | 0 % | 0 % | 50 % | 88 % | 100 % | 100 % | 0.0 | 333 |
| rotated 35 deg in the picture plane | 5.0 | 0 % | 13 % | 38 % | 38 % | 100 % | 100 % | 0.0 | 150 |
| rotated 35 deg in the picture plane | **5.1** | 25 % | 38 % | 63 % | 88 % | 100 % | 100 % | 0.0 | 331 |

Identity survival (same-person cosine >= 0.36 and best of the 6): 100 % under blur, half resolution, darkness, JPEG and noise for every face that gets a template (>= 28 px); **48-61 % when the head is rotated 35 degrees**, and 100 % when the lower half of the face is hidden (for the faces that are still found).
Other settings measured (`--configs`): decode 2400 + 1600 px tiles of full resolution ("tiled": 100 % at 24 px, but 1,040 ms per big photo and 0.3 false boxes per image) and decode 2400 with whole-picture detection at 3600 px ("wide2": same recall, 0 false, 500 ms). **Decision**: the default is the 1800 / 2700 setting (2.3 times the time of 5.0 on a 12-megapixel photo, 36-px faces 100 %, templates are only made from 28 px up anyway). Tiling stays available (`FaceEngine.Tiling`) but off, wide2 is the setting to take if tiny faces matter more than speed. Cost matters most for big phone photos: WhatsApp-sized pictures (1600 px) cost the same as before. Analyzer version raised to 2 so faces are re-found with the new size on the next analysis; names and corrections survive (matched by photo and face position).
What this does **not** show: profiles (no way to rotate heads in 3-D here), real occlusion by objects, glasses, children's faces, motion blur, and non-frontal faces, all unmeasured. Lower-half occlusion (masks) and strong in-plane rotation are real weaknesses of YuNet found by this test; no replacement was adopted (see section 5).

## 2. Clustering: a cluster-level guard was tested and rejected
Idea: when two groups are about to merge, require that a minimum share of the face pairs between them reach a similarity (so a strong sub-group cannot drag two look-alike people together). Tried on TUNE with the guard on face pairs (share 0.25-0.99, pair similarity 0.25-0.50, minimum group size 1-3): pair precision stayed 99.80-99.82 %, wrong pairs 18 -> 16 at best, recall fell from 95.2 % to 94.1 % at the strictest useful setting, and the mixed groups did not change. The mixed groups on TUNE are look-alikes whose pairs genuinely resemble each other, so pair-level evidence cannot separate them. **Not adopted** (code removed, result kept here). Relatives (the two Bush brothers on TEST) remain a documented limitation, handled by Split and review flags.
LFW numbers are unchanged by the 5.1 detector settings (the 250-px photos are never enlarged): a fresh TUNE run gives identical results (99.80 % precision, 95.2 % recall, 98.6 % accepted at 0.1 % false accepts); TEST was not read again.

## 3. Photo identity: decisions follow the photo (D23)
5.0 keyed corrections by file path, so renaming or moving a photo lost them. 5.1 stores a content signature (size + quick hash) with every decision and applies these rules:
* a decision follows its **path** only while the photo at that path still has the signature recorded with the decision; a different picture that now sits at that path does **not** inherit it;
* a decision whose path is gone follows the photo with the **identical** content signature elsewhere (renamed, moved), and the stored rows are re-keyed to the new path;
* **resized or re-encoded copies have another signature and never inherit a decision** (weak evidence; the copy is judged on its own);
* byte-identical copies share the decision (a deleted original loses nothing when its copy survives);
* decisions made by 5.0.0 have no signature, still work by path, and gain a signature the next time the faces are grouped; databases made by 5.0.0 get the two new columns on first use (tested with the exact 5.0.0 tables).
For grouping (not for decisions) the members of a **confirmed** duplicate group of the latest scan (resized, re-encoded, cropped copies proven by the geometric check) count as one photograph, so a stranger in a photo and in its resized copy does not become a "person"; unconfirmed groups are no evidence.
Tests: `PhotoIdentityTests` (7), all passing. Not covered: a copy that is also edited (cropped) never inherits; moving a file between drives changes nothing about the signature, so it works; two different photos with identical size and quick hash would be treated as the same (the quick hash samples the file; practically impossible for JPEGs, not proven).

## 4. Technical quality of photos (new): blurry, dark, over-exposed
`PhotoQuality` measures, once per photo and without any model, sharpness (variance of the Laplacian on a 256-px grey copy, divided by the picture's own contrast so a dark picture is not "blurry"), brightness, the shares of near-black and near-white pixels and contrast; stored in the feature cache (`photo-quality`), shown as measurements, never as opinions. Calibration with generated degradations of real photographs (`DupScout.Accuracy qualityeval`, thresholds Blurry < 40, Dark < 45 mean brightness or > 65 % near-black, Over-exposed > 215 mean or > 55 % near-white):

| 112 Commons photos | sharpness p5 / median / p95 | flagged blurry | dark | over-exposed |
|---|---|---|---|---|
| original | 314 / 1402 / 4211 | **0 %** | 3 % | 0 % |
| blur sigma 1.5 | 68 / 313 / 1055 | 1 % | 3 % | 0 % |
| blur sigma 3 | 12 / 59 / 239 | 37 % | 3 % | 0 % |
| blur sigma 5 | 4 / 15 / 70 | 86 % | 3 % | 0 % |
| darkened x0.30 | 339 / 1311 / 4211 | 0 % | **90 %** | 0 % |
| brightened +120 | 401 / 1715 / 4973 | 0 % | 0 % | 63 % |
LFW press photos (250 px, enlarged): originals 19 % flagged blurry (they are small and soft), sigma 3 100 %. The flag is conservative: no sharp natural photo of the test set is flagged, but a deliberately soft or minimalist photo can be, which is why the Photos page only lists such photos for the user to look at.

## 5. Model comparison (what was and was not done)
No replacement for YuNet/SFace was adopted. Reasons: the permissively licensed face models available offline are exactly these (OpenCV Model Zoo, MIT / Apache-2.0); the best-known alternatives (InsightFace/ArcFace/SCRFD weights) are non-commercial; candidates with unclear weight licences were not downloaded or evaluated; and 5.1 measures the existing pair against ground truth instead (sections 1-2). Weaknesses to carry into any future comparison: faces turned 35 degrees in the picture plane (identity survives in about half), lower-half occlusion, faces under 36 px. GPU acceleration of the face models was not pursued: 11-12 ms per LFW photo on the CPU is not the bottleneck.

## 6. Burst photographs and "taken at a different moment" (D24)
Check (`DupScout.Accuracy burstcheck`): 30 synthetic scenes x 4 burst frames (static camera, shake of a few pixels, a face-sized subject that moves between frames, fresh noise), plus an exact copy and a 60 % resized copy of each first frame as controls.

| | burst pairs claimed as copies | shown as possible | exact copies grouped | resized copies confirmed |
|---|---|---|---|---|
| 5.0 behaviour (no capture-time rule) | **165 of 180** | 16 | 30 / 30 | 30 / 30 |
| 5.1, files with EXIF capture times | **0 of 180** | 172 | 30 / 30 | 30 / 30 |
| 5.1, files without EXIF | 165 of 180 | 16 | 30 / 30 | 30 / 30 |

A static-camera burst in which only a small subject moved lines up almost perfectly (the geometric check reports 93-95 % of detailed blocks in agreement, versus 100 % for a resized copy), so the engine used to call such frames **confirmed edited copies**. 5.1 withdraws a duplicate claim when both pictures carry an EXIF capture time (DateTimeOriginal plus SubSecTimeOriginal) that differs by at least 1 s (20 ms when both have sub-seconds), and when two file names that contain "burst" differ only in digits; the pair stays visible as a look-alike with the reason ("taken at different times (EXIF ...): different photographs"). Copies, resizes and edits keep the capture time of the original, so nothing else changes: the duplicate engine on TUNE gives 0 false pairs and 94.1 % recall (1665/1770), identical to 4.0, and on TEST 0 false pairs, 95.4 % (1718/1800) versus 95.6 % in 3.1 (the TEST split was read once for the 5.x engine, before the capture-time rule; the photo3 files carry no EXIF so the rule cannot affect them).
**Remaining limitation**: files without capture times (WhatsApp images, screenshots, stripped files) that are near-identical apart from a moved subject can still be called edited copies; separating them from legitimate edits (a watermark box is also a local change) is not possible from pixels alone without losing the watermark recall the engine is built for. The decision view shows the agreement numbers; nothing is ever moved without the removal dialog.
