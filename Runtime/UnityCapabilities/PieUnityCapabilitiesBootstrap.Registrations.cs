#if PIE_UNITY_SPLIT_SOURCES
using System;
using UnityEngine;

namespace Pie
{
    public static partial class PieUnityCapabilitiesBootstrap
    {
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
                argsJson =>
                {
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

        private static string InvokeScriptHost(string method, string argsJson)
        {
            var bridge = PieBridge.Instance;
            if (bridge == null || !bridge.IsInitialized)
                bridge = PieBridge.EnsureShared();
            if (bridge == null || !bridge.IsInitialized)
                throw new InvalidOperationException("Unity script host is not initialized.");

            return bridge.InvokeUnityScriptHost(method, argsJson ?? "{}");
        }
    }
}

#endif
