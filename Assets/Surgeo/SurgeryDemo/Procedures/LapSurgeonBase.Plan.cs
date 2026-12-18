using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>What a case binds to a structure's name in a procedure description (<see cref="ProcedureStructure"/>).</summary>
    public sealed class PlanStructure
    {
        public string Name = "";
        public LayeredTissueBody Tissue;
        /// <summary>Its centre line at rest (patient space) and the part of that line it covers (shares of the line).</summary>
        public Vector3[] Line = Array.Empty<Vector3>();
        public float From, To = 1f;
        /// <summary>How its centre is found among its particles: the slab's half width across the line and the reach from the rest point (m).</summary>
        public float HalfWidth = 0.003f, Reach = 0.012f;
        public float GrabRadius = 0.007f;
        /// <summary>A soft body that is not layered tissue (taken hold of only), when Tissue is null.</summary>
        public SoftBodyObject Body;
        public SoftBodyObject Soft => Tissue != null ? Tissue.Body : Body;
        /// <summary>Option C: the structure as the particle world holds it alone (a WorldTissue made from data); its verbs
        /// go to PlanActWorld and nothing old is bound.</summary>
        public ITissue World;
        /// <summary>A tube divided across: the blade's half length (m) and its sweeps.</summary>
        public float CutHalf = 0.004f;
        public int CutSteps = 18;
        /// <summary>A sheet's named lines to divide it along (rest points, patient space).</summary>
        public readonly Dictionary<string, Vector3[]> Lines = new Dictionary<string, Vector3[]>();
        /// <summary>An organ on a bed: the side its bed lies on (patient space), and how far its holders draw it away after each stroke (patient space, m).</summary>
        public Vector3 BedSide = new Vector3(0f, 0.6f, 0.8f);
        public Vector3 StrokeDraw;
        public float Share(float t) => From + (To - From) * Mathf.Clamp01(t);
    }

    /// <summary>
    /// The runner of written procedures ("-surgeo-agent-plan"): plays a <see cref="ProcedureScript"/> on the case's
    /// anatomy. The description says what is done to what with which tool; the runner chooses the port for each tool
    /// (it fits the cannula, its shaft reaches the place clear of the soft bodies, away from the camera's line), where
    /// the tip goes (the structures as they lie now), where the camera looks (the place of the action, then between
    /// it and the working tip) and when a tool comes out. The case binds names to its structures, tools and effects
    /// and does what is its own hardware (the clip, the bag, the bed). "-surgeo-agent-plan-file path": a description
    /// from a JSON file instead of the case's own; "-surgeo-agent-plan-dump folder": writes the case's inventory and
    /// its own description there as JSON (what a writer of descriptions is given).
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        public static readonly bool PlanOn = SurgeoCommandLine.Has("-surgeo-agent-plan");
        static readonly bool PlanFollow = !SurgeoCommandLine.Has("-surgeo-agent-plan-no-follow");

        protected virtual ProcedureInventory PlanInventory() => null;
        protected virtual ProcedureScript PlanBuiltIn() => null;
        protected virtual PlanStructure PlanFind(string name) => null;
        protected virtual LapInstrument PlanTool(string name) => null;
        /// <summary>A named change of the scene. The base knows "table_tilt" (the scene's table tilt blend, over 6 s); cases add their own.</summary>
        protected virtual IEnumerator PlanEffect(string name)
        {
            if (name == "table_tilt" && Director != null && Director.TableTilt != null)
            {
                MeshBlend tilt = Director.TableTilt;
                float w0 = tilt.Weight, t0 = Time.time;
                while (Time.time - t0 < 6f) { float s = Mathf.Clamp01((Time.time - t0) / 6f); tilt.SetWeight(Mathf.Lerp(w0, 1f, s * s * (3f - 2f * s))); yield return null; }
                tilt.SetWeight(1f);
            }
            else if (PlanDataMoves && Director != null)
            {
                // -surgeo-data-moves 1 (default off): an organ move of the scene by its label (a data case's Moves, built with the same
                // switch), eased in over 6 s like the tilt: the freed colon falls away from the field (the case's WANTED.md item 6).
                MeshBlend move = null;
                foreach (MeshBlend m in Director.Moves) if (m != null && string.Equals(m.Label, name, StringComparison.OrdinalIgnoreCase)) { move = m; break; }
                if (move == null) { Debug.LogWarning("[Surgeo] Plan: effect '" + name + "': no organ move of that label in the scene; nothing moves."); yield break; }
                float w0 = move.Weight, t0 = Time.time;
                while (Time.time - t0 < 6f) { float s = Mathf.Clamp01((Time.time - t0) / 6f); move.SetWeight(Mathf.Lerp(w0, 1f, s * s * (3f - 2f * s))); yield return null; }
                move.SetWeight(1f);
                if (Director.Clearance != null) Director.Clearance.Invalidate();
                Debug.Log("[Surgeo] Plan: organ move '" + name + "' done (" + move.Entries.Count + " parts).");
            }
        }
        /// <summary>"-surgeo-data-moves 1" (default off): PlanEffect runs the scene's organ moves by label.</summary>
        static readonly bool PlanDataMoves = SurgeoCommandLine.RawValue("-surgeo-data-moves") == "1";
        /// <summary>The working ports go in (the steps before the description's first); returns through its last step's Done.</summary>
        protected virtual IEnumerator PlanAccess()
        {
            Enter(5);
            // The wide port waits for the tool that first needs it (sited then, PlanPort); the others go in now.
            int wide = PlanSiting ? PlanWidePort() : -1;
            for (int i = 0; i < WorkingPorts.Length; i++) if (i != wide) yield return PlaceWorkingPort(i, 2.4f, null);
            Done("05_working_ports");
        }
        /// <summary>The step number (of Titles) of the description's first step.</summary>
        protected virtual int PlanFirstStep => 6;
        /// <summary>One clip across a tube at share t of its line (the case's clip and tie).</summary>
        protected virtual IEnumerator PlanClip(PlanStructure s, float t, LapInstrument applier, Trocar port) { yield break; }
        /// <summary>True once the tube is in two (null: one pass).</summary>
        protected virtual Func<bool> PlanThrough(PlanStructure s) => null;

        readonly List<int> _planPieces = new List<int>();

        /// <summary>
        /// The case's own test, else any layered tissue's: in two pieces or more (LayeredTissueModel.CountPieces), so a
        /// structure no case code knows (a procedure from data for a new surgery) is cut until it is through.
        /// </summary>
        Func<bool> PlanThroughOf(PlanStructure s)
        {
            Func<bool> own = PlanThrough(s);
            if (own != null) return own;
            LayeredTissueModel model = s != null && s.Tissue != null ? s.Tissue.Model : null;
            if (model == null) return null;
            return () => model.CountPieces(_planPieces) >= 2;
        }
        /// <summary>After a tube is divided (what goes with what; the scissors are out again).</summary>
        protected virtual IEnumerator PlanDivided(PlanStructure s, LapInstrument scissors, Trocar port) { yield break; }
        /// <summary>The organ is off its bed up to this share of its line.</summary>
        protected virtual void PlanBedFreed(PlanStructure s, float share) { }
        /// <summary>The specimen into the bag and out (the case's bag; it lets go of the holding graspers itself).</summary>
        protected virtual IEnumerator PlanBag(PlanStructure s, LapInstrument bag, Trocar port) { yield break; }

        readonly Dictionary<LapInstrument, int> _planOwners = new Dictionary<LapInstrument, int>();
        LapInstrument _planTool;
        Vector3 _planTarget;
        ProcedureInventory _planInv;
        readonly List<ProcedureAction> _planFlat = new List<ProcedureAction>();
        readonly HashSet<string> _planClosed = new HashSet<string>(), _planDivided = new HashSet<string>();
        readonly List<string> _planFailed = new List<string>();

        void PlanFail(ProcedureAction x, string why)
        {
            string what = x.Verb + (string.IsNullOrEmpty(x.Tool) ? "" : " with " + x.Tool) + (string.IsNullOrEmpty(x.Structure) ? "" : " on " + x.Structure) + ": " + why;
            _planFailed.Add(what);
            Debug.LogWarning("[Surgeo] Plan: NOT DONE: " + what);
            ClipSeenNoteFail(x, why);      // -surgeo-lap-clip-seen 1: a clip or cut not done counted for the self-check (w)
        }

        bool PlanFits(LapInstrument tool, Trocar p) => p != null && p.Diameter - 2f * tool.ShaftRadius >= -0.0006f;

        /// <summary>
        /// The ports a grasper about to take hold must leave free: while it holds (until its release), each tool the
        /// description still calls for that fits one working port only needs that port (the clip applier and the bag
        /// need the 10 mm port: a grasper that took it left no way in for them, run ag4).
        /// </summary>
        HashSet<Trocar> PlanKeepFree(ProcedureAction grasp, bool others = true)
        {
            var keep = new HashSet<Trocar>();
            int at = _planFlat.IndexOf(grasp);
            for (int j = at + 1; at >= 0 && j < _planFlat.Count; j++)
            {
                ProcedureAction y = _planFlat[j];
                if (y.Verb == "release" && y.Tool == grasp.Tool) break;
                LapInstrument t = string.IsNullOrEmpty(y.Tool) ? null : PlanToolOf(y.Tool);
                if (t == null || y.Tool == grasp.Tool || t.Port != null) continue;
                Trocar only = null;
                int fits = 0;
                foreach (Trocar p in WorkingPorts) if (PlanFits(t, p)) { fits++; only = p; }
                if (fits == 1) keep.Add(only);
            }
            // A grasper that takes hold later, before this one lets go, needs a port outside what it must keep free
            // itself: where one port only is left for it, this grasper leaves that one too (in the appendectomy the
            // grasper for the ileum took the 5 mm port, the one for the appendix then the 12 mm port, and the bag had
            // no way in).
            for (int j = at + 1; others && at >= 0 && j < _planFlat.Count; j++)
            {
                ProcedureAction y = _planFlat[j];
                if (y.Verb == "release" && y.Tool == grasp.Tool) break;
                if (y.Verb != "grasp" || y.Tool == grasp.Tool) continue;
                LapInstrument t = PlanToolOf(y.Tool);
                if (t == null || t.Port != null) continue;
                HashSet<Trocar> theirs = PlanKeepFree(y, false);
                Trocar only = null;
                int fits = 0;
                foreach (Trocar p in WorkingPorts) if (PlanFits(t, p) && !theirs.Contains(p)) { fits++; only = p; }
                if (fits == 1) keep.Add(only);
            }
            return keep;
        }

        /// <summary>The hold owner of a grasper in a played description.</summary>
        protected int PlanOwner(LapInstrument tool)
        {
            if (!_planOwners.TryGetValue(tool, out int o)) _planOwners[tool] = o = GrabOwnerIds.Next();
            return o;
        }

        /// <summary>The graspers that hold the body now, with their ports.</summary>
        protected List<LapInstrument> PlanHolders(SoftBodyObject body)
        {
            var list = new List<LapInstrument>();
            var held = new List<SoftBodyObject>();
            foreach (LapInstrument i in Tools)
            {
                if (i == null || i.Port == null) continue;
                HeldBy(i, held);
                if (held.Contains(body)) list.Add(i);
            }
            return list;
        }

        /// <summary>The camera looks between the action's place and the working tip while the tip is within 5 cm of it.</summary>
        void PlanFollowTip()
        {
            if (!PlanFollow || _planTool == null || _planTool.Port == null || _planTool.Tip == null) return;
            Vector3 tip = _planTool.Tip.position;
            if ((tip - _planTarget).sqrMagnitude > 0.05f * 0.05f) return;
            _aimGoal = Vector3.Lerp(_planTarget, tip, 0.4f);
        }

        /// <summary>The description to play, checked against the case's inventory; null (with the reasons logged) when there is none or it is not playable.</summary>
        protected ProcedureScript PlanLoad()
        {
            ProcedureInventory inv = PlanInventoryOf();
            if (inv == null) { Debug.LogWarning("[Surgeo] Plan: this case gives no inventory; its own script plays."); return null; }
            PullBenchInventory(inv);      // -surgeo-lap-pull-bench 1 (LapSurgeonBase.PullBench.cs): the bench's two effects
            ProcedureScript script = PlanBuiltIn();
            string dump = SurgeoCommandLine.RawValue("-surgeo-agent-plan-dump");
            if (!string.IsNullOrEmpty(dump))
            {
                try
                {
                    System.IO.Directory.CreateDirectory(dump);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dump, "inventory.json"), JsonUtility.ToJson(inv, true));
                    if (script != null) System.IO.File.WriteAllText(System.IO.Path.Combine(dump, "procedure.json"), JsonUtility.ToJson(script, true));
                    Debug.Log("[Surgeo] Plan: inventory and description written to " + dump + ".");
                }
                catch (Exception e) { Debug.LogWarning("[Surgeo] Plan: could not write to " + dump + ": " + e.Message); }
            }
            string file = SurgeoCommandLine.RawValue("-surgeo-agent-plan-file");
            if (!string.IsNullOrEmpty(file))
            {
                try { script = JsonUtility.FromJson<ProcedureScript>(System.IO.File.ReadAllText(file)); Debug.Log("[Surgeo] Plan: description read from " + file + "."); }
                catch (Exception e) { Debug.LogWarning("[Surgeo] Plan: could not read " + file + ": " + e.Message); return null; }
            }
            if (script == null) { Debug.LogWarning("[Surgeo] Plan: no description; the case's own script plays."); return null; }
            List<string> bad = script.Validate(inv);
            foreach (string b in bad) Debug.LogWarning("[Surgeo] Plan: not playable: " + b);
            if (bad.Count > 0) return null;
            // Every name bound by the case.
            foreach (ProcedureStructure st in inv.Structures) if (PlanFindOf(st.Name) == null) { Debug.LogWarning("[Surgeo] Plan: the scene has no '" + st.Name + "'."); bad.Add(st.Name); }
            foreach (ProcedureScriptStep step in script.Steps)
                foreach (ProcedureAction x in step.Actions)
                    if (!string.IsNullOrEmpty(x.Tool) && PlanToolOf(x.Tool) == null) { Debug.LogWarning("[Surgeo] Plan: the scene has no tool '" + x.Tool + "'."); bad.Add(x.Tool); }
            if (bad.Count > 0) return null;
            int actions = 0;
            foreach (ProcedureScriptStep step in script.Steps) actions += step.Actions.Length;
            _planInv = inv;
            Debug.Log("[Surgeo] Plan: playing '" + script.Name + "' from its description: " + script.Steps.Length + " steps, " + actions + " actions.");
            return script;
        }

        /// <summary>Plays the description: the opening, the working ports, its steps, the closing.</summary>
        protected IEnumerator RunPlan(ProcedureScript script)
        {
            _planFlat.Clear(); _planClosed.Clear(); _planDivided.Clear(); _planFailed.Clear(); _worldThroughSeen.Clear();
            _worldClipShares.Clear(); _worldClipCentres.Clear(); _worldCutTimedOut = false;   // a replay in the same instance starts with no clips and no stalled world
            foreach (ProcedureScriptStep step in script.Steps) _planFlat.AddRange(step.Actions);
            if (AuthoredOn) AuthoredBind(script);      // -surgeo-lap-authored 1 (LapSurgeonBase.Authored.cs)
            int stopAfter = Mathf.RoundToInt(ArgN("-surgeo-lap-stop-after-step"));
            if (!ReplayConfigure(script, stopAfter)) yield break;
            yield return OpenAbdomen();
            yield return PlanAccess();
            PlanPortsAtStart();
            int index = PlanFirstStep;
            foreach (ProcedureScriptStep step in script.Steps)
            {
                Enter(index);
                if (Phase != step.Title) Debug.Log("[Surgeo] Plan: step " + index + " of the description: " + step.Title);
                bool repeat = index == _replayStep;
                if (SnapshotOn) yield return SnapshotTake(index, step.Title, "start", repeat);
                int trials = repeat ? _replayCount : 1;
                try
                {
                    for (int trial = 1; trial <= trials; trial++)
                    {
                        if (repeat)
                        {
                            if (trial > 1) yield return null; // let the prior milestone finish its frame
                            if (!ReplayBegin(step, index, trial)) yield break;
                        }
                        for (int a = 0; a < step.Actions.Length; a++)
                        {
                            if (ReplayStrokeLimitReached) break;
                            ProcedureAction x = step.Actions[a];
                            bool keep = a + 1 < step.Actions.Length && !string.IsNullOrEmpty(x.Tool) && step.Actions[a + 1].Tool == x.Tool;
                            float t0 = Time.time;
                            int failedBefore = _planFailed.Count;
                            if (GraspVerifyOn && GraspVerifySkips(x)) { }      // -surgeo-lap-grasp-verify 1: not played (NOT DONE logged; LapSurgeonBase.GraspVerify.cs)
                            else
                            {
                            if (PortSiteClearOn) yield return PortSiteBefore(x);     // -surgeo-lap-port-site-clear (LapSurgeonBase.PortSite.cs)
                            if (ExposeOn) yield return ExposeBefore(x);     // -surgeo-lap-expose (LapSurgeonBase.Expose.cs)
                            if (SnapshotOn && x.Verb == "grasp" && AuthoredPoseOf(x) != null)
                                yield return SnapshotTake(index, step.Title, "grasp_" + a.ToString("00"));
                            yield return PlanAct(x, keep);
                            if (ExposeOn) yield return ExposeAfter(x);
                            }
                            // a failed action leaves nothing in a port: its tool is withdrawn (and the port is free for the next action) unless it holds tissue
                            if (_planFailed.Count > failedBefore && !string.IsNullOrEmpty(x.Tool))
                            {
                                LapInstrument stuck = PlanToolOf(x.Tool);
                                if (stuck != null && stuck.Port != null && HoldsAnything(stuck))
                                    Debug.Log("[Surgeo] Plan: " + stuck.name + " left in " + stuck.Port.Label + ": it holds tissue (failed " + x.Verb + (string.IsNullOrEmpty(x.Structure) ? "" : " on " + x.Structure) + ").");
                                else if (stuck != null && stuck.Port != null)
                                {
                                    string portName = stuck.Port.Label;
                                    yield return Withdraw(stuck, 1.6f);
                                    Debug.Log("[Surgeo] Plan: withdrew " + stuck.name + " from " + portName + " after the failed action (" + x.Verb + (string.IsNullOrEmpty(x.Structure) ? "" : " on " + x.Structure) + ").");
                                }
                            }
                            _planTool = null;
                            Debug.Log("[Surgeo] Plan: " + x.Verb + (string.IsNullOrEmpty(x.Tool) ? "" : " with " + x.Tool) + (string.IsNullOrEmpty(x.Structure) ? "" : " on " + x.Structure) + (string.IsNullOrEmpty(x.Effect) ? "" : " " + x.Effect) + " done in " + (Time.time - t0).ToString("0.0") + " s.");
                        }
                        string suffix = trial == 1 ? "" : "_replay_" + trial.ToString("00");
                        if (SnapshotOn) yield return SnapshotTake(index, step.Title, trial == 1 ? "end" : suffix.Substring(1) + "_end");
                        if (repeat && _replaySnapshotFailed) { ReplayAbort("end snapshot failed"); yield break; }
                        Done(Tag(index, Slug(step.Title)) + suffix);
                        if (repeat) ReplayEnd(index, trial);
                    }
                }
                finally
                {
                    if (repeat) ReplayRelease();
                }
                if (repeat)
                {
                    Debug.Log("[Surgeo] Plan: partial run stopped after checkpoint trials at step " + index + ".");
                    yield break;
                }
                if (_planFailed.Count > 0 && Arg1("-surgeo-lap-stop-on-failure"))
                {
                    Debug.LogWarning("[Surgeo] Plan: partial run stopped at failed step " + index + " after recording its end state.");
                    yield break;
                }
                if (stopAfter > 0 && index == stopAfter)
                {
                    Debug.Log("[Surgeo] Plan: partial run stopped after requested step " + index + ".");
                    yield break;
                }
                index++;
            }
            Debug.Log("[Surgeo] Plan: '" + script.Name + "' played: " + (_planFlat.Count - _planFailed.Count) + " of " + _planFlat.Count + " actions done" + (_planFailed.Count > 0 ? "; not done: " + string.Join(" | ", _planFailed) : "") + ".");
            ScriptedMoveTotal();      // -surgeo-selfcheck-scripted-moves 1
            PlanChecks();
            yield return CloseAbdomen(index, index + 1, index + 2);
        }

        /// <summary>
        /// The generic checks of a played description (Phase 4c), for any surgery: each structure it divided is in two
        /// pieces or more; each that needs closing was closed before it was divided; each structure cut that the
        /// description never set out to cut (collateral damage: incisions in it); the specimen bagged only once free.
        /// One line each, then a total line regress.py reads.
        /// </summary>
        /// <summary>A rest point (world) where the tissue round it has taken it: the point plus the mean move of the body's
        /// particles whose rest lies within radius. Unlike CurrentNear (the mean of their places), a point past a sheet's edge
        /// stays past it.</summary>
        static Vector3 MovedWith(SoftBodyObject body, Vector3 restWorld, float radius)
        {
            if (body == null || body.State == null) return restWorld;
            SoftBodyState st = body.State;
            Matrix4x4 m = body.SimToWorld;
            Vector3 sum = Vector3.zero; int n = 0; float r2 = radius * radius;
            for (int i = 0; i < st.ParticleCount; i++)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(st.RestPositions[i]));
                if ((rest - restWorld).sqrMagnitude > r2) continue;
                sum += body.GetParticleWorldPosition(i) - rest; n++;
            }
            return n > 0 ? restWorld + sum / n : restWorld;
        }

        /// <summary>True for a sheet whose division must part it (ProcedureStructure.Through).</summary>
        bool PlanThroughSheet(string name)
        {
            if (_planInv != null) foreach (ProcedureStructure st in _planInv.Structures) if (st.Name == name) return st.Through;
            return false;
        }

        void PlanChecks()
        {
            var meant = new HashSet<string>();
            foreach (ProcedureAction x in _planFlat)
                if ((x.Verb == "divide" || x.Verb == "staple" || x.Verb == "divide_sheet" || x.Verb == "dissect_off") && !string.IsNullOrEmpty(x.Structure)) meant.Add(x.Structure);
            int notThrough = 0, unclosed = 0, collateral = 0, checkedN = 0;
            if (_planInv != null)
                foreach (ProcedureStructure st in _planInv.Structures)
                {
                    PlanStructure s = PlanFindOf(st.Name);
                    LayeredTissueModel model = s != null && s.Tissue != null ? s.Tissue.Model : null;
                    int pieces = model != null ? model.CountPieces(_planPieces) : (s != null && s.World != null ? s.World.Pieces() : -1);
                    int incisions = model != null ? model.Incisions.Count : (s != null && s.World != null && _worldCuts.TryGetValue(st.Name, out int wc) ? wc : 0);
                    bool divided = _planDivided.Contains(st.Name);
                    var notes = new List<string>();
                    string worldNumbers = "";
                    bool worldThrough = s != null && s.World != null ? WorldThroughSeen(st.Name, out worldNumbers) : true;
                    foreach (ProcedureAction x in _planFlat)
                        if ((x.Verb == "divide" || x.Verb == "staple" || (x.Verb == "divide_sheet" && st.Through)) && x.Structure == st.Name && divided && pieces >= 0
                            && (s != null && s.World != null ? !worldThrough : pieces < 2)) { notThrough++; notes.Add("divided but in one piece" + (worldNumbers.Length > 0 ? " (" + worldNumbers + ")" : "")); break; }
                    if (divided && st.NeedsClosure && !_planClosed.Contains(st.Name)) { unclosed++; notes.Add("divided without its clips or ties"); }
                    if (!meant.Contains(st.Name) && incisions > 0) { collateral++; notes.Add(incisions + " incisions it was not meant to have"); }
                    checkedN++;
                    Debug.Log("[Surgeo] Plan check: '" + st.Name + "': " + (pieces >= 0 ? pieces + " pieces, " + incisions + " incisions" : "not layered tissue") + (divided ? ", divided" : "") + (_planClosed.Contains(st.Name) ? ", closed" : "") + (notes.Count > 0 ? "; " + string.Join("; ", notes) : "; ok") + ".");
                }
            Debug.Log("[Surgeo] Plan check total: " + checkedN + " structures, actions not done " + _planFailed.Count + ", divided but not through " + notThrough + ", divided unclosed " + unclosed + ", cut by mistake " + collateral + ".");
        }

        static string Slug(string title)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in title.ToLowerInvariant())
            {
                if (sb.Length >= 28) break;
                if (c >= 'a' && c <= 'z' || c >= '0' && c <= '9') sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            }
            return sb.ToString().TrimEnd('_');
        }

        // ------------------------------------------------------------------ where things are

        /// <summary>The rest point (patient space) and the line's direction at arc share t of a line.</summary>
        protected static Vector3 PlanRest(Vector3[] line, float t, out Vector3 dir)
        {
            dir = Vector3.forward;
            if (line.Length == 0) return Vector3.zero;
            if (line.Length == 1) return line[0];
            var arc = new float[line.Length];
            for (int i = 1; i < line.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(line[i - 1], line[i]);
            float d = Mathf.Clamp01(t) * arc[line.Length - 1];
            for (int i = 1; i < line.Length; i++)
            {
                if (arc[i] < d && i < line.Length - 1) continue;
                dir = (line[i] - line[i - 1]).normalized;
                float span = Mathf.Max(1e-9f, arc[i] - arc[i - 1]);
                return line[i - 1] + (line[i] - line[i - 1]) * Mathf.Clamp01((d - arc[i - 1]) / span);
            }
            return line[line.Length - 1];
        }

        /// <summary>Where the structure's centre at share t (of its own part of the line) is now (world), and its direction there.</summary>
        protected Vector3 PlanNow(PlanStructure s, float t, out Vector3 axis)
        {
            if (s.World != null) return WorldPlanNow(s, t, out axis);
            float share = s.Share(t);
            Vector3 rest = PlanRest(s.Line, share, out Vector3 dir);
            Vector3 restW = W(rest), dirW = D(dir);
            SoftBodyObject body = s.Soft;
            Vector3 c = TubePoint(body, restW, dirW, s.HalfWidth, s.Reach);
            Vector3 a = TubePoint(body, W(PlanRest(s.Line, Mathf.Max(0f, share - 0.03f), out _)), dirW, s.HalfWidth, s.Reach);
            Vector3 b = TubePoint(body, W(PlanRest(s.Line, Mathf.Min(1f, share + 0.03f), out _)), dirW, s.HalfWidth, s.Reach);
            axis = (b - a).sqrMagnitude > 1e-10f ? (b - a).normalized : dirW;
            return c;
        }

        /// <summary>
        /// The port for a tool that is to work at a place: the one it is in; else, of the free working ports whose cannula
        /// it fits, first one whose shaft reaches the place clear of the soft bodies (spare: the last metres of the
        /// shaft not counted, the place itself lies in or on tissue), then the narrowest that fits (the wide port is
        /// kept for the wide tools), then the one furthest off the camera's line to the place.
        /// </summary>
        protected Trocar PlanPort(LapInstrument tool, Vector3 place, float spare, HashSet<Trocar> keepFree = null)
        {
            if (tool == null) return null;
            if (tool.Port != null) return tool.Port;
            Trocar best = null;
            float bestScore = float.MaxValue;
            var sb = new System.Text.StringBuilder();
            Vector3 cam = CameraPort != null ? (place - CameraPort.transform.position).normalized : Vector3.zero;
            foreach (Trocar p in WorkingPorts)
            {
                if (p == null) continue;
                bool taken = false;
                foreach (LapInstrument i in Tools) if (i != null && i != tool && i.Port == p) { taken = true; break; }
                float room = p.Diameter - 2f * tool.ShaftRadius;
                if (taken || !PlanFits(tool, p)) { sb.Append(' ').Append(p.Label).Append(taken ? ": taken;" : ": too narrow;"); continue; }
                float reach = Vector3.Distance(p.transform.position, place);
                if (reach > tool.TipDistance - 0.02f) { sb.Append(' ').Append(p.Label).Append(": too far;"); continue; }
                bool clear = ShaftClearOfAll(p, place, spare);
                float inParticles = WorldShaftIn(p.transform.position, place, spare, tool.ShaftRadius, out string through);
                if (inParticles > 0.004f) clear = false;
                // -surgeo-plan-lining: the shaft behind the lining makes the port not clear as well, and each millimetre of it
                // counts 10 * PlanLiningWeight (50 mm of it as much again as being through tissue at all)
                float behind = PlanBehindLining(p.transform.position, place, spare);
                if (behind > 0.004f) clear = false;
                string solid = SolidPortNote(tool, p, place, spare);      // -surgeo-lap-tool-solid 1: the other tools' shafts and the static organs on the way
                if (solid != null) clear = false;
                float off = Vector3.Angle(cam, (place - p.transform.position).normalized);
                bool kept = keepFree != null && keepFree.Contains(p);
                float score = (kept ? 5000f : 0f) + (clear ? 0f : 1000f) + Mathf.Max(0f, room) * 1000f * 20f - off + behind * 1000f * 10f * PlanLiningWeight;
                sb.Append(' ').Append(p.Label).Append(": ").Append(kept ? "kept for a wider tool, " : "").Append(clear ? "clear" : "through tissue").Append(inParticles > 0.004f ? " (" + (inParticles * 1000f).ToString("0") + " mm of " + through + ")" : "").Append(behind > 0.004f ? " (" + (behind * 1000f).ToString("0") + " mm behind the lining)" : "").Append(solid ?? "").Append(", ").Append((reach * 1000f).ToString("0")).Append(" mm, ").Append(off.ToString("0")).Append(" deg off the camera;");
                if (score < bestScore) { bestScore = score; best = p; }
            }
            Debug.Log("[Surgeo] Plan: port for " + tool.name + ": " + (best != null ? best.Label : "none") + " (" + sb.ToString().Trim() + ")");
            if (best == null) PlanNoPortReport(tool, place, spare);
            // A port that is not in yet is sited now, for the organs as they lie.
            if (best != null && best.Insertion <= 0f) PlanSitePort(Array.IndexOf(WorkingPorts, best));
            return best;
        }

        // ------------------------------------------------------------------ the verbs

        IEnumerator PlanAct(ProcedureAction x, bool keep)
        {
            PlanStructure s = string.IsNullOrEmpty(x.Structure) ? null : PlanFindOf(x.Structure);
            LapInstrument tool = string.IsNullOrEmpty(x.Tool) ? null : PlanToolOf(x.Tool);
            SoftBodyObject body = s != null ? s.Soft : null;
            // option C: a structure the world holds alone
            if (s != null && s.World != null && x.Verb != "effect" && x.Verb != "retract" && x.Verb != "release")
            {
                yield return PlanActWorld(x, keep, s, tool);
                yield break;
            }
            switch (x.Verb)
            {
                case "effect":
                    ScriptedMoveNote(x.Effect);      // -surgeo-selfcheck-scripted-moves 1 (LapSurgeonBase.PullBench.cs)
                    if (PullBenchEffect(x.Effect)) { yield return PullBench(x, s); break; }      // -surgeo-lap-pull-bench 1
                    yield return FollowMovesOn ? PlanEffectFollow(x.Effect) : PlanEffect(x.Effect);      // -surgeo-world-follow-moves: checked and measured (LapSurgeonBase.FollowMoves.cs)
                    break;

                case "look":
                {
                    Scope(PlanNow(s, x.Share, out _) + Anterior * 0.003f, x.Distance * 0.001f);
                    yield return Wait(Mathf.Max(0.5f, x.Seconds));
                    break;
                }

                case "grasp":
                {
                    if (body == null) { PlanFail(x, "not in the scene"); break; }
                    Vector3 c = PlanNow(s, x.Share, out _);
                    Trocar port = PlanPort(tool, c, Mathf.Max(0.012f, s.Reach), PlanKeepFree(x));
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.055f, 2.2f);
                    c = PlanNow(s, x.Share, out _);
                    Scope(c, 0.09f);
                    _planTool = tool;
                    int held = 0;
                    yield return GripSurface(tool, port, body, c + Anterior * 0.005f, 0.025f, s.GrabRadius, PlanOwner(tool), 2.0f, (g, h) => held = h);
                    Debug.Log("[Surgeo] Plan: " + tool.name + " holds " + s.Name + " at " + held + " particles.");
                    break;
                }

                case "retract":
                {
                    if (tool.Port == null) break;
                    Vector3 move = (PatientLeft * x.Move[0] + Cranial * x.Move[1] + Anterior * x.Move[2]) * 0.001f;
                    Vector3 tip0 = tool.Tip.position;
                    float began = Time.time, seconds = Mathf.Max(2.4f, move.magnitude / 0.012f);
                    if (GraspVerifyOn) GraspVerifyBeforeRetract(tool);      // -surgeo-lap-grasp-verify 1: where the held tissue is
                    if (AuthoredOn && AuthoredPoseOf(x) != null) yield return AuthoredRetract(x, tool, move, seconds);     // -surgeo-lap-authored 1: the description's own way
                    else if (ExposeOn) yield return ExposeRetract(tool, move, seconds);     // -surgeo-lap-expose: slides along the static anatomy
                    else yield return MoveTip(tool, tool.Port, tip0 + move, seconds);
                    float went = Vector3.Distance(tool.Tip.position, tip0), took = Mathf.Max(1e-3f, Time.time - began);
                    Debug.Log("[Surgeo] Plan: " + tool.name + " drew what it holds " + (went * 1000f).ToString("0.0") + " mm (asked " + (move.magnitude * 1000f).ToString("0.0") + ") in " + took.ToString("0.0") + " s, " + (went / took * 1000f).ToString("0.0") + " mm/s on average.");
                    if (GraspVerifyOn) yield return GraspVerifyAfterRetract(x, tool, move);      // the held tissue must have followed
                    break;
                }

                case "release":
                {
                    if (Holding(tool)) { yield return Jaws(tool, 1f, 0.3f); LetGo(PlanOwner(tool)); }
                    else if (WorldHolding(tool)) { yield return Jaws(tool, 1f, 0.3f); WorldLetGo(tool); LetGo(PlanOwner(tool)); }
                    if (AuthoredOn && tool.Port != null) yield return AuthoredWithdraw(x, tool);      // -surgeo-lap-authored 1: the description's way out first
                    if (tool.Port != null) yield return Withdraw(tool, 1.4f);
                    break;
                }

                case "divide_sheet":
                {
                    CuttableObject cut = s.Tissue != null ? s.Tissue.GetComponent<CuttableObject>() : null;
                    if (cut == null || body == null || !s.Lines.TryGetValue(x.Line, out Vector3[] pts) || pts.Length < 2) break;
                    Trocar port = PlanPort(tool, CurrentNear(body, W(pts[0]), 0.003f), 0.003f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.06f, 2.2f);
                    bool energy = tool.Tool == LapTool.Hook || tool.Tool == LapTool.Sealer;
                    int cuts = 0;
                    _planTool = tool;
                    // One pass of strokes along the line, beside it by side (m, across the line on the sheet). endsOut: the
                    // line's two ends (past the sheet's edges) placed by how the tissue near them moved, not at the mean of its
                    // places, which put them back on the sheet: every pass stopped 1-2 mm short of both edges and left the
                    // ligament whole (65 cuts in 23 incisions, one piece, w14spl).
                    IEnumerator Pass(float side, bool endsOut = false)
                    {
                    for (int k = 0; k + 1 < pts.Length; k++)
                    {
                        Vector3 p0 = endsOut && k == 0 ? MovedWith(body, W(pts[k]), 0.004f) : CurrentNear(body, W(pts[k]), 0.003f);
                        Vector3 p1 = endsOut && k + 2 == pts.Length ? MovedWith(body, W(pts[k + 1]), 0.004f) : CurrentNear(body, W(pts[k + 1]), 0.003f);
                        Vector3 normal = SheetNormal(body, (p0 + p1) * 0.5f);
                        if (side != 0f)
                        {
                            Vector3 acr = Vector3.Cross(normal, p1 - p0);
                            if (acr.sqrMagnitude > 1e-12f) { acr.Normalize(); p0 += acr * side; p1 += acr * side; }
                        }
                        Scope((p0 + p1) * 0.5f, 0.055f);
                        // The stroke drawn out of the sheet towards the port until the shaft reaches both its ends clear.
                        Vector3 toPort = Vector3.Dot(port.transform.position - (p0 + p1) * 0.5f, normal) >= 0f ? normal : -normal;
                        Vector3 lift = Vector3.zero;
                        for (int nudge = 0; nudge <= 3; nudge++)
                        {
                            lift = toPort * (0.002f * nudge);
                            if (ShaftClearOfAll(port, p0 + lift, 0.003f) && ShaftClearOfAll(port, p1 + lift, 0.003f)) break;
                        }
                        yield return MoveTip(tool, port, p0 + lift + toPort * 0.002f, 0.9f);
                        if (energy) { tool.Active = true; if (Smoke != null) { Smoke.transform.position = tool.Tip.position; Smoke.Play(); } }
                        else yield return Jaws(tool, 1f, 0.2f);
                        Vector3 a = p0 + lift, b = p1 + lift;
                        LayeredTissueBody tissue = s.Tissue;
                        StartCoroutine(Tween(0.9f, u =>
                        {
                            Through(tool, port, Vector3.Lerp(a, b, u), 0f);
                            if (!energy) return;
                            if (Smoke != null) Smoke.transform.position = tool.Tip.position;
                            Coagulate(tissue, a, Vector3.Lerp(a, b, u), u);
                        }));
                        int c = 0;
                        yield return SealCut(cut, s.Tissue, p0, p1, normal, 10, n => c = n);
                        cuts += c;
                        if (energy) { tool.Active = false; if (Smoke != null) Smoke.Stop(); }
                        else yield return Jaws(tool, 0f, 0.2f);
                    }
                    }
                    yield return Pass(0f);
                    // A sheet its division must part (ProcedureStructure.Through: a ligament between two organs) still whole:
                    // the strokes left bridges between their incisions (the gastrosplenic ligament: 22 cuts in 9 incisions,
                    // one piece, w9spl). Again along the line, 1.5 mm to one side and then the other, as a tube is cut
                    // again until it is in two.
                    LayeredTissueModel sheetModel = s.Tissue != null ? s.Tissue.Model : null;
                    if (PlanThroughSheet(s.Name) && sheetModel != null)
                        for (int pass = 1; pass <= 2 && sheetModel.CountPieces(_planPieces) < 2; pass++)
                        {
                            Debug.Log("[Surgeo] Plan: " + s.Name + " still in one piece after " + cuts + " cuts (" + sheetModel.Incisions.Count + " incisions); along '" + x.Line + "' again, " + (pass == 1 ? "1.5 mm to one side" : "1.5 mm to the other") + ".");
                            yield return Pass(pass == 1 ? 0.0015f : -0.0015f, true);
                        }
                    if (cuts > 0) _planDivided.Add(s.Name);
                    Debug.Log("[Surgeo] Plan: " + s.Name + " cut " + cuts + " times along '" + x.Line + "'" + (s.Tissue.Model != null ? ", " + s.Tissue.Model.Incisions.Incisions.Count + " incisions" : "") + ".");
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                case "clip":
                case "ligate":
                {
                    if (body == null) { PlanFail(x, "not in the scene"); break; }
                    Trocar port = PlanPort(tool, PlanNow(s, x.Shares[0], out _), 0.004f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.2f);
                    _planTool = tool;
                    int actRefused0 = _actRefused;      // -surgeo-lap-act-guard 1: a clip or tie not closed (the jaws away from the tube) leaves it not closed
                    foreach (float t in x.Shares) yield return PlanClip(s, t, tool, port);
                    if (ActGuardOn && _actRefused > actRefused0) PlanFail(x, "not all closed: " + ActLastWhy);
                    else _planClosed.Add(s.Name);
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                case "divide":
                {
                    if (body == null) { PlanFail(x, "not in the scene"); break; }
                    // Not cut open: a tube that bleeds or leaks is divided only once its clips or ties are on.
                    ProcedureStructure known = _planInv != null ? _planInv.Structure(s.Name) : null;
                    if (known != null && known.NeedsClosure && !_planClosed.Contains(s.Name)) { PlanFail(x, "its clips or ties are not on"); break; }
                    Vector3 at = PlanNow(s, x.Share, out Vector3 axis);
                    Trocar port = PlanPort(tool, at, 0.004f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.0f);
                    at = PlanNow(s, x.Share, out axis);
                    Scope(at + Anterior * 0.003f, 0.05f);
                    JawsViewBegin(tool, port, at, "the cut of " + s.Name);      // -surgeo-lap-aim-jaws 1
                    _planTool = tool;
                    yield return Jaws(tool, 1f, 0.3f);
                    yield return MoveTip(tool, port, at, 1.2f);
                    if (AimJawsOn) yield return JawsViewClose();
                    bool cutHere = !ActGuardOn || ActJawsAtBody(tool, "cut", s.Name, body, at, TubeRadius(body, at, axis, 0.002f));      // -surgeo-lap-act-guard 1
                    if (cutHere) yield return CutAcross(s.Tissue, tool, at, axis, s.CutHalf, s.CutSteps, PlanThroughOf(s));
                    yield return Jaws(tool, 0f, 0.3f);
                    if (AimJawsOn) yield return JawsViewHold();
                    yield return Withdraw(tool, 1.6f);
                    JawsViewEnd();
                    _planTool = null;
                    if (!cutHere) { PlanFail(x, "not cut: " + ActLastWhy); break; }
                    _planDivided.Add(s.Name);
                    yield return PlanDivided(s, tool, port);
                    break;
                }

                case "dissect_off":
                {
                    if (body == null) { PlanFail(x, "not in the scene"); break; }
                    Trocar port = PlanPort(tool, PlanNow(s, x.Share, out _), Mathf.Max(0.012f, s.Reach));
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.06f, 2.2f);
                    _planTool = tool;
                    int strokes = Mathf.Clamp(x.Strokes, 1, 40);
                    for (int i = 0; i < strokes; i++)
                    {
                        float t0 = Mathf.Lerp(x.Share, x.ShareTo, (float)i / strokes), t1 = Mathf.Lerp(x.Share, x.ShareTo, (float)(i + 1) / strokes);
                        Vector3 c0 = PlanNow(s, t0, out Vector3 ax0);
                        Vector3 c1 = PlanNow(s, t1, out _);
                        // The edge of the plane between the organ and its bed, turned round the organ's axis towards the
                        // port as far as needed for the shaft to reach it clear of the soft bodies.
                        Vector3 bedSide = Vector3.ProjectOnPlane(D(s.BedSide), ax0).normalized;
                        float r0 = TubeRadius(body, c0, ax0, 0.008f);
                        Vector3 toPort = Vector3.ProjectOnPlane(port.transform.position - c0, ax0);
                        float turn = Vector3.SignedAngle(bedSide, toPort, ax0) >= 0f ? 1f : -1f;
                        Vector3 side = bedSide;
                        bool clear = false;
                        int turned = 0;
                        for (int k = 0; k <= 16 && !clear; k++)
                        {
                            float angle = (k % 2 == 1 ? 1f : -1f) * turn * 15f * ((k + 1) / 2);
                            side = Quaternion.AngleAxis(angle, ax0) * bedSide;
                            clear = ShaftClearOfAll(port, c0 + side * (r0 + 0.001f), 0.002f) && ShaftClearOfAll(port, c1 + side * (r0 + 0.001f), 0.002f);
                            turned = Mathf.RoundToInt(angle * turn);
                        }
                        Debug.Log("[Surgeo] Plan: bed stroke " + (i + 1) + ": on the rim turned " + turned + " degrees towards the port" + (clear ? "" : ", no turn clear (each point of the stroke kept clear)") + ".");
                        Vector3 a = c0 + side * (r0 + 0.001f), b = c1 + side * (r0 + 0.001f);
                        Scope((a + b) * 0.5f - bedSide * 0.01f, 0.06f);
                        yield return MoveTip(tool, port, a, 0.8f);
                        tool.Active = true;
                        if (Smoke != null) { Smoke.transform.position = a; Smoke.Play(); }
                        LayeredTissueBody tissue = s.Tissue;
                        yield return Tween(1.4f, u =>
                        {
                            Through(tool, port, SoftClearGoal(tool, port, Vector3.Lerp(a, b, u), false), 0f);
                            if (Smoke != null) Smoke.transform.position = tool.Tip.position;
                            PlanBedFreed(s, Mathf.Lerp(t0, t1, u));
                            Coagulate(tissue, a, Vector3.Lerp(a, b, u), 0.6f * u);
                        });
                        tool.Active = false;
                        if (Smoke != null) Smoke.Stop();
                        // Its holders draw it further away as it comes off.
                        Vector3 draw = -bedSide * 0.004f + D(s.StrokeDraw) * s.StrokeDraw.magnitude;
                        foreach (LapInstrument h in PlanHolders(body)) StartCoroutine(MoveTip(h, h.Port, h.Tip.position + draw, 0.6f));
                    }
                    PlanBedFreed(s, x.ShareTo);
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }

                case "bag":
                {
                    ProcedureStructure known = _planInv != null ? _planInv.Structure(s.Name) : null;
                    bool free = true;
                    if (known != null && known.Frees != null) foreach (string f in known.Frees) if (!_planDivided.Contains(f)) { free = false; PlanFail(x, "still attached by " + f); }
                    if (!free) break;
                    Trocar port = PlanPort(tool, PlanNow(s, 0.5f, out _), 0.03f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    yield return PlanBag(s, tool, port);
                    break;
                }

                case "staple":
                    PlanFail(x, "staple is not on the old path (world tissue only)");
                    break;

                case "suction":
                {
                    // Where the structure lay (it may be out by now).
                    Vector3 p = W(PlanRest(s.Line, s.Share(x.Share), out _));
                    Trocar port = PlanPort(tool, p, 0.004f);
                    if (port == null) { PlanFail(x, "no port"); break; }
                    yield return PlanPortIn(port);
                    if (tool.Port != port) yield return InsertInto(tool, port, 0.05f, 2.0f);
                    Scope(p, 0.07f);
                    _planTool = tool;
                    yield return MoveTip(tool, port, p, 1.6f);
                    Vector3 at = tool.Tip.position;
                    yield return Tween(2.5f, u => Through(tool, port, at + PatientLeft * 0.006f * Mathf.Sin(u * 12f) + Cranial * 0.005f * Mathf.Cos(u * 9f), 0f));
                    yield return Wait(1.0f);
                    if (!keep) yield return Withdraw(tool, 1.6f);
                    break;
                }
            }
        }
    }
}
