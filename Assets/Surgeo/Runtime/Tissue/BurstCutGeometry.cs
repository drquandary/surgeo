using AOT;
using Surgeo.Core.Tissue;
using Unity.Burst;

namespace Surgeo.Runtime
{
    /// <summary>Compile on the Unity thread; the isolated producer invokes these retained unmanaged entry points.</summary>
    [BurstCompile]
    public static unsafe class BurstCutGeometry
    {
        private static CutGeometryKernels _kernels;
        public static CutGeometryKernels Kernels
        {
            get
            {
                if(_kernels==null)
                {
                    _kernels=new CutGeometryKernels
                    {
                        Hull=BurstCompiler.CompileFunctionPointer<CutGeometryKernels.HullFunction>(Hull).Invoke,
                        Bindings=BurstCompiler.CompileFunctionPointer<CutGeometryKernels.BindingFunction>(Bindings).Invoke,
                        Indices=BurstCompiler.CompileFunctionPointer<CutGeometryKernels.IndexFunction>(Indices).Invoke,
                        Allocation=BurstCompiler.CompileFunctionPointer<CutGeometryKernels.AllocationFunction>(Allocation).Invoke,
                        Displacement=BurstCompiler.CompileFunctionPointer<CutGeometryKernels.DisplacementFunction>(Displacement).Invoke
                    };
                }
                return _kernels;
            }
        }
        [BurstCompile(FloatMode=FloatMode.Strict,FloatPrecision=FloatPrecision.High,CompileSynchronously=true)]
        [MonoPInvokeCallback(typeof(CutGeometryKernels.HullFunction))]
        private static void Hull(NativeCutGeometry.HullWork* work)=>NativeCutGeometry.BuildHull(work);
        [BurstCompile(FloatMode=FloatMode.Strict,FloatPrecision=FloatPrecision.High,CompileSynchronously=true)]
        [MonoPInvokeCallback(typeof(CutGeometryKernels.BindingFunction))]
        private static void Bindings(NativeCutGeometry.BindingWork* work)=>NativeCutGeometry.Bind(work);
        [BurstCompile(FloatMode=FloatMode.Strict,FloatPrecision=FloatPrecision.High,CompileSynchronously=true)]
        [MonoPInvokeCallback(typeof(CutGeometryKernels.IndexFunction))]
        private static void Indices(NativeCutGeometry.IndexWork* work)=>NativeCutGeometry.AssembleIndices(work);
        [BurstCompile(FloatMode=FloatMode.Strict,FloatPrecision=FloatPrecision.High,CompileSynchronously=true)]
        [MonoPInvokeCallback(typeof(CutGeometryKernels.AllocationFunction))]
        private static void Allocation(NativeCutGeometry.AllocationWork* work)=>NativeCutGeometry.AllocateRanges(work);
        [BurstCompile(FloatMode=FloatMode.Strict,FloatPrecision=FloatPrecision.High,CompileSynchronously=true)]
        [MonoPInvokeCallback(typeof(CutGeometryKernels.DisplacementFunction))]
        private static void Displacement(NativeCutGeometry.DisplacementWork* work)=>NativeCutGeometry.DisplacementBounds(work);
    }
}
