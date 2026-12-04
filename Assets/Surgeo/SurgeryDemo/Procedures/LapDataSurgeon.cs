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
    /// <summary>
    /// A surgery made from data only (Phase 4b of Docs/PLAN-ONE-WORLD.md): the scene's builder (LapDataCase, from a case
    /// file) lays the instruments and the soft structures; this surgeon plays the procedure description it carries on the
    /// anatomy it carries (both JSON, the same files as -surgeo-agent-plan-file and -surgeo-agent-anatomy, which still
    /// come first when given). It has no steps of its own: the opening and the ports, the description's steps, the
    /// closing. Clips and ties, the bag and what follows a division are done the generic way for any tube or organ (the
    /// cholecystectomy's and appendectomy's own code stays theirs, the reference these follow).
    /// </summary>
    public sealed class LapDataSurgeon : LapSurgeonBase
    {
        [Tooltip("The case's title.")]
        public string CaseTitle = "";
        [TextArea(3, 12)] public string AnatomyJson = "";
        [TextArea(3, 12)] public string ProcedureJson = "";
        [Tooltip("The clip on the applier's jaws (shown while it is loaded), if the scene has a clip applier.")]
        public Transform Clip;
        [Tooltip("The bag's pouch, if the scene has a bag.")]
        public Transform BagPouch;

        const string WorkingPortsTitle = "Working ports under vision";
        string[] _titles;
        ProcedureScript _builtIn;
        int _ownerBag;
        readonly List<Ligature> _closures = new List<Ligature>();
        readonly List<int> _pieces = new List<int>();

        protected override string[] Titles => _titles ?? (_titles = MakeTitles());
        protected override LapProcedure Recogniser => null;
        protected override string AnatomyText => AnatomyJson;
        protected override Transform PlanClipModel => Clip;
        protected override Transform PlanBagPouch => BagPouch;

        protected override void Awake()
        {
            base.Awake();
            _ownerBag = GrabOwnerIds.Next();
        }

        string[] MakeTitles()
        {
            // the scene's camera port: the umbilical one, or the case's own (-surgeo-data-camera-port 1 at the scene build names it after the case's CameraPort)
            bool navel = CameraPort == null || CameraPort.name.StartsWith("Umbilical", StringComparison.Ordinal);
            var t = new List<string>
            {
                "Ready (P to start)", navel ? "Skin incision at the umbilicus" : "Skin incision at the camera port's site", "Veress needle in, abdomen filled with gas (12 mmHg)",
                navel ? "Umbilical 12 mm port" : CameraPort.name, "Laparoscope in, survey of the abdomen", WorkingPortsTitle,
            };
            ProcedureScript p = Description();
            if (p != null && p.Steps != null) foreach (ProcedureScriptStep s in p.Steps) t.Add(s.Title);
            t.Add("Ports out under vision, gas out");
            t.Add("Skin closed");
            t.Add("Done");
            return t.ToArray();
        }

        /// <summary>The description played: the file on the command line, else the one the case carries.</summary>
        ProcedureScript Description()
        {
            string file = SurgeoCommandLine.RawValue("-surgeo-agent-plan-file");
            try
            {
                if (!string.IsNullOrEmpty(file)) return JsonUtility.FromJson<ProcedureScript>(System.IO.File.ReadAllText(file));
            }
            catch (Exception) { }
            return PlanBuiltIn();
        }

        protected override ProcedureScript PlanBuiltIn()
        {
            if (_builtIn == null && !string.IsNullOrEmpty(ProcedureJson))
            {
                try { _builtIn = JsonUtility.FromJson<ProcedureScript>(ProcedureJson); }
                catch (Exception e) { Debug.LogWarning("[Surgeo] Data surgeon: the case's description does not read: " + e.Message); }
            }
            return _builtIn;
        }

        protected override void ResetCase()
        {
            foreach (Ligature l in _closures) if (l != null) Destroy(l.gameObject);
            _closures.Clear();
        }

        protected override IEnumerator Run()
        {
            ProcedureScript plan = PlanLoad();
            if (plan == null) { Debug.LogWarning("[Surgeo] Data surgeon: '" + CaseTitle + "' has no playable description; nothing is done."); yield break; }
            yield return RunPlan(plan);
        }

        // ------------------------------------------------------------------ clips and ties, any tube

        /// <summary>
        /// A clip across the tube (clip applier) or a tie round it (any other tool, e.g. an endoloop): its jaws across the
        /// tube at share t, closed, a <see cref="Ligature"/> on the tube's particles (and in the dissect world a squeezed
        /// group of its particles); the applier backs off. As the cholecystectomy's PlaceClip, for any tube.
        /// </summary>
        protected override IEnumerator PlanClip(PlanStructure s, float t, LapInstrument applier, Trocar port)
        {
            LayeredTissueBody tube = s.Tissue;
            SoftBodyObject body = s.Soft;
            if (body == null || applier == null || port == null) yield break;
            Vector3 centre = PlanNow(s, t, out Vector3 axis);
            float radius = TubeRadius(body, centre, axis, 0.002f);
            Vector3 shaft = (centre - port.transform.position).normalized;
            Vector3 squeeze = Vector3.Cross(shaft, axis);
            if (squeeze.sqrMagnitude < 1e-6f) squeeze = Vector3.ProjectOnPlane(Anterior, axis);
            squeeze.Normalize();
            bool clip = applier.Tool == LapTool.ClipApplier;
            Scope(centre + Anterior * 0.003f, 0.07f);
            JawsViewBegin(applier, port, centre, "the " + (clip ? "clip" : "tie") + " on " + s.Name);      // -surgeo-lap-aim-jaws 1
            if (clip && Clip != null) Clip.gameObject.SetActive(true);
            yield return Jaws(applier, 1f, 0.3f);
            yield return MoveTipOriented(applier, port, centre - shaft * 0.006f, squeeze, 3.0f);
            centre = PlanNow(s, t, out axis);
            yield return MoveTipOriented(applier, port, centre + shaft * 0.002f, squeeze, 1.6f);
            if (AimJawsOn) yield return JawsViewClose();      // -surgeo-lap-aim-jaws 1
            if (ActGuardOn && !ActJawsAtBody(applier, clip ? "clip" : "tie", s.Name, body, centre, radius))
            {
                // -surgeo-lap-act-guard 1: the jaws are not at the tube: no clip or tie where they are; they back off from where they are (the plan says NOT DONE)
                yield return Jaws(applier, 0.6f, 0.25f);
                Vector3 jawsAt = applier.Tip.position;
                yield return MoveTip(applier, port, jawsAt - (jawsAt - port.transform.position).normalized * 0.015f, 1.6f);
                JawsViewEnd();
                yield break;
            }
            Transform placed = null, barA = null, barB = null;
            if (clip && Clip != null)
            {
                placed = Instantiate(Clip.gameObject, Clip.position, Clip.rotation).transform;
                placed.name = "Clip on " + s.Name + " " + (_closures.Count + 1);
                barA = placed.Find("Bar A");
                barB = placed.Find("Bar B");
                Clip.gameObject.SetActive(false);
            }
            float reach = Mathf.Max(0.004f, radius * 3f);
            Ligature closure = Ligature.TieClip(body, centre, axis, squeeze, 0.0012f, reach, placed, barA, barB);
            if (DissectWorld.Instance != null) DissectWorld.Instance.Clip(body, centre, axis, squeeze, 0.0012f, radius * 1.8f);
            closure.name = (placed != null ? placed.name : s.Name + " tie " + (_closures.Count + 1)) + " (closure)";
            _closures.Add(closure);
            float r0 = closure.StartRadius;
            yield return Tween(0.5f, u =>
            {
                closure.Radius = Mathf.Lerp(r0, 0.00015f, u);
                applier.Jaw = 1f - u;
            });
            if (_closures.Count == 1) Moment(Tag(PhaseIndex, "a_first_closure"));
            Debug.Log("[Surgeo] Data surgeon: " + (clip ? "clip" : "tie") + " on " + s.Name + " at " + (t * 100f).ToString("0") + " % (" + closure.Count + " particles, " + (r0 * 2000f).ToString("0.0") + " mm closed flat).");
            if (AimJawsOn) yield return JawsViewHold();
            yield return Jaws(applier, 0.6f, 0.25f);
            yield return MoveTip(applier, port, centre - shaft * 0.015f, 1.6f);
            JawsViewEnd();
            if (clip && Clip != null) Clip.gameObject.SetActive(true);
        }

        // ------------------------------------------------------------------ after a division, the bag

        /// <summary>The pieces of a layered structure; the free piece (the largest with no pinned particle) into free.</summary>
        int FreePiece(LayeredTissueBody tissue, List<int> free)
        {
            free.Clear();
            if (tissue == null || tissue.Model == null || tissue.Body == null || tissue.Body.State == null) return 0;
            SoftBodyState st = tissue.Body.State;
            int count = tissue.Model.CountPieces(_pieces);
            if (count < 2) return count;
            int n = Math.Min(st.ParticleCount, _pieces.Count);
            var held = new bool[count];
            var sizes = new int[count];
            for (int i = 0; i < n; i++)
            {
                sizes[_pieces[i]]++;
                if ((st.Flags[i] & ParticleFlags.Pinned) != 0 || (st.InvMass != null && i < st.InvMass.Length && st.InvMass[i] <= 0f)) held[_pieces[i]] = true;
            }
            int best = -1;
            for (int k = 0; k < count; k++) if (!held[k] && (best < 0 || sizes[k] > sizes[best])) best = k;
            if (best < 0) return count;
            for (int i = 0; i < n; i++) if (_pieces[i] == best) free.Add(i);
            return count;
        }

        /// <summary>The cut-off piece lets go of its rest support (it follows whoever holds it, not its old place).</summary>
        protected override IEnumerator PlanDivided(PlanStructure s, LapInstrument scissors, Trocar port)
        {
            var free = new List<int>();
            int pieces = FreePiece(s.Tissue, free);
            SoftBodyRestSupport support = s.Tissue != null ? s.Tissue.GetComponent<SoftBodyRestSupport>() : null;
            if (support != null && free.Count > 0) support.Release(free);
            Debug.Log("[Surgeo] Data surgeon: " + s.Name + " in " + pieces + " pieces, free piece " + free.Count + " particles.");
            yield break;
        }

        /// <summary>
        /// The specimen (the structure's free piece, or the whole of an organ that is not cut in two) into the bag and out
        /// through the port: the bag unfolds with its pouch in the gas, the grasper holding the specimen carries it in and
        /// lets go, the specimen is packed in the pouch and comes out with it. As the appendectomy's BagOut, for any structure.
        /// </summary>
        protected override IEnumerator PlanBag(PlanStructure s, LapInstrument bag, Trocar port)
        {
            SoftBodyObject body = s.Soft;
            if (bag == null || port == null || body == null) yield break;
            List<LapInstrument> holding = PlanHolders(body);
            LapInstrument holder = holding.Count > 0 ? holding[0] : null;
            Trocar holderPort = holder != null ? holder.Port : null;
            yield return InsertInto(bag, port, 0.07f, 2.2f);
            const float bagScale = 0.6f;
            if (BagPouch != null) yield return ShowGrowing(BagPouch, 0.8f, 0.12f, bagScale);
            Vector3 mouth0 = PlanNow(s, 0.5f, out _) + Anterior * 0.02f, mouth = mouth0;
            Scope(mouth0, 0.10f);      // the bag's mouth and the specimen in view (the scope had stayed on the pouch, run w7spl)
            int lifted = 0;
            for (; lifted <= 6; lifted++)
            {
                mouth = mouth0 + Anterior * (0.01f * lifted);
                if (PouchInGas(port, mouth, bagScale, 0.05f)) break;
            }
            yield return MoveTip(bag, port, mouth, 1.8f);
            if (holder != null && holderPort != null)
            {
                Vector3 into = BagPouch != null ? BagPoint(BagPouch, 0f) : mouth;
                yield return MoveTip(holder, holderPort, into, 2.4f);
                yield return Jaws(holder, 1f, 0.3f);
                LetGo(PlanOwner(holder));
                yield return Wait(0.8f);
                Vector3 pivot = holderPort.transform.position;
                yield return MoveTip(holder, holderPort, into - (into - pivot).normalized * 0.03f, 1.0f);
            }
            var free = new List<int>();
            FreePiece(s.Tissue, free);
            if (free.Count == 0 && body.State != null) for (int i = 0; i < body.State.ParticleCount; i++) free.Add(i);
            if (BagPouch != null && free.Count > 0 && body.State != null)
            {
                Matrix4x4 m = body.SimToWorld;
                Vector3 c = Vector3.zero;
                foreach (int p in free) c += m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
                c /= free.Count;
                Vector3 centre = BagPoint(BagPouch, 0.03f);
                foreach (int p in free)
                {
                    Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
                    body.AddAttachment(p, centre + (rest - c) * 0.45f, 1e-5f, 1f, _ownerBag, 0f);
                }
                AddHold(body, _ownerBag, BagPouch);
                EaseHolds(body, _ownerBag, 0.8f);
                LeavingHolds.Add((body, _ownerBag));
                if (DissectWorld.Instance != null) DissectWorld.Instance.Bagged(body, free);
            }
            Debug.Log("[Surgeo] Data surgeon: " + free.Count + " particles of " + s.Name + " in the bag" + (lifted > 6 ? " (its pouch still meets the organs)" : "") + ".");
            if (BagPouch != null) { Vector3 s0 = BagPouch.localScale; yield return Tween(0.8f, u => BagPouch.localScale = s0 * Mathf.Lerp(1f, 0.45f, u)); }
            yield return Withdraw(bag, 2.4f);
            if (DissectWorld.Instance != null) DissectWorld.Instance.SpecimenOut();
        }
    }
}
