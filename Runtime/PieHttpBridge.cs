// Runtime/PieHttpBridge.cs
// C# managed HTTP client with true SSE streaming for PuerTS V8 (no Node.js backend needed).
// JS side polls PollLine() to consume SSE lines one at a time as they arrive.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Pie
{
    /// <summary>
    /// Bridges HTTP SSE streaming from C# to PuerTS V8 JavaScript.
    ///
    /// Flow:
    ///   JS: requestId = PieHttpBridge.StartStreamRequest(url, body, bearerToken, headersJson)
    ///   JS: while (true) { line = PieHttpBridge.PollLine(requestId); if (line === null) break; yield line; }
    ///   JS: PieHttpBridge.CancelRequest(requestId)  // optional early cancel
    /// </summary>
    public static partial class PieHttpBridge
    {
        private static readonly HttpClient _httpClient = CreateHttpClient(allowAutoRedirect: true);

    /// <summary>
    /// Fetch client with automatic redirects DISABLED. Shared fetch callers
    /// (web_fetch) follow redirects manually so every hop is validated before
    /// the request is issued (private-network redirect safety); this client
    /// surfaces the 3xx response — including the Location header — instead of
    /// following it internally. Kept as a separate instance because provider
    /// SSE/upload traffic on <see cref="_httpClient"/> keeps standard
    /// auto-follow behavior.
    /// </summary>
    private static readonly HttpClient _manualRedirectHttpClient = CreateHttpClient(allowAutoRedirect: false);

        private static readonly ConcurrentDictionary<int, RequestState> _requests =
            new ConcurrentDictionary<int, RequestState>();

        private static int _nextRequestId = 1;
        private static int _nextBufferedRequestId = 1;
        private static readonly ConcurrentDictionary<int, BufferedRequestState> _bufferedRequests =
            new ConcurrentDictionary<int, BufferedRequestState>();

        private sealed class BufferedRequestState
        {
            public readonly object Sync = new object();
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public HttpWebRequest NativeRequest;
            public bool Started;
            public bool Cancelled;
            public bool Finished;
        }

        // ─────────────────────────────────────────────────────────────────
        // Buffered fetch bounds
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Hard native backstop for buffered fetch reads (FetchTextAsync and the
        /// UnityWebRequest TLS fallback). The managed text bridge used to call
        /// ReadAsStringAsync() (and the fallback used DownloadHandlerBuffer),
        /// which buffers the whole body in the native heap with no limit; a
        /// runaway response could take down the Unity player. The shared
        /// web_fetch tool applies its own (smaller, configurable) limit on the
        /// JS side; this cap only bounds native buffering. Bodies at or above
        /// the cap are reported (bodyTruncated + bodyBytes/declaredBodyBytes)
        /// so JS must surface an explicit limit error instead of reading the
        /// truncated remainder as complete content.
        /// Validation note: this bound is exercised by host-neutral adapter
        /// tests (products/pie-unity/test/unity-fetch-adapter.test.ts) with a
        /// simulated bridge; it has NOT been validated inside a live Unity
        /// player/editor run in this change.
        /// </summary>
        private const int MaxBufferedFetchBytes = 16 * 1024 * 1024;

        /// <summary>
        /// Hard cap for error bodies read on the provider SSE non-2xx path. The
        /// body only feeds state.Error and a clipped log line, so the cap is
        /// small: bytes past it are read-and-counted, never buffered, and the
        /// kept text is truncated with an explicit marker. Mirrors the bounded
        /// FetchTextAsync read instead of ReadAsStringAsync, which would buffer
        /// an arbitrarily large error body in native memory.
        /// </summary>
        private const int MaxErrorBodyBytes = 1024 * 1024; // 1 MiB

        // ─────────────────────────────────────────────────────────────────
        // SSE line-queue flow control (backpressure + hard caps)
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Backpressure watermarks for the SSE line queue shared between the
        /// background read loop (producer) and the main-thread pump
        /// (consumer; up to 3 lines/frame through PieBridge.PushSSEData).
        /// When the queue passes the high watermark the producer pauses its
        /// network reads by awaiting a resume signal; the pump releases that
        /// signal once its forwarding drains the queue back to the low
        /// watermark. Queue depth is tracked in UTF-16 chars, a close proxy
        /// for bytes: SSE payloads are ASCII-dominated and any single line is
        /// itself capped by MaxSseLineChars, so the char/byte gap can never
        /// unbound the queue between checks.
        /// Closed loop for abandoned responses: a stream nobody reads stops
        /// pulling from the network at the high watermark and goes idle; the
        /// JS-side per-chunk idle timeout then errors its iterator (whose
        /// cleanup cancels the native request), and if no iterator ever ran,
        /// the JS SSEBuffer hard cap fails the stream and cancels the request
        /// directly. Either way the request and its queued lines are released
        /// - nothing grows without bound and no producer waits forever on a
        /// flow gate that will never be released.
        /// </summary>
        private const int LineQueueHighWatermarkLines = 1024;
        private const int LineQueueLowWatermarkLines = 256;
        private const long LineQueueHighWatermarkChars = 4L * 1024 * 1024;
        private const long LineQueueLowWatermarkChars = 1L * 1024 * 1024;

        /// <summary>
        /// Hard backstop for the line queue. With backpressure working the
        /// queue never approaches these numbers; if it still does (a consumer
        /// racing the pump), the request fails with the explicit
        /// sse_line_queue_overflow error and is cancelled instead of
        /// buffering without bound.
        /// </summary>
        private const int LineQueueHardCapLines = 8192;
        private const long LineQueueHardCapChars = 32L * 1024 * 1024;

        /// <summary>
        /// Single-line cap enforced by every SSE line buffer. A longer line
        /// fails the request with the explicit sse_line_too_long error: a
        /// JSON/SSE line past this size is a protocol violation, and
        /// truncating it would deliver a corrupt payload as a complete line.
        /// </summary>
        private const int MaxSseLineChars = 2 * 1024 * 1024; // managed char paths
        private const int MaxSseLineBytes = 2 * 1024 * 1024; // native byte-line path

        // ─────────────────────────────────────────────────────────────────────
        // Public API (called from JS via PuerTS)
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Start a provider SSE request. JS receives lines through
        /// _pieSSEPush/_pieSSEStatus and receives the final stream outcome through
        /// _pieSSETerminal; ordinary text fetches must use FetchTextAsync.
        /// headersJson is optional JSON object of additional headers, e.g. {"Content-Type":"application/json"}.
        /// </summary>
        public static int StartStreamRequest(string method, string url, string body, string bearerToken, string headersJson = null)
        {
            int id = Interlocked.Increment(ref _nextRequestId);
            var state = new RequestState(id);
            _requests[id] = state;
            PieDiagnostics.Info($"[PieHttpBridge] Start managed request [{id}] {(method ?? "POST")} {SanitizeUrlForLog(url)}");

            state.WorkerTask = Task.Run(() => RunRequestAsync(state, method, url, body, bearerToken, headersJson));

            return id;
        }

        /// <summary>
        /// Create an UploadHandlerRaw from a UTF-8 string payload.
        /// Kept as a narrow bridge so PuerTS does not need to resolve
        /// UnityWebRequest constructor overloads for byte[] on its own.
        /// </summary>
        public static UploadHandlerRaw CreateUtf8UploadHandler(string body)
        {
            var payload = Encoding.UTF8.GetBytes(body ?? string.Empty);
            return new UploadHandlerRaw(payload);
        }

        /// <summary>
        /// Create an UploadHandlerRaw from a base64-encoded binary payload.
        /// Used by UnityHttpClient when callers pass binary request bodyBytes
        /// (e.g., audio/image uploads) through the UnityWebRequest fallback.
        /// </summary>
        public static UploadHandlerRaw CreateBase64UploadHandler(string base64Payload)
        {
            var payload = string.IsNullOrEmpty(base64Payload)
                ? Array.Empty<byte>()
                : Convert.FromBase64String(base64Payload);
            return new UploadHandlerRaw(payload);
        }

        /// <summary>
        /// Upload a file with multipart/form-data. This is the only upload path
        /// used by JS file adapters; it is intentionally separate from text fetch
        /// and provider SSE streaming.
        /// </summary>
        public static Task<string> UploadFileMultipartAsync(
            string url,
            string filePath,
            string bearerToken,
            string purpose,
            string mimeType,
            string sourceName,
            string headersJson = null)
        {
            return Task.Run(async () =>
            {
                if (string.IsNullOrWhiteSpace(url))
                    throw new ArgumentException("Upload URL is required.", nameof(url));
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                    throw new FileNotFoundException("Upload file not found.", filePath);

                var parsedHeaders = ParseHeaders(headersJson);
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrEmpty(bearerToken))
                {
                    var token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? bearerToken.Substring(7)
                        : bearerToken;
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                foreach (var kv in parsedHeaders)
                {
                    if (string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                        continue;
                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }

                using var form = new MultipartFormDataContent();
                var bytes = File.ReadAllBytes(filePath);
                var fileContent = new ByteArrayContent(bytes);
                if (!string.IsNullOrWhiteSpace(mimeType))
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
                form.Add(fileContent, "file", string.IsNullOrWhiteSpace(sourceName) ? Path.GetFileName(filePath) : sourceName);
                form.Add(new StringContent(string.IsNullOrWhiteSpace(purpose) ? "file-extract" : purpose), "purpose");
                request.Content = form;

                // Headers-only completion (mirrors the buffered-fetch path):
                // HttpClient must NOT buffer a runaway error body whole before
                // the bounded reader below. A linked CTS owns the deadline
                // across SendAsync and every body read and is disposed on all
                // terminal paths.
                using var timeoutCts = new CancellationTokenSource();
                if (_httpClient.Timeout != Timeout.InfiniteTimeSpan)
                    timeoutCts.CancelAfter(_httpClient.Timeout);

                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    // Bounded like the SSE non-2xx path: a runaway error body
                    // must never be buffered whole just to build an exception
                    // message (ReadAsStringAsync would do exactly that).
                    var errorBody = await ReadErrorBodyBoundedAsync(response.Content, timeoutCts.Token);
                    throw new Exception($"HTTP {(int)response.StatusCode}: {errorBody}");
                }
                var body = await ReadBodyTextAsync(response.Content, timeoutCts.Token);
                return body;
            });
        }

        /// <summary>
        /// Cancellation-aware success-body read. ReadAsStringAsync's
        /// (CancellationToken) overload does not exist on Unity's .NET profile
        /// (CS1501, which fails the whole Pie.Runtime assembly in-editor), and
        /// the parameterless overload ignores the deadline CTS — read the
        /// stream manually with the token, bounded by MaxBufferedFetchBytes.
        /// </summary>
        private static async Task<string> ReadBodyTextAsync(HttpContent content, CancellationToken cancellationToken)
        {
            if (content == null) return string.Empty;
            var charset = content.Headers?.ContentType?.CharSet;
            using var stream = await content.ReadAsStreamAsync();
            using var buffered = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
                if (read <= 0) break;
                buffered.Write(buffer, 0, read);
                if (buffered.Length > MaxBufferedFetchBytes)
                    throw new Exception($"Response body exceeded {MaxBufferedFetchBytes} bytes");
            }
            return DecodeBodyText(buffered, charset);
        }

        /// <summary>
        /// Perform a plain buffered HTTP fetch for shared tools such as web_fetch.
        /// Returns a JSON payload built by BuildFetchTextResponseJson so JS can
        /// consume it through puer.$promise without polling UnityWebRequest.
        /// </summary>
        public static Task<string> FetchTextAsync(
            string method,
            string url,
            string body,
            string bearerToken,
            string headersJson = null,
            bool manualRedirect = false)
        {
            return Task.Run(() => FetchTextCoreAsync(method, url, body, bearerToken, headersJson, manualRedirect, 0, CancellationToken.None));
        }

        /// <summary>Create an individually cancellable buffered request. This is
        /// intentionally separate from the SSE request dictionary/pump.</summary>
        public static int CreateBufferedRequest()
        {
            var id = Interlocked.Increment(ref _nextBufferedRequestId);
            var state = new BufferedRequestState();
            if (!_bufferedRequests.TryAdd(id, state))
            {
                state.Cts.Dispose();
                throw new InvalidOperationException("Could not allocate buffered request id.");
            }
            return id;
        }

        public static void CancelBufferedRequest(int requestId)
        {
            if (!_bufferedRequests.TryGetValue(requestId, out var state)) return;
            var dispose = false;
            lock (state.Sync)
            {
                if (state.Finished) return;
                state.Cancelled = true;
                _bufferedRequests.TryRemove(requestId, out _);
                // Once started, only the worker disposes the CTS. Cancellation
                // may race Token capture/linked-source creation or body reads.
                if (!state.Started) dispose = true;
            }
            // Never invoke cancellation callbacks while holding Sync: a worker
            // completing inline may need the same lock before it can finish.
            try { state.Cts.Cancel(); } catch { }
            try { state.NativeRequest?.Abort(); } catch { }
            if (dispose) state.Cts.Dispose();
        }

        public static Task<string> FetchTextRequestAsync(
            int requestId,
            string method,
            string url,
            string body,
            string bearerToken,
            string headersJson,
            bool manualRedirect,
            int timeoutMs)
        {
            if (!_bufferedRequests.TryGetValue(requestId, out var state))
                throw new OperationCanceledException("Buffered request was cancelled before it started.");
            CancellationToken requestToken;
            lock (state.Sync)
            {
                if (state.Cancelled || state.Finished)
                    throw new OperationCanceledException("Buffered request was cancelled before it started.");
                if (state.Started)
                    throw new InvalidOperationException("A buffered request handle can only be started once.");
                state.Started = true;
                requestToken = state.Cts.Token;
            }
            return Task.Run(async () =>
            {
                try
                {
                    return await FetchTextWebRequestAsync(state, method, url, body, bearerToken, headersJson, manualRedirect, timeoutMs);
                }
                finally
                {
                    lock (state.Sync) { state.Finished = true; }
                    _bufferedRequests.TryRemove(requestId, out _);
                    state.NativeRequest = null;
                    state.Cts.Dispose();
                }
            });
        }

        private static async Task<HttpWebResponse> GetBufferedWebResponseAsync(HttpWebRequest request)
        {
            try { return (HttpWebResponse)await request.GetResponseAsync(); }
            catch (WebException ex)
            {
                if (ex.Response is HttpWebResponse response) return response;
                throw;
            }
        }

        /// <summary>Buffered fetch over HttpWebRequest. Unlike the shared
        /// HttpClient path, each owned request has native Abort() and independent
        /// header/body timeouts, which is reliable on the Unity IL2CPP player.</summary>
        private static async Task<string> FetchTextWebRequestAsync(
            BufferedRequestState state,
            string method,
            string url,
            string body,
            string bearerToken,
            string headersJson,
            bool manualRedirect,
            int timeoutMs)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("Fetch URL is required.", nameof(url));
            var startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
            var normalizedMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.ToUpperInvariant();
            var parsedHeaders = ParseHeaders(headersJson);
            var wantKeepAlive = false;
            foreach (var kv in parsedHeaders)
            {
                if (string.Equals(kv.Key, "Connection", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(kv.Value?.Trim(), "keep-alive", StringComparison.OrdinalIgnoreCase))
                {
                    wantKeepAlive = true;
                    break;
                }
            }
            var request = (HttpWebRequest)WebRequest.Create(url);
            state.NativeRequest = request;
            request.Method = normalizedMethod;
            request.ProtocolVersion = wantKeepAlive ? HttpVersion.Version11 : HttpVersion.Version10;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.AllowAutoRedirect = manualRedirect;
            var effectiveTimeout = timeoutMs > 0 ? timeoutMs : 600000;
            request.Timeout = effectiveTimeout;
            request.ReadWriteTimeout = effectiveTimeout;
            request.KeepAlive = wantKeepAlive;
            request.Proxy = null;
            request.ServicePoint.Expect100Continue = false;
            if (wantKeepAlive && request.ServicePoint.ConnectionLimit < 8)
                request.ServicePoint.ConnectionLimit = 8;

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(state.Cts.Token);
            deadlineCts.CancelAfter(effectiveTimeout);
            using var abortReg = deadlineCts.Token.Register(() =>
            {
                try { request.Abort(); } catch { }
            });
            if (deadlineCts.IsCancellationRequested)
            {
                try { request.Abort(); } catch { }
                deadlineCts.Token.ThrowIfCancellationRequested();
            }

            if (!string.IsNullOrEmpty(bearerToken))
            {
                var token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? bearerToken.Substring(7) : bearerToken;
                request.Headers[HttpRequestHeader.Authorization] = $"Bearer {token}";
            }
            foreach (var kv in parsedHeaders)
            {
                if (string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Key, "Connection", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)) { request.ContentType = kv.Value; continue; }
                if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase)) { request.Accept = kv.Value; continue; }
                request.Headers[kv.Key] = kv.Value;
            }
            if (string.IsNullOrEmpty(request.Accept)) request.Accept = "application/json";
            if (!string.IsNullOrEmpty(body) && normalizedMethod != "GET" && normalizedMethod != "HEAD")
            {
                if (string.IsNullOrEmpty(request.ContentType)) request.ContentType = "application/json";
                var payload = Encoding.UTF8.GetBytes(body);
                request.ContentLength = payload.Length;
                using var requestStream = await request.GetRequestStreamAsync();
                await requestStream.WriteAsync(payload, 0, payload.Length, deadlineCts.Token);
            }

            using var response = await GetBufferedWebResponseAsync(request);
            deadlineCts.Token.ThrowIfCancellationRequested();
            Dictionary<string, string> responseHeaders = null;
            if (manualRedirect)
            {
                responseHeaders = new Dictionary<string, string>();
                foreach (string key in response.Headers.AllKeys)
                    responseHeaders[key.ToLowerInvariant()] = response.Headers[key];
            }

            string responseText;
            long observedBytes;
            long declaredBodyBytes;
            bool bodyTruncated;
            var contentTypeHeader = response.ContentType;
            if (response.ContentLength == 0)
            {
                responseText = string.Empty;
                observedBytes = 0;
                declaredBodyBytes = 0;
                bodyTruncated = false;
            }
            else
            {
                declaredBodyBytes = response.ContentLength;
                using var stream = response.GetResponseStream();
                using var buffered = new MemoryStream();
                var buffer = new byte[64 * 1024];
                long totalRead = 0;
                while (totalRead <= MaxBufferedFetchBytes)
                {
                    var read = await stream.ReadAsync(buffer, 0, buffer.Length, deadlineCts.Token);
                    if (read <= 0) break;
                    var remaining = MaxBufferedFetchBytes + 1 - totalRead;
                    var keep = (int)Math.Min(read, remaining);
                    if (keep > 0) buffered.Write(buffer, 0, keep);
                    totalRead += read;
                    if (totalRead > MaxBufferedFetchBytes) break;
                }
                bodyTruncated = totalRead > MaxBufferedFetchBytes;
                observedBytes = totalRead;
                responseText = DecodeBodyText(buffered, contentTypeHeader);
            }
            var finalUrl = response.ResponseUri?.ToString() ?? url;
            var elapsedMs = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            try
            {
                PieDiagnostics.Info(
                    $"[PieHttpBridge] Complete buffered request {normalizedMethod} {SanitizeUrlForLog(url)} status={(int)response.StatusCode} durationMs={elapsedMs} bytes={observedBytes} truncated={bodyTruncated}");
            }
            catch { }
            return BuildFetchTextResponseJson(
                (int)response.StatusCode,
                response.StatusDescription ?? string.Empty,
                response.StatusCode >= HttpStatusCode.OK && response.StatusCode < HttpStatusCode.MultipleChoices,
                finalUrl,
                contentTypeHeader ?? string.Empty,
                responseText,
                observedBytes,
                declaredBodyBytes,
                bodyTruncated,
                responseHeaders);
        }

        private static async Task<string> FetchTextCoreAsync(
            string method,
            string url,
            string body,
            string bearerToken,
            string headersJson,
            bool manualRedirect,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
                if (string.IsNullOrWhiteSpace(url))
                    throw new ArgumentException("Fetch URL is required.", nameof(url));

                var startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
                var normalizedMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.ToUpperInvariant();
                var parsedHeaders = ParseHeaders(headersJson);
                using var request = new HttpRequestMessage(new HttpMethod(normalizedMethod), url);

                if (!string.IsNullOrEmpty(bearerToken))
                {
                    var token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? bearerToken.Substring(7)
                        : bearerToken;
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                var hasAccept = false;
                foreach (var kv in parsedHeaders)
                {
                    if (string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase))
                        hasAccept = true;

                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }

                if (!hasAccept)
                    request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,text/plain;q=0.8,*/*;q=0.5");

                if (!string.IsNullOrEmpty(body)
                    && !string.Equals(normalizedMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(normalizedMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    var contentType = parsedHeaders.TryGetValue("Content-Type", out var explicitContentType)
                        ? explicitContentType
                        : "application/json";
                    request.Content = new StringContent(body, Encoding.UTF8, contentType);
                }

                // Headers-only completion: HttpClient must NOT buffer the whole
                // body before the bounded loop below. With ResponseHeadersRead,
                // HttpClient.Timeout no longer covers the body phase, so a linked
                // CTS owns the deadline across SendAsync and every body read.
                // The CTS is disposed (timer released) on every terminal path:
                // completion, truncation, fault, and cancellation.
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var client = manualRedirect ? _manualRedirectHttpClient : _httpClient;
                if (timeoutMs > 0)
                    timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
                else if (client.Timeout != Timeout.InfiniteTimeSpan)
                    timeoutCts.CancelAfter(client.Timeout);

                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token);

                // Manual-redirect callers need the response headers (Location
                // above all) to validate and follow hops themselves; collect
                // the non-content headers and hand them to JS verbatim.
                Dictionary<string, string> responseHeaders = null;
                if (manualRedirect)
                {
                    responseHeaders = new Dictionary<string, string>();
                    foreach (var header in response.Headers)
                    {
                        if (header.Value == null) continue;
                        responseHeaders[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
                    }
                }

                string responseText;
                long observedBytes;
                long declaredBodyBytes;
                bool bodyTruncated;
                var contentTypeHeader = response.Content?.Headers?.ContentType;
                if (response.Content == null)
                {
                    responseText = string.Empty;
                    observedBytes = 0;
                    declaredBodyBytes = -1;
                    bodyTruncated = false;
                }
                else
                {
                    // Bounded read: keep at most MaxBufferedFetchBytes bytes (plus
                    // one detecting byte) so truncation is observable while native
                    // buffering stays capped. observedBytes is the byte count the
                    // native read actually received (the minimum body size);
                    // declaredBodyBytes carries the server-declared Content-Length
                    // when present. For a truncated body without Content-Length the
                    // true complete size is unknown.
                    declaredBodyBytes = response.Content.Headers?.ContentLength ?? -1;
                    using var stream = await response.Content.ReadAsStreamAsync();
                    using var buffered = new MemoryStream();
                    var buffer = new byte[64 * 1024];
                    long totalRead = 0;
                    while (totalRead <= MaxBufferedFetchBytes)
                    {
                        var read = await stream.ReadAsync(buffer, 0, buffer.Length, timeoutCts.Token);
                        if (read <= 0) break;
                        var remaining = MaxBufferedFetchBytes + 1 - totalRead;
                        var keep = (int)Math.Min(read, remaining);
                        if (keep > 0) buffered.Write(buffer, 0, keep);
                        totalRead += read;
                        if (totalRead > MaxBufferedFetchBytes) break;
                    }

                    bodyTruncated = totalRead > MaxBufferedFetchBytes;
                    observedBytes = totalRead;
                    responseText = DecodeBodyText(buffered, contentTypeHeader?.CharSet);
                }

                var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
                var elapsedMs = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                try
                {
                    PieDiagnostics.Info(
                        $"[PieHttpBridge] Complete buffered request {normalizedMethod} {SanitizeUrlForLog(url)} status={(int)response.StatusCode} durationMs={elapsedMs} bytes={observedBytes} truncated={bodyTruncated}");
                }
                catch { }

                return BuildFetchTextResponseJson(
                    (int)response.StatusCode,
                    response.ReasonPhrase ?? string.Empty,
                    response.IsSuccessStatusCode,
                    finalUrl,
                    contentTypeHeader?.ToString() ?? string.Empty,
                    responseText,
                    observedBytes,
                    declaredBodyBytes,
                    bodyTruncated,
                    responseHeaders);
        }

        /// <summary>Create a capped receiver for the UnityWebRequest buffered fallback (see BoundedDownloadHandler).</summary>
        public static BoundedDownloadHandler CreateBoundedDownloadHandler()
        {
            return new BoundedDownloadHandler(MaxBufferedFetchBytes);
        }

        /// <summary>
        /// DownloadHandlerScript receiver for the UnityWebRequest TLS fallback of
        /// ordinary buffered fetches: response data is accumulated on the managed
        /// side under a hard cap, so an unbounded body can never balloon the
        /// native heap the way DownloadHandlerBuffer does. Bytes past the cap are
        /// counted and discarded, and IsTruncated() reports the stop so callers
        /// surface an explicit limit error instead of reading a partial body as a
        /// complete page. ReceiveData runs on the Unity main thread; the request
        /// itself must be created and polled there (PuerTS JS already is).
        /// </summary>
        public sealed class BoundedDownloadHandler : DownloadHandlerScript
        {
            private readonly int _maxBytes;
            private readonly MemoryStream _buffer = new MemoryStream();
            private long _received;
            private bool _truncated;

            public BoundedDownloadHandler(int maxBytes)
            {
                _maxBytes = maxBytes;
            }

            // Unity main-thread callback. Contract (DownloadHandlerScript):
            // return true to keep downloading, false to abort the transfer.
            // Do not call base: the native-side buffer is exactly what we are
            // avoiding.
            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || dataLength <= 0)
                    return true;

                _received += dataLength;
                var remaining = _maxBytes - (long)_buffer.Length;
                if (remaining <= 0)
                {
                    // Past the cap: abort the transfer so runaway or infinite
                    // bodies are bounded at the network level, not only in
                    // native memory.
                    _truncated = true;
                    return false;
                }

                if (dataLength > remaining)
                {
                    _truncated = true;
                    _buffer.Write(data, 0, (int)remaining);
                    return false;
                }

                _buffer.Write(data, 0, dataLength);
                return true;
            }

            public bool IsTruncated() => _truncated;

            /// <summary>Total bytes received from the network (>= buffered size when truncated).</summary>
            public long ReceivedBytes() => _received;

            public string GetBodyText(string charset)
            {
                return DecodeStreamText(_buffer, charset);
            }

            // Verified against actual Unity 6 (6000.0.67f1) assemblies via
            // dotnet compile probe: DownloadHandler exposes a virtual
            // parameterless Dispose(), not the .NET Dispose(bool) pattern.
            // The handler owns its managed buffer; dispose it with the handler
            // (Unity disposes download handlers with the request).
            public override void Dispose()
            {
                _buffer.Dispose();
                base.Dispose();
            }
        }

        /// <summary>
        /// Decode a buffered body honoring the declared charset with BOM
        /// detection (matching ReadAsStringAsync-style decoding instead of
        /// forcing UTF-8). Unknown or unavailable charset labels fall back to
        /// UTF-8.
        /// </summary>
        private static string DecodeBodyText(MemoryStream bytes, string charset)
        {
            return DecodeStreamText(bytes, charset);
        }

        private static string DecodeStreamText(MemoryStream bytes, string charset)
        {
            // RFC 9110 allows quoted parameter values: charset="iso-8859-1".
            var label = charset?.Trim().Trim('"');
            var encoding = string.IsNullOrWhiteSpace(label) ? null : TryGetEncoding(label);
            if (encoding == null)
                encoding = Encoding.UTF8;

            try
            {
                bytes.Position = 0;
                // leaveOpen: the stream's lifetime is owned by the caller (the
                // using scope in FetchTextAsync, or the handler's buffer field);
                // a disposing reader would close the buffer and break both
                // repeat reads and the fallback path below.
                using var reader = new StreamReader(
                    bytes,
                    encoding,
                    detectEncodingFromByteOrderMarks: true,
                    bufferSize: 1024,
                    leaveOpen: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieHttpBridge] Failed to decode fetch body as {encoding.WebName}: {ex.Message}");
                bytes.Position = 0;
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
        }

        private static Encoding TryGetEncoding(string charset)
        {
            try
            {
                return Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }
}
