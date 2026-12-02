using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using UnityEngine;

namespace Pie
{
    public sealed class PieDeciderOptions
    {
        public string DeciderId = "";
        /// <summary>When true (default) and no explicit endpoint is given, resolves ~/.pie/models.json gameUse.decision (e.g. Jev).</summary>
        public bool UseDefault = true;
        public string Protocol = "";
        public string Provider = "";
        public string ModelId = "";
        public string BaseUrl = "";
        public string Model = "";
        /// <summary>Optional inline API key; prefer leaving empty so credentials stay in ~/.pie/models.json or env vars.</summary>
        public string ApiKey = "";
        public string ApiKeyEnv = "";
        public int TimeoutMs = 0;
        public int CacheTtlMs = -1;
        public int CacheMaxEntries = 0;
        public int WarmEveryMs = -1;
    }

    public sealed class PieDecideRequest
    {
        public string RequestId = "";
        public bool InterruptPrevious = true;
        public string Goal = "";
        public string Instructions = "";
        /// <summary>JSON object string for current game state/facts (e.g. {"lane":0,"speed":0}).</summary>
        public string SituationJson = "{}";
        /// <summary>JSON object string for single-question options (name -> description or {description,facts}).</summary>
        public string OptionsJson = "";
        /// <summary>JSON object string for multi-question System One choices (questionKey -> {instructions,options}).</summary>
        public string QuestionsJson = "";
    }

    public sealed class PieDecideResult
    {
        public string DeciderId = "";
        public string RequestId = "";
        public int Generation;
        public string Choice = "";
        /// <summary>Raw JSON object string mapping question keys to chosen option names for multi-question calls.</summary>
        public string AnswersJson = "";
        public string Input = "";
        public string Reason = "";
        public string Model = "";
        public string Source = "";
        public bool Cached;
        public int LatencyMs;
        public int InputTokens;
        public int OutputTokens;
        public int CacheReadTokens;

        /// <summary>Reads a flat string value by key from AnswersJson (multi-question result).</summary>
        public bool TryGetAnswer(string questionKey, out string choice)
        {
            choice = "";
            if (string.IsNullOrEmpty(questionKey) || string.IsNullOrWhiteSpace(AnswersJson))
                return false;
            return TryParseFlatStringMap(AnswersJson, questionKey, out choice);
        }

        /// <summary>Minimal strict RFC-8259 flat JSON object parser supporting full escapes in both keys and values.</summary>
        private static bool TryParseFlatStringMap(string json, string targetKey, out string foundValue)
        {
            foundValue = "";
            var matched = false;
            var pos = 0;
            SkipWs(json, ref pos);
            if (pos >= json.Length || json[pos] != '{') return false;
            pos++;
            SkipWs(json, ref pos);
            if (pos < json.Length && json[pos] == '}')
            {
                pos++;
                SkipWs(json, ref pos);
                return false;
            }

            while (pos < json.Length)
            {
                SkipWs(json, ref pos);
                if (!TryReadJsonString(json, ref pos, out var key)) return false;
                SkipWs(json, ref pos);
                if (pos >= json.Length || json[pos] != ':') return false;
                pos++;
                SkipWs(json, ref pos);
                if (pos < json.Length && json[pos] == '"')
                {
                    if (!TryReadJsonString(json, ref pos, out var val)) return false;
                    if (string.Equals(key, targetKey, StringComparison.Ordinal))
                    {
                        foundValue = val;
                        matched = true;
                    }
                }
                else
                {
                    if (!SkipJsonValue(json, ref pos)) return false;
                }
                SkipWs(json, ref pos);
                if (pos < json.Length && json[pos] == ',')
                {
                    pos++;
                    continue;
                }
                if (pos < json.Length && json[pos] == '}')
                {
                    pos++;
                    SkipWs(json, ref pos);
                    if (pos != json.Length)
                    {
                        foundValue = "";
                        return false;
                    }
                    if (!matched) foundValue = "";
                    return matched;
                }
                foundValue = "";
                return false;
            }
            foundValue = "";
            return false;
        }

