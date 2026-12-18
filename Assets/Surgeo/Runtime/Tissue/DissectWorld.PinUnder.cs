using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-dissect-world-pin-under 1 (default off: the pins are as they were).
    //
    // As built, a static organ's surface particle is fixed wherever one of its free sides lies behind the lining: that is
    // every place the organ touches the wall of the cavity, on all sides. An organ fixed all round cannot be lifted, turned
    // or retracted (the pull bench, 2026-12-17: the top of the gall bladder pushed 57 mm toward the head, and the liver
    // within 4 mm of a fixed particle moved 0.2 mm). In a patient an organ is tethered where it lies on the wall under it
    // and only touches the wall elsewhere, where it slides.
    //
    // With the switch on, the lining rule fixes a particle only through a free side that faces down (world down, the way
    // gravity goes whatever its strength is set to). Sides that touch the wall above or beside the organ no longer fix it:
    // there the particle is free and the wall's own particles keep it out by collision. The rule uses the wall, the
    // organ's surface and the down direction; no organ or case is named. A case that needs a tether elsewhere (a ligament
    // on the front wall) gives it as pin points in its data, as the data tissues already do.
    //
    // The quota that falls back to "the fifth farthest from the body" is lowered to 8 particles with the switch on, so a
    // smaller, real set of tethers does not trip it.
    public sealed partial class DissectWorld
    {
        public static readonly bool PinUnder = SurgeoCommandLine.RawValue("-surgeo-dissect-world-pin-under") == "1";
        bool[] _pinUnderFreed;      // particles a side or upper face would have fixed (for the count only)
        int _pinUnderSides;

        // True: this free side does not fix the particle (the switch is on and the side does not face down).
        bool PinUnderSkips(int a, int n, int di, int dj, int dk)
        {
            if (!PinUnder) return false;
            Vector3 down = Physics.gravity.sqrMagnitude > 0f ? Physics.gravity.normalized : Vector3.down;
            if (Vector3.Dot(new Vector3(di, dj, dk), down) > 0.5f) return false;
            if (_pinUnderFreed == null || _pinUnderFreed.Length < n) { _pinUnderFreed = new bool[n]; _pinUnderSides = 0; }
            _pinUnderFreed[a] = true; _pinUnderSides++;
            return true;
        }

        void PinUnderLog(bool[] pin, int n)
        {
            if (!PinUnder) return;
            int kept = 0, freed = 0;
            for (int a = 0; a < n; a++)
            {
                if ((_info[a] & 255) != 2) continue;
                if (pin[a]) kept++;
                else if (_pinUnderFreed != null && a < _pinUnderFreed.Length && _pinUnderFreed[a]) freed++;
            }
            Debug.Log("[Surgeo] Dissect world: pin-under: " + kept + " static organ particles fixed where the wall is under them; " + freed
                + " that touch the wall only above or beside them are left free to slide (" + _pinUnderSides + " such sides).");
            _pinUnderFreed = null;
        }
    }
}
