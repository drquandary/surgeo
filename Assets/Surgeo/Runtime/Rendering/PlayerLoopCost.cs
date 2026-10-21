using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine.LowLevel;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Adds the main thread time of each phase of the engine's player loop (Loop: FixedUpdate, Loop: PostLateUpdate, ...)
    /// and of each engine system in it (Loop: PostLateUpdate.FinishFrameRendering, ...) to <see cref="FrameCost"/>: what
    /// the labels of the scripts do not cover (the rendering's culling and submitting, the physics, the animation, the
    /// waits). Each system is wrapped by a begin before it and an end after it. Installed once (-surgeo-perf-loop).
    /// </summary>
    public static class PlayerLoopCost
    {
        static bool _installed;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
            if (root.subSystemList == null) return;
            for (int p = 0; p < root.subSystemList.Length; p++)
            {
                PlayerLoopSystem phase = root.subSystemList[p];
                if (phase.subSystemList == null) continue;
                string phaseName = phase.type != null ? phase.type.Name : "Phase " + p;
                var list = new List<PlayerLoopSystem>(phase.subSystemList.Length * 3 + 2);
                long phaseStart = 0;
                string phaseLabel = "Loop: " + phaseName;
                list.Add(Mark(() => phaseStart = Stopwatch.GetTimestamp()));
                foreach (PlayerLoopSystem s in phase.subSystemList)
                {
                    long start = 0;
                    string label = "Loop: " + phaseName + "." + (s.type != null ? s.type.Name : "system");
                    list.Add(Mark(() => start = Stopwatch.GetTimestamp()));
                    list.Add(s);
                    list.Add(Mark(() => { if (start != 0) FrameCost.Add(label, (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency); }));
                }
                list.Add(Mark(() => { if (phaseStart != 0) FrameCost.Add(phaseLabel, (Stopwatch.GetTimestamp() - phaseStart) * 1000.0 / Stopwatch.Frequency); }));
                phase.subSystemList = list.ToArray();
                root.subSystemList[p] = phase;
            }
            PlayerLoop.SetPlayerLoop(root);
        }

        struct LoopCostMark { }

        static PlayerLoopSystem Mark(PlayerLoopSystem.UpdateFunction f) => new PlayerLoopSystem { type = typeof(LoopCostMark), updateDelegate = f };
    }
}
