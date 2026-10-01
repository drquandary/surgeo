using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Conversions between UnityEngine types and the engine independent Core types. Vec3 and Vector3 share the
    /// same memory layout, so the per element conversions are plain field copies. Mesh conversion keeps every
    /// submesh (quads and strips are triangulated through Mesh.GetTriangles) and picks a 32 bit index format when
    /// the vertex count needs it.
    /// </summary>
    public static class CoreConvert
    {
        public static Vec3 ToVec3(Vector3 v) => new Vec3(v.x, v.y, v.z);
        public static Vector3 ToVector3(Vec3 v) => new Vector3(v.x, v.y, v.z);
        public static Vec2 ToVec2(Vector2 v) => new Vec2(v.x, v.y);
        public static Vector2 ToVector2(Vec2 v) => new Vector2(v.x, v.y);
        public static Quat ToQuat(Quaternion q) => new Quat(q.x, q.y, q.z, q.w);
        public static Quaternion ToQuaternion(Quat q) => new Quaternion(q.x, q.y, q.z, q.w);

        public static Bounds ToBounds(Bounds3 b)
        {
            if (!b.IsValid) return new Bounds(Vector3.zero, Vector3.zero);
            return new Bounds(ToVector3(b.Center), ToVector3(b.Size));
        }

        public static Bounds3 ToBounds3(Bounds b) => new Bounds3(ToVec3(b.min), ToVec3(b.max));

        /// <summary>Affine part of a Unity matrix (upper 3x3 plus translation). Used for world to sim and back.</summary>
        public static Transform3 ToTransform3(Matrix4x4 m)
        {
            var linear = new Mat3(m.m00, m.m01, m.m02, m.m10, m.m11, m.m12, m.m20, m.m21, m.m22);
            return new Transform3(linear, new Vec3(m.m03, m.m13, m.m23));
        }

        public static Matrix4x4 ToMatrix4x4(Transform3 t)
        {
            var m = Matrix4x4.identity;
            m.m00 = t.Linear.m00; m.m01 = t.Linear.m01; m.m02 = t.Linear.m02; m.m03 = t.Translation.x;
            m.m10 = t.Linear.m10; m.m11 = t.Linear.m11; m.m12 = t.Linear.m12; m.m13 = t.Translation.y;
            m.m20 = t.Linear.m20; m.m21 = t.Linear.m21; m.m22 = t.Linear.m22; m.m23 = t.Translation.z;
            return m;
        }

        /// <summary>Rigid part only (world position and rotation); scale is dropped.</summary>
        public static Pose3 ToPose3(Transform t) => new Pose3(ToVec3(t.position), ToQuat(t.rotation));

        public static Pose3 ToPose3(Vector3 position, Quaternion rotation) => new Pose3(ToVec3(position), ToQuat(rotation));

        /// <summary>
        /// Copies a Unity mesh into a MeshData: positions, normals and UV0 when present, every submesh as a triangle
        /// list (Mesh.GetTriangles triangulates quads and strips). The mesh must be readable.
        /// </summary>
        public static MeshData ToMeshData(Mesh mesh, string name = null)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (!mesh.isReadable) Debug.LogWarning("Surgeo: mesh '" + mesh.name + "' is not readable; enable Read/Write in its import settings. Conversion may fail in a player build.");
            Vector3[] verts = mesh.vertices;
            Vector3[] normals = mesh.normals;
            Vector2[] uvs = mesh.uv;
            int n = verts.Length;
            var data = new MeshData { Name = name ?? mesh.name ?? "mesh" };
            var positions = new Vec3[n];
            for (int i = 0; i < n; i++) positions[i] = ToVec3(verts[i]);
            data.Positions = positions;
            if (normals != null && normals.Length == n)
            {
                var nrm = new Vec3[n];
                for (int i = 0; i < n; i++) nrm[i] = ToVec3(normals[i]);
                data.Normals = nrm;
            }
            if (uvs != null && uvs.Length == n)
            {
                var uv = new Vec2[n];
                for (int i = 0; i < n; i++) uv[i] = ToVec2(uvs[i]);
                data.UVs = uv;
            }
            int subCount = Mathf.Max(1, mesh.subMeshCount);
            var ranges = new List<SubMeshRange>(subCount);
            var tris = new List<int>();
            for (int s = 0; s < subCount; s++)
            {
                int[] sub = mesh.GetTriangles(s);
                if (sub == null) sub = Array.Empty<int>();
                ranges.Add(new SubMeshRange(tris.Count, sub.Length, s));
                tris.AddRange(sub);
            }
            data.Triangles = tris.ToArray();
            data.SubMeshes = ranges.ToArray();
            data.ComputeTriangleSubMeshIds();
            return data;
        }

        /// <summary>
        /// Builds (or refills) a Unity mesh from a MeshData. Submeshes are preserved; the index format switches to
        /// 32 bit when there are more than 65535 vertices. Normals are recalculated when the data has none.
        /// </summary>
        public static Mesh ToUnityMesh(MeshData data, Mesh reuse = null)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            Mesh mesh = reuse != null ? reuse : new Mesh();
            mesh.Clear(false);
            mesh.name = data.Name ?? "mesh";
            int n = data.VertexCount;
            mesh.indexFormat = n > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            var verts = new Vector3[n];
            for (int i = 0; i < n; i++) verts[i] = ToVector3(data.Positions[i]);
            mesh.SetVertices(verts);
            if (data.HasNormals)
            {
                var nrm = new Vector3[n];
                for (int i = 0; i < n; i++) nrm[i] = ToVector3(data.Normals[i]);
                mesh.SetNormals(nrm);
            }
            if (data.HasUVs)
            {
                var uv = new Vector2[n];
                for (int i = 0; i < n; i++) uv[i] = ToVector2(data.UVs[i]);
                mesh.SetUVs(0, uv);
            }
            data.EnsureSubMeshes();
            int subCount = Mathf.Max(1, data.SubMeshCount);
            mesh.subMeshCount = subCount;
            for (int s = 0; s < subCount; s++)
            {
                SubMeshRange r = data.SubMeshes[s];
                int start = Mathf.Clamp(r.IndexStart, 0, data.Triangles.Length);
                int count = Mathf.Clamp(r.IndexCount, 0, data.Triangles.Length - start);
                var sub = new int[count];
                Array.Copy(data.Triangles, start, sub, 0, count);
                mesh.SetTriangles(sub, s, false, 0);
            }
            if (!data.HasNormals) mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>Copies the first count elements. dst must hold at least count entries.</summary>
        public static void CopyPositions(Vec3[] src, int count, Vector3[] dst)
        {
            for (int i = 0; i < count; i++)
            {
                Vec3 v = src[i];
                dst[i].x = v.x; dst[i].y = v.y; dst[i].z = v.z;
            }
        }

        /// <summary>Copies the first count elements and applies an affine matrix to each (sim space to mesh local space).</summary>
        public static void CopyPositions(Vec3[] src, int count, Vector3[] dst, Matrix4x4 transform)
        {
            for (int i = 0; i < count; i++)
            {
                Vec3 v = src[i];
                dst[i] = transform.MultiplyPoint3x4(new Vector3(v.x, v.y, v.z));
            }
        }

        public static void CopyPositions(Vector3[] src, int count, Vec3[] dst)
        {
            for (int i = 0; i < count; i++)
            {
                Vector3 v = src[i];
                dst[i].x = v.x; dst[i].y = v.y; dst[i].z = v.z;
            }
        }

        /// <summary>Uniform scale of an affine matrix (cube root of the determinant of its linear part).</summary>
        public static float UniformScale(Matrix4x4 m)
        {
            float det = m.m00 * (m.m11 * m.m22 - m.m12 * m.m21) - m.m01 * (m.m10 * m.m22 - m.m12 * m.m20) + m.m02 * (m.m10 * m.m21 - m.m11 * m.m20);
            return Mathf.Pow(Mathf.Abs(det), 1f / 3f);
        }
    }
}
