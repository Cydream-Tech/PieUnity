using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Profiling;
using UnityEngine;

namespace Pie.GameUse
{
    /// <summary>
    /// Snapshot of per-marker ProfilerRecorder timings/allocations captured across a run.
    /// Pure data struct so reporting logic stays testable outside Unity.
    /// </summary>
    public readonly struct PieProfilerMarkerSummary
    {
        public readonly string Name;
        public readonly string Unit;
        public readonly int Samples;
        public readonly double Avg;
        public readonly double P50;
        public readonly double P95;
        public readonly double Max;
        public readonly double Total;

        public PieProfilerMarkerSummary(
            string name,
            string unit,
            int samples,
            double avg,
            double p50,
            double p95,
            double max,
            double total)
        {
            Name = name ?? "";
            Unit = unit ?? "";
            Samples = samples;
            Avg = avg;
            P50 = p50;
            P95 = p95;
            Max = max;
            Total = total;
        }
    }

    /// <summary>
    /// Aggregated frame/GC/render Profiler telemetry safe to run inside Editor, Mono,
    /// and IL2CPP Standalone/Mobile Players without attaching the Unity Editor Profiler.
    /// </summary>
    public readonly struct PieProfilerSummary
    {
        public readonly int SampleCount;
        public readonly double MainThreadAvgMs;
        public readonly double MainThreadP50Ms;
        public readonly double MainThreadP95Ms;
        public readonly double MainThreadMaxMs;
        public readonly double RenderThreadP95Ms;
        public readonly double RenderThreadMaxMs;
        public readonly long GcAllocBytesTotal;
        public readonly long GcAllocBytesMaxFrame;
        public readonly double GcAllocBytesAvgFrame;
        public readonly long GcAllocCountTotal;
        public readonly long TotalUsedMemoryPeakBytes;
        public readonly double DrawCallsAvg;
        public readonly long DrawCallsMax;
        public readonly long SetPassCallsMax;
        public readonly long TrianglesMax;
        public readonly long BatchesMax;
        public readonly PieProfilerMarkerSummary[] Hotspots;

        public PieProfilerSummary(
            int sampleCount,
            double mainThreadAvgMs,
            double mainThreadP50Ms,
            double mainThreadP95Ms,
            double mainThreadMaxMs,
            double renderThreadP95Ms,
            double renderThreadMaxMs,
            long gcAllocBytesTotal,
            long gcAllocBytesMaxFrame,
            double gcAllocBytesAvgFrame,
            long gcAllocCountTotal,
            long totalUsedMemoryPeakBytes,
            double drawCallsAvg,
            long drawCallsMax,
            long setPassCallsMax,
            long trianglesMax,
            long batchesMax,
            PieProfilerMarkerSummary[] hotspots)
        {
            SampleCount = sampleCount;
            MainThreadAvgMs = mainThreadAvgMs;
            MainThreadP50Ms = mainThreadP50Ms;
            MainThreadP95Ms = mainThreadP95Ms;
            MainThreadMaxMs = mainThreadMaxMs;
            RenderThreadP95Ms = renderThreadP95Ms;
            RenderThreadMaxMs = renderThreadMaxMs;
            GcAllocBytesTotal = gcAllocBytesTotal;
            GcAllocBytesMaxFrame = gcAllocBytesMaxFrame;
            GcAllocBytesAvgFrame = gcAllocBytesAvgFrame;
            GcAllocCountTotal = gcAllocCountTotal;
            TotalUsedMemoryPeakBytes = totalUsedMemoryPeakBytes;
            DrawCallsAvg = drawCallsAvg;
            DrawCallsMax = drawCallsMax;
            SetPassCallsMax = setPassCallsMax;
            TrianglesMax = trianglesMax;
            BatchesMax = batchesMax;
            Hotspots = hotspots ?? Array.Empty<PieProfilerMarkerSummary>();
        }
    }

