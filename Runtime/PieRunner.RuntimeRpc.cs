using System;
using UnityEngine;
using System.Collections.Generic;

namespace Pie
{
    public partial class PieRunner : MonoBehaviour
    {
        private static string WithTrailingSeparator(string path)
        {
            return path.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? path
                : path + System.IO.Path.DirectorySeparatorChar;
        }

        public bool Abort()
        {
            CancelConfirmations();
            if (_bridge?.IsInitialized != true) return false;
            return _bridge.SendToJs("abort", "{}");
        }

        public bool Reinitialize(string projectRoot = null)
        {
            CancelConfirmations();
            lock (_confirmationLock) _confirmations.Clear();
            _projectRootOverride = projectRoot ?? "";

            if (_bridge != null)
            {
                _bridge.OnJsEvent -= HandleJsEvent;
                PieBridge.ReleaseShared(_bridge, wasDrivenByCallerUpdate: _callerTickActive);
                _callerTickActive = false;
                _bridge = null;
            }

            ResetRuntimeRpcHistory();
            ActiveSessionId = "";
            CurrentSession = null;
            CurrentStatus = new PieAgentStatus();
            return InitializeBridge();
        }

        private void HandleJsEvent(string eventName, string json)
        {
            _runtimeRpcEventVersion++;
            switch (eventName)
            {
                case "message_update":
                {
                    _runtimeIsStreaming = true;
                    _runtimeStatusText = "Streaming";
                    var text = ExtractJsonString(json, "text");
                    if (text != null)
                    {
                        var previousText = _assistantDeltaText;
                        _lastAssistantText = text;
                        _assistantDeltaText = text;
                        UpsertLatestAssistantMessage(text);
                        OnAssistantMessage?.Invoke(text);
                        if (text.StartsWith(previousText, StringComparison.Ordinal))
                        {
                            var delta = text.Substring(previousText.Length);
                            if (!string.IsNullOrEmpty(delta))
                                OnAssistantDelta?.Invoke(delta);
                        }
                        else
                        {
                            OnAssistantDelta?.Invoke(text);
                        }
                    }
                    break;
                }
                case "tool_start":
                {
                    var name = ExtractJsonString(json, "name") ?? "tool";
                    CompleteRunningRpcMessages(false, false);
                    _assistantDeltaText = "";
                    _runtimeIsStreaming = true;
                    _runtimeStatusText = "Using " + name;
                    AddDevRpcMessage("tool", name, "", "", true, false);
                    OnToolStart?.Invoke(name);
                    break;
                }
                case "tool_end":
                {
                    var name = ExtractJsonString(json, "name") ?? "tool";
                    var error = ExtractJsonString(json, "error");
                    var result = ExtractJsonString(json, "result");
                    CompleteLatestToolMessage(name, error ?? result ?? "", !string.IsNullOrEmpty(error));
                    OnToolEnd?.Invoke(name, error ?? result ?? "");
                    break;
                }
                case "turn_end":
                {
                    var stopReason = ExtractJsonString(json, "stopReason") ?? "";
                    CompleteRunningRpcMessages(stopReason == "error");
                    _assistantDeltaText = "";
                    _runtimeIsStreaming = stopReason == "toolUse";
                    _runtimeStatusText = _runtimeIsStreaming ? "Using tool" : stopReason == "error" ? "Error" : "Idle";
                    OnTurnEndDetailed?.Invoke(stopReason);
                    if (stopReason != "toolUse") OnTurnEnd?.Invoke();
                    break;
                }
                case "state_event":
                {
                    var name = ExtractJsonString(json, "name") ?? "";
                    var detail = ExtractJsonString(json, "detail") ?? name;
                    if (name == "message_start" && detail == "role=assistant")
                        _assistantDeltaText = "";
                    if (name == "agent_start" || name == "turn_start") _runtimeIsStreaming = true;
                    if (!string.IsNullOrWhiteSpace(detail))
                        _runtimeStatusText = detail;
                    break;
                }
                case "skills_list":
                {
                    // Startup/reload skill inventory. Previously this event
                    // had no consumer in player builds; log it once per list
                    // so what the agent actually sees is observable in the
                    // player log (bake drift, hot installs, reloads).
                    var payload = JsonUtility.FromJson<SkillsListPayload>(json ?? "{}") ?? new SkillsListPayload();
                    var names = new List<string>();
                    if (payload.skills != null)
                        foreach (var entry in payload.skills)
                            names.Add(entry == null ? "" : entry.name);
                    PieDiagnostics.Info($"[PieRunner] skills available ({names.Count}): {string.Join(", ", names)}");
                    // Cache the raw list: the JS runtime produced it by
                    // scanning the skill layers through puerts-fs, which makes
                    // it the observable end of the player smoke's JS file
                    // bridge proof (see PiePlayerSmoke).
                    LastSkillsListJson = json ?? "";
                    break;
                }
                case "presentation_journal":
                {
                    var frame = JsonUtility.FromJson<PiePresentationFrame>(json ?? "{}");
                    var applied = _presentationJournal.Apply(frame, ActiveSessionId);
                    if (applied.resyncRequired)
                    {
                        // itemId embeds the client-controlled clientTurnId; serialize
                        // it instead of interpolating so quotes/backslashes cannot
                        // corrupt the payload (see PieChatWindow's identical path).
                        _bridge?.SendToJs("resync_presentation", JsonUtility.ToJson(new ResyncPresentationPayload { itemId = frame.itemId, lastSeq = frame.seq - 1 }));
                        break;
                    }
                    if (applied.accepted)
                    {
                        var text = applied.item.text ?? "";
                        if (applied.terminal)
                        {
                            var previous = FindCurrentTimelineItem(applied.item.itemId)?.text ?? "";
                            CommitCanonicalAssistantText(previous, text);
                            UpsertCurrentTimelineItem(applied.item);
                            OnTimelineItemChanged?.Invoke(applied.item);
                            break;
                        }
                        _lastAssistantText = text;
                        _assistantDeltaText = text;
                        _runtimeIsStreaming = true;
                        _runtimeStatusText = "Streaming";
                        UpsertLatestAssistantMessage(text);
                        OnAssistantMessage?.Invoke(text);
                        if (applied.delta != null)
                        {
                            OnAssistantDelta?.Invoke(applied.delta);
                        }
                        else if (!string.Equals(applied.previousText, text, StringComparison.Ordinal))
                        {
                            if (!string.IsNullOrEmpty(applied.previousText) && text.StartsWith(applied.previousText, StringComparison.Ordinal))
                                OnAssistantDelta?.Invoke(text.Substring(applied.previousText.Length));
                            else if (!string.IsNullOrEmpty(text))
                                OnAssistantDelta?.Invoke(text);
                        }
                        UpsertCurrentTimelineItem(applied.item);
                        OnTimelineItemChanged?.Invoke(applied.item);
                    }
                    break;
                }
                case "timeline_item":
                {
                    var item = JsonUtility.FromJson<PieTimelineItem>(json ?? "{}");
                    if (item != null)
                    {
                        if (item.kind == "assistant" && item.status != "running")
                        {
                            var finalText = item.text ?? "";
                            var previousText = FindCurrentTimelineItem(item.itemId)?.text ?? "";
                            var needsRepair = _presentationJournal.NeedsTerminalText(item.itemId, finalText, item.isTruncated);
                            // A bounded canonical summary must not replace a
                            // complete live answer that already arrived.
                            if (item.isTruncated && previousText.Length > finalText.Length
                                && previousText.StartsWith(finalText, StringComparison.Ordinal))
                                item.text = previousText;
                            if (needsRepair) CommitCanonicalAssistantText(previousText, finalText);
                            _presentationJournal.Retire(item.itemId, item.status, needsRepair);
                        }
                        UpsertCurrentTimelineItem(item);
                        OnTimelineItemChanged?.Invoke(item);
                    }
                    break;
                }
                case "session_binding_result":
                    OnSessionBindingResult?.Invoke(JsonUtility.FromJson<PieSessionBindingResult>(json ?? "{}"));
                    break;
                case "session_sync":
                {
                    var snapshot = JsonUtility.FromJson<PieSessionSnapshot>(json ?? "{}");
                    if (snapshot != null)
                    {
                        if (snapshot.messages == null)
                            snapshot.messages = Array.Empty<PieSessionMessage>();
                        if (snapshot.timelineItems == null)
                            snapshot.timelineItems = Array.Empty<PieTimelineItem>();
                        // Incremental frame (schemaVersion 2): extend the
                        // already-synced history instead of replacing it. The
                        // base must match what we hold for the same session;
                        // otherwise fall through to the full replace below,
                        // which loses the suffix — so a base mismatch asks the
                        // runtime for a full resync instead.
                        var current = CurrentSession;
                        if (snapshot.baseMessageCount > 0
                            && current != null
                            && string.Equals(ActiveSessionId, snapshot.id ?? "", StringComparison.Ordinal)
                            && current.messages != null
                            && current.messages.Length == snapshot.baseMessageCount)
                        {
                            var merged = new PieSessionMessage[current.messages.Length + snapshot.messages.Length];
                            current.messages.CopyTo(merged, 0);
                            snapshot.messages.CopyTo(merged, current.messages.Length);
                            snapshot.messages = merged;
                            snapshot.baseMessageCount = 0;
                            CurrentSession = snapshot;
                            OnSessionChanged?.Invoke(snapshot);
                            break;
                        }
                        if (snapshot.baseMessageCount > 0)
                        {
                            _bridge?.SendToJs("resync_session", "{}");
                            break;
                        }
                        if (!string.IsNullOrEmpty(ActiveSessionId)
                            && !string.Equals(ActiveSessionId, snapshot.id ?? "", StringComparison.Ordinal))
                            ResetRuntimeRpcHistory();
                        CurrentSession = snapshot;
                        ActiveSessionId = snapshot.id ?? "";
                        OnSessionChanged?.Invoke(snapshot);
                    }
                    break;
                }
                case "status_snapshot":
                {
                    var status = JsonUtility.FromJson<PieAgentStatus>(json ?? "{}");
                    if (status != null)
                    {
                        CurrentStatus = status;
                        _runtimeIsStreaming = string.Equals(status.phase, "responding", StringComparison.Ordinal)
                            || string.Equals(status.phase, "running_tool", StringComparison.Ordinal)
                            || string.Equals(status.turnState, "continuing", StringComparison.Ordinal);
                        if (!_runtimeIsStreaming)
                        {
                            CompleteRunningRpcMessages(status.turnState == "failed" && status.lastStopReason != "aborted");
                            _assistantDeltaText = "";
                        }
                        _runtimeStatusText = !string.IsNullOrEmpty(status.activeToolName)
                            ? "Using " + status.activeToolName
                            : status.phase ?? "";
                        OnStatusChanged?.Invoke(status);
                    }
                    break;
                }
                case "runtime_error":
                {
                    var error = JsonUtility.FromJson<PieRuntimeError>(json ?? "{}");
                    if (error != null)
                    {
                        if (!string.IsNullOrEmpty(error.sessionId) && !string.IsNullOrEmpty(ActiveSessionId)
                            && error.sessionId != ActiveSessionId) break;
                        if (error.nonTerminal)
                        {
                            // Keep A busy on overlap; restore idle when a terminal
                            // callback attempted B during session-switch retirement.
                            _restoreRejectedRuntimeSend?.Invoke(error);
                            OnRuntimeError?.Invoke(error);
                            break;
                        }
                        _lastStructuredErrorMessage = error.message ?? "";
                        CompleteRunningRpcMessages(true);
                        _assistantDeltaText = "";
                        _runtimeIsStreaming = false;
                        _runtimeStatusText = "Error";
                        OnRuntimeError?.Invoke(error);
                    }
                    break;
                }
                case "turn_finished":
                {
                    var result = JsonUtility.FromJson<PieTurnResult>(json ?? "{}");
                    if (result != null)
                    {
                        if (!string.IsNullOrEmpty(result.sessionId) && !string.IsNullOrEmpty(ActiveSessionId)
                            && result.sessionId != ActiveSessionId) break;
                        CompleteRunningRpcMessages(result.outcome == "failed");
                        _assistantDeltaText = "";
                        _runtimeIsStreaming = false;
                        _runtimeStatusText = string.Equals(result.outcome, "completed", StringComparison.Ordinal)
                            ? "Idle"
                            : result.outcome ?? "Idle";
                        OnTurnFinished?.Invoke(result);
                    }
                    break;
                }
                case "error":
                {
                    var message = ExtractJsonString(json, "message") ?? json;
                    CompleteRunningRpcMessages(true);
                    _assistantDeltaText = "";
                    _runtimeIsStreaming = false;
                    _runtimeStatusText = "Error";
                    AddDevRpcMessage("system", "error", message ?? "", "", false, true);
                    OnError?.Invoke(message);
                    if (!string.Equals(message, _lastStructuredErrorMessage, StringComparison.Ordinal))
                    {
                        OnRuntimeError?.Invoke(new PieRuntimeError
                        {
                            code = "LEGACY_ERROR",
                            category = "agent",
                            message = message ?? "",
                            retryable = false,
                            sessionId = ActiveSessionId,
                        });
                    }
                    _lastStructuredErrorMessage = "";
                    break;
                }
            }
        }

