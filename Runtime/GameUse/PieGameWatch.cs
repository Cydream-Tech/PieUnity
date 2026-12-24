using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Profiling;

namespace Pie.GameUse
{
    /// <summary>Optional, lease-scoped QA watch (logs, frame spikes, memory/GC drift,
    /// visual anomalies, and spatial stuck/coverage). Reading an idle watch never
    /// creates a Unity object, subscribes to logs or allocates a sampler.</summary>
    public static class PieGameWatch
    {
        private const int MaxEntries = 256;
        private const string Empty = "{\"logCursor\":0,\"errorCount\":0,\"warningCount\":0,\"newEntries\":[],\"frameCount\":0,\"avgFrameMs\":0,\"worstFrameMs\":0,\"over33\":0,\"over50\":0,\"managedHeapBytes\":0,\"managedHeapStartBytes\":0,\"managedHeapPeakBytes\":0,\"managedHeapDeltaBytes\":0,\"managedHeapPeakDeltaBytes\":0,\"allocatedMemoryBytes\":0,\"gcGen0Delta\":0,\"gcGen1Delta\":0,\"gcGen2Delta\":0,\"profilerSamples\":0,\"mainThreadP50Ms\":0,\"mainThreadP95Ms\":0,\"mainThreadMaxMs\":0,\"gcAllocBytesTotal\":0,\"gcAllocBytesMaxFrame\":0,\"gcAllocCountTotal\":0,\"drawCallsAvg\":0,\"drawCallsMax\":0,\"setPassCallsMax\":0,\"trianglesMax\":0,\"visualSamples\":0,\"maxMagentaRatio\":0,\"maxBlackRatio\":0,\"blackFrameLumaStdDev\":255,\"maxWhiteRatio\":0,\"whiteFrameLumaStdDev\":255,\"minLumaStdDev\":0,\"maxFrozenStreak\":0,\"positionSamples\":0,\"stuckWindowSeconds\":0,\"stuckNetDisplacement\":0,\"stuckPathLength\":0,\"visitedCells\":0}";
        private static PieGameWatchDriver _driver;

        [UnityEngine.Scripting.Preserve]
        public static string Collect(int sinceLogCursor) => _driver ? _driver.Collect(sinceLogCursor) : Empty;

        // GameWatch.start calls Reset after BeginOwnedInput and only when
        // detectors were requested. EndOwnedInput owns teardown even if the JS
        // task is suspended/cancelled and cannot execute another JS finally.
        [UnityEngine.Scripting.Preserve]
        public static string Reset()
        {
#if ENABLE_INPUT_SYSTEM
            if (PieRuntimeOptions.GameUseAllowed && PieInputHands.HasOwnedInput)
            {
                if (!_driver)
                {
                    var go = new GameObject("PieGameWatch");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    _driver = go.AddComponent<PieGameWatchDriver>();
                }
                _driver.ResetSamples();
            }
#endif
            // Clearing an inactive sampler is a no-op, not a wake-up path.
            return "{\"ok\":true}";
        }

        /// <summary>Feeds a downsampled RGBA frame (e.g. from PieVisualCapture AsyncGPUReadback)
        /// into the active watch for Missing Shader / blackout / frozen-frame detection.
        /// No-op when the watch is inactive.</summary>
        public static void RecordVisualFrame(byte[] rgba, int width, int height)
        {
            if (_driver != null) _driver.RecordVisualFrame(rgba, width, height);
        }

        /// <summary>Optional game-neutral position heartbeat for spatial stuck &amp; coverage
        /// detection during an episode. No-op when the watch is inactive.</summary>
        [UnityEngine.Scripting.Preserve]
        public static void ReportPosition(float x, float y, float z)
        {
            if (_driver != null) _driver.ReportPosition(x, y, z, Time.unscaledTimeAsDouble);
        }

        internal static void Stop()
        {
            var driver = _driver;
            _driver = null;
            if (!driver) return;
            driver.enabled = false; // unsubscribe now; Destroy is end-of-frame
            if (Application.isPlaying) UnityEngine.Object.Destroy(driver.gameObject);
            else UnityEngine.Object.DestroyImmediate(driver.gameObject);
        }

        [Serializable]
        private sealed class Payload
        {
            public int logCursor, frameCount, over33, over50;
            public long errorCount, warningCount;
            public float avgFrameMs, worstFrameMs;
            public List<string> newEntries = new List<string>();
            public long managedHeapBytes, managedHeapStartBytes, managedHeapPeakBytes, managedHeapDeltaBytes, managedHeapPeakDeltaBytes, allocatedMemoryBytes;
            public int gcGen0Delta, gcGen1Delta, gcGen2Delta;
            public int profilerSamples;
            public float mainThreadP50Ms, mainThreadP95Ms, mainThreadMaxMs;
            public long gcAllocBytesTotal, gcAllocBytesMaxFrame, gcAllocCountTotal;
            public float drawCallsAvg;
            public long drawCallsMax, setPassCallsMax, trianglesMax;
            public int visualSamples, maxFrozenStreak;
            public float maxMagentaRatio, maxBlackRatio, blackFrameLumaStdDev, maxWhiteRatio, whiteFrameLumaStdDev, minLumaStdDev;
            public List<PieVisualRatioStdDevPair> blackSamples = new List<PieVisualRatioStdDevPair>();
            public List<PieVisualRatioStdDevPair> whiteSamples = new List<PieVisualRatioStdDevPair>();
            public int positionSamples, visitedCells;
            public float stuckWindowSeconds, stuckNetDisplacement, stuckPathLength;
        }

