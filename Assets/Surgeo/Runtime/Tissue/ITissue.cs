using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A tissue the surgeon works on, as the particle world holds it (option C, 2026-11-20): its surface points at rest and
    /// now, and what instruments do to it. The clean path's surgeon (the plan runner, the data surgeon, the probes) talks
    /// to tissue only through this, never to the old soft bodies (SoftBodyObject, SoftBodyState, LayeredTissueBody,
    /// CuttableObject), so one representation holds the tissue: the world's particles. Tools/Regress/boundary_check.py
    /// keeps the clean path's files off the old classes.
    /// </summary>
    public interface ITissue
    {
        /// <summary>The structure's name in its case (anatomy.json).</summary>
        string TissueName { get; }

        /// <summary>True once the world holds it (built, its points read back at least once).</summary>
        bool Ready { get; }

        /// <summary>Its surface points (its rest mesh's vertices): at rest (world, as built) and now (from the particles).</summary>
        int PointCount { get; }
        Vector3 RestPoint(int i);
        Vector3 PointNow(int i);

        /// <summary>Where the tissue that lay near a rest point (world) is now: the point plus the mean move of its surface
        /// points within radius of it at rest. A point past the tissue's edge stays past it.</summary>
        Vector3 Now(Vector3 restWorld, float radius);

        /// <summary>The jaws take its particles within reach (m) of a point (world), held in the jaws' frame (follow) until
        /// Release(owner). False when the world cannot (all holds used, not built).</summary>
        bool Grasp(Vector3 at, float reach, int owner, Transform follow);

        /// <summary>The owner's jaws let go of whatever they hold (of any tissue).</summary>
        void Release(int owner);

        /// <summary>A clip across it: its particles in a slab (half its width along the axis) within reach of the centre,
        /// held squeezed flat along squeeze from the next step.</summary>
        bool Clip(Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach);

        /// <summary>One blade sweep through it: the quad the blade's edge swept from (base0, tip0) to (base1, tip1), world.</summary>
        void Cut(Vector3 base0, Vector3 tip0, Vector3 base1, Vector3 tip1);

        /// <summary>True while sweeps given to Cut are not yet applied (the world applies them a few steps later).</summary>
        bool Cutting { get; }

        /// <summary>The pieces its particles are in, joined through the blocks that still hold them (largest first by size
        /// into sizes when given). A piece holding a pinned particle (where the tissue goes on into the patient) is a
        /// negative size there; the count returned is the number of pieces either way. 0 when not built.</summary>
        int Pieces(List<int> sizes = null);

        /// <summary>The pieces of Pieces with at least minSize particles: each one's size (negative when it holds a pinned
        /// particle) into sizes and its particles' rest places (world) into points, largest first. Returns the pieces in all.</summary>
        int PiecePoints(int minSize, List<int> sizes, List<List<Vector3>> points);

        /// <summary>It and what is still joined to it through the world's blocks (the specimen: an organ with the pieces of
        /// the tubes and sheets not yet cut from it) go into the bag: held by the pouch (owner, follow) and left out of
        /// the other tissue's way. Returns the particles bagged.</summary>
        int Bag(int owner, Transform pouch);

        /// <summary>The bagged specimen is out of the body: its particles are taken away (not drawn, not met).</summary>
        void TakeOut();

        /// <summary>True for a surface point that went with the specimen into the bag (its particles all bagged): the checks
        /// leave it out, as they leave out what the old bag held.</summary>
        bool IsGone(int i);

        /// <summary>Its glue to the organ it lies on (its bed) let go where a stroke passes: within radius of the segment
        /// between two rest points (world). Works for any data tissue. Returns the joins broken (0 when it has no bed).</summary>
        int ReleaseBed(Vector3 restA, Vector3 restB, float radius);

        /// <summary>The joins to what it lies on still holding (its glue blocks not yet broken by ReleaseBed). 0 when it has
        /// none or the world is not built.</summary>
        int GlueLeft();

        /// <summary>The glue blocks still on within radius of the segment between two rest points (world) that ReleaseBedOwn would let go (not those shared with another data tissue). Nothing changes.</summary>
        int GlueLeftAlong(Vector3 restA, Vector3 restB, float radius);

        /// <summary>As the segment's, over a polyline of rest points: each block counted once.</summary>
        int GlueLeftAlong(Vector3[] restLine, float radius);

        /// <summary>As ReleaseBed, but the glue shared with another data tissue stays (that tissue releases it).</summary>
        int ReleaseBedOwn(Vector3 restA, Vector3 restB, float radius);

        /// <summary>The glue blocks still on that hold only this tissue's particles and static organs' (not another data tissue's).</summary>
        int GlueLeftOwn();

        /// <summary>The joins to another data tissue still on along a polyline of rest points (world): blocks holding both, each once.</summary>
        int JoinsLeft(ITissue other, Vector3[] restLine, float radius);

        /// <summary>All its joins to another data tissue still on, over the whole tissue (not only along a line).</summary>
        int JoinsLeft(ITissue other);

        /// <summary>Lets go of its joins to another data tissue along a polyline of rest points (world): its particles leave those blocks (the cut's way);
        /// slivers left in no block are taken away and counted. Returns the blocks let go.</summary>
        int ReleaseJoins(ITissue other, Vector3[] restLine, float radius, out int slivers);

        /// <summary>The glue still on under its specimen: its pieces minus the stump (a piece holding a pinned particle, or,
        /// with hasStump, the particle nearest stumpRest: world, at rest). specimenPieces is how many pieces are left
        /// (0: no specimen). Without a stump it is GlueLeft over its unpinned pieces.</summary>
        int SpecimenGlue(bool hasStump, Vector3 stumpRest, out int specimenPieces);

        /// <summary>Dry run of Bag (nothing changes): the blocks the bag would part between the specimen and tissue that stays,
        /// by the bag's own marking and test. perTissue gets (name, blocks) for each staying tissue, largest first; joins the
        /// blocks that hold the specimen and anything that stays. Returns the tears; 0 when not built.</summary>
        int BagTears(List<KeyValuePair<string, int>> perTissue, out int joins);
    }
}
