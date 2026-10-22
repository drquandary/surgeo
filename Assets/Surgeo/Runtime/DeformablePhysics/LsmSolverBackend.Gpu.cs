using System;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The lattice shape matching step on the GPU (-surgeo-lsm-gpu): the same passes as the Burst jobs, as compute
    /// kernels (Resources/Surgeo/LsmSolver.compute), recorded into one command buffer a step on the graphics queue. Begin
    /// uploads what changed on the CPU (the layers' moves, kinematic particles, holds, instrument shapes, the static
    /// fields when built again), records the substeps and asks for the state particles' positions and velocities back
    /// (AsyncGPUReadback). Finish writes the state from the newest read back that is in and does not wait (the state is
    /// then one or two steps behind the lattice; the layers' moves still reach the lattice, each once, see Begin), or
    /// with -surgeo-lsm-gpu-wait waits for this step's read back: with the render thread a frame behind the main thread
    /// that wait is for the whole last frame's drawing (g1: 3 to 80 ms a step, never in before Finish). -surgeo-lsm-gpu-sync
    /// waits in Begin. -surgeo-lsm-gpu-repeat K records the step's passes K times (a bench of the kernels' cost from the
    /// GPU frame time; the state is not what one step would give). The lattice is built on the CPU (Build), uploaded once.
    /// There is no GPU timer in a release player: the benches read the GPU frame time (FrameTimingManager) instead.
    /// </summary>
    public sealed partial class LsmSolverBackend
    {
        public static readonly bool Gpu = SurgeoCommandLine.Has("-surgeo-lsm-gpu");
        public static readonly bool GpuSync = SurgeoCommandLine.Has("-surgeo-lsm-gpu-sync");
        public static readonly bool GpuWait = GpuSync || SurgeoCommandLine.Has("-surgeo-lsm-gpu-wait");
        /// <summary>Waits for the last step's read back (not this one's): the state one step behind, never two (-surgeo-lsm-gpu-lag1).</summary>
        public static readonly bool GpuLag1 = SurgeoCommandLine.Has("-surgeo-lsm-gpu-lag1");
        /// <summary>Adds the layers' moves made since a read back was asked for to it (-surgeo-lsm-gpu-replay; g8: worse, frame 54 ms, strain p99 181 %).</summary>
        public static readonly bool GpuReplay = SurgeoCommandLine.Has("-surgeo-lsm-gpu-replay");
        public static readonly int GpuRepeat = Math.Max(1, ReadInt("-surgeo-lsm-gpu-repeat", 1));
        /// <summary>The written state particles also take the instrument shapes and static fields this many times after the step (-surgeo-lsm-gpu-project N; the lattice is not moved).</summary>
        public static readonly int GpuProject = Math.Max(0, ReadInt("-surgeo-lsm-gpu-project", 0));
        /// <summary>A state particle in a full point hold at most this compliant is written at the hold's target (-surgeo-lsm-gpu-hold-out C; 0 off).</summary>
        public static readonly float GpuHoldOut = Math.Max(0f, ReadFloat("-surgeo-lsm-gpu-hold-out", 0f));

        /// <summary>The step ran on the GPU.</summary>
        public bool UsesGpu => _gpuReady;
        /// <summary>Main thread ms in Begin and waiting for the read back in Finish; GPU ms of the step's kernels (-1: not timed); a read back was in when Finish asked; how many steps old the state is after Finish.</summary>
        public double LastBeginMs { get; private set; }
        public double LastWaitMs { get; private set; }
        public double LastGpuMs { get; private set; } = -1;
        public bool LastReady { get; private set; }
        public int LastLag { get; private set; }

        struct GpuShape { public float4 A, B, C, Axis, He, Rot; }
        struct GpuAtt { public float4 Tc, Nw; public int Mode, Pad0, Pad1, Pad2; }

        ComputeShader _cs;
        int _kPredict, _kCompPartial, _kCompFinal, _kRegion, _kGoal, _kEmbed, _kGather, _kVelocity, _kOutput;
        ComputeBuffer _gX, _gPrev, _gV, _gRest, _gMass, _gNodeReg, _gNodeRegW, _gRegNodes, _gRegRestMean, _gRegMass, _gRegInvAqq, _gRegXMean, _gRegF, _gRegQ,
            _gComp, _gCompPart, _gEmbN, _gEmbW, _gEmbInvW2, _gKind, _gKin, _gDp, _gNodePtStart, _gNodePtItems, _gAtt, _gAttStart, _gAttItems, _gShapes,
            _gDistA, _gDistB, _gBaseA, _gBaseB, _gOut;
        CommandBuffer _cmd;
        // Read backs asked for and not yet used, oldest first.
        readonly AsyncGPUReadbackRequest[] _reqs = new AsyncGPUReadbackRequest[4];
        // The layers' moves fed after each read back was asked for: added to it when it is used, so the state keeps them
        // (without, a push out of the lining after the step was undone for the one or two steps the read back is behind).
        float3[][] _after = new float3[4][];
        int _reqCount;
        bool _reqLive => _reqCount > 0;
        bool _gpuReady, _gpuWarned;
        NativeArray<int> _kindI;
        NativeArray<GpuShape> _gShapeData;
        NativeArray<GpuAtt> _gAttData;
        StaticDistanceField _distFieldA, _distFieldB;
        int _distVerA = int.MinValue, _distVerB = int.MinValue;

        static ComputeBuffer Make<T>(NativeArray<T> data, int stride) where T : struct
        {
            var b = new ComputeBuffer(Math.Max(1, data.Length), stride);
            if (data.Length > 0) b.SetData(data);
            return b;
        }

        static void Ensure(ref ComputeBuffer b, int count, int stride)
        {
            if (b != null && b.count >= Math.Max(1, count)) return;
            b?.Release();
            b = new ComputeBuffer(Math.Max(16, count + count / 4), stride);
        }

        /// <summary>Uploads the lattice just built (end of Build).</summary>
        void GpuBuild()
        {
            ReleaseGpu();
            if (!Gpu || _nodes == 0) return;
            if (!SystemInfo.supportsComputeShaders) { Warn("no compute shaders on this device"); return; }
            _cs = Resources.Load<ComputeShader>("Surgeo/LsmSolver");
            if (_cs == null) { Warn("Resources/Surgeo/LsmSolver.compute not found"); return; }
            _kPredict = _cs.FindKernel("Predict"); _kCompPartial = _cs.FindKernel("CompPartial"); _kCompFinal = _cs.FindKernel("CompFinal");
            _kRegion = _cs.FindKernel("Region"); _kGoal = _cs.FindKernel("Goal"); _kEmbed = _cs.FindKernel("Embed"); _kGather = _cs.FindKernel("Gather");
            _kVelocity = _cs.FindKernel("Velocity"); _kOutput = _cs.FindKernel("Output");
            int n = _points;
            _gX = Make(_x, 12); _gPrev = Make(_prev, 12); _gV = Make(_v, 12); _gRest = Make(_rest, 12); _gMass = Make(_mass, 4);
            _gNodeReg = Make(_nodeReg, 4); _gNodeRegW = Make(_nodeRegW, 4); _gRegNodes = Make(_regNodes, 4); _gRegRestMean = Make(_regRestMean, 12);
            _gRegMass = Make(_regMass, 4); _gRegInvAqq = Make(_regInvAqq, 36); _gRegXMean = Make(_regXMean, 12); _gRegF = Make(_regF, 36); _gRegQ = Make(_regQ, 16);
            _gEmbN = Make(_embN, 4); _gEmbW = Make(_embW, 4); _gEmbInvW2 = Make(_embInvW2, 4); _gNodePtStart = Make(_nodePtStart, 4); _gNodePtItems = Make(_nodePtItems, 4);
            _gComp = new ComputeBuffer(3, 16);
            _gComp.SetData(new[] { new float4(_comp[0], 0f), new float4(_comp[1], 0f), new float4(0f, 0f, 0f, 1f) });
            _gCompPart = new ComputeBuffer(Math.Max(1, (_nodes + 255) / 256) * 4, 16);
            _gKind = new ComputeBuffer(Math.Max(1, n), 4); _gKin = new ComputeBuffer(Math.Max(1, n), 12); _gDp = new ComputeBuffer(Math.Max(1, n), 12);
            _gDp.SetData(new float3[Math.Max(1, n)]);
            _gAttStart = new ComputeBuffer(n + 1, 4);
            _gOut = new ComputeBuffer(Math.Max(1, 2 * n), 12);
            Ensure(ref _gAtt, 16, 48); Ensure(ref _gAttItems, 16, 4); Ensure(ref _gShapes, 16, 96);
            Ensure(ref _gDistA, 1, 4); Ensure(ref _gDistB, 1, 4); Ensure(ref _gBaseA, n, 4); Ensure(ref _gBaseB, n, 4);
            _kindI = new NativeArray<int>(Math.Max(1, n), Allocator.Persistent);
            _cmd = new CommandBuffer { name = "LSM " + BodyName };
            _gpuReady = true;
            UnityEngine.Debug.Log("[Surgeo] LSM GPU: " + BodyName + ", " + _nodes + " nodes, " + _regions + " regions, " + n + " state particles on " + SystemInfo.graphicsDeviceName + " (" + SystemInfo.graphicsDeviceType + ")" +
                (GpuSync ? ", waiting in Begin" : GpuWait ? ", waiting at Finish" : ", the newest read back at Finish, no wait") + (GpuRepeat > 1 ? ", passes recorded " + GpuRepeat + " times a step (bench)" : "") + ".");
        }

        void Warn(string why)
        {
            if (_gpuWarned) return;
            _gpuWarned = true;
            UnityEngine.Debug.LogWarning("[Surgeo] LSM GPU: " + why + "; " + BodyName + " runs on the CPU jobs.");
        }

        void ReleaseGpu()
        {
            DropReadbacks();
            void R(ref ComputeBuffer b) { b?.Release(); b = null; }
            R(ref _gX); R(ref _gPrev); R(ref _gV); R(ref _gRest); R(ref _gMass); R(ref _gNodeReg); R(ref _gNodeRegW); R(ref _gRegNodes); R(ref _gRegRestMean);
            R(ref _gRegMass); R(ref _gRegInvAqq); R(ref _gRegXMean); R(ref _gRegF); R(ref _gRegQ); R(ref _gComp); R(ref _gCompPart); R(ref _gEmbN); R(ref _gEmbW);
            R(ref _gEmbInvW2); R(ref _gKind); R(ref _gKin); R(ref _gDp); R(ref _gNodePtStart); R(ref _gNodePtItems); R(ref _gAtt); R(ref _gAttStart); R(ref _gAttItems);
            R(ref _gShapes); R(ref _gDistA); R(ref _gDistB); R(ref _gBaseA); R(ref _gBaseB); R(ref _gOut);
            if (_kindI.IsCreated) _kindI.Dispose();
            if (_gShapeData.IsCreated) _gShapeData.Dispose();
            if (_gAttData.IsCreated) _gAttData.Dispose();
            _cmd?.Release(); _cmd = null;
            _distFieldA = _distFieldB = null; _distVerA = _distVerB = int.MinValue;
            _gpuReady = false;
        }

        /// <summary>Uploads a static field's distances when it is new or built again; false when it cannot be used.</summary>
        static void UploadField(StaticFieldBinding f, ref ComputeBuffer dist, ref StaticDistanceField last, ref int version)
        {
            StaticDistanceField field = f.Field;
            if (field == last && field.Version == version) return;
            Ensure(ref dist, field.Dist.Length, 4);
            dist.SetData(field.Dist);
            last = field; version = field.Version;
        }

        void DropReadbacks()
        {
            for (int i = 0; i < _reqCount; i++) _reqs[i].WaitForCompletion();
            _reqCount = 0;
        }

        void Bind(int k, string name, ComputeBuffer b) => _cmd.SetComputeBufferParam(_cs, k, name, b);

        void BeginGpu(SoftBodyState state, int n, bool fed, int na, int shapeCount, int substeps, float h, float dampFactor, float contactRadius, Vec3 g, bool fa, bool fb, SolverSettings settings)
        {
            CommandBuffer cmd = _cmd;
            cmd.Clear();

            for (int p = 0; p < n; p++) _kindI[p] = _ptKind[p];
            cmd.SetBufferData(_gKind, _kindI, 0, 0, n);
            cmd.SetBufferData(_gKin, _kin, 0, 0, n);
            if (fed) cmd.SetBufferData(_gDp, _dp, 0, 0, n);
            if (!_gAttData.IsCreated || _gAttData.Length < na) { if (_gAttData.IsCreated) _gAttData.Dispose(); _gAttData = new NativeArray<GpuAtt>(Math.Max(16, na + na / 4), Allocator.Persistent); }
            for (int i = 0; i < na; i++)
            {
                AttachmentConstraintData a = _att[i];
                _gAttData[i] = new GpuAtt { Tc = new float4(a.Target.x, a.Target.y, a.Target.z, a.Compliance), Nw = new float4(a.Normal.x, a.Normal.y, a.Normal.z, a.Weight), Mode = (int)a.Mode };
            }
            Ensure(ref _gAtt, na, 48); Ensure(ref _gAttItems, na, 4);
            if (na > 0) { cmd.SetBufferData(_gAtt, _gAttData, 0, 0, na); cmd.SetBufferData(_gAttItems, _attItems, 0, 0, na); }
            cmd.SetBufferData(_gAttStart, _attStart, 0, 0, n + 1);
            if (!_gShapeData.IsCreated || _gShapeData.Length < shapeCount) { if (_gShapeData.IsCreated) _gShapeData.Dispose(); _gShapeData = new NativeArray<GpuShape>(Math.Max(16, shapeCount + shapeCount / 4), Allocator.Persistent); }
            for (int i = 0; i < shapeCount; i++)
            {
                CollisionShape s = _shapes[i];
                _gShapeData[i] = new GpuShape
                {
                    A = new float4(s.Center.x, s.Center.y, s.Center.z, (float)(int)s.Type), B = new float4(s.P1.x, s.P1.y, s.P1.z, s.Radius), C = new float4(s.P2.x, s.P2.y, s.P2.z, 0f),
                    Axis = new float4(s.Axis.x, s.Axis.y, s.Axis.z, 0f), He = new float4(s.HalfExtents.x, s.HalfExtents.y, s.HalfExtents.z, 0f), Rot = new float4(s.Rotation.x, s.Rotation.y, s.Rotation.z, s.Rotation.w)
                };
            }
            Ensure(ref _gShapes, shapeCount, 96);
            if (shapeCount > 0) cmd.SetBufferData(_gShapes, _gShapeData, 0, 0, shapeCount);

            int baseA = 0, baseB = 0;
            if (fa) { UploadField(Field, ref _gDistA, ref _distFieldA, ref _distVerA); baseA = Math.Min(n, Math.Min(Field.Count, Field.Base.Length)); Ensure(ref _gBaseA, n, 4); if (baseA > 0) cmd.SetBufferData(_gBaseA, Field.Base, 0, 0, baseA); }
            if (fb) { UploadField(Field2, ref _gDistB, ref _distFieldB, ref _distVerB); baseB = Math.Min(n, Math.Min(Field2.Count, Field2.Base.Length)); Ensure(ref _gBaseB, n, 4); if (baseB > 0) cmd.SetBufferData(_gBaseB, Field2.Base, 0, 0, baseB); }

            // Parameters.
            ComputeShader cs = _cs;
            cmd.SetComputeIntParam(cs, "_Nodes", _nodes); cmd.SetComputeIntParam(cs, "_Regions", _regions); cmd.SetComputeIntParam(cs, "_Points", n);
            int gx = Math.Min(Math.Max(1, _regions), 32768), gy = (_regions + gx - 1) / gx;
            cmd.SetComputeIntParam(cs, "_GroupsX", gx);
            int compGroups = (_nodes + 255) / 256;
            cmd.SetComputeIntParam(cs, "_CompGroups", compGroups);
            cmd.SetComputeIntParam(cs, "_ShapeCount", shapeCount); cmd.SetComputeIntParam(cs, "_ProjectOut", GpuProject); cmd.SetComputeFloatParam(cs, "_HoldOut", GpuHoldOut);
            cmd.SetComputeFloatParam(cs, "_H", h); cmd.SetComputeFloatParam(cs, "_InvH", 1f / h); cmd.SetComputeFloatParam(cs, "_InvH2", 1f / (h * h));
            cmd.SetComputeFloatParam(cs, "_Beta", Beta); cmd.SetComputeFloatParam(cs, "_AC", AC); cmd.SetComputeFloatParam(cs, "_AE", AE);
            cmd.SetComputeFloatParam(cs, "_Damp", dampFactor); cmd.SetComputeFloatParam(cs, "_MaxV", settings.MaxVelocity); cmd.SetComputeFloatParam(cs, "_ContactRadius", contactRadius);
            cmd.SetComputeVectorParam(cs, "_GravityH", new Vector4(g.x * h, g.y * h, g.z * h, 0f));
            cmd.SetComputeVectorParam(cs, "_InvAqq0", new Vector4(_compInvAqq.c0.x, _compInvAqq.c0.y, _compInvAqq.c0.z, 0f));
            cmd.SetComputeVectorParam(cs, "_InvAqq1", new Vector4(_compInvAqq.c1.x, _compInvAqq.c1.y, _compInvAqq.c1.z, 0f));
            cmd.SetComputeVectorParam(cs, "_InvAqq2", new Vector4(_compInvAqq.c2.x, _compInvAqq.c2.y, _compInvAqq.c2.z, 0f));
            cmd.SetComputeIntParam(cs, "_HasA", fa ? 1 : 0); cmd.SetComputeIntParam(cs, "_HasB", fb ? 1 : 0);
            cmd.SetComputeIntParam(cs, "_BaseCountA", baseA); cmd.SetComputeIntParam(cs, "_BaseCountB", baseB);
            if (fa)
            {
                cmd.SetComputeVectorParam(cs, "_OriginA", new Vector4(Field.Field.Origin.x, Field.Field.Origin.y, Field.Field.Origin.z, Field.Field.Cell));
                cmd.SetComputeIntParams(cs, "_DimsA", Field.Field.Dims.x, Field.Field.Dims.y, Field.Field.Dims.z, 0);
                cmd.SetComputeFloatParam(cs, "_TolA", Field.Tolerance); cmd.SetComputeFloatParam(cs, "_MaxStepA", Field.MaxStep);
            }
            if (fb)
            {
                cmd.SetComputeVectorParam(cs, "_OriginB", new Vector4(Field2.Field.Origin.x, Field2.Field.Origin.y, Field2.Field.Origin.z, Field2.Field.Cell));
                cmd.SetComputeIntParams(cs, "_DimsB", Field2.Field.Dims.x, Field2.Field.Dims.y, Field2.Field.Dims.z, 0);
                cmd.SetComputeFloatParam(cs, "_TolB", Field2.Tolerance); cmd.SetComputeFloatParam(cs, "_MaxStepB", Field2.MaxStep);
            }
            Matrix4x4 s2w = fa ? Field.SimToWorld : fb ? Field2.SimToWorld : Matrix4x4.identity, w2s = fa ? Field.WorldToSim : fb ? Field2.WorldToSim : Matrix4x4.identity;
            cmd.SetComputeMatrixParam(cs, "_SimToWorld", s2w); cmd.SetComputeMatrixParam(cs, "_WorldToSim", w2s);

            // Bindings.
            Bind(_kPredict, "_X", _gX); Bind(_kPredict, "_Prev", _gPrev); Bind(_kPredict, "_V", _gV);
            Bind(_kCompPartial, "_Mass", _gMass); Bind(_kCompPartial, "_X", _gX); Bind(_kCompPartial, "_Comp", _gComp); Bind(_kCompPartial, "_Rest", _gRest); Bind(_kCompPartial, "_CompPart", _gCompPart);
            Bind(_kCompFinal, "_CompPart", _gCompPart); Bind(_kCompFinal, "_Comp", _gComp);
            Bind(_kRegion, "_RegNodes", _gRegNodes); Bind(_kRegion, "_Mass", _gMass); Bind(_kRegion, "_X", _gX); Bind(_kRegion, "_RegMass", _gRegMass); Bind(_kRegion, "_Rest", _gRest);
            Bind(_kRegion, "_RegRestMean", _gRegRestMean); Bind(_kRegion, "_RegInvAqq", _gRegInvAqq); Bind(_kRegion, "_RegQ", _gRegQ); Bind(_kRegion, "_RegF", _gRegF); Bind(_kRegion, "_RegXMean", _gRegXMean);
            Bind(_kGoal, "_Rest", _gRest); Bind(_kGoal, "_NodeReg", _gNodeReg); Bind(_kGoal, "_NodeRegW", _gNodeRegW); Bind(_kGoal, "_RegF", _gRegF); Bind(_kGoal, "_RegRestMean", _gRegRestMean);
            Bind(_kGoal, "_RegXMean", _gRegXMean); Bind(_kGoal, "_Comp", _gComp); Bind(_kGoal, "_X", _gX);
            Bind(_kEmbed, "_EmbInvW2", _gEmbInvW2); Bind(_kEmbed, "_Dp", _gDp); Bind(_kEmbed, "_EmbN", _gEmbN); Bind(_kEmbed, "_EmbW", _gEmbW); Bind(_kEmbed, "_X", _gX); Bind(_kEmbed, "_Kind", _gKind);
            Bind(_kEmbed, "_Kin", _gKin); Bind(_kEmbed, "_AttStart", _gAttStart); Bind(_kEmbed, "_Att", _gAtt); Bind(_kEmbed, "_AttItems", _gAttItems); Bind(_kEmbed, "_Shapes", _gShapes);
            Bind(_kEmbed, "_BaseA", _gBaseA); Bind(_kEmbed, "_BaseB", _gBaseB); Bind(_kEmbed, "_DistA", _gDistA); Bind(_kEmbed, "_DistB", _gDistB);
            Bind(_kGather, "_NodePtStart", _gNodePtStart); Bind(_kGather, "_NodePtItems", _gNodePtItems); Bind(_kGather, "_Dp", _gDp); Bind(_kGather, "_EmbW", _gEmbW); Bind(_kGather, "_X", _gX); Bind(_kGather, "_Prev", _gPrev);
            Bind(_kVelocity, "_X", _gX); Bind(_kVelocity, "_Prev", _gPrev); Bind(_kVelocity, "_V", _gV);
            Bind(_kOutput, "_EmbN", _gEmbN); Bind(_kOutput, "_EmbW", _gEmbW); Bind(_kOutput, "_X", _gX); Bind(_kOutput, "_V", _gV); Bind(_kOutput, "_Kind", _gKind); Bind(_kOutput, "_Kin", _gKin); Bind(_kOutput, "_Out", _gOut);
            Bind(_kOutput, "_EmbInvW2", _gEmbInvW2); Bind(_kOutput, "_Shapes", _gShapes); Bind(_kOutput, "_BaseA", _gBaseA); Bind(_kOutput, "_BaseB", _gBaseB); Bind(_kOutput, "_DistA", _gDistA); Bind(_kOutput, "_DistB", _gDistB); Bind(_kOutput, "_AttStart", _gAttStart); Bind(_kOutput, "_Att", _gAtt); Bind(_kOutput, "_AttItems", _gAttItems);

            // The step.
            int nodeGroups = (_nodes + 63) / 64, pointGroups = (n + 63) / 64;
            if (fed) { cmd.SetComputeIntParam(cs, "_AlsoPrev", 1); cmd.DispatchCompute(cs, _kGather, nodeGroups, 1, 1); }
            cmd.SetComputeIntParam(cs, "_AlsoPrev", 0);
            for (int s = 0; s < substeps * GpuRepeat; s++)
            {
                cmd.DispatchCompute(cs, _kPredict, nodeGroups, 1, 1);
                for (int it = 0; it < Iterations; it++)
                {
                    if (AC > 0f) { cmd.DispatchCompute(cs, _kCompPartial, compGroups, 1, 1); cmd.DispatchCompute(cs, _kCompFinal, 1, 1, 1); }
                    if (_regions > 0) cmd.DispatchCompute(cs, _kRegion, gx, gy, 1);
                    cmd.DispatchCompute(cs, _kGoal, nodeGroups, 1, 1);
                }
                for (int r = 0; r < Rounds; r++)
                {
                    cmd.DispatchCompute(cs, _kEmbed, pointGroups, 1, 1);
                    cmd.DispatchCompute(cs, _kGather, nodeGroups, 1, 1);
                }
                cmd.DispatchCompute(cs, _kVelocity, nodeGroups, 1, 1);
            }
            cmd.DispatchCompute(cs, _kOutput, pointGroups, 1, 1);
            Graphics.ExecuteCommandBuffer(cmd);
            // Four read backs behind: the oldest is dropped (waited for, not used).
            if (_reqCount == _reqs.Length) { _reqs[0].WaitForCompletion(); RemoveFront(1); }
            if (fed && GpuReplay)
                for (int j = 0; j < _reqCount; j++)
                {
                    float3[] a = _after[j];
                    for (int p = 0; p < n; p++) { float inv = _embInvW2[p]; if (inv > 0f) a[p] += _dp[p] / inv; }
                }
            if (_after[_reqCount] == null || _after[_reqCount].Length < n) _after[_reqCount] = new float3[n];
            else Array.Clear(_after[_reqCount], 0, n);
            _reqs[_reqCount++] = AsyncGPUReadback.Request(_gOut, 2 * n * 12, 0);
            if (GpuSync) _reqs[_reqCount - 1].WaitForCompletion();
        }

        void FinishGpu(SoftBodyState state)
        {
            if (_reqCount == 0) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int use = -1;
            if (GpuWait) { _reqs[_reqCount - 1].WaitForCompletion(); use = _reqCount - 1; LastReady = false; }
            else
            {
                for (int i = 0; i < _reqCount; i++) { _reqs[i].Update(); if (_reqs[i].done) use = i; }
                LastReady = use >= 0;
                if (GpuLag1 && _reqCount >= 2 && use < _reqCount - 2) { _reqs[_reqCount - 2].WaitForCompletion(); use = _reqCount - 2; }
            }
            LastWaitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (use >= 0)
            {
                AsyncGPUReadbackRequest req = _reqs[use];
                float3[] after = _after[use];
                Apply(state, req, GpuReplay ? after : null);
                RemoveFront(use + 1);
            }
            LastLag = _reqCount;
            LastChainMs = LastBeginMs + (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        /// <summary>Drops the oldest k read backs (their move arrays go to the back for reuse).</summary>
        void RemoveFront(int k)
        {
            var keep = new float3[k][];
            Array.Copy(_after, 0, keep, 0, k);
            Array.Copy(_reqs, k, _reqs, 0, _reqCount - k);
            Array.Copy(_after, k, _after, 0, _after.Length - k);
            Array.Copy(keep, 0, _after, _after.Length - k, k);
            _reqCount -= k;
        }

        void Apply(SoftBodyState state, AsyncGPUReadbackRequest req, float3[] after)
        {
            if (req.hasError) { Warn("a read back failed"); return; }
            NativeArray<float3> data = req.GetData<float3>();
            if (data.Length < 2 * _points) return;
            int n = Math.Min(_points, state.ParticleCount);
            for (int p = 0; p < n; p++)
            {
                if (state.InvMass[p] <= 0f) { _lastOut[p] = state.Positions[p]; continue; } // kinematic: where it is now
                float3 x = data[p], v = data[_points + p];
                if (after != null && after.Length > p) x += after[p];
                var xp = new Vec3(x.x, x.y, x.z);
                state.Positions[p] = xp;
                state.Velocities[p] = new Vec3(v.x, v.y, v.z);
                state.PrevPositions[p] = new Vec3(x.x - v.x * _dt, x.y - v.y * _dt, x.z - v.z * _dt);
                _lastOut[p] = xp;
            }
            state.UpdateBounds();
            state.StepCount++;
        }
    }
}
