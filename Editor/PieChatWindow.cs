// Editor/PieChatWindow.cs
// Pie Agent chat window for the Unity Editor.
// Menu: Tools > Pie > Pie Chat  (Alt+Shift+P)

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;

namespace Pie.Editor
{
    public class PieChatWindow : EditorWindow
    {
        private static PieChatWindow _currentWindow;
        private static readonly Queue<InteractionAutomationResponse> _queuedInteractionResponses = new Queue<InteractionAutomationResponse>();

        // ─── State ────────────────────────────────────────────────────────────
        private PieBridge _bridge;
        private string _inputText = "";
        private Vector2 _chatScrollPos;
        private Vector2 _logScrollPos;
        private List<ChatMessage> _messages = new List<ChatMessage>();
        private int _syncedBubbleCount = 0;
        private bool _isStreaming = false;
        private double _lastRepaintTime = 0;
        private readonly PiePresentationJournal _presentationJournal = new PiePresentationJournal();
        private readonly Dictionary<string, ChatMessage> _presentationBubbles = new Dictionary<string, ChatMessage>();
        private string _activePresentationItemId = "";
        private string _statusText = "Idle";
        private bool _followLatest = true;
        private bool _scrollToLatestScheduled = false;
        private int _scrollScheduleVersion = 0;
        private bool _showSkills = false;
        private bool _showSessions = false;
        private Vector2 _skillsScrollPos;
        private Vector2 _sessionsScrollPos;
        private readonly List<SkillInfo> _skills = new List<SkillInfo>();
        private readonly List<SessionInfo> _sessions = new List<SessionInfo>();
        private string _sessionListRequestId;
        private readonly List<TodoStateItem> _todoItems = new List<TodoStateItem>();
        private string _selectedSkillPath = "";
        private string _selectedSkillName = "";
        private string _skillEditorContent = "";
        private string _newSkillName = "";
        private bool _isCreatingSkill = false;
        private string _activeSessionId = "";
        /** Last session_sync applied to the window projection; used to skip
         *  no-delta rebuilds that would wipe transient local-command bubbles. */
        private string _lastSessionSyncId = "";
        private int _lastSessionSyncMessageCount = -1;
        private int _lastSessionSyncTodoCount = -1;
        private string _lastSubmittedInputText = "";
        private string _pendingRecoveryNotice = "";
        private bool _recoveryRestoreScheduled = false;
        private double _recoveryRestoreNotBeforeAt = -1;
        private PendingInteraction _pendingInteraction;
        private int _configAppliedVersion = 0;

        // Settings
        private const string PREF_API_KEY      = "Pie_APIKey";
        private const string PREF_PROVIDER     = "Pie_Provider";
        private const string PREF_MODEL        = "Pie_Model";
        private const string PREF_BASE_URL     = "Pie_BaseUrl";
        private const string PREF_SHOW_LOGS    = "Pie_ShowLogs";
        private const string PREF_VERBOSE_LOGS = "Pie_VerboseLogs";
        private const string PREF_AUTO_RESUME  = "Pie_AutoResume";
        private const string PREF_WEB_SEARCH_MODE = "Pie_WebSearchMode";
        private const string PREF_AUTO_RESEND = "Pie_AutoResendInterrupted";
        private const string PREF_THINKING_LEVEL = "Pie_ThinkingLevel";
        private const string PREF_API_PROTOCOL = "Pie_ApiProtocol";
        private const string PREF_CONFIRMATION_POLICY = "Pie_EditorConfirmationPolicy";

        private string _apiKey    = "";
        private string _provider  = "openai";
        private string _model     = "gpt-4.1-mini";
        private string _thinkingLevel = "off";
        private string _apiProtocol = "auto";
        private string _confirmationPolicy = "allow";
        private List<string> _queuedMessages = new List<string>();
        private List<(string provider, string modelId, string displayName, string baseUrl, string apiKey)> _availableModels
            = new List<(string, string, string, string, string)>();
        private string _baseUrl   = "";
        private bool   _showApiKey = false;
        private bool   _showSettings = true;
        private bool   _showLogs = false;
        private bool   _verboseLogs = false;
        private bool   _autoResume = true;
        private string _webSearchMode = "auto";
        private bool   _autoResendInterrupted = false;
        private string _pendingAutoResendText = null;
        private string _pendingAutoResendSessionId = null;
        private bool   _autoResendArmed;

        [Serializable]
        private class DevTextPayload
        {
            public string text;
            public int limit = 20;
        }

        [Serializable]
        private class DevConfigPayload
        {
            public string apiKey;
            public string provider;
            public string model;
            public string baseUrl;
            public string webSearchMode;
        }

        [Serializable]
        private class ConfigAppliedPayload
        {
            public string provider;
            public string model;
            public string baseUrl;
            public string apiProtocol;
            public bool verboseLogs;
        }

        [Serializable]
        private class DevSessionPathPayload
        {
            public string sessionId;
        }

        [Serializable]
        private class DevSessionPathResult
        {
            public string sessionsDir;
            public string sessionPath;
            // Physical files only; validity and recovery belong to the TS session store.
            public bool exists;
            public bool backupExists;
            public bool previousExists;
        }

        [Serializable]
        private class InteractionAutomationResponse
        {
            public string type;
            public string selection;
            public int selectedIndex = -1;
            public string value;
            public bool cancel;
            public bool skip;
            public bool confirmed;
        }

        [Serializable]
        private class InteractionAutomationEnvelope
        {
            public InteractionAutomationResponse response;
        }

        [Serializable]
        private class InteractionStatePayload
        {
            public bool isOpen;
            public bool completed;
            public string id;
            public string type;
            public string prompt;
            public string detail;
            public string[] options;
            public string value;
            public string responseJson;
            public int timeoutMs;
            public int remainingMs;
        }

        // ─── Menu ─────────────────────────────────────────────────────────────
        [MenuItem("Tools/Pie/Pie Chat #&p")]   // Alt+Shift+P
        public static void ShowWindow()
        {
            var window = GetWindow<PieChatWindow>("Pie");
            window.minSize = new Vector2(360, 500);
            window.Show();
        }

        internal static string DevRpcOpen()
        {
            ShowWindow();
            return BuildDevChatStateJson(_currentWindow);
        }

        internal static string DevRpcGetState()
        {
            return BuildDevChatStateJson(_currentWindow);
        }

        internal static string DevRpcSetInput(string argsJson)
        {
            var window = EnsureWindow();
            var payload = JsonUtility.FromJson<DevTextPayload>(argsJson ?? "{}") ?? new DevTextPayload();
            window._inputText = payload.text ?? "";
            window.Repaint();
            return BuildDevChatStateJson(window);
        }

        internal static string DevRpcSend(string argsJson)
        {
            var window = EnsureWindow();
            var payload = JsonUtility.FromJson<DevTextPayload>(argsJson ?? "{}") ?? new DevTextPayload();
            if (!string.IsNullOrEmpty(payload.text))
                window._inputText = payload.text;
            if (window.IsBusy())
            {
                window._statusText = "Busy: request already in progress";
                window.Repaint();
                return BuildDevChatStateJson(window);
            }
            window.SendMessage();
            window.Repaint();
            return BuildDevChatStateJson(window);
        }

        internal static string DevRpcAbort()
        {
            var window = EnsureWindow();
            window.AbortCurrentTurn();
            window.Repaint();
            return BuildDevChatStateJson(window);
        }

        internal static string DevRpcGetMessages(string argsJson)
        {
            var window = EnsureWindow();
            var payload = JsonUtility.FromJson<DevTextPayload>(argsJson ?? "{}") ?? new DevTextPayload();
            return window.GetRecentMessagesJson(Math.Max(1, payload.limit));
        }

        internal static string DevRpcReconnect()
        {
            var window = EnsureWindow();
            window.ConnectBridge();
            window.Repaint();
            return BuildDevChatStateJson(window);
        }

