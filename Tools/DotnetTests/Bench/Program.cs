using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.IO;

namespace Surgeo.Bench
{
    /// <summary>
    /// Stability benchmark. Every combination of material preset, shape, quality level and drop height (2 cm and
    /// 20 cm) is dropped onto a floor (friction 0.5) and simulated for 5 s at 72 Hz with the managed solver.
    /// A run fails when any of these holds:
    ///   explode: after the first second some particle reaches 95 percent of SolverSettings.MaxVelocity, or NaN;
    ///   wobble:  the mean, over the last second, of the largest particle speed left after removing the rigid motion
    ///            (centre of mass velocity and best fit spin) is above 0.05 m/s;
    ///   torn:    any constraint tore (nothing pulls on the body, so tearing is an artefact);
    ///   volume:  a closed body ends below 80 or above 120 percent of its start volume.
    /// The "com" column is the mean centre of mass speed over the last second. A wobble failure with a com speed of a
    /// few cm/s or more is a body still rolling or rocking, not jitter at rest.
    /// Usage: dotnet run -c Release --project Bench/Surgeo.Bench.csproj -- [materials] [shapes] [qualities]
    ///   (comma separated; defaults: all presets; sphere,blob,organ,kidney,cloth; QuestLow,QuestBalanced,QuestHigh)
    /// </summary>
    internal static class Program
    {
        private static readonly Dictionary<string, SoftBodyAssetData> Cache = new Dictionary<string, SoftBodyAssetData>();

