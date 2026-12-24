// Runtime/PieHttpBridge.Transport.cs
// Partial of PieHttpBridge: managed HttpClient/HttpWebRequest SSE transport,
// line-queue backpressure, JSON serialization helpers, and RequestState.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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
        private static async Task RunHttpClientRequestAsync(
            RequestState state,
            string method,
            string url,
            string body,
            string bearerToken,
            Dictionary<string, string> parsedHeaders)
        {
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), url);

                // Auth header
                if (!string.IsNullOrEmpty(bearerToken))
                {
                    var token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? bearerToken.Substring(7)
                        : bearerToken;
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                foreach (var kv in parsedHeaders)
                {
                    if (string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        continue;

                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }

                if (!string.IsNullOrEmpty(body))
                {
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }

                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    state.Cts.Token);
                state.ManagedResponse = response;

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await ReadErrorBodyBoundedAsync(response.Content, state.Cts.Token);
                    var contentType = response.Content?.Headers?.ContentType?.ToString() ?? "(none)";
                    state.StatusCode = (int)response.StatusCode;
                    state.Error = $"HTTP {(int)response.StatusCode}: {errorBody}";
                    PieDiagnostics.Warning(
                        $"[PieHttpBridge] Request failed: {method} {SanitizeUrlForLog(url)} status={(int)response.StatusCode} contentType={contentType} body={ClipForLog(errorBody)}");
                    return;
                }

                state.StatusCode = (int)response.StatusCode;

                using var stream = await response.Content.ReadAsStreamAsync();
                state.ManagedStream = stream;
                using var reader = new StreamReader(stream, Encoding.UTF8);

                // Bounded line-by-line read with flow control: lines enter the
                // shared queue through EnqueueSseLine (hard cap backstop) and
                // network reads pause at the high watermark until the
                // main-thread pump drains the queue to the low watermark.
                // The blocking stream-end peek is deliberately not used in
                // this loop: EOF arrives as null from the bounded reader.
                while (!state.Cts.Token.IsCancellationRequested)
                {
                    var line = await ReadManagedLineAsync(state, reader);
                    if (line == null)
                        break;
                    Interlocked.Add(ref state.ReceivedBytes, Encoding.UTF8.GetByteCount(line) + 1);
                    EnqueueSseLine(state, line);
                    await ApplyLineBackpressureAsync(state);
                }
            }
            finally
            {
                try { state.ManagedStream?.Dispose(); } catch { }
                try { state.ManagedResponse?.Dispose(); } catch { }
                state.ManagedStream = null;
                state.ManagedResponse = null;
            }
        }

        /// <summary>
        /// Read an error response body under MaxErrorBodyBytes, in the bounded
        /// style of FetchTextAsync: at most the cap reaches managed memory, the
        /// read stops there, and the kept text is truncated with an explicit
        /// marker so a partial error body is never mistaken for the whole one.
        /// Decoding honors the declared charset like the buffered fetch path.
        /// </summary>
        private static async Task<string> ReadErrorBodyBoundedAsync(HttpContent content, CancellationToken cancellationToken)
        {
            if (content == null)
                return string.Empty;

            var charset = content.Headers?.ContentType?.CharSet;
            using var stream = await content.ReadAsStreamAsync();
            using var buffered = new MemoryStream();
            var buffer = new byte[64 * 1024];
            long totalRead = 0;
            while (totalRead <= MaxErrorBodyBytes)
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
                if (read <= 0) break;
                var remaining = MaxErrorBodyBytes + 1 - totalRead;
                var keep = (int)Math.Min(read, remaining);
                if (keep > 0) buffered.Write(buffer, 0, keep);
                totalRead += read;
                if (totalRead > MaxErrorBodyBytes) break;
            }

            var text = DecodeBodyText(buffered, charset);
            if (totalRead > MaxErrorBodyBytes)
                text += $"...[error body truncated at {MaxErrorBodyBytes} bytes; received {totalRead}+]";
            return text;
        }

        private static async Task<string> ReadLineWithCancellationAsync(StreamReader reader, RequestState state)
        {
            var readTask = reader.ReadLineAsync();
            if (readTask.IsCompleted)
                return await readTask;

            var cancelSignal = new TaskCompletionSource<bool>();
            using var cancelRegistration = state.Cts.Token.Register(() =>
            {
                cancelSignal.TrySetResult(true);
                try { state.ManagedStream?.Dispose(); } catch { }
                try { state.ManagedResponse?.Dispose(); } catch { }
            });
            var cancelTask = cancelSignal.Task;
            var completed = await Task.WhenAny(readTask, cancelTask);
            if (completed == readTask)
                return await readTask;

            throw new OperationCanceledException(state.Cts.Token);
        }

        /// <summary>
        /// Bounded line reader for the managed SSE loop. StreamReader.ReadLineAsync
        /// would materialize an arbitrarily long "line" (a stream that never
        /// sends a newline) in managed memory before any cap could fire, so
        /// lines are accumulated chunk-by-chunk under MaxSseLineChars. A line
        /// past the cap fails the request with an explicit error; it is never
        /// truncated and delivered as a complete SSE/JSON line. Characters
        /// read past a newline stay in RequestState.PendingReadChars for the
        /// next call (StreamReader keeps its own buffer, so nothing is lost).
        /// </summary>
        private static async Task<string> ReadManagedLineAsync(RequestState state, StreamReader reader)
        {
            while (true)
            {
                var newlineIndex = Array.IndexOf(state.PendingReadChars, '\n', 0, state.PendingReadCharCount);
                if (newlineIndex >= 0)
                {
                    state.ManagedLineBuffer.Append(state.PendingReadChars, 0, newlineIndex);
                    var leftover = state.PendingReadCharCount - newlineIndex - 1;
                    if (leftover > 0)
                        Array.Copy(state.PendingReadChars, newlineIndex + 1, state.PendingReadChars, 0, leftover);
                    state.PendingReadCharCount = leftover;
                    return TakeManagedLine(state);
                }

                state.ManagedLineBuffer.Append(state.PendingReadChars, 0, state.PendingReadCharCount);
                state.PendingReadCharCount = 0;
                if (state.ManagedLineBuffer.Length > MaxSseLineChars)
                    throw SseLineTooLong(state, state.ManagedLineBuffer.Length);

                var read = await ReadCharsWithCancellationAsync(state, reader);
                if (read <= 0)
                {
                    // EOF: deliver a trailing line without a final newline, or
                    // signal end-of-stream between lines.
                    return state.ManagedLineBuffer.Length == 0 ? null : TakeManagedLine(state);
                }
                state.PendingReadCharCount = read;
            }
        }

        private static string TakeManagedLine(RequestState state)
        {
            var line = state.ManagedLineBuffer.ToString();
            state.ManagedLineBuffer.Length = 0;
            // Enforced at the single hand-off point so EVERY delivery path is
            // capped: the newline branch of ReadManagedLineAsync appends its
            // final characters and returns through here without any earlier
            // length check, so a line assembled as (exactly-cap chunk) + (more
            // chars + newline in the next read) must still fail, never deliver.
            if (line.Length > MaxSseLineChars)
                throw SseLineTooLong(state, line.Length);
            if (line.Length > 0 && line[line.Length - 1] == '\r')
                line = line.Substring(0, line.Length - 1);
            return line;
        }

        /// <summary>
        /// Cancellation-aware char-chunk read mirroring
        /// ReadLineWithCancellationAsync: cancelling disposes the managed
        /// stream/response to unblock the pending network read. Only called
        /// with an empty pending buffer (ReadManagedLineAsync consumes the
        /// pending chars before reading more), so the whole chunk buffer is
        /// the read target.
        /// </summary>
        private static async Task<int> ReadCharsWithCancellationAsync(RequestState state, StreamReader reader)
        {
            var readTask = reader.ReadAsync(state.PendingReadChars, 0, state.PendingReadChars.Length);
            if (readTask.IsCompleted)
                return await readTask;

            var cancelSignal = new TaskCompletionSource<bool>();
            using var cancelRegistration = state.Cts.Token.Register(() =>
            {
                cancelSignal.TrySetResult(true);
                try { state.ManagedStream?.Dispose(); } catch { }
                try { state.ManagedResponse?.Dispose(); } catch { }
            });
            var completed = await Task.WhenAny(readTask, cancelSignal.Task);
            if (completed == readTask)
                return await readTask;

            throw new OperationCanceledException(state.Cts.Token);
        }

        /// <summary>
        /// Enqueue one SSE line for the main-thread pump, tracking queue depth
        /// for flow control and enforcing the hard-cap backstop. The queue is
        /// the only path lines take from background readers to JS; every
        /// producer goes through here.
        /// </summary>
        private static void EnqueueSseLine(RequestState state, string line)
        {
            state.Lines.Enqueue(line);
            var lineCount = Interlocked.Increment(ref state.QueuedLineCount);
            var queuedChars = Interlocked.Add(ref state.QueuedLineChars, line.Length);
            if (lineCount > LineQueueHardCapLines || queuedChars > LineQueueHardCapChars)
            {
                FailLineQueueOverflow(state, lineCount, queuedChars);
                throw new SseLineQueueOverflowException(
                    $"SSE line queue overflow (sse_line_queue_overflow): {lineCount} lines / {queuedChars} chars queued exceeds the hard cap ({LineQueueHardCapLines} lines / {LineQueueHardCapChars} chars); the JS consumer is not draining lines fast enough [{state.Id}]");
            }
        }

        /// <summary>
        /// Fail a request whose line queue breached the hard cap: set the
        /// terminal error (even if the producer's exception is swallowed on
        /// the main thread), release any paused producer, and cancel the
        /// request so the transport stops feeding the queue.
        /// </summary>
        private static void FailLineQueueOverflow(RequestState state, int lineCount, long queuedChars)
        {
            var message = $"SSE line queue overflow (sse_line_queue_overflow): {lineCount} lines / {queuedChars} chars queued exceeds the hard cap ({LineQueueHardCapLines} lines / {LineQueueHardCapChars} chars); the JS consumer is not draining lines fast enough [{state.Id}]";
            state.Error = message;
            state.FlowGate.Release();
            try { state.Cts.Cancel(); } catch { }
            try { state.ManagedStream?.Dispose(); } catch { }
            try { state.ManagedResponse?.Dispose(); } catch { }
            PieDiagnostics.Error($"[PieHttpBridge] {message}");
        }

        /// <summary>
        /// Producer-side backpressure: above the high watermark, pause network
        /// reads until the main-thread pump releases the gate at the low
        /// watermark. The consumer never stops draining queued lines, so a
        /// pause always resolves; cancellation and every terminal path also
        /// release the gate (see CancelState) so nothing can hang here.
        /// </summary>
        private static async Task ApplyLineBackpressureAsync(RequestState state)
        {
            if (Volatile.Read(ref state.QueuedLineCount) <= LineQueueHighWatermarkLines
                && Volatile.Read(ref state.QueuedLineChars) <= LineQueueHighWatermarkChars)
                return;

            // Arm the gate FIRST, then re-check. Between the high-watermark
            // observation above and the arming below, the consumer may drain
            // to the low watermark and skip releasing (it saw IsPaused ==
            // false), or cancellation/terminal handling may release before a
            // pause task exists. A release issued while nothing is armed is
            // lost, and the freshly-armed task on an already-drained queue
            // would never complete. Re-checking depth and terminal state after
            // arming (releases are idempotent) closes that lost-wakeup window.
            var pauseTask = state.FlowGate.PauseAsync();
            if (state.Error != null || state.Cts.IsCancellationRequested
                || (Volatile.Read(ref state.QueuedLineCount) <= LineQueueLowWatermarkLines
                    && Volatile.Read(ref state.QueuedLineChars) <= LineQueueLowWatermarkChars))
            {
                state.FlowGate.Release();
            }
            PieDiagnostics.Verbose(
                $"[PieHttpBridge] Line queue above high watermark [{state.Id}] lines={Volatile.Read(ref state.QueuedLineCount)} chars={Volatile.Read(ref state.QueuedLineChars)}; pausing reads");
            await pauseTask.ConfigureAwait(false);
        }

        /// <summary>
        /// Consumer-side bookkeeping after the pump dequeues a line: once the
        /// queue has drained to the low watermark, release a paused producer.
        /// </summary>
        private static void NoteLineDequeued(RequestState state, string line)
        {
            Interlocked.Decrement(ref state.QueuedLineCount);
            Interlocked.Add(ref state.QueuedLineChars, -(long)line.Length);
            if (state.FlowGate.IsPaused
                && Volatile.Read(ref state.QueuedLineCount) <= LineQueueLowWatermarkLines
                && Volatile.Read(ref state.QueuedLineChars) <= LineQueueLowWatermarkChars)
            {
                state.FlowGate.Release();
                PieDiagnostics.Verbose($"[PieHttpBridge] Line queue drained to low watermark [{state.Id}]; resuming reads");
            }
        }

        /// <summary>Build the explicit over-long-line failure (never a silent truncation).</summary>
        private static Exception SseLineTooLong(RequestState state, long observedLength)
        {
            return new SseLineTooLongException(
                $"SSE line exceeded the single-line cap (sse_line_too_long): {observedLength} chars > {MaxSseLineChars}; refusing to truncate a line and deliver it as complete [{state.Id}]");
        }

        private static async Task RunHttpWebRequestAsync(
            RequestState state,
            string method,
            string url,
            string body,
            string bearerToken,
            Dictionary<string, string> parsedHeaders)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.ProtocolVersion = HttpVersion.Version10;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = (int)TimeSpan.FromSeconds(600).TotalMilliseconds;
            request.ReadWriteTimeout = (int)TimeSpan.FromSeconds(600).TotalMilliseconds;
            request.KeepAlive = false;
            request.Proxy = null;
            request.ServicePoint.Expect100Continue = false;

            if (!string.IsNullOrEmpty(bearerToken))
            {
                var token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? bearerToken.Substring(7)
                    : bearerToken;
                request.Headers[HttpRequestHeader.Authorization] = $"Bearer {token}";
            }

            foreach (var kv in parsedHeaders)
            {
                if (string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    request.ContentType = kv.Value;
                    continue;
                }

                if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase))
                {
                    request.Accept = kv.Value;
                    continue;
                }

                request.Headers[kv.Key] = kv.Value;
            }

            if (string.IsNullOrEmpty(request.Accept))
                request.Accept = "application/json";

            if (!string.IsNullOrEmpty(body) && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(request.ContentType))
                    request.ContentType = "application/json";

                var payload = Encoding.UTF8.GetBytes(body);
                using var requestStream = await request.GetRequestStreamAsync();
                await requestStream.WriteAsync(payload, 0, payload.Length, state.Cts.Token);
            }

            using var response = (HttpWebResponse)await request.GetResponseAsync();
            state.StatusCode = (int)response.StatusCode;

            using var stream = response.GetResponseStream();
            if (stream == null)
            {
                state.Error = "Response stream was null";
                return;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (!reader.EndOfStream && !state.Cts.Token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync();
                if (line != null)
                {
                    if (line.Length > MaxSseLineChars)
                        throw SseLineTooLong(state, line.Length);
                    EnqueueSseLine(state, line);
                    await ApplyLineBackpressureAsync(state);
                }
            }
        }

        private static bool ShouldFallbackToHttpClient(Exception ex)
        {
            var message = ex.Message ?? string.Empty;
            return message.IndexOf("invalid or unrecognized response", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("SSL connection could not be established", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("authentication failed", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string TryReadWebExceptionBody(WebException ex)
        {
            try
            {
                if (!(ex.Response is HttpWebResponse response))
                    return string.Empty;

                using var stream = response.GetResponseStream();
                if (stream == null)
                    return string.Empty;
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string ClipForLog(string text, int maxLength = 240)
        {
            if (string.IsNullOrEmpty(text))
                return "(empty)";

            text = text.Replace("\r", "\\r").Replace("\n", "\\n");
            return text.Length <= maxLength
                ? text
                : text.Substring(0, maxLength) + "...";
        }

        /// <summary>
        /// Minimal JSON object parser for header dictionaries.
        /// Handles flat JSON objects with string values and proper escaping.
        /// </summary>
        private static Dictionary<string, string> ParseHeaders(string headersJson)
        {
            if (string.IsNullOrEmpty(headersJson))
                return new Dictionary<string, string>();

            try
            {
                return SimpleJsonParse(headersJson);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieHttpBridge] Failed to parse headersJson: {ex.Message}");
                return new Dictionary<string, string>();
            }
        }

        private static string SanitizeUrlForLog(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "<empty-url>";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "<invalid-url>";
            var portPart = uri.IsDefaultPort ? "" : ":" + uri.Port;
            var querySuffix = string.IsNullOrEmpty(uri.Query) ? "" : "?<redacted>";
            return $"{uri.Scheme}://{uri.Host}{portPart}{uri.AbsolutePath}{querySuffix}";
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var builder = new StringBuilder(value.Length + 16);
            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\b':
                        builder.Append("\\b");
                        break;
                    case '\f':
                        builder.Append("\\f");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (ch < 0x20)
                            builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            builder.Append(ch);
                        break;
                }
            }
            return builder.ToString();
        }

        private static string JsonString(string value)
        {
            return "\"" + EscapeJson(value ?? string.Empty) + "\"";
        }

        private static string BuildFetchTextResponseJson(
            int status,
            string statusText,
            bool ok,
            string url,
            string contentType,
            string body,
            long observedBytes = -1,
            long declaredBytes = -1,
            bool bodyTruncated = false,
            Dictionary<string, string> extraHeaders = null)
        {
            var builder = new StringBuilder(256 + (body?.Length ?? 0));
            builder.Append("{");
            builder.Append("\"status\":").Append(status.ToString(CultureInfo.InvariantCulture)).Append(",");
            builder.Append("\"statusText\":").Append(JsonString(statusText)).Append(",");
            builder.Append("\"ok\":").Append(ok ? "true" : "false").Append(",");
            builder.Append("\"url\":").Append(JsonString(url)).Append(",");
            builder.Append("\"headers\":{\"content-type\":").Append(JsonString(contentType));
            // Manual-redirect mode: forward the response headers (Location and
            // peers) so JS can validate/follow redirect hops itself. Keys are
            // pre-lowercased by the collector; content-type stays canonical.
            if (extraHeaders != null)
            {
                foreach (var kv in extraHeaders)
                {
                    if (string.Equals(kv.Key, "content-type", StringComparison.Ordinal)) continue;
                    builder.Append(",").Append(JsonString(kv.Key)).Append(":").Append(JsonString(kv.Value));
                }
            }
            // No content-length is synthesized here: the wire-byte length would
            // misdescribe the UTF-8 payload JS serves after decoding, and a
            // truncated body must never pass on a fabricated length. Declared
            // and observed sizes travel as explicit fields below; JS surfaces
            // them through the body_truncated error and an accurate UTF-8
            // content-length for complete bodies.
            builder.Append("},");
            if (observedBytes >= 0)
            {
                // observedBytes is what the native read actually received (the
                // minimum body size); declaredBodyBytes is the server-declared
                // size, always present (-1 when not declared). Neither is the
                // true complete size of a truncated chunked body.
                builder.Append("\"bodyBytes\":").Append(observedBytes.ToString(CultureInfo.InvariantCulture)).Append(",");
                builder.Append("\"declaredBodyBytes\":").Append(declaredBytes.ToString(CultureInfo.InvariantCulture)).Append(",");
                builder.Append("\"bodyTruncated\":").Append(bodyTruncated ? "true" : "false").Append(",");
            }
            builder.Append("\"body\":").Append(JsonString(body));
            builder.Append("}");
            return builder.ToString();
        }

        private static Dictionary<string, string> SimpleJsonParse(string json)
        {
            var result = new Dictionary<string, string>();
            json = json.Trim();
            if (!json.StartsWith("{") || !json.EndsWith("}")) return result;

            int index = 1;

            void SkipWhitespace()
            {
                while (index < json.Length && char.IsWhiteSpace(json[index]))
                    index++;
            }

            string ParseString()
            {
                if (index >= json.Length || json[index] != '"')
                    throw new FormatException("Expected string");

                index++; // Skip opening quote
                var sb = new StringBuilder();

                while (index < json.Length)
                {
                    char ch = json[index++];
                    if (ch == '"')
                        return sb.ToString();

                    if (ch != '\\')
                    {
                        sb.Append(ch);
                        continue;
                    }

                    if (index >= json.Length)
                        throw new FormatException("Invalid escape sequence");

                    char escaped = json[index++];
                    switch (escaped)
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
                            if (index + 4 > json.Length)
                                throw new FormatException("Invalid unicode escape");
                            sb.Append((char)Convert.ToInt32(json.Substring(index, 4), 16));
                            index += 4;
                            break;
                        default:
                            throw new FormatException($"Unsupported escape sequence: \\{escaped}");
                    }
                }

                throw new FormatException("Unterminated string");
            }

            string ParseLiteral()
            {
                int start = index;
                while (index < json.Length && json[index] != ',' && json[index] != '}')
                    index++;
                return json.Substring(start, index - start).Trim();
            }

            while (index < json.Length)
            {
                SkipWhitespace();
                if (index < json.Length && json[index] == '}')
                    break;

                string key = ParseString();

                SkipWhitespace();
                if (index >= json.Length || json[index] != ':')
                    throw new FormatException("Expected ':' after key");
                index++;

                SkipWhitespace();
                string value = index < json.Length && json[index] == '"'
                    ? ParseString()
                    : ParseLiteral();

                result[key] = value;

                SkipWhitespace();
                if (index < json.Length && json[index] == ',')
                {
                    index++;
                    continue;
                }

                if (index < json.Length && json[index] == '}')
                    break;
            }

            return result;
        }

        // ─────────────────────────────────────────────────────────────────────
        // State
        // ─────────────────────────────────────────────────────────────────────

        private class RequestState
        {
            public readonly int Id;
            public readonly ConcurrentQueue<string> Lines = new ConcurrentQueue<string>();

            // Flow control for Lines (see the watermark constants above):
            // producer-side pause gate plus depth accounting in UTF-16 chars.
            public readonly LineFlowGate FlowGate = new LineFlowGate();
            public int QueuedLineCount = 0;
            public long QueuedLineChars = 0;

            // Bounded managed line reader state (ReadManagedLineAsync).
            public readonly char[] PendingReadChars = new char[8192];
            public int PendingReadCharCount = 0;
            public readonly StringBuilder ManagedLineBuffer = new StringBuilder(256);

            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public CancellationTokenRegistration NativeCancelReg;
            private int _ctsRefCount = 2;
            public Task WorkerTask = null;
            public volatile bool IsComplete = false;
            public volatile int StatusCode = -1;
            public volatile bool StatusPushed = false;
            public volatile bool TerminalPushed = false;
            public string Error = null;
            public UnityWebRequest NativeRequest = null;
            public HttpResponseMessage ManagedResponse = null;
            public Stream ManagedStream = null;
            public readonly long StartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            public long ReceivedBytes = 0;
            public bool FirstLineLogged = false;
            public int ReceiveDataCallCount = 0;
            public int LoggedLineCount = 0;
            public int ProcessedTextLength = 0;
            public readonly StringBuilder TextLineBuffer = new StringBuilder(4096);
            public readonly List<byte> ByteLineBuffer = new List<byte>(4096);

            public RequestState(int id) { Id = id; }

            public void ReleaseCts()
            {
                if (Interlocked.Decrement(ref _ctsRefCount) == 0)
                {
                    try { Cts.Dispose(); } catch { }
                }
            }
        }

        /// <summary>
        /// Thread-safe pause/release signal for SSE line backpressure. The
        /// background read loop pauses (awaits PauseAsync) once the shared
        /// line queue passes the high watermark; the main-thread pump releases
        /// it after draining the queue back to the low watermark. Every
        /// terminal path (cancel, failure, completion) also releases it so a
        /// paused producer can never hang the worker task. PauseAsync while
        /// already paused returns the same underlying task, so the producer's
        /// check-then-pause window can never lose a release.
        /// </summary>
        private sealed class LineFlowGate
        {
            private readonly object _sync = new object();
            private TaskCompletionSource<bool> _pauseSignal;

            public bool IsPaused
            {
                get { lock (_sync) { return _pauseSignal != null; } }
            }

            public Task PauseAsync()
            {
                lock (_sync)
                {
                    if (_pauseSignal == null)
                        _pauseSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return _pauseSignal.Task;
                }
            }

            public void Release()
            {
                lock (_sync)
                {
                    _pauseSignal?.TrySetResult(true);
                    _pauseSignal = null;
                }
            }
        }

        /// <summary>Line queue breached its hard cap: fail the request with the sse_line_queue_overflow error.</summary>
        private sealed class SseLineQueueOverflowException : Exception
        {
            public SseLineQueueOverflowException(string message) : base(message) { }
        }

        /// <summary>A single SSE line passed the single-line cap: fail rather than truncate.</summary>
        private sealed class SseLineTooLongException : Exception
        {
            public SseLineTooLongException(string message) : base(message) { }
        }
    }
}
