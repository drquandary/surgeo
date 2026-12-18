using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Unity.Mathematics;

namespace Surgeo.Runtime
{
    // The world's API for data tissues (option C, WorldTissue): what the surgeon does to tissue the world holds alone, the
    // pieces it lies in, the bag, and the glue to the organs it lies on. Kept in its own file: the solver file builds the
    // world; this one only reads its block tables and asks for the cuts, holds and releases.
    public sealed partial class DissectWorld
    {
        /// <summary>The organ index a data tissue has in this build, or -1: its index must be a body of the world that holds it
        /// (a tissue left over from an earlier build, or one the build left out, has none).</summary>
        int LiveOrgan(WorldTissue t) => t != null && t.Organ >= 0 && t.Organ < _bodyCount && t.Organ < _bodies.Count && _bodies[t.Organ].Data == t ? t.Organ : -1;

        /// <summary>A data tissue's grasp (option C): always on its particles.</summary>
        public bool Grasp(WorldTissue tissue, Vector3 point, float reach, int owner, Transform follow)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || organ < 0 || follow == null || _gHeld == null) return false;
            return GraspOrgan(organ, tissue.name, point, reach, owner, follow);
        }

        /// <summary>A data tissue's clip (option C): always on its particles.</summary>
        public bool Clip(WorldTissue tissue, Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || organ < 0 || _gClipCount == null) return false;
            return ClipOrgan(organ, tissue.name, centre, axis, squeeze, half, reach);
        }

        /// <summary>One blade sweep through a data tissue (option C): the quad from (base0, tip0) to (base1, tip1), world.</summary>
        public void Cut(WorldTissue tissue, Vector3 base0, Vector3 tip0, Vector3 base1, Vector3 tip1)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || organ < 0) return;
            tissue.SkinCut = true;
            WholeNoteCut(organ);      // -surgeo-dissect-world-whole: a cut organ goes on without the whole-piece term
            _sweeps.Add(new Sweep { Organ = organ, B0 = base0, T0 = tip0, B1 = base1, T1 = tip1 });
            PieceChecksNoteCut(organ, base0, tip0, base1, tip1);      // -surgeo-selfcheck-pieces: a divide in this step, and where it cut
            ToolChecksNoteAction("cut", 0.25f * (base0 + tip0 + base1 + tip1), organ);      // -surgeo-selfcheck-tools: is the cut seen
        }

        /// <summary>True while blade sweeps wait to be applied.</summary>
        public bool CutPending => _built && (_sweeps.Count > 0 || _cutReading);

        // ------------------------------------------------------------------ pieces

        const int PinBit = 256;         // _Info bit: a pinned particle (where the tissue goes on into the patient)

        readonly List<int> _floodQ = new List<int>(1024);
        int[] _seenA; int _seenMark;        // the walks' marks, reused: a particle is seen when _seenA[it] == _seenMark

        /// <summary>A fresh set of seen particles for the walks that follow (no allocation after the first).</summary>
        void BeginSeen()
        {
            if (_seenA == null || _seenA.Length != _nodes) { _seenA = new int[_nodes]; _seenMark = 0; }
            _seenMark++;
        }

        /// <summary>
        /// The particles joined to a seed through the blocks that hold them (a block off for a released bed counts through
        /// the part of the particle's own group, as the solver's RegOf does), of the organs keep allows; each found one is
        /// seen. Particles cut loose are never joined; with skipPinned the pinned ones (bit 256) are not either, so a flood
        /// does not run through the tissue's own roots: those it met are counted into pinnedMet (once each). Each walk takes
        /// a new stamp, so a block is scanned once per walk. Returns the particles found.
        /// </summary>
        int Flood(int seed, Func<int, bool> keep, List<int> into, bool skipPinned, ref int pinnedMet)
        {
            if (seed < 0 || seed >= _nodes || _seenA[seed] == _seenMark) return 0;
            if (skipPinned && (_info[seed] & PinBit) != 0) { _seenA[seed] = _seenMark; pinnedMet++; return 0; }
            _stamp++;
            _floodQ.Clear();
            FloodCore(seed, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, keep, skipPinned, _floodQ, ref pinnedMet, out _);
            int found = _floodQ.Count;
            into?.AddRange(_floodQ);
            return found;
        }

        /// <summary>
        /// The flood on plain arrays (no Unity state, so PiecesSelfTest runs it): queue gets the seed and every particle
        /// joined to it, each marked seen (seen[it] = mark); a block is scanned once while its regStamp differs from stamp.
        /// held says the piece reached a pinned particle. A block that is off is walked through its part of the expanded
        /// particle's group only (info bits 0 to 7 == 1: part 0, else part 1), the one the solver's RegOf uses, so a released
        /// glue block no longer joins tissue to organ. Nothing is allocated here.
        /// </summary>
        static void FloodCore(int seed, int[] regNodes, int[] nodeReg, int[] regOn, int[] regAlt, int[] info, int nr, int[] seen, int mark, int[] regStamp, int stamp,
            Func<int, bool> keep, bool skipPinned, List<int> queue, ref int pinnedMet, out bool held)
        {
            held = false;
            queue.Add(seed);
            seen[seed] = mark;
            for (int h = 0; h < queue.Count; h++)
            {
                int a = queue[h];
                if ((info[a] & PinBit) != 0) held = true;
                for (int sl = 0; sl < nr; sl++)
                {
                    int r0 = nodeReg[nr * a + sl];
                    if (r0 < 0) continue;
                    int r = r0;
                    if (regOn[r0] == 0)
                    {
                        r = regAlt[2 * r0 + ((info[a] & 255) == 1 ? 0 : 1)];
                        if (r < 0 || regOn[r] == 0) continue;
                    }
                    ScanBlock(r, regNodes, info, seen, mark, regStamp, stamp, keep, skipPinned, queue, ref pinnedMet);
                }
            }
        }

        static void ScanBlock(int r, int[] regNodes, int[] info, int[] seen, int mark, int[] regStamp, int stamp, Func<int, bool> keep, bool skipPinned, List<int> queue, ref int pinnedMet)
        {
            if (regStamp[r] == stamp) return;
            regStamp[r] = stamp;
            for (int q = 0; q < 64; q++)
            {
                int b = regNodes[r * 64 + q];
                if (b < 0 || seen[b] == mark || (info[b] & Loose) != 0 || (keep != null && !keep(b))) continue;
                if (skipPinned && (info[b] & PinBit) != 0) { seen[b] = mark; pinnedMet++; continue; }
                seen[b] = mark; queue.Add(b);
            }
        }

        /// <summary>
        /// The pieces the seeds' particles are in, on plain arrays: one entry in sizes per piece, its particle count, negative
        /// when the piece holds a pinned particle (as BodyPieces reports a held piece), largest first by size. One stamp
        /// serves all the walks: a block holds one piece's particles of the organs keep allows, so none is scanned twice.
        /// seen (marked with mark) and regStamp are the caller's (regStamp's entries must differ from stamp). Returns the pieces.
        /// </summary>
        static int PieceSizes(IList<int> seeds, int[] regNodes, int[] nodeReg, int[] regOn, int[] regAlt, int[] info, int nr, int[] seen, int mark, int[] regStamp, int stamp,
            Func<int, bool> keep, List<int> queue, List<int> sizes)
        {
            sizes.Clear();
            int pinnedMet = 0;
            for (int s = 0; s < seeds.Count; s++)
            {
                int a = seeds[s];
                if (seen[a] == mark || (info[a] & Loose) != 0 || (keep != null && !keep(a))) continue;
                queue.Clear();
                FloodCore(a, regNodes, nodeReg, regOn, regAlt, info, nr, seen, mark, regStamp, stamp, keep, false, queue, ref pinnedMet, out bool held);
                sizes.Add(held ? -queue.Count : queue.Count);
            }
            sizes.Sort((x, y) => Math.Abs(y).CompareTo(Math.Abs(x)));
            return sizes.Count;
        }

        /// <summary>
        /// The pieces a data tissue's particles are in, joined through its own blocks (not cut loose, not bagged). A piece
        /// that holds a pinned particle (where the tissue goes on into the patient) is a negative size in sizes, as
        /// BodyPieces reports one; sizes is largest first by size, and the return is the number of pieces either way.
        /// </summary>
        public int TissuePieces(WorldTissue tissue, List<int> sizes = null)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || organ < 0 || _organNodes == null || organ >= _organNodes.Length || _organNodes[organ] == null) return 0;
            var found = new List<int>();
            BeginSeen();
            _stamp++;
            Func<int, bool> mine = b => ((_info[b] >> 16) & 0xFFF) == organ && (_bagged == null || !_bagged[b]);
            PieceSizes(_organNodes[organ], _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, mine, _floodQ, found);
            sizes?.Clear(); sizes?.AddRange(found);
            return found.Count;
        }

        /// <summary>
        /// Each big piece's particles at rest (world): the pieces TissuePieces counts (the same flood), those of at least
        /// minSize particles, largest first as TissuePieces lists them. sizes gets each one's size (negative when it holds a
        /// pinned particle), points its particles' rest places. Returns the pieces in all; 0 when not built.
        /// </summary>
        public int TissuePiecePoints(WorldTissue tissue, int minSize, List<int> sizes, List<List<Vector3>> points)
        {
            sizes?.Clear(); points?.Clear();
            int organ = LiveOrgan(tissue);
            if (!_built || organ < 0 || _organNodes == null || organ >= _organNodes.Length || _organNodes[organ] == null) return 0;
            BeginSeen();
            _stamp++;
            Func<int, bool> mine = b => ((_info[b] >> 16) & 0xFFF) == organ && (_bagged == null || !_bagged[b]);
            int pieces = 0, pm = 0;
            var found = new List<KeyValuePair<int, List<Vector3>>>();
            foreach (int a in _organNodes[organ])
            {
                if (_seenA[a] == _seenMark || (_info[a] & Loose) != 0 || !mine(a)) continue;
                _floodQ.Clear();
                FloodCore(a, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, mine, false, _floodQ, ref pm, out bool held);
                pieces++;
                if (_floodQ.Count < minSize) continue;
                var pts = new List<Vector3>(_floodQ.Count);
                foreach (int q in _floodQ) pts.Add(_rest[q]);
                found.Add(new KeyValuePair<int, List<Vector3>>(held ? -_floodQ.Count : _floodQ.Count, pts));
            }
            found.Sort((x, y) => Math.Abs(y.Key).CompareTo(Math.Abs(x.Key)));
            foreach (var kv in found) { sizes?.Add(kv.Key); points?.Add(kv.Value); }
            return pieces;
        }

        /// <summary>The pieces test, on a few particles and blocks: one piece held by a pinned particle, one free, a sliver cut
        /// loose, and a block off whose parts do not join. "ok" or what failed.</summary>
        public static string PiecesSelfTest()
        {
            const int nr = NR, nodes = 7;
            // blocks: 0 = {0,1,2}, 1 = {2,3}, 2 = {4,5,6}, 3 = {3,4} off, its parts 4 = {3} and 5 = {4}
            var regNodes = new int[6 * 64]; for (int i = 0; i < regNodes.Length; i++) regNodes[i] = -1;
            void Put(int r, params int[] ns) { for (int i = 0; i < ns.Length; i++) regNodes[r * 64 + i] = ns[i]; }
            Put(0, 0, 1, 2); Put(1, 2, 3); Put(2, 4, 5, 6); Put(3, 3, 4); Put(4, 3); Put(5, 4);
            var regOn = new[] { 1, 1, 1, 0, 1, 1 };
            var regAlt = new[] { -1, -1, -1, -1, -1, -1, 4, 5, -1, -1, -1, -1 };
            var nodeReg = new int[nr * nodes]; for (int i = 0; i < nodeReg.Length; i++) nodeReg[i] = -1;
            void In(int a, params int[] rs) { for (int i = 0; i < rs.Length; i++) nodeReg[nr * a + i] = rs[i]; }
            In(0, 0); In(1, 0); In(2, 0, 1); In(3, 1, 3); In(4, 2, 3); In(5, 2); In(6, 2);
            // nodes 0 to 3 are organ 0, 4 to 6 organ 1 (_Info bits 16 up); node 0 is pinned, node 6 cut loose
            var info = new int[nodes]; info[0] |= PinBit; info[6] |= Loose;
            for (int i = 0; i < nodes; i++) info[i] |= i < 4 ? 1 : 2;   // group bits: the tissue's nodes are 1, the organ's 2
            for (int i = 4; i < nodes; i++) info[i] |= 1 << 16;
            var sizes = new List<int>(); var all = new[] { 0, 1, 2, 3, 4, 5, 6 };
            // the block off: its parts hold one particle each, so the two organs are not joined through it
            int n = PieceSizes(all, regNodes, nodeReg, regOn, regAlt, info, nr, new int[nodes], 1, new int[6], 1, b => ((info[b] >> 16) & 0xFFF) == 0, new List<int>(), sizes);
            if (n != 1 || sizes[0] != -4) return "organ 0: expected one held piece of 4, got " + n + " / " + (sizes.Count > 0 ? sizes[0] : 0);
            n = PieceSizes(all, regNodes, nodeReg, regOn, regAlt, info, nr, new int[nodes], 1, new int[6], 1, b => ((info[b] >> 16) & 0xFFF) == 1, new List<int>(), sizes);
            if (n != 1 || sizes[0] != 2) return "organ 1: expected one free piece of 2 (the loose one left out), got " + n + " / " + (sizes.Count > 0 ? sizes[0] : 0);
            // without the filter the off block still holds each group to its own part (the solver's RegOf): not joined
            n = PieceSizes(all, regNodes, nodeReg, regOn, regAlt, info, nr, new int[nodes], 1, new int[6], 1, null, new List<int>(), sizes);
            if (n != 2 || sizes[0] != -4 || sizes[1] != 2) return "no filter: expected -4 and 2, got " + n + " pieces / " + (sizes.Count > 0 ? sizes[0] : 0);
            // a part off is not walked: both parts off leave the two pieces apart
            regOn[4] = 0; regOn[5] = 0;
            n = PieceSizes(all, regNodes, nodeReg, regOn, regAlt, info, nr, new int[nodes], 1, new int[6], 1, null, new List<int>(), sizes);
            if (n != 2 || sizes[0] != -4 || sizes[1] != 2) return "parts off: expected -4 and 2, got " + n + " pieces";
            // skipPinned: the pinned particle is not walked through
            var seen = new int[nodes]; var q = new List<int>(); int pm = 0;
            FloodCore(1, regNodes, nodeReg, regOn, regAlt, info, nr, seen, 1, new int[6], 1, null, true, q, ref pm, out bool held);
            if (held || q.Count != 3 || pm != 1) return "skipPinned: expected {1,2,3} without node 0, got " + q.Count + " / pinned met " + pm;
            return "ok";
        }

        // ------------------------------------------------------------------ the bag

        int _bagOwner = -1; Transform _bagPouch;
        // the tissues the bag reached part of (their staying part is what the specimen check looks at), and the hold slot the
        // pouch took the specimen with (-1: none yet, or let go of)
        readonly List<int> _bagOrganList = new List<int>();
        int _bagSlot = -1; Transform _bagSlotFollow;
        int _bagTarget = -1;            // the organ BagTissue was asked to bag
        int _glueLeftAtBag, _bagTorn;   // glue blocks still on that held a bagged and a non-data particle, and blocks the bag parted between bagged and staying data tissue (both counted at the bag, before and in the parting)
        readonly Dictionary<int, int> _bagTornBy = new Dictionary<int, int>();  // staying data tissue (organ) -> blocks the last bag parted from the specimen
        bool _bagDry;                   // BagTears is running: UnbagOne changes the scratch copy only
        int _bagJoins;                  // blocks that joined the specimen to something that stays (counted with the tears, before the parting)
        bool[] _gluedA;                 // a data tissue's particle in an ON glue block that also holds a non-data particle: held by the bed

        /// <summary>The particles the bag holds now (0 when nothing is bagged, or after a rebuild).</summary>
        public int BaggedNow => _bagged == null ? 0 : _bagCount;

        /// <summary>Fills _gluedA (reused): the data tissues' particles held by the bed through an ON glue block.</summary>
        void ComputeGlued()
        {
            if (_gluedA == null || _gluedA.Length != _nodes) _gluedA = new bool[_nodes]; else Array.Clear(_gluedA, 0, _gluedA.Length);
            foreach (int r in _crossRegs)
            {
                if (_regOn[r] == 0) continue;
                bool other = false;
                for (int q = 0; q < 64 && !other; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0 && !IsDataParticle(a)) other = true; }
                if (!other) continue;
                for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0 && IsDataParticle(a)) _gluedA[a] = true; }
            }
        }

        bool IsDataParticle(int a) { int ob = (_info[a] >> 16) & 0xFFF; return (_info[a] & 255) == 1 && ob < _bodyCount && _bodies[ob].Data != null; }

        /// <summary>A block that holds bagged and staying particles of data tissues: the bag's parting tears a join of tissue.</summary>
        bool BlockTears(int r)
        {
            bool b = false, s = false;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[r * 64 + q];
                if (a < 0 || (_info[a] & Loose) != 0 || !IsDataParticle(a)) continue;
                if (_bagged[a]) b = true; else s = true;
            }
            return b && s;
        }

        /// <summary>A staying piece of data tissue that shares blocks with the specimen a dry run (BagTears) would bag, and why it stays.</summary>
        public sealed class BagStay
        {
            public string Tissue; public int Size, Shared, Pins, GlueBlocks;
            public readonly Dictionary<string, int> GlueTo = new Dictionary<string, int>();
            public readonly List<Vector3> Rest = new List<Vector3>();
            public readonly List<BagShared> Blocks = new List<BagShared>();
        }

        /// <summary>One block a staying piece shares with the specimen: where its staying particles lie (rest, world), and its specimen-side
        /// particles by owner (the tissue's name; the particles' rest places). A block with a specimen-side particle of the piece's own tissue is one
        /// tissue's (a cut left a bridge); otherwise it is a join between two tissues.</summary>
        public sealed class BagShared
        {
            public Vector3 StayAt;
            public readonly Dictionary<string, List<Vector3>> Spec = new Dictionary<string, List<Vector3>>();
        }

        /// <summary>The staying pieces the last BagTears met, most shared blocks first (at most 6; empty when nothing would tear).</summary>
        public List<BagStay> LastBagStays { get; } = new List<BagStay>();

        /// <summary>
        /// Called inside the dry run, with its scratch bag in place: the pieces (joined through their own blocks, not bagged) of the
        /// tissues the torn blocks reach, each with the torn blocks it shares with the specimen, its pinned particles and the ON glue
        /// blocks it holds to static organs (named).
        /// </summary>
        void CollectBagStays(List<int> tornRegs, Dictionary<int, int> by)
        {
            LastBagStays.Clear();
            if (tornRegs.Count == 0) return;
            var pieceOf = new int[_nodes]; for (int i = 0; i < pieceOf.Length; i++) pieceOf[i] = -1;
            var pieces = new List<BagStay>();
            BeginSeen();
            int pm = 0;
            foreach (int ob in by.Keys)
            {
                int organ = ob;
                Func<int, bool> mine = b => ((_info[b] >> 16) & 0xFFF) == organ && !_bagged[b];
                _stamp++;
                foreach (int a in _organNodes[ob])
                {
                    if (_seenA[a] == _seenMark || _bagged[a] || (_info[a] & Loose) != 0) continue;
                    _floodQ.Clear();
                    FloodCore(a, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, mine, false, _floodQ, ref pm, out bool held);
                    var st = new BagStay { Tissue = TissueLabel(ob), Size = _floodQ.Count };
                    foreach (int q in _floodQ) { pieceOf[q] = pieces.Count; if ((_info[q] & PinBit) != 0) st.Pins++; st.Rest.Add(_rest[q]); }
                    pieces.Add(st);
                }
            }
            var inBlock = new HashSet<int>();
            foreach (int r in tornRegs)
            {
                inBlock.Clear();
                for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0 && !_bagged[a] && pieceOf[a] >= 0) inBlock.Add(pieceOf[a]); }
                BagShared proto = null;
                var specSide = new Dictionary<string, List<Vector3>>();
                for (int q = 0; q < 64; q++)
                {
                    int a = _regNodesA[r * 64 + q];
                    if (a < 0 || (_info[a] & Loose) != 0 || !_bagged[a] || !IsDataParticle(a)) continue;
                    string own = TissueLabel((_info[a] >> 16) & 0xFFF);
                    if (!specSide.TryGetValue(own, out List<Vector3> l)) specSide[own] = l = new List<Vector3>();
                    l.Add(_rest[a]);
                }
                foreach (int pi in inBlock)
                {
                    pieces[pi].Shared++;
                    Vector3 sum = Vector3.zero; int cnt = 0;
                    for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0 && !_bagged[a] && pieceOf[a] == pi) { sum += _rest[a]; cnt++; } }
                    proto = new BagShared { StayAt = cnt > 0 ? sum / cnt : Vector3.zero };
                    foreach (var kv in specSide) proto.Spec[kv.Key] = kv.Value;
                    pieces[pi].Blocks.Add(proto);
                }
            }
            foreach (int r in _crossRegs)
            {
                if (_regOn[r] == 0) continue;
                inBlock.Clear(); string names = null;
                for (int q = 0; q < 64; q++)
                {
                    int a = _regNodesA[r * 64 + q]; if (a < 0 || (_info[a] & Loose) != 0) continue;
                    if (IsDataParticle(a)) { if (!_bagged[a] && pieceOf[a] >= 0) inBlock.Add(pieceOf[a]); }
                    else { string n = _organs[(_info[a] >> 16) & 0xFFF].Name; if (names == null) names = n; else if (!(";" + names + ";").Contains(";" + n + ";")) names += ";" + n; }
                }
                if (names == null) continue;
                foreach (int pi in inBlock)
                {
                    pieces[pi].GlueBlocks++;
                    foreach (string n in names.Split(';')) { pieces[pi].GlueTo.TryGetValue(n, out int c); pieces[pi].GlueTo[n] = c + 1; }
                }
            }
            pieces.RemoveAll(p => p.Shared == 0);
            pieces.Sort((x, y) => y.Shared != x.Shared ? y.Shared.CompareTo(x.Shared) : string.CompareOrdinal(x.Tissue, y.Tissue));
            for (int i = 0; i < pieces.Count && i < 6; i++) LastBagStays.Add(pieces[i]);
        }

        readonly List<int> _tearOwnersTmp = new List<int>();
        /// <summary>Adds each staying data tissue (organ) of a torn block once to by.</summary>
        /// <summary>Per staying tissue's name: the rest places (world) of the blocks the last BagTears found would tear, and the size of a block (m).</summary>
        public readonly Dictionary<string, List<Vector3>> LastTearAt = new Dictionary<string, List<Vector3>>();
        public float BlockSize => 4f * _h;
        /// <summary>
        /// A block the last BagTears found would tear: the particles on the specimen's side (bagged: of the specimen's tissue or of any data tissue
        /// that goes with it) and where each side lies at rest. The release is of THESE particles from THIS block, not of one tissue's (a staying
        /// ligament can share a block with an attachment sheet that goes in the bag, not with the gland itself).
        /// </summary>
        public sealed class TearBlock { public int Region; public List<int> Bagged = new List<int>(); public Vector3 BagCen, StayCen; }
        public readonly List<TearBlock> LastTearBlocks = new List<TearBlock>();
        readonly Dictionary<int, KeyValuePair<Vector3, int>> _tearStaySums = new Dictionary<int, KeyValuePair<Vector3, int>>();

        void NoteTearAt(int r)
        {
            var tb = new TearBlock { Region = r };
            Vector3 bagSum = Vector3.zero; int bagN = 0, stayN = 0; Vector3 staySum = Vector3.zero;
            _tearStaySums.Clear();
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[r * 64 + q];
                if (a < 0 || (_info[a] & Loose) != 0 || !IsDataParticle(a)) continue;
                if (_bagged[a]) { tb.Bagged.Add(a); bagSum += _rest[a]; bagN++; continue; }
                int ob = (_info[a] >> 16) & 0xFFF;
                _tearStaySums.TryGetValue(ob, out KeyValuePair<Vector3, int> cur);
                _tearStaySums[ob] = new KeyValuePair<Vector3, int>(cur.Key + _rest[a], cur.Value + 1);
                staySum += _rest[a]; stayN++;
            }
            if (bagN == 0 || stayN == 0) return;
            tb.BagCen = bagSum / bagN; tb.StayCen = staySum / stayN;
            LastTearBlocks.Add(tb);
            // per staying tissue: the block's interface, midway between the specimen's particles and that tissue's (where a tool has to come)
            foreach (var kv in _tearStaySums)
            {
                string nm = TissueLabel(kv.Key);
                if (nm == null) continue;
                if (!LastTearAt.TryGetValue(nm, out List<Vector3> l)) LastTearAt[nm] = l = new List<Vector3>();
                l.Add(0.5f * (tb.BagCen + kv.Value.Key / kv.Value.Value));
            }
        }

        /// <summary>
        /// Lets go of the joins the last BagTears found that lie under a tool's swept segment (rest, world): of each such block, within radius of
        /// the segment by where its specimen-side particles are, the specimen-side particles leave the block (as a cut takes a tissue out of one),
        /// the block is refitted and flushed. A particle left in no block is a sliver taken away. The blocks are the dry run's own list, so what is
        /// let go is exactly what would have torn, whichever tissues the two sides are. Returns the blocks let go.
        /// </summary>
        public int ReleaseTearBlocksAlong(Vector3[] restLine, float radius, out int slivers)
        {
            slivers = 0;
            if (!_built || !_dataMode || restLine == null || restLine.Length < 2 || radius <= 0f || LastTearBlocks.Count == 0) return 0;
            float r2 = radius * radius; int broke = 0;
            var touched = new List<int>();
            for (int bi = LastTearBlocks.Count - 1; bi >= 0; bi--)
            {
                TearBlock tb = LastTearBlocks[bi];
                float best = float.MaxValue;
                for (int k = 0; k + 1 < restLine.Length; k++)
                {
                    Vector3 ab = restLine[k + 1] - restLine[k];
                    float u = Mathf.Clamp01(Vector3.Dot(tb.BagCen - restLine[k], ab) / Mathf.Max(1e-12f, ab.sqrMagnitude));
                    best = Mathf.Min(best, (restLine[k] + ab * u - tb.BagCen).sqrMagnitude);
                }
                if (best > r2) continue;
                int reg = tb.Region;
                TakeParticlesOut(reg, tb.Bagged, touched);
                for (int part = 0; part < 2; part++) { int alt = _regAltA[2 * reg + part]; if (alt >= 0) TakeParticlesOut(alt, tb.Bagged, touched); }
                LastTearBlocks.RemoveAt(bi); broke++;
            }
            if (broke == 0) return 0;
            foreach (int a in touched)
            {
                if ((_info[a] & Loose) != 0) continue;
                bool any = false;
                for (int sl = 0; sl < NR && !any; sl++) any = _nodeRegA[NR * a + sl] >= 0;
                if (!any) { _info[a] |= Loose; _dirtyInfo.Add(a); _cutLoose++; slivers++; }
            }
            if (_sweeps.Count == 0 && !_cutReading) FlushCut();
            return broke;
        }

        /// <summary>Takes the listed particles out of region reg (their slot in it too), refits the block and marks it dirty.</summary>
        void TakeParticlesOut(int reg, List<int> parts, List<int> touched)
        {
            bool any = false;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[reg * 64 + q];
                if (a < 0 || !parts.Contains(a)) continue;
                _regNodesA[reg * 64 + q] = -1; touched.Add(a); any = true;
                for (int sl = 0; sl < NR; sl++) if (_nodeRegA[NR * a + sl] == reg) { _nodeRegA[NR * a + sl] = -1; _dirtyNodes.Add(a); }
            }
            if (!any) return;
            Vector3 mean = Vector3.zero; int left = 0;
            for (int q = 0; q < 64; q++) { int a = _regNodesA[reg * 64 + q]; if (a >= 0) { mean += _rest[a]; left++; } }
            if (left > 0) mean /= left;
            float3x3 aqq = float3x3.zero;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[reg * 64 + q]; if (a < 0) continue;
                float3 dd = _rest[a] - mean;
                aqq += new float3x3(dd * dd.x, dd * dd.y, dd * dd.z);
            }
            _regRestMeanA[reg] = mean; _regMassA[reg] = Mathf.Max(1, left); _regInvAqqA[reg] = PseudoInverse(aqq);
            _dirtyRegions.Add(reg);
        }

        void AddTearOwners(int r, Dictionary<int, int> by)
        {
            _tearOwnersTmp.Clear();
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[r * 64 + q];
                if (a < 0 || (_info[a] & Loose) != 0 || _bagged[a] || !IsDataParticle(a)) continue;
                int ob = (_info[a] >> 16) & 0xFFF;
                if (_tearOwnersTmp.Contains(ob)) continue;
                _tearOwnersTmp.Add(ob);
                by.TryGetValue(ob, out int c); by[ob] = c + 1;
            }
        }

        /// <summary>The structure's name for a staying organ (its data tissue's name; the organ's own for any other).</summary>
        string TissueLabel(int ob) => _organs[ob].Data != null && !string.IsNullOrEmpty(_organs[ob].Data.TissueName) ? _organs[ob].Data.TissueName : _organs[ob].Name;

        static List<KeyValuePair<string, int>> TearList(Dictionary<int, int> by, Func<int, string> label)
        {
            var parts = new List<KeyValuePair<string, int>>();
            foreach (var kv in by) parts.Add(new KeyValuePair<string, int>(label(kv.Key), kv.Value));
            parts.Sort((x, y) => y.Value != x.Value ? y.Value.CompareTo(x.Value) : string.CompareOrdinal(x.Key, y.Key));
            return parts;
        }

        /// <summary>A block (on) that holds a bagged data particle and a particle that is not bagged: one of the specimen's joins to what stays.</summary>
        bool BlockJoinsStay(int r)
        {
            bool b = false, s = false;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[r * 64 + q];
                if (a < 0 || (_info[a] & Loose) != 0) continue;
                if (_bagged[a]) { if (IsDataParticle(a)) b = true; } else s = true;
            }
            return b && s;
        }

        /// <summary>
        /// Dry run of the bag (nothing changes): the blocks the bag of this tissue would part between the specimen and data
        /// tissue that stays, by the bag's own marking (the flood of BagTissue, then DataBagStays) and the bag's own test
        /// (BlockTears, on blocks still on). perTissue gets (name, blocks) for each staying tissue, largest first; joins the
        /// blocks that hold the specimen and anything that stays (data or not: the tears and the glue left). Returns the tears.
        /// </summary>
        public int BagTears(WorldTissue tissue, List<KeyValuePair<string, int>> perTissue, out int joins)
        {
            joins = 0; perTissue?.Clear();
            int organ = LiveOrgan(tissue);
            if (!_built || !_dataMode || organ < 0 || _organNodes == null || _organNodes[organ] == null) return 0;
            // the bag's own state, swapped for a scratch copy while the real marking logic runs
            bool[] sBagged = _bagged, sStays = _bagStays; int sCount = _bagCount, sTarget = _bagTarget;
            var sList = new List<int>(_bagOrganList);
            int sCP = _crumbPieces, sCN = _crumbParticles;
            int tears = 0;
            var by = new Dictionary<int, int>();
            var tornRegs = new List<int>();
            LastBagStays.Clear(); DryCrumbPieces = 0; DryCrumbParticles = 0; LastTearAt.Clear(); LastTearBlocks.Clear();
            try
            {
                _bagDry = true;
                _bagged = sBagged != null ? (bool[])sBagged.Clone() : new bool[_nodes];
                _bagStays = new bool[_nodes];
                _bagOrganList.Clear();
                BeginSeen();
                var spec = new List<int>();
                Func<int, bool> tissueOnly = b => { int ob = (_info[b] >> 16) & 0xFFF; return ob < _bodyCount && _bodies[ob].Data != null; };
                int pinnedMet = 0;
                foreach (int a in _organNodes[organ])
                    if (_seenA[a] != _seenMark && (_info[a] & Loose) == 0) Flood(a, tissueOnly, spec, true, ref pinnedMet);
                var organs = new HashSet<int>();
                foreach (int a in spec)
                {
                    if (_bagged[a]) continue;
                    _bagged[a] = true; _bagCount++;
                    organs.Add((_info[a] >> 16) & 0xFFF);
                }
                foreach (int ob in organs) if (!_bagOrganList.Contains(ob)) _bagOrganList.Add(ob);
                DataBagStays(out _, out _);
                DryCrumbPieces = _crumbPieces; DryCrumbParticles = _crumbParticles;
                var cand = new HashSet<int>();
                for (int a = 0; a < _nodes; a++)
                {
                    if (!_bagged[a] || (_info[a] & Loose) != 0) continue;
                    for (int sl = 0; sl < NR; sl++)
                    {
                        int r = _nodeRegA[NR * a + sl];
                        if (r < 0) continue;
                        cand.Add(r);
                        for (int part = 0; part < 2; part++) { int alt = _regAltA[2 * r + part]; if (alt >= 0) cand.Add(alt); }
                    }
                }
                foreach (int r in cand)
                {
                    if (_regOn[r] == 0) continue;
                    if (BlockJoinsStay(r)) joins++;
                    if (BlockTears(r)) { tears++; AddTearOwners(r, by); NoteTearAt(r); tornRegs.Add(r); }
                }
                CollectBagStays(tornRegs, by);
            }
            finally
            {
                _bagDry = false;
                _crumbPieces = sCP; _crumbParticles = sCN;
                _bagged = sBagged; _bagStays = sStays; _bagCount = sCount; _bagTarget = sTarget;
                _bagOrganList.Clear(); _bagOrganList.AddRange(sList);
            }
            if (perTissue != null) perTissue.AddRange(TearList(by, TissueLabel));
            return tears;
        }

        /// <summary>Glue blocks still on that hold a bagged particle and a non-data one (the specimen still glued to what stays).</summary>
        int CountGlueLeft()
        {
            int g = 0;
            foreach (int r in _crossRegs)
            {
                if (_regOn[r] == 0) continue;
                bool b = false, o = false;
                for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a < 0) continue; if (!IsDataParticle(a)) o = true; else if (_bagged[a]) b = true; }
                if (b && o) g++;
            }
            return g;
        }

        /// <summary>True while the pouch's hold of the data specimen is on, the specimen not yet out.</summary>
        bool BagSlotLive() => _dataMode && _bagged != null && !_specimenGone && _bagSlot >= 0 && _bagSlot < HoldCount && _holdSlots[_bagSlot].On && _bagSlotFollow != null && _holdSlots[_bagSlot].Follow == _bagSlotFollow;

        /// <summary>Pinned particles (where a tissue goes on into the patient) the last BagTissue met and did not bag through:
        /// above 0 the specimen is still held to the patient by them, so the bag is not clean.</summary>
        public int LastBagPinnedMet { get; private set; }

        /// <summary>
        /// A data tissue and what is still joined to it through the blocks (of the data tissues: the pieces of the tubes and
        /// sheets not yet cut from it) go into the bag (option C): marked bagged, the blocks they share with tissue that
        /// stays let go of one side at the next step (BagUpkeep), held by the pouch from then, and left out of the fields'
        /// and the others' way on their way out. The flood does not go through pinned particles (the tissue's roots): those
        /// it met are counted in LastBagPinnedMet and warned about. Returns the particles bagged.
        /// </summary>
        public int BagTissue(WorldTissue tissue, int owner, Transform pouch)
        {
            int organ = LiveOrgan(tissue);
            LastBagPinnedMet = 0;
            if (!_built || organ < 0 || _organNodes == null || _organNodes[organ] == null || pouch == null) return 0;
            if (_bagged == null) { _bagged = new bool[_nodes]; _bagStays = new bool[_nodes]; _bagOrganList.Clear(); _bagSlot = -1; _bagSlotFollow = null; }
            _bagTarget = organ;
            BeginSeen();
            var spec = new List<int>();
            Func<int, bool> tissueOnly = b =>
            {
                int ob = (_info[b] >> 16) & 0xFFF;
                return ob < _bodyCount && _bodies[ob].Data != null;
            };
            int pinnedMet = 0;
            foreach (int a in _organNodes[organ])
                if (_seenA[a] != _seenMark && (_info[a] & Loose) == 0) Flood(a, tissueOnly, spec, true, ref pinnedMet);
            LastBagPinnedMet = pinnedMet;
            if (pinnedMet > 0) Debug.LogWarning("[Surgeo] Dissect world: bagging '" + tissue.name + "' met " + pinnedMet + " pinned particles (its roots); it was not bagged through them, so the bag is not clean.");
            int before = _bagCount;
            var organs = new Dictionary<int, int>();
            foreach (int a in spec)
            {
                if (_bagged[a]) continue;
                _bagged[a] = true; _bagCount++;
                int ob = (_info[a] >> 16) & 0xFFF;
                organs.TryGetValue(ob, out int c); organs[ob] = c + 1;
            }
            // the rest of the partly bagged tissues stays
            foreach (int ob in organs.Keys) { foreach (int a in _organNodes[ob]) if (!_bagged[a]) _bagStays[a] = true; if (!_bagOrganList.Contains(ob)) _bagOrganList.Add(ob); }
            _bagOwner = owner; _bagPouch = pouch;
            _leavingForced = true;
            _bagNew = true;
            var sb = new System.Text.StringBuilder();
            foreach (var kv in organs) sb.Append(" '" + _organs[kv.Key].Name + "' " + kv.Value + " of " + _organNodes[kv.Key].Count + ";");
            Debug.Log("[Surgeo] Dissect world: bagged from data '" + tissue.name + "' and what is joined to it: " + (_bagCount - before) + " particles;" + sb);
            return _bagCount - before;
        }

        void UnbagOne(int a)
        {
            _bagged[a] = false; _bagCount--;
            if (_bagDry) return;        // the dry run (BagTears) touches no particle of an earlier bag, nor the scene's marks
            _bagStays[a] = true;
            if ((_info[a] & BagBit) != 0) { _info[a] &= ~BagBit; _dirtyInfo.Add(a); }
        }

        /// <summary>
        /// Data mode, at the bag: nothing pinned goes out, and a piece of a partly bagged tissue that is joined through its
        /// blocks to a pinned particle, or held to the bed by glue still on (a tube with a free root has only that), stays whole. The flood does not walk through pinned particles, so it can still reach
        /// part of such a piece through a bridge of blocks from the other side; that part is taken out of the bag again (the
        /// stump belongs to the patient, as the cystic duct's did not in A7). A piece is what TissuePieces calls one: the
        /// tissue's particles joined through its own blocks, pinned ones in it. Returns the particles let out of the bag.
        /// </summary>
        int DataBagStays(out int pinnedOut, out int heldPieces)
        {
            pinnedOut = 0; heldPieces = 0;
            int freed = 0;
            foreach (int ob in _bagOrganList)
                foreach (int a in _organNodes[ob])
                    if (_bagged[a] && (_info[a] & PinBit) != 0) { UnbagOne(a); pinnedOut++; freed++; }
            ComputeGlued();
            BeginSeen();
            int pm = 0;
            foreach (int ob in _bagOrganList)
            {
                int organ = ob;
                Func<int, bool> mine = b => ((_info[b] >> 16) & 0xFFF) == organ;
                _stamp++;       // a block holds particles of several tissues: each tissue's walk needs its own stamp
                foreach (int a in _organNodes[ob])
                {
                    if (_seenA[a] == _seenMark || (_info[a] & Loose) != 0) continue;
                    _floodQ.Clear();
                    FloodCore(a, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, mine, false, _floodQ, ref pm, out bool held);
                    if (!held) foreach (int q in _floodQ) if (_gluedA[q]) { held = true; break; }
                    if (!held) continue;
                    int out0 = 0;
                    foreach (int q in _floodQ) if (_bagged[q]) { UnbagOne(q); out0++; }
                    if (out0 > 0) { heldPieces++; freed += out0; }
                }
            }
            TakeCrumbs();
            return freed;
        }

        /// <summary>A pinned piece of staying tissue with fewer particles than this, joined to the specimen, is cut debris.</summary>
        const int CrumbMax = 50;
        int _crumbPieces, _crumbParticles;
        /// <summary>What the last BagTears (dry run) would take away as crumbs.</summary>
        public int DryCrumbPieces { get; private set; }
        public int DryCrumbParticles { get; private set; }

        /// <summary>
        /// After DataBagStays has let out what the patient holds: a staying piece of a partly bagged tissue (joined through its own blocks,
        /// not bagged) that holds a pinned particle, has under CrumbMax particles and shares a block with the specimen is cut debris (a
        /// crumb of the mesoappendix, pinned where the cut left it). It is taken away with the specimen, and its joins are not tears.
        /// A safety net: the builder should leave none.
        /// </summary>
        void TakeCrumbs()
        {
            _crumbPieces = 0; _crumbParticles = 0;
            BeginSeen();
            int pm = 0;
            foreach (int ob in _bagOrganList)
            {
                int organ = ob;
                Func<int, bool> staying = b => ((_info[b] >> 16) & 0xFFF) == organ && !_bagged[b];
                _stamp++;
                foreach (int a in _organNodes[ob])
                {
                    if (_seenA[a] == _seenMark || _bagged[a] || (_info[a] & Loose) != 0) continue;
                    _floodQ.Clear();
                    FloodCore(a, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, staying, false, _floodQ, ref pm, out bool pinnedPiece);
                    if (!pinnedPiece || _floodQ.Count >= CrumbMax) continue;
                    bool touches = false;
                    foreach (int q in _floodQ)
                    {
                        for (int sl = 0; sl < NR && !touches; sl++)
                        {
                            int r = _nodeRegA[NR * q + sl]; if (r < 0 || _regOn[r] == 0) continue;
                            for (int k = 0; k < 64; k++) { int b = _regNodesA[r * 64 + k]; if (b >= 0 && _bagged[b] && IsDataParticle(b)) { touches = true; break; } }
                        }
                        if (touches) break;
                    }
                    if (!touches) continue;
                    _crumbPieces++; _crumbParticles += _floodQ.Count;
                    foreach (int q in _floodQ)
                    {
                        _bagged[q] = true; _bagCount++; _bagStays[q] = false;
                        // the real bag unpins what it takes (the pouch's pick skips pinned particles, which would stay in the patient and stretch the crumb)
                        if (!_bagDry && (_info[q] & PinBit) != 0) { _info[q] &= ~PinBit; _dirtyInfo.Add(q); }
                    }
                }
            }
            if (!_bagDry && _crumbPieces > 0) Debug.Log("[Surgeo] Dissect world: bag crumbs: " + _crumbPieces + " pieces, " + _crumbParticles + " particles, taken away.");
        }

        /// <summary>
        /// Data mode, at the bag: a rider point (a data tissue's mesh vertex, in 8 lattice particles) or a splat that rides on
        /// both bagged particles and particles that stay rides on the side most of its weight lies on only, as the old
        /// path's loop does with the packed mask. Riding on both, a point of the stump went out with the bag and was drawn
        /// back through the body (A7). Splats are marked dirty; the points' upload is flagged. Returns the points re-sided;
        /// splats gets the splats re-sided.
        /// </summary>
        int _resPtsStay, _resPtsBag, _resSplStay, _resSplBag;     // what the last DataResideRiders moved, by the side it moved to

        int DataResideRiders(out int splats)
        {
            int points = 0; splats = 0;
            _resPtsStay = _resPtsBag = _resSplStay = _resSplBag = 0;
            for (int bi = 0; bi < _bodies.Count; bi++)
            {
                BodyRef br = _bodies[bi]; int ownOrgan = bi;
                if (br.Data == null) continue;
                for (int lp = 0; lp < br.Count; lp++)
                {
                    int p = br.First + lp;
                    float wBag = 0f, wStay = 0f, ownBag = 0f, ownStay = 0f;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q]; float wq = _embWA[8 * p + q];
                        if (a < 0 || wq <= 0f || (_info[a] & Loose) != 0) continue;      // a loose particle is on neither side
                        if (_bagged[a]) wBag += wq; else wStay += wq;
                        if (((_info[a] >> 16) & 0xFFF) == ownOrgan) { if (_bagged[a]) ownBag += wq; else ownStay += wq; }
                    }
                    if (wBag <= 0f || wStay <= 0f) continue;
                    // a tie goes with the rider's own organ's particles, else it stays
                    bool toBag = wBag != wStay ? wBag > wStay : ownBag > ownStay;
                    float sum = 0f;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q]; if (a < 0 || _embWA[8 * p + q] <= 0f) continue;
                        if ((_info[a] & Loose) == 0 && _bagged[a] != toBag) { _embNA[8 * p + q] = -1; _embWA[8 * p + q] = 0f; } else sum += _embWA[8 * p + q];
                    }
                    for (int q = 0; q < 8; q++) _embWA[8 * p + q] /= sum;
                    SetPointFromWeights(p);
                    points++; if (toBag) _resPtsBag++; else _resPtsStay++;
                }
            }
            if (points > 0) _embDirty = true;
            if (_splatsA != null)
                for (int i = 0; i < _splatsA.Length; i++)
                {
                    WSplat sp = _splatsA[i];
                    float wBag = 0f, wStay = 0f;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = q < 4 ? sp.N0[q] : sp.N1[q - 4]; float wq = q < 4 ? sp.W0[q] : sp.W1[q - 4];
                        if (a < 0 || a >= _nodes || wq <= 0f || (_info[a] & Loose) != 0) continue;
                        if (_bagged[a]) wBag += wq; else wStay += wq;
                    }
                    if (wBag <= 0f || wStay <= 0f) continue;
                    bool toBag = wBag > wStay;
                    float sum = 0f;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = q < 4 ? sp.N0[q] : sp.N1[q - 4]; float wq = q < 4 ? sp.W0[q] : sp.W1[q - 4];
                        if (a < 0 || a >= _nodes || wq <= 0f) continue;
                        if ((_info[a] & Loose) == 0 && _bagged[a] != toBag) { if (q < 4) sp.W0[q] = 0f; else sp.W1[q - 4] = 0f; } else sum += wq;
                    }
                    sp.W0 /= sum; sp.W1 /= sum;
                    _splatsA[i] = sp; _dirtySplats.Add(i); splats++; if (toBag) _resSplBag++; else _resSplStay++;
                }
            return points;
        }

        /// <summary>Riders (points of data tissues, splats) that still ride on both bagged and staying particles (loose ones on neither side).</summary>
        void CountRidersBoth(out int points, out int splats)
        {
            points = 0; splats = 0;
            foreach (BodyRef br in _bodies)
            {
                if (br.Data == null) continue;
                for (int lp = 0; lp < br.Count; lp++)
                {
                    int p = br.First + lp; bool b1 = false, b2 = false;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q]; if (a < 0 || _embWA[8 * p + q] <= 0f || (_info[a] & Loose) != 0) continue;
                        if (_bagged[a]) b1 = true; else b2 = true;
                    }
                    if (b1 && b2) points++;
                }
            }
            if (_splatsA == null) return;
            for (int i = 0; i < _splatsA.Length; i++)
            {
                WSplat sp = _splatsA[i]; bool b1 = false, b2 = false;
                for (int q = 0; q < 8; q++)
                {
                    int a = q < 4 ? sp.N0[q] : sp.N1[q - 4]; float wq = q < 4 ? sp.W0[q] : sp.W1[q - 4];
                    if (a < 0 || a >= _nodes || wq <= 0f || (_info[a] & Loose) != 0) continue;
                    if (_bagged[a]) b1 = true; else b2 = true;
                }
                if (b1 && b2) splats++;
            }
        }

        /// <summary>The bag's one re-siding of riders, after the last pass that can change which particles are bagged, with its log.</summary>
        void DataResideRidersAtBag()
        {
            int pts = DataResideRiders(out int spl);
            CountRidersBoth(out int bothP, out int bothS);
            Debug.Log("[Surgeo] Dissect world: riders re-sided after the last bag pass: " + pts + " points (" + _resPtsStay + " moved to stay, " + _resPtsBag + " to the specimen), both sides left " + bothP +
                      "; splats " + spl + " (" + _resSplStay + " to stay, " + _resSplBag + " to the specimen), both sides left " + bothS + ".");
        }

        /// <summary>
        /// The specimen check (data mode), at the bag and when the specimen is out: what the bag holds, whether anything of the
        /// patient is in it (pinned particles, glue blocks still on, riders on both sides), and how much of the partly bagged
        /// tissues' stump is still held by pinned particles or glue (its staying particles in pieces that hold one, pins counted).
        /// Glue left and torn are those of the bag's step (counted before and in the parting).
        /// The line's format is read by a parser.
        /// </summary>
        void SpecimenCheck()
        {
            if (!_dataMode || _bagged == null) return;
            int n = 0, pinned = 0, glue = _glueLeftAtBag, held = 0, both = 0;
            for (int a = 0; a < _nodes; a++)
            {
                if (!_bagged[a]) continue;
                n++;
                if ((_info[a] & PinBit) != 0) pinned++;
            }
            ComputeGlued();
            BeginSeen();
            int pm = 0;
            foreach (int ob in _bagOrganList)
            {
                int organ = ob;
                Func<int, bool> stays = b => ((_info[b] >> 16) & 0xFFF) == organ && !_bagged[b];
                _stamp++;
                foreach (int a in _organNodes[ob])
                {
                    if (_seenA[a] == _seenMark || _bagged[a] || (_info[a] & Loose) != 0) continue;
                    _floodQ.Clear();
                    FloodCore(a, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, stays, false, _floodQ, ref pm, out bool isHeld);
                    if (!isHeld) foreach (int q in _floodQ) if (_gluedA[q]) { isHeld = true; break; }
                    if (isHeld) held += _floodQ.Count;
                }
            }
            foreach (BodyRef br in _bodies)
            {
                if (br.Data == null) continue;
                for (int lp = 0; lp < br.Count; lp++)
                {
                    int p = br.First + lp; bool b1 = false, b2 = false;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q]; if (a < 0 || _embWA[8 * p + q] <= 0f || (_info[a] & Loose) != 0) continue;
                        if (_bagged[a]) b1 = true; else b2 = true;
                    }
                    if (b1 && b2) both++;
                }
            }
            Debug.Log("[Surgeo] Specimen check: bagged " + n + "; pinned bagged " + pinned + "; glue left " + glue + "; stump held " + held + "; riders both sides " + both + "; torn " + _bagTorn + TornByTissue());
        }

        /// <summary>The tail of the Specimen check line: " (torn by tissue: name N, ...; joins J)".</summary>
        string TornByTissue()
        {
            var parts = TearList(_bagTornBy, TissueLabel);
            var sb = new System.Text.StringBuilder(" (torn by tissue: ");
            if (parts.Count == 0) sb.Append("none");
            for (int i = 0; i < parts.Count; i++) { if (i > 0) sb.Append(", "); sb.Append(parts[i].Key + " " + parts[i].Value); }
            return sb.Append("; joins " + _bagJoins + ")").ToString();
        }

        // ------------------------------------------------------------------ the glue

        // The blocks that hold a data tissue's particles and a group-2 one (an organ of the static lattice): its glue to
        // what it lies on, set at the build. Each has two parts (regAlt), off until the block is broken.
        int[] _crossRegs = new int[0];

        // whether a block holds a particle of the tissue (its organ), by what the cuts have left in it
        bool BlockHolds(int r, int organ)
        {
            for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0 && ((_info[a] >> 16) & 0xFFF) == organ) return true; }
            return false;
        }

        /// <summary>
        /// Data mode (option C): a tissue's glue to the organs it lies on (the blocks it shares with them) let go where a
        /// stroke passes: the shared blocks that hold its particles and whose centre (of those particles) at rest lies
        /// within radius of the segment (world, at rest) break into their parts, as the bed's bands do for an old body. A
        /// block shared with another data tissue lets go of that one too. Returns the blocks broken.
        /// </summary>
        public int ReleaseGlueAlong(WorldTissue tissue, Vector3 restA, Vector3 restB, float radius, bool exclusive = false)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || !_dataMode || organ < 0 || _regBand == null || _regOn == null) return 0;
            int broke = 0; float r2 = radius * radius;
            Vector3 ab = restB - restA;
            foreach (int r in _crossRegs)
            {
                if (!GlueBlockAlong(r, organ, restA, ab, r2, exclusive)) continue;
                _regOn[r] = 0; broke++;
                for (int part = 0; part < 2; part++) { int alt = _regAltA[2 * r + part]; if (alt >= 0) _regOn[alt] = 1; }
            }
            if (broke > 0) { _gRegOn.SetData(_regOn); _glueBroken += broke; }
            return broke;
        }

        /// <summary>A glue block still on that holds the tissue's particles and whose centre (of those particles, at rest) lies within sqrt(r2) of the segment from restA along ab.</summary>
        bool GlueBlockAlong(int r, int organ, Vector3 restA, Vector3 ab, float r2, bool exclusive = false)
        {
            if (_regBand[r] < 0 || _regOn[r] == 0) return false;
            Vector3 c = Vector3.zero; int cnt = 0;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[r * 64 + q];
                if (a < 0) continue;
                if (((_info[a] >> 16) & 0xFFF) == organ) { c += _rest[a]; cnt++; }
                else if (exclusive && IsDataParticle(a)) return false;      // glue shared with another data tissue is that tissue's to release (its dissect_off)
            }
            if (cnt == 0) return false;
            c /= cnt;
            float u = Mathf.Clamp01(Vector3.Dot(c - restA, ab) / Mathf.Max(1e-12f, ab.sqrMagnitude));
            return (restA + ab * u - c).sqrMagnitude <= r2;
        }

        /// <summary>The glue blocks still on within radius of the segment (the set ReleaseBedOwn would let go there: blocks with no other data tissue's particles); nothing changes.</summary>
        public int GlueLeftAlong(WorldTissue tissue, Vector3 restA, Vector3 restB, float radius)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || !_dataMode || organ < 0 || _regBand == null || _regOn == null) return 0;
            int left = 0; float r2 = radius * radius; Vector3 ab = restB - restA;
            foreach (int r in _crossRegs) if (GlueBlockAlong(r, organ, restA, ab, r2, true)) left++;
            return left;
        }

        /// <summary>As the segment's, over a polyline (rest, world): each block counted once.</summary>
        public int GlueLeftAlong(WorldTissue tissue, Vector3[] restLine, float radius)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || !_dataMode || organ < 0 || _regBand == null || _regOn == null || restLine == null || restLine.Length == 0) return 0;
            int left = 0; float r2 = radius * radius;
            foreach (int r in _crossRegs)
                for (int k = 0; k < Mathf.Max(1, restLine.Length - 1); k++)
                {
                    Vector3 b = restLine.Length > 1 ? restLine[k + 1] : restLine[0];
                    if (GlueBlockAlong(r, organ, restLine[k], b - restLine[k], r2, true)) { left++; break; }
                }
            return left;
        }
        int _glueBroken;

        // ---- the joins of a sheet to another data tissue (a narrow sheet's seam of kind "join")

        /// <summary>A block still on that holds particles of both tissues (the sheet's, not loose, and the other's) whose centre of the sheet's particles at rest lies within sqrt(r2) of the segment.</summary>
        bool JoinBlockAlong(int r, int organ, int other, Vector3 restA, Vector3 ab, float r2)
        {
            if (_regOn[r] == 0) return false;
            Vector3 c = Vector3.zero; int cnt = 0; bool hasOther = false;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[r * 64 + q]; if (a < 0) continue;
                int ob = (_info[a] >> 16) & 0xFFF;
                if (ob == organ) { if ((_info[a] & Loose) == 0) { c += _rest[a]; cnt++; } }
                else if (ob == other) hasOther = true;
            }
            if (cnt == 0 || !hasOther) return false;
            c /= cnt;
            float u = Mathf.Clamp01(Vector3.Dot(c - restA, ab) / Mathf.Max(1e-12f, ab.sqrMagnitude));
            return (restA + ab * u - c).sqrMagnitude <= r2;
        }

        /// <summary>The block that holds the sheet's particles now in place of region r: r itself while on; when r is off (its glue let go) its data part (alt 0) if on; else -1.</summary>
        int JoinEffective(int r)
        {
            if (_regOn[r] != 0) return r;
            int alt = _regAltA[2 * r];
            return alt >= 0 && _regOn[alt] != 0 ? alt : -1;
        }

        /// <summary>A block e (on) that holds particles of both tissues, the sheet's not loose.</summary>
        bool JoinBoth(int e, int organ, int other)
        {
            bool s = false, o = false;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[e * 64 + q]; if (a < 0) continue;
                int ob = (_info[a] >> 16) & 0xFFF;
                if (ob == organ) { if ((_info[a] & Loose) == 0) s = true; } else if (ob == other) o = true;
            }
            return s && o;
        }

        /// <summary>All the sheet's joins to the other tissue still on, over the whole sheet (blocks holding both, each once; an off block counts by its data part).</summary>
        public int JoinsLeftAll(WorldTissue sheet, WorldTissue other)
        {
            int organ = LiveOrgan(sheet), oo = LiveOrgan(other);
            if (!_built || !_dataMode || organ < 0 || oo < 0 || _organNodes[organ] == null || _regOn == null) return 0;
            int left = 0;
            foreach (int r in SheetBlocks(organ)) { int e = JoinEffective(r); if (e >= 0 && JoinBoth(e, organ, oo)) left++; }
            return left;
        }

        /// <summary>The blocks that hold the sheet's particles (each once): where its joins to others can be.</summary>
        List<int> SheetBlocks(int organ)
        {
            var seen = new HashSet<int>(); var list = new List<int>();
            foreach (int a in _organNodes[organ])
            {
                if ((_info[a] & Loose) != 0) continue;
                for (int sl = 0; sl < NR; sl++) { int r = _nodeRegA[NR * a + sl]; if (r >= 0 && seen.Add(r)) list.Add(r); }
            }
            return list;
        }

        /// <summary>Takes the organ's particles out of region reg (their slot in it too), refits the block and marks it dirty (as the cut does).</summary>
        void TakeSheetOut(int reg, int organ, List<int> touched)
        {
            bool any = false;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[reg * 64 + q];
                if (a < 0 || ((_info[a] >> 16) & 0xFFF) != organ) continue;
                _regNodesA[reg * 64 + q] = -1; touched.Add(a); any = true;
                for (int sl = 0; sl < NR; sl++) if (_nodeRegA[NR * a + sl] == reg) { _nodeRegA[NR * a + sl] = -1; _dirtyNodes.Add(a); }
            }
            if (!any) return;
            Vector3 mean = Vector3.zero; int left = 0;
            for (int q = 0; q < 64; q++) { int a = _regNodesA[reg * 64 + q]; if (a >= 0) { mean += _rest[a]; left++; } }
            if (left > 0) mean /= left;
            float3x3 aqq = float3x3.zero;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[reg * 64 + q]; if (a < 0) continue;
                float3 d = _rest[a] - mean;
                aqq += new float3x3(d * d.x, d * d.y, d * d.z);
            }
            _regRestMeanA[reg] = mean; _regMassA[reg] = Mathf.Max(1, left); _regInvAqqA[reg] = PseudoInverse(aqq);
            _dirtyRegions.Add(reg);
        }

        /// <summary>The joins of the sheet to the other tissue still on along a polyline (rest, world): blocks holding both, each once. Nothing changes.</summary>
        public int JoinsLeftAlong(WorldTissue sheet, WorldTissue other, Vector3[] restLine, float radius)
        {
            int organ = LiveOrgan(sheet), oo = LiveOrgan(other);
            if (!_built || !_dataMode || organ < 0 || oo < 0 || _organNodes[organ] == null || restLine == null || restLine.Length == 0 || _regOn == null) return 0;
            int left = 0; float r2 = radius * radius;
            foreach (int r in SheetBlocks(organ))
            {
                int e = JoinEffective(r); if (e < 0) continue;
                for (int k = 0; k < Mathf.Max(1, restLine.Length - 1); k++)
                {
                    Vector3 b = restLine.Length > 1 ? restLine[k + 1] : restLine[0];
                    if (JoinBlockAlong(e, organ, oo, restLine[k], b - restLine[k], r2)) { left++; break; }
                }
            }
            return left;
        }

        /// <summary>
        /// Lets go of the sheet's joins to the other data tissue along a polyline (rest, world): in each block that holds both and whose centre
        /// of the sheet's particles lies within radius of it, the sheet's particles leave the block (as a cut's sweep takes a tissue's particles
        /// out of a block), the block is refitted and flushed. A sheet particle left in no block is a sliver taken away (loose, as after a cut);
        /// slivers gets their number. The sheet's other blocks (its glue to its far organ) stay. Returns the blocks let go.
        /// </summary>
        public int ReleaseJoinsAlong(WorldTissue sheet, WorldTissue other, Vector3[] restLine, float radius, out int slivers)
        {
            slivers = 0;
            int organ = LiveOrgan(sheet), oo = LiveOrgan(other);
            if (!_built || !_dataMode || organ < 0 || oo < 0 || _organNodes[organ] == null || restLine == null || restLine.Length < 2 || _regOn == null) return 0;
            float r2 = radius * radius; int broke = 0;
            var touched = new List<int>();
            foreach (int r in SheetBlocks(organ))
            {
                int e = JoinEffective(r); if (e < 0) continue;
                bool hit = false;
                for (int k = 0; k + 1 < restLine.Length && !hit; k++) hit = JoinBlockAlong(e, organ, oo, restLine[k], restLine[k + 1] - restLine[k], r2);
                if (!hit) continue;
                // the cut takes a tissue out of a block's alt parts too: dissect_off turns the block off and an alt on later, which would bring the join back
                TakeSheetOut(r, organ, touched);
                for (int part = 0; part < 2; part++) { int alt = _regAltA[2 * r + part]; if (alt >= 0) TakeSheetOut(alt, organ, touched); }
                broke++;
            }
            if (broke == 0) return 0;
            foreach (int a in touched)
            {
                if ((_info[a] & Loose) != 0) continue;
                bool any = false;
                for (int sl = 0; sl < NR && !any; sl++) any = _nodeRegA[NR * a + sl] >= 0;
                if (!any) { _info[a] |= Loose; _dirtyInfo.Add(a); _cutLoose++; slivers++; }
            }
            if (_sweeps.Count == 0 && !_cutReading) FlushCut();        // else the cut path flushes these dirty lists with its own
            return broke;
        }

        /// <summary>The glue blocks still on that hold only this data tissue's particles and static organs' (not another data tissue's: that one releases those).</summary>
        public int GlueLeftOwn(WorldTissue tissue)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || !_dataMode || organ < 0 || _regOn == null) return 0;
            int left = 0;
            foreach (int r in _crossRegs)
            {
                if (_regOn[r] == 0 || !BlockHolds(r, organ)) continue;
                bool shared = false;
                for (int q = 0; q < 64 && !shared; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0 && ((_info[a] >> 16) & 0xFFF) != organ && IsDataParticle(a)) shared = true; }
                if (!shared) left++;
            }
            return left;
        }

        /// <summary>The glue blocks still on that hold a data tissue's particles (what ReleaseGlueAlong has not yet let go).</summary>
        public int GlueLeft(WorldTissue tissue)
        {
            int organ = LiveOrgan(tissue);
            if (!_built || !_dataMode || organ < 0 || _regOn == null) return 0;
            int left = 0;
            foreach (int r in _crossRegs) if (_regOn[r] != 0 && BlockHolds(r, organ)) left++;
            return left;
        }

        /// <summary>
        /// The glue still on under a data tissue's specimen: its own pieces (joined through its own blocks, as DataBagStays
        /// walks them) minus the stump. A piece is the stump when it holds a pinned particle or, with hasStump, the
        /// particle nearest stumpRest (world, at rest; a tube with a free root held only by its bed glue). Counts the
        /// glue blocks still on that hold a particle of a specimen piece. specimenPieces gets the pieces left; 0 means
        /// nothing here is a specimen. With no stump named this is the tissue's GlueLeft in its unpinned pieces.
        /// </summary>
        public int SpecimenGlue(WorldTissue tissue, bool hasStump, Vector3 stumpRest, out int specimenPieces)
        {
            specimenPieces = 0;
            int organ = LiveOrgan(tissue);
            if (!_built || !_dataMode || organ < 0 || _regOn == null || _organNodes == null || _organNodes[organ] == null) return 0;
            int stumpNode = -1;
            if (hasStump)
            {
                float bd = float.MaxValue;
                foreach (int a in _organNodes[organ])
                {
                    if ((_info[a] & Loose) != 0) continue;
                    float d = (_rest[a] - stumpRest).sqrMagnitude;
                    if (d < bd) { bd = d; stumpNode = a; }
                }
            }
            BeginSeen();
            _stamp++;
            int pm = 0;
            Func<int, bool> mine = b => ((_info[b] >> 16) & 0xFFF) == organ;
            var specimen = new HashSet<int>();
            foreach (int a in _organNodes[organ])
            {
                if (_seenA[a] == _seenMark || (_info[a] & Loose) != 0) continue;
                _floodQ.Clear();
                FloodCore(a, _regNodesA, _nodeRegA, _regOn, _regAltA, _info, NR, _seenA, _seenMark, _regStamp, _stamp, mine, false, _floodQ, ref pm, out bool held);
                if (!held && stumpNode >= 0 && _floodQ.Contains(stumpNode)) held = true;
                if (held) continue;
                specimenPieces++;
                foreach (int q in _floodQ) specimen.Add(q);
            }
            if (specimenPieces == 0) return 0;
            int left = 0;
            foreach (int r in _crossRegs)
            {
                if (_regOn[r] == 0) continue;
                for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0 && specimen.Contains(a)) { left++; break; } }
            }
            return left;
        }

        // ------------------------------------------------------------------ build checks

        /// <summary>
        /// Data mode, at the build: the world needs one main tissue (organ 0). None marked: the first thin-less one is it
        /// (else the first); several: the first by name keeps it. Any active old soft body in the scene (the world
        /// claims none in data mode) would be a second representation of tissue the world holds. Each is an error in the log; the build goes on with the
        /// choice made, the same one every time. data is sorted main first, then by name.
        /// </summary>
        void DataBuildChecks(List<WorldTissue> data)
        {
            int mains = 0;
            foreach (WorldTissue t in data) if (t.Main) mains++;
            if (mains == 0)
            {
                WorldTissue pick = data.Find(t => !t.Fine) ?? data[0];
                Debug.LogError("[Surgeo] Dissect world: no data tissue is marked Main; '" + pick.name + "' is the main one (the first that is not fine, else the first).");
                pick.Main = true;
                data.Remove(pick); data.Insert(0, pick);
            }
            else if (mains > 1)
            {
                Debug.LogError("[Surgeo] Dissect world: " + mains + " data tissues are marked Main; '" + data[0].name + "' (first by name) keeps it.");
                for (int i = 1; i < data.Count; i++) data[i].Main = false;
            }
            // in data mode the world claims no old body: any active one is a second representation of tissue the world holds
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                if (b.isActiveAndEnabled)
                    Debug.LogError("[Surgeo] Dissect world: the old soft body '" + b.name + "' is active in a scene of data tissues; the world claims no old body in data mode, so it would be a second representation. Take it out of the scene.");
        }
    }
}
