using System.Collections.Generic;
using UnityEngine;

namespace Pie
{
    [System.Serializable]
    public class PieFileToolRootDefinition
    {
        [SerializeField] private string name = "";
        [SerializeField] private string description = "";
        [SerializeField] private string relativePathFromProjectRoot = "";
        [SerializeField] private string absolutePath = "";
        [SerializeField] private bool availableInEditor = true;
        [SerializeField] private bool availableInRuntime = false;
        [SerializeField] private List<string> defaultPrefixes = new List<string>();

        public string Name => name;
        public string Description => description;
        public string RelativePathFromProjectRoot => relativePathFromProjectRoot;
        public string AbsolutePath => absolutePath;
        public bool AvailableInEditor => availableInEditor;
        public bool AvailableInRuntime => availableInRuntime;
        public IReadOnlyList<string> DefaultPrefixes => defaultPrefixes;
    }

    [CreateAssetMenu(fileName = "PieSettings", menuName = "Tools/Pie/Pie Settings")]
    public class PieSettings : ScriptableObject
    {
        [SerializeField] private List<string> extensionSearchPaths = new List<string>
        {
            "Assets/Pie/Extensions",
        };

        [SerializeField] private List<string> skillSearchPaths = new List<string>
        {
            "Assets/Pie/Skills",
        };

        [SerializeField] private List<PieFileToolRootDefinition> fileToolRoots = new List<PieFileToolRootDefinition>();
        [SerializeField] private string defaultFileToolRootEditor = "persistent";
        [SerializeField] private string defaultFileToolRootRuntime = "persistent";
        [Tooltip("Regenerate PuerTS xIl2cpp static bindings in the editor when they are stale or missing (default on).")]
        [SerializeField] private bool autoGeneratePuerTSBindings = true;
        [Tooltip("Enforce PuerTS xIl2cpp binding freshness and define checks before IL2CPP player builds (default on). Disable only when the host project manages its own PuerTS generation/build pipeline; PIE_PUERTS_GEN_STRICT=1 (or true) always overrides this setting.")]
        [SerializeField] private bool enforcePuerTSBuildGate = true;

        public IReadOnlyList<string> ExtensionSearchPaths => extensionSearchPaths;
        public IReadOnlyList<string> SkillSearchPaths => skillSearchPaths;
        public IReadOnlyList<PieFileToolRootDefinition> FileToolRoots => fileToolRoots;
        public string DefaultFileToolRootEditor => defaultFileToolRootEditor;
        public string DefaultFileToolRootRuntime => defaultFileToolRootRuntime;
        public bool AutoGeneratePuerTSBindings => autoGeneratePuerTSBindings;
        public bool EnforcePuerTSBuildGate => enforcePuerTSBuildGate;
    }
}

// <pie-unity-merged-runtime>
#if !PIE_UNITY_SPLIT_SOURCES
// Auto-generated from the 16 PIE_UNITY_SPLIT_SOURCES files by
// scripts/sync-pie-unity-merged-runtime.mjs — do not hand-edit this section.
// Unity 6000 can keep stale import state for local package scripts after malformed meta files.
// Keep these runtime definitions in an already-imported script so the package compiles deterministically.

namespace Pie
{
    using System;
    using System.Collections.Generic;
    using UnityEngine;

    // Merged from Runtime/PieDevRpc.cs
    [Serializable]
    public class PieDevRpcRequest
    {
        public string method;
        public string argsJson;
    }

    [Serializable]
    public class PieDevRpcResponse
    {
        public bool ok;
        public string method;
        public string resultJson;
        public string error;

        public static string Success(string method, string resultJson)
        {
            return JsonUtility.ToJson(new PieDevRpcResponse
            {
                ok = true,
                method = method ?? "",
                resultJson = string.IsNullOrEmpty(resultJson) ? "null" : resultJson,
                error = "",
            });
        }

        public static string Failure(string method, string error)
        {
            return JsonUtility.ToJson(new PieDevRpcResponse
            {
                ok = false,
                method = method ?? "",
                resultJson = "null",
                error = string.IsNullOrEmpty(error) ? "Unknown error" : error,
            });
        }
    }

    public static class PieDevRpc
    {
        private static readonly Dictionary<string, Func<string, string>> Methods = new Dictionary<string, Func<string, string>>(StringComparer.Ordinal);

        [Serializable]
        private class MethodListPayload
        {
            public string[] methods;
        }

        public static void Register(string method, Func<string, string> handler)
        {
            if (string.IsNullOrWhiteSpace(method))
                throw new ArgumentException("RPC method is required.", nameof(method));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            Methods[method] = handler;
        }

        public static bool Unregister(string method)
        {
            if (string.IsNullOrWhiteSpace(method))
                return false;
            return Methods.Remove(method);
        }

        public static void Clear()
        {
            Methods.Clear();
        }

        public static string InvokeHostCall(string argsJson)
        {
            var request = JsonUtility.FromJson<PieDevRpcRequest>(argsJson ?? "{}") ?? new PieDevRpcRequest();
            return InvokeMethod(request.method, request.argsJson ?? "{}", "pie.dev_rpc");
        }

        /// <summary>
        /// Dispatch ONLY against the legacy handler table, never against
        /// PieUnityCapabilityRegistry. Manifest-backed registry wrappers that
        /// forward to a PieDevRpc method MUST use this entry point: the
        /// registry-aware InvokeMethod re-enters the registry dispatch for the
        /// same method name, so a wrapper that calls InvokeMethod re-invokes
        /// itself and overflows the native stack (observed live: perf.* calls
        /// crashed the editor with EXC_BAD_ACCESS excessive recursion).
        /// </summary>
        public static string InvokeLegacyMethod(string method, string argsJson = "{}", string origin = null)
        {
            method = method ?? "";

            if (string.IsNullOrWhiteSpace(method))
                return PieDevRpcResponse.Failure(method, "RPC method is required.");

            if (!Methods.TryGetValue(method, out var handler))
            {
                PieDiagnostics.Warning($"[PieDevRpc] RPC method not found{FormatOrigin(origin)}: {method}");
                return PieDevRpcResponse.Failure(method, $"RPC method not found: {method}");
            }

            try
            {
                var resultJson = handler(argsJson ?? "{}");
                return PieDevRpcResponse.Success(method, resultJson);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieDevRpc] {method} failed{FormatOrigin(origin)}: {ex.Message}");
                return PieDevRpcResponse.Failure(method, ex.Message);
            }
        }

        public static string InvokeMethod(string method, string argsJson = "{}", string origin = null)
        {
            method = method ?? "";

            if (string.IsNullOrWhiteSpace(method))
                return PieDevRpcResponse.Failure(method, "RPC method is required.");

            // A registry lookup can claim a capability exists while dispatch
            // cannot find it (observed live: every interaction.* call failed
            // "Capability not found" while the legacy handlers were registered,
            // hanging the agent). Fall through to the next dispatch layer ONLY
            // when no handler ran; a handler failure fails immediately so side
            // effects are never re-run.
            if (PieUnityCapabilityRegistry.HasTool(method))
            {
                if (PieUnityCapabilityRegistry.TryInvokeTool(method, argsJson, out var capabilityResultJson, out var capabilityToolError, out var toolHandlerInvoked))
                    return PieDevRpcResponse.Success(method, capabilityResultJson);
                if (toolHandlerInvoked)
                    return PieDevRpcResponse.Failure(method, capabilityToolError);
            }

            if (PieUnityCapabilityRegistry.HasRpc(method))
            {
                if (PieUnityCapabilityRegistry.TryInvokeRpc(method, argsJson, out var capabilityRpcResultJson, out var capabilityRpcError, out var rpcHandlerInvoked))
                    return PieDevRpcResponse.Success(method, capabilityRpcResultJson);
                if (rpcHandlerInvoked)
                    return PieDevRpcResponse.Failure(method, capabilityRpcError);
            }

            if (string.Equals(method, "rpc.list", StringComparison.Ordinal))
            {
                var methods = new List<string>(Methods.Keys);
                methods.Sort(StringComparer.Ordinal);
                return PieDevRpcResponse.Success(method, JsonUtility.ToJson(new MethodListPayload
                {
                    methods = methods.ToArray(),
                }));
            }

            if (!Methods.TryGetValue(method, out var handler))
            {
                PieDiagnostics.Warning($"[PieDevRpc] RPC method not found{FormatOrigin(origin)}: {method}");
                return PieDevRpcResponse.Failure(method, $"RPC method not found: {method}");
            }

            try
            {
                var resultJson = handler(argsJson ?? "{}");
                return PieDevRpcResponse.Success(method, resultJson);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieDevRpc] {method} failed{FormatOrigin(origin)}: {ex.Message}");
                return PieDevRpcResponse.Failure(method, ex.Message);
            }
        }

        private static string FormatOrigin(string origin)
        {
            return string.IsNullOrEmpty(origin) ? "" : $" via {origin}";
        }
    }
}

namespace Pie
{
    using System;
    using System.Collections.Concurrent;
    using System.Diagnostics;
    using System.Threading;
    using System.Threading.Tasks;

    // Merged from Runtime/PieDevRpcDispatcher.cs
    public static class PieDevRpcDispatcher
    {
        public const int MaxQueueDepth = 64;
        public const int MaxItemsPerTick = 8;
        public const double MaxTickBudgetMs = 8.0;

        private sealed class WorkItem
        {
            public Func<string> action;
            public TaskCompletionSource<bool> done;
            public string result;
            public Exception error;
            public int state;
        }

        private static readonly ConcurrentQueue<WorkItem> Queue = new ConcurrentQueue<WorkItem>();
        private static int _mainThreadId = -1;
        private static int _pendingCount;
        private static long _lastTickTimestampUtcMs;
        private static Action _onTick;

        public static int MainThreadId => _mainThreadId;
        public static int CurrentThreadId => Thread.CurrentThread.ManagedThreadId;
        public static int PendingCount => Volatile.Read(ref _pendingCount);
        public static long LastTickTimestampUtcMs => Volatile.Read(ref _lastTickTimestampUtcMs);

        public static void RegisterTickHook(Action hook)
        {
            Volatile.Write(ref _onTick, hook);
        }

        public static void InitializeMainThread()
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            Volatile.Write(ref _lastTickTimestampUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        public static string InvokeSync(Func<string> action, int timeoutMs = 5000)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
                return action();

            if (Interlocked.Increment(ref _pendingCount) > MaxQueueDepth)
            {
                Interlocked.Decrement(ref _pendingCount);
                throw new InvalidOperationException("RPC_QUEUE_FULL: Unity main-thread RPC queue capacity exceeded.");
            }

            var item = new WorkItem
            {
                action = action,
                done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            };

            Queue.Enqueue(item);
            if (!item.done.Task.Wait(timeoutMs))
            {
                Interlocked.CompareExchange(ref item.state, 2, 0);
                throw new TimeoutException("Timed out waiting for Unity main thread.");
            }

            if (item.error != null)
                throw item.error;

            return item.result;
        }

        public static void Tick()
        {
            Volatile.Write(ref _lastTickTimestampUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Volatile.Read(ref _onTick)?.Invoke();

            var executed = 0;
            var stopwatch = Stopwatch.StartNew();
            while (executed < MaxItemsPerTick && stopwatch.Elapsed.TotalMilliseconds < MaxTickBudgetMs && Queue.TryDequeue(out var item))
            {
                Interlocked.Decrement(ref _pendingCount);
                if (Interlocked.CompareExchange(ref item.state, 1, 0) != 0)
                {
                    item.done.TrySetResult(true);
                    continue;
                }
                executed++;
                try
                {
                    item.result = item.action();
                }
                catch (Exception ex)
                {
                    item.error = ex;
                }
                finally
                {
                    item.done.TrySetResult(true);
                }
            }
        }
    }
}

namespace Pie
{
    using System;
    using System.IO;
    using System.Net;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using UnityEngine;

    // Merged from Runtime/PieDevRpcServer.cs
    public static class PieDevRpcServer
    {
        private static HttpListener _listener;
        private static CancellationTokenSource _cts;
        private static Task _loopTask;
        private static readonly object SyncRoot = new object();
        private static int _port = PieUnityCapabilitiesConstants.DefaultPort;
        private static string _authToken = "";
        private static volatile bool _remoteRpcEnabled;
        private static volatile string _boundHost = "localhost";
        private static volatile bool _domainReloadPending;
        private const int ScriptRunPollIntervalMs = 25;
        private const int ScriptRunMainThreadTimeoutMs = 5000;
        private const int ShutdownWaitMs = 750;
        private const int MaxConcurrentConnections = 32;
        private const int MaxRequestBodyReadTimeoutMs = 5000;
        private const long HealthSnapshotRefreshIntervalMs = 250;
        private const long MainThreadStaleThresholdMs = 1500;
        private static int _activeConnections;
        private static volatile string _cachedHealthJson;
        private static long _lastHealthSnapshotUnixMs;

        [Serializable]
        private class ScriptRunStatusPayload
        {
            public string taskId;
            public string status;
            public bool done;
            public int totalTimeoutMs;
            public string errorCode;
            public string errorMessage;
        }

        public static int Port => _port;
        public static string AuthToken
        {
            get
            {
                lock (SyncRoot)
                {
                    if (string.IsNullOrWhiteSpace(_authToken))
                        _authToken = GenerateAuthToken();
                    return _authToken;
                }
            }
        }

        public static bool IsRunning
        {
            get
            {
                lock (SyncRoot)
                {
                    return _listener != null && _listener.IsListening;
                }
            }
        }

        public static void Start()
        {
            lock (SyncRoot)
            {
                if (_listener != null && _listener.IsListening)
                    return;

                CancellationTokenSource cts = null;
                try
                {
                    try { _cts?.Cancel(); } catch { }
                    try { _cts?.Dispose(); } catch { }
                    _cts = null;
                    try { _listener?.Close(); } catch { }
                    _listener = null;
                    if (string.IsNullOrWhiteSpace(_authToken))
                        _authToken = GenerateAuthToken();

                    cts = new CancellationTokenSource();
                    var token = cts.Token;
                    var listener = StartListener();
                    _cts = cts;
                    _listener = listener;
                    _cachedHealthJson = null;
                    Volatile.Write(ref _lastHealthSnapshotUnixMs, 0);
                    PieDevRpcDispatcher.RegisterTickHook(RefreshCachedHealthSnapshotOnMainThread);
                    _loopTask = Task.Run(() => AcceptLoop(listener, token));
                    _domainReloadPending = false;
                    PieDiagnostics.Info(_remoteRpcEnabled
                        ? $"[PieDevRpcServer] Listening on http://{_boundHost}:{Port}/ (remote RPC opt-in enabled; X-Pie-Token required)"
                        : $"[PieDevRpcServer] Listening on http://localhost:{Port}/");
                }
                catch (Exception ex)
                {
                    if (_cts != cts)
                    {
                        try { cts?.Dispose(); } catch { }
                    }
                    PieDiagnostics.Warning($"[PieDevRpcServer] Failed to start: {ex.Message}");
                }
            }
        }

        public static void Stop(bool cancelSharedTransports = true)
        {
            StopInternal("stop", false, ShutdownWaitMs, cancelSharedTransports);
        }

        public static void BeginDomainReloadShutdown()
        {
            _domainReloadPending = true;
            // Domain reload must stop all old-AppDomain workers before Unity tries to unload it.
            // Do not attempt transparent streaming resume here; PieChat records an interrupted
            // snapshot and reloads session state after the new AppDomain is ready.
            PieDiagnostics.Info("[PieDevRpcServer] before reload: stopping runtime services");
            StopInternal("domain_reload", true, ShutdownWaitMs, true);
        }

        private static void StopInternal(string reason, bool preserveReloadPending, int waitMs, bool cancelSharedTransports)
        {
            Task loopTask = null;
            CancellationTokenSource ctsToDispose = null;
            lock (SyncRoot)
            {
                PieUnityCapabilitiesBootstrap.ShutdownAll();
                if (cancelSharedTransports)
                {
                    PieHttpBridge.CancelAllRequests();
                    PieFileBridge.CancelAllRequests();
                }
                try { _cts?.Cancel(); } catch { }
                try { _listener?.Close(); } catch { }
                PieDevRpcDispatcher.RegisterTickHook(null);

                _listener = null;
                ctsToDispose = _cts;
                _cts = null;
                loopTask = _loopTask;
                _loopTask = null;

                if (!preserveReloadPending)
                    _domainReloadPending = false;
            }

            if (loopTask != null)
            {
                try
                {
                    if (!loopTask.Wait(waitMs))
                        PieDiagnostics.Warning($"[PieDevRpcServer] Timed out waiting for accept loop to stop ({reason}).");
                }
                catch
                {
                    // Ignore shutdown races during domain reload.
                }
            }

            if (ctsToDispose != null)
            {
                try { ctsToDispose.Dispose(); } catch { }
            }
        }

        internal static void RefreshCachedHealthSnapshotOnMainThread()
        {
            if (_domainReloadPending)
                return;

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var last = Volatile.Read(ref _lastHealthSnapshotUnixMs);
            if (_cachedHealthJson != null && now - last < HealthSnapshotRefreshIntervalMs)
                return;

            try
            {
                _cachedHealthJson = BuildHealthJson(true);
                Volatile.Write(ref _lastHealthSnapshotUnixMs, now);
            }
            catch
            {
                // Keep previous snapshot or allow stale fallback on next probe.
            }
        }

        private static string GetCachedHealthJson()
        {
            if (_domainReloadPending)
                return BuildHealthJson(false, "Unity domain reload in progress.");

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var lastTick = PieDevRpcDispatcher.LastTickTimestampUtcMs;
            var lastSnapshot = Volatile.Read(ref _lastHealthSnapshotUnixMs);
            var cached = _cachedHealthJson;
            if (!string.IsNullOrEmpty(cached)
                && lastTick > 0
                && lastSnapshot > 0
                && (now - lastTick) <= MainThreadStaleThresholdMs
                && (now - lastSnapshot) <= MainThreadStaleThresholdMs)
            {
                return cached;
            }

            string reason;
            if (lastTick <= 0 || lastSnapshot <= 0)
                reason = "Unity main thread health snapshot is not yet initialized.";
            else if ((now - lastTick) > MainThreadStaleThresholdMs)
                reason = $"Unity main thread has not ticked for {now - lastTick}ms.";
            else
                reason = $"Unity main thread health snapshot refresh has been failing for {now - lastSnapshot}ms.";
            return BuildHealthJson(false, reason);
        }

        private static async Task AcceptLoop(HttpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HttpListenerContext context = null;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                        PieDiagnostics.Warning($"[PieDevRpcServer] Accept failed: {ex.Message}");
                    break;
                }

                if (Interlocked.Increment(ref _activeConnections) > MaxConcurrentConnections)
                {
                    Interlocked.Decrement(ref _activeConnections);
                    try
                    {
                        WriteJson(context.Response, 503, "{\"ok\":false,\"errorCode\":\"RPC_BUSY\",\"error\":\"Too many concurrent RPC connections.\"}");
                    }
                    catch
                    {
                        // Ignore response write errors while shedding excess load.
                    }
                    continue;
                }

