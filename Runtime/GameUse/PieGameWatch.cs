using System;
using System.Collections.Generic;
using UnityEngine;

namespace Pie.GameUse
{
    /// <summary>Optional, lease-scoped log/frame observation. Reading an idle
    /// watch never creates a Unity object, subscribes to logs or allocates a sampler.</summary>
    public static class PieGameWatch
    {
        private const int MaxEntries = 256;
        private const string Empty = "{\"logCursor\":0,\"errorCount\":0,\"warningCount\":0,\"newEntries\":[],\"frameCount\":0,\"avgFrameMs\":0,\"worstFrameMs\":0,\"over33\":0,\"over50\":0}";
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

        internal static void Stop()
        {
            var driver = _driver;
            _driver = null;
            if (!driver) return;
            driver.enabled = false; // unsubscribe now; Destroy is end-of-frame
            UnityEngine.Object.Destroy(driver.gameObject);
        }

        [Serializable]
        private sealed class Payload
        {
            public int logCursor, frameCount, over33, over50;
            public long errorCount, warningCount;
            public float avgFrameMs, worstFrameMs;
            public List<string> newEntries = new List<string>();
        }

        [DefaultExecutionOrder(-999)]
        private sealed class PieGameWatchDriver : MonoBehaviour
        {
            private readonly Queue<(int cursor, string text)> _log = new Queue<(int, string)>();
            private readonly float[] _frames = new float[600];
            private int _logCursor, _frameCursor;
            private long _errors, _warnings;

            private void OnEnable() => Application.logMessageReceived += OnLog;
            private void OnDisable() => Application.logMessageReceived -= OnLog;
            private void Update()
            {
                _frames[_frameCursor] = Mathf.Max(0f, Time.unscaledDeltaTime * 1000f);
                _frameCursor = (_frameCursor + 1) % _frames.Length;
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
            internal void ResetSamples()
            {
                _log.Clear(); Array.Clear(_frames, 0, _frames.Length);
                _logCursor = _frameCursor = 0; _errors = _warnings = 0;
            }
            internal string Collect(int since)
            {
                var p = new Payload { logCursor = _logCursor, errorCount = _errors, warningCount = _warnings };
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
                return JsonUtility.ToJson(p);
            }
        }
    }
}
