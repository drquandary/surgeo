---
name: surgery-agent-runner
description: Runner that plays a written procedure (ProcedureScript) in the lap sim: files, flags, verbs, case hooks, csc compile check, run ag4
metadata:
  type: project
  modified: 2026-11-12T17:35:05.079Z
---

Thread "Build better robotic surgery agent", 2026-11-12. Goal: any surgery from a description (data), not a new C# script. See [[surgery-agent-planner]], [[agent-camera-world]].

**Files** (worktree D:\SurgeoWork\Surgeo-agent2, branch surgery-agent-2; sources kept in /mnt/project-files/agent/pc/wt3/):
- Core/Tissue/ProcedureScript.cs: ProcedureScript, ProcedureScriptStep (NOT ProcedureStep: Surgeo.Demo already has one), ProcedureAction, ProcedureInventory; Validate(inv). divide_sheet also counts as "divided" for Frees.
- SurgeryDemo/Procedures/LapSurgeonBase.Plan.cs (partial): PlanLoad, RunPlan, PlanAct (verbs grasp, retract, release, divide_sheet, clip/ligate, divide, dissect_off, bag, suction, look, effect), PlanPort (free port the tool fits; shaft clear; narrowest; furthest off the camera line), PlanNow, PlanFollowTip (camera between target and working tip within 5 cm).
- Case hooks (virtual): PlanInventory, PlanBuiltIn, PlanFind, PlanTool, PlanEffect, PlanAccess, PlanFirstStep, PlanClip, PlanThrough, PlanDivided, PlanBedFreed, PlanBag. LapCholeSurgeon implements them (clip, bag, bed stay case hardware; BagOut/AfterDuct/AfterArtery shared with the old script).
- Flags: -surgeo-agent-plan (play the description; falls back to the script if not playable), -surgeo-agent-plan-file X.json, -surgeo-agent-plan-dump FOLDER (inventory.json + procedure.json, the input for an AI writer), -surgeo-agent-plan-no-follow.
- LapDirector: per-step "the picture is filled by: organ %" tally (21 rays every 6th frame) in the "Scope sight in" log line.

**Compile check without Unity**: C:\Users\jeffr\SurgeoTest\agent2_csc.ps1 compiles SurgeryDemo sources with Unity's own csc against Library\ScriptAssemblies in about 20 s (new Core files must be listed in it). Use before every build; it caught a name clash. agent2_put3.ps1 copies agent_stage\wt3 into the worktree and runs it.

**Runs**: ag4 = build + recorded run with -surgeo-agent-plan (launcher agent2_all4.ps1), started 2026-11-12 12:34 PC time. Compare with ag3 (script, same base 2f2b1104). Not merged with dissectible-splats 83eed10a yet.

- ag4 result: played, but 3 of 19 actions skipped: the pouch grasper took the 10 mm port (5 mm port line "through tissue"), so clip applier and bag had no port. Fix: PlanKeepFree (a grasper leaves the only port a later tool fits), divide refused without clips, bag refused while attached, "NOT DONE" list.
- ag5 (fix): 19 of 19 actions done. Gate FAIL like ag3: soft in organ 260 (ag3 222), behind lining 283 (270), drawn jumps 333.
- User 2026-11-12 1:26 PM on the ag3 video: tools pass through the liver edge in steps 10 and 12 ("never supposed to do that"); gall bladder neck shreds; yellow sheet blotchy (last two: organs thread). Cause on my side: tool paths checked meshes/old soft bodies, not particles. LapSurgeonBase.World.cs (ToolClear in Way(), WorldShaftIn in PlanPort, per-step "Shafts in particle tissue" log; -surgeo-tools-no-world) in run ag6 (launcher agent2_all6.ps1). Still open: Blocked plans go straight; need lift/retract first or port change.

**Offline**: /mnt/project-files/agent/offline_proc/Program.cs holds lap chole and lap appendectomy as descriptions; 10 checks pass. Appendectomy binding in LapSurgeon.cs (ligate with endoloops, sealer bites, ileum grasp over several bodies) is not written yet.

**Not done**: AI writer (needs an LLM call; plan: prompt = verbs table + inventory.json, Validate, retry with the errors), appendectomy hooks, generic clip/bag (still case code).
