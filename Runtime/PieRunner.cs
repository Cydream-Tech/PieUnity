using System;
using UnityEngine;
using System.Collections.Generic;

namespace Pie
{
    /// <summary>
    /// Runtime-first entrypoint for Pie Agent.
    /// Attach this component in scene and drive the agent from game code/UI.
    /// </summary>
    public partial class PieRunner : MonoBehaviour
    {
        public static PieRunner ActiveRunner { get; private set; }

        /// <summary>Raw JSON of the most recent skills_list event from the JS
        /// runtime (empty until the first scan completes). The player smoke
        /// uses it to prove the JS runtime scanned the skill filesystem
        /// layers through puerts-fs in THIS player.</summary>
        internal string LastSkillsListJson { get; private set; } = "";
        private PieBridge _bridge;
        private bool _callerTickActive;
        // RPC retains the latest visible answer; delta comparison is per response.
        private string _lastAssistantText = "";
        private string _assistantDeltaText = "";
        private long _runtimeRpcEventVersion;
        private readonly List<DevRpcMessagePayload> _devRpcMessages = new List<DevRpcMessagePayload>();
        private readonly PiePresentationJournal _presentationJournal = new PiePresentationJournal();
        private readonly Dictionary<string, int> _timelineItemIndices = new Dictionary<string, int>();
        private PieSessionSnapshot _timelineIndexSession;
        private string _runtimeStatusText = "Idle";
        private bool _runtimeIsStreaming;
        private string _lastStructuredErrorMessage = "";
        [SerializeField] private string _projectRootOverride = "";
        [SerializeField] private PieSettings _settingsOverride;

        private void OnEnable()
        {
            if (_bridge != null && !_callerTickActive)
            {
                PieBridge.SetCallerTickActive(_bridge, true);
                _callerTickActive = true;
            }
        }

        private void OnDisable()
        {
            _bridge?.TickPerformance.SetEnabled(false);
            CancelConfirmations();
            if (_bridge?.IsInitialized == true) _bridge.SendToJs("abort", "{}");
            if (_bridge != null && _callerTickActive)
            {
                PieBridge.SetCallerTickActive(_bridge, false);
                _callerTickActive = false;
            }
        }

        public PieBridge Bridge => _bridge;
        public bool IsReady => _bridge?.IsInitialized == true;
        public string ProjectRootOverride => _projectRootOverride;
        public PieSettings SettingsOverride => _settingsOverride;
        public string ActiveSessionId { get; private set; } = "";
        public PieSessionSnapshot CurrentSession { get; private set; }
        public PieAgentStatus CurrentStatus { get; private set; } = new PieAgentStatus();

        public event Action<string> OnAssistantMessage;
        public event Action<string> OnAssistantDelta;
        public event Action<string> OnToolStart;
        public event Action<string, string> OnToolEnd;
        public event Action<string> OnTurnEndDetailed;
        public event Action OnTurnEnd;
        public event Action<string> OnError;
        public event Action<PieTimelineItem> OnTimelineItemChanged;
        public event Action<PieSessionSnapshot> OnSessionChanged;
        public event Action<PieSessionBindingResult> OnSessionBindingResult;

        [Serializable]
        public sealed class PieSessionBindingResult
        {
            public string requestId;
            public string operation;
            public string requestedSessionId;
            public string sessionId;
            public bool ok;
            public string code;
        }
        public event Action<PieAgentStatus> OnStatusChanged;
        public event Action<PieTurnResult> OnTurnFinished;
        public event Action<PieRuntimeError> OnRuntimeError;

        [Serializable]
        private class RunnerStatePayload
        {
            public bool isReady;
            public string projectRootOverride;
            public bool hasSettingsOverride;
            public string lastAssistantText;
            public bool isStreaming;
            public bool isBusy;
            public string statusText;
            public int messageCount;
            public string mode;
        }

        [Serializable]
        private class DevTextPayload
        {
            public string text;
            public int limit = 20;
        }

        [Serializable]
        private class InstallSkillPayload
        {
            public string name;
            public string content;
        }

        [Serializable]
        private class SkillsListPayload
        {
            public SkillsListEntry[] skills;
        }

        [Serializable]
        private class SkillsListEntry
        {
            public string name;
        }

        [Serializable]
        private class DevRpcMessagesPayload
        {
            public DevRpcMessagePayload[] messages;
        }

        [Serializable]
        private class DevRpcMessagePayload
        {
            public string role;
            public string title;
            public string content;
            public string summary;
            public bool isRunning;
            public bool isError;
        }

        private void Awake()
        {
            ActiveRunner = this;
            RecoverInterruptedSkillInstalls();
            PieDevRpcDispatcher.InitializeMainThread();
            PieDevRpcServer.Start();
            PieHostBridge.Register("pie.interaction", HandleInteractionHostCall);
            PieHostBridge.Register("pie.dev_rpc", PieDevRpc.InvokeHostCall);
            PieHostBridge.Register("pie.host_bridge", PieHostBridge.InvokeHostBridge);
            RegisterDevRpcMethods();
            PieUnityCapabilitiesBootstrap.InitializeRuntime(this);
            InitializeBridge();
        }

