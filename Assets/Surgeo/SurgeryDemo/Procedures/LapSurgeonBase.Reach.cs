using System.Collections.Generic;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    public abstract partial class LapSurgeonBase
    {
        // -surgeo-world-auto-add-route MM (DissectWorld.Reach.cs): the tools' straight routes for the world's route rule. For an action whose tool
        // works through a working port (PlanAutoAddCollect decides that), a route from the pivot of EVERY working port the tool fits (PlanFits:
        // the planner picks one of them later, per action) to each of the action's target points (at most 12, evenly spread). From the case's
        // own description and anatomy only: no names.
        void PlanReachRoutes(LapInstrument tool, ProcedureAction x, List<Vector3> tp, List<DissectWorld.ReachRoute> routes)
        {
            if (tool == null || tp == null || tp.Count == 0) return;
            int stride = Mathf.Max(1, Mathf.CeilToInt(tp.Count / 12f));
            foreach (Trocar wp in WorkingPorts)
            {
                if (wp == null || !PlanFits(tool, wp)) continue;
                for (int i = 0; i < tp.Count; i += stride)
                    routes.Add(new DissectWorld.ReachRoute { From = wp.transform.position, To = tp[i], What = x.Tool + " via " + wp.Label + ", " + x.Verb + " on " + x.Structure });
            }
        }
    }
}
