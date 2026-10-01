using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Surgeo.Editor.BodyParts3D
{
    public enum BodySide { Midline, Left, Right }

    /// <summary>
    /// Gives each BodyParts3D part a tissue look (a Surgeo/Tissue material, see TissueMaterialLibrary.LookNames), a body
    /// side and a physics preset, from its English name and the names of all the FMA concepts that include it (its IS-A
    /// ancestors, from isa_element_parts.txt). Rules are tried in order and the first match wins; every result records
    /// the rule that matched so the choice can be reviewed in the catalog report. Plain C# (no UnityEngine), so the
    /// rules can be tested outside Unity. The rules are a practical mapping for rendering and simulation presets, not
    /// an anatomical ontology.
    /// </summary>
    public static class BodyParts3DClassifier
    {
        sealed class Rule
        {
            public string Look, Id;
            public string[] NameAny, AncestorAny, NameWords;
            public Func<string, bool> Extra;
        }

        static Rule R(string look, string id, string[] name = null, string[] ancestor = null, string[] words = null, Func<string, bool> extra = null)
            => new Rule { Look = look, Id = id, NameAny = name, AncestorAny = ancestor, NameWords = words, Extra = extra };

        // Order matters: earlier rules win. Comments give the reason where a later rule would otherwise catch a part.
        static readonly Rule[] Rules =
        {
            R("Hair", "hair", name: new[] { "hair", "eyebrow", "eyelash" }),
            R("Skin", "skin", name: new[] { "external ear" }, extra: n => n == "skin"),
            // Blood filled heart chambers before the heart wall rule.
            R("Blood", "heart cavity", extra: n => n.StartsWith("cavity of") && (n.Contains("atrium") || n.Contains("ventricle"))),
            // Fluid spaces (cerebrospinal fluid, aqueous humour). "region of ventricular system" does not match the choroid plexus.
            R("Fluid", "fluid space", name: new[] { "lateral ventricle", "third ventricle", "fourth ventricle", "cerebral aqueduct", "central canal",
                "interventricular foramen", "anterior chamber", "lacrimal lake", "interpeduncular fossa" }, ancestor: new[] { "region of ventricular system" }),
            R("Artery", "artery", name: new[] { "artery", "arteries", "aorta", "arterial" }, ancestor: new[] { "artery", "arteries", "arterial" }),
            // Liver segments are "hepatovenous" segments: before the vein rule, whose ancestor words contain "venous".
            R("Liver", "liver segment", name: new[] { "hepatovenous" }, ancestor: new[] { "hepatovenous" }),
            R("Vein", "vein", name: new[] { "vein", "vena", "coronary sinus" },
                ancestor: new[] { "vein", "venous tree", "venous trunk", "venous arch", "venous plexus", "venous anastomosis", "venous sinus", "vena cava" }),
            R("Heart", "heart wall", name: new[] { "papillary muscle", "wall of left atrium", "wall of right atrium", "wall of ventricle" },
                ancestor: new[] { "wall of heart", "wall of cardiac chamber", "papillary muscle", "myocardium" }),
            // Heart valves are fibrous tissue.
            R("Tendon", "heart valve", name: new[] { "cusp", "leaflet", "valve" }),
            R("Nerve", "nerve", name: new[] { "nerve", "ganglion", "optic chiasm" }, ancestor: new[] { "nerve", "neural tree", "ganglion" }),
            R("Gland", "brain gland", name: new[] { "pituitary", "pineal" }),
            // Dura mater (tentorium cerebelli) before the brain rule.
            R("Tendon", "dura", name: new[] { "tentorium", "dura mater" }, ancestor: new[] { "dura mater" }),
            R("Brain", "brain", name: new[] { "gyrus", "colliculus", "commissure", "corpus callosum", "pons", "medulla oblongata", "midbrain",
                "hypothalamus", "habenula", "amygdala", "hippocampus", "putamen", "globus pallidus", "caudate nucleus", "internal capsule",
                "fornix", "stria", "mammillary", "tuber cinereum", "lamina terminalis", "septum of telencephalon", "geniculate", "insula",
                "lobule", "peduncle", "brachium of", "choroid plexus", "occipital lobe", "cerebellum", "thalamus", "spinal cord" },
                ancestor: new[] { "neuraxis", "segment of brain", "telencephalon", "forebrain", "diencephalon", "cerebellum", "thalamus", "spinal cord" }),
            R("Muscle", "muscle", name: new[] { "muscle", "diaphragm", "trapezius", "interossei", "lumbricals", "levatores", "intertransversarii",
                "interspinales", "sphincter" }, ancestor: new[] { "muscle", "musculature" }),
            R("Tooth", "tooth", name: new[] { "tooth", "incisor", "canine", "premolar", "molar" }, ancestor: new[] { "tooth" }),
            // Cartilage before bone: costal cartilages sit in rib concepts.
            R("Cartilage", "cartilage", name: new[] { "cartilage", "disk", "tarsal plate", "epiglottis", "meniscus" },
                ancestor: new[] { "cartilage", "intervertebral disk", "articular disk", "meniscus" }),
            R("Bone", "bone", name: new[] { "manubrium", "sternum", "xiphoid", "vertebra", "phalanx", "bone", "skull", "mandible", "maxilla", "sacrum", "coccyx" },
                ancestor: new[] { "bone" }, words: new[] { "rib", "ribs" }),
            R("Airway", "airway", name: new[] { "trachea", "bronch" }, ancestor: new[] { "tracheobronchial", "bronchial tree", "bronchus" }),
            R("Bile", "bile", name: new[] { "biliary", "bile", "hepatic duct", "cystic duct", "gallbladder", "duct of caudate lobe" }),
            R("Liver", "liver", name: new[] { "liver", "hepatovenous" }, ancestor: new[] { "liver", "hepatovenous", "hepatic segment" }),
            R("Kidney", "kidney", name: new[] { "kidney" }, ancestor: new[] { "kidney" }),
            R("Spleen", "spleen", name: new[] { "spleen" }, ancestor: new[] { "spleen" }),
            R("Gland", "gland", name: new[] { "gland", "pancrea", "thymus", "prostate", "testis", "epididym", "seminal vesicle", "thyroid gland", "ovary" }),
            // Fat before bowel: "mesocolon" and "mesoappendix" contain bowel words.
            R("Fat", "fat", name: new[] { "mesentery", "mesocolon", "mesoappendix", "omentum", "fat", "adipose" }),
            R("Bowel", "bowel", name: new[] { "stomach", "esophagus", "oesophagus", "duodenum", "jejunum", "ileum", "colon", "appendix", "rectum",
                "ileocecal", "cecum", "caecum" }),
            R("Tendon", "fibrous", name: new[] { "ligament", "tendon", "tendinous", "membrane", "retinaculum", "raphe", "tract", "linea alba",
                "trochlea", "conus elasticus", "aponeurosis", "fascia" }, ancestor: new[] { "ligament", "tendon", "fascia", "membrane" }),
            R("Eye", "eye", name: new[] { "sclera", "cornea", "lens", "vitreous", "iris", "choroid", "retina", "corona ciliaris", "eyeball", "ciliary body" }),
            R("Mucosa", "mucosa", name: new[] { "tongue", "lip", "gingiva", "bladder", "ureter", "urethra", "deferent duct", "penis", "glans",
                "corpus cavernosum", "corpus spongiosum", "lacrimal", "nasolacrimal", "pharyn", "larynx", "duct" }),
        };

        public const string DefaultLook = "Mucosa";

        /// <summary>The look for a part (name and ancestor names in any case). rule is the id of the matching rule, "default" when none matched.</summary>
        public static string Classify(string name, IEnumerable<string> ancestors, out string rule)
        {
            string n = (name ?? "").ToLowerInvariant().Trim();
            var anc = new List<string>();
            if (ancestors != null) foreach (string a in ancestors) if (!string.IsNullOrEmpty(a)) anc.Add(a.ToLowerInvariant());
            string[] words = Regex.Split(n, "[^a-z0-9]+");
            foreach (Rule r in Rules)
            {
                bool hit = false;
                if (r.Extra != null && r.Extra(n)) hit = true;
                if (!hit && r.NameAny != null) foreach (string k in r.NameAny) if (n.Contains(k)) { hit = true; break; }
                if (!hit && r.NameWords != null) foreach (string k in r.NameWords) if (Array.IndexOf(words, k) >= 0) { hit = true; break; }
                if (!hit && r.AncestorAny != null)
                    foreach (string a in anc)
                    {
                        foreach (string k in r.AncestorAny) if (a.Contains(k)) { hit = true; break; }
                        if (hit) break;
                    }
                if (hit) { rule = r.Id; return r.Look; }
            }
            rule = "default";
            return DefaultLook;
        }

        /// <summary>Left or Right when the name says so (first "left" or "right" word), else null.</summary>
        public static BodySide? SideFromName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (string w in Regex.Split(name.ToLowerInvariant(), "[^a-z]+"))
            {
                if (w == "left") return BodySide.Left;
                if (w == "right") return BodySide.Right;
            }
            return null;
        }

        /// <summary>
        /// Side from the bounds in the BodyParts3D frame, where +x is the patient's left (millimetres). Midline when the
        /// centre is within 5 mm of x = 0, or when the part spans x = 0 with its centre in the middle 30 % of its width.
        /// </summary>
        public static BodySide SideFromBounds(float minX, float maxX)
        {
            float centre = (minX + maxX) * 0.5f, half = (maxX - minX) * 0.5f;
            if (Math.Abs(centre) < 5f) return BodySide.Midline;
            if (minX < -5f && maxX > 5f && Math.Abs(centre) < half * 0.3f) return BodySide.Midline;
            return centre > 0f ? BodySide.Left : BodySide.Right;
        }

        /// <summary>Surgeo physics material preset for a look (the soft body preset used when a part is simulated).</summary>
        public static string PhysicsPresetFor(string look)
        {
            switch (look)
            {
                case "Skin": return "Skin";
                case "Muscle":
                case "Heart": return "Muscle";
                case "Fat": return "Fat";
                case "Liver":
                case "Kidney":
                case "Spleen":
                case "Gland": return "Liver";
                case "Brain": return "Brain";
                case "Tendon":
                case "Hair": return "Tendon";
                case "Cartilage":
                case "Airway":
                case "Eye":
                case "Bone":
                case "Tooth": return "Cartilage";
                default: return "GenericSoft";
            }
        }

        /// <summary>True for looks that should be rigid bodies rather than soft bodies.</summary>
        public static bool IsRigid(string look) => look == "Bone" || look == "Tooth";
    }
}
