using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    // Incremental rest-space tree. Deformation is accounted for by the caller's conservative
    // displacement interval. Original intersection tests still run on the returned tetrahedra.
    internal sealed class RestTetIndex
    {
        private sealed class Branch
        {
            public Bounds3 Box = Bounds3.Empty;
            public Branch Left, Right;
            public int Start, Count;
        }
        private readonly List<Bounds3> _boxes = new List<Bounds3>();
        private readonly List<int> _order = new List<int>();
        private readonly List<Branch> _roots = new List<Branch>();
        private int _indexedCount;
        private readonly CenterComparer _comparer;
        private sealed class CenterComparer : IComparer<int>
        {
            public List<Bounds3> Boxes;
            public int Axis;
            public int Compare(int a, int b)
            {
                Vec3 x = Boxes[a].Center, y = Boxes[b].Center;
                float u = Axis == 0 ? x.x : Axis == 1 ? x.y : x.z;
                float v = Axis == 0 ? y.x : Axis == 1 ? y.y : y.z;
                int c = u.CompareTo(v);
                return c != 0 ? c : a.CompareTo(b);
            }
        }
        public RestTetIndex() { _comparer = new CenterComparer { Boxes = _boxes }; }

        public void Add(Bounds3 box)
        {
            _order.Add(_boxes.Count);
            _boxes.Add(box);
        }

        public void SealInitial()
        {
            if (_boxes.Count == 0) return;
            _roots.Add(Build(0, _boxes.Count));
            _indexedCount = _boxes.Count;
        }

        private Branch Build(int start, int count)
        {
            var branch = new Branch { Start = start, Count = count };
            for (int i = start; i < start + count; i++) branch.Box.Encapsulate(_boxes[_order[i]]);
            if (count <= 16) return branch;
            Vec3 size = branch.Box.Size;
            _comparer.Axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            _order.Sort(start, count, _comparer);
            int middle = count / 2;
            branch.Left = Build(start, middle); branch.Right = Build(start + middle, count - middle);
            return branch;
        }
        public void Query(Bounds3 box, List<int> result)
        {
            result.Clear();
            // Refinement appends in O(1); balanced chunks avoid chains of overlapping descendants.
            // The small unindexed tail is always searched, so new children are visible immediately.
            while (_boxes.Count - _indexedCount >= 256)
            {
                _roots.Add(Build(_indexedCount, 256));
                _indexedCount += 256;
            }
            foreach (Branch root in _roots) Visit(root, box, result);
            for (int t = _indexedCount; t < _boxes.Count; t++) if (_boxes[t].Intersects(box)) result.Add(t);
            // Match the original tetrahedron traversal, including edge and copy assignment order.
            result.Sort();
        }
        private void Visit(Branch branch, Bounds3 box, List<int> result)
        {
            if (!branch.Box.Intersects(box)) return;
            if (branch.Left != null) { Visit(branch.Left, box, result); Visit(branch.Right, box, result); return; }
            for (int i = branch.Start; i < branch.Start + branch.Count; i++)
            {
                int t = _order[i];
                if (_boxes[t].Intersects(box)) result.Add(t);
            }
        }
    }
}
