using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A three-level shadow setting for clean (data) scenes, read from the player argument -surgeo-shadow-level N and applied once
    /// when the scene has loaded (nothing happens without the argument, or in a scene with no WorldTissue: the old scenes are left alone).
    ///   0  as built (nothing changes);
    ///   1  the cheaper set: see ApplyLevel1 (edit that method to change what it switches);
    ///   2  all shadows off.
    /// No scene profile or asset is touched: the volume overrides go on a temporary global volume (priority 1000) made here, with its
    /// own profile instance, both destroyed with the scene. The level and what it switched are logged at scene start.
    /// </summary>
    public static class SurgeoShadowLevel
    {
        public const string Arg = "-surgeo-shadow-level";
        /// <summary>Level 1: the directional light's cascade count.</summary>
        public const int Level1Cascades = 1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AtSceneStart()
        {
            string v = SurgeoCommandLine.Value(Arg);
            if (v == null) return;
            if (!int.TryParse(v, out int level)) { Debug.LogWarning("[Surgeo] Shadow level: '" + v + "' is not 0, 1 or 2; using 0."); level = 0; }
            if (Object.FindFirstObjectByType<WorldTissue>() == null) { Debug.Log("[Surgeo] Shadow level " + level + ": not a clean scene (no world tissue); nothing changed."); return; }
            Apply(level);
        }

        /// <summary>Diagnostic only (always, whatever the level; nothing changes): each light with shadows on, with its HDRP contact and screen-space shadow settings.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void LogLightsAtSceneStart()
        {
            var lt = new System.Text.StringBuilder(); int n = 0;
            foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
            {
                if (l.shadows == LightShadows.None || !l.isActiveAndEnabled) continue;
                n++;
                var hd = l.GetComponent<HDAdditionalLightData>();
                lt.Append("\n    ").Append(l.name).Append("  [").Append(l.type).Append(", ").Append(l.shadows);
                if (hd != null) lt.Append(", contact shadows ").Append(hd.useContactShadow.useOverride ? (hd.useContactShadow.@override ? "on" : "off") : "quality level").Append(", screen-space shadows ").Append(hd.useScreenSpaceShadows ? "on" : "off");
                lt.Append("]");
            }
            Debug.Log("[Surgeo] Lights with shadows at scene start: " + n + lt);
        }

        /// <summary>The scope's own lights: ApplyLevel1's test (its lamp, any light under the scope, any under its camera).</summary>
        static HashSet<Light> ScopeLights(out Endoscope scope)
        {
            scope = Object.FindFirstObjectByType<Endoscope>();
            var set = new HashSet<Light>();
            if (scope != null)
            {
                if (scope.Lamp != null) set.Add(scope.Lamp);
                foreach (Light l in scope.GetComponentsInChildren<Light>(true)) set.Add(l);
                Camera cam = scope.Camera != null ? scope.Camera : scope.GetComponentInChildren<Camera>(true);
                if (cam != null) foreach (Light l in cam.GetComponentsInChildren<Light>(true)) set.Add(l);
            }
            return set;
        }

        static string LightPath(Light l)
        {
            string path = l.name; Transform t = l.transform.parent; int depth = 0;
            while (t != null && depth++ < 8) { path = t.name + "/" + path; t = t.parent; }
            return path;
        }

        /// <summary>-surgeo-shadow-scope-only 1 (default off): every light that is not the scope's own loses its shadows; -surgeo-scope-light-only 1 (default off): every light that is not the scope's own is disabled. Each light is logged with its path and whether it was judged the scope's.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void ScopeOnlyAtSceneStart()
        {
            bool noShadow = SurgeoCommandLine.Value("-surgeo-shadow-scope-only") == "1", noLight = SurgeoCommandLine.Value("-surgeo-scope-light-only") == "1";
            if (!noShadow && !noLight) return;
            if (Object.FindFirstObjectByType<WorldTissue>() == null) { Debug.Log("[Surgeo] Scope lights only: not a clean scene (no world tissue); nothing changed."); return; }
            HashSet<Light> own = ScopeLights(out Endoscope scope);
            var sb = new System.Text.StringBuilder(); int changed = 0;
            foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
            {
                bool isScope = own.Contains(l);
                sb.Append("\n    ").Append(LightPath(l)).Append("  [").Append(l.type).Append(", shadows ").Append(l.shadows).Append(", enabled ").Append(l.enabled).Append(", active ").Append(l.gameObject.activeInHierarchy).Append(isScope ? ", the scope's own" : ", not the scope's").Append("]");
                if (isScope) continue;
                if (noLight && l.enabled) { l.enabled = false; changed++; }
                else if (noShadow && l.shadows != LightShadows.None) { l.shadows = LightShadows.None; changed++; }
            }
            Debug.Log("[Surgeo] Scope lights only (" + (noLight ? "other lights disabled" : "other lights without shadows") + "): " + changed + " lights changed; the scope's own: " + own.Count + (scope == null ? " (NO SCOPE FOUND: nothing is judged the scope's)" : "") + sb);
        }

        /// <summary>-surgeo-contact-shadows-off 1 (default off): contact shadows off through a temporary global volume, light shadows left alone.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void ContactShadowsOffAtSceneStart()
        {
            if (SurgeoCommandLine.Value("-surgeo-contact-shadows-off") != "1") return;
            if (Object.FindFirstObjectByType<WorldTissue>() == null) { Debug.Log("[Surgeo] Contact shadows off: not a clean scene (no world tissue); nothing changed."); return; }
            GlobalVolume(v => v.Add<ContactShadows>(false).enable.Override(false));
            Debug.Log("[Surgeo] Contact shadows off (-surgeo-contact-shadows-off; temporary global volume, priority 1000).");
        }

        /// <summary>Applies the level to the scene's lights and (through a temporary volume) the volume settings; returns what it switched (also logged).</summary>
        public static string Apply(int level)
        {
            level = Mathf.Clamp(level, 0, 2);
            var did = new List<string>();
            if (level == 1) ApplyLevel1(did);
            else if (level == 2) ApplyLevel2(did);
            string msg = "[Surgeo] Shadow level " + level + (level == 0 ? " (as built)" : ": " + (did.Count == 0 ? "nothing to switch" : string.Join("; ", did))) + ".";
            Debug.Log(msg);
            return msg;
        }

        /// <summary>
        /// Level 1: edit here. The scope's own lights (its lamp and any light under the scope's camera rig: the coaxial light) lose their shadows;
        /// HDRP screen-space shadows go off on every light; contact shadows off and the cascade count Level1Cascades through a temporary global volume.
        /// </summary>
        static void ApplyLevel1(List<string> did)
        {
            var scope = Object.FindFirstObjectByType<Endoscope>();
            var scopeLights = new HashSet<Light>();
            if (scope != null)
            {
                if (scope.Lamp != null) scopeLights.Add(scope.Lamp);
                foreach (Light l in scope.GetComponentsInChildren<Light>(true)) scopeLights.Add(l);
                Camera cam = scope.Camera != null ? scope.Camera : scope.GetComponentInChildren<Camera>(true);
                if (cam != null) foreach (Light l in cam.GetComponentsInChildren<Light>(true)) scopeLights.Add(l);
            }
            int lightsOff = 0;
            foreach (Light l in scopeLights) if (l != null && l.shadows != LightShadows.None) { l.shadows = LightShadows.None; lightsOff++; }
            did.Add(lightsOff + " of the scope's own lights" + (scope == null ? " (no scope found)" : "") + " without shadows");
            int ss = 0;
            foreach (HDAdditionalLightData hd in Object.FindObjectsByType<HDAdditionalLightData>(FindObjectsSortMode.None))
                if (hd.useScreenSpaceShadows) { hd.useScreenSpaceShadows = false; ss++; }
            did.Add(ss + " lights' screen-space shadows off");
            GlobalVolume(v =>
            {
                v.Add<ContactShadows>(false).enable.Override(false);
                v.Add<HDShadowSettings>(false).cascadeShadowSplitCount.Override(Level1Cascades);      // only these two parameters are overridden: the other volumes' shadow distance etc. stay
            });
            did.Add("contact shadows off and cascades = " + Level1Cascades + " (temporary global volume, priority 1000)");
        }

        /// <summary>Level 2: every light without shadows.</summary>
        static void ApplyLevel2(List<string> did)
        {
            int n = 0;
            foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
                if (l.shadows != LightShadows.None) { l.shadows = LightShadows.None; n++; }
            did.Add(n + " lights without shadows");
        }

        /// <summary>A temporary global volume (priority 1000, weight 1) with a runtime profile instance that fill sets; both are destroyed with the scene. No scene profile is touched.</summary>
        static void GlobalVolume(System.Action<VolumeProfile> fill)
        {
            var go = new GameObject("Surgeo Shadow Level Volume");      // not DontSave: it goes with the scene (and with play mode in the Editor)
            var vol = go.AddComponent<Volume>();
            vol.isGlobal = true; vol.priority = 1000f; vol.weight = 1f;
            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            profile.hideFlags = HideFlags.DontSave;
            fill(profile);
            vol.sharedProfile = profile;
            go.AddComponent<ProfileOwner>().Profile = profile;
        }

        /// <summary>Destroys the runtime profile with the volume (the scene unloading).</summary>
        sealed class ProfileOwner : MonoBehaviour
        {
            public VolumeProfile Profile;
            void OnDestroy() { if (Profile != null) Destroy(Profile); }
        }
    }
}
