using UnityEngine;

namespace Surgeo.Runtime
{
    public enum LapTool { Scope, Grasper, Dissector, Scissors, Sealer, Suction, LoopApplier, BagIntroducer, VeressNeedle, Scalpel, NeedleDriver, Hook, ClipApplier }

    /// <summary>
    /// A laparoscopic instrument: a long shaft along its local +Z (handle at the origin, the working point Tip at the
    /// end), jaws that open about their local X axis, and an optional port it passes through. Through a port the
    /// instrument moves like a lever about the port's pivot in the abdominal wall (the fulcrum): <see cref="PlaceTip"/>
    /// puts the tip at a point with the shaft through the pivot, turned about the shaft by a roll angle.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Lap Instrument")]
    public sealed partial class LapInstrument : MonoBehaviour
    {
        public LapTool Tool = LapTool.Grasper;
        [Tooltip("The working point between the jaws; its forward is the shaft axis.")]
        public Transform Tip;
        public Transform JawA, JawB;
        [Tooltip("How far each jaw turns open (degrees).")]
        public float JawOpenDegrees = 28f;
        [Tooltip("Only jaw A moves (single action jaws: scissors with one fixed blade, a sealer's lower jaw fixed).")]
        public bool SingleAction;
        [Range(0f, 1f)] public float Jaw;
        public float ShaftRadius = 0.0025f;

        // Geometry of LapInstrumentFactory.Hook. The local Tip is on the bend,
        // 1.5 mm off axis. Only the factory wire profile uses this opt-in path.
        public static readonly bool WireOn = SurgeoCommandLine.RawValue("-surgeo-lap-hook-wire") == "1";
        public const float WireRadius = 0.0006f;
        public bool WireHook => WireOn && Tool == LapTool.Hook && Tip != null && Tip.parent == transform &&
            JawA == null && JawB == null && Mathf.Abs(Tip.localPosition.y - 0.0015f) < 1e-5f &&
            Mathf.Abs(Tip.localPosition.x) < 1e-5f && Mathf.Abs(ShaftRadius - 0.0025f) < 1e-5f;

        public struct WirePose
        {
            public Vector3 Root, Bend, End;
            public WirePose(Vector3 tip, Quaternion rotation, Vector3 localTip)
            {
                Bend = tip - rotation * new Vector3(localTip.x, localTip.y, 0f);
                Root = Bend - rotation * Vector3.forward * 0.009f;
                End = Bend + rotation * Vector3.up * 0.004f;
            }
        }
        public WirePose CurrentWire => new WirePose(Tip.position, transform.rotation, Tip.localPosition);
        // The working point is off axis. Solve for its lateral component
        // while keeping the shaft centerline through the simulated pivot.
        public Quaternion WireRotation(Vector3 tip, Vector3 pivot, Vector3 upHint, float roll)
        {
            Vector3 delta = tip - pivot;
            float distance = delta.magnitude;
            Vector3 line = distance > 1e-5f ? delta / distance : transform.forward;
            Quaternion straight = TipRotation(line, upHint, roll);
            float offset = Tip.localPosition.y;
            if (distance <= Mathf.Abs(offset)) return straight;
            float depth = Mathf.Sqrt(distance * distance - offset * offset);
            Vector3 lateral = straight * Vector3.up;
            return Quaternion.LookRotation((depth * line - offset * lateral) / distance,
                                           (offset * line + depth * lateral) / distance);
        }

        public static Quaternion TipRotation(Vector3 axis, Vector3 upHint, float roll)
        {
            Vector3 up = Vector3.ProjectOnPlane(upHint, axis);
            if (up.sqrMagnitude < 1e-8f) up = Vector3.ProjectOnPlane(Vector3.up, axis);
            if (up.sqrMagnitude < 1e-8f) up = Vector3.ProjectOnPlane(Vector3.forward, axis);
            return Quaternion.AngleAxis(roll, axis) * Quaternion.LookRotation(axis, up.normalized);
        }
        [Tooltip("The port the instrument is in (null: free).")]
        public Trocar Port;
        [Tooltip("Energy: the sealer is sealing (smoke, steam; the procedure reads it).")]
        public bool Active;
        [Tooltip("The jaws hold tissue (set by the surgeon script): the organs do not give way round the jaws, the held tissue lies between them.")]
        public bool Holding;
        /// <summary>The scripted surgeon is working on tissue with this tool (grasp, clip, tie, cut: from its approach until its jaws reopen and it withdraws): with -surgeo-lap-tip-colliders 2 it pushes none of the world's particles then.</summary>
        [System.NonSerialized] public bool Engaged;

