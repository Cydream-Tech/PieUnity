using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Pie
{
    public enum PieAgentSendMode
    {
        Prompt,
        Steer,
        FollowUp,
        InterruptAndSend,
    }

    public sealed class PieAgentToolDefinition
    {
        public string Name;
        public string Label;
        public string Description;
        public string ParametersJson = "{\"type\":\"object\",\"properties\":{}}";

        /// <summary>Synchronous main-thread tool handler: receives argsJson and returns text result.</summary>
        public Func<string, string> Execute;

        /// <summary>
        /// Optional asynchronous tool handler: receives (toolCallId, argsJson, complete(ok, resultOrError)).
        /// When assigned, takes precedence over Execute and can invoke complete from any thread or later frame.
        /// </summary>
        public Action<string, string, Action<bool, string>> ExecuteAsync;
    }

    [Serializable]
    public sealed class PieAgentUsage
    {
        public int input;
        public int output;
        public int cacheRead;
        public int cacheWrite;
        public int totalTokens;
        public double cost;

        public PieAgentUsage Clone()
        {
            return new PieAgentUsage
            {
                input = input,
                output = output,
                cacheRead = cacheRead,
                cacheWrite = cacheWrite,
                totalTokens = totalTokens,
                cost = cost,
            };
        }
    }

    [Serializable]
    public sealed class PieAgentImageAttachment
    {
        public string DataBase64 = "";
        public string MimeType = "image/png";

        public static PieAgentImageAttachment FromBytes(byte[] bytes, string mimeType = "image/png")
        {
            if (bytes == null || bytes.Length == 0)
                throw new ArgumentException("Image bytes must be non-empty.", nameof(bytes));
            return new PieAgentImageAttachment
            {
                DataBase64 = Convert.ToBase64String(bytes),
                MimeType = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType.Trim(),
            };
        }
    }

    public sealed class PieAgentOptions
    {
        public string AgentId;
        public string SystemPrompt = "";
        public string Provider = "";
        public string ModelId = "";
        public string BaseUrl = "";
        public string ApiProtocol = "";
        public string ApiKey = "";
        public string ModelClass = "";
        public bool FallbackOnQuotaExhausted = false;
        public string ThinkingLevel = "off";
        public string SteeringMode = "all";
        public string FollowUpMode = "one-at-a-time";
        public int MaxMessages = 0;
        public int MaxRetries = 2;
        public bool AutoCompact = false;
        public List<PieAgentToolDefinition> Tools = new List<PieAgentToolDefinition>();
    }

    public sealed class PieAgentToolEvent
    {
        public string AgentId;
        public string TurnId;
        public string ToolCallId;
        public string ToolName;
        public string ArgsJson;
        public string ResultText;
        public bool IsError;
    }

    public sealed class PieAgentTurnResult
    {
        public string AgentId;
        public string TurnId;
        public int Generation;
        public string Outcome;
        public string AssistantText;
        public string ErrorMessage;
        public int MessageCount;
        public PieAgentUsage Usage = new PieAgentUsage();
        public int DurationMs;
        public int RetriesAttempted;
    }

    public sealed class PieAgentStateSnapshot
    {
        public string AgentId;
        public bool IsStreaming;
        public int MessageCount;
        public int PendingToolCallCount;
        public string Provider;
        public string ModelId;
        public bool Configured;
        public string LastError;
        public int Generation;
        public int MaxRetries;
        public bool AutoCompact;
        public int TurnCount;
        public PieAgentUsage TotalUsage = new PieAgentUsage();
        public string[] ToolNames = new string[0];
    }

    internal interface IPieAgentHost
    {
        bool IsInitialized { get; }
        string InvokeRuntimeAgents(string method, string argsJson);
        void RegisterRuntimeAgent(PieAgent agent);
        void UnregisterRuntimeAgent(string agentId, PieAgent agent);
        void EnqueueMainThread(Action action);
    }

    /// <summary>
    /// Independent, reusable Pie Agent instance hosted inside the shared PieBridge V8 runtime.
    /// Reuses the full @pie/agent-core loop (multi-turn context, tool calls, streaming,
    /// steering, abort, and model routing) without colliding with PieRunner or other PieAgent instances.
    /// Default tool surface is empty (least privilege); callers explicitly attach tools.
    /// </summary>
    public sealed class PieAgent : IDisposable
    {
        private readonly IPieAgentHost _host;
        private readonly PieBridge _leasedSharedBridge;
        private readonly object _toolsLock = new object();
        private readonly Dictionary<string, PieAgentToolDefinition> _tools =
            new Dictionary<string, PieAgentToolDefinition>(StringComparer.Ordinal);
        private readonly Dictionary<string, PendingHostTool> _pendingHostTools =
            new Dictionary<string, PendingHostTool>(StringComparer.Ordinal);
        private int _disposalStarted;
        private int _leaseReleased;
        private bool _disposed;

        private sealed class PendingHostTool
        {
            public readonly string InvocationId;
            public readonly string ToolCallId;
            public int Settled;

            public PendingHostTool(string invocationId, string toolCallId)
            {
                InvocationId = invocationId;
                ToolCallId = toolCallId;
            }
        }

        public string AgentId { get; private set; }
        public bool IsDisposed => _disposed;
        public bool IsStreaming { get; private set; }
        public bool Configured { get; private set; }
        public string Provider { get; private set; } = "";
        public string ModelId { get; private set; } = "";
        public string LastError { get; private set; } = "";
        public string LastAssistantText { get; private set; } = "";
        public int Generation { get; private set; }

        public event Action<string> OnTextDelta;
        public event Action<PieAgentToolEvent> OnToolStart;
        public event Action<PieAgentToolEvent> OnToolEnd;
        public event Action<string> OnToolCancelled;
        public event Action<PieAgentTurnResult> OnTurnEnd;
        public event Action<string> OnError;

        private PieAgent(IPieAgentHost host, PieBridge leasedSharedBridge = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _leasedSharedBridge = leasedSharedBridge;
        }

        /// <summary>
        /// Create an independent runtime agent on the given bridge (or acquire a
        /// lease on the shared PieBridge when bridge is null so UI/runner teardown
        /// cannot destroy active runtime agents).
        /// </summary>
        public static PieAgent Create(PieAgentOptions options = null, PieBridge bridge = null)
        {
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

        internal static PieAgent CreateWithHost(PieAgentOptions options, IPieAgentHost host, PieBridge leasedSharedBridge = null)
        {
            if (host == null || !host.IsInitialized)
                throw new InvalidOperationException("PieAgent host is not initialized.");

            var opts = options ?? new PieAgentOptions();
            var agent = new PieAgent(host, leasedSharedBridge);
            var toolList = opts.Tools ?? new List<PieAgentToolDefinition>();
            agent.ReplaceLocalTools(toolList);

            var payloadJson = BuildCreateJson(opts, toolList);
            var responseJson = host.InvokeRuntimeAgents("create", payloadJson);
            var response = ParseResponse<CreateResponsePayload>(responseJson);
            if (response == null || !response.ok)
            {
                var err = response != null && !string.IsNullOrEmpty(response.error)
                    ? response.error
                    : "Failed to create runtime agent.";
                throw new InvalidOperationException(err);
            }

            agent.AgentId = response.agentId ?? "";
            agent.Configured = response.configured;
            agent.Provider = response.provider ?? "";
            agent.ModelId = response.modelId ?? "";
            host.RegisterRuntimeAgent(agent);
            return agent;
        }

        public bool Send(string text, string turnId = null, PieAgentSendMode mode = PieAgentSendMode.Prompt)
        {
            return SendWithModeString(text, null, turnId, ToWireMode(mode));
        }

        public bool Send(
            string text,
            IEnumerable<PieAgentImageAttachment> images,
            string turnId = null,
            PieAgentSendMode mode = PieAgentSendMode.Prompt)
        {
            return SendWithModeString(text, images, turnId, ToWireMode(mode));
        }

        public bool Steer(string text, string turnId = null)
        {
            return Send(text, turnId, PieAgentSendMode.Steer);
        }

        public bool FollowUp(string text, string turnId = null)
        {
            return Send(text, turnId, PieAgentSendMode.FollowUp);
        }

        public bool InterruptAndSend(string text, string turnId = null)
        {
            return Send(text, turnId, PieAgentSendMode.InterruptAndSend);
        }

        /// <summary>PuerTS-friendly overload accepting mode as a string ("prompt" | "steer" | "follow_up" | "interrupt_and_send").</summary>
        public bool SendJson(string text, string mode = "prompt", string turnId = null)
        {
            return SendWithModeString(text, null, turnId, string.IsNullOrWhiteSpace(mode) ? "prompt" : mode.Trim());
        }

        private bool SendWithModeString(string text, IEnumerable<PieAgentImageAttachment> images, string turnId, string mode)
        {
            if (!EnsureUsable()) return false;
            var sb = new StringBuilder(256);
            sb.Append("{\"agentId\":").Append(Quote(AgentId));
            sb.Append(",\"text\":").Append(Quote(text ?? ""));
            sb.Append(",\"mode\":").Append(Quote(mode));
            if (!string.IsNullOrWhiteSpace(turnId))
                sb.Append(",\"turnId\":").Append(Quote(turnId.Trim()));
            if (images != null)
            {
                sb.Append(",\"images\":[");
                var firstImg = true;
                foreach (var img in images)
                {
                    if (img == null) continue;
                    if (!firstImg) sb.Append(',');
                    firstImg = false;
                    sb.Append("{\"data\":").Append(Quote(img.DataBase64 ?? ""));
                    sb.Append(",\"mimeType\":").Append(Quote(string.IsNullOrWhiteSpace(img.MimeType) ? "image/png" : img.MimeType.Trim()));
                    sb.Append('}');
                }
                sb.Append(']');
            }
            sb.Append('}');

            var response = InvokeAndParse<BasicResponsePayload>("send", sb.ToString());
            if (response == null || !response.ok)
            {
                LastError = response != null && !string.IsNullOrEmpty(response.error) ? response.error : "Send failed.";
                return false;
            }
            LastError = "";
            IsStreaming = true;
            return true;
        }

        public bool Abort(string reason = "user")
        {
            if (!EnsureUsable()) return false;
            var json = "{\"agentId\":" + Quote(AgentId) + ",\"reason\":" + Quote(reason ?? "user") + "}";
            var response = InvokeAndParse<AbortResponsePayload>("abort", json);
            if (response == null || !response.ok)
            {
                LastError = response != null && !string.IsNullOrEmpty(response.error) ? response.error : "Abort failed.";
                return false;
            }
            Generation = response.generation;
            IsStreaming = response.isStreaming;
            CancelAllPendingHostTools();
            return true;
        }

        public bool Reset(bool force = false)
        {
            if (!EnsureUsable()) return false;
            var json = "{\"agentId\":" + Quote(AgentId) + ",\"force\":" + (force ? "true" : "false") + "}";
            var response = InvokeAndParse<BasicResponsePayload>("reset", json);
            if (response == null || !response.ok)
            {
                LastError = response != null && !string.IsNullOrEmpty(response.error) ? response.error : "Reset failed.";
                return false;
            }
            LastError = "";
            LastAssistantText = "";
            IsStreaming = false;
            CancelAllPendingHostTools();
            return true;
        }

        public bool SetSystemPrompt(string systemPrompt)
        {
            if (!EnsureUsable()) return false;
            var json = "{\"agentId\":" + Quote(AgentId) + ",\"systemPrompt\":" + Quote(systemPrompt ?? "") + "}";
            return ApplyConfigPatch(json);
        }

        public bool SetModel(string provider, string modelId, string baseUrl = null, string apiProtocol = null, string apiKey = null)
        {
            if (!EnsureUsable()) return false;
            var sb = new StringBuilder(256);
            sb.Append("{\"agentId\":").Append(Quote(AgentId));
            sb.Append(",\"provider\":").Append(Quote(provider ?? ""));
            sb.Append(",\"modelId\":").Append(Quote(modelId ?? ""));
            if (baseUrl != null) sb.Append(",\"baseUrl\":").Append(Quote(baseUrl));
            if (apiProtocol != null) sb.Append(",\"apiProtocol\":").Append(Quote(apiProtocol));
            if (apiKey != null) sb.Append(",\"apiKey\":").Append(Quote(apiKey));
            sb.Append('}');
            return ApplyConfigPatch(sb.ToString());
        }

        public bool SetThinkingLevel(string thinkingLevel)
        {
            if (!EnsureUsable()) return false;
            var json = "{\"agentId\":" + Quote(AgentId) + ",\"thinkingLevel\":" + Quote(thinkingLevel ?? "off") + "}";
            return ApplyConfigPatch(json);
        }

        public bool SetMaxMessages(int maxMessages)
        {
            if (!EnsureUsable()) return false;
            var json = "{\"agentId\":" + Quote(AgentId) + ",\"maxMessages\":" + Math.Max(0, maxMessages) + "}";
            return ApplyConfigPatch(json);
        }

        public bool SetRetryPolicy(int maxRetries)
        {
            if (!EnsureUsable()) return false;
            var json = "{\"agentId\":" + Quote(AgentId) + ",\"maxRetries\":" + Math.Max(0, maxRetries) + "}";
            return ApplyConfigPatch(json);
        }

        public bool SetAutoCompact(bool enabled)
        {
            if (!EnsureUsable()) return false;
            var json = "{\"agentId\":" + Quote(AgentId) + ",\"autoCompact\":" + (enabled ? "true" : "false") + "}";
            return ApplyConfigPatch(json);
        }

        /// <summary>Export the agent's message history as a JSON array string suitable for save-game persistence.</summary>
        public string ExportMessagesJson()
        {
            if (!EnsureUsable()) return null;
            var json = "{\"agentId\":" + Quote(AgentId) + "}";
            var response = InvokeAndParse<ExportMessagesResponsePayload>("export_messages", json);
            if (response == null || !response.ok)
            {
                LastError = response != null && !string.IsNullOrEmpty(response.error) ? response.error : "export_messages failed.";
                return null;
            }
            LastError = "";
            return response.messagesJson ?? "[]";
        }

        /// <summary>Restore a previously exported JSON message history into this agent.</summary>
        public bool ImportMessagesJson(string messagesJson, bool force = false)
        {
            if (!EnsureUsable()) return false;
            var sb = new StringBuilder(256 + (messagesJson?.Length ?? 0));
            sb.Append("{\"agentId\":").Append(Quote(AgentId));
            sb.Append(",\"messagesJson\":").Append(Quote(messagesJson ?? "[]"));
            sb.Append(",\"force\":").Append(force ? "true" : "false");
            sb.Append('}');
            var response = InvokeAndParse<BasicResponsePayload>("import_messages", sb.ToString());
            if (response == null || !response.ok)
            {
                LastError = response != null && !string.IsNullOrEmpty(response.error) ? response.error : "import_messages failed.";
                return false;
            }
            LastError = "";
            IsStreaming = false;
            CancelAllPendingHostTools();
            return true;
        }

        public bool SetTools(IEnumerable<PieAgentToolDefinition> tools)
        {
            if (!EnsureUsable()) return false;
            var list = tools != null ? new List<PieAgentToolDefinition>(tools) : new List<PieAgentToolDefinition>();
            var sb = new StringBuilder(256);
            sb.Append("{\"agentId\":").Append(Quote(AgentId));
            sb.Append(",\"tools\":");
            AppendToolArrayJson(sb, list);
            sb.Append('}');

            if (!ApplyConfigPatch(sb.ToString()))
                return false;

            ReplaceLocalTools(list);
            return true;
        }

        /// <summary>PuerTS-friendly helper to add or replace a single synchronous tool.</summary>
        public bool RegisterTool(string name, string description, string parametersJson, Func<string, string> execute)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                LastError = "Tool name is required.";
                return false;
            }
            var snapshot = SnapshotLocalTools();
            var normalized = name.Trim();
            snapshot.RemoveAll(t => string.Equals(t.Name, normalized, StringComparison.Ordinal));
            snapshot.Add(new PieAgentToolDefinition
            {
                Name = normalized,
                Description = description ?? "",
                ParametersJson = string.IsNullOrWhiteSpace(parametersJson) ? "{\"type\":\"object\",\"properties\":{}}" : parametersJson,
                Execute = execute,
            });
            return SetTools(snapshot);
        }

        public bool RemoveTool(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var snapshot = SnapshotLocalTools();
            var removed = snapshot.RemoveAll(t => string.Equals(t.Name, name.Trim(), StringComparison.Ordinal));
            if (removed == 0) return true;
            return SetTools(snapshot);
        }

        public PieAgentStateSnapshot GetState()
        {
            if (_disposed || !_host.IsInitialized)
            {
                return new PieAgentStateSnapshot
                {
                    AgentId = AgentId ?? "",
                    IsStreaming = false,
                    Configured = Configured,
                    Provider = Provider,
                    ModelId = ModelId,
                    LastError = _disposed ? "Agent is disposed." : LastError,
                    Generation = Generation,
                };
            }

            var json = "{\"agentId\":" + Quote(AgentId) + "}";
            var response = InvokeAndParse<StateResponsePayload>("get_state", json);
            if (response == null || !response.ok)
            {
                LastError = response != null && !string.IsNullOrEmpty(response.error) ? response.error : "get_state failed.";
                return new PieAgentStateSnapshot
                {
                    AgentId = AgentId ?? "",
                    IsStreaming = IsStreaming,
                    Configured = Configured,
                    Provider = Provider,
                    ModelId = ModelId,
                    LastError = LastError,
                    Generation = Generation,
                };
            }

            IsStreaming = response.isStreaming;
            Configured = response.configured;
            Provider = response.provider ?? "";
            ModelId = response.modelId ?? "";
            LastError = response.lastError ?? "";
            Generation = response.generation;

            return new PieAgentStateSnapshot
            {
                AgentId = response.agentId ?? AgentId,
                IsStreaming = response.isStreaming,
                MessageCount = response.messageCount,
                PendingToolCallCount = response.pendingToolCallCount,
                Provider = Provider,
                ModelId = ModelId,
                Configured = Configured,
                LastError = LastError,
                Generation = Generation,
                MaxRetries = response.maxRetries,
                AutoCompact = response.autoCompact,
                TurnCount = response.turnCount,
                TotalUsage = response.totalUsage != null ? response.totalUsage.Clone() : new PieAgentUsage(),
                ToolNames = response.toolNames ?? new string[0],
            };
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposalStarted, 1) != 0) return;
            // Notify any in-flight async host tool handlers BEFORE suppressing
            // events and marking disposed so gameplay work can cancel cleanly.
            // _disposalStarted guarantees re-entrant Dispose() inside OnToolCancelled
            // cannot double-run teardown or double-release the shared bridge lease.
            CancelAllPendingHostTools();
            _disposed = true;
            IsStreaming = false;
            try
            {
                if (_host.IsInitialized && !string.IsNullOrEmpty(AgentId))
                {
                    _host.InvokeRuntimeAgents("dispose", "{\"agentId\":" + Quote(AgentId) + "}");
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieAgent] dispose failed for {AgentId}: {ex.Message}");
            }
            finally
            {
                _host.UnregisterRuntimeAgent(AgentId, this);
                lock (_toolsLock) _tools.Clear();
                ReleaseSharedLeaseOnce();
            }
        }

        internal void NotifyBridgeDisposed()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposalStarted, 1) != 0) return;
            CancelAllPendingHostTools();
            _disposed = true;
            IsStreaming = false;
            lock (_toolsLock) _tools.Clear();
            // Bridge is already disposing; mark lease consumed so a later Dispose()
            // never releases a lease against a recycled shared bridge.
            System.Threading.Interlocked.Exchange(ref _leaseReleased, 1);
        }

        private void ReleaseSharedLeaseOnce()
        {
            if (_leasedSharedBridge == null) return;
            if (System.Threading.Interlocked.Exchange(ref _leaseReleased, 1) != 0) return;
            PieBridge.ReleaseShared(_leasedSharedBridge);
        }

        private void CancelAllPendingHostTools()
        {
            List<PendingHostTool> toNotify = null;
            lock (_toolsLock)
            {
                if (_pendingHostTools.Count > 0)
                {
                    toNotify = new List<PendingHostTool>(_pendingHostTools.Values);
                    _pendingHostTools.Clear();
                }
            }
            if (toNotify == null) return;
            for (var i = 0; i < toNotify.Count; i++)
            {
                var item = toNotify[i];
                if (System.Threading.Interlocked.Exchange(ref item.Settled, 1) == 0)
                {
                    SafeInvoke(OnToolCancelled, item.ToolCallId);
                }
            }
        }

        private void CancelSinglePendingHostTool(string invocationId, string toolCallId)
        {
            PendingHostTool item = null;
            lock (_toolsLock)
            {
                if (!string.IsNullOrEmpty(invocationId) && _pendingHostTools.TryGetValue(invocationId, out item))
                {
                    _pendingHostTools.Remove(invocationId);
                }
            }
            if (item != null)
            {
                if (System.Threading.Interlocked.Exchange(ref item.Settled, 1) == 0)
                    SafeInvoke(OnToolCancelled, item.ToolCallId);
                return;
            }
            // Fallback for synthetic/test tool_cancelled events that did not originate from HandleHostToolInvoke.
            if (!string.IsNullOrEmpty(toolCallId) && string.IsNullOrEmpty(invocationId))
                SafeInvoke(OnToolCancelled, toolCallId);
        }

        internal string HandleHostToolInvoke(string invocationId, string toolCallId, string toolName, string argsJson)
        {
            if (_disposed)
                return "{\"ok\":false,\"error\":\"Agent is disposed.\"}";

            PieAgentToolDefinition tool;
            lock (_toolsLock)
            {
                _tools.TryGetValue(toolName ?? "", out tool);
            }

            if (tool == null)
                return "{\"ok\":false,\"error\":" + Quote("Tool not registered on C# host: " + (toolName ?? "")) + "}";

            if (tool.ExecuteAsync != null)
            {
                var invKey = !string.IsNullOrEmpty(invocationId) ? invocationId : (toolCallId ?? Guid.NewGuid().ToString("N"));
                var pending = new PendingHostTool(invKey, toolCallId ?? "");
                lock (_toolsLock)
                {
                    _pendingHostTools[invKey] = pending;
                }
                Action<bool, string> complete = (ok, payload) =>
                {
                    if (System.Threading.Interlocked.Exchange(ref pending.Settled, 1) != 0)
                        return;
                    lock (_toolsLock)
                    {
                        _pendingHostTools.Remove(invKey);
                    }
                    if (_disposed)
                        return;
                    _host.EnqueueMainThread(() => CompleteAsyncToolCall(invKey, toolCallId, ok, payload));
                };
                try
                {
                    tool.ExecuteAsync(toolCallId ?? "", argsJson ?? "{}", complete);
                    return "{\"pending\":true}";
                }
                catch (Exception ex)
                {
                    System.Threading.Interlocked.Exchange(ref pending.Settled, 1);
                    lock (_toolsLock) { _pendingHostTools.Remove(invKey); }
                    return "{\"ok\":false,\"error\":" + Quote(ex.Message ?? "Async tool threw.") + "}";
                }
            }

            if (tool.Execute == null)
                return "{\"ok\":false,\"error\":" + Quote("Tool has no Execute handler: " + tool.Name) + "}";

            try
            {
                var result = tool.Execute(argsJson ?? "{}") ?? "";
                return "{\"ok\":true,\"resultText\":" + Quote(result) + "}";
            }
            catch (Exception ex)
            {
                return "{\"ok\":false,\"error\":" + Quote(ex.Message ?? "Tool execution failed.") + "}";
            }
        }

        private void CompleteAsyncToolCall(string invocationId, string toolCallId, bool ok, string payload)
        {
            if (_disposed || !_host.IsInitialized) return;
            var sb = new StringBuilder(256);
            sb.Append("{\"agentId\":").Append(Quote(AgentId));
            sb.Append(",\"invocationId\":").Append(Quote(invocationId ?? ""));
            sb.Append(",\"toolCallId\":").Append(Quote(toolCallId ?? ""));
            sb.Append(",\"ok\":").Append(ok ? "true" : "false");
            if (ok) sb.Append(",\"resultText\":").Append(Quote(payload ?? ""));
            else sb.Append(",\"error\":").Append(Quote(payload ?? "Tool execution failed."));
            sb.Append('}');
            try
            {
                _host.InvokeRuntimeAgents("resolve_tool_call", sb.ToString());
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieAgent] resolve_tool_call failed for {AgentId}/{invocationId}: {ex.Message}");
            }
        }

        internal void HandleEvent(RuntimeAgentEventPayload ev)
        {
            if (_disposed || ev == null) return;
            if (ev.generation > Generation) Generation = ev.generation;

            switch (ev.type)
            {
                case "turn_start":
                    IsStreaming = true;
                    LastError = "";
                    LastAssistantText = "";
                    break;
                case "text_delta":
                    if (!string.IsNullOrEmpty(ev.delta))
                    {
                        LastAssistantText += ev.delta;
                        SafeInvoke(OnTextDelta, ev.delta);
                    }
                    break;
                case "tool_start":
                    SafeInvoke(OnToolStart, new PieAgentToolEvent
                    {
                        AgentId = AgentId,
                        TurnId = ev.turnId ?? "",
                        ToolCallId = ev.toolCallId ?? "",
                        ToolName = ev.toolName ?? "",
                        ArgsJson = ev.argsJson ?? "{}",
                    });
                    break;
                case "tool_end":
                    SafeInvoke(OnToolEnd, new PieAgentToolEvent
                    {
                        AgentId = AgentId,
                        TurnId = ev.turnId ?? "",
                        ToolCallId = ev.toolCallId ?? "",
                        ToolName = ev.toolName ?? "",
                        ArgsJson = ev.argsJson ?? "{}",
                        ResultText = ev.resultText ?? "",
                        IsError = ev.isError,
                    });
                    break;
                case "tool_cancelled":
                    CancelSinglePendingHostTool(ev.invocationId, ev.toolCallId);
                    break;
                case "error":
                    LastError = ev.error ?? "Agent error";
                    SafeInvoke(OnError, LastError);
                    break;
                case "turn_end":
                    IsStreaming = false;
                    if (!string.IsNullOrEmpty(ev.provider))
                        Provider = ev.provider;
                    if (!string.IsNullOrEmpty(ev.modelId))
                        ModelId = ev.modelId;
                    if (!string.IsNullOrEmpty(ev.assistantText))
                        LastAssistantText = ev.assistantText;
                    if (string.Equals(ev.outcome, "error", StringComparison.Ordinal))
                        LastError = ev.error ?? LastError;
                    SafeInvoke(OnTurnEnd, new PieAgentTurnResult
                    {
                        AgentId = AgentId,
                        TurnId = ev.turnId ?? "",
                        Generation = ev.generation,
                        Outcome = ev.outcome ?? "completed",
                        AssistantText = ev.assistantText ?? "",
                        ErrorMessage = ev.error ?? "",
                        MessageCount = ev.messageCount,
                        Usage = ev.usage != null ? ev.usage.Clone() : new PieAgentUsage(),
                        DurationMs = ev.durationMs,
                        RetriesAttempted = ev.retriesAttempted,
                    });
                    break;
            }
        }

        private bool ApplyConfigPatch(string json)
        {
            var response = InvokeAndParse<StateResponsePayload>("update_config", json);
            if (response == null || !response.ok)
            {
                LastError = response != null && !string.IsNullOrEmpty(response.error) ? response.error : "update_config failed.";
                return false;
            }
            Configured = response.configured;
            Provider = response.provider ?? Provider;
            ModelId = response.modelId ?? ModelId;
            LastError = "";
            return true;
        }

        private bool EnsureUsable()
        {
            if (_disposed)
            {
                LastError = "PieAgent is disposed.";
                return false;
            }
            if (!_host.IsInitialized)
            {
                LastError = "PieBridge is not initialized.";
                return false;
            }
            return true;
        }

        private T InvokeAndParse<T>(string method, string argsJson) where T : class
        {
            try
            {
                var raw = _host.InvokeRuntimeAgents(method, argsJson);
                return ParseResponse<T>(raw);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
        }

        private static T ParseResponse<T>(string raw) where T : class
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try { return JsonUtility.FromJson<T>(raw); }
            catch { return null; }
        }

        private void ReplaceLocalTools(IEnumerable<PieAgentToolDefinition> list)
        {
            lock (_toolsLock)
            {
                _tools.Clear();
                if (list == null) return;
                foreach (var tool in list)
                {
                    if (tool == null || string.IsNullOrWhiteSpace(tool.Name)) continue;
                    _tools[tool.Name.Trim()] = tool;
                }
            }
        }

        private List<PieAgentToolDefinition> SnapshotLocalTools()
        {
            lock (_toolsLock)
            {
                return new List<PieAgentToolDefinition>(_tools.Values);
            }
        }

        private static void SafeInvoke<T>(Action<T> handler, T arg)
        {
            if (handler == null) return;
            var list = handler.GetInvocationList();
            for (var i = 0; i < list.Length; i++)
            {
                try { ((Action<T>)list[i])(arg); }
                catch (Exception ex) { PieDiagnostics.Warning($"[PieAgent] Event subscriber threw: {ex.Message}"); }
            }
        }

        private static string ToWireMode(PieAgentSendMode mode)
        {
            switch (mode)
            {
                case PieAgentSendMode.Steer: return "steer";
                case PieAgentSendMode.FollowUp: return "follow_up";
                case PieAgentSendMode.InterruptAndSend: return "interrupt_and_send";
                default: return "prompt";
            }
        }

        private static string BuildCreateJson(PieAgentOptions opts, List<PieAgentToolDefinition> tools)
        {
            var sb = new StringBuilder(512);
            sb.Append('{');
            var first = true;
            void Field(string key, string rawValue)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(key).Append("\":").Append(rawValue);
            }

            if (!string.IsNullOrWhiteSpace(opts.AgentId)) Field("agentId", Quote(opts.AgentId.Trim()));
            Field("systemPrompt", Quote(opts.SystemPrompt ?? ""));
            if (!string.IsNullOrWhiteSpace(opts.Provider)) Field("provider", Quote(opts.Provider.Trim()));
            if (!string.IsNullOrWhiteSpace(opts.ModelId)) Field("modelId", Quote(opts.ModelId.Trim()));
            if (!string.IsNullOrWhiteSpace(opts.BaseUrl)) Field("baseUrl", Quote(opts.BaseUrl.Trim()));
            if (!string.IsNullOrWhiteSpace(opts.ApiProtocol)) Field("apiProtocol", Quote(opts.ApiProtocol.Trim()));
            if (!string.IsNullOrWhiteSpace(opts.ApiKey)) Field("apiKey", Quote(opts.ApiKey));
            if (!string.IsNullOrWhiteSpace(opts.ModelClass)) Field("modelClass", Quote(opts.ModelClass.Trim()));
            if (opts.FallbackOnQuotaExhausted) Field("fallbackOnQuotaExhausted", "true");
            if (!string.IsNullOrWhiteSpace(opts.ThinkingLevel)) Field("thinkingLevel", Quote(opts.ThinkingLevel.Trim()));
            if (!string.IsNullOrWhiteSpace(opts.SteeringMode)) Field("steeringMode", Quote(opts.SteeringMode.Trim()));
            if (!string.IsNullOrWhiteSpace(opts.FollowUpMode)) Field("followUpMode", Quote(opts.FollowUpMode.Trim()));
            if (opts.MaxMessages > 0) Field("maxMessages", opts.MaxMessages.ToString());
            Field("maxRetries", Math.Max(0, opts.MaxRetries).ToString());
            if (opts.AutoCompact) Field("autoCompact", "true");

            if (!first) sb.Append(',');
            sb.Append("\"tools\":");
            AppendToolArrayJson(sb, tools);
            sb.Append('}');
            return sb.ToString();
        }

        private static void AppendToolArrayJson(StringBuilder sb, List<PieAgentToolDefinition> tools)
        {
            sb.Append('[');
            if (tools != null)
            {
                var first = true;
                for (var i = 0; i < tools.Count; i++)
                {
                    var t = tools[i];
                    if (t == null) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"name\":").Append(Quote((t.Name ?? "").Trim()));
                    if (!string.IsNullOrEmpty(t.Label)) sb.Append(",\"label\":").Append(Quote(t.Label));
                    sb.Append(",\"description\":").Append(Quote(t.Description ?? ""));
                    sb.Append(",\"parametersJson\":").Append(Quote(string.IsNullOrWhiteSpace(t.ParametersJson) ? "{\"type\":\"object\",\"properties\":{}}" : t.ParametersJson));
                    sb.Append('}');
                }
            }
            sb.Append(']');
        }

        internal static string Quote(string value)
        {
            if (value == null) return "\"\"";
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            for (var i = 0; i < value.Length; i++)
            {
                var ch = value[i];
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20)
                            sb.Append("\\u").Append(((int)ch).ToString("x4"));
                        else
                            sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        [Serializable]
        private class BasicResponsePayload
        {
            public bool ok;
            public string error;
            public string errorCode;
        }

        [Serializable]
        private sealed class CreateResponsePayload : BasicResponsePayload
        {
            public string agentId;
            public bool configured;
            public string provider;
            public string modelId;
        }

        [Serializable]
        private sealed class AbortResponsePayload : BasicResponsePayload
        {
            public int generation;
            public bool isStreaming;
        }

        [Serializable]
        private sealed class ExportMessagesResponsePayload : BasicResponsePayload
        {
            public string agentId;
            public int messageCount;
            public string messagesJson;
        }

        [Serializable]
        private sealed class StateResponsePayload : BasicResponsePayload
        {
            public string agentId;
            public bool isStreaming;
            public int messageCount;
            public int pendingToolCallCount;
            public string provider;
            public string modelId;
            public bool configured;
            public string lastError;
            public int generation;
            public int maxRetries;
            public bool autoCompact;
            public int turnCount;
            public PieAgentUsage totalUsage;
            public string[] toolNames;
        }

        [Serializable]
        internal sealed class RuntimeAgentEventPayload
        {
            public string bridgeId;
            public string agentId;
            public string type;
            public string turnId;
            public int generation;
            public string delta;
            public string assistantText;
            public string outcome;
            public string error;
            public string invocationId;
            public string toolCallId;
            public string toolName;
            public string argsJson;
            public string resultText;
            public bool isError;
            public int messageCount;
            public PieAgentUsage usage;
            public int durationMs;
            public int retriesAttempted;
            public string provider;
            public string modelId;
        }

        [Serializable]
        internal sealed class RuntimeAgentToolInvokePayload
        {
            public string bridgeId;
            public string agentId;
            public string invocationId;
            public string toolCallId;
            public string toolName;
            public string argsJson;
        }
    }
}
