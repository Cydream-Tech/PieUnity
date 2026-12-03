#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace Pie
{
    public static class PieUnityCapabilitiesBootstrap
    {
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
        private static Func<string, string> _editorResumeSessionHandler;
        private static string _productName = "";
        private static string _unityProductName = "";
        private static string _applicationIdentifier = "";
        private static DateTime _nextEditorHeartbeatUtc = DateTime.MinValue;
        private static DateTime _nextRuntimeHeartbeatUtc = DateTime.MinValue;
        private static string _editorInstanceId = "";
        private static string _editorProjectPath = "";
        private static string _runtimeInstanceId = "";
        private static string _runtimeProjectPath = "";
        public static string ProductName => _productName;
        public static string UnityProductName => _unityProductName;
        public static string ApplicationIdentifier => _applicationIdentifier;

        [Serializable]
        private sealed class RuntimeInstallSkillPayload
        {
            public string name;
            public string content;
        }

        [Serializable]
        private sealed class TextPayload
        {
            public string text;
            public int limit = 20;
            public string sessionId;
            public string name;
        }

        [Serializable]
        private sealed class LogReadPayload
        {
            public string source = "active";
            public int tailLines = 200;
            public int maxBytes = 65536;
            public string contains = "";
        }

        [Serializable]
        private sealed class ScriptTaskPayload
        {
            public string taskId;
            public string reason;
        }

        public static void InitializeEditor()
        {
            var projectPath = GetProjectPath();
            _productName = DeriveProjectName(projectPath);
            CaptureUnityApplicationMetadata();
            _nextEditorHeartbeatUtc = DateTime.UtcNow.Add(HeartbeatInterval);
            var instanceId = BuildInstanceId(projectPath, "editor", _productName);
            _editorInstanceId = instanceId;
            _editorProjectPath = projectPath;
            PieUnityCapabilityRegistry.ConfigureContext(instanceId, projectPath, "editor");
            PieUnityInstanceRegistry.Register(instanceId, projectPath, _productName, "editor", PieDevRpcServer.Port, PieDevRpcServer.AuthToken, GetUnityProductName(), GetApplicationIdentifier());
            RegisterSharedCapabilities(isEditor: true);
            PieUnityEditorAuthoring.RegisterEditorTools();
        }

        public static void InitializeRuntime(PieRunner runner)
        {
            var projectPath = GetProjectPath(runner != null ? runner.ProjectRootOverride : null);
            _productName = DeriveProjectName(projectPath);
            CaptureUnityApplicationMetadata();
            _nextRuntimeHeartbeatUtc = DateTime.UtcNow.Add(HeartbeatInterval);
            var instanceId = BuildInstanceId(projectPath, "runtime", _productName);
            _runtimeInstanceId = instanceId;
            _runtimeProjectPath = projectPath;
            PieUnityCapabilityRegistry.ConfigureContext(instanceId, projectPath, "runtime");
            PieUnityInstanceRegistry.Register(instanceId, projectPath, _productName, "runtime", PieDevRpcServer.Port, PieDevRpcServer.AuthToken, GetUnityProductName(), GetApplicationIdentifier());
            RegisterSharedCapabilities(isEditor: false);
            RegisterRuntimeCapabilities(runner, projectPath);
        }

        public static void Heartbeat()
        {
            if (!string.IsNullOrWhiteSpace(_runtimeInstanceId))
            {
                HeartbeatRuntime();
                return;
            }

            HeartbeatEditor();
        }

        public static void HeartbeatEditor()
        {
            var now = DateTime.UtcNow;
            if (now < _nextEditorHeartbeatUtc)
                return;

            _nextEditorHeartbeatUtc = now.Add(HeartbeatInterval);
            CaptureUnityApplicationMetadata();
            if (string.IsNullOrWhiteSpace(_editorInstanceId))
                return;
            PieUnityInstanceRegistry.Register(
                _editorInstanceId,
                _editorProjectPath,
                _productName,
                "editor",
                PieDevRpcServer.Port,
                PieDevRpcServer.AuthToken,
                GetUnityProductName(),
                GetApplicationIdentifier());
        }

        public static void HeartbeatRuntime()
        {
            var now = DateTime.UtcNow;
            if (now < _nextRuntimeHeartbeatUtc)
                return;

            _nextRuntimeHeartbeatUtc = now.Add(HeartbeatInterval);
            CaptureUnityApplicationMetadata();
            if (string.IsNullOrWhiteSpace(_runtimeInstanceId))
                return;
            PieUnityInstanceRegistry.Register(
                _runtimeInstanceId,
                _runtimeProjectPath,
                _productName,
                "runtime",
                PieDevRpcServer.Port,
                PieDevRpcServer.AuthToken,
                GetUnityProductName(),
                GetApplicationIdentifier());
        }

        public static void Shutdown()
        {
            ShutdownAll();
        }

        public static void ShutdownEditor()
        {
            if (string.IsNullOrWhiteSpace(_editorInstanceId))
                return;

            PieUnityInstanceRegistry.Unregister(_editorInstanceId);
            _editorInstanceId = "";
            _editorProjectPath = "";
            _nextEditorHeartbeatUtc = DateTime.MinValue;
        }

        public static void ShutdownRuntime()
        {
            PieBehaviorTreeRuntime.StopAll();
            if (string.IsNullOrWhiteSpace(_runtimeInstanceId))
                return;

            PieUnityInstanceRegistry.Unregister(_runtimeInstanceId);
            PieUnityCapabilityRegistry.UnregisterRuntimeRunnerCapabilities();
            _runtimeInstanceId = "";
            _runtimeProjectPath = "";
            _nextRuntimeHeartbeatUtc = DateTime.MinValue;
        }

        public static void ShutdownAll()
        {
            ShutdownRuntime();
            ShutdownEditor();
        }

        private static void RegisterSharedCapabilities(bool isEditor)
        {
            PieUnityCapabilityRegistry.RegisterRpc(
                "rpc.list",
                "rpc",
                "List registered low-level RPC methods.",
                isEditor ? "editor" : "runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => BuildRpcListJson());

            // The live PieBridge owns tick-probe data and registers legacy
            // PieDevRpc methods. Mirror those methods in the manifest-backed
            // registry as well: HTTP clients (pie-unity-rpc) select candidates by
            // manifest capability before issuing /rpc/<method>, so legacy-only
            // registrations are unreachable and surface as the historical
            // "Capability not found: perf.*" retry storms. Dispatch stays in
            // PieBridge/PieDevRpc; these wrappers only forward method/name and args.
            RegisterTickPerformanceCapabilities();

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_project_inspect",
                "unity",
                "Inspect the current Unity project/runtime context, including render pipeline, active scene, and AGENTS.md status.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => PieUnityContextSnapshot.BuildJson(isEditor, PieUnityCapabilityRegistry.ProjectPath),
                capabilityKind: "inspect");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_query",
                "unity",
                "Query Unity objects and return structured refs.",
                "editor+runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "scope", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "path", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "type", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "limit", type = "integer", required = false },
                },
                PieUnityHostRuntime.QueryJson,
                capabilityKind: "query");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_object_inspect",
                "unity",
                "Inspect one explicit Unity scene object ref returned by unity_scene_query or unity_scene_object_edit.",
                "editor+runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "target", type = "object", required = true },
                },
                PieUnityHostRuntime.InspectJson,
                capabilityKind: "inspect");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_object_edit",
                "unity",
                "Edit one Unity scene object with an explicit mutation patch. Supported actions: create_scene_object, destroy_scene_object, set_transform, set_active, set_parent, set_name, set_tag_layer, add_component, remove_component, set_component_enabled, set_component_property. Existing-object actions require an explicit target ref. Use unity_scene_query/unity_scene_object_inspect for reads.",
                "editor+runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "action", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "target", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "primitiveType", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "parentRef", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "parentName", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "active", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "tag", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "layer", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "componentType", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "enabled", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "propertyName", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "value", type = "any", required = false },
                    new PieUnityParameterDescriptor { name = "applyPosition", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "x", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "y", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "z", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "applyRotation", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "rotX", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "rotY", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "rotZ", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "applyScale", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "scaleX", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "scaleY", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "scaleZ", type = "number", required = false },
                },
                PieUnityHostRuntime.ApplyJson,
                capabilityKind: "mutate");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_log_read",
                "unity.log",
                "Read Unity/Pie logs for diagnostics. source may be active, editor, player, or pie. Use after compile/runtime errors instead of guessing.",
                "editor+runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "source", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "tailLines", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "maxBytes", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "contains", type = "string", required = false },
                },
                ReadUnityLogJson,
                capabilityKind: "inspect");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_refresh",
                "unity",
                "Refresh Unity host state. In the editor this refreshes assets; in runtime it is a no-op.",
                "editor+runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => PieUnityHostRuntime.RefreshJson(),
                capabilityKind: "host");

            RegisterScriptCapabilities();
            PieBehaviorTreeBootstrap.RegisterCapabilities(isEditor);
        }

        private static void RegisterTickPerformanceCapabilities()
        {
            // Registry handlers must return the RAW result JSON of the wrapped
            // legacy method, not its {ok,method,resultJson,error} envelope: the
            // registry/server layers treat any returned string as success, so a
            // failing or missing legacy handler would otherwise hide behind an
            // outer success. Throw on envelope failure so dispatch records a
            // handler failure (handlerInvoked=true) instead of falling through
            // or re-running side effects.
            Func<string, string> forward(string method)
            {
                return argsJson =>
                {
                    var envelopeJson = PieDevRpc.InvokeLegacyMethod(method, argsJson, "perf.capability");
                    var envelope = JsonUtility.FromJson<PieDevRpcEnvelope>(envelopeJson);
                    if (envelope == null || !envelope.ok)
                        throw new Exception(string.IsNullOrEmpty(envelope?.error) ? $"{method} failed" : envelope.error);
                    return string.IsNullOrEmpty(envelope.resultJson) ? "null" : envelope.resultJson;
                };
            }

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.set_enabled",
                "perf",
                "Enable or disable Pie tick performance probes on the live bridge owner.",
                "editor+runtime",
                false,
                false,
                null,
                new[] { new PieUnityParameterDescriptor { name = "enabled", type = "boolean", required = true } },
                forward("perf.set_enabled"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.get_report",
                "perf",
                "Read the live bridge owner's tick performance report.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.get_report"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.frames.get_report",
                "perf",
                "Read the bounded native-frame performance report.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.frames.get_report"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.frames.get_summary",
                "perf",
                "Read the bounded native-frame performance summary.",
                "editor+runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.frames.get_summary"),
                requiresMainThread: true);

            PieUnityCapabilityRegistry.RegisterRpc(
                "perf.reset",
                "perf",
                "Reset tick performance probes on the live bridge owner.",
                "editor+runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                forward("perf.reset"),
                requiresMainThread: true);
        }

        [Serializable]
        private sealed class PieDevRpcEnvelope
        {
            public bool ok;
            public string resultJson;
            public string error;
        }

        private static void RegisterRuntimeCapabilities(PieRunner runner, string projectPath)
        {
            if (runner == null)
                return;

            PieUnityCapabilityRegistry.RegisterRpc(
                "runner.get_state",
                "runtime",
                "Get current runtime runner state.",
                "runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => runner.BuildRuntimeRpcStateJson());

            PieUnityCapabilityRegistry.RegisterRpc(
                "runner.get_policy", "runtime", "Get the effective primary-agent permission policy.",
                "runtime", true, false, null, new PieUnityParameterDescriptor[0],
                _ => runner.GetRuntimePolicyJson());

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_send",
                "chat",
                "Send a chat message through the active runtime runner.",
                "runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "text", type = "string", required = true },
                },
                runner.DevRpcChatSend);

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_abort",
                "chat",
                "Abort the active runtime runner turn and return the runner state.",
                "runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => { runner.Abort(); return runner.BuildRuntimeRpcStateJson(); });

            // Tool kind (not rpc) so editor- and player-side callers use the
            // same `tool skills_install` syntax; runner-exclusive registration
            // unchanged (UnregisterRuntimeRunnerCapabilities still removes them).
            PieUnityCapabilityRegistry.RegisterTool(
                "skills_reload",
                "skills",
                "Rescan skill sources (filesystem layers + baked manifest) and re-emit the skill list.",
                "runtime",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => "{\"dispatched\":" + (runner.ReloadSkills() ? "true" : "false") + "}");

            PieUnityCapabilityRegistry.RegisterTool(
                "skills_install",
                "skills",
                "Install a skill into the player-writable layer (persistentDataPath/.agents/skills) and reload.",
                "runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "content", type = "string", required = true },
                },
                argsJson =>
                {
                    var payload = JsonUtility.FromJson<RuntimeInstallSkillPayload>(argsJson ?? "{}") ?? new RuntimeInstallSkillPayload();
                    return runner.InstallSkill(payload.name, payload.content);
                });

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_state",
                "chat",
                "Get runtime chat state.",
                "runtime",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => runner.BuildRuntimeRpcStateJson());

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_messages",
                "chat",
                "Get recent runtime chat messages.",
                "runtime",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "limit", type = "integer", required = false },
                },
                runner.DevRpcChatGetMessages);
        }

        public static void RegisterEditorWindowCapabilities(
            Func<string> getState,
            Func<string, string> send,
            Func<string, string> getMessages,
            Func<string, string> resumeSession)
        {
#if UNITY_EDITOR
            _editorResumeSessionHandler = resumeSession;
            PieUnityCapabilityRegistry.RegisterTool(
                "chat_send",
                "chat",
                "Send a chat message to Pie Chat.",
                "editor",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "text", type = "string", required = true },
                },
                send);

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_state",
                "chat",
                "Get Pie Chat state.",
                "editor",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => getState());

            PieUnityCapabilityRegistry.RegisterTool(
                "chat_get_messages",
                "chat",
                "Get recent Pie Chat messages.",
                "editor",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "limit", type = "integer", required = false },
                },
                getMessages);

            PieUnityCapabilityRegistry.RegisterTool(
                "session_new",
                "session",
                "Create a new session in Pie Chat.",
                "editor",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => send("{\"text\":\"/new\"}"));

            PieUnityCapabilityRegistry.RegisterTool(
                "session_resume",
                "session",
                "Resume a session by id in Pie Chat.",
                "editor",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "sessionId", type = "string", required = true },
                },
                ResumeSessionViaChat);

            PieUnityCapabilityRegistry.RegisterTool(
                "session_tree",
                "session",
                "Show the current session tree in Pie Chat.",
                "editor",
                false,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => send("{\"text\":\"/tree\"}"));

