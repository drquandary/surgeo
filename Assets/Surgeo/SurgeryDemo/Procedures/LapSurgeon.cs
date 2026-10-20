using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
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
                    Loop.gameObject.SetActive(true);
                    Loop.SetParent(LoopApplier.transform, false);
                    Loop.localPosition = LoopApplier.Tip.localPosition + Vector3.forward * 0.012f;
                    Loop.localRotation = Quaternion.identity;
                    Loop.localScale = Vector3.one;
                    yield return InsertInto(LoopApplier, PortLeftLower, 0.03f, 2.0f);
                    Vector3 tipP = CurrentAxisPoint(1f);
                    Scope(Vector3.Lerp(tipP, CurrentAxisPoint(t), 0.5f), 0.08f);
                    // Over the tip and slid down the appendix to its place: the pusher's tip beside the appendix on the
                    // port's side (its surface, the shaft and 2.5 mm out from the axis), the open loop round the appendix
                    // (the tip had gone down the appendix's axis: the pusher's shaft through the appendix, l29).
                    Vector3 axisW = (CurrentAxisPoint(1f) - CurrentAxisPoint(0f)).normalized;
                    Vector3 place = CurrentAxisPoint(t);
                    Vector3 side = Vector3.ProjectOnPlane(PortLeftLower.transform.position - place, axisW);
                    side = side.sqrMagnitude > 1e-8f ? side.normalized : Vector3.ProjectOnPlane(Anterior, axisW).normalized;
                    float beside = TubeRadius(Appendix != null ? Appendix.Body : null, place, axisW) + LoopApplier.ShaftRadius + 0.0025f;
                    // Turned round the appendix (both ways, the smaller turn first) until the pusher reaches both its
                    // places with its shaft clear of every soft body (on the port's side it went into the ileum, l36).
                    Vector3 side0 = side;
                    for (int k = 0; k <= 12; k++)
                    {
                        float angle = (k % 2 == 1 ? 1f : -1f) * 15f * ((k + 1) / 2);
                        side = Quaternion.AngleAxis(angle, axisW) * side0;
                        if (ShaftClearOfAll(PortLeftLower, tipP + axisW * 0.02f + side * beside, 0.002f) && ShaftClearOfAll(PortLeftLower, place + axisW * 0.012f + side * beside, 0.002f)) break;
                    }
                    yield return MoveTip(LoopApplier, PortLeftLower, tipP + axisW * 0.02f + side * beside, 1.6f);
                    HangLoop(tipP + axisW * 0.02f, axisW);
                    yield return MoveTip(LoopApplier, PortLeftLower, place + axisW * 0.012f + side * beside, 2.2f);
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
                        StartCoroutine(MoveTip(LoopApplier, PortLeftLower, push, 1.2f));
                        yield return Tween(1.2f, s => tie.Radius = Mathf.Lerp(r0, LoopTiedRadius, s * s * (3f - 2f * s)));
                        if (_ties.Count == 1) Moment("11a_first_loop_tied");
                        Debug.Log("[Surgeo] Lap surgeon: endoloop " + placed.name + " tied on " + tie.Count + " particles, radius " + (r0 * 1000f).ToString("F1") + " mm to " + (tie.Radius * 1000f).ToString("F1") + " mm.");
                    }
                    else
                    {
                        placed.localScale = Loop.localScale;
                    }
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
            if (Bag != null && PortLeftLower != null)
            {
                yield return InsertInto(Bag, PortLeftLower, 0.07f, 2.2f);
                // The bag unfolds out of its introducer (it had appeared whole), at 60 % of its size, its mouth drawn up in
                // 1 cm steps until the pouch below it lies in the gas (as in the cholecystectomy: the pouch hung into the
                // bowel and the appendix was packed 11 mm into the descending colon, l42).
                const float bagScale = 0.6f;
                if (BagPouch != null) yield return ShowGrowing(BagPouch, 0.8f, 0.12f, bagScale);
                Vector3 mouth0 = appCentre + Anterior * 0.02f, mouth = mouth0;
                int lifted = 0;
                for (; lifted <= 6; lifted++)
                {
                    mouth = mouth0 + Anterior * (0.01f * lifted);
                    if (PouchInGas(PortLeftLower, mouth, bagScale, 0.05f)) break;
                }
                Debug.Log("[Surgeo] Lap surgeon: the bag's mouth " + (Mathf.Min(lifted, 6) * 10) + " mm above where it was set" + (lifted > 6 ? ", its pouch still meets the organs" : ", its pouch in the gas") + ".");
                yield return MoveTip(Bag, PortLeftLower, mouth, 1.8f);
                if (GrasperRight != null && PortSuprapubic != null)
                {
                    Vector3 into = BagPouch != null ? BagPoint(BagPouch, 0f) : mouth;
                    yield return MoveTip(GrasperRight, PortSuprapubic, into, 2.4f);
                    yield return Jaws(GrasperRight, 1f, 0.3f);
                    LetGo(_ownerRight);
                    yield return Wait(0.8f);
                    // Back out of the pouch along its own axis (3 cm toward the port), not 3 cm to the front: turned up
                    // to the front wall it ran 15 mm through the wall past its cannula (l64, l72, l75).
                    Vector3 pivotR = PortSuprapubic.transform.position;
                    yield return MoveTip(GrasperRight, PortSuprapubic, into - (into - pivotR).normalized * 0.03f, 1.0f);
                }
                // The bag closes over the appendix and comes out with the port.
                int bagged = BagSpecimen();
                Debug.Log("[Surgeo] Lap surgeon: " + bagged + " particles of the appendix in the bag.");
                if (BagPouch != null) { Vector3 s0 = BagPouch.localScale; yield return Tween(0.8f, s => BagPouch.localScale = s0 * Mathf.Lerp(1f, 0.45f, s)); }
                yield return Withdraw(Bag, 2.4f);
                if (Procedure != null) Procedure.SpecimenOut = true;
            }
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
        /// The divided appendix (the free piece) in the bag: its particles are held packed inside the pouch (their rest
        /// shape about its centre, at 45 %) and go wherever the bag goes.
        /// </summary>
        /// <summary>
        /// With the static boundary on (it puts the held tissue back out of the anatomy), jaws that hold the appendix stop
        /// 4 mm from the static anatomy: at 10 mm the grasper carrying it to the bag by the left lower port went 3 of 58 mm
        /// and only 24 particles went into the bag (l64).
        /// </summary>
        protected override float JawsClearance => Boundary != null && Boundary.isActiveAndEnabled ? Mathf.Min(HeldClearance, 0.004f) : HeldClearance;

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
