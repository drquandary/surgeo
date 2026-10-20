# Usage: clip_autobake.ps1 TAG  the anatomy baked on a scene's first run: lap appendectomy built, its default field
# folder emptied, played twice with the real-time flags and no -surgeo-lap-field-baked (on with -surgeo-lap-field):
# TAG_1 bakes in the background and runs on the rebuilt fields, TAG_2 runs on the baked ones.
$t = "C:\Users\jeffr\SurgeoTest"
$tag = $args[0]
$done = "$t\clip_autobake_$($tag)_done.txt"
Remove-Item $done -ErrorAction SilentlyContinue
$flags = "-surgeo-step-overlap -surgeo-lap-field -surgeo-lap-field-only -surgeo-lap-field-ahead -surgeo-lap-burst-gather -surgeo-lap-no-physx -surgeo-lap-field-workers 3 -surgeo-lap-field-last -surgeo-perf-loop -surgeo-perf-off LapStaticBoundary,LapBoundaryStep,LapJumpProbe,LapSurfaceProbe,LapToolProbe,GallbladderCensus"
& "$t\unity_run.ps1" "cab$tag" Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine -surgeo-build-path D:\SurgeoBuilds\SurgeoLapAppendectomy -surgeo-scene Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity -surgeo-profile-build
$d = Get-Content "$t\run_cab$($tag)_done.txt"
if (($d -notmatch "^exit 0") -or (Select-String -Path "$t\run_cab$tag.log" -Pattern "error CS|Build Finished, Result: Failure" -Quiet)) { "build failed ($d)" | Out-File -Append $done; exit 1 }
Remove-Item -Recurse -Force D:\SurgeoBuilds\SurgeoLapAppendectomy\anatomy_fields -ErrorAction SilentlyContinue
& "$t\clip_run.ps1" "$($tag)_1" appendectomy nobuild script $flags
"first: $(Get-Content "$t\clip_$($tag)_1_done.txt" -Raw)" | Out-File -Append $done
& "$t\clip_run.ps1" "$($tag)_2" appendectomy nobuild script $flags
"second: $(Get-Content "$t\clip_$($tag)_2_done.txt" -Raw)" | Out-File -Append $done
"all done $(Get-Date)" | Out-File -Append $done
