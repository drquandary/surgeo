using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>-surgeo-static-follow-mm (StaticSplatRenderer.Follow.cs): what a static sheet needs to follow the world's particles.</summary>
    public sealed partial class DissectWorld
    {
        internal bool FollowReady => _built && _gX != null && _gRest != null && _gDrive != null && _rest != null && _info != null;
        internal ComputeBuffer FollowX => _gX;
        internal ComputeBuffer FollowDrive => _gDrive;
        /// <summary>The particles' rest places (world, as built; the same order as the GPU buffers).</summary>
        internal Vector3[] FollowRestCpu => _rest;

        Dictionary<long, List<int>> _followHash;
        float _followCell;

        static long FollowKey(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        /// <summary>
        /// Up to idx.Length particles nearest p within maxDist (rest places, world) that the world may move: not the lining's, not pinned, not a
        /// worked tissue (the specimen and its group: a sheet bound to them went to the bag with it). Sorted nearest first; returns the count.
        /// The hash is made once, in cells of the first call's cell size.
        /// </summary>
        internal int NearestMovingK(Vector3 p, float cell, float maxDist, int[] idx, float[] dist)
        {
            if (!FollowReady || cell <= 0f || idx.Length == 0) return 0;
            if (_followHash == null)
            {
                _followCell = cell;
                _followHash = new Dictionary<long, List<int>>();
                int n = Mathf.Min(_nodes, Mathf.Min(_rest.Length, _info.Length));
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & PinBit) != 0) continue;
                    int oi = (_info[a] >> 16) & 0xFFF;
                    if (oi < 0 || oi >= _organs.Count || _organs[oi].Lining) continue;
                    if (_organs[oi].IsTissue || _organs[oi].Group == 1) continue;
                    Vector3 q = _rest[a];
                    long k = FollowKey(Mathf.FloorToInt(q.x / cell), Mathf.FloorToInt(q.y / cell), Mathf.FloorToInt(q.z / cell));
                    if (!_followHash.TryGetValue(k, out List<int> l)) _followHash[k] = l = new List<int>(8);
                    l.Add(a);
                }
            }
            float c = _followCell;
            int rings = Mathf.Max(1, Mathf.CeilToInt(maxDist / c));
            int cx = Mathf.FloorToInt(p.x / c), cy = Mathf.FloorToInt(p.y / c), cz = Mathf.FloorToInt(p.z / c);
            float max2 = maxDist * maxDist;
            int count = 0;
            for (int x = cx - rings; x <= cx + rings; x++)
                for (int y = cy - rings; y <= cy + rings; y++)
                    for (int z = cz - rings; z <= cz + rings; z++)
                    {
                        if (!_followHash.TryGetValue(FollowKey(x, y, z), out List<int> l)) continue;
                        foreach (int a in l)
                        {
                            float d2 = (_rest[a] - p).sqrMagnitude;
                            if (d2 > max2) continue;
                            float d = Mathf.Sqrt(d2);
                            // insertion into the sorted short list
                            int at = count < idx.Length ? count : idx.Length - 1;
                            if (count == idx.Length && d >= dist[at]) continue;
                            while (at > 0 && dist[at - 1] > d) { idx[at] = idx[at - 1]; dist[at] = dist[at - 1]; at--; }
                            idx[at] = a; dist[at] = d;
                            if (count < idx.Length) count++;
                        }
                    }
            return count;
        }
    }
}
