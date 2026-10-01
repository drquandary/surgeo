using UnityEditor;
using UnityEngine;
using Surgeo.Demo;

namespace Surgeo.Editor
{
    /// <summary>Shows a <see cref="SurgeoNote"/> as a help box above its fields.</summary>
    [CustomEditor(typeof(SurgeoNote))]
    public class SurgeoNoteEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            var note = (SurgeoNote)target;
            if (!string.IsNullOrEmpty(note.Text))
            {
                EditorGUILayout.LabelField(note.Title, EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(note.Text, MessageType.None);
                EditorGUILayout.Space();
            }
            DrawDefaultInspector();
        }
    }
}
