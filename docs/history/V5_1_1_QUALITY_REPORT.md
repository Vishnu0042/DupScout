# DupScout 5.1.1: audit and usability of the quality filter (blurry / too dark / over-exposed)

Scope: `PhotoQuality` (the measure), the Browse filter on the Photos page, decisions D32 and D33 in `TECHNICAL_DECISIONS.md`. Everything is a **filter to look at**: nothing is ever deleted, moved, hidden for good or acted on. All measurements below use generated pictures and public photographs only (Wikimedia Commons photographs from `sources\images\commons-mixed`, LFW faces, procedurally generated scenes and screenshots); no personal photo was read. Raw outputs: `docs/accuracy-reports/quality-5.1.1/`.

## 1. Result in one table

Labelled set of 6,522 pictures (section 2). "Labelled N" = built not to have the defect (a flag is a false positive), "labelled Y" = built to have it (not flagged = missed). Ambiguous pictures (label `-`) appear in section 4 but are never counted. Rates carry a 95 % interval from a **cluster bootstrap over the source pictures** (all variants of one photograph move together, so the effective sample is the number of sources, not of pictures: 265 sources in TUNE, 283 in TEST, of which 54 / 58 are the Commons photographs behind most variants).

| Flag | half | 5.1.0 false flags | now false flags | 5.1.0 missed | now missed |
|---|---|---|---|---|---|
| Blurry | TUNE | 21 of 1,701 = 1.2 % (0.7-1.8) | **4 of 1,701 = 0.2 % (0.0-0.5)** | 390 of 1,044 = 37.4 % (33.4-41.1) | **201 of 1,044 = 19.3 % (15.2-23.5)** |
| Blurry | TEST | 26 of 1,881 = 1.4 % (0.9-2.0) | **1 of 1,881 = 0.1 % (0.0-0.2)** | 389 of 1,116 = 34.9 % (30.6-38.8) | **186 of 1,116 = 16.7 % (12.4-20.9)** |
| Too dark | TUNE | 248 of 2,717 = 9.1 % (6.8-12.3) | **0 of 2,717** | 4 of 169 = 2.4 % (0.6-4.9) | **0 of 169** |
| Too dark | TEST | 244 of 2,953 = 8.3 % (6.8-10.7) | **0 of 2,953** | 9 of 179 = 5.0 % (1.7-9.0) | **0 of 179** |
| Over-exposed | TUNE | 120 of 2,793 = 4.3 % (3.0-6.0) | **26 of 2,793 = 0.9 % (0.3-1.7)** | 28 of 108 = 25.9 % (15.7-37.0) | 46 of 108 = 42.6 % (33.3-51.9) |
| Over-exposed | TEST | 154 of 3,033 = 5.1 % (3.5-6.8) | **21 of 3,033 = 0.7 % (0.4-1.1)** | 41 of 116 = 35.3 % (24.1-46.6) | 58 of 116 = 50.0 % (39.7-60.3) |

How to read the intervals: with 0 or 1 events the bootstrap interval is too narrow (use the rule of three: at most about 3 / number of sources, i.e. under 2 % for 158 sources). The 4 TUNE false blurry flags come from **two** source photographs (a portrait with a small sharp subject, a heron), so "4 of 1,701" is an effective 2 of 138. The Over-exposed misses come from 54 / 58 sources (two degradations, +120 and x3+40), which is why that interval is wide. Over-exposed: far fewer false flags, but half of the labelled washed-out / blown-out pictures are not listed (4.3). The blur threshold is unchanged from 5.1.0 (3.4).

**What is and is not true about TEST (corrected wording).** The exploration commands (`explore ...`, `sweep`) read only the TUNE half, by construction. `qualityaudit report` read **both** halves by default until this follow-up; it now defaults to TUNE and reads TEST only with `--split test` or `both`. In the first 5.1.1 round the report was run with `--split tune` while designing (outputs `report-v2-tune-*.txt` in the scratch folder) and the first both-halves run of the 5.1.1 algorithm came after the design stopped, but this cannot be verified from the repository: the algorithm, the tool and its results were committed together. The 5.1.0 algorithm was reported on both halves from the start (frozen, not tuned). The families "gratings" and "shallow depth of field, 5 %" were designed after a first look at TUNE results and **drove the kurtosis guard** of the noise correction; they are therefore design material, not an independent test of it. In the review follow-up (section 7) the order is verifiable: the new families were added, every design decision was made on TUNE, commit `0a7c64f` holds the algorithm and its TUNE outputs, and TEST was read once afterwards (`followup/fix-v2-test-final.txt`).

