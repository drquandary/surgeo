using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using Surgeo.Core.Deformable;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Records a research session: tracked and physical hand poses (wrist and five tips), hand contacts, grasp
    /// events, tool poses and scalpel sweeps, cut events, topology changes, a deformation summary per soft body,
    /// markers and free events. One row per record with a type column; CSV and JSON (array of records) are
    /// streamed to Application.persistentDataPath/SurgeoLogs/&lt;session&gt;_&lt;timestamp&gt;.csv|json.
    /// Samples are taken in FixedUpdate at <see cref="SampleRate"/>; events are recorded when they happen.
    /// </summary>
    public class ResearchSessionLogger : MonoBehaviour
    {
        public bool LogHands = true, LogContacts = true, LogGrasps = true, LogTools = true, LogCuts = true, LogTopology = true, LogDeformation = true;
        [Tooltip("Samples per second for poses, contacts and tools.")]
        public float SampleRate = 30f;
        [Tooltip("Samples per second for the deformation summary (costs a pass over every particle and constraint).")]
        public float DeformationSampleRate = 5f;
        public string SessionName = "session";
        public bool AutoBeginOnStart = false;
        [Tooltip("Seconds between disk flushes.")]
        public float FlushInterval = 5f;
        [Tooltip("Seconds between scans for new soft bodies and cuttables to subscribe to.")]
        public float RescanInterval = 2f;

        struct Record
        {
            public float T;
            public string Type;
            public string Category;
            public string Subject;
            public Vector3 P;
            public Quaternion Q;
            public float V0, V1, V2, V3;
            public string Message;
        }

        const string CsvHeader = "time,type,category,subject,px,py,pz,qx,qy,qz,qw,v0,v1,v2,v3,message";

        readonly List<Record> _pending = new List<Record>(4096);
        readonly StringBuilder _sb = new StringBuilder(64 * 1024);
        readonly HashSet<CuttableObject> _cutSubscribed = new HashSet<CuttableObject>();
        readonly HashSet<SoftBodyObject> _topoSubscribed = new HashSet<SoftBodyObject>();
        readonly List<CuttableObject> _cutList = new List<CuttableObject>(16);
        readonly List<SoftBodyObject> _topoList = new List<SoftBodyObject>(16);
        readonly List<Action<CutEvent>> _cutHandlers = new List<Action<CutEvent>>(16);
        readonly List<Action<SoftBodyObject>> _topoHandlers = new List<Action<SoftBodyObject>>(16);
        StreamWriter _csv;
        StreamWriter _json;
        bool _jsonFirst = true;
        float _sampleAccum;
        float _deformAccum;
        float _nextFlush;
        float _nextRescan;
        string _dir;
        bool _grabSubscribed;

        public bool IsRunning { get; private set; }
        public string CsvPath { get; private set; }
        public string JsonPath { get; private set; }
        public int RecordCount { get; private set; }
        public float SessionStartTime { get; private set; }

        void Start()
        {
            if (AutoBeginOnStart) BeginSession(SessionName);
        }

        void OnDestroy()
        {
            if (IsRunning) EndSession();
        }

        void OnApplicationQuit()
        {
            if (IsRunning) EndSession();
        }

        // ------------------------------------------------------------------ session control

        public void BeginSession(string name)
        {
            if (IsRunning) EndSession();
            SessionName = string.IsNullOrEmpty(name) ? "session" : name;
            _dir = Path.Combine(Application.persistentDataPath, "SurgeoLogs");
            try { Directory.CreateDirectory(_dir); }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Could not create log directory: " + e.Message); }
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string safe = Sanitize(SessionName);
            CsvPath = Path.Combine(_dir, safe + "_" + stamp + ".csv");
            JsonPath = Path.Combine(_dir, safe + "_" + stamp + ".json");
            OpenWriters();
            SessionStartTime = Time.time;
            RecordCount = 0;
            _sampleAccum = 0f;
            _deformAccum = 0f;
            _nextFlush = Time.unscaledTime + FlushInterval;
            _nextRescan = 0f;
            IsRunning = true;
            Subscribe();
            Add("session", "begin", SessionName, Vector3.zero, Quaternion.identity, Time.time, 0f, 0f, 0f, Application.platform.ToString());
            Debug.Log("[Surgeo] Research session '" + SessionName + "' started: " + CsvPath);
        }

        public void EndSession()
        {
            if (!IsRunning) return;
            Add("session", "end", SessionName, Vector3.zero, Quaternion.identity, Time.time - SessionStartTime, RecordCount, 0f, 0f, null);
            Unsubscribe();
            Flush();
            CloseWriters();
            IsRunning = false;
            Debug.Log("[Surgeo] Research session '" + SessionName + "' ended, " + RecordCount + " records: " + CsvPath);
        }

        /// <summary>Completion time marker, for example Mark("incision").</summary>
        public void Mark(string label)
        {
            Add("mark", label, null, Vector3.zero, Quaternion.identity, Time.time - SessionStartTime, 0f, 0f, 0f, null);
        }

        public void LogEvent(string category, string message, Vector3 position = default)
        {
            Add("event", category, null, position, Quaternion.identity, 0f, 0f, 0f, 0f, message);
        }

        /// <summary>Writes pending records to the CSV file and returns its path (opens the files when no session runs).</summary>
        public string ExportCsv()
        {
            EnsureWriters();
            Flush();
            if (_csv != null) _csv.Flush();
            return CsvPath;
        }

        /// <summary>Writes pending records to the JSON file and returns its path. The array is closed by EndSession.</summary>
        public string ExportJson()
        {
            EnsureWriters();
            Flush();
            if (_json != null) _json.Flush();
            return JsonPath;
        }

        // ------------------------------------------------------------------ sampling

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!IsRunning) return;
                float dt = Time.fixedDeltaTime;
                _sampleAccum += dt;
                _deformAccum += dt;
                float interval = SampleRate > 0f ? 1f / SampleRate : 1f;
                if (_sampleAccum >= interval)
                {
                    _sampleAccum -= interval;
                    if (_sampleAccum > interval) _sampleAccum = 0f;
                    Sample();
                }
                float dInterval = DeformationSampleRate > 0f ? 1f / DeformationSampleRate : 1f;
                if (LogDeformation && _deformAccum >= dInterval)
                {
                    _deformAccum -= dInterval;
                    if (_deformAccum > dInterval) _deformAccum = 0f;
                    SampleDeformation();
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ResearchSessionLogger FixedUpdate", fcStart); }
        }

        void Update()
        {
            if (!IsRunning) return;
            if (Time.unscaledTime >= _nextRescan)
            {
                _nextRescan = Time.unscaledTime + RescanInterval;
                Subscribe();
            }
            if (Time.unscaledTime >= _nextFlush || _pending.Count > 8192)
            {
                _nextFlush = Time.unscaledTime + FlushInterval;
                Flush();
            }
        }

        void Sample()
        {
            if (LogHands || LogContacts)
            {
                var hands = PhysicsHand.All;
                for (int h = 0; h < hands.Count; h++)
                {
                    PhysicsHand hand = hands[h];
                    if (hand == null) continue;
                    if (LogHands) SampleHand(hand);
                    if (LogContacts && hand.Contacts != null) SampleContacts(hand);
                }
            }
            if (LogTools)
            {
                var tools = SurgicalTool.All;
                for (int i = 0; i < tools.Count; i++) SampleTool(tools[i]);
            }
        }

        void SampleHand(PhysicsHand hand)
        {
            string side = hand.Handedness == Handedness.Left ? "L" : "R";
            HandTrackingData t = hand.Tracked;
            float tracking = hand.IsTracking ? 1f : 0f;
            if (t.Joints != null)
            {
                Add("hand", "tracked", side + ".wrist", t.Wrist.position, t.Wrist.rotation, tracking, t.Confidence, t.PinchStrengthIndex, t.Scale, null);
                for (int f = 0; f < HandTrackingData.FingerCount; f++)
                {
                    Pose tip = t.Joints[(int)HandJointLayout.Tip((FingerId)f)];
                    float curl = t.FingerCurl != null ? t.FingerCurl[f] : 0f;
                    Add("hand", "tracked", side + "." + HandJointLayout.FingerNames[f].ToLowerInvariant(), tip.position, tip.rotation, curl, tracking, 0f, 0f, null);
                }
            }
            if (hand.IsBuilt && hand.WristBody != null)
            {
                Add("hand", "physical", side + ".wrist", hand.WristBody.position, hand.WristBody.rotation, hand.GripStrength, tracking, hand.SnapCount, 0f, null);
                for (int f = 0; f < HandTrackingData.FingerCount; f++)
                {
                    Transform tip = hand.FingerTip((FingerId)f);
                    if (tip == null) continue;
                    PhysicsFinger finger = hand.Fingers != null && f < hand.Fingers.Length ? hand.Fingers[f] : null;
                    float curl = finger != null ? finger.Curl : 0f;
                    float contact = finger != null && finger.InContact ? 1f : 0f;
                    Add("hand", "physical", side + "." + HandJointLayout.FingerNames[f].ToLowerInvariant(), tip.position, tip.rotation, curl, contact, 0f, 0f, null);
                }
            }
        }

        void SampleContacts(PhysicsHand hand)
        {
            string side = hand.Handedness == Handedness.Left ? "L" : "R";
            var list = hand.Contacts.Current;
            for (int i = 0; i < list.Count; i++)
            {
                HandContactTracker.Contact c = list[i];
                if (c.Other == null) continue;
                string subject = c.IsPalm ? side + ".palm" : side + "." + HandJointLayout.FingerNames[(int)c.Finger].ToLowerInvariant();
                Add("contact", side, subject, c.Point, new Quaternion(c.Normal.x, c.Normal.y, c.Normal.z, 0f), c.Impulse, c.Duration, c.OtherBody != null ? 1f : 0f, 0f, c.Other.name);
            }
        }

        void SampleTool(SurgicalTool tool)
        {
            if (tool == null) return;
            Vector3 p = tool.Body != null ? tool.Body.position : tool.transform.position;
            Quaternion q = tool.Body != null ? tool.Body.rotation : tool.transform.rotation;
            float held = tool.IsHeld ? 1f : 0f;
            string holder = tool.Holder != null ? (tool.Holder.Handedness == Handedness.Left ? "L" : "R") : null;
            if (tool is ScalpelTool scalpel)
            {
                Add("tool", "scalpel", tool.name, p, q, held, scalpel.ContactForce, scalpel.Penetration, tool.ToolId, holder);
                if (scalpel.TouchingCuttable || scalpel.GatesPassed)
                {
                    BladeSweep s = scalpel.LastSweep;
                    Add("sweep", scalpel.GatesPassed ? "cutting" : "touching", tool.name,
                        CoreConvert.ToVector3(s.Tip1), new Quaternion(s.Base1.x, s.Base1.y, s.Base1.z, 0f),
                        s.Speed, s.Force, scalpel.Penetration, tool.ToolId, Format(CoreConvert.ToVector3(s.Normal)));
                }
            }
            else if (tool is ForcepsTool forceps)
            {
                string gripped = forceps.GrippedRigid != null ? forceps.GrippedRigid.name : (forceps.GrippedSoft != null ? forceps.GrippedSoft.name : null);
                Add("tool", "forceps", tool.name, p, q, held, forceps.Squeeze, forceps.IsGripping ? 1f : 0f, forceps.EstimatedForce, gripped ?? holder);
            }
            else if (tool is ProbeTool probe)
            {
                Add("tool", "probe", tool.name, p, q, held, probe.ContactForce, probe.ContactCount, tool.ToolId, holder);
            }
            else
            {
                Add("tool", tool.Kind.ToString().ToLowerInvariant(), tool.name, p, q, held, 0f, 0f, tool.ToolId, holder);
            }
        }

        void SampleDeformation()
        {
            var bodies = SoftBodyLookup.Bodies;
            for (int i = 0; i < bodies.Count; i++)
            {
                SoftBodyObject body = bodies[i];
                if (body == null || !body.IsReady || body.State == null) continue;
                SoftBodyState state = body.State;
                if (state.Positions == null || state.RestPositions == null) continue;
                int n = Mathf.Min(state.ParticleCount, Mathf.Min(state.Positions.Length, state.RestPositions.Length));
                if (n == 0) continue;
                float simScale = body.SimToWorld.lossyScale.x;
                double sum = 0.0;
                float max = 0f;
                for (int k = 0; k < n; k++)
                {
                    float d = Surgeo.Core.Vec3.Distance(state.Positions[k], state.RestPositions[k]);
                    sum += d;
                    if (d > max) max = d;
                }
                float mean = (float)(sum / n) * simScale;
                float strain = XPBDSolverCore.MaxStrain(state);
                Add("deform", body.Sleeping ? "sleeping" : "active", body.name, body.WorldBounds.center, Quaternion.identity, mean, max * simScale, strain, n, null);
            }
        }

        // ------------------------------------------------------------------ events

        void Subscribe()
        {
            if (LogGrasps && !_grabSubscribed)
            {
                GrabEvents.OnGrabbed += OnGrabbed;
                GrabEvents.OnReleased += OnReleased;
                _grabSubscribed = true;
            }
            if (LogCuts)
            {
                var cuttables = SoftBodyLookup.Cuttables;
                for (int i = 0; i < cuttables.Count; i++)
                {
                    CuttableObject c = cuttables[i];
                    if (c == null || _cutSubscribed.Contains(c)) continue;
                    CuttableObject captured = c;
                    Action<CutEvent> handler = e => OnCut(captured, e);
                    c.Cut += handler;
                    _cutSubscribed.Add(c);
                    _cutList.Add(c);
                    _cutHandlers.Add(handler);
                }
                var tools = SurgicalTool.All;
                for (int i = 0; i < tools.Count; i++)
                {
                    if (tools[i] is ScalpelTool scalpel && !_scalpels.Contains(scalpel))
                    {
                        scalpel.Cut += OnScalpelCut;
                        _scalpels.Add(scalpel);
                    }
                }
            }
            if (LogTopology)
            {
                var bodies = SoftBodyLookup.Bodies;
                for (int i = 0; i < bodies.Count; i++)
                {
                    SoftBodyObject b = bodies[i];
                    if (b == null || _topoSubscribed.Contains(b)) continue;
                    Action<SoftBodyObject> handler = OnTopologyChanged;
                    b.TopologyChanged += handler;
                    _topoSubscribed.Add(b);
                    _topoList.Add(b);
                    _topoHandlers.Add(handler);
                }
            }
        }

        readonly List<ScalpelTool> _scalpels = new List<ScalpelTool>(4);

        void Unsubscribe()
        {
            if (_grabSubscribed)
            {
                GrabEvents.OnGrabbed -= OnGrabbed;
                GrabEvents.OnReleased -= OnReleased;
                _grabSubscribed = false;
            }
            for (int i = 0; i < _cutList.Count; i++)
            {
                if (_cutList[i] != null) _cutList[i].Cut -= _cutHandlers[i];
            }
            _cutList.Clear(); _cutHandlers.Clear(); _cutSubscribed.Clear();
            for (int i = 0; i < _scalpels.Count; i++) if (_scalpels[i] != null) _scalpels[i].Cut -= OnScalpelCut;
            _scalpels.Clear();
            for (int i = 0; i < _topoList.Count; i++)
            {
                if (_topoList[i] != null) _topoList[i].TopologyChanged -= _topoHandlers[i];
            }
            _topoList.Clear(); _topoHandlers.Clear(); _topoSubscribed.Clear();
        }

        void OnGrabbed(PhysicsHand hand, GameObject target, GraspType type)
        {
            string side = hand != null ? (hand.Handedness == Handedness.Left ? "L" : "R") : "?";
            Vector3 p = hand != null ? hand.PalmCenter : Vector3.zero;
            float grip = hand != null ? hand.GripStrength : 0f;
            Add("grasp", "grabbed", side, p, Quaternion.identity, (int)type, grip, 0f, 0f, target != null ? target.name : null);
        }

        void OnReleased(PhysicsHand hand, GameObject target, GraspType type)
        {
            string side = hand != null ? (hand.Handedness == Handedness.Left ? "L" : "R") : "?";
            Vector3 p = hand != null ? hand.PalmCenter : Vector3.zero;
            float reason = hand != null && hand.GrabConstraint != null ? (int)hand.GrabConstraint.LastReleaseReason : -1;
            Add("grasp", "released", side, p, Quaternion.identity, (int)type, reason, 0f, 0f, target != null ? target.name : null);
        }

        void OnCut(CuttableObject source, CutEvent e)
        {
            AddCut("cut", source != null ? source.name : (e.Body != null ? e.Body.name : "?"), e);
        }

        void OnScalpelCut(CutEvent e)
        {
            AddCut("scalpel_cut", e.Body != null ? e.Body.name : "?", e);
        }

        void AddCut(string type, string subject, CutEvent e)
        {
            Vector3 first = Vector3.zero, last = Vector3.zero;
            float length = 0f;
            if (e.Polyline != null && e.Polyline.Length > 0)
            {
                first = e.Polyline[0];
                last = e.Polyline[e.Polyline.Length - 1];
                for (int i = 1; i < e.Polyline.Length; i++) length += Vector3.Distance(e.Polyline[i - 1], e.Polyline[i]);
            }
            string msg = "tool " + e.ToolId + " components " + e.ComponentsAfter + " length " + length.ToString("0.####", CultureInfo.InvariantCulture);
            Add(type, "tool" + e.ToolId, subject, first, new Quaternion(last.x, last.y, last.z, 0f), e.TrianglesCut, e.NewParticles, e.Force, e.Speed, msg);
        }

        void OnTopologyChanged(SoftBodyObject body)
        {
            if (body == null) return;
            SoftBodyState s = body.State;
            float particles = s != null ? s.ParticleCount : 0f;
            float tris = s != null && s.Surface != null ? s.Surface.AliveTriangleCount : 0f;
            float version = s != null ? s.TopologyVersion : 0f;
            Add("topology", "changed", body.name, body.WorldBounds.center, Quaternion.identity, particles, tris, version, 0f, null);
        }

        // ------------------------------------------------------------------ storage

        void Add(string type, string category, string subject, Vector3 p, Quaternion q, float v0, float v1, float v2, float v3, string message)
        {
            _pending.Add(new Record
            {
                T = Time.time - SessionStartTime,
                Type = type, Category = category, Subject = subject,
                P = p, Q = q, V0 = v0, V1 = v1, V2 = v2, V3 = v3,
                Message = message
            });
            RecordCount++;
        }

        void EnsureWriters()
        {
            if (_csv != null || _json != null) return;
            if (string.IsNullOrEmpty(CsvPath))
            {
                _dir = Path.Combine(Application.persistentDataPath, "SurgeoLogs");
                try { Directory.CreateDirectory(_dir); } catch (Exception) { }
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                CsvPath = Path.Combine(_dir, Sanitize(SessionName) + "_" + stamp + ".csv");
                JsonPath = Path.Combine(_dir, Sanitize(SessionName) + "_" + stamp + ".json");
            }
            OpenWriters();
        }

        void OpenWriters()
        {
            CloseWriters();
            try
            {
                _csv = new StreamWriter(CsvPath, false, new UTF8Encoding(false));
                _csv.WriteLine(CsvHeader);
                _json = new StreamWriter(JsonPath, false, new UTF8Encoding(false));
                _json.Write("[\n");
                _jsonFirst = true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Surgeo] Could not open log files: " + e.Message);
                _csv = null;
                _json = null;
            }
        }

        void CloseWriters()
        {
            if (_csv != null) { try { _csv.Flush(); _csv.Dispose(); } catch (Exception) { } _csv = null; }
            if (_json != null) { try { _json.Write("\n]\n"); _json.Flush(); _json.Dispose(); } catch (Exception) { } _json = null; }
        }

        /// <summary>Writes pending records to both files.</summary>
        public void Flush()
        {
            if (_pending.Count == 0) return;
            if (_csv == null && _json == null) { EnsureWriters(); if (_csv == null && _json == null) return; }
            try
            {
                if (_csv != null)
                {
                    _sb.Clear();
                    for (int i = 0; i < _pending.Count; i++) AppendCsv(_sb, _pending[i]);
                    _csv.Write(_sb.ToString());
                }
                if (_json != null)
                {
                    _sb.Clear();
                    for (int i = 0; i < _pending.Count; i++)
                    {
                        if (!_jsonFirst) _sb.Append(",\n");
                        _jsonFirst = false;
                        AppendJson(_sb, _pending[i]);
                    }
                    _json.Write(_sb.ToString());
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Surgeo] Log write failed: " + e.Message);
            }
            _pending.Clear();
        }

        static void AppendCsv(StringBuilder sb, in Record r)
        {
            Num(sb, r.T); sb.Append(',');
            sb.Append(r.Type ?? ""); sb.Append(',');
            CsvText(sb, r.Category); sb.Append(',');
            CsvText(sb, r.Subject); sb.Append(',');
            Num(sb, r.P.x); sb.Append(','); Num(sb, r.P.y); sb.Append(','); Num(sb, r.P.z); sb.Append(',');
            Num(sb, r.Q.x); sb.Append(','); Num(sb, r.Q.y); sb.Append(','); Num(sb, r.Q.z); sb.Append(','); Num(sb, r.Q.w); sb.Append(',');
            Num(sb, r.V0); sb.Append(','); Num(sb, r.V1); sb.Append(','); Num(sb, r.V2); sb.Append(','); Num(sb, r.V3); sb.Append(',');
            CsvText(sb, r.Message);
            sb.Append('\n');
        }

        static void AppendJson(StringBuilder sb, in Record r)
        {
            sb.Append("{\"t\":"); Num(sb, r.T);
            sb.Append(",\"type\":"); JsonText(sb, r.Type);
            sb.Append(",\"cat\":"); JsonText(sb, r.Category);
            sb.Append(",\"subj\":"); JsonText(sb, r.Subject);
            sb.Append(",\"p\":["); Num(sb, r.P.x); sb.Append(','); Num(sb, r.P.y); sb.Append(','); Num(sb, r.P.z); sb.Append(']');
            sb.Append(",\"q\":["); Num(sb, r.Q.x); sb.Append(','); Num(sb, r.Q.y); sb.Append(','); Num(sb, r.Q.z); sb.Append(','); Num(sb, r.Q.w); sb.Append(']');
            sb.Append(",\"v\":["); Num(sb, r.V0); sb.Append(','); Num(sb, r.V1); sb.Append(','); Num(sb, r.V2); sb.Append(','); Num(sb, r.V3); sb.Append(']');
            sb.Append(",\"msg\":"); JsonText(sb, r.Message);
            sb.Append('}');
        }

        static void Num(StringBuilder sb, float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) { sb.Append('0'); return; }
            sb.Append(v.ToString("0.#####", CultureInfo.InvariantCulture));
        }

        static void CsvText(StringBuilder sb, string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            bool quote = s.IndexOf(',') >= 0 || s.IndexOf('"') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0;
            if (!quote) { sb.Append(s); return; }
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"') sb.Append("\"\"");
                else if (c == '\n' || c == '\r') sb.Append(' ');
                else sb.Append(c);
            }
            sb.Append('"');
        }

        static void JsonText(StringBuilder sb, string s)
        {
            if (s == null) { sb.Append("null"); return; }
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) { sb.Append("\\u"); sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); }
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        static string Format(Vector3 v)
        {
            return v.x.ToString("0.###", CultureInfo.InvariantCulture) + " " + v.y.ToString("0.###", CultureInfo.InvariantCulture) + " " + v.z.ToString("0.###", CultureInfo.InvariantCulture);
        }

        static string Sanitize(string name)
        {
            var sb = new StringBuilder(name.Length);
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool bad = c == ' ';
                for (int k = 0; k < invalid.Length && !bad; k++) bad = invalid[k] == c;
                sb.Append(bad ? '_' : c);
            }
            return sb.Length > 0 ? sb.ToString() : "session";
        }
    }
}
