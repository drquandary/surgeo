using System;
using Surgeo.Core.Deformable;
using UnityEngine;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Runtime
{
    /// <summary>
    /// ScriptableObject wrapper around a built <see cref="SoftBodyAssetData"/>. The data is stored as one binary blob
    /// (see <see cref="SoftBodyAssetSerializer"/>) plus a few summary fields for the inspector, and deserialized lazily
    /// on first access. The editor saves it as a .asset next to the scene or prefab; runtime generation keeps it in
    /// memory only.
    /// </summary>
    public class SoftBodyAsset : ScriptableObject
    {
        public string SourceName = "";
        public SimulationMode Mode = SimulationMode.Auto;
        public int ParticleCount;
        public int SurfaceTriangleCount;
        public int RenderVertexCount;
        [TextArea(4, 16)] public string ReportSummary = "";
        public float EstimatedQuestCostMs;

        [SerializeField, HideInInspector] private byte[] _blob;
        [SerializeField, HideInInspector] private int _blobVersion;

        [NonSerialized] private SoftBodyAssetData _cached;
        [NonSerialized] private int _cachedVersion = -1;

        /// <summary>Deserialized data, cached after the first access. Null when the asset is empty or the blob is corrupt.</summary>
        public SoftBodyAssetData Data
        {
            get
            {
                if (_cached != null && _cachedVersion == _blobVersion) return _cached;
                _cached = null;
                if (_blob == null || _blob.Length == 0) return null;
                try
                {
                    _cached = SoftBodyAssetSerializer.Deserialize(_blob);
                    _cachedVersion = _blobVersion;
                }
                catch (Exception ex)
                {
                    Debug.LogError("Surgeo: soft body asset '" + name + "' could not be read: " + ex.Message, this);
                }
                return _cached;
            }
        }

        public bool HasData => (_blob != null && _blob.Length > 0) || _cached != null;

        /// <summary>Byte size of the stored blob (0 when empty).</summary>
        public int BlobSize => _blob != null ? _blob.Length : 0;

        /// <summary>Serializes the data into the blob and refreshes the summary fields. Null clears the asset.</summary>
        public void SetData(SoftBodyAssetData data)
        {
            _cached = data;
            _blobVersion++;
            _cachedVersion = _blobVersion;
            if (data == null)
            {
                _blob = null;
                SourceName = "";
                Mode = SimulationMode.Auto;
                ParticleCount = 0;
                SurfaceTriangleCount = 0;
                RenderVertexCount = 0;
                ReportSummary = "";
                EstimatedQuestCostMs = 0f;
                return;
            }
            _blob = SoftBodyAssetSerializer.Serialize(data);
            SourceName = data.SourceName;
            Mode = data.Mode;
            ParticleCount = data.ParticleCount;
            SurfaceTriangleCount = data.SurfaceTriangleCount;
            RenderVertexCount = data.RenderMesh != null ? data.RenderMesh.VertexCount : 0;
            ReportSummary = data.Report != null ? data.Report.Summary() : "";
            EstimatedQuestCostMs = data.Report != null ? data.Report.EstimatedQuestCostMs() : 0f;
        }

        public void Clear() => SetData(null);

        /// <summary>Creates an in memory asset (not saved) holding the data.</summary>
        public static SoftBodyAsset CreateRuntime(SoftBodyAssetData data, string assetName = null)
        {
            var asset = CreateInstance<SoftBodyAsset>();
            asset.name = assetName ?? (data != null ? data.SourceName + "_softbody" : "softbody");
            asset.SetData(data);
            return asset;
        }
    }
}
