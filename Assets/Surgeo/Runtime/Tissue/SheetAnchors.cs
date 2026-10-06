using System.Collections.Generic;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Holds a soft sheet (a mesentery-like fold) where it is fixed and where it meets another body: the particles near
    /// the Pinned points stay where they are (the root), the particles near the Linked points follow the nearest
    /// particle of Follow (the organ in the fold's free edge) at their rest offset from it, every physics step before
    /// the soft bodies step. Points are in the Space transform's local space (the patient root). When the sheet is cut
    /// (its topology changes) the anchors are found again from the rest positions.
    /// </summary>
    [AddComponentMenu("Surgeo/Tissue/Sheet Anchors")]
    [DefaultExecutionOrder(-50)]
    public sealed class SheetAnchors : MonoBehaviour
    {
        public SoftBodyObject Sheet;
        public SoftBodyObject Follow;
        public Transform Space;
        public Vector3[] Pinned = new Vector3[0];
        public Vector3[] Linked = new Vector3[0];
        [Tooltip("Particles within this distance (m, rest) of a point are anchored.")]
        public float Radius = 0.0025f;
        public float Compliance = 1e-6f;

        public int PinnedCount { get; private set; }
        public int LinkedCount { get; private set; }

        struct Link { public int Sheet, Follow; public Vector3 Offset; }

        readonly List<Link> _links = new List<Link>();
        readonly List<int> _scratch = new List<int>(64);
        int _ownerPin, _ownerLink;
        int _topology = int.MinValue;
        SoftBodyState _state;

        void Awake()
        {
            _ownerPin = GrabOwnerIds.Next();
            _ownerLink = GrabOwnerIds.Next();
        }

        Vector3 W(Vector3 local) => Space != null ? Space.TransformPoint(local) : local;

        void FixedUpdate()
        {
            if (Sheet == null || Sheet.State == null) return;
            if (!ReferenceEquals(_state, Sheet.State) || Sheet.State.TopologyVersion != _topology) Setup();
            if (Follow == null || Follow.State == null || _links.Count == 0) return;
            // The linked particles' targets: where their partner is now, at the rest offset.
            SoftBodyState s = Sheet.State;
            Matrix4x4 toSim = Sheet.WorldToSim;
            var items = s.Attachments.Items;
            int k = 0;
            for (int i = 0; i < s.Attachments.Count && k <= _links.Count; i++)
            {
                if (items[i].Owner != _ownerLink) continue;
                // Attachments of the owner were added in link order.
                if (k >= _links.Count) break;
                Link l = _links[k++];
                if (l.Follow >= Follow.State.ParticleCount) continue;
                Vector3 target = Follow.GetParticleWorldPosition(l.Follow) + l.Offset;
                items[i].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(target));
            }
        }

        /// <summary>Finds the anchored particles again (after a cut) and makes their attachments.</summary>
        public void Setup()
        {
            SoftBodyState s = Sheet.State;
            _state = s;
            _topology = s.TopologyVersion;
            Sheet.RemoveAttachments(_ownerPin);
            Sheet.RemoveAttachments(_ownerLink);
            _links.Clear();
            Matrix4x4 sheetToWorld = Sheet.SimToWorld;
            var taken = new HashSet<int>();
            PinnedCount = 0;
            foreach (Vector3 local in Pinned)
            {
                Vector3 w = W(local);
                foreach (int p in RestNear(Sheet, w, Radius))
                {
                    if (!taken.Add(p)) continue;
                    Sheet.AddAttachment(p, sheetToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[p])), Compliance, 1f, _ownerPin, 0f);
                    PinnedCount++;
                }
            }
            LinkedCount = 0;
            if (Follow != null && Follow.State != null)
            {
                Matrix4x4 followToWorld = Follow.SimToWorld;
                SoftBodyState f = Follow.State;
                foreach (Vector3 local in Linked)
                {
                    Vector3 w = W(local);
                    foreach (int p in RestNear(Sheet, w, Radius))
                    {
                        if (!taken.Add(p)) continue;
                        Vector3 rest = sheetToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[p]));
                        int best = -1;
                        float bd = float.MaxValue;
                        for (int j = 0; j < f.ParticleCount; j++)
                        {
                            float d = (followToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(f.RestPositions[j])) - rest).sqrMagnitude;
                            if (d < bd) { bd = d; best = j; }
                        }
                        if (best < 0) continue;
                        Vector3 partnerRest = followToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(f.RestPositions[best]));
                        _links.Add(new Link { Sheet = p, Follow = best, Offset = rest - partnerRest });
                        Sheet.AddAttachment(p, Follow.GetParticleWorldPosition(best) + (rest - partnerRest), Compliance, 1f, _ownerLink, 0f);
                        LinkedCount++;
                    }
                }
            }
        }

        /// <summary>Particles whose rest position (world) lies within radius of the point.</summary>
        List<int> RestNear(SoftBodyObject body, Vector3 world, float radius)
        {
            _scratch.Clear();
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            float r2 = radius * radius;
            for (int i = 0; i < s.ParticleCount; i++)
                if ((m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i])) - world).sqrMagnitude <= r2) _scratch.Add(i);
            return new List<int>(_scratch);
        }
    }
}
