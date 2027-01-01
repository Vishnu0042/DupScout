# Dependencies and licences

DupScout has no telemetry and uses the network for one thing only: downloading an optional AI model when you press Install (checksum-verified). Tests forbid network APIs everywhere else. Licence texts and the complete list of native components are in [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md).

| Component | Use | Licence | Notes |
|---|---|---|---|
| .NET 10 runtime + WPF (Microsoft) | runtime, UI, WIC image decoding | MIT | self-contained publish bundles it |
| Microsoft.Data.Sqlite.Core | SQLite access | MIT | |
| SQLitePCLRaw.bundle_e_sqlite3 (3.x) | native SQLite engine | Apache-2.0 | 3.x line chosen because 2.1.x bundles flagged vulnerable SQLite builds |
| System.IO.Hashing (XxHash3) | quick fingerprints | MIT | SHA-256 uses the platform `IncrementalHash` |
| PdfPig | PDF text extraction | Apache-2.0 | NuGet id is `PdfPig` (the id `UglyToad.PdfPig` is not the official package) |
| Windows SDK projection (`Microsoft.Windows.SDK.NET`, `WinRT.Runtime`) | the PDF renderer built into Windows (Sort files previews) | Microsoft, redistributable with the app | added by the App's Windows target framework; about 25 MB uncompressed; App only |
| SharpCompress | archive listing (never extraction) | MIT | |
| CommunityToolkit.Mvvm | MVVM helpers | MIT | |
| OpenCvSharp4 + native OpenCV | picture feature matching, face finding and recognition | Apache-2.0 (the native library also holds other components, see the notices) | |
| Microsoft.ML.OnnxRuntime.DirectML | *optional* local image-embedding inference | MIT | only used when the user imports a model; see below |
| xunit, Xunit.SkippableFact, Microsoft.NET.Test.Sdk | tests only | Apache-2.0 / MS-PL / MIT | not shipped |
| Inno Setup | builds the installer | Inno Setup licence (free) | its runtime is part of the setup program and uninstaller |

## Optional components the user installs separately
* **ffmpeg / ffprobe** – needed for *similar* video and audio detection (frame sampling, audio fingerprints). Not bundled
  because builds are GPL/LGPL depending on the variant. Install anywhere and point Settings → Tools folder at it, drop
  `ffmpeg.exe` and `ffprobe.exe` into the `tools` folder next to `DupScout.exe`, or put them on `PATH`.
  Without ffmpeg, video/audio files still get exact-duplicate detection.
* **Image codecs** – HEIC/HEIF, AVIF, WebP and camera RAW decoding use the Windows codecs (Microsoft Store extensions:
  *HEIF Image Extensions*, *AV1 Video Extension*, *Raw Image Extension*). Files whose codec is missing are exact-hash only.
* **AI models (optional)** – downloaded only when you press Install, or imported from a folder; you can also import your own compatible
  `.onnx` image-embedding model in Settings.
