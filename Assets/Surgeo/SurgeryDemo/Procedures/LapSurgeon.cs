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
    /// Plays a laparoscopic appendectomy on the full body patient (<see cref="LapSurgeonBase"/> for the opening, the
    /// closing and how the instruments move), the way it is done with three ports (umbilicus 12 mm for the scope, left
    /// lower quadrant 12 mm, suprapubic 5 mm): after the opening the two working ports under vision, the table tilted
    /// (the small bowel slides away), the terminal ileum moved aside, the appendix grasped and lifted, the mesoappendix
    /// divided with the vessel sealer (the tissue in its jaws whitens), three endoloops tied (two at the base, one on the
    /// specimen side; each squeezes the appendix to a waist, <see cref="Ligature"/>), the appendix divided between them,
    /// put in a bag and taken out, the field irrigated and sucked dry; then the closing. What is simulated is the tissue:
    /// the appendix, the mesoappendix and the terminal ileum are soft bodies held by the graspers and cut by blade sweeps.
    /// What is scripted is the path of the instruments, like a recording of the surgeon's hands.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Surgeon (appendectomy)")]
    [DefaultExecutionOrder(100)]
    public sealed class LapSurgeon : LapSurgeonBase
    {
        public LapInstrument GrasperLeft, GrasperRight, Maryland, Sealer, Scissors, LoopApplier, Bag, Suction;
        public Transform Loop, BagPouch;
        public LayeredTissueBody Appendix;
        public LayeredTissueBody Mesoappendix;
        [Tooltip("Points on the mesoappendix (rest, patient root space) where the sealer bites, from the tip of the appendix to the base.")]
        public Vector3[] MesoBiteLine = Array.Empty<Vector3>();
        public SoftBodyRestSupport AppendixSupport;
        public SoftBodyObject[] Ileum = Array.Empty<SoftBodyObject>();
        [Tooltip("Counts the appendix pieces (its wall steps are not used here).")]
        public AppendectomyProcedure Pieces;
        public LapAppendectomyProcedure Procedure;

        [Header("Plan (patient root space: catalog frame)")]
        public Vector3 AppendixBase, AppendixTip, AppendixCentre, AppendixAxis = Vector3.right;
        public Vector3 IleumPoint;
        public float AppendixGrabRadius = 0.006f, IleumGrabRadius = 0.01f;

        public static readonly string[] PhaseTitles =
        {
            "Ready (P to start)", "Skin incision at the umbilicus", "Veress needle in, abdomen filled with gas (12 mmHg)", "Umbilical 12 mm port",
            "Laparoscope in, survey of the abdomen", "Left lower quadrant 12 mm port under vision", "Suprapubic 5 mm port under vision",
            "Table tilted head down, left side down: the small bowel slides away", "Terminal ileum moved aside, appendix found",
            "Appendix grasped and lifted", "Mesoappendix divided with the vessel sealer", "Endoloops at the base of the appendix",
            "Appendix divided between the loops", "Appendix in the bag, out through the left port", "Irrigation and suction",
            "Ports out under vision, gas out", "Skin closed", "Done"
        };

        protected override string[] Titles => PhaseTitles;
        protected override LapProcedure Recogniser => Procedure;

        Trocar PortLeftLower => WorkingPorts.Length > 0 ? WorkingPorts[0] : null;
        Trocar PortSuprapubic => WorkingPorts.Length > 1 ? WorkingPorts[1] : null;

        readonly List<Ligature> _ties = new List<Ligature>();
        /// <summary>The endoloop's ring radius (m) on its pusher, open (the factory's ring).</summary>
        const float LoopOpenRadius = 0.012f;
        /// <summary>The waist (m, outer radius) a tied endoloop squeezes the appendix to.</summary>
        const float LoopTiedRadius = 0.0016f;
        int _ownerLeft, _ownerRight, _ownerBag;

        protected override void Awake()
        {
            base.Awake();
            _ownerLeft = GrabOwnerIds.Next();
            _ownerRight = GrabOwnerIds.Next();
            _ownerBag = GrabOwnerIds.Next();
        }

        protected override IEnumerable<SoftBodyObject> StaticContactBodies()
        {
            if (Appendix != null && Appendix.Body != null) yield return Appendix.Body;
            // The mesoappendix too: its cut pieces had fallen 11 mm into the ascending colon (l29).
            if (Mesoappendix != null && Mesoappendix.Body != null) yield return Mesoappendix.Body;
            foreach (SoftBodyObject b in Ileum) if (b != null) yield return b;
        }

        protected override bool JoinedToStatic(SoftBodyObject body) => true;

        protected override void ResetCase()
        {
            if (Loop != null) Loop.gameObject.SetActive(true);
            if (BagPouch != null) BagPouch.gameObject.SetActive(false);
            if (Mesoappendix != null && Mesoappendix.TryGetComponent(out SheetAnchors anchors)) anchors.HoldAll();
            foreach (Ligature tie in _ties)
            {
                if (tie == null) continue;
                if (tie.Visual != null) Destroy(tie.Visual.gameObject);
                Destroy(tie.gameObject);
            }
            _ties.Clear();
        }

        protected override IEnumerator Run()
        {
            // "-surgeo-agent-plan": the operation is played from its written description (LapSurgeonBase.Plan).
            if (PlanOn)
            {
                ProcedureScript plan = PlanLoad();
                if (plan != null) { yield return RunPlan(plan); yield break; }
                Debug.LogWarning("[Surgeo] Lap surgeon: no playable description; the built in script plays.");
            }
            Vector3 appBase = W(AppendixBase), appTip = W(AppendixTip), appCentre = W(AppendixCentre);

            // 1 to 4: skin incision, Veress and gas, umbilical port, scope in and survey.
            yield return OpenAbdomen();

            // 5. Left lower quadrant 12 mm port under vision: the peritoneum tents and the trocar comes through.
            Enter(5);
            yield return PlaceWorkingPort(0, 3.0f, "05a_trocar_tenting_peritoneum");
            Done("05_left_lower_port");

            // 6. Suprapubic 5 mm port under vision.
            Enter(6);
            yield return PlaceWorkingPort(1, 2.6f, "06a_trocar_tenting_peritoneum");
            Done("06_suprapubic_port");

            // 7. Table tilted: the small bowel slides out of the right lower quadrant.
            Enter(7);
            Scope(appBase + Anterior * 0.03f + Cranial * 0.01f, 0.12f);
            yield return Wait(1.0f);
            if (Director != null && Director.TableTilt != null)
            {
                MeshBlend slide = Director.TableTilt;
                yield return Tween(6f, s => slide.SetWeight(s));
            }
            yield return Wait(0.8f);
            Done("07_table_tilted");

            // 8. The left grasper (left lower port) moves the terminal ileum medially: the appendix comes into view.
            Enter(8);
            Vector3 ileum = W(IleumPoint);
            Scope(Vector3.Lerp(ileum, appBase, 0.5f) + Anterior * 0.01f, 0.09f);
            if (GrasperLeft != null && PortLeftLower != null)
            {
                yield return InsertInto(GrasperLeft, PortLeftLower, 0.06f, 2.4f);
                // The jaws take the ileum on its surface where the shaft reaches it from the port (the soft part nearest
                // the point aimed at, 4 mm in front of its centre line), not inside it.
                Vector3 aim = ileum + Anterior * 0.004f;
                SoftBodyObject near = null;
                float nearest = float.MaxValue;
                foreach (SoftBodyObject b in Ileum)
                {
                    if (b == null || b.State == null) continue;
                    for (int i = 0; i < b.State.ParticleCount; i++)
                    {
                        float d = (b.GetParticleWorldPosition(i) - aim).sqrMagnitude;
                        if (d < nearest) { nearest = d; near = b; }
                    }
                }
                bool found = SurfaceGrip(near, aim, PortLeftLower.transform.position, 0.02f, out Vector3 grip, out _);
                Debug.Log("[Surgeo] Lap surgeon: " + GrasperLeft.name + (found ? " takes the ileum on its surface " + (Vector3.Distance(grip, aim) * 1000f).ToString("0") + " mm from the point aimed at." : " found no point of the ileum it reaches without passing through it."));
                yield return Jaws(GrasperLeft, 1f, 0.4f);
                yield return MoveTipToGrip(GrasperLeft, PortLeftLower, found ? TipToGrip(GrasperLeft, PortLeftLower, grip) : aim, 2.0f);
                yield return Jaws(GrasperLeft, 0.2f, 0.4f);
                int held = 0;
                foreach (SoftBodyObject b in Ileum) held += Grab(b, found ? grip : GrasperLeft.Tip.position, IleumGrabRadius, _ownerLeft, GrasperLeft.Tip);
                Debug.Log("[Surgeo] Lap surgeon: terminal ileum held at " + held + " particles.");
                Moment("08a_ileum_held");
                // The terminal ileum lies in front of the appendix's medial half: it goes up and in, out of the way.
                yield return MoveTip(GrasperLeft, PortLeftLower, GrasperLeft.Tip.position + PatientLeft * 0.02f + Cranial * 0.035f + Anterior * 0.011f, 2.6f);
            }
            // The camera on the appendix where it lies now (the ileum moved off it).
            Scope(CurrentAxisPoint(0.5f) + Anterior * 0.008f, 0.07f);
            yield return Wait(1.2f);
            Done("08_appendix_found");

            // 9. The suprapubic grasper takes the appendix near its tip and lifts it towards the front wall.
            Enter(9);
            if (GrasperRight != null && PortSuprapubic != null)
            {
                yield return InsertInto(GrasperRight, PortSuprapubic, 0.05f, 2.2f);
                Vector3 grasp = Vector3.Lerp(appBase, appTip, 0.8f);
                int held = 0;
                if (Appendix != null) yield return GripSurface(GrasperRight, PortSuprapubic, Appendix.Body, grasp + Anterior * 0.003f, 0.012f, AppendixGrabRadius, _ownerRight, 2.0f, (g, h) => held = h);
                Debug.Log("[Surgeo] Lap surgeon: appendix held at " + held + " particles.");
                yield return MoveTip(GrasperRight, PortSuprapubic, GrasperRight.Tip.position + Anterior * 0.027f - PatientLeft * 0.01f, 2.4f);
            }
            // The lifted appendix with its fold fanned out under it.
            Scope(CurrentAxisPoint(0.55f) + Anterior * 0.006f, 0.065f);
            yield return Wait(1.2f);
            Done("09_appendix_lifted");

            // 10. Mesoappendix divided: vessel sealer bites from the tip towards the base, a quarter of the way from the
            // appendix to the root; each bite closes on the fold, seals (smoke) and cuts.
            Enter(10);
            if (Sealer != null && PortLeftLower != null)
            {
                LetGo(_ownerLeft);
                yield return Withdraw(GrasperLeft, 1.6f);
                yield return InsertInto(Sealer, PortLeftLower, 0.06f, 2.2f);
                CuttableObject mesoCut = Mesoappendix != null ? Mesoappendix.GetComponent<CuttableObject>() : null;
                int cuts = 0;
                for (int k = 0; k + 1 < MesoBiteLine.Length; k += 2)
                {
                    int k1 = Mathf.Min(k + 2, MesoBiteLine.Length - 1);
                    Vector3 p0 = CurrentNear(Mesoappendix != null ? Mesoappendix.Body : null, W(MesoBiteLine[k]), 0.003f);
                    Vector3 p1 = CurrentNear(Mesoappendix != null ? Mesoappendix.Body : null, W(MesoBiteLine[k1]), 0.003f);
                    Vector3 mid = (p0 + p1) * 0.5f;
                    Vector3 normal = SheetNormal(Mesoappendix != null ? Mesoappendix.Body : null, mid);
                    Scope(mid, 0.065f);
                    yield return Jaws(Sealer, 1f, 0.3f);
                    // The jaws over the fold (the sheet between them: the instrument's up along the sheet's normal).
                    yield return MoveTipOriented(Sealer, PortLeftLower, mid, normal, 1.2f);
                    yield return Jaws(Sealer, 0f, 0.35f);
                    Sealer.Active = true;
                    if (Smoke != null) { Smoke.transform.position = Sealer.Tip.position; Smoke.Play(); }
                    // The jaws seal: the tissue between them turns white tan over the second.
                    Vector3 c0 = p0, c1 = p1;
                    yield return Tween(1.2f, s2 => Coagulate(Mesoappendix, c0, c1, s2));
                    if (k == 0) Moment("10a_first_seal");
                    if (mesoCut != null) { int c = 0; yield return SealCut(mesoCut, Mesoappendix, p0, p1, normal, 12, n => c = n); cuts += c; }
                    Sealer.Active = false;
                    if (Smoke != null) Smoke.Stop();
                    yield return Jaws(Sealer, 0.8f, 0.3f);
                }
                Debug.Log("[Surgeo] Lap surgeon: mesoappendix cut " + cuts + " times" + (Mesoappendix != null && Mesoappendix.Model != null ? ", " + Mesoappendix.Model.Incisions.Count + " incisions" : "") + ".");
                yield return Withdraw(Sealer, 1.6f);
            }
            Done("10_mesoappendix_divided");

            // 11. Endoloops: two at the base, one 1.5 cm further out.
            Enter(11);
            if (LoopApplier != null && PortLeftLower != null && Loop != null)
            {
                float[] at = { 0.08f, 0.14f, 0.32f };
                foreach (float t in at)
                {
                    yield return TieLoop(t, PortLeftLower);
                    // The thread is cut above the knot (the scissors' work, shown as the pusher drawing back).
                    yield return Withdraw(LoopApplier, 1.6f);
                }
            }
            Done("11_endoloops");

            // 12. Divided between the second and third loop (scissors).
            Enter(12);
            if (Scissors != null && PortLeftLower != null && Appendix != null)
            {
                yield return InsertInto(Scissors, PortLeftLower, 0.05f, 2.0f);
                Vector3 cut = CurrentAxisPoint(0.23f);
                Vector3 axisW = (CurrentAxisPoint(1f) - CurrentAxisPoint(0f)).normalized;
                Scope(cut, 0.07f);
                yield return Jaws(Scissors, 1f, 0.3f);
                yield return MoveTip(Scissors, PortLeftLower, cut, 1.4f);
                yield return CutAcross(Appendix, Scissors, cut, axisW, 0.009f, 24, () => { if (Pieces == null) return false; Pieces.ComputePieces(); return Pieces.AppendixPieces >= 2; });
                yield return Jaws(Scissors, 0f, 0.4f);
                if (Pieces != null && AppendixSupport != null)
                {
                    Pieces.ComputePieces();
                    if (Pieces.FreePieceParticles.Count > 0) AppendixSupport.Release(new List<int>(Pieces.FreePieceParticles));
                    Debug.Log("[Surgeo] Lap surgeon: appendix in " + Pieces.AppendixPieces + " pieces, free piece " + Pieces.FreePieceParticles.Count + " particles.");
                }
                yield return Withdraw(Scissors, 1.6f);
            }
            Done("12_appendix_divided");

            // 13. Into the bag and out through the left lower port.
            Enter(13);
            yield return BagOut(PortLeftLower, GrasperRight, PortSuprapubic, _ownerRight);
            Done("13_appendix_out");

            // 14. Irrigation and suction of the right lower quadrant; the stump checked.
            Enter(14);
            if (Suction != null && PortLeftLower != null)
            {
                yield return InsertInto(Suction, PortLeftLower, 0.05f, 2.0f);
                // Over the fossa in the gas, 8 mm in front of the stump (1 cm behind it had put the tip, and the shaft,
                // through the stump and the bowel, l29); every point of the sweep kept clear of the soft bodies.
                Vector3 fossa = appBase + Anterior * 0.008f;
                Scope(fossa, 0.08f);
                yield return MoveTip(Suction, PortLeftLower, fossa, 1.6f);
                Vector3 sweepFrom = Suction.Tip.position;
                yield return Tween(3f, s =>
                {
                    Vector3 goal = fossa + PatientLeft * 0.012f * Mathf.Sin(s * 12f) + Cranial * 0.01f * Mathf.Cos(s * 9f);
                    Through(Suction, PortLeftLower, Vector3.Lerp(sweepFrom, SoftClearGoal(Suction, PortLeftLower, goal, false), Mathf.Clamp01(s * 8f)), 0f);
                });
                Scope(appBase, 0.06f);
                yield return Wait(1.6f);
                yield return Withdraw(Suction, 1.6f);
            }
            if (GrasperRight != null) yield return Withdraw(GrasperRight, 1.6f);
            Done("14_irrigation");


            // 15 to 17: ports out under vision, gas out, skin closed, done.
            yield return CloseAbdomen(15, 16, 17);
        }

        /// <summary>
        /// One endoloop tied round the appendix at share t of its axis (0 base, 1 tip) through the port: the open loop on
        /// its pusher goes over the tip, slides down to its place, closes, is tied (a <see cref="Ligature"/>) and the
        /// knot is pushed down. The pusher stays in.
        /// </summary>
        IEnumerator TieLoop(float t, Trocar port)
        {
            if (LoopApplier == null || port == null || Loop == null) yield break;
            Loop.gameObject.SetActive(true);
            Loop.SetParent(LoopApplier.transform, false);
            Loop.localPosition = LoopApplier.Tip.localPosition + Vector3.forward * 0.012f;
            Loop.localRotation = Quaternion.identity;
            Loop.localScale = Vector3.one;
            if (LoopApplier.Port != port) yield return InsertInto(LoopApplier, port, 0.03f, 2.0f);
            Vector3 tipP = CurrentAxisPoint(1f);
            Scope(Vector3.Lerp(tipP, CurrentAxisPoint(t), 0.5f), 0.08f);
            // Over the tip and slid down the appendix to its place: the pusher's tip beside the appendix on the
            // port's side (its surface, the shaft and 2.5 mm out from the axis), the open loop round the appendix
            // (the tip had gone down the appendix's axis: the pusher's shaft through the appendix, l29).
            Vector3 axisW = (CurrentAxisPoint(1f) - CurrentAxisPoint(0f)).normalized;
            Vector3 place = CurrentAxisPoint(t);
            Vector3 side = Vector3.ProjectOnPlane(port.transform.position - place, axisW);
            side = side.sqrMagnitude > 1e-8f ? side.normalized : Vector3.ProjectOnPlane(Anterior, axisW).normalized;
            float beside = TubeRadius(Appendix != null ? Appendix.Body : null, place, axisW) + LoopApplier.ShaftRadius + 0.0025f;
            // Turned round the appendix (both ways, the smaller turn first) until the pusher reaches both its
            // places with its shaft clear of every soft body (on the port's side it went into the ileum, l36).
            Vector3 side0 = side;
            for (int k = 0; k <= 12; k++)
            {
                float angle = (k % 2 == 1 ? 1f : -1f) * 15f * ((k + 1) / 2);
                side = Quaternion.AngleAxis(angle, axisW) * side0;
                if (ShaftClearOfAll(port, tipP + axisW * 0.02f + side * beside, 0.002f) && ShaftClearOfAll(port, place + axisW * 0.012f + side * beside, 0.002f)) break;
            }
            yield return MoveTip(LoopApplier, port, tipP + axisW * 0.02f + side * beside, 1.6f);
            HangLoop(tipP + axisW * 0.02f, axisW);
            yield return MoveTip(LoopApplier, port, place + axisW * 0.012f + side * beside, 2.2f);
            // Cinched: the loop closes on the appendix's surface, is tied there (a Ligature holds the band of
            // the wall it goes round) and the knot is pushed down, squeezing the appendix to a waist.
            Vector3 centre = place;
            Loop.SetParent(null, true);
            Vector3 s0 = Loop.localScale;
            float surface = TubeRadius(Appendix != null ? Appendix.Body : null, place, axisW);
            float closed = Mathf.Max(0.0015f, surface + 0.0005f) / LoopOpenRadius;
            yield return Tween(0.9f, s =>
            {
                Loop.position = Vector3.Lerp(Loop.position, centre, 0.25f);
                Loop.rotation = Quaternion.Slerp(Loop.rotation, Quaternion.LookRotation(axisW, Anterior), 0.25f);
                Loop.localScale = s0 * Mathf.Lerp(1f, closed, s);
            });
            if (Procedure != null) Procedure.LoopsPlaced++;
            Transform placed = Instantiate(Loop.gameObject, Loop.position, Loop.rotation).transform;
            placed.localScale = Vector3.one;
            placed.name = "Endoloop " + (Procedure != null ? Procedure.LoopsPlaced : 0);
            Loop.gameObject.SetActive(false);
            Transform thread = placed.Find("Loop thread"), tail = placed.Find("Loop tail");
            if (tail != null) { tail.localPosition = new Vector3(0f, 0f, -0.004f); tail.localScale = new Vector3(1f, 1f, 0.004f); }
            Ligature tie = Appendix != null && Appendix.Body != null
                ? Ligature.Tie(Appendix.Body, CurrentAxisPoint(t), axisW, 0.002f, 0.012f, 0f, placed, thread != null ? thread.GetComponent<MeshFilter>() : null)
                : null;
            if (tie != null)
            {
                tie.name = placed.name + " tie";
                _ties.Add(tie);
                float r0 = tie.StartRadius;
                Vector3 push = place - axisW * 0.004f + side * beside;
                StartCoroutine(MoveTip(LoopApplier, port, push, 1.2f));
                yield return Tween(1.2f, s => tie.Radius = Mathf.Lerp(r0, LoopTiedRadius, s * s * (3f - 2f * s)));
                if (_ties.Count == 1) Moment("11a_first_loop_tied");
                Debug.Log("[Surgeo] Lap surgeon: endoloop " + placed.name + " tied on " + tie.Count + " particles, radius " + (r0 * 1000f).ToString("F1") + " mm to " + (tie.Radius * 1000f).ToString("F1") + " mm.");
            }
            else
            {
                placed.localScale = Loop.localScale;
            }
        }

        /// <summary>
        /// The divided appendix into the bag and out through the port: the bag unfolds, the grasper that holds the
        /// specimen (holder, in holderPort, with its hold owner) carries it in and lets go, the bag closes and comes out.
        /// </summary>
        IEnumerator BagOut(Trocar port, LapInstrument holder, Trocar holderPort, int owner)
        {
            if (Bag == null || port == null) yield break;
            yield return InsertInto(Bag, port, 0.07f, 2.2f);
            // The bag unfolds out of its introducer (it had appeared whole), at 60 % of its size, its mouth drawn up in
            // 1 cm steps until the pouch below it lies in the gas (as in the cholecystectomy: the pouch hung into the
            // bowel and the appendix was packed 11 mm into the descending colon, l42).
            const float bagScale = 0.6f;
            if (BagPouch != null) yield return ShowGrowing(BagPouch, 0.8f, 0.12f, bagScale);
            Vector3 mouth0 = W(AppendixCentre) + Anterior * 0.02f, mouth = mouth0;
            int lifted = 0;
            for (; lifted <= 6; lifted++)
            {
                mouth = mouth0 + Anterior * (0.01f * lifted);
                if (PouchInGas(port, mouth, bagScale, 0.05f)) break;
            }
            Debug.Log("[Surgeo] Lap surgeon: the bag's mouth " + (Mathf.Min(lifted, 6) * 10) + " mm above where it was set" + (lifted > 6 ? ", its pouch still meets the organs" : ", its pouch in the gas") + ".");
            yield return MoveTip(Bag, port, mouth, 1.8f);
            if (holder != null && holderPort != null)
            {
                Vector3 into = BagPouch != null ? BagPoint(BagPouch, 0f) : mouth;
                yield return MoveTip(holder, holderPort, into, 2.4f);
                yield return Jaws(holder, 1f, 0.3f);
                LetGo(owner);
                yield return Wait(0.8f);
                // Back out of the pouch along its own axis (3 cm toward the port), not 3 cm to the front: turned up
                // to the front wall it ran 15 mm through the wall past its cannula (l64, l72, l75).
                Vector3 pivotR = holderPort.transform.position;
                yield return MoveTip(holder, holderPort, into - (into - pivotR).normalized * 0.03f, 1.0f);
            }
            // The bag closes over the appendix and comes out with the port.
            int bagged = BagSpecimen();
            Debug.Log("[Surgeo] Lap surgeon: " + bagged + " particles of the appendix in the bag.");
            if (BagPouch != null) { Vector3 s0 = BagPouch.localScale; yield return Tween(0.8f, s => BagPouch.localScale = s0 * Mathf.Lerp(1f, 0.45f, s)); }
            yield return Withdraw(Bag, 2.4f);
            if (Procedure != null) Procedure.SpecimenOut = true;
            if (DissectWorld.Instance != null) DissectWorld.Instance.SpecimenOut();
        }

        // ------------------------------------------------------------------ played from a description (-surgeo-agent-plan)

        Dictionary<string, PlanStructure> _plan;

        Dictionary<string, PlanStructure> PlanBind()
        {
            if (_plan != null) return _plan;
            _plan = new Dictionary<string, PlanStructure>();
            if (Appendix != null) _plan["appendix"] = new PlanStructure { Name = "appendix", Tissue = Appendix, Line = new[] { AppendixBase, AppendixTip }, GrabRadius = AppendixGrabRadius, CutHalf = 0.009f, CutSteps = 24 };
            if (Mesoappendix != null)
            {
                // The sealer's bites: every second point of the bite line, and its last.
                var bites = new List<Vector3>();
                for (int k = 0; k < MesoBiteLine.Length; k += 2) bites.Add(MesoBiteLine[k]);
                if (MesoBiteLine.Length > 0 && MesoBiteLine.Length % 2 == 0) bites.Add(MesoBiteLine[MesoBiteLine.Length - 1]);
                var sheet = new PlanStructure { Name = "mesoappendix", Tissue = Mesoappendix };
                sheet.Lines["bites"] = bites.ToArray();
                _plan["mesoappendix"] = sheet;
            }
            // The terminal ileum: of its soft parts the one nearest the point the grasper takes it at.
            Vector3 aim = W(IleumPoint);
            SoftBodyObject near = null;
            float nearest = float.MaxValue;
            foreach (SoftBodyObject b in Ileum)
            {
                if (b == null || b.State == null) continue;
                for (int i = 0; i < b.State.ParticleCount; i++)
                {
                    float d = (b.GetParticleWorldPosition(i) - aim).sqrMagnitude;
                    if (d < nearest) { nearest = d; near = b; }
                }
            }
            if (near != null) _plan["terminal_ileum"] = new PlanStructure { Name = "terminal_ileum", Body = near, Line = new[] { IleumPoint }, HalfWidth = 0.008f, Reach = 0.012f, GrabRadius = IleumGrabRadius };
            return _plan;
        }

        protected override PlanStructure PlanFind(string name) => PlanBind().TryGetValue(name, out PlanStructure s) ? s : null;

        protected override LapInstrument PlanTool(string name)
        {
            switch (name)
            {
                case "grasper_left": return GrasperLeft;
                case "grasper_right": return GrasperRight;
                case "maryland": return Maryland;
                case "sealer": return Sealer;
                case "loop_applier": return LoopApplier;
                case "scissors": return Scissors;
                case "bag": return Bag;
                case "suction": return Suction;
            }
            return null;
        }

        static ProcedureTool PT(string name, string kind, LapInstrument i) => new ProcedureTool { Name = name, Kind = kind, DiameterMm = i != null ? i.ShaftRadius * 2000f : 5f };

        protected override ProcedureInventory PlanInventory() => new ProcedureInventory
        {
            Structures = new[]
            {
                new ProcedureStructure { Name = "appendix", Kind = "tube", LineFrom = "base on the caecum", LineTo = "tip", NeedsClosure = true, Frees = new[] { "mesoappendix", "appendix" } },
                new ProcedureStructure { Name = "mesoappendix", Kind = "sheet", Lines = new[] { "bites" } },
                new ProcedureStructure { Name = "terminal_ileum", Kind = "organ", LineFrom = "where it lies over the appendix", LineTo = "the same place" },
            },
            Tools = new[]
            {
                PT("grasper_left", "grasper", GrasperLeft), PT("grasper_right", "grasper", GrasperRight), PT("sealer", "sealer", Sealer),
                PT("loop_applier", "loop_applier", LoopApplier), PT("scissors", "scissors", Scissors), PT("bag", "bag", Bag), PT("suction", "suction", Suction),
            },
            Effects = new[] { "table_tilt" },
        };

        static ProcedureScriptStep PS(string title, params ProcedureAction[] actions) => new ProcedureScriptStep { Title = title, Actions = actions };

        /// <summary>The operation as a description (what the script above does, as data).</summary>
        protected override ProcedureScript PlanBuiltIn() => new ProcedureScript
        {
            Name = "Laparoscopic appendectomy",
            Steps = new[]
            {
                PS(PhaseTitles[7], new ProcedureAction { Verb = "effect", Effect = "table_tilt" }),
                PS(PhaseTitles[8],
                    new ProcedureAction { Verb = "grasp", Tool = "grasper_left", Structure = "terminal_ileum", Share = 0f },
                    new ProcedureAction { Verb = "retract", Tool = "grasper_left", Move = new[] { 20f, 35f, 11f } },
                    new ProcedureAction { Verb = "look", Structure = "appendix", Share = 0.5f, Distance = 70f, Seconds = 1.2f }),
                PS(PhaseTitles[9],
                    new ProcedureAction { Verb = "grasp", Tool = "grasper_right", Structure = "appendix", Share = 0.8f },
                    new ProcedureAction { Verb = "retract", Tool = "grasper_right", Move = new[] { -10f, 0f, 27f } }),
                PS(PhaseTitles[10],
                    new ProcedureAction { Verb = "release", Tool = "grasper_left" },
                    new ProcedureAction { Verb = "divide_sheet", Tool = "sealer", Structure = "mesoappendix", Line = "bites" }),
                PS(PhaseTitles[11], new ProcedureAction { Verb = "ligate", Tool = "loop_applier", Structure = "appendix", Shares = new[] { 0.08f, 0.14f, 0.32f } }),
                PS(PhaseTitles[12], new ProcedureAction { Verb = "divide", Tool = "scissors", Structure = "appendix", Share = 0.23f }),
                PS(PhaseTitles[13],
                    new ProcedureAction { Verb = "bag", Tool = "bag", Structure = "appendix" },
                    new ProcedureAction { Verb = "release", Tool = "grasper_right" }),
                PS(PhaseTitles[14], new ProcedureAction { Verb = "suction", Tool = "suction", Structure = "appendix", Share = 0.05f }),
            },
        };

        protected override int PlanFirstStep => 7;

        protected override IEnumerator PlanAccess()
        {
            // The wide port is sited before it goes in (the organs as they lie at rest): the first grasper needs it.
            if (PlanSiting) PlanSitePort(0);
            Enter(5);
            yield return PlaceWorkingPort(0, 3.0f, "05a_trocar_tenting_peritoneum");
            Done("05_left_lower_port");
            Enter(6);
            yield return PlaceWorkingPort(1, 2.6f, "06a_trocar_tenting_peritoneum");
            Done("06_suprapubic_port");
        }

        protected override IEnumerator PlanEffect(string name)
        {
            if (name != "table_tilt") yield break;
            Scope(W(AppendixBase) + Anterior * 0.03f + Cranial * 0.01f, 0.12f);
            yield return Wait(1.0f);
            if (Director != null && Director.TableTilt != null)
            {
                MeshBlend slide = Director.TableTilt;
                yield return Tween(6f, s => slide.SetWeight(s));
            }
            yield return Wait(0.8f);
        }

        /// <summary>One endoloop: the pusher comes out for the next loop after each.</summary>
        protected override IEnumerator PlanClip(PlanStructure s, float t, LapInstrument applier, Trocar port)
        {
            if (s.Tissue != Appendix || applier != LoopApplier) yield break;
            if (_ties.Count > 0 && applier.Port != null) yield return Withdraw(applier, 1.6f);
            yield return TieLoop(t, port);
        }

        protected override Func<bool> PlanThrough(PlanStructure s)
        {
            if (s.Tissue == Appendix) return () => { if (Pieces == null) return false; Pieces.ComputePieces(); return Pieces.AppendixPieces >= 2; };
            return null;
        }

        protected override IEnumerator PlanDivided(PlanStructure s, LapInstrument scissors, Trocar port)
        {
            if (s.Tissue != Appendix || Pieces == null || AppendixSupport == null) yield break;
            Pieces.ComputePieces();
            if (Pieces.FreePieceParticles.Count > 0) AppendixSupport.Release(new List<int>(Pieces.FreePieceParticles));
            Debug.Log("[Surgeo] Lap surgeon: appendix in " + Pieces.AppendixPieces + " pieces, free piece " + Pieces.FreePieceParticles.Count + " particles.");
        }

        protected override IEnumerator PlanBag(PlanStructure s, LapInstrument bag, Trocar port)
        {
            if (Appendix == null || Appendix.Body == null) yield break;
            List<LapInstrument> holding = PlanHolders(Appendix.Body);
            LapInstrument holder = holding.Count > 0 ? holding[0] : null;
            yield return BagOut(port, holder, holder != null ? holder.Port : null, holder != null ? PlanOwner(holder) : 0);
        }

        /// <summary>
        /// The divided appendix (the free piece) in the bag: its particles are held packed inside the pouch (their rest
        /// shape about its centre, at 45 %) and go wherever the bag goes.
        /// </summary>

        int BagSpecimen()
        {
            if (Pieces == null || Appendix == null || Appendix.Body == null || BagPouch == null) return 0;
            Pieces.ComputePieces();
            IReadOnlyList<int> free = Pieces.FreePieceParticles;
            if (free.Count == 0) return 0;
            SoftBodyObject body = Appendix.Body;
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
            // Packed in over the bag's closing (0.8 s), not at once.
            EaseHolds(body, _ownerBag, 0.8f);
            // On its way out through the wall in the bag (the stump stays): the surface probe and the static boundary
            // leave these particles out, as the gall bladder in its bag.
            LeavingHolds.Add((body, _ownerBag));
            // The mesoappendix lets go of the specimen (it had followed it out through the port, stretched into strips).
            if (Mesoappendix != null && Mesoappendix.TryGetComponent(out SheetAnchors anchors)) anchors.LetGoOf(free);
            if (DissectWorld.Instance != null) DissectWorld.Instance.Bagged(body, free);     // the world's particles they ride on are the specimen
            return free.Count;
        }

        /// <summary>
        /// The point at share t along the appendix (0 base, 1 tip) where it is now: the mean of the particles whose rest
        /// position lies within 3 mm of the plane across the rest axis there.
        /// </summary>
        /// <summary>The open loop round the appendix at the point (its ring across the axis), carried by the pusher.</summary>
        void HangLoop(Vector3 at, Vector3 axisW)
        {
            if (Loop == null || LoopApplier == null) return;
            Loop.SetParent(LoopApplier.transform, true);
            Loop.SetPositionAndRotation(at, Quaternion.LookRotation(axisW, Anterior));
        }

        Vector3 CurrentAxisPoint(float t)
        {
            Vector3 restPoint = W(Vector3.Lerp(AppendixBase, AppendixTip, t));
            Vector3 axis = (W(AppendixTip) - W(AppendixBase)).normalized;
            return TubePoint(Appendix != null ? Appendix.Body : null, restPoint, axis);
        }
    }
}
