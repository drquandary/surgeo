using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    public class ModelProcessingValidatorTests
    {
        private static BuildSettings Settings() => new BuildSettings();

        [Test]
        public void BrokenScanIssuesOfferAutoFixes()
        {
            var result = MeshValidator.Validate(ProceduralMeshes.BrokenScan(), Settings());
            foreach (var code in new[] { ValidationCode.DuplicateVertices, ValidationCode.DegenerateTriangles, ValidationCode.NonManifoldEdges, ValidationCode.InconsistentWinding })
            {
                var issue = result.Find(code);
                Assert.IsTrue(issue.HasValue, code + " expected");
                Assert.IsTrue(issue.Value.AutoFixAvailable, code + " must be auto fixable");
                Assert.IsNotNull(issue.Value.FixName);
            }
            Assert.AreEqual("WeldVertices", result.Find(ValidationCode.DuplicateVertices).Value.FixName);
            Assert.AreEqual("RemoveDegenerateTriangles", result.Find(ValidationCode.DegenerateTriangles).Value.FixName);
            Assert.AreEqual("FixWinding", result.Find(ValidationCode.InconsistentWinding).Value.FixName);
            Assert.IsTrue(result.IsUsable, "warnings only, the repair stage handles them");
            Assert.IsTrue(result.HasWarnings);
            StringAssert.Contains("NonManifoldEdges", result.ToText());

            // Every named fix is a real repair step that removes the issue.
            var fixedMesh = SoftBodyMeshRepair.Repair(ProceduralMeshes.BrokenScan(), Settings(), new BuildReport());
            var after = MeshValidator.Validate(fixedMesh, Settings());
            Assert.IsFalse(after.Has(ValidationCode.DuplicateVertices));
            Assert.IsFalse(after.Has(ValidationCode.DegenerateTriangles));
            Assert.IsFalse(after.Has(ValidationCode.NonManifoldEdges));
            Assert.IsFalse(after.Has(ValidationCode.InconsistentWinding));
            Assert.IsFalse(after.Has(ValidationCode.OpenBoundary));
        }

        [Test]
        public void OpenBoundarySeverityDependsOnMode()
        {
            var plane = ProceduralMeshes.ValidationShape("plane");
            var auto = MeshValidator.Validate(plane, Settings());
            Assert.AreEqual(SimulationMode.Surface, auto.EffectiveMode);
            Assert.AreEqual(MessageLevel.Info, auto.Find(ValidationCode.OpenBoundary).Value.Severity);

            var s = Settings();
            s.Mode = SimulationMode.Volume;
            var forced = MeshValidator.Validate(plane, s);
            Assert.AreEqual(SimulationMode.Volume, forced.EffectiveMode);
            Assert.AreEqual(MessageLevel.Warning, forced.Find(ValidationCode.OpenBoundary).Value.Severity);
            Assert.IsFalse(forced.Find(ValidationCode.OpenBoundary).Value.AutoFixAvailable, "a large rim cannot be closed automatically");

            var holed = MeshValidator.Validate(ProceduralMeshes.SphereWithHole(), Settings());
            Assert.IsTrue(holed.Find(ValidationCode.OpenBoundary).Value.AutoFixAvailable);
            Assert.AreEqual("CloseSmallHoles", holed.Find(ValidationCode.OpenBoundary).Value.FixName);
        }

        [Test]
        public void EmptyMeshIsAnError()
        {
            var result = MeshValidator.Validate(new MeshData(), Settings());
            Assert.IsTrue(result.HasErrors);
            Assert.IsFalse(result.IsUsable);
            Assert.AreEqual(MessageLevel.Error, result.Find(ValidationCode.NoTriangles).Value.Severity);
            StringAssert.Contains("NOT usable", result.ToText());
        }

        [Test]
        public void DensityScaleAndAttributeHints()
        {
            var s = Settings();
            s.TargetSurfaceTriangles = 1000;
            var dense = MeshValidator.Validate(ProceduralMeshes.ValidationShape("highres"), s);
            Assert.IsTrue(dense.Has(ValidationCode.TooDense));
            Assert.AreEqual(MessageLevel.Info, dense.Find(ValidationCode.TooDense).Value.Severity);
            Assert.IsTrue(dense.Has(ValidationCode.MissingUVs));
            Assert.IsFalse(dense.Has(ValidationCode.MissingNormals));
            Assert.Greater(dense.EstimatedQuestCostMs, 0f);

            var huge = ProceduralMeshes.ScaledRotated(ProceduralMeshes.IcoSphere(1f, 2), new Vec3(200f, 200f, 200f), Vec3.UnitY, 0f);
            var hugeResult = MeshValidator.Validate(huge, Settings());
            Assert.IsTrue(hugeResult.Has(ValidationCode.TinyOrHugeScale));
            Assert.AreEqual(MessageLevel.Warning, hugeResult.Find(ValidationCode.TinyOrHugeScale).Value.Severity);
            Assert.IsFalse(hugeResult.Find(ValidationCode.TinyOrHugeScale).Value.AutoFixAvailable);
            s.NormalizeLargestDimensionTo = 0.3f;
            var withFix = MeshValidator.Validate(huge, s);
            Assert.IsTrue(withFix.Find(ValidationCode.TinyOrHugeScale).Value.AutoFixAvailable);
            Assert.AreEqual("NormalizeScale", withFix.Find(ValidationCode.TinyOrHugeScale).Value.FixName);

            var stretched = ProceduralMeshes.ScaledRotated(ProceduralMeshes.IcoSphere(0.1f, 2), new Vec3(60f, 1f, 1f), Vec3.UnitY, 0f);
            Assert.IsTrue(MeshValidator.Validate(stretched, Settings()).Has(ValidationCode.NonUniformScaleHint));
            Assert.IsFalse(MeshValidator.Validate(ProceduralMeshes.ValidationShape("plane"), Settings()).Has(ValidationCode.NonUniformScaleHint), "a flat square is not stretched");

            var nan = new MeshData(new[] { new Vec3(float.NaN, 0, 0), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, 1) }, new[] { 0, 1, 2, 1, 2, 3, 9, 1, 2 }, "nan");
            var nanResult = MeshValidator.Validate(nan, Settings());
            Assert.IsTrue(nanResult.Has(ValidationCode.NaNPositions));
            Assert.IsTrue(nanResult.Has(ValidationCode.OutOfRangeIndices));
            Assert.AreEqual("ValidateIndices", nanResult.Find(ValidationCode.OutOfRangeIndices).Value.FixName);
        }

        [Test]
        public void MultipleComponentsAndInvertedWinding()
        {
            var two = MeshValidator.Validate(ProceduralMeshes.TwoSpheres(), Settings());
            var comp = two.Find(ValidationCode.MultipleComponents).Value;
            Assert.AreEqual(MessageLevel.Warning, comp.Severity);
            Assert.IsFalse(comp.AutoFixAvailable, "two equal pieces cannot be dropped");

            var inverted = ProceduralMeshes.IcoSphere(0.1f, 2);
            inverted.FlipWinding();
            var inv = MeshValidator.Validate(inverted, Settings());
            Assert.IsTrue(inv.Has(ValidationCode.InvertedWinding));
            Assert.AreEqual("FixWinding", inv.Find(ValidationCode.InvertedWinding).Value.FixName);
        }

        [Test]
        public void ValidateAcceptsAPrecomputedAnalysis()
        {
            var m = ProceduralMeshes.ValidationShape("cube");
            var s = Settings();
            var analysis = SoftBodyMeshAnalyzer.Analyze(m, s);
            var result = MeshValidator.Validate(m, s, analysis);
            Assert.AreSame(analysis, result.Analysis);
            Assert.AreEqual(analysis.EstimatedQuestCostMs(), result.EstimatedQuestCostMs);
            Assert.AreEqual(SimulationMode.Volume, result.EffectiveMode);
            Assert.IsFalse(result.HasWarnings);
        }
    }
}
