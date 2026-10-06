using UnityEditor;
using UnityEngine;

namespace Surgeo.Editor
{
    /// <summary>
    /// One click project setup (menu Surgeo/Setup Project): adds the layers the physics hands and tools expect,
    /// sets the fixed time step to the Quest display rate and raises the physics solver iterations. Every step is
    /// idempotent, so running it twice changes nothing the second time.
    /// </summary>
    public static class SurgeoLayerSetup
    {
        public const string PhysicsHandLayer = "PhysicsHand";
        public const string SurgicalToolLayer = "SurgicalTool";
        public const string SoftBodyLayer = "SoftBody";
        /// <summary>Instruments that hold tissue (the forceps): the tissue they hold does not collide with them.</summary>
        public const string GraspingToolLayer = "GraspingTool";
        /// <summary>Colliders of the static anatomy round the operation (full body scene): the clipping probe and soft bodies that are asked to collide with it.</summary>
        public const string OperativeFieldLayer = "OperativeField";
        /// <summary>The volume of the laparoscope's picture (Endoscope): the camera reads it only in the scope view.</summary>
        public const string ScopeVolumeLayer = "ScopeVolume";
        /// <summary>Quest 3 runs the display at 72 Hz; one physics step per frame keeps hands and soft bodies in phase.</summary>
        public const float QuestFixedTimeStep = 1f / 72f;
        public static readonly string[] RequiredLayers = { PhysicsHandLayer, SurgicalToolLayer, SoftBodyLayer, OperativeFieldLayer, GraspingToolLayer, ScopeVolumeLayer };

        [MenuItem("Surgeo/Setup Project", priority = 0)]
        public static void SetupMenu()
        {
            int added = 0;
            foreach (string layer in RequiredLayers) if (TryAddLayer(layer)) added++;
            bool timeChanged = ApplyPhysicsSettings();
            Debug.Log("Surgeo: project setup done. Layers added: " + added + (timeChanged ? ", fixed time step set to 1/72 s." : "."));
        }

        /// <summary>True when the layer exists in the project's TagManager.</summary>
        public static bool HasLayer(string layerName) => LayerMask.NameToLayer(layerName) >= 0;

        /// <summary>
        /// Adds a user layer (slots 8 to 31) with the given name. Returns true when it was added, false when it already
        /// existed or no slot was free.
        /// </summary>
        public static bool TryAddLayer(string layerName)
        {
            if (string.IsNullOrEmpty(layerName) || HasLayer(layerName)) return false;
            Object[] assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset");
            if (assets == null || assets.Length == 0 || assets[0] == null)
            {
                Debug.LogWarning("Surgeo: ProjectSettings/TagManager.asset not found; add the layer '" + layerName + "' by hand in Project Settings > Tags and Layers.");
                return false;
            }
            var tagManager = new SerializedObject(assets[0]);
            SerializedProperty layers = tagManager.FindProperty("layers");
            if (layers == null || !layers.isArray)
            {
                Debug.LogWarning("Surgeo: unexpected TagManager layout; add the layer '" + layerName + "' by hand.");
                return false;
            }
            for (int i = 8; i < layers.arraySize && i < 32; i++)
            {
                SerializedProperty slot = layers.GetArrayElementAtIndex(i);
                if (!string.IsNullOrEmpty(slot.stringValue)) continue;
                slot.stringValue = layerName;
                tagManager.ApplyModifiedProperties();
                AssetDatabase.SaveAssets();
                return true;
            }
            Debug.LogWarning("Surgeo: no free user layer slot for '" + layerName + "'.");
            return false;
        }

        /// <summary>Fixed step 1/72 s (only when the project still uses the 0.02 s default) and 12 / 4 solver iterations. Returns true when the time step changed.</summary>
        public static bool ApplyPhysicsSettings()
        {
            bool changed = false;
            if (Mathf.Abs(Time.fixedDeltaTime - 0.02f) < 1e-6f)
            {
                Time.fixedDeltaTime = QuestFixedTimeStep;
                changed = true;
            }
            if (Physics.defaultSolverIterations < 12) Physics.defaultSolverIterations = 12;
            if (Physics.defaultSolverVelocityIterations < 4) Physics.defaultSolverVelocityIterations = 4;
            return changed;
        }

        /// <summary>Every required layer exists.</summary>
        public static bool IsSetUp()
        {
            foreach (string layer in RequiredLayers) if (!HasLayer(layer)) return false;
            return true;
        }
    }
}
