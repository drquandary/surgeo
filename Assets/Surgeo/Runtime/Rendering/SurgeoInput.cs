using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace Surgeo.Runtime
{
    /// <summary>Keys the desktop helpers read (a small subset, so both input backends can map them).</summary>
    public enum SurgeoKey { W, A, S, D, R, F, LeftShift, F1, F2, F3, F4, F8, F9, F12, P, L, H, Backspace }

    /// <summary>
    /// Keyboard and mouse reads for the desktop view and render helpers, through the Input System package when it is
    /// active and the legacy Input Manager otherwise (the same split as SimulatedHandTrackingProvider).
    /// </summary>
    public static class SurgeoInput
    {
        public static bool Key(SurgeoKey key)
        {
#if ENABLE_INPUT_SYSTEM
            var k = Keyboard.current;
            return k != null && Map(k, key).isPressed;
#elif ENABLE_LEGACY_INPUT_MANAGER
            return Input.GetKey(Map(key));
#else
            return false;
#endif
        }

        public static bool KeyDown(SurgeoKey key)
        {
#if ENABLE_INPUT_SYSTEM
            var k = Keyboard.current;
            return k != null && Map(k, key).wasPressedThisFrame;
#elif ENABLE_LEGACY_INPUT_MANAGER
            return Input.GetKeyDown(Map(key));
#else
            return false;
#endif
        }

        /// <summary>Middle mouse button held and the mouse movement this frame (pixels).</summary>
        public static bool MiddleDrag(out Vector2 delta)
        {
            delta = Vector2.zero;
#if ENABLE_INPUT_SYSTEM
            var m = Mouse.current;
            if (m == null || !m.middleButton.isPressed) return false;
            delta = m.delta.ReadValue();
            return true;
#elif ENABLE_LEGACY_INPUT_MANAGER
            if (!Input.GetMouseButton(2)) return false;
            delta = new Vector2(Input.GetAxisRaw("Mouse X"), Input.GetAxisRaw("Mouse Y")) * 10f;
            return true;
#else
            return false;
#endif
        }

#if ENABLE_INPUT_SYSTEM
        static UnityEngine.InputSystem.Controls.KeyControl Map(Keyboard k, SurgeoKey key)
        {
            switch (key)
            {
                case SurgeoKey.W: return k.wKey;
                case SurgeoKey.A: return k.aKey;
                case SurgeoKey.S: return k.sKey;
                case SurgeoKey.D: return k.dKey;
                case SurgeoKey.R: return k.rKey;
                case SurgeoKey.F: return k.fKey;
                case SurgeoKey.LeftShift: return k.leftShiftKey;
                case SurgeoKey.F1: return k.f1Key;
                case SurgeoKey.F2: return k.f2Key;
                case SurgeoKey.F3: return k.f3Key;
                case SurgeoKey.F4: return k.f4Key;
                case SurgeoKey.F8: return k.f8Key;
                case SurgeoKey.F9: return k.f9Key;
                case SurgeoKey.P: return k.pKey;
                case SurgeoKey.L: return k.lKey;
                case SurgeoKey.H: return k.hKey;
                case SurgeoKey.Backspace: return k.backspaceKey;
                default: return k.f12Key;
            }
        }
#elif ENABLE_LEGACY_INPUT_MANAGER
        static KeyCode Map(SurgeoKey key)
        {
            switch (key)
            {
                case SurgeoKey.W: return KeyCode.W;
                case SurgeoKey.A: return KeyCode.A;
                case SurgeoKey.S: return KeyCode.S;
                case SurgeoKey.D: return KeyCode.D;
                case SurgeoKey.R: return KeyCode.R;
                case SurgeoKey.F: return KeyCode.F;
                case SurgeoKey.LeftShift: return KeyCode.LeftShift;
                case SurgeoKey.F1: return KeyCode.F1;
                case SurgeoKey.F2: return KeyCode.F2;
                case SurgeoKey.F3: return KeyCode.F3;
                case SurgeoKey.F4: return KeyCode.F4;
                case SurgeoKey.F8: return KeyCode.F8;
                case SurgeoKey.F9: return KeyCode.F9;
                case SurgeoKey.P: return KeyCode.P;
                case SurgeoKey.L: return KeyCode.L;
                case SurgeoKey.H: return KeyCode.H;
                case SurgeoKey.Backspace: return KeyCode.Backspace;
                default: return KeyCode.F12;
            }
        }
#endif
    }
}
