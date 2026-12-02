// Runtime/PieBridge.cs
// Manages the PuerTS V8 JsEnv lifecycle and the C#<->JS message channel.
//
// Lifecycle:
//   1. Initialize() — load core.bytes, create JsEnv (BackendType.V8), inject pieBridge, execute JS
//   2. EditorApplication.update drives JsEnv.Tick() for Promise resolution
//   3. SendToJs(action, json) — call JS pie.handleCSharpMessage(action, data)
//   4. ReceiveFromJs(event, json) — called by JS via pieBridge.sendToUnity(...)
//   5. Dispose() — cleanup JsEnv
//
// Hot channels are cached JS delegates, not string Eval: every interpolated
// Eval payload is unique source that V8 must parse again (SendToJs, every SSE
// line, every file completion), and string Eval forced a hand-rolled escaping
// helper. Delegates parse once at bind time and marshal arguments natively.
// Delegate bodies re-resolve their target through globalThis on each call so a
// JS-side reinstall of a host object cannot leave a stale closure behind.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;
using Puerts;
using static Pie.PieTickPerformanceMonitor;

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Pie
{
    public class PieBridge : IDisposable, IPieAgentHost, IPieDeciderHost
    {
        private JsEnv _jsEnv;
        private bool _isInitialized = false;
        private bool _isDisposed = false;
        private string _lastError = null;
        // Snapshot of the inject-time project root and settings so the JS
        // bridge getters can recompute search paths / file-tool roots live
        // (settings edits and play-mode transitions must not require a bridge
        // re-initialization to take effect). Static: pieBridge getters run
        // during Initialize, before the Instance singleton is assigned.
        private static string _injectedProjectRoot = null;
        private static PieSettings _injectedSettings = null;
        private bool _isUnityScriptHostReady = false;
        private bool _isRuntimeHostBridgeReady = false;
        private bool _isRuntimeBridgeReady = false;
        private bool _isRuntimeAgentsReady = false;
        private bool _isRuntimeDecidersReady = false;
        private bool _isTypeScriptCompilerReady = false;
        private int _ownerThreadId = -1;

        // Cached JS delegates (bound once per env lifetime; see file header).
        private Action<string, string> _jsHandleCSharpMessage;
        private Func<string, string, string> _jsScriptHostInvoke;
        private Action _jsScriptHostTick;
        private Func<string, string, string> _jsRuntimeHostInvoke;
        private Func<string, string, string> _jsRuntimeAgentsInvoke;
        private Func<string, string, string> _jsRuntimeDecidersInvoke;
        private Func<string, string> _jsTypeScriptCompile;
        private Action<int, string> _jsSSEPush;
        private Action<int, int, string> _jsSSEStatus;
        private Action<int, string> _jsSSETerminal;
        private Action<int, string, string> _jsFileComplete;

        private readonly object _runtimeAgentsLock = new object();
        private readonly Dictionary<string, PieAgent> _runtimeAgents =
            new Dictionary<string, PieAgent>(StringComparer.Ordinal);
        private readonly object _runtimeDecidersLock = new object();
        private readonly Dictionary<string, PieDecider> _runtimeDeciders =
            new Dictionary<string, PieDecider>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();

        /// <summary>Fired when JS calls pieBridge.sendToUnity(event, jsonData).</summary>
        public event Action<string, string> OnJsEvent;

        public bool IsInitialized => _isInitialized && !_isDisposed && _jsEnv != null;
        public bool IsUnityScriptHostReady => IsInitialized && _isUnityScriptHostReady;
        public bool IsRuntimeHostBridgeReady => IsInitialized && _isRuntimeHostBridgeReady;
        public bool IsRuntimeBridgeReady => IsInitialized && _isRuntimeBridgeReady;
        public bool IsRuntimeAgentsReady => IsInitialized && _isRuntimeAgentsReady;
        public bool IsRuntimeDecidersReady => IsInitialized && _isRuntimeDecidersReady;
        public int OwnerThreadId => _ownerThreadId;
        public bool IsTypeScriptCompilerReady => IsInitialized && _isTypeScriptCompilerReady;
        public string LastError => _lastError;
        // PuerTS 2.2.2 uses the stable JsEnv + BackendType.V8 path here.
        // pie-unity relies on cooperative script step guards instead of native
        // V8 termination, which is not a product-level safety boundary.
        public bool IsScriptStepTerminationAvailable => false;

        // Singleton so JS can call back via CS.Pie.PieBridge.Instance
        public static PieBridge Instance { get; private set; }
        public static string LastInitializationError { get; private set; }
        public string BridgeId { get; } = Guid.NewGuid().ToString("N");
        private static int _activeBridgeCount;
        private static PieBridge _sharedBridge;
        private static int _sharedLeaseCount;
        private static int _sharedCallerTickDrivers;
        private static PieBridgeRuntimePump _sharedPump;
#if UNITY_EDITOR
        private static bool _editorSharedHooksRegistered;
#endif
        private bool _useEditorUpdate;
        private bool _editorUpdateSubscribed;
        private int _jsCallbackDepth;
        private bool _deferredDisposePending;
        private bool _deferredSharedDispose;

        public PieBridge(bool useEditorUpdate = true)
        {
            _useEditorUpdate = useEditorUpdate;
        }
        private static string _editorConfirmationPolicy = "allow";
        // Editor Chat confirmation posture when no scene PieRunner.ActiveRunner overrides it.
        // Normalizes valid values; invalid explicit values fail conservatively to "confirm".
        public static string EditorConfirmationPolicy
        {
            get => _editorConfirmationPolicy;
            set => _editorConfirmationPolicy = NormalizeEditorConfirmationPolicy(value);
        }

        public static string NormalizeEditorConfirmationPolicy(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "allow";
            var normalized = raw.Trim().ToLowerInvariant();
            if (normalized == "allow" || normalized == "confirm" || normalized == "deny") return normalized;
            return "confirm";
        }

        // ─────────────────────────────────────────────────────────────────────
        // Public API
        // ─────────────────────────────────────────────────────────────────────

        public bool Initialize(string projectRoot = null, PieSettings settings = null)
        {
            if (_isDisposed)
                throw new ObjectDisposedException(nameof(PieBridge), "PieBridge instances are single-use and cannot be reinitialized after Dispose.");
            if (_isInitialized)
                return true;

            try
            {
                LastInitializationError = "";
                PieDiagnostics.Verbose("Loading bundled Pie runtime...");
                var jsContent = LoadCoreJs();
                if (string.IsNullOrEmpty(jsContent))
                    throw new Exception("Failed to load bundled Pie runtime from Resources/pie/core.bytes.");

                CreateJsEnvironment(jsContent, projectRoot, settings);

#if UNITY_EDITOR
                if (_useEditorUpdate)
                {
                    EditorApplication.update += Tick;
                    _editorUpdateSubscribed = true;
                }
                EnsureEditorSharedCleanupHooks();
#endif

                _isInitialized = true;
                System.Threading.Interlocked.Increment(ref _activeBridgeCount);
                Instance = this;
                RegisterTickPerformanceRpc();
                RegisterRuntimeAgentToolBridge();

                PieDiagnostics.Info($"PieBridge ready (V8, core.bytes {jsContent.Length} chars)");
                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                LastInitializationError = ex.Message;
                PieDiagnostics.Error($"PieBridge init failed: {ex.Message}\n{ex.StackTrace}");

                DestroyJsEnvironment();
                return false;
            }
        }

        /// <summary>
        /// Return the active initialized PieBridge (reusing the shared bridge when
        /// already live) or lazily create a headless shared PieBridge so DevRpc
        /// script tasks and standalone callers work without opening PieChatWindow.
        /// Note: callers that hold long-lived resources on the shared bridge (such as
        /// PieAgent, PieChatWindow, and PieRunner) should use AcquireShared/ReleaseShared
        /// so no single consumer's teardown destroys another consumer's live agents.
        /// </summary>
        public static PieBridge EnsureShared(string projectRoot = null, PieSettings settings = null)
        {
            if (_sharedBridge != null && _sharedBridge.IsInitialized)
                return _sharedBridge;

            if (Instance != null && Instance.IsInitialized)
                return Instance;

            var useEditorUpdate = false;
#if UNITY_EDITOR
            useEditorUpdate = !Application.isPlaying;
            EnsureEditorSharedCleanupHooks();
#endif
            var bridge = new PieBridge(useEditorUpdate: useEditorUpdate);
            if (!bridge.Initialize(projectRoot, settings))
            {
                bridge.Dispose();
                return null;
            }

            _sharedBridge = bridge;
            _sharedLeaseCount = 0;
            _sharedCallerTickDrivers = 0;
            SyncSharedPumpState();
            return bridge;
        }

        /// <summary>
        /// Acquire a counted lease on the shared PieBridge. Multiple consumers
        /// (PieChatWindow, PieRunner, and independent PieAgent instances) share one
        /// V8 JsEnv; releasing one lease never disposes the bridge while other leases
        /// remain active. Pass drivenByCallerUpdate:true when the caller pumps Tick()
        /// from its own MonoBehaviour.Update loop (e.g. PieRunner).
        /// </summary>
        public static PieBridge AcquireShared(
            string projectRoot = null,
            PieSettings settings = null,
            bool drivenByCallerUpdate = false)
        {
            var bridge = EnsureShared(projectRoot, settings);
            if (bridge == null || !bridge.IsInitialized)
                return null;

            if (_sharedBridge == null || !_sharedBridge.IsInitialized)
                _sharedBridge = bridge;

            if (ReferenceEquals(bridge, _sharedBridge))
            {
                bridge._deferredDisposePending = false;
                bridge._deferredSharedDispose = false;
                _sharedLeaseCount++;
                if (drivenByCallerUpdate)
                    _sharedCallerTickDrivers++;
                SyncSharedPumpState();
            }
            return bridge;
        }

        /// <summary>
        /// Release a lease previously obtained from AcquireShared. Disposes the
        /// shared bridge only when the final lease is released; otherwise transfers
        /// Tick pumping cleanly back to the shared pump/EditorApplication.update.
        /// </summary>
        public static void ReleaseShared(PieBridge bridge, bool wasDrivenByCallerUpdate = false)
        {
            if (bridge == null) return;
            if (!ReferenceEquals(bridge, _sharedBridge))
            {
                if (!bridge._isDisposed)
                    bridge.Dispose();
                return;
            }

            if (wasDrivenByCallerUpdate && _sharedCallerTickDrivers > 0)
                _sharedCallerTickDrivers--;
            if (_sharedLeaseCount > 0)
                _sharedLeaseCount--;

            if (_sharedLeaseCount <= 0)
            {
                DisposeShared();
                return;
            }

            SyncSharedPumpState();
        }

        /// <summary>
        /// Notify the shared bridge when a caller-driven ticker (e.g. PieRunner)
        /// pauses or resumes its MonoBehaviour.Update loop (OnDisable / OnEnable)
        /// so surviving PieAgents keep ticking without double-ticking.
        /// </summary>
        public static void SetCallerTickActive(PieBridge bridge, bool active)
        {
            if (bridge == null || !ReferenceEquals(bridge, _sharedBridge) || bridge._isDisposed)
                return;
            if (active)
                _sharedCallerTickDrivers++;
            else if (_sharedCallerTickDrivers > 0)
                _sharedCallerTickDrivers--;
            SyncSharedPumpState();
        }

        private static void SyncSharedPumpState()
        {
            var bridge = _sharedBridge;
            if (bridge == null || !bridge.IsInitialized)
            {
                DetachAndDestroySharedPump();
                return;
            }

            var needsInternalPump = _sharedCallerTickDrivers <= 0;
#if UNITY_EDITOR
            var isEditMode = !Application.isPlaying;
            if (isEditMode)
            {
                DetachAndDestroySharedPump();
                bridge.SetEditorUpdateEnabled(needsInternalPump);
                return;
            }
            bridge.SetEditorUpdateEnabled(false);
#endif
            if (needsInternalPump)
                AttachSharedRuntimePump(bridge);
            else
                DetachAndDestroySharedPump();
        }

        private void SetEditorUpdateEnabled(bool enabled)
        {
#if UNITY_EDITOR
            _useEditorUpdate = enabled;
            if (enabled && !_editorUpdateSubscribed && !_isDisposed)
            {
                EditorApplication.update += Tick;
                _editorUpdateSubscribed = true;
            }
            else if (!enabled && _editorUpdateSubscribed)
            {
                EditorApplication.update -= Tick;
                _editorUpdateSubscribed = false;
            }
#endif
        }

        private static void DetachAndDestroySharedPump()
        {
            var pump = _sharedPump;
            _sharedPump = null;
            if (pump == null) return;
            pump.Detach();
            try
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(pump.gameObject);
                else UnityEngine.Object.DestroyImmediate(pump.gameObject);
            }
            catch { /* ignore during teardown */ }
        }

        public static void DisposeShared()
        {
            var bridge = _sharedBridge;
            if (bridge != null && !bridge._isDisposed && bridge._jsCallbackDepth > 0)
            {
                // Never destroy JsEnv while a JS->C# callback frame (e.g. PieAgent.OnTurnEnd)
                // is still on the native V8 stack. Defer until the outermost JS call returns.
                bridge._deferredDisposePending = true;
                bridge._deferredSharedDispose = true;
                return;
            }

            DetachAndDestroySharedPump();
            _sharedLeaseCount = 0;
            _sharedCallerTickDrivers = 0;

            _sharedBridge = null;
            if (bridge != null && !bridge._isDisposed)
            {
                try { bridge.Dispose(); } catch { /* ignore during teardown */ }
            }
        }

        private static void AttachSharedRuntimePump(PieBridge bridge)
        {
            if (bridge == null) return;
            try
            {
                if (_sharedPump == null)
                {
                    var go = new GameObject("[PieBridgePump]");
                    go.hideFlags = HideFlags.HideAndDontSave;
                    if (Application.isPlaying)
                        UnityEngine.Object.DontDestroyOnLoad(go);
                    _sharedPump = go.AddComponent<PieBridgeRuntimePump>();
                }
                _sharedPump.Attach(bridge);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieBridge] Failed to attach shared runtime pump: {ex.Message}");
            }
        }

