#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Pie
{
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

#endif