        private sealed class PositionBucket
        {
            public double Time;
            public float X, Y, Z;
            public float SegmentPathLen;
        }

        [DefaultExecutionOrder(-999)]
        private sealed class PieGameWatchDriver : MonoBehaviour
        {
            private const double MemorySampleIntervalSec = 0.5;
            private const double StuckWindowSec = 4.0;
            private const double PositionDecimateSec = 0.05; // 20Hz buckets -> 240 entries cover >= 12s even at 240Hz+
            private const float CoverageCellSize = 2.0f;

            private readonly Queue<(int cursor, string text)> _log = new Queue<(int, string)>();
            private readonly float[] _frames = new float[600];
            private readonly PieVisualAnomalyTracker _visual = new PieVisualAnomalyTracker();
            private readonly List<PositionBucket> _positions = new List<PositionBucket>(256);
            private readonly HashSet<long> _visitedCells = new HashSet<long>();
            private PieProfilerSession _profiler;

            private int _logCursor, _frameCursor;
            private long _errors, _warnings;
            private long _heapStart, _heapCurrent, _heapPeak, _allocatedBytes;
            private int _gc0Start, _gc1Start, _gc2Start;
            private double _nextMemorySampleTime;
            private int _positionSamples;

            private void OnEnable() => Application.logMessageReceived += OnLog;
            private void OnDisable()
            {
                Application.logMessageReceived -= OnLog;
                DisposeProfiler();
            }

            private void OnDestroy() => DisposeProfiler();

            private void DisposeProfiler()
            {
                var p = _profiler;
                _profiler = null;
                p?.Dispose();
            }

            private void Update()
            {
                _frames[_frameCursor] = Mathf.Max(0f, Time.unscaledDeltaTime * 1000f);
                _frameCursor = (_frameCursor + 1) % _frames.Length;
                _profiler?.Sample();

                double now = Time.unscaledTimeAsDouble;
                if (now >= _nextMemorySampleTime)
                {
                    _nextMemorySampleTime = now + MemorySampleIntervalSec;
                    SampleMemory();
                }
            }

            private void SampleMemory()
            {
                long heap = GC.GetTotalMemory(false);
                _heapCurrent = heap;
                if (heap > _heapPeak) _heapPeak = heap;
                _allocatedBytes = Profiler.GetTotalAllocatedMemoryLong();
            }

            // Application.logMessageReceived (not the threaded event) and all
            // native GameUse calls run on Unity's main thread.
            private void OnLog(string condition, string stackTrace, LogType type)
            {
                if (condition != null && condition.StartsWith("[Pie ", StringComparison.Ordinal)) return;
                if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) _errors++;
                else if (type == LogType.Warning) _warnings++;
                _log.Enqueue((++_logCursor, type + ": " + condition));
                if (_log.Count > MaxEntries) _log.Dequeue();
            }

            internal void RecordVisualFrame(byte[] rgba, int width, int height)
            {
                _visual.AnalyzeRgba(rgba, width, height);
            }

            internal void ReportPosition(float x, float y, float z, double time)
            {
                if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z)) return;
                _positionSamples++;
                if (_positions.Count == 0)
                {
                    _positions.Add(new PositionBucket { Time = time, X = x, Y = y, Z = z, SegmentPathLen = 0f });
                }
                else
                {
                    var last = _positions[_positions.Count - 1];
                    float dx = x - last.X, dy = y - last.Y, dz = z - last.Z;
                    float step = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (time - last.Time < PositionDecimateSec)
                    {
                        last.X = x;
                        last.Y = y;
                        last.Z = z;
                        last.SegmentPathLen += step;
                    }
                    else
                    {
                        _positions.Add(new PositionBucket { Time = time, X = x, Y = y, Z = z, SegmentPathLen = step });
                    }
                }
                while (_positions.Count > 2 && (time - _positions[0].Time) > StuckWindowSec)
                    _positions.RemoveAt(0);
                if (_positions.Count > 240) _positions.RemoveAt(0);

