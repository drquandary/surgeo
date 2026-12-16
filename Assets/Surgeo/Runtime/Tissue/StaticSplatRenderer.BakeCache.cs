using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Surgeo.Runtime
{
    public sealed partial class StaticSplatRenderer
    {
        // -surgeo-static-cache-dir PATH: persist the exact signed grid after steps 1-4 of
        // LevelSetBake (ComputeDist.h:81-113, image_redist_3d_cs.glsl:100-177), including
        // the existing thin-sheet pocket rule. No simulation state, materials or bindings.
        // Every load goes through the live depth, solid, clipping, budget and splat paths.
        // -surgeo-static-cache-verify 1: read each new file back before publishing it.
        static readonly string s_FieldDir = SurgeoCommandLine.RawValue("-surgeo-static-cache-dir");
        static readonly bool s_FieldVerify = SurgeoCommandLine.RawValue("-surgeo-static-cache-verify") == "1";
        static int s_FieldHits, s_FieldMisses, s_FieldWrites, s_FieldVerified, s_FieldErrors;
        static long s_FieldReadBytes, s_FieldWriteBytes, s_FieldTicks;
        static byte[] s_FieldScratch;

        static void FieldBegin()
        {
            s_FieldHits = s_FieldMisses = s_FieldWrites = s_FieldVerified = s_FieldErrors = 0;
            s_FieldReadBytes = s_FieldWriteBytes = s_FieldTicks = 0;
        }

        static void FieldEnd()
        {
            s_FieldScratch = null;
            if (string.IsNullOrWhiteSpace(s_FieldDir)) return;
            Debug.Log("[Surgeo] static-cache: hits=" + s_FieldHits + " misses=" + s_FieldMisses +
                      " writes=" + s_FieldWrites + " verified=" + s_FieldVerified + " errors=" + s_FieldErrors +
                      " read_bytes=" + s_FieldReadBytes + " written_bytes=" + s_FieldWriteBytes +
                      " cache_ms=" + (s_FieldTicks * 1000 / Stopwatch.Frequency));
        }

        static void FieldError(Exception ex)
        {
            if (++s_FieldErrors <= 3)
                Debug.LogWarning("[Surgeo] static-cache: using live bake. " + ex.GetType().Name + ": " + ex.Message);
        }

        // Native Hash128 hashes the exact bytes of the arrays, without creating another copy.
        // Build GUID invalidates changed compute kernels and player code, even if geometry stayed
        // constant. A player with no build identity cannot safely share this cache.
        string FieldKey(Vector3[] vertices, int[] indices, float scale, float hL, float spacing,
                        int nx, int ny, int nz, Vector3 origin, int radius, int passes, Vector3 cavity)
        {
            if (string.IsNullOrWhiteSpace(s_FieldDir)) return null;
            long start = Stopwatch.GetTimestamp();
            try
            {
                if (Application.isEditor || !Guid.TryParse(Application.buildGUID, out Guid build) || build == Guid.Empty)
                    throw new InvalidOperationException("Requires an identifiable standalone player.");
                var key = Hash128.Compute("Surgeo-distance-v1");
                key.Append(Application.buildGUID);
                key.Append(Application.unityVersion);
                key.Append((int)SystemInfo.graphicsDeviceType);
                key.Append(SystemInfo.graphicsDeviceName);
                key.Append(SystemInfo.graphicsDeviceVersion);
                key.Append(vertices.Length); key.Append(vertices);
                key.Append(indices.Length); key.Append(indices);
                Matrix4x4 m = transform.localToWorldMatrix;
                key.Append(ref m); key.Append(ref origin);
                key.Append(scale); key.Append(hL); key.Append(spacing);
                key.Append(nx); key.Append(ny); key.Append(nz);
                key.Append(radius); key.Append(passes);
                key.Append(Inward ? 1 : 0);
                if (Inward) key.Append(ref cavity);
                key.Append(s_Thin ? 1 : 0);
                key.Append(s_SheetM); key.Append(s_LiningM); key.Append(s_LiningEdgeM);
                return key.ToString();
            }
            catch (Exception ex) { FieldError(ex); return null; }
            finally { s_FieldTicks += Stopwatch.GetTimestamp() - start; }
        }

        // Fixed size, no file-controlled allocations. One 1 MiB scratch buffer is shared across
        // the serial attach pass. Only the live part of a pooled float array is read or written.
        const int FieldStats = 8;
        static string FieldDigest(string key, int[] stats, float[] grid, int count)
        {
            var hash = Hash128.Compute(key);
            hash.Append(stats);
            hash.Append(grid, 0, count);
            return hash.ToString();
        }

        static void FieldTransfer(Stream file, float[] grid, int count, bool writing)
        {
            if (s_FieldScratch == null) s_FieldScratch = new byte[1 << 20];
            byte[] buffer = s_FieldScratch;
            int bytes = checked(count * sizeof(float));
            for (int offset = 0; offset < bytes; )
            {
                int n = Math.Min(bytes - offset, buffer.Length);
                if (writing)
                {
                    Buffer.BlockCopy(grid, offset, buffer, 0, n);
                    file.Write(buffer, 0, n);
                }
                else
                {
                    int have = 0;
                    while (have < n)
                    {
                        int got = file.Read(buffer, have, n - have);
                        if (got == 0) throw new EndOfStreamException();
                        have += got;
                    }
                    Buffer.BlockCopy(buffer, 0, grid, offset, n);
                }
                offset += n;
            }
        }

        static int[] ReadField(string path, string key, float[] grid, int count)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(file))
            {
                if (file.Length != 32 + FieldStats * sizeof(int) + count * 4L)
                    throw new InvalidDataException("Unexpected field length.");
                string digest = Encoding.ASCII.GetString(reader.ReadBytes(32));
                var stats = new int[FieldStats];
                for (int i = 0; i < stats.Length; i++) stats[i] = reader.ReadInt32();
                FieldTransfer(file, grid, count, false);
                if (digest != FieldDigest(key, stats, grid, count))
                    throw new InvalidDataException("Field checksum or input mismatch.");
                return stats;
            }
        }

        static int[] LoadField(string key, float[] grid, int count)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                string path = Path.Combine(s_FieldDir, key + ".sdf");
                if (File.Exists(path))
                {
                    int[] stats = ReadField(path, key, grid, count);
                    s_FieldHits++;
                    s_FieldReadBytes += 4L * count;
                    return stats;
                }
            }
            catch (Exception ex) { FieldError(ex); }
            finally { s_FieldTicks += Stopwatch.GetTimestamp() - start; }
            s_FieldMisses++;
            return null;
        }

        static void SaveField(string key, int[] stats, float[] grid, int count, float[] scratch)
        {
            long start = Stopwatch.GetTimestamp();
            string tmp = null;
            try
            {
                Directory.CreateDirectory(s_FieldDir);
                string path = Path.Combine(s_FieldDir, key + ".sdf");
                tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(file))
                {
                    writer.Write(Encoding.ASCII.GetBytes(FieldDigest(key, stats, grid, count)));
                    foreach (int item in stats) writer.Write(item);
                    writer.Flush();
                    FieldTransfer(file, grid, count, true);
                }
                if (s_FieldVerify)
                {
                    // The redistance input is dead now. The caller fills the same array with
                    // -1 before the kept index map is used, so no extra grid is allocated.
                    int[] back = ReadField(tmp, key, scratch, count);
                    if (!new ReadOnlySpan<int>(stats).SequenceEqual(back) ||
                        !MemoryMarshal.AsBytes(new ReadOnlySpan<float>(grid, 0, count)).SequenceEqual(
                          MemoryMarshal.AsBytes(new ReadOnlySpan<float>(scratch, 0, count))))
                        throw new InvalidDataException("Field readback differs from the bake.");
                    s_FieldVerified++;
                }
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                tmp = null;
                s_FieldWrites++;
                s_FieldWriteBytes += 4L * count;
            }
            catch (Exception ex) { FieldError(ex); }
            finally
            {
                if (tmp != null)
                    try { File.Delete(tmp); } catch (Exception ex) { FieldError(ex); }
                s_FieldTicks += Stopwatch.GetTimestamp() - start;
            }
        }
    }
}
