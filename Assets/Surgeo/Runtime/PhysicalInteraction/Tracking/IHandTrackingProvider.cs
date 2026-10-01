namespace Surgeo.Runtime
{
    /// <summary>
    /// Source of hand tracking samples in world space. Providers copy into the caller's <see cref="HandTrackingData"/>
    /// (its arrays are reused), so a caller keeps one instance per hand and never allocates per frame.
    /// </summary>
    public interface IHandTrackingProvider
    {
        /// <summary>Fills <paramref name="data"/> and returns true when the hand is currently tracked.</summary>
        bool TryGetHand(Handedness hand, ref HandTrackingData data);
        bool IsAvailable { get; }
        string Name { get; }
    }
}
