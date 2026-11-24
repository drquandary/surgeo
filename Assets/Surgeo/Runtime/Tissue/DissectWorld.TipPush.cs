using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Instruments push every tissue (-surgeo-lap-tip-colliders 2; 1 is the old tip capsules that spare the tissues operated on).
    // Mode 2, on top of 1 (DEEP1 finding 5):
    //  - a tip capsule has He.w = 2 and the shaft collider of an instrument (not the scope's, not the tool at work) He.w = 3: both push
    //    every group, not only group 2 and up (NodeShapes keeps skipping group 1 only for the line of sight's room, He.w = 1);
    //  - the tip capsules also push pinned particles (which ignored every shape; the shafts do not, where they pass the port in the wall):
    //    a pinned particle keeps the offset a tool pushed it by, eased back to its place by -surgeo-lap-tip-pin-relax (default 0.8)
    //    a substep (Predict);
    //  - shapes are swept across the substeps of a step: each shape's pose is the lerp of its pose last step and now by the
    //    substep's share (_SubT), so a fast tip does not step through a particle.
    // A particle held in jaws is skipped as before (NodeShapes). The tool at work has no tip capsule: LapInstrument.Holding is true
    // while it holds tissue of the world (LapSurgeonBase.Update), LapInstrument.Engaged from the approach of a grasp, clip, tie or cut
    // until the jaws have reopened and it has withdrawn (PlanActWorld), so it does not push the tissue it works on.
    // Deviation: the paper has no instruments, this is our own design.
    public sealed partial class DissectWorld
    {
        public static int TipPushMode => TipMode;
        static readonly int TipMode = SurgeoCommandLine.RawValue("-surgeo-lap-tip-colliders") == "2" ? 2 : (SurgeoCommandLine.RawValue("-surgeo-lap-tip-colliders") == "1" ? 1 : 0);
        static readonly float TipPinRelax = Mathf.Clamp(Arg("-surgeo-lap-tip-pin-relax", 0.8f), 0.05f, 0.99f);

        // -surgeo-world-gas-gap MM (0 off): the organs kept this far from the lining above them (DissectWorld.compute NodeShapes); -surgeo-world-gas-step UM a substep (default 100)
        static readonly float GasGap = Arg("-surgeo-world-gas-gap", 0f) * 1e-3f, GasStep = Arg("-surgeo-world-gas-step", 100f) * 1e-6f, GasFloor = Arg("-surgeo-world-gas-floor", 3f) * 1e-3f;
        ComputeBuffer _gGasBase, _gGasOrg, _gGasDummy;

        /// <summary>The gas gap's buffers: which organs may be pushed (no pinned particle, not the lining, not a tissue worked on) and each particle's first-seen clearance; dummies when it is off (the kernel is skipped for an unset buffer).</summary>
        void GasBind(CommandBuffer cmd, ComputeShader cs)
        {
            if (GasGap <= 0f || _nodes <= 0)
            {
                if (_gGasDummy == null) _gGasDummy = new ComputeBuffer(1, 4);
                cmd.SetComputeBufferParam(cs, _kShapes, "_GasOrg", _gGasDummy); cmd.SetComputeBufferParam(cs, _kShapes, "_GasBase", _gGasDummy);
                return;
            }
            if (_gGasBase == null || _gGasBase.count != _nodes)
            {
                _gGasBase?.Release(); _gGasBase = new ComputeBuffer(_nodes, 4);
                var fill = new float[_nodes]; for (int i = 0; i < fill.Length; i++) fill[i] = 1e9f;
                cmd.SetBufferData(_gGasBase, fill);
                var pinned = new bool[4096];
                for (int a = 0; a < _nodes; a++) if ((_info[a] & PinBit) != 0) pinned[(_info[a] >> 16) & 0xFFF] = true;
                var ok = new uint[4096]; int free = 0, held = 0;
                for (int o = 0; o < _organs.Count && o < 4096; o++)
                {
                    Organ og = _organs[o];
                    bool eligible = !pinned[o] && !og.Lining && !og.IsTissue && og.Group != 1;
                    ok[o] = eligible ? 1u : 0u; if (eligible) free++; else held++;
                }
                _gGasOrg?.Release(); _gGasOrg = new ComputeBuffer(4096, 4); cmd.SetBufferData(_gGasOrg, ok);
                Debug.Log("[Surgeo] gas gap: " + (GasGap * 1e3f).ToString("0") + " mm: " + free + " free organs may be pushed from the lining above them, " + held + " left (pinned or anchored, the lining, the tissue worked on); a particle lying within " + (GasFloor * 1e3f).ToString("0") + " mm of the wall before the gas moves only once the wall has lifted away from it.");
            }
            cmd.SetComputeBufferParam(cs, _kShapes, "_GasOrg", _gGasOrg); cmd.SetComputeBufferParam(cs, _kShapes, "_GasBase", _gGasBase);
        }

        int[] _shapeKeys = new int[64];
        Dictionary<int, (float4 a, float4 b)> _shapePose = new Dictionary<int, (float4 a, float4 b)>(), _shapePoseNext = new Dictionary<int, (float4 a, float4 b)>();
        float4[] _shapesPrevA = new float4[128];
        ComputeBuffer _gShapesPrev;

        void ShapeKey(int n, int key)
        {
            if (n >= _shapeKeys.Length) Array.Resize(ref _shapeKeys, Mathf.Max(n + 1, _shapeKeys.Length * 2));
            _shapeKeys[n] = key;
        }

        /// <summary>Each shape's pose last step (by its key), or its pose now when it is new: two float4 a shape (A, B).</summary>
        void ShapePrevPrepare(int count)
        {
            if (TipMode < 2) return;
            if (_shapesPrevA.Length < 2 * count) _shapesPrevA = new float4[Mathf.Max(2 * count, _shapesPrevA.Length * 2)];
            _shapePoseNext.Clear();
            for (int i = 0; i < count; i++)
            {
                float4 a = _shapes[i].A, b = _shapes[i].B;
                int key = i < _shapeKeys.Length ? _shapeKeys[i] : 0;
                if (key != 0 && _shapePose.TryGetValue(key, out var p) && p.a.w == a.w) { _shapesPrevA[2 * i] = p.a; _shapesPrevA[2 * i + 1] = p.b; }
                else { _shapesPrevA[2 * i] = a; _shapesPrevA[2 * i + 1] = b; }
                if (key != 0) _shapePoseNext[key] = (a, b);
            }
            var t = _shapePose; _shapePose = _shapePoseNext; _shapePoseNext = t;
            int want = Mathf.Max(2 * _shapes.Length, 2);
            if (_gShapesPrev == null || _gShapesPrev.count < want) { _gShapesPrev?.Release(); _gShapesPrev = new ComputeBuffer(want, 16); }
        }

        void ShapePrevUpload(CommandBuffer cmd, ComputeShader cs, int count)
        {
            cmd.SetComputeIntParam(cs, "_SweepOn", TipMode >= 2 ? 1 : 0);
            cmd.SetComputeIntParam(cs, "_TipPinned", TipMode >= 2 ? 1 : 0);
            cmd.SetComputeFloatParam(cs, "_PinRelax", TipPinRelax);
            cmd.SetComputeFloatParam(cs, "_GasGap", GasGap); cmd.SetComputeFloatParam(cs, "_GasStep", GasStep); cmd.SetComputeFloatParam(cs, "_GasFloor", GasFloor);
            if (TipMode >= 2 && count > 0 && _gShapesPrev != null) cmd.SetBufferData(_gShapesPrev, _shapesPrevA, 0, 0, 2 * count);
        }

        void ShapePrevBind(CommandBuffer cmd, ComputeShader cs)
        {
            if (_gShapesPrev == null) _gShapesPrev = new ComputeBuffer(2, 16);
            cmd.SetComputeBufferParam(cs, _kShapes, "_ShapesPrev", _gShapesPrev);
            GasBind(cmd, cs);
        }
    }
}