#if UNITY_EDITOR
        private static void EnsureEditorSharedCleanupHooks()
        {
            if (_editorSharedHooksRegistered) return;
            _editorSharedHooksRegistered = true;
            AssemblyReloadEvents.beforeAssemblyReload += DisposeShared;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.ExitingPlayMode)
                    DisposeShared();
            };
        }
#endif

        /// <summary>Create an independent reusable PieAgent hosted on this bridge.</summary>
        public PieAgent CreateAgent(PieAgentOptions options = null)
        {
            if (PieBridge.Instance != this)
                throw new InvalidOperationException("Cannot create PieAgent on a non-active PieBridge instance.");
            return PieAgent.CreateWithHost(options, this);
        }

        public PieDecider CreateDecider(PieDeciderOptions options = null)
        {
            if (PieBridge.Instance != this)
                throw new InvalidOperationException("Cannot create PieDecider on a non-active PieBridge instance.");
            return PieDecider.CreateWithHost(options, this);
        }

        private void RegisterRuntimeAgentToolBridge()
        {
            var owner = this;
            PieHostBridge.Register("pie.runtime_agent.tool", argsJson =>
            {
                if (PieBridge.Instance != owner || owner._isDisposed)
                    return "{\"ok\":false,\"error\":\"Runtime agent bridge is no longer active.\"}";

                var payload = JsonUtility.FromJson<PieAgent.RuntimeAgentToolInvokePayload>(argsJson ?? "{}")
                    ?? new PieAgent.RuntimeAgentToolInvokePayload();
                if (!string.IsNullOrEmpty(payload.bridgeId)
                    && !string.Equals(payload.bridgeId, owner.BridgeId, StringComparison.Ordinal))
                {
                    return "{\"ok\":false,\"error\":\"Stale bridge tool invocation ignored.\"}";
                }
                PieAgent target;
                lock (owner._runtimeAgentsLock)
                {
                    owner._runtimeAgents.TryGetValue(payload.agentId ?? "", out target);
                }
                if (target == null)
                    return "{\"ok\":false,\"error\":" + PieAgent.Quote("Runtime agent not registered: " + (payload.agentId ?? "")) + "}";

                return owner.InvokeHostToolCallbackSafe(target, payload.invocationId, payload.toolCallId, payload.toolName, payload.argsJson);
            });
        }

        private string InvokeHostToolCallbackSafe(
            PieAgent target,
            string invocationId,
            string toolCallId,
            string toolName,
            string argsJson)
        {
            _jsCallbackDepth++;
            try
            {
                return target.HandleHostToolInvoke(invocationId, toolCallId, toolName, argsJson);
            }
            finally
            {
                _jsCallbackDepth--;
            }
        }

        private void UnregisterRuntimeAgentToolBridge()
        {
            if (PieBridge.Instance != this) return;
            PieHostBridge.Unregister("pie.runtime_agent.tool");
        }

        public void RegisterRuntimeAgent(PieAgent agent)
        {
            if (agent == null || string.IsNullOrEmpty(agent.AgentId)) return;
            lock (_runtimeAgentsLock)
            {
                _runtimeAgents[agent.AgentId] = agent;
            }
        }

        public void UnregisterRuntimeAgent(string agentId, PieAgent agent)
        {
            if (string.IsNullOrEmpty(agentId)) return;
            lock (_runtimeAgentsLock)
            {
                if (_runtimeAgents.TryGetValue(agentId, out var existing) && ReferenceEquals(existing, agent))
                    _runtimeAgents.Remove(agentId);
            }
        }

        public void EnqueueMainThread(Action action)
        {
            if (action == null || _isDisposed) return;
            _mainThreadActions.Enqueue(action);
        }

        private void DrainMainThreadActions()
        {
            var guard = 0;
            while (guard++ < 128 && _mainThreadActions.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { PieDiagnostics.Warning($"[PieBridge] Main-thread action failed: {ex.Message}"); }
            }
        }

        public string InvokeRuntimeAgents(string method, string argsJson)
        {
            if (_jsEnv == null || _isDisposed)
                throw new InvalidOperationException("PieBridge is not initialized.");
            if (PieBridge.Instance != this)
                throw new InvalidOperationException("PieBridge instance is no longer the active runtime owner.");

            RefreshRuntimeAgentsReady();
            if (!_isRuntimeAgentsReady || _jsRuntimeAgentsInvoke == null)
                throw new InvalidOperationException("Runtime agent manager is not ready.");
            try
            {
                return _jsRuntimeAgentsInvoke(method ?? "", argsJson ?? "{}");
            }
            finally
            {
                CompleteDeferredDisposeIfSafe();
            }
        }

        public void RegisterRuntimeDecider(PieDecider decider)
        {
            if (decider == null || string.IsNullOrEmpty(decider.DeciderId)) return;
            lock (_runtimeDecidersLock)
            {
                _runtimeDeciders[decider.DeciderId] = decider;
            }
        }

        public void UnregisterRuntimeDecider(string deciderId, PieDecider decider)
        {
            if (string.IsNullOrEmpty(deciderId)) return;
            lock (_runtimeDecidersLock)
            {
                if (_runtimeDeciders.TryGetValue(deciderId, out var existing) && ReferenceEquals(existing, decider))
                    _runtimeDeciders.Remove(deciderId);
            }
        }

        public string InvokeRuntimeDeciders(string method, string argsJson)
        {
            if (_ownerThreadId >= 0 && Thread.CurrentThread.ManagedThreadId != _ownerThreadId)
                throw new InvalidOperationException("PieBridge.InvokeRuntimeDeciders must be called on the Unity owner thread.");
            if (_jsEnv == null || _isDisposed)
                throw new InvalidOperationException("PieBridge is not initialized.");
            if (PieBridge.Instance != this)
                throw new InvalidOperationException("PieBridge instance is no longer the active runtime owner.");

            RefreshRuntimeDecidersReady();
            if (!_isRuntimeDecidersReady || _jsRuntimeDecidersInvoke == null)
                throw new InvalidOperationException("Runtime decider manager is not ready.");
            try
            {
                return _jsRuntimeDecidersInvoke(method ?? "", argsJson ?? "{}");
            }
            finally
            {
                CompleteDeferredDisposeIfSafe();
            }
        }

        private void DisposeAllRuntimeDeciders()
        {
            List<PieDecider> snapshot;
            lock (_runtimeDecidersLock)
            {
                snapshot = new List<PieDecider>(_runtimeDeciders.Values);
                _runtimeDeciders.Clear();
            }
            for (var i = 0; i < snapshot.Count; i++)
            {
                try { snapshot[i].NotifyBridgeDisposed(); } catch { /* ignore */ }
            }
            if (_jsEnv != null && _jsRuntimeDecidersInvoke != null)
            {
                try { _jsRuntimeDecidersInvoke("dispose_all", "{}"); } catch { /* ignore */ }
            }
        }

        private void DisposeAllRuntimeAgents()
        {
            List<PieAgent> snapshot;
            lock (_runtimeAgentsLock)
            {
                snapshot = new List<PieAgent>(_runtimeAgents.Values);
                _runtimeAgents.Clear();
            }
            for (var i = 0; i < snapshot.Count; i++)
            {
                try { snapshot[i].NotifyBridgeDisposed(); } catch { /* ignore */ }
            }
            if (_jsEnv != null && _jsRuntimeAgentsInvoke != null)
            {
                try { _jsRuntimeAgentsInvoke("dispose_all", "{}"); } catch { /* ignore */ }
            }
            while (_mainThreadActions.TryDequeue(out _)) { }
        }

        private void RegisterTickPerformanceRpc()
        {
            // Diagnostic surface for the Tick probes: same PieDevRpc channel the
            // chat window and runner already use, so editor tooling, the CLI,
            // and play-mode runners can all toggle/read probes on the live
            // bridge that owns the numbers. Handlers capture this instance and
            // unregister conditionally (owner check) so overlapping bridge
            // lifetimes (editor window + runner) cannot strip each other's
            // registrations: unregister only removes a handler if it is still
            // ours — PieDevRpc has no owner-aware removal, so we compare
            // through a per-bridge token consulted by the wrapper.
            var owner = this;
            PieDevRpc.Register("perf.set_enabled", argsJson =>
            {
                var payload = JsonUtility.FromJson<PerfTogglePayload>(argsJson ?? "{}") ?? new PerfTogglePayload();
                if (PieBridge.Instance != owner) return "{\"enabled\":false,\"stale\":true}";
                TickPerformance.SetEnabled(payload.enabled);
                return "{\"enabled\":" + (TickPerformance.IsEnabled ? "true" : "false") + "}";
            });
            PieDevRpc.Register("perf.get_report", _ =>
            {
                if (PieBridge.Instance != owner) return "{\"ticks\":0,\"stale\":true}";
                var report = TickPerformance.BuildReport();
                return string.IsNullOrEmpty(report) ? "{\"ticks\":0}" : report;
            });
            PieDevRpc.Register("perf.frames.get_report", _ =>
                PieBridge.Instance == owner ? TickPerformance.BuildFramesReport() : "{\"frames\":[],\"stale\":true}");
            PieDevRpc.Register("perf.frames.get_summary", _ =>
                PieBridge.Instance == owner ? TickPerformance.BuildFramesSummaryReport() : "{\"frames\":0,\"stale\":true}");
            PieDevRpc.Register("perf.reset", _ =>
            {
                if (PieBridge.Instance != owner) return "{}";
                TickPerformance.Reset();
                return "{}";
            });
        }

        private void UnregisterTickPerformanceRpc()
        {
            // Only the bridge that currently owns the global registrations
            // removes them: a stale bridge disposing after a newer bridge
            // initialized would otherwise strip the live registrations
            // (PieDevRpc.Unregister is unconditional).
            if (PieBridge.Instance != this) return;
            PieDevRpc.Unregister("perf.set_enabled");
            PieDevRpc.Unregister("perf.get_report");
            PieDevRpc.Unregister("perf.reset");
            PieDevRpc.Unregister("perf.frames.get_report");
            PieDevRpc.Unregister("perf.frames.get_summary");
        }

        [Serializable]
        private class PerfTogglePayload
        {
            public bool enabled;
        }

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
        // Internal
        // ─────────────────────────────────────────────────────────────────────

        private void CreateJsEnvironment(string jsContent, string projectRoot, PieSettings settings)
        {
            PieDiagnostics.Verbose("Creating JsEnv (PuerTS 2.2.2 BackendType.V8)...");
            _ownerThreadId = Thread.CurrentThread.ManagedThreadId;
            _jsEnv = new JsEnv(new DefaultLoader(), -1, BackendType.V8, IntPtr.Zero, IntPtr.Zero);
            RegisterDelegateSignatures();

            PieDiagnostics.Verbose("Injecting pieBridge...");
            InjectPieBridge(projectRoot, settings);

            PieDiagnostics.Verbose("Executing bundled Pie runtime...");
            _jsEnv.Eval(jsContent);

            if (!VerifyPieObject())
                throw new Exception("pie.handleCSharpMessage not found after bundled Pie runtime execution");

            BindCoreDelegates();

            RefreshUnityScriptHostReady();
            RefreshRuntimeHostBridgeReady();
            RefreshRuntimeBridgeReady();
            if (!_isUnityScriptHostReady)
                throw new Exception("Unity script host was not installed by the bundled Pie runtime.");
        }

        // Single ABI registration list for every generic Action/Func Eval in this
        // class. Required by the PuerTS 2.2.2 ungenerated Editor fallback, even
        // for reference-only core delegates; harmless on the xIl2cpp path.
        // Non-generic Action (script-host tick) is built into GenericDelegate:
        // PuerTS 2.2.2 has no parameterless UsingAction() API.
        // check-unity-binding-surface.mjs gates coverage and boot ordering.
        private void RegisterDelegateSignatures()
        {
            _jsEnv.UsingAction<string, string>();
            _jsEnv.UsingFunc<string, string, string>();
            _jsEnv.UsingFunc<string, string>();
            _jsEnv.UsingAction<int, string>();
            _jsEnv.UsingAction<int, int, string>();
            _jsEnv.UsingAction<int, string, string>();
        }

        /// <summary>
        /// Cache JS entry points as delegates so hot paths neither re-parse an
        /// Eval string per call nor need string escaping for arguments. The
        /// delegate bodies re-resolve through globalThis on every invocation,
        /// which keeps them correct if JS reinstalls one of the host objects.
        /// The script host is part of the boot contract (CreateJsEnvironment
        /// throws when it is missing), so failing to bind it is fatal here.
        /// </summary>
        private void BindCoreDelegates()
        {
            // The historical channel delivered action+payload as an embedded JS
            // literal (parsed object). Keep that contract: the shim parses the
            // JSON string before invoking the handler, so the TS side is
            // untouched. Malformed JSON now surfaces as a JS exception from the
            // shim instead of breaking generated Eval source.
            _jsHandleCSharpMessage = _jsEnv.Eval<Action<string, string>>(
                "(function(){var p=globalThis.pie;if(!p||typeof p.handleCSharpMessage!=='function')return null;" +
                "return function(action,json){globalThis.pie.handleCSharpMessage(action,JSON.parse(json));};})()");
            if (_jsHandleCSharpMessage == null)
                throw new Exception("Failed to bind pie.handleCSharpMessage delegate.");

            _jsScriptHostInvoke = _jsEnv.Eval<Func<string, string, string>>(
                "(function(){var h=globalThis.__pieUnityScriptHost;return h&&typeof h.invoke==='function'" +
                "?function(m,a){return globalThis.__pieUnityScriptHost.invoke(m,a);}:null;})()");
            _jsScriptHostTick = _jsEnv.Eval<Action>(
                "(function(){var h=globalThis.__pieUnityScriptHost;return h&&typeof h.tick==='function'" +
                "?function(){globalThis.__pieUnityScriptHost.tick();}:null;})()");
            _isUnityScriptHostReady = _jsScriptHostInvoke != null && _jsScriptHostTick != null;

            _jsRuntimeAgentsInvoke = _jsEnv.Eval<Func<string, string, string>>(
                "(function(){var m=globalThis.__pieRuntimeAgents;return m&&typeof m.invoke==='function'" +
                "?function(fn,a){return globalThis.__pieRuntimeAgents.invoke(fn,a);}:null;})()");
            _isRuntimeAgentsReady = _jsRuntimeAgentsInvoke != null;

            _jsRuntimeDecidersInvoke = _jsEnv.Eval<Func<string, string, string>>(
                "(function(){var m=globalThis.__pieRuntimeDeciders;return m&&typeof m.invoke==='function'" +
                "?function(fn,a){return globalThis.__pieRuntimeDeciders.invoke(fn,a);}:null;})()");
            _isRuntimeDecidersReady = _jsRuntimeDecidersInvoke != null;
        }

        private void DestroyJsEnvironment()
        {
            Pie.Unity.Capabilities.PieUnityScreenshotRuntime.ResetJobs();
            try
            {
                _jsEnv?.Dispose();
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieBridge] JsEnv dispose failed: {ex.Message}");
            }
            _jsEnv = null;
            _jsHandleCSharpMessage = null;
            _jsScriptHostInvoke = null;
            _jsScriptHostTick = null;
            _jsRuntimeHostInvoke = null;
            _jsRuntimeAgentsInvoke = null;
            _jsRuntimeDecidersInvoke = null;
            _jsTypeScriptCompile = null;
            _jsSSEPush = null;
            _jsSSEStatus = null;
            _jsSSETerminal = null;
            _jsFileComplete = null;
            _isUnityScriptHostReady = false;
            _isRuntimeHostBridgeReady = false;
            _isRuntimeBridgeReady = false;
            _isRuntimeAgentsReady = false;
            _isRuntimeDecidersReady = false;
            _isTypeScriptCompilerReady = false;
            PieUnityCapabilityRegistry.ResetRuntimeHosts();
        }

        private string LoadCoreJs()
        {
#if UNITY_EDITOR
            // In the editor, prefer reading the package source file directly:
            // content edits to file: package assets (which live outside the
            // project folder) do not reliably trigger re-import, so the
            // imported TextAsset can lag behind the built bundle.
            var editorPackageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(PieBridge).Assembly);
            var editorPackagePath = editorPackageInfo != null ? editorPackageInfo.resolvedPath : "";
            if (!string.IsNullOrEmpty(editorPackagePath))
            {
                var sourcePath = Path.Combine(editorPackagePath, "Resources", "pie", "core.bytes");
                if (File.Exists(sourcePath))
                {
                    try
                    {
                        var sourceContent = File.ReadAllText(sourcePath);
                        PieDiagnostics.Verbose($"Loaded bundled Pie runtime from package source: {sourcePath}");
                        return sourceContent;
                    }
                    catch (Exception ex)
                    {
                        PieDiagnostics.Warning($"Failed to read package source {sourcePath}: {ex.Message}");
                    }
                }
            }
