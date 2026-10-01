using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    // Producer-owned until publication; then consumer-owned until returned as the spare buffer.
    public sealed class VolumetricRenderFrame
    {
        public int VertexCount,CopyCount;
        public Vec3[] RestPositions=Array.Empty<Vec3>(),RestNormals=Array.Empty<Vec3>();
        public int[] Particles=Array.Empty<int>(),VertexCopy=Array.Empty<int>(),CopyParticles=Array.Empty<int>(),CopyTet=Array.Empty<int>();
        public float[] Weights=Array.Empty<float>();
        public bool[] IsCut=Array.Empty<bool>();
        public VnCopy[] CopyRef=Array.Empty<VnCopy>();
        public Mat3[] CopyDmInv=Array.Empty<Mat3>();
        public List<int> OuterTriangles=new List<int>(),CutTriangles=new List<int>();
        public void Capture(VolumetricOrganRender r)
        {
            void Copy<T>(T[] source,ref T[] target,int n)
            {
                if(target.Length<n) Array.Resize(ref target,Math.Max(n,target.Length*3/2+256));
                Array.Copy(source,target,n);
            }
            VertexCount=r.VertexCount; CopyCount=r.CopyCount;
            Copy(r.RestPositions,ref RestPositions,VertexCount); Copy(r.RestNormals,ref RestNormals,VertexCount);
            Copy(r.Particles,ref Particles,VertexCount*4); Copy(r.Weights,ref Weights,VertexCount*4);
            Copy(r.VertexCopy,ref VertexCopy,VertexCount); Copy(r.IsCut,ref IsCut,VertexCount);
            Copy(r.CopyParticles,ref CopyParticles,CopyCount*4); Copy(r.CopyTet,ref CopyTet,CopyCount);
            Copy(r.CopyRef,ref CopyRef,CopyCount); Copy(r.CopyDmInv,ref CopyDmInv,CopyCount);
            OuterTriangles.Clear(); OuterTriangles.AddRange(r.OuterTriangles);
            CutTriangles.Clear(); CutTriangles.AddRange(r.CutTriangles);
        }
    }

    public sealed partial class VolumetricOrganRender
    {
        /// <summary>O(1) publication; returned storage may be reused by the worker only after this call.</summary>
        internal VolumetricRenderFrame ExchangePreparedFrame(VolumetricRenderFrame frame)
        {
            var spare=_publishedSpare ??= new VolumetricRenderFrame();
            spare.VertexCount=VertexCount; spare.CopyCount=CopyCount;
            spare.RestPositions=RestPositions; spare.RestNormals=RestNormals; spare.Particles=Particles; spare.Weights=Weights;
            spare.VertexCopy=VertexCopy; spare.IsCut=IsCut; spare.CopyParticles=CopyParticles; spare.CopyTet=CopyTet;
            spare.CopyRef=CopyRef; spare.CopyDmInv=CopyDmInv; spare.OuterTriangles=OuterTriangles; spare.CutTriangles=CutTriangles;
            VertexCount=frame.VertexCount; CopyCount=frame.CopyCount;
            RestPositions=frame.RestPositions; RestNormals=frame.RestNormals; Particles=frame.Particles; Weights=frame.Weights;
            VertexCopy=frame.VertexCopy; IsCut=frame.IsCut; CopyParticles=frame.CopyParticles; CopyTet=frame.CopyTet;
            CopyRef=frame.CopyRef; CopyDmInv=frame.CopyDmInv; OuterTriangles=frame.OuterTriangles; CutTriangles=frame.CutTriangles;
            _publishedSpare=frame;
            Version++;
            return spare;
        }
        private VolumetricRenderFrame _publishedSpare;
    }
}
