namespace Surgeo.Runtime
{
    // Other operations on the dissect world than the cholecystectomy (the laparoscopic appendectomy first). Kept in its own
    // file: the solver file only takes its main body's name from here.
    //   -surgeo-dissect-world-main NAME   the main body, by the start of its name (_ for a space; default "Gall bladder"):
    //                                     the one glued to the organs of -surgeo-dissect-world-organs, bedded and bagged.
    //                                     The appendectomy: Appendix, glued to the ascending colon (BodyParts3D has no
    //                                     caecum of its own; the appendix's base lies on the ascending colon's lower end).
    public sealed partial class DissectWorld
    {
        /// <summary>True once the world is built (its bodies ride in the lattice).</summary>
        public bool Built => _built;

        static string MainBodyName()
        {
            string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-main");
            if (string.IsNullOrEmpty(s) || s.StartsWith("-")) return "Gall bladder";
            s = s.Replace('_', ' ').Trim();
            return s.Length > 0 ? s : "Gall bladder";
        }
    }
}
