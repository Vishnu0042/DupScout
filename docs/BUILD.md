# Build, test, publish

Prerequisites (Windows 10/11 x64): .NET 10 SDK. Optional: Inno Setup 6 (installer), ffmpeg (video/audio tests).
No admin rights are needed; a per-user SDK works:

```powershell
Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $env:TEMP\dotnet-install.ps1
& $env:TEMP\dotnet-install.ps1 -Channel 10.0 -InstallDir $env:USERPROFILE\.dotnet-sdk -NoPath
winget install --id JRSoftware.InnoSetup -e --scope user      # optional
```

## Everything
```powershell
.\build.ps1                 # restore, build, test, publish win-x64, portable zip, installer -> dist\
.\build.ps1 -SkipTests -NoInstaller
.\build.ps1 -Arm64          # additionally publish win-arm64 (compiles; not run-tested without ARM hardware)
```

## Individual steps
```powershell
dotnet build
dotnet test tests/DupScout.Tests                       # tests needing ffmpeg skip themselves if it is absent
dotnet run --project src/DupScout.App
dotnet run --project bench/DupScout.Bench -c Release -- all --out docs/BENCHMARKS.md   # add --small for a quick run
dotnet publish src/DupScout.App -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -o dist/publish-win-x64
```

## Layout
```
src/DupScout.Core   engine, analyzers, storage, quarantine      tests/DupScout.Tests   xunit
src/DupScout.App    WPF UI (assembly name DupScout)             bench/DupScout.Bench   benchmark suite
installer/          Inno Setup script                           docs/                  documentation
```

Command line of the app: `--page <nav-key>`, `--scan <folder>`, `--scheduled "<name>"`, `--theme light|dark|system`.
