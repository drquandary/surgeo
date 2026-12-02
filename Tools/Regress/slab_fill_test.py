"""Test of the sheet slab fill (-surgeo-world-sheet-mm, T1130 item T9) without Unity.

    python slab_fill_test.py [--project DIR] [--out DIR]

Takes the C# text of DissectWorld.MarkNear and DissectWorld.ClosestOnTriangle (DissectWorld.cs) and of
DissectWorld.SlabReachM (DissectWorld.AutoAdd.cs) from the tree as they are, compiles them with a small stand-in for
UnityEngine.Vector3 and Mathf using Unity's own Roslyn and .NET runtime (the paths csc_check.py uses), and runs:

  A  a flat square sheet (60 mm, two triangles of 30 cells a side) at T = 4 on the 2 mm lattice: every column inside
     it holds exactly 2 cells (3 when the sheet lies exactly on a lattice plane: the band is closed);
  B  the same square turned 40 ways at random, as 2 and as 128 triangles: the same cells either way, the inside of the
     band fully filled, no 6- or 26-connected path of empty cells from one side to the other (no holes), one piece;
  C  a closed sheet 1.2 mm thick (two faces and a rim): 2 or 3 cells across, no holes;
  D  first come: cells another organ owns before the slab fill keep their owner;
  E  T = 0: the reach is 0, and the build's call (if reach > 0) fills nothing;
  F  for contrast, a fill by distance to the VERTICES of the two triangles leaves the inside empty;
  G  the join (-surgeo-world-sheet-join, T9b; DissectWorld.SlabShares and SlabJoinPick, DissectWorld.AutoAdd.cs): a slab
     between a long thin rod along its edge and a small blob on its face joins the rod (more shared blocks); a large pad
     on its face wins over the rod; a far organ shares no block; a class-1 or data-tissue best neighbour is never joined.

Prints one line a test and "slab_fill_test: PASS" or "slab_fill_test: FAIL"; exits 1 on a failure.
"""
import argparse, glob, json, os, re, subprocess, sys, tempfile

ED = r"C:\Program Files\Unity\Hub\Editor\6000.0.80f1\Editor\Data"

SHIM = r"""
using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityEngine
{
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 operator +(Vector3 a, Vector3 b) => new Vector3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3(a.x - b.x, a.y - b.y, a.z - b.z);
        public static Vector3 operator -(Vector3 a) => new Vector3(-a.x, -a.y, -a.z);
        public static Vector3 operator *(Vector3 a, float d) => new Vector3(a.x * d, a.y * d, a.z * d);
        public static Vector3 operator *(float d, Vector3 a) => new Vector3(a.x * d, a.y * d, a.z * d);
        public static Vector3 operator /(Vector3 a, float d) => new Vector3(a.x / d, a.y / d, a.z / d);
        public static float Dot(Vector3 a, Vector3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static Vector3 Cross(Vector3 a, Vector3 b) => new Vector3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
        public static Vector3 Min(Vector3 a, Vector3 b) => new Vector3(System.Math.Min(a.x, b.x), System.Math.Min(a.y, b.y), System.Math.Min(a.z, b.z));
        public static Vector3 Max(Vector3 a, Vector3 b) => new Vector3(System.Math.Max(a.x, b.x), System.Math.Max(a.y, b.y), System.Math.Max(a.z, b.z));
        public float sqrMagnitude => x * x + y * y + z * z;
        public float magnitude => (float)System.Math.Sqrt(x * x + y * y + z * z);
        public Vector3 normalized { get { float m = magnitude; return m > 1e-12f ? this / m : new Vector3(0, 0, 0); } }
    }
    public static class Mathf
    {
        public static int Max(int a, int b) => a > b ? a : b;
        public static int Min(int a, int b) => a < b ? a : b;
        public static float Max(float a, float b) => a > b ? a : b;
        public static float Min(float a, float b) => a < b ? a : b;
        public static float Abs(float f) => System.Math.Abs(f);
        public static int CeilToInt(float f) => (int)System.Math.Ceiling(f);
        public static int FloorToInt(float f) => (int)System.Math.Floor(f);
    }
}
"""

