# DupScout 5.1.1: large-library validation (100,000 pictures), memory and database growth

Appends to [V5_1_SCALE_REPORT.md](V5_1_SCALE_REPORT.md) (its facts stand; its section 6 "not run" is what this report closes or narrows). Same machine (Intel i7-13645HX, 20 logical cores, 15.7 GB RAM, one NVMe SSD, Windows 11), same SYNTHETIC library generator (`scalegen`, seed 51), same tools (`scalebench`, now with `memprofile`, `memstruct`, `dbstat`, `repage`), production code, an isolated scratch data folder, Balanced mode, CPU only, one heavy process at a time.
Everything marked **measured** was measured; **ESTIMATED** is arithmetic from measured parts and says so. Raw logs: `C:\dev\dupscout-v5\v511\scale\logs` (not in the repository). Branch `v511-scale`, built on `v5.1.1-dev`.

**The machine matters for this report.** 15.7 GB of RAM, but Windows (memory compression, Defender, browsers, the other agents' tools) left only **4.4-6.3 GB available** even when nothing else of mine ran, and the benchmark's watchdog (kept as it was: stop at less than 2 GB available) therefore allows a benchmark process about 2.4-4.3 GB. Every run below records the available RAM and total CPU load seen at its start (`chain.log`). Timings are only comparable between runs with the same recorded CPU load.

## 1. Results at a glance
| Question | Answer (measured unless marked) |
|---|---|
| Can a 100,000-picture library be scanned? | **Yes, completely** (99,500 files, 86,495 matched pictures, 1,954,049 candidate pairs, 11,427 exact and 14,127 similar groups), in two process runs because the free-RAM watchdog stopped the first one at 59.6 % of the verification (other programs on this machine); the second run resumed from the saved verdicts. About **88 minutes** for one uninterrupted run (ESTIMATED from the pieces; verification 2.55-2.58 ms per pair). |
| Memory at 100,000 pictures | peak **3.3 GB private** (working set 2.97 GB) with the 5.1.1 code; extrapolated in 5.1: about 6 GB. Live data before the first candidate: **1.23 GB** (5.1.0 layouts: about 2.2 GB, ESTIMATED). |
| Where did the 52-60 KB per picture go? | not a leak: 25.7 KB live per picture in 5.1.0 (blobs held twice, 8-byte LSH entries) + about 0.4 KB per candidate pair (22.6 pairs per picture at 100,000) + garbage on the large object heap. Live now 14.2 KB per picture. |
| Database at 100,000 pictures | **996 MB** (+32 MB WAL) with 2 KB pages: features 533 MB, verdicts 396 MB. With 4 KB pages the feature table alone would be about 740 MB (ESTIMATED from 8.47 KB per row measured at 10,000). |
| Changes | blobs read on demand (-5.5 KB per picture live), 4-byte LSH entries (-6.1 KB), memory governor for scans of 20,000+ pictures, 2 KB pages for new databases (features -26 %, file -20 % at 10,000), verdict cap scaled with the library. |
| Decisions / pin | **bit-identical** (identical candidate counts, geometry statistics and group hashes on a warm rescan with the 5.1.0 and the 5.1.1 build; `photo3eval --split tune` unchanged). **The verifier source pin did not change; `VerdictVersion` stays 3**; no file of the pin list was edited. |

## 2. The 100,000-picture scan
Library: `scalegen --count 100000` (99,500 files, 5,157 MB, 126 s to generate; 86,495 pictures reach the matcher after exact copies, flat and unreadable files).

### 2.1 What happened (four attempts, honestly)
| # | Build | Start (available RAM, total CPU) | Outcome |
|---|---|---|---|
| A | 5.1.1 code without the memory governor, default GC | 13:05, 5.1 GB, 7 % | **Stopped by the 2 GB watchdog at 13:13**, 8 minutes in, in the candidate stage (private 2.6 GB, working set 2.4 GB, available RAM 1,863 MB). Candidate pairs: not reached. |
| B | + memory governor, `GCConserveMemory=7` | 13:23, 3.1 GB, 16 % | Candidate stage finished (1,954,154 candidate pairs, 184 s under load), **stopped by the watchdog at 13:35** at the start of the verification (private 3.1 GB, available 1,987 MB). |
| C | + packed LSH, `GCConserveMemory=7` | 13:49, 6.3 GB, 4 % | Reading 105 s, candidates 66 s (1,954,049 pairs), verification ran 49 minutes (**1,164,844 of 1,954,049 pairs = 59.6 %**, private 2.5-3.0 GB, working set 1.1-2.7 GB), **stopped by the watchdog at 14:41** (available RAM 1,971 MB: other programs on the machine grew by about 1.5 GB; my process was at 2.7 GB). For about 3 minutes (14:05-14:09) a second benchmark from an earlier queued chain ran by mistake on the same folder; it was killed, and I did not use any number from it. The sampler shows no step in my process's memory in that interval. |
| D | same build, `GCConserveMemory=9`, **resumed on the same data folder** (new process) | 14:42, 5.0 GB, 11 % | **Completed.** The 1,164,844 saved verdicts were reused, 789,205 verified. |

The interruption is itself a test of the 5.1 restart design at 100,000 pictures: nothing was lost or redone except the candidate search (85 s), the verdicts were reused, and the final groups come from one complete verification of all 1,954,049 pairs (1,164,844 + 789,205).

### 2.2 The completed scan (attempt D; per-phase numbers are those of the resumed run, CPU and memory are for that process)
| Measure | Value |
|---|---|
| Files / pictures matched / candidate pairs | 99,500 / 86,495 / **1,954,049** (22.6 per picture: 77,102 hash, 1,876,947 wide: 336,932 LSH, 748,261 wide hash, 791,754 wide crop-window) |
| Groups | 11,427 exact, 14,127 similar (132,114 pairs proved by geometry, 100,808 pairs with no usable ORB features: pixel verdict stands) |
| Resumed run, wall | **2,136.5 s** (finding files 5 s, fingerprints 3 s, reading 0.3 s (all features saved), candidate pairs 84.7 s, verification of the 789,205 missing pairs **2,039.4 s = 2.58 ms per pair**, saving 2.6 s) |
| Resumed run, peak working set / private / managed heap (GC committed) | **2,965 MB / 3,301 MB** / 2,538 (2,779) MB. The 60-second external sampler: peak private 2,951 MB, minimum available RAM 2,434 MB |
| Whole scan, all attempts C + D, the pieces added up | enumerate + reading 110 s + candidates 66 s + verification 49 min (C) + 34 min (D) = **about 88 minutes ESTIMATED for one uninterrupted run** (1,954,049 pairs x 2.55 ms = 83 min of verification) |
| CPU (all 20 logical cores) | 84 % (D); 96-100 % during verification in C |
| Disk traffic of D | read 87.7 GB (the verification re-decodes pictures), written 4.5 GB |
| Database after the scan | **996 MB + 32 MB WAL** at 2 KB pages (features 533 MB, verdicts 360 + 36 MB, group members 27 MB, files 21 MB + indexes 13 MB); 1,954,049 verdict rows kept (the cap, section 4.4) |
| Thumbnails (`ImageTools.LoadScaled` 256 px, 8 threads, 2,000 sampled) | 3,774 / s (1,986 decoded, 14 corrupt test files) |
| Memory after the scan (compacting GC) | managed 19 MB, private 506 MB, handles 746, threads 32: nothing retained |

What this says about the earlier numbers: 5.1 extrapolated **about 6 GB private, 65-73 minutes, 1.55 million candidates**. Measured with the 5.1.1 code: **3.3 GB peak private (-45 %), about 88 minutes (+20-35 %), 1.95 million candidates (+26 %)**. The candidate count per picture kept rising (4.0, 8.0, 11.0, 17.2, 17.9 at 1,000-50,000, **22.6** at 100,000) and drives the time (2.5-2.6 ms of wall time per candidate pair held at every size).
The 5.1.0 code itself was **not** run at 100,000 pictures: the 5.1.1 build without the governor and with the 8-byte LSH entries was already stopped in the candidate stage (A), so the 5.1.0 code would have been too. Its peak is not known; from the measured structure sizes (section 3.2) the live set alone was about 2.2 GB before the first candidate (ESTIMATED), against 1.23 GB now.

### 2.3 Staged runs and the 100,000-picture warm rescan, People page and faces
**Faces, People and queries at 100,000 photos** (same data folder, final build, `GCConserveMemory=9`, own process, available RAM 5.0 GB, total CPU 4 % at the start, nothing else of mine running):
| Phase | Wall | Peak WS / private (managed) | DB after | Result |
|---|---|---|---|---|
| faces (cold) | **1,468 s (63.2 photos/s)** | 1,382 / 1,554 MB (managed 190 MB) | 1,185 MB | 92,803 photos analysed, 4,736 from cache, 0 failed; 5.1 measured 1,400 s (69.7/s) and 2,672 / 2,780 MB on a calmer machine |
| people rebuild (`Rebuild`) | **70.9 s** | 716 / 796 MB (managed 515 MB) | 1,202 MB | 124,812 faces (106,059 with a template), 13,790 people, 30,793 unsorted, 21 to check (5.1: 70.3 s, 124,817 faces, 9,209 people: the people count differs because this run also holds the 5.1.1 merge; not isolated) |
| queries | 34.5 s for all | 557 / 613 MB | | see below |
| faces (warm, nothing to do) | **2.6 s** | 487 / 541 MB | | 98,500 photos from the cache |
Query latency, first call / warm median (ms): People() cold snapshot **3,850** (5.1: 3,218); People() 44 / 51; FacesOf 12.5 / 8.3; Unsorted 17 / 16; **Suggestions 1,098 / 6.7** (5.1: 278 / 4.2); ReviewQueue 8.5 / 7.9; FacesInPhoto 8.4 / 8.2; Photos.Catalog **3,371** / 512; Photos.Stats 290 / 288; ListImages 269 / 267; Photos.FaceData 3,111 / 6.1; Photos.PhotosWithFaces 3,596 / 3,604; ListPeopleRows 5.5 / 4.8; LoadFaceLinks 89 / 116.
**Flag for the owner of `PeopleService` (v5.1.1-dev merge):** the first `Suggestions()` call is about 4x slower than in the 5.1 measurement (1,098 against 278 ms), the cold People() and Catalog calls 15-20 % slower, and the people count differs (13,790 against 9,209). I did not investigate (asked to wrap up); the 5.1 numbers were taken on the 5.1.0 tree.
**Warm rescan of the 100,000-picture library: not run** (section 6). The warm rescans measured: 10,000 files, final build against 5.1.0 build on identical database copies (all 95,633 verdicts reused): 6.2 s against 7.2 s, **peak private 570 MB against 749 MB (-24 %)**, identical candidate counts, geometry statistics and group hashes (see 3.6).

## 3. Where the 52-60 KB per picture go (memory investigation)
### 3.1 Method
* `scalebench --phases memstruct`: loads the saved index of a library exactly as the matcher does and takes the **live** managed size (full blocking collections) after each structure is built: file records, raw feature blobs, parsed features, Hamming indexes, ORB LSH tables, per-thread scratch. Measured at 10,000 pictures with the 5.1.0 code (`bin-base2`) and at 100,000 pictures with the new code.
* `scalebench --phases memprofile`: the real scan with forced-GC snapshots of the live set at every step change and every 10 % of verification.
* `scalebench` meter: peak working set / private bytes / managed heap (sampled every 500 ms) and an external 60-second sampler of the process (`sample.ps1`).
* The 5.1 report's 52-60 KB per picture is the slope of the **peak** private bytes between 10,000 and 50,000 pictures. A peak contains garbage and GC slack, not only live data.

### 3.2 What is live (measured, 5.1.0 code, 8,693 pictures with features, 10,000-file library)
| Structure | Live MB | KB per picture |
|---|---|---|
| file records (`ListImages`) | 4.5 | 0.53 |
| raw feature blobs `Dictionary<long, byte[]>` (5.36 KB payload each) | 46.8 | 5.52 |
| parsed `ImageFeatures` (hashes, 41 + 41 window hashes, 100 + 50 ORB descriptors) | 48.3 | 5.69 |
| Hamming indexes (pHash and 41 windows per picture, 356,000 windows) | 12.4 | 1.46 |
| ORB LSH: 16 tables x (2^20 buckets x 4 B = 64 MB fixed) + 1,600 entries per picture x 8 B | 167.9 | 19.8 (12.0 variable + 64 MB fixed) |
| per-thread LSH scratch (19 threads) | 1.3 | 0.15 |
| **live before the first candidate** | **282** | **33.2** (25.7 without the fixed 64 MB) |

At 100,000 pictures (86,495 with features; **measured, final code**): 1,700 MB live **including** the raw blobs (465 MB) and item list (6 MB) that the new scan no longer keeps = **1,229 MB** (14.2 KB per picture): LSH 581 MB, parsed features 477 MB, window index 109 MB, file records 46 MB, ids and scratch 14 MB. With the 5.1.0 layouts the same library would hold about **2,193 MB** (ESTIMATED: -581 + 1,074 MB for the LSH tables): -44 %.
Candidates then add (measured at 100,000: 86,495 pictures, **1,954,154 candidate pairs** = 22.6 per picture, 183 s): the candidate list (48 bytes per `Cand`, built by doubling, sorted, copied into `uniq`), the per-pair result arrays (`ver` 56 B + `geoRes` 80 B per pair = 266 MB at 1.95 million pairs), the verdict-lookup dictionary (`wanted`, about 150 bytes per pair, garbage after the lookup), and per-thread ORB caches (19 threads x 24 pictures, about 1 MB each).

### 3.3 Verdict
The slope is **not one leak**: it is (a) live data that grows with the library (25.7 KB per picture before 5.1.1: feature blobs held twice, once raw and once parsed; 8 bytes per LSH entry), (b) per-candidate structures that grow faster than the library because the number of candidates per picture grows (4.0, 8.0, 11.0, 17.2, 17.9, 22.6 per picture at 1k...100k pictures), about 0.4 KB per pair, and (c) garbage the GC does not collect early: lists that grow by doubling leave their old arrays on the large object heap, which a default GC leaves alone until its (very large) budget is reached. At 100,000 pictures the version without (c)'s fix reached **2.6 GB private in the candidate stage and was stopped by the watchdog** (section 2).
Nothing is retained after the scan: the process returns to the live size of the next phase (5.1 report 3.6; `GC committed` is free regions).

### 3.4 What was changed (all outside the version-pinned verifier, decisions bit-identical)
1. **Image feature blobs are read when the matcher asks for them and are not kept** (`FeatureItem.Data` is virtual; `ScanEngine` hands the image matcher items that read the blob from the index by primary key; the matcher parses each blob exactly once, which a test pins). -5.5 KB per picture live (-465 MB at 100,000). Cost: one indexed read per picture (about 0.1 ms).
2. **ORB LSH entries 8 -> 4 bytes** (`OrbLsh`): the bucket is the top 20 bits of `key x 2654435761` (an odd multiplier, a bijection on 32 bits), so keeping the other 12 bits is exactly as good as keeping the 28-bit key; the image index (< 2^20) and these 12 bits share one `uint`. The LSH tables at 100,000 pictures (measured with `memstruct`): **581 MB** now (6.9 KB per picture), 837 MB with the intermediate 6-byte layout, about 1,074 MB with the 5.1.0 8-byte layout (ESTIMATED from the measured 12.2 KB per picture at 10,000 pictures): -493 MB. Libraries of 2^20 pictures and more use a two-array layout with the same semantics. Tests compare votes against a copy of the 5.1.0 implementation on 2,000 signatures with many shared buckets (both layouts).
3. **Memory governor** (`ScanEngine.MemoryGovernor`, scans with at least 20,000 matched pictures only): a blocking, compacting collection at each step change, every 10 % of the candidate search and once at 2 % and then every 20 % of the verification. 1-3 s each on a multi-GB heap, 10-12 per scan. It touches no data. Measured effect at 100,000 pictures: without it (attempt A) the process was at 2.4-2.6 GB private while the candidates were still being collected, and the watchdog stopped it; with it (B, C, D) the candidate stage ended at 1.9-2.1 GB private and the whole scan stayed at 2.5-3.3 GB. The data that is live at the start of the candidate stage is 1.23 GB (section 3.2), so the governor is what keeps the peak close to it.
4. Not changed, with reasons: `Cand` compaction (48 -> 12 bytes), in-worker result building (drops `ver` / `geoRes`, 266 MB at 100,000), the verdict-lookup dictionary, `FeatCache` 24 -> 6 pictures per thread (-0.3 GB native) all live in `ImageAnalyzer.cs`, whose source is pinned by `PairVerdictCacheTests`: any edit means `VerdictVersion` 3 -> 4, which throws away every user's cached verdicts (21 minutes of re-verification for an 18,000-photo library, hours at 100,000) for a saving that matters only above about 50,000 pictures. Sized proposal: together about 0.9 GB at 100,000 pictures (ESTIMATED).

### 3.5 GC settings (10,000-picture scan, same data, new code unless stated)
| Setting | Wall | CPU (all cores) | Peak WS / private | Peak managed (GC committed) | Background load at start |
|---|---|---|---|---|---|
| 5.1.0 code, default | 325.5 s | 71 % | 1,097 / 1,196 MB | 732 (867) | cpu 24 %, 5.2 GB free |
| new code, default | 663.9 s (loaded: CPU 32 % of the machine was mine, other tools ran) | 32 % | 873 / 1,010 MB | 605 (689) | cpu 23 %, 4.6 GB free |
| new code, `DOTNET_gcConcurrent=0` | 320.6 s | 69 % | 930 / 1,032 MB | n/a | cpu 25 %, 5.4 GB free |
| new code, `DOTNET_GCConserveMemory=7` | 308.8 s | 72 % | 816 / 918 MB | n/a | cpu 12 %, 6.7 GB free |
Conserve-memory 7 is the lowest peak (-24 % private against 5.1.0) at no time cost; non-concurrent GC changes little and would make UI pauses longer, so it is not recommended. `System.GC.ConserveMemory` is a runtimeconfig option; it was **not** switched on in the app (the evidence is one run per setting on a shared machine). Used with the 100,000 scan below.

### 3.6 Proof that decisions are unchanged
* **Warm rescan of the same 10,000-file database** (95,633 verdicts, file ids fixed) with the 5.1.0 build and the final build: candidates 95,633 (hash std 2,699, LSH 47,620, wide hash 25,304, crop-window 20,010), geometry runs 92,121, geometry verified 1,687, no-feature fallbacks 2,494, verdicts reused 95,633 of 95,633, groups hash `23BAE54446B8`, **with numbers (scores, relations, suggested keepers) `36673ADF2EE9`: identical in both builds.** This isolates candidate generation (lazy blobs + packed LSH) from the verifier, which was not touched.
* `photo3eval --split tune` (the TUNE split; TEST not run): output of the final build equals the 5.1.0 output line for line apart from timings (129 confirmed groups, 0 false pairs, recall 94.1 %, same per-transform table).
* `PairVerdictCacheTests` source pin: **unchanged**. The only file of `Analysis/Images` that differs from 5.1.0 is `OrbLsh.cs`, which is not on the pin list; `ImageAnalyzer.cs`, `GeometricVerifier.cs`, `ImageVerifier.cs`, `WicDecoder.cs`, `ImageHashing.cs`, `CaptureTime.cs`, `JpegInfo.cs` are byte-identical. `VerdictVersion` stays **3**. Test run on the merged tree (`Images`, `Engine`, `ScaleTests`, `Safety` filters): 302 passed, 0 failed, 1 skipped; the full suite was not run.
* Cold scans of the same 10,000 files differ by 21 candidate pairs between runs of any build (95,633 / 95,654 / 95,656 in this and the 5.1 report): file ids come from parallel enumeration, a known property (5.1 report 3.5), not a result of these changes.

## 4. Where the database grows (537 MB at 50,000 pictures)
### 4.1 Method
This SQLite build has no `dbstat` table, so `scalebench --phases dbstat` walks every b-tree page by page (interior / leaf / overflow chains, after a full WAL checkpoint) and reports size per table and index; it also compresses a sample of 2,000 feature blobs. `--phases repage` copies a scratch database for each page size (VACUUM) and times what the scan does with it.

### 4.2 Where the bytes are (measured)
| 10,000-file library, 5.1.0 code, 4 KB pages, after a cold scan | MB | share | per row on disk | payload per row |
|---|---|---|---|---|
| `features` (image rows: 8,804, 5,494 B of blob each) | 71.1 | 75 % | **8,468 B** (9,604 B per leaf cell counted; interior index cells also hold rows) | 5,494 B |
| `pair_verdicts` (95,633 rows) + `pair_verdicts_b` | 17.1 + 1.6 | 20 % | 187 + 17 B | 159 B (blob 70 B, two stamps incl. 32 B of quick-hash text, engine, times) |
| `files` + 4 indexes | 2.0 + 1.3 | 3.5 % | 210 B + indexes | 175 B |
| total file | 94.7 | | | |

At 50,000 pictures (5.1 report, 537 MB) the same shares give about 400 MB of feature blobs and 140-165 MB of verdicts (772,781 rows at 187 + 17 B); at 100,000 pictures (measured partial database, 87,600 feature rows and 75,782 verdicts when the scan was stopped) the feature table is 523 MB = **6,259 B per picture on disk with 2 KB pages**.
**Why the blob costs 8.5 KB for 5.5 KB of data:** a row of 5.5 KB does not fit a 4 KB page. SQLite keeps 489 bytes in the row and chains the rest through two overflow pages; the second holds only 0.5 KB of its 4 KB. 17,004 overflow pages for 7,760 rows (2.2 per row) in the measurement above.

### 4.3 What was tried
| Idea | Result | Done? |
|---|---|---|
| Compress the feature blob (Deflate, Brotli) | **98.9 % and 99.8 %** of the original (2,000 blobs): 150 ORB descriptors are random bits, the hashes are 15 % of the blob | no |
| Other page sizes (10,000-file database, VACUUM per size) | 512 B: 108.3 MB (verdict table 51.9 MB, slow); 1 KB: 74.5 MB; **2 KB: 73.7 MB, features 6,229 B per row**; 4 KB (5.1.0): 91.9 MB; 8 KB: 95.9 MB. Time for reading all 8,804 blobs 102 ms (2 KB) against 103 ms (4 KB); 8,000 point reads 1.45 s against 1.07 s (0.18 against 0.13 ms each); 5,000 inserts 518 against 445 ms | **yes, for new databases** |
| Cache only verdicts of "non-trivially rejected" pairs | 94-95 % of the candidates go to the geometry (728,436 of 772,781 at 50,000; 92,121 of 95,633 at 10,000); the cheap pixel-only ones that could be skipped are the other 5 % (and cost milliseconds to redo). A skip rule would save little and lose warm-rescan speed | no |
| Hash the two file stamps (about 40 B per verdict row, about 20 % of the verdict table, 6-8 % of the file) | needs schema v6 and a migration of every verdict | no (proposal) |
| Drop `features_kind`, `files_*` indexes | they are 1-3 MB at 100,000 pictures and buy the 5.1 query speed-ups | no |

### 4.4 What changed
**A new database is created with 2 KB pages** (`Database.NewDatabasePageSize`; the file is created with `PRAGMA page_size=2048` before the first table). Measured: feature table 8,468 -> 6,229 B per picture (-26 %); whole 10,000-file database 91.9 -> 73.7 MB (-20 %); the 50,000-picture database of 5.1 (537 MB) would be about 430 MB (ESTIMATED from the same ratios). Existing databases keep their page size (changing it takes a VACUUM of the whole file, which can need as much free disk as the database); the index is a cache, so "Clear index" followed by a rescan on 5.1.1 also gets the smaller layout. Tests: a new database has 2 KB pages and WAL, an old 4 KB database opens unchanged, feature blobs round-trip in both, and the 2 KB file is more than 15 % smaller for 600 blobs.
**The verdict cache cap grows with the library** (`ScaledVerdictCap`): the analyzer keeps at most 1,000,000 verdicts (a constant inside the pinned file), but the 100,000-file library nominates **1,954,154** candidate pairs (measured). Left alone, the first completed scan would evict 0.95 million verdicts and every warm rescan would verify them again (ESTIMATED 40 minutes at 2.5 ms). The cap is now `max(1,000,000, 25 x matched pictures)`, which changes nothing below 40,000 pictures; it costs about 210 bytes of database per remembered verdict. Test: the wrapper raises the cap for large libraries and never lowers it.

## 5. Measured against extrapolated, with the fit
Fitted on the five MEASURED 5.1.0-code scans of the 5.1 report (1,000-50,000 files = 873 / 4,352 / 8,693 / 21,621 / 43,251 matched pictures), predicted for 86,495 matched pictures, compared with this report's 100,000-file measurement. Residuals are measured minus fitted.

| Quantity | Linear fit | residuals (1k, 5k, 10k, 25k, 50k) | Power-law fit | residuals % | Predicted at 100k (linear / power) | **Measured at 100k** |
|---|---|---|---|---|---|---|
| Candidate pairs | 18.7 x n - 39,100 | +26,219, -7,500, -27,923, +6,731, +2,473 | 0.261 x n^1.408 | -4.4, +0.7, +4.2, +11.2, -13.5 | 1.58 M / 2.33 M | **1,954,049** (linear -19 %, power +19 %) |
| Candidate pairs per picture | | | | | | 4.0, 8.0, 11.0, 17.2, 17.9, **22.6** |
| Scan wall time | 0.0495 x n - 104 s | +73, -17, -74, +6, +12 s | 0.00117 x n^1.354 | +0.7, -4.9, +0.1, +11.0, -7.9 | 4,174 s (70 min) / 5,646 s (94 min) | **about 5,280 s (88 min), ESTIMATED from the pieces of a run that was interrupted once** (linear -21 %, power +7 %) |
| Scan wall time from candidates | 2.64 ms x pairs - 1 s | +3, +3, +0.2, -12, +5.5 s | | | 5,164 s for 1,954,049 pairs | 2.55-2.58 ms measured per pair at 100k (-2 %) |
| Peak private memory (5.1.0 code) | 0.0564 MB x n + 630 MB | -46, -23, +41, +65, -37 MB | 35.6 x n^0.401 | +15, -20, -16, -1, +16 | 5,512 MB / 3,378 MB | **3,301 MB with the 5.1.1 code**; the 5.1.0 code was not run at 100k. The linear fit (5.5 GB) matches the 5.1 report's "about 6 GB"; the power law is a poor fit for memory (residuals up to 20 %). |

Reading: time per candidate pair is constant (2.5-2.6 ms at 25,000, 50,000 and 100,000 pictures), so the uncertainty of a time prediction is the candidates-per-picture trend, which is neither linear nor a clean power law: 17.9 at 50,000 pictures, 22.6 at 100,000. An honest rule for the next library size: scan time = 2.6 ms x (candidates per picture x pictures), candidates per picture between 18 and 25 for this kind of data (synthetic, many look-alikes). A real library with bursts and forwards has a different density.
Memory is not comparable like for like (the measured point is the new code); the live set is: 5.1.0 about 2.2 GB (ESTIMATED), 5.1.1 1.23 GB (measured) before the first candidate.

## 6. What could not be done
* **Uninterrupted 100,000-picture scan in one process**: the first process was stopped by the (kept) 2 GB free-RAM watchdog after 59.6 % of the verification, three earlier attempts at the candidate / verification start likewise; the numbers above are from the resumed run plus the interrupted one (section 2). The machine had 4.4-6.3 GB available RAM before any of my processes started.
* **5.1.0 code at 100,000 pictures** (peak memory of the old build): not run; it would have been stopped earlier than the new code.
* **50,000 and 25,000-picture staged runs of this report**: not repeated; the 5.1 report's 1k-50k measurements stand (5.1 code) and were used for the fits. A 10,000-picture scan with the new code was measured (section 3.5); 50,000 with the new code was not.
* **The app's own thumbnail cache** (UI project) was not driven headlessly; `ImageTools.LoadScaled` in Core is measured (3,774 / s at 100,000).
* **Warm rescan of the 100,000-picture library** (second scan, all 1,954,049 verdicts present): not run, I stopped starting new runs when asked to wrap up. The 10,000-file warm rescan with the final build (section 3.6) and the 5.1 report's 50,000-picture warm rescan (54.5 s) are the measured evidence; the 100,000 value would be about the candidate stage (85 s measured) plus loading 1.95 million verdicts (not measured).
* Real phone photos, real libraries, AMD, Windows 10, HDD / network drives: unchanged from 5.1.

## 7. Tests and commands
New file `tests/DupScout.Tests/Images/ScanMemoryTests.cs` (10 cases): compact LSH (both layouts) gives exactly the votes of a copy of the 5.1.0 implementation on 2,000 signatures with many shared buckets; the blob reader and the length query equal the bulk loader (missing row, markers, 200 concurrent reads); `ImageAnalyzer.Match` reads every blob exactly once and gives identical pairs from lazy and eager items; new databases have 2 KB pages and WAL, an old 4 KB database opens unchanged, blobs round-trip, and the 2 KB file is more than 15 % smaller; the verdict cap grows with the library and never lowers the analyzer's.
```
DupScout.Accuracy scalebench --folder <lib> --phases memprofile          # forced-GC snapshots of the live set during a real scan
DupScout.Accuracy scalebench --folder <lib> --phases memstruct           # per-structure live sizes from an existing scratch database
DupScout.Accuracy scalebench --folder <lib> --phases dbstat              # table / index sizes by walking the b-trees (no dbstat vtable in this SQLite)
DupScout.Accuracy scalebench --folder <lib> --phases repage              # page-size experiment on a copy
```
Every `scan` phase now prints `GROUPHASH` (members, and members with numbers) for before / after comparisons.


## Addendum (5.1.2 review and release checks)
* **Wording:** "bit-identical decisions" above means: identical group hashes on a warm rescan of one database (all verdicts reused or recomputed by identical code), and an identical `photo3eval --split tune` result. Cold scans on the same library are not bit-for-bit repeatable (10,000 files: 5.1.0 981 and 981 similar groups, 5.1.1 979 and 980).
* **People at 100,000:** the difference to the 5.1 report (people 13,790 vs 9,209, first Suggestions() 1,098 vs 278 ms) is unexplained. A 5.1.0 vs 5.1.1 A/B on the same 10,000-file library shows no difference beyond noise (3 runs each) and identical people counts on identical stored faces; a 100,000 A/B was not run.
* **Memory:** 14.2 KB per picture before the first candidate (1.23 GB / 86,495 pictures), peak private 3,301 MB.
