# DupScout benchmark results

**2.0 additions (reference search, library scans on real data, leak soak) are in the first section; the Phase-1 microbenchmarks follow unchanged** (their date/version are shown in each table; they were not re-run for 2.0 because the scan engine itself was not changed - `ScanEngine` only moved its feature extraction into the shared `FeaturePipeline`, covered by the unchanged scan tests and by the real-data library scans below).

## DupScout 2.0 - reference search ("Find similar to file") and library scans on the accuracy datasets
Measured 2026-11-29 with `DupScout.Accuracy perf --warm --cpu-only`, `libscan` and `soak` (raw reports: [benchmark-reports/](benchmark-reports/)).
Machine: Intel Core i7-13645HX (14 cores / 20 threads), 16 GB RAM (about 3-5 GB free during the runs: browser, VS Code and Defender were running), Windows 11, KIOXIA 512 GB NVMe SSD (the **only** disk: no HDD, USB or network drive was available, so those are **not measured**), Intel UHD + NVIDIA RTX 4050 Laptop GPU.
Methodology: one fresh SQLite database per run; *cold* = empty feature cache, *warm* = same search again. "CPU %" is this process only, as a share of all 20 logical cores; external ffmpeg/ffprobe child processes are **not** included, so video/audio CPU is understated and their time is dominated by ffmpeg. Peak working set includes the measuring harness. Disk I/O counters were not captured; elapsed time is reported instead.

### Reference search, one reference against a folder
| Scenario | Files in folder | Cold | Warm | Candidates analysed (cold) | Peak WS | CPU % (cold) |
|---|---|---|---|---|---|---|
| small folder, document reference | 530 | 13.4 s | < 0.1 s | 490 | 441 MB | 20 |
| images, photo reference | 2,475 | 7.0 s | 0.3 s | 2,436 | 557 MB | 32 |
| audio, recording reference | 548 | 46.3 s | 11.3 s | 546 | 557 MB | 3 (ffmpeg not counted) |
| video, clip reference | 296 (1.0 GB) | 133.5 s | 4.3 s | 294 | 557 MB | 1 (ffmpeg not counted) |
| other files (exact only) | 262 | < 0.1 s | < 0.1 s | 0 | 557 MB | 12 |
| mixed folder | 503 | 0.4 s | < 0.1 s | 191 | 557 MB | 28 |
| **many small files** (500 copies among) | 50,000 | 0.4 s | 0.4 s | 0 (size filter) | 557 MB | 38 |
| **large file** reference (160 MB) | 3 | 0.2 s | 0.1 s | 0 | 557 MB | 8 |
The warm audio time (11 s) is the cost of one `ffprobe` duration call per candidate (the duration pre-filter); the features themselves come from the cache. Peak working set is the harness process peak over all scenarios in one run, not per scenario.
Accuracy-run averages (full evaluation, CPU only): images 0.2 s per reference, documents 0.7 s, audio 9.1 s, videos 13.7 s, fixtures 0.6 s; whole evaluation of 156 references took about 8 minutes with a peak working set of 139-328 MB per category process.

### Library scans (all analyzers, Balanced, GPU off) on the same folders
| Folder | Files | Cold | Warm (incremental) | Exact / similar groups | Peak WS | CPU % cold |
|---|---|---|---|---|---|---|
| documents | 530 | 11.3 s | 0.1 s | 25 / 19 | 327 MB | 17 |
| images | 2,475 | 6.7 s | 0.3 s | 60 / 62 | 358 MB | 32 |
| audio | 548 | 33.4 s | 0.1 s | 24 / 24 | 358 MB | 4 (ffmpeg not counted) |
| 50,000 small files | 50,000 | 31.0 s | 2.7 s | 1 / 0 | 358 MB | 3 |
The video folder was not library-scanned (about 2 minutes per cold pass, already covered by the reference-search figure).

