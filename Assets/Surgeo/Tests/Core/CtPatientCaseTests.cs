using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Anatomy;

namespace Surgeo.Tests
{
    /// <summary>A CT patient case (ct2mesh organs in the BodyParts3D frame) and which BodyParts3D parts its organs replace.</summary>
    public class CtPatientCaseTests
    {
        static readonly string[] Tsv =
        {
            "# case\ts1086_out",
            "# source\tct2mesh",
            "# anchor\tgallbladder\tFJ2817",
            "# shift_mm\t38.1\t-116.43\t1455.52",
            "layer\tfile\tdensity\tvolume_cm3\tfaces\twatertight\tdropped_pieces\tct_qa_passed\tusable\tnote",
            "liver\tCT_liver.obj\t1.0742\t1921.1\t39964\t1\t1\t0\t1\tct2mesh: too many components (2 > 1); kept the largest piece",
            "gallbladder\tCT_gallbladder.obj\t1.0242\t69.3\t12000\t1\t0\t1\t1\t",
            "bowel\tCT_bowel.obj\t1.03\t0\t40000\t0\t0\t0\t0\tnot watertight",
            "kidney_left\tCT_kidney_left.obj\t1.05\t210\t30000\t0\t0\t0\t0\tnot watertight",
        };

        static readonly List<(string id, string look)> Parts = new List<(string, string)>
        {
            ("FJ2818", "Liver"), ("FJ2819", "Liver"), ("FJ2816", "Liver"),
            ("FJ2817", "Bile"), ("FJ3080", "Bile"), ("FJ3145", "Kidney"), ("FJ2810", "Skin"),
        };

        [Test]
        public void ParsesHeaderAndLayers()
        {
            CtPatientCase c = CtPatientCase.Parse(Tsv);
            Assert.AreEqual("s1086_out", c.CaseId);
            Assert.AreEqual("gallbladder", c.AnchorLayer);
            Assert.AreEqual("FJ2817", c.AnchorPartId);
            Assert.AreEqual(1455.52f, c.ShiftMm.z, 1e-3f);
            Assert.AreEqual(4, c.Layers.Count);
            CtPatientLayer liver = c.Find("LIVER");
            Assert.IsTrue(liver.Usable);
            Assert.IsFalse(liver.CtQaPassed);
            Assert.AreEqual(1.0742f, liver.Density, 1e-5f);
            Assert.AreEqual(1, liver.DroppedPieces);
        }

        [Test]
        public void RasTurnsHalfAboutTheLongAxis()
        {
            // A liver point on the patient's right and in front (RAS +x, +y) lands at BodyParts3D -x (right), -y (front).
            Vec3 p = CtPatientCase.RasToBodyParts3D(new Vec3(67.7f, 21.7f, -325.3f));
            Assert.AreEqual(-67.7f, p.x, 1e-4f);
            Assert.AreEqual(-21.7f, p.y, 1e-4f);
            Assert.AreEqual(-325.3f, p.z, 1e-4f);
            // A half turn keeps handedness: the triple product of the turned axes stays +1.
            Vec3 ex = CtPatientCase.RasToBodyParts3D(new Vec3(1, 0, 0)), ey = CtPatientCase.RasToBodyParts3D(new Vec3(0, 1, 0)), ez = CtPatientCase.RasToBodyParts3D(new Vec3(0, 0, 1));
            Assert.AreEqual(1f, Vec3.Dot(Vec3.Cross(ex, ey), ez), 1e-6f);
        }

        [Test]
        public void PlanKeepsSinglePartIdsAndMergesTheLiverSegments()
        {
            CtPatientCase c = CtPatientCase.Parse(Tsv);
            var notes = new List<string>();
            List<CtAnatomyMap.Replacement> plan = CtAnatomyMap.Plan(c, Parts, false, notes);
            Assert.AreEqual(2, plan.Count, string.Join("\n", notes));

            CtAnatomyMap.Replacement liver = plan.Find(r => r.Layer.Name == "liver");
            Assert.AreEqual("CT_liver", liver.PartId);
            Assert.AreEqual("Liver", liver.Look);
            CollectionAssert.AreEquivalent(new[] { "FJ2818", "FJ2819", "FJ2816" }, liver.Removed);

            CtAnatomyMap.Replacement gb = plan.Find(r => r.Layer.Name == "gallbladder");
            Assert.AreEqual("FJ2817", gb.PartId);
            Assert.AreEqual("Bile", gb.Look);
            Assert.AreEqual(0, gb.Removed.Count);

            // The bowel has no single counterpart; the unusable left kidney keeps its BodyParts3D part.
            Assert.IsTrue(notes.Exists(n => n.StartsWith("bowel: no BodyParts3D counterpart")));
            Assert.IsTrue(notes.Exists(n => n.StartsWith("kidney_left: not usable")));
        }

        [Test]
        public void UnusableLayersComeInOnlyWhenAllowed()
        {
            CtPatientCase c = CtPatientCase.Parse(Tsv);
            List<CtAnatomyMap.Replacement> plan = CtAnatomyMap.Plan(c, Parts, true, null);
            Assert.IsTrue(plan.Exists(r => r.Layer.Name == "kidney_left" && r.PartId == "FJ3145"));
        }

        [Test]
        public void VesselsInsideTheLiverGoWithItAndTheHilumStays()
        {
            Assert.IsTrue(CtAnatomyMap.IsInsideLiver("Right hepatic vein", "Vein"));
            Assert.IsTrue(CtAnatomyMap.IsInsideLiver("Tributary of middle hepatic vein", "Vein"));
            Assert.IsTrue(CtAnatomyMap.IsInsideLiver("Caudate lobe branch of right hepatic artery", "Artery"));
            Assert.IsTrue(CtAnatomyMap.IsInsideLiver("Anterior superior tributary of right hepatic biliary tree", "Bile"));
            Assert.IsFalse(CtAnatomyMap.IsInsideLiver("Hepatic portal vein", "Vein"));
            Assert.IsFalse(CtAnatomyMap.IsInsideLiver("Hepatic artery proper", "Artery"));
            Assert.IsFalse(CtAnatomyMap.IsInsideLiver("Common hepatic duct", "Bile"));
            Assert.IsFalse(CtAnatomyMap.IsInsideLiver("Cystic duct", "Bile"));
            Assert.IsFalse(CtAnatomyMap.IsInsideLiver("Hepatovenous segment IV", "Liver"));
        }

        [Test]
        public void ParseRefusesATableWithoutColumns()
        {
            Assert.Throws<System.FormatException>(() => CtPatientCase.Parse(new[] { "# case\tx" }));
        }
    }
}
