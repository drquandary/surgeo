using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// Convex hull of a handful of points (a piece of a tetrahedron: up to four corners and a few cut points), by brute
    /// force over point triples. Faces keep all their coplanar points, ordered counter clockwise seen from outside.
    /// </summary>
    public sealed class SmallHull
    {
        public readonly List<Vec3> Points = new List<Vec3>(8);
        /// <summary>Faces: point indices in counter clockwise order seen from outside. Storage is borrowed until the next Build.</summary>
        public readonly List<int[]> Faces = new List<int[]>(8);
        public readonly List<Vec3> Normals = new List<Vec3>(8);
        public readonly List<float> Offsets = new List<float>(8);
        public double Volume;
        private readonly List<int> _on = new List<int>(8);
        private readonly List<(float a, int i)> _angles = new List<(float, int)>(8);
        private readonly Dictionary<int, List<int[]>> _facePool = new Dictionary<int, List<int[]>>();
        private int[] _faceUsed = new int[16];
        private static readonly Comparison<(float a, int i)> AngleOrder = (x, y) => x.a.CompareTo(y.a);

        /// <summary>Builds the hull of pts (duplicates within tol are merged). Returns false when the points span no volume.</summary>
        public unsafe bool Build(IList<Vec3> pts,float tol,CutGeometryKernels.HullFunction kernel=null)
        {
            if(kernel==null || pts.Count>NativeCutGeometry.MaxHullPoints) return BuildReference(pts,tol);
            Vec3* input=stackalloc Vec3[NativeCutGeometry.MaxHullPoints];
            Vec3* points=stackalloc Vec3[NativeCutGeometry.MaxHullPoints];
            Vec3* normals=stackalloc Vec3[NativeCutGeometry.MaxHullFaces];
            float* offsets=stackalloc float[NativeCutGeometry.MaxHullFaces];
            int* sizes=stackalloc int[NativeCutGeometry.MaxHullFaces];
            int* faces=stackalloc int[NativeCutGeometry.MaxHullFaces*NativeCutGeometry.MaxHullPoints];
            for(int i=0;i<pts.Count;i++) input[i]=pts[i];
            var work=new NativeCutGeometry.HullWork { Input=input,Count=pts.Count,Tolerance=tol,
                Points=points,Normals=normals,Offsets=offsets,FaceSizes=sizes,Faces=faces };
            kernel(&work);
            if(work.Overflow!=0) return BuildReference(pts,tol);
            Points.Clear(); Faces.Clear(); Normals.Clear(); Offsets.Clear(); Volume=work.Volume;
            Array.Clear(_faceUsed,0,_faceUsed.Length);
            for(int i=0;i<work.PointCount;i++) Points.Add(points[i]);
            for(int i=0;i<work.FaceCount;i++)
            {
                int count=sizes[i];
                if(_faceUsed.Length<=count) Array.Resize(ref _faceUsed,count*2+1);
                if(!_facePool.TryGetValue(count,out List<int[]> pool)) _facePool[count]=pool=new List<int[]>();
                int slot=_faceUsed[count]++;
                if(slot==pool.Count) pool.Add(new int[count]);
                int[] face=pool[slot];
                for(int j=0;j<count;j++) face[j]=faces[i*NativeCutGeometry.MaxHullPoints+j];
                Faces.Add(face); Normals.Add(normals[i]); Offsets.Add(offsets[i]);
            }
            return work.Valid!=0;
        }

        private bool BuildReference(IList<Vec3> pts, float tol)
        {
            Points.Clear(); Faces.Clear(); Normals.Clear(); Offsets.Clear(); Volume = 0;
            Array.Clear(_faceUsed, 0, _faceUsed.Length);
            for (int point = 0; point < pts.Count; point++)
            {
                Vec3 p = pts[point];
                bool dup = false;
                foreach (Vec3 q in Points) if (Vec3.DistanceSq(p, q) <= tol * tol) { dup = true; break; }
                if (!dup) Points.Add(p);
            }
            int n = Points.Count;
            if (n < 4) return false;
            Vec3 centre = Vec3.Zero;
            foreach (Vec3 p in Points) centre += p;
            centre *= 1f / n;
            float planeTol = tol;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                    for (int k = j + 1; k < n; k++)
                    {
                        Vec3 nn = Vec3.Cross(Points[j] - Points[i], Points[k] - Points[i]);
                        float len = nn.Length;
                        if (len < tol * tol * 1e-3f) continue;
                        nn *= 1f / len;
                        float d = Vec3.Dot(nn, Points[i]);
                        int pos = 0, neg = 0;
                        for (int m = 0; m < n; m++)
                        {
                            float s = Vec3.Dot(nn, Points[m]) - d;
                            if (s > planeTol) pos++; else if (s < -planeTol) neg++;
                        }
                        if (pos > 0 && neg > 0) continue;
                        if (pos == 0 && neg == 0) continue; // all coplanar: no volume
                        if (pos > 0) { nn = -nn; d = -d; }
                        var on = _on;
                        on.Clear();
                        for (int m = 0; m < n; m++) if (Math.Abs(Vec3.Dot(nn, Points[m]) - d) <= planeTol) on.Add(m);
                        // The same face again (from another triple of its points): the same points on it.
                        bool known = false;
                        foreach (int[] f in Faces)
                        {
                            if (f.Length != on.Count) continue;
                            bool same = true;
                            foreach (int m in on) if (Array.IndexOf(f, m) < 0) { same = false; break; }
                            if (same) { known = true; break; }
                        }
                        if (known) continue;
                        Faces.Add(OrderCcw(on, nn));
                        Normals.Add(nn);
                        Offsets.Add(d);
                    }
            if (Faces.Count < 4) { Faces.Clear(); Normals.Clear(); Offsets.Clear(); return false; }
            double vol = 0;
            foreach (int[] f in Faces)
                for (int t = 1; t + 1 < f.Length; t++)
                    vol += Vec3.Dot(Points[f[0]] - centre, Vec3.Cross(Points[f[t]] - centre, Points[f[t + 1]] - centre)) / 6.0;
            Volume = vol;
            return vol > 0;
        }

        private int[] OrderCcw(List<int> idx, Vec3 normal)
        {
            Vec3 c = Vec3.Zero;
            foreach (int i in idx) c += Points[i];
            c *= 1f / idx.Count;
            Vec3 u = (Points[idx[0]] - c);
            if (u.LengthSq < 1e-30f) u = Math.Abs(normal.x) < 0.9f ? Vec3.Cross(normal, Vec3.UnitX) : Vec3.Cross(normal, Vec3.UnitY);
            u = u.Normalized;
            Vec3 v = Vec3.Cross(normal, u);
            var ang = _angles;
            ang.Clear();
            foreach (int i in idx) { Vec3 d = Points[i] - c; ang.Add(((float)Math.Atan2(Vec3.Dot(d, v), Vec3.Dot(d, u)), i)); }
            ang.Sort(AngleOrder);
            int count = ang.Count;
            if (_faceUsed.Length <= count) Array.Resize(ref _faceUsed, count * 2 + 1);
            if (!_facePool.TryGetValue(count, out List<int[]> pool)) _facePool[count] = pool = new List<int[]>();
            int slot = _faceUsed[count]++;
            if (slot == pool.Count) pool.Add(new int[count]);
            var r = pool[slot];
            for (int i = 0; i < r.Length; i++) r[i] = ang[i].i;
            return r;
        }

        /// <summary>Whether p lies inside the hull (within tol).</summary>
        public bool Contains(Vec3 p, float tol)
        {
            for (int f = 0; f < Faces.Count; f++) if (Vec3.Dot(Normals[f], p) - Offsets[f] > tol) return false;
            return Faces.Count > 0;
        }

        /// <summary>How far p lies outside the hull (0 inside): the largest plane distance.</summary>
        public float Outside(Vec3 p)
        {
            float m = float.NegativeInfinity;
            for (int f = 0; f < Faces.Count; f++) m = Math.Max(m, Vec3.Dot(Normals[f], p) - Offsets[f]);
            return Math.Max(0f, m);
        }
    }
}
