---
name: kill-processes-by-exact-path
description: On the Surgeo PC, stop only our own run processes, matched by exact path or PID, never by loose command-line words
metadata:
  type: feedback
  modified: 2026-10-16T12:53:10.756Z
---

When stopping a Surgeo test run on the user's PC, match only our own processes: lap_chain_*.ps1 / lap_video2.ps1 by script name, Surgeo.exe and UnityCrashHandler64.exe by the D:\SurgeoBuilds\SurgeoLapChole2\ path, or the player PID. Never match by loose words such as 'ffmpeg'.

**Why:** On 2026-10-16 a filter on 'ffmpeg' also matched the user's steamwebhelper.exe processes (their command lines mention ffmpeg), and they got killed. Steam restarted them by itself, but the user's standing rule is to never kill user processes. The unity.exe MCP processes for SofaUnityProject6 are the user's too.

**How to apply:** Before Stop-Process, list what the filter matches and stop only rows whose path or PID is ours. Related: [[surgeo-pc-workflow]]