        private static void SkipWs(string s, ref int pos)
        {
            while (pos < s.Length && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\r' || s[pos] == '\n'))
                pos++;
        }

        private static bool TryReadJsonString(string s, ref int pos, out string result)
        {
            result = "";
            if (pos >= s.Length || s[pos] != '"') return false;
            pos++;
            var sb = new StringBuilder();
            while (pos < s.Length)
            {
                var c = s[pos++];
                if (c == '"')
                {
                    result = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (pos >= s.Length) return false;
                    var next = s[pos++];
                    switch (next)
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
                            if (pos + 4 > s.Length) return false;
                            if (!int.TryParse(s.Substring(pos, 4), System.Globalization.NumberStyles.HexNumber, null, out var code))
                                return false;
                            sb.Append((char)code);
                            pos += 4;
                            break;
                        default: return false;
                    }
                }
                else if (c < 0x20)
                {
                    return false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            return false;
        }

        private static bool SkipJsonValue(string s, ref int pos)
        {
            SkipWs(s, ref pos);
            if (pos >= s.Length) return false;
            var c = s[pos];
            if (c == '"') return TryReadJsonString(s, ref pos, out _);
            if (c == '{' || c == '[')
            {
                var open = c;
                var close = c == '{' ? '}' : ']';
                var depth = 0;
                while (pos < s.Length)
                {
                    var ch = s[pos];
                    if (ch == '"')
                    {
                        if (!TryReadJsonString(s, ref pos, out _)) return false;
                        continue;
                    }
                    if (ch == open) depth++;
                    else if (ch == close)
                    {
                        depth--;
                        pos++;
                        if (depth == 0) return true;
                        continue;
                    }
                    pos++;
                }
                return false;
            }
            while (pos < s.Length && s[pos] != ',' && s[pos] != '}' && s[pos] != ']' && !char.IsWhiteSpace(s[pos]))
                pos++;
            return true;
        }
    }

    public sealed class PieDecideError
    {
        public string DeciderId = "";
        public string RequestId = "";
        public int Generation;
        public string ErrorMessage = "";
        public bool Retryable;
    }

    public sealed class PieDeciderStateSnapshot
    {
        public string DeciderId = "";
        public bool Configured;
        public string Protocol = "";
        public string Model = "";
        public int InFlightCount;
        public int Generation;
        public string LastError = "";
    }

    internal interface IPieDeciderHost
    {
        bool IsInitialized { get; }
        int OwnerThreadId { get; }
        string InvokeRuntimeDeciders(string method, string argsJson);
        void RegisterRuntimeDecider(PieDecider decider);
        void UnregisterRuntimeDecider(string deciderId, PieDecider decider);
        void EnqueueMainThread(Action action);
    }

    /// <summary>
    /// Independent, reusable low-latency runtime decision facade hosted inside the
    /// shared PieBridge V8 runtime (symmetric with PieAgent).
    /// Supports System One (Jev single/multi-question), openai-compat, and openai-responses
    /// with zero-plaintext-key ~/.pie/models.json resolution, connection warm-up,
    /// generation-guarded superseding, and main-thread event dispatch.
    /// </summary>
    public sealed class PieDecider : IDisposable
    {
        private readonly IPieDeciderHost _host;
        private readonly PieBridge _leasedSharedBridge;
        private readonly int _ownerThreadId;
        private readonly object _activeLock = new object();
        private readonly Dictionary<string, int> _activeRequests =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private int _disposalStarted;
        private int _leaseReleased;
        private bool _disposed;

        public string DeciderId { get; private set; } = "";
        public bool IsDisposed => _disposed;
        public bool Configured { get; private set; }
        public string Protocol { get; private set; } = "";
        public string Model { get; private set; } = "";
        public string LastError { get; private set; } = "";
        public int Generation { get; private set; }

        public event Action<PieDecideResult> OnResult;
        public event Action<PieDecideError> OnError;

        private PieDecider(IPieDeciderHost host, PieBridge leasedSharedBridge = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _leasedSharedBridge = leasedSharedBridge;
            _ownerThreadId = host.OwnerThreadId >= 0 ? host.OwnerThreadId : Thread.CurrentThread.ManagedThreadId;
        }

        private void AssertOwnerThread(string operation)
        {
            if (Thread.CurrentThread.ManagedThreadId != _ownerThreadId)
                throw new InvalidOperationException($"PieDecider.{operation} must be called on the Unity owner thread.");
        }

        /// <summary>
        /// Create an independent runtime decider on the given bridge (or acquire a
        /// lease on the shared PieBridge when bridge is null). Must be called on the Unity owner thread.
        /// </summary>
        public static PieDecider Create(PieDeciderOptions options = null, PieBridge bridge = null)
        {
            var probeBridge = bridge ?? PieBridge.Instance;
            if (probeBridge != null && probeBridge.OwnerThreadId >= 0
                && Thread.CurrentThread.ManagedThreadId != probeBridge.OwnerThreadId)
            {
                throw new InvalidOperationException("PieDecider.Create must be called on the Unity owner thread.");
            }
            PieBridge leasedShared = null;
            PieBridge resolvedBridge = bridge;
            if (resolvedBridge == null)
            {
                leasedShared = PieBridge.AcquireShared();
                resolvedBridge = leasedShared;
            }
            if (resolvedBridge == null || !resolvedBridge.IsInitialized)
            {
                if (leasedShared != null) PieBridge.ReleaseShared(leasedShared);
                throw new InvalidOperationException("PieBridge is not initialized and failed to start.");
            }
            try
            {
                return CreateWithHost(options, resolvedBridge, leasedShared);
            }
            catch
            {
                if (leasedShared != null) PieBridge.ReleaseShared(leasedShared);
                throw;
            }
        }

        internal static PieDecider CreateWithHost(PieDeciderOptions options, IPieDeciderHost host, PieBridge leasedSharedBridge = null)
        {
            if (host == null || !host.IsInitialized)
                throw new InvalidOperationException("PieDecider host is not initialized.");
            if (host.OwnerThreadId >= 0 && Thread.CurrentThread.ManagedThreadId != host.OwnerThreadId)
                throw new InvalidOperationException("PieDecider.Create must be called on the Unity owner thread.");

            var opts = options ?? new PieDeciderOptions();
            var decider = new PieDecider(host, leasedSharedBridge);
            var payloadJson = BuildCreateJson(opts);
            var responseJson = host.InvokeRuntimeDeciders("create", payloadJson);
            var response = ParseResponse<CreateResponsePayload>(responseJson);
            if (response == null || !response.ok)
            {
                var err = response != null && !string.IsNullOrEmpty(response.error)
                    ? response.error
                    : "Failed to create runtime decider.";
                throw new InvalidOperationException(err);
            }

            decider.DeciderId = response.deciderId ?? "";
            decider.Configured = response.configured;
            decider.Protocol = response.protocol ?? "";
            decider.Model = response.model ?? "";
            host.RegisterRuntimeDecider(decider);
            return decider;
        }

        /// <summary>Pre-warm the upstream connection (e.g. System One /v1/models ping). Must be called on the owner thread.</summary>
        public bool WarmUp()
        {
            AssertOwnerThread(nameof(WarmUp));
            if (_disposed || !_host.IsInitialized) return false;
            var res = InvokeSimple("warm_up", "{\"deciderId\":" + Quote(DeciderId) + "}");
            return res != null && res.ok;
        }

        /// <summary>Submit an async decision request on the owner thread. Returns requestId, or empty string on failure.</summary>
        public string Decide(PieDecideRequest request)
        {
            AssertOwnerThread(nameof(Decide));
            if (request == null)
            {
                LastError = "PieDecideRequest is required.";
                return "";
            }
            return DecideRawJson(BuildDecideJson(request), request.InterruptPrevious);
        }

        /// <summary>Submit an async decision using a pre-formatted JSON object body (owned deciderId is enforced trailing).</summary>
        public string DecideRawJson(string requestObjectJson)
        {
            return DecideRawJson(requestObjectJson, DetectInterruptPrevious(requestObjectJson));
        }

        private string DecideRawJson(string requestObjectJson, bool interruptPrevious)
        {
            AssertOwnerThread(nameof(DecideRawJson));
            if (_disposed || !_host.IsInitialized)
            {
                LastError = "PieDecider is disposed or bridge is not initialized.";
                return "";
            }
            var body = string.IsNullOrWhiteSpace(requestObjectJson) ? "{}" : requestObjectJson.Trim();
            if (!body.StartsWith("{", StringComparison.Ordinal) || !body.EndsWith("}", StringComparison.Ordinal))
            {
                LastError = "DecideRawJson expects a JSON object string.";
                return "";
            }
            var inner = body.Substring(1, body.Length - 2).Trim();
            // Place owned deciderId LAST so caller JSON cannot override facade ownership via duplicate key.
            var payload = string.IsNullOrEmpty(inner)
                ? "{\"deciderId\":" + Quote(DeciderId) + "}"
                : "{" + inner + ",\"deciderId\":" + Quote(DeciderId) + "}";

            try
            {
                var raw = _host.InvokeRuntimeDeciders("decide", payload);
                var resp = ParseResponse<DecideResponsePayload>(raw);
                if (resp == null || !resp.ok)
                {
                    LastError = resp != null && !string.IsNullOrEmpty(resp.error)
                        ? resp.error
                        : "Runtime decider request failed.";
                    return "";
                }
                LastError = "";
                Generation = resp.generation;
                var reqId = resp.requestId ?? "";
                lock (_activeLock)
                {
                    if (interruptPrevious)
                        _activeRequests.Clear();
                    if (!string.IsNullOrEmpty(reqId))
                        _activeRequests[reqId] = resp.generation;
                }
                return reqId;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return "";
            }
        }

        private static bool DetectInterruptPrevious(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return true;
            try
            {
                var probe = JsonUtility.FromJson<InterruptProbePayload>(json);
                return probe == null || probe.interruptPrevious;
            }
            catch
            {
                return true;
            }
        }

        public bool Cancel(string requestId = null)
        {
            AssertOwnerThread(nameof(Cancel));
            if (_disposed || !_host.IsInitialized) return false;
            // Invalidate queued C# deliveries immediately so an already-queued callback cannot fire after Cancel.
            lock (_activeLock)
            {
                if (string.IsNullOrEmpty(requestId))
                    _activeRequests.Clear();
                else
                    _activeRequests.Remove(requestId);
            }
            var sb = new StringBuilder(96);
            sb.Append("{\"deciderId\":").Append(Quote(DeciderId));
            if (!string.IsNullOrEmpty(requestId))
                sb.Append(",\"requestId\":").Append(Quote(requestId));
            sb.Append('}');
            var res = InvokeSimple("cancel", sb.ToString());
            return res != null && res.ok;
        }

        public PieDeciderStateSnapshot GetState()
        {
            AssertOwnerThread(nameof(GetState));
            var fallback = new PieDeciderStateSnapshot
            {
                DeciderId = DeciderId,
                Configured = Configured,
                Protocol = Protocol,
                Model = Model,
                Generation = Generation,
                LastError = LastError,
            };
            if (_disposed || !_host.IsInitialized) return fallback;
            try
            {
                var raw = _host.InvokeRuntimeDeciders("get_state", "{\"deciderId\":" + Quote(DeciderId) + "}");
                var resp = ParseResponse<StateResponsePayload>(raw);
                if (resp == null || !resp.ok) return fallback;
                return new PieDeciderStateSnapshot
                {
                    DeciderId = resp.deciderId ?? DeciderId,
                    Configured = resp.configured,
                    Protocol = resp.protocol ?? Protocol,
                    Model = resp.model ?? Model,
                    InFlightCount = resp.inFlightCount,
                    Generation = resp.generation,
                    LastError = resp.lastError ?? "",
                };
            }
            catch (Exception ex)
            {
                fallback.LastError = ex.Message;
                return fallback;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposalStarted, 1) != 0) return;
            _disposed = true;
            lock (_activeLock) { _activeRequests.Clear(); }
            if (Thread.CurrentThread.ManagedThreadId != _ownerThreadId)
            {
                _host.EnqueueMainThread(FinishDisposeOnOwnerThread);
                return;
            }
            FinishDisposeOnOwnerThread();
        }

        private void FinishDisposeOnOwnerThread()
        {
            try
            {
                _host.UnregisterRuntimeDecider(DeciderId, this);
                if (_host.IsInitialized && !string.IsNullOrEmpty(DeciderId))
                    _host.InvokeRuntimeDeciders("dispose", "{\"deciderId\":" + Quote(DeciderId) + "}");
            }
            catch
            {
                // Best-effort cleanup during teardown.
            }
            finally
            {
                ReleaseLeasedSharedBridgeOnce();
            }
        }

        internal void NotifyBridgeDisposed()
        {
            Interlocked.Exchange(ref _disposalStarted, 1);
            _disposed = true;
            lock (_activeLock) { _activeRequests.Clear(); }
            ReleaseLeasedSharedBridgeOnce();
        }

        private void ReleaseLeasedSharedBridgeOnce()
        {
            if (_leasedSharedBridge == null) return;
            if (Interlocked.Exchange(ref _leaseReleased, 1) != 0) return;
            try { PieBridge.ReleaseShared(_leasedSharedBridge); }
            catch { /* ignore */ }
        }

        internal void HandleEvent(RuntimeDeciderEventPayload ev)
        {
            if (_disposed || ev == null) return;
            _host.EnqueueMainThread(() =>
            {
                if (_disposed) return;
                // Re-validate against facade-side cancellation/supersession at final delivery time.
                var reqId = ev.requestId ?? "";
                if (!string.IsNullOrEmpty(reqId))
                {
                    lock (_activeLock)
                    {
                        if (!_activeRequests.TryGetValue(reqId, out var expectedGen) || expectedGen != ev.generation)
                            return;
                        _activeRequests.Remove(reqId);
                    }
                }
                if (string.Equals(ev.type, "result", StringComparison.Ordinal))
                {
                    LastError = "";
                    Generation = Math.Max(Generation, ev.generation);
                    OnResult?.Invoke(new PieDecideResult
                    {
                        DeciderId = ev.deciderId ?? DeciderId,
                        RequestId = reqId,
                        Generation = ev.generation,
                        Choice = ev.choice ?? "",
                        AnswersJson = ev.answersJson ?? "",
                        Input = ev.input ?? "",
                        Reason = ev.reason ?? "",
                        Model = ev.model ?? Model,
                        Source = ev.source ?? "remote",
                        Cached = ev.cached,
                        LatencyMs = ev.latencyMs,
                        InputTokens = ev.inputTokens,
                        OutputTokens = ev.outputTokens,
                        CacheReadTokens = ev.cacheReadTokens,
                    });
                }
                else if (string.Equals(ev.type, "error", StringComparison.Ordinal))
                {
                    LastError = ev.error ?? "Runtime decider failed.";
                    Generation = Math.Max(Generation, ev.generation);
                    OnError?.Invoke(new PieDecideError
                    {
                        DeciderId = ev.deciderId ?? DeciderId,
                        RequestId = reqId,
                        Generation = ev.generation,
                        ErrorMessage = LastError,
                        Retryable = ev.retryable,
                    });
                }
            });
        }

        private SimpleResponsePayload InvokeSimple(string method, string argsJson)
        {
            try
            {
                var raw = _host.InvokeRuntimeDeciders(method, argsJson);
                var resp = ParseResponse<SimpleResponsePayload>(raw);
                if (resp != null && !resp.ok && !string.IsNullOrEmpty(resp.error))
                    LastError = resp.error;
                return resp;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
        }

        private static string BuildCreateJson(PieDeciderOptions opts)
        {
            var sb = new StringBuilder(256);
            sb.Append('{');
            var first = true;
            void AppendKey(string key)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(key).Append("\":");
            }

            if (!string.IsNullOrEmpty(opts.DeciderId)) { AppendKey("deciderId"); sb.Append(Quote(opts.DeciderId)); }
            AppendKey("useDefault"); sb.Append(opts.UseDefault ? "true" : "false");
            if (!string.IsNullOrEmpty(opts.Protocol)) { AppendKey("protocol"); sb.Append(Quote(opts.Protocol)); }
            if (!string.IsNullOrEmpty(opts.Provider)) { AppendKey("provider"); sb.Append(Quote(opts.Provider)); }
            if (!string.IsNullOrEmpty(opts.ModelId)) { AppendKey("modelId"); sb.Append(Quote(opts.ModelId)); }
            if (!string.IsNullOrEmpty(opts.BaseUrl)) { AppendKey("baseUrl"); sb.Append(Quote(opts.BaseUrl)); }
            if (!string.IsNullOrEmpty(opts.Model)) { AppendKey("model"); sb.Append(Quote(opts.Model)); }
            if (!string.IsNullOrEmpty(opts.ApiKey)) { AppendKey("apiKey"); sb.Append(Quote(opts.ApiKey)); }
            if (!string.IsNullOrEmpty(opts.ApiKeyEnv)) { AppendKey("apiKeyEnv"); sb.Append(Quote(opts.ApiKeyEnv)); }
            if (opts.TimeoutMs > 0) { AppendKey("timeoutMs"); sb.Append(opts.TimeoutMs); }
            if (opts.CacheTtlMs >= 0) { AppendKey("cacheTtlMs"); sb.Append(opts.CacheTtlMs); }
            if (opts.CacheMaxEntries > 0) { AppendKey("cacheMaxEntries"); sb.Append(opts.CacheMaxEntries); }
            if (opts.WarmEveryMs >= 0) { AppendKey("warmEveryMs"); sb.Append(opts.WarmEveryMs); }
            sb.Append('}');
            return sb.ToString();
        }

        private static string BuildDecideJson(PieDecideRequest req)
        {
            var sb = new StringBuilder(512);
            sb.Append('{');
            sb.Append("\"interruptPrevious\":").Append(req.InterruptPrevious ? "true" : "false");
            if (!string.IsNullOrEmpty(req.RequestId)) sb.Append(",\"requestId\":").Append(Quote(req.RequestId));
            if (!string.IsNullOrEmpty(req.Goal)) sb.Append(",\"goal\":").Append(Quote(req.Goal));
            if (!string.IsNullOrEmpty(req.Instructions)) sb.Append(",\"instructions\":").Append(Quote(req.Instructions));
            sb.Append(",\"situation\":").Append(string.IsNullOrWhiteSpace(req.SituationJson) ? "{}" : req.SituationJson.Trim());
            if (!string.IsNullOrWhiteSpace(req.OptionsJson))
                sb.Append(",\"options\":").Append(req.OptionsJson.Trim());
            if (!string.IsNullOrWhiteSpace(req.QuestionsJson))
                sb.Append(",\"questions\":").Append(req.QuestionsJson.Trim());
            sb.Append('}');
            return sb.ToString();
        }

        internal static string Quote(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static T ParseResponse<T>(string json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonUtility.FromJson<T>(json); }
            catch { return null; }
        }

        [Serializable]
        private sealed class InterruptProbePayload
        {
            public bool interruptPrevious = true;
        }

        [Serializable]
        private sealed class SimpleResponsePayload
        {
            public bool ok;
            public string error;
        }

        [Serializable]
        private sealed class CreateResponsePayload
        {
            public bool ok;
            public string error;
            public string deciderId;
            public bool configured;
            public string protocol;
            public string model;
        }

        [Serializable]
        private sealed class DecideResponsePayload
        {
            public bool ok;
            public string error;
            public string deciderId;
            public string requestId;
            public int generation;
        }

        [Serializable]
        private sealed class StateResponsePayload
        {
            public bool ok;
            public string error;
            public string deciderId;
            public bool configured;
            public string protocol;
            public string model;
            public int inFlightCount;
            public int generation;
            public string lastError;
        }

        [Serializable]
        internal sealed class RuntimeDeciderEventPayload
        {
            public string type;
            public string bridgeId;
            public string deciderId;
            public string requestId;
            public int generation;
            public string choice;
            public string answersJson;
            public string input;
            public string reason;
            public string model;
            public string source;
            public bool cached;
            public int latencyMs;
            public int inputTokens;
            public int outputTokens;
            public int cacheReadTokens;
            public string error;
            public bool retryable;
        }
    }
}
