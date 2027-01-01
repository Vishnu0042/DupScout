# Memory-safe full accuracy evaluation: one category per process (RAM is returned to Windows between categories),
# one checkpoint file per finished reference, automatic resume. Nothing is killed; if free RAM stays low the evaluator stops
# gracefully (exit 4), this script waits and resumes with fewer workers (PowerSaver).
param(
    [string]$Out = 'C:\dev\dupscout-testdata\reports\run3',
    [string[]]$Categories = @('images', 'videos', 'audio', 'documents', 'other', 'fixtures', 'mixed'),
    [string]$Exe = (Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\DupScout.Accuracy.exe')
)
$env:DOTNET_ROOT = Join-Path $env:USERPROFILE '.dotnet-sdk'
New-Item -ItemType Directory -Force $Out | Out-Null
$summary = Join-Path $Out 'run-summary.txt'
"started $(Get-Date -Format s)" | Add-Content $summary
foreach ($cat in $Categories) {
    $done = Join-Path $Out "$cat.done"
    if (Test-Path $done) { "$cat already done" | Add-Content $summary; continue }
    $mode = 'balanced'
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $log = Join-Path $Out "$cat.attempt$attempt.log"
        $args = @('evaluate', '--category', $cat, '--cpu-only', '--report-dir', (Join-Path $Out $cat), '--checkpoint-dir', (Join-Path $Out "ck\$cat"), '--resume', '--perf-mode', $mode)
        $free = [int]((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1024)
        "$cat attempt $attempt mode=$mode freeMB=$free $(Get-Date -Format s)" | Add-Content $summary
        $p = Start-Process -FilePath $Exe -ArgumentList $args -NoNewWindow -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err" -Wait
        "$cat attempt $attempt exit=$($p.ExitCode)" | Add-Content $summary
        $peak = Select-String -Path $log -Pattern 'PEAK_WORKING_SET_MB' | Select-Object -Last 1
        if ($peak) { "$cat $($peak.Line)" | Add-Content $summary }
        if ($p.ExitCode -eq 0) { Set-Content $done (Get-Date -Format s); break }
        $mode = 'powersaver'
        Start-Sleep -Seconds 30
    }
}
"finished $(Get-Date -Format s)" | Add-Content $summary
Set-Content (Join-Path $Out 'ALL.done') (Get-Date -Format s)
