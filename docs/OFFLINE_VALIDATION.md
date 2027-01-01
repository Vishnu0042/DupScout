# Offline and privacy validation

Validated 2026-11-29 on the DupScout 2.0.0 Release build (installed from `DupScout-2.0.0-setup.exe` and run from the extracted portable ZIP).

## Summary - what is and is not verified
| Claim | Status | Evidence |
|---|---|---|
| The application source contains no network code | **Verified** (automated, in the test suite) | `SafetyTests` fails the build if `HttpClient`, `WebClient`, `WebRequest`, `TcpClient`, `UdpClient`, `Socket`, `System.Net.Http`, `NetworkInformation` or `Dns.` appear anywhere under `src/`. No `http(s)://` URL exists in `src/` except NuGet build metadata under `obj/`. |
| The shipped DupScout and third-party assemblies do not reference the network stack | **Verified** (binary string search of the publish folder) | None of `DupScout*.dll`, SharpCompress, PdfPig, SQLitePCLRaw or the ONNX runtime wrapper contain `System.Net.Http`, `System.Net.Sockets`, `System.Net.NameResolution` or `HttpClient`. The `System.Net.*.dll` files in the folder belong to the self-contained .NET runtime and are not used by the application. |
| The running application opens no network endpoints | **Verified by sampling** | The process was sampled every 150 ms (`Get-NetTCPConnection` and `Get-NetUDPEndpoint` by owning process id) during four real runs of the installed and portable builds (searches over a 2,475-image folder, a 530-document folder and a small exact-copy folder; 378 samples, 4 to 47 s each): **0 TCP connections, 0 UDP endpoints, 0 remote addresses** in every sample. (The interactive quarantine/restore session below was not sampled.) Sampling can miss a connection shorter than 150 ms; no packet capture was possible without administrator rights. |
| The application works with the network switched off | **NOT verified** | The machine's only active adapter is the Wi-Fi link used for this session, and disabling an adapter or adding a firewall rule needs administrator rights, which were not available (and would have cut the user's connection). Instead, the three checks above show that nothing in the application attempts network access; offline operation is a consequence of that, not a separate measurement. |
| The data used for testing was downloaded only at development time | True | see below |

The app's status bar shows "Offline - nothing leaves this PC".

## Re-validation on the final build (2026-12-06)
* Source: `SafetyTests` pass (no network APIs under `src/`); the publish folder was searched again: none of the DupScout assemblies or the bundled third-party libraries (SharpCompress, PdfPig, SQLitePCLRaw, ONNX Runtime wrapper) reference `System.Net.Http`, `System.Net.Sockets`, `System.Net.NameResolution` or `HttpClient`.
* Runtime sampling (every 150 ms, TCP connections and UDP endpoints owned by the process): installed final build, image reference search (38 samples) and a no-match search (30 samples); earlier portable runs (19-112 samples each): **0 TCP connections, 0 UDP endpoints, no remote address** in every sample. The scripted quarantine/restore sessions of the installed and portable builds were **not** sampled.
* Optional dependencies, explained: **ffmpeg/ffprobe** - an optional separate program for similar video/audio (and the video/audio preview); you download it yourself; without it exact copies still work and the app says so. **Windows image extensions (HEIC/AVIF/RAW)** - optional Microsoft components for those formats. **ONNX model** - optional, you import your own local `.onnx` file; nothing is downloaded. **No core feature needs the internet or an external service.**
* No credentials, API keys or personal information are embedded: the source tree contains no `http(s)://` URLs outside build metadata, no tokens or keys; the installer bundles only the self-contained .NET runtime, DupScout's DLLs, SQLite, SharpCompress, PdfPig, ONNX Runtime and the docs (listed in `docs\DEPENDENCIES.md`; `portable.txt` only in the ZIP). Administrator rights are **not** required (per-user install; the only elevation offered is the optional "install for all users").
* Still **not verified**: the app with the network switched off at the adapter or firewall level (needs administrator rights; the Wi-Fi link was in use). **Manual:** please repeat checklist item 16 of the user guide with the network unplugged.
## Functions exercised in the final installed and portable builds
The first four items ran under the sampling above; none needed or attempted a network connection.
* Start-up of the installed app and of the portable app (version 2.0.0.0).
* Reference file and search folder were supplied through the `--ref` / `--search-in` command-line switches, which start the same search the page's buttons start; the Windows file/folder picker dialogs themselves were not driven in this validation.
* Exact duplicate search: a small folder (reference + renamed copies): 2 identical copies found, verified by SHA-256.
* Image similarity: a photo reference over the 2,475-image test folder: 24 matches (2 identical, 15 same content, 5 highly similar, 2 partial), 6 s.
* Empty-result search: a random file over the 530-document folder: "No matches found" with the honest explanation text.
* Video and audio: ffmpeg is an optional separate program; it was present (the status bar shows "ffmpeg found"). Video/audio analysis ran through the accuracy evaluation (reference search service), not through a separate UI click-through.
* Quarantine and restore through the real UI (Windows UI Automation): tick a file in the results, "Add selected to review folder...", read the review summary, "Confirm move" - the original left its place, the copy sat in the review folder with a manifest and an identical SHA-256; then Review folder page -> "Restore whole operation" -> "Restore": the file returned to its original path, hash identical.
* Uninstall (silent): install folder and registry entry removed; the user's data folder (`%LOCALAPPDATA%\DupScout`, database and settings) is intentionally kept.

## Network behaviour by phase
| Phase | Network? | What |
|---|---|---|
| Development time | Yes | NuGet restore; the .NET SDK; Inno Setup and ffmpeg installed from their publishers' packages; **test datasets** downloaded from public sources: Wikimedia Commons, Kodak, Blender Foundation open movies, Internet Archive, LibriVox, Project Gutenberg (pglaf mirror), Apache POI/Tika sample files, NASA NTRS, IRS/NIST/GPO, UCI and datahub CSV/JSON, Tiny Core Linux ISO. Names, URLs, licences and sizes: [datasets/LICENSES.md](datasets/LICENSES.md). Nothing downloaded was executed; no executable collections or macro documents were kept (macro-bearing `.xlsm`/ODF samples were removed). |
| Installation | No | the installer is self-contained (per-user, no administrator). |
| Normal use | **No** | no accounts, telemetry, update checks, cloud services or remote APIs exist in the code. |
| Optional components | No (they are local files) | ffmpeg/ffprobe: the user places or points to local executables. ONNX embedding model: the user imports a local `.onnx` file (copied into DupScout's own folder). Neither is shipped or downloaded by the app. |

## Privacy notes
* Everything the app stores is in `%LOCALAPPDATA%\DupScout` (SQLite index and cache, settings, logs) and the review folder the user chooses (default `%USERPROFILE%\DuplicateReview`). File *paths and features* of scanned files are stored in that local database; the reference file of a search is hashed and analysed in memory and not copied.
* Exports (CSV/JSON) are written only where the user chooses, and CSV cells that start with `=`, `+`, `-` or `@` are neutralised.
* Opening a result file uses Windows' shell (the page asks first for executable/script file types, because opening those would run them).

