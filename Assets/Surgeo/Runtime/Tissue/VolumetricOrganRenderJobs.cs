using Surgeo.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Surgeo.Core.Tissue;
using System.Runtime.InteropServices;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Burst jobs for <see cref="VolumetricOrganRenderer"/>: the same numbers as VolumetricOrganRender.Evaluate (Core),
    /// computed in parallel every frame, written straight into the mesh's local space. Only fields of Vec3 and Mat3 are
    /// used (their methods use MathF, which Burst does not compile; see BurstKernels).
    /// </summary>
    public static class VolumetricOrganRenderJobs
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct DeformedVertex { public Vector3 Position,Normal; }
        [StructLayout(LayoutKind.Sequential)]
        public struct StaticVertex { public Vector2 Uv; public Vector3 RestPosition,RestNormal; }

        [BurstCompile]
        public struct BuildCsrJob : IJob
        {
            [ReadOnly] public NativeArray<VnCopy> Copies;
            public int CopyCount,ParticleCount;
            public NativeArray<int> CopyParticles,Counts,Slots,Used,Start,CopyList,UsedCount;
            public NativeArray<float> CopyWeight;
            public void Execute()
            {
                for(int p=0;p<ParticleCount;p++) Counts[p]=0;
                for(int c=0;c<CopyCount;c++)
                {
                    bool live=Copies[c].Real!=0;
                    CopyWeight[c]=live ? Copies[c].Frac : 0;
                    for(int k=0;k<4;k++)
                    {
                        int at=4*c+k;
                        if(live) Counts[CopyParticles[at]]++;
                        else CopyParticles[at]=0;
                    }
                }
                int used=0,offset=0;
                for(int p=0;p<ParticleCount;p++)
                {
                    if(Counts[p]==0) continue;
                    Used[used]=p; Start[used]=offset; Slots[p]=offset;
                    offset+=Counts[p]; used++;
                }
                Start[used]=offset; UsedCount[0]=used;
                for(int c=0;c<CopyCount;c++) if(Copies[c].Real!=0)
                    for(int k=0;k<4;k++) { int p=CopyParticles[4*c+k]; CopyList[Slots[p]++]=c; }
            }
        }

        [BurstCompile]
        public struct PackedVertexJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> Positions,RestNormals;
            [ReadOnly] public NativeArray<int> Particles,VertexCopy;
            [ReadOnly] public NativeArray<float> Weights;
            [ReadOnly] public NativeArray<Mat3> FInvT,ParticleF;
            public Mat3 ToLocal,NormalToLocal;
            public Vec3 ToLocalOffset;
            [WriteOnly] public NativeArray<DeformedVertex> Output;
            public void Execute(int v)
            {
                var kernel=new VertexJob { Positions=Positions,RestNormals=RestNormals,Particles=Particles,VertexCopy=VertexCopy,
                    Weights=Weights,FInvT=FInvT,ParticleF=ParticleF,ToLocal=ToLocal,NormalToLocal=NormalToLocal,ToLocalOffset=ToLocalOffset };
                Output[v]=kernel.Evaluate(v);
            }
        }
        [BurstCompile]
        public struct PackedRestJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> RestPositions,RestNormals;
            public Mat3 ToLocal,NormalToLocal;
            public Vec3 ToLocalOffset;
            [WriteOnly] public NativeArray<StaticVertex> Output;
            public void Execute(int v) { Output[v]=Evaluate(v); }
            public StaticVertex Evaluate(int v)
            {
                Vec3 x=Mul(ToLocal,RestPositions[v]); x+=ToLocalOffset;
                Vec3 n=Mul(NormalToLocal,RestNormals[v]); float l=math.sqrt(LengthSq(n));
                return new StaticVertex { RestPosition=new Vector3(x.x,x.y,x.z),Uv=new Vector2(x.x,x.z),
                    RestNormal=l>1e-10f ? new Vector3(n.x/l,n.y/l,n.z/l) : new Vector3(0,1,0) };
            }
        }
        // The CPU mesh copy retains rest attributes; the GPU owns the live position/normal stream. This initializes
        // both streams in one pass on topology changes, without evaluating dynamic deformation on the CPU.
        [BurstCompile]
        public struct GpuInitialRestJob:IJobParallelFor
        {
            public PackedRestJob Rest;
            [WriteOnly] public NativeArray<DeformedVertex> Initial;
            public void Execute(int v)
            {
                StaticVertex value=Rest.Evaluate(v);
                Rest.Output[v]=value;
                Initial[v]=new DeformedVertex { Position=value.RestPosition,Normal=value.RestNormal };
            }
        }
        [BurstCompile]
        public struct PackedCutNormalJob : IJob
        {
            [ReadOnly] public NativeArray<int> CutTriangles;
            public int CutIndexCount;
            public NativeArray<DeformedVertex> Vertices;
            public void Execute()
            {
                for(int i=0;i+2<CutIndexCount;i+=3)
                {
                    int a=CutTriangles[i],b=CutTriangles[i+1],c=CutTriangles[i+2];
                    DeformedVertex va=Vertices[a],vb=Vertices[b],vc=Vertices[c];
                    Vector3 pa=va.Position,pb=vb.Position,pc=vc.Position;
                    float ux=pb.x-pa.x,uy=pb.y-pa.y,uz=pb.z-pa.z,vx=pc.x-pa.x,vy=pc.y-pa.y,vz=pc.z-pa.z;
                    float nx=uy*vz-uz*vy,ny=uz*vx-ux*vz,nz=ux*vy-uy*vx;
                    float length=math.sqrt(nx*nx+ny*ny+nz*nz);
                    if(!(length>1e-20f)) continue;
                    var normal=new Vector3(nx/length,ny/length,nz/length);
                    // Read after each write too: repeated corners retain exactly the reference's last-triangle rule.
                    va=Vertices[a]; va.Normal=normal; Vertices[a]=va;
                    vb=Vertices[b]; vb.Normal=normal; Vertices[b]=vb;
                    vc=Vertices[c]; vc.Normal=normal; Vertices[c]=vc;
                }
            }
        }
        [BurstCompile]
        public struct BoundsJob : IJob
        {
            [ReadOnly] public NativeArray<DeformedVertex> Vertices;
            public int Count;
            [WriteOnly] public NativeArray<Vector3> MinMax;
            public void Execute()
            {
                if(Count==0) { MinMax[0]=MinMax[1]=Vector3.zero; return; }
                Vector3 first=Vertices[0].Position;
                float3 minimum=new float3(first.x,first.y,first.z),maximum=minimum;
                for(int i=1;i<Count;i++)
                {
                    Vector3 p=Vertices[i].Position; float3 value=new float3(p.x,p.y,p.z);
                    minimum=math.min(minimum,value); maximum=math.max(maximum,value);
                }
                MinMax[0]=new Vector3(minimum.x,minimum.y,minimum.z);
                MinMax[1]=new Vector3(maximum.x,maximum.y,maximum.z);
            }
        }
        /// <summary>F^-T of every copy (identity when the copy is flat or inverted past use).</summary>
        [BurstCompile]
        public struct CopyJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> Positions;
            [ReadOnly] public NativeArray<int> CopyParticles;
            [ReadOnly] public NativeArray<Mat3> DmInv;
            [ReadOnly] public NativeArray<float> CopyWeight;
            [WriteOnly] public NativeArray<Mat3> FInvT;

            public void Execute(int c)
            {
                if (CopyWeight[c] <= 0f) { FInvT[c] = Identity(); return; }
                Vec3 x0 = Positions[CopyParticles[4 * c]], x1 = Positions[CopyParticles[4 * c + 1]];
                Vec3 x2 = Positions[CopyParticles[4 * c + 2]], x3 = Positions[CopyParticles[4 * c + 3]];
                // ds: columns x1 - x0, x2 - x0, x3 - x0; f = ds * DmInv.
                float a00 = x1.x - x0.x, a01 = x2.x - x0.x, a02 = x3.x - x0.x;
                float a10 = x1.y - x0.y, a11 = x2.y - x0.y, a12 = x3.y - x0.y;
                float a20 = x1.z - x0.z, a21 = x2.z - x0.z, a22 = x3.z - x0.z;
                Mat3 d = DmInv[c];
                float f00 = a00 * d.m00 + a01 * d.m10 + a02 * d.m20, f01 = a00 * d.m01 + a01 * d.m11 + a02 * d.m21, f02 = a00 * d.m02 + a01 * d.m12 + a02 * d.m22;
                float f10 = a10 * d.m00 + a11 * d.m10 + a12 * d.m20, f11 = a10 * d.m01 + a11 * d.m11 + a12 * d.m21, f12 = a10 * d.m02 + a11 * d.m12 + a12 * d.m22;
                float f20 = a20 * d.m00 + a21 * d.m10 + a22 * d.m20, f21 = a20 * d.m01 + a21 * d.m11 + a22 * d.m21, f22 = a20 * d.m02 + a21 * d.m12 + a22 * d.m22;
                float det = f00 * (f11 * f22 - f12 * f21) - f01 * (f10 * f22 - f12 * f20) + f02 * (f10 * f21 - f11 * f20);
                if (!(math.abs(det) >= 1e-12f)) { FInvT[c] = Identity(); return; }
                float id = 1f / det;
                // Inverse (as Mat3.TryInverse), then transposed.
                float i00 = (f11 * f22 - f12 * f21) * id, i01 = (f02 * f21 - f01 * f22) * id, i02 = (f01 * f12 - f02 * f11) * id;
                float i10 = (f12 * f20 - f10 * f22) * id, i11 = (f00 * f22 - f02 * f20) * id, i12 = (f02 * f10 - f00 * f12) * id;
                float i20 = (f10 * f21 - f11 * f20) * id, i21 = (f01 * f20 - f00 * f21) * id, i22 = (f00 * f11 - f01 * f10) * id;
                FInvT[c] = new Mat3(i00, i10, i20, i01, i11, i21, i02, i12, i22);
            }
        }

        /// <summary>Per used particle: the mean of its copies' F^-T, weighted by volume fraction (CSR lists).</summary>
        [BurstCompile]
        public struct ParticleJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Used;
            [ReadOnly] public NativeArray<int> Start;
            [ReadOnly] public NativeArray<int> CopyList;
            [ReadOnly] public NativeArray<float> CopyWeight;
            [ReadOnly] public NativeArray<Mat3> FInvT;
            [NativeDisableParallelForRestriction] public NativeArray<Mat3> ParticleF;

            public void Execute(int u)
            {
                float s00 = 0, s01 = 0, s02 = 0, s10 = 0, s11 = 0, s12 = 0, s20 = 0, s21 = 0, s22 = 0, sw = 0;
                for (int k = Start[u]; k < Start[u + 1]; k++)
                {
                    int c = CopyList[k];
                    float w = math.max(0.05f, CopyWeight[c]);
                    Mat3 m = FInvT[c];
                    s00 += m.m00 * w; s01 += m.m01 * w; s02 += m.m02 * w;
                    s10 += m.m10 * w; s11 += m.m11 * w; s12 += m.m12 * w;
                    s20 += m.m20 * w; s21 += m.m21 * w; s22 += m.m22 * w;
                    sw += w;
                }
                float inv = sw > 0f ? 1f / sw : 0f;
                ParticleF[Used[u]] = new Mat3(s00 * inv, s01 * inv, s02 * inv, s10 * inv, s11 * inv, s12 * inv, s20 * inv, s21 * inv, s22 * inv);
            }
        }

        /// <summary>Positions and normals of the drawn vertices, in the mesh's local space.</summary>
        [BurstCompile]
        public struct VertexJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> Positions;
            [ReadOnly] public NativeArray<int> Particles;
            [ReadOnly] public NativeArray<float> Weights;
            [ReadOnly] public NativeArray<Vec3> RestNormals;
            [ReadOnly] public NativeArray<int> VertexCopy;
            [ReadOnly] public NativeArray<Mat3> FInvT;
            [ReadOnly] public NativeArray<Mat3> ParticleF;
            /// <summary>Simulation to local space: x' = ToLocal x + ToLocalOffset; normals n' = NormalToLocal n.</summary>
            public Mat3 ToLocal, NormalToLocal;
            public Vec3 ToLocalOffset;
            [WriteOnly] public NativeArray<Vector3> OutVertices;
            [WriteOnly] public NativeArray<Vector3> OutNormals;

            public void Execute(int v)
            {
                DeformedVertex result=Evaluate(v);
                OutVertices[v]=result.Position; OutNormals[v]=result.Normal;
            }
            public DeformedVertex Evaluate(int v)
            {
                int b = 4 * v;
                int p0 = Particles[b], p1 = Particles[b + 1], p2 = Particles[b + 2], p3 = Particles[b + 3];
                float w0 = Weights[b], w1 = Weights[b + 1], w2 = Weights[b + 2], w3 = Weights[b + 3];
                Vec3 a0 = Positions[p0], a1 = Positions[p1], a2 = Positions[p2], a3 = Positions[p3];
                Vec3 x = new Vec3(a0.x * w0 + a1.x * w1 + a2.x * w2 + a3.x * w3, a0.y * w0 + a1.y * w1 + a2.y * w2 + a3.y * w3, a0.z * w0 + a1.z * w1 + a2.z * w2 + a3.z * w3);
                Vec3 rn = RestNormals[v];
                Vec3 n0 = Mul(ParticleF[p0], rn), n1 = Mul(ParticleF[p1], rn), n2 = Mul(ParticleF[p2], rn), n3 = Mul(ParticleF[p3], rn);
                Vec3 n = new Vec3(n0.x * w0 + n1.x * w1 + n2.x * w2 + n3.x * w3, n0.y * w0 + n1.y * w1 + n2.y * w2 + n3.y * w3, n0.z * w0 + n1.z * w1 + n2.z * w2 + n3.z * w3);
                if (!(LengthSq(n) > 1e-24f)) n = Mul(FInvT[VertexCopy[v]], rn);
                if (!(LengthSq(n) > 1e-24f)) n = rn;
                Vec3 xl = Mul(ToLocal, x);
                Vec3 nl = Mul(NormalToLocal, n);
                float l = math.sqrt(LengthSq(nl));
                return new DeformedVertex { Position=new Vector3(xl.x + ToLocalOffset.x, xl.y + ToLocalOffset.y, xl.z + ToLocalOffset.z),
                    Normal=l > 1e-12f ? new Vector3(nl.x / l, nl.y / l, nl.z / l) : new Vector3(0f, 1f, 0f) };
            }
        }

        /// <summary>Cut faces shade flat: every cut triangle sets its corners' normal to its own (local space).</summary>
        [BurstCompile]
        public struct CutNormalJob : IJob
        {
            [ReadOnly] public NativeArray<int> CutTriangles;
            public int CutIndexCount;
            [ReadOnly] public NativeArray<Vector3> Vertices;
            public NativeArray<Vector3> Normals;

            public void Execute()
            {
                for (int i = 0; i + 2 < CutIndexCount; i += 3)
                {
                    int a = CutTriangles[i], b = CutTriangles[i + 1], c = CutTriangles[i + 2];
                    Vector3 pa = Vertices[a], pb = Vertices[b], pc = Vertices[c];
                    float ux = pb.x - pa.x, uy = pb.y - pa.y, uz = pb.z - pa.z, vx = pc.x - pa.x, vy = pc.y - pa.y, vz = pc.z - pa.z;
                    float nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                    float l = math.sqrt(nx * nx + ny * ny + nz * nz);
                    if (!(l > 1e-20f)) continue;
                    var nv = new Vector3(nx / l, ny / l, nz / l);
                    Normals[a] = nv; Normals[b] = nv; Normals[c] = nv;
                }
            }
        }

        /// <summary>Rest positions and normals in the mesh's local space, and the planar UV (x, z), for the texture mapping.</summary>
        [BurstCompile]
        public struct RestJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> RestPositions;
            [ReadOnly] public NativeArray<Vec3> RestNormals;
            public Mat3 ToLocal, NormalToLocal;
            public Vec3 ToLocalOffset;
            [WriteOnly] public NativeArray<Vector3> RestLocal;
            [WriteOnly] public NativeArray<Vector3> RestNormalLocal;
            [WriteOnly] public NativeArray<Vector2> Uv0;

            public void Execute(int v)
            {
                Vec3 x = Mul(ToLocal, RestPositions[v]);
                x = new Vec3(x.x + ToLocalOffset.x, x.y + ToLocalOffset.y, x.z + ToLocalOffset.z);
                Vec3 n = Mul(NormalToLocal, RestNormals[v]);
                float l = math.sqrt(LengthSq(n));
                RestLocal[v] = new Vector3(x.x, x.y, x.z);
                RestNormalLocal[v] = l > 1e-10f ? new Vector3(n.x / l, n.y / l, n.z / l) : new Vector3(0f, 1f, 0f);
                Uv0[v] = new Vector2(x.x, x.z);
            }
        }

        private static Vec3 Mul(Mat3 m, Vec3 v) => new Vec3(m.m00 * v.x + m.m01 * v.y + m.m02 * v.z, m.m10 * v.x + m.m11 * v.y + m.m12 * v.z, m.m20 * v.x + m.m21 * v.y + m.m22 * v.z);

        private static float LengthSq(Vec3 v) => v.x * v.x + v.y * v.y + v.z * v.z;

        private static Mat3 Identity() => new Mat3(1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f);
    }
}
