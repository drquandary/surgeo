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
    public static class CensusDepth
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
        public static bool SelfTestDone, Suspect;

        /// <summary>
        /// The self-test: points on surfaces that are certainly drawn (and face the camera), tested both ways: the fraction that lie on the depth
        /// buffer visible surface (depth within 1.5 mm) as projected, and with the row flipped. The right mapping puts them on the surface, the wrong
        /// one almost never does. done(fraction as projected, fraction flipped, using): using is 0 or 1; both under 10 % sets Suspect.
        /// </summary>
        public const int SelfTestMin = 32;
        public static bool RequestSelfTest(Camera cam, float maskDiameter, Vector3[] pts, Action<float, float, int> done, Action fail = null)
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
                int a = 0, b = 0;
                for (int i = 0; i < n && i < count; i++) { if ((res[i] & 4u) != 0) a++; if ((res[i] & 8u) != 0) b++; }
                float fa = a / (float)n, fb = b / (float)n;
                Suspect = fa < 0.10f && fb < 0.10f;
                int use = fb > fa * 1.5f && fb >= 0.10f ? 1 : 0;
                if (!Suspect) Flip = use;
                SelfTestDone = true;
                done?.Invoke(fa, fb, use);
            };
            s_InFlight = true; Pending = true;
            return true;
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
                    for (int i = 0; i < o.count; i++) if (o.first + i < count && ((res[o.first + i] >> Flip) & 1u) != 0) c++;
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
