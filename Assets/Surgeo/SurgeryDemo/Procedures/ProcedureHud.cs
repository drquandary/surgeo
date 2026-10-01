using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Small on screen panel for the full body appendectomy: the steps the procedure has recognised (ticked in
    /// order), what the scripted surgeon is doing, the anatomy layer, the frame time and the keys. H hides it
    /// (DLSS 5 re-draws text too, so hide it for clean captures; -surgeo-hud 0 starts hidden).
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Procedure HUD")]
    public class ProcedureHud : MonoBehaviour
    {
        public AppendectomyProcedure Procedure;
        public ScriptedSurgeon Surgeon;
        public AnatomyLayers Layers;
        public bool Visible = true;
        [Tooltip("Panel width as a share of the screen height.")]
        public float Scale = 1f;

        private GUIStyle _title, _line, _small;
        private float _frameMs;
        private int _styleHeight;

        private void Start()
        {
            string arg = SurgeoCommandLine.Value("-surgeo-hud");
            if (arg == "0" || arg == "off") Visible = false;
        }

        private void Update()
        {
            if (SurgeoInput.KeyDown(SurgeoKey.H)) Visible = !Visible;
            float ms = Time.unscaledDeltaTime * 1000f;
            _frameMs = _frameMs <= 0f ? ms : Mathf.Lerp(_frameMs, ms, 0.05f);
        }

        private void EnsureStyles()
        {
            if (_title != null && _styleHeight == Screen.height) return;
            _styleHeight = Screen.height;
            int size = Mathf.Max(11, Mathf.RoundToInt(Screen.height / 62f * Scale));
            _title = new GUIStyle(GUI.skin.label) { fontSize = size + 3, fontStyle = FontStyle.Bold, richText = true };
            _line = new GUIStyle(GUI.skin.label) { fontSize = size, richText = true };
            _small = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(10, size - 2), richText = true };
            _title.normal.textColor = _line.normal.textColor = _small.normal.textColor = Color.white;
        }

        private void OnGUI()
        {
            if (!Visible) return;
            EnsureStyles();
            float lh = _line.fontSize * 1.45f;
            float w = _line.fontSize * 24f;
            int rows = AppendectomyProcedure.StepTitles.Length + 7;
            float th = _title.fontSize * 1.6f; // the title font is larger: a line height of its own keeps its descenders
            var box = new Rect(12f, 12f, w, lh * (rows - 1) + th + 16f + _line.fontSize * 0.3f);
            Color old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = old;
            float y = box.y + 6f + _line.fontSize * 0.3f;
            GUI.Label(new Rect(box.x + 10f, y, w, th), "Appendectomy (full body)", _title); y += th;
            AppendectomyStep step = Procedure != null ? Procedure.Step : AppendectomyStep.NotStarted;
            for (int i = 1; i < AppendectomyProcedure.StepTitles.Length; i++)
            {
                bool done = (int)step >= i;
                string mark = done ? "<color=#7CFC7C>[x]</color> " : "<color=#999999>[ ]</color> ";
                GUI.Label(new Rect(box.x + 10f, y, w, lh), mark + AppendectomyProcedure.StepTitles[i], _line); y += lh;
            }
            y += lh * 0.3f;
            string phase = Surgeon != null ? Surgeon.Phase + (Surgeon.Paused ? " (paused)" : "") : "";
            GUI.Label(new Rect(box.x + 10f, y, w, lh), "Surgeon: " + phase, _line); y += lh;
            if (Layers != null) { GUI.Label(new Rect(box.x + 10f, y, w, lh), "Layer: " + Layers.CurrentName, _line); y += lh; }
            GUI.Label(new Rect(box.x + 10f, y, w, lh), "Frame " + _frameMs.ToString("0.0") + " ms", _small); y += lh;
            GUI.Label(new Rect(box.x + 10f, y, w, lh * 2f), "P play / pause   Backspace reset   L layers   H hide\nF1-F4 views   middle drag orbit   W/S zoom", _small);
        }
    }
}
