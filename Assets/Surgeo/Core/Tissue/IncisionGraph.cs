using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// One incision in a <see cref="LayeredTissueModel"/>: the path columns in order along the incision, as pairs.
    /// SideA[i] is the column on the right of that direction (seen from outside the body), SideB[i] the one on the left
    /// (the duplicate made when the point was split). At a closed end both are the same column. Levels[i] is how many
    /// node levels, counted from the top, are separated at that point (the depth of the cut there).
    /// </summary>
    public sealed class IncisionRecord
    {
        public int Id;
        public readonly List<int> SideA = new List<int>();
        public readonly List<int> SideB = new List<int>();
        public readonly List<int> Levels = new List<int>();
        /// <summary>Column of the open incision tip (a closed end that a following stroke can continue), or -1.</summary>
        public int Tip = -1;
        /// <summary>Blade steps that added to this incision.</summary>
        public int Strokes;
        /// <summary>Rest length of the path on the top surface (metres).</summary>
        public float RestLength;
        /// <summary>
        /// True for a closed loop (a hollow organ cut all the way round). The first point is listed again at the end, so
        /// consecutive points always share a surface edge.
        /// </summary>
        public bool Closed;

        public int Count => SideA.Count;

        /// <summary>True when point i is split (the two wound edges are different columns).</summary>
        public bool IsOpen(int i) => i >= 0 && i < SideA.Count && SideA[i] != SideB[i];

        /// <summary>
        /// Turns the incision around (so its start becomes the end a stroke continues). Walking the other way swaps the
        /// blade's left and right, so the two sides swap too. The tip becomes the old start when that end is closed.
        /// </summary>
        public void Reverse()
        {
            SideA.Reverse();
            SideB.Reverse();
            Levels.Reverse();
            for (int i = 0; i < SideA.Count; i++) { int t = SideA[i]; SideA[i] = SideB[i]; SideB[i] = t; }
            int last = SideA.Count - 1;
            Tip = last >= 0 && SideA[last] == SideB[last] ? SideA[last] : -1;
        }
    }

    /// <summary>
    /// All incisions of a tissue: the persistent record of what was cut and where, so later operations (extending,
    /// deepening, retractors, forceps on a wound edge, sutures) can find the two wound edges.
    /// </summary>
    public sealed class IncisionGraph
    {
        public readonly List<IncisionRecord> Incisions = new List<IncisionRecord>();
        private int _nextId = 1;

        public int Count => Incisions.Count;

        public IncisionRecord Create()
        {
            var r = new IncisionRecord { Id = _nextId++ };
            Incisions.Add(r);
            return r;
        }

        public IncisionRecord Find(int id)
        {
            foreach (var r in Incisions) if (r.Id == id) return r;
            return null;
        }

        public void Clear()
        {
            Incisions.Clear();
            _nextId = 1;
        }
    }
}
