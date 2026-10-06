using System.Collections.Generic;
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
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Scope Clearance")]
    public sealed class ScopeClearance : MonoBehaviour
    {
        public List<MeshFilter> Static = new List<MeshFilter>();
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
        readonly List<int> _t = new List<int>(131072);

        public int StaticSamples { get; private set; }
        public int SoftPoints { get; private set; }
        public float LastBuildMilliseconds { get; private set; }

        /// <summary>The static surfaces moved: the field is made again (not more often than RebuildInterval).</summary>
        public void Invalidate() => _stale = true;

        static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        void BuildStatic()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _stale = false;
            _builtAt = Time.realtimeSinceStartup;
            // The box: the first static mesh (the lining of the cavity) grown by Margin; else all of them.
            Bounds box = default;
            bool any = false;
            foreach (MeshFilter f in Static)
            {
                if (f == null || f.sharedMesh == null) continue;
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
            var set = new bool[_nx * _ny * _nz];
            StaticSamples = 0;
            foreach (MeshFilter f in Static)
            {
                if (f == null || f.sharedMesh == null || !f.gameObject.activeInHierarchy) continue;
                Mesh m = f.sharedMesh;
                if (!m.isReadable) continue;
                if (!WorldBounds(f).Intersects(box)) continue;
                m.GetVertices(_v);
                Matrix4x4 w = f.transform.localToWorldMatrix;
                for (int i = 0; i < _v.Count; i++) _v[i] = w.MultiplyPoint3x4(_v[i]);
                for (int sub = 0; sub < m.subMeshCount; sub++)
                {
                    m.GetTriangles(_t, sub);
                    for (int k = 0; k + 2 < _t.Count; k += 3) Rasterize(set, _v[_t[k]], _v[_t[k + 1]], _v[_t[k + 2]], v);
                }
            }
            _field = GapFill.DistanceSquared(set, _nx, _ny, _nz);
            LastBuildMilliseconds = (float)clock.Elapsed.TotalMilliseconds;
            Debug.Log("[Surgeo] Scope clearance: field " + _nx + " x " + _ny + " x " + _nz + " voxels of " + (v * 1000f).ToString("0.0") + " mm from " + StaticSamples + " surface samples in " + LastBuildMilliseconds.ToString("0") + " ms.");
        }

        /// <summary>A mesh's bounds in world space (from its own bounds: a hidden renderer has none).</summary>
        static Bounds WorldBounds(MeshFilter f)
        {
            Bounds b = f.sharedMesh.bounds;
            Matrix4x4 m = f.transform.localToWorldMatrix;
            var w = new Bounds(m.MultiplyPoint3x4(b.center), Vector3.zero);
            for (int i = 0; i < 8; i++)
            {
                Vector3 c = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) != 0 ? 1f : -1f, (i & 2) != 0 ? 1f : -1f, (i & 4) != 0 ? 1f : -1f));
                w.Encapsulate(m.MultiplyPoint3x4(c));
            }
            return w;
        }

        /// <summary>Marks the voxels a triangle passes through (samples about half a voxel apart over it).</summary>
        void Rasterize(bool[] set, Vector3 a, Vector3 b, Vector3 c, float v)
        {
            float len = Mathf.Max((b - a).magnitude, Mathf.Max((c - a).magnitude, (c - b).magnitude));
            int n = Mathf.Clamp(Mathf.CeilToInt(len / (0.5f * v)), 1, 200);
            for (int i = 0; i <= n; i++)
                for (int j = 0; j <= n - i; j++)
                {
                    float u = (float)i / n, w = (float)j / n;
                    Vector3 p = a + (b - a) * u + (c - a) * w;
                    int x = (int)((p.x - _origin.x) / v), y = (int)((p.y - _origin.y) / v), z = (int)((p.z - _origin.z) / v);
                    if (x < 0 || y < 0 || z < 0 || x >= _nx || y >= _ny || z >= _nz) continue;
                    set[(x * _ny + y) * _nz + z] = true;
                    StaticSamples++;
                }
        }

        void BuildSoft()
        {
            _soft.Clear();
            SoftPoints = 0;
            foreach (SoftBodyObject b in Soft) AddBody(b);
            foreach (LayeredTissueBody l in Layered) if (l != null) AddBody(l.Body);
            _softFrame = Time.frameCount;
        }

        void AddBody(SoftBodyObject b)
        {
            if (b == null || b.State == null || !b.isActiveAndEnabled) return;
            int n = b.State.ParticleCount;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = b.GetParticleWorldPosition(i);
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
