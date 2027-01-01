# DupScout 5.0: People (face recognition) report

Everything here was measured on this machine (i7-13645HX, 20 threads, CPU only: the face models run on the processor). Commands are named so a number can be reproduced.

## 1. What was wrong in 4.x
* The Photos "People" section found **face boxes only** (YuNet), never identified anyone, and had no way to group photos by person.
* **EXIF orientation was ignored.** WIC returns the stored pixels; a phone portrait (EXIF 6 or 8) reached the detectors lying on its side, so faces and people were missed or poorly found. This is probably the main reason the section "did not reliably find faces". Fixed for faces, objects (YOLOX) and the Photos thumbnails/box viewer (decisions D20).
* Detection ran at a 960 px long side and returned no landmarks; there was no template, no quality model, no clustering and no correction workflow.

## 2. What 5.0 does
Pipeline per photo (`FaceEngine`): decode (shortest side 1200 px) -> turn upright by EXIF -> YuNet 2023mar (CPU, score >= 0.70, up to 1600 px long side, five landmarks) -> align each face of at least 28 px on the standard five-point template -> **SFace** (OpenCV Model Zoo, MobileFaceNet trained with the SFace loss, 128-d, Apache-2.0) -> unit-length template. Per face we also keep a sharpness number, the face size in pixels and the landmarks, from which a quality grade is derived (Good / Weak / no template; head turn comes from the nose offset between the eyes).

Grouping (`FaceClustering`, `PeopleService`):
* **Average-linkage agglomerative clustering** of Good faces. Average linkage between unit vectors equals `dot(sumA, sumB) / (|A||B|)`, so no pairwise matrix is kept; candidate pairs come from a 40-nearest-neighbour graph (memory O(n k)). 20,000 faces cluster in 2.6 s, 147 MB (`facebench --n 20000`).
* **Adaptive threshold**: a merge needs average cosine >= 0.36 + 0.14 / min(group sizes). Two lone faces therefore need 0.50, a group of 7 or more needs about 0.38. Chosen on TUNE.
* **Hard constraints**: two faces of one photo are never the same person; two groups the user fixed as different people never merge; a face the user removed from a person never rejoins that person.
* **Weak faces** (small, blurred, turned away, detector score < 0.85) and faces the user removed from someone never start or drag a group. They only attach to a group whose average they match at cosine >= 0.46 *and* beat the second-best group by 0.06, otherwise they stay unsorted. Faces with detector score < 0.80 are not even listed as "not sorted yet" (statues, textures and crowd faces would bury the real ones).
* Only groups of **two or more photos** are shown as people; a lone face is "not sorted yet", never its own person. This avoids dozens of one-photo groups.
* A face that sits loosely in its group (average similarity to the others < 0.40) is flagged "check"; **suggestions** for unsorted faces (resembles person X, >= 0.40) are questions, never assignments.
* Stable ids: re-grouping gives the same person the same id (greedy maximum overlap), so names and the user's view persist.

User workflow (People page): gallery of people (cover face, photo count), open a person (all faces; "check" flags), rename (Enter), merge with another person, split selected faces to a new person, move faces to another person, "not this person" (never rejoins), "not a face" (excluded, reversible), confirm; "Not sorted yet" with suggestions; "To check" queue; hide a person; "Group again" after new photos. Naming a person or removing a face **confirms** the faces the user just looked at (pins them); the automatic grouping never overrides a pin. Corrections are keyed by photo path + face position, so they survive a re-analysis that numbers faces differently (tested).

## 3. Accuracy (LFW, `DupScout.Accuracy faceeval`)
Labeled Faces in the Wild (research use, kept outside the repository, not redistributed). People are split deterministically (FNV hash of the name) into **TUNE** and **TEST** with disjoint identities; every threshold was chosen on TUNE only. Each split: people with 5+ photos (15 photos max each) plus a quarter of the small identities as distractors (about 2,850 photos, about 880 people). All photos are single press photos, mostly frontal, 250 x 250: this is an *easy* benchmark for detection and a fair one for identity matching; it says little about group photos, children over the years, profiles or night shots.

