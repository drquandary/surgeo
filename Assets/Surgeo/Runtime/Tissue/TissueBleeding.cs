using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Bleeding of a <see cref="LayeredTissueBody"/>, for drawing. Every particle on a wound wall (the cut surface of
    /// an incision, as the <see cref="LayeredTissueRenderer"/> draws it) bleeds from the moment it is cut: at
    /// <see cref="BleedRate"/> times its layer's share (<see cref="LayerShare"/>: muscle bleeds most, fascia hardly), times
    /// a variation over the tissue (patches of <see cref="PatchSize"/>, and a few points, <see cref="VesselShare"/>,
    /// that are small vessels bleeding <see cref="VesselFactor"/> times more), falling to <see cref="Ooze"/> of it over
    /// <see cref="FadeTime"/>. The blood runs, pools and drips (<see cref="BloodFilm"/>, stepped every frame with the
    /// particles' positions and gravity) on the wound walls (each keeps a coat of about <see cref="WallHold"/>) and on
    /// the top surface within <see cref="SkinReach"/> of them (<see cref="SkinHold"/>), and goes to the renderer's
    /// vertex colours, which the Surgeo/TissueHDRP shader draws as blood (SurgeoBlood.hlsl).
    ///
    /// A drawing model: it does not change the simulation, and nothing removes the blood (no suction or swabs).
    /// Instruments (<see cref="InstrumentBlood"/>) ask <see cref="AmountNear"/> where they touch blood; the blood
    /// that drips off (the bottom of a wound cut through, the edge of the skin band) can land elsewhere
    /// (<see cref="CollectDrips"/>, <see cref="TakeDrops"/>, BloodStains).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(LayeredTissueBody))]
    [DefaultExecutionOrder(100)] // LateUpdate after the LayeredTissueRenderer (order 0) rebuilt its vertices
    public sealed class TissueBleeding : MonoBehaviour
    {
        [Tooltip("Bleed at all (off: the tissue stays dry).")]
        public bool Bleed = true;
        [Tooltip("Full rate of a fresh cut surface point of a layer that bleeds fully (muscle), in blood units per second (1 unit is about a millimetre of film).")]
        public float BleedRate = 0.22f;
        [Tooltip("Seconds over which a fresh cut falls from full bleeding towards oozing.")]
        public float FadeTime = 12f;
        [Tooltip("Share of the full rate a cut keeps after a long time (oozing).")]
        public float Ooze = 0.2f;
        [Tooltip("Size (m) of the patches over which the bleeding varies (in the rest shape).")]
        public float PatchSize = 0.004f;
        [Tooltip("Share of the cut surface points that are small bleeding vessels.")]
        [Range(0f, 1f)] public float VesselShare = 0.04f;
        [Tooltip("How many times more a small vessel bleeds.")]
        public float VesselFactor = 5f;
        [Tooltip("Shortest time (s) between two updates of the film's surface after cuts.")]
        public float TopologyInterval = 0.15f;
        [Tooltip("Blood (units) a point needs before instruments pick it up (AmountNear).")]
        public float WetThreshold = 0.05f;

        [Header("Film (BloodFilm)")]
        [Tooltip("Film that stays on a slope (units) where nothing else is set.")]
        public float Hold = 0.05f;
        [Tooltip("Film a wound wall keeps (units): the cut surface stays coated.")]
        public float WallHold = 0.3f;
        [Tooltip("Size (m) of the patches over which the coat of the walls and the skin varies.")]
        public float HoldPatch = 0.003f;
        [Tooltip("How much the coat varies (0: WallHold and SkinHold everywhere, 0.7: from 0.3 to 1.7 times them).")]
        [Range(0f, 1f)] public float HoldVariation = 0.7f;
        [Tooltip("Film the top surface (skin, serosa) keeps before blood runs on (units).")]
        public float SkinHold = 0.15f;
        [Tooltip("Blood is drawn on the top surface (skin, serosa) only this close (m, rest shape) to a wound wall.")]
        public float SkinReach = 0.003f;
        [Tooltip("Runs follow the steepest way (BloodFilm.FlowPower).")]
        public float FlowPower = 3f;
        [Tooltip("Most a low point on the open edge keeps (the rest drips off).")]
        public float DripLimit = 0.6f;
        [Tooltip("Largest amount on a point (a deep pool).")]
        public float MaxAmount = 2f;
        [Tooltip("Share of the excess above Hold that runs to lower neighbours per second at slope 1.")]
        public float FlowRate = 12f;
        [Tooltip("Share of the difference to a drier neighbour that wet blood spreads per second (on the flat).")]
        public float SpreadRate = 0.4f;
        [Tooltip("Only blood above this spreads on the flat.")]
        public float SpreadMin = 0.2f;

        public LayeredTissueBody Tissue { get; private set; }
        public BloodFilm Film { get; } = new BloodFilm();
        /// <summary>Particles that bleed (cut surface).</summary>
        public int SourceCount { get; private set; }
        /// <summary>Particles with more than WetThreshold of blood (instruments pick up blood from these).</summary>
        public int WetCount => _wet.Count;
        public double LastStepMilliseconds { get; private set; }

        /// <summary>Blood that left the film at one point (see <see cref="TakeDrops"/>).</summary>
        public struct Drop
        {
            /// <summary>Where it left (world).</summary>
            public Vector3 Point;
            /// <summary>The surface normal there (world, unit; zero when unknown).</summary>
            public Vector3 Normal;
            /// <summary>Blood (film units).</summary>
            public float Amount;
            /// <summary>True when it left from the top surface (skin, serosa: it runs on over it).</summary>
            public bool FromTop;
            /// <summary>
            /// True when it left a wound wall at the tissue's bottom surface (the underside of a wall cut through): it falls
            /// free. A drop from a wound wall anywhere else (the bottom of a cut that does not go through) stays in the
            /// wound.
            /// </summary>
            public bool Falls;
        }

        /// <summary>
        /// Set by whoever takes the blood that leaves (BloodStains): the film's drips gather per particle until
        /// <see cref="TakeDrops"/> takes them. Off: drips are only counted (BloodFilm.Dripped).
        /// </summary>
        [NonSerialized] public bool CollectDrips;
        /// <summary>Every active TissueBleeding (for instruments).</summary>
        public static IReadOnlyList<TissueBleeding> All => _all;

        private static readonly List<TissueBleeding> _all = new List<TissueBleeding>();
        private LayeredTissueRenderer _renderer;
        private LayeredTissueModel _model;
        private int _topologyVersion = int.MinValue;
        private float _topologyTime;
        private readonly List<int> _wet = new List<int>(1024);
        private readonly System.Diagnostics.Stopwatch _clock = new System.Diagnostics.Stopwatch();

        private void Start()
        {
            // -surgeo-blood-set Name=value,... sets public fields of every TissueBleeding (checks of the look).
            SurgeoCommandLine.SetFields(this, SurgeoCommandLine.RawValue("-surgeo-blood-set"), "bleeding '" + name + "'");
            ApplyShaderLook();
        }

        private static bool _lookApplied;

        /// <summary>
        /// -surgeo-blood-look Name=value,... sets the blood shading of every Surgeo/TissueHDRP material in the scene (once):
        /// Color=r:g:b (sRGB), Absorb=r:g:b, Smoothness, Bump (m per unit), EdgeNoise (SurgeoBlood.hlsl).
        /// </summary>
        public static void ApplyShaderLook()
        {
            if (_lookApplied) return;
            _lookApplied = true;
            string list = SurgeoCommandLine.RawValue("-surgeo-blood-look");
            if (string.IsNullOrEmpty(list)) return;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var values = new List<(int id, Vector4 v, bool color, bool vector)>();
            foreach (string item in list.Split(','))
            {
                string[] kv = item.Split('=');
                if (kv.Length != 2) continue;
                string[] parts = kv[1].Split(':');
                var v = Vector4.zero;
                bool ok = true;
                for (int i = 0; i < parts.Length && i < 4; i++)
                {
                    ok &= float.TryParse(parts[i], System.Globalization.NumberStyles.Float, ci, out float x);
                    v[i] = x;
                }
                if (!ok) { Debug.LogWarning("[Surgeo] blood look: cannot read " + item); continue; }
                string key = kv[0].Trim();
                bool vector = parts.Length > 1;
                if (key == "Color") v.w = 1f;
                values.Add((Shader.PropertyToID("_SurgeoBlood" + key), v, key == "Color", vector));
                Debug.Log("[Surgeo] blood look: _SurgeoBlood" + key + " = " + kv[1]);
            }
            var done = new HashSet<Material>();
            foreach (Renderer r in FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                foreach (Material m in r.sharedMaterials)
                {
                    if (m == null || !done.Add(m) || !m.HasProperty("_SurgeoBloodColor")) continue;
                    foreach (var (id, v, color, vector) in values)
                    {
                        if (color) m.SetColor(id, new Color(v.x, v.y, v.z, 1f));
                        else if (vector) m.SetVector(id, v);
                        else m.SetFloat(id, v.x);
                    }
                }
            Debug.Log("[Surgeo] blood look set on " + done.Count + " materials (those with the blood properties).");
        }

        private void OnEnable() { if (!_all.Contains(this)) _all.Add(this); }
        private void OnDisable() { _all.Remove(this); }

        /// <summary>The share of BleedRate a layer bleeds at, by its look (LayeredTissueSpec: TissueLayerSpec.Look).</summary>
        public static float LayerShare(string look)
        {
            switch (look)
            {
                case "Muscle": return 1.0f;
                case "Dermis": return 0.8f;   // the dermal plexus: a skin edge oozes all along
                case "Mucosa": return 0.6f;
                case "Bowel": return 0.4f;
                case "Fat": return 0.4f;      // small vessels between the lobules (VesselShare gives the bleeders)
                case "Fascia":
                case "Tendon": return 0.1f;
                default: return 0.5f;
            }
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Tissue == null) Tissue = GetComponent<LayeredTissueBody>();
                if (Tissue == null || Tissue.Model == null || Tissue.Body == null || Tissue.Body.State == null) return;
                if (_renderer == null) _renderer = Tissue.TissueRenderer != null ? Tissue.TissueRenderer : GetComponent<LayeredTissueRenderer>();
                if (_renderer == null) return;
                _clock.Restart();
                SoftBodyState state = Tissue.Body.State;
                if (_model != Tissue.Model)
                {
                    // Built (again): start dry.
                    _model = Tissue.Model;
                    Film.Clear();
                    _pendingDrips.Clear();
                    _topologyVersion = int.MinValue;
                }
                ApplySettings();
                // A stroke cuts many times a second: the film's surface follows the drawn one at most every
                // TopologyInterval (between them new particles are dry and unconnected).
                if (_renderer.TopologyVersion != _topologyVersion && (_topologyVersion == int.MinValue || Time.time - _topologyTime >= TopologyInterval))
                {
                    _topologyTime = Time.time;
                    RebuildSurface(state);
                    if (Bleed) AddSources(state);
                    _topologyVersion = _renderer.TopologyVersion;
                }
                else if (Film.Count != state.ParticleCount) Film.Resize(state.ParticleCount);
    
                Vector3 g = Tissue.Body.WorldToSim.MultiplyVector(Physics.gravity);
                Vec3 up = g.sqrMagnitude > 1e-12f ? CoreConvert.ToVec3(-g.normalized) : new Vec3(0f, 1f, 0f);
                if (!Bleed) Film.ClearSources();
                Film.RecordDrips = CollectDrips;
                Film.Step(Time.deltaTime, state.Positions, up);
                if (CollectDrips)
                    foreach (var (particle, amount) in Film.Drips)
                        _pendingDrips[particle] = (_pendingDrips.TryGetValue(particle, out float had) ? had : 0f) + amount;
                FindWet(state.Positions);
                _renderer.ApplyBlood(Film.Amount, Film.Count);
                LastStepMilliseconds = _clock.Elapsed.TotalMilliseconds;
            }
            finally { Surgeo.Runtime.FrameCost.End("Script TissueBleeding LateUpdate", fcStart); }
        }

        private readonly Dictionary<int, float> _pendingDrips = new Dictionary<int, float>();
        private readonly List<int> _dropKeys = new List<int>();

        /// <summary>
        /// The points whose gathered drips (since <see cref="CollectDrips"/> went on) reached dropAmount, as drops (world
        /// point, the surface normal there, the amount, top surface or wound wall); their gathered blood is taken.
        /// Returns how many were added to result.
        /// </summary>
        public int TakeDrops(float dropAmount, List<Drop> result)
        {
            if (_pendingDrips.Count == 0 || Tissue == null || Tissue.Body == null || Tissue.Body.State == null) return 0;
            SoftBodyState state = Tissue.Body.State;
            Matrix4x4 toWorld = Tissue.Body.SimToWorld;
            _dropKeys.Clear();
            foreach (var kv in _pendingDrips) if (kv.Value >= dropAmount) _dropKeys.Add(kv.Key);
            int added = 0;
            foreach (int i in _dropKeys)
            {
                float amount = _pendingDrips[i];
                _pendingDrips.Remove(i);
                if (i < 0 || i >= state.ParticleCount) continue;
                Vec3 n = Film.NormalAt(i, state.Positions);
                Vector3 nw = toWorld.MultiplyVector(CoreConvert.ToVector3(n));
                result.Add(new Drop
                {
                    Point = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(state.Positions[i])),
                    Normal = nw.sqrMagnitude > 1e-12f ? nw.normalized : Vector3.zero,
                    Amount = amount,
                    FromTop = i < _kind.Length && _kind[i] == 1,
                    Falls = i < _kind.Length && _kind[i] == 2 && _model != null && _model.NodeLevel(i) == _model.LevelCount - 1
                });
                added++;
            }
            return added;
        }

        /// <summary>
        /// Takes blood off the film within radius (world) of a point, up to most in all, from the wettest points first
        /// (a swab pressed there soaks it up). Returns how much it took.
        /// </summary>
        public float TakeNear(Vector3 worldPoint, float worldRadius, float most)
        {
            if (!(most > 0f) || Tissue == null || Tissue.Body == null || Tissue.Body.State == null || _wet.Count == 0) return 0f;
            SoftBodyState state = Tissue.Body.State;
            float k = Tissue.Body.WorldToSimScale;
            Vec3 p = CoreConvert.ToVec3(Tissue.Body.WorldToSim.MultiplyPoint3x4(worldPoint));
            float r2 = worldRadius * k * worldRadius * k;
            float sum = 0f;
            _takeNear.Clear();
            foreach (int i in _wet)
            {
                if (i >= state.ParticleCount || Vec3.DistanceSq(state.Positions[i], p) > r2) continue;
                _takeNear.Add(i);
                sum += Film.Amount[i];
            }
            if (sum <= 0f) return 0f;
            float share = Math.Min(1f, most / sum), taken = 0f;
            foreach (int i in _takeNear) taken += Film.Take(i, Film.Amount[i] * share);
            return taken;
        }

        private readonly List<int> _takeNear = new List<int>(64);

        /// <summary>
        /// The film point a drop falling from a world point along down meets first: the nearest surface particle within
        /// lateral (m) of the line, between minDown and maxDown (m) along it. False when there is none.
        /// </summary>
        public bool FirstBelow(Vector3 worldPoint, Vector3 down, float lateral, float minDown, float maxDown, out int particle, out float distance)
        {
            particle = -1;
            distance = float.MaxValue;
            if (Tissue == null || Tissue.Body == null || Tissue.Body.State == null || Film.Count == 0) return false;
            SoftBodyState state = Tissue.Body.State;
            float k = Tissue.Body.WorldToSimScale;
            Vec3 p = CoreConvert.ToVec3(Tissue.Body.WorldToSim.MultiplyPoint3x4(worldPoint));
            Vec3 d = CoreConvert.ToVec3(Tissue.Body.WorldToSim.MultiplyVector(down).normalized);
            float lat2 = lateral * k * lateral * k, lo = minDown * k, hi = maxDown * k;
            int n = Math.Min(Film.Count, state.ParticleCount);
            for (int i = 0; i < n; i++)
            {
                if (!Film.IsSurface(i)) continue;
                Vec3 r = state.Positions[i] - p;
                float along = Vec3.Dot(r, d);
                if (along < lo || along > hi || along >= distance) continue;
                if (r.LengthSq - along * along > lat2) continue;
                distance = along;
                particle = i;
            }
            if (particle < 0) return false;
            distance /= Math.Max(1e-6f, k);
            return true;
        }

        /// <summary>Blood that lands on the film at a particle (a drop from above).</summary>
        public void Catch(int particle, float amount) => Film.Add(particle, amount);

        /// <summary>Blood gathered from drips and not yet taken as drops.</summary>
        public float PendingDrips()
        {
            float s = 0f;
            foreach (var kv in _pendingDrips) s += kv.Value;
            return s;
        }

        private void ApplySettings()
        {
            Film.FadeTime = FadeTime;
            Film.Ooze = Ooze;
            Film.Hold = Hold;
            Film.DripLimit = DripLimit;
            Film.MaxAmount = MaxAmount;
            Film.FlowRate = FlowRate;
            Film.FlowPower = FlowPower;
            Film.SpreadRate = SpreadRate;
            Film.SpreadMin = SpreadMin;
        }

        /// <summary>
        /// The film's surface: the wound walls and the top surface (skin, serosa) within SkinReach of them, not the
        /// bottom (the underside of a slab, the lumen of a hollow organ) and not the top surface farther away (its
        /// triangles are large away from the cuts, and a run of blood across them shows their straight edges; in an
        /// operation the skin around the wound is swabbed or under drapes). Wound wall particles keep WallHold (in
        /// patches), the top surface SkinHold (in patches), and the open edge of that band keeps no more than that:
        /// what runs there leaves.
        /// </summary>
        private void RebuildSurface(SoftBodyState state)
        {
            List<int> tris = _renderer.DrawnTriangles;
            List<int> sub = _renderer.DrawnSubMesh;
            List<bool> cut = _renderer.DrawnCut;
            int bottom = Tissue.Model.BottomSubMesh;
            int n = state.ParticleCount;
            if (_kind.Length < n) _kind = new byte[Math.Max(n, _kind.Length * 2)];
            Array.Clear(_kind, 0, n);
            for (int t = 0; t < sub.Count; t++)
            {
                byte k = cut[t] ? (byte)2 : sub[t] == 0 ? (byte)1 : (byte)0;
                if (k == 0) continue;
                for (int c = 0; c < 3; c++)
                {
                    int p = tris[t * 3 + c];
                    if (p < n && _kind[p] < k) _kind[p] = k;
                }
            }
            MarkNearWound(state, n);
            _filmTris.Clear();
            for (int t = 0; t < sub.Count; t++)
            {
                if (sub[t] == bottom) continue;
                int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
                if (sub[t] == 0 && !(Near(a, n) && Near(b, n) && Near(c, n))) continue;
                _filmTris.Add(a); _filmTris.Add(b); _filmTris.Add(c);
            }
            Film.SetTopology(n, _filmTris);
            Film.ClearSurfaceSettings();
            for (int i = 0; i < n; i++)
            {
                if (_kind[i] == 0) continue;
                // Patches of a thinner and a thicker coat, so the cut tissue and the skin edge show through in places.
                Vec3 r = state.RestPositions[i];
                float f = 1f / Math.Max(1e-4f, HoldPatch);
                float v = 1f - HoldVariation + 2f * HoldVariation * ValueNoise(r.x * f + 31.7f, r.y * f + 5.3f, r.z * f + 17.1f);
                if (_kind[i] == 2) Film.SetHold(i, WallHold * v);
                else
                {
                    Film.SetHold(i, SkinHold * v);
                    if (Film.IsBoundary(i)) Film.SetDripLimit(i, SkinHold * v);
                }
            }
        }

        private bool Near(int p, int n) => p < n && (_kind[p] != 1 || _near[p]);

        /// <summary>_near: top surface particles within SkinReach (rest shape) of a wound wall particle.</summary>
        private void MarkNearWound(SoftBodyState state, int n)
        {
            if (_near.Length < n) _near = new bool[Math.Max(n, _near.Length * 2)];
            Array.Clear(_near, 0, n);
            float reach = SkinReach * Tissue.Body.WorldToSimScale;
            if (reach <= 0f) return;
            // The wound particles in cells of reach, sorted by cell key.
            int m = 0;
            for (int i = 0; i < n; i++) if (_kind[i] == 2) m++;
            if (m == 0) return;
            if (_woundKeys.Length < m) { _woundKeys = new long[m * 2]; _woundIdx = new int[m * 2]; }
            float inv = 1f / reach;
            m = 0;
            for (int i = 0; i < n; i++)
            {
                if (_kind[i] != 2) continue;
                Vec3 r = state.RestPositions[i];
                _woundKeys[m] = CellKey((int)Math.Floor(r.x * inv), (int)Math.Floor(r.y * inv), (int)Math.Floor(r.z * inv));
                _woundIdx[m++] = i;
            }
            Array.Sort(_woundKeys, _woundIdx, 0, m);
            float r2 = reach * reach;
            for (int i = 0; i < n; i++)
            {
                if (_kind[i] != 1) continue;
                Vec3 r = state.RestPositions[i];
                int cx = (int)Math.Floor(r.x * inv), cy = (int)Math.Floor(r.y * inv), cz = (int)Math.Floor(r.z * inv);
                bool near = false;
                for (int x = cx - 1; x <= cx + 1 && !near; x++)
                    for (int y = cy - 1; y <= cy + 1 && !near; y++)
                        for (int z = cz - 1; z <= cz + 1 && !near; z++)
                        {
                            long key = CellKey(x, y, z);
                            int lo = 0, hi = m;
                            while (lo < hi) { int mid = (lo + hi) >> 1; if (_woundKeys[mid] < key) lo = mid + 1; else hi = mid; }
                            for (int k = lo; k < m && _woundKeys[k] == key; k++)
                                if (Vec3.DistanceSq(state.RestPositions[_woundIdx[k]], r) <= r2) { near = true; break; }
                        }
                _near[i] = near;
            }
        }

        private bool[] _near = Array.Empty<bool>();
        private long[] _woundKeys = Array.Empty<long>();
        private int[] _woundIdx = Array.Empty<int>();

        private readonly List<int> _filmTris = new List<int>(4096);
        private byte[] _kind = Array.Empty<byte>(); // 0 other, 1 top surface, 2 wound wall

        /// <summary>Every particle of a drawn wound wall triangle bleeds (a particle cut earlier keeps its clock).</summary>
        private void AddSources(SoftBodyState state)
        {
            List<int> tris = _renderer.DrawnTriangles;
            List<int> sub = _renderer.DrawnSubMesh;
            List<bool> cut = _renderer.DrawnCut;
            LayeredTissueSpec spec = Tissue.Model.Spec;
            int layers = spec.Layers.Count;
            float[] share = new float[layers];
            for (int l = 0; l < layers; l++) share[l] = LayerShare(spec.Layers[l].Look);
            for (int t = 0; t < cut.Count; t++)
            {
                if (!cut[t]) continue;
                int layer = sub[t] - 1;
                if (layer < 0 || layer >= layers) continue;
                for (int k = 0; k < 3; k++)
                {
                    int p = tris[t * 3 + k];
                    if (p >= state.ParticleCount) continue;
                    float rate = BleedRate * share[layer] * Variation(state.RestPositions[p]);
                    Film.SetSource(p, rate);
                }
            }
            int n = 0;
            for (int i = 0; i < Film.Count; i++) if (Film.Rate(i) > 0f) n++;
            SourceCount = n;
        }

        /// <summary>
        /// How much a point bleeds relative to its layer: smooth patches (0.35 to 1) and, at VesselShare of the
        /// points, a small vessel (times VesselFactor). From the rest position, so both sides of a cut agree.
        /// </summary>
        public float Variation(Vec3 rest)
        {
            float s = 1f / Math.Max(1e-4f, PatchSize);
            float patch = 0.35f + 0.65f * ValueNoise(rest.x * s, rest.y * s, rest.z * s);
            // Vessels: cells of half a patch, one random point each.
            float c = 2f * s;
            int cx = (int)Math.Floor(rest.x * c), cy = (int)Math.Floor(rest.y * c), cz = (int)Math.Floor(rest.z * c);
            bool vessel = Hash(cx, cy, cz, 17) < VesselShare;
            return patch * (vessel ? VesselFactor : 1f);
        }

        private void FindWet(Vec3[] positions)
        {
            _wet.Clear();
            float[] a = Film.Amount;
            int n = Math.Min(Film.Count, positions.Length);
            for (int i = 0; i < n; i++) if (a[i] > WetThreshold) _wet.Add(i);
            // A grid of the wet points (cells of WetCell, sorted by cell key) for AmountNear.
            _cell = Math.Max(1e-4f, WetCell * Tissue.Body.WorldToSimScale);
            int m = _wet.Count;
            if (_wetKeys.Length < m) { _wetKeys = new long[Math.Max(m, _wetKeys.Length * 2)]; _wetIdx = new int[_wetKeys.Length]; }
            float inv = 1f / _cell;
            for (int k = 0; k < m; k++)
            {
                Vec3 p = positions[_wet[k]];
                _wetKeys[k] = CellKey((int)Math.Floor(p.x * inv), (int)Math.Floor(p.y * inv), (int)Math.Floor(p.z * inv));
                _wetIdx[k] = _wet[k];
            }
            Array.Sort(_wetKeys, _wetIdx, 0, m);
            _wetSorted = m;
        }

        [Tooltip("Cell size (m) of the grid AmountNear searches.")]
        public float WetCell = 0.005f;
        private long[] _wetKeys = Array.Empty<long>();
        private int[] _wetIdx = Array.Empty<int>();
        private int _wetSorted;
        private float _cell = 0.005f;

        private static long CellKey(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>
        /// The most blood on this tissue within worldRadius of a world point (0 when none above WetThreshold).
        /// </summary>
        public float AmountNear(Vector3 worldPoint, float worldRadius)
        {
            if (_wetSorted == 0 || Tissue == null || Tissue.Body == null || Tissue.Body.State == null) return 0f;
            Vec3 p = CoreConvert.ToVec3(Tissue.Body.WorldToSim.MultiplyPoint3x4(worldPoint));
            float r = worldRadius * Tissue.Body.WorldToSimScale;
            Vec3[] pos = Tissue.Body.State.Positions;
            float[] a = Film.Amount;
            float r2 = r * r, best = 0f, inv = 1f / _cell;
            int x0 = (int)Math.Floor((p.x - r) * inv), x1 = (int)Math.Floor((p.x + r) * inv);
            int y0 = (int)Math.Floor((p.y - r) * inv), y1 = (int)Math.Floor((p.y + r) * inv);
            int z0 = (int)Math.Floor((p.z - r) * inv), z1 = (int)Math.Floor((p.z + r) * inv);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 64) return 0f; // a radius far beyond the cell size: not what this is for
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        long key = CellKey(x, y, z);
                        int k = LowerBound(key);
                        for (; k < _wetSorted && _wetKeys[k] == key; k++)
                        {
                            int i = _wetIdx[k];
                            if (i < pos.Length && Vec3.DistanceSq(pos[i], p) <= r2 && a[i] > best) best = a[i];
                        }
                    }
            return best;
        }

        private int LowerBound(long key)
        {
            int lo = 0, hi = _wetSorted;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (_wetKeys[mid] < key) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        /// <summary>One line for the log: sources, wet points, total and largest amount, made and dripped.</summary>
        public string Summary() =>
            "'" + name + "' blood: " + SourceCount + " bleeding points, " + WetCount + " wet, total " + Film.Total().ToString("0.0") + " units (largest " +
            Film.Max().ToString("0.00") + "), bled " + Film.Bled.ToString("0.0") + ", dripped " + Film.Dripped.ToString("0.0") + ", step " + LastStepMilliseconds.ToString("0.00") + " ms";

        // ------------------------------------------------------------------ noise

        private static float Hash(int x, int y, int z, int seed)
        {
            unchecked
            {
                uint h = (uint)x * 0x8da6b343u ^ (uint)y * 0xd8163841u ^ (uint)z * 0xcb1ab31fu ^ (uint)seed * 0x165667b1u;
                h ^= h >> 13; h *= 0x5bd1e995u; h ^= h >> 15;
                return (h & 0xffffff) / 16777216f;
            }
        }

        /// <summary>Value noise in 0..1, one feature per unit, smooth fade.</summary>
        private static float ValueNoise(float x, float y, float z)
        {
            int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y), iz = (int)Math.Floor(z);
            float fx = x - ix, fy = y - iy, fz = z - iz;
            fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy); fz = fz * fz * (3f - 2f * fz);
            float L(float a, float b, float t) => a + (b - a) * t;
            float c00 = L(Hash(ix, iy, iz, 3), Hash(ix + 1, iy, iz, 3), fx);
            float c10 = L(Hash(ix, iy + 1, iz, 3), Hash(ix + 1, iy + 1, iz, 3), fx);
            float c01 = L(Hash(ix, iy, iz + 1, 3), Hash(ix + 1, iy, iz + 1, 3), fx);
            float c11 = L(Hash(ix, iy + 1, iz + 1, 3), Hash(ix + 1, iy + 1, iz + 1, 3), fx);
            return L(L(c00, c10, fy), L(c01, c11, fy), fz);
        }
    }
}
