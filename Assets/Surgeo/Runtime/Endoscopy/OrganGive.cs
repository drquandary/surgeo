using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The static tissue gives way to the laparoscopic instruments: where a shaft (or the jaws) would pass into an organ,
    /// the part of the organ round it is pushed off the shaft, fully within Core of the pressed stretch (measured across
    /// the push, so the organ moves as a column) and less out to Reach beyond (a bowel loop pushed aside, the liver
    /// dented under an instrument), and comes back when the instrument goes. The push is across the shaft, the way that
    /// needs the least (the organ leaves the shaft through its nearest side). Without it the instruments, moved on
    /// scripted paths among organs that do not move, went through the small bowel and into the liver.
    /// The lining of the cavity gives way too, where a shaft dips under it (at most LiningDepth: the peritoneum over the
    /// portal vein and the bile ducts, the diaphragm under the fundus grasper's jaws): its own way off the shaft (mostly a
    /// dent into the wall), and what lies behind it in the same column (the wall's parts, the covered vessels, an organ's
    /// back) moves with it, so the dent shows nothing that lay behind the lining. The lining's mesh is written by the wall
    /// dents (<see cref="WallDent"/>, one writer: this push is added there).
    /// Cost: a mesh's vertices are kept in 2 cm cells (only those near a shaft are looked at), a shaft that has not
    /// moved is not looked at again, and a mesh is written only when its push changed. A pushed mesh shows a copy of its
    /// mesh (kept for the next time) and its renderer is dynamic for ray tracing while it is pushed.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Organ Give")]
    [DefaultExecutionOrder(200)]
    public sealed partial class OrganGive : MonoBehaviour, WallDent.IMeshPush
    {
        public List<MeshFilter> Organs = new List<MeshFilter>();
        [Tooltip("The lining of the cavity (it faces into it).")]
        public MeshFilter Lining;
        [Tooltip("Static meshes behind the lining (the wall's parts near the cavity): they move with the lining where it gives way.")]
        public List<MeshFilter> Wall = new List<MeshFilter>();
        public List<LapInstrument> Tools = new List<LapInstrument>();
        [Tooltip("The ports: the part of a placed cannula past the wall presses like a shaft (of the cannula's radius).")]
        public List<Trocar> Ports = new List<Trocar>();
        [Tooltip("For the first point of a shaft in the cavity and the inside of the organs (else WallDepth past the pivot, and the vertices near the shaft only).")]
        public ScopeClearance Clearance;
        [Tooltip("The patient's back (world): of two ways that need about the same push, the one nearer this.")]
        public Vector3 Back = new Vector3(0f, 0f, 1f);
        [Tooltip("Tissue keeps this far (m) from a shaft's surface.")]
        public float Gap = 0.0015f;
        [Tooltip("The organ moves fully within this distance (m) of the pressed stretch of shaft.")]
        public float Core = 0.008f;
        [Tooltip("Beyond Core the push fades out over this distance (m).")]
        public float Reach = 0.03f;
        [Tooltip("The most an organ is pushed (m; at 45 mm the hook's and the clip applier's shafts were left up to 15 mm in the hilum's vessels, c67).")]
        public float MaxPush = 0.06f;
        /// <summary>The most the camera's line of sight pushes an organ (m; below 0: MaxPush). "-surgeo-give-sight-mm".</summary>
        [System.NonSerialized] public float SightMaxPush = SightMm();

        static float SightMm()
        {
            string v = SurgeoCommandLine.Value("-surgeo-give-sight-mm");
            return v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f / 1000f : -1f;
        }

        // "-surgeo-give-lining-max-mm N" (default off): the most the lining is pushed for a shaft (m), under LiningMaxPush.
        // At 60 mm a sealer's shaft planned 58 to 112 mm behind the lining pushed it 30.6 mm aside in a fraction of a
        // second, the fat and vessels behind it showing until it came back (meta_adrenal, step 8, frame 756); held to
        // N the rest of the shaft stays under the lining (LargestLiningLeft) instead.
        static readonly bool s_WireShaftGive = SurgeoCommandLine.RawValue("-surgeo-wire-shaft-give") == "1";
        static readonly float s_LiningShaftMax = LiningShaftMm();

        static float LiningShaftMm()
        {
            string v = SurgeoCommandLine.Value("-surgeo-give-lining-max-mm");
            return v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) && f > 0f ? f / 1000f : -1f;
        }
        [Tooltip("How much more (m) a way that carries the surface into tissue (over a soft body; for the lining, out into the cavity) counts than its push: 1 m takes it only when every way would; with the laparoscopy's static boundary, which puts back the soft bodies a surface is pushed over, the surgeon sets 5 mm (the free ways round the hilum needed 15 to 18 mm more than the shafts could be given, c67).")]
        public float TissuePenalty = 1f;
        [Tooltip("How fast the push grows and comes back (per second; Grow 0: it grows at once).")]
        public float Grow = 0f, Relax = 4f;
        [Tooltip("The most a pressed surface moves (m/s), and in one frame (m), where a soft body lies within a centimetre of it; 0: no limit (the laparoscopy's static boundary puts back what a push carries a surface over; capped at 0.12, the organs were left up to 10 mm in the shafts, c51, c59).")]
        public float MaxPushRate = 0f, MaxPushStep = 0.006f;
        [Tooltip("Any push (an organ's or the lining's) grows, turns and comes back at most this fast (m/s; 0: no limit). Without it the pushes went at once: the stomach was drawn 30.7 mm from the frame before as the laparoscope went past it and liver segment IV 16 mm as the epigastric cannula went in (jump probe, run j4v).")]
        // 0.2 m/s, under the jump probe's 250 mm/s (the speed change limit below keeps the motion smooth): at 0.08 the
        // pushes fell behind the cannulas going in, the organ left up to 5 mm in the epigastric cannula (run j26v, step 5).
        public float MaxGiveSpeed = 0.2f;
        [Tooltip("What a push turning about costs its way's score (m of push; half that at 90 degrees).")]
        public float TurnCost = 0.02f;
        [Tooltip("The wall's side a lining contact goes by turns at most this many degrees a frame (0: as the field says each frame).")]
        public float LiningOutTurn = 10f;
        [Tooltip("A way the lining's push would carry it over a soft body scores TissuePenalty more, as one into the cavity does.")]
        public bool LiningSoft = true;
        [Tooltip("A lining push held to MaxGiveSpeed grows to its need first and turns with the rest of the frame's move.")]
        public bool GrowFirst = true;
        int _liningSoftHits;
        [Tooltip("And a drawn point's speed changes at most this fast (m/s per second; 0: at once): limited in speed alone, a push that turned about sent points from 80 mm/s one way to 80 mm/s the other in one frame (run j8v, step 4).")]
        public float MaxGiveAccel = 1.5f;
        [Tooltip("The shaft from the pivot this far (m) lies in the wall when the cavity is not known.")]
        public float WallDepth = 0.03f;
        [Tooltip("The lining gives way to a shaft too.")]
        public bool GiveLining = true;
        [Tooltip("A shaft under the lining at most this deep (m, from the nearest surface) is given room; deeper it is in the wall itself or in a gap the lining's voxels closed.")]
        public float LiningDepth = 0.012f;
        [Tooltip("The most the lining is pushed (m): as far as an organ (at 25 mm the hook's shaft under the peritoneum over the hilum was left 13 to 19 mm under it, c59, c61).")]
        public float LiningMaxPush = 0.06f;
        [Tooltip("The shaft's first this much (m) past its first point in the gas is left out for the lining (the port's own way through it).")]
        public float LiningSkip = 0.012f;
        [Tooltip("A pushed mesh's renderer is dynamic for ray tracing while it is pushed (its ray tracing structure made again every frame); off, ray tracing keeps the shape as built. The wall's parts behind the lining are never (they are not seen).")]
        public bool DynamicRayTracing = true;
        [Tooltip("A mesh is written again when a push on it moved more than this (m) since its last write (every frame cost a copy of the lining and of the wall's parts behind it).")]
        public float WriteStep = 0.0004f;
        [Tooltip("Of the wall's parts behind the lining only the vertices this near the lining (m) move with it (the push is at most LiningMaxPush).")]
        public float BehindReach = 0.03f;
        [Tooltip("An organ that touches a pushed organ (the next section of the bowel, a liver segment, a vessel on it or in it) moves with it where it touches: fully within SeamTouch (m) of it, less out to SeamFade (else a seam opened between them).")]
        public bool Seams = true;
        public float SeamTouch = 0.002f, SeamFade = 0.006f;

        /// <summary>The largest push of an organ now (m), and the most organ tissue still in a shaft after the push now (m).</summary>
        public float LargestPush { get; private set; }
        public float LargestLeft { get; private set; }
        /// <summary>The same for the lining.</summary>
        public float LargestLiningPush { get; private set; }
        public float LargestLiningLeft { get; private set; }
        public int PushedOrgans => _pushed.Count;

        const float CellSize = 0.02f;
        // 24 ways, 15 degrees apart: at 12 (30 degrees) a push that changed its way turned 29 degrees at once and the
        // lining's need along the new way was 5.3 mm more, so the push fell 4.1 mm short of the L hook's shaft (run j29v,
        // step 10).
        const int Ways = 24;

        /// <summary>A mesh's vertices as built (world) in cells, and which of them lie behind the lining.</summary>
        sealed class Basis
        {
            public Mesh Mesh;
            // The blend's write count of the mesh when the basis was made (MeshBlend.VersionOf).
            public int Version;
            public Vector3[] Local, World;
            public Bounds Bounds;
            public Vector3 Origin;
            public int Nx, Ny, Nz;
            public int[] Start, Index;
            public bool[] Behind;
            // The mesh's normals (world), read when first asked (the lining's side away from the cavity where the field
            // cannot tell it).
            public Vector3[] NormalsWorld;
            // A finer hash of the vertices (SeamCell metres) for the distance of another mesh's vertices to this one.
            public Dictionary<long, List<int>> Fine;
            // Points inside its triangles (at most SampleSpacing apart, world, as built) in the same cells: where the
            // surface is, between vertices far apart (LiningSamples).
            public Vector3[] Samples;
            public int[] SStart, SIndex;

            /// <summary>The triangle points of the cells that overlap the box.</summary>
            public void GatherSamples(Bounds box, List<int> into)
            {
                into.Clear();
                if (Samples == null) return;
                Vector3 lo = box.min - Origin, hi = box.max - Origin;
                int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.x / CellSize)), y0 = Mathf.Max(0, Mathf.FloorToInt(lo.y / CellSize)), z0 = Mathf.Max(0, Mathf.FloorToInt(lo.z / CellSize));
                int x1 = Mathf.Min(Nx - 1, Mathf.FloorToInt(hi.x / CellSize)), y1 = Mathf.Min(Ny - 1, Mathf.FloorToInt(hi.y / CellSize)), z1 = Mathf.Min(Nz - 1, Mathf.FloorToInt(hi.z / CellSize));
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            int c = (x * Ny + y) * Nz + z;
                            for (int k = SStart[c]; k < SStart[c + 1]; k++) into.Add(SIndex[k]);
                        }
            }

            /// <summary>The vertices of the cells that overlap the box.</summary>
            public void Gather(Bounds box, List<int> into)
            {
                into.Clear();
                Vector3 lo = box.min - Origin, hi = box.max - Origin;
                int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.x / CellSize)), y0 = Mathf.Max(0, Mathf.FloorToInt(lo.y / CellSize)), z0 = Mathf.Max(0, Mathf.FloorToInt(lo.z / CellSize));
                int x1 = Mathf.Min(Nx - 1, Mathf.FloorToInt(hi.x / CellSize)), y1 = Mathf.Min(Ny - 1, Mathf.FloorToInt(hi.y / CellSize)), z1 = Mathf.Min(Nz - 1, Mathf.FloorToInt(hi.z / CellSize));
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            int c = (x * Ny + y) * Nz + z;
                            for (int k = Start[c]; k < Start[c + 1]; k++) into.Add(Index[k]);
                        }
            }
        }

        /// <summary>A shaft pressing on a mesh. Ahead: the push is along the shaft, past its tip (a tent).</summary>
        sealed class Contact
        {
            public Vector3 Push, TargetDir, From, To, LastA, LastB, LiningOut;
            public float Target, Need, LastNeed;
            public bool Seen, Pressing, Ahead, LoggedHits;
            // What the mesh shows (the last write): a mesh is written again only when a push moved more than WriteStep.
            public Vector3 ShownPush, ShownFrom, ShownTo;
            public bool ShownAhead;

            public float MovedSinceShown() => Mathf.Max((Push - ShownPush).magnitude, Mathf.Max((From - ShownFrom).magnitude, (To - ShownTo).magnitude)) + (ShownAhead != Ahead ? 1f : 0f);
            public void Shown() { ShownPush = Push; ShownFrom = From; ShownTo = To; ShownAhead = Ahead; }
        }

        sealed class Pushed
        {
            public MeshFilter Filter;
            public MeshRenderer Renderer;
            public UnityEngine.Experimental.Rendering.RayTracingMode Mode;
            public Basis Basis;
            public Mesh Work;
            public Vector3[] Current;
            public readonly List<int> Touched = new List<int>();
            public readonly HashSet<int> TouchedSet = new HashSet<int>();
            // 1 for the vertices in TouchedSet (the Burst field marks them there).
            public byte[] Mark;
            public readonly Dictionary<LapInstrument, Contact> Contacts = new Dictionary<LapInstrument, Contact>();
            public int ShownCount = -1, ShownLining = -1;
            /// <summary>Contacts of other organs this one touches (or lies in) where they press: it moves with them there.</summary>
            public readonly List<(Pushed owner, Contact c)> Seams = new List<(Pushed owner, Contact c)>();
            public bool Changed, SeamDirty;
            // As last written (local), the vertices off their basis there, and whether a vertex is still on its way
            // (MaxGiveSpeed): the mesh is written again until none is.
            public Vector3[] Shown, ShownVel;
            public readonly List<int> Off = new List<int>();
            public bool Easing;
            // The basis the last ease looked at every vertex of (after a new basis every vertex is looked at once; then only
            // the touched and the off ones can be off their place).
            public Basis EasedAll;
            public readonly List<int> EaseList = new List<int>();
            // The frame Apply last wrote it (the trace).
            public int AppliedFrame = -1;
            /// <summary>The lining's push reaches it now (its vertices behind the lining move with it); the lining itself when no wall dent writes it.</summary>
            public bool Lined, IsLining, IsWall;
        }

        readonly Dictionary<MeshFilter, Pushed> _pushed = new Dictionary<MeshFilter, Pushed>();
        readonly Dictionary<MeshFilter, Basis> _bases = new Dictionary<MeshFilter, Basis>();
        readonly Dictionary<MeshFilter, Mesh> _works = new Dictionary<MeshFilter, Mesh>();
        readonly Dictionary<(MeshFilter, LapInstrument), (Vector3 a, Vector3 b)> _clearPose = new Dictionary<(MeshFilter, LapInstrument), (Vector3 a, Vector3 b)>();
        readonly Dictionary<LapInstrument, Contact> _liningContacts = new Dictionary<LapInstrument, Contact>();
        readonly Dictionary<LapInstrument, (Vector3 a, Vector3 b)> _liningClear = new Dictionary<LapInstrument, (Vector3 a, Vector3 b)>();
        readonly Dictionary<MeshFilter, Bounds> _staticBounds = new Dictionary<MeshFilter, Bounds>();
        readonly List<Bounds> _liningBoxes = new List<Bounds>();
        readonly HashSet<MeshFilter> _lined = new HashSet<MeshFilter>();
        readonly List<MeshFilter> _drop = new List<MeshFilter>();
        readonly List<Vector3> _tmp = new List<Vector3>(16384);
        readonly List<int> _near = new List<int>(16384);
        readonly List<int> _nearS = new List<int>(16384);
        [Tooltip("The lining's need counts points inside its triangles (at most SampleSpacing apart) as well as its vertices: with its vertices only, a shaft crossing a large triangle met it only when the clearance field put the shaft under the lining, and its need went from 0 to 5.1 or 5.5 mm in a frame (the clip applier, runs j37v and j38v, step 12; suspected).")]
        public bool LiningSamples = true;
        public float SampleSpacing = 0.002f;
        int _samplesLogged;
        readonly List<LapInstrument> _gone = new List<LapInstrument>();
        readonly Vector3[] _dirs = new Vector3[Ways];
        readonly float[] _need = new float[Ways];
        readonly float[] _score = new float[Ways];
        readonly bool[] _looked = new bool[Ways];
        readonly List<Vector3> _softPts = new List<Vector3>(8192);
        // Per soft point of the contact being looked at, the same for every way: its offset from the pressed stretch, and
        // (worked out the first time a way needs it) the organ it lies in and the side of the wall it is on.
        readonly List<Vector3> _softOff = new List<Vector3>(8192);
        string[] _softNow = new string[0];
        float[] _softSide = new float[0];
        bool[] _softSideKnown = new bool[0];
        Vector3 _liningOut;
        bool _liningOutKnown;

        /// <summary>Pushes that went another way than the one needing the least push (a way into the cavity for the lining, onto a soft body for an organ), and those that found no other.</summary>
        public int WaysTurned { get; private set; }
        public int WaysNoneFree { get; private set; }
        int _waysLogged;
        // The ports' cannulas: pressed like shafts, each under a key of its own.
        readonly Dictionary<Trocar, LapInstrument> _portKeys = new Dictionary<Trocar, LapInstrument>();
        // The camera's line of sight (SetSight): pressed on the organs like a shaft, under its own key.
        LapInstrument _sightKey;
        bool _sightOn;
        Vector3 _sightA, _sightB;
        float _sightR;
        WallDent _liningOwner;
        Basis _liningBasis;
        int _liningVersion = -1;
        int _liningVersion2, _liningShownCount = -1;
        bool _liningOn;
        // Bases made ahead (a few a frame) so a first push does not make many at once (a big muscle took 5 ms).
        int _warm;
        // Per (mesh, organ it touches): how much each of the mesh's vertices moves with that organ (0 to 1; null: none near).
        readonly Dictionary<(MeshFilter, MeshFilter), float[]> _seamWeights = new Dictionary<(MeshFilter, MeshFilter), float[]>();
        readonly List<Pushed> _owners = new List<Pushed>();
        readonly List<(MeshFilter f, Pushed owner, Contact c)> _seamAdd = new List<(MeshFilter, Pushed, Contact)>();
        const float SeamCell = 0.006f;

        void Start()
        {
            // "-surgeo-give-core-mm" and "-surgeo-give-reach-mm": a wider push, so a shaft moves a loop of bowel aside as a
            // whole rather than denting it where it passes (a broad give, for trials).
            string cm = SurgeoCommandLine.Value("-surgeo-give-core-mm"), rm = SurgeoCommandLine.Value("-surgeo-give-reach-mm");
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (cm != null && float.TryParse(cm, System.Globalization.NumberStyles.Float, inv, out float cv)) Core = cv / 1000f;
            if (rm != null && float.TryParse(rm, System.Globalization.NumberStyles.Float, inv, out float rv)) Reach = rv / 1000f;
            // A mesh the wall dents work on is theirs: both copying it in turn cost a copy of it every frame. The lining's
            // push goes to its wall dent (added there).
            foreach (WallDent d in FindObjectsByType<WallDent>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                foreach (MeshFilter f in d.Targets)
                {
                    Organs.Remove(f);
                    Wall.Remove(f);
                    if (f != null && f == Lining) { _liningOwner = d; d.Extra = this; }
                }
            Wall.Remove(Lining);
            Organs.Remove(Lining);
            // The clearance field is made from the meshes as built, not as pushed (made again after the table tilted
            // while the cannulas pushed the liver, it put the lining and the liver where the pushes had them).
            if (Clearance != null) Clearance.MeshOf = BuiltMesh;
            AttachSheets();     // -surgeo-sheet-attach-mm (OrganGive.Attach.cs; nothing when off)
        }

        /// <summary>Writes that eased a mesh back before giving it back (it was still drawn pushed).</summary>
        public static int EasedBack;
        readonly HashSet<MeshFilter> _stretchTold = new HashSet<MeshFilter>();
        float _dt = 0.02f;

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                long cost = FrameCost.Begin();
                float dt = Mathf.Max(1e-4f, Time.deltaTime);
                _dt = dt;
                foreach (Pushed p in _pushed.Values) foreach (Contact c in p.Contacts.Values) c.Seen = false;
                foreach (Contact c in _liningContacts.Values) c.Seen = false;
                bool lining = GiveLining && Lining != null && Lining.gameObject.activeInHierarchy;
                foreach (LapInstrument tool in Tools)
                {
                    if (tool == null || tool.Port == null || tool.Tip == null || !tool.gameObject.activeInHierarchy) continue;
                    if (!Shaft(tool, out Vector3 a, out Vector3 b)) continue;
                    float r = tool.ShaftRadius + Gap;
                    Bounds box = new Bounds(a, Vector3.zero);
                    box.Encapsulate(b);
                    box.Expand(2f * (r + 0.002f));
                    foreach (MeshFilter f in Organs)
                    {
                        if (f == null || !f.gameObject.activeInHierarchy) continue;
                        if (!_pushed.ContainsKey(f) && !Near(f, box)) continue;
                        Basis basis = BasisOf(f);
                        if (basis == null || !basis.Bounds.Intersects(box)) continue;
                        Press(f, basis, tool, a, b, r, false);
                    }
                    if (lining)
                    {
                        Basis lb = LiningBasis();
                        if (lb != null && lb.Bounds.Intersects(box)) Press(Lining, lb, tool, a, b, r, true);
                    }
                }
    
                foreach (Trocar port in Ports)
                {
                    // Going in as well as in: the organs give way as the cannula comes (pressed only once fully in, the push's
                    // need would come at once; suspected for the organ left 13 mm in the epigastric cannula, run j25v, step 5).
                    if (port == null || !port.gameObject.activeInHierarchy) continue;
                    Vector3 pivot = port.transform.position, axis = port.transform.forward;
                    float inside = Vector3.Dot(port.TipPosition - pivot, axis);
                    if (!WallEnd(pivot, axis, inside, out float start) || inside - start < 0.003f) continue;
                    if (!_portKeys.TryGetValue(port, out LapInstrument key) || key == null)
                    {
                        var go = new GameObject("Cannula of " + port.name + " (OrganGive)") { hideFlags = HideFlags.HideAndDontSave };
                        key = go.AddComponent<LapInstrument>();
                        key.Tool = LapTool.Scope;
                        _portKeys[port] = key;
                    }
                    Vector3 a = pivot + axis * start, b = pivot + axis * inside;
                    float r = 0.5f * port.Diameter + 0.0016f + Gap;
                    Bounds box = new Bounds(a, Vector3.zero);
                    box.Encapsulate(b);
                    box.Expand(2f * (r + 0.002f));
                    foreach (MeshFilter f in Organs)
                    {
                        if (f == null || !f.gameObject.activeInHierarchy) continue;
                        if (!_pushed.ContainsKey(f) && !Near(f, box)) continue;
                        Basis basis = BasisOf(f);
                        if (basis == null || !basis.Bounds.Intersects(box)) continue;
                        Press(f, basis, key, a, b, r, false);
                    }
                }
    
                if (_sightOn && (_sightB - _sightA).sqrMagnitude > 1e-4f)
                {
                    if (_sightKey == null)
                    {
                        var go = new GameObject("Line of sight (OrganGive)") { hideFlags = HideFlags.HideAndDontSave };
                        _sightKey = go.AddComponent<LapInstrument>();
                        _sightKey.Tool = LapTool.Scope;
                    }
                    Bounds box = new Bounds(_sightA, Vector3.zero);
                    box.Encapsulate(_sightB);
                    box.Expand(2f * (_sightR + 0.002f));
                    foreach (MeshFilter f in Organs)
                    {
                        if (f == null || !f.gameObject.activeInHierarchy) continue;
                        if (!_pushed.ContainsKey(f) && !Near(f, box)) continue;
                        Basis basis = BasisOf(f);
                        if (basis == null || !basis.Bounds.Intersects(box)) continue;
                        Press(f, basis, _sightKey, _sightA, _sightB, _sightR, false, false);
                    }
                }
    
                FrameCost.End("OrganGive press", cost);
                long cost2 = FrameCost.Begin();
                // The lining's contacts follow their targets; when one moved more than WriteStep since the lining was last
                // written (or one came or went), the lining and the meshes its push reaches are written again.
                LargestLiningPush = LargestLiningLeft = 0f;
                Follow(_liningContacts, dt, true, out bool liningAny, "the lining");
                bool liningChanged = _liningContacts.Count != _liningShownCount;
                if (!liningChanged) foreach (Contact c in _liningContacts.Values) if (c.MovedSinceShown() > WriteStep) { liningChanged = true; break; }
                if (liningChanged)
                {
                    foreach (Contact c in _liningContacts.Values) c.Shown();
                    _liningShownCount = _liningContacts.Count;
                    _liningVersion2++;
                    long cr = FrameCost.Begin();
                    Reached(liningAny);
                    FrameCost.End("OrganGive reach", cr);
                }
    
                // Every pushed mesh: its own contacts follow; a mesh is written when a push on it (its own, the lining's, a
                // seam's) moved more than WriteStep.
                LargestPush = LargestLeft = 0f;
                SightPushing = false;
                _drop.Clear();
                bool anyChanged = false;
                foreach (var kv in _pushed) Follow(kv.Value.Contacts, dt, false, out bool _, kv.Value.Filter != null ? kv.Value.Filter.name : "?");
                if (s_SightShared && _sightKey != null) { long cu = FrameCost.Begin(); SightShared(); FrameCost.End("OrganGive sight shared", cu); }
                foreach (var kv in _pushed)
                {
                    Pushed p = kv.Value;
                    p.Changed = p.Contacts.Count != p.ShownCount;
                    if (!p.Changed) foreach (Contact c in p.Contacts.Values) if (c.MovedSinceShown() > WriteStep) { p.Changed = true; break; }
                    if (p.Changed) { anyChanged = true; foreach (Contact c in p.Contacts.Values) c.Shown(); p.ShownCount = p.Contacts.Count; }
                }
                if (anyChanged && Seams) { long cs = FrameCost.Begin(); SeamsNow(); FrameCost.End("OrganGive seams", cs); }
                foreach (var kv in _pushed)
                {
                    Pushed p = kv.Value;
                    bool lined = p.IsLining ? liningAny : _lined.Contains(p.Filter) && liningAny;
                    bool own = false;
                    foreach (Contact c in p.Contacts.Values) if (c.Pressing || c.Push.sqrMagnitude > 0f) { own = true; break; }
                    // Given back only once every vertex is drawn at its place again (Off empty): given back while still drawn
                    // pushed, the mesh went back to its basis in one frame (the left portal vein 3.4 mm, jump probe, run j22v,
                    // step 12); it is written again instead, and eases back first.
                    bool back = !own && !lined && p.Seams.Count == 0 && !p.Easing;
                    if (back && p.Off.Count == 0) { _drop.Add(kv.Key); continue; }
                    if (back) EasedBack++;
                    bool write = back || p.Changed || p.SeamDirty || p.Easing || lined != p.Lined || (lined && p.ShownLining != _liningVersion2);
                    p.SeamDirty = false;
                    if (!write) continue;
                    p.ShownLining = _liningVersion2;
                    p.Lined = lined;
                    Apply(p);
                }
                foreach (MeshFilter f in _drop) Release(f, true);
                if (liningChanged)
                {
                    _liningOn = liningAny;
                    if (_liningOwner != null) _liningOwner.MarkDirty(Lining);
                    Writes++;
                }
                FrameCost.End("OrganGive write", cost2);
                Warm();
                if (_trace != null) Trace();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script OrganGive LateUpdate", fcStart); }
        }

        /// <summary>
        /// Which organs move with a pushed organ where they touch it (or lie in it): for every contact pressing now, the
        /// other organs whose bounds meet its column and that have vertices within SeamFade of the pressed organ get the
        /// contact as a seam (and a working copy). A mesh whose seams changed is written again.
        /// </summary>
        void SeamsNow()
        {
            _owners.Clear();
            foreach (Pushed p in _pushed.Values)
            {
                bool active = false;
                foreach (Contact c in p.Contacts.Values) if (c.Push.sqrMagnitude > 1e-12f) { active = true; break; }
                if (active) _owners.Add(p);
            }
            _seamAdd.Clear();
            foreach (Pushed o in _owners)
                foreach (var kc in o.Contacts)
                {
                    Contact c = kc.Value;
                    if (c.Push.sqrMagnitude <= 1e-12f) continue;
                    if (s_SightShared && kc.Key == _sightKey) continue;     // the shared sight field already moves every organ in its column (a seam would add it twice)
                    Bounds box = ColumnBox(c);
                    foreach (MeshFilter f in Organs)
                    {
                        if (f == null || f == o.Filter || !f.gameObject.activeInHierarchy) continue;
                        if (!_staticBounds.TryGetValue(f, out Bounds wb)) { Renderer rr = f.GetComponent<Renderer>(); wb = rr != null && rr.enabled ? rr.bounds : MeshWorldBounds(f); _staticBounds[f] = wb; }
                        if (!wb.Intersects(box)) continue;
                        Bounds ob = o.Basis.Bounds;
                        ob.Expand(2f * SeamFade);
                        if (!wb.Intersects(ob)) continue;
                        float[] w = SeamWeights(f, o);
                        if (w == null) continue;
                        _seamAdd.Add((f, o, c));
                    }
                }
            // The new seams against the old: a mesh whose list changed, or whose seam's owner changed, is written again.
            foreach (Pushed p in _pushed.Values)
            {
                bool had = p.Seams.Count > 0;
                foreach (var (owner, _) in p.Seams) if (owner.Changed) p.SeamDirty = true;
                int before = p.Seams.Count;
                p.Seams.Clear();
                if (had && before > 0) p.SeamDirty = true;
            }
            foreach (var (f, owner, c) in _seamAdd)
            {
                Pushed m = _pushed.TryGetValue(f, out Pushed have) ? have : null;
                if (m == null)
                {
                    Basis b = BasisOf(f);
                    if (b == null) continue;
                    m = Take(f, b);
                    if (m == null) continue;
                }
                m.Seams.Add((owner, c));
                m.SeamDirty = true;
            }
        }

        /// <summary>
        /// How much each vertex of the mesh moves with the organ: 1 inside it or within SeamTouch of its surface, fading to
        /// 0 at SeamFade (null when no vertex is that near). Worked out once per pair, from the organ's vertices in cells
        /// of SeamCell.
        /// </summary>
        float[] SeamWeights(MeshFilter f, Pushed owner)
        {
            if (_seamWeights.TryGetValue((f, owner.Filter), out float[] have)) return have;
            long cost = FrameCost.Begin();
            Basis mb = BasisOf(f), ob = owner.Basis;
            float[] w = null;
            if (mb != null && ob != null)
            {
                if (ob.Fine == null)
                {
                    ob.Fine = new Dictionary<long, List<int>>();
                    for (int i = 0; i < ob.World.Length; i++)
                    {
                        long k = FineKey(ob.World[i]);
                        if (!ob.Fine.TryGetValue(k, out List<int> list)) ob.Fine[k] = list = new List<int>(8);
                        list.Add(i);
                    }
                }
                Bounds near = ob.Bounds;
                near.Expand(2f * SeamFade);
                string name = owner.Filter.name;
                bool inside = Clearance != null && Clearance.GasKnown;
                float[] ownerS = _ownScale.Count > 0 && _ownScale.TryGetValue(owner.Filter, out float[] osw) && osw.Length == ob.World.Length ? osw : null;
                for (int i = 0; i < mb.World.Length; i++)
                {
                    Vector3 v = mb.World[i];
                    if (!near.Contains(v)) continue;
                    float d2 = SeamFade * SeamFade;
                    int jBest = -1;
                    int cx = Mathf.FloorToInt(v.x / SeamCell), cy = Mathf.FloorToInt(v.y / SeamCell), cz = Mathf.FloorToInt(v.z / SeamCell);
                    for (int x = cx - 1; x <= cx + 1; x++)
                        for (int y = cy - 1; y <= cy + 1; y++)
                            for (int z = cz - 1; z <= cz + 1; z++)
                            {
                                if (!ob.Fine.TryGetValue(Key3(x, y, z), out List<int> list)) continue;
                                foreach (int j in list) { float e2 = (ob.World[j] - v).sqrMagnitude; if (e2 < d2) { d2 = e2; jBest = j; } }
                            }
                    float d = Mathf.Sqrt(d2);
                    float k = d <= SeamTouch ? 1f : d >= SeamFade ? 0f : 1f - (d - SeamTouch) / (SeamFade - SeamTouch);
                    if (k < 1f && inside && Clearance.OrganAt(v) == name) k = 1f;
                    // the owner is an attached sheet: its seams onto others carry only its unpinned part (-surgeo-sheet-attach-mm)
                    if (ownerS != null && jBest >= 0 && jBest < ownerS.Length) k *= ownerS[jBest];
                    if (k <= 0f) continue;
                    if (w == null) w = new float[mb.World.Length];
                    w[i] = k * k * (3f - 2f * k);
                }
            }
            _seamWeights[(f, owner.Filter)] = w;
            FrameCost.End("OrganGive seam weights", cost);
            return w;
        }

        static long Key3(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
        static long FineKey(Vector3 p) => Key3(Mathf.FloorToInt(p.x / SeamCell), Mathf.FloorToInt(p.y / SeamCell), Mathf.FloorToInt(p.z / SeamCell));

        /// <summary>Makes the bases (and which vertices lie behind the lining) of the wall's parts and the organs ahead, within about 1 ms a frame, once the cavity is known.</summary>
        void Warm()
        {
            if (Clearance == null || !Clearance.GasKnown || _warm >= Wall.Count + Organs.Count) return;
            long cost = FrameCost.Begin();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (_warm < Wall.Count + Organs.Count && clock.Elapsed.TotalMilliseconds < 1.0)
            {
                MeshFilter f = _warm < Wall.Count ? Wall[_warm] : Organs[_warm - Wall.Count];
                _warm++;
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                Basis b = BasisOf(f);
                if (b != null) Behind(b);
            }
            FrameCost.End("OrganGive warm", cost);
        }

        /// <summary>The contacts follow their targets (fast in, slow out); the ones let go are removed. A sum that changes when any push changes.</summary>
        /// <summary>Pushes whose need grew more than 3 mm in a frame (a shaft that met a surface already deep in it): counted, the first ones logged.</summary>
        int _shortLogged;
        public static int SuddenNeeds;
        public static float SuddenNeedMost;

        float Follow(Dictionary<LapInstrument, Contact> contacts, float dt, bool lining, out bool any, string what)
        {
            any = false;
            _gone.Clear();
            float sum = 0f;
            foreach (var ck in contacts)
            {
                Contact c = ck.Value;
                if (!c.Seen) { c.Target = 0f; c.Need = 0f; c.Pressing = false; }
                // A need that grows faster than a push may follow is tissue left in the shaft (the lining 16 mm behind the
                // hook electrode's shaft, run j25v, step 10): where it comes from, logged.
                float grew = c.Pressing ? c.Need - c.LastNeed : 0f;
                if (grew > 0.003f)
                {
                    SuddenNeeds++;
                    SuddenNeedMost = Mathf.Max(SuddenNeedMost, grew);
                    if (SuddenNeeds <= 60) Debug.Log("[Surgeo] Organ give: sudden need, " + what + " off " + (ck.Key != null ? ck.Key.name : "?") + " at " + Time.time.ToString("0.00") + " s: " + (c.LastNeed * 1000f).ToString("0.0") + " to " + (c.Need * 1000f).ToString("0.0") + " mm in a frame (push " + (c.Push.magnitude * 1000f).ToString("0.0") + " mm).");
                }
                c.LastNeed = c.Pressing ? c.Need : 0f;
                float now = c.Push.magnitude;
                // Growing at once (Grow 0): at 60 per second the epigastric cannula going in left segment IV 6 mm in
                // it for a frame or two (c61); it comes back at Relax.
                float k = c.Target > now ? (Grow > 0f ? 1f - Mathf.Exp(-dt * Grow) : 1f) : 1f - Mathf.Exp(-dt * Relax);
                Vector3 dir = now > 1e-6f ? c.Push / now : c.TargetDir;
                if (c.Pressing && c.TargetDir.sqrMagnitude > 0f) dir = now < 1e-5f ? c.TargetDir : Vector3.Slerp(dir, c.TargetDir, k).normalized;
                float m = Mathf.Lerp(now, c.Target, k);
                // The last fraction of a millimetre on the way back is let go at once (the tail cost a mesh write a frame).
                if (!c.Pressing && m < 3e-4f) m = 0f;
                Vector3 want = dir * m;
                // A pressed surface moves at most MaxPushRate, and MaxPushStep a frame: the soft bodies' contact with it
                // pushes them on ahead of it (the clip applier's push put segment IV 13 mm over the gall bladder in one
                // go, deeper than the contact reaches, c47; at 40 mm/s and 3 mm a frame the organs lagged up to 36 mm
                // behind the shafts, c49).
                // Only where a soft body lies within the push's reach (the static meshes' own pushes elsewhere had left
                // segment IV 10 mm in the epigastric cannula as it went in, c51).
                if (c.Pressing && MaxPushRate > 0f && SoftNear(c))
                {
                    Vector3 d = want - c.Push;
                    float cap = Mathf.Min(MaxPushRate * dt, MaxPushStep);
                    if (d.sqrMagnitude > cap * cap) { want = c.Push + d.normalized * cap; m = want.magnitude; }
                }
                bool capped = false;
                if (MaxGiveSpeed > 0f)
                {
                    Vector3 d = want - c.Push;
                    float cap = MaxGiveSpeed * dt;
                    if (d.sqrMagnitude > cap * cap)
                    {
                        capped = true;
                        float had = c.Push.magnitude;
                        if (lining && GrowFirst && c.Pressing && had > 1e-5f && m > had)
                        {
                            // The lining's push grows first and turns with what is left of the frame's move: turned and grown
                            // at once along the straight way between, a 16 mm push that turned 46 degrees to a way with 4.7 mm
                            // more need fell 4.8 mm short of the L hook's shaft (run j32v, step 10). Pushed the way it was
                            // going, the lining clears the shaft there while it turns.
                            float grown = Mathf.Min(m, had + cap);
                            float left = cap - (grown - had);
                            Vector3 from = c.Push / had;
                            float ang = Vector3.Angle(from, dir) * Mathf.Deg2Rad;
                            float turn = left > 0f ? 2f * Mathf.Asin(Mathf.Clamp01(left / (2f * grown))) : 0f;
                            Vector3 way = ang > 1e-4f ? Vector3.RotateTowards(from, dir, Mathf.Min(ang, turn), 0f) : dir;
                            want = way * grown;
                            m = grown;
                        }
                        else { want = c.Push + d.normalized * cap; m = want.magnitude; }
                    }
                }
                // A push more than 3 mm short of its need (tissue left in the shaft): why, logged (segment IV 5 mm in the
                // epigastric cannula with the pushes at 80 and at 200 mm/s, runs j26v and j27v, step 5).
                if (c.Pressing && c.Need - m > 0.003f && _shortLogged < 60 && !(_sightKey != null && ck.Key == _sightKey))
                {
                    _shortLogged++;
                    Debug.Log("[Surgeo] Organ give: push short, " + what + " off " + (ck.Key != null ? ck.Key.name : "?") + " at " + Time.time.ToString("0.00") + " s: need " + (c.Need * 1000f).ToString("0.0") + " mm, target " + (c.Target * 1000f).ToString("0.0") + " mm, push " + (m * 1000f).ToString("0.0") + " mm" + (capped ? " (held to the speed limit)" : "") + ", turned " + (now > 1e-6f && c.TargetDir.sqrMagnitude > 0f ? Vector3.Angle(c.Push, c.TargetDir).ToString("0") : "?") + " degrees from the push before, " + (c.Pressing ? "pressing" : "not pressing") + ".");
                }
                c.Push = want;
                if (lining)
                {
                    if (c.Pressing) LargestLiningLeft = Mathf.Max(LargestLiningLeft, c.Need - m);
                    LargestLiningPush = Mathf.Max(LargestLiningPush, m);
                }
                else if (_sightKey != null && ck.Key == _sightKey) { if (m > 0.0005f) SightPushing = true; }
                else
                {
                    if (c.Pressing) LargestLeft = Mathf.Max(LargestLeft, c.Need - m);
                    LargestPush = Mathf.Max(LargestPush, m);
                }
                sum += m * 7.3f + Vector3.Dot(c.Push, new Vector3(1f, 2.1f, 3.7f)) + c.From.sqrMagnitude + c.To.sqrMagnitude * 1.7f;
                if (m > 0f || c.Pressing) any = true; else _gone.Add(ck.Key);
            }
            foreach (LapInstrument g in _gone) contacts.Remove(g);
            return sum;
        }

        /// <summary>The meshes the lining's push reaches now (their bounds meet a contact's column): they get a working copy.</summary>
        void Reached(bool any)
        {
            _lined.Clear();
            _liningBoxes.Clear();
            if (any) foreach (Contact c in _liningContacts.Values) if (c.Push.sqrMagnitude > 1e-12f) _liningBoxes.Add(ColumnBox(c));
            if (_liningBoxes.Count > 0)
            {
                ReachMeshes(Wall);
                ReachMeshes(Organs);
            }
            // No wall dent writes the lining: it is a pushed mesh of its own.
            if (_liningOwner == null && Lining != null && any && !_pushed.ContainsKey(Lining))
            {
                Basis lb = LiningBasis();
                if (lb != null) { Pushed lp = Take(Lining, lb); if (lp != null) lp.IsLining = true; }
            }
        }

        void ReachMeshes(List<MeshFilter> list)
        {
            foreach (MeshFilter f in list)
            {
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                if (!_staticBounds.TryGetValue(f, out Bounds wb))
                {
                    Renderer rr = f.GetComponent<Renderer>();
                    wb = rr != null && rr.enabled ? rr.bounds : MeshWorldBounds(f);
                    _staticBounds[f] = wb;
                }
                bool meets = false;
                foreach (Bounds b in _liningBoxes) if (b.Intersects(wb)) { meets = true; break; }
                if (!meets) continue;
                if (!_pushed.ContainsKey(f))
                {
                    Basis basis = BasisOf(f);
                    if (basis == null || !Behind(basis)) continue;
                    // Only a mesh with vertices behind the lining in a column is taken.
                    bool some = false;
                    foreach (Bounds b in _liningBoxes)
                    {
                        basis.Gather(b, _near);
                        foreach (int i in _near) if (basis.Behind[i] && b.Contains(basis.World[i])) { some = true; break; }
                        if (some) break;
                    }
                    if (!some) continue;
                    Pushed taken = Take(f, basis, !Wall.Contains(f));
                    if (taken == null) continue;
                    taken.IsWall = Wall.Contains(f);
                }
                _lined.Add(f);
            }
        }

        static Bounds MeshWorldBounds(MeshFilter f)
        {
            if (f.sharedMesh == null) return new Bounds(f.transform.position, Vector3.zero);
            Bounds b = f.sharedMesh.bounds;
            Matrix4x4 m = f.transform.localToWorldMatrix;
            var w = new Bounds(m.MultiplyPoint3x4(b.center), Vector3.zero);
            for (int i = 0; i < 8; i++)
                w.Encapsulate(m.MultiplyPoint3x4(b.center + Vector3.Scale(b.extents, new Vector3((i & 1) != 0 ? 1f : -1f, (i & 2) != 0 ? 1f : -1f, (i & 4) != 0 ? 1f : -1f))));
            return w;
        }

        /// <summary>The box a contact's column can move vertices in: the pressed stretch moved both ways along the push, grown by the fade across it.</summary>
        /// <summary>True when a soft body's particle lies within a centimetre of where the contact moves the surface fully (its pressed stretch, Core and its push round it), or the soft bodies are not known.</summary>
        bool SoftNear(Contact c)
        {
            if (Clearance == null) return true;
            Bounds box = new Bounds(c.From, Vector3.zero);
            box.Encapsulate(c.To);
            box.Expand(2f * (Mathf.Max(c.Push.magnitude, c.Target) + Core + 0.01f));
            return Clearance.AnySoftIn(box);
        }

        Bounds ColumnBox(Contact c)
        {
            float m = c.Push.magnitude;
            Vector3 along = m > 1e-6f ? c.Push / m : c.TargetDir;
            float far = Core + Reach;
            Vector3 reach = along * (m + Core + Reach);
            Bounds box = new Bounds(c.From, Vector3.zero);
            box.Encapsulate(c.To);
            box.Encapsulate(c.From + reach); box.Encapsulate(c.From - reach);
            box.Encapsulate(c.To + reach); box.Encapsulate(c.To - reach);
            box.Expand(2f * far);
            return box;
        }

        /// <summary>
        /// The stretch of the shaft in the cavity: from where it leaves the wall (its first point that is not wall: in the
        /// gas, on a surface or in an organ; else WallDepth past the pivot) to the tip. Not from its first point in the
        /// gas: an organ right behind the wall (the liver's segment IV under the epigastric port) was taken for the wall
        /// and the shaft went through it untouched.
        /// </summary>
        bool Shaft(LapInstrument tool, out Vector3 a, out Vector3 b)
        {
            Vector3 pivot = tool.Port.transform.position, tip = tool.Tip.position;
            Vector3 axis = tool.transform.forward;
            // Match SelfCheckStaticDepth: the off-axis wire is not shaft.
            if (s_WireShaftGive && tool.WireHook)
            {
                tip = tool.CurrentWire.Root;
                pivot = tip + axis * Vector3.Dot(pivot - tip, axis);
            }
            float len = Vector3.Dot(tip - pivot, axis);
            a = b = tip;
            if (!WallEnd(pivot, axis, len, out float start) || start >= len) return false;
            a = pivot + axis * start;
            b = tip;
            // Jaws that hold tissue: the organs give way to the shaft only up to HeldFree short of the tip (pushed round
            // the jaws, the liver went 6 mm over the held fundus, and the lining 14 mm, c36 and c37; 2 cm short, the
            // lining still went 15 mm over it, c38: the held tissue lies between the jaws and the organs).
            if (tool.Holding)
            {
                if (len - HeldFree <= start + 0.003f) return false;
                b = pivot + axis * (len - HeldFree);
            }
            return true;
        }

        /// <summary>Where a line from a pivot in the wall leaves the wall (m along it): its first point that is not wall (WallDepth when the cavity is not known; at most 6 cm). False when the line is no longer than that.</summary>
        bool WallEnd(Vector3 pivot, Vector3 axis, float len, out float start)
        {
            start = WallDepth;
            if (Clearance != null && Clearance.GasKnown)
            {
                start = -1f;
                for (float t = 0.005f; t < Mathf.Min(len, 0.06f); t += 0.003f)
                {
                    Vector3 p = pivot + axis * t;
                    if (Clearance.Where(p) != CavityGridTissue || Clearance.OrganAt(p).Length > 0) { start = t; break; }
                }
                if (start < 0f) start = Mathf.Min(len, 0.06f);
            }
            return len > start;
        }

        const int CavityGridTissue = 2;

        /// <summary>A mesh as built (or as a blend left it): its vertices in cells. A pushed mesh keeps its basis.</summary>
        Basis BasisOf(MeshFilter f)
        {
            Mesh shown = f.sharedMesh;
            if (_pushed.TryGetValue(f, out Pushed p))
            {
                if (shown == p.Work) return p.Basis;
                // A blend put another shape on the mesh (the table tilt sliding the bowel past a cannula): the pushes stay
                // and are worked out again on the new shape (started again from nothing, they lagged a step behind the
                // blend every frame of it and left up to 7 mm of bowel in the cannula).
                if (shown != null && shown.isReadable && shown.vertexCount == p.Basis.Local.Length)
                {
                    Basis nb = MakeBasis(shown, f.transform);
                    TraceWhy(f, "new basis from " + shown.name);
                    _bases[f] = nb;
                    p.Basis = nb;
                    System.Array.Copy(nb.Local, p.Current, Mathf.Min(nb.Local.Length, p.Current.Length));
                    // What is shown stays and eases to the new shape and its pushes (set to the new shape without its
                    // pushes, the bowel the tilt slid under a shaft was drawn 11.7 mm back in one frame and pushed out
                    // again: jump probe, run j14v, step 7). The vertices off their place stay listed (Off) so the next
                    // write eases them.
                    p.Easing = true;
                    p.SeamDirty = true;
                    foreach (Contact c in p.Contacts.Values) { c.LastA = new Vector3(float.MaxValue, 0f, 0f); c.LastB = c.LastA; }
                    f.sharedMesh = p.Work;
                    return nb;
                }
                // Another mesh: start again from it.
                Release(f, false);
            }
            if (shown == null || !shown.isReadable) return null;
            if (_works.TryGetValue(f, out Mesh w) && shown == w) return null;
            // The same mesh a blend is still writing (the table tilt): its shape is taken again (the bowel had been
            // pressed where it lay when the tilt began), and the poses found clear of it are looked at again.
            if (_bases.TryGetValue(f, out Basis b) && b.Mesh == shown && b.Version == MeshBlend.VersionOf(shown)) return b;
            b = MakeBasis(shown, f.transform);
            _bases[f] = b;
            ForgetClear(f);
            return b;
        }

        /// <summary>The lining as its wall dent has it (without the dents), or as shown when no dent writes it.</summary>
        Basis LiningBasis()
        {
            if (Lining == null) return null;
            if (_liningOwner == null) return _pushed.TryGetValue(Lining, out Pushed lp) ? lp.Basis : BasisOf(Lining);
            Mesh m = _liningOwner.BaseMesh(Lining);
            if (m == null || !m.isReadable) return null;
            if (_liningBasis != null && _liningBasis.Mesh == m && _liningVersion == _liningOwner.Version) return _liningBasis;
            _liningBasis = MakeBasis(m, Lining.transform);
            _liningVersion = _liningOwner.Version;
            _liningContacts.Clear();
            _liningClear.Clear();
            return _liningBasis;
        }

        void ForgetClear(MeshFilter f)
        {
            foreach (LapInstrument t in Tools) _clearPose.Remove((f, t));
            foreach (LapInstrument k in _portKeys.Values) _clearPose.Remove((f, k));
            if (_sightKey != null) _clearPose.Remove((f, _sightKey));
        }

        /// <summary>The organ's renderer bounds now (cached renderer): a cheap test before its basis is looked at.</summary>
        bool Near(MeshFilter f, Bounds box)
        {
            if (!_renderers.TryGetValue(f, out Renderer r)) { r = f.GetComponent<Renderer>(); _renderers[f] = r; }
            return r == null || r.bounds.Intersects(box);
        }

        readonly Dictionary<MeshFilter, Renderer> _renderers = new Dictionary<MeshFilter, Renderer>();

        Basis MakeBasis(Mesh shown, Transform t)
        {
            long cost = FrameCost.Begin();
            Basis made = MakeBasisNow(shown, t);
            FrameCost.End("OrganGive basis", cost);
            return made;
        }

        Basis MakeBasisNow(Mesh shown, Transform t)
        {
            shown.GetVertices(_tmp);
            int n = _tmp.Count;
            var b = new Basis { Mesh = shown, Version = MeshBlend.VersionOf(shown), Local = _tmp.ToArray(), World = new Vector3[n] };
            Matrix4x4 m = t.localToWorldMatrix;
            if (BurstField && n > 0)
            {
                MakeBasisBurst(b, m, n);
                return b;
            }
            var bounds = new Bounds(n > 0 ? m.MultiplyPoint3x4(_tmp[0]) : t.position, Vector3.zero);
            for (int i = 0; i < n; i++) { b.World[i] = m.MultiplyPoint3x4(_tmp[i]); bounds.Encapsulate(b.World[i]); }
            b.Bounds = bounds;
            b.Origin = bounds.min;
            b.Nx = Mathf.Max(1, Mathf.CeilToInt(bounds.size.x / CellSize) + 1);
            b.Ny = Mathf.Max(1, Mathf.CeilToInt(bounds.size.y / CellSize) + 1);
            b.Nz = Mathf.Max(1, Mathf.CeilToInt(bounds.size.z / CellSize) + 1);
            int cells = b.Nx * b.Ny * b.Nz;
            b.Start = new int[cells + 1];
            var cellOf = new int[n];
            for (int i = 0; i < n; i++)
            {
                Vector3 q = b.World[i] - b.Origin;
                int c = (Mathf.Min(b.Nx - 1, (int)(q.x / CellSize)) * b.Ny + Mathf.Min(b.Ny - 1, (int)(q.y / CellSize))) * b.Nz + Mathf.Min(b.Nz - 1, (int)(q.z / CellSize));
                cellOf[i] = c;
                b.Start[c + 1]++;
            }
            for (int c = 0; c < cells; c++) b.Start[c + 1] += b.Start[c];
            b.Index = new int[n];
            var fill = (int[])b.Start.Clone();
            for (int i = 0; i < n; i++) b.Index[fill[cellOf[i]]++] = i;
            return b;
        }

        int[] _cellOf = new int[0], _easeList = new int[0], _offOut = new int[0], _nearBuf = new int[0], _nearSBuf = new int[0];

        /// <summary>Press's needs a way (the vertices and samples near the pressed stretch against each of the Ways) in Burst (in C# most of the press's 12 to 15 ms a frame, p25 and p28, step 10).</summary>
        unsafe void NeedsBurst(Vector3[] world, Vector3[] sampled, int nv, int ns, Vector3 a, Vector3 ab, float l2, float lo, float hi, Vector3 axis, float lim, float r)
        {
            if (_nearBuf.Length < nv) _nearBuf = new int[Mathf.Max(nv, 1024)];
            if (_nearSBuf.Length < ns) _nearSBuf = new int[Mathf.Max(ns, 1024)];
            _near.CopyTo(0, _nearBuf, 0, nv);
            if (ns > 0) _nearS.CopyTo(0, _nearSBuf, 0, ns);
            Vector3[] none = sampled ?? world;
            fixed (Vector3* w = world)
            fixed (Vector3* sp = none)
            fixed (int* ni = _nearBuf)
            fixed (int* si = _nearSBuf)
            fixed (Vector3* dirs = _dirs)
            fixed (float* need = _need)
            {
                var job = new NeedJob { World = (float3*)w, Sampled = (float3*)sp, Near = ni, NearS = si, Nv = nv, Ns = ns, Dirs = (float3*)dirs, Need = need, Ways = Ways,
                                        A = a, Ab = ab, L2 = l2, Lo = lo, Hi = hi, Axis = axis, Lim = lim, R = r };
                job.Run();
            }
        }

        [BurstCompile]
        unsafe struct NeedJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* World, Sampled, Dirs;
            [NativeDisableUnsafePtrRestriction] public int* Near, NearS;
            [NativeDisableUnsafePtrRestriction] public float* Need;
            public int Nv, Ns, Ways;
            public float3 A, Ab, Axis;
            public float L2, Lo, Hi, Lim, R;

            public void Execute()
            {
                float lim2 = Lim * Lim, r2 = R * R;
                for (int j = 0; j < Nv + Ns; j++)
                {
                    float3 v = j < Nv ? World[Near[j]] : Sampled[NearS[j - Nv]];
                    float t = math.dot(v - A, Ab) / L2;
                    if (t < Lo || t > Hi) continue;
                    float3 radial = v - (A + Ab * math.saturate(t));
                    radial -= Axis * math.dot(radial, Axis);
                    if (math.lengthsq(radial) > lim2) continue;
                    for (int k = 0; k < Ways; k++)
                    {
                        float sk = math.dot(radial, Dirs[k]);
                        if (sk >= R) continue;
                        if (math.lengthsq(radial - Dirs[k] * sk) > r2) continue;
                        Need[k] = math.max(Need[k], R - sk);
                    }
                }
            }
        }

        /// <summary>Ease's loop in Burst (the same steps; in C# 6.7 to 8.9 ms a frame, p22, steps 7 and 8).</summary>
        unsafe void EaseBurst(Pushed p, bool all, int total, Vector3[] local, float dt, float vmax, float amax)
        {
            int count = p.Current.Length;
            if (local.Length < count || p.ShownVel.Length < count) return;
            if (!all)
            {
                if (_easeList.Length < total) _easeList = new int[Mathf.Max(total, 1024)];
                p.EaseList.CopyTo(0, _easeList, 0, total);
            }
            if (_offOut.Length < total) _offOut = new int[Mathf.Max(total, 1024)];
            int offCount = 0;
            bool easing = false;
            fixed (Vector3* cur = p.Current)
            fixed (Vector3* shown = p.Shown)
            fixed (Vector3* vel = p.ShownVel)
            fixed (Vector3* loc = local)
            fixed (int* list = _easeList)
            fixed (int* off = _offOut)
            {
                var job = new EaseJob
                {
                    Current = (float3*)cur, Shown = (float3*)shown, Vel = (float3*)vel, Local = (float3*)loc, List = all ? null : list, Off = off,
                    OffCount = &offCount, Easing = &easing, Total = total, Count = count, Dt = dt, Vmax = vmax, Amax = amax,
                };
                job.Run();
            }
            if (easing) p.Easing = true;
            for (int k = 0; k < offCount; k++) p.Off.Add(_offOut[k]);
        }

        [BurstCompile]
        unsafe struct EaseJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* Current, Shown, Vel, Local;
            [NativeDisableUnsafePtrRestriction] public int* List, Off, OffCount;
            [NativeDisableUnsafePtrRestriction] public bool* Easing;
            public int Total, Count;
            public float Dt, Vmax, Amax;
            const float Same = 9.99999944E-11f;

            public void Execute()
            {
                int nOff = 0;
                bool easing = false;
                for (int j = 0; j < Total; j++)
                {
                    int i = List == null ? j : List[j];
                    if (i >= Count) continue;
                    float3 v0 = Vel[i];
                    // As Vector3's == (within 1e-5 m), so a vertex a float's noise off its place is let go as in C#. Still where
                    // it was drawn and still, it stays listed (Off) while it is off its basis: let go there, the next write
                    // put it on its basis in one frame when its push ended (liver segment V 1.9 mm back in a frame, then the
                    // push again: jump probe, runs p47 to p52, step 12).
                    if (math.lengthsq(Current[i] - Shown[i]) < Same && math.lengthsq(v0) < Same)
                    {
                        if (math.lengthsq(Current[i] - Local[i]) >= Same) Off[nOff++] = i;
                        continue;
                    }
                    float3 d = Current[i] - Shown[i];
                    float dist = math.length(d);
                    float want = math.min(Vmax, math.min(math.sqrt(2f * Amax * dist), dist / Dt));
                    float3 vWant = dist > 1e-9f ? d * (want / dist) : float3.zero;
                    float3 dv = vWant - v0;
                    float dvl = math.length(dv), dvMax = Amax * Dt;
                    float3 v = dvl > dvMax ? v0 + dv * (dvMax / dvl) : vWant;
                    float3 move = v * Dt;
                    if (math.dot(move, d) > 0f && math.lengthsq(move) > dist * dist)
                    {
                        float3 vd = d / Dt;
                        if (math.lengthsq(vd - v0) <= dvMax * dvMax) { move = d; v = vd; }
                    }
                    if (math.lengthsq(d - move) > 1e-14f || math.lengthsq(v) > 1e-12f) easing = true;
                    float3 now = Shown[i] + move;
                    Current[i] = now;
                    Vel[i] = v;
                    Shown[i] = now;
                    if (math.lengthsq(now - Local[i]) >= Same || math.lengthsq(v) >= Same) Off[nOff++] = i;
                }
                *OffCount = nOff;
                *Easing = easing;
            }
        }

        /// <summary>MakeBasisNow's world places and cells in Burst (in C# the bases made while a blend wrote the meshes were 7 to 10 ms a frame, p22, steps 7 and 8).</summary>
        unsafe void MakeBasisBurst(Basis b, Matrix4x4 m, int n)
        {
            if (_cellOf.Length < n) _cellOf = new int[n];
            float3 lo, hi;
            fixed (Vector3* local = b.Local)
            fixed (Vector3* world = b.World)
            {
                var job = new BasisWorldJob { Local = (float3*)local, World = (float3*)world, N = n, M = m, Lo = &lo, Hi = &hi };
                job.Run();
            }
            var bounds = new Bounds();
            bounds.SetMinMax(lo, hi);
            b.Bounds = bounds;
            b.Origin = bounds.min;
            b.Nx = Mathf.Max(1, Mathf.CeilToInt(bounds.size.x / CellSize) + 1);
            b.Ny = Mathf.Max(1, Mathf.CeilToInt(bounds.size.y / CellSize) + 1);
            b.Nz = Mathf.Max(1, Mathf.CeilToInt(bounds.size.z / CellSize) + 1);
            int cells = b.Nx * b.Ny * b.Nz;
            b.Start = new int[cells + 1];
            b.Index = new int[n];
            fixed (Vector3* world = b.World)
            fixed (int* start = b.Start)
            fixed (int* index = b.Index)
            fixed (int* cellOf = _cellOf)
            {
                var job = new BasisCellsJob { World = (float3*)world, N = n, Origin = b.Origin, Nx = b.Nx, Ny = b.Ny, Nz = b.Nz, Cells = cells, Start = start, Index = index, CellOf = cellOf };
                job.Run();
            }
        }

        [BurstCompile]
        unsafe struct BasisWorldJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* Local, World, Lo, Hi;
            public int N;
            public float4x4 M;

            public void Execute()
            {
                float3 lo = float.MaxValue, hi = float.MinValue;
                for (int i = 0; i < N; i++)
                {
                    float3 w = math.mul(M, new float4(Local[i], 1f)).xyz;
                    World[i] = w;
                    lo = math.min(lo, w); hi = math.max(hi, w);
                }
                *Lo = lo; *Hi = hi;
            }
        }

        [BurstCompile]
        unsafe struct BasisCellsJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* World;
            [NativeDisableUnsafePtrRestriction] public int* Start, Index, CellOf;
            public int N, Nx, Ny, Nz, Cells;
            public float3 Origin;

            public void Execute()
            {
                for (int i = 0; i < N; i++)
                {
                    float3 q = World[i] - Origin;
                    int c = (math.min(Nx - 1, (int)(q.x / CellSize)) * Ny + math.min(Ny - 1, (int)(q.y / CellSize))) * Nz + math.min(Nz - 1, (int)(q.z / CellSize));
                    CellOf[i] = c;
                    Start[c + 1]++;
                }
                for (int c = 0; c < Cells; c++) Start[c + 1] += Start[c];
                // Filled from each cell's end back (the same order within a cell as filling forward); the ends then hold
                // the starts, one place along.
                for (int i = N - 1; i >= 0; i--) { int c = CellOf[i]; Index[--Start[c + 1]] = i; }
                for (int c = 0; c < Cells; c++) Start[c] = Start[c + 1];
                Start[Cells] = N;
            }
        }

        /// <summary>The points inside the basis's triangles, made once (see Basis.Samples).</summary>
        void EnsureSamples(Basis b)
        {
            if (b.Samples != null || b.Mesh == null) return;
            long cost = FrameCost.Begin();
            int[] tris = b.Mesh.triangles;
            var pts = new List<Vector3>(tris.Length);
            float sp = Mathf.Max(0.0005f, SampleSpacing);
            for (int t = 0; t + 2 < tris.Length && pts.Count < 4000000; t += 3)
            {
                int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                if (i0 >= b.World.Length || i1 >= b.World.Length || i2 >= b.World.Length) continue;
                Vector3 p0 = b.World[i0], p1 = b.World[i1], p2 = b.World[i2];
                float e = Mathf.Max((p1 - p0).magnitude, Mathf.Max((p2 - p1).magnitude, (p0 - p2).magnitude));
                int n = Mathf.Min(64, Mathf.CeilToInt(e / sp));
                if (n < 2) continue;
                for (int u = 0; u <= n; u++)
                    for (int v = 0; u + v <= n; v++)
                    {
                        int w = n - u - v;
                        if ((u == n) || (v == n) || (w == n)) continue;
                        pts.Add((p0 * u + p1 * v + p2 * w) / n);
                    }
            }
            int m = pts.Count, cells = b.Nx * b.Ny * b.Nz;
            b.SStart = new int[cells + 1];
            var cellOf = new int[m];
            for (int i = 0; i < m; i++)
            {
                Vector3 q = pts[i] - b.Origin;
                int c = (Mathf.Clamp((int)(q.x / CellSize), 0, b.Nx - 1) * b.Ny + Mathf.Clamp((int)(q.y / CellSize), 0, b.Ny - 1)) * b.Nz + Mathf.Clamp((int)(q.z / CellSize), 0, b.Nz - 1);
                cellOf[i] = c;
                b.SStart[c + 1]++;
            }
            for (int c = 0; c < cells; c++) b.SStart[c + 1] += b.SStart[c];
            b.SIndex = new int[m];
            var fill = (int[])b.SStart.Clone();
            for (int i = 0; i < m; i++) b.SIndex[fill[cellOf[i]]++] = i;
            b.Samples = pts.ToArray();
            FrameCost.End("OrganGive samples", cost);
            if (++_samplesLogged <= 5) Debug.Log("[Surgeo] Organ give: " + b.Mesh.name + ": " + m + " points inside its triangles (at most " + (sp * 1000f).ToString("0.0") + " mm apart) for its need.");
        }

        /// <summary>Which of the mesh's vertices lie behind the lining (once the cavity is known); false when it is not.</summary>
        bool Behind(Basis b)
        {
            if (b.Behind != null) return true;
            if (Clearance == null || !Clearance.GasKnown) return false;
            long cost = FrameCost.Begin();
            b.Behind = new bool[b.World.Length];
            Clearance.BehindLining(b.World, BehindReach, b.Behind);
            FrameCost.End("OrganGive behind", cost);
            return true;
        }

        /// <summary>
        /// How far, and which way, the organ (or the lining) must go off the shaft from a to b (radius r) now. The stretch
        /// of shaft in it: where its surface's vertices come within r of the axis, and where the shaft is inside it (a
        /// closed organ, from the clearance field; for the lining, under it at most LiningDepth, and past the shaft's
        /// first LiningSkip, its way in through the port). Of twelve ways across the shaft the one that needs the least
        /// push is taken (the organ leaves the shaft through its nearest side; the lining mostly dents into the wall), the
        /// patient's back and the last way taken a little preferred (so the push does not swing between ways that need
        /// about the same). Only the vertices within the most push of the shaft are looked at: a way the organ reaches
        /// farther than that needs at least the most push.
        /// </summary>
        void Press(MeshFilter f, Basis basis, LapInstrument tool, Vector3 a, Vector3 b, float r, bool lining, bool ahead = true)
        {
            Contact c;
            Pushed p = null;
            if (lining) c = _liningContacts.TryGetValue(tool, out Contact lc) ? lc : null;
            else
            {
                p = _pushed.TryGetValue(f, out Pushed q) ? q : null;
                c = p != null && p.Contacts.TryGetValue(tool, out Contact cc) ? cc : null;
            }
            // Not moved since the last look: the same answer.
            if (c != null && (a - c.LastA).sqrMagnitude < 4e-8f && (b - c.LastB).sqrMagnitude < 4e-8f) { c.Seen = true; return; }
            if (c == null)
            {
                bool cached = lining ? _liningClear.TryGetValue(tool, out var lastL) && (a - lastL.a).sqrMagnitude < 4e-8f && (b - lastL.b).sqrMagnitude < 4e-8f
                                     : _clearPose.TryGetValue((f, tool), out var last) && (a - last.a).sqrMagnitude < 4e-8f && (b - last.b).sqrMagnitude < 4e-8f;
                if (cached) return;
            }
            Vector3 ab = b - a;
            float l2 = Mathf.Max(1e-10f, ab.sqrMagnitude), len = Mathf.Sqrt(l2);
            Vector3 axis = ab / len;
            float most = lining ? (s_LiningShaftMax > 0f ? Mathf.Min(LiningMaxPush, s_LiningShaftMax) : LiningMaxPush) : tool == _sightKey && SightMaxPush >= 0f ? SightMaxPush : MaxPush;
            float lim = r + most + 0.005f;
            float t0 = lining ? Mathf.Clamp01(LiningSkip / len) : 0f;
            if (t0 >= 1f) { NoPress(f, tool, c, a, b, lining); return; }
            // First the vertices close round the shaft (where it crosses the surface), then, for the push, those within
            // the most push of the stretch it crosses only.
            Bounds box = new Bounds(a + ab * t0, Vector3.zero);
            box.Encapsulate(b);
            box.Expand(2f * (r + 0.002f));
            basis.Gather(box, _near);
            Vector3[] world = basis.World;
            bool samples = lining && LiningSamples;
            if (samples) { EnsureSamples(basis); basis.GatherSamples(box, _nearS); }
            Vector3[] sampled = samples ? basis.Samples : null;
            float tMin = float.MaxValue, tMax = float.MinValue;
            foreach (int i in _near)
            {
                Vector3 v = world[i];
                float t = Mathf.Clamp01(Vector3.Dot(v - a, ab) / l2);
                if (t < t0) continue;
                if ((v - (a + ab * t)).sqrMagnitude < r * r) { tMin = Mathf.Min(tMin, t); tMax = Mathf.Max(tMax, t); }
            }
            if (sampled != null)
                foreach (int i in _nearS)
                {
                    Vector3 v = sampled[i];
                    float t = Mathf.Clamp01(Vector3.Dot(v - a, ab) / l2);
                    if (t < t0) continue;
                    if ((v - (a + ab * t)).sqrMagnitude < r * r) { tMin = Mathf.Min(tMin, t); tMax = Mathf.Max(tMax, t); }
                }
            // Inside: the shaft points the clearance field puts in the organ (a closed one), or under the lining.
            if (Clearance != null && Clearance.GasKnown)
            {
                string name = f.name;
                int n = Mathf.Max(1, Mathf.CeilToInt(len / 0.003f));
                for (int i = 0; i <= n; i++)
                {
                    float t = (float)i / n;
                    if (t < t0) continue;
                    Vector3 pt = a + ab * t;
                    if (lining ? !Clearance.UnderLining(pt, LiningDepth) : Clearance.OrganAt(pt) != name) continue;
                    tMin = Mathf.Min(tMin, t); tMax = Mathf.Max(tMax, t);
                }
            }
            if (tMax < tMin) { NoPress(f, tool, c, a, b, lining); return; }
            float pad = r / len;
            float lo = tMin - pad, hi = tMax + pad;
            box = new Bounds(a + ab * Mathf.Clamp01(lo), Vector3.zero);
            box.Encapsulate(a + ab * Mathf.Clamp01(hi));
            box.Expand(2f * lim);
            basis.Gather(box, _near);
            if (sampled != null) basis.GatherSamples(box, _nearS);
            Vector3 back = Back - axis * Vector3.Dot(Back, axis);
            if (back.sqrMagnitude < 1e-6f) back = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right);
            back.Normalize();
            Vector3 side = Vector3.Cross(axis, back);
            for (int k = 0; k < Ways; k++) { float ang = k * Mathf.PI * 2f / Ways; _dirs[k] = back * Mathf.Cos(ang) + side * Mathf.Sin(ang); _need[k] = 0f; }
            int nv = _near.Count, ns = sampled != null ? _nearS.Count : 0;
            if (BurstField) NeedsBurst(world, sampled, nv, ns, a, ab, l2, lo, hi, axis, lim, r);
            else for (int j = 0; j < nv + ns; j++)
            {
                Vector3 v = j < nv ? world[_near[j]] : sampled[_nearS[j - nv]];
                float t = Vector3.Dot(v - a, ab) / l2;
                if (t < lo || t > hi) continue;
                Vector3 radial = v - (a + ab * Mathf.Clamp01(t));
                radial -= axis * Vector3.Dot(radial, axis);
                if (radial.sqrMagnitude > lim * lim) continue;
                for (int k = 0; k < Ways; k++)
                {
                    float sk = Vector3.Dot(radial, _dirs[k]);
                    if (sk >= r) continue;
                    if ((radial - _dirs[k] * sk).sqrMagnitude > r * r) continue;
                    _need[k] = Mathf.Max(_need[k], r - sk);
                }
            }
            // Ahead: along the shaft, past its tip (a tent round the tip): what a shaft end on to a surface needs (across
            // it, the whole surface would have to slide off the shaft).
            float needAhead = 0f;
            if (ahead) foreach (int i in _near)
            {
                Vector3 rel = world[i] - a;
                float sa = Vector3.Dot(rel, axis);
                if (sa < lo * len - r) continue;
                if ((rel - axis * sa).sqrMagnitude >= r * r) continue;
                needAhead = Mathf.Max(needAhead, len + r - sa);
            }
            for (int k = 0; k < Ways; k++)
            {
                float score = _need[k] + 0.002f * (1f - Vector3.Dot(_dirs[k], back)) * 0.5f;
                // Keeping its way scores up to TurnCost (a turn about): turned 90 degrees, a 16 mm push of segment IV fell
                // 5 mm short of the epigastric cannula while it turned (run j28v, step 5; 3 mm a half turn before).
                if (c != null && c.TargetDir.sqrMagnitude > 0f) score += TurnCost * (1f - Vector3.Dot(_dirs[k], c.TargetDir)) * 0.5f;
                _score[k] = score;
                _looked[k] = false;
            }
            float aheadScore = needAhead > 0f ? needAhead + 0.002f + (c != null && c.TargetDir.sqrMagnitude > 0f ? TurnCost * (1f - Vector3.Dot(axis, c.TargetDir)) * 0.5f : 0f) : float.MaxValue;
            bool aheadLooked = needAhead <= 0f;
            // A way that would carry the surface into tissue is taken only when every way would (it scores 1 m more): the
            // lining gives way into the wall, never out into the cavity (pushed the least way, it came out in front of a
            // shaft under it and over the held fundus: the gall bladder 13 to 15 mm behind it, c39); an organ is not
            // pushed onto a soft body (the ascending colon went 10 mm over the mesoappendix and 6 mm over the appendix,
            // l40). The ways are looked at from the least score up, until none left can do better.
            long costWays = FrameCost.Begin();
            long costCtx = FrameCost.Begin();
            WaysContext(lining, basis, world, a, ab, l2, lo, hi, tMin, tMax, r);
            FrameCost.End("OrganGive press: ways context", costCtx);
            // The wall's side as the field's votes give it turns at most LiningOutTurn degrees a frame from the one this
            // contact had (the votes of 24 points flip it by tens of degrees from one frame to the next, and with it which
            // ways are free: suspected for the lining's sudden needs off the L hook, run j29v, step 10).
            if (lining && _liningOutKnown && c != null && c.LiningOut.sqrMagnitude > 0.5f && LiningOutTurn > 0f)
                _liningOut = Vector3.RotateTowards(c.LiningOut, _liningOut, LiningOutTurn * Mathf.Deg2Rad, 0f).normalized;
            int best = -2, plain = -2, bestHits = 0, plainHits = 0;
            float bestScore = float.MaxValue, plainScore = float.MaxValue;
            for (int round = 0; round <= Ways; round++)
            {
                int pick = -2;
                float low = float.MaxValue;
                for (int k = 0; k < Ways; k++) if (!_looked[k] && _score[k] < low) { low = _score[k]; pick = k; }
                if (!aheadLooked && aheadScore < low) { low = aheadScore; pick = -1; }
                if (pick == -2 || low >= bestScore) break;
                if (low < plainScore) { plainScore = low; plain = pick; }
                int hits;
                if (pick >= 0) { _looked[pick] = true; hits = WayHits(lining, f.name, a, ab, l2, tMin, tMax, _dirs[pick], Mathf.Min(most, _need[pick]), false); }
                else { aheadLooked = true; hits = WayHits(lining, f.name, a, ab, l2, tMin, tMax, axis, Mathf.Min(most, needAhead), true); }
                if (pick == plain) plainHits = hits;
                // Every way into tissue scores the same 1 m more: when all are, the least push is taken, as before.
                float pen = hits > 0 ? TissuePenalty : 0f;
                // The lining's ways go from free to into the cavity over a band (cos 0.85 to 0.75 off the wall's side, about
                // 32 to 41 degrees), not at one angle (suspected cause: the lining's push off the L hook turned 29 to 56
                // degrees in a frame to a way with 5 to 6 mm more need, run j29v, step 10).
                if (lining && pick >= 0 && _liningOutKnown && TissuePenalty < 1f)
                {
                    float w = Mathf.Clamp01((0.85f - Vector3.Dot(_dirs[pick], _liningOut)) / 0.1f);
                    pen = TissuePenalty * w * w * (3f - 2f * w) + (_liningSoftHits > 0 ? TissuePenalty : 0f);
                }
                float score = low + pen;
                if (score < bestScore) { bestScore = score; best = pick; bestHits = hits; }
            }
            FrameCost.End("OrganGive press: ways", costWays);
            if (best == -2) best = 0;
            if (best != plain) WaysTurned++;
            if (bestHits > 0) WaysNoneFree++;
            float need = best >= 0 ? _need[best] : needAhead;
            Vector3 dir = best >= 0 ? _dirs[best] : axis;
            bool tent = best == -1;
            if (need > 0f && _waysLogged < 80 && (best != plain || bestHits > 0 || (lining && !_liningOutKnown) || need > 0.015f) && (c == null || Vector3.Dot(c.TargetDir, dir) < 0.9f || (bestHits > 0) != c.LoggedHits))
            {
                _waysLogged++;
                float plainNeed = plain >= 0 ? _need[plain] : plain == -1 ? needAhead : 0f;
                Debug.Log("[Surgeo] Organ give: " + (lining ? "the lining" : f.name) + " off " + tool.name + ": " + (need * 1000f).ToString("0") + " mm" + (tent ? " along the shaft" : "") +
                          (lining ? (_liningOutKnown ? ", " + Mathf.RoundToInt(Vector3.Angle(dir, _liningOut)) + " degrees off the wall's side" : ", the wall's side not known") : ", covering " + bestHits + " soft particles") +
                          (best != plain ? " (the least push, " + (plainNeed * 1000f).ToString("0") + " mm, " + (lining ? "went into the cavity" : "covered " + plainHits + ")") + (lining ? ")" : "") : "") +
                          (bestHits > 0 ? (TissuePenalty >= 1f ? "; no way free" : "; no free way within " + (TissuePenalty * 1000f).ToString("0") + " mm more") : "") + ".");
            }
            if (c != null) c.LoggedHits = bestHits > 0;
            if (need <= 0f) { NoPress(f, tool, c, a, b, lining); return; }
            if (c == null)
            {
                c = new Contact();
                if (lining) _liningContacts[tool] = c;
                else
                {
                    if (p == null) p = Take(f, basis);
                    if (p == null) return;
                    p.Contacts[tool] = c;
                }
            }
            c.Seen = true;
            c.Pressing = true;
            if (lining && _liningOutKnown) c.LiningOut = _liningOut;
            c.Target = Mathf.Min(most, need);
            c.Need = need;
            c.TargetDir = dir;
            c.Ahead = tent;
            c.From = a + ab * Mathf.Clamp01(tMin);
            c.To = a + ab * Mathf.Clamp01(tMax);
            c.LastA = a;
            c.LastB = b;
            if (lining) _liningClear.Remove(tool); else _clearPose.Remove((f, tool));
        }

        /// <summary>
        /// What the ways' penalties are worked out from: for the lining, its side away from the gas where the shaft meets
        /// it (from the clearance field 4 and 8 mm round the lining's vertices near the shaft: gas or an organ on one
        /// side, the wall on the other); for an organ, the soft bodies' particles near the pressed stretch.
        /// </summary>
        void WaysContext(bool lining, Basis basis, Vector3[] world, Vector3 a, Vector3 ab, float l2, float lo, float hi, float tMin, float tMax, float r)
        {
            _liningOutKnown = false;
            _softPts.Clear();
            if (Clearance == null || !Clearance.GasKnown) return;
            if (lining)
            {
                if (LiningSoft)
                {
                    Vector3 sf = a + ab * Mathf.Clamp01(tMin), st = a + ab * Mathf.Clamp01(tMax);
                    Bounds sbox = new Bounds(sf, Vector3.zero);
                    sbox.Encapsulate(st);
                    sbox.Expand(2f * (Core + Reach + LiningMaxPush));
                    Clearance.SoftIn(sbox, _softPts);
                    SoftOffsets(sf, st);
                }
                Vector3 sum = Vector3.zero, nsum = Vector3.zero;
                int n = 0;
                float reach2 = (r + 0.006f) * (r + 0.006f);
                Vector3[] normals = LiningNormals(basis);
                foreach (int i in _near)
                {
                    Vector3 v = world[i];
                    float t = Vector3.Dot(v - a, ab) / l2;
                    if (t < lo || t > hi) continue;
                    if ((v - (a + ab * Mathf.Clamp01(t))).sqrMagnitude > reach2) continue;
                    sum += v;
                    if (normals != null && i < normals.Length) nsum += normals[i];
                    n++;
                }
                if (n == 0) return;
                Vector3 at = sum / n;
                Vector3 outward = Vector3.zero;
                for (int k = 0; k < Ways; k++)
                    for (int s = 1; s <= 2; s++)
                        outward += _dirs[k] * WallSide(at + _dirs[k] * (0.004f * s));
                // Each way, two points: at least a net of two that say the same.
                if (outward.sqrMagnitude >= 4f)
                {
                    _liningOut = outward.normalized;
                    _liningOutKnown = true;
                    return;
                }
                // The field cannot tell (organs on both sides, a fold): against the lining's own normals there, which face
                // the cavity (pushed the least way with no side known, the lining went 12 mm over the cystic artery, c43).
                Vector3 axis = ab / Mathf.Sqrt(l2);
                Vector3 back = -(nsum - axis * Vector3.Dot(nsum, axis));
                if (back.sqrMagnitude < 0.25f * n * n * 0.01f) return;
                _liningOut = back.normalized;
                _liningOutKnown = true;
                return;
            }
            Vector3 from = a + ab * Mathf.Clamp01(tMin), to = a + ab * Mathf.Clamp01(tMax);
            Bounds box = new Bounds(from, Vector3.zero);
            box.Encapsulate(to);
            box.Expand(2f * (Core + Reach + MaxPush));
            Clearance.SoftIn(box, _softPts);
            SoftOffsets(from, to);
        }

        /// <summary>Each soft point's offset from the stretch from..to (as WayHits works it out), and the per point caches emptied.</summary>
        void SoftOffsets(Vector3 from, Vector3 to)
        {
            Vector3 s = to - from;
            float s2 = s.sqrMagnitude;
            int n = _softPts.Count;
            _softOff.Clear();
            for (int k = 0; k < n; k++)
            {
                Vector3 q = _softPts[k];
                float t = s2 > 1e-10f ? Mathf.Clamp01(Vector3.Dot(q - from, s) / s2) : 0f;
                _softOff.Add(q - (from + s * t));
            }
            if (_softNow.Length < n) { _softNow = new string[n + n / 4]; _softSide = new float[n + n / 4]; _softSideKnown = new bool[n + n / 4]; }
            System.Array.Clear(_softNow, 0, n);
            System.Array.Clear(_softSideKnown, 0, n);
        }

        /// <summary>The lining mesh's normals in world space (cached on its basis), null when it has none.</summary>
        Vector3[] LiningNormals(Basis basis)
        {
            if (basis == null || basis.Mesh == null || Lining == null) return null;
            if (basis.NormalsWorld != null) return basis.NormalsWorld;
            Vector3[] nl = basis.Mesh.normals;
            if (nl == null || nl.Length != basis.World.Length) return null;
            Matrix4x4 m = Lining.transform.localToWorldMatrix;
            var nw = new Vector3[nl.Length];
            for (int i = 0; i < nl.Length; i++) nw[i] = m.MultiplyVector(nl[i]).normalized;
            basis.NormalsWorld = nw;
            return nw;
        }

        /// <summary>+1 for the wall's side of the lining (tissue that is no organ), -1 for the cavity's (the gas, an organ), 0 on a surface or not known.</summary>
        float WallSide(Vector3 q)
        {
            int w = Clearance.Where(q);
            if (w == 0) return -1f;
            if (w == 2) return Clearance.OrganAt(q).Length > 0 ? -1f : 1f;
            return 0f;
        }

        /// <summary>
        /// 0 for a way that carries the surface into no tissue; else how much (1 for the lining; for an organ, the soft
        /// particles it would cover): for the lining, a way that does not go into the wall (more than 37 degrees off its side away from the
        /// gas; along the shaft, when the field there is not the wall); for an organ, a way whose push covers a soft
        /// body's particle (the particle, moved back by the push it gets there, lies in the organ as built, and it does
        /// not now).
        /// </summary>
        int WayHits(bool lining, string organ, Vector3 a, Vector3 ab, float l2, float tMin, float tMax, Vector3 dir, float push, bool tent)
        {
            if (lining)
            {
                if (!_liningOutKnown) return 0;
                if (tent)
                {
                    Vector3 tip = a + ab;
                    float side = WallSide(tip + dir * 0.004f) + WallSide(tip + dir * 0.008f);
                    return side > 0f ? 0 : 1;
                }
                // Within 37 degrees of it (at 60 to 70 degrees off, the push along the wall swept the lining 3.6 mm over the
                // gall bladder lying against it, c49).
                _liningSoftHits = 0;
                if (LiningSoft && _softPts.Count > 0 && push >= 0.001f)
                {
                    // And not over a soft body: a soft particle in the push's column that the moved lining would leave on
                    // the wall's side (the lining pushed 15 to 19 mm off the L hook left the gall bladder 6.3 mm behind it,
                    // run j29v, step 10).
                    float lfar = Core + Reach, lcol = push + Core;
                    for (int k = 0; k < _softPts.Count; k++)
                    {
                        Vector3 q = _softPts[k], off = _softOff[k];
                        float sm = Vector3.Dot(off, dir);
                        if (sm <= 0f) continue;
                        float d = (off - dir * sm).magnitude;
                        if (d >= lfar) continue;
                        float dm = sm - lcol;
                        if (dm >= Reach) continue;
                        float w = d <= Core ? 1f : 1f - (d - Core) / Reach;
                        w = w * w * (3f - 2f * w);
                        if (dm > 0f) { float w2 = 1f - dm / Reach; w *= w2 * w2 * (3f - 2f * w2); }
                        float move = w * push;
                        if (move < 0.002f) continue;
                        if (!_softSideKnown[k]) { _softSide[k] = WallSide(q); _softSideKnown[k] = true; }
                        // Only whether any is hit is used (the penalty), so the first one ends the look.
                        if (_softSide[k] <= 0f && WallSide(q - dir * move) > 0f) { _liningSoftHits++; break; }
                    }
                }
                return (Vector3.Dot(dir, _liningOut) >= 0.8f ? 0 : 1) + _liningSoftHits;
            }
            if (_softPts.Count == 0 || push < 0.001f) return 0;
            float far = Core + Reach, column = push + Core;
            for (int k = 0; k < _softPts.Count; k++)
            {
                Vector3 q = _softPts[k], off = _softOff[k];
                float sm = Vector3.Dot(off, dir);
                // Behind the push the organ goes away from it.
                if (sm <= 0f) continue;
                float d = (off - dir * sm).magnitude;
                if (d >= far) continue;
                float dm = sm - column;
                if (dm >= Reach) continue;
                float w = d <= Core ? 1f : 1f - (d - Core) / Reach;
                w = w * w * (3f - 2f * w);
                if (dm > 0f) { float w2 = 1f - dm / Reach; w *= w2 * w2 * (3f - 2f * w2); }
                float move = w * push;
                if (move < 0.002f) continue;
                // The organs that touch it go with it (its seams: segment V with segment IV, which the clip applier
                // pushed over the gall bladder, c45): a particle the push would cover with any organ counts.
                string now = _softNow[k] ??= Clearance.OrganAt(q);
                string from1 = Clearance.OrganAt(q - dir * move), from2 = Clearance.OrganAt(q - dir * (0.5f * move));
                // Only whether any is hit is used (the penalty and the count of contacts with no free way), so the first ends it.
                if ((from1.Length > 0 && from1 != now) || (from2.Length > 0 && from2 != now)) return 1;
            }
            return 0;
        }

        void NoPress(MeshFilter f, LapInstrument tool, Contact c, Vector3 a, Vector3 b, bool lining)
        {
            if (c != null) { c.Seen = true; c.Pressing = false; c.Target = 0f; c.Need = 0f; c.LastA = a; c.LastB = b; }
            else if (lining) _liningClear[tool] = (a, b);
            else _clearPose[(f, tool)] = (a, b);
        }

        Pushed Take(MeshFilter f, Basis basis, bool seen = true)
        {
            if (_pushed.TryGetValue(f, out Pushed have)) return have;
            if (!_works.TryGetValue(f, out Mesh work) || work == null)
            {
                work = Instantiate(basis.Mesh);
                work.name = basis.Mesh.name + " (pushed)";
                work.MarkDynamic();
                _works[f] = work;
            }
            else work.SetVertices(basis.Local);
            var p = new Pushed { Filter = f, Basis = basis, Work = work, Current = (Vector3[])basis.Local.Clone(), Shown = (Vector3[])basis.Local.Clone(), ShownVel = new Vector3[basis.Local.Length] };
            f.sharedMesh = work;
            float sx = Mathf.Abs(f.transform.lossyScale.x), st = MeshBlend.Stretch(f.transform);
            if (st > 1.05f * sx && _stretchTold.Add(f)) Debug.Log("[Surgeo] Organ give: " + f.name + " is stretched " + (st / Mathf.Max(1e-9f, sx)).ToString("0.00") + " times its x scale along its longest axis (lossy scale " + f.transform.lossyScale.ToString("0.0000") + "); its easing limits use the longest axis.");
            p.Renderer = f.GetComponent<MeshRenderer>();
            if (p.Renderer != null)
            {
                p.Mode = p.Renderer.rayTracingMode;
                if (DynamicRayTracing && seen) p.Renderer.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicGeometry;
            }
            _pushed[f] = p;
            return p;
        }

        /// <summary>The pushes on a mesh: its own contacts, and the lining's on its vertices behind the lining (all of the lining's own); only the vertices near a pressed stretch move (and those moved before go back).</summary>
        void Apply(Pushed p)
        {
            Basis basis = p.Basis;
            p.AppliedFrame = Time.frameCount;
            long cf = FrameCost.Begin();
            if (p.Mark == null || p.Mark.Length != p.Current.Length) p.Mark = new byte[p.Current.Length];
            if (_trace != null) TraceVertex(p, "start");
            foreach (int i in p.Touched) { p.Current[i] = basis.Local[i]; if (i < p.Mark.Length) p.Mark[i] = 0; }
            p.Touched.Clear();
            p.TouchedSet.Clear();
            Matrix4x4 toLocal = p.Filter.transform.worldToLocalMatrix;
            float grow = 0f;
            _mark = p.Mark;
            // an attached sheet's own pushes leave its pinned rim (-surgeo-sheet-attach-mm; null when off)
            float[] ownS = _ownScale.Count > 0 && _ownScale.TryGetValue(p.Filter, out float[] os) && os.Length == basis.World.Length ? os : null;
            foreach (Contact c in p.Contacts.Values) grow = Mathf.Max(grow, Field(basis, c, toLocal, null, p.Current, p.Touched, p.TouchedSet, ownS));
            if (p.IsLining || p.Lined)
            {
                bool[] only = p.IsLining ? null : (Behind(basis) ? basis.Behind : null);
                if (p.IsLining || only != null)
                    foreach (Contact c in _liningContacts.Values) grow = Mathf.Max(grow, Field(basis, c, toLocal, only, p.Current, p.Touched, p.TouchedSet));
            }
            foreach (var (owner, c) in p.Seams)
            {
                if (!_seamWeights.TryGetValue((p.Filter, owner.Filter), out float[] w) || w == null || w.Length != basis.World.Length) continue;
                grow = Mathf.Max(grow, Field(basis, c, toLocal, null, p.Current, p.Touched, p.TouchedSet, w));
            }
            _mark = null;
            FrameCost.End("OrganGive write: fields", cf);
            if (_trace != null) TraceVertex(p, "fields");
            cf = FrameCost.Begin();
            Ease(p);
            FrameCost.End("OrganGive write: ease", cf);
            if (_trace != null) TraceVertex(p, "eased");
            cf = FrameCost.Begin();
            p.Work.SetVertices(p.Current);
            FrameCost.End("OrganGive write: set vertices", cf);
            MeshBlend.Wrote(p.Work);
            Writes++;
            Bounds bb = basis.Mesh.bounds;
            bb.Expand(2f * grow + 0.002f);
            p.Work.bounds = bb;
        }

        /// <summary>
        /// No vertex of a pushed mesh is drawn more than MaxGiveSpeed times the frame's time from where it was last drawn, and
        /// its speed changes at most MaxGiveAccel times the frame's time (it slows down to stop at its place): it goes on
        /// toward its place over the next frames (a push's magnitude limited alone still moved vertices 10.7 mm in a
        /// frame where the pressed stretch slid along the colon, run j7v, step 5). Vertices on their way back to their
        /// basis are kept in Touched, so the next write starts them from there.
        /// </summary>
        void Ease(Pushed p)
        {
            p.Easing = false;
            if (MaxGiveSpeed <= 0f || p.Shown == null || p.Shown.Length != p.Current.Length) return;
            // The most a local length is stretched in the world (the largest axis of the transform, not its x scale alone:
            // limits set by the x scale alone are looser along a longer axis; suspected for the portal vein vertices
            // drawn with 3.4 mm jumps, twice what the limits allow, runs j22v and j23v, steps 10 and 12).
            float scale = Mathf.Max(1e-6f, MeshBlend.Stretch(p.Filter.transform));
            float dt = _dt, vmax = MaxGiveSpeed / scale, amax = MaxGiveAccel > 0f ? MaxGiveAccel / scale : float.MaxValue;
            if (p.ShownVel == null || p.ShownVel.Length != p.Shown.Length) p.ShownVel = new Vector3[p.Shown.Length];
            Vector3[] local = p.Basis.Local;
            foreach (int i in p.Off) if (p.TouchedSet.Add(i)) { p.Touched.Add(i); if (p.Mark != null && i < p.Mark.Length) p.Mark[i] = 1; }
            p.Off.Clear();
            // Every vertex, not only the pushed ones: a blend's new shape under a push moved the others at once (the bowel
            // 6.4 mm in a frame at the end of the table tilt, run j15v, step 7).
            int count = p.Current.Length;
            // Every vertex after a new basis; else only the touched ones (the pushed, and those off their place before):
            // the others are at their place and still (every vertex of the lining every write was most of the ease's 7 to 9
            // ms a frame, p18, steps 10 and 12).
            bool all = p.EasedAll != p.Basis;
            p.EasedAll = p.Basis;
            List<int> list = p.EaseList;
            list.Clear();
            if (!all) list.AddRange(p.Touched);
            int total = all ? count : list.Count;
            if (BurstField) { EaseBurst(p, all, total, local, dt, vmax, amax); return; }
            for (int j = 0; j < total; j++)
            {
                int i = all ? j : list[j];
                if (i >= count) continue;
                if (p.Current[i] == p.Shown[i] && p.ShownVel[i] == Vector3.zero)
                {
                    // Still where it was drawn: it stays listed while off its basis (as EaseJob).
                    if (p.Current[i] != local[i]) p.Off.Add(i);
                    continue;
                }
                Vector3 d = p.Current[i] - p.Shown[i];
                float dist = d.magnitude;
                Vector3 v0 = p.ShownVel[i];
                // The speed it may have here: at most vmax, no more than it can stop from within the distance left, and no
                // more than reaches its place this frame.
                float want = Mathf.Min(vmax, Mathf.Min(Mathf.Sqrt(2f * amax * dist), dist / dt));
                Vector3 vWant = dist > 1e-9f ? d * (want / dist) : Vector3.zero;
                Vector3 dv = vWant - v0;
                float dvl = dv.magnitude, dvMax = amax * dt;
                Vector3 v = dvl > dvMax ? v0 + dv * (dvMax / dvl) : vWant;
                Vector3 move = v * dt;
                // Stopped at its place only when the speed that takes keeps within the change allowed, and the speed kept
                // is the one drawn (set to its place while the speed kept was the one asked for, a vertex went on next
                // frame at a speed it had not been drawn at: the left portal vein 3.3 mm, jump probe, run j24v, step 10).
                if (Vector3.Dot(move, d) > 0f && move.sqrMagnitude > dist * dist)
                {
                    Vector3 vd = d / dt;
                    if ((vd - v0).sqrMagnitude <= dvMax * dvMax) { move = d; v = vd; }
                }
                if ((d - move).sqrMagnitude > 1e-14f || v.sqrMagnitude > 1e-12f) p.Easing = true;
                p.Current[i] = p.Shown[i] + move;
                p.ShownVel[i] = v;
                p.Shown[i] = p.Current[i];
                if (p.Current[i] != local[i] || v != Vector3.zero) p.Off.Add(i);
            }
        }

        /// <summary>
        /// One contact's column on a mesh's vertices (only those marked in only, when given): moved by the push times the
        /// weight, into v (local), the moved ones added to touched. Returns the push (m).
        /// </summary>
        float Field(Basis basis, Contact c, Matrix4x4 toLocal, bool[] only, Vector3[] v, List<int> touched, HashSet<int> touchedSet, float[] scale = null)
        {
            float m = c.Push.magnitude;
            if (m < 1e-6f) return 0f;
            float far = Core + Reach;
            Vector3 local = toLocal.MultiplyVector(c.Push);
            Vector3 along = c.Push / m;
            Vector3 ab = c.To - c.From;
            float l2 = ab.sqrMagnitude;
            // Along the push the column is whole out to the push and Core either side, then fades over Reach.
            float column = m + Core;
            if (BurstField && _mark != null && _mark.Length == v.Length && basis.World.Length == v.Length)
            {
                FieldBurst(basis, c, local, along, ab, l2, column, far, only, scale, v, touched, touchedSet);
                return m;
            }
            basis.Gather(ColumnBox(c), _near);
            foreach (int i in _near)
            {
                if (only != null && !only[i]) continue;
                if (scale != null && scale[i] <= 0f) continue;
                Vector3 w0 = basis.World[i];
                float t = l2 > 1e-10f ? Mathf.Clamp01(Vector3.Dot(w0 - c.From, ab) / l2) : 0f;
                // Distance across the push: the tissue moves as a column along the push (all of it in the shaft's way
                // moves the whole way; fading by the distance from the pressed stretch, the far side of a loop moved less
                // and swept back through the shaft).
                Vector3 off = w0 - (c.From + ab * t);
                float sm = Vector3.Dot(off, along);
                float d = (off - along * sm).magnitude;
                if (d >= far) continue;
                // A tent (the push along the shaft) is whole from Core behind the pressed stretch on and fades over Core
                // behind that (the shaft's way in, the port's crossing of the lining, stays).
                float dm = c.Ahead && sm < 0f ? -sm - Core : Mathf.Abs(sm) - column;
                float fade = c.Ahead && sm < 0f ? Core : Reach;
                if (dm >= fade) continue;
                float w = d <= Core ? 1f : 1f - (d - Core) / Reach;
                w = w * w * (3f - 2f * w);
                if (dm > 0f) { float w2 = 1f - dm / fade; w *= w2 * w2 * (3f - 2f * w2); }
                if (scale != null) w *= scale[i];
                if (touchedSet.Add(i)) touched.Add(i);
                v[i] += local * w;
            }
            return m;
        }

        // ------------------------------------------------------------------ the lining's wall dent asks for the push

        /// <summary>The mesh a filter shows without this push (and without the wall dents, for the lining): what the clearance field is made from.</summary>
        public Mesh BuiltMesh(MeshFilter f)
        {
            if (f == null) return null;
            if (_pushed.TryGetValue(f, out Pushed p) && f.sharedMesh == p.Work) return p.Basis.Mesh;
            if (f == Lining && _liningOwner != null) return _liningOwner.BaseMesh(f);
            return f.sharedMesh;
        }

        public bool Pushes(MeshFilter f) => f != null && f == Lining && _liningOn && isActiveAndEnabled;

        [Tooltip("The contacts' columns on a pushed mesh's vertices worked out in Burst (in C# they were 13 to 17 ms a frame, p18, steps 10 and 12).")]
        public bool BurstField = true;
        // The mark array of the mesh Apply or AddPush is writing (null elsewhere).
        byte[] _mark;
        int[] _fieldOut = new int[0];

        /// <summary>Field's column in Burst over the cells the column's box overlaps; the same weights as the C# path.</summary>
        unsafe void FieldBurst(Basis basis, Contact c, Vector3 local, Vector3 along, Vector3 ab, float l2, float column, float far, bool[] only, float[] scale, Vector3[] v, List<int> touched, HashSet<int> touchedSet)
        {
            Bounds box = ColumnBox(c);
            Vector3 lo = box.min - basis.Origin, hi = box.max - basis.Origin;
            int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.x / CellSize)), y0 = Mathf.Max(0, Mathf.FloorToInt(lo.y / CellSize)), z0 = Mathf.Max(0, Mathf.FloorToInt(lo.z / CellSize));
            int x1 = Mathf.Min(basis.Nx - 1, Mathf.FloorToInt(hi.x / CellSize)), y1 = Mathf.Min(basis.Ny - 1, Mathf.FloorToInt(hi.y / CellSize)), z1 = Mathf.Min(basis.Nz - 1, Mathf.FloorToInt(hi.z / CellSize));
            if (x1 < x0 || y1 < y0 || z1 < z0) return;
            if (_fieldOut.Length < v.Length) _fieldOut = new int[v.Length];
            int count = 0;
            fixed (Vector3* world = basis.World)
            fixed (Vector3* vv = v)
            fixed (int* start = basis.Start)
            fixed (int* index = basis.Index)
            fixed (byte* mark = _mark)
            fixed (int* outIdx = _fieldOut)
            fixed (bool* onlyP = only)
            fixed (float* scaleP = scale)
            {
                var job = new FieldJob
                {
                    World = (float3*)world, V = (float3*)vv, Start = start, Index = index, Mark = mark, Out = outIdx, Count = &count,
                    Only = onlyP, Scale = scaleP, Nx = basis.Nx, Ny = basis.Ny, Nz = basis.Nz,
                    X0 = x0, X1 = x1, Y0 = y0, Y1 = y1, Z0 = z0, Z1 = z1,
                    From = c.From, Ab = ab, L2 = l2, Along = along, Local = local, Column = column, Far = far, Core = Core, Reach = Reach, Ahead = c.Ahead,
                };
                job.Run();
            }
            for (int k = 0; k < count; k++) { int i = _fieldOut[k]; touched.Add(i); touchedSet.Add(i); }
        }

        [BurstCompile]
        unsafe struct FieldJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* World, V;
            [NativeDisableUnsafePtrRestriction] public int* Start, Index, Out, Count;
            [NativeDisableUnsafePtrRestriction] public byte* Mark;
            [NativeDisableUnsafePtrRestriction] public bool* Only;
            [NativeDisableUnsafePtrRestriction] public float* Scale;
            public int Nx, Ny, Nz, X0, X1, Y0, Y1, Z0, Z1;
            public float3 From, Ab, Along, Local;
            public float L2, Column, Far, Core, Reach;
            public bool Ahead;

            public void Execute()
            {
                int n = *Count;
                for (int x = X0; x <= X1; x++)
                    for (int y = Y0; y <= Y1; y++)
                        for (int z = Z0; z <= Z1; z++)
                        {
                            int cell = (x * Ny + y) * Nz + z;
                            for (int k = Start[cell]; k < Start[cell + 1]; k++)
                            {
                                int i = Index[k];
                                if (Only != null && !Only[i]) continue;
                                if (Scale != null && Scale[i] <= 0f) continue;
                                float3 w0 = World[i];
                                float t = L2 > 1e-10f ? math.saturate(math.dot(w0 - From, Ab) / L2) : 0f;
                                float3 off = w0 - (From + Ab * t);
                                float sm = math.dot(off, Along);
                                float d = math.length(off - Along * sm);
                                if (d >= Far) continue;
                                bool behind = Ahead && sm < 0f;
                                float dm = behind ? -sm - Core : math.abs(sm) - Column;
                                float fade = behind ? Core : Reach;
                                if (dm >= fade) continue;
                                float w = d <= Core ? 1f : 1f - (d - Core) / Reach;
                                w = w * w * (3f - 2f * w);
                                if (dm > 0f) { float w2 = 1f - dm / fade; w *= w2 * w2 * (3f - 2f * w2); }
                                if (Scale != null) w *= Scale[i];
                                if (Mark[i] == 0) { Mark[i] = 1; Out[n++] = i; }
                                V[i] += Local * w;
                            }
                        }
                *Count = n;
            }
        }

        public void AddPush(MeshFilter f, Vector3[] baseLocal, Vector3[] v, List<int> touched, HashSet<int> touchedSet)
        {
            Basis basis = _liningBasis;
            if (basis == null || basis.Local.Length != baseLocal.Length) return;
            Matrix4x4 toLocal = f.transform.worldToLocalMatrix;
            // The Burst columns with a mark array of the touched vertices, cleared after.
            if (BurstField)
            {
                if (_addMark.Length != v.Length) _addMark = new byte[v.Length];
                foreach (int i in touched) if (i < _addMark.Length) _addMark[i] = 1;
                _mark = _addMark;
            }
            foreach (Contact c in _liningContacts.Values) Field(basis, c, toLocal, null, v, touched, touchedSet);
            if (BurstField)
            {
                foreach (int i in touched) if (i < _addMark.Length) _addMark[i] = 0;
                _mark = null;
            }
        }

        byte[] _addMark = new byte[0];

        /// <summary>
        /// The camera's line of sight from the lens to a point short of its target (the target's own surroundings left
        /// out): an organ across it (a loop of bowel that hid the target from every pose of the scope) is pushed off it as
        /// off a shaft of the radius (m), the way a team holds a loop aside; not the lining. Cleared by ClearSight.
        /// </summary>
        public void SetSight(Vector3 lens, Vector3 to, float radius)
        {
            _sightOn = true;
            _sightA = lens;
            _sightB = to;
            _sightR = radius;
        }

        public void ClearSight() => _sightOn = false;

        // -surgeo-give-sight-shared 1 (default off). Not from the paper (OrganGive is Surgeo's give of the static meshes; the paper has no
        // static tissue). Each organ across the line of sight was pushed its own way by its own need, and its neighbours went along only
        // within SeamFade (6 mm) of it, adding their own pushes on top: in final2_adrenal (steps 8-13) the mesentery went 46 mm, the jejunum
        // segments 16-20 mm, the transverse mesocolon 36 mm, so the 4 mm seam bands tore (ragged bowel ends, a hollow look, the mesocolon
        // edge shown from below) and touching pieces passed through each other. With the switch, the largest sight push (after its easing)
        // is the one field of the line of sight: every organ whose bounds meet that column gets the same push, so the field is continuous
        // across touching organs (they move as one body, the way a held loop takes its mesentery with it); the sight takes no seams.
        static readonly bool s_SightShared = SurgeoCommandLine.RawValue("-surgeo-give-sight-shared") == "1";
        int _sightSharedLogs;
        int _sightSharedLast = -1;

        void SightShared()
        {
            Contact lead = null;
            Pushed leadOf = null;
            foreach (Pushed p in _pushed.Values)
                if (p.Contacts.TryGetValue(_sightKey, out Contact c) && c.Push.sqrMagnitude > 1e-12f && (lead == null || c.Push.sqrMagnitude > lead.Push.sqrMagnitude)) { lead = c; leadOf = p; }
            if (lead == null) return;     // no sight push: the copies ease back by themselves (Follow, Relax)
            // The column is the whole line of sight, not the lead organ's pressed stretch: an organ across the line elsewhere
            // (a loop near the lens while the lead lies near the target) must still be cleared by the one field.
            lead.From = _sightA; lead.To = _sightB;
            Bounds box = ColumnBox(lead);
            int moved = 0;
            foreach (MeshFilter f in Organs)
            {
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                if (!_pushed.TryGetValue(f, out Pushed p))
                {
                    if (!Near(f, box)) continue;
                    Basis b = BasisOf(f);
                    if (b == null || !b.Bounds.Intersects(box)) continue;
                    p = Take(f, b);
                    if (p == null) continue;
                }
                else if (!p.Basis.Bounds.Intersects(box) && !p.Contacts.ContainsKey(_sightKey)) continue;
                if (!p.Contacts.TryGetValue(_sightKey, out Contact c)) { c = new Contact(); p.Contacts[_sightKey] = c; }
                moved++;
                if (c == lead) continue;
                c.Push = lead.Push; c.From = lead.From; c.To = lead.To; c.Ahead = lead.Ahead; c.TargetDir = lead.TargetDir;
                c.Target = lead.Target; c.Need = lead.Need; c.LastNeed = lead.LastNeed; c.Pressing = lead.Pressing; c.Seen = true;
            }
            if (moved != _sightSharedLast && _sightSharedLogs < 40)
            {
                _sightSharedLogs++;
                Debug.Log("[Surgeo] Organ give: sight shared: " + moved + " organs under one line-of-sight push of " + (lead.Push.magnitude * 1000f).ToString("0.0") + " mm (lead " + (leadOf.Filter != null ? leadOf.Filter.name : "?") + ").");
            }
            _sightSharedLast = moved;
        }

        /// <summary>The most an organ or the lining needs to give way to the instrument now (m; 0: none).</summary>
        public float NeedOf(LapInstrument tool)
        {
            float most = _liningContacts.TryGetValue(tool, out Contact l) ? l.Need : 0f;
            foreach (Pushed p in _pushed.Values)
                if (p.Contacts.TryGetValue(tool, out Contact c)) most = Mathf.Max(most, c.Need);
            return most;
        }

        /// <summary>The line of sight is pushing an organ now.</summary>
        public bool SightPushing { get; private set; }

        /// <summary>Goes up whenever a drawn organ or the lining changes shape here (a push written or let go of): what collides with the drawn shapes reads them again.</summary>
        public static int Writes { get; private set; }

        [Tooltip("How far (m) back from the tip of jaws that hold tissue the organs and the lining stop giving way to the shaft.")]
        public float HeldFree = 0.04f;

        // ------------------------------------------------------------------ trace (-surgeo-organ-trace name,name)

        // The organs whose drawn vertices are followed each frame (their names contain one of these), else null.
        readonly string[] _trace = ReadTrace();
        readonly Dictionary<MeshFilter, (Vector3[] last, Vector3[] move)> _traced = new Dictionary<MeshFilter, (Vector3[], Vector3[])>();
        readonly Dictionary<MeshFilter, (Matrix4x4 m, Vector3[] local)> _tracedLocal = new Dictionary<MeshFilter, (Matrix4x4, Vector3[])>();
        readonly Dictionary<MeshFilter, string> _traceWhy = new Dictionary<MeshFilter, string>();
        int _traceLogged, _desyncLogged;

        static string[] ReadTrace()
        {
            string v = SurgeoCommandLine.RawValue("-surgeo-organ-trace");
            return string.IsNullOrEmpty(v) ? null : v.Split(',');
        }

        bool Traced(MeshFilter f)
        {
            if (f == null) return false;
            foreach (string t in _trace) if (t.Length > 0 && f.name.Contains(t)) return true;
            return false;
        }

        /// <summary>
        /// Each traced organ's drawn vertices in the world after this frame's writes: when a vertex's move differs from its
        /// move the frame before by more than 2 mm, logs what OrganGive did to the organ this frame (pushed or given back,
        /// its contacts, seams, the lining's push, easing, a new basis, the mesh drawn), to find what makes a drawn jump.
        /// </summary>
        void Trace()
        {
            foreach (MeshFilter f in Organs)
            {
                if (!Traced(f) || _desyncLogged >= 60 || !_pushed.TryGetValue(f, out Pushed dp) || dp.Shown == null || dp.Shown.Length != dp.Current.Length) continue;
                int desync = 0, first = -1; float worst = 0f;
                for (int i = 0; i < dp.Current.Length; i++)
                {
                    float e = (dp.Current[i] - dp.Shown[i]).sqrMagnitude;
                    if (e > 1e-8f) { desync++; if (e > worst) { worst = e; first = i; } }
                }
                if (desync == 0) continue;
                _desyncLogged++;
                Debug.Log("[Surgeo] Organ trace desync: " + f.name + " at " + Time.timeAsDouble.ToString("0.000") + " s, " + desync + " vertices written off where the ease left them (most " +
                          (Mathf.Sqrt(worst) * 1000f).ToString("0.0") + " mm, vertex " + first + ", touched " + dp.TouchedSet.Contains(first) + ", mark " + (dp.Mark != null && first < dp.Mark.Length ? dp.Mark[first] : -1) +
                          ", off " + dp.Off.Contains(first) + ", on its basis " + ((dp.Current[first] - dp.Basis.Local[first]).sqrMagnitude < 1e-10f) + "); written this frame " + (dp.AppliedFrame == Time.frameCount) + ".");
            }
            foreach (MeshFilter f in Organs)
            {
                if (!Traced(f) || _traceLogged >= 200) continue;
                Mesh m = f.sharedMesh;
                if (m == null) continue;
                Vector3[] v = m.vertices;
                Matrix4x4 w = f.transform.localToWorldMatrix;
                if (!_traced.TryGetValue(f, out var st) || st.last.Length != v.Length)
                {
                    st = (new Vector3[v.Length], new Vector3[v.Length]);
                    for (int i = 0; i < v.Length; i++) st.last[i] = w.MultiplyPoint3x4(v[i]);
                    _traced[f] = st;
                    continue;
                }
                float most = 0f; int at = -1;
                for (int i = 0; i < v.Length; i++)
                {
                    Vector3 now = w.MultiplyPoint3x4(v[i]);
                    Vector3 move = now - st.last[i];
                    float change = (move - st.move[i]).magnitude;
                    if (change > most) { most = change; at = i; }
                    st.move[i] = move;
                    st.last[i] = now;
                }
                // The world move of that vertex split: by the organ's transform (its local place last frame) and by its local place.
                Vector3 byTransform = Vector3.zero, byLocal = Vector3.zero;
                if (_tracedLocal.TryGetValue(f, out var lt) && lt.local.Length == v.Length && at >= 0)
                {
                    byTransform = w.MultiplyPoint3x4(lt.local[at]) - lt.m.MultiplyPoint3x4(lt.local[at]);
                    byLocal = w.MultiplyVector(v[at] - lt.local[at]);
                }
                _tracedLocal[f] = (w, v);
                string why = "";
                _traceWhy.TryGetValue(f, out why);
                _traceWhy.Remove(f);
                if (most <= 0.002f) continue;
                _traceLogged++;
                var sb = new System.Text.StringBuilder();
                sb.Append("[Surgeo] Organ trace: ").Append(f.name).Append(" at ").Append(Time.timeAsDouble.ToString("0.000")).Append(" s, a drawn vertex's move changed ")
                  .Append((most * 1000f).ToString("0.0")).Append(" mm (vertex ").Append(at).Append(", moved ").Append((st.move[at].magnitude * 1000f).ToString("0.0"))
                  .Append(" mm: by the transform ").Append((byTransform.magnitude * 1000f).ToString("0.0")).Append(", by its local place ").Append((byLocal.magnitude * 1000f).ToString("0.0"))
                  .Append(" mm); drawn mesh ").Append(m.name);
                if (_pushed.TryGetValue(f, out Pushed p))
                {
                    sb.Append(", pushed (work mesh drawn ").Append(f.sharedMesh == p.Work).Append(", basis mesh ").Append(p.Basis != null && p.Basis.Mesh != null ? p.Basis.Mesh.name : "none")
                      .Append("), easing ").Append(p.Easing).Append(", off ").Append(p.Off.Count).Append(", lined ").Append(p.Lined).Append(", seams ").Append(p.Seams.Count);
                    foreach (var kv in p.Contacts)
                        sb.Append("; contact ").Append(kv.Key != null ? kv.Key.name : "?").Append(" push ").Append((kv.Value.Push.magnitude * 1000f).ToString("0.0")).Append(" mm need ").Append((kv.Value.Need * 1000f).ToString("0.0")).Append(" pressing ").Append(kv.Value.Pressing);
                    foreach (var (owner, c) in p.Seams)
                        sb.Append("; seam of ").Append(owner.Filter != null ? owner.Filter.name : "?").Append(" push ").Append((c.Push.magnitude * 1000f).ToString("0.0")).Append(" mm");
                    // Vertices drawn somewhere other than where the ease last left them (Shown): moved without the ease.
                    if (p.Shown != null && p.Shown.Length == p.Current.Length)
                    {
                        int desync = 0, first = -1; float worst = 0f;
                        for (int i = 0; i < p.Current.Length; i++)
                        {
                            float e = (p.Current[i] - p.Shown[i]).sqrMagnitude;
                            if (e > 1e-8f) { desync++; if (e > worst) { worst = e; first = i; } }
                        }
                        sb.Append("; drawn off the eased place ").Append(desync);
                        if (first >= 0)
                            sb.Append(" (most ").Append((Mathf.Sqrt(worst) * 1000f).ToString("0.0")).Append(" mm, vertex ").Append(first).Append(", touched ").Append(p.TouchedSet.Contains(first))
                              .Append(", mark ").Append(p.Mark != null && first < p.Mark.Length ? p.Mark[first] : -1).Append(", off ").Append(p.Off.Contains(first))
                              .Append(", on its basis ").Append((p.Current[first] - p.Basis.Local[first]).sqrMagnitude < 1e-10f).Append(")");
                    }
                    if (at >= 0 && p.Current != null && at < p.Current.Length && p.Basis != null && at < p.Basis.Local.Length)
                    {
                        sb.Append("; that vertex mark ").Append(p.Mark != null && at < p.Mark.Length ? p.Mark[at] : -1).Append(", off ").Append(p.Off.Contains(at));
                        sb.Append("; that vertex ").Append(((p.Current[at] - p.Basis.Local[at]).magnitude * 1000f).ToString("0.0")).Append(" mm off its basis (local), drawn ")
                          .Append(((v[at] - p.Current[at]).magnitude * 1000f).ToString("0.0")).Append(" mm from what was written, touched ").Append(p.TouchedSet.Contains(at));
                        if (p.ShownVel != null && at < p.ShownVel.Length) sb.Append(", eased speed ").Append((p.ShownVel[at].magnitude * 1000f).ToString("0")).Append(" mm/s local");
                    }
                }
                else sb.Append(", not pushed");
                if (!string.IsNullOrEmpty(why)) sb.Append("; this frame: ").Append(why);
                Debug.Log(sb.ToString());
            }
        }

        // One vertex of the traced organs followed through each write from a game time on (-surgeo-organ-trace-vertex N,
        // -surgeo-organ-trace-from S): where it is against its basis, its eased place and speed, and the lists it is in.
        readonly int _traceVertex = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-organ-trace-vertex"), out int tv) ? tv : -1;
        readonly float _traceFrom = float.TryParse(SurgeoCommandLine.RawValue("-surgeo-organ-trace-from"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float tf) ? tf : 0f;
        int _vertexLogged;

        void TraceVertex(Pushed p, string at)
        {
            int i = _traceVertex;
            if (i < 0 || _vertexLogged >= 600 || Time.timeAsDouble < _traceFrom || !Traced(p.Filter) || p.Current == null || i >= p.Current.Length || p.Basis == null || i >= p.Basis.Local.Length) return;
            _vertexLogged++;
            Vector3 l = p.Basis.Local[i];
            string shown = p.Shown != null && i < p.Shown.Length ? ((p.Shown[i] - l) * 1000f).ToString("0.00") : "none";
            string vel = p.ShownVel != null && i < p.ShownVel.Length ? (p.ShownVel[i] * 1000f).ToString("0.0") : "none";
            Debug.Log("[Surgeo] Organ trace vertex: " + p.Filter.name + " " + i + " at " + Time.timeAsDouble.ToString("0.000") + " s, " + at + ": written " + ((p.Current[i] - l) * 1000f).ToString("0.00") +
                      " mm off its basis, eased place " + shown + " mm, speed " + vel + " mm/s; touched " + p.TouchedSet.Contains(i) + ", off " + p.Off.Contains(i) +
                      ", mark " + (p.Mark != null && i < p.Mark.Length ? p.Mark[i] : -1) + ", easing " + p.Easing + ", eased all " + (p.EasedAll != p.Basis) + ", seams " + p.Seams.Count + ", lined " + p.Lined + ", frame " + Time.frameCount + ".");
        }

        void TraceWhy(MeshFilter f, string what)
        {
            if (_trace == null || !Traced(f)) return;
            _traceWhy[f] = _traceWhy.TryGetValue(f, out string had) && had.Length > 0 ? had + ", " + what : what;
        }

        void Release(MeshFilter f, bool restore)
        {
            TraceWhy(f, restore ? "given back" : "dropped");
            if (!_pushed.TryGetValue(f, out Pushed p)) return;
            if (restore && f != null && f.sharedMesh == p.Work) { f.sharedMesh = p.Basis.Mesh; Writes++; }
            if (p.Renderer != null) p.Renderer.rayTracingMode = p.Mode;
            if (!restore && p.Work != null) { _works.Remove(f); Destroy(p.Work); }
            _pushed.Remove(f);
            foreach (LapInstrument t in Tools) _clearPose.Remove((f, t));
        }

        /// <summary>Gives every organ and the lining back at once (a reset).</summary>
        public void ReleaseAll()
        {
            var all = new List<MeshFilter>(_pushed.Keys);
            foreach (MeshFilter f in all) Release(f, true);
            _seamWeights.Clear();
            _clearPose.Clear();
            _liningContacts.Clear();
            _liningClear.Clear();
            _lined.Clear();
            bool was = _liningOn;
            _liningOn = false;
            _liningShownCount = -1;
            _liningVersion2++;
            if (was && _liningOwner != null) _liningOwner.MarkDirty(Lining);
            LargestPush = LargestLeft = LargestLiningPush = LargestLiningLeft = 0f;
        }

        void OnEnable() => LapInstrument.Give = this;

        void OnDisable() { if (LapInstrument.Give == this) LapInstrument.Give = null; ReleaseAll(); }

        void OnDestroy()
        {
            if (_sightKey != null) Destroy(_sightKey.gameObject);
            foreach (LapInstrument k in _portKeys.Values) if (k != null) Destroy(k.gameObject);
            if (_liningOwner != null && ReferenceEquals(_liningOwner.Extra, this)) _liningOwner.Extra = null;
            foreach (Mesh m in _works.Values) if (m != null) Destroy(m);
            _works.Clear();
        }
    }
}
