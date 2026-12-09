using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Census v2 (-surgeo-census-depth 1): an occlusion-correct "which plain tissue meshes does the scope see". The runtime side: the
    /// candidates and their sample points, the request to the render pass (Surgeo.Runtime.HDRP CensusDepthPass, which reads the camera's
    /// depth buffer in a compute kernel, Resources/Surgeo/CensusDepth.compute), the results, and the event for the organs seen.
    ///
    /// API for the consumer (StaticSplatRenderer, to take a seen plain mesh onto the paper surface at once):
    ///   CensusDepth.PlainMeshSeen   event Action&lt;MeshRenderer, int&gt;: raised, on the main thread, for each plain tissue mesh with at least
    ///                               CensusDepth.MinSamples (3) of its sample points seen by the scope, each time a census result comes
    ///                               in (every 30 frames and at each step end). It is raised again at the next census until the mesh
    ///                               is no longer a plain tissue mesh (IsPlainTissueMesh false), so the handler must not mind a repeat.
    ///   CensusDepth.NoteConverted(MeshRenderer)   to be called by the consumer when it has put that mesh on the paper surface: the
    ///                               self-check logs how many were converted on demand in the step and after how many frames.
    /// </summary>
    public static partial class CensusDepth
    {
        public static readonly bool On = SurgeoCommandLine.RawValue("-surgeo-census-depth") == "1";
        public const int MinSamples = 3, SamplesPerMesh = 256, PointCap = 6000;

        public static event Action<MeshRenderer, int> PlainMeshSeen;

        // the request the pass takes
        public static volatile bool Pending;
        public static Camera Camera;
        public static Vector4[] Points = new Vector4[0];
        public static int Count;
        public static float MaskDiameter = 1.08f;      // share of the viewport height (Endoscope.MaskDiameter)
        public static int RequestFrame;
        /// <summary>Set by the HDRP assembly: makes sure the pass is in place for a camera.</summary>
        public static Action<Camera> EnsurePass;
        static Action<uint[], int> s_Done;
        static Action s_Fail;
        /// <summary>The dispatch never ran (marker left in the results): the depth test is unavailable for the rest of the run.</summary>
        public static bool Broken;
        static readonly List<(MeshRenderer mr, int first, int count)> s_Owners = new List<(MeshRenderer, int, int)>();
        static readonly Dictionary<MeshRenderer, Vector3[]> s_Local = new Dictionary<MeshRenderer, Vector3[]>();
        public static int Unreadable;

        /// <summary>0: the pixel row as projected; 1: flipped (H - row). Set by the self-test (the first census of the run).</summary>
        public static int Flip;
        /// <summary>0: the camera's depth buffer (depth plane); 1: HDRP's depth pyramid. Set by the self-test, which finds the source that reads the real depth.</summary>
        public static int Source;
        public static bool SelfTestDone, Suspect;
        /// <summary>Which depth source's dispatch ran at the last request (buffer, pyramid); the self-test picks among these.</summary>
        public static readonly bool[] SourceOk = { true, true };
        public static int SelfTestTries;
        /// <summary>Set by the pass: the projection's third row (linear eye depth = P23 / (z + P22)), for the diagnostics.</summary>
        public static float LinP22, LinP23;
        public static readonly string[] CombinationNames = { "depth buffer, as projected", "depth buffer, row flipped", "depth pyramid, as projected", "depth pyramid, row flipped" };

        /// <summary>
        /// The self-test: points on surfaces that are certainly drawn (and face the camera), tested both ways: the fraction that lie on the depth
        /// buffer visible surface (depth within 1.5 mm) as projected, and with the row flipped. The right mapping puts them on the surface, the wrong
        /// one almost never does. done(fraction as projected, fraction flipped, using): using is 0 or 1; both under 10 % sets Suspect.
        /// </summary>
        public const int SelfTestMin = 32;
        // -surgeo-census-selftest-consistent 1 (default 0): the self-test picks the reading (source x row mapping) with the fewest IMPOSSIBLE points:
        // seen in front of the visible surface (bit 0/1 set, bit 2/3 not), which a point on drawn tissue cannot be under the right reading; occluded
        // points are allowed. The old score (points ON the surface within the tolerance) counts occluded points against every reading: in runs I2-I5
        // (12-03) the lens faced a static surface about 18 mm away, in front of the world points, and the best reading scored 13.3 %, picked by
        // clearing the 10 % bar. Suspect when the best is over SelfImpossibleMax, its margin over the same source's other row mapping is under
        // SelfMarginMin, or fewer than SelfOnMin points lie on the surface. No compute change: the bits were already there.
        public static readonly bool s_SelfConsistent = SurgeoCommandLine.RawValue("-surgeo-census-selftest-consistent") == "1";
        const float SelfImpossibleMax = 0.10f, SelfMarginMin = 0.10f;
        const int SelfOnMin = 8;
        public static string SelfConsistentNote = "";
        public static bool RequestSelfTest(Camera cam, float maskDiameter, Vector3[] pts, Action<float[], int, string> done, Action fail = null)
        {
            if (!On || cam == null || Busy) return false;
            EnsurePass?.Invoke(cam);
            int n = Mathf.Min(pts.Length, 512);
            if (n < SelfTestMin) return false;      // too few known surfaces in view: not a test (tried again at the next census)
            if (Points.Length < PointCap) Points = new Vector4[PointCap];
            s_Owners.Clear();
            for (int i = 0; i < n; i++) Points[i] = new Vector4(pts[i].x, pts[i].y, pts[i].z, 1f);
            Count = n; Camera = cam; MaskDiameter = maskDiameter; RequestFrame = Time.frameCount;
            s_Fail = fail;
            s_Done = (res, count) =>
            {
                // the four readings: depth source x pixel row mapping; the best one is used when it puts at least 10 % of the known surface points on the surface
                var f = new float[4];
                for (int k = 0; k < 4; k++) { int c = 0; if (SourceOk[k >> 1]) for (int i = 0; i < n && i < count; i++) if ((res[(k >> 1) * 6 * n + i] & (4u << (k & 1))) != 0) c++; f[k] = SourceOk[k >> 1] ? c / (float)n : -1f; }
                int best = 0; for (int k = 1; k < 4; k++) if (f[k] > f[best]) best = k;
                Suspect = f[best] < 0.10f;
                if (s_SelfConsistent)
                {
                    // -surgeo-census-selftest-consistent 1: the reading with the fewest impossible points (seen in front of the visible surface)
                    var v = new float[4]; var on = new int[4];
                    best = -1;
                    for (int k = 0; k < 4; k++)
                    {
                        v[k] = 1f;
                        if (!SourceOk[k >> 1]) continue;
                        int seen = 0, bad = 0, tried = 0;
                        for (int i = 0; i < n && i < count; i++)
                        {
                            float px = BitConverter.Int32BitsToSingle((int)res[(k >> 1) * 6 * n + 3 * n + i]);
                            if (px < 0f) continue;
                            tried++;
                            uint b0 = res[(k >> 1) * 6 * n + i];
                            bool isSeen = (b0 & (1u << (k & 1))) != 0, isOn = (b0 & (4u << (k & 1))) != 0;
                            if (isOn) on[k]++;
                            if (isSeen) seen++;
                            if (isSeen && !isOn) bad++;
                        }
                        v[k] = tried > 0 ? bad / (float)tried : 1f;
                        if (best < 0 || v[k] < v[best]) best = k;
                    }
                    if (best < 0) best = 0;
                    float other = 1f;      // the same source with the other row mapping
                    int ko = best ^ 1;
                    if (SourceOk[ko >> 1]) other = v[ko];
                    Suspect = v[best] > SelfImpossibleMax || other - v[best] < SelfMarginMin || on[best] < SelfOnMin;
                    SelfConsistentNote = "impossible (seen in front of the visible surface): " + CombinationNames[0] + " " + (v[0] * 100f).ToString("0.0") + " %, " +
                        CombinationNames[1] + " " + (v[1] * 100f).ToString("0.0") + " %, " + CombinationNames[2] + " " + (v[2] * 100f).ToString("0.0") + " %, " +
                        CombinationNames[3] + " " + (v[3] * 100f).ToString("0.0") + " %; on the surface " + on[0] + " " + on[1] + " " + on[2] + " " + on[3] +
                        "; picked " + CombinationNames[best] + (Suspect ? " (suspect: over " + (SelfImpossibleMax * 100f).ToString("0") + " % impossible, under " +
                        (SelfMarginMin * 100f).ToString("0") + " points of margin over the other row mapping, or under " + SelfOnMin + " points on the surface)" : "");
                }
                if (!Suspect) { Source = best >> 1; Flip = best & 1; }
                SelfTestTries++;
                SelfTestDone = !Suspect || SelfTestTries >= 3;      // a suspect result is tried again at the next census, up to 3 times
                done?.Invoke(f, best, SelfTestDiagnostics(res, n));
            };
            s_InFlight = true; Pending = true;
            return true;
        }

        /// <summary>The raw numbers of the first test, for reading offline: the depth read per source (min, max, mean over the points that project on screen) and some sample points.</summary>
        static string SelfTestDiagnostics(uint[] res, int n)
        {
            var sb = new System.Text.StringBuilder();
            for (int src = 0; src < 2; src++)
            {
                float mn = float.MaxValue, mx = float.MinValue, sum = 0f; int c = 0, zeros = 0;
                for (int i = 0; i < n; i++)
                {
                    if (!SourceOk[src]) break;
                    float px = BitConverter.Int32BitsToSingle((int)res[src * 6 * n + 3 * n + i]);
                    if (px < 0f) continue;
                    float z = BitConverter.Int32BitsToSingle((int)res[src * 6 * n + n + i]);
                    mn = Mathf.Min(mn, z); mx = Mathf.Max(mx, z); sum += z; c++; if (z <= 0f) zeros++;
                }
                sb.Append(src == 0 ? "depth buffer" : "depth pyramid").Append(SourceOk[src] ? "" : " (dispatch did not run)").Append(": ").Append(c).Append(" points on screen, raw z min ").Append(c > 0 ? mn.ToString("0.#####") : "n/a").Append(" max ").Append(c > 0 ? mx.ToString("0.#####") : "n/a").Append(" mean ").Append(c > 0 ? (sum / c).ToString("0.#####") : "n/a").Append(", ").Append(zeros).Append(" of them 0; ");
            }
            sb.Append("P22 ").Append(LinP22.ToString("0.#####")).Append(" P23 ").Append(LinP23.ToString("0.#####")).Append("; samples (pixel x y, own eye depth, buffer z -> linear, pyramid z -> linear): ");
            int shown = 0;
            for (int i = 0; i < n && shown < 6; i += Mathf.Max(1, n / 6))
            {
                float px = BitConverter.Int32BitsToSingle((int)res[3 * n + i]), py = BitConverter.Int32BitsToSingle((int)res[4 * n + i]);
                if (px < 0f) continue;
                float w = BitConverter.Int32BitsToSingle((int)res[2 * n + i]), z0 = SourceOk[0] ? BitConverter.Int32BitsToSingle((int)res[n + i]) : float.NaN, z1 = SourceOk[1] ? BitConverter.Int32BitsToSingle((int)res[6 * n + n + i]) : float.NaN;
                float l0 = z0 + LinP22 != 0f ? LinP23 / (z0 + LinP22) : float.NaN, l1 = z1 + LinP22 != 0f ? LinP23 / (z1 + LinP22) : float.NaN;
                sb.Append("(").Append(px.ToString("0")).Append(" ").Append(py.ToString("0")).Append(", ").Append(w.ToString("0.0000")).Append(", ").Append(z0.ToString("0.#####")).Append("->").Append(l0.ToString("0.0000")).Append(", ").Append(z1.ToString("0.#####")).Append("->").Append(l1.ToString("0.0000")).Append(") ");
                shown++;
            }
            return sb.ToString();
        }

        public static bool Busy => Pending || s_InFlight;
        static bool s_InFlight;

        /// <summary>Up to SamplesPerMesh stratified vertices of the mesh (local space), cached; null when the mesh cannot be read.</summary>
        static Vector3[] LocalSamples(MeshRenderer mr)
        {
            if (s_Local.TryGetValue(mr, out Vector3[] have)) return have;
            var mf = mr.GetComponent<MeshFilter>();
            Vector3[] pts = null;
            if (mf != null && mf.sharedMesh != null && mf.sharedMesh.isReadable)
            {
                Vector3[] v = mf.sharedMesh.vertices;
                int n = Mathf.Min(SamplesPerMesh, v.Length);
                pts = new Vector3[n];
                for (int i = 0; i < n; i++) pts[i] = v[(int)((long)i * v.Length / n)];      // evenly through the vertex list: the stratification
            }
            else Unreadable++;
            s_Local[mr] = pts;
            return pts;
        }

        /// <summary>
        /// Asks the pass to test the sample points of these meshes against the camera's depth at its next frame; done(results per point, count)
        /// when read back. False when a request is in flight (or the pass cannot be set up). The points are capped (PointCap): the meshes
        /// nearest the camera first.
        /// </summary>
        public static bool Request(Camera cam, float maskDiameter, List<MeshRenderer> meshes, Action<Dictionary<MeshRenderer, int>> seen, Action fail = null)
        {
            if (!On || cam == null || Busy) return false;
            EnsurePass?.Invoke(cam);
            meshes.Sort((a, b) => (a.bounds.center - cam.transform.position).sqrMagnitude.CompareTo((b.bounds.center - cam.transform.position).sqrMagnitude));
            if (Points.Length < PointCap) Points = new Vector4[PointCap];
            s_Owners.Clear();
            int n = 0;
            foreach (MeshRenderer mr in meshes)
            {
                Vector3[] loc = LocalSamples(mr);
                if (loc == null || n + loc.Length > PointCap) continue;
                s_Owners.Add((mr, n, loc.Length));
                Transform t = mr.transform;
                for (int i = 0; i < loc.Length; i++) { Vector3 w = t.TransformPoint(loc[i]); Points[n++] = new Vector4(w.x, w.y, w.z, 1f); }
            }
            if (n == 0) { seen?.Invoke(new Dictionary<MeshRenderer, int>()); return true; }
            Count = n; Camera = cam; MaskDiameter = maskDiameter; RequestFrame = Time.frameCount;
            s_Fail = fail;
            s_Done = (res, count) =>
            {
                var d = new Dictionary<MeshRenderer, int>();
                foreach (var o in s_Owners)
                {
                    int c = 0;
                    if (SourceOk[Source]) for (int i = 0; i < o.count; i++) if (o.first + i < count && ((res[Source * 6 * count + o.first + i] >> Flip) & 1u) != 0) c++;      // a source whose kernel did not run reads as nothing seen
                    if (c > 0) d[o.mr] = c;
                }
                seen?.Invoke(d);
                foreach (var kv in d) if (kv.Value >= MinSamples && kv.Key != null) PlainMeshSeen?.Invoke(kv.Key, kv.Value);
            };
            s_InFlight = true; Pending = true;
            return true;
        }

        /// <summary>The pass has queued the test: it is waiting for the read back.</summary>
        public static void Queued() { Pending = false; }

        /// <summary>The read back: one result per point (0 or 1).</summary>
        public static void Deliver(uint[] results, int count)
        {
            s_InFlight = false;
            var d = s_Done; s_Done = null; s_Fail = null;
            d?.Invoke(results, count);
        }

        /// <summary>The read back still held the marker: the dispatch did not run. The depth test is Broken from now on.</summary>
        public static void DeliverSkipped() { Broken = true; Drop(); }

        /// <summary>The pass could not run (no compute, no camera): the request is dropped.</summary>
        public static void Drop()
        {
            Pending = false; s_InFlight = false; s_Done = null;
            var f = s_Fail; s_Fail = null;
            f?.Invoke();
        }

        // the consumer's report of conversions, for the self-check
        static readonly Dictionary<MeshRenderer, int> s_FirstSeen = new Dictionary<MeshRenderer, int>();
        public static int ConvertedCount, ConvertedFramesSum;
        public static void NoteFirstSeen(MeshRenderer mr) { if (mr != null && !s_FirstSeen.ContainsKey(mr)) s_FirstSeen[mr] = Time.frameCount; }
        public static void NoteConverted(MeshRenderer mr)
        {
            if (mr == null) return;
            ConvertedCount++;
            if (s_FirstSeen.TryGetValue(mr, out int f)) ConvertedFramesSum += Time.frameCount - f;
        }
    }
}