        public string BuildRuntimeRpcStateJson()
        {
            return JsonUtility.ToJson(new RunnerStatePayload
            {
                isReady = IsReady,
                projectRootOverride = _projectRootOverride ?? "",
                hasSettingsOverride = _settingsOverride != null,
                lastAssistantText = _lastAssistantText ?? "",
                isStreaming = _runtimeIsStreaming,
                isBusy = _runtimeIsStreaming,
                statusText = _runtimeStatusText ?? "",
                messageCount = _devRpcMessages.Count,
                mode = "runtime",
            });
        }

        public string DevRpcChatSend(string argsJson)
        {
            var payload = JsonUtility.FromJson<DevTextPayload>(argsJson ?? "{}") ?? new DevTextPayload();
            if (string.IsNullOrWhiteSpace(payload.text))
                throw new InvalidOperationException("text is required.");
            SendChatMessage(payload.text);
            return BuildRuntimeRpcStateJson();
        }

        public string DevRpcChatGetMessages(string argsJson)
        {
            var payload = JsonUtility.FromJson<DevTextPayload>(argsJson ?? "{}") ?? new DevTextPayload();
            var count = Math.Min(Math.Max(1, payload.limit), _devRpcMessages.Count);
            var items = new DevRpcMessagePayload[count];
            var start = Math.Max(0, _devRpcMessages.Count - count);
            for (var i = 0; i < count; i++)
                items[i] = _devRpcMessages[start + i];
            return JsonUtility.ToJson(new DevRpcMessagesPayload
            {
                messages = items,
            });
        }