#endif
            var textAsset = Resources.Load<TextAsset>("pie/core");
            if (textAsset != null)
            {
                PieDiagnostics.Verbose($"Loaded bundled Pie runtime via Resources.Load from Resources/pie/core.bytes ({textAsset.text.Length} chars)");
                return textAsset.text;
            }

#if UNITY_EDITOR
            var projectRoot = Directory.GetParent(Application.dataPath).FullName;
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(PieBridge).Assembly);
            var resolvedPackagePath = packageInfo != null ? packageInfo.resolvedPath : "";

            // Development fallback for local authoring/package layouts when the
            // canonical TextAsset resource has not been imported yet.
            string[] candidates = {
                string.IsNullOrEmpty(resolvedPackagePath) ? "" : Path.Combine(resolvedPackagePath, "Resources", "pie", "core.bytes"),
                Path.Combine(projectRoot, "Packages", "com.pie.agent", "Resources", "pie", "core.bytes"),
                Path.Combine(projectRoot, "Packages", "pie-unity", "Resources", "pie", "core.bytes"),
            };

            foreach (var path in candidates)
            {
                if (string.IsNullOrEmpty(path))
                    continue;

                PieDiagnostics.Verbose($"Trying: {path}");
                if (File.Exists(path))
                {
                    try
                    {
                        var content = File.ReadAllText(path);
                        PieDiagnostics.Verbose($"Loaded bundled Pie runtime from development fallback path: {path}");
                        return content;
                    }
                    catch (Exception ex)
                    {
                        PieDiagnostics.Warning($"Failed to read {path}: {ex.Message}");
                    }
                }
            }

            // Try PackageCache (installed via git/tarball)
            var cacheDir = Path.Combine(projectRoot, "Library", "PackageCache");
            if (Directory.Exists(cacheDir))
            {
                foreach (var dir in Directory.GetDirectories(cacheDir, "com.pie.agent@*"))
                {
                    var path = Path.Combine(dir, "Resources", "pie", "core.bytes");
                    if (File.Exists(path))
                    {
                        try
                        {
                            PieDiagnostics.Verbose($"Loaded bundled Pie runtime from PackageCache fallback path: {path}");
                            return File.ReadAllText(path);
                        }
                        catch { /* continue */ }
                    }
                }
            }
