using System;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Which side of the tissue a point is on in a gas filled abdomen, in voxels: the surfaces (the lining of the cavity
    /// and the organs) marked where their triangles pass, the inside of every closed organ (what a flood from outside
    /// the organ's own box cannot reach), and for every other voxel the side of its nearest lining voxel (the lining
    /// faces into the cavity: behind it lie the wall and the outside of the body). The lining is open at the back, where
    /// the organs close the cavity, so the side of the nearest surface of any kind would put the gaps behind the organs
    /// and the inside of an organ lying against another into the gas; a flood of the free voxels from the lens leaks
    /// out of the open back. Distances are not kept here (see GapFill.DistanceSquared over <see cref="Surface"/>).
    /// Grids are flat arrays of Nx by Ny by Nz voxels, index (x * Ny + y) * Nz + z.
    /// </summary>
    public sealed class CavityGrid
    {
        public const int Unknown = -1, Gas = 0, OnSurface = 1, Tissue = 2;

        public readonly Vec3 Origin;
        public readonly float Voxel;
        public readonly int Nx, Ny, Nz;
        /// <summary>Voxels a triangle of the lining or of an organ passes through.</summary>
        public readonly bool[] Surface;
        /// <summary>Voxels inside a closed organ.</summary>
        public readonly bool[] OrganInside;
        /// <summary>Which organ (the order AddOrgan was called in, from 1) a voxel is inside; 0 none.</summary>
        public readonly int[] OrganOwner;
        readonly bool[] _lining;
        readonly Vec3[] _liningNormal;
        int[] _nearest;
        float _side = 1f;
        bool _oriented;

        public int Samples { get; private set; }
        public int Organs { get; private set; }
        public int ClosedOrgans { get; private set; }

        public CavityGrid(Vec3 origin, float voxel, int nx, int ny, int nz)
        {
            Origin = origin; Voxel = voxel; Nx = nx; Ny = ny; Nz = nz;
            int n = nx * ny * nz;
            Surface = new bool[n];
            OrganInside = new bool[n];
            OrganOwner = new int[n];
            _lining = new bool[n];
            _liningNormal = new Vec3[n];
        }

        public int Index(int x, int y, int z) => (x * Ny + y) * Nz + z;

        public bool Cell(Vec3 p, out int index)
        {
            int x = (int)Math.Floor((p.x - Origin.x) / Voxel), y = (int)Math.Floor((p.y - Origin.y) / Voxel), z = (int)Math.Floor((p.z - Origin.z) / Voxel);
            index = -1;
            if (x < 0 || y < 0 || z < 0 || x >= Nx || y >= Ny || z >= Nz) return false;
            index = Index(x, y, z);
            return true;
        }

        public Vec3 Centre(int i)
        {
            int z = i % Nz, y = (i / Nz) % Ny, x = i / (Nz * Ny);
            return new Vec3(Origin.x + (x + 0.5f) * Voxel, Origin.y + (y + 0.5f) * Voxel, Origin.z + (z + 0.5f) * Voxel);
        }

        /// <summary>Calls mark for every voxel of this grid a triangle passes through (samples about half a voxel apart).</summary>
        void Raster(Vec3 a, Vec3 b, Vec3 c, Action<int> mark)
        {
            float len = Math.Max((b - a).Length, Math.Max((c - a).Length, (c - b).Length));
            int k = Math.Max(1, Math.Min(200, (int)Math.Ceiling(len / (0.5f * Voxel))));
            for (int i = 0; i <= k; i++)
                for (int j = 0; j <= k - i; j++)
                {
                    Vec3 p = a + (b - a) * ((float)i / k) + (c - a) * ((float)j / k);
                    if (Cell(p, out int idx)) { mark(idx); Samples++; }
                }
        }

        /// <summary>The lining (positions in the grid's frame): surface voxels with the triangles' normals (by winding).</summary>
        public void AddLining(Vec3[] positions, int[] triangles, int count = -1)
        {
            int n = count < 0 ? triangles.Length : count;
            for (int t = 0; t + 2 < n; t += 3)
            {
                Vec3 a = positions[triangles[t]], b = positions[triangles[t + 1]], c = positions[triangles[t + 2]];
                Vec3 normal = Vec3.Cross(b - a, c - a);
                float l = normal.Length;
                if (l < 1e-14f) continue;
                normal = normal / l;
                Raster(a, b, c, i => { Surface[i] = true; _lining[i] = true; _liningNormal[i] += normal; });
            }
            _nearest = null;
            _oriented = false;
        }

        /// <summary>An organ: surface voxels, and its inside when its surface is closed at this voxel size.</summary>
        public void AddOrgan(Vec3[] positions, int[] triangles, int count = -1)
        {
            int n = count < 0 ? triangles.Length : count;
            Organs++;
            if (n < 3) return;
            Vec3 lo = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
            for (int t = 0; t < n; t++) { Vec3 p = positions[triangles[t]]; lo = Vec3.Min(lo, p); hi = Vec3.Max(hi, p); }
            int x0 = Math.Max(0, (int)Math.Floor((lo.x - Origin.x) / Voxel)), y0 = Math.Max(0, (int)Math.Floor((lo.y - Origin.y) / Voxel)), z0 = Math.Max(0, (int)Math.Floor((lo.z - Origin.z) / Voxel));
            int x1 = Math.Min(Nx - 1, (int)Math.Floor((hi.x - Origin.x) / Voxel)), y1 = Math.Min(Ny - 1, (int)Math.Floor((hi.y - Origin.y) / Voxel)), z1 = Math.Min(Nz - 1, (int)Math.Floor((hi.z - Origin.z) / Voxel));
            if (x1 < x0 || y1 < y0 || z1 < z0) return;
            // Its own box with one free voxel all round (the flood starts in a corner of it).
            int mx = x1 - x0 + 3, my = y1 - y0 + 3, mz = z1 - z0 + 3;
            var own = new bool[mx * my * mz];
            for (int t = 0; t + 2 < n; t += 3)
            {
                Vec3 a = positions[triangles[t]], b = positions[triangles[t + 1]], c = positions[triangles[t + 2]];
                Raster(a, b, c, i =>
                {
                    Surface[i] = true;
                    int z = i % Nz, y = (i / Nz) % Ny, x = i / (Nz * Ny);
                    own[((x - x0 + 1) * my + (y - y0 + 1)) * mz + (z - z0 + 1)] = true;
                });
            }
            bool[] outside = GapFill.FloodFrom(own, mx, my, mz, 0, out _, out _);
            if (outside == null) return;
            bool any = false;
            for (int x = 1; x < mx - 1; x++)
                for (int y = 1; y < my - 1; y++)
                    for (int z = 1; z < mz - 1; z++)
                    {
                        int i = (x * my + y) * mz + z;
                        if (own[i] || outside[i]) continue;
                        int at = Index(x + x0 - 1, y + y0 - 1, z + z0 - 1);
                        OrganInside[at] = true;
                        OrganOwner[at] = Organs;
                        any = true;
                    }
            if (any) ClosedOrgans++;
        }

        /// <summary>The nearest lining voxel of every voxel (after the lining is added).</summary>
        public void Finish()
        {
            GapFill.DistanceSquaredNearest(_lining, Nx, Ny, Nz, out _nearest);
        }

        /// <summary>
        /// The lining's side from a point known to be in the gas (the lens): the side its nearest lining voxel faces is
        /// the cavity. False when the point is out of the grid or there is no lining.
        /// </summary>
        public bool Orient(Vec3 gasPoint)
        {
            if (_nearest == null) Finish();
            if (!Cell(gasPoint, out int i)) return false;
            int q = _nearest[i];
            if (q < 0) return false;
            Vec3 n = _liningNormal[q];
            float d = Vec3.Dot(gasPoint - Centre(q), n);
            if (Math.Abs(d) < 1e-12f) return false;
            _side = d > 0f ? 1f : -1f;
            _oriented = true;
            return true;
        }

        public bool Oriented => _oriented;

        /// <summary>Gas, OnSurface or Tissue (inside an organ, or behind the lining: the wall and the outside of the body); Unknown out of the grid or before Orient.</summary>
        public int Where(Vec3 p)
        {
            if (!_oriented || !Cell(p, out int i)) return Unknown;
            return WhereIndex(i);
        }

        public int WhereIndex(int i)
        {
            if (!_oriented) return Unknown;
            if (Surface[i]) return OnSurface;
            if (OrganInside[i]) return Tissue;
            int q = _nearest[i];
            if (q < 0) return Tissue;
            return Vec3.Dot(Centre(i) - Centre(q), _liningNormal[q]) * _side >= 0f ? Gas : Tissue;
        }

        /// <summary>
        /// True when the point lies on the far side of its nearest lining voxel (behind the lining: the wall, the outside
        /// of the body), whatever else is there (a surface, an organ); false in front of it, out of the grid or before
        /// Orient. The parts that lie behind the lining (and move with it when it gives way) are told by this.
        /// </summary>
        public bool BehindLining(Vec3 p)
        {
            if (!_oriented || !Cell(p, out int i)) return false;
            int q = _nearest[i];
            if (q < 0) return false;
            return Vec3.Dot(p - Centre(q), _liningNormal[q]) * _side < 0f;
        }

        /// <summary>Distance (m) from the point to the centre of its nearest lining voxel; float.MaxValue out of the grid or with no lining.</summary>
        public float LiningDistance(Vec3 p)
        {
            if (!Cell(p, out int i)) return float.MaxValue;
            if (_nearest == null) Finish();
            int q = _nearest[i];
            return q < 0 ? float.MaxValue : (p - Centre(q)).Length;
        }

        /// <summary>The organ (from 1, in the order added) the point is inside, 0 none or out of the grid.</summary>
        public int OrganAt(Vec3 p) => Cell(p, out int i) ? OrganOwner[i] : 0;

        /// <summary>How many voxels are of the class (for logs).</summary>
        public int Count(int cls)
        {
            int c = 0;
            for (int i = 0; i < Surface.Length; i++) if (WhereIndex(i) == cls) c++;
            return c;
        }
    }
}