        private void CompleteRunningRpcMessages(bool isError, bool includeTools = true)
        {
            foreach (var item in _devRpcMessages)
            {
                if (!item.isRunning || (item.role != "assistant" && (!includeTools || item.role != "tool"))) continue;
                item.isRunning = false;
                item.isError |= isError;
            }
        }

        private void ResetRuntimeRpcHistory()
        {
            _devRpcMessages.Clear();
            _presentationJournal.Clear();
            _timelineItemIndices.Clear();
            _timelineIndexSession = null;
            _lastAssistantText = "";
            _assistantDeltaText = "";
            _lastStructuredErrorMessage = "";
            _runtimeIsStreaming = false;
            _runtimeStatusText = "Idle";
        }

        private void AddDevRpcMessage(string role, string title, string content, string summary, bool isRunning, bool isError)
        {
            _devRpcMessages.Add(new DevRpcMessagePayload
            {
                role = role ?? "",
                title = title ?? "",
                content = content ?? "",
                summary = summary ?? "",
                isRunning = isRunning,
                isError = isError,
            });
            TrimDevRpcMessages();
        }

        private void UpsertLatestAssistantMessage(string text)
        {
            if (_devRpcMessages.Count > 0)
            {
                var last = _devRpcMessages[_devRpcMessages.Count - 1];
                if (last != null && last.isRunning && string.Equals(last.role, "assistant", StringComparison.Ordinal))
                {
                    last.content = text ?? "";
                    last.summary = text ?? "";
                    last.isRunning = _runtimeIsStreaming;
                    last.isError = false;
                    return;
                }
            }

            AddDevRpcMessage("assistant", "", text ?? "", text ?? "", _runtimeIsStreaming, false);
        }

