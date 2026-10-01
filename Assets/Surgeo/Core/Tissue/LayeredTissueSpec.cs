using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Tissue
{
    /// <summary>One tissue layer of a <see cref="LayeredTissueModel"/>, from the surface inward.</summary>
    [Serializable]
    public sealed class TissueLayerSpec
    {
        /// <summary>Display name (Skin, Fat, Fascia, Muscle).</summary>
        public string Name = "Layer";
        /// <summary>Thickness in metres (simulation space).</summary>
        public float Thickness = 0.005f;
        /// <summary>Element layers through the thickness (at least 1).</summary>
        public int Divisions = 1;
        /// <summary>Material preset name (MaterialPresetData.ByName) for stiffness, density and damping.</summary>
        public string Preset = "GenericSoft";
        /// <summary>Tissue look used for the cut walls of this layer (TissueMaterialLibrary look name).</summary>
        public string Look = "Fat";
        /// <summary>
        /// Rest length scale of the in-plane (same level) edges inside this layer, 1 for none. Below 1 the layer is under
        /// tension against the pinned rim, so an incision gapes by itself. Naveed et al. 2018 (BaSSiS) used 0.9 on the
        /// epidermis springs of a prism skin model for the same effect.
        /// </summary>
        public float InPlanePrestretch = 1f;

        public TissueLayerSpec() { }

        public TissueLayerSpec(string name, float thickness, int divisions, string preset, string look, float prestretch = 1f)
        {
            Name = name; Thickness = thickness; Divisions = divisions; Preset = preset; Look = look; InPlanePrestretch = prestretch;
        }

        public TissueLayerSpec Clone() => (TissueLayerSpec)MemberwiseClone();
    }

    /// <summary>
    /// Everything a <see cref="LayeredTissueModel"/> needs besides the surface: the layers and the cutting knobs.
    /// The default layer thicknesses are illustrative values for a lower abdominal wall, not measurements; set them from
    /// the literature or patient data for real use.
    /// </summary>
    [Serializable]
    public sealed class LayeredTissueSpec
    {
        public List<TissueLayerSpec> Layers = new List<TissueLayerSpec>();
        /// <summary>Fix the columns on the open rim of the surface (the tissue continues beyond the patch).</summary>
        public bool PinRim = true;
        /// <summary>Fix the deepest level (the patch lies on deeper tissue).</summary>
        public bool PinBottom = true;
        /// <summary>Edges within RefineRadius of the blade path are split until they are no longer than this (metres).</summary>
        public float RefineEdgeLength = 0.002f;
        /// <summary>Distance from the blade path within which edges are refined (metres).</summary>
        public float RefineRadius = 0.002f;
        /// <summary>Most refinement rounds per cut (each round halves the long edges once).</summary>
        public int RefineRounds = 4;
        /// <summary>
        /// A crossing within SnapFraction x RefineEdgeLength of a column uses that column (moved onto the crossing); no new
        /// column is made closer than half of that to an existing one.
        /// </summary>
        public float SnapFraction = 0.4f;
        /// <summary>A new sweep that starts within this distance of an open incision tip continues that incision (metres).</summary>
        public float ContinueRadius = 0.0025f;
        /// <summary>Cut steps shorter than this are held back until the blade has moved further (metres).</summary>
        public float MinCutAdvance = 0.001f;
        /// <summary>
        /// A level is reached when the blade tip is no more than this fraction of the element layer above the level
        /// (0.35: the blade must pass two thirds of the way through an element layer to cut it).
        /// </summary>
        public float DepthTolerance = 0.35f;
        /// <summary>Largest cut depth in levels counted from the top; -1 means one level above the bottom.</summary>
        public int MaxCutLevel = -1;
        /// <summary>
        /// The wall of a hollow organ (bowel, appendix) instead of a patch on deeper tissue: the top surface is the outer
        /// surface (serosa) and the bottom level the inner one (mucosa). A blade may cut the wall through (MaxCutLevel is
        /// then ignored), one stroke may cut it in several places (front and back wall) and all the way round (a loop),
        /// and the depth is measured along each column in the swept blade quad, so a blade passing sideways through the
        /// flank of a tube cuts it too.
        /// </summary>
        public bool Shell;
        /// <summary>
        /// A patch (not Shell) that a deep enough blade cuts through, bottom level included, instead of stopping one level
        /// above the bottom: the whole abdominal wall over the peritoneal cavity. Use with PinBottom false.
        /// </summary>
        public bool AllowThroughCut;

        public int LevelCount
        {
            get
            {
                int n = 1;
                foreach (var l in Layers) n += Math.Max(1, l.Divisions);
                return n;
            }
        }

        public float TotalThickness
        {
            get
            {
                float t = 0f;
                foreach (var l in Layers) t += Math.Max(0f, l.Thickness);
                return t;
            }
        }

        /// <summary>
        /// Illustrative lower abdominal wall: skin 2.5 mm, fat 18 mm (2 element layers), fascia 1 mm, muscle 10 mm (1):
        /// 6 levels, sized for 60 frames per second on a desktop. fatDivisions and muscleDivisions refine it.
        /// </summary>
        public static LayeredTissueSpec AbdominalWall(int fatDivisions = 2, int muscleDivisions = 1)
        {
            var s = new LayeredTissueSpec();
            s.Layers.Add(new TissueLayerSpec("Skin", 0.0025f, 1, "Skin", "Dermis", 0.94f));
            s.Layers.Add(new TissueLayerSpec("Fat", 0.018f, Math.Max(1, fatDivisions), "Fat", "Fat"));
            s.Layers.Add(new TissueLayerSpec("Fascia", 0.001f, 1, "Tendon", "Fascia"));
            s.Layers.Add(new TissueLayerSpec("Muscle", 0.010f, Math.Max(1, muscleDivisions), "Muscle", "Muscle"));
            return s;
        }

        /// <summary>
        /// Wall of the appendix or small bowel for a hollow organ (Shell), 2.2 mm in all: the mean wall thickness of
        /// the normal appendix on CT, 2.22 +/- 0.56 mm (Willekens et al., 2014, doi 10.1371/journal.pone.0096476); the
        /// normal small bowel wall is up to about 2 mm on ultrasound. Three element layers: serosa with the
        /// longitudinal muscle 0.55 mm, circular muscle 0.77 mm, submucosa with mucosa 0.88 mm. The split between the
        /// layers and the material presets (Muscle, GenericSoft) are not measured (no per layer thickness or wall
        /// stiffness was found). Rim columns (the open ends of a segment) are pinned; nothing else is.
        /// </summary>
        public static LayeredTissueSpec BowelWall()
        {
            var s = new LayeredTissueSpec
            {
                Shell = true,
                PinRim = true,
                PinBottom = false,
                RefineEdgeLength = 0.0015f,
                RefineRadius = 0.0015f,
                ContinueRadius = 0.002f,
                MinCutAdvance = 0.0008f
            };
            s.Layers.Add(new TissueLayerSpec("Serosa and longitudinal muscle", 0.00055f, 1, "Muscle", "Bowel"));
            s.Layers.Add(new TissueLayerSpec("Circular muscle", 0.00077f, 1, "Muscle", "Muscle"));
            s.Layers.Add(new TissueLayerSpec("Submucosa and mucosa", 0.00088f, 1, "GenericSoft", "Mucosa"));
            return s;
        }

        public MaterialPresetData[] BuildMaterials()
        {
            var m = new MaterialPresetData[Layers.Count];
            for (int i = 0; i < m.Length; i++) m[i] = MaterialPresetData.ByName(Layers[i].Preset);
            return m;
        }
    }
}
