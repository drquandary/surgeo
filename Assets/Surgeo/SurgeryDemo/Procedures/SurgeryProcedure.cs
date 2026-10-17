using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    public enum ProcedureStep { NotStarted = 0, IncisionMade = 1, WoundOpened = 2, ForeignObjectRemoved = 3, Completed = 4 }

    /// <summary>
    /// Tracks the demo procedure through events only: an incision on the skin (cut events whose polylines add up to
    /// <see cref="MinIncisionLength"/>), the wound opened (the two sides of the incision pulled at least
    /// <see cref="WoundOpenDistance"/> apart, measured on the cut boundary particles), the foreign object removed
    /// (<see cref="PatientAssembly"/> event). Steps complete in order; the procedure never touches the physics.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Surgery Procedure")]
    public class SurgeryProcedure : MonoBehaviour
    {
        public PatientAssembly Patient;
        [Tooltip("Total cut length (m) on the skin that counts as an incision.")]
        public float MinIncisionLength = 0.03f;
        [Tooltip("Mean separation (m) between the two sides of the incision that counts as an opened wound.")]
        public float WoundOpenDistance = 0.015f;
        [Tooltip("Physics steps between wound separation measurements.")]
        public int WoundCheckInterval = 6;
        [Tooltip("Write markers into a ResearchSessionLogger in the scene when steps complete.")]
        public bool LogMarkers = true;

        public ProcedureStep Step { get; private set; }
        public float IncisionLength { get; private set; }
        public int CutEventCount { get; private set; }
        public float WoundSeparation { get; private set; }
        public float StepTime { get; private set; }
        public float StartTime { get; private set; }
        public bool IsComplete => Step == ProcedureStep.Completed;

        public event Action<SurgeryProcedure, ProcedureStep> StepCompleted;
        public event Action<SurgeryProcedure> Restarted;

        private readonly List<int> _side0 = new List<int>(128);
        private readonly List<int> _side1 = new List<int>(128);
        private CuttableObject _subscribedCuttable;
        private PatientAssembly _subscribedPatient;
        private ResearchSessionLogger _logger;
        private int _stepCounter;
        private bool _incision, _opened, _removed;

        private void OnEnable()
        {
            StartTime = Time.time;
            Subscribe();
        }

        private void OnDisable() { Unsubscribe(); }

        private void Subscribe()
        {
            Unsubscribe();
            if (Patient == null) Patient = GetComponentInParent<PatientAssembly>();
            if (Patient == null) Patient = FindAnyObjectByType<PatientAssembly>();
            if (Patient == null) return;
            CuttableObject cuttable = Patient.Skin != null ? Patient.Skin.GetComponent<CuttableObject>() : null;
            if (cuttable != null)
            {
                cuttable.Cut += OnSkinCut;
                _subscribedCuttable = cuttable;
            }
            Patient.ForeignObjectRemovedEvent += OnForeignObjectRemoved;
            _subscribedPatient = Patient;
            if (LogMarkers && _logger == null) _logger = FindAnyObjectByType<ResearchSessionLogger>();
        }

        private void Unsubscribe()
        {
            if (_subscribedCuttable != null) { _subscribedCuttable.Cut -= OnSkinCut; _subscribedCuttable = null; }
            if (_subscribedPatient != null) { _subscribedPatient.ForeignObjectRemovedEvent -= OnForeignObjectRemoved; _subscribedPatient = null; }
        }

        /// <summary>Resubscribes after the patient parts changed (scene builder, runtime swaps).</summary>
        public void Rebind() { Subscribe(); }

        private void OnSkinCut(CutEvent e)
        {
            CutEventCount++;
            if (e.Polyline != null)
                for (int i = 1; i < e.Polyline.Length; i++) IncisionLength += Vector3.Distance(e.Polyline[i - 1], e.Polyline[i]);
            CollectBoundary(e.Body);
            if (!_incision && IncisionLength >= MinIncisionLength)
            {
                _incision = true;
                Advance();
            }
        }

        /// <summary>Remembers both sides of every sweep's boundary so the wound opening can be measured later.</summary>
        private void CollectBoundary(SoftBodyObject body)
        {
            CutResult result = body != null ? body.LastCutResult : null;
            if (result == null || result.Boundaries.Count < 2) return;
            var a = result.Boundaries[0].Particles;
            var b = result.Boundaries[1].Particles;
            int n = Mathf.Min(a.Count, b.Count);
            for (int i = 0; i < n; i++)
            {
                if (a[i] == b[i]) continue; // shared end vertex: no separation to measure
                _side0.Add(a[i]);
                _side1.Add(b[i]);
            }
        }

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!_incision || _opened || Patient == null || Patient.Skin == null || Patient.Skin.State == null) return;
                if (++_stepCounter < Mathf.Max(1, WoundCheckInterval)) return;
                _stepCounter = 0;
                WoundSeparation = MeasureWoundSeparation(Patient.Skin);
                if (WoundSeparation >= WoundOpenDistance)
                {
                    _opened = true;
                    Advance();
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script SurgeryProcedure FixedUpdate", fcStart); }
        }

        /// <summary>Mean world distance between the paired boundary particles of the incision (0 when there is none).</summary>
        public float MeasureWoundSeparation(SoftBodyObject skin)
        {
            if (skin == null || skin.State == null || _side0.Count == 0) return 0f;
            int n = skin.State.ParticleCount;
            float sum = 0f;
            int count = 0;
            for (int i = 0; i < _side0.Count; i++)
            {
                int p = _side0[i], q = _side1[i];
                if (p < 0 || q < 0 || p >= n || q >= n) continue;
                sum += Vector3.Distance(skin.GetParticleWorldPosition(p), skin.GetParticleWorldPosition(q));
                count++;
            }
            return count > 0 ? sum / count : 0f;
        }

        private void OnForeignObjectRemoved(PatientAssembly patient)
        {
            if (_removed) return;
            _removed = true;
            Advance();
        }

        /// <summary>Steps complete in order: the highest step whose every earlier milestone is done.</summary>
        private void Advance()
        {
            ProcedureStep next = ProcedureStep.NotStarted;
            if (_incision) next = ProcedureStep.IncisionMade;
            if (_incision && _opened) next = ProcedureStep.WoundOpened;
            if (_incision && _opened && _removed) next = ProcedureStep.Completed;
            while (Step < next)
            {
                Step = (ProcedureStep)((int)Step + 1);
                StepTime = Time.time - StartTime;
                if (LogMarkers && _logger != null && _logger.IsRunning) _logger.Mark("procedure." + Step);
                Debug.Log("[Surgeo] Procedure step: " + Step + " at " + StepTime.ToString("0.0") + " s");
                StepCompleted?.Invoke(this, Step);
            }
        }

        /// <summary>Clears the progress and resets the patient and the tools.</summary>
        public void Restart()
        {
            Step = ProcedureStep.NotStarted;
            IncisionLength = 0f;
            CutEventCount = 0;
            WoundSeparation = 0f;
            StepTime = 0f;
            StartTime = Time.time;
            _incision = _opened = _removed = false;
            _side0.Clear();
            _side1.Clear();
            if (Patient != null) Patient.ResetPatient();
            var rack = FindAnyObjectByType<ToolRack>();
            if (rack != null) rack.ReturnAll();
            Subscribe();
            Restarted?.Invoke(this);
        }

        /// <summary>One line status for UI and logs.</summary>
        public string Status()
        {
            return "Step " + Step + ", incision " + (IncisionLength * 1000f).ToString("0") + " mm, wound " + (WoundSeparation * 1000f).ToString("0") + " mm"
                 + (Patient != null && Patient.ForeignObjectRemoved ? ", object removed" : "");
        }
    }
}