                int cx = (int)Math.Floor(x / CoverageCellSize);
                int cz = (int)Math.Floor(z / CoverageCellSize);
                long cellKey = ((long)cx << 32) ^ (uint)cz;
                if (_visitedCells.Count < 4096) _visitedCells.Add(cellKey);
            }

            internal void ResetSamples()
            {
                _log.Clear();
                Array.Clear(_frames, 0, _frames.Length);
                _visual.Reset();
                _positions.Clear();
                _visitedCells.Clear();
                _logCursor = _frameCursor = _positionSamples = 0;
                _errors = _warnings = 0;

                _heapStart = _heapCurrent = _heapPeak = GC.GetTotalMemory(false);
                _allocatedBytes = Profiler.GetTotalAllocatedMemoryLong();
                _gc0Start = GC.CollectionCount(0);
                _gc1Start = GC.CollectionCount(1);
                _gc2Start = GC.CollectionCount(2);
                _nextMemorySampleTime = Time.unscaledTimeAsDouble + MemorySampleIntervalSec;
                if (_profiler == null) _profiler = new PieProfilerSession(null, 300);
                else _profiler.Reset();
            }

            internal string Collect(int since)
            {
                SampleMemory();
                var prof = _profiler != null ? _profiler.Summarize() : default;
                var p = new Payload
                {
                    logCursor = _logCursor,
                    errorCount = _errors,
                    warningCount = _warnings,
                    managedHeapBytes = _heapCurrent,
                    managedHeapStartBytes = _heapStart,
                    managedHeapPeakBytes = _heapPeak,
                    managedHeapDeltaBytes = _heapCurrent - _heapStart,
                    managedHeapPeakDeltaBytes = _heapPeak - _heapStart,
                    allocatedMemoryBytes = _allocatedBytes,
                    gcGen0Delta = Math.Max(0, GC.CollectionCount(0) - _gc0Start),
                    gcGen1Delta = Math.Max(0, GC.CollectionCount(1) - _gc1Start),
                    gcGen2Delta = Math.Max(0, GC.CollectionCount(2) - _gc2Start),
                    profilerSamples = prof.SampleCount,
                    mainThreadP50Ms = (float)prof.MainThreadP50Ms,
                    mainThreadP95Ms = (float)prof.MainThreadP95Ms,
                    mainThreadMaxMs = (float)prof.MainThreadMaxMs,
                    gcAllocBytesTotal = prof.GcAllocBytesTotal,
                    gcAllocBytesMaxFrame = prof.GcAllocBytesMaxFrame,
                    gcAllocCountTotal = prof.GcAllocCountTotal,
                    drawCallsAvg = (float)prof.DrawCallsAvg,
                    drawCallsMax = prof.DrawCallsMax,
                    setPassCallsMax = prof.SetPassCallsMax,
                    trianglesMax = prof.TrianglesMax,
                    visualSamples = _visual.SampleCount,
                    maxMagentaRatio = _visual.MaxMagentaRatio,
                    maxBlackRatio = _visual.MaxBlackRatio,
                    blackFrameLumaStdDev = _visual.SampleCount > 0 ? _visual.BlackFrameLumaStdDev : 255f,
                    maxWhiteRatio = _visual.MaxWhiteRatio,
                    whiteFrameLumaStdDev = _visual.SampleCount > 0 ? _visual.WhiteFrameLumaStdDev : 255f,
                    minLumaStdDev = _visual.SampleCount > 0 ? _visual.MinLumaStdDev : 0f,
                    maxFrozenStreak = _visual.MaxFrozenStreak,
                    positionSamples = _positionSamples,
                    visitedCells = _visitedCells.Count,
                };
                if (_visual.BlackSkyline.Count > 0) p.blackSamples.AddRange(_visual.BlackSkyline);
                if (_visual.HasDefaultBlackoutWitness) p.blackSamples.Add(_visual.DefaultBlackoutWitness);
                if (_visual.WhiteSkyline.Count > 0) p.whiteSamples.AddRange(_visual.WhiteSkyline);
                if (_visual.HasDefaultWhiteoutWitness) p.whiteSamples.Add(_visual.DefaultWhiteoutWitness);
                foreach (var entry in _log) if (entry.cursor > since) p.newEntries.Add(entry.text);
                float sum = 0f;
                foreach (var ms in _frames)
                {
                    if (ms <= 0) continue;
                    p.frameCount++; sum += ms;
                    if (ms > p.worstFrameMs) p.worstFrameMs = ms;
                    if (ms > 33.4f) p.over33++;
                    if (ms > 50f) p.over50++;
                }
                if (p.frameCount > 0) p.avgFrameMs = sum / p.frameCount;

                if (_positions.Count >= 2)
                {
                    var first = _positions[0];
                    var last = _positions[_positions.Count - 1];
                    float pathLen = 0f;
                    for (int i = 1; i < _positions.Count; i++)
                        pathLen += _positions[i].SegmentPathLen;
                    float ndx = last.X - first.X, ndy = last.Y - first.Y, ndz = last.Z - first.Z;
                    p.stuckWindowSeconds = (float)Math.Max(0.0, last.Time - first.Time);
                    p.stuckNetDisplacement = (float)Math.Sqrt(ndx * ndx + ndy * ndy + ndz * ndz);
                    p.stuckPathLength = pathLen;
                }

                return JsonUtility.ToJson(p);
            }
        }
    }
}