                try
                {
                    // Do not pass `token` to Task.Run itself: pre-start cancellation
                    // would skip the delegate and its `finally` block, leaking a
                    // connection slot in `_activeConnections`.
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            HandleContext(context, token);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _activeConnections);
                        }
                    });
                }
                catch
                {
                    Interlocked.Decrement(ref _activeConnections);
                    try
                    {
                        context.Response.Abort();
                    }
                    catch
                    {
                        // Ignore abort errors after failed task scheduling.
                    }
                }
            }
        }

        private static void HandleContext(HttpListenerContext context, CancellationToken serverToken)
        {
            try
            {
                var request = context.Request;
                if (request.Url == null)
                {
                    WriteJson(context.Response, 400, "{\"ok\":false,\"error\":\"Missing URL\"}");
                    return;
                }

                var path = request.Url.AbsolutePath ?? "/";
                if (string.Equals(path, "/health", StringComparison.Ordinal))
                {
                    if (_remoteRpcEnabled && !IsAuthorized(request))
                    {
                        WriteJson(context.Response, 401, UnauthorizedJson);
                        return;
                    }
                    WriteJson(context.Response, 200, GetCachedHealthJson());
                    return;
                }

                if (!IsAuthorized(request))
                {
                    WriteJson(context.Response, 401, UnauthorizedJson);
                    return;
                }

                if (_domainReloadPending)
                {
                    WriteJson(context.Response, 503, BuildEnvelope("rpc", path, false, "null", "Unity is reloading scripts. Retry shortly."));
                    return;
                }

                if (string.Equals(path, "/instances", StringComparison.Ordinal))
                {
                    WriteJson(context.Response, 200, JsonUtility.ToJson(new PieUnityInstancesPayload
                    {
                        instances = PieUnityInstanceRegistry.ReadAll(),
                    }, true));
                    return;
                }

                if (string.Equals(path, "/manifest", StringComparison.Ordinal))
                {
                    var query = ParseQueryString(request.Url.Query);
                    query.TryGetValue("namespace", out var filterNamespace);
                    query.TryGetValue("name", out var filterName);
                    WriteJson(context.Response, 200, PieUnityCapabilityRegistry.BuildManifestJson(filterNamespace, filterName));
                    return;
                }

                if (path.StartsWith("/tool/", StringComparison.Ordinal))
                {
                    if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                    {
                        WriteJson(context.Response, 405, "{\"ok\":false,\"errorCode\":\"METHOD_NOT_ALLOWED\",\"error\":\"POST is required for /tool endpoints.\"}");
                        return;
                    }
                    if (!TryReadJsonObjectBody(request, serverToken, out var toolBody, out var toolBodyStatus, out var toolBodyCode, out var toolBodyError))
                    {
                        WriteJson(context.Response, toolBodyStatus, $"{{\"ok\":false,\"errorCode\":\"{toolBodyCode}\",\"error\":\"{EscapeJson(toolBodyError)}\"}}");
                        return;
                    }
                    var toolName = Uri.UnescapeDataString(path.Substring("/tool/".Length));
                    var toolResponse = string.Equals(toolName, "unity_script_run", StringComparison.Ordinal)
                        ? HandleScriptTaskTool("unity_script_run", argsJson => PieUnityCapabilitiesBootstrap.StartUnityScriptRun(argsJson), toolBody, serverToken)
                        : string.Equals(toolName, "game_use_run", StringComparison.Ordinal)
                            ? HandleScriptTaskTool("game_use_run", argsJson => PieUnityCapabilitiesBootstrap.StartGameUseRun(argsJson), toolBody, serverToken)
                            : PieDevRpcDispatcher.InvokeSync(() => BuildCapabilityEnvelope("tool", toolName, toolBody));
                    WriteJson(context.Response, 200, toolResponse);
                    return;
                }

                if (!path.StartsWith("/rpc/", StringComparison.Ordinal))
                {
                    WriteJson(context.Response, 404, "{\"ok\":false,\"error\":\"Not found\"}");
                    return;
                }

                if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    WriteJson(context.Response, 405, "{\"ok\":false,\"errorCode\":\"METHOD_NOT_ALLOWED\",\"error\":\"POST is required for /rpc endpoints.\"}");
                    return;
                }

                if (!TryReadJsonObjectBody(request, serverToken, out var body, out var bodyStatus, out var bodyCode, out var bodyError))
                {
                    WriteJson(context.Response, bodyStatus, $"{{\"ok\":false,\"errorCode\":\"{bodyCode}\",\"error\":\"{EscapeJson(bodyError)}\"}}");
                    return;
                }
                var method = Uri.UnescapeDataString(path.Substring("/rpc/".Length));
                var responseJson = PieDevRpcDispatcher.InvokeSync(() => BuildCapabilityEnvelope("rpc", method, body));
                WriteJson(context.Response, 200, responseJson);
            }
            catch (ThreadAbortException)
            {
                if (_domainReloadPending)
                    PieDiagnostics.Info("[PieDevRpcServer] Request aborted during domain reload.");
                else
                    PieDiagnostics.Warning("[PieDevRpcServer] Request thread was aborted.");
                throw;
            }
            catch (InvalidOperationException ex) when (ex.Message != null && ex.Message.StartsWith("RPC_QUEUE_FULL", StringComparison.Ordinal))
            {
                PieDiagnostics.Warning($"[PieDevRpcServer] {ex.Message}");
                TryWriteJson(context.Response, 503, $"{{\"ok\":false,\"errorCode\":\"RPC_QUEUE_FULL\",\"error\":\"{EscapeJson(ex.Message)}\"}}");
            }
            catch (Exception ex)
            {
                PieDiagnostics.Error($"[PieDevRpcServer] Request handling failed: {ex.Message}");
                TryWriteJson(context.Response, 500, $"{{\"ok\":false,\"error\":\"{EscapeJson(ex.Message)}\"}}");
            }
        }

        private static string BuildHealthJson(bool mainThreadResponsive, string mainThreadError = "")
        {
            var availability = mainThreadResponsive ? PieUnityAvailability.GetAvailabilityNoticeJson() : "";
            var bridgeReady = PieBridge.Instance != null && PieBridge.Instance.IsInitialized;
            var scriptHostReady = PieBridge.Instance != null && PieBridge.Instance.IsUnityScriptHostReady;
            var hostBridgeReady = PieBridge.Instance != null && PieBridge.Instance.IsRuntimeHostBridgeReady;
            var runtimeBridgeReady = PieBridge.Instance != null && PieBridge.Instance.IsRuntimeBridgeReady;
            var bridgeLastError = PieBridge.Instance != null ? (PieBridge.Instance.LastError ?? "") : (PieBridge.LastInitializationError ?? "");
            var bridgeDiagnostic = BuildBridgeDiagnostic(bridgeReady, bridgeLastError);
            var scriptHostDiagnostic = BuildScriptHostDiagnostic(bridgeReady, scriptHostReady, bridgeLastError);
            var activeFileRequests = CountActive(PieFileBridge.GetActiveRequestIds());
            var ready = !_domainReloadPending && mainThreadResponsive && bridgeReady && scriptHostReady && hostBridgeReady && runtimeBridgeReady;
            var registeredHostNamespaces = PieUnityCapabilityRegistry.GetRegisteredRuntimeHostNamespaces();
            var hostDiagnostics = PieUnityCapabilityRegistry.GetRuntimeHostDiagnostics();
            var snapshot = PieUnityInstanceRegistry.GetCurrentProcessSnapshot(PieUnityCapabilityRegistry.ProjectPath);
            var owner = snapshot != null ? snapshot.discoverableOwner : null;
            var playModeActive = mainThreadResponsive && IsPlayModeActive();
            var isPlayingOrWillChangePlaymode = mainThreadResponsive && IsPlayingOrWillChangePlaymode();
            var behaviorTreeActiveCount = mainThreadResponsive ? PieBehaviorTreeRuntime.GetActiveTreeCount() : 0;
            return JsonUtility.ToJson(new PieUnityHealthPayload
            {
                instanceId = owner != null ? (owner.instanceId ?? "") : PieUnityCapabilityRegistry.InstanceId,
                projectPath = owner != null ? (owner.projectPath ?? "") : PieUnityCapabilityRegistry.ProjectPath,
                projectName = PieUnityCapabilitiesBootstrap.ProductName,
                productName = PieUnityCapabilitiesBootstrap.UnityProductName ?? "",
                applicationIdentifier = PieUnityCapabilitiesBootstrap.ApplicationIdentifier ?? "",
                mode = owner != null ? (owner.mode ?? "") : PieUnityCapabilityRegistry.Mode,
                port = Port,
                unityVersion = mainThreadResponsive ? (Application.unityVersion ?? "") : "",
                platform = mainThreadResponsive ? Application.platform.ToString() : "",
                scriptingBackend = GetScriptingBackendName(),
                graphicsDeviceType = mainThreadResponsive ? SystemInfo.graphicsDeviceType.ToString() : "",
                graphicsDeviceName = mainThreadResponsive ? (SystemInfo.graphicsDeviceName ?? "") : "",
                colorSpace = mainThreadResponsive ? QualitySettings.activeColorSpace.ToString() : "",
                isDebugBuild = mainThreadResponsive && Debug.isDebugBuild,
                remoteRpcEnabled = _remoteRpcEnabled,
                running = IsRunning,
                ready = ready,
                domainReloadPending = _domainReloadPending,
                bridgeReady = bridgeReady,
                scriptHostReady = scriptHostReady,
                hostBridgeReady = hostBridgeReady,
                runtimeBridgeReady = runtimeBridgeReady,
                bridgeLastError = bridgeLastError,
                bridgeDiagnostic = bridgeDiagnostic,
                scriptHostDiagnostic = scriptHostDiagnostic,
                discoverableOwnerMode = owner != null ? (owner.mode ?? "") : "",
                runtimeActive = snapshot != null && snapshot.runtimeActive,
                editorActive = snapshot != null && snapshot.editorActive,
                editorSuppressedByRuntime = snapshot != null && snapshot.editorSuppressedByRuntime,
                playModeActive = playModeActive,
                isPlayingOrWillChangePlaymode = isPlayingOrWillChangePlaymode,
                behaviorTreeActiveCount = behaviorTreeActiveCount,
                registeredHostCount = registeredHostNamespaces.Length,
                registeredHostNamespaces = registeredHostNamespaces,
                hostCapabilityCount = PieUnityCapabilityRegistry.GetRuntimeHostCapabilityCount(),
                hostDiagnostics = hostDiagnostics,
                mainThreadResponsive = mainThreadResponsive,
                activeHttpRequests = PieHttpBridge.ActiveRequestCount,
                activeFileRequests = activeFileRequests,
                activeScriptRuns = 0,
                availability = mainThreadResponsive
                    ? availability
                    : $"{{\"status\":\"temporarily_unavailable\",\"reason\":\"main_thread_timeout\",\"message\":\"Timed out waiting for Unity main thread: {EscapeJson(mainThreadError)}\"}}",
            });
        }

        private static bool IsPlayModeActive() =>
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying;
#else
            Application.isPlaying;
#endif

        private static bool IsPlayingOrWillChangePlaymode() =>
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode;
#else
            Application.isPlaying;
#endif

        private static string BuildBridgeDiagnostic(bool bridgeReady, string bridgeLastError)
        {
            if (bridgeReady)
                return "Pie JS bridge is initialized.";

            if (!string.IsNullOrWhiteSpace(bridgeLastError))
                return "Pie JS bridge failed to initialize: " + bridgeLastError;

            if (PieBridge.Instance == null)
                return "PieBridge instance is not available. Open Tools > Pie > Pie Chat or add a PieRunner, then retry.";

            return "PieBridge exists but is not initialized. Check PuerTS 2.2.2 V8 runtime, the packaged Resources/pie/core.bytes TextAsset, and the Unity log.";
        }

        private static string BuildScriptHostDiagnostic(bool bridgeReady, bool scriptHostReady, string bridgeLastError)
        {
            if (!bridgeReady)
            {
                if (!string.IsNullOrWhiteSpace(bridgeLastError))
                    return "Unity script host is unavailable because the Pie JS bridge failed to initialize: " + bridgeLastError;
                return "Unity script host is unavailable because the Pie JS bridge is not initialized.";
            }

            if (scriptHostReady)
                return "Unity script host is installed and ready.";

            return "Unity script host is unavailable even though the Pie JS bridge initialized. Check the packaged runtime bundle and Unity log.";
        }

        private static int CountActive(System.Collections.Generic.IEnumerable<int> ids)
        {
            var count = 0;
            if (ids != null) foreach (var _ in ids) count++;
            return count;
        }

        private static string GetScriptingBackendName() =>
#if ENABLE_IL2CPP
            "IL2CPP";
#else
            "Mono";
#endif

        private const string UnauthorizedJson = "{\"ok\":false,\"errorCode\":\"RPC_UNAUTHORIZED\",\"error\":\"RPC_UNAUTHORIZED: missing or invalid X-Pie-Token.\"}";

        private static string SanitizeRemoteBindHost(string raw)
        {
            var val = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(val) || val[0] == '-') return "";
            for (var i = 0; i < val.Length; i++)
            {
                var c = val[i];
                if (c <= 0x20 || c == '/' || c == '\\' || c == '?' || c == '#' || c == '@') return "";
            }
            return val;
        }

        private static string ResolveRemoteBindHost()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
#if !UNITY_EDITOR
            if (!Debug.isDebugBuild) return "";
#endif
            try
            {
                var args = Environment.GetCommandLineArgs();
                for (var i = 0; i < args.Length - 1; i++)
                    if (string.Equals(args[i], "-pieRpcBindHost", StringComparison.OrdinalIgnoreCase))
                        return SanitizeRemoteBindHost(args[i + 1]);
            }
            catch { }
            try
            {
                var allow = (Environment.GetEnvironmentVariable("PIE_UNITY_RPC_ALLOW_REMOTE") ?? "").Trim();
                if (allow == "1" || string.Equals(allow, "true", StringComparison.OrdinalIgnoreCase))
                {
                    var envHost = Environment.GetEnvironmentVariable("PIE_UNITY_RPC_BIND_HOST");
                    return SanitizeRemoteBindHost(string.IsNullOrWhiteSpace(envHost) ? "+" : envHost);
                }
            }
            catch { }
#endif
            return "";
        }

        private static bool TryStartPortRange(string remoteHost, out HttpListener started, out int boundPort)
        {
            var isRemote = !string.IsNullOrEmpty(remoteHost);
            var isWildcard = isRemote && (remoteHost == "+" || remoteHost == "*" || remoteHost == "0.0.0.0" || remoteHost == "[::]" || string.Equals(remoteHost, "[::1]", StringComparison.OrdinalIgnoreCase));
            for (var port = PieUnityCapabilitiesConstants.DefaultPort; port <= PieUnityCapabilitiesConstants.MaxPort; port++)
            {
                HttpListener listener = null;
                try
                {
                    listener = new HttpListener();
                    if (isRemote) listener.Prefixes.Add($"http://{remoteHost}:{port}/");
                    if (!isRemote || !isWildcard)
                    {
                        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                        listener.Prefixes.Add($"http://localhost:{port}/");
                    }
                    listener.Start();
                    started = listener;
                    boundPort = port;
                    return true;
                }
                catch { try { listener?.Close(); } catch { } }
            }
            started = null;
            boundPort = PieUnityCapabilitiesConstants.DefaultPort;
            return false;
        }

        private static HttpListener StartListener()
        {
            var remoteHost = ResolveRemoteBindHost();
            var wantRemote = !string.IsNullOrEmpty(remoteHost)
                && !string.Equals(remoteHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(remoteHost, "localhost", StringComparison.OrdinalIgnoreCase);
            if (wantRemote && TryStartPortRange(remoteHost, out var remoteListener, out var remotePort))
            {
                _port = remotePort; _boundHost = remoteHost; _remoteRpcEnabled = true;
                return remoteListener;
            }
            if (wantRemote)
                PieDiagnostics.Warning($"[PieDevRpcServer] Remote bind '{remoteHost}' unavailable across {PieUnityCapabilitiesConstants.DefaultPort}-{PieUnityCapabilitiesConstants.MaxPort}; falling back to loopback.");
            if (TryStartPortRange("", out var localListener, out var localPort))
            {
                _port = localPort; _boundHost = "localhost"; _remoteRpcEnabled = false;
                return localListener;
            }
            throw new InvalidOperationException($"No available port in {PieUnityCapabilitiesConstants.DefaultPort}-{PieUnityCapabilitiesConstants.MaxPort}");
        }

        private const int MaxRequestBodyBytes = 8 * 1024 * 1024;

        private static bool TryReadJsonObjectBody(
            HttpListenerRequest request,
            CancellationToken serverToken,
            out string body,
            out int statusCode,
            out string errorCode,
            out string error)
        {
            body = "{}";
            statusCode = 200;
            errorCode = "";
            error = "";
            if (request.ContentLength64 > MaxRequestBodyBytes)
            {
                statusCode = 413;
                errorCode = "PAYLOAD_TOO_LARGE";
                error = $"Request body exceeds {MaxRequestBodyBytes} bytes.";
                return false;
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var remainingMs = MaxRequestBodyReadTimeoutMs - (int)deadline.ElapsedMilliseconds;
                if (remainingMs <= 0)
                {
                    statusCode = 408;
                    errorCode = "REQUEST_TIMEOUT";
                    error = $"Timed out reading request body after {MaxRequestBodyReadTimeoutMs}ms.";
                    return false;
                }

                int read;
                try
                {
                    var readTask = request.InputStream.ReadAsync(chunk, 0, chunk.Length, serverToken);
                    var delayTask = Task.Delay(remainingMs, serverToken);
                    var completed = Task.WhenAny(readTask, delayTask).GetAwaiter().GetResult();
                    if (completed != readTask)
                    {
                        try { request.InputStream.Close(); } catch { }
                        if (serverToken.IsCancellationRequested)
                        {
                            statusCode = 503;
                            errorCode = "SERVER_STOPPING";
                            error = "Dev RPC server is stopping.";
                            return false;
                        }
                        statusCode = 408;
                        errorCode = "REQUEST_TIMEOUT";
                        error = $"Timed out reading request body after {MaxRequestBodyReadTimeoutMs}ms.";
                        return false;
                    }
                    read = readTask.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    statusCode = 503;
                    errorCode = "SERVER_STOPPING";
                    error = "Dev RPC server is stopping.";
                    return false;
                }

                if (read <= 0)
                    break;

                if (buffer.Length + read > MaxRequestBodyBytes)
                {
                    statusCode = 413;
                    errorCode = "PAYLOAD_TOO_LARGE";
                    error = $"Request body exceeds {MaxRequestBodyBytes} bytes.";
                    return false;
                }
                buffer.Write(chunk, 0, read);
            }

            var raw = Encoding.UTF8.GetString(buffer.ToArray());
            if (string.IsNullOrWhiteSpace(raw))
            {
                body = "{}";
                return true;
            }

            if (!IsWellFormedJsonObject(raw))
            {
                statusCode = 400;
                errorCode = "INVALID_JSON";
                error = "Request body must be a valid JSON object.";
                return false;
            }

            body = raw;
            return true;
        }

        private static bool IsWellFormedJsonObject(string raw)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[trimmed.Length - 1] != '}')
                return false;
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var i = 0; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                if (inString)
                {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                    if (c == '"') { inString = false; continue; }
                    if (c < 0x20) return false;
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '{' || c == '[')
                {
                    depth++;
                    continue;
                }
                if (c == '}' || c == ']')
                {
                    depth--;
                    if (depth < 0) return false;
                    if (depth == 0 && i != trimmed.Length - 1) return false;
                }
            }
            return !inString && depth == 0;
        }

        private static string BuildCapabilityEnvelope(string kind, string name, string argsJson)
        {
            string resultJson;
            string error;
            bool handlerInvoked;
            var ok = string.Equals(kind, "tool", StringComparison.OrdinalIgnoreCase)
                ? PieUnityCapabilityRegistry.TryInvokeTool(name, argsJson, out resultJson, out error, out handlerInvoked)
                : PieUnityCapabilityRegistry.TryInvokeRpc(name, argsJson, out resultJson, out error, out handlerInvoked);

            // The registry could not dispatch this name (never registered, or a
            // stale entry claimed it): fall back to the legacy method table so
            // editor-window RPCs such as interaction.* keep working through
            // both HTTP routes. The fallback runs ONLY when no handler executed
            // (structured dispatch outcome) — handler failures never re-run, so
            // side effects cannot double-execute regardless of error text.
            if (!ok && !handlerInvoked)
            {
                var legacy = PieDevRpc.InvokeMethod(name, argsJson, "http:/" + kind);
                var legacyResponse = JsonUtility.FromJson<PieDevRpcResponse>(legacy);
                if (legacyResponse != null && legacyResponse.ok)
                {
                    ok = true;
                    resultJson = string.IsNullOrEmpty(legacyResponse.resultJson) ? "null" : legacyResponse.resultJson;
                    error = "";
                }
                else
                {
                    resultJson = "null";
                    error = legacyResponse?.error ?? error;
                }
            }

            return BuildEnvelope(kind, name, ok, resultJson, ok ? "" : (error ?? "Unknown error"));
        }

        // Shared long-poll path for script-task-backed tools (unity_script_run,
        // game_use_run): start on the main thread, poll status, stop on
        // completion/cancellation. game_use_run rides the same channel so Chat
        // and RPC clients observe identical frame gates and cancellation.
        private static string HandleScriptTaskTool(string toolName, Func<string, string> start, string argsJson, CancellationToken token)
        {
            var taskId = "";
            try
            {
                var statusJson = PieDevRpcDispatcher.InvokeSync(
                    () => start(argsJson),
                    ScriptRunMainThreadTimeoutMs);

                var watchdog = System.Diagnostics.Stopwatch.StartNew();
                var initialStatus = JsonUtility.FromJson<ScriptRunStatusPayload>(statusJson ?? "{}");
                // Give the JS host a short chance to publish its own TOTAL_TIMEOUT
                // status before reporting an unknown transport state.
                var deadlineMs = (initialStatus != null && initialStatus.totalTimeoutMs > 0 ? initialStatus.totalTimeoutMs : 30000) + 1000L;
                while (true)
                {
                    if (watchdog.ElapsedMilliseconds > deadlineMs)
                        throw new TimeoutException("Unity script run wall-clock watchdog expired.");
                    var status = JsonUtility.FromJson<ScriptRunStatusPayload>(statusJson ?? "{}") ?? new ScriptRunStatusPayload();
                    if (!string.IsNullOrWhiteSpace(status.taskId))
                        taskId = status.taskId;

                    if (status.done || IsTerminalScriptRunStatus(status.status))
                    {
                        var ok = string.Equals(status.status, "completed", StringComparison.Ordinal);
                        var error = ok ? "" : (status.errorMessage ?? status.status ?? "Unity script run failed.");
                        return BuildEnvelopeOnMainThread("tool", toolName, ok, statusJson, error);
                    }

                    if (token.IsCancellationRequested)
                    {
                        TryCancelUnityScriptRun(taskId, "Dev RPC server is stopping.");
                        return BuildScriptRunFailure(toolName, taskId, "cancelled", "CANCELLED", "Dev RPC server is stopping.");
                    }

                    Thread.Sleep(ScriptRunPollIntervalMs);
                    statusJson = PieDevRpcDispatcher.InvokeSync(
                        () => PieUnityCapabilitiesBootstrap.GetUnityScriptRunStatus(taskId),
                        ScriptRunMainThreadTimeoutMs);
                }
            }
            catch (Exception ex)
            {
                TryCancelUnityScriptRun(taskId, ex.Message);
                return BuildScriptRunFailure(toolName, taskId, "failed", ex is TimeoutException ? "HOST_TIMEOUT" : "HOST_ERROR", ex.Message);
            }
        }

        // Transport terminal state must not call Unity, PuerTS, or the main-thread dispatcher.
        private static string BuildScriptRunFailure(string toolName, string taskId, string status, string code, string message)
        {
            var result = "{\"taskId\":\"" + EscapeJson(taskId ?? "") + "\",\"done\":true,\"status\":\"" + status
                + "\",\"errorCode\":\"" + code + "\",\"errorMessage\":\"" + EscapeJson(message ?? "") + "\",\"executionStateUnknown\":true}";
            return "{\"ok\":false,\"kind\":\"tool\",\"name\":\"" + EscapeJson(toolName ?? "") + "\",\"result\":\"" + EscapeJson(result)
                + "\",\"errorCode\":\"" + code + "\",\"error\":\"" + EscapeJson(message ?? "") + "\"}";
        }

        private static string BuildEnvelopeOnMainThread(string kind, string name, bool ok, string resultJson, string error)
        {
            return PieDevRpcDispatcher.InvokeSync(
                () => BuildEnvelope(kind, name, ok, resultJson, error),
                ScriptRunMainThreadTimeoutMs);
        }

        private static bool IsTerminalScriptRunStatus(string status)
        {
            return string.Equals(status, "completed", StringComparison.Ordinal)
                || string.Equals(status, "failed", StringComparison.Ordinal)
                || string.Equals(status, "cancelled", StringComparison.Ordinal);
        }

        private static void TryCancelUnityScriptRun(string taskId, string reason)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                return;

            try
            {
                PieDevRpcDispatcher.InvokeSync(
                    () => PieUnityCapabilitiesBootstrap.CancelUnityScriptRun(taskId, reason ?? "Unity script run cancelled."),
                    ScriptRunMainThreadTimeoutMs);
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }

        private static string BuildEnvelope(string kind, string name, bool ok, string resultJson, string error, string errorCode = "CAPABILITY_ERROR")
        {
            var envelope = new PieUnityEnvelope
            {
                ok = ok,
                instanceId = PieUnityCapabilityRegistry.InstanceId,
                projectPath = PieUnityCapabilityRegistry.ProjectPath,
                mode = PieUnityCapabilityRegistry.Mode,
                kind = kind,
                name = name ?? "",
                result = resultJson ?? "null",
                error = ok ? "" : (error ?? "Unknown error"),
                errorCode = ok ? "" : (errorCode ?? "CAPABILITY_ERROR"),
                serverAvailability = GetSafeAvailabilityNoticeJson(),
            };

            if (!envelope.ok)
            {
                PieDiagnostics.Warning($"[PieDevRpcServer] {kind} {name} failed: {envelope.error}");
            }
            return JsonUtility.ToJson(envelope);
        }

        private static string GetSafeAvailabilityNoticeJson()
        {
            try { return PieUnityAvailability.GetAvailabilityNoticeJson(); } catch { return ""; }
        }

        private static System.Collections.Generic.Dictionary<string, string> ParseQueryString(string query)
        {
            var result = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(query))
                return result;

            var trimmed = query.TrimStart('?');
            var parts = trimmed.Split('&');
            for (var i = 0; i < parts.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(parts[i]))
                    continue;
                var pair = parts[i].Split(new[] { '=' }, 2);
                var key = Uri.UnescapeDataString(pair[0] ?? "");
                var value = pair.Length > 1 ? Uri.UnescapeDataString(pair[1] ?? "") : "";
                if (!string.IsNullOrWhiteSpace(key))
                    result[key] = value;
            }

            return result;
        }

        private static void WriteJson(HttpListenerResponse response, int statusCode, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json ?? "{}");
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentEncoding = Encoding.UTF8;
            response.ContentLength64 = bytes.LongLength;
            using var output = response.OutputStream;
            output.Write(bytes, 0, bytes.Length);
        }

        private static void TryWriteJson(HttpListenerResponse response, int statusCode, string json)
        {
            try { WriteJson(response, statusCode, json); }
            catch { try { response.Abort(); } catch { } }
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            var sb = new StringBuilder(value.Length + 16);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static bool IsAuthorized(HttpListenerRequest request)
        {
            var expected = AuthToken;
            var actual = request.Headers["X-Pie-Token"] ?? "";
            if (string.IsNullOrWhiteSpace(expected)) return false;
            var diff = actual.Length ^ expected.Length;
            for (var i = 0; i < expected.Length; i++)
                diff |= expected[i] ^ (i < actual.Length ? actual[i] : 0);
            return diff == 0;
        }

        private static string GenerateAuthToken() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    }
}

