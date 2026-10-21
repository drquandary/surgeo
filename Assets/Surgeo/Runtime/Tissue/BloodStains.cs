using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Where the blood that leaves the bleeding tissue goes (every <see cref="TissueBleeding"/> in the scene): each point's
    /// drips gather until they make a drop (<see cref="DropAmount"/>), and the drop lands somewhere (<see cref="Field"/>,
    /// a <see cref="BloodStainField"/>; drawn by a pipeline's own component, BloodStainDecals on HDRP).
    ///
    /// A drop from a wound wall at the tissue's underside (the bottom of a wound cut through the wall) falls straight
    /// down: onto bleeding tissue in its way (it joins that film and moves with it), else onto the first collider
    /// of <see cref="LandOn"/> (the static parts in the operative field) within <see cref="FallReach"/>: a glossy pool
    /// on an organ under the wound. A drop from the edge of the skin band the film draws runs on downhill over the skin
    /// (the plane of the skin where it left, gravity along it) until it reaches cloth (<see cref="Cloth"/>, the drape:
    /// looked for straight down under the run) within <see cref="RunReach"/>, and soaks in there: the dark spots on a
    /// drape at the edge of its window below a wound. A drop from a cut that does not go through stays in the wound, and
    /// a drop that finds nothing within its reach is lost (both counted).
    ///
    /// General: it needs only bleeding tissue, colliders under it and cloth meshes, nothing of one operation.
    /// </summary>
    [DefaultExecutionOrder(150)] // LateUpdate after TissueBleeding (100) stepped the films
    public sealed class BloodStains : MonoBehaviour
    {
        [Tooltip("Blood (film units) a point gathers from its drips before it leaves as one drop.")]
        public float DropAmount = 0.25f;
        [Tooltip("Layers whose colliders catch falling blood (the operative field's static parts).")]
        public LayerMask LandOn = 0;
        [Tooltip("Farthest (m) a drop falls.")]
        public float FallReach = 0.3f;
        [Tooltip("A falling drop lands on bleeding tissue (its film) whose surface comes within this (m) of its line, and at least CatchBelow under where it left.")]
        public float CatchWidth = 0.002f;
        public float CatchBelow = 0.003f;
        /// <summary>A static cloth surface: its mesh (the asset, readable; not a statically batched copy) and where it is.</summary>
        [Serializable]
        public struct ClothSurface
        {
            public Mesh Mesh;
            public Transform Transform;
        }

        [Tooltip("Cloth (the drape, swabs): blood that runs over the skin soaks in where it reaches it. Static meshes.")]
        public List<ClothSurface> Cloth = new List<ClothSurface>();
        [Tooltip("Farthest (m) blood runs on over the skin before it is lost.")]
        public float RunReach = 0.2f;
        [Tooltip("Step (m) along the run at which it looks for cloth.")]
        public float RunStep = 0.003f;
        [Tooltip("How far (m) above and below the run it looks for cloth.")]
        public float LookDown = 0.03f;
        [Tooltip("Slopes of the skin (sine of the angle) below this hold the blood where it left (not drawn: lost).")]
        public float FlatSlope = 0.05f;

        [Header("Stains (BloodStainField)")]
        [Tooltip("Area (m^2) one film unit covers as a pool on an organ.")]
        public float FilmArea = 4.5e-5f;
        [Tooltip("Area (m^2) one film unit covers soaked into cloth (wicked out).")]
        public float ClothArea = 9e-5f;
        public float MinRadius = 0.0015f;
        public float MaxRadius = 0.025f;
        public int MaxStains = 96;

        public BloodStainField Field { get; } = new BloodStainField();
        /// <summary>Drops so far: landed on an organ, soaked into cloth, lost (nothing within reach).</summary>
        public int Fell { get; private set; }
        public int Soaked { get; private set; }
        public int Lost { get; private set; }
        public double LostAmount { get; private set; }
        /// <summary>Drops that fell onto bleeding tissue (its film took them).</summary>
        public int OnTissue { get; private set; }
        /// <summary>Drops from a cut that does not go through: they stay in the wound (counted, not drawn).</summary>
        public int Held { get; private set; }
        public double HeldAmount { get; private set; }

        private readonly List<TissueBleeding.Drop> _drops = new List<TissueBleeding.Drop>();
        private readonly List<ClothMesh> _cloth = new List<ClothMesh>();
        private bool _clothBuilt;

        private void Start()
        {
            // -surgeo-stains-set Name=value,... sets public fields (checks of the look).
            SurgeoCommandLine.SetFields(this, SurgeoCommandLine.RawValue("-surgeo-stains-set"), "blood stains");
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                Field.FilmArea = FilmArea;
                Field.ClothArea = ClothArea;
                Field.MinRadius = MinRadius;
                Field.MaxRadius = MaxRadius;
                Field.MaxStains = MaxStains;
                if (!_clothBuilt) BuildCloth();
                _drops.Clear();
                foreach (TissueBleeding b in TissueBleeding.All)
                {
                    b.CollectDrips = true;
                    b.TakeDrops(Mathf.Max(1e-4f, DropAmount), _drops);
                }
                foreach (TissueBleeding.Drop d in _drops) Land(d);
                Field.Step(Time.deltaTime);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script BloodStains LateUpdate", fcStart); }
        }

        /// <summary>Where one drop goes (see the class).</summary>
        public void Land(TissueBleeding.Drop d)
        {
            if (!_clothBuilt) BuildCloth();
            Vector3 g = Physics.gravity.sqrMagnitude > 1e-8f ? Physics.gravity.normalized : Vector3.down;
            if (d.FromTop && d.Normal.sqrMagnitude > 0.5f && Vector3.Dot(d.Normal, -g) > 0.1f)
            {
                Vector3 run = Vector3.ProjectOnPlane(g, d.Normal);
                if (run.magnitude < FlatSlope) { LoseDrop(d.Amount); return; }
                run.Normalize();
                for (float s = RunStep; s <= RunReach; s += Mathf.Max(1e-4f, RunStep))
                {
                    Vector3 q = d.Point + run * s;
                    if (ClothUnder(q, g, out Vector3 hit, out Vector3 normal, out int id))
                    {
                        Field.Land(CoreConvert.ToVec3(hit), CoreConvert.ToVec3(normal), id, BloodStainField.Kind.Cloth, d.Amount);
                        Soaked++;
                        return;
                    }
                }
                LoseDrop(d.Amount);
                return;
            }
            if (!d.FromTop && !d.Falls)
            {
                // From a cut that does not go through: the blood stays in the wound (more than its film holds there; not drawn).
                Held++;
                HeldAmount += d.Amount;
                return;
            }
            RaycastHit rh = default;
            bool hitStatic = LandOn.value != 0 && Physics.Raycast(d.Point + g * 0.0005f, g, out rh, FallReach, LandOn, QueryTriggerInteraction.Ignore);
            // Bleeding tissue in the way (the appendix under the wound): the drop joins its film and moves with it.
            float reach = hitStatic ? rh.distance : FallReach;
            TissueBleeding onto = null;
            int at = -1;
            float best = reach;
            foreach (TissueBleeding b in TissueBleeding.All)
                if (b.FirstBelow(d.Point, g, CatchWidth, CatchBelow, best, out int i, out float dist) && dist < best) { best = dist; onto = b; at = i; }
            if (onto != null)
            {
                onto.Catch(at, d.Amount);
                OnTissue++;
                return;
            }
            if (hitStatic)
            {
                Field.Land(CoreConvert.ToVec3(rh.point), CoreConvert.ToVec3(rh.normal), rh.collider.GetInstanceID(), BloodStainField.Kind.Film, d.Amount);
                Fell++;
                return;
            }
            if (ClothUnder(d.Point + g * (0.5f * FallReach), g, out Vector3 ch, out Vector3 cn, out int cid, 0.5f * FallReach))
            {
                Field.Land(CoreConvert.ToVec3(ch), CoreConvert.ToVec3(cn), cid, BloodStainField.Kind.Cloth, d.Amount);
                Soaked++;
                return;
            }
            LoseDrop(d.Amount);
        }

        private void LoseDrop(float amount)
        {
            Lost++;
            LostAmount += amount;
        }

        // ------------------------------------------------------------------ surfaces that move (swabs)

        private readonly Dictionary<int, (Transform frame, float depth)> _frames = new Dictionary<int, (Transform, float)>();

        /// <summary>
        /// A surface that moves (a swab): stains on it are kept in its own frame (its transform's local space, so it
        /// should not be scaled) and drawn with it, their projection depth depth (m; through a swab: soaked through).
        /// </summary>
        public void RegisterSurface(int surface, Transform frame, float depth)
        {
            if (frame != null) _frames[surface] = (frame, depth);
        }

        /// <summary>The frame of a moving surface (false for a static one: its stains are in world space).</summary>
        public bool FrameOf(int surface, out Transform frame, out float depth)
        {
            if (_frames.TryGetValue(surface, out var f) && f.frame != null) { frame = f.frame; depth = f.depth; return true; }
            frame = null; depth = 0f;
            return false;
        }

        /// <summary>Blood that lands at a world point on a surface (in the surface's frame when it moves).</summary>
        public void LandAt(Vector3 worldPoint, Vector3 worldNormal, int surface, BloodStainField.Kind kind, float amount)
        {
            if (FrameOf(surface, out Transform t, out _))
            {
                worldPoint = t.InverseTransformPoint(worldPoint);
                worldNormal = t.InverseTransformDirection(worldNormal);
            }
            Field.Land(CoreConvert.ToVec3(worldPoint), CoreConvert.ToVec3(worldNormal), surface, kind, amount);
        }

        /// <summary>The cloth (drape) straight above or below a point within reach (m): where an instrument can be laid down.</summary>
        public bool ClothBelow(Vector3 point, float reach, out Vector3 hit, out Vector3 normal)
        {
            if (!_clothBuilt) BuildCloth();
            Vector3 g = Physics.gravity.sqrMagnitude > 1e-8f ? Physics.gravity.normalized : Vector3.down;
            return ClothUnder(point, g, out hit, out normal, out _, reach);
        }

        /// <summary>For the log.</summary>
        public string Summary() =>
            Field.Count + " stains (" + Field.Landed.ToString("0.0") + " units), drops fell " + Fell + ", onto bleeding tissue " + OnTissue + ", soaked " + Soaked + ", lost " + Lost + " (" + LostAmount.ToString("0.0") + " units), held in the wound " + Held + " (" + HeldAmount.ToString("0.0") + " units)";

        // ------------------------------------------------------------------ cloth: static meshes, rays along gravity

        /// <summary>A static cloth mesh in world space, its triangles in cells of the plane across gravity.</summary>
        private sealed class ClothMesh
        {
            public int Id;
            public Vector3[] V;
            public int[] T;
            public Vector3 U, W; // axes of the plane across gravity
            public float Cell;
            public readonly Dictionary<long, List<int>> Cells = new Dictionary<long, List<int>>();
        }

        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        private void BuildCloth()
        {
            _clothBuilt = true;
            _cloth.Clear();
            Vector3 g = Physics.gravity.sqrMagnitude > 1e-8f ? Physics.gravity.normalized : Vector3.down;
            Vector3 u = Vector3.Cross(g, Mathf.Abs(g.x) < 0.9f ? Vector3.right : Vector3.forward).normalized;
            Vector3 w = Vector3.Cross(g, u).normalized;
            foreach (ClothSurface f in Cloth)
            {
                Mesh m = f.Mesh;
                if (m == null || f.Transform == null) continue;
                if (!m.isReadable) { Debug.LogWarning("[Surgeo] blood stains: cloth mesh " + m.name + " is not readable; left out."); continue; }
                var c = new ClothMesh { Id = f.Transform.GetInstanceID(), U = u, W = w, Cell = 0.02f };
                Vector3[] v = m.vertices;
                Matrix4x4 l2w = f.Transform.localToWorldMatrix;
                c.V = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) c.V[i] = l2w.MultiplyPoint3x4(v[i]);
                c.T = m.triangles;
                for (int t = 0; t + 2 < c.T.Length; t += 3)
                {
                    Vector3 a = c.V[c.T[t]], b = c.V[c.T[t + 1]], d = c.V[c.T[t + 2]];
                    float u0 = Mathf.Min(Vector3.Dot(a, u), Mathf.Min(Vector3.Dot(b, u), Vector3.Dot(d, u))), u1 = Mathf.Max(Vector3.Dot(a, u), Mathf.Max(Vector3.Dot(b, u), Vector3.Dot(d, u)));
                    float w0 = Mathf.Min(Vector3.Dot(a, w), Mathf.Min(Vector3.Dot(b, w), Vector3.Dot(d, w))), w1 = Mathf.Max(Vector3.Dot(a, w), Mathf.Max(Vector3.Dot(b, w), Vector3.Dot(d, w)));
                    for (int i = Mathf.FloorToInt(u0 / c.Cell); i <= Mathf.FloorToInt(u1 / c.Cell); i++)
                        for (int j = Mathf.FloorToInt(w0 / c.Cell); j <= Mathf.FloorToInt(w1 / c.Cell); j++)
                        {
                            long k = Key(i, j);
                            if (!c.Cells.TryGetValue(k, out List<int> list)) { list = new List<int>(4); c.Cells[k] = list; }
                            list.Add(t);
                        }
                }
                _cloth.Add(c);
            }
            if (Cloth.Count > 0) Debug.Log("[Surgeo] blood stains: " + _cloth.Count + " cloth meshes, " + LandOn.value + " landing layer mask.");
        }

        /// <summary>The cloth nearest to q along the line through q along gravity, within reach (default LookDown) above or below.</summary>
        private bool ClothUnder(Vector3 q, Vector3 g, out Vector3 hit, out Vector3 normal, out int id, float reach = -1f)
        {
            hit = normal = Vector3.zero;
            id = 0;
            if (reach < 0f) reach = LookDown;
            float best = float.MaxValue;
            foreach (ClothMesh c in _cloth)
            {
                long k = Key(Mathf.FloorToInt(Vector3.Dot(q, c.U) / c.Cell), Mathf.FloorToInt(Vector3.Dot(q, c.W) / c.Cell));
                if (!c.Cells.TryGetValue(k, out List<int> list)) continue;
                foreach (int t in list)
                {
                    Vector3 a = c.V[c.T[t]], b = c.V[c.T[t + 1]], d = c.V[c.T[t + 2]];
                    if (!LineTriangle(q, g, a, b, d, out float s)) continue;
                    if (Mathf.Abs(s) > reach || Mathf.Abs(s) >= best) continue;
                    best = Mathf.Abs(s);
                    hit = q + g * s;
                    normal = Vector3.Cross(b - a, d - a); normal /= Mathf.Max(1e-30f, normal.magnitude);
                    if (Vector3.Dot(normal, g) > 0f) normal = -normal; // facing up, against gravity
                    id = c.Id;
                }
            }
            return best < float.MaxValue;
        }

        /// <summary>Where the line o + dir s meets triangle (a, b, c) (Moller-Trumbore, both sides).</summary>
        private static bool LineTriangle(Vector3 o, Vector3 dir, Vector3 a, Vector3 b, Vector3 c, out float s)
        {
            s = 0f;
            Vector3 e1 = b - a, e2 = c - a, p = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, p);
            if (Mathf.Abs(det) < 1e-12f) return false;
            float inv = 1f / det;
            Vector3 t = o - a;
            float u = Vector3.Dot(t, p) * inv;
            if (u < 0f || u > 1f) return false;
            Vector3 q = Vector3.Cross(t, e1);
            float v = Vector3.Dot(dir, q) * inv;
            if (v < 0f || u + v > 1f) return false;
            s = Vector3.Dot(e2, q) * inv;
            return true;
        }
    }
}
