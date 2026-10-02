using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The space an operation uses: a voxel set (bits) on an axis aligned grid in the patient's catalog frame (the
    /// patient root's local frame). The clipping probe records it during the scripted appendectomy (every voxel an
    /// instrument, the removed appendix or a moved soft body passed through); the full body scene builder reads it and
    /// moves the static anatomy out of it (see FullBodySurgerySceneBuilder.PackOperativeField).
    /// File: "SWP1", origin x y z, voxel size, nx ny nz (little endian), then the bits (x major, then y, then z) GZip
    /// compressed.
    /// </summary>
    public sealed class OperativeSweep
    {
        public Vector3 Origin;
        public float Voxel;
        public int Nx, Ny, Nz;
        private ulong[] _bits;

        public OperativeSweep(Vector3 origin, float voxel, int nx, int ny, int nz)
        {
            Origin = origin; Voxel = voxel; Nx = nx; Ny = ny; Nz = nz;
            _bits = new ulong[((long)nx * ny * nz + 63) / 64];
        }

        public int Index(int x, int y, int z) => (x * Ny + y) * Nz + z;
        public Vector3 Max => Origin + new Vector3(Nx, Ny, Nz) * Voxel;

        public bool Get(int x, int y, int z)
        {
            if (x < 0 || y < 0 || z < 0 || x >= Nx || y >= Ny || z >= Nz) return false;
            int i = Index(x, y, z);
            return (_bits[i >> 6] & (1UL << (i & 63))) != 0;
        }

        public void Set(int x, int y, int z)
        {
            if (x < 0 || y < 0 || z < 0 || x >= Nx || y >= Ny || z >= Nz) return;
            int i = Index(x, y, z);
            _bits[i >> 6] |= 1UL << (i & 63);
        }

        /// <summary>Marks the voxel that holds the point (catalog frame); points off the grid are ignored.</summary>
        public void Mark(Vector3 p)
        {
            Set(Mathf.FloorToInt((p.x - Origin.x) / Voxel), Mathf.FloorToInt((p.y - Origin.y) / Voxel), Mathf.FloorToInt((p.z - Origin.z) / Voxel));
        }

        /// <summary>True when the voxel that holds the point (catalog frame) is set.</summary>
        public bool Contains(Vector3 p)
        {
            return Get(Mathf.FloorToInt((p.x - Origin.x) / Voxel), Mathf.FloorToInt((p.y - Origin.y) / Voxel), Mathf.FloorToInt((p.z - Origin.z) / Voxel));
        }

        public int Count()
        {
            int n = 0;
            foreach (ulong w in _bits) { ulong v = w; while (v != 0) { v &= v - 1; n++; } }
            return n;
        }

        /// <summary>A copy grown by r voxels along every axis (a cube of side 2r+1 round every set voxel).</summary>
        public OperativeSweep Dilated(int r)
        {
            var a = Copy();
            if (r <= 0) return a;
            for (int axis = 0; axis < 3; axis++)
            {
                var b = new OperativeSweep(Origin, Voxel, Nx, Ny, Nz);
                for (int x = 0; x < Nx; x++)
                    for (int y = 0; y < Ny; y++)
                        for (int z = 0; z < Nz; z++)
                        {
                            if (!a.Get(x, y, z)) continue;
                            for (int k = -r; k <= r; k++)
                            {
                                if (axis == 0) b.Set(x + k, y, z);
                                else if (axis == 1) b.Set(x, y + k, z);
                                else b.Set(x, y, z + k);
                            }
                        }
                a = b;
            }
            return a;
        }

        public OperativeSweep Copy()
        {
            var c = new OperativeSweep(Origin, Voxel, Nx, Ny, Nz);
            Array.Copy(_bits, c._bits, _bits.Length);
            return c;
        }

        public byte[] ToBytes()
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.ASCII, true))
            {
                w.Write(new[] { (byte)'S', (byte)'W', (byte)'P', (byte)'1' });
                w.Write(Origin.x); w.Write(Origin.y); w.Write(Origin.z); w.Write(Voxel);
                w.Write(Nx); w.Write(Ny); w.Write(Nz);
            }
            using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
            {
                var buffer = new byte[_bits.Length * 8];
                Buffer.BlockCopy(_bits, 0, buffer, 0, buffer.Length);
                gz.Write(buffer, 0, buffer.Length);
            }
            return ms.ToArray();
        }

        public static OperativeSweep FromBytes(byte[] data)
        {
            if (data == null || data.Length < 32 || data[0] != 'S' || data[1] != 'W' || data[2] != 'P' || data[3] != '1') return null;
            using var ms = new MemoryStream(data);
            using var r = new BinaryReader(ms);
            r.ReadBytes(4);
            var origin = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float voxel = r.ReadSingle();
            int nx = r.ReadInt32(), ny = r.ReadInt32(), nz = r.ReadInt32();
            if (nx <= 0 || ny <= 0 || nz <= 0 || (long)nx * ny * nz > 64L * 1024 * 1024 || voxel <= 0f) return null;
            var s = new OperativeSweep(origin, voxel, nx, ny, nz);
            var buffer = new byte[s._bits.Length * 8];
            using (var gz = new GZipStream(ms, CompressionMode.Decompress))
            {
                int read = 0;
                while (read < buffer.Length)
                {
                    int k = gz.Read(buffer, read, buffer.Length - read);
                    if (k <= 0) break;
                    read += k;
                }
                if (read != buffer.Length) return null;
            }
            Buffer.BlockCopy(buffer, 0, s._bits, 0, buffer.Length);
            return s;
        }
    }
}
