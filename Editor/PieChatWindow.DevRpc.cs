// Editor/PieChatWindow.DevRpc.cs
// Dev RPC endpoints, capability registrations, and nested DTO models for PieChatWindow.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;

namespace Pie.Editor
{
    public partial class PieChatWindow : EditorWindow
    {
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
