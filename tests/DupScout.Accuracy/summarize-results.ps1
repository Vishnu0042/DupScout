# Aggregates the per-category accuracy JSON reports of one run (run-evaluation.ps1 output folder) into one markdown table with
# per-category and overall TP / FP / FN / TN, precision, recall, F1 (strict and loose) and search times. Pure reading, no side effects.
param(
    [Parameter(Mandatory)][string]$RunDir,
    [string]$Out = (Join-Path $RunDir 'SUMMARY.md')
)
function Ratio($num, $den) { if ($den -le 0) { 'n/a' } else { '{0:P1}' -f ($num / $den) } }
function F1($tp, $fp, $fn) { $p = if ($tp + $fp) { $tp / ($tp + $fp) } else { 0 }; $r = if ($tp + $fn) { $tp / ($tp + $fn) } else { 0 }; if ($p + $r -eq 0) { 'n/a' } else { '{0:N3}' -f (2 * $p * $r / ($p + $r)) } }
$cats = 'images', 'videos', 'audio', 'documents', 'other', 'fixtures'
$rows = @(); $sum = @{ s = @(0, 0, 0, 0); l = @(0, 0, 0, 0); cases = 0; refs = 0; sec = 0.0; miss = 0 }
foreach ($cat in $cats + 'mixed') {
    $jf = Get-ChildItem (Join-Path $RunDir $cat) -Filter 'accuracy-2*.json' -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1
    if (-not $jf) { $rows += "| $cat | NOT RUN | | | | | | | | | | | | |"; continue }
    $j = Get-Content $jf.FullName -Raw | ConvertFrom-Json
    foreach ($c in $j.categories) {
        $s = $c.summary; $st = $s.strict; $lo = $s.loose
        $label = if ($cat -eq 'mixed') { "mixed: $($c.category)" } else { $c.category }
        $rows += "| $label | $($c.references) | $($s.cases) | $($s.expectedMissCases) | $($st.tp) | $($st.fp) | $($st.fn) | $($st.tn) | $(Ratio $st.tp ($st.tp+$st.fp)) | $(Ratio $st.tp ($st.tp+$st.fn)) | $(F1 $st.tp $st.fp $st.fn) | $(Ratio $lo.tp ($lo.tp+$lo.fn)) | $($lo.fp) | $('{0:N1}' -f ($c.seconds / [Math]::Max(1,$c.references))) s | $($c.errors) |"
        if ($cat -ne 'mixed') {
            $sum.s[0] += $st.tp; $sum.s[1] += $st.fp; $sum.s[2] += $st.fn; $sum.s[3] += $st.tn
            $sum.l[0] += $lo.tp; $sum.l[1] += $lo.fp; $sum.l[2] += $lo.fn; $sum.l[3] += $lo.tn
            $sum.cases += $s.cases; $sum.refs += $c.references; $sum.sec += $c.seconds; $sum.miss += $s.expectedMissCases
        }
    }
}
$s = $sum.s; $l = $sum.l
$overall = "| **Overall (6 haystacks, mixed excluded)** | $($sum.refs) | $($sum.cases) | $($sum.miss) | $($s[0]) | $($s[1]) | $($s[2]) | $($s[3]) | $(Ratio $s[0] ($s[0]+$s[1])) | $(Ratio $s[0] ($s[0]+$s[2])) | $(F1 $s[0] $s[1] $s[2]) | $(Ratio $l[0] ($l[0]+$l[2])) | $($l[1]) | $('{0:N1}' -f ($sum.sec / [Math]::Max(1,$sum.refs))) s | |"
$acc = if (($s[0]+$s[1]+$s[2]+$s[3]) -gt 0) { '{0:P3}' -f (($s[0]+$s[3]) / ($s[0]+$s[1]+$s[2]+$s[3])) } else { 'n/a' }
$md = @("# Accuracy summary of $RunDir", '', "Generated $(Get-Date -Format s). Strict = classes 1-3, loose adds classes 4-5. 'Unsupported-by-design' cases stay counted as cases (false negatives when missed).", '',
    '| Category | Refs | Cases | Unsupported-by-design | Strict TP | FP | FN | TN | Precision | Recall | F1 | Loose recall | Loose FP | Avg search | Errors |',
    '|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|') + $rows + $overall + '', "Overall accuracy (TP+TN)/(all judged files), dominated by true negatives, so read precision/recall instead: **$acc**."
$md | Set-Content $Out -Encoding utf8
$md