namespace Pie
{
    using System;
    using UnityEngine;

    // Merged from Runtime/PieInteractionModels.cs
    [Serializable]
    public class PieInteractionRequest
    {
        public string type;
        public string id;
        public string message;
        public string level;
        public string prompt;
        public string detail;
        public string placeholder;
        public string prefill;
        public string[] options;
        public int timeoutMs;
    }

    [Serializable]
    public class PieInteractionResponse
    {
        public string type;
        public bool acknowledged;
        public string id;
        public string selection;
        public bool confirmed;
        public string value;
        public bool unavailable;
        public string message;
        public bool timedOut;
        public bool skipped;

        public static string ToJson(PieInteractionResponse response)
        {
            return JsonUtility.ToJson(response ?? new PieInteractionResponse());
        }

        public static string Unavailable(string type, string id, string message)
        {
            return ToJson(new PieInteractionResponse
            {
                type = type,
                id = id,
                unavailable = true,
                message = message,
            });
        }
    }
}

namespace Pie
{
    // Merged from Runtime/UnityCapabilities/PieUnityAvailability.cs
    public static class PieUnityAvailability
    {
        public static string GetAvailabilityNoticeJson()
        {
#if UNITY_EDITOR
            if (PieDevRpcDispatcher.MainThreadId >= 0 && PieDevRpcDispatcher.CurrentThreadId != PieDevRpcDispatcher.MainThreadId)
            {
                return "";
            }

            if (UnityEditor.EditorApplication.isCompiling)
            {
                return "{\"status\":\"temporarily_unavailable\",\"reason\":\"compiling\",\"message\":\"Unity is compiling scripts. Wait for compilation to finish and retry.\"}";
            }

            if (UnityEditor.EditorApplication.isUpdating)
            {
                return "{\"status\":\"temporarily_unavailable\",\"reason\":\"updating\",\"message\":\"Unity is refreshing assets or updating the editor state. Retry shortly.\"}";
            }
#endif
            return "";
        }
    }
}

namespace Pie
{
    using System;
    using UnityEngine;

    // Merged from Runtime/UnityCapabilities/PieUnityCapabilitiesBootstrap.cs
    public static partial class PieUnityCapabilitiesBootstrap
    {
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
        private static Func<string, string> _editorResumeSessionHandler;
        private static string _productName = "";
        private static string _unityProductName = "";
        private static string _applicationIdentifier = "";
        private static DateTime _nextEditorHeartbeatUtc = DateTime.MinValue;
        private static DateTime _nextRuntimeHeartbeatUtc = DateTime.MinValue;
        private static string _editorInstanceId = "";
        private static string _editorProjectPath = "";
        private static string _runtimeInstanceId = "";
        private static string _runtimeProjectPath = "";
        public static string ProductName => _productName;
        public static string UnityProductName => _unityProductName;
        public static string ApplicationIdentifier => _applicationIdentifier;

        [Serializable]
        private sealed class RuntimeInstallSkillPayload
        {
            public string name;
            public string content;
        }

        [Serializable]
        private sealed class TextPayload
        {
            public string text;
            public int limit = 20;
            public string sessionId;
            public string name;
        }

        [Serializable]
        private sealed class LogReadPayload
        {
            public string source = "active";
            public int tailLines = 200;
            public int maxBytes = 65536;
            public string contains = "";
        }

        [Serializable]
        private sealed class ScriptTaskPayload
        {
            public string taskId;
            public string reason;
        }

        public static void InitializeEditor()
        {
            var projectPath = GetProjectPath();
            _productName = DeriveProjectName(projectPath);
            CaptureUnityApplicationMetadata();
            _nextEditorHeartbeatUtc = DateTime.UtcNow.Add(HeartbeatInterval);
            var instanceId = BuildInstanceId(projectPath, "editor", _productName);
            _editorInstanceId = instanceId;
            _editorProjectPath = projectPath;
            PieUnityCapabilityRegistry.ConfigureContext(instanceId, projectPath, "editor");
            PieUnityInstanceRegistry.Register(instanceId, projectPath, _productName, "editor", PieDevRpcServer.Port, PieDevRpcServer.AuthToken, GetUnityProductName(), GetApplicationIdentifier());
            RegisterSharedCapabilities(isEditor: true);
            PieUnityEditorAuthoring.RegisterEditorTools();
        }

        public static void InitializeRuntime(PieRunner runner)
        {
            var projectPath = GetProjectPath(runner != null ? runner.ProjectRootOverride : null);
            _productName = DeriveProjectName(projectPath);
            CaptureUnityApplicationMetadata();
            _nextRuntimeHeartbeatUtc = DateTime.UtcNow.Add(HeartbeatInterval);
            var instanceId = BuildInstanceId(projectPath, "runtime", _productName);
            _runtimeInstanceId = instanceId;
            _runtimeProjectPath = projectPath;
            PieUnityCapabilityRegistry.ConfigureContext(instanceId, projectPath, "runtime");
            PieUnityInstanceRegistry.Register(instanceId, projectPath, _productName, "runtime", PieDevRpcServer.Port, PieDevRpcServer.AuthToken, GetUnityProductName(), GetApplicationIdentifier());
            RegisterSharedCapabilities(isEditor: false);
            RegisterRuntimeCapabilities(runner, projectPath);
        }

        public static void Heartbeat()
        {
            if (!string.IsNullOrWhiteSpace(_runtimeInstanceId))
            {
                HeartbeatRuntime();
                return;
            }

            HeartbeatEditor();
        }

        public static void HeartbeatEditor()
        {
            var now = DateTime.UtcNow;
            if (now < _nextEditorHeartbeatUtc)
                return;

            _nextEditorHeartbeatUtc = now.Add(HeartbeatInterval);
            CaptureUnityApplicationMetadata();
            if (string.IsNullOrWhiteSpace(_editorInstanceId))
                return;
            PieUnityInstanceRegistry.RegisterHeartbeatAsync(
                _editorInstanceId,
                _editorProjectPath,
                _productName,
                "editor",
                PieDevRpcServer.Port,
                PieDevRpcServer.AuthToken,
                GetUnityProductName(),
                GetApplicationIdentifier());
        }

        public static void HeartbeatRuntime()
        {
            var now = DateTime.UtcNow;
            if (now < _nextRuntimeHeartbeatUtc)
                return;

            _nextRuntimeHeartbeatUtc = now.Add(HeartbeatInterval);
            CaptureUnityApplicationMetadata();
            if (string.IsNullOrWhiteSpace(_runtimeInstanceId))
                return;
            PieUnityInstanceRegistry.RegisterHeartbeatAsync(
                _runtimeInstanceId,
                _runtimeProjectPath,
                _productName,
                "runtime",
                PieDevRpcServer.Port,
                PieDevRpcServer.AuthToken,
                GetUnityProductName(),
                GetApplicationIdentifier());
        }

        public static void Shutdown()
        {
            ShutdownAll();
        }

        public static void ShutdownEditor()
        {
            if (string.IsNullOrWhiteSpace(_editorInstanceId))
                return;

            PieUnityInstanceRegistry.Unregister(_editorInstanceId);
            _editorInstanceId = "";
            _editorProjectPath = "";
            _nextEditorHeartbeatUtc = DateTime.MinValue;
        }

        public static void ShutdownRuntime()
        {
            PieBehaviorTreeRuntime.StopAll();
            if (string.IsNullOrWhiteSpace(_runtimeInstanceId))
                return;

            PieUnityInstanceRegistry.Unregister(_runtimeInstanceId);
            PieUnityCapabilityRegistry.UnregisterRuntimeRunnerCapabilities();
            _runtimeInstanceId = "";
            _runtimeProjectPath = "";
            _nextRuntimeHeartbeatUtc = DateTime.MinValue;
        }

        public static void ShutdownAll()
        {
            ShutdownRuntime();
            ShutdownEditor();
        }

        private static void RegisterSharedCapabilities(bool isEditor)
        {
            PieUnityCapabilityRegistry.RegisterRpc(
                "rpc.list",
                "rpc",
                "List registered low-level RPC methods.",
                isEditor ? "editor" : "runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => BuildRpcListJson());

            // The live PieBridge owns tick-probe data and registers legacy
            // PieDevRpc methods. Mirror those methods in the manifest-backed
            // registry as well: HTTP clients (pie-unity-rpc) select candidates by
            // manifest capability before issuing /rpc/<method>, so legacy-only
            // registrations are unreachable and surface as the historical
            // "Capability not found: perf.*" retry storms. Dispatch stays in
            // PieBridge/PieDevRpc; these wrappers only forward method/name and args.
            RegisterTickPerformanceCapabilities();

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_project_inspect",
                "unity",
                "Inspect the current Unity project/runtime context, including render pipeline, active scene, and AGENTS.md status.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => PieUnityContextSnapshot.BuildJson(isEditor, PieUnityCapabilityRegistry.ProjectPath),
                capabilityKind: "inspect");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_query",
                "unity",
                "Query Unity objects and return structured refs.",
                "editor+runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "scope", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "path", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "type", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "limit", type = "integer", required = false },
                },
                PieUnityHostRuntime.QueryJson,
                capabilityKind: "query");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_object_inspect",
                "unity",
                "Inspect one explicit Unity scene object ref returned by unity_scene_query or unity_scene_object_edit.",
                "editor+runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "target", type = "object", required = true },
                },
                PieUnityHostRuntime.InspectJson,
                capabilityKind: "inspect");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_object_edit",
                "unity",
                "Edit one Unity scene object with an explicit mutation patch. Supported actions: create_scene_object, destroy_scene_object, set_transform, set_active, set_parent, set_name, set_tag_layer, add_component, remove_component, set_component_enabled, set_component_property. Existing-object actions require an explicit target ref. Use unity_scene_query/unity_scene_object_inspect for reads.",
                "editor+runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "action", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "target", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "primitiveType", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "parentRef", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "parentName", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "active", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "tag", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "layer", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "componentType", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "enabled", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "propertyName", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "value", type = "any", required = false },
                    new PieUnityParameterDescriptor { name = "applyPosition", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "x", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "y", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "z", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "applyRotation", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "rotX", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "rotY", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "rotZ", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "applyScale", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "scaleX", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "scaleY", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "scaleZ", type = "number", required = false },
                },
                PieUnityHostRuntime.ApplyJson,
                capabilityKind: "mutate");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_log_read",
                "unity.log",
                "Read Unity/Pie logs for diagnostics. source may be active, editor, player, or pie. Use after compile/runtime errors instead of guessing.",
                "editor+runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "source", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "tailLines", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "maxBytes", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "contains", type = "string", required = false },
                },
                ReadUnityLogJson,
                capabilityKind: "inspect");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_refresh",
                "unity",
                "Refresh Unity host state. In the editor this refreshes assets; in runtime it is a no-op.",
                "editor+runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => PieUnityHostRuntime.RefreshJson(),
                capabilityKind: "host");

            RegisterScriptCapabilities();
            PieBehaviorTreeBootstrap.RegisterCapabilities(isEditor);
        }

        private static void RegisterTickPerformanceCapabilities()
        {
            // Registry handlers must return the RAW result JSON of the wrapped
            // legacy method, not its {ok,method,resultJson,error} envelope: the
            // registry/server layers treat any returned string as success, so a
            // failing or missing legacy handler would otherwise hide behind an
            // outer success. Throw on envelope failure so dispatch records a
            // handler failure (handlerInvoked=true) instead of falling through
            // or re-running side effects.
            Func<string, string> forward(string method)
            {
                return argsJson =>
                {
                    var envelopeJson = PieDevRpc.InvokeLegacyMethod(method, argsJson, "perf.capability");
                    var envelope = JsonUtility.FromJson<PieDevRpcEnvelope>(envelopeJson);
                    if (envelope == null || !envelope.ok)
                        throw new Exception(string.IsNullOrEmpty(envelope?.error) ? $"{method} failed" : envelope.error);
                    return string.IsNullOrEmpty(envelope.resultJson) ? "null" : envelope.resultJson;
                };
            }

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.set_enabled",
                "perf",
                "Enable or disable Pie tick performance probes on the live bridge owner.",
                "editor+runtime",
                false,
                false,
                null,
                new[] { new PieUnityParameterDescriptor { name = "enabled", type = "boolean", required = true } },
                forward("perf.set_enabled"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.get_report",
                "perf",
                "Read the live bridge owner's tick performance report.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.get_report"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.frames.get_report",
                "perf",
                "Read the bounded native-frame performance report.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.frames.get_report"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.frames.get_summary",
                "perf",
                "Read the bounded native-frame performance summary.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.frames.get_summary"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.reset",
                "perf",
                "Reset tick performance probes on the live bridge owner.",
                "editor+runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.reset"),
                requiresMainThread: true);
        }

        [Serializable]
        private sealed class PieDevRpcEnvelope
        {
            public bool ok;
            public string resultJson;
            public string error;
        }

        private static void RegisterRuntimeCapabilities(PieRunner runner, string projectPath)
        {
            if (runner == null)
                return;

            PieUnityCapabilityRegistry.RegisterRpc(
                "runner.get_state",
                "runtime",
                "Get current runtime runner state.",
                "runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => runner.BuildRuntimeRpcStateJson());

            PieUnityCapabilityRegistry.RegisterRpc(
                "runner.get_policy", "runtime", "Get the effective primary-agent permission policy.",
                "runtime", true, false, null, new PieUnityParameterDescriptor[0],
                _ => runner.GetRuntimePolicyJson());

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_send",
                "chat",
                "Send a chat message through the active runtime runner.",
                "runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "text", type = "string", required = true },
                },
                runner.DevRpcChatSend);

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_abort",
                "chat",
                "Abort the active runtime runner turn and return the runner state.",
                "runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => { runner.Abort(); return runner.BuildRuntimeRpcStateJson(); });

            // Tool kind (not rpc) so editor- and player-side callers use the
            // same `tool skills_install` syntax; runner-exclusive registration
            // unchanged (UnregisterRuntimeRunnerCapabilities still removes them).
            PieUnityCapabilityRegistry.RegisterTool(
                "skills_reload",
                "skills",
                "Rescan skill sources (filesystem layers + baked manifest) and re-emit the skill list.",
                "runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => "{\"dispatched\":" + (runner.ReloadSkills() ? "true" : "false") + "}");

            PieUnityCapabilityRegistry.RegisterTool(
                "skills_install",
                "skills",
                "Install a skill into the player-writable layer (persistentDataPath/.agents/skills) and reload.",
                "runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "content", type = "string", required = true },
                },
                argsJson =>
                {
                    var payload = JsonUtility.FromJson<RuntimeInstallSkillPayload>(argsJson ?? "{}") ?? new RuntimeInstallSkillPayload();
                    return runner.InstallSkill(payload.name, payload.content);
                });

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_state",
                "chat",
                "Get runtime chat state.",
                "runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => runner.BuildRuntimeRpcStateJson());

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_messages",
                "chat",
                "Get recent runtime chat messages.",
                "runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "limit", type = "integer", required = false },
                },
                runner.DevRpcChatGetMessages);
        }

        private static string ResolveLogSource(string source)
        {
            if (string.Equals(source, "active", StringComparison.OrdinalIgnoreCase))
            {
#if UNITY_EDITOR
                return "editor";
#else
                return "player";
#endif
            }
            if (string.Equals(source, "editor", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "player", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "pie", StringComparison.OrdinalIgnoreCase))
                return source.ToLowerInvariant();
            throw new InvalidOperationException(
                "Unsupported log source: " + source + ". Valid sources: active, editor, player, pie.");
        }
    }
}

namespace Pie
{
    using System;
    using UnityEngine;

    // Merged from Runtime/UnityCapabilities/PieUnityCapabilitiesBootstrap.Registrations.cs
    public static partial class PieUnityCapabilitiesBootstrap
    {
        public static void RegisterEditorWindowCapabilities(
            Func<string> getState,
            Func<string, string> send,
            Func<string, string> getMessages,
            Func<string, string> resumeSession)
        {
#if UNITY_EDITOR
            _editorResumeSessionHandler = resumeSession;
            PieUnityCapabilityRegistry.RegisterTool(
                "chat_send",
                "chat",
                "Send a chat message to Pie Chat.",
                "editor",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "text", type = "string", required = true },
                },
                send);

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_state",
                "chat",
                "Get Pie Chat state.",
                "editor",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => getState());

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_messages",
                "chat",
                "Get recent Pie Chat messages.",
                "editor",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "limit", type = "integer", required = false },
                },
                getMessages);

            PieUnityCapabilityRegistry.RegisterTool(
                "session_new",
                "session",
                "Create a new session in Pie Chat.",
                "editor",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => send("{\"text\":\"/new\"}"));

            PieUnityCapabilityRegistry.RegisterTool(
                "session_resume",
                "session",
                "Resume a session by id in Pie Chat.",
                "editor",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "sessionId", type = "string", required = true },
                },
                ResumeSessionViaChat);

            PieUnityCapabilityRegistry.RegisterTool(
                "session_tree",
                "session",
                "Show the current session tree in Pie Chat.",
                "editor",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => send("{\"text\":\"/tree\"}"));

#endif
        }

        private static void RegisterScriptCapabilities()
        {
            PieUnityCapabilityRegistry.RegisterRpc(
                "unity_script_start", "unity.script", "Start an async Unity script task and return its taskId immediately.",
                "editor+runtime", false, false, null,
                new[] { new PieUnityParameterDescriptor { name = "script", type = "string", required = true } },
                StartUnityScriptRun);
            PieUnityCapabilityRegistry.RegisterRpc(
                "unity_script_status", "unity.script", "Get a script task status by taskId.",
                "editor+runtime", true, false, null,
                new[] { new PieUnityParameterDescriptor { name = "taskId", type = "string", required = true } },
                argsJson => GetUnityScriptRunStatus(ReadScriptTaskPayload(argsJson).taskId));
            PieUnityCapabilityRegistry.RegisterRpc(
                "unity_script_cancel", "unity.script", "Cancel a running script task by taskId.",
                "editor+runtime", false, false, null,
                new[] { new PieUnityParameterDescriptor { name = "taskId", type = "string", required = true } },
                argsJson =>
                {
                    var payload = ReadScriptTaskPayload(argsJson);
                    return CancelUnityScriptRun(payload.taskId, payload.reason);
                });
            PieUnityCapabilityRegistry.RegisterTool(
                "unity_script_run",
                "unity.script",
                "Run an async JavaScript task inside the Unity script host. Define export async function run(ctx, args), await host calls, and await ctx.nextFrame()/waitFrames()/waitSeconds() for multi-frame work. Synchronous code cannot be preempted. Do not pass C#, shader source, or raw file contents.",
                "editor+runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "script", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "args", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "totalTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "perStepTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "maxFrames", type = "number", required = false },
                },
                InvokeScriptHostRunUnavailable,
                capabilityKind: "script");
            PieUnityCapabilityRegistry.RegisterTool(
                "game_use_run",
                "unity.script",
                "Run a game-use episode: play the live game toward a goal with a researcher-authored harness (goal/observe/options/status) and a decider (scripted policy or Jev). Returns the episode outcome, evidence and the decision trail.",
                "editor+runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "harnessSource", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "readPath", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "resetPath", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "runInBackground", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "policySource", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "jev", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "maxSeconds", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "totalTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "perStepTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "maxFrames", type = "number", required = false },
                },
                InvokeGameUseRunUnavailable,
                capabilityKind: "script");
        }

        private static ScriptTaskPayload ReadScriptTaskPayload(string argsJson)
        {
            var payload = JsonUtility.FromJson<ScriptTaskPayload>(argsJson ?? "{}") ?? new ScriptTaskPayload();
            if (string.IsNullOrWhiteSpace(payload.taskId))
                throw new InvalidOperationException("taskId is required.");
            return payload;
        }

        private static string ResumeSessionViaChat(string argsJson)
        {
            if (_editorResumeSessionHandler == null)
                throw new InvalidOperationException("session_resume is only available in the Unity Editor.");

            return _editorResumeSessionHandler(argsJson);
        }

        public static string BuildResumeSessionCommandJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<TextPayload>(argsJson ?? "{}") ?? new TextPayload();
            var sessionId = payload.sessionId ?? payload.text ?? "";
            sessionId = sessionId.Trim();
            return JsonUtility.ToJson(new TextPayload
            {
                text = string.IsNullOrEmpty(sessionId) ? "/resume" : "/resume " + sessionId,
            });
        }

        private static string InvokeScriptHostRunUnavailable(string argsJson)
        {
            throw new InvalidOperationException("unity_script_run is asynchronous and must be executed through the dev RPC server or the embedded JS tool surface.");
        }

        private static string InvokeGameUseRunUnavailable(string argsJson)
        {
            throw new InvalidOperationException("game_use_run is asynchronous and must be executed through the dev RPC server or the embedded JS tool surface.");
        }

        public static string StartUnityScriptRun(string argsJson)
        {
            return InvokeScriptHost("run_start", argsJson);
        }

        public static string StartGameUseRun(string argsJson)
        {
            return InvokeScriptHost("game_use_start", argsJson);
        }

        public static string GetUnityScriptRunStatus(string taskId)
        {
            return InvokeScriptHost("run_status", "{\"taskId\":\"" + EscapeJson(taskId ?? "") + "\"}");
        }

        public static string CancelUnityScriptRun(string taskId, string reason)
        {
            return InvokeScriptHost("run_cancel", "{\"taskId\":\"" + EscapeJson(taskId ?? "") + "\",\"reason\":\"" + EscapeJson(reason ?? "") + "\"}");
        }

        private static string InvokeScriptHost(string method, string argsJson)
        {
            var bridge = PieBridge.Instance;
            if (bridge == null || !bridge.IsInitialized)
                bridge = PieBridge.EnsureShared();
            if (bridge == null || !bridge.IsInitialized)
                throw new InvalidOperationException("Unity script host is not initialized.");

            return bridge.InvokeUnityScriptHost(method, argsJson ?? "{}");
        }
    }
}

