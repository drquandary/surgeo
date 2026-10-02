using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Soft body to soft body contact, one way: the particles of this body collide with the surface triangles of other
    /// soft bodies (the others are not pushed back). For a <see cref="LayeredTissueBody"/> the surface is every face it
    /// can draw (skin, the walls of every incision, the outer rim and the bottom), so a body passing through a wound
    /// meets the wound walls; for any other body it is the state's surface. Only the triangles whose bounds touch this
    /// body's bounds (plus a margin) and come within <see cref="Reach"/> of one of its particles are added, as two sided
    /// triangle shapes of a small thickness, every step.
    /// Use: the appendix taken out through the abdominal wall (it slides past the wound walls instead of through them).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Soft Body Surface Contact")]
    public sealed class SoftBodySurfaceContact : MonoBehaviour, ISoftBodyShapeProvider
    {
        [Tooltip("Bodies whose surfaces this body collides with.")]
        public SoftBodyObject[] Others = Array.Empty<SoftBodyObject>();
        [Tooltip("Thickness of the other surfaces' triangles (world metres).")]
        public float Thickness = 0.0005f;
        [Tooltip("Friction of the contact (low: the tissue slides along the other tissue).")]
        public float Friction = 0.1f;
        [Tooltip("Extra margin (world metres) round this body's bounds when picking triangles.")]
        public float Margin = 0.01f;
        [Tooltip("Only triangles within this distance (world metres) of a particle of this body are added (cells of this size).")]
        public float Reach = 0.004f;
        [Tooltip("At most this many triangles per step (the nearest to this body's centre).")]
        public int MaxTriangles = 4096;

        /// <summary>Triangles added at the last step.</summary>
        public int LastTriangleCount { get; private set; }

        public bool ProvidesShapes => isActiveAndEnabled && Others != null && Others.Length > 0;

        private SoftBodyObject _body;
        private readonly Dictionary<int, Topology> _topologies = new Dictionary<int, Topology>();
        private readonly List<int> _scratchSub = new List<int>(4096);
        private readonly List<(float d, Vec3 a, Vec3 b, Vec3 c)> _candidates = new List<(float, Vec3, Vec3, Vec3)>(1024);
        private readonly HashSet<long> _cells = new HashSet<long>();

        private sealed class Topology
        {
            public int Version = int.MinValue;
            public SoftBodyState State;
            public readonly List<int> Triangles = new List<int>(8192);
        }

        private void OnEnable()
        {
            _body = GetComponent<SoftBodyObject>();
            if (_body != null && !_body.ShapeProviders.Contains(this)) _body.ShapeProviders.Add(this);
        }

        private void OnDisable()
        {
            if (_body != null) _body.ShapeProviders.Remove(this);
        }

        public void AppendShapes(SoftBodyObject body, List<CollisionShape> shapes, List<Collider> sources)
        {
            LastTriangleCount = 0;
            if (body == null || body.State == null) return;
            Bounds own = body.WorldBounds;
            own.Expand(2f * Margin);
            Matrix4x4 worldToSim = body.WorldToSim;
            float thickness = Thickness * body.WorldToSimScale;
            Vector3 centre = own.center;
            _candidates.Clear();
            // Cells (size Reach) that hold a particle of this body: a triangle is kept only when its bounds, grown by
            // Reach, touch one of them, so the solver sees the few triangles near the body, not all in its bounds.
            float cell = Mathf.Max(0.001f, Reach);
            float inv = 1f / cell;
            _cells.Clear();
            {
                Vec3[] own3 = body.State.Positions;
                Matrix4x4 simToWorld = body.SimToWorld;
                for (int i = 0; i < body.State.ParticleCount; i++)
                {
                    Vector3 w = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(own3[i]));
                    _cells.Add(Key(Mathf.FloorToInt(w.x * inv), Mathf.FloorToInt(w.y * inv), Mathf.FloorToInt(w.z * inv)));
                }
            }
            foreach (SoftBodyObject other in Others)
            {
                if (other == null || other == body || other.State == null) continue;
                List<int> tris = TrianglesOf(other);
                if (tris == null) continue;
                Vec3[] pos = other.State.Positions;
                int n = other.State.ParticleCount;
                Matrix4x4 otherToWorld = other.SimToWorld;
                for (int k = 0; k + 2 < tris.Count; k += 3)
                {
                    int ia = tris[k], ib = tris[k + 1], ic = tris[k + 2];
                    if (ia >= n || ib >= n || ic >= n) continue;
                    Vector3 a = otherToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[ia]));
                    Vector3 b = otherToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[ib]));
                    Vector3 c = otherToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(pos[ic]));
                    Vector3 min = Vector3.Min(a, Vector3.Min(b, c)), max = Vector3.Max(a, Vector3.Max(b, c));
                    if (max.x < own.min.x || min.x > own.max.x || max.y < own.min.y || min.y > own.max.y || max.z < own.min.z || min.z > own.max.z) continue;
                    if (!NearParticles(min - Vector3.one * cell, max + Vector3.one * cell, inv)) continue;
                    float d = (((a + b + c) * (1f / 3f)) - centre).sqrMagnitude;
                    _candidates.Add((d, CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(a)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(b)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(c))));
                }
            }
            if (_candidates.Count > MaxTriangles) _candidates.Sort((x, y) => x.d.CompareTo(y.d));
            int count = Math.Min(_candidates.Count, Math.Max(0, MaxTriangles));
            int id = GetInstanceID();
            for (int i = 0; i < count; i++)
            {
                var t = _candidates[i];
                shapes.Add(CollisionShape.Triangle(t.a, t.b, t.c, thickness, Friction, id));
                sources.Add(null);
            }
            LastTriangleCount = count;
        }

        private static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>True when a cell in the box holds a particle of this body (a large box is accepted without the test).</summary>
        private bool NearParticles(Vector3 min, Vector3 max, float inv)
        {
            int x0 = Mathf.FloorToInt(min.x * inv), x1 = Mathf.FloorToInt(max.x * inv);
            int y0 = Mathf.FloorToInt(min.y * inv), y1 = Mathf.FloorToInt(max.y * inv);
            int z0 = Mathf.FloorToInt(min.z * inv), z1 = Mathf.FloorToInt(max.z * inv);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 512) return true;
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                        if (_cells.Contains(Key(x, y, z))) return true;
            return false;
        }

        /// <summary>The particle triangles of another body's surface, rebuilt when its topology changed.</summary>
        private List<int> TrianglesOf(SoftBodyObject other)
        {
            int key = other.GetInstanceID();
            if (!_topologies.TryGetValue(key, out Topology topo)) _topologies[key] = topo = new Topology();
            var layered = other.GetComponent<LayeredTissueBody>();
            if (layered != null && layered.Model != null)
            {
                LayeredTissueModel model = layered.Model;
                if (topo.Version != model.Version || !ReferenceEquals(topo.State, other.State))
                {
                    model.BuildRenderTopology(topo.Triangles, _scratchSub, null);
                    topo.Version = model.Version;
                    topo.State = other.State;
                }
                return topo.Triangles;
            }
            SoftBodyState s = other.State;
            if (s.Surface == null) return null;
            if (!ReferenceEquals(topo.State, s) || topo.Version != s.TopologyVersion)
            {
                topo.Triangles.Clear();
                int[] raw = s.Surface.RawTriangles;
                int slots = s.Surface.TriangleSlotCount;
                for (int t = 0; t < slots; t++)
                {
                    if (!s.Surface.IsAlive(t)) continue;
                    topo.Triangles.Add(raw[t * 3]); topo.Triangles.Add(raw[t * 3 + 1]); topo.Triangles.Add(raw[t * 3 + 2]);
                }
                topo.Version = s.TopologyVersion;
                topo.State = s;
            }
            return topo.Triangles;
        }
    }
}
