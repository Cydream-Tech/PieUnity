// Editor/PieChatWindow.Events.cs
// JS event dispatch, streaming presentation journal, tool lifecycle, session sync, and metrics/skills handlers.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;

namespace Pie.Editor
{
    public partial class PieChatWindow : EditorWindow
    {
        private void HandleJsEvent(string eventName, string json)
        {
            switch (eventName)
            {
                case "presentation_journal":
                    HandlePresentationJournal(json);
                    return;
                case "timeline_item":
                    HandleCanonicalTimelineItem(json);
                    break;
                case "message_update":
                    NoteStreamActivity();
                    HandleMessageUpdate(json);
                    ScheduleStreamingRepaint();
                    return;
                case "thinking_event":
                    NoteStreamActivity();
                    HandleThinkingEvent(json);
                    break;
                case "message_metrics": HandleMessageMetrics(json); break;
                case "state_event":     HandleStateEvent(json);    break;
                case "tool_start":
                    NoteStreamActivity();
                    HandleToolStart(json);
                    break;
                case "tool_end":
                    NoteStreamActivity();
                    HandleToolEnd(json);
                    break;
                case "turn_end":        HandleTurnEnd(json);        break;
                case "session_sync":
                    HandleSessionSync(json);
                    TryDispatchPendingAutoResend();
                    break;
                case "session_rewound":
                    _presentationJournal.Clear();
                    _presentationBubbles.Clear();
                    _activePresentationItemId = "";
                    _statusText = $"Rewound ({ExtractJsonInt(json, "messageCount")} msgs kept)";
                    break;
                case "session_forked":
                    _statusText = "Forked";
                    _statusText = "Forked from turn";
                    break;
                case "sessions_list":   HandleSessionsList(json);   break;
                case "skills_list":     HandleSkillsList(json);     break;
                case "config_applied":  HandleConfigApplied(json);  break;
                case "error":           HandleError(json);          break;
                case "agent_end":
                    RetirePresentation(_activePresentationItemId);
                    RemoveUnboundAssistantPlaceholder();
                    _isStreaming = false;
                    _sawStreamOutputThisTurn = false;
                    _streamStartedAt = 0;
                    _lastStreamActivityAt = 0;
                    _statusText = "Idle";
                    TryDequeueNextMessage();
                    break;
            }
            ScheduleRepaint();
        }

        private void HandleConfigApplied(string json)
        {
            _configAppliedVersion += 1;
            var payload = JsonUtility.FromJson<ConfigAppliedPayload>(json ?? "{}") ?? new ConfigAppliedPayload();
            if (!string.IsNullOrEmpty(payload.provider))
            {
                _provider = payload.provider;
                EditorPrefs.SetString(PREF_PROVIDER, _provider);
            }
            if (!string.IsNullOrEmpty(payload.model))
            {
                _model = payload.model;
                EditorPrefs.SetString(PREF_MODEL, _model);
            }
            if (payload.baseUrl != null)
            {
                _baseUrl = payload.baseUrl;
                EditorPrefs.SetString(PREF_BASE_URL, _baseUrl);
            }
            if (!string.IsNullOrEmpty(payload.apiProtocol))
            {
                _apiProtocol = payload.apiProtocol;
                EditorPrefs.SetString(PREF_API_PROTOCOL, _apiProtocol);
            }
            if (!string.IsNullOrEmpty(payload.thinkingLevel))
            {
                _thinkingLevel = payload.thinkingLevel;
                EditorPrefs.SetString(PREF_THINKING_LEVEL, _thinkingLevel);
            }
            _verboseLogs = payload.verboseLogs;
            _statusText = "Config applied";
        }

        private static int EstimateTextTokens(string text)
        {
            var normalized = (text ?? "").Trim();
            if (string.IsNullOrEmpty(normalized))
                return 0;
            return Math.Max(1, Mathf.CeilToInt(normalized.Length / 4f));
        }