        Quaternion _restA, _restB;
        bool _haveRest;

        void Awake() => CacheRest();

        /// <summary>The enabled instruments (for the particle world's tip shapes).</summary>
        public static readonly System.Collections.Generic.List<LapInstrument> All = new System.Collections.Generic.List<LapInstrument>();
        void OnEnable() { if (!All.Contains(this)) All.Add(this); }
        void OnDisable() { All.Remove(this); }

        /// <summary>
        /// "-surgeo-lap-tip-colliders 1": the working end (jaws, hook, tip) as a capsule for the particle world, from the jaws' hinge to
        /// the end of the jaws. False while the instrument holds or burns (it must reach its tissue) or is a scope.
        /// </summary>
        /// <summary>
        /// -surgeo-static-dent: appends this instrument's capsules (world space) to a, b, r from index n: the shaft (0.1 m from the handle to the jaws' hinge)
        /// and, for a tool that has a working end, the jaws / tip whether or not it holds. Returns the new count.
        /// </summary>
        public int DentCapsules(Vector3[] a, Vector3[] b, float[] r, int n)
        {
            if (Tip == null || n + 2 > a.Length) return n;
            float work = JawA != null && JawA.parent != null && JawA.parent != transform ? JawA.parent.localPosition.z
                       : Tool == LapTool.Hook ? Tip.localPosition.z - 0.009f
                       : Tip.localPosition.z - 0.004f;
            Vector3 axis = transform.forward;
            Vector3 hinge = transform.TransformPoint(new Vector3(0f, 0f, work));
            a[n] = transform.TransformPoint(new Vector3(0f, 0f, 0.1f)); b[n] = hinge; r[n] = ShaftRadius + 0.0008f; n++;
            if (WireHook && n + 2 <= a.Length)
            {
                WirePose wire = CurrentWire;
                a[n] = wire.Root; b[n] = wire.Bend; r[n++] = WireRadius;
                a[n] = wire.Bend; b[n] = wire.End; r[n++] = WireRadius;
                return n;
            }
            if (Tool != LapTool.Scope)
            {
                Vector3 p1 = Tip.position + axis * Mathf.Max(0.002f, JawReach());
                if (Vector3.Dot(p1 - hinge, axis) < 0.002f) p1 = hinge + axis * 0.002f;
                a[n] = hinge; b[n] = p1; r[n] = ShaftRadius * 1.3f + 0.0005f; n++;
            }
            return n;
        }

        public bool TipCapsule(out Vector3 p0, out Vector3 p1, out float radius)
        {
            p0 = p1 = Vector3.zero; radius = 0f;
            if (Tool == LapTool.Scope || Holding || Active || Tip == null) return false;
            float work = JawA != null && JawA.parent != null && JawA.parent != transform ? JawA.parent.localPosition.z
                       : Tool == LapTool.Hook ? Tip.localPosition.z - 0.009f
                       : Tip.localPosition.z - 0.004f;
            Vector3 axis = transform.forward;
            p0 = transform.TransformPoint(new Vector3(0f, 0f, work));
            p1 = Tip.position + axis * Mathf.Max(0.002f, JawReach());
            if (Vector3.Dot(p1 - p0, axis) < 0.002f) p1 = p0 + axis * 0.002f;
            radius = ShaftRadius * 1.3f + 0.0005f;
            return true;
        }

        void CacheRest()
        {
            if (_haveRest) return;
            if (JawA != null) _restA = JawA.localRotation;
            if (JawB != null) _restB = JawB.localRotation;
            _haveRest = true;
        }