        private void CompleteLatestToolMessage(string toolName, string content, bool isError)
        {
            for (var i = _devRpcMessages.Count - 1; i >= 0; i--)
            {
                var item = _devRpcMessages[i];
                if (item == null || !string.Equals(item.role, "tool", StringComparison.Ordinal))
                    continue;
                if (!string.Equals(item.title, toolName, StringComparison.Ordinal))
                    continue;
                item.content = content ?? "";
                item.summary = content ?? "";
                item.isRunning = false;
                item.isError = isError;
                return;
            }

            AddDevRpcMessage("tool", toolName, content ?? "", content ?? "", false, isError);
        }

        private void TrimDevRpcMessages()
        {
            const int maxMessages = 200;
            if (_devRpcMessages.Count <= maxMessages)
                return;
            _devRpcMessages.RemoveRange(0, _devRpcMessages.Count - maxMessages);
        }

        private PieTimelineItem FindCurrentTimelineItem(string itemId)
        {
            var items = CurrentSession?.timelineItems;
            if (items == null || string.IsNullOrEmpty(itemId)) return null;
            for (var i = items.Length - 1; i >= 0; i--)
            {
                if (items[i] != null && string.Equals(items[i].itemId, itemId, StringComparison.Ordinal))
                    return items[i];
            }
            return null;
        }

