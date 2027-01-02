# DupScout

**Find duplicate and look-alike files, and sort a messy folder one file at a time, without ever overwriting or silently deleting anything.**

DupScout is a Windows desktop app for the two jobs that come with years of collected files:

* **Finding copies.** Exact duplicates of any file type, plus pictures, videos, music, documents and archives that are the same thing in a different size or format.
* **Sorting.** *Sort files* shows one file at a time with a preview; a key press or a mouse button sends it to a folder and brings up the next one.

It runs entirely on your computer: no account, no cloud, no telemetry. The only time it uses the network is when you ask it to download one of the optional AI models.

![Sort files: preview a file and send it to a folder with one key](docs/screenshots/sort-files.png)

**[Download the latest release](https://github.com/Vishnu0042/DupScout/releases/latest)** · [User guide](docs/USER_GUIDE.md) · [Changelog](CHANGELOG.md)

## Privacy and offline use

* **No account, no cloud, no telemetry, no update check.** Your files, their names and the results are never uploaded.
* **One optional download.** The AI models are fetched over HTTPS from huggingface.co (one from github.com) and their download servers, only when you press *Install*, and checked against a fixed SHA-256. The request carries nothing about you or your files. Without a connection you can import the model files from a folder instead.
* **Everything stays on this PC.** The index and settings are in `%LOCALAPPDATA%\DupScout` (portable version: `data\` next to the program). Face data is encrypted for your Windows account.
* **Opening files.** Previews do not follow external links inside Office documents, and the diagnostic events of the AI engine are switched off. *Open in another program* hands a file to whatever program Windows has for it, which follows its own rules.
* **Your own locations.** If you point DupScout at a network share or a cloud-synced folder, reading and moving files there uses the network, as it would in File Explorer.

## Features

### Duplicate detection
* Exact duplicates of any file type (size, then a quick fingerprint, then SHA-256).
* Similar pictures: resized, re-compressed, converted, brightness-edited, rotated, mirrored or cropped. A match found by fingerprint is confirmed pixel by pixel; pairs that only look alike are listed separately as *Possible matches*.
* Similar video and audio (needs [ffmpeg](https://ffmpeg.org), which you install yourself), similar documents (same text in another format), archives with the same contents.
* *Find copies*: pick one file and search folders or drives for every copy and relative of it.
* Incremental rescans from a local SQLite cache; pause, resume and cancel; a hard-disk friendly mode; scheduled scans.

### Review and clean-up
* Side-by-side **Compare** with overlay, difference and matched-feature views, synchronised zoom, media players and text differences.
* Nothing is selected or removed for you. Files you choose are **moved to a review folder**, verified by SHA-256, journaled and restorable.

### Sort files (new in 5.3)
* One file at a time from a folder, with or without subfolders, and a filter by file type.
* **Your destinations**: name, folder, colour, keyboard shortcut, optional mouse button (middle, back, forward) and on-screen button. Conflicting shortcuts are reported before you can start.
* **Keyboard first**: digits move, Space skips, Ctrl+Z undoes, arrows browse. Every shortcut can be changed.
* **Queue and progress**: counts, jump to any file, pause, end now and resume later.
* **Undo** for every move, also after closing the app, and **recovery** after a crash or a cancelled drive-to-drive copy.
* **Name conflicts never overwrite**: keep both (numbered), skip, or ask with both files shown. Across drives the file is copied, checked byte for byte, and only then removed from the source.

### Photos and people (optional)
With the optional local AI models: search photos by describing them, browse by kind, organise albums, and group faces so you can name people. Face data stays on your computer, encrypted for your Windows account. A quality filter lists blurry, dark and over-exposed pictures.

## Screenshots

| | |
|---|---|
| ![Home](docs/screenshots/home.png) Overview after a scan | ![Results](docs/screenshots/results.png) Results by kind |
| ![Compare](docs/screenshots/compare.png) Compare two versions of a photo | ![New scan](docs/screenshots/new-scan.png) Choosing what to scan |
| ![Destinations](docs/screenshots/destinations.png) Destinations and shortcuts | ![PDF preview](docs/screenshots/preview-pdf.png) PDF pages |
| ![Video preview](docs/screenshots/preview-video.png) Video | ![File information](docs/screenshots/preview-info.png) File information panel |

Screenshots show the real application working on generated sample files.

## Installation

Download from the [release page](https://github.com/Vishnu0042/DupScout/releases/latest):

| Package | Use it when |
|---|---|
| [DupScout-5.3.1-setup.exe](https://github.com/Vishnu0042/DupScout/releases/download/v5.3.1/DupScout-5.3.1-setup.exe) | You want Start menu entries and an uninstaller. Installs for your user only, no administrator rights. |
| [DupScout-5.3.1-win-x64-portable.zip](https://github.com/Vishnu0042/DupScout/releases/download/v5.3.1/DupScout-5.3.1-win-x64-portable.zip) | You want to run it from a folder or a USB drive. Its database and settings stay in `data\` next to the program. |

* **Check the download** against [SHA256SUMS-5.3.1.txt](https://github.com/Vishnu0042/DupScout/releases/download/v5.3.1/SHA256SUMS-5.3.1.txt): `Get-FileHash .\DupScout-5.3.1-setup.exe`.
* The files are **not code-signed**, so Windows SmartScreen may warn: *More info*, then *Run anyway*.
* **Installer:** run it, accept the terms for the Microsoft and Intel components, optionally add a desktop shortcut.
* **Portable:** extract the whole ZIP, then run `DupScout.exe`.
* **First launch** shows a short welcome. Installing a newer version over an older one keeps your settings and index (`%LOCALAPPDATA%\DupScout`). Uninstalling leaves them, and your review folder, in place.

## Usage

### Find duplicates
1. **Scan** → choose folders or drives → pick *Quick*, *Photos* or *Everything* → **Start scan**.
2. Open **Results** and use **Compare** where you are unsure.
3. Tick the files *you* consider redundant → **Move selected to review folder…** → confirm.
4. **Review folder** restores them. Empty it yourself in File Explorer when you are satisfied.

### Sort a folder
1. **Sort files** (Ctrl+T) → *Folder to sort* → **Browse**.
2. **Add destination** for each target folder and give it a name.
3. Click its shortcut button and press a key; choose a mouse button if you like.
4. **Start sorting**. Look at the preview, press the destination's key: the file moves and the next one appears. Space skips.
5. **Ctrl+Z** undoes the last move.
6. **End session** whenever you like; resume it later from the same page.

## Supported formats in Sort files

| Files | Preview |
|---|---|
| JPEG, PNG, BMP, GIF (animated), TIFF (pages), ICO; WebP, HEIC, AVIF, camera RAW when Windows has the codec | Picture with fit, zoom, actual size, rotate (view only) |
| Video and audio that Windows can play | Player with seek and volume; a still frame through ffmpeg when Windows has no codec |
| PDF up to 256 MB | Pages, zoom, fit page or width |
| DOCX | Readable approximation: headings, paragraphs, lists, tables, pictures. No headers, footnotes or exact page layout |
| XLSX | Sheets and cell values. Formulas show their last result; no charts |
| PPTX | Approximate slides: text and pictures. No charts, effects or theme styling |
| Text, code, CSV, logs | Text with detected encoding |
| RTF, ODT, ODS, ODP, EPUB | Text only |
| ZIP, 7Z, RAR, TAR and other archives | List of contents; nothing is extracted |
| Old DOC / XLS / PPT, damaged or protected files, unknown types | A card with the file's details and the reason, plus *Show in Explorer*, and *Open in another program* for known picture, video, audio, document and archive types (never for programs, scripts or unknown types) |

Every file can be sorted, with or without a preview.

## System requirements

* 64-bit (x64) Windows. Built for Windows 10 version 1809 or later and Windows 11; tested on Windows 11.
* No .NET installation needed; the packages are self-contained.
* About 300 MB of disk space for the program.
* Optional: ffmpeg and ffprobe for similar video and audio; Windows image extensions for HEIC, AVIF and RAW; a DirectX 12 graphics card to speed up the AI models.

## Building from source

Prerequisites: Windows, the [.NET 10 SDK](https://dotnet.microsoft.com/download), and [Inno Setup 6](https://jrsoftware.org/isinfo.php) for the installer.

```powershell
git clone https://github.com/Vishnu0042/DupScout.git
cd DupScout
.\build.ps1                          # restore, build, test, publish, portable ZIP, installer -> dist\
.\build.ps1 -SkipTests -NoInstaller  # quicker
dotnet run --project src/DupScout.App
```

More: [docs/BUILD.md](docs/BUILD.md).

## Project structure

| Folder | Contents |
|---|---|
| `src/DupScout.Core` | Scan engine, analyzers, storage, safe moves, Sort files session engine and document readers |
| `src/DupScout.App` | WPF user interface |
| `tests/DupScout.Tests` | Automated tests |
| `tests/DupScout.Accuracy` | Accuracy measurement harness |
| `bench/` | Benchmarks |
| `installer/` | Inno Setup script |
| `docs/` | Guides, architecture, measurements; older reports in `docs/history` |
| `licenses/` | Third-party licence texts shipped with the program |

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [TECHNICAL_DECISIONS.md](TECHNICAL_DECISIONS.md).

## Testing

```powershell
dotnet test tests/DupScout.Tests -c Release
```

Tests create their own temporary files. Some are skipped unless their prerequisite is present: AI models, a DirectML graphics card, ffmpeg, or copies of old databases. Two tests download from huggingface.co and fail without a connection.

## Known limitations

* The packages are not code-signed.
* Similarity is not proof: check *Possible matches* and anything important in Compare before moving it.
* Sort files does not offer hidden, system, cloud-only (not downloaded) or linked files, and has no delete action by design. Make a destination called *Discard* if you want one.
* A destination or file on an unreachable network share can freeze the window for a while.
* Office and OpenDocument previews are approximations; old binary Office formats have none.
* Not verified: ARM64, real Windows high-contrast themes, physical side mouse buttons, HEIC and camera RAW previews, power loss during a move.
* Close relatives can end up in one face group; the quality filter misses many over-exposed and motion-blurred pictures.

More detail and measured accuracy: [docs/TESTING.md](docs/TESTING.md), [docs/ACCURACY.md](docs/ACCURACY.md).

## Roadmap

Ideas, not promises, and not in the current version:

* Signed installer.
* Drag a file onto a destination; more than nine default shortcuts.
* Layout-faithful Office previews.
* ARM64 package.
* Translations.

## How it was built

DupScout was built with [Claude Code](https://claude.com/claude-code), Anthropic's coding assistant: the code, tests and documentation were written with Claude, under the project owner's direction.

## License

No licence has been chosen for DupScout's own source code yet, so no permission to copy, change or redistribute it is granted beyond what GitHub's terms allow (viewing and forking). Third-party components keep their own licences.

## Credits

DupScout is built on .NET and WPF, [OpenCV](https://opencv.org) through [OpenCvSharp](https://github.com/shimat/opencvsharp), [ONNX Runtime](https://onnxruntime.ai), [PdfPig](https://github.com/UglyToad/PdfPig), [SharpCompress](https://github.com/adamhathcock/sharpcompress), [SQLite](https://sqlite.org) and [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet). The installer is made with Inno Setup. The optional models are DINOv2, SigLIP 2, YOLOX, YuNet and SFace.

Every component and its licence: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
