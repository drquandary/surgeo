using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Shows the full body patient in layers (key L cycles): the surgical view with the drape, the whole skin without
    /// the drape, the muscles (skin and hair hidden), and the organs and skeleton (muscles and fibrous tissue hidden
    /// too). Parts are found by their look group under the patient root (one child per look, named like
    /// "Skin" or "Muscle"). Only renderers are switched: soft bodies keep simulating when their renderer is hidden
    /// if they are set to simulate when invisible.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Anatomy Layers")]
    public class AnatomyLayers : MonoBehaviour
    {
        [Serializable]
        public struct Mode
        {
            public string Name;
            public bool ShowDrape;
            [Tooltip("Look groups hidden in this mode.")]
            public string[] HiddenLooks;
        }

        [Tooltip("Parent of the look groups (the patient root).")]
        public Transform Patient;
        [Tooltip("Drape renderers shown only in modes with ShowDrape.")]
        public Renderer[] Drape = Array.Empty<Renderer>();
        public Mode[] Modes =
        {
            new Mode { Name = "Surgical view", ShowDrape = true, HiddenLooks = Array.Empty<string>() },
            new Mode { Name = "Skin (no drape)", ShowDrape = false, HiddenLooks = Array.Empty<string>() },
            new Mode { Name = "Muscles", ShowDrape = false, HiddenLooks = new[] { "Skin", "Hair" } },
            new Mode { Name = "Organs and skeleton", ShowDrape = false, HiddenLooks = new[] { "Skin", "Hair", "Muscle", "Tendon" } }
        };
        public int StartMode = 0;

        public int Current { get; private set; }
        public string CurrentName => Modes != null && Modes.Length > 0 ? Modes[Current].Name : "";

        private readonly Dictionary<string, Renderer[]> _groups = new Dictionary<string, Renderer[]>();

        private void Start()
        {
            CollectGroups();
            string arg = SurgeoCommandLine.Value("-surgeo-layers");
            int start = StartMode;
            if (arg != null && int.TryParse(arg, out int v)) start = v - 1;
            SetMode(start);
        }

        private void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.L)) SetMode(Current + 1);
        }

        private void CollectGroups()
        {
            _groups.Clear();
            if (Patient == null) return;
            foreach (Transform child in Patient) _groups[child.name] = child.GetComponentsInChildren<Renderer>(true);
        }

        /// <summary>Applies mode index (wraps around).</summary>
        public void SetMode(int index)
        {
            if (Modes == null || Modes.Length == 0) return;
            if (_groups.Count == 0) CollectGroups();
            Current = ((index % Modes.Length) + Modes.Length) % Modes.Length;
            Mode mode = Modes[Current];
            var hidden = new HashSet<string>(mode.HiddenLooks ?? Array.Empty<string>());
            foreach (var kv in _groups)
            {
                bool show = !hidden.Contains(kv.Key);
                foreach (Renderer r in kv.Value) if (r != null) r.enabled = show;
            }
            if (Drape != null) foreach (Renderer r in Drape) if (r != null) r.enabled = mode.ShowDrape;
        }
    }
}
