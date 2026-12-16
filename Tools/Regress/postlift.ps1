param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Tag = ("postlift_" + (Get-Date -Format yyyyMMdd_HHmmss)),
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$ReuseBuild,
    [ValidateRange(6,15)][int]$ThroughStep,
    [ValidateRange(2,10)][int]$ReplayCount,
    [ValidateRange(1,100)][int]$ReplayStrokes,
    [ValidateRange(0,2.5)][double]$ReplayOffsetMm,
    [switch]$ManagedMemoryTrial,
    [switch]$CacheSurfaces,
    [switch]$VerifyCache,
    [switch]$HookTrace,
    [switch]$HookPath,
    [switch]$PoseAudit,
    [switch]$HookWire,
    [switch]$ConnectedStrokes,
    [switch]$ContactPhase,
    [switch]$ContactTracking,
    [switch]$ContactSites,
    [switch]$ContactBend,
    [switch]$ContactDetour,
    [switch]$ContactRetry,
    [switch]$ContactReplan,
    [switch]$DrawnGuard,
    [switch]$NoSightPush,
    [switch]$WireShaftGive,
    [switch]$FixedRoots,
    [switch]$FullRun,
    [switch]$CheckOnly,
    [switch]$ReviewOnly
)
$ErrorActionPreference = "Stop"
Push-Location "$PSScriptRoot/../.."
try {
    if ($ManagedMemoryTrial -and (!$ReuseBuild -or (!$ReplayCount -and $ThroughStep -ne 9))) { throw "ManagedMemoryTrial requires a built player and a step 9 diagnostic" }
    if ($ThroughStep -and $FullRun) { throw "ThroughStep is diagnostic only" }
    if ($ReplayCount -and ($FullRun -or ($ThroughStep -and $ThroughStep -ne 9))) { throw "Replay supports only diagnostic step 9 in this case" }
    if (!$ReplayCount -and ($ReplayStrokes -or $PSBoundParameters.ContainsKey('ReplayOffsetMm'))) { throw "Replay options require -ReplayCount" }
    if ($VerifyCache) { $CacheSurfaces = $true }
    $case = "Tools/Harness/cases/cholecystectomy"
    $plan = "$case/procedure_postlift.json"
    $manifest = Get-Content "$case/frozen_N7.json" -Raw | ConvertFrom-Json
    $out = "D:/SurgeoArchive/regress/$Tag"
    if (!$ReviewOnly) {
        if (Test-Path -LiteralPath $out) { throw "Already exists $out" }
        if ((Resolve-Path $manifest.project).Path -ne (Get-Location).Path) { throw "Wrong checkout" }
        $line = $manifest.player_flags.Replace("rootN7",$Tag).Replace("procedure_expose.json","procedure_postlift.json")
        $line += " -surgeo-lap-grasp-verify 1 -surgeo-lap-authored 1 -surgeo-lap-grasp-servo 1 -surgeo-world-snapshot-dir $out/snap -surgeo-world-snapshot-settle 8 -surgeo-static-skin 1"
        if (!$FullRun) { $line += " -surgeo-lap-stop-on-failure 1" }
        if ($ContactPhase -or $ContactTracking -or $ContactSites -or $ContactBend -or $ContactDetour -or $ContactRetry -or $ContactReplan) { $ConnectedStrokes = $true }
        if ($ContactSites -or $ContactBend -or $WireShaftGive) { $HookWire = $true }
        if ($ConnectedStrokes) { $line += " -surgeo-lap-connected-strokes 1" }
        if ($ContactPhase) { $line += " -surgeo-lap-contact-phase 1" }
        if ($ContactTracking) { $line += " -surgeo-lap-contact-tracking 1" }
        if ($ContactSites) { $line += " -surgeo-lap-contact-sites 1" }
        if ($ContactBend) { $line += " -surgeo-lap-contact-bend 1" }
        if ($ContactReplan) { $line += " -surgeo-lap-contact-replan 1" }
        if ($NoSightPush) { $line += " -surgeo-give-sight-mm 0" }
        if ($DrawnGuard) { $line += " -surgeo-lap-drawn-guard 1" }
        if ($ContactRetry) { $line += " -surgeo-lap-contact-retry 1" }
        if ($ContactDetour) { $line += " -surgeo-lap-contact-detour 1" }
        if ($WireShaftGive) { $line += " -surgeo-wire-shaft-give 1" }
        if ($HookWire) { $HookPath = $true; $line += " -surgeo-lap-hook-wire 1" }
        if ($PoseAudit) { $line += " -surgeo-lap-pose-audit 1" }
        if ($HookPath) { $HookTrace = $true; $line += " -surgeo-lap-hook-path 1" }
        if ($HookTrace) { $line += " -surgeo-lap-hook-trace 1" }
        if ($ThroughStep) { $line += " -surgeo-lap-stop-after-step $ThroughStep" }
        if ($ReplayCount) {
            $line += " -surgeo-lap-replay-step 9 -surgeo-lap-replay-count $ReplayCount"
            if ($ReplayStrokes) { $line += " -surgeo-lap-replay-strokes $ReplayStrokes" }
            if ($PSBoundParameters.ContainsKey("ReplayOffsetMm")) {
                $line += " -surgeo-lap-replay-offset-mm " + $ReplayOffsetMm.ToString([Globalization.CultureInfo]::InvariantCulture)
            }
        }
        if ($CacheSurfaces) { $line += " -surgeo-static-cache-dir D:/SurgeoArchive/cache/staticBake" }
        if ($VerifyCache) { $line += " -surgeo-static-cache-verify 1" }
        $start = $line.IndexOf("-surgeo-body-splats ")
        if ($start -lt 0) { throw "Unexpected manifest" }
        $extra = $line.Substring($start)
        python -I Tools/Regress/frozen_check.py --jobs 6 --plan $plan --flags $line
        if ($LASTEXITCODE) { throw "Scene or plan mismatch" }
        # Validate the baseline above, then explicitly label this one-variable experiment.
        if ($FixedRoots) {
            $original = "-surgeo-dissect-world-rim-near-mm 4 "
            if ($extra.Split([string[]]@($original), [System.StringSplitOptions]::None).Count -ne 2) {
                throw "Expected exactly one 4 mm rim setting in the frozen flags"
            }
            $extra = $extra.Replace($original, "-surgeo-dissect-world-rim-near-mm 0.01 ")
            Write-Warning "Experimental variant, rim-near 0.01 mm instead of the frozen 4 mm. Verify pin displacement from snapshots."
        }
        python -I Tools/Regress/authored_check.py --selftest
        if ($LASTEXITCODE) { throw "Replay self-test failed" }
        $mode = "player"
        $buildTag = $Tag
        if ($ReuseBuild) {
            if ($FullRun) { throw "Use a fresh player for full validation" }
            python -I Tools/Regress/postlift_reuse.py $ReuseBuild $ThroughStep $ReplayCount ([int]$CacheSurfaces.IsPresent) ([int]$HookPath.IsPresent) ([int]$PoseAudit.IsPresent) ([int]$HookWire.IsPresent) ([int]$ConnectedStrokes.IsPresent) ([int]$ContactPhase.IsPresent) ([int]$ContactTracking.IsPresent) ([int]$ContactSites.IsPresent) ([int]$ContactBend.IsPresent) ([int]$ContactDetour.IsPresent) ([int]$WireShaftGive.IsPresent) ([int]$ContactRetry.IsPresent) ([int]$ContactReplan.IsPresent) ([int]$DrawnGuard.IsPresent) ([int]$NoSightPush.IsPresent)
            if ($LASTEXITCODE) { throw "Cannot reuse $ReuseBuild" }
            $mode = "nobuild"
            $buildTag = $ReuseBuild
        }
        Write-Output "Player mode $mode, build folder D:/SurgeoBuilds/$buildTag"
        if ($CheckOnly) { Write-Output "Preflight only. Memory checked at launch."; return }
        $mem = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
        $guard = @()
        if ($ManagedMemoryTrial) {
            # N18 peaked at 10.12 GiB. N21 with the wire hook peaked at 12.97 GiB.
            # Round up the measured peak and retain the 1.5 GiB player reserve.
            $requiredCommit = if ($HookWire) { 14.5 } else { 12.0 }
            $freeCommit = ($mem.CommitLimit - $mem.CommittedBytes) / 1GB
            $freeDisk = (Get-PSDrive C).Free / 1GB
            Write-Output ("Diagnostic memory available in GiB, RAM {0:N1}, commit {1:N1}, C drive {2:N1}" -f ($mem.AvailableMBytes / 1024), $freeCommit, $freeDisk)
            if (!(Get-CimInstance Win32_ComputerSystem).AutomaticManagedPagefile -or $freeDisk -lt 12.0 -or $freeCommit -lt $requiredCommit -or $mem.AvailableMBytes -lt 9216) {
                throw "Managed diagnostic requires automatic paging, 9 GiB free RAM, $requiredCommit GiB free commit and 12 GiB free disk. Available GiB RAM $([math]::Round($mem.AvailableMBytes/1024,1)), commit $([math]::Round($freeCommit,1)), disk $([math]::Round($freeDisk,1)). See Tools/Regress/memory_report.ps1"
            }
            $guard = @("--commit-reserve","1.5")
        } elseif (!$mem.CommitLimit -or $mem.CommittedBytes/1GB -ge 46.5 -or ($mem.CommitLimit-$mem.CommittedBytes)/1GB -lt 15.3 -or $mem.AvailableMBytes -lt 9216) { throw "Insufficient memory headroom" }
        python -I Tools/Regress/regress_run.py $Tag data:cholecystectomy@s1233 $mode --builds "D:/SurgeoBuilds/$buildTag" --quick --limit 2400 --ram-min 9 @guard "--extra=$extra"
        $runExit = $LASTEXITCODE
    }
    python -I Tools/Regress/postlift_review.py $out
    if ($LASTEXITCODE) { throw "Incomplete or blocked procedure. See $out" }
    if (!$ReviewOnly -and $runExit) { throw "Runner exit $runExit" }
} finally {
    Pop-Location
}
