// Runtime/PieHttpBridge.Stream.cs
// Partial of PieHttpBridge: SSE polling/cancellation lifecycle,
// UnityWebRequest streaming pipeline, and line-buffer framing.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Pie
{
    public static partial class PieHttpBridge
    {
        /// <summary>
        /// Poll for the next SSE line.
        /// Returns: the next line string, "" if no data yet, or null if the stream has ended.
        /// After null is returned the request ID is cleaned up automatically.
        /// </summary>
        public static string PollLine(int requestId)
        {
            if (!_requests.TryGetValue(requestId, out var state))
                return null; // unknown id — treat as ended

            // Try to dequeue a buffered line
            if (state.Lines.TryDequeue(out var line))
            {
                NoteLineDequeued(state, line);
                return line; // a buffered line (empty string is a real SSE separator)
            }

            if (state.IsComplete)
            {
                // Stream finished, no more lines
                if (_requests.TryRemove(requestId, out var removed))
                    removed.ReleaseCts();
                return null;
            }

            // No data available yet
            return "";
        }

        /// <summary>Cancel an in-flight request early.</summary>
        public static void CancelRequest(int requestId)
        {
            if (_requests.TryRemove(requestId, out var state))
            {
                CancelState(state);
                state.ReleaseCts();
            }
        }

        public static void CancelAllRequests()
        {
            // Reload safety: managed SSE reads can block on ReadLineAsync unless the stream
            // itself is closed. Cancel tokens first, then close/abort/dispose every native and
            // managed handle, and only wait for workers for a bounded time. Never let an old
            // AppDomain streaming worker keep Unity assembly reload waiting indefinitely.
            var workerTasks = new List<Task>();
            foreach (var requestId in _requests.Keys)
            {
                if (_requests.TryRemove(requestId, out var state))
                {
                    if (state.WorkerTask != null)
                        workerTasks.Add(state.WorkerTask);
                    CancelState(state);
                    state.ReleaseCts();
                }
            }

            foreach (var requestId in _bufferedRequests.Keys)
                CancelBufferedRequest(requestId);

            // Both clients carry in-flight requests: the provider auto-follow
            // client AND the manual-redirect fetch client (long bounded body
            // reads on web_fetch traffic would otherwise outlive the cancel).
            try { _httpClient.CancelPendingRequests(); } catch { }
            try { _manualRedirectHttpClient.CancelPendingRequests(); } catch { }

            if (workerTasks.Count == 0)
                return;

            try
            {
                if (!Task.WaitAll(workerTasks.ToArray(), TimeSpan.FromMilliseconds(750)))
                    PieDiagnostics.Warning($"[PieHttpBridge] Timed out waiting for {workerTasks.Count} request worker(s) to stop.");
            }
            catch
            {
                // Ignore cancellation/fault races during domain reload / disposal.
            }
        }

        private static void CancelState(RequestState state)
        {
            try { state.Cts.Cancel(); } catch { }
            // A producer paused on the flow gate is not inside a read, so
            // cancellation alone cannot unblock it: release the gate on every
            // terminal path (cancel, failure, completion) so no worker hangs.
            state.FlowGate.Release();
            try { state.NativeRequest?.Abort(); } catch { }
            try { state.ManagedStream?.Dispose(); } catch { }
            try { state.ManagedResponse?.Dispose(); } catch { }
        }

        /// <summary>
        /// Get the HTTP status code for a request.
        /// Returns -1 if still waiting for response headers, 0 if unknown/finished.
        /// </summary>
        public static int GetStatus(int requestId)
        {
            if (_requests.TryGetValue(requestId, out var state))
                return state.StatusCode;
            return 0;
        }

        /// <summary>Check if a request encountered an error.</summary>
        public static string GetError(int requestId)
        {
            if (_requests.TryGetValue(requestId, out var state))
                return state.Error;
            return null;
        }

        /// <summary>
        /// Dequeue one line without the empty-string ambiguity of PollLine.
        /// Returns true if a line was dequeued (line may be "" for empty SSE lines),
        /// or when the request is complete and all lines have been drained (line is null).
        /// Returns false if the queue is empty (no data available yet).
        /// Completed requests remain registered until MarkTerminalPushed so their
        /// terminal error cannot be lost after an earlier successful HTTP status.
        /// </summary>
        public static bool TryPollLine(int requestId, out string line)
        {
            if (!_requests.TryGetValue(requestId, out var state))
            {
                line = null;
                return true; // unknown id → treat as stream ended
            }

            if (state.Lines.TryDequeue(out line))
            {
                NoteLineDequeued(state, line);
                return true; // a real line ("" is a real SSE separator; the end is signalled by IsComplete)
            }

            if (state.IsComplete)
            {
                line = null;
                return true; // stream ended
            }

            line = null;
            return false; // queue empty, still streaming
        }

        /// <summary>Returns IDs of all active (not yet cleaned up) requests.</summary>
        public static IEnumerable<int> GetActiveRequestIds() => _requests.Keys;

        public static int ActiveRequestCount => _requests.Count;

        /// <summary>
        /// Pump UnityWebRequest-backed requests from the host update loop.
        /// This is a fallback for Editor cases where DownloadHandlerScript
        /// does not continuously invoke ReceiveData for SSE payloads.
        /// </summary>
        public static void PumpActiveRequests()
        {
            foreach (var pair in _requests)
            {
                var state = pair.Value;
                if (state == null || state.IsComplete)
                    continue;

                try
                {
                    if (state.NativeRequest == null)
                        continue;

                    DrainUnityWebRequest(state);
                }
                catch (Exception ex)
                {
                    state.Error = ex.Message;
                    state.IsComplete = true;
                    PieDiagnostics.Warning($"[PieHttpBridge] PumpActiveRequests failed [{state.Id}]: {ex.Message}");
                }
            }
        }

        /// <summary>Whether the HTTP status for this request has already been pushed to JS.</summary>
        public static bool IsStatusPushed(int requestId)
        {
            return _requests.TryGetValue(requestId, out var state) && state.StatusPushed;
        }

        /// <summary>Mark that the HTTP status has been pushed to JS.</summary>
        public static void MarkStatusPushed(int requestId)
        {
            if (_requests.TryGetValue(requestId, out var state))
                state.StatusPushed = true;
        }

        /// <summary>
        /// Return the terminal stream outcome once the worker has completed and
        /// every queued line has been delivered. This is deliberately independent
        /// from StatusPushed: a 200 response can still fail while reading its body.
        /// </summary>
        public static bool TryGetTerminal(int requestId, out string error)
        {
            error = null;
            if (!_requests.TryGetValue(requestId, out var state)
                || !state.IsComplete
                || !state.Lines.IsEmpty
                || state.TerminalPushed)
            {
                return false;
            }

            error = state.Error;
            return true;
        }

        /// <summary>
        /// Mark the terminal stream outcome as delivered exactly once, then release
        /// the completed request. Cancellation may have already removed the state.
        /// </summary>
        public static void MarkTerminalPushed(int requestId)
        {
            if (_requests.TryGetValue(requestId, out var state))
            {
                state.TerminalPushed = true;
                if (_requests.TryRemove(requestId, out var removed))
                    removed.ReleaseCts();
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // Internal
        // ─────────────────────────────────────────────────────────────────────

        private static HttpClient CreateHttpClient(bool allowAutoRedirect)
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip |
                                          System.Net.DecompressionMethods.Deflate,
                // Pinned explicitly so the two clients differ only by intent:
                // _httpClient keeps standard auto-follow for provider APIs,
                // _manualRedirectHttpClient lets the shared web tools own
                // redirect validation hop by hop.
                AllowAutoRedirect = allowAutoRedirect
            };
            var client = new HttpClient(handler)
            {
                // SSE streams can legitimately run for many minutes on long
                // LLM turns; the JS readSSELines enforces its own per-chunk
                // idle timeout, so the transport cap just needs to be generous.
                Timeout = TimeSpan.FromSeconds(600)
            };
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
            return client;
        }

        private static async Task RunRequestAsync(
            RequestState state,
            string method,
            string url,
            string body,
            string bearerToken,
            string headersJson)
        {
            var normalizedMethod = string.IsNullOrWhiteSpace(method) ? "POST" : method.ToUpperInvariant();
            var parsedHeaders = ParseHeaders(headersJson);

            var safeUrl = SanitizeUrlForLog(url);
            try
            {
                PieDiagnostics.Info($"[PieHttpBridge] Managed HttpClient request [{state.Id}] {normalizedMethod} {safeUrl}");
                await RunHttpClientRequestAsync(
                    state,
                    normalizedMethod,
                    url,
                    body,
                    bearerToken,
                    parsedHeaders);
            }
            catch (OperationCanceledException)
            {
                state.Error = "Request cancelled";
                PieDiagnostics.Verbose("[PieHttpBridge] Request cancelled");
            }
            catch (WebException ex)
            {
                var errorBody = TryReadWebExceptionBody(ex);
                state.Error = string.IsNullOrWhiteSpace(errorBody) ? ex.Message : $"HTTP error: {errorBody}";
                PieDiagnostics.Error(
                    $"[PieHttpBridge] Request error: {normalizedMethod} {safeUrl} failed: {ex.Message} body={ClipForLog(errorBody)}");
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                PieDiagnostics.Error($"[PieHttpBridge] Request error: {normalizedMethod} {safeUrl} failed: {ex.Message}");
            }
            finally
            {
                state.IsComplete = true;
                // Defensive release: the managed read loop may be paused on the
                // flow gate when a sibling path completes or fails the request.
                state.FlowGate.Release();
                try
                {
                    var elapsedMs = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - state.StartedTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                    var outcome = string.IsNullOrEmpty(state.Error) ? "ok" : "error";
                    PieDiagnostics.Info(
                        $"[PieHttpBridge] Complete managed request [{state.Id}] {normalizedMethod} {safeUrl} status={state.StatusCode} durationMs={elapsedMs} estimatedBytes={state.ReceivedBytes} outcome={outcome}");
                }
                catch { }
                state.ReleaseCts();
            }
        }

        private static void AppendBodyBytes(RequestState state, byte[] buffer, int count)
        {
            state.ReceiveDataCallCount++;
            if (state.ReceiveDataCallCount <= 8)
                PieDiagnostics.Info($"[PieHttpBridge] Native stream [{state.Id}] chunk={state.ReceiveDataCallCount} bytes={count}");

            for (var i = 0; i < count; i++)
            {
                var value = buffer[i];
                if (value == (byte)'\n')
                {
                    FlushByteLineBuffer(state);
                    continue;
                }

                state.ByteLineBuffer.Add(value);
            }

            // Single-line cap: a line without newlines past MaxSseLineBytes is a
            // protocol violation (never a truncatable payload) - fail loudly.
            if (state.ByteLineBuffer.Count > MaxSseLineBytes)
                throw SseLineTooLong(state, state.ByteLineBuffer.Count);
        }

        private static void FlushByteLineBuffer(RequestState state)
        {
            if (state.ByteLineBuffer.Count == 0)
                return;

            var count = state.ByteLineBuffer.Count;
            if (state.ByteLineBuffer[count - 1] == (byte)'\r')
                count--;

            var bytes = state.ByteLineBuffer.ToArray();
            var line = count > 0 ? Encoding.UTF8.GetString(bytes, 0, count) : string.Empty;
            state.ByteLineBuffer.Clear();
            EmitBufferedLine(state, line, clearBuffer: false);
        }

        private static void StartUnityWebRequest(
            RequestState state,
            string method,
            string url,
            string body,
            string bearerToken,
            string headersJson)
        {
            try
            {
                var normalizedMethod = string.IsNullOrWhiteSpace(method) ? "POST" : method.ToUpperInvariant();
                var parsedHeaders = ParseHeaders(headersJson);
                var request = new UnityWebRequest(url, normalizedMethod);
                var handler = new DownloadHandlerBuffer();
                request.downloadHandler = handler;
                request.disposeDownloadHandlerOnDispose = true;
                request.disposeUploadHandlerOnDispose = true;
                request.useHttpContinue = false;
                request.timeout = 600;

                foreach (var kv in parsedHeaders)
                {
                    if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        continue;
                    request.SetRequestHeader(kv.Key, kv.Value);
                }

                if (!parsedHeaders.ContainsKey("Accept-Encoding"))
                    request.SetRequestHeader("Accept-Encoding", "identity");

                if (!string.IsNullOrEmpty(bearerToken))
                {
                    var token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? bearerToken.Substring(7)
                        : bearerToken;
                    request.SetRequestHeader("Authorization", "Bearer " + token);
                }

                if (!string.IsNullOrEmpty(body) && !string.Equals(normalizedMethod, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    var payload = Encoding.UTF8.GetBytes(body);
                    request.uploadHandler = new UploadHandlerRaw(payload);
                    request.SetRequestHeader("Content-Type", "application/json");
                }

                if (!parsedHeaders.ContainsKey("Accept"))
                    request.SetRequestHeader("Accept", "text/event-stream");

                state.NativeRequest = request;
                state.NativeCancelReg = state.Cts.Token.Register(() =>
                {
                    try
                    {
                        request.Abort();
                    }
                    catch
                    {
                        // Ignore cancellation races during reload/disposal.
                    }
                });

                var operation = request.SendWebRequest();
                operation.completed += _ =>
                {
                    CompleteUnityWebRequest(state);
                };
                PieDiagnostics.Info($"[PieHttpBridge] UnityWebRequest started [{state.Id}] {normalizedMethod} {SanitizeUrlForLog(url)}");
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                state.StatusCode = 0;
                state.IsComplete = true;
                try { state.NativeCancelReg.Dispose(); } catch { }
                state.ReleaseCts();
                PieDiagnostics.Error($"[PieHttpBridge] Failed to start UnityWebRequest: {method} {SanitizeUrlForLog(url)} failed: {ex.Message}");
            }
        }

        private static void CompleteUnityWebRequest(RequestState state)
        {
            try
            {
                DrainUnityWebRequest(state, flushTail: true);

                var request = state.NativeRequest;
                if (request != null)
                {
                    if (state.StatusCode < 0)
                    {
                        var responseCode = request.responseCode;
                        state.StatusCode = responseCode > 0 ? (int)responseCode : 0;
                    }
                    PieDiagnostics.Info($"[PieHttpBridge] UnityWebRequest completed [{state.Id}] status={state.StatusCode} result={request.result}");

                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        var responseText = request.downloadHandler != null ? request.downloadHandler.text ?? "" : "";
                        state.Error = !string.IsNullOrWhiteSpace(responseText)
                            ? $"HTTP {state.StatusCode}: {responseText}"
                            : request.error ?? "UnityWebRequest failed";
                    }
                }
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                if (state.StatusCode < 0)
                    state.StatusCode = 0;
                PieDiagnostics.Warning($"[PieHttpBridge] CompleteUnityWebRequest failed: {ex.Message}");
            }
            finally
            {
                state.IsComplete = true;
                try { state.NativeCancelReg.Dispose(); } catch { }
                try
                {
                    state.NativeRequest?.Dispose();
                }
                catch
                {
                    // Ignore dispose races.
                }
                state.NativeRequest = null;
                state.ReleaseCts();
            }
        }

        private static void DrainUnityWebRequest(RequestState state, bool flushTail = false)
        {
            var request = state.NativeRequest;
            if (request == null)
                return;

            // Flow control: while the shared line queue is above the high
            // watermark, stop draining this request's native buffer (the
            // bytes stay in the capped BoundedDownloadHandler until the pump
            // catches up, so a long pause fails with the handler's byte cap
            // instead of growing without bound). The final completion flush
            // must still drain: the transfer already finished natively and
            // the queue hard cap is the backstop for that one-shot path.
            if (state.FlowGate.IsPaused && !flushTail)
                return;

            if (state.StatusCode < 0 && request.responseCode > 0)
            {
                state.StatusCode = (int)request.responseCode;
                PieDiagnostics.Info($"[PieHttpBridge] Response headers [{state.Id}] status={state.StatusCode}");
            }

            if (!(request.downloadHandler is DownloadHandlerBuffer buffer))
                return;

            var text = buffer.text ?? string.Empty;
            if (text.Length < state.ProcessedTextLength)
            {
                state.ProcessedTextLength = 0;
                state.TextLineBuffer.Length = 0;
            }

            if (text.Length > state.ProcessedTextLength)
            {
                var delta = text.Substring(state.ProcessedTextLength);
                state.ProcessedTextLength = text.Length;

                state.ReceiveDataCallCount++;
                if (state.ReceiveDataCallCount <= 6)
                    PieDiagnostics.Info($"[PieHttpBridge] Drain [{state.Id}] call={state.ReceiveDataCallCount} chars={delta.Length} downloadedBytes={request.downloadedBytes}");

                AppendTextChunk(state, delta, flushTail: false);
            }

            if (flushTail && state.TextLineBuffer.Length > 0)
                EmitBufferedLine(state, state.TextLineBuffer.ToString(), clearBuffer: true);
        }

        private static void AppendTextChunk(RequestState state, string chunk, bool flushTail)
        {
            for (var i = 0; i < chunk.Length; i++)
            {
                var ch = chunk[i];
                if (ch == '\n')
                {
                    EmitBufferedLine(state, state.TextLineBuffer.ToString(), clearBuffer: true);
                    continue;
                }

                state.TextLineBuffer.Append(ch);
            }

            // Single-line cap: never buffer (or later deliver) a truncated
            // monster line as if it were complete SSE/JSON.
            if (state.TextLineBuffer.Length > MaxSseLineChars)
                throw SseLineTooLong(state, state.TextLineBuffer.Length);

            if (flushTail && state.TextLineBuffer.Length > 0)
                EmitBufferedLine(state, state.TextLineBuffer.ToString(), clearBuffer: true);
        }

        private static void EmitBufferedLine(RequestState state, string rawLine, bool clearBuffer)
        {
            var line = rawLine;
            if (line.EndsWith("\r", StringComparison.Ordinal))
                line = line.Substring(0, line.Length - 1);

            if (clearBuffer)
                state.TextLineBuffer.Length = 0;

            // Single-line cap at the emission choke point: the end-of-chunk
            // checks in AppendBodyBytes/AppendTextChunk never fire when a
            // monster line AND its terminating newline land in the same native
            // chunk (the flush below happens mid-chunk, before the check). A
            // protocol-violating line must fail loudly here, never enter the
            // queue masquerading as complete SSE/JSON.
            if (line.Length > MaxSseLineChars)
                throw SseLineTooLong(state, line.Length);

            if (!string.IsNullOrEmpty(line) && state.LoggedLineCount < 8)
            {
                state.FirstLineLogged = true;
                state.LoggedLineCount++;
                PieDiagnostics.Info($"[PieHttpBridge] Line [{state.Id}] #{state.LoggedLineCount} {ClipForLog(line)}");
            }

            EnqueueSseLine(state, line);
        }
    }
}