        private void CommitCanonicalAssistantText(string previousText, string finalText)
        {
            previousText ??= "";
            finalText ??= "";
            if (string.Equals(previousText, finalText, StringComparison.Ordinal)) return;
            _lastAssistantText = finalText;
            _assistantDeltaText = finalText;
            UpsertLatestAssistantMessage(finalText);
            OnAssistantMessage?.Invoke(finalText);
            var delta = PiePresentationJournal.TerminalDelta(previousText, finalText);
            if (delta != null) OnAssistantDelta?.Invoke(delta);
        }

        private void UpsertCurrentTimelineItem(PieTimelineItem item)
        {
            if (CurrentSession == null || item == null || string.IsNullOrWhiteSpace(item.itemId))
                return;

            var items = CurrentSession.timelineItems ?? Array.Empty<PieTimelineItem>();
            if (!ReferenceEquals(_timelineIndexSession, CurrentSession) || _timelineItemIndices.Count != items.Length)
            {
                _timelineItemIndices.Clear();
                for (var i = 0; i < items.Length; i++)
                {
                    if (items[i] != null) _timelineItemIndices[items[i].itemId] = i;
                }
                _timelineIndexSession = CurrentSession;
            }
            if (_timelineItemIndices.TryGetValue(item.itemId, out var index)
                && index >= 0 && index < items.Length
                && items[index] != null
                && string.Equals(items[index].itemId, item.itemId, StringComparison.Ordinal))
            {
                items[index] = item;
                CurrentSession.timelineItems = items;
                return;
            }
            // A same-length replacement/reorder is invisible to count-based
            // invalidation. Verify by identity before declaring it a new item.
            for (var i = 0; i < items.Length; i++)
            {
                if (items[i] == null || !string.Equals(items[i].itemId, item.itemId, StringComparison.Ordinal)) continue;
                items[i] = item;
                _timelineItemIndices[item.itemId] = i;
                CurrentSession.timelineItems = items;
                return;
            }

            var expanded = new PieTimelineItem[items.Length + 1];
            Array.Copy(items, expanded, items.Length);
            expanded[items.Length] = item;
            CurrentSession.timelineItems = expanded;
            _timelineItemIndices[item.itemId] = expanded.Length - 1;
        }

        [Serializable]
        private sealed class ResumeSessionPayload
        {
            public string requestId;
            public string sessionId;
            public bool recoverInterrupted;
        }

        [Serializable]
        private sealed class ResyncPresentationPayload
        {
            public string itemId;
            public long lastSeq;
        }

        private static string EscapeJsonString(string value)
        {
            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
        }

        private static string ExtractJsonString(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;

            var pattern = $"\"{key}\":\"";
            var start = json.IndexOf(pattern, StringComparison.Ordinal);
            if (start < 0) return null;
            start += pattern.Length;

            var sb = new System.Text.StringBuilder();
            var i = start;
            while (i < json.Length)
            {
                var c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    switch (json[i + 1])
                    {
                        case 'n':  sb.Append('\n'); i += 2; continue;
                        case 'r':  sb.Append('\r'); i += 2; continue;
                        case 't':  sb.Append('\t'); i += 2; continue;
                        case '"':  sb.Append('"');  i += 2; continue;
                        case '\\': sb.Append('\\'); i += 2; continue;
                        default:   sb.Append(json[i + 1]); i += 2; continue;
                    }
                }
                if (c == '"') break;
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }
    }
}
