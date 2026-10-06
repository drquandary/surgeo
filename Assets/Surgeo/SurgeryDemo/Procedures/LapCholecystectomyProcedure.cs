using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// The steps of a laparoscopic cholecystectomy (<see cref="LapProcedure"/>), from the scene's state: the fundus
    /// pushed up (the gall bladder moved), the peritoneum over Calot's triangle cut (its incisions), the critical view of
    /// safety (the triangle cut open in four places or more), the cystic artery clipped (two clips or more) and divided
    /// (in two pieces), the cystic duct clipped and divided (in two pieces, the one on the gall bladder's side free), the
    /// gall bladder off its bed on the liver (the whole bed released), then the specimen out.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Cholecystectomy Procedure")]
    public sealed class LapCholecystectomyProcedure : LapProcedure
    {
        public LayeredTissueBody Gallbladder;
        public LayeredTissueBody Duct;
        public LayeredTissueBody Artery;
        public LayeredTissueBody Calot;
        public TissueBed Bed;
        [Tooltip("Counts the pieces of the cystic duct (its wall steps are not used here).")]
        public AppendectomyProcedure Pieces;
        public float RetractDisplacement = 0.015f;

        [NonSerialized] public int ArteryClips, DuctClips;

        public const string FundusRetracted = "fundus retracted", TriangleOpened = "Calot's triangle opened", CriticalView = "critical view of safety",
            ArteryClipped = "cystic artery clipped", ArteryDivided = "cystic artery divided", DuctClipped = "cystic duct clipped",
            DuctDivided = "cystic duct divided", OffTheBed = "gall bladder off the liver bed";

        static readonly string[] Case = { FundusRetracted, TriangleOpened, CriticalView, ArteryClipped, ArteryDivided, DuctClipped, DuctDivided, OffTheBed };
        protected override string[] CaseSteps => Case;

        readonly List<int> _pieceOf = new List<int>();

        protected override void RestartCase() { ArteryClips = 0; DuctClips = 0; }

        protected override bool Optional(string step) =>
            (step == ArteryClipped || step == ArteryDivided) && Artery == null ||
            (step == TriangleOpened || step == CriticalView) && Calot == null ||
            step == OffTheBed && Bed == null;

        protected override bool SpecimenReady => Done(DuctDivided) && (Bed == null || Done(OffTheBed));

        public int CalotIncisions => Calot != null && Calot.Model != null ? Calot.Model.Incisions.Incisions.Count : 0;

        public int ArteryPieces
        {
            get
            {
                if (Artery == null || Artery.Model == null) return 0;
                return Artery.Model.CountPieces(_pieceOf);
            }
        }

        protected override void MeasureCase()
        {
            float gb = Gallbladder != null ? AppendectomyProcedure.MaxDisplacement(Gallbladder.Body) : 0f;
            if (gb >= RetractDisplacement) MarkStep(FundusRetracted);
            int cuts = CalotIncisions;
            if (cuts >= 1) MarkStep(TriangleOpened);
            if (cuts >= 4) MarkStep(CriticalView);
            if (ArteryClips >= 2) MarkStep(ArteryClipped);
            if (Done(ArteryClipped) && ArteryPieces >= 2) MarkStep(ArteryDivided);
            if (DuctClips >= 2) MarkStep(DuctClipped);
            if (Pieces != null && Done(DuctClipped))
            {
                Pieces.ComputePieces();
                // The stump on the gall bladder's side (beyond the cut, a fifth to a third of the duct) is the free piece.
                if (Pieces.AppendixPieces >= 2 && Pieces.FreePieceFraction >= 0.1f) MarkStep(DuctDivided);
            }
            if (Bed != null && Done(DuctDivided) && Bed.Released >= 0.99f) MarkStep(OffTheBed);
        }

        protected override string CaseStatus()
        {
            var parts = new List<string>();
            if (CalotIncisions > 0) parts.Add("Calot cuts " + CalotIncisions);
            if (ArteryClips > 0) parts.Add("artery clips " + ArteryClips);
            if (DuctClips > 0) parts.Add("duct clips " + DuctClips);
            if (Bed != null && Bed.Released > 0f) parts.Add("bed released " + (Bed.Released * 100f).ToString("0") + " %");
            if (Pieces != null && Pieces.AppendixPieces > 0) parts.Add("duct pieces " + Pieces.AppendixPieces);
            return string.Join(", ", parts);
        }
    }
}
