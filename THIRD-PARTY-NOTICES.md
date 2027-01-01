# Third-party notices

DupScout's packages contain the components below. Their licence and notice texts are in the [`licenses`](licenses/) folder, which ships inside the installer and the portable ZIP. The terms that apply to you for the Microsoft and Intel parts are in [`licenses/END-USER-TERMS.txt`](licenses/END-USER-TERMS.txt).

## .NET and Windows

| Component | Licence | Text |
|---|---|---|
| .NET 10 runtime, Windows Presentation Foundation, Windows Forms | MIT (except the Microsoft binaries below) | `dotnet-runtime-LICENSE.txt`, `dotnet-runtime-THIRD-PARTY-NOTICES.txt`, `dotnet-windowsdesktop-LICENSE.txt`, `dotnet-wpf-THIRD-PARTY-NOTICES.txt`, `dotnet-winforms-THIRD-PARTY-NOTICES.txt` |
| `Microsoft.DiaSymReader.Native`, `PresentationNative`, `vcruntime140`, `wpfgfx` | Microsoft .NET Library License | `END-USER-TERMS.txt` |
| `D3DCompiler_47`, `Microsoft.Windows.SDK.NET`, `WinRT.Runtime` | Microsoft Windows SDK licence | `END-USER-TERMS.txt` |

Copyright (c) Microsoft Corporation. All rights reserved.

## Libraries

| Component | Version | Licence | Text |
|---|---|---|---|
| CommunityToolkit.Mvvm | 8.4.0 | MIT | `communitytoolkit-mvvm-LICENSE.txt`, `...-THIRD-PARTY-NOTICES.txt` |
| Microsoft.Data.Sqlite | 10.0.15 | MIT | `microsoft-data-sqlite-LICENSE.txt` |
| SQLitePCLRaw | 3.0.5 | Apache-2.0 | `sqlitepclraw-LICENSE.txt` |
| SQLite | 3.53.4 | Public domain | none required |
| System.IO.Hashing | 10.0.15 | MIT | `system-io-hashing-THIRD-PARTY-NOTICES.txt` |
| System.Numerics.Tensors | 9.0.0 | MIT | `system-numerics-tensors-LICENSE.txt`, `...-THIRD-PARTY-NOTICES.txt` |
| ONNX Runtime (DirectML build) | 1.24.4 | MIT | `onnxruntime-LICENSE.txt`, `onnxruntime-THIRD-PARTY-NOTICES.txt` |
| PdfPig (includes Apache PDFBox / FontBox code and Adobe CMaps and font metrics) | 0.1.16 | Apache-2.0; Adobe BSD-3 and AFM permission notices are embedded in the library | `pdfpig-LICENSE.txt`, `pdfpig-NOTICES.txt` |
| SharpCompress | 0.50.12 | MIT | `sharpcompress-LICENSE.txt` |
| RAR decompression code inside SharpCompress, derived from UnRAR | | UnRAR licence: **the code may not be used to develop a RAR-compatible archiver or to re-create the RAR compression algorithm** | `unrar-LICENSE.txt` |
| OpenCvSharp | 4.13.0 | Apache-2.0 | `opencvsharp-LICENSE.txt` |

## Inside `OpenCvSharpExtern.dll`

| Component | Licence | Text |
|---|---|---|
| OpenCV and OpenCV contrib | Apache-2.0 | `opencv-LICENSE.txt`, `opencv-contrib-LICENSE.txt` |
| Tesseract | Apache-2.0 | `tesseract-LICENSE.txt` |
| OpenSSL | Apache-2.0 | `openssl-LICENSE.txt` |
| FlatBuffers | Apache-2.0 | `flatbuffers-LICENSE.txt` |
| Leptonica | BSD-2 | `leptonica-LICENSE.txt` |
| Protocol Buffers | BSD-3 | `protobuf-LICENSE.txt` |
| OpenEXR | BSD-3 | `openexr-LICENSE.txt` |
| OpenJPEG | BSD-2 | `openjpeg-LICENSE.txt` |
| libwebp | BSD-3 | `libwebp-LICENSE.txt` |
| libarchive | BSD | `libarchive-LICENSE.txt` |
| bzip2 | bzip2 (BSD-style) | `bzip2-LICENSE.txt` |
| Zstandard, LZ4 | BSD | `zstd-LICENSE.txt`, `lz4-LICENSE.txt` |
| Intel ITT API | BSD-3 | `ittapi-LICENSE.txt` |
| libjpeg-turbo | IJG / BSD-3 / zlib | `libjpeg-turbo-LICENSE.txt` |
| libpng, libtiff, zlib, liblzma, curl | permissive | `libpng-`, `libtiff-`, `zlib-`, `xz-liblzma-`, `curl-LICENSE.txt` |
| Intel Integrated Performance Primitives (ICV) | Intel Simplified Software License | `intel-ipp-EULA.rtf`, `intel-ipp-third-party-programs.txt` |

This software is based in part on the work of the Independent JPEG Group.

## Installer

The setup program and uninstaller are built with [Inno Setup](https://jrsoftware.org/isinfo.php) (Inno Setup licence).

## Not included

FFmpeg is not distributed with DupScout; if you install it yourself, DupScout uses it for video and audio similarity. The optional AI models are not in the packages either: they are downloaded only when you ask for them (DINOv2, SigLIP 2, YOLOX and SFace are published under Apache-2.0, YuNet under MIT).
