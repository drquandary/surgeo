using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-lap-tool-solid 1 (LapSurgeonBase.Solid.cs): the scripted tools are checked against the static organs. Without the
    // static-solid field they read the field of the organs that are not in the world (the one the particles collide with).
    public sealed partial class DissectWorld
    {
        /// <summary>Signed distance (m, negative inside) of a world point to the organs that are not in the world; false when there is no such field or the point is outside it.</summary>
        public bool OtherOrgansDistance(Vector3 w, out float d)
        {
            d = 0f;
            return _others != null && _others.SampleAt(w, out d);
        }
    }
}
