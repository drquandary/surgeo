using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    public enum AppendectomyStep
    {
        NotStarted = 0,
        SkinIncised = 1,
        MuscleSplit = 2,
        WoundOpened = 3,
        IleumRetracted = 4,
        AppendixGrasped = 5,
        AppendixDivided = 6,
        AppendixRemoved = 7,
        Completed = 8
    }

    /// <summary>
    /// Tracks a simplified open appendectomy through what happens to the tissue, not through who did it (the scripted
    /// surgeon, the simulated hands or a VR user): a skin incision (cut length on the skin patch), the external oblique
    /// split (cut length on the muscle patch), the wound opened (the two skin edges pulled apart), the terminal ileum
    /// moved aside (displacement of the ileum soft bodies), the appendix grasped and lifted (its displacement), the
    /// appendix divided (the appendix body in two pieces, one of them no longer joined to the anchored base) and the
    /// appendix removed (the free piece far from where the appendix lay). Steps complete in order. The procedure only
    /// reads the physics; it never moves anything.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Appendectomy Procedure")]
    public class AppendectomyProcedure : MonoBehaviour
    {
        [Header("Parts")]
        public PatientAssembly Patient;
        public SoftBodyObject Skin;
        public SoftBodyObject Muscle;
        public SoftBodyObject Appendix;
        [Tooltip("Bowel moved aside to reach the appendix (optional; without it the step completes with the wound).")]
        public SoftBodyObject[] Ileum = Array.Empty<SoftBodyObject>();
        [Tooltip("Holds the base of the appendix (where it joins the caecum).")]
        public SoftBodyRegionAnchor AppendixBase;

        [Header("Thresholds")]
        [Tooltip("Total length (m) of the new cut edges on the skin (every sheet the blade went through counts) that makes an incision.")]
        public float MinSkinIncision = 0.03f;
        public float MinMuscleIncision = 0.025f;
        [Tooltip("Median distance (m) between the two skin edges that counts as an opened wound.")]
        public float WoundOpenDistance = 0.015f;
        [Tooltip("Largest particle displacement (m) of the ileum that counts as moved aside.")]
        public float IleumDisplacement = 0.01f;
        [Tooltip("Largest particle displacement (m) of the appendix that counts as grasped and lifted.")]
        public float AppendixLift = 0.006f;
        [Tooltip("Smallest share of the appendix particles in the free piece for a division.")]
        [Range(0.05f, 0.95f)] public float FreePieceMinFraction = 0.3f;
        [Tooltip("Distance (m) of the free piece's centre from where the appendix lay that counts as removed.")]
        public float RemovalDistance = 0.09f;
        [Tooltip("Physics steps between measurements.")]
        public int CheckInterval = 5;
        public bool LogMarkers = true;

        public AppendectomyStep Step { get; private set; }
        public float StepTime { get; private set; }
        public float StartTime { get; private set; }
        public float SkinIncisionLength { get; private set; }
        public float MuscleIncisionLength { get; private set; }
        public float WoundSeparation { get; private set; }
        public float IleumMaxDisplacement { get; private set; }
        public float AppendixMaxDisplacement { get; private set; }
        public int AppendixPieces { get; private set; }
        public float FreePieceFraction { get; private set; }
        public Vector3 FreePieceCentroid { get; private set; }
        public float FreePieceDistance { get; private set; }
        public bool IsComplete => Step == AppendectomyStep.Completed;

        public event Action<AppendectomyProcedure, AppendectomyStep> StepCompleted;
        public event Action<AppendectomyProcedure> Restarted;

        public static readonly string[] StepTitles =
        {
            "Not started", "Skin incision", "External oblique split", "Wound opened", "Terminal ileum moved aside",
            "Appendix grasped", "Appendix divided at the base", "Appendix removed", "Completed"
        };

        private readonly bool[] _done = new bool[9];
        private readonly List<int> _side0 = new List<int>(128), _side1 = new List<int>(128);
        private readonly List<int> _freeParticles = new List<int>(512);
        private int[] _labels = Array.Empty<int>(), _parent = Array.Empty<int>();
        private CuttableObject _skinCut, _muscleCut;
        private ResearchSessionLogger _logger;
        private Vector3 _appendixRestCentroid;
        private bool _restCentroidKnown;
        private int _counter;

        private void OnEnable()
        {
            StartTime = Time.time;
            Subscribe();
        }

        private void OnDisable() { Unsubscribe(); }

        private void Subscribe()
        {
            Unsubscribe();
            _skinCut = Skin != null ? Skin.GetComponent<CuttableObject>() : null;
            _muscleCut = Muscle != null ? Muscle.GetComponent<CuttableObject>() : null;
            if (_skinCut != null) _skinCut.Cut += OnSkinCut;
            if (_muscleCut != null) _muscleCut.Cut += OnMuscleCut;
            if (LogMarkers && _logger == null) _logger = FindAnyObjectByType<ResearchSessionLogger>();
        }

        private void Unsubscribe()
        {
            if (_skinCut != null) _skinCut.Cut -= OnSkinCut;
            if (_muscleCut != null) _muscleCut.Cut -= OnMuscleCut;
            _skinCut = _muscleCut = null;
        }

        private static float Length(Vector3[] polyline)
        {
            float sum = 0f;
            if (polyline != null) for (int i = 1; i < polyline.Length; i++) sum += Vector3.Distance(polyline[i - 1], polyline[i]);
            return sum;
        }

        private void OnSkinCut(CutEvent e)
        {
            SkinIncisionLength += Length(e.Polyline);
            CollectEdgePairs(e.Body);
            if (SkinIncisionLength >= MinSkinIncision) Mark(AppendectomyStep.SkinIncised);
        }

        /// <summary>
        /// Pairs every particle on the new edges of a cut with the particle it was split from: a cut duplicates a
        /// particle in place, so the original and its duplicate share the rest position. The wound opening is the median
        /// distance of these pairs (<see cref="MeasureWoundSeparation"/>).
        /// </summary>
        private void CollectEdgePairs(SoftBodyObject body)
        {
            CutResult result = body != null ? body.LastCutResult : null;
            if (result == null || body.State == null) return;
            var byRest = new Dictionary<(float, float, float), int>();
            var seen = new HashSet<int>();
            Surgeo.Core.Vec3[] rest = body.State.RestPositions;
            int n = body.State.ParticleCount;
            foreach (var boundary in result.Boundaries)
                foreach (int p in boundary.Particles)
                {
                    if (p < 0 || p >= n || !seen.Add(p)) continue;
                    var key = (rest[p].x, rest[p].y, rest[p].z);
                    if (byRest.TryGetValue(key, out int q)) { _side0.Add(q); _side1.Add(p); byRest.Remove(key); }
                    else byRest[key] = p;
                }
        }

        private void OnMuscleCut(CutEvent e)
        {
            MuscleIncisionLength += Length(e.Polyline);
            if (MuscleIncisionLength >= MinMuscleIncision) Mark(AppendectomyStep.MuscleSplit);
        }

        private void FixedUpdate()
        {
            if (!_restCentroidKnown && Appendix != null && Appendix.State != null)
            {
                _appendixRestCentroid = RestCentroid(Appendix);
                _restCentroidKnown = true;
            }
            if (++_counter < Mathf.Max(1, CheckInterval)) return;
            _counter = 0;
            Measure();
        }

        /// <summary>Takes every measurement now and advances the steps they complete.</summary>
        public void Measure()
        {
            WoundSeparation = MeasureWoundSeparation();
            if (WoundSeparation >= WoundOpenDistance) Mark(AppendectomyStep.WoundOpened);

            IleumMaxDisplacement = 0f;
            if (Ileum != null) foreach (SoftBodyObject b in Ileum) IleumMaxDisplacement = Mathf.Max(IleumMaxDisplacement, MaxDisplacement(b));
            if (IleumMaxDisplacement >= IleumDisplacement || Ileum == null || Ileum.Length == 0) Mark(AppendectomyStep.IleumRetracted);

            AppendixMaxDisplacement = MaxDisplacement(Appendix);
            if (AppendixMaxDisplacement >= AppendixLift) Mark(AppendectomyStep.AppendixGrasped);

            ComputePieces();
            if (AppendixPieces >= 2 && FreePieceFraction >= FreePieceMinFraction) Mark(AppendectomyStep.AppendixDivided);
            if (_done[(int)AppendectomyStep.AppendixDivided] && FreePieceDistance >= RemovalDistance) Mark(AppendectomyStep.AppendixRemoved);
            if (_done[(int)AppendectomyStep.AppendixRemoved]) Mark(AppendectomyStep.Completed);
        }

        /// <summary>
        /// Labels the appendix pieces. The free piece is the largest piece without a particle of the anchored base;
        /// its particles, share and centre are kept for the scripted surgeon and the removal check.
        /// </summary>
        public void ComputePieces()
        {
            _freeParticles.Clear();
            AppendixPieces = 0;
            FreePieceFraction = 0f;
            FreePieceDistance = 0f;
            if (Appendix == null || Appendix.State == null) return;
            SoftBodyState s = Appendix.State;
            int n = s.ParticleCount;
            if (_labels.Length < n) { _labels = new int[n * 2]; _parent = new int[n * 2]; }
            int count = SoftBodyPieces.Label(s, _labels, _parent);
            AppendixPieces = count;
            if (count < 2) return;
            var baseLabels = new HashSet<int>();
            if (AppendixBase != null) foreach (int p in AppendixBase.PinnedParticles) if (p >= 0 && p < n) baseLabels.Add(_labels[p]);
            if (baseLabels.Count == 0) baseLabels.Add(0);
            int[] sizes = SoftBodyPieces.Sizes(_labels, count, n);
            int free = -1;
            for (int k = 0; k < count; k++)
            {
                if (baseLabels.Contains(k)) continue;
                if (free < 0 || sizes[k] > sizes[free]) free = k;
            }
            if (free < 0) return;
            Vector3 sum = Vector3.zero;
            for (int i = 0; i < n; i++)
            {
                if (_labels[i] != free) continue;
                _freeParticles.Add(i);
                sum += Appendix.GetParticleWorldPosition(i);
            }
            FreePieceFraction = n > 0 ? (float)_freeParticles.Count / n : 0f;
            FreePieceCentroid = _freeParticles.Count > 0 ? sum / _freeParticles.Count : Vector3.zero;
            FreePieceDistance = _restCentroidKnown ? Vector3.Distance(FreePieceCentroid, _appendixRestCentroid) : 0f;
        }

        /// <summary>The particles of the free piece found by the last <see cref="ComputePieces"/>.</summary>
        public IReadOnlyList<int> FreePieceParticles => _freeParticles;

        /// <summary>
        /// Median distance (m) between the paired edge particles of the skin incision. The median, not the mean: a few
        /// pairs can come from particles the cutter placed at the same rest point without being a split pair.
        /// </summary>
        public float MeasureWoundSeparation()
        {
            if (Skin == null || Skin.State == null || _side0.Count == 0) return 0f;
            int n = Skin.State.ParticleCount;
            _distances.Clear();
            for (int i = 0; i < _side0.Count; i++)
            {
                int p = _side0[i], q = _side1[i];
                if (p < 0 || q < 0 || p >= n || q >= n) continue;
                _distances.Add(Vector3.Distance(Skin.GetParticleWorldPosition(p), Skin.GetParticleWorldPosition(q)));
            }
            if (_distances.Count == 0) return 0f;
            _distances.Sort();
            return _distances[_distances.Count / 2];
        }

        private readonly List<float> _distances = new List<float>(256);

        /// <summary>For logs: how many edge pairs the wound measure uses and their smallest, median and largest distance now.</summary>
        public string WoundPairReport()
        {
            if (Skin == null || Skin.State == null || _side0.Count == 0) return "wound pairs 0";
            var d = new List<float>(_side0.Count);
            int n = Skin.State.ParticleCount;
            for (int i = 0; i < _side0.Count; i++)
            {
                int p = _side0[i], q = _side1[i];
                if (p < 0 || q < 0 || p >= n || q >= n) continue;
                d.Add(Vector3.Distance(Skin.GetParticleWorldPosition(p), Skin.GetParticleWorldPosition(q)));
            }
            if (d.Count == 0) return "wound pairs 0";
            d.Sort();
            return "wound pairs " + d.Count + ": min " + (d[0] * 1000f).ToString("0.0") + " mm, median " + (d[d.Count / 2] * 1000f).ToString("0.0") + " mm, max " + (d[d.Count - 1] * 1000f).ToString("0.0") + " mm";
        }

        /// <summary>Largest distance (world metres) of any particle from its rest position.</summary>
        public static float MaxDisplacement(SoftBodyObject body)
        {
            if (body == null || body.State == null) return 0f;
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            float best = 0f;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 p = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.Positions[i]));
                Vector3 r = m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i]));
                best = Mathf.Max(best, (p - r).sqrMagnitude);
            }
            return Mathf.Sqrt(best);
        }

        private static Vector3 RestCentroid(SoftBodyObject body)
        {
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            Vector3 sum = Vector3.zero;
            for (int i = 0; i < s.ParticleCount; i++) sum += m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i]));
            return s.ParticleCount > 0 ? sum / s.ParticleCount : body.transform.position;
        }

        private void Mark(AppendectomyStep milestone)
        {
            if (_done[(int)milestone]) return;
            _done[(int)milestone] = true;
            // Steps complete in order: the highest step whose every earlier milestone is done.
            while ((int)Step < 8 && _done[(int)Step + 1])
            {
                Step = (AppendectomyStep)((int)Step + 1);
                StepTime = Time.time - StartTime;
                if (LogMarkers && _logger != null && _logger.IsRunning) _logger.Mark("appendectomy." + Step);
                Debug.Log("[Surgeo] Appendectomy step: " + Step + " at " + StepTime.ToString("0.0") + " s (" + Status() + ")");
                StepCompleted?.Invoke(this, Step);
            }
        }

        public bool IsDone(AppendectomyStep step) => _done[(int)step];

        /// <summary>Clears the progress and rebuilds the patient's soft bodies (cuts disappear).</summary>
        public void Restart()
        {
            Array.Clear(_done, 0, _done.Length);
            Step = AppendectomyStep.NotStarted;
            StepTime = 0f;
            StartTime = Time.time;
            SkinIncisionLength = MuscleIncisionLength = WoundSeparation = 0f;
            IleumMaxDisplacement = AppendixMaxDisplacement = 0f;
            AppendixPieces = 0;
            FreePieceFraction = FreePieceDistance = 0f;
            _side0.Clear();
            _side1.Clear();
            _freeParticles.Clear();
            if (Patient != null) Patient.ResetPatient();
            Subscribe();
            Restarted?.Invoke(this);
        }

        public string Status()
        {
            return "step " + Step + ", skin cut edges " + (SkinIncisionLength * 1000f).ToString("0") + " mm, muscle cut edges " + (MuscleIncisionLength * 1000f).ToString("0") +
                   " mm, wound " + (WoundSeparation * 1000f).ToString("0") + " mm, ileum moved " + (IleumMaxDisplacement * 1000f).ToString("0") +
                   " mm, appendix moved " + (AppendixMaxDisplacement * 1000f).ToString("0") + " mm, pieces " + AppendixPieces +
                   ", free piece " + (FreePieceFraction * 100f).ToString("0") + " % at " + (FreePieceDistance * 1000f).ToString("0") + " mm";
        }
    }
}