#endif
        }

        private static void RegisterScriptCapabilities()
        {
            PieUnityCapabilityRegistry.RegisterRpc(
                "unity_script_start", "unity.script", "Start an async Unity script task and return its taskId immediately.",
                "editor+runtime", false, false, null,
                new[] { new PieUnityParameterDescriptor { name = "script", type = "string", required = true } },
                StartUnityScriptRun);
            PieUnityCapabilityRegistry.RegisterRpc(
                "unity_script_status", "unity.script", "Get a script task status by taskId.",
                "editor+runtime", true, false, null,
                new[] { new PieUnityParameterDescriptor { name = "taskId", type = "string", required = true } },
                argsJson => GetUnityScriptRunStatus(ReadScriptTaskPayload(argsJson).taskId));
            PieUnityCapabilityRegistry.RegisterRpc(
                "unity_script_cancel", "unity.script", "Cancel a running script task by taskId.",
                "editor+runtime", false, false, null,
                new[] { new PieUnityParameterDescriptor { name = "taskId", type = "string", required = true } },
                argsJson => {
                    var payload = ReadScriptTaskPayload(argsJson);
                    return CancelUnityScriptRun(payload.taskId, payload.reason);
                });
            PieUnityCapabilityRegistry.RegisterTool(
                "unity_script_run",
                "unity.script",
                "Run an async JavaScript task inside the Unity script host. Define export async function run(ctx, args), await host calls, and await ctx.nextFrame()/waitFrames()/waitSeconds() for multi-frame work. Synchronous code cannot be preempted. Do not pass C#, shader source, or raw file contents.",
                "editor+runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "script", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "name", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "args", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "totalTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "perStepTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "maxFrames", type = "number", required = false },
                },
                InvokeScriptHostRunUnavailable,
                capabilityKind: "script");
            PieUnityCapabilityRegistry.RegisterTool(
                "game_use_run",
                "unity.script",
                "Run a game-use episode: play the live game toward a goal with a researcher-authored harness (goal/observe/options/status) and a decider (scripted policy or Jev). Returns the episode outcome, evidence and the decision trail.",
                "editor+runtime",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "harnessSource", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "readPath", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "resetPath", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "runInBackground", type = "boolean", required = false },
                    new PieUnityParameterDescriptor { name = "policySource", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "jev", type = "object", required = false },
                    new PieUnityParameterDescriptor { name = "maxSeconds", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "totalTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "perStepTimeoutMs", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "maxFrames", type = "number", required = false },
                },
                InvokeGameUseRunUnavailable,
                capabilityKind: "script");
        }

        private static ScriptTaskPayload ReadScriptTaskPayload(string argsJson)
        {
            var payload = JsonUtility.FromJson<ScriptTaskPayload>(argsJson ?? "{}") ?? new ScriptTaskPayload();
            if (string.IsNullOrWhiteSpace(payload.taskId))
                throw new InvalidOperationException("taskId is required.");
            return payload;
        }

        private static string ResumeSessionViaChat(string argsJson)
        {
            if (_editorResumeSessionHandler == null)
                throw new InvalidOperationException("session_resume is only available in the Unity Editor.");

            return _editorResumeSessionHandler(argsJson);
        }

        public static string BuildResumeSessionCommandJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<TextPayload>(argsJson ?? "{}") ?? new TextPayload();
            var sessionId = payload.sessionId ?? payload.text ?? "";
            sessionId = sessionId.Trim();
            return JsonUtility.ToJson(new TextPayload
            {
                text = string.IsNullOrEmpty(sessionId) ? "/resume" : "/resume " + sessionId,
            });
        }

        private static string InvokeScriptHostRunUnavailable(string argsJson)
        {
            throw new InvalidOperationException("unity_script_run is asynchronous and must be executed through the dev RPC server or the embedded JS tool surface.");
        }

        private static string InvokeGameUseRunUnavailable(string argsJson)
        {
            throw new InvalidOperationException("game_use_run is asynchronous and must be executed through the dev RPC server or the embedded JS tool surface.");
        }

        public static string StartUnityScriptRun(string argsJson)
        {
            return InvokeScriptHost("run_start", argsJson);
        }

        public static string StartGameUseRun(string argsJson)
        {
            return InvokeScriptHost("game_use_start", argsJson);
        }

        public static string GetUnityScriptRunStatus(string taskId)
        {
            return InvokeScriptHost("run_status", "{\"taskId\":\"" + EscapeJson(taskId ?? "") + "\"}");
        }

        public static string CancelUnityScriptRun(string taskId, string reason)
        {
            return InvokeScriptHost("run_cancel", "{\"taskId\":\"" + EscapeJson(taskId ?? "") + "\",\"reason\":\"" + EscapeJson(reason ?? "") + "\"}");
        }

        private static string EscapeJson(string value)
        {
            return (value ?? "")
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
        }

        private static string InvokeScriptHost(string method, string argsJson)
        {
            var bridge = PieBridge.Instance;
            if (bridge == null || !bridge.IsInitialized)
                bridge = PieBridge.EnsureShared();
            if (bridge == null || !bridge.IsInitialized)
                throw new InvalidOperationException("Unity script host is not initialized.");

            return bridge.InvokeUnityScriptHost(method, argsJson ?? "{}");
        }

        public static string ReadUnityLogJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<LogReadPayload>(argsJson ?? "{}") ?? new LogReadPayload();
            var requestedSource = string.IsNullOrWhiteSpace(payload.source) ? "active" : payload.source.Trim().ToLowerInvariant();
            var resolvedSource = ResolveLogSource(requestedSource);
            var candidates = GetLogCandidates(resolvedSource);
            var selectedPath = "";
            for (var i = 0; i < candidates.Count; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    selectedPath = candidates[i];
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return "{"
                    + "\"source\":\"" + Escape(requestedSource) + "\","
                    + "\"resolvedSource\":\"" + Escape(resolvedSource) + "\","
                    + "\"found\":false,"
                    + "\"path\":\"\","
                    + "\"pieLogPath\":\"" + Escape(NormalizePath(PieDiagnostics.GetLogFilePath())) + "\","
                    + "\"candidates\":[" + JoinQuotedNormalized(candidates) + "],"
                    + "\"content\":\"\""
                    + "}";
            }

            var maxBytes = Mathf.Clamp(payload.maxBytes <= 0 ? 65536 : payload.maxBytes, 1024, 262144);
            var tailLines = Mathf.Clamp(payload.tailLines <= 0 ? 200 : payload.tailLines, 1, 2000);
            var content = ReadTailText(selectedPath, maxBytes);
            if (!string.IsNullOrWhiteSpace(payload.contains))
                content = FilterLinesContaining(content, payload.contains);
            content = TailLines(content, tailLines);
            var fileInfo = new FileInfo(selectedPath);
            var truncated = fileInfo.Exists && fileInfo.Length > maxBytes;

            return "{"
                + "\"source\":\"" + Escape(requestedSource) + "\","
                + "\"resolvedSource\":\"" + Escape(resolvedSource) + "\","
                + "\"found\":true,"
                + "\"path\":\"" + Escape(NormalizePath(selectedPath)) + "\","
                + "\"pieLogPath\":\"" + Escape(NormalizePath(PieDiagnostics.GetLogFilePath())) + "\","
                + "\"bytes\":" + (fileInfo.Exists ? fileInfo.Length : 0) + ","
                + "\"truncated\":" + (truncated ? "true" : "false") + ","
                + "\"content\":\"" + Escape(content) + "\""
                + "}";
        }

        private static string ResolveLogSource(string source)
        {
            if (string.Equals(source, "active", StringComparison.OrdinalIgnoreCase))
            {
#if UNITY_EDITOR
                return "editor";
#else
                return "player";
#endif
            }
            if (string.Equals(source, "editor", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "player", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "pie", StringComparison.OrdinalIgnoreCase))
                return source.ToLowerInvariant();
            throw new InvalidOperationException(
                "Unsupported log source: " + source + ". Valid sources: active, editor, player, pie.");
        }

        private static List<string> GetLogCandidates(string source)
        {
            var candidates = new List<string>();
            if (string.Equals(source, "pie", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(PieDiagnostics.GetLogFilePath());
                return candidates;
            }

            if (string.Equals(source, "player", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(Application.consoleLogPath))
                    candidates.Add(Application.consoleLogPath);
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "Player.log"));
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", ProductName, "Player.log"));
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "unity3d", ProductName, "Player.log"));
                return candidates;
            }

