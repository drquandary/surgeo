using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Pushes the deformed render mesh into a UnityEngine.Mesh every step. Owns the scratch arrays (Vec3 sim space
    /// positions and normals, Vector3 mesh local positions and normals, per submesh index lists) so a step allocates
    /// nothing. Positions come from <see cref="RenderMeshBinder.Apply"/> over the live <see cref="RenderMeshState"/>
    /// (the render topology cutting edits in place); indices are rebuilt only when that state's Version changed
    /// (a cut) or when the caller asks (a tear), through <see cref="RebuildTopology"/>.
    /// Sim space to mesh local space is the inverse of the asset's SourceToSimulation (a uniform scale, so normals
    /// are copied as they are). The index format switches to 32 bit when the vertex count passes 65535.
    ///
    /// Texture coordinates for materials: UV channel 2 holds each vertex's rest (undeformed) position and channel 3
    /// its rest normal, both in mesh local space. They are the same binding evaluated on the particle rest positions,
    /// so they are recomputed after every cut (new vertices included) and never change while the body deforms. The
    /// Surgeo/Tissue shader maps its textures in this rest space, so the texture stays on the tissue instead of
    /// sliding over it when the tissue is stretched or moved. BodyParts3D models have no UVs of their own.
    /// </summary>
    public sealed class SoftBodyRenderer
    {
        private readonly RenderMeshState _render;
        private readonly Mesh _mesh;
        private readonly Matrix4x4 _simToLocal;
        private Vec3[] _simPositions = Array.Empty<Vec3>();
        private Vec3[] _simNormals = Array.Empty<Vec3>();
        private Vector3[] _vertices = Array.Empty<Vector3>();
        private Vector3[] _normals = Array.Empty<Vector3>();
        private Vector2[] _uvs = Array.Empty<Vector2>();
        private Vec3[] _restSim = Array.Empty<Vec3>();
        private Vec3[] _restSimNormals = Array.Empty<Vec3>();
        private Vector3[] _restLocal = Array.Empty<Vector3>();
        private Vector3[] _restNormalsLocal = Array.Empty<Vector3>();
        private Vector2[] _restZ = Array.Empty<Vector2>();
        private Vec3[] _normalDelta = Array.Empty<Vec3>();
        private bool _restDirty = true;
        private int[] _triangles = Array.Empty<int>();
        private int _triangleCount;
        private List<int>[] _subMeshIndices = Array.Empty<List<int>>();
        private int _vertexCount;
        private int _renderVersion = int.MinValue;

        private const MeshUpdateFlags StreamFlags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontResetBoneBounds;

        /// <summary>Recompute area weighted smooth normals every step (off keeps the source normals, cheaper but wrong under bending).</summary>
        public bool ComputeNormals = true;

        /// <summary>
        /// Keep the authored normals of the source mesh at rest: each vertex remembers the difference between its source
        /// normal and the normal computed from the rest shape, and adds it to the computed normal every step. At rest
        /// the mesh then shades exactly like the source (a patch cut out of a larger scan matches the rest of the scan
        /// along the seam, where its computed normals only see one side); under deformation the computed normal still
        /// carries the bending. Vertices added by a cut get their own difference from their interpolated normal.
        /// </summary>
        public bool KeepSourceNormals = false;

        /// <summary>UV channel with the rest position of each vertex (mesh local space, xyz).</summary>
        public const int RestPositionUVChannel = 2;
        /// <summary>UV channel with the rest normal of each vertex (mesh local space, xyz).</summary>
        public const int RestNormalUVChannel = 3;
        /// <summary>
        /// UV channel 1 repeats the z of both: (rest position z, rest normal z). HDRP hands UV2 and UV3 to its shaders as
        /// two components only, so Surgeo/TissueHDRP reads the third from here (Surgeo/Tissue on URP reads UV2 and UV3).
        /// </summary>
        public const int RestZUVChannel = 1;

        /// <summary>Fills dst (grown when short) with (rest position z, rest normal z) of the first n vertices.</summary>
        public static void FillRestZ(Vector3[] restPositions, Vector3[] restNormals, int n, ref Vector2[] dst)
        {
            if (dst == null || dst.Length < n) dst = new Vector2[Math.Max(n, 16) + n / 4];
            for (int i = 0; i < n; i++) dst[i] = new Vector2(restPositions[i].z, restNormals[i].z);
        }

        public Mesh Mesh => _mesh;
        public RenderMeshState RenderState => _render;
        public int VertexCount => _vertexCount;
        /// <summary>Compact alive triangles of the render mesh (all submeshes), valid for the first <see cref="TriangleIndexCount"/> entries.</summary>
        public int[] RenderTriangles => _triangles;
        public int TriangleIndexCount => _triangleCount * 3;
        /// <summary>Deformed positions in simulation space, one per render vertex (what the mesh shows, before the local space transform).</summary>
        public Vec3[] SimPositions => _simPositions;

        public SoftBodyRenderer(RenderMeshState render, Mesh mesh, Matrix4x4 simToLocal)
        {
            _render = render ?? throw new ArgumentNullException(nameof(render));
            _mesh = mesh != null ? mesh : new Mesh();
            _mesh.name = render.Name + "_deformed";
            _mesh.MarkDynamic();
            _simToLocal = simToLocal;
            RebuildTopology();
        }

        /// <summary>Uploads vertices, uvs and every submesh index list from the render state. Call after a cut or a tear.</summary>
        public void RebuildTopology()
        {
            int n = _render.VertexCount;
            EnsureVertexCapacity(n);
            _vertexCount = n;
            // Source positions for every vertex (unbound vertices keep them; bound ones are overwritten by Apply).
            Array.Copy(_render.Positions.Items, _simPositions, n);
            if (_render.HasNormals) Array.Copy(_render.Normals.Items, _simNormals, n);
            else for (int i = 0; i < n; i++) _simNormals[i] = Vec3.UnitY;
            for (int i = 0; i < n; i++) _vertices[i] = _simToLocal.MultiplyPoint3x4(CoreConvert.ToVector3(_simPositions[i]));
            for (int i = 0; i < n; i++) _normals[i] = CoreConvert.ToVector3(_simNormals[i]);
            if (_render.HasUVs) for (int i = 0; i < n; i++) _uvs[i] = CoreConvert.ToVector2(_render.UVs.Items[i]);

            // Compact index lists per submesh from the slot array; dead slots are skipped.
            int subCount = Math.Max(1, _render.SubMeshCount);
            if (_subMeshIndices.Length < subCount)
            {
                var grown = new List<int>[subCount];
                Array.Copy(_subMeshIndices, grown, _subMeshIndices.Length);
                for (int s = _subMeshIndices.Length; s < subCount; s++) grown[s] = new List<int>(256);
                _subMeshIndices = grown;
            }
            for (int s = 0; s < subCount; s++) _subMeshIndices[s].Clear();
            int[] raw = _render.RawSlotTriangles;
            int slots = _render.TriangleSlotCount;
            int alive = _render.Topology.AliveTriangleCount;
            if (_triangles.Length < alive * 3) _triangles = new int[Math.Max(alive * 3, _triangles.Length * 2)];
            int t = 0;
            for (int slot = 0; slot < slots; slot++)
            {
                int i = slot * 3;
                int a = raw[i];
                if (a < 0) continue;
                int b = raw[i + 1], c = raw[i + 2];
                int id = slot < _render.TriangleSubMesh.Count ? _render.TriangleSubMesh[slot] : 0;
                if (id < 0 || id >= subCount) id = 0;
                var list = _subMeshIndices[id];
                list.Add(a); list.Add(b); list.Add(c);
                _triangles[t++] = a; _triangles[t++] = b; _triangles[t++] = c;
            }
            _triangleCount = t / 3;

            bool needs32 = n > 65535;
            if (needs32 && _mesh.indexFormat != IndexFormat.UInt32) _mesh.indexFormat = IndexFormat.UInt32;
            _mesh.SetVertices(_vertices, 0, n, StreamFlags);
            _mesh.SetNormals(_normals, 0, n, StreamFlags);
            if (_render.HasUVs) _mesh.SetUVs(0, _uvs, 0, n, StreamFlags);
            _mesh.subMeshCount = subCount;
            for (int s = 0; s < subCount; s++) _mesh.SetTriangles(_subMeshIndices[s], s, false, 0);
            _mesh.RecalculateBounds();
            _renderVersion = _render.Version;
            _restDirty = true;
        }

        /// <summary>
        /// Rest position and rest normal of every render vertex (UV channels 2 and 3): the source position for
        /// unbound vertices, the binding evaluated on the particle rest positions for bound ones.
        /// </summary>
        public void UpdateRestFrame(SoftBodyState state)
        {
            int n = _vertexCount;
            Array.Copy(_render.Positions.Items, _restSim, n);
            if (state != null && state.RestPositions != null && _render.Binding != null && state.Surface != null)
                RenderMeshBinder.Apply(_render.Binding, state.RestPositions, state.Surface.RawTriangles, _restSim);
            for (int i = 0; i < n; i++) _restSimNormals[i] = Vec3.Zero;
            int end = _triangleCount * 3;
            for (int t = 0; t + 2 < end; t += 3)
            {
                int a = _triangles[t], b = _triangles[t + 1], c = _triangles[t + 2];
                Vec3 pa = _restSim[a];
                Vec3 fn = Vec3.Cross(_restSim[b] - pa, _restSim[c] - pa);
                _restSimNormals[a] += fn; _restSimNormals[b] += fn; _restSimNormals[c] += fn;
            }
            bool delta = KeepSourceNormals && _render.HasNormals;
            for (int i = 0; i < n; i++)
            {
                Vec3 p = _restSim[i];
                _restLocal[i] = _simToLocal.MultiplyPoint3x4(new Vector3(p.x, p.y, p.z));
                Vec3 nrm = _restSimNormals[i];
                float len = nrm.Length;
                nrm = len > MathUtil.SmallEpsilon ? nrm * (1f / len) : Vec3.UnitY;
                Vector3 local = _simToLocal.MultiplyVector(new Vector3(nrm.x, nrm.y, nrm.z));
                _restNormalsLocal[i] = local.sqrMagnitude > 1e-12f ? local.normalized : Vector3.up;
                if (delta)
                {
                    Vec3 source = _render.Normals.Items[i];
                    float sl = source.Length;
                    _normalDelta[i] = sl > MathUtil.SmallEpsilon ? source * (1f / sl) - nrm : Vec3.Zero;
                }
                else _normalDelta[i] = Vec3.Zero;
            }
            _mesh.SetUVs(RestPositionUVChannel, _restLocal, 0, n, StreamFlags);
            _mesh.SetUVs(RestNormalUVChannel, _restNormalsLocal, 0, n, StreamFlags);
            FillRestZ(_restLocal, _restNormalsLocal, n, ref _restZ);
            _mesh.SetUVs(RestZUVChannel, _restZ, 0, n, StreamFlags);
            _restDirty = false;
        }

        /// <summary>Deforms the mesh from the current particle positions (rebuilds the topology first when the render state changed).</summary>
        public void Apply(SoftBodyState state)
        {
            if (state == null) return;
            if (_render.Version != _renderVersion || _render.VertexCount != _vertexCount) RebuildTopology();
            if (_restDirty) UpdateRestFrame(state);
            int n = _vertexCount;
            RenderMeshBinder.Apply(_render.Binding, state.Positions, state.Surface.RawTriangles, _simPositions);
            if (ComputeNormals) ApplyNormals();
            for (int i = 0; i < n; i++)
            {
                Vec3 p = _simPositions[i];
                _vertices[i] = _simToLocal.MultiplyPoint3x4(new Vector3(p.x, p.y, p.z));
            }
            _mesh.SetVertices(_vertices, 0, n, StreamFlags);
            if (ComputeNormals) _mesh.SetNormals(_normals, 0, n, StreamFlags);
            _mesh.RecalculateBounds();
        }

        private void ApplyNormals()
        {
            int n = _vertexCount;
            for (int i = 0; i < n; i++) _simNormals[i] = Vec3.Zero;
            int end = _triangleCount * 3;
            int[] tris = _triangles;
            Vec3[] pos = _simPositions;
            for (int t = 0; t + 2 < end; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                Vec3 pa = pos[a];
                Vec3 fn = Vec3.Cross(pos[b] - pa, pos[c] - pa);
                _simNormals[a] += fn; _simNormals[b] += fn; _simNormals[c] += fn;
            }
            bool delta = KeepSourceNormals;
            for (int i = 0; i < n; i++)
            {
                Vec3 nrm = _simNormals[i];
                float len = nrm.Length;
                if (len > MathUtil.SmallEpsilon) nrm *= 1f / len; else nrm = Vec3.UnitY;
                if (delta)
                {
                    nrm += _normalDelta[i];
                    len = nrm.Length;
                    if (len > MathUtil.SmallEpsilon) nrm *= 1f / len; else nrm = Vec3.UnitY;
                }
                _simNormals[i] = nrm;
                _normals[i] = new Vector3(nrm.x, nrm.y, nrm.z);
            }
        }

        private void EnsureVertexCapacity(int n)
        {
            if (_simPositions.Length >= n) return;
            int cap = Math.Max(n, _simPositions.Length + _simPositions.Length / 2);
            Array.Resize(ref _simPositions, cap);
            Array.Resize(ref _simNormals, cap);
            Array.Resize(ref _vertices, cap);
            Array.Resize(ref _normals, cap);
            Array.Resize(ref _uvs, cap);
            Array.Resize(ref _restSim, cap);
            Array.Resize(ref _restSimNormals, cap);
            Array.Resize(ref _restLocal, cap);
            Array.Resize(ref _restNormalsLocal, cap);
            Array.Resize(ref _normalDelta, cap);
        }

        /// <summary>Position of render vertex v in world space (uses the last applied positions).</summary>
        public Vector3 VertexWorldPosition(int v, Matrix4x4 simToWorld)
        {
            if (v < 0 || v >= _vertexCount) return Vector3.zero;
            return simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(_simPositions[v]));
        }
    }
}