### Resource retention (leak soak)
The same references searched repeatedly in one process, everything collected after each round (`DupScout.Accuracy soak`): managed heap, working set, handle and thread counts are flat from round 2 on.
| Workload | Rounds | Managed heap after GC | Working set | Handles | Threads |
|---|---|---|---|---|---|
| images, 60 searches/round | 5 | 48.1 â†’ 47.1 MB | 214 â†’ 221 MB | 592 â†’ 594 | 35 â†’ 32 |
| documents, 25/round | 4 | 74.2 â†’ 64.7 MB | 272 â†’ 269 MB | 382 â†’ 390 | 29 â†’ 31 |
| audio, 4/round | 3 | 9.1 â†’ 7.3 MB | 93 MB | 383 â†’ 363 | 30 â†’ 22 |
| video, 2/round | 3 | 4.3 â†’ 3.8 MB | 99 â†’ 75 MB | 368 â†’ 360 | 25 â†’ 23 |
No growth indicating a leak was observed in these runs; longer or larger soak tests were not run.

### Performance modes, database size, cancellation and low memory (2026-12-06)
Raw: [modes](benchmark-reports/modes-20261206-184121-2026-12-06.md), [first modes run, cold OS cache](benchmark-reports/modes-20261206-183908-2026-12-06.md), [cancel](benchmark-reports/cancel-20261206-184101-2026-12-06.md); same machine as above (the PC was also running Windows Update and a browser).
**Library scan, all analyzers, GPU off, fresh database per mode (second run, Windows file cache warm so the modes are compared fairly):**

| Folder | Mode | Cold scan | Warm rescan | Peak WS (harness incl.) | CPU % cold | Database size |
|---|---|---|---|---|---|---|
| 2,475 images | Power saver | 9.5 s | 0.6 s | 183 MB | 23 | 6.4 MB |
| 2,475 images | Balanced | 5.8 s | 0.4 s | 227 MB | 34 | 6.8 MB |
| 2,475 images | High performance | 5.8 s | 0.3 s | 261 MB | 34 | 6.5 MB |
| 50,000 small files | Power saver | 3.0 s | 2.8 s | 160 MB | 16 | 26.8 MB |
| 50,000 small files | Balanced | 2.5 s | 2.9 s | 170 MB | 19 | 23.6 MB |
| 50,000 small files | High performance | 2.5 s | 2.8 s | 195 MB | 19 | 23.7 MB |
* Image analysis scales with threads (Power saver is ~1.6x slower than Balanced); Balanced and High performance are equal on this NVMe SSD (disk and database bound), so High performance buys nothing here and costs memory. Not measured on an HDD.
* **Cold file cache matters far more than the mode:** the very first pass over the 50,000 files after the folder had not been read for days took **72 s** (Power saver, first run) and 31 s (Balanced, an earlier first pass); the same scan with Windows' file cache warm takes 2.5-3 s. Treat the first-ever scan of a large folder as limited by Windows reading and by Defender, not by DupScout.
* Database growth: about 2.6 KB per image file and 0.5 KB per small file (6.4-6.8 MB for 2,475 images including their stored image features; 24-27 MB for 50,000 files). Estimates for millions of files extrapolate this linearly (not measured).
* **Cancellation responsiveness:** a library scan of 50,000 files cancelled after 0.3 s stopped 0.34 s after the request, cancelled after 2 s it stopped immediately; the following full scan completed in 2.8-2.9 s (all 50,000 files, cached work reused). A reference search over 296 videos (ffmpeg decoding) cancelled after 0.3 s or 2 s returned within 0.04-0.07 s with the result flagged cancelled and the 2 matches found so far kept.
* **Low memory:** the evaluation (reference search, PowerSaver) was repeated with the .NET GC heap capped at 400, 256 and 160 MB: identical results, working set 229-296 MB, no out-of-memory. With these caps the managed heap is limited; the rest is native (decoder, SQLite). Windows' own memory pressure was also experienced during development (3 GB free of 16 GB): the harness waits and resumes. A real "machine nearly out of RAM" test beyond that was not run.
### CPU vs GPU for reference search
Not measured, deliberately: the GPU is only used by the optional ONNX embedding analyzer, and no model is installed or shipped, so the reference-search path is identical with GPU on or off (the harness forces CPU). The only GPU numbers are the Phase-1 synthetic-model measurements in the GPU section below.

