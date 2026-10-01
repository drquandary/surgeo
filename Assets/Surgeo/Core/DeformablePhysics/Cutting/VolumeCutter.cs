using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Interior part of a cut on a volume body: removes the Lattice, Shear and SurfaceToInterior distance constraints and
    /// the tetrahedra whose edges cross the swept blade quad, so the two sides of a surface incision are no longer held
    /// together through the interior. A segment "crosses" when it intersects one of the two quad triangles, or when it
    /// crosses the quad plane within <see cref="BandInSpacings"/> particle spacings of the quad (lattice edges that
    /// skirt the quad's rim would otherwise survive). Call it after <see cref="SurfaceCutter.Cut"/> with the same sweep.
    ///
    /// This is the first version of volumetric cutting (surface split plus interior constraint break). The interior
    /// particles themselves are not duplicated, so a blade passing through a solid leaves a scar that closes again under
    /// the tets on either side. Advanced version, TODO in this order:
    ///   1. classify every interior particle within the band by the side of the quad plane (sign against PlaneNormal) and
    ///      duplicate those whose lattice neighbours straddle the plane (one copy per side, half mass each),
    ///   2. re point the lattice, shear and link constraints that stay on one side to that side's copy (the same
    ///      Decide rule as CutConstraintOps, with the geometric side as the only classification),
    ///   3. re point tets the same way and split tets the quad passes through into the two half tets bounded by the
    ///      quad (marching tetrahedra on the plane, new interior particles on the cut edges),
    ///   4. add surface triangles over the exposed cross section (the cut faces of the split tets, re using the surface
    ///      path particles from SurfaceCutter as their rim) so the wound has an inner surface for rendering and collision,
    ///   5. rebind interior render vertices (Tetrahedron bindings) through RenderBindingData.BindingTets after the split.
    /// </summary>
    public static class VolumeCutter
    {
        public const float BandInSpacings = 1.5f;

        /// <summary>Removes interior constraints crossing the sweep. Returns the number removed (distance constraints plus tets) and bumps ConstraintVersion.</summary>
        public static int CutInteriorConstraints(SoftBodyState state, in BladeSweep sweep, CutSettings settings)
        {
            if (state == null || sweep.IsDegenerate) return 0;
            if (settings != null && !settings.Enabled) return 0;
            float band = BandInSpacings * state.ParticleSpacing;
            Vec3[] pos = state.Positions;
            int removed = 0;
            var dist = state.Distance;
            for (int i = dist.Count - 1; i >= 0; i--)
            {
                ref var c = ref dist.Items[i];
                if (c.Type != DistanceConstraintType.Lattice && c.Type != DistanceConstraintType.Shear && c.Type != DistanceConstraintType.SurfaceToInterior) continue;
                if (!SegmentCrossesSweep(pos[c.A], pos[c.B], in sweep, band, out _)) continue;
                dist.RemoveAtSwapBack(i);
                removed++;
            }
            var vol = state.Volume;
            for (int i = vol.Count - 1; i >= 0; i--)
            {
                ref var c = ref vol.Items[i];
                if (!TetCrossesSweep(pos[c.A], pos[c.B], pos[c.C], pos[c.D], in sweep, band)) continue;
                vol.RemoveAtSwapBack(i);
                removed++;
            }
            // Shape matching clusters that span the cut would pull the two sides back together: split them per side.
            if (state.ShapeClusters.Count > 0)
            {
                sweep.Quad(out Vec3 qa, out _, out _, out _);
                Vec3 n = sweep.PlaneNormal;
                if (n.LengthSq > 0.5f)
                {
                    var sw = sweep;
                    float bandCopy = band;
                    removed += ShapeMatchClusterGenerator.SplitAcrossCut(state,
                        p => Vec3.Dot(p - qa, n),
                        (a, b) => SegmentCrossesSweep(a, b, in sw, bandCopy * 4f, out _));
                }
            }
            if (removed > 0) state.ConstraintVersion++;
            return removed;
        }

        /// <summary>True when any of the six tet edges crosses the sweep.</summary>
        public static bool TetCrossesSweep(Vec3 a, Vec3 b, Vec3 c, Vec3 d, in BladeSweep sweep, float band)
        {
            return SegmentCrossesSweep(a, b, in sweep, band, out _) || SegmentCrossesSweep(a, c, in sweep, band, out _) || SegmentCrossesSweep(a, d, in sweep, band, out _)
                || SegmentCrossesSweep(b, c, in sweep, band, out _) || SegmentCrossesSweep(b, d, in sweep, band, out _) || SegmentCrossesSweep(c, d, in sweep, band, out _);
        }

        /// <summary>
        /// Segment (a, b) against the swept quad: an exact hit on either quad triangle, or a crossing of the quad plane whose
        /// point lies within band of the quad. point receives the crossing point.
        /// </summary>
        public static bool SegmentCrossesSweep(Vec3 a, Vec3 b, in BladeSweep sweep, float band, out Vec3 point)
        {
            sweep.Quad(out Vec3 qa, out Vec3 qb, out Vec3 qc, out Vec3 qd);
            if (MathUtil.SegmentTriangle(a, b, qa, qb, qc, out _, out point)) return true;
            if (MathUtil.SegmentTriangle(a, b, qa, qc, qd, out _, out point)) return true;
            if (band <= 0f) return false;
            Vec3 n = sweep.PlaneNormal;
            if (n.LengthSq < 0.5f) return false;
            float da = Vec3.Dot(a - qa, n), db = Vec3.Dot(b - qa, n);
            if ((da > 0f && db > 0f) || (da < 0f && db < 0f)) return false;
            float denom = da - db;
            float t = MathF.Abs(denom) > MathUtil.SmallEpsilon ? da / denom : 0.5f;
            point = a + (b - a) * MathUtil.Saturate(t);
            Vec3 c0 = MathUtil.ClosestPointOnTriangle(point, qa, qb, qc, out _);
            if (Vec3.DistanceSq(c0, point) <= band * band) return true;
            Vec3 c1 = MathUtil.ClosestPointOnTriangle(point, qa, qc, qd, out _);
            return Vec3.DistanceSq(c1, point) <= band * band;
        }
    }
}
