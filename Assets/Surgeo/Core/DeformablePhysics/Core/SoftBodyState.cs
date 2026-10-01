using System;
using System.Collections.Generic;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Mutable runtime state of one soft body: particle arrays, constraint lists and the simulation surface
    /// topology. The solver integrates it, cutting edits it, grabbing adds attachments to it, the Unity layer
    /// mirrors it into native buffers when <see cref="TopologyVersion"/> changes.
    ///
    /// Particle arrays are over allocated; only [0, ParticleCount) is valid. Adding particles never moves
    /// existing ones, so indices stay stable. Removing particles is not supported (dead particles get
    /// infinite mass and no constraints, which costs nothing measurable).
    /// </summary>
    public sealed class SoftBodyState
    {
        public SoftBodyAssetData Asset { get; private set; }
        public MaterialPresetData Material;
        /// <summary>
        /// Optional per layer materials for a body made of tissue layers (skin, fat, fascia, muscle): distance and volume
        /// constraints take the material LayerMaterials[constraint.Layer]. Null (every ordinary body) uses Material for all.
        /// </summary>
        public MaterialPresetData[] LayerMaterials;

        /// <summary>The material of a constraint layer (Material when there are no layer materials or the index is out of range).</summary>
        public MaterialPresetData MaterialForLayer(int layer)
        {
            if (LayerMaterials == null || layer < 0 || layer >= LayerMaterials.Length || LayerMaterials[layer] == null) return Material;
            return LayerMaterials[layer];
        }

        // ---------------- particles
        public Vec3[] Positions;
        public Vec3[] PrevPositions;
        public Vec3[] Velocities;
        public Vec3[] RestPositions;
        public float[] InvMass;
        public ParticleFlags[] Flags;
        public int ParticleCount;
        /// <summary>Increments whenever particles are added (buffers may need to grow).</summary>
        public int ParticleVersion;
        public float ParticleRadius;
        public float ParticleSpacing;

        // ---------------- constraints
        public DynamicArray<DistanceConstraintData> Distance;
        public DynamicArray<BendingConstraintData> Bending;
        public DynamicArray<VolumeConstraintData> Volume;
        public DynamicArray<AttachmentConstraintData> Attachments;
        public DynamicArray<int> ShapeMatchIndices;
        public DynamicArray<ShapeMatchClusterData> ShapeClusters;
        public GlobalVolumeConstraintData GlobalVolume;

        // ---------------- surface topology (over particle indices)
        public TopologyMesh Surface;
        /// <summary>Submesh id per surface triangle slot (grows with the topology). -1 for dead slots is not enforced.</summary>
        public DynamicArray<int> SurfaceTriangleSubMesh;
        /// <summary>Increments on every topology change (cut, tear). The Unity layer rebuilds meshes and native buffers when it changes.</summary>
        public int TopologyVersion;
        /// <summary>Increments whenever a constraint list changed without a topology change (tear, attachment add/remove).</summary>
        public int ConstraintVersion;

        // ---------------- runtime bookkeeping
        public Bounds3 Bounds;
        public int StepCount;
        /// <summary>Per particle scratch: last contact normal (zero when none). Filled by the collision solver.</summary>
        public Vec3[] ContactNormals;
        public List<ContactRecord> Contacts = new List<ContactRecord>(64);
        /// <summary>Constraints broken by tearing this step (indices into Distance before removal). Filled by the solver.</summary>
        public List<int> TornThisStep = new List<int>();

        private SoftBodyState() { }

        public static SoftBodyState FromAsset(SoftBodyAssetData asset, MaterialPresetData material)
        {
            if (asset == null || !asset.IsValid) throw new ArgumentException("SoftBodyAssetData is empty or invalid.");
            material ??= MaterialPresetData.ByName(asset.MaterialPresetName);
            int n = asset.ParticleCount;
            int cap = Math.Max(16, n + n / 4 + 64);
            var s = new SoftBodyState
            {
                Asset = asset,
                Material = material,
                Positions = new Vec3[cap],
                PrevPositions = new Vec3[cap],
                Velocities = new Vec3[cap],
                RestPositions = new Vec3[cap],
                InvMass = new float[cap],
                Flags = new ParticleFlags[cap],
                ContactNormals = new Vec3[cap],
                ParticleCount = n,
                ParticleRadius = asset.ParticleRadius,
                ParticleSpacing = asset.ParticleSpacing
            };
            Array.Copy(asset.RestPositions, s.Positions, n);
            Array.Copy(asset.RestPositions, s.PrevPositions, n);
            Array.Copy(asset.RestPositions, s.RestPositions, n);
            Array.Copy(asset.InverseMass, s.InvMass, n);
            if (asset.Flags != null && asset.Flags.Length == n) Array.Copy(asset.Flags, s.Flags, n);

            s.Distance = new DynamicArray<DistanceConstraintData>(asset.DistanceConstraints);
            s.Bending = new DynamicArray<BendingConstraintData>(asset.BendingConstraints);
            s.Volume = new DynamicArray<VolumeConstraintData>(asset.VolumeConstraints);
            s.Attachments = new DynamicArray<AttachmentConstraintData>(32);
            s.ShapeMatchIndices = new DynamicArray<int>(asset.ShapeMatchIndices);
            s.ShapeClusters = new DynamicArray<ShapeMatchClusterData>(asset.ShapeMatchClusters);
            s.GlobalVolume = asset.GlobalVolume;
            s.ApplyMaterialCompliance();

            s.Surface = TopologyMesh.Build(n, asset.SurfaceTriangles);
            s.SurfaceTriangleSubMesh = new DynamicArray<int>(Math.Max(16, asset.SurfaceTriangleCount + 64));
            for (int t = 0; t < asset.SurfaceTriangleCount; t++)
                s.SurfaceTriangleSubMesh.Add(asset.SurfaceTriangleSubMesh != null && t < asset.SurfaceTriangleSubMesh.Length ? asset.SurfaceTriangleSubMesh[t] : 0);
            s.Bounds = Bounds3.FromPoints(s.Positions, n);
            return s;
        }

        /// <summary>
        /// Writes physically based compliance values into every constraint (call after changing the material).
        ///
        /// Each constraint gets the compliance of the material piece it stands for, from the material's Young's
        /// modulus E, Poisson ratio, thickness and the constraint's own rest length or rest volume. That makes a preset
        /// behave the same at any mesh resolution or object size, and makes presets actually differ: a 5 kPa liver
        /// is much softer than a 0.5 MPa skin. XPBD compliance is the inverse of the stiffness of C, so each formula
        /// follows the unit of its constraint function:
        ///   distance, solid (lattice edge, surface to interior link, surface edge of a volume body): k = E L
        ///   distance, membrane (surface edge of a surface body, thickness t):                        k = (sqrt 3 / 2) E t
        ///   shear diagonal (solid):                                                                  k = G L
        ///   distance bend and dihedral bend: hinge stiffness 3 D with D = E t^3 / (12 (1 - nu^2)); the distance form
        ///     divides by L^2
        ///   tetrahedron (C = 6 dV):  compliance = 36 V0 / K
        ///   global volume (C = dV):  compliance = V0 / K
        ///   shape matching cluster (volume bodies): each member is a spring to its goal with k = 24 G L / N (cluster
        ///     size L, N members), the stiffness at which the cluster's energy for a small shear equals that of a block of
        ///     shear modulus G. The clusters come on top of the links, so a volume body is stiffer than its links alone
        ///     (roughly up to twice in shear). They reach across several particles in one pass, which holds stiff
        ///     materials in shape at Quest substep counts where a chain of links alone sags. Splitting the stiffness
        ///     between links and clusters instead (links softened by the cluster share) was tried and made the softest
        ///     presets (brain) pop and tear at rest in drop tests.
        /// Material.Compliance multiplies all of them. A material with ShapeMatchingStiffness at or above 0 uses that
        /// fixed fraction per substep for its clusters instead.
        /// </summary>
        public void ApplyMaterialCompliance()
        {
            for (int i = 0; i < Distance.Count; i++)
            {
                ref var c = ref Distance.Items[i];
                c.Compliance = ComplianceForDistance(c.Type, c.RestLength, MaterialForLayer(c.Layer));
            }
            float dihedral = ComplianceForDihedral();
            for (int i = 0; i < Bending.Count; i++) Bending.Items[i].Compliance = dihedral;
            for (int i = 0; i < Volume.Count; i++)
            {
                ref var t = ref Volume.Items[i];
                t.Compliance = ComplianceForTet(t.RestVolume, MaterialForLayer(t.Layer));
            }
            GlobalVolume.Compliance = ComplianceForGlobalVolume(GlobalVolume.RestVolume);
            for (int i = 0; i < ShapeClusters.Count; i++) SetClusterStiffness(ref ShapeClusters.Items[i]);
            ConstraintVersion++;
        }

        /// <summary>Multiplier on the shape matching cluster stiffness 24 G L / N (see ApplyMaterialCompliance).</summary>
        public const float ShapeMatchingScale = 1f;

        /// <summary>True when the clusters take their stiffness from the material modulus (ShapeMatchingStiffness below 0).</summary>
        public bool UsesPhysicalClusters => Material.ShapeMatchingStiffness < 0f && ShapeClusters != null && ShapeClusters.Count > 0;

        /// <summary>Writes Stiffness and MassCompliance of one cluster from the material (see ApplyMaterialCompliance).</summary>
        public void SetClusterStiffness(ref ShapeMatchClusterData cluster)
        {
            if (Material.ShapeMatchingStiffness >= 0f)
            {
                cluster.Stiffness = Material.ShapeMatchingStiffness;
                cluster.MassCompliance = 0f;
                return;
            }
            float massCompliance = MassComplianceForCluster(cluster.Start, cluster.Count);
            cluster.Stiffness = massCompliance > 0f ? 1f : 0f;
            cluster.MassCompliance = massCompliance;
        }

        /// <summary>
        /// Compliance of a member's goal spring times the cluster's mean particle mass (s^2): m / k with
        /// k = ShapeMatchingScale * 24 G L / N and L = 2 * rms distance of the rest positions from their centre (the edge
        /// of a cube with the same spread). 0 for a degenerate cluster.
        /// </summary>
        public float MassComplianceForCluster(int start, int count)
        {
            var idx = ShapeMatchIndices;
            double mass = 0; Vec3 c = Vec3.Zero; int members = 0;
            for (int i = start; i < start + count && i < idx.Count; i++)
            {
                int p = idx.Items[i];
                if (p < 0 || p >= ParticleCount || InvMass[p] <= 0f) continue;
                float m = 1f / InvMass[p];
                mass += m; c += RestPositions[p] * m; members++;
            }
            if (members < 2 || mass <= 0) return 0f;
            c /= (float)mass;
            double spread = 0;
            for (int i = start; i < start + count && i < idx.Count; i++)
            {
                int p = idx.Items[i];
                if (p < 0 || p >= ParticleCount || InvMass[p] <= 0f) continue;
                spread += (RestPositions[p] - c).LengthSq / InvMass[p];
            }
            float l = 2f * (float)Math.Sqrt(spread / mass);
            if (!(l > 1e-6f)) return 0f;
            float k = ShapeMatchingScale * 24f * Material.ShearModulus * l / members;
            float meanMass = (float)(mass / members);
            return ComplianceScale * meanMass / k;
        }

        /// <summary>True when the body has an interior (voxel lattice particles or tetrahedra).</summary>
        public bool IsVolumeBody => Asset != null && (Asset.InteriorParticleCount > 0 || Asset.VolumeConstraints.Length > 0);

        private float ComplianceScale => MathF.Max(1e-6f, Material.Compliance);

        /// <summary>Physically based compliance (m/N) of a distance constraint of this type and rest length.</summary>
        public float ComplianceForDistance(DistanceConstraintType type, float restLength) => ComplianceForDistance(type, restLength, Material);

        /// <summary>Same with an explicit material (a tissue layer); the body's Compliance multiplier still applies.</summary>
        public float ComplianceForDistance(DistanceConstraintType type, float restLength, MaterialPresetData material)
        {
            material ??= Material;
            float e = material.EffectiveYoungsModulus;
            float l = MathF.Max(restLength, 1e-5f);
            float scale = ComplianceScale;
            switch (type)
            {
                case DistanceConstraintType.Shear:
                    return scale / (material.ShearModulus * l);
                case DistanceConstraintType.Bend:
                    return scale * l * l / (3f * material.BendingRigidity);
                case DistanceConstraintType.Structural:
                    if (!IsVolumeBody) return scale / (0.866f * e * MathF.Max(material.Thickness, 1e-5f));
                    return scale / (e * l);
                default:
                    return scale / (e * l);
            }
        }

        /// <summary>Compliance of a dihedral bending constraint (1 / (N m)).</summary>
        public float ComplianceForDihedral() => ComplianceScale / (3f * Material.BendingRigidity);

        /// <summary>Compliance of a tetrahedral volume constraint whose C is 6 times the volume change.</summary>
        public float ComplianceForTet(float restVolume) => ComplianceForTet(restVolume, Material);

        /// <summary>Same with an explicit material (a tissue layer).</summary>
        public float ComplianceForTet(float restVolume, MaterialPresetData material) => ComplianceScale * 36f * MathF.Abs(restVolume) / (material ?? Material).BulkModulus;

        /// <summary>Compliance of the closed surface pressure constraint whose C is the volume change.</summary>
        public float ComplianceForGlobalVolume(float restVolume) => ComplianceScale * MathF.Max(MathF.Abs(restVolume), 1e-9f) / Material.BulkModulus;

        /// <summary>Puts every particle back at its rest position with zero velocity.</summary>
        public void ResetToRest()
        {
            for (int i = 0; i < ParticleCount; i++)
            {
                Positions[i] = RestPositions[i];
                PrevPositions[i] = RestPositions[i];
                Velocities[i] = Vec3.Zero;
            }
            Attachments.Clear();
            StepCount = 0;
        }

        /// <summary>Adds a particle (used by cutting to insert or duplicate vertices). Returns its index.</summary>
        public int AddParticle(Vec3 position, Vec3 prevPosition, Vec3 velocity, Vec3 rest, float invMass, ParticleFlags flags)
        {
            if (ParticleCount == Positions.Length) Grow(Positions.Length * 2);
            int i = ParticleCount++;
            Positions[i] = position;
            PrevPositions[i] = prevPosition;
            Velocities[i] = velocity;
            RestPositions[i] = rest;
            InvMass[i] = invMass;
            Flags[i] = flags;
            ContactNormals[i] = Vec3.Zero;
            while (Surface.VertexCount < ParticleCount) Surface.AddVertex();
            ParticleVersion++;
            return i;
        }

        /// <summary>Duplicates particle src (same state, same mass). Marks it CutGenerated.</summary>
        public int DuplicateParticle(int src)
        {
            return AddParticle(Positions[src], PrevPositions[src], Velocities[src], RestPositions[src], InvMass[src], Flags[src] | ParticleFlags.CutGenerated);
        }

        private void Grow(int cap)
        {
            Array.Resize(ref Positions, cap);
            Array.Resize(ref PrevPositions, cap);
            Array.Resize(ref Velocities, cap);
            Array.Resize(ref RestPositions, cap);
            Array.Resize(ref InvMass, cap);
            Array.Resize(ref Flags, cap);
            Array.Resize(ref ContactNormals, cap);
        }

        public int ParticleCapacity => Positions.Length;

        /// <summary>Independent storage for a cutting worker. Asset geometry is immutable and shared.</summary>
        public SoftBodyState ForkForCutting()
        {
            var s=(SoftBodyState)MemberwiseClone();
            s.Positions=(Vec3[])Positions.Clone(); s.PrevPositions=(Vec3[])PrevPositions.Clone();
            s.Velocities=(Vec3[])Velocities.Clone(); s.RestPositions=(Vec3[])RestPositions.Clone();
            s.InvMass=(float[])InvMass.Clone(); s.Flags=(ParticleFlags[])Flags.Clone(); s.ContactNormals=(Vec3[])ContactNormals.Clone();
            s.Material=Material.Clone();
            if(LayerMaterials!=null) { s.LayerMaterials=new MaterialPresetData[LayerMaterials.Length]; for(int i=0;i<LayerMaterials.Length;i++) s.LayerMaterials[i]=LayerMaterials[i]?.Clone(); }
            DynamicArray<T> Copy<T>(DynamicArray<T> source) { var a=new DynamicArray<T>(source.Items); a.Count=source.Count; a.Version=source.Version; return a; }
            s.Distance=Copy(Distance); s.Volume=Copy(Volume); s.Bending=Copy(Bending); s.Attachments=Copy(Attachments);
            s.ShapeMatchIndices=Copy(ShapeMatchIndices); s.ShapeClusters=Copy(ShapeClusters); s.SurfaceTriangleSubMesh=Copy(SurfaceTriangleSubMesh);
            s.Surface=TopologyMesh.Build(ParticleCount,Surface.ToTriangleArray(out _));
            s.Contacts=new List<ContactRecord>(); s.TornThisStep=new List<int>();
            return s;
        }

        /// <summary>Called only while the worker is idle and topology agrees with committed state.</summary>
        public void CaptureCutPose(SoftBodyState source)
        {
            if(ParticleCount!=source.ParticleCount) throw new InvalidOperationException("Cut worker particle revision mismatch");
            Array.Copy(source.Positions,Positions,ParticleCount); Array.Copy(source.PrevPositions,PrevPositions,ParticleCount);
            Array.Copy(source.Velocities,Velocities,ParticleCount); Array.Copy(source.Flags,Flags,ParticleCount);
            Array.Copy(source.InvMass,InvMass,ParticleCount);
            Material=source.Material.Clone();
            if(source.LayerMaterials!=null) for(int i=0;i<source.LayerMaterials.Length;i++) LayerMaterials[i]=source.LayerMaterials[i]?.Clone();
        }

        /// <summary>Removes every constraint of any kind that touches particle p. Returns count removed.</summary>
        public int RemoveConstraintsTouching(int p)
        {
            int n = 0;
            n += Distance.RemoveAll(c => c.Touches(p));
            n += Bending.RemoveAll(c => c.Touches(p));
            n += Volume.RemoveAll(c => c.Touches(p));
            if (n > 0) ConstraintVersion++;
            return n;
        }

        /// <summary>Removes distance constraints between a and b (any type). Returns count removed.</summary>
        public int RemoveDistanceConstraintsBetween(int a, int b)
        {
            int n = Distance.RemoveAll(c => (c.A == a && c.B == b) || (c.A == b && c.B == a));
            if (n > 0) ConstraintVersion++;
            return n;
        }

        public int FindDistanceConstraint(int a, int b)
        {
            for (int i = 0; i < Distance.Count; i++)
            {
                ref var c = ref Distance.Items[i];
                if ((c.A == a && c.B == b) || (c.A == b && c.B == a)) return i;
            }
            return -1;
        }

        public void AddDistanceConstraint(int a, int b, DistanceConstraintType type, float restLength = -1f)
        {
            if (a == b) return;
            float rest = restLength >= 0f ? restLength : Vec3.Distance(RestPositions[a], RestPositions[b]);
            float compliance = ComplianceForDistance(type, rest);
            Distance.Add(new DistanceConstraintData(a, b, rest, compliance, type));
            ConstraintVersion++;
        }

        /// <summary>Adds a grab/pin attachment. Returns its index (unstable after removals; use Owner to release).</summary>
        public int AddAttachment(int particle, Vec3 target, float compliance, float weight, int owner, float breakForce = 0f)
        {
            ConstraintVersion++;
            return Attachments.Add(new AttachmentConstraintData(particle, target, compliance, weight, owner, breakForce));
        }

        public int RemoveAttachmentsOfOwner(int owner)
        {
            int n = Attachments.RemoveAll(a => a.Owner == owner);
            if (n > 0) ConstraintVersion++;
            return n;
        }

        /// <summary>Updates the targets of all attachments of an owner by a rigid transform delta (hand moved).</summary>
        public void MoveAttachments(int owner, Func<Vec3, Vec3> mapTarget)
        {
            for (int i = 0; i < Attachments.Count; i++)
            {
                ref var a = ref Attachments.Items[i];
                if (a.Owner == owner) a.Target = mapTarget(a.Target);
            }
        }

        public void MarkTopologyChanged()
        {
            TopologyVersion++;
            ConstraintVersion++;
        }

        /// <summary>Current surface triangles as a compact index array (alive triangles only) with slot map.</summary>
        public int[] GetSurfaceTriangles(out int[] slotToCompact) => Surface.ToTriangleArray(out slotToCompact);

        public void UpdateBounds()
        {
            Bounds = Bounds3.FromPoints(Positions, ParticleCount);
        }

        public float ComputeSurfaceVolume()
        {
            double sum = 0.0;
            int slots = Surface.TriangleSlotCount;
            for (int t = 0; t < slots; t++)
            {
                if (!Surface.IsAlive(t)) continue;
                Surface.GetTriangle(t, out int a, out int b, out int c);
                sum += MathUtil.TetVolume(Vec3.Zero, Positions[a], Positions[b], Positions[c]);
            }
            return (float)sum;
        }

        /// <summary>Kinetic energy, useful for settle tests.</summary>
        public float KineticEnergy()
        {
            double e = 0.0;
            for (int i = 0; i < ParticleCount; i++)
            {
                if (InvMass[i] <= 0f) continue;
                e += 0.5 / InvMass[i] * Velocities[i].LengthSq;
            }
            return (float)e;
        }

        public float MaxSpeed()
        {
            float m = 0f;
            for (int i = 0; i < ParticleCount; i++) m = MathF.Max(m, Velocities[i].LengthSq);
            return MathF.Sqrt(m);
        }
    }
}
