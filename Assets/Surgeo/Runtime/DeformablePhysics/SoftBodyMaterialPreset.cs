using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A <see cref="MaterialPresetData"/> as an asset so it can be edited in the inspector and shared between objects.
    /// The Data class is [Serializable] with public fields, so Unity serializes it inline.
    /// </summary>
    [CreateAssetMenu(menuName = "Surgeo/Soft Body Material Preset", fileName = "SoftBodyMaterial")]
    public class SoftBodyMaterialPreset : ScriptableObject
    {
        public MaterialPresetData Data = MaterialPresetData.GenericSoft();

        public static SoftBodyMaterialPreset CreateFrom(MaterialPresetData d)
        {
            var preset = CreateInstance<SoftBodyMaterialPreset>();
            preset.Data = d != null ? d.Clone() : MaterialPresetData.GenericSoft();
            preset.name = preset.Data.Name;
            return preset;
        }

        /// <summary>Loads one of the thirteen built in presets by name (GenericSoft when unknown).</summary>
        public static SoftBodyMaterialPreset CreateBuiltIn(string presetName) => CreateFrom(MaterialPresetData.ByName(presetName));
    }
}
