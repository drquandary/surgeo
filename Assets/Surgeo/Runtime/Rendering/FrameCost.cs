using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Where a frame's main thread time went: components add the milliseconds of their own work under a name (Begin, then
    /// End with the name), and the player's long frame log reads the sums of the frame (Report) and clears them. For
    /// finding what makes a frame slow; off costs one branch per call (Enabled).
    /// </summary>
    public static class FrameCost
    {
        public static bool Enabled = true;
        static readonly Dictionary<string, double> _sums = new Dictionary<string, double>();
        static readonly Dictionary<string, int> _counts = new Dictionary<string, int>();

        public static long Begin() => Enabled ? Stopwatch.GetTimestamp() : 0L;

        public static void End(string name, long begin)
        {
            if (!Enabled || begin == 0L) return;
            double ms = (Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency;
            _sums[name] = (_sums.TryGetValue(name, out double s) ? s : 0.0) + ms;
            _counts[name] = (_counts.TryGetValue(name, out int c) ? c : 0) + 1;
        }

        /// <summary>The sums since the last Clear, largest first ("name 12.3 ms (2 calls)"), at most count of them.</summary>
        public static string Report(int count = 5)
        {
            var list = new List<KeyValuePair<string, double>>(_sums);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder();
            for (int i = 0; i < list.Count && i < count; i++)
            {
                if (i > 0) sb.Append("; ");
                sb.Append(list[i].Key).Append(' ').Append(list[i].Value.ToString("0.0")).Append(" ms (").Append(_counts[list[i].Key]).Append(" calls)");
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }

        /// <summary>
        /// The player loop's phases alone ("Loop: X", not their systems), largest first, and their sum: the rest of a long
        /// frame was spent outside them (between frames, or in phases not timed).
        /// </summary>
        public static string LoopReport(out double sum)
        {
            sum = 0.0;
            var list = new List<KeyValuePair<string, double>>();
            foreach (var kv in _sums)
                if (kv.Key.StartsWith("Loop: ") && kv.Key.IndexOf('.', 6) < 0) { list.Add(kv); sum += kv.Value; }
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(list[i].Key.Substring(6)).Append(' ').Append(list[i].Value.ToString("0.0"));
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }

        public static void Clear() { _sums.Clear(); _counts.Clear(); }

        /// <summary>Adds ms measured elsewhere under the name.</summary>
        public static void Add(string name, double ms)
        {
            if (!Enabled) return;
            _sums[name] = (_sums.TryGetValue(name, out double s) ? s : 0.0) + ms;
            _counts[name] = (_counts.TryGetValue(name, out int c) ? c : 0) + 1;
        }

        /// <summary>Adds the sums since the last Clear to into (milliseconds by name).</summary>
        public static void AddTo(Dictionary<string, double> into)
        {
            foreach (var kv in _sums) into[kv.Key] = (into.TryGetValue(kv.Key, out double s) ? s : 0.0) + kv.Value;
        }
    }
}
