using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Makes a <see cref="SoftBodyObject"/> cuttable by surgical tools: gates cuts by tool kind and force, forwards the
    /// sweep to SoftBodyObject.ApplyCut with this component's render mesh and triangle budget settings, and reports
    /// each cut as a world space <see cref="CutEvent"/>. HealingEnabled is stored for procedure scripts; no healing
    /// is simulated in this version.
    /// </summary>
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Cuttable Object")]
    public class CuttableObject : MonoBehaviour, ICuttable
    {
        public SurgicalToolKind[] AllowedTools = { SurgicalToolKind.Scalpel };
        [Tooltip("Extra force (N) needed on top of the material's cut resistance.")]
        public float CuttingThreshold = 0f;
        public int MaxTrianglesPerCut = 64;
        public bool HealingEnabled = false;
        public bool CutRenderMesh = true;
        [Tooltip("Draw the new boundary edges of the last cut (sets the body's debug toggles).")]
        public bool DebugBoundaries = false;

        public event Action<CutEvent> Cut;
        /// <summary>Every blade sweep offered to a body, in the world, before the body's own cutter (the dissect world breaks its particle blocks along it).</summary>
        public static event Action<SoftBodyObject, BladeSweep> AnySweep;

        public int CutCount { get; private set; }
        public CutEvent LastEvent { get; private set; }
        public string LastReason { get; private set; }

        private SoftBodyObject _body;
        private readonly Dictionary<long,BladeSweep> _pending=new Dictionary<long,BladeSweep>();
        private SoftBodyState _pendingState;
        private void OnEnable() { if(Body!=null) Body.CutCommitted+=Committed; }
        private void OnDisable() { if(_body!=null) _body.CutCommitted-=Committed; _pending.Clear(); _pendingState=null; }
        private void Committed(SoftBodyObject body,CutResult result)
        {
            if(!_pending.TryGetValue(result.RequestId,out var sweep)) return;
            _pending.Remove(result.RequestId);
            if(!ReferenceEquals(body.State,_pendingState)) return;
            LastReason=result.DidCut ? null : result.Reason;
            if(result.DidCut) Publish(body,sweep,result);
        }

        public SoftBodyObject Body
        {
            get
            {
                if (_body == null) _body = GetComponent<SoftBodyObject>();
                return _body;
            }
        }

        public bool CanBeCutBy(SurgicalToolKind kind, int toolId)
        {
            SoftBodyObject body = Body;
            if (body == null || !body.Cuttable || !body.IsReady || body.IsRigid) return false;
            if (AllowedTools == null || AllowedTools.Length == 0) return kind == SurgicalToolKind.Scalpel;
            for (int i = 0; i < AllowedTools.Length; i++) if (AllowedTools[i] == kind) return true;
            return false;
        }

        /// <summary>Applies the world sweep. force (N) replaces the sweep's Force when positive. result is the body's reusable CutResult (null when the body is not ready).</summary>
        public bool TryCut(in BladeSweep worldSweep, float force, out CutResult result)
        {
            SoftBodyObject body = Body;
            result = null;
            if (body == null || !body.IsReady || body.IsRigid) { LastReason = "body not ready"; return false; }
            AnySweep?.Invoke(body, worldSweep);
            BladeSweep sweep = worldSweep;
            if (force > 0f) sweep.Force = force;
            body.CutRenderMesh = CutRenderMesh;
            body.MaxTrianglesPerCut = Mathf.Max(1, MaxTrianglesPerCut);
            body.ExtraCutForce = Mathf.Max(0f, CuttingThreshold);
            if (DebugBoundaries && body.DebugOptions != null) { body.DebugOptions.BoundaryEdges = true; body.DebugOptions.CutIntersections = true; }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool did = body.ApplyCut(in sweep, out result);
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            LastReason = did ? null : result?.Reason;
            if(result!=null && result.Pending)
            {
                if(!ReferenceEquals(_pendingState,body.State)) { _pending.Clear(); _pendingState=body.State; }
                _pending[result.RequestId]=sweep;
            }
            if (!did) return false;
            Publish(body,sweep,result);
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double applyMs = (t1 - t0) * f, publishMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t1) * f;
            if (applyMs + publishMs > SoftBodyObject.SlowTopologyMs && _slowLogs++ < 30)
                Debug.Log("Surgeo: '" + name + "' cut call took " + (applyMs + publishMs).ToString("0.0") + " ms: apply " + applyMs.ToString("0.0") + " ms (model " +
                          result.Milliseconds.ToString("0.0") + " ms), publish " + publishMs.ToString("0.0") + " ms.");
            return true;
        }
        private int _slowLogs;
        private void Publish(SoftBodyObject body,in BladeSweep sweep,CutResult result)
        {
            var ev = new CutEvent
            {
                Body = body,
                RequestId = result.RequestId,
                ToolId = sweep.ToolId,
                Time = Time.time,
                TrianglesCut = result.IntersectedTriangles,
                NewParticles = result.NewParticles.Count,
                Force = sweep.Force,
                Speed = sweep.Speed,
                ComponentsAfter = body.CountSurfaceComponents(),
                Polyline = WorldPolyline(body, result)
            };
            CutCount++;
            LastEvent = ev;
            Cut?.Invoke(ev);
        }

        private static Vector3[] WorldPolyline(SoftBodyObject body, CutResult result)
        {
            var poly = new Vector3[result.CutPolyline.Count];
            Matrix4x4 simToWorld = body.SimToWorld;
            for (int i = 0; i < poly.Length; i++) poly[i] = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(result.CutPolyline[i]));
            return poly;
        }
    }
}