namespace Pie
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.RegularExpressions;
    using UnityEngine;

    // Merged from Runtime/UnityCapabilities/PieUnityCapabilitiesBootstrap.Logs.cs
    public static partial class PieUnityCapabilitiesBootstrap
    {
        public static string ReadUnityLogJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<LogReadPayload>(argsJson ?? "{}") ?? new LogReadPayload();
            var requestedSource = string.IsNullOrWhiteSpace(payload.source) ? "active" : payload.source.Trim().ToLowerInvariant();
            var resolvedSource = ResolveLogSource(requestedSource);
            var candidates = GetLogCandidates(resolvedSource);
            var selectedPath = "";
            for (var i = 0; i < candidates.Count; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    selectedPath = candidates[i];
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return "{"
                    + "\"source\":\"" + EscapeJson(requestedSource) + "\","
                    + "\"resolvedSource\":\"" + EscapeJson(resolvedSource) + "\","
                    + "\"found\":false,"
                    + "\"path\":\"\","
                    + "\"pieLogPath\":\"" + EscapeJson(NormalizePath(PieDiagnostics.GetLogFilePath())) + "\","
                    + "\"candidates\":[" + JoinQuotedNormalized(candidates) + "],"
                    + "\"content\":\"\""
                    + "}";
            }

            var maxBytes = Mathf.Clamp(payload.maxBytes <= 0 ? 65536 : payload.maxBytes, 1024, 262144);
            var tailLines = Mathf.Clamp(payload.tailLines <= 0 ? 200 : payload.tailLines, 1, 2000);
            var content = ReadTailText(selectedPath, maxBytes, out var fileLength);
            if (!string.IsNullOrWhiteSpace(payload.contains))
                content = FilterLinesContaining(content, payload.contains);
            content = TailLines(content, tailLines);
            var truncated = fileLength > maxBytes;

            return "{"
                + "\"source\":\"" + EscapeJson(requestedSource) + "\","
                + "\"resolvedSource\":\"" + EscapeJson(resolvedSource) + "\","
                + "\"found\":true,"
                + "\"path\":\"" + EscapeJson(NormalizePath(selectedPath)) + "\","
                + "\"pieLogPath\":\"" + EscapeJson(NormalizePath(PieDiagnostics.GetLogFilePath())) + "\","
                + "\"bytes\":" + fileLength + ","
                + "\"truncated\":" + (truncated ? "true" : "false") + ","
                + "\"content\":\"" + EscapeJson(content) + "\""
                + "}";
        }

        private static List<string> GetLogCandidates(string source)
        {
            var candidates = new List<string>();
            if (string.Equals(source, "pie", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(PieDiagnostics.GetLogFilePath());
                return candidates;
            }

            if (string.Equals(source, "player", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(Application.consoleLogPath))
                    candidates.Add(Application.consoleLogPath);
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "Player.log"));
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", ProductName, "Player.log"));
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "unity3d", ProductName, "Player.log"));
                return candidates;
            }

#if UNITY_EDITOR_OSX
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "Unity", "Editor.log"));
#elif UNITY_EDITOR_WIN
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "Editor", "Editor.log"));
#elif UNITY_EDITOR_LINUX
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "unity3d", "Editor.log"));
#endif
            if (!string.IsNullOrWhiteSpace(Application.consoleLogPath))
                candidates.Add(Application.consoleLogPath);
            return candidates;
        }

        private static string ReadTailText(string filePath, int maxBytes, out long observedLength)
        {
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var length = stream.Length;
                observedLength = length;
                if (length <= 0)
                    return "";
                var bytesToRead = (int)Math.Min(length, Math.Max(1, maxBytes));
                var seekOffset = length - bytesToRead;
                if (seekOffset > 0)
                    stream.Seek(seekOffset, SeekOrigin.Begin);
                var buffer = new byte[bytesToRead];
                var totalRead = 0;
                while (totalRead < bytesToRead)
                {
                    var read = stream.Read(buffer, totalRead, bytesToRead - totalRead);
                    if (read <= 0)
                        break;
                    totalRead += read;
                }
                var start = 0;
                if (seekOffset > 0)
                {
                    while (start < totalRead && start < 3 && (buffer[start] & 0xC0) == 0x80)
                        start++;
                }
                return Encoding.UTF8.GetString(buffer, start, totalRead - start);
            }
        }

        private static string TailLines(string text, int maxLines)
        {
            var lines = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            var start = Math.Max(0, lines.Length - Math.Max(1, maxLines));
            var result = new List<string>();
            for (var i = start; i < lines.Length; i++)
                result.Add(lines[i]);
            return string.Join("\n", result.ToArray());
        }

        private static string FilterLinesContaining(string text, string contains)
        {
            var lines = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            var result = new List<string>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)
                    result.Add(lines[i]);
            }
            return string.Join("\n", result.ToArray());
        }

        private static string BuildRpcListJson()
        {
            var descriptors = PieUnityCapabilityRegistry.GetManifestEntries(null, null);
            var items = new List<string>();
            for (var i = 0; i < descriptors.Length; i++)
            {
                var item = descriptors[i];
                if (!string.Equals(item.kind, "rpc", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (item.deprecated)
                    continue;
                items.Add(item.name);
            }

            return "{\"methods\":[" + JoinQuoted(items) + "]}";
        }

        private static string BuildInstanceId(string projectPath, string mode, string productName)
        {
            var safeProject = Regex.Replace(productName ?? "PieUnity", "[^a-zA-Z0-9]", "");
            var hash = ComputeStableHash(projectPath ?? "");
            return $"{safeProject}_{mode}_{hash}";
        }

        private static string DeriveProjectName(string projectPath)
        {
            var normalized = NormalizePath(projectPath).TrimEnd('/');
            var name = Path.GetFileName(normalized);
            return string.IsNullOrWhiteSpace(name) ? "PieUnity" : name;
        }

        private static string GetUnityProductName()
        {
            return string.IsNullOrWhiteSpace(_unityProductName) ? _productName : _unityProductName;
        }

        private static string GetApplicationIdentifier()
        {
            return string.IsNullOrWhiteSpace(_applicationIdentifier) ? "" : _applicationIdentifier;
        }

        private static void CaptureUnityApplicationMetadata()
        {
            try
            {
                _unityProductName = string.IsNullOrWhiteSpace(Application.productName) ? _productName : Application.productName;
                _applicationIdentifier = string.IsNullOrWhiteSpace(Application.identifier) ? "" : Application.identifier;
            }
            catch
            {
                if (string.IsNullOrWhiteSpace(_unityProductName))
                    _unityProductName = _productName;
                if (_applicationIdentifier == null)
                    _applicationIdentifier = "";
            }
        }

        private static string ComputeStableHash(string value)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""));
                return BitConverter.ToString(bytes, 0, 4).Replace("-", "");
            }
        }

        private static string GetProjectPath(string projectRootOverride = null)
        {
            if (!string.IsNullOrWhiteSpace(projectRootOverride))
                return NormalizePath(projectRootOverride);

#if UNITY_EDITOR
            return NormalizePath(Directory.GetParent(Application.dataPath).FullName);
#else
            return NormalizePath(Application.persistentDataPath);
#endif
        }

        private static string NormalizePath(string path)
        {
            return (path ?? "").Replace("\\", "/");
        }

        private static string JoinQuoted(List<string> items)
        {
            var quoted = new string[items.Count];
            for (var i = 0; i < items.Count; i++)
                quoted[i] = "\"" + EscapeJson(items[i]) + "\"";
            return string.Join(",", quoted);
        }

        private static string JoinQuotedNormalized(List<string> items)
        {
            var normalized = new List<string>();
            for (var i = 0; i < items.Count; i++)
                normalized.Add(NormalizePath(items[i]));
            return JoinQuoted(normalized);
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            var sb = new StringBuilder(value.Length + 16);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}

namespace Pie
{
    using System;
    using System.IO;

    // Merged from Runtime/UnityCapabilities/PieUnityCapabilitiesConstants.cs
    public static class PieUnityCapabilitiesConstants
    {
        public const string Version = "0.1.73";
        public const int DefaultPort = 8091;
        public const int MaxPort = 8100;
        public const int RegistryTtlSeconds = 120;
        public const string ServiceName = "pie-unity";
        public const string ManifestSchemaVersion = "2";
        public const string SkillProtocolVersion = "pie-unity-rpc/2";

        private static string UserStateRoot
        {
            get
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                // Environment.SpecialFolder.UserProfile resolves to a read-only
                // location in Android Players. Keep runtime discovery/log state
                // inside Unity's writable app-owned storage instead.
                return UnityEngine.Application.persistentDataPath;
#else
                return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
#endif
            }
        }

        public static string RegistryDirectory =>
            Path.Combine(UserStateRoot, ".pie-unity");

        public static string InstancesDirectory =>
            Path.Combine(RegistryDirectory, "instances");

        public static string SharedLogsDirectory =>
            Path.Combine(UserStateRoot, ".pie", "logs");

        public static string RuntimeLogFilePath =>
            Path.Combine(SharedLogsDirectory, "pie-unity.log");
    }
}

namespace Pie
{
    using System;
    using UnityEngine;

    // Merged from Runtime/UnityCapabilities/PieUnityCapabilitiesModels.cs
    [Serializable]
    public sealed class PieUnityEnvelope
    {
        public bool ok = true;
        public string service = "pie-unity";
        public string version = PieUnityCapabilitiesConstants.Version;
        public string instanceId = "";
        public string projectPath = "";
        public string mode = "";
        public string kind = "";
        public string name = "";
        public string result = "null";
        public string error = "";
        public string errorCode = "";
        public string serverAvailability = "";
    }

    [Serializable]
    public sealed class PieUnityParameterDescriptor
    {
        public string name;
        public string type;
        public bool required;
    }

    [Serializable]
    public sealed class PieUnityCapabilityDescriptor
    {
        public string schemaVersion = PieUnityCapabilitiesConstants.ManifestSchemaVersion;
        public string kind;
        public string name;
        public string ns;
        public string description;
        public string mode;
        public string availableIn;
        public string capabilityKind;
        public string source = "unity_builtin";
        public string hostNamespace = "";
        public string hostDisplayName = "";
        public string owner = "";
        public string writeScope = "";
        public string returns = "";
        public string recommendedWorkflow = "";
        public string[] examples = new string[0];
        public string[] errorCodes = new string[0];
        public bool readOnly;
        public bool deprecated;
        public bool convenience;
        public bool requiresMainThread;
        public bool destructive;
        public bool editorOnly;
        public bool runtimeOnly;
        public bool canTriggerDomainReload;
        public string[] aliases;
        public PieUnityParameterDescriptor[] parameters;
    }

    [Serializable]
    public sealed class PieUnityManifestSummary
    {
        public string service = "pie-unity";
        public string version = PieUnityCapabilitiesConstants.Version;
        public string manifestSchemaVersion = PieUnityCapabilitiesConstants.ManifestSchemaVersion;
        public string skillProtocolVersion = PieUnityCapabilitiesConstants.SkillProtocolVersion;
        public string instanceId = "";
        public string projectPath = "";
        public string projectName = "";
        public string productName = "";
        public string applicationIdentifier = "";
        public string mode = "";
        public string[] namespaces;
        public int stableTools;
        public int deprecatedAliases;
    }

    [Serializable]
    public sealed class PieUnityManifestDetail
    {
        public string service = "pie-unity";
        public string version = PieUnityCapabilitiesConstants.Version;
        public string manifestSchemaVersion = PieUnityCapabilitiesConstants.ManifestSchemaVersion;
        public string skillProtocolVersion = PieUnityCapabilitiesConstants.SkillProtocolVersion;
        public string instanceId = "";
        public string projectPath = "";
        public string projectName = "";
        public string productName = "";
        public string applicationIdentifier = "";
        public string mode = "";
        public string filterNamespace = "";
        public string filterName = "";
        public PieUnityCapabilityDescriptor[] capabilities;
    }

    [Serializable]
    public sealed class PieUnityHealthPayload
    {
        public string service = "pie-unity";
        public string version = PieUnityCapabilitiesConstants.Version;
        public string manifestSchemaVersion = PieUnityCapabilitiesConstants.ManifestSchemaVersion;
        public string skillProtocolVersion = PieUnityCapabilitiesConstants.SkillProtocolVersion;
        public string instanceId = "";
        public string projectPath = "";
        public string projectName = "";
        public string productName = "";
        public string applicationIdentifier = "";
        public string mode = "";
        public int port;
        public string unityVersion = "";
        public string platform = "";
        public string scriptingBackend = "";
        public string graphicsDeviceType = "";
        public string graphicsDeviceName = "";
        public string colorSpace = "";
        public bool isDebugBuild = false;
        public bool remoteRpcEnabled = false;
        public bool running = true;
        public bool ready = true;
        public bool domainReloadPending = false;
        public bool bridgeReady = false;
        public bool scriptHostReady = false;
        public bool hostBridgeReady = false;
        public bool runtimeBridgeReady = false;
        public string bridgeLastError = "";
        public string bridgeDiagnostic = "";
        public string scriptHostDiagnostic = "";
        public string discoverableOwnerMode = "";
        public bool runtimeActive = false;
        public bool editorActive = false;
        public bool editorSuppressedByRuntime = false;
        public bool playModeActive = false;
        public bool isPlayingOrWillChangePlaymode = false;
        public int behaviorTreeActiveCount = 0;
        public int registeredHostCount = 0;
        public string[] registeredHostNamespaces = new string[0];
        public int hostCapabilityCount = 0;
        public string[] hostDiagnostics = new string[0];
        public bool mainThreadResponsive = true;
        public int activeHttpRequests = 0;
        public int activeFileRequests = 0;
        public int activeScriptRuns = 0;
        public string availability = "";
    }

    [Serializable]
    public sealed class PieUnityInstance
    {
        public string instanceId;
        public string projectPath;
        public string projectName;
        public string displayName;
        public string productName;
        public string applicationIdentifier;
        public string mode;
        public int port;
        public string token;
        public int pid;
        public long lastSeenUnix;
        public string version;
        public string packageVersion;
    }

    [Serializable]
    public sealed class PieUnityInstancesPayload
    {
        public string service = "pie-unity";
        public PieUnityInstance[] instances;
    }

    [Serializable]
    public sealed class PieUnityDiscoverableSnapshot
    {
        public PieUnityInstance discoverableOwner;
        public bool runtimeActive = false;
        public bool editorActive = false;
        public bool editorSuppressedByRuntime = false;
    }

    [Serializable]
    public sealed class PieUnityRef
    {
        public string scope = "";
        public string mode = "";
        public string id = "";
        public string path = "";
        public string name = "";
        public string type = "";
        public string scene = "";
        public string parentPath = "";
    }

    [Serializable]
    public sealed class PieUnityQueryPayload
    {
        public string scope = "scene_object";
        public string name = "";
        public string path = "";
        public string type = "";
        public int limit = 20;
    }

    [Serializable]
    public sealed class PieUnityQueryResult
    {
        public string scope = "scene_object";
        public string summary = "";
        public PieUnityRef[] results;
    }

    [Serializable]
    public sealed class PieUnityInspectPayload
    {
        public PieUnityRef target;
    }

    [Serializable]
    public sealed class PieUnityInspectResult
    {
        public string summary = "";
        public PieUnityRef target;
        public bool found;
        public bool activeSelf = true;
        public bool activeInHierarchy = true;
        public int childCount;
        public string[] componentTypes;
        public Vector3 position;
        public Vector3 rotation;
        public Vector3 scale;
    }

    [Serializable]
    public sealed class PieUnityApplyPayload
    {
        public string action = "";
        public PieUnityRef target;
        public string name = "";
        public string primitiveType = "";
        public PieUnityRef parentRef;
        public string parentName = "";
        public bool active = true;
        public string tag = "";
        public int layer = -1;
        public string componentType = "";
        public bool enabled = true;
        public string propertyName = "";
        public bool applyPosition;
        public float x;
        public float y;
        public float z;
        public bool applyRotation;
        public float rotX;
        public float rotY;
        public float rotZ;
        public bool applyScale;
        public float scaleX = 1f;
        public float scaleY = 1f;
        public float scaleZ = 1f;
    }

    [Serializable]
    public sealed class PieUnityApplyResult
    {
        public string action = "";
        public string summary = "";
        public bool deferred;
        public PieUnityRef target;
        public PieUnityRef[] createdRefs;
    }
}

