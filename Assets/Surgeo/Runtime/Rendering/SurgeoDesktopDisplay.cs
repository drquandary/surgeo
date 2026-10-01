using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Windows player only: starts in a borderless full screen window at the native resolution of its display. Unity
    /// remembers the last window size and mode between runs, so one windowed run would otherwise make every later
    /// run windowed or scaled, and DLSS 5 Autopilot's feeder route needs the frame at the display's own resolution
    /// (its depth buffer is matched against the back buffer). Unity's own -screen-width, -screen-height,
    /// -screen-fullscreen and -popupwindow options, or -surgeo-keep-window, skip this.
    /// </summary>
    public static class SurgeoDesktopDisplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize()
        {
            if (Application.isEditor || Application.platform != RuntimePlatform.WindowsPlayer) return;
            if (SurgeoCommandLine.Has("-screen-width") || SurgeoCommandLine.Has("-screen-height") || SurgeoCommandLine.Has("-screen-fullscreen") ||
                SurgeoCommandLine.Has("-popupwindow") || SurgeoCommandLine.Has("-surgeo-keep-window")) return;
            // Three views of the same display. They agree on a plain monitor; on a virtual display (a remote desktop
            // such as Jump Desktop) the window's display info was seen reporting 1024 x 768 on a 3024 x 1898 desktop,
            // and a frame that small is upscaled and leaves the feeder route without a depth buffer. The largest wins.
            DisplayInfo display = Screen.mainWindowDisplayInfo;
            Resolution desktop = Screen.currentResolution;
            int sysW = Display.main != null ? Display.main.systemWidth : 0, sysH = Display.main != null ? Display.main.systemHeight : 0;
            int width = display.width, height = display.height;
            if ((long)desktop.width * desktop.height > (long)width * height) { width = desktop.width; height = desktop.height; }
            if ((long)sysW * sysH > (long)width * height) { width = sysW; height = sysH; }
            if (width <= 0 || height <= 0) return;
            string seen = "window display " + display.width + " x " + display.height + ", desktop " + desktop.width + " x " + desktop.height + ", system " + sysW + " x " + sysH;
            if (Screen.fullScreenMode == FullScreenMode.FullScreenWindow && Screen.width == width && Screen.height == height) return;
            string was = Screen.width + " x " + Screen.height + ", " + Screen.fullScreenMode;
            Screen.SetResolution(width, height, FullScreenMode.FullScreenWindow);
            Debug.Log("Surgeo: borderless full screen at the display's native " + width + " x " + height + " (was " + was + "; " + seen + ").");
        }
    }
}