TEST = r"""
class W
{
    public float _lh; public Vector3 _origin; public int _nx, _ny, _nz; public int[] _owner;
    public int Idx(int i, int j, int k) => i + _nx * (j + _ny * k);
@@METHODS@@
}

static class T
{
    const float H = 0.002f;           // the coarse lattice, 2 mm
    const float SheetM = 0.004f;      // -surgeo-world-sheet-mm 4
    static int fails = 0;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what); if (!ok) fails++; }

    static W Lattice(int n) => new W { _lh = H, _origin = new Vector3(0, 0, 0), _nx = n, _ny = n, _nz = n, _owner = new int[n * n * n] };

    // a square of side L (m) centred at c, spanned by unit u and v, cut into k x k quads (2 k^2 triangles)
    static void Square(Vector3 c, Vector3 u, Vector3 v, float L, int k, List<Vector3> V, List<int> Tr)
    {
        int b = V.Count;
        for (int j = 0; j <= k; j++) for (int i = 0; i <= k; i++) V.Add(c + u * (L * (i / (float)k - 0.5f)) + v * (L * (j / (float)k - 0.5f)));
        for (int j = 0; j < k; j++) for (int i = 0; i < k; i++)
        {
            int a = b + i + (k + 1) * j, a1 = a + 1, a2 = a + k + 1, a3 = a2 + 1;
            Tr.Add(a); Tr.Add(a1); Tr.Add(a3); Tr.Add(a); Tr.Add(a3); Tr.Add(a2);
        }
    }

    static Vector3 Node(W w, int c) { int i = c % w._nx, j = (c / w._nx) % w._ny, k = c / (w._nx * w._ny); return new Vector3(i, j, k) * H + w._origin; }

    // the cells of the band's inside (within 2 cells of the rim left out), their signed distance in cells; empty ones must not join the two sides
    static void Holes(W w, int owner, Vector3 c, Vector3 u, Vector3 v, float L, float reachCells, float faceHalfCells, string tag)
    {
        Vector3 nrm = Vector3.Cross(u, v).normalized;
        int N = w._owner.Length, nx = w._nx, ny = w._ny, nz = w._nz;
        var s = new float[N]; var inR = new bool[N];
        int inside = 0, insideFilled = 0;
        for (int q = 0; q < N; q++)
        {
            Vector3 d = Node(w, q) - c;
            float a = Vector3.Dot(d, u) / H, b = Vector3.Dot(d, v) / H, z = Vector3.Dot(d, nrm) / H;
            float half = 0.5f * L / H - 2f;
            if (Math.Abs(a) > half || Math.Abs(b) > half || Math.Abs(z) > reachCells + faceHalfCells + 3f) continue;
            inR[q] = true; s[q] = z;
            if (Math.Abs(z) <= reachCells + faceHalfCells - 1e-4f) { inside++; if (w._owner[q] == owner) insideFilled++; }
        }
        Check(inside > 0 && insideFilled == inside, tag + ": the band's inside filled, " + insideFilled + " of " + inside + " cells");
        foreach (int conn in new[] { 6, 26 })
        {
            var seen = new bool[N]; var queue = new Queue<int>(); bool leak = false;
            for (int q = 0; q < N; q++) if (inR[q] && w._owner[q] == 0 && s[q] > 0f) { seen[q] = true; queue.Enqueue(q); }
            while (queue.Count > 0 && !leak)
            {
                int q = queue.Dequeue(); int i = q % nx, j = (q / nx) % ny, k = q / (nx * ny);
                for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int m = Math.Abs(dx) + Math.Abs(dy) + Math.Abs(dz);
                    if (m == 0 || (conn == 6 && m > 1)) continue;
                    int ii = i + dx, jj = j + dy, kk = k + dz;
                    if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                    int q2 = ii + nx * (jj + ny * kk);
                    if (!inR[q2] || seen[q2] || w._owner[q2] != 0) continue;
                    if (s[q2] < 0f) { leak = true; break; }
                    seen[q2] = true; queue.Enqueue(q2);
                }
            }
            Check(!leak, tag + ": no " + conn + "-connected path of empty cells through the slab");
        }
    }

    static int Pieces(W w, int owner)
    {
        int N = w._owner.Length, nx = w._nx, ny = w._ny, nz = w._nz, pieces = 0;
        var seen = new bool[N];
        for (int q0 = 0; q0 < N; q0++)
        {
            if (w._owner[q0] != owner || seen[q0]) continue;
            pieces++; var st = new Stack<int>(); st.Push(q0); seen[q0] = true;
            while (st.Count > 0)
            {
                int q = st.Pop(); int i = q % nx, j = (q / nx) % ny, k = q / (nx * ny);
                for (int f = 0; f < 6; f++)
                {
                    int ii = i + (f == 0 ? 1 : f == 1 ? -1 : 0), jj = j + (f == 2 ? 1 : f == 3 ? -1 : 0), kk = k + (f == 4 ? 1 : f == 5 ? -1 : 0);
                    if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                    int q2 = ii + nx * (jj + ny * kk);
                    if (w._owner[q2] == owner && !seen[q2]) { seen[q2] = true; st.Push(q2); }
                }
            }
        }
        return pieces;
    }

    static int Count(W w, int owner) { int n = 0; foreach (int o in w._owner) if (o == owner) n++; return n; }

    static int Main()
    {
        float reach = W.SlabReachM(SheetM, true, 0f);
        Check(Math.Abs(reach - 0.002f) < 1e-7f, "SlabReachM(4 mm, open) = " + (reach * 1e3f).ToString("0.000") + " mm (T/2)");
        float rc = reach / H;      // the build's MarkNear(..., sr / h, ...)

        // ---- A: an axis-aligned square, two triangles of 30 cells a side
        foreach (float off in new[] { 0.37f, 0f })
        {
            W w = Lattice(48);
            var V = new List<Vector3>(); var Tr = new List<int>();
            Vector3 c = new Vector3(24f * H, 24f * H, (20f + off) * H);
            Square(c, new Vector3(1, 0, 0), new Vector3(0, 1, 0), 0.060f, 1, V, Tr);
            w.MarkNear(V.ToArray(), Tr.ToArray(), rc, 5);
            int lo = int.MaxValue, hi = 0, cols = 0;
            for (int j = 0; j < 48; j++) for (int i = 0; i < 48; i++)
            {
                if (Math.Abs(i - 24) > 13 || Math.Abs(j - 24) > 13) continue;      // inside the square by at least 1 cell
                int n = 0; for (int k = 0; k < 48; k++) if (w._owner[w.Idx(i, j, k)] == 5) n++;
                lo = Math.Min(lo, n); hi = Math.Max(hi, n); cols++;
            }
            int want = off == 0f ? 3 : 2;
            Check(lo == want && hi == want, "A flat square, offset " + off.ToString("0.00") + " cell: " + cols + " columns inside, " + lo + " to " + hi + " cells each (want " + want + "), " + Count(w, 5) + " particles, " + Pieces(w, 5) + " piece(s)");
            Check(Pieces(w, 5) == 1, "A one piece (6-connected)");
        }

        // ---- B: the square turned at random, 2 and 128 triangles
        var rng = new Random(1130);
        int worstLayers = 0; double sumPer = 0; int bad = 0;
        for (int t = 0; t < 40; t++)
        {
            Vector3 a = new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f).normalized;
            Vector3 r = new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f);
            Vector3 u = (r - a * Vector3.Dot(r, a)).normalized, v = Vector3.Cross(a, u).normalized;
            Vector3 c = new Vector3((32f + (float)rng.NextDouble()) * H, (32f + (float)rng.NextDouble()) * H, (32f + (float)rng.NextDouble()) * H);
            W w2 = Lattice(64), w128 = Lattice(64);
            var V = new List<Vector3>(); var Tr = new List<int>(); Square(c, u, v, 0.060f, 1, V, Tr);
            w2.MarkNear(V.ToArray(), Tr.ToArray(), rc, 5);
            V.Clear(); Tr.Clear(); Square(c, u, v, 0.060f, 8, V, Tr);
            w128.MarkNear(V.ToArray(), Tr.ToArray(), rc, 5);
            int diff = 0; for (int q = 0; q < w2._owner.Length; q++) if ((w2._owner[q] == 5) != (w128._owner[q] == 5)) diff++;
            if (diff > 0) bad++;
            int before = fails;
            Holes(w2, 5, c, u, v, 0.060f, rc, 0f, "B turn " + t);
            if (Pieces(w2, 5) != 1) { Check(false, "B turn " + t + ": " + Pieces(w2, 5) + " pieces"); }
            int n = Count(w2, 5);
            double per = n / (0.060 * 0.060 / (H * H));      // particles per cell of area: the thickness in cells
            sumPer += per; worstLayers = Math.Max(worstLayers, fails - before);
        }
        Check(bad == 0, "B 40 turns: 2 and 128 triangles give the same cells (" + bad + " differ)");
        Console.WriteLine("  info B mean particles per cell of area " + (sumPer / 40).ToString("0.00") + " (2.00 = two cells thick, plus the rounded rim)");

        // ---- C: a closed sheet 1.2 mm thick (two faces and a rim), the auto-add's reach for it
        {
            float th = 0.0012f; float rcl = W.SlabReachM(SheetM, false, th) / H;
            W w = Lattice(64);
            Vector3 a = new Vector3(0.3f, 0.2f, 0.93f).normalized;
            Vector3 u = (new Vector3(1, 0, 0) - a * a.x).normalized, v = Vector3.Cross(a, u).normalized;
            Vector3 c = new Vector3(32.3f * H, 31.7f * H, 32.1f * H);
            var V = new List<Vector3>(); var Tr = new List<int>();
            Square(c + a * (0.5f * th), u, v, 0.060f, 2, V, Tr); Square(c - a * (0.5f * th), u, v, 0.060f, 2, V, Tr);
            // the rim: four thin quads
            for (int e = 0; e < 4; e++)
            {
                Vector3 du = e < 2 ? u : v, dv = e < 2 ? v : u; float sg = (e % 2 == 0) ? 1f : -1f;
                Vector3 m = c + du * (sg * 0.030f);
                int b = V.Count;
                V.Add(m + dv * 0.030f + a * (0.5f * th)); V.Add(m - dv * 0.030f + a * (0.5f * th)); V.Add(m - dv * 0.030f - a * (0.5f * th)); V.Add(m + dv * 0.030f - a * (0.5f * th));
                Tr.Add(b); Tr.Add(b + 1); Tr.Add(b + 2); Tr.Add(b); Tr.Add(b + 2); Tr.Add(b + 3);
            }
            w.MarkNear(V.ToArray(), Tr.ToArray(), rcl, 5);
            Holes(w, 5, c, u, v, 0.060f, rcl, 0.5f * th / H, "C closed 1.2 mm sheet");
            int n = Count(w, 5);
            Check(Pieces(w, 5) == 1, "C one piece; " + n + " particles, " + (n / (0.060 * 0.060 / (H * H))).ToString("0.00") + " per cell of area (want about 2.6: T + 1.2 mm)");
        }

        // ---- D: first come: another organ's cells keep their owner
        {
            W w = Lattice(48);
            int other = 0;
            for (int k = 0; k < 48; k++) for (int j = 0; j < 48; j++) for (int i = 0; i < 48; i++)
            {
                // a rod (the colon, say) of radius 5 cells along x that the sheet's plane cuts
                float dy = j - 24f, dz = k - 20.4f;
                if (dy * dy + dz * dz <= 25f) { w._owner[w.Idx(i, j, k)] = 7; other++; }
            }
            var snap = (int[])w._owner.Clone();
            var V = new List<Vector3>(); var Tr = new List<int>();
            Square(new Vector3(24f * H, 24f * H, 20.37f * H), new Vector3(1, 0, 0), new Vector3(0, 1, 0), 0.060f, 1, V, Tr);
            w.MarkNear(V.ToArray(), Tr.ToArray(), rc, 5);
            int changed = 0; for (int q = 0; q < snap.Length; q++) if (snap[q] != 0 && w._owner[q] != snap[q]) changed++;
            Check(changed == 0 && Count(w, 7) == other, "D first come: " + other + " cells of another organ, " + changed + " taken by the slab; the slab took " + Count(w, 5) + " free cells");
        }

        // ---- E: T = 0
        {
            float r0 = W.SlabReachM(0f, true, 0f), r1 = W.SlabReachM(0f, false, 0.0012f);
            W w = Lattice(48);
            var V = new List<Vector3>(); var Tr = new List<int>();
            Square(new Vector3(24f * H, 24f * H, 20.37f * H), new Vector3(1, 0, 0), new Vector3(0, 1, 0), 0.060f, 1, V, Tr);
            float sr = r0; if (sr > 0f) w.MarkNear(V.ToArray(), Tr.ToArray(), sr / H, 5);      // the build's call, as written in DissectWorld.cs
            Check(r0 == 0f && r1 == 0f && Count(w, 5) == 0, "E T = 0: reach " + r0 + " and " + r1 + ", " + Count(w, 5) + " cells filled");
        }

        // ---- F: by the vertices only (not the rule): the inside of the two big triangles stays empty
        {
            W w = Lattice(48);
            var V = new List<Vector3>(); var Tr = new List<int>();
            Square(new Vector3(24f * H, 24f * H, 20.37f * H), new Vector3(1, 0, 0), new Vector3(0, 1, 0), 0.060f, 1, V, Tr);
            int empty = 0, cols = 0;
            for (int j = 11; j <= 37; j++) for (int i = 11; i <= 37; i++)
            {
                cols++; bool any = false;
                for (int k = 0; k < 48 && !any; k++) foreach (Vector3 p in V) if (((new Vector3(i, j, k) * H) - p).sqrMagnitude <= reach * reach) { any = true; break; }
                if (!any) empty++;
            }
            Console.WriteLine("  info F by vertices only: " + empty + " of " + cols + " columns inside the square would be holes (the triangle rule leaves 0, test A)");
        }

        // ---- G: the join (T9b). Organ 0 the slab; 1 a rod along its edge; 2 a blob (or a pad) on its face; 3 far away. First come, as at the build.
        foreach (bool pad in new[] { false, true })
        {
            W w = Lattice(48);
            for (int k = 0; k < 48; k++) for (int j = 0; j < 48; j++) for (int i = 0; i < 48; i++)
            {
                int q = w.Idx(i, j, k);
                if (i >= 9 && i <= 39 && (j - 40f) * (j - 40f) + (k - 20.4f) * (k - 20.4f) <= 2.25f) w._owner[q] = 2;
                else if (!pad && (i - 24f) * (i - 24f) + (j - 24f) * (j - 24f) + (k - 23.4f) * (k - 23.4f) <= 2.25f) w._owner[q] = 3;
                else if (pad && i >= 12 && i <= 36 && j >= 12 && j <= 34 && k >= 22 && k <= 25) w._owner[q] = 3;
                else if ((i - 5f) * (i - 5f) + (j - 5f) * (j - 5f) + (k - 40f) * (k - 40f) <= 4f) w._owner[q] = 4;
            }
            var V = new List<Vector3>(); var Tr = new List<int>();
            Square(new Vector3(24f * H, 24f * H, 20.37f * H), new Vector3(1, 0, 0), new Vector3(0, 1, 0), 0.060f, 1, V, Tr);
            w.MarkNear(V.ToArray(), Tr.ToArray(), rc, 1);
            int[] sh = W.SlabShares(w._owner, 48, 48, 48, 0, 4);
            var skip = new[] { true, false, false, false };
            int pick = W.SlabJoinPick(sh, new[] { 2, 2, 2, 2 }, new[] { 5, 3, 4, 6 }, skip, out int best, out int second);
            int want = pad ? 2 : 1, other = pad ? 1 : 2;
            string what = pad ? "a pad on its face" : "a rod along its edge";
            Check(pick == want && best == want && second == other && sh[want] > sh[other] && sh[3] == 0, "G " + (pad ? "pad" : "rod") + ": shared blocks rod " + sh[1] + ", " + (pad ? "pad " : "blob ") + sh[2] + ", far " + sh[3] + ": joins " + what + " (organ " + pick + "), runner-up organ " + second);
            int pick1 = W.SlabJoinPick(sh, new[] { 2, 2, 2, 2 }, want == 1 ? new[] { 5, 1, 4, 6 } : new[] { 5, 3, 1, 6 }, skip, out int b1, out _);
            int pickD = W.SlabJoinPick(sh, want == 1 ? new[] { 2, 1, 2, 2 } : new[] { 2, 2, 1, 2 }, new[] { 5, 3, 4, 6 }, skip, out int bD, out _);
            Check(pick1 == -1 && b1 == want && pickD == -1 && bD == want, "G " + (pad ? "pad" : "rod") + ": the same best neighbour in class 1, or a data tissue, is never joined (pick " + pick1 + ", " + pickD + ")");
        }

        Console.WriteLine("slab_fill_test: " + (fails == 0 ? "PASS" : "FAIL (" + fails + ")"));
        return fails == 0 ? 0 : 1;
    }
}
"""


