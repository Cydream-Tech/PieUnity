// Editor/PieChatWindow.Panels.cs
// Top-level GUI layout, toolbar, settings, sessions, skills, todo, interaction, token bar, and logs panels.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;

namespace Pie.Editor
{
    public partial class PieChatWindow : EditorWindow
    {
        // ─── GUI ──────────────────────────────────────────────────────────────
        private void OnGUI()
        {
            DrawToolbar();

            if (_showSettings) DrawSettings();
            if (_showSkills) DrawSkillsPanel();
            if (_showSessions) DrawSessionsPanel();

            if (_showLogs)
            {
                DrawLogs();
            }
            else
            {
                DrawMessages();
                DrawTodoPanel();
                DrawTokenSummaryBar();
                DrawInput();
            }
        }

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

            if (GUILayout.Button("New", EditorStyles.toolbarButton, GUILayout.Width(40)))
            {
                _messages.Clear();
                _isStreaming = false;
                _bridge?.SendToJs("new_session", "{}");
            }

            _showSettings = GUILayout.Toggle(_showSettings, "Settings", EditorStyles.toolbarButton, GUILayout.Width(60));
            _showSkills   = GUILayout.Toggle(_showSkills,   "Skills",   EditorStyles.toolbarButton, GUILayout.Width(50));
            _showSessions = GUILayout.Toggle(_showSessions, "Sessions", EditorStyles.toolbarButton, GUILayout.Width(85));
            _showLogs     = GUILayout.Toggle(_showLogs,     "Logs",     EditorStyles.toolbarButton, GUILayout.Width(40));

            GUILayout.FlexibleSpace();

            // Connection indicator
            if (_bridge?.IsInitialized == true)
            {
                GUILayout.Label("● Ready", new GUIStyle(EditorStyles.miniLabel)
                    { normal = { textColor = new Color(0.2f, 0.8f, 0.2f) } });
            }
            else
            {
                GUILayout.Label("○ Disconnected", new GUIStyle(EditorStyles.miniLabel)
                    { normal = { textColor = new Color(0.9f, 0.3f, 0.3f) } });

                if (GUILayout.Button("Reconnect", EditorStyles.toolbarButton, GUILayout.Width(75)))
                    ConnectBridge();
            }

            if (_isStreaming)
                GUILayout.Label("⏳", EditorStyles.miniLabel, GUILayout.Width(20));

            GUILayout.Space(8);
            var toolbarStatus = FormatToolbarStatusText();
            GUILayout.Label(new GUIContent(toolbarStatus, toolbarStatus), EditorStyles.miniLabel, GUILayout.MinWidth(150), GUILayout.MaxWidth(240));
            _followLatest = GUILayout.Toggle(_followLatest, "Follow", EditorStyles.toolbarButton, GUILayout.Width(55));
            if (!_followLatest && GUILayout.Button("Latest", EditorStyles.toolbarButton, GUILayout.Width(50)))
            {
                JumpToLatest();
            }

            EditorGUILayout.EndHorizontal();
        }

