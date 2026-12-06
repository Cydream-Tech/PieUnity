using System;
using System.Collections.Generic;
using UnityEngine;
using NPAction = NPBehave.Action;
using NPBlackboard = NPBehave.Blackboard;
using NPNode = NPBehave.Node;
using NPRoot = NPBehave.Root;

namespace Pie
{
    [Serializable]
    public sealed class PieBehaviorTreeBlackboardEntry
    {
        public string key = "";
        public string type = "string";
        public string stringValue = "";
        public float numberValue;
        public int intValue;
        public bool boolValue;
        public string jsonValue = "";
    }

    [Serializable]
    public sealed class PieBehaviorTreeNodeSpec
    {
        public string type = "";
        public string id = "";
        public string name = "";
        public PieBehaviorTreeNodeSpec[] children = new PieBehaviorTreeNodeSpec[0];
        public PieBehaviorTreeNodeSpec child;
        public string key = "";
        public string valueKey = "";
        public string op = "";
        public PieBehaviorTreeBlackboardEntry value;
        public string stopsOnChange = "";
        public float seconds;
        public string action = "";
        public string argsJson = "";
        public float intervalSeconds;
        public float minIntervalSeconds;
        public string successPolicy = "";
        public string failurePolicy = "";
    }

    [Serializable]
    public sealed class PieBehaviorTreeCreatePayload
    {
        public string treeId = "";
        public string id = "";
        public string name = "";
        public PieBehaviorTreeNodeSpec root;
        public PieBehaviorTreeBlackboardEntry[] blackboard = new PieBehaviorTreeBlackboardEntry[0];
        public bool start;
        public bool replaceExisting = true;
        public string ownerToken = "";
    }

    [Serializable]
    public sealed class PieBehaviorTreeIdPayload
    {
        public string treeId = "";
        public string id = "";
        public string expectedOwnerToken = "";
    }

    [Serializable]
    public sealed class PieBehaviorTreeBlackboardPayload
    {
        public string treeId = "";
        public string id = "";
        public string expectedOwnerToken = "";
        public PieBehaviorTreeBlackboardEntry[] entries = new PieBehaviorTreeBlackboardEntry[0];
    }

    [Serializable]
    public sealed class PieBehaviorTreeActionResult
    {
        public bool success = true;
        public string resultJson = "{}";
        public string error = "";
        public string eventType = "";
        public string eventJson = "";
        public PieBehaviorTreeBlackboardEntry[] blackboardUpdates = new PieBehaviorTreeBlackboardEntry[0];
    }

    public sealed class PieBehaviorTreeActionContext
    {
        public string TreeId { get; internal set; }
        public string ActionName { get; internal set; }
        public string ArgsJson { get; internal set; }
        public PieBehaviorTreeBlackboardEntry[] Blackboard { get; internal set; }
    }