def method(src, sig):
    """The text of a method from its signature to its closing brace (or, expression-bodied, to the end of its line)."""
    i = src.find(sig)
    if i < 0:
        raise SystemExit("not found: " + sig)
    line_end = src.find("\n", i)
    first = src.find("{", i)
    arrow = src.find("=>", i)
    if arrow >= 0 and arrow < line_end and (first < 0 or arrow < first):
        return src[i:line_end + 1]
    depth = 0
    for j in range(first, len(src)):
        if src[j] == "{":
            depth += 1
        elif src[j] == "}":
            depth -= 1
            if depth == 0:
                return src[i:j + 1] + "\n"
    raise SystemExit("unbalanced: " + sig)


def main():
    ap = argparse.ArgumentParser()
    here = os.path.dirname(os.path.abspath(__file__))
    ap.add_argument("--project", default=os.path.abspath(os.path.join(here, "..", "..")))
    ap.add_argument("--out", default=os.path.join(tempfile.gettempdir(), "slab_fill_test"))
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    tis = os.path.join(a.project, "Assets", "Surgeo", "Runtime", "Tissue")
    dw = open(os.path.join(tis, "DissectWorld.cs"), encoding="utf-8").read()
    aa = open(os.path.join(tis, "DissectWorld.AutoAdd.cs"), encoding="utf-8").read()
    body = method(dw, "void MarkNear(Vector3[] v, int[] tris, float reach, int owner)")
    body = body.replace("void MarkNear(", "public void MarkNear(", 1)
    body += method(dw, "static Vector3 ClosestOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)")
    body += method(aa, "static float SlabReachM(float sheetM, bool open, float thickness)").replace("static float SlabReachM(", "public static float SlabReachM(", 1)
    body += method(aa, "static int[] SlabShares(int[] owner, int nx, int ny, int nz, int slab, int organs)").replace("static int[] SlabShares(", "public static int[] SlabShares(", 1)
    body += method(aa, "static int SlabJoinPick(int[] shares, int[] group, int[] cls, bool[] skip, out int best, out int second)").replace("static int SlabJoinPick(", "public static int SlabJoinPick(", 1)
    src = os.path.join(a.out, "slab_fill_test.cs")
    with open(src, "w", encoding="ascii", newline="\n") as f:
        f.write(SHIM + TEST.replace("@@METHODS@@", body))
    rt = sorted(glob.glob(os.path.join(ED, "NetCoreRuntime", "shared", "Microsoft.NETCore.App", "*")))
    if not rt:
        raise SystemExit("no .NET runtime under " + ED)
    rtdir = rt[-1]
    refs = [os.path.join(rtdir, n + ".dll") for n in ("System.Private.CoreLib", "System.Runtime", "System.Console", "System.Collections")]
    exe = os.path.join(a.out, "slab_fill_test.dll")
    r = subprocess.run([os.path.join(ED, "NetCoreRuntime", "dotnet.exe"), os.path.join(ED, "DotNetSdkRoslyn", "csc.dll"), "-nologo",
                        "-target:exe", "-langversion:9.0", "-nostdlib", "-out:" + exe] + ["-r:" + p for p in refs] + [src],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        print(r.stdout[-4000:], r.stderr[-2000:])
        print("slab_fill_test: FAIL (compile)")
        sys.exit(1)
    ver = os.path.basename(rtdir)
    with open(os.path.join(a.out, "slab_fill_test.runtimeconfig.json"), "w", newline="\n") as f:
        json.dump({"runtimeOptions": {"tfm": "net6.0", "framework": {"name": "Microsoft.NETCore.App", "version": ver}}}, f)
    r = subprocess.run([os.path.join(ED, "NetCoreRuntime", "dotnet.exe"), exe], capture_output=True, text=True, encoding="utf-8", errors="replace")
    sys.stdout.write(r.stdout)
    if r.stderr.strip():
        sys.stdout.write(r.stderr[-2000:])
    sys.exit(r.returncode)


if __name__ == "__main__":
    main()
