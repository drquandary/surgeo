using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Draws the body's internals according to <see cref="SoftBodyObject.DebugOptions"/>: with Gizmos in the editor
    /// (OnDrawGizmos, Scene view) and through the shared <see cref="RuntimeLineDrawer"/> in play mode when
    /// DrawInPlayer is on (Game view and device builds). Everything is drawn in world space from the live state; the
    /// drawing code is written once against <see cref="ILineSink"/>.
    /// </summary>
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Soft Body Debug Drawer")]
    public sealed class SoftBodyDebugDrawer : MonoBehaviour
    {
        private SoftBodyObject _body;
        private readonly List<int> _hashCells = new List<int>(256);
        private readonly List<int> _scratch = new List<int>(64);

        private struct GizmoSink : ILineSink
        {
            public void Line(Vector3 a, Vector3 b, Color color)
            {
                Gizmos.color = color;
                Gizmos.DrawLine(a, b);
            }
        }

        private SoftBodyObject Body
        {
            get
            {
                if (_body == null) _body = GetComponent<SoftBodyObject>();
                return _body;
            }
        }

        private void OnDrawGizmos()
        {
            SoftBodyObject body = Body;
            if (body == null || body.DebugOptions == null || !body.DebugOptions.AnyEnabled || body.State == null) return;
            Draw(body, new GizmoSink());
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                SoftBodyObject body = Body;
                if (body == null || body.DebugOptions == null || !body.DebugOptions.DrawInPlayer || !body.DebugOptions.AnyEnabled || body.State == null) return;
                RuntimeLineDrawer drawer = RuntimeLineDrawer.Shared;
                if (drawer != null) Draw(body, drawer);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script SoftBodyDebugDrawer LateUpdate", fcStart); }
        }

        // ------------------------------------------------------------------ drawing

        public void Draw(SoftBodyObject body, ILineSink sink)
        {
            SoftBodyDebugOptions o = body.DebugOptions;
            SoftBodyState state = body.State;
            Matrix4x4 m = body.SimToWorld;
            float scale = body.SimToWorldScale;
            float marker = state.ParticleSpacing * o.ParticleMarkerScale * scale;

            if (o.Particles) DrawParticles(state, m, marker, sink);
            if (o.Constraints) DrawConstraints(state, m, sink);
            if (o.VolumeCells) DrawTets(state, m, sink);
            if (o.CollisionProxy) DrawProxy(body, state, m, sink);
            if (o.SpatialHash) DrawHash(body, state, m, sink);
            if (o.CutIntersections) DrawPolyline(body.LastCutResult, m, SoftBodyDebugOptions.CutColor, marker, sink);
            if (o.BoundaryEdges) DrawBoundaries(body.LastCutResult, state, m, sink);
            if (o.BrokenConstraints) DrawBroken(body, state, m, marker, sink);
            if (o.Binding) DrawBinding(body, state, m, o.BindingSampleEvery, sink);
            if (o.Contacts) DrawContacts(state, m, o.ContactNormalLength, marker, sink);
            if (o.Attachments) DrawAttachments(state, m, marker, sink);
            if (o.Bounds) DrawBounds(body.WorldBounds, SoftBodyDebugOptions.BoundsColor, sink);
        }

        private static Vector3 W(Matrix4x4 m, Vec3 p) => m.MultiplyPoint3x4(new Vector3(p.x, p.y, p.z));

        private static void Cross(ILineSink sink, Vector3 p, float r, Color c)
        {
            sink.Line(p - Vector3.right * r, p + Vector3.right * r, c);
            sink.Line(p - Vector3.up * r, p + Vector3.up * r, c);
            sink.Line(p - Vector3.forward * r, p + Vector3.forward * r, c);
        }

        private static Color FlagColor(ParticleFlags f)
        {
            if ((f & ParticleFlags.Pinned) != 0) return SoftBodyDebugOptions.PinnedColor;
            if ((f & ParticleFlags.CutGenerated) != 0) return SoftBodyDebugOptions.CutGeneratedColor;
            if ((f & ParticleFlags.Boundary) != 0) return SoftBodyDebugOptions.BoundaryColor;
            if ((f & ParticleFlags.Interior) != 0) return SoftBodyDebugOptions.InteriorColor;
            return SoftBodyDebugOptions.SurfaceColor;
        }

        private static void DrawParticles(SoftBodyState state, Matrix4x4 m, float marker, ILineSink sink)
        {
            for (int i = 0; i < state.ParticleCount; i++) Cross(sink, W(m, state.Positions[i]), marker, FlagColor(state.Flags[i]));
        }

        private static void DrawConstraints(SoftBodyState state, Matrix4x4 m, ILineSink sink)
        {
            var dist = state.Distance;
            for (int i = 0; i < dist.Count; i++)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                Color color;
                switch (c.Type)
                {
                    case DistanceConstraintType.Shear: color = SoftBodyDebugOptions.ShearColor; break;
                    case DistanceConstraintType.Bend: color = SoftBodyDebugOptions.BendColor; break;
                    case DistanceConstraintType.Lattice: color = SoftBodyDebugOptions.LatticeColor; break;
                    case DistanceConstraintType.SurfaceToInterior: color = SoftBodyDebugOptions.LinkColor; break;
                    default: color = SoftBodyDebugOptions.StructuralColor; break;
                }
                sink.Line(W(m, state.Positions[c.A]), W(m, state.Positions[c.B]), color);
            }
        }

        private static void DrawTets(SoftBodyState state, Matrix4x4 m, ILineSink sink)
        {
            var vol = state.Volume;
            Color c = SoftBodyDebugOptions.TetColor;
            for (int i = 0; i < vol.Count; i++)
            {
                ref VolumeConstraintData t = ref vol.Items[i];
                Vector3 a = W(m, state.Positions[t.A]), b = W(m, state.Positions[t.B]), cc = W(m, state.Positions[t.C]), d = W(m, state.Positions[t.D]);
                sink.Line(a, b, c); sink.Line(a, cc, c); sink.Line(a, d, c); sink.Line(b, cc, c); sink.Line(b, d, c); sink.Line(cc, d, c);
            }
        }

        private static void DrawProxy(SoftBodyObject body, SoftBodyState state, Matrix4x4 m, ILineSink sink)
        {
            SoftBodyAssetData data = body.Asset != null ? body.Asset.Data : null;
            if (data == null) return;
            int[] tris = data.CollisionProxyTriangles;
            Color c = SoftBodyDebugOptions.ProxyColor;
            int n = state.ParticleCount;
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int a = tris[i], b = tris[i + 1], cc = tris[i + 2];
                if (a >= n || b >= n || cc >= n) continue;
                Vector3 pa = W(m, state.Positions[a]), pb = W(m, state.Positions[b]), pc = W(m, state.Positions[cc]);
                sink.Line(pa, pb, c); sink.Line(pb, pc, c); sink.Line(pc, pa, c);
            }
        }

        private void DrawHash(SoftBodyObject body, SoftBodyState state, Matrix4x4 m, ILineSink sink)
        {
            var hash = body.ParticleHash;
            if (hash == null) return;
            float cell = hash.CellSize;
            // Every occupied cell (one box per particle cell; duplicates are cheap to skip with a small stamp list).
            _hashCells.Clear();
            Color c = SoftBodyDebugOptions.HashColor;
            for (int i = 0; i < state.ParticleCount; i++)
            {
                Vec3 p = state.Positions[i];
                int cx = hash.CellCoord(p.x), cy = hash.CellCoord(p.y), cz = hash.CellCoord(p.z);
                int key = hash.HashCell(cx, cy, cz);
                if (_hashCells.Contains(key)) continue;
                _hashCells.Add(key);
                Vec3 min = new Vec3(cx * cell, cy * cell, cz * cell);
                DrawBox(min, min + new Vec3(cell), m, c, sink);
                if (_hashCells.Count > 4096) break;
            }
        }

        private static void DrawBox(Vec3 min, Vec3 max, Matrix4x4 m, Color c, ILineSink sink)
        {
            Vector3[] p = BoxCorners;
            for (int k = 0; k < 8; k++) p[k] = W(m, new Vec3((k & 1) == 0 ? min.x : max.x, (k & 2) == 0 ? min.y : max.y, (k & 4) == 0 ? min.z : max.z));
            sink.Line(p[0], p[1], c); sink.Line(p[2], p[3], c); sink.Line(p[4], p[5], c); sink.Line(p[6], p[7], c);
            sink.Line(p[0], p[2], c); sink.Line(p[1], p[3], c); sink.Line(p[4], p[6], c); sink.Line(p[5], p[7], c);
            sink.Line(p[0], p[4], c); sink.Line(p[1], p[5], c); sink.Line(p[2], p[6], c); sink.Line(p[3], p[7], c);
        }

        private static readonly Vector3[] BoxCorners = new Vector3[8];

        private static void DrawBounds(Bounds b, Color c, ILineSink sink)
        {
            DrawBox(CoreConvert.ToVec3(b.min), CoreConvert.ToVec3(b.max), Matrix4x4.identity, c, sink);
        }

        private static void DrawPolyline(CutResult result, Matrix4x4 m, Color c, float marker, ILineSink sink)
        {
            if (result == null || result.CutPolyline.Count == 0) return;
            for (int i = 0; i < result.CutPolyline.Count; i++)
            {
                Vector3 p = W(m, result.CutPolyline[i]);
                Cross(sink, p, marker * 0.5f, c);
                if (i > 0) sink.Line(W(m, result.CutPolyline[i - 1]), p, c);
                if (i < result.SideDirections.Count) sink.Line(p, W(m, result.CutPolyline[i] + result.SideDirections[i] * (marker * 2f)), SoftBodyDebugOptions.BoundaryEdgeColor1);
            }
        }

        private static void DrawBoundaries(CutResult result, SoftBodyState state, Matrix4x4 m, ILineSink sink)
        {
            if (result == null) return;
            for (int b = 0; b < result.Boundaries.Count; b++)
            {
                CutBoundary boundary = result.Boundaries[b];
                Color c = boundary.Side == 0 ? SoftBodyDebugOptions.BoundaryEdgeColor0 : SoftBodyDebugOptions.BoundaryEdgeColor1;
                for (int i = 1; i < boundary.Particles.Count; i++)
                {
                    int p = boundary.Particles[i - 1], q = boundary.Particles[i];
                    if (p < 0 || q < 0 || p >= state.ParticleCount || q >= state.ParticleCount) continue;
                    sink.Line(W(m, state.Positions[p]), W(m, state.Positions[q]), c);
                }
            }
        }

        private static void DrawBroken(SoftBodyObject body, SoftBodyState state, Matrix4x4 m, float marker, ILineSink sink)
        {
            var solver = body.Solver;
            if (solver == null) return;
            var torn = solver.TornConstraintsThisStep;
            Color c = SoftBodyDebugOptions.BrokenColor;
            for (int i = 0; i < torn.Count; i++)
            {
                DistanceConstraintData t = torn[i];
                if (t.A >= state.ParticleCount || t.B >= state.ParticleCount) continue;
                Vector3 a = W(m, state.Positions[t.A]), b = W(m, state.Positions[t.B]);
                sink.Line(a, b, c);
                Cross(sink, a, marker, c);
                Cross(sink, b, marker, c);
            }
            CutResult tear = body.LastTearResult;
            if (tear != null && tear.DidCut)
                for (int i = 0; i + 1 < tear.CutPolyline.Count; i += 2) sink.Line(W(m, tear.CutPolyline[i]), W(m, tear.CutPolyline[i + 1]), c);
        }

        private static void DrawBinding(SoftBodyObject body, SoftBodyState state, Matrix4x4 m, int every, ILineSink sink)
        {
            var render = body.RenderState;
            var renderer = body.Renderer;
            if (render == null || renderer == null) return;
            var entries = render.Binding.Entries;
            int[] raw = state.Surface.RawTriangles;
            int[] tets = render.Binding.BindingTets;
            Color c = SoftBodyDebugOptions.BindingColor;
            int n = Mathf.Min(renderer.VertexCount, entries.Length);
            every = Mathf.Max(1, every);
            for (int v = 0; v < n; v += every)
            {
                Vector3 vertex = renderer.VertexWorldPosition(v, m);
                RenderBindingEntry e = entries[v];
                switch (e.Kind)
                {
                    case BindingKind.Triangle:
                        {
                            int s = e.Element * 3;
                            if (s < 0 || s + 2 >= raw.Length || raw[s] < 0) break;
                            Vec3 centroid = (state.Positions[raw[s]] + state.Positions[raw[s + 1]] + state.Positions[raw[s + 2]]) * (1f / 3f);
                            sink.Line(vertex, W(m, centroid), c);
                            break;
                        }
                    case BindingKind.Tetrahedron:
                        {
                            int t = e.Element * 4;
                            if (t < 0 || t + 3 >= tets.Length) break;
                            Vec3 centroid = (state.Positions[tets[t]] + state.Positions[tets[t + 1]] + state.Positions[tets[t + 2]] + state.Positions[tets[t + 3]]) * 0.25f;
                            sink.Line(vertex, W(m, centroid), c);
                            break;
                        }
                    case BindingKind.NearestParticles:
                        if (e.Element >= 0 && e.Element < state.ParticleCount) sink.Line(vertex, W(m, state.Positions[e.Element]), c);
                        break;
                }
            }
        }

        private static void DrawContacts(SoftBodyState state, Matrix4x4 m, float length, float marker, ILineSink sink)
        {
            Color c = SoftBodyDebugOptions.ContactColor;
            var contacts = state.Contacts;
            for (int i = 0; i < contacts.Count; i++)
            {
                ContactRecord r = contacts[i];
                Vector3 p = W(m, r.Point);
                Vector3 n = m.MultiplyVector(CoreConvert.ToVector3(r.Normal)).normalized;
                sink.Line(p, p + n * length, c);
                Cross(sink, p, marker * 0.5f, c);
            }
        }

        private static void DrawAttachments(SoftBodyState state, Matrix4x4 m, float marker, ILineSink sink)
        {
            Color c = SoftBodyDebugOptions.AttachmentColor;
            var att = state.Attachments;
            for (int i = 0; i < att.Count; i++)
            {
                ref AttachmentConstraintData a = ref att.Items[i];
                if (a.Particle < 0 || a.Particle >= state.ParticleCount) continue;
                Vector3 target = W(m, a.Target);
                sink.Line(target, W(m, state.Positions[a.Particle]), c);
                Cross(sink, target, marker, c);
            }
        }
    }
}
