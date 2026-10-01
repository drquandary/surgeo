using System;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Turns an analysis into a list of human readable issues, each tagged with the repair step that fixes it.
    /// Used by the inspector validator window and the command line tool before a build.
    /// </summary>
    public static class MeshValidator
    {
        /// <summary>Triangle counts above this multiple of the target are flagged as dense (informational).</summary>
        public const float DenseFactor = 4f;
        public const float NonUniformAspectRatio = 50f;
        /// <summary>Largest dimension below this (metres) or above <see cref="HugeDimension"/> looks like a unit mistake.</summary>
        public const float TinyDimension = 0.001f;
        public const float HugeDimension = 100f;

        public static ValidationResult Validate(MeshData mesh, BuildSettings settings) =>
            Validate(mesh, settings, SoftBodyMeshAnalyzer.Analyze(mesh, settings));

        /// <summary>Validates against an analysis that was already computed (avoids analysing twice).</summary>
        public static ValidationResult Validate(MeshData mesh, BuildSettings settings, MeshAnalysisReport analysis)
        {
            settings ??= new BuildSettings();
            analysis ??= SoftBodyMeshAnalyzer.Analyze(mesh, settings);
            var result = new ValidationResult { Analysis = analysis };
            result.EffectiveMode = settings.Mode != SimulationMode.Auto ? settings.Mode : analysis.RecommendedMode;
            result.EstimatedQuestCostMs = analysis.EstimatedQuestCostMs();
            var a = analysis;

            if (a.TriangleCount == 0 || a.ValidTriangleCount == 0 || a.Classification == GeometryClass.Invalid)
            {
                Add(result, MessageLevel.Error, ValidationCode.NoTriangles,
                    a.TriangleCount == 0 ? "The mesh has no triangles." : "No usable triangles (all degenerate, out of range or zero area).", false, null);
            }
            if (a.OutOfRangeTriangleCount > 0)
                Add(result, MessageLevel.Warning, ValidationCode.OutOfRangeIndices,
                    a.OutOfRangeTriangleCount + " triangles reference vertices outside the vertex range or non finite vertices.", true, "ValidateIndices");
            if (a.NaNVertexCount > 0)
                Add(result, MessageLevel.Warning, ValidationCode.NaNPositions,
                    a.NaNVertexCount + " vertices have NaN or infinite coordinates; triangles using them are dropped.", true, "ValidateIndices");
            if (a.DuplicateVertexCount > 0)
                Add(result, MessageLevel.Info, ValidationCode.DuplicateVertices,
                    a.DuplicateVertexCount + " duplicate vertices (within " + settings.WeldToleranceRelative + " x diagonal) will be welded.", true, "WeldVertices");
            if (a.DegenerateTriangleCount > 0)
                Add(result, MessageLevel.Warning, ValidationCode.DegenerateTriangles,
                    a.DegenerateTriangleCount + " degenerate triangles (repeated index, zero area or quality below " + settings.MinTriangleQuality + ").", true, "RemoveDegenerateTriangles");
            if (a.NonManifoldEdgeCount > 0)
                Add(result, MessageLevel.Warning, ValidationCode.NonManifoldEdges,
                    a.NonManifoldEdgeCount + " non manifold edges (shared by more than two triangles). Dangling fins are removed automatically; internal walls are not.", true, "RemoveDanglingFins");
            if (a.BoundaryEdgeCount > 0 && a.ValidTriangleCount > 0)
            {
                bool volume = result.EffectiveMode == SimulationMode.Volume;
                bool small = a.Classification == GeometryClass.NearlyClosed;
                string msg = a.BoundaryEdgeCount + " boundary edges in " + a.BoundaryLoopCount + " loops (" + (a.BoundaryEdgeFraction * 100f).ToString("0.##") + "% of edges). ";
                msg += volume
                    ? "Volume mode needs a closed surface; small holes are closed automatically, larger ones are not."
                    : "Open surfaces are simulated as cloth like sheets.";
                Add(result, volume ? MessageLevel.Warning : MessageLevel.Info, ValidationCode.OpenBoundary, msg, small, small ? "CloseSmallHoles" : null);
            }
            if (a.ComponentCount > 1)
            {
                bool tinyOnly = a.SignificantComponentCount <= 1;
                Add(result, tinyOnly ? MessageLevel.Info : MessageLevel.Warning, ValidationCode.MultipleComponents,
                    a.ComponentCount + " connected components (" + a.SignificantComponentCount + " significant). " +
                    (tinyOnly ? "Tiny fragments are dropped automatically." : "Each piece is simulated as its own body sharing one asset; consider splitting the model."),
                    tinyOnly, tinyOnly ? "DropTinyComponents" : null);
            }
            if (a.WindingInconsistentEdges > 0)
                Add(result, MessageLevel.Warning, ValidationCode.InconsistentWinding,
                    a.WindingInconsistentEdges + " edges have neighbouring triangles wound in opposite directions.", true, "FixWinding");
            if (a.WindingLooksInverted)
                Add(result, MessageLevel.Warning, ValidationCode.InvertedWinding,
                    "The closed surface has negative volume: normals point inward.", true, "FixWinding");
            if (settings.TargetSurfaceTriangles > 0 && a.TriangleCount > settings.TargetSurfaceTriangles * DenseFactor)
                Add(result, MessageLevel.Info, ValidationCode.TooDense,
                    a.TriangleCount + " triangles is far above the simulation target of " + settings.TargetSurfaceTriangles + "; the surface will be simplified (the render mesh keeps full detail).", false, null);
            if (a.ThinTriangleCount > 0)
                Add(result, MessageLevel.Info, ValidationCode.VeryThinTriangles,
                    a.ThinTriangleCount + " very thin triangles (quality below " + ProcessingUtil.ThinTriangleQuality + "). They simulate poorly and are usually removed by simplification.", false, null);

            Vec3 size = a.Bounds.Size;
            float maxDim = size.MaxComponent, minDim = size.MinComponent;
            float midDim = size.x + size.y + size.z - maxDim - minDim;
            bool flat = minDim <= maxDim * 1e-6f;
            float stretch = flat ? (midDim > 0f ? maxDim / midDim : 1f) : a.AspectRatio;
            if (maxDim > 0f && stretch > NonUniformAspectRatio)
                Add(result, MessageLevel.Info, ValidationCode.NonUniformScaleHint,
                    "Bounds aspect ratio is " + stretch.ToString("0.#") + ": the mesh may carry a baked non uniform scale, which distorts constraints.", false, null);
            if (maxDim > 0f && (maxDim < TinyDimension || maxDim > HugeDimension))
                Add(result, MessageLevel.Warning, ValidationCode.TinyOrHugeScale,
                    "Largest dimension is " + maxDim.ToString("0.####") + " units. Surgeo expects metres; check the import scale (BodyParts3D models are in millimetres). " +
                    (settings.NormalizeLargestDimensionTo > 0f ? "NormalizeLargestDimensionTo rescales it to " + settings.NormalizeLargestDimensionTo + " m." : "Set NormalizeLargestDimensionTo to rescale automatically."),
                    settings.NormalizeLargestDimensionTo > 0f, settings.NormalizeLargestDimensionTo > 0f ? "NormalizeScale" : null);
            if (!a.HasNormals)
                Add(result, MessageLevel.Info, ValidationCode.MissingNormals, "No vertex normals; they are recalculated.", true, "RecalculateNormals");
            if (!a.HasUVs)
                Add(result, MessageLevel.Info, ValidationCode.MissingUVs, "No UVs; textures cannot be mapped onto the simulated surface.", false, null);
            return result;
        }

        private static void Add(ValidationResult r, MessageLevel level, ValidationCode code, string message, bool fix, string fixName)
        {
            r.Issues.Add(new ValidationIssue { Severity = level, Code = code, Message = message, AutoFixAvailable = fix, FixName = fixName });
        }
    }
}
