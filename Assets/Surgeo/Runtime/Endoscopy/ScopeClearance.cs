using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// How far a point inside the body is from the nearest tissue surface, for keeping the laparoscope's lens clear of
    /// the wall and the organs (a real camera assistant keeps the lens a few centimetres off the tissue, or the picture
    /// fogs, smears and burns out) and for checking that the lens sees its target. The surfaces are the vertices of the
    /// static meshes (the lining of the cavity, the organs; in world space, put in a uniform grid of Cell metres, made
    /// again when Invalidate is called, for example after the abdomen filled) and the particles of the soft bodies
    /// (put in their own grid once per frame). Distances are to the nearest vertex or particle, so they are about the
    /// mesh's spacing too long on coarse meshes; use them with margins of a centimetre or more.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Scope Clearance")]
    public sealed class ScopeClearance : MonoBehaviour
    {
        public List<MeshFilter> Static = new List<MeshFilter>();
        public List<SoftBodyObject> Soft = new List<SoftBodyObject>();
        public List<LayeredTissueBody> Layered = new List<LayeredTissueBody>();
        public float Cell = 0.01f;

        readonly Dictionary<long, List<Vector3>> _static = new Dictionary<long, List<Vector3>>();
        readonly Dictionary<long, List<Vector3>> _soft = new Dictionary<long, List<Vector3>>();
        bool _staticBuilt;
        int _softFrame = -1;
        readonly List<Vector3> _scratch = new List<Vector3>(4096);

        public int StaticPoints { get; private set; }
        public int SoftPoints { get; private set; }

        /// <summary>The static surfaces moved (the wall rose, the bowel slid): the grid is made again on the next query.</summary>
        public void Invalidate() => _staticBuilt = false;

        long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        void Add(Dictionary<long, List<Vector3>> grid, Vector3 p)
        {
            long k = Key(Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell), Mathf.FloorToInt(p.z / Cell));
            if (!grid.TryGetValue(k, out List<Vector3> list)) grid[k] = list = new List<Vector3>(8);
            list.Add(p);
        }

        void BuildStatic()
        {
            _static.Clear();
            StaticPoints = 0;
            var v = new List<Vector3>();
            foreach (MeshFilter f in Static)
            {
                if (f == null || f.sharedMesh == null || !f.gameObject.activeInHierarchy) continue;
                Mesh m = f.sharedMesh;
                if (!m.isReadable) continue;
                m.GetVertices(v);
                Matrix4x4 w = f.transform.localToWorldMatrix;
                foreach (Vector3 p in v) { Add(_static, w.MultiplyPoint3x4(p)); StaticPoints++; }
            }
            _staticBuilt = true;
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
            for (int i = 0; i < n; i++) { Add(_soft, b.GetParticleWorldPosition(i)); SoftPoints++; }
        }

        void Ensure()
        {
            if (!_staticBuilt) BuildStatic();
            if (_softFrame != Time.frameCount) BuildSoft();
        }

        static float Nearest(Dictionary<long, List<Vector3>> grid, Vector3 p, float max, float cell, System.Func<int, int, int, long> key)
        {
            float best = max * max;
            int r = Mathf.CeilToInt(max / cell);
            int cx = Mathf.FloorToInt(p.x / cell), cy = Mathf.FloorToInt(p.y / cell), cz = Mathf.FloorToInt(p.z / cell);
            for (int x = cx - r; x <= cx + r; x++)
                for (int y = cy - r; y <= cy + r; y++)
                    for (int z = cz - r; z <= cz + r; z++)
                    {
                        if (!grid.TryGetValue(key(x, y, z), out List<Vector3> list)) continue;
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
            float a = Nearest(_static, p, max, Cell, Key);
            float b = Nearest(_soft, p, Mathf.Min(max, a), Cell, Key);
            return Mathf.Min(a, b);
        }

        /// <summary>
        /// True when the segment from the lens to the target keeps at least margin (m) from every surface, except within
        /// near (m) of the target (the target itself is a surface).
        /// </summary>
        public bool Sees(Vector3 lens, Vector3 target, float margin, float near)
        {
            Vector3 d = target - lens;
            float length = d.magnitude;
            if (length <= near) return true;
            Vector3 dir = d / length;
            for (float s = 0f; s < length - near; s += Mathf.Max(0.003f, margin * 0.75f))
                if (Distance(lens + dir * s, margin) < margin) return false;
            return true;
        }
    }
}
