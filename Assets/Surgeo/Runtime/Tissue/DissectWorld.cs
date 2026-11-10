using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The organs simulated the Dissectible Anatomy way (McGraw and Myers; github.com/temcgraw/dissectible_anatomy): every
    /// organ in the world is a lattice of particles in ONE solver on the GPU (Resources/Surgeo/DissectWorld.compute):
    /// lattice shape matching over 4x4x4 blocks, particle against particle collision through a uniform grid (any two
    /// particles nearer than their two radii are pushed apart, whichever organs they belong to), and the splats that are
    /// drawn are carried by the same particles. Two organs that touch as built share blocks: that is what glues them; a
    /// block that is broken lets them part, and from then on only the collision acts between them.
    ///
    /// First milestone: the liver (its segments) and the gall bladder. What is not in the world yet (the other organs, the
    /// lining) is two distance fields its particles are kept out of; the instruments are shapes that push its particles.
    /// The gall bladder's old soft body stays as the handle the surgery script works on (grasps, probes): its particles
    /// ride in the lattice, their holds go to the lattice, and its state is read back from the GPU; the manager no longer
    /// steps it (ExternallyStepped) and the tissue bed's holds are off (the shared blocks hold it; TissueBed.Release
    /// breaks them band by band).
    ///
    ///   -surgeo-dissect-world [mm]            on (particle spacing, world; default 3)
    ///   -surgeo-dissect-world-organs a;b      static organs taken in, by name part (default the liver's parts)
    ///   -surgeo-dissect-world-substeps n      (6)   -iters n (1)   -collide n (3 passes a substep)
    ///   -surgeo-dissect-world-ae f (0.5)      -beta f (0.5)   -omega f (0.33)   -damp f (0.985 a substep)
    ///   -surgeo-dissect-world-gravity f       m/s2 along the scene's gravity (default 0: no support tissue yet)
    ///   -surgeo-dissect-world-splat mm (1.0)  -body-splat mm (0.4): splat spacing of the static organs and of the body
    ///   -surgeo-dissect-world-field-every n   frames between rebuilds of the other organs' field when they moved (150; 0 never)
    /// Logs start with "[Surgeo] Dissect world".
    /// </summary>
    [DefaultExecutionOrder(1001)]
    public sealed class DissectWorld : MonoBehaviour
    {
        public static readonly bool On = SurgeoCommandLine.Has("-surgeo-dissect-world");
        public static DissectWorld Instance { get; private set; }
        const string BodyPrefix = "Gall bladder";
        static string[] s_OrganParts;

        static float Arg(string flag, float fallback)
        {
            string s = SurgeoCommandLine.RawValue(flag);
            return !string.IsNullOrEmpty(s) && !s.StartsWith("-") && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v > 0 ? v : fallback;
        }

        static string[] OrganParts()
        {
            if (s_OrganParts != null) return s_OrganParts;
            string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-organs");
            s_OrganParts = (string.IsNullOrEmpty(s) || s.StartsWith("-") ? "Hepatovenous segment;Caudate lobe of liver" : s).Split(';');
            return s_OrganParts;
        }

        static string[][] s_More;

        /// <summary>
        /// The other organs in the world, each entry a body of its own (names joined by + are one body, e.g. the stomach
        /// and the duodenum): -surgeo-dissect-world-more "A+B;C" ("none" for only the liver and the gall bladder). A name
        /// is the part's name without its FJ number, whole; one ending in * may lie anywhere in it.
        /// </summary>
        static string[][] MoreParts()
        {
            if (s_More != null) return s_More;
            string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-more");
            if (string.IsNullOrEmpty(s) || s.StartsWith("-")) s = "Stomach+Duodenum;Transverse colon+Ascending colon";
            var list = new List<string[]>();
            if (!string.Equals(s.Trim(), "none", StringComparison.OrdinalIgnoreCase))
                foreach (string e in s.Split(';'))
                {
                    var names = new List<string>();
                    foreach (string nm in e.Split('+')) if (nm.Trim().Length > 0) names.Add(nm.Trim());
                    if (names.Count > 0) list.Add(names.ToArray());
                }
            s_More = list.ToArray();
            return s_More;
        }

        static string Bare(string name)
        {
            if (name.Length > 3 && name[0] == 'F' && name[1] == 'J' && char.IsDigit(name[2])) { int sp = name.IndexOf(' '); if (sp > 0) return name.Substring(sp + 1).Trim(); }
            return name.Trim();
        }

        static bool LiverPart(string name)
        {
            foreach (string p in OrganParts()) if (p.Trim().Length > 0 && name.IndexOf(p.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>The body a static part belongs to: 1 the liver (the gall bladder is glued to it), 2 and up the others, 0 not in the world.</summary>
        static int ClassOf(string name)
        {
            if (LiverPart(name)) return 1;
            string bare = Bare(name);
            string[][] more = MoreParts();
            for (int c = 0; c < more.Length && c < 60; c++)
                foreach (string part in more[c])
                {
                    if (part.EndsWith("*")) { if (bare.IndexOf(part.TrimEnd('*').Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return c + 2; }
                    else if (string.Equals(bare, part, StringComparison.OrdinalIgnoreCase)) return c + 2;
                }
            return 0;
        }

        /// <summary>A static organ the world simulates and draws (StaticSplatRenderer leaves it alone).</summary>
        public static bool ClaimsStatic(string name)
        {
            if (!On || string.IsNullOrEmpty(name)) return false;
            return ClassOf(name) > 0;
        }

        /// <summary>A soft body the world simulates and draws (SoftBodySplatRenderer leaves it alone).</summary>
        public static bool ClaimsBody(string name) => On && !string.IsNullOrEmpty(name) && name.StartsWith(BodyPrefix, StringComparison.Ordinal);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!On) return;
            var go = new GameObject("Surgeo dissect world");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<DissectWorld>();
            SceneManager.sceneLoaded += (s, m) => { if (Instance != null) Instance.Rearm(); };
        }

        // ------------------------------------------------------------------ settings

        float _h, _radius;
        int _substeps, _iters, _collide;
        float _ae, _beta, _omega, _damp, _gravity, _splatMm, _bodySplatMm;
        int _fieldEvery;
        /// <summary>The step's solver passes recorded this many times (-surgeo-dissect-world-repeat K: a bench of the GPU cost from the frame time; the motion is then K steps a frame).</summary>
        int _repeat = 1;

        // ------------------------------------------------------------------ lattice

        sealed class Organ
        {
            public string Name;
            public Transform T;
            public MeshRenderer Renderer;
            public MeshFilter Filter;
            public SoftBodyObject Body;
            public int Group;
            public int Class = 1;         // the body it belongs to (ClassOf); blocks, splats and anchors keep to one
            public Vector3[] V;          // world, as built
            public int[] Tris, TriSub;
            public int SubCount = 1;
            public int Nodes;
            public readonly List<Vector3> SplatAt = new List<Vector3>(), SplatN = new List<Vector3>();
            public readonly List<int> SplatSub = new List<int>();
            public int SplatFirst, SplatCount;
            public float Half;
            public Mesh Mesh;
            public GraphicsBuffer Vb;
            public GameObject Draw;
            public Matrix4x4 ToLocal;
        }

        readonly List<Organ> _organs = new List<Organ>();
        SoftBodyObject _body;
        Organ _bodyOrgan;
        TissueBed _bed;
        Vector3 _origin;
        int _nx, _ny, _nz, _nodes, _regions, _points;
        int[] _nodeAt;                 // lattice cell to particle (-1 none)
        int[] _owner;                  // lattice cell to organ + 1
        int[] _info;
        Vector3[] _rest;
        int[] _regOn, _regBand;
        float _releasedSeen = -1f;
        Bounds _box;
        bool _built, _failed;
        int _armFrame, _tries;

        // ------------------------------------------------------------------ GPU

        struct GpuShape { public float4 A, B, C, Axis, He, Rot; }
        struct GpuAtt { public float4 Tc, Nw; public int Mode, Pad0, Pad1, Pad2; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct WSplat { public Vector3 Rest; public float Sub; public Vector3 N; public float Pad; public int4 N0, N1; public float4 W0, W1; }

        ComputeShader _cs;
        int _kPredict, _kRegion, _kGoal, _kEmbed, _kGather, _kShapes, _kClear, _kInsert, _kCollide, _kApply, _kVelocity, _kOutput, _kNodeF, _kSkin;
        ComputeBuffer _gX, _gPrev, _gV, _gDx, _gRest, _gInfo, _gNodeReg, _gRegNodes, _gRegRestMean, _gRegMass, _gRegInvAqq, _gRegOn, _gRegAlt, _gRegXMean, _gRegF, _gRegQ,
            _gEmbN, _gEmbW, _gEmbInvW2, _gKind, _gKin, _gDp, _gNodePtStart, _gNodePtItems, _gAtt, _gAttStart, _gAttItems, _gShapes, _gDistA, _gDistB, _gBaseA, _gBaseB,
            _gGridCount, _gGridSlots, _gStats, _gOut, _gNodeF, _gSplats, _gPtOff, _gDrive;
        CommandBuffer _cmd;
        Vector3 _gridOrigin; int _gx, _gy, _gz;
        int[] _kind; Vector3[] _kin;
        GpuAtt[] _att = new GpuAtt[1024]; int[] _attStart, _attItems = new int[1024], _attFill;
        GpuShape[] _shapes = new GpuShape[64];
        readonly Collider[] _colliders = new Collider[256];
        readonly uint[] _zero = new uint[12];
        StaticDistanceField _others, _lining;
        int _othersVersion = int.MinValue, _liningVersion = int.MinValue, _fieldFrame, _fieldBuilds;
        long _fieldHash;
        OrganGive _give;
        MeshBlend[] _driveBlends = new MeshBlend[0]; Vector3[][] _driveD; float[] _driveW; Vector3[] _drive; float _pullMax;
        readonly List<MeshFilter> _otherMeshes = new List<MeshFilter>();
        readonly List<Vector3> _corners = new List<Vector3>(1 << 16), _fronts = new List<Vector3>(1 << 14), _vertsScratch = new List<Vector3>(1 << 14);
        readonly List<int> _ids = new List<int>(1 << 16);

        struct Pending { public AsyncGPUReadbackRequest Out, Stats; public int Step; public bool HasOut; }
        readonly List<Pending> _pending = new List<Pending>(8);
        Action _afterStep;
        int _step, _applied, _leaving;
        float _dt;

        // statistics
        static CustomSampler s_Sampler;
        static Recorder s_Recorder;
        readonly Stopwatch _watch = new Stopwatch();
        double _mainMs, _gpuMs, _applyMs; int _frames, _gpuFrames, _lagSum, _statSteps;
        readonly long[] _pairSum = new long[4]; uint _deepest, _deepestEver, _overfull, _farStatic, _farBody, _nan, _pushA, _pushB; long _pairsEver;
        int _shapeCount, _attCount;

        // ------------------------------------------------------------------ life cycle

        void Rearm() { Release(); _failed = false; _tries = 0; _armFrame = Time.frameCount; }

        void Awake() { _armFrame = Time.frameCount; }

        void OnDestroy() { Release(); if (Instance == this) Instance = null; }

        void FixedUpdate()
        {
            if (_failed) return;
            if (!_built)
            {
                if (Time.frameCount - _armFrame < 5) return;
                try { TryBuild(); }
                catch (Exception e) { Debug.LogError("[Surgeo] Dissect world: build failed, the scene stays as it was: " + e); _failed = true; Release(); }
                return;
            }
            Step(Time.fixedDeltaTime);
            if (_afterStep == null) ApplyReadback();
        }

        void Release()
        {
            if (_afterStep != null) { SoftBodyManager.RemoveAfterStep(_afterStep); _afterStep = null; }
            _pending.Clear();
            void R(ref ComputeBuffer b) { b?.Release(); b = null; }
            R(ref _gX); R(ref _gPrev); R(ref _gV); R(ref _gDx); R(ref _gRest); R(ref _gInfo); R(ref _gNodeReg); R(ref _gRegNodes); R(ref _gRegRestMean); R(ref _gRegMass);
            R(ref _gRegInvAqq); R(ref _gRegOn); R(ref _gRegAlt); R(ref _gRegXMean); R(ref _gRegF); R(ref _gRegQ); R(ref _gEmbN); R(ref _gEmbW); R(ref _gEmbInvW2); R(ref _gKind);
            R(ref _gKin); R(ref _gDp); R(ref _gNodePtStart); R(ref _gNodePtItems); R(ref _gAtt); R(ref _gAttStart); R(ref _gAttItems); R(ref _gShapes); R(ref _gDistA); R(ref _gDistB);
            R(ref _gBaseA); R(ref _gBaseB); R(ref _gGridCount); R(ref _gGridSlots); R(ref _gStats); R(ref _gOut); R(ref _gNodeF); R(ref _gSplats); R(ref _gPtOff); R(ref _gDrive);
            _cmd?.Release(); _cmd = null;
            foreach (Organ o in _organs)
            {
                o.Vb?.Dispose();
                if (o.Draw != null) Destroy(o.Draw);
                if (o.Mesh != null) Destroy(o.Mesh);
                if (o.Renderer != null) o.Renderer.forceRenderingOff = false;
            }
            _organs.Clear();
            if (_body != null) _body.ExternallyStepped = false;
            if (_bed != null) _bed.Suspended = false;
            _body = null; _bodyOrgan = null; _bed = null;
            _others?.Dispose(); _lining?.Dispose(); _others = null; _lining = null;
            _othersVersion = _liningVersion = int.MinValue;
            _built = false;
        }

        // ------------------------------------------------------------------ build

        void TryBuild()
        {
            _tries++;
            SoftBodyObject body = null;
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                if (ClaimsBody(b.name) && b.isActiveAndEnabled) { body = b; break; }
            OrganGive give = null;
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None)) { give = g; break; }
            if (body == null || give == null || body.State == null || !body.IsReady)
            {
                if (_tries == 600) { Debug.LogWarning("[Surgeo] Dissect world: no '" + BodyPrefix + "' soft body or no organ give in the scene after 600 frames; off."); _failed = true; }
                return;
            }
            if (!SystemInfo.supportsComputeShaders) { Debug.LogError("[Surgeo] Dissect world: no compute shaders on this device; off."); _failed = true; return; }
            _cs = Resources.Load<ComputeShader>("Surgeo/DissectWorld");
            if (_cs == null) { Debug.LogError("[Surgeo] Dissect world: Resources/Surgeo/DissectWorld.compute not found; off."); _failed = true; return; }
            _cs = Instantiate(_cs);
            var watch = Stopwatch.StartNew();

            _h = Arg("-surgeo-dissect-world", 3f) * 1e-3f; _radius = 0.5f * _h;
            _substeps = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-substeps", 6f));
            _iters = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-iters", 1f));
            _collide = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-collide", 3f));
            _ae = Mathf.Clamp01(Arg("-surgeo-dissect-world-ae", 0.5f)); _beta = Mathf.Clamp01(Arg("-surgeo-dissect-world-beta", 0.5f));
            _omega = Mathf.Clamp01(Arg("-surgeo-dissect-world-omega", 0.33f)); _damp = Mathf.Clamp01(Arg("-surgeo-dissect-world-damp", 0.985f));
            _gravity = Arg("-surgeo-dissect-world-gravity", 0f);
            _splatMm = Arg("-surgeo-dissect-world-splat", 1.0f); _bodySplatMm = Arg("-surgeo-dissect-world-body-splat", 0.4f);
            _fieldEvery = SurgeoCommandLine.RawValue("-surgeo-dissect-world-field-every") == "0" ? 0 : (int)Arg("-surgeo-dissect-world-field-every", 150f);
            _repeat = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-repeat", 1f));
            _pullMax = Arg("-surgeo-dissect-world-pull", 0.1f) * 1e-3f;
            _give = give; _body = body;

            // ---- the organs: the body first, then the static ones
            SoftBodyState st = body.State;
            Matrix4x4 s2w = body.SimToWorld;
            {
                var o = new Organ { Name = body.name, T = body.transform, Renderer = body.GetComponent<MeshRenderer>(), Body = body, Group = 1 };
                int np = st.ParticleCount;
                o.V = new Vector3[np];
                for (int i = 0; i < np; i++) o.V[i] = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(st.RestPositions[i]));
                int[] tris = st.GetSurfaceTriangles(out int[] slotToCompact);
                var sub = new int[tris.Length / 3];
                for (int slot = 0; slot < slotToCompact.Length; slot++)
                {
                    int ci = slotToCompact[slot];
                    if (ci >= 0 && ci < sub.Length && slot < st.SurfaceTriangleSubMesh.Count) sub[ci] = st.SurfaceTriangleSubMesh.Items[slot];
                }
                var outer = new List<int>(tris.Length);
                for (int t = 0; t < sub.Length; t++) if (sub[t] == 0) { outer.Add(tris[3 * t]); outer.Add(tris[3 * t + 1]); outer.Add(tris[3 * t + 2]); }
                o.Tris = outer.ToArray(); o.TriSub = new int[o.Tris.Length / 3];
                o.ToLocal = body.transform.worldToLocalMatrix;
                _organs.Add(o); _bodyOrgan = o;
            }
            foreach (MeshFilter f in give.Organs)
            {
                if (f == null || f.sharedMesh == null || !ClaimsStatic(f.name)) continue;
                Mesh m = f.sharedMesh;
                if (!m.isReadable) { Debug.LogWarning("[Surgeo] Dissect world: '" + f.name + "' mesh is not readable; left out."); continue; }
                var o = new Organ { Name = f.name, T = f.transform, Renderer = f.GetComponent<MeshRenderer>(), Filter = f, Group = 2, Class = ClassOf(f.name) };
                Vector3[] v = m.vertices;
                Matrix4x4 l2w = f.transform.localToWorldMatrix;
                o.V = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) o.V[i] = l2w.MultiplyPoint3x4(v[i]);
                var tl = new List<int>(); var ts = new List<int>();
                for (int sm = 0; sm < m.subMeshCount; sm++)
                {
                    if (m.GetTopology(sm) != MeshTopology.Triangles) continue;
                    int[] ix = m.GetTriangles(sm);
                    tl.AddRange(ix);
                    for (int k = 0; k < ix.Length / 3; k++) ts.Add(sm);
                }
                o.Tris = tl.ToArray(); o.TriSub = ts.ToArray(); o.SubCount = Mathf.Max(1, m.subMeshCount);
                o.ToLocal = f.transform.worldToLocalMatrix;
                if (o.Tris.Length > 0) _organs.Add(o);
            }
            if (_organs.Count < 2) { Debug.LogWarning("[Surgeo] Dissect world: no static organ matched (" + string.Join(";", OrganParts()) + "); off."); _failed = true; Release(); return; }

            // ---- one lattice for all of them
            Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
            foreach (Organ o in _organs) foreach (Vector3 p in o.V) { lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            float h = _h;
            _origin = lo - Vector3.one * (2f * h);
            _nx = Mathf.CeilToInt((hi.x - _origin.x) / h) + 3; _ny = Mathf.CeilToInt((hi.y - _origin.y) / h) + 3; _nz = Mathf.CeilToInt((hi.z - _origin.z) / h) + 3;
            long cells = (long)_nx * _ny * _nz;
            if (cells > 40_000_000) throw new InvalidOperationException("the lattice would have " + cells + " cells; raise the spacing");
            _owner = new int[cells];
            var votes = new byte[cells];
            var ownerBefore = new int[cells];   // the static organs alone (before the body takes its cells)
            for (int oi = 1; oi < _organs.Count; oi++)
            {
                Array.Clear(votes, 0, votes.Length);
                Voxelize(_organs[oi].V, _organs[oi].Tris, votes);
                for (int c = 0; c < votes.Length; c++) if (votes[c] >= 2 && _owner[c] == 0) _owner[c] = oi + 1;
            }
            // A body of several parts (the liver's segments) is also filled as one: a part whose own surface is not closed
            // (segments VI and VIII had 48 and 223 particles in run dw4, the liver was hollow there) gets its cells from
            // the whole, each given to the part that owns the nearest cell.
            int unionFilled = 0;
            {
                int topClass = 1;
                foreach (Organ o in _organs) topClass = Mathf.Max(topClass, o.Class);
                for (int cl = 1; cl <= topClass; cl++)
                {
                    var vs = new List<Vector3>(); var ts = new List<int>(); int partsIn = 0;
                    for (int oi = 1; oi < _organs.Count; oi++)
                    {
                        if (_organs[oi].Class != cl) continue;
                        int b0 = vs.Count; vs.AddRange(_organs[oi].V);
                        foreach (int t in _organs[oi].Tris) ts.Add(b0 + t);
                        partsIn++;
                    }
                    if (partsIn < 2) continue;
                    Array.Clear(votes, 0, votes.Length);
                    Voxelize(vs.ToArray(), ts.ToArray(), votes);
                    var queue = new Queue<int>();
                    for (int c = 0; c < votes.Length; c++) if (_owner[c] > 1 && _organs[_owner[c] - 1].Class == cl) queue.Enqueue(c);
                    int nxy = _nx * _ny;
                    while (queue.Count > 0)
                    {
                        int c = queue.Dequeue(); int i = c % _nx, j = (c / _nx) % _ny, k = c / nxy;
                        for (int q = 0; q < 6; q++)
                        {
                            int ii = i + (q == 0 ? 1 : q == 1 ? -1 : 0), jj = j + (q == 2 ? 1 : q == 3 ? -1 : 0), kk = k + (q == 4 ? 1 : q == 5 ? -1 : 0);
                            if (ii < 0 || jj < 0 || kk < 0 || ii >= _nx || jj >= _ny || kk >= _nz) continue;
                            int c2 = Idx(ii, jj, kk);
                            if (_owner[c2] != 0 || votes[c2] < 2) continue;
                            _owner[c2] = _owner[c]; unionFilled++;
                            queue.Enqueue(c2);
                        }
                    }
                }
            }
            Array.Copy(_owner, ownerBefore, _owner.Length);
            Array.Clear(votes, 0, votes.Length);
            Voxelize(_bodyOrgan.V, _bodyOrgan.Tris, votes);
            for (int c = 0; c < votes.Length; c++) if (votes[c] >= 2) _owner[c] = 1;
            // every particle of the old body has a lattice particle of its own organ next to it
            foreach (Vector3 p in _bodyOrgan.V)
            {
                Vector3 g = (p - _origin) / h;
                int i = Mathf.Clamp(Mathf.RoundToInt(g.x), 0, _nx - 1), j = Mathf.Clamp(Mathf.RoundToInt(g.y), 0, _ny - 1), k = Mathf.Clamp(Mathf.RoundToInt(g.z), 0, _nz - 1);
                _owner[Idx(i, j, k)] = 1;
            }
            _nodeAt = new int[cells];
            int n = 0;
            for (int c = 0; c < _owner.Length; c++) _nodeAt[c] = _owner[c] != 0 ? n++ : -1;
            _nodes = n;
            if (n == 0) throw new InvalidOperationException("no lattice particles");
            _rest = new Vector3[n]; _info = new int[n];
            var cellOf = new int[n];
            for (int k = 0; k < _nz; k++) for (int j = 0; j < _ny; j++) for (int i = 0; i < _nx; i++)
            {
                int c = Idx(i, j, k); int a = _nodeAt[c];
                if (a < 0) continue;
                _rest[a] = _origin + new Vector3(i, j, k) * h;
                Organ o = _organs[_owner[c] - 1];
                o.Nodes++;
                _info[a] = o.Group | (o.Class << 10) | ((_owner[c] - 1) << 16);
                cellOf[a] = c;
            }

            // ---- the blocks (4x4x4 at stride 2); one that spans the body and another organ glues them
            var blockId = new Dictionary<long, int>(n / 4);
            var blockOrigin = new List<Vector3Int>(n / 4);
            var nodeReg = new int[8 * n];
            for (int a = 0; a < 8 * n; a++) nodeReg[a] = -1;
            for (int a = 0; a < n; a++)
            {
                int c = cellOf[a]; int i = c % _nx, j = (c / _nx) % _ny, k = c / (_nx * _ny);
                for (int q = 0; q < 8; q++)
                {
                    // the two block origins on each axis that hold this cell: the even one at or below it, and that minus 2
                    int bx = (i & ~1) - 2 * (q & 1), by = (j & ~1) - 2 * ((q >> 1) & 1), bz = (k & ~1) - 2 * ((q >> 2) & 1);
                    long key = ((long)(bx + 4) << 42) | ((long)(by + 4) << 21) | (long)(bz + 4);
                    if (!blockId.TryGetValue(key, out int r)) { r = blockOrigin.Count; blockId[key] = r; blockOrigin.Add(new Vector3Int(bx, by, bz)); }
                    nodeReg[8 * a + q] = r;
                }
            }
            int whole = blockOrigin.Count;
            var regNodes = new List<int>(whole * 64 + 4096);
            var regAlt = new List<int>(whole * 2 + 128);
            var regOn = new List<int>(whole + 64);
            var crossOf = new List<int>();
            // A block holds one body's particles only: where two bodies meet in one (the stomach against the liver), each
            // gets its own block there, so they are not welded and only collide. The gall bladder and the liver are one
            // body here (class 1): their shared blocks are the glue, split below when the bed is released.
            var tmp64 = new int[64];
            var multi = new List<int>();
            int splitBlocks = 0;
            for (int r = 0; r < whole; r++)
            {
                Vector3Int b = blockOrigin[r];
                int first = -1; bool many = false;
                for (int q = 0; q < 64; q++)
                {
                    int i = b.x + (q & 3), j = b.y + ((q >> 2) & 3), k = b.z + (q >> 4);
                    int a = i >= 0 && j >= 0 && k >= 0 && i < _nx && j < _ny && k < _nz ? _nodeAt[Idx(i, j, k)] : -1;
                    tmp64[q] = a;
                    if (a < 0) continue;
                    int cl = (_info[a] >> 10) & 63;
                    if (first < 0) first = cl; else if (cl != first) many = true;
                }
                for (int q = 0; q < 64; q++) regNodes.Add(tmp64[q] >= 0 && ((_info[tmp64[q]] >> 10) & 63) == first ? tmp64[q] : -1);
                regAlt.Add(-1); regAlt.Add(-1); regOn.Add(1);
                if (many) multi.Add(r);
            }
            foreach (int r in multi)
            {
                Vector3Int b = blockOrigin[r];
                int first = -1;
                for (int q = 0; q < 64; q++)
                {
                    int i = b.x + (q & 3), j = b.y + ((q >> 2) & 3), k = b.z + (q >> 4);
                    int a = i >= 0 && j >= 0 && k >= 0 && i < _nx && j < _ny && k < _nz ? _nodeAt[Idx(i, j, k)] : -1;
                    tmp64[q] = a;
                    if (a >= 0 && first < 0) first = (_info[a] >> 10) & 63;
                }
                var seen = new List<int> { first };
                for (int q = 0; q < 64; q++)
                {
                    if (tmp64[q] < 0) continue;
                    int cl = (_info[tmp64[q]] >> 10) & 63;
                    if (seen.Contains(cl)) continue;
                    seen.Add(cl);
                    int id = regOn.Count;
                    for (int q2 = 0; q2 < 64; q2++)
                    {
                        int a2 = tmp64[q2];
                        bool mine = a2 >= 0 && ((_info[a2] >> 10) & 63) == cl;
                        regNodes.Add(mine ? a2 : -1);
                        if (mine) for (int sl = 0; sl < 8; sl++) if (nodeReg[8 * a2 + sl] == r) nodeReg[8 * a2 + sl] = id;
                    }
                    regAlt.Add(-1); regAlt.Add(-1); regOn.Add(1);
                    splitBlocks++;
                }
            }
            int solid = regOn.Count;
            for (int r = 0; r < solid; r++)
            {
                bool g1 = false, g2 = false;
                for (int q = 0; q < 64; q++) { int a = regNodes[r * 64 + q]; if (a >= 0) { if ((_info[a] & 255) == 1) g1 = true; else g2 = true; } }
                if (g1 && g2) crossOf.Add(r);
            }
            foreach (int r in crossOf)
            {
                for (int part = 0; part < 2; part++)
                {
                    int id = regOn.Count;
                    for (int q = 0; q < 64; q++)
                    {
                        int a = regNodes[r * 64 + q];
                        regNodes.Add(a >= 0 && ((_info[a] & 255) == 1) == (part == 0) ? a : -1);
                    }
                    regAlt[2 * r + part] = id;
                    regAlt.Add(-1); regAlt.Add(-1); regOn.Add(0);
                }
            }
            _regions = regOn.Count;
            _regOn = regOn.ToArray();
            _regBand = new int[_regions];
            var regRestMean = new Vector3[_regions]; var regMass = new float[_regions]; var regInvAqq = new float3x3[_regions];
            var regQ = new float4[_regions]; var regF = new float3x3[_regions]; var regXMean = new Vector3[_regions];
            for (int r = 0; r < _regions; r++)
            {
                Vector3 mean = Vector3.zero; int count = 0;
                for (int q = 0; q < 64; q++) { int a = regNodes[r * 64 + q]; if (a >= 0) { mean += _rest[a]; count++; } }
                if (count > 0) mean /= count;
                float3x3 aqq = float3x3.zero;
                for (int q = 0; q < 64; q++)
                {
                    int a = regNodes[r * 64 + q]; if (a < 0) continue;
                    float3 d = _rest[a] - mean;
                    aqq += new float3x3(d * d.x, d * d.y, d * d.z);
                }
                regRestMean[r] = mean; regMass[r] = Mathf.Max(1, count); regInvAqq[r] = PseudoInverse(aqq);
                regQ[r] = new float4(0, 0, 0, 1); regF[r] = float3x3.identity; regXMean[r] = mean;
                _regBand[r] = -1;
            }

            // ---- the tissue bed: off (the shared blocks hold the body); its bands of release go to the blocks
            foreach (TissueBed bed in FindObjectsByType<TissueBed>(FindObjectsSortMode.None))
                if (bed.Body == body || (bed.Layered != null && bed.Layered.Body == body)) { _bed = bed; break; }
            if (_bed != null)
            {
                _bed.Suspended = true;
                int bands = Mathf.Max(1, _bed.Bands);
                Vector3[] line = _bed.Line;
                var arc = new float[line.Length];
                for (int i = 1; i < line.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(line[i - 1], line[i]);
                float total = line.Length > 1 ? Mathf.Max(1e-6f, arc[line.Length - 1]) : 1f;
                foreach (int r in crossOf)
                {
                    Vector3 c = Vector3.zero; int cnt = 0;
                    for (int q = 0; q < 64; q++) { int a = regNodes[r * 64 + q]; if (a >= 0 && (_info[a] & 255) == 1) { c += _rest[a]; cnt++; } }
                    c /= Mathf.Max(1, cnt);
                    Vector3 local = _bed.Space != null ? _bed.Space.InverseTransformPoint(c) : c;
                    float best = float.MaxValue, at = 0f;
                    for (int i = 0; i + 1 < line.Length; i++)
                    {
                        Vector3 ab = line[i + 1] - line[i];
                        float u = Mathf.Clamp01(Vector3.Dot(local - line[i], ab) / Mathf.Max(1e-10f, ab.sqrMagnitude));
                        float d = (line[i] + ab * u - local).sqrMagnitude;
                        if (d < best) { best = d; at = (arc[i] + u * ab.magnitude) / total; }
                    }
                    _regBand[r] = Mathf.Clamp((int)(at * bands), 0, bands - 1);
                }
            }
            else foreach (int r in crossOf) _regBand[r] = 0;
            _releasedSeen = 0f;

            // ---- the anatomy that is not in the world: two fields, and how deep each particle lies in them as built
            _box = new Bounds((lo + hi) * 0.5f, hi - lo);
            Bounds fieldBox = _box; fieldBox.Expand(2f * 0.03f);
            _otherMeshes.Clear();
            foreach (MeshFilter f in give.Organs) if (f != null && !ClaimsStatic(f.name)) _otherMeshes.Add(f);
            _others = new StaticDistanceField { BackgroundWorkers = 4 };
            GatherOthers(fieldBox);
            _others.Build(_corners, _fronts, fieldBox, _ids, _idVertices);
            int otherTris = _corners.Count / 3;
            FindBlends();
            _fieldHash = OthersHash(); _fieldFrame = Time.frameCount;
            MeshFilter liningFilter = give.Lining != null ? give.Lining : (give.Clearance != null && give.Clearance.Static.Count > 0 ? give.Clearance.Static[0] : null);
            int liningTris = 0;
            if (liningFilter != null && liningFilter.sharedMesh != null && liningFilter.sharedMesh.isReadable)
            {
                _lining = new StaticDistanceField { Band = 0.010f, CarryInside = false };
                GatherMesh(liningFilter, fieldBox, 1f, true);
                liningTris = _corners.Count / 3;
                if (liningTris > 0) _lining.Build(_corners, _fronts, fieldBox, _ids, _idVertices);
                else { _lining.Dispose(); _lining = null; }
            }
            var baseA = new float[n]; var baseB = new float[n];
            var readB = new float[n];
            int pinned = 0, deepA = 0, deepB = 0;
            for (int a = 0; a < n; a++)
            {
                float3 w = _rest[a];
                if (_others.Ready && StaticDistanceField.SampleGradient(_others.Dist, _others.Origin, _others.Dims, _others.Cell, w, out float da, out float3 ga) && da < 0f) { baseA[a] = -da; if (-da > 0.001f) deepA++; }
                readB[a] = 1f;
                if (_lining != null && _lining.Ready && StaticDistanceField.SampleGradient(_lining.Dist, _lining.Origin, _lining.Dims, _lining.Cell, w, out float db, out float3 gb))
                {
                    readB[a] = db;
                    if (db < 0f) { baseB[a] = -db; if (-db > 0.001f) deepB++; }
                }
            }
            // Deeper behind the lining than its field's band the field reads gas (not a distance): a particle there is
            // let go by it. Found from the particles just inside the band's far side, through their neighbours that read
            // far gas. Without this the liver's inside was pushed about by the field and clumped (runs dw1, dw2).
            int deepLet = 0;
            {
                var queue = new Queue<int>();
                var let = new bool[n];
                for (int a = 0; a < n; a++)
                {
                    if (readB[a] > -0.005f) continue;
                    queue.Enqueue(a);
                }
                while (queue.Count > 0)
                {
                    int a = queue.Dequeue();
                    int c = cellOf[a]; int i = c % _nx, j = (c / _nx) % _ny, k = c / (_nx * _ny);
                    for (int q = 0; q < 6; q++)
                    {
                        int ii = i + (q == 0 ? 1 : q == 1 ? -1 : 0), jj = j + (q == 2 ? 1 : q == 3 ? -1 : 0), kk = k + (q == 4 ? 1 : q == 5 ? -1 : 0);
                        if (ii < 0 || jj < 0 || kk < 0 || ii >= _nx || jj >= _ny || kk >= _nz) continue;
                        int b = _nodeAt[Idx(ii, jj, kk)];
                        if (b < 0 || let[b] || readB[b] < 0.0085f) continue;
                        let[b] = true; baseB[b] = 10f; deepLet++;
                        queue.Enqueue(b);
                    }
                }
            }
            // anchors: a static organ's particle whose free side is tissue behind the lining (not another organ) stays
            var pin = new bool[n];
            int surface = 0;
            int maxClass = 1;
            foreach (Organ o in _organs) maxClass = Mathf.Max(maxClass, o.Class);
            var pinnedC = new int[maxClass + 1]; var surfaceC = new int[maxClass + 1]; var nodesC = new int[maxClass + 1];
            for (int a = 0; a < n; a++) if ((_info[a] & 255) != 1) nodesC[(_info[a] >> 10) & 63]++;
            if (_lining != null)
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & 255) == 1) continue;
                    int c = cellOf[a]; int i = c % _nx, j = (c / _nx) % _ny, k = c / (_nx * _ny);
                    bool edge = false;
                    for (int q = 0; q < 6 && !pin[a]; q++)
                    {
                        int di = q == 0 ? 1 : q == 1 ? -1 : 0, dj = q == 2 ? 1 : q == 3 ? -1 : 0, dk = q == 4 ? 1 : q == 5 ? -1 : 0;
                        int ii = i + di, jj = j + dj, kk = k + dk;
                        if (ii >= 0 && jj >= 0 && kk >= 0 && ii < _nx && jj < _ny && kk < _nz && _nodeAt[Idx(ii, jj, kk)] >= 0) continue;
                        edge = true;
                        float3 w = _rest[a] + new Vector3(di, dj, dk) * h;
                        if (!StaticDistanceField.Sample(_lining.Dist, _lining.Origin, _lining.Dims, _lining.Cell, w, out float dl) || dl > -0.4f * h) continue;
                        if (StaticDistanceField.Sample(_others.Dist, _others.Origin, _others.Dims, _others.Cell, w, out float dorg) && dorg < 0.2f * h) continue;
                        pin[a] = true;
                    }
                    if (edge) { surface++; surfaceC[(_info[a] >> 10) & 63]++; }
                    if (pin[a]) { pinned++; pinnedC[(_info[a] >> 10) & 63]++; }
                }
            string pinHow = "their free side behind the lining";
            int staticNodes = n - _bodyOrgan.Nodes;
            for (int cl = 1; cl <= maxClass; cl++)
            {
                if (nodesC[cl] == 0 || pinnedC[cl] >= Mathf.Max(8, surfaceC[cl] / 50)) continue;
                // none found that way: the fifth of this body's particles farthest from the gall bladder stays
                Vector3 cb = Vector3.zero, cs = Vector3.zero; int nb = 0, ns = 0;
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & 255) == 1) { cb += _rest[a]; nb++; }
                    else if (((_info[a] >> 10) & 63) == cl) { cs += _rest[a]; ns++; }
                }
                cb /= Mathf.Max(1, nb); cs /= Mathf.Max(1, ns);
                Vector3 dir = (cs - cb).normalized;
                var along = new List<float>(ns);
                for (int a = 0; a < n; a++) if ((_info[a] & 255) != 1 && ((_info[a] >> 10) & 63) == cl) along.Add(Vector3.Dot(_rest[a] - cb, dir));
                along.Sort();
                float cut = along.Count > 0 ? along[(int)(along.Count * 0.8f)] : 0f;
                int got = 0;
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & 255) == 1 || ((_info[a] >> 10) & 63) != cl) continue;
                    pin[a] = Vector3.Dot(_rest[a] - cb, dir) >= cut;
                    if (pin[a]) got++;
                }
                pinHow += "; body " + cl + ": the fifth farthest from the gall bladder (" + got + "; only " + pinnedC[cl] + " lay with their free side behind the lining)";
                pinnedC[cl] = got;
            }
            pinned = 0;
            for (int a = 0; a < n; a++) if (pin[a]) pinned++;

            // ---- the bodies the table's tilt slides (the colon, the stomach): the tilt's blend gives each particle the
            // way it goes; the anchors go all of it, the rest are drawn that way gently (a pull with a ceiling, standing in
            // for gravity on the tilted table) and collide as they go
            var driveBlends = new List<MeshBlend>(); var driveD = new List<Vector3[]>();
            int driven = 0;
            {
                var byFilter = new Dictionary<MeshFilter, int>();
                for (int oi = 1; oi < _organs.Count; oi++) if (_organs[oi].Filter != null && _organs[oi].Class > 1) byFilter[_organs[oi].Filter] = oi;
                if (byFilter.Count > 0)
                    foreach (MeshBlend bl in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
                    {
                        Vector3[] d = null;
                        foreach (MeshBlend.Entry e in bl.Entries)
                        {
                            if (e.Filter == null || !byFilter.TryGetValue(e.Filter, out int oi) || e.From == null || e.To == null || !e.From.isReadable || !e.To.isReadable) continue;
                            Organ o = _organs[oi];
                            Vector3[] from = e.From.vertices, to = e.To.vertices;
                            if (from.Length != to.Length || from.Length != o.V.Length) { Debug.LogWarning("[Surgeo] Dissect world: '" + o.Name + "' in blend '" + bl.Label + "' has other vertices than its mesh; not moved by it."); continue; }
                            Matrix4x4 l2w = o.T.localToWorldMatrix;
                            float cell = 2f * h;
                            var grid = new Dictionary<long, List<int>>();
                            for (int v = 0; v < o.V.Length; v++)
                            {
                                Vector3 g = (o.V[v] - _origin) / cell;
                                long key = ((long)(Mathf.FloorToInt(g.x) + 1024) << 42) | ((long)(Mathf.FloorToInt(g.y) + 1024) << 21) | (long)(Mathf.FloorToInt(g.z) + 1024);
                                if (!grid.TryGetValue(key, out List<int> l)) { l = new List<int>(4); grid[key] = l; }
                                l.Add(v);
                            }
                            if (d == null) d = new Vector3[n];
                            for (int a = 0; a < n; a++)
                            {
                                if ((_info[a] >> 16) != oi) continue;
                                Vector3 g = (_rest[a] - _origin) / cell;
                                int gi = Mathf.FloorToInt(g.x), gj = Mathf.FloorToInt(g.y), gk = Mathf.FloorToInt(g.z);
                                int best = -1; float bd = float.MaxValue;
                                for (int ring = 1; ring <= 6 && best < 0; ring++)
                                    for (int kk = gk - ring; kk <= gk + ring; kk++) for (int jj = gj - ring; jj <= gj + ring; jj++) for (int ii = gi - ring; ii <= gi + ring; ii++)
                                    {
                                        long key = ((long)(ii + 1024) << 42) | ((long)(jj + 1024) << 21) | (long)(kk + 1024);
                                        if (!grid.TryGetValue(key, out List<int> l)) continue;
                                        foreach (int v in l) { float dd = (o.V[v] - _rest[a]).sqrMagnitude; if (dd < bd) { bd = dd; best = v; } }
                                    }
                                if (best < 0) for (int v = 0; v < o.V.Length; v++) { float dd = (o.V[v] - _rest[a]).sqrMagnitude; if (dd < bd) { bd = dd; best = v; } }
                                if (best < 0) continue;
                                d[a] = l2w.MultiplyVector(to[best] - from[best]);
                                if ((_info[a] & 512) == 0) { _info[a] |= 512; driven++; }
                            }
                        }
                        if (d != null) { driveBlends.Add(bl); driveD.Add(d); }
                    }
            }
            _driveBlends = driveBlends.ToArray(); _driveD = driveD.ToArray(); _driveW = new float[_driveBlends.Length]; _drive = new Vector3[n];
            for (int a = 0; a < n; a++) if (pin[a]) _info[a] |= 256;

            // ---- the old body's particles ride in the lattice
            int P = st.ParticleCount; _points = P;
            var embN = new int[8 * P]; var embW = new float[8 * P]; var embInvW2 = new float[P];
            var perNode = new int[n + 1];
            var ptOff = new Vector3[P];
            int lone = 0;
            for (int p = 0; p < P; p++)
            {
                if (!Bind(_bodyOrgan.V[p], 1, embN, embW, 8 * p)) { lone++; continue; }
                float w2 = 0f;
                for (int q = 0; q < 8; q++) if (embN[8 * p + q] >= 0) { w2 += embW[8 * p + q] * embW[8 * p + q]; perNode[embN[8 * p + q] + 1]++; }
                embInvW2[p] = w2 > 0f ? 1f / w2 : 0f;
                Vector3 mean = Vector3.zero;
                for (int q = 0; q < 8; q++) if (embN[8 * p + q] >= 0) mean += embW[8 * p + q] * _rest[embN[8 * p + q]];
                ptOff[p] = _bodyOrgan.V[p] - mean;
            }
            for (int a = 0; a < n; a++) perNode[a + 1] += perNode[a];
            var nodePtItems = new int[Mathf.Max(1, perNode[n])];
            var fill = new int[n];
            for (int p = 0; p < P; p++)
                for (int q = 0; q < 8; q++) { int a = embN[8 * p + q]; if (a >= 0 && embInvW2[p] > 0f) nodePtItems[perNode[a] + fill[a]++] = 8 * p + q; }
            _kind = new int[P]; _kin = new Vector3[P]; _attStart = new int[P + 1]; _attFill = new int[P + 1];

            // ---- the splats: each organ's surface shell, carried by the lattice particles of its own group
            int culledInside = 0, bedSplats = 0;
            BakeShell(_bodyOrgan, _bodySplatMm * 1e-3f, Arg("-surgeo-body-splat-band", 1.6f), 4);
            _bodyOrgan.Half = Arg("-surgeo-body-splat-size", 1.15f) * _bodySplatMm * 1e-3f;
            for (int oi = 1; oi < _organs.Count; oi++)
            {
                Organ o = _organs[oi];
                BakeShell(o, _splatMm * 1e-3f, Arg("-surgeo-static-splat-band", 1.5f), 3);
                o.Half = Arg("-surgeo-static-splat-size", 1.0f) * _splatMm * 1e-3f;
                // a splat inside the body's cells, or on a face that lies against another part of the same organ, is not drawn
                int keep = 0;
                for (int s = 0; s < o.SplatAt.Count; s++)
                {
                    int here = OwnerAt(o.SplatAt[s]);
                    int beyond = OwnerAt(o.SplatAt[s] + o.SplatN[s] * h);
                    int far = OwnerAt(o.SplatAt[s] + o.SplatN[s] * (2f * h));
                    bool drop = here == 1 || (beyond > 1 && beyond != oi + 1 && _organs[beyond - 1].Class == o.Class && far > 1 && _organs[far - 1].Class == o.Class);
                    if (drop) { culledInside++; continue; }
                    o.SplatAt[keep] = o.SplatAt[s]; o.SplatN[keep] = o.SplatN[s]; o.SplatSub[keep] = o.SplatSub[s]; keep++;
                }
                o.SplatAt.RemoveRange(keep, o.SplatAt.Count - keep); o.SplatN.RemoveRange(keep, o.SplatN.Count - keep); o.SplatSub.RemoveRange(keep, o.SplatSub.Count - keep);
            }
            // the body's bed in a static organ: where the body's surface lies inside the organ as built, the organ's own
            // surface is the body's, facing it (one volume, one interface; the meshes overlapped there)
            {
                float stepS = Mathf.Max(1, Mathf.RoundToInt(_splatMm / Mathf.Max(0.05f, _bodySplatMm)));
                int every = Mathf.Max(1, (int)(stepS * stepS));
                for (int s = 0; s < _bodyOrgan.SplatAt.Count; s += every)
                {
                    Vector3 p = _bodyOrgan.SplatAt[s];
                    Vector3 g = (p - _origin) / h;
                    int i = Mathf.RoundToInt(g.x), j = Mathf.RoundToInt(g.y), k = Mathf.RoundToInt(g.z);
                    if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) continue;
                    int was = ownerBefore[Idx(i, j, k)];
                    if (was <= 1 || _organs[was - 1].Class != 1) continue;
                    Organ o = _organs[was - 1];
                    o.SplatAt.Add(p); o.SplatN.Add(-_bodyOrgan.SplatN[s]); o.SplatSub.Add(0);
                    bedSplats++;
                }
            }
            var splats = new List<WSplat>(1 << 18);
            var nb8 = new int[8]; var w8 = new float[8];
            int unbound = 0;
            foreach (Organ o in _organs)
            {
                // by submesh, so each is one range of the index buffer
                var order = new List<int>(o.SplatAt.Count);
                for (int sm = 0; sm < o.SubCount; sm++) for (int s = 0; s < o.SplatAt.Count; s++) if (o.SplatSub[s] == sm) order.Add(s);
                o.SplatFirst = splats.Count;
                _subStarts[o] = new int[o.SubCount + 1];
                int sub = 0;
                foreach (int s in order)
                {
                    if (!Bind(o.SplatAt[s], o.Group, nb8, w8, 0, o.Class)) { unbound++; continue; }
                    while (sub < o.SplatSub[s]) _subStarts[o][++sub] = splats.Count - o.SplatFirst;
                    splats.Add(new WSplat
                    {
                        Rest = o.SplatAt[s], Sub = o.SplatSub[s], N = o.SplatN[s],
                        N0 = new int4(nb8[0], nb8[1], nb8[2], nb8[3]), N1 = new int4(nb8[4], nb8[5], nb8[6], nb8[7]),
                        W0 = new float4(w8[0], w8[1], w8[2], w8[3]), W1 = new float4(w8[4], w8[5], w8[6], w8[7])
                    });
                }
                o.SplatCount = splats.Count - o.SplatFirst;
                while (sub < o.SubCount) _subStarts[o][++sub] = o.SplatCount;
            }

            // ---- GPU
            _kPredict = _cs.FindKernel("Predict"); _kRegion = _cs.FindKernel("Region"); _kGoal = _cs.FindKernel("Goal"); _kEmbed = _cs.FindKernel("Embed");
            _kGather = _cs.FindKernel("Gather"); _kShapes = _cs.FindKernel("NodeShapes"); _kClear = _cs.FindKernel("GridClear"); _kInsert = _cs.FindKernel("GridInsert");
            _kCollide = _cs.FindKernel("Collide"); _kApply = _cs.FindKernel("Apply"); _kVelocity = _cs.FindKernel("Velocity"); _kOutput = _cs.FindKernel("Output");
            _kNodeF = _cs.FindKernel("NodeF"); _kSkin = _cs.FindKernel("SkinWorld");
            _gX = Make(_rest, 12); _gPrev = Make(_rest, 12); _gV = Make(new Vector3[n], 12); _gDx = Make(new Vector3[n], 12); _gRest = Make(_rest, 12); _gInfo = Make(_info, 4);
            _gNodeReg = Make(nodeReg, 4); _gRegNodes = Make(regNodes.ToArray(), 4); _gRegRestMean = Make(regRestMean, 12); _gRegMass = Make(regMass, 4);
            _gRegInvAqq = Make(regInvAqq, 36); _gRegOn = Make(_regOn, 4); _gRegAlt = Make(regAlt.ToArray(), 4); _gRegXMean = Make(regXMean, 12); _gRegF = Make(regF, 36); _gRegQ = Make(regQ, 16);
            _gEmbN = Make(embN, 4); _gEmbW = Make(embW, 4); _gEmbInvW2 = Make(embInvW2, 4); _gKind = Make(_kind, 4); _gKin = Make(_kin, 12); _gDp = Make(new Vector3[P], 12);
            _gNodePtStart = Make(perNode, 4); _gNodePtItems = Make(nodePtItems, 4); _gPtOff = Make(ptOff, 12);
            _gAtt = new ComputeBuffer(_att.Length, 48); _gAttStart = new ComputeBuffer(P + 1, 4); _gAttItems = new ComputeBuffer(_attItems.Length, 4); _gShapes = new ComputeBuffer(_shapes.Length, 96);
            _gBaseA = Make(baseA, 4); _gBaseB = Make(baseB, 4); _gDrive = Make(_drive, 12);
            _gDistA = new ComputeBuffer(1, 4); _gDistB = new ComputeBuffer(1, 4);
            float margin = 0.04f;
            _gridOrigin = _origin - Vector3.one * (Mathf.Ceil(margin / h) * h + 0.5f * h);   // particles at rest in the middle of their cells (on a cell face they fell either side: 2,000 in cells over full at 2 mm, run dw7)
            _gx = _nx + 2 * Mathf.CeilToInt(margin / h) + 2; _gy = _ny + 2 * Mathf.CeilToInt(margin / h) + 2; _gz = _nz + 2 * Mathf.CeilToInt(margin / h) + 2;
            int gridCells = _gx * _gy * _gz;
            _gGridCount = new ComputeBuffer(gridCells, 4); _gGridSlots = new ComputeBuffer(gridCells * 4, 4);
            _gStats = new ComputeBuffer(12, 4); _gStats.SetData(_zero);
            _gOut = new ComputeBuffer(Mathf.Max(1, 2 * P), 12); _gNodeF = Make(Identities(n), 36);
            _gSplats = new ComputeBuffer(Mathf.Max(1, splats.Count), 96); if (splats.Count > 0) _gSplats.SetData(splats);
            _cmd = new CommandBuffer { name = "Surgeo dissect world" };
            if (s_Sampler == null) { s_Sampler = CustomSampler.Create("Surgeo.DissectWorld", true); s_Recorder = s_Sampler.GetRecorder(); s_Recorder.enabled = true; }
            foreach (Organ o in _organs) BuildDraw(o);

            body.ExternallyStepped = true;
            if (SoftBodyManager.Overlap) { _afterStep = ApplyReadback; SoftBodyManager.AddAfterStep(-1000, _afterStep); }
            _built = true; _step = 0; _applied = 0;

            var sb = new System.Text.StringBuilder("[Surgeo] Dissect world: built in ").Append(watch.ElapsedMilliseconds).Append(" ms: ").Append(n).Append(" particles ").Append((h * 1e3f).ToString("0.##"))
                .Append(" mm apart (radius ").Append((_radius * 1e3f).ToString("0.##")).Append(" mm) on a lattice of ").Append(_nx).Append(" x ").Append(_ny).Append(" x ").Append(_nz).Append(", ")
                .Append(whole).Append(" blocks, ").Append(crossOf.Count).Append(" of them shared by the body and another organ (the glue; ").Append(_bed != null ? "released by the tissue bed's bands" : "no tissue bed found")
                .Append("), ").Append(pinned).Append(" of ").Append(staticNodes).Append(" static organ particles pinned (").Append(pinHow).Append("), collision grid ").Append(_gx).Append(" x ").Append(_gy).Append(" x ").Append(_gz)
                .Append("; ").Append(P).Append(" particles of '").Append(body.name).Append("' ride in it (").Append(lone).Append(" with no lattice particle), sim to world scale ").Append(body.SimToWorldScale.ToString("0.####"))
                .Append("; fields: other organs ").Append(_others.Ready ? _others.Size : "none").Append(" from ").Append(otherTris).Append(" triangles of ").Append(_otherMeshes.Count).Append(" meshes, lining ")
                .Append(_lining != null ? _lining.Size + " from " + liningTris + " triangles" : "none").Append("; as built ").Append(deepA).Append(" particles past 1 mm in the other organs, ").Append(deepB)
                .Append(" behind the lining and ").Append(deepLet).Append(" deeper than its field reaches (let go by it); splats ").Append(splats.Count).Append(" (").Append(culledInside).Append(" inside faces left out, ").Append(bedSplats).Append(" bed splats added, ").Append(unbound).Append(" unbound); ")
                .Append(_substeps).Append(" substeps, ").Append(_iters).Append(" shape passes, ").Append(_collide).Append(" collision passes, a_e ").Append(_ae).Append(", beta ").Append(_beta).Append(", omega ").Append(_omega)
                .Append(", damping ").Append(_damp).Append(", gravity ").Append(_gravity).Append(_repeat > 1 ? ", solver passes recorded " + _repeat + " times a step (bench)" : "").Append(".");
            Debug.Log(sb.ToString());
            foreach (Organ o in _organs) Debug.Log("[Surgeo] Dissect world: organ '" + o.Name + "' (body " + o.Class + "): " + o.Nodes + " particles, " + o.SplatCount + " splats.");
            Debug.Log("[Surgeo] Dissect world: bodies " + maxClass + " (1 the liver with the gall bladder glued on); " + unionFilled + " particles filled in from a body taken whole; " + splitBlocks + " blocks made where two bodies meet (each its own, not welded); " + driven + " particles of " + _driveBlends.Length + " blends slide with the table (pull ceiling " + (_pullMax * 1e3f).ToString("0.00") + " mm a substep); anchors: " + pinHow + ".");
        }

        readonly Dictionary<Organ, int[]> _subStarts = new Dictionary<Organ, int[]>();
        int _idVertices;

        /// <summary>
        /// The inverse of a block's rest moment on the directions it spans (a block that is one layer or one row of
        /// particles has none across it): by its eigenvectors (Jacobi), a direction under a thousandth of the largest
        /// left out. A term added to the diagonal instead made every block's fit a few percent small, and the organs
        /// drew in on themselves at rest (run dw1: the gall bladder 19 to 25 mm off its rest place).
        /// </summary>
        static float3x3 PseudoInverse(float3x3 m)
        {
            double[,] a = { { m.c0.x, m.c1.x, m.c2.x }, { m.c0.y, m.c1.y, m.c2.y }, { m.c0.z, m.c1.z, m.c2.z } };
            double[,] v = { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            for (int sweep = 0; sweep < 24; sweep++)
            {
                double off = Math.Abs(a[0, 1]) + Math.Abs(a[0, 2]) + Math.Abs(a[1, 2]);
                double diag = Math.Abs(a[0, 0]) + Math.Abs(a[1, 1]) + Math.Abs(a[2, 2]);
                if (off <= 1e-14 * diag || diag <= 0) break;
                for (int p = 0; p < 2; p++)
                for (int q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-300) continue;
                    double theta = (a[q, q] - a[p, p]) / (2.0 * a[p, q]);
                    double t = (theta >= 0 ? 1.0 : -1.0) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1.0));
                    double c = 1.0 / Math.Sqrt(t * t + 1.0), sn = t * c;
                    for (int k = 0; k < 3; k++) { double akp = a[k, p], akq = a[k, q]; a[k, p] = c * akp - sn * akq; a[k, q] = sn * akp + c * akq; }
                    for (int k = 0; k < 3; k++) { double apk = a[p, k], aqk = a[q, k]; a[p, k] = c * apk - sn * aqk; a[q, k] = sn * apk + c * aqk; }
                    for (int k = 0; k < 3; k++) { double vkp = v[k, p], vkq = v[k, q]; v[k, p] = c * vkp - sn * vkq; v[k, q] = sn * vkp + c * vkq; }
                }
            }
            double largest = Math.Max(a[0, 0], Math.Max(a[1, 1], a[2, 2]));
            var r = new double[3, 3];
            if (largest > 0)
                for (int e = 0; e < 3; e++)
                {
                    double l = a[e, e];
                    if (l < 1e-3 * largest) continue;
                    for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) r[i, j] += v[i, e] * v[j, e] / l;
                }
            return new float3x3(new float3((float)r[0, 0], (float)r[1, 0], (float)r[2, 0]), new float3((float)r[0, 1], (float)r[1, 1], (float)r[2, 1]), new float3((float)r[0, 2], (float)r[1, 2], (float)r[2, 2]));
        }

        static float3x3[] Identities(int n) { var a = new float3x3[n]; for (int i = 0; i < n; i++) a[i] = float3x3.identity; return a; }

        static ComputeBuffer Make<T>(T[] data, int stride) where T : struct
        {
            var b = new ComputeBuffer(Mathf.Max(1, data.Length), stride);
            if (data.Length > 0) b.SetData(data);
            return b;
        }

        int Idx(int i, int j, int k) => i + _nx * (j + _ny * k);

        int OwnerAt(Vector3 p)
        {
            Vector3 g = (p - _origin) / _h;
            int i = Mathf.RoundToInt(g.x), j = Mathf.RoundToInt(g.y), k = Mathf.RoundToInt(g.z);
            if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) return 0;
            return _owner[Idx(i, j, k)];
        }

        /// <summary>The 8 lattice particles round a point that belong to group (1: the body; else: any other) and their weights (summing to 1); the nearest within two cells when none of the 8 does.</summary>
        bool Bind(Vector3 p, int group, int[] nodes, float[] weights, int at, int cls = 1)
        {
            Vector3 g = (p - _origin) / _h;
            int i0 = Mathf.FloorToInt(g.x), j0 = Mathf.FloorToInt(g.y), k0 = Mathf.FloorToInt(g.z);
            float fx = g.x - i0, fy = g.y - j0, fz = g.z - k0, sum = 0f;
            for (int q = 0; q < 8; q++)
            {
                int i = i0 + (q & 1), j = j0 + ((q >> 1) & 1), k = k0 + (q >> 2);
                int a = i >= 0 && j >= 0 && k >= 0 && i < _nx && j < _ny && k < _nz ? _nodeAt[Idx(i, j, k)] : -1;
                if (a >= 0 && (((_info[a] & 255) == 1) != (group == 1) || ((_info[a] >> 10) & 63) != cls)) a = -1;
                float w = ((q & 1) != 0 ? fx : 1f - fx) * (((q >> 1) & 1) != 0 ? fy : 1f - fy) * ((q >> 2) != 0 ? fz : 1f - fz);
                if (a < 0 || w <= 1e-6f) { nodes[at + q] = -1; weights[at + q] = 0f; continue; }
                nodes[at + q] = a; weights[at + q] = w; sum += w;
            }
            if (sum > 1e-4f) { for (int q = 0; q < 8; q++) weights[at + q] /= sum; return true; }
            for (int q = 0; q < 8; q++) { nodes[at + q] = -1; weights[at + q] = 0f; }
            int best = -1; float bd = float.MaxValue;
            int ci = Mathf.RoundToInt(g.x), cj = Mathf.RoundToInt(g.y), ck = Mathf.RoundToInt(g.z);
            for (int k = ck - 2; k <= ck + 2; k++) for (int j = cj - 2; j <= cj + 2; j++) for (int i = ci - 2; i <= ci + 2; i++)
            {
                if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) continue;
                int a = _nodeAt[Idx(i, j, k)];
                if (a < 0 || ((_info[a] & 255) == 1) != (group == 1) || ((_info[a] >> 10) & 63) != cls) continue;
                float d = (_rest[a] - p).sqrMagnitude;
                if (d < bd) { bd = d; best = a; }
            }
            if (best < 0) return false;
            nodes[at] = best; weights[at] = 1f;
            return true;
        }

        /// <summary>
        /// Inside votes for every lattice point from a closed surface: along each axis, the points between an odd and the
        /// next even crossing of the surface on their grid line get a vote (a point is inside with two of the three).
        /// </summary>
        void Voxelize(Vector3[] v, int[] tris, byte[] votes)
        {
            float h = _h;
            int[] dims = { _nx, _ny, _nz };
            for (int axis = 0; axis < 3; axis++)
            {
                int b = (axis + 1) % 3, c = (axis + 2) % 3;
                int nb = dims[b], nc = dims[c], na = dims[axis];
                var lines = new List<float>[nb * nc];
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    Vector3 A = (v[tris[t]] - _origin) / h, B = (v[tris[t + 1]] - _origin) / h, C = (v[tris[t + 2]] - _origin) / h;
                    float ab0 = A[b], ac0 = A[c], bb0 = B[b], bc0 = B[c], cb0 = C[b], cc0 = C[c];
                    float det = (bb0 - ab0) * (cc0 - ac0) - (cb0 - ab0) * (bc0 - ac0);
                    if (Mathf.Abs(det) < 1e-12f) continue;
                    int ib0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ab0, Mathf.Min(bb0, cb0)) - 1f)), ib1 = Mathf.Min(nb - 1, Mathf.FloorToInt(Mathf.Max(ab0, Mathf.Max(bb0, cb0))));
                    int ic0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ac0, Mathf.Min(bc0, cc0)) - 1f)), ic1 = Mathf.Min(nc - 1, Mathf.FloorToInt(Mathf.Max(ac0, Mathf.Max(bc0, cc0))));
                    for (int ic = ic0; ic <= ic1; ic++)
                    for (int ib = ib0; ib <= ib1; ib++)
                    {
                        // the grid line a hair off the lattice, so it does not run through vertices and edges
                        float pb = ib + 0.00037f, pc = ic + 0.00061f;
                        float u = ((pb - ab0) * (cc0 - ac0) - (cb0 - ab0) * (pc - ac0)) / det;
                        float w = ((bb0 - ab0) * (pc - ac0) - (pb - ab0) * (bc0 - ac0)) / det;
                        if (u < 0f || w < 0f || u + w > 1f) continue;
                        float ta = A[axis] + u * (B[axis] - A[axis]) + w * (C[axis] - A[axis]);
                        (lines[ib + nb * ic] ??= new List<float>(4)).Add(ta);
                    }
                }
                for (int ic = 0; ic < nc; ic++)
                for (int ib = 0; ib < nb; ib++)
                {
                    List<float> l = lines[ib + nb * ic];
                    if (l == null || l.Count < 2) continue;
                    l.Sort();
                    for (int e = 0; e + 1 < l.Count; e += 2)
                    {
                        int a0 = Mathf.Max(0, Mathf.CeilToInt(l[e])), a1 = Mathf.Min(na - 1, Mathf.FloorToInt(l[e + 1]));
                        for (int ia = a0; ia <= a1; ia++)
                        {
                            int i = axis == 0 ? ia : (b == 0 ? ib : ic), j = axis == 1 ? ia : (b == 1 ? ib : ic), k = axis == 2 ? ia : (b == 2 ? ib : ic);
                            votes[Idx(i, j, k)]++;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The splats of an organ's surface (world, as built), as StaticSplatRenderer bakes them: a grid of points round a
        /// smoothed copy of the surface, those in a thin shell put onto it, each with the smooth normal and its submesh.
        /// </summary>
        void BakeShell(Organ o, float h, float band, int smooth)
        {
            Vector3[] v = o.V; int[] tris = o.Tris;
            int nv = v.Length, nt = tris.Length / 3;
            var weld = new Dictionary<Vector3, int>(nv);
            var wid = new int[nv];
            var wpos = new List<Vector3>(nv);
            for (int i = 0; i < nv; i++)
            {
                if (!weld.TryGetValue(v[i], out int w)) { w = wpos.Count; weld[v[i]] = w; wpos.Add(v[i]); }
                wid[i] = w;
            }
            int nw = wpos.Count;
            var wt = new int[tris.Length];
            for (int i = 0; i < tris.Length; i++) wt[i] = wid[tris[i]];
            Vector3[] sp = StaticSplatRenderer.Taubin(wpos.ToArray(), wt, smooth);
            var wn = new Vector3[nw];
            for (int t = 0; t < nt; t++)
            {
                int a = wt[3 * t], b = wt[3 * t + 1], c = wt[3 * t + 2];
                Vector3 fn = Vector3.Cross(sp[b] - sp[a], sp[c] - sp[a]);
                wn[a] += fn; wn[b] += fn; wn[c] += fn;
            }
            for (int i = 0; i < nw; i++) { float l = wn[i].magnitude; wn[i] = l > 1e-20f ? wn[i] / l : Vector3.up; }
            Vector3 lo = Vector3.positiveInfinity;
            for (int i = 0; i < nw; i++) lo = Vector3.Min(lo, sp[i]);
            lo -= Vector3.one * (band + 2f) * h;
            float reach = (band + 0.75f) * h;
            var cell = new Dictionary<long, int>(1 << 15);
            var gp = new List<Vector3>(1 << 15); var gd2 = new List<float>(1 << 15); var gt = new List<int>(1 << 15); var gu = new List<Vector3>(1 << 15);
            for (int t = 0; t < nt; t++)
            {
                Vector3 A = sp[wt[3 * t]], B = sp[wt[3 * t + 1]], C = sp[wt[3 * t + 2]];
                Vector3 tlo = Vector3.Min(A, Vector3.Min(B, C)) - Vector3.one * reach, thi = Vector3.Max(A, Vector3.Max(B, C)) + Vector3.one * reach;
                int i0 = Mathf.CeilToInt((tlo.x - lo.x) / h), i1 = Mathf.FloorToInt((thi.x - lo.x) / h);
                int j0 = Mathf.CeilToInt((tlo.y - lo.y) / h), j1 = Mathf.FloorToInt((thi.y - lo.y) / h);
                int k0 = Mathf.CeilToInt((tlo.z - lo.z) / h), k1 = Mathf.FloorToInt((thi.z - lo.z) / h);
                if ((long)(i1 - i0 + 1) * (j1 - j0 + 1) * (k1 - k0 + 1) > 4_000_000) continue;
                for (int k = k0; k <= k1; k++)
                for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    Vector3 p = new Vector3(lo.x + i * h, lo.y + j * h, lo.z + k * h);
                    Vector3 q = StaticSplatRenderer.Closest(p, A, B, C, out float wa, out float wb, out float wc);
                    float d2 = (p - q).sqrMagnitude;
                    if (d2 > reach * reach) continue;
                    long key = ((long)(i + 1) << 42) | ((long)(j + 1) << 21) | (long)(k + 1);
                    if (cell.TryGetValue(key, out int s)) { if (d2 < gd2[s]) { gd2[s] = d2; gt[s] = t; gu[s] = new Vector3(wa, wb, wc); } }
                    else { cell[key] = gp.Count; gp.Add(p); gd2.Add(d2); gt.Add(t); gu.Add(new Vector3(wa, wb, wc)); }
                }
            }
            o.SplatAt.Clear(); o.SplatN.Clear(); o.SplatSub.Clear();
            for (int s = 0; s < gp.Count; s++)
            {
                int t = gt[s]; Vector3 w = gu[s];
                int a = wt[3 * t], b = wt[3 * t + 1], c = wt[3 * t + 2];
                Vector3 q = sp[a] * w.x + sp[b] * w.y + sp[c] * w.z;
                Vector3 nq = wn[a] * w.x + wn[b] * w.y + wn[c] * w.z;
                float nl = nq.magnitude;
                nq = nl > 1e-12f ? nq / nl : Vector3.up;
                float d = Vector3.Dot(gp[s] - q, nq) >= 0f ? Mathf.Sqrt(gd2[s]) : -Mathf.Sqrt(gd2[s]);
                if (d > 0.5f * h || d < -band * h) continue;
                o.SplatAt.Add(gp[s] - d * nq); o.SplatN.Add(nq); o.SplatSub.Add(o.TriSub[t]);
            }
        }

        void BuildDraw(Organ o)
        {
            if (o.SplatCount == 0) return;
            o.Draw = new GameObject(o.Name + " (world splats)");
            o.Draw.transform.SetParent(transform, false);
            o.Draw.layer = o.T.gameObject.layer;
            var mf = o.Draw.AddComponent<MeshFilter>();
            var mr = o.Draw.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = ShadowCastingMode.Off;
            Material[] src = o.Renderer != null ? o.Renderer.sharedMaterials : new Material[0];
            var mats = new Material[o.SubCount];
            for (int i = 0; i < o.SubCount; i++) mats[i] = DissectSplatRenderer.SplatMaterial(src.Length > i ? src[i] : (src.Length > 0 ? src[src.Length - 1] : null));
            mr.sharedMaterials = mats;
            if (o.Renderer != null) { mr.receiveShadows = o.Renderer.receiveShadows; mr.renderingLayerMask = o.Renderer.renderingLayerMask; }
            if (o.Body == null) { var block = new MaterialPropertyBlock(); block.SetFloat("_SurgeoSplat", 2f); mr.SetPropertyBlock(block); }

            int count = o.SplatCount;
            o.Mesh = new Mesh { name = o.Name + "_world_splats", indexFormat = IndexFormat.UInt32 };
            o.Mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            o.Mesh.SetVertexBufferParams(4 * count,
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 2));
            var idx = new int[6 * count];
            for (int q = 0; q < count; q++)
            {
                int v = 4 * q, i = 6 * q;
                idx[i] = v; idx[i + 1] = v + 1; idx[i + 2] = v + 2; idx[i + 3] = v; idx[i + 4] = v + 2; idx[i + 5] = v + 3;
            }
            var flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
            o.Mesh.SetIndexBufferParams(idx.Length, IndexFormat.UInt32);
            o.Mesh.SetIndexBufferData(idx, 0, 0, idx.Length, flags);
            int[] starts = _subStarts[o];
            o.Mesh.subMeshCount = o.SubCount;
            for (int sm = 0; sm < o.SubCount; sm++) o.Mesh.SetSubMesh(sm, new SubMeshDescriptor(6 * starts[sm], 6 * (starts[sm + 1] - starts[sm])), flags);
            Bounds b = _box; b.Expand(0.2f);
            o.Mesh.bounds = b;
            mf.sharedMesh = o.Mesh;
            o.Vb = o.Mesh.GetVertexBuffer(0);
            if (o.Renderer != null) o.Renderer.forceRenderingOff = true;
        }

        // ------------------------------------------------------------------ the fields of what is not in the world

        void GatherMesh(MeshFilter f, Bounds box, float side, bool fresh)
        {
            if (fresh) { _corners.Clear(); _fronts.Clear(); _ids.Clear(); _idVertices = 0; }
            Mesh m = f != null ? f.sharedMesh : null;
            if (m == null || !m.isReadable) return;
            Renderer r = f.GetComponent<Renderer>();
            if (r != null && !r.bounds.Intersects(box)) return;
            m.GetVertices(_vertsScratch);
            int[] t = m.triangles;
            float wind = side;
            if (side == 0f)
            {
                // a closed organ's winding: outward when its signed volume is positive
                double vol = 0;
                for (int j = 0; j + 2 < t.Length; j += 3) vol += Vector3.Dot(_vertsScratch[t[j]], Vector3.Cross(_vertsScratch[t[j + 1]], _vertsScratch[t[j + 2]]));
                wind = vol >= 0 ? 1f : -1f;
            }
            Matrix4x4 toWorld = f.transform.localToWorldMatrix;
            Vector3 bmin = box.min, bmax = box.max;
            for (int j = 0; j + 2 < t.Length; j += 3)
            {
                Vector3 a = toWorld.MultiplyPoint3x4(_vertsScratch[t[j]]), b = toWorld.MultiplyPoint3x4(_vertsScratch[t[j + 1]]), c = toWorld.MultiplyPoint3x4(_vertsScratch[t[j + 2]]);
                Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                if (hi.x < bmin.x || lo.x > bmax.x || hi.y < bmin.y || lo.y > bmax.y || hi.z < bmin.z || lo.z > bmax.z) continue;
                Vector3 nrm = Vector3.Cross(b - a, c - a);
                float len = nrm.magnitude;
                if (len < 1e-10f) continue;
                nrm /= len;
                _corners.Add(a); _corners.Add(b); _corners.Add(c);
                _fronts.Add(nrm * wind);
                _ids.Add(_idVertices + t[j]); _ids.Add(_idVertices + t[j + 1]); _ids.Add(_idVertices + t[j + 2]);
            }
            _idVertices += _vertsScratch.Count;
        }

        void GatherOthers(Bounds box)
        {
            _corners.Clear(); _fronts.Clear(); _ids.Clear(); _idVertices = 0;
            foreach (MeshFilter f in _otherMeshes) GatherMesh(f, box, 0f, false);
        }

        readonly List<MeshBlend> _blends = new List<MeshBlend>();

        /// <summary>
        /// The blends that move the organs that are not in the world (the table's tilt, the gas), by their weights in
        /// steps of 0.02. Not the meshes' write counts: OrganGive writes them every few frames while a shaft is near, and
        /// the field was built again every 150 frames for it, about 75 ms on the main thread each time (run dw1).
        /// </summary>
        long OthersHash()
        {
            long hash = 17;
            foreach (MeshBlend b in _blends) if (b != null) hash = hash * 31 + Mathf.RoundToInt(b.Weight * 50f);
            return hash;
        }

        void FindBlends()
        {
            _blends.Clear();
            var others = new HashSet<MeshFilter>(_otherMeshes);
            foreach (MeshBlend b in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
            {
                bool moves = false;
                foreach (MeshBlend.Entry e in b.Entries) if (e.Filter != null && others.Contains(e.Filter)) { moves = true; break; }
                if (moves) _blends.Add(b);
            }
        }

        void FieldUpkeep()
        {
            if (_others == null) return;
            _others.Finish(false);
            if (_fieldEvery <= 0 || _others.Busy || Time.frameCount - _fieldFrame < _fieldEvery) return;
            _fieldFrame = Time.frameCount;
            long hash = OthersHash();
            if (hash == _fieldHash) return;
            _fieldHash = hash;
            Bounds box = _others.Box;
            GatherOthers(box);
            _others.Schedule(_corners, _fronts, box, _ids, _idVertices);
            _fieldBuilds++;
        }

        void UploadField(StaticDistanceField f, ref ComputeBuffer buffer, ref int version)
        {
            if (f == null || !f.Ready || f.Version == version) return;
            if (buffer == null || buffer.count < f.Dist.Length) { buffer?.Release(); buffer = new ComputeBuffer(f.Dist.Length, 4); }
            buffer.SetData(f.Dist);
            version = f.Version;
        }

        // ------------------------------------------------------------------ step

        void Step(float dt)
        {
            if (_body == null || _body.State == null) return;
            _watch.Restart();
            _dt = dt;
            SoftBodyState st = _body.State;
            Matrix4x4 s2w = _body.SimToWorld;
            int P = Mathf.Min(_points, st.ParticleCount);
            bool bodyOn = _body.isActiveAndEnabled;

            // the old body's fixed particles and holds
            for (int p = 0; p < P; p++)
            {
                bool kin = st.InvMass[p] <= 0f;
                _kind[p] = kin ? 1 : 0;
                if (kin) _kin[p] = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(st.Positions[p]));
            }
            int na = bodyOn ? st.Attachments.Count : 0;
            if (_att.Length < na) { _att = new GpuAtt[na + na / 2]; _attItems = new int[na + na / 2]; }
            Array.Clear(_attFill, 0, _attFill.Length);
            var items = st.Attachments.Items;
            for (int i = 0; i < na; i++)
            {
                AttachmentConstraintData a = items[i];
                Vector3 t = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(a.Target));
                Vector3 nrm = s2w.MultiplyVector(CoreConvert.ToVector3(a.Normal));
                float nl = nrm.magnitude; if (nl > 1e-12f) nrm /= nl;
                _att[i] = new GpuAtt { Tc = new float4(t.x, t.y, t.z, a.Compliance), Nw = new float4(nrm.x, nrm.y, nrm.z, a.Weight), Mode = (int)a.Mode };
                if ((uint)a.Particle < (uint)P) _attFill[a.Particle + 1]++;
            }
            for (int p = 0; p < P; p++) _attFill[p + 1] += _attFill[p];
            Array.Copy(_attFill, _attStart, P + 1);
            for (int i = 0; i < na; i++) { int p = items[i].Particle; if ((uint)p < (uint)P) _attItems[_attFill[p]++] = i; }
            _attCount = na;
            if (_gAtt.count < _att.Length) { _gAtt.Release(); _gAtt = new ComputeBuffer(_att.Length, 48); _gAttItems.Release(); _gAttItems = new ComputeBuffer(_attItems.Length, 4); }

            // on its way out (the specimen in its bag): the fields let it go and it may be packed
            _leaving = _body.StaticField != null && !_body.StaticField.Enabled ? 1 : 0;

            int shapeCount = GatherShapes();
            FieldUpkeep();
            UploadField(_others, ref _gDistA, ref _othersVersion);
            UploadField(_lining, ref _gDistB, ref _liningVersion);
            BedRelease();

            ComputeShader cs = _cs; CommandBuffer cmd = _cmd;
            cmd.Clear();
            cmd.BeginSample(s_Sampler);
            cmd.SetBufferData(_gKind, _kind, 0, 0, P);
            cmd.SetBufferData(_gKin, _kin, 0, 0, P);
            if (na > 0) { cmd.SetBufferData(_gAtt, _att, 0, 0, na); cmd.SetBufferData(_gAttItems, _attItems, 0, 0, na); }
            cmd.SetBufferData(_gAttStart, _attStart, 0, 0, P + 1);
            if (shapeCount > 0) cmd.SetBufferData(_gShapes, _shapes, 0, 0, shapeCount);
            {
                bool moved = false;
                for (int b = 0; b < _driveBlends.Length; b++)
                {
                    float w = _driveBlends[b] != null ? _driveBlends[b].Weight : 0f;
                    if (Mathf.Abs(w - _driveW[b]) > 1e-5f) { _driveW[b] = w; moved = true; }
                }
                if (moved)
                {
                    Array.Clear(_drive, 0, _drive.Length);
                    for (int b = 0; b < _driveBlends.Length; b++)
                    {
                        float w = _driveW[b]; if (w == 0f) continue;
                        Vector3[] d = _driveD[b];
                        for (int a = 0; a < _drive.Length; a++) _drive[a] += w * d[a];
                    }
                    cmd.SetBufferData(_gDrive, _drive);
                }
            }
            cmd.SetBufferData(_gStats, _zero);

            float h = dt / _substeps;
            int nodes = _nodes;
            cmd.SetComputeIntParam(cs, "_Nodes", nodes); cmd.SetComputeIntParam(cs, "_Regions", _regions); cmd.SetComputeIntParam(cs, "_Points", bodyOn ? P : 0);
            int rx = Mathf.Min(Mathf.Max(1, _regions), 4096), ry = (_regions + rx - 1) / rx;
            cmd.SetComputeIntParam(cs, "_GroupsX", rx);
            cmd.SetComputeIntParam(cs, "_ShapeCount", shapeCount); cmd.SetComputeIntParam(cs, "_StatsOn", 0); cmd.SetComputeIntParam(cs, "_StatsShapes", 0); cmd.SetComputeIntParam(cs, "_Leaving", _leaving);
            cmd.SetComputeFloatParam(cs, "_H", h); cmd.SetComputeFloatParam(cs, "_InvH", 1f / h); cmd.SetComputeFloatParam(cs, "_InvH2", 1f / (h * h));
            cmd.SetComputeFloatParam(cs, "_Beta", _beta); cmd.SetComputeFloatParam(cs, "_AE", _ae); cmd.SetComputeFloatParam(cs, "_Damp", _damp);
            cmd.SetComputeFloatParam(cs, "_MaxV", 1f); cmd.SetComputeFloatParam(cs, "_Radius", _radius); cmd.SetComputeFloatParam(cs, "_Omega", _omega);
            cmd.SetComputeFloatParam(cs, "_RestSkip", 0.25f * _h);
            Vector3 g = _gravity > 0f && Physics.gravity.sqrMagnitude > 0f ? Physics.gravity.normalized * _gravity : Vector3.zero;
            cmd.SetComputeVectorParam(cs, "_GravityH", new Vector4(g.x * h, g.y * h, g.z * h, 0f));
            cmd.SetComputeVectorParam(cs, "_GridOrigin", new Vector4(_gridOrigin.x, _gridOrigin.y, _gridOrigin.z, _h));
            int gridCells = _gx * _gy * _gz;
            cmd.SetComputeIntParams(cs, "_GridDims", _gx, _gy, _gz, gridCells);
            bool fa = _others != null && _others.Ready && _othersVersion == _others.Version, fb = _lining != null && _lining.Ready && _liningVersion == _lining.Version;
            cmd.SetComputeFloatParam(cs, "_DeepSkip", 0.0075f); cmd.SetComputeFloatParam(cs, "_PullMax", _pullMax); cmd.SetComputeIntParam(cs, "_HasA", fa ? 1 : 0); cmd.SetComputeIntParam(cs, "_HasB", fb ? 1 : 0);
            if (fa)
            {
                cmd.SetComputeVectorParam(cs, "_OriginA", new Vector4(_others.Origin.x, _others.Origin.y, _others.Origin.z, _others.Cell));
                cmd.SetComputeIntParams(cs, "_DimsA", _others.Dims.x, _others.Dims.y, _others.Dims.z, 0);
                cmd.SetComputeFloatParam(cs, "_TolA", 0.001f); cmd.SetComputeFloatParam(cs, "_MaxStepA", 0.001f);
            }
            if (fb)
            {
                cmd.SetComputeVectorParam(cs, "_OriginB", new Vector4(_lining.Origin.x, _lining.Origin.y, _lining.Origin.z, _lining.Cell));
                cmd.SetComputeIntParams(cs, "_DimsB", _lining.Dims.x, _lining.Dims.y, _lining.Dims.z, 0);
                cmd.SetComputeFloatParam(cs, "_TolB", 0.001f); cmd.SetComputeFloatParam(cs, "_MaxStepB", 0.001f);
            }

            void B(int k, string name, ComputeBuffer b) => cmd.SetComputeBufferParam(cs, k, name, b);
            B(_kPredict, "_X", _gX); B(_kPredict, "_Drive", _gDrive); B(_kPredict, "_Prev", _gPrev); B(_kPredict, "_V", _gV); B(_kPredict, "_Rest", _gRest); B(_kPredict, "_Info", _gInfo);
            B(_kRegion, "_RegNodes", _gRegNodes); B(_kRegion, "_X", _gX); B(_kRegion, "_RegMass", _gRegMass); B(_kRegion, "_Rest", _gRest); B(_kRegion, "_RegOn", _gRegOn);
            B(_kRegion, "_RegRestMean", _gRegRestMean); B(_kRegion, "_RegInvAqq", _gRegInvAqq); B(_kRegion, "_RegQ", _gRegQ); B(_kRegion, "_RegF", _gRegF); B(_kRegion, "_RegXMean", _gRegXMean);
            B(_kGoal, "_Rest", _gRest); B(_kGoal, "_NodeReg", _gNodeReg); B(_kGoal, "_RegF", _gRegF); B(_kGoal, "_RegRestMean", _gRegRestMean); B(_kGoal, "_RegXMean", _gRegXMean);
            B(_kGoal, "_X", _gX); B(_kGoal, "_Drive", _gDrive); B(_kGoal, "_Info", _gInfo); B(_kGoal, "_RegOn", _gRegOn); B(_kGoal, "_RegAlt", _gRegAlt);
            B(_kEmbed, "_EmbInvW2", _gEmbInvW2); B(_kEmbed, "_Dp", _gDp); B(_kEmbed, "_EmbN", _gEmbN); B(_kEmbed, "_EmbW", _gEmbW); B(_kEmbed, "_X", _gX); B(_kEmbed, "_Kind", _gKind);
            B(_kEmbed, "_Kin", _gKin); B(_kEmbed, "_AttStart", _gAttStart); B(_kEmbed, "_Att", _gAtt); B(_kEmbed, "_AttItems", _gAttItems); B(_kEmbed, "_NodeFRead", _gNodeF); B(_kEmbed, "_PtOff", _gPtOff);
            B(_kGather, "_NodePtStart", _gNodePtStart); B(_kGather, "_NodePtItems", _gNodePtItems); B(_kGather, "_Dp", _gDp); B(_kGather, "_EmbW", _gEmbW); B(_kGather, "_X", _gX); B(_kGather, "_Info", _gInfo);
            B(_kShapes, "_X", _gX); B(_kShapes, "_Stats", _gStats); B(_kShapes, "_Info", _gInfo); B(_kShapes, "_Shapes", _gShapes); B(_kShapes, "_DistA", _gDistA); B(_kShapes, "_DistB", _gDistB); B(_kShapes, "_BaseA", _gBaseA); B(_kShapes, "_BaseB", _gBaseB);
            B(_kClear, "_GridCount", _gGridCount);
            B(_kInsert, "_X", _gX); B(_kInsert, "_GridCount", _gGridCount); B(_kInsert, "_GridSlots", _gGridSlots); B(_kInsert, "_Stats", _gStats);
            B(_kCollide, "_X", _gX); B(_kCollide, "_Drive", _gDrive); B(_kCollide, "_Rest", _gRest); B(_kCollide, "_Info", _gInfo); B(_kCollide, "_GridCount", _gGridCount); B(_kCollide, "_GridSlots", _gGridSlots); B(_kCollide, "_Dx", _gDx); B(_kCollide, "_Stats", _gStats);
            B(_kApply, "_X", _gX); B(_kApply, "_Dx", _gDx);
            B(_kVelocity, "_X", _gX); B(_kVelocity, "_Prev", _gPrev); B(_kVelocity, "_V", _gV); B(_kVelocity, "_Info", _gInfo);
            B(_kOutput, "_EmbN", _gEmbN); B(_kOutput, "_EmbW", _gEmbW); B(_kOutput, "_X", _gX); B(_kOutput, "_V", _gV); B(_kOutput, "_Kind", _gKind); B(_kOutput, "_Kin", _gKin); B(_kOutput, "_Out", _gOut); B(_kOutput, "_NodeFRead", _gNodeF); B(_kOutput, "_PtOff", _gPtOff);
            B(_kNodeF, "_NodeReg", _gNodeReg); B(_kNodeF, "_RegF", _gRegF); B(_kNodeF, "_RegOn", _gRegOn); B(_kNodeF, "_RegAlt", _gRegAlt); B(_kNodeF, "_Info", _gInfo); B(_kNodeF, "_NodeF", _gNodeF);
            B(_kSkin, "_Splats", _gSplats); B(_kSkin, "_X", _gX); B(_kSkin, "_Rest", _gRest); B(_kSkin, "_NodeFRead", _gNodeF);

            int nodeGroups = (nodes + 63) / 64, pointGroups = (P + 63) / 64, gridGroups = (gridCells + 63) / 64;
            for (int s = 0; s < _substeps * _repeat; s++)
            {
                cmd.DispatchCompute(cs, _kPredict, nodeGroups, 1, 1);
                for (int it = 0; it < _iters; it++)
                {
                    cmd.DispatchCompute(cs, _kRegion, rx, ry, 1);
                    cmd.DispatchCompute(cs, _kGoal, nodeGroups, 1, 1);
                }
                if (bodyOn && P > 0)
                {
                    cmd.DispatchCompute(cs, _kEmbed, pointGroups, 1, 1);
                    cmd.DispatchCompute(cs, _kGather, nodeGroups, 1, 1);
                }
                bool lastSub = s == _substeps * _repeat - 1;
                if (lastSub) cmd.SetComputeIntParam(cs, "_StatsShapes", 1);
                cmd.DispatchCompute(cs, _kShapes, nodeGroups, 1, 1);
                if (lastSub) cmd.SetComputeIntParam(cs, "_StatsShapes", 0);
                for (int c = 0; c < _collide; c++)
                {
                    bool last = s == _substeps * _repeat - 1 && c == _collide - 1;
                    if (last) cmd.SetComputeIntParam(cs, "_StatsOn", 1);
                    cmd.DispatchCompute(cs, _kClear, gridGroups, 1, 1);
                    cmd.DispatchCompute(cs, _kInsert, nodeGroups, 1, 1);
                    cmd.DispatchCompute(cs, _kCollide, nodeGroups, 1, 1);
                    cmd.DispatchCompute(cs, _kApply, nodeGroups, 1, 1);
                }
                cmd.DispatchCompute(cs, _kVelocity, nodeGroups, 1, 1);
            }
            cmd.DispatchCompute(cs, _kNodeF, nodeGroups, 1, 1);
            if (bodyOn && P > 0) cmd.DispatchCompute(cs, _kOutput, pointGroups, 1, 1);

            // the splats, from the particles as they are now
            foreach (Organ o in _organs)
            {
                if (o.Draw == null) continue;
                bool shown = o.Renderer == null || (o.Renderer.enabled && o.Renderer.gameObject.activeInHierarchy);
                if (o.Draw.activeSelf != shown) o.Draw.SetActive(shown);
                if (o.Renderer != null && !o.Renderer.forceRenderingOff) o.Renderer.forceRenderingOff = true;
                if (!shown) continue;
                Matrix4x4 m = o.ToLocal, nm = m.inverse.transpose;
                cmd.SetComputeVectorParam(cs, "_ToLocal0", m.GetRow(0)); cmd.SetComputeVectorParam(cs, "_ToLocal1", m.GetRow(1)); cmd.SetComputeVectorParam(cs, "_ToLocal2", m.GetRow(2));
                cmd.SetComputeVectorParam(cs, "_Normal0", nm.GetRow(0)); cmd.SetComputeVectorParam(cs, "_Normal1", nm.GetRow(1)); cmd.SetComputeVectorParam(cs, "_Normal2", nm.GetRow(2));
                cmd.SetComputeIntParam(cs, "_SplatFirst", o.SplatFirst); cmd.SetComputeIntParam(cs, "_SplatCount", o.SplatCount);
                cmd.SetComputeFloatParam(cs, "_Half", o.Half);
                cmd.SetComputeIntParam(cs, "_Stride", o.Mesh.GetVertexBufferStride(0));
                cmd.SetComputeIntParam(cs, "_OffNormal", o.Mesh.GetVertexAttributeOffset(VertexAttribute.Normal));
                cmd.SetComputeIntParam(cs, "_OffColor", o.Mesh.GetVertexAttributeOffset(VertexAttribute.Color));
                cmd.SetComputeIntParam(cs, "_OffUV0", o.Mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0));
                cmd.SetComputeIntParam(cs, "_OffUV1", o.Mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord1));
                cmd.SetComputeIntParam(cs, "_OffUV2", o.Mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord2));
                cmd.SetComputeIntParam(cs, "_OffUV3", o.Mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord3));
                cmd.SetComputeBufferParam(cs, _kSkin, "_Vertices", o.Vb);
                cmd.DispatchCompute(cs, _kSkin, (o.SplatCount + 63) / 64, 1, 1);
            }
            cmd.EndSample(s_Sampler);
            Graphics.ExecuteCommandBuffer(cmd);

            _step++;
            if (_pending.Count >= 6) _pending.RemoveAt(0);
            var pend = new Pending { Step = _step, Stats = AsyncGPUReadback.Request(_gStats, 12 * 4, 0) };
            if (bodyOn && P > 0) { pend.Out = AsyncGPUReadback.Request(_gOut, 2 * P * 12, 0); pend.HasOut = true; }
            _pending.Add(pend);
            _shapeCount = shapeCount;

            _mainMs += _watch.Elapsed.TotalMilliseconds; _frames++;
            if (s_Recorder != null && s_Recorder.isValid && s_Recorder.gpuElapsedNanoseconds > 0) { _gpuMs += s_Recorder.gpuElapsedNanoseconds * 1e-6; _gpuFrames++; }
            if (_frames >= 150) Report();
        }

        void Report()
        {
            float r = _radius * 1e3f;
            int st = Mathf.Max(1, _statSteps);
            Debug.Log("[Surgeo] Dissect world: step " + _step + ", " + _nodes + " particles, main thread " + (_mainMs / _frames).ToString("0.000") + " ms a step (apply " + (_applyMs / _frames).ToString("0.000") +
                      " ms), GPU " + (_gpuFrames > 0 ? (_gpuMs / _gpuFrames).ToString("0.00") + " ms" : "n/a") + ", state " + (_lagSum / (float)_frames).ToString("0.0") + " steps behind, " + _shapeCount + " instrument shapes, " +
                      _attCount + " holds; pairs of particles of two organs overlapping at the end of a step (mean over " + _statSteps + " steps): past " + (0.25f * r).ToString("0.00") + " mm " + (_pairSum[0] / (float)st).ToString("0.0") +
                      ", past " + (0.5f * r).ToString("0.00") + " mm " + (_pairSum[1] / (float)st).ToString("0.0") + ", past " + r.ToString("0.00") + " mm " + (_pairSum[2] / (float)st).ToString("0.0") + ", past " + (1.5f * r).ToString("0.00") +
                      " mm " + (_pairSum[3] / (float)st).ToString("0.0") + "; deepest " + (_deepest * 1e-3f).ToString("0.00") + " mm (ever " + (_deepestEver * 1e-3f).ToString("0.00") + " mm; a particle is " + (2f * r).ToString("0.0") +
                      " mm across); farthest from rest: static organs " + (_farStatic * 1e-3f).ToString("0.0") + " mm, the body " + (_farBody * 1e-3f).ToString("0.0") + " mm; particles in cells over full " + _overfull + "; not a number or flown off (most in a step) " + _nan + "; pushed by a field in the last substep of each step: other organs " + _pushA + ", lining " + _pushB + "; field rebuilds " + _fieldBuilds + (_leaving != 0 ? "; the body is on its way out" : "") + ".");
            _mainMs = _gpuMs = _applyMs = 0; _frames = _gpuFrames = 0; _lagSum = 0; _statSteps = 0; _deepest = 0; _overfull = 0; _farStatic = 0; _farBody = 0; _nan = 0; _pushA = 0; _pushB = 0;
            for (int i = 0; i < 4; i++) _pairSum[i] = 0;
        }

        int GatherShapes()
        {
            Bounds box = _box; box.Expand(2f * 0.04f);
            int count = Physics.OverlapBoxNonAlloc(box.center, box.extents, _colliders, Quaternion.identity, _body.CollisionLayers, QueryTriggerInteraction.Ignore);
            int n = 0;
            Transform bt = _body.transform;
            for (int i = 0; i < count; i++)
            {
                Collider c = _colliders[i];
                _colliders[i] = null;
                if (c == null || !c.enabled) continue;
                if (_body.IgnoredColliders.Count > 0 && _body.IgnoredColliders.Contains(c)) continue;
                Transform t = c.transform;
                if (t == bt || t.IsChildOf(bt)) continue;
                if (n >= _shapes.Length) Array.Resize(ref _shapes, _shapes.Length * 2);
                Vector3 ls = t.lossyScale;
                Vector3 sc = new Vector3(Mathf.Abs(ls.x), Mathf.Abs(ls.y), Mathf.Abs(ls.z));
                if (c is SphereCollider sphere)
                {
                    Vector3 w = t.TransformPoint(sphere.center);
                    _shapes[n++] = new GpuShape { A = new float4(w.x, w.y, w.z, 0f), B = new float4(0, 0, 0, sphere.radius * Mathf.Max(sc.x, Mathf.Max(sc.y, sc.z))), Rot = new float4(0, 0, 0, 1) };
                }
                else if (c is CapsuleCollider cap)
                {
                    Vector3 w = t.TransformPoint(cap.center);
                    int dir = Mathf.Clamp(cap.direction, 0, 2);
                    Vector3 axis = t.TransformDirection(dir == 0 ? Vector3.right : dir == 1 ? Vector3.up : Vector3.forward);
                    float axisScale = dir == 0 ? sc.x : dir == 1 ? sc.y : sc.z;
                    float radial = dir == 0 ? Mathf.Max(sc.y, sc.z) : dir == 1 ? Mathf.Max(sc.x, sc.z) : Mathf.Max(sc.x, sc.y);
                    float radius = cap.radius * radial;
                    float half = Mathf.Max(0f, 0.5f * cap.height * axisScale - radius);
                    Vector3 p0 = w - axis * half, p1 = w + axis * half;
                    _shapes[n++] = new GpuShape { A = new float4(p0.x, p0.y, p0.z, 1f), B = new float4(p1.x, p1.y, p1.z, radius), Rot = new float4(0, 0, 0, 1) };
                }
                else if (c is BoxCollider bc)
                {
                    Vector3 w = t.TransformPoint(bc.center);
                    Vector3 he = Vector3.Scale(bc.size * 0.5f, sc);
                    Quaternion q = t.rotation;
                    _shapes[n++] = new GpuShape { A = new float4(w.x, w.y, w.z, 2f), He = new float4(he.x, he.y, he.z, 0f), Rot = new float4(q.x, q.y, q.z, q.w) };
                }
            }
            if (_gShapes.count < _shapes.Length) { _gShapes.Release(); _gShapes = new ComputeBuffer(_shapes.Length, 96); }
            return n;
        }

        /// <summary>The bed's bands released so far break the blocks the body shares with the other organs there: each organ's part goes on alone.</summary>
        void BedRelease()
        {
            float released = _bed != null ? _bed.Released : 0f;
            if (released == _releasedSeen) return;
            if (released < _releasedSeen) { _releasedSeen = released; return; }   // a reset: what is broken stays broken
            _releasedSeen = released;
            int bands = _bed != null ? Mathf.Max(1, _bed.Bands) : 1, broke = 0, left = 0;
            for (int r = 0; r < _regions; r++)
            {
                if (_regBand[r] < 0) continue;
                if (_regOn[r] == 0) continue;
                if ((_regBand[r] + 0.5f) / bands >= released) { left++; continue; }
                _regOn[r] = 0; broke++;
            }
            if (broke == 0) return;
            // the parts of the broken blocks: the two entries after each one, in the order they were made
            int part = 0;
            for (int r = 0; r < _regions; r++) if (_regBand[r] >= 0) { part++; }
            int whole = _regions - 2 * part, at = whole;
            for (int r = 0; r < whole; r++)
            {
                if (_regBand[r] < 0) continue;
                if (_regOn[r] == 0) { _regOn[at] = 1; _regOn[at + 1] = 1; }
                at += 2;
            }
            _gRegOn.SetData(_regOn);
            Debug.Log("[Surgeo] Dissect world: the bed released to " + released.ToString("0.00") + ": " + broke + " shared blocks broken, " + left + " still hold the body.");
        }

        // ------------------------------------------------------------------ the old body's state, from the GPU

        void ApplyReadback()
        {
            if (!_built || _pending.Count == 0) return;
            long t0 = Stopwatch.GetTimestamp();
            int use = -1;
            for (int i = 0; i < _pending.Count; i++)
            {
                Pending p = _pending[i];
                if (!p.Stats.done) continue;
                if (p.HasOut && !p.Out.done) continue;
                use = i;
            }
            if (use < 0) { _lagSum += _step - _applied; return; }
            for (int i = 0; i <= use; i++)
            {
                Pending p = _pending[i];
                if (p.Stats.done && !p.Stats.hasError)
                {
                    NativeArray<uint> s = p.Stats.GetData<uint>();
                    if (s.Length >= 6)
                    {
                        for (int k = 0; k < 4; k++) _pairSum[k] += s[k];
                        _pairsEver += s[1];
                        if (s[4] > _deepest) _deepest = s[4];
                        if (s[4] > _deepestEver) _deepestEver = s[4];
                        _overfull += s[5];
                        if (s.Length >= 8) { if (s[6] > _farStatic) _farStatic = s[6]; if (s[7] > _farBody) _farBody = s[7]; }
                        if (s.Length >= 12) { if (s[8] > _nan) _nan = s[8]; _pushA += s[9]; _pushB += s[10]; }
                        _statSteps++;
                    }
                }
            }
            Pending last = _pending[use];
            _pending.RemoveRange(0, use + 1);
            _applied = last.Step;
            _lagSum += _step - _applied;
            if (_body == null || _body.State == null || !_body.isActiveAndEnabled) return;
            bool has = last.HasOut && last.Out.done && !last.Out.hasError;
            if (!has) return;
            NativeArray<float3> data = last.Out.GetData<float3>();
            SoftBodyState st = _body.State;
            int P = Mathf.Min(_points, st.ParticleCount);
            if (data.Length < 2 * P) return;
            Matrix4x4 w2s = _body.WorldToSim;
            float dt = _dt;
            for (int p = 0; p < P; p++)
            {
                if (st.InvMass[p] <= 0f) continue;
                float3 xw = data[p], vw = data[P + p];
                if (!math.all(math.isfinite(xw))) continue;
                Vector3 x = w2s.MultiplyPoint3x4(xw), v = w2s.MultiplyVector(vw);
                st.Positions[p] = new Vec3(x.x, x.y, x.z);
                st.Velocities[p] = new Vec3(v.x, v.y, v.z);
                st.PrevPositions[p] = new Vec3(x.x - v.x * dt, x.y - v.y * dt, x.z - v.z * dt);
            }
            st.StepCount++;
            _body.NotifyPositionsMoved();
            _body.Renderer?.Apply(st);
            _applyMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
    }
}
