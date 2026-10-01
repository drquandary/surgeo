using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.IO;

namespace Surgeo.Cli
{
    /// <summary>
    /// Command line runner: physicalizes an OBJ (or a built in validation shape), prints the build report,
    /// then runs a short simulation (drop onto a ground plane) and one scalpel cut through the middle,
    /// reporting what happened. Useful to check any model before importing it into Unity.
    ///
    ///   dotnet run --project Cli/Surgeo.Cli.csproj -- model.obj [--material Liver] [--mode auto|surface|volume]
    ///        [--quality QuestBalanced] [--size 0.2] [--out folder] [--no-sim] [--no-cut]
    ///   dotnet run --project Cli/Surgeo.Cli.csproj -- shape:blob
    ///   dotnet run --project Cli/Surgeo.Cli.csproj -- all-shapes
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                Console.WriteLine("usage: surgeo <model.obj | shape:name | all-shapes> [--material Name] [--mode auto|surface|volume] [--quality QuestLow|QuestBalanced|QuestHigh|Desktop] [--size metres] [--out folder] [--no-sim] [--no-cut]");
                Console.WriteLine("shapes: " + string.Join(", ", ProceduralMeshes.ValidationSetNames));
                return 1;
            }
            string input = args[0];
            string materialName = "GenericSoft";
            string mode = "auto";
            string quality = "QuestBalanced";
            float size = 0f;
            string outDir = null;
            bool sim = true, cut = true;
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--material": materialName = args[++i]; break;
                    case "--mode": mode = args[++i]; break;
                    case "--quality": quality = args[++i]; break;
                    case "--size": size = float.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--out": outDir = args[++i]; break;
                    case "--no-sim": sim = false; break;
                    case "--no-cut": cut = false; break;
                }
            }
            if (input == "all-shapes")
            {
                int failures = 0;
                foreach (var name in ProceduralMeshes.ValidationSetNames)
                {
                    Console.WriteLine("==================== " + name);
                    if (!Run(ProceduralMeshes.ValidationShape(name), materialName, mode, quality, size, outDir, sim, cut)) failures++;
                }
                Console.WriteLine(failures == 0 ? "ALL SHAPES OK" : failures + " SHAPES FAILED");
                return failures == 0 ? 0 : 2;
            }
            MeshData mesh = input.StartsWith("shape:") ? ProceduralMeshes.ValidationShape(input.Substring(6)) : ObjIO.Load(input);
            return Run(mesh, materialName, mode, quality, size, outDir, sim, cut) ? 0 : 2;
        }

        private static bool Run(MeshData mesh, string materialName, string mode, string quality, float size, string outDir, bool sim, bool cut)
        {
            var settings = BuildSettings.ForQuality(Enum.TryParse(quality, true, out QualityPreset q) ? q : QualityPreset.QuestBalanced);
            settings.Mode = mode == "surface" ? SimulationMode.Surface : (mode == "volume" ? SimulationMode.Volume : SimulationMode.Auto);
            settings.NormalizeLargestDimensionTo = size;
            var material = MaterialPresetData.ByName(materialName);
            var report = new BuildReport();
            var sw = Stopwatch.StartNew();
            var asset = SoftBodyBuildPipeline.Build(mesh, settings, material, report);
            sw.Stop();
            Console.WriteLine(report.Summary());
            Console.WriteLine("Pipeline wall time: " + sw.ElapsedMilliseconds + " ms");
            foreach (var kv in report.StageMilliseconds) Console.WriteLine("  " + kv.Key.PadRight(12) + kv.Value.ToString("0") + " ms");
            if (!report.Success || asset.ParticleCount == 0)
            {
                Console.WriteLine("BUILD FAILED");
                return false;
            }

            bool ok = true;
            if (sim)
            {
                ok &= SimulateDrop(asset, material);
            }
            if (cut)
            {
                ok &= CutThroughMiddle(asset, material);
            }
            if (outDir != null)
            {
                Directory.CreateDirectory(outDir);
                string baseName = Path.Combine(outDir, mesh.Name);
                ObjIO.Save(asset.RenderMesh, baseName + "_render.obj");
                ObjIO.Save(asset.SurfaceAsMesh(), baseName + "_sim.obj");
                File.WriteAllText(baseName + "_report.txt", report.Summary());
                Console.WriteLine("Wrote " + baseName + "_render.obj, _sim.obj, _report.txt");
            }
            return ok;
        }

        private static bool SimulateDrop(SoftBodyAssetData asset, MaterialPresetData material)
        {
            var state = SoftBodyState.FromAsset(asset, material);
            var solver = new XPBDSolverCore();
            var settings = SolverSettings.QuestBalanced;
            var bounds = asset.ComputeBounds();
            float groundY = bounds.Min.y - bounds.Size.y * 0.5f;
            var shapes = new[] { CollisionShape.Plane(new Vec3(0f, groundY, 0f), Vec3.UnitY, 0.6f, 1) };
            float dt = 1f / 72f;
            int steps = 144;
            float volStart = state.ComputeSurfaceVolume();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < steps; i++) solver.Step(state, settings, dt, shapes, shapes.Length);
            sw.Stop();
            bool finite = true;
            float minY = float.MaxValue;
            for (int i = 0; i < state.ParticleCount; i++)
            {
                if (!state.Positions[i].IsFinite) finite = false;
                minY = MathF.Min(minY, state.Positions[i].y);
            }
            float vol0 = asset.GlobalVolume.RestVolume;
            float vol1 = state.ComputeSurfaceVolume();
            Console.WriteLine("Simulation: " + steps + " steps at 72 Hz in " + sw.ElapsedMilliseconds + " ms (" + (sw.Elapsed.TotalMilliseconds / steps).ToString("0.00") + " ms/step, plain .NET, no Burst)");
            Console.WriteLine("  finite=" + finite + "  lowest particle " + minY.ToString("0.####") + " (ground " + groundY.ToString("0.####") + ")  max speed " + state.MaxSpeed().ToString("0.###") + " m/s  contacts " + state.Contacts.Count
                + "  surface volume start " + volStart.ToString("0.######") + " end " + vol1.ToString("0.######") + (vol0 > 0f ? " (asset rest " + vol0.ToString("0.######") + ")" : ""));
            bool ok = finite && minY >= groundY - asset.ParticleRadius - 0.01f;
            Console.WriteLine(ok ? "  SIM OK" : "  SIM PROBLEM");
            return ok;
        }

        private static bool CutThroughMiddle(SoftBodyAssetData asset, MaterialPresetData material)
        {
            var state = SoftBodyState.FromAsset(asset, material);
            var bounds = asset.ComputeBounds();
            Vec3 c = bounds.Center;
            Vec3 ext = bounds.Extents;
            float minExt = bounds.MaxDimension * 0.05f;
            ext = new Vec3(MathF.Max(ext.x, minExt), MathF.Max(ext.y, minExt), MathF.Max(ext.z, minExt));
            // Blade edge spans the whole height, sweeps across the whole width, cutting the plane x = centre.
            float pad = 0.2f;
            Vec3 base0 = new Vec3(c.x, c.y + ext.y * (1f + pad), c.z - ext.z * (1f + pad));
            Vec3 tip0 = new Vec3(c.x, c.y - ext.y * (1f + pad), c.z - ext.z * (1f + pad));
            Vec3 base1 = new Vec3(c.x, c.y + ext.y * (1f + pad), c.z + ext.z * (1f + pad));
            Vec3 tip1 = new Vec3(c.x, c.y - ext.y * (1f + pad), c.z + ext.z * (1f + pad));
            var sweep = new BladeSweep(base0, tip0, base1, tip1, Vec3.UnitX, 0.5f, 5f, 1);
            var cutSettings = CutSettings.ForMaterial(material, asset.SettingsUsed);
            cutSettings.MaxTrianglesPerCut = 100000;
            cutSettings.MinForce = 0f;
            var cutter = new SurfaceCutter();
            var result = new CutResult();
            var sw = Stopwatch.StartNew();
            bool did = cutter.Cut(state, sweep, cutSettings, result);
            int interior = did ? VolumeCutter.CutInteriorConstraints(state, sweep, cutSettings) : 0;
            sw.Stop();
            var labels = new int[state.ParticleCount];
            int components = state.Surface.ConnectedComponents(labels);
            string validate = state.Surface.Validate();
            Console.WriteLine("Cut through the middle: did=" + did + (did ? "" : " (" + result.Reason + ")") + "  triangles crossed " + result.IntersectedTriangles + "  new particles " + result.NewParticles.Count
                + "  interior constraints broken " + interior + "  components after " + components + "  topology valid " + (validate == null) + "  " + sw.ElapsedMilliseconds + " ms");
            bool ok = did && validate == null;
            Console.WriteLine(ok ? "  CUT OK" : "  CUT PROBLEM");
            return ok;
        }
    }
}