        private static string FormatTokenCount(int count)
        {
            if (count < 1000)
                return count.ToString();
            if (count < 10000)
                return (count / 1000f).ToString("0.0") + "k";
            if (count < 1000000)
                return Mathf.RoundToInt(count / 1000f) + "k";
            return (count / 1000000f).ToString("0.0") + "M";
        }

        private static string FormatSessionTimestamp(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";

            if (!DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
                return raw;

            var local = parsed.ToLocalTime();
            var now = DateTime.Now;
            if (local.Year == now.Year)
                return local.ToString("MM-dd HH:mm");
            return local.ToString("yyyy-MM-dd HH:mm");
        }

        private void HandleMessageUpdate(string json)
        {
            try
            {
                var last = _messages.Count > 0 ? _messages[_messages.Count - 1] : null;

                // Only reuse an active, unsynced assistant placeholder; never
                // overwrite a completed canonical assistant bubble (e.g. local
                // command output emitted right after /compact or /resume sync).
                if (last == null || last.Role != "assistant" || !last.IsRunning || _messages.Count <= _syncedBubbleCount)
                {
                    AddMessage("assistant", "");
                    last = _messages[_messages.Count - 1];
                }

                if (json.Contains("\"type\":\"text_full\""))
                {
                    var text = ExtractJsonString(json, "text");
                    if (text != null) last.Content = text;
                    last.IsRunning = true;
                }
                else if (json.Contains("\"type\":\"text_delta\""))
                {
                    var delta = ExtractJsonString(json, "delta");
                    if (delta != null)
                    {
                        last.Content = (last.Content == "…" ? "" : last.Content) + delta;
                    }
                    last.IsRunning = true;
                }

                _statusText = "Streaming response...";
                ScrollToBottomSoon();
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"HandleMessageUpdate error: {ex.Message}");
            }
        }

        private void HandlePresentationJournal(string json)
        {
            try
            {
                var frame = JsonUtility.FromJson<PiePresentationFrame>(json ?? "{}");
                var applied = _presentationJournal.Apply(frame, _activeSessionId);
                if (applied.resyncRequired)
                {
                    // itemId embeds the client-controlled clientTurnId; serialize it
                    // instead of interpolating so quotes/backslashes cannot corrupt
                    // the payload (mirrors PieRunner's identical path).
                    _bridge?.SendToJs("resync_presentation", JsonUtility.ToJson(new ResyncPresentationPayload { itemId = frame.itemId, lastSeq = frame.seq - 1 }));
                    return;
                }
                if (!applied.accepted || applied.item == null) return;
                NoteStreamActivity();
                var item = applied.item;
                var bubble = GetPresentationBubble(item.itemId);
                if (!applied.terminal) _activePresentationItemId = item.itemId;
                bubble.ClientTurnId = item.clientTurnId;
                bubble.Content = item.text ?? "";
                bubble.IsRunning = !applied.terminal;
                if (!applied.terminal) _statusText = "Streaming response...";
                ScheduleStreamingRepaint();
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"HandlePresentationJournal error: {ex.Message}");
            }
        }

