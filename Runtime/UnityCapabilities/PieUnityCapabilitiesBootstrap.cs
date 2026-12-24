#if PIE_UNITY_SPLIT_SOURCES
using System;
using UnityEngine;

namespace Pie
{
    public static partial class PieUnityCapabilitiesBootstrap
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
            PieUnityInstanceRegistry.RegisterHeartbeatAsync(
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
            PieUnityInstanceRegistry.RegisterHeartbeatAsync(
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
    }
}

#endif
