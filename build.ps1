<#
.SYNOPSIS  Build, test, publish and package DupScout (portable zip + installer).
.EXAMPLE   .\build.ps1                 # restore, build, test, publish win-x64, zip, installer
           .\build.ps1 -SkipTests -Arm64
#>
param(
    [string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$Arm64,          # also publish a win-arm64 build (compiles; not runtime-tested without ARM hardware)
    [switch]$NoInstaller
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$sdk = Join-Path $env:USERPROFILE '.dotnet-sdk'
if (Test-Path "$sdk\dotnet.exe") { $env:DOTNET_ROOT = $sdk; $env:PATH = "$sdk;$env:PATH" }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Set-Location $root
$version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version | Select-Object -First 1

# Released artifacts are never overwritten. Every file this script writes into dist\ carries the version, so building a version whose files already exist
# (forgotten version bump, re-run) would silently replace a shipped installer / zip / checksum file. Refuse before building anything.
# To rebuild a version that was never released, delete its files from dist\ yourself first. (dist\publish-<rid> is unversioned scratch and is rebuilt every time.)
$distDir = Join-Path $root 'dist'
$guarded = @("DupScout-$version-setup.exe", "DupScout-$version-win-x64-portable.zip", "SHA256SUMS-$version.txt")
if ($Arm64) { $guarded += "DupScout-$version-win-arm64-portable.zip" }
$existing = @($guarded | Where-Object { Test-Path (Join-Path $distDir $_) })
if ($existing.Count -gt 0) {
    throw "Refusing to build ${version}: dist\ already holds $($existing -join ', '). Bump <Version> in Directory.Build.props, or delete those files first if (and only if) that version was never released."
}

# a failed dotnet step does not stop PowerShell by itself: without this a broken publish was packaged anyway
function Stop-OnFailure($step) { if ($LASTEXITCODE -ne 0) { throw "$step failed (exit $LASTEXITCODE); nothing further was built." } }

dotnet restore; Stop-OnFailure 'restore'
dotnet build -c $Configuration --no-restore; Stop-OnFailure 'build'
if (-not $SkipTests) { dotnet test tests/DupScout.Tests -c $Configuration --no-build; Stop-OnFailure 'tests' }

function Publish([string]$rid) {
    $out = Join-Path $root "dist\publish-$rid"
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    dotnet publish src/DupScout.App -c $Configuration -r $rid --self-contained true -o $out `
        -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false | Out-Host
    Stop-OnFailure "publish $rid"
    # licences and docs travel with the app. No -ErrorAction SilentlyContinue: a package without its notices must not be built.
    # The whole docs folder, so that the packaged README's links resolve (the app's own model description also names docs\V5_PEOPLE_REPORT.md).
    Copy-Item README.md, CHANGELOG.md, THIRD-PARTY-NOTICES.md, TECHNICAL_DECISIONS.md $out
    Copy-Item licenses "$out\licenses" -Recurse
    Copy-Item docs "$out\docs" -Recurse
    $zip = Join-Path $root "dist\DupScout-$version-$rid-portable.zip"
    if (Test-Path $zip) { Remove-Item $zip }
    Compress-Archive -Path "$out\*" -DestinationPath $zip
    # portable.txt switches the app into portable mode (data in .\data next to DupScout.exe); the installer's files do not get it
    $marker = Join-Path ([IO.Path]::GetTempPath()) 'portable.txt'
    "DupScout portable mode.`r`nWhile this file sits next to DupScout.exe, all settings, the database, logs and imported models are kept in the 'data' folder next to the program, not in %LOCALAPPDATA%.`r`nDelete this file to use %LOCALAPPDATA%\DupScout instead. Files you move to the review folder are NOT stored here: see Settings > Review folder.`r`n" | Set-Content $marker -Encoding ascii
    Compress-Archive -Path $marker -DestinationPath $zip -Update
    Remove-Item $marker -ErrorAction SilentlyContinue
    Write-Host "Portable: $zip"
    return [string]$out
}

New-Item -ItemType Directory -Force dist | Out-Null
$x64 = Publish 'win-x64'
if ($Arm64) { Publish 'win-arm64' | Out-Null }

if (-not $NoInstaller) {
    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($iscc) { & $iscc "/DAppVersion=$version" "/DSourceDir=$x64" "/O$root\dist" installer\DupScout.iss }
    else { Write-Warning 'Inno Setup (ISCC.exe) not found; installer skipped. Install: winget install JRSoftware.InnoSetup' }
}
Write-Host "Done. Output in $root\dist"
