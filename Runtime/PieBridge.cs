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
    public partial class PieBridge : IDisposable, IPieAgentHost, IPieDeciderHost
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
    }
}
