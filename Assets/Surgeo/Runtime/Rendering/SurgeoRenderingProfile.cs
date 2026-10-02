using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Picks the shader quality tier before the first scene loads. Android (Quest) gets the SURGEO_QUALITY_LOW shader
    /// keyword (Surgeo/Tissue then drops its second texture octave, relief and transmission) and cameras without HDR
    /// post processing; every other platform gets the full tissue shading. The pipeline asset itself (shadows, MSAA,
    /// SSAO) comes from the quality level of the platform, which Surgeo > Rendering > Setup Realistic Rendering assigns.
    /// Command line: -surgeo-quality low|high overrides the automatic shader tier (to preview the Quest shading on a PC).
    /// </summary>
    public static class SurgeoRenderingProfile
    {
        public const string LowQualityKeyword = "SURGEO_QUALITY_LOW";

        /// <summary>True when the Quest (low) tier is active.</summary>
        public static bool IsLowQuality { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize()
        {
            bool low = Application.platform == RuntimePlatform.Android;
            string arg = SurgeoCommandLine.Value("-surgeo-quality");
            if (arg == "low") low = true;
            else if (arg == "high") low = false;
            Apply(low);
        }

        /// <summary>Sets the tier and the global shader keyword.</summary>
        public static void Apply(bool lowQuality)
        {
            IsLowQuality = lowQuality;
            if (lowQuality) Shader.EnableKeyword(LowQualityKeyword);
            else Shader.DisableKeyword(LowQualityKeyword);
        }
    }

    /// <summary>Tiny command line reader shared by the rendering and automation helpers.</summary>
    public static class SurgeoCommandLine
    {
        /// <summary>The argument after name (lower case), or null.</summary>
        public static string Value(string name)
        {
            string[] args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, System.StringComparison.OrdinalIgnoreCase)) return args[i + 1].ToLowerInvariant();
            return null;
        }

        /// <summary>The argument after name exactly as given (paths), or null.</summary>
        public static string RawValue(string name)
        {
            string[] args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, System.StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        public static bool Has(string name)
        {
            foreach (string a in System.Environment.GetCommandLineArgs())
                if (string.Equals(a, name, System.StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// Sets public float, int and bool fields of target from "Name=value,Name=value" (invariant culture) and logs
        /// each with label; unknown names and bad values are logged as warnings and skipped.
        /// </summary>
        public static void SetFields(object target, string list, string label)
        {
            if (target == null || string.IsNullOrEmpty(list)) return;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            foreach (string item in list.Split(','))
            {
                string[] kv = item.Split('=');
                if (kv.Length != 2) continue;
                System.Reflection.FieldInfo f = target.GetType().GetField(kv[0].Trim(), System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (f == null) { UnityEngine.Debug.LogWarning("[Surgeo] " + label + ": no field " + kv[0]); continue; }
                string v = kv[1].Trim();
                if (f.FieldType == typeof(float) && float.TryParse(v, System.Globalization.NumberStyles.Float, ci, out float fv)) f.SetValue(target, fv);
                else if (f.FieldType == typeof(int) && int.TryParse(v, System.Globalization.NumberStyles.Integer, ci, out int iv)) f.SetValue(target, iv);
                else if (f.FieldType == typeof(bool) && bool.TryParse(v, out bool bv)) f.SetValue(target, bv);
                else { UnityEngine.Debug.LogWarning("[Surgeo] " + label + ": cannot set " + kv[0] + " to " + v); continue; }
                UnityEngine.Debug.Log("[Surgeo] " + label + ": " + f.Name + " = " + System.Convert.ToString(f.GetValue(target), ci));
            }
        }
    }
}
