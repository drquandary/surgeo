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
    /// Draws a <see cref="LayeredTissueBody"/>: the skin on top (submesh 0), the walls of every layer (submesh 1 + layer:
    /// the wound walls inside every incision and, when ShowRim, the outer rim of the patch as a cutaway), and the
    /// bottom (last submesh, when ShowBottom). Materials go in the MeshRenderer in that order. Each particle gets one
    /// vertex per submesh it appears in, so the wound lip is a sharp edge between skin and wall while the skin stays
    /// smooth. The topology is rebuilt when the model changes (a cut); positions and normals every frame.
    ///
    /// Like SoftBodyRenderer, UV channel 2 holds each vertex's rest position and channel 3 its rest normal (mesh local
    /// space), which the Surgeo/Tissue shader maps its textures on, so the texture stays on the tissue while it moves.
    /// Blood (<see cref="TissueBleeding"/>) goes in the vertex colours (<see cref="ApplyBlood"/>), which
    /// Surgeo/TissueHDRP reads (SurgeoBlood.hlsl).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class LayeredTissueRenderer : MonoBehaviour
    {
        [Tooltip("Draw the outer rim of the patch (a cutaway that shows the layers).")]
        public bool ShowRim = true;
        [Tooltip("Draw the bottom of the patch.")]
        public bool ShowBottom = false;

        public Mesh Mesh => _mesh;
        public int VertexCount => _vertexCount;
        public double LastRebuildMilliseconds { get; private set; }
        public double LastUpdateMilliseconds { get; private set; }
        /// <summary>Triangles drawn per submesh (for tests and the HUD).</summary>
        public int TriangleCount(int subMesh) => subMesh >= 0 && subMesh < _indices.Length ? _indices[subMesh].Count / 3 : 0;
        /// <summary>Goes up by one every time the drawn surface is rebuilt (a cut).</summary>
        public int TopologyVersion { get; private set; }
        /// <summary>The drawn triangles as particle index triplets (in submesh order of the model, skipped ones left out).</summary>
        public List<int> DrawnTriangles => _drawnTris;
        /// <summary>Per drawn triangle: its submesh (0 top, 1 + layer a wall, last the bottom).</summary>
        public List<int> DrawnSubMesh => _drawnSub;
        /// <summary>Per drawn triangle: true when it lies on a wound wall (inside an incision).</summary>
        public List<bool> DrawnCut => _drawnCut;

        private LayeredTissueBody _tissue;
        private Mesh _mesh;
        private int _modelVersion = int.MinValue;
        private readonly List<int> _tris = new List<int>(4096);
        private readonly List<int> _sub = new List<int>(2048);
        private readonly List<bool> _cut = new List<bool>(2048);
        private readonly List<int> _drawnTris = new List<int>(4096);
        private readonly List<int> _drawnSub = new List<int>(2048);
        private readonly List<bool> _drawnCut = new List<bool>(2048);
        private Color32[] _colors = Array.Empty<Color32>();
        private bool _hasBlood;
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

        /// <summary>Connects the renderer to a built tissue (LayeredTissueBody.Build calls this).</summary>
        public void Bind(LayeredTissueBody tissue)
        {
            _tissue = tissue;
            if (_mesh == null)
            {
                _mesh = new Mesh { name = name + "_layered" };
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
            try
            {
                Refresh();
                // Without a bleeding source the coagulation is written here (TissueBleeding writes it with the blood).
                if (_coag != null && !_hasBlood) ApplyBlood(Array.Empty<float>(), 0);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LayeredTissueRenderer LateUpdate", fcStart); }
        }

        private float[] _coag;

        /// <summary>
        /// Coagulation per particle (0 to 1: the white tan band an energy device leaves); kept by the renderer and written
        /// into the vertex colour's green with the blood (SurgeoBlood.hlsl reads it). Grows only (the larger value stays).
        /// </summary>
        public void Coagulate(int particle, float amount)
        {
            if (particle < 0 || amount <= 0f) return;
            if (_coag == null) _coag = new float[Math.Max(256, particle + 1)];
            if (particle >= _coag.Length) Array.Resize(ref _coag, Math.Max(particle + 1, _coag.Length * 2));
            _coag[particle] = Math.Max(_coag[particle], Math.Min(1f, amount));
            _hasBlood = false;
        }

        public float CoagulationOf(int particle) => _coag != null && particle >= 0 && particle < _coag.Length ? _coag[particle] : 0f;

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
            LayeredTissueModel model = _tissue.Model;
            SoftBodyState state = _tissue.Body.State;
            model.BuildRenderTopology(_tris, _sub, _cut);
            int subCount = model.SubMeshCount;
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
            _drawnTris.Clear(); _drawnSub.Clear(); _drawnCut.Clear();
            int bottom = model.BottomSubMesh;
            for (int t = 0; t < _sub.Count; t++)
            {
                int s = _sub[t];
                if (s == bottom && !ShowBottom) continue;
                if (s != 0 && s != bottom && !_cut[t] && !ShowRim) continue;
                _drawnTris.Add(_tris[t * 3]); _drawnTris.Add(_tris[t * 3 + 1]); _drawnTris.Add(_tris[t * 3 + 2]);
                _drawnSub.Add(s); _drawnCut.Add(_cut[t]);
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

            // Rest frame (UV2 rest position, UV3 rest normal, UV0 rest position on the patch plane).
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
            TopologyVersion++;
            _hasBlood = false; // the vertices changed; TissueBleeding sets the colours again this frame
            LastRebuildMilliseconds = _clock.Elapsed.TotalMilliseconds;
            if (!_frameChecked) { _frameChecked = true; LogRestFrame(); }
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

        private bool _frameChecked;

        /// <summary>
        /// Once, for the log: how far the drawn surface is from the rest frame the tissue shader maps its textures with
        /// (UV2 rest position, UV3 rest normal), per submesh. At the first build the two should agree.
        /// </summary>
        private void LogRestFrame()
        {
            var sb = new System.Text.StringBuilder("Surgeo: '" + name + "' rest frame check:");
            for (int s = 0; s < _indices.Length; s++)
            {
                int count = 0, turned = 0, axisX = 0, axisY = 0, axisZ = 0;
                float far = 0f;
                for (int v = 0; v < _vertexCount; v++)
                {
                    if (_subOf[v] != s) continue;
                    count++;
                    far = Mathf.Max(far, Vector3.Distance(_vertices[v], _restLocal[v]));
                    if (Vector3.Dot(_normals[v], _restNormals[v]) < 0.9f) turned++;
                    Vector3 a = new Vector3(Mathf.Abs(_restNormals[v].x), Mathf.Abs(_restNormals[v].y), Mathf.Abs(_restNormals[v].z));
                    if (a.x >= a.y && a.x >= a.z) axisX++; else if (a.y >= a.z) axisY++; else axisZ++;
                }
                if (count == 0) continue;
                sb.Append(" submesh ").Append(s).Append(": ").Append(count).Append(" vertices, farthest from rest ").Append((far * 1000f).ToString("0.0"))
                  .Append(" mm, normal turned over 25 degrees from rest ").Append(turned).Append(", main rest normal axis x/y/z ").Append(axisX).Append('/').Append(axisY).Append('/').Append(axisZ).Append(';');
            }
            Debug.Log(sb.ToString());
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
            Array.Resize(ref _colors, cap);
        }

        /// <summary>
        /// Writes the blood per particle (amount[particle], about the film depth in millimetres, 0 to 2; particles at or
        /// beyond count are dry) into the vertex colours: r = 1 - amount / 2, g = 128 + 127 times the coagulation
        /// (<see cref="Coagulate"/>) and the signature b, a = 64, 191 that Surgeo/TissueHDRP looks for
        /// (SurgeoBlood.hlsl). Call after this renderer's LateUpdate (a cut rebuilds the vertices and drops the colours).
        /// </summary>
        public void ApplyBlood(float[] amount, int count)
        {
            if (_mesh == null || _vertexCount == 0 || amount == null) return;
            if (count > amount.Length) count = amount.Length;
            for (int v = 0; v < _vertexCount; v++)
            {
                int p = _particleOf[v];
                float b = p < count ? amount[p] : 0f;
                int r = 255 - (int)(Mathf.Clamp(b, 0f, 2f) * 127.5f + 0.5f);
                float c = _coag != null && p < _coag.Length ? _coag[p] : 0f;
                _colors[v] = new Color32((byte)r, (byte)(128 + (int)(c * 127f + 0.5f)), 64, 191);
            }
            _mesh.SetColors(_colors, 0, _vertexCount, Flags);
            _hasBlood = true;
        }

        /// <summary>True when the vertex colours hold the blood of the current vertices (ApplyBlood since the last rebuild).</summary>
        public bool HasBlood => _hasBlood;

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
