using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    // -surgeo-static-solid 1: the world's particles do not enter the static level-set organs (StaticSolid.cs; NodeShapes in DissectWorld.compute).
    // Paper: the environment constraint is an SDF projection, xpbd_3d_compact_collision_ugrid_cs.glsl:114, :157, :210, :269-280 (SceneCollision). DEVIATION D-F
    // (the paper's scene SDF is an analytic box): see StaticSolid.cs.
    public sealed partial class DissectWorld
    {
        static readonly bool s_Solid = SurgeoCommandLine.RawValue("-surgeo-static-solid") == "1";
        ComputeBuffer _gSolid, _gSolidBase, _gSolidDummy;
        float[] _solidFill;
        int _solidVer = -1;
        long _solidHits; int _solidSteps;

        /// <summary>Binds the combined field to NodeShapes (dummy buffers and off when the switch is off or there is no field yet); uploads what changed.</summary>
        void SolidBind(CommandBuffer cmd, ComputeShader cs)
        {
            if (_gSolidDummy == null) _gSolidDummy = new ComputeBuffer(1, 4);
            bool on = s_Solid && StaticSolid.Active && _nodes > 0;
            if (!on)
            {
                cmd.SetComputeBufferParam(cs, _kShapes, "_Solid", _gSolidDummy); cmd.SetComputeBufferParam(cs, _kShapes, "_SolidBase", _gSolidDummy);
                cmd.SetComputeIntParams(cs, "_SolidDims", 0, 0, 0, 0);
                return;
            }
            long cells = (long)StaticSolid.Dims.x * StaticSolid.Dims.y * StaticSolid.Dims.z;
            if (_gSolid == null || _gSolid.count != StaticSolid.Packed.Length)
            {
                _gSolid?.Release(); _gSolid = new ComputeBuffer(StaticSolid.Packed.Length, 4);
                cmd.SetBufferData(_gSolid, StaticSolid.Packed);
                StaticSolid.TakeDirty(out _, out _);
                _solidVer = StaticSolid.Version;
                Debug.Log("[Surgeo] static-solid: field uploaded, " + ((long)StaticSolid.Packed.Length * 4 >> 20) + " MB.");
            }
            if (_gSolidBase == null || _gSolidBase.count != _nodes)
            {
                _gSolidBase?.Release(); _gSolidBase = new ComputeBuffer(_nodes, 4);
                _solidFill = new float[_nodes]; for (int i = 0; i < _solidFill.Length; i++) _solidFill[i] = 1e9f;
                cmd.SetBufferData(_gSolidBase, _solidFill);
            }
            if (_solidVer != StaticSolid.Version)
            {
                // an organ was added (on-demand): the changed cells go up, and each particle takes the clearance it has now again (an organ it overlaps at rest does not throw it out)
                if (StaticSolid.TakeDirty(out int first, out int count)) cmd.SetBufferData(_gSolid, StaticSolid.Packed, first, first, count);
                cmd.SetBufferData(_gSolidBase, _solidFill);
                _solidVer = StaticSolid.Version;
            }
            cmd.SetComputeBufferParam(cs, _kShapes, "_Solid", _gSolid); cmd.SetComputeBufferParam(cs, _kShapes, "_SolidBase", _gSolidBase);
            cmd.SetComputeVectorParam(cs, "_SolidOrigin", new Vector4(StaticSolid.Origin.x, StaticSolid.Origin.y, StaticSolid.Origin.z, StaticSolid.Cell));
            cmd.SetComputeIntParams(cs, "_SolidDims", StaticSolid.Dims.x, StaticSolid.Dims.y, StaticSolid.Dims.z, 1);
            cmd.SetComputeFloatParam(cs, "_SolidClamp", StaticSolid.ClampM);
        }

        /// <summary>The particles projected in the last substep of a step (Stats[11]); logged every 30 steps.</summary>
        void SolidCount(uint n)
        {
            if (!s_Solid || !StaticSolid.Active) return;
            _solidHits += n;
            if (++_solidSteps % 30 == 0)
            {
                Debug.Log("[Surgeo] static-solid: particles projected out of static organs in the last substep of a step, mean over the last 30 steps: " + (_solidHits / 30f).ToString("0.0") + ".");
                _solidHits = 0;
            }
        }

        void SolidRelease()
        {
            _gSolid?.Release(); _gSolid = null; _gSolidBase?.Release(); _gSolidBase = null; _gSolidDummy?.Release(); _gSolidDummy = null;
            _solidVer = -1; _solidFill = null;
        }
    }
}