        /// <summary>
        /// Instruments press on the organs, they do not plough through them ("-surgeo-tool-press"): where the organs would
        /// have to give way to an instrument (OrganGive's need for it, the frame before) more than PressDepth
        /// ("-surgeo-tool-press-mm", 6), the instrument is drawn back along its shaft by the excess, at most PressStep a frame
        /// and PressMaxRetract in all, and goes back in at PressStep a frame once the need is under it. Every PlaceTip's tip
        /// is drawn back by Retract, so a scripted or a hand held instrument is held the same way. Cost: one look up of
        /// the give's contacts a frame per instrument.
        /// </summary>
        public static readonly bool Press = SurgeoCommandLine.Has("-surgeo-tool-press");
        public static float PressDepth = ReadMm("-surgeo-tool-press-mm", 6f);
        public static readonly bool PressWorking = SurgeoCommandLine.Has("-surgeo-tool-press-working");
        public static float PressStep = 0.002f, PressMaxRetract = 0.03f, PressMinDepth = 0.035f;
        /// <summary>The organs' give the instruments press on (set by OrganGive).</summary>
        public static OrganGive Give;
        /// <summary>How far (m) the instrument is drawn back along its shaft now.</summary>
        [System.NonSerialized] public float Retract;
        /// <summary>Set by a scripted surgeon: its goal now has no clear way from the port (the shaft there passes tissue), so it is not drawn back.</summary>
        [System.NonSerialized] public bool MustReach;
        /// <summary>Frames it was drawn back, and the most (m), since read.</summary>
        public static int PressFrames;
        public static float PressMost;
        /// <summary>The same per kind of instrument (by LapTool), since read.</summary>
        public static readonly int[] PressFramesBy = new int[16];
        public static readonly float[] PressMostBy = new float[16];
        (Vector3 tip, Vector3 pivot, Vector3 up, float roll) _want;
        bool _placed;
        float _appliedRetract;
        Vector3 _placedAt;
        Quaternion _placedRot;

        static float ReadMm(string flag, float fallback)
        {
            string v = SurgeoCommandLine.Value(flag);
            return (v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : fallback) / 1000f;
        }

        void PressOnGive()
        {
            if (!Press || Give == null || !Give.isActiveAndEnabled) { Retract = 0f; return; }
            // Moved since by something else (put in through or drawn out of its port, set by hand): its last PlaceTip pose
            // is stale, and placing it there again would snap it back into the body.
            if (_placed && ((transform.position - _placedAt).sqrMagnitude > 1e-12f || Quaternion.Angle(transform.rotation, _placedRot) > 0.01f)) _placed = false;
            if (!_placed) { Retract = 0f; return; }
            float need = Give.NeedOf(this);
            // An instrument at work keeps its reach ("-surgeo-tool-press-working" draws it back too): holding (drawing it back
            // would drag the held tissue), burning, its jaws open on the tissue, or sent to a goal no clear way reaches
            // (MustReach: the script's step needs it there). Drawn back from such goals, the chole's hook, clip applier and
            // scissors never reached what they work on, and its tissue ended behind the lining 3 to 6 times as often (sq1, sq2).
            if (!PressWorking && (Holding || Active || Jaw > 0.05f || MustReach)) need = 0f;
            if (need > PressDepth) Retract = Mathf.Min(PressMaxRetract, Retract + Mathf.Min(need - PressDepth, PressStep));
            else Retract = Mathf.Max(0f, Retract - PressStep);
            if (Retract > 0f)
            {
                PressFrames++; PressMost = Mathf.Max(PressMost, Retract);
                int k = (int)Tool & 15;
                PressFramesBy[k]++; PressMostBy[k] = Mathf.Max(PressMostBy[k], Retract);
            }
            // The pose the script last asked for, drawn back by the new amount (a script that did not place it this frame).
            if (_placed && Mathf.Abs(Retract - _appliedRetract) > 1e-5f) PlaceTip(_want.tip, _want.pivot, _want.up, _want.roll);
        }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { PressOnGive(); ApplyJaws(); }
            finally { Surgeo.Runtime.FrameCost.End("Script LapInstrument LateUpdate", fcStart); }
        }

        public void ApplyJaws()
        {
            CacheRest();
            float a = JawOpenDegrees * Mathf.Clamp01(Jaw);
            if (JawA != null) JawA.localRotation = _restA * Quaternion.Euler(-a * (SingleAction ? 2f : 1f), 0f, 0f);
            // Jaw B is built as jaw A turned half way round the shaft (its local x the other way): the same turn opens it.
            if (JawB != null && !SingleAction) JawB.localRotation = _restB * Quaternion.Euler(-a, 0f, 0f);
        }

