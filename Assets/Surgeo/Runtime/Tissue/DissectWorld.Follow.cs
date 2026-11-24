using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>-surgeo-static-follow-mm (StaticSplatRenderer.Follow.cs): what a static sheet needs to follow the world's particles.</summary>
    public sealed partial class DissectWorld
    {
        internal bool FollowReady => _built && _gX != null && _gRest != null && _gDrive != null && _rest != null && _info != null;
        internal ComputeBuffer FollowX => _gX;
        internal ComputeBuffer FollowRest => _gRest;
        internal ComputeBuffer FollowDrive => _gDrive;

        Dictionary<long, List<int>> _followHash;
        float _followCell;

        static long FollowKey(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>The particle (rest place, world) nearest p within r that the world may move (not the lining's, not pinned); -1 when none.</summary>
        internal int NearestMoving(Vector3 p, float r, out float dist)
        {
            dist = float.MaxValue;
            if (!FollowReady || r <= 0f) return -1;
            if (_followHash == null || _followCell != r)
            {
                _followCell = r;
                _followHash = new Dictionary<long, List<int>>();
                int n = Mathf.Min(_nodes, Mathf.Min(_rest.Length, _info.Length));
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & PinBit) != 0) continue;
                    int oi = (_info[a] >> 16) & 0xFFF;
                    if (oi < 0 || oi >= _organs.Count || _organs[oi].Lining) continue;
                    // not the tissues the surgeon works on (the specimen, its vessels, the group it is bagged with): a sheet bound
                    // to them was dragged to the bag with the specimen (review of 0062cb74)
                    if (_organs[oi].IsTissue || _organs[oi].Group == 1) continue;
                    Vector3 q = _rest[a];
                    long k = FollowKey(Mathf.FloorToInt(q.x / r), Mathf.FloorToInt(q.y / r), Mathf.FloorToInt(q.z / r));
                    if (!_followHash.TryGetValue(k, out List<int> l)) _followHash[k] = l = new List<int>(8);
                    l.Add(a);
                }
            }
            int cx = Mathf.FloorToInt(p.x / r), cy = Mathf.FloorToInt(p.y / r), cz = Mathf.FloorToInt(p.z / r);
            float best = r * r;
            int found = -1;
            for (int x = cx - 1; x <= cx + 1; x++)
                for (int y = cy - 1; y <= cy + 1; y++)
                    for (int z = cz - 1; z <= cz + 1; z++)
                    {
                        if (!_followHash.TryGetValue(FollowKey(x, y, z), out List<int> l)) continue;
                        foreach (int a in l) { float d2 = (_rest[a] - p).sqrMagnitude; if (d2 < best) { best = d2; found = a; } }
                    }
            if (found >= 0) dist = Mathf.Sqrt(best);
            return found;
        }
    }
}
