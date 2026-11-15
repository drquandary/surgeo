# Surgeo regression check on the combined project (E:\Surgeo-full, branch main/surgeo-full).
#
#   powershell -ExecutionPolicy Bypass -File E:\Surgeo-full\Tools\Regress\regress.ps1 TAG [cases] [build|nobuild] [accept]
#     cases  : comma list of chole, ct, app (default chole,ct,app)
#     build  : regenerate each scene from its builder, bake splat materials, build the player (default)
#     nobuild: run the players already in D:\SurgeoBuilds\SurgeoFull_<case>
#     accept : lock this run in as the new floor (baseline.json) where it is better; never loosens
#
# Per case: one timing run (no probes, no recording: the real frame cost) and one probe run (tool, surface, jump probes,
# gall bladder census, a still per step), both to the end of the operation. regress.py turns them into numbers and
# fails if any number got worse than baseline.json (with noise slack), including per-step frame medians, inside
# splats (hollow organs) and black pixels in the scope circle (holes, dark wedge).
# Flags come from args_world.txt in this folder (versioned with the code), not from SurgeoTest\dw_args.txt.
# PC sharing: waits while any other pc_busy_*.txt exists, a Surgeo.exe runs or a Unity batch process runs; holds
# C:\Users\jeffr\SurgeoTest\pc_busy_full.txt while it runs and always deletes it at the end.
# Output: D:\SurgeoArchive\regress\TAG\ (logs, stills, regress_<case>_TAG.md, summary.txt).
$u = "C:\Program Files\Unity\Hub\Editor\6000.0.80f1\Editor\Unity.exe"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$p = (Resolve-Path "$here\..\..").Path
$t = "C:\Users\jeffr\SurgeoTest"
$tag = $args[0]; if (-not $tag) { "usage: regress.ps1 TAG [chole,ct,app] [build|nobuild] [accept]"; exit 2 }
$cases = $(if ($args[1]) { $args[1].Split(",") } else { @("chole","ct","app") })
$mode = $(if ($args[2]) { $args[2] } else { "build" })
$accept = ($args[3] -eq "accept")
$od = "D:\SurgeoArchive\regress\$tag"
New-Item -ItemType Directory -Force $od | Out-Null
$sum = "$od\summary.txt"
$busy = "$t\pc_busy_full.txt"
$world = @((Get-Content "$here\args_world.txt" -Raw).Trim().Split(" "))
function Without($list, $flag, $takesValue) {
  $i = [Array]::IndexOf($list, $flag); if ($i -lt 0) { return $list }
  $n = $(if ($takesValue) { 2 } else { 1 })
  return @($list | Select-Object -First $i) + @($list | Select-Object -Skip ($i + $n))
}
$cfg = @{
  chole = @{ scene = "Assets/Surgeo/Scenes/FullBodyLapCholecystectomy.unity"; build = @("-surgeo-lap-case","cholecystectomy"); census = $true; extra = $world }
  ct    = @{ scene = "Assets/Surgeo/Scenes/FullBodyLapCholecystectomy_CT_s1086_body.unity"; build = @("-surgeo-lap-case","cholecystectomy","-surgeo-patient","SampleModels/CtPatients/s1086_body"); census = $true
            extra = $world + @("-surgeo-agent","-surgeo-dissect-world-ct","s1086_body","-surgeo-dissect-world-organs","Liver_(CT","-surgeo-dissect-world-more","Stomach_(CT*+Duodenum_(CT*;Colon_(CT*;Small_bowel_(CT*;Pancreas_(CT*;Spleen_(CT*;Right_kidney_(CT*;Left_kidney_(CT*") }
  app   = @{ scene = "Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity"; build = @("-surgeo-lap-case","appendectomy"); census = $false
            extra = (Without (Without $world "-surgeo-dissect-world-vessels" $false) "-surgeo-dissect-world-bodies" $true) + @("-surgeo-lap-case","appendectomy","-surgeo-dissect-world-main","Appendix","-surgeo-dissect-world-organs",'"Ascending colon"',"-surgeo-dissect-world-more",'"Distal part of ileum;Middle part of ileum;Transverse colon;Rectum"',"-surgeo-dissect-world-bodies","Mesoappendix;Distal_part_of_ileum;Ileocecal_junction","-surgeo-dissect-world-coarse-bodies","Distal_part_of_ileum;Ileocecal_junction") }
}
function Busy {
  if (Get-ChildItem "$t\pc_busy_*.txt" -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne "pc_busy_full.txt" }) { return $true }
  if (Get-Process Surgeo -ErrorAction SilentlyContinue) { return $true }
  if (Get-CimInstance Win32_Process -Filter "Name='Unity.exe'" | Where-Object { $_.CommandLine -match '-batchmode' }) { return $true }
  return $false
}
function RunUnity($log, $argList) {
  $a = @("-batchmode","-projectPath",$p,"-logFile",$log,"-buildTarget","Win64") + $argList
  $r = Start-Process -FilePath $u -ArgumentList $a -PassThru
  $r.WaitForExit()
  Get-CimInstance Win32_Process -Filter "Name='UnityCrashHandler64.exe'" | Where-Object { $_.CommandLine -match "`"$($r.Id)`"" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  return $r.ExitCode
}
function Player($exe, $log, $more, $limit = "30000") {
  $a = @("-screen-fullscreen","0","-screen-width","1280","-screen-height","720","-surgeo-hud","0","-surgeo-demo-surgery","-surgeo-fixed-fps","30","-surgeo-demo-limit",$limit,"-surgeo-quit","-logFile",$log) + $more
  "  args: $($a -join ' ')" | Out-File -Append -Encoding utf8 $sum
  $r = Start-Process -FilePath $exe -ArgumentList $a -PassThru
  if (-not $r.WaitForExit(5400000)) { Stop-Process -Id $r.Id -Force; "  timeout (90 min)" | Out-File -Append -Encoding utf8 $sum }
  "  player exit $($r.ExitCode) $(Get-Date)" | Out-File -Append -Encoding utf8 $sum
}
"regress $tag cases $($cases -join ',') $mode waiting $(Get-Date)" | Out-File -Encoding utf8 $sum
while (Busy) { Start-Sleep 30 }
Start-Sleep 5
while (Busy) { Start-Sleep 30 }
"Consolidation thread: regress.ps1 $tag ($($cases -join ',')) started $(Get-Date)" | Out-File $busy
$worst = 0
try {
  foreach ($c in $cases) {
    $k = $cfg[$c]; if (-not $k) { "unknown case $c" | Out-File -Append -Encoding utf8 $sum; $worst = 1; continue }
    $out = "D:\SurgeoBuilds\SurgeoFull_$c"
    "== $c $(Get-Date)" | Out-File -Append -Encoding utf8 $sum
    if ($mode -eq "build") {
      $e = RunUnity "$od\unity_scene_$c.log" (@("-quit","-executeMethod","Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildLapFromCommandLine") + $k.build)
      "  scene exit $e $(Get-Date)" | Out-File -Append -Encoding utf8 $sum
      if (Select-String -Path "$od\unity_scene_$c.log" -Pattern "error CS" -Quiet) { "  FAIL: compile errors" | Out-File -Append -Encoding utf8 $sum; $worst = 1; break }
      $e = RunUnity "$od\unity_mats_$c.log" @("-quit","-executeMethod","Surgeo.Editor.Tissue.DissectSplatMaterials.BakeFromCommandLine","-surgeo-scene",$k.scene)
      "  mats exit $e $(Get-Date)" | Out-File -Append -Encoding utf8 $sum
      $e = RunUnity "$od\unity_build_$c.log" @("-quit","-executeMethod","Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine","-surgeo-build-path",$out,"-surgeo-scene",$k.scene)
      if (($e -ne 0) -or (Select-String -Path "$od\unity_build_$c.log" -Pattern "error CS|Build Finished, Result: Failure" -Quiet)) { "  FAIL: player build (exit $e)" | Out-File -Append -Encoding utf8 $sum; $worst = 1; continue }
      "  build done $(Get-Date)" | Out-File -Append -Encoding utf8 $sum
    }
    $exe = "$out\Surgeo.exe"
    if (-not (Test-Path $exe)) { "  FAIL: no player $exe" | Out-File -Append -Encoding utf8 $sum; $worst = 1; continue }
    # warm-up: the first run after a build is much slower in the early steps (fs1: chole step 2 100 ms, warm 33 ms)
    Player $exe "$od\lwarm_$c.log" $k.extra "1500"
    Player $exe "$od\lperf_$c.log" $k.extra
    $more = @("-surgeo-lap-tool-check","$od\probe_$c","-surgeo-step-shots","$od\shots_$c") + $(if ($k.census) { @("-surgeo-gb-census") } else { @() })
    New-Item -ItemType Directory -Force "$od\shots_$c" | Out-Null
    Player $exe "$od\lprobe_$c.log" ($more + $k.extra)
    $env:REGRESS_OUT = $od
    $pa = @("$here\regress.py",$c,$tag,"$od\lperf_$c.log","$od\lprobe_$c.log","$od\shots_$c") + $(if ($accept) { @("--accept") } else { @() })
    python @pa | Out-Null
    $rc = $LASTEXITCODE
    "  regress.py exit $rc (0 pass, 1 FAIL, 2 no baseline): $od\regress_${c}_$tag.md" | Out-File -Append -Encoding utf8 $sum
    if ($rc -gt $worst) { $worst = $rc }
  }
} finally {
  Remove-Item $busy -Force -ErrorAction SilentlyContinue
  "done $(Get-Date), worst exit $worst" | Out-File -Append -Encoding utf8 $sum
}
exit $worst
