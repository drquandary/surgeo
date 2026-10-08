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
    /// it goes on into, a bed in its fossa. The contacts, beds and holds still do the work; this rule keeps what they
    /// miss from ever being drawn. Every move is counted and the deep ones logged (what held the particle there), so
    /// what goes wrong underneath stays in the open (-surgeo-lap-no-boundary to turn it off).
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
            public readonly Dictionary<int, sbyte> Front = new Dictionary<int, sbyte>();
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
        readonly Dictionary<long, float> _base = new Dictionary<long, float>();
        float _nextFind;
        int[] _stamp = new int[0];
        int _query;
        Bounds _region;

        // Per shape, the nearest triangle found for the particle being looked at.
        float[] _best = new float[0];
        float[] _depth = new float[0];
        Vector3[] _normal = new Vector3[0];
        int[] _seen = new int[0];
        int _look;
        bool[] _leaving;
        readonly List<Shape> _moving = new List<Shape>();
        // For each cell, the shapes with triangles registered in it (made again when a shape's cells were).
        readonly Dictionary<long, List<int>> _shapesIn = new Dictionary<long, List<int>>();
        bool _indexDirty = true;

        void LateUpdate()
        {
            if (Surgeon == null || Surgeon.Director == null) return;
            ScopeClearance clear = Surgeon.Director.Clearance;
            if (clear == null || clear.Static.Count == 0) return;
            if (Surgeon.PhaseIndex != _phase) Flush();
            if (Surgeon.ScriptedRunFinished && !_finished)
            {
                _finished = true;
                Flush();
                Debug.Log("[Surgeo] Static boundary total: particle moves " + TotalMoves + " (most " + (TotalDeepest * 1000f).ToString("0.0") + " mm" + (TotalDeepestWhat.Length > 0 ? ", " + TotalDeepestWhat : "") + "); deep readings not taken " + Doubted + "; particles put out of a shaft " + ShaftMoves + ".");
            }
            if (!Surgeon.ScriptedRunFinished) _finished = false;
            if (!clear.GasKnown) return;
            long cost = FrameCost.Begin();
            if (_shapes.Count == 0) MapShapes(clear);
            if (Time.time >= _nextFind) { FindBodies(); _nextFind = Time.time + 2f; }
            if (!Region()) { FrameCost.End("Static boundary", cost); return; }
            ReadShapes();
            _moving.Clear();
            foreach (Shape sh in _near) if (sh.Moved > 0f) _moving.Add(sh);
            Shafts();
            foreach (Body b in _bodies) Keep(b, clear);
            FrameCost.End("Static boundary", cost);
        }

        void OnDisable() => Flush();

        /// <summary>Logs what the rule did in the step that ended.</summary>
        void Flush()
        {
            if (_phase >= 0 && (StepMoves > 0 || _phase > 0))
                Debug.Log("[Surgeo] Static boundary step " + _phase + " '" + _phaseName + "': particles put back out of the static anatomy " + _stepParticles.Count + " (" + StepMoves + " moves, most " + (StepDeepest * 1000f).ToString("0.0") + " mm" + (StepDeepestWhat.Length > 0 ? ", " + StepDeepestWhat : "") + "); in all " + TotalMoves + " moves, most " + (TotalDeepest * 1000f).ToString("0.0") + " mm" + (TotalDeepestWhat.Length > 0 ? ", " + TotalDeepestWhat : "") + "; deep readings not taken " + Doubted + ".");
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
        }

        void FindBodies()
        {
            foreach (SoftBodyObject s in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                bool have = false;
                foreach (Body b in _bodies) if (b.Soft == s) { have = true; break; }
                if (have || s.GetComponent<MeshFilter>() == null || s.GetComponent<Renderer>() == null) continue;
                _bodies.Add(new Body { Soft = s, Index = _bodies.Count, Layered = s.GetComponent<LayeredTissueRenderer>(), Solid = s.GetComponent<SolidTissueRenderer>() });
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
        }

        int _nearLast = -1;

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
                for (int i = old; i < b.Free.Length; i++) b.Free[i] = -1f;
            }
            Matrix4x4 toWorld = soft.SimToWorld, toSim = soft.WorldToSim;
            Vec3[] pos = s.Positions;
            float[] inv = s.InvMass;
            bool leaving = Surgeon.LeavingParticles(soft, ref _leaving);
            int movedHere = 0;
            for (int i = 0; i < n; i++)
            {
                if (inv != null && i < inv.Length && inv[i] <= 0f) continue;
                if (leaving && i < _leaving.Length && _leaving[i]) continue;
                Vector3 p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
                // Kept off by what it moved and the shapes moved since it was last looked at (it cannot have crossed a
                // surface it was farther from than that).
                // -1: looked at for the first time (no history: any depth the organ can hold is taken).
                float step = b.Free[i] >= 0f ? (p - b.Last[i]).magnitude : -1f;
                if (b.Free[i] >= 0f)
                {
                    b.Free[i] -= step + MovedNear(p);
                    b.Last[i] = p;
                    if (b.Free[i] > 0f) continue;
                }
                b.Last[i] = p;
                float free = Reach;
                Shape lastShape = null;
                Vector3 lastOut = Vector3.zero;
                for (int round = 0; round < 4; round++)
                {
                    if (!Deepest(b, i, p, step, clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out float nearest)) { free = Mathf.Min(free, nearest); break; }
                    float over = depth - baseDepth;
                    if (round == 0) Count(b, i, over, worst, s, p, toWorld);
                    Vector3 to = p + Crease(worst, outward, lastShape, lastOut) * (over + Margin);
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
                    movedHere++;
                    free = 0f;
                }
                b.Free[i] = free;
            }
            movedHere += KeepOffShafts(b, clear);
            if (b.Layered == null && b.Solid == null && soft.Renderer != null && soft.RenderState != null && soft.RenderState.Binding != null)
            {
                movedHere += KeepDrawn(b, clear);
                // A plain soft body draws in its step (its renderer binds the drawn mesh to the particles): drawn again here.
                if (movedHere > 0) soft.Renderer.Apply(s);
                return;
            }
            if (movedHere == 0) return;
            if (b.Layered != null) b.Layered.Refresh();
            else if (b.Solid != null) b.Solid.Refresh();
        }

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
        }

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
                    if (Deepest(b, i, to, (to - p).magnitude, clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out _))
                    {
                        Vector3 sum = radial + outward;
                        if (sum.sqrMagnitude > 1e-6f)
                        {
                            sum.Normalize();
                            float need = Mathf.Max(r + Margin - dist, depth - baseDepth + Margin);
                            float along = Mathf.Max(0.2f, Mathf.Min(Vector3.Dot(sum, radial), Vector3.Dot(sum, outward)));
                            to = p + sum * (need / along);
                        }
                    }
                    s.Positions[i] = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(to));
                    if (i < b.Last.Length) { b.Last[i] = to; b.Free[i] = 0f; }
                    ShaftMoves++;
                    moved++;
                }
            }
            return moved;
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
            for (int v = 0; v < nv; v++)
            {
                Vector3 p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(b.Drawn[v]));
                float step = b.VFree[v] >= 0f ? (p - b.VLast[v]).magnitude : -1f;
                if (b.VFree[v] >= 0f)
                {
                    b.VFree[v] -= step + MovedNear(p);
                    b.VLast[v] = p;
                    if (b.VFree[v] > 0f) continue;
                }
                b.VLast[v] = p;
                float free = Reach;
                Shape lastShape = null;
                Vector3 lastOut = Vector3.zero;
                for (int round = 0; round < 4; round++)
                {
                    if (!Deepest(b, -1 - v, p, step, clear, out Shape worst, out float depth, out float baseDepth, out Vector3 outward, out float nearest)) { free = Mathf.Min(free, nearest); break; }
                    float over = depth - baseDepth;
                    if (round == 0) Count(b, -1 - v, over, worst, s, p, toWorld);
                    Vector3 delta = Crease(worst, outward, lastShape, lastOut) * (over + Margin);
                    lastShape = worst;
                    lastOut = outward;
                    Vec3 dSim = CoreConvert.ToVec3(toSim.MultiplyVector(delta));
                    ref RenderBindingEntry e = ref bind.Entries[v];
                    int a = -1, c1 = -1, c2 = -1, c3 = -1;
                    switch (e.Kind)
                    {
                        case BindingKind.Triangle:
                            int sl = e.Element * 3;
                            if (sl >= 0 && sl + 2 < raw.Length && raw[sl] >= 0) { a = raw[sl]; c1 = raw[sl + 1]; c2 = raw[sl + 2]; }
                            break;
                        case BindingKind.Tetrahedron:
                            int t = e.Element * 4;
                            if (t >= 0 && t + 3 < bind.BindingTets.Length) { a = bind.BindingTets[t]; c1 = bind.BindingTets[t + 1]; c2 = bind.BindingTets[t + 2]; c3 = bind.BindingTets[t + 3]; }
                            break;
                        case BindingKind.NearestParticles:
                            a = e.Element; c1 = e.Element2; c2 = e.Element3;
                            break;
                    }
                    if (a < 0) break;
                    Vector3 nSim = toSim.MultiplyVector(outward);
                    if (nSim.sqrMagnitude > 1e-20f) nSim.Normalize();
                    Shift(s, a, dSim, nSim); Shift(s, c1, dSim, nSim); Shift(s, c2, dSim, nSim); Shift(s, c3, dSim, nSim);
                    p += delta;
                    b.VLast[v] = p;
                    moved++;
                    free = 0f;
                }
                b.VFree[v] = free;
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
                Vec3 dSim = CoreConvert.ToVec3(toSim.MultiplyVector(delta));
                Vector3 nSim = toSim.MultiplyVector(radial);
                if (nSim.sqrMagnitude > 1e-20f) nSim.Normalize();
                ref RenderBindingEntry en = ref bind.Entries[v];
                int i0 = -1, i1 = -1, i2 = -1, i3 = -1;
                switch (en.Kind)
                {
                    case BindingKind.Triangle:
                        int sl = en.Element * 3;
                        if (sl >= 0 && sl + 2 < raw.Length && raw[sl] >= 0) { i0 = raw[sl]; i1 = raw[sl + 1]; i2 = raw[sl + 2]; }
                        break;
                    case BindingKind.Tetrahedron:
                        int tt = en.Element * 4;
                        if (tt >= 0 && tt + 3 < bind.BindingTets.Length) { i0 = bind.BindingTets[tt]; i1 = bind.BindingTets[tt + 1]; i2 = bind.BindingTets[tt + 2]; i3 = bind.BindingTets[tt + 3]; }
                        break;
                    case BindingKind.NearestParticles:
                        i0 = en.Element; i1 = en.Element2; i2 = en.Element3;
                        break;
                }
                if (i0 < 0) continue;
                Shift(s, i0, dSim, nSim); Shift(s, i1, dSim, nSim); Shift(s, i2, dSim, nSim); Shift(s, i3, dSim, nSim);
                p += delta;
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
        /// triangle of any shape is (Reach when none within it).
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
                if (!sh.TriBox.Contains(p))
                {
                    Bounds box = sh.TriBox;
                    box.Expand(2f * 0.012f);
                    if (!box.Contains(p)) continue;
                }
                float far = first ? 0.012f : step + MovedNear(sh, p) + Tolerance;
                // Where the clearance field puts the particle in this shape's tissue, as deep as the shape can hold a point
                // and 3 cm (at 12 mm the ileocaecal junction 15.9 mm behind the lining was never found, l72).
                if (where == -2) { where = clear.Where(p); gridOrgan = where == 2 ? clear.OrganAt(p) : null; }
                bool inIt = where == 2 && gridOrgan != null && (sh.Lining ? gridOrgan.Length == 0 : gridOrgan == sh.Filter.name);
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
        Vector3 _nAt, _nSum, _nP;

        void NearestBegin(Shape sh)
        {
            _query++;
            int triCount = sh.Tris.Length / 3;
            if (_stamp.Length < triCount) _stamp = new int[Mathf.Max(triCount, _stamp.Length * 2)];
            _nBest = float.MaxValue;
            _nAt = Vector3.zero;
            _nSum = Vector3.zero;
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
                nrm.Normalize();
                nrm *= sh.Lining ? FrontOf(sh, t, (a + b + c) / 3f, nrm) : sh.Sign;
                if (!tie) { _nBest = d2; _nAt = near; _nSum = nrm; _nP = p; }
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
            Vector3 n = _nSum.sqrMagnitude > 1e-12f ? _nSum.normalized : Vector3.zero;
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

        /// <summary>The lining triangle's front: the side the gas is on, else its winding (as the surface probe); kept per triangle.</summary>
        float FrontOf(Shape sh, int tri, Vector3 centre, Vector3 normal)
        {
            if (sh.Front.TryGetValue(tri, out sbyte known)) return known;
            ScopeClearance clear = Surgeon.Director != null ? Surgeon.Director.Clearance : null;
            int g = clear != null ? LapSurgeonBase.GasSide(clear, centre, normal) : 0;
            if (g == 0) g = 1;
            sh.Front[tri] = (sbyte)g;
            return g;
        }

        // ------------------------------------------------------------------ as built depth

        /// <summary>How deep (m) the particle's rest place lies in the shape as built (0 outside); kept per particle and shape.</summary>
        float Base(Body b, int i, Shape sh)
        {
            // A drawn vertex (i < 0: vertex -1 - i) by its own rest place, a particle by its own.
            long key = ((long)(b.Index * 2 + (i < 0 ? 1 : 0)) << 48) | ((long)sh.Slot << 32) | (uint)(i < 0 ? -1 - i : i);
            if (_base.TryGetValue(key, out float have)) return have;
            SoftBodyState s = b.Soft.State;
            float d = 0f;
            Vec3 restSim = default;
            bool known = false;
            if (i >= 0 && s.RestPositions != null && i < s.RestPositions.Length) { restSim = s.RestPositions[i]; known = true; }
            else if (i < 0 && -1 - i < b.DrawnRest.Length) { restSim = b.DrawnRest[-1 - i]; known = true; }
            if (known)
            {
                Vector3 rest = b.Soft.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(restSim));
                RefShape r = RefOf(sh);
                if (r != null) d = Mathf.Max(0f, RefDepth(r, sh, rest));
            }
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
                                nrm.Normalize();
                                nrm *= sh.Lining ? FrontOf(sh, t, (a + b + c) / 3f, nrm) : sh.Sign;
                                if (!tie) { best = d2; nearAt = near; sum = nrm; }
                                else sum += nrm;
                            }
                        }
                float reached = ring * RefCell;
                if (best < float.MaxValue && best <= reached * reached) break;
            }
            if (best == float.MaxValue || sum.sqrMagnitude < 1e-12f) return 0f;
            return -Vector3.Dot(p - nearAt, sum.normalized);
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
    }
}