    /// <summary>
    /// Pure-C# ring-buffered sample statistics (no Unity dependency) shared by
    /// PieProfilerSession and offline dotnet unit tests.
    /// </summary>
    public sealed class PieProfilerSeries
    {
        private readonly double[] _ring;
        private int _cursor;
        private int _count;
        private double _sum;
        private double _max;
        private long _totalSamples;

        public string Name { get; }
        public string Unit { get; }

        public PieProfilerSeries(string name, string unit, int capacity = 300)
        {
            Name = name ?? "";
            Unit = unit ?? "";
            _ring = new double[Math.Max(16, Math.Min(2048, capacity))];
        }

        public void Reset()
        {
            Array.Clear(_ring, 0, _ring.Length);
            _cursor = 0;
            _count = 0;
            _sum = 0;
            _max = 0;
            _totalSamples = 0;
        }

        public void Add(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return;
            _ring[_cursor] = value;
            _cursor = (_cursor + 1) % _ring.Length;
            if (_count < _ring.Length) _count++;
            _sum += value;
            if (value > _max) _max = value;
            _totalSamples++;
        }

        public PieProfilerMarkerSummary Summarize()
        {
            if (_count == 0)
                return new PieProfilerMarkerSummary(Name, Unit, 0, 0, 0, 0, 0, 0);
            var sorted = new double[_count];
            Array.Copy(_ring, 0, sorted, 0, _count);
            Array.Sort(sorted);
            double avg = _totalSamples > 0 ? _sum / _totalSamples : 0;
            double p50 = Percentile(sorted, 0.50);
            double p95 = Percentile(sorted, 0.95);
            return new PieProfilerMarkerSummary(Name, Unit, (int)Math.Min(int.MaxValue, _totalSamples), avg, p50, p95, _max, _sum);
        }

        public static double Percentile(double[] sortedAsc, double q)
        {
            if (sortedAsc == null || sortedAsc.Length == 0) return 0;
            int idx = (int)Math.Ceiling(q * sortedAsc.Length) - 1;
            if (idx < 0) idx = 0;
            if (idx >= sortedAsc.Length) idx = sortedAsc.Length - 1;
            return sortedAsc[idx];
        }
    }

    /// <summary>
    /// Reusable ProfilerRecorder session (default-off; zero cost when unused).
    /// Runs in Editor, Mono, and IL2CPP Players without Editor Profiler attachment.
    /// </summary>
    internal sealed class PieProfilerSession : IDisposable
    {
        private const int MaxCustomMarkers = 16;

        private sealed class CustomSlot
        {
            public ProfilerRecorder Recorder;
            public PieProfilerSeries Series;
            public bool IsTimeNs;
        }

        private ProfilerRecorder _mainThread;
        private ProfilerRecorder _renderThread;
        private ProfilerRecorder _gcAllocInFrame;
        private ProfilerRecorder _gcAllocCountInFrame;
        private ProfilerRecorder _totalUsedMemory;
        private ProfilerRecorder _drawCalls;
        private ProfilerRecorder _setPassCalls;
        private ProfilerRecorder _triangles;
        private ProfilerRecorder _batches;

        private readonly PieProfilerSeries _mainThreadMs;
        private readonly PieProfilerSeries _renderThreadMs;
        private readonly PieProfilerSeries _gcAllocBytes;
        private readonly PieProfilerSeries _drawCallsSeries;
        private readonly PieProfilerSeries _setPassSeries;
        private readonly PieProfilerSeries _trianglesSeries;
        private readonly PieProfilerSeries _batchesSeries;
        private readonly List<CustomSlot> _custom = new List<CustomSlot>();

        private long _gcAllocCountTotal;
        private long _totalUsedMemoryPeak;
        private int _sampleCount;
        private int _lastSampledFrame = -1;
        private bool _disposed;

