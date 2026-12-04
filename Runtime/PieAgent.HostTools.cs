using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Pie
{
    public sealed partial class PieAgent : IDisposable
    {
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
