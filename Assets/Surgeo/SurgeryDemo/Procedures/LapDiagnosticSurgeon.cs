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
    /// Plays a diagnostic laparoscopy with a peritoneal biopsy on the full body patient (<see cref="LapSurgeonBase"/> for
    /// the opening, the closing and how the instruments move), with three ports (umbilicus 12 mm for the scope, right
    /// lower quadrant 5 mm, suprapubic 5 mm): after the opening the two working ports under vision, the table tilted (the
    /// small bowel slides out of the left lower abdomen), the four quadrants looked at in turn, the nodule on the left
    /// lateral wall grasped and tented off the wall, the peritoneum cut round its base with scissors until it comes free,
    /// the specimen drawn into the grasper's jaws and out through the right lower port, the site looked at again; then
    /// the closing. What is simulated is the nodule's patch (a layered sheet, its rim held, cut by blade sweeps); what is
    /// scripted is the path of the instruments.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Surgeon (diagnostic laparoscopy)")]
    [DefaultExecutionOrder(100)]
    public sealed class LapDiagnosticSurgeon : LapSurgeonBase
    {
        public LapInstrument Grasper, Scissors;
        public LayeredTissueBody Nodule;
        public SoftBodyRestSupport NoduleSupport;
        [Tooltip("Counts the patch's pieces (its wall steps are not used here).")]
        public AppendectomyProcedure Pieces;
        public LapDiagnosticProcedure Procedure;

        [Header("Plan (patient root space: catalog frame)")]
        public Vector3 NoduleCentre, NoduleNormal = Vector3.left;
        [Tooltip("Points across the nodule's base (rest, top surface) the scissors cut along, in order, from beyond the rim to beyond the rim (the old cut, without the dissect world).")]
        public Vector3[] CutRing = Array.Empty<Vector3>();
        [Tooltip("A closed ring round the nodule's base (rest, top surface), in order: the scissors cut along it on the moving tissue when the dissect world holds the patch.")]
        public Vector3[] BaseRing = Array.Empty<Vector3>();
        [Tooltip("The four quadrants the scope looks at: right upper, left upper, pelvis, right lower.")]
        public Vector3[] Quadrants = Array.Empty<Vector3>();
        public float GrabRadius = 0.004f;
        [Tooltip("How far (m) the grasper tents the nodule off the wall.")]
        public float Tent = 0.012f;

        [Tooltip("The nodule is on the left lateral wall (the grasper's port in the right lower quadrant), else on the right.")]
        public bool SiteOnLeft = true;

        string[] _titles;

        /// <summary>The step titles (the grasper's port and the last quadrant are on the side away from the nodule).</summary>
        public string[] PhaseTitles
        {
            get
            {
                string port = SiteOnLeft ? "right lower" : "left lower", wall = SiteOnLeft ? "left" : "right";
                return _titles ??= new[]
                {
                    "Ready (P to start)", "Skin incision at the umbilicus", "Veress needle in, abdomen filled with gas (12 mmHg)", "Umbilical 12 mm port",
                    "Laparoscope in, survey of the abdomen", char.ToUpperInvariant(port[0]) + port.Substring(1) + " quadrant 5 mm port under vision", "Suprapubic 5 mm port under vision",
                    "Table tilted head down: the small bowel slides away", "Four quadrants inspected: liver, spleen, pelvis, " + port + " quadrant",
                    "Peritoneal nodule on the " + wall + " lateral wall grasped", "Base of the nodule cut with scissors", "Nodule lifted free and out through the " + port + " port",
                    "Biopsy site checked", "Ports out under vision, gas out", "Skin closed", "Done"
                };
            }
        }

        string[] QuadrantNames => new[] { "right_upper", "left_upper", "pelvis", SiteOnLeft ? "right_lower" : "left_lower" };

        protected override string[] Titles => PhaseTitles;
        protected override LapProcedure Recogniser => Procedure;

        /// <summary>The grasper's port (lower quadrant away from the nodule).</summary>
        Trocar PortRightLower => WorkingPorts.Length > 0 ? WorkingPorts[0] : null;
        Trocar PortSuprapubic => WorkingPorts.Length > 1 ? WorkingPorts[1] : null;

        int _ownerGrasp, _ownerSpecimen;

        protected override void Awake()
        {
            base.Awake();
            _ownerGrasp = GrabOwnerIds.Next();
            _ownerSpecimen = GrabOwnerIds.Next();
        }

        protected override void Start()
        {
            base.Start();
            // The patch is held where it was built, on the lining: moved with the organs the blends move (it overlapped
            // the colon as built and went with it), it rose 6 mm off the wall before the grasper came and went up to
            // 17 mm behind the lining (dx1, dx2).
            if (Nodule != null && Nodule.TryGetComponent(out BlendFollow follow)) { Destroy(follow); Debug.Log("[Surgeo] Lap surgeon: the nodule's patch stays where it was built (no blend follow)."); }
            // How the lining under the patch moves from the gas's shape (the patch was built on it) to its flat one.
            if (Nodule != null && Director != null && Director.Insufflation != null && Director.Clearance != null && Director.Clearance.Static.Count > 0)
            {
                MeshFilter lining = Director.Clearance.Static[0];
                Vector3 site = W(NoduleCentre), sum = Vector3.zero;
                int count = 0;
                foreach (MeshBlend.Entry e in Director.Insufflation.Entries)
                {
                    if (e.Filter != lining || e.From == null || e.To == null || !e.From.isReadable || !e.To.isReadable) continue;
                    Vector3[] from = e.From.vertices, to = e.To.vertices;
                    Transform t = e.Filter.transform;
                    for (int i = 0; i < from.Length && i < to.Length; i++)
                    {
                        Vector3 wt = t.TransformPoint(to[i]);
                        if ((wt - site).sqrMagnitude > 0.015f * 0.015f) continue;
                        sum += t.TransformPoint(from[i]) - wt;
                        count++;
                    }
                }
                if (count > 0) _gasOut = sum / count;
                Debug.Log("[Surgeo] Lap surgeon: the lining under the nodule moves " + (_gasOut.magnitude * 1000f).ToString("0.0") + " mm as the gas goes out (" + count + " vertices); the patch's holds go with it.");
            }
        }

        // The patch's holds (its pinned lower edge, its rest support) go with the lining as the gas goes out: held where
        // they were built on the lining in the gas, the cut edge was 3.6 to 4.4 mm behind it once the gas was out (dx10, dx15).
        Vector3 _gasOut;
        bool _gasFull;
        readonly Dictionary<long, (Vec3 at, Vec3 written)> _heldPlaces = new Dictionary<long, (Vec3, Vec3)>();

        /// <summary>The dissect world simulates the patch (-surgeo-dissect-world with the patch in its bodies).</summary>
        bool InWorld => Nodule != null && Nodule.Body != null && DissectWorld.Instance != null && DissectWorld.Instance.HoldsBody(Nodule.Body);
        bool _worldSeen;

        protected override void FixedUpdate()
        {
            base.FixedUpdate();
            if (InWorld)
            {
                // In the dissect world the patch's rim is pinned by the world's own particles, which go with the lining's
                // blends (DissectWorld: rims pinned on the wall). No hold set here from the scene: the gas shift of the pins
                // below and the rest support (held where it was built while the lining moved) are both off.
                if (!_worldSeen)
                {
                    _worldSeen = true;
                    if (NoduleSupport != null && NoduleSupport.enabled) NoduleSupport.enabled = false;
                    Debug.Log("[Surgeo] Lap surgeon: the nodule's patch is in the dissect world: its rim pinned by the world's particles with the lining, rest support off, no gas shift of its holds.");
                }
                return;
            }
            if (Nodule == null || Nodule.Body == null || Nodule.Body.State == null || _gasOut == Vector3.zero || Director == null || Director.Insufflation == null) return;
            float w = Director.Insufflation.Weight;
            // From when the gas is first full (before, the holds stay as built).
            if (w >= 0.99f) _gasFull = true;
            if (!_gasFull) return;
            SoftBodyObject body = Nodule.Body;
            int pin = Nodule.TryGetComponent(out SheetAnchors anchors) ? anchors.PinOwner : int.MinValue;
            int rest = NoduleSupport != null ? NoduleSupport.Owner : int.MinValue;
            Vec3 shift = CoreConvert.ToVec3(body.WorldToSim.MultiplyVector(_gasOut * (1f - w)));
            var items = body.State.Attachments.Items;
            for (int i = 0; i < body.State.Attachments.Count; i++)
            {
                int owner = items[i].Owner;
                if (owner != pin && owner != rest) continue;
                long key = ((long)owner << 32) | (uint)items[i].Particle;
                // A place another component set again (the anchors found again after the cut) is the new unshifted one.
                if (!_heldPlaces.TryGetValue(key, out var held) || Vec3.Distance(held.written, items[i].Target) > 1e-7f) held.at = items[i].Target;
                held.written = held.at + shift;
                items[i].Target = held.written;
                _heldPlaces[key] = held;
            }
        }

        protected override IEnumerable<SoftBodyObject> StaticContactBodies()
        {
            if (Nodule != null && Nodule.Body != null) yield return Nodule.Body;
        }

        /// <summary>The patch only lies on the lining.</summary>
        protected override bool JoinedToStatic(SoftBodyObject body) => false;

        protected override IEnumerator Run()
        {
            Vector3 centre = W(NoduleCentre), normal = D(NoduleNormal);
            SoftBodyObject body = Nodule != null ? Nodule.Body : null;

            // 1 to 4: skin incision, Veress and gas, umbilical port, scope in and survey.
            yield return OpenAbdomen();

            // 5. Right lower quadrant 5 mm port under vision.
            Enter(5);
            yield return PlaceWorkingPort(0, 2.6f, "05a_trocar_tenting_peritoneum");
            Done("05_right_lower_port");

            // 6. Suprapubic 5 mm port under vision.
            Enter(6);
            yield return PlaceWorkingPort(1, 2.6f, "06a_trocar_tenting_peritoneum");
            Done("06_suprapubic_port");

            // 7. Table tilted: the small bowel slides out of the left lower abdomen.
            Enter(7);
            Scope(centre + normal * 0.03f, 0.12f);
            yield return Wait(1.0f);
            if (Director != null && Director.TableTilt != null)
            {
                MeshBlend slide = Director.TableTilt;
                yield return Tween(5f, s => slide.SetWeight(s));
            }
            yield return Wait(0.8f);
            Done("07_table_tilted");

            // 8. The four quadrants in turn, then the nodule found on the left lateral wall.
            Enter(8);
            for (int q = 0; q < Quadrants.Length; q++)
            {
                Scope(W(Quadrants[q]), 0.11f);
                yield return Wait(2.4f);
                Moment("08" + (char)('a' + q) + "_" + (q < QuadrantNames.Length ? QuadrantNames[q] : "quadrant"));
                if (Procedure != null) Procedure.QuadrantsSeen++;
            }
            Scope(centre + normal * 0.004f, 0.075f);
            yield return Wait(1.8f);
            Done("08_quadrants_inspected");

            // 9. The grasper takes the nodule in its middle and tents it off the wall.
            Enter(9);
            if (Grasper != null && PortRightLower != null && body != null)
            {
                yield return InsertInto(Grasper, PortRightLower, 0.06f, 2.4f);
                int held = 0;
                yield return GripSurface(Grasper, PortRightLower, body, centre + normal * 0.002f, 0.01f, GrabRadius, _ownerGrasp, 2.2f, (g, h) => held = h);
                Debug.Log("[Surgeo] Lap surgeon: nodule held at " + held + " particles.");
                Moment("09a_nodule_held");
                // Held where it lies (2 mm off the wall): cut on a tent, the blade's line ran over a surface that moved
                // under it and broke into 3 to 11 incisions that never met (dx6); cut flat, one stroke frees it.
                yield return MoveTip(Grasper, PortRightLower, Grasper.Tip.position + normal * 0.002f, 1.0f);
            }
            Scope(centre + normal * 0.006f, 0.07f);
            yield return Wait(1.0f);
            Done("09_nodule_held");

            // 10. Scissors across the base of the tent until the nodule comes free.
            Enter(10);
            CuttableObject cut = Nodule != null ? Nodule.GetComponent<CuttableObject>() : null;
            if (InWorld && Scissors != null && PortSuprapubic != null && body != null && cut != null && BaseRing.Length >= 6)
            {
                yield return InsertInto(Scissors, PortSuprapubic, 0.05f, 2.2f);
                int cuts = 0;
                bool free = false;
                // Round the base on the tissue as it lies (tented by the grasp): up to three passes, the later ones 0.6 mm
                // nearer the middle. The world's blocks across the ring let go of the particles on its other side; a closed
                // ring parts the blocks all round (BodyPieces counts the pieces by the blocks they still share).
                for (int round = 0; round < 3 && !free; round++)
                {
                    int c = 0;
                    yield return RingCutWorld(cut, body, round, m => c = m);
                    cuts += c;
                    if (round == 0) Moment("10a_base_cut");
                    free = WorldPieces(body, "after pass " + round + " of the ring");
                }
                Debug.Log("[Surgeo] Lap surgeon: scissors swept round the base " + cuts + " times; the nodule is " + (free ? "free" : "NOT free") + " in the dissect world.");
                yield return Withdraw(Scissors, 1.6f);
            }
            else if (Scissors != null && PortSuprapubic != null && body != null && cut != null && CutRing.Length >= 3)
            {
                yield return InsertInto(Scissors, PortSuprapubic, 0.05f, 2.2f);
                int cuts = 0;
                bool free = false;
                // Up to three passes across the base, the later ones 1 mm nearer the held edge.
                for (int round = 0; round < 3 && !free; round++)
                {
                    int c = 0;
                    yield return RingCut(cut, body, round, m => c = m);
                    cuts += c;
                    if (round == 0) Moment("10a_base_cut");
                    if (Pieces != null)
                    {
                        Pieces.ComputePieces();
                        free = Pieces.AppendixPieces >= 2 && Pieces.FreePieceFraction >= 0.1f;
                    }
                }
                Debug.Log("[Surgeo] Lap surgeon: scissors cut the peritoneum " + cuts + " times, " + (Nodule.Model != null ? Nodule.Model.Incisions.Count + " incisions, " : "") +
                          (Pieces != null ? "patch in " + Pieces.AppendixPieces + " pieces, free piece " + Pieces.FreePieceParticles.Count + " particles" : "") + ".");
                if (Pieces != null && NoduleSupport != null && Pieces.FreePieceParticles.Count > 0) NoduleSupport.Release(new List<int>(Pieces.FreePieceParticles));
                yield return Withdraw(Scissors, 1.6f);
            }
            Done("10_biopsy_cut_free");

            // 11. The nodule lifted off the wall, drawn into the jaws and out through the grasper's port.
            Enter(11);
            if (Grasper != null && body != null && PortRightLower != null)
            {
                yield return MoveTip(Grasper, PortRightLower, Grasper.Tip.position + normal * Tent, 1.8f);
                Moment("11a_nodule_lifted_free");
                int packed = InWorld ? PackSpecimenWorld(body) : PackSpecimen(body);
                Debug.Log("[Surgeo] Lap surgeon: " + packed + " particles of the nodule in the grasper's jaws.");
                Scope(Grasper.Tip.position, 0.07f);
                yield return Wait(0.9f);
                Moment("11b_specimen_in_jaws");
                yield return Withdraw(Grasper, 2.2f);
                if (Procedure != null && packed > 0) Procedure.SpecimenOut = true;
                if (packed > 0 && InWorld) DissectWorld.Instance.SpecimenOut();     // out through the port: its particles taken away
            }
            Done("11_biopsy_out");

            // 12. The site looked at again (the cut edge of the peritoneum, the wall behind).
            Enter(12);
            Scope(centre + normal * 0.004f, 0.07f);
            yield return Wait(2.2f);
            Done("12_site_checked");

            // 13 to 15: ports out under vision, gas out, skin closed, done.
            yield return CloseAbdomen(13, 14, 15);
        }

        /// <summary>
        /// Scissors across the base of the tented nodule: blade sweeps along the cut line (rest points beyond the rim on
        /// both sides) one after another every physics step, the line's points found where the tissue is now for every
        /// sweep (it moves as the tension of the tent lets go), the blade's tip 8 mm under the sheet; the jaws close
        /// along the way and follow the blade, kept off the soft bodies. Reports how many sweeps cut.
        /// </summary>
        IEnumerator RingCut(CuttableObject cut, SoftBodyObject body, int round, Action<int> done)
        {
            int n = CutRing.Length, count = 0;
            Vector3 Now(float share)
            {
                float f = Mathf.Clamp01(share) * (n - 1);
                int k = Mathf.Min(n - 2, Mathf.FloorToInt(f));
                Vector3 rest = Vector3.Lerp(W(CutRing[k]), W(CutRing[k + 1]), f - k);
                // Beyond the rim no particle is near: the rest point, moved as the nearest part of the patch moved.
                return Inward(CurrentNear(body, rest, 0.0025f), round);
            }
            Vector3 start = Now(0f);
            Scope(Now(0.5f), 0.065f);
            yield return Jaws(Scissors, 1f, 0.2f);
            yield return MoveTipOriented(Scissors, PortSuprapubic, start, SheetNormal(body, Now(0.2f)), 0.9f);
            // The scissors snip along the line (the jaws open and close as they go) ...
            const int snips = 30;
            for (int i = 0; i < snips; i++)
            {
                while (Paused) yield return _wait;
                Scissors.Jaw = 1f - (float)(i % 10 + 1) / 10f;
                Through(Scissors, PortSuprapubic, SoftClearGoal(Scissors, PortSuprapubic, Now((float)(i + 1) / snips), false), 0f);
                yield return _wait;
            }
            // ... and the line is cut in one physics step on the patch as it was built: its particles are put at their rest
            // places for the cut and given back their moves after it. Cut on the tissue as it lay (moved by the grasp and
            // the gas, the wound gaping), the stroke broke into 2 to 10 incisions that never met and the nodule came free
            // in some runs and not in others (dx7 to dx14); on the rest shape it is the one straight cut that frees it
            // (BiopsyRingCutTests).
            SoftBodyState s = body.State;
            int before = s.ParticleCount;
            var move = new Vec3[before];
            var prevMove = new Vec3[before];
            for (int i = 0; i < before; i++)
            {
                move[i] = s.Positions[i] - s.RestPositions[i];
                prevMove[i] = s.PrevPositions[i] - s.RestPositions[i];
                s.Positions[i] = s.RestPositions[i];
                s.PrevPositions[i] = s.RestPositions[i];
            }
            Vector3 sheet = D(NoduleNormal).normalized, shift = Vector3.zero;
            if (round > 0)
            {
                Vector3 d = W(CutRing[n / 2]) - W(NoduleCentre);
                d -= sheet * Vector3.Dot(d, sheet);
                if (d.sqrMagnitude > 1e-8f) shift = d.normalized * (0.001f * round);
            }
            Vector3 RestAt(float share)
            {
                float f = Mathf.Clamp01(share) * (n - 1);
                int k = Mathf.Min(n - 2, Mathf.FloorToInt(f));
                return Vector3.Lerp(W(CutRing[k]), W(CutRing[k + 1]), f - k) + shift;
            }
            const int steps = 24;
            Nodule.ResetBlade();
            for (int i = 0; i < steps; i++)
            {
                Vector3 a = RestAt((float)i / steps), b = RestAt((float)(i + 1) / steps);
                Vector3 along = b - a;
                if (along.sqrMagnitude < 1e-10f) continue;
                along.Normalize();
                var sweep = new BladeSweep(CoreConvert.ToVec3(a + sheet * 0.008f), CoreConvert.ToVec3(a - sheet * 0.008f), CoreConvert.ToVec3(b + sheet * 0.008f), CoreConvert.ToVec3(b - sheet * 0.008f), CoreConvert.ToVec3(Vector3.Cross(along, sheet).normalized), 0.3f, 5f, 7334);
                if (cut.TryCut(in sweep, 5f, out CutResult r)) count++;
            }
            // The moves given back (the cut may have shifted a particle's rest place: the move is kept, not the place); a
            // particle the cut made takes the move of the nearest old one at rest.
            for (int i = 0; i < s.ParticleCount; i++)
            {
                int j = i;
                if (i >= before)
                {
                    float best = float.MaxValue;
                    for (int k = 0; k < before; k++)
                    {
                        float dk = Vec3.Distance(s.RestPositions[i], s.RestPositions[k]);
                        if (dk < best) { best = dk; j = k; }
                    }
                }
                s.Positions[i] = s.Positions[i] + move[j];
                s.PrevPositions[i] = s.PrevPositions[i] + prevMove[j];
            }
            Nodule.ResetBlade();
            yield return Jaws(Scissors, 0f, 0.2f);
            Debug.Log("[Surgeo] Lap surgeon: cut across the base, pass " + round + ": " + count + " sweeps cut, " + (Nodule.Model != null ? Nodule.Model.Incisions.Count : 0) + " incisions.");
            done?.Invoke(count);
        }

        /// <summary>
        /// Scissors round the base of the tented nodule in the dissect world: a closed ring of blade sweeps, one a physics
        /// step, each between two points of the ring found where the tissue is now (CurrentNear on the rest ring: the tent
        /// and the gas move it), the blade 8 mm either side of the sheet across it, each sweep a little longer than its
        /// span so that neighbours overlap. Through CuttableObject.TryCut, so the old body is cut too and the world gets
        /// every sweep (AnySweep). Waits until the world has worked them all off. Reports the sweeps sent.
        /// </summary>
        IEnumerator RingCutWorld(CuttableObject cut, SoftBodyObject body, int round, Action<int> done)
        {
            DissectWorld world = DissectWorld.Instance;
            int n = BaseRing.Length, count = 0;
            Vector3 centre = W(NoduleCentre), sheet = D(NoduleNormal).normalized;
            float inset = 0.0006f * round;
            Vector3 RestAt(int k)
            {
                Vector3 p = W(BaseRing[((k % n) + n) % n]);
                Vector3 d = centre - p;
                d -= sheet * Vector3.Dot(d, sheet);
                return d.sqrMagnitude > 1e-10f ? p + d.normalized * inset : p;
            }
            Vector3 Now(int k) => CurrentNear(body, RestAt(k), 0.0018f);
            Scope(CurrentNear(body, centre, 0.003f), 0.065f);
            yield return Jaws(Scissors, 1f, 0.2f);
            Vector3 first = Now(0);
            yield return MoveTipOriented(Scissors, PortSuprapubic, first, SheetNormal(body, first), 0.9f);
            const float depth = 0.008f, overlap = 0.0005f;
            for (int i = 0; i < n; i++)
            {
                while (Paused) yield return _wait;
                Vector3 a = Now(i), b = Now(i + 1);
                Scissors.Jaw = 1f - (float)(i % 6 + 1) / 6f;
                Through(Scissors, PortSuprapubic, SoftClearGoal(Scissors, PortSuprapubic, b, false), 0f);
                Vector3 along = b - a;
                float len = along.magnitude;
                if (len > 1e-5f)
                {
                    along /= len;
                    Vector3 nrm = SheetNormal(body, (a + b) * 0.5f);
                    nrm -= along * Vector3.Dot(nrm, along);
                    if (nrm.sqrMagnitude < 1e-8f) nrm = sheet;
                    nrm.Normalize();
                    Vector3 a2 = a - along * overlap, b2 = b + along * overlap;
                    var sweep = new BladeSweep(CoreConvert.ToVec3(a2 + nrm * depth), CoreConvert.ToVec3(a2 - nrm * depth), CoreConvert.ToVec3(b2 + nrm * depth), CoreConvert.ToVec3(b2 - nrm * depth), CoreConvert.ToVec3(Vector3.Cross(along, nrm).normalized), 0.3f, 5f, 7334);
                    cut.TryCut(in sweep, 5f, out CutResult r);
                    count++;
                }
                yield return _wait;
            }
            // the world works the sweeps off from the particles' positions read back a step or two later
            float waited = 0f;
            while (world != null && world.CutsPending && waited < 3f) { waited += Time.fixedDeltaTime; yield return _wait; }
            yield return Jaws(Scissors, 0f, 0.2f);
            Debug.Log("[Surgeo] Lap surgeon: ring round the base, pass " + round + ": " + count + " blade sweeps on the moving tissue (" + (inset * 1000f).ToString("0.0") + " mm in), the world's cuts worked off in " + waited.ToString("0.00") + " s" + (world != null && world.CutsPending ? " (STILL PENDING)" : "") + ".");
            done?.Invoke(count);
        }

        /// <summary>Counts the patch's pieces in the dissect world and logs them; true when a free piece (no pinned particle) of at least the procedure's share of the patch is apart.</summary>
        bool WorldPieces(SoftBodyObject body, string when)
        {
            DissectWorld world = DissectWorld.Instance;
            var sizes = new List<int>();
            _worldFreeOld.Clear();
            if (world == null || !world.BodyPieces(body, out int pieces, out int held, out int freeN, _worldFreeOld, sizes)) return false;
            float share = held + freeN > 0 ? freeN / (float)(held + freeN) : 0f;
            float need = Procedure != null ? Procedure.FreeFraction : 0.1f;
            bool free = pieces >= 2 && freeN > 0 && share >= need;
            sizes.Sort((x, y) => Math.Abs(y).CompareTo(Math.Abs(x)));
            var shown = new List<string>();
            for (int i = 0; i < sizes.Count && i < 8; i++) shown.Add(sizes[i] < 0 ? (-sizes[i]) + " held" : sizes[i].ToString());
            Debug.Log("[Surgeo] Lap surgeon: nodule pieces in the dissect world " + when + ": " + pieces + " (" + string.Join(", ", shown) + (sizes.Count > 8 ? ", ..." : "") + "), held " + held + " particles, free piece " + freeN + " particles (" + (share * 100f).ToString("0") + " % of the patch), " + _worldFreeOld.Count + " old particles ride on it: " + (free ? "FREE" : "not free") + ".");
            if (Procedure != null && free) Procedure.WorldCutFree = true;
            return free;
        }

        readonly List<int> _worldFreeOld = new List<int>();

        /// <summary>
        /// The free piece in the dissect world packed into the grasper's jaws (as <see cref="PackSpecimen"/>: a third of its
        /// rest shape about the jaws, eased in, following them), and given to the world as the specimen (Bagged), which then
        /// lets go of the fields and the other particles on its way out through the port (SpecimenLeaving).
        /// </summary>
        int PackSpecimenWorld(SoftBodyObject body)
        {
            DissectWorld world = DissectWorld.Instance;
            if (world == null || body.State == null || Grasper == null) return 0;
            if (!WorldPieces(body, "before the specimen is taken") || _worldFreeOld.Count == 0) return 0;
            var free = new List<int>(_worldFreeOld);
            LetGo(_ownerGrasp);
            Matrix4x4 m = body.SimToWorld;
            Vector3 c = Vector3.zero;
            foreach (int p in free) c += m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
            c /= free.Count;
            Vector3 jaws = Grasper.Tip.position;
            foreach (int p in free)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
                body.AddAttachment(p, jaws + (rest - c) * 0.33f, 1e-5f, 1f, _ownerSpecimen, 0f);
            }
            AddHold(body, _ownerSpecimen, Grasper.Tip);
            EaseHolds(body, _ownerSpecimen, 0.6f);
            LeavingHolds.Add((body, _ownerSpecimen));
            world.Bagged(body, free);
            world.SpecimenLeaving(true);
            return free.Count;
        }

        /// <summary>A cut line point moved 1 mm per pass toward the held edge (the rest of the line was left joined).</summary>
        Vector3 Inward(Vector3 p, int round)
        {
            if (round == 0 || Nodule == null || CutRing.Length < 2) return p;
            Vector3 c = CurrentNear(Nodule.Body, W(NoduleCentre), 0.003f);
            Vector3 mid = CurrentNear(Nodule.Body, W(CutRing[CutRing.Length / 2]), 0.0025f);
            Vector3 d = mid - c;
            return d.sqrMagnitude > 1e-8f ? p + d.normalized * (0.001f * round) : p;
        }
        /// <summary>
        /// The cut free nodule packed into the grasper's jaws: its particles held at a third of their rest shape about the
        /// jaws (eased over 0.6 s) and following them; leaving holds, so the probes leave it out as it goes out through
        /// the wall (as a bagged specimen).
        /// </summary>
        int PackSpecimen(SoftBodyObject body)
        {
            if (Pieces == null || body.State == null || Grasper == null) return 0;
            Pieces.ComputePieces();
            IReadOnlyList<int> free = Pieces.FreePieceParticles;
            if (Pieces.AppendixPieces < 2 || free.Count == 0 || Pieces.FreePieceFraction < 0.1f) return 0;
            LetGo(_ownerGrasp);
            Matrix4x4 m = body.SimToWorld;
            Vector3 c = Vector3.zero;
            foreach (int p in free) c += m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
            c /= free.Count;
            Vector3 jaws = Grasper.Tip.position;
            foreach (int p in free)
            {
                Vector3 rest = m.MultiplyPoint3x4(CoreConvert.ToVector3(body.State.RestPositions[p]));
                body.AddAttachment(p, jaws + (rest - c) * 0.33f, 1e-5f, 1f, _ownerSpecimen, 0f);
            }
            AddHold(body, _ownerSpecimen, Grasper.Tip);
            EaseHolds(body, _ownerSpecimen, 0.6f);
            LeavingHolds.Add((body, _ownerSpecimen));
            return free.Count;
        }
    }
}
