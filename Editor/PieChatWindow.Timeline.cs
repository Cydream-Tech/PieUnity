// Editor/PieChatWindow.Timeline.cs
// Message timeline rendering, tool thumbnails, turn menu, input bar, image attachments, and send/abort flow.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;

namespace Pie.Editor
{
    public partial class PieChatWindow : EditorWindow
    {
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
            if (ThumbnailCache.ContainsKey(path))
            {
                ThumbnailCache.Remove(path);
                ThumbnailOrder.Remove(path);
            }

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
            ThumbnailOrder.Remove(path);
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
            var streamNow = EditorApplication.timeSinceStartup;
            _streamStartedAt = streamNow;
            _lastStreamActivityAt = streamNow;
            _sawStreamOutputThisTurn = false;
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
            _streamStartedAt = 0;
            _lastStreamActivityAt = 0;
            _sawStreamOutputThisTurn = false;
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
    }
}