        public PieProfilerSession(IEnumerable<string> customMarkers = null, int capacity = 300)
        {
            int cap = Math.Max(32, Math.Min(1200, capacity));
            _mainThreadMs = new PieProfilerSeries("Main Thread", "ms", cap);
            _renderThreadMs = new PieProfilerSeries("Render Thread", "ms", cap);
            _gcAllocBytes = new PieProfilerSeries("GC Allocated In Frame", "bytes", cap);
            _drawCallsSeries = new PieProfilerSeries("Draw Calls Count", "count", cap);
            _setPassSeries = new PieProfilerSeries("SetPass Calls Count", "count", cap);
            _trianglesSeries = new PieProfilerSeries("Triangles Count", "count", cap);
            _batchesSeries = new PieProfilerSeries("Batches Count", "count", cap);

            try
            {
                _mainThread = StartSafe(ProfilerCategory.Internal, "Main Thread", 15);
                _renderThread = StartSafe(ProfilerCategory.Internal, "Render Thread", 15);
                _gcAllocInFrame = StartSafe(ProfilerCategory.Memory, "GC Allocated In Frame", 1);
                _gcAllocCountInFrame = StartSafe(ProfilerCategory.Memory, "GC Allocation In Frame Count", 1);
                _totalUsedMemory = StartSafe(ProfilerCategory.Memory, "Total Used Memory", 1);
                _drawCalls = StartSafe(ProfilerCategory.Render, "Draw Calls Count", 1);
                _setPassCalls = StartSafe(ProfilerCategory.Render, "SetPass Calls Count", 1);
                _triangles = StartSafe(ProfilerCategory.Render, "Triangles Count", 1);
                _batches = StartSafe(ProfilerCategory.Render, "Batches Count", 1);

                if (customMarkers != null)
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var raw in customMarkers)
                    {
                        if (_custom.Count >= MaxCustomMarkers) break;
                        var name = (raw ?? "").Trim();
                        if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
                        var rec = StartAnyCategory(name);
                        if (!rec.Valid) continue;
                        bool isTime = rec.UnitType == ProfilerMarkerDataUnit.TimeNanoseconds;
                        string unit = isTime ? "ms"
                            : rec.UnitType == ProfilerMarkerDataUnit.Bytes ? "bytes"
                            : "count";
                        _custom.Add(new CustomSlot
                        {
                            Recorder = rec,
                            Series = new PieProfilerSeries(name, unit, cap),
                            IsTimeNs = isTime,
                        });
                    }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static ProfilerRecorder StartSafe(ProfilerCategory category, string statName, int capacity)
        {
            try
            {
                return ProfilerRecorder.StartNew(category, statName, capacity);
            }
            catch
            {
                return default;
            }
        }

        private static ProfilerRecorder StartAnyCategory(string statName)
        {
            var categories = new[]
            {
                ProfilerCategory.Scripts,
                ProfilerCategory.Render,
                ProfilerCategory.Memory,
                ProfilerCategory.Physics,
                ProfilerCategory.Gui,
                ProfilerCategory.Audio,
                ProfilerCategory.Internal,
            };
            for (int i = 0; i < categories.Length; i++)
            {
                var rec = StartSafe(categories[i], statName, 15);
                if (rec.Valid) return rec;
            }
            return default;
        }

        public void Reset()
        {
            if (_disposed) return;
            _sampleCount = 0;
            _lastSampledFrame = -1;
            _gcAllocCountTotal = 0;
            _totalUsedMemoryPeak = 0;
            _mainThreadMs.Reset();
            _renderThreadMs.Reset();
            _gcAllocBytes.Reset();
            _drawCallsSeries.Reset();
            _setPassSeries.Reset();
            _trianglesSeries.Reset();
            _batchesSeries.Reset();
            for (int i = 0; i < _custom.Count; i++) _custom[i].Series.Reset();
        }

        private static bool HasSample(in ProfilerRecorder rec) => rec.Valid && rec.Count > 0;

        public void Sample()
        {
            if (_disposed) return;
            int frame = Time.frameCount;
            if (frame > 0 && frame == _lastSampledFrame) return;

            bool sampledAny = false;
            if (HasSample(in _mainThread) && _mainThread.LastValue > 0)
            {
                _mainThreadMs.Add(_mainThread.LastValue * 1e-6);
                sampledAny = true;
            }
            if (HasSample(in _renderThread) && _renderThread.LastValue > 0)
            {
                _renderThreadMs.Add(_renderThread.LastValue * 1e-6);
                sampledAny = true;
            }
            if (HasSample(in _gcAllocInFrame) && _gcAllocInFrame.LastValue >= 0)
            {
                _gcAllocBytes.Add(_gcAllocInFrame.LastValue);
                sampledAny = true;
            }
            if (HasSample(in _gcAllocCountInFrame) && _gcAllocCountInFrame.LastValue >= 0)
            {
                _gcAllocCountTotal += _gcAllocCountInFrame.LastValue;
                sampledAny = true;
            }
            if (HasSample(in _totalUsedMemory) && _totalUsedMemory.LastValue >= 0)
            {
                if (_totalUsedMemory.LastValue > _totalUsedMemoryPeak)
                    _totalUsedMemoryPeak = _totalUsedMemory.LastValue;
                sampledAny = true;
            }
            if (HasSample(in _drawCalls) && _drawCalls.LastValue >= 0)
            {
                _drawCallsSeries.Add(_drawCalls.LastValue);
                sampledAny = true;
            }
            if (HasSample(in _setPassCalls) && _setPassCalls.LastValue >= 0)
            {
                _setPassSeries.Add(_setPassCalls.LastValue);
                sampledAny = true;
            }
            if (HasSample(in _triangles) && _triangles.LastValue >= 0)
            {
                _trianglesSeries.Add(_triangles.LastValue);
                sampledAny = true;
            }
            if (HasSample(in _batches) && _batches.LastValue >= 0)
            {
                _batchesSeries.Add(_batches.LastValue);
                sampledAny = true;
            }

            for (int i = 0; i < _custom.Count; i++)
            {
                var slot = _custom[i];
                if (!HasSample(in slot.Recorder)) continue;
                long v = slot.Recorder.LastValue;
                if (v < 0) continue;
                slot.Series.Add(slot.IsTimeNs ? v * 1e-6 : (double)v);
                sampledAny = true;
            }

            if (sampledAny)
            {
                if (frame > 0) _lastSampledFrame = frame;
                _sampleCount++;
            }
        }

        public PieProfilerSummary Summarize()
        {
            var mt = _mainThreadMs.Summarize();
            var rt = _renderThreadMs.Summarize();
            var gc = _gcAllocBytes.Summarize();
            var dc = _drawCallsSeries.Summarize();
            var sp = _setPassSeries.Summarize();
            var tr = _trianglesSeries.Summarize();
            var ba = _batchesSeries.Summarize();

            var hotspots = new List<PieProfilerMarkerSummary>(_custom.Count + 4);
            if (mt.Samples > 0) hotspots.Add(mt);
            if (rt.Samples > 0) hotspots.Add(rt);
            if (gc.Samples > 0) hotspots.Add(gc);
            for (int i = 0; i < _custom.Count; i++)
            {
                var s = _custom[i].Series.Summarize();
                if (s.Samples > 0) hotspots.Add(s);
            }

            return new PieProfilerSummary(
                sampleCount: _sampleCount,
                mainThreadAvgMs: mt.Avg,
                mainThreadP50Ms: mt.P50,
                mainThreadP95Ms: mt.P95,
                mainThreadMaxMs: mt.Max,
                renderThreadP95Ms: rt.P95,
                renderThreadMaxMs: rt.Max,
                gcAllocBytesTotal: (long)Math.Round(gc.Total),
                gcAllocBytesMaxFrame: (long)Math.Round(gc.Max),
                gcAllocBytesAvgFrame: gc.Avg,
                gcAllocCountTotal: _gcAllocCountTotal,
                totalUsedMemoryPeakBytes: _totalUsedMemoryPeak,
                drawCallsAvg: dc.Avg,
                drawCallsMax: (long)Math.Round(dc.Max),
                setPassCallsMax: (long)Math.Round(sp.Max),
                trianglesMax: (long)Math.Round(tr.Max),
                batchesMax: (long)Math.Round(ba.Max),
                hotspots: hotspots.ToArray());
        }

        private static void DisposeSafe(ref ProfilerRecorder rec)
        {
            try { if (rec.Valid) rec.Dispose(); } catch { /* ignore */ }
            rec = default;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DisposeSafe(ref _mainThread);
            DisposeSafe(ref _renderThread);
            DisposeSafe(ref _gcAllocInFrame);
            DisposeSafe(ref _gcAllocCountInFrame);
            DisposeSafe(ref _totalUsedMemory);
            DisposeSafe(ref _drawCalls);
            DisposeSafe(ref _setPassCalls);
            DisposeSafe(ref _triangles);
            DisposeSafe(ref _batches);
            for (int i = 0; i < _custom.Count; i++)
            {
                var rec = _custom[i].Recorder;
                DisposeSafe(ref rec);
            }
            _custom.Clear();
        }
    }

