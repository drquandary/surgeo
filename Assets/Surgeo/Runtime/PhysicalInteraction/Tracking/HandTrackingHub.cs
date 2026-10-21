using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Picks the first available provider every frame and exposes it as <see cref="Current"/>. Hands and tools read
    /// through <see cref="TryGet"/> so a scene can switch between OpenXR and the simulated provider without changes.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public class HandTrackingHub : MonoBehaviour
    {
        public static IHandTrackingProvider Current;
        public static HandTrackingHub Instance { get; private set; }

        [Tooltip("MonoBehaviours implementing IHandTrackingProvider, highest priority first. Filled from this GameObject and its children when empty.")]
        public MonoBehaviour[] ProvidersInPriorityOrder;

        readonly List<IHandTrackingProvider> _providers = new List<IHandTrackingProvider>(4);
        string _lastName;

        void Awake()
        {
            Instance = this;
            CollectProviders();
        }

        void OnDestroy()
        {
            if (Instance == this) { Instance = null; Current = null; }
        }

        void CollectProviders()
        {
            _providers.Clear();
            if (ProvidersInPriorityOrder != null)
            {
                for (int i = 0; i < ProvidersInPriorityOrder.Length; i++)
                {
                    if (ProvidersInPriorityOrder[i] is IHandTrackingProvider p && !_providers.Contains(p)) _providers.Add(p);
                }
            }
            if (_providers.Count == 0)
            {
                var found = GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < found.Length; i++)
                {
                    if (found[i] is IHandTrackingProvider p && !_providers.Contains(p)) _providers.Add(p);
                }
            }
            if (_providers.Count == 0)
            {
                var all = FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] is IHandTrackingProvider p && !_providers.Contains(p)) _providers.Add(p);
                }
            }
        }

        void Update() { Select(); }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            { Select();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script HandTrackingHub FixedUpdate", fcStart); }
        }

        /// <summary>Re-evaluates provider availability (called every frame and lazily by TryGet).</summary>
        public void Select()
        {
            IHandTrackingProvider best = null;
            for (int i = 0; i < _providers.Count; i++)
            {
                var p = _providers[i];
                if (p is MonoBehaviour mb && mb == null) continue;
                if (p.IsAvailable) { best = p; break; }
            }
            Current = best;
            string name = best != null ? best.Name : null;
            if (name != _lastName)
            {
                _lastName = name;
                Debug.Log("[Surgeo] Hand tracking provider: " + (name ?? "none"));
            }
        }

        /// <summary>Registers a provider created at runtime (highest priority when <paramref name="first"/>).</summary>
        public void Register(IHandTrackingProvider provider, bool first = false)
        {
            if (provider == null || _providers.Contains(provider)) return;
            if (first) _providers.Insert(0, provider); else _providers.Add(provider);
        }

        /// <summary>Fills <paramref name="data"/> from the current provider. Returns false (and clears IsTracked) when nothing tracks the hand.</summary>
        public static bool TryGet(Handedness hand, ref HandTrackingData data)
        {
            var p = Current;
            if ((p == null || !p.IsAvailable) && Instance != null)
            {
                Instance.Select();
                p = Current;
            }
            if (p == null)
            {
                data.EnsureArrays();
                data.IsTracked = false;
                return false;
            }
            bool ok = p.TryGetHand(hand, ref data);
            if (!ok) data.IsTracked = false;
            return ok;
        }
    }
}
