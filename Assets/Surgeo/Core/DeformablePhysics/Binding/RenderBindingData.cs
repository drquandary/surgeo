using System;

namespace Surgeo.Core.Deformable
{
    public enum BindingKind : byte
    {
        /// <summary>Barycentric on a simulation surface triangle plus offset along the triangle normal.</summary>
        Triangle = 0,
        /// <summary>Barycentric inside a tetrahedron (interior render vertices of volume bodies).</summary>
        Tetrahedron = 1,
        /// <summary>Weighted blend of the nearest particles (fallback for vertices far from the surface).</summary>
        NearestParticles = 2,
        /// <summary>Not bound: keeps its source position (for example a rigid or ignored submesh).</summary>
        Unbound = 3
    }

    /// <summary>
    /// Relationship of one render vertex to the simulation geometry. Computed once during preprocessing,
    /// applied every frame. For Triangle: Element is the simulation surface triangle, Weights.xyz are
    /// barycentric coordinates, Offset is the signed distance along the interpolated normal.
    /// For Tetrahedron: Element is the tet index and Weights + W4 are the four barycentric weights.
    /// For NearestParticles: Element is the first particle and Element2/Element3 the others, Weights the blend.
    /// </summary>
    [Serializable]
    public struct RenderBindingEntry
    {
        public BindingKind Kind;
        public int Element;
        public int Element2;
        public int Element3;
        public Vec3 Weights;
        public float W4;
        public float Offset;
    }

    /// <summary>Cached mapping from render vertices to simulation elements.</summary>
    [Serializable]
    public class RenderBindingData
    {
        public RenderBindingEntry[] Entries = Array.Empty<RenderBindingEntry>();
        /// <summary>Copy of the tetrahedra used for Tetrahedron bindings (4 ints per tet), so binding survives constraint edits.</summary>
        public int[] BindingTets = Array.Empty<int>();
        public int Count => Entries.Length;
    }
}
