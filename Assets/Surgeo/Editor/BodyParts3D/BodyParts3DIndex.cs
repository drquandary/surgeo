using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>One BodyParts3D element file (one OBJ mesh) with its name, side, tissue look and bounds.</summary>
    public sealed class BodyPartRecord
    {
        public string Id;           // FJ3147, FJ1451M
        public string ConceptId;    // FMA7204
        public string Name;         // Right kidney
        public string NameSource;   // "header" (the OBJ header) or "concept" (most specific IS-A concept)
        public BodySide Side;
        public string SideSource;   // "bounds" or "name" (name only when the bounds say midline)
        public BodySide BoundsSide;
        public BodySide? NameSide;  // side word in the name, if any
        public string Look;         // TissueMaterialLibrary look
        public string Rule;         // classifier rule id
        public string PhysicsPreset;
        public bool Rigid;
        public bool InPartOf;       // also in the PART-OF tree
        public float MinX, MinY, MinZ, MaxX, MaxY, MaxZ; // millimetres, BodyParts3D frame (+x left, +y posterior, +z up)
        public float VolumeCm3;
        public long Bytes;
        public string RelativePath; // relative to the BodyParts3D root
        public List<string> Ancestors = new List<string>();
    }

    /// <summary>
    /// Reads a BodyParts3D 4.0 folder (the isa and partof OBJ folders plus isa_element_parts.txt and
    /// partof_element_parts.txt) into one record per IS-A element file: the English name from the OBJ header (or,
    /// for the few files without one, the most specific FMA concept that includes the file), the side (from the name,
    /// else from the bounds: +x is the patient's left), the tissue look and physics preset (BodyParts3DClassifier),
    /// the bounds and the volume. Only the first lines of each OBJ are read. Plain C# (no UnityEngine).
    /// </summary>
    public static class BodyParts3DIndex
    {
        public const string IsaFolder = "isa_BP3D_4.0_obj_99";
        public const string PartOfFolder = "partof_BP3D_4.0_obj_99";
        public const string IsaElementParts = "isa_element_parts.txt";
        public const string PartOfElementParts = "partof_element_parts.txt";

        public sealed class Header
        {
            public string Id, ConceptId, Name;
            public float[] Min, Max;
            public float VolumeCm3;
        }

        /// <summary>Parses the comment header of a BodyParts3D OBJ (stops at the first non comment line).</summary>
        public static Header ParseHeader(IEnumerable<string> lines)
        {
            var h = new Header();
            foreach (string raw in lines)
            {
                if (raw == null) break;
                if (!raw.StartsWith("#")) break;
                string line = raw.TrimEnd();
                if (TryValue(line, "# File ID :", out string v)) h.Id = v;
                else if (TryValue(line, "# Concept ID :", out v)) h.ConceptId = v;
                else if (TryValue(line, "# English name :", out v)) h.Name = v;
                else if (TryValue(line, "# Volume(cm3):", out v)) h.VolumeCm3 = ParseFloat(v);
                else if (TryValue(line, "# Bounds(mm):", out v)) ParseBounds(v, out h.Min, out h.Max);
            }
            return h;
        }

        static bool TryValue(string line, string key, out string value)
        {
            value = null;
            if (!line.StartsWith(key, StringComparison.Ordinal)) return false;
            value = line.Substring(key.Length).Trim();
            return true;
        }

        static float ParseFloat(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0f;

        /// <summary>"(x,y,z)-(x,y,z)" to two arrays.</summary>
        public static void ParseBounds(string s, out float[] min, out float[] max)
        {
            min = null; max = null;
            // The numbers may be negative, so the "-" between the two brackets is replaced before splitting on commas.
            string flat = s.Replace(")-(", ",").Replace("(", "").Replace(")", "");
            string[] n = flat.Split(',');
            if (n.Length != 6) return;
            min = new[] { ParseFloat(n[0]), ParseFloat(n[1]), ParseFloat(n[2]) };
            max = new[] { ParseFloat(n[3]), ParseFloat(n[4]), ParseFloat(n[5]) };
        }

        /// <summary>element file id to the names of every concept that includes it (from an *_element_parts.txt file), and the element count per concept.</summary>
        public static Dictionary<string, List<(string concept, string name)>> ReadElementParts(IEnumerable<string> lines, out Dictionary<string, int> conceptSizes)
        {
            var map = new Dictionary<string, List<(string, string)>>(StringComparer.Ordinal);
            conceptSizes = new Dictionary<string, int>(StringComparer.Ordinal);
            bool first = true;
            foreach (string line in lines)
            {
                if (first) { first = false; if (line.StartsWith("concept id")) continue; }
                string[] c = line.Split('\t');
                if (c.Length < 3) continue;
                if (!map.TryGetValue(c[2], out var list)) map[c[2]] = list = new List<(string, string)>();
                list.Add((c[0], c[1]));
                conceptSizes.TryGetValue(c[0], out int k);
                conceptSizes[c[0]] = k + 1;
            }
            return map;
        }

        /// <summary>
        /// Builds the records. headerReader returns the first lines of an OBJ file by path (null uses File.ReadLines);
        /// progress receives (done, total).
        /// </summary>
        public static List<BodyPartRecord> Build(string root, Func<string, IEnumerable<string>> headerReader = null, Action<int, int> progress = null)
        {
            string isaDir = Path.Combine(root, IsaFolder);
            if (!Directory.Exists(isaDir)) throw new DirectoryNotFoundException("BodyParts3D IS-A folder not found: " + isaDir);
            headerReader ??= p => File.ReadLines(p).Take(40);
            var elementParts = ReadElementParts(File.ReadLines(Path.Combine(root, IsaElementParts)), out var sizes);
            var partOf = new HashSet<string>(StringComparer.Ordinal);
            string partOfDir = Path.Combine(root, PartOfFolder);
            if (Directory.Exists(partOfDir))
                foreach (string f in Directory.GetFiles(partOfDir, "*.obj")) partOf.Add(Path.GetFileNameWithoutExtension(f));

            string[] files = Directory.GetFiles(isaDir, "*.obj");
            Array.Sort(files, StringComparer.Ordinal);
            var records = new List<BodyPartRecord>(files.Length);
            for (int i = 0; i < files.Length; i++)
            {
                string path = files[i];
                string id = Path.GetFileNameWithoutExtension(path);
                Header h = ParseHeader(headerReader(path));
                elementParts.TryGetValue(id, out var concepts);
                records.Add(Make(id, h, concepts, sizes, partOf.Contains(id), new FileInfo(path).Length, IsaFolder + "/" + Path.GetFileName(path)));
                progress?.Invoke(i + 1, files.Length);
            }
            return records;
        }

        /// <summary>One record from a parsed header and the file's concepts (also used by tests with data from other sources).</summary>
        public static BodyPartRecord Make(string id, Header h, List<(string concept, string name)> concepts, Dictionary<string, int> conceptSizes, bool inPartOf, long bytes, string relativePath)
        {
            var r = new BodyPartRecord { Id = id, ConceptId = h.ConceptId, Name = h.Name, NameSource = "header", InPartOf = inPartOf, Bytes = bytes, RelativePath = relativePath, VolumeCm3 = h.VolumeCm3 };
            if (concepts != null) foreach (var c in concepts) r.Ancestors.Add(c.name);
            if (string.IsNullOrWhiteSpace(r.Name) && concepts != null && concepts.Count > 0)
            {
                // Most specific concept: the one that includes the fewest element files.
                var best = concepts.OrderBy(c => conceptSizes != null && conceptSizes.TryGetValue(c.concept, out int k) ? k : int.MaxValue).First();
                r.Name = char.ToUpperInvariant(best.name[0]) + best.name.Substring(1);
                r.ConceptId ??= best.concept;
                r.NameSource = "concept";
            }
            if (string.IsNullOrWhiteSpace(r.Name)) { r.Name = id; r.NameSource = "id"; }
            if (h.Min != null && h.Max != null)
            {
                r.MinX = h.Min[0]; r.MinY = h.Min[1]; r.MinZ = h.Min[2];
                r.MaxX = h.Max[0]; r.MaxY = h.Max[1]; r.MaxZ = h.Max[2];
            }
            // Side from the geometry (+x is the patient's left). The name is only used for parts the bounds call midline:
            // names can say "right" for the right heart or right coronary artery, which lie left of the midline, and a few
            // source files carry the name of the mirrored side.
            r.BoundsSide = BodyParts3DClassifier.SideFromBounds(r.MinX, r.MaxX);
            r.NameSide = BodyParts3DClassifier.SideFromName(r.Name);
            if (r.BoundsSide != BodySide.Midline || !r.NameSide.HasValue) { r.Side = r.BoundsSide; r.SideSource = "bounds"; }
            else { r.Side = r.NameSide.Value; r.SideSource = "name"; }
            r.Look = BodyParts3DClassifier.Classify(r.Name, r.Ancestors, out r.Rule);
            r.PhysicsPreset = BodyParts3DClassifier.PhysicsPresetFor(r.Look);
            r.Rigid = BodyParts3DClassifier.IsRigid(r.Look);
            return r;
        }

        /// <summary>Tab separated report, one line per part (opens in a spreadsheet).</summary>
        public static string ToTsv(IEnumerable<BodyPartRecord> records)
        {
            var sb = new StringBuilder();
            sb.AppendLine("id\tconcept\tname\tname_source\tside\tside_source\tside_from_bounds\tside_in_name\tlook\trule\tphysics_preset\trigid\tin_partof\tmin_x_mm\tmin_y_mm\tmin_z_mm\tmax_x_mm\tmax_y_mm\tmax_z_mm\tvolume_cm3\tbytes\tfile");
            foreach (var r in records)
            {
                sb.Append(r.Id).Append('\t').Append(r.ConceptId).Append('\t').Append(r.Name).Append('\t').Append(r.NameSource).Append('\t')
                  .Append(r.Side).Append('\t').Append(r.SideSource).Append('\t').Append(r.BoundsSide).Append('\t').Append(r.NameSide.HasValue ? r.NameSide.Value.ToString() : "").Append('\t').Append(r.Look).Append('\t')
                  .Append(r.Rule).Append('\t').Append(r.PhysicsPreset).Append('\t').Append(r.Rigid ? "1" : "0").Append('\t').Append(r.InPartOf ? "1" : "0").Append('\t')
                  .Append(F(r.MinX)).Append('\t').Append(F(r.MinY)).Append('\t').Append(F(r.MinZ)).Append('\t')
                  .Append(F(r.MaxX)).Append('\t').Append(F(r.MaxY)).Append('\t').Append(F(r.MaxZ)).Append('\t')
                  .Append(F(r.VolumeCm3)).Append('\t').Append(r.Bytes).Append('\t').Append(r.RelativePath).AppendLine();
            }
            return sb.ToString();
        }

        static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>Counts per look and rule, side checks and the parts that fell to the default look.</summary>
        public static string Summary(IList<BodyPartRecord> records)
        {
            var sb = new StringBuilder();
            sb.AppendLine("BodyParts3D parts: " + records.Count + " (" + records.Count(r => r.InPartOf) + " also in the PART-OF tree)");
            sb.AppendLine("Names: " + records.Count(r => r.NameSource == "header") + " from OBJ headers, " + records.Count(r => r.NameSource == "concept") + " from the most specific concept, " + records.Count(r => r.NameSource == "id") + " unnamed");
            var named = records.Where(r => r.NameSide.HasValue).ToList();
            int agree = named.Count(r => r.BoundsSide == r.NameSide.Value), midline = named.Count(r => r.BoundsSide == BodySide.Midline);
            var disagree = named.Where(r => r.BoundsSide != BodySide.Midline && r.BoundsSide != r.NameSide.Value).ToList();
            sb.AppendLine("Sides (from bounds, +x = patient's left; name only for midline parts): " + records.Count(r => r.Side == BodySide.Left) + " left, " + records.Count(r => r.Side == BodySide.Right) + " right, " + records.Count(r => r.Side == BodySide.Midline) + " midline");
            sb.AppendLine("Side check: of " + named.Count + " parts with left or right in the name, the bounds agree for " + agree + ", call " + midline + " midline, and disagree for " + disagree.Count +
                          (disagree.Count > 0 ? ": " + string.Join("; ", disagree.Select(r => r.Id + " " + r.Name)) : ""));
            foreach (var g in records.GroupBy(r => r.Look).OrderByDescending(g => g.Count()))
                sb.AppendLine("  " + g.Key.PadRight(10) + g.Count().ToString().PadLeft(5) + "   rules: " + string.Join(", ", g.GroupBy(r => r.Rule).OrderByDescending(x => x.Count()).Select(x => x.Key + " " + x.Count())));
            var defaults = records.Where(r => r.Rule == "default").ToList();
            sb.AppendLine("Default look (no rule matched): " + defaults.Count + (defaults.Count > 0 ? ": " + string.Join("; ", defaults.Select(r => r.Id + " " + r.Name).Take(60)) : ""));
            return sb.ToString();
        }
    }
}
