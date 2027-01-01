# DupScout reference-search accuracy report

Generated 2026-12-06 13:06 UTC, service `ReferenceSearchService`, mode ExactAndSimilar with default settings, CPU only. Machine: 20 logical cores.

Definitions. **Strict** counts only classes 1-3 (ExactBinary, ContentEquivalent, HighlySimilar) as an assertion of duplicate / near-duplicate. **Loose** counts classes 1-5 (adds PartialContent and NeedsVerification). Per-transform precision uses all negatives of the category (false positives cannot be attributed to a transform). A case counts as *found for support purposes* when it came back with class <= max(3, its weakest acceptable class); *class-correct* means class <= its expectedMinClass. Support levels are computed from these numbers, never asserted: Fully supported = recall >= 0.95 and precision >= 0.99 on >= 10 cases; Best effort = recall >= 0.5; otherwise Unsupported; Untested = no data.

## Summary per category

| Category | Refs | Cases | Negatives | Strict P | Strict R | Strict F1 | Loose P | Loose R | Loose F1 | Strict FP | Loose FP | Exact copies as ExactBinary | Exact violations | Avg search s | Support (all cases) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| audio | 1 | 21 | 482 | 100.0% | 100.0% | 1.000 | 100.0% | 100.0% | 1.000 | 0 | 0 | 2/2 | 0 | 4.0 | Fully supported (class <= 4) |
| documents | 4 | 77 | 1935 | 100.0% | 74.0% | 0.851 | 100.0% | 74.0% | 0.851 | 0 | 0 | 11/11 | 0 | 0.5 | Best effort (class <= 5) |
| images | 5 | 189 | 2326 | 100.0% | 74.6% | 0.855 | 100.0% | 83.1% | 0.908 | 0 | 0 | 18/18 | 0 | 0.3 | Best effort (class <= 5) |
| other | 6 | 21 | 2997 | 100.0% | 95.2% | 0.976 | 90.9% | 95.2% | 0.930 | 0 | 2 | 18/18 | 0 | 0.1 | Fully supported (class <= 4) |
| videos | 2 | 40 | 966 | 100.0% | 77.5% | 0.873 | 100.0% | 77.5% | 0.873 | 0 | 0 | 4/4 | 0 | 16.9 | Best effort (class <= 4) |

Excluding cases labelled `unsupported-expected-miss` (what the product promises):

| Category | Cases | Strict R | Loose R | Level recall | Level precision | Class-correct |
|---|---|---|---|---|---|---|
| audio | 21 | 100.0% | 100.0% | 100.0% | 100.0% | 100.0% |
| documents | 69 | 82.6% | 82.6% | 82.6% | 100.0% | 82.6% |
| images | 162 | 84.6% | 94.4% | 94.4% | 100.0% | 94.4% |
| other | 21 | 95.2% | 95.2% | 95.2% | 100.0% | 95.2% |
| videos | 40 | 77.5% | 77.5% | 77.5% | 100.0% | 77.5% |

## audio

| Transform | Label | Cases | Strict TP/FN | Loose TP/FN | Strict R | Loose R | Strict P | Loose P | Strict F1 | Loose F1 | Class-correct | Exact | Support (computed) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| aac-m4a-128 | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| aac-m4a-64 | best-effort | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| exact-copy | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 1/1 | Best effort |
| flac | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mono-downmix | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mp3-128 | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mp3-128-mono-trim | best-effort | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mp3-192 | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mp3-320 | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| ogg-q3 | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| renamed-copy | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 1/1 | Best effort |
| sr-22050 | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| sr-48000 | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| trim-end-20pct | best-effort | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort (class <= 4) |
| trim-end-2s | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| trim-end-5s | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| trim-start-20pct | best-effort | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort (class <= 4) |
| trim-start-2s | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| trim-start-5s | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| volume-6db | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| volume+6db | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |

Negatives: 482 judged. Returned by class (1..5): 0, 0, 0, 0, 0. TN strict = 482, TN loose = 482.

| Negative kind | Judged | Returned (any class) | Returned strict (1-3) |
|---|---|---|---|
| other-category | 471 | 0 | 0 |
| same-subject-different-photo | 11 | 0 | 0 |

## documents

