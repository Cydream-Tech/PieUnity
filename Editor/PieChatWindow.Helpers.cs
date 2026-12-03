// Editor/PieChatWindow.Helpers.cs
// Skill editing, settings/session commands, JSON/UI formatting helpers, and domain-reload session recovery.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;

namespace Pie.Editor
{
    public partial class PieChatWindow : EditorWindow
    {
        private void OpenSkillForEdit(SkillInfo skill)
        {
            _isCreatingSkill = false;
            _selectedSkillName = skill.name;
            _selectedSkillPath = skill.path;
            if (!string.IsNullOrEmpty(_selectedSkillPath) && System.IO.File.Exists(_selectedSkillPath))
            {
                _skillEditorContent = System.IO.File.ReadAllText(_selectedSkillPath);
            }
        }

        private void SaveSkillEditor()
        {
            try
            {
                string targetPath = _selectedSkillPath;
                if (_isCreatingSkill)
                {
                    var sanitized = SanitizeSkillName(_newSkillName);
                    if (string.IsNullOrEmpty(sanitized))
                    {
                        AddSystemMessage("⚠ Skill name is required.");
                        return;
                    }

                    var projectRoot = System.IO.Directory.GetParent(Application.dataPath).FullName;
                    var skillsDir = Pie.PieProjectPaths.GetPrimarySkillDirectory(projectRoot);
                    System.IO.Directory.CreateDirectory(skillsDir);
                    targetPath = System.IO.Path.Combine(skillsDir, sanitized + ".md");
                    _selectedSkillName = sanitized;
                    _selectedSkillPath = targetPath;
                }

                if (string.IsNullOrEmpty(targetPath))
                    return;

                System.IO.File.WriteAllText(targetPath, _skillEditorContent ?? "");
                _isCreatingSkill = false;
                _bridge?.SendToJs("reload_skills", "{}");
                RefreshSessions();
            }
            catch (Exception ex)
            {
                AddSystemMessage($"⚠ Failed to save skill: {ex.Message}");
            }
        }

        private void DeleteSelectedSkill()
        {
            try
            {
                if (!string.IsNullOrEmpty(_selectedSkillPath) && System.IO.File.Exists(_selectedSkillPath))
                {
                    System.IO.File.Delete(_selectedSkillPath);
                    _selectedSkillPath = "";
                    _selectedSkillName = "";
                    _skillEditorContent = "";
                    _bridge?.SendToJs("reload_skills", "{}");
                    RefreshSessions();
                }
            }
            catch (Exception ex)
            {
                AddSystemMessage($"⚠ Failed to delete skill: {ex.Message}");
            }
        }

