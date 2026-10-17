using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Moves the places where a soft body is held (its rest support, the pinned root of a fold) with the static anatomy
    /// round it when the mesh blends move that anatomy (the gas lifting the wall, the table tilt sliding the bowel, a lifted
    /// liver). The blends move the static organs; the holds of a soft body had stayed where they were built, so a soft
    /// terminal ileum held at its place sank 10 mm behind the lining and into the ascending colon as they slid past it
    /// (appendectomy l33). Each particle's shift is the blends' own: for each blend, the mean of its vertex moves within
    /// Reach of the particle's rest place (weighted by nearness), times the blend's weight now. Attachments of the given
    /// owners are moved by that shift every physics step; one another component set again (a pin after a cut) is taken
    /// as the new unshifted place.
    /// </summary>
    [DefaultExecutionOrder(100)]
    [AddComponentMenu("Surgeo/Demo/Blend Follow")]
    public sealed class BlendFollow : MonoBehaviour
    {
        public SoftBodyObject Body;
        [Tooltip("The attachment owners whose places follow the blends (the rest support, the pinned root of a fold).")]
        public List<int> Owners = new List<int>();
        public MeshBlend[] Blends = new MeshBlend[0];
        [Tooltip("How far (m) round a particle's rest place the blends' vertex moves are taken.")]
        public float Reach = 0.03f;
        [Tooltip("Only the moves of the organs the body touches as built (a vertex within Touch of a particle): the body goes with what it is fixed to, not with an organ that slides past it.")]
        public float Touch = 0.005f;
        [Tooltip("Meshes whose moves are not taken (the lining, lifted by the gas with the wall).")]
        public List<MeshFilter> Exclude = new List<MeshFilter>();
        [Tooltip("When not empty, only the moves of these organs (by name) are taken: the organs the body goes on into as built.")]
        public List<string> Only = new List<string>();
        [Tooltip("Set when Only is known; the field is made after.")]
        public bool Ready = true;

        Vector3[] _field;            // per particle per blend: the shift at weight 1 (world)
        int _particles, _blends;
        Vector3[] _shift = new Vector3[0];
        SoftBodyRestSupport _rest;
        readonly Dictionary<long, (Vec3 at, Vec3 written)> _places = new Dictionary<long, (Vec3, Vec3)>();

        /// <summary>The largest shift (m) of a held place at the last step (for logs and tests).</summary>
        public float LargestShift { get; private set; }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!Ready || Body == null || Body.State == null || Owners.Count == 0 || Blends.Length == 0) return;
                if (_field == null) Build();
                SoftBodyState s = Body.State;
                int n = Mathf.Min(s.ParticleCount, _particles);
                if (_shift.Length < s.ParticleCount) _shift = new Vector3[s.ParticleCount + s.ParticleCount / 4];
                float largest = 0f;
                for (int p = 0; p < s.ParticleCount; p++)
                {
                    Vector3 d = Vector3.zero;
                    if (p < n)
                        for (int b = 0; b < _blends; b++)
                        {
                            MeshBlend blend = Blends[b];
                            if (blend != null && blend.Weight != 0f) d += _field[p * _blends + b] * blend.Weight;
                        }
                    _shift[p] = d;
                }
                Matrix4x4 toSim = Body.WorldToSim;
                // A rest support that follows the body's own shape (an organ carried off its bed) sets its places from where
                // the body is: shifted again every step they would run away.
                if (_rest == null) _rest = Body.GetComponent<SoftBodyRestSupport>();
                int skip = _rest != null && _rest.FollowShape ? _rest.Owner : int.MinValue;
                var items = s.Attachments.Items;
                for (int i = 0; i < s.Attachments.Count; i++)
                {
                    if (!Owners.Contains(items[i].Owner) || items[i].Owner == skip) continue;
                    int p = items[i].Particle;
                    if (p < 0 || p >= s.ParticleCount) continue;
                    long key = ((long)items[i].Owner << 32) | (uint)p;
                    Vec3 now = items[i].Target;
                    if (!_places.TryGetValue(key, out var place) || (now - place.written).LengthSq > 1e-14f) place.at = now;
                    Vec3 shift = CoreConvert.ToVec3(toSim.MultiplyVector(_shift[p]));
                    place.written = place.at + shift;
                    items[i].Target = place.written;
                    _places[key] = place;
                    largest = Mathf.Max(largest, _shift[p].magnitude);
                }
                LargestShift = largest;
            }
            finally { Surgeo.Runtime.FrameCost.End("Script BlendFollow FixedUpdate", fcStart); }
        }

        /// <summary>For every particle and blend, the nearness weighted mean of the blend's vertex moves within Reach of the particle's rest place (world).</summary>
        void Build()
        {
            SoftBodyState s = Body.State;
            _particles = s.ParticleCount;
            _blends = Blends.Length;
            _field = new Vector3[_particles * _blends];
            Matrix4x4 simToWorld = Body.SimToWorld;
            var rest = new Vector3[_particles];
            for (int p = 0; p < _particles; p++)
                rest[p] = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions != null && p < s.RestPositions.Length ? s.RestPositions[p] : s.Positions[p]));
            float cell = Mathf.Max(0.005f, Reach), inv = 1f / cell, reach2 = Reach * Reach;
            int moved = 0;
            // The particles' rest places gridded, to find the organs the body touches.
            float tcell = Mathf.Max(0.002f, Touch), tinv = 1f / tcell, touch2 = Touch * Touch;
            var restGrid = new Dictionary<long, List<int>>();
            for (int p = 0; p < _particles; p++)
            {
                long key = Key(Mathf.FloorToInt(rest[p].x * tinv), Mathf.FloorToInt(rest[p].y * tinv), Mathf.FloorToInt(rest[p].z * tinv));
                if (!restGrid.TryGetValue(key, out List<int> list)) restGrid[key] = list = new List<int>(4);
                list.Add(p);
            }
            bool Touches(Vector3 q)
            {
                int cx = Mathf.FloorToInt(q.x * tinv), cy = Mathf.FloorToInt(q.y * tinv), cz = Mathf.FloorToInt(q.z * tinv);
                for (int x = cx - 1; x <= cx + 1; x++)
                    for (int y = cy - 1; y <= cy + 1; y++)
                        for (int z = cz - 1; z <= cz + 1; z++)
                        {
                            if (!restGrid.TryGetValue(Key(x, y, z), out List<int> list)) continue;
                            foreach (int p in list) if ((rest[p] - q).sqrMagnitude <= touch2) return true;
                        }
                return false;
            }
            var touched = new List<string>();
            for (int b = 0; b < _blends; b++)
            {
                MeshBlend blend = Blends[b];
                if (blend == null) continue;
                // The blend's vertices (where they are at weight 0) and their moves at weight 1, gridded.
                var at = new List<Vector3>();
                var move = new List<Vector3>();
                foreach (MeshBlend.Entry e in blend.Entries)
                {
                    if (e.Filter == null || e.From == null || e.To == null || !e.From.isReadable || !e.To.isReadable) continue;
                    // Vessels run past the bowel; the lining and the wall go with the gas, not with the organs.
                    string n = e.Filter.name;
                    if (Exclude.Contains(e.Filter) || n.Contains("artery") || n.Contains("vein") || n.Contains("peritoneum")) continue;
                    if (Only.Count > 0 && !Only.Contains(n)) continue;
                    Vector3[] f = e.From.vertices, t = e.To.vertices;
                    if (f.Length != t.Length) continue;
                    Matrix4x4 m = e.Filter.transform.localToWorldMatrix;
                    bool touches = false;
                    for (int k = 0; k < f.Length && !touches; k++) touches = Touches(m.MultiplyPoint3x4(f[k]));
                    if (!touches) continue;
                    touched.Add(e.Filter.name);
                    for (int k = 0; k < f.Length; k++)
                    {
                        Vector3 d = m.MultiplyVector(t[k] - f[k]);
                        // Every moved vertex; one in three of the still ones (they keep the shift local).
                        if (d.sqrMagnitude < 1e-12f && k % 3 != 0) continue;
                        at.Add(m.MultiplyPoint3x4(f[k]));
                        move.Add(d);
                    }
                }
                if (at.Count == 0) continue;
                var grid = new Dictionary<long, List<int>>();
                for (int k = 0; k < at.Count; k++)
                {
                    long key = Key(Mathf.FloorToInt(at[k].x * inv), Mathf.FloorToInt(at[k].y * inv), Mathf.FloorToInt(at[k].z * inv));
                    if (!grid.TryGetValue(key, out List<int> list)) grid[key] = list = new List<int>(8);
                    list.Add(k);
                }
                for (int p = 0; p < _particles; p++)
                {
                    Vector3 q = rest[p];
                    int cx = Mathf.FloorToInt(q.x * inv), cy = Mathf.FloorToInt(q.y * inv), cz = Mathf.FloorToInt(q.z * inv);
                    Vector3 sum = Vector3.zero;
                    float wsum = 0f;
                    for (int x = cx - 1; x <= cx + 1; x++)
                        for (int y = cy - 1; y <= cy + 1; y++)
                            for (int z = cz - 1; z <= cz + 1; z++)
                            {
                                if (!grid.TryGetValue(Key(x, y, z), out List<int> list)) continue;
                                foreach (int k in list)
                                {
                                    float d2 = (at[k] - q).sqrMagnitude;
                                    if (d2 > reach2) continue;
                                    float w = 1f / (d2 + 1e-6f);
                                    sum += move[k] * w;
                                    wsum += w;
                                }
                            }
                    if (wsum > 0f)
                    {
                        _field[p * _blends + b] = sum / wsum;
                        if ((sum / wsum).sqrMagnitude > 1e-8f) moved++;
                    }
                }
            }
            Debug.Log("[Surgeo] Blend follow: " + Body.name + ": " + moved + " particle shifts of " + _particles + " particles by " + _blends + " blends, " + Owners.Count + " holds follow, from the organs it touches: " + (touched.Count > 0 ? string.Join(", ", touched) : "none") + ".");
        }

        static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
    }
}
