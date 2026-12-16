using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-world-snapshot-dir PATH" (default off): at the start and the end of each step of a played description,
    /// the world as it is is written to PATH, for offline checks (Tools/Regress/authored_check.py --snapshots PATH):
    ///   PATH/NN_slug_start|end/meta.json   step, title, time, the world's organ names, the data tissues, the tools (pivot,
    ///                                     axis, up, tip, jaw, shaft and working-end capsules, port, what they hold), the holds,
    ///                                     the static meshes' files (below) and the pinned rest points of the data tissues;
    ///   .../particles.f32 (n x 3 float32, world m) and organ.i32 (n int32: the organ's index, or -1 - index for a particle the
    ///                                     world skips: pinned, of the lining, cut loose or bagged), the latest position readback
    ///                                     (a fresh one is waited for, at most 1.5 s);
    ///   .../tissue_K.f32                  the data tissue K's surface points now (its rest mesh's vertices in order);
    ///   PATH/statics/K.i32 (triangles, once) and PATH/statics/K_vV.f32 (vertices, world m, written again only when they
    ///                                     changed: the gas, the tilt, an organ move): the static meshes the clearance field is
    ///                                     made from (ScopeClearance.Static, the lining first), in their pose of that moment.
    /// Little-endian, no header; meta.json says the counts. Reading only: nothing in the simulation changes (the step waits
    /// for the readback, so the run's timing does). Logs start with "[Surgeo] Snapshot".
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly string SnapshotDir = SurgeoCommandLine.RawValue("-surgeo-world-snapshot-dir");
        static bool SnapshotOn => !string.IsNullOrEmpty(SnapshotDir) && !SnapshotDir.StartsWith("-");
        bool _snapAnnounced;
        readonly Dictionary<MeshFilter, (int key, int ver, long sig)> _snapStatic = new Dictionary<MeshFilter, (int, int, long)>();
        static readonly CultureInfo SnapInv = CultureInfo.InvariantCulture;
        // -surgeo-world-snapshot-settle S (default 0, off; with -surgeo-world-snapshot-dir): before a step's start snapshot, wait
        // (at most S seconds) until the particles have settled, as NVIDIA's grasp qualification does (grasp_qualification.py):
        // the fastest particle under 5 mm/s for 60 physics steps in a row. The snapshot's meta says whether it settled.
        static readonly float SnapshotSettleSec = Mathf.Max(0f, ArgN("-surgeo-world-snapshot-settle"));
        const float SnapSettleMmS = 5f;
        const int SnapSettleSteps = 60;
        bool _snapSettled;
        float _snapSpeed = -1f, _snapSettleWait;

        static string SnapF(float v) => v.ToString("R", SnapInv);
        static string SnapV(Vector3 v) => "[" + SnapF(v.x) + "," + SnapF(v.y) + "," + SnapF(v.z) + "]";
        static string SnapS(string s) => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        static void SnapWrite(string path, Vector3[] v, int n)
        {
            var f = new float[n * 3];
            for (int i = 0; i < n; i++) { f[3 * i] = v[i].x; f[3 * i + 1] = v[i].y; f[3 * i + 2] = v[i].z; }
            var b = new byte[f.Length * 4];
            Buffer.BlockCopy(f, 0, b, 0, b.Length);
            File.WriteAllBytes(path, b);
        }

        static void SnapWriteInts(string path, int[] v, int n)
        {
            var b = new byte[n * 4];
            Buffer.BlockCopy(v, 0, b, 0, b.Length);
            File.WriteAllBytes(path, b);
        }

        /// <summary>The shaft's capsule in the body (DissectWorld.PieceChecks ShaftCapsule's rule: from the cannula's inner end to 3 mm short of the working end).</summary>
        static bool SnapShaft(LapInstrument li, out Vector3 p0, out Vector3 p1)
        {
            p0 = p1 = Vector3.zero;
            if (li == null || li.Tip == null || li.Port == null) return false;
            Transform t = li.transform;
            float work = li.JawA != null && li.JawA.parent != null && li.JawA.parent != t ? li.JawA.parent.localPosition.z
                       : li.Tool == LapTool.Hook ? li.Tip.localPosition.z - 0.009f
                       : li.Tip.localPosition.z - 0.004f;
            Vector3 axis = t.forward, end = t.TransformPoint(new Vector3(0f, 0f, work)) - axis * 0.003f;
            float s0 = Vector3.Dot(li.Port.transform.position - t.position, axis) + li.Port.Inside, s1 = Vector3.Dot(end - t.position, axis);
            if (s1 <= s0 + 0.001f) return false;
            p0 = t.position + axis * s0; p1 = end;
            return true;
        }

        /// <summary>RunPlan: one snapshot (see the class's summary) of the step's start or end.</summary>
        IEnumerator SnapshotTake(int index, string title, string phase, bool waitOnly = false)
        {
            if (!_snapAnnounced)
            {
                _snapAnnounced = true;
                Debug.Log("[Surgeo] Snapshot: on (-surgeo-world-snapshot-dir " + SnapshotDir + "): the particles, data tissues, static meshes, tools, holds and pins at the start and end of each step of the description.");
            }
            DissectWorld w = DissectWorld.Instance;
            _snapSettled = false; _snapSpeed = -1f; _snapSettleWait = 0f;
            if (w != null && SnapshotSettleSec > 0f && (phase == "start" || phase.StartsWith("grasp_", StringComparison.Ordinal))) yield return SnapshotSettle(w, index);
            int v0 = -1;
            if (w != null) w.TryPositions(out _, out _, out v0);
            float t0 = Time.unscaledTime;
            int frames = 0;
            while (w != null && frames < 90 && Time.unscaledTime - t0 < 1.5f)
            {
                w.TryPositions(out _, out _, out int v);
                if (v > v0) break;
                frames++;
                yield return null;
            }
            if (waitOnly) yield break; // control snapshot follows the checkpoint readback drain
            try { SnapshotWrite(index, title, phase); }
            catch (Exception e) { if (_replayTrial > 0) _replaySnapshotFailed = true; Debug.LogWarning("[Surgeo] Snapshot: step " + index + " " + phase + " not written: " + e.Message); }
        }

        /// <summary>Physics steps until the fastest live particle has stayed under SnapSettleMmS for SnapSettleSteps steps (at most SnapshotSettleSec).</summary>
        IEnumerator SnapshotSettle(DissectWorld w, int index)
        {
            Vector3[] prev = null;
            int pv = -1, pstep = 0, calm = 0;
            float worst = 0f;
            for (float e = 0f; e < SnapshotSettleSec; e += Time.fixedDeltaTime)
            {
                yield return _wait;
                if (!w.TryPositions(out Vector3[] x, out int[] og, out int v) || x == null || og == null || v == pv) continue;
                int stepNow = w.StepNow;
                if (prev != null && prev.Length == x.Length && stepNow > pstep)
                {
                    float dt = (stepNow - pstep) * Time.fixedDeltaTime, m2 = 0f;
                    for (int a = 0; a < x.Length; a++) if (og[a] >= 0) { float d2 = (x[a] - prev[a]).sqrMagnitude; if (d2 > m2) m2 = d2; }
                    float speed = Mathf.Sqrt(m2) / Mathf.Max(1e-6f, dt) * 1000f;
                    _snapSpeed = speed;
                    worst = Mathf.Max(worst, speed);
                    calm = speed < SnapSettleMmS ? calm + (stepNow - pstep) : 0;
                    if (calm >= SnapSettleSteps) { _snapSettled = true; _snapSettleWait = e; break; }
                }
                if (prev == null || prev.Length != x.Length) prev = new Vector3[x.Length];
                Array.Copy(x, prev, x.Length);
                pv = v; pstep = stepNow;
            }
            if (!_snapSettled) _snapSettleWait = SnapshotSettleSec;
            Debug.Log("[Surgeo] Snapshot: step " + index + " " + (_snapSettled ? "settled" : "NOT settled") + " after " + _snapSettleWait.ToString("0.00") + " s (the fastest particle " + _snapSpeed.ToString("0.0") + " mm/s at the end, "
                      + worst.ToString("0.0") + " at most; under " + SnapSettleMmS.ToString("0") + " mm/s for " + SnapSettleSteps + " steps wanted).");
        }

        static readonly bool PoseAudit = Arg1("-surgeo-lap-pose-audit");
        int _auditStep;
        int _auditStroke;

        // Keep the original clearance mesh and its indices for existing readers.
        // Sidecars contain only differing layers, always in world space.
        void AuditPose(string folder, Vector3[] samples = null, Vector3 pivot = default)
        {
            if (!SnapshotOn || !PoseAudit) return;
            try
            {
                Directory.CreateDirectory(folder);
                var rows = new List<string> { "key,placed,shown_delta_mm,placed_delta_mm,lag_mm" };
                foreach (var pair in _snapStatic)
                {
                    MeshFilter f = pair.Key;
                    if (f == null || f.sharedMesh == null || !f.sharedMesh.isReadable) continue;
                    Mesh shown = f.sharedMesh;
                    Mesh basis = Director.Clearance.MeshOf?.Invoke(f) ?? shown;
                    if (basis.vertexCount != shown.vertexCount) throw new InvalidDataException(f.name + " topology changed");
                    Vector3[] v = basis.vertices;
                    StaticSplatRenderer.ApplyFollowOffsets(f.transform, v);
                    Vector3[] draw = samples == null ? v : (Vector3[])v.Clone();
                    if (shown != basis)
                    {
                        draw = shown.vertices;
                        StaticSplatRenderer.ApplyFollowOffsets(f.transform, draw);
                    }
                    Vector3[] placed = StaticSolid.CopyPlacedVertices(f);
                    if (placed != null && placed.Length != v.Length) throw new InvalidDataException(f.name + " placement mismatch");
                    Matrix4x4 mat = f.transform.localToWorldMatrix;
                    float ds = 0f, dp = 0f, lag = 0f;
                    for (int i = 0; i < v.Length; i++)
                    {
                        Vector3 b = mat.MultiplyPoint3x4(v[i]);
                        draw[i] = mat.MultiplyPoint3x4(draw[i]);
                        if (samples != null) v[i] = b;
                        ds = Mathf.Max(ds, (draw[i] - b).sqrMagnitude);
                        if (placed == null) continue;
                        placed[i] = mat.MultiplyPoint3x4(placed[i]);
                        dp = Mathf.Max(dp, (placed[i] - b).sqrMagnitude);
                        lag = Mathf.Max(lag, (placed[i] - draw[i]).sqrMagnitude);
                    }
                    string prefix = Path.Combine(folder, pair.Value.key.ToString());
                    if (samples != null) SnapWrite(prefix + "_basis.f32", v, v.Length);
                    if (ds > 0f) SnapWrite(prefix + "_shown.f32", draw, draw.Length);
                    if (dp > 0f) SnapWrite(prefix + "_placed.f32", placed, placed.Length);
                    rows.Add(pair.Value.key + "," + (placed == null ? "0" : "1") + "," + SnapF(Mathf.Sqrt(ds)*1000f) +
                        "," + SnapF(Mathf.Sqrt(dp)*1000f) + "," + SnapF(Mathf.Sqrt(lag)*1000f));
                }
                if (samples != null)
                {
                    SnapWrite(Path.Combine(folder, "points.f32"), samples, samples.Length);
                    SnapWrite(Path.Combine(folder, "pivot.f32"), new[] { pivot }, 1);
                }
                File.WriteAllLines(Path.Combine(folder, "layers.csv"), rows);
                Debug.Log("[Surgeo] Pose audit frame=" + Time.frameCount + " field=" + StaticSolid.Version + " path=" + folder);
            }
            catch (Exception e) { Debug.LogWarning("[Surgeo] Pose audit unavailable " + e.Message); }
        }

        void SnapshotWrite(int index, string title, string phase)
        {
            long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
            string name = index.ToString("00") + "_" + Slug(title) + "_" + phase;
            string dir = Path.Combine(SnapshotDir, name), sdir = Path.Combine(SnapshotDir, "statics");
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(sdir);
            var sb = new StringBuilder(1 << 16);
            sb.Append("{\n \"step\": ").Append(index).Append(", \"title\": ").Append(SnapS(title)).Append(", \"phase\": ").Append(SnapS(phase))
              .Append(", \"time\": ").Append(SnapF(Time.time)).Append(", \"frame\": ").Append(Time.frameCount).Append(",\n");
            sb.Append(" \"frame_axes\": {\"left\": ").Append(SnapV(PatientLeft)).Append(", \"cranial\": ").Append(SnapV(Cranial)).Append(", \"anterior\": ").Append(SnapV(Anterior)).Append("},\n");
            // the particles
            DissectWorld w = DissectWorld.Instance;
            int n = 0, version = 0;
            if (w != null && w.TryPositions(out Vector3[] x, out int[] og, out version) && x != null && og != null)
            {
                n = Mathf.Min(x.Length, og.Length);
                SnapWrite(Path.Combine(dir, "particles.f32"), x, n);
                SnapWriteInts(Path.Combine(dir, "organ.i32"), og, n);
            }
            sb.Append(" \"particles\": ").Append(n).Append(", \"positions_version\": ").Append(version)
              .Append(", \"settle_asked\": ").Append(SnapshotSettleSec > 0f && (phase == "start" || phase.StartsWith("grasp_", StringComparison.Ordinal)) ? "true" : "false").Append(", \"settled\": ").Append(_snapSettled ? "true" : "false")
              .Append(", \"speed_mm_s\": ").Append(SnapF(_snapSpeed)).Append(", \"settle_wait_s\": ").Append(SnapF(_snapSettleWait)).Append(",\n \"organs\": [");
            for (int o = 0; w != null && o < w.OrganCount; o++) sb.Append(o > 0 ? ", " : "").Append(SnapS(w.OrganName(o)));
            sb.Append("],\n \"tissues\": [");
            // the data tissues' surface points now, and their pins
            int k = 0;
            foreach (WorldTissue wt in WorldTissue.All)
            {
                if (wt == null) continue;
                ITissue it = wt;
                int m = it.PointCount;
                var pts = new Vector3[m];
                for (int i = 0; i < m; i++) pts[i] = it.PointNow(i);
                string file = "tissue_" + k + ".f32";
                SnapWrite(Path.Combine(dir, file), pts, m);
                sb.Append(k > 0 ? ",\n  " : "\n  ").Append("{\"name\": ").Append(SnapS(wt.TissueName)).Append(", \"object\": ").Append(SnapS(wt.name)).Append(", \"organ\": ").Append(w != null ? w.OrganOf(it) : -1)
                  .Append(", \"points\": ").Append(m).Append(", \"file\": ").Append(SnapS(file)).Append(", \"read\": ").Append(it.Ready ? "true" : "false")
                  .Append(", \"pin_radius\": ").Append(SnapF(wt.PinRadius)).Append(", \"pinned\": [");
                for (int i = 0; wt.Pinned != null && i < wt.Pinned.Length; i++) sb.Append(i > 0 ? ", " : "").Append(SnapV(wt.Pinned[i]));
                sb.Append("]}");
                k++;
            }
            sb.Append("],\n \"tools\": [");
            // the tools
            k = 0;
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !li.isActiveAndEnabled || li.Tool == LapTool.Scope) continue;
                Transform t = li.transform;
                sb.Append(k > 0 ? ",\n  " : "\n  ").Append("{\"name\": ").Append(SnapS(li.name)).Append(", \"kind\": ").Append(SnapS(li.Tool.ToString()))
                  .Append(", \"port\": ").Append(SnapS(li.Port != null ? li.Port.Label : "")).Append(", \"pivot\": ").Append(li.Port != null ? SnapV(li.Port.transform.position) : "null")
                  .Append(", \"origin\": ").Append(SnapV(t.position)).Append(", \"axis\": ").Append(SnapV(t.forward)).Append(", \"up\": ").Append(SnapV(t.up))
                  .Append(", \"tip\": ").Append(li.Tip != null ? SnapV(li.Tip.position) : "null").Append(", \"jaw\": ").Append(SnapF(li.Jaw)).Append(", \"jaw_open_deg\": ").Append(SnapF(li.JawOpenDegrees))
                  .Append(", \"jaw_reach\": ").Append(SnapF(li.JawReach())).Append(", \"shaft_radius\": ").Append(SnapF(li.ShaftRadius))
                  .Append(", \"holds\": ").Append(_worldHeld.TryGetValue(li, out PlanStructure hs) ? SnapS(hs.Name) : (HoldsAnything(li) ? "\"(soft body)\"" : "null"));
                if (SnapShaft(li, out Vector3 a0, out Vector3 a1)) sb.Append(", \"shaft\": [").Append(SnapV(a0)).Append(", ").Append(SnapV(a1)).Append("]");
                if (li.TipCapsule(out Vector3 b0, out Vector3 b1, out float br)) sb.Append(", \"working_end\": [").Append(SnapV(b0)).Append(", ").Append(SnapV(b1)).Append(", ").Append(SnapF(br)).Append("]");
                if (_exposeGrip.TryGetValue(li, out var grip) && grip.idx != null) sb.Append(", \"grip_points\": [").Append(string.Join(",", grip.idx)).Append("]");
                sb.Append("}");
                k++;
            }
            sb.Append("],\n \"statics\": [");
            // the static meshes as the clearance field reads them, in their pose now
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            int written = 0;
            k = 0;
            if (clear != null)
                foreach (MeshFilter f in clear.Static)
                {
                    if (f == null) continue;
                    Mesh mesh = clear.MeshOf != null ? (clear.MeshOf(f) ?? f.sharedMesh) : f.sharedMesh;
                    if (mesh == null || !mesh.isReadable) continue;
                    Vector3[] v = mesh.vertices;
                    bool followed = StaticSplatRenderer.ApplyFollowOffsets(f.transform, v);
                    Matrix4x4 m = f.transform.localToWorldMatrix;
                    for (int i = 0; i < v.Length; i++) v[i] = m.MultiplyPoint3x4(v[i]);
                    long sig = v.Length;
                    for (int i = 0; i < v.Length; i++)
                        sig = sig * 31 + Mathf.RoundToInt(v[i].x * 1e5f) * 7 + Mathf.RoundToInt(v[i].y * 1e5f) * 13 + Mathf.RoundToInt(v[i].z * 1e5f) * 17;
                    if (!_snapStatic.TryGetValue(f, out var rec))
                    {
                        rec = (_snapStatic.Count, -1, 0L);
                        int[] tri = mesh.triangles;
                        SnapWriteInts(Path.Combine(sdir, rec.key + ".i32"), tri, tri.Length);
                    }
                    if (rec.ver < 0 || rec.sig != sig)
                    {
                        rec = (rec.key, rec.ver + 1, sig);
                        SnapWrite(Path.Combine(sdir, rec.key + "_v" + rec.ver + ".f32"), v, v.Length);
                        written++;
                    }
                    _snapStatic[f] = rec;
                    sb.Append(k > 0 ? ",\n  " : "\n  ").Append("{\"name\": ").Append(SnapS(f.name)).Append(", \"lining\": ").Append(k == 0 ? "true" : "false").Append(", \"vertices\": ").Append(v.Length).Append(", \"followed\": ").Append(followed ? "true" : "false")
                      .Append(", \"tris\": ").Append(SnapS("statics/" + rec.key + ".i32")).Append(", \"file\": ").Append(SnapS("statics/" + rec.key + "_v" + rec.ver + ".f32")).Append("}");
                    k++;
                }
            sb.Append("]\n}\n");
            File.WriteAllText(Path.Combine(dir, "meta.json"), sb.ToString());
            if (PoseAudit && phase.EndsWith("start", StringComparison.Ordinal))
            {
                _auditStep = index;
                _auditStroke = 0;
            }
            if (PoseAudit && (phase.EndsWith("start", StringComparison.Ordinal) || phase.EndsWith("end", StringComparison.Ordinal)))
                AuditPose(Path.Combine(dir, "pose"));
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Debug.Log("[Surgeo] Snapshot: " + name + ": " + n + " particles, " + WorldTissue.All.Count + " data tissues, " + k + " static meshes (" + written + " written again), in " + ms.ToString("0") + " ms.");
        }
    }
}