        /// <summary>
        /// Reconnect an already-open Pie Chat window (e.g. when exiting Play Mode)
        /// without forcing the window open when the developer never opened it, and
        /// preserve any active session recovery snapshot first.
        /// </summary>
        internal static void DevRpcReconnectIfOpen()
        {
            if (_currentWindow == null)
                return;
            _currentWindow.SaveRecoverySnapshotIfNeeded();
            _currentWindow.ConnectBridge();
            _currentWindow.Repaint();
        }

        internal static string DevRpcSetConfig(string argsJson)
        {
            var window = EnsureWindow();
            var payload = JsonUtility.FromJson<DevConfigPayload>(argsJson ?? "{}") ?? new DevConfigPayload();
            var previousVersion = window._configAppliedVersion;

            if (payload.apiKey != null)
            {
                window._apiKey = payload.apiKey;
                EditorPrefs.SetString(PREF_API_KEY, window._apiKey);
            }
            if (payload.provider != null)
            {
                window._provider = payload.provider;
                EditorPrefs.SetString(PREF_PROVIDER, window._provider);
            }
            if (payload.webSearchMode != null)
            {
                window._webSearchMode = payload.webSearchMode;
                EditorPrefs.SetString(PREF_WEB_SEARCH_MODE, window._webSearchMode);
            }
            if (payload.model != null)
            {
                window._model = payload.model;
                EditorPrefs.SetString(PREF_MODEL, window._model);
            }
            if (payload.baseUrl != null)
            {
                window._baseUrl = payload.baseUrl;
                EditorPrefs.SetString(PREF_BASE_URL, window._baseUrl);
            }

            window.PushSettings();
            if (window._configAppliedVersion == previousVersion)
                window._statusText = "Applying config...";
            window.Repaint();
            return BuildDevChatStateJson(window);
        }

        internal static string DevRpcGetSessionPathInfo(string argsJson)
        {
            var payload = JsonUtility.FromJson<DevSessionPathPayload>(argsJson ?? "{}") ?? new DevSessionPathPayload();
            var sessionId = payload.sessionId ?? "";
            var sessionsDir = Pie.PieProjectPaths.GetSessionsDirectory();
            var safeId = System.Text.RegularExpressions.Regex.Replace(sessionId, "[^a-zA-Z0-9_-]", "_");
            var sessionPath = string.IsNullOrEmpty(safeId) || safeId.StartsWith("__pie-staging-", StringComparison.Ordinal)
                ? ""
                : System.IO.Path.Combine(sessionsDir, safeId, "head.json").Replace("\\", "/");
            var exists = !string.IsNullOrEmpty(sessionPath) && System.IO.File.Exists(sessionPath);
            return JsonUtility.ToJson(new DevSessionPathResult
            {
                sessionsDir = sessionsDir,
                sessionPath = sessionPath,
                exists = exists,
                backupExists = !string.IsNullOrEmpty(sessionPath) && System.IO.File.Exists(sessionPath + ".bak"),
                previousExists = !string.IsNullOrEmpty(sessionPath) && System.IO.File.Exists(sessionPath + ".prev"),
            });
        }

        internal static string DevRpcGetRecoveryState()
        {
            _currentWindow?.TryRunScheduledRecoveryRestore(true);
            return PieChatSessionRecovery.BuildRecoveryStateJson(
                _currentWindow?._recoveryRestoreScheduled == true,
                _currentWindow?._recoveryRestoreNotBeforeAt ?? -1);
        }

        internal static string DevRpcBeginInteraction(string argsJson)
        {
            var window = EnsureWindow();
            var request = JsonUtility.FromJson<PieInteractionRequest>(argsJson ?? "{}") ?? new PieInteractionRequest();
            window.BeginInteraction(request);
            return window.GetInteractionStateJson();
        }

        internal static string DevRpcGetInteractionState(string _argsJson)
        {
            var window = EnsureWindow();
            return window.GetInteractionStateJson();
        }

        internal static string DevRpcRespondInteraction(string argsJson)
        {
            var window = EnsureWindow();
            var response = ParseInteractionAutomationResponse(argsJson);
            window.ApplyInteractionAutomationResponse(response);
            return window.GetInteractionStateJson();
        }

        internal static string DevRpcEnqueueInteractionResponse(string argsJson)
        {
            var response = ParseInteractionAutomationResponse(argsJson);
            _queuedInteractionResponses.Enqueue(response);
            if (_currentWindow != null)
            {
                _currentWindow.TryApplyQueuedInteractionResponse();
                _currentWindow.Repaint();
            }
            return _currentWindow != null ? _currentWindow.GetInteractionStateJson() : JsonUtility.ToJson(new InteractionStatePayload());
        }

        private static InteractionAutomationResponse ParseInteractionAutomationResponse(string argsJson)
        {
            var raw = string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson;
            var envelope = JsonUtility.FromJson<InteractionAutomationEnvelope>(raw);
            if (envelope?.response != null)
                return envelope.response;
            return JsonUtility.FromJson<InteractionAutomationResponse>(raw) ?? new InteractionAutomationResponse();
        }

        internal static string DevRpcClearInteractionResponses()
        {
            _queuedInteractionResponses.Clear();
            if (_currentWindow != null)
            {
                return _currentWindow.GetInteractionStateJson();
            }
            return JsonUtility.ToJson(new InteractionStatePayload());
        }

        internal static string DevRpcConsumeCompletedInteraction(string _argsJson)
        {
            if (_currentWindow != null && _currentWindow._pendingInteraction != null && _currentWindow._pendingInteraction.completed)
            {
                _currentWindow.ClearInteraction();
                return _currentWindow.GetInteractionStateJson();
            }
            return _currentWindow != null ? _currentWindow.GetInteractionStateJson() : JsonUtility.ToJson(new InteractionStatePayload());
        }

        private static PieChatWindow EnsureWindow()
        {
            if (_currentWindow != null)
                return _currentWindow;
            ShowWindow();
            return _currentWindow ?? GetWindow<PieChatWindow>("Pie");
        }

