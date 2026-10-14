using System.Collections.Generic;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Diagnostic (-surgeo-trace-stretch): which writer stretches a soft body's edges. The body's particles are
    /// snapshotted at four points of every frame (before and after the soft body step, at the start of LateUpdate and
    /// after the static boundary), and each edge's change of length between two snapshots is put to the writer between
    /// them: the solver (the step itself, with its contacts and holds), the scripts (the surgeon's coroutines, cuts,
    /// every script before the step) or the late rules (the static boundary). Logged once a second: the stretch each
    /// writer added, and the edges that grew most, with their holds. Logs start with "[Surgeo] Stretch trace".
    /// </summary>
    public static class StretchTrace
    {
        public enum Point { PreStep, PostStep, LateStart, LateEnd }
        const int Solver = 0, Script = 1, Late = 2, Writers = 3;
        static readonly string[] Names = { "solver", "scripts", "late rules" };

        static SoftBodyObject _body;
        static System.Func<SoftBodyObject> _find;
        static LapSurgeonBase _surgeon;
        static Vec3[] _last;
        static int _count, _topology = int.MinValue, _distances = -1;
        static Point _lastPoint;
        static bool _have;
        static float[][] _grow;      // per writer, per edge: change of length this window (sim units)
        static float[][] _stepGrow;  // per writer: positive growth this step (sim units), summed over edges
        static float _nextLog;
        static int _phase = -1, _cuts, _windowCuts;
        static readonly List<int> _top = new List<int>(8);

        public static void Attach(LapSurgeonBase surgeon, System.Func<SoftBodyObject> body, string name)
        {
            if (surgeon == null || body == null) return;
            _surgeon = surgeon; _find = body; _body = null; _have = false;
            GameObject go = surgeon.gameObject;
            go.AddComponent<StretchTracePre>(); go.AddComponent<StretchTracePost>();
            go.AddComponent<StretchTraceLateStart>(); go.AddComponent<StretchTraceLateEnd>();
            Debug.Log("[Surgeo] Stretch trace: on for " + name + " (solver: the soft body step; scripts: coroutines, cuts and scripts before the step; late rules: the static boundary).");
        }

        public static void Snap(Point point)
        {
            if (_body == null && _find != null) _body = _find();
            if (_body == null || _body.State == null) return;
            SoftBodyState s = _body.State;
            if (!_have || s.ParticleCount != _count || s.TopologyVersion != _topology || s.Distance.Count != _distances)
            {
                if (_have) { _cuts++; _windowCuts++; }
                Reset(s);
                _lastPoint = point;
                return;
            }
            int writer = _lastPoint == Point.PreStep && point == Point.PostStep ? Solver
                : _lastPoint == Point.LateStart && point == Point.LateEnd ? Late : Script;
            float[] grow = _grow[writer];
            var items = s.Distance.Items;
            Vec3[] p = s.Positions;
            for (int i = 0; i < s.Distance.Count; i++)
            {
                var c = items[i];
                if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength) continue;
                float d = Vec3.Distance(p[c.A], p[c.B]) - Vec3.Distance(_last[c.A], _last[c.B]);
                if (d != 0f) grow[i] += d;
            }
            System.Array.Copy(p, _last, _count);
            _lastPoint = point;
            if (point == Point.LateEnd) MaybeLog(s);
        }

        static void Reset(SoftBodyState s)
        {
            _count = s.ParticleCount; _topology = s.TopologyVersion; _distances = s.Distance.Count;
            if (_last == null || _last.Length < _count) _last = new Vec3[s.Positions.Length];
            System.Array.Copy(s.Positions, _last, _count);
            if (_grow == null || _grow[0].Length < _distances)
            {
                _grow = new float[Writers][];
                for (int w = 0; w < Writers; w++) _grow[w] = new float[s.Distance.Capacity];
            }
            else for (int w = 0; w < Writers; w++) System.Array.Clear(_grow[w], 0, _grow[w].Length);
            if (_stepGrow == null) { _stepGrow = new float[Writers][]; for (int w = 0; w < Writers; w++) _stepGrow[w] = new float[2]; }
            _have = true;
        }

        static void MaybeLog(SoftBodyState s)
        {
            int phase = _surgeon != null ? _surgeon.PhaseIndex : -1;
            if (phase != _phase)
            {
                if (_phase >= 0) LogStep();
                _phase = phase;
                for (int w = 0; w < Writers; w++) { _stepGrow[w][0] = 0f; _stepGrow[w][1] = 0f; }
                _cuts = 0;
            }
            if (Time.time < _nextLog) return;
            _nextLog = Time.time + 1f;
            float toMm = 1000f / Mathf.Max(1e-9f, _body.WorldToSimScale);
            var items = s.Distance.Items;
            var sb = new StringBuilder();
            sb.Append("[Surgeo] Stretch trace step ").Append(phase).Append(" at ").Append(Time.time.ToString("0.0")).Append(" s: added stretch (sum of edge growth over 1 s)");
            float[] total = new float[Writers]; int[] big = new int[Writers];
            for (int w = 0; w < Writers; w++)
                for (int i = 0; i < _distances; i++)
                {
                    float g = _grow[w][i];
                    if (g > 0f) { total[w] += g; if (g * toMm > 0.5f) big[w]++; }
                }
            for (int w = 0; w < Writers; w++)
            {
                sb.Append("; ").Append(Names[w]).Append(' ').Append((total[w] * toMm).ToString("0")).Append(" mm (").Append(big[w]).Append(" edges over 0.5 mm)");
                _stepGrow[w][0] += total[w]; _stepGrow[w][1] += big[w];
            }
            if (_windowCuts > 0) sb.Append("; cuts ").Append(_windowCuts);
            // The edges that grew most in the window (all writers together).
            _top.Clear();
            for (int i = 0; i < _distances; i++)
            {
                var c = items[i];
                if (c.Type == DistanceConstraintType.Bend || c.RestLength <= ConstraintKernels.MinLength) continue;
                float g = _grow[Solver][i] + _grow[Script][i] + _grow[Late][i];
                if (g * toMm < 1f) continue;
                int at = _top.Count;
                while (at > 0) { int j = _top[at - 1]; if (_grow[Solver][j] + _grow[Script][j] + _grow[Late][j] >= g) break; at--; }
                if (at < 3) { _top.Insert(at, i); if (_top.Count > 3) _top.RemoveAt(3); }
            }
            foreach (int i in _top)
            {
                var c = items[i];
                float ext = (Vec3.Distance(s.Positions[c.A], s.Positions[c.B]) - c.RestLength) * toMm;
                sb.Append(" | edge ").Append(c.A).Append('-').Append(c.B).Append(" now ").Append(ext.ToString("0.0")).Append(" mm over rest, grew");
                for (int w = 0; w < Writers; w++) sb.Append(' ').Append(Names[w]).Append(' ').Append((_grow[w][i] * toMm).ToString("0.0"));
                sb.Append(" mm; ").Append(Held(s, c.A, toMm)).Append("; ").Append(Held(s, c.B, toMm));
            }
            Debug.Log(sb.ToString());
            for (int w = 0; w < Writers; w++) System.Array.Clear(_grow[w], 0, _grow[w].Length);
            _windowCuts = 0;
        }

        static void LogStep()
        {
            float toMm = 1000f / Mathf.Max(1e-9f, _body.WorldToSimScale);
            var sb = new StringBuilder("[Surgeo] Stretch trace total, step ").Append(_phase).Append(": added stretch");
            for (int w = 0; w < Writers; w++)
                sb.Append("; ").Append(Names[w]).Append(' ').Append((_stepGrow[w][0] * toMm).ToString("0")).Append(" mm (").Append(_stepGrow[w][1].ToString("0")).Append(" edge windows over 0.5 mm)");
            sb.Append("; cuts ").Append(_cuts).Append('.');
            Debug.Log(sb.ToString());
        }

        /// <summary>What a contact shape is: the collider's object (and its parent), or a triangle of a surface.</summary>
        static string ShapeName(int index)
        {
            var sources = _body.LastShapeSources;
            var shapes = _body.LastShapes;
            if (sources != null && index >= 0 && index < sources.Count && sources[index] != null)
            {
                Transform t = sources[index].transform;
                return t.name + (t.parent != null ? " of " + t.parent.name : "");
            }
            if (shapes != null && index >= 0 && index < shapes.Count) return shapes[index].Type + " shape";
            return "shape " + index;
        }

        /// <summary>The particle, its holds (owner, compliance, how far its target is) and contacts this step.</summary>
        static string Held(SoftBodyState s, int q, float toMm)
        {
            var sb = new StringBuilder();
            sb.Append(q).Append(s.InvMass[q] <= 0f ? " fixed" : "");
            for (int i = 0; i < s.Attachments.Count; i++)
            {
                var a = s.Attachments.Items[i];
                if (a.Particle == q) sb.Append(" o").Append(a.Owner).Append(':').Append(a.Compliance.ToString("0e0")).Append(" target ").Append((Vec3.Distance(a.Target, s.Positions[q]) * toMm).ToString("0.0")).Append(" mm");
            }
            int contacts = 0, deepest = -1; float depth = 0f;
            for (int i = 0; i < s.Contacts.Count; i++) if (s.Contacts[i].Particle == q) { contacts++; if (s.Contacts[i].Depth >= depth) { depth = s.Contacts[i].Depth; deepest = i; } }
            if (contacts > 0) sb.Append(" contacts ").Append(contacts).Append(" (").Append((depth * toMm).ToString("0.0")).Append(" mm, ").Append(ShapeName(s.Contacts[deepest].ShapeIndex)).Append(')');
            if (s.RestPositions != null && q < s.RestPositions.Length) sb.Append(" ").Append((Vec3.Distance(s.RestPositions[q], s.Positions[q]) * toMm).ToString("0.0")).Append(" mm from rest");
            return sb.ToString();
        }
    }
}
