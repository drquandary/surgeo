using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Binary round trip of a <see cref="SoftBodyAssetData"/>. The Unity layer stores the blob inside a ScriptableObject
    /// (SoftBodyAsset) because Unity's own serializer cannot handle the nested arrays of structs efficiently and would
    /// balloon text serialized assets. Format: magic "SBA1", a format version, then every field in declaration order.
    /// Arrays are length prefixed (-1 for null). The BuildReport is written as its Summary text, its counters and its
    /// messages; the stage timing dictionary and the stopwatch are not serialized (the Summary carries the total).
    /// Little endian floats, ints and UTF8 strings through BinaryWriter/BinaryReader, so the blob is portable between
    /// the .NET CLI and Unity on every platform.
    /// </summary>
    public static class SoftBodyAssetSerializer
    {
        public const string Magic = "SBA1";
        public const int FormatVersion = 1;

        // ------------------------------------------------------------------ public API

        public static byte[] Serialize(SoftBodyAssetData asset)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            using (var stream = new MemoryStream(EstimateSize(asset)))
            {
                using (var w = new BinaryWriter(stream, Encoding.UTF8, true)) Write(w, asset);
                return stream.ToArray();
            }
        }

        public static SoftBodyAssetData Deserialize(byte[] blob)
        {
            if (blob == null) throw new ArgumentNullException(nameof(blob));
            using (var stream = new MemoryStream(blob, false))
            using (var r = new BinaryReader(stream, Encoding.UTF8, true))
            {
                return Read(r);
            }
        }

        /// <summary>True when the blob starts with the expected magic and a known format version.</summary>
        public static bool IsValidBlob(byte[] blob)
        {
            if (blob == null || blob.Length < 8) return false;
            return blob[0] == (byte)'S' && blob[1] == (byte)'B' && blob[2] == (byte)'A' && blob[3] == (byte)'1'
                && BitConverter.ToInt32(blob, 4) <= FormatVersion;
        }

        // ------------------------------------------------------------------ write

        public static void Write(BinaryWriter w, SoftBodyAssetData a)
        {
            w.Write(Magic.ToCharArray());
            w.Write(FormatVersion);

            WriteString(w, a.SourceName);
            w.Write(a.Version);
            w.Write((int)a.Mode);
            w.Write((int)a.Classification);
            WriteString(w, a.MaterialPresetName);

            // particles
            WriteVec3Array(w, a.RestPositions);
            WriteFloatArray(w, a.InverseMass);
            WriteFlags(w, a.Flags);
            w.Write(a.SurfaceParticleCount);
            w.Write(a.ParticleSpacing);

            // simulation surface
            WriteIntArray(w, a.SurfaceTriangles);
            WriteIntArray(w, a.SurfaceTriangleSubMesh);

            // constraints
            WriteDistance(w, a.DistanceConstraints);
            WriteBending(w, a.BendingConstraints);
            WriteVolume(w, a.VolumeConstraints);
            WriteIntArray(w, a.ShapeMatchIndices);
            WriteClusters(w, a.ShapeMatchClusters);
            WriteGlobalVolume(w, a.GlobalVolume);

            // collision
            WriteIntArray(w, a.CollisionProxyTriangles);
            w.Write(a.ParticleRadius);

            // voxel debug data
            WriteVec3i(w, a.VoxelDimensions);
            WriteVec3(w, a.VoxelOrigin);
            w.Write(a.VoxelSize);
            WriteByteArray(w, a.VoxelOccupancy);

            // render
            WriteMesh(w, a.RenderMesh);
            WriteBinding(w, a.Binding);
            WriteTransform3(w, a.SourceToSimulation);

            // report and settings
            WriteReport(w, a.Report);
            WriteSettings(w, a.SettingsUsed);
        }

        // ------------------------------------------------------------------ read

        public static SoftBodyAssetData Read(BinaryReader r)
        {
            char[] magic = r.ReadChars(4);
            if (new string(magic) != Magic) throw new InvalidDataException("Not a Surgeo soft body asset blob (bad magic).");
            int version = r.ReadInt32();
            if (version > FormatVersion) throw new InvalidDataException("Soft body asset blob version " + version + " is newer than this reader (" + FormatVersion + ").");

            var a = new SoftBodyAssetData();
            a.SourceName = ReadString(r);
            a.Version = r.ReadInt32();
            a.Mode = (SimulationMode)r.ReadInt32();
            a.Classification = (GeometryClass)r.ReadInt32();
            a.MaterialPresetName = ReadString(r);

            a.RestPositions = ReadVec3Array(r) ?? Array.Empty<Vec3>();
            a.InverseMass = ReadFloatArray(r) ?? Array.Empty<float>();
            a.Flags = ReadFlags(r) ?? Array.Empty<ParticleFlags>();
            a.SurfaceParticleCount = r.ReadInt32();
            a.ParticleSpacing = r.ReadSingle();

            a.SurfaceTriangles = ReadIntArray(r) ?? Array.Empty<int>();
            a.SurfaceTriangleSubMesh = ReadIntArray(r) ?? Array.Empty<int>();

            a.DistanceConstraints = ReadDistance(r);
            a.BendingConstraints = ReadBending(r);
            a.VolumeConstraints = ReadVolume(r);
            a.ShapeMatchIndices = ReadIntArray(r) ?? Array.Empty<int>();
            a.ShapeMatchClusters = ReadClusters(r);
            a.GlobalVolume = ReadGlobalVolume(r);

            a.CollisionProxyTriangles = ReadIntArray(r) ?? Array.Empty<int>();
            a.ParticleRadius = r.ReadSingle();

            a.VoxelDimensions = ReadVec3i(r);
            a.VoxelOrigin = ReadVec3(r);
            a.VoxelSize = r.ReadSingle();
            a.VoxelOccupancy = ReadByteArray(r) ?? Array.Empty<byte>();

            a.RenderMesh = ReadMesh(r);
            a.Binding = ReadBinding(r);
            a.SourceToSimulation = ReadTransform3(r);

            a.Report = ReadReport(r);
            a.SettingsUsed = ReadSettings(r);
            return a;
        }

        // ------------------------------------------------------------------ primitives

        private static void WriteString(BinaryWriter w, string s)
        {
            if (s == null) { w.Write(false); return; }
            w.Write(true);
            w.Write(s);
        }

        private static string ReadString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

        private static void WriteVec3(BinaryWriter w, Vec3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        private static Vec3 ReadVec3(BinaryReader r) => new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        private static void WriteVec2(BinaryWriter w, Vec2 v) { w.Write(v.x); w.Write(v.y); }
        private static Vec2 ReadVec2(BinaryReader r) => new Vec2(r.ReadSingle(), r.ReadSingle());
        private static void WriteVec3i(BinaryWriter w, Vec3i v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        private static Vec3i ReadVec3i(BinaryReader r) => new Vec3i(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());

        private static void WriteBounds(BinaryWriter w, Bounds3 b) { WriteVec3(w, b.Min); WriteVec3(w, b.Max); }
        private static Bounds3 ReadBounds(BinaryReader r) => new Bounds3(ReadVec3(r), ReadVec3(r));

        private static void WriteMat3(BinaryWriter w, Mat3 m)
        {
            w.Write(m.m00); w.Write(m.m01); w.Write(m.m02);
            w.Write(m.m10); w.Write(m.m11); w.Write(m.m12);
            w.Write(m.m20); w.Write(m.m21); w.Write(m.m22);
        }

        private static Mat3 ReadMat3(BinaryReader r)
        {
            return new Mat3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        }

        private static void WriteTransform3(BinaryWriter w, Transform3 t) { WriteMat3(w, t.Linear); WriteVec3(w, t.Translation); }
        private static Transform3 ReadTransform3(BinaryReader r) { Mat3 m = ReadMat3(r); return new Transform3(m, ReadVec3(r)); }

        private static void WriteIntArray(BinaryWriter w, int[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        private static int[] ReadIntArray(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            var a = new int[n];
            for (int i = 0; i < n; i++) a[i] = r.ReadInt32();
            return a;
        }

        private static void WriteFloatArray(BinaryWriter w, float[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        private static float[] ReadFloatArray(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            var a = new float[n];
            for (int i = 0; i < n; i++) a[i] = r.ReadSingle();
            return a;
        }

        private static void WriteByteArray(BinaryWriter w, byte[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            w.Write(a);
        }

        private static byte[] ReadByteArray(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            return r.ReadBytes(n);
        }

        private static void WriteVec3Array(BinaryWriter w, Vec3[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) WriteVec3(w, a[i]);
        }

        private static Vec3[] ReadVec3Array(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            var a = new Vec3[n];
            for (int i = 0; i < n; i++) a[i] = ReadVec3(r);
            return a;
        }

        private static void WriteVec2Array(BinaryWriter w, Vec2[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) WriteVec2(w, a[i]);
        }

        private static Vec2[] ReadVec2Array(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            var a = new Vec2[n];
            for (int i = 0; i < n; i++) a[i] = ReadVec2(r);
            return a;
        }

        private static void WriteFlags(BinaryWriter w, ParticleFlags[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) w.Write((byte)a[i]);
        }

        private static ParticleFlags[] ReadFlags(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            var a = new ParticleFlags[n];
            for (int i = 0; i < n; i++) a[i] = (ParticleFlags)r.ReadByte();
            return a;
        }

        // ------------------------------------------------------------------ constraints

        private static void WriteDistance(BinaryWriter w, DistanceConstraintData[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++)
            {
                w.Write(a[i].A); w.Write(a[i].B); w.Write(a[i].RestLength); w.Write(a[i].Compliance); w.Write((byte)a[i].Type);
            }
        }

        private static DistanceConstraintData[] ReadDistance(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return Array.Empty<DistanceConstraintData>();
            var a = new DistanceConstraintData[n];
            for (int i = 0; i < n; i++)
            {
                a[i].A = r.ReadInt32(); a[i].B = r.ReadInt32(); a[i].RestLength = r.ReadSingle(); a[i].Compliance = r.ReadSingle(); a[i].Type = (DistanceConstraintType)r.ReadByte();
            }
            return a;
        }

        private static void WriteBending(BinaryWriter w, BendingConstraintData[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++)
            {
                w.Write(a[i].A); w.Write(a[i].B); w.Write(a[i].C); w.Write(a[i].D); w.Write(a[i].RestAngle); w.Write(a[i].Compliance);
            }
        }

        private static BendingConstraintData[] ReadBending(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return Array.Empty<BendingConstraintData>();
            var a = new BendingConstraintData[n];
            for (int i = 0; i < n; i++)
            {
                a[i].A = r.ReadInt32(); a[i].B = r.ReadInt32(); a[i].C = r.ReadInt32(); a[i].D = r.ReadInt32(); a[i].RestAngle = r.ReadSingle(); a[i].Compliance = r.ReadSingle();
            }
            return a;
        }

        private static void WriteVolume(BinaryWriter w, VolumeConstraintData[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++)
            {
                w.Write(a[i].A); w.Write(a[i].B); w.Write(a[i].C); w.Write(a[i].D); w.Write(a[i].RestVolume); w.Write(a[i].Compliance);
            }
        }

        private static VolumeConstraintData[] ReadVolume(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return Array.Empty<VolumeConstraintData>();
            var a = new VolumeConstraintData[n];
            for (int i = 0; i < n; i++)
            {
                a[i].A = r.ReadInt32(); a[i].B = r.ReadInt32(); a[i].C = r.ReadInt32(); a[i].D = r.ReadInt32(); a[i].RestVolume = r.ReadSingle(); a[i].Compliance = r.ReadSingle();
            }
            return a;
        }

        private static void WriteClusters(BinaryWriter w, ShapeMatchClusterData[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) { w.Write(a[i].Start); w.Write(a[i].Count); w.Write(a[i].Stiffness); }
        }

        private static ShapeMatchClusterData[] ReadClusters(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return Array.Empty<ShapeMatchClusterData>();
            var a = new ShapeMatchClusterData[n];
            for (int i = 0; i < n; i++) { a[i].Start = r.ReadInt32(); a[i].Count = r.ReadInt32(); a[i].Stiffness = r.ReadSingle(); }
            return a;
        }

        private static void WriteGlobalVolume(BinaryWriter w, GlobalVolumeConstraintData g)
        {
            w.Write(g.RestVolume); w.Write(g.Compliance); w.Write(g.Pressure); w.Write(g.Enabled);
        }

        private static GlobalVolumeConstraintData ReadGlobalVolume(BinaryReader r)
        {
            return new GlobalVolumeConstraintData { RestVolume = r.ReadSingle(), Compliance = r.ReadSingle(), Pressure = r.ReadSingle(), Enabled = r.ReadBoolean() };
        }

        // ------------------------------------------------------------------ mesh and binding

        private static void WriteMesh(BinaryWriter w, MeshData m)
        {
            if (m == null) { w.Write(false); return; }
            w.Write(true);
            WriteString(w, m.Name);
            WriteVec3Array(w, m.Positions);
            WriteVec3Array(w, m.Normals);
            WriteVec2Array(w, m.UVs);
            WriteIntArray(w, m.Triangles);
            if (m.SubMeshes == null) w.Write(-1);
            else
            {
                w.Write(m.SubMeshes.Length);
                for (int i = 0; i < m.SubMeshes.Length; i++) { w.Write(m.SubMeshes[i].IndexStart); w.Write(m.SubMeshes[i].IndexCount); w.Write(m.SubMeshes[i].MaterialIndex); }
            }
            WriteIntArray(w, m.TriangleSubMeshIds);
        }

        private static MeshData ReadMesh(BinaryReader r)
        {
            if (!r.ReadBoolean()) return null;
            var m = new MeshData();
            m.Name = ReadString(r);
            m.Positions = ReadVec3Array(r) ?? Array.Empty<Vec3>();
            m.Normals = ReadVec3Array(r);
            m.UVs = ReadVec2Array(r);
            m.Triangles = ReadIntArray(r) ?? Array.Empty<int>();
            int n = r.ReadInt32();
            if (n < 0) m.SubMeshes = null;
            else
            {
                m.SubMeshes = new SubMeshRange[n];
                for (int i = 0; i < n; i++) m.SubMeshes[i] = new SubMeshRange(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            }
            m.TriangleSubMeshIds = ReadIntArray(r);
            return m;
        }

        private static void WriteBinding(BinaryWriter w, RenderBindingData b)
        {
            if (b == null) { w.Write(false); return; }
            w.Write(true);
            var e = b.Entries;
            if (e == null) w.Write(-1);
            else
            {
                w.Write(e.Length);
                for (int i = 0; i < e.Length; i++)
                {
                    w.Write((byte)e[i].Kind); w.Write(e[i].Element); w.Write(e[i].Element2); w.Write(e[i].Element3);
                    WriteVec3(w, e[i].Weights); w.Write(e[i].W4); w.Write(e[i].Offset);
                }
            }
            WriteIntArray(w, b.BindingTets);
        }

        private static RenderBindingData ReadBinding(BinaryReader r)
        {
            if (!r.ReadBoolean()) return null;
            var b = new RenderBindingData();
            int n = r.ReadInt32();
            if (n < 0) b.Entries = Array.Empty<RenderBindingEntry>();
            else
            {
                var e = new RenderBindingEntry[n];
                for (int i = 0; i < n; i++)
                {
                    e[i].Kind = (BindingKind)r.ReadByte(); e[i].Element = r.ReadInt32(); e[i].Element2 = r.ReadInt32(); e[i].Element3 = r.ReadInt32();
                    e[i].Weights = ReadVec3(r); e[i].W4 = r.ReadSingle(); e[i].Offset = r.ReadSingle();
                }
                b.Entries = e;
            }
            b.BindingTets = ReadIntArray(r) ?? Array.Empty<int>();
            return b;
        }

        // ------------------------------------------------------------------ report and settings

        private static void WriteReport(BinaryWriter w, BuildReport rep)
        {
            if (rep == null) { w.Write(false); return; }
            w.Write(true);
            WriteString(w, rep.Summary());
            w.Write(rep.Success);
            w.Write((int)rep.Classification);
            w.Write((int)rep.ChosenMode);
            w.Write(rep.SourceVertices); w.Write(rep.SourceTriangles); w.Write(rep.SourceSubMeshes);
            WriteBounds(w, rep.SourceBounds);
            w.Write(rep.WeldedVertices); w.Write(rep.RemovedDegenerateTriangles); w.Write(rep.FlippedTriangles); w.Write(rep.DroppedComponents); w.Write(rep.ClosedHoles);
            w.Write(rep.ComponentCount); w.Write(rep.BoundaryEdges); w.Write(rep.NonManifoldEdges); w.Write(rep.BoundaryLoops);
            w.Write(rep.IsClosed); w.Write(rep.IsManifold);
            w.Write(rep.EstimatedThickness); w.Write(rep.SurfaceArea); w.Write(rep.EnclosedVolume);
            w.Write(rep.SimulationTriangles); w.Write(rep.SurfaceParticles); w.Write(rep.InteriorParticles); w.Write(rep.TotalParticles);
            w.Write(rep.DistanceConstraints); w.Write(rep.BendingConstraints); w.Write(rep.VolumeConstraints); w.Write(rep.ShapeClusters);
            w.Write(rep.CollisionProxyTriangles);
            w.Write(rep.RenderVertices); w.Write(rep.BoundRenderVertices);
            w.Write(rep.ParticleSpacing);
            w.Write(rep.ScaleApplied);
            w.Write(rep.TotalMilliseconds);
            var msgs = rep.Messages;
            if (msgs == null) w.Write(-1);
            else
            {
                w.Write(msgs.Count);
                for (int i = 0; i < msgs.Count; i++) { w.Write((int)msgs[i].Level); WriteString(w, msgs[i].Stage); WriteString(w, msgs[i].Text); }
            }
        }

        private static BuildReport ReadReport(BinaryReader r)
        {
            if (!r.ReadBoolean()) return null;
            var rep = new BuildReport();
            ReadString(r); // summary text: regenerated from the counters and messages by BuildReport.Summary()
            rep.Success = r.ReadBoolean();
            rep.Classification = (GeometryClass)r.ReadInt32();
            rep.ChosenMode = (SimulationMode)r.ReadInt32();
            rep.SourceVertices = r.ReadInt32(); rep.SourceTriangles = r.ReadInt32(); rep.SourceSubMeshes = r.ReadInt32();
            rep.SourceBounds = ReadBounds(r);
            rep.WeldedVertices = r.ReadInt32(); rep.RemovedDegenerateTriangles = r.ReadInt32(); rep.FlippedTriangles = r.ReadInt32(); rep.DroppedComponents = r.ReadInt32(); rep.ClosedHoles = r.ReadInt32();
            rep.ComponentCount = r.ReadInt32(); rep.BoundaryEdges = r.ReadInt32(); rep.NonManifoldEdges = r.ReadInt32(); rep.BoundaryLoops = r.ReadInt32();
            rep.IsClosed = r.ReadBoolean(); rep.IsManifold = r.ReadBoolean();
            rep.EstimatedThickness = r.ReadSingle(); rep.SurfaceArea = r.ReadSingle(); rep.EnclosedVolume = r.ReadSingle();
            rep.SimulationTriangles = r.ReadInt32(); rep.SurfaceParticles = r.ReadInt32(); rep.InteriorParticles = r.ReadInt32(); rep.TotalParticles = r.ReadInt32();
            rep.DistanceConstraints = r.ReadInt32(); rep.BendingConstraints = r.ReadInt32(); rep.VolumeConstraints = r.ReadInt32(); rep.ShapeClusters = r.ReadInt32();
            rep.CollisionProxyTriangles = r.ReadInt32();
            rep.RenderVertices = r.ReadInt32(); rep.BoundRenderVertices = r.ReadInt32();
            rep.ParticleSpacing = r.ReadSingle();
            rep.ScaleApplied = r.ReadSingle();
            rep.TotalMilliseconds = r.ReadDouble();
            int n = r.ReadInt32();
            rep.Messages = new List<BuildMessage>(Math.Max(0, n));
            for (int i = 0; i < n; i++) rep.Messages.Add(new BuildMessage { Level = (MessageLevel)r.ReadInt32(), Stage = ReadString(r), Text = ReadString(r) });
            return rep;
        }

        private static void WriteSettings(BinaryWriter w, BuildSettings s)
        {
            if (s == null) { w.Write(false); return; }
            w.Write(true);
            w.Write((int)s.Mode); w.Write((int)s.Resolution); w.Write((int)s.Quality);
            w.Write(s.WeldToleranceRelative); w.Write(s.RemoveDegenerateTriangles); w.Write(s.MinTriangleQuality); w.Write(s.FixWinding); w.Write(s.RecalculateNormals);
            w.Write(s.DropTinyComponentsFraction); w.Write(s.CloseHolesUpToVertices); w.Write(s.NormalizeLargestDimensionTo);
            w.Write(s.TargetSurfaceTriangles); w.Write(s.MaxParticles); w.Write(s.VoxelResolution); w.Write(s.CollisionProxyTriangles);
            w.Write((int)s.Bending); w.Write(s.LatticeShearConstraints); w.Write(s.GenerateVolumeConstraints); w.Write(s.GlobalVolumeConstraintForClosedSurfaces); w.Write(s.ShapeMatchingClusterSize);
            w.Write(s.ThinShellThicknessRatio); w.Write(s.OpenBoundaryFraction);
            if (s.SubMeshRoles == null) w.Write(-1);
            else
            {
                w.Write(s.SubMeshRoles.Length);
                for (int i = 0; i < s.SubMeshRoles.Length; i++) w.Write((int)s.SubMeshRoles[i]);
            }
            w.Write(s.BuildDebugData); w.Write(s.BindRenderMesh); w.Write(s.InteriorSpacingMultiplier);
        }

        private static BuildSettings ReadSettings(BinaryReader r)
        {
            if (!r.ReadBoolean()) return null;
            var s = new BuildSettings();
            s.Mode = (SimulationMode)r.ReadInt32(); s.Resolution = (ResolutionPreset)r.ReadInt32(); s.Quality = (QualityPreset)r.ReadInt32();
            s.WeldToleranceRelative = r.ReadSingle(); s.RemoveDegenerateTriangles = r.ReadBoolean(); s.MinTriangleQuality = r.ReadSingle(); s.FixWinding = r.ReadBoolean(); s.RecalculateNormals = r.ReadBoolean();
            s.DropTinyComponentsFraction = r.ReadSingle(); s.CloseHolesUpToVertices = r.ReadInt32(); s.NormalizeLargestDimensionTo = r.ReadSingle();
            s.TargetSurfaceTriangles = r.ReadInt32(); s.MaxParticles = r.ReadInt32(); s.VoxelResolution = r.ReadInt32(); s.CollisionProxyTriangles = r.ReadInt32();
            s.Bending = (BendingMode)r.ReadInt32(); s.LatticeShearConstraints = r.ReadBoolean(); s.GenerateVolumeConstraints = r.ReadBoolean(); s.GlobalVolumeConstraintForClosedSurfaces = r.ReadBoolean(); s.ShapeMatchingClusterSize = r.ReadInt32();
            s.ThinShellThicknessRatio = r.ReadSingle(); s.OpenBoundaryFraction = r.ReadSingle();
            int n = r.ReadInt32();
            if (n < 0) s.SubMeshRoles = null;
            else
            {
                s.SubMeshRoles = new SubMeshRole[n];
                for (int i = 0; i < n; i++) s.SubMeshRoles[i] = (SubMeshRole)r.ReadInt32();
            }
            s.BuildDebugData = r.ReadBoolean(); s.BindRenderMesh = r.ReadBoolean(); s.InteriorSpacingMultiplier = r.ReadSingle();
            return s;
        }

        // ------------------------------------------------------------------ misc

        private static int EstimateSize(SoftBodyAssetData a)
        {
            long n = 256;
            n += (long)a.RestPositions.Length * 12 + a.InverseMass.Length * 4 + a.Flags.Length;
            n += (long)a.SurfaceTriangles.Length * 4 + a.SurfaceTriangleSubMesh.Length * 4 + a.CollisionProxyTriangles.Length * 4;
            n += (long)a.DistanceConstraints.Length * 17 + a.BendingConstraints.Length * 24 + a.VolumeConstraints.Length * 24;
            n += (long)a.ShapeMatchIndices.Length * 4 + a.ShapeMatchClusters.Length * 12 + a.VoxelOccupancy.Length;
            if (a.RenderMesh != null) n += (long)a.RenderMesh.VertexCount * 32 + a.RenderMesh.Triangles.Length * 8;
            if (a.Binding != null) n += (long)a.Binding.Entries.Length * 33 + a.Binding.BindingTets.Length * 4;
            return (int)Math.Min(n, int.MaxValue / 2);
        }
    }
}