        private bool InitializeBridge()
        {
            // Acquire a lease on the shared PieBridge so independent PieAgents
            // survive PieRunner startup/teardown, while transferring Tick() driving
            // to MonoBehaviour.Update (zero double-ticking).
            var projectRoot = string.IsNullOrWhiteSpace(_projectRootOverride)
                ? null
                : _projectRootOverride;

            var driveFromUpdate = isActiveAndEnabled;
            _bridge = PieBridge.AcquireShared(projectRoot, _settingsOverride, drivenByCallerUpdate: driveFromUpdate);
            if (_bridge == null || !_bridge.IsInitialized)
            {
                var err = _bridge?.LastError ?? PieBridge.LastInitializationError ?? "Bridge init failed";
                if (_bridge != null)
                {
                    PieBridge.ReleaseShared(_bridge, wasDrivenByCallerUpdate: driveFromUpdate);
                    _bridge = null;
                }
                _callerTickActive = false;
                PieDiagnostics.Error($"[PieRunner] {err}");
                OnError?.Invoke(err);
                return false;
            }

            _callerTickActive = driveFromUpdate;
            _bridge.OnJsEvent += HandleJsEvent;
            return true;
        }

        private void Update()
        {
            var perf = _bridge?.TickPerformance;
            perf?.BeginRunnerFrame();
            bool complete = false;
            try
            {
                try
                {
                    perf?.BeginRunnerStage(PieTickPerformanceMonitor.StageDispatcher);
                    PieDevRpcDispatcher.Tick(); // May invoke JS independently of PieBridge.Tick.
                }
                finally { perf?.EndRunnerStage(); }
                try
                {
                    perf?.BeginRunnerStage(PieTickPerformanceMonitor.StageHeartbeat);
                    PieUnityCapabilitiesBootstrap.HeartbeatRuntime();
                }
                finally { perf?.EndRunnerStage(); }
                try
                {
                    perf?.BeginRunnerStage(PieTickPerformanceMonitor.StageBridge);
                    _bridge?.Tick();
                }
                finally { perf?.EndRunnerStage(); }
                complete = true;
            }
            finally { perf?.EndRunnerFrame(complete); }
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused) PieWebSocketBridge.CancelAll();
        }

        private void OnDestroy()
        {
            CancelConfirmations(clearEntries: true);
            if (ActiveRunner == this)
                ActiveRunner = null;
            PieUnityCapabilitiesBootstrap.ShutdownRuntime();
            PieHostBridge.Unregister("pie.interaction", HandleInteractionHostCall);
            UnregisterDevRpcMethods();
#if UNITY_EDITOR
            PieUnityCapabilitiesBootstrap.InitializeEditor();
#else
            // Stop only the DevRpc listener here; shared HTTP/File transport
            // cancellation belongs to the final PieBridge lease disposal so
            // surviving PieAgent/PieDecider instances keep their in-flight streams.
            PieDevRpcServer.Stop(cancelSharedTransports: false);
            PieHostBridge.Unregister("pie.dev_rpc");
            PieHostBridge.Unregister("pie.host_bridge");
#endif
            if (_bridge == null) return;
            _bridge.OnJsEvent -= HandleJsEvent;
            PieBridge.ReleaseShared(_bridge, wasDrivenByCallerUpdate: _callerTickActive);
            _callerTickActive = false;
            _bridge = null;
        }

        private void RegisterDevRpcMethods()
        {
            // Raw /rpc endpoints (legacy dispatch fallback). Capability-manifest
            // registrations for the runner live in PieSettings.RegisterRuntimeCapabilities
            // so editor and player tooling discover them through one source.
            PieDevRpc.Register("runner.get_state", _ => BuildRuntimeRpcStateJson());
            PieDevRpc.Register("runner.send_message", argsJson => DevRpcChatSend(argsJson));
            PieDevRpc.Register("runner.abort", _ => { Abort(); return BuildRuntimeRpcStateJson(); });
            PieDevRpc.Register("runner.reload_skills", _ => "{\"dispatched\":" + (ReloadSkills() ? "true" : "false") + "}");
            PieDevRpc.Register("runner.install_skill", argsJson =>
            {
                var payload = JsonUtility.FromJson<InstallSkillPayload>(argsJson ?? "{}") ?? new InstallSkillPayload();
                return InstallSkill(payload.name, payload.content);
            });
        }

        private void UnregisterDevRpcMethods()
        {
            PieDevRpc.Unregister("runner.get_state");
            PieDevRpc.Unregister("runner.send_message");
            PieDevRpc.Unregister("runner.abort");
            PieDevRpc.Unregister("runner.reload_skills");
            PieDevRpc.Unregister("runner.install_skill");
        }