    /// <summary>
    /// On-demand, default-off Unity ProfilerRecorder probe exposed to unity_script_run
    /// and QA verification gates across Editor, Mono, and IL2CPP Players.
    /// </summary>
    public static class PieProfilerProbe
    {
        private static PieProfilerSession _session;
        private static PieProfilerPump _pump;
        private static bool _quittingHooked;

        private static void OnApplicationQuitting()
        {
            try { Stop(); } catch { }
        }

        [Serializable]
        private sealed class BeginOptions
        {
            public string[] markers = new string[0];
            public int maxSamples = 300;
            public bool autoSample = true;
        }

        [UnityEngine.Scripting.Preserve]
        public static string Begin(string optionsJson = "{}")
        {
            Stop();
            if (!_quittingHooked)
            {
                _quittingHooked = true;
                Application.quitting += OnApplicationQuitting;
            }
            var opts = new BeginOptions();
            if (!string.IsNullOrWhiteSpace(optionsJson))
            {
                try { opts = JsonUtility.FromJson<BeginOptions>(optionsJson) ?? new BeginOptions(); }
                catch { opts = new BeginOptions(); }
            }
            int cap = opts.maxSamples > 0 ? opts.maxSamples : 300;
            _session = new PieProfilerSession(opts.markers, cap);
            if (opts.autoSample && Application.isPlaying)
            {
                var go = new GameObject("PieProfilerProbePump") { hideFlags = HideFlags.HideAndDontSave };
                UnityEngine.Object.DontDestroyOnLoad(go);
                _pump = go.AddComponent<PieProfilerPump>();
            }
            return "{\"ok\":true,\"active\":true,\"autoSample\":" + (_pump != null ? "true" : "false") + "}";
        }

