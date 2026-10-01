using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
#if !UNITY_5_3_OR_NEWER
    [NonParallelizable]
#endif
    public class CutProfilingTests
    {
        [Test]
        public void ProfilingPreservesCutsAndReportsSearchWork()
        {
            var spec = VolumetricOrganSpec.Kidney();
            var mesh = ProceduralMeshes.IcoSphere(.012f, 2, "profile parity");
            var reference = VolumetricOrganModel.Build(mesh, spec, out var a);
            var profiled = VolumetricOrganModel.Build(mesh, spec, out var b);
            reference.Attach(SoftBodyState.FromAsset(a, MaterialPresetData.ByName(spec.Preset)));
            profiled.Attach(SoftBodyState.FromAsset(b, MaterialPresetData.ByName(spec.Preset)));
            var expected = new VolumetricCutResult();
            var actual = new VolumetricCutResult();
            var times = new double[(int)CutPhase.Count];
            var counts = new long[(int)CutCounter.Count];
            bool wasEnabled = CutProfiling.Enabled;
            var previousSample = CutProfiling.OnSample;
            var previousCount = CutProfiling.OnCount;
            try
            {
                CutProfiling.OnSample = (phase, ms) => times[(int)phase] += ms;
                CutProfiling.OnCount = (counter, value) => counts[(int)counter] += value;
                for (int i = 0; i < 20; i++)
                {
                    float x0 = -.01f + i * .001f, x1 = x0 + .001f;
                    var sweep = BladeSweep.FromSegments(new Vec3(x0,.02f,0), new Vec3(x0,-.02f,0),
                        new Vec3(x1,.02f,0), new Vec3(x1,-.02f,0), 1f/60f);
                    CutProfiling.Enabled = false;
                    bool didExpected = reference.Cut(sweep, expected);
                    CutProfiling.Enabled = true;
                    bool didActual = profiled.Cut(sweep, actual);
                    Assert.AreEqual(didExpected, didActual);
                }
                Assert.AreEqual(20, counts[(int)CutCounter.CutCalls]);
                Assert.GreaterOrEqual(counts[(int)CutCounter.CutCopiesVisited], counts[(int)CutCounter.CutBoxesPassed]);
                Assert.Greater(counts[(int)CutCounter.CutBoxesPassed], 0);
                Assert.Greater(times[(int)CutPhase.CutScan], 0);
                Assert.IsNull(profiled.Validate());
                Assert.IsNull(reference.Validate());
                Assert.AreEqual(reference.Mesh.AliveTetCount, profiled.Mesh.AliveTetCount);
                Assert.AreEqual(reference.Mesh.CutEdgeCount, profiled.Mesh.CutEdgeCount);
                Assert.AreEqual(reference.CountPieces(), profiled.CountPieces());
                Assert.AreEqual(reference.State.ParticleCount, profiled.State.ParticleCount);
                for (int i = 0; i < reference.State.ParticleCount; i++)
                    Assert.AreEqual(reference.State.Positions[i], profiled.State.Positions[i]);
            }
            finally
            {
                CutProfiling.Enabled = wasEnabled;
                CutProfiling.OnSample = previousSample;
                CutProfiling.OnCount = previousCount;
            }
        }
    }
}
