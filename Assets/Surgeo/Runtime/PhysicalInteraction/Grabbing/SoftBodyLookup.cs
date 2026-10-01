using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Scene registry of soft bodies and cuttables for hands and tools (soft bodies have no Unity collider by
    /// default, so they cannot be found by physics queries). Refreshed from FindObjectsByType at most every
    /// <see cref="RefreshInterval"/> seconds, or immediately after <see cref="Invalidate"/>.
    /// </summary>
    public static class SoftBodyLookup
    {
        public static float RefreshInterval = 0.5f;

        static readonly List<SoftBodyObject> _bodies = new List<SoftBodyObject>(16);
        static readonly List<CuttableObject> _cuttables = new List<CuttableObject>(16);
        static readonly Dictionary<Collider, SoftBodyObject> _colliderCache = new Dictionary<Collider, SoftBodyObject>(64);
        static float _nextRefresh = -1f;

        /// <summary>Active soft bodies in the scene (ready or not). Do not keep the list across frames.</summary>
        public static List<SoftBodyObject> Bodies { get { RefreshIfDue(); return _bodies; } }

        /// <summary>Active cuttables in the scene. Do not keep the list across frames.</summary>
        public static List<CuttableObject> Cuttables { get { RefreshIfDue(); return _cuttables; } }

        public static void Invalidate() { _nextRefresh = -1f; }

        static void RefreshIfDue()
        {
            float now = Time.unscaledTime;
            if (_nextRefresh >= 0f && now < _nextRefresh) return;
            Refresh();
            _nextRefresh = now + RefreshInterval;
        }

        public static void Refresh()
        {
            _bodies.Clear();
            _cuttables.Clear();
            var bodies = Object.FindObjectsByType<SoftBodyObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            for (int i = 0; i < bodies.Length; i++) _bodies.Add(bodies[i]);
            var cuttables = Object.FindObjectsByType<CuttableObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            for (int i = 0; i < cuttables.Length; i++) _cuttables.Add(cuttables[i]);
            if (_colliderCache.Count > 256) _colliderCache.Clear();
        }

        /// <summary>The soft body a collider belongs to (collision proxy or rigid mode body), cached per collider.</summary>
        public static SoftBodyObject BodyOf(Collider collider)
        {
            if (collider == null) return null;
            if (_colliderCache.TryGetValue(collider, out SoftBodyObject body))
            {
                if (body == null && !ReferenceEquals(body, null)) { _colliderCache.Remove(collider); }
                else return body;
            }
            body = collider.GetComponentInParent<SoftBodyObject>();
            _colliderCache[collider] = body;
            return body;
        }

        /// <summary>
        /// Finds the ready soft body with a particle within <paramref name="radius"/> of <paramref name="worldPoint"/>,
        /// closest particle first. <paramref name="scratch"/> receives the particle indices of the winner.
        /// </summary>
        public static SoftBodyObject FindBodyNear(Vector3 worldPoint, float radius, List<int> scratch, out float distance)
        {
            distance = float.MaxValue;
            SoftBodyObject best = null;
            var list = Bodies;
            for (int i = 0; i < list.Count; i++)
            {
                SoftBodyObject body = list[i];
                if (body == null || !body.IsReady) continue;
                Bounds b = body.WorldBounds;
                b.Expand(radius * 2f);
                if (!b.Contains(worldPoint)) continue;
                scratch.Clear();
                int n = body.FindParticlesNear(worldPoint, radius, scratch, false);
                if (n <= 0 || scratch.Count == 0) continue;
                float d = Vector3.Distance(body.GetParticleWorldPosition(scratch[0]), worldPoint);
                if (d < distance) { distance = d; best = body; }
            }
            return best;
        }

        /// <summary>True when <paramref name="body"/> has a particle within <paramref name="radius"/> of the point.</summary>
        public static bool IsNear(SoftBodyObject body, Vector3 worldPoint, float radius, List<int> scratch)
        {
            if (body == null || !body.IsReady) return false;
            Bounds b = body.WorldBounds;
            b.Expand(radius * 2f);
            if (!b.Contains(worldPoint)) return false;
            scratch.Clear();
            return body.FindParticlesNear(worldPoint, radius, scratch, false) > 0;
        }
    }
}
