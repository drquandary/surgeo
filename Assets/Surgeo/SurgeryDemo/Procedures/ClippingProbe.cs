using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Measures clipping during the scripted appendectomy (player flag -surgeo-clip-check [folder]). Every
    /// <see cref="Interval"/> seconds of game time it counts:
    ///   * instrument surface points inside static anatomy (the parts with a collider on the OperativeField layer,
    ///     voxelised once at the start, 1.5 mm), inside the abdominal wall, the appendix and the ileum (inside a
    ///     tetrahedron of the body);
    ///   * soft body particles inside an instrument;
    ///   * soft body particles inside static anatomy that were not inside it at the first check (the anatomy as built
    ///     is taken as the reference);
    ///   * appendix particles inside the abdominal wall.
    /// The scalpel blade (it cuts) and the forceps jaws (they hold the appendix) are counted apart as expected contact.
    /// Writes clipping.csv (one row per check) to the folder and logs the largest values of every step of the
    /// procedure at the end of the run.
    /// Also reads two switches for comparisons: -surgeo-no-tool-colliders (instrument colliders off) and
    /// -surgeo-no-soft-contact (soft body surface contact off).
    /// </summary>
    public sealed class ClippingProbe : MonoBehaviour
    {
        public const string FieldLayerName = "OperativeField";
        public const string ToolLayerName = "SurgicalTool";

        public ScriptedSurgeon Surgeon;
        [Tooltip("Seconds of game time between checks.")]
        public float Interval = 0.25f;
        public float VoxelSize = 0.0015f;
        public float GridHalfSize = 0.12f;
        public float SampleSpacing = 0.0015f;
        public string OutputFolder;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (SurgeoCommandLine.Has("-surgeo-no-tool-colliders"))
            {
                int layer = LayerMask.NameToLayer(ToolLayerName), grasp = LayerMask.NameToLayer("GraspingTool");
                int off = 0;
                foreach (Collider c in FindObjectsByType<Collider>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if ((layer >= 0 && c.gameObject.layer == layer) || (grasp >= 0 && c.gameObject.layer == grasp)) { c.enabled = false; off++; }
                Debug.Log("Surgeo: instrument colliders off (-surgeo-no-tool-colliders): " + off + ".");
            }
            if (SurgeoCommandLine.Has("-surgeo-no-soft-contact"))
            {
                int off = 0;
                foreach (SoftBodySurfaceContact c in FindObjectsByType<SoftBodySurfaceContact>(FindObjectsInactive.Include, FindObjectsSortMode.None)) { c.enabled = false; off++; }
                Debug.Log("Surgeo: soft body surface contact off (-surgeo-no-soft-contact): " + off + ".");
            }
            bool check = SurgeoCommandLine.Has("-surgeo-clip-check"), sweep = SurgeoCommandLine.Has("-surgeo-sweep-out");
            if (!check && !sweep) return;
            ScriptedSurgeon surgeon = FindAnyObjectByType<ScriptedSurgeon>();
            if (surgeon == null) { Debug.LogWarning("Surgeo: -surgeo-clip-check: no scripted surgeon in the scene."); return; }
            var probe = surgeon.gameObject.AddComponent<ClippingProbe>();
            probe.Surgeon = surgeon;
            string folder = SurgeoCommandLine.RawValue("-surgeo-clip-check");
            probe.OutputFolder = string.IsNullOrEmpty(folder) || folder.StartsWith("-") ? Application.persistentDataPath : folder;
            string file = SurgeoCommandLine.RawValue("-surgeo-sweep-out");
            if (sweep) probe.SweepFile = string.IsNullOrEmpty(file) || file.StartsWith("-") ? Path.Combine(probe.OutputFolder, "OperativeSweep.bytes") : file;
        }

        // ------------------------------------------------------------------ sweep (the space the operation uses)

        [Tooltip("When set, the space the operation uses is recorded and written to this file at the end of the run (-surgeo-sweep-out file).")]
        public string SweepFile;
        [Tooltip("Particles of the soft bodies count for the sweep once this far (m) from their rest position.")]
        public float SweepMoveThreshold = 0.003f;
        private OperativeSweep _sweep;
        private Matrix4x4 _worldToCatalog;

        private void StartSweep()
        {
            if (string.IsNullOrEmpty(SweepFile) || Surgeon.Patient == null) return;
            Transform root = Surgeon.Patient;
            _worldToCatalog = root.worldToLocalMatrix;
            Vector3 centre = ((Surgeon.IncisionStart + Surgeon.IncisionEnd) * 0.5f + Surgeon.AppendixGraspPoint) * 0.5f;
            int n = Mathf.CeilToInt(2f * GridHalfSize / VoxelSize);
            _sweep = new OperativeSweep(centre - Vector3.one * GridHalfSize, VoxelSize, n, n, n);
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (_sweep == null || _sweepWritten || Surgeon == null || !Surgeon.ScriptedRunActive) return;
                RecordSweep();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ClippingProbe LateUpdate", fcStart); }
        }

        private bool _sweepWritten;

        /// <summary>Marks the voxels the instruments fill now and the particles that left their rest position.</summary>
        private void RecordSweep()
        {
            Vector3 gmin = _sweep.Origin, gmax = _sweep.Max;
            foreach (ToolPart part in _parts)
            {
                Matrix4x4 m = _worldToCatalog * part.Transform.localToWorldMatrix;
                Vector3 c = m.MultiplyPoint3x4(Vector3.zero);
                float reach = part.BoundingRadius;
                if (c.x + reach < gmin.x || c.y + reach < gmin.y || c.z + reach < gmin.z || c.x - reach > gmax.x || c.y - reach > gmax.y || c.z - reach > gmax.z) continue;
                foreach (Vector3 ls in part.LocalSamples) _sweep.Mark(m.MultiplyPoint3x4(ls));
                // The inside: every voxel centre in the part's bounds that the part holds.
                Matrix4x4 inv = m.inverse;
                Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                for (int k = 0; k < 8; k++)
                {
                    var corner = new Vector3((k & 1) != 0 ? 0.5f : -0.5f, (k & 2) != 0 ? (part.Cylinder ? 1f : 0.5f) : (part.Cylinder ? -1f : -0.5f), (k & 4) != 0 ? 0.5f : -0.5f);
                    Vector3 w = m.MultiplyPoint3x4(corner);
                    lo = Vector3.Min(lo, w); hi = Vector3.Max(hi, w);
                }
                float v = _sweep.Voxel;
                int x0 = Mathf.Max(0, Mathf.FloorToInt((lo.x - gmin.x) / v)), x1 = Mathf.Min(_sweep.Nx - 1, Mathf.FloorToInt((hi.x - gmin.x) / v));
                int y0 = Mathf.Max(0, Mathf.FloorToInt((lo.y - gmin.y) / v)), y1 = Mathf.Min(_sweep.Ny - 1, Mathf.FloorToInt((hi.y - gmin.y) / v));
                int z0 = Mathf.Max(0, Mathf.FloorToInt((lo.z - gmin.z) / v)), z1 = Mathf.Min(_sweep.Nz - 1, Mathf.FloorToInt((hi.z - gmin.z) / v));
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            Vector3 l = inv.MultiplyPoint3x4(gmin + new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * v);
                            bool inside = part.Cylinder ? l.x * l.x + l.z * l.z <= 0.25f && Mathf.Abs(l.y) <= 1f : Mathf.Abs(l.x) <= 0.5f && Mathf.Abs(l.y) <= 0.5f && Mathf.Abs(l.z) <= 0.5f;
                            if (inside) _sweep.Set(x, y, z);
                        }
            }
            float t2 = SweepMoveThreshold * SweepMoveThreshold;
            foreach (Body b in _bodies)
            {
                SoftBodyState st = b.Object != null ? b.Object.State : null;
                if (st == null || st.RestPositions == null) continue;
                Matrix4x4 simToWorld = b.Object.SimToWorld;
                Vec3[] pos = st.Positions;
                int n = Mathf.Min(st.ParticleCount, st.RestPositions.Length);
                for (int i = 0; i < n; i++)
                {
                    Vector3 w = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
                    Vector3 r = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.RestPositions[i]));
                    if ((w - r).sqrMagnitude > t2) _sweep.Mark(_worldToCatalog.MultiplyPoint3x4(w));
                }
            }
        }

        private void WriteSweep()
        {
            if (_sweep == null || _sweepWritten) return;
            _sweepWritten = true;
            try
            {
                string dir = Path.GetDirectoryName(SweepFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(SweepFile, _sweep.ToBytes());
                Debug.Log("Surgeo: operative sweep: " + _sweep.Count() + " voxels of " + (_sweep.Voxel * 1000f).ToString("0.0") + " mm written to " + SweepFile + ".");
            }
            catch (Exception e) { Debug.LogWarning("Surgeo: operative sweep not written (" + e.Message + ")."); }
        }

        // ------------------------------------------------------------------ data

        private sealed class ToolPart
        {
            public string Name;
            public Transform Root;
            public Transform Transform;
            public bool Cylinder;
            public bool Expected; // scalpel blade, forceps jaws
            public bool Blade;    // the scalpel blade (expected in the wall as well)
            public Vector3[] LocalSamples;
            public float BoundingRadius; // world, round the part centre
        }

        private sealed class Body
        {
            public string Name;
            public SoftBodyObject Object;
            public Vector3[] World = Array.Empty<Vector3>();
            public int Count;
            // Tetrahedra in a uniform grid (CSR).
            public Vector3 GridMin; public float Cell; public int Gx, Gy, Gz;
            public int[] Start = Array.Empty<int>(), Items = Array.Empty<int>();
        }

        private readonly List<ToolPart> _parts = new List<ToolPart>();
        private readonly List<Body> _bodies = new List<Body>();
        private Body _wall, _appendix;
        private readonly List<Collider> _fieldColliders = new List<Collider>();
        private short[] _grid;
        private Vector3 _gridMin;
        private int _nx, _ny, _nz;
        private float _nextCheck;
        private StreamWriter _csv;
        private int _checks;

        private sealed class PhaseMax
        {
            public string Phase;
            public readonly Dictionary<string, int> Values = new Dictionary<string, int>();
            public void Max(string key, int v) { if (!Values.TryGetValue(key, out int old) || v > old) Values[key] = v; }
        }
        private readonly List<PhaseMax> _phases = new List<PhaseMax>();
        private readonly Dictionary<string, int> _row = new Dictionary<string, int>();
        private static readonly string[] Columns =
        {
            "tool_in_static", "tool_in_wall", "tool_in_appendix", "tool_in_ileum", "tool_in_tool", "expected_tool_contact",
            "wall_in_tool", "appendix_in_tool", "ileum_in_tool",
            "appendix_in_static_new", "ileum_in_static_new", "wall_in_static_new", "appendix_in_wall", "appendix_in_attached_new", "ileum_in_mesentery_new"
        };

        // ------------------------------------------------------------------ setup

        private void Start()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            CollectTools();
            CollectBodies();
            BuildStaticGrid();
            StartSweep();
            FindAttached();
            try
            {
                Directory.CreateDirectory(OutputFolder);
                _csv = new StreamWriter(Path.Combine(OutputFolder, "clipping.csv"), false, Encoding.UTF8);
                _csv.WriteLine("time,phase," + string.Join(",", Columns) + ",worst_static_part,worst_tool_part");
            }
            catch (Exception e) { Debug.LogWarning("Surgeo: clipping probe: no csv (" + e.Message + ")."); }
            Debug.Log("Surgeo: clipping probe ready in " + clock.ElapsedMilliseconds + " ms: " + _parts.Count + " instrument parts (" + SampleCount() + " surface points), " +
                      _bodies.Count + " soft bodies, " + _fieldColliders.Count + " static parts in the operative field, grid " + _nx + " x " + _ny + " x " + _nz +
                      " at " + (VoxelSize * 1000f).ToString("0.0") + " mm (" + FilledVoxels() + " voxels inside anatomy).");
        }

        private int SampleCount() { int n = 0; foreach (ToolPart p in _parts) n += p.LocalSamples.Length; return n; }
        private int FilledVoxels() { int n = 0; if (_grid != null) foreach (short v in _grid) if (v != 0) n++; return n; }

        private void CollectTools()
        {
            Transform[] roots = { Surgeon.Scalpel, Surgeon.Forceps, Surgeon.RetractorCranial, Surgeon.RetractorCaudal, Surgeon.IleumRetractor };
            foreach (Transform root in roots)
            {
                if (root == null) continue;
                foreach (MeshFilter f in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    Mesh m = f.sharedMesh;
                    if (m == null) continue;
                    bool cyl = m.name.IndexOf("Cylinder", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool cube = m.name.IndexOf("Cube", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!cyl && !cube) continue;
                    string partName = root.name.Replace(" (scripted)", "") + "/" + f.name;
                    bool blade = root == Surgeon.Scalpel && f.name == "Blade";
                    bool expected = blade || (root == Surgeon.Forceps && f.name == "Jaw");
                    var part = new ToolPart { Name = partName, Root = root, Transform = f.transform, Cylinder = cyl, Expected = expected, Blade = blade };
                    part.LocalSamples = cyl ? CylinderSamples(f.transform.lossyScale) : CubeSamples(f.transform.lossyScale);
                    Vector3 s = f.transform.lossyScale;
                    part.BoundingRadius = cyl ? new Vector3(Mathf.Abs(s.x) * 0.5f, Mathf.Abs(s.y), Mathf.Abs(s.z) * 0.5f).magnitude : (new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z)) * 0.5f).magnitude;
                    _parts.Add(part);
                }
            }
        }

        private Vector3[] CubeSamples(Vector3 scale)
        {
            var list = new List<Vector3>();
            Vector3 size = new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));
            for (int axis = 0; axis < 3; axis++)
            {
                int u = (axis + 1) % 3, v = (axis + 2) % 3;
                int nu = Mathf.Max(2, Mathf.CeilToInt(size[u] / SampleSpacing) + 1), nv = Mathf.Max(2, Mathf.CeilToInt(size[v] / SampleSpacing) + 1);
                for (int side = -1; side <= 1; side += 2)
                    for (int i = 0; i < nu; i++)
                        for (int j = 0; j < nv; j++)
                        {
                            var p = new Vector3();
                            p[axis] = 0.5f * side;
                            p[u] = -0.5f + (float)i / (nu - 1);
                            p[v] = -0.5f + (float)j / (nv - 1);
                            list.Add(p);
                        }
            }
            return list.ToArray();
        }

        private Vector3[] CylinderSamples(Vector3 scale)
        {
            // Unity's cylinder: radius 0.5 in x and z, y from -1 to 1.
            var list = new List<Vector3>();
            float radius = 0.5f * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z)), height = 2f * Mathf.Abs(scale.y);
            int around = Mathf.Max(8, Mathf.CeilToInt(2f * Mathf.PI * radius / SampleSpacing));
            int along = Mathf.Max(2, Mathf.CeilToInt(height / SampleSpacing) + 1);
            for (int i = 0; i < along; i++)
            {
                float y = -1f + 2f * i / (along - 1);
                for (int k = 0; k < around; k++)
                {
                    float a = 2f * Mathf.PI * k / around;
                    list.Add(new Vector3(0.5f * Mathf.Cos(a), y, 0.5f * Mathf.Sin(a)));
                }
            }
            int rings = Mathf.Max(1, Mathf.CeilToInt(radius / SampleSpacing));
            for (int cap = -1; cap <= 1; cap += 2)
                for (int r = 0; r <= rings; r++)
                {
                    float rr = 0.5f * r / rings;
                    int n = Mathf.Max(1, Mathf.CeilToInt(2f * Mathf.PI * rr * 2f * radius / SampleSpacing));
                    for (int k = 0; k < n; k++)
                    {
                        float a = 2f * Mathf.PI * k / n;
                        list.Add(new Vector3(rr * Mathf.Cos(a), cap, rr * Mathf.Sin(a)));
                    }
                }
            return list.ToArray();
        }

        private void CollectBodies()
        {
            if (Surgeon.Wall != null) _wall = AddBody("wall", Surgeon.Wall.Body);
            if (Surgeon.Appendix != null) _appendix = AddBody("appendix", Surgeon.Appendix.Body);
            if (Surgeon.Ileum != null) foreach (SoftBodyObject b in Surgeon.Ileum) AddBody("ileum", b);
        }

        private Body AddBody(string name, SoftBodyObject o)
        {
            if (o == null) return null;
            var b = new Body { Name = name, Object = o };
            _bodies.Add(b);
            return b;
        }

        /// <summary>Inside/outside of the static field parts on a voxel grid, by ray parity along world up per column.</summary>
        private void BuildStaticGrid()
        {
            int layer = LayerMask.NameToLayer(FieldLayerName);
            if (layer < 0) { Debug.LogWarning("Surgeo: clipping probe: no " + FieldLayerName + " layer."); return; }
            foreach (Collider c in FindObjectsByType<Collider>(FindObjectsSortMode.None))
                if (c.gameObject.layer == layer && c.enabled) _fieldColliders.Add(c);
            if (_fieldColliders.Count == 0) { Debug.LogWarning("Surgeo: clipping probe: no static parts on the " + FieldLayerName + " layer."); return; }
            var index = new Dictionary<Collider, int>();
            for (int i = 0; i < _fieldColliders.Count; i++) index[_fieldColliders[i]] = i;

            Transform root = Surgeon.Patient;
            Vector3 incision = root.TransformPoint((Surgeon.IncisionStart + Surgeon.IncisionEnd) * 0.5f);
            Vector3 grasp = root.TransformPoint(Surgeon.AppendixGraspPoint);
            Vector3 centre = (incision + grasp) * 0.5f;
            _gridMin = centre - Vector3.one * GridHalfSize;
            _nx = _ny = _nz = Mathf.CeilToInt(2f * GridHalfSize / VoxelSize);
            _grid = new short[_nx * _ny * _nz];
            int mask = 1 << layer;
            bool backfaces = Physics.queriesHitBackfaces;
            Physics.queriesHitBackfaces = true;
            var hits = new List<(int col, float y)>(64);
            var perCollider = new Dictionary<int, List<float>>();
            float length = _ny * VoxelSize + 0.002f;
            for (int ix = 0; ix < _nx; ix++)
                for (int iz = 0; iz < _nz; iz++)
                {
                    Vector3 origin = new Vector3(_gridMin.x + (ix + 0.5f) * VoxelSize, _gridMin.y - 0.001f, _gridMin.z + (iz + 0.5f) * VoxelSize);
                    hits.Clear();
                    Vector3 o = origin;
                    float travelled = 0f;
                    for (int k = 0; k < 96; k++)
                    {
                        if (!Physics.Raycast(o, Vector3.up, out RaycastHit hit, length - travelled, mask, QueryTriggerInteraction.Collide)) break;
                        if (!index.TryGetValue(hit.collider, out int ci)) break;
                        float y = hit.point.y;
                        hits.Add((ci, y));
                        float step = (hit.point - o).magnitude + 1e-5f;
                        travelled += step;
                        o = hit.point + Vector3.up * 1e-5f;
                    }
                    if (hits.Count < 2) continue;
                    perCollider.Clear();
                    foreach (var h in hits)
                    {
                        if (!perCollider.TryGetValue(h.col, out List<float> ys)) perCollider[h.col] = ys = new List<float>(4);
                        ys.Add(h.y);
                    }
                    foreach (var kv in perCollider)
                    {
                        List<float> ys = kv.Value;
                        if ((ys.Count & 1) != 0) continue; // an open mesh along this column: not trusted
                        ys.Sort();
                        for (int k = 0; k + 1 < ys.Count; k += 2)
                        {
                            int y0 = Mathf.Max(0, Mathf.CeilToInt((ys[k] - _gridMin.y) / VoxelSize - 0.5f));
                            int y1 = Mathf.Min(_ny - 1, Mathf.FloorToInt((ys[k + 1] - _gridMin.y) / VoxelSize - 0.5f));
                            for (int iy = y0; iy <= y1; iy++)
                            {
                                int vi = (ix * _ny + iy) * _nz + iz;
                                if (_grid[vi] == 0) _grid[vi] = (short)(kv.Key + 1);
                            }
                        }
                    }
                }
            Physics.queriesHitBackfaces = backfaces;
        }

        /// <summary>Index+1 of the static part whose inside holds the point, 0 for none.</summary>
        private int StaticAt(Vector3 p)
        {
            if (_grid == null) return 0;
            int ix = (int)Mathf.Floor((p.x - _gridMin.x) / VoxelSize), iy = (int)Mathf.Floor((p.y - _gridMin.y) / VoxelSize), iz = (int)Mathf.Floor((p.z - _gridMin.z) / VoxelSize);
            if (ix < 0 || iy < 0 || iz < 0 || ix >= _nx || iy >= _ny || iz >= _nz) return 0;
            return _grid[(ix * _ny + iy) * _nz + iz];
        }

        // ------------------------------------------------------------------ checks

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (_reported || Surgeon == null || !Surgeon.ScriptedRunActive && !Surgeon.ScriptedRunFinished) return;
                if (Time.time < _nextCheck) return;
                _nextCheck = Time.time + Interval;
                Check();
                if (Surgeon.ScriptedRunFinished && !_reported) Report();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ClippingProbe FixedUpdate", fcStart); }
        }

        private bool _reported;
        private int _contactMax;
        private long _contactSum;

        private void Check()
        {
            foreach (Body b in _bodies) Refresh(b);
            _row.Clear();
            foreach (string c in Columns) _row[c] = 0;
            var staticHits = new Dictionary<string, int>();
            var toolHits = new Dictionary<string, int>();
            var pairHits = new Dictionary<string, int>();

            // Instrument surface points.
            foreach (ToolPart part in _parts)
            {
                Matrix4x4 m = part.Transform.localToWorldMatrix;
                foreach (Vector3 ls in part.LocalSamples)
                {
                    Vector3 p = m.MultiplyPoint3x4(ls);
                    int si = StaticAt(p);
                    // Expected contact: the scalpel blade in the tissue it cuts (wall, appendix), the forceps jaws in the
                    // appendix they hold. Everything else counts as clipping, for these parts too.
                    bool inWall = InsideTets(_wall, p), inAppendix = InsideTets(_appendix, p);
                    // The mesoappendix and the appendicular artery are divided with the appendix in the operation (they are
                    // static here): the scalpel blade in them is expected contact too.
                    if (part.Expected && (inAppendix || (inWall && part.Blade) || (part.Blade && si != 0 && Divided(si)))) { _row["expected_tool_contact"]++; continue; }
                    if (si != 0) { _row["tool_in_static"]++; Add(staticHits, StaticName(si)); Add(toolHits, part.Name); WallHit(part, p, null, StaticName(si)); }
                    if (inWall) { _row["tool_in_wall"]++; Add(toolHits, part.Name); WallHit(part, p, _wall); }
                    if (inAppendix) { _row["tool_in_appendix"]++; Add(toolHits, part.Name); }
                    foreach (Body b in _bodies) if (b.Name == "ileum" && InsideTets(b, p)) { _row["tool_in_ileum"]++; Add(toolHits, part.Name); WallHit(part, p, b); }
                    // Inside a part of another instrument (instruments passing through each other).
                    foreach (ToolPart other in _parts)
                    {
                        if (other.Root == part.Root) continue;
                        if ((p - other.Transform.position).sqrMagnitude > other.BoundingRadius * other.BoundingRadius) continue;
                        if (InsidePart(other, p))
                        {
                            _row["tool_in_tool"]++; Add(toolHits, part.Name + " in " + other.Name); Add(pairHits, part.Name + " in " + other.Name);
                            if (_pairsLogged.Add(part.Name + "|" + other.Name)) LogPair(part, other, p);
                            break;
                        }
                    }
                }
            }

            // Particles. "New" inside static anatomy: inside now, but its rest position is not (the anatomy as built is the
            // reference; particles a cut duplicates share the rest position of their original).
            foreach (Body b in _bodies)
            {
                SoftBodyState st = b.Object != null ? b.Object.State : null;
                Matrix4x4 simToWorld = b.Object != null ? b.Object.SimToWorld : Matrix4x4.identity;
                for (int i = 0; i < b.Count; i++)
                {
                    Vector3 p = b.World[i];
                    int si = StaticAt(p);
                    if (si != 0 && st != null && st.RestPositions != null && i < st.RestPositions.Length &&
                        StaticAt(simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.RestPositions[i]))) == 0)
                    {
                        if (b == _appendix && _attached.Contains(si)) _row["appendix_in_attached_new"]++;
                        // The ileum's own mesentery (static here; in a patient it moves with the bowel it holds).
                        else if (b.Name == "ileum" && StaticName(si).Contains("Mesentery of small intestine")) _row["ileum_in_mesentery_new"]++;
                        else
                        {
                            _row[b.Name + "_in_static_new"]++; Add(staticHits, StaticName(si));
                            if (b == _appendix && _diagnosedParts.Add(si) && _diagnosedParts.Count <= 8) Diagnose(b, i, si);
                        }
                    }
                    foreach (ToolPart part in _parts)
                    {
                        if (part.Expected) continue;
                        if ((p - part.Transform.position).sqrMagnitude > part.BoundingRadius * part.BoundingRadius) continue;
                        if (InsidePart(part, p)) { _row[b.Name + "_in_tool"]++; Add(toolHits, part.Name); break; }
                    }
                    if (b == _appendix && InsideTets(_wall, p)) _row["appendix_in_wall"]++;
                }
            }

            if (_appendix != null && _appendix.Object != null)
            {
                var contact = _appendix.Object.GetComponent<SoftBodySurfaceContact>();
                if (contact != null) { _contactMax = Math.Max(_contactMax, contact.LastTriangleCount); _contactSum += contact.LastTriangleCount; }
            }
            string phase = Surgeon.PhaseIndex + " " + Surgeon.Phase;
            PhaseMax pm = _phases.Count > 0 && _phases[_phases.Count - 1].Phase == phase ? _phases[_phases.Count - 1] : null;
            if (pm == null) { pm = new PhaseMax { Phase = phase }; _phases.Add(pm); }
            foreach (var kv in _row) pm.Max(kv.Key, kv.Value);
            foreach (var kv in staticHits) pm.Max("static part " + kv.Key, kv.Value);
            foreach (var kv in toolHits) pm.Max("tool part " + kv.Key, kv.Value);
            foreach (var kv in pairHits) pm.Max("pair " + kv.Key, kv.Value);
            FlushWallHits(phase);
            _checks++;
            if (_csv != null)
            {
                var sb = new StringBuilder();
                sb.Append(Time.time.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append(',').Append(phase.Replace(',', ' '));
                foreach (string c in Columns) sb.Append(',').Append(_row[c]);
                sb.Append(',').Append(Worst(staticHits)).Append(',').Append(Worst(toolHits));
                _csv.WriteLine(sb.ToString());
            }
        }

        private readonly Dictionary<int, bool> _divided = new Dictionary<int, bool>();

        /// <summary>A static part divided with the appendix in the operation (the mesoappendix, the appendicular vessels).</summary>
        private bool Divided(int si)
        {
            if (_divided.TryGetValue(si, out bool d)) return d;
            string name = StaticName(si);
            d = name.Contains("Mesoappendix") || name.Contains("Appendicular");
            _divided[si] = d;
            return d;
        }

        /// <summary>The name of the static part (the field collider's parent) for a grid value.</summary>
        private string StaticName(int si)
        {
            Collider c = si > 0 && si <= _fieldColliders.Count ? _fieldColliders[si - 1] : null;
            if (c == null) return "?";
            Transform t = c.transform.parent != null ? c.transform.parent : c.transform;
            return t.name;
        }

        private static void Add(Dictionary<string, int> d, string key) { d.TryGetValue(key, out int v); d[key] = v + 1; }

        private static string Worst(Dictionary<string, int> d)
        {
            string best = ""; int n = 0;
            foreach (var kv in d) if (kv.Value > n) { n = kv.Value; best = kv.Key; }
            return n > 0 ? (best.Replace(',', ' ') + " (" + n + ")") : "";
        }

        private static bool InsidePart(ToolPart part, Vector3 world)
        {
            Vector3 l = part.Transform.InverseTransformPoint(world);
            if (part.Cylinder) return l.x * l.x + l.z * l.z <= 0.25f && Mathf.Abs(l.y) <= 1f;
            return Mathf.Abs(l.x) <= 0.5f && Mathf.Abs(l.y) <= 0.5f && Mathf.Abs(l.z) <= 0.5f;
        }

        /// <summary>World particle positions and the tetrahedron grid of a body.</summary>
        private void Refresh(Body b)
        {
            SoftBodyState s = b.Object != null ? b.Object.State : null;
            if (s == null) { b.Count = 0; return; }
            int n = s.ParticleCount;
            if (b.World.Length < n) b.World = new Vector3[n + n / 4];
            Matrix4x4 m = b.Object.SimToWorld;
            Vec3[] pos = s.Positions;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
            for (int i = 0; i < n; i++)
            {
                Vector3 w = m.MultiplyPoint3x4(CoreConvert.ToVector3(pos[i]));
                b.World[i] = w;
                min = Vector3.Min(min, w); max = Vector3.Max(max, w);
            }
            b.Count = n;
            var tets = s.Volume;
            int tc = tets.Count;
            if (tc == 0 || n == 0) { b.Gx = 0; return; }
            Vector3 size = max - min;
            float cell = 0.005f;
            while ((long)(Mathf.CeilToInt(size.x / cell) + 1) * (Mathf.CeilToInt(size.y / cell) + 1) * (Mathf.CeilToInt(size.z / cell) + 1) > 300000) cell *= 1.5f;
            b.Cell = cell; b.GridMin = min;
            b.Gx = Mathf.CeilToInt(size.x / cell) + 1; b.Gy = Mathf.CeilToInt(size.y / cell) + 1; b.Gz = Mathf.CeilToInt(size.z / cell) + 1;
            int cells = b.Gx * b.Gy * b.Gz;
            if (b.Start.Length < cells + 1) b.Start = new int[cells + 1];
            Array.Clear(b.Start, 0, cells + 1);
            // Two passes: count, then fill.
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1)
                {
                    int total = 0;
                    for (int c = 0; c < cells; c++) { int k = b.Start[c]; b.Start[c] = total; total += k; }
                    b.Start[cells] = total;
                    if (b.Items.Length < total) b.Items = new int[total + total / 4];
                    _fill = _fill.Length < cells ? new int[cells] : _fill;
                    Array.Copy(b.Start, _fill, cells);
                }
                for (int t = 0; t < tc; t++)
                {
                    var tet = tets.Items[t];
                    if (tet.A < 0 || tet.A >= n || tet.B >= n || tet.C >= n || tet.D >= n) continue;
                    Vector3 a = b.World[tet.A], bb = b.World[tet.B], c3 = b.World[tet.C], d = b.World[tet.D];
                    Vector3 lo = Vector3.Min(Vector3.Min(a, bb), Vector3.Min(c3, d)), hi = Vector3.Max(Vector3.Max(a, bb), Vector3.Max(c3, d));
                    int x0 = Cl((lo.x - min.x) / cell, b.Gx), x1 = Cl((hi.x - min.x) / cell, b.Gx);
                    int y0 = Cl((lo.y - min.y) / cell, b.Gy), y1 = Cl((hi.y - min.y) / cell, b.Gy);
                    int z0 = Cl((lo.z - min.z) / cell, b.Gz), z1 = Cl((hi.z - min.z) / cell, b.Gz);
                    for (int x = x0; x <= x1; x++)
                        for (int y = y0; y <= y1; y++)
                            for (int z = z0; z <= z1; z++)
                            {
                                int ci = (x * b.Gy + y) * b.Gz + z;
                                if (pass == 0) b.Start[ci]++;
                                else b.Items[_fill[ci]++] = t;
                            }
                }
            }
        }

        private int[] _fill = Array.Empty<int>();
        private readonly HashSet<string> _pairsLogged = new HashSet<string>();

        /// <summary>Where two instrument parts first meet (patient frame, mm), for the choreography.</summary>
        private void LogPair(ToolPart a, ToolPart b, Vector3 point)
        {
            Transform root = Surgeon.Patient;
            Vector3 C(Vector3 w) => root != null ? root.InverseTransformPoint(w) * 1000f : w * 1000f;
            Vector3 Dir(Transform t) => root != null ? root.InverseTransformDirection(t.up) : t.up;
            Debug.Log("Surgeo: clipping probe: " + a.Name + " meets " + b.Name + " in step " + Surgeon.PhaseIndex + " at " + C(point).ToString("F0") + " mm (patient frame); centres " +
                      C(a.Transform.position).ToString("F0") + " and " + C(b.Transform.position).ToString("F0") + ", up axes " + Dir(a.Transform).ToString("F2") + " and " + Dir(b.Transform).ToString("F2") + ".");
        }
        private readonly HashSet<int> _diagnosedParts = new HashSet<int>();
        // Static parts the appendix is attached to (near it and not in its contact's static surfaces): counted apart.
        private readonly HashSet<int> _attached = new HashSet<int>();

        /// <summary>
        /// The field parts the appendix is attached to: those within 5 mm of it at the start whose mesh is not one of its
        /// contact's static surfaces (the builder leaves the attached ones out of those).
        /// </summary>
        private void FindAttached()
        {
            if (_appendix == null || _appendix.Object == null || _fieldColliders.Count == 0) return;
            var contact = _appendix.Object.GetComponent<SoftBodySurfaceContact>();
            var floor = new HashSet<GameObject>();
            if (contact != null && contact.StaticSurfaces != null) foreach (SoftBodySurfaceContact.StaticSurface f in contact.StaticSurfaces) if (f.Transform != null) floor.Add(f.Transform.gameObject);
            Bounds b = _appendix.Object.WorldBounds;
            b.Expand(0.01f);
            for (int i = 0; i < _fieldColliders.Count; i++)
            {
                Collider c = _fieldColliders[i];
                GameObject part = c.transform.parent != null ? c.transform.parent.gameObject : c.gameObject;
                if (!floor.Contains(part) && c.bounds.Intersects(b)) _attached.Add(i + 1);
            }
            var names = new List<string>();
            foreach (int si in _attached) names.Add(StaticName(si));
            Debug.Log("Surgeo: clipping probe: appendix in attached parts counted apart: " + string.Join(", ", names) + ".");
        }

        /// <summary>Logs why an appendix particle got into static anatomy: its speed, the solver settings and the nearest contact triangle.</summary>
        private void Diagnose(Body b, int i, int si)
        {

            SoftBodyState st = b.Object.State;
            Matrix4x4 m = b.Object.SimToWorld;
            Vector3 now = m.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[i]));
            Vector3 prev = m.MultiplyPoint3x4(CoreConvert.ToVector3(st.PrevPositions[i]));
            var contact = b.Object.GetComponent<SoftBodySurfaceContact>();
            float nearest = contact != null ? contact.NearestTriangleDistance(now) : -1f;
            int contacts = 0;
            if (contact != null) foreach (ContactRecord c in st.Contacts) if (c.ShapeId == contact.GetInstanceID()) contacts++;
            Debug.Log("Surgeo: clipping probe: appendix particle " + i + " inside " + StaticName(si) + " at " + now.ToString("F4") + ", last substep moved " + ((now - prev).magnitude * 1000f).ToString("0.00") +
                      " mm, inverse mass " + st.InvMass[i].ToString("0.###") + ", particle radius " + (st.ParticleRadius * b.Object.SimToWorldScale * 1000f).ToString("0.00") + " mm, margin " + (b.Object.CollisionMargin * 1000f).ToString("0.0") +
                      " mm, substeps " + b.Object.Substeps + ", fixed step " + (Time.fixedDeltaTime * 1000f).ToString("0.0") + " ms, max speed " + b.Object.MaxVelocity.ToString("0.00") +
                      " m/s; contact triangles " + (contact != null ? contact.LastTriangleCount + " (" + contact.StaticTriangleCount + " static in all)" : "none") +
                      ", nearest " + (nearest == float.MaxValue ? "none" : (nearest * 1000f).ToString("0.00") + " mm") + ", contacts with them " + contacts + " of " + st.Contacts.Count + ".");
        }
        private static int Cl(float v, int n) => Mathf.Clamp((int)Mathf.Floor(v), 0, n - 1);

        // Where instrument points lie inside the abdominal wall, per part (this check): wound frame (along the incision
        // from its middle, across from the line toward the start point's right, depth below the skin plane, mm), the
        // layer of the tetrahedron that holds the point and its stretch (longest edge now / at rest; a tetrahedron the
        // cut did not separate stretches across the opening).
        private sealed class WallStats
        {
            public int Count, Stretched;
            public Vector3 Min = Vector3.one * 1e9f, Max = Vector3.one * -1e9f;
            public readonly Dictionary<string, int> Layers = new Dictionary<string, int>();
            public float MaxStretch;
            public Vector3 Root, Forward, Up; // the instrument's origin (wound frame, mm) and its z and y axes (wound frame)
            public string Tet; // the first point in the part's own frame and the particles of the tetrahedron that holds it
        }
        private readonly Dictionary<string, WallStats> _wallNow = new Dictionary<string, WallStats>();
        private readonly Dictionary<string, (int count, string line)> _wallWorst = new Dictionary<string, (int, string)>();

        private void WallHit(ToolPart part, Vector3 p, Body body, string staticPart = null)
        {
            if ((body == null && staticPart == null) || Surgeon == null) return;
            int tet = body != null ? TetAt(body, p) : -1;
            string key = part.Name + (staticPart != null ? " (in " + staticPart + ")" : body == _wall ? "" : " (in the " + body.Name + ")");
            if (!_wallNow.TryGetValue(key, out WallStats ws)) { ws = new WallStats(); _wallNow[key] = ws; }
            ws.Count++;
            Transform root = Surgeon.Patient;
            Vector3 l = root != null ? root.InverseTransformPoint(p) : p;
            Vector3 a = Surgeon.IncisionStart, b = Surgeon.IncisionEnd, n = Surgeon.SkinNormal.normalized;
            Vector3 dir = (b - a).normalized, perp = Vector3.Cross(n, dir).normalized, mid = (a + b) * 0.5f;
            Vector3 f = new Vector3(Vector3.Dot(l - mid, dir), Vector3.Dot(l - mid, perp), -Vector3.Dot(l - mid, n)) * 1000f;
            if (ws.Count == 1)
            {
                Vector3 r = root != null ? root.InverseTransformPoint(part.Root.position) : part.Root.position;
                Vector3 fw = root != null ? root.InverseTransformDirection(part.Root.forward) : part.Root.forward;
                Vector3 up = root != null ? root.InverseTransformDirection(part.Root.up) : part.Root.up;
                ws.Root = new Vector3(Vector3.Dot(r - mid, dir), Vector3.Dot(r - mid, perp), -Vector3.Dot(r - mid, n)) * 1000f;
                ws.Forward = new Vector3(Vector3.Dot(fw, dir), Vector3.Dot(fw, perp), -Vector3.Dot(fw, n));
                ws.Up = new Vector3(Vector3.Dot(up, dir), Vector3.Dot(up, perp), -Vector3.Dot(up, n));
            }
            ws.Min = Vector3.Min(ws.Min, f); ws.Max = Vector3.Max(ws.Max, f);
            if (tet < 0) return;
            SoftBodyState st = body.Object.State;
            VolumeConstraintData t = st.Volume.Items[tet];
            if (ws.Tet == null) ws.Tet = TetNote(part, p, body, t);
            string layer = st.LayerMaterials != null && t.Layer >= 0 && t.Layer < st.LayerMaterials.Length && st.LayerMaterials[t.Layer] != null ? st.LayerMaterials[t.Layer].Name : "layer " + t.Layer;
            Add(ws.Layers, layer);
            int[] q = { t.A, t.B, t.C, t.D };
            float worst = 0f;
            for (int i = 0; i < 4; i++)
                for (int j = i + 1; j < 4; j++)
                {
                    float rest = Vec3.Distance(st.RestPositions[q[i]], st.RestPositions[q[j]]);
                    if (rest > 1e-7f) worst = Mathf.Max(worst, Vec3.Distance(st.Positions[q[i]], st.Positions[q[j]]) / rest);
                }
            ws.MaxStretch = Mathf.Max(ws.MaxStretch, worst);
            if (worst > 1.5f) ws.Stretched++;
        }

        /// <summary>
        /// For the log: a point in the instrument part's own frame (mm: x across its width, y up its height, z through
        /// its thickness, from its centre) and the four particles of the tetrahedron that holds it, each in the same frame
        /// with the attachments on it (owner:mode, weight), so a report shows which particle lags behind the steel.
        /// </summary>
        private static string TetNote(ToolPart part, Vector3 p, Body body, VolumeConstraintData t)
        {
            Vector3 s = part.Transform.lossyScale;
            Vector3 Local(Vector3 w) { Vector3 u = part.Transform.InverseTransformPoint(w); return new Vector3(u.x * s.x, u.y * s.y, u.z * s.z) * 1000f; }
            SoftBodyState st = body.Object.State;
            var sb = new StringBuilder("point " + Local(p).ToString("F1") + " mm in the part; tetrahedron");
            foreach (int q in new[] { t.A, t.B, t.C, t.D })
            {
                sb.Append(" [").Append(q).Append(' ').Append(Local(body.World[q]).ToString("F1"));
                var items = st.Attachments.Items;
                for (int i = 0; i < st.Attachments.Count; i++)
                    if (items[i].Particle == q) sb.Append(' ').Append(items[i].Owner).Append(':').Append(items[i].Mode).Append('(').Append(items[i].Weight.ToString("0.#")).Append(')');
                sb.Append(']');
            }
            return sb.ToString();
        }

        private void FlushWallHits(string phase)
        {
            foreach (var kv in _wallNow)
            {
                string key = phase + "|" + kv.Key;
                WallStats ws = kv.Value;
                if (_wallWorst.TryGetValue(key, out var old) && old.count >= ws.Count) continue;
                var layers = new List<string>();
                foreach (var lk in ws.Layers) layers.Add(lk.Key + " " + lk.Value);
                _wallWorst[key] = (ws.Count, "step " + phase + ", " + kv.Key + ": " + ws.Count + " points inside; along " + ws.Min.x.ToString("0") + ".." + ws.Max.x.ToString("0") +
                    " mm, across " + ws.Min.y.ToString("0") + ".." + ws.Max.y.ToString("0") + " mm, depth " + ws.Min.z.ToString("0") + ".." + ws.Max.z.ToString("0") + " mm; layers " + string.Join(", ", layers) +
                    "; stretched over 1.5 x: " + ws.Stretched + " (largest " + ws.MaxStretch.ToString("0.0") + " x); instrument origin " + ws.Root.ToString("F0") +
                    " mm, its z " + ws.Forward.ToString("F2") + ", y " + ws.Up.ToString("F2") + " (along, across, depth); surgeon at " + Surgeon.Phase + " t " + Time.time.ToString("0.0") + " s" +
                    (ws.Tet != null ? "; " + ws.Tet : ""));
            }
            _wallNow.Clear();
        }

        /// <summary>Index of the wall tetrahedron that holds the point, -1 for none.</summary>
        private int TetAt(Body b, Vector3 p)
        {
            if (b == null || b.Gx == 0 || b.Object == null || b.Object.State == null) return -1;
            int x = (int)Mathf.Floor((p.x - b.GridMin.x) / b.Cell), y = (int)Mathf.Floor((p.y - b.GridMin.y) / b.Cell), z = (int)Mathf.Floor((p.z - b.GridMin.z) / b.Cell);
            if (x < 0 || y < 0 || z < 0 || x >= b.Gx || y >= b.Gy || z >= b.Gz) return -1;
            int ci = (x * b.Gy + y) * b.Gz + z;
            var tets = b.Object.State.Volume;
            for (int k = b.Start[ci]; k < b.Start[ci + 1]; k++)
            {
                var tet = tets.Items[b.Items[k]];
                if (InTet(p, b.World[tet.A], b.World[tet.B], b.World[tet.C], b.World[tet.D])) return b.Items[k];
            }
            return -1;
        }

        private bool InsideTets(Body b, Vector3 p) => TetAt(b, p) >= 0;

        /// <summary>Strictly inside (0.1 % margin of the barycentric weights), so a point on a face does not count.</summary>
        private static bool InTet(Vector3 p, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            Vector3 ab = b - a, ac = c - a, ad = d - a, ap = p - a;
            float det = Vector3.Dot(ab, Vector3.Cross(ac, ad));
            if (Mathf.Abs(det) < 1e-15f) return false;
            float inv = 1f / det;
            float u = Vector3.Dot(ap, Vector3.Cross(ac, ad)) * inv;
            float v = Vector3.Dot(ab, Vector3.Cross(ap, ad)) * inv;
            float w = Vector3.Dot(ab, Vector3.Cross(ac, ap)) * inv;
            const float e = 1e-3f;
            return u > e && v > e && w > e && u + v + w < 1f - e;
        }

        // ------------------------------------------------------------------ report

        private void Report()
        {
            _reported = true;
            var sb = new StringBuilder("Surgeo: clipping report (" + _checks + " checks every " + Interval.ToString("0.00") + " s; largest value per step):");
            foreach (PhaseMax pm in _phases)
            {
                sb.Append("\n  ").Append(pm.Phase).Append(':');
                foreach (string c in Columns) if (pm.Values.TryGetValue(c, out int v) && v > 0) sb.Append(' ').Append(c).Append('=').Append(v);
                var parts = new List<KeyValuePair<string, int>>();
                foreach (var kv in pm.Values) if (kv.Key.StartsWith("static part ") || kv.Key.StartsWith("tool part ")) parts.Add(kv);
                parts.Sort((a, b) => b.Value.CompareTo(a.Value));
                for (int i = 0; i < Math.Min(6, parts.Count); i++) sb.Append(i == 0 ? " | " : "; ").Append(parts[i].Key).Append(' ').Append(parts[i].Value);
                var pairs = new List<KeyValuePair<string, int>>();
                foreach (var kv in pm.Values) if (kv.Key.StartsWith("pair ")) pairs.Add(kv);
                pairs.Sort((a, b) => b.Value.CompareTo(a.Value));
                for (int i = 0; i < Math.Min(4, pairs.Count); i++) sb.Append(i == 0 ? " | instruments: " : "; ").Append(pairs[i].Key.Substring(5)).Append(' ').Append(pairs[i].Value);
            }
            var totals = new Dictionary<string, int>();
            foreach (PhaseMax pm in _phases) foreach (string c in Columns) if (pm.Values.TryGetValue(c, out int v) && (!totals.TryGetValue(c, out int t) || v > t)) totals[c] = v;
            sb.Append("\n  appendix contact triangles per step: max ").Append(_contactMax).Append(", mean ").Append(_checks > 0 ? (_contactSum / _checks).ToString() : "0");
            sb.Append("\n  whole run:");
            foreach (string c in Columns) sb.Append(' ').Append(c).Append('=').Append(totals.TryGetValue(c, out int v2) ? v2 : 0);
            Debug.Log(sb.ToString());
            var wall = new List<string>();
            foreach (var kv in _wallWorst) wall.Add(kv.Value.line);
            if (wall.Count > 0) Debug.Log("Surgeo: clipping probe: instrument points in the wall, the ileum or static parts (largest check per step and part):\n  " + string.Join("\n  ", wall));
            _csv?.Flush();
            WriteSweep();
        }

        private void OnDestroy()
        {
            if (!_reported && _checks > 0) Report();
            _csv?.Dispose();
            _csv = null;
        }
    }
}