namespace Pie
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using UnityEngine;

    // Merged from Runtime/UnityCapabilities/PieUnityCapabilityRegistry.cs
    public static partial class PieUnityCapabilityRegistry
    {
        private sealed class CapabilityRegistration
        {
            public PieUnityCapabilityDescriptor Descriptor;
            public Func<string, string> Handler;
        }

        private sealed class RuntimeHostRegistration
        {
            public string Namespace = "";
            public string DisplayName = "";
            public readonly HashSet<string> ToolKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> RpcKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> CapabilityNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly Dictionary<string, CapabilityRegistration> RpcMethods = new Dictionary<string, CapabilityRegistration>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, CapabilityRegistration> ToolMethods = new Dictionary<string, CapabilityRegistration>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, RuntimeHostRegistration> RuntimeHosts = new Dictionary<string, RuntimeHostRegistration>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> RuntimeHostDiagnostics = new List<string>();
        private static readonly object SyncRoot = new object();
        private static string _instanceId = "";
        private static string _projectPath = "";
        private static string _mode = "";

        public static void ConfigureContext(string instanceId, string projectPath, string mode)
        {
            lock (SyncRoot)
            {
                _instanceId = instanceId ?? "";
                _projectPath = projectPath ?? "";
                _mode = mode ?? "";
            }
        }

        public static string InstanceId
        {
            get { lock (SyncRoot) return _instanceId; }
        }

        public static string ProjectPath
        {
            get { lock (SyncRoot) return _projectPath; }
        }

        public static string Mode
        {
            get { lock (SyncRoot) return _mode; }
        }

        public static void RegisterRpc(
            string name,
            string ns,
            string description,
            string mode,
            bool readOnly,
            bool deprecated,
            string[] aliases,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string capabilityKind = "host",
            bool convenience = false,
            bool requiresMainThread = true,
            string owner = "",
            string writeScope = "",
            string returns = "",
            string recommendedWorkflow = "",
            string[] examples = null,
            string[] errorCodes = null,
            bool destructive = false,
            bool canTriggerDomainReload = false)
        {
            RegisterBuiltinInternal(
                RpcMethods,
                "rpc",
                name,
                ns,
                description,
                mode,
                readOnly,
                deprecated,
                aliases,
                parameters,
                handler,
                capabilityKind,
                convenience,
                requiresMainThread,
                owner,
                writeScope,
                returns,
                recommendedWorkflow,
                examples,
                errorCodes,
                destructive,
                canTriggerDomainReload);
        }

        public static void RegisterTool(
            string name,
            string ns,
            string description,
            string mode,
            bool readOnly,
            bool deprecated,
            string[] aliases,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string capabilityKind = "host",
            bool convenience = false,
            bool requiresMainThread = true,
            string owner = "",
            string writeScope = "",
            string returns = "",
            string recommendedWorkflow = "",
            string[] examples = null,
            string[] errorCodes = null,
            bool destructive = false,
            bool canTriggerDomainReload = false)
        {
            RegisterBuiltinInternal(
                ToolMethods,
                "tool",
                name,
                ns,
                description,
                mode,
                readOnly,
                deprecated,
                aliases,
                parameters,
                handler,
                capabilityKind,
                convenience,
                requiresMainThread,
                owner,
                writeScope,
                returns,
                recommendedWorkflow,
                examples,
                errorCodes,
                destructive,
                canTriggerDomainReload);
        }

        public static void RegisterProjectTool(
            string name,
            string ns,
            string owner,
            string description,
            bool readOnly,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string writeScope = "project",
            string returns = "",
            string recommendedWorkflow = "",
            string[] examples = null,
            string[] errorCodes = null,
            bool destructive = false,
            bool canTriggerDomainReload = false)
        {
            RegisterTool(
                name,
                ns,
                description,
                "editor",
                readOnly,
                false,
                null,
                parameters,
                handler,
                capabilityKind: "project",
                convenience: false,
                requiresMainThread: true,
                owner: owner,
                writeScope: writeScope,
                returns: returns,
                recommendedWorkflow: recommendedWorkflow,
                examples: examples,
                errorCodes: errorCodes,
                destructive: destructive,
                canTriggerDomainReload: canTriggerDomainReload);
        }

        public static bool TryReplaceRuntimeHost(
            string hostNamespace,
            string hostDisplayName,
            PieUnityCapabilityDescriptor[] descriptors,
            Func<PieUnityCapabilityDescriptor, Func<string, string>> handlerFactory,
            out string error)
        {
            lock (SyncRoot)
            {
                var normalizedNamespace = NormalizeHostNamespace(hostNamespace);
                if (string.IsNullOrWhiteSpace(normalizedNamespace))
                {
                    error = "Runtime host namespace is required.";
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                if (handlerFactory == null)
                {
                    error = $"Runtime host {normalizedNamespace} is missing a handler factory.";
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                var items = descriptors ?? new PieUnityCapabilityDescriptor[0];
                if (items.Length == 0)
                {
                    error = $"Runtime host {normalizedNamespace} did not register any capabilities.";
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                var validationError = ValidateRuntimeHostDescriptors(normalizedNamespace, items);
                if (!string.IsNullOrWhiteSpace(validationError))
                {
                    error = validationError;
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                RemoveRuntimeHostLocked(normalizedNamespace);
                var registration = new RuntimeHostRegistration
                {
                    Namespace = normalizedNamespace,
                    DisplayName = string.IsNullOrWhiteSpace(hostDisplayName) ? normalizedNamespace : hostDisplayName.Trim(),
                };

                for (var i = 0; i < items.Length; i++)
                {
                    var descriptor = CloneDescriptor(items[i]);
                    descriptor.source = "runtime_host";
                    descriptor.hostNamespace = normalizedNamespace;
                    descriptor.hostDisplayName = registration.DisplayName;
                    descriptor.ns = string.IsNullOrWhiteSpace(descriptor.ns) ? normalizedNamespace : descriptor.ns;
                    descriptor.mode = string.IsNullOrWhiteSpace(descriptor.mode) ? "runtime" : descriptor.mode;
                    descriptor.availableIn = descriptor.mode;
                    descriptor.aliases = descriptor.aliases ?? new string[0];
                    descriptor.parameters = descriptor.parameters ?? new PieUnityParameterDescriptor[0];
                    descriptor.examples = descriptor.examples ?? new string[0];
                    descriptor.errorCodes = descriptor.errorCodes ?? new string[0];

                    var handler = handlerFactory(descriptor);
                    if (handler == null)
                    {
                        error = $"Runtime host {normalizedNamespace} did not provide a handler for capability {descriptor.name}.";
                        AppendRuntimeHostDiagnostic(error);
                        RemoveRuntimeHostLocked(normalizedNamespace);
                        return false;
                    }

                    RegisterRegistrationLocked(
                        string.Equals(descriptor.kind, "rpc", StringComparison.OrdinalIgnoreCase) ? RpcMethods : ToolMethods,
                        descriptor,
                        handler,
                        descriptor.kind,
                        descriptor.aliases,
                        registration);
                }

                RuntimeHosts[normalizedNamespace] = registration;
                error = "";
                return true;
            }
        }

        public static void UnregisterRuntimeHost(string hostNamespace)
        {
            lock (SyncRoot)
            {
                RemoveRuntimeHostLocked(NormalizeHostNamespace(hostNamespace));
            }
        }

        public static void ResetRuntimeHosts()
        {
            lock (SyncRoot)
            {
                var namespaces = RuntimeHosts.Keys.ToArray();
                for (var i = 0; i < namespaces.Length; i++)
                    RemoveRuntimeHostLocked(namespaces[i]);
                RuntimeHosts.Clear();
                RuntimeHostDiagnostics.Clear();
            }
        }

        /// <summary>
        /// Entries registered by the bootstrap's RegisterRuntimeCapabilities
        /// close over the PieRunner instance; leaving them in the static
        /// registry after the runner is destroyed would serve stale handlers
        /// through the manifest. Only runner-exclusive names are removed:
        /// chat_send / chat_get_state / chat_get_messages also have
        /// editor-window registrations under the same names (last
        /// registration wins) and must survive runtime shutdown — that dual
        /// registration is a pre-existing design to revisit.
        /// </summary>
        public static void UnregisterRuntimeRunnerCapabilities()
        {
            lock (SyncRoot)
            {
                RpcMethods.Remove("runner.get_state");
                RpcMethods.Remove("runner.get_policy");
                // skills_reload / skills_install moved to tool kind for
                // editor/player call-syntax parity.
                ToolMethods.Remove("skills_reload");
                ToolMethods.Remove("skills_install");
                ToolMethods.Remove("chat_abort");
            }
        }

        public static string[] GetRegisteredRuntimeHostNamespaces()
        {
            lock (SyncRoot)
            {
                return RuntimeHosts.Keys
                    .OrderBy((item) => item, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }

        public static int GetRuntimeHostCount()
        {
            lock (SyncRoot)
                return RuntimeHosts.Count;
        }

        public static int GetRuntimeHostCapabilityCount()
        {
            lock (SyncRoot)
                return RuntimeHosts.Values.Sum((entry) => entry.CapabilityNames.Count);
        }

        public static string[] GetRuntimeHostDiagnostics()
        {
            lock (SyncRoot)
                return RuntimeHostDiagnostics.ToArray();
        }

        public static bool TryInvokeRpc(string name, string argsJson, out string resultJson, out string error, out bool handlerInvoked)
        {
            return TryInvoke("rpc", RpcMethods, name, argsJson, out resultJson, out error, out handlerInvoked);
        }

        public static bool TryInvokeTool(string name, string argsJson, out string resultJson, out string error, out bool handlerInvoked)
        {
            return TryInvoke("tool", ToolMethods, name, argsJson, out resultJson, out error, out handlerInvoked);
        }

        public static bool HasTool(string name)
        {
            lock (SyncRoot)
                return ToolMethods.ContainsKey(name ?? "");
        }

        public static bool HasRpc(string name)
        {
            lock (SyncRoot)
                return RpcMethods.ContainsKey(name ?? "");
        }

        public static PieUnityCapabilityDescriptor[] GetManifestEntries(string filterNamespace, string filterName)
        {
            lock (SyncRoot)
            {
                var all = RpcMethods.Values
                    .Concat(ToolMethods.Values)
                    .Select((entry) => entry.Descriptor)
                    .GroupBy((entry) => $"{entry.kind}:{entry.name}", StringComparer.OrdinalIgnoreCase)
                    .Select((group) => group.First())
                    .OrderBy((entry) => entry.kind, StringComparer.Ordinal)
                    .ThenBy((entry) => entry.name, StringComparer.Ordinal)
                    .ToArray();

                if (!string.IsNullOrWhiteSpace(filterName))
                {
                    return all.Where((entry) => string.Equals(entry.name, filterName, StringComparison.OrdinalIgnoreCase)).ToArray();
                }

                if (!string.IsNullOrWhiteSpace(filterNamespace))
                {
                    return all.Where((entry) => string.Equals(entry.ns, filterNamespace, StringComparison.OrdinalIgnoreCase)).ToArray();
                }

                return all;
            }
        }

        public static string BuildManifestJson(string filterNamespace, string filterName)
        {
            var instanceId = InstanceId;
            var projectPath = ProjectPath;
            var mode = Mode;
            if (!string.IsNullOrWhiteSpace(filterNamespace) || !string.IsNullOrWhiteSpace(filterName))
            {
                var detail = new PieUnityManifestDetail
                {
                    instanceId = instanceId,
                    projectPath = projectPath,
                    projectName = DeriveProjectName(projectPath),
                    productName = PieUnityCapabilitiesBootstrap.UnityProductName ?? "",
                    applicationIdentifier = PieUnityCapabilitiesBootstrap.ApplicationIdentifier ?? "",
                    mode = mode,
                    filterNamespace = filterNamespace ?? "",
                    filterName = filterName ?? "",
                    capabilities = GetManifestEntries(filterNamespace, filterName),
                };
                return JsonUtility.ToJson(detail, true);
            }

            var entries = GetManifestEntries(null, null);
            var namespaces = entries
                .Select((entry) => entry.ns)
                .Where((entry) => !string.IsNullOrWhiteSpace(entry))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy((entry) => entry, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var summary = new PieUnityManifestSummary
            {
                instanceId = instanceId,
                projectPath = projectPath,
                projectName = DeriveProjectName(projectPath),
                productName = PieUnityCapabilitiesBootstrap.UnityProductName ?? "",
                applicationIdentifier = PieUnityCapabilitiesBootstrap.ApplicationIdentifier ?? "",
                mode = mode,
                namespaces = namespaces,
                stableTools = entries.Count((entry) => string.Equals(entry.kind, "tool", StringComparison.OrdinalIgnoreCase) && !entry.deprecated),
                deprecatedAliases = entries.Count((entry) => entry.deprecated),
            };
            return JsonUtility.ToJson(summary, true);
        }

        private static bool TryInvoke(
            string kind,
            Dictionary<string, CapabilityRegistration> source,
            string name,
            string argsJson,
            out string resultJson,
            out string error,
            out bool handlerInvoked)
        {
            lock (SyncRoot)
            {
                // Structured dispatch outcome: a lookup miss (nothing executed)
                // is reported separately from a handler failure, so callers can
                // safely fall through to another dispatch layer only when no
                // handler ran — handler error text can never spoof a miss and
                // cause a side-effecting handler to re-run.
                handlerInvoked = false;
                if (!source.TryGetValue(name ?? "", out var registration))
                {
                    resultJson = "null";
                    error = $"Capability not found: {name}";
                    PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {kind} {name} failed: {error}");
                    return false;
                }

                if (!ValidateParameters(registration.Descriptor?.parameters, argsJson, out var validationError))
                {
                    handlerInvoked = true;
                    resultJson = "null";
                    error = validationError;
                    PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {kind} {name} rejected: {validationError}");
                    return false;
                }

                try
                {
                    handlerInvoked = true;
                    resultJson = registration.Handler(argsJson ?? "{}") ?? "null";
                    error = "";
                    return true;
                }
                catch (Exception ex)
                {
                    resultJson = "null";
                    error = ex.Message;
                    PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {kind} {name} failed: {ex.Message}");
                    return false;
                }
            }
        }

        private static void RegisterBuiltinInternal(
            Dictionary<string, CapabilityRegistration> source,
            string kind,
            string name,
            string ns,
            string description,
            string capabilityMode,
            bool readOnly,
            bool deprecated,
            string[] aliases,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string capabilityKind,
            bool convenience,
            bool requiresMainThread,
            string capabilityOwner,
            string writeScope,
            string returnValue,
            string recommendedWorkflow,
            string[] examples,
            string[] errorCodes,
            bool destructive,
            bool canTriggerDomainReload)
        {
            lock (SyncRoot)
            {
                var descriptor = new PieUnityCapabilityDescriptor();
                descriptor.kind = kind;
                descriptor.name = name;
                descriptor.ns = ns;
                descriptor.description = description;
                descriptor.mode = capabilityMode;
                descriptor.availableIn = capabilityMode;
                descriptor.capabilityKind = capabilityKind ?? "host";
                descriptor.source = "unity_builtin";
                descriptor.owner = capabilityOwner ?? "";
                descriptor.writeScope = writeScope ?? "";
                descriptor.returns = returnValue ?? "";
                descriptor.recommendedWorkflow = recommendedWorkflow ?? "";
                descriptor.examples = examples ?? new string[0];
                descriptor.errorCodes = errorCodes ?? new string[0];
                descriptor.readOnly = readOnly;
                descriptor.deprecated = deprecated;
                descriptor.convenience = convenience;
                descriptor.requiresMainThread = requiresMainThread;
                descriptor.destructive = destructive;
                descriptor.editorOnly = string.Equals(capabilityMode, "editor", StringComparison.OrdinalIgnoreCase);
                descriptor.runtimeOnly = string.Equals(capabilityMode, "runtime", StringComparison.OrdinalIgnoreCase);
                descriptor.canTriggerDomainReload = canTriggerDomainReload;
                descriptor.aliases = aliases ?? new string[0];
                descriptor.parameters = parameters ?? new PieUnityParameterDescriptor[0];

                RegisterRegistrationLocked(source, descriptor, handler, kind, descriptor.aliases, null);
            }
        }

        private static void RegisterRegistrationLocked(
            Dictionary<string, CapabilityRegistration> source,
            PieUnityCapabilityDescriptor descriptor,
            Func<string, string> handler,
            string kind,
            string[] aliases,
            RuntimeHostRegistration runtimeHost)
        {
            var registration = new CapabilityRegistration
            {
                Descriptor = descriptor,
                Handler = handler,
            };

            source[descriptor.name] = registration;
            if (runtimeHost != null)
            {
                runtimeHost.CapabilityNames.Add(descriptor.name);
                TrackRuntimeHostKey(runtimeHost, descriptor.kind, descriptor.name);
            }

            if (aliases == null)
                return;

            for (var i = 0; i < aliases.Length; i++)
            {
                var alias = aliases[i];
                if (string.IsNullOrWhiteSpace(alias))
                    continue;
                source[alias] = registration;
                if (runtimeHost != null)
                    TrackRuntimeHostKey(runtimeHost, descriptor.kind, alias);
            }
        }

    }
}

namespace Pie
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using UnityEngine;

    // Merged from Runtime/UnityCapabilities/PieUnityCapabilityRegistry.RuntimeHosts.cs
    public static partial class PieUnityCapabilityRegistry
    {
        private static string ValidateRuntimeHostDescriptors(string hostNamespace, PieUnityCapabilityDescriptor[] descriptors)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < descriptors.Length; i++)
            {
                var descriptor = descriptors[i];
                if (descriptor == null)
                    return $"Runtime host {hostNamespace} has a null capability descriptor.";

                    string kind = descriptor.kind ?? string.Empty;
                    kind = kind.Trim().ToLowerInvariant();
                if (kind != "tool" && kind != "rpc")
                    return $"Runtime host {hostNamespace} capability {descriptor.name ?? "(unnamed)"} must use kind tool or rpc.";

                    string name = descriptor.name ?? string.Empty;
                    name = name.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    return $"Runtime host {hostNamespace} has a capability with an empty name.";

                    string ns = descriptor.ns ?? string.Empty;
                    ns = ns.Trim();
                if (string.IsNullOrWhiteSpace(ns))
                    return $"Runtime host {hostNamespace} capability {name} must declare a namespace.";

                if (!string.Equals(ns, hostNamespace, StringComparison.OrdinalIgnoreCase))
                    return $"Runtime host {hostNamespace} capability {name} must stay in namespace {hostNamespace}.";

                var scopedKey = $"{kind}:{name}";
                if (!seen.Add(scopedKey))
                    return $"Runtime host {hostNamespace} registered duplicate capability {name}.";

                var conflict = FindConflictingRegistration(kind == "rpc" ? RpcMethods : ToolMethods, name, hostNamespace);
                if (!string.IsNullOrWhiteSpace(conflict))
                    return conflict;

                var aliases = descriptor.aliases ?? new string[0];
                for (var aliasIndex = 0; aliasIndex < aliases.Length; aliasIndex++)
                {
                        string alias = aliases[aliasIndex] ?? string.Empty;
                        alias = alias.Trim();
                    if (string.IsNullOrWhiteSpace(alias))
                        continue;

                    var aliasKey = $"{kind}:{alias}";
                    if (!seen.Add(aliasKey))
                        return $"Runtime host {hostNamespace} registered duplicate alias {alias}.";

                    conflict = FindConflictingRegistration(kind == "rpc" ? RpcMethods : ToolMethods, alias, hostNamespace);
                    if (!string.IsNullOrWhiteSpace(conflict))
                        return conflict;
                }
            }

            return "";
        }

        private static string FindConflictingRegistration(Dictionary<string, CapabilityRegistration> source, string key, string hostNamespace)
        {
            if (!source.TryGetValue(key ?? "", out var existing))
                return "";

            if (existing?.Descriptor == null)
                return "";

            if (string.Equals(existing.Descriptor.source, "runtime_host", StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.Descriptor.hostNamespace, hostNamespace, StringComparison.OrdinalIgnoreCase))
                return "";

            var owner = string.Equals(existing.Descriptor.source, "runtime_host", StringComparison.OrdinalIgnoreCase)
                ? $"runtime host {existing.Descriptor.hostNamespace}"
                : "built-in pie-unity capability";
            return $"Runtime host {hostNamespace} cannot register {key} because it conflicts with {owner}.";
        }

        private static void RemoveRuntimeHostLocked(string hostNamespace)
        {
            if (string.IsNullOrWhiteSpace(hostNamespace))
                return;

            if (!RuntimeHosts.TryGetValue(hostNamespace, out var registration))
                return;

            foreach (var key in registration.ToolKeys)
                ToolMethods.Remove(key);
            foreach (var key in registration.RpcKeys)
                RpcMethods.Remove(key);

            RuntimeHosts.Remove(hostNamespace);
        }

        private static void TrackRuntimeHostKey(RuntimeHostRegistration registration, string kind, string key)
        {
            if (registration == null || string.IsNullOrWhiteSpace(key))
                return;

            if (string.Equals(kind, "rpc", StringComparison.OrdinalIgnoreCase))
                registration.RpcKeys.Add(key);
            else
                registration.ToolKeys.Add(key);
        }

        private static PieUnityCapabilityDescriptor CloneDescriptor(PieUnityCapabilityDescriptor source)
        {
            return new PieUnityCapabilityDescriptor
            {
                schemaVersion = string.IsNullOrWhiteSpace(source.schemaVersion) ? PieUnityCapabilitiesConstants.ManifestSchemaVersion : source.schemaVersion,
                kind = source.kind ?? "",
                name = source.name ?? "",
                ns = source.ns ?? "",
                description = source.description ?? "",
                mode = source.mode ?? "runtime",
                availableIn = source.availableIn ?? source.mode ?? "runtime",
                capabilityKind = string.IsNullOrWhiteSpace(source.capabilityKind) ? "host" : source.capabilityKind,
                owner = source.owner ?? "",
                writeScope = source.writeScope ?? "",
                returns = source.returns ?? "",
                recommendedWorkflow = source.recommendedWorkflow ?? "",
                examples = source.examples ?? new string[0],
                errorCodes = source.errorCodes ?? new string[0],
                readOnly = source.readOnly,
                deprecated = source.deprecated,
                convenience = source.convenience,
                requiresMainThread = source.requiresMainThread,
                destructive = source.destructive,
                editorOnly = source.editorOnly,
                runtimeOnly = source.runtimeOnly,
                canTriggerDomainReload = source.canTriggerDomainReload,
                aliases = source.aliases ?? new string[0],
                parameters = source.parameters ?? new PieUnityParameterDescriptor[0],
            };
        }

        private static string NormalizeHostNamespace(string hostNamespace)
        {
            return (hostNamespace ?? "").Trim();
        }

        private static void AppendRuntimeHostDiagnostic(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            RuntimeHostDiagnostics.Add(message);
            if (RuntimeHostDiagnostics.Count > 32)
                RuntimeHostDiagnostics.RemoveRange(0, RuntimeHostDiagnostics.Count - 32);
            PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {message}");
        }

        internal static bool ValidateParameters(
            PieUnityParameterDescriptor[] parameters,
            string argsJson,
            out string error)
        {
            error = "";
            if (parameters == null || parameters.Length == 0)
                return true;

            if (!TryReadTopLevelJsonTypes(argsJson, out var fieldTypes, out var parseError))
            {
                error = parseError;
                return false;
            }

            for (var i = 0; i < parameters.Length; i++)
            {
                var param = parameters[i];
                if (param == null || string.IsNullOrWhiteSpace(param.name))
                    continue;

                var expected = (param.type ?? "").Trim().ToLowerInvariant();
                var hasValue = fieldTypes.TryGetValue(param.name, out var actualType);
                if (!hasValue)
                {
                    if (param.required)
                    {
                        error = $"Invalid parameter '{param.name}': required parameter is missing.";
                        return false;
                    }
                    continue;
                }
                if (string.Equals(actualType, "null", StringComparison.Ordinal))
                {
                    if (param.required && !string.Equals(expected, "any", StringComparison.Ordinal))
                    {
                        error = $"Invalid parameter '{param.name}': required parameter is missing.";
                        return false;
                    }
                    continue;
                }

                if (string.IsNullOrEmpty(expected) || string.Equals(expected, "any", StringComparison.Ordinal))
                    continue;

                var ok = expected.EndsWith("[]", StringComparison.Ordinal)
                    ? string.Equals(actualType, "array", StringComparison.Ordinal)
                    : expected switch
                    {
                        "string" => string.Equals(actualType, "string", StringComparison.Ordinal),
                        "integer" => string.Equals(actualType, "integer", StringComparison.Ordinal),
                        "number" => string.Equals(actualType, "integer", StringComparison.Ordinal) || string.Equals(actualType, "number", StringComparison.Ordinal),
                        "boolean" => string.Equals(actualType, "boolean", StringComparison.Ordinal),
                        "object" => string.Equals(actualType, "object", StringComparison.Ordinal),
                        "array" => string.Equals(actualType, "array", StringComparison.Ordinal),
                        _ => true,
                    };
                if (!ok)
                {
                    error = $"Invalid parameter '{param.name}': expected {expected}, got {actualType}.";
                    return false;
                }
            }

            return true;
        }

        private static bool TryReadTopLevelJsonTypes(
            string json,
            out Dictionary<string, string> fieldTypes,
            out string error)
        {
            fieldTypes = new Dictionary<string, string>(StringComparer.Ordinal);
            error = "";
            if (string.IsNullOrWhiteSpace(json))
                return true;

            var s = json;
            var i = 0;
            SkipJsonWs(s, ref i);
            if (i >= s.Length || s[i] != '{')
            {
                error = "Invalid arguments: expected a JSON object.";
                return false;
            }
            i++;
            SkipJsonWs(s, ref i);
            if (i < s.Length && s[i] == '}')
            {
                i++;
                SkipJsonWs(s, ref i);
                if (i == s.Length) return true;
                error = "Invalid arguments: unexpected trailing content after JSON object.";
                return false;
            }

            while (i < s.Length)
            {
                SkipJsonWs(s, ref i);
                if (!TryReadJsonString(s, ref i, out var key))
                {
                    error = "Invalid arguments: malformed JSON object key.";
                    return false;
                }
                SkipJsonWs(s, ref i);
                if (i >= s.Length || s[i] != ':')
                {
                    error = "Invalid arguments: expected ':' after JSON object key.";
                    return false;
                }
                i++;
                SkipJsonWs(s, ref i);
                if (!TrySkipAndClassifyJsonValue(s, ref i, 0, out var valueType))
                {
                    error = $"Invalid arguments: malformed JSON value for '{key}'.";
                    return false;
                }
                fieldTypes[key] = valueType;
                SkipJsonWs(s, ref i);
                if (i >= s.Length)
                {
                    error = "Invalid arguments: unterminated JSON object.";
                    return false;
                }
                if (s[i] == '}')
                {
                    i++;
                    SkipJsonWs(s, ref i);
                    if (i == s.Length) return true;
                    error = "Invalid arguments: unexpected trailing content after JSON object.";
                    return false;
                }
                if (s[i] != ',')
                {
                    error = "Invalid arguments: expected ',' or '}' in JSON object.";
                    return false;
                }
                i++;
            }

            error = "Invalid arguments: unterminated JSON object.";
            return false;
        }

        private static void SkipJsonWs(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n'))
                i++;
        }

        private static bool TryReadJsonString(string s, ref int i, out string value)
        {
            value = "";
            if (i >= s.Length || s[i] != '"')
                return false;
            i++;
            var sb = new System.Text.StringBuilder();
            while (i < s.Length)
            {
                var c = s[i++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (i >= s.Length) return false;
                    var esc = s[i++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 > s.Length) return false;
                            if (!IsAsciiHexDigit(s[i]) || !IsAsciiHexDigit(s[i + 1]) || !IsAsciiHexDigit(s[i + 2]) || !IsAsciiHexDigit(s[i + 3]))
                                return false;
                            var code = Convert.ToInt32(s.Substring(i, 4), 16);
                            sb.Append((char)code);
                            i += 4;
                            break;
                        default:
                            return false;
                    }
                    continue;
                }
                if (c < 0x20) return false;
                sb.Append(c);
            }
            return false;
        }

        private static bool IsAsciiHexDigit(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        }

        private const int MaxJsonValidationDepth = 32;

        private static bool TrySkipAndClassifyJsonValue(string s, ref int i, int depth, out string valueType)
        {
            valueType = "";
            if (depth > MaxJsonValidationDepth || i >= s.Length)
                return false;

            var c = s[i];
            if (c == '"')
            {
                if (!TryReadJsonString(s, ref i, out _)) return false;
                valueType = "string";
                return true;
            }
            if (c == '{')
            {
                if (!TrySkipJsonObject(s, ref i, depth + 1)) return false;
                valueType = "object";
                return true;
            }
            if (c == '[')
            {
                if (!TrySkipJsonArray(s, ref i, depth + 1)) return false;
                valueType = "array";
                return true;
            }
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "true", 0, 4) == 0)
            {
                i += 4;
                valueType = "boolean";
                return true;
            }
            if (s.Length - i >= 5 && string.CompareOrdinal(s, i, "false", 0, 5) == 0)
            {
                i += 5;
                valueType = "boolean";
                return true;
            }
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "null", 0, 4) == 0)
            {
                i += 4;
                valueType = "null";
                return true;
            }
            if (c == '-' || (c >= '0' && c <= '9'))
            {
                var start = i;
                if (s[i] == '-') i++;
                if (i >= s.Length || s[i] < '0' || s[i] > '9') return false;
                if (s[i] == '0') i++;
                else while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;

                var isFloat = false;
                if (i < s.Length && s[i] == '.')
                {
                    isFloat = true;
                    i++;
                    if (i >= s.Length || s[i] < '0' || s[i] > '9') return false;
                    while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                }
                if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
                {
                    isFloat = true;
                    i++;
                    if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                    if (i >= s.Length || s[i] < '0' || s[i] > '9') return false;
                    while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                }
                if (i == start) return false;
                valueType = isFloat ? "number" : "integer";
                return true;
            }
            return false;
        }

        private static bool TrySkipJsonObject(string s, ref int i, int depth)
        {
            if (depth > MaxJsonValidationDepth || i >= s.Length || s[i] != '{')
                return false;
            i++;
            SkipJsonWs(s, ref i);
            if (i < s.Length && s[i] == '}')
            {
                i++;
                return true;
            }
            while (i < s.Length)
            {
                SkipJsonWs(s, ref i);
                if (!TryReadJsonString(s, ref i, out _)) return false;
                SkipJsonWs(s, ref i);
                if (i >= s.Length || s[i] != ':') return false;
                i++;
                SkipJsonWs(s, ref i);
                if (!TrySkipAndClassifyJsonValue(s, ref i, depth, out _)) return false;
                SkipJsonWs(s, ref i);
                if (i >= s.Length) return false;
                if (s[i] == '}') { i++; return true; }
                if (s[i] != ',') return false;
                i++;
            }
            return false;
        }

        private static bool TrySkipJsonArray(string s, ref int i, int depth)
        {
            if (depth > MaxJsonValidationDepth || i >= s.Length || s[i] != '[')
                return false;
            i++;
            SkipJsonWs(s, ref i);
            if (i < s.Length && s[i] == ']')
            {
                i++;
                return true;
            }
            while (i < s.Length)
            {
                SkipJsonWs(s, ref i);
                if (!TrySkipAndClassifyJsonValue(s, ref i, depth, out _)) return false;
                SkipJsonWs(s, ref i);
                if (i >= s.Length) return false;
                if (s[i] == ']') { i++; return true; }
                if (s[i] != ',') return false;
                i++;
            }
            return false;
        }

        private static string DeriveProjectName(string projectPath)
        {
            var normalized = (projectPath ?? "").Replace("\\", "/").TrimEnd('/');
            var index = normalized.LastIndexOf('/');
            if (index >= 0 && index < normalized.Length - 1)
                return normalized.Substring(index + 1);
            return string.IsNullOrWhiteSpace(normalized) ? "" : normalized;
        }
    }
}

