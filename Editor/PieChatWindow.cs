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
    public partial class PieChatWindow : EditorWindow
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
        private double _streamStartedAt = 0;
        private double _lastStreamActivityAt = 0;
        private bool _sawStreamOutputThisTurn = false;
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
        private const string PREF_LEGACY_SESSIONS_HINT_PREFIX = "Pie_LegacySessionsHint_";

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
            public string thinkingLevel;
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
            PieHostBridge.Unregister("pie.interaction", HandleInteractionHostCall);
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
            _streamStartedAt = 0;
            _lastStreamActivityAt = 0;
            _sawStreamOutputThisTurn = false;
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
                CheckLegacyProjectSessionsHint();
                if (_autoResume && HasRecoverySnapshot())
                    ScheduleRecoveryRestore(PieChatSessionRecovery.RestoreDelaySeconds);
            }

            RefreshSessions();
        }

        private void NoteStreamActivity()
        {
            _lastStreamActivityAt = EditorApplication.timeSinceStartup;
            _sawStreamOutputThisTurn = true;
        }

        private string FormatToolbarStatusText()
        {
            if (_isStreaming && _streamStartedAt > 0)
            {
                var now = EditorApplication.timeSinceStartup;
                if (!_sawStreamOutputThisTurn)
                {
                    var waitSec = (int)Math.Max(0, Math.Floor(now - _streamStartedAt));
                    if (waitSec >= 20) return $"Slow gateway ({waitSec}s) — Abort anytime";
                    if (waitSec >= 3) return $"Waiting for gateway ({waitSec}s)...";
                }
                else if (_lastStreamActivityAt > 0)
                {
                    var idleSec = (int)Math.Max(0, Math.Floor(now - _lastStreamActivityAt));
                    if (idleSec >= 8) return $"Streaming idle ({idleSec}s)...";
                }
            }
            return _statusText;
        }

        private static string ComputeStableHashHex(string input)
        {
            unchecked
            {
                uint hash = 2166136261u;
                var normalized = (input ?? "").ToLowerInvariant();
                for (var i = 0; i < normalized.Length; i++)
                {
                    hash ^= normalized[i];
                    hash *= 16777619u;
                }
                return hash.ToString("X8");
            }
        }

        private void CheckLegacyProjectSessionsHint()
        {
            try
            {
                var projectRoot = Directory.GetParent(Application.dataPath)?.FullName;
                if (string.IsNullOrEmpty(projectRoot)) return;
                var prefKey = PREF_LEGACY_SESSIONS_HINT_PREFIX + ComputeStableHashHex(projectRoot);
                if (EditorPrefs.GetBool(prefKey, false)) return;

                var legacyDir = Path.Combine(projectRoot, ".pie", "sessions");
                if (!Directory.Exists(legacyDir)) return;

                var currentDir = PieProjectPaths.GetSessionsDirectory();
                var legacyFull = Path.GetFullPath(legacyDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var currentFull = string.IsNullOrEmpty(currentDir)
                    ? ""
                    : Path.GetFullPath(currentDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(legacyFull, currentFull, StringComparison.OrdinalIgnoreCase)) return;

                var hasEntries = Directory.GetFileSystemEntries(legacyDir).Length > 0;
                if (!hasEntries) return;

                EditorPrefs.SetBool(prefKey, true);
                var notice = $"Legacy sessions folder detected at .pie/sessions. Pie now stores sessions in {currentDir}; .pie/sessions is no longer read and can be deleted manually after verifying you no longer need it.";
                PieDiagnostics.Info("[PieChatWindow] " + notice);
                AddSystemMessage("ℹ " + notice);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieChatWindow] Legacy sessions check skipped: {ex.Message}");
            }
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
            _streamStartedAt = 0;
            _lastStreamActivityAt = 0;
            _sawStreamOutputThisTurn = false;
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
    }
}
