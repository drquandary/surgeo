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
    /// <see cref="FadeTime"/>. The blood runs, pools and drips on the drawn surface (<see cref="BloodFilm"/>, stepped
    /// every frame with the particles' positions and gravity), and goes to the renderer's vertex colours, which the
    /// Surgeo/TissueHDRP shader draws as blood (SurgeoBlood.hlsl).
    ///
    /// A drawing model: it does not change the simulation, and nothing removes the blood (no suction or swabs).
    /// Instruments (<see cref="InstrumentBlood"/>) ask <see cref="AmountNear"/> where they touch blood.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(LayeredTissueBody))]
    [DefaultExecutionOrder(100)] // LateUpdate after the LayeredTissueRenderer (order 0) rebuilt its vertices
    public sealed class TissueBleeding : MonoBehaviour
    {
        [Tooltip("Bleed at all (off: the tissue stays dry).")]
        public bool Bleed = true;
        [Tooltip("Full rate of a fresh cut surface point of a layer that bleeds fully (muscle), in blood units per second (1 unit is about a millimetre of film).")]
        public float BleedRate = 0.15f;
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
        [Tooltip("Film that stays on a slope (units).")]
        public float Hold = 0.05f;
        [Tooltip("Most a low point on the open edge keeps (the rest drips off).")]
        public float DripLimit = 0.6f;
        [Tooltip("Largest amount on a point (a deep pool).")]
        public float MaxAmount = 2f;

        public LayeredTissueBody Tissue { get; private set; }
        public BloodFilm Film { get; } = new BloodFilm();
        /// <summary>Particles that bleed (cut surface).</summary>
        public int SourceCount { get; private set; }
        /// <summary>Particles with more than WetThreshold of blood (instruments pick up blood from these).</summary>
        public int WetCount => _wet.Count;
        public double LastStepMilliseconds { get; private set; }
        /// <summary>Every active TissueBleeding (for instruments).</summary>
        public static IReadOnlyList<TissueBleeding> All => _all;

        private static readonly List<TissueBleeding> _all = new List<TissueBleeding>();
        private LayeredTissueRenderer _renderer;
        private LayeredTissueModel _model;
        private int _topologyVersion = int.MinValue;
        private float _topologyTime;
        private readonly List<int> _wet = new List<int>(1024);
        private readonly System.Diagnostics.Stopwatch _clock = new System.Diagnostics.Stopwatch();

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
                case "Fat": return 0.25f;     // few, scattered vessels (VesselShare gives the bleeders)
                case "Fascia":
                case "Tendon": return 0.1f;
                default: return 0.5f;
            }
        }

        private void LateUpdate()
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
                _topologyVersion = int.MinValue;
            }
            ApplySettings();
            // A stroke cuts many times a second: the film's surface follows the drawn one at most every
            // TopologyInterval (between them new particles are dry and unconnected).
            if (_renderer.TopologyVersion != _topologyVersion && (_topologyVersion == int.MinValue || Time.time - _topologyTime >= TopologyInterval))
            {
                _topologyTime = Time.time;
                Film.SetTopology(state.ParticleCount, _renderer.DrawnTriangles);
                if (Bleed) AddSources(state);
                _topologyVersion = _renderer.TopologyVersion;
            }
            else if (Film.Count != state.ParticleCount) Film.Resize(state.ParticleCount);

            Vector3 g = Tissue.Body.WorldToSim.MultiplyVector(Physics.gravity);
            Vec3 up = g.sqrMagnitude > 1e-12f ? CoreConvert.ToVec3(-g.normalized) : new Vec3(0f, 1f, 0f);
            if (!Bleed) Film.ClearSources();
            Film.Step(Time.deltaTime, state.Positions, up);
            FindWet(state.Positions);
            _renderer.ApplyBlood(Film.Amount, Film.Count);
            LastStepMilliseconds = _clock.Elapsed.TotalMilliseconds;
        }

        private void ApplySettings()
        {
            Film.FadeTime = FadeTime;
            Film.Ooze = Ooze;
            Film.Hold = Hold;
            Film.DripLimit = DripLimit;
            Film.MaxAmount = MaxAmount;
        }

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