namespace Pie
{
    using System;
    using System.IO;
    using UnityEngine;
    using UnityEngine.SceneManagement;

#if UNITY_EDITOR
    using UnityEditor;
#endif

    // Merged from Runtime/UnityCapabilities/PieUnityContextSnapshot.cs
    [Serializable]
    public sealed class PieUnityContextSnapshotPayload
    {
        public string projectRoot = "";
        public string mode = "";
        public string productName = "";
        public string unityVersion = "";
        public string sceneName = "";
        public string scenePath = "";
        public string selectedObject = "";
        public int rootObjectCount;
        public string[] rootObjects;
        public bool hasAgentsFile;
        public string[] skillSearchPaths;
    }

    public static class PieUnityContextSnapshot
    {
        public static string BuildJson(bool isEditor, string projectRoot)
        {
            var activeScene = SceneManager.GetActiveScene();
            var roots = activeScene.IsValid() ? activeScene.GetRootGameObjects() : new GameObject[0];
            var rootNames = new string[Math.Min(roots.Length, 12)];
            for (var i = 0; i < rootNames.Length; i++)
                rootNames[i] = roots[i] != null ? roots[i].name : "";

            var payload = new PieUnityContextSnapshotPayload
            {
                projectRoot = projectRoot ?? "",
                mode = isEditor ? "editor" : "runtime",
                productName = PieUnityCapabilitiesBootstrap.ProductName ?? "",
                unityVersion = Application.unityVersion,
                sceneName = activeScene.name ?? "",
                scenePath = activeScene.path ?? "",
                selectedObject = GetSelectedObjectName(isEditor),
                rootObjectCount = roots.Length,
                rootObjects = rootNames,
                hasAgentsFile = File.Exists(PieProjectPaths.GetProjectAgentsPath(projectRoot)),
                skillSearchPaths = ToArray(PieProjectPaths.GetSkillSearchPaths(projectRoot)),
            };

            return JsonUtility.ToJson(payload);
        }

        private static string[] ToArray(System.Collections.Generic.IReadOnlyList<string> list)
        {
            if (list == null || list.Count == 0)
                return new string[0];
            var items = new string[list.Count];
            for (var i = 0; i < list.Count; i++)
                items[i] = list[i] ?? "";
            return items;
        }

        private static string GetSelectedObjectName(bool isEditor)
        {
#if UNITY_EDITOR
            if (isEditor && Selection.activeGameObject != null)
                return Selection.activeGameObject.name ?? "";
#endif
            return "";
        }
    }
}

namespace Pie
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Reflection;
    using UnityEngine;
    using UnityEngine.SceneManagement;

    // Merged from Runtime/UnityCapabilities/PieUnityHostRuntime.cs
    public static partial class PieUnityHostRuntime
    {
        public static string QueryJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<PieUnityQueryPayload>(argsJson ?? "{}") ?? new PieUnityQueryPayload();
            var refs = QuerySceneObjects(payload);

            var result = new PieUnityQueryResult
            {
                scope = string.IsNullOrWhiteSpace(payload.scope) ? "scene_object" : payload.scope,
                summary = $"Found {refs.Length} scene object(s).",
                results = refs,
            };
            return JsonUtility.ToJson(result);
        }

        public static string InspectJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<PieUnityInspectPayload>(argsJson ?? "{}") ?? new PieUnityInspectPayload();
            var target = ResolveTarget(payload.target);
            if (target == null)
                throw new InvalidOperationException("target is required.");

            var gameObject = ResolveSceneObject(target);
            if (gameObject == null)
                throw new InvalidOperationException("Target scene object not found.");

            var componentTypes = GetComponentTypes(gameObject);
            var inspect = new PieUnityInspectResult
            {
                summary = $"Inspected {gameObject.name}.",
                target = ToRef(gameObject),
                found = true,
                activeSelf = gameObject.activeSelf,
                activeInHierarchy = gameObject.activeInHierarchy,
                childCount = gameObject.transform.childCount,
                componentTypes = componentTypes,
                position = gameObject.transform.position,
                rotation = gameObject.transform.eulerAngles,
                scale = gameObject.transform.localScale,
            };
            return JsonUtility.ToJson(inspect);
        }

        public static string ApplyJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<PieUnityApplyPayload>(argsJson ?? "{}") ?? new PieUnityApplyPayload();
            var action = (payload.action ?? "").Trim();
            if (string.IsNullOrWhiteSpace(action))
                throw new InvalidOperationException("action is required.");

            if (string.Equals(action, "create_scene_object", StringComparison.OrdinalIgnoreCase))
                return CreateSceneObjectJson(payload);

            if (string.Equals(action, "set_transform", StringComparison.OrdinalIgnoreCase))
                return SetTransformJson(payload);
            if (string.Equals(action, "destroy_scene_object", StringComparison.OrdinalIgnoreCase))
                return DestroySceneObjectJson(payload);
            if (string.Equals(action, "set_active", StringComparison.OrdinalIgnoreCase))
                return SetActiveJson(payload);
            if (string.Equals(action, "set_parent", StringComparison.OrdinalIgnoreCase))
                return SetParentJson(payload);
            if (string.Equals(action, "set_name", StringComparison.OrdinalIgnoreCase))
                return SetNameJson(payload);
            if (string.Equals(action, "set_tag_layer", StringComparison.OrdinalIgnoreCase))
                return SetTagLayerJson(payload);
            if (string.Equals(action, "add_component", StringComparison.OrdinalIgnoreCase))
                return AddComponentJson(payload);
            if (string.Equals(action, "remove_component", StringComparison.OrdinalIgnoreCase))
                return RemoveComponentJson(payload);
            if (string.Equals(action, "set_component_enabled", StringComparison.OrdinalIgnoreCase))
                return SetComponentEnabledJson(payload);
            if (string.Equals(action, "set_component_property", StringComparison.OrdinalIgnoreCase))
                return SetComponentPropertyJson(payload, argsJson ?? "{}");

            // Unknown actions are almost always model guesses; list the
            // valid set so the next call can succeed without a manifest
            // round-trip.
            throw new InvalidOperationException(
                "Unsupported action: " + action + ". Valid actions: create_scene_object, destroy_scene_object, " +
                "set_transform, set_active, set_parent, set_name, set_tag_layer, add_component, remove_component, " +
                "set_component_enabled, set_component_property.");
        }

        public static string RefreshJson()
        {
#if UNITY_EDITOR
            // ForceSynchronousImport turned every refresh into a synchronous
            // import pass — hundreds of ms to seconds on the main thread, paid
            // on the exact frame the agent called the tool. A plain Refresh()
            // batches imports instead, and in Play Mode it is deferred to the
            // editor's next idle via delayCall so a running game frame never
            // hosts the import pass at all.
            if (UnityEditor.EditorApplication.isPlaying)
            {
                UnityEditor.EditorApplication.delayCall += () =>
                {
                    try
                    {
                        UnityEditor.AssetDatabase.Refresh();
                    }
                    catch (Exception ex)
                    {
                        PieDiagnostics.Warning($"[PieUnityHostRuntime] Deferred refresh failed: {ex.Message}");
                    }
                };
                return "{\"refreshed\":true,\"deferred\":true,\"summary\":\"Editor assets refresh deferred to editor idle (play mode).\"}";
            }
            UnityEditor.AssetDatabase.Refresh();
            var editorFocused = UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            var focusedJson = editorFocused ? "true" : "false";
            if (!editorFocused && !Application.isBatchMode)
            {
                return "{\"refreshed\":false,\"queued\":true,\"editorFocused\":false,\"summary\":\"Editor is unfocused; AssetDatabase.Refresh was queued but Unity may defer import until focus returns. For C# changes without focusing, call unity_recompile with explicit paths.\"}";
            }
            return "{\"refreshed\":true,\"editorFocused\":" + focusedJson + ",\"summary\":\"Editor assets refreshed.\"}";
#else
            return "{\"refreshed\":false,\"summary\":\"Refresh is a no-op in runtime mode.\"}";
#endif
        }

        private static string CreateSceneObjectJson(PieUnityApplyPayload payload)
        {
            var requestedName = (payload.name ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(requestedName))
            {
                var existingRefs = QuerySceneObjects(new PieUnityQueryPayload
                {
                    scope = "scene_object",
                    name = requestedName,
                    limit = 3,
                });

                if (existingRefs.Length > 1)
                {
                    throw new InvalidOperationException(
                        "Multiple scene objects already exist with name " + requestedName + ". Reuse or select one existing object instead of creating another duplicate.");
                }

                if (existingRefs.Length == 1)
                {
                    var existingObject = ResolveSceneObject(existingRefs[0]);
                    if (existingObject == null)
                        throw new InvalidOperationException("Existing scene object could not be resolved: " + requestedName);

                    ApplySceneObjectPlacement(existingObject, payload, createdNew: false);
                    var existingRef = ToRef(existingObject);
                    var reusedResult = new PieUnityApplyResult
                    {
                        action = "create_scene_object",
                        summary = "Reused existing scene object " + existingObject.name + ".",
                        target = existingRef,
                        createdRefs = new PieUnityRef[0],
                    };
                    return JsonUtility.ToJson(reusedResult);
                }
            }

            var gameObject = CreateSceneObject(payload);
            if (gameObject == null)
                throw new InvalidOperationException("Failed to create scene object.");

            ApplySceneObjectPlacement(gameObject, payload, createdNew: true);

#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
            {
                UnityEditor.Undo.RegisterCreatedObjectUndo(gameObject, "Create " + gameObject.name);
                UnityEditor.Selection.activeGameObject = gameObject;
                UnityEditor.EditorGUIUtility.PingObject(gameObject);
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
            }
#endif

            var targetRef = ToRef(gameObject);
            var result = new PieUnityApplyResult
            {
                action = "create_scene_object",
                summary = "Created scene object " + gameObject.name + ".",
                target = targetRef,
                createdRefs = new[] { targetRef },
            };
            return JsonUtility.ToJson(result);
        }

        private static void ApplySceneObjectPlacement(GameObject gameObject, PieUnityApplyPayload payload, bool createdNew)
        {
            if (gameObject == null)
                throw new InvalidOperationException("Scene object is required.");

            if (HasRef(payload.parentRef) || !string.IsNullOrWhiteSpace(payload.parentName))
            {
                var parentRef = ResolveTarget(payload.parentRef);
                GameObject parent = parentRef != null ? ResolveSceneObject(parentRef) : null;
                if (parent == null && !string.IsNullOrWhiteSpace(payload.parentName))
                    parent = ResolveSceneObjectByQuery(payload.parentName);
                if (parent == null)
                {
                    if (createdNew)
                    {
                        if (Application.isPlaying) UnityEngine.Object.Destroy(gameObject);
                        else UnityEngine.Object.DestroyImmediate(gameObject);
                    }
                    throw new InvalidOperationException("Parent object not found.");
                }

                gameObject.transform.SetParent(parent.transform, false);
            }

            if (!string.IsNullOrWhiteSpace(payload.name))
                gameObject.name = payload.name.Trim();
            gameObject.transform.position = new Vector3(payload.x, payload.y, payload.z);

#if UNITY_EDITOR
            if (!createdNew && !UnityEditor.EditorApplication.isPlaying)
            {
                UnityEditor.Selection.activeGameObject = gameObject;
                UnityEditor.EditorGUIUtility.PingObject(gameObject);
                UnityEditor.EditorUtility.SetDirty(gameObject);
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
            }
#endif
        }

        private static string SetTransformJson(PieUnityApplyPayload payload)
        {
            if (!payload.applyPosition && !payload.applyRotation && !payload.applyScale)
                throw new InvalidOperationException("set_transform requires at least one of applyPosition, applyRotation, or applyScale to be true.");

            var gameObject = ResolveApplyTarget(payload);
#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
                UnityEditor.Undo.RecordObject(gameObject.transform, "Pie Set Transform");
#endif

            if (payload.applyPosition)
                gameObject.transform.position = new Vector3(payload.x, payload.y, payload.z);
            if (payload.applyRotation)
                gameObject.transform.eulerAngles = new Vector3(payload.rotX, payload.rotY, payload.rotZ);
            if (payload.applyScale)
                gameObject.transform.localScale = new Vector3(payload.scaleX, payload.scaleY, payload.scaleZ);

#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif

            var result = new PieUnityApplyResult
            {
                action = "set_transform",
                summary = "Updated transform for " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            };
            return JsonUtility.ToJson(result);
        }

        private static string DestroySceneObjectJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload, requireExplicitTarget: true);
            var targetRef = ToRef(gameObject);
            var deferred = false;
#if UNITY_EDITOR
            if (UnityEditor.EditorApplication.isPlaying)
            {
                UnityEngine.Object.Destroy(gameObject);
                deferred = true;
            }
            else
            {
                UnityEditor.Undo.DestroyObjectImmediate(gameObject);
            }
#else
            UnityEngine.Object.Destroy(gameObject);
            deferred = true;
#endif
            var result = new PieUnityApplyResult
            {
                action = "destroy_scene_object",
                summary = deferred
                    ? "Scheduled deferred destroy for scene object " + targetRef.name + " (takes effect on the next advancing Play frame)."
                    : "Destroyed scene object " + targetRef.name + ".",
                deferred = deferred,
                target = targetRef,
                createdRefs = new PieUnityRef[0],
            };
            return JsonUtility.ToJson(result);
        }

        private static string SetActiveJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
                UnityEditor.Undo.RecordObject(gameObject, "Pie Set Active");
#endif
            gameObject.SetActive(payload.active);
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_active",
                summary = "Set active for " + gameObject.name + " to " + payload.active + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetParentJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            if (!HasRef(payload.parentRef) && string.IsNullOrWhiteSpace(payload.parentName))
                throw new InvalidOperationException("parentRef or parentName is required.");

            var parentRef = ResolveTarget(payload.parentRef);
            var parent = parentRef != null ? ResolveSceneObject(parentRef) : null;
            if (parent == null && !string.IsNullOrWhiteSpace(payload.parentName))
                parent = ResolveSceneObjectByQuery(payload.parentName);
            if (parent == null)
                throw new InvalidOperationException("Parent object not found.");

#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
                UnityEditor.Undo.SetTransformParent(gameObject.transform, parent.transform, "Pie Set Parent");
            else
                gameObject.transform.SetParent(parent.transform, false);
#else
            gameObject.transform.SetParent(parent.transform, false);
#endif
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_parent",
                summary = "Set parent for " + gameObject.name + " to " + parent.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetNameJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var nextName = (payload.name ?? "").Trim();
            if (string.IsNullOrWhiteSpace(nextName))
                throw new InvalidOperationException("name is required.");
            gameObject.name = nextName;
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_name",
                summary = "Renamed scene object to " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetTagLayerJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var changed = false;
            if (!string.IsNullOrWhiteSpace(payload.tag))
            {
                gameObject.tag = payload.tag.Trim();
                changed = true;
            }
            if (payload.layer >= 0)
            {
                gameObject.layer = payload.layer;
                changed = true;
            }
            if (!changed)
                throw new InvalidOperationException("tag or layer is required.");
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_tag_layer",
                summary = "Updated tag/layer for " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string AddComponentJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var componentType = ResolveComponentType(payload.componentType);
            var component = gameObject.AddComponent(componentType);
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "add_component",
                summary = "Added component " + component.GetType().FullName + " to " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string RemoveComponentJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload, requireExplicitTarget: true);
            var componentType = ResolveComponentType(payload.componentType);
            if (componentType == typeof(Transform))
                throw new InvalidOperationException("Transform cannot be removed.");
            var component = gameObject.GetComponent(componentType);
            if (component == null)
                throw new InvalidOperationException("Component not found on " + gameObject.name + ": " + componentType.FullName);
#if UNITY_EDITOR
            if (UnityEditor.EditorApplication.isPlaying) UnityEngine.Object.Destroy(component);
            else
            {
                UnityEngine.Object.DestroyImmediate(component);
                MarkSceneObjectChanged(gameObject);
            }
