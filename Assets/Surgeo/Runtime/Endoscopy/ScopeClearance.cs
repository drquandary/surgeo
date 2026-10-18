using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Processing;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// How far a point inside the body is from the nearest tissue surface, for keeping the laparoscope's lens clear of
    /// the wall and the organs (a real camera assistant keeps the lens a few centimetres off the tissue, or the picture
    /// fogs, smears and burns out) and for checking that the lens sees its target.
    ///   * The static surfaces (the lining of the cavity, the organs) are a distance field: their triangles are sampled
    ///     into voxels of Voxel metres over the lining's box, and the exact distance transform of those voxels gives the
    ///     distance anywhere in one look up. It is made again, at most every RebuildInterval seconds, after Invalidate
    ///     (the abdomen filled, the table tilted, an organ lifted).
    ///   * The soft bodies' particles are put in a grid of Cell metres once per frame and searched near the point.
    /// Distances are about half a voxel short at worst (the field is measured between voxel centres and corrected by
    /// half a voxel), so margins of a few millimetres and more hold.
    ///   * Which side of the tissue a point is on (<see cref="Where"/>, <see cref="CavityGrid"/>): inside a closed organ,
    ///     behind the lining (the wall, the outside of the body: the side its nearest lining voxel does not face, found
    ///     from a point known to be in the gas, the lens, <see cref="SeedGas"/>), on a surface, or in the gas. The
    ///     distance alone cannot tell a point deep in an organ from one in the gas.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Scope Clearance")]
    public sealed class ScopeClearance : MonoBehaviour
    {
        public List<MeshFilter> Static = new List<MeshFilter>();
        /// <summary>The mesh of a static filter to make the field from (null: what it shows). OrganGive gives the meshes as built.</summary>
        public System.Func<MeshFilter, Mesh> MeshOf;
        public List<SoftBodyObject> Soft = new List<SoftBodyObject>();
        public List<LayeredTissueBody> Layered = new List<LayeredTissueBody>();
        [Tooltip("Voxel size (m) of the static distance field.")]
        public float Voxel = 0.003f;
        [Tooltip("Grid cell (m) of the soft bodies' particles.")]
        public float Cell = 0.008f;
        [Tooltip("The field covers the first static mesh's bounds (the lining) grown by this much (m).")]
        public float Margin = 0.03f;
        public float RebuildInterval = 1f;

        float[] _field;
        int _nx, _ny, _nz;
        Vector3 _origin;
        bool _stale = true;
        float _builtAt = -1e9f;
        readonly Dictionary<long, List<Vector3>> _soft = new Dictionary<long, List<Vector3>>();
        int _softFrame = -1;
        readonly List<Vector3> _v = new List<Vector3>(65536);
        CavityGrid _grid;
        readonly List<string> _organNames = new List<string>();
        Vec3[] _p = new Vec3[0];
        int[] _tri = new int[0];
        readonly List<int> _all = new List<int>(131072);
        bool _gasStale = true, _hasSeed;
        Vector3 _seed;
        readonly List<int> _t = new List<int>(131072);

        public int StaticSamples { get; private set; }
        public int SoftPoints { get; private set; }
        public float LastBuildMilliseconds { get; private set; }
        /// <summary>Voxels of the gas at the last build (0: not known yet).</summary>
        public int GasVoxels { get; private set; }
        /// <summary>True when the cavity is known (the field is made and the lining's side found from the seed).</summary>
        public bool GasKnown { get { Ensure(); EnsureGas(); return _grid != null && _grid.Oriented; } }

        /// <summary>The static surfaces moved: the field is made again (not more often than RebuildInterval).</summary>
        public void Invalidate() => _stale = true;

        static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>Goes up by one every time the field is made again (the static surfaces moved) or the gas found again: what it says of a point may have changed.</summary>
        public int Version { get; private set; }

        void BuildStatic()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _stale = false;
            Version++;
            _builtAt = Time.realtimeSinceStartup;
            // The box: the first static mesh (the lining of the cavity) grown by Margin; else all of them.
            Bounds box = default;
            bool any = false;
            foreach (MeshFilter f in Static)
            {
                if (f == null || MeshFor(f) == null) continue;
                box = WorldBounds(f);
                any = true;
                break;
            }
            if (!any) { _field = null; return; }
            box.Expand(2f * Margin);
            float v = Mathf.Max(0.0015f, Voxel);
            // At most about 8 million voxels.
            while (box.size.x / v * box.size.y / v * box.size.z / v > 8e6f) v *= 1.15f;
            _origin = box.min;
            _nx = Mathf.Max(1, Mathf.CeilToInt(box.size.x / v));
            _ny = Mathf.Max(1, Mathf.CeilToInt(box.size.y / v));
            _nz = Mathf.Max(1, Mathf.CeilToInt(box.size.z / v));
            Voxel = v;
            var grid = new CavityGrid(CoreConvert.ToVec3(_origin), v, _nx, _ny, _nz);
            _organNames.Clear();
            bool first = true;
            foreach (MeshFilter f in Static)
            {
                Mesh m = f != null ? MeshFor(f) : null;
                if (f == null || m == null || !f.gameObject.activeInHierarchy) { first = false; continue; }
                if (!m.isReadable || !WorldBounds(f).Intersects(box)) { first = false; continue; }
                m.GetVertices(_v);
                Matrix4x4 w = f.transform.localToWorldMatrix;
                if (_p.Length < _v.Count) _p = new Vec3[_v.Count * 2];
                for (int i = 0; i < _v.Count; i++) _p[i] = CoreConvert.ToVec3(w.MultiplyPoint3x4(_v[i]));
                _all.Clear();
                for (int sub = 0; sub < m.subMeshCount; sub++) { m.GetTriangles(_t, sub); _all.AddRange(_t); }
                if (_tri.Length < _all.Count) _tri = new int[_all.Count * 2];
                _all.CopyTo(_tri);
                // The first static mesh is the lining of the cavity (it faces into it); the others are the organs.
                if (first) grid.AddLining(_p, _tri, _all.Count);
                else { grid.AddOrgan(_p, _tri, _all.Count); _organNames.Add(f.name); }
                first = false;
            }
            grid.Finish();
            StaticSamples = grid.Samples;
            bool[] set = grid.Surface;
            _grid = grid;
            _field = GapFill.DistanceSquared(set, _nx, _ny, _nz);
            _gasStale = true;
            GasVoxels = 0;
            LastBuildMilliseconds = (float)clock.Elapsed.TotalMilliseconds;
            Debug.Log("[Surgeo] Scope clearance: field " + _nx + " x " + _ny + " x " + _nz + " voxels of " + (v * 1000f).ToString("0.0") + " mm from " + StaticSamples + " surface samples in " + LastBuildMilliseconds.ToString("0") + " ms.");
        }

        Mesh MeshFor(MeshFilter f) => MeshOf != null ? (MeshOf(f) ?? f.sharedMesh) : f.sharedMesh;

        /// <summary>A mesh's bounds in world space (from its own bounds: a hidden renderer has none).</summary>
        Bounds WorldBounds(MeshFilter f)
        {
            Bounds b = MeshFor(f).bounds;
            Matrix4x4 m = f.transform.localToWorldMatrix;
            var w = new Bounds(m.MultiplyPoint3x4(b.center), Vector3.zero);
            for (int i = 0; i < 8; i++)
            {
                Vector3 c = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) != 0 ? 1f : -1f, (i & 2) != 0 ? 1f : -1f, (i & 4) != 0 ? 1f : -1f));
                w.Encapsulate(m.MultiplyPoint3x4(c));
            }
            return w;
        }

        void BuildSoft()
        {
            // The cells' lists are kept and emptied (made new every frame they were garbage, and the grid 3.2 ms a frame,
            // lap chole run p50, step 12); the cells are dropped only when many more have been kept than are in use.
            if (_soft.Count > 4 * SoftPoints + 4096) _soft.Clear();
            else foreach (List<Vector3> l in _soft.Values) l.Clear();
            SoftPoints = 0;
            foreach (SoftBodyObject b in Soft) AddBody(b);
            foreach (LayeredTissueBody l in Layered) if (l != null) AddBody(l.Body);
            _softFrame = Time.frameCount;
        }

        void AddBody(SoftBodyObject b)
        {
            if (b == null || b.State == null || !b.isActiveAndEnabled) return;
            int n = b.State.ParticleCount;
            // The body's matrix once (GetParticleWorldPosition reads the transform for every particle); the same product.
            Matrix4x4 m = b.SimToWorld;
            var positions = b.State.Positions;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = m.MultiplyPoint3x4(CoreConvert.ToVector3(positions[i]));
                long k = Key(Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell), Mathf.FloorToInt(p.z / Cell));
                if (!_soft.TryGetValue(k, out List<Vector3> list)) _soft[k] = list = new List<Vector3>(16);
                list.Add(p);
                SoftPoints++;
            }
        }

        void Ensure()
        {
            if (_field == null || (_stale && Time.realtimeSinceStartup - _builtAt >= RebuildInterval))
            {
                long cost = FrameCost.Begin();
                BuildStatic();
                FrameCost.End("ScopeClearance field", cost);
            }
            if (_softFrame != Time.frameCount)
            {
                long cost = FrameCost.Begin();
                BuildSoft();
                FrameCost.End("ScopeClearance soft grid", cost);
            }
        }

        /// <summary>Distance (m, at most max) from the point to the nearest static surface (the organs as built and the lining; from the field, to about a voxel).</summary>
        public float StaticSurfaceDistance(Vector3 p, float max)
        {
            Ensure();
            return StaticDistance(p, max);
        }

        float StaticDistance(Vector3 p, float max)
        {
            if (_field == null) return max;
            int x = (int)((p.x - _origin.x) / Voxel), y = (int)((p.y - _origin.y) / Voxel), z = (int)((p.z - _origin.z) / Voxel);
            if (x < 0 || y < 0 || z < 0 || x >= _nx || y >= _ny || z >= _nz) return max;
            float d2 = _field[(x * _ny + y) * _nz + z];
            if (d2 >= 1e19f) return max;
            return Mathf.Min(max, Mathf.Max(0f, Mathf.Sqrt(d2) * Voxel - 0.5f * Voxel));
        }

        float SoftDistance(Vector3 p, float max)
        {
            float best = max * max;
            int r = Mathf.CeilToInt(max / Cell);
            int cx = Mathf.FloorToInt(p.x / Cell), cy = Mathf.FloorToInt(p.y / Cell), cz = Mathf.FloorToInt(p.z / Cell);
            for (int x = cx - r; x <= cx + r; x++)
                for (int y = cy - r; y <= cy + r; y++)
                    for (int z = cz - r; z <= cz + r; z++)
                    {
                        if (!_soft.TryGetValue(Key(x, y, z), out List<Vector3> list)) continue;
                        foreach (Vector3 q in list)
                        {
                            float d = (q - p).sqrMagnitude;
                            if (d < best) best = d;
                        }
                    }
            return Mathf.Sqrt(best);
        }

        /// <summary>A point in the gas (the lens): the lining's side is found from it (again after the field is made again).</summary>
        public void SeedGas(Vector3 p)
        {
            _seed = p;
            if (!_hasSeed) _gasStale = true;
            _hasSeed = true;
        }

        void EnsureGas()
        {
            if (!_gasStale || !_hasSeed || _grid == null) return;
            _gasStale = false;
            long cost = FrameCost.Begin();
            if (!_grid.Orient(CoreConvert.ToVec3(_seed)))
            {
                Debug.LogWarning("[Surgeo] Scope clearance: the lining's side could not be found from the lens; instruments are checked by distance only.");
                FrameCost.End("ScopeClearance cavity", cost);
                return;
            }
            GasVoxels = _grid.Count(CavityGrid.Gas);
            Version++;
            float litres = GasVoxels * Voxel * Voxel * Voxel * 1000f;
            Debug.Log("[Surgeo] Scope clearance: gas " + litres.ToString("0.00") + " l (" + GasVoxels + " voxels), " + _grid.ClosedOrgans + " of " + _grid.Organs + " organs closed (their insides count as tissue).");
            FrameCost.End("ScopeClearance cavity", cost);
        }

        /// <summary>
        /// Where the point is: 0 in the gas, 1 on a surface (a voxel a triangle passes through), 2 in tissue (inside a
        /// closed organ, or behind the lining: the wall, the outside of the body), -1 not known (before the lining's side
        /// is found, out of the field).
        /// </summary>
        public int Where(Vector3 p)
        {
            Ensure();
            EnsureGas();
            return _grid != null ? _grid.Where(CoreConvert.ToVec3(p)) : -1;
        }

        /// <summary>
        /// True when the point is under the lining (in tissue, not inside a closed organ) and within depth (m) of the
        /// lining: a shaft that dips under the lining there is given room by pushing the lining (<see cref="OrganGive"/>).
        /// Farther from it the point is in the wall itself, or in a gap between organs that the lining's voxels closed
        /// (no lining is there to see, and pushing the lining 2 cm away would only move it for nothing).
        /// </summary>
        public bool UnderLining(Vector3 p, float depth)
        {
            if (Where(p) != CavityGrid.Tissue) return false;
            Vec3 q = CoreConvert.ToVec3(p);
            if (_grid.OrganAt(q) != 0) return false;
            return _grid.LiningDistance(q) <= depth + 0.5f * Voxel;
        }

        /// <summary>True when the point is on the lining's far side (the wall's), from its nearest lining voxel; false in front or not known.</summary>
        public bool BehindLiningSide(Vector3 p)
        {
            Ensure();
            EnsureGas();
            return _grid != null && _grid.BehindLining(CoreConvert.ToVec3(p));
        }

        /// <summary>For each point: on the lining's far side (the wall's) and within reach (m) of the lining (false when the cavity is not known).</summary>
        public void BehindLining(Vector3[] points, float reach, bool[] into)
        {
            Ensure();
            EnsureGas();
            for (int i = 0; i < points.Length; i++)
            {
                if (_grid == null) { into[i] = false; continue; }
                Vec3 q = CoreConvert.ToVec3(points[i]);
                into[i] = _grid.BehindLining(q) && _grid.LiningDistance(q) <= reach;
            }
        }

        /// <summary>The name of the organ the point is inside (for logs), or "" (not inside one, or the wall).</summary>
        public string OrganAt(Vector3 p)
        {
            if (_grid == null) return "";
            int k = _grid.OrganAt(CoreConvert.ToVec3(p));
            return k > 0 && k <= _organNames.Count ? _organNames[k - 1] : "";
        }

        /// <summary>
        /// How far an instrument's axis at the point is from tissue (m, at most max): 0 in tissue (Where 2), else the
        /// distance to the nearest static surface and, with soft, to the soft bodies' particles less SoftSkin (the
        /// particles are the nodes of their surfaces).
        /// </summary>
        public float ToolClearance(Vector3 p, float max, bool soft = true)
        {
            if (Where(p) == 2) return 0f;
            float a = StaticDistance(p, max);
            if (!soft) return a;
            return Mathf.Max(0f, Mathf.Min(a, SoftDistance(p, Mathf.Min(max, a + SoftSkin)) - SoftSkin));
        }

        /// <summary>Distance (m, at most max) from the point to the soft bodies' surfaces (their particles less SoftSkin; 0 inside the skin).</summary>
        public float SoftClearance(Vector3 p, float max)
        {
            Ensure();
            return Mathf.Max(0f, SoftDistance(p, max + SoftSkin) - SoftSkin);
        }

        [Tooltip("The soft bodies' surfaces lie this far (m) round their particles, for ToolClearance.")]
        public float SoftSkin = 0.0015f;

        /// <summary>Adds to into the soft bodies' particles (world, this frame) in the box; returns how many were added.</summary>
        public int SoftIn(Bounds box, List<Vector3> into)
        {
            Ensure();
            int added = 0;
            Vector3 lo = box.min, hi = box.max;
            int x0 = Mathf.FloorToInt(lo.x / Cell), y0 = Mathf.FloorToInt(lo.y / Cell), z0 = Mathf.FloorToInt(lo.z / Cell);
            int x1 = Mathf.FloorToInt(hi.x / Cell), y1 = Mathf.FloorToInt(hi.y / Cell), z1 = Mathf.FloorToInt(hi.z / Cell);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 200000) return 0;
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        if (!_soft.TryGetValue(Key(x, y, z), out List<Vector3> list)) continue;
                        foreach (Vector3 q in list)
                        {
                            if (!box.Contains(q)) continue;
                            into.Add(q);
                            added++;
                        }
                    }
            return added;
        }

        /// <summary>True when a soft body's particle (this frame) lies in the box.</summary>
        public bool AnySoftIn(Bounds box)
        {
            Ensure();
            Vector3 lo = box.min, hi = box.max;
            int x0 = Mathf.FloorToInt(lo.x / Cell), y0 = Mathf.FloorToInt(lo.y / Cell), z0 = Mathf.FloorToInt(lo.z / Cell);
            int x1 = Mathf.FloorToInt(hi.x / Cell), y1 = Mathf.FloorToInt(hi.y / Cell), z1 = Mathf.FloorToInt(hi.z / Cell);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 200000) return true;
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        if (!_soft.TryGetValue(Key(x, y, z), out List<Vector3> list)) continue;
                        foreach (Vector3 q in list) if (box.Contains(q)) return true;
                    }
            return false;
        }

        /// <summary>Distance (m) from the point to the nearest surface, at most max.</summary>
        public float Distance(Vector3 p, float max = 0.05f)
        {
            Ensure();
            float a = StaticDistance(p, max);
            return Mathf.Min(a, SoftDistance(p, Mathf.Min(max, a)));
        }

        /// <summary>
        /// True when the segment from the lens to the target keeps at least margin (m) from every surface, except within
        /// near (m) of the target (the target itself is a surface). With soft false only the static surfaces count: the
        /// soft bodies are what the work is on (the gall bladder, a duct, a fold), round the target and moving, and
        /// the camera goes in close to them.
        /// </summary>
        public bool Sees(Vector3 lens, Vector3 target, float margin, float near, bool soft = true)
        {
            Vector3 d = target - lens;
            float length = d.magnitude;
            if (length <= near) return true;
            Vector3 dir = d / length;
            float step = Mathf.Max(0.004f, margin);
            Ensure();
            for (float s = 0f; s < length - near; s += step)
            {
                Vector3 p = lens + dir * s;
                float c = soft ? Distance(p, margin) : StaticDistance(p, margin);
                if (c < margin) return false;
            }
            return true;
        }

        /// <summary>
        /// Where the line of sight of Sees is blocked: the distance (m) from the lens of the first point nearer a surface
        /// than margin, or -1 when it is clear (for logs).
        /// </summary>
        public float BlockedAt(Vector3 lens, Vector3 target, float margin, float near, bool soft = true)
        {
            Vector3 d = target - lens;
            float length = d.magnitude;
            if (length <= near) return -1f;
            Vector3 dir = d / length;
            float step = Mathf.Max(0.004f, margin);
            Ensure();
            for (float s = 0f; s < length - near; s += step)
            {
                Vector3 p = lens + dir * s;
                float c = soft ? Distance(p, margin) : StaticDistance(p, margin);
                if (c < margin) return s;
            }
            return -1f;
        }
    }
}
