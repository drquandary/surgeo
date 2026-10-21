# Usage: clip_run.ps1 TAG chole|appendectomy [build|nobuild] [fuzz SEED|script] [extra player args, space separated]
#   Builds the case's player (unless nobuild) and plays it with the clip audit on (-surgeo-clip-audit), checks off
#   otherwise. "script" plays the scripted procedure; "fuzz SEED" plays it until the case's own steps begin, then
#   drives every instrument on seeded random paths (-surgeo-fuzz). Game time is fixed at 1/30 s a frame.
#   Writes clip_TAG.log and clip_TAG\clip_audit.json and .csv; gate with
#   python Surgeo\Tools\ClipAudit\clip_gate.py clip_TAG\clip_audit.json [clip_BASE\clip_audit.json]
$t = "C:\Users\jeffr\SurgeoTest"
$tag = $args[0]; $case = $args[1]
$scene = if ($case -eq "appendectomy") { "Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity" } else { "Assets/Surgeo/Scenes/FullBodyLapCholecystectomy.unity" }
$out = if ($case -eq "appendectomy") { "D:\SurgeoBuilds\SurgeoLapAppendectomy" } else { "D:\SurgeoBuilds\SurgeoLapChole2" }
$done = "$t\clip_$($tag)_done.txt"
Remove-Item $done -ErrorAction SilentlyContinue
# A player from the folder still running (the crash handler that outlives each run does not count): waited for a minute.
function Players { Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like "$out\*" -and $_.Name -ne "UnityCrashHandler64.exe" } }
for ($i = 0; $i -lt 30 -and (Players); $i++) { Start-Sleep -Seconds 2 }
if (Players) { "failed: a player from $out is still running" | Out-File $done; exit 1 }
if ($args[2] -ne "nobuild") {
  & "$t\unity_run.ps1" "cb$tag" Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine -surgeo-build-path $out -surgeo-scene $scene -surgeo-profile-build
  $d = Get-Content "$t\run_cb$($tag)_done.txt"
  if (($d -notmatch "^exit 0") -or (Select-String -Path "$t\run_cb$tag.log" -Pattern "error CS|Build Finished, Result: Failure" -Quiet)) { "failed at build ($d)" | Out-File $done; exit 1 }
  "build done $(Get-Date)" | Out-File -Append $done
}
$a = @("-screen-fullscreen","0","-screen-width","1280","-screen-height","720","-surgeo-hud","0","-surgeo-demo-surgery","-surgeo-fixed-fps","30","-surgeo-demo-limit","14400","-surgeo-quit","-logFile","$t\clip_$($tag).log","-surgeo-clip-audit","$t\clip_$tag")
if ($args[3] -eq "fuzz") { $a += @("-surgeo-fuzz",$args[4]); $rest = 5 } else { $rest = 4 }
if ($args[$rest]) { $a += ($args[$rest] -split " ") }
$r = Start-Process -FilePath "$out\Surgeo.exe" -ArgumentList $a -PassThru
if (-not $r.WaitForExit(18000000)) { Stop-Process -Id $r.Id -Force; "timeout" | Out-File -Append $done }
Get-CimInstance Win32_Process -Filter "Name='UnityCrashHandler64.exe'" | Where-Object { $_.ExecutablePath -like "$out\*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
"run done $(Get-Date)" | Out-File -Append $done