#else
            UnityEngine.Object.Destroy(component);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "remove_component",
                summary = "Removed component " + componentType.FullName + " from " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetComponentEnabledJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var componentType = ResolveComponentType(payload.componentType);
            var component = ResolveSingleComponent(gameObject, componentType);
            var enabledProperty = component.GetType().GetProperty(
                "enabled",
                BindingFlags.Instance | BindingFlags.Public);
            if (enabledProperty == null || !enabledProperty.CanWrite || enabledProperty.PropertyType != typeof(bool))
                throw new InvalidOperationException("Component does not expose a writable bool enabled property: " + componentType.FullName);

            enabledProperty.SetValue(component, payload.enabled, null);
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_component_enabled",
                summary = "Set enabled for " + componentType.FullName + " on " + gameObject.name + " to " + payload.enabled + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetComponentPropertyJson(PieUnityApplyPayload payload, string argsJson)
        {
            var gameObject = ResolveApplyTarget(payload);
            var componentType = ResolveComponentType(payload.componentType);
            var component = ResolveSingleComponent(gameObject, componentType);
            var propertyName = (payload.propertyName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(propertyName))
                throw new InvalidOperationException("propertyName is required.");

            if (!TryExtractJsonProperty(argsJson, "value", out var rawValue))
                throw new InvalidOperationException("value is required.");

            var bindingFlags = BindingFlags.Instance | BindingFlags.Public;
            var field = component.GetType().GetField(propertyName, bindingFlags);
            if (field != null)
            {
                if (field.IsInitOnly || field.IsLiteral)
                    throw new InvalidOperationException("Component field is not writable: " + propertyName);
                var converted = ConvertJsonValue(rawValue, field.FieldType);
                field.SetValue(component, converted);
#if UNITY_EDITOR
                MarkComponentChanged(component);
#endif
                return JsonUtility.ToJson(new PieUnityApplyResult
                {
                    action = "set_component_property",
                    summary = "Set field " + propertyName + " on " + componentType.FullName + ".",
                    target = ToRef(gameObject),
                    createdRefs = new PieUnityRef[0],
                });
            }

            var property = component.GetType().GetProperty(propertyName, bindingFlags);
            if (property == null)
                throw new InvalidOperationException("Component property or field not found: " + propertyName);
            if (!property.CanWrite)
                throw new InvalidOperationException("Component property is not writable: " + propertyName);
            if (property.GetIndexParameters().Length > 0)
                throw new InvalidOperationException("Indexed component properties are not supported: " + propertyName);

            var propertyValue = ConvertJsonValue(rawValue, property.PropertyType);
            property.SetValue(component, propertyValue, null);
#if UNITY_EDITOR
            MarkComponentChanged(component);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_component_property",
                summary = "Set property " + propertyName + " on " + componentType.FullName + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static GameObject CreateSceneObject(PieUnityApplyPayload payload)
        {
            var primitiveType = (payload.primitiveType ?? "").Trim();
            if (string.IsNullOrWhiteSpace(primitiveType))
                return new GameObject(string.IsNullOrWhiteSpace(payload.name) ? "GameObject" : payload.name.Trim());

            switch (primitiveType.ToLowerInvariant())
            {
                case "cube": return GameObject.CreatePrimitive(PrimitiveType.Cube);
                case "sphere": return GameObject.CreatePrimitive(PrimitiveType.Sphere);
                case "capsule": return GameObject.CreatePrimitive(PrimitiveType.Capsule);
                case "cylinder": return GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                case "plane": return GameObject.CreatePrimitive(PrimitiveType.Plane);
                case "quad": return GameObject.CreatePrimitive(PrimitiveType.Quad);
                // Models guess plural/camelCase spellings constantly; list the
                // valid set so the retry succeeds without a schema round-trip.
                default: throw new InvalidOperationException(
                    "Unsupported primitiveType: " + primitiveType +
                    ". Valid values: cube, sphere, capsule, cylinder, plane, quad " +
                    "(omit primitiveType for an empty GameObject).");
            }
        }

        private static GameObject ResolveApplyTarget(PieUnityApplyPayload payload, bool requireExplicitTarget = false)
        {
            var hasExplicitTarget = HasRef(payload.target);
            var target = ResolveTarget(payload.target);
            if (target == null)
            {
                if (hasExplicitTarget)
                    throw new InvalidOperationException("Target not found.");
                throw new InvalidOperationException(requireExplicitTarget
                    ? "Explicit target is required for this destructive action."
                    : "target is required.");
            }

            var gameObject = ResolveSceneObject(target);
            if (gameObject == null)
                throw new InvalidOperationException("Target scene object not found.");
            return gameObject;
        }

        private static Component ResolveSingleComponent(GameObject gameObject, Type componentType)
        {
            if (gameObject == null)
                throw new InvalidOperationException("Scene object is required.");
            if (componentType == null)
                throw new InvalidOperationException("componentType is required.");

            var components = gameObject.GetComponents(componentType);
            if (components == null || components.Length == 0)
                throw new InvalidOperationException("Component not found on " + gameObject.name + ": " + componentType.FullName);
            if (components.Length > 1)
                throw new InvalidOperationException("Multiple components of type " + componentType.FullName + " found on " + gameObject.name + ". Multiple same-type components are not supported by this action.");
            return components[0];
        }

        private static object ConvertJsonValue(string rawValue, Type targetType)
        {
            if (targetType == null)
                throw new InvalidOperationException("Target member type is unavailable.");

            var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
                throw new InvalidOperationException("UnityEngine.Object reference values are not supported by set_component_property.");
            if (type.IsArray || (type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type)))
                throw new InvalidOperationException("Array, list, dictionary, and nested collection values are not supported by set_component_property.");

            var raw = (rawValue ?? "").Trim();
            if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase))
            {
                if (!type.IsValueType || Nullable.GetUnderlyingType(targetType) != null)
                    return null;
                throw new InvalidOperationException("null is not valid for " + type.FullName);
            }

            if (type == typeof(string))
                return ReadJsonStringOrRaw(raw);
            if (type == typeof(bool))
                return ParseJsonBool(raw);
            if (type.IsEnum)
            {
                var enumRaw = ReadJsonStringOrRaw(raw);
                try
                {
                    return Enum.Parse(type, enumRaw, true);
                }
                catch
                {
                    // Enum values are a finite set; list them so the model's
                    // next guess lands (it constantly invents case/plurals).
                    throw new InvalidOperationException(
                        "Invalid enum value '" + enumRaw + "' for " + type.FullName +
                        ". Valid values: " + string.Join(", ", Enum.GetNames(type)) + ".");
                }
            }
            if (IsNumericType(type))
                return Convert.ChangeType(ParseJsonDouble(raw), type, CultureInfo.InvariantCulture);
            if (type == typeof(Vector2))
                return new Vector2(ReadRequiredJsonFloat(raw, "x"), ReadRequiredJsonFloat(raw, "y"));
            if (type == typeof(Vector3))
                return new Vector3(ReadRequiredJsonFloat(raw, "x"), ReadRequiredJsonFloat(raw, "y"), ReadRequiredJsonFloat(raw, "z"));
            if (type == typeof(Color))
                return new Color(
                    ReadRequiredJsonFloat(raw, "r"),
                    ReadRequiredJsonFloat(raw, "g"),
                    ReadRequiredJsonFloat(raw, "b"),
                    TryReadJsonNumberMember(raw, "a", out var a) ? a : 1f);

            // List what ConvertJsonValue CAN do so the model can pick a
            // convertible representation instead of guessing again.
            throw new InvalidOperationException(
                "Unsupported component property type: " + type.FullName +
                ". Supported: string, bool, enum, numeric, Vector2, Vector3, Color.");
        }

        private static bool IsNumericType(Type type)
        {
            return type == typeof(byte)
                || type == typeof(sbyte)
                || type == typeof(short)
                || type == typeof(ushort)
                || type == typeof(int)
                || type == typeof(uint)
                || type == typeof(long)
                || type == typeof(ulong)
                || type == typeof(float)
                || type == typeof(double)
                || type == typeof(decimal);
        }

        private static bool ParseJsonBool(string raw)
        {
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
                return false;
            throw new InvalidOperationException("Expected boolean JSON value.");
        }

        private static double ParseJsonDouble(string raw)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new InvalidOperationException("Expected numeric JSON value.");
            return value;
        }

        private static float ReadRequiredJsonFloat(string raw, string memberName)
        {
            if (TryReadJsonNumberMember(raw, memberName, out var value))
                return value;
            throw new InvalidOperationException("Missing numeric JSON member: " + memberName);
        }

        private static bool TryReadJsonNumberMember(string raw, string memberName, out float value)
        {
            value = 0f;
            if (!TryExtractJsonProperty(raw, memberName, out var memberRaw))
                return false;
            if (!float.TryParse(memberRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                throw new InvalidOperationException("JSON member " + memberName + " must be numeric.");
            return true;
        }

        private static bool TryExtractJsonProperty(string json, string propertyName, out string rawValue)
        {
            rawValue = "";
            var text = json ?? "";
            var key = "\"" + propertyName + "\"";
            for (var i = 0; i < text.Length; i++)
            {
                if (!StringStartsWith(text, i, key))
                    continue;
                var cursor = i + key.Length;
                cursor = SkipWhitespace(text, cursor);
                if (cursor >= text.Length || text[cursor] != ':')
                    continue;
                cursor = SkipWhitespace(text, cursor + 1);
                var end = FindJsonValueEnd(text, cursor);
                if (end <= cursor)
                    return false;
                rawValue = text.Substring(cursor, end - cursor);
                return true;
            }
            return false;
        }

        private static int SkipWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
                index++;
            return index;
        }

        private static bool StringStartsWith(string text, int index, string value)
        {
            if (index < 0 || index + value.Length > text.Length)
                return false;
            return string.CompareOrdinal(text, index, value, 0, value.Length) == 0;
        }

        private static int FindJsonValueEnd(string text, int start)
        {
            if (start >= text.Length)
                return start;

            var first = text[start];
            if (first == '"')
            {
                var escaped = false;
                for (var i = start + 1; i < text.Length; i++)
                {
                    var ch = text[i];
                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }
                    if (ch == '\\')
                    {
                        escaped = true;
                        continue;
                    }
                    if (ch == '"')
                        return i + 1;
                }
                return text.Length;
            }

            if (first == '{' || first == '[')
            {
                var depth = 0;
                var inString = false;
                var escaped = false;
                for (var i = start; i < text.Length; i++)
                {
                    var ch = text[i];
                    if (inString)
                    {
                        if (escaped)
                        {
                            escaped = false;
                            continue;
                        }
                        if (ch == '\\')
                        {
                            escaped = true;
                            continue;
                        }
                        if (ch == '"')
                            inString = false;
                        continue;
                    }
                    if (ch == '"')
                    {
                        inString = true;
                        continue;
                    }
                    if (ch == '{' || ch == '[')
                        depth++;
                    if (ch == '}' || ch == ']')
                    {
                        depth--;
                        if (depth == 0)
                            return i + 1;
                    }
                }
                return text.Length;
            }

            for (var i = start; i < text.Length; i++)
            {
                var ch = text[i];
                if (ch == ',' || ch == '}')
                    return i;
            }
            return text.Length;
        }

    }
}

namespace Pie
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Reflection;
    using UnityEngine;
    using UnityEngine.SceneManagement;

    // Merged from Runtime/UnityCapabilities/PieUnityHostRuntime.SceneQueries.cs
    public static partial class PieUnityHostRuntime
    {
        private static string ReadJsonStringOrRaw(string raw)
        {
            raw = (raw ?? "").Trim();
            if (raw.Length >= 2 && raw[0] == '"' && raw[raw.Length - 1] == '"')
                return UnescapeJsonString(raw.Substring(1, raw.Length - 2));
            return raw;
        }

        private static string UnescapeJsonString(string value)
        {
            var result = new System.Text.StringBuilder();
            for (var i = 0; i < value.Length; i++)
            {
                var ch = value[i];
                if (ch != '\\' || i + 1 >= value.Length)
                {
                    result.Append(ch);
                    continue;
                }

                var escaped = value[++i];
                switch (escaped)
                {
                    case '"': result.Append('"'); break;
                    case '\\': result.Append('\\'); break;
                    case '/': result.Append('/'); break;
                    case 'b': result.Append('\b'); break;
                    case 'f': result.Append('\f'); break;
                    case 'n': result.Append('\n'); break;
                    case 'r': result.Append('\r'); break;
                    case 't': result.Append('\t'); break;
                    case 'u':
                        if (i + 4 >= value.Length)
                            throw new InvalidOperationException("Invalid JSON unicode escape.");
                        var hex = value.Substring(i + 1, 4);
                        result.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default:
                        result.Append(escaped);
                        break;
                }
            }
            return result.ToString();
        }

        private static Type ResolveComponentType(string componentTypeName)
        {
            var requested = (componentTypeName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(requested))
                throw new InvalidOperationException("componentType is required.");

            // Accept assembly-qualified forms ("Pie.PieRunner, Pie.Runtime")
            // by matching on the type-name part; models routinely emit the
            // qualified spelling even though only FullName/ShortName are
            // compared below.
            var typeNameOnly = requested;
            var asmIndex = requested.IndexOf(',');
            if (asmIndex > 0) typeNameOnly = requested.Substring(0, asmIndex).Trim();
            if (string.IsNullOrWhiteSpace(typeNameOnly))
                throw new InvalidOperationException("Component type not found: " + requested);

            var matches = new List<Type>();
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (var i = 0; i < assemblies.Length; i++)
            {
                Type[] types;
                try
                {
                    types = assemblies[i].GetTypes();
                }
                catch
                {
                    continue;
                }

                for (var j = 0; j < types.Length; j++)
                {
                    var type = types[j];
                    if (type == null || !typeof(Component).IsAssignableFrom(type) || type.IsAbstract)
                        continue;
                    if (string.Equals(type.FullName, typeNameOnly, StringComparison.Ordinal)
                        || string.Equals(type.Name, typeNameOnly, StringComparison.Ordinal))
                    {
                        matches.Add(type);
                    }
                }
            }

            if (matches.Count == 0)
                throw new InvalidOperationException("Component type not found: " + requested);
            if (matches.Count > 1)
                throw new InvalidOperationException("Component type is ambiguous: " + requested + ". Use a full type name.");
            return matches[0];
        }

#if UNITY_EDITOR
        private static void MarkSceneObjectChanged(GameObject gameObject)
        {
            if (gameObject == null || UnityEditor.EditorApplication.isPlaying)
                return;
            UnityEditor.EditorUtility.SetDirty(gameObject);
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
        }

        private static void MarkComponentChanged(Component component)
        {
            if (component == null || UnityEditor.EditorApplication.isPlaying)
                return;
            UnityEditor.EditorUtility.SetDirty(component);
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(component.gameObject.scene);
        }
#endif

        private static List<Scene> GetLoadedScenesOrdered(string sceneFilter = null)
        {
            var ordered = new List<Scene>();
            var active = SceneManager.GetActiveScene();
            var matchesFilter = new Func<Scene, bool>(s =>
                s.IsValid() && s.isLoaded && (
                    string.IsNullOrWhiteSpace(sceneFilter)
                    || string.Equals(s.path, sceneFilter, StringComparison.Ordinal)
                    || string.Equals(s.name, sceneFilter, StringComparison.Ordinal)));

            if (matchesFilter(active))
                ordered.Add(active);

            var count = SceneManager.sceneCount;
            for (var i = 0; i < count; i++)
            {
                var candidate = SceneManager.GetSceneAt(i);
                if (!matchesFilter(candidate))
                    continue;
                if (active.IsValid() && candidate == active)
                    continue;
                ordered.Add(candidate);
            }
            return ordered;
        }

        private static PieUnityRef[] QuerySceneObjects(PieUnityQueryPayload payload)
        {
            var limit = Math.Max(1, payload.limit <= 0 ? 20 : payload.limit);
            var results = new List<PieUnityRef>();
            var scenes = GetLoadedScenesOrdered();
            for (var s = 0; s < scenes.Count && results.Count < limit; s++)
            {
                var roots = scenes[s].GetRootGameObjects();
                for (var i = 0; i < roots.Length; i++)
                {
                    CollectMatches(roots[i], payload, results, limit);
                    if (results.Count >= limit)
                        break;
                }
            }

            return results.ToArray();
        }

        private static void CollectMatches(GameObject gameObject, PieUnityQueryPayload payload, List<PieUnityRef> results, int limit)
        {
            if (gameObject == null || results.Count >= limit)
                return;

            if (Matches(gameObject, payload))
                results.Add(ToRef(gameObject));

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount && results.Count < limit; i++)
                CollectMatches(transform.GetChild(i).gameObject, payload, results, limit);
        }

        // Reusable component scratch list for Matches' type filter: a type-
        // filtered scene query walks the whole hierarchy and used to allocate
        // one Component[] per visited object (O(objects × components) garbage
        // in a single synchronous query). GetComponents(List<T>) fills the
        // pooled list instead; [ThreadStatic] keeps it safe if a query is
        // ever dispatched off the main thread through PieDevRpcDispatcher.
        [ThreadStatic]
        private static List<Component> _matchComponentScratch;

        private static bool Matches(GameObject gameObject, PieUnityQueryPayload payload)
        {
            if (gameObject == null)
                return false;

            if (!string.IsNullOrWhiteSpace(payload.scope)
                && !string.Equals(payload.scope, "scene_object", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(payload.name)
                && !string.Equals(gameObject.name, payload.name, StringComparison.Ordinal))
                return false;

            if (!string.IsNullOrWhiteSpace(payload.path)
                && !string.Equals(BuildHierarchyPath(gameObject.transform), payload.path, StringComparison.Ordinal))
                return false;

            if (!string.IsNullOrWhiteSpace(payload.type))
            {
                // Name/path mismatches already short-circuited above; only now
                // pay the component scan, and reuse the scratch list so the
                // per-object array allocation is gone.
                var scratch = _matchComponentScratch ??= new List<Component>(16);
                scratch.Clear();
                gameObject.GetComponents(scratch);
                var matched = false;
                for (var i = 0; i < scratch.Count; i++)
                {
                    var component = scratch[i];
                    var typeName = component != null ? component.GetType().Name : "";
                    var fullName = component != null ? component.GetType().FullName : "";
                    if (string.Equals(typeName, payload.type, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fullName, payload.type, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                    return false;
            }

            return true;
        }

        private static PieUnityRef ResolveTarget(PieUnityRef target)
        {
            if (HasRef(target))
                return target;

            return null;
        }

        private static bool HasRef(PieUnityRef target)
        {
            if (target == null)
                return false;

            return !string.IsNullOrWhiteSpace(target.id)
                || !string.IsNullOrWhiteSpace(target.path)
                || !string.IsNullOrWhiteSpace(target.name);
        }

        private static GameObject ResolveSceneObject(PieUnityRef target)
        {
            if (target == null)
                return null;

            var scenes = GetLoadedScenesOrdered(target.scene);
            if (!string.IsNullOrWhiteSpace(target.id))
            {
                // Instance ID is authoritative when present: never silently fall
                // back to path/name when an explicit ID is stale, or a mutation
                // could destroy/edit a different same-named object.
                var searchScenes = scenes.Count > 0 ? scenes : GetLoadedScenesOrdered();
                for (var s = 0; s < searchScenes.Count; s++)
                {
                    var roots = searchScenes[s].GetRootGameObjects();
                    for (var i = 0; i < roots.Length; i++)
                    {
                        var resolved = ResolveSceneObjectByIdRecursive(roots[i], target.id);
                        if (resolved != null)
                            return resolved;
                    }
                }
                return null;
            }

            if (!string.IsNullOrWhiteSpace(target.path))
            {
                var matches = new List<GameObject>(2);
                for (var s = 0; s < scenes.Count && matches.Count < 2; s++)
                {
                    var roots = scenes[s].GetRootGameObjects();
                    for (var i = 0; i < roots.Length && matches.Count < 2; i++)
                        CollectSceneObjectsByPathRecursive(roots[i], target.path, matches);
                }
                if (matches.Count > 1)
                    throw new InvalidOperationException($"Ambiguous scene object path '{target.path}'; specify ref.id.");
                return matches.Count == 1 ? matches[0] : null;
            }

            if (!string.IsNullOrWhiteSpace(target.name))
            {
                var matches = new List<GameObject>(2);
                for (var s = 0; s < scenes.Count && matches.Count < 2; s++)
                {
                    var roots = scenes[s].GetRootGameObjects();
                    for (var i = 0; i < roots.Length && matches.Count < 2; i++)
                        CollectSceneObjectsByNameRecursive(roots[i], target.name, matches);
                }
                if (matches.Count > 1)
                    throw new InvalidOperationException($"Ambiguous scene object name '{target.name}'; specify ref.id or ref.path.");
                return matches.Count == 1 ? matches[0] : null;
            }

            return null;
        }

        private static GameObject ResolveSceneObjectByIdRecursive(GameObject gameObject, string id)
        {
            if (gameObject == null)
                return null;
            if (string.Equals(id, gameObject.GetInstanceID().ToString(), StringComparison.Ordinal))
                return gameObject;

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount; i++)
            {
                var resolved = ResolveSceneObjectByIdRecursive(transform.GetChild(i).gameObject, id);
                if (resolved != null)
                    return resolved;
            }
            return null;
        }

        private static void CollectSceneObjectsByPathRecursive(GameObject gameObject, string path, List<GameObject> matches)
        {
            if (gameObject == null || matches.Count >= 2)
                return;
            if (string.Equals(path, BuildHierarchyPath(gameObject.transform), StringComparison.Ordinal))
                matches.Add(gameObject);

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount && matches.Count < 2; i++)
                CollectSceneObjectsByPathRecursive(transform.GetChild(i).gameObject, path, matches);
        }

        private static void CollectSceneObjectsByNameRecursive(GameObject gameObject, string name, List<GameObject> matches)
        {
            if (gameObject == null || matches.Count >= 2)
                return;
            if (string.Equals(name, gameObject.name, StringComparison.Ordinal))
                matches.Add(gameObject);

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount && matches.Count < 2; i++)
                CollectSceneObjectsByNameRecursive(transform.GetChild(i).gameObject, name, matches);
        }

        private static GameObject ResolveSceneObjectByQuery(string nameOrPath)
        {
            var payload = new PieUnityQueryPayload
            {
                scope = "scene_object",
                name = nameOrPath.IndexOf('/') >= 0 ? "" : nameOrPath,
                path = nameOrPath.IndexOf('/') >= 0 ? nameOrPath : "",
                limit = 2,
            };
            var refs = QuerySceneObjects(payload);
            if (refs.Length != 1)
                return null;
            return ResolveSceneObject(refs[0]);
        }

        private static PieUnityRef ToRef(GameObject gameObject)
        {
            return new PieUnityRef
            {
                scope = "scene_object",
                mode = PieUnityCapabilityRegistry.Mode,
                id = gameObject.GetInstanceID().ToString(),
                path = BuildHierarchyPath(gameObject.transform),
                name = gameObject.name ?? "",
                type = gameObject.GetType().FullName ?? "UnityEngine.GameObject",
                scene = gameObject.scene.path ?? gameObject.scene.name ?? "",
                parentPath = gameObject.transform.parent != null ? BuildHierarchyPath(gameObject.transform.parent) : "",
            };
        }

        private static string[] GetComponentTypes(GameObject gameObject)
        {
            var components = gameObject.GetComponents<Component>();
            var items = new List<string>();
            for (var i = 0; i < components.Length; i++)
            {
                var type = components[i] != null ? components[i].GetType().FullName : "";
                if (!string.IsNullOrWhiteSpace(type))
                    items.Add(type);
            }
            return items.ToArray();
        }

        private static string BuildHierarchyPath(Transform transform)
        {
            if (transform == null)
                return "";

            var names = new List<string>();
            var current = transform;
            while (current != null)
            {
                names.Add(current.name ?? "");
                current = current.parent;
            }
            names.Reverse();
            return string.Join("/", names.ToArray());
        }

    }
}