Reproduce: `DupScout.Accuracy qualityaudit gen`, then `extra` and `extra2`, then `report v1|v2 [--split tune|test|both]` (default tune), `sweep --split tune`, `explore [stats|noise|exposure|flat|rules]` (TUNE only). The set lives in `C:\dev\dupscout-v5\v511\quality\` (generated; about 0.8 GB of JPEG); `manifest.tsv` carries file, family, split, source and the three labels.

## 2. The labelled set and the split

* **Sources.** 112 Commons photographs (7 categories x 16: animals, architecture, indoor, landscape, macro, people, street; sharp by selection, resized to 1000 px long side) give about 46 variants each (blurs including sigma 12 / 20 / 30, motion 31 and 101 px, noise, JPEG, resolution, black and white, exposure changes, night, low-key, high-key, depth of field, a texture-rich crop); 200 LFW faces (250 px press photos; originals are information only); 40 procedural 3000 x 2000 scenes, each at 3000 / 1000 / 400 px sharp and blurred; 40 + 40 + 40 procedural fog / sky / white-wall pictures and 40 skies with soft clouds; 24 screenshots in each of 14 families (application window, chart, poster; light and dark; 1280 x 800, 1920 x 1080, phone 1080 x 2340; text drawn with OpenCV); 12 black frames; 40 sharp and 40 blurred gratings per orientation with noise; 40 homogeneous generated textures in 8 variants each (fine grain, crisp-edged blobs, soft); shallow-depth-of-field families.
* **Split.** TUNE / TEST decided by `SHA1(source id)[0] & 1` of the source picture, so every variant of one photograph lands in the same half. TUNE 3,126 pictures from 265 sources, TEST 3,396 from 283; 54 / 58 Commons photographs.
* **Why the counts differ between commands (reconciled).** The picture count of a command is the number of pictures it was told to read, not a sample size: `report` reads every family of the chosen half (TUNE 3,126 / TEST 3,396 now; 2,628 / 2,862 after the first extras, gratings and depth of field 5 %, which added 200 / 167 pictures to the 2,428 TUNE pictures of the first round); `sweep` reads only photographs (no fog / sky / wall, screenshots, black frames or LFW originals): 2,808 TUNE, of which 1,510 labelled N and 1,044 labelled Y are counted (ambiguous families are read but not counted); `explore` of the first round saw the 2,428 TUNE pictures that existed before gratings and depth-of-field 5 % were added (photographs only: 1,230 N / 588 Y), `explore stats` and `explore noise` read the current TUNE half without screenshots (and black frames). The error rates in the tables use the label counts, e.g. 1,701 N-labelled pictures for Blurry in TUNE.
* **Labels are by construction.** A picture gets the label of the degradation applied to it; nobody judged each picture. Blur is relative to the 1000 px picture: sigma 1.0 and below = sharp (N), 1.5 and 3.0 = ambiguous (`-`), 4.0, 6.0, 12, 20, 30, 5.0 + noise, 20 + noise, 31 and 101 px motion = blurry (Y); a 400 px copy is blurred by a relative sigma of 2 px. Exposure: x0.30, x0.18 and x0.25 grey = too dark (Y); +120 and x3+40 = over-exposed (Y); x0.50, x0.55 + noise, +60, fog and white wall are ambiguous (`-`); night, low-key, high-key, dark-mode and light screenshots are deliberate (N). Fine texture (grain sigma 1.5 / 3 / 5, crisp blobs sigma 3 / 5 / 8, texture-rich crops of the photographs) = sharp (N); soft texture (sigma 8 / 14) and skies with soft clouds are ambiguous (`-`). Shallow depth of field: only photographs whose "subject" really holds detail (laplacian energy >= 150 at 1000 px) are used.
* **What this cannot show.** Real defects (a real out-of-focus phone shot, real sensor noise at full resolution, real night photographs, real sand and gravel) have no ground truth here; generated textures are filtered noise, not photographs of gravel (the texture-rich Commons crops are the only real ones). Noise is added at 1000 px, which is much harsher after reduction to 256 px than the noise of a 12-megapixel photograph. With about 54 / 58 independent photographs per half the effective sample is small (see the intervals). Everything in this report is a statement about this set.

## 3. What was changed and why

### 3.1 Findings that drove it (5.1.0 on the same pictures, TUNE and TEST)
| Case | 5.1.0 | Cause |
|---|---|---|
| Added noise (sd 12, 24 on a blurred picture) | **0 %** flagged (blur5 + noise12: 0/0) | noise adds laplacian energy, so a blurred picture reads as sharp |
| Night photographs, low-key portraits, dark-mode screenshots | **100 % "too dark"** | wholesale rule: mean < 45 or > 65 % near-black |
| High-key pictures, light screenshots, white wall | **100 % "over-exposed"** | mean > 215 or > 55 % near-white |
| Clear sky (smooth gradient) | **100 % "blurry"** | no detail is not blur |
| Motion blur (31 px) | 7 % / 17 % flagged | isotropic measure: the crisp direction hides the smear |
| Moderate washed-out (+120) | 69 % / 59 % | mean rule |
| Resolution, JPEG 95 / 40 / 15, black and white, ordinary shallow depth of field | fine | unchanged by the change below |

### 3.2 Candidates compared (first round: the 2,428 TUNE pictures that existed then; photographs; AUC of blur detection, and recall at the threshold that gives 1 % false flags; files `explore-1.txt`, `explore-2.txt`)
| Measure of sharpness | AUC | missed at 1 % false flags | note |
|---|---|---|---|
| 5.1.0: laplacian variance relative to contrast | 0.959 | 26 % | noise-blind (blur+noise24 recall 0 %) |
| laplacian of a pre-smoothed picture (sigma 1) | 0.942 | 77 % | smoothing removes the signal too |
| median 3x3 first | 0.975 | 44 % | |
| 99.5th percentile of |laplacian| | 0.988 | 13 % | blur+noise24 only 19 % |
| tiles: 75th percentile / 90th / sharpest tile | 0.950 / 0.984 / 0.989 | 95 % / 15 % / 11 % | **subject-aware: see 3.5** |
| laplacian minus measured noise | 0.997 | 6 % | regular textures would be called noise (3.3) |
| 4 directions, minimum, noise-corrected | 0.999 | 2 % | flags one-direction pictures (gratings, stripes) |
| 4 directions, **mean of the two weakest**, noise-corrected (chosen) | 0.998 | 4 % | keeps half of the energy of a one-direction picture |

### 3.3 The measure (`PhotoQuality`, record layout version 3, analyzer version 3; first written in 5.1.1, corrected in the review follow-up, section 7)
* **Sharpness** = second-difference energy along 4 directions (0, 45, 90, 135 degrees) on the 256 px grey copy, relative to the picture's contrast (same normalisation and scale as 5.1.0, so the threshold 40 keeps its meaning), averaged over the two weakest directions, with the **sensor-noise part measured and subtracted**: noise variance = (median |response| / 0.6745)^2. The subtraction is allowed only when (a) the response looks Gaussian (kurtosis 2.4 to 4.5: regular textures such as gratings have a flat response and real photographs heavy tails), (b) the picture keeps at least 90 % of its contrast on a 64 px copy (a scene does; homogeneous texture such as sand, gravel or grain does not, and there the "noise" is the picture's detail) and (c) the amount is capped at a noise of 6 grey levels per pixel at 256 px. An Immerkaer-style noise estimate (immune to texture) was tried and under-estimated the noise after JPEG and resampling (blur5 + noise24: 2 % caught).
* **Plain** (never flagged Blurry, sorted last by sharpness) = laplacian energy on a 64 px copy below 10 **and** the standard deviation of that copy after the best-fit brightness ramp is removed below 5. Fog, clear sky, white wall: detail 0.9 to 1.8 and residual 0.8 to 3.4. A heavily defocused scene (sigma 30 at 1000 px) also has detail below 10 (median 6.0) but keeps its blobs: residual 17 to 42 on TUNE, so it is **not** plain and is flagged. The first 5.1.1 version used the detail test alone and wrongly treated sigma 20 and 30 as plain (13 % and 81 % of them were not flagged).
* **Too dark** = the 99.8th percentile of brightness is below 100 of 255: nothing in the picture is bright. Night scenes with lights, low-key portraits, dark-mode screenshots always have something bright.
* **Over-exposed** = median >= 200 and the 2nd percentile >= 130: bright, and even the darkest part is light grey. High-key photographs have real shadows.
* The earlier results (layouts 1 and 2) are not read: such a photo shows as "not measured yet" until the next analysis (analyzer version 3 recomputes them). A picture that cannot be decoded gets an empty "tried and failed" result once (as for every analyzer) and the catalog now calls it **cannot be measured** instead of "not measured yet" (section 5). Cost of the measure: 2.8 ms per picture single-threaded on the 256 px grey copy (shared machine); decoding the photograph is not part of that and unchanged.

### 3.4 Thresholds: kept (5.1.0 values), with the TUNE sweep
Blur threshold on the TUNE photographs (`followup/fix-sweep-tune-final.txt`; includes the gratings, heavy-blur, texture and shallow-depth-of-field families; 1,510 labelled N, 1,044 labelled Y):

| Blurry below | false flags (labelled sharp) | missed (labelled blurry) |
|---|---|---|
| 20 | 2 of 1,510 = 0.1 % | 34.7 % |
| 30 | 4 = 0.3 % | 25.6 % |
| **40 (kept)** | **4 = 0.3 %** | **19.3 %** |
| 60 | 7 = 0.5 % | 11.3 % |
| 80 | 10 = 0.7 % | 8.0 % |
| 100 | 16 = 1.1 % | 5.6 % |
| 150 | 35 = 2.3 % | 3.6 % |

Raising it would catch more mild blur (sigma 3 to 4 at 1000 px) at the price of false flags on sharp pictures; this is a review list, so the TUNE evidence does not justify giving up the conservative end. Exposure thresholds: a sweep of 8 values of the 99.8th percentile gave 0 false flags and 100 % recall everywhere between 80 and 120 (TUNE; 100 is the middle of the plateau). For Over-exposed no rule on shadows reached both low false flags and high recall (4.3), so the conservative one (2nd percentile >= 130, median >= 200; 0.9 % false flags on TUNE) was taken.

### 3.5 Evaluated and rejected
* **Tiles / "sharpest part" for subject-aware sharpness.** Added a per-tile measure and a second condition "not blurry when the sharpest 64 px tile reaches T2". On TUNE, T2 = 250 to 1,500 rescued **none** of the 5 false flags (4 shallow-depth-of-field pictures and one grating) at a cost of 0.1 to 0.4 points of recall; T2 = 150 rescued 2 of 5 at a cost of 1.6 points. The subjects are faces and fur: smooth at 256 px, their sharpest tiles score 98 to 206, in the range of blurred pictures. Removed again. The plain shallow-depth-of-field cases (subject 30 % and 12 % of the picture) are not flagged by the global measure anyway (0 % / 4 % TUNE, 0 % / 0 % TEST); the extreme case (subject 5 % of the picture) is flagged 13 % / 4 %.
* **Minimum over 4 directions** (motion recall 93 % instead of 26 % flagged) because it flags straight-line pictures (gratings, grids).
* **Higher threshold**, **mean < 45 dark rule with a highlight guard**, **share-of-pixels rules** for exposure: all worse on TUNE than the percentile rules above.
* **Screenshot / graphic detection** (exactly flat areas, dominant grey level share): the same share separates a white page from a blown-out photograph in neither direction; not done (4.4).

## 4. Results by family (flag rate, TUNE/TEST, 5.1.0 -> 5.1.1; label in brackets)

### 4.1 Blurry (flagged %, TUNE/TEST; 5.1.0 -> now)
| Family | label | n TUNE/TEST | flagged % |
|---|---|---|---|
| sharp photographs; sharp + noise sd 6 / 12 / 24; JPEG 95 / 40 / 15; sharp at 400 px; black and white; haze; low-key; high-key; night (+noise); dark / bright variants; sharp scenes at 3000 / 1000 / 400 px; **texture-rich crops of the photographs; fine grain sigma 1.5 / 3 / 5; crisp-edged blobs sigma 3 / 5 / 8**; sharp gratings and grids | N | 54/58 (scenes 16/24, grain and blobs 19/21, gratings 22/18) | 0/0 -> 0/0 (first 5.1.1 version: grain 84-89 / -, gratings 0-27 / 0-17) |
| blur sigma 1.5 (ambiguous) | - | 54/58 | 0/2 -> 0/2 |
| blur sigma 3 (ambiguous) | - | 54/58 | 35/38 -> 17/33 |
| blur sigma 4 | Y | 54/58 | 59/71 -> 56/62 |
| blur sigma 6 | Y | 54/58 | 94/95 -> 94/97 |
| **blur sigma 12 / 20 / 30 (heavy defocus)** | Y | 54/58 | 100/100 -> 100/100 each (first 5.1.1 version on TUNE: 98 / 87 / 19) |
| motion blur 31 px | Y | 54/58 | 7/17 -> 26/29 |
| **motion blur 101 px** | Y | 54/58 | 39/48 -> 61/78 |
| blur5 + noise sd 6 | Y | 54/58 | 22/22 -> **81/86** |
| blur5 + noise sd 12 | Y | 54/58 | 0/0 -> **96/95** |
| blur5 + noise sd 24 | Y | 54/58 | 0/0 -> **80/79** |
| **blur20 + noise sd 12** | Y | 54/58 | 0/0 -> 93/84 |
| blur5, JPEG 95 / 40 | Y | 54/58 | 87/84 -> 78/79 ; 70/79 -> 67/76 |
| blur at 400 px (relative sigma) | Y | 54/58 | 83/83 -> 78/79 |
| black and white blur5 | Y | 54/58 | 87/84 -> 80/79 |
| generated scenes blurred, 3000 / 1000 / 400 px | Y | 16/24 | 100/100 -> 100/100 |
| LFW faces blurred sigma 3 | Y | 98/102 | 100/100 -> 100/100 |
| LFW originals (250 px press photos, information only) | - | 98/102 | 22/25 -> 15/15 |
| clear sky (smooth gradient); fog; white wall | N | 17/23 each | 100/100 -> 0/0 (sky); 0/0 -> 0/0 |
| **sky with soft clouds** (as soft as a defocused picture) | - | 22/18 | 100/100 -> 100/100 |
| **soft texture sigma 8 / 14** (cloud-like, ambiguous) | - | 19/21 | 0/0 -> 100/100 ; 100/100 -> 100/100 |
| shallow depth of field, subject 30 % / 12 % / 5 % of the picture | N | 24/23 | 0/0 -> 0/0 ; 4/0 -> 4/0 ; 13/13 -> 13/4 |
| blurred gratings (horizontal / vertical / diagonal / grid) | Y | 22/18 each | 68/67 -> 64/56 ; 55/83 -> 59/67 ; 45/22 -> 55/56 ; 55/50 -> 73/78 |
| all 14 screenshot families, black frames | N | 10-14 each (frames 7/5) | 0/0 -> 0/0 |

Resolution: the same generated scene gives sharp / blurred verdicts identically at 3000, 1000 and 400 px, with the blurred number at least 8 times lower than the sharp one (unit test `The_same_scene_is_sharp_or_blurred_at_every_resolution`). Texture-rich crops, grain and blobs: 5.1.0 flagged none of them either; the first 5.1.1 version flagged 84-89 % of the Gaussian-looking grain (section 7).

### 4.2 Too dark
| Family | label | flagged % (TUNE/TEST) |
|---|---|---|
| 22 photograph families with normal exposure (sharp, blurred, noisy, JPEG, black and white ...) | N | 4/2 -> **0/0** |
| night photographs with lights; night + noise | N | 100/100 -> **0/0** ; 100/100 -> **0/0** |
| low-key portraits (bright subject, dark surround) | N | 100/98 -> **0/0** |
| dark-mode screenshots (1280, 1920, phone) | N | 100/100 -> **0/0** |
| x0.30 darkened | Y | 93/88 -> 100/100 |
| x0.18 darkened; black and white x0.25; black frames | Y | 100/100 -> 100/100 (bw: 100/97 -> 100/100) |
| x0.50 / x0.55 + noise (ambiguous) | - | 17/33 -> 4/10 ; 13/29 -> 2/2 |

### 4.3 Over-exposed
| Family | label | flagged % (TUNE/TEST) |
|---|---|---|
| high-key (white surround, real subject) | N | 100/100 -> **0/3** |
| light screenshots: application 1280 / chart 1280 / phone application / phone chart / 1920 chart | N | 100/100 -> 30/21 ; 100/100 -> 30/0 ; 100/100 -> 30/0 ; 100/100 -> 40/7 ; 100/100 -> 30/0 |
| light application screenshot at 1920 x 1080 | N | 100/100 -> **100/100** (not fixed, 4.4) |
| light poster (big flat shapes and one big word), 1280 | N | 60/79 -> 0/0 |
| +120 washed out | Y | 69/59 -> 81/66 |
| x3 + 40 blown (about 70 % of the picture clipped, the rest still mid grey) | Y | 80/71 -> **33/34** (recall lost: a picture 70 % white with a mid-grey remainder cannot be told from a high-key picture by the numbers) |
| +60 (ambiguous) | - | 2/9 -> 0/3 |
| white wall; fog (ambiguous) | - | 100/100 -> 100/100 ; 0/0 -> 29/26 |
| everything else (photographs with normal exposure, night, low-key, dark) | N | 0/0 -> 0/0 |

### 4.4 Known limits (documented, not hidden)
1. **White pages / light screenshots** can still be listed as Over-exposed: reduced to 256 px a page of text becomes light grey with no dark pixel (the 1920 x 1080 application screenshot: 100 %). The tooltip says "white pages can be". A rule that separates them from blown-out photographs does not exist in these numbers.
2. **Over-exposed misses half of the strongly clipped test pictures** (x3 + 40) in exchange for almost no false flags on high-key photographs; moderate wash-out (+120) is caught 81 % / 66 %.
3. **Motion blur** is flagged 26 % / 29 % at 31 px and 61 % / 78 % at 101 px (5.1.0: 7 / 17 and 39 / 48): half of the energy of a one-direction picture is kept on purpose so that crisp straight-line pictures are not flagged. A real camera shake that leaves the other direction sharp is mostly not flagged.
4. **Noise** is subtracted only up to 6 grey levels per pixel at 256 px and only for pictures that keep their contrast on a 64 px copy: noise sd 24 added at 1000 px is caught 80 % / 79 %, stronger noise is not. A scene so noisy that its coarse contrast is below 90 % of the total is judged without correction (no false flag, but a noisy blurred picture can pass).
5. **Soft textures and soft skies** (cloud-like texture sigma 8 and 14 at 1000 px, skies with soft clouds) are flagged: at 256 px they are as soft as a defocused picture and the numbers cannot tell the two apart (they are labelled ambiguous here). 5.1.0 flagged the sigma-8 texture 0 %.
6. **JPEG quality 40 and lower** weakens blur detection (blurred copies flagged 67 % / 76 % at quality 40; at quality 15 the numbers still rank far below sharp ones, unit test `At_very_low_JPEG_quality...`, but blocking can keep them above the flag).
7. A very small sharp subject (5 % of the picture) in front of a melted background is flagged 13 % / 4 %; faces and fur are smooth at 256 px (3.5).
8. Labels are by construction (section 2); real-photo ground truth, 12 MP noise, real sand / gravel / grass photographs, HEIC and RAW decoding were not part of this audit.

## 5. Usability (Photos > Browse), verified with the app's off-screen renderer

Screenshots (scratch data copy of qa6 and a generated mixed folder; light and dark; 1280 x 800 and 900 x 600): `docs/images/v511-quality-*.png`.

| Item | What it does now |
|---|---|
| Filter names and meaning | "Any quality", "Blurry (n)", "Too dark (n)", "Over-exposed (n)", plus "Marked fine (n)" and "Not measured yet (n)" when there are some. Every entry has a tooltip in plain words: what it means, what is **not** listed under it (plain sky or fog; night photos with lights; high-key photos with shadows), and that it is measured on this computer, not by AI, and changes nothing. |
| Count per category | Every count applies the other active filters (kind, folder, date, size, people, name); the chosen category never hides the others' numbers. The categories are disjoint, in this order: Marked fine, Cannot be measured, Not measured yet, then the flags; so a chip count always equals the list behind it (a byte-identical copy of a photo marked fine whose own measurement is missing is counted and listed under Marked fine only). |
| Note under the filters | Appears with a quality filter or sort: the meaning of the chosen flag and how many photos are not measured yet; on a short window (below 800 px page height) only the meaning, not the "how measured" sentence. |
| Badge on the tile | Small amber badge at the bottom of the thumbnail ("Blurry", "Blurry, Too dark", "Marked fine") with a tooltip that gives the numbers ("edge detail score 12, listed below 40 ...", "brightest spots reach only 60 of 255 ...") and the right-click hint. Shown only while a quality filter or a quality sort is on, so the normal grid stays clean. Screen-reader name carries the same text. |
| Sorting | "Blurriest first" (plain pictures such as sky and photos not measured yet last), "Darkest first", "Brightest first" (mean brightness); ties by path. |
| Not measured yet / cannot be measured | Explicit: "Sharpness and exposure have not been measured yet for these 108 photos. It needs no download and changes nothing." with a **Measure now** button (quality-only run: no model; progress in the existing strip) and, when only some photos are missing, "n of m photos are not measured yet". Photos analysed by 5.1.0 show this state once (their results are another measure and are recomputed). Pictures that cannot be decoded (damaged, unsupported) get one empty "tried and failed" result like every analyzer; the catalog calls them **Cannot be measured**, counts them as settled and lists them under their own filter entry, so "Measure now" does not stay on for them for ever and the note says "n photos could not be read". |
| Mark as fine | Right-click one or several flagged photos: "Mark as fine (stop listing it as blurry, dark or over-exposed)"; a "Marked fine" entry in the filter lists them and the same menu removes the mark. Persisted in table `photo_quality_fine` by content signature (size + quick hash, same rule as the face decisions, D23): follows the file when it is renamed or moved, applies to byte-identical copies, never to another picture; the measurement and the file are untouched; created on first use (no schema change). Cheap (one table, 3 methods), so it was done. |

QA aids added (no effect unless set): `DUPSCOUT_PHOTOS_INDEX=quality`, `DUPSCOUT_PHOTOS_QUALITY=<filter value>`, `DUPSCOUT_PHOTOS_SORT=Blurriest|Darkest|Brightest`, `DUPSCOUT_PHOTOS_MARKFINE=<n>`.

Not verified: tooltips and the right-click menu are code-reviewed and unit-tested for their text and logic, but the off-screen renderer cannot show them; high contrast, real DPI scaling.

## 6. Tests added
* `PhotoQualityAuditTests` (28 cases): resolution 400 / 1000 / 3000, JPEG 95 / 75 (and the ranking at 40 / 15), black and white, noise sd 6 / 12 / 24 on sharp and blurred, one-direction gratings and grids not blurry (smear lowers the number), shallow depth of field, fog / white wall / sky plain and never blurry (haze is not plain), **heavy defocus sigma 12 / 20 / 30 (with and without noise) flagged and not plain, a bare ramp still plain, homogeneous grain and crisp texture (6 kinds x 3 seeds) not blurry**, night + low-key + dark-mode not too dark, nothing-bright and black frame too dark, washed-out over-exposed and high-key not, layouts 1 and 2 refused, analyzer version 3, mark-fine persistence across sessions, identical copies, no inheritance, unmark, **an unreadable picture settles as "cannot be measured" and is not measured again**.
* `PhotoQualityUsabilityTests` (9): filter semantics with marks and unmeasured, counts per category with other filters, **every count equals its list, also for marked-and-unmeasured and unreadable photos**, sort by sharpness / darkness / brightness with plain and unmeasured last and path ties, filter menu entries, tile badge and tooltip numbers, note states, **unreadable photos do not keep "Measure now" on**, no jargon in any text.
* Existing `PhotoQualityTests` (6) and `PhotoQualityBrowseTests` (1) unchanged and passing.

Full suite on the 5.1.1-dev merge before this follow-up (shared machine): 816 tests, 811 passed, 2 failed, 3 skipped; the two failures were timing tests under load (`ScaleAndIndexTests.Match_20k_synthetic_images_is_fast_and_finds_planted_pairs`, `FfmpegRunnerTests.StdoutCap_TruncatesAndKillsProcess`) that pass alone. The follow-up ran the focused tests only (`PhotoQuality*`, `Ui`): see section 7.

## 7. Review follow-up (branch `v511-quality-fixes`)
An independent review found four problems; each is measured below. Design on TUNE only; TEST read once at the end for everything (`followup/fix-v2-test-final.txt`). Commit `0a7c64f` = algorithm + TUNE outputs, before TEST was read.

| # | Finding | Evidence on TUNE (first 5.1.1 version) | Fix | After, TUNE / TEST |
|---|---|---|---|---|
| 1 | "TEST read once" cannot be verified; sample counts differ between commands; small effective sample | single commit, `report` defaulted to both halves, explore 2,428 / report 2,628 / sweep 2,332 | wording corrected (section 1), counts reconciled (section 2), `report` defaults to TUNE, 95 % cluster-bootstrap intervals over source pictures printed | n/a |
| 2 | The "plain" gate (detail on a 64 px copy < 10) hides extremely defocused pictures, exactly what should be listed | sigma 12 / 20 / 30: flagged 98 / 87 / **19 %**; strong motion 61 %; blur20 + noise12 93 % | plain also needs the ramp-removed residual of the 64 px copy < 5 (fog / sky / wall 0.8-3.4, defocused scenes 17-42 between the 10th and 90th percentile); heavy blur and blur + noise reach 100 / 93 % | sigma 12 / 20 / 30: **100 / 100 / 100 %** and **100 / 100 / 100 %** (TEST; 1 of the 58 sigma-30 pictures is also flagged over-exposed, a different flag); fog, sky, wall 0 / 0 |
| 3 | Noise subtraction may call sharp Gaussian-looking fine texture blurry | generated grain sigma 1.5 / 3 / 5: flagged **84 / 84 / 89 %**; crisp blobs 0 %; texture-rich Commons crops 0 % | noise subtraction only for pictures that keep >= 90 % of their contrast on a 64 px copy (grain: 0.47-0.85; blur + noise: 10th percentile 0.96-0.97, lowest 0.87), cap 6 grey levels; with the cap alone (no gate) grain5 was still flagged 21 / 26 / 74 / 84 % at caps 2.5 / 3 / 4 / 6 (`followup/fix-noisecap-nogate.txt` vs `fix-noisecap-final.txt`) | grain, crisp blobs, crops **0 / 0 %**; blur5 + noise 6 / 12 / 24 flagged 81 / 96 / 80 % (TUNE; first version 81 / 96 / 83) and 86 / 95 / 79 % (TEST); sharp gratings now 0 / 0 (the gate also removed their false flags) |
| 4 | A marked-fine copy that is not measured was counted "not measured" but listed under "marked fine"; undecodable photos kept "Measure now" on for ever | code review | disjoint categories (Marked fine, Cannot be measured, Not measured yet, flags); empty "tried and failed" result read as `Unmeasurable`; Measure now and the note count it as settled | unit tests |

Overall (all families, labelled pictures):

| Flag | first 5.1.1 version, TUNE | now, TUNE | now, TEST |
|---|---|---|---|
| Blurry false flags | 54 of 1,701 = 3.2 % (1.9-4.6) | 4 of 1,701 = 0.2 % (0.0-0.5) | 1 of 1,881 = 0.1 % (0.0-0.2) |
| Blurry missed | 249 of 1,044 = 23.9 % (19.6-28.2) | 201 of 1,044 = 19.3 % (15.2-23.5) | 186 of 1,116 = 16.7 % (12.4-20.9) |
| Too dark, Over-exposed | unchanged (0 / 0 and 26 / 46) | unchanged | 0 / 0 and 21 / 58 |

The first 5.1.1 version was not run on TEST with the new families, so no before / after on TEST is claimed for them; the TEST result of the final version is not worse than TUNE (blur false flags 0.1 % against 0.2 %, missed 16.7 % against 19.3 %). The grating false flags of the first version (TUNE 5 / 0 / 0 / 0 %) were a by-product of the same over-subtraction.

Candidates measured for item 3 (TUNE, share flagged blurry; `followup/fix-noisecap-*.txt`): cap alone 2.0 / 2.5 / 3 / 4 / 6 / unlimited grey levels, no gate: blur5 + noise12 recall 11 / 61 / 93 / 94 / 96 / 96 %, blur5 + noise24 recall 0 / 0 / 0 / 6 / 81 / 83 %, grain5 false flags 0 / 21 / 26 / 74 / 84 / 89 %, grain3 0 / 0 / 0 / 0 / 16 / 84 %; with the 0.9 gate every cap gives 0 % false flags on all texture families and the same recall, so the larger cap (6) was taken: it recovers noise sd 24 at no cost on TUNE. Margin of the gate: grain5 sits at 0.84-0.85, the lowest blur + noise picture at 0.87: thin. A real texture with 0.90 or more coarse contrast and a Gaussian-looking fine response would still be corrected; none exists among the 54 / 58 texture-rich real crops.

Focused tests after the follow-up: `PhotoQuality*` (44 cases) pass; see the final message for the Ui run. The analyzer version is now 3 (layout 3), so every stored measurement is recomputed once.
