using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Processing
{
    /// <summary>Stable identifiers for validator findings (the inspector keys its fix buttons on these).</summary>
    public enum ValidationCode
    {
        NoTriangles,
        OutOfRangeIndices,
        NaNPositions,
        DuplicateVertices,
        DegenerateTriangles,
        NonManifoldEdges,
        OpenBoundary,
        MultipleComponents,
        InconsistentWinding,
        InvertedWinding,
        TooDense,
        VeryThinTriangles,
        NonUniformScaleHint,
        TinyOrHugeScale,
        MissingNormals,
        MissingUVs
    }

    [Serializable]
    public struct ValidationIssue
    {
        public MessageLevel Severity;
        public ValidationCode Code;
        public string Message;
        /// <summary>True when a single <see cref="SoftBodyMeshRepair"/> step (named in FixName) resolves the issue.</summary>
        public bool AutoFixAvailable;
        /// <summary>Name of the repair step that fixes the issue, for example "WeldVertices", or null.</summary>
        public string FixName;

        public override string ToString() => "[" + Severity + "] " + Code + ": " + Message + (AutoFixAvailable ? " (fix: " + FixName + ")" : "");
    }

    /// <summary>Everything the validator found, plus the analysis it was based on.</summary>
    [Serializable]
    public sealed class ValidationResult
    {
        public List<ValidationIssue> Issues = new List<ValidationIssue>();
        public MeshAnalysisReport Analysis;
        /// <summary>The mode the pipeline would use: settings.Mode unless Auto, then the analyzer's recommendation.</summary>
        public SimulationMode EffectiveMode;
        /// <summary>Estimated solver cost per frame on a Quest 3 class CPU (same formula as BuildReport).</summary>
        public float EstimatedQuestCostMs;

        public bool HasErrors { get { foreach (var i in Issues) if (i.Severity == MessageLevel.Error) return true; return false; } }
        public bool HasWarnings { get { foreach (var i in Issues) if (i.Severity == MessageLevel.Warning) return true; return false; } }
        public bool IsUsable => !HasErrors;

        public bool Has(ValidationCode code) { foreach (var i in Issues) if (i.Code == code) return true; return false; }

        public ValidationIssue? Find(ValidationCode code)
        {
            foreach (var i in Issues) if (i.Code == code) return i;
            return null;
        }

        public int Count(MessageLevel level) { int n = 0; foreach (var i in Issues) if (i.Severity == level) n++; return n; }

        public string ToText()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append(IsUsable ? "Mesh is usable" : "Mesh is NOT usable").Append(": ")
              .Append(Count(MessageLevel.Error)).Append(" errors, ").Append(Count(MessageLevel.Warning)).Append(" warnings, ")
              .Append(Count(MessageLevel.Info)).Append(" notes.\n");
            if (Analysis != null)
            {
                sb.Append("Class ").Append(Analysis.Classification).Append(", effective mode ").Append(EffectiveMode)
                  .Append(", ").Append(Analysis.TriangleCount).Append(" tris -> about ").Append(Analysis.EstimatedSimulationTriangles)
                  .Append(" simulated, ").Append(Analysis.EstimatedParticles).Append(" particles, estimated Quest cost ")
                  .Append(EstimatedQuestCostMs.ToString("0.00", inv)).Append(" ms/frame.\n");
            }
            for (int i = 0; i < Issues.Count; i++) sb.Append(Issues[i]).Append('\n');
            return sb.ToString();
        }

        public override string ToString() => ToText();
    }
}
