using System;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Draws a <see cref="VolumetricOrganBody"/> through <see cref="VolumetricOrganRender"/>: the organ's outer surface
    /// (the capsule, submesh 0) and the cut surfaces (submesh 1), embedded in the tetrahedron copies. Materials go in the
    /// MeshRenderer in that order. The topology is uploaded when the model changes (a cut); positions and normals every
    /// frame. UV channel 2 holds each vertex's rest position and channel 3 its rest normal (mesh local space), which the
    /// Surgeo/Tissue shader maps its textures on.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed partial class VolumetricOrganRenderer : MonoBehaviour
    {
        [Tooltip("Subdivision of each boundary face of the tetrahedral mesh (2: 16 triangles per face).")]
        public int SubdivisionLevel = 2;
        public bool BatchedMeshUpload = true;
        private bool _batched;

        public Mesh Mesh => _mesh;
        public VolumetricOrganRender Render => _render;
        public int VertexCount => _render != null ? _render.VertexCount : 0;
        public double LastSyncMilliseconds { get; private set; }
        public double MaxSyncMilliseconds { get; private set; }
        public double LastUpdateMilliseconds { get; private set; }
        /// <summary>Upload of a changed topology to the mesh (after a cut), ms.</summary>
        public double LastUploadMilliseconds { get; private set; }
        public double MaxUploadMilliseconds { get; private set; }
        public int TriangleCount(int subMesh) => _render == null ? 0 : subMesh == 0 ? _render.OuterTriangles.Count / 3 : subMesh == 1 ? _render.CutTriangles.Count / 3 : 0;

        private VolumetricOrganBody _organ;
        private VolumetricOrganRender _render;
        private Mesh _mesh;
        private int _modelVersion = int.MinValue;
        private int _renderVersion = int.MinValue;
        private readonly System.Diagnostics.Stopwatch _clock = new System.Diagnostics.Stopwatch();

        private const MeshUpdateFlags Flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontResetBoneBounds;

        /// <summary>Connects the renderer to a built organ (VolumetricOrganBody.Build calls this).</summary>
        public void Bind(VolumetricOrganBody organ, MeshData detail = null)
        {
            _batched=BatchedMeshUpload && !SurgeoCommandLine.Has("-surgeo-reference-mesh-upload");
            _organ = organ;
            // MarkDynamic buffers are refreshed from Unity's CPU copy. A compute-owned stream must start on
            // a mesh that has never been marked dynamic, including when GPU drawing is enabled after a build.
            if (_mesh != null && (GpuDeformation || SurgeoCommandLine.Has("-surgeo-gpu-deformation")))
            {
                DisposeGpuDrawing();
                if(Application.isPlaying) Destroy(_mesh); else DestroyImmediate(_mesh);
                _mesh=null;
            }
            if (_mesh == null)
            {
                _mesh = new Mesh { name = name + "_organ" };
                _mesh.indexFormat = IndexFormat.UInt32;
            }
            ConfigureGpuDrawing();
            if(!_gpu) _mesh.MarkDynamic();
            GetComponent<MeshFilter>().sharedMesh = _mesh;
            _render = new VolumetricOrganRender(organ.Model, detail) { SubdivisionLevel = SubdivisionLevel };
            _render.RebuildAll();
            _render.Assemble();
            _modelVersion = organ.Model.Version;
            _renderVersion = int.MinValue;
            Refresh();
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { Refresh(); }
            finally { Surgeo.Runtime.FrameCost.End("Script VolumetricOrganRenderer LateUpdate", fcStart); }
        }

        /// <summary>Takes in the cuts since the last frame, then updates positions and normals.</summary>
        public void Refresh()
        {
            if (_organ == null || _organ.Model == null || _organ.Body == null || _organ.Body.State == null || _render == null) return;
            if (_organ.Model.Version != _modelVersion)
            {
                if(_organ.BackgroundCuttingActive) _modelVersion=_organ.Model.Version;
                else
                {
                _clock.Restart();
                using (CutProfiling.Measure(CutPhase.DrawSync))
                {
                    if (_render.Sync())
                        using (CutProfiling.Measure(CutPhase.DrawAssemble)) _render.Assemble();
                }
                _modelVersion = _organ.Model.Version;
                LastSyncMilliseconds = _clock.Elapsed.TotalMilliseconds;
                MaxSyncMilliseconds = Math.Max(MaxSyncMilliseconds, LastSyncMilliseconds);
                }
            }
            if (_render.Version != _renderVersion)
            {
                _clock.Restart();
                UploadTopology();
                LastUploadMilliseconds = _clock.Elapsed.TotalMilliseconds;
                MaxUploadMilliseconds = Math.Max(MaxUploadMilliseconds, LastUploadMilliseconds);
                // UploadTopology already evaluated and uploaded the current positions and normals.
                // Running those jobs again in the same frame doubled the work on cutting frames.
                LastUpdateMilliseconds = 0;
                return;
            }
            UpdatePositions();
        }

        private Matrix4x4 SimToLocal => transform.worldToLocalMatrix * _organ.Body.SimToWorld;

        private void UploadTopology()
        {
            if(_batched) { UploadBatchedTopology(); return; }
            using var profile = CutProfiling.Measure(CutPhase.DrawTopology);
            CutProfiling.Count(CutCounter.TopologyUploads);
            int n = _render.VertexCount;
            UploadJobData();
            var restProfile = CutProfiling.Measure(CutPhase.DrawRestJob);
            // Rest data (texture mapping) in local space, in Burst.
            Grow(ref _restPos, n);
            Grow(ref _restLocalN, n);
            Grow(ref _restNormalLocalN, n);
            Grow(ref _uv0N, n);
            Grow(ref _restZN, n);
            NativeArray<Vec3>.Copy(_render.RestPositions, 0, _restPos, 0, n);
            Matrix4x4 m = SimToLocal;
            Matrix4x4 mn = m.inverse.transpose;
            JobHandle h = new VolumetricOrganRenderJobs.RestJob
            {
                RestPositions = _restPos, RestNormals = _restNormalsSim,
                ToLocal = new Mat3(m.m00, m.m01, m.m02, m.m10, m.m11, m.m12, m.m20, m.m21, m.m22), ToLocalOffset = new Vec3(m.m03, m.m13, m.m23),
                NormalToLocal = new Mat3(mn.m00, mn.m01, mn.m02, mn.m10, mn.m11, mn.m12, mn.m20, mn.m21, mn.m22),
                RestLocal = _restLocalN, RestNormalLocal = _restNormalLocalN, Uv0 = _uv0N, RestZ = _restZN
            }.Schedule(n, 512);
            h.Complete();
            restProfile.Dispose();
            _mesh.Clear();
            RunJobs();
            var writeProfile = CutProfiling.Measure(CutPhase.DrawMeshWrite);
            _mesh.SetVertices(_outVertices, 0, n, Flags);
            _mesh.SetNormals(_outNormals, 0, n, Flags);
            _mesh.SetUVs(0, _uv0N, 0, n, Flags);
            _mesh.SetUVs(SoftBodyRenderer.RestPositionUVChannel, _restLocalN, 0, n, Flags);
            _mesh.SetUVs(SoftBodyRenderer.RestNormalUVChannel, _restNormalLocalN, 0, n, Flags);
            _mesh.SetUVs(SoftBodyRenderer.RestZUVChannel, _restZN, 0, n, Flags);
            _mesh.subMeshCount = 2;
            _mesh.SetTriangles(_render.OuterTriangles, 0, false, 0);
            _mesh.SetTriangles(_render.CutTriangles, 1, false, 0);
            writeProfile.Dispose();
            CutProfiling.Count(CutCounter.EstimatedMeshBytes, 56L * n + 4L * (_render.OuterTriangles.Count + _render.CutTriangles.Count));
            using (CutProfiling.Measure(CutPhase.DrawBounds)) _mesh.RecalculateBounds();
            _renderVersion = _render.Version;
            _organ.PreparedSurfaceUploaded();
        }

        internal void PreparedSurfaceCommitted()
        {
            _modelVersion=_organ.Model.Version;
            LastSyncMilliseconds=0;
        }

        private NativeArray<Vec3> _restPos;
        private NativeArray<Vector3> _restLocalN, _restNormalLocalN;
        private NativeArray<Vector2> _uv0N, _restZN;

        private void UpdatePositions()
        {
            using var profile = CutProfiling.Measure(CutPhase.DrawUpdate);
            _clock.Restart();
            if(_gpu)
            {
                RunGpuDrawing();
                LastUpdateMilliseconds=_clock.Elapsed.TotalMilliseconds;
                return;
            }
            RunJobs();
            int n = _render.VertexCount;
            using (CutProfiling.Measure(CutPhase.DrawMeshWrite))
            {
                if(_batched) _mesh.SetVertexBufferData(_deformedVertices,0,0,n,0,Flags);
                else { _mesh.SetVertices(_outVertices, 0, n, Flags); _mesh.SetNormals(_outNormals, 0, n, Flags); }
            }
            CutProfiling.Count(CutCounter.EstimatedMeshBytes, 24L * n);
            using (CutProfiling.Measure(CutPhase.DrawBounds))
            { if(_batched) _mesh.bounds=_computedBounds; else _mesh.RecalculateBounds(); }
            LastUpdateMilliseconds = _clock.Elapsed.TotalMilliseconds;
        }

        // ------------------------------------------------------------------ Burst evaluation (see VolumetricOrganRenderJobs)

        private NativeArray<Vec3> _positions;
        private NativeArray<int> _copyParticles, _used, _start, _copyList, _particles, _vertexCopy, _cutTriangles;
        private NativeArray<Mat3> _dmInv, _fInvT, _particleF;
        private NativeArray<float> _copyWeight, _weights;
        private NativeArray<Vec3> _restNormalsSim;
        private NativeArray<Vector3> _outVertices, _outNormals;
        private int _usedCount, _cutIndexCount;

        private static void Grow<T>(ref NativeArray<T> a, int n) where T : struct
        {
            if (a.IsCreated && a.Length >= n) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(16, n + n / 4), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        /// <summary>Copies, particle lists and vertex bindings into native arrays (when the drawn topology changed).</summary>
        private void UploadJobData()
        {
            if(_batched) { UploadBatchedJobData(); return; }
            using var profile = CutProfiling.Measure(CutPhase.DrawJobData);
            int nc = _render.CopyCount, nv = _render.VertexCount;
            Grow(ref _copyParticles, 4 * nc);
            Grow(ref _dmInv, nc);
            Grow(ref _copyWeight, nc);
            Grow(ref _fInvT, nc);
            int maxParticle = 0;
            for (int c = 0; c < nc; c++)
            {
                bool live = _render.CopyRef[c].IsValid;
                for (int k = 0; k < 4; k++)
                {
                    int p = _render.CopyParticles[4 * c + k];
                    _copyParticles[4 * c + k] = live ? p : 0;
                    if (live) maxParticle = Math.Max(maxParticle, p);
                }
                _dmInv[c] = _render.CopyDmInv[c];
                _copyWeight[c] = live ? _render.CopyRef[c].Frac : 0f;
            }
            // Particle -> copies (CSR over the particles the drawing uses).
            int np = maxParticle + 1;
            if (_count.Length < np + 1) _count = new int[np + np / 2 + 1];
            Array.Clear(_count, 0, np + 1);
            int entries = 0;
            for (int c = 0; c < nc; c++)
                if (_render.CopyRef[c].IsValid)
                    for (int k = 0; k < 4; k++) { _count[_render.CopyParticles[4 * c + k]]++; entries++; }
            _usedCount = 0;
            for (int p = 0; p < np; p++) if (_count[p] > 0) _usedCount++;
            Grow(ref _used, _usedCount);
            Grow(ref _start, _usedCount + 1);
            Grow(ref _copyList, entries);
            if (_slot.Length < np) _slot = new int[np + np / 2];
            int u = 0, at = 0;
            for (int p = 0; p < np; p++)
            {
                if (_count[p] == 0) continue;
                _used[u] = p;
                _start[u] = at;
                _slot[p] = at;
                at += _count[p];
                u++;
            }
            _start[_usedCount] = at;
            for (int c = 0; c < nc; c++)
                if (_render.CopyRef[c].IsValid)
                    for (int k = 0; k < 4; k++) { int p = _render.CopyParticles[4 * c + k]; _copyList[_slot[p]++] = c; }
            Grow(ref _particleF, np);
            // Vertices.
            Grow(ref _particles, 4 * nv);
            Grow(ref _weights, 4 * nv);
            Grow(ref _restNormalsSim, nv);
            Grow(ref _vertexCopy, nv);
            Grow(ref _outVertices, nv);
            Grow(ref _outNormals, nv);
            NativeArray<int>.Copy(_render.Particles, 0, _particles, 0, 4 * nv);
            NativeArray<float>.Copy(_render.Weights, 0, _weights, 0, 4 * nv);
            NativeArray<Vec3>.Copy(_render.RestNormals, 0, _restNormalsSim, 0, nv);
            NativeArray<int>.Copy(_render.VertexCopy, 0, _vertexCopy, 0, nv);
            _cutIndexCount = _render.CutTriangles.Count;
            Grow(ref _cutTriangles, _cutIndexCount);
            for (int i = 0; i < _cutIndexCount; i++) _cutTriangles[i] = _render.CutTriangles[i];
        }

        private int[] _count = Array.Empty<int>(), _slot = Array.Empty<int>();

        /// <summary>Evaluates the drawing for the current particle positions (Burst, in parallel).</summary>
        private void RunJobs()
        {
            if(_batched) { RunBatchedJobs(); return; }
            using var profile = CutProfiling.Measure(CutPhase.DrawDeform);
            SoftBodyState s = _organ.Body.State;
            int count = s.ParticleCount;
            Grow(ref _positions, count);
            NativeArray<Vec3>.Copy(s.Positions, 0, _positions, 0, count);
            Matrix4x4 m = SimToLocal;
            Matrix4x4 mn = m.inverse.transpose;
            var toLocal = new Mat3(m.m00, m.m01, m.m02, m.m10, m.m11, m.m12, m.m20, m.m21, m.m22);
            var toLocalOffset = new Vec3(m.m03, m.m13, m.m23);
            var normalToLocal = new Mat3(mn.m00, mn.m01, mn.m02, mn.m10, mn.m11, mn.m12, mn.m20, mn.m21, mn.m22);
            int nc = _render.CopyCount, nv = _render.VertexCount;
            JobHandle h = new VolumetricOrganRenderJobs.CopyJob
            {
                Positions = _positions, CopyParticles = _copyParticles, DmInv = _dmInv, CopyWeight = _copyWeight, FInvT = _fInvT
            }.Schedule(nc, 256);
            h = new VolumetricOrganRenderJobs.ParticleJob
            {
                Used = _used, Start = _start, CopyList = _copyList, CopyWeight = _copyWeight, FInvT = _fInvT, ParticleF = _particleF
            }.Schedule(_usedCount, 256, h);
            h = new VolumetricOrganRenderJobs.VertexJob
            {
                Positions = _positions, Particles = _particles, Weights = _weights, RestNormals = _restNormalsSim, VertexCopy = _vertexCopy,
                FInvT = _fInvT, ParticleF = _particleF, ToLocal = toLocal, ToLocalOffset = toLocalOffset, NormalToLocal = normalToLocal,
                OutVertices = _outVertices, OutNormals = _outNormals
            }.Schedule(nv, 512, h);
            h = new VolumetricOrganRenderJobs.CutNormalJob
            {
                CutTriangles = _cutTriangles, CutIndexCount = _cutIndexCount, Vertices = _outVertices, Normals = _outNormals
            }.Schedule(h);
            h.Complete();
        }

        private void DisposeJobData()
        {
            DisposeGpuDrawing();
            DisposeBatchedData();
            void D<T>(ref NativeArray<T> a) where T : struct { if (a.IsCreated) a.Dispose(); a = default; }
            D(ref _positions); D(ref _copyParticles); D(ref _used); D(ref _start); D(ref _copyList); D(ref _particles); D(ref _vertexCopy);
            D(ref _cutTriangles); D(ref _dmInv); D(ref _fInvT); D(ref _particleF); D(ref _copyWeight); D(ref _weights); D(ref _restNormalsSim);
            D(ref _outVertices); D(ref _outNormals); D(ref _restPos); D(ref _restLocalN); D(ref _restNormalLocalN); D(ref _uv0N); D(ref _restZN);
        }

        private void OnDestroy()
        {
            DisposeJobData();
            if (_mesh != null)
            {
                if (Application.isPlaying) Destroy(_mesh); else DestroyImmediate(_mesh);
                _mesh = null;
            }
        }
    }
}