#endif
            PieDiagnostics.Warning("Bundled Pie runtime TextAsset was not found at Resources/pie/core.bytes.");
            return null;
        }

        public static string LoadResourceText(string resourcePath)
        {
            var normalizedResourcePath = NormalizeResourcePath(resourcePath);
            if (string.IsNullOrEmpty(normalizedResourcePath))
                return "";

            var textAsset = Resources.Load<TextAsset>(normalizedResourcePath);
            if (textAsset != null)
                return textAsset.text;

#if UNITY_EDITOR
            var projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? "";
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(PieBridge).Assembly);
            var resolvedPackagePath = packageInfo != null ? packageInfo.resolvedPath : "";
            var relativeBytesPath = Path.Combine("Resources", normalizedResourcePath + ".bytes");

            string[] candidates = {
                string.IsNullOrEmpty(resolvedPackagePath) ? "" : Path.Combine(resolvedPackagePath, relativeBytesPath),
                Path.Combine(projectRoot, "Packages", "com.pie.agent", relativeBytesPath),
                Path.Combine(projectRoot, "Packages", "pie-unity", relativeBytesPath),
            };

            foreach (var path in candidates)
            {
                if (string.IsNullOrEmpty(path))
                    continue;

                if (File.Exists(path))
                {
                    try
                    {
                        return File.ReadAllText(path);
                    }
                    catch (Exception ex)
                    {
                        PieDiagnostics.Warning($"Failed to read {path}: {ex.Message}");
                    }
                }
            }

            var cacheDir = Path.Combine(projectRoot, "Library", "PackageCache");
            if (Directory.Exists(cacheDir))
            {
                foreach (var dir in Directory.GetDirectories(cacheDir, "com.pie.agent@*"))
                {
                    var path = Path.Combine(dir, relativeBytesPath);
                    if (!File.Exists(path))
                        continue;
                    try
                    {
                        return File.ReadAllText(path);
                    }
                    catch (Exception ex)
                    {
                        PieDiagnostics.Warning($"Failed to read PackageCache resource {path}: {ex.Message}");
                    }
                }
            }
