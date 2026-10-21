using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Tests
{
    /// <summary>
    /// BakedAnatomy: a sphere's baked field read where the sphere is drawn now, after it was turned and moved (the rigid
    /// fit) and after it was bulged on one side (the leftover grid), and the composed world grid agreeing with it.
    /// </summary>
    public class BakedAnatomyTests
    {
        const float R = 0.04f;

        static Mesh Sphere()
        {
            var v = new List<Vector3>();
            int rings = 24, segments = 32;
            for (int i = 0; i <= rings; i++)
            {
                float th = Mathf.PI * i / rings;
                for (int j = 0; j < segments; j++)
                {
                    float ph = 2f * Mathf.PI * j / segments;
                    v.Add(new Vector3(R * Mathf.Sin(th) * Mathf.Cos(ph), R * Mathf.Cos(th), R * Mathf.Sin(th) * Mathf.Sin(ph)));
                }
            }
            var t = new List<int>();
            for (int i = 0; i < rings; i++)
                for (int j = 0; j < segments; j++)
                {
                    int a = i * segments + j, b = i * segments + (j + 1) % segments, c = (i + 1) * segments + j, d = (i + 1) * segments + (j + 1) % segments;
                    t.Add(a); t.Add(b); t.Add(c); t.Add(b); t.Add(d); t.Add(c);
                }
            var m = new Mesh();
            m.SetVertices(v);
            m.SetTriangles(t, 0);
            m.RecalculateBounds();
            return m;
        }

        [Test]
        public void ReadsTheShapeAsDrawn()
        {
            string folder = Path.Combine(Application.temporaryCachePath, "baked_anatomy_test");
            Directory.CreateDirectory(folder);
            var go = new GameObject("Test organ");
            var rest = Sphere();
            var drawn = Object.Instantiate(rest);
            go.AddComponent<MeshFilter>().sharedMesh = drawn;
            go.transform.position = new Vector3(0.1f, 0.2f, 0.3f);
            var baked = new BakedAnatomy();
            try
            {
                var rv = new List<Vector3>(); rest.GetVertices(rv);
                var verts = new Vec3[rv.Count];
                for (int i = 0; i < verts.Length; i++) verts[i] = new Vec3(rv[i].x, rv[i].y, rv[i].z);
                File.WriteAllBytes(Path.Combine(folder, "Test organ.bytes"), AnatomyField.Bake("Test organ", verts, rest.triangles, 0.002f, 0.03f, 0.008f, 0f).ToBytes());
                Assert.AreEqual(1, baked.Load(folder, new List<(MeshFilter, bool)> { (go.GetComponent<MeshFilter>(), false) }, f => rest));

                // Turned 30 degrees about z and moved 1 cm along x, in the mesh (as a blend writes it).
                Quaternion q = Quaternion.Euler(0f, 0f, 30f);
                var moved = new List<Vector3>();
                foreach (Vector3 p in rv) moved.Add(q * p + new Vector3(0.01f, 0f, 0f));
                drawn.SetVertices(moved);
                baked.Refit(true);
                Vector3 centre = go.transform.position + new Vector3(0.01f, 0f, 0f);
                Assert.IsTrue(baked.SampleAt(centre, false, out float c));
                Assert.That(c, Is.LessThan(-0.03f), "the moved centre is deep inside");
                Assert.IsTrue(baked.SampleAt(centre + q * new Vector3(R + 0.005f, 0f, 0f), false, out float o));
                Assert.That(o, Is.EqualTo(0.005f).Within(0.0015f), "5 mm out of the turned sphere");
                Assert.That(baked.MostLeftover, Is.LessThan(0.0002f), "a rigid move leaves nothing over");

                // Bulged 8 mm out on +x (its rest shape is a sphere): read out there by the leftover grid.
                var bulged = new List<Vector3>();
                foreach (Vector3 p in rv) { float k = Mathf.Max(0f, p.x / R); bulged.Add(p + new Vector3(0.008f * k * k, 0f, 0f)); }
                drawn.SetVertices(bulged);
                baked.Refit(true);
                Vector3 tip = go.transform.position + new Vector3(R + 0.008f, 0f, 0f);
                Assert.IsTrue(baked.SampleAt(tip - new Vector3(0.003f, 0f, 0f), false, out float inBulge));
                Assert.That(inBulge, Is.LessThan(-0.001f), "3 mm inside the bulge's tip");
                Assert.IsTrue(baked.SampleAt(tip + new Vector3(0.004f, 0f, 0f), false, out float pastBulge));
                Assert.That(pastBulge, Is.EqualTo(0.004f).Within(0.002f), "4 mm past the bulge's tip");

                // The composed grid agrees with the parts.
                var box = new Bounds(go.transform.position, Vector3.one * 0.12f);
                int3 dims = (int3)math.ceil((float3)box.size / 0.002f) + 1;
                var dist = new NativeArray<float>(dims.x * dims.y * dims.z, Allocator.TempJob);
                baked.Compose(false, dist, (float3)box.min, dims, 0.002f, 0).Complete();
                Assert.IsTrue(StaticDistanceField.Sample(dist, (float3)box.min, dims, 0.002f, (float3)(tip + new Vector3(0.004f, 0f, 0f)), out float g));
                Assert.That(g, Is.EqualTo(pastBulge).Within(0.0008f));
                dist.Dispose();
            }
            finally
            {
                baked.Dispose();
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(drawn);
                Object.DestroyImmediate(rest);
                Directory.Delete(folder, true);
            }
        }
    }
}
