using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Surgeo v2 phase 1 (draw bake-off, no cutting): draws the gall bladder from a fine rest-space distance field bound
    /// to its XPBD tets instead of from its 1.7 mm physics surface. The field is baked offline
    /// (Tools/RestField/rest_field_bake.py: narrow-band SDF at 0.25 mm from a Loop-smoothed copy of the wall, iso-surface
    /// and surfels, every point bound to a tet by particle ids, clamped barycentric weights and an offset in the tet's
    /// edge basis). Every frame the particle positions go up to the GPU (one 60 KB upload, the only main thread work)
    /// and RestFieldSkin.compute skins the points through a smooth deformation gradient (per particle mean of its tets'
    /// F; the per tet F showed every tet as a facet in the CPU bake-off). Nothing comes back to the CPU.
    ///
    ///   -surgeo-sdf-draw mesh    the field's iso-surface, written by the compute shader into a Mesh's vertex buffer and
    ///                            drawn by HDRP with the gall bladder's own materials (outer wall and lumen submeshes)
    ///   -surgeo-sdf-draw splat   one alpha-clipped quad per surfel (HDRP Lit, double sided, disk mask); hard disks,
    ///                            not the blended splats of the CPU bake-off
    ///   -surgeo-sdf-field PATH   a .bytes bake to load instead of Resources/Surgeo/RestField/GallbladderWall_RestField
    ///
    /// The physics, contact, clip audit and the old renderer's data are untouched: the old MeshRenderer is only hidden.
    /// A cut or tear (particle count or topology change) puts the old drawing back (phase 2 does cuts).
    /// Costs are logged every 300 frames: main thread ms (upload and dispatch) and GPU ms of the skinning passes
    /// (CustomSampler "Surgeo.RestField"; the HDRP draw itself is in the GBuffer pass, measure it with the flag on and off).
    /// Not done yet: motion vectors for the deformation (HDRP sees an object that does not move, so DLSS may smear the
    /// gall bladder while it is pulled; write the previous position into a uv stream for "Add precomputed velocity").
    /// </summary>
    [AddComponentMenu("Surgeo/Rendering/Rest Field Draw (v2)")]
    [DisallowMultipleComponent]
    public sealed class RestFieldDraw : MonoBehaviour
    {
        public enum DrawMode { Mesh, Splat }

        public const string BodyName = "Gall bladder (hollow organ wall)";
        public const string DefaultResource = "Surgeo/RestField/GallbladderWall_RestField";

        public SoftBodyObject Body;
        public DrawMode Mode = DrawMode.Mesh;
        public TextAsset Bake;
        public string BakePath;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct PointRec
        {
            public int P0, P1, P2, P3;
            public float W0, W1, W2, W3;
            public Vector3 Off, A, B;
        }

        private ComputeShader _cs;
        private int _kTet, _kNode, _kMesh, _kSplat;
        private ComputeBuffer _pos, _tets, _dmInv, _vol, _fv, _nodePtr, _nodeTets, _nodeInvVol, _nodeF, _points;
        private GraphicsBuffer _vb;
        private Mesh _mesh;
        private GameObject _drawObject;
        private MeshRenderer _oldRenderer;
        private int _particleCount, _tetCount, _pointCount;
        private float _splatRadius;
        private bool _active;
        private CommandBuffer _cmd;
        private CustomSampler _sampler;
        private Recorder _recorder;
        private readonly Stopwatch _watch = new Stopwatch();
        private double _mainMs, _gpuMs;
        private int _frames, _gpuFrames;
        private Action _afterStep;

        // ---- attach from the command line
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install()
        {
            string mode = SurgeoCommandLine.Value("-surgeo-sdf-draw");
            if (mode == null || mode == "off") return;
            SceneManager.sceneLoaded += (s, m) => TryAttach(mode);
            TryAttach(mode);
        }

        private static void TryAttach(string mode)
        {
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                if (!b.name.StartsWith(BodyName, StringComparison.Ordinal) || b.GetComponent<RestFieldDraw>() != null) continue;
                var d = b.gameObject.AddComponent<RestFieldDraw>();
                d.Body = b;
                d.Mode = mode == "splat" ? DrawMode.Splat : DrawMode.Mesh;
                d.BakePath = SurgeoCommandLine.RawValue("-surgeo-sdf-field");
                Debug.Log("Surgeo: v2 rest field draw (" + d.Mode + ") on " + b.name + ".");
            }
        }

        private void Start()
        {
            if (Body == null) Body = GetComponent<SoftBodyObject>();
            _cs = Resources.Load<ComputeShader>("Surgeo/RestFieldSkin");
            if (_cs == null || !SystemInfo.supportsComputeShaders) { Debug.LogError("Surgeo: RestFieldSkin compute shader missing or unsupported; rest field draw off."); enabled = false; return; }
            _kTet = _cs.FindKernel("TetF"); _kNode = _cs.FindKernel("NodeF"); _kMesh = _cs.FindKernel("SkinMesh"); _kSplat = _cs.FindKernel("SkinSplat");
            _sampler = CustomSampler.Create("Surgeo.RestField", true);
            _recorder = _sampler.GetRecorder();
            _recorder.enabled = true;
        }

        private void Update()
        {
            if (_active || Body == null || !Body.IsReady || Body.State == null) return;
            try { Build(); }
            catch (Exception e) { Debug.LogError("Surgeo: rest field draw failed to start: " + e.Message); enabled = false; return; }
            if (SoftBodyManager.Overlap) { _afterStep = Step; SoftBodyManager.AddAfterStep(1000, _afterStep); }
        }

        private void LateUpdate()
        {
            if (_active && _afterStep == null) Step();
        }

        // ---- load and bind
        private byte[] LoadBytes()
        {
            if (!string.IsNullOrEmpty(BakePath)) return File.ReadAllBytes(BakePath);
            TextAsset t = Bake != null ? Bake : Resources.Load<TextAsset>(DefaultResource);
            if (t == null) throw new FileNotFoundException("no rest field bake (Resources/" + DefaultResource + ".bytes)");
            return t.bytes;
        }

        private void Build()
        {
            SoftBodyState st = Body.State;
            var watch = Stopwatch.StartNew();
            byte[] bytes = LoadBytes();
            using var r = new BinaryReader(new MemoryStream(bytes));
            if (new string(r.ReadChars(4)) != "SRF1") throw new InvalidDataException("not a rest field bake");
            int version = r.ReadInt32(); float h = r.ReadSingle(); int n = r.ReadInt32(); int levels = r.ReadInt32();
            if (n != st.ParticleCount) throw new InvalidDataException("bake has " + n + " particles, the body " + st.ParticleCount);
            var bakeRest = new Vector3[n];
            for (int i = 0; i < n; i++) bakeRest[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            int nv = r.ReadInt32(), nIdx = r.ReadInt32();
            PointRec[] meshPts = ReadPoints(r, nv);
            var idx = new int[nIdx];
            for (int i = 0; i < nIdx; i++) idx[i] = r.ReadInt32();
            int ns = r.ReadInt32(); _splatRadius = r.ReadSingle();
            PointRec[] splatPts = ReadPoints(r, ns);

            // The bake's rest shape against the body's (same up to a similarity: the bake is in mesh space).
            Vec3[] rest = st.RestPositions;
            double fit = RestFitError(bakeRest, rest, n, out double scale);
            Debug.Log("Surgeo: rest field bake v" + version + ", " + (h * 1000f).ToString("0.00") + " mm voxels, " + nv + " mesh vertices, " + ns +
                      " surfels; rest shape against the body: scale " + scale.ToString("0.0000") + ", worst particle " + (fit * 1000.0).ToString("0.000") + " mm" +
                      (fit > 5e-5 ? " (more than 0.05 mm: the wall was built differently, expect the drawing off by that much)" : ""));

            // Tets from the body's own volume constraints (the node frames), rest Dm^-1 and volumes in sim space.
            _particleCount = n;
            _tetCount = st.Volume.Count;
            var tets = new int[_tetCount * 4];
            var dmInv = new float[_tetCount * 9];
            var vol = new float[_tetCount];
            var nodeVol = new double[n];
            var counts = new int[n + 1];
            for (int t = 0; t < _tetCount; t++)
            {
                VolumeConstraintData c = st.Volume.Items[t];
                tets[t * 4] = c.A; tets[t * 4 + 1] = c.B; tets[t * 4 + 2] = c.C; tets[t * 4 + 3] = c.D;
                Matrix3 dm = Matrix3.FromColumns(rest[c.B] - rest[c.A], rest[c.C] - rest[c.A], rest[c.D] - rest[c.A]);
                Matrix3 inv = dm.Inverse();
                inv.WriteRowMajor(dmInv, t * 9);
                float v = Math.Abs(dm.Determinant()) / 6f;
                vol[t] = v;
                foreach (int p in new[] { c.A, c.B, c.C, c.D }) { nodeVol[p] += v; counts[p + 1]++; }
            }
            for (int i = 0; i < n; i++) counts[i + 1] += counts[i];
            var nodeTets = new uint[counts[n]];
            var fill = (int[])counts.Clone();
            for (int t = 0; t < _tetCount; t++)
                for (int k = 0; k < 4; k++) nodeTets[fill[tets[t * 4 + k]]++] = (uint)t;
            var nodePtr = new uint[n + 1];
            var nodeInv = new float[n];
            for (int i = 0; i <= n; i++) nodePtr[i] = (uint)counts[i];
            for (int i = 0; i < n; i++) nodeInv[i] = nodeVol[i] > 0 ? (float)(1.0 / nodeVol[i]) : 0f;

            PointRec[] pts = Mode == DrawMode.Mesh ? meshPts : splatPts;
            var restLocal = new Vector3[pts.Length];
            var restNormalLocal = new Vector3[pts.Length];
            Matrix4x4 simToLocal = transform.worldToLocalMatrix * Body.SimToWorld;
            for (int i = 0; i < pts.Length; i++) ToSimRest(ref pts[i], rest, Mode == DrawMode.Mesh, simToLocal, out restLocal[i], out restNormalLocal[i]);
            _pointCount = pts.Length;
            Debug.Log("Surgeo: rest field: " + s_Clamped + " of " + pts.Length + " points more than " + (MaxOffset * 1000f).ToString("0.00") + " mm outside their tet, pulled in to that.");
            s_Clamped = 0;

            _pos = new ComputeBuffer(n, 12);
            _tets = new ComputeBuffer(_tetCount, 16); _tets.SetData(tets);
            _dmInv = new ComputeBuffer(_tetCount, 36); _dmInv.SetData(dmInv);
            _vol = new ComputeBuffer(_tetCount, 4); _vol.SetData(vol);
            _fv = new ComputeBuffer(_tetCount, 36);
            _nodePtr = new ComputeBuffer(n + 1, 4); _nodePtr.SetData(nodePtr);
            _nodeTets = new ComputeBuffer(Math.Max(1, nodeTets.Length), 4); _nodeTets.SetData(nodeTets);
            _nodeInvVol = new ComputeBuffer(n, 4); _nodeInvVol.SetData(nodeInv);
            _nodeF = new ComputeBuffer(n, 36);
            _points = new ComputeBuffer(_pointCount, 68); _points.SetData(pts);

            _mesh = Mode == DrawMode.Mesh ? BuildFieldMesh(pts, levels, idx, restLocal, restNormalLocal) : BuildSplatMesh(pts.Length, restLocal, restNormalLocal);
            _vb = _mesh.GetVertexBuffer(0);
            int stride = _mesh.GetVertexBufferStride(0), nOff = _mesh.GetVertexAttributeOffset(VertexAttribute.Normal), tOff = _mesh.GetVertexAttributeOffset(VertexAttribute.Tangent);
            _cs.SetInt("_Stride", stride); _cs.SetInt("_NrmOff", nOff); _cs.SetInt("_TanOff", tOff);
            Debug.Log("Surgeo: rest field mesh layout: " + _mesh.vertexBufferCount + " stream(s), stride " + stride + ", position " + _mesh.GetVertexAttributeOffset(VertexAttribute.Position) +
                      ", normal " + nOff + ", tangent " + tOff + ", colour " + _mesh.GetVertexAttributeOffset(VertexAttribute.Color) + " (stream " + _mesh.GetVertexAttributeStream(VertexAttribute.Color) + "), uv0 " +
                      _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0) + ", uv3 " + _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord3) + "; first colour " + _mesh.colors32[0] + ".");

            _drawObject = new GameObject("Rest field draw (" + Mode + ")");
            _drawObject.transform.SetParent(transform, false);
            _drawObject.AddComponent<MeshFilter>().sharedMesh = _mesh;
            var mr = _drawObject.AddComponent<MeshRenderer>();
            _oldRenderer = GetComponent<MeshRenderer>();
            mr.sharedMaterials = Mode == DrawMode.Mesh ? FieldMaterials() : new[] { SplatMaterial() };
            mr.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
            if (_oldRenderer != null) { _oldRenderer.enabled = false; mr.shadowCastingMode = _oldRenderer.shadowCastingMode; mr.gameObject.layer = gameObject.layer; }
            // Blotch diagnosis (-surgeo-sdf-debug): "notint" sets _SurgeoTint.x to 0.001 on this renderer only, which turns
            // the shader's vertex colour blood and coagulation off (tint itself then 0.08 %); "outer" draws both submeshes
            // with the outer wall material.
            string dbg = SurgeoCommandLine.Value("-surgeo-sdf-debug");
            if (dbg == "notint") { var pb = new MaterialPropertyBlock(); pb.SetVector("_SurgeoTint", new Vector4(0.001f, 1f, 0f, 0f)); mr.SetPropertyBlock(pb); }
            if (dbg == "outer" && mr.sharedMaterials.Length == 2) mr.sharedMaterials = new[] { mr.sharedMaterials[0], mr.sharedMaterials[0] };
            if (dbg != null) Debug.Log("Surgeo: rest field debug " + dbg + ".");

            foreach (int k in new[] { _kTet, _kNode, _kMesh, _kSplat })
            {
                _cs.SetBuffer(k, "_Pos", _pos);
            }
            _cs.SetBuffer(_kTet, "_Tets", _tets); _cs.SetBuffer(_kTet, "_TetDmInv", _dmInv); _cs.SetBuffer(_kTet, "_TetVol", _vol); _cs.SetBuffer(_kTet, "_TetFV", _fv);
            _cs.SetBuffer(_kNode, "_NodePtr", _nodePtr); _cs.SetBuffer(_kNode, "_NodeTets", _nodeTets); _cs.SetBuffer(_kNode, "_NodeInvVol", _nodeInvVol);
            _cs.SetBuffer(_kNode, "_TetFV", _fv); _cs.SetBuffer(_kNode, "_NodeF", _nodeF);
            int ks = Mode == DrawMode.Mesh ? _kMesh : _kSplat;
            _cs.SetBuffer(ks, "_NodeF", _nodeF); _cs.SetBuffer(ks, "_Points", _points); _cs.SetBuffer(ks, "_VB", _vb);
            _cs.SetInt("_TetCount", _tetCount); _cs.SetInt("_NodeCount", n); _cs.SetInt("_PointCount", _pointCount);
            _cs.SetFloat("_SplatRadius", _splatRadius);
            _cmd = new CommandBuffer { name = "Surgeo rest field skin" };
            Body.TopologyChanged += OnTopologyChanged;
            _active = true;
            Debug.Log("Surgeo: rest field draw ready in " + watch.ElapsedMilliseconds + " ms: " + _tetCount + " tets, " + _pointCount + " points (" + Mode + "), " +
                      (_mesh.vertexCount) + " vertices, GPU memory about " + ((_pointCount * 68 + _tetCount * 88 + n * 52 + _mesh.vertexCount * 40) / 1e6f).ToString("0.0") + " MB.");
        }

        private static PointRec[] ReadPoints(BinaryReader r, int count)
        {
            var a = new PointRec[count];
            for (int i = 0; i < count; i++)
            {
                a[i].P0 = r.ReadInt32(); a[i].P1 = r.ReadInt32(); a[i].P2 = r.ReadInt32(); a[i].P3 = r.ReadInt32();
                a[i].W0 = r.ReadSingle(); a[i].W1 = r.ReadSingle(); a[i].W2 = r.ReadSingle(); a[i].W3 = r.ReadSingle();
                a[i].Off = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                a[i].A = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                a[i].B = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            }
            return a;
        }

        /// <summary>Turns the bake's tet-basis coordinates into sim space rest vectors (offset, normal or u, tangent or v) and the rest position for the materials.</summary>
        private static void ToSimRest(ref PointRec q, Vec3[] rest, bool meshRecord, Matrix4x4 simToLocal, out Vector3 restLocal, out Vector3 restNormalLocal)
        {
            Vec3 x0 = rest[q.P0];
            Matrix3 dm = Matrix3.FromColumns(rest[q.P1] - x0, rest[q.P2] - x0, rest[q.P3] - x0);
            Vector3 off = dm.Mul(q.Off);
            if (off.magnitude > MaxOffset) { off = off.normalized * MaxOffset; s_Clamped++; }
            Vector3 n, a, b;
            if (meshRecord)
            {
                n = dm.Inverse().Transposed().Mul(q.A).normalized;   // Dm^-T (Dm_bake^T n0)
                a = n; b = dm.Mul(q.B).normalized;
            }
            else
            {
                a = dm.Mul(q.A); b = dm.Mul(q.B);                     // u0, v0 (bake length, sim scale)
                n = Vector3.Cross(a, b).normalized;
            }
            Vector3 p = ToV(rest[q.P0]) * q.W0 + ToV(rest[q.P1]) * q.W1 + ToV(rest[q.P2]) * q.W2 + ToV(rest[q.P3]) * q.W3 + off;
            restLocal = simToLocal.MultiplyPoint3x4(p);
            restNormalLocal = simToLocal.MultiplyVector(n).normalized;
            q.Off = off; q.A = a; q.B = b;
        }

        private static int s_Clamped;
        private static Vector3 ToV(Vec3 v) => new Vector3(v.x, v.y, v.z);

        private static double RestFitError(Vector3[] bake, Vec3[] rest, int n, out double scale)
        {
            Vector3 cb = Vector3.zero, cr = Vector3.zero;
            for (int i = 0; i < n; i++) { cb += bake[i]; cr += ToV(rest[i]); }
            cb /= n; cr /= n;
            double sb = 0, sr = 0;
            for (int i = 0; i < n; i++) { sb += (bake[i] - cb).sqrMagnitude; sr += (ToV(rest[i]) - cr).sqrMagnitude; }
            scale = Math.Sqrt(sr / Math.Max(sb, 1e-30));
            double worst = 0;
            for (int i = 0; i < n; i++) worst = Math.Max(worst, ((bake[i] - cb) * (float)scale - (ToV(rest[i]) - cr)).magnitude);
            return worst;   // assumes no rotation between mesh and sim space (true for the lap chole bodies)
        }

        // ---- meshes whose stream 0 the compute shader writes
        private static readonly VertexAttributeDescriptor[] FieldLayout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 3, 0),
        };

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Stream1 { public Color32 Colour; public Vector2 Uv0, RestZ; public Vector3 RestPos, RestNormal; }

        /// <summary>
        /// The vertex colour TissueBleeding writes on unbled tissue (blood signature b 0.251, a 0.749; red 1 = no blood,
        /// green 0.502 = no coagulation). Without a colour stream Surgeo/TissueHDRP read garbage there and drew the
        /// wall as coagulated and charred in blotches (first PC run). Blood and burns are not carried over yet.
        /// </summary>
        private static readonly Color32 NeutralColour = new Color32(255, 128, 64, 191);

        private Mesh NewMesh(int vertexCount, Vector3[] restLocal, Vector3[] restNormalLocal, Func<int, int> restOf, Func<int, Vector2> uv0)
        {
            var m = new Mesh { name = Body.name + " rest field " + Mode, indexFormat = vertexCount > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            m.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            m.SetVertexBufferParams(vertexCount, FieldLayout);
            // One interleaved stream, filled through the Mesh setters so every attribute lands where Unity laid it out
            // (two streams with SetVertexBufferData drew the colour from the wrong bytes: blood and char in blotches).
            // The compute shader gets the stride and offsets from the mesh (SetLayout).
            var pos = new Vector3[vertexCount]; var nrm = new Vector3[vertexCount]; var tan = new Vector4[vertexCount];
            var col = new Color32[vertexCount]; var u0 = new Vector2[vertexCount]; var rz = new Vector2[vertexCount];
            var rp = new Vector3[vertexCount]; var rn = new Vector3[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                int i = restOf(v);
                Vector3 p = restLocal[i], nn = restNormalLocal[i];
                pos[v] = p; nrm[v] = nn; tan[v] = new Vector4(0f, 0f, 0f, 1f); col[v] = NeutralColour;
                u0[v] = uv0(v); rz[v] = new Vector2(p.z, nn.z); rp[v] = p; rn[v] = nn;
            }
            m.SetVertices(pos); m.SetNormals(nrm); m.SetTangents(tan); m.SetColors(col);
            m.SetUVs(0, u0); m.SetUVs(1, rz); m.SetUVs(2, rp); m.SetUVs(3, rn);
            m.MarkDynamic();
            return m;
        }

        /// <summary>
        /// The offset of a point outside the tet it is bound to is cut to this length (the smoothed surface lies up to
        /// 3 mm outside the physics wall in places; carried by a stretched or crushed tet's F such offsets drew as shards
        /// in the first PC run). Cutting rather than dropping keeps the surface closed. "-surgeo-sdf-max-off" in mm.
        /// </summary>
        public static float MaxOffset = float.TryParse(SurgeoCommandLine.Value("-surgeo-sdf-max-off"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float mm) ? mm * 0.001f : 0.0005f;

        private Mesh BuildFieldMesh(PointRec[] pts, int levels, int[] idx, Vector3[] restLocal, Vector3[] restNormalLocal)
        {
            int nv = pts.Length;
            // UV0 stays zero as on the BodyParts3D source meshes: Surgeo/TissueHDRP samples the base map with it, and rest xy
            // there tiled the bile texture over the wall as brown blotches (second PC run).
            Mesh m = NewMesh(nv, restLocal, restNormalLocal, v => v, v => new Vector2(restLocal[v].x, restLocal[v].z));   // as LayeredTissueRenderer: the rest position on the patch plane
            // Two submeshes: the outer wall (serosa) and the lumen (mucosa). A vertex is on the outer side when its
            // weights lie more on the top level's particles (level = particle id % levels, the LayeredTissueModel order)
            // than on the bottom level's. (Splitting by the rest normal against the organ's centre put lumen material on
            // much of the outer wall in the first PC run.)
            var outerV = new bool[nv];
            for (int v = 0; v < nv; v++)
            {
                PointRec q = pts[v];
                float top = 0f, bottom = 0f;
                Acc(q.P0, q.W0); Acc(q.P1, q.W1); Acc(q.P2, q.W2); Acc(q.P3, q.W3);
                outerV[v] = top >= bottom;
                void Acc(int p, float w) { int l = p % levels; if (l == 0) top += w; else if (l == levels - 1) bottom += w; }
            }
            var outer = new List<int>(idx.Length); var inner = new List<int>(idx.Length / 2);
            for (int t = 0; t + 2 < idx.Length; t += 3)
            {
                int a = idx[t], b = idx[t + 1], c = idx[t + 2];
                int votes = (outerV[a] ? 1 : 0) + (outerV[b] ? 1 : 0) + (outerV[c] ? 1 : 0);
                (votes >= 2 ? outer : inner).AddRange(new[] { a, b, c });
            }
            Debug.Log("Surgeo: rest field mesh: " + outer.Count / 3 + " outer and " + inner.Count / 3 + " lumen triangles.");
            m.subMeshCount = 2;
            m.SetIndices(outer, MeshTopology.Triangles, 0, false);
            m.SetIndices(inner, MeshTopology.Triangles, 1, false);
            m.bounds = new Bounds(nv > 0 ? restLocal[0] : Vector3.zero, Vector3.one * 0.3f);
            return m;
        }

        private Mesh BuildSplatMesh(int ns, Vector3[] restLocal, Vector3[] restNormalLocal)
        {
            Mesh m = NewMesh(ns * 4, restLocal, restNormalLocal, v => v >> 2, v => new Vector2((v & 3) == 1 || (v & 3) == 2 ? 1f : 0f, (v & 3) >= 2 ? 1f : 0f));
            var idx = new int[ns * 6];
            for (int i = 0; i < ns; i++)
            {
                int b = i * 4, o = i * 6;
                idx[o] = b; idx[o + 1] = b + 2; idx[o + 2] = b + 1; idx[o + 3] = b; idx[o + 4] = b + 3; idx[o + 5] = b + 2;
            }
            m.SetIndices(idx, MeshTopology.Triangles, 0, false);
            m.bounds = new Bounds(restLocal.Length > 0 ? restLocal[0] : Vector3.zero, Vector3.one * 0.3f);
            return m;
        }

        private Material[] FieldMaterials()
        {
            Material[] old = _oldRenderer != null ? _oldRenderer.sharedMaterials : null;
            if (old == null || old.Length == 0) return new[] { SplatMaterial() };
            // The layered wall's submeshes: 0 top (outer), 1..layers walls, last the bottom (lumen side).
            return new[] { old[0], old[old.Length - 1] };
        }

        private Material SplatMaterial()
        {
            var mat = new Material(Shader.Find("HDRP/Lit")) { name = "Rest field splat" };
            Material src = _oldRenderer != null ? _oldRenderer.sharedMaterial : null;
            if (src != null && src.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", src.GetColor("_BaseColor"));
            var disk = new Texture2D(64, 64, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[64 * 64];
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                {
                    float dx = (x + 0.5f) / 32f - 1f, dy = (y + 0.5f) / 32f - 1f;
                    px[y * 64 + x] = new Color32(255, 255, 255, (byte)(dx * dx + dy * dy <= 1f ? 255 : 0));
                }
            disk.SetPixels32(px); disk.Apply();
            mat.SetTexture("_BaseColorMap", disk);
            mat.SetFloat("_Smoothness", 0.85f);
            UnityEngine.Rendering.HighDefinition.HDMaterial.SetAlphaClipping(mat, true);
            mat.SetFloat("_AlphaCutoff", 0.5f);
            mat.SetFloat("_DoubleSidedEnable", 1f); mat.SetFloat("_DoubleSidedNormalMode", 0f);   // flip; ValidateMaterial sets cull and keywords
            UnityEngine.Rendering.HighDefinition.HDMaterial.ValidateMaterial(mat);
            return mat;
        }

        // ---- every frame
        private void Step()
        {
            if (!_active) return;
            SoftBodyState st = Body.State;
            if (st == null || st.ParticleCount != _particleCount || st.Volume.Count != _tetCount) { Restore("the body's particles or tets changed"); return; }
            _watch.Restart();
            _pos.SetData(st.Positions, 0, 0, _particleCount);
            Matrix4x4 simToDraw = _drawObject.transform.worldToLocalMatrix * Body.SimToWorld;
            _cmd.Clear();
            _cmd.BeginSample(_sampler);
            _cmd.SetComputeMatrixParam(_cs, "_SimToDraw", simToDraw);
            _cmd.DispatchCompute(_cs, _kTet, (_tetCount + 63) / 64, 1, 1);
            _cmd.DispatchCompute(_cs, _kNode, (_particleCount + 63) / 64, 1, 1);
            _cmd.DispatchCompute(_cs, Mode == DrawMode.Mesh ? _kMesh : _kSplat, (_pointCount + 63) / 64, 1, 1);
            _cmd.EndSample(_sampler);
            Graphics.ExecuteCommandBuffer(_cmd);
            Bounds wb = Body.WorldBounds;
            wb.Expand(0.01f);
            _mesh.bounds = TransformBounds(_drawObject.transform.worldToLocalMatrix, wb);
            _watch.Stop();
            _mainMs += _watch.Elapsed.TotalMilliseconds; _frames++;
            if (_recorder.isValid && _recorder.gpuElapsedNanoseconds > 0) { _gpuMs += _recorder.gpuElapsedNanoseconds * 1e-6; _gpuFrames++; }
            if (_frames >= 300)
            {
                Debug.Log("Surgeo: rest field draw (" + Mode + ") main thread " + (_mainMs / _frames).ToString("0.000") + " ms a frame, skinning GPU " +
                          (_gpuFrames > 0 ? (_gpuMs / _gpuFrames).ToString("0.000") + " ms" : "not measured (no GPU recorder)") + " (" + _frames + " frames).");
                _mainMs = 0; _gpuMs = 0; _frames = 0; _gpuFrames = 0;
            }
        }

        private static Bounds TransformBounds(Matrix4x4 m, Bounds b)
        {
            Vector3 c = m.MultiplyPoint3x4(b.center), e = b.extents;
            Vector3 x = m.MultiplyVector(new Vector3(e.x, 0, 0)), y = m.MultiplyVector(new Vector3(0, e.y, 0)), z = m.MultiplyVector(new Vector3(0, 0, e.z));
            Vector3 ext = new Vector3(Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x), Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y), Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z));
            return new Bounds(c, ext * 2f);
        }

        private void OnTopologyChanged(SoftBodyObject b) => Restore("a cut or tear changed the body (phase 2 handles cuts)");

        private void Restore(string why)
        {
            if (!_active) return;
            _active = false;
            if (_oldRenderer != null) _oldRenderer.enabled = true;
            if (_drawObject != null) Destroy(_drawObject);
            Debug.Log("Surgeo: rest field draw off, old drawing back: " + why + ".");
            Release();
        }

        private void Release()
        {
            if (_afterStep != null) { SoftBodyManager.RemoveAfterStep(_afterStep); _afterStep = null; }
            if (Body != null) Body.TopologyChanged -= OnTopologyChanged;
            foreach (ComputeBuffer b in new[] { _pos, _tets, _dmInv, _vol, _fv, _nodePtr, _nodeTets, _nodeInvVol, _nodeF, _points }) b?.Release();
            _pos = _tets = _dmInv = _vol = _fv = _nodePtr = _nodeTets = _nodeInvVol = _nodeF = _points = null;
            _vb?.Dispose(); _vb = null;
            _cmd?.Release(); _cmd = null;
        }

        private void OnDestroy()
        {
            if (_active && _oldRenderer != null) _oldRenderer.enabled = true;
            _active = false;
            Release();
        }

        /// <summary>A 3x3 in doubles for the one-time rest set up (columns c0 c1 c2).</summary>
        private struct Matrix3
        {
            public double M00, M01, M02, M10, M11, M12, M20, M21, M22;
            public static Matrix3 FromColumns(Vec3 a, Vec3 b, Vec3 c) => new Matrix3 { M00 = a.x, M10 = a.y, M20 = a.z, M01 = b.x, M11 = b.y, M21 = b.z, M02 = c.x, M12 = c.y, M22 = c.z };
            public float Determinant() => (float)(M00 * (M11 * M22 - M12 * M21) - M01 * (M10 * M22 - M12 * M20) + M02 * (M10 * M21 - M11 * M20));
            public Matrix3 Inverse()
            {
                double d = M00 * (M11 * M22 - M12 * M21) - M01 * (M10 * M22 - M12 * M20) + M02 * (M10 * M21 - M11 * M20);
                double i = Math.Abs(d) > 1e-30 ? 1.0 / d : 0.0;
                return new Matrix3
                {
                    M00 = (M11 * M22 - M12 * M21) * i, M01 = (M02 * M21 - M01 * M22) * i, M02 = (M01 * M12 - M02 * M11) * i,
                    M10 = (M12 * M20 - M10 * M22) * i, M11 = (M00 * M22 - M02 * M20) * i, M12 = (M02 * M10 - M00 * M12) * i,
                    M20 = (M10 * M21 - M11 * M20) * i, M21 = (M01 * M20 - M00 * M21) * i, M22 = (M00 * M11 - M01 * M10) * i,
                };
            }
            public Matrix3 Transposed() => new Matrix3 { M00 = M00, M01 = M10, M02 = M20, M10 = M01, M11 = M11, M12 = M21, M20 = M02, M21 = M12, M22 = M22 };
            public Vector3 Mul(Vector3 v) => new Vector3((float)(M00 * v.x + M01 * v.y + M02 * v.z), (float)(M10 * v.x + M11 * v.y + M12 * v.z), (float)(M20 * v.x + M21 * v.y + M22 * v.z));
            public void WriteRowMajor(float[] dst, int at)
            {
                dst[at] = (float)M00; dst[at + 1] = (float)M01; dst[at + 2] = (float)M02;
                dst[at + 3] = (float)M10; dst[at + 4] = (float)M11; dst[at + 5] = (float)M12;
                dst[at + 6] = (float)M20; dst[at + 7] = (float)M21; dst[at + 8] = (float)M22;
            }
        }
    }
}
