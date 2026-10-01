using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Physical material description. The same geometry behaves differently depending only on these numbers.
    ///
    /// Stiffness is physical: <see cref="YoungsModulus"/> (Pa) and a Poisson ratio. The runtime turns them into a
    /// compliance per constraint from that constraint's own rest length or rest volume (see
    /// SoftBodyState.ComplianceForDistance), so a preset gives the same material response at any mesh resolution and
    /// object size. The 0..1 sliders remain for the inspector: StretchStiffness maps to the modulus on a log scale
    /// (100 Pa at 0, 1 GPa at 1) when YoungsModulus is 0, VolumeStiffness maps to the Poisson ratio (0.3 at 0, 0.495
    /// at 1) when PoissonRatio is negative, and BendingStiffness multiplies the plate bending rigidity (0.1x at 0,
    /// 1x at 0.5, 10x at 1).
    /// </summary>
    [Serializable]
    public class MaterialPresetData
    {
        public string Name = "GenericSoft";
        /// <summary>Young's modulus in pascals. 0 means: derive it from StretchStiffness.</summary>
        public float YoungsModulus = 0f;
        /// <summary>Poisson ratio (0 .. 0.499). Negative means: derive it from VolumeStiffness.</summary>
        public float PoissonRatio = -1f;
        /// <summary>kg per cubic metre (volume mode) or kg per square metre times thickness (surface mode).</summary>
        public float Density = 1000f;
        /// <summary>Global compliance multiplier applied to every constraint. 1 = as preset. Larger = softer.</summary>
        public float Compliance = 1f;
        /// <summary>Resistance to stretching along surface edges and lattice edges. 0..1.</summary>
        public float StretchStiffness = 0.9f;
        /// <summary>Resistance to bending. 0..1.</summary>
        public float BendingStiffness = 0.3f;
        /// <summary>Resistance to volume change (volume mode) or pressure loss (closed surface). 0..1.</summary>
        public float VolumeStiffness = 0.8f;
        /// <summary>Velocity damping per second applied to all motion (like air drag). Keep it small.</summary>
        public float Damping = 0.05f;
        /// <summary>
        /// Damping per second of deformation only (motion relative to the rigid motion of each piece). Tissue is strongly
        /// viscous, so jiggle should die out within a fraction of a second. Falling and rolling are not slowed.
        /// Preset values are engineering choices, not measured.
        /// </summary>
        public float DeformationDamping = 4f;
        /// <summary>Coulomb friction coefficient against colliders and hands.</summary>
        public float Friction = 0.6f;
        /// <summary>Strain (stretch ratio - 1) above which a structural constraint tears. 0 disables tearing.</summary>
        public float TearThreshold = 0f;
        /// <summary>How hard the blade must push (relative units, 0..1). Cut happens when contact pressure exceeds this.</summary>
        public float CutResistance = 0.3f;
        /// <summary>Surface thickness in metres (collision offset and mass for surface mode).</summary>
        public float Thickness = 0.005f;
        /// <summary>
        /// Reserved. The solver has no plasticity model yet, so this value has no effect. It is kept so saved
        /// materials still load.
        /// </summary>
        public float RecoveryRate = 0f;
        /// <summary>
        /// Shape matching clusters (volume bodies only). Below 0 (default): physically based, the clusters take part
        /// of the shear stiffness from the modulus (see SoftBodyState.ApplyMaterialCompliance). 0 disables them.
        /// 0..1: a fixed fraction of the way to the goal shape per substep (tuning only; not tied to the modulus).
        /// </summary>
        public float ShapeMatchingStiffness = -1f;

        public MaterialPresetData Clone() => (MaterialPresetData)MemberwiseClone();

        /// <summary>
        /// Maps a 0..1 stiffness to an XPBD compliance (inverse stiffness, m/N). Uses an exponential
        /// curve so the useful range is spread evenly over the slider. Stiffness 1 gives 0 (rigid).
        /// </summary>
        public static float StiffnessToCompliance(float stiffness, float scale = 1f)
        {
            float s = MathUtil.Saturate(stiffness);
            if (s >= 0.9999f) return 0f;
            // 1e-2 at s=0, ~1e-8 at s=0.99.
            float exponent = -2f - 6f * s;
            return MathF.Pow(10f, exponent) * scale;
        }

        // Legacy slider based values. The generators still write them into the asset, but SoftBodyState replaces
        // every constraint's compliance with the physically based value when the state is created.
        public float StretchCompliance => StiffnessToCompliance(StretchStiffness) * Compliance;
        public float BendingCompliance => StiffnessToCompliance(BendingStiffness) * Compliance * 10f;
        public float VolumeCompliance => StiffnessToCompliance(VolumeStiffness) * Compliance;
        public float ShearCompliance => StiffnessToCompliance(StretchStiffness * 0.8f) * Compliance;

        // ------------------------------------------------------------------ physical moduli

        public const float MinModulus = 1f;          // Pa
        public const float MaxModulus = 1e11f;       // Pa

        /// <summary>Modulus (Pa) for a 0..1 slider value: 10^(2 + 7 s), so 0 is 100 Pa (jelly) and 1 is 1 GPa (tendon).</summary>
        public static float ModulusFromSlider(float s) => MathF.Pow(10f, 2f + 7f * MathUtil.Saturate(s));
        /// <summary>Inverse of <see cref="ModulusFromSlider"/>.</summary>
        public static float SliderFromModulus(float e) => MathUtil.Saturate((MathF.Log10(MathF.Max(e, MinModulus)) - 2f) / 7f);

        public float EffectiveYoungsModulus => YoungsModulus > 0f ? MathUtil.Clamp(YoungsModulus, MinModulus, MaxModulus) : ModulusFromSlider(StretchStiffness);
        public float EffectivePoissonRatio => PoissonRatio >= 0f ? MathUtil.Clamp(PoissonRatio, 0f, 0.499f) : 0.3f + 0.195f * MathUtil.Saturate(VolumeStiffness);
        /// <summary>Bulk modulus K = E / (3 (1 - 2 nu)).</summary>
        public float BulkModulus => EffectiveYoungsModulus / (3f * MathF.Max(1e-3f, 1f - 2f * EffectivePoissonRatio));
        /// <summary>Shear modulus G = E / (2 (1 + nu)).</summary>
        public float ShearModulus => EffectiveYoungsModulus / (2f * (1f + EffectivePoissonRatio));
        /// <summary>Multiplier on the plate bending rigidity from the BendingStiffness slider: 10^(2 (s - 0.5)).</summary>
        public float BendingScale => MathF.Pow(10f, 2f * (MathUtil.Saturate(BendingStiffness) - 0.5f));
        /// <summary>Plate bending rigidity D = E t^3 / (12 (1 - nu^2)) times <see cref="BendingScale"/> (N m).</summary>
        public float BendingRigidity
        {
            get
            {
                float t = MathF.Max(Thickness, 1e-5f);
                float nu = EffectivePoissonRatio;
                return EffectiveYoungsModulus * t * t * t / (12f * (1f - nu * nu)) * BendingScale;
            }
        }

        /// <summary>Sets the modulus and moves the StretchStiffness slider to match, so the inspector shows the same value.</summary>
        public MaterialPresetData WithModulus(float youngsModulus, float poissonRatio)
        {
            YoungsModulus = youngsModulus;
            PoissonRatio = poissonRatio;
            StretchStiffness = SliderFromModulus(youngsModulus);
            VolumeStiffness = MathUtil.Saturate((poissonRatio - 0.3f) / 0.195f);
            return this;
        }

        // ------------------------------------------------------------------ presets

        // Moduli. Tissue values are small strain measurements from the literature (see Docs/MaterialPresets.md):
        //   liver 4.8 kPa median in healthy children by transient elastography; brain 1.39 kPa (grey) and 1.90 kPa
        //   (white) by indentation; breast fat 3.25 kPa; relaxed skeletal muscle about 3.7 kPa shear across fibres and
        //   16.8 kPa shear along fibres by MR elastography (E is about 3 G, so 11 to 50 kPa); skin 0.42 to 0.85 MPa by
        //   torsion (other methods range from kPa to 20 MPa); articular cartilage 0.45 to 0.80 MPa; tendon 0.5 to 1.5 GPa;
        //   rubber 0.01 to 0.1 GPa at small strain. Foam, cloth, rope and GenericSoft are engineering defaults.
        //   Soft tissues are nearly incompressible (Poisson ratio 0.45 to 0.49).
        public static MaterialPresetData Skin() => new MaterialPresetData { Name = "Skin", DeformationDamping = 4f, Density = 1100f, BendingStiffness = 0.25f, Damping = 0.08f, Friction = 0.7f, TearThreshold = 0.9f, CutResistance = 0.25f, Thickness = 0.004f }.WithModulus(5e5f, 0.45f);
        public static MaterialPresetData Muscle() => new MaterialPresetData { Name = "Muscle", DeformationDamping = 5f, Density = 1060f, BendingStiffness = 0.4f, Damping = 0.1f, Friction = 0.5f, TearThreshold = 1.2f, CutResistance = 0.35f, Thickness = 0.01f }.WithModulus(2.5e4f, 0.47f);
        public static MaterialPresetData Fat() => new MaterialPresetData { Name = "Fat", DeformationDamping = 6f, Density = 920f, BendingStiffness = 0.15f, Damping = 0.15f, Friction = 0.4f, TearThreshold = 0.8f, CutResistance = 0.15f, Thickness = 0.01f }.WithModulus(3.25e3f, 0.47f);
        public static MaterialPresetData Liver() => new MaterialPresetData { Name = "Liver", DeformationDamping = 5f, Density = 1050f, BendingStiffness = 0.3f, Damping = 0.12f, Friction = 0.45f, TearThreshold = 0.6f, CutResistance = 0.2f, Thickness = 0.01f }.WithModulus(4.8e3f, 0.48f);
        // Kidney: MR elastography of the renal parenchyma in 10 healthy adults, shear modulus 4.9 +/- 0.5 kPa at 45 Hz
        //   (9.4 kPa at 76 Hz) (Rouviere et al., 2011, doi 10.1002/jmri.22670); E = 3 G for nearly incompressible tissue.
        //   Density and the other fields as for Liver (not measured for kidney here).
        public static MaterialPresetData Kidney() => new MaterialPresetData { Name = "Kidney", DeformationDamping = 5f, Density = 1050f, BendingStiffness = 0.3f, Damping = 0.12f, Friction = 0.45f, TearThreshold = 0.6f, CutResistance = 0.2f, Thickness = 0.01f }.WithModulus(1.47e4f, 0.48f);
        public static MaterialPresetData Brain() => new MaterialPresetData { Name = "Brain", DeformationDamping = 8f, Density = 1040f, BendingStiffness = 0.1f, Damping = 0.2f, Friction = 0.3f, TearThreshold = 0.4f, CutResistance = 0.1f, Thickness = 0.01f }.WithModulus(1.6e3f, 0.48f);
        public static MaterialPresetData Tendon() => new MaterialPresetData { Name = "Tendon", DeformationDamping = 3f, Density = 1100f, BendingStiffness = 0.5f, Damping = 0.05f, Friction = 0.5f, TearThreshold = 2f, CutResistance = 0.6f, Thickness = 0.004f }.WithModulus(1e9f, 0.45f);
        public static MaterialPresetData Cartilage() => new MaterialPresetData { Name = "Cartilage", DeformationDamping = 3f, Density = 1100f, BendingStiffness = 0.8f, Damping = 0.05f, Friction = 0.3f, TearThreshold = 0f, CutResistance = 0.7f, Thickness = 0.005f }.WithModulus(6e5f, 0.45f);
        public static MaterialPresetData GenericSoft() => new MaterialPresetData { Name = "GenericSoft" }.WithModulus(1e4f, 0.45f);
        public static MaterialPresetData Rubber() => new MaterialPresetData { Name = "Rubber", DeformationDamping = 1f, Density = 1100f, BendingStiffness = 0.5f, Damping = 0.03f, Friction = 0.9f, TearThreshold = 0f, CutResistance = 0.5f, Thickness = 0.005f }.WithModulus(1e7f, 0.49f);
        public static MaterialPresetData Foam() => new MaterialPresetData { Name = "Foam", DeformationDamping = 8f, Density = 80f, BendingStiffness = 0.3f, Damping = 0.25f, Friction = 0.8f, TearThreshold = 1.5f, CutResistance = 0.1f, Thickness = 0.02f }.WithModulus(5e4f, 0.3f);
        public static MaterialPresetData Cloth() => new MaterialPresetData { Name = "Cloth", DeformationDamping = 2f, Density = 300f, BendingStiffness = 0.05f, Damping = 0.02f, Friction = 0.7f, TearThreshold = 1.5f, CutResistance = 0.2f, Thickness = 0.002f }.WithModulus(1e7f, 0.3f);
        public static MaterialPresetData Rope() => new MaterialPresetData { Name = "Rope", DeformationDamping = 2f, Density = 900f, BendingStiffness = 0.1f, Damping = 0.05f, Friction = 0.8f, TearThreshold = 3f, CutResistance = 0.4f, Thickness = 0.01f }.WithModulus(1e9f, 0.3f);

        public static readonly string[] PresetNames = { "Skin", "Muscle", "Fat", "Liver", "Kidney", "Brain", "Tendon", "Cartilage", "GenericSoft", "Rubber", "Foam", "Cloth", "Rope" };

        public static MaterialPresetData ByName(string name)
        {
            switch (name)
            {
                case "Skin": return Skin();
                case "Muscle": return Muscle();
                case "Fat": return Fat();
                case "Liver": return Liver();
                case "Kidney": return Kidney();
                case "Brain": return Brain();
                case "Tendon": return Tendon();
                case "Cartilage": return Cartilage();
                case "Rubber": return Rubber();
                case "Foam": return Foam();
                case "Cloth": return Cloth();
                case "Rope": return Rope();
                default: return GenericSoft();
            }
        }

        public static IEnumerable<MaterialPresetData> AllPresets()
        {
            foreach (var n in PresetNames) yield return ByName(n);
        }
    }
}
