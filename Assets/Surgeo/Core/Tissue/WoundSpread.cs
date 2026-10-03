using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// How far a retractor blade's push on one wound edge reaches into the tissue behind it, driven by where the blade
    /// is. The XPBD tissue cannot carry a push from the wound wall into the tissue behind it fast enough: with contact
    /// alone (WoundBladeContact) the tissue next to the blade is crushed flat against the steel (Docs/FullBodySurgery.md,
    /// "Retraction by the blades"). So the tissue of the edge's side near the blade (LayeredTissueModel.WoundSpreadField: a lens
    /// along the incision, an even compression across it) is held by attachments whose targets follow the blade: each
    /// particle moves by its share of how far the blade's face has gone beyond where the wound wall was when the blade
    /// took it (<see cref="FaceStart"/>). Nothing moves before the blade's face reaches the wall, and no further than the
    /// face has gone; when the blade goes back towards the line, the tissue comes back with it. Particles lower than
    /// the blade's lower edge (by more than OpenLead) are not moved yet, fading out over OpenRamp: the cut opens where
    /// the blade has gone into it, as a blade pushed into a closed cut opens it.
    /// Distances are in the body's simulation space.
    /// </summary>
    public sealed class WoundSpread
    {
        public readonly int Owner;
        /// <summary>Unit direction across the incision towards this edge's side (the way the blade pushes).</summary>
        public Vec3 Out;
        /// <summary>A point on the incision line (the centre the field was taken around).</summary>
        public Vec3 Line;
        /// <summary>How far (across, from the line towards Out) the wound wall in front of the blade was when it was taken.</summary>
        public float FaceStart { get; private set; }
        /// <summary>The share of the blade's push each particle takes, and where it was when taken.</summary>
        public readonly List<(int particle, Vec3 start, float scale)> Held = new List<(int, Vec3, float)>();
        public int Count => Held.Count;
        /// <summary>Particles under the blade's lower edge within this distance still open fully.</summary>
        public float OpenLead = 0.003f;
        /// <summary>Over this distance further down the opening fades to nothing.</summary>
        public float OpenRamp = 0.003f;
        /// <summary>At the last <see cref="Drive"/>: how far the blade's face was beyond FaceStart.</summary>
        public float Push { get; private set; }

        private readonly Dictionary<int, int> _index = new Dictionary<int, int>();
        private readonly List<(int particle, float scale)> _field = new List<(int, float)>(1024);

        public WoundSpread(int owner) { Owner = owner; }

        /// <summary>
        /// Takes the tissue of one side of an incision near a centre (LayeredTissueModel.WoundSpreadField with along,
        /// halfWidth and radius), leaving out the particles skip says (another spread holds them), and holds every
        /// particle where it is now (attachment, compliance 0). FaceStart is the mean position across the incision of
        /// the side's wound wall particles in the field within halfWidth of the centre along the incision.
        /// Removes this owner's earlier hold first.
        /// </summary>
        public void Take(LayeredTissueModel model, SoftBodyState state, IncisionRecord rec, int side, Vec3 centre, Vec3 along, Vec3 outward, float halfWidth, float radius, Func<int, bool> skip)
        {
            Release(state);
            if (model == null || state == null || rec == null) return;
            Out = outward.Normalized;
            Line = centre;
            along = along.Normalized;
            model.WoundSpreadField(rec, side, centre, along, halfWidth, radius, _field, skip);
            foreach (var (p, scale) in _field)
            {
                if (_index.ContainsKey(p)) continue;
                _index[p] = Held.Count;
                Held.Add((p, state.Positions[p], scale));
                state.AddAttachment(p, state.Positions[p], 0f, 1f, Owner);
            }
            // The wound wall in front of the blade: the side's path columns' particles in the field.
            var face = new List<int>(128);
            WoundBladeContact.FaceParticles(model, rec, side, centre, radius, face);
            double sum = 0;
            int n = 0;
            foreach (int p in face)
            {
                if (!_index.ContainsKey(p)) continue;
                Vec3 d = state.Positions[p] - centre;
                if (Math.Abs(Vec3.Dot(d, along)) > halfWidth) continue;
                sum += Vec3.Dot(d, Out);
                n++;
            }
            FaceStart = n > 0 ? (float)(sum / n) : 0f;
            Push = 0f;
        }

        /// <summary>True when this spread holds the particle.</summary>
        public bool Holds(int particle) => _index.ContainsKey(particle);

        /// <summary>
        /// Moves the held tissue for a blade whose face is at faceAcross (across the incision from Line towards Out) and
        /// whose lower edge passes through tip with the blade's up direction up: every particle's target is its start
        /// plus Out times its share of max(0, faceAcross - FaceStart), times the opening factor of its height above the
        /// lower edge. Call every physics step before the solver.
        /// </summary>
        public void Drive(SoftBodyState state, float faceAcross, Vec3 tip, Vec3 up)
        {
            if (state == null || Held.Count == 0) return;
            float push = Math.Max(0f, faceAcross - FaceStart);
            Push = push;
            var items = state.Attachments.Items;
            int count = state.Attachments.Count;
            for (int i = 0; i < count; i++)
            {
                ref AttachmentConstraintData a = ref items[i];
                if (a.Owner != Owner || !_index.TryGetValue(a.Particle, out int k)) continue;
                var (p, start, scale) = Held[k];
                float below = Vec3.Dot(tip - state.Positions[p], up);
                float open = below <= OpenLead ? 1f : Math.Max(0f, 1f - (below - OpenLead) / Math.Max(1e-6f, OpenRamp));
                a.Target = start + Out * (push * scale * open);
            }
        }

        /// <summary>Lets go (removes the attachments).</summary>
        public void Release(SoftBodyState state)
        {
            if (state != null && Held.Count > 0) state.RemoveAttachmentsOfOwner(Owner);
            Held.Clear();
            _index.Clear();
            Push = 0f;
        }
    }
}
