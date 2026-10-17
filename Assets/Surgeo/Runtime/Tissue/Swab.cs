using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A gauze swab that soaks up the blood it touches: points over its contact face (<see cref="Face"/>, a child whose
    /// forward points out of the face, <see cref="HalfSize"/> its half extents along the child's x and y) take blood off
    /// every <see cref="TissueBleeding"/> within <see cref="Reach"/> (TissueBleeding.TakeNear, at most
    /// <see cref="SoakRate"/> per second over the face), and the blood stays in the swab as stains (BloodStains, cloth,
    /// in the swab's own frame, so they go where the swab goes; soaked through its thickness).
    /// </summary>
    [DefaultExecutionOrder(140)] // after TissueBleeding (100) stepped the films, before BloodStains (150)
    public sealed class Swab : MonoBehaviour
    {
        public Transform Face;
        [Tooltip("Half extents (m) of the contact face along Face's x and y.")]
        public Vector2 HalfSize = new Vector2(0.035f, 0.035f);
        [Tooltip("Thickness (m) of the swab (its stains go through it).")]
        public float Thickness = 0.008f;
        [Tooltip("How close (m) blood must be to a point of the face to be soaked up.")]
        public float Reach = 0.004f;
        [Tooltip("Most blood (film units) the whole face soaks up per second.")]
        public float SoakRate = 60f;
        [Tooltip("Points across the face, per side.")]
        public int Grid = 5;
        public BloodStains Stains;

        /// <summary>Blood soaked up so far (film units).</summary>
        public float Soaked { get; private set; }

        private void Start()
        {
            if (Stains == null) Stains = FindAnyObjectByType<BloodStains>();
            if (Stains != null) Stains.RegisterSurface(GetInstanceID(), transform, Thickness);
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Face == null || TissueBleeding.All.Count == 0) return;
                int g = Mathf.Max(2, Grid);
                float most = SoakRate * Time.deltaTime / (g * g);
                for (int i = 0; i < g; i++)
                    for (int j = 0; j < g; j++)
                    {
                        Vector3 local = new Vector3(HalfSize.x * (2f * i / (g - 1) - 1f), HalfSize.y * (2f * j / (g - 1) - 1f), 0f);
                        Vector3 p = Face.TransformPoint(local);
                        float took = 0f;
                        foreach (TissueBleeding b in TissueBleeding.All) took += b.TakeNear(p, Reach, most);
                        if (took <= 0f) continue;
                        Soaked += took;
                        if (Stains != null) Stains.LandAt(p, Face.forward, GetInstanceID(), BloodStainField.Kind.Cloth, took);
                    }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script Swab LateUpdate", fcStart); }
        }

        public string Summary() => "'" + name + "' soaked up " + Soaked.ToString("0.00") + " units";
    }
}
