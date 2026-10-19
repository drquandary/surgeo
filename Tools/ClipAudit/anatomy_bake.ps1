# Usage: anatomy_bake.ps1 chole|appendectomy [CELL_M]  bakes the case's anatomy fields with its built player (no build):
#   plays the scene until it is set up, bakes every anatomy mesh signed by winding number, writes
#   anatomy_fields\<scene>\*.bytes and bake_report.json, and quits. Writes anatomy_bake_<case>.log and _done.txt.
$t = "C:\Users\jeffr\SurgeoTest"
$case = $args[0]
$out = if ($case -eq "appendectomy") { "D:\SurgeoBuilds\SurgeoLapAppendectomy" } else { "D:\SurgeoBuilds\SurgeoLapChole2" }
$done = "$t\anatomy_bake_$($case)_done.txt"
Remove-Item $done -ErrorAction SilentlyContinue
$a = @("-screen-fullscreen","0","-screen-width","1280","-screen-height","720","-surgeo-hud","0","-surgeo-demo-surgery","-logFile","$t\anatomy_bake_$case.log","-surgeo-anatomy-bake","$t\anatomy_fields")
if ($args[1]) { $a += @("-surgeo-anatomy-bake-cell",$args[1]) }
$r = Start-Process -FilePath "$out\Surgeo.exe" -ArgumentList $a -PassThru
if (-not $r.WaitForExit(3600000)) { Stop-Process -Id $r.Id -Force; "timeout" | Out-File -Append $done }
"exit $($r.ExitCode) $(Get-Date)" | Out-File -Append $done