        private void HandleCanonicalTimelineItem(string json)
        {
            try
            {
                var item = JsonUtility.FromJson<PieTimelineItem>(json ?? "{}");
                if (item == null || item.kind != "assistant" || item.status == "running"
                    || string.IsNullOrEmpty(item.itemId) || _presentationJournal.IsTerminal(item.itemId)) return;
                NoteStreamActivity();
                var bubble = GetPresentationBubble(item.itemId);
                var finalText = item.text ?? "";
                var needsRepair = _presentationJournal.NeedsTerminalText(item.itemId, finalText, item.isTruncated);
                if (item.isTruncated && bubble.Content.Length > finalText.Length
                    && bubble.Content.StartsWith(finalText, StringComparison.Ordinal))
                    finalText = bubble.Content;
                bubble.ClientTurnId = item.clientTurnId ?? "";
                bubble.Content = finalText;
                bubble.IsError = item.isError;
                bubble.IsRunning = false;
                RetirePresentation(item.itemId, item.status, needsRepair);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"HandleCanonicalTimelineItem error: {ex.Message}");
            }
        }

        private ChatMessage GetPresentationBubble(string itemId)
        {
            if (_presentationBubbles.TryGetValue(itemId, out var existing)) return existing;
            ChatMessage bubble = null;
            if (_messages.Count > 0)
            {
                var candidate = _messages[_messages.Count - 1];
                if (candidate.Role == "assistant" && candidate.IsRunning
                    && string.IsNullOrEmpty(candidate.PresentationItemId)
                    && (candidate.Content == "…" || string.IsNullOrEmpty(candidate.Content)))
                    bubble = candidate;
            }
            if (bubble == null)
            {
                AddMessage("assistant", "");
                bubble = _messages[_messages.Count - 1];
            }
            bubble.PresentationItemId = itemId;
            _presentationBubbles[itemId] = bubble;
            return bubble;
        }

        private void RetirePresentation(string itemId, string status = "succeeded", bool allowTerminalCommit = false)
        {
            if (string.IsNullOrEmpty(itemId)) return;
            _presentationJournal.Retire(itemId, status, allowTerminalCommit);
            if (_presentationBubbles.TryGetValue(itemId, out var bubble)) bubble.IsRunning = false;
            if (_activePresentationItemId == itemId) _activePresentationItemId = "";
        }

        private void HandleStateEvent(string json)
        {
            var stateName = ExtractJsonString(json, "name") ?? "state";
            var detail = ExtractJsonString(json, "detail") ?? "";

            switch (stateName)
            {
                case "agent_start":
                    _isStreaming = true;
                    _statusText = "Agent started";
                    break;
                case "turn_start":
                    _isStreaming = true;
                    _statusText = "Turn started";
                    break;
                case "message_start":
                    _isStreaming = true;
                    _statusText = string.IsNullOrEmpty(detail) ? "Composing message..." : detail;
                    break;
                case "message_update":
                    _isStreaming = true;
                    _statusText = string.IsNullOrEmpty(detail) ? "Streaming response..." : $"Streaming response... {detail}";
                    break;
                case "message_end":
                    _statusText = "Message completed";
                    break;
                case "turn_end":
                    _isStreaming = false;
                    _statusText = string.IsNullOrEmpty(detail) ? "Turn completed" : detail;
                    break;
                case "agent_end":
                    RetirePresentation(_activePresentationItemId);
                    RemoveUnboundAssistantPlaceholder();
                    _isStreaming = false;
                    _statusText = "Idle";
                    TryDequeueNextMessage();
                    break;
                default:
                    if (!string.IsNullOrEmpty(detail))
                        _statusText = detail;
                    break;
            }

            ScheduleRepaint();
        }

        private void HandleThinkingEvent(string json)
        {
            var type = ExtractJsonString(json, "type") ?? "delta";
            var delta = ExtractJsonString(json, "delta") ?? "";
            var text = ExtractJsonString(json, "text") ?? "";

            if (type == "start")
            {
                _messages.Add(new ChatMessage("thinking", "")
                {
                    IsCompact = true,
                    IsRunning = true,
                });
                ScrollToBottomSoon();
                return;
            }

            var thinkingMessage = FindLatestThinkingMessage();
            if (thinkingMessage == null)
            {
                thinkingMessage = new ChatMessage("thinking", "")
                {
                    IsCompact = true,
                    IsRunning = true,
                };
                _messages.Add(thinkingMessage);
            }

            if (type == "delta")
            {
                thinkingMessage.Content += delta;
            }
            else if (type == "end")
            {
                thinkingMessage.Content = string.IsNullOrEmpty(text) ? thinkingMessage.Content : text;
                thinkingMessage.IsRunning = false;
            }

            ScrollToBottomSoon();
        }

        private void HandleToolStart(string json)
        {
            var toolName = ExtractJsonString(json, "name") ?? "tool";
            var callId = ExtractJsonString(json, "callId");
            var argsJson = ExtractJsonString(json, "argsJson");
            _statusText = $"Using {toolName}...";
            _messages.Add(new ChatMessage("tool", "running...")
            {
                ToolName = toolName,
                ToolCallId = callId,
                Title = toolName,
                ArgsText = argsJson,
                ArgsSummary = BuildArgsSummary(argsJson),
                Summary = "Waiting for result...",
                IsCompact = true,
                IsRunning = true,
            });
            ScrollToBottomSoon();
        }

        private void HandleToolEnd(string json)
        {
            var toolName = ExtractJsonString(json, "name") ?? "tool";
            var callId = ExtractJsonString(json, "callId");
            var isError = ExtractJsonBool(json, "isError");
            var error = ExtractJsonString(json, "error");
            var argsJson = ExtractJsonString(json, "argsJson");
            var effectiveArgsJson = ExtractJsonString(json, "effectiveArgsJson");
            var resultText = ExtractJsonString(json, "resultText");
            var resultJson = ExtractJsonString(json, "resultJson");
            var detailsJson = ExtractJsonString(json, "detailsJson");
            var toolMessage = FindLatestToolMessage(toolName, callId);
            if (toolMessage == null)
            {
                toolMessage = new ChatMessage("tool", "");
                toolMessage.ToolName = toolName;
                toolMessage.ToolCallId = callId;
                toolMessage.Title = toolName;
                toolMessage.IsCompact = true;
                toolMessage.IsExpanded = false;
                _messages.Add(toolMessage);
            }

            toolMessage.IsRunning = false;
            var extractedImage = TryExtractToolImagePath(toolName, argsJson, resultText);
            if (!string.IsNullOrEmpty(extractedImage))
                toolMessage.ImagePath = extractedImage;
            if (HasMeaningfulArgs(argsJson))
            {
                toolMessage.ArgsText = argsJson;
                toolMessage.ArgsSummary = BuildArgsSummary(argsJson);
            }
            if (HasMeaningfulArgs(effectiveArgsJson))
            {
                toolMessage.ArgsText = effectiveArgsJson;
                toolMessage.ArgsSummary = BuildArgsSummary(effectiveArgsJson);
            }
            if (!HasMeaningfulArgs(toolMessage.ArgsText))
            {
                var effectiveArgs = BuildEffectiveArgsFromDetails(toolName, detailsJson);
                if (!string.IsNullOrEmpty(effectiveArgs))
                {
                    toolMessage.ArgsSummary = effectiveArgs;
                    toolMessage.ArgsText = effectiveArgs.Substring("args: ".Length);
                }
            }
            if (isError || error != null)
            {
                var errorText = !string.IsNullOrEmpty(error)
                    ? error
                    : (!string.IsNullOrEmpty(resultText) ? resultText : "Tool returned an error result.");
                PieDiagnostics.Warning($"[Chat] Tool error: {errorText.Substring(0, System.Math.Min(200, errorText.Length))}");
                toolMessage.IsError = true;
                toolMessage.Summary = SummarizeToolFailure(toolName, errorText);
                toolMessage.Content = BuildToolDetail(toolName, toolMessage.ArgsText, resultText, detailsJson, errorText);
                _statusText = $"Tool failed: {toolName}";
                AddSystemMessage($"⚠ Tool error: {errorText}");
            }
            else
            {
                toolMessage.Summary = SummarizeToolResult(toolName, resultText, detailsJson);
                toolMessage.Content = BuildToolDetail(toolName, toolMessage.ArgsText, resultText, detailsJson, null);
                _statusText = $"Completed {toolName}";
            }
            if (toolName == "manage_todo_list")
                ApplyTodoStateFromToolDetails(detailsJson);
            ScrollToBottomSoon();
        }

        private void RemoveUnboundAssistantPlaceholder()
        {
            if (_messages.Count == 0) return;
            var last = _messages[_messages.Count - 1];
            if (last.Role == "assistant" && last.IsRunning
                && string.IsNullOrEmpty(last.PresentationItemId)
                && (last.Content == "…" || string.IsNullOrEmpty(last.Content)))
                _messages.RemoveAt(_messages.Count - 1);
        }

        private void HandleTurnEnd(string json)
        {
            RetirePresentation(_activePresentationItemId);
            RemoveUnboundAssistantPlaceholder();
            var stopReason = ExtractJsonString(json, "stopReason");

            if (stopReason == null || stopReason == "stop" || stopReason == "error"
                || stopReason == "aborted" || stopReason == "maxTokens")
            {
                _isStreaming = false;
                for (var i = _messages.Count - 1; i >= 0; i--)
                {
                    if (_messages[i].Role == "assistant")
                    {
                        _messages[i].IsRunning = false;
                        break;
                    }
                }
                _statusText = stopReason == "aborted" ? "Aborted" : "Idle";
            }
        }

        private void HandleSessionSync(string json)
        {
            try
            {
                var payload = JsonUtility.FromJson<SessionSyncPayload>(json);
                if (!string.Equals(_activeSessionId, payload.id, StringComparison.Ordinal))
                {
                    _presentationJournal.Clear();
                    _presentationBubbles.Clear();
                    _activePresentationItemId = "";
                }

                // Same session with unchanged message/todo counts carries no
                // transcript delta: local-command turns ("/self-check",
                // "/skills", …) emit bubbles that are intentionally NOT part of
                // the persisted session, yet their finalize path still sends a
                // session_sync. Rebuilding from the payload would wipe those
                // bubbles (and the DevRpc get_messages projection with them).
                // Gated against the LAST SYNCED counts, not the live bubble
                // list: session↔bubble mapping is not 1:1 (thinking bubbles,
                // tool-only shells). Session switches, compaction, resume,
                // rewind, and todo changes all alter the gated fields.
                var payloadTodoCount = payload?.todoState?.Length ?? 0;
                // An attached-but-empty projection (e.g. after a domain reload
                // that preserved the gate fields but not the rendered list)
                // must re-apply even a no-delta sync, or the transcript stays
                // empty forever.
                if (payload != null
                    && !payload.full
                    && _messages.Count > 0
                    && string.Equals(payload.id, _lastSessionSyncId, StringComparison.Ordinal)
                    && payload.messageCount == _lastSessionSyncMessageCount
                    && payloadTodoCount == _lastSessionSyncTodoCount)
                {
                    // A no-delta sync that answers a pending recovery resume must
                    // still consume the in-flight flag: leaving it set lets the
                    // NEXT content sync for the same session be misread as the
                    // recovery answer (forced Idle status + a redundant snapshot
                    // clear). The snapshot itself was already cleared when the
                    // resume was dispatched; only the flag pairing needs care.
                    if (_recoveryResumeInFlight
                        && !string.IsNullOrEmpty(payload.id)
                        && payload.id == _recoveryResumeSessionId)
                    {
                        _recoveryResumeInFlight = false;
                        _recoveryResumeSessionId = "";
                        _statusText = "Idle";
                    }
                    ScheduleRepaint();
                    return;
                }

                // Incremental frame (schemaVersion 2): the payload extends the
                // transcript we already hold instead of replacing it. The base
                // must match the last applied sync for the same session — a
                // mismatch means our view is stale (missed frame, reload) and
                // the producer must resend a full frame. This skips the full
                // JsonUtility→ChatMessage rebuild of the whole history, which
                // measured 34–104ms per turn on the main thread.
                if (payload != null
                    && payload.baseMessageCount > 0
                    && payload.baseMessageCount == _lastSessionSyncMessageCount
                    && string.Equals(payload.id, _lastSessionSyncId, StringComparison.Ordinal)
                    && string.Equals(payload.id, _activeSessionId, StringComparison.Ordinal)
                    && _messages.Count > 0)
                {
                    ApplyIncrementalSessionSync(payload, payloadTodoCount);
                    return;
                }
                if (payload != null && payload.baseMessageCount > 0)
                {
                    // Any remaining incremental frame is not safely applicable:
                    // mismatched base/session AND an empty rendered transcript
                    // must all request a full frame instead of replacing history
                    // with a suffix.
                    RequestSessionResync();
                    return;
                }

                _activeSessionId = payload?.id ?? "";
                _lastSessionSyncId = payload?.id ?? "";
                _lastSessionSyncMessageCount = payload?.messageCount ?? 0;
                _lastSessionSyncTodoCount = payloadTodoCount;
                if (!string.IsNullOrEmpty(_activeSessionId))
                    PieChatSessionRecovery.SetLastKnownActiveSession(_activeSessionId);
                _messages.Clear();
                _presentationBubbles.Clear();
                _todoItems.Clear();

                if (payload?.messages != null)
                    AppendSyncMessages(payload.messages);
                _syncedBubbleCount = _messages.Count;

                if (payload?.todoState != null)
                    _todoItems.AddRange(payload.todoState);

                _isStreaming = false;
                // Only a sync that answers an in-flight recovery resume may
                // consume the snapshot. The abort-finalize sync emitted during
                // beforeAssemblyReload used to match this predicate (its id is
                // assigned to _activeSessionId earlier in this same handler),
                // clearing the snapshot before the reloaded domain could run
                // its recovery restore — leaving the window attached but empty.
                // NOTE: TryRestoreRecoverySnapshot clears the snapshot right
                // after dispatching the resume, so no snapshot check can
                // identify the answer — the flag+id match alone does. The flag
                // is also reset in HandleBeforeAssemblyReload, so a fresh
                // snapshot can never pair with a stale flag (the abort-finalize
                // sync is emitted only after that reset).
                var isRecoverySync = _recoveryResumeInFlight
                    && !string.IsNullOrEmpty(payload?.id)
                    && payload.id == _recoveryResumeSessionId;
                _statusText = payload == null
                    ? "Session synced"
                    : $"Session: {payload.title} ({payload.id})";
                if (isRecoverySync)
                {
                    ClearRecoverySnapshot();
                    _recoveryResumeInFlight = false;
                    _recoveryResumeSessionId = "";
                    _statusText = "Idle";
                }
                if (!string.IsNullOrEmpty(_pendingRecoveryNotice))
                {
                    AddSystemMessage(_pendingRecoveryNotice);
                    _pendingRecoveryNotice = "";
                }
                RefreshSessions();
                ScrollToBottomSoon(true);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieChatWindow] HandleSessionSync: {ex.Message}");
            }
        }

        private void ApplyTodoStateFromToolDetails(string detailsJson)
        {
            if (string.IsNullOrEmpty(detailsJson))
                return;

            try
            {
                var details = JsonUtility.FromJson<TodoToolDetailsPayload>(detailsJson);
                _todoItems.Clear();
                if (details?.todos != null)
                    _todoItems.AddRange(details.todos);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieChatWindow] ApplyTodoStateFromToolDetails: {ex.Message}");
            }
        }

        /// <summary>
        /// Append session-sync messages as ChatMessage bubbles. Shared by the
        /// full rebuild (after _messages.Clear()) and the incremental apply —
        /// one conversion implementation, two entry shapes.
        /// </summary>
        private void AppendSyncMessages(SessionSyncMessage[] messages)
        {
            if (messages == null)
                return;
            var toolResultCallIds = new HashSet<string>();
            foreach (var prior in messages)
            {
                if (prior != null && prior.role == "toolResult" && !string.IsNullOrEmpty(prior.toolCallId))
                    toolResultCallIds.Add(prior.toolCallId);
            }
            foreach (var message in messages)
            {
                var role = string.IsNullOrEmpty(message.role) ? "assistant" : message.role;
                var content = FlattenSessionContent(message);
                var isToolResult = role == "toolResult";
                var argsJson = HasMeaningfulArgs(message.effectiveArgsJson)
                    ? message.effectiveArgsJson : message.argsJson;
                var assistantItemId = role == "assistant" ? message.presentationItemId ?? "" : "";
                if (isToolResult) role = "tool";
                if (role == "user" && !string.IsNullOrEmpty(message.displayContent))
                    content = message.displayContent;
                if (role == "assistant" && string.IsNullOrEmpty(content) && message.stopReason == "toolUse")
                {
                    // Tool-only assistant shells normally render through their
                    // toolResult card. A call that never received a result
                    // (interrupted run, reload) must stay visible.
                    AddInterruptedToolCalls(message, toolResultCallIds);
                    continue;
                }
                if (string.IsNullOrEmpty(content) && !string.IsNullOrEmpty(message.errorMessage))
                    content = $"⚠ {message.errorMessage}";
                if (string.IsNullOrEmpty(content) && !string.IsNullOrEmpty(message.stopReason))
                    content = $"[{message.stopReason}]";
                var syncedBubble = new ChatMessage(role, content ?? "")
                {
                    ClientTurnId = message.clientTurnId ?? "",
                    PresentationItemId = assistantItemId,
                    Title = isToolResult ? message.toolName : "",
                    ToolName = message.toolName,
                    ToolCallId = message.toolCallId,
                    ImagePath = isToolResult ? TryExtractToolImagePath(message.toolName, argsJson ?? "", content ?? "") : null,
                    ArgsText = argsJson ?? "",
                    ArgsSummary = BuildArgsSummary(argsJson ?? ""),
                    Summary = isToolResult
                        ? (message.isError
                            ? SummarizeToolFailure(message.toolName, content)
                            : SummarizeToolResult(message.toolName, content, message.detailsJson ?? ""))
                        : "",
                    IsError = message.isError,
                    InputTokens = message.usage != null ? message.usage.input : (role == "user" ? EstimateTextTokens(content) : 0),
                    OutputTokens = message.usage != null ? message.usage.output : 0,
                    CacheReadTokens = message.usage != null ? message.usage.cacheRead : 0,
                    CacheWriteTokens = message.usage != null ? message.usage.cacheWrite : 0,
                    TotalTokens = message.usage != null ? message.usage.totalTokens : (role == "user" ? EstimateTextTokens(content) : 0),
                    IsEstimatedUsage = message.usage != null && message.usage.estimated,
                };
                _messages.Add(syncedBubble);
                if (!string.IsNullOrEmpty(assistantItemId))
                {
                    _presentationBubbles[assistantItemId] = syncedBubble;
                    _presentationJournal.Retire(assistantItemId);
                }
                if (role == "assistant")
                {
                    // A streamed assistant message can carry text plus tool calls
                    // whose run was interrupted before any result was recorded;
                    // those calls must still be visible after the text card.
                    AddInterruptedToolCalls(message, toolResultCallIds);
                }
            }
        }

        /// <summary>
        /// Apply an incremental (schemaVersion 2) session_sync: replace the
        /// current turn's live-rendered bubbles with the suffix messages and
        /// replace the todo state. The caller has already verified the base
        /// matches our last applied sync for the same session.
        ///
        /// During a turn, streaming events (message_update, tool_start/end,
        /// thinking) render bubbles directly. The suffix contains the same
        /// turn's canonical messages, so those live bubbles must go before
        /// appending — otherwise every tool card and assistant text renders
        /// twice. _syncedBubbleCount is the rendered counterpart of the
        /// producer's verified baseMessageCount: everything before it is
        /// canonical history, and only the unsynchronized live non-system tail
        /// is replaced. Local system notices are preserved across the sync.
        /// A metadata-only empty suffix never deletes that tail.
        /// </summary>
        private void ApplyIncrementalSessionSync(SessionSyncPayload payload, int payloadTodoCount)
        {
            var suffix = payload?.messages;
            if (suffix == null || suffix.Length == 0)
            {
                if (payload?.todoState != null)
                {
                    _todoItems.Clear();
                    _todoItems.AddRange(payload.todoState);
                }
                _lastSessionSyncMessageCount = payload?.messageCount ?? _lastSessionSyncMessageCount;
                _lastSessionSyncTodoCount = payloadTodoCount;
                ScheduleRepaint();
                return;
            }
            if (_syncedBubbleCount < 0 || _syncedBubbleCount > _messages.Count)
            {
                RequestSessionResync();
                return;
            }
            for (var i = _messages.Count - 1; i >= _syncedBubbleCount; i--)
            {
                // System bubbles are host-local notices, not an unsynchronized
                // assistant/tool tail. Keep them instead of deleting warnings
                // and recovery guidance as though they were duplicate history.
                if (_messages[i].Role != "system") _messages.RemoveAt(i);
            }

            AppendSyncMessages(suffix);
            _syncedBubbleCount = _messages.Count;

            if (payload?.todoState != null)
            {
                _todoItems.Clear();
                _todoItems.AddRange(payload.todoState);
            }
            _lastSessionSyncMessageCount = payload?.messageCount ?? _lastSessionSyncMessageCount;
            _lastSessionSyncTodoCount = payloadTodoCount;
            _statusText = $"Session: {payload.title} ({payload.id})";
            RefreshSessions();
            ScrollToBottomSoon();
            ScheduleRepaint();
        }

        /// <summary>Ask the runtime for a full session_sync (incremental base mismatch).</summary>
        private void RequestSessionResync()
        {
            if (_bridge?.IsInitialized != true)
                return;
            _bridge.SendToJs("resync_session", "{}");
        }

        private int CountCompletedTodos()
        {
            var completed = 0;
            foreach (var todo in _todoItems)
            {
                if (string.Equals(todo.status, "completed", StringComparison.OrdinalIgnoreCase))
                    completed++;
            }
            return completed;
        }

        private int CountTodosByStatus(string status)
        {
            var count = 0;
            foreach (var todo in _todoItems)
            {
                var normalizedStatus = string.IsNullOrEmpty(todo.status) ? "not-started" : todo.status;
                if (string.Equals(normalizedStatus, status, StringComparison.OrdinalIgnoreCase))
                    count++;
            }
            return count;
        }

        private TodoStateItem FindFirstTodoByStatus(string status)
        {
            foreach (var todo in _todoItems)
            {
                var normalizedStatus = string.IsNullOrEmpty(todo.status) ? "not-started" : todo.status;
                if (string.Equals(normalizedStatus, status, StringComparison.OrdinalIgnoreCase))
                    return todo;
            }
            return null;
        }

        private void HandleError(string json)
        {
            _isStreaming = false;
            _sawStreamOutputThisTurn = false;
            _streamStartedAt = 0;
            _lastStreamActivityAt = 0;
            _statusText = "Error";
            var msg = ExtractJsonString(json, "message") ?? json;
            PieDiagnostics.Warning($"[PieChatWindow] HandleError: {msg.Substring(0, System.Math.Min(80, msg.Length))}");
            // Replace trailing "…" placeholder (from SendMessage) with the error
            if (_messages.Count > 0 && _messages[_messages.Count - 1].Role == "assistant"
                && _messages[_messages.Count - 1].Content == "…")
                _messages[_messages.Count - 1] = new ChatMessage("assistant", $"⚠ {msg}") { IsRunning = false };
            else
                AddSystemMessage($"⚠ {msg}");
        }

        private void HandleMessageMetrics(string json)
        {
            try
            {
                var payload = JsonUtility.FromJson<MessageMetricsPayload>(json);
                if (payload?.usage == null)
                    return;

                for (var i = _messages.Count - 1; i >= 0; i--)
                {
                    var message = _messages[i];
                    if (message.Role != "assistant")
                        continue;

                    message.InputTokens = payload.usage.input;
                    message.OutputTokens = payload.usage.output;
                    message.CacheReadTokens = payload.usage.cacheRead;
                    message.CacheWriteTokens = payload.usage.cacheWrite;
                    message.TotalTokens = payload.usage.totalTokens;
                    message.IsEstimatedUsage = payload.usage.estimated;
                    break;
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieChatWindow] HandleMessageMetrics: {ex.Message}");
            }
        }

        private void HandleSkillsList(string json)
        {
            try
            {
                var payload = JsonUtility.FromJson<SkillsPayload>(json);
                _skills.Clear();
                if (payload?.skills != null)
                    _skills.AddRange(payload.skills);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieChatWindow] HandleSkillsList: {ex.Message}");
            }
        }
    }
}