| | TUNE | **TEST (held out)** |
|---|---|---|
| Photos with a face found | 2847/2847 | 2824/2824 |
| Same-person pairs accepted at 0.1 % false accepts | 98.6 % (threshold 0.362) | **99.0 %** (0.365) |
| ... at 0.01 % false accepts | 96.9 % | **97.6 %** |
| Mean cosine same / different person | 0.650 / 0.088 | 0.656 / 0.089 |
| Clustering: pair precision | 99.80 % (18 wrong pairs) | **98.14 %** (156 wrong pairs) |
| Clustering: pair recall | 95.2 % | **96.1 %** |
| Groups with 2+ photos / single leftovers | 362 / 552 | 356 / 573 |
| Weak faces attached / wrongly | 73 of 99 / 0 | 86 of 121 / 0 |
| Time per photo (8 threads, decode + detect + template) | 11 ms | 12 ms; peak memory 225 MB |

**The TEST false merges are a single group**: George W. Bush (13 photos) merged with Jeb Bush (12 photos), brothers: 13 x 12 = 156 wrong pairs. Without that group TEST precision is above 99.9 %. Other mixed groups seen on TUNE are near-lookalikes (two tennis players) and labelling noise (`Nan_Wang` / `Wang_Nan` is one person). **Close relatives and lookalikes will merge when both are well represented**; this is why the Split command and the "check" flags exist, and why DupScout never deletes or moves photos because of a person grouping.

Channel order of the SFace input (not documented in the model card) was settled by measurement on TUNE: RGB gives mean same-person cosine 0.650 / 97.8 -> 98.6 % accepted at 0.1 % FAR versus BGR 0.614 / 97.8 % (`--swaprb 0|1`).

TEST discipline, stated plainly: parameters were fixed from TUNE (link 0.36, penalty 0.14, attach 0.46) before any TEST number was seen. TEST was then read once for the table above; afterwards I printed the TEST groups twice to diagnose the one mixed group (one of those prints, by mistake, used link 0.34: 97.75 % precision, 97.2 % recall). No parameter was changed after seeing TEST output.

### Detection on non-face and real photos (`facescan`, 112 Wikimedia Commons photos, folder name = only ground truth)
Animals, landscape and macro (48 photos): 0 faces. Architecture 16 photos: 6 with a detection >= 0.70 (4 at >= 0.85; statues and carvings: still counted as faces by a detector, which is why low-score faces are not listed and "not a face" exists). Indoor 5/16, street 3/16 (people may really be in these). People folder: 381 detections >= 0.70 in 11 of 16 photos but only 31 big enough for a template and 3 of Good quality: the rest are small crowd faces, deliberately not used for identity. **Not measured**: detector recall on group photos, small, profile or occluded faces (no labelled boxes available offline). Treat detection of such faces as a best guess.

## 4. Privacy and storage
* Everything runs on this computer; the only network code is `ModelDownloader` (unchanged, test-pinned) and only when you press Install. Nothing about a face is ever sent anywhere.
* Stored per face: box (4 numbers), detector score, five landmarks, size in pixels, sharpness and the 128-number template, in the `features` table (`photo-people`), **encrypted with Windows DPAPI for the current user** (a copy of the database is unreadable on another account or computer; unreadable data is treated as "not analysed", never guessed). Groups, assignments and your corrections live in three small tables (`people`, `face_links`, `face_rejects`) keyed by photo path; they hold no template. A name exists only if you typed it.
* Face pictures on the People page are cut from your photos in memory and cached for the session; **nothing is written to disk**.
* "Erase all face and people data" deletes templates, boxes, groups, assignments, rejections and labels; albums are kept. Removing the SFace model does the same for templates and groups.
* Limits to be aware of: DPAPI protects against another user or a copied file, not against malware running as you. Face models can be less accurate across age, skin tone, pose and image quality; DupScout reports measured numbers only on the data named above.

## 5. Not done / open
* No GPU path for the face models (OpenCV runs them on the CPU; about 11 ms per photo anyway).
* Detector recall on groups, profiles and tiny faces is unmeasured; very large libraries (100,000 photos) are not measured end to end (clustering scales as shown; analysis is about 12 ms per photo per 8 threads, resumable).
* Re-grouping runs the whole library each time (seconds for 20,000 faces); incremental clustering was judged unnecessary at this speed.
* Children growing up and cross-age matching are not specifically handled.
