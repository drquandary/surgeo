using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A tissue of the particle world made from data alone (option C): a closed rest mesh (an organ, a tube's wall, a
    /// thickened sheet) on this object's MeshFilter, in its place in the patient. With any of these in the scene the
    /// dissect world builds from them and needs no old soft body: each is a body of the world (group 1) whose particles
    /// fill its mesh (the thin ones on the fine lattice), whose vertices ride in the lattice as its surface points, drawn
    /// by the world's splats (this object's renderer only gives their materials). The main one is the world's organ 0,
    /// the one the others hang on; touching tissues share blocks (they hold to each other until a cut parts them).
    /// </summary>
    [RequireComponent(typeof(MeshFilter))]
    public sealed class WorldTissue : MonoBehaviour, ITissue
    {
        [Tooltip("The structure's name in its case (anatomy.json): how the plan finds it.")]
        public string TissueName = "";
        [Tooltip("The world's main tissue (organ 0): the specimen the others hang on.")]
        public bool Main;
        [Tooltip("Thin (a tube's wall, a sheet): on the world's fine lattice (-surgeo-dissect-world-fine).")]
        public bool Fine;
        [Tooltip("What the builder made it as: organ, tube or sheet. The world fills the fine lattice in the order tube, sheet, then the rest, so a sheet lying on a tube leaves the rod whole.")]
        public string Kind = "";
        [Tooltip("Where it goes on into the patient (world, as built): its particles within PinRadius of these are pinned there (a vessel's root, a ligament's far edge), as the old rest supports and rim pins held them.")]
        public Vector3[] Pinned = new Vector3[0];
        public float PinRadius = 0.003f;

        [Tooltip("From the builder: the static organs this tissue is truly attached to (FJ ids, matched exactly against a static organ's leading FJ token; CT parts by their name up to \"(CT\"). A tube or a sheet (Kind) is glued only to these, else it only collides with an organ it lies on; an organ with none keeps the case's bed.")]
        public string[] Bed = new string[0];
        [Tooltip("True when the builder wrote Bed (a scene built before per-structure beds has it false: the world then glues the tissue to everything it touches).")]
        public bool BedSet;
        [Tooltip("When above 0 (m): a tube attached only at its end is glued to its Bed organ only where it lies within this of the organ's particles (the appendix's base, not its length).")]
        public float GlueReach;
        [Tooltip("From the builder: the structures (TissueName) this tissue is joined to: a tube's EndAt, a sheet's Of and the tissues of its seams. Two data tissues share blocks only where one names the other (and only near the junction); when no tissue names any, the world infers it from where a tube ends and what a sheet touches.")]
        public string[] JoinedTo = new string[0];

        [Tooltip("Optional, from the builder: the structure's centre line (world, at rest). When set, the plan uses it in place of the line it fits from the points (a folded slab or a tortuous tube has bin means off the tissue).")]
        public Vector3[] Line = new Vector3[0];
        [Tooltip("Optional: a sheet's lines across it (world, at rest), serialized flat: LinesFlat holds the points of every line one after another, LineCounts the number of points of each.")]
        public Vector3[] LinesFlat = new Vector3[0];
        public int[] LineCounts = new int[0];
        [Tooltip("Optional, from the builder: each line point's frame, 3 Vector3 per point (world, unit, orthonormal): [3i] along the line (the sheet's run), [3i+1] across it (from Of's side to the far part's), [3i+2] the normal (cross(across, along): the slab's grid-normal side). The points are those of LinesFlat in its order when LinesFlat is set (a sheet's Line is line number rows/2 of them, LineCounts index rows/2, the grid's middle row; its frames start after the points of the lines before it), else those of Line (a tube: along is the tangent, across and normal are any perpendicular pair). Empty when the builder gave none.")]
        public Vector3[] LineFrames = new Vector3[0];
        [Tooltip("Optional, from the builder: the structures this sheet lies on (its grid within 1.5 mm of their mesh), whether or not a seam line could be run. The scissors' cut of a tube also parts the sheets that touch it.")]
        public string[] Touches = new string[0];
        [Tooltip("Optional, from the builder: a sheet's seam lines (world, at rest), one per tissue it touches, named seam_<structure>, serialized flat as the lines are: SeamFlat holds every line's points, SeamCounts their numbers, SeamNames the names. Each runs along the boundary of where the sheet lies on that tissue, 1 to 2 mm on the free side.")]
        public string[] SeamNames = new string[0];
        [Tooltip("Optional, from the builder: per seam (as SeamNames), how it was placed: free-side (on the free side of where the sheet lies on that tissue) or far-edge (the sheet lies wholly on the tissue: the seam runs along the far, pinned edge, set in from the pins).")]
        public string[] SeamKinds = new string[0];
        [Tooltip("From the builder: a sheet too narrow for a join zone, a cut and a pin zone (under 90% of its columns reach the minimum free width). It has no pins; its far side is glued to its far part (Bed); dividing it releases that glue along a line. All its seams and lines are kind glue.")]
        public bool Narrow;
        [Tooltip("From the case (CutAcross, a sheet only): the divide of a tube this sheet touches cuts it across its full width at that share, not only inside the tube's square. Off: as before.")]
        public bool CutAcross;
        [Tooltip("Optional, from the builder: how each line of AllLines() divides, one entry per line in LinesFlat / LineCounts order: glue (a Narrow sheet: release the glue along it) or free (cut the sheet along it).")]
        public string[] LineKinds = new string[0];
        public Vector3[] SeamFlat = new Vector3[0];
        public int[] SeamCounts = new int[0];

        /// <summary>How near (m) a sheet's particle must lie to another tissue's to be joined to it: the marking reach, 1.5 mm, and half the fine lattice's spacing fineH. The builder measures it from the slab's two faces and places a seam this plus 0.5 mm off the tissue.</summary>
        public static float SheetJoinReach(float fineH) => 0.0015f + 0.5f * fineH;

        /// <summary>A seam line by name (world, at rest); null when the sheet has none of that name.</summary>
        public Vector3[] SeamLine(string name)
        {
            if (SeamNames == null || SeamCounts == null || SeamFlat == null) return null;
            int at = 0;
            for (int i = 0; i < SeamNames.Length && i < SeamCounts.Length; i++)
            {
                int c = SeamCounts[i];
                if (c < 0 || at + c > SeamFlat.Length) return null;
                if (SeamNames[i] == name) { var l = new Vector3[c]; System.Array.Copy(SeamFlat, at, l, 0, c); return l; }
                at += c;
            }
            return null;
        }
        /// <summary>A sheet's lines (world, at rest) set in code; when empty, AllLines reads LinesFlat and LineCounts.</summary>
        [System.NonSerialized] public List<Vector3[]> Lines = new List<Vector3[]>();

        /// <summary>The lines set in code, else those of the flat arrays (empty when the builder gave none).</summary>
        public List<Vector3[]> AllLines()
        {
            if (Lines != null && Lines.Count > 0) return Lines;
            var r = new List<Vector3[]>();
            if (LinesFlat == null || LineCounts == null) return r;
            int at = 0;
            foreach (int c in LineCounts)
            {
                if (c < 0 || at + c > LinesFlat.Length) break;
                var l = new Vector3[c];
                System.Array.Copy(LinesFlat, at, l, 0, c);
                r.Add(l); at += c;
            }
            return r;
        }

        /// <summary>Every enabled one, in the order they were enabled.</summary>
        public static readonly List<WorldTissue> All = new List<WorldTissue>();
        void OnEnable() { if (!All.Contains(this)) All.Add(this); }
        void OnDisable()
        {
            All.Remove(this);
            if (_skin != null) Destroy(_skin);
            _skin = null;
            _skinSerial = -1;
        }

        // Uncut data tissues only. Use embedded surface readbacks, never the
        // original rest renderer. A continuous bridge over a cut would be wrong.
        static readonly bool DrawSkin = SurgeoCommandLine.RawValue("-surgeo-body-skin") == "1"
            && string.IsNullOrEmpty(SurgeoCommandLine.RawValue("-surgeo-hollow-probe"));
        Mesh _skin;
        MeshRenderer _skinSource;
        Material[] _skinMaterials;
        Vector3[] _skinPoints;
        int _skinSerial = -1;
        internal bool SkinCut;

        void LateUpdate()
        {
            if (!DrawSkin || !Ready || SkinCut || Gone != null || DissectWorld.ProbeHideDraw
                || DissectWorld.Instance.StepNow - ReadStep > 2) return;
            if (_skin == null)
            {
                Mesh src = GetComponent<MeshFilter>().sharedMesh;
                _skinSource = GetComponent<MeshRenderer>();
                if (src == null || !src.isReadable || _skinSource == null || src.vertexCount != Current.Length) return;
                _skin = Instantiate(src);
                _skin.MarkDynamic();
                _skinPoints = new Vector3[Current.Length];
                _skinMaterials = _skinSource.sharedMaterials;
            }
            if (_skinSource == null || !_skinSource.enabled || _skinPoints.Length != Current.Length) return;
            if (_skinSerial != ReadSerial)
            {
                Matrix4x4 m = transform.worldToLocalMatrix;
                for (int i = 0; i < Current.Length; ++i)
                    _skinPoints[i] = m.MultiplyPoint3x4(Current[i]);
                _skin.vertices = _skinPoints;
                _skin.RecalculateNormals();
                _skin.RecalculateBounds();
                _skinSerial = ReadSerial;
            }
            for (int i = 0; i < _skin.subMeshCount && i < _skinMaterials.Length; ++i)
                if (_skinMaterials[i] != null)
                    Graphics.DrawMesh(_skin, transform.localToWorldMatrix, _skinMaterials[i], gameObject.layer,
                        null, i, null, UnityEngine.Rendering.ShadowCastingMode.Off, true);
        }

        // set by the dissect world
        internal int Organ = -1;
        internal Vector3[] Rest = new Vector3[0], Current = new Vector3[0];
        internal bool Built, Read;
        /// <summary>Counts the readbacks the world applied that wrote this tissue's points (a reader tells a fresh Current from the last one).</summary>
        [System.NonSerialized] public int ReadSerial;
        /// <summary>The physics step the last readback's data is from (a reader's time base: the readback's lag varies).</summary>
        [System.NonSerialized] public int ReadStep;
        internal bool[] Gone;
        public bool IsGone(int i) => Gone != null && i >= 0 && i < Gone.Length && Gone[i];

        string ITissue.TissueName => TissueName;
        public bool Ready => Built && Read && DissectWorld.Instance != null;
        public int PointCount { get { EnsureRest(); return Rest.Length; } }
        public Vector3 RestPoint(int i) { EnsureRest(); return Rest[i]; }

        /// <summary>Before the world has built, its rest points from its own mesh where it is now (the plan may bind it first).</summary>
        void EnsureRest()
        {
            if (Built || Rest.Length > 0) return;
            MeshFilter f = GetComponent<MeshFilter>();
            if (f == null || f.sharedMesh == null || !f.sharedMesh.isReadable) return;
            Vector3[] v = f.sharedMesh.vertices;
            Rest = new Vector3[v.Length];
            for (int i = 0; i < v.Length; i++) Rest[i] = transform.TransformPoint(v[i]);
            Current = (Vector3[])Rest.Clone();
        }
        public Vector3 PointNow(int i) { EnsureRest(); return Read ? Current[i] : Rest[i]; }

        public Vector3 Now(Vector3 restWorld, float radius)
        {
            float r2 = radius * radius;
            Vector3 sum = Vector3.zero; int n = 0;
            for (int i = 0; i < Rest.Length; i++)
            {
                if ((Rest[i] - restWorld).sqrMagnitude > r2) continue;
                sum += PointNow(i) - Rest[i]; n++;
            }
            if (n == 0)
            {
                // none within the radius: the nearest point's move
                int best = -1; float bd = float.MaxValue;
                for (int i = 0; i < Rest.Length; i++) { float d = (Rest[i] - restWorld).sqrMagnitude; if (d < bd) { bd = d; best = i; } }
                return best >= 0 ? restWorld + (PointNow(best) - Rest[best]) : restWorld;
            }
            return restWorld + sum / n;
        }

        /// <summary>
        /// The surface points a clip squeezes: the slab rule of the world's clip (ClipPick: within half of the axis, and reach of the
        /// centre across it), taken from where the points are now, gone ones left out. A slab holding fewer than three points (the mesh
        /// is sparser than the particles) is widened up to twice, so a vessel's clip follows the same stretch of its wall.
        /// </summary>
        public int[] SlabGroup(Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach)
        {
            Vector3 ax = axis.normalized, sq = Vector3.ProjectOnPlane(squeeze, ax).normalized;
            var list = new List<int>();
            for (int pass = 0; pass < 3; pass++)
            {
                list.Clear();
                float h = half * (1 << pass), rr = reach * reach;
                for (int i = 0; i < Rest.Length; i++)
                {
                    if (IsGone(i)) continue;
                    Vector3 d = PointNow(i) - centre;
                    float u = Vector3.Dot(d, ax);
                    if (Mathf.Abs(u) > h) continue;
                    float w = Vector3.Dot(d, sq);
                    Vector3 v = d - u * ax - w * sq;
                    if (v.sqrMagnitude + w * w > rr) continue;
                    list.Add(i);
                }
                if (list.Count >= 3) break;
            }
            return list.ToArray();
        }

        /// <summary>The mean move of a group's points (not gone) from the places given; false when none is left.</summary>
        public bool GroupMove(int[] group, Vector3[] from, out Vector3 move)
        {
            Vector3 sum = Vector3.zero; int n = 0;
            for (int k = 0; k < group.Length; k++)
            {
                int i = group[k];
                if (IsGone(i)) continue;
                sum += PointNow(i) - from[k]; n++;
            }
            move = n > 0 ? sum / n : Vector3.zero;
            return n > 0;
        }

        DissectWorld W => DissectWorld.Instance;
        public bool Grasp(Vector3 at, float reach, int owner, Transform follow) => W != null && W.Grasp(this, at, reach, owner, follow);
        public void Release(int owner) { if (W != null) W.LetGo(owner); }
        public bool Clip(Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach) => W != null && W.Clip(this, centre, axis, squeeze, half, reach);
        public void Cut(Vector3 base0, Vector3 tip0, Vector3 base1, Vector3 tip1) { if (W != null) W.Cut(this, base0, tip0, base1, tip1); }
        public bool Cutting => W != null && W.CutPending;
        public int Pieces(List<int> sizes = null) => W != null ? W.TissuePieces(this, sizes) : 0;
        public int PiecePoints(int minSize, List<int> sizes, List<List<Vector3>> points) => W != null ? W.TissuePiecePoints(this, minSize, sizes, points) : 0;
        public int Bag(int owner, Transform pouch) => W != null ? W.BagTissue(this, owner, pouch) : 0;
        public void TakeOut() { if (W != null) W.SpecimenOut(); }
        public int ReleaseBed(Vector3 restA, Vector3 restB, float radius) => W != null ? W.ReleaseGlueAlong(this, restA, restB, radius) : 0;
        public int GlueLeft() => W != null ? W.GlueLeft(this) : 0;
        public int GlueLeftAlong(Vector3 restA, Vector3 restB, float radius) => W != null ? W.GlueLeftAlong(this, restA, restB, radius) : 0;
        public int GlueLeftAlong(Vector3[] restLine, float radius) => W != null ? W.GlueLeftAlong(this, restLine, radius) : 0;
        public int ReleaseBedOwn(Vector3 restA, Vector3 restB, float radius) => W != null ? W.ReleaseGlueAlong(this, restA, restB, radius, true) : 0;
        public int GlueLeftOwn() => W != null ? W.GlueLeftOwn(this) : 0;
        public int JoinsLeft(ITissue other) => W != null && other is WorldTissue o ? W.JoinsLeftAll(this, o) : 0;
        public int JoinsLeft(ITissue other, Vector3[] restLine, float radius) => W != null && other is WorldTissue o ? W.JoinsLeftAlong(this, o, restLine, radius) : 0;
        public int ReleaseJoins(ITissue other, Vector3[] restLine, float radius, out int slivers) { slivers = 0; return W != null && other is WorldTissue o ? W.ReleaseJoinsAlong(this, o, restLine, radius, out slivers) : 0; }
        public int SpecimenGlue(bool hasStump, Vector3 stumpRest, out int specimenPieces) { specimenPieces = 0; return W != null ? W.SpecimenGlue(this, hasStump, stumpRest, out specimenPieces) : 0; }
        public int BagTears(List<KeyValuePair<string, int>> perTissue, out int joins) { joins = 0; perTissue?.Clear(); return W != null ? W.BagTears(this, perTissue, out joins) : 0; }
    }
}