        /// <summary>How far (m) the jaws reach past the tip along the shaft now (their meshes' bounds; 0 without jaws).</summary>
        public float JawReach()
        {
            if (Tip == null || (JawA == null && JawB == null)) return 0f;
            float best = 0f;
            Vector3 axis = transform.forward, tip = Tip.position;
            foreach (Transform jaw in new[] { JawA, JawB })
            {
                if (jaw == null) continue;
                foreach (MeshFilter f in jaw.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (f.sharedMesh == null) continue;
                    Bounds b = f.sharedMesh.bounds;
                    for (int k = 0; k < 8; k++)
                    {
                        Vector3 corner = new Vector3((k & 1) == 0 ? b.min.x : b.max.x, (k & 2) == 0 ? b.min.y : b.max.y, (k & 4) == 0 ? b.min.z : b.max.z);
                        best = Mathf.Max(best, Vector3.Dot(f.transform.TransformPoint(corner) - tip, axis));
                    }
                }
            }
            return best;
        }

        /// <summary>Distance (m) from the instrument's origin to the tip along the shaft.</summary>
        public float TipDistance => Tip != null ? Tip.localPosition.z : 0.35f;

        /// <summary>
        /// Puts the tip at the point with the shaft through the pivot (world), the instrument's up as close to upHint
        /// as the shaft allows, then turned about the shaft by roll degrees.
        /// </summary>
        public void PlaceTip(Vector3 tip, Vector3 pivot, Vector3 upHint, float roll = 0f)
        {
            _want = (tip, pivot, upHint, roll);
            _placed = true;
            _appliedRetract = Retract;
            if (Retract > 0f)
            {
                // Held back along the shaft (Press): the tip no deeper past the pivot than PressMinDepth for it.
                Vector3 d = tip - pivot;
                float depth = d.magnitude;
                if (depth > PressMinDepth) tip = pivot + d * ((depth - Mathf.Min(Retract, depth - PressMinDepth)) / depth);
            }
            Vector3 axis = tip - pivot;
            if (axis.sqrMagnitude < 1e-10f) axis = transform.forward;
            axis.Normalize();
            Quaternion rot = WireHook ? WireRotation(tip, pivot, upHint, roll) : TipRotation(axis, upHint, roll);
            transform.SetPositionAndRotation(tip - rot * (Tip != null ? Tip.localPosition : Vector3.forward * TipDistance), rot);
            _placedAt = transform.position;
            _placedRot = transform.rotation;
        }

        /// <summary>
        /// A capsule collider round the shaft, from shaftFrom (m along the shaft from the instrument's origin) to spare (m)
        /// short of where the working end starts (the jaws' hinge, the hook's wire, the tip of a tube): the soft bodies
        /// (the gall bladder, the ducts, the bowel with the appendix) collide with it and are pushed off the shaft, while
        /// the jaws, the hook and the tip still reach the tissue they work on. Radius: the shaft's plus gap. The
        /// instrument gets a kinematic rigidbody (the script moves it). Returns the collider (the one there already, when
        /// called again).
        /// </summary>
        public CapsuleCollider AddShaftCollider(float shaftFrom = 0.1f, float spare = 0.003f, float gap = 0.0008f)
        {
            Transform existing = transform.Find("Shaft collider");
            if (existing != null && existing.TryGetComponent(out CapsuleCollider have)) return have;
            float work = JawA != null && JawA.parent != null && JawA.parent != transform ? JawA.parent.localPosition.z
                       : Tool == LapTool.Hook && Tip != null ? Tip.localPosition.z - 0.009f
                       : TipDistance;
            float z1 = work - spare, z0 = Mathf.Min(shaftFrom, z1 - 0.01f);
            var go = new GameObject("Shaft collider");
            go.transform.SetParent(transform, false);
            var cap = go.AddComponent<CapsuleCollider>();
            cap.direction = 2;
            cap.radius = ShaftRadius + gap;
            cap.center = new Vector3(0f, 0f, 0.5f * (z0 + z1));
            cap.height = (z1 - z0) + 2f * cap.radius;
            if (!TryGetComponent(out Rigidbody rb)) rb = gameObject.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            return cap;
        }

        /// <summary>How far the tip lies beyond the pivot along the shaft (m); negative while the tip is outside.</summary>
        public float Depth(Vector3 pivot) => Tip != null ? Vector3.Dot(Tip.position - pivot, transform.forward) : 0f;
    }
}
