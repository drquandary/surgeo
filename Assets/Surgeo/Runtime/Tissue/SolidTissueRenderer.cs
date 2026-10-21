using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Draws a <see cref="SolidTissueBody"/>: the organ's outer surface (the capsule, submesh 0) and the cut surfaces
    /// (submesh 1). Materials go in the MeshRenderer in that order. Each particle gets one vertex per submesh it appears
    /// in, so the lip of a cut is a sharp edge between capsule and cut surface while each stays smooth. The topology is
    /// rebuilt when the model changes (a cut); positions and normals every frame.
    ///
    /// Like SoftBodyRenderer, UV channel 2 holds each vertex's rest position and channel 3 its rest normal (mesh local
    /// space), which the Surgeo/Tissue shader maps its textures on, so the texture stays on the tissue while it moves.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class SolidTissueRenderer : MonoBehaviour
    {
        public Mesh Mesh => _mesh;
        public int VertexCount => _vertexCount;
        public double LastRebuildMilliseconds { get; private set; }
        public double LastUpdateMilliseconds { get; private set; }
        /// <summary>Triangles drawn per submesh (for tests and the HUD).</summary>
        public int TriangleCount(int subMesh) => subMesh >= 0 && subMesh < _indices.Length ? _indices[subMesh].Count / 3 : 0;

        private SolidTissueBody _tissue;
        private Mesh _mesh;
        private int _modelVersion = int.MinValue;
        private readonly List<int> _tris = new List<int>(4096);
        private readonly List<int> _sub = new List<int>(2048);
        private List<int>[] _indices = Array.Empty<List<int>>();
        private int[][] _vertexOf = Array.Empty<int[]>();
        private int[] _particleOf = Array.Empty<int>();

        /// <summary>The particle a drawn vertex draws (-1 out of range).</summary>
        public int ParticleOf(int vertex) => vertex >= 0 && vertex < _particleOf.Length ? _particleOf[vertex] : -1;
        private int[] _subOf = Array.Empty<int>();
        private Vector3[] _vertices = Array.Empty<Vector3>();
        private Vector3[] _normals = Array.Empty<Vector3>();
        private Vector3[] _restLocal = Array.Empty<Vector3>();
        private Vector3[] _restNormals = Array.Empty<Vector3>();
        private Vector2[] _restZ = Array.Empty<Vector2>();
        private Vector2[] _uv0 = Array.Empty<Vector2>();
        private int _vertexCount;
        private readonly System.Diagnostics.Stopwatch _clock = new System.Diagnostics.Stopwatch();

        private const MeshUpdateFlags Flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontResetBoneBounds;

        /// <summary>Connects the renderer to a built organ (SolidTissueBody.Build calls this).</summary>
        public void Bind(SolidTissueBody tissue)
        {
            _tissue = tissue;
            if (_mesh == null)
            {
                _mesh = new Mesh { name = name + "_solid" };
                _mesh.MarkDynamic();
                _mesh.indexFormat = IndexFormat.UInt32;
            }
            GetComponent<MeshFilter>().sharedMesh = _mesh;
            _modelVersion = int.MinValue;
            Refresh();
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { Refresh(); }
            finally { Surgeo.Runtime.FrameCost.End("Script SolidTissueRenderer LateUpdate", fcStart); }
        }

        /// <summary>Rebuilds the topology when the model changed, then updates positions and normals.</summary>
        public void Refresh()
        {
            if (_tissue == null || _tissue.Model == null || _tissue.Body == null || _tissue.Body.State == null) return;
            if (_tissue.Model.Version != _modelVersion) RebuildTopology();
            UpdatePositions();
        }

        private Matrix4x4 SimToLocal => transform.worldToLocalMatrix * _tissue.Body.SimToWorld;

        private void RebuildTopology()
        {
            _clock.Restart();
            SolidTissueModel model = _tissue.Model;
            SoftBodyState state = _tissue.Body.State;
            model.BuildRenderTopology(_tris, _sub);
            const int subCount = 2;
            int n = state.ParticleCount;
            if (_indices.Length != subCount)
            {
                _indices = new List<int>[subCount];
                for (int s = 0; s < subCount; s++) _indices[s] = new List<int>(1024);
                _vertexOf = new int[subCount][];
            }
            for (int s = 0; s < subCount; s++)
            {
                _indices[s].Clear();
                if (_vertexOf[s] == null || _vertexOf[s].Length < n) _vertexOf[s] = new int[Math.Max(n, 64) + n / 4];
                Array.Fill(_vertexOf[s], -1, 0, n);
            }
            _vertexCount = 0;
            for (int t = 0; t < _sub.Count; t++)
            {
                int s = _sub[t];
                List<int> list = _indices[s];
                for (int k = 0; k < 3; k++)
                {
                    int p = _tris[t * 3 + k];
                    int v = _vertexOf[s][p];
                    if (v < 0)
                    {
                        v = _vertexCount++;
                        EnsureCapacity(_vertexCount);
                        _vertexOf[s][p] = v;
                        _particleOf[v] = p;
                        _subOf[v] = s;
                    }
                    list.Add(v);
                }
            }

            // Rest frame (UV2 rest position, UV3 rest normal, UV0 rest position on a plane).
            Matrix4x4 m = SimToLocal;
            for (int v = 0; v < _vertexCount; v++)
            {
                Vec3 r = state.RestPositions[_particleOf[v]];
                _restLocal[v] = m.MultiplyPoint3x4(new Vector3(r.x, r.y, r.z));
                _restNormals[v] = Vector3.zero;
                _uv0[v] = new Vector2(_restLocal[v].x, _restLocal[v].z);
            }
            AccumulateNormals(_restLocal, _restNormals);
            for (int v = 0; v < _vertexCount; v++)
            {
                Vector3 nrm = _restNormals[v];
                // Not Vector3.normalized: it returns zero below a length of 1e-5, and the summed face normals of
                // millimetre triangles (in metres) are often that short. A zero rest normal turns the shader's rest
                // frame off for the vertex, and the texture then slides over the tissue when it moves.
                float len = nrm.magnitude;
                _restNormals[v] = len > 1e-20f ? nrm / len : Vector3.up;
            }

            _mesh.Clear();
            UpdateVertexArrays();
            _mesh.SetVertices(_vertices, 0, _vertexCount, Flags);
            _mesh.SetNormals(_normals, 0, _vertexCount, Flags);
            _mesh.SetUVs(0, _uv0, 0, _vertexCount, Flags);
            _mesh.SetUVs(SoftBodyRenderer.RestPositionUVChannel, _restLocal, 0, _vertexCount, Flags);
            _mesh.SetUVs(SoftBodyRenderer.RestNormalUVChannel, _restNormals, 0, _vertexCount, Flags);
            SoftBodyRenderer.FillRestZ(_restLocal, _restNormals, _vertexCount, ref _restZ);
            _mesh.SetUVs(SoftBodyRenderer.RestZUVChannel, _restZ, 0, _vertexCount, Flags);
            _mesh.subMeshCount = subCount;
            for (int s = 0; s < subCount; s++) _mesh.SetTriangles(_indices[s], s, false, 0);
            _mesh.RecalculateBounds();
            _modelVersion = model.Version;
            LastRebuildMilliseconds = _clock.Elapsed.TotalMilliseconds;
        }

        private void UpdatePositions()
        {
            _clock.Restart();
            UpdateVertexArrays();
            _mesh.SetVertices(_vertices, 0, _vertexCount, Flags);
            _mesh.SetNormals(_normals, 0, _vertexCount, Flags);
            _mesh.RecalculateBounds();
            LastUpdateMilliseconds = _clock.Elapsed.TotalMilliseconds;
        }

        private void UpdateVertexArrays()
        {
            Vec3[] pos = _tissue.Body.State.Positions;
            Matrix4x4 m = SimToLocal;
            for (int v = 0; v < _vertexCount; v++)
            {
                Vec3 p = pos[_particleOf[v]];
                _vertices[v] = m.MultiplyPoint3x4(new Vector3(p.x, p.y, p.z));
                _normals[v] = Vector3.zero;
            }
            AccumulateNormals(_vertices, _normals);
            for (int v = 0; v < _vertexCount; v++)
            {
                Vector3 nrm = _normals[v];
                float len = nrm.magnitude;
                _normals[v] = len > 1e-12f ? nrm / len : _restNormals[v];
            }
        }

        /// <summary>Area weighted face normals summed per vertex (vertices are per submesh, so each band shades on its own).</summary>
        private void AccumulateNormals(Vector3[] p, Vector3[] n)
        {
            for (int s = 0; s < _indices.Length; s++)
            {
                List<int> list = _indices[s];
                for (int i = 0; i + 2 < list.Count; i += 3)
                {
                    int a = list[i], b = list[i + 1], c = list[i + 2];
                    Vector3 fn = Vector3.Cross(p[b] - p[a], p[c] - p[a]);
                    n[a] += fn; n[b] += fn; n[c] += fn;
                }
            }
        }

        private void EnsureCapacity(int count)
        {
            if (_particleOf.Length >= count) return;
            int cap = Math.Max(count, Math.Max(256, _particleOf.Length * 2));
            Array.Resize(ref _particleOf, cap);
            Array.Resize(ref _subOf, cap);
            Array.Resize(ref _vertices, cap);
            Array.Resize(ref _normals, cap);
            Array.Resize(ref _restLocal, cap);
            Array.Resize(ref _restNormals, cap);
            Array.Resize(ref _uv0, cap);
        }

        private void OnDestroy()
        {
            if (_mesh != null)
            {
                if (Application.isPlaying) Destroy(_mesh); else DestroyImmediate(_mesh);
                _mesh = null;
            }
        }
    }
}
