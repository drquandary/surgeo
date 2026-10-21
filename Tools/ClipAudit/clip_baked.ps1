# Usage: clip_baked.ps1 TAG [SEED] [CASES]  the baked anatomy fields against the baseline: for lap chole and lap appendectomy,
# builds the player, bakes its anatomy fields (anatomy_bake.ps1), then plays it scripted and fuzzed (seed SEED, default
# 1) with the baseline's flags and -surgeo-lap-field-baked. CASES: chole,app (the default), or one, or app,chole.
# Writes clip_baked_TAG_done.txt when all is done. Gate each
# with clip_gate.py clip_TAG_chole\clip_audit.json clip_BASE_chole\clip_audit.json (and _chole_fuzz, _app, _app_fuzz).
$t = "C:\Users\jeffr\SurgeoTest"
$tag = $args[0]
$seed = if ($args[1]) { $args[1] } else { "1" }
$done = "$t\clip_baked_$($tag)_done.txt"
Remove-Item $done -ErrorAction SilentlyContinue
$flags = "-surgeo-step-overlap -surgeo-lap-field -surgeo-lap-field-only -surgeo-lap-field-ahead -surgeo-lap-burst-gather -surgeo-lap-no-physx -surgeo-lap-field-workers 3 -surgeo-lap-field-last -surgeo-perf-loop -surgeo-perf-off LapStaticBoundary,LapBoundaryStep,LapJumpProbe,LapSurfaceProbe,LapToolProbe,GallbladderCensus -surgeo-lap-field-baked $t\anatomy_fields"
$cases = if ($args[2]) { $args[2] -split "," } else { @("chole", "app") }
foreach ($short in $cases) {
  $case = if ($short -eq "app") { "appendectomy" } else { "chole" }
  & "$t\unity_run.ps1" "cbk$($tag)_$short" Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine -surgeo-build-path $(if ($case -eq "appendectomy") { "D:\SurgeoBuilds\SurgeoLapAppendectomy" } else { "D:\SurgeoBuilds\SurgeoLapChole2" }) -surgeo-scene $(if ($case -eq "appendectomy") { "Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity" } else { "Assets/Surgeo/Scenes/FullBodyLapCholecystectomy.unity" }) -surgeo-profile-build
  $d = Get-Content "$t\run_cbk$($tag)_$($short)_done.txt"
  if (($d -notmatch "^exit 0") -or (Select-String -Path "$t\run_cbk$($tag)_$short.log" -Pattern "error CS|Build Finished, Result: Failure" -Quiet)) { "$case build failed ($d)" | Out-File -Append $done; continue }
  & "$t\anatomy_bake.ps1" $case
  "$case bake: $(Get-Content "$t\anatomy_bake_$($case)_done.txt" -Raw)" | Out-File -Append $done
  & "$t\clip_run.ps1" "$($tag)_$short" $case nobuild script $flags
  "$case script: $(Get-Content "$t\clip_$($tag)_$($short)_done.txt" -Raw)" | Out-File -Append $done
  & "$t\clip_run.ps1" "$($tag)_$($short)_fuzz" $case nobuild fuzz $seed $flags
  "$case fuzz: $(Get-Content "$t\clip_$($tag)_$($short)_fuzz_done.txt" -Raw)" | Out-File -Append $done
}
"all done $(Get-Date)" | Out-File -Append $done
