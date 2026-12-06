using System;
using System.Collections.Generic;
using UnityEngine;
using NPAction = NPBehave.Action;
using NPBlackboard = NPBehave.Blackboard;
using NPNode = NPBehave.Node;
using NPRoot = NPBehave.Root;

namespace Pie
{
    public static partial class PieBehaviorTreeRuntime
    {
        private static NPNode CompileConditionNode(BehaviorTreeInstance instance, PieBehaviorTreeNodeSpec spec, string parentType)
        {
            var key = RequireText(spec.key, "condition.key");
            var valueKey = (spec.valueKey ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(valueKey) && spec.value != null)
                throw new InvalidOperationException("condition.value and condition.valueKey cannot both be set.");
            var stops = ParseStopsForParent(spec.stopsOnChange, parentType);

            if (!string.IsNullOrWhiteSpace(valueKey))
            {
                var op = ParseOperator(spec.op, new PieBehaviorTreeBlackboardEntry { type = "string" });
                return new NPBehave.BlackboardQuery(
                    new[] { key, valueKey },
                    stops,
                    () => CompareBlackboardValues(instance.Blackboard.Get(key), op, instance.Blackboard.Get(valueKey)),
                    CompileNode(instance, spec.child, "condition"));
            }

            var literalOp = ParseOperator(spec.op, spec.value);
            var literalValue = spec.value == null ? null : ToBlackboardValue(spec.value);
            return new NPBehave.BlackboardQuery(
                new[] { key },
                stops,
                () => CompareBlackboardValues(instance.Blackboard.Get(key), literalOp, literalValue),
                CompileNode(instance, spec.child, "condition"));
        }