        // JsonUtility can't deserialize dictionaries; parse models.json with a
        // lightweight scan for provider→model pairs instead.
        private void LoadAvailableModels()
        {
            _availableModels.Clear();
            try
            {
                var modelsPath = System.IO.Path.Combine(
                    System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".pie"),
                    "models.json");
                if (!System.IO.File.Exists(modelsPath)) return;
                var json = System.IO.File.ReadAllText(modelsPath);

                // Scan for "profiles": { "providerName": { "models": [ { "id": "x", "name": "y" } ...
                // This is a simple regex-based extraction sufficient for the fixed models.json shape.
                var profileRegex = new System.Text.RegularExpressions.Regex(
                    @"\""([^""]+)\"":\s*\{[^{}]*?\""models\"":\s*\[([^\]]*)\]",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
                // Extract baseUrl + apiKey per profile
                var connRegex = new System.Text.RegularExpressions.Regex(
                    @"\""([^""]+)\"":\s*\{[^{}]*?\""baseUrl\"":\s*\""([^""]*)\""[^{}]*?\""apiKey\"":\s*\""([^""]*)\""",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
                var connByProvider = new Dictionary<string, (string baseUrl, string apiKey)>();
                foreach (System.Text.RegularExpressions.Match connMatch in connRegex.Matches(json))
                {
                    connByProvider[connMatch.Groups[1].Value] = (connMatch.Groups[2].Value, connMatch.Groups[3].Value);
                }
                foreach (System.Text.RegularExpressions.Match profileMatch in profileRegex.Matches(json))
                {
                    var providerName = profileMatch.Groups[1].Value;
                    (string baseUrl, string apiKey) conn = connByProvider.TryGetValue(providerName, out var c) ? c : (baseUrl: "", apiKey: "");
                    var modelsBlock = profileMatch.Groups[2].Value;
                    var modelRegex = new System.Text.RegularExpressions.Regex(
                        @"\""id\"":\s*\""([^""]+)\""(?:[^}]*?\""name\"":\s*\""([^""]*)\"")?",
                        System.Text.RegularExpressions.RegexOptions.Singleline);
                    foreach (System.Text.RegularExpressions.Match modelMatch in modelRegex.Matches(modelsBlock))
                    {
                        var id = modelMatch.Groups[1].Value;
                        var name = modelMatch.Groups[2].Success ? modelMatch.Groups[2].Value : id;
                        if (!string.IsNullOrEmpty(id))
                            _availableModels.Add((providerName, id, $"{providerName}/{id}  ({name})", conn.baseUrl, conn.apiKey));
                    }
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieChatWindow] Failed to load models.json: {ex.Message}");
            }
        }

        private int FindDefaultModelIndex()
        {
            try
            {
                var modelsPath = System.IO.Path.Combine(
                    System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".pie"),
                    "models.json");
                if (!System.IO.File.Exists(modelsPath)) return -1;
                var json = System.IO.File.ReadAllText(modelsPath);
                var defRegex = new System.Text.RegularExpressions.Regex(
                    @"""defaults""\s*:\s*\{[^}]*?""provider""\s*:\s*""([^""]+)""[^}]*?""modelId""\s*:\s*""([^""]+)""",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
                var m = defRegex.Match(json);
                if (!m.Success) return -1;
                var defProvider = m.Groups[1].Value;
                var defModel = m.Groups[2].Value;
                var idx = _availableModels.FindIndex(a => a.provider == defProvider && a.modelId == defModel);
                if (idx >= 0)
                {
                    var sel = _availableModels[idx];
                    _provider = sel.provider;
                    _model = sel.modelId;
                    _baseUrl = sel.baseUrl;
                    _apiKey = sel.apiKey;
                    EditorPrefs.SetString(PREF_PROVIDER, _provider);
                    EditorPrefs.SetString(PREF_MODEL, _model);
                    EditorPrefs.SetString(PREF_BASE_URL, _baseUrl);
                    EditorPrefs.SetString(PREF_API_KEY, _apiKey);
                }
                return idx;
            }
            catch { return -1; }
        }

        private void DrawSettings()
        {
            EditorGUILayout.BeginVertical("box");

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("API Key", GUILayout.Width(60));
            _showApiKey = EditorGUILayout.Toggle(_showApiKey, GUILayout.Width(16));
            var newKey = _showApiKey ? EditorGUILayout.TextField(_apiKey) : EditorGUILayout.PasswordField(_apiKey);
            if (newKey != _apiKey) { _apiKey = newKey; EditorPrefs.SetString(PREF_API_KEY, _apiKey); PushSettings(); }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Provider", GUILayout.Width(52));
            var newProvider = EditorGUILayout.TextField(_provider, GUILayout.MinWidth(60));
            if (newProvider != _provider) { _provider = newProvider; EditorPrefs.SetString(PREF_PROVIDER, _provider); PushSettings(); }
            EditorGUILayout.LabelField("Model", GUILayout.Width(36));
            var newModel = EditorGUILayout.TextField(_model, GUILayout.MinWidth(60));
            if (newModel != _model) { _model = newModel; EditorPrefs.SetString(PREF_MODEL, _model); PushSettings(); }

            var thinkingLabels = new[] { "Off", "Min", "Low", "Med", "High", "XHigh" };
            var thinkingValues = new[] { "off", "minimal", "low", "medium", "high", "xhigh" };
            var thinkingIndex = Math.Max(0, Array.IndexOf(thinkingValues, _thinkingLevel));
            var newThinkingIndex = EditorGUILayout.Popup(thinkingIndex, thinkingLabels, GUILayout.Width(55));
            if (newThinkingIndex != thinkingIndex) { _thinkingLevel = thinkingValues[newThinkingIndex]; EditorPrefs.SetString(PREF_THINKING_LEVEL, _thinkingLevel); PushSettings(); }

            var wsLabels = new[] { "Search:Auto", "Search:On", "Search:Off" };
            var wsValues = new[] { "auto", "responses", "off" };
            var wsIndex = Math.Max(0, Array.IndexOf(wsValues, _webSearchMode));
            var newWsIndex = EditorGUILayout.Popup(wsIndex, wsLabels, GUILayout.Width(85));
            if (newWsIndex != wsIndex) { _webSearchMode = wsValues[newWsIndex]; EditorPrefs.SetString(PREF_WEB_SEARCH_MODE, _webSearchMode); PushSettings(); }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Base URL", GUILayout.Width(60));
            var newBaseUrl = EditorGUILayout.TextField(_baseUrl);
            if (newBaseUrl != _baseUrl) { _baseUrl = newBaseUrl; EditorPrefs.SetString(PREF_BASE_URL, _baseUrl); PushSettings(); }
            var protoLabels = new[] { "Auto (Profile)", "OpenAI Responses", "OpenAI Chat", "Anthropic" };
            var protoValues = new[] { "auto", "openai-responses", "openai-completions", "anthropic-messages" };
            var protoIndex = Math.Max(0, Array.IndexOf(protoValues, _apiProtocol));
            var newProtoIndex = EditorGUILayout.Popup(protoIndex, protoLabels, GUILayout.Width(130));
            if (newProtoIndex != protoIndex) { _apiProtocol = protoValues[newProtoIndex]; EditorPrefs.SetString(PREF_API_PROTOCOL, _apiProtocol); PushSettings(); }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Policy", GUILayout.Width(60));
            var activeRunner = PieRunner.ActiveRunner;
            using (new EditorGUI.DisabledScope(activeRunner != null))
            {
                var policyLabels = new[] { "Allow (YOLO)", "Confirm", "Deny" };
                var policyValues = new[] { "allow", "confirm", "deny" };
                var policyIndex = Math.Max(0, Array.IndexOf(policyValues, _confirmationPolicy));
                var newPolicyIndex = EditorGUILayout.Popup(policyIndex, policyLabels, GUILayout.Width(105));
                if (newPolicyIndex != policyIndex)
                {
                    _confirmationPolicy = policyValues[newPolicyIndex];
                    EditorPrefs.SetString(PREF_CONFIRMATION_POLICY, _confirmationPolicy);
                    PieBridge.EditorConfirmationPolicy = _confirmationPolicy;
                }
            }
            if (activeRunner != null)
            {
                EditorGUILayout.LabelField("(overridden by active PieRunner)", EditorStyles.miniLabel);
            }
            EditorGUILayout.EndHorizontal();

            var newVerboseLogs = EditorGUILayout.ToggleLeft("Verbose Logs", _verboseLogs);
            if (newVerboseLogs != _verboseLogs)
            {
                _verboseLogs = newVerboseLogs;
                EditorPrefs.SetBool(PREF_VERBOSE_LOGS, _verboseLogs);
                PieDiagnostics.CurrentLevel = _verboseLogs ? PieLogLevel.Verbose : PieLogLevel.Info;
                PushSettings();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSessionsPanel()
        {
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Sessions", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("New", GUILayout.Width(50)))
                SendCommand("/new");
            if (GUILayout.Button("Refresh", GUILayout.Width(60)))
                RefreshSessions();
            EditorGUILayout.EndHorizontal();
            var newAutoResume = EditorGUILayout.ToggleLeft("Auto-resume", _autoResume);
            if (newAutoResume != _autoResume)
            {
                _autoResume = newAutoResume;
                EditorPrefs.SetBool(PREF_AUTO_RESUME, _autoResume);
            }
            var newAutoResend = EditorGUILayout.ToggleLeft(
                new GUIContent("Auto-resend interrupted turn", "After a C# reload interrupts a streaming response, automatically resend the last prompt once (opt-in; non-idempotent tools may run again)."),
                _autoResendInterrupted);
            if (newAutoResend != _autoResendInterrupted)
            {
                _autoResendInterrupted = newAutoResend;
                EditorPrefs.SetBool(PREF_AUTO_RESEND, _autoResendInterrupted);
            }
            _sessionsScrollPos = EditorGUILayout.BeginScrollView(_sessionsScrollPos, GUILayout.Height(140));
            if (_sessions.Count == 0)
            {
                EditorGUILayout.LabelField("No sessions found.", EditorStyles.miniLabel);
            }
            else
            {
                var children = new Dictionary<string, List<SessionInfo>>();
                var roots = new List<SessionInfo>();
                foreach (var session in _sessions)
                {
                    if (string.IsNullOrEmpty(session.parentSessionId))
                    {
                        roots.Add(session);
                    }
                    else
                    {
                        if (!children.ContainsKey(session.parentSessionId))
                            children[session.parentSessionId] = new List<SessionInfo>();
                        children[session.parentSessionId].Add(session);
                    }
                }

                roots.Sort((a, b) => string.CompareOrdinal(b.updatedAt, a.updatedAt));
                foreach (var root in roots)
                    DrawSessionNode(root, children, 0);
            }
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        private void DrawSessionNode(SessionInfo session, Dictionary<string, List<SessionInfo>> children, int depth)
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Space(depth * 14f);
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.LabelField($"{session.title} ({session.id})", EditorStyles.miniBoldLabel);
            var messageLabel = session.messageCount == 1 ? "1 message" : $"{session.messageCount} messages";
            EditorGUILayout.LabelField($"{session.modelId} | {messageLabel} | {FormatSessionTimestamp(session.updatedAt)}", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Resume", GUILayout.Width(60)))
                SendCommand($"/resume {session.id}");
            if (GUILayout.Button("Fork", GUILayout.Width(50)))
                SendCommand($"/fork {session.id}");
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
            EditorGUILayout.EndHorizontal();

            if (!children.ContainsKey(session.id)) return;
            children[session.id].Sort((a, b) => string.CompareOrdinal(b.updatedAt, a.updatedAt));
            foreach (var child in children[session.id])
                DrawSessionNode(child, children, depth + 1);
        }

        private void DrawSkillsPanel()
        {
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Skills", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("New", GUILayout.Width(50)))
            {
                _isCreatingSkill = true;
                _selectedSkillPath = "";
                _selectedSkillName = "";
                _newSkillName = "";
                _skillEditorContent = CreateSkillTemplate("new-skill");
            }
            if (GUILayout.Button("Reload", GUILayout.Width(60)))
                _bridge?.SendToJs("reload_skills", "{}");
            EditorGUILayout.EndHorizontal();

            _skillsScrollPos = EditorGUILayout.BeginScrollView(_skillsScrollPos, GUILayout.Height(120));
            if (_skills.Count == 0)
            {
                EditorGUILayout.LabelField("No skills loaded.", EditorStyles.miniLabel);
            }
            else
            {
                foreach (var skill in _skills)
                {
                    EditorGUILayout.BeginVertical("box");
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField($"{skill.name} [{skill.source}]", EditorStyles.miniBoldLabel);
                    GUILayout.FlexibleSpace();
                    if (skill.source == "project" && GUILayout.Button("Edit", GUILayout.Width(45)))
                    {
                        OpenSkillForEdit(skill);
                    }
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.LabelField(skill.description, EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.EndVertical();
                }
            }
            EditorGUILayout.EndScrollView();

            if (_isCreatingSkill || !string.IsNullOrEmpty(_selectedSkillPath))
            {
                DrawSkillEditor();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSkillEditor()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(_isCreatingSkill ? "Create Project Skill" : $"Edit Skill: {_selectedSkillName}", EditorStyles.boldLabel);

            if (_isCreatingSkill)
            {
                _newSkillName = EditorGUILayout.TextField("Skill Name", _newSkillName);
            }
            else
            {
                EditorGUILayout.LabelField("Path", _selectedSkillPath, EditorStyles.miniLabel);
            }

            _skillEditorContent = EditorGUILayout.TextArea(_skillEditorContent, GUILayout.MinHeight(140));

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Save", GUILayout.Width(60)))
            {
                SaveSkillEditor();
            }

            GUI.enabled = !_isCreatingSkill && !string.IsNullOrEmpty(_selectedSkillPath);
            if (GUILayout.Button("Delete", GUILayout.Width(60)))
            {
                DeleteSelectedSkill();
            }
            GUI.enabled = true;

            if (GUILayout.Button("Cancel", GUILayout.Width(60)))
            {
                _isCreatingSkill = false;
                _selectedSkillPath = "";
                _selectedSkillName = "";
                _skillEditorContent = "";
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawMessages()
        {
            if (Event.current.type == EventType.ScrollWheel)
                _followLatest = false;

            _chatScrollPos = EditorGUILayout.BeginScrollView(_chatScrollPos, GUILayout.ExpandHeight(true));

            foreach (var msg in _messages)
                DrawMessage(msg);

            EditorGUILayout.EndScrollView();
        }

        private void DrawTodoPanel()
        {
            if (_todoItems.Count == 0)
                return;

            var completedCount = CountCompletedTodos();
            var inProgressCount = CountTodosByStatus("in-progress");
            var pendingCount = _todoItems.Count - completedCount - inProgressCount;
            var currentTodo = FindFirstTodoByStatus("in-progress") ?? FindFirstTodoByStatus("not-started");

            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.LabelField($"Todo List ({completedCount}/{_todoItems.Count})", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                $"Tracking progress. Active: {inProgressCount}  Pending: {System.Math.Max(0, pendingCount)}",
                EditorStyles.miniLabel);
            if (currentTodo != null)
            {
                var currentStatus = string.Equals(currentTodo.status, "in-progress", StringComparison.OrdinalIgnoreCase)
                    ? "Current"
                    : "Next";
                EditorGUILayout.LabelField(
                    $"{currentStatus}: {currentTodo.id}. {currentTodo.title}",
                    EditorStyles.miniBoldLabel);
                if (!string.IsNullOrWhiteSpace(currentTodo.description))
                    EditorGUILayout.LabelField(currentTodo.description, EditorStyles.wordWrappedMiniLabel);
            }
            GUILayout.Space(2f);
            foreach (var todo in _todoItems)
            {
                var status = string.IsNullOrEmpty(todo.status) ? "not-started" : todo.status;
                var marker = status == "completed" ? "✓" : status == "in-progress" ? "→" : "•";
                EditorGUILayout.LabelField($"{marker} {todo.id}. {todo.title}", EditorStyles.miniBoldLabel);
                if (!string.IsNullOrWhiteSpace(todo.description)
                    && !ReferenceEquals(todo, currentTodo)
                    && string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                    EditorGUILayout.LabelField(todo.description, EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.EndVertical();
            GUILayout.Space(4f);
        }

        private void DrawPendingInteractionPanel()
        {
            if (_pendingInteraction == null || _pendingInteraction.completed)
                return;

            var request = _pendingInteraction.request;
            if (request == null)
                return;

            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.LabelField("Waiting for input", EditorStyles.boldLabel);
            if (!string.IsNullOrWhiteSpace(request.prompt))
                EditorGUILayout.LabelField(request.prompt, EditorStyles.wordWrappedLabel);
            if (!string.IsNullOrWhiteSpace(request.detail))
                EditorGUILayout.LabelField(request.detail, EditorStyles.wordWrappedMiniLabel);

            if (request.timeoutMs > 0)
            {
                var elapsedMs = (int)((EditorApplication.timeSinceStartup - _pendingInteraction.openedAt) * 1000.0);
                var remainingMs = Math.Max(0, request.timeoutMs - elapsedMs);
                EditorGUILayout.LabelField($"Auto-skip in {Mathf.CeilToInt(remainingMs / 1000f)}s", EditorStyles.miniLabel);
            }

            switch (request.type)
            {
                case "select_one":
                    DrawInlineSelectOne(request);
                    break;
                case "confirm":
                    DrawInlineConfirm(request);
                    break;
                case "text_input":
                    _pendingInteraction.value = EditorGUILayout.TextField(_pendingInteraction.value ?? "");
                    break;
                case "multiline_input":
                    _pendingInteraction.value = EditorGUILayout.TextArea(_pendingInteraction.value ?? "", GUILayout.MinHeight(100));
                    break;
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Cancel", GUILayout.Width(70)))
                    CompleteInteraction(BuildCancelledInteractionResponse());
                if (GUILayout.Button("Skip", GUILayout.Width(70)))
                    CompleteInteraction(BuildSkippedInteractionResponse(false));

                GUILayout.FlexibleSpace();

                GUI.enabled = CanSubmitPendingInteraction();
                if (GUILayout.Button(GetPendingInteractionSubmitLabel(), GUILayout.Width(100)))
                    SubmitPendingInteraction();
                GUI.enabled = true;
            }

            EditorGUILayout.EndVertical();
            GUILayout.Space(4f);
        }

        private void DrawInlineSelectOne(PieInteractionRequest request)
        {
            var options = request.options ?? Array.Empty<string>();
            for (var i = 0; i < options.Length; i++)
            {
                var isSelected = _pendingInteraction.selectedIndex == i;
                if (GUILayout.Toggle(isSelected, options[i], "Button"))
                {
                    _pendingInteraction.selectedIndex = i;
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = "select_one",
                        id = request.id,
                        selection = options[i],
                    });
                    GUIUtility.ExitGUI();
                    return;
                }
            }
        }

        private void DrawInlineConfirm(PieInteractionRequest request)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Yes"))
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = "confirm",
                        id = request.id,
                        confirmed = true,
                    });
                if (GUILayout.Button("No"))
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = "confirm",
                        id = request.id,
                        confirmed = false,
                    });
            }
        }

        private bool CanSubmitPendingInteraction()
        {
            if (_pendingInteraction?.request == null)
                return false;

            switch (_pendingInteraction.request.type)
            {
                case "select_one":
                    return false;
                case "confirm":
                    return false;
                default:
                    return true;
            }
        }

        private string GetPendingInteractionSubmitLabel()
        {
            return "Submit";
        }

        private void SubmitPendingInteraction()
        {
            if (_pendingInteraction?.request == null)
                return;

            switch (_pendingInteraction.request.type)
            {
                case "select_one":
                    if (_pendingInteraction.request.options == null
                        || _pendingInteraction.selectedIndex < 0
                        || _pendingInteraction.selectedIndex >= _pendingInteraction.request.options.Length)
                        return;
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = "select_one",
                        id = _pendingInteraction.request.id,
                        selection = _pendingInteraction.request.options[_pendingInteraction.selectedIndex],
                    });
                    break;
                case "text_input":
                case "multiline_input":
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = _pendingInteraction.request.type,
                        id = _pendingInteraction.request.id,
                        value = _pendingInteraction.value ?? "",
                    });
                    break;
            }
        }

        private void DrawTokenSummaryBar()
        {
            var totalInput = 0;
            var totalOutput = 0;
            var totalCacheRead = 0;
            var totalCacheWrite = 0;
            var hasEstimated = false;

            foreach (var message in _messages)
            {
                if (message.Role != "assistant")
                    continue;

                totalInput += Math.Max(0, message.InputTokens);
                totalOutput += Math.Max(0, message.OutputTokens);
                totalCacheRead += Math.Max(0, message.CacheReadTokens);
                totalCacheWrite += Math.Max(0, message.CacheWriteTokens);
                hasEstimated = hasEstimated || message.IsEstimatedUsage;
            }

            var totalTokens = totalInput + totalOutput + totalCacheRead + totalCacheWrite;
            if (totalTokens <= 0)
            {
                GUILayout.Space(4f);
                return;
            }

            EditorGUILayout.BeginHorizontal("box");
            var prefix = hasEstimated ? "~" : "";
            GUILayout.Label(
                $"Session tokens {prefix}↑{FormatTokenCount(totalInput)}  ↓{FormatTokenCount(totalOutput)}  Σ{FormatTokenCount(totalTokens)}",
                EditorStyles.miniLabel);
            GUILayout.FlexibleSpace();
            if (totalCacheRead > 0 || totalCacheWrite > 0)
                GUILayout.Label($"cache R{FormatTokenCount(totalCacheRead)} W{FormatTokenCount(totalCacheWrite)}", EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();
        }

        private void DrawLogs()
        {
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Clear", GUILayout.Width(60)))
                PieDiagnostics.Clear();
            if (GUILayout.Button("Copy", GUILayout.Width(60)))
                EditorGUIUtility.systemCopyBuffer = PieDiagnostics.ExportLogs();
            EditorGUILayout.EndHorizontal();

            _logScrollPos = EditorGUILayout.BeginScrollView(_logScrollPos, GUILayout.ExpandHeight(true));
            EditorGUILayout.TextArea(PieDiagnostics.ExportLogs(), GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }
    }
}
