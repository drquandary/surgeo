using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// -surgeo-dissect-world-app-support 0: once the dissect world is built, the rest supports of the soft bodies it owns
    /// (DissectWorld.ClaimsBody) are switched off; their lattice blocks and the blocks they share with the organs they lie
    /// on hold them instead. 1 (or no flag): left as they are. Logs "[Surgeo] Dissect world app:".
    /// </summary>
    public sealed class DissectWorldAppSupport : MonoBehaviour
    {
        static readonly string Mode = SurgeoCommandLine.RawValue("-surgeo-dissect-world-app-support");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!DissectWorld.On || Mode != "0") return;
            var go = new GameObject("Surgeo dissect world app support");
            DontDestroyOnLoad(go);
            go.AddComponent<DissectWorldAppSupport>();
        }

        bool _done;

        void FixedUpdate()
        {
            if (_done || DissectWorld.Instance == null || !DissectWorld.Instance.Built) return;
            _done = true;
            int off = 0;
            var names = new System.Text.StringBuilder();
            foreach (SoftBodyRestSupport s in FindObjectsByType<SoftBodyRestSupport>(FindObjectsSortMode.None))
            {
                if (!s.enabled || !DissectWorld.ClaimsBody(s.name)) continue;
                s.enabled = false;
                off++;
                names.Append(" '" + s.name + "'");
            }
            Debug.Log("[Surgeo] Dissect world app: rest support off on " + off + " bodies of the world:" + names + ".");
        }
    }
}
