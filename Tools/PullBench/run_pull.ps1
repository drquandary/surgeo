# Pull bench launcher (2026-12-17). Runs the player built from the separate tree D:/SurgeoWork/t1216/pull (branch
# w1216-pull) with the pull bench step file. One run per call; nothing in Surgeo-world is written.
#   run_pull.ps1 -Tag pullA1 [-More "-surgeo-dissect-world-break-mm 30"] [-Plan path] [-Build pullBench01]
# -More: switches merged over the frozen ones (a switch already there takes the new value).
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Tag,
    [string]$Plan = "D:/SurgeoWork/t1204/review/bench/pull_bench.json",
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Build = "pullBench01",
    [string]$More = "",
    [int]$Limit = 1800,
    [ValidatePattern('^data:[a-z_]+(@[a-z0-9]+)?$')][string]$Case = "data:cholecystectomy@s1233",      # any data case; another case keeps its own organ lists
    [switch]$Procedure,      # a full procedure, not a bench: the bench's own effects and its 9 mm grasp reach are left out (the checks that only print stay on)
    [ValidateRange(7, 64)][double]$RamMin = 9      # GB free needed to start (9: what the runs of 12-17 started with; the player holds about 5 GB)
)
$ErrorActionPreference = "Stop"
$tree = "D:/SurgeoWork/t1216/pull"
$out = "D:/SurgeoArchive/regress/$Tag"
if (Test-Path -LiteralPath $out) { throw "Already exists $out" }
if (!(Test-Path -LiteralPath $Plan)) { throw "No plan $Plan" }
$manifest = Get-Content "$tree/Tools/Harness/cases/cholecystectomy/frozen_N7.json" -Raw | ConvertFrom-Json
$line = $manifest.player_flags.Replace("rootN7", $Tag)
$old = "D:/SurgeoWork/Surgeo-world/Tools/Harness/cases/cholecystectomy/procedure_expose.json"
if ($line.Split([string[]]@($old), [System.StringSplitOptions]::None).Count -ne 2) { throw "Unexpected manifest (plan file)" }
$line = $line.Replace($old, $Plan)
$rim = "-surgeo-dissect-world-rim-near-mm 4 "
if ($line.Split([string[]]@($rim), [System.StringSplitOptions]::None).Count -ne 2) { throw "Unexpected manifest (rim)" }
$line = $line.Replace($rim, "-surgeo-dissect-world-rim-near-mm 0.01 ")
$line += " -surgeo-world-snapshot-dir $out/snap -surgeo-world-snapshot-settle 8 -surgeo-static-skin 1"
$line += " -surgeo-lap-stop-on-failure 1 -surgeo-give-sight-mm 0 -surgeo-lap-drawn-guard 1 -surgeo-static-cache-dir D:/SurgeoArchive/cache/staticBake"
# the bench and its two guards (all default off in the player)
if ($Procedure) { $line += " -surgeo-selfcheck-letgo 1 -surgeo-selfcheck-scripted-moves 1" }
else { $line += " -surgeo-lap-pull-bench 1 -surgeo-selfcheck-letgo 1 -surgeo-selfcheck-scripted-moves 1 -surgeo-dissect-world-grasp 9" }
if ($Case -ne "data:cholecystectomy@s1233") {
    # the frozen list names the gall bladder case's organs in three switches: leave them out, so the case's own (its case file
    # and the scene's derived .world.args, merged by regress_run.py) stand. Every other switch is the same for every case.
    foreach ($f in "-surgeo-dissect-world-main", "-surgeo-dissect-world-more", "-surgeo-dissect-world-organs") {
        $n = [regex]::Matches($line, [regex]::Escape($f) + " \S+ ").Count
        if ($n -ne 1) { throw "Unexpected manifest ($f found $n times)" }
        $line = [regex]::Replace($line, [regex]::Escape($f) + " \S+ ", "")
    }
}
if ($More) { $line += " " + $More }
$start = $line.IndexOf("-surgeo-body-splats ")
if ($start -lt 0) { throw "Unexpected manifest" }
$extra = $line.Substring($start)
$mem = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
Write-Output ("memory GB: free {0:N1}, committed {1:N1} of {2:N1}" -f ($mem.AvailableMBytes / 1024), ($mem.CommittedBytes / 1GB), ($mem.CommitLimit / 1GB))
if ($mem.AvailableMBytes -lt ($RamMin * 1024) -or ($mem.CommitLimit - $mem.CommittedBytes) / 1GB -lt 14.5) { throw "Insufficient memory headroom" }
Push-Location $tree
try {
    python -I Tools/Regress/regress_run.py $Tag $Case nobuild --builds "D:/SurgeoBuilds/$Build" --quick --limit $Limit --ram-min $RamMin --commit-reserve 1.5 "--extra=$extra"
    Write-Output "runner exit $LASTEXITCODE"
} finally { Pop-Location }
