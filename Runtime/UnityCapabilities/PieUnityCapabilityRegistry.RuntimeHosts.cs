#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Pie
{
    public static partial class PieUnityCapabilityRegistry
    {
        private static string ValidateRuntimeHostDescriptors(string hostNamespace, PieUnityCapabilityDescriptor[] descriptors)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < descriptors.Length; i++)
            {
                var descriptor = descriptors[i];
                if (descriptor == null)
                    return $"Runtime host {hostNamespace} has a null capability descriptor.";

                    string kind = descriptor.kind ?? string.Empty;
                    kind = kind.Trim().ToLowerInvariant();
                if (kind != "tool" && kind != "rpc")
                    return $"Runtime host {hostNamespace} capability {descriptor.name ?? "(unnamed)"} must use kind tool or rpc.";

                    string name = descriptor.name ?? string.Empty;
                    name = name.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    return $"Runtime host {hostNamespace} has a capability with an empty name.";

                    string ns = descriptor.ns ?? string.Empty;
                    ns = ns.Trim();
                if (string.IsNullOrWhiteSpace(ns))
                    return $"Runtime host {hostNamespace} capability {name} must declare a namespace.";

                if (!string.Equals(ns, hostNamespace, StringComparison.OrdinalIgnoreCase))
                    return $"Runtime host {hostNamespace} capability {name} must stay in namespace {hostNamespace}.";

                var scopedKey = $"{kind}:{name}";
                if (!seen.Add(scopedKey))
                    return $"Runtime host {hostNamespace} registered duplicate capability {name}.";

                var conflict = FindConflictingRegistration(kind == "rpc" ? RpcMethods : ToolMethods, name, hostNamespace);
                if (!string.IsNullOrWhiteSpace(conflict))
                    return conflict;

                var aliases = descriptor.aliases ?? new string[0];
                for (var aliasIndex = 0; aliasIndex < aliases.Length; aliasIndex++)
                {
                        string alias = aliases[aliasIndex] ?? string.Empty;
                        alias = alias.Trim();
                    if (string.IsNullOrWhiteSpace(alias))
                        continue;

                    var aliasKey = $"{kind}:{alias}";
                    if (!seen.Add(aliasKey))
                        return $"Runtime host {hostNamespace} registered duplicate alias {alias}.";

                    conflict = FindConflictingRegistration(kind == "rpc" ? RpcMethods : ToolMethods, alias, hostNamespace);
                    if (!string.IsNullOrWhiteSpace(conflict))
                        return conflict;
                }
            }

            return "";
        }

        private static string FindConflictingRegistration(Dictionary<string, CapabilityRegistration> source, string key, string hostNamespace)
        {
            if (!source.TryGetValue(key ?? "", out var existing))
                return "";

            if (existing?.Descriptor == null)
                return "";

            if (string.Equals(existing.Descriptor.source, "runtime_host", StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.Descriptor.hostNamespace, hostNamespace, StringComparison.OrdinalIgnoreCase))
                return "";

            var owner = string.Equals(existing.Descriptor.source, "runtime_host", StringComparison.OrdinalIgnoreCase)
                ? $"runtime host {existing.Descriptor.hostNamespace}"
                : "built-in pie-unity capability";
            return $"Runtime host {hostNamespace} cannot register {key} because it conflicts with {owner}.";
        }

        private static void RemoveRuntimeHostLocked(string hostNamespace)
        {
            if (string.IsNullOrWhiteSpace(hostNamespace))
                return;

            if (!RuntimeHosts.TryGetValue(hostNamespace, out var registration))
                return;

            foreach (var key in registration.ToolKeys)
                ToolMethods.Remove(key);
            foreach (var key in registration.RpcKeys)
                RpcMethods.Remove(key);

            RuntimeHosts.Remove(hostNamespace);
        }

        private static void TrackRuntimeHostKey(RuntimeHostRegistration registration, string kind, string key)
        {
            if (registration == null || string.IsNullOrWhiteSpace(key))
                return;

            if (string.Equals(kind, "rpc", StringComparison.OrdinalIgnoreCase))
                registration.RpcKeys.Add(key);
            else
                registration.ToolKeys.Add(key);
        }

        private static PieUnityCapabilityDescriptor CloneDescriptor(PieUnityCapabilityDescriptor source)
        {
            return new PieUnityCapabilityDescriptor
            {
                schemaVersion = string.IsNullOrWhiteSpace(source.schemaVersion) ? PieUnityCapabilitiesConstants.ManifestSchemaVersion : source.schemaVersion,
                kind = source.kind ?? "",
                name = source.name ?? "",
                ns = source.ns ?? "",
                description = source.description ?? "",
                mode = source.mode ?? "runtime",
                availableIn = source.availableIn ?? source.mode ?? "runtime",
                capabilityKind = string.IsNullOrWhiteSpace(source.capabilityKind) ? "host" : source.capabilityKind,
                owner = source.owner ?? "",
                writeScope = source.writeScope ?? "",
                returns = source.returns ?? "",
                recommendedWorkflow = source.recommendedWorkflow ?? "",
                examples = source.examples ?? new string[0],
                errorCodes = source.errorCodes ?? new string[0],
                readOnly = source.readOnly,
                deprecated = source.deprecated,
                convenience = source.convenience,
                requiresMainThread = source.requiresMainThread,
                destructive = source.destructive,
                editorOnly = source.editorOnly,
                runtimeOnly = source.runtimeOnly,
                canTriggerDomainReload = source.canTriggerDomainReload,
                aliases = source.aliases ?? new string[0],
                parameters = source.parameters ?? new PieUnityParameterDescriptor[0],
            };
        }

        private static string NormalizeHostNamespace(string hostNamespace)
        {
            return (hostNamespace ?? "").Trim();
        }

        private static void AppendRuntimeHostDiagnostic(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            RuntimeHostDiagnostics.Add(message);
            if (RuntimeHostDiagnostics.Count > 32)
                RuntimeHostDiagnostics.RemoveRange(0, RuntimeHostDiagnostics.Count - 32);
            PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {message}");
        }

        internal static bool ValidateParameters(
            PieUnityParameterDescriptor[] parameters,
            string argsJson,
            out string error)
        {
            error = "";
            if (parameters == null || parameters.Length == 0)
                return true;

            if (!TryReadTopLevelJsonTypes(argsJson, out var fieldTypes, out var parseError))
            {
                error = parseError;
                return false;
            }

            for (var i = 0; i < parameters.Length; i++)
            {
                var param = parameters[i];
                if (param == null || string.IsNullOrWhiteSpace(param.name))
                    continue;

                var expected = (param.type ?? "").Trim().ToLowerInvariant();
                var hasValue = fieldTypes.TryGetValue(param.name, out var actualType);
                if (!hasValue)
                {
                    if (param.required)
                    {
                        error = $"Invalid parameter '{param.name}': required parameter is missing.";
                        return false;
                    }
                    continue;
                }
                if (string.Equals(actualType, "null", StringComparison.Ordinal))
                {
                    if (param.required && !string.Equals(expected, "any", StringComparison.Ordinal))
                    {
                        error = $"Invalid parameter '{param.name}': required parameter is missing.";
                        return false;
                    }
                    continue;
                }

                if (string.IsNullOrEmpty(expected) || string.Equals(expected, "any", StringComparison.Ordinal))
                    continue;

                var ok = expected.EndsWith("[]", StringComparison.Ordinal)
                    ? string.Equals(actualType, "array", StringComparison.Ordinal)
                    : expected switch
                    {
                        "string" => string.Equals(actualType, "string", StringComparison.Ordinal),
                        "integer" => string.Equals(actualType, "integer", StringComparison.Ordinal),
                        "number" => string.Equals(actualType, "integer", StringComparison.Ordinal) || string.Equals(actualType, "number", StringComparison.Ordinal),
                        "boolean" => string.Equals(actualType, "boolean", StringComparison.Ordinal),
                        "object" => string.Equals(actualType, "object", StringComparison.Ordinal),
                        "array" => string.Equals(actualType, "array", StringComparison.Ordinal),
                        _ => true,
                    };
                if (!ok)
                {
                    error = $"Invalid parameter '{param.name}': expected {expected}, got {actualType}.";
                    return false;
                }
            }

            return true;
        }

        private static bool TryReadTopLevelJsonTypes(
            string json,
            out Dictionary<string, string> fieldTypes,
            out string error)
        {
            fieldTypes = new Dictionary<string, string>(StringComparer.Ordinal);
            error = "";
            if (string.IsNullOrWhiteSpace(json))
                return true;

            var s = json;
            var i = 0;
            SkipJsonWs(s, ref i);
            if (i >= s.Length || s[i] != '{')
            {
                error = "Invalid arguments: expected a JSON object.";
                return false;
            }
            i++;
            SkipJsonWs(s, ref i);
            if (i < s.Length && s[i] == '}')
            {
                i++;
                SkipJsonWs(s, ref i);
                if (i == s.Length) return true;
                error = "Invalid arguments: unexpected trailing content after JSON object.";
                return false;
            }

            while (i < s.Length)
            {
                SkipJsonWs(s, ref i);
                if (!TryReadJsonString(s, ref i, out var key))
                {
                    error = "Invalid arguments: malformed JSON object key.";
                    return false;
                }
                SkipJsonWs(s, ref i);
                if (i >= s.Length || s[i] != ':')
                {
                    error = "Invalid arguments: expected ':' after JSON object key.";
                    return false;
                }
                i++;
                SkipJsonWs(s, ref i);
                if (!TrySkipAndClassifyJsonValue(s, ref i, 0, out var valueType))
                {
                    error = $"Invalid arguments: malformed JSON value for '{key}'.";
                    return false;
                }
                fieldTypes[key] = valueType;
                SkipJsonWs(s, ref i);
                if (i >= s.Length)
                {
                    error = "Invalid arguments: unterminated JSON object.";
                    return false;
                }
                if (s[i] == '}')
                {
                    i++;
                    SkipJsonWs(s, ref i);
                    if (i == s.Length) return true;
                    error = "Invalid arguments: unexpected trailing content after JSON object.";
                    return false;
                }
                if (s[i] != ',')
                {
                    error = "Invalid arguments: expected ',' or '}' in JSON object.";
                    return false;
                }
                i++;
            }

            error = "Invalid arguments: unterminated JSON object.";
            return false;
        }

        private static void SkipJsonWs(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n'))
                i++;
        }

        private static bool TryReadJsonString(string s, ref int i, out string value)
        {
            value = "";
            if (i >= s.Length || s[i] != '"')
                return false;
            i++;
            var sb = new System.Text.StringBuilder();
            while (i < s.Length)
            {
                var c = s[i++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (i >= s.Length) return false;
                    var esc = s[i++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 > s.Length) return false;
                            if (!IsAsciiHexDigit(s[i]) || !IsAsciiHexDigit(s[i + 1]) || !IsAsciiHexDigit(s[i + 2]) || !IsAsciiHexDigit(s[i + 3]))
                                return false;
                            var code = Convert.ToInt32(s.Substring(i, 4), 16);
                            sb.Append((char)code);
                            i += 4;
                            break;
                        default:
                            return false;
                    }
                    continue;
                }
                if (c < 0x20) return false;
                sb.Append(c);
            }
            return false;
        }

        private static bool IsAsciiHexDigit(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        }

        private const int MaxJsonValidationDepth = 32;

        private static bool TrySkipAndClassifyJsonValue(string s, ref int i, int depth, out string valueType)
        {
            valueType = "";
            if (depth > MaxJsonValidationDepth || i >= s.Length)
                return false;

            var c = s[i];
            if (c == '"')
            {
                if (!TryReadJsonString(s, ref i, out _)) return false;
                valueType = "string";
                return true;
            }
            if (c == '{')
            {
                if (!TrySkipJsonObject(s, ref i, depth + 1)) return false;
                valueType = "object";
                return true;
            }
            if (c == '[')
            {
                if (!TrySkipJsonArray(s, ref i, depth + 1)) return false;
                valueType = "array";
                return true;
            }
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "true", 0, 4) == 0)
            {
                i += 4;
                valueType = "boolean";
                return true;
            }
            if (s.Length - i >= 5 && string.CompareOrdinal(s, i, "false", 0, 5) == 0)
            {
                i += 5;
                valueType = "boolean";
                return true;
            }
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "null", 0, 4) == 0)
            {
                i += 4;
                valueType = "null";
                return true;
            }
            if (c == '-' || (c >= '0' && c <= '9'))
            {
                var start = i;
                if (s[i] == '-') i++;
                if (i >= s.Length || s[i] < '0' || s[i] > '9') return false;
                if (s[i] == '0') i++;
                else while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;

                var isFloat = false;
                if (i < s.Length && s[i] == '.')
                {
                    isFloat = true;
                    i++;
                    if (i >= s.Length || s[i] < '0' || s[i] > '9') return false;
                    while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                }
                if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
                {
                    isFloat = true;
                    i++;
                    if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                    if (i >= s.Length || s[i] < '0' || s[i] > '9') return false;
                    while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                }
                if (i == start) return false;
                valueType = isFloat ? "number" : "integer";
                return true;
            }
            return false;
        }

        private static bool TrySkipJsonObject(string s, ref int i, int depth)
        {
            if (depth > MaxJsonValidationDepth || i >= s.Length || s[i] != '{')
                return false;
            i++;
            SkipJsonWs(s, ref i);
            if (i < s.Length && s[i] == '}')
            {
                i++;
                return true;
            }
            while (i < s.Length)
            {
                SkipJsonWs(s, ref i);
                if (!TryReadJsonString(s, ref i, out _)) return false;
                SkipJsonWs(s, ref i);
                if (i >= s.Length || s[i] != ':') return false;
                i++;
                SkipJsonWs(s, ref i);
                if (!TrySkipAndClassifyJsonValue(s, ref i, depth, out _)) return false;
                SkipJsonWs(s, ref i);
                if (i >= s.Length) return false;
                if (s[i] == '}') { i++; return true; }
                if (s[i] != ',') return false;
                i++;
            }
            return false;
        }

        private static bool TrySkipJsonArray(string s, ref int i, int depth)
        {
            if (depth > MaxJsonValidationDepth || i >= s.Length || s[i] != '[')
                return false;
            i++;
            SkipJsonWs(s, ref i);
            if (i < s.Length && s[i] == ']')
            {
                i++;
                return true;
            }
            while (i < s.Length)
            {
                SkipJsonWs(s, ref i);
                if (!TrySkipAndClassifyJsonValue(s, ref i, depth, out _)) return false;
                SkipJsonWs(s, ref i);
                if (i >= s.Length) return false;
                if (s[i] == ']') { i++; return true; }
                if (s[i] != ',') return false;
                i++;
            }
            return false;
        }

        private static string DeriveProjectName(string projectPath)
        {
            var normalized = (projectPath ?? "").Replace("\\", "/").TrimEnd('/');
            var index = normalized.LastIndexOf('/');
            if (index >= 0 && index < normalized.Length - 1)
                return normalized.Substring(index + 1);
            return string.IsNullOrWhiteSpace(normalized) ? "" : normalized;
        }
    }
}

#endif
