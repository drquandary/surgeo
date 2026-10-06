using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// The laparoscopic instruments and ports, built from shapes of revolution and jaws (<see cref="InstrumentMeshes"/>),
    /// each along its local +Z with the handle at the origin and the working point (<see cref="LapInstrument.Tip"/>) at
    /// the end of the shaft. Sizes are those of common instruments: 5 mm shafts 33 cm long with 18 mm jaws, a 10 mm 30
    /// degree laparoscope, 12 mm and 5 mm trocars (cannula with a valve head, the umbilical one with a gas tap), a
    /// Veress needle, an endoloop on its pusher and a retrieval bag on its introducer. The shafts are black insulated
    /// tubes with a steel collar at the jaws, as on real instruments; the jaws, the scope and the needle are steel.
    /// </summary>
    public static class LapInstrumentFactory
    {
        public const float ShaftStart = 0.10f, ShaftLength = 0.33f, ShaftRadius = 0.0025f;
        public const float JawLength = 0.018f, JawRadius = 0.0024f;
        const int Segments = 28;

        static string _folder;
        static readonly Dictionary<string, Material> _mats = new Dictionary<string, Material>();

        public static void Begin(string folder)
        {
            _folder = folder;
            _mats.Clear();
            SurgeoEditorUtil.EnsureFolder(folder + "/Instruments");
        }

        static Material Mat(string name, Color color, float metallic, float smoothness)
        {
            if (_mats.TryGetValue(name, out Material m)) return m;
            if (!SurgeoHdrpSetup.IsActive) { m = TissueMaterialLibrary.Room(metallic > 0.5f ? "Steel" : "Rubber"); _mats[name] = m; return m; }
            string path = _folder + "/Instruments/" + name + ".mat";
            m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m == null)
            {
                m = new Material(Shader.Find(HdrpMaterials.TissueShader)) { name = name };
                AssetDatabase.CreateAsset(m, path);
            }
            HdrpMaterials.InstrumentSteel(m, color, metallic, smoothness);
            _mats[name] = m;
            return m;
        }

        public static Material Steel => Mat("Lap_Steel", new Color(0.86f, 0.87f, 0.89f), 1f, 0.86f);
        public static Material Shaft => Mat("Lap_ShaftInsulation", new Color(0.018f, 0.018f, 0.021f), 0f, 0.62f);
        public static Material Handle => Mat("Lap_Handle", new Color(0.30f, 0.33f, 0.38f), 0f, 0.45f);
        public static Material HandleAccent => Mat("Lap_HandleAccent", new Color(0.05f, 0.25f, 0.55f), 0f, 0.5f);
        public static Material Cannula => Mat("Lap_Cannula", new Color(0.10f, 0.10f, 0.11f), 0f, 0.7f);
        public static Material PortHead => Mat("Lap_PortHead", new Color(0.55f, 0.57f, 0.60f), 0f, 0.5f);
        public static Material Seal => Mat("Lap_Seal", new Color(0.85f, 0.25f, 0.12f), 0f, 0.4f);
        public static Material Tubing => Mat("Lap_GasTubing", new Color(0.70f, 0.80f, 0.86f), 0f, 0.75f);
        public static Material Suture => Mat("Lap_PdsLoop", new Color(0.32f, 0.10f, 0.52f), 0f, 0.55f);
        public static Material Pusher => Mat("Lap_LoopPusher", new Color(0.85f, 0.86f, 0.84f), 0f, 0.6f);
        public static Material BagFilm => Mat("Lap_BagFilm", new Color(0.80f, 0.84f, 0.88f), 0f, 0.82f);
        public static Material SealerJaw => Mat("Lap_SealerJaw", new Color(0.12f, 0.12f, 0.13f), 0.3f, 0.6f);

        static Mesh Save(MeshData data, string name)
        {
            Mesh m = CoreConvert.ToUnityMesh(data);
            m.RecalculateNormals();
            m.RecalculateBounds();
            return SurgeoEditorUtil.SaveMeshAsset(m, _folder + "/Instruments", name);
        }

        static GameObject Piece(Transform parent, string name, Mesh mesh, Material mat, Vector3 local = default, Quaternion? rot = null)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = local;
            go.transform.localRotation = rot ?? Quaternion.identity;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = ShadowCastingMode.On;
            return go;
        }

        static MeshData Rod(float z0, float z1, float r, bool caps = true) => InstrumentMeshes.Lathe(new[] { new Vec2(z0, r), new Vec2(z1, r) }, Segments, caps, caps);

        /// <summary>A pistol handle behind the shaft (its front at z 0.1): body, grip, trigger ring and the rotation knob.</summary>
        static void BuildHandle(Transform root, string key, bool energy)
        {
            Piece(root, "Handle body", Save(InstrumentMeshes.Lathe(new[] { new Vec2(-0.03f, 0.009f), new Vec2(-0.02f, 0.013f), new Vec2(0.06f, 0.013f), new Vec2(0.075f, 0.008f) }, Segments, true, true, false, "handle"), key + "_HandleBody"), Handle);
            Piece(root, "Rotation knob", Save(InstrumentMeshes.Lathe(new[] { new Vec2(0.075f, 0.006f), new Vec2(0.078f, 0.011f), new Vec2(0.092f, 0.011f), new Vec2(0.097f, 0.004f), new Vec2(0.1f, 0.0032f) }, 12, true, true, false, "knob"), key + "_Knob"), HandleAccent);
            Piece(root, "Grip", Save(Rod(0f, 0.085f, 0.009f), key + "_Grip"), Handle, new Vector3(0f, -0.01f, 0f), Quaternion.Euler(105f, 0f, 0f));
            Piece(root, "Trigger", Save(Rod(0f, 0.06f, 0.006f), key + "_Trigger"), Handle, new Vector3(0f, -0.008f, 0.03f), Quaternion.Euler(80f, 0f, 0f));
            if (energy) Piece(root, "Cable", Save(Rod(0f, 0.25f, 0.0035f), key + "_Cable"), Tubing, new Vector3(0f, -0.075f, -0.015f), Quaternion.Euler(150f, 0f, 0f));
        }

        /// <summary>The black insulated shaft with its steel collar, from the handle to z = ShaftStart + ShaftLength.</summary>
        static void BuildShaft(Transform root, string key, float radius = ShaftRadius)
        {
            float end = ShaftStart + ShaftLength;
            Piece(root, "Shaft", Save(InstrumentMeshes.Lathe(new[] { new Vec2(ShaftStart, radius), new Vec2(end - 0.006f, radius) }, Segments, true, true, false, "shaft"), key + "_Shaft"), Shaft);
            Piece(root, "Collar", Save(InstrumentMeshes.Lathe(new[] { new Vec2(end - 0.006f, radius * 0.98f), new Vec2(end - 0.0005f, radius * 0.98f), new Vec2(end, radius * 0.8f) }, Segments, true, true, false, "collar"), key + "_Collar"), Steel);
        }

        static LapInstrument WithJaws(GameObject go, string key, LapTool tool, MeshData jawMesh, Material jawMat, float openDegrees, bool single, Material lowerMat = null)
        {
            Transform root = go.transform;
            float end = ShaftStart + ShaftLength;
            var hinge = new GameObject("Jaws").transform;
            hinge.SetParent(root, false);
            hinge.localPosition = new Vector3(0f, 0f, end);
            Mesh jm = Save(jawMesh, key + "_Jaw");
            Transform a = Piece(hinge, "Jaw A", jm, jawMat).transform;
            Transform b = Piece(hinge, "Jaw B", jm, lowerMat != null ? lowerMat : jawMat, Vector3.zero, Quaternion.Euler(0f, 0f, 180f)).transform;
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root, false);
            tip.localPosition = new Vector3(0f, 0f, end + JawLength * 0.5f);
            var inst = go.AddComponent<LapInstrument>();
            inst.Tool = tool;
            inst.Tip = tip;
            inst.JawA = a;
            inst.JawB = b;
            inst.JawOpenDegrees = openDegrees;
            inst.SingleAction = single;
            inst.ShaftRadius = ShaftRadius;
            return inst;
        }

        public static LapInstrument Grasper(string name)
        {
            var go = new GameObject(name);
            BuildHandle(go.transform, "Grasper", false);
            BuildShaft(go.transform, "Grasper");
            return WithJaws(go, "Grasper", LapTool.Grasper, InstrumentMeshes.Jaw(JawLength, JawRadius, 0.007f, 0f, 14, 20, "grasper jaw"), Steel, 26f, false);
        }

        public static LapInstrument Maryland(string name)
        {
            var go = new GameObject(name);
            BuildHandle(go.transform, "Maryland", true);
            BuildShaft(go.transform, "Maryland");
            return WithJaws(go, "Maryland", LapTool.Dissector, InstrumentMeshes.Jaw(JawLength, 0.0021f, 0.009f, 0.0045f, 14, 22, "maryland jaw"), Steel, 24f, false);
        }

        public static LapInstrument Scissors(string name)
        {
            var go = new GameObject(name);
            BuildHandle(go.transform, "Scissors", true);
            BuildShaft(go.transform, "Scissors");
            // Thin curved blades: a jaw flattened to a blade.
            MeshData blade = InstrumentMeshes.Jaw(0.016f, 0.0021f, 0.01f, 0.003f, 10, 20, "scissor blade");
            for (int i = 0; i < blade.VertexCount; i++) { Vec3 p = blade.Positions[i]; blade.Positions[i] = new Vec3(p.x, p.y * 0.45f, p.z); }
            return WithJaws(go, "Scissors", LapTool.Scissors, blade, Steel, 18f, false);
        }

        public static LapInstrument Sealer(string name)
        {
            var go = new GameObject(name);
            BuildHandle(go.transform, "Sealer", true);
            BuildShaft(go.transform, "Sealer");
            LapInstrument inst = WithJaws(go, "Sealer", LapTool.Sealer, InstrumentMeshes.Jaw(0.02f, 0.0025f, 0.005f, 0.0015f, 14, 20, "sealer jaw"), SealerJaw, 22f, true, Steel);
            return inst;
        }

        public static LapInstrument Suction(string name)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            Piece(root, "Handle", Save(InstrumentMeshes.Lathe(new[] { new Vec2(-0.02f, 0.008f), new Vec2(0.0f, 0.012f), new Vec2(0.08f, 0.012f), new Vec2(0.1f, 0.004f) }, Segments, true, true, false, "suction handle"), "Suction_Handle"), Handle);
            Piece(root, "Valve A", Save(Rod(0f, 0.03f, 0.005f), "Suction_Valve"), HandleAccent, new Vector3(0f, 0.012f, 0.02f), Quaternion.Euler(-90f, 0f, 0f));
            Piece(root, "Valve B", Save(Rod(0f, 0.03f, 0.005f), "Suction_Valve"), Seal, new Vector3(0f, 0.012f, 0.05f), Quaternion.Euler(-90f, 0f, 0f));
            float end = ShaftStart + ShaftLength;
            Piece(root, "Tube", Save(InstrumentMeshes.Tube(ShaftStart, end, ShaftRadius, ShaftRadius * 0.75f, Segments, "suction tube"), "Suction_Tube"), Steel);
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root, false);
            tip.localPosition = new Vector3(0f, 0f, end);
            var inst = go.AddComponent<LapInstrument>();
            inst.Tool = LapTool.Suction;
            inst.Tip = tip;
            inst.ShaftRadius = ShaftRadius;
            return inst;
        }

        /// <summary>An endoloop: a pre tied loop of violet PDS on a white pusher. The loop is a child (Loop) the script moves and closes.</summary>
        public static LapInstrument LoopApplier(string name, out Transform loop)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            float end = ShaftStart + ShaftLength;
            Piece(root, "Pusher", Save(InstrumentMeshes.Lathe(new[] { new Vec2(0f, 0.0035f), new Vec2(0.01f, 0.0035f), new Vec2(0.012f, 0.0022f), new Vec2(end, 0.0022f) }, 16, true, true, false, "pusher"), "Loop_Pusher"), Pusher);
            Piece(root, "Grip ring", Save(InstrumentMeshes.Lathe(new[] { new Vec2(-0.03f, 0.004f), new Vec2(0f, 0.004f) }, 16, true, true, false, "pusher end"), "Loop_PusherEnd"), Pusher);
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root, false);
            tip.localPosition = new Vector3(0f, 0f, end);
            var loopGo = new GameObject("Loop");
            loopGo.transform.SetParent(root, false);
            loopGo.transform.localPosition = new Vector3(0f, 0f, end + 0.012f);
            var ring = Piece(loopGo.transform, "Loop thread", Save(ProceduralMeshes.Torus(1f, 0.035f, 48, 6, "loop"), "Loop_Ring"), Suture);
            ring.transform.localScale = Vector3.one * 0.012f;
            ring.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            Piece(loopGo.transform, "Loop tail", Save(Rod(0f, 1f, 0.0004f), "Loop_Tail"), Suture, new Vector3(0f, 0f, -0.012f), Quaternion.identity).transform.localScale = new Vector3(1f, 1f, 0.012f);
            loop = loopGo.transform;
            var inst = go.AddComponent<LapInstrument>();
            inst.Tool = LapTool.LoopApplier;
            inst.Tip = tip;
            inst.ShaftRadius = 0.0022f;
            return inst;
        }

        /// <summary>A retrieval bag on its introducer (10 mm tube); the bag (Bag) is a child the script opens, fills and closes.</summary>
        public static LapInstrument BagIntroducer(string name, out Transform bag)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            float end = ShaftStart + ShaftLength;
            Piece(root, "Plunger", Save(InstrumentMeshes.Lathe(new[] { new Vec2(-0.04f, 0.012f), new Vec2(-0.035f, 0.012f), new Vec2(-0.035f, 0.003f), new Vec2(0.02f, 0.003f) }, Segments, true, true, false, "plunger"), "Bag_Plunger"), Handle);
            Piece(root, "Introducer", Save(InstrumentMeshes.Tube(0.02f, end, 0.005f, 0.0042f, Segments, "introducer"), "Bag_Introducer"), Pusher);
            Piece(root, "Finger grip", Save(InstrumentMeshes.Lathe(new[] { new Vec2(0.02f, 0.016f), new Vec2(0.03f, 0.016f) }, Segments, true, true, false, "finger grip"), "Bag_FingerGrip"), Handle);
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root, false);
            tip.localPosition = new Vector3(0f, 0f, end);
            var bagGo = new GameObject("Bag");
            bagGo.transform.SetParent(root, false);
            bagGo.transform.localPosition = new Vector3(0f, 0f, end);
            // The bag: a pouch 9 cm deep below a ring of 3.2 cm radius (both sides drawn: thin film).
            var profile = new List<Vec2>();
            for (int i = 0; i <= 12; i++)
            {
                float t = i / 12f;
                profile.Add(new Vec2(0.09f * t, 0.032f * Mathf.Sqrt(Mathf.Max(0f, 1f - Mathf.Pow(t, 3f))) + 0.0005f));
            }
            MeshData outside = InstrumentMeshes.Lathe(profile, 40, false, true, false, "bag");
            MeshData inside = InstrumentMeshes.Lathe(profile, 40, false, true, true, "bag inside");
            var pouch = Piece(bagGo.transform, "Pouch", Save(InstrumentMeshes.Combine("bag", outside, inside), "Bag_Pouch"), BagFilm, new Vector3(0f, -0.035f, 0.02f), Quaternion.Euler(90f, 0f, 0f));
            Piece(bagGo.transform, "Ring", Save(ProceduralMeshes.Torus(1f, 0.03f, 48, 6, "bag ring"), "Bag_Ring"), Steel, new Vector3(0f, -0.035f, 0.02f), Quaternion.Euler(0f, 0f, 0f)).transform.localScale = Vector3.one * 0.032f;
            bag = bagGo.transform;
            var inst = go.AddComponent<LapInstrument>();
            inst.Tool = LapTool.BagIntroducer;
            inst.Tip = tip;
            inst.ShaftRadius = 0.005f;
            return inst;
        }

        /// <summary>A Veress needle: hub with a gas tap, 12 cm needle; the blunt stylet (Stylet) springs out past the bevel.</summary>
        public static LapInstrument Veress(string name, out Transform stylet)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            Piece(root, "Hub", Save(InstrumentMeshes.Lathe(new[] { new Vec2(0f, 0.004f), new Vec2(0.004f, 0.007f), new Vec2(0.03f, 0.007f), new Vec2(0.036f, 0.0025f) }, Segments, true, true, false, "veress hub"), "Veress_Hub"), Steel);
            Piece(root, "Tap", Save(Rod(0f, 0.018f, 0.0025f), "Veress_Tap"), Seal, new Vector3(0f, 0.006f, 0.012f), Quaternion.Euler(-90f, 0f, 0f));
            Piece(root, "Needle", Save(InstrumentMeshes.Lathe(new[] { new Vec2(0.036f, 0.001f), new Vec2(0.154f, 0.001f), new Vec2(0.156f, 0.0004f) }, 12, true, true, false, "needle"), "Veress_Needle"), Steel);
            stylet = Piece(root, "Stylet", Save(InstrumentMeshes.Lathe(new[] { new Vec2(0.1f, 0.0007f), new Vec2(0.156f, 0.0007f), new Vec2(0.157f, 0.0003f) }, 10, true, true, false, "stylet"), "Veress_Stylet"), Steel).transform;
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root, false);
            tip.localPosition = new Vector3(0f, 0f, 0.156f);
            var inst = go.AddComponent<LapInstrument>();
            inst.Tool = LapTool.VeressNeedle;
            inst.Tip = tip;
            inst.ShaftRadius = 0.001f;
            return inst;
        }

        /// <summary>
        /// A trocar (diameter 0.012 or 0.005): the transform at the pivot, +Z into the abdomen; Body (cannula from the
        /// head down to InsideLength past the pivot, valve head outside) and Obturator (pointed inner rod with its cap).
        /// The 12 mm trocar has a gas tap.
        /// </summary>
        public static Trocar Port(string name, float diameter, float pivotDepth, bool gasTap)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            var body = new GameObject("Body").transform;
            body.SetParent(root, false);
            float inner = diameter * 0.5f + 0.0004f, outer = inner + (diameter > 0.008f ? 0.0012f : 0.0010f);
            const float inside = 0.04f;
            float top = -pivotDepth - 0.035f;
            string key = diameter > 0.008f ? "Trocar12" : "Trocar5";
            // Cannula: a tube from the head to the tip, the tip cut at an angle is drawn as a short bevel ring.
            Piece(body, "Cannula", Save(InstrumentMeshes.Tube(top, inside, outer, inner, 36, "cannula"), key + "_Cannula"), Cannula);
            Piece(body, "Cannula ribs", Save(InstrumentMeshes.Lathe(new[] { new Vec2(-pivotDepth - 0.01f, outer), new Vec2(-pivotDepth - 0.006f, outer + 0.0008f), new Vec2(-pivotDepth + 0.006f, outer + 0.0008f), new Vec2(-pivotDepth + 0.01f, outer) }, 36, false, false, false, "ribs"), key + "_Ribs"), Cannula);
            float headR = diameter > 0.008f ? 0.017f : 0.011f;
            Piece(body, "Valve head", Save(InstrumentMeshes.Lathe(new[] { new Vec2(top - 0.045f, inner + 0.001f), new Vec2(top - 0.045f, headR * 0.8f), new Vec2(top - 0.04f, headR), new Vec2(top - 0.004f, headR), new Vec2(top, outer + 0.002f) }, 36, true, true, false, "head"), key + "_Head"), PortHead);
            Piece(body, "Seal", Save(InstrumentMeshes.Annulus(top - 0.0452f, inner * 0.6f, headR * 0.78f, 36, false, "seal"), key + "_Seal"), Seal);
            if (gasTap)
            {
                Piece(body, "Gas tap", Save(Rod(0f, 0.022f, 0.0035f), key + "_Tap"), PortHead, new Vector3(headR * 0.9f, 0f, top - 0.02f), Quaternion.Euler(0f, 90f, 0f));
                Piece(body, "Tap lever", Save(Rod(0f, 0.016f, 0.0018f), key + "_Lever"), Seal, new Vector3(headR + 0.012f, 0f, top - 0.02f), Quaternion.Euler(-90f, 0f, 0f));
            }
            // Obturator: rod with a pointed (bladeless, conical) tip and a cap on the head.
            var obt = new GameObject("Obturator").transform;
            obt.SetParent(body, false);
            float rodR = inner - 0.0003f, tipZ = inside + 0.012f;
            Piece(obt, "Rod", Save(InstrumentMeshes.Lathe(new[] { new Vec2(top - 0.06f, rodR), new Vec2(inside, rodR), new Vec2(inside + 0.006f, rodR * 0.55f), new Vec2(tipZ, 0.0003f) }, 28, true, true, false, "obturator"), key + "_Obturator"), PortHead);
            Piece(obt, "Cap", Save(InstrumentMeshes.Lathe(new[] { new Vec2(top - 0.07f, headR * 0.6f), new Vec2(top - 0.065f, headR * 0.95f), new Vec2(top - 0.05f, headR * 0.95f), new Vec2(top - 0.047f, inner) }, 28, true, true, false, "cap"), key + "_ObturatorCap"), HandleAccent);
            var trocar = go.AddComponent<Trocar>();
            trocar.Label = name;
            trocar.Diameter = diameter;
            trocar.Body = body;
            trocar.Obturator = obt;
            trocar.InsideLength = inside;
            trocar.PivotDepth = pivotDepth;
            trocar.ObturatorTip = tipZ - inside;
            trocar.ObturatorLength = 0.25f;
            return trocar;
        }

        /// <summary>A scalpel for the skin incisions (handle and a number 11 blade), along +Z, the tip at Tip.</summary>
        public static LapInstrument Scalpel(string name)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            Piece(root, "Handle", Save(InstrumentMeshes.Lathe(new[] { new Vec2(0f, 0.004f), new Vec2(0.12f, 0.005f), new Vec2(0.125f, 0.003f) }, 6, true, true, false, "scalpel handle"), "Scalpel_Handle"), Steel);
            MeshData blade = InstrumentMeshes.Jaw(0.03f, 0.004f, 0.02f, 0f, 6, 12, "blade");
            for (int i = 0; i < blade.VertexCount; i++) { Vec3 p = blade.Positions[i]; blade.Positions[i] = new Vec3(p.x * 0.12f, p.y * 1.4f, p.z); }
            Piece(root, "Blade", Save(blade, "Scalpel_Blade"), Steel, new Vector3(0f, -0.002f, 0.125f));
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root, false);
            tip.localPosition = new Vector3(0f, 0f, 0.155f);
            var inst = go.AddComponent<LapInstrument>();
            inst.Tool = LapTool.Scalpel;
            inst.Tip = tip;
            return inst;
        }

        public static Material Titanium => Mat("Lap_TitaniumClip", new Color(0.72f, 0.70f, 0.66f), 1f, 0.78f);

        /// <summary>
        /// An L hook electrode (monopolar, 5 mm): the insulated shaft, then 9 mm of bare wire bent at a right angle
        /// (4 mm), on a pencil grip with its cable. The working point (Tip) is the bend; the hook opens towards local +y.
        /// </summary>
        public static LapInstrument Hook(string name)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            Piece(root, "Grip", Save(InstrumentMeshes.Lathe(new[] { new Vec2(-0.02f, 0.006f), new Vec2(0f, 0.009f), new Vec2(0.085f, 0.009f), new Vec2(0.1f, 0.004f) }, Segments, true, true, false, "hook grip"), "Hook_Grip"), Handle);
            Piece(root, "Button", Save(Rod(0f, 0.012f, 0.003f), "Hook_Button"), Seal, new Vector3(0f, 0.008f, 0.04f), Quaternion.Euler(-90f, 0f, 0f));
            Piece(root, "Cable", Save(Rod(0f, 0.25f, 0.0035f), "Hook_Cable"), Tubing, new Vector3(0f, 0f, -0.02f), Quaternion.Euler(180f, 0f, 0f));
            BuildShaft(root, "Hook");
            float end = ShaftStart + ShaftLength;
            // The bare wire: straight out of the shaft, then the hook bent up (local +y).
            Piece(root, "Wire", Save(Rod(end - 0.001f, end + 0.009f, 0.0006f), "Hook_Wire"), Steel);
            Piece(root, "Hook", Save(Rod(0f, 0.004f, 0.0006f), "Hook_Bend"), Steel, new Vector3(0f, 0f, end + 0.009f), Quaternion.Euler(-90f, 0f, 0f));
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root, false);
            tip.localPosition = new Vector3(0f, 0.0015f, end + 0.009f);
            var inst = go.AddComponent<LapInstrument>();
            inst.Tool = LapTool.Hook;
            inst.Tip = tip;
            inst.ShaftRadius = ShaftRadius;
            return inst;
        }

        /// <summary>
        /// A titanium ligating clip (medium large): two bars 9 mm long joined at the heel, open; local z is the vessel's
        /// axis, local y the closing direction, the bars along local x. Returns the clip; barA and barB are its jaws.
        /// </summary>
        public static Transform Clip(string name, out Transform barA, out Transform barB)
        {
            var go = new GameObject(name);
            Transform root = go.transform;
            Mesh bar = Save(InstrumentMeshes.Lathe(new[] { new Vec2(-0.0045f, 0.0003f), new Vec2(0.0045f, 0.0003f) }, 8, true, true, false, "clip bar"), "Clip_Bar");
            Quaternion along = Quaternion.Euler(0f, 90f, 0f); // the lathe's z along local x
            barA = Piece(root, "Bar A", bar, Titanium, new Vector3(0f, 0.002f, 0f), along).transform;
            barB = Piece(root, "Bar B", bar, Titanium, new Vector3(0f, -0.002f, 0f), along).transform;
            Piece(root, "Heel", Save(Rod(-0.002f, 0.002f, 0.0003f), "Clip_Heel"), Titanium, new Vector3(-0.0045f, 0f, 0f), Quaternion.Euler(90f, 0f, 0f));
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>()) r.shadowCastingMode = ShadowCastingMode.Off;
            return root;
        }

        /// <summary>
        /// A clip applier (10 mm): pistol handle, 10 mm shaft, two short jaws holding a clip (Clip, a child at the jaws,
        /// <see cref="Clip"/>) across the jaws' opening; the script closes the clip on the tissue and lets a copy stay.
        /// </summary>
        public static LapInstrument ClipApplier(string name, out Transform clip, out Transform barA, out Transform barB)
        {
            var go = new GameObject(name);
            BuildHandle(go.transform, "ClipApplier", false);
            BuildShaft(go.transform, "ClipApplier", 0.005f);
            LapInstrument inst = WithJaws(go, "ClipApplier", LapTool.ClipApplier, InstrumentMeshes.Jaw(0.012f, 0.0035f, 0.004f, 0f, 12, 16, "clip applier jaw"), Steel, 14f, false);
            inst.ShaftRadius = 0.005f;
            clip = Clip("Clip", out barA, out barB);
            clip.SetParent(inst.Tip, false);
            // The clip's bars lie along the jaws (the vessel goes across them): its local x along the shaft.
            clip.localPosition = new Vector3(0f, 0f, 0.002f);
            clip.localRotation = Quaternion.Euler(0f, -90f, 0f);
            return inst;
        }
    }
}