        public bool SetConfig(string apiKey, string provider = null, string model = null, string baseUrl = null)
        {
            if (_bridge?.IsInitialized != true) return false;

            var safeApiKey = EscapeJsonString(apiKey ?? "");
            var safeProvider = EscapeJsonString(provider ?? "");
            var safeModel = EscapeJsonString(model ?? "");
            var safeBaseUrl = EscapeJsonString(baseUrl ?? "");
            var json = $"{{\"apiKey\":\"{safeApiKey}\",\"provider\":\"{safeProvider}\",\"model\":\"{safeModel}\",\"baseUrl\":\"{safeBaseUrl}\"}}";
            return _bridge.SendToJs("set_config", json);
        }

        // Scoped to synchronous SendToJs callbacks; nested sends restore their
        // own optimistic snapshot before notifying OnRuntimeError listeners.
        private Action<PieRuntimeError> _restoreRejectedRuntimeSend;

        public bool SendChatMessage(string content)
        {
            return SendChatMessage(new PieChatRequest
            {
                content = content ?? "",
                displayContent = content ?? "",
            });
        }

        /// <summary>False on transport failure or a matching synchronous request
        /// rejection. True is not a promise of successful model completion; observe
        /// OnRuntimeError/OnTurnFinished for accepted-turn outcomes.</summary>
        public bool SendChatMessage(PieChatRequest request)
        {
            if (_bridge?.IsInitialized != true || request == null) return false;
            request.content = request.content ?? "";
            request.displayContent = string.IsNullOrEmpty(request.displayContent)
                ? request.content
                : request.displayContent;
            request.clientTurnId = string.IsNullOrWhiteSpace(request.clientTurnId)
                ? Guid.NewGuid().ToString("N") : request.clientTurnId.Trim();
            var json = JsonUtility.ToJson(request);
            var bridge = _bridge;
            var eventVersion = _runtimeRpcEventVersion;
            var previousRows = _devRpcMessages.ToArray(); // bounded to 200; also undo trimming on rejection
            var previousText = _lastAssistantText;
            var previousDelta = _assistantDeltaText;
            var previousStatus = _runtimeStatusText;
            var wasStreaming = _runtimeIsStreaming;
            // A queued/steering submission does not start a new assistant response.
            if (!_runtimeIsStreaming)
            {
                _lastAssistantText = "";
                _assistantDeltaText = "";
            }
            AddDevRpcMessage("user", "", request.displayContent, "", false, false);
            _runtimeStatusText = "Sending message";
            _runtimeIsStreaming = true;
            Action restore = () =>
            {
                _devRpcMessages.Clear();
                _devRpcMessages.AddRange(previousRows);
                _lastAssistantText = previousText;
                _assistantDeltaText = previousDelta;
                _runtimeStatusText = previousStatus;
                _runtimeIsStreaming = wasStreaming;
            };
            var rejected = false;
            var previousRestore = _restoreRejectedRuntimeSend;
            _restoreRejectedRuntimeSend = error =>
            {
                if (ReferenceEquals(_bridge, bridge)
                    && string.Equals(error.clientTurnId ?? "", request.clientTurnId.Trim(), StringComparison.Ordinal))
                {
                    rejected = true;
                    restore();
                }
            };
            try
            {
                var dispatched = bridge.SendToJs("send_message", json);
                // A transport rejection with no callback restores the same snapshot.
                if (!dispatched && _runtimeRpcEventVersion == eventVersion && ReferenceEquals(_bridge, bridge))
                    restore();
                return dispatched && !rejected;
            }
            finally { _restoreRejectedRuntimeSend = previousRestore; }
        }

        public bool ResumeSession(string sessionId, bool recoverInterrupted = false)
            => ResumeSession(sessionId, recoverInterrupted, null);

        /// <summary>True means dispatch only. Await OnSessionBindingResult for requestId.</summary>
        public bool ResumeSession(string sessionId, bool recoverInterrupted, string requestId)
        {
            if (_bridge?.IsInitialized != true || string.IsNullOrWhiteSpace(sessionId)) return false;
            var payload = new ResumeSessionPayload
            {
                sessionId = sessionId.Trim(),
                recoverInterrupted = recoverInterrupted,
                requestId = requestId,
            };
            _runtimeStatusText = "Loading session";
            return _bridge.SendToJs("resume_session", JsonUtility.ToJson(payload));
        }

        public bool NewSession() => NewSession(null);

        /// <summary>True means dispatch only. Await OnSessionBindingResult for requestId.</summary>
        public bool NewSession(string requestId)
        {
            if (_bridge?.IsInitialized != true) return false;
            AddDevRpcMessage("system", "", "/new", "Create new session", false, false);
            return _bridge.SendToJs("new_session", JsonUtility.ToJson(new ResumeSessionPayload { requestId = requestId }));
        }

        public bool ReloadExtensions()
        {
            if (_bridge?.IsInitialized != true) return false;
            return _bridge.SendToJs("reload_extensions", "{}");
        }

        /// <summary>Ask the JS runtime to rescan skill sources (filesystem
        /// layers + baked manifest) and re-emit skills_list.</summary>
        public bool ReloadSkills()
        {
            if (_bridge?.IsInitialized != true) return false;
            return _bridge.SendToJs("reload_skills", "{}");
        }
    }
}
