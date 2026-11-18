using System;
using System.Collections.Generic;
using System.Threading;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Soft against soft in the solver (design Rule 6). Once a step, before any body begins, the surface triangles of every
    /// body with <see cref="SoftBodyObject.SoftContact"/> are put in one spatial hash in world space (Burst jobs, from the
    /// positions the bodies ended the last step at). Each such body then, after its substeps and before the field last
    /// word, keeps each of its particles on the side of the nearest other body's surface it was last seen on, at least
    /// Thickness off it (<see cref="SoftContactJob"/>): two way (each body moves its share), lagged by one step (the other
    /// surface as it was at the step's start), positions and the velocity into the surface.
    /// A particle within Join of another body at its first contact step (the bodies are joined as built, like a fold
    /// attached along its organ) is left out for good: pushing two joined surfaces apart only makes them fight through
    /// each other. A particle first seen nearer than Thickness later may stay that near, the allowance growing by
    /// Settle a step to Thickness. The step caps after it keep its pushes to 1 mm a 20 ms step, so a particle cannot
    /// cross a surface within Reach in one step unseen.
    /// "-surgeo-soft-contact" turns it on for the lap surgeries' field bodies; "-surgeo-soft-contact-mm" (Thickness, 1),
    /// "-surgeo-soft-contact-reach-mm" (4), "-surgeo-soft-contact-share" (0.5) and "-surgeo-soft-contact-join-mm" (3) set it.
    /// "-surgeo-soft-contact-one-way": only the body with fewer particles of a pair moves, by all of the push (the larger
    /// body does not push back, so the two cannot fight).
    /// </summary>
    public static class SoftContactWorld
    {
        public static readonly bool On = SurgeoCommandLine.Has("-surgeo-soft-contact");
        public static float Thickness = ReadFloat("-surgeo-soft-contact-mm", 1f) / 1000f;
        public static float Reach = ReadFloat("-surgeo-soft-contact-reach-mm", 4f) / 1000f;
        public static float Share = ReadFloat("-surgeo-soft-contact-share", 0.5f);
        public static float Join = ReadFloat("-surgeo-soft-contact-join-mm", 3f) / 1000f;
        public static readonly bool OneWay = SurgeoCommandLine.Has("-surgeo-soft-contact-one-way");
        /// <summary>One way, and an open sheet (a peritoneum or a fold, edges with one triangle) always yields to a closed body.</summary>
        public static readonly bool SheetsYield = SurgeoCommandLine.Has("-surgeo-soft-contact-sheets-yield");
        /// <summary>A particle left out as joined takes part again once it is this far (world m) from every other body (0: never).</summary>
        public static float Rearm = ReadFloat("-surgeo-soft-contact-rearm-mm", 0f) / 1000f;
        /// <summary>
        /// One way, but a held particle (fixed, or attached stiffer than HeldCompliance: a fold's root pin, a grasp, a bed
        /// hold) does not yield to a free one; the free one yields whatever the ranks, and two held ones share the push.
        /// The gall bladder (held in its bed, never yielding as the larger closed body) and the root of the peritoneum
        /// over Calot's triangle (pinned) met as the liver lifted and neither moved (run sd22).
        /// </summary>
        public static readonly bool HeldStays = SurgeoCommandLine.Has("-surgeo-soft-contact-held-stays");
        public static float HeldCompliance = 1e-4f;
        /// <summary>
        /// Soft contact in every substep, after the constraints and the static fields and before the velocities (as the
        /// organs' and lining's fields are), not once after the substeps: pushed once a step, a particle was drawn back
        /// through by its attachments in the next step's substeps (runs sd22, sd23).
        /// </summary>
        /// <summary>
        /// The side a particle is kept on is always the front of the other body's nearest triangle (its outside: a drawn
        /// surface faces away from its tissue), not the side it was first seen on. Remembered per body, a side read off
        /// the outer wall was applied to the lumen's or the other face of a sheet when that became the nearest, and the
        /// particle was pushed through (sd22 to sd26). One first seen inside is allowed that deep, growing out by Settle.
        /// </summary>
        public static readonly bool Front = SurgeoCommandLine.Has("-surgeo-soft-contact-front");
        public static readonly bool InSubsteps = SurgeoCommandLine.Has("-surgeo-soft-contact-substeps");
        /// <summary>The most (world m) a particle is pushed in a step; the allowance's growth a step (world m).</summary>
        public static float MaxStep = 0.001f, Settle = 0.0001f;
        const int Buckets = SoftContactGrid.Buckets;

        static float ReadFloat(string flag, float fallback)
        {
            string v = SurgeoCommandLine.Value(flag);
            return v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : fallback;
        }

        sealed class Topology { public int Version = int.MinValue; public SoftBodyState State; public bool Open; public readonly List<int> Triangles = new List<int>(); }
        static readonly Dictionary<long, int> s_EdgeUse = new Dictionary<long, int>();

        /// <summary>True when a tenth or more of the edges have one triangle (a sheet, not a closed body with a cut).</summary>
        static bool IsOpen(List<int> tris)
        {
            s_EdgeUse.Clear();
            for (int k = 0; k + 2 < tris.Count; k += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = tris[k + e], b = tris[k + (e + 1) % 3];
                    long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    s_EdgeUse.TryGetValue(key, out int u);
                    s_EdgeUse[key] = u + 1;
                }
            int single = 0;
            foreach (int u in s_EdgeUse.Values) if (u == 1) single++;
            return s_EdgeUse.Count > 0 && single * 10 >= s_EdgeUse.Count;
        }
        static readonly Dictionary<SoftBodyObject, Topology> s_Topology = new Dictionary<SoftBodyObject, Topology>();
        static readonly List<SoftBodyObject> s_Bodies = new List<SoftBodyObject>();
        static readonly List<SoftBodyObject> s_Last = new List<SoftBodyObject>();
        static readonly List<int> s_Offsets = new List<int>();
        static readonly List<int> s_Sub = new List<int>(4096);
        static bool s_TrianglesDirty = true;

        static NativeArray<Vec3> s_Sim;
        static NativeArray<int3> s_Tri;
        static NativeArray<int> s_TriBody;
        /// <summary>Per body in the hash: its rank for one way contact (particles, ties by index); the lower one moves.</summary>
        static NativeArray<int> s_Rank;
        /// <summary>Per particle (offset into one array) 1 when held; per triangle 1 when a corner is held (HeldStays).</summary>
        static NativeArray<byte> s_Held, s_TriHeld;
        static NativeArray<float4x4> s_SimToWorld;
        static NativeArray<float3> s_A, s_B, s_C;
        static NativeArray<int> s_Count, s_Start, s_Cursor, s_Entries, s_Total;
        static int s_TriCount, s_ParticleCount;

        /// <summary>The build of this step's hash; every body's contact job depends on it.</summary>
        public static JobHandle Handle;
        /// <summary>True when this step's hash holds the surfaces of two bodies or more.</summary>
        public static bool Ready { get; private set; }
        /// <summary>Triangles in the hash this step, and hash entries the capacity left out (grown for the next step).</summary>
        public static int TriangleCount => s_TriCount;
        public static int Dropped;
        /// <summary>The bodies in this step's hash.</summary>
        public static int BodyCount => Ready ? s_Bodies.Count : 0;

        /// <summary>Builds this step's hash from the bodies' positions now (every body's jobs complete). Call before the bodies begin.</summary>
        public static void Build(List<SoftBodyObject> bodies)
        {
            Handle.Complete();
            Handle = default;
            Ready = false;
            for (int i = 0; i < s_Bodies.Count; i++) if (s_Bodies[i] != null) s_Bodies[i].ContactIndex = -1;
            s_Bodies.Clear();
            if (bodies == null) return;
            for (int i = 0; i < bodies.Count; i++)
            {
                SoftBodyObject b = bodies[i];
                if (b == null || !b.SoftContact || !b.isActiveAndEnabled || b.State == null || b.State.ParticleCount == 0) continue;
                s_Bodies.Add(b);
            }
            if (s_Bodies.Count < 2) return;

            // The triangles (particle indices offset into one array): made again when a body's topology or the set changed.
            bool dirty = s_TrianglesDirty || s_Last.Count != s_Bodies.Count;
            for (int i = 0; i < s_Bodies.Count && !dirty; i++) if (!ReferenceEquals(s_Last[i], s_Bodies[i])) dirty = true;
            int particles = 0;
            for (int i = 0; i < s_Bodies.Count; i++)
            {
                SoftBodyObject b = s_Bodies[i];
                b.ContactIndex = i;
                if (TrianglesOf(b)) dirty = true;
                particles += b.State.ParticleCount;
            }
            if (particles != s_ParticleCount) dirty = true;
            s_ParticleCount = particles;
            Grow(ref s_Sim, particles);
            Grow(ref s_Held, particles);
            Grow(ref s_SimToWorld, s_Bodies.Count);
            Grow(ref s_Rank, s_Bodies.Count);
            for (int i = 0; i < s_Bodies.Count; i++)
                s_Rank[i] = (SheetsYield && !s_Topology[s_Bodies[i]].Open ? 1 << 28 : 0) + s_Bodies[i].State.ParticleCount * 64 + i;
            if (dirty)
            {
                s_Offsets.Clear();
                int tris = 0, off = 0;
                for (int i = 0; i < s_Bodies.Count; i++) { s_Offsets.Add(off); off += s_Bodies[i].State.ParticleCount; tris += s_Topology[s_Bodies[i]].Triangles.Count / 3; }
                Grow(ref s_Tri, tris); Grow(ref s_TriBody, tris);
                int t = 0;
                for (int i = 0; i < s_Bodies.Count; i++)
                {
                    List<int> list = s_Topology[s_Bodies[i]].Triangles;
                    int o = s_Offsets[i], n = s_Bodies[i].State.ParticleCount;
                    for (int k = 0; k + 2 < list.Count; k += 3)
                    {
                        int a = list[k], b = list[k + 1], c = list[k + 2];
                        if ((uint)a >= (uint)n || (uint)b >= (uint)n || (uint)c >= (uint)n) continue;
                        s_Tri[t] = new int3(a + o, b + o, c + o); s_TriBody[t] = i; t++;
                    }
                }
                s_TriCount = t;
                s_Last.Clear(); s_Last.AddRange(s_Bodies);
                s_TrianglesDirty = false;
            }
            if (s_TriCount == 0) return;
            for (int i = 0; i < s_Bodies.Count; i++)
            {
                SoftBodyObject b = s_Bodies[i];
                NativeArray<Vec3>.Copy(b.State.Positions, 0, s_Sim, s_Offsets[i], b.State.ParticleCount);
                s_SimToWorld[i] = b.SimToWorld;
                MarkHeld(b, s_Offsets[i]);
            }
            Grow(ref s_A, s_TriCount); Grow(ref s_B, s_TriCount); Grow(ref s_C, s_TriCount); Grow(ref s_TriHeld, s_TriCount);
            bool exact = !s_Count.IsCreated;
            if (!s_Count.IsCreated)
            {
                s_Count = new NativeArray<int>(Buckets, Allocator.Persistent);
                s_Start = new NativeArray<int>(Buckets + 1, Allocator.Persistent);
                s_Cursor = new NativeArray<int>(Buckets, Allocator.Persistent);
                s_Total = new NativeArray<int>(2, Allocator.Persistent);
            }
            else
            {
                // The last build's total: the entries' size for this one (a quarter more; what it leaves out is counted).
                int last = s_Total[0];
                if (s_Total[1] > 0) { Dropped += s_Total[1]; exact = true; }
                Grow(ref s_Entries, last + last / 4 + s_TriCount);
            }
            Grow(ref s_Entries, s_TriCount * 8);
            float cell = Reach;
            JobHandle h = new ClearJob { Count = s_Count }.Schedule();
            h = new TriJob
            {
                Sim = s_Sim, Tri = s_Tri, TriBody = s_TriBody, SimToWorld = s_SimToWorld, A = s_A, B = s_B, C = s_C, Count = s_Count, Inv = 1f / cell, Pad = Reach,
                Held = s_Held, TriHeld = s_TriHeld
            }.Schedule(s_TriCount, 128, h);
            h = new PrefixJob { Count = s_Count, Start = s_Start, Cursor = s_Cursor, Total = s_Total, Capacity = s_Entries.Length }.Schedule(h);
            if (exact)
            {
                // The first build, or the last one left entries out: wait for the count and make room for all of them now
                // (a body's first contact step marks its joined particles, so it must see every triangle).
                h.Complete();
                h = default;
                if (s_Total[0] > s_Entries.Length) Grow(ref s_Entries, s_Total[0]);
                s_Total[1] = 0;
            }
            h = new FillJob { A = s_A, B = s_B, C = s_C, Cursor = s_Cursor, Entries = s_Entries, Inv = 1f / cell, Pad = Reach }.Schedule(s_TriCount, 128, h);
            Handle = h;
            Ready = true;
        }

        /// <summary>Schedules a body's contact job on its solver's arrays after <paramref name="after"/> (and this step's hash).</summary>
        public static JobHandle Schedule(SoftBodyObject body, SoftContactBinding c, NativeArray<Vec3> positions, NativeArray<Vec3> velocities, NativeArray<float> invMass, int n, float invDt, JobHandle after, int substep = -1, float maxStep = -1f)
        {
            if (!Ready || body.ContactIndex < 0 || c == null || n <= 0) return after;
            if (substep <= 0) Prepare(body, c, n);
            c.Scheduled = true;
            int seed = c.Seeded ? 0 : 1;
            c.Seeded = true;
            return new SoftContactJob
            {
                Positions = positions, Velocities = velocities, InvMass = invMass, Side = c.Side, Allow = c.Allow, Tie = c.Tie, Stats = c.Stats,
                SimToWorld = c.SimToWorld, WorldToSim = c.WorldToSim, Self = body.ContactIndex,
                A = s_A, B = s_B, C = s_C, TriBody = s_TriBody, Start = s_Start, Entries = s_Entries,
                Inv = 1f / Reach, Reach = Reach, Thickness = Thickness, Share = Share, MaxStep = maxStep >= 0f ? maxStep : MaxStep, Settle = Settle, InvDt = invDt,
                KeepVelocity = substep >= 0 ? 1 : 0,
                FrontSide = Front ? 1 : 0,
                Seed = seed, Join = Join, Rearm = Rearm, Rank = s_Rank, OneWay = OneWay || SheetsYield || HeldStays ? 1 : 0,
                HeldStays = HeldStays ? 1 : 0, Held = s_Held, TriHeld = s_TriHeld, Offset = s_Offsets[body.ContactIndex]
            }.Schedule(n, 128, JobHandle.CombineDependencies(after, Handle));
        }

        /// <summary>
        /// The coupled bodies' triangles where their particles are now (in a substep): their positions copied in, then the
        /// corners to world space. The cells stay those of the step's start (each box was padded by Reach).
        /// </summary>
        internal static JobHandle ScheduleCorners(List<SoftCoupling.Member> members, JobHandle after)
        {
            if (!Ready || s_TriCount == 0) return after;
            JobHandle h = JobHandle.CombineDependencies(after, Handle);
            foreach (SoftCoupling.Member m in members)
            {
                if (m.Index < 0 || m.Index >= s_Offsets.Count) continue;
                int count = Math.Min(m.Count, (m.Index + 1 < s_Offsets.Count ? s_Offsets[m.Index + 1] : s_Sim.Length) - s_Offsets[m.Index]);
                if (count <= 0) continue;
                h = new CopyJob { From = m.Positions, To = s_Sim, Offset = s_Offsets[m.Index], Count = count }.Schedule(h);
            }
            return new CornerJob { Sim = s_Sim, Tri = s_Tri, TriBody = s_TriBody, SimToWorld = s_SimToWorld, A = s_A, B = s_B, C = s_C }.Schedule(s_TriCount, 256, h);
        }

        [BurstCompile]
        struct CopyJob : IJob
        {
            [ReadOnly] public NativeArray<Vec3> From;
            [NativeDisableContainerSafetyRestriction] public NativeArray<Vec3> To;
            public int Offset, Count;
            public void Execute() => NativeArray<Vec3>.Copy(From, 0, To, Offset, Count);
        }

        [BurstCompile]
        struct CornerJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> Sim;
            [ReadOnly] public NativeArray<int3> Tri;
            [ReadOnly] public NativeArray<int> TriBody;
            [ReadOnly] public NativeArray<float4x4> SimToWorld;
            [WriteOnly] public NativeArray<float3> A, B, C;

            public void Execute(int t)
            {
                int3 tri = Tri[t];
                float4x4 m = SimToWorld[TriBody[t]];
                A[t] = math.transform(m, SoftContactGrid.F(Sim[tri.x])); B[t] = math.transform(m, SoftContactGrid.F(Sim[tri.y])); C[t] = math.transform(m, SoftContactGrid.F(Sim[tri.z]));
            }
        }

        /// <summary>Sizes the body's arrays and writes its particles' ties (once a step).</summary>
        static void Prepare(SoftBodyObject body, SoftContactBinding c, int n)
        {
            c.Grow(n);
            // The particles' ties, as bits of the tied bodies' hash indices (a few hundred entries a body).
            for (int i = 0; i < n; i++) c.Tie[i] = 0;
            foreach (var list in body.ContactTies.Values)
                foreach (var (particle, other) in list)
                {
                    if (other == null || other.ContactIndex < 0 || other.ContactIndex > 31 || particle < 0 || particle >= n) continue;
                    c.Tie[particle] |= 1 << other.ContactIndex;
                }
        }

        /// <summary>Marks the body's held particles (fixed, or attached stiffer than HeldCompliance) at its offset.</summary>
        static void MarkHeld(SoftBodyObject b, int offset)
        {
            SoftBodyState s = b.State;
            int n = s.ParticleCount;
            for (int i = 0; i < n; i++) s_Held[offset + i] = (byte)(s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f ? 1 : 0);
            if (!HeldStays) return;
            var items = s.Attachments.Items;
            for (int k = 0; k < s.Attachments.Count; k++)
            {
                int p = items[k].Particle;
                if ((uint)p < (uint)n && items[k].Compliance <= HeldCompliance) s_Held[offset + p] = 1;
            }
        }

        /// <summary>The body's surface triangles (particle indices); true when they were made again.</summary>
        static bool TrianglesOf(SoftBodyObject b)
        {
            if (!s_Topology.TryGetValue(b, out Topology topo)) s_Topology[b] = topo = new Topology();
            var layered = b.GetComponent<LayeredTissueBody>();
            if (layered != null && layered.Model != null)
            {
                LayeredTissueModel model = layered.Model;
                if (topo.Version == model.Version && ReferenceEquals(topo.State, b.State)) return false;
                topo.Triangles.Clear();
                model.BuildRenderTopology(topo.Triangles, s_Sub, null);
                topo.Version = model.Version; topo.State = b.State;
                if (SheetsYield) topo.Open = IsOpen(topo.Triangles);
                return true;
            }
            SoftBodyState s = b.State;
            if (topo.Version == s.TopologyVersion && ReferenceEquals(topo.State, s)) return false;
            topo.Triangles.Clear();
            if (s.Surface != null)
            {
                int[] raw = s.Surface.RawTriangles;
                int slots = s.Surface.TriangleSlotCount;
                for (int t = 0; t < slots; t++)
                {
                    if (!s.Surface.IsAlive(t)) continue;
                    topo.Triangles.Add(raw[t * 3]); topo.Triangles.Add(raw[t * 3 + 1]); topo.Triangles.Add(raw[t * 3 + 2]);
                }
            }
            topo.Version = s.TopologyVersion; topo.State = s;
            if (SheetsYield) topo.Open = IsOpen(topo.Triangles);
            return true;
        }

        static void Grow<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length >= count) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(16, count + count / 4), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        public static void Dispose()
        {
            Handle.Complete();
            Handle = default;
            Ready = false;
            void D<T>(ref NativeArray<T> a) where T : struct { if (a.IsCreated) a.Dispose(); a = default; }
            D(ref s_Held); D(ref s_TriHeld);
            D(ref s_Sim); D(ref s_Tri); D(ref s_TriBody); D(ref s_Rank); D(ref s_SimToWorld); D(ref s_A); D(ref s_B); D(ref s_C);
            D(ref s_Count); D(ref s_Start); D(ref s_Cursor); D(ref s_Entries); D(ref s_Total);
            s_Bodies.Clear(); s_Last.Clear(); s_Topology.Clear();
            s_TrianglesDirty = true; s_TriCount = 0; s_ParticleCount = 0;
        }

        [BurstCompile]
        struct ClearJob : IJob
        {
            public NativeArray<int> Count;
            public unsafe void Execute() => UnsafeUtility.MemClear(Count.GetUnsafePtr(), (long)Count.Length * sizeof(int));
        }

        /// <summary>Each triangle to world space, and a count in every cell its box (out by Pad) touches.</summary>
        [BurstCompile]
        struct TriJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> Sim;
            [ReadOnly] public NativeArray<int3> Tri;
            [ReadOnly] public NativeArray<int> TriBody;
            [ReadOnly] public NativeArray<float4x4> SimToWorld;
            [WriteOnly] public NativeArray<float3> A, B, C;
            [NativeDisableParallelForRestriction] public NativeArray<int> Count;
            public float Inv, Pad;
            [ReadOnly] public NativeArray<byte> Held;
            [WriteOnly] public NativeArray<byte> TriHeld;

            public unsafe void Execute(int t)
            {
                int3 tri = Tri[t];
                TriHeld[t] = (byte)(Held[tri.x] | Held[tri.y] | Held[tri.z]);
                float4x4 m = SimToWorld[TriBody[t]];
                float3 a = math.transform(m, SoftContactGrid.F(Sim[tri.x])), b = math.transform(m, SoftContactGrid.F(Sim[tri.y])), c = math.transform(m, SoftContactGrid.F(Sim[tri.z]));
                A[t] = a; B[t] = b; C[t] = c;
                SoftContactGrid.Range(a, b, c, Pad, Inv, out int3 lo, out int3 hi);
                int* count = (int*)Count.GetUnsafePtr();
                for (int x = lo.x; x <= hi.x; x++)
                    for (int y = lo.y; y <= hi.y; y++)
                        for (int z = lo.z; z <= hi.z; z++)
                            Interlocked.Increment(ref count[SoftContactGrid.Bucket(x, y, z)]);
            }
        }

        [BurstCompile]
        struct PrefixJob : IJob
        {
            [ReadOnly] public NativeArray<int> Count;
            public NativeArray<int> Start, Cursor, Total;
            public int Capacity;

            public void Execute()
            {
                int sum = 0;
                for (int i = 0; i < Count.Length; i++) { Start[i] = sum; Cursor[i] = sum; sum += Count[i]; }
                Start[Count.Length] = sum;
                Total[0] = sum;
                Total[1] = math.max(0, sum - Capacity);
            }
        }

        [BurstCompile]
        struct FillJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> A, B, C;
            [NativeDisableParallelForRestriction] public NativeArray<int> Cursor;
            [NativeDisableParallelForRestriction] public NativeArray<int> Entries;
            public float Inv, Pad;

            public unsafe void Execute(int t)
            {
                SoftContactGrid.Range(A[t], B[t], C[t], Pad, Inv, out int3 lo, out int3 hi);
                int* cursor = (int*)Cursor.GetUnsafePtr();
                for (int x = lo.x; x <= hi.x; x++)
                    for (int y = lo.y; y <= hi.y; y++)
                        for (int z = lo.z; z <= hi.z; z++)
                        {
                            int k = Interlocked.Increment(ref cursor[SoftContactGrid.Bucket(x, y, z)]) - 1;
                            if (k < Entries.Length) Entries[k] = t;
                        }
            }
        }

    }

    /// <summary>
    /// Soft bodies solved together ("-surgeo-soft-coupled", with "-surgeo-soft-contact"): every body in the soft contact
    /// hash takes each substep with the others. Its constraints and fields first, then the triangles of all of them where
    /// they are now, then each keeps its particles off the others' surfaces (SoftContactJob) and its velocities follow.
    /// Contact once a step, or each substep against the surfaces as they were at the step's start, was undone by the
    /// attachments and the bed holds (runs sd22 to sd24); here a push and the surface it is against are of the same moment.
    /// </summary>
    public static class SoftCoupling
    {
        public static readonly bool On = SurgeoCommandLine.Has("-surgeo-soft-coupled");

        public sealed class Member
        {
            public int Substeps, Count, Index;
            public NativeArray<Vec3> Positions;
            /// <summary>Substep s up to its velocities.</summary>
            public Func<int, JobHandle, JobHandle> Part1;
            /// <summary>Substep s's contact and velocities.</summary>
            public Func<int, JobHandle, JobHandle> Part2;
            /// <summary>The rest of the step after the substeps.</summary>
            public Action<JobHandle> Rest;
        }

        static readonly List<Member> s_Members = new List<Member>();
        static readonly List<Member> s_Group = new List<Member>();
        static JobHandle[] s_H = new JobHandle[8];

        public static void Add(Member m) => s_Members.Add(m);

        /// <summary>Schedules the coupled bodies' substeps (call once every body has begun its step).</summary>
        public static void ScheduleAll()
        {
            if (s_Members.Count == 0) return;
            int substeps = s_Members[0].Substeps;
            s_Group.Clear();
            foreach (Member m in s_Members)
            {
                if (m.Substeps == substeps) { s_Group.Add(m); continue; }
                // Another substep count: on its own (its contact against the surfaces of the step's start).
                JobHandle h = default;
                for (int s = 0; s < m.Substeps; s++) h = m.Part2(s, m.Part1(s, h));
                m.Rest(h);
            }
            if (s_H.Length < s_Group.Count) s_H = new JobHandle[s_Group.Count * 2];
            for (int i = 0; i < s_Group.Count; i++) s_H[i] = default;
            for (int s = 0; s < substeps; s++)
            {
                JobHandle all = default;
                for (int i = 0; i < s_Group.Count; i++)
                {
                    s_H[i] = s_Group[i].Part1(s, s_H[i]);
                    all = JobHandle.CombineDependencies(all, s_H[i]);
                }
                all = SoftContactWorld.ScheduleCorners(s_Group, all);
                for (int i = 0; i < s_Group.Count; i++) s_H[i] = s_Group[i].Part2(s, all);
                // The next substep's corners wait for every contact job of this one (they read the corners).
                JobHandle done = default;
                for (int i = 0; i < s_Group.Count; i++) done = JobHandle.CombineDependencies(done, s_H[i]);
                for (int i = 0; i < s_Group.Count; i++) s_H[i] = done;
            }
            for (int i = 0; i < s_Group.Count; i++) s_Group[i].Rest(s_H[i]);
            s_Members.Clear();
            s_Group.Clear();
        }
    }

    /// <summary>The soft contact hash's cells (no static state: called from Burst jobs).</summary>
    internal static class SoftContactGrid
    {
        public const int BucketBits = 18, Buckets = 1 << BucketBits;

        public static int Bucket(int x, int y, int z) => (int)((uint)(x * 73856093 ^ y * 19349663 ^ z * 83492791) & (Buckets - 1));

        /// <summary>The cells a triangle's box out by pad touches (at most 7 a side: a larger triangle is seen near its middle only).</summary>
        public static void Range(float3 a, float3 b, float3 c, float pad, float inv, out int3 lo, out int3 hi)
        {
            float3 mn = math.min(a, math.min(b, c)) - pad, mx = math.max(a, math.max(b, c)) + pad;
            lo = (int3)math.floor(mn * inv); hi = (int3)math.floor(mx * inv);
            int3 mid = (lo + hi) / 2;
            lo = math.max(lo, mid - 3); hi = math.min(hi, mid + 3);
        }

        public static float3 F(Vec3 v) => new float3(v.x, v.y, v.z);
    }

    /// <summary>A body's soft contact state: per particle the side and body it was last seen on, and its allowance.</summary>
    public sealed class SoftContactBinding : IDisposable
    {
        /// <summary>Per particle: ((other body + 1) &lt;&lt; 1) | (1 on the front of its triangle), 0 none near, -1 joined as built (left out).</summary>
        public NativeArray<int> Side;
        public NativeArray<float> Allow;
        /// <summary>Per particle: bit k set when it is tied to the body at hash index k (SoftBodyObject.ContactTies).</summary>
        public NativeArray<int> Tie;
        /// <summary>Particles pushed, of them pushed through (back to the side they were on), and left out as joined, since read.</summary>
        public NativeArray<int> Stats;
        public float4x4 SimToWorld, WorldToSim;
        internal bool Scheduled, Seeded;
        int _count;
        public int Pushed, Crossed, Joined;

        internal void Grow(int n)
        {
            if (!Stats.IsCreated) Stats = new NativeArray<int>(3, Allocator.Persistent);
            if (!Tie.IsCreated || Tie.Length < n) { if (Tie.IsCreated) Tie.Dispose(); Tie = new NativeArray<int>(Math.Max(16, n + n / 4), Allocator.Persistent); }
            if (Side.IsCreated && Side.Length >= n) { if (n > _count) Clear(_count, n); _count = Math.Max(_count, n); return; }
            var side = new NativeArray<int>(Math.Max(16, n + n / 4), Allocator.Persistent);
            var allow = new NativeArray<float>(side.Length, Allocator.Persistent);
            if (Side.IsCreated)
            {
                int keep = Math.Min(_count, n);
                NativeArray<int>.Copy(Side, side, keep); NativeArray<float>.Copy(Allow, allow, keep);
                Side.Dispose(); Allow.Dispose();
            }
            Side = side; Allow = allow;
            _count = n;
        }

        void Clear(int from, int to) { for (int i = from; i < to; i++) { Side[i] = 0; Allow[i] = 0f; } }

        /// <summary>After the body's jobs completed: adds the job's counts to Pushed and Crossed.</summary>
        internal void Collect()
        {
            if (!Scheduled || !Stats.IsCreated) return;
            Scheduled = false;
            Pushed += Stats[0]; Crossed += Stats[1]; Joined += Stats[2]; Stats[0] = 0; Stats[1] = 0; Stats[2] = 0;
        }

        public void Dispose()
        {
            if (Side.IsCreated) Side.Dispose();
            if (Allow.IsCreated) Allow.Dispose();
            if (Tie.IsCreated) Tie.Dispose();
            if (Stats.IsCreated) Stats.Dispose();
        }
    }

    /// <summary>
    /// One body's particles kept on their side of the nearest other soft body's surface (<see cref="SoftContactWorld"/>):
    /// the nearest triangle of another body within Reach in the particle's cell; a particle beside its edge (the nearest
    /// point on an edge, the particle off the triangle's plane by less than half its distance) is left and takes the side
    /// it is on (it may go round a free edge). Pushed at most MaxStep, the velocity into the surface taken out.
    /// </summary>
    [BurstCompile]
    public struct SoftContactJob : IJobParallelFor
    {
        public NativeArray<Vec3> Positions;
        public NativeArray<Vec3> Velocities;
        [ReadOnly] public NativeArray<float> InvMass;
        public NativeArray<int> Side;
        public NativeArray<float> Allow;
        [NativeDisableParallelForRestriction] public NativeArray<int> Stats;
        public float4x4 SimToWorld, WorldToSim;
        public int Self;
        [ReadOnly] public NativeArray<float3> A, B, C;
        [ReadOnly] public NativeArray<int> TriBody, Start, Entries;
        public float Inv, Reach, Thickness, Share, MaxStep, Settle, InvDt, Join, Rearm;
        /// <summary>1 on the body's first contact step: particles within Join of another body are marked joined.</summary>
        public int Seed;
        [ReadOnly] public NativeArray<int> Rank;
        public int OneWay;
        [ReadOnly] public NativeArray<int> Tie;
        public int HeldStays, Offset;
        /// <summary>1 in a substep: the velocities come from the positions after it, so they are left.</summary>
        public int KeepVelocity;
        /// <summary>1: always the front of the nearest triangle (SoftContactWorld.Front).</summary>
        public int FrontSide;
        [ReadOnly] public NativeArray<byte> Held, TriHeld;

        public unsafe void Execute(int i)
        {
            if (InvMass[i] <= 0f || (Side[i] == -1 && Rearm <= 0f)) return;
            Vec3 p = Positions[i];
            float3 w = math.transform(SimToWorld, new float3(p.x, p.y, p.z));
            int3 cell = (int3)math.floor(w * Inv);
            int bucket = SoftContactGrid.Bucket(cell.x, cell.y, cell.z);
            int from = Start[bucket], to = math.min(Start[bucket + 1], Entries.Length);
            float best = Reach * Reach;
            int bestT = -1;
            float3 bestQ = default;
            int tie = Tie[i];
            for (int k = from; k < to; k++)
            {
                int t = Entries[k];
                if (TriBody[t] == Self || (tie != 0 && TriBody[t] < 32 && (tie & (1 << TriBody[t])) != 0)) continue;
                float3 q = Closest(w, A[t], B[t], C[t]);
                float d2 = math.lengthsq(w - q);
                if (d2 < best) { best = d2; bestT = t; bestQ = q; }
            }
            if (Side[i] == -1)
            {
                // Joined as built: back in once clear of every other body (a cut sheet lifted off the duct it lay on).
                if (bestT < 0 || best > Rearm * Rearm) Side[i] = 0;
                return;
            }
            if (bestT < 0) { Side[i] = 0; return; }
            if (Seed != 0 && best < Join * Join)
            {
                Side[i] = -1;
                Interlocked.Increment(ref ((int*)Stats.GetUnsafePtr())[2]);
                return;
            }
            float3 n = math.cross(B[bestT] - A[bestT], C[bestT] - A[bestT]);
            float nl = math.length(n);
            if (nl < 1e-12f) return;
            n /= nl;
            float s = math.dot(w - bestQ, n);
            float dist = math.sqrt(best);
            int owner = TriBody[bestT] + 1;
            int code = Side[i];
            bool known = code != 0 && (code >> 1) == owner;
            float sign = known ? ((code & 1) != 0 ? 1f : -1f) : (s >= 0f ? 1f : -1f);
            float allow = known ? Allow[i] : math.min(Thickness, math.abs(s));
            if (FrontSide != 0)
            {
                sign = 1f;
                // First seen (or seen again after a gap) nearer than Thickness or inside: allowed where it is.
                allow = known ? Allow[i] : math.min(Thickness, s);
            }
            if (dist > 1e-6f && math.abs(s) < 0.5f * dist)
            {
                // Beside an edge: no push; the side it is on now.
                Side[i] = (owner << 1) | (s >= 0f ? 1 : 0);
                Allow[i] = known ? allow : Thickness;
                return;
            }
            allow = math.min(Thickness, allow + Settle);
            float h = sign * s;
            bool moves = OneWay == 0 || Rank[Self] < Rank[owner - 1];
            float share = OneWay != 0 ? 1f : Share;
            if (HeldStays != 0)
            {
                bool selfHeld = Held[Offset + i] != 0, otherHeld = TriHeld[bestT] != 0;
                if (selfHeld && otherHeld) { moves = true; share = 0.5f; }
                else if (selfHeld != otherHeld) moves = otherHeld;
            }
            if (h < allow && moves)
            {
                float push = math.min((allow - h) * share, MaxStep);
                float3 dir = n * sign;
                w += dir * push;
                float3 sp = math.transform(WorldToSim, w);
                Positions[i] = new Vec3(sp.x, sp.y, sp.z);
                if (KeepVelocity == 0)
                {
                    float3 ds = math.normalizesafe(math.rotate(WorldToSim, dir));
                    Vec3 v = Velocities[i];
                    float3 vv = new float3(v.x, v.y, v.z);
                    float vn = math.dot(vv, ds);
                    if (vn < 0f) { vv -= ds * vn; Velocities[i] = new Vec3(vv.x, vv.y, vv.z); }
                }
                int* stats = (int*)Stats.GetUnsafePtr();
                Interlocked.Increment(ref stats[0]);
                if (h < 0f) Interlocked.Increment(ref stats[1]);
            }
            Side[i] = (owner << 1) | (sign > 0f ? 1 : 0);
            Allow[i] = allow;
        }

        /// <summary>The closest point of a triangle to p (Ericson, Real-Time Collision Detection 5.1.5).</summary>
        static float3 Closest(float3 p, float3 a, float3 b, float3 c)
        {
            float3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = math.dot(ab, ap), d2 = math.dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            float3 bp = p - b;
            float d3 = math.dot(ab, bp), d4 = math.dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            float3 cp = p - c;
            float d5 = math.dot(ab, cp), d6 = math.dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float denom = 1f / (va + vb + vc);
            return a + ab * (vb * denom) + ac * (vc * denom);
        }
    }
}
