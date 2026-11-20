using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// A laparoscopic operation written down as data: steps, each a list of actions on named structures of the anatomy
    /// with named tools. A runner in the sim plays it (ports and paths from AccessPlanner and PivotPathPlanner, where
    /// the camera looks from the action's place), so a new operation is a new description, not a new script. The
    /// fields are plain (strings, numbers, arrays) so the description reads and writes as JSON (Unity's JsonUtility or
    /// any other), and can be written by a person or by a language model given the anatomy's inventory. Validate
    /// checks a description against an inventory before it is played.
    /// </summary>
    [Serializable]
    public sealed class ProcedureScript
    {
        public string Name = "";
        public ProcedureScriptStep[] Steps = Array.Empty<ProcedureScriptStep>();

        /// <summary>The verbs a runner knows. Each line: verb, what its target must be, the tool it needs.</summary>
        public static readonly (string verb, string target, string tool, string does)[] Verbs =
        {
            ("grasp",    "organ|tube|sheet", "grasper",          "takes the structure at Share along its line (or at Landmark) on its surface and holds it; the tool keeps its port until release"),
            ("retract",  "",                 "grasper",          "moves a holding grasper's tip by Move (mm: left, cranial, anterior), carrying what it holds"),
            ("release",  "",                 "grasper",          "opens a holding grasper and takes it out"),
            ("divide_sheet", "sheet",        "hook|sealer|scissors", "divides a sheet along its named Line in short strokes (energy tools coagulate as they go)"),
            ("clip",     "tube",             "clip_applier",     "puts a clip across a tube at each of Shares along its line"),
            ("ligate",   "tube",             "loop_applier",     "ties a loop round a tube at each of Shares"),
            ("divide",   "tube",             "scissors",         "cuts a tube across at Share"),
            ("staple",   "tube",             "stapler|clip_applier", "fires two rows of clips across a tube 3 mm either side of Share and divides it between them"),
            ("dissect_off", "organ",         "hook|sealer",      "takes an organ off its bed from Share to ShareTo of its line in Strokes strokes"),
            ("bag",      "organ|tube",       "bag",              "puts the freed specimen in a bag and takes it out through the tool's port"),
            ("suction",  "organ|tube|sheet", "suction",          "irrigates and sucks dry round the structure at Share"),
            ("look",     "organ|tube|sheet", "",                 "the camera looks at the structure at Share from Distance mm for Seconds"),
            ("effect",   "",                 "",                 "a named change of the scene the case provides (Effect: table_tilt, liver_lift, ...)"),
        };

        /// <summary>
        /// What is wrong with the description for this anatomy and tool set (empty: playable): unknown verbs, structures,
        /// tools, lines or effects, a tool of the wrong kind, a structure of the wrong kind, shares outside 0..1, a
        /// grasper asked to retract or release without holding, a tube divided with no clip or tie on each side, a
        /// specimen bagged while still attached (a tube named in Frees not yet divided).
        /// </summary>
        public List<string> Validate(ProcedureInventory inv)
        {
            var bad = new List<string>();
            var holding = new HashSet<string>();
            var divided = new HashSet<string>();
            var closures = new Dictionary<string, List<float>>();
            if (Steps == null || Steps.Length == 0) bad.Add("no steps");
            for (int s = 0; s < (Steps?.Length ?? 0); s++)
            {
                ProcedureScriptStep step = Steps[s];
                string at = "step " + (s + 1) + " '" + (step?.Title ?? "") + "'";
                if (step == null || step.Actions == null || step.Actions.Length == 0) { bad.Add(at + ": no actions"); continue; }
                for (int a = 0; a < step.Actions.Length; a++)
                {
                    ProcedureAction x = step.Actions[a];
                    string where = at + ", action " + (a + 1) + " (" + (x?.Verb ?? "") + ")";
                    if (x == null) { bad.Add(where + ": empty"); continue; }
                    int v = Array.FindIndex(Verbs, k => k.verb == x.Verb);
                    if (v < 0) { bad.Add(where + ": unknown verb"); continue; }
                    var verb = Verbs[v];
                    ProcedureStructure st = null;
                    if (verb.target.Length > 0)
                    {
                        st = inv.Structure(x.Structure);
                        if (st == null) { bad.Add(where + ": no structure '" + x.Structure + "' in the anatomy"); }
                        else if (Array.IndexOf(verb.target.Split('|'), st.Kind) < 0) bad.Add(where + ": '" + st.Name + "' is a " + st.Kind + ", the verb needs " + verb.target);
                    }
                    ProcedureTool tool = null;
                    if (verb.tool.Length > 0)
                    {
                        tool = inv.Tool(x.Tool);
                        if (tool == null) bad.Add(where + ": no tool '" + x.Tool + "'");
                        else if (Array.IndexOf(verb.tool.Split('|'), tool.Kind) < 0) bad.Add(where + ": tool '" + tool.Name + "' is a " + tool.Kind + ", the verb needs " + verb.tool);
                    }
                    void Share(float t, string name) { if (t < 0f || t > 1f || float.IsNaN(t)) bad.Add(where + ": " + name + " " + t + " outside 0..1"); }
                    switch (x.Verb)
                    {
                        case "grasp":
                            Share(x.Share, "Share");
                            if (tool != null && !holding.Add(tool.Name)) bad.Add(where + ": '" + tool.Name + "' already holds something");
                            break;
                        case "retract":
                            if (tool != null && !holding.Contains(tool.Name)) bad.Add(where + ": '" + tool.Name + "' holds nothing");
                            if (x.Move == null || x.Move.Length != 3) bad.Add(where + ": Move needs 3 numbers (mm left, cranial, anterior)");
                            else if (Math.Sqrt(x.Move[0] * x.Move[0] + x.Move[1] * x.Move[1] + x.Move[2] * x.Move[2]) > 60.0) bad.Add(where + ": a retraction over 60 mm");
                            break;
                        case "release":
                            if (tool != null && !holding.Remove(tool.Name)) bad.Add(where + ": '" + tool.Name + "' holds nothing");
                            break;
                        case "divide_sheet":
                            // seam_<s> (where a sheet lies on structure s) is built from the geometry, so it is accepted for any structure of the inventory: a sheet that does not touch s has nothing to divide there (the runner passes it)
                            if (st != null && (string.IsNullOrEmpty(x.Line) || (Array.IndexOf(st.Lines ?? Array.Empty<string>(), x.Line) < 0 && !(x.Line.StartsWith("seam_") && inv.Structure(x.Line.Substring(5)) != null)))) bad.Add(where + ": '" + st.Name + "' has no line '" + x.Line + "'");
                            else if (st != null) divided.Add(st.Name);
                            break;
                        case "clip":
                        case "ligate":
                            if (x.Shares == null || x.Shares.Length == 0) bad.Add(where + ": no Shares");
                            else foreach (float t in x.Shares) Share(t, "a share");
                            if (st != null && x.Shares != null)
                            {
                                if (!closures.TryGetValue(st.Name, out List<float> list)) closures[st.Name] = list = new List<float>();
                                list.AddRange(x.Shares);
                            }
                            break;
                        case "divide":
                            Share(x.Share, "Share");
                            if (st != null)
                            {
                                closures.TryGetValue(st.Name, out List<float> list);
                                bool below = list != null && list.Exists(t => t < x.Share), above = list != null && list.Exists(t => t > x.Share);
                                if (st.NeedsClosure && !(below && above)) bad.Add(where + ": '" + st.Name + "' divided at " + x.Share + " without a clip or tie on each side");
                                divided.Add(st.Name);
                            }
                            break;
                        case "staple":
                            Share(x.Share, "Share");
                            if (st != null)
                            {
                                if (!closures.TryGetValue(st.Name, out List<float> sl)) closures[st.Name] = sl = new List<float>();
                                sl.Add(Math.Max(0f, x.Share - 0.01f)); sl.Add(Math.Min(1f, x.Share + 0.01f));   // its own two rows, either side of the cut
                                divided.Add(st.Name);
                            }
                            break;
                        case "dissect_off":
                            Share(x.Share, "Share"); Share(x.ShareTo, "ShareTo");
                            if (x.Strokes < 1 || x.Strokes > 40) bad.Add(where + ": Strokes " + x.Strokes + " outside 1..40");
                            break;
                        case "bag":
                            if (st != null && st.Frees != null)
                                foreach (string f in st.Frees) if (!divided.Contains(f)) bad.Add(where + ": '" + st.Name + "' is still attached by '" + f + "'");
                            break;
                        case "suction": Share(x.Share, "Share"); break;
                        case "look":
                            Share(x.Share, "Share");
                            if (x.Distance < 30f || x.Distance > 200f) bad.Add(where + ": Distance " + x.Distance + " mm outside 30..200");
                            break;
                        case "effect":
                            if (Array.IndexOf(inv.Effects ?? Array.Empty<string>(), x.Effect) < 0) bad.Add(where + ": no effect '" + x.Effect + "'");
                            break;
                    }
                }
            }
            foreach (string t in holding) bad.Add("at the end '" + t + "' still holds tissue");
            return bad;
        }
    }

    [Serializable]
    public sealed class ProcedureScriptStep
    {
        public string Title = "";
        public ProcedureAction[] Actions = Array.Empty<ProcedureAction>();
    }

    [Serializable]
    public sealed class ProcedureAction
    {
        public string Verb = "";
        public string Tool = "";
        public string Structure = "";
        /// <summary>Where along the structure's centre line (0 its start, 1 its end).</summary>
        public float Share;
        public float ShareTo = 1f;
        public float[] Shares = Array.Empty<float>();
        /// <summary>A named line on a sheet (divide_sheet).</summary>
        public string Line = "";
        /// <summary>mm: patient's left, cranial, anterior (retract).</summary>
        public float[] Move = Array.Empty<float>();
        public int Strokes = 8;
        public string Effect = "";
        /// <summary>mm from the lens (look); 0 elsewhere: the runner's own choice.</summary>
        public float Distance;
        public float Seconds = 2f;
    }

    /// <summary>What a scene offers a description: its structures, tools and effects by name.</summary>
    [Serializable]
    public sealed class ProcedureInventory
    {
        public ProcedureStructure[] Structures = Array.Empty<ProcedureStructure>();
        public ProcedureTool[] Tools = Array.Empty<ProcedureTool>();
        public string[] Effects = Array.Empty<string>();
        public ProcedureStructure Structure(string name) => Array.Find(Structures, s => s.Name == name);
        public ProcedureTool Tool(string name) => Array.Find(Tools, t => t.Name == name);
    }

    [Serializable]
    public sealed class ProcedureStructure
    {
        public string Name = "";
        /// <summary>organ, tube or sheet.</summary>
        public string Kind = "organ";
        /// <summary>What the centre line runs from and to, in words (for whoever writes the description).</summary>
        public string LineFrom = "", LineTo = "";
        /// <summary>Named lines on a sheet.</summary>
        public string[] Lines = Array.Empty<string>();
        /// <summary>A tube that bleeds or leaks when cut: needs a clip or tie on each side of a division.</summary>
        public bool NeedsClosure;
        /// <summary>A sheet whose division parts it (a ligament between two organs): divided, it must lie in two pieces or more
        /// (a sheet only opened along its lines, the peritoneum over Calot's triangle, is not).</summary>
        public bool Through;
        /// <summary>The tubes and sheets that must be divided before this structure is free to be bagged (its own name: it is cut off itself).</summary>
        public string[] Frees = Array.Empty<string>();
    }

    [Serializable]
    public sealed class ProcedureTool
    {
        public string Name = "";
        /// <summary>grasper, hook, sealer, scissors, clip_applier, stapler, loop_applier, bag, suction.</summary>
        public string Kind = "";
        public float DiameterMm = 5f;
    }
}