        private string SanitizeSkillName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            var lower = value.Trim().ToLowerInvariant().Replace(" ", "-");
            var sb = new System.Text.StringBuilder();
            foreach (var ch in lower)
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_')
                    sb.Append(ch);
            }
            return sb.ToString();
        }

        private string CreateSkillTemplate(string skillName)
        {
            return $"---\nname: {skillName}\ndescription: Describe what this skill is for.\n---\n\n# {skillName}\n\nDescribe when to use this skill.\n";
        }

        // ─── Settings push ────────────────────────────────────────────────────
        private void PushSettings()
        {
            if (_bridge?.IsInitialized != true) return;

            var json = JsonUtility.ToJson(new SetConfigPayload
            {
                apiKey = _apiKey,
                provider = _provider,
                model = _model,
                baseUrl = _baseUrl,
                apiProtocol = _apiProtocol ?? "auto",
                thinkingLevel = _thinkingLevel ?? "off",
                webSearchMode = _webSearchMode ?? "auto",
                verboseLogs = _verboseLogs,
            });
            _bridge.SendToJs("set_config", json);
        }

        private void SendCommand(string command)
        {
            if (_bridge?.IsInitialized != true) return;
            if (!SendUserMessage(command)) return;
            RefreshSessions();
        }

        /** Returns true when the bridge accepted the payload; the caller
         *  decides follow-ups. Uses the same typed payload as SendMessage so
         *  control characters cannot corrupt the JSON. */
        private bool SendUserMessage(string text)
        {
            if (_bridge?.IsInitialized != true) return false;
            var accepted = _bridge.SendToJs("send_message", JsonUtility.ToJson(new SendMessagePayload { content = text }));
            if (!accepted) AddSystemMessage("⚠ Command was not delivered (bridge rejected it — see Console).");
            return accepted;
        }

        private void SendRecoveryResume(PieChatSessionRecovery.Snapshot snapshot)
        {
            if (_bridge?.IsInitialized != true || snapshot == null || string.IsNullOrEmpty(snapshot.activeSessionId))
                return;

            _recoveryResumeInFlight = true;
            _recoveryResumeSessionId = snapshot.activeSessionId;
            PieDiagnostics.Verbose($"[PieChatWindow] Sending recovery resume_session for {snapshot.activeSessionId}");
            _bridge.SendToJs(
                "resume_session",
                PieChatSessionRecovery.BuildResumeArgsJson(snapshot));
        }

        private void RefreshSessions()
        {
            if (_bridge?.IsInitialized != true) return;
            _sessionListRequestId = Guid.NewGuid().ToString("N");
            _bridge.SendToJs("list_sessions", JsonUtility.ToJson(new SessionsPayload
            {
                requestId = _sessionListRequestId,
            }));
        }

        private void HandleSessionsList(string json)
        {
            var payload = JsonUtility.FromJson<SessionsPayload>(json ?? "{}");
            // A prior refresh or a disposed bridge must not replace the current list.
            if (_bridge?.IsInitialized != true || payload == null ||
                string.IsNullOrEmpty(_sessionListRequestId) || payload.requestId != _sessionListRequestId)
                return;
            if (!string.IsNullOrEmpty(payload.error))
            {
                PieDiagnostics.Warning($"[PieChatWindow] RefreshSessions: {payload.error}");
                return;
            }

            _sessions.Clear();
            foreach (var session in payload.sessions ?? Array.Empty<SessionInfo>())
            {
                if (session != null && !string.IsNullOrEmpty(session.id) && session.messageCount > 0)
                    _sessions.Add(session);
            }
        }

        // ─── Helpers ──────────────────────────────────────────────────────────
        private void AddMessage(string role, string content)
        {
            var message = new ChatMessage(role, content);
            if (role == "user")
            {
                var estimated = EstimateTextTokens(content);
                message.InputTokens = estimated;
                message.TotalTokens = estimated;
                message.IsEstimatedUsage = true;
            }
            _messages.Add(message);
        }

        private void AddSystemMessage(string content) =>
            _messages.Add(new ChatMessage("system", content));

        private ChatMessage FindLatestToolMessage(string toolName, string callId)
        {
            for (var i = _messages.Count - 1; i >= 0; i--)
            {
                var message = _messages[i];
                if (message.Role != "tool" || !message.IsRunning)
                    continue;

                if (!string.IsNullOrEmpty(callId) && message.ToolCallId == callId)
                    return message;

                if (message.ToolName == toolName)
                    return message;
            }
            return null;
        }

        private bool HasMeaningfulArgs(string argsJson)
        {
            if (string.IsNullOrEmpty(argsJson))
                return false;

            var trimmed = argsJson.Trim();
            return trimmed != "{}" && trimmed != "{ }" && trimmed != "null";
        }

        private ChatMessage FindLatestThinkingMessage()
        {
            for (var i = _messages.Count - 1; i >= 0; i--)
            {
                var message = _messages[i];
                if (message.Role == "thinking" && message.IsRunning)
                    return message;
            }
            return null;
        }

        private string SummarizeToolResult(string toolName, string resultText, string detailsJson)
        {
            return PieChatToolSummaryFormatter.SummarizeToolResult(toolName, resultText, detailsJson);
        }

        private string SummarizeToolFailure(string toolName, string errorText)
        {
            return PieChatToolSummaryFormatter.SummarizeToolFailure(toolName, errorText);
        }

        private string BuildArgsSummary(string argsJson)
        {
            return PieChatToolSummaryFormatter.BuildArgsSummary(argsJson);
        }

        private string BuildEffectiveArgsFromDetails(string toolName, string detailsJson)
        {
            return PieChatToolSummaryFormatter.BuildEffectiveArgsFromDetails(toolName, detailsJson);
        }

        private string BuildToolDetail(string toolName, string argsJson, string resultText, string detailsJson, string error)
        {
            var status = !string.IsNullOrEmpty(error) ? "error" : "done";
            var summary = !string.IsNullOrEmpty(error)
                ? SummarizeToolFailure(toolName, error)
                : SummarizeToolResult(toolName, resultText, detailsJson);
            var sections = new System.Collections.Generic.List<string>
            {
                $"tool: {toolName}",
                $"status: {status}",
                $"summary: {summary}",
            };

            if (!string.IsNullOrEmpty(argsJson))
                sections.Add($"args:\n{FormatStructuredText(argsJson)}");

            if (!string.IsNullOrEmpty(resultText))
                sections.Add($"result:\n{FormatStructuredText(resultText)}");

            if (!string.IsNullOrEmpty(detailsJson))
                sections.Add($"details:\n{FormatStructuredText(detailsJson)}");

            if (!string.IsNullOrEmpty(error))
                sections.Add($"error:\n{FormatStructuredText(error)}");

            return string.Join("\n\n", sections);
        }

        private string FormatStructuredText(string text)
        {
            var safeText = (text ?? "").Trim();
            if (string.IsNullOrEmpty(safeText))
                return "(no result)";

            var prettyJson = TryPrettyPrintJson(safeText);
            if (!string.IsNullOrEmpty(prettyJson))
                return prettyJson;

            return safeText.Replace("\r", "");
        }

        private string TryPrettyPrintJson(string text)
        {
            var trimmed = (text ?? "").Trim();
            if (trimmed.Length < 2) return null;

            var first = trimmed[0];
            var last = trimmed[trimmed.Length - 1];
            var looksLikeJson = (first == '{' && last == '}') || (first == '[' && last == ']');
            if (!looksLikeJson) return null;

            var sb = new System.Text.StringBuilder();
            var indent = 0;
            var inString = false;
            for (var i = 0; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                var escaped = i > 0 && trimmed[i - 1] == '\\';

                if (c == '"' && !escaped)
                {
                    inString = !inString;
                    sb.Append(c);
                    continue;
                }

                if (inString)
                {
                    sb.Append(c);
                    continue;
                }

                switch (c)
                {
                    case '{':
                    case '[':
                        sb.Append(c);
                        sb.Append('\n');
                        indent++;
                        AppendIndent(sb, indent);
                        break;
                    case '}':
                    case ']':
                        sb.Append('\n');
                        indent = Mathf.Max(0, indent - 1);
                        AppendIndent(sb, indent);
                        sb.Append(c);
                        break;
                    case ',':
                        sb.Append(c);
                        sb.Append('\n');
                        AppendIndent(sb, indent);
                        break;
                    case ':':
                        sb.Append(": ");
                        break;
                    case ' ':
                    case '\n':
                    case '\t':
                    case '\r':
                        break;
                    default:
                        sb.Append(c);
                        break;
                }
            }

            return sb.ToString();
        }

        private bool ExtractJsonBool(string json, string key)
        {
            var truePattern = $"\"{key}\":true";
            if (json.IndexOf(truePattern, StringComparison.Ordinal) >= 0)
                return true;

            var falsePattern = $"\"{key}\":false";
            if (json.IndexOf(falsePattern, StringComparison.Ordinal) >= 0)
                return false;

            return false;
        }

        private int ExtractJsonInt(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key))
                return -1;

            var pattern = $"\"{key}\":";
            var index = json.IndexOf(pattern, StringComparison.Ordinal);
            if (index < 0)
                return -1;

            index += pattern.Length;
            while (index < json.Length && char.IsWhiteSpace(json[index]))
                index++;

            var start = index;
            while (index < json.Length && char.IsDigit(json[index]))
                index++;

            if (index <= start)
                return -1;

            return int.TryParse(json.Substring(start, index - start), out var value) ? value : -1;
        }

        private int ExtractJsonArrayCount(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key))
                return -1;

            var pattern = $"\"{key}\":";
            var index = json.IndexOf(pattern, StringComparison.Ordinal);
            if (index < 0)
                return -1;

            index += pattern.Length;
            while (index < json.Length && char.IsWhiteSpace(json[index]))
                index++;
            if (index >= json.Length || json[index] != '[')
                return -1;

            index++;
            var depth = 0;
            var inString = false;
            var escape = false;
            var count = 0;
            var hasValue = false;
            for (; index < json.Length; index++)
            {
                var ch = json[index];
                if (inString)
                {
                    if (escape) escape = false;
                    else if (ch == '\\') escape = true;
                    else if (ch == '"') inString = false;
                    continue;
                }
                if (ch == '"')
                {
                    inString = true;
                    hasValue = true;
                    continue;
                }
                if (ch == '[' || ch == '{')
                {
                    depth++;
                    hasValue = true;
                    continue;
                }
                if (ch == ']' && depth == 0)
                    return hasValue ? count + 1 : 0;
                if (ch == ']' || ch == '}')
                {
                    depth--;
                    continue;
                }
                if (ch == ',' && depth == 0)
                {
                    count++;
                    hasValue = false;
                    continue;
                }
                if (!char.IsWhiteSpace(ch))
                    hasValue = true;
            }
            return -1;
        }

        private void AppendIndent(System.Text.StringBuilder sb, int indent)
        {
            for (var i = 0; i < indent; i++)
                sb.Append("  ");
        }

        private void DrawSelectableText(string text, GUIStyle style)
        {
            var safeText = text ?? "";
            var width = Mathf.Max(120f, position.width - 72f);
            var height = EstimateSelectableTextHeight(safeText, style, width);
            EditorGUILayout.SelectableLabel(safeText, style, GUILayout.MinHeight(height), GUILayout.ExpandWidth(true));
        }

        private float EstimateSelectableTextHeight(string text, GUIStyle style, float width)
        {
            return Mathf.Max(EditorGUIUtility.singleLineHeight,
                style.CalcHeight(new GUIContent(text ?? ""), Mathf.Max(40f, width)));
        }

        private void ScrollToBottomSoon()
        {
            ScrollToBottomSoon(false);
        }

        private void ScrollToBottomSoon(bool force)
        {
            if (!force && !_followLatest) return;
            if (_scrollToLatestScheduled) return;

            _scrollToLatestScheduled = true;
            var scheduleVersion = ++_scrollScheduleVersion;
            EditorApplication.delayCall += () =>
            {
                _scrollToLatestScheduled = false;
                if (scheduleVersion != _scrollScheduleVersion) return;
                if (!force && !_followLatest) return;
                if (force)
                    _followLatest = true;
                _chatScrollPos.y = float.MaxValue;
                Repaint();
            };
        }

        private void JumpToLatest()
        {
            _followLatest = true;
            _scrollToLatestScheduled = false;
            _scrollScheduleVersion++;
            _chatScrollPos.y = float.MaxValue;
            Repaint();
        }

        private string GetSpinnerFrame()
        {
            var frames = new[] { "◐", "◓", "◑", "◒" };
            var index = (int)(EditorApplication.timeSinceStartup * 8.0) % frames.Length;
            return frames[index];
        }

        private string ExtractJsonString(string json, string key)
        {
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

        private void SaveRecoverySnapshot()
        {
            try
            {
                var wasInterrupted = HasInFlightAssistantWork();
                var activeSessionId = !string.IsNullOrEmpty(_activeSessionId)
                    ? _activeSessionId
                    : PieChatSessionRecovery.GetLastKnownActiveSession();
                var latestUserText = IsRestorableInputText(_lastSubmittedInputText)
                    ? _lastSubmittedInputText
                    : (GetLatestUserMessage() ?? "");
                PieChatSessionRecovery.Save(
                    activeSessionId,
                    wasInterrupted,
                    latestUserText,
                    _inputText,
                    _provider,
                    _model,
                    _baseUrl,
                    DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieChatWindow] SaveRecoverySnapshot: {ex.Message}");
            }
        }

        private void SaveRecoverySnapshotIfNeeded()
        {
            if (!HasRecoverableContext())
            {
                return;
            }

            SaveRecoverySnapshot();
            var snapshot = PieChatSessionRecovery.Read();
            PieDiagnostics.Verbose($"[PieChatWindow] SaveRecoverySnapshotIfNeeded: saved session={snapshot.activeSessionId} streaming={snapshot.wasStreaming}");
        }

        private void ScheduleRecoveryRestore(double delaySeconds)
        {
            if (!HasRecoverySnapshot())
                return;

            var target = EditorApplication.timeSinceStartup + Math.Max(0d, delaySeconds);
            if (_recoveryRestoreScheduled)
                return;

            _recoveryRestoreScheduled = true;
            _recoveryRestoreNotBeforeAt = target;
        }

        private void TryRunScheduledRecoveryRestore(bool ignoreDelay)
        {
            if (!_recoveryRestoreScheduled)
                return;

            if (!HasRecoverySnapshot())
            {
                _recoveryRestoreScheduled = false;
                _recoveryRestoreNotBeforeAt = -1;
                return;
            }

            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                return;

            if (_bridge?.IsInitialized != true)
                return;

            if (!_autoResume)
                return;

            if (_isStreaming || _pendingInteraction != null)
                return;

            if (!ignoreDelay && _recoveryRestoreNotBeforeAt > 0 && EditorApplication.timeSinceStartup < _recoveryRestoreNotBeforeAt)
                return;

            _recoveryRestoreScheduled = false;
            _recoveryRestoreNotBeforeAt = -1;
            TryRestoreRecoverySnapshot();
        }

        private bool HasRecoverableContext()
        {
            if (!string.IsNullOrEmpty(_activeSessionId))
                return true;

            if (_isStreaming)
                return true;

            if (!string.IsNullOrWhiteSpace(_inputText))
                return true;

            return _messages != null && _messages.Count > 0;
        }

        private bool HasInFlightAssistantWork()
        {
            if (_isStreaming)
                return true;

            if (_messages == null)
                return false;

            for (var i = 0; i < _messages.Count; i++)
            {
                if (_messages[i] != null && _messages[i].IsRunning)
                    return true;
            }

            return false;
        }

        private void TryDispatchPendingAutoResend()
        {
            if (!_autoResendArmed || string.IsNullOrEmpty(_pendingAutoResendText))
                return;
            if (_bridge?.IsInitialized != true || _isStreaming)
                return;
            // Only dispatch once the session we armed for is the active one:
            // an early or foreign session_sync must not trigger the resend
            // while the target session is still being restored.
            if (!string.IsNullOrEmpty(_pendingAutoResendSessionId)
                && _pendingAutoResendSessionId != _activeSessionId)
                return;

            // One automatic resend per session: repeated reloads during the
            // resent turn fall back to restoring the input box instead of
            // looping.
            var alreadyResent = PieChatSessionRecovery.GetAutoResendSessionId();
            var sessionId = PieChatSessionRecovery.GetLastKnownActiveSession();
            if (!string.IsNullOrEmpty(alreadyResent) && alreadyResent == sessionId)
            {
                _inputText = _pendingAutoResendText;
                _pendingAutoResendText = null;
                _autoResendArmed = false;
                _pendingRecoveryNotice = "Interrupted turn restored to the input box (auto-resend already used for this session).";
                AddSystemMessage(_pendingRecoveryNotice);
                _pendingRecoveryNotice = "";
                return;
            }

            var text = _pendingAutoResendText;
            _pendingAutoResendText = null;
            _autoResendArmed = false;
            _pendingAutoResendSessionId = null;
            AddSystemMessage($"↻ Auto-resending interrupted prompt: {TruncateForSystem(text)}");
            if (!SendUserMessage(text))
            {
                // A rejected payload never consumed the one automatic resend.
                // Restore the only remaining copy and let the user retry rather
                // than marking the session as resent or looping on a down bridge.
                _inputText = text;
                AddSystemMessage("Interrupted prompt restored to the input box because auto-resend was not delivered.");
                return;
            }
            if (!string.IsNullOrEmpty(sessionId))
                PieChatSessionRecovery.SetAutoResendSessionId(sessionId);
            RefreshSessions();
        }

        private static string TruncateForSystem(string value)
        {
            var text = value ?? "";
            return text.Length <= 120 ? text : text.Substring(0, 120) + "…";
        }

        private void TryRestoreRecoverySnapshot()
        {
            try
            {
                if (!HasRecoverySnapshot())
                    return;

                if (_bridge?.IsInitialized != true)
                    return;

                var snapshot = ReadRecoverySnapshot();
                if (snapshot.savedAtTicksUtc <= 0)
                {
                    ClearRecoverySnapshot();
                    return;
                }

                var age = new TimeSpan(Math.Max(0, DateTime.UtcNow.Ticks - snapshot.savedAtTicksUtc));
                if (age > TimeSpan.FromMinutes(30))
                {
                    ClearRecoverySnapshot();
                    return;
                }

                if (string.IsNullOrEmpty(snapshot.activeSessionId))
                    snapshot.activeSessionId = PieChatSessionRecovery.GetLastKnownActiveSession();

                if (snapshot.wasStreaming)
                {
                    var restoredInput = IsRestorableInputText(snapshot.draftInputText)
                        ? snapshot.draftInputText
                        : (IsRestorableInputText(snapshot.lastUserMessageText) ? snapshot.lastUserMessageText : "");
                    var autoResendAlreadyUsed = !string.IsNullOrEmpty(snapshot.activeSessionId)
                        && PieChatSessionRecovery.GetAutoResendSessionId() == snapshot.activeSessionId;
                    if (!string.IsNullOrEmpty(restoredInput) && _autoResendInterrupted && !autoResendAlreadyUsed)
                    {
                        // Defer dispatching until the session restore finishes
                        // (the next session_sync), so the resent prompt lands in
                        // the restored session instead of a fresh one.
                        _pendingAutoResendText = restoredInput;
                        _autoResendArmed = true;
                        _pendingAutoResendSessionId = snapshot.activeSessionId;
                        _pendingRecoveryNotice = "Previous response was interrupted by C# compilation; the prompt will be resent automatically once the session is restored.";
                    }
                    else if (!string.IsNullOrEmpty(restoredInput))
                    {
                        _inputText = restoredInput;
                        _pendingRecoveryNotice = autoResendAlreadyUsed
                            ? "Previous response was interrupted by C# compilation. The prompt was restored to the input box (auto-resend already used for this session)."
                            : "Previous response was interrupted by C# compilation. The last prompt has been restored to the input box.";
                    }
                    else
                    {
                        _pendingRecoveryNotice = "Previous response was interrupted by C# compilation.";
                    }
                }
                else if (IsRestorableInputText(snapshot.draftInputText))
                {
                    _inputText = snapshot.draftInputText;
                    _pendingRecoveryNotice = "Draft input restored after C# compilation.";
                }

                if (string.IsNullOrEmpty(snapshot.activeSessionId))
                {
                    if (!string.IsNullOrEmpty(_pendingRecoveryNotice))
                    {
                        AddSystemMessage(_pendingRecoveryNotice);
                        _pendingRecoveryNotice = "";
                    }
                    ClearRecoverySnapshot();
                    _statusText = "Idle";
                    return;
                }

                _statusText = "Restoring session...";
                SendRecoveryResume(snapshot);
                ClearRecoverySnapshot();
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieChatWindow] TryRestoreRecoverySnapshot: {ex.Message}");
            }
        }

        private PieChatSessionRecovery.Snapshot ReadRecoverySnapshot() => PieChatSessionRecovery.Read();

        private void ClearRecoverySnapshot() => PieChatSessionRecovery.Clear();

        private bool HasRecoverySnapshot() => PieChatSessionRecovery.HasSnapshot();

        private bool IsRestorableInputText(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            var trimmed = value.Trim();
            return !trimmed.StartsWith("/", StringComparison.Ordinal);
        }

        private string GetLatestUserMessage()
        {
            for (var i = _messages.Count - 1; i >= 0; i--)
            {
                if (_messages[i].Role == "user" && !string.IsNullOrWhiteSpace(_messages[i].Content))
                    return _messages[i].Content;
            }

            return "";
        }

        private void AddInterruptedToolCalls(SessionSyncMessage message, HashSet<string> toolResultCallIds)
        {
            if (message?.content == null) return;
            foreach (var block in message.content)
            {
                if (block == null || block.type != "toolCall") continue;
                if (!string.IsNullOrEmpty(block.toolCallId) && toolResultCallIds.Contains(block.toolCallId))
                    continue;
                var toolName = string.IsNullOrEmpty(block.toolName) ? "tool" : block.toolName;
                _messages.Add(new ChatMessage("tool", "⚠ Interrupted — the run ended before this tool reported a result.")
                {
                    Title = toolName,
                    ToolName = toolName,
                    ToolCallId = block.toolCallId ?? "",
                    ArgsText = block.argsJson ?? "",
                    ArgsSummary = BuildArgsSummary(block.argsJson ?? ""),
                    Summary = "Interrupted",
                    IsError = true,
                });
            }
        }

        private string FlattenSessionContent(SessionSyncMessage message)
        {
            if (message?.content == null || message.content.Length == 0)
                return "";

            var parts = new List<string>();
            foreach (var block in message.content)
            {
                if (block == null)
                    continue;

                if (block.type == "text" && !string.IsNullOrEmpty(block.text))
                    parts.Add(block.text);
            }

            return string.Join("", parts);
        }
    }
}
