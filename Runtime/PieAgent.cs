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
    public sealed partial class PieAgent : IDisposable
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

    }
}
