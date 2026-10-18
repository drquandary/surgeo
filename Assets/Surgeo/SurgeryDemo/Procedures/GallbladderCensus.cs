using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Diagnostic (-surgeo-gb-census): the gall bladder's damage and stretch, once a second and at every step, as the soft
    /// body step leaves it ("Gall bladder census only, step ...", after the step and the strain limit) and as drawn ("Gall
    /// bladder census drawn, step ...", after the late rules). Inverted volume elements (split by the stiffest hold on their
    /// corners), the longest edge extension with the holds of its two particles, and the edges over the strain limit.
    /// </summary>
    [DefaultExecutionOrder(1003)]
    public sealed class GallbladderCensus : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        public System.Func<SoftBodyObject> Body;
        [Tooltip("Edges stretched past this strain are counted.")]
        public float StrainLimit = 0.1f;
        float _next, _nextDrawn;
        int _phase = -1, _drawnPhase = -1;

        public static GallbladderCensus Attach(LapSurgeonBase surgeon, System.Func<SoftBodyObject> body)
        {
            var c = surgeon.gameObject.AddComponent<GallbladderCensus>();
            c.Surgeon = surgeon;
            c.Body = body;
            Debug.Log("[Surgeo] Gall bladder census: on (-surgeo-gb-census).");
            return c;
        }

        void FixedUpdate() { if (!SoftBodyManager.Overlap) OnSoftBodyStep(); }
        void OnEnable() { if (SoftBodyManager.Overlap) SoftBodyManager.AddAfterStep(1003, OnSoftBodyStep); }
        void OnDisable() => SoftBodyManager.RemoveAfterStep(OnSoftBodyStep);
        /// <summary>After the soft bodies' step: in FixedUpdate, or after the overlapped step's finish (SoftBodyManager.Overlap).</summary>
        void OnSoftBodyStep()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                SoftBodyObject gb = Surgeon != null && Body != null ? Body() : null;
                if (gb == null || gb.State == null) return;
                if (Surgeon.PhaseIndex == _phase && Time.time < _next) return;
                _phase = Surgeon.PhaseIndex; _next = Time.time + 1f;
                // The step as the surgeon's lines number it (PhaseIndex + 1; before 2026-10-17 the census wrote PhaseIndex, one less).
                Debug.Log("[Surgeo] Gall bladder census only, step " + (Surgeon.PhaseIndex + 1) + " at " + Time.time.ToString("0.0") + " s, " + Census(gb.State, StrainLimit, Where(gb)) + ".");
            }
            finally { Surgeo.Runtime.FrameCost.End("Script GallbladderCensus FixedUpdate", fcStart); }
        }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                SoftBodyObject gb = Surgeon != null && Body != null ? Body() : null;
                if (gb == null || gb.State == null) return;
                if (Surgeon.PhaseIndex == _drawnPhase && Time.time < _nextDrawn) return;
                _drawnPhase = Surgeon.PhaseIndex; _nextDrawn = Time.time + 1f;
                Debug.Log("[Surgeo] Gall bladder census drawn, step " + (Surgeon.PhaseIndex + 1) + " at " + Time.time.ToString("0.0") + " s, " + Census(gb.State, StrainLimit, Where(gb)) + ".");
            }
            finally { Surgeo.Runtime.FrameCost.End("Script GallbladderCensus LateUpdate", fcStart); }
        }

        /// <summary>A particle's place in the static fields (organs, lining; mm, negative inside or behind), for the longest edge's ends.</summary>
        System.Func<Vec3, string> Where(SoftBodyObject gb)
        {
            if (Surgeon == null) return null;
            Matrix4x4 toWorld = gb.SimToWorld;
            return p =>
            {
                var (o, l) = Surgeon.FieldAt(toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(p)));
                return " [organs " + (float.IsNaN(o) ? "none" : (o * 1000f).ToString("0.0")) + ", lining " + (float.IsNaN(l) ? "none" : (l * 1000f).ToString("0.0")) + "]";
            };
        }

        public static string Census(SoftBodyState s, float limit, System.Func<Vec3, string> where = null)
        {
            int restFlat = 0, inverted = 0, flat = 0, invertedBig = 0;
            // Each inverted element by the stiffest hold on its corners: a grasp (1e-6 m/N or stiffer), a bed (1e-4 or
            // stiffer), the rest support only, nothing.
            var stiff = new float[s.ParticleCount];
            for (int i = 0; i < stiff.Length; i++) stiff[i] = float.MaxValue;
            for (int i = 0; i < s.Attachments.Count; i++) { var a = s.Attachments.Items[i]; if (a.Mode == AttachmentMode.Point && a.Particle >= 0 && a.Particle < stiff.Length && a.Compliance < stiff[a.Particle]) stiff[a.Particle] = a.Compliance; }
            int byGrasp = 0, byBed = 0, bySupport = 0, byNone = 0;
            var vols = new List<float>(s.Volume.Count);
            for (int i = 0; i < s.Volume.Count; i++) vols.Add(Mathf.Abs(s.Volume.Items[i].RestVolume));
            vols.Sort();
            float median = vols.Count > 0 ? vols[vols.Count / 2] : 0f;
            for (int i = 0; i < s.Volume.Count; i++)
            {
                var c = s.Volume.Items[i];
                float sixV = Vec3.Dot(s.Positions[c.B] - s.Positions[c.A], Vec3.Cross(s.Positions[c.C] - s.Positions[c.A], s.Positions[c.D] - s.Positions[c.A]));
                if (c.RestVolume == 0f) restFlat++;
                else if (sixV == 0f) flat++;
                else if ((sixV > 0f) != (c.RestVolume > 0f))
                {
                    inverted++; if (Mathf.Abs(c.RestVolume) >= 0.1f * median) invertedBig++;
                    float st = Mathf.Min(Mathf.Min(stiff[c.A], stiff[c.B]), Mathf.Min(stiff[c.C], stiff[c.D]));
                    if (st <= 1e-6f) byGrasp++; else if (st <= 1e-4f) byBed++; else if (st < float.MaxValue) bySupport++; else byNone++;
                }
            }
            int over = 0, visible = 0, la = -1, lb = -1; float most = 0f, longest = 0f, shortestRest = float.MaxValue, lr = 0f;
            for (int i = 0; i < s.Distance.Count; i++)
            {
                var c = s.Distance.Items[i];
                if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength) continue;
                float len = Vec3.Distance(s.Positions[c.A], s.Positions[c.B]);
                float e = len / c.RestLength - 1f;
                shortestRest = Mathf.Min(shortestRest, c.RestLength);
                if (e > most) most = e;
                if (e > limit) { over++; if (len - c.RestLength > 0.0005f) visible++; }
                if (len - c.RestLength > longest) { longest = len - c.RestLength; la = c.A; lb = c.B; lr = c.RestLength; }
            }
            string Held(int q)
            {
                if (q < 0) return "";
                var sb = new System.Text.StringBuilder();
                sb.Append(q).Append(s.InvMass[q] <= 0f ? " fixed" : "");
                for (int i = 0; i < s.Attachments.Count; i++) { var a = s.Attachments.Items[i]; if (a.Particle == q) sb.Append(" o").Append(a.Owner).Append(':').Append(a.Compliance.ToString("0e0")).Append(" target ").Append((Vec3.Distance(a.Target, s.Positions[q]) * 1000f).ToString("0.0")).Append(" mm off"); }
                if (s.RestPositions != null && q < s.RestPositions.Length) sb.Append(" (").Append((Vec3.Distance(s.RestPositions[q], s.Positions[q]) * 1000f).ToString("0.0")).Append(" mm from rest)");
                if (where != null) sb.Append(where(s.Positions[q]));
                return sb.ToString();
            }
            return "volume elements " + s.Volume.Count + " (flat at rest " + restFlat + ", flat now " + flat + ", inverted now " + inverted + ", of them not slivers (rest volume at least 10 % of the median) " + invertedBig
                + ", by the stiffest hold on a corner: grasp " + byGrasp + ", bed " + byBed + ", support only " + bySupport + ", none " + byNone
                + "); stretch edges " + s.Distance.Count + " (shortest rest " + (shortestRest * 1000f).ToString("0.000") + " mm), most stretched " + (most * 100f).ToString("0.0") + " %, longest extension " + (longest * 1000f).ToString("0.00")
                + " mm (edge " + Held(la) + " to " + Held(lb) + ", rest " + (lr * 1000f).ToString("0.00") + " mm), over the limit " + over + ", of them extended more than 0.5 mm " + visible;
        }

    }
}
