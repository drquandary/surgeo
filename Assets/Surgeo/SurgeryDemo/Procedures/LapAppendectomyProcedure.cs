using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    public enum LapStep
    {
        NotStarted, Insufflated, CameraPortPlaced, ScopeInside, WorkingPortsPlaced, AppendixExposed, AppendixLifted,
        MesoappendixDivided, BaseLigated, AppendixDivided, SpecimenRemoved, PortsRemoved, Desufflated, Closed, Completed
    }

    /// <summary>
    /// Recognises the steps of a laparoscopic appendectomy from the state of the scene, not from the script: the wall's
    /// insufflation (the Insufflation blend and the pressure), the ports (inserted trocars), the scope's tip inside the
    /// abdomen, the appendix moved (exposed, lifted), the mesoappendix cut, loops placed, the appendix in two pieces,
    /// the free piece taken out, the ports out, the gas out and the skin closed. Status() is one line for logs and the
    /// video captions.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Lap Appendectomy Procedure")]
    public sealed class LapAppendectomyProcedure : MonoBehaviour
    {
        public LapDirector Director;
        public Trocar[] Ports = Array.Empty<Trocar>();
        public Trocar CameraPort;
        public LayeredTissueBody Appendix;
        public LayeredTissueBody Mesoappendix;
        public SoftBodyObject[] Ileum = Array.Empty<SoftBodyObject>();
        public AppendectomyProcedure Pieces;
        public float ExposeDisplacement = 0.01f, LiftDisplacement = 0.012f;
        public int CheckInterval = 10;

        [NonSerialized] public float Pressure;
        [NonSerialized] public int LoopsPlaced;
        [NonSerialized] public bool SpecimenOut;
        [NonSerialized] public bool Closed;

        public LapStep Step { get; private set; }
        readonly bool[] _done = new bool[Enum.GetValues(typeof(LapStep)).Length];
        int _counter;
        bool _portsWereIn;

        public static readonly string[] StepTitles =
        {
            "not started", "insufflated", "camera port in", "scope inside", "working ports in", "appendix exposed", "appendix lifted",
            "mesoappendix divided", "base ligated", "appendix divided", "specimen removed", "ports out", "desufflated", "closed", "completed"
        };

        void FixedUpdate()
        {
            if (++_counter < Mathf.Max(1, CheckInterval)) return;
            _counter = 0;
            Measure();
        }

        public void Restart()
        {
            for (int i = 0; i < _done.Length; i++) _done[i] = false;
            Step = LapStep.NotStarted;
            Pressure = 0f; LoopsPlaced = 0; SpecimenOut = false; Closed = false;
            _portsWereIn = false;
        }

        void Mark(LapStep s)
        {
            if (_done[(int)s]) return;
            _done[(int)s] = true;
            if ((int)s > (int)Step) Step = s;
            Debug.Log("[Surgeo] Lap procedure: " + StepTitles[(int)s] + ".");
        }

        public bool Done(LapStep s) => _done[(int)s];

        public void Measure()
        {
            float insufflation = Director != null && Director.Insufflation != null ? Director.Insufflation.Weight : 0f;
            if (insufflation >= 0.99f && Pressure >= 11f) Mark(LapStep.Insufflated);
            if (CameraPort != null && CameraPort.gameObject.activeInHierarchy && CameraPort.Insertion >= 0.99f) Mark(LapStep.CameraPortPlaced);
            if (Director != null && Director.Endoscope != null && Director.Endoscope.Tip != null && CameraPort != null && CameraPort.gameObject.activeInHierarchy)
            {
                float depth = Vector3.Dot(Director.Endoscope.Tip.position - CameraPort.transform.position, CameraPort.transform.forward);
                if (depth > 0.02f) Mark(LapStep.ScopeInside);
            }
            int ports = 0;
            foreach (Trocar t in Ports) if (t != null && t.gameObject.activeInHierarchy && t.Insertion >= 0.99f) ports++;
            if (ports == Ports.Length && Ports.Length > 0) { Mark(LapStep.WorkingPortsPlaced); _portsWereIn = true; }
            float ileum = 0f;
            foreach (SoftBodyObject b in Ileum) ileum = Mathf.Max(ileum, AppendectomyProcedure.MaxDisplacement(b));
            if (ileum >= ExposeDisplacement) Mark(LapStep.AppendixExposed);
            float app = Appendix != null ? AppendectomyProcedure.MaxDisplacement(Appendix.Body) : 0f;
            if (app >= LiftDisplacement) Mark(LapStep.AppendixLifted);
            if (Mesoappendix != null && Mesoappendix.Model != null && Mesoappendix.Model.Incisions.Incisions.Count > 0) Mark(LapStep.MesoappendixDivided);
            if (LoopsPlaced >= 2) Mark(LapStep.BaseLigated);
            if (Pieces != null && _done[(int)LapStep.AppendixLifted])
            {
                Pieces.ComputePieces();
                if (Pieces.AppendixPieces >= 2 && Pieces.FreePieceFraction >= 0.3f) Mark(LapStep.AppendixDivided);
            }
            if (SpecimenOut && _done[(int)LapStep.AppendixDivided]) Mark(LapStep.SpecimenRemoved);
            if (_portsWereIn && ports == 0) Mark(LapStep.PortsRemoved);
            if (_done[(int)LapStep.Insufflated] && insufflation <= 0.01f) Mark(LapStep.Desufflated);
            if (Closed) Mark(LapStep.Closed);
            bool all = true;
            for (int i = 1; i < (int)LapStep.Completed; i++)
            {
                if (i == (int)LapStep.MesoappendixDivided && Mesoappendix == null) continue;
                all &= _done[i];
            }
            if (all) Mark(LapStep.Completed);
        }

        public string Status()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("lap step ").Append(StepTitles[(int)Step]);
            sb.Append(", pressure ").Append(Pressure.ToString("0")).Append(" mmHg");
            int ports = 0;
            foreach (Trocar t in Ports) if (t != null && t.gameObject.activeInHierarchy && t.Insertion >= 0.99f) ports++;
            if (CameraPort != null && CameraPort.gameObject.activeInHierarchy && CameraPort.Insertion >= 0.99f) ports++;
            sb.Append(", ports in ").Append(ports);
            if (LoopsPlaced > 0) sb.Append(", loops ").Append(LoopsPlaced);
            if (Pieces != null && Pieces.AppendixPieces > 0) sb.Append(", appendix pieces ").Append(Pieces.AppendixPieces);
            return sb.ToString();
        }
    }
}
