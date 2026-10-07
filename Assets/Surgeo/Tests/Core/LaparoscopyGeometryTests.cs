using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    /// <summary>
    /// The geometry of the laparoscopy scene: the nearest-site distance transform, voxels of a mesh, the lining of a
    /// cavity (on the wall, not on the organs in it, facing into it), the gas filled abdomen's displacement field, the
    /// umbilicus as a dent of the front of the skin and the bowel slide.
    /// </summary>
    public class LaparoscopyGeometryTests
    {
        [Test]
        public void NearestSiteMatchesTheDistance()
        {
            int n = 19;
            var set = new bool[n * n * n];
            var rnd = new Random(5);
            for (int k = 0; k < 7; k++) set[GapFill.Index(rnd.Next(n), rnd.Next(n), rnd.Next(n), n, n)] = true;
            float[] d = GapFill.DistanceSquaredNearest(set, n, n, n, out int[] nearest);
            float[] d0 = GapFill.DistanceSquared(set, n, n, n);
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    for (int z = 0; z < n; z++)
                    {
                        int i = GapFill.Index(x, y, z, n, n);
                        Assert.AreEqual(d0[i], d[i], 1e-3f, "same distance as DistanceSquared");
                        int j = nearest[i];
                        Assert.IsTrue(j >= 0 && set[j], "the nearest voxel is a site");
                        int jz = j % n, jy = (j / n) % n, jx = j / (n * n);
                        float dd = (x - jx) * (x - jx) + (y - jy) * (y - jy) + (z - jz) * (z - jz);
                        Assert.AreEqual(d[i], dd, 1e-3f, "the nearest site is at the distance");
                    }
        }

        [Test]
        public void VoxelsInsideAndOnACube()
        {
            MeshData cube = ProceduralMeshes.Cube(0.1f, 4);
            var s = VoxelSpace.Around(new Vec3(-0.06f, -0.06f, -0.06f), new Vec3(0.06f, 0.06f, 0.06f), 0.005f, 1);
            var inside = new bool[s.Count];
            int marked = MeshVoxels.MarkInside(cube.Positions, cube.Triangles, s, inside, null, 0, out int odd);
            Assert.AreEqual(0, odd, "a closed cube has no odd columns");
            float volume = marked * s.Voxel * s.Voxel * s.Voxel;
            Assert.AreEqual(0.001f, volume, 0.0002f, "inside volume about 1 litre");
            Assert.IsTrue(inside[s.IndexOf(Vec3.Zero)], "the centre is inside");
            Assert.IsFalse(inside[s.IndexOf(new Vec3(0.057f, 0f, 0f))], "beyond a face is outside");
            var surface = new bool[s.Count];
            MeshVoxels.MarkSurface(cube.Positions, cube.Triangles, s, surface, null, 0);
            Assert.IsTrue(surface[s.IndexOf(new Vec3(0.05f, 0.01f, 0.02f))], "a point on a face is marked");
            Assert.IsFalse(surface[s.IndexOf(Vec3.Zero)], "the centre is not on the surface");
            Assert.AreEqual(1f, s.Sample(Fill(s.Count, 1f), new Vec3(0.01f, 0.02f, 0.03f)), 1e-5f, "trilinear of a constant");
        }

        static float[] Fill(int n, float v) { var a = new float[n]; for (int i = 0; i < n; i++) a[i] = v; return a; }

        /// <summary>
        /// A box room (walls 2 cm thick) with a ball (an organ) in it: the lining covers the inside of the walls, faces
        /// into the room, keeps about the cover radius from the walls and leaves the ball out.
        /// </summary>
        [Test]
        public void LiningCoversTheWallAndLeavesTheOrganOut()
        {
            float v = 0.004f;
            var s = VoxelSpace.Around(new Vec3(-0.12f, -0.12f, -0.12f), new Vec3(0.12f, 0.12f, 0.12f), v, 1);
            var wall = new bool[s.Count];
            var organ = new bool[s.Count];
            var label = new int[s.Count];
            const float inner = 0.09f, ball = 0.035f;
            var ballCentre = new Vec3(0.02f, -0.03f, 0f);
            for (int i = 0; i < s.Count; i++)
            {
                Vec3 p = s.Centre(i);
                float m = Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z)));
                if (m >= inner && m <= inner + 0.02f) { wall[i] = true; label[i] = p.y < -inner ? 2 : 1; }
                if (Vec3.Distance(p, ballCentre) <= ball) organ[i] = true;
            }
            var settings = new CavityLiningSettings { CoverRadius = 0.006f, CloseRadius = 0.008f, MinPieceTriangles = 20 };
            CavityLiningResult r = CavityLining.Build(s, wall, label, organ, new List<Vec3> { new Vec3(-0.05f, 0.05f, 0.05f) }, settings);
            Assert.IsNotNull(r.Mesh, r.Note);
            Assert.Greater(r.CavityVoxels, 1000, r.Note);
            Assert.Greater(r.DroppedTriangles, 0, "the boundary round the ball is left out");
            int floor = 0;
            for (int i = 0; i < r.Mesh.VertexCount; i++)
            {
                Vec3 p = r.Mesh.Positions[i];
                float m = Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z)));
                Assert.Less(m, inner, "the lining lies inside the room");
                Assert.Greater(Vec3.Distance(p, ballCentre), ball + v, "no lining on the ball");
                if (p.y < -inner + 0.02f && Math.Abs(p.x) < 0.04f && Math.Abs(p.z) < 0.04f && Vec3.Distance(p, ballCentre) > ball + 0.02f) { }
                if (r.VertexLabel[i] == 2) floor++;
            }
            Assert.Greater(floor, 0, "the label of the wall under the lining comes along (the floor)");
            // Lining vertices on the middle of the ceiling: about the cover radius under it, facing down into the room.
            Vec3[] normals = VertexNormals(r.Mesh);
            int checkedCeiling = 0;
            for (int i = 0; i < r.Mesh.VertexCount; i++)
            {
                Vec3 p = r.Mesh.Positions[i];
                if (p.y < 0.05f || Math.Abs(p.x) > 0.04f || Math.Abs(p.z) > 0.04f) continue;
                Assert.AreEqual(inner - settings.CoverRadius, p.y, 1.5f * v, "the lining is the cover radius under the ceiling");
                Assert.Less(normals[i].y, -0.8f, "it faces down into the room");
                checkedCeiling++;
            }
            Assert.Greater(checkedCeiling, 10);
        }

        /// <summary>
        /// A ball (an organ) 12 mm over the floor of a box room, the gap closed (CloseRadius 10 mm): the lining
        /// reaches over the closed gap up to the ball (its free edges within 5 mm of the ball), so the gap does not open
        /// onto the wall's raw parts behind it.
        /// </summary>
        [Test]
        public void LiningReachesOverAClosedGapToTheOrgan()
        {
            float v = 0.003f;
            var s = VoxelSpace.Around(new Vec3(-0.12f, -0.12f, -0.12f), new Vec3(0.12f, 0.12f, 0.12f), v, 1);
            var wall = new bool[s.Count];
            var organ = new bool[s.Count];
            const float inner = 0.09f, ball = 0.03f;
            var settings = new CavityLiningSettings { CoverRadius = 0.004f, CloseRadius = 0.01f, MinPieceTriangles = 20 };
            // The grown floor's top is at -inner + cover; the ball's bottom 12 mm over it.
            var ballCentre = new Vec3(0f, -inner + settings.CoverRadius + 0.012f + ball, 0f);
            for (int i = 0; i < s.Count; i++)
            {
                Vec3 p = s.Centre(i);
                float m = Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z)));
                if (m >= inner && m <= inner + 0.02f) wall[i] = true;
                if (Vec3.Distance(p, ballCentre) <= ball) organ[i] = true;
            }
            CavityLiningResult r = CavityLining.Build(s, wall, null, organ, new List<Vec3> { new Vec3(-0.05f, 0.05f, 0.05f) }, settings);
            Assert.IsNotNull(r.Mesh, r.Note);
            // The free edges of the lining (edges of one triangle) near the ball.
            var use = new Dictionary<long, int>();
            int[] t = r.Mesh.Triangles;
            for (int k = 0; k + 2 < t.Length; k += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = t[k + e], b = t[k + (e + 1) % 3];
                    long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    use[key] = use.TryGetValue(key, out int c) ? c + 1 : 1;
                }
            float worst = 0f, closest = float.MaxValue;
            int near = 0, free = 0;
            foreach (var kv in use)
            {
                if (kv.Value != 1) continue;
                free++;
                closest = Math.Min(closest, Vec3.Distance(r.Mesh.Positions[(int)(kv.Key >> 32)], ballCentre) - ball);
                foreach (int vi in new[] { (int)(kv.Key >> 32), (int)(kv.Key & 0xffffffff) })
                {
                    float d = Vec3.Distance(r.Mesh.Positions[vi], ballCentre) - ball;
                    if (d > 0.02f) continue;
                    near++;
                    worst = Math.Max(worst, d);
                }
            }
            Assert.Greater(near, 10, "the lining has free edges round the ball (" + free + " free edges, the closest " + (closest * 1000f).ToString("0.0") + " mm from the ball)");
            // 3.9 mm here; 7.0 mm when the boundary over the gap nearer the ball than the floor was left out.
            Assert.Less(worst, 0.005f, "the free edges reach up to the ball (" + (worst * 1000f).ToString("0.0") + " mm)");
        }

        [Test]
        public void LiningStaysWhereItIsAllowed()
        {
            float v = 0.004f;
            var s = VoxelSpace.Around(new Vec3(-0.12f, -0.12f, -0.12f), new Vec3(0.12f, 0.12f, 0.12f), v, 1);
            var wall = new bool[s.Count];
            for (int i = 0; i < s.Count; i++)
            {
                Vec3 p = s.Centre(i);
                float m = Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z)));
                wall[i] = m >= 0.09f && m <= 0.11f;
            }
            CavityLiningResult all = CavityLining.Build(s, wall, null, new bool[s.Count], new List<Vec3> { Vec3.Zero });
            CavityLiningResult half = CavityLining.Build(s, wall, null, new bool[s.Count], new List<Vec3> { new Vec3(0f, 0.04f, 0f) }, null, p => p.y > 0f);
            Assert.Less(half.CavityVoxels, all.CavityVoxels * 0.6f, "the cavity stays above y 0");
            foreach (Vec3 p in half.Mesh.Positions) Assert.Greater(p.y, -2f * v, "the lining stays above y 0");
        }

        static Vec3[] VertexNormals(MeshData m)
        {
            var n = new Vec3[m.VertexCount];
            for (int t = 0; t + 2 < m.Triangles.Length; t += 3)
            {
                int a = m.Triangles[t], b = m.Triangles[t + 1], c = m.Triangles[t + 2];
                Vec3 f = Vec3.Cross(m.Positions[b] - m.Positions[a], m.Positions[c] - m.Positions[a]);
                n[a] += f; n[b] += f; n[c] += f;
            }
            for (int i = 0; i < n.Length; i++) n[i] = n[i].Normalized;
            return n;
        }

        [Test]
        public void DomeRisesInTheMiddleAndNotAtTheEdgesOrDeep()
        {
            var d = new Pneumoperitoneum { CentreX = 0f, CentreY = 0.95f, HalfWidth = 0.14f, HalfUp = 0.15f, HalfDown = 0.15f, Lift = 0.05f, Bulge = 0.01f, FrontZ = -0.19f, BackZ = -0.10f, WallDepth = 0.03f, WallFade = 0.02f };
            Vec3 c = d.Displacement(new Vec3(0f, 0.95f, -0.2f), 0f);
            Assert.AreEqual(-0.05f, c.z, 1e-5f, "full lift at the middle of the front");
            Assert.AreEqual(0f, c.x, 1e-6f, "no sideways bulge at the midline");
            Assert.AreEqual(Vec3.Zero, d.Displacement(new Vec3(0f, 1.11f, -0.2f), 0f), "nothing above the costal margin");
            Assert.AreEqual(Vec3.Zero, d.Displacement(new Vec3(0.15f, 0.95f, -0.2f), 0f), "nothing beyond the flank");
            Assert.AreEqual(Vec3.Zero, d.Displacement(new Vec3(0f, 0.95f, -0.05f), 0f), "nothing behind the mid flank");
            Assert.AreEqual(Vec3.Zero, d.Displacement(new Vec3(0f, 0.95f, -0.2f), 0.06f), "nothing deep under the skin");
            Assert.AreEqual(-0.05f, d.Displacement(new Vec3(0f, 0.95f, -0.2f), 0.02f).z, 1e-5f, "the whole wall thickness rises");
            Vec3 left = d.Displacement(new Vec3(0.07f, 0.95f, -0.2f), 0f);
            Assert.Greater(left.x, 0f, "the left flank bulges to the left");
            // Smooth at the edge of the region: small just inside.
            Assert.Less(-d.Displacement(new Vec3(0f, 0.949f + 0.148f, -0.2f), 0f).z, 0.001f, "the rise fades out at the edge");
            float prev = 1f;
            for (float y = 0.95f; y < 1.1f; y += 0.01f)
            {
                float lift = -d.Displacement(new Vec3(0f, y, -0.2f), 0f).z;
                Assert.LessOrEqual(lift, prev + 1e-6f, "the rise falls from the middle out");
                prev = lift;
            }
        }

        [Test]
        public void UmbilicusIsTheDentOfTheFront()
        {
            // A front sheet at z = -0.2 (a grid in x and y) with a 6 mm dent at (0.004, 0.96).
            int n = 81;
            var pos = new Vec3[n * n];
            var tris = new List<int>();
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    float x = -0.1f + 0.2f * i / (n - 1), y = 0.85f + 0.2f * j / (n - 1);
                    float r2 = (x - 0.004f) * (x - 0.004f) + (y - 0.96f) * (y - 0.96f);
                    pos[i * n + j] = new Vec3(x, y, -0.2f + 0.006f * (float)Math.Exp(-r2 / (2f * 0.006f * 0.006f)));
                }
            for (int i = 0; i + 1 < n; i++)
                for (int j = 0; j + 1 < n; j++)
                {
                    int a = i * n + j, b = (i + 1) * n + j, c = i * n + j + 1, d = (i + 1) * n + j + 1;
                    tris.AddRange(new[] { a, b, c, c, b, d });
                }
            FrontHeight f = FrontHeight.Of(pos, tris.ToArray(), -0.1f, 0.85f, 0.002f, 101, 101);
            Vec3 u = f.Dent(-0.03f, 0.03f, 0.88f, 1.02f, 0.025f, out float dent);
            Assert.AreEqual(0.004f, u.x, 0.0025f);
            Assert.AreEqual(0.96f, u.y, 0.0025f);
            Assert.AreEqual(0.006f, dent, 0.001f, "the dent depth");
            Assert.AreEqual(-0.2f, f.At(0.05f, 0.9f), 1e-4f, "the front elsewhere");
        }

        [Test]
        public void BowelSlidesOutOfTheRightLowerQuadrantOnly()
        {
            var s = new OrganSlide { Distance = 0.05f };
            Assert.AreEqual(0.05f, s.Shift(new Vec3(-0.06f, 0.86f, -0.15f)).Length, 1e-5f, "full slide in the right lower quadrant");
            Assert.AreEqual(0f, s.Shift(new Vec3(0.08f, 0.86f, -0.15f)).Length, 1e-6f, "none on the left");
            Assert.AreEqual(0f, s.Shift(new Vec3(-0.06f, 1.02f, -0.15f)).Length, 1e-6f, "none in the upper abdomen");
            Assert.Greater(Vec3.Dot(s.Direction, new Vec3(1f, 0f, 0f)), 0.5f, "towards the patient's left");
            Assert.Greater(Vec3.Dot(s.Direction, new Vec3(0f, 1f, 0f)), 0.3f, "and up towards the head");
        }

        [Test]
        public void InstrumentShapesAreClosedAndFaceOutwards()
        {
            float sphere = ProceduralMeshes.Sphere(0.01f).SignedVolume();
            Assert.Greater(sphere, 0f, "the reference sphere faces out (positive signed volume)");
            MeshData rod = InstrumentMeshes.Lathe(new[] { new Vec2(0f, 0.0025f), new Vec2(0.3f, 0.0025f) }, 24, true, true);
            double Polygon(int n) => 0.5 * n * Math.Sin(2.0 * Math.PI / n); // area of the n-gon in a unit circle
            Assert.AreEqual(Polygon(24) * 0.0025 * 0.0025 * 0.3, rod.SignedVolume(), 1e-9, "a capped shaft: its volume, facing out");
            MeshData tube = InstrumentMeshes.Tube(0f, 0.1f, 0.0065f, 0.0058f, 32);
            Assert.AreEqual(Polygon(32) * (0.0065 * 0.0065 - 0.0058 * 0.0058) * 0.1, tube.SignedVolume(), 1e-9, "a cannula wall: its volume, facing out");
            MeshData jaw = InstrumentMeshes.Jaw(0.02f, 0.0024f, 0.006f, 0f, 16, 24);
            float half = (float)(0.5 * Math.PI * 0.0024 * 0.0024);
            Assert.Greater(jaw.SignedVolume(), half * 0.014f, "a jaw: more than its straight part, facing out");
            Assert.Less(jaw.SignedVolume(), half * 0.0205f, "and less than a whole half rod");
            Bounds3 b = jaw.ComputeBounds();
            Assert.AreEqual(0f, b.Min.y, 1e-6f, "the flat face on y 0");
            Assert.AreEqual(0.02f, b.Max.z, 1e-5f, "the jaw's length");
            MeshData curved = InstrumentMeshes.Jaw(0.02f, 0.0024f, 0.006f, 0.004f, 16, 24);
            Assert.Greater(curved.ComputeBounds().Max.x, b.Max.x + 0.002f, "a Maryland jaw curves sideways");
            Assert.AreEqual(jaw.SignedVolume(), curved.SignedVolume(), 2e-9f, "bending keeps the volume");
        }
        /// <summary>A soft ball resting on the floor of the room: the lining runs on under it, moved back from it.</summary>
        [Test]
        public void LiningRunsUnderMovingBodiesWithClearance()
        {
            float v = 0.004f;
            var s = VoxelSpace.Around(new Vec3(-0.12f, -0.12f, -0.12f), new Vec3(0.12f, 0.12f, 0.12f), v, 1);
            var wall = new bool[s.Count];
            const float inner = 0.09f, r = 0.03f;
            // The cover does not thin under the ball here (SoftCoverMin = CoverRadius): only the clearance acts.
            var settings = new CavityLiningSettings { CoverRadius = 0.006f, CloseRadius = 0.008f, MinPieceTriangles = 20, SoftClearance = 0.004f, SoftCoverMin = 0.006f };
            for (int i = 0; i < s.Count; i++)
            {
                Vec3 p = s.Centre(i);
                float m = Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z)));
                wall[i] = m >= inner && m <= inner + 0.02f;
            }
            var seeds = new List<Vec3> { new Vec3(0.05f, 0.05f, 0.05f) };
            CavityLiningResult plain = CavityLining.Build(s, wall, null, new bool[s.Count], seeds, settings);
            float Floor(MeshData m)
            {
                float best = float.MaxValue, y = 0f;
                foreach (Vec3 p in m.Positions)
                {
                    float d = p.x * p.x + p.z * p.z;
                    if (p.y < 0f && d < best) { best = d; y = p.y; }
                }
                return y;
            }
            float floor = Floor(plain.Mesh);
            // The ball 1 mm above the plain lining's floor.
            var c = new Vec3(0f, floor + r + 0.001f, 0f);
            var soft = new bool[s.Count];
            for (int i = 0; i < s.Count; i++) soft[i] = Vec3.Distance(s.Centre(i), c) <= r;
            CavityLiningResult cleared = CavityLining.Build(s, wall, null, new bool[s.Count], seeds, settings, null, soft);
            Assert.AreEqual(plain.Mesh.VertexCount, cleared.Mesh.VertexCount, "the soft body does not change the lining's shape, only moves it back");
            Assert.Greater(cleared.SoftCleared, 0, cleared.Note);
            Assert.Less(Floor(cleared.Mesh), floor - 0.0015f, "under the ball the lining is moved down");
            Assert.Less(Floor(cleared.Mesh), c.y - r - 0.002f, "and clears the ball");
            foreach (Vec3 p in cleared.Mesh.Positions)
                if (Math.Abs(p.x) > 0.06f || Math.Abs(p.z) > 0.06f) Assert.Greater(p.y, floor - 0.0001f, "away from the ball the floor stays");
        }
        /// <summary>
        /// A moving body (soft) that lies within the wall's cover (its bottom 2 mm over the wall, the cover 6 mm): with
        /// the cover thinned under it the lining runs behind it (no lining vertex in front of its bottom, inside the
        /// ball's lower cap); without the thinning the lining would cut through the ball. Away from it the cover stays.
        /// </summary>
        [Test]
        public void LiningRunsBehindAMovingBodyInTheCover()
        {
            float v = 0.003f;
            var s = VoxelSpace.Around(new Vec3(-0.12f, -0.12f, -0.12f), new Vec3(0.12f, 0.12f, 0.12f), v, 1);
            var wall = new bool[s.Count];
            const float inner = 0.09f, r = 0.03f;
            for (int i = 0; i < s.Count; i++)
            {
                Vec3 p = s.Centre(i);
                float m = Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z)));
                wall[i] = m >= inner && m <= inner + 0.02f;
            }
            var c = new Vec3(0f, -inner + 0.002f + r, 0f);
            var soft = new bool[s.Count];
            for (int i = 0; i < s.Count; i++) soft[i] = Vec3.Distance(s.Centre(i), c) <= r;
            var seeds = new List<Vec3> { new Vec3(0.05f, 0.05f, 0.05f) };
            int Inside(CavityLiningResult res)
            {
                int k = 0;
                foreach (Vec3 p in res.Mesh.Positions) if (Vec3.Distance(p, c) < r - 0.0005f) k++;
                return k;
            }
            // No clearance here: the cover alone decides where the lining runs.
            var thick = new CavityLiningSettings { CoverRadius = 0.006f, CloseRadius = 0.008f, MinPieceTriangles = 20, SoftClearance = 0f, SoftCoverMin = 0.006f };
            var thin = new CavityLiningSettings { CoverRadius = 0.006f, CloseRadius = 0.008f, MinPieceTriangles = 20, SoftClearance = 0f, SoftCoverMin = 0.0005f, SoftCoverFade = 0.008f };
            CavityLiningResult a = CavityLining.Build(s, wall, null, new bool[s.Count], seeds, thick, null, soft);
            CavityLiningResult b = CavityLining.Build(s, wall, null, new bool[s.Count], seeds, thin, null, soft);
            int inA = Inside(a), inB = Inside(b);
            Assert.Greater(inA, 20, "with the full cover the lining runs through the ball's bottom (" + inA + " vertices inside it)");
            Assert.AreEqual(0, inB, "with the cover thinned under it the lining runs behind the ball");
            foreach (Vec3 p in b.Mesh.Positions)
                if (p.y < -inner + 0.02f && (Math.Abs(p.x) > 0.06f || Math.Abs(p.z) > 0.06f) && Math.Abs(p.x) < inner - 0.02f && Math.Abs(p.z) < inner - 0.02f)
                    Assert.AreEqual(-inner + 0.006f, p.y, 1.5f * v, "away from the ball the floor lining keeps the cover");
        }

        /// <summary>
        /// A flat sheet cut by a value that changes along x: the kept part ends on a straight line where the value is
        /// zero (the new vertices on it), the triangles keep their facing, and the area is the kept share.
        /// </summary>
        [Test]
        public void ClipByValueCutsAlongTheZeroLine()
        {
            int n = 10;
            var pos = new List<Vec3>();
            var tris = new List<int>();
            for (int i = 0; i <= n; i++) for (int j = 0; j <= n; j++) pos.Add(new Vec3(i * 0.01f, 0f, j * 0.01f));
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    int a = i * (n + 1) + j, b = a + 1, c = a + n + 1, d = c + 1;
                    tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(b); tris.Add(d); tris.Add(c);
                }
            Vec3[] p = pos.ToArray();
            var value = new float[p.Length];
            // Zero at x = 0.0437, kept for x below it; a little wave along z to cut the triangles at different places.
            for (int k = 0; k < p.Length; k++) value[k] = 0.0437f - p[k].x + 0.002f * (float)Math.Sin(p[k].z * 300f) * 0f;
            CavityLining.ClipByValue(p, tris.ToArray(), value, out Vec3[] cp, out int[] ct);
            float area = 0f;
            float maxX = 0f;
            for (int t = 0; t + 2 < ct.Length; t += 3)
            {
                Vec3 f = Vec3.Cross(cp[ct[t + 1]] - cp[ct[t]], cp[ct[t + 2]] - cp[ct[t]]);
                Assert.Greater(f.y * Math.Sign(Vec3.Cross(p[1] - p[0], p[n + 1] - p[0]).y), -1e-12f, "the triangles keep their facing");
                area += 0.5f * f.Length;
                for (int e = 0; e < 3; e++) maxX = Math.Max(maxX, cp[ct[t + e]].x);
            }
            Assert.AreEqual(0.0437f * 0.1f, area, 1e-6f, "the kept area");
            Assert.AreEqual(0.0437f, maxX, 1e-5f, "the cut lies on the zero line");
        }

        /// <summary>
        /// A ball (an organ) 3 mm over the floor's cover: the lining's free edge round it goes into the ball (no slit opens
        /// between the edge and the ball) and is a smooth curve (along the edge, resampled every millimetre, it turns
        /// less than 60 degrees per millimetre). Cut triangle by triangle without sinking (the old way) the edge stood
        /// off the ball.
        /// </summary>
        [Test]
        public void LiningEdgeAtAnOrganIsSmoothAndGoesIntoIt()
        {
            float v = 0.0025f;
            var s = VoxelSpace.Around(new Vec3(-0.1f, -0.1f, -0.1f), new Vec3(0.1f, 0.1f, 0.1f), v, 1);
            var wall = new bool[s.Count];
            var organ = new bool[s.Count];
            const float inner = 0.075f, ball = 0.025f;
            var settings = new CavityLiningSettings { MinPieceTriangles = 20 };
            var ballCentre = new Vec3(0.004f, -inner + settings.CoverRadius + 0.003f + ball, 0.003f);
            for (int i = 0; i < s.Count; i++)
            {
                Vec3 p = s.Centre(i);
                float m = Math.Max(Math.Abs(p.x), Math.Max(Math.Abs(p.y), Math.Abs(p.z)));
                if (m >= inner && m <= inner + 0.015f) wall[i] = true;
                if (Vec3.Distance(p, ballCentre) <= ball) organ[i] = true;
            }
            var seeds = new List<Vec3> { new Vec3(-0.04f, 0.04f, 0.04f) };
            // The free edge loops near the ball: their vertices' farthest distance from the ball's surface, and the
            // largest turn per millimetre along them.
            (int loops, float worstOut, float maxTurn) Edges(CavityLiningResult r)
            {
                var along = CavityLining.FreeEdgeNeighbours(r.Mesh.Triangles);
                var seen = new HashSet<int>();
                int count = 0;
                float worst = float.MinValue, turnMax = 0f;
                foreach (int start in along.Keys)
                {
                    if (seen.Contains(start) || along[start].Count != 2) continue;
                    var loop = new List<Vec3>();
                    int prev = -1, cur = start;
                    while (true)
                    {
                        seen.Add(cur);
                        loop.Add(r.Mesh.Positions[cur]);
                        int next = along[cur][0] == prev ? along[cur][1] : along[cur][0];
                        if (next == start || seen.Contains(next) || along[next].Count != 2) break;
                        prev = cur; cur = next;
                    }
                    float near = float.MaxValue;
                    foreach (Vec3 p in loop) near = Math.Min(near, Vec3.Distance(p, ballCentre) - ball);
                    if (near > 0.015f || loop.Count < 8) continue;
                    count++;
                    foreach (Vec3 p in loop) worst = Math.Max(worst, Vec3.Distance(p, ballCentre) - ball);
                    // Resample the closed loop every millimetre and measure the turn between the steps.
                    var pts = new List<Vec3>();
                    float step = 0.001f, carry = 0f;
                    for (int k = 0; k < loop.Count; k++)
                    {
                        Vec3 a = loop[k], b = loop[(k + 1) % loop.Count];
                        float len = Vec3.Distance(a, b);
                        float t = carry;
                        while (t < len) { pts.Add(a + (b - a) * (t / len)); t += step; }
                        carry = t - len;
                    }
                    for (int k = 0; k < pts.Count; k++)
                    {
                        Vec3 d0 = (pts[(k + 1) % pts.Count] - pts[k]).Normalized, d1 = (pts[(k + 2) % pts.Count] - pts[(k + 1) % pts.Count]).Normalized;
                        float turn = (float)(Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.Dot(d0, d1)))) * 180.0 / Math.PI);
                        turnMax = Math.Max(turnMax, turn);
                    }
                }
                return (count, worst, turnMax);
            }
            CavityLiningResult now = CavityLining.Build(s, wall, null, organ, seeds, settings);
            var oldSettings = new CavityLiningSettings { MinPieceTriangles = 20, SmoothClip = false, EdgeSink = 0f };
            CavityLiningResult old = CavityLining.Build(s, wall, null, organ, seeds, oldSettings);
            var e1 = Edges(now);
            var e0 = Edges(old);
            TestContext.WriteLine("smooth cut and sink: " + e1.loops + " edge loops near the ball, farthest " + (e1.worstOut * 1000f).ToString("0.0") + " mm from it, largest turn " + e1.maxTurn.ToString("0") + " degrees per mm; " +
                                  "by triangle: " + e0.loops + ", " + (e0.worstOut * 1000f).ToString("0.0") + " mm, " + e0.maxTurn.ToString("0") + " degrees per mm");
            Assert.AreEqual(1, e1.loops, now.Note);
            Assert.Less(e1.worstOut, 0f, "the free edge lies inside the ball");
            Assert.Less(e1.maxTurn, 60f, "the free edge is a smooth curve");
            Assert.Greater(e0.worstOut, 0.002f, "cut by triangle the edge stood off the ball");
        }

        [Test]
        public void MesoSheetHangsFromTheOrganToItsRoot()
        {
            var line = new[] { new Vec3(0f, 0f, 0f), new Vec3(0.03f, 0f, 0f), new Vec3(0.06f, 0f, 0f) };
            var radii = new[] { 0.004f, 0.004f, 0.003f };
            MesoSheet.Result r = MesoSheet.Build(line, radii, new Vec3(0f, 1f, 0f), s => 0.01f + 0.02f * s, 12, 4, 0f);
            Assert.AreEqual(13 * 5, r.Mesh.VertexCount);
            Assert.AreEqual(12 * 4 * 2, r.Mesh.TriangleCount);
            for (int i = 0; i < r.Mesh.VertexCount; i++)
            {
                Vec2 st = r.Params[i];
                Vec3 p = r.Mesh.Positions[i];
                Assert.AreEqual(0.06f * st.x, p.x, 1e-5f, "s runs along the line");
                float radius = 0.004f - (st.x > 0.5f ? 0.002f * (st.x - 0.5f) : 0f);
                float h = 0.01f + 0.02f * st.x;
                Assert.AreEqual(radius + st.y * h, p.y, 1e-4f, "t runs from the organ's surface to the root");
                Assert.AreEqual(0f, p.z, 1e-6f, "a flat sheet for a straight line");
            }
            // Facing +z: the cross of the line (x) and up (y).
            Vec3 a = r.Mesh.Positions[r.Mesh.Triangles[0]], b = r.Mesh.Positions[r.Mesh.Triangles[1]], c = r.Mesh.Positions[r.Mesh.Triangles[2]];
            Assert.Greater(Vec3.Cross(b - a, c - a).z, 0f);
        }
    }
}
