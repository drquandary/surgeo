# Retraction bench launcher (2026-12-16). Runs the EXISTING built player (no scene build, no code change) with a
# bench step file. Nothing in the Surgeo-world tree is written. One run per call.
#   run_bench.ps1 -Tag benchR1 [-Plan path] [-Build stepBench15] [-More "-flag v ..."]
# -More: switches merged over the frozen ones (a switch already there takes the new value).
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Tag,
    [string]$Plan = "D:/SurgeoWork/t1204/review/bench/retract_bench.json",
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Build = "stepBench15",
    [string]$More = "",
    [int]$Limit = 1800
)
$ErrorActionPreference = "Stop"
$tree = "D:/SurgeoWork/Surgeo-world"
$out = "D:/SurgeoArchive/regress/$Tag"
if (Test-Path -LiteralPath $out) { throw "Already exists $out" }
if (!(Test-Path -LiteralPath $Plan)) { throw "No plan $Plan" }
$manifest = Get-Content "$tree/Tools/Harness/cases/cholecystectomy/frozen_N7.json" -Raw | ConvertFrom-Json
$line = $manifest.player_flags.Replace("rootN7", $Tag)
$old = "D:/SurgeoWork/Surgeo-world/Tools/Harness/cases/cholecystectomy/procedure_expose.json"
if ($line.Split([string[]]@($old), [System.StringSplitOptions]::None).Count -ne 2) { throw "Unexpected manifest (plan file)" }
$line = $line.Replace($old, $Plan)
# as run N34 (postlift.ps1 with -FixedRoots, -NoSightPush, -DrawnGuard, -CacheSurfaces), without its step 9 hook diagnostics
$rim = "-surgeo-dissect-world-rim-near-mm 4 "
if ($line.Split([string[]]@($rim), [System.StringSplitOptions]::None).Count -ne 2) { throw "Unexpected manifest (rim)" }
$line = $line.Replace($rim, "-surgeo-dissect-world-rim-near-mm 0.01 ")
$line += " -surgeo-lap-grasp-verify 1 -surgeo-lap-authored 1 -surgeo-lap-grasp-servo 1 -surgeo-world-snapshot-dir $out/snap -surgeo-world-snapshot-settle 8 -surgeo-static-skin 1"
$line += " -surgeo-lap-stop-on-failure 1 -surgeo-give-sight-mm 0 -surgeo-lap-drawn-guard 1 -surgeo-static-cache-dir D:/SurgeoArchive/cache/staticBake"
if ($More) { $line += " " + $More }
$start = $line.IndexOf("-surgeo-body-splats ")
if ($start -lt 0) { throw "Unexpected manifest" }
$extra = $line.Substring($start)
$mem = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
Write-Output ("memory GB: free {0:N1}, committed {1:N1} of {2:N1}" -f ($mem.AvailableMBytes / 1024), ($mem.CommittedBytes / 1GB), ($mem.CommitLimit / 1GB))
if ($mem.AvailableMBytes -lt 9216 -or ($mem.CommitLimit - $mem.CommittedBytes) / 1GB -lt 14.5) { throw "Insufficient memory headroom" }
Push-Location $tree
try {
    python -I Tools/Regress/regress_run.py $Tag data:cholecystectomy@s1233 nobuild --builds "D:/SurgeoBuilds/$Build" --quick --limit $Limit --ram-min 9 --commit-reserve 1.5 "--extra=$extra"
    Write-Output "runner exit $LASTEXITCODE"
} finally { Pop-Location }