namespace Pie
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using UnityEngine;

    // Merged from Runtime/UnityCapabilities/PieUnityInstanceRegistry.cs
    public static class PieUnityInstanceRegistry
    {
        private static readonly object FileSyncRoot = new object();
        private static readonly ConcurrentDictionary<string, long> ActiveRegistrationEpochs =
            new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private static long _registrationEpoch;
        private static int _heartbeatWriteInFlight;
        private const int IoRetryCount = 5;
        private const int IoRetryDelayMs = 25;

        public static void Register(string instanceId, string projectPath, string projectName, string mode, int port, string token, string productName = "", string applicationIdentifier = "")
        {
            try
            {
                var epoch = Interlocked.Increment(ref _registrationEpoch);
                if (!string.IsNullOrWhiteSpace(instanceId))
                    ActiveRegistrationEpochs[instanceId] = epoch;
                var instance = BuildInstanceRecord(instanceId, projectPath, projectName, mode, port, token, productName, applicationIdentifier);
                var json = JsonUtility.ToJson(instance, true);
                lock (FileSyncRoot)
                {
                    WriteInstanceFile(instance, json);
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieUnityInstanceRegistry] Register failed: {ex.Message}");
            }
        }

        public static void RegisterHeartbeatAsync(string instanceId, string projectPath, string projectName, string mode, int port, string token, string productName = "", string applicationIdentifier = "")
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                return;
            if (!ActiveRegistrationEpochs.TryGetValue(instanceId, out var epoch))
            {
                epoch = Interlocked.Increment(ref _registrationEpoch);
                ActiveRegistrationEpochs[instanceId] = epoch;
            }
            if (Interlocked.CompareExchange(ref _heartbeatWriteInFlight, 1, 0) != 0)
                return;

            PieUnityInstance instance;
            string json;
            try
            {
                instance = BuildInstanceRecord(instanceId, projectPath, projectName, mode, port, token, productName, applicationIdentifier);
                json = JsonUtility.ToJson(instance, true);
            }
            catch
            {
                Interlocked.Exchange(ref _heartbeatWriteInFlight, 0);
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    lock (FileSyncRoot)
                    {
                        if (!ActiveRegistrationEpochs.TryGetValue(instanceId, out var currentEpoch) || currentEpoch != epoch)
                            return;
                        WriteInstanceFile(instance, json);
                    }
                }
                catch (Exception ex)
                {
                    PieDiagnostics.Verbose($"[PieUnityInstanceRegistry] Heartbeat register failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _heartbeatWriteInFlight, 0);
                }
            });
        }

        private static PieUnityInstance BuildInstanceRecord(string instanceId, string projectPath, string projectName, string mode, int port, string token, string productName, string applicationIdentifier)
        {
            var pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new PieUnityInstance
            {
                instanceId = instanceId,
                projectPath = projectPath,
                projectName = projectName,
                displayName = string.IsNullOrWhiteSpace(productName) ? projectName : productName,
                productName = productName,
                applicationIdentifier = applicationIdentifier,
                mode = mode,
                port = port,
                token = token,
                pid = pid,
                lastSeenUnix = now,
                version = PieUnityCapabilitiesConstants.Version,
                packageVersion = PieUnityCapabilitiesConstants.Version,
            };
        }

        public static void Unregister(string instanceId)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(instanceId))
                    ActiveRegistrationEpochs.TryRemove(instanceId, out _);
                lock (FileSyncRoot)
                {
                    TryDeleteInstanceFile(instanceId);
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieUnityInstanceRegistry] Unregister cleanup skipped: {ex.Message}");
            }
        }

        public static PieUnityInstance[] ReadAll()
        {
            try
            {
                lock (FileSyncRoot)
                {
                    return SelectDiscoverableOwners(ReadAllInternal()).ToArray();
                }
            }
            catch
            {
                return new PieUnityInstance[0];
            }
        }

        public static PieUnityInstance[] ReadAllActive()
        {
            try
            {
                lock (FileSyncRoot)
                {
                    return ReadAllInternal().ToArray();
                }
            }
            catch
            {
                return new PieUnityInstance[0];
            }
        }

        public static PieUnityDiscoverableSnapshot GetCurrentProcessSnapshot(string projectPath)
        {
            try
            {
                lock (FileSyncRoot)
                {
                    var pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                    var normalizedProjectPath = NormalizeProjectPath(projectPath);
                    var active = ReadAllInternal();
                    var local = active.FindAll(item =>
                        item != null
                        && item.pid == pid
                        && (string.IsNullOrWhiteSpace(normalizedProjectPath) || string.Equals(NormalizeProjectPath(item.projectPath), normalizedProjectPath, StringComparison.OrdinalIgnoreCase)));

                    var owner = SelectOwner(local);
                    var runtimeActive = local.Exists(item => string.Equals(item.mode, "runtime", StringComparison.OrdinalIgnoreCase));
                    var editorActive = local.Exists(item => string.Equals(item.mode, "editor", StringComparison.OrdinalIgnoreCase));
                    return new PieUnityDiscoverableSnapshot
                    {
                        discoverableOwner = owner,
                        runtimeActive = runtimeActive,
                        editorActive = editorActive,
                        editorSuppressedByRuntime = runtimeActive && editorActive && owner != null && string.Equals(owner.mode, "runtime", StringComparison.OrdinalIgnoreCase),
                    };
                }
            }
            catch
            {
                return new PieUnityDiscoverableSnapshot();
            }
        }

        private static List<PieUnityInstance> ReadAllInternal()
        {
            var directoryPath = PieUnityCapabilitiesConstants.InstancesDirectory;
            if (!Directory.Exists(directoryPath))
                return new List<PieUnityInstance>();

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var next = new List<PieUnityInstance>();
            var filePaths = Directory.GetFiles(directoryPath, "*.json");
            for (var i = 0; i < filePaths.Length; i++)
            {
                var item = TryReadInstanceFile(filePaths[i]);
                if (!IsValidIdentity(item))
                {
                    TryDeleteStaleFile(filePaths[i]);
                    continue;
                }

                if (IsExpired(item, now))
                {
                    TryDeleteStaleFile(filePaths[i]);
                    continue;
                }
                next.Add(item);
            }

            return next;
        }

        private static List<PieUnityInstance> SelectDiscoverableOwners(List<PieUnityInstance> active)
        {
            var next = new List<PieUnityInstance>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < active.Count; i++)
            {
                var item = active[i];
                var key = NormalizeProjectPath(item != null ? item.projectPath : "");
                if (string.IsNullOrWhiteSpace(key))
                    key = item != null ? (item.instanceId ?? "") : "";
                if (!seen.Add(key))
                    continue;

                var matches = active.FindAll(candidate =>
                    string.Equals(NormalizeProjectPath(candidate != null ? candidate.projectPath : ""), key, StringComparison.OrdinalIgnoreCase));
                var owner = SelectOwner(matches);
                if (owner != null)
                    next.Add(owner);
            }

            return next;
        }

        private static PieUnityInstance SelectOwner(List<PieUnityInstance> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return null;

            PieUnityInstance best = null;
            for (var i = 0; i < candidates.Count; i++)
            {
                var item = candidates[i];
                if (item == null)
                    continue;
                if (best == null)
                {
                    best = item;
                    continue;
                }

                var itemIsRuntime = string.Equals(item.mode, "runtime", StringComparison.OrdinalIgnoreCase);
                var bestIsRuntime = string.Equals(best.mode, "runtime", StringComparison.OrdinalIgnoreCase);
                if (itemIsRuntime != bestIsRuntime)
                {
                    if (itemIsRuntime)
                        best = item;
                    continue;
                }

                if (item.lastSeenUnix > best.lastSeenUnix)
                {
                    best = item;
                    continue;
                }

                if (item.lastSeenUnix == best.lastSeenUnix
                    && string.Compare(item.instanceId ?? "", best.instanceId ?? "", StringComparison.OrdinalIgnoreCase) < 0)
                    best = item;
            }

            return best;
        }

        private static string NormalizeProjectPath(string projectPath)
        {
            return (projectPath ?? "").Replace("\\", "/").Trim();
        }

        private const uint PosixDirMode0700 = 0x1C0; // 0700
        private const uint PosixFileMode0600 = 0x180; // 0600
        private const int PosixEexist = 17;

        private const uint WinTokenQuery = 0x0008;
        private const int WinTokenUserClass = 1;
        private const uint WinSddlRevision1 = 1;
        private const int WinSeFileObject = 1;
        private const uint WinDaclSecurityInformation = 0x00000004;
        private const uint WinProtectedDaclSecurityInformation = 0x80000000;

        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
        private static extern int PosixChmod(byte[] pathname, uint mode);

        [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
        private static extern int PosixMkdir(byte[] pathname, uint mode);

        [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
        private static extern int PosixRename(byte[] oldpath, byte[] newpath);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            IntPtr tokenInformation,
            uint tokenInformationLength,
            out uint returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string stringSecurityDescriptor,
            uint stringSDRevision,
            out IntPtr securityDescriptor,
            IntPtr securityDescriptorSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetSecurityDescriptorDacl(
            IntPtr pSecurityDescriptor,
            out bool bDaclPresent,
            out IntPtr pDacl,
            out bool bDaclDefaulted);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint SetNamedSecurityInfoW(
            string pObjectName,
            int objectType,
            uint securityInfo,
            IntPtr psidOwner,
            IntPtr psidGroup,
            IntPtr pDacl,
            IntPtr pSacl);

        private static bool IsPosixPlatform()
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                || RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        }

        private static byte[] ToNullTerminatedUtf8(string value)
        {
            var byteCount = Encoding.UTF8.GetByteCount(value);
            var buffer = new byte[byteCount + 1];
            Encoding.UTF8.GetBytes(value, 0, value.Length, buffer, 0);
            buffer[byteCount] = 0;
            return buffer;
        }

        private static void AssertNotReparsePoint(string path, string kind)
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Refusing to use symlink/reparse point {kind} for Unity RPC credentials: {path}");
            }
        }

        private static string GetCurrentWindowsUserSid()
        {
            IntPtr tokenHandle = IntPtr.Zero;
            IntPtr tokenInfoBuffer = IntPtr.Zero;
            IntPtr stringSidPtr = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), WinTokenQuery, out tokenHandle))
                    throw new IOException($"OpenProcessToken failed with Win32 error {Marshal.GetLastWin32Error()}.");

                uint needed = 0;
                GetTokenInformation(tokenHandle, WinTokenUserClass, IntPtr.Zero, 0, out needed);
                if (needed == 0)
                    throw new IOException($"GetTokenInformation size query failed with Win32 error {Marshal.GetLastWin32Error()}.");

                tokenInfoBuffer = Marshal.AllocHGlobal((int)needed);
                if (!GetTokenInformation(tokenHandle, WinTokenUserClass, tokenInfoBuffer, needed, out _))
                    throw new IOException($"GetTokenInformation failed with Win32 error {Marshal.GetLastWin32Error()}.");

                // TOKEN_USER starts with SID_AND_ATTRIBUTES { IntPtr Sid; uint Attributes; }
                var userSidPtr = Marshal.ReadIntPtr(tokenInfoBuffer);
                if (userSidPtr == IntPtr.Zero)
                    throw new IOException("Resolved Windows user SID pointer was null.");

                if (!ConvertSidToStringSidW(userSidPtr, out stringSidPtr) || stringSidPtr == IntPtr.Zero)
                    throw new IOException($"ConvertSidToStringSidW failed with Win32 error {Marshal.GetLastWin32Error()}.");

                var sid = Marshal.PtrToStringUni(stringSidPtr);
                if (string.IsNullOrWhiteSpace(sid))
                    throw new IOException("Resolved Windows user SID string was empty.");
                return sid;
            }
            finally
            {
                if (stringSidPtr != IntPtr.Zero) LocalFree(stringSidPtr);
                if (tokenInfoBuffer != IntPtr.Zero) Marshal.FreeHGlobal(tokenInfoBuffer);
                if (tokenHandle != IntPtr.Zero) CloseHandle(tokenHandle);
            }
        }

        private static void ApplyWindowsPrivateAcl(string path, bool isDirectory)
        {
            var userSid = GetCurrentWindowsUserSid();
            var sddl = isDirectory
                ? $"D:P(A;OICI;FA;;;{userSid})"
                : $"D:P(A;;FA;;;{userSid})";

            IntPtr sdPtr = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, WinSddlRevision1, out sdPtr, IntPtr.Zero) || sdPtr == IntPtr.Zero)
                    throw new IOException($"ConvertStringSecurityDescriptorToSecurityDescriptorW failed with Win32 error {Marshal.GetLastWin32Error()}.");

                if (!GetSecurityDescriptorDacl(sdPtr, out var daclPresent, out var daclPtr, out _) || !daclPresent || daclPtr == IntPtr.Zero)
                    throw new IOException($"GetSecurityDescriptorDacl failed with Win32 error {Marshal.GetLastWin32Error()}.");

                var status = SetNamedSecurityInfoW(
                    path,
                    WinSeFileObject,
                    WinDaclSecurityInformation | WinProtectedDaclSecurityInformation,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    daclPtr,
                    IntPtr.Zero);
                if (status != 0)
                    throw new IOException($"SetNamedSecurityInfoW failed with Win32 error {status} for {path}.");
            }
            finally
            {
                if (sdPtr != IntPtr.Zero) LocalFree(sdPtr);
            }
        }

        private static void EnsurePrivateDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                throw new InvalidOperationException("Instances directory path is empty.");

            var parentDir = Path.GetDirectoryName(directoryPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && !Directory.Exists(parentDir))
                Directory.CreateDirectory(parentDir);

            AssertNotReparsePoint(directoryPath, "directory");

            if (IsPosixPlatform())
            {
                var utf8Path = ToNullTerminatedUtf8(directoryPath);
                if (!Directory.Exists(directoryPath))
                {
                    if (PosixMkdir(utf8Path, PosixDirMode0700) != 0)
                    {
                        var errno = Marshal.GetLastWin32Error();
                        if (errno != PosixEexist && !Directory.Exists(directoryPath))
                            throw new IOException($"Failed to create private instances directory ({directoryPath}), errno={errno}.");
                    }
                }
                AssertNotReparsePoint(directoryPath, "directory");
                if (PosixChmod(utf8Path, PosixDirMode0700) != 0)
                    throw new IOException($"Failed to enforce 0700 permissions on instances directory ({directoryPath}), errno={Marshal.GetLastWin32Error()}.");
                return;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Directory.CreateDirectory(directoryPath);
                AssertNotReparsePoint(directoryPath, "directory");
                ApplyWindowsPrivateAcl(directoryPath, isDirectory: true);
                return;
            }

            throw new PlatformNotSupportedException("Cannot enforce user-private permissions for Unity RPC instance directory on this platform.");
        }

        private static void EnforcePrivateFilePermissions(string filePath)
        {
            AssertNotReparsePoint(filePath, "file");

            if (IsPosixPlatform())
            {
                var utf8Path = ToNullTerminatedUtf8(filePath);
                if (PosixChmod(utf8Path, PosixFileMode0600) != 0)
                    throw new IOException($"Failed to enforce 0600 permissions on instance file ({filePath}), errno={Marshal.GetLastWin32Error()}.");
                return;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                ApplyWindowsPrivateAcl(filePath, isDirectory: false);
                return;
            }

            throw new PlatformNotSupportedException("Cannot enforce user-private permissions for Unity RPC instance file on this platform.");
        }

        private static bool IsOnMainThread()
        {
            var mainId = PieDevRpcDispatcher.MainThreadId;
            return mainId > 0 && Thread.CurrentThread.ManagedThreadId == mainId;
        }

        private static bool WaitForRetryIfAllowed(int attempt)
        {
            if (attempt + 1 >= IoRetryCount)
                return false;
            if (IsOnMainThread())
                return false;
            Thread.Sleep(IoRetryDelayMs * (attempt + 1));
            return true;
        }

        private static void WriteInstanceFile(PieUnityInstance instance, string preSerializedJson = null)
        {
            if (!IsValidIdentity(instance))
                throw new InvalidOperationException("Cannot register a Unity instance without a valid identity.");

            EnsurePrivateDirectory(PieUnityCapabilitiesConstants.InstancesDirectory);
            var targetPath = BuildInstanceFilePath(instance);
            AssertNotReparsePoint(targetPath, "file");
            var json = preSerializedJson ?? JsonUtility.ToJson(instance, true);
            var tempPath = targetPath + "." + System.Diagnostics.Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N") + ".tmp";

            Exception lastError = null;
            for (var attempt = 0; attempt < IoRetryCount; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        // Lock down permissions BEFORE writing the bearer token payload.
                        EnforcePrivateFilePermissions(tempPath);
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
                        {
                            writer.Write(json);
                            writer.Flush();
                            stream.Flush(true);
                        }
                    }

                    AssertNotReparsePoint(targetPath, "file");
                    if (IsPosixPlatform())
                    {
                        if (PosixRename(ToNullTerminatedUtf8(tempPath), ToNullTerminatedUtf8(targetPath)) != 0)
                            throw new IOException($"POSIX atomic rename failed for {targetPath}, errno={Marshal.GetLastWin32Error()}.");
                    }
                    else if (File.Exists(targetPath))
                    {
                        File.Replace(tempPath, targetPath, null, true);
                    }
                    else
                    {
                        File.Move(tempPath, targetPath);
                    }

                    try
                    {
                        EnforcePrivateFilePermissions(targetPath);
                    }
                    catch
                    {
                        // Fail closed: never leave an instance bearer token file with unverified permissions.
                        try
                        {
                            if (File.Exists(targetPath))
                                File.Delete(targetPath);
                        }
                        catch
                        {
                            // Best-effort cleanup on fail-closed path.
                        }
                        throw;
                    }

                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                    return;
                }
                catch (PlatformNotSupportedException)
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Ignore temp cleanup failures.
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Ignore temp cleanup failures.
                    }

                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
            }

            throw lastError ?? new IOException("Failed to write Unity instance registry.");
        }

        private static PieUnityInstance TryReadInstanceFile(string filePath)
        {
            for (var attempt = 0; attempt < IoRetryCount; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    {
                        var json = reader.ReadToEnd();
                        if (string.IsNullOrWhiteSpace(json))
                            return null;
                        return JsonUtility.FromJson<PieUnityInstance>(json);
                    }
                }
                catch (IOException)
                {
                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        private static string BuildInstanceFilePath(PieUnityInstance instance)
        {
            var instanceId = instance != null ? (instance.instanceId ?? "") : "";
            var pid = instance != null ? instance.pid : 0;
            var port = instance != null ? instance.port : 0;
            return Path.Combine(PieUnityCapabilitiesConstants.InstancesDirectory, instanceId + "_" + pid + "_" + port + ".json");
        }

        private static bool IsExpired(PieUnityInstance item, long now)
        {
            if (item == null)
                return true;

            if (now - item.lastSeenUnix > PieUnityCapabilitiesConstants.RegistryTtlSeconds)
                return true;

            if (!IsProcessAlive(item.pid))
                return true;

            return false;
        }

        private static bool IsValidIdentity(PieUnityInstance item)
        {
            if (item == null)
                return false;
            if (string.IsNullOrWhiteSpace(item.instanceId))
                return false;
            if (string.IsNullOrWhiteSpace(item.projectPath))
                return false;
            if (string.IsNullOrWhiteSpace(item.mode))
                return false;
            if (item.port <= 0)
                return false;
            if (item.pid <= 0)
                return false;
            if (item.lastSeenUnix <= 0)
                return false;
            return true;
        }

        private static void TryDeleteInstanceFile(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                return;
            if (!Directory.Exists(PieUnityCapabilitiesConstants.InstancesDirectory))
                return;
            var pattern = instanceId + "_" + System.Diagnostics.Process.GetCurrentProcess().Id + "_*.json";
            var filePaths = Directory.GetFiles(PieUnityCapabilitiesConstants.InstancesDirectory, pattern);
            for (var i = 0; i < filePaths.Length; i++)
                TryDeleteStaleFile(filePaths[i]);
        }

        private static void TryDeleteStaleFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return;

            for (var attempt = 0; attempt < IoRetryCount; attempt++)
            {
                try
                {
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                    return;
                }
                catch (IOException)
                {
                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
                catch (UnauthorizedAccessException)
                {
                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
                catch
                {
                    return;
                }
            }
        }

        private static bool IsProcessAlive(int pid)
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            // IL2CPP's GetExitCodeProcess can trap in native code (not a catchable
            // exception). IsExpired already checks the registry heartbeat lease.
            return pid > 0;
#else
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(pid))
                    return process != null && !process.HasExited;
            }
            catch
            {
                return false;
            }
#endif
        }
    }
}
#endif
// </pie-unity-merged-runtime>
