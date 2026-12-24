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
    public static partial class PieUnityCapabilitiesBootstrap
    {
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
                    + "\"source\":\"" + EscapeJson(requestedSource) + "\","
                    + "\"resolvedSource\":\"" + EscapeJson(resolvedSource) + "\","
                    + "\"found\":false,"
                    + "\"path\":\"\","
                    + "\"pieLogPath\":\"" + EscapeJson(NormalizePath(PieDiagnostics.GetLogFilePath())) + "\","
                    + "\"candidates\":[" + JoinQuotedNormalized(candidates) + "],"
                    + "\"content\":\"\""
                    + "}";
            }

            var maxBytes = Mathf.Clamp(payload.maxBytes <= 0 ? 65536 : payload.maxBytes, 1024, 262144);
            var tailLines = Mathf.Clamp(payload.tailLines <= 0 ? 200 : payload.tailLines, 1, 2000);
            var content = ReadTailText(selectedPath, maxBytes, out var fileLength);
            if (!string.IsNullOrWhiteSpace(payload.contains))
                content = FilterLinesContaining(content, payload.contains);
            content = TailLines(content, tailLines);
            var truncated = fileLength > maxBytes;

            return "{"
                + "\"source\":\"" + EscapeJson(requestedSource) + "\","
                + "\"resolvedSource\":\"" + EscapeJson(resolvedSource) + "\","
                + "\"found\":true,"
                + "\"path\":\"" + EscapeJson(NormalizePath(selectedPath)) + "\","
                + "\"pieLogPath\":\"" + EscapeJson(NormalizePath(PieDiagnostics.GetLogFilePath())) + "\","
                + "\"bytes\":" + fileLength + ","
                + "\"truncated\":" + (truncated ? "true" : "false") + ","
                + "\"content\":\"" + EscapeJson(content) + "\""
                + "}";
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

        private static string ReadTailText(string filePath, int maxBytes, out long observedLength)
        {
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var length = stream.Length;
                observedLength = length;
                if (length <= 0)
                    return "";
                var bytesToRead = (int)Math.Min(length, Math.Max(1, maxBytes));
                var seekOffset = length - bytesToRead;
                if (seekOffset > 0)
                    stream.Seek(seekOffset, SeekOrigin.Begin);
                var buffer = new byte[bytesToRead];
                var totalRead = 0;
                while (totalRead < bytesToRead)
                {
                    var read = stream.Read(buffer, totalRead, bytesToRead - totalRead);
                    if (read <= 0)
                        break;
                    totalRead += read;
                }
                var start = 0;
                if (seekOffset > 0)
                {
                    while (start < totalRead && start < 3 && (buffer[start] & 0xC0) == 0x80)
                        start++;
                }
                return Encoding.UTF8.GetString(buffer, start, totalRead - start);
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
                quoted[i] = "\"" + EscapeJson(items[i]) + "\"";
            return string.Join(",", quoted);
        }

        private static string JoinQuotedNormalized(List<string> items)
        {
            var normalized = new List<string>();
            for (var i = 0; i < items.Count; i++)
                normalized.Add(NormalizePath(items[i]));
            return JoinQuoted(normalized);
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            var sb = new StringBuilder(value.Length + 16);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}

#endif
