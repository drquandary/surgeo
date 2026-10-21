using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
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
    /// surgeon, the simulated hands or a VR user). The abdominal wall and the appendix are layered tissue
    /// (<see cref="LayeredTissueBody"/>), so the steps are read from their incision records: a skin incision (the rest
    /// length of the incision path cut at least through the skin layer), the wall split (the path cut at least to the
    /// bottom of the muscle layer, or through the wall), the wound opened (the median distance between the two wound
    /// edges), the terminal ileum moved aside (displacement of the ileum soft bodies), the appendix grasped and lifted
    /// (its displacement), the appendix divided (the appendix wall in two or more pieces, one of them without the pinned
    /// base rim) and the appendix removed (the free piece far from where the appendix lay). Steps complete in order.
    /// The procedure only reads the physics; it never moves anything.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Appendectomy Procedure")]
    public class AppendectomyProcedure : MonoBehaviour
    {
        [Header("Parts")]
        public PatientAssembly Patient;
        [Tooltip("The abdominal wall at the incision (skin, fat, fascia, muscle).")]
        public LayeredTissueBody Wall;
        [Tooltip("The appendix wall (a hollow organ); its open base rim is pinned.")]
        public LayeredTissueBody Appendix;
        [Tooltip("Bowel moved aside to reach the appendix (optional; without it the step completes with the wound).")]
        public SoftBodyObject[] Ileum = Array.Empty<SoftBodyObject>();

        [Header("Thresholds")]
        [Tooltip("Rest length (m) of the incision path cut at least through the skin layer that makes a skin incision.")]
        public float MinSkinIncision = 0.03f;
        [Tooltip("Rest length (m) of the incision path cut at least to the bottom of the muscle layer that makes the wall split.")]
        public float MinMuscleIncision = 0.025f;
        [Tooltip("Name of the wall layer whose bottom the split must reach (the deepest layer when not found).")]
        public string MuscleLayer = "Muscle";
        [Tooltip("Median distance (m) between the two wound edges (top surface) that counts as an opened wound.")]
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
        public float WoundSeparationMax { get; private set; }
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
            "Not started", "Skin incision", "Abdominal wall split", "Wound opened", "Terminal ileum moved aside",
            "Appendix grasped", "Appendix divided at the base", "Appendix removed", "Completed"
        };

        private readonly bool[] _done = new bool[9];
        private readonly List<int> _freeParticles = new List<int>(512);
        private readonly List<int> _pieceOf = new List<int>(4096);
        private ResearchSessionLogger _logger;
        private Vector3 _appendixRestCentroid;
        private SoftBodyState _restCentroidState;
        private int _counter;

        private void OnEnable()
        {
            StartTime = Time.time;
            if (LogMarkers && _logger == null) _logger = FindAnyObjectByType<ResearchSessionLogger>();
        }

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (++_counter < Mathf.Max(1, CheckInterval)) return;
                _counter = 0;
                Measure();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script AppendectomyProcedure FixedUpdate", fcStart); }
        }

        /// <summary>Takes every measurement now and advances the steps they complete.</summary>
        public void Measure()
        {
            MeasureWall();
            if (SkinIncisionLength >= MinSkinIncision) Mark(AppendectomyStep.SkinIncised);
            if (MuscleIncisionLength >= MinMuscleIncision) Mark(AppendectomyStep.MuscleSplit);
            if (WoundSeparation >= WoundOpenDistance) Mark(AppendectomyStep.WoundOpened);

            IleumMaxDisplacement = 0f;
            if (Ileum != null) foreach (SoftBodyObject b in Ileum) IleumMaxDisplacement = Mathf.Max(IleumMaxDisplacement, MaxDisplacement(b));
            if (IleumMaxDisplacement >= IleumDisplacement || Ileum == null || Ileum.Length == 0) Mark(AppendectomyStep.IleumRetracted);

            AppendixMaxDisplacement = Appendix != null ? MaxDisplacement(Appendix.Body) : 0f;
            if (AppendixMaxDisplacement >= AppendixLift) Mark(AppendectomyStep.AppendixGrasped);

            ComputePieces();
            if (AppendixPieces >= 2 && FreePieceFraction >= FreePieceMinFraction) Mark(AppendectomyStep.AppendixDivided);
            if (_done[(int)AppendectomyStep.AppendixDivided] && FreePieceDistance >= RemovalDistance) Mark(AppendectomyStep.AppendixRemoved);
            if (_done[(int)AppendectomyStep.AppendixRemoved]) Mark(AppendectomyStep.Completed);
        }

        // ------------------------------------------------------------------ the abdominal wall

        /// <summary>
        /// Incision lengths and the wound opening on the wall: the rest length of every incision path segment whose two
        /// points are cut at least through the skin layer (skin incision) and at least to the bottom of the muscle layer
        /// (wall split; a cut through the wall counts too), and the median distance between the two wound edges of the
        /// incision nearest the middle of the cuts (LayeredTissueBody.WoundGap).
        /// </summary>
        public void MeasureWall()
        {
            SkinIncisionLength = MuscleIncisionLength = WoundSeparation = WoundSeparationMax = 0f;
            if (Wall == null || Wall.Model == null || Wall.Body == null || Wall.Body.State == null) return;
            LayeredTissueModel m = Wall.Model;
            int skinLevel = LayerBottomLevel(m, 0);
            int muscleLevel = Math.Min(m.LevelCount, LayerBottomLevel(m, LayerIndex(m, MuscleLayer)));
            float scale = Wall.Body.SimToWorldScale;
            SkinIncisionLength = CutLength(m, skinLevel) * scale;
            MuscleIncisionLength = CutLength(m, muscleLevel) * scale;
            IncisionRecord rec = LongestIncision(m);
            if (rec != null)
            {
                WoundSeparation = Wall.WoundGap(rec, out float max);
                WoundSeparationMax = max;
            }
        }

        /// <summary>The level at the bottom of a layer: how many element layers the layers down to it have (0 for no layer).</summary>
        public static int LayerBottomLevel(LayeredTissueModel model, int layer)
        {
            int level = 0;
            if (model == null || layer < 0) return 0;
            int[] intervals = model.IntervalLayer;
            for (int l = 0; l < intervals.Length; l++) if (intervals[l] <= layer) level = l + 1;
            return level;
        }

        /// <summary>Index of the layer with this name (ignoring case), or the deepest layer.</summary>
        public static int LayerIndex(LayeredTissueModel model, string name)
        {
            var layers = model.Spec.Layers;
            for (int i = 0; i < layers.Count; i++) if (string.Equals(layers[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            return layers.Count - 1;
        }

        /// <summary>
        /// Rest length (simulation space) of the incision paths between consecutive points that are both cut at least
        /// minLevels levels deep (IncisionRecord.Levels: the node levels separated there).
        /// </summary>
        public static float CutLength(LayeredTissueModel model, int minLevels)
        {
            if (model == null || model.State == null || minLevels < 1) return 0f;
            Vec3[] rest = model.State.RestPositions;
            double sum = 0;
            foreach (IncisionRecord rec in model.Incisions.Incisions)
                for (int i = 0; i + 1 < rec.Count; i++)
                {
                    if (rec.Levels[i] < minLevels || rec.Levels[i + 1] < minLevels) continue;
                    sum += Vec3.Distance(rest[model.Node(rec.SideA[i], 0)], rest[model.Node(rec.SideA[i + 1], 0)]);
                }
            return (float)sum;
        }

        /// <summary>The incision with the longest rest path (the main wound), or null.</summary>
        public static IncisionRecord LongestIncision(LayeredTissueModel model)
        {
            IncisionRecord best = null;
            if (model == null) return null;
            foreach (IncisionRecord rec in model.Incisions.Incisions)
                if (best == null || rec.RestLength > best.RestLength) best = rec;
            return best;
        }

        // ------------------------------------------------------------------ the appendix

        /// <summary>
        /// Labels the appendix pieces (LayeredTissueModel.CountPieces). The base pieces hold a pinned particle (the open
        /// rim where the appendix joins the caecum); the free piece is the largest piece without one. Its particles,
        /// share and centre are kept for the scripted surgeon and the removal check.
        /// </summary>
        public void ComputePieces()
        {
            _freeParticles.Clear();
            AppendixPieces = 0;
            FreePieceFraction = 0f;
            FreePieceDistance = 0f;
            if (Appendix == null || Appendix.Model == null || Appendix.Body == null || Appendix.Body.State == null) return;
            SoftBodyObject body = Appendix.Body;
            SoftBodyState s = body.State;
            if (!ReferenceEquals(_restCentroidState, s))
            {
                _appendixRestCentroid = RestCentroid(body);
                _restCentroidState = s;
            }
            int count = Appendix.Model.CountPieces(_pieceOf);
            AppendixPieces = count;
            if (count < 2) return;
            int n = Math.Min(s.ParticleCount, _pieceOf.Count);
            var held = new bool[count];
            var sizes = new int[count];
            for (int i = 0; i < n; i++)
            {
                sizes[_pieceOf[i]]++;
                if ((s.Flags[i] & ParticleFlags.Pinned) != 0 || (s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f)) held[_pieceOf[i]] = true;
            }
            int free = -1;
            for (int k = 0; k < count; k++)
            {
                if (held[k]) continue;
                if (free < 0 || sizes[k] > sizes[free]) free = k;
            }
            if (free < 0) return;
            Vector3 sum = Vector3.zero;
            for (int i = 0; i < n; i++)
            {
                if (_pieceOf[i] != free) continue;
                _freeParticles.Add(i);
                sum += body.GetParticleWorldPosition(i);
            }
            FreePieceFraction = n > 0 ? (float)_freeParticles.Count / n : 0f;
            FreePieceCentroid = _freeParticles.Count > 0 ? sum / _freeParticles.Count : Vector3.zero;
            FreePieceDistance = Vector3.Distance(FreePieceCentroid, _appendixRestCentroid);
        }

        /// <summary>The particles of the free piece found by the last <see cref="ComputePieces"/>.</summary>
        public IReadOnlyList<int> FreePieceParticles => _freeParticles;

        /// <summary>For logs: the wall incisions, how deep they are cut and the wound opening now.</summary>
        public string WoundReport()
        {
            if (Wall == null || Wall.Model == null) return "no wall";
            MeasureWall();
            LayeredTissueModel m = Wall.Model;
            int open = 0, through = 0;
            foreach (IncisionRecord rec in m.Incisions.Incisions)
                for (int i = 0; i < rec.Count; i++)
                {
                    if (!rec.IsOpen(i)) continue;
                    open++;
                    if (rec.Levels[i] >= m.LevelCount) through++;
                }
            return "wall incisions " + m.Incisions.Count + ", open points " + open + " (through the wall " + through + "), cut through the skin " +
                   (SkinIncisionLength * 1000f).ToString("0") + " mm, to the muscle bottom " + (MuscleIncisionLength * 1000f).ToString("0") +
                   " mm, wound median " + (WoundSeparation * 1000f).ToString("0.0") + " mm, max " + (WoundSeparationMax * 1000f).ToString("0.0") + " mm";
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
            SkinIncisionLength = MuscleIncisionLength = WoundSeparation = WoundSeparationMax = 0f;
            IleumMaxDisplacement = AppendixMaxDisplacement = 0f;
            AppendixPieces = 0;
            FreePieceFraction = FreePieceDistance = 0f;
            _freeParticles.Clear();
            _restCentroidState = null;
            if (Patient != null) Patient.ResetPatient();
            Restarted?.Invoke(this);
        }

        public string Status()
        {
            return "step " + Step + ", skin cut " + (SkinIncisionLength * 1000f).ToString("0") + " mm, wall cut to the muscle bottom " + (MuscleIncisionLength * 1000f).ToString("0") +
                   " mm, wound " + (WoundSeparation * 1000f).ToString("0") + " mm, ileum moved " + (IleumMaxDisplacement * 1000f).ToString("0") +
                   " mm, appendix moved " + (AppendixMaxDisplacement * 1000f).ToString("0") + " mm, pieces " + AppendixPieces +
                   ", free piece " + (FreePieceFraction * 100f).ToString("0") + " % at " + (FreePieceDistance * 1000f).ToString("0") + " mm";
        }
    }
}
