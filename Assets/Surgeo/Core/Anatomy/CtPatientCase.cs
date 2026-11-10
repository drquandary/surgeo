using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Surgeo.Core.Anatomy
{
    /// <summary>One organ of a CT patient case: a closed surface in the BodyParts3D frame (millimetres).</summary>
    public sealed class CtPatientLayer
    {
        /// <summary>ct2mesh layer name (liver, gallbladder, kidney_left, ...).</summary>
        public string Name;
        /// <summary>OBJ file, relative to the case folder.</summary>
        public string File;
        /// <summary>Density (g/cm3) from the layer's mean Hounsfield units; 0 when unknown.</summary>
        public float Density;
        public float VolumeCm3;
        public int Faces;
        public bool Watertight;
        /// <summary>Small pieces dropped (the largest piece is kept).</summary>
        public int DroppedPieces;
        /// <summary>ct2mesh's own QA verdict on the layer as it meshed it.</summary>
        public bool CtQaPassed;
        /// <summary>Fit for the scene after the conversion (closed, one piece); ct2mesh failures on piece count alone are fixed by it.</summary>
        public bool Usable;
        public string Note;
    }

    /// <summary>
    /// A patient made from a CT scan (ct2mesh case converted by Tools/CtPatient/ct_case_to_surgeo.py): organ surfaces in
    /// the BodyParts3D frame, registered onto the BodyParts3D body by one translation (an anchor organ's centre onto the
    /// same BodyParts3D part's centre). Read from the case's surgeo_patient.tsv.
    /// </summary>
    public sealed class CtPatientCase
    {
        public const string FileName = "surgeo_patient.tsv";

        public string CaseId;
        public string Source;
        /// <summary>The anchor organ (layer) and the BodyParts3D part its centre was moved onto.</summary>
        public string AnchorLayer, AnchorPartId;
        /// <summary>The translation applied after the RAS to BodyParts3D turn (mm).</summary>
        public Vec3 ShiftMm;
        public readonly List<CtPatientLayer> Layers = new List<CtPatientLayer>();
        /// <summary>
        /// A whole torso case (header "torso"): a voxel mask of the CT body (file in the case folder, see
        /// CtPatientCatalogBuilder.ReadTorsoMask); every BodyParts3D part whose centre lies in it is left out (the CT has
        /// the torso), except the vessels and ducts within KeepNearMm of the KeepNear part (the hilum of the liver, which
        /// the case's soft bodies are built from), which are moved by KeepShiftMm with the CT.
        /// </summary>
        public string TorsoMask;
        public string KeepNear;
        public float KeepNearMm;
        public Vec3 KeepShiftMm;

        public CtPatientLayer Find(string name)
        {
            foreach (CtPatientLayer l in Layers) if (string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)) return l;
            return null;
        }

        /// <summary>
        /// ct2mesh's frame (RAS+, millimetres: x to the patient's right, y anterior, z superior) to the BodyParts3D frame
        /// (x to the patient's left, y posterior, z superior). A half turn about z: nothing is mirrored and triangles keep
        /// their order.
        /// </summary>
        public static Vec3 RasToBodyParts3D(Vec3 ras) => new Vec3(-ras.x, -ras.y, ras.z);

        public static CtPatientCase Load(string folder) => Parse(System.IO.File.ReadAllLines(Path.Combine(folder, FileName)));

        /// <summary>
        /// Lines starting with "# key" and tab separated values are the case's header; the first other line names the
        /// columns; the rest are layers. Unknown keys and columns are ignored.
        /// </summary>
        public static CtPatientCase Parse(IEnumerable<string> lines)
        {
            var c = new CtPatientCase();
            string[] columns = null;
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd('\r', '\n');
                if (line.Length == 0) continue;
                if (line.StartsWith("#"))
                {
                    string[] h = line.Substring(1).Trim().Split('\t');
                    switch (h[0].Trim())
                    {
                        case "case": c.CaseId = At(h, 1); break;
                        case "source": c.Source = At(h, 1); break;
                        case "anchor": c.AnchorLayer = At(h, 1); c.AnchorPartId = At(h, 2); break;
                        case "shift_mm": c.ShiftMm = new Vec3(F(At(h, 1)), F(At(h, 2)), F(At(h, 3))); break;
                        case "torso": c.TorsoMask = At(h, 1); break;
                        case "keep_near": c.KeepNear = At(h, 1); c.KeepNearMm = F(At(h, 2)); c.KeepShiftMm = new Vec3(F(At(h, 3)), F(At(h, 4)), F(At(h, 5))); break;
                    }
                    continue;
                }
                string[] v = line.Split('\t');
                if (columns == null) { columns = v; continue; }
                string Col(string name)
                {
                    int i = Array.IndexOf(columns, name);
                    return i >= 0 && i < v.Length ? v[i] : null;
                }
                c.Layers.Add(new CtPatientLayer
                {
                    Name = Col("layer"), File = Col("file"), Density = F(Col("density")), VolumeCm3 = F(Col("volume_cm3")),
                    Faces = (int)F(Col("faces")), Watertight = B(Col("watertight")), DroppedPieces = (int)F(Col("dropped_pieces")),
                    CtQaPassed = B(Col("ct_qa_passed")), Usable = B(Col("usable")), Note = Col("note") ?? ""
                });
            }
            if (columns == null) throw new FormatException("CT patient case: no column line");
            return c;
        }

        static string At(string[] a, int i) => i < a.Length ? a[i].Trim() : null;
        static float F(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0f;
        static bool B(string s) => s != null && (s.Trim() == "1" || s.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Which BodyParts3D parts a CT organ takes the place of. An organ that replaces one part keeps that part's id (the
    /// scene builders find the gall bladder, the kidneys and so on by id); one that replaces several (the liver is ten
    /// BodyParts3D segments) becomes a new part with the same look, and the parts it replaces are left out.
    /// </summary>
    public static class CtAnatomyMap
    {
        public sealed class Rule
        {
            public string Layer;
            /// <summary>Parts replaced by id.</summary>
            public string[] Ids = Array.Empty<string>();
            /// <summary>Parts replaced by look (every part with it), when set.</summary>
            public string Look;
            public string Name;
            /// <summary>A CT part BodyParts3D has no counterpart of (the trunk wall, the skeleton of a whole torso case):
            /// added as a new part with this Look (its preset and side from the first part of that look).</summary>
            public bool New;
        }

        /// <summary>The organs TotalSegmentator delivers whole and BodyParts3D has as parts of their own.</summary>
        public static readonly Rule[] Rules =
        {
            new Rule { Layer = "liver", Look = "Liver", Name = "Liver" },
            new Rule { Layer = "gallbladder", Ids = new[] { "FJ2817" }, Name = "Gallbladder" },
            new Rule { Layer = "stomach", Ids = new[] { "FJ2564" }, Name = "Stomach" },
            new Rule { Layer = "duodenum", Ids = new[] { "FJ2573" }, Name = "Duodenum" },
            new Rule { Layer = "pancreas", Ids = new[] { "FJ1895" }, Name = "Pancreas" },
            new Rule { Layer = "spleen", Ids = new[] { "FJ2561" }, Name = "Spleen" },
            new Rule { Layer = "kidney_left", Ids = new[] { "FJ3145" }, Name = "Left kidney" },
            new Rule { Layer = "kidney_right", Ids = new[] { "FJ3147" }, Name = "Right kidney" },
            new Rule { Layer = "adrenal_gland_left", Ids = new[] { "FJ3129" }, Name = "Left adrenal gland" },
            new Rule { Layer = "adrenal_gland_right", Ids = new[] { "FJ3130" }, Name = "Right adrenal gland" },
            // whole bowel and torso (case s1086_body: Tools/CtSplat/ct_body.py)
            new Rule { Layer = "colon", Ids = new[] { "FJ2565", "FJ2566", "FJ2567", "FJ2571", "FJ2572", "FJ2568", "FJ2569", "FJ2570", "FJ3398" }, Name = "Colon" },
            new Rule { Layer = "small_bowel", Ids = SmallBowelIds(), Name = "Small bowel" },
            new Rule { Layer = "skin", Ids = new[] { "FJ2810" }, Name = "Skin" },
            new Rule { Layer = "trunk_wall", Look = "Muscle", New = true, Name = "Trunk wall muscles" },
            new Rule { Layer = "thorax", Look = "Muscle", New = true, Name = "Thorax and diaphragm" },
            new Rule { Layer = "skeleton", Look = "Bone", New = true, Name = "Skeleton of the trunk" },
            new Rule { Layer = "aorta", Look = "Artery", New = true, Name = "Aorta and iliac arteries" },
            new Rule { Layer = "vena_cava", Look = "Vein", New = true, Name = "Inferior vena cava and iliac veins" },
            new Rule { Layer = "urinary_bladder", Look = "Gland", New = true, Name = "Urinary bladder" },
            new Rule { Layer = "prostate", Look = "Gland", New = true, Name = "Prostate" },
        };

        /// <summary>The BodyParts3D ileum, jejunum, ileocecal junction (FJ2574 to FJ2628) and the mesentery of the small intestine.</summary>
        static string[] SmallBowelIds()
        {
            var ids = new List<string>();
            for (int i = 2574; i <= 2628; i++) ids.Add("FJ" + i);
            ids.Add("FJ3396");
            return ids.ToArray();
        }

        /// <summary>
        /// A BodyParts3D vessel or duct inside the liver (hepatic veins, segmental branches and tributaries, the biliary
        /// tree's tributaries): shaped for the BodyParts3D liver, it would stand out of a CT liver, so it goes with the
        /// BodyParts3D liver. The vessels and ducts of the hilum (portal vein, hepatic artery proper, the hepatic and
        /// cystic ducts) stay.
        /// </summary>
        public static bool IsInsideLiver(string name, string look)
        {
            if (look != "Artery" && look != "Vein" && look != "Bile") return false;
            string n = (name ?? "").ToLowerInvariant();
            if (n.Contains("hepatic vein")) return true;
            bool liverVessel = n.Contains("hepatic") || n.Contains("portal") || n.Contains("biliary") || n.Contains("caudate") || n.Contains("lobe");
            bool inside = n.Contains("segment") || n.Contains("tributary") || n.Contains("biliary tree") || n.Contains("branch") || n.Contains("sector");
            return liverVessel && inside;
        }

        public static Rule RuleFor(string layer)
        {
            foreach (Rule r in Rules) if (string.Equals(r.Layer, layer, StringComparison.OrdinalIgnoreCase)) return r;
            return null;
        }

        /// <summary>One CT organ in the patient: the part id it is placed under, its look and the parts it removes.</summary>
        public sealed class Replacement
        {
            public CtPatientLayer Layer;
            public string PartId;
            public string Name;
            public string Look;
            /// <summary>The replaced part whose look, preset and side the CT organ takes (null for a new part).</summary>
            public string TemplateId;
            public readonly List<string> Removed = new List<string>();
            /// <summary>A part BodyParts3D has no counterpart of (Rule.New).</summary>
            public bool IsNew;
        }

        /// <summary>
        /// The replacements for a case against the catalog's parts (id and look). Layers without a rule, layers that are
        /// not usable (unless allowUnusable) and rules that match no part are skipped, each with a note.
        /// </summary>
        public static List<Replacement> Plan(CtPatientCase c, IList<(string id, string look)> parts, bool allowUnusable, List<string> notes)
        {
            var result = new List<Replacement>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CtPatientLayer layer in c.Layers)
            {
                Rule rule = RuleFor(layer.Name);
                if (rule == null) { notes?.Add(layer.Name + ": no BodyParts3D counterpart, left out"); continue; }
                if (!layer.Usable && !allowUnusable) { notes?.Add(layer.Name + ": not usable (" + layer.Note + "), BodyParts3D kept"); continue; }
                if (rule.New)
                {
                    string template = null;
                    foreach (var p in parts) if (p.look == rule.Look) { template = p.id; break; }
                    if (template == null) { notes?.Add(layer.Name + ": no BodyParts3D part of look " + rule.Look + " to take a preset from, left out"); continue; }
                    var nr = new Replacement { Layer = layer, Name = rule.Name + " (CT " + c.CaseId + ")", PartId = "CT_" + layer.Name, TemplateId = template, Look = rule.Look, IsNew = true };
                    result.Add(nr);
                    notes?.Add(layer.Name + ": new part " + nr.PartId + " (" + rule.Look + "), " + layer.VolumeCm3.ToString("0.0", CultureInfo.InvariantCulture) + " cm3");
                    continue;
                }
                var matched = new List<(string id, string look)>();
                foreach (var p in parts)
                {
                    if (taken.Contains(p.id)) continue;
                    bool hit = rule.Look != null ? p.look == rule.Look : Array.Exists(rule.Ids, id => string.Equals(id, p.id, StringComparison.OrdinalIgnoreCase));
                    if (hit) matched.Add(p);
                }
                if (matched.Count == 0) { notes?.Add(layer.Name + ": no matching BodyParts3D part, left out"); continue; }
                var r = new Replacement { Layer = layer, Name = rule.Name + " (CT " + c.CaseId + ")" };
                if (matched.Count == 1)
                {
                    r.PartId = matched[0].id;
                    r.TemplateId = matched[0].id;
                    r.Look = matched[0].look;
                }
                else
                {
                    r.PartId = "CT_" + layer.Name;
                    r.TemplateId = matched[0].id;
                    r.Look = rule.Look ?? matched[0].look;
                    foreach (var m in matched) r.Removed.Add(m.id);
                }
                foreach (var m in matched) taken.Add(m.id);
                result.Add(r);
                notes?.Add(layer.Name + ": " + (r.Removed.Count > 0 ? "replaces " + r.Removed.Count + " parts as " + r.PartId : "replaces " + r.PartId) +
                           ", " + layer.VolumeCm3.ToString("0.0", CultureInfo.InvariantCulture) + " cm3");
            }
            return result;
        }
    }
}
