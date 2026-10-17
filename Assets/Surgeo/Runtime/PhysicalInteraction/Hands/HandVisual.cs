using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Optional: draws the physical hand with scaled primitive meshes (a capsule per phalanx, a box for the palm)
    /// so a scene without hand models still shows hands. Optionally draws the tracked joints as small spheres
    /// (ghost) to compare tracking with the physical hand. Primitives are created without colliders.
    /// </summary>
    public class HandVisual : MonoBehaviour
    {
        public Material Material;
        public Material GhostMaterial;
        public bool ShowPhysicalHand = true;
        public bool ShowTrackedGhost = false;
        [Tooltip("Radius of the ghost joint spheres (m).")]
        public float GhostJointRadius = 0.004f;

        PhysicsHand _hand;
        readonly List<GameObject> _parts = new List<GameObject>(24);
        Transform[] _ghost;
        bool _ghostVisible;

        void Awake()
        {
            _hand = GetComponent<PhysicsHand>();
        }

        void OnEnable()
        {
            if (_hand != null && _hand.IsBuilt && _parts.Count == 0) Rebuild();
        }

        void OnDestroy() { Clear(); }

        /// <summary>Creates the meshes for the current built hand (called by the builder).</summary>
        public void Rebuild()
        {
            Clear();
            if (_hand == null) _hand = GetComponent<PhysicsHand>();
            if (_hand == null || !_hand.IsBuilt || !ShowPhysicalHand) return;

            if (_hand.PalmCollider != null)
            {
                var box = _hand.PalmCollider.GetComponent<BoxCollider>();
                if (box != null)
                {
                    GameObject cube = MakePrimitive(PrimitiveType.Cube, _hand.PalmCollider);
                    cube.transform.localPosition = box.center;
                    cube.transform.localRotation = Quaternion.identity;
                    cube.transform.localScale = box.size;
                }
            }
            if (_hand.Fingers == null) return;
            for (int f = 0; f < _hand.Fingers.Length; f++)
            {
                PhysicsFinger finger = _hand.Fingers[f];
                if (finger == null || finger.Phalanges == null) continue;
                for (int k = 0; k < finger.Phalanges.Length; k++)
                {
                    Rigidbody rb = finger.Phalanges[k];
                    if (rb == null) continue;
                    var capsule = rb.GetComponent<CapsuleCollider>();
                    if (capsule == null) continue;
                    // The capsule primitive is 2 units tall along Y with radius 0.5.
                    GameObject part = MakePrimitive(PrimitiveType.Capsule, rb.transform);
                    part.transform.localPosition = capsule.center;
                    part.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                    float height = Mathf.Max(capsule.height, capsule.radius * 2f);
                    part.transform.localScale = new Vector3(capsule.radius * 2f, height * 0.5f, capsule.radius * 2f);
                }
                if (finger.Tip is SphereCollider tip)
                {
                    GameObject sphere = MakePrimitive(PrimitiveType.Sphere, tip.transform);
                    sphere.transform.localPosition = tip.center;
                    sphere.transform.localRotation = Quaternion.identity;
                    sphere.transform.localScale = Vector3.one * (tip.radius * 2f);
                }
            }
        }

        GameObject MakePrimitive(PrimitiveType type, Transform parent)
        {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = "Visual_" + type;
            Collider c = go.GetComponent<Collider>();
            if (c != null) { c.enabled = false; Destroy(c); }
            go.layer = parent.gameObject.layer;
            go.transform.SetParent(parent, false);
            if (Material != null)
            {
                var r = go.GetComponent<MeshRenderer>();
                if (r != null) r.sharedMaterial = Material;
            }
            _parts.Add(go);
            return go;
        }

        void Clear()
        {
            for (int i = 0; i < _parts.Count; i++) if (_parts[i] != null) Destroy(_parts[i]);
            _parts.Clear();
            _ghost = null;
            _ghostVisible = false;
        }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (_hand == null) return;
                bool wantGhost = ShowTrackedGhost && _hand.IsTracking && _hand.Tracked.Joints != null;
                if (wantGhost)
                {
                    if (_ghost == null) BuildGhost();
                    Pose[] joints = _hand.Tracked.Joints;
                    for (int i = 0; i < _ghost.Length; i++)
                    {
                        if (_ghost[i] == null) continue;
                        _ghost[i].SetPositionAndRotation(joints[i].position, joints[i].rotation);
                        if (!_ghostVisible) _ghost[i].gameObject.SetActive(true);
                    }
                    _ghostVisible = true;
                }
                else if (_ghostVisible && _ghost != null)
                {
                    for (int i = 0; i < _ghost.Length; i++) if (_ghost[i] != null) _ghost[i].gameObject.SetActive(false);
                    _ghostVisible = false;
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script HandVisual LateUpdate", fcStart); }
        }

        void BuildGhost()
        {
            _ghost = new Transform[HandTrackingData.JointCount];
            var holder = new GameObject("TrackedGhost_" + _hand.Handedness);
            holder.transform.SetParent(transform, false);
            for (int i = 0; i < _ghost.Length; i++)
            {
                GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                go.name = ((HandJointId)i).ToString();
                Collider c = go.GetComponent<Collider>();
                if (c != null) { c.enabled = false; Destroy(c); }
                go.transform.SetParent(holder.transform, false);
                go.transform.localScale = Vector3.one * (GhostJointRadius * 2f);
                if (GhostMaterial != null)
                {
                    var r = go.GetComponent<MeshRenderer>();
                    if (r != null) r.sharedMaterial = GhostMaterial;
                }
                _ghost[i] = go.transform;
            }
            _parts.Add(holder);
        }
    }
}
