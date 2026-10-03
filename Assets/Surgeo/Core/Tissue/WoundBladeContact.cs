using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// The pose and size of a retractor blade in a body's simulation space: a flat plate with a bevelled lower edge.
    /// Along runs across the blade's width (along the incision), Up from the lower edge to the top, Out through the
    /// blade towards the wound edge it holds (the face that touches it).
    /// </summary>
    public struct BladeShape
    {
        /// <summary>Centre of the plate.</summary>
        public Vec3 Centre;
        public Vec3 Along, Up, Out;
        public float HalfWidth, HalfHeight, HalfThickness;
        /// <summary>How far in front of the face the tissue is held (the contact offset; particles are the drawn surface).</summary>
        public float Gap;
        /// <summary>
        /// Height of the bevel at the lower edge: the face that touches the tissue runs from the back of the plate at the
        /// lower edge to the front of the plate (plus Gap) this far up, so the edge pushed into a closed cut parts it.
        /// </summary>
        public float Bevel;
        /// <summary>
        /// How far behind the plate (on the side away from the wound edge it holds) tissue of its own side is still
        /// pushed out in front of it: the blade goes into a closed cut on the line between the two faces.
        /// </summary>
        public float Inside;
        /// <summary>
        /// How far past each end of the plate (beyond Gap) the tissue of its own side is still kept in front of the face's
        /// plane. Tissue just past the end of a blade goes with the edge the blade holds; without this a corner of the
        /// plate can show through the tissue that wraps around its end while the blade moves (0: nothing past the ends).
        /// </summary>
        public float EndReach;

        /// <summary>Where the face that touches the tissue lies (across the plate, from its centre, towards Out) at height h above the lower edge.</summary>
        public float FaceAt(float h)
        {
            float s = Bevel > 0f ? Math.Min(1f, Math.Max(0f, h / Bevel)) : 1f;
            return -HalfThickness + (2f * HalfThickness + Gap) * s;
        }

        /// <summary>
        /// The contact plane for a particle of the blade's own side at p: false when the particle is outside the space
        /// the blade can touch (beyond its ends by more than Gap plus EndReach, above its top by more than Gap, under its
        /// lower edge, or further than Inside behind it). Otherwise the plane the particle must stay in front of: through
        /// the face in front of it (normal Out; past an end, the face's plane carried on) or, where the particle is
        /// inside the plate (or within Gap of an end) and nearer to one of its ends, through that end (normal along the
        /// blade). pushing is true when the particle is behind the plane now.
        /// </summary>
        public bool Plane(Vec3 p, out Vec3 point, out Vec3 normal, out bool pushing)
        {
            point = normal = Vec3.Zero;
            pushing = false;
            Vec3 d = p - Centre;
            float a = Vec3.Dot(d, Along), h = Vec3.Dot(d, Up) + HalfHeight, t = Vec3.Dot(d, Out);
            float absA = Math.Abs(a);
            if (!(h >= 0f) || h > 2f * HalfHeight + Gap || absA > HalfWidth + Gap + Math.Max(0f, EndReach) || t < -HalfThickness - Inside) return false;
            float face = FaceAt(h);
            if (absA > HalfWidth + Gap)
            {
                // Past an end (within EndReach): in front of the face's plane.
                normal = Out;
                point = Centre + Out * face;
                pushing = t < face;
                return true;
            }
            if (t < face && (absA > HalfWidth || HalfWidth + Gap - absA < face - t))
            {
                // Out through the nearer end of the plate.
                float sign = a >= 0f ? 1f : -1f;
                normal = Along * sign;
                point = Centre + Along * (sign * (HalfWidth + Gap));
                pushing = true;
                return true;
            }
            normal = Out;
            point = Centre + Out * face;
            pushing = t < face;
            return true;
        }
    }

    /// <summary>
    /// A retractor blade in an incision of a layered tissue that moves the wound edge by contact only: every particle of
    /// the edge's side of the incision near the blade carries a one sided plane contact
    /// (AttachmentConstraintData.Normal) that <see cref="Update"/> sets from the blade's pose every physics step, so the
    /// particles in front of the blade's face cannot go through it, and nothing else. The blade pushes, it never pulls
    /// or holds: the tissue behind the face follows only through the tissue itself, and a wound edge the blade moves
    /// away from comes back by its own elasticity. The side of a particle comes from the incision (the two faces of a
    /// fresh cut lie on top of each other): a blade on the line between them parts them, each blade pushing its own
    /// side's face. Particles the other side's collection also has (the uncut tissue under the incision, shared by both
    /// sides) are left out.
    /// </summary>
    public sealed class WoundBladeContact
    {
        public readonly int Owner;
        public BladeShape Shape;
        /// <summary>Particles with a contact on them.</summary>
        public int Count => _particles.Count;
        /// <summary>At the last Update: particles the blade can touch (a live plane), behind their plane (pushed), and further than Inside behind the blade (not touched; inside the blade or behind it).</summary>
        public int Live { get; private set; }
        public int Pushed { get; private set; }
        public int Behind { get; private set; }
        /// <summary>At the last Update: mean distance (sim units) of the live face contacts' particles in front of the face (negative: behind it).</summary>
        public float MeanClearance { get; private set; }

        private readonly List<int> _particles = new List<int>(512);
        private readonly HashSet<int> _set = new HashSet<int>();

        public WoundBladeContact(int owner) { Owner = owner; }

        public IReadOnlyList<int> Particles => _particles;

        /// <summary>
        /// The particles of one side of an incision within radius (rest distance, sim units) of a centre: every level of
        /// the side's columns (CollectSideColumns), pinned ones left out. Particles in exclude are left out too.
        /// </summary>
        public static void SideParticles(LayeredTissueModel model, IncisionRecord rec, int side, Vec3 centre, float radius, ICollection<int> exclude, List<int> result)
        {
            result.Clear();
            if (model == null || rec == null) return;
            var cols = new List<int>(256);
            model.CollectSideColumns(rec, side, centre, radius, cols);
            var seen = new HashSet<int>();
            foreach (int col in cols)
                for (int l = 0; l < model.LevelCount; l++)
                {
                    int p = model.Node(col, l);
                    if (model.NodePinned(p) || (exclude != null && exclude.Contains(p)) || !seen.Add(p)) continue;
                    result.Add(p);
                }
        }

        /// <summary>
        /// The particles of the cut face of one side of an incision within radius (rest distance, sim units) of a centre:
        /// the side's path columns at the open points, every level the cut separated there (the wound wall).
        /// </summary>
        public static void FaceParticles(LayeredTissueModel model, IncisionRecord rec, int side, Vec3 centre, float radius, List<int> result)
        {
            result.Clear();
            if (model == null || rec == null) return;
            var seen = new HashSet<int>();
            float r2 = radius * radius;
            List<int> own = side == 0 ? rec.SideA : rec.SideB;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                int col = own[i];
                if (Vec3.DistanceSq(model.State.RestPositions[model.Node(col, 0)], centre) > r2) continue;
                int levels = Math.Min(model.LevelCount, Math.Max(1, model.ColumnCutLevels(col)));
                for (int l = 0; l < levels; l++)
                {
                    int p = model.Node(col, l);
                    if (!model.NodePinned(p) && seen.Add(p)) result.Add(p);
                }
            }
        }

        /// <summary>
        /// Puts contacts on the particles of one side of the incision near the centre (see <see cref="SideParticles"/>),
        /// leaving out those the other side has too; removes this owner's earlier contacts first. Call again after the
        /// incision changed (a deeper cut separates more particles).
        /// </summary>
        public void Engage(LayeredTissueModel model, SoftBodyState state, IncisionRecord rec, int side, Vec3 centre, float radius)
        {
            var other = new List<int>(512);
            SideParticles(model, rec, 1 - side, centre, radius, null, other);
            var mine = new List<int>(512);
            SideParticles(model, rec, side, centre, radius, new HashSet<int>(other), mine);
            Engage(state, mine);
        }

        /// <summary>Puts contacts on the given particles (removing this owner's earlier ones).</summary>
        public void Engage(SoftBodyState state, IReadOnlyList<int> particles)
        {
            Release(state);
            Vec3 n = Shape.Out.LengthSq > 0.5f ? Shape.Out : new Vec3(1f, 0f, 0f);
            foreach (int p in particles)
            {
                if (p < 0 || p >= state.ParticleCount || !_set.Add(p)) continue;
                _particles.Add(p);
                int i = state.AddAttachment(p, state.Positions[p], 0f, 0f, Owner);
                state.Attachments.Items[i].Normal = n;
                state.Attachments.Items[i].Mode = AttachmentMode.PlaneContact;
            }
            Update(state);
        }

        /// <summary>Sets every contact's plane from the blade's Shape and the particles' positions now (once per physics step).</summary>
        public void Update(SoftBodyState state)
        {
            int live = 0, pushed = 0, behind = 0;
            double clearance = 0;
            int faces = 0;
            var items = state.Attachments.Items;
            int n = state.Attachments.Count;
            for (int i = 0; i < n; i++)
            {
                ref AttachmentConstraintData a = ref items[i];
                if (a.Owner != Owner || a.Mode != AttachmentMode.PlaneContact) continue;
                if (a.Particle < 0 || a.Particle >= state.ParticleCount) { a.Weight = 0f; continue; }
                Vec3 p = state.Positions[a.Particle];
                if (Shape.Plane(p, out Vec3 point, out Vec3 normal, out bool push))
                {
                    a.Normal = normal;
                    a.Weight = 1f;
                    a.Target = point;
                    live++;
                    if (push) pushed++;
                    if (Vec3.Dot(normal, Shape.Out) > 0.5f) { clearance += Vec3.Dot(p - point, normal); faces++; }
                }
                else
                {
                    a.Weight = 0f;
                    // Behind the blade by more than Inside, but within its reach otherwise: tissue of its own side on the
                    // wrong side of the plate (counted for the log).
                    Vec3 d = p - Shape.Centre;
                    float h = Vec3.Dot(d, Shape.Up) + Shape.HalfHeight;
                    if (h >= 0f && h <= 2f * Shape.HalfHeight && Math.Abs(Vec3.Dot(d, Shape.Along)) <= Shape.HalfWidth && Vec3.Dot(d, Shape.Out) < -Shape.HalfThickness - Shape.Inside
                        && Vec3.Dot(d, Shape.Out) > -Shape.HalfThickness - Shape.Inside - 2f * Shape.HalfThickness) behind++;
                }
            }
            Live = live;
            Pushed = pushed;
            Behind = behind;
            MeanClearance = faces > 0 ? (float)(clearance / faces) : 0f;
        }

        /// <summary>Removes the contacts.</summary>
        public void Release(SoftBodyState state)
        {
            if (state != null && (_particles.Count > 0 || _set.Count > 0)) state.RemoveAttachmentsOfOwner(Owner);
            _particles.Clear();
            _set.Clear();
            Live = Pushed = Behind = 0;
            MeanClearance = 0f;
        }

        /// <summary>
        /// For the log: of this blade's particles whose plane is a face (not an end), the mean position across the plate
        /// (sim units, from the blade centre towards Out) of those within the blade's width and height, and how many.
        /// </summary>
        public float FaceSide(SoftBodyState state, out int count)
        {
            count = 0;
            double sum = 0;
            foreach (int p in _particles)
            {
                if (p >= state.ParticleCount) continue;
                Vec3 d = state.Positions[p] - Shape.Centre;
                float h = Vec3.Dot(d, Shape.Up) + Shape.HalfHeight;
                if (h < 0f || h > 2f * Shape.HalfHeight || Math.Abs(Vec3.Dot(d, Shape.Along)) > Shape.HalfWidth) continue;
                float t = Vec3.Dot(d, Shape.Out);
                if (t < -Shape.HalfThickness - Shape.Inside || t > Shape.HalfThickness + Shape.Gap + 0.003f) continue;
                sum += t;
                count++;
            }
            return count > 0 ? (float)(sum / count) : float.NaN;
        }
    }
}