| Transform | Label | Cases | Strict TP/FN | Loose TP/FN | Strict R | Loose R | Strict P | Loose P | Strict F1 | Loose F1 | Class-correct | Exact | Support (computed) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| edit-minor-1pct | best-effort | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| edit-minor-3pct | best-effort | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| edit-moderate-15pct | best-effort | 4 | 0/4 | 0/4 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| edit-moderate-25pct | expected-miss | 4 | 0/4 | 0/4 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported (expected miss) |
| exact-copy | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 4/4 | Best effort |
| exact-copy@label-corrected | fully | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 3/3 | Best effort |
| format-csv | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-docx | fully | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-epub | fully | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-html | expected-miss | 4 | 0/4 | 0/4 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported (expected miss) |
| format-odp | best-effort | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-odt | fully | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-pdf | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-pptx | best-effort | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-rtf | fully | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-txt | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| format-xlsx | best-effort | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| partial-first-30pct | best-effort | 4 | 0/4 | 0/4 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| partial-first-60pct | best-effort | 4 | 0/4 | 0/4 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| reformat-1 | fully | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| reformat-2 | fully | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| renamed-copy | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 4/4 | Best effort |
| reordered-paragraphs | best-effort | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |

Negatives: 1935 judged. Returned by class (1..5): 0, 0, 0, 0, 0. TN strict = 1935, TN loose = 1935.

| Negative kind | Judged | Returned (any class) | Returned strict (1-3) |
|---|---|---|---|
| other-category | 1436 | 0 | 0 |
| same-subject-different-photo | 232 | 0 | 0 |
| unrelated | 267 | 0 | 0 |

## images

| Transform | Label | Cases | Strict TP/FN | Loose TP/FN | Strict R | Loose R | Strict P | Loose P | Strict F1 | Loose F1 | Class-correct | Exact | Support (computed) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| brightness-10 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| brightness-20 | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| brightness+10 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| brightness+20 | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| contrast-10 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| contrast-20 | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| contrast+10 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| contrast+20 | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| crop-center-50 | expected-miss | 5 | 0/5 | 0/5 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported (expected miss) |
| crop-center-70 | best-effort | 5 | 0/5 | 0/5 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| crop-center-80 | fully | 5 | 0/5 | 3/2 | 0.0% | 60.0% | n/a | 100.0% | n/a | 0.750 | 60.0% | - | Best effort (class <= 4) |
| crop-center-90 | fully | 5 | 0/5 | 5/0 | 0.0% | 100.0% | n/a | 100.0% | n/a | 1.000 | 100.0% | - | Best effort (class <= 4) |
| crop-corner-60 | expected-miss | 5 | 0/5 | 0/5 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported (expected miss) |
| crop-corner-80 | best-effort | 5 | 0/5 | 5/0 | 0.0% | 100.0% | n/a | 100.0% | n/a | 1.000 | 100.0% | - | Best effort (class <= 4) |
| crop-edge-60 | expected-miss | 4 | 0/4 | 0/4 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported (expected miss) |
| crop-edge-80 | expected-miss | 4 | 0/4 | 0/4 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported (expected miss) |
| crop80-resize60 | best-effort | 5 | 0/5 | 3/2 | 0.0% | 60.0% | n/a | 100.0% | n/a | 0.750 | 60.0% | - | Best effort (class <= 4) |
| downscale-25 | best-effort | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| downscale-50 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| downscale-75 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| exact-copy | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 5/5 | Best effort |
| extension-changed | fully | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 4/4 | Best effort |
| extension-hidden | expected-miss | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 4/4 | Best effort (better than expected) |
| hue-shift-10 | best-effort | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| jpeg-q30 | best-effort | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| jpeg-q60 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| jpeg-q90 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| jpeg-q95-from-png | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| minor-edit | best-effort | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mirror-h | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mirror-resize75-jpeg75 | best-effort | 4 | 4/0 | 4/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mirror-v | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| renamed-copy | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 5/5 | Best effort |
| resize50-jpeg60 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| rotate-180 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| rotate-270 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| rotate-5deg | expected-miss | 5 | 0/5 | 0/5 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported (expected miss) |
| rotate-90 | fully | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| upscale-150 | fully | 3 | 3/0 | 3/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| webp-q90 | best-effort | 5 | 5/0 | 5/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |

Negatives: 2326 judged. Returned by class (1..5): 0, 0, 0, 0, 0. TN strict = 2326, TN loose = 2326.

| Negative kind | Judged | Returned (any class) | Returned strict (1-3) |
|---|---|---|---|
| other-category | 1530 | 0 | 0 |
| same-subject-different-photo | 40 | 0 | 0 |
| unrelated | 756 | 0 | 0 |

## other

