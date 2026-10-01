using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Surgeo.Core.Tissue
{
    /// <summary>Blittable geometry kernels. The runtime supplies Burst entry points; Core retains the reference path.</summary>
    public sealed unsafe class CutGeometryKernels
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void HullFunction(NativeCutGeometry.HullWork* work);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void BindingFunction(NativeCutGeometry.BindingWork* work);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void IndexFunction(NativeCutGeometry.IndexWork* work);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AllocationFunction(NativeCutGeometry.AllocationWork* work);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void DisplacementFunction(NativeCutGeometry.DisplacementWork* work);
        public HullFunction Hull;
        public BindingFunction Bindings;
        public IndexFunction Indices;
        public AllocationFunction Allocation;
        public DisplacementFunction Displacement;
        public bool CacheDrawingIndices=true;
        public static CutGeometryKernels Portable() => new CutGeometryKernels
        { Hull=NativeCutGeometry.BuildHull, Bindings=NativeCutGeometry.Bind, Indices=NativeCutGeometry.AssembleIndices,Allocation=NativeCutGeometry.AllocateRanges,Displacement=NativeCutGeometry.DisplacementBounds };
        public bool Bounds(Vec3[] positions,Vec3[] rest,int restCount,int[] nodes,int[] uses,int count,out Vec3 low,out Vec3 high)
        {
            if(count<0 || count>positions.Length || count>nodes.Length || count>uses.Length || restCount<0 || restCount>rest.Length) throw new ArgumentOutOfRangeException();
            fixed(Vec3* posed=positions,reference=rest)
            fixed(int* map=nodes,active=uses)
            {
                var work=new NativeCutGeometry.DisplacementWork { Positions=posed,Rest=reference,RestCount=restCount,Nodes=map,Uses=active,Count=count };
                Displacement(&work); low=work.Low; high=work.High; return work.Finite!=0;
            }
        }
        public int Allocate(NativeCutGeometry.AllocationRange[] ranges,int rangeCount,int[] sizes,int[] starts,int count)
        {
            if(rangeCount<0 || rangeCount>ranges.Length || count<0 || count>sizes.Length || count>starts.Length) throw new ArgumentOutOfRangeException();
            for(int i=0;i<count;i++) if(sizes[i]<=0) throw new ArgumentException("Drawing ranges must have positive size");
            fixed(NativeCutGeometry.AllocationRange* free=ranges)
            fixed(int* requested=sizes,output=starts)
            {
                var work=new NativeCutGeometry.AllocationWork { Free=free,FreeCount=rangeCount,Sizes=requested,Starts=output,Count=count };
                Allocation(&work); return work.AllocatedVertices;
            }
        }
    }

    public static unsafe class NativeCutGeometry
    {
        public const int MaxHullPoints=16,MaxHullFaces=32;
        public struct DisplacementWork
        {
            public Vec3* Positions;
            public Vec3* Rest;
            public int* Nodes;
            public int* Uses;
            public int Count,RestCount,Finite;
            public Vec3 Low,High;
        }
        public static void DisplacementBounds(DisplacementWork* w)
        {
            w->Finite=1; w->Low=new Vec3(float.PositiveInfinity); w->High=new Vec3(float.NegativeInfinity);
            for(int p=0;p<w->Count;p++)
            {
                if(w->Uses[p]==0) continue;
                int node=w->Nodes[p];
                if(node<0 || node>=w->RestCount) { w->Finite=0; return; }
                Vec3 delta=w->Positions[p]-w->Rest[node];
                float sum=delta.x+delta.y+delta.z;
                if(((*(uint*)&sum)&0x7f800000u)==0x7f800000u) { w->Finite=0; return; }
                w->Low=new Vec3(Math.Min(w->Low.x,delta.x),Math.Min(w->Low.y,delta.y),Math.Min(w->Low.z,delta.z));
                w->High=new Vec3(Math.Max(w->High.x,delta.x),Math.Max(w->High.y,delta.y),Math.Max(w->High.z,delta.z));
            }
        }
        public struct AllocationRange { public int Start,Count; }
        public struct AllocationWork
        {
            public AllocationRange* Free;
            public int FreeCount;
            public int* Sizes;
            public int* Starts;
            public int Count,AllocatedVertices;
        }
        public static void AllocateRanges(AllocationWork* w)
        {
            w->AllocatedVertices=0;
            for(int p=0;p<w->Count;p++)
            {
                int size=w->Sizes[p]; w->Starts[p]=-1;
                for(int i=0;i<w->FreeCount;i++)
                {
                    if(w->Free[i].Count<size) continue;
                    w->Starts[p]=w->Free[i].Start;
                    w->Free[i].Start+=size; w->Free[i].Count-=size;
                    w->AllocatedVertices+=size; break;
                }
            }
        }
        public struct HullWork
        {
            public Vec3* Input;
            public int Count;
            public float Tolerance;
            public Vec3* Points;
            public Vec3* Normals;
            public float* Offsets;
            public int* FaceSizes;
            public int* Faces; // fixed stride MaxHullPoints
            public int PointCount,FaceCount,Valid,Overflow;
            public double Volume;
        }
        public struct BindingCommand
        {
            public int Start,Count,Slot;
            public VnCopy Copy;
            public Vec3 R0,R1,R2,R3;
        }
        public struct BindingWork
        {
            public BindingCommand* Commands;
            public int Count;
            public Vec3* Rest;
            public int* Particles;
            public float* Weights;
            public int* VertexCopy;
            public int* CopyParticles;
            public Mat3* CopyDmInv;
        }
        public struct IndexRange { public int Source,Destination,Count,VertexStart; }
        public struct IndexWork
        {
            public int* Source;
            public int* Destination;
            public IndexRange* Ranges;
            public int Count;
        }

        private static float LengthSq(Vec3 a) => a.x*a.x+a.y*a.y+a.z*a.z;
        private static Vec3 Normalize(Vec3 a)
        {
            float length=(float)Math.Sqrt(LengthSq(a));
            return length>MathUtil.Epsilon ? a/length : Vec3.Zero;
        }

        public static void BuildHull(HullWork* w)
        {
            w->PointCount=0; w->FaceCount=0; w->Valid=0; w->Overflow=0; w->Volume=0;
            if(w->Count>MaxHullPoints) { w->Overflow=1; return; }
            float tol=w->Tolerance,tsq=tol*tol;
            for(int i=0;i<w->Count;i++)
            {
                Vec3 p=w->Input[i]; bool duplicate=false;
                for(int j=0;j<w->PointCount;j++) if(LengthSq(p-w->Points[j])<=tsq) { duplicate=true; break; }
                if(!duplicate) w->Points[w->PointCount++]=p;
            }
            int n=w->PointCount;
            if(n<4) return;
            Vec3 centre=Vec3.Zero;
            for(int i=0;i<n;i++) centre+=w->Points[i];
            centre*=1f/n;
            uint* masks=stackalloc uint[MaxHullFaces];
            int* on=stackalloc int[MaxHullPoints];
            float* angles=stackalloc float[MaxHullPoints];
            for(int i=0;i<n;i++) for(int j=i+1;j<n;j++) for(int k=j+1;k<n;k++)
            {
                Vec3 normal=Vec3.Cross(w->Points[j]-w->Points[i],w->Points[k]-w->Points[i]);
                float len=(float)Math.Sqrt(LengthSq(normal));
                if(len<tsq*1e-3f) continue;
                normal*=1f/len;
                float offset=Vec3.Dot(normal,w->Points[i]);
                int positive=0,negative=0;
                for(int m=0;m<n;m++)
                {
                    float distance=Vec3.Dot(normal,w->Points[m])-offset;
                    if(distance>tol) positive++; else if(distance< -tol) negative++;
                }
                if((positive>0 && negative>0) || (positive==0 && negative==0)) continue;
                if(positive>0) { normal=-normal; offset=-offset; }
                uint mask=0; int count=0;
                for(int m=0;m<n;m++) if(Math.Abs(Vec3.Dot(normal,w->Points[m])-offset)<=tol)
                { mask|=1u<<m; on[count++]=m; }
                bool known=false;
                for(int f=0;f<w->FaceCount;f++) if(masks[f]==mask) { known=true; break; }
                if(known) continue;
                if(w->FaceCount==MaxHullFaces) { w->Overflow=1; return; }
                Vec3 fc=Vec3.Zero;
                for(int q=0;q<count;q++) fc+=w->Points[on[q]];
                fc*=1f/count;
                Vec3 u=w->Points[on[0]]-fc;
                if(LengthSq(u)<1e-30f) u=Math.Abs(normal.x)<.9f ? Vec3.Cross(normal,Vec3.UnitX) : Vec3.Cross(normal,Vec3.UnitY);
                u=Normalize(u); Vec3 v=Vec3.Cross(normal,u);
                for(int q=0;q<count;q++)
                {
                    Vec3 d=w->Points[on[q]]-fc;
                    angles[q]=(float)Math.Atan2(Vec3.Dot(d,v),Vec3.Dot(d,u));
                }
                // The bounded faces have at most sixteen vertices. Preserve the input order for equal angles.
                for(int q=1;q<count;q++)
                {
                    float angle=angles[q]; int index=on[q],at=q;
                    while(at>0 && angles[at-1]>angle) { angles[at]=angles[at-1]; on[at]=on[at-1]; at--; }
                    angles[at]=angle; on[at]=index;
                }
                int face=w->FaceCount++;
                masks[face]=mask; w->FaceSizes[face]=count; w->Normals[face]=normal; w->Offsets[face]=offset;
                for(int q=0;q<count;q++) w->Faces[face*MaxHullPoints+q]=on[q];
            }
            if(w->FaceCount<4) { w->FaceCount=0; return; }
            double volume=0;
            for(int f=0;f<w->FaceCount;f++)
            {
                int* face=w->Faces+f*MaxHullPoints;
                for(int q=1;q+1<w->FaceSizes[f];q++)
                    volume+=Vec3.Dot(w->Points[face[0]]-centre,Vec3.Cross(w->Points[face[q]]-centre,w->Points[face[q+1]]-centre))/6.0;
            }
            w->Volume=volume; w->Valid=volume>0 ? 1 : 0;
        }

        public static void Bind(BindingWork* w)
        {
            for(int command=0;command<w->Count;command++)
            {
                BindingCommand c=w->Commands[command];
                int cb=4*c.Slot;
                w->CopyParticles[cb]=c.Copy.P[0]; w->CopyParticles[cb+1]=c.Copy.P[1];
                w->CopyParticles[cb+2]=c.Copy.P[2]; w->CopyParticles[cb+3]=c.Copy.P[3];
                w->CopyDmInv[c.Slot]=InverseRest(c.R0,c.R1,c.R2,c.R3);
                float volume=Volume(c.R0,c.R1,c.R2,c.R3);
                float scale=Math.Max(LengthSq(c.R1-c.R0),Math.Max(LengthSq(c.R2-c.R0),LengthSq(c.R3-c.R0)));
                bool usable=Math.Abs(volume)>1e-9f*scale*(float)Math.Sqrt(scale);
                float inverse=usable ? 1f/volume : 0;
                for(int v=c.Start;v<c.Start+c.Count;v++)
                {
                    Vec3 p=w->Rest[v]; int b=4*v;
                    w->Particles[b]=c.Copy.P[0]; w->Particles[b+1]=c.Copy.P[1];
                    w->Particles[b+2]=c.Copy.P[2]; w->Particles[b+3]=c.Copy.P[3];
                    w->Weights[b]=usable ? Volume(p,c.R1,c.R2,c.R3)*inverse : 1f;
                    w->Weights[b+1]=usable ? Volume(c.R0,p,c.R2,c.R3)*inverse : 0;
                    w->Weights[b+2]=usable ? Volume(c.R0,c.R1,p,c.R3)*inverse : 0;
                    w->Weights[b+3]=usable ? Volume(c.R0,c.R1,c.R2,p)*inverse : 0;
                    w->VertexCopy[v]=c.Slot;
                }
            }
        }
        private static float Volume(Vec3 a,Vec3 b,Vec3 c,Vec3 d) => Vec3.Dot(b-a,Vec3.Cross(c-a,d-a))/6f;
        private static Mat3 InverseRest(Vec3 origin,Vec3 b,Vec3 c,Vec3 d)
        {
            Vec3 x=b-origin,y=c-origin,z=d-origin;
            float determinant=x.x*(y.y*z.z-z.y*y.z)-y.x*(x.y*z.z-z.y*x.z)+z.x*(x.y*y.z-y.y*x.z);
            if(!(Math.Abs(determinant)>=1e-12f)) return Mat3.Identity;
            float inv=1f/determinant;
            return new Mat3((y.y*z.z-z.y*y.z)*inv,(z.x*y.z-y.x*z.z)*inv,(y.x*z.y-z.x*y.y)*inv,
                (z.y*x.z-x.y*z.z)*inv,(x.x*z.z-z.x*x.z)*inv,(z.x*x.y-x.x*z.y)*inv,
                (x.y*y.z-y.y*x.z)*inv,(y.x*x.z-x.x*y.z)*inv,(x.x*y.y-y.x*x.y)*inv);
        }
        public static void AssembleIndices(IndexWork* w)
        {
            for(int i=0;i<w->Count;i++)
            {
                IndexRange r=w->Ranges[i];
                for(int j=0;j<r.Count;j++) w->Destination[r.Destination+j]=w->Source[r.Source+j]+r.VertexStart;
            }
        }
    }

    // Reusable ICollection view makes List.AddRange use Array.Copy without boxing a slice or enumerating indices.
    internal sealed class ArraySlice<T> : ICollection<T>
    {
        private T[] _source;
        private int _offset;
        public int Count { get; private set; }
        public bool IsReadOnly=>true;
        public ArraySlice<T> Set(T[] source,int offset,int count) { _source=source; _offset=offset; Count=count; return this; }
        public void CopyTo(T[] destination,int index)=>Array.Copy(_source,_offset,destination,index,Count);
        public IEnumerator<T> GetEnumerator() { for(int i=0;i<Count;i++) yield return _source[_offset+i]; }
        IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
        public bool Contains(T value)=>Array.IndexOf(_source,value,_offset,Count)>=0;
        public void Add(T item)=>throw new NotSupportedException();
        bool ICollection<T>.Remove(T item)=>throw new NotSupportedException();
        public void Clear()=>throw new NotSupportedException();
    }
}
