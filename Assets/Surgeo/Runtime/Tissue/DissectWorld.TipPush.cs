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
    //  - a tool shape (a tip capsule, or the collider of anything under a LapInstrument) has He.w = 2: it pushes every group,
    //    not only group 2 and up (NodeShapes keeps skipping group 1 only for the line of sight's room, He.w = 1);
    //  - it also pushes pinned particles (which ignored every shape): a pinned particle keeps the offset a tool pushed it by,
    //    eased back to its place by -surgeo-lap-tip-pin-relax (default 0.8) a substep (Predict);
    //  - shapes are swept across the substeps of a step: each shape's pose is the lerp of its pose last step and now by the
    //    substep's share (_SubT), so a fast tip does not step through a particle.
    // A particle held in jaws is skipped as before (NodeShapes), and TipCapsule is false while the instrument holds or is
    // active (clipping, burning), so a grasped or clipped particle is not pushed by its own tool.
    // Deviation: the paper has no instruments, this is our own design.
    public sealed partial class DissectWorld
    {
        static readonly int TipMode = SurgeoCommandLine.RawValue("-surgeo-lap-tip-colliders") == "2" ? 2 : (SurgeoCommandLine.RawValue("-surgeo-lap-tip-colliders") == "1" ? 1 : 0);
        static readonly float TipPinRelax = Mathf.Clamp(Arg("-surgeo-lap-tip-pin-relax", 0.8f), 0.05f, 0.99f);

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
            if (TipMode >= 2 && count > 0 && _gShapesPrev != null) cmd.SetBufferData(_gShapesPrev, _shapesPrevA, 0, 0, 2 * count);
        }

        void ShapePrevBind(CommandBuffer cmd, ComputeShader cs)
        {
            if (_gShapesPrev == null) _gShapesPrev = new ComputeBuffer(2, 16);
            cmd.SetComputeBufferParam(cs, _kShapes, "_ShapesPrev", _gShapesPrev);
        }
    }
}
