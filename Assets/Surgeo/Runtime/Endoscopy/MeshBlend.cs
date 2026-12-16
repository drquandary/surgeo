using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Moves static meshes between two shapes: every entry has the mesh at weight 0 (From) and at weight 1 (To), with the
    /// same vertices and triangles. At 0 and 1 the renderer shows the mesh asset itself (no cost); between them a working
    /// copy gets the blended positions and normals (straight lines from one to the other) once per change. Used for the
    /// abdominal wall when the abdomen is filled with gas (<see cref="Surgeo.Core.Tissue.Pneumoperitoneum"/>) and for
    /// organs that slide when the table tilts.
    /// The renderers should be dynamic geometry for ray tracing (the scene builder sets it).
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Mesh Blend")]
    public sealed class MeshBlend : MonoBehaviour
    {
        [Serializable]
        public struct Entry
        {
            public MeshFilter Filter;
            public Mesh From;
            public Mesh To;
        }

        public string Label = "blend";
        public List<Entry> Entries = new List<Entry>();
        [Tooltip("Renderers shown only from this weight on (for example the lining of the gas filled cavity).")]
        public List<Renderer> ShowFrom = new List<Renderer>();
        public float ShowFromWeight = 0.98f;
        [Range(0f, 1f)] public float Weight;
        [Tooltip("The blend worked out in Burst and written without the mesh working out its bounds again (in C# the wall's blend was 47 ms a frame, p30, step 2; which part of it was suspected, not measured).")]
        public bool UseBurst = true;

        public bool Animating => _animation != null;

        float _applied = -1f;
        string _costName;
        Mesh[] _work;
        Vector3[][] _fromV, _toV, _fromN, _toN, _curV, _curN;
        int[][] _moved;
        Coroutine _animation;

        readonly List<Mesh> _tiltCopies = new List<Mesh>();

        void OnEnable()
        {
            string path = SurgeoCommandLine.RawValue("-surgeo-tilt-file");
            if (Label == "Table tilt" && _tiltCopies.Count == 0 && !string.IsNullOrEmpty(path))
                LoadTilt(path);
            Apply(true);
        }

        // Replace all targets together, before either the simulation or the
        // renderer caches them. A mismatched file leaves every asset unchanged.
        void LoadTilt(string path)
        {
            try
            {
                var replacements = new Dictionary<int, Vector3[]>();
                using (var r = new System.IO.BinaryReader(System.IO.File.OpenRead(path)))
                {
                    if (r.ReadUInt32() != 0x31305453 || r.ReadInt32() != Entries.Count)
                        throw new System.IO.InvalidDataException("unexpected version or count");
                    Vector3 ReadPoint() => new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                    for (int j = 0; j < Entries.Count; j++)
                    {
                        int len = r.ReadInt32();
                        if (len <= 0 || len > 1024) throw new System.IO.InvalidDataException("name length");
                        string label = System.Text.Encoding.UTF8.GetString(r.ReadBytes(len));
                        int i = Entries.FindIndex(x => x.Filter != null && x.Filter.name == label);
                        if (i < 0 || replacements.ContainsKey(i))
                            throw new System.IO.InvalidDataException("unknown or duplicate organ " + label);
                        Entry e = Entries[i];
                        int n = r.ReadInt32();
                        if (e.From.vertexCount != n || e.To.vertexCount != n)
                            throw new System.IO.InvalidDataException("topology changed on " + label);
                        Vector3[] a = e.From.vertices, b = e.To.vertices, target = new Vector3[n];
                        Transform frame = e.Filter.transform;
                        for (int k = 0; k < n; k++)
                        {
                            Vector3 start = ReadPoint(), old = ReadPoint(), end = ReadPoint();
                            if (!(Vector3.Distance(frame.TransformPoint(a[k]), start) < 0.00005f &&
                                  Vector3.Distance(frame.TransformPoint(b[k]), old) < 0.00005f &&
                                  Vector3.Distance(end, start) <= 0.06f))
                                throw new System.IO.InvalidDataException("endpoint mismatch on " + label);
                            target[k] = frame.InverseTransformPoint(end);
                        }
                        replacements.Add(i, target);
                    }
                    if (r.BaseStream.Position != r.BaseStream.Length) throw new System.IO.InvalidDataException("extra data");
                }
                var updated = new List<Entry>(Entries);
                foreach (var item in replacements)
                {
                    Entry e = Entries[item.Key];
                    e.To = Instantiate(e.To);
                    _tiltCopies.Add(e.To);
                    e.To.vertices = item.Value;
                    e.To.RecalculateNormals();
                    e.To.RecalculateBounds();
                    updated[item.Key] = e;
                }
                Entries = updated;
                Debug.Log("[Surgeo] Shared tilt installed for " + updated.Count + " meshes.");
            }
            catch (Exception e)
            {
                foreach (Mesh mesh in _tiltCopies) Destroy(mesh);
                _tiltCopies.Clear();
                Debug.LogError("[Surgeo] Shared tilt rejected, original targets retained: " + e.Message);
            }
        }

        float _lastSeen = -1f;

        void Update()
        {
            // a weight that has stopped short of a blend step is blended now (with -surgeo-blend-step)
            bool settled = Mathf.Approximately(Weight, _lastSeen);
            _lastSeen = Weight;
            if (!Mathf.Approximately(Weight, _applied)) Apply(settled);
        }

        /// <summary>
        /// Sets the weight: applied now, or, during a physics step, in the next Update (a coroutine that steps with the
        /// physics runs many times in one slow frame, and blending the wall each time made the frame slower still).
        /// </summary>
        public void SetWeight(float weight)
        {
            if (_animation != null) { StopCoroutine(_animation); _animation = null; }
            Weight = Mathf.Clamp01(weight);
            if (!Time.inFixedTimeStep) Apply(false);
        }

        /// <summary>Changes the weight to the target over seconds (smooth start and end).</summary>
        public Coroutine AnimateTo(float target, float seconds)
        {
            if (_animation != null) StopCoroutine(_animation);
            _animation = StartCoroutine(Animate(Mathf.Clamp01(target), Mathf.Max(0.01f, seconds)));
            return _animation;
        }

        IEnumerator Animate(float target, float seconds)
        {
            float from = Weight;
            for (float t = 0f; t < seconds; t += Time.deltaTime)
            {
                float s = Mathf.Clamp01(t / seconds);
                Weight = Mathf.Lerp(from, target, s * s * (3f - 2f * s));
                Apply(false);
                yield return null;
            }
            Weight = target;
            Apply(true);
            _animation = null;
        }

        /// <summary>
        /// -surgeo-blend-step S: while a blend moves, its meshes are blended again only when the weight has moved S (0..1)
        /// since the last blend, and at 0 and 1 (the insufflation blended the wall every frame: 16 ms of step 2's 58 ms,
        /// w1grasp). 0 (default): every change, as before.
        /// </summary>
        static readonly float MinStep = float.TryParse(SurgeoCommandLine.RawValue("-surgeo-blend-step"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float bs) ? Mathf.Clamp(bs, 0f, 0.25f) : 0f;

        void Apply(bool force)
        {
            if (!force && Mathf.Approximately(Weight, _applied)) return;
            if (!force && MinStep > 0f && Weight > 0f && Weight < 1f && _applied >= 0f && Mathf.Abs(Weight - _applied) < MinStep) return;
            long cost = FrameCost.Begin();
            _applied = Weight;
            foreach (Renderer r in ShowFrom) if (r != null) r.enabled = Weight >= ShowFromWeight;
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry e = Entries[i];
                if (e.Filter == null || e.From == null || e.To == null) continue;
                if (StackedBlend.Owns(e.Filter)) continue;      // a mesh more than one blend moves: StackedBlend writes their sum (none without -surgeo-data-moves-embed)
                if (Weight <= 0f) { if (e.Filter.sharedMesh != e.From) e.Filter.sharedMesh = e.From; continue; }
                if (Weight >= 1f) { if (e.Filter.sharedMesh != e.To) e.Filter.sharedMesh = e.To; continue; }
                Blend(i, e);
            }
            FrameCost.End(_costName ??= "MeshBlend " + Label, cost);
        }

        void Blend(int i, Entry e)
        {
            int n = Entries.Count;
            if (_work == null || _work.Length != n)
            {
                _work = new Mesh[n];
                _fromV = new Vector3[n][]; _toV = new Vector3[n][]; _fromN = new Vector3[n][]; _toN = new Vector3[n][];
                _curV = new Vector3[n][]; _curN = new Vector3[n][]; _moved = new int[n][];
            }
            if (_work[i] == null)
            {
                _fromV[i] = e.From.vertices; _toV[i] = e.To.vertices;
                _fromN[i] = e.From.normals; _toN[i] = e.To.normals;
                if (_toV[i].Length != _fromV[i].Length) { Debug.LogWarning("Surgeo: mesh blend '" + Label + "': " + e.From.name + " and " + e.To.name + " differ in vertex count."); return; }
                _work[i] = Instantiate(e.From);
                _work[i].name = e.From.name + " (blend)";
                _work[i].MarkDynamic();
                // Only the vertices that move are blended (a wall part moves only near the dome; the rest stay).
                var moved = new List<int>();
                for (int k = 0; k < _fromV[i].Length; k++)
                {
                    bool m = (_toV[i][k] - _fromV[i][k]).sqrMagnitude > 1e-14f;
                    if (!m && _fromN[i] != null && _toN[i] != null && k < _fromN[i].Length && k < _toN[i].Length) m = (_toN[i][k] - _fromN[i][k]).sqrMagnitude > 1e-10f;
                    if (m) moved.Add(k);
                }
                _moved[i] = moved.ToArray();
                _curV[i] = (Vector3[])_fromV[i].Clone();
                bool normals = _fromN[i] != null && _toN[i] != null && _fromN[i].Length == _fromV[i].Length && _toN[i].Length == _fromV[i].Length;
                _curN[i] = normals ? (Vector3[])_fromN[i].Clone() : null;
            }
            Vector3[] a = _fromV[i], b = _toV[i], v = _curV[i];
            float w = Weight;
            int[] idx = _moved[i];
            Vector3[] na = _fromN[i], nb = _toN[i], nn = _curN[i];
            if (UseBurst)
            {
                BlendBurst(a, b, v, na, nb, nn, idx, w);
                // The bounds are set below from both shapes: the mesh need not work them out from the vertices.
                const MeshUpdateFlags keep = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
                _work[i].SetVertices(v, 0, v.Length, keep);
                if (nn != null) _work[i].SetNormals(nn, 0, nn.Length, keep);
            }
            else
            {
                for (int j = 0; j < idx.Length; j++) { int k = idx[j]; v[k] = a[k] + (b[k] - a[k]) * w; }
                _work[i].SetVertices(v);
                if (nn != null)
                {
                    for (int j = 0; j < idx.Length; j++) { int k = idx[j]; nn[k] = (na[k] + (nb[k] - na[k]) * w).normalized; }
                    _work[i].SetNormals(nn);
                }
            }
            s_Versions[_work[i]] = (s_Versions.TryGetValue(_work[i], out int ver) ? ver : 0) + 1;
            _work[i].bounds = Encapsulate(e.From.bounds, e.To.bounds);
            // The same working mesh stays on the filter (assigning it again costs the renderer an update).
            if (e.Filter.sharedMesh != _work[i]) e.Filter.sharedMesh = _work[i];
        }

        static Bounds Encapsulate(Bounds a, Bounds b) { a.Encapsulate(b); return a; }

        static unsafe void BlendBurst(Vector3[] a, Vector3[] b, Vector3[] v, Vector3[] na, Vector3[] nb, Vector3[] nn, int[] idx, float w)
        {
            if (idx.Length == 0) return;
            fixed (Vector3* pa = a) fixed (Vector3* pb = b) fixed (Vector3* pv = v)
            fixed (Vector3* pna = na) fixed (Vector3* pnb = nb) fixed (Vector3* pnn = nn)
            fixed (int* pi = idx)
            {
                new BlendJob { A = (float3*)pa, B = (float3*)pb, V = (float3*)pv, NA = (float3*)pna, NB = (float3*)pnb, N = (float3*)pnn, Idx = pi, Count = idx.Length, W = w, Normals = nn != null }.Run();
            }
        }

        [BurstCompile]
        unsafe struct BlendJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* A, B, V, NA, NB, N;
            [NativeDisableUnsafePtrRestriction] public int* Idx;
            public int Count;
            public float W;
            public bool Normals;

            public void Execute()
            {
                for (int j = 0; j < Count; j++) { int k = Idx[j]; V[k] = A[k] + (B[k] - A[k]) * W; }
                if (!Normals) return;
                for (int j = 0; j < Count; j++)
                {
                    int k = Idx[j];
                    float3 n = NA[k] + (NB[k] - NA[k]) * W;
                    float l = math.length(n);
                    // As Vector3.normalized: zero at or under 1e-5.
                    N[k] = l > 1e-5f ? n / l : float3.zero;
                }
            }
        }

        static readonly System.Collections.Generic.Dictionary<Mesh, int> s_Versions = new System.Collections.Generic.Dictionary<Mesh, int>();

        /// <summary>How many times a blend wrote this working mesh's vertices (0 for any other mesh): a reader that keeps its own copy of a mesh's shape (OrganGive) knows when to take it again.</summary>
        public static int VersionOf(Mesh m) => m != null && s_Versions.TryGetValue(m, out int v) ? v : 0;

        /// <summary>Another writer of a working mesh (OrganGive, WallDent) wrote its vertices: its count goes up, so readers that skip a mesh whose count has not changed (the static boundary) read it again.</summary>
        /// <summary>The most a local length is stretched in the world by t (its longest axis).</summary>
        public static float Stretch(Transform t)
        {
            Matrix4x4 m = t.localToWorldMatrix;
            return Mathf.Max(((Vector3)m.GetColumn(0)).magnitude, Mathf.Max(((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude));
        }

        public static void Wrote(Mesh m) { if (m != null) s_Versions[m] = VersionOf(m) + 1; }

        void OnDestroy()
        {
            foreach (Mesh mesh in _tiltCopies) if (mesh != null) Destroy(mesh);
            if (_work == null) return;
            foreach (Mesh m in _work) if (m != null) { s_Versions.Remove(m); Destroy(m); }
        }
    }
}
