// Runtime/PieBridge.Tick.cs
// Partial of PieBridge: C#<->JS message dispatch, disposal, per-frame Tick,
// SSE/file push pumps, JSON helpers, and PieBridgeRuntimePump.

using System;
using UnityEngine;
using static Pie.PieTickPerformanceMonitor;

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Pie
{
    public partial class PieBridge
    {
        /// <summary>Send a message to the JS Agent. action = "send_message", jsonData = "{\"content\":\"...\"}"</summary>
        public bool SendToJs(string action, string jsonData)
        {
            if (_jsEnv == null || _isDisposed)
            {
                PieDiagnostics.Warning("[PieBridge.SendToJs] Not initialized");
                return false;
            }

            try
            {
                var normalizedJson = NormalizeMessageJson(jsonData);
                if (normalizedJson == null)
                {
                    PieDiagnostics.Error("[PieBridge.SendToJs] BRIDGE_INVALID_JSON: payload is not valid JSON");
                    return false;
                }
                if (_jsHandleCSharpMessage == null)
                {
                    PieDiagnostics.Error("[PieBridge.SendToJs] handleCSharpMessage delegate is not bound");
                    return false;
                }

                _jsHandleCSharpMessage(action ?? "", normalizedJson);
                return true;
            }
            catch (Exception ex)
            {
                PieDiagnostics.Error($"[PieBridge.SendToJs] Error: {ex.Message}");
                return false;
            }
            finally
            {
                CompleteDeferredDisposeIfSafe();
            }
        }

        /// <summary>Called by JS pieBridge.sendToUnity(event, json) — dispatches OnJsEvent or runtime agent/decider events.</summary>
        public void ReceiveFromJs(string eventName, string json)
        {
            _jsCallbackDepth++;
            try
            {
                if (string.Equals(eventName, "runtime_agent_event", StringComparison.Ordinal))
                {
                    DispatchRuntimeAgentEvent(json);
                    return;
                }
                if (string.Equals(eventName, "runtime_decider_event", StringComparison.Ordinal))
                {
                    DispatchRuntimeDeciderEvent(json);
                    return;
                }
                OnJsEvent?.Invoke(eventName, json);
            }
            finally
            {
                _jsCallbackDepth--;
            }
        }

        private void DispatchRuntimeDeciderEvent(string json)
        {
            if (_isDisposed || string.IsNullOrWhiteSpace(json)) return;
            PieDecider.RuntimeDeciderEventPayload ev;
            try
            {
                ev = JsonUtility.FromJson<PieDecider.RuntimeDeciderEventPayload>(json);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieBridge] Failed to parse runtime_decider_event: {ex.Message}");
                return;
            }
            if (ev == null || string.IsNullOrEmpty(ev.deciderId)) return;
            if (!string.IsNullOrEmpty(ev.bridgeId)
                && !string.Equals(ev.bridgeId, BridgeId, StringComparison.Ordinal))
            {
                return;
            }

            PieDecider target;
            lock (_runtimeDecidersLock)
            {
                _runtimeDeciders.TryGetValue(ev.deciderId, out target);
            }
            target?.HandleEvent(ev);
        }

        private void DispatchRuntimeAgentEvent(string json)
        {
            if (_isDisposed || string.IsNullOrWhiteSpace(json)) return;
            PieAgent.RuntimeAgentEventPayload ev;
            try
            {
                ev = JsonUtility.FromJson<PieAgent.RuntimeAgentEventPayload>(json);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieBridge] Failed to parse runtime_agent_event: {ex.Message}");
                return;
            }
            if (ev == null || string.IsNullOrEmpty(ev.agentId)) return;
            if (!string.IsNullOrEmpty(ev.bridgeId)
                && !string.Equals(ev.bridgeId, BridgeId, StringComparison.Ordinal))
            {
                return;
            }

            PieAgent target;
            lock (_runtimeAgentsLock)
            {
                _runtimeAgents.TryGetValue(ev.agentId, out target);
            }
            target?.HandleEvent(ev);
        }

        public string InvokeUnityScriptHost(string method, string argsJson)
        {
            if (_jsEnv == null || _isDisposed)
                throw new InvalidOperationException("PieBridge is not initialized.");

            RefreshUnityScriptHostReady();
            if (!_isUnityScriptHostReady || _jsScriptHostInvoke == null)
                throw new InvalidOperationException("Unity script host is not ready.");
            return _jsScriptHostInvoke(method ?? "", argsJson ?? "{}");
        }

        public string InvokeRuntimeHostCapability(string capabilityName, string argsJson)
        {
            if (_jsEnv == null || _isDisposed)
                throw new InvalidOperationException("PieBridge is not initialized.");

            RefreshRuntimeHostBridgeReady();
            if (!_isRuntimeHostBridgeReady || _jsRuntimeHostInvoke == null)
                throw new InvalidOperationException("Runtime host bridge is not ready.");
            return _jsRuntimeHostInvoke(capabilityName ?? "", argsJson ?? "{}");
        }

        public string InvokeTypeScriptCompiler(string requestJson)
        {
            if (_jsEnv == null || _isDisposed)
                throw new InvalidOperationException("PieBridge is not initialized.");

            EnsureTypeScriptCompilerLoaded();
            if (_jsTypeScriptCompile == null)
                throw new Exception("Runtime TypeScript compiler delegate is not bound.");
            return _jsTypeScriptCompile(requestJson ?? "{}");
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            if (_jsCallbackDepth > 0)
            {
                // Defer JsEnv teardown until the active JS->C# callback frame unwinds.
                _deferredDisposePending = true;
                return;
            }
            _deferredDisposePending = false;
            _deferredSharedDispose = false;
            _isDisposed = true;
            var wasInitialized = _isInitialized;
            var wasOwner = Instance == this;
            var remaining = wasInitialized ? System.Threading.Interlocked.Decrement(ref _activeBridgeCount) : System.Threading.Volatile.Read(ref _activeBridgeCount);
            TickPerformance.Dispose();

#if UNITY_EDITOR
            if (_editorUpdateSubscribed)
            {
                EditorApplication.update -= Tick;
                _editorUpdateSubscribed = false;
            }
#endif

            // Only cancel process-global transport/file work when this bridge is
            // the active owner or the last live bridge — never let a background
            // Chat teardown abort an active PieRunner's in-flight requests.
            if (wasOwner || remaining <= 0)
            {
                PieHttpBridge.CancelAllRequests();
                PieWebSocketBridge.CancelAll();
                PieFileBridge.CancelAllRequests();
            }

            DisposeAllRuntimeDeciders();
            DisposeAllRuntimeAgents();
            DestroyJsEnvironment();

            UnregisterRuntimeAgentToolBridge();
            UnregisterTickPerformanceRpc();
            if (_sharedBridge == this)
            {
                _sharedBridge = null;
                _sharedLeaseCount = 0;
                _sharedCallerTickDrivers = 0;
                DetachAndDestroySharedPump();
            }
            if (Instance == this) Instance = null;
            PieDiagnostics.Info("[PieBridge] Disposed");
        }

        /// <summary>
        /// Default-off Tick aggregates and Runner native-frame evidence. Toggled
        /// and read through PieDevRpc (perf.* registered by this bridge).
        /// Disabled probes do not read timing, GC, frame or profiler counters.
        /// </summary>
        public PieTickPerformanceMonitor TickPerformance { get; } = new PieTickPerformanceMonitor();

        private void CompleteDeferredDisposeIfSafe()
        {
            if (_isDisposed || !_deferredDisposePending || _jsCallbackDepth > 0) return;
            _deferredDisposePending = false;
            var shared = _deferredSharedDispose;
            _deferredSharedDispose = false;
            if (shared)
            {
                if (ReferenceEquals(_sharedBridge, this) && _sharedLeaseCount <= 0)
                    DisposeShared();
                return;
            }
            Dispose();
        }

        /// <summary>Drive JS microtasks and SSE delivery from a host update loop.</summary>
        public void Tick()
        {
            if (_isDisposed || _jsEnv == null) return;

            try
            {
                DrainMainThreadActions();
                if (_isDisposed || _deferredDisposePending) return;
                TickPerformance.BeginTick();
                // Pump Unity-backed async bridges before ticking JS so queued data
                // is visible to the same frame's microtasks and event handlers.
                // Segment probes use timestamp Begin/End pairs instead of
                // Action allocation per frame (method-group conversions are not
                // cached on Unity's C# 9 compiler). EndSegment/EndTick run in
                // finally so a throwing segment still closes its measurement —
                // an expensive failing frame must not vanish from the report.
                try
                {
                    TickPerformance.BeginSegment(SegmentPump);
                    PieHttpBridge.PumpActiveRequests();
                }
                finally { TickPerformance.EndSegment(); }
                if (_isDisposed || _deferredDisposePending) return;
                try
                {
                    TickPerformance.BeginSegment(SegmentSse);
                    PushSSEData();
                }
                finally { TickPerformance.EndSegment(); }
                if (_isDisposed || _deferredDisposePending) return;
                try
                {
                    TickPerformance.BeginSegment(SegmentFile);
                    PushFileData();
                }
                finally { TickPerformance.EndSegment(); }
                if (_isDisposed || _deferredDisposePending) return;
                try
                {
                    TickPerformance.BeginSegment(SegmentHost);
                    _jsScriptHostTick?.Invoke();
                }
                finally { TickPerformance.EndSegment(); }
                if (_isDisposed || _deferredDisposePending) return;
                try
                {
                    TickPerformance.BeginSegment(SegmentReady);
                    RefreshBridgeReadiness();
                }
                finally { TickPerformance.EndSegment(); }
                if (_isDisposed || _deferredDisposePending) return;
                try
                {
                    TickPerformance.BeginSegment(SegmentJs);
                    _jsEnv.Tick();
                }
                finally { TickPerformance.EndSegment(); }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Error($"[PieBridge.Tick] {ex.Message}");
            }
            finally
            {
                TickPerformance.EndTick();
                CompleteDeferredDisposeIfSafe();
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // SSE / File Push
        // ─────────────────────────────────────────────────────────────────────

        private const int MAX_LINES_PER_FRAME = 3;

        // SSE pump time budget: per-frame wall-clock cap for pushing SSE lines
        // into JS. The line-count floor (MAX_LINES_PER_FRAME) guarantees
        // forward progress on fast machines; the time cap keeps a single
        // frame from overrunning when individual lines are huge (a chunked
        // tool-call payload can be tens of KB) or the JS handlers are slow —
        // the fixed line count had no answer for either.
        // Expressed in Stopwatch ticks (NOT TimeSpan ticks: 1 Stopwatch tick
        // is 1/Stopwatch.Frequency seconds, which only equals 100ns on hosts
        // where Frequency happens to be 10MHz).
        private static readonly long SsePushBudgetTicks = (long)(2.0 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        private readonly System.Diagnostics.Stopwatch _ssePushWatch = new System.Diagnostics.Stopwatch();

        /// <summary>
        /// SSE/file push handlers are installed by the JS HTTP/file client, which
        /// can happen after env boot. Bind lazily: a C#-side request can only
        /// originate from that same JS client, so by the time anything is queued
        /// the handlers exist and stay bound for the rest of the env lifetime.
        /// </summary>
        private void EnsureSseDelegatesBound()
        {
            if (_jsSSEPush != null && _jsSSEStatus != null)
                return;

            try
            {
                _jsSSEPush = _jsEnv.Eval<Action<int, string>>(
                    "(function(){return typeof globalThis._pieSSEPush==='function'" +
                    "?function(id,line){globalThis._pieSSEPush(id,line);}:null;})()");
                _jsSSEStatus = _jsEnv.Eval<Action<int, int, string>>(
                    "(function(){return typeof globalThis._pieSSEStatus==='function'" +
                    "?function(id,st,err){globalThis._pieSSEStatus(id,st,err);}:null;})()");
                _jsSSETerminal = _jsEnv.Eval<Action<int, string>>(
                    "(function(){return typeof globalThis._pieSSETerminal==='function'" +
                    "?function(id,err){globalThis._pieSSETerminal(id,err);}:null;})()");
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieBridge] SSE delegate binding failed: {ex.Message}");
            }
        }

        private void EnsureFileDelegateBound()
        {
            if (_jsFileComplete != null)
                return;

            try
            {
                _jsFileComplete = _jsEnv.Eval<Action<int, string, string>>(
                    "(function(){return typeof globalThis._pieFileComplete==='function'" +
                    "?function(id,res,err){globalThis._pieFileComplete(id,res,err);}:null;})()");
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieBridge] File delegate binding failed: {ex.Message}");
            }
        }

        private void PushSSEData()
        {
            // Only the active owning bridge pumps global HTTP completions so an
            // overlapping Editor Chat bridge cannot steal SSE chunks belonging
            // to an active PieRunner (or vice versa).
            if (Instance != this)
                return;
            // One aggregate budget for the whole frame across every active
            // request — restarting per request would give N streams N fresh
            // budgets in one frame. Restarted once per pump (per frame) so
            // every request's pushes this frame accumulate against it.
            _ssePushWatch.Restart();
            var budgetExhausted = false;
            foreach (var reqId in PieHttpBridge.GetActiveRequestIds())
            {
                EnsureSseDelegatesBound();
                if (_jsSSEPush == null || _jsSSEStatus == null)
                    return; // Nothing marked pushed; delivery resumes once JS installs the handlers.

                var status = PieHttpBridge.GetStatus(reqId);
                if (status != -1 && !PieHttpBridge.IsStatusPushed(reqId))
                {
                    PieHttpBridge.MarkStatusPushed(reqId);
                    // A successful response can complete (and fail) before this
                    // frame pumps it. Do not smuggle that body-read failure through
                    // the response-header event; the terminal event must follow all
                    // queued SSE lines so protocol markers such as [DONE] win.
                    var error = status >= 200 && status < 300
                        ? null
                        : ClipErrorForJs(PieHttpBridge.GetError(reqId));
                    _jsSSEStatus(reqId, status, error);
                    return;
                }

                int pushed = 0;
                while (pushed < MAX_LINES_PER_FRAME)
                {
                    if (budgetExhausted && pushed > 0) break;
                    if (!PieHttpBridge.TryPollLine(reqId, out var line))
                        break;

                    if (line == null)
                        break;

                    _jsSSEPush(reqId, line);
                    pushed++;

                    // Budget check AFTER each push: the JS handler's own cost
                    // counts toward the frame. Each request keeps a one-line
                    // anti-starvation floor even after the aggregate budget is
                    // spent (round-robin by queue order); past that, remaining
                    // lines wait for the next frame.
                    if (_ssePushWatch.ElapsedTicks >= SsePushBudgetTicks)
                        budgetExhausted = true;
                }

                if (PieHttpBridge.TryGetTerminal(reqId, out var terminalError))
                {
                    if (_jsSSETerminal != null)
                        _jsSSETerminal(reqId, ClipErrorForJs(terminalError));
                    else
                        _jsSSEPush(reqId, null);
                    PieHttpBridge.MarkTerminalPushed(reqId);
                }
            }
        }

        /// <summary>
        /// Error strings cross into JS as delegate arguments: marshaling a
        /// runaway error body (bounded at 1 MiB upstream) costs tens of ms on
        /// the main thread — measured as the entire 78–96ms per-turn spike.
        /// JS only parses retry-after hints and renders a short message, so a
        /// small window is plenty; the full text stays in state.Error for logs.
        /// </summary>
        private const int MaxErrorCharsToJs = 8 * 1024;

        private static string ClipErrorForJs(string error)
        {
            if (string.IsNullOrEmpty(error) || error.Length <= MaxErrorCharsToJs)
                return error;
            return error.Substring(0, MaxErrorCharsToJs) + $"...[clipped {error.Length - MaxErrorCharsToJs} chars]";
        }

        private void PushFileData()
        {
            if (Instance != this)
                return;
            foreach (var reqId in PieFileBridge.GetActiveRequestIds())
            {
                EnsureFileDelegateBound();
                if (_jsFileComplete == null)
                    return; // Nothing marked pushed; delivery resumes once JS installs the handler.

                if (!PieFileBridge.IsRequestComplete(reqId) || PieFileBridge.IsResultPushed(reqId))
                    continue;

                PieFileBridge.MarkResultPushed(reqId);
                var error = PieFileBridge.GetRequestError(reqId);
                var resultJson = PieFileBridge.GetRequestResultJson(reqId);
                _jsFileComplete(reqId, resultJson, error);
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>Produce a JSON string literal including surrounding quotes.</summary>
        private static string JsonString(string value)
        {
            if (value == null) return "null";
            return "\"" + value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t")
                + "\"";
        }

        /// <summary>
        /// Cheap syntactic gate only. Deep JSON validity is enforced by the JS
        /// shim's JSON.parse: delegate calls marshal the payload as a plain
        /// string argument, so malformed JSON can no longer corrupt generated
        /// Eval source — the reason the old code paid an extra JS roundtrip per
        /// message to pre-validate.
        /// </summary>
        private string NormalizeMessageJson(string value)
        {
            var trimmed = string.IsNullOrWhiteSpace(value) ? "{}" : value.Trim();
            return LooksLikeJsonValue(trimmed) ? trimmed : null;
        }

        private static bool LooksLikeJsonValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            var first = value[0];
            return first == '{'
                || first == '['
                || first == '"'
                || first == '-'
                || (first >= '0' && first <= '9')
                || value == "true"
                || value == "false"
                || value == "null";
        }
    }

    internal sealed class PieBridgeRuntimePump : MonoBehaviour
    {
        private PieBridge _bridge;

        public void Attach(PieBridge bridge)
        {
            _bridge = bridge;
        }

        public void Detach()
        {
            _bridge = null;
        }

        private void Update()
        {
            if (_bridge != null && _bridge.IsInitialized)
                _bridge.Tick();
        }

        private void OnApplicationQuit()
        {
            PieBridge.DisposeShared();
        }

        private void OnDestroy()
        {
            var bridge = _bridge;
            _bridge = null;
            if (bridge != null && bridge.IsInitialized)
                PieBridge.DisposeShared();
        }
    }
}
