using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Surgeo.Runtime
{
    /// <summary>
    /// NativeArray mirrors of one <see cref="SoftBodyState"/> for the Burst jobs. Particle arrays (positions, previous
    /// positions, velocities, inverse masses) are uploaded at the start of every step because cutting, grabbing and the
    /// user may edit the managed arrays between steps, and downloaded after the jobs complete; that is 4 + 3 copies of
    /// ParticleCount * 12 bytes, microseconds for a few thousand particles. Constraint lists are re uploaded only when
    /// ConstraintVersion or a list Version changed, the surface triangle slots only when TopologyVersion changed,
    /// attachments every step (their targets move with the hand). Capacities follow the managed arrays and only grow.
    /// </summary>
    public sealed class NativeSoftBodyBuffers : IDisposable
    {
        // particles
        public NativeArray<Vec3> Positions;
        public NativeArray<Vec3> PrevPositions;
        public NativeArray<Vec3> Velocities;
        public NativeArray<Vec3> ContactNormals;
        public NativeArray<Vec3> GradScratch;
        public NativeArray<float> InvMass;
        public NativeArray<Vec3> RestPositions;
        /// <summary>1 when the last collision pass pushed the particle out along a supporting normal (kept between steps).</summary>
        public NativeArray<byte> Supported;
        /// <summary>InvMass with supported particles scaled by SolverSettings.ContactMassScale, rebuilt every substep.</summary>
        public NativeArray<float> SolveInvMass;
        public int ParticleCount;

        // constraints
        public NativeArray<DistanceConstraintData> Distance;
        public NativeArray<float> LambdaDistance;
        public int DistanceCount;
        public NativeArray<BendingConstraintData> Bending;
        public NativeArray<float> LambdaBending;
        public int BendingCount;
        public NativeArray<VolumeConstraintData> Volume;
        public NativeArray<float> LambdaVolume;
        public int VolumeCount;
        /// <summary>
        /// With ParallelConstraints the distance and volume arrays are sorted by colour (graph colouring: no two
        /// constraints of one colour share a particle). ColorStart[c] .. ColorStart[c + 1] is colour c; the last colour
        /// is the overflow group (constraints that found no free colour among 64), solved on one thread.
        /// </summary>
        public bool Colored;
        public readonly List<int> DistanceColorStart = new List<int>(66);
        public readonly List<int> VolumeColorStart = new List<int>(66);
        private bool _uploadedColored;
        /// <summary>Time of the last constraint upload with colouring (ms, main thread), for the measurements of the cutting lab.</summary>
        public static double LastColoredUploadMilliseconds, MaxColoredUploadMilliseconds, LastColoringJobMilliseconds;
        public static int ColoredUploads;
        public NativeArray<AttachmentConstraintData> Attachments;
        public NativeArray<float> LambdaAttachment;
        public NativeArray<byte> BrokenFlags;
        public int AttachmentCount;
        public NativeArray<int> ClusterIndices;
        public NativeArray<ShapeMatchClusterData> Clusters;
        public int ClusterIndexCount;
        public int ClusterCount;

        // surface topology (3 ints per slot, -1 dead)
        public NativeArray<int> RawTriangles;
        public int TriangleSlotCount;

        // collision
        public NativeArray<CollisionShape> Shapes;
        public NativeArray<Bounds3> ShapeBounds;
        public NativeArray<float> ShapeMu;
        public int ShapeCount;
        // Shape grid (many shapes: a particle tests only the shapes whose bounds touch its cell, plus the unbounded or
        // very large ones in GridAlways). Built on the main thread with the shapes; both lists hold shape indices in
        // ascending order, so a particle meets its shapes in the same order as without the grid.
        public const int GridThreshold = 64;
        public bool UseGrid;
        public Vec3 GridMin;
        public float GridInvCell;
        public int GridNx, GridNy, GridNz;
        public NativeArray<int> GridStart;
        public NativeArray<int> GridItems;
        public NativeArray<int> GridAlways;
        public int GridAlwaysCount;
        private int[] _gridCount = new int[1];
        private int[] _gridAlways = new int[16];
        private int[] _gridItems = new int[64];
        public NativeQueue<ContactRecord> Contacts;

        // outputs
        public NativeList<int> TornIndices;
        /// <summary>[0] enclosed volume of the last substep.</summary>
        public NativeArray<float> Stats;

        private int _constraintVersion = int.MinValue, _distanceVersion = int.MinValue, _bendingVersion = int.MinValue, _volumeVersion = int.MinValue;
        private int _topologyVersion = int.MinValue;
        private int _particleVersion = int.MinValue, _restCount = -1, _clusterVersion = int.MinValue, _clusterIndexVersion = int.MinValue;
        private int _syncedSlots = -1;
        public bool IsCreated { get; private set; }

        public int ParticleCapacity => Positions.IsCreated ? Positions.Length : 0;

        // ------------------------------------------------------------------ sync in

        /// <summary>Uploads everything the jobs need for one step. contactRadius = ParticleRadius + CollisionMargin.</summary>
        public void SyncFromState(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount, float contactRadius)
        {
            EnsureCreated();
            int n = state.ParticleCount;
            ParticleCount = n;
            EnsureParticleCapacity(state.Positions.Length);
            NativeArray<Vec3>.Copy(state.Positions, 0, Positions, 0, n);
            NativeArray<Vec3>.Copy(state.PrevPositions, 0, PrevPositions, 0, n);
            NativeArray<Vec3>.Copy(state.Velocities, 0, Velocities, 0, n);
            NativeArray<float>.Copy(state.InvMass, 0, InvMass, 0, n);
            if (state.ParticleVersion != _particleVersion || n != _restCount)
            {
                // Rest positions only change when particles are added (cutting), so they are uploaded on that version.
                NativeArray<Vec3>.Copy(state.RestPositions, 0, RestPositions, 0, n);
                _particleVersion = state.ParticleVersion;
                _restCount = n;
            }

            bool constraintsChanged = state.ConstraintVersion != _constraintVersion
                || state.Distance.Version != _distanceVersion || state.Bending.Version != _bendingVersion || state.Volume.Version != _volumeVersion
                || state.Distance.Count != DistanceCount || state.Bending.Count != BendingCount || state.Volume.Count != VolumeCount;
            if (constraintsChanged || settings.ParallelConstraints != _uploadedColored)
            {
                Colored = settings.ParallelConstraints;
                _uploadedColored = Colored;
                if (Colored)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    UploadColored(state.Distance, state.Volume, n);
                    LastColoredUploadMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    MaxColoredUploadMilliseconds = Math.Max(MaxColoredUploadMilliseconds, LastColoredUploadMilliseconds);
                    ColoredUploads++;
                }
                else
                {
                    UploadDistance(state.Distance);
                    UploadVolume(state.Volume);
                }
                UploadBending(state.Bending);
                _constraintVersion = state.ConstraintVersion;
                _distanceVersion = state.Distance.Version;
                _bendingVersion = state.Bending.Version;
                _volumeVersion = state.Volume.Version;
            }
            if (constraintsChanged || state.ShapeClusters.Version != _clusterVersion || state.ShapeMatchIndices.Version != _clusterIndexVersion
                || state.ShapeClusters.Count != ClusterCount || state.ShapeMatchIndices.Count != ClusterIndexCount)
            {
                ClusterCount = state.ShapeClusters.Count;
                ClusterIndexCount = state.ShapeMatchIndices.Count;
                Ensure(ref Clusters, Math.Max(1, state.ShapeClusters.Items.Length));
                Ensure(ref ClusterIndices, Math.Max(1, state.ShapeMatchIndices.Items.Length));
                if (ClusterCount > 0) NativeArray<ShapeMatchClusterData>.Copy(state.ShapeClusters.Items, 0, Clusters, 0, ClusterCount);
                if (ClusterIndexCount > 0) NativeArray<int>.Copy(state.ShapeMatchIndices.Items, 0, ClusterIndices, 0, ClusterIndexCount);
                _clusterVersion = state.ShapeClusters.Version;
                _clusterIndexVersion = state.ShapeMatchIndices.Version;
            }
            UploadAttachments(state.Attachments);

            int slots = state.Surface.TriangleSlotCount;
            if (state.TopologyVersion != _topologyVersion || slots != _syncedSlots || !RawTriangles.IsCreated || RawTriangles.Length < slots * 3)
            {
                int[] raw = state.Surface.RawTriangles;
                Ensure(ref RawTriangles, Math.Max(3, raw.Length));
                NativeArray<int>.Copy(raw, 0, RawTriangles, 0, slots * 3);
                TriangleSlotCount = slots;
                _topologyVersion = state.TopologyVersion;
                _syncedSlots = slots;
            }

            UploadShapes(state, settings, shapes, shapeCount, contactRadius);
            Contacts.Clear();
            TornIndices.Clear();
            Stats[0] = 0f;
        }

        private void UploadDistance(DynamicArray<DistanceConstraintData> list)
        {
            DistanceCount = list.Count;
            Ensure(ref Distance, Math.Max(1, list.Items.Length));
            Ensure(ref LambdaDistance, Distance.Length);
            if (list.Count > 0) NativeArray<DistanceConstraintData>.Copy(list.Items, 0, Distance, 0, list.Count);
        }

        private void UploadBending(DynamicArray<BendingConstraintData> list)
        {
            BendingCount = list.Count;
            Ensure(ref Bending, Math.Max(1, list.Items.Length));
            Ensure(ref LambdaBending, Bending.Length);
            if (list.Count > 0) NativeArray<BendingConstraintData>.Copy(list.Items, 0, Bending, 0, list.Count);
        }

        private void UploadVolume(DynamicArray<VolumeConstraintData> list)
        {
            VolumeCount = list.Count;
            Ensure(ref Volume, Math.Max(1, list.Items.Length));
            Ensure(ref LambdaVolume, Volume.Length);
            if (list.Count > 0) NativeArray<VolumeConstraintData>.Copy(list.Items, 0, Volume, 0, list.Count);
        }

        // ------------------------------------------------------------------ colouring (ParallelConstraints)

        private NativeArray<ulong> _colorMask, _colorMaskVolume;
        private NativeArray<int> _colorOf, _colorOfVolume;
        private NativeArray<int> _colorStarts, _colorStartsVolume;
        private NativeArray<DistanceConstraintData> _distanceStage;
        private NativeArray<VolumeConstraintData> _volumeStage;

        /// <summary>
        /// Distance and volume constraints to the native arrays, grouped by colour: greedy colouring in list order, then
        /// a stable counting sort (two Burst jobs side by side, completed here because the colour offsets are needed to
        /// schedule the solve).
        /// </summary>
        private void UploadColored(DynamicArray<DistanceConstraintData> distance, DynamicArray<VolumeConstraintData> volume, int particles)
        {
            using var profile = CutProfiling.Measure(CutPhase.SolverColoring);
            DistanceCount = distance.Count;
            VolumeCount = volume.Count;
            Ensure(ref Distance, Math.Max(1, distance.Items.Length));
            Ensure(ref LambdaDistance, Distance.Length);
            Ensure(ref _distanceStage, Distance.Length);
            Ensure(ref Volume, Math.Max(1, volume.Items.Length));
            Ensure(ref LambdaVolume, Volume.Length);
            Ensure(ref _volumeStage, Volume.Length);
            Ensure(ref _colorMask, Math.Max(1, particles));
            Ensure(ref _colorMaskVolume, Math.Max(1, particles));
            Ensure(ref _colorOf, Math.Max(1, DistanceCount));
            Ensure(ref _colorOfVolume, Math.Max(1, VolumeCount));
            Ensure(ref _colorStarts, ColorGroups + 1);
            Ensure(ref _colorStartsVolume, ColorGroups + 1);
            if (DistanceCount > 0) NativeArray<DistanceConstraintData>.Copy(distance.Items, 0, _distanceStage, 0, DistanceCount);
            if (VolumeCount > 0) NativeArray<VolumeConstraintData>.Copy(volume.Items, 0, _volumeStage, 0, VolumeCount);
            long jobStart = System.Diagnostics.Stopwatch.GetTimestamp();
            JobHandle d = new ColorDistanceJob { Source = _distanceStage, Count = DistanceCount, Particles = particles, Mask = _colorMask, ColorOf = _colorOf, Starts = _colorStarts, Sorted = Distance }.Schedule();
            JobHandle v = new ColorVolumeJob { Source = _volumeStage, Count = VolumeCount, Particles = particles, Mask = _colorMaskVolume, ColorOf = _colorOfVolume, Starts = _colorStartsVolume, Sorted = Volume }.Schedule();
            JobHandle.ScheduleBatchedJobs();
            JobHandle.CompleteAll(ref d, ref v);
            LastColoringJobMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - jobStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            DistanceColorStart.Clear();
            VolumeColorStart.Clear();
            for (int c = 0; c <= ColorGroups; c++)
            {
                DistanceColorStart.Add(_colorStarts[c]);
                VolumeColorStart.Add(_colorStartsVolume[c]);
            }
        }

        /// <summary>Colours 0..63 plus the overflow group 64 (constraints that found no free colour).</summary>
        public const int ColorGroups = 65;

        private void UploadAttachments(DynamicArray<AttachmentConstraintData> list)
        {
            AttachmentCount = list.Count;
            Ensure(ref Attachments, Math.Max(1, list.Items.Length));
            Ensure(ref LambdaAttachment, Attachments.Length);
            Ensure(ref BrokenFlags, Attachments.Length);
            if (list.Count > 0) NativeArray<AttachmentConstraintData>.Copy(list.Items, 0, Attachments, 0, list.Count);
            for (int i = 0; i < list.Count; i++) BrokenFlags[i] = 0;
        }

        private void UploadShapes(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount, float contactRadius)
        {
            if (shapes == null) shapeCount = 0;
            else if (shapeCount > shapes.Length) shapeCount = shapes.Length;
            ShapeCount = shapeCount;
            Ensure(ref Shapes, Math.Max(1, shapeCount));
            Ensure(ref ShapeBounds, Shapes.Length);
            Ensure(ref ShapeMu, Shapes.Length);
            Ensure(ref GridStart, 2);
            Ensure(ref GridItems, 1);
            Ensure(ref GridAlways, 1);
            UseGrid = false;
            if (shapeCount == 0) return;
            NativeArray<CollisionShape>.Copy(shapes, 0, Shapes, 0, shapeCount);
            // Same numbers the managed collision solver computes (MathF on the main thread, so bit identical).
            float materialFriction = MathF.Max(0f, state.Material.Friction);
            for (int s = 0; s < shapeCount; s++)
            {
                Bounds3 b = shapes[s].GetBounds();
                b.Expand(contactRadius);
                ShapeBounds[s] = b;
                ShapeMu[s] = MathF.Sqrt(MathF.Max(0f, shapes[s].Friction * materialFriction)) * settings.FrictionMultiplier;
            }
            if (shapeCount >= GridThreshold) BuildShapeGrid(shapeCount, contactRadius);
        }

        private static bool Finite(in Bounds3 b, float limit) =>
            b.IsValid && b.Max.x - b.Min.x < limit && b.Max.y - b.Min.y < limit && b.Max.z - b.Min.z < limit &&
            !float.IsInfinity(b.Min.x) && !float.IsInfinity(b.Min.y) && !float.IsInfinity(b.Min.z) &&
            !float.IsInfinity(b.Max.x) && !float.IsInfinity(b.Max.y) && !float.IsInfinity(b.Max.z);

        /// <summary>
        /// A uniform grid (at most 48 cells along each axis) over the bounds of the bounded shapes. A shape that would
        /// cover more than 512 cells, or has no finite bounds (a plane), is tested by every particle.
        /// </summary>
        private void BuildShapeGrid(int shapeCount, float contactRadius)
        {
            const int MaxDim = 48, MaxCellsPerShape = 512;
            const float Huge = 1e4f;
            Bounds3 all = Bounds3.Empty;
            int finite = 0;
            for (int s = 0; s < shapeCount; s++)
            {
                Bounds3 b = ShapeBounds[s];
                if (!Finite(in b, Huge)) continue;
                all.Encapsulate(b.Min); all.Encapsulate(b.Max);
                finite++;
            }
            if (finite < GridThreshold || !all.IsValid) return;
            Vec3 size = all.Max - all.Min;
            float longest = MathF.Max(size.x, MathF.Max(size.y, size.z));
            // MaxDim - 1 cells span the bounds, so every point up to their maximum has a cell (with the + 1 below).
            float cell = MathF.Max(longest / (MaxDim - 1), MathF.Max(2f * contactRadius, 1e-6f));
            float inv = 1f / cell;
            int nx = Math.Max(1, Math.Min(MaxDim, (int)MathF.Ceiling(size.x * inv) + 1));
            int ny = Math.Max(1, Math.Min(MaxDim, (int)MathF.Ceiling(size.y * inv) + 1));
            int nz = Math.Max(1, Math.Min(MaxDim, (int)MathF.Ceiling(size.z * inv) + 1));
            int cells = nx * ny * nz;
            if (_gridCount.Length < cells + 1) _gridCount = new int[Math.Max(cells + 1, _gridCount.Length * 2)];
            Array.Clear(_gridCount, 0, cells + 1);
            int always = 0;
            // Pass 1: counts (and the shapes every particle tests).
            for (int s = 0; s < shapeCount; s++)
            {
                Bounds3 b = ShapeBounds[s];
                if (!Finite(in b, Huge) || !CellRange(in b, all.Min, inv, nx, ny, nz, out int x0, out int y0, out int z0, out int x1, out int y1, out int z1) ||
                    (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > MaxCellsPerShape)
                {
                    if (_gridAlways.Length <= always) Array.Resize(ref _gridAlways, _gridAlways.Length * 2);
                    _gridAlways[always++] = s;
                    continue;
                }
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                            _gridCount[(x * ny + y) * nz + z + 1]++;
            }
            for (int c = 0; c < cells; c++) _gridCount[c + 1] += _gridCount[c];
            int total = _gridCount[cells];
            if (_gridItems.Length < Math.Max(1, total)) _gridItems = new int[Math.Max(total, _gridItems.Length * 2)];
            Ensure(ref GridStart, cells + 1);
            for (int c = 0; c <= cells; c++) GridStart[c] = _gridCount[c];
            // Pass 2: fill in shape order (each cell's list ascending).
            for (int s = 0; s < shapeCount; s++)
            {
                Bounds3 b = ShapeBounds[s];
                if (!Finite(in b, Huge) || !CellRange(in b, all.Min, inv, nx, ny, nz, out int x0, out int y0, out int z0, out int x1, out int y1, out int z1) ||
                    (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > MaxCellsPerShape) continue;
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                            _gridItems[_gridCount[(x * ny + y) * nz + z]++] = s;
            }
            Ensure(ref GridItems, Math.Max(1, total));
            if (total > 0) NativeArray<int>.Copy(_gridItems, 0, GridItems, 0, total);
            Ensure(ref GridAlways, Math.Max(1, always));
            if (always > 0) NativeArray<int>.Copy(_gridAlways, 0, GridAlways, 0, always);
            GridAlwaysCount = always;
            GridMin = all.Min;
            GridInvCell = inv;
            GridNx = nx; GridNy = ny; GridNz = nz;
            UseGrid = true;
        }

        private static bool CellRange(in Bounds3 b, Vec3 min, float inv, int nx, int ny, int nz, out int x0, out int y0, out int z0, out int x1, out int y1, out int z1)
        {
            x0 = Clamp((int)MathF.Floor((b.Min.x - min.x) * inv), nx); x1 = Clamp((int)MathF.Floor((b.Max.x - min.x) * inv), nx);
            y0 = Clamp((int)MathF.Floor((b.Min.y - min.y) * inv), ny); y1 = Clamp((int)MathF.Floor((b.Max.y - min.y) * inv), ny);
            z0 = Clamp((int)MathF.Floor((b.Min.z - min.z) * inv), nz); z1 = Clamp((int)MathF.Floor((b.Max.z - min.z) * inv), nz);
            return x0 <= x1 && y0 <= y1 && z0 <= z1;
        }

        private static int Clamp(int v, int n) => v < 0 ? 0 : v >= n ? n - 1 : v;

        // ------------------------------------------------------------------ sync out

        /// <summary>Copies the particle arrays and contact normals back into the managed state (only [0, ParticleCount)).</summary>
        public void SyncToState(SoftBodyState state, bool contactNormalsValid)
        {
            int n = Math.Min(ParticleCount, state.ParticleCount);
            NativeArray<Vec3>.Copy(Positions, 0, state.Positions, 0, n);
            NativeArray<Vec3>.Copy(PrevPositions, 0, state.PrevPositions, 0, n);
            NativeArray<Vec3>.Copy(Velocities, 0, state.Velocities, 0, n);
            if (contactNormalsValid) NativeArray<Vec3>.Copy(ContactNormals, 0, state.ContactNormals, 0, n);
            else Array.Clear(state.ContactNormals, 0, n);
        }

        // ------------------------------------------------------------------ allocation

        private void EnsureCreated()
        {
            if (IsCreated) return;
            Contacts = new NativeQueue<ContactRecord>(Allocator.Persistent);
            TornIndices = new NativeList<int>(64, Allocator.Persistent);
            Stats = new NativeArray<float>(4, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            IsCreated = true;
        }

        private void EnsureParticleCapacity(int capacity)
        {
            capacity = Math.Max(16, capacity);
            if (Positions.IsCreated && Positions.Length >= capacity) return;
            Ensure(ref Positions, capacity);
            Ensure(ref PrevPositions, capacity);
            Ensure(ref Velocities, capacity);
            Ensure(ref ContactNormals, capacity);
            Ensure(ref GradScratch, capacity);
            Ensure(ref InvMass, capacity);
            Ensure(ref RestPositions, capacity);
            Ensure(ref Supported, capacity);
            Ensure(ref SolveInvMass, capacity);
            _particleVersion = int.MinValue;
        }

        /// <summary>Clears the contact support flags of the first n particles (same rule as the managed solver).</summary>
        public void ClearSupport(int n)
        {
            if (!Supported.IsCreated) return;
            n = Math.Min(n, Supported.Length);
            for (int i = 0; i < n; i++) Supported[i] = 0;
        }

        private static void Ensure<T>(ref NativeArray<T> array, int capacity) where T : unmanaged
        {
            if (array.IsCreated && array.Length >= capacity) return;
            int newCap = array.IsCreated ? Math.Max(capacity, array.Length * 2) : capacity;
            if (array.IsCreated) array.Dispose();
            array = new NativeArray<T>(newCap, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        }

        private static void DisposeIf<T>(ref NativeArray<T> array) where T : unmanaged
        {
            if (array.IsCreated) array.Dispose();
        }

        public void Dispose()
        {
            if (!IsCreated) return;
            DisposeIf(ref Positions); DisposeIf(ref PrevPositions); DisposeIf(ref Velocities); DisposeIf(ref ContactNormals); DisposeIf(ref GradScratch); DisposeIf(ref InvMass); DisposeIf(ref RestPositions);
            DisposeIf(ref Supported); DisposeIf(ref SolveInvMass);
            DisposeIf(ref ClusterIndices); DisposeIf(ref Clusters);
            DisposeIf(ref Distance); DisposeIf(ref LambdaDistance);
            DisposeIf(ref _colorMask); DisposeIf(ref _colorOf); DisposeIf(ref _colorStarts); DisposeIf(ref _distanceStage); DisposeIf(ref _volumeStage);
            DisposeIf(ref _colorMaskVolume); DisposeIf(ref _colorOfVolume); DisposeIf(ref _colorStartsVolume);
            DisposeIf(ref Bending); DisposeIf(ref LambdaBending);
            DisposeIf(ref Volume); DisposeIf(ref LambdaVolume);
            DisposeIf(ref Attachments); DisposeIf(ref LambdaAttachment); DisposeIf(ref BrokenFlags);
            DisposeIf(ref RawTriangles);
            DisposeIf(ref Shapes); DisposeIf(ref ShapeBounds); DisposeIf(ref ShapeMu);
            DisposeIf(ref GridStart); DisposeIf(ref GridItems); DisposeIf(ref GridAlways);
            UseGrid = false;
            if (Contacts.IsCreated) Contacts.Dispose();
            if (TornIndices.IsCreated) TornIndices.Dispose();
            DisposeIf(ref Stats);
            IsCreated = false;
            _constraintVersion = _distanceVersion = _bendingVersion = _volumeVersion = _topologyVersion = int.MinValue;
            _syncedSlots = -1;
            _particleVersion = _clusterVersion = _clusterIndexVersion = int.MinValue; _restCount = -1;
            ClusterCount = ClusterIndexCount = 0;
            DistanceCount = BendingCount = VolumeCount = AttachmentCount = ShapeCount = TriangleSlotCount = ParticleCount = 0;
        }
    }

    /// <summary>
    /// Graph colouring of the distance constraints for the parallel solve: each constraint takes the first colour that
    /// neither of its particles has yet (64 colours in a bit mask per particle; none free: the overflow group 64), then a
    /// stable counting sort writes them grouped by colour. Starts[c] is where colour c begins, Starts[65] the end.
    /// </summary>
    [BurstCompile]
    public struct ColorDistanceJob : IJob
    {
        [ReadOnly] public NativeArray<DistanceConstraintData> Source;
        public int Count, Particles;
        public NativeArray<ulong> Mask;
        public NativeArray<int> ColorOf;
        public NativeArray<int> Starts;
        [WriteOnly] public NativeArray<DistanceConstraintData> Sorted;

        public void Execute()
        {
            for (int i = 0; i < Particles; i++) Mask[i] = 0UL;
            for (int c = 0; c < Starts.Length; c++) Starts[c] = 0;
            for (int i = 0; i < Count; i++)
            {
                DistanceConstraintData d = Source[i];
                ulong used = Mask[d.A] | Mask[d.B];
                int col = math.tzcnt(~used); // 64 when all 64 colours are taken
                if (col < 64) { ulong bit = 1UL << col; Mask[d.A] |= bit; Mask[d.B] |= bit; }
                ColorOf[i] = col;
                Starts[col + 1]++;
            }
            ColoringJobs.Scan(Starts);
            for (int i = 0; i < Count; i++)
            {
                int col = ColorOf[i];
                Sorted[Starts[col]] = Source[i];
                Starts[col]++;
            }
            ColoringJobs.Unshift(Starts);
        }
    }

    /// <summary>Same colouring for the tetrahedral volume constraints (four particles each).</summary>
    [BurstCompile]
    public struct ColorVolumeJob : IJob
    {
        [ReadOnly] public NativeArray<VolumeConstraintData> Source;
        public int Count, Particles;
        public NativeArray<ulong> Mask;
        public NativeArray<int> ColorOf;
        public NativeArray<int> Starts;
        [WriteOnly] public NativeArray<VolumeConstraintData> Sorted;

        public void Execute()
        {
            for (int i = 0; i < Particles; i++) Mask[i] = 0UL;
            for (int c = 0; c < Starts.Length; c++) Starts[c] = 0;
            for (int i = 0; i < Count; i++)
            {
                VolumeConstraintData v = Source[i];
                ulong used = Mask[v.A] | Mask[v.B] | Mask[v.C] | Mask[v.D];
                int col = math.tzcnt(~used);
                if (col < 64) { ulong bit = 1UL << col; Mask[v.A] |= bit; Mask[v.B] |= bit; Mask[v.C] |= bit; Mask[v.D] |= bit; }
                ColorOf[i] = col;
                Starts[col + 1]++;
            }
            ColoringJobs.Scan(Starts);
            for (int i = 0; i < Count; i++)
            {
                int col = ColorOf[i];
                Sorted[Starts[col]] = Source[i];
                Starts[col]++;
            }
            ColoringJobs.Unshift(Starts);
        }
    }

    internal static class ColoringJobs
    {
        /// <summary>Counts in [c + 1] to start offsets in [c] (prefix sum); the last entry becomes the total.</summary>
        public static void Scan(NativeArray<int> starts)
        {
            int offset = 0;
            for (int c = 0; c < starts.Length - 1; c++)
            {
                int n = starts[c + 1];
                starts[c] = offset;
                offset += n;
            }
            starts[starts.Length - 1] = offset;
        }

        /// <summary>After the scatter starts[c] points at the end of colour c, which is the start of c + 1: shift back.</summary>
        public static void Unshift(NativeArray<int> starts)
        {
            for (int c = starts.Length - 2; c > 0; c--) starts[c] = starts[c - 1];
            starts[0] = 0;
        }
    }
}