| Transform | Label | Cases | Strict TP/FN | Loose TP/FN | Strict R | Loose R | Strict P | Loose P | Strict F1 | Loose F1 | Class-correct | Exact | Support (computed) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| exact-copy | fully | 6 | 6/0 | 6/0 | 100.0% | 100.0% | 100.0% | 75.0% | 1.000 | 0.857 | 100.0% | 6/6 | Best effort |
| extension-changed | best-effort | 6 | 6/0 | 6/0 | 100.0% | 100.0% | 100.0% | 75.0% | 1.000 | 0.857 | 100.0% | 6/6 | Best effort |
| one-char-edit | best-effort | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 33.3% | 1.000 | 0.500 | 100.0% | - | Best effort |
| overlap-half-members | best-effort | 1 | 0/1 | 0/1 | 0.0% | 0.0% | n/a | 0.0% | n/a | n/a | 0.0% | - | Unsupported |
| renamed-copy | fully | 6 | 6/0 | 6/0 | 100.0% | 100.0% | 100.0% | 75.0% | 1.000 | 0.857 | 100.0% | 6/6 | Best effort |
| repack-same-files | best-effort | 1 | 1/0 | 1/0 | 100.0% | 100.0% | 100.0% | 33.3% | 1.000 | 0.500 | 100.0% | - | Best effort |

Negatives: 2997 judged. Returned by class (1..5): 0, 0, 0, 0, 2. TN strict = 2997, TN loose = 2995.

| Negative kind | Judged | Returned (any class) | Returned strict (1-3) |
|---|---|---|---|
| one-byte-changed | 5 | 1 | 0 |
| other-category | 2514 | 0 | 0 |
| same-head-tail-decoy | 6 | 1 | 0 |
| same-metadata-decoy | 6 | 0 | 0 |
| same-size-decoy | 6 | 0 | 0 |
| unrelated | 460 | 0 | 0 |

## videos

| Transform | Label | Cases | Strict TP/FN | Loose TP/FN | Strict R | Loose R | Strict P | Loose P | Strict F1 | Loose F1 | Class-correct | Exact | Support (computed) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| audio-removed | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| bitrate-1000k | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| bitrate-300k | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| container-avi | best-effort | 2 | 1/1 | 1/1 | 50.0% | 50.0% | 100.0% | 100.0% | 0.667 | 0.667 | 50.0% | - | Best effort |
| container-mkv | fully | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| container-mov | fully | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| exact-copy | fully | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 2/2 | Best effort |
| metadata-only | fully | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| mpeg4-avi | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| renamed-copy | fully | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | 2/2 | Best effort |
| res-240p | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| res-360p | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| trim-end-10pct | best-effort | 2 | 0/2 | 0/2 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| trim-start-10pct | best-effort | 2 | 0/2 | 0/2 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| trim-start-20pct | best-effort | 2 | 0/2 | 0/2 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| trim-start-5pct | best-effort | 2 | 0/2 | 0/2 | 0.0% | 0.0% | n/a | n/a | n/a | n/a | 0.0% | - | Unsupported |
| vp9-webm | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| x264-crf18 | fully | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| x264-crf28 | fully | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |
| x265-crf26 | best-effort | 2 | 2/0 | 2/0 | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 1.000 | 100.0% | - | Best effort |

Negatives: 966 judged. Returned by class (1..5): 0, 0, 0, 0, 0. TN strict = 966, TN loose = 966.

| Negative kind | Judged | Returned (any class) | Returned strict (1-3) |
|---|---|---|---|
| other-category | 914 | 0 | 0 |
| same-subject-different-photo | 12 | 0 | 0 |
| unrelated | 40 | 0 | 0 |

## Class confusion (ground-truth role vs returned class)

| Ground truth | not returned | 1 Exact | 2 Equivalent | 3 Highly similar | 4 Partial | 5 Verify |
|---|---|---|---|---|---|---|
| expected: any class | 13 | 0 | 0 | 0 | 0 | 0 |
| expected: class <= 1 | 0 | 53 | 0 | 0 | 0 | 0 |
| expected: class <= 2 | 5 | 0 | 95 | 0 | 0 | 0 |
| expected: class <= 3 | 0 | 0 | 74 | 46 | 0 | 0 |
| expected: class <= 4 | 44 | 0 | 0 | 2 | 16 | 0 |
| negative | 8704 | 0 | 0 | 0 | 0 | 2 |

## ExactBinary correctness

No file with different bytes was ever returned as ExactBinary.

## Worst false positives (strongest class first)

