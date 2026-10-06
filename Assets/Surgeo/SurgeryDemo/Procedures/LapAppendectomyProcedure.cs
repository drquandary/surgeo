using System;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// The steps of a laparoscopic appendectomy (<see cref="LapProcedure"/>): the appendix exposed (the terminal ileum
    /// moved aside), lifted, the mesoappendix cut, two loops placed at the base, the appendix in two pieces with a free
    /// piece of at least 30 %, then the specimen out.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Appendectomy Procedure")]
    public sealed class LapAppendectomyProcedure : LapProcedure
    {
        public LayeredTissueBody Appendix;
        public LayeredTissueBody Mesoappendix;
        public SoftBodyObject[] Ileum = Array.Empty<SoftBodyObject>();
        public AppendectomyProcedure Pieces;
        public float ExposeDisplacement = 0.01f, LiftDisplacement = 0.012f;

        [NonSerialized] public int LoopsPlaced;

        public const string AppendixExposed = "appendix exposed", AppendixLifted = "appendix lifted", MesoappendixDivided = "mesoappendix divided",
            BaseLigated = "base ligated", AppendixDivided = "appendix divided";

        static readonly string[] Case = { AppendixExposed, AppendixLifted, MesoappendixDivided, BaseLigated, AppendixDivided };
        protected override string[] CaseSteps => Case;

        protected override void RestartCase() => LoopsPlaced = 0;

        protected override bool Optional(string step) => step == MesoappendixDivided && Mesoappendix == null;

        protected override bool SpecimenReady => Done(AppendixDivided);

        protected override void MeasureCase()
        {
            float ileum = 0f;
            foreach (SoftBodyObject b in Ileum) ileum = Mathf.Max(ileum, AppendectomyProcedure.MaxDisplacement(b));
            if (ileum >= ExposeDisplacement) MarkStep(AppendixExposed);
            float app = Appendix != null ? AppendectomyProcedure.MaxDisplacement(Appendix.Body) : 0f;
            if (app >= LiftDisplacement) MarkStep(AppendixLifted);
            if (Mesoappendix != null && Mesoappendix.Model != null && Mesoappendix.Model.Incisions.Incisions.Count > 0) MarkStep(MesoappendixDivided);
            if (LoopsPlaced >= 2) MarkStep(BaseLigated);
            if (Pieces != null && Done(AppendixLifted))
            {
                Pieces.ComputePieces();
                if (Pieces.AppendixPieces >= 2 && Pieces.FreePieceFraction >= 0.3f) MarkStep(AppendixDivided);
            }
        }

        protected override string CaseStatus()
        {
            string s = "";
            if (LoopsPlaced > 0) s += "loops " + LoopsPlaced;
            if (Pieces != null && Pieces.AppendixPieces > 0) s += (s.Length > 0 ? ", " : "") + "appendix pieces " + Pieces.AppendixPieces;
            return s;
        }
    }
}