        [UnityEngine.Scripting.Preserve]
        public static string Sample()
        {
            if (_session == null) return "{\"ok\":false,\"error\":\"profiler probe not started\"}";
            _session.Sample();
            return "{\"ok\":true}";
        }

        [UnityEngine.Scripting.Preserve]
        public static string CollectJson(bool reset = false)
        {
            if (_session == null)
                return "{\"ok\":false,\"active\":false,\"sampleCount\":0}";
            var summary = _session.Summarize();
            if (reset) _session.Reset();
            return FormatSummaryJson(summary, active: true);
        }

        [UnityEngine.Scripting.Preserve]
        public static string Stop()
        {
            var pump = _pump;
            _pump = null;
            if (pump != null)
            {
                pump.enabled = false;
                if (pump.gameObject != null)
                {
                    if (Application.isPlaying) UnityEngine.Object.Destroy(pump.gameObject);
                    else UnityEngine.Object.DestroyImmediate(pump.gameObject);
                }
            }
            var session = _session;
            _session = null;
            session?.Dispose();
            return "{\"ok\":true,\"active\":false}";
        }

        public static string FormatSummaryJson(PieProfilerSummary s, bool active)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(512);
            sb.Append("{\"ok\":true");
            sb.Append(",\"active\":").Append(active ? "true" : "false");
            sb.Append(",\"sampleCount\":").Append(s.SampleCount);
            sb.Append(",\"mainThreadAvgMs\":").Append(Math.Round(s.MainThreadAvgMs, 3).ToString(inv));
            sb.Append(",\"mainThreadP50Ms\":").Append(Math.Round(s.MainThreadP50Ms, 3).ToString(inv));
            sb.Append(",\"mainThreadP95Ms\":").Append(Math.Round(s.MainThreadP95Ms, 3).ToString(inv));
            sb.Append(",\"mainThreadMaxMs\":").Append(Math.Round(s.MainThreadMaxMs, 3).ToString(inv));
            sb.Append(",\"renderThreadP95Ms\":").Append(Math.Round(s.RenderThreadP95Ms, 3).ToString(inv));
            sb.Append(",\"renderThreadMaxMs\":").Append(Math.Round(s.RenderThreadMaxMs, 3).ToString(inv));
            sb.Append(",\"gcAllocBytesTotal\":").Append(s.GcAllocBytesTotal);
            sb.Append(",\"gcAllocBytesMaxFrame\":").Append(s.GcAllocBytesMaxFrame);
            sb.Append(",\"gcAllocBytesAvgFrame\":").Append(Math.Round(s.GcAllocBytesAvgFrame, 1).ToString(inv));
            sb.Append(",\"gcAllocCountTotal\":").Append(s.GcAllocCountTotal);
            sb.Append(",\"totalUsedMemoryPeakBytes\":").Append(s.TotalUsedMemoryPeakBytes);
            sb.Append(",\"drawCallsAvg\":").Append(Math.Round(s.DrawCallsAvg, 1).ToString(inv));
            sb.Append(",\"drawCallsMax\":").Append(s.DrawCallsMax);
            sb.Append(",\"setPassCallsMax\":").Append(s.SetPassCallsMax);
            sb.Append(",\"trianglesMax\":").Append(s.TrianglesMax);
            sb.Append(",\"batchesMax\":").Append(s.BatchesMax);
            sb.Append(",\"hotspots\":[");
            for (int i = 0; i < s.Hotspots.Length; i++)
            {
                if (i > 0) sb.Append(',');
                var h = s.Hotspots[i];
                sb.Append("{\"name\":\"").Append(Escape(h.Name)).Append('"');
                sb.Append(",\"unit\":\"").Append(Escape(h.Unit)).Append('"');
                sb.Append(",\"samples\":").Append(h.Samples);
                sb.Append(",\"avg\":").Append(Math.Round(h.Avg, 3).ToString(inv));
                sb.Append(",\"p50\":").Append(Math.Round(h.P50, 3).ToString(inv));
                sb.Append(",\"p95\":").Append(Math.Round(h.P95, 3).ToString(inv));
                sb.Append(",\"max\":").Append(Math.Round(h.Max, 3).ToString(inv));
                sb.Append(",\"total\":").Append(Math.Round(h.Total, 3).ToString(inv));
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 4);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private sealed class PieProfilerPump : MonoBehaviour
        {
            private void LateUpdate()
            {
                _session?.Sample();
            }

            private void OnDestroy()
            {
                if (_pump == this)
                {
                    _pump = null;
                    var session = _session;
                    _session = null;
                    session?.Dispose();
                }
            }
        }
    }
}
