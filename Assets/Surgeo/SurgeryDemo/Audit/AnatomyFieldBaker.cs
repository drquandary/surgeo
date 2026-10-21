using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Surgeo.Demo
{
    /// <summary>
    /// The anatomy field bake (player flag -surgeo-anatomy-bake folder [-surgeo-anatomy-bake-cell m]): once the scene is
    /// set up, bakes every anatomy mesh (<see cref="ClipAudit.AnatomyMeshes"/>, as built: the clearance's MeshOf when it
    /// has one) into an <see cref="AnatomyField"/> in the mesh's own space, signed by the winding number, and writes
    /// folder/scene/mesh.bytes and folder/scene/bake_report.json, then quits. The lining's gas is the side the soft
    /// bodies lie on. The report says, per mesh, how often the old sign (the nearest triangle's front) is wrong in the
    /// band: those are the places today's fields push the wrong way.
    /// </summary>
    public sealed class AnatomyFieldBaker : MonoBehaviour
    {
        public string OutputFolder;
        public float Cell = 0.002f;
        public float Pad = 0.03f;
        public float Band = 0.01f;

        float _ready = -1f;
        Task _bake;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            if (!SurgeoCommandLine.Has("-surgeo-anatomy-bake")) return;
            string folder = SurgeoCommandLine.RawValue("-surgeo-anatomy-bake");
            if (string.IsNullOrEmpty(folder) || folder.StartsWith("-")) folder = Path.Combine(Application.persistentDataPath, "anatomy_fields");
            var go = new GameObject("Anatomy field bake");
            DontDestroyOnLoad(go);
            var b = go.AddComponent<AnatomyFieldBaker>();
            b.OutputFolder = folder;
            if (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-anatomy-bake-cell"), NumberStyles.Float, CultureInfo.InvariantCulture, out float cell) && cell > 0f) b.Cell = cell;
            Debug.Log("[Surgeo] Anatomy field bake: on, cell " + (b.Cell * 1000f).ToString("0.#", CultureInfo.InvariantCulture) + " mm, writing to " + folder + ".");
        }

        void Update()
        {
            if (_bake != null) { if (_bake.IsCompleted) { if (_bake.IsFaulted) Debug.LogError("[Surgeo] Anatomy field bake failed: " + _bake.Exception); Application.Quit(_bake.IsFaulted ? 1 : 0); enabled = false; } return; }
            var meshes = ClipAudit.AnatomyMeshes(out string source);
            var soft = FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None);
            if (meshes.Count == 0 || soft.Length == 0) return;
            // Two seconds after the anatomy and the soft bodies are there, so the scene's own set up is done.
            if (_ready < 0f) { _ready = Time.unscaledTime + 2f; return; }
            if (Time.unscaledTime < _ready) return;

            string folder = Path.Combine(OutputFolder, SceneManager.GetActiveScene().name);
            var jobs = Gather(out string what);
            Debug.Log("[Surgeo] Anatomy field bake: " + jobs.Count + " meshes (" + what + ") in " + SceneManager.GetActiveScene().name + ".");
            float cell = Cell, pad = Pad, band = Band;
            _bake = Task.Run(() => Bake(folder, jobs, cell, pad, band));
        }

        /// <summary>
        /// What to bake, from the main thread: every anatomy mesh as built (the clearance's MeshOf when it has one), in its
        /// own space, named as BakedAnatomy.Load looks for it, and for the lining the soft bodies' vertices in its space
        /// (its gas is the side they lie on).
        /// </summary>
        public static List<(string name, Vec3[] v, int[] t, bool lining, Vec3[] probe)> Gather(out string source)
        {
            var meshes = ClipAudit.AnatomyMeshes(out source);
            ScopeClearance clear = FindAnyObjectByType<ScopeClearance>();
            var jobs = new List<(string name, Vec3[] v, int[] t, bool lining, Vec3[] probe)>();
            var softWorld = new List<Vector3>();
            var points = new List<Vector3>();
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                MeshFilter f = b.GetComponent<MeshFilter>();
                if (f == null || f.sharedMesh == null || !f.sharedMesh.isReadable) continue;
                f.sharedMesh.GetVertices(points);
                Matrix4x4 m = f.transform.localToWorldMatrix;
                for (int i = 0; i < points.Count; i += 11) softWorld.Add(m.MultiplyPoint3x4(points[i]));
            }
            var names = new HashSet<string>();
            foreach (var (filter, lining) in meshes)
            {
                if (filter == null) continue;
                string name = filter.name;
                for (int k = 2; !names.Add(name); k++) name = filter.name + "_" + k;
                Mesh mesh = clear != null && clear.MeshOf != null ? clear.MeshOf(filter) : null;
                if (mesh == null) mesh = filter.sharedMesh;
                if (mesh == null || !mesh.isReadable) { Debug.LogWarning("[Surgeo] Anatomy field bake: " + filter.name + " has no readable mesh."); continue; }
                mesh.GetVertices(points);
                var v = new Vec3[points.Count];
                for (int i = 0; i < v.Length; i++) v[i] = new Vec3(points[i].x, points[i].y, points[i].z);
                Vec3[] probe = null;
                if (lining)
                {
                    Matrix4x4 toLocal = filter.transform.worldToLocalMatrix;
                    probe = new Vec3[softWorld.Count];
                    for (int i = 0; i < probe.Length; i++) { Vector3 l = toLocal.MultiplyPoint3x4(softWorld[i]); probe[i] = new Vec3(l.x, l.y, l.z); }
                }
                jobs.Add((name, v, mesh.triangles, lining, probe));
            }
            return jobs;
        }

        /// <summary>
        /// Bakes the jobs into folder/name.bytes and folder/bake_report.json (off the main thread). threads: each field's
        /// (0: all cores). skipBaked: a mesh whose file is there and of its topology is left (and left out of the report).
        /// </summary>
        public static void Bake(string folder, List<(string name, Vec3[] v, int[] t, bool lining, Vec3[] probe)> jobs, float cell = 0.002f, float pad = 0.03f, float band = 0.01f, int threads = 0, bool skipBaked = false)
        {
            Directory.CreateDirectory(folder);
            var report = new StringBuilder("{\"cell_mm\":").Append(F(cell * 1000f)).Append(",\"band_mm\":").Append(F(band * 1000f)).Append(",\"meshes\":[");
            int written = 0;
            for (int j = 0; j < jobs.Count; j++)
            {
                var (name, v, t, lining, probe) = jobs[j];
                // One baked already for this mesh (a bake cut short by the run's end goes on from where it stopped).
                string path = Path.Combine(folder, Safe(name) + ".bytes");
                if (skipBaked && File.Exists(path))
                {
                    try { if (AnatomyField.FromBytes(File.ReadAllBytes(path)).TopologyHash == AnatomyField.Topology(v.Length, t)) continue; }
                    catch (Exception) { }
                }
                var watch = System.Diagnostics.Stopwatch.StartNew();
                float gas = 0f, mean = 0f;
                if (lining)
                {
                    var test = new MeshInsideTest { Cell = 0.015f };
                    test.Build(v, v.Length, t, t.Length);
                    double sum = 0;
                    foreach (Vec3 p in probe) sum += test.Winding(p);
                    mean = probe.Length > 0 ? (float)(sum / probe.Length) : -1f;
                    gas = mean >= 0f ? 1f : -1f;
                }
                AnatomyField f = AnatomyField.Bake(name, v, t, lining ? Math.Max(cell, 0.003f) : cell, pad, band, gas, threads);
                byte[] bytes = f.ToBytes();
                File.WriteAllBytes(path, bytes);
                double ms = watch.Elapsed.TotalMilliseconds;
                float wrong = f.BandCount > 0 ? 100f * f.FrontDisagree / f.BandCount : 0f;
                Debug.Log("[Surgeo] Anatomy field bake: " + name + (lining ? " (the lining, gas mean winding " + F(mean) + ")" : f.Sheet ? " (an open sheet, open edges " + F(f.OpenEdges) + " the root of its area)" : "") + ": " + f.Nx + " x " + f.Ny + " x " + f.Nz + " at " + F(f.Cell * 1000f) + " mm, " +
                          (bytes.Length / 1048576f).ToString("0.0", CultureInfo.InvariantCulture) + " MB, " + (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s; the old sign is wrong at " +
                          f.FrontDisagree + " of " + f.BandCount + " band points (" + wrong.ToString("0.00", CultureInfo.InvariantCulture) + " %).");
                if (written++ > 0) report.Append(',');
                report.Append("{\"name\":\"").Append(name.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\",\"lining\":").Append(lining ? "true" : "false")
                      .Append(",\"vertices\":").Append(v.Length).Append(",\"triangles\":").Append(t.Length / 3)
                      .Append(",\"nx\":").Append(f.Nx).Append(",\"ny\":").Append(f.Ny).Append(",\"nz\":").Append(f.Nz).Append(",\"cell_mm\":").Append(F(f.Cell * 1000f))
                      .Append(",\"bytes\":").Append(bytes.Length).Append(",\"bake_ms\":").Append(F((float)ms))
                      .Append(",\"band_points\":").Append(f.BandCount).Append(",\"old_sign_wrong\":").Append(f.FrontDisagree).Append(",\"old_sign_wrong_pct\":").Append(F(wrong))
                      .Append(",\"gas_mean_winding\":").Append(F(mean)).Append(",\"sheet\":").Append(f.Sheet ? "true" : "false").Append(",\"open_edges\":").Append(F(f.OpenEdges)).Append('}');
            }
            report.Append("]}");
            File.WriteAllText(Path.Combine(folder, "bake_report.json"), report.ToString());
            Debug.Log("[Surgeo] Anatomy field bake: done, " + jobs.Count + " fields in " + folder + ".");
        }

        static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        static string Safe(string s) { foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_'); return s; }
    }
}
