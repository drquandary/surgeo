using System;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Blood on an instrument, for drawing. Each part (a renderer with a Surgeo/TissueHDRP material) gets blood from its
    /// tip back to the farthest point of it that has come within <see cref="Reach"/> of bloody tissue
    /// (<see cref="TissueBleeding.AmountNear"/>): a scalpel blade as deep as it went into a bleeding wound, a retractor
    /// blade as far as it sits in the wound, forceps jaws where they held bloody tissue. The blood thickens while the
    /// part touches blood (up to <see cref="MaxAmount"/>) and stays (nothing wipes it). The shader draws it as a band of
    /// the part beyond a plane across Axis (SurgeoBlood.hlsl: _SurgeoBloodAxis, _SurgeoBloodFeather, _SurgeoBloodAmount),
    /// with a ragged front.
    /// </summary>
    [DefaultExecutionOrder(110)] // after TissueBleeding stepped the blood
    public sealed class InstrumentBlood : MonoBehaviour
    {
        [Serializable]
        public sealed class Part
        {
            public Renderer Renderer;
            [Tooltip("Object space direction from the part's back to its tip (the blood starts at the tip).")]
            public Vector3 Axis = Vector3.forward;
            [Tooltip("Object space length of the part along Axis, centred on the origin (a Unity cube or cylinder: 1 and 2).")]
            public float Length = 1f;
            [Tooltip("Object space half width across the part, sampled at -1, 0 and +1 of it (zero: the centre line only).")]
            public Vector3 Across = Vector3.zero;
            [NonSerialized] public float Covered;  // metres from the tip
            [NonSerialized] public float Amount;
            [NonSerialized] public Material Material;
            [NonSerialized] public float SentCovered = -1f, SentAmount = -1f;
        }

        public Part[] Parts = Array.Empty<Part>();
        [Tooltip("How close (m) a point of a part must come to bloody tissue to pick up blood.")]
        public float Reach = 0.003f;
        [Tooltip("Blood amount (shader units, about mm of film) on a part that has touched blood long enough.")]
        public float MaxAmount = 0.3f;
        [Tooltip("Amount per second a touching part picks up.")]
        public float PickupRate = 0.8f;
        [Tooltip("Points sampled along each part.")]
        public int Samples = 12;
        [Tooltip("Width (m) of the fade at the blood front.")]
        public float Feather = 0.0025f;

        private static readonly int AxisId = Shader.PropertyToID("_SurgeoBloodAxis");
        private static readonly int FeatherId = Shader.PropertyToID("_SurgeoBloodFeather");
        private static readonly int AmountId = Shader.PropertyToID("_SurgeoBloodAmount");

        private void Start()
        {
            // -surgeo-instrument-blood-set Name=value,... sets public fields of every InstrumentBlood (checks of the look).
            SurgeoCommandLine.SetFields(this, SurgeoCommandLine.RawValue("-surgeo-instrument-blood-set"), "instrument blood '" + name + "'");
            foreach (Part p in Parts)
            {
                if (p?.Renderer == null) continue;
                Material shared = p.Renderer.sharedMaterial;
                if (shared == null || !shared.HasProperty(AmountId)) continue;
                p.Material = p.Renderer.material; // this part's own copy
                p.Material.SetFloat(AmountId, 0f);
                p.Covered = 0f; p.Amount = 0f;
            }
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                float dt = Time.deltaTime;
                foreach (Part p in Parts)
                {
                    if (p?.Renderer == null || p.Material == null) continue;
                    Transform t = p.Renderer.transform;
                    Vector3 axis = p.Axis.sqrMagnitude > 1e-12f ? p.Axis.normalized : Vector3.forward;
                    float metresPerUnit = t.TransformVector(axis).magnitude;
                    float lengthM = p.Length * metresPerUnit;
                    int samples = Math.Max(2, Samples);
                    float touch = 0f;
                    for (int k = 0; k < samples; k++)
                    {
                        float fromTip = (k + 0.5f) / samples * p.Length; // object units
                        Vector3 centre = axis * (0.5f * p.Length - fromTip);
                        for (int side = -1; side <= 1; side++)
                        {
                            if (side != 0 && p.Across.sqrMagnitude < 1e-12f) continue;
                            Vector3 world = t.TransformPoint(centre + p.Across * side);
                            float a = 0f;
                            foreach (TissueBleeding b in TissueBleeding.All) a = Mathf.Max(a, b.AmountNear(world, Reach));
                            if (a <= 0f) continue;
                            p.Covered = Mathf.Max(p.Covered, Mathf.Min(lengthM, (fromTip + 0.5f * p.Length / samples) * metresPerUnit));
                            touch = Mathf.Max(touch, a);
                        }
                    }
                    if (touch > 0f) p.Amount = Mathf.Min(MaxAmount, p.Amount + PickupRate * dt * Mathf.Min(1f, touch / 0.3f));
                    if (Mathf.Abs(p.Covered - p.SentCovered) < 1e-5f && Mathf.Abs(p.Amount - p.SentAmount) < 1e-4f) continue;
                    // Blood where dot(position, axis) > half length - covered (object units).
                    float coveredUnits = metresPerUnit > 1e-9f ? p.Covered / metresPerUnit : 0f;
                    p.Material.SetVector(AxisId, new Vector4(axis.x, axis.y, axis.z, 0.5f * p.Length - coveredUnits));
                    p.Material.SetFloat(FeatherId, metresPerUnit > 1e-9f ? Feather / metresPerUnit : 0.05f);
                    p.Material.SetFloat(AmountId, p.Covered > 0f ? p.Amount : 0f);
                    p.SentCovered = p.Covered; p.SentAmount = p.Amount;
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script InstrumentBlood LateUpdate", fcStart); }
        }

        /// <summary>One line for the log: blood length and amount per part.</summary>
        public string Summary()
        {
            var sb = new System.Text.StringBuilder("'" + name + "' blood:");
            foreach (Part p in Parts)
                if (p?.Renderer != null) sb.Append(' ').Append(p.Renderer.name).Append(' ').Append((p.Covered * 1000f).ToString("0")).Append(" mm ").Append(p.Amount.ToString("0.00")).Append(';');
            return sb.ToString();
        }

        private void OnDestroy()
        {
            foreach (Part p in Parts)
                if (p?.Material != null) { Destroy(p.Material); p.Material = null; }
        }
    }
}
