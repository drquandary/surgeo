using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Scalpel: every physics step builds the world <see cref="BladeSweep"/> from the blade segment (BladeBase to
    /// BladeTip) at the previous and the current step, estimates the contact force from collision impulses, and when
    /// the speed, force and orientation gates pass, offers the sweep to every <see cref="ICuttable"/> whose bounds
    /// overlap it. No button press: cutting is purely physical. Soft bodies usually have no Unity collider, so
    /// contact with them is tested through their particles along the blade edge.
    /// </summary>
    public class ScalpelTool : SurgicalTool
    {
        [Header("Blade")]
        public Transform BladeBase;
        public Transform BladeTip;
        [Tooltip("Blade plane normal (the flat side) in tool space.")]
        public Vector3 BladeNormalLocal = Vector3.right;

        [Header("Gates")]
        [Tooltip("Tip speed (m/s) below which the blade only touches.")]
        public float MinSpeed = 0.05f;
        [Tooltip("Contact force (N) below which the blade only touches (skipped when the target has no collider).")]
        public float MinForce = 0.3f;
        [Tooltip("The angle between the blade edge and the travel direction must exceed this (slicing, not stabbing).")]
        public float MaxAngleFromEdge = 45f;
        [Tooltip("Travel within this angle of the blade normal is a sideways push, not a cut.")]
        public float MinAngleFromNormal = 30f;
        [Tooltip("Only cut while a hand holds the tool.")]
        public bool RequireHeld = true;
        [Tooltip("Distance (m) from the edge within which soft body particles count as contact.")]
        public float BladeContactDistance = 0.008f;
        [Tooltip("Force (N) assumed at grip strength 1 when no collision impulse is available.")]
        public float GripForceScale = 4f;
        public LayerMask CutLayers = ~0;
        [Tooltip("Sample points along the edge for the particle contact test.")]
        public int EdgeSamples = 4;

        BladeSweep _lastSweep;
        Vector3 _prevBase, _prevTip;
        bool _hasPrev;
        float _impulseSum;
        float _maxPenetration;
        int _colliderContacts;
        readonly Collider[] _overlap = new Collider[32];
        readonly List<ICuttable> _candidates = new List<ICuttable>(8);
        readonly List<int> _particleScratch = new List<int>(32);
        readonly Dictionary<Collider, ICuttable> _cuttableCache = new Dictionary<Collider, ICuttable>(32);
        CutResult _lastResult;
        readonly HashSet<CuttableObject> _deferredTargets=new HashSet<CuttableObject>();
        void WatchDeferred(ICuttable target)
        {
            if(target is CuttableObject cuttable && _deferredTargets.Add(cuttable)) cuttable.Cut+=DeferredCut;
        }
        void DeferredCut(CutEvent evt)
        {
            if(evt.RequestId<=0 || evt.ToolId!=ToolId) return;
            LastCut=evt; CutCount++; Cut?.Invoke(evt);
            Haptic?.Invoke(this,Mathf.Clamp01(.4f+.6f*Mathf.Clamp01(evt.Force/(MinForce*4f+1e-3f))));
        }
        protected override void OnDisable()
        {
            foreach(var target in _deferredTargets) if(target!=null) target.Cut-=DeferredCut;
            _deferredTargets.Clear(); base.OnDisable();
        }

        /// <summary>The sweep of the last step (valid after two steps).</summary>
        public BladeSweep LastSweep => _lastSweep;
        /// <summary>Contact force estimate of the last step (N).</summary>
        public float ContactForce { get; private set; }
        /// <summary>Estimated penetration depth of the last step (m, from collider separation or particle distance).</summary>
        public float Penetration { get; private set; }
        public float Speed { get; private set; }
        public bool GatesPassed { get; private set; }
        public int CutCount { get; private set; }
        public CutEvent LastCut { get; private set; }
        public bool TouchingCuttable { get; private set; }

        public event Action<CutEvent> Cut;
        /// <summary>Haptic hook: (tool, strength 0..1). Fired on a cut and while slicing through a cuttable.</summary>
        public event Action<ScalpelTool, float> Haptic;

        protected override void Awake()
        {
            base.Awake();
            Kind = SurgicalToolKind.Scalpel;
            if (BladeTip == null) BladeTip = transform;
            if (BladeBase == null) BladeBase = transform;
        }

        protected override void OnBodyCollisionStay(Collision collision)
        {
            AccumulateContact(collision);
        }

        protected override void OnBodyCollisionEnter(Collision collision)
        {
            AccumulateContact(collision);
        }

        void AccumulateContact(Collision collision)
        {
            ICuttable c = CuttableOf(collision.collider);
            if (c == null) return;
            _impulseSum += collision.impulse.magnitude;
            _colliderContacts++;
            int n = collision.contactCount;
            for (int i = 0; i < n; i++)
            {
                float sep = collision.GetContact(i).separation;
                if (-sep > _maxPenetration) _maxPenetration = -sep;
            }
        }

        ICuttable CuttableOf(Collider collider)
        {
            if (collider == null) return null;
            if (_cuttableCache.TryGetValue(collider, out ICuttable c))
            {
                if (c is UnityEngine.Object o && o == null) _cuttableCache.Remove(collider);
                else return c;
            }
            c = collider.GetComponentInParent<ICuttable>();
            if (_cuttableCache.Count > 128) _cuttableCache.Clear();
            _cuttableCache[collider] = c;
            return c;
        }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                Vector3 b1 = BladeBase.position;
                Vector3 t1 = BladeTip.position;
                float dt = Time.fixedDeltaTime;
                if (!_hasPrev)
                {
                    _prevBase = b1; _prevTip = t1; _hasPrev = true;
                    ResetStepAccumulators();
                    return;
                }
                Vector3 b0 = _prevBase, t0 = _prevTip;
                _prevBase = b1; _prevTip = t1;
    
                Vector3 travel = t1 - t0;
                float speed = dt > 0f ? travel.magnitude / dt : 0f;
                Speed = speed;
                Vector3 normal = transform.TransformDirection(BladeNormalLocal).normalized;
                if (normal.sqrMagnitude < 0.5f) normal = Vector3.right;
    
                float impulseForce = dt > 0f ? _impulseSum / dt : 0f;
                float force = impulseForce > 0f ? impulseForce : (IsHeld ? HolderGrip * GripForceScale : 0f);
                ContactForce = impulseForce;
                float penetration = _maxPenetration;
                bool colliderContact = _colliderContacts > 0;
                ResetStepAccumulators();
    
                _lastSweep = new BladeSweep(CoreConvert.ToVec3(b0), CoreConvert.ToVec3(t0), CoreConvert.ToVec3(b1), CoreConvert.ToVec3(t1), CoreConvert.ToVec3(normal), speed, force, ToolId);
    
                // Candidates: collider based cuttables in the sweep bounds, plus soft bodies through the registry.
                Bounds bounds = new Bounds(b0, Vector3.zero);
                bounds.Encapsulate(t0); bounds.Encapsulate(b1); bounds.Encapsulate(t1);
                bounds.Expand(BladeContactDistance * 2f);
                GatherCandidates(bounds);
    
                // Particle contact for bodies without a collider (also gives a penetration estimate).
                bool particleContact = false;
                if (!colliderContact)
                {
                    for (int i = 0; i < _candidates.Count && !particleContact; i++)
                    {
                        SoftBodyObject body = _candidates[i].Body;
                        if (body == null || !body.IsReady) continue;
                        particleContact = EdgeTouchesParticles(body, b1, t1, out float depth);
                        if (particleContact && depth > penetration) penetration = depth;
                    }
                }
                Penetration = penetration;
                TouchingCuttable = colliderContact || particleContact;
    
                // Gates.
                bool held = !RequireHeld || IsHeld;
                bool fastEnough = speed >= MinSpeed;
                bool forceOk = colliderContact ? force >= MinForce : particleContact;
                if (particleContact && force < MinForce) force = MinForce;
                bool orientationOk = false;
                if (speed > 0f)
                {
                    Vector3 edge = (t1 - b1).normalized;
                    Vector3 travelDir = travel.normalized;
                    float angleFromEdge = Vector3.Angle(edge, travelDir);
                    if (angleFromEdge > 90f) angleFromEdge = 180f - angleFromEdge;
                    float angleFromNormal = Vector3.Angle(normal, travelDir);
                    if (angleFromNormal > 90f) angleFromNormal = 180f - angleFromNormal;
                    orientationOk = angleFromEdge > MaxAngleFromEdge && angleFromNormal > MinAngleFromNormal;
                }
                GatesPassed = held && fastEnough && forceOk && orientationOk && _candidates.Count > 0 && !_lastSweep.IsDegenerate;
                if (!GatesPassed) return;
    
                _lastSweep.Force = force;
                for (int i = 0; i < _candidates.Count; i++)
                {
                    ICuttable c = _candidates[i];
                    if (!c.CanBeCutBy(Kind, ToolId)) continue;
                    bool immediate=c.TryCut(in _lastSweep,force,out CutResult result);
                    if(result!=null && result.Pending) WatchDeferred(c);
                    if (!immediate || result == null || !result.DidCut) continue;
                    _lastResult = result;
                    CutEvent evt = BuildEvent(c.Body, result, force, speed);
                    LastCut = evt;
                    CutCount++;
                    Cut?.Invoke(evt);
                    Haptic?.Invoke(this, Mathf.Clamp01(0.4f + 0.6f * Mathf.Clamp01(force / (MinForce * 4f + 1e-3f))));
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ScalpelTool FixedUpdate", fcStart); }
        }

        void ResetStepAccumulators()
        {
            _impulseSum = 0f;
            _maxPenetration = 0f;
            _colliderContacts = 0;
        }

        void GatherCandidates(Bounds bounds)
        {
            _candidates.Clear();
            int n = Physics.OverlapBoxNonAlloc(bounds.center, bounds.extents, _overlap, Quaternion.identity, CutLayers, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                Collider col = _overlap[i];
                _overlap[i] = null;
                if (Body != null && col.attachedRigidbody == Body) continue;
                ICuttable c = CuttableOf(col);
                if (c != null && !_candidates.Contains(c)) _candidates.Add(c);
            }
            List<CuttableObject> soft = SoftBodyLookup.Cuttables;
            for (int i = 0; i < soft.Count; i++)
            {
                CuttableObject c = soft[i];
                if (c == null || c.Body == null || !c.Body.IsReady) continue;
                if (!c.Body.WorldBounds.Intersects(bounds)) continue;
                if (!_candidates.Contains(c)) _candidates.Add(c);
            }
        }

        bool EdgeTouchesParticles(SoftBodyObject body, Vector3 b, Vector3 t, out float depth)
        {
            depth = 0f;
            int samples = Mathf.Max(2, EdgeSamples);
            bool touched = false;
            for (int i = 0; i < samples; i++)
            {
                Vector3 p = Vector3.Lerp(b, t, i / (float)(samples - 1));
                _particleScratch.Clear();
                int n = body.FindParticlesNear(p, BladeContactDistance, _particleScratch, false);
                if (n <= 0 || _particleScratch.Count == 0) continue;
                touched = true;
                float d = Vector3.Distance(body.GetParticleWorldPosition(_particleScratch[0]), p);
                float pen = BladeContactDistance - d;
                if (pen > depth) depth = pen;
            }
            return touched;
        }

        CutEvent BuildEvent(SoftBodyObject body, CutResult result, float force, float speed)
        {
            var evt = new CutEvent
            {
                Body = body,
                ToolId = ToolId,
                Time = Time.time,
                TrianglesCut = result.IntersectedTriangles,
                NewParticles = result.NewParticles.Count,
                Force = force,
                Speed = speed,
                ComponentsAfter = 0
            };
            int n = result.CutPolyline.Count;
            var poly = new Vector3[n];
            if (body != null)
            {
                Matrix4x4 simToWorld = body.SimToWorld;
                for (int i = 0; i < n; i++) poly[i] = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(result.CutPolyline[i]));
                if (body.State != null && body.State.Surface != null)
                {
                    var labels = new int[body.State.Surface.VertexCount];
                    evt.ComponentsAfter = body.State.Surface.ConnectedComponents(labels);
                }
            }
            else
            {
                for (int i = 0; i < n; i++) poly[i] = CoreConvert.ToVector3(result.CutPolyline[i]);
            }
            evt.Polyline = poly;
            return evt;
        }

        /// <summary>Feeds an external sweep (tests, replays) through the same cut path, bypassing the motion gates.</summary>
        public int ApplySweep(in BladeSweep worldSweep, float force)
        {
            Bounds3 cb = worldSweep.Bounds;
            Bounds bounds = new Bounds(CoreConvert.ToVector3(cb.Center), CoreConvert.ToVector3(cb.Size));
            bounds.Expand(BladeContactDistance * 2f);
            GatherCandidates(bounds);
            int cuts = 0;
            for (int i = 0; i < _candidates.Count; i++)
            {
                ICuttable c = _candidates[i];
                if (!c.CanBeCutBy(Kind, ToolId)) continue;
                var sweep=worldSweep; sweep.ToolId=ToolId;
                bool immediate=c.TryCut(in sweep,force,out CutResult result);
                if(result!=null && result.Pending) WatchDeferred(c);
                if (!immediate || result == null || !result.DidCut) continue;
                CutEvent evt = BuildEvent(c.Body, result, force, worldSweep.Speed);
                LastCut = evt;
                CutCount++;
                cuts++;
                Cut?.Invoke(evt);
            }
            _lastSweep = worldSweep;
            return cuts;
        }
    }
}