        private static int Main(string[] args)
        {
            string[] mats = args.Length > 0 ? args[0].Split(',') : MaterialPresetData.PresetNames;
            string[] shapes = args.Length > 1 ? args[1].Split(',') : new[] { "sphere", "blob", "organ", "kidney", "cloth" };
            var qualities = new List<QualityPreset>();
            foreach (var q in (args.Length > 2 ? args[2] : "QuestLow,QuestBalanced,QuestHigh").Split(',')) qualities.Add((QualityPreset)Enum.Parse(typeof(QualityPreset), q));
            float[] drops = { 0.02f, 0.2f };
            int bad = 0, total = 0, rolling = 0;
            Console.WriteLine("material     shape   quality        drop  explode  wobble(m/s)  torn  height%  volume%  verdict  com(m/s)");
            foreach (var q in qualities)
                foreach (var shape in shapes)
                    foreach (var matName in mats)
                        foreach (var drop in drops)
                        {
                            var mat = MaterialPresetData.ByName(matName);
                            var asset = Asset(shape, matName, q);
                            var st = SoftBodyState.FromAsset(asset, mat.Clone());
                            var solver = new XPBDSolverCore();
                            var ss = SolverSettings.ForQuality(q);
                            var b0 = asset.ComputeBounds();
                            float ground = b0.Min.y - drop - st.ParticleRadius - ss.CollisionMargin;
                            var floor = new[] { CollisionShape.Plane(new Vec3(0, ground, 0), Vec3.UnitY, 0.5f, 1) };
                            float v0 = st.ComputeSurfaceVolume();
                            int torn = 0, cnt = 0; bool explode = false, nan = false;
                            double wobble = 0, com = 0;
                            const int steps = 360;
                            for (int i = 0; i < steps; i++)
                            {
                                solver.Step(st, ss, 1f / 72f, floor, 1);
                                torn += solver.TornConstraintsThisStep.Count;
                                float ms = st.MaxSpeed();
                                if (float.IsNaN(ms)) { nan = true; break; }
                                if (i > 72 && ms >= ss.MaxVelocity * 0.95f) explode = true;
                                if (i >= steps - 72) { wobble += InternalSpeed(st, out float c); com += c; cnt++; }
                            }
                            st.UpdateBounds();
                            wobble = cnt > 0 ? wobble / cnt : 99;
                            com = cnt > 0 ? com / cnt : 99;
                            float h = st.Bounds.Size.y / Math.Max(1e-6f, b0.Size.y) * 100f;
                            bool closed = asset.Mode == SimulationMode.Volume || asset.GlobalVolume.Enabled;
                            float vol = closed && v0 > 0 ? st.ComputeSurfaceVolume() / v0 * 100f : float.NaN;
                            bool fail = nan || explode || wobble > 0.05 || torn > 0 || (closed && (vol < 80 || vol > 120));
                            total++;
                            if (fail) bad++;
                            if (fail && !nan && !explode && torn == 0 && wobble > 0.05 && com >= 0.03) rolling++;
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "{0,-12} {1,-7} {2,-14} {3:0.00}  {4,-7}  {5,10:0.000}  {6,5}  {7,6:0}  {8,7}  {9,-7}  {10:0.000}",
                                matName, shape, q, drop, nan ? "NaN" : explode ? "YES" : "no", wobble, torn, h,
                                float.IsNaN(vol) ? "   -" : vol.ToString("0", CultureInfo.InvariantCulture), fail ? "FAIL" : "ok", com));
                        }
            Console.WriteLine($"SUMMARY {total - bad}/{total} ok, {bad} fail ({rolling} of them only because the body was still rolling)");
            return 0;
        }

        private static SoftBodyAssetData Asset(string shape, string matName, QualityPreset q)
        {
            string key = shape + "|" + matName + "|" + q;
            if (Cache.TryGetValue(key, out var a)) return a;
            MeshData m;
            float size = 0f;
            switch (shape)
            {
                case "sphere": m = ProceduralMeshes.IcoSphere(0.05f, 3); break;
                case "blob": m = ProceduralMeshes.Blob(0.08f, 3, 0.3f, 3); break;
                case "organ": m = ProceduralMeshes.OrganLike(); break;
                case "kidney": m = ObjIO.Load(SampleModel("right_kidney_FJ3147.obj")); size = 0.12f; break;
                case "cloth": m = ProceduralMeshes.ClothSheet(0.3f, 16); break;
                default: throw new ArgumentException("unknown shape " + shape);
            }
            var s = BuildSettings.ForQuality(q);
            s.NormalizeLargestDimensionTo = size;
            a = SoftBodyBuildPipeline.Build(m, s, MaterialPresetData.ByName(matName), new BuildReport());
            Cache[key] = a;
            return a;
        }

        /// <summary>Finds SampleModels/BodyParts3D/name by walking up from the working directory.</summary>
        private static string SampleModel(string name)
        {
            var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (dir != null)
            {
                string p = Path.Combine(dir.FullName, "SampleModels", "BodyParts3D", name);
                if (File.Exists(p)) return p;
                dir = dir.Parent;
            }
            throw new FileNotFoundException("SampleModels/BodyParts3D/" + name + " not found above the working directory");
        }

        /// <summary>Largest particle speed after removing the rigid motion (centre of mass velocity and best fit spin).</summary>
        private static float InternalSpeed(SoftBodyState st, out float comSpeed)
        {
            int n = st.ParticleCount;
            double m = 0;
            Vec3 c = Vec3.Zero, v = Vec3.Zero;
            for (int i = 0; i < n; i++)
            {
                if (st.InvMass[i] <= 0) continue;
                float mi = 1f / st.InvMass[i];
                m += mi; c += st.Positions[i] * mi; v += st.Velocities[i] * mi;
            }
            if (m <= 0) { comSpeed = 0; return 0; }
            c /= (float)m; v /= (float)m; comSpeed = v.Length;
            Vec3 l = Vec3.Zero;
            Mat3 inertia = Mat3.Zero;
            for (int i = 0; i < n; i++)
            {
                if (st.InvMass[i] <= 0) continue;
                float mi = 1f / st.InvMass[i];
                Vec3 r = st.Positions[i] - c;
                l += Vec3.Cross(r, st.Velocities[i] - v) * mi;
                inertia = inertia + (Mat3.Identity * Vec3.Dot(r, r) - Mat3.Outer(r, r)) * mi;
            }
            Vec3 w = inertia.TryInverse(out Mat3 inv) ? inv * l : Vec3.Zero;
            float best = 0;
            for (int i = 0; i < n; i++)
            {
                if (st.InvMass[i] <= 0) continue;
                Vec3 rel = st.Velocities[i] - v - Vec3.Cross(w, st.Positions[i] - c);
                best = MathF.Max(best, rel.Length);
            }
            return best;
        }
    }
}
