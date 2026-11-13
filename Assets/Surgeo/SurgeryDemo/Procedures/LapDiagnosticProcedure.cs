using System;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// The steps of a diagnostic laparoscopy with a peritoneal biopsy (<see cref="LapProcedure"/>): the four quadrants
    /// looked at, the nodule cut free across its base (a piece apart from the held edge, at least 10 % of the patch),
    /// lifted off the wall, then the specimen out.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Diagnostic Procedure")]
    public sealed class LapDiagnosticProcedure : LapProcedure
    {
        public LayeredTissueBody Nodule;
        public AppendectomyProcedure Pieces;
        public float LiftDisplacement = 0.006f, FreeFraction = 0.1f;

        [NonSerialized] public int QuadrantsSeen;
        /// <summary>The surgeon counted the nodule apart in the dissect world (its pieces by the blocks they share, DissectWorld.BodyPieces).</summary>
        [NonSerialized] public bool WorldCutFree;

        public const string AbdomenInspected = "abdomen inspected", NoduleLifted = "nodule lifted", BiopsyCutFree = "biopsy cut free";

        static readonly string[] Case = { AbdomenInspected, BiopsyCutFree, NoduleLifted };
        protected override string[] CaseSteps => Case;

        protected override void RestartCase() { QuadrantsSeen = 0; WorldCutFree = false; }

        protected override bool SpecimenReady => Done(BiopsyCutFree) && Done(NoduleLifted);

        protected override void MeasureCase()
        {
            if (QuadrantsSeen >= 4) MarkStep(AbdomenInspected);
            float lift = Nodule != null ? AppendectomyProcedure.MaxDisplacement(Nodule.Body) : 0f;
            if (lift >= LiftDisplacement) MarkStep(NoduleLifted);
            if (WorldCutFree && Done(AbdomenInspected)) MarkStep(BiopsyCutFree);
            else if (Pieces != null && Done(AbdomenInspected))
            {
                Pieces.ComputePieces();
                if (Pieces.AppendixPieces >= 2 && Pieces.FreePieceFraction >= FreeFraction) MarkStep(BiopsyCutFree);
            }
        }

        protected override string CaseStatus()
        {
            string s = QuadrantsSeen > 0 ? "quadrants seen " + QuadrantsSeen : "";
            if (Pieces != null && Pieces.AppendixPieces > 0) s += (s.Length > 0 ? ", " : "") + "nodule pieces " + Pieces.AppendixPieces;
            return s;
        }
    }
}
