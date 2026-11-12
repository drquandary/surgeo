using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// The instruments and the particle organs (dissect world). The instruments' ways were planned against the organ
    /// meshes and the old soft bodies only; with the dissect world on the organs are particles and lie elsewhere (the
    /// lifted edge of the liver hung across the hook's and the clip applier's shafts, which went through it: video ag3,
    /// steps 10 and 12). The planning's clearance now also counts the particles as last read back (the grid the scope
    /// uses, <see cref="LapDirector.World"/>), the port choice of a played description does too, and each step logs how
    /// much of each shaft lay in particle tissue, by organ. "-surgeo-tools-no-world": as before.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        public static readonly bool WorldTools = DissectWorld.On && !SurgeoCommandLine.Has("-surgeo-tools-no-world");
        // The particles are centres 2 to 3 mm apart: tissue reaches about this far past them.
        const float WorldSkin = 0.002f;

        /// <summary>The clearance of an instrument's axis at a point: the field's, and the particles' where they are known.</summary>
        float ToolClear(ScopeClearance clear, Vector3 p, float max, bool soft = true)
        {
            float c = clear.ToolClearance(p, max, soft);
            PointOccupancy w = WorldTools && Director != null ? Director.World : null;
            if (w == null || c <= 0f) return c;
            float d = w.Distance(new Vec3(p.x, p.y, p.z), max + WorldSkin) - WorldSkin;
            return Mathf.Min(c, Mathf.Max(0f, d));
        }

        /// <summary>
        /// The length (m) of a straight shaft from a pivot to a point that lies in particle tissue (the last spare of it
        /// not counted: the work itself), and the organ most of it is in.
        /// </summary>
        protected float WorldShaftIn(Vector3 pivot, Vector3 tip, float spare, float radius, out string organ)
        {
            organ = "";
            PointOccupancy w = WorldTools && Director != null ? Director.World : null;
            DissectWorld world = DissectWorld.Instance;
            if (w == null || world == null) return 0f;
            Vector3 dir = tip - pivot;
            float len = dir.magnitude - spare;
            if (len <= 0.01f) return 0f;
            dir.Normalize();
            const float step = 0.003f;
            float inside = 0f;
            int best = -1, bestCount = 0;
            _shaftOrgans.Clear();
            for (float s = 0.01f; s < len; s += step)
            {
                Vector3 q = pivot + dir * s;
                if (w.Distance(new Vec3(q.x, q.y, q.z), radius + WorldSkin, out int tag) >= radius + WorldSkin || tag < 0) continue;
                inside += step;
                _shaftOrgans.TryGetValue(tag, out int k);
                _shaftOrgans[tag] = ++k;
                if (k > bestCount) { bestCount = k; best = tag; }
            }
            if (best >= 0) organ = world.OrganName(best) ?? "";
            return inside;
        }

        readonly Dictionary<int, int> _shaftOrgans = new Dictionary<int, int>();

        /// <summary>
        /// Jaws that hold tissue were stopped 10 mm from "the static anatomy", which with the dissect world on is the
        /// meshes of organs that are particles now and lie elsewhere: the fundus went 12 of the 28 mm asked (runs ag3,
        /// ag6), the liver's edge was not lifted and hung across the working instruments' line. With the world on, held
        /// tissue is stopped only where it would go into anatomy that is not particles (the wall behind the lining,
        /// organs outside the world); the particles' own collisions do the rest. "-surgeo-held-old-guard": as before.
        /// </summary>
        static readonly bool WorldHeld = WorldTools && !SurgeoCommandLine.Has("-surgeo-held-old-guard");
        HashSet<string> _worldNames;

        /// <summary>True when the organ the point lies in (by the field) is particles in the dissect world: its mesh is not where the organ is.</summary>
        bool GhostAt(ScopeClearance clear, Vector3 p)
        {
            if (!WorldHeld) return false;
            DissectWorld world = DissectWorld.Instance;
            if (world == null) return false;
            if (_worldNames == null || _worldNames.Count != world.OrganCount)
            {
                _worldNames = new HashSet<string>();
                for (int i = 0; i < world.OrganCount; i++) { string n = world.OrganName(i); if (!string.IsNullOrEmpty(n)) _worldNames.Add(n); }
            }
            string at = clear.OrganAt(p);
            return at.Length > 0 && _worldNames.Contains(at);
        }
        // Per step: for each instrument and organ, the frames its shaft lay in the organ's particles and the most of it (m).
        readonly Dictionary<string, (int frames, float most)> _worldIn = new Dictionary<string, (int, float)>();
        int _worldFrames;

        /// <summary>Each frame: how much of each instrument's shaft in a port lies in particle tissue (its last 8 mm, or 25 mm while it holds tissue, not counted).</summary>
        void WorldToolCensus()
        {
            if (!WorldTools || Director == null || Director.World == null) return;
            _worldFrames++;
            foreach (LapInstrument i in Tools)
            {
                if (i == null || i.Port == null || i.Tip == null) continue;
                float mm = WorldShaftIn(i.Port.transform.position, i.Tip.position, Holding(i) ? 0.025f : 0.008f, i.ShaftRadius, out string organ);
                if (mm < 0.004f) continue;
                string key = i.name + " in " + organ;
                _worldIn.TryGetValue(key, out (int frames, float most) v);
                _worldIn[key] = (v.frames + 1, Mathf.Max(v.most, mm));
            }
        }

        /// <summary>The census since the last call, as a line for the log, and resets it.</summary>
        string ReadWorldTools()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(_worldFrames).Append(" frames");
            if (_worldIn.Count == 0) sb.Append(", no shaft in particle tissue");
            foreach (KeyValuePair<string, (int frames, float most)> kv in _worldIn)
                sb.Append("; ").Append(kv.Key).Append(' ').Append(kv.Value.frames).Append(" frames (most ").Append((kv.Value.most * 1000f).ToString("0")).Append(" mm)");
            _worldIn.Clear();
            _worldFrames = 0;
            return sb.ToString();
        }
    }
}
