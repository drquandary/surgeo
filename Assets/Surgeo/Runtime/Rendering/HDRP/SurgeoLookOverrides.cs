using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Player flags to check variants of the look without a rebuild (PC, HDRP). Each change is logged.
    ///   -surgeo-light-set "Name:I=12.8,R=0.25,O=26,P=40;Name2:I=0.6"  per light whose game object (or its parent) is
    ///       called Name (an underscore stands for a space):
    ///       intensity I (the light's unit: candela, lux for a directional light), shape radius R (m; soft shadows),
    ///       spot angle O (degrees) and inner spot percent P (HDRP's inner cone, a share of the spot angle).
    ///   -surgeo-exposure EV100  fixed exposure on every volume in the scene;
    ///   -surgeo-sky-exposure EV  gradient sky exposure on every volume in the scene;
    ///   -surgeo-material-set "Name:_Prop=a/b/c/d|_Prop2=x;Name2:..."  float or vector properties (components split by
    ///       '/' or spaces) of every material called Name that a renderer in the scene uses (the shared material, so
    ///       every renderer with it changes).
    ///   -surgeo-volume-set "Volume_Name:Component.param=value|Component.param2=a/b/c/d;..."  parameters of the volume
    ///       components of every volume called Name (its game object; an underscore stands for a space): the component
    ///       (by type name, for example Tonemapping, Exposure, ScreenSpaceAmbientOcclusion, LiftGammaGain) is added to
    ///       the profile when it has none; the value is a number, true or false, an enum name or number, or a vector or
    ///       colour split by '/'.
    /// </summary>
    public static class SurgeoLookOverrides
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Apply()
        {
            string lights = SurgeoCommandLine.RawValue("-surgeo-light-set");
            if (!string.IsNullOrEmpty(lights)) SetLights(lights);
            string ev = SurgeoCommandLine.Value("-surgeo-exposure"), sky = SurgeoCommandLine.Value("-surgeo-sky-exposure");
            if (!string.IsNullOrEmpty(ev) || !string.IsNullOrEmpty(sky)) SetVolumes(ev, sky);
            string mats = SurgeoCommandLine.RawValue("-surgeo-material-set");
            if (!string.IsNullOrEmpty(mats)) SetMaterials(mats);
            string vols = SurgeoCommandLine.RawValue("-surgeo-volume-set");
            if (!string.IsNullOrEmpty(vols)) SetVolumeParameters(vols);
        }

        static System.Type VolumeComponentType(string name)
        {
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                System.Type[] types;
                try { types = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types; }
                foreach (System.Type t in types)
                    if (t != null && t.Name == name && typeof(VolumeComponent).IsAssignableFrom(t) && !t.IsAbstract) return t;
            }
            return null;
        }

        static object ParseValue(System.Type type, string text)
        {
            string[] parts = text.Split(new[] { '/', ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
            float F(int i) => i < parts.Length && float.TryParse(parts[i], NumberStyles.Float, Inv, out float f) ? f : 0f;
            if (type == typeof(float)) return F(0);
            if (type == typeof(int)) return (int)F(0);
            if (type == typeof(bool)) return text.Trim() == "1" || text.Trim().ToLowerInvariant() == "true";
            if (type.IsEnum) return System.Enum.Parse(type, text.Trim(), true);
            if (type == typeof(Vector2)) return new Vector2(F(0), F(1));
            if (type == typeof(Vector3)) return new Vector3(F(0), F(1), F(2));
            if (type == typeof(Vector4)) return new Vector4(F(0), F(1), F(2), F(3));
            if (type == typeof(Color)) return new Color(F(0), F(1), F(2), parts.Length > 3 ? F(3) : 1f);
            return null;
        }

        static void SetVolumeParameters(string list)
        {
            foreach (string entry in list.Split(';'))
            {
                int c = entry.IndexOf(':');
                if (c <= 0) continue;
                string name = entry.Substring(0, c).Trim().Replace('_', ' ');
                int found = 0;
                foreach (Volume v in Object.FindObjectsByType<Volume>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (v.name != name || v.sharedProfile == null) continue;
                    found++;
                    VolumeProfile profile = v.sharedProfile;
                    foreach (string kv in entry.Substring(c + 1).Split('|'))
                    {
                        int eq = kv.IndexOf('='), dot = kv.IndexOf('.');
                        if (eq <= 0 || dot <= 0 || dot > eq) continue;
                        string compName = kv.Substring(0, dot).Trim(), paramName = kv.Substring(dot + 1, eq - dot - 1).Trim(), text = kv.Substring(eq + 1);
                        System.Type t = VolumeComponentType(compName);
                        if (t == null) { Debug.LogWarning("Surgeo: -surgeo-volume-set: no volume component " + compName + "."); continue; }
                        if (!profile.TryGet(t, out VolumeComponent comp)) comp = profile.Add(t, false);
                        comp.active = true;
                        var field = t.GetField(paramName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        object param = field != null ? field.GetValue(comp) : null;
                        System.Reflection.PropertyInfo valueProp = null;
                        if (param != null)
                            foreach (var pi in param.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                                if (pi.Name == "value") { valueProp = pi; break; }
                        object value = valueProp != null ? ParseValue(valueProp.PropertyType, text) : null;
                        var over = param != null && value != null ? param.GetType().GetMethod("Override", new[] { valueProp.PropertyType }) : null;
                        if (over == null) { Debug.LogWarning("Surgeo: -surgeo-volume-set: cannot set " + compName + "." + paramName + " to " + text + "."); continue; }
                        over.Invoke(param, new[] { value });
                        Debug.Log("Surgeo: volume '" + v.name + "': " + compName + "." + paramName + " = " + text + " (-surgeo-volume-set).");
                    }
                }
                if (found == 0) Debug.LogWarning("Surgeo: -surgeo-volume-set: no volume called '" + name + "'.");
            }
        }

        static void SetLights(string list)
        {
            foreach (string entry in list.Split(';'))
            {
                int c = entry.IndexOf(':');
                if (c <= 0) continue;
                // Player arguments have no spaces: an underscore stands for a space in the name.
                string name = entry.Substring(0, c).Trim().Replace('_', ' ');
                int found = 0;
                foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (l.gameObject.name != name && (l.transform.parent == null || l.transform.parent.name != name)) continue;
                    found++;
                    var hd = l.GetComponent<HDAdditionalLightData>();
                    float angle = l.spotAngle, percent = hd != null ? hd.innerSpotPercent : 0f;
                    foreach (string kv in entry.Substring(c + 1).Split(','))
                    {
                        string[] p = kv.Split('=');
                        if (p.Length != 2 || !float.TryParse(p[1].Trim(), NumberStyles.Float, Inv, out float v)) continue;
                        switch (p[0].Trim())
                        {
                            case "I":
                                l.intensity = v;
                                var keep = l.GetComponent<SurgeoHdrpLight>();
                                if (keep != null) keep.Intensity = v;
                                break;
                            case "R": if (hd != null) { hd.shapeRadius = v; } break;
                            case "O": angle = v; break;
                            case "P": percent = v; break;
                        }
                    }
                    if (l.type == LightType.Spot)
                    {
                        if (hd != null) hd.SetSpotAngle(angle, percent);
                        else l.spotAngle = angle;
                    }
                    Debug.Log("Surgeo: light '" + l.name + "' (" + name + "): intensity " + l.intensity.ToString("0.###", Inv) + (hd != null ? ", shape radius " + hd.shapeRadius.ToString("0.###", Inv) + " m" : "") +
                              (l.type == LightType.Spot ? ", spot " + l.spotAngle.ToString("0.#", Inv) + " degrees, inner " + (hd != null ? hd.innerSpotPercent : 0f).ToString("0", Inv) + " %" : "") + " (-surgeo-light-set).");
                }
                if (found == 0) Debug.LogWarning("Surgeo: -surgeo-light-set: no light called '" + name + "'.");
            }
        }

        static void SetVolumes(string ev, string sky)
        {
            foreach (Volume v in Object.FindObjectsByType<Volume>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                VolumeProfile p = v.sharedProfile;
                if (p == null) continue;
                if (!string.IsNullOrEmpty(ev) && float.TryParse(ev, NumberStyles.Float, Inv, out float e) && p.TryGet(out Exposure exposure))
                {
                    exposure.mode.Override(ExposureMode.Fixed);
                    exposure.fixedExposure.Override(e);
                    Debug.Log("Surgeo: volume '" + v.name + "': fixed exposure " + e.ToString("0.00", Inv) + " (-surgeo-exposure).");
                }
                if (!string.IsNullOrEmpty(sky) && float.TryParse(sky, NumberStyles.Float, Inv, out float s) && p.TryGet(out GradientSky gradient))
                {
                    gradient.exposure.Override(s);
                    Debug.Log("Surgeo: volume '" + v.name + "': gradient sky exposure " + s.ToString("0.00", Inv) + " (-surgeo-sky-exposure).");
                }
            }
        }

        static void SetMaterials(string list)
        {
            foreach (string entry in list.Split(';'))
            {
                int c = entry.IndexOf(':');
                if (c <= 0) continue;
                string name = entry.Substring(0, c).Trim();
                var done = new System.Collections.Generic.HashSet<Material>();
                foreach (Renderer r in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    foreach (Material m in r.sharedMaterials)
                    {
                        if (m == null || m.name != name || !done.Add(m)) continue;
                        foreach (string kv in entry.Substring(c + 1).Split('|'))
                        {
                            string[] p = kv.Split('=');
                            if (p.Length != 2) continue;
                            string prop = p[0].Trim();
                            string[] parts = p[1].Trim().Split(new[] { ' ', '/' }, System.StringSplitOptions.RemoveEmptyEntries);
                            var f = new float[4];
                            int n = 0;
                            foreach (string part in parts)
                                if (n < 4 && float.TryParse(part, NumberStyles.Float, Inv, out float x)) f[n++] = x;
                            if (n == 0 || !m.HasProperty(prop)) { Debug.LogWarning("Surgeo: -surgeo-material-set: cannot set " + prop + " on " + name + "."); continue; }
                            if (n == 1) m.SetFloat(prop, f[0]);
                            else m.SetVector(prop, new Vector4(f[0], f[1], f[2], f[3]));
                            Debug.Log("Surgeo: material '" + name + "': " + prop + " = " + p[1].Trim() + " (-surgeo-material-set).");
                        }
                    }
                if (done.Count == 0) Debug.LogWarning("Surgeo: -surgeo-material-set: no material called '" + name + "' in use.");
            }
        }
    }
}