| Class | Kind | Relation / method | Score | Reference | Returned file |
|---|---|---|---|---|---|
| 5 | same-head-tail-decoy | Same contents, different archive / member list (size+CRC) | 1.000 | `C:\dev\dupscout-testdata\generated\other\oth-21-archive3-0cd95d01.zip` | `C:\dev\dupscout-testdata\haystacks\mixed\9e\ff\79cacc90e8892377b9ca.zip` |
| 5 | one-byte-changed | Same contents, different archive / member list (size+CRC) | 1.000 | `C:\dev\dupscout-testdata\generated\other\oth-21-archive3-0cd95d01.zip` | `C:\dev\dupscout-testdata\haystacks\mixed\d2\1f\31c1bff7c7071adf3c3a.zip` |

(2 false positives at any class in total.)

## Worst false negatives

| Transform | Label | Observed | Reference | Missed file |
|---|---|---|---|---|
| crop-center-80 | fully | not returned | `C:\dev\dupscout-testdata\sources\images\commons-mixed\animals\Mourning_dove_perched_(61179).jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\2c\21\28130a3c3d7a2ec5831f.jpg` |
| crop-center-80 | fully | not returned | `C:\dev\dupscout-testdata\sources\images\commons-landmark-sets\brooklyn-bridge\Brooklyn_Bridge_and_the_Lower_Manhattan_skyline_from_Pebble_Beach,_New_York.jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\f1\c3\b3af7e2c980496c98e7e.jpg` |
| container-avi | best-effort | not returned | `C:\dev\dupscout-testdata\generated\videos\vid-04-6b0941a7.mp4` | `C:\dev\dupscout-testdata\haystacks\mixed\67\c3\3f7fe0b90f212363b5a9.avi` |
| crop-center-70 | best-effort | not returned | `C:\dev\dupscout-testdata\sources\images\commons-landmark-sets\golden-gate-bridge\Golden_Gate_bridge_3.jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\26\34\b294838e789b50f03d80.jpg` |
| crop-center-70 | best-effort | not returned | `C:\dev\dupscout-testdata\sources\images\commons-landmark-sets\brooklyn-bridge\Brooklyn_Bridge_and_the_Lower_Manhattan_skyline_from_Pebble_Beach,_New_York.jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\26\a2\80635e12713d7ac840b2.jpg` |
| crop-center-70 | best-effort | not returned | `C:\dev\dupscout-testdata\sources\images\commons-mixed\animals\Mourning_dove_perched_(61179).jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\4d\3e\4105e3444b32e3d5db7f.jpg` |
| crop-center-70 | best-effort | not returned | `C:\dev\dupscout-testdata\sources\images\commons-landmark-sets\notre-dame-paris\Paris_Notre-Dame_East_View_02.JPG` | `C:\dev\dupscout-testdata\haystacks\mixed\60\a8\d4d85b8331eac84ff987.jpg` |
| crop-center-70 | best-effort | not returned | `C:\dev\dupscout-testdata\sources\images\commons-mixed\animals\Carrion_crow_perched_on_a_branch_02.jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\a8\59\ce2549c578dda8d26db5.jpg` |
| crop80-resize60 | best-effort | not returned | `C:\dev\dupscout-testdata\sources\images\commons-mixed\animals\Mourning_dove_perched_(61179).jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\36\09\58d3e6e6e76d869e252f.jpg` |
| crop80-resize60 | best-effort | not returned | `C:\dev\dupscout-testdata\sources\images\commons-landmark-sets\brooklyn-bridge\Brooklyn_Bridge_and_the_Lower_Manhattan_skyline_from_Pebble_Beach,_New_York.jpg` | `C:\dev\dupscout-testdata\haystacks\mixed\b7\10\ff5f0a0fe81b38208bc1.jpg` |
| edit-moderate-15pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-01-003976b1.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\0a\24\dd2162c3df8a6e0d5219.docx` |
| edit-moderate-15pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-19-1b5af35d.ods` | `C:\dev\dupscout-testdata\haystacks\mixed\1d\7b\b8e2a09cc51fe93b2b38.ods` |
| edit-moderate-15pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-13-1dcabc5e.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\a7\6f\61288e1202e322191bb2.docx` |
| edit-moderate-15pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-07-42421839.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\e6\77\df3b20960da51ec50693.docx` |
| overlap-half-members | best-effort | not returned | `C:\dev\dupscout-testdata\generated\other\oth-21-archive3-0cd95d01.zip` | `C:\dev\dupscout-testdata\haystacks\mixed\17\cb\16ba8195e14c8981f520.zip` |
| partial-first-30pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-07-42421839.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\1b\c3\f43bb1a8a7dd5cb6b801.docx` |
| partial-first-30pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-13-1dcabc5e.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\26\6e\9d51bbfe00f0e61bc90e.docx` |
| partial-first-30pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-01-003976b1.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\45\63\3cf6f78e9c6bf12da76d.docx` |
| partial-first-30pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-19-1b5af35d.ods` | `C:\dev\dupscout-testdata\haystacks\mixed\f6\13\3b728fec77e0d0e68aea.ods` |
| partial-first-60pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-07-42421839.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\9b\c6\a2e7e649c581030c0785.docx` |
| partial-first-60pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-13-1dcabc5e.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\c7\2d\8c5e7e74db5286a87fff.docx` |
| partial-first-60pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-19-1b5af35d.ods` | `C:\dev\dupscout-testdata\haystacks\mixed\ca\ea\3df82f98965c2fa13ec9.ods` |
| partial-first-60pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\documents\doc-01-003976b1.docx` | `C:\dev\dupscout-testdata\haystacks\mixed\cf\9c\e3edfbe8549f7dfd3e2e.docx` |
| trim-end-10pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\videos\vid-04-6b0941a7.mp4` | `C:\dev\dupscout-testdata\haystacks\mixed\c8\02\59e26ba593251208a587.mp4` |
| trim-end-10pct | best-effort | not returned | `C:\dev\dupscout-testdata\generated\videos\vid-02-60f0c774.mp4` | `C:\dev\dupscout-testdata\haystacks\mixed\fa\c8\1eb6de970cfe828059e7.mp4` |

## Per reference

| Reference | Category | Expected | Returned | Strict TP | Strict FP | Loose FP | Seconds | Files examined | Error |
|---|---|---|---|---|---|---|---|---|---|
| mixed-aud-01 | audio | 21 | 21 | 21 | 0 | 0 | 4.0 | 503 |  |
| mixed-doc-01 | documents | 20 | 15 | 15 | 0 | 0 | 1.9 | 503 |  |
| mixed-doc-07 | documents | 20 | 15 | 15 | 0 | 0 | 0.1 | 503 |  |
| mixed-doc-13 | documents | 20 | 15 | 15 | 0 | 0 | 0.1 | 503 |  |
| mixed-doc-19 | documents | 17 | 12 | 12 | 0 | 0 | 0.1 | 503 |  |
| mixed-img-001 | images | 30 | 24 | 22 | 0 | 0 | 0.8 | 503 |  |
| mixed-img-008 | images | 39 | 33 | 29 | 0 | 0 | 0.1 | 503 |  |
| mixed-img-015 | images | 40 | 34 | 30 | 0 | 0 | 0.1 | 503 |  |
| mixed-img-022 | images | 40 | 34 | 30 | 0 | 0 | 0.1 | 503 |  |
| mixed-img-023 | images | 40 | 32 | 30 | 0 | 0 | 0.1 | 503 |  |
| mixed-oth-01 | other | 3 | 3 | 3 | 0 | 0 | 0.1 | 503 |  |
| mixed-oth-02 | other | 3 | 3 | 3 | 0 | 0 | 0.1 | 503 |  |
| mixed-oth-06 | other | 3 | 3 | 3 | 0 | 0 | 0.1 | 503 |  |
| mixed-oth-11 | other | 4 | 4 | 4 | 0 | 0 | 0.1 | 503 |  |
| mixed-oth-16 | other | 3 | 3 | 3 | 0 | 0 | 0.0 | 503 |  |
| mixed-oth-21 | other | 5 | 6 | 4 | 0 | 2 | 0.2 | 503 |  |
| mixed-vid-02 | videos | 20 | 16 | 16 | 0 | 0 | 29.4 | 503 |  |
| mixed-vid-04 | videos | 20 | 15 | 15 | 0 | 0 | 4.4 | 503 |  |

## Notes and limitations

- ffmpeg: found (%USERPROFILE%\AppData\Local\Microsoft\WinGet\Packages\Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-9.0.1-full_build\bin\ffmpeg.exe); video and audio similarity available
- decode .webp: decodes through WIC on this machine (1920x1270)
- decode .tif: decodes through WIC on this machine (768x512)
- decode .bmp: decodes through WIC on this machine (1300x700)
- decode .gif: decodes through WIC on this machine (1300x700)
- heic/avif: not generated: HEIC/AVIF decoding needs optional Windows image extensions, so those formats are untested
- Ground truth is never weakened: transforms expected to miss are labelled `unsupported-expected-miss` and still counted as cases (see the table excluding them above).
- All haystack files carry hash names in nested folders, so file names, extensions aside, leak nothing about roles.
- Databases are reused between references of one run, so later references benefit from cached features (warm cache); durations of the first reference per haystack include cold analysis.