#if UNITY_EDITOR_OSX
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "Unity", "Editor.log"));
#elif UNITY_EDITOR_WIN
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "Editor", "Editor.log"));
#elif UNITY_EDITOR_LINUX
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "unity3d", "Editor.log"));
#endif
            if (!string.IsNullOrWhiteSpace(Application.consoleLogPath))
                candidates.Add(Application.consoleLogPath);
            return candidates;
        }

        private static string ReadTailText(string filePath, int maxBytes)
        {
            var info = new FileInfo(filePath);
            var length = info.Exists ? info.Length : 0;
            var bytesToRead = (int)Math.Min(Math.Max(0, length), Math.Max(1, maxBytes));
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (length > bytesToRead)
                    stream.Seek(-bytesToRead, SeekOrigin.End);
                var buffer = new byte[bytesToRead];
                var read = stream.Read(buffer, 0, bytesToRead);
                return Encoding.UTF8.GetString(buffer, 0, read);
            }
        }

        private static string TailLines(string text, int maxLines)
        {
            var lines = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            var start = Math.Max(0, lines.Length - Math.Max(1, maxLines));
            var result = new List<string>();
            for (var i = start; i < lines.Length; i++)
                result.Add(lines[i]);
            return string.Join("\n", result.ToArray());
        }

        private static string FilterLinesContaining(string text, string contains)
        {
            var lines = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            var result = new List<string>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)
                    result.Add(lines[i]);
            }
            return string.Join("\n", result.ToArray());
        }

        private static string BuildRpcListJson()
        {
            var descriptors = PieUnityCapabilityRegistry.GetManifestEntries(null, null);
            var items = new List<string>();
            for (var i = 0; i < descriptors.Length; i++)
            {
                var item = descriptors[i];
                if (!string.Equals(item.kind, "rpc", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (item.deprecated)
                    continue;
                items.Add(item.name);
            }

            return "{\"methods\":[" + JoinQuoted(items) + "]}";
        }

        private static string BuildInstanceId(string projectPath, string mode, string productName)
        {
            var safeProject = Regex.Replace(productName ?? "PieUnity", "[^a-zA-Z0-9]", "");
            var hash = ComputeStableHash(projectPath ?? "");
            return $"{safeProject}_{mode}_{hash}";
        }

        private static string DeriveProjectName(string projectPath)
        {
            var normalized = NormalizePath(projectPath).TrimEnd('/');
            var name = Path.GetFileName(normalized);
            return string.IsNullOrWhiteSpace(name) ? "PieUnity" : name;
        }

        private static string GetUnityProductName()
        {
            return string.IsNullOrWhiteSpace(_unityProductName) ? _productName : _unityProductName;
        }

        private static string GetApplicationIdentifier()
        {
            return string.IsNullOrWhiteSpace(_applicationIdentifier) ? "" : _applicationIdentifier;
        }

        private static void CaptureUnityApplicationMetadata()
        {
            try
            {
                _unityProductName = string.IsNullOrWhiteSpace(Application.productName) ? _productName : Application.productName;
                _applicationIdentifier = string.IsNullOrWhiteSpace(Application.identifier) ? "" : Application.identifier;
            }
            catch
            {
                if (string.IsNullOrWhiteSpace(_unityProductName))
                    _unityProductName = _productName;
                if (_applicationIdentifier == null)
                    _applicationIdentifier = "";
            }
        }

        private static string ComputeStableHash(string value)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""));
                return BitConverter.ToString(bytes, 0, 4).Replace("-", "");
            }
        }

        private static string GetProjectPath(string projectRootOverride = null)
        {
            if (!string.IsNullOrWhiteSpace(projectRootOverride))
                return NormalizePath(projectRootOverride);

#if UNITY_EDITOR
            return NormalizePath(Directory.GetParent(Application.dataPath).FullName);
#else
            return NormalizePath(Application.persistentDataPath);
#endif
        }

        private static string NormalizePath(string path)
        {
            return (path ?? "").Replace("\\", "/");
        }

        private static string JoinQuoted(List<string> items)
        {
            var quoted = new string[items.Count];
            for (var i = 0; i < items.Count; i++)
                quoted[i] = "\"" + Escape(items[i]) + "\"";
            return string.Join(",", quoted);
        }

        private static string JoinQuotedNormalized(List<string> items)
        {
            var normalized = new List<string>();
            for (var i = 0; i < items.Count; i++)
                normalized.Add(NormalizePath(items[i]));
            return JoinQuoted(normalized);
        }

        private static string Escape(string text)
        {
            return (text ?? "")
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
        }
    }
}

#endif
