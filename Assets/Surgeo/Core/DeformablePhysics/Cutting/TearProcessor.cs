using System;
using System.Collections.Generic;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Turns torn structural constraints (the solver appends their indices to SoftBodyState.TornThisStep and removes
    /// them; the Unity layer hands the (a, b) particle pairs here) into topology: every torn pair that is still an
    /// interior manifold edge of the surface is opened.
    ///   * When an endpoint is a boundary vertex (rim, or the tip of an earlier tear or cut) its open fan is split at the
    ///     torn edge: the triangles from the first triangle of the edge around to the boundary keep the vertex, the rest
    ///     move to a duplicate. Both endpoints are split when both are boundary vertices, which separates the pieces.
    ///   * When neither endpoint is a boundary vertex the fan cannot be split by one edge, so the second triangle of the
    ///     edge is peeled off the endpoint with the larger valence onto a duplicate. The edge becomes two boundary
    ///     edges and the next tear along the row finds an open fan.
    /// Constraints follow the same side rules as cutting (CutConstraintOps); the torn edge itself gets one structural
    /// constraint per surviving copy so the rims of the tear stay intact. One edge at a time, correctness over speed.
    /// </summary>
    public static class TearProcessor
    {
        [ThreadStatic] private static LocalTopologyEditor _editor;
        [ThreadStatic] private static CutConstraintOps _ops;
        [ThreadStatic] private static SoftBodyState _state;
        [ThreadStatic] private static Func<int, int> _duplicate;
        [ThreadStatic] private static List<int> _slots;
        [ThreadStatic] private static List<int> _copiesA;
        [ThreadStatic] private static List<int> _copiesB;

        /// <summary>tornConstraintEdges holds particle pairs (a0, b0, a1, b1, ...). Returns the number of edges opened.</summary>
        public static int ProcessTears(SoftBodyState state, IList<int> tornConstraintEdges, CutResult result)
        {
            if (state == null || tornConstraintEdges == null) return 0;
            result?.Clear();
            if (_editor == null || !ReferenceEquals(_editor.Mesh, state.Surface)) _editor = new LocalTopologyEditor(state.Surface, state.SurfaceTriangleSubMesh);
            _editor.SlotAttributes = state.SurfaceTriangleSubMesh;
            _ops ??= new CutConstraintOps();
            _slots ??= new List<int>(4);
            _copiesA ??= new List<int>(4);
            _copiesB ??= new List<int>(4);
            _state = state;
            _duplicate ??= Duplicate;
            int opened = 0;
            int before = state.ParticleCount;
            for (int k = 0; k + 1 < tornConstraintEdges.Count; k += 2)
            {
                if (TearEdge(state, tornConstraintEdges[k], tornConstraintEdges[k + 1], result)) opened++;
            }
            if (opened > 0)
            {
                if (result != null)
                {
                    result.DidCut = true;
                    for (int p = before; p < state.ParticleCount; p++) result.NewParticles.Add(p);
                }
                state.MarkTopologyChanged();
            }
            else if (result != null) result.Reason = "no torn pair is an interior manifold edge";
            return opened;
        }

        private static int Duplicate(int src) => _state.DuplicateParticle(src);

        public static bool TearEdge(SoftBodyState state, int a, int b, CutResult result)
        {
            var topo = state.Surface;
            if (a < 0 || b < 0 || a == b || a >= state.ParticleCount || b >= state.ParticleCount) return false;
            if (topo.EdgeTriangleCount(a, b) != 2) return false;
            _editor.Clear();
            _ops.Begin(state, _editor);
            _copiesA.Clear();
            _copiesB.Clear();
            int removed = state.RemoveDistanceConstraintsBetween(a, b);
            int added = 0;
            bool aOpen = topo.IsBoundaryVertex(a), bOpen = topo.IsBoundaryVertex(b);
            if (!aOpen && !bOpen)
            {
                // Closed fans on both ends: peel the second triangle off the higher valence endpoint.
                int v = topo.VertexValence(a) > topo.VertexValence(b) ? a : b;
                topo.GetEdgeTriangles(a, b, _slots);
                int peel = _slots[1];
                Vec3 side = (_editor.Centroid(peel, PositionOf) - state.Positions[v]).Normalized;
                int dup = _editor.PeelTriangle(v, peel, _duplicate);
                if (dup < 0) return false;
                (v == a ? _copiesA : _copiesB).Add(dup);
                Register(state, v, dup, side);
            }
            else
            {
                if (aOpen) SplitOpen(state, a, b, _copiesA);
                if (bOpen) SplitOpen(state, b, a, _copiesB);
            }
            _ops.RedirectConstraints(new CutSettings { Bending = state.Bending.Count > 0 ? BendingMode.Dihedral : BendingMode.Distance }, ref removed, ref added);
            // The torn edge survives as boundary edges; each copy keeps a stretch constraint so the rim does not fray.
            added += EnsureStructural(state, a, b);
            state.Flags[a] |= ParticleFlags.Boundary | ParticleFlags.CutGenerated;
            state.Flags[b] |= ParticleFlags.Boundary | ParticleFlags.CutGenerated;
            if (result != null)
            {
                result.RemovedConstraints += removed;
                result.AddedConstraints += added;
                result.CutPolyline.Add(state.Positions[a]);
                result.CutPolyline.Add(state.Positions[b]);
            }
            return true;
        }

        private static Vec3 PositionOf(int p) => _state.Positions[p];

        private static void SplitOpen(SoftBodyState state, int v, int other, List<int> copies)
        {
            int dup = _editor.SplitOpenFanAtEdge(v, other, _duplicate);
            if (dup < 0) return;
            copies.Add(dup);
            Vec3 c = Vec3.Zero;
            var side1 = _editor.LastSide1Triangles;
            for (int k = 0; k < side1.Count; k++) c += _editor.Centroid(side1[k], PositionOf);
            Vec3 side = (c / Math.Max(1, side1.Count) - state.Positions[v]).Normalized;
            Register(state, v, dup, side);
        }

        private static void Register(SoftBodyState state, int v, int dup, Vec3 side)
        {
            state.Flags[dup] |= ParticleFlags.Boundary | ParticleFlags.CutGenerated;
            state.Flags[v] |= ParticleFlags.Boundary | ParticleFlags.CutGenerated;
            if (state.InvMass[v] > 0f) { state.InvMass[v] *= 2f; state.InvMass[dup] = state.InvMass[v]; }
            _ops.RegisterSplit(v, dup, side);
        }

        /// <summary>One structural constraint on every surviving copy of edge (a, b) among the originals and their duplicates.</summary>
        private static int EnsureStructural(SoftBodyState state, int a, int b)
        {
            int added = 0;
            var topo = state.Surface;
            float rest = Vec3.Distance(state.RestPositions[a], state.RestPositions[b]);
            _copiesA.Add(a);
            _copiesB.Add(b);
            for (int i = 0; i < _copiesA.Count; i++)
                for (int j = 0; j < _copiesB.Count; j++)
                {
                    int p = _copiesA[i], q = _copiesB[j];
                    if (!topo.HasEdge(p, q) || state.FindDistanceConstraint(p, q) >= 0) continue;
                    state.AddDistanceConstraint(p, q, DistanceConstraintType.Structural, rest);
                    added++;
                }
            return added;
        }
    }
}
