using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-world-workset-whole 1 (default off; with -surgeo-world-workset 1): whole ownership. The auto-add keeps no support piece: every
    // candidate it finds (a tube or a body near a data tissue) is left WHOLE static, so an organ is wholly world or wholly static. The world
    // holds the data tissues (the gall bladder, the cystic duct and artery, the peritoneum over Calot's triangle), the main body's organs
    // (the whole liver) and the lining, as the workset already puts them in.
    // Why (run N1, review PI_CLIP.md 1): the support rule kept a crop of the duodenum and of the portal veins in the world while the static
    // level set kept their remainder: two collision representations of one organ, a seam between them, and check (g) reading the world crop
    // inside its own static remainder (world duodenum in static FJ2573, world left portal vein in static FJ2404).
    // What then holds the roots: the cystic duct's and artery's ends are pinned to the lining at their rim points ("rims pinned on the wall",
    // DissectWorld.cs, as in N1: 426 and 178 particles) and go with the lining's blends; the gall bladder is glued to the liver's bed (N1: 473
    // blocks to CT_liver); the support pieces' glue blocks (N1: hepatic artery proper 5, common hepatic duct 40 + 11 + 2, portal veins 31 + 51)
    // are not made. The static parents stay solid to the world (StaticSolid), so a root cannot be pulled through them.
    public sealed partial class DissectWorld
    {
        static int s_WsWhole = -1;
        static bool s_WsWholeSaid;
        internal static bool WsWholeOn
        {
            get { if (s_WsWhole < 0) s_WsWhole = WorksetOn && SurgeoCommandLine.RawValue("-surgeo-world-workset-whole") == "1" ? 1 : 0; return s_WsWhole == 1; }
        }

        /// <summary>True leaves the auto-add candidate whole static (-surgeo-world-workset-whole 1); false with the switch off.</summary>
        static bool WsWholeSkip(MeshFilter f, string cls)
        {
            if (!WsWholeOn || f == null) return false;
            if (!s_WsWholeSaid)
            {
                s_WsWholeSaid = true;
                Debug.Log("[Surgeo] world workset whole: on (-surgeo-world-workset-whole 1): no support pieces; every auto-add candidate stays whole static scenery (one owner per organ); the duct's and artery's roots are held by their rim pins on the lining.");
            }
            s_WsLeft++; if (s_WsLeftNames.Length < 1200) s_WsLeftNames.Append(' ').Append(f.name).Append(" (").Append(cls).Append(", whole);");
            Debug.Log("[Surgeo] world workset whole: '" + f.name + "' (" + cls + "): left whole static (no support crop).");
            return true;
        }
    }
}
