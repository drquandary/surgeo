using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Surgeo.Tests
{
    /// <summary>
    /// HoldTargetJob: a hold's target inside a sphere's field is put out of it (Extra past its surface), and one that would
    /// have to go out farther than twice Far goes over to its particle, put out; a target already outside, or one of a tie owner's holds, is left.
    /// </summary>
    public class HoldTargetJobTests
    {
        const float R = 0.03f, Cell = 0.002f;

        [Test]
        public void PutsTargetsOutOfTheField()
        {
            int3 dims = new int3(50, 50, 50);
            float3 origin = new float3(-0.05f, -0.05f, -0.05f);
            var dist = new NativeArray<float>(dims.x * dims.y * dims.z, Allocator.TempJob);
            for (int z = 0; z < dims.z; z++)
                for (int y = 0; y < dims.y; y++)
                    for (int x = 0; x < dims.x; x++)
                        dist[x + y * dims.x + z * dims.x * dims.y] = math.length(origin + new float3(x, y, z) * Cell) - R;
            var baseDepth = new NativeArray<float>(4, Allocator.TempJob);
            var inv = new NativeArray<float>(4, Allocator.TempJob);
            var pos = new NativeArray<Vec3>(4, Allocator.TempJob);
            var att = new NativeArray<AttachmentConstraintData>(4, Allocator.TempJob);
            var stats = new NativeArray<int>(3, Allocator.TempJob);
            var skip = new NativeArray<int>(1, Allocator.TempJob);
            try
            {
                for (int i = 0; i < 4; i++) inv[i] = 1f;
                skip[0] = 7;   // a loop's owner: its hold is left where it is
                pos[0] = new Vec3(R + 0.002f, 0f, 0f);
                pos[1] = new Vec3(0f, R + 0.002f, 0f);
                pos[2] = new Vec3(0f, 0f, R + 0.01f);
                att[0] = new AttachmentConstraintData(0, new Vec3(R - 0.002f, 0f, 0f), 1e-6f, 1f, 1);   // 2 mm in
                att[1] = new AttachmentConstraintData(1, new Vec3(0f, 0.005f, 0f), 1e-6f, 1f, 1);       // 25 mm in: far
                att[2] = new AttachmentConstraintData(2, new Vec3(0f, 0f, R + 0.005f), 1e-6f, 1f, 1);   // outside
                pos[3] = new Vec3(-R - 0.002f, 0f, 0f);
                att[3] = new AttachmentConstraintData(3, new Vec3(-R + 0.002f, 0f, 0f), 1e-6f, 1f, 7);  // a loop's, 2 mm in
                const float extra = 0.0015f, tol = 0.001f;
                new HoldTargetJob
                {
                    Attachments = att, Positions = pos, InvMass = inv, Stats = stats, Count = 4, HasA = true, HasB = false,
                    Extra = extra, Far = 0.004f, SkipOwners = skip, SkipCount = 1, StiffCompliance = float.MaxValue, SimToWorld = float4x4.identity, WorldToSim = float4x4.identity,
                    BaseA = baseDepth, DistA = dist, OriginA = origin, DimsA = dims, CellA = Cell, ToleranceA = tol,
                    BaseB = baseDepth, DistB = dist, OriginB = origin, DimsB = dims, CellB = Cell, ToleranceB = tol
                }.Schedule(4, 1).Complete();

                Assert.That(att[0].Target.x, Is.EqualTo(R - tol + extra).Within(0.0005f), "2 mm in: put out to the limit and Extra past it");
                Assert.That(att[0].Target.y, Is.EqualTo(0f).Within(1e-4f));
                Assert.That(att[1].Target.y, Is.EqualTo(R + 0.002f).Within(0.0005f), "25 mm in: held where its particle is");
                Assert.That(att[2].Target.z, Is.EqualTo(R + 0.005f), "outside: left as it was");
                Assert.That(att[3].Target.x, Is.EqualTo(-R + 0.002f), "a loop's hold: left as it was");
                Assert.AreEqual(2, stats[0]);
                Assert.AreEqual(1, stats[1]);
            }
            finally
            {
                dist.Dispose(); baseDepth.Dispose(); inv.Dispose(); pos.Dispose(); att.Dispose(); stats.Dispose(); skip.Dispose();
            }
        }
    }
}
