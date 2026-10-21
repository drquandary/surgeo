using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Recognises the steps of a laparoscopic operation from the state of the scene, not from the script. Every
    /// laparoscopy opens and closes the same way: the abdomen filled with gas (the Insufflation blend and the pressure),
    /// the camera port in, the scope's tip inside, the working ports in; at the end the specimen out, the ports out, the
    /// gas out and the skin closed. Between them come the steps of the operation itself (CaseSteps, measured by
    /// MeasureCase). Status() is one line for logs and the video captions.
    /// </summary>
    public abstract class LapProcedure : MonoBehaviour
    {
        public LapDirector Director;
        public Trocar CameraPort;
        public Trocar[] Ports = Array.Empty<Trocar>();
        public int CheckInterval = 10;

        [NonSerialized] public float Pressure;
        [NonSerialized] public bool SpecimenOut;
        [NonSerialized] public bool Closed;

        public const string NotStarted = "not started", Insufflated = "insufflated", CameraPortIn = "camera port in", ScopeInside = "scope inside",
            WorkingPortsIn = "working ports in", SpecimenRemoved = "specimen removed", PortsOut = "ports out", Desufflated = "desufflated",
            SkinClosed = "closed", Completed = "completed";

        /// <summary>The steps of the operation itself, in order (between the working ports and the specimen's removal).</summary>
        protected abstract string[] CaseSteps { get; }
        /// <summary>Marks the case steps that the scene's state now shows (MarkStep).</summary>
        protected abstract void MeasureCase();
        /// <summary>The case's own state for the status line (after the common part), or empty.</summary>
        protected virtual string CaseStatus() => "";
        /// <summary>Case steps that do not apply in this scene (their tissue is missing): not needed for Completed.</summary>
        protected virtual bool Optional(string step) => false;
        /// <summary>The specimen may be counted as removed (its case step done).</summary>
        protected virtual bool SpecimenReady => true;
        protected virtual void RestartCase() { }

        string[] _steps;
        bool[] _done;
        int _counter;
        bool _portsWereIn;

        /// <summary>All steps in order: the opening, the case's, the closing.</summary>
        public string[] Steps
        {
            get
            {
                if (_steps == null)
                {
                    var l = new List<string> { NotStarted, Insufflated, CameraPortIn, ScopeInside, WorkingPortsIn };
                    l.AddRange(CaseSteps);
                    l.AddRange(new[] { SpecimenRemoved, PortsOut, Desufflated, SkinClosed, Completed });
                    _steps = l.ToArray();
                    _done = new bool[_steps.Length];
                }
                return _steps;
            }
        }

        public int StepIndex { get; private set; }
        public string Step => Steps[StepIndex];

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (++_counter < Mathf.Max(1, CheckInterval)) return;
                _counter = 0;
                Measure();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapProcedure FixedUpdate", fcStart); }
        }

        public void Restart()
        {
            string[] s = Steps;
            for (int i = 0; i < _done.Length; i++) _done[i] = false;
            StepIndex = 0;
            Pressure = 0f; SpecimenOut = false; Closed = false;
            _portsWereIn = false;
            RestartCase();
        }

        protected void MarkStep(string step)
        {
            int i = Array.IndexOf(Steps, step);
            if (i < 0 || _done[i]) return;
            _done[i] = true;
            if (i > StepIndex) StepIndex = i;
            Debug.Log("[Surgeo] Lap procedure: " + step + ".");
        }

        public bool Done(string step)
        {
            int i = Array.IndexOf(Steps, step);
            return i >= 0 && _done[i];
        }

        public int PortsIn
        {
            get
            {
                int n = 0;
                foreach (Trocar t in Ports) if (t != null && t.gameObject.activeInHierarchy && t.Insertion >= 0.99f) n++;
                return n;
            }
        }

        public void Measure()
        {
            string[] steps = Steps;
            float insufflation = Director != null && Director.Insufflation != null ? Director.Insufflation.Weight : 0f;
            if (insufflation >= 0.99f && Pressure >= 11f) MarkStep(Insufflated);
            if (CameraPort != null && CameraPort.gameObject.activeInHierarchy && CameraPort.Insertion >= 0.99f) MarkStep(CameraPortIn);
            if (Director != null && Director.Endoscope != null && Director.Endoscope.Tip != null && CameraPort != null && CameraPort.gameObject.activeInHierarchy)
            {
                float depth = Vector3.Dot(Director.Endoscope.Tip.position - CameraPort.transform.position, CameraPort.transform.forward);
                if (depth > 0.02f) MarkStep(ScopeInside);
            }
            int ports = PortsIn;
            if (ports == Ports.Length && Ports.Length > 0) { MarkStep(WorkingPortsIn); _portsWereIn = true; }
            // The operation's own steps count once the working ports are in (the tissue settles at the start).
            if (Done(WorkingPortsIn)) MeasureCase();
            if (SpecimenOut && SpecimenReady) MarkStep(SpecimenRemoved);
            if (_portsWereIn && ports == 0) MarkStep(PortsOut);
            if (Done(Insufflated) && insufflation <= 0.01f) MarkStep(Desufflated);
            if (Closed) MarkStep(SkinClosed);
            bool all = true;
            for (int i = 1; i < steps.Length - 1; i++)
            {
                if (Optional(steps[i])) continue;
                all &= _done[i];
            }
            if (all) MarkStep(Completed);
        }

        public string Status()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("lap step ").Append(Step);
            sb.Append(", pressure ").Append(Pressure.ToString("0")).Append(" mmHg");
            int ports = PortsIn;
            if (CameraPort != null && CameraPort.gameObject.activeInHierarchy && CameraPort.Insertion >= 0.99f) ports++;
            sb.Append(", ports in ").Append(ports);
            string c = CaseStatus();
            if (!string.IsNullOrEmpty(c)) sb.Append(", ").Append(c);
            return sb.ToString();
        }
    }
}