### Not measured
HDD, USB and network drives; multi-million-file trees; real ONNX models; Disk I/O counters; library scan of the video folder; ARM64.

---
## Phase-1 benchmark results (DupScout 1.0, unchanged)

Machine: 20 logical cores, Microsoft Windows NT 10.0.26300.0, run 2026-11-26 22:51

| Area | Benchmark | Time | Throughput | Peak RSS | CPU util |
|---|---|---|---|---|---|
| enumeration | 100,000 files | 0.31 s | 323,983 files/s | 56 MB | 21% |
| hashing | SHA-256 streaming 2048 MB | 1.23 s | 1,663 MB/s | 59 MB | 5% |
| hashing | quick hash (head/mid/tail) 20,000 files | 0.30 s | 67,379 files/s | 62 MB | 53% |
| database | insert 200,000 file rows (batched tx) | 4.24 s | 47,150 rows/s | 124 MB | 4% |
| database | re-upsert (cache hit path) 200,000 rows | 2.87 s | 69,806 rows/s | 124 MB | 4% |
| database | 20,000 point lookups by path | 0.07 s | 274,696 lookups/s | 124 MB | 4% |
| full scan (cold) | PowerSaver: 100,000 files, 100 exact groups | 3.77 s | 26,494 files/s | 191 MB | 16% |
| full scan (cold) | Balanced: 100,000 files, 100 exact groups | 3.48 s | 28,770 files/s | 231 MB | 16% |
| full scan (cold) | HighPerformance: 100,000 files, 100 exact groups | 3.49 s | 28,659 files/s | 252 MB | 19% |
| full scan (warm, incremental) | Balanced: 100,000 files | 3.07 s | 32,522 files/s | 269 MB | 16% |
| analyzer:image | extract sequential, 12 MP JPEG | 0.07 s | 8.5 ms/file | 395 MB | 6% |
| analyzer:image | extract parallel x10, 12 MP JPEG | 0.03 s | 271.6 files/s | 395 MB | 19% |
| analyzer:image | match 8 items (0 pairs) | 0.00 s | 1,608 items/s | 395 MB | 16% |
| analyzer:image | extract sequential, 1 MP PNG | 0.89 s | 6.0 ms/file | 395 MB | 5% |
| analyzer:image | extract parallel x10, 1 MP PNG | 0.12 s | 1205.5 files/s | 395 MB | 38% |
| analyzer:image | match 150 items (0 pairs) | 0.00 s | 34,385 items/s | 395 MB | 0% |
| analyzer:document | extract sequential, 20k-word DOCX/TXT | 0.30 s | 3.8 ms/file | 395 MB | 5% |
| analyzer:document | extract parallel x10, 20k-word DOCX/TXT | 0.08 s | 1040.3 files/s | 395 MB | 18% |
| analyzer:document | match 80 items (0 pairs) | 0.01 s | 10,846 items/s | 395 MB | 0% |
| analyzer:archive | extract sequential, ZIP with 1000 entries | 0.04 s | 0.9 ms/file | 395 MB | 4% |
| analyzer:archive | extract parallel x10, ZIP with 1000 entries | 0.01 s | 3605.8 files/s | 395 MB | 0% |
| analyzer:archive | match 40 items (37 pairs) | 0.00 s | 25,786 items/s | 395 MB | 50% |
| analyzer:audio | extract sequential, 4-min MP3 | 0.78 s | 130.6 ms/file | 395 MB | 2% |
| analyzer:audio | extract parallel x10, 4-min MP3 | 0.33 s | 18.2 files/s | 395 MB | 4% |
| analyzer:audio | match 6 items (0 pairs) | 0.00 s | 1,492 items/s | 395 MB | 0% |
| analyzer:video | extract sequential, 60s 720p H.264 | 4.27 s | 1068.3 ms/file | 395 MB | 0% |
| analyzer:video | extract parallel x10, 60s 720p H.264 | 2.11 s | 1.9 files/s | 395 MB | 0% |
| analyzer:video | match 4 items (6 pairs) | 0.01 s | 613 items/s | 395 MB | 0% |