        private static bool ExecuteAction(BehaviorTreeInstance instance, PieBehaviorTreeNodeSpec spec)
        {
            var actionName = RequireText(spec.action, "action.action");
            var argsJson = string.IsNullOrWhiteSpace(spec.argsJson) ? "{}" : spec.argsJson;
            var throttleKey = BuildActionThrottleKey(spec, actionName, argsJson);
            var actionLabel = FirstNonEmpty(spec.id, spec.name, actionName);
            var nowUnixMs = NowUnixMs();
            var minIntervalMs = (long)(Math.Max(0f, spec.minIntervalSeconds) * 1000f);
            if (minIntervalMs > 0
                && instance.ActionThrottleStates.TryGetValue(throttleKey, out var throttle)
                && throttle.LastExecutedAtUnixMs > 0
                && nowUnixMs - throttle.LastExecutedAtUnixMs < minIntervalMs)
            {
                instance.LastSkippedAction = actionLabel;
                instance.SkippedActionCount++;
                instance.Log("action " + actionLabel + " skipped minIntervalSeconds=" + spec.minIntervalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                return throttle.LastSuccess;
            }

            var context = new PieBehaviorTreeActionContext
            {
                TreeId = instance.TreeId,
                ActionName = actionName,
                ArgsJson = argsJson,
                Blackboard = instance.GetBlackboardSnapshot(),
            };
            actionExecutionDepth++;
            instance.IsExecutingAction = true;
            try
            {
                var success = PieBehaviorTreeActionRegistry.TryExecute(context, out var result);
                result = result ?? new PieBehaviorTreeActionResult { success = false, error = "Action returned no result." };
                if (result.blackboardUpdates != null && result.blackboardUpdates.Length > 0)
                    SetBlackboardEntries(instance, result.blackboardUpdates);
                if (!string.IsNullOrWhiteSpace(result.eventType))
                    instance.RecordEvent(result.eventType, result.eventJson);
                instance.ActionCount++;
                instance.LastAction = actionName;
                instance.LastActionSuccess = success;
                instance.LastActionResultJson = string.IsNullOrWhiteSpace(result.resultJson) ? "{}" : result.resultJson;
                instance.LastError = success ? "" : result.error;
                instance.LastActionAtUnixMs = nowUnixMs;
                instance.ActionThrottleStates[throttleKey] = new ActionThrottleState
                {
                    LastExecutedAtUnixMs = nowUnixMs,
                    LastSuccess = success,
                };
                instance.Log("action " + actionName + " => " + (success ? "success" : "failed"));
                return success;
            }
            finally
            {
                actionExecutionDepth = Math.Max(0, actionExecutionDepth - 1);
                instance.IsExecutingAction = false;
            }
        }

        private static void SetBlackboardEntries(BehaviorTreeInstance instance, PieBehaviorTreeBlackboardEntry[] entries)
        {
            if (entries == null)
                return;
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.key))
                    continue;
                var normalized = CloneEntry(entry);
                if (string.Equals(normalized.type, "null", StringComparison.OrdinalIgnoreCase))
                {
                    instance.BlackboardMirror.Remove(normalized.key);
                    instance.Blackboard.Unset(normalized.key);
                }
                else
                {
                    instance.BlackboardMirror[normalized.key] = normalized;
                    instance.Blackboard[normalized.key] = ToBlackboardValue(normalized);
                }
                instance.LastBlackboardWriteAtUnixMs = NowUnixMs();
            }
        }

        private static void PumpClock(BehaviorTreeInstance instance, float deltaTime, int maxTicks, string source)
        {
            if (instance == null || instance.Clock == null)
                return;
            instance.LastTickSource = string.IsNullOrWhiteSpace(source) ? "manual" : source;
            var ticks = Math.Max(1, maxTicks);
            for (var i = 0; i < ticks; i++)
            {
                instance.TickCount++;
                instance.Clock.Update(deltaTime);
            }
        }

        private static void EnsureCanMutateRuntime()
        {
            if (actionExecutionDepth > 0)
                throw new InvalidOperationException(ReentrantMutationError);
        }

        private static bool CompareBlackboardValues(object left, NPBehave.Operator op, object right)
        {
            if (op == NPBehave.Operator.IS_SET)
                return left != null;
            if (op == NPBehave.Operator.IS_NOT_SET)
                return left == null;
            if (op == NPBehave.Operator.ALWAYS_TRUE)
                return true;

            if (left == null || right == null)
            {
                switch (op)
                {
                    case NPBehave.Operator.IS_EQUAL:
                        return left == null && right == null;
                    case NPBehave.Operator.IS_NOT_EQUAL:
                        return !(left == null && right == null);
                    default:
                        return false;
                }
            }

            if (TryGetNumber(left, out var leftNumber) && TryGetNumber(right, out var rightNumber))
                return CompareComparable(leftNumber.CompareTo(rightNumber), op);

            if (left is bool || right is bool)
            {
                if (left is bool typedLeft && right is bool typedRight)
                {
                    switch (op)
                    {
                        case NPBehave.Operator.IS_EQUAL:
                            return typedLeft == typedRight;
                        case NPBehave.Operator.IS_NOT_EQUAL:
                            return typedLeft != typedRight;
                        default:
                            return false;
                    }
                }
                return false;
            }

            var comparison = string.Compare(
                Convert.ToString(left, System.Globalization.CultureInfo.InvariantCulture),
                Convert.ToString(right, System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
            return CompareComparable(comparison, op);
        }

        private static string BuildActionThrottleKey(PieBehaviorTreeNodeSpec spec, string actionName, string argsJson)
        {
            var id = (spec.id ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(id))
                return "id:" + id;
            return "action:" + actionName + "\nargs:" + (argsJson ?? "{}");
        }

        private static bool CompareComparable(int comparison, NPBehave.Operator op)
        {
            switch (op)
            {
                case NPBehave.Operator.IS_EQUAL:
                    return comparison == 0;
                case NPBehave.Operator.IS_NOT_EQUAL:
                    return comparison != 0;
                case NPBehave.Operator.IS_GREATER:
                    return comparison > 0;
                case NPBehave.Operator.IS_GREATER_OR_EQUAL:
                    return comparison >= 0;
                case NPBehave.Operator.IS_SMALLER:
                    return comparison < 0;
                case NPBehave.Operator.IS_SMALLER_OR_EQUAL:
                    return comparison <= 0;
                case NPBehave.Operator.ALWAYS_TRUE:
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryGetNumber(object value, out float number)
        {
            number = 0f;
            if (value is float single)
            {
                number = single;
                return true;
            }
            if (value is double dbl)
            {
                number = (float)dbl;
                return true;
            }
            if (value is int integer)
            {
                number = integer;
                return true;
            }
            if (value is long longInteger)
            {
                number = longInteger;
                return true;
            }
            return false;
        }

        private static object ToBlackboardValue(PieBehaviorTreeBlackboardEntry entry)
        {
            var type = (entry.type ?? "string").Trim().ToLowerInvariant();
            switch (type)
            {
                case "bool":
                case "boolean":
                    return entry.boolValue;
                case "int":
                case "integer":
                    return entry.intValue;
                case "float":
                case "number":
                    return entry.numberValue;
                case "json":
                    return entry.jsonValue ?? "";
                case "null":
                    return null;
                case "string":
                default:
                    return entry.stringValue ?? "";
            }
        }

        private static PieBehaviorTreeBlackboardEntry CloneEntry(PieBehaviorTreeBlackboardEntry entry)
        {
            return new PieBehaviorTreeBlackboardEntry
            {
                key = (entry.key ?? "").Trim(),
                type = string.IsNullOrWhiteSpace(entry.type) ? "string" : entry.type.Trim(),
                stringValue = entry.stringValue ?? "",
                numberValue = entry.numberValue,
                intValue = entry.intValue,
                boolValue = entry.boolValue,
                jsonValue = entry.jsonValue ?? "",
            };
        }

        private static NPBehave.Operator ParseOperator(string op, PieBehaviorTreeBlackboardEntry value)
        {
            op = (op ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(op))
                return value == null ? NPBehave.Operator.IS_SET : NPBehave.Operator.IS_EQUAL;
            switch (op)
            {
                case "is_set":
                case "set":
                    return NPBehave.Operator.IS_SET;
                case "is_not_set":
                case "not_set":
                    return NPBehave.Operator.IS_NOT_SET;
                case "is_equal":
                case "equal":
                case "==":
                    return NPBehave.Operator.IS_EQUAL;
                case "is_not_equal":
                case "not_equal":
                case "!=":
                    return NPBehave.Operator.IS_NOT_EQUAL;
                case "is_greater_or_equal":
                case ">=":
                    return NPBehave.Operator.IS_GREATER_OR_EQUAL;
                case "is_greater":
                case ">":
                    return NPBehave.Operator.IS_GREATER;
                case "is_smaller_or_equal":
                case "<=":
                    return NPBehave.Operator.IS_SMALLER_OR_EQUAL;
                case "is_smaller":
                case "<":
                    return NPBehave.Operator.IS_SMALLER;
                case "always_true":
                case "true":
                    return NPBehave.Operator.ALWAYS_TRUE;
                default:
                    throw new InvalidOperationException(
                        "Unsupported behavior tree condition op: " + op +
                        ". Valid ops: is_set, is_not_set, is_equal (==), is_not_equal (!=), " +
                        "is_greater_or_equal (>=), is_greater (>), is_smaller_or_equal (<=), is_smaller (<), always_true.");
            }
        }

        private static NPBehave.Stops ParseStops(string stops)
        {
            stops = (stops ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(stops))
                return NPBehave.Stops.NONE;
            switch (stops)
            {
                case "none":
                    return NPBehave.Stops.NONE;
                case "self":
                    return NPBehave.Stops.SELF;
                case "lower_priority":
                    return NPBehave.Stops.LOWER_PRIORITY;
                case "both":
                    return NPBehave.Stops.BOTH;
                case "immediate_restart":
                    return NPBehave.Stops.IMMEDIATE_RESTART;
                case "lower_priority_immediate_restart":
                    return NPBehave.Stops.LOWER_PRIORITY_IMMEDIATE_RESTART;
                default:
                    throw new InvalidOperationException(
                        "Unsupported behavior tree stopsOnChange: " + stops +
                        ". Valid values: none, self, lower_priority, both, immediate_restart, lower_priority_immediate_restart.");
            }
        }

        private static NPBehave.Stops ParseStopsForParent(string stops, string parentType)
        {
            var parsed = ParseStops(stops);
            if (string.Equals((parentType ?? "").Trim(), "parallel", StringComparison.OrdinalIgnoreCase)
                && (parsed == NPBehave.Stops.LOWER_PRIORITY
                    || parsed == NPBehave.Stops.BOTH
                    || parsed == NPBehave.Stops.LOWER_PRIORITY_IMMEDIATE_RESTART))
                throw new InvalidOperationException("condition.stopsOnChange=" + (string.IsNullOrWhiteSpace(stops) ? "none" : stops)
                    + " is unsupported for a direct child of parallel; use none, self, or immediate_restart.");
            return parsed;
        }

        private static NPBehave.Parallel.Policy ParseParallelPolicy(string policy, NPBehave.Parallel.Policy fallback)
        {
            policy = (policy ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(policy))
                return fallback;
            if (policy == "one")
                return NPBehave.Parallel.Policy.ONE;
            if (policy == "all")
                return NPBehave.Parallel.Policy.ALL;
            throw new InvalidOperationException(
                "Unsupported behavior tree parallel policy: " + policy + ". Valid values: one, all.");
        }

        private static PieBehaviorTreeStatus BuildStatus(BehaviorTreeInstance instance)
        {
            var rootState = instance.Root == null ? "missing" : instance.Root.CurrentState.ToString();
            var elapsedSeconds = Math.Max(0.001f, (NowUnixMs() - instance.CreatedAtUnixMs) / 1000f);
            return new PieBehaviorTreeStatus
            {
                treeId = instance.TreeId,
                name = instance.Name,
                found = true,
                isActive = instance.Root != null && instance.Root.CurrentState == NPNode.State.ACTIVE,
                state = rootState,
                rootState = rootState,
                actionCount = instance.ActionCount,
                tickCount = instance.TickCount,
                actionRatePerSecond = instance.ActionCount / elapsedSeconds,
                lastAction = instance.LastAction,
                lastActionSuccess = instance.LastActionSuccess,
                lastActionResultJson = instance.LastActionResultJson,
                lastActionAtUnixMs = instance.LastActionAtUnixMs,
                lastBlackboardWriteAtUnixMs = instance.LastBlackboardWriteAtUnixMs,
                lastSkippedAction = instance.LastSkippedAction,
                skippedActionCount = instance.SkippedActionCount,
                lastEventType = instance.LastEventType,
                lastEventJson = instance.LastEventJson,
                eventCount = instance.EventCount,
                lastError = instance.LastError,
                isExecutingAction = instance.IsExecutingAction,
                lastTickSource = instance.LastTickSource,
                blackboard = instance.GetBlackboardSnapshot(),
                logs = instance.Logs.ToArray(),
            };
        }

        private static string RequireText(string value, string label)
        {
            value = (value ?? "").Trim();
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException(label + " is required.");
            return value;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null)
                return "";
            for (var i = 0; i < values.Length; i++)
            {
                var value = (values[i] ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
            return "";
        }

        private static string Escape(string value)
        {
            return (value ?? "")
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
        }

        private static long NowUnixMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private sealed class BehaviorTreeInstance
        {
            public readonly string TreeId;
            public readonly string Name;
            public readonly long InstanceRevision;
            public readonly string OwnerToken;
            public readonly long CreatedAtUnixMs;
            public readonly NPBehave.Clock Clock;
            public readonly NPBlackboard Blackboard;
            public readonly Dictionary<string, PieBehaviorTreeBlackboardEntry> BlackboardMirror =
                new Dictionary<string, PieBehaviorTreeBlackboardEntry>(StringComparer.Ordinal);
            public readonly Dictionary<string, ActionThrottleState> ActionThrottleStates =
                new Dictionary<string, ActionThrottleState>(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> Logs = new List<string>();
            public readonly List<BehaviorTreeEvent> Events = new List<BehaviorTreeEvent>();
            public NPRoot Root;
            public int ActionCount;
            public int TickCount;
            public string LastAction = "";
            public bool LastActionSuccess;
            public string LastActionResultJson = "";
            public long LastActionAtUnixMs;
            public long LastBlackboardWriteAtUnixMs;
            public string LastSkippedAction = "";
            public int SkippedActionCount;
            public string LastEventType = "";
            public string LastEventJson = "";
            public int EventCount;
            public string LastError = "";
            public bool IsExecutingAction;
            public string LastTickSource = "";

            public BehaviorTreeInstance(string treeId, string name, long instanceRevision = 0, string ownerToken = "")
            {
                TreeId = treeId;
                Name = name;
                InstanceRevision = instanceRevision;
                OwnerToken = ownerToken ?? "";
                CreatedAtUnixMs = NowUnixMs();
                Clock = NPBehave.UnityContext.GetClock();
                Blackboard = new NPBlackboard(Clock);
            }

            public PieBehaviorTreeBlackboardEntry[] GetBlackboardSnapshot()
            {
                var entries = new List<PieBehaviorTreeBlackboardEntry>();
                foreach (var item in BlackboardMirror.Values)
                    entries.Add(CloneEntry(item));
                entries.Sort((left, right) => string.Compare(left.key, right.key, StringComparison.OrdinalIgnoreCase));
                return entries.ToArray();
            }

            public void Log(string message)
            {
                Logs.Add(DateTime.UtcNow.ToString("o") + " " + (message ?? ""));
                if (Logs.Count > MaxLogs)
                    Logs.RemoveRange(0, Logs.Count - MaxLogs);
            }

            public void RecordEvent(string eventType, string eventJson)
            {
                eventType = (eventType ?? "").Trim();
                if (string.IsNullOrWhiteSpace(eventType))
                    return;
                eventJson = string.IsNullOrWhiteSpace(eventJson) ? "{}" : eventJson.Trim();
                LastEventType = eventType;
                LastEventJson = eventJson;
                EventCount++;
                Events.Add(new BehaviorTreeEvent
                {
                    type = eventType,
                    json = eventJson,
                    unixMs = NowUnixMs(),
                });
                if (Events.Count > MaxEvents)
                    Events.RemoveRange(0, Events.Count - MaxEvents);
                Log("event " + eventType + " " + eventJson);
            }
        }

        private sealed class ActionThrottleState
        {
            public long LastExecutedAtUnixMs;
            public bool LastSuccess;
        }

        private sealed class BehaviorTreeEvent
        {
            public string type = "";
            public string json = "{}";
            public long unixMs;
        }

        [Serializable]
        private sealed class BlackboardEntriesResult
        {
            public string treeId = "";
            public PieBehaviorTreeBlackboardEntry[] entries = new PieBehaviorTreeBlackboardEntry[0];
        }

        private sealed class PieBehaviorTreeJson
        {
            private readonly string json;
            private int index;

            private PieBehaviorTreeJson(string json)
            {
                this.json = json ?? "";
            }

            public static object Parse(string json)
            {
                var parser = new PieBehaviorTreeJson(json);
                var value = parser.ParseValue();
                parser.SkipWhitespace();
                if (!parser.IsEnd)
                    throw new InvalidOperationException("Unexpected JSON content at offset " + parser.index + ".");
                return value;
            }

            private bool IsEnd => index >= json.Length;

            private object ParseValue()
            {
                SkipWhitespace();
                if (IsEnd)
                    throw new InvalidOperationException("Unexpected end of JSON.");
                var c = json[index];
                if (c == '{')
                    return ParseObject();
                if (c == '[')
                    return ParseArray();
                if (c == '"')
                    return ParseString();
                if (c == 't')
                    return ParseLiteral("true", true);
                if (c == 'f')
                    return ParseLiteral("false", false);
                if (c == 'n')
                    return ParseLiteral("null", null);
                if (c == '-' || (c >= '0' && c <= '9'))
                    return ParseNumber();
                throw new InvalidOperationException("Unexpected JSON character '" + c + "' at offset " + index + ".");
            }

            private Dictionary<string, object> ParseObject()
            {
                Expect('{');
                var map = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWhitespace();
                if (TryConsume('}'))
                    return map;
                while (true)
                {
                    SkipWhitespace();
                    var key = ParseString();
                    SkipWhitespace();
                    Expect(':');
                    map[key] = ParseValue();
                    SkipWhitespace();
                    if (TryConsume('}'))
                        return map;
                    Expect(',');
                }
            }

            private List<object> ParseArray()
            {
                Expect('[');
                var values = new List<object>();
                SkipWhitespace();
                if (TryConsume(']'))
                    return values;
                while (true)
                {
                    values.Add(ParseValue());
                    SkipWhitespace();
                    if (TryConsume(']'))
                        return values;
                    Expect(',');
                }
            }

            private string ParseString()
            {
                Expect('"');
                var result = new System.Text.StringBuilder();
                while (!IsEnd)
                {
                    var c = json[index++];
                    if (c == '"')
                        return result.ToString();
                    if (c != '\\')
                    {
                        result.Append(c);
                        continue;
                    }
                    if (IsEnd)
                        throw new InvalidOperationException("Unterminated JSON string escape.");
                    var escaped = json[index++];
                    switch (escaped)
                    {
                        case '"': result.Append('"'); break;
                        case '\\': result.Append('\\'); break;
                        case '/': result.Append('/'); break;
                        case 'b': result.Append('\b'); break;
                        case 'f': result.Append('\f'); break;
                        case 'n': result.Append('\n'); break;
                        case 'r': result.Append('\r'); break;
                        case 't': result.Append('\t'); break;
                        case 'u':
                            result.Append(ParseUnicodeEscape());
                            break;
                        default:
                            throw new InvalidOperationException("Unsupported JSON string escape: \\" + escaped + ".");
                    }
                }
                throw new InvalidOperationException("Unterminated JSON string.");
            }

            private string ParseUnicodeEscape()
            {
                if (index + 4 > json.Length)
                    throw new InvalidOperationException("Incomplete JSON unicode escape.");
                var hex = json.Substring(index, 4);
                index += 4;
                if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var codePoint))
                    throw new InvalidOperationException("Invalid JSON unicode escape: " + hex + ".");
                // Standard JSON UTF-16 semantics: a high surrogate must be paired
                // with a low surrogate escape; lone halves would inject invalid
                // UTF-16 into behavior-tree strings.
                if (codePoint >= 0xD800 && codePoint <= 0xDBFF)
                {
                    // index already points past the first escape, so the low half
                    // must be another \uXXXX escape starting right here.
                    if (index + 2 > json.Length || json[index] != '\\' || json[index + 1] != 'u')
                        throw new InvalidOperationException("Unpaired JSON unicode escape: high surrogate \\u" + hex + " must be followed by a low surrogate escape.");
                    if (index + 6 > json.Length)
                        throw new InvalidOperationException("Incomplete JSON unicode escape.");
                    var lowHex = json.Substring(index + 2, 4);
                    if (!int.TryParse(lowHex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var lowCodePoint)
                        || lowCodePoint < 0xDC00 || lowCodePoint > 0xDFFF)
                        throw new InvalidOperationException("Unpaired JSON unicode escape: high surrogate \\u" + hex + " must be followed by a low surrogate escape, got \\u" + lowHex + ".");
                    index += 6;
                    return char.ConvertFromUtf32(0x10000 + ((codePoint - 0xD800) << 10) + (lowCodePoint - 0xDC00));
                }
                if (codePoint >= 0xDC00 && codePoint <= 0xDFFF)
                    throw new InvalidOperationException("Unpaired JSON unicode escape: low surrogate \\u" + hex + " without a preceding high surrogate.");
                return ((char)codePoint).ToString();
            }

            private object ParseLiteral(string literal, object value)
            {
                if (index + literal.Length > json.Length || string.CompareOrdinal(json, index, literal, 0, literal.Length) != 0)
                    throw new InvalidOperationException("Invalid JSON literal at offset " + index + ".");
                index += literal.Length;
                return value;
            }

            private double ParseNumber()
            {
                var start = index;
                if (json[index] == '-')
                    index++;
                ConsumeDigits();
                if (!IsEnd && json[index] == '.')
                {
                    index++;
                    ConsumeDigits();
                }
                if (!IsEnd && (json[index] == 'e' || json[index] == 'E'))
                {
                    index++;
                    if (!IsEnd && (json[index] == '+' || json[index] == '-'))
                        index++;
                    ConsumeDigits();
                }
                var raw = json.Substring(start, index - start);
                if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                    throw new InvalidOperationException("Invalid JSON number: " + raw + ".");
                return value;
            }

            private void ConsumeDigits()
            {
                var start = index;
                while (!IsEnd && json[index] >= '0' && json[index] <= '9')
                    index++;
                if (start == index)
                    throw new InvalidOperationException("Expected JSON digit at offset " + index + ".");
            }

            private bool TryConsume(char expected)
            {
                if (IsEnd || json[index] != expected)
                    return false;
                index++;
                return true;
            }

            private void Expect(char expected)
            {
                if (IsEnd || json[index] != expected)
                    throw new InvalidOperationException("Expected JSON character '" + expected + "' at offset " + index + ".");
                index++;
            }

            private void SkipWhitespace()
            {
                while (!IsEnd)
                {
                    var c = json[index];
                    if (c != ' ' && c != '\n' && c != '\r' && c != '\t')
                        return;
                    index++;
                }
            }
        }
    }
}
