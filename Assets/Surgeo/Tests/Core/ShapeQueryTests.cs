using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;

namespace Surgeo.Tests
{
    /// <summary>
    /// The one sided triangle contact (a static organ's or the lining's triangle with its front): a particle in front is
    /// kept off it as off a two sided triangle; one that got straight behind it (within the back reach) is pushed out to
    /// the front, not on through; one behind it beside the face (by more than 30 % of its depth), or deeper than the reach, is left alone.
    /// </summary>
    public class ShapeQueryTests
    {
        static readonly Vec3 A = new Vec3(0f, 0f, 0f), B = new Vec3(1f, 0f, 0f), C = new Vec3(0f, 1f, 0f);

        [Test]
        public void OneSidedTrianglePushesAParticleBehindItOutToItsFront()
        {
            CollisionShape front = CollisionShape.TriangleFront(A, B, C, new Vec3(0f, 0f, 1f), 0f, 0.1f);

            Assert.IsTrue(ShapeQueries.Penetrates(in front, new Vec3(0.2f, 0.2f, 0.05f), 0.1f, out Vec3 n, out float depth), "in front, within the radius");
            Assert.AreEqual(1f, n.z, 1e-5f);
            Assert.AreEqual(0.05f, depth, 1e-5f);

            Assert.IsTrue(ShapeQueries.Penetrates(in front, new Vec3(0.2f, 0.2f, -0.03f), 0.1f, out n, out depth), "straight behind, within the reach");
            Assert.AreEqual(1f, n.z, 1e-5f, "out to the front");
            Assert.AreEqual(0.13f, depth, 1e-5f, "to a radius in front of it");

            Assert.IsFalse(ShapeQueries.Penetrates(in front, new Vec3(0.2f, 0.2f, -0.3f), 0.1f, out _, out _), "deeper than the reach");
            Assert.IsFalse(ShapeQueries.Penetrates(in front, new Vec3(-0.2f, 0.2f, -0.01f), 0.1f, out _, out _), "behind the plane beside the face");
            Assert.IsTrue(ShapeQueries.Penetrates(in front, new Vec3(-0.005f, 0.2f, -0.03f), 0.1f, out n, out _), "behind it, beside the face by less than 30 % of the depth (a gap between the prisms of curved faces)");
            Assert.AreEqual(1f, n.z, 1e-5f);

            CollisionShape slab = CollisionShape.Triangle(A, B, C, 0f);
            Assert.IsTrue(ShapeQueries.Penetrates(in slab, new Vec3(0.2f, 0.2f, -0.03f), 0.1f, out n, out _));
            Assert.AreEqual(-1f, n.z, 1e-5f, "a two sided triangle pushes it on through");

            Bounds3 b = front.GetBounds();
            Assert.LessOrEqual(b.Min.z, -0.1f + 1e-6f, "the bounds hold the back reach");
        }
    }
}
