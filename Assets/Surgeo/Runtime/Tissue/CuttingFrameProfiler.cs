using System;
using System.Globalization;
using System.IO;
using Surgeo.Core;
using Unity.Profiling;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>Opt-in lab capture. Buffered outside the measured work; writes CSV after the replay.</summary>
    [DefaultExecutionOrder(-32000)]
    public sealed class CuttingFrameProfiler : MonoBehaviour
    {
        private const int Capacity = 16384;
        private const int Phases = (int)CutPhase.Count, Counters = (int)CutCounter.Count;
        private readonly double[] _ms = new double[Capacity * Phases];
        private readonly long[] _counts = new long[Capacity * Counters];
        private readonly Row[] _rows = new Row[Capacity];
        private readonly GpuRow[] _gpu = new GpuRow[Capacity];
        private readonly FrameTiming[] _timings = new FrameTiming[4];
        private ProfilerRecorder _allocated;
        private int _used, _gpuUsed, _frame = -1, _gc;
        private bool _recording, _stopRequested, _overflow, _pendingWrite;
        private ulong _gpuTimestamp;
        public string Step = "idle";
        private string _prefix;
        private struct Row
        {
            public int Frame, Gc;
            public string Step;
            public double FrameMs;
            public long Allocated;
        }
        private struct GpuRow
        {
            public int ObservedFrame;
            public ulong Timestamp;
            public double CpuMs, GpuMs;
        }

        public void BeginCapture(string prefix)
        {
            CutProfiling.Enabled = false;
            _prefix = prefix;
            Array.Clear(_ms, 0, _ms.Length);
            Array.Clear(_counts, 0, _counts.Length);
            _used = _gpuUsed = 0; _frame = -1; _gpuTimestamp = 0;
            _stopRequested = _overflow = _pendingWrite = false;
            _gc = GC.CollectionCount(0);
            _allocated.Dispose();
            _allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame", 1);
            CutProfiling.OnSample = Sample;
            CutProfiling.OnCount = Count;
            _recording = CutProfiling.Enabled = true;
        }

        public void EndCapture() => _stopRequested = true;

        public void CancelCapture()
        {
            _recording = _pendingWrite = CutProfiling.Enabled = false;
            _allocated.Dispose();
        }

        private void Update()
        {
            if (_recording) Advance();
            // FixedUpdate may advance the phase bucket first. Only read render delta here:
            // Time.unscaledDeltaTime inside FixedUpdate is the fixed interval, not frame duration.
            if ((_recording || _pendingWrite) && _used > 0)
                _rows[_used - 1].FrameMs = Time.unscaledDeltaTime * 1000.0;
            if (_pendingWrite) { _pendingWrite = false; Write(); }
        }

        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!_recording) return;
                Advance();
                if (!_recording) return;
                _rows[_used].Step = Step;
                if (!FrameTimingManager.IsFeatureEnabled()) return;
                FrameTimingManager.CaptureFrameTimings();
                uint n = FrameTimingManager.GetLatestTimings((uint)_timings.Length, _timings);
                // GetLatestTimings can return an old frame again. Store unique timestamps; do not
                // pretend the delayed GPU timing describes the current CPU instrumentation row.
                for (int i = (int)n - 1; i >= 0; i--)
                {
                    var t = _timings[i];
                    if (t.frameStartTimestamp <= _gpuTimestamp || t.gpuFrameTime <= 0) continue;
                    _gpuTimestamp = t.frameStartTimestamp;
                    if (_gpuUsed >= Capacity) { _overflow = true; break; }
                    _gpu[_gpuUsed++] = new GpuRow { ObservedFrame = Time.frameCount,
                        Timestamp = t.frameStartTimestamp, CpuMs = t.cpuFrameTime, GpuMs = t.gpuFrameTime };
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script CuttingFrameProfiler LateUpdate", fcStart); }
        }

        private void Advance()
        {
            if (_frame == Time.frameCount) return;
            if (_frame >= 0)
            {
                // Delta at frame N measures the completed interval N-1. Finalize its phases,
                // including all FixedUpdates and LateUpdates, rather than pairing with N's work.
                ref Row row = ref _rows[_used];
                int gc = GC.CollectionCount(0);
                row.Gc = gc - _gc; _gc = gc;
                row.Allocated = _allocated.Valid && _allocated.Count > 0 ? _allocated.LastValue : -1;
                _used++;
            }
            if (_stopRequested || _used >= Capacity)
            {
                if (_used >= Capacity) _overflow = true;
                _recording = CutProfiling.Enabled = false;
                _allocated.Dispose();
                _pendingWrite = true;
                return;
            }
            _frame = Time.frameCount;
            _rows[_used] = new Row { Frame = _frame, Step = Step, Allocated = -1 };
        }

        private void Sample(CutPhase phase, double ms)
        {
            Advance();
            if (_recording) _ms[_used * Phases + (int)phase] += ms;
        }

        private void Count(CutCounter counter, long value)
        {
            Advance();
            if (_recording) _counts[_used * Counters + (int)counter] += value;
        }

        private void Write()
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(_prefix));
            Directory.CreateDirectory(directory);
            var ci = CultureInfo.InvariantCulture;
            using (var writer = new StreamWriter(_prefix + ".frames.csv"))
            {
                writer.Write("frame,step,frame_ms,gc_count,allocated_bytes");
                for (int p = 0; p < Phases; p++) writer.Write("," + (CutPhase)p + "_ms");
                for (int c = 0; c < Counters; c++) writer.Write("," + (CutCounter)c);
                writer.WriteLine();
                for (int i = 0; i < _used; i++)
                {
                    Row row = _rows[i];
                    writer.Write(row.Frame + "," + row.Step + "," + row.FrameMs.ToString("F6", ci) + "," + row.Gc + "," + row.Allocated);
                    for (int p = 0; p < Phases; p++) writer.Write("," + _ms[i * Phases + p].ToString("F6", ci));
                    for (int c = 0; c < Counters; c++) writer.Write("," + _counts[i * Counters + c]);
                    writer.WriteLine();
                }
            }
            using (var writer = new StreamWriter(_prefix + ".gpu.csv"))
            {
                writer.WriteLine("observed_frame,frame_start_timestamp,cpu_frame_ms,gpu_frame_ms");
                for (int i = 0; i < _gpuUsed; i++)
                {
                    GpuRow row = _gpu[i];
                    writer.WriteLine(row.ObservedFrame + "," + row.Timestamp + "," + row.CpuMs.ToString("F6", ci) + "," + row.GpuMs.ToString("F6", ci));
                }
            }
            File.WriteAllText(_prefix + ".meta.txt", "Unity " + Application.unityVersion + "\nGPU " + SystemInfo.graphicsDeviceName +
                "\nAPI " + SystemInfo.graphicsDeviceType + "\nScreen " + Screen.width + "x" + Screen.height +
                "\nVSync " + QualitySettings.vSyncCount + "\nFrames " + _used + "\nGPU timing samples " + _gpuUsed +
                "\nFrame timing feature " + FrameTimingManager.IsFeatureEnabled() + "\nCapture overflow " + _overflow +
                "\nSpans are inclusive; do not sum parents and children. GPU samples are delayed and are not joined to CPU rows." +
                "\nallocated_bytes=-1 means the Unity allocation recorder is unavailable. EstimatedMeshBytes is logical payload, not measured bus traffic.\n");
            Debug.Log("Surgeo: cutting profile saved: " + _prefix + " (" + _used + " frames, " + _gpuUsed + " GPU samples, overflow " + _overflow + ")");
        }

        private void OnDestroy()
        {
            if (CutProfiling.OnSample == Sample)
            {
                CutProfiling.Enabled = false;
                CutProfiling.OnSample = null; CutProfiling.OnCount = null;
            }
            _allocated.Dispose();
        }
    }
}