#endif

            return "";
        }

        private static string NormalizeResourcePath(string resourcePath)
        {
            var normalized = (resourcePath ?? "").Replace("\\", "/").Trim();
            if (normalized.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(0, normalized.Length - ".bytes".Length);
            return normalized.Trim('/');
        }

        private void EnsureTypeScriptCompilerLoaded()
        {
            if (_isTypeScriptCompilerReady)
                return;

            var alreadyLoaded = _jsEnv.Eval<bool>("(function(){return !!(globalThis.__pieTypeScriptCompiler&&typeof globalThis.__pieTypeScriptCompiler.compileJson==='function');})()");
            if (!alreadyLoaded)
            {
                var compilerJs = LoadResourceText("pie/typescript-compiler");
                if (string.IsNullOrEmpty(compilerJs))
                    throw new Exception("Failed to load bundled TypeScript compiler from Resources/pie/typescript-compiler.bytes.");

                _jsEnv.Eval(compilerJs);
                alreadyLoaded = _jsEnv.Eval<bool>("(function(){return !!(globalThis.__pieTypeScriptCompiler&&typeof globalThis.__pieTypeScriptCompiler.compileJson==='function');})()");
                if (!alreadyLoaded)
                    throw new Exception("Runtime TypeScript compiler did not register globalThis.__pieTypeScriptCompiler.");
            }

            _jsTypeScriptCompile = _jsEnv.Eval<Func<string, string>>(
                "(function(){var c=globalThis.__pieTypeScriptCompiler;return c&&typeof c.compileJson==='function'" +
                "?function(j){return globalThis.__pieTypeScriptCompiler.compileJson(j);}:null;})()");
            if (_jsTypeScriptCompile == null)
                throw new Exception("Failed to bind TypeScript compiler delegate.");

            _isTypeScriptCompilerReady = true;
        }

        /// <summary>
        /// Notify the JS runtime that Unity transitioned between Edit Mode and Play Mode
        /// (especially relevant when Enter Play Mode Options disables Domain Reload).
        /// </summary>
        public void NotifyPlayModeChanged()
        {
            if (!_isInitialized || _isDisposed || PieBridge.Instance != this)
                return;
            var liveIsEditor = GetLiveIsEditor();
            SendToJs("play_mode_changed", liveIsEditor ? "{\"isEditor\":true}" : "{\"isEditor\":false}");
        }

        public static bool GetLiveIsEditor()
        {
            return ComputeIsEditorForFileTools();
        }

        private void InjectPieBridge(string projectRoot, PieSettings settings)
        {
            var isEditor = false;
#if UNITY_EDITOR
            isEditor = !Application.isPlaying;
            if (string.IsNullOrEmpty(projectRoot))
                projectRoot = Directory.GetParent(Application.dataPath).FullName
                    .Replace("\\", "/");
#else
            if (string.IsNullOrEmpty(projectRoot))
                projectRoot = Application.persistentDataPath.Replace("\\", "/");
#endif
            // Snapshot AFTER the default-derivation above: callers may pass a
            // null projectRoot (PieRunner without an override), and the live
            // getters must see the resolved root, not the null they were handed.
            _injectedProjectRoot = projectRoot;
            _injectedSettings = settings;
            if (!Directory.Exists(projectRoot))
                Directory.CreateDirectory(projectRoot);

            var isEditorJs = isEditor ? "true" : "false";
            var extensionSearchPathsJson = JsonString(PieProjectPaths.GetExtensionSearchPathsJson(projectRoot, settings));
            var skillSearchPathsJson = JsonString(PieProjectPaths.GetSkillSearchPathsJson(projectRoot, settings));
            var fileToolRootsJson = JsonString(PieProjectPaths.GetFileToolRootsJson(projectRoot, settings, isEditor));
            var initCode = $@"
(function() {{
    globalThis.pieBridge = {{
        bridgeId: {JsonString(BridgeId)},
        projectRoot: {JsonString(projectRoot)},
        get isEditor() {{
            try {{ return Boolean(CS.Pie.PieBridge.GetLiveIsEditor()); }} catch (e) {{ return {isEditorJs}; }}
        }},
        extensionSearchPathsJson: {extensionSearchPathsJson},
        skillSearchPathsJson: {skillSearchPathsJson},
        fileToolRootsJson: {fileToolRootsJson},

        getRuntimePolicy: function() {{
            var runner = CS.Pie.PieRunner.ActiveRunner;
            if (runner) return JSON.parse(runner.GetRuntimePolicyJson());
            var policy = String(CS.Pie.PieBridge.EditorConfirmationPolicy || 'allow');
            return {{ mode: 'normal', confirmationPolicy: policy, yoloMode: policy === 'allow' }};
        }},

        getProjectRoot: function() {{
            return globalThis.pieBridge.projectRoot;
        }},

        getRepoRoot: function() {{
            return CS.Pie.PieProjectPaths.GetRepoRoot(globalThis.pieBridge.projectRoot);
        }},

        getProjectAgentsPathsJson: function() {{
            return CS.Pie.PieProjectPaths.GetProjectAgentsPathsJson(globalThis.pieBridge.projectRoot);
        }},

        getBundledSkillsJson: function() {{
            return CS.Pie.PieBridge.GetLiveBundledSkillsJson();
        }},

        getProjectAgentsPath: function() {{
            return CS.Pie.PieProjectPaths.GetProjectAgentsPath(globalThis.pieBridge.projectRoot);
        }},

        getPersistentDataPath: function() {{
            return String(CS.UnityEngine.Application.persistentDataPath || '').replace(/\\/g, '/');
        }},

        getRuntimeStateRoot: function() {{
            return CS.Pie.PieProjectPaths.GetRuntimeStateRoot();
        }},

        getSessionsDirectory: function() {{
            return CS.Pie.PieProjectPaths.GetSessionsDirectory();
        }},

        getExtensionSearchPathsJson: function() {{
            return CS.Pie.PieBridge.GetLiveExtensionSearchPathsJson();
        }},

        getSkillSearchPathsJson: function() {{
            return CS.Pie.PieBridge.GetLiveSkillSearchPathsJson();
        }},

        getFileToolRootsJson: function() {{
            return CS.Pie.PieBridge.GetLiveFileToolRootsJson();
        }},

        sendToUnity: function(eventName, data) {{
            try {{
                var json = typeof data === 'string' ? data : JSON.stringify(data);
                var inst = CS.Pie.PieBridge.Instance;
                if (inst) inst.ReceiveFromJs(eventName, json);
            }} catch(e) {{
                console.error('[pieBridge.sendToUnity]', e && e.message || e);
            }}
        }},

        callHost: function(name, data) {{
            try {{
                var json = typeof data === 'string' ? data : JSON.stringify(data || {{}});
                return CS.Pie.PieHostBridge.Invoke(name, json);
            }} catch(e) {{
                throw new Error('[pieBridge.callHost] ' + (e && e.message || e));
            }}
        }},

        log: function(level, msg) {{
            try {{
                switch(level) {{
                    case 'error':   CS.Pie.PieDiagnostics.Error('[JS] ' + msg); break;
                    case 'warn':    CS.Pie.PieDiagnostics.Warning('[JS] ' + msg); break;
                    default:        CS.Pie.PieDiagnostics.Info('[JS] ' + msg); break;
                }}
            }} catch(e) {{ /* ignore */ }}
        }}
    }};

    // Route console → Unity (Verbose/Warning/Error)
    console.log   = function() {{ var m = Array.prototype.join.call(arguments, ' '); CS.Pie.PieDiagnostics.Verbose(m); }};
    console.warn  = function() {{ var m = Array.prototype.join.call(arguments, ' '); CS.Pie.PieDiagnostics.Warning(m); }};
    console.error = function() {{ var m = Array.prototype.join.call(arguments, ' '); CS.Pie.PieDiagnostics.Error(m); }};

    return true;
}})()";

            var ok = _jsEnv.Eval<bool>(initCode);
            if (!ok) throw new Exception("pieBridge injection returned false");
        }

        /// <summary>
        /// Live recompute of the JS bridge payloads (skill/extension search
        /// paths, file-tool roots) so PieSettings edits and editor play-mode
        /// transitions take effect on the next read instead of requiring a
        /// bridge re-initialization. The inject-time JSON snapshot properties
        /// on pieBridge remain for debugging/compatibility.
        /// </summary>
        private static bool ComputeIsEditorForFileTools()
        {
#if UNITY_EDITOR
            return !UnityEngine.Application.isPlaying;
#else
            return false;
#endif
        }

        public static string GetLiveExtensionSearchPathsJson()
        {
            if (_injectedProjectRoot == null) return WarnUninitializedLivePayload("extension search paths");
            return PieProjectPaths.GetExtensionSearchPathsJson(_injectedProjectRoot, _injectedSettings);
        }

        public static string GetLiveSkillSearchPathsJson()
        {
            if (_injectedProjectRoot == null) return WarnUninitializedLivePayload("skill search paths");
            return PieProjectPaths.GetSkillSearchPathsJson(_injectedProjectRoot, _injectedSettings);
        }

        public static string GetLiveFileToolRootsJson()
        {
            if (_injectedProjectRoot == null) return WarnUninitializedLivePayload("file-tool roots");
            return PieProjectPaths.GetFileToolRootsJson(_injectedProjectRoot, _injectedSettings, ComputeIsEditorForFileTools());
        }

        /// <summary>
        /// Live payloads require InjectPieBridge to have run in this domain
        /// (with domain-reload disabled a fresh domain may read before any
        /// inject). Returning "[]" with a warning is safer than feeding the
        /// path resolvers an empty project root, which would resolve against
        /// the process working directory.
        /// </summary>
        private static string WarnUninitializedLivePayload(string what)
        {
            Debug.LogWarning($"[Pie] Live {what} requested before PieBridge injection; returning empty set.");
            return "[]";
        }

        public static string GetLiveBundledSkillsJson()
        {
#if UNITY_EDITOR
            var isEditor = !UnityEngine.Application.isPlaying;
#else
            var isEditor = false;
#endif
            return PieSkillManifest.ToJsonForMode(isEditor);
        }

        private bool VerifyPieObject()
        {
            var pieExists = _jsEnv.Eval<bool>("typeof globalThis.pie !== 'undefined'");
            if (!pieExists)
            {
                var keys = _jsEnv.Eval<string>("Object.keys(globalThis).slice(0, 30).join(', ')");
                PieDiagnostics.Warning($"pie not found. globals: {keys}");
                return false;
            }

            var handlerExists = _jsEnv.Eval<bool>(
                "typeof globalThis.pie.handleCSharpMessage === 'function'");
            if (!handlerExists)
            {
                var pieKeys = _jsEnv.Eval<string>("Object.keys(globalThis.pie).join(', ')");
                PieDiagnostics.Warning($"handleCSharpMessage not found. pie keys: {pieKeys}");
                return false;
            }

            return true;
        }

        private void RefreshUnityScriptHostReady()
        {
            if (_jsEnv == null || _isDisposed)
            {
                _isUnityScriptHostReady = false;
                return;
            }
            // Bound delegates do not regress within one env lifetime: nothing in
            // the bundle uninstalls the script host, and DestroyJsEnvironment
            // resets the flag. Skip the per-frame Eval probe once ready.
            if (_isUnityScriptHostReady)
                return;

            try
            {
                _isUnityScriptHostReady = _jsEnv.Eval<bool>(
                    "!!(globalThis.__pieUnityScriptHost && typeof globalThis.__pieUnityScriptHost.invoke === 'function' && typeof globalThis.__pieUnityScriptHost.tick === 'function')");
            }
            catch (Exception ex)
            {
                _isUnityScriptHostReady = false;
                PieDiagnostics.Warning($"[PieBridge] Failed to probe Unity script host readiness: {ex.Message}");
            }
        }

        private void RefreshRuntimeHostBridgeReady()
        {
            if (_jsEnv == null || _isDisposed)
            {
                _isRuntimeHostBridgeReady = false;
                return;
            }
            if (_isRuntimeHostBridgeReady && _jsRuntimeHostInvoke != null)
                return;

            try
            {
                _isRuntimeHostBridgeReady = _jsEnv.Eval<bool>(
                    "!!(globalThis.__pieRuntimeHostBridge && typeof globalThis.__pieRuntimeHostBridge.invokeCapability === 'function' && typeof globalThis.__pieRuntimeHostBridge.hasRegisteredHostBridge === 'function' && globalThis.__pieRuntimeHostBridge.hasRegisteredHostBridge())");
                if (_isRuntimeHostBridgeReady)
                {
                    _jsRuntimeHostInvoke = _jsEnv.Eval<Func<string, string, string>>(
                        "(function(){var b=globalThis.__pieRuntimeHostBridge;return b&&typeof b.invokeCapability==='function'" +
                        "?function(n,a){return globalThis.__pieRuntimeHostBridge.invokeCapability(n,a);}:null;})()");
                    _isRuntimeHostBridgeReady = _jsRuntimeHostInvoke != null;
                }
            }
            catch (Exception ex)
            {
                _isRuntimeHostBridgeReady = false;
                _jsRuntimeHostInvoke = null;
                PieDiagnostics.Warning($"[PieBridge] Failed to probe runtime host bridge readiness: {ex.Message}");
            }
        }

        private void RefreshRuntimeBridgeReady()
        {
            if (_jsEnv == null || _isDisposed)
            {
                _isRuntimeBridgeReady = false;
                return;
            }
            // Readiness flag only (no C# caller delegates); bound state does not
            // regress within one env lifetime, so stop probing once ready.
            if (_isRuntimeBridgeReady)
                return;

            try
            {
                _isRuntimeBridgeReady = _jsEnv.Eval<bool>(
                    "!!(globalThis.__pieUnityRuntimeBridge && typeof globalThis.__pieUnityRuntimeBridge.has === 'function' && typeof globalThis.__pieUnityRuntimeBridge.get === 'function' && typeof globalThis.__pieUnityRuntimeBridge.members === 'function' && typeof globalThis.__pieUnityRuntimeBridge.call === 'function')");
            }
            catch (Exception ex)
            {
                _isRuntimeBridgeReady = false;
                PieDiagnostics.Warning($"[PieBridge] Failed to probe runtime bridge readiness: {ex.Message}");
            }
        }

        private void RefreshRuntimeAgentsReady()
        {
            if (_jsEnv == null || _isDisposed)
            {
                _isRuntimeAgentsReady = false;
                return;
            }
            if (_isRuntimeAgentsReady && _jsRuntimeAgentsInvoke != null)
                return;

            try
            {
                _jsRuntimeAgentsInvoke = _jsEnv.Eval<Func<string, string, string>>(
                    "(function(){var m=globalThis.__pieRuntimeAgents;return m&&typeof m.invoke==='function'" +
                    "?function(fn,a){return globalThis.__pieRuntimeAgents.invoke(fn,a);}:null;})()");
                _isRuntimeAgentsReady = _jsRuntimeAgentsInvoke != null;
            }
            catch (Exception ex)
            {
                _isRuntimeAgentsReady = false;
                _jsRuntimeAgentsInvoke = null;
                PieDiagnostics.Warning($"[PieBridge] Failed to probe runtime agent manager readiness: {ex.Message}");
            }
        }

        private void RefreshRuntimeDecidersReady()
        {
            if (_jsEnv == null || _isDisposed)
            {
                _isRuntimeDecidersReady = false;
                return;
            }
            if (_isRuntimeDecidersReady && _jsRuntimeDecidersInvoke != null)
                return;

            try
            {
                _jsRuntimeDecidersInvoke = _jsEnv.Eval<Func<string, string, string>>(
                    "(function(){var m=globalThis.__pieRuntimeDeciders;return m&&typeof m.invoke==='function'" +
                    "?function(fn,a){return globalThis.__pieRuntimeDeciders.invoke(fn,a);}:null;})()");
                _isRuntimeDecidersReady = _jsRuntimeDecidersInvoke != null;
            }
            catch (Exception ex)
            {
                _isRuntimeDecidersReady = false;
                _jsRuntimeDecidersInvoke = null;
                PieDiagnostics.Warning($"[PieBridge] Failed to probe runtime decider manager readiness: {ex.Message}");
            }
        }

        private void RefreshBridgeReadiness()
        {
            RefreshUnityScriptHostReady();
            RefreshRuntimeHostBridgeReady();
            RefreshRuntimeBridgeReady();
            RefreshRuntimeAgentsReady();
            RefreshRuntimeDecidersReady();
        }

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
