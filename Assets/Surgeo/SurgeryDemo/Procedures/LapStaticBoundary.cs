using System;
using System.Collections.Generic;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The last rule against clipping: no particle of a soft body is left inside a static organ, or behind the lining,
    /// deeper than it lay there as built. Every frame, after the physics and after the organ give and the wall dents
    /// have moved the organs and the lining (it runs after OrganGive and WallDent), each particle that lies more than Tolerance deeper than its as built depth is put back
    /// on the surface (Margin short of its as built depth) along the surface's outward normal at its nearest point, and
    /// its velocity into the surface is taken away; then the body is drawn again. The organs are taken as drawn now
    /// (pushed, blended), each closed organ by its own nearest triangles (outward by its signed volume); the lining
    /// where the clearance field puts the particle in the wall's tissue (as the surface probe), its front the side the
    /// gas is on (else its winding). The as built depth is the particle's rest place against the organ's shape with the
    /// gas in, the table flat and nothing lifted or pushed (as the surface probe's baseline): a tube's end in the vessel
    /// it goes on into, a bed in its fossa (kept by rest place, so that a cut that moves rest places is seen). A particle
    /// is looked at again when it, or a shape near it, moved as far as it was from the nearest surface, when the clearance
    /// field puts it in tissue where it did not at its last look, and after a cut. The instruments' shafts and cannulas
    /// are kept clear too: the particles out of them, and the drawn triangles out of the capsules the surface probe checks
    /// (a triangle between two particles kept out can still lie across a shaft). The contacts, beds and holds still do
    /// the work; this rule keeps what they miss from ever being drawn. Every move is counted and the deep ones logged (what
    /// held the particle there), and what the probe still finds is explained from the rule's side, so what goes wrong
    /// underneath stays in the open (-surgeo-lap-no-boundary to turn it off).
    /// </summary>
    [DefaultExecutionOrder(300)]
    public sealed class LapStaticBoundary : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        [Tooltip("How much deeper (m) than as built a particle may lie in an organ or behind the lining before it is put back.")]
        public float Tolerance = 0.001f;
        [Tooltip("A particle put back goes this far (m) short of its as built depth.")]
        public float Margin = 0.0003f;
        [Tooltip("Triangles this near (m) a particle are always found by its cell; beyond, only when the clearance field puts it in tissue or the organ moved that far.")]
        public float Reach = 0.0025f;
        const float CellSize = 0.005f;
        const float RefCell = 0.01f;

        // What it did: this step (the surgeon's step) and in all.
        public int StepMoves { get; private set; }
        public float StepDeepest { get; private set; }
        public string StepDeepestWhat { get; private set; } = "";
        public int TotalMoves { get; private set; }
        /// <summary>Particles put out of an instrument's shaft (in all).</summary>
        public int ShaftMoves { get; private set; }
        /// <summary>Deep readings not taken (deeper than the particle and the shape could have gone, and the clearance field does not agree).</summary>
        public int Doubted { get; private set; }
        public float TotalDeepest { get; private set; }
        public string TotalDeepestWhat { get; private set; } = "";
        int _phase = -1;
        string _phaseName = "";
        bool _finished;
        int _logged;
        readonly HashSet<long> _stepParticles = new HashSet<long>();
        readonly Dictionary<string, int> _stepByBody = new Dictionary<string, int>();

        sealed class Shape
        {
            public MeshFilter Filter;
            public int Slot;
            public bool Lining;
            public float Sign = 1f;
            public bool Use = true;
            public bool Known;
            // How deep (m) a point can lie in the organ at all: 3 times its volume over its area (a convex body's
            // inradius is at most that), and 2 mm; the lining: no limit.
            public float MaxDepth = float.MaxValue;
            public Mesh Mesh;
            public int[] Tris = Array.Empty<int>();
            public readonly List<Vector3> Local = new List<Vector3>(4096);
            public Vector3[] World = Array.Empty<Vector3>();
            public Vector3[] Old = Array.Empty<Vector3>();
            public int Count;
            // The mesh, its write count and its transform when last read (unchanged: not read again), and reads since.
            public Mesh ReadMesh;
            public int ReadVersion = -1, ReadsSkipped;
            public Matrix4x4 ReadMatrix;
            public float Moved;
            public Bounds MovedBox;
            public bool[] MovedV = Array.Empty<bool>();
            public bool FirstRead;
            public bool InRegion;
            public Bounds RegionBox;
            public Bounds TriBox;
            public bool HasRegion;
            public readonly List<int> Region = new List<int>(4096);
            public readonly Dictionary<long, List<int>> Cells = new Dictionary<long, List<int>>();
            public bool CellsDirty = true;
            public RefShape Ref;
            public bool RefMade;
            // The shape as first read (world), the reference when nothing else tells how it was built (no organ give).
            public Vector3[] FirstWorld;
            public int[] FirstTris;
        }

        sealed class RefShape
        {
            public Vector3[] World;
            public int[] Tris;
            public readonly Dictionary<long, List<int>> Cells = new Dictionary<long, List<int>>();
        }

        sealed class Body
        {
            public SoftBodyObject Soft;
            public int Index;
            public LayeredTissueRenderer Layered;
            public SolidTissueRenderer Solid;
            public float[] Free = Array.Empty<float>();
            public Vector3[] Last = Array.Empty<Vector3>();
            // Where each particle was when this body's look began (MaxMove counts from there over all its turns), and which look.
            public Vector3[] From = Array.Empty<Vector3>();
            public int[] FromLook = Array.Empty<int>();
            // The read of the static shapes whose motion was last counted for the particle (once a frame: the way in).
            public int[] ShapeRead = Array.Empty<int>();
            // The clearance field put the particle (the drawn vertex) in tissue at its last look: one kept there unmoved is
            // left; one that was not in tissue then is looked at again as soon as the field puts it in tissue (the field is
            // made again when the static surfaces move, and the surface probe reads it so).
            public bool[] Tissue = Array.Empty<bool>();
            public bool[] VTissue = Array.Empty<bool>();
            // The state's particle version at the last frame (a cut moves rest places: every particle is looked at again).
            public int Version = int.MinValue;
            public int FieldVersion = int.MinValue;
            // 1 an open sheet (a layered fold that is not a shell), -1 not, 0 not known yet.
            public int Sheet;
            public MeshFilter Filter;
            // The drawn triangles (particle triplets for a body drawn at its particles, drawn vertex triplets for the
            // generic renderer's), made again when the drawn mesh's topology changes.
            public Mesh SurfMesh;
            public int SurfVersion = int.MinValue;
            public int[] SurfTris = Array.Empty<int>();
            public int Seen;
            // A body the generic renderer draws (its drawn vertices bound to the simulation's triangles or tetrahedra,
            // not at its particles: the soft ileum, the ileocaecal junction): its drawn vertices are kept out too.
            public Vec3[] Drawn = Array.Empty<Vec3>();
            public Vec3[] DrawnRest = Array.Empty<Vec3>();
            public int DrawnRestVersion = int.MinValue;
            public float[] VFree = Array.Empty<float>();
            public Vector3[] VLast = Array.Empty<Vector3>();
        }

        readonly List<Shape> _shapes = new List<Shape>();
        readonly List<Shape> _near = new List<Shape>();
        readonly List<Body> _bodies = new List<Body>();
        // The as built depth by body (and drawn or not), shape and rest place (0.5 mm), as the surface probe keeps it: by
        // particle number it outlived a cut that moved the particle's rest place (the mesoappendix 9 to 12 mm behind the
        // lining after it was divided, l75).
        readonly Dictionary<(int, int, long), float> _base = new Dictionary<(int, int, long), float>();
        float _nextFind;
        int[] _stamp = new int[0];
        int _query;
        Bounds _region;

        // Per shape, the nearest triangle found for the particle being looked at.
        float[] _best = new float[0];
        float[] _depth = new float[0];
        Vector3[] _normal = new Vector3[0];
        int[] _seen = new int[0];
        int[] _tri = new int[0];
        int _readSerial;
        int _look;
        bool[] _leaving;
        readonly List<Shape> _moving = new List<Shape>();
        // For each cell, the shapes with triangles registered in it (made again when a shape's cells were).
        readonly Dictionary<long, List<int>> _shapesIn = new Dictionary<long, List<int>>();
        bool _indexDirty = true;

        /// <summary>What the rule saw at its last frame (for tests and logs): why it stopped, or how many bodies, shapes and looks.</summary>
        public string Describe() => "last frame " + _lastFrame + " (" + _lastWhy + "); bodies " + _bodies.Count + ", shapes " + _shapes.Count + " (near " + _near.Count + ", moving " + _moving.Count + "); particles looked at " + Looked + ", moves " + TotalMoves + ", doubted " + Doubted;
        /// <summary>Particles and drawn vertices looked at (in all).</summary>
        public int Looked { get; private set; }
        int _lastFrame = -1;
        string _lastWhy = "never ran";

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                _lastFrame = Time.frameCount;
                if (Surgeon == null || Surgeon.Director == null) { _lastWhy = "no surgeon or director"; return; }
                ScopeClearance clear = Surgeon.Director.Clearance;
                if (clear == null || clear.Static.Count == 0) { _lastWhy = "no clearance field or no static shapes"; return; }
                if (Surgeon.PhaseIndex != _phase) Flush();
                if (Surgeon.ScriptedRunFinished && !_finished)
                {
                    _finished = true;
                    Flush();
                    Debug.Log("[Surgeo] Static boundary total: particle moves " + TotalMoves + " (most " + (TotalDeepest * 1000f).ToString("0.0") + " mm" + (TotalDeepestWhat.Length > 0 ? ", " + TotalDeepestWhat : "") + "); deep readings not taken " + Doubted + "; particles put out of a shaft " + ShaftMoves + "; drawn corners put off a shaft " + SurfaceMoves + "; still deeper after all the rounds " + LeftDeep + " (most " + (LeftMost * 1000f).ToString("0.0") + " mm); " + (Search ? "squeezed and searched round " + Searched + " (a less deep place found " + SearchFound + ", the most left after a search " + (SearchLeftMost * 1000f).ToString("0.0") + " mm); " : "") + "drawn vertices bound to fixed particles only " + Unmovable + "; instrument moves held back at the soft tissue " + ToolStops + ", drawn back out of it " + ToolYields + ", to one side too " + ToolSideYields + (WayIn ? "; put out the way they came in " + WayInMoves + ", hold targets put out toward their particle " + WayInHolds : "") + " (moves looked at " + ToolChecks + ", the deepest " + (ToolDeepest * 1000f).ToString("0.0") + " mm" + (ToolDeepestWhat.Length > 0 ? ", " + ToolDeepestWhat : "") + ").");
                }
                if (!Surgeon.ScriptedRunFinished) _finished = false;
                if (!clear.GasKnown) { _lastWhy = "the gas is not known"; return; }
                long cost = FrameCost.Begin();
                if (_shapes.Count == 0) MapShapes(clear);
                if (Time.time >= _nextFind) { FindBodies(); _nextFind = Time.time + 2f; }
                if (!Region()) { _lastWhy = "no live body"; FrameCost.End("Static boundary", cost); return; }
                _lastWhy = "ran";
                long r0 = FrameCost.Begin();
                ReadShapes();
                FrameCost.End("Static boundary: shape reads", r0);
                _moving.Clear();
                foreach (Shape sh in _near) if (sh.Moved > 0f) _moving.Add(sh);
                if (GuardTools) StopTools(clear);
                Shafts();
                // A body a checked coupled step owns is not moved here (one writer per body).
                foreach (Body b in _bodies) if (b.Soft == null || !b.Soft.ExternallyStepped) Keep(b, clear);
                if (GuardTools) YieldTools();
                FrameCost.End("Static boundary", cost);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapStaticBoundary LateUpdate", fcStart); }
        }

        void OnDisable() => Flush();

        /// <summary>Logs what the rule did in the step that ended.</summary>
        void Flush()
        {
            if (_phase >= 0 && (StepMoves > 0 || _phase > 0))
                Debug.Log("[Surgeo] Static boundary step " + _phase + " '" + _phaseName + "': particles put back out of the static anatomy " + _stepParticles.Count + " (" + StepMoves + " moves, most " + (StepDeepest * 1000f).ToString("0.0") + " mm" + (StepDeepestWhat.Length > 0 ? ", " + StepDeepestWhat : "") + "); in all " + TotalMoves + " moves, most " + (TotalDeepest * 1000f).ToString("0.0") + " mm" + (TotalDeepestWhat.Length > 0 ? ", " + TotalDeepestWhat : "") + "; deep readings not taken " + Doubted + "; shape reads skipped (unchanged) " + Skipped + "; held particles looked at in the wall " + HoldsInWall + ".");
            if (_stepByBody.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var kv in _stepByBody) sb.Append(sb.Length > 0 ? ", " : "").Append(kv.Key).Append(' ').Append(kv.Value);
                Debug.Log("[Surgeo] Static boundary step " + _phase + " moves by body: " + sb + ".");
            }
            _stepByBody.Clear();
            StepMoves = 0;
            StepDeepest = 0f;
            StepDeepestWhat = "";
            _stepParticles.Clear();
            if (Surgeon != null) { _phase = Surgeon.PhaseIndex; _phaseName = Surgeon.Phase; }
        }

        void MapShapes(ScopeClearance clear)
        {
            for (int i = 0; i < clear.Static.Count; i++)
            {
                MeshFilter f = clear.Static[i];
                if (f == null) continue;
                _shapes.Add(new Shape { Filter = f, Slot = _shapes.Count, Lining = i == 0 });
            }
            int n = _shapes.Count;
            _best = new float[n];
            _depth = new float[n];
            _normal = new Vector3[n];
            _seen = new int[n];
            _tri = new int[n];
        }

        void FindBodies()
        {
            foreach (SoftBodyObject s in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                bool have = false;
                foreach (Body b in _bodies) if (b.Soft == s) { have = true; break; }
                if (have || s.GetComponent<MeshFilter>() == null || s.GetComponent<Renderer>() == null) continue;
                _bodies.Add(new Body { Soft = s, Index = _bodies.Count, Layered = s.GetComponent<LayeredTissueRenderer>(), Solid = s.GetComponent<SolidTissueRenderer>(), Filter = s.GetComponent<MeshFilter>() });
            }
        }

        bool Live(Body b) => b.Soft != null && b.Soft.isActiveAndEnabled && b.Soft.State != null && !Surgeon.Leaving.Contains(b.Soft);

        /// <summary>The bodies' bounds, 2 cm round; false when there is no live body.</summary>
        bool Region()
        {
            bool any = false;
            foreach (Body b in _bodies)
            {
                if (!Live(b)) continue;
                Bounds w = b.Soft.WorldBounds;
                if (!any) { _region = w; any = true; }
                else _region.Encapsulate(w);
            }
            if (any) _region.Expand(2f * 0.02f);
            return any;
        }

        /// <summary>
        /// Reads the shapes near the bodies as drawn now: their world vertices, how far the most moved one went since
        /// the last frame, the triangles near the bodies (again when the bodies left the region they were found for),
        /// and those triangles in cells (each in every cell its bounds, Reach round, overlap) when the shape moved.
        /// </summary>
        void ReadShapes()
        {
            _readSerial++;
            _near.Clear();
            foreach (Shape s in _shapes)
            {
                MeshFilter f = s.Filter;
                s.InRegion = false;
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                Renderer r = f.GetComponent<Renderer>();
                if (r != null && !r.bounds.Intersects(_region)) continue;
                Mesh m = f.sharedMesh;
                if (m == null || !m.isReadable) continue;
                if (!s.Known) Know(s, m);
                if (!s.Use) continue;
                s.InRegion = true;
                _near.Add(s);
                // Not read again while the mesh, its write count and its transform are as they were (reading every shape
                // near the bodies every pass, about 1000 in steps 10 to 12, was much of the boundary's seconds a frame,
                // run j22v); read again every SkipReads passes all the same.
                Matrix4x4 lw = f.transform.localToWorldMatrix;
                int ver = MeshBlend.VersionOf(m);
                if (SkipReads > 0 && s.Count >= 0 && m == s.ReadMesh && ver == s.ReadVersion && lw == s.ReadMatrix && s.ReadsSkipped < SkipReads && !s.FirstRead && !s.CellsDirty && s.HasRegion
                    && s.RegionBox.Contains(_region.min) && s.RegionBox.Contains(_region.max))
                {
                    s.ReadsSkipped++;
                    s.Moved = 0f;
                    Skipped++;
                    continue;
                }
                s.ReadsSkipped = 0;
                s.ReadMesh = m;
                s.ReadVersion = ver;
                s.ReadMatrix = lw;
                bool topology = m != s.Mesh || m.vertexCount != s.Count;
                if (topology)
                {
                    // A pushed organ's drawn mesh is the push's copy of its own: same triangles.
                    if (s.Tris.Length == 0 || m.vertexCount != s.Count) s.Tris = m.triangles;
                    s.Mesh = m;
                    s.HasRegion = false;
                }
                m.GetVertices(s.Local);
                int n = s.Local.Count;
                if (s.World.Length != n) { s.World = new Vector3[n]; s.Old = new Vector3[n]; s.MovedV = new bool[n]; s.Count = -1; }
                Matrix4x4 w = f.transform.localToWorldMatrix;
                float moved = 0f;
                bool first = s.Count != n;
                bool anyMoved = false;
                for (int k = 0; k < n; k++)
                {
                    Vector3 p = w.MultiplyPoint3x4(s.Local[k]);
                    if (!first)
                    {
                        float d = (p - s.World[k]).sqrMagnitude;
                        if (d > 1e-14f)
                        {
                            s.MovedV[k] = true;
                            if (d > moved) moved = d;
                            if (!anyMoved) { s.MovedBox = new Bounds(p, Vector3.zero); anyMoved = true; }
                            s.MovedBox.Encapsulate(p);
                            s.MovedBox.Encapsulate(s.World[k]);
                        }
                    }
                    s.Old[k] = first ? p : s.World[k];
                    s.World[k] = p;
                }
                // The moved triangles' extent (a big lining triangle with one corner moved moves over all its area).
                if (anyMoved)
                    foreach (int t in s.Region)
                    {
                        int a = s.Tris[t], b = s.Tris[t + 1], c = s.Tris[t + 2];
                        if (a >= n || b >= n || c >= n || !(s.MovedV[a] || s.MovedV[b] || s.MovedV[c])) continue;
                        s.MovedBox.Encapsulate(s.World[a]); s.MovedBox.Encapsulate(s.World[b]); s.MovedBox.Encapsulate(s.World[c]);
                    }
                if (anyMoved) Array.Clear(s.MovedV, 0, s.MovedV.Length);
                s.Count = n;
                if (s.FirstWorld == null) { s.FirstWorld = (Vector3[])s.World.Clone(); s.FirstTris = s.Tris; }
                s.Moved = first ? 0f : Mathf.Sqrt(moved);
                // A shape read for the first time (it came near the bodies): the particles near it are looked at again
                // (as if it had moved 5 mm there; every particle of every body looked at again had cost seconds a frame).
                if (first) { s.CellsDirty = true; s.FirstRead = true; }
                // Again when the bodies left the region, or the shape moved (a push of up to 6 cm brings triangles in from
                // outside it: the lining pushed over the peritoneum over Calot's triangle was not looked at there, c67).
                if (!s.HasRegion || s.Moved > 0f || !s.RegionBox.Contains(_region.min) || !s.RegionBox.Contains(_region.max))
                {
                    s.HasRegion = true;
                    s.RegionBox = _region;
                    s.RegionBox.Expand(2f * 0.03f);
                    s.Region.Clear();
                    Vector3 lo = s.RegionBox.min, hi = s.RegionBox.max;
                    for (int t = 0; t + 2 < s.Tris.Length; t += 3)
                    {
                        int a = s.Tris[t], b = s.Tris[t + 1], c = s.Tris[t + 2];
                        if (a >= n || b >= n || c >= n) continue;
                        Vector3 tl = Vector3.Min(s.World[a], Vector3.Min(s.World[b], s.World[c])), th = Vector3.Max(s.World[a], Vector3.Max(s.World[b], s.World[c]));
                        if (th.x < lo.x || tl.x > hi.x || th.y < lo.y || tl.y > hi.y || th.z < lo.z || tl.z > hi.z) continue;
                        s.Region.Add(t);
                    }
                    s.CellsDirty = true;
                }
                if (s.Moved > 0f) s.CellsDirty = true;
                if (s.CellsDirty) { Cells(s); _indexDirty = true; }
                if (s.FirstRead) { s.FirstRead = false; s.Moved = 2f * Reach; s.MovedBox = s.TriBox; }
            }
            if (_near.Count != _nearLast) { _nearLast = _near.Count; _indexDirty = true; }
            if (_indexDirty) Index();
            // Where the static anatomy moved in this read (an organ or the lining pushed, a shape read for the first time).
            List<Bounds> boxes = null;
            foreach (Shape s in _near)
            {
                if (s.Moved <= 0f) continue;
                if (boxes == null)
                {
                    MovedSerial++;
                    boxes = _movedBoxes[MovedSerial % MovedKeep];
                    if (boxes == null) _movedBoxes[MovedSerial % MovedKeep] = boxes = new List<Bounds>(8);
                    boxes.Clear();
                    if (_movedBy[MovedSerial % MovedKeep] == null) _movedBy[MovedSerial % MovedKeep] = new List<float>(8);
                    _movedBy[MovedSerial % MovedKeep].Clear();
                }
                Bounds box = s.MovedBox;
                box.Expand(2f * s.Moved);
                boxes.Add(box);
                _movedBy[MovedSerial % MovedKeep].Add(s.Moved);
            }
        }

        int _nearLast = -1;

        const int MovedKeep = 64;
        readonly List<Bounds>[] _movedBoxes = new List<Bounds>[MovedKeep];
        readonly List<float>[] _movedBy = new List<float>[MovedKeep];

        /// <summary>Counts the reads of the static shapes in which one near the bodies had moved.</summary>
        public int MovedSerial { get; private set; }

        /// <summary>
        /// True when the static anatomy moved within margin (m) of p (world) in a read after the one counted serial (the
        /// last MovedKeep such reads are kept; older ones count as moved): an answer worked out at serial may be stale.
        /// </summary>
        public bool MovedSince(int serial, Vector3 p, float margin, float tolerance = 0f)
        {
            if (serial >= MovedSerial) return false;
            if (MovedSerial - serial >= MovedKeep) return true;
            float by = 0f;
            for (int k = serial + 1; k <= MovedSerial; k++)
            {
                List<Bounds> boxes = _movedBoxes[k % MovedKeep];
                List<float> amounts = _movedBy[k % MovedKeep];
                if (boxes == null) return true;
                for (int j = 0; j < boxes.Count; j++)
                {
                    Bounds e = boxes[j];
                    e.Expand(2f * margin);
                    if (!e.Contains(p)) continue;
                    // Moves under tolerance in all (an organ eased a fraction of a millimetre a frame) leave the answer.
                    by += amounts != null && j < amounts.Count ? amounts[j] : float.MaxValue;
                    if (by > tolerance) return true;
                }
            }
            return false;
        }

        void Index()
        {
            _indexDirty = false;
            foreach (List<int> list in _shapesIn.Values) list.Clear();
            foreach (Shape sh in _near)
                foreach (var kv in sh.Cells)
                {
                    if (kv.Value.Count == 0) continue;
                    if (!_shapesIn.TryGetValue(kv.Key, out List<int> list)) _shapesIn[kv.Key] = list = new List<int>(4);
                    list.Add(sh.Slot);
                }
        }

        /// <summary>Once per shape: the lining is used as it is; an organ only when its mesh is closed (its outward side by its signed volume).</summary>
        void Know(Shape s, Mesh m)
        {
            s.Known = true;
            if (s.Lining) { s.Use = true; return; }
            Vector3[] v = m.vertices;
            int[] t = m.triangles;
            Matrix4x4 tw = s.Filter.transform.localToWorldMatrix;
            var wv = new Vector3[v.Length];
            for (int i = 0; i < v.Length; i++) wv[i] = tw.MultiplyPoint3x4(v[i]);
            var weld = new Dictionary<Vector3Int, int>(v.Length);
            var id = new int[v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                var key = new Vector3Int(Mathf.RoundToInt(v[i].x * 1e5f), Mathf.RoundToInt(v[i].y * 1e5f), Mathf.RoundToInt(v[i].z * 1e5f));
                if (!weld.TryGetValue(key, out int k)) weld[key] = k = weld.Count;
                id[i] = k;
            }
            var edges = new Dictionary<long, int>(t.Length);
            double volume = 0.0, worldVolume = 0.0, area = 0.0;
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                volume += Vector3.Dot(v[t[k]], Vector3.Cross(v[t[k + 1]], v[t[k + 2]])) / 6.0;
                worldVolume += Vector3.Dot(wv[t[k]], Vector3.Cross(wv[t[k + 1]], wv[t[k + 2]])) / 6.0;
                area += 0.5 * Vector3.Cross(wv[t[k + 1]] - wv[t[k]], wv[t[k + 2]] - wv[t[k]]).magnitude;
                for (int e = 0; e < 3; e++)
                {
                    int p = id[t[k + e]], q = id[t[k + (e + 1) % 3]];
                    if (p == q) continue;
                    long key = p < q ? ((long)p << 32) | (uint)q : ((long)q << 32) | (uint)p;
                    edges[key] = edges.TryGetValue(key, out int used) ? used + 1 : 1;
                }
            }
            int open = 0;
            foreach (int used in edges.Values) if (used == 1) open++;
            bool closed = edges.Count > 0 && open <= 0.01f * edges.Count;
            // The transform's handedness turns the winding too.
            float det = s.Filter.transform.localToWorldMatrix.determinant;
            s.Use = closed;
            s.Sign = (volume < 0.0) != (det < 0f) ? -1f : 1f;
            if (area > 0.0) s.MaxDepth = 3f * (float)(System.Math.Abs(worldVolume) / area) + 0.002f;
            if (!closed) Debug.Log("[Surgeo] Static boundary: " + s.Filter.name + " is not closed (" + open + " of " + edges.Count + " edges used once): left to the contacts.");
            else if (s.Sign < 0f) Debug.Log("[Surgeo] Static boundary: " + s.Filter.name + "'s winding faces in: its outward side is against it.");
        }

        void Cells(Shape s)
        {
            s.CellsDirty = false;
            foreach (List<int> list in s.Cells.Values) list.Clear();
            bool any = false;
            float inv = 1f / CellSize;
            foreach (int t in s.Region)
            {
                Vector3 a = s.World[s.Tris[t]], b = s.World[s.Tris[t + 1]], c = s.World[s.Tris[t + 2]];
                Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)) - Vector3.one * Reach, hi = Vector3.Max(a, Vector3.Max(b, c)) + Vector3.one * Reach;
                if (!any) { s.TriBox = new Bounds((lo + hi) * 0.5f, hi - lo); any = true; }
                else { s.TriBox.Encapsulate(lo); s.TriBox.Encapsulate(hi); }
                int x0 = Mathf.FloorToInt(lo.x * inv), x1 = Mathf.FloorToInt(hi.x * inv);
                int y0 = Mathf.FloorToInt(lo.y * inv), y1 = Mathf.FloorToInt(hi.y * inv);
                int z0 = Mathf.FloorToInt(lo.z * inv), z1 = Mathf.FloorToInt(hi.z * inv);
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            long key = Key(x, y, z);
                            if (!s.Cells.TryGetValue(key, out List<int> list)) s.Cells[key] = list = new List<int>(16);
                            list.Add(t);
                        }
            }
            if (!any) s.TriBox = new Bounds(Vector3.zero, Vector3.zero);
        }

        /// <summary>Keeps the body's particles out of the static anatomy (see the class); draws it again when it moved one.</summary>
        void Keep(Body b, ScopeClearance clear)
        {
            if (!Live(b)) return;
            SoftBodyObject soft = b.Soft;
            SoftBodyState s = soft.State;
            int n = s.ParticleCount;
            if (b.Free.Length < n)
            {
                int old = b.Free.Length;
                Array.Resize(ref b.Free, n + n / 4);
                Array.Resize(ref b.Last, b.Free.Length);
                Array.Resize(ref b.ShapeRead, b.Free.Length);
                Array.Resize(ref b.Tissue, b.Free.Length);
                for (int i = old; i < b.Free.Length; i++) b.Free[i] = -1f;
            }
            // A cut moved rest places (and with them the depths as built), or the clearance field was made again (what it
            // says of a point decides where the lining counts and how deep an organ is looked in: a mesoappendix particle
            // held at its root stayed 15.4 mm behind the lining, looked at last when the field had put it in an organ,
            // l80): every particle is looked at again.
            if (b.Version != s.ParticleVersion || b.FieldVersion != clear.Version)
            {
                if (b.Version != int.MinValue)
                {
                    for (int i = 0; i < b.Free.Length; i++) if (b.Free[i] > 0f) b.Free[i] = 0f;
                    for (int v = 0; v < b.VFree.Length; v++) if (b.VFree[v] > 0f) b.VFree[v] = 0f;
                }
                b.Version = s.ParticleVersion;
                b.FieldVersion = clear.Version;
            }
            Vec3[] pos = s.Positions;
            float[] inv = s.InvMass;
            bool leaving = Surgeon.LeavingParticles(soft, ref _leaving);
            // One boss per held particle: a particle a hold keeps at HoldsDecideCompliance or stiffer (a grasp, a sheet's
            // pin) is left to its hold, whose target the hold guard keeps out of the anatomy. Put out here, the hold drew
            // it back in the next step: a pin of the peritoneum over Calot's triangle put out 13 to 26 mm in a frame, drawn
            // back in the step, set its free neighbours flying at up to 1.9 m/s (jump probe, run j9, step 10).
            bool decide = HoldsDecide && Mark(s, n, soft.WorldToSimScale, soft.SimToWorld, clear);
            _keepLook++;
            if (b.From.Length < n) { Array.Resize(ref b.From, n + n / 4); Array.Resize(ref b.FromLook, b.From.Length); }
            int movedHere = 0;
            bool generic = b.Layered == null && b.Solid == null && soft.Renderer != null && soft.RenderState != null && soft.RenderState.Binding != null;
            // The static anatomy, the shafts and the drawn triangles in turn, again while a turn moved something (each can
            // put back what another moved: the soft ileum pushed off the suprapubic shaft lay 6.2 and 8.5 mm behind the
            // lining after its look, l88), at most three turns.
            for (int turn = 0; turn < 3; turn++)
            {
                int movedTurn = 0;
                // Each part timed on its own (for the cost line of a long frame).
                long c0 = FrameCost.Begin();
                for (int i = 0; i < n; i++)
                {
                    if (inv != null && i < inv.Length && inv[i] <= 0f) continue;
                    if (leaving && i < _leaving.Length && _leaving[i]) continue;
                    if (decide && _held[i]) { HoldsLeft++; continue; }
                    if (KeepParticle(b, i, clear, false)) movedTurn++;
                }
                if (movedTurn > 0) soft.NotifyPositionsMoved();
                FrameCost.End("Static boundary: particles", c0);
                // What the shafts and the drawn triangles move after the static look: looked at again next turn.
                c0 = FrameCost.Begin();
                int after = KeepOffShafts(b, clear);
                FrameCost.End("Static boundary: shafts", c0);
                c0 = FrameCost.Begin();
                if (generic) movedTurn += KeepDrawn(b, clear);
                FrameCost.End("Static boundary: drawn triangles", c0);
                c0 = FrameCost.Begin();
                after += KeepSurfaceOffShafts(b, clear, generic);
                FrameCost.End("Static boundary: surface off shafts", c0);
                movedTurn += after;
                if (movedTurn > 0) soft.NotifyPositionsMoved();
                movedHere += movedTurn;
                if (after == 0) break;
            }
            if (generic)
            {
                // A plain soft body draws in its step (its renderer binds the drawn mesh to the particles): drawn again here.
                if (movedHere > 0) soft.Renderer.Apply(s);
                return;
            }
            if (movedHere == 0) return;
            if (b.Layered != null) b.Layered.Refresh();
            else if (b.Solid != null) b.Solid.Refresh();
        }

        /// <summary>
        /// One particle: looked at when it can have come deeper than it was kept out (what it and the shapes near it moved
        /// since its last look, or the clearance field now puts it in tissue where it did not then; always with now), and
        /// put back out of the shape it lies deepest in beyond its as built depth, round by round (a crease between two
        /// shapes takes more than one). True when it moved.
        /// </summary>
        bool KeepParticle(Body b, int i, ScopeClearance clear, bool now)
        {
            SoftBodyObject soft = b.Soft;
            SoftBodyState s = soft.State;
            Matrix4x4 toWorld = soft.SimToWorld, toSim = soft.WorldToSim;
            Vec3[] pos = s.Positions;
            Vector3 p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
            // MaxMove counts over the whole look at the body (its three turns moved a gall bladder particle 3.9 mm out in
            // one step, and its support drew it back: run j14v, step 5).
            Vector3 start = p;
            if (i < b.From.Length)
            {
                if (b.FromLook[i] == _keepLook) start = b.From[i];
                else { b.From[i] = p; b.FromLook[i] = _keepLook; }
            }
            // Kept off by what it moved and the shapes moved since it was last looked at (it cannot have crossed a
            // surface it was farther from than that).
            // -1: looked at for the first time (no history: any depth the organ can hold is taken).
            float step = b.Free[i] >= 0f ? (p - b.Last[i]).magnitude : -1f;
            Vector3 was = b.Free[i] >= 0f ? b.Last[i] : p;
            // The shapes' motion since the last read counts once a frame for the particle: at its first look.
            bool firstLook = i < b.ShapeRead.Length && b.ShapeRead[i] != _readSerial;
            if (i < b.ShapeRead.Length) b.ShapeRead[i] = _readSerial;
            if (b.Free[i] >= 0f)
            {
                b.Free[i] -= step + MovedNear(p);
                b.Last[i] = p;
                if (!now && b.Free[i] > 0f && clear.Where(p) != 2) return false;
            }
            b.Last[i] = p;
            Looked++;
            float free = Reach;
            Shape lastShape = null;
            Vector3 lastOut = Vector3.zero;
            bool moved = false, cleared = false;
            // The place the rounds found it least deep (a particle squeezed between two surfaces that touch goes back and
            // forth between them: it stays where it was least deep, not where the last round left it).
            Vector3 bestP = p;
            float bestOver = float.MaxValue;
            int planes = 0;
            bool behindLining = false;
            for (int round = 0; round < Rounds; round++)
            {
                if (!Deepest(b, i, p, step, clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out float nearest)) { free = Mathf.Min(free, nearest); cleared = true; break; }
                float over = depth - baseDepth;
                if (over < bestOver) { bestOver = over; bestP = p; }
                if (round < _planeN.Length) { _planeN[round] = outward; _planeD[round] = Vector3.Dot(outward, p) + over; planes = round + 1; }
                if (round == 0) { Count(b, i, over, worst, s, p, toWorld); behindLining = worst.Lining; }
                Vector3 to = p + Crease(worst, outward, lastShape, lastOut) * (over + Margin);
                // Its nearest side faces away from where it came in (against its motion relative to the shape since its last
                // look; the shape's motion counted at its first look in a frame): that is the shape's far side, and it goes
                // out the way it came in instead (out of the nearest side, a gall bladder particle went 28.9 mm out of liver
                // segment IV, which the clip applier had pushed over it 4 to 8 mm, run m7, step 12; taken at every look,
                // the way in undid the late pass's own pull, run m14; at the first look only, a later look put a particle
                // out of segment IV's far side, run m15, step 10).
                if (round == 0 && WayIn)
                {
                    Vector3 rel = p - was;
                    if (firstLook) rel -= MotionAt(worst);
                    float rl = rel.magnitude;
                    if (rl >= 0.0005f && Vector3.Dot(outward, rel) > 0.2f * rl && ExitAlong(b, i, worst, p, -rel / rl, rl + Reach, Mathf.Max(0f, step), clear, out Vector3 back))
                    {
                        to = back;
                        outward = -rel / rl;
                        WayInMoves++;
                    }
                }
                lastShape = worst;
                lastOut = outward;
                pos[i] = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(to));
                Vector3 nSim = toSim.MultiplyVector(outward);
                if (nSim.sqrMagnitude > 1e-20f && s.Velocities != null && i < s.Velocities.Length)
                {
                    nSim.Normalize();
                    Vector3 v = CoreConvert.ToVector3(s.Velocities[i]);
                    float into = Vector3.Dot(v, nSim);
                    if (into < 0f) s.Velocities[i] = CoreConvert.ToVec3(v - nSim * into);
                }
                p = to;
                b.Last[i] = p;
                moved = true;
                free = 0f;
            }
            if (!cleared)
            {
                // Squeezed between surfaces: the place that is least deep in all of them at once (the surfaces met on the
                // way taken as planes), when that is better than any the rounds found (the peritoneum over Calot's
                // triangle between the lining and liver segment IV was left 3.1 mm behind the lining, c100).
                if (planes >= 2)
                {
                    Vector3 x = bestP;
                    for (int it = 0; it < 60; it++)
                    {
                        int worstK = -1;
                        float worstV = 0f;
                        for (int k = 0; k < planes; k++) { float v = _planeD[k] - Vector3.Dot(_planeN[k], x); if (v > worstV) { worstV = v; worstK = k; } }
                        if (worstK < 0) break;
                        x += _planeN[worstK] * (worstV * (it < 20 ? 1f : 0.5f));
                    }
                    if (Deepest(b, i, x, 0f, clear, out _, out float dx, out float bx, out _, out _)) { if (dx - bx < bestOver) { bestOver = dx - bx; bestP = x; } }
                    else { bestOver = 0f; bestP = x; }
                }
                float last = Left(b, i, p, clear, bestOver);
                if (last > bestOver) { p = bestP; pos[i] = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(p)); b.Last[i] = p; }
                // Still more than SearchOver deeper: the places round it, out to 5 mm, are tried for the one least deep
                // in every shape at once (Search; the recorded run p1v left the peritoneum over Calot's triangle 4.2 mm
                // and the gall bladder 3.6 mm behind the lining, squeezed).
                float left = Mathf.Min(last, bestOver);
                if (Search && left > SearchOver && SqueezeSearch(b, i, ref p, left, clear))
                {
                    pos[i] = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(p));
                    b.Last[i] = p;
                    moved = true;
                }
            }
            // At most MaxMove from where it was in one look: a free particle of the cut peritoneum over Calot's triangle the
            // physics drew 23 mm into a pushed organ was put out the way it came in, 23 mm, every other step, and drawn
            // flickering between the two places (jump probe, run j12, step 10). Moved a little each look, it comes out
            // as fast as the physics lets it and is drawn where the two agree.
            if (moved && MaxMove > 0f)
            {
                Vector3 d = p - start;
                float l = d.magnitude;
                // Out of the wall faster (MaxMoveWall; the step caps still bound what it moves in a step and before it is
                // drawn): at 1 mm a look the cystic artery lay 3.1 to 4.2 mm behind the lining, each look asking it 3 to
                // 4 mm out (runs j34v and j35v, step 8; suspected to be this limit holding it there).
                float most = MaxMove;
                // Behind the lining by its shape too: the field is rebuilt every 0.7 s or so and does not yet know a lining a
                // shaft has just pushed over the particle (the peritoneum over Calot's triangle 6.1 to 7.1 mm behind the
                // lining the clip applier pushed, its look 1 mm, run j36v, step 12; suspected).
                // And out of a static organ the same (OrganMaxMoveWall): the gall bladder lay 3.1 to 3.5 mm in liver
                // segment V, each look asking it out by the full depth (run j39v, step 8; 2.8 to 2.9 mm in j36v to j38v).
                if (MaxMoveWall > most && l > most && (behindLining || OrganMaxMoveWall || (clear.Where(start) == 2 && clear.OrganAt(start).Length == 0))) most = MaxMoveWall;
                if (l > most)
                {
                    p = start + d * (most / l);
                    pos[i] = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(p));
                    b.Last[i] = p;
                    free = 0f;
                    Capped++;
                    if (l > CappedMost) CappedMost = l;
                }
            }
            bool tissue = clear.Where(p) == 2;
            b.Tissue[i] = tissue;
            // In tissue (as built, or put back to the surface): looked at again every frame, as the surface probe reads
            // every vertex the field puts in tissue (kept while it moved under 0.1 mm, an ileocaecal junction vertex lay
            // 14.8 mm behind the lining unlooked at, l84).
            if (tissue) free = 0f;
            b.Free[i] = free;
            return moved;
        }

        [Tooltip("A particle the rounds leave deeper than SearchOver (m) is moved to the least deep place round it, out to 5 mm, when there is one.")]
        public bool Search;
        public float SearchOver = 0.002f;
        /// <summary>Squeezed particles searched round (in all), the searches that found a less deep place, and the most (m) left after a search.</summary>
        public int Searched { get; private set; }
        public int SearchFound { get; private set; }
        public float SearchLeftMost { get; private set; }
        static readonly Vector3[] SearchDirs = MakeSearchDirs();
        static readonly float[] SearchRadii = { 0.001f, 0.002f, 0.0035f, 0.005f };

        static Vector3[] MakeSearchDirs()
        {
            var list = new List<Vector3>(26);
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (x != 0 || y != 0 || z != 0) list.Add(new Vector3(x, y, z).normalized);
            return list.ToArray();
        }

        /// <summary>
        /// A squeezed particle at p, now over deeper than as built in some shape: the place round it (26 ways, 1 to 5 mm,
        /// nearest first) that is least deep in every shape at once; true when one is less deep by 0.1 mm or more (p is
        /// set to it). Stops at the first ring that has a place within Tolerance.
        /// </summary>
        bool SqueezeSearch(Body b, int i, ref Vector3 p, float over, ScopeClearance clear)
        {
            Searched++;
            Vector3 best = p;
            float bestOver = over;
            foreach (float r in SearchRadii)
            {
                foreach (Vector3 d in SearchDirs)
                {
                    Vector3 x = p + d * r;
                    float o = Deepest(b, i, x, r, clear, out _, out float dep, out float bd, out _, out _) ? dep - bd : 0f;
                    if (o < bestOver - 1e-4f) { bestOver = o; best = x; }
                }
                if (bestOver <= Tolerance) break;
            }
            if (bestOver > SearchLeftMost) SearchLeftMost = bestOver;
            if (bestOver > over - 1e-4f) return false;
            SearchFound++;
            p = best;
            return true;
        }

        /// <summary>Keeps one body out of the static anatomy again now (a late rule after this one moved it).</summary>
        public void KeepAgain(SoftBodyObject soft)
        {
            if (soft == null || _shapes.Count == 0 || Surgeon == null || Surgeon.Director == null) return;
            ScopeClearance clear = Surgeon.Director.Clearance;
            if (clear == null || !clear.GasKnown) return;
            foreach (Body b in _bodies) if (b.Soft == soft) { Keep(b, clear); return; }
        }

        [Tooltip("A particle held at HoldsDecideCompliance or stiffer (a grasp, a pin) is left to its hold here (the hold guard keeps the hold's target out of the anatomy).")]
        public bool HoldsDecide;

        [Tooltip("A shape whose mesh, write count and transform are unchanged is not read again, at most this many passes in a row (0: read every pass).")]
        public int SkipReads = 25;
        [System.NonSerialized] public int Skipped;
        [Tooltip("A particle is moved at most this far (m) in one look (0: as far as it takes).")]
        public float MaxMove;
        [Tooltip("A particle that starts the look in the wall's tissue (the field's tissue in no organ) moves up to this (m) in one look, when more than MaxMove.")]
        public float MaxMoveWall = 0.004f;
        [Tooltip("MaxMoveWall holds for a particle in a static organ too.")]
        public bool OrganMaxMoveWall = true;
        /// <summary>Looks that moved a particle less than asked (MaxMove), and the most asked (m).</summary>
        public int Capped { get; private set; }
        public float CappedMost { get; private set; }
        public float HoldsDecideCompliance = 1e-6f;
        [Tooltip("A held particle is left to its hold only while within this (m) of the hold's target (0: always).")]
        public float HoldsDecideNear = 0.003f;
        [Tooltip("A held particle the clearance field puts in the wall's tissue (behind the lining) is not left to its hold.")]
        public bool HoldsDecideWall = true;
        /// <summary>Held particles not left to their holds because the field put them in the wall (in all).</summary>
        [System.NonSerialized] public int HoldsInWall;
        /// <summary>Looks at held particles left to their holds (in all).</summary>
        public int HoldsLeft { get; private set; }
        bool[] _held = new bool[0];
        int _keepLook;

        /// <summary>Marks the particles held at HoldsDecideCompliance or stiffer; true when any is.</summary>
        bool Mark(SoftBodyState s, int n, float worldToSim, Matrix4x4 simToWorld, ScopeClearance clear)
        {
            // Only while the particle is near its hold's target: one left far behind it is not kept by the hold, and is
            // put out here (the cystic artery lay up to 8.6 mm behind the lining, 6 to 10 mm from its links' targets and
            // never looked at, runs j25v and j26v, steps 8 and 10).
            float near = HoldsDecideNear > 0f ? HoldsDecideNear * worldToSim : float.MaxValue, near2 = near * near;
            Vec3[] pos = s.Positions;
            if (_held.Length < n) _held = new bool[n + n / 4];
            System.Array.Clear(_held, 0, n);
            bool any = false;
            var att = s.Attachments.Items;
            for (int k = 0; k < s.Attachments.Count; k++)
            {
                int q = att[k].Particle;
                if (att[k].Mode != AttachmentMode.Point || q < 0 || q >= n || att[k].Compliance > HoldsDecideCompliance) continue;
                if (near2 < float.MaxValue && (pos[q] - att[k].Target).LengthSq > near2) continue;
                // Nor one the field puts in the wall's tissue: there its hold had not kept it out (the cystic artery lay 3.3
                // to 4.8 mm behind the lining, within 3 mm of its stiff link's target or on it, left to the hold, run j29v,
                // step 8).
                if (HoldsDecideWall && clear != null)
                {
                    Vector3 w = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[q]));
                    if (clear.Where(w) == 2 && clear.OrganAt(w).Length == 0) { HoldsInWall++; continue; }
                }
                _held[q] = true;
                any = true;
            }
            return any;
        }

        [Tooltip("Where a static shape's nearest side faces away from where a particle came in (against its motion relative to the shape; the shape's motion counted once a frame), a far side: the particle goes out the way it came in, and a hold's target toward its particle, where that way leads out within that motion and Reach; else out of the nearest side, as before.")]
        public bool WayIn;
        /// <summary>Particles put out the way they came in, and hold targets put out toward their particle (in all).</summary>
        public int WayInMoves { get; private set; }
        public int WayInHolds { get; private set; }

        /// <summary>How the shape moved at the nearest triangle the last look found in it (since the last read of the shapes).</summary>
        Vector3 MotionAt(Shape sh)
        {
            int t = sh.Slot < _tri.Length ? _tri[sh.Slot] : -1;
            if (t < 0 || t + 2 >= sh.Tris.Length || sh.Old.Length != sh.World.Length) return Vector3.zero;
            int ia = sh.Tris[t], ib = sh.Tris[t + 1], ic = sh.Tris[t + 2];
            int n = sh.World.Length;
            if (ia >= n || ib >= n || ic >= n) return Vector3.zero;
            return ((sh.World[ia] - sh.Old[ia]) + (sh.World[ib] - sh.Old[ib]) + (sh.World[ic] - sh.Old[ic])) / 3f;
        }

        /// <summary>From p along u (unit), the first place in 0.5 mm steps, up to most, where p is no deeper in shape sh than as built, and Margin farther; false when none.</summary>
        bool ExitAlong(Body b, int i, Shape sh, Vector3 p, Vector3 u, float most, float step, ScopeClearance clear, out Vector3 to)
        {
            to = p;
            for (float d = 0.0005f; d <= most + 1e-6f; d += 0.0005f)
            {
                Vector3 q = p + u * d;
                if (!Deepest(b, i, q, step + d, clear, out Shape w, out _, out _, out _, out _) || w != sh) { to = q + u * Margin; return true; }
            }
            return false;
        }

        /// <summary>
        /// Where a hold may keep the particle (one boss per particle): a hold's target (world) that lies deeper in a static
        /// organ, or behind the lining, than the particle lay there as built is put out as this rule would put the particle
        /// out from there (Margin short of its as built depth) and extra farther, so the hold, the contacts and this rule ask
        /// for one place. True when the target was moved; false when it is fine, or the body is not one this rule keeps.
        /// </summary>
        public bool HoldPlace(SoftBodyObject soft, int particle, ref Vector3 target, float extra)
        {
            if (soft == null || _shapes.Count == 0 || Surgeon == null || Surgeon.Director == null) return false;
            ScopeClearance clear = Surgeon.Director.Clearance;
            if (clear == null || !clear.GasKnown) return false;
            Body b = null;
            foreach (Body x in _bodies) if (x.Soft == soft) { b = x; break; }
            if (b == null || !Live(b) || particle < 0 || particle >= soft.State.ParticleCount) return false;
            Vector3 p = target;
            // The target can lie as much deeper than its particle (which this rule keeps out) as it lies from it: looked for
            // that deep. With no depth allowed, a held place an organ was pushed over was not seen deep in it (the clip
            // applier pushed the hilum's vessels over the pouch's grasp and the bed; the grasp and the bed held their particles
            // 18 and 28 mm into them while this rule put them out, run m7, step 12).
            Vector3 at = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(soft.State.Positions[particle]));
            float step = (p - at).magnitude;
            Shape lastShape = null;
            Vector3 lastOut = Vector3.zero;
            bool moved = false;
            for (int round = 0; round < Rounds; round++)
            {
                if (!Deepest(b, particle, p, step, clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out _)) break;
                float over = depth - baseDepth;
                // Where the shape's nearest side faces away from its particle (which this rule keeps out, on the side it
                // belongs), that is the far side: toward the particle instead, to the place out of the shape nearest the
                // target on that way, and extra farther (put out of the nearest side, targets went up to 40 mm from their
                // places, run m8, step 12).
                if (round == 0 && WayIn)
                {
                    Vector3 toP = at - p;
                    float len = toP.magnitude;
                    if (len > 1e-4f && Vector3.Dot(outward, toP) < -0.2f * len && ExitAlong(b, particle, worst, p, toP / len, len + Reach, step, clear, out Vector3 q))
                    {
                        p = q + (toP / len) * extra;
                        lastShape = worst;
                        lastOut = toP / len;
                        moved = true;
                        WayInHolds++;
                        continue;
                    }
                }
                p += Crease(worst, outward, lastShape, lastOut) * (over + Margin + (round == 0 ? extra : 0f));
                lastShape = worst;
                lastOut = outward;
                moved = true;
            }
            if (moved) target = p;
            return moved;
        }

        const int Rounds = 8;
        readonly Vector3[] _planeN = new Vector3[Rounds];
        readonly float[] _planeD = new float[Rounds];
        /// <summary>Particles and drawn vertices still deeper than as built after all the rounds (in all).</summary>
        public int LeftDeep { get; private set; }
        int _leftLogged;

        /// <summary>
        /// How much deeper than as built the particle or drawn vertex (i &lt; 0) still lies after all the rounds (0 when not
        /// over); counts it and logs the first 20, with the least the rounds found (best).
        /// </summary>
        float Left(Body b, int i, Vector3 p, ScopeClearance clear, float best)
        {
            if (!Deepest(b, i, p, 0f, clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out _)) return 0f;
            float over = depth - baseDepth;
            LeftDeep++;
            if (Mathf.Min(over, best) > LeftMost) LeftMost = Mathf.Min(over, best);
            if (_leftLogged >= 20) return over;
            _leftLogged++;
            Debug.Log("[Surgeo] Static boundary: " + b.Soft.name + (i >= 0 ? " particle " + i : " drawn vertex " + (-1 - i)) + " still " + (over * 1000f).ToString("0.0") + " mm deeper than as built " + (worst.Lining ? "behind the lining" : "in " + worst.Filter.name) + " after " + Rounds + " rounds (depth " + (depth * 1000f).ToString("0.0") + " mm, as built " + (baseDepth * 1000f).ToString("0.0") + " mm, outward " + outward.ToString("F2") + "; least on the way " + (best < float.MaxValue ? (best * 1000f).ToString("0.0") + " mm" : "none") + "); step " + Surgeon.PhaseIndex + ".");
            return over;
        }

        /// <summary>The most (m) a particle or drawn vertex was left deeper than as built after all the rounds (in all).</summary>
        public float LeftMost { get; private set; }

        /// <summary>
        /// The way a particle goes out of a shape: its outward normal; where the last round put it out of another shape the
        /// opposite way (a particle between two surfaces: the hepatic artery under the lining, a shaft against the liver),
        /// along the crease between them (both normals summed), so much farther that it still comes out of this one.
        /// </summary>
        static Vector3 Crease(Shape now, Vector3 outward, Shape last, Vector3 lastOut)
        {
            if (last == null || last == now || Vector3.Dot(outward, lastOut) >= 0f) return outward;
            Vector3 sum = outward + lastOut;
            if (sum.sqrMagnitude < 1e-6f) return outward;
            sum.Normalize();
            float along = Vector3.Dot(sum, outward);
            return along > 0.2f ? sum / along : outward;
        }

        // The shafts of the instruments in the patient (their colliders: from where the working end starts back past the
        // pivot), as segments with a radius, for this frame.
        readonly List<(Vector3 a, Vector3 b, float r, Bounds box, LapInstrument inst)> _shafts = new List<(Vector3, Vector3, float, Bounds, LapInstrument)>(8);
        readonly List<SoftBodyObject> _heldBy = new List<SoftBodyObject>(4);
        readonly List<int> _nearShaft = new List<int>(256);

        void Shafts()
        {
            _shafts.Clear();
            foreach (LapInstrument inst in Surgeon.Tools)
            {
                if (inst == null || inst.Port == null || !inst.gameObject.activeInHierarchy) continue;
                Transform t = inst.transform.Find("Shaft collider");
                if (t == null || !t.TryGetComponent(out CapsuleCollider cap) || !cap.enabled) continue;
                float half = Mathf.Max(0f, 0.5f * cap.height - cap.radius);
                Vector3 c = t.TransformPoint(cap.center), ax = t.TransformDirection(Vector3.forward);
                // Shaft radius and 0.5 mm (the surface probe counts a drawn surface more than 1 mm inside the shaft).
                float r = inst.ShaftRadius + 0.0005f;
                Vector3 a = c - ax * half, e = c + ax * half;
                var box = new Bounds(a, Vector3.zero);
                box.Encapsulate(e);
                box.Expand(2f * (r + 0.001f));
                _shafts.Add((a, e, r, box, inst));
            }
            // The cannulas too (their colliders; the cannula's wall and 1 mm: the suprapubic cannula came 4 mm into the
            // soft ileum, l64).
            void Cannula(Trocar port)
            {
                if (port == null || !port.gameObject.activeInHierarchy || port.Insertion < 0.999f) return;
                Transform t = port.transform.Find("Cannula collider");
                if (t == null || !t.TryGetComponent(out CapsuleCollider cap) || !cap.enabled) return;
                float half = Mathf.Max(0f, 0.5f * cap.height - cap.radius);
                Vector3 c = t.TransformPoint(cap.center), ax = t.TransformDirection(Vector3.forward);
                float r = 0.5f * port.Diameter + 0.001f;
                Vector3 a = c - ax * half, e = c + ax * half;
                var box = new Bounds(a, Vector3.zero);
                box.Encapsulate(e);
                box.Expand(2f * (r + 0.001f));
                _shafts.Add((a, e, r, box, null));
            }
            Cannula(Surgeon.CameraPort);
            foreach (Trocar port in Surgeon.WorkingPorts) Cannula(port);
            // And the capsules the surface probe checks (the shaft up to where the working end starts, the cannula from
            // where its axis leaves the wall): the colliders stop short of the hinge, where the clip applier's shaft had the
            // cystic duct's drawn surface 2.4 mm in it (c73). The particles out of them as out of the colliders; the drawn
            // triangles too, to 0.5 mm inside their radius (the probe counts beyond 1 mm).
            _surf.Clear();
            foreach (LapInstrument inst in Surgeon.Tools)
            {
                _probeCaps.Clear();
                if (LapSurfaceProbe.ShaftCapsules(Surgeon, inst, _probeCaps, out _, out _) == 0) continue;
                foreach (LapSurfaceProbe.Capsule c in _probeCaps)
                {
                    if (c.Kind != 0 && c.Kind != 2) continue;
                    float rp = c.Kind == 0 ? c.R + 0.0005f : c.R - 0.0006f;
                    var box = new Bounds(c.A, Vector3.zero);
                    box.Encapsulate(c.B);
                    box.Expand(2f * (c.R + 0.002f));
                    _shafts.Add((c.A, c.B, rp, box, c.Kind == 0 ? inst : null));
                    _surf.Add((c.A, c.B, c.R - 0.0005f, box, c.Kind == 0 ? inst : null, c.Kind));
                }
            }
        }

        // ------------------------------------------------------------------ the instruments stop at the soft tissue

        [Tooltip("An instrument whose move this frame would take its shaft or cannula deeper into a soft body's drawn surface (more than 1 mm, the surface probe's count) is held where it was.")]
        public bool GuardTools = true;
        /// <summary>Instrument moves held back because they went into a soft body (in all).</summary>
        public int ToolStops { get; private set; }
        readonly Dictionary<LapInstrument, Pose> _toolPose = new Dictionary<LapInstrument, Pose>();
        readonly Dictionary<Body, Vector3[]> _surfWorld = new Dictionary<Body, Vector3[]>();
        int _toolStopsLogged;

        /// <summary>
        /// The instruments do not go through the soft bodies: an instrument the surgeon moved this frame so that its shaft
        /// or cannula (the capsules the surface probe checks) lies deeper in a soft body's drawn surface than 1 mm, and
        /// deeper than from where it was, is put back where it was (it stops at the tissue, as a hand feels it). Moving
        /// out, or along with what lies on it, goes on. A shaft through a body cannot be undone by moving the body: a
        /// sheet the rod goes through stays threaded however it is shoved (the hook through the cystic duct, the
        /// endoloop's pusher through the mesoappendix, c90, l91); so it is not let in.
        /// </summary>
        void StopTools(ScopeClearance clear)
        {
            _surfWorld.Clear();
            foreach (LapInstrument inst in Surgeon.Tools)
            {
                if (inst == null || !inst.gameObject.activeInHierarchy || inst.Port == null || inst.Port.Insertion < 0.999f) { if (inst != null) _toolPose.Remove(inst); continue; }
                Transform t = inst.transform;
                var now = new Pose(t.position, t.rotation);
                if (_toolPose.TryGetValue(inst, out Pose was) && ((was.position - now.position).sqrMagnitude > 1e-12f || Quaternion.Angle(was.rotation, now.rotation) > 0.01f))
                {
                    float dNow = ToolDepth(inst, out string inNow);
                    ToolChecks++;
                    if (dNow > ToolDeepest) { ToolDeepest = dNow; ToolDeepestWhat = inst.name + " in " + inNow; }
                    if (dNow > 0.001f)
                    {
                        t.SetPositionAndRotation(was.position, was.rotation);
                        float dWas = ToolDepth(inst, out _);
                        if (dNow > Mathf.Max(dWas, 0.001f) + 0.0001f)
                        {
                            ToolStops++;
                            if (_toolStopsLogged < 30)
                            {
                                _toolStopsLogged++;
                                Debug.Log("[Surgeo] Static boundary: " + inst.name + " held where it was: the move went " + (dNow * 1000f).ToString("0.0") + " mm into " + inNow + " (" + (dWas * 1000f).ToString("0.0") + " mm where it was); step " + Surgeon.PhaseIndex + ".");
                            }
                            now = was;
                        }
                        else t.SetPositionAndRotation(now.position, now.rotation);
                    }
                }
                _toolPose[inst] = now;
            }
        }

        /// <summary>
        /// After the soft bodies were kept out: an instrument whose shaft still lies in one (the tissue came onto it, or
        /// was put there out of the static anatomy with no room left: the cystic duct between the liver and the hook,
        /// c96, c98) is drawn back along its axis, up to 1 cm, to where it is out (or least in), and held there.
        /// </summary>
        void YieldTools()
        {
            _surfWorld.Clear();
            foreach (LapInstrument inst in Surgeon.Tools)
            {
                if (inst == null || !inst.gameObject.activeInHierarchy || inst.Port == null || inst.Port.Insertion < 0.999f) continue;
                Transform t = inst.transform;
                var now = new Pose(t.position, t.rotation);
                float dIn = ToolDepth(inst, out string inBody);
                if (dIn > 0.001f)
                {
                    Vector3 back = -t.forward;
                    float bestD = dIn, bestS = 0f;
                    for (float sBack = 0.001f; sBack <= 0.0101f && bestD > 0.0005f; sBack += 0.001f)
                    {
                        t.SetPositionAndRotation(now.position + back * sBack, now.rotation);
                        float d = ToolDepth(inst, out _);
                        if (d < bestD - 0.0001f) { bestD = d; bestS = sBack; }
                    }
                    t.SetPositionAndRotation(now.position + back * bestS, now.rotation);
                    // Still in (the tissue lies along the shaft): the tip to one side too, about the port's pivot, up to
                    // 1 cm, eight ways (drawn back 1 cm, the hook was left 1.6 mm in the cystic duct, run m9, step 10).
                    float side = 0f;
                    if (bestD > 0.001f)
                    {
                        Vector3 pivot = inst.Port.transform.position;
                        var drawn = new Pose(t.position, t.rotation);
                        Pose bestPose = drawn;
                        Vector3 fwd = t.forward;
                        float reach = Mathf.Max(0.05f, inst.Tip != null ? Vector3.Distance(inst.Tip.position, pivot) : 0.15f);
                        Vector3 u0 = Vector3.Cross(fwd, Mathf.Abs(fwd.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                        Vector3 u1 = Vector3.Cross(fwd, u0);
                        for (int k = 0; k < 8 && bestD > 0.0005f; k++)
                        {
                            float ang = k * Mathf.PI * 0.25f;
                            Vector3 rotAxis = Vector3.Cross(fwd, u0 * Mathf.Cos(ang) + u1 * Mathf.Sin(ang));
                            for (float mm = 0.002f; mm <= 0.0101f; mm += 0.002f)
                            {
                                t.SetPositionAndRotation(drawn.position, drawn.rotation);
                                t.RotateAround(pivot, rotAxis, Mathf.Rad2Deg * mm / reach);
                                float d = ToolDepth(inst, out _);
                                if (d < bestD - 0.0001f) { bestD = d; bestPose = new Pose(t.position, t.rotation); side = mm; }
                                if (d <= 0.0005f) break;
                            }
                        }
                        t.SetPositionAndRotation(bestPose.position, bestPose.rotation);
                        if (side > 0f) ToolSideYields++;
                    }
                    if (bestS > 0f || side > 0f)
                    {
                        ToolYields++;
                        now = new Pose(t.position, t.rotation);
                        if (_toolStopsLogged < 30)
                        {
                            _toolStopsLogged++;
                            Debug.Log("[Surgeo] Static boundary: " + inst.name + " drawn back " + (bestS * 1000f).ToString("0") + " mm" + (side > 0f ? ", its tip " + (side * 1000f).ToString("0") + " mm to one side," : "") + " out of " + inBody + " (" + (dIn * 1000f).ToString("0.0") + " mm in, now " + (bestD * 1000f).ToString("0.0") + " mm); step " + Surgeon.PhaseIndex + ".");
                        }
                    }
                }
                _toolPose[inst] = now;
            }
        }

        /// <summary>Instrument moves looked at, and the deepest a move took a shaft into a soft body before it was held (in all).</summary>
        public int ToolChecks { get; private set; }
        public float ToolDeepest { get; private set; }
        string ToolDeepestWhat = "";

        /// <summary>Instruments drawn back out of a soft body that came onto them (in all).</summary>
        public int ToolYields { get; private set; }
        /// <summary>Of those, the ones whose tip also went to one side about the port's pivot (in all).</summary>
        public int ToolSideYields { get; private set; }

        /// <summary>How deep (m) the instrument's shaft and cannula capsules (as the surface probe checks them) lie in the soft bodies' drawn surfaces now: the radius less the least distance from the axis to a drawn triangle.</summary>
        float ToolDepth(LapInstrument inst, out string what)
        {
            what = "";
            _probeCaps.Clear();
            if (LapSurfaceProbe.ShaftCapsules(Surgeon, inst, _probeCaps, out _, out _) == 0) return 0f;
            float most = 0f;
            foreach (LapSurfaceProbe.Capsule c in _probeCaps)
            {
                if (c.Kind != 0 && c.Kind != 2) continue;
                var box = new Bounds(c.A, Vector3.zero);
                box.Encapsulate(c.B);
                box.Expand(2f * c.R);
                Vector3 lo = box.min, hi = box.max;
                if (c.Kind == 0 && inst.JawA != null) Surgeon.HeldBy(inst, _heldBy); else _heldBy.Clear();
                foreach (Body b in _bodies)
                {
                    if (!Live(b) || !box.Intersects(b.Soft.WorldBounds)) continue;
                    Vector3 A = c.A, B = c.B;
                    if (_heldBy.Contains(b.Soft))
                    {
                        Vector3 ab0 = B - A;
                        float len = ab0.magnitude;
                        if (len <= 0.007f) continue;
                        B = A + ab0 * ((len - 0.006f) / len);
                    }
                    Vector3[] w = SurfWorld(b);
                    if (w == null) continue;
                    int[] tris = b.SurfTris;
                    float best = c.R * c.R;
                    for (int k = 0; k + 2 < tris.Length; k += 3)
                    {
                        int ia = tris[k], ib = tris[k + 1], ic = tris[k + 2];
                        if (ia >= w.Length || ib >= w.Length || ic >= w.Length) continue;
                        Vector3 pa = w[ia], pb = w[ib], pc = w[ic];
                        if (Mathf.Max(pa.x, Mathf.Max(pb.x, pc.x)) < lo.x || Mathf.Min(pa.x, Mathf.Min(pb.x, pc.x)) > hi.x) continue;
                        if (Mathf.Max(pa.y, Mathf.Max(pb.y, pc.y)) < lo.y || Mathf.Min(pa.y, Mathf.Min(pb.y, pc.y)) > hi.y) continue;
                        if (Mathf.Max(pa.z, Mathf.Max(pb.z, pc.z)) < lo.z || Mathf.Min(pa.z, Mathf.Min(pb.z, pc.z)) > hi.z) continue;
                        float d2 = SurfaceGeometry.SegmentTriangleDistanceSq(A, B, pa, pb, pc, out _);
                        if (d2 < best) best = d2;
                    }
                    float depth = c.R - Mathf.Sqrt(best);
                    if (depth > most) { most = depth; what = b.Soft.name; }
                }
            }
            return most;
        }

        /// <summary>The body's drawn vertices (world) for this frame's tool checks; null when it has no drawn triangles.</summary>
        Vector3[] SurfWorld(Body b)
        {
            if (_surfWorld.TryGetValue(b, out Vector3[] have)) return have;
            SoftBodyObject soft = b.Soft;
            SoftBodyState s = soft.State;
            bool generic = b.Layered == null && b.Solid == null && soft.Renderer != null && soft.RenderState != null && soft.RenderState.Binding != null;
            Vector3[] w = null;
            if (b.Filter != null && SurfaceTriangles(b, generic))
            {
                Vec3[] src = s.Positions;
                int count = s.ParticleCount;
                if (generic)
                {
                    count = Mathf.Min(soft.RenderState.Binding.Entries.Length, soft.RenderState.VertexCount);
                    if (b.Drawn.Length < count) b.Drawn = new Vec3[count];
                    RenderMeshBinder.Apply(soft.RenderState.Binding, s.Positions, s.Surface.RawTriangles, b.Drawn);
                    src = b.Drawn;
                }
                w = new Vector3[count];
                Matrix4x4 m = soft.SimToWorld;
                for (int k = 0; k < count; k++) w[k] = m.MultiplyPoint3x4(CoreConvert.ToVector3(src[k]));
            }
            _surfWorld[b] = w;
            return w;
        }

        readonly List<LapSurfaceProbe.Capsule> _probeCaps = new List<LapSurfaceProbe.Capsule>(4);
        readonly List<(Vector3 a, Vector3 b, float keep, Bounds box, LapInstrument inst, int kind)> _surf = new List<(Vector3, Vector3, float, Bounds, LapInstrument, int)>(8);

        /// <summary>
        /// The body's particles inside an instrument's shaft (after the static rule: a particle put out of the liver or
        /// the lining went through the hook's shaft, c61) are put out of it, at right angles to it; where that puts one
        /// back in the static anatomy, along the crease between the two. Returns how many moved.
        /// </summary>
        int KeepOffShafts(Body b, ScopeClearance clear)
        {
            if (_shafts.Count == 0) return 0;
            SoftBodyObject soft = b.Soft;
            SoftBodyState s = soft.State;
            Bounds body = soft.WorldBounds;
            Matrix4x4 toWorld = soft.SimToWorld, toSim = soft.WorldToSim;
            float[] inv = s.InvMass;
            bool leaving = Surgeon.LeavingParticles(soft, ref _leaving);
            int moved = 0;
            foreach (var (a0, e0, r, box, inst) in _shafts)
            {
                if (!box.Intersects(body)) continue;
                Vector3 a = a0, e = e0;
                // Tissue the jaws hold bunches at their root: the shaft is kept clear of it up to 6 mm short of where the
                // working end starts, as the surface probe checks it (jaws only: the loop's pusher holds no clevis, and
                // shortened for it the mesoappendix lay 6 mm from its end across its shaft, l72).
                if (inst != null && inst.JawA != null) Surgeon.HeldBy(inst, _heldBy);
                else _heldBy.Clear();
                if (_heldBy.Contains(soft))
                {
                    Vector3 ax = e - a;
                    float len = ax.magnitude;
                    if (len <= 0.006f) continue;
                    e = a + ax * ((len - 0.006f) / len);
                }
                _nearShaft.Clear();
                Vector3 mid = 0.5f * (a + e);
                soft.FindParticlesNear(mid, 0.5f * Vector3.Distance(a, e) + r + 0.001f, _nearShaft, false, false);
                Vector3 ab = e - a;
                float l2 = Mathf.Max(1e-12f, ab.sqrMagnitude);
                foreach (int i in _nearShaft)
                {
                    if (inv != null && i < inv.Length && inv[i] <= 0f) continue;
                    if (leaving && i < _leaving.Length && _leaving[i]) continue;
                    Vector3 p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.Positions[i]));
                    float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / l2);
                    Vector3 axisAt = a + ab * t;
                    Vector3 d = p - axisAt;
                    float dist = d.magnitude;
                    if (dist >= r) continue;
                    Vector3 radial = dist > 1e-6f ? d / dist : Vector3.Cross(ab, Vector3.up).normalized;
                    if (radial.sqrMagnitude < 0.5f) radial = Vector3.Cross(ab, Vector3.right).normalized;
                    Vector3 to = axisAt + radial * (r + Margin);
                    // Out of the shaft into the static anatomy: along the crease of the shaft and the surface instead.
                    to = OffBoth(b, i, p, to, radial, a, ab, r, clear);
                    s.Positions[i] = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(to));
                    if (i < b.Last.Length) { b.Last[i] = to; b.Free[i] = 0f; }
                    ShaftMoves++;
                    moved++;
                }
            }
            return moved;
        }

        readonly List<(Vector3 a, Vector3 b, float keep, Bounds box, LapInstrument inst, int kind)> _surfNear = new List<(Vector3, Vector3, float, Bounds, LapInstrument, int)>(4);
        Vector3[] _push = new Vector3[0];
        Vector3[] _world = new Vector3[0];
        float[] _pushNeed = new float[0];
        readonly List<int> _pushed = new List<int>(256);
        readonly List<int> _movedAll = new List<int>(256);
        bool[] _movedMark = new bool[0];
        Vector3[] _pushWay = new Vector3[0];
        readonly List<int> _meshTris = new List<int>(16384);
        /// <summary>Corners of drawn triangles moved off a shaft or a cannula (in all).</summary>
        public int SurfaceMoves { get; private set; }

        /// <summary>The body's drawn triangles: particle triplets for a body drawn at its particles, drawn vertex triplets for the generic renderer's; false when there are none.</summary>
        bool SurfaceTriangles(Body b, bool generic)
        {
            Mesh m = b.Filter != null ? b.Filter.sharedMesh : null;
            if (m == null) return false;
            int version = m.vertexCount;
            for (int sub = 0; sub < m.subMeshCount; sub++) version += 7919 * (int)m.GetIndexCount(sub);
            if (m == b.SurfMesh && version == b.SurfVersion) return b.SurfTris.Length > 0;
            b.SurfMesh = m;
            b.SurfVersion = version;
            _meshTris.Clear();
            var one = new List<int>(4096);
            for (int sub = 0; sub < m.subMeshCount; sub++) { m.GetTriangles(one, sub); _meshTris.AddRange(one); }
            if (generic) { b.SurfTris = _meshTris.ToArray(); return b.SurfTris.Length > 0; }
            var tris = new List<int>(_meshTris.Count);
            for (int t = 0; t + 2 < _meshTris.Count; t += 3)
            {
                int a = ParticleOfDrawn(b, _meshTris[t]), c = ParticleOfDrawn(b, _meshTris[t + 1]), d = ParticleOfDrawn(b, _meshTris[t + 2]);
                if (a < 0 || c < 0 || d < 0 || a == c || c == d || a == d) continue;
                tris.Add(a); tris.Add(c); tris.Add(d);
            }
            b.SurfTris = tris.ToArray();
            return b.SurfTris.Length > 0;
        }

        static int ParticleOfDrawn(Body b, int vertex) => b.Layered != null ? b.Layered.ParticleOf(vertex) : b.Solid != null ? b.Solid.ParticleOf(vertex) : -1;

        /// <summary>
        /// The body's drawn triangles out of the shafts and the cannulas the surface probe checks, to 0.5 mm inside their
        /// radius: its particles kept out of a shaft leave a triangle between them across it (the coarse soft ileum over the
        /// suprapubic grasper's shaft and in the suprapubic cannula, the mesoappendix on the suction's shaft, l75). A
        /// triangle nearer the axis than that goes off it at right angles to the axis, all its corners past that distance:
        /// on the side its nearest point is; one the axis goes through, on the one side the body is shoved to off this
        /// shaft (the side most of the body near the axis lies, toward the gas: shoved each to the side of its own middle,
        /// the triangles of one coarse tetrahedron round the shaft pulled it both ways and the ileum stayed threaded on the
        /// suprapubic grasper, l78). Each corner by the most any of its triangles needs; up to eight passes (a corner
        /// moved off the shaft pulls the next triangle across it). A particle this puts in the static anatomy goes out of
        /// it along the crease of the two ways, or round the shaft; a body the generic renderer draws has its drawn
        /// vertices looked at again. Returns how many corners moved.
        /// </summary>
        int KeepSurfaceOffShafts(Body b, ScopeClearance clear, bool generic)
        {
            if (_surf.Count == 0 || b.Filter == null) return 0;
            SoftBodyObject soft = b.Soft;
            Bounds body = soft.WorldBounds;
            body.Expand(0.008f);
            _surfNear.Clear();
            foreach (var c in _surf) if (c.box.Intersects(body)) _surfNear.Add(c);
            if (_surfNear.Count == 0) return 0;
            if (!SurfaceTriangles(b, generic)) return 0;
            SoftBodyState s = soft.State;
            Matrix4x4 toWorld = soft.SimToWorld, toSim = soft.WorldToSim;
            RenderBindingData bind = generic ? soft.RenderState.Binding : null;
            int[] raw = generic ? s.Surface.RawTriangles : null;
            int count = generic ? Mathf.Min(bind.Entries.Length, soft.RenderState.VertexCount) : s.ParticleCount;
            // Pushes are kept per particle (a generic body's drawn vertices share the particles of their tetrahedron: each
            // vertex's push added to them had moved the tetrahedron by many times what any vertex needed).
            int slots = Mathf.Max(count, s.ParticleCount);
            if (_push.Length < slots) { _push = new Vector3[slots + slots / 4]; _pushNeed = new float[_push.Length]; _movedMark = new bool[_push.Length]; _pushWay = new Vector3[_push.Length]; }
            if (generic && b.Drawn.Length < count) b.Drawn = new Vec3[count];
            bool leaving = Surgeon.LeavingParticles(soft, ref _leaving);
            int[] tris = b.SurfTris;
            int movedCorners = 0;
            _movedAll.Clear();
            _sides.Clear();
            // An open sheet (a fold, the peritoneum) a shaft goes through near its end tents over the end; a closed body
            // (a duct, a bowel) goes off it sideways (slid along the hook, the cystic duct stayed threaded on it, c90).
            if (b.Sheet == 0) { var lt = soft.GetComponent<LayeredTissueBody>(); b.Sheet = lt != null && lt.Spec != null && !lt.Spec.Shell ? 1 : -1; }
            bool sheet = b.Sheet > 0;
            for (int pass = 0; pass < 8; pass++)
            {
                if (generic) RenderMeshBinder.Apply(bind, s.Positions, raw, b.Drawn);
                Vec3[] src = generic ? b.Drawn : s.Positions;
                if (_world.Length < count) _world = new Vector3[_push.Length];
                for (int k = 0; k < count; k++) _world[k] = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(src[k]));
                _pushed.Clear();
                for (int ci = 0; ci < _surfNear.Count; ci++)
                {
                    var c = _surfNear[ci];
                    if (!SurfCapsule(c, soft, out Vector3 A, out Vector3 B)) continue;
                    Vector3 ab = B - A;
                    float l2 = ab.sqrMagnitude;
                    Vector3 dir = ab / Mathf.Sqrt(l2);
                    Vector3 lo = c.box.min, hi = c.box.max;
                    float keep2 = c.keep * c.keep;
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        int ia = tris[t], ib = tris[t + 1], ic = tris[t + 2];
                        if (ia >= count || ib >= count || ic >= count) continue;
                        Vector3 pa = _world[ia], pb = _world[ib], pc = _world[ic];
                        if (Mathf.Max(pa.x, Mathf.Max(pb.x, pc.x)) < lo.x || Mathf.Min(pa.x, Mathf.Min(pb.x, pc.x)) > hi.x) continue;
                        if (Mathf.Max(pa.y, Mathf.Max(pb.y, pc.y)) < lo.y || Mathf.Min(pa.y, Mathf.Min(pb.y, pc.y)) > hi.y) continue;
                        if (Mathf.Max(pa.z, Mathf.Max(pb.z, pc.z)) < lo.z || Mathf.Min(pa.z, Mathf.Min(pb.z, pc.z)) > hi.z) continue;
                        float d2 = SurfaceGeometry.SegmentTriangleDistanceSq(A, B, pa, pb, pc, out Vector3 near);
                        if (d2 >= keep2) continue;
                        float dist = Mathf.Sqrt(d2);
                        Vector3 axisAt = A + ab * Mathf.Clamp01(Vector3.Dot(near - A, ab) / l2);
                        Vector3 u;
                        float want = c.keep + Margin;
                        if (dist > 5e-5f) u = (near - axisAt) / dist;
                        else if (c.kind == 0 && sheet && Vector3.Dot(B - near, dir) < 0.01f)
                        {
                            // The shaft goes through it within 1 cm of where the working end starts: its corners within the
                            // shaft go off the end of the shaft along it, past the end by the radius, the others stay (a
                            // sheet a rod goes through cannot be shoved off it sideways: the endoloop's pusher stayed
                            // through the mesoappendix, l80; all its corners pushed past the end, each next triangle too
                            // and the whole sheet with them, and the hook stayed through the cystic duct, c81): it tents
                            // over the end, its sides pushed off the shaft as any triangle near it.
                            // A large triangle with no corner within the shaft still to go past the end goes past it whole
                            // (one corner already past it and two far out: the endoloop's pusher stayed through it, l86).
                            bool any = Behind(pa, A, B, dir, want) || Behind(pb, A, B, dir, want) || Behind(pc, A, B, dir, want);
                            Slide(generic, s, bind, raw, ia, pa, A, B, dir, want, any);
                            Slide(generic, s, bind, raw, ib, pb, A, B, dir, want, any);
                            Slide(generic, s, bind, raw, ic, pc, A, B, dir, want, any);
                            continue;
                        }
                        // The axis goes through it farther back: the one side this body is shoved to off this shaft.
                        else if (!_sides.TryGetValue(ci, out u)) _sides[ci] = u = ShoveSide(A, ab, dir, c.keep, count, clear, soft);
                        Corner(generic, s, bind, raw, ia, u, want - Vector3.Dot(pa - axisAt, u));
                        Corner(generic, s, bind, raw, ib, u, want - Vector3.Dot(pb - axisAt, u));
                        Corner(generic, s, bind, raw, ic, u, want - Vector3.Dot(pc - axisAt, u));
                    }
                }
                if (_pushed.Count == 0) break;
                foreach (int i in _pushed)
                {
                    Vector3 d = _push[i];
                    _pushNeed[i] = 0f;
                    _push[i] = Vector3.zero;
                    Vector3 nSim = toSim.MultiplyVector(d);
                    if (nSim.sqrMagnitude > 1e-20f) nSim.Normalize();
                    if (s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f) continue;
                    if (leaving && i < _leaving.Length && _leaving[i]) continue;
                    Shift(s, i, CoreConvert.ToVec3(toSim.MultiplyVector(d)), nSim);
                    if (i < b.Free.Length) b.Free[i] = 0f;
                    if (!_movedMark[i]) { _movedMark[i] = true; _movedAll.Add(i); _pushWay[i] = Vector3.zero; }
                    _pushWay[i] += d;
                    movedCorners++;
                }
            }
            // Out of the static anatomy again where that put a particle in it: along the crease of the way it was pushed
            // off the shaft and the surface's outward way, or round the shaft.
            foreach (int i in _movedAll)
            {
                _movedMark[i] = false;
                Vector3 p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.Positions[i]));
                Vector3 way = _pushWay[i];
                if (way.sqrMagnitude < 1e-14f) continue;
                Vector3 u = way.normalized;
                // The capsule it was pushed off: the nearest of those near.
                Vector3 A = p, ab = Vector3.zero;
                float r = 0f, bestD = float.MaxValue;
                foreach (var c in _surfNear)
                {
                    if (!SurfCapsule(c, soft, out Vector3 a0, out Vector3 b0)) continue;
                    float dd = DistanceToAxis(p, a0, b0 - a0);
                    if (dd < bestD) { bestD = dd; A = a0; ab = b0 - a0; r = c.keep; }
                }
                Vector3 to = OffBoth(b, i, p - way, p, u, A, ab, r, clear);
                if ((to - p).sqrMagnitude < 1e-14f) continue;
                s.Positions[i] = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(to));
                if (i < b.Last.Length) { b.Last[i] = to; b.Free[i] = 0f; }
            }
            SurfaceMoves += movedCorners;
            // The generic renderer's drawn vertices moved with the particles: looked at again against the static anatomy.
            if (generic && movedCorners > 0) KeepDrawn(b, clear);
            return movedCorners;
        }

        readonly Dictionary<int, Vector3> _sides = new Dictionary<int, Vector3>();

        /// <summary>The capsule as the probe checks it for this body (for a body the jaws hold, 6 mm short of the working end); false when nothing of it is left.</summary>
        bool SurfCapsule((Vector3 a, Vector3 b, float keep, Bounds box, LapInstrument inst, int kind) c, SoftBodyObject soft, out Vector3 A, out Vector3 B)
        {
            A = c.a; B = c.b;
            if (c.kind == 0 && c.inst != null && c.inst.JawA != null)
            {
                Surgeon.HeldBy(c.inst, _heldBy);
                if (_heldBy.Contains(soft))
                {
                    Vector3 ax0 = B - A;
                    float len0 = ax0.magnitude;
                    if (len0 <= 0.007f) return false;
                    B = A + ax0 * ((len0 - 0.006f) / len0);
                }
            }
            return (B - A).sqrMagnitude >= 1e-12f;
        }

        /// <summary>
        /// The side a body threaded on a shaft is shoved to: at right angles to the axis, the way most of the body near the
        /// axis lies from it (else the way its middle does), turned a quarter or a half round when the clearance field puts
        /// tissue there and gas a quarter or a half round.
        /// </summary>
        Vector3 ShoveSide(Vector3 A, Vector3 ab, Vector3 dir, float keep, int count, ScopeClearance clear, SoftBodyObject soft)
        {
            float l2 = ab.sqrMagnitude;
            Vector3 sum = Vector3.zero, at = Vector3.zero;
            int n = 0;
            float reach = keep + 0.01f;
            for (int k = 0; k < count; k++)
            {
                Vector3 p = _world[k];
                float t = Vector3.Dot(p - A, ab) / l2;
                if (t < -0.1f || t > 1.1f) continue;
                Vector3 q = A + ab * Mathf.Clamp01(t);
                Vector3 w = p - q;
                w -= dir * Vector3.Dot(w, dir);
                if (w.sqrMagnitude > reach * reach) continue;
                sum += w;
                at += q;
                n++;
            }
            Vector3 u = sum;
            Vector3 mid = n > 0 ? at / n : A + 0.5f * ab;
            if (u.sqrMagnitude < 2.5e-7f * n * n)
            {
                u = soft.WorldBounds.center - mid;
                u -= dir * Vector3.Dot(u, dir);
            }
            if (u.sqrMagnitude < 1e-12f) u = Vector3.Cross(dir, Mathf.Abs(dir.y) < 0.9f ? Vector3.up : Vector3.right);
            u.Normalize();
            Vector3 v = Vector3.Cross(dir, u);
            if (clear != null)
            {
                Vector3[] ways = { u, v, -v, -u };
                foreach (Vector3 w in ways)
                    if (clear.Where(mid + w * (keep + 0.004f)) == 0) return w;
            }
            return u;
        }

        /// <summary>A corner of a triangle the shaft goes through near its end: within the shaft (nearer its axis than want), off the end along the axis to want past it; else left.</summary>
        void Slide(bool generic, SoftBodyState s, RenderBindingData bind, int[] raw, int v, Vector3 p, Vector3 A, Vector3 B, Vector3 dir, float want, bool onlyWithin)
        {
            if (onlyWithin && !Within(p, A, dir, want)) return;
            Corner(generic, s, bind, raw, v, dir, want - Vector3.Dot(p - B, dir));
        }

        /// <summary>True when p lies within the shaft (nearer its axis line than want) and not yet want past its end B.</summary>
        static bool Behind(Vector3 p, Vector3 A, Vector3 B, Vector3 dir, float want) => Within(p, A, dir, want) && Vector3.Dot(p - B, dir) < want;

        /// <summary>True when p lies nearer the axis line (through A along dir) than want.</summary>
        static bool Within(Vector3 p, Vector3 A, Vector3 dir, float want)
        {
            Vector3 w = p - A;
            w -= dir * Vector3.Dot(w, dir);
            return w.sqrMagnitude < want * want;
        }

        /// <summary>A corner of a drawn triangle that has to go need along u: its particle (a body drawn at its particles), or the free particles its drawn vertex is bound to (by need over their weights' sum where some are fixed).</summary>
        void Corner(bool generic, SoftBodyState s, RenderBindingData bind, int[] raw, int v, Vector3 u, float need)
        {
            if (need <= 0f) return;
            if (!generic) { Push(v, u, need); return; }
            int k = Bound(bind, raw, v, _ids, _w);
            if (k == 0) return;
            float sum = 0f;
            int free = 0;
            for (int j = 0; j < k; j++)
            {
                int i = _ids[j];
                if (i < 0 || i >= s.ParticleCount || (s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f)) { _ids[j] = -1; continue; }
                free++;
                sum += _w[j];
            }
            if (free == 0) return;
            float f = free == k ? 1f : sum > 0.25f ? 1f / sum : 0f;
            if (f <= 0f) return;
            for (int j = 0; j < k; j++) if (_ids[j] >= 0) Push(_ids[j], u, need * f);
        }

        void Push(int i, Vector3 u, float need)
        {
            if (need <= _pushNeed[i]) return;
            if (_pushNeed[i] <= 0f) _pushed.Add(i);
            _pushNeed[i] = need;
            _push[i] = u * need;
        }

        /// <summary>
        /// Where a particle pushed off a shaft (to, from p, the way off it way) goes when that puts it in the static anatomy:
        /// along the crease of the two ways, so far that it is out of both; where they are opposed (the shaft presses it
        /// onto the surface, the clip applier the peritoneum onto the portal vein, c77) or the crease still leaves it in
        /// the surface, out of the surface along its normal and then along the surface round the shaft until it is out of
        /// the shaft (axis from a along ab, radius r) too. Unchanged when to is not in the static anatomy.
        /// </summary>
        Vector3 OffBoth(Body b, int i, Vector3 p, Vector3 to, Vector3 way, Vector3 a, Vector3 ab, float r, ScopeClearance clear)
        {
            if (!Deepest(b, i, to, (to - p).magnitude, clear, out _, out float depth, out float baseDepth, out Vector3 outward, out _)) return to;
            float over = depth - baseDepth;
            Vector3 sum = way + outward;
            if (sum.sqrMagnitude > 0.04f)
            {
                sum.Normalize();
                float distP = DistanceToAxis(p, a, ab);
                float need = Mathf.Max(r + Margin - distP, over + Margin);
                float along = Mathf.Max(0.2f, Mathf.Min(Vector3.Dot(sum, way), Vector3.Dot(sum, outward)));
                Vector3 c = p + sum * (need / along);
                if (!Deepest(b, i, c, (c - p).magnitude, clear, out _, out float d2, out float b2, out Vector3 o2, out _)) return c;
                to = c; over = d2 - b2; outward = o2;
            }
            // Out of the surface, then round the shaft along it.
            Vector3 q = to + outward * (over + Margin);
            return RoundShaft(q, outward, a, ab, r + Margin);
        }

        /// <summary>The point q moved along the surface (normal n) round the shaft (axis from a along ab) until it is keep from the axis; q when it already is.</summary>
        static Vector3 RoundShaft(Vector3 q, Vector3 n, Vector3 a, Vector3 ab, float keep)
        {
            float l2 = ab.sqrMagnitude;
            if (l2 < 1e-12f) return q;
            Vector3 dir = ab / Mathf.Sqrt(l2);
            Vector3 axisAt = a + ab * Mathf.Clamp01(Vector3.Dot(q - a, ab) / l2);
            Vector3 w = q - axisAt;
            w -= dir * Vector3.Dot(w, dir);
            if (w.sqrMagnitude >= keep * keep) return q;
            Vector3 t = Vector3.Cross(dir, n);
            if (t.sqrMagnitude < 1e-8f) return axisAt + (w.sqrMagnitude > 1e-12f ? w.normalized : Vector3.Cross(dir, Mathf.Abs(dir.y) < 0.9f ? Vector3.up : Vector3.right).normalized) * keep;
            t.Normalize();
            float wt = Vector3.Dot(w, t);
            if (wt < 0f) { t = -t; wt = -wt; }
            Vector3 wn = w - t * wt;
            float rest = keep * keep - wn.sqrMagnitude;
            float s = (rest > 0f ? Mathf.Sqrt(rest) : 0f) - wt;
            return s > 0f ? q + t * s : q;
        }

        static float DistanceToAxis(Vector3 p, Vector3 a, Vector3 ab)
        {
            float l2 = Mathf.Max(1e-12f, ab.sqrMagnitude);
            return Vector3.Distance(p, a + ab * Mathf.Clamp01(Vector3.Dot(p - a, ab) / l2));
        }

        /// <summary>
        /// The drawn vertices of a body the generic renderer draws (bound to the simulation's triangles or tetrahedra):
        /// each that lies deeper in the static anatomy than its rest place did is put back by moving the particles it is
        /// bound to by the same way (a translation keeps its binding's weights and offset, so the vertex goes that way
        /// exactly). Returns how many vertices it moved.
        /// </summary>
        int KeepDrawn(Body b, ScopeClearance clear)
        {
            SoftBodyObject soft = b.Soft;
            SoftBodyState s = soft.State;
            RenderMeshState rs = soft.RenderState;
            RenderBindingData bind = rs.Binding;
            int nv = Mathf.Min(bind.Entries.Length, rs.VertexCount);
            if (nv == 0) return 0;
            int[] raw = s.Surface.RawTriangles;
            if (b.Drawn.Length < nv) b.Drawn = new Vec3[nv];
            if (b.VFree.Length < nv)
            {
                int old = b.VFree.Length;
                Array.Resize(ref b.VFree, nv);
                Array.Resize(ref b.VLast, nv);
                Array.Resize(ref b.VTissue, nv);
                for (int k = old; k < nv; k++) b.VFree[k] = -1f;
            }
            // The drawn vertices' rest places (made again when the body's particles change).
            if (b.DrawnRestVersion != s.ParticleVersion || b.DrawnRest.Length < nv)
            {
                if (b.DrawnRest.Length < nv) b.DrawnRest = new Vec3[nv];
                if (s.RestPositions != null) RenderMeshBinder.Apply(bind, s.RestPositions, raw, b.DrawnRest);
                b.DrawnRestVersion = s.ParticleVersion;
            }
            RenderMeshBinder.Apply(bind, s.Positions, raw, b.Drawn);
            Matrix4x4 toWorld = soft.SimToWorld, toSim = soft.WorldToSim;
            int moved = 0;
            bool leaving = Surgeon.LeavingParticles(soft, ref _leaving);
            for (int v = 0; v < nv; v++)
            {
                // Where it is now (an earlier vertex bound to the same particles may have moved them this frame: from its
                // place before that, each of a tetrahedron's vertices had moved it again).
                Vector3 p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(Bound(bind, raw, v, _ids, _w) > 0 ? BoundAt(s, bind, raw, v) : b.Drawn[v]));
                // A vertex bound to particles on their way out in the bag goes out with them.
                if (leaving && Bound(bind, raw, v, _ids, _w) > 0 && _ids[0] < _leaving.Length && _leaving[_ids[0]]) continue;
                float step = b.VFree[v] >= 0f ? (p - b.VLast[v]).magnitude : -1f;
                if (b.VFree[v] >= 0f)
                {
                    b.VFree[v] -= step + MovedNear(p);
                    b.VLast[v] = p;
                    if (b.VFree[v] > 0f && clear.Where(p) != 2) goto shafts;
                }
                b.VLast[v] = p;
                {
                    float free = Reach;
                    Shape lastShape = null;
                    Vector3 lastOut = Vector3.zero;
                    bool cleared = false;
                    for (int round = 0; round < Rounds; round++)
                    {
                        if (!Deepest(b, -1 - v, p, step, clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out float nearest)) { free = Mathf.Min(free, nearest); cleared = true; break; }
                        float over = depth - baseDepth;
                        if (round == 0) Count(b, -1 - v, over, worst, s, p, toWorld);
                        Vector3 delta = Crease(worst, outward, lastShape, lastOut) * (over + Margin);
                        lastShape = worst;
                        lastOut = outward;
                        Vector3 nSim = toSim.MultiplyVector(outward);
                        if (nSim.sqrMagnitude > 1e-20f) nSim.Normalize();
                        if (!MoveBound(s, bind, raw, v, toSim.MultiplyVector(delta), nSim)) { cleared = true; Unmovable++; break; }
                        // Where it is bound to fixed particles it moves less than delta: where it is now, from the binding.
                        p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(BoundAt(s, bind, raw, v)));
                        b.VLast[v] = p;
                        moved++;
                        free = 0f;
                    }
                    if (!cleared) Left(b, -1 - v, p, clear, float.MaxValue);
                    bool tissue = clear.Where(p) == 2;
                    b.VTissue[v] = tissue;
                    if (tissue) free = 0f;
                    b.VFree[v] = free;
                }
                shafts:
                // Out of the instruments' shafts and the cannulas too, the same way (the soft ileum's drawn surface lay
                // across the scissors' and the suprapubic grasper's shafts, l64).
                if (_shafts.Count > 0 && OffShafts(b, v, ref p, bind, raw, s, toSim)) { moved++; b.VFree[v] = 0f; b.VLast[v] = p; }
            }
            return moved;
        }

        /// <summary>A drawn vertex of a generic renderer's body inside a shaft or a cannula: the particles it is bound to are moved so that it lies just out of it, at right angles to the axis. True when it moved.</summary>
        bool OffShafts(Body b, int v, ref Vector3 p, RenderBindingData bind, int[] raw, SoftBodyState s, Matrix4x4 toSim)
        {
            bool any = false;
            foreach (var (a0, e0, r, box, inst) in _shafts)
            {
                if (!box.Contains(p)) continue;
                Vector3 a = a0, e = e0;
                if (inst != null && inst.JawA != null) Surgeon.HeldBy(inst, _heldBy);
                else _heldBy.Clear();
                if (_heldBy.Contains(b.Soft))
                {
                    Vector3 ax = e - a;
                    float len = ax.magnitude;
                    if (len <= 0.006f) continue;
                    e = a + ax * ((len - 0.006f) / len);
                }
                Vector3 ab = e - a;
                float l2 = Mathf.Max(1e-12f, ab.sqrMagnitude);
                float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / l2);
                Vector3 axisAt = a + ab * t, d = p - axisAt;
                float dist = d.magnitude;
                if (dist >= r) continue;
                Vector3 radial = dist > 1e-6f ? d / dist : Vector3.Cross(ab, Vector3.up).normalized;
                if (radial.sqrMagnitude < 0.5f) radial = Vector3.Cross(ab, Vector3.right).normalized;
                Vector3 delta = radial * (r + Margin - dist);
                Vector3 nSim = toSim.MultiplyVector(radial);
                if (nSim.sqrMagnitude > 1e-20f) nSim.Normalize();
                if (!MoveBound(s, bind, raw, v, toSim.MultiplyVector(delta), nSim)) continue;
                p = b.Soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(BoundAt(s, bind, raw, v)));
                ShaftMoves++;
                any = true;
            }
            return any;
        }

        /// <summary>Moves a free particle by d (simulation space) and takes away its velocity into the surface (n, outward).</summary>
        static void Shift(SoftBodyState s, int i, Vec3 d, Vector3 n)
        {
            if (i < 0 || i >= s.ParticleCount) return;
            if (s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f) return;
            s.Positions[i] += d;
            if (s.Velocities == null || i >= s.Velocities.Length || n.sqrMagnitude < 0.5f) return;
            Vector3 v = CoreConvert.ToVector3(s.Velocities[i]);
            float into = Vector3.Dot(v, n);
            if (into < 0f) s.Velocities[i] = CoreConvert.ToVec3(v - n * into);
        }

        readonly int[] _ids = new int[4];
        readonly float[] _w = new float[4];
        /// <summary>Drawn vertices that could not be moved (bound to fixed particles only), in all.</summary>
        public int Unmovable { get; private set; }

        /// <summary>The particles a drawn vertex is bound to and their weights (up to 4); how many (0 when unbound).</summary>
        static int Bound(RenderBindingData bind, int[] raw, int v, int[] ids, float[] w)
        {
            if (v < 0 || v >= bind.Entries.Length) return 0;
            ref RenderBindingEntry e = ref bind.Entries[v];
            switch (e.Kind)
            {
                case BindingKind.Triangle:
                    int sl = e.Element * 3;
                    if (sl < 0 || sl + 2 >= raw.Length || raw[sl] < 0) return 0;
                    ids[0] = raw[sl]; ids[1] = raw[sl + 1]; ids[2] = raw[sl + 2];
                    w[0] = e.Weights.x; w[1] = e.Weights.y; w[2] = e.Weights.z;
                    return 3;
                case BindingKind.Tetrahedron:
                    int t = e.Element * 4;
                    if (t < 0 || t + 3 >= bind.BindingTets.Length) return 0;
                    ids[0] = bind.BindingTets[t]; ids[1] = bind.BindingTets[t + 1]; ids[2] = bind.BindingTets[t + 2]; ids[3] = bind.BindingTets[t + 3];
                    w[0] = e.Weights.x; w[1] = e.Weights.y; w[2] = e.Weights.z; w[3] = e.W4;
                    return 4;
                case BindingKind.NearestParticles:
                    if (e.Element < 0) return 0;
                    ids[0] = e.Element; ids[1] = e.Element2; ids[2] = e.Element3;
                    w[0] = e.Weights.x; w[1] = e.Weights.y; w[2] = e.Weights.z;
                    return 3;
            }
            return 0;
        }

        /// <summary>Where the drawn vertex is now (simulation space), from its binding.</summary>
        static Vec3 BoundAt(SoftBodyState s, RenderBindingData bind, int[] raw, int v)
        {
            ref RenderBindingEntry e = ref bind.Entries[v];
            Vec3[] q = s.Positions;
            switch (e.Kind)
            {
                case BindingKind.Triangle:
                    {
                        int sl = e.Element * 3;
                        Vec3 pa = q[raw[sl]], pb = q[raw[sl + 1]], pc = q[raw[sl + 2]];
                        Vec3 p = pa * e.Weights.x + pb * e.Weights.y + pc * e.Weights.z;
                        if (e.Offset != 0f)
                        {
                            Vec3 nrm = Vec3.Cross(pb - pa, pc - pa);
                            float len = nrm.Length;
                            if (len > 1e-12f) p += nrm * (e.Offset / len);
                        }
                        return p;
                    }
                case BindingKind.Tetrahedron:
                    {
                        int t = e.Element * 4;
                        int[] tt = bind.BindingTets;
                        return q[tt[t]] * e.Weights.x + q[tt[t + 1]] * e.Weights.y + q[tt[t + 2]] * e.Weights.z + q[tt[t + 3]] * e.W4;
                    }
                default:
                    return q[e.Element] * e.Weights.x + q[e.Element2] * e.Weights.y + q[e.Element3] * e.Weights.z;
            }
        }

        /// <summary>
        /// Moves a drawn vertex by d (simulation space) by moving the particles it is bound to: all of them by d when all are
        /// free (its weights sum to 1); where some are fixed (the ileocaecal junction's joined end) the free ones by d over
        /// their weights' sum, so that the vertex still goes by d (by the same way moved, it had gone only part of the way
        /// and stayed 15 mm behind the lining, l75); false when it is bound to fixed particles only.
        /// </summary>
        bool MoveBound(SoftBodyState s, RenderBindingData bind, int[] raw, int v, Vector3 d, Vector3 n)
        {
            int k = Bound(bind, raw, v, _ids, _w);
            if (k == 0) return false;
            float sum = 0f, sq = 0f;
            int free = 0;
            for (int j = 0; j < k; j++)
            {
                int i = _ids[j];
                if (i < 0 || i >= s.ParticleCount || (s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f)) { _w[j] = float.NaN; continue; }
                free++;
                sum += _w[j];
                sq += _w[j] * _w[j];
            }
            if (free == 0) return false;
            for (int j = 0; j < k; j++)
            {
                if (float.IsNaN(_w[j])) continue;
                float f;
                if (free == k) f = 1f;
                else if (sum > 0.25f) f = 1f / sum;
                else if (sq > 0.01f) f = _w[j] / sq;
                else return false;
                Shift(s, _ids[j], CoreConvert.ToVec3(d * f), n);
            }
            return true;
        }

        /// <summary>Counts a put back (the first round of a particle or a drawn vertex, i &lt; 0) and logs the deep ones.</summary>
        void Count(Body b, int i, float over, Shape worst, SoftBodyState s, Vector3 p, Matrix4x4 toWorld)
        {
            StepMoves++;
            TotalMoves++;
            SoftBodyObject soft = b.Soft;
            _stepByBody[soft.name] = _stepByBody.TryGetValue(soft.name, out int had) ? had + 1 : 1;
            _stepParticles.Add(((long)(b.Index * 2 + (i < 0 ? 1 : 0)) << 32) | (uint)(i < 0 ? -1 - i : i));
            string what = soft.name + (worst.Lining ? " behind the lining" : " in " + worst.Filter.name);
            if (over > StepDeepest) { StepDeepest = over; StepDeepestWhat = what; }
            if (over > TotalDeepest) { TotalDeepest = over; TotalDeepestWhat = what; }
            if (over > 0.002f && _logged < 40)
            {
                _logged++;
                Debug.Log("[Surgeo] Static boundary: " + what + " " + (over * 1000f).ToString("0.0") + " mm deeper than as built, " + (i >= 0 ? "particle " + i + " put back; held by " + HoldsOf(s, i, p, toWorld) : "drawn vertex " + (-1 - i) + " put back (the particles it is bound to moved with it)") + "; step " + Surgeon.PhaseIndex + ".");
            }
        }

        /// <summary>
        /// How far the static surfaces near p moved this frame: the most a vertex of a shape moved, for each shape whose
        /// moved triangles (their extent before and after) lie within that and Reach of p.
        /// </summary>
        float MovedNear(Vector3 p)
        {
            float most = 0f;
            foreach (Shape sh in _moving)
            {
                if (sh.Moved <= most) continue;
                Bounds box = sh.MovedBox;
                box.Expand(2f * (sh.Moved + Reach));
                if (box.Contains(p)) most = sh.Moved;
            }
            return most;
        }

        float MovedNear(Shape sh, Vector3 p)
        {
            if (sh.Moved <= 0f) return 0f;
            Bounds box = sh.MovedBox;
            box.Expand(2f * (sh.Moved + Reach));
            return box.Contains(p) ? sh.Moved : 0f;
        }

        /// <summary>
        /// The shape the particle lies deepest in beyond its as built depth (more than Tolerance): false when none. The
        /// nearest triangles of each shape near it (within Reach always; deeper when the clearance field puts it in that
        /// shape's tissue or the shape or the particle moved more than Reach this frame). nearest: how near the nearest
        /// triangle of any shape is (Reach when none within it), zero on an interior side where distance is not clearance.
        /// </summary>
        bool Deepest(Body b, int i, Vector3 p, float step, ScopeClearance clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out float nearest)
        {
            worst = null; depth = 0f; baseDepth = 0f; outward = Vector3.zero; nearest = Reach;
            // A particle looked at for the first time (a new one from a cut, or every one when the rule begins) has no
            // history to bound its depth by: looked for as deep as the organ can hold a point (new particles of the cut
            // mesoappendix born inside the ileum stayed there, l64).
            bool first = step < 0f;
            if (first) step = 0f;
            _look++;
            long key = Key(Mathf.FloorToInt(p.x / CellSize), Mathf.FloorToInt(p.y / CellSize), Mathf.FloorToInt(p.z / CellSize));
            float reach2 = Reach * Reach;
            int where = -2;
            string gridOrgan = null;
            // The shapes with a triangle within Reach: those in the particle's cell (one look up for all of them).
            if (_shapesIn.TryGetValue(key, out List<int> slots))
                foreach (int slot in slots)
                {
                    Shape sh = _shapes[slot];
                    if (!sh.InRegion || !sh.Cells.TryGetValue(key, out List<int> list) || list.Count == 0) continue;
                    NearestBegin(sh);
                    NearestAdd(sh, list, p);
                    NearestEnd(sh);
                }
            // Deeper than Reach: only where the particle can be that deep: the shape near it or the particle moved more
            // than Reach less Tolerance this frame, or the clearance field puts it in that shape's tissue; looked for
            // ring by ring of cells out to that far (at most 12 mm and as deep as the shape can hold a point: out to
            // 3 cm for every particle of the cut peritoneum over Calot's triangle, one frame took 32 s, c59).
            foreach (Shape sh in _near)
            {
                if (_seen[sh.Slot] == _look && _best[sh.Slot] <= reach2) continue;
                // Where the clearance field puts the particle in this shape's tissue, as deep as the shape can hold a point
                // and 3 cm (at 12 mm the ileocaecal junction 15.9 mm behind the lining was never found, l72), even outside
                // the box of the shape's triangles near the bodies (the soft ileum 13.9 mm in the descending colon lay 26 mm
                // from the colon's nearest triangle, beyond that box, and was not looked for, l78).
                if (where == -2) { where = clear.Where(p); gridOrgan = where == 2 ? clear.OrganAt(p) : null; }
                bool inIt = where == 2 && gridOrgan != null && (sh.Lining ? gridOrgan.Length == 0 : gridOrgan == sh.Filter.name);
                if (!inIt && !sh.TriBox.Contains(p))
                {
                    Bounds box = sh.TriBox;
                    box.Expand(2f * 0.012f);
                    if (!box.Contains(p)) continue;
                }
                float far = first ? 0.012f : step + MovedNear(sh, p) + Tolerance;
                if (far <= Reach && !inIt) continue;
                float most = inIt ? Mathf.Min(0.03f, sh.MaxDepth) : Mathf.Min(0.012f, sh.MaxDepth);
                Rings(sh, p, Mathf.Min(most, Mathf.Max(far, inIt ? most : 0f) + 0.001f));
            }
            float bestOver = Tolerance;
            foreach (Shape sh in _near)
            {
                if (_seen[sh.Slot] != _look) continue;
                float d = Mathf.Sqrt(_best[sh.Slot]);
                if (d < nearest) nearest = d;
                float dep = _depth[sh.Slot];
                // Interior distance is not clearance: an under-tolerance overlap can deepen before that distance is spent.
                // Recheck interior points, including accepted as-built overlaps, rather than caching unsigned travel.
                if (dep > 0f) nearest = 0f;
                if (dep <= Tolerance) continue;
                // The lining only where the field puts the particle in the wall's tissue (as the surface probe): in
                // front of a lining triangle whose gas side is not known it may read behind.
                if (sh.Lining)
                {
                    if (where == -2) { where = clear.Where(p); gridOrgan = where == 2 ? clear.OrganAt(p) : null; }
                    if (where != 2 || gridOrgan == null || gridOrgan.Length != 0) continue;
                }
                // Deeper than the organ can hold a point (a duct 0.8 mm across read 35.7 mm deep where the clearance
                // field named it for a voxel of the liver round it, c59): not a reading.
                if (dep > sh.MaxDepth) { Doubted++; continue; }
                float bd = Base(b, i, sh);
                float over = dep - bd;
                if (over <= bestOver) continue;
                // A reading deeper than the particle and the shape near it can have gone since it was last kept out
                // (Tolerance, and how far each moved this frame) is not taken unless the clearance field puts the
                // particle in that shape's tissue too: at a thin organ's edge or where two organs' faces meet, the
                // nearest point's side is not the inside.
                if (!first && dep > Reach && over > Tolerance + step + MovedNear(sh, p) + 0.001f)
                {
                    if (where == -2) { where = clear.Where(p); gridOrgan = where == 2 ? clear.OrganAt(p) : null; }
                    bool agrees = where == 2 && gridOrgan != null && (sh.Lining ? gridOrgan.Length == 0 : gridOrgan == sh.Filter.name);
                    if (!agrees) { Doubted++; continue; }
                }
                bestOver = over;
                worst = sh;
                depth = dep;
                baseDepth = bd;
                outward = _normal[sh.Slot];
            }
            return worst != null && outward.sqrMagnitude > 0.5f;
        }

        // The nearest triangle search of one shape for one point, over several lists of triangles (each triangle once).
        float _nBest;
        int _nTri;
        Vector3 _nAt, _nSum, _nP;

        void NearestBegin(Shape sh)
        {
            _query++;
            int triCount = sh.Tris.Length / 3;
            if (_stamp.Length < triCount) _stamp = new int[Mathf.Max(triCount, _stamp.Length * 2)];
            _nBest = float.MaxValue;
            _nAt = Vector3.zero;
            _nSum = Vector3.zero;
            _nTri = -1;
        }

        /// <summary>
        /// The shape's nearest triangle among these (triangle first indices) to p so far: its squared distance, the
        /// nearest point and the outward way there (the normals of the triangles that tie for nearest, at an edge or a
        /// corner, summed).
        /// </summary>
        void NearestAdd(Shape sh, List<int> tris, Vector3 p)
        {
            int n = sh.Count;
            foreach (int t in tris)
            {
                if (_stamp[t / 3] == _query) continue;
                _stamp[t / 3] = _query;
                int ia = sh.Tris[t], ib = sh.Tris[t + 1], ic = sh.Tris[t + 2];
                if (ia >= n || ib >= n || ic >= n) continue;
                Vector3 a = sh.World[ia], b = sh.World[ib], c = sh.World[ic];
                float d2 = SurfaceGeometry.PointTriangleDistanceSq(p, a, b, c, out Vector3 near);
                // Ties: the same nearest point (an edge or a corner shared) to 1 micrometre.
                bool tie = _nBest < float.MaxValue && (near - _nAt).sqrMagnitude <= 1e-12f;
                if (!tie && d2 >= _nBest) continue;
                Vector3 nrm = Vector3.Cross(b - a, c - a);
                if (nrm.sqrMagnitude <= 1e-20f) continue;
                nrm = Unit(nrm);
                nrm *= sh.Lining ? FrontOf(sh, t, (a + b + c) / 3f, nrm) : sh.Sign;
                if (!tie) { _nBest = d2; _nAt = near; _nSum = nrm; _nP = p; _nTri = t; }
                else _nSum += nrm;
            }
        }

        /// <summary>Keeps the search's result in the shape's slot (seen this look when a triangle was found).</summary>
        void NearestEnd(Shape sh)
        {
            int slot = sh.Slot;
            if (_nBest == float.MaxValue) { _seen[slot] = -1; return; }
            _seen[slot] = _look;
            _best[slot] = _nBest;
            _tri[slot] = _nTri;
            Vector3 n = _nSum.sqrMagnitude > 1e-12f ? Unit(_nSum) : Vector3.zero;
            // Behind the nearest point by the normals of the triangles that share it summed (one triangle: its own; at
            // an edge or a corner: theirs together). Taken as the deepest of them, a point beyond a thin organ's rim
            // read as 45 mm in it (the transverse mesocolon) and was thrown that far (c55).
            _depth[slot] = n.sqrMagnitude > 0.5f ? -Vector3.Dot(_nP - _nAt, n) : 0f;
            _normal[slot] = n;
        }

        /// <summary>The shape's nearest triangle within far of p: the cells ring by ring out from p's (a triangle in ring r + 1 lies more than r cells away).</summary>
        void Rings(Shape sh, Vector3 p, float far)
        {
            NearestBegin(sh);
            int cx = Mathf.FloorToInt(p.x / CellSize), cy = Mathf.FloorToInt(p.y / CellSize), cz = Mathf.FloorToInt(p.z / CellSize);
            int most = Mathf.CeilToInt(far / CellSize) + 1;
            for (int r = 0; r <= most; r++)
            {
                for (int x = cx - r; x <= cx + r; x++)
                    for (int y = cy - r; y <= cy + r; y++)
                        for (int z = cz - r; z <= cz + r; z++)
                        {
                            if (Mathf.Max(Mathf.Abs(x - cx), Mathf.Max(Mathf.Abs(y - cy), Mathf.Abs(z - cz))) != r) continue;
                            if (sh.Cells.TryGetValue(Key(x, y, z), out List<int> list) && list.Count > 0) NearestAdd(sh, list, p);
                        }
                float reached = r * CellSize;
                if (_nBest < float.MaxValue && _nBest <= reached * reached) break;
            }
            NearestEnd(sh);
        }

        /// <summary>The lining triangle's front: the surgeon's one answer, which the surface probe reads too.</summary>
        float FrontOf(Shape sh, int tri, Vector3 centre, Vector3 normal) => Surgeon.LiningFront(tri, centre, normal);

        // ------------------------------------------------------------------ as built depth

        /// <summary>How deep (m) the particle's rest place lies in the shape as built (0 outside); kept per particle and shape.</summary>
        float Base(Body b, int i, Shape sh)
        {
            // A drawn vertex (i < 0: vertex -1 - i) by its own rest place, a particle by its own; kept by the rest place
            // (0.5 mm, as the surface probe), not by the number.
            SoftBodyState s = b.Soft.State;
            Vec3 restSim;
            if (i >= 0 && s.RestPositions != null && i < s.RestPositions.Length) restSim = s.RestPositions[i];
            else if (i < 0 && -1 - i < b.DrawnRest.Length) restSim = b.DrawnRest[-1 - i];
            else return 0f;
            Vector3 rest = b.Soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(restSim));
            var key = (b.Index * 2 + (i < 0 ? 1 : 0), sh.Slot, Key(Mathf.FloorToInt(rest.x * 2000f), Mathf.FloorToInt(rest.y * 2000f), Mathf.FloorToInt(rest.z * 2000f)));
            if (_base.TryGetValue(key, out float have)) return have;
            float d = 0f;
            RefShape r = RefOf(sh);
            if (r != null) d = Mathf.Max(0f, RefDepth(r, sh, rest));
            _base[key] = d;
            return d;
        }

        /// <summary>The shape as built (as the surface probe's baseline): with the gas in, the table flat, nothing lifted, nothing pushed.</summary>
        RefShape RefOf(Shape sh)
        {
            if (sh.RefMade) return sh.Ref;
            sh.RefMade = true;
            MeshFilter f = sh.Filter;
            Mesh m = null;
            LapDirector dir = Surgeon.Director;
            if (dir != null && dir.Insufflation != null)
                foreach (MeshBlend.Entry e in dir.Insufflation.Entries)
                    if (e.Filter == f && e.To != null) { m = e.To; break; }
            if (m == null && dir != null && dir.TableTilt != null)
                foreach (MeshBlend.Entry e in dir.TableTilt.Entries)
                    if (e.Filter == f && e.From != null) { m = e.From; break; }
            if (m == null && dir != null)
                foreach (MeshBlend bl in dir.Moves)
                {
                    if (bl == null || m != null) continue;
                    foreach (MeshBlend.Entry e in bl.Entries)
                        if (e.Filter == f && e.From != null) { m = e.From; break; }
                }
            if (m == null && Surgeon.Give != null) m = Surgeon.Give.BuiltMesh(f);
            RefShape r;
            if (m == null && sh.FirstWorld != null) r = new RefShape { World = sh.FirstWorld, Tris = sh.FirstTris };
            else
            {
                if (m == null) m = f.sharedMesh;
                if (m == null || !m.isReadable) return null;
                r = new RefShape { World = m.vertices, Tris = m.triangles };
                Matrix4x4 tw = f.transform.localToWorldMatrix;
                for (int k = 0; k < r.World.Length; k++) r.World[k] = tw.MultiplyPoint3x4(r.World[k]);
            }
            for (int t = 0; t + 2 < r.Tris.Length; t += 3)
            {
                Vector3 a = r.World[r.Tris[t]], b = r.World[r.Tris[t + 1]], c = r.World[r.Tris[t + 2]];
                Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                for (int x = Mathf.FloorToInt(lo.x / RefCell); x <= Mathf.FloorToInt(hi.x / RefCell); x++)
                    for (int y = Mathf.FloorToInt(lo.y / RefCell); y <= Mathf.FloorToInt(hi.y / RefCell); y++)
                        for (int z = Mathf.FloorToInt(lo.z / RefCell); z <= Mathf.FloorToInt(hi.z / RefCell); z++)
                        {
                            long key = Key(x, y, z);
                            if (!r.Cells.TryGetValue(key, out List<int> list)) r.Cells[key] = list = new List<int>(8);
                            list.Add(t);
                        }
            }
            sh.Ref = r;
            return r;
        }

        int[] _refStamp = new int[0];

        /// <summary>How far (m) p lies behind the reference shape's nearest point (by the normals of the triangles there summed; 0 with none within 3 cm).</summary>
        float RefDepth(RefShape r, Shape sh, Vector3 p)
        {
            float best = float.MaxValue;
            Vector3 nearAt = Vector3.zero, sum = Vector3.zero;
            int cx = Mathf.FloorToInt(p.x / RefCell), cy = Mathf.FloorToInt(p.y / RefCell), cz = Mathf.FloorToInt(p.z / RefCell);
            _query++;
            int triCount = r.Tris.Length / 3;
            if (_refStamp.Length < triCount) _refStamp = new int[triCount];
            for (int ring = 0; ring <= 3; ring++)
            {
                for (int x = cx - ring; x <= cx + ring; x++)
                    for (int y = cy - ring; y <= cy + ring; y++)
                        for (int z = cz - ring; z <= cz + ring; z++)
                        {
                            if (Mathf.Max(Mathf.Abs(x - cx), Mathf.Max(Mathf.Abs(y - cy), Mathf.Abs(z - cz))) != ring) continue;
                            if (!r.Cells.TryGetValue(Key(x, y, z), out List<int> list)) continue;
                            foreach (int t in list)
                            {
                                if (_refStamp[t / 3] == _query) continue;
                                _refStamp[t / 3] = _query;
                                Vector3 a = r.World[r.Tris[t]], b = r.World[r.Tris[t + 1]], c = r.World[r.Tris[t + 2]];
                                float d2 = SurfaceGeometry.PointTriangleDistanceSq(p, a, b, c, out Vector3 near);
                                bool tie = best < float.MaxValue && Mathf.Abs(Mathf.Sqrt(d2) - Mathf.Sqrt(best)) <= 1e-6f && (near - nearAt).sqrMagnitude <= 1e-12f;
                                if (!tie && d2 >= best) continue;
                                Vector3 nrm = Vector3.Cross(b - a, c - a);
                                if (nrm.sqrMagnitude <= 1e-20f) continue;
                                nrm = Unit(nrm);
                                nrm *= sh.Lining ? FrontOf(sh, t, (a + b + c) / 3f, nrm) : sh.Sign;
                                if (!tie) { best = d2; nearAt = near; sum = nrm; }
                                else sum += nrm;
                            }
                        }
                float reached = ring * RefCell;
                if (best < float.MaxValue && best <= reached * reached) break;
            }
            if (best == float.MaxValue || sum.sqrMagnitude < 1e-12f) return 0f;
            return -Vector3.Dot(p - nearAt, Unit(sum));
        }

        // ------------------------------------------------------------------ what it makes of a point the surface probe flagged

        /// <summary>
        /// The rule's look at a drawn vertex of the body that the surface probe found deeper than as built in the organ (""
        /// the lining) after the rule had run this frame: the particle it draws (or the particles it is bound to), whether
        /// the rule had left it and why (how far it may move unlooked at, whether the field put it in tissue at its last
        /// look), the field's word now, and what a look now finds (the shape's reading and its depth as built).
        /// </summary>
        public string Explain(SoftBodyObject soft, int vertex, Vector3 p, string organ)
        {
            Body b = null;
            foreach (Body x in _bodies) if (x.Soft == soft) { b = x; break; }
            if (b == null) return "not one of its bodies";
            if (!Live(b)) return "not looked at (off, or leaving in the bag)";
            ScopeClearance clear = Surgeon.Director != null ? Surgeon.Director.Clearance : null;
            if (clear == null) return "no clearance field";
            int doubted = Doubted;
            var sb = new StringBuilder();
            int where = clear.Where(p);
            sb.Append("field ").Append(where).Append(where == 2 ? " '" + clear.OrganAt(p) + "'" : "");
            SoftBodyState s = soft.State;
            int i;
            if (b.Layered != null || b.Solid != null)
            {
                i = ParticleOfDrawn(b, vertex);
                if (i < 0 || i >= s.ParticleCount) return sb.Append("; vertex ").Append(vertex).Append(" draws no particle").ToString();
                Vector3 at = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.Positions[i]));
                sb.Append("; particle ").Append(i).Append(s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f ? " fixed" : "")
                  .Append(", ").Append((Vector3.Distance(at, p) * 1000f).ToString("0.0")).Append(" mm from the vertex")
                  .Append(i < b.Free.Length ? ", may move " + (b.Free[i] * 1000f).ToString("0.00") + " mm unlooked at, in tissue at its last look " + b.Tissue[i] + ", " + (Vector3.Distance(at, b.Last[i]) * 1000f).ToString("0.0") + " mm from where it was last kept" : ", never looked at");
                // Its holds (a held particle is left to its hold here when HoldsDecide): each target as this rule reads it
                // (the targets given back after the step: the hold guard's own place is worked out again each step).
                var att = s.Attachments.Items;
                int told = 0;
                for (int k = 0; k < s.Attachments.Count && told < 3; k++)
                {
                    if (att[k].Particle != i) continue;
                    told++;
                    Vector3 tw = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(att[k].Target));
                    sb.Append("; held by o").Append(att[k].Owner).Append(' ').Append(att[k].Mode).Append(" at ").Append(att[k].Compliance.ToString("0e0"))
                      .Append(" m/N, its target ").Append((Vector3.Distance(tw, at) * 1000f).ToString("0.0")).Append(" mm from it");
                    if (Deepest(b, i, tw, 0f, clear, out Shape tws, out float td, out float tb, out _, out _))
                        sb.Append(" and ").Append(((td - tb) * 1000f).ToString("0.0")).Append(" mm over in ").Append(tws.Lining ? "the lining" : tws.Filter.name);
                    // What the hold guard wrote for it in the last step (given back after the step).
                    if (Surgeon != null)
                        foreach (LapHoldGuard g in Surgeon.GetComponents<LapHoldGuard>())
                        {
                            if (g.LastBody != soft) continue;
                            if (g.LastWritten.TryGetValue(k, out var lw))
                            {
                                Vector3 gw = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(lw.written));
                                sb.Append(" (the guard wrote it ").Append((Vector3.Distance(gw, tw) * 1000f).ToString("0.0")).Append(" mm away, how ").Append(lw.how).Append(", ").Append((Vector3.Distance(gw, at) * 1000f).ToString("0.0")).Append(" mm from the particle");
                                if (Deepest(b, i, gw, 0f, clear, out Shape gs, out float gd, out float gb, out _, out _)) sb.Append(", ").Append(((gd - gb) * 1000f).ToString("0.0")).Append(" mm over");
                                sb.Append(')');
                            }
                            else sb.Append(" (the guard left it)");
                        }
                }
                if (HoldsDecide)
                {
                    bool left = false;
                    for (int k = 0; k < s.Attachments.Count; k++)
                        if (att[k].Particle == i && att[k].Mode == AttachmentMode.Point && att[k].Compliance <= HoldsDecideCompliance
                            && (HoldsDecideNear <= 0f || (s.Positions[i] - att[k].Target).Length <= HoldsDecideNear * soft.WorldToSimScale)
                            && !(HoldsDecideWall && clear.Where(at) == 2 && clear.OrganAt(at).Length == 0)) { left = true; break; }
                    sb.Append(left ? "; left to its hold here" : "; not left to a hold");
                }
            }
            else if (soft.RenderState != null && soft.RenderState.Binding != null)
            {
                i = -1 - vertex;
                int k = Bound(soft.RenderState.Binding, s.Surface.RawTriangles, vertex, _ids, _w);
                sb.Append("; drawn vertex ").Append(vertex).Append(" bound to");
                for (int j = 0; j < k; j++) sb.Append(' ').Append(_ids[j]).Append(s.InvMass != null && _ids[j] >= 0 && _ids[j] < s.InvMass.Length && s.InvMass[_ids[j]] <= 0f ? "(fixed)" : "").Append('x').Append(_w[j].ToString("0.00"));
                if (vertex < b.VFree.Length) sb.Append(", may move ").Append((b.VFree[vertex] * 1000f).ToString("0.00")).Append(" mm unlooked at, in tissue at its last look ").Append(b.VTissue[vertex]);
            }
            else return sb.Append("; drawn by no renderer it knows").ToString();
            // The shape the probe read, as the rule reads it now.
            Shape named = null;
            foreach (Shape sh in _shapes) if (organ.Length == 0 ? sh.Lining : sh.Filter != null && sh.Filter.name == organ) { named = sh; break; }
            bool deep = Deepest(b, i, p, 0f, clear, out Shape worst, out float depth, out float baseDepth, out _, out float nearest);
            if (named == null) sb.Append("; ").Append(organ.Length == 0 ? "the lining" : organ).Append(" is not one of its shapes");
            else
            {
                if (!named.Use) sb.Append("; ").Append(named.Filter.name).Append(" is not used (not closed)");
                if (!named.InRegion) sb.Append("; ").Append(named.Filter.name).Append(" was not near the bodies this frame");
                Rings(named, p, 0.031f);
                if (_seen[named.Slot] == _look) sb.Append("; its reading ").Append((_depth[named.Slot] * 1000f).ToString("0.0")).Append(" mm, ").Append((Mathf.Sqrt(_best[named.Slot]) * 1000f).ToString("0.0")).Append(" mm from its nearest triangle, as built ").Append((Base(b, i, named) * 1000f).ToString("0.0")).Append(" mm, deepest it can hold ").Append(named.MaxDepth > 1f ? "any" : (named.MaxDepth * 1000f).ToString("0.0") + " mm");
                else sb.Append("; no triangle of it within 31 mm");
            }
            sb.Append(deep ? "; a look now puts it back from " + (worst.Lining ? "the lining" : worst.Filter.name) + " (" + ((depth - baseDepth) * 1000f).ToString("0.0") + " mm over)" : "; a look now finds nothing over (nearest " + (nearest * 1000f).ToString("0.0") + " mm)");
            Doubted = doubted;
            return sb.ToString();
        }

        /// <summary>What the rule makes of the body's drawn surface in the capsule the surface probe checks: whether it keeps the body out of a capsule there, and how near the axis its nearest particle is.</summary>
        public string ExplainShaft(SoftBodyObject soft, LapSurfaceProbe.Capsule c, Vector3 at)
        {
            Body b = null;
            foreach (Body x in _bodies) if (x.Soft == soft) { b = x; break; }
            if (b == null) return "not one of its bodies";
            var sb = new StringBuilder();
            float bestA = float.MaxValue;
            foreach (var s in _surf) bestA = Mathf.Min(bestA, Vector3.Distance(s.a, c.A) + Vector3.Distance(s.b, c.B));
            sb.Append(bestA < 0.001f ? "keeps it out of the same capsule" : "has no such capsule (nearest ends " + (bestA * 1000f).ToString("0.0") + " mm off)");
            SoftBodyState st = soft.State;
            Vector3 ab = c.B - c.A;
            float l2 = Mathf.Max(1e-12f, ab.sqrMagnitude), least = float.MaxValue;
            int li = -1;
            for (int i = 0; i < st.ParticleCount; i++)
            {
                Vector3 p = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[i]));
                if ((p - at).sqrMagnitude > 0.01f * 0.01f) continue;
                Vector3 q = c.A + ab * Mathf.Clamp01(Vector3.Dot(p - c.A, ab) / l2);
                float d = Vector3.Distance(p, q);
                if (d < least) { least = d; li = i; }
            }
            if (li >= 0) sb.Append("; its nearest particle within 1 cm of the point (").Append(li).Append(st.InvMass != null && st.InvMass[li] <= 0f ? ", fixed" : "").Append(") lies ").Append((least * 1000f).ToString("0.0")).Append(" mm from the axis (radius ").Append((c.R * 1000f).ToString("0.0")).Append(" mm)");
            // The drawn triangles as the rule reads them now, against the probe's capsule.
            bool generic = b.Layered == null && b.Solid == null && soft.Renderer != null && soft.RenderState != null && soft.RenderState.Binding != null;
            Bounds body = soft.WorldBounds;
            body.Expand(0.008f);
            var cbox = new Bounds(c.A, Vector3.zero);
            cbox.Encapsulate(c.B);
            cbox.Expand(2f * (c.R + 0.002f));
            sb.Append(cbox.Intersects(body) ? "; the body's bounds meet it" : "; the body's bounds " + body.ToString("F3") + " miss it");
            if (!SurfaceTriangles(b, generic)) sb.Append("; no drawn triangles");
            else
            {
                Vec3[] src = st.Positions;
                if (generic) { if (b.Drawn.Length < soft.RenderState.VertexCount) b.Drawn = new Vec3[soft.RenderState.VertexCount]; RenderMeshBinder.Apply(soft.RenderState.Binding, st.Positions, st.Surface.RawTriangles, b.Drawn); src = b.Drawn; }
                float bestT = float.MaxValue;
                int bestTri = -1;
                int[] tr = b.SurfTris;
                for (int t = 0; t + 2 < tr.Length; t += 3)
                {
                    if (tr[t] >= src.Length || tr[t + 1] >= src.Length || tr[t + 2] >= src.Length) continue;
                    Vector3 pa = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(src[tr[t]])), pb = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(src[tr[t + 1]])), pc = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(src[tr[t + 2]]));
                    if ((pa - at).sqrMagnitude > 0.02f * 0.02f) continue;
                    float d2 = SurfaceGeometry.SegmentTriangleDistanceSq(c.A, c.B, pa, pb, pc, out _);
                    if (d2 < bestT) { bestT = d2; bestTri = t; }
                }
                sb.Append("; ").Append(tr.Length / 3).Append(" drawn triangles, the nearest of those within 2 cm ").Append(bestT < float.MaxValue ? (Mathf.Sqrt(bestT) * 1000f).ToString("0.0") + " mm from the axis" : "none");
                if (bestTri >= 0)
                {
                    // Its corners: how far from the axis, and which can move.
                    sb.Append(" (corners");
                    for (int k = 0; k < 3; k++)
                    {
                        int v = tr[bestTri + k];
                        Vector3 q = soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(src[v]));
                        bool fixedOne;
                        if (generic) { int nb = Bound(soft.RenderState.Binding, st.Surface.RawTriangles, v, _ids, _w); fixedOne = nb > 0; for (int j = 0; j < nb; j++) if (_ids[j] >= 0 && _ids[j] < st.ParticleCount && st.InvMass[_ids[j]] > 0f) fixedOne = false; }
                        else fixedOne = st.InvMass != null && v < st.InvMass.Length && st.InvMass[v] <= 0f;
                        bool leavingOne = !generic && Surgeon.LeavingParticles(soft, ref _leaving) && v < _leaving.Length && _leaving[v];
                        sb.Append(' ').Append(v).Append(':').Append((DistanceToAxis(q, c.A, c.B - c.A) * 1000f).ToString("0.0")).Append(fixedOne ? " fixed" : "").Append(leavingOne ? " leaving" : "");
                    }
                    sb.Append(')');
                }
            }
            sb.Append("; drawn corners moved off the shafts in all ").Append(SurfaceMoves);
            return sb.ToString();
        }

        /// <summary>What holds the particle: its attachments as owner:compliance:how far (mm) from the target ("free": none; "fixed": no mass).</summary>
        static string HoldsOf(SoftBodyState s, int particle, Vector3 at, Matrix4x4 toWorld)
        {
            var sb = new StringBuilder();
            var items = s.Attachments.Items;
            for (int k = 0; k < s.Attachments.Count; k++)
            {
                if (items[k].Particle != particle) continue;
                if (sb.Length > 0) sb.Append('|');
                sb.Append(items[k].Owner).Append(':').Append(items[k].Compliance.ToString("0e0")).Append(':').Append((Vector3.Distance(at, toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(items[k].Target))) * 1000f).ToString("0.0"));
            }
            return sb.Length > 0 ? sb.ToString() : "nothing";
        }

        static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>v at length 1 (Vector3.normalized gives zero below 1e-5: the normal of a triangle with sides under about 3 mm, so the depth in a small organ read 0, the boundary's test).</summary>
        static Vector3 Unit(Vector3 v) { float m = v.magnitude; return m > 1e-20f ? v / m : Vector3.zero; }
    }
}
