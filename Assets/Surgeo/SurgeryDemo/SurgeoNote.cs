using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// A text note attached to a scene object (controls, what the scene shows, known limitations). The editor draws it
    /// as a help box; the demo UI can read <see cref="Text"/>. Carries no behaviour.
    /// </summary>
    [AddComponentMenu("Surgeo/Note")]
    [DisallowMultipleComponent]
    public class SurgeoNote : MonoBehaviour
    {
        public string Title = "Surgeo";
        [TextArea(4, 20)] public string Text = "";
        [Tooltip("Print the note to the console when the scene starts.")]
        public bool LogOnStart = false;

        private void Start()
        {
            if (LogOnStart && !string.IsNullOrEmpty(Text)) Debug.Log("[Surgeo] " + Title + "\n" + Text, this);
        }
    }
}