        internal static void EnsureDevRpcReady()
        {
            PieDevRpcServer.Start();
            PieDevRpc.Register("pie_chat.open", _ => DevRpcOpen());
            PieDevRpc.Register("pie_chat.get_state", _ => DevRpcGetState());
            PieDevRpc.Register("pie_chat.set_input", argsJson => DevRpcSetInput(argsJson));
            PieDevRpc.Register("pie_chat.send", argsJson => DevRpcSend(argsJson));
            PieDevRpc.Register("pie_chat.abort", _ => DevRpcAbort());
            PieDevRpc.Register("pie_chat.get_messages", argsJson => DevRpcGetMessages(argsJson));
            PieDevRpc.Register("pie_chat.reconnect", _ => DevRpcReconnect());
            PieDevRpc.Register("pie_chat.set_config", argsJson => DevRpcSetConfig(argsJson));
            PieDevRpc.Register("pie_chat.get_session_path_info", argsJson => DevRpcGetSessionPathInfo(argsJson));
            PieDevRpc.Register("pie_chat.get_recovery_state", _ => DevRpcGetRecoveryState());
            PieDevRpc.Register("interaction.begin", argsJson => DevRpcBeginInteraction(argsJson));
            PieDevRpc.Register("interaction.get_state", argsJson => DevRpcGetInteractionState(argsJson));
            PieDevRpc.Register("interaction.respond", argsJson => DevRpcRespondInteraction(argsJson));
            PieDevRpc.Register("interaction.enqueue_response", argsJson => DevRpcEnqueueInteractionResponse(argsJson));
            PieDevRpc.Register("interaction.clear_responses", _ => DevRpcClearInteractionResponses());
            PieDevRpc.Register("interaction.consume_completed", argsJson => DevRpcConsumeCompletedInteraction(argsJson));
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.open", "chat", "Open Pie Chat and initialize its bridge.", "editor", false, false, null, new PieUnityParameterDescriptor[0], _ => DevRpcOpen());
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.set_input", "chat", "Set the Pie Chat input text.", "editor", false, false, null, new[]
            {
                new PieUnityParameterDescriptor { name = "text", type = "string", required = true },
            }, DevRpcSetInput);
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.set_config", "chat", "Set the Pie Chat model configuration.", "editor", false, false, null, new PieUnityParameterDescriptor[0], DevRpcSetConfig);
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.reconnect", "chat", "Reconnect the Pie Chat bridge.", "editor", false, false, null, new PieUnityParameterDescriptor[0], _ => DevRpcReconnect());
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.get_session_path_info", "chat", "Inspect the active session path.", "editor", true, false, null, new PieUnityParameterDescriptor[0], DevRpcGetSessionPathInfo);
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.get_recovery_state", "chat", "Inspect the chat recovery state.", "editor", true, false, null, new PieUnityParameterDescriptor[0], _ => DevRpcGetRecoveryState());
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.send", "chat", "Send the Pie Chat input as a user turn.", "editor", false, false, null, new[]
            {
                new PieUnityParameterDescriptor { name = "text", type = "string", required = true },
            }, DevRpcSend);
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.abort", "chat", "Abort the active Pie Chat turn.", "editor", false, false, null, new PieUnityParameterDescriptor[0], _ => DevRpcAbort());
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.get_state", "chat", "Legacy Pie Chat state RPC.", "editor", true, true, null, new PieUnityParameterDescriptor[0], _ => DevRpcGetState());
            PieUnityCapabilityRegistry.RegisterRpc("pie_chat.get_messages", "chat", "Legacy Pie Chat messages RPC.", "editor", true, true, null, new[]
            {
                new PieUnityParameterDescriptor { name = "limit", type = "integer", required = false },
            }, DevRpcGetMessages);
            PieUnityCapabilityRegistry.RegisterRpc("interaction.begin", "interaction", "Legacy interaction begin RPC.", "editor", false, true, null, new PieUnityParameterDescriptor[0], DevRpcBeginInteraction);
            PieUnityCapabilityRegistry.RegisterRpc("interaction.get_state", "interaction", "Legacy interaction state RPC.", "editor", true, true, null, new PieUnityParameterDescriptor[0], DevRpcGetInteractionState);
            PieUnityCapabilityRegistry.RegisterRpc("interaction.respond", "interaction", "Legacy interaction response RPC.", "editor", false, true, null, new PieUnityParameterDescriptor[0], DevRpcRespondInteraction);
            PieUnityCapabilitiesBootstrap.RegisterEditorWindowCapabilities(
                () => DevRpcGetState(),
                DevRpcSend,
                DevRpcGetMessages,
                argsJson => DevRpcSend(PieUnityCapabilitiesBootstrap.BuildResumeSessionCommandJson(argsJson)));
        }

        // ─── Lifecycle ────────────────────────────────────────────────────────
        private bool _recoveryResumeInFlight = false;
        private string _recoveryResumeSessionId = "";

        private void OnEnable()
        {
            _currentWindow = this;
            _recoveryRestoreScheduled = false;
            _recoveryRestoreNotBeforeAt = -1;
            _recoveryResumeInFlight = false;
            _recoveryResumeSessionId = "";
            // EditorWindow field state can survive a domain reload while the
            // rendered message list does not; a stale no-delta gate would then
            // suppress the transcript-rebuilding sync. Reset it when empty.
            if (_messages.Count == 0)
            {
                _lastSessionSyncId = "";
                _lastSessionSyncMessageCount = -1;
                _lastSessionSyncTodoCount = -1;
            }
            EnsureDevRpcReady();
            _apiKey   = EditorPrefs.GetString(PREF_API_KEY, "");
            _provider = EditorPrefs.GetString(PREF_PROVIDER, "openai");
            _model    = EditorPrefs.GetString(PREF_MODEL, "gpt-4.1-mini");
            _baseUrl  = EditorPrefs.GetString(PREF_BASE_URL, "");
            _showLogs = EditorPrefs.GetBool(PREF_SHOW_LOGS, false);
            _verboseLogs = EditorPrefs.GetBool(PREF_VERBOSE_LOGS, false);
            _autoResume = EditorPrefs.GetBool(PREF_AUTO_RESUME, true);
            _webSearchMode = EditorPrefs.GetString(PREF_WEB_SEARCH_MODE, "auto");
            _autoResendInterrupted = EditorPrefs.GetBool(PREF_AUTO_RESEND, false);
            _thinkingLevel = EditorPrefs.GetString(PREF_THINKING_LEVEL, "off");
            _apiProtocol = EditorPrefs.GetString(PREF_API_PROTOCOL, "auto");
            var rawPolicy = EditorPrefs.HasKey(PREF_CONFIRMATION_POLICY)
                ? EditorPrefs.GetString(PREF_CONFIRMATION_POLICY, "allow")
                : "allow";
            _confirmationPolicy = PieBridge.NormalizeEditorConfirmationPolicy(rawPolicy);
            if (EditorPrefs.HasKey(PREF_CONFIRMATION_POLICY) && _confirmationPolicy != rawPolicy)
                EditorPrefs.SetString(PREF_CONFIRMATION_POLICY, _confirmationPolicy);
            PieBridge.EditorConfirmationPolicy = _confirmationPolicy;
            PieDiagnostics.CurrentLevel = _verboseLogs ? PieLogLevel.Verbose : PieLogLevel.Info;
            AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeAssemblyReload;
            EditorApplication.update -= TickRecoveryRestore;
            EditorApplication.update += TickRecoveryRestore;
            PieHostBridge.Register("pie.interaction", HandleInteractionHostCall);

            ConnectBridge();
            if (_autoResume && HasRecoverySnapshot())
                ScheduleRecoveryRestore(PieChatSessionRecovery.RestoreDelaySeconds);
        }

        private void OnDisable()
        {
            AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeAssemblyReload;
            EditorApplication.update -= TickRecoveryRestore;
            PieHostBridge.Unregister("pie.interaction");
            if (_currentWindow == this)
                _currentWindow = null;
            ClearThumbnailCache();
            DisposeBridge();
        }

        private static string BuildDevChatStateJson(PieChatWindow window)
        {
            return PieChatDevRpcPayloads.BuildStateJson(
                window != null,
                window?._bridge?.IsInitialized == true,
                window?._isStreaming == true,
                window?.IsBusy() == true,
                window?._statusText ?? "",
                window?._inputText ?? "",
                window?._messages.Count ?? 0,
                window?._todoItems.Count ?? 0,
                window?._activeSessionId ?? "",
                window?._configAppliedVersion ?? 0);
        }

        private bool IsBusy()
        {
            if (_isStreaming)
                return true;
            if (_pendingInteraction != null)
                return true;
            for (var i = 0; i < _messages.Count; i++)
            {
                if (_messages[i].IsRunning)
                    return true;
            }
            return false;
        }

        private string GetRecentMessagesJson(int limit)
        {
            var count = Math.Min(limit, _messages.Count);
            var items = new PieChatDevRpcPayloads.DevChatMessagePayload[count];
            var start = Math.Max(0, _messages.Count - count);
            for (var i = 0; i < count; i++)
            {
                var msg = _messages[start + i];
                items[i] = new PieChatDevRpcPayloads.DevChatMessagePayload
                {
                    role = msg.Role ?? "",
                    title = msg.Title ?? "",
                    content = msg.Content ?? "",
                    summary = msg.Summary ?? "",
                    isRunning = msg.IsRunning,
                    isError = msg.IsError,
                };
            }

            return PieChatDevRpcPayloads.BuildMessagesJson(items);
        }

        private string HandleInteractionHostCall(string argsJson)
        {
            var request = JsonUtility.FromJson<PieInteractionRequest>(argsJson ?? "{}") ?? new PieInteractionRequest();

            switch (request.type)
            {
                case "notify":
                    AddSystemMessage(request.message ?? "");
                    Repaint();
                    return PieInteractionResponse.ToJson(new PieInteractionResponse
                    {
                        type = "notify",
                        acknowledged = true,
                    });

                case "confirm":
                {
                    var confirmed = EditorUtility.DisplayDialog(
                        "Pie",
                        string.IsNullOrWhiteSpace(request.detail) ? request.prompt : $"{request.prompt}\n\n{request.detail}",
                        "Yes",
                        "No");
                    return PieInteractionResponse.ToJson(new PieInteractionResponse
                    {
                        type = "confirm",
                        id = request.id,
                        confirmed = confirmed,
                    });
                }

                case "select_one":
                {
                    var selection = PieInteractionDialogWindow.ShowSelectOne(request.prompt, request.options ?? new string[0]);
                    return PieInteractionResponse.ToJson(new PieInteractionResponse
                    {
                        type = "select_one",
                        id = request.id,
                        selection = selection,
                    });
                }

                case "text_input":
                {
                    var value = PieInteractionDialogWindow.ShowTextInput(request.prompt, request.placeholder, false);
                    return PieInteractionResponse.ToJson(new PieInteractionResponse
                    {
                        type = "text_input",
                        id = request.id,
                        value = value,
                    });
                }

                case "multiline_input":
                {
                    var value = PieInteractionDialogWindow.ShowTextInput(request.prompt, request.prefill, true);
                    return PieInteractionResponse.ToJson(new PieInteractionResponse
                    {
                        type = "multiline_input",
                        id = request.id,
                        value = value,
                    });
                }
            }

            return PieInteractionResponse.Unavailable(
                request.type,
                request.id,
                $"Editor host does not support interaction request: {request.type}");
        }

        private void BeginInteraction(PieInteractionRequest request)
        {
            _pendingInteraction = new PendingInteraction
            {
                request = request ?? new PieInteractionRequest(),
                openedAt = EditorApplication.timeSinceStartup,
                value = request?.prefill ?? request?.placeholder ?? "",
                selectedIndex = -1,
            };
            _statusText = $"Waiting for user input: {_pendingInteraction.request.type}";
            TryApplyQueuedInteractionResponse();
            Repaint();
        }

        private string GetInteractionStateJson()
        {
            CheckInteractionTimeout();
            var payload = new InteractionStatePayload();
            if (_pendingInteraction != null)
            {
                payload.isOpen = true;
                payload.completed = _pendingInteraction.completed;
                payload.id = _pendingInteraction.request?.id ?? "";
                payload.type = _pendingInteraction.request?.type ?? "";
                payload.prompt = _pendingInteraction.request?.prompt ?? "";
                payload.detail = _pendingInteraction.request?.detail ?? "";
                payload.options = _pendingInteraction.request?.options ?? new string[0];
                payload.value = _pendingInteraction.value ?? "";
                payload.responseJson = _pendingInteraction.responseJson ?? "";
                payload.timeoutMs = Math.Max(0, _pendingInteraction.request?.timeoutMs ?? 0);
                if (payload.timeoutMs > 0)
                {
                    var elapsedMs = (int)((EditorApplication.timeSinceStartup - _pendingInteraction.openedAt) * 1000.0);
                    payload.remainingMs = Math.Max(0, payload.timeoutMs - elapsedMs);
                }
            }
            return JsonUtility.ToJson(payload);
        }

        private void ApplyInteractionAutomationResponse(InteractionAutomationResponse response)
        {
            if (_pendingInteraction == null)
            {
                _queuedInteractionResponses.Enqueue(response);
                return;
            }

            CompleteInteractionFromAutomation(response ?? new InteractionAutomationResponse());
        }

        private void CompleteInteractionFromAutomation(InteractionAutomationResponse response)
        {
            if (_pendingInteraction == null)
                return;

            if (response.cancel)
            {
                CompleteInteraction(BuildCancelledInteractionResponse());
                return;
            }

            if (response.skip)
            {
                CompleteInteraction(BuildSkippedInteractionResponse(false));
                return;
            }

            switch (_pendingInteraction.request.type)
            {
                case "select_one":
                    var selection = response.selection;
                    if ((selection == null || selection.Length == 0)
                        && response.selectedIndex >= 0
                        && _pendingInteraction.request.options != null
                        && response.selectedIndex < _pendingInteraction.request.options.Length)
                    {
                        selection = _pendingInteraction.request.options[response.selectedIndex];
                    }
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = "select_one",
                        id = _pendingInteraction.request.id,
                        selection = selection,
                    });
                    break;
                case "confirm":
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = "confirm",
                        id = _pendingInteraction.request.id,
                        confirmed = response.confirmed,
                    });
                    break;
                case "text_input":
                case "multiline_input":
                    _pendingInteraction.value = response.value ?? "";
                    CompleteInteraction(new PieInteractionResponse
                    {
                        type = _pendingInteraction.request.type,
                        id = _pendingInteraction.request.id,
                        value = _pendingInteraction.value,
                    });
                    break;
            }
        }

        private void TryApplyQueuedInteractionResponse()
        {
            if (_pendingInteraction == null || _queuedInteractionResponses.Count == 0)
                return;

            var response = _queuedInteractionResponses.Peek();
            var type = _pendingInteraction.request?.type ?? "";
            if (!string.IsNullOrEmpty(response.type) && !string.Equals(response.type, type, StringComparison.Ordinal))
                return;

            _queuedInteractionResponses.Dequeue();
            CompleteInteractionFromAutomation(response);
        }

        private void CheckInteractionTimeout()
        {
            if (_pendingInteraction == null || _pendingInteraction.completed)
                return;

            var timeoutMs = _pendingInteraction.request?.timeoutMs ?? 0;
            if (timeoutMs <= 0)
                return;

            var elapsedMs = (EditorApplication.timeSinceStartup - _pendingInteraction.openedAt) * 1000.0;
            if (elapsedMs >= timeoutMs)
            {
                CompleteInteraction(BuildSkippedInteractionResponse(true));
            }
        }

        private void ClearInteraction()
        {
            _pendingInteraction = null;
            if (!_isStreaming)
                _statusText = "Idle";
            Repaint();
        }

        private PieInteractionResponse BuildCancelledInteractionResponse()
        {
            var type = _pendingInteraction?.request?.type ?? "notify";
            var id = _pendingInteraction?.request?.id ?? "";
            if (type == "confirm")
            {
                return new PieInteractionResponse { type = "confirm", id = id, confirmed = false };
            }
            return new PieInteractionResponse { type = type, id = id };
        }

        private PieInteractionResponse BuildSkippedInteractionResponse(bool timedOut)
        {
            var type = _pendingInteraction?.request?.type ?? "notify";
            var id = _pendingInteraction?.request?.id ?? "";
            if (type == "confirm")
            {
                return new PieInteractionResponse
                {
                    type = "confirm",
                    id = id,
                    confirmed = false,
                    skipped = true,
                    timedOut = timedOut,
                };
            }
            return new PieInteractionResponse
            {
                type = type,
                id = id,
                skipped = true,
                timedOut = timedOut,
            };
        }

        private void CompleteInteraction(PieInteractionResponse response)
        {
            if (_pendingInteraction == null)
                return;

            _pendingInteraction.completed = true;
            _pendingInteraction.responseJson = PieInteractionResponse.ToJson(response);
            _statusText = response.timedOut
                ? "Input timed out; skipped"
                : response.skipped
                    ? "Input skipped"
                    : "Interaction completed";
            Repaint();
        }

        private void OnInspectorUpdate()
        {
            TickRecoveryRestore();
            CheckInteractionTimeout();
            if (_isStreaming) ScheduleStreamingRepaint();
            if (_pendingInteraction != null && !_pendingInteraction.completed)
                Repaint();
        }

        private void TickRecoveryRestore()
        {
            if (_autoResume && HasRecoverySnapshot() && !_recoveryRestoreScheduled)
                ScheduleRecoveryRestore(PieChatSessionRecovery.RestoreDelaySeconds);

            if (_autoResume && HasRecoverySnapshot())
                TryRunScheduledRecoveryRestore(false);
        }

        private void ConnectBridge()
        {
            DisposeBridge();
            _isStreaming = false;  // reset any stuck streaming state
            _presentationJournal.Clear();
            _presentationBubbles.Clear();
            _activePresentationItemId = "";

            _bridge = PieBridge.AcquireShared();
            var ok = _bridge != null && _bridge.IsInitialized;
            if (!ok)
            {
                var err = _bridge?.LastError ?? PieBridge.LastInitializationError ?? "Bridge init failed";
                if (_bridge != null)
                {
                    PieBridge.ReleaseShared(_bridge);
                    _bridge = null;
                }
                PieDiagnostics.Error($"Bridge init failed: {err}");
                AddSystemMessage($"⚠ Bridge failed: {err}");
            }
            else
            {
                _bridge.OnJsEvent += HandleJsEvent;
                // Push saved settings to JS
                PushSettings();
                _bridge.SendToJs("list_skills", "{}");
                if (_autoResume && HasRecoverySnapshot())
                    ScheduleRecoveryRestore(PieChatSessionRecovery.RestoreDelaySeconds);
            }

            RefreshSessions();
        }

        private void HandleBeforeAssemblyReload()
        {
            PieDiagnostics.Info("[PieChatWindow] beforeAssemblyReload");
            SaveRecoverySnapshotIfNeeded();
            // A stale in-flight flag must never pair with the snapshot just
            // saved: the abort-finalize sync emitted by the abort below would
            // otherwise consume it in this (dying) domain and disarm the
            // reloaded domain's recovery restore.
            _recoveryResumeInFlight = false;
            _recoveryResumeSessionId = "";
            InterruptActiveTurnForAssemblyReload();
            DisposeBridge();
        }

        private void InterruptActiveTurnForAssemblyReload()
        {
            if (_bridge?.IsInitialized == true)
            {
                try
                {
                    _bridge.SendToJs("abort", "{\"reason\":\"domain_reload\"}");
                }
                catch (Exception ex)
                {
                    PieDiagnostics.Warning($"[PieChatWindow] abort before assembly reload failed: {ex.Message}");
                }
            }

            _isStreaming = false;
            _statusText = "Interrupted by C# compilation";

            if (_messages != null)
            {
                for (var i = 0; i < _messages.Count; i++)
                {
                    if (_messages[i] != null && _messages[i].IsRunning)
                        _messages[i].IsRunning = false;
                }
            }
        }

        private void DisposeBridge()
        {
            _sessionListRequestId = null;
            if (_bridge == null) return;
            _bridge.OnJsEvent -= HandleJsEvent;
            PieBridge.ReleaseShared(_bridge);
            _bridge = null;
        }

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
            GUILayout.Label(_statusText, EditorStyles.miniLabel, GUILayout.Width(150));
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
            var protoLabels = new[] { "Auto (Profile)", "OpenAI Chat", "OpenAI Responses", "Anthropic" };
            var protoValues = new[] { "auto", "openai-completions", "openai-responses", "anthropic-messages" };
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

        // ─── Tool image thumbnails ─────────────────────────────────────────

        private static readonly Dictionary<string, Texture2D> ThumbnailCache = new Dictionary<string, Texture2D>();
        private static readonly List<string> ThumbnailOrder = new List<string>();
        private const int ThumbnailCacheCap = 12;
        private const float ThumbnailMaxWidth = 320f;

        private static void ClearThumbnailCache()
        {
            foreach (var texture in ThumbnailCache.Values)
                if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
            ThumbnailCache.Clear();
            ThumbnailOrder.Clear();
        }

        private static Texture2D GetThumbnail(string path)
        {
            if (ThumbnailCache.TryGetValue(path, out var cached) && cached != null)
            {
                ThumbnailOrder.Remove(path);
                ThumbnailOrder.Add(path);
                return cached;
            }
            if (ThumbnailCache.ContainsKey(path)) ThumbnailCache.Remove(path);

            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch { return null; }
            var full = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!full.LoadImage(bytes))
            {
                UnityEngine.Object.DestroyImmediate(full);
                return null;
            }
            var targetWidth = Mathf.Clamp(full.width, 1, (int)ThumbnailMaxWidth);
            var targetHeight = Mathf.Max(1, Mathf.RoundToInt(full.height * (targetWidth / (float)full.width)));
            var temp = RenderTexture.GetTemporary(targetWidth, targetHeight, 0, RenderTextureFormat.ARGB32);
            var previous = RenderTexture.active;
            Texture2D thumb = null;
            try
            {
                Graphics.Blit(full, temp);
                RenderTexture.active = temp;
                thumb = new Texture2D(targetWidth, targetHeight, TextureFormat.RGBA32, false);
                thumb.ReadPixels(new Rect(0, 0, targetWidth, targetHeight), 0, 0);
                thumb.Apply(false);
            }
            catch
            {
                if (thumb != null) UnityEngine.Object.DestroyImmediate(thumb);
                throw;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(temp);
                UnityEngine.Object.DestroyImmediate(full);
            }

            ThumbnailCache[path] = thumb;
            ThumbnailOrder.Add(path);
            while (ThumbnailOrder.Count > ThumbnailCacheCap)
            {
                var oldest = ThumbnailOrder[0];
                ThumbnailOrder.RemoveAt(0);
                if (ThumbnailCache.TryGetValue(oldest, out var evicted))
                {
                    ThumbnailCache.Remove(oldest);
                    if (evicted != null) UnityEngine.Object.DestroyImmediate(evicted);
                }
            }
            return thumb;
        }

        private static void DrawMessageThumbnail(ChatMessage msg, float maxWidth)
        {
            if (string.IsNullOrEmpty(msg.ImagePath) || !File.Exists(msg.ImagePath))
                return;
            var thumb = GetThumbnail(msg.ImagePath);
            if (thumb == null)
                return;
            var width = Mathf.Min(maxWidth, thumb.width);
            var height = Mathf.Max(1f, thumb.height * (width / thumb.width));
            var rect = GUILayoutUtility.GetRect(width, height, GUILayout.ExpandWidth(false));
            GUI.DrawTexture(rect, thumb, ScaleMode.ScaleToFit);
            var current = Event.current;
            if (current != null && current.type == EventType.MouseDown && rect.Contains(current.mousePosition))
            {
                EditorUtility.RevealInFinder(msg.ImagePath);
                current.Use();
            }
        }

        /// <summary>
        /// Resolves a local image for tool cards: unity_screenshot results carry
        /// an absolutePath line; read_file image args carry a persistent-root
        /// relative path.
        /// </summary>
        private static string TryExtractToolImagePath(string toolName, string argsJson, string resultText)
        {
            if (string.IsNullOrEmpty(toolName))
                return null;
            if (toolName == "unity_screenshot")
            {
                var match = System.Text.RegularExpressions.Regex.Match(resultText ?? "", @"(?m)^absolutePath:\s*(.+?)\s*$");
                if (match.Success)
                {
                    var candidate = match.Groups[1].Value;
                    if (File.Exists(candidate)) return candidate;
                }
                return null;
            }
            if (toolName == "read_file")
            {
                var pathMatch = System.Text.RegularExpressions.Regex.Match(argsJson ?? "", @"""path""\s*:\s*""([^""]+)""");
                var rootMatch = System.Text.RegularExpressions.Regex.Match(argsJson ?? "", @"""root""\s*:\s*""([^""]+)""");
                if (!pathMatch.Success) return null;
                var relative = pathMatch.Groups[1].Value;
                var root = rootMatch.Success ? rootMatch.Groups[1].Value : "";
                if (!(relative.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || relative.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    || relative.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
                    return null;
                if (!string.Equals(root, "persistent", StringComparison.OrdinalIgnoreCase))
                    return null;
                var absolute = ResolvePersistentRelativePath(relative);
                return absolute != null && File.Exists(absolute) ? absolute : null;
            }
            return null;
        }

        /// <summary>
        /// Resolves a persistent-root relative path, rejecting traversal: the
        /// canonical result must stay inside Application.persistentDataPath
        /// (tool-provided paths are model output, not trusted input).
        /// </summary>
        private static string ResolvePersistentRelativePath(string relative)
        {
            if (string.IsNullOrEmpty(relative)) return null;
            var normalized = relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalized)) return null;
            string root;
            string absolute;
            try
            {
                root = Path.GetFullPath(Application.persistentDataPath);
                absolute = Path.GetFullPath(Path.Combine(root, normalized));
            }
            catch
            {
                return null;
            }
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                root += Path.DirectorySeparatorChar;
            return absolute.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? absolute : null;
        }

        private void DrawMessage(ChatMessage msg)
        {
            var isTool = msg.Role == "tool" || msg.Role == "toolResult";
            var isThinking = msg.Role == "thinking";
            var dark = EditorGUIUtility.isProSkin;
            var width = Mathf.Max(80f, position.width - 64f);
            var card = new GUIStyle(EditorStyles.helpBox)
            {
                padding = new RectOffset(12, 12, 10, 10),
                margin = new RectOffset(2, 2, 3, 3)
            };
            EditorGUILayout.BeginVertical(card);
            EditorGUILayout.BeginHorizontal();
            var roleStyle = new GUIStyle(EditorStyles.miniBoldLabel);
            roleStyle.normal.textColor = msg.Role == "user"
                ? (dark ? new Color(.55f, .72f, .96f) : new Color(.18f, .36f, .62f))
                : (dark ? new Color(.59f, .77f, .65f) : new Color(.2f, .43f, .29f));
            if (isTool || isThinking)
            {
                var title = isThinking ? "Thinking" : !string.IsNullOrEmpty(msg.Title) ? msg.Title
                    : !string.IsNullOrEmpty(msg.ToolName) ? msg.ToolName : "Tool result";
                msg.IsExpanded = EditorGUILayout.Foldout(msg.IsExpanded, title, true, EditorStyles.foldout);
            }
            else GUILayout.Label(msg.Role == "assistant" ? "PIE" : msg.Role == "user" ? "YOU" : "SYSTEM", roleStyle);
            GUILayout.FlexibleSpace();
            if (isTool)
            {
                var stateStyle = new GUIStyle(EditorStyles.miniLabel);
                stateStyle.normal.textColor = msg.IsError ? new Color(.85f, .35f, .3f) : msg.IsRunning
                    ? (dark ? new Color(.9f, .72f, .4f) : new Color(.55f, .38f, .12f)) : roleStyle.normal.textColor;
                GUILayout.Label(msg.IsError ? "Failed" : msg.IsRunning ? "Running…" : "Done", stateStyle);
            }
            else if (msg.Role == "assistant" && msg.TotalTokens > 0)
                GUILayout.Label($"{(msg.IsEstimatedUsage ? "~" : "")}{FormatTokenCount(msg.TotalTokens)} tok", EditorStyles.miniLabel);
            if (isTool || isThinking)
            {
                if (GUILayout.Button("Copy", EditorStyles.miniButton, GUILayout.Width(44)))
                    EditorGUIUtility.systemCopyBuffer = msg.Content ?? "";
            }
            else
            {
                if (GUILayout.Button("⋯", EditorStyles.miniButton, GUILayout.Width(24)))
                {
                    // GetLastRect is unreliable inside scroll views (returns
                    // content-space coordinates); the mouse position at click
                    // time is always in the correct GUI space.
                    var clickPos = Event.current.mousePosition;
                    ShowTurnDetailsMenu(msg, clickPos);
                }
            }
            EditorGUILayout.EndHorizontal();

            if (isTool)
            {
                if (!string.IsNullOrWhiteSpace(msg.Summary))
                {
                    GUILayout.Space(4);
                    var summary = msg.Summary.Replace("\r", " ").Replace("\n", " ");
                    if (summary.Length > 180) summary = summary.Substring(0, 177) + "…";
                    DrawSelectableText(summary, EditorStyles.wordWrappedMiniLabel);
                }
                DrawMessageThumbnail(msg, width);
                if (msg.IsExpanded)
                {
                    GUILayout.Space(8);
                    if (!string.IsNullOrEmpty(msg.ArgsText))
                        PieChatMarkdown.DrawCode(msg.ArgsText, "Arguments", width);
                    PieChatMarkdown.DrawCode(msg.Content ?? "", "Result", width);
                }
            }
            else if (!isThinking || msg.IsExpanded)
            {
                GUILayout.Space(8);
                if (msg.Role == "assistant" || msg.Role == "user" || isThinking)
                    msg.Markdown.Draw(msg.Content ?? "", width);
                else
                    DrawSelectableText(msg.Content, new GUIStyle(EditorStyles.wordWrappedLabel) { fontSize = 13 });
            }
            EditorGUILayout.EndVertical();
            GUILayout.Space(isTool || isThinking ? 2 : 6);
        }

        private void ShowTurnDetailsMenu(ChatMessage msg, Vector2 clickGuiPos)
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("Copy"), false, () =>
                EditorGUIUtility.systemCopyBuffer = msg.Content ?? "");
            var turnId = msg.ClientTurnId ?? "";
            var hasTurnId = !string.IsNullOrEmpty(turnId);
            var hasTurn = hasTurnId && !_isStreaming;
            if (hasTurnId)
                menu.AddItem(new GUIContent("Copy Turn ID"), false, () =>
                    EditorGUIUtility.systemCopyBuffer = turnId);
            else
                menu.AddDisabledItem(new GUIContent("Copy Turn ID"), true);
            if (!string.IsNullOrEmpty(_activeSessionId))
                menu.AddItem(new GUIContent("Copy Session ID"), false, () =>
                    EditorGUIUtility.systemCopyBuffer = _activeSessionId);
            menu.AddSeparator("");
            if (hasTurn)
            {
                menu.AddItem(new GUIContent("Rewind to Here"), false, () =>
                    RewindOrForkTurn(turnId, fork: false));
                menu.AddItem(new GUIContent("Fork from Here"), false, () =>
                    RewindOrForkTurn(turnId, fork: true));
            }
            else
            {
                var hint = _isStreaming ? " (turn still streaming)" : " (no turn id)";
                menu.AddDisabledItem(new GUIContent("Rewind to Here" + hint), true);
                menu.AddDisabledItem(new GUIContent("Fork from Here" + hint), true);
            }
            // position + window-local mouse position, shifted up ~100px to
            // compensate for the EditorWindow title/tab chrome offset.
            var screenPos = new Vector2(position.x + clickGuiPos.x, position.y + clickGuiPos.y - 100f);
            menu.DropDown(new Rect(screenPos, Vector2.zero));
        }

        private void RewindOrForkTurn(string clientTurnId, bool fork)
        {
            if (_bridge?.IsInitialized != true || string.IsNullOrEmpty(clientTurnId)) return;
            var action = fork ? "fork_turn" : "rewind_turn";
            _statusText = fork ? "Forking…" : "Rewinding…";
            PieDiagnostics.Verbose($"[PieChatWindow] {action} {clientTurnId}");
            if (!_bridge.SendToJs(action, JsonUtility.ToJson(new TurnRefPayload { clientTurnId = clientTurnId })))
            {
                _statusText = fork ? "Fork failed — bridge rejected the request" : "Rewind failed — bridge rejected the request";
                AddSystemMessage($"⚠ {(fork ? "Fork" : "Rewind")} was not delivered (bridge rejected it — see Console).");
                return;
            }
            RefreshSessions();
        }

        private void DrawInput()
        {
            CheckInteractionTimeout();

            if (_bridge?.IsInitialized != true)
            {
                EditorGUILayout.HelpBox(
                    $"Bridge not connected.\nError: {_bridge?.LastError ?? "unknown"}\nClick Reconnect in toolbar.",
                    MessageType.Error);
            }

            DrawInlineStatusBar();
            DrawQueuedMessages();
            DrawPendingInteractionPanel();
            DrawPendingImageAttachments();

            EditorGUILayout.BeginHorizontal();
            GUI.SetNextControlName("PieInput");
            GUI.enabled = _pendingInteraction == null || _pendingInteraction.completed;
            _inputText = EditorGUILayout.TextArea(_inputText, GUILayout.Height(60), GUILayout.ExpandWidth(true));

            var canSend = (_pendingInteraction == null || _pendingInteraction.completed)
                && !string.IsNullOrWhiteSpace(_inputText)
                && _bridge?.IsInitialized == true;
            var estimatedInputTokens = EstimateTextTokens(_inputText);

            EditorGUILayout.BeginVertical(GUILayout.Width(60));
            if (GUILayout.Button(new GUIContent("Img", "Attach images to the next message"), EditorStyles.miniButton, GUILayout.Width(55), GUILayout.Height(18)))
            {
                var picked = EditorUtility.OpenFilePanelWithFilters("Attach image", "", new[] { "Image files", "png,jpg,jpeg" });
                if (!string.IsNullOrEmpty(picked) && _pendingImagePaths.Count < MaxImageAttachments)
                    _pendingImagePaths.Add(picked);
                GUI.FocusControl("PieInput");
            }
            GUI.enabled = canSend;
            var sendLabel = _isStreaming ? "Queue" : "Send";
            if (GUILayout.Button(sendLabel, GUILayout.Width(55), GUILayout.Height(40)))
            {
                if (_isStreaming)
                {
                    _queuedMessages.Add(_inputText.Trim());
                    _inputText = "";
                    _statusText = $"Queued ({_queuedMessages.Count} pending)";
                    GUI.FocusControl("PieInput");
                }
                else
                {
                    SendMessage();
                    GUI.FocusControl("PieInput");
                }
            }
            GUI.enabled = true;
            if (_isStreaming)
            {
                if (GUILayout.Button("✕", GUILayout.Width(55), GUILayout.Height(18)))
                    AbortCurrentTurn();
            }
            EditorGUILayout.EndVertical();
            GUI.enabled = true;
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (estimatedInputTokens > 0)
                GUILayout.Label($"Next send ~{FormatTokenCount(estimatedInputTokens)} tok", EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.LabelField("Ctrl+Enter to send", EditorStyles.centeredGreyMiniLabel);

            // Keyboard shortcut
            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Return && e.control && canSend)
            {
                SendMessage();
                e.Use();
            }
        }

        private void DrawQueuedMessages()
        {
            if (_queuedMessages.Count == 0) return;
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"Queue ({_queuedMessages.Count})", EditorStyles.miniBoldLabel, GUILayout.Width(80));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Clear", EditorStyles.miniButton, GUILayout.Width(40)))
            {
                _queuedMessages.Clear();
                _statusText = "Queue cleared";
            }
            EditorGUILayout.EndHorizontal();
            for (int i = 0; i < _queuedMessages.Count; i++)
            {
                EditorGUILayout.BeginHorizontal();
                var preview = _queuedMessages[i];
                if (preview.Length > 80) preview = preview.Substring(0, 77) + "…";
                EditorGUILayout.LabelField($"  {i + 1}. {preview}", EditorStyles.miniLabel);
                if (GUILayout.Button("✕", EditorStyles.miniButton, GUILayout.Width(18)))
                {
                    _queuedMessages.RemoveAt(i);
                    i--;
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndVertical();
        }

        private void TryDequeueNextMessage()
        {
            if (_isStreaming || _queuedMessages.Count == 0) return;
            var next = _queuedMessages[0];
            _queuedMessages.RemoveAt(0);
            _statusText = _queuedMessages.Count > 0 ? $"Sending queued ({_queuedMessages.Count} more)" : "Sending queued message";
            _inputText = next; // Route through SendMessage so attachments etc. are handled
            SendMessage();
        }

        private void DrawInlineStatusBar()
        {
            EditorGUILayout.BeginHorizontal();

            var spinner = _isStreaming ? GetSpinnerFrame() : " ";
            var spinnerStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = _isStreaming ? new Color(0.95f, 0.8f, 0.35f) : Color.gray }
            };
            GUILayout.Label(spinner, spinnerStyle, GUILayout.Width(16));

            var statusStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                wordWrap = false,
                clipping = TextClipping.Clip,
                normal = { textColor = new Color(0.75f, 0.78f, 0.82f) }
            };
            GUILayout.Label(string.IsNullOrEmpty(_statusText) ? "Idle" : _statusText, statusStyle, GUILayout.ExpandWidth(true));

            EditorGUILayout.EndHorizontal();
            GUILayout.Space(2f);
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

        // ─── Messaging ────────────────────────────────────────────────────────
        private const int MaxImageAttachments = 4;
        private const int MaxImageEdge = 1568;
        private readonly List<string> _pendingImagePaths = new List<string>();

        private void DrawPendingImageAttachments()
        {
            if (_pendingImagePaths.Count == 0)
                return;
            EditorGUILayout.BeginHorizontal();
            var snapshot = new List<string>(_pendingImagePaths);
            foreach (var path in snapshot)
            {
                var name = System.IO.Path.GetFileName(path);
                if (GUILayout.Button($"📎 {name} ✕", EditorStyles.miniButton))
                    _pendingImagePaths.Remove(path);
            }
            EditorGUILayout.EndHorizontal();
        }

        private sealed class ImageAttachment
        {
            public string base64;
            public string mimeType;
            public int width;
            public int height;
        }

        /// <summary>
        /// Loads an image for sending: passes small images through untouched,
        /// downscales oversized ones to the model-friendly edge and re-encodes
        /// as JPEG to keep the bridge payload bounded.
        /// </summary>
        private static ImageAttachment PrepareImageAttachment(string path)
        {
            var bytes = File.ReadAllBytes(path);
            var isJpeg = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!texture.LoadImage(bytes))
            {
                UnityEngine.Object.DestroyImmediate(texture);
                return null;
            }
            try
            {
                var longest = Mathf.Max(texture.width, texture.height);
                if (bytes.Length <= 1_500_000 && longest <= MaxImageEdge)
                {
                    return new ImageAttachment
                    {
                        base64 = Convert.ToBase64String(bytes),
                        mimeType = isJpeg ? "image/jpeg" : "image/png",
                        width = texture.width,
                        height = texture.height,
                    };
                }
                var scale = Mathf.Min(1f, MaxImageEdge / (float)longest);
                var w = Mathf.Max(1, Mathf.RoundToInt(texture.width * scale));
                var h = Mathf.Max(1, Mathf.RoundToInt(texture.height * scale));
                var temp = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
                var previous = RenderTexture.active;
                Texture2D resized = null;
                try
                {
                    Graphics.Blit(texture, temp);
                    RenderTexture.active = temp;
                    resized = new Texture2D(w, h, TextureFormat.RGBA32, false);
                    resized.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                    resized.Apply(false);
                    var encoded = resized.EncodeToJPG(85);
                    return new ImageAttachment
                    {
                        base64 = Convert.ToBase64String(encoded),
                        mimeType = "image/jpeg",
                        width = w,
                        height = h,
                    };
                }
                finally
                {
                    // Encode runs inside the try so the temporary texture is
                    // destroyed on every path, including encoding failures.
                    if (resized != null) UnityEngine.Object.DestroyImmediate(resized);
                    RenderTexture.active = previous;
                    RenderTexture.ReleaseTemporary(temp);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        private void SendMessage()
        {
            if (string.IsNullOrWhiteSpace(_inputText) && _pendingImagePaths.Count == 0) return;
            if (_bridge?.IsInitialized != true) return;

            var draftText = _inputText;
            var text = string.IsNullOrWhiteSpace(_inputText) ? "(see attached images)" : _inputText.Trim();
            var pendingImagePaths = new List<string>(_pendingImagePaths);
            var attachments = new List<ImageAttachment>();
            var failedAttachments = 0;
            foreach (var path in pendingImagePaths)
            {
                try
                {
                    var attachment = PrepareImageAttachment(path);
                    if (attachment != null) attachments.Add(attachment);
                    else failedAttachments += 1;
                }
                catch (Exception ex)
                {
                    PieDiagnostics.Warning($"[Chat] Failed to load image {path}: {ex.Message}");
                    failedAttachments += 1;
                }
            }
            _pendingImagePaths.Clear();

            var displayText = attachments.Count > 0
                ? $"{text}\n📎 {attachments.Count} image(s) attached"
                : text;
            var transcriptCountBeforeSend = _messages.Count;
            AddMessage("user", displayText);

            var json = JsonUtility.ToJson(new SendMessagePayload
            {
                content = text,
                images = attachments.Count > 0 ? attachments.ConvertAll(a => new SendMessageImage
                {
                    data = a.base64,
                    mimeType = a.mimeType,
                    width = a.width,
                    height = a.height,
                }).ToArray() : null,
            });

            _isStreaming = true;
            _statusText = "Thinking...";
            var previousLastSubmittedInputText = _lastSubmittedInputText;
            _lastSubmittedInputText = text;

            // Placeholder
            _messages.Add(new ChatMessage("assistant", "…")
            {
                IsRunning = true,
            });
            if (!_bridge.SendToJs("send_message", json))
            {
                // Transport rejected the payload before ownership crossed the
                // bridge. Roll back this attempt exactly: no phantom transcript,
                // no lost attachment selection, and no synthetic image-only draft.
                _isStreaming = false;
                if (_messages.Count > transcriptCountBeforeSend)
                    _messages.RemoveRange(transcriptCountBeforeSend, _messages.Count - transcriptCountBeforeSend);
                _pendingImagePaths.Clear();
                _pendingImagePaths.AddRange(pendingImagePaths);
                _lastSubmittedInputText = previousLastSubmittedInputText;
                _statusText = "Send failed — bridge rejected the message (see Console)";
                AddSystemMessage("⚠ Your message was not delivered (the bridge rejected it — see Console). Reconnect the bridge and try again.");
                _inputText = draftText;
                return;
            }
            _inputText = "";
            ScrollToBottomSoon();
        }

        private void AbortCurrentTurn()
        {
            if (_bridge?.IsInitialized != true) return;
            _bridge.SendToJs("abort", "{}");
            _isStreaming = false;
            ClearRunningMessages();
            _statusText = "Aborted";
        }

        private void ClearRunningMessages()
        {
            if (_messages == null) return;
            for (var i = 0; i < _messages.Count; i++)
            {
                if (_messages[i] != null && _messages[i].IsRunning)
                    _messages[i].IsRunning = false;
            }
        }

        private bool _repaintScheduled = false;

        private void ScheduleRepaint()
        {
            if (_repaintScheduled) return;
            _repaintScheduled = true;
            EditorApplication.delayCall += () =>
            {
                _repaintScheduled = false;
                Repaint();
            };
        }

        private void ScheduleStreamingRepaint()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now - _lastRepaintTime <= 0.1) return;
            _lastRepaintTime = now;
            ScheduleRepaint();
        }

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
                    HandleMessageUpdate(json);
                    ScheduleStreamingRepaint();
                    return;
                case "thinking_event":  HandleThinkingEvent(json); break;
                case "message_metrics": HandleMessageMetrics(json); break;
                case "state_event":     HandleStateEvent(json);    break;
                case "tool_start":      HandleToolStart(json);     break;
                case "tool_end":        HandleToolEnd(json);       break;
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
                if (_messages.Count == 0) return;
                var last = _messages[_messages.Count - 1];

                // After tool use, the last message is "tool" — need a new assistant bubble
                if (last.Role != "assistant")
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

        // ─── Data ─────────────────────────────────────────────────────────────
        private class ChatMessage
        {
            public string Role;
            public string Content;
            public string ClientTurnId;
            public string PresentationItemId;
            public string Title;
            public string Summary;
            public string ArgsText;
            public string ArgsSummary;
            public string ToolName;
            public string ToolCallId;
            public string ImagePath;
            public int InputTokens;
            public int OutputTokens;
            public int CacheReadTokens;
            public int CacheWriteTokens;
            public int TotalTokens;
            public bool IsEstimatedUsage;
            public bool IsCompact;
            public bool IsRunning;
            public bool IsError;
            public bool IsExpanded;
            public readonly PieChatMarkdown Markdown = new PieChatMarkdown();
            public ChatMessage(string role, string content) { Role = role; Content = content; }
        }

        [Serializable]
        private class SkillInfo
        {
            public string name;
            public string description;
            public string source;
            public string path;
        }

        [Serializable]
        private class SkillsPayload
        {
            public SkillInfo[] skills;
        }

        [Serializable]
        private class SessionInfo
        {
            public string id;
            public string title;
            public string createdAt;
            public string updatedAt;
            public string parentSessionId;
            public string provider;
            public string modelId;
            public int messageCount;
        }

        [Serializable]
        private class SessionsPayload
        {
            public string requestId;
            public string error;
            public SessionInfo[] sessions;
        }

        [Serializable]
        private class SessionSyncPayload
        {
            public string id;
            public string title;
            public int messageCount;
            public SessionSyncMessage[] messages;
            public PieTimelineItem[] timelineItems;
            public TodoStateItem[] todoState;
            // schemaVersion 2 incremental fields: baseMessageCount > 0 marks
            // an incremental frame extending that many already-synced
            // messages (messages then carries only the suffix); "full" marks
            // a recovery/resync answer that must rebuild the transcript.
            public int baseMessageCount;
            public bool full;
        }

        [Serializable]
        private class TodoStateItem
        {
            public int id;
            public string title;
            public string description;
            public string status;
        }

        [Serializable]
        private class ResyncPresentationPayload
        {
            public string itemId;
            public long lastSeq;
        }

        // Hand-rolled JSON escaping (backslash/quote/LF/CR only) cannot carry
        // TAB or other control characters: JSON.parse then rejects the whole
        // payload and the prompt is silently lost. Serialize typed payloads
        // with JsonUtility instead of interpolating strings.
        [Serializable]
        private class SendMessagePayload
        {
            public string content;
            public SendMessageImage[] images;
        }

        [Serializable]
        private class SendMessageImage
        {
            public string data;
            public string mimeType;
            public int width;
            public int height;
        }

        [Serializable]
        private class TurnRefPayload
        {
            public string clientTurnId;
        }

        [Serializable]
        private class SetConfigPayload
        {
            public string apiKey;
            public string provider;
            public string model;
            public string baseUrl;
            public string apiProtocol;
            public string thinkingLevel;
            public string webSearchMode;
            public bool verboseLogs;
        }

        [Serializable]
        private class TodoToolDetailsPayload
        {
            public string action;
            public TodoStateItem[] todos;
            public TodoStateItem[] completedTodos;
            public bool autoCleared;
            public string error;
        }

        [Serializable]
        private class SessionSyncMessage
        {
            public string clientTurnId;
            public string presentationItemId;
            public string role;
            public string displayContent;
            public string toolName;
            public string toolCallId;
            public string argsJson;
            public string effectiveArgsJson;
            public string detailsJson;
            public bool isError;
            public string errorMessage;
            public string stopReason;
            public SessionSyncUsage usage;
            public SessionSyncContent[] content;
        }

        [Serializable]
        private class SessionSyncUsage
        {
            public int input;
            public int output;
            public int cacheRead;
            public int cacheWrite;
            public int totalTokens;
            public bool estimated;
        }

        [Serializable]
        private class MessageMetricsPayload
        {
            public string role;
            public SessionSyncUsage usage;
        }

        [Serializable]
        private class SessionSyncContent
        {
            public string type;
            public string text;
            public string toolCallId;
            public string toolName;
            public string argsJson;
        }

        private class PendingInteraction
        {
            public PieInteractionRequest request;
            public double openedAt;
            public int selectedIndex;
            public string value;
            public bool completed;
            public string responseJson;
        }
    }
}
