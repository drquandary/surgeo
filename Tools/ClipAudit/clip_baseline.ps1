# Usage: clip_baseline.ps1 TAG [SEED]  the clip audit baseline: lap chole and lap appendectomy, each scripted and fuzzed
# (seed SEED, default 1), one after the other, with today's best real-time flags (the solver's static fields, step
# overlap, checks off). Runs clip_run.ps1 four times: TAG_chole, TAG_chole_fuzz, TAG_app, TAG_app_fuzz.
# Then bakes both cases' anatomy fields (anatomy_bake.ps1). Writes clip_baseline_TAG_done.txt when all is done.
$t = "C:\Users\jeffr\SurgeoTest"
$tag = $args[0]
$seed = if ($args[1]) { $args[1] } else { "1" }
$done = "$t\clip_baseline_$($tag)_done.txt"
Remove-Item $done -ErrorAction SilentlyContinue
$flags = "-surgeo-step-overlap -surgeo-lap-field -surgeo-lap-field-only -surgeo-lap-field-ahead -surgeo-lap-burst-gather -surgeo-lap-no-physx -surgeo-lap-field-workers 3 -surgeo-lap-field-last -surgeo-perf-loop -surgeo-perf-off LapStaticBoundary,LapBoundaryStep,LapJumpProbe,LapSurfaceProbe,LapToolProbe,GallbladderCensus"
& "$t\clip_run.ps1" "$($tag)_chole" chole build script $flags
"chole script: $(Get-Content "$t\clip_$($tag)_chole_done.txt" -Raw)" | Out-File -Append $done
& "$t\clip_run.ps1" "$($tag)_chole_fuzz" chole nobuild fuzz $seed $flags
"chole fuzz: $(Get-Content "$t\clip_$($tag)_chole_fuzz_done.txt" -Raw)" | Out-File -Append $done
& "$t\clip_run.ps1" "$($tag)_app" appendectomy build script $flags
"appendectomy script: $(Get-Content "$t\clip_$($tag)_app_done.txt" -Raw)" | Out-File -Append $done
& "$t\clip_run.ps1" "$($tag)_app_fuzz" appendectomy nobuild fuzz $seed $flags
"appendectomy fuzz: $(Get-Content "$t\clip_$($tag)_app_fuzz_done.txt" -Raw)" | Out-File -Append $done
& "$t\anatomy_bake.ps1" chole
"chole bake: $(Get-Content "$t\anatomy_bake_chole_done.txt" -Raw)" | Out-File -Append $done
& "$t\anatomy_bake.ps1" appendectomy
"appendectomy bake: $(Get-Content "$t\anatomy_bake_appendectomy_done.txt" -Raw)" | Out-File -Append $done
"all done $(Get-Date)" | Out-File -Append $done