## Notes
* Machine: i7-13645HX (20 logical cores), 16 GB RAM, NVMe SSD, Intel UHD + RTX 4050 Laptop GPU. Synthetic data; real-world mixes vary.
* "CPU util" is this process only; external ffmpeg child processes (video/audio rows) are not included, which is why those rows show ~0%.
* The 100k-file tree is 90 % unique small files, 10 % 64 KB files, ~20 % duplicated content. Cold scans are bounded by SQLite
  inserts and directory enumeration, not hashing: file-count throughput is flat across performance modes on this NVMe, so
  **Power Saver delivers ~92 % of High Performance throughput at roughly 1/4 of the threads**. On spinning disks High Performance
  is not expected to help (more parallel seeks); Balanced is the default for that reason.
* Memory stays flat (peak ~270 MB for 100k files indexed; the index is held in memory as lightweight records, ~1-2 KB per file
  including path strings, so 1 M files â‰ˆ 1-2 GB in "Balanced"; see limits in TESTING.md).

## Match scalability (measured by the module test suites, Release, 20k synthetic feature blobs)
| Analyzer | Match time | Planted pairs found |
|---|---|---|
| Image (multi-index Hamming) | 0.55 s | 300 / 300, no false pairs |
| Document (MinHash LSH) | 0.14 s (0.07 s with a 10k-identical bucket) | all |
| Archive (inverted index) | 0.25 s | all |
| Audio (sub-fingerprint index) | 1.4-1.7 s | 300 / 300 |
| Video | 0.25-0.37 s realistic durations; 4-5 s worst case (all lengths within one 3 % window) | 300 / 300 and 100 / 100 |

Image index vs BK-tree on 20k hashes, radius 8, 2000 queries: 4 ms vs 718 ms (the BK-tree was replaced).

## Extract cost (module test suites)
12 MP JPEG 35 ms Â· 1 MP PNG 28 ms (WIC decode on the test machine's synthetic photos; the table above is faster because its
JPEGs are smooth gradients) Â· 200-page PDF 1.7-2.6 s Â· 5 MB DOCX 140-200 ms Â· 10k-entry ZIP 45-60 ms Â· 4-min MP3 0.26-0.78 s Â·
1-min 720p video 1.3 s (ffmpeg, 12 sampled frames).

## GPU (optional ONNX embedding, DirectML) - measured on this machine
| Model / metric | CPU | Intel UHD | RTX 4050 |
|---|---|---|---|
| 0.16 GMAC model, inference, batch 16 (img/s) | 400-1270 | 150-480 | 850-980 |
| ~4.6 GMAC (ResNet-50 scale), inference, batch 16 (img/s) | 35 | 35 | 549 |
| 0.16 GMAC end to end incl. decode (files/s) | 237 | 262 | 613 |
| ~4.6 GMAC end to end (files/s) | 30 | 28 | 297 |

Conclusion: the discrete NVIDIA GPU wins clearly (2.5x small model, ~15x ResNet-scale); the Intel iGPU only ties the CPU, and for tiny
models the CPU can match the GPU. "Auto" therefore picks the adapter with the most VRAM and falls back to CPU on DirectML failure.
CPU and DirectML embeddings agree (cosine 1.000000). Without an imported model no GPU code runs at all.