    public interface IPieBehaviorTreeActionReceiver
    {
        string ActionName { get; }
        PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context);
    }

    [Serializable]
    public sealed class PieBehaviorTreeStatus
    {
        public string treeId = "";
        public string name = "";
        public bool found;
        public bool isActive;
        public string state = "";
        public string rootState = "";
        public int actionCount;
        public int tickCount;
        public float actionRatePerSecond;
        public string lastAction = "";
        public bool lastActionSuccess;
        public string lastActionResultJson = "";
        public long lastActionAtUnixMs;
        public long lastBlackboardWriteAtUnixMs;
        public string lastSkippedAction = "";
        public int skippedActionCount;
        public string lastEventType = "";
        public string lastEventJson = "";
        public int eventCount;
        public string lastError = "";
        public bool isExecutingAction;
        public string lastTickSource = "";
        public PieBehaviorTreeBlackboardEntry[] blackboard = new PieBehaviorTreeBlackboardEntry[0];
        public string[] logs = new string[0];
    }

    [Serializable]
    public sealed class PieBehaviorTreeStatusResult
    {
        public string service = "pie-behavior-tree";
        public PieBehaviorTreeStatus[] trees = new PieBehaviorTreeStatus[0];
    }

    public static class PieBehaviorTreeActionRegistry
    {
        private static readonly Dictionary<string, IPieBehaviorTreeActionReceiver> Receivers =
            new Dictionary<string, IPieBehaviorTreeActionReceiver>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Dictionary<string, IPieBehaviorTreeActionReceiver>> ScopedReceivers =
            new Dictionary<string, Dictionary<string, IPieBehaviorTreeActionReceiver>>(StringComparer.OrdinalIgnoreCase);

        static PieBehaviorTreeActionRegistry()
        {
            Register(new DebugRecordActionReceiver());
        }

        public static void Register(IPieBehaviorTreeActionReceiver receiver)
        {
            if (receiver == null)
                throw new ArgumentNullException(nameof(receiver));
            var name = (receiver.ActionName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Behavior tree action receiver name is required.", nameof(receiver));
            Receivers[name] = receiver;
        }

        public static void Register(string treeId, IPieBehaviorTreeActionReceiver receiver)
        {
            if (receiver == null)
                throw new ArgumentNullException(nameof(receiver));
            treeId = (treeId ?? "").Trim();
            if (string.IsNullOrWhiteSpace(treeId))
                throw new ArgumentException("Behavior tree scoped receiver treeId is required.", nameof(treeId));
            var name = (receiver.ActionName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Behavior tree action receiver name is required.", nameof(receiver));
            if (!ScopedReceivers.TryGetValue(treeId, out var receivers))
            {
                receivers = new Dictionary<string, IPieBehaviorTreeActionReceiver>(StringComparer.OrdinalIgnoreCase);
                ScopedReceivers[treeId] = receivers;
            }
            receivers[name] = receiver;
        }

        public static bool Unregister(string actionName)
        {
            actionName = (actionName ?? "").Trim();
            return !string.IsNullOrWhiteSpace(actionName) && Receivers.Remove(actionName);
        }

        public static bool Unregister(string treeId, string actionName)
        {
            treeId = (treeId ?? "").Trim();
            actionName = (actionName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(treeId) || string.IsNullOrWhiteSpace(actionName))
                return false;
            if (!ScopedReceivers.TryGetValue(treeId, out var receivers))
                return false;
            var removed = receivers.Remove(actionName);
            if (receivers.Count == 0)
                ScopedReceivers.Remove(treeId);
            return removed;
        }

        public static bool UnregisterTree(string treeId)
        {
            treeId = (treeId ?? "").Trim();
            return !string.IsNullOrWhiteSpace(treeId) && ScopedReceivers.Remove(treeId);
        }

        public static bool TryExecute(PieBehaviorTreeActionContext context, out PieBehaviorTreeActionResult result)
        {
            result = null;
            var actionName = (context?.ActionName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(actionName))
            {
                result = Failure("Behavior tree action name is required.");
                return false;
            }

            var treeId = (context?.TreeId ?? "").Trim();
            IPieBehaviorTreeActionReceiver receiver = null;
            if (!string.IsNullOrWhiteSpace(treeId)
                && ScopedReceivers.TryGetValue(treeId, out var scoped)
                && scoped.TryGetValue(actionName, out var scopedReceiver))
                receiver = scopedReceiver;
            if (receiver == null)
                Receivers.TryGetValue(actionName, out receiver);

            if (receiver == null)
            {
                result = Failure("Behavior tree action receiver is not registered: action=" + actionName + " tree=" + treeId);
                return false;
            }

            try
            {
                result = receiver.Execute(context) ?? Failure("Behavior tree action receiver returned null: " + actionName);
            }
            catch (Exception ex)
            {
                result = Failure(ex.Message);
            }
            return result.success;
        }

        private static PieBehaviorTreeActionResult Failure(string message)
        {
            return new PieBehaviorTreeActionResult
            {
                success = false,
                resultJson = "{}",
                error = message ?? "Behavior tree action failed.",
                blackboardUpdates = new PieBehaviorTreeBlackboardEntry[0],
            };
        }

        private sealed class DebugRecordActionReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "pie.debug.record_action";

            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                var action = context?.ActionName ?? ActionName;
                var args = context?.ArgsJson ?? "{}";
                PieDiagnostics.Info($"[PieBehaviorTree] debug action tree={context?.TreeId ?? ""} action={action} args={args}");
                return new PieBehaviorTreeActionResult
                {
                    success = true,
                    resultJson = "{\"recorded\":true}",
                    error = "",
                    blackboardUpdates = new[]
                    {
                        new PieBehaviorTreeBlackboardEntry
                        {
                            key = "lastDebugAction",
                            type = "string",
                            stringValue = action,
                        },
                    },
                };
            }
        }
    }

    public static partial class PieBehaviorTreeRuntime
    {
        private const string ReentrantMutationError =
            "Behavior tree runtime mutation is not allowed inside an action receiver. Return blackboardUpdates or queue work for next frame.";
        private const int MaxLogs = 100;
        private const int MaxEvents = 32;
        private static readonly Dictionary<string, BehaviorTreeInstance> Trees =
            new Dictionary<string, BehaviorTreeInstance>(StringComparer.OrdinalIgnoreCase);
        private static long _nextTreeRevision;
        private static int actionExecutionDepth;

        internal static bool TryGetTreeIdentity(string treeId, out long revision, out string ownerToken)
        {
            revision = 0;
            ownerToken = "";
            if (string.IsNullOrWhiteSpace(treeId)) return false;
            if (!Trees.TryGetValue(treeId.Trim(), out var instance)) return false;
            revision = instance.InstanceRevision;
            ownerToken = instance.OwnerToken ?? "";
            return true;
        }

        public static int GetActiveTreeCount()
        {
            var count = 0;
            foreach (var instance in Trees.Values)
            {
                if (instance.Root != null && instance.Root.CurrentState == NPNode.State.ACTIVE)
                    count++;
            }
            return count;
        }

        public static string CreateJson(string argsJson)
        {
            EnsureCanMutateRuntime();
            var payload = ParseCreatePayload(argsJson);
            var treeId = FirstNonEmpty(payload.treeId, payload.id, payload.name);
            if (string.IsNullOrWhiteSpace(treeId))
                treeId = "tree_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            if (payload.root == null)
                throw new InvalidOperationException("root is required.");

            if (Trees.ContainsKey(treeId))
            {
                if (!payload.replaceExisting)
                    throw new InvalidOperationException("Behavior tree already exists: " + treeId);
            }

            long revision = System.Threading.Interlocked.Increment(ref _nextTreeRevision);
            var instance = new BehaviorTreeInstance(treeId, string.IsNullOrWhiteSpace(payload.name) ? treeId : payload.name.Trim(), revision, payload.ownerToken ?? "");
            instance.Root = new NPRoot(instance.Blackboard, instance.Clock, CompileNode(instance, payload.root));
            SetBlackboardEntries(instance, payload.blackboard);
            // Validate the replacement before removing the current strategy and its receivers.
            if (Trees.ContainsKey(treeId))
                Destroy(treeId);
            Trees[treeId] = instance;
            instance.Log("created");
            if (payload.start)
                Start(treeId);
            return JsonUtility.ToJson(BuildStatus(instance), true);
        }

        public static string StartJson(string argsJson)
        {
            EnsureCanMutateRuntime();
            var payload = ParseIdPayload(argsJson);
            var treeId = FirstNonEmpty(payload.treeId, payload.id);
            if (!string.IsNullOrEmpty(payload.expectedOwnerToken)
                && (!Trees.TryGetValue(treeId, out var inst) || !string.Equals(inst.OwnerToken, payload.expectedOwnerToken, StringComparison.Ordinal)))
            {
                return "{\"ok\":false,\"skipped\":\"owner_token_mismatch\",\"treeId\":\"" + Escape(treeId) + "\"}";
            }
            Start(treeId);
            return StatusJson(argsJson);
        }

        public static string StopJson(string argsJson)
        {
            EnsureCanMutateRuntime();
            var payload = ParseIdPayload(argsJson);
            var treeId = FirstNonEmpty(payload.treeId, payload.id);
            if (!string.IsNullOrEmpty(payload.expectedOwnerToken))
            {
                if (!Trees.TryGetValue(treeId, out var inst) || !string.Equals(inst.OwnerToken, payload.expectedOwnerToken, StringComparison.Ordinal))
                    return "{\"stopped\":false,\"skipped\":\"owner_token_mismatch\",\"treeId\":\"" + Escape(treeId) + "\"}";
            }
            Stop(treeId);
            return StatusJson(argsJson);
        }

        public static string DestroyJson(string argsJson)
        {
            EnsureCanMutateRuntime();
            var payload = ParseIdPayload(argsJson);
            var treeId = FirstNonEmpty(payload.treeId, payload.id);
            if (!string.IsNullOrEmpty(payload.expectedOwnerToken))
            {
                if (!Trees.TryGetValue(treeId, out var inst) || !string.Equals(inst.OwnerToken, payload.expectedOwnerToken, StringComparison.Ordinal))
                    return "{\"destroyed\":false,\"skipped\":\"owner_token_mismatch\",\"treeId\":\"" + Escape(treeId) + "\"}";
            }
            Destroy(treeId);
            return "{\"destroyed\":true,\"treeId\":\"" + Escape(treeId) + "\"}";
        }

        public static string StatusJson(string argsJson)
        {
            var payload = ParseIdPayload(argsJson);
            var treeId = FirstNonEmpty(payload.treeId, payload.id);
            if (!string.IsNullOrWhiteSpace(treeId))
            {
                if (!Trees.TryGetValue(treeId, out var instance))
                {
                    return JsonUtility.ToJson(new PieBehaviorTreeStatus
                    {
                        treeId = treeId,
                        found = false,
                        logs = new string[0],
                        blackboard = new PieBehaviorTreeBlackboardEntry[0],
                    }, true);
                }
                return JsonUtility.ToJson(BuildStatus(instance), true);
            }

            var items = new List<PieBehaviorTreeStatus>();
            foreach (var instance in Trees.Values)
                items.Add(BuildStatus(instance));
            return JsonUtility.ToJson(new PieBehaviorTreeStatusResult
            {
                trees = items.ToArray(),
            }, true);
        }

        public static string SetBlackboardJson(string argsJson)
        {
            EnsureCanMutateRuntime();
            var payload = ParseBlackboardPayload(argsJson);
            var treeId = FirstNonEmpty(payload.treeId, payload.id);
            if (!string.IsNullOrEmpty(payload.expectedOwnerToken)
                && (!Trees.TryGetValue(treeId, out var ownerCheck) || !string.Equals(ownerCheck.OwnerToken, payload.expectedOwnerToken, StringComparison.Ordinal)))
            {
                return "{\"ok\":false,\"skipped\":\"owner_token_mismatch\",\"treeId\":\"" + Escape(treeId) + "\"}";
            }
            var instance = RequireTree(treeId);
            SetBlackboardEntries(instance, payload.entries);
            PumpClock(instance, 0.001f, 3, "set_blackboard");
            instance.Log("blackboard updated: " + (payload.entries == null ? 0 : payload.entries.Length) + " entrie(s)");
            return JsonUtility.ToJson(BuildStatus(instance), true);
        }

        public static string GetBlackboardJson(string argsJson)
        {
            var instance = RequireTree(GetTreeId(argsJson));
            return JsonUtility.ToJson(new BlackboardEntriesResult
            {
                treeId = instance.TreeId,
                entries = instance.GetBlackboardSnapshot(),
            }, true);
        }

        public static void StopAll()
        {
            EnsureCanMutateRuntime();
            foreach (var treeId in new List<string>(Trees.Keys))
                Destroy(treeId);
        }

        private static void Start(string treeId)
        {
            var instance = RequireTree(treeId);
            if (instance.Root.CurrentState == NPNode.State.ACTIVE)
                return;
            instance.LastTickSource = "start";
            instance.Root.Start();
            instance.Log("started");
        }

        private static void Stop(string treeId)
        {
            var instance = RequireTree(treeId);
            if (instance.Root.CurrentState == NPNode.State.ACTIVE)
            {
                instance.Root.Stop();
                instance.Log("stopped");
            }
        }

        private static void Destroy(string treeId)
        {
            if (string.IsNullOrWhiteSpace(treeId))
                throw new InvalidOperationException("treeId is required.");
            if (!Trees.TryGetValue(treeId, out var instance))
                return;
            if (instance.Root != null && instance.Root.CurrentState == NPNode.State.ACTIVE)
                instance.Root.Stop();
            instance.Blackboard.Disable();
            Trees.Remove(treeId);
            PieBehaviorTreeActionRegistry.UnregisterTree(treeId);
            Pie.GameUse.PieGameUseBehaviorActions.UnbindTree(treeId);
            instance.Log("destroyed");
        }

        private static BehaviorTreeInstance RequireTree(string treeId)
        {
            if (string.IsNullOrWhiteSpace(treeId))
                throw new InvalidOperationException("treeId is required.");
            if (!Trees.TryGetValue(treeId, out var instance))
                throw new InvalidOperationException("Behavior tree not found: " + treeId);
            return instance;
        }

        private static string GetTreeId(string argsJson)
        {
            var payload = ParseIdPayload(argsJson);
            return FirstNonEmpty(payload.treeId, payload.id);
        }

        private static PieBehaviorTreeCreatePayload ParseCreatePayload(string argsJson)
        {
            var map = ParseJsonObject(argsJson);
            return new PieBehaviorTreeCreatePayload
            {
                treeId = GetString(map, "treeId"),
                id = GetString(map, "id"),
                name = GetString(map, "name"),
                root = ParseNodeSpec(GetObject(map, "root")),
                blackboard = ParseBlackboardEntries(GetArray(map, "blackboard")),
                start = GetBool(map, "start", false),
                replaceExisting = GetBool(map, "replaceExisting", true),
                ownerToken = GetString(map, "ownerToken"),
            };
        }

        private static PieBehaviorTreeIdPayload ParseIdPayload(string argsJson)
        {
            var map = ParseJsonObject(argsJson);
            return new PieBehaviorTreeIdPayload
            {
                treeId = GetString(map, "treeId"),
                id = GetString(map, "id"),
                expectedOwnerToken = GetString(map, "expectedOwnerToken"),
            };
        }

        private static PieBehaviorTreeBlackboardPayload ParseBlackboardPayload(string argsJson)
        {
            var map = ParseJsonObject(argsJson);
            return new PieBehaviorTreeBlackboardPayload
            {
                treeId = GetString(map, "treeId"),
                id = GetString(map, "id"),
                expectedOwnerToken = GetString(map, "expectedOwnerToken"),
                entries = ParseBlackboardEntries(GetArray(map, "entries")),
            };
        }

        private static PieBehaviorTreeNodeSpec ParseNodeSpec(Dictionary<string, object> map)
        {
            if (map == null)
                return null;

            var childrenValues = GetArray(map, "children");
            var children = new List<PieBehaviorTreeNodeSpec>();
            for (var i = 0; i < childrenValues.Count; i++)
            {
                var child = ParseNodeSpec(childrenValues[i] as Dictionary<string, object>);
                if (child != null)
                    children.Add(child);
            }

            return new PieBehaviorTreeNodeSpec
            {
                type = GetString(map, "type"),
                id = GetString(map, "id"),
                name = GetString(map, "name"),
                children = children.ToArray(),
                child = ParseNodeSpec(GetObject(map, "child")),
                key = GetString(map, "key"),
                valueKey = GetString(map, "valueKey"),
                op = GetString(map, "op"),
                value = ParseBlackboardEntry(GetObject(map, "value")),
                stopsOnChange = GetString(map, "stopsOnChange"),
                seconds = GetFloat(map, "seconds", 0f),
                action = GetString(map, "action"),
                argsJson = GetString(map, "argsJson"),
                intervalSeconds = GetFloat(map, "intervalSeconds", 0f),
                minIntervalSeconds = GetFloat(map, "minIntervalSeconds", 0f),
                successPolicy = GetString(map, "successPolicy"),
                failurePolicy = GetString(map, "failurePolicy"),
            };
        }

        private static PieBehaviorTreeBlackboardEntry[] ParseBlackboardEntries(List<object> values)
        {
            if (values == null || values.Count == 0)
                return new PieBehaviorTreeBlackboardEntry[0];
            var entries = new List<PieBehaviorTreeBlackboardEntry>();
            for (var i = 0; i < values.Count; i++)
            {
                var entry = ParseBlackboardEntry(values[i] as Dictionary<string, object>);
                if (entry != null)
                    entries.Add(entry);
            }
            return entries.ToArray();
        }

        private static PieBehaviorTreeBlackboardEntry ParseBlackboardEntry(Dictionary<string, object> map)
        {
            if (map == null)
                return null;
            return new PieBehaviorTreeBlackboardEntry
            {
                key = GetString(map, "key"),
                type = FirstNonEmpty(GetString(map, "type"), "string"),
                stringValue = GetString(map, "stringValue"),
                numberValue = GetFloat(map, "numberValue", 0f),
                intValue = GetInt(map, "intValue", 0),
                boolValue = GetBool(map, "boolValue", false),
                jsonValue = GetString(map, "jsonValue"),
            };
        }

        private static Dictionary<string, object> ParseJsonObject(string json)
        {
            var parsed = PieBehaviorTreeJson.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var map = parsed as Dictionary<string, object>;
            if (map == null)
                throw new InvalidOperationException("Behavior tree payload must be a JSON object.");
            return map;
        }

        private static Dictionary<string, object> GetObject(Dictionary<string, object> map, string key)
        {
            if (map == null || !map.TryGetValue(key, out var value))
                return null;
            return value as Dictionary<string, object>;
        }

        private static List<object> GetArray(Dictionary<string, object> map, string key)
        {
            if (map == null || !map.TryGetValue(key, out var value))
                return new List<object>();
            return value as List<object> ?? new List<object>();
        }

        private static string GetString(Dictionary<string, object> map, string key)
        {
            if (map == null || !map.TryGetValue(key, out var value) || value == null)
                return "";
            if (value is string text)
                return text;
            if (value is bool boolean)
                return boolean ? "true" : "false";
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }

        private static bool GetBool(Dictionary<string, object> map, string key, bool fallback)
        {
            if (map == null || !map.TryGetValue(key, out var value) || value == null)
                return fallback;
            if (value is bool boolean)
                return boolean;
            if (value is string text && bool.TryParse(text, out var parsed))
                return parsed;
            return fallback;
        }

        private static float GetFloat(Dictionary<string, object> map, string key, float fallback)
        {
            if (map == null || !map.TryGetValue(key, out var value) || value == null)
                return fallback;
            if (value is double number)
                return (float)number;
            if (value is float single)
                return single;
            if (value is int integer)
                return integer;
            if (value is string text && float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return fallback;
        }

        private static int GetInt(Dictionary<string, object> map, string key, int fallback)
        {
            if (map == null || !map.TryGetValue(key, out var value) || value == null)
                return fallback;
            if (value is double number)
                return (int)number;
            if (value is int integer)
                return integer;
            if (value is string text && int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return fallback;
        }

        private static NPNode CompileNode(BehaviorTreeInstance instance, PieBehaviorTreeNodeSpec spec, string parentType = "")
        {
            if (spec == null)
                throw new InvalidOperationException("Behavior tree node is required.");
            var type = (spec.type ?? "").Trim().ToLowerInvariant();
            NPNode node;
            switch (type)
            {
                case "selector":
                    node = new NPBehave.Selector(CompileChildren(instance, spec, type));
                    break;
                case "sequence":
                    node = new NPBehave.Sequence(CompileChildren(instance, spec, type));
                    break;
                case "parallel":
                    node = new NPBehave.Parallel(
                        ParseParallelPolicy(spec.successPolicy, NPBehave.Parallel.Policy.ALL),
                        ParseParallelPolicy(spec.failurePolicy, NPBehave.Parallel.Policy.ONE),
                        CompileChildren(instance, spec, type));
                    break;
                case "repeat":
                    node = CompileRepeatNode(instance, spec);
                    break;
                case "condition":
                    node = CompileConditionNode(instance, spec, parentType);
                    break;
                case "wait":
                    node = new NPBehave.Wait(Math.Max(0f, spec.seconds));
                    break;
                case "action":
                    RequireText(spec.action, "action.action");
                    node = new NPAction(() => ExecuteAction(instance, spec));
                    break;
                case "succeed":
                    node = new NPAction(() => true);
                    break;
                case "fail":
                    node = new NPAction(() => false);
                    break;
                default:
                    throw new InvalidOperationException(
                        "Unsupported behavior tree node type: " + type +
                        ". Valid types: selector, sequence, parallel, repeat, condition, wait, action, succeed, fail.");
            }

            var label = FirstNonEmpty(spec.id, spec.name, spec.action, type);
            if (!string.IsNullOrWhiteSpace(label))
                node.Label = label;
            return node;
        }

        private static NPNode CompileRepeatNode(BehaviorTreeInstance instance, PieBehaviorTreeNodeSpec spec)
        {
            if (spec.child == null)
                throw new InvalidOperationException("repeat node requires child.");
            var child = CompileNode(instance, spec.child, "repeat");
            var interval = Math.Max(0f, spec.intervalSeconds);
            if (interval > 0f)
                child = new NPBehave.Sequence(new NPBehave.Succeeder(child), new NPBehave.Wait(interval, 0f));
            return new NPBehave.Repeater(child);
        }

        private static NPNode[] CompileChildren(BehaviorTreeInstance instance, PieBehaviorTreeNodeSpec spec, string parentType)
        {
            var children = spec.children ?? new PieBehaviorTreeNodeSpec[0];
            if (children.Length == 0)
                throw new InvalidOperationException(spec.type + " node requires children.");
            var nodes = new NPNode[children.Length];
            for (var i = 0; i < children.Length; i++)
                nodes[i] = CompileNode(instance, children[i], parentType);
            return nodes;
        }

    }
}
