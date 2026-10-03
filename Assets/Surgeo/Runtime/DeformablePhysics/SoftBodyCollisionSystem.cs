using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Bridge between Unity colliders and the Core collision solver for one body. <see cref="Gather"/> overlaps the
    /// body's world bounds (expanded by the contact radius and one step of travel), turns every collider into
    /// <see cref="CollisionShape"/>s and converts them to simulation space with the body's WorldToSim matrix:
    ///   sphere, capsule, box: exact (world scale applied, uniform assumed for radii);
    ///   convex MeshCollider: the shared mesh's local bounds as an oriented box (documented approximation);
    ///   non convex MeshCollider: up to <see cref="MaxMeshTriangles"/> triangles of the shared mesh nearest the body,
    ///   from a per collider cache of the mesh data (needs a readable mesh), transformed every step.
    /// Friction comes from the collider's physics material (0.6 when none), velocity from the attached rigidbody at
    /// the shape centre, Id is the collider instance id. <see cref="ApplyReactions"/> pushes back on non kinematic
    /// rigidbodies with a penalty force per contact, clamped by <see cref="MaxReactionForce"/>.
    /// Allocation free after warm up: the shape and source lists, the overlap scratch and the triangle caches are reused.
    /// </summary>
    public sealed class SoftBodyCollisionSystem
    {
        public const int MaxMeshTriangles = 512;
        public const float DefaultFriction = 0.6f;

        /// <summary>Reaction force clamp per contact (newtons).</summary>
        public float MaxReactionForce = 50f;
        /// <summary>Fraction of the penetration resolved per step converted to a penalty force.</summary>
        public float ReactionStiffness = 0.2f;
        /// <summary>Extra world space padding of the overlap box.</summary>
        public float OverlapPadding = 0.02f;
        /// <summary>Thickness of mesh collider triangles (world metres); 0 is a two sided sheet.</summary>
        public float MeshTriangleThickness = 0f;

        public int LastOverlapCount { get; private set; }
        public int LastShapeCount { get; private set; }
        public int LastMeshTriangles { get; private set; }

        private readonly SoftBodyObject _body;
        private Collider[] _ownScratch;
        private readonly Dictionary<int, MeshTriangleCache> _meshCaches = new Dictionary<int, MeshTriangleCache>();
        private readonly List<int> _candidateTriangles = new List<int>(1024);
        private float[] _candidateDistances = new float[1024];
        private int[] _candidateOrder = new int[1024];

        private sealed class MeshTriangleCache
        {
            public Mesh Mesh;
            public Vector3[] Vertices;
            public int[] Triangles;
            public Vector3[] Centroids;
            public bool Readable;
            public int TriangleCount => Triangles.Length / 3;
        }

        public SoftBodyCollisionSystem(SoftBodyObject body)
        {
            _body = body ?? throw new ArgumentNullException(nameof(body));
        }

        // ------------------------------------------------------------------ gather

        /// <summary>
        /// Fills shapes (simulation space) and sources (one Collider per shape, parallel) from the colliders overlapping the
        /// body. Returns the shape count. scratch may be null; when the overlap fills it completely an internal, larger
        /// scratch is used from then on.
        /// </summary>
        public int Gather(LayerMask layers, Collider[] scratch, List<CollisionShape> shapes, List<Collider> sources)
        {
            shapes.Clear();
            sources.Clear();
            LastMeshTriangles = 0;
            var state = _body.State;
            if (state == null) { LastOverlapCount = 0; LastShapeCount = 0; return 0; }

            Bounds world = _body.WorldBounds;
            float simToWorld = _body.SimToWorldScale;
            float pad = (state.ParticleRadius + _body.CollisionMargin) * simToWorld + OverlapPadding;
            pad += _body.MaxVelocity * simToWorld * Time.fixedDeltaTime;
            world.Expand(pad * 2f);

            if (_ownScratch != null) scratch = _ownScratch;
            if (scratch == null || scratch.Length == 0) scratch = _ownScratch = new Collider[64];
            int count;
            while (true)
            {
                count = Physics.OverlapBoxNonAlloc(world.center, world.extents, scratch, Quaternion.identity, layers, QueryTriggerInteraction.Ignore);
                if (count < scratch.Length) break;
                scratch = _ownScratch = new Collider[scratch.Length * 2];
            }
            LastOverlapCount = count;

            Matrix4x4 worldToSim = _body.WorldToSim;
            Quaternion worldToSimRotation = _body.WorldToSimRotation;
            float worldToSimScale = _body.WorldToSimScale;
            Transform bodyTransform = _body.transform;

            for (int i = 0; i < count; i++)
            {
                Collider c = scratch[i];
                scratch[i] = null;
                if (c == null || !c.enabled) continue;
                if (_body.IgnoredColliders.Count > 0 && _body.IgnoredColliders.Contains(c)) continue;
                Transform ct = c.transform;
                if (ct == bodyTransform || ct.IsChildOf(bodyTransform)) continue;
                AppendShapes(c, shapes, sources, worldToSim, worldToSimRotation, worldToSimScale, world);
            }
            LastShapeCount = shapes.Count;
            return shapes.Count;
        }

        private void AppendShapes(Collider c, List<CollisionShape> shapes, List<Collider> sources, Matrix4x4 worldToSim, Quaternion worldToSimRotation, float worldToSimScale, Bounds bodyWorldBounds)
        {
            float friction = DefaultFriction;
            var material = c.sharedMaterial;
            if (material != null) friction = material.dynamicFriction;
            int id = c.GetInstanceID();
            Rigidbody rb = c.attachedRigidbody;
            Transform t = c.transform;
            Vector3 lossy = t.lossyScale;
            Vector3 absScale = new Vector3(Mathf.Abs(lossy.x), Mathf.Abs(lossy.y), Mathf.Abs(lossy.z));

            switch (c)
            {
                case SphereCollider sphere:
                    {
                        Vector3 centerW = t.TransformPoint(sphere.center);
                        float radiusW = sphere.radius * Mathf.Max(absScale.x, Mathf.Max(absScale.y, absScale.z));
                        var s = CollisionShape.Sphere(CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(centerW)), radiusW * worldToSimScale, friction, id);
                        FillVelocity(ref s, rb, centerW, worldToSim, worldToSimRotation);
                        shapes.Add(s); sources.Add(c);
                        break;
                    }
                case CapsuleCollider capsule:
                    {
                        Vector3 centerW = t.TransformPoint(capsule.center);
                        int dir = Mathf.Clamp(capsule.direction, 0, 2);
                        Vector3 axisLocal = dir == 0 ? Vector3.right : (dir == 1 ? Vector3.up : Vector3.forward);
                        float axisScale = dir == 0 ? absScale.x : (dir == 1 ? absScale.y : absScale.z);
                        float radialScale = dir == 0 ? Mathf.Max(absScale.y, absScale.z) : (dir == 1 ? Mathf.Max(absScale.x, absScale.z) : Mathf.Max(absScale.x, absScale.y));
                        float radiusW = capsule.radius * radialScale;
                        float halfW = Mathf.Max(0f, capsule.height * axisScale * 0.5f - radiusW);
                        Vector3 axisW = t.TransformDirection(axisLocal).normalized;
                        Vector3 p0 = centerW - axisW * halfW, p1 = centerW + axisW * halfW;
                        var s = CollisionShape.Capsule(CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(p0)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(p1)), radiusW * worldToSimScale, friction, id);
                        FillVelocity(ref s, rb, p0, worldToSim, worldToSimRotation);
                        shapes.Add(s); sources.Add(c);
                        break;
                    }
                case BoxCollider box:
                    {
                        Vector3 centerW = t.TransformPoint(box.center);
                        Vector3 he = Vector3.Scale(box.size * 0.5f, absScale);
                        AddBox(shapes, sources, c, centerW, t.rotation, he, friction, id, rb, worldToSim, worldToSimRotation, worldToSimScale);
                        break;
                    }
                case MeshCollider meshCollider:
                    {
                        Mesh mesh = meshCollider.sharedMesh;
                        if (mesh == null) break;
                        if (meshCollider.convex)
                        {
                            Bounds lb = mesh.bounds;
                            Vector3 centerW = t.TransformPoint(lb.center);
                            Vector3 he = Vector3.Scale(lb.extents, absScale);
                            AddBox(shapes, sources, c, centerW, t.rotation, he, friction, id, rb, worldToSim, worldToSimRotation, worldToSimScale);
                        }
                        else AddMeshTriangles(meshCollider, mesh, shapes, sources, friction, id, rb, worldToSim, worldToSimRotation, worldToSimScale, bodyWorldBounds);
                        break;
                    }
                default:
                    {
                        // Terrains are not sampled; place a box or mesh collider under the operating table instead.
                        // Matched by name: the TerrainCollider type lives in the optional Terrain Physics module, and
                        // naming it here made the whole Runtime assembly fail to compile in projects without it.
                        if (c.GetType().Name == "TerrainCollider") break;
                        // Unknown collider type: its world AABB as a box.
                        Bounds wb = c.bounds;
                        AddBox(shapes, sources, c, wb.center, Quaternion.identity, wb.extents, friction, id, rb, worldToSim, worldToSimRotation, worldToSimScale);
                        break;
                    }
            }
        }

        private void AddBox(List<CollisionShape> shapes, List<Collider> sources, Collider c, Vector3 centerW, Quaternion rotationW, Vector3 halfExtentsW, float friction, int id, Rigidbody rb,
            Matrix4x4 worldToSim, Quaternion worldToSimRotation, float worldToSimScale)
        {
            Quat rot = CoreConvert.ToQuat((worldToSimRotation * rotationW).normalized);
            var s = CollisionShape.Box(CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(centerW)), rot, CoreConvert.ToVec3(halfExtentsW * worldToSimScale), friction, id);
            FillVelocity(ref s, rb, centerW, worldToSim, worldToSimRotation);
            shapes.Add(s); sources.Add(c);
        }

        private void AddMeshTriangles(MeshCollider collider, Mesh mesh, List<CollisionShape> shapes, List<Collider> sources, float friction, int id, Rigidbody rb,
            Matrix4x4 worldToSim, Quaternion worldToSimRotation, float worldToSimScale, Bounds bodyWorldBounds)
        {
            MeshTriangleCache cache = GetCache(collider, mesh);
            if (cache == null || !cache.Readable) return;
            Transform t = collider.transform;
            Matrix4x4 localToWorld = t.localToWorldMatrix;
            Matrix4x4 worldToLocal = t.worldToLocalMatrix;

            // Body bounds in the collider's local space (AABB of the transformed corners).
            Vector3 bmin = bodyWorldBounds.min, bmax = bodyWorldBounds.max;
            Vector3 lmin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), lmax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            for (int k = 0; k < 8; k++)
            {
                Vector3 corner = new Vector3((k & 1) == 0 ? bmin.x : bmax.x, (k & 2) == 0 ? bmin.y : bmax.y, (k & 4) == 0 ? bmin.z : bmax.z);
                Vector3 l = worldToLocal.MultiplyPoint3x4(corner);
                lmin = Vector3.Min(lmin, l); lmax = Vector3.Max(lmax, l);
            }
            Vector3 lcenter = (lmin + lmax) * 0.5f;
            // A triangle whose centroid lies within the local box expanded by the largest edge length can still touch the body.
            float expand = (lmax - lmin).magnitude * 0.25f + 1e-3f;
            lmin -= new Vector3(expand, expand, expand); lmax += new Vector3(expand, expand, expand);

            _candidateTriangles.Clear();
            Vector3[] centroids = cache.Centroids;
            int triCount = cache.TriangleCount;
            for (int tri = 0; tri < triCount; tri++)
            {
                Vector3 cen = centroids[tri];
                if (cen.x < lmin.x || cen.x > lmax.x || cen.y < lmin.y || cen.y > lmax.y || cen.z < lmin.z || cen.z > lmax.z) continue;
                _candidateTriangles.Add(tri);
            }
            int n = _candidateTriangles.Count;
            if (n == 0) return;
            if (n > MaxMeshTriangles)
            {
                // Keep the MaxMeshTriangles nearest centroids (Array.Sort on primitive keys does not allocate).
                if (_candidateDistances.Length < n) { _candidateDistances = new float[Math.Max(n, _candidateDistances.Length * 2)]; _candidateOrder = new int[_candidateDistances.Length]; }
                for (int k = 0; k < n; k++)
                {
                    _candidateDistances[k] = (centroids[_candidateTriangles[k]] - lcenter).sqrMagnitude;
                    _candidateOrder[k] = _candidateTriangles[k];
                }
                Array.Sort(_candidateDistances, _candidateOrder, 0, n);
                _candidateTriangles.Clear();
                for (int k = 0; k < MaxMeshTriangles; k++) _candidateTriangles.Add(_candidateOrder[k]);
                n = MaxMeshTriangles;
            }

            Vector3[] verts = cache.Vertices;
            int[] tris = cache.Triangles;
            float thickness = MeshTriangleThickness * worldToSimScale;
            Vector3 velocitySample = bodyWorldBounds.center;
            for (int k = 0; k < n; k++)
            {
                int tri = _candidateTriangles[k] * 3;
                Vector3 a = localToWorld.MultiplyPoint3x4(verts[tris[tri]]);
                Vector3 b = localToWorld.MultiplyPoint3x4(verts[tris[tri + 1]]);
                Vector3 cc = localToWorld.MultiplyPoint3x4(verts[tris[tri + 2]]);
                var s = CollisionShape.Triangle(CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(a)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(b)), CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(cc)), thickness, friction, id);
                FillVelocity(ref s, rb, a, worldToSim, worldToSimRotation);
                shapes.Add(s); sources.Add(collider);
            }
            LastMeshTriangles += n;
        }

        private MeshTriangleCache GetCache(MeshCollider collider, Mesh mesh)
        {
            int key = collider.GetInstanceID();
            if (_meshCaches.TryGetValue(key, out MeshTriangleCache cache) && cache.Mesh == mesh) return cache;
            cache = new MeshTriangleCache { Mesh = mesh, Readable = mesh.isReadable };
            if (!cache.Readable)
            {
                Debug.LogWarning("Surgeo: mesh collider '" + collider.name + "' uses a non readable mesh; soft bodies will ignore it. Enable Read/Write on the mesh or use a convex collider.", collider);
                cache.Vertices = Array.Empty<Vector3>();
                cache.Triangles = Array.Empty<int>();
                cache.Centroids = Array.Empty<Vector3>();
            }
            else
            {
                cache.Vertices = mesh.vertices;
                cache.Triangles = mesh.triangles;
                int n = cache.Triangles.Length / 3;
                cache.Centroids = new Vector3[n];
                for (int t = 0; t < n; t++)
                    cache.Centroids[t] = (cache.Vertices[cache.Triangles[t * 3]] + cache.Vertices[cache.Triangles[t * 3 + 1]] + cache.Vertices[cache.Triangles[t * 3 + 2]]) * (1f / 3f);
            }
            _meshCaches[key] = cache;
            return cache;
        }

        private static void FillVelocity(ref CollisionShape s, Rigidbody rb, Vector3 sampleWorld, Matrix4x4 worldToSim, Quaternion worldToSimRotation)
        {
            if (rb == null) return;
            Vector3 v = rb.GetPointVelocity(sampleWorld);
            s.Velocity = CoreConvert.ToVec3(worldToSim.MultiplyVector(v));
            s.AngularVelocity = CoreConvert.ToVec3(worldToSimRotation * rb.angularVelocity);
        }

        // ------------------------------------------------------------------ reactions

        /// <summary>
        /// For every contact against a non kinematic rigidbody: F = depth * stiffness * particleMass / dt^2 along the contact
        /// normal (clamped to MaxReactionForce), applied at the contact point with AddForceAtPosition in world space.
        /// </summary>
        public void ApplyReactions(List<ContactRecord> contacts, List<Collider> sources, float dt)
        {
            var state = _body.State;
            if (state == null || contacts == null || sources == null || dt <= 0f) return;
            Matrix4x4 simToWorld = _body.SimToWorld;
            float simToWorldScale = _body.SimToWorldScale;
            float invDt2 = 1f / (dt * dt);
            for (int i = 0; i < contacts.Count; i++)
            {
                ContactRecord c = contacts[i];
                if (c.ShapeIndex < 0 || c.ShapeIndex >= sources.Count) continue;
                Collider col = sources[c.ShapeIndex];
                if (col == null) continue;
                Rigidbody rb = col.attachedRigidbody;
                if (rb == null || rb.isKinematic) continue;
                if (c.Particle < 0 || c.Particle >= state.ParticleCount) continue;
                float invMass = state.InvMass[c.Particle];
                if (invMass <= 0f) continue;
                float mass = 1f / invMass;
                Vector3 normalW = simToWorld.MultiplyVector(CoreConvert.ToVector3(c.Normal));
                float nl = normalW.magnitude;
                if (nl < 1e-8f) continue;
                normalW /= nl;
                float depthW = c.Depth * simToWorldScale;
                float force = Mathf.Min(MaxReactionForce, depthW * ReactionStiffness * mass * invDt2);
                if (force <= 0f) continue;
                Vector3 pointW = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(c.Point));
                rb.AddForceAtPosition(-normalW * force, pointW, ForceMode.Force);
            }
        }

        /// <summary>Drops cached mesh data (call when scene colliders were destroyed or replaced).</summary>
        public void ClearCaches() => _meshCaches.Clear();
    }
}
