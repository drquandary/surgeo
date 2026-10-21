using System;
using System.Collections;
using System.Collections.Generic;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The fuzz driver (player flag -surgeo-fuzz SEED, with -surgeo-demo-surgery): for any lap case, once the case's own
    /// steps begin (-surgeo-fuzz-from-step, default 5) and at least two instruments are in their ports, the procedure
    /// stops and every instrument in a port is driven on seeded random paths for -surgeo-fuzz-seconds (default 120) of
    /// game time: to a random point of a soft body or anywhere in reach (through organs too: the anatomy must give way),
    /// at 20 to 150 mm/s; graspers now and then take hold of the tissue at their tip and pull it 3 to 5 cm before letting
    /// go; the table tilt and the case's organ moves are swung to random weights. The step is 90 ("fuzz seed N"), so the
    /// clip audit (-surgeo-clip-audit) counts it apart. Nothing here knows the procedure: a new case gets tested for
    /// clipping before its script is written. The same seed gives the same choices (the outcome still varies with frame
    /// timing unless -surgeo-lap-fixed-frame-time is given).
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        public const int FuzzStep = 90;
        static readonly int FuzzSeed = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-fuzz"), out int s) ? s : int.MinValue;
        static readonly float FuzzSeconds = float.TryParse(SurgeoCommandLine.RawValue("-surgeo-fuzz-seconds"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : 120f;
        static readonly int FuzzFrom = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-fuzz-from-step"), out int k) ? k : 5;
        public static bool Fuzzing => FuzzSeed != int.MinValue;

        /// <summary>The clip audit's view of the run: the step, and the bodies taken out through a port.</summary>
        void HookAudit()
        {
            ClipAudit.Phase = () => (PhaseIndex, Phase, ScriptedRunActive, ScriptedRunFinished);
            ClipAudit.Exempt = b => Leaving.Contains(b);
        }

        /// <summary>The case's run, or once it reaches the fuzz's step with two instruments in, the fuzz instead.</summary>
        IEnumerator RunOrFuzz()
        {
            if (!Fuzzing) { yield return Run(); yield break; }
            IEnumerator run = Run();
            while (true)
            {
                if (PhaseIndex >= FuzzFrom && InstrumentsIn().Count >= 2) break;
                if (!run.MoveNext()) { Debug.LogWarning("[Surgeo] Fuzz: the case ended before two instruments were in their ports at step " + FuzzFrom + " or later; no fuzz."); yield break; }
                yield return run.Current;
            }
            yield return Fuzz();
        }

        List<(LapInstrument inst, Trocar port)> InstrumentsIn()
        {
            var list = new List<(LapInstrument, Trocar)>();
            foreach (LapInstrument i in Tools)
            {
                if (i == null || i.Tip == null || !i.gameObject.activeInHierarchy || i.Port == null) continue;
                if (i.Tool == LapTool.Scope || i.Tool == LapTool.VeressNeedle || i.Tool == LapTool.Scalpel) continue;
                if (!i.Port.gameObject.activeInHierarchy || i.Port.Insertion < 0.999f) continue;
                list.Add((i, i.Port));
            }
            return list;
        }

        sealed class FuzzHand
        {
            public LapInstrument Inst;
            public Trocar Port;
            public Vector3 Target;
            public float Speed;
            public int Owner;
            public int Mode; // 0 moving, 1 pulling held tissue, 2 holding still
            public float Until;
            public bool Holds;
        }

        IEnumerator Fuzz()
        {
            var rng = new System.Random(FuzzSeed);
            float R(float a, float b) => a + (float)rng.NextDouble() * (b - a);
            PhaseIndex = FuzzStep;
            Phase = "fuzz seed " + FuzzSeed;
            var hands = new List<FuzzHand>();
            int owner = 9100;
            foreach (var (inst, port) in InstrumentsIn()) hands.Add(new FuzzHand { Inst = inst, Port = port, Target = inst.Tip.position, Owner = owner++ });
            var bodies = new List<SoftBodyObject>();
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                if (b != null && b.State != null && b.isActiveAndEnabled && !Leaving.Contains(b)) bodies.Add(b);
            var blends = new List<MeshBlend>();
            if (Director != null)
            {
                if (Director.TableTilt != null) blends.Add(Director.TableTilt);
                foreach (MeshBlend m in Director.Moves) if (m != null) blends.Add(m);
            }
            Debug.Log("[Surgeo] Fuzz: seed " + FuzzSeed + ", " + FuzzSeconds.ToString("0") + " s, from step " + FuzzFrom + ": " + hands.Count + " instruments (" + string.Join(", ", hands.ConvertAll(h => h.Inst.name + " in " + h.Port.Label)) + "), " + bodies.Count + " soft bodies, " + blends.Count + " blends.");
            MeshBlend swinging = null; float blendFrom = 0f, blendTo = 0f, blendStart = 0f, blendTime = 1f, nextBlend = Time.time + R(2f, 6f);
            float end = Time.time + FuzzSeconds, nextLog = Time.time + 10f;
            int targets = 0, grabs = 0, swings = 0;
            var near = new List<int>(64);
            while (Time.time < end)
            {
                while (Paused) yield return _wait;
                float dt = Time.fixedDeltaTime;
                foreach (FuzzHand h in hands)
                {
                    if (h.Inst == null || h.Port == null) continue;
                    if (h.Mode == 2)
                    {
                        if (Time.time < h.Until) continue;
                        if (h.Holds) { LetGo(h.Owner); h.Holds = false; }
                        h.Inst.Jaw = 0f;
                        h.Mode = 0;
                        h.Target = h.Inst.Tip.position;
                    }
                    Vector3 tip = h.Inst.Tip.position;
                    if ((tip - h.Target).sqrMagnitude < 1e-6f)
                    {
                        if (h.Mode == 1) { h.Mode = 2; h.Until = Time.time + R(0.5f, 2f); continue; }
                        // At the target: a grasper may take what is at its tip and pull it.
                        if (h.Inst.JawA != null && h.Inst.Tool == LapTool.Grasper && rng.NextDouble() < 0.4)
                        {
                            SoftBodyObject held = null;
                            foreach (SoftBodyObject b in bodies) { near.Clear(); if (b != null && b.State != null && b.FindParticlesNear(tip, 0.006f, near) > 0) { held = b; break; } }
                            if (held != null)
                            {
                                h.Inst.Jaw = 0.15f;
                                h.Holds = Grab(held, tip, 0.004f, h.Owner, h.Inst.Tip) > 0;
                                if (h.Holds)
                                {
                                    grabs++;
                                    h.Mode = 1;
                                    h.Speed = R(0.02f, 0.05f);
                                    h.Target = tip + RandomDirection(rng) * R(0.03f, 0.05f);
                                    continue;
                                }
                            }
                        }
                        h.Target = FuzzTarget(rng, h, bodies);
                        h.Speed = R(0.02f, 0.15f);
                        h.Inst.Jaw = h.Inst.JawA != null && rng.NextDouble() < 0.3 ? 1f : 0f;
                        targets++;
                    }
                    Through(h.Inst, h.Port, Vector3.MoveTowards(tip, h.Target, h.Speed * dt), 0f);
                }
                // The blends: one at a time swung to a random weight over 1 to 3 s.
                if (swinging != null)
                {
                    float s = Mathf.Clamp01((Time.time - blendStart) / blendTime);
                    swinging.SetWeight(Mathf.Lerp(blendFrom, blendTo, Smooth(s)));
                    if (s >= 1f) { swinging = null; nextBlend = Time.time + R(3f, 10f); }
                }
                else if (blends.Count > 0 && Time.time >= nextBlend)
                {
                    swinging = blends[rng.Next(blends.Count)];
                    blendFrom = swinging.Weight; blendTo = rng.NextDouble() < 0.5 ? 0f : 1f; if (Mathf.Abs(blendTo - blendFrom) < 0.1f) blendTo = 1f - blendTo;
                    blendStart = Time.time; blendTime = R(1f, 3f); swings++;
                }
                if (Time.time >= nextLog)
                {
                    nextLog = Time.time + 10f;
                    Debug.Log("[Surgeo] Fuzz: " + (end - Time.time).ToString("0") + " s left, targets " + targets + ", grasps " + grabs + ", blend swings " + swings + ".");
                }
                yield return _wait;
            }
            foreach (FuzzHand h in hands) if (h.Holds) LetGo(h.Owner);
            Done("fuzz seed " + FuzzSeed + " finished: targets " + targets + ", grasps " + grabs + ", blend swings " + swings);
        }

        static Vector3 RandomDirection(System.Random rng)
        {
            while (true)
            {
                var v = new Vector3((float)rng.NextDouble() * 2f - 1f, (float)rng.NextDouble() * 2f - 1f, (float)rng.NextDouble() * 2f - 1f);
                float m = v.sqrMagnitude;
                if (m > 1e-4f && m <= 1f) return v / Mathf.Sqrt(m);
            }
        }

        /// <summary>Half the time a random particle of a random soft body, else a random point in reach round the soft bodies; in reach of the port either way.</summary>
        Vector3 FuzzTarget(System.Random rng, FuzzHand h, List<SoftBodyObject> bodies)
        {
            Vector3 pivot = h.Port.transform.position;
            Vector3 aim;
            SoftBodyObject b = bodies.Count > 0 ? bodies[rng.Next(bodies.Count)] : null;
            if (b != null && b.State != null && b.State.ParticleCount > 0)
            {
                Vector3 p = b.GetParticleWorldPosition(rng.Next(b.State.ParticleCount));
                aim = rng.NextDouble() < 0.5 ? p : p + RandomDirection(rng) * (0.01f + 0.04f * (float)rng.NextDouble());
            }
            else aim = pivot + h.Port.transform.forward * 0.12f;
            Vector3 dir = aim - pivot;
            float depth = Mathf.Clamp(dir.magnitude, h.Port.Inside + 0.02f, 0.24f);
            return pivot + dir.normalized * depth;
        }
    }
}
