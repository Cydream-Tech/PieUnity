using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Pie.GameUse
{
    /// <summary>
    /// Game-neutral NPBehave action receivers that let a 60fps C# behavior tree drive
    /// Game-Use virtual inputs (Keyboard, Mouse, Gamepad, Touchscreen) and blackboard
    /// state transitions without JS round-trips per frame.
    ///
    /// Dormant by default (no boot-time load hook). Call EnsureRegistered()
    /// lazily when attaching a Game-Use reactive behavior tree. Every input action is
    /// fail-closed when GameUseAllowed is false, no owned input lease is active, or
    /// the executing tree is not bound to the active lease generation.
    /// </summary>
    public static class PieGameUseBehaviorActions
    {
        private readonly struct LeaseBinding
        {
            public readonly long LeaseGeneration;
            public readonly long TreeRevision;

            public LeaseBinding(long leaseGeneration, long treeRevision)
            {
                LeaseGeneration = leaseGeneration;
                TreeRevision = treeRevision;
            }
        }

        private static readonly Dictionary<string, LeaseBinding> _treeLeaseBindings = new Dictionary<string, LeaseBinding>(StringComparer.OrdinalIgnoreCase);

        [UnityEngine.Scripting.Preserve]
        public static string EnsureRegistered()
        {
            PieBehaviorTreeActionRegistry.Register(new KeyHoldReceiver());
            PieBehaviorTreeActionRegistry.Register(new KeyReleaseReceiver());
            PieBehaviorTreeActionRegistry.Register(new KeyPressReceiver());
            PieBehaviorTreeActionRegistry.Register(new ReleaseAllReceiver());
            PieBehaviorTreeActionRegistry.Register(new GamepadStickReceiver());
            PieBehaviorTreeActionRegistry.Register(new GamepadTriggerReceiver());
            PieBehaviorTreeActionRegistry.Register(new GamepadButtonReceiver("game_use.gamepad_press", GamepadButtonMode.Press));
            PieBehaviorTreeActionRegistry.Register(new GamepadButtonReceiver("game_use.gamepad_hold", GamepadButtonMode.Hold));
            PieBehaviorTreeActionRegistry.Register(new GamepadButtonReceiver("game_use.gamepad_release", GamepadButtonMode.Release));
            PieBehaviorTreeActionRegistry.Register(new MouseLookReceiver());
            PieBehaviorTreeActionRegistry.Register(new MouseButtonReceiver());
            PieBehaviorTreeActionRegistry.Register(new TouchActionReceiver("game_use.touch_down", TouchActionMode.Down));
            PieBehaviorTreeActionRegistry.Register(new TouchActionReceiver("game_use.touch_move", TouchActionMode.Move));
            PieBehaviorTreeActionRegistry.Register(new TouchActionReceiver("game_use.touch_up", TouchActionMode.Up));
            PieBehaviorTreeActionRegistry.Register(new TouchActionReceiver("game_use.touch_tap", TouchActionMode.Tap));
            PieBehaviorTreeActionRegistry.Register(new BlackboardSetReceiver());
            return "{\"ok\":true,\"registered\":true}";
        }

        [UnityEngine.Scripting.Preserve]
        public static string BindTreeToCurrentLease(string treeId, string expectedOwnerToken = "")
        {
            if (string.IsNullOrWhiteSpace(treeId))
                return "{\"ok\":false,\"error\":\"treeId is required\"}";
#if ENABLE_INPUT_SYSTEM
            long gen = PieInputHands.ActiveLeaseGeneration;
            if (gen <= 0)
                return "{\"ok\":false,\"error\":\"NO_OWNED_INPUT_LEASE\"}";
            string trimmed = treeId.Trim();
            if (!PieBehaviorTreeRuntime.TryGetTreeIdentity(trimmed, out long rev, out string actualOwner))
                return "{\"ok\":false,\"error\":\"TREE_NOT_FOUND\"}";
            if (!string.IsNullOrEmpty(expectedOwnerToken) && !string.Equals(actualOwner, expectedOwnerToken, StringComparison.Ordinal))
                return "{\"ok\":false,\"error\":\"TREE_OWNER_TOKEN_MISMATCH\"}";
            _treeLeaseBindings[trimmed] = new LeaseBinding(gen, rev);
            return "{\"ok\":true}";
#else
            return "{\"ok\":false,\"error\":\"INPUT_SYSTEM_UNAVAILABLE\"}";
#endif
        }

        [UnityEngine.Scripting.Preserve]
        public static string UnbindTree(string treeId)
        {
            if (!string.IsNullOrWhiteSpace(treeId))
                _treeLeaseBindings.Remove(treeId.Trim());
            return "{\"ok\":true}";
        }

        internal static void InvalidateLeaseGeneration(long generation)
        {
            if (generation <= 0 || _treeLeaseBindings.Count == 0) return;
            var toRemove = new List<string>();
            foreach (var kv in _treeLeaseBindings)
            {
                if (kv.Value.LeaseGeneration == generation) toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++)
                _treeLeaseBindings.Remove(toRemove[i]);
        }

        private static bool CheckInputAllowed(PieBehaviorTreeActionContext context, out PieBehaviorTreeActionResult errorResult)
        {
            if (!PieRuntimeOptions.GameUseAllowed)
            {
                errorResult = new PieBehaviorTreeActionResult { success = false, error = "GAME_USE_DISABLED" };
                return false;
            }
#if ENABLE_INPUT_SYSTEM
            long activeGen = PieInputHands.ActiveLeaseGeneration;
            if (activeGen <= 0)
            {
                errorResult = new PieBehaviorTreeActionResult { success = false, error = "NO_OWNED_INPUT_LEASE" };
                return false;
            }
            string treeId = (context?.TreeId ?? "").Trim();
            if (string.IsNullOrEmpty(treeId)
                || !_treeLeaseBindings.TryGetValue(treeId, out var binding)
                || binding.LeaseGeneration != activeGen
                || !PieBehaviorTreeRuntime.TryGetTreeIdentity(treeId, out long liveRev, out _)
                || liveRev != binding.TreeRevision)
            {
                errorResult = new PieBehaviorTreeActionResult { success = false, error = "TREE_NOT_BOUND_TO_ACTIVE_LEASE" };
                return false;
            }
            errorResult = null;
            return true;
#else
            errorResult = new PieBehaviorTreeActionResult { success = false, error = "INPUT_SYSTEM_UNAVAILABLE" };
            return false;
#endif
        }

        private static PieBehaviorTreeActionResult FromHandsJson(string raw)
        {
            bool ok = !string.IsNullOrEmpty(raw) && raw.IndexOf("\"ok\":true", StringComparison.Ordinal) >= 0;
            return new PieBehaviorTreeActionResult
            {
                success = ok,
                resultJson = string.IsNullOrEmpty(raw) ? "{}" : raw,
                error = ok ? "" : (raw ?? "input call failed"),
            };
        }

        private static float ReadFloatOrBlackboard(PieBehaviorTreeActionContext ctx, float literal, string keyName)
        {
            if (string.IsNullOrWhiteSpace(keyName) || ctx?.Blackboard == null) return literal;
            string trimmed = keyName.Trim();
            for (int i = 0; i < ctx.Blackboard.Length; i++)
            {
                var entry = ctx.Blackboard[i];
                if (entry == null || !string.Equals(entry.key, trimmed, StringComparison.Ordinal)) continue;
                string type = (entry.type ?? "").Trim().ToLowerInvariant();
                if (type == "number" || type == "float") return entry.numberValue;
                if (type == "int" || type == "integer") return entry.intValue;
                if (float.TryParse(entry.stringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                    return parsed;
            }
            return literal;
        }

        [Serializable]
        private sealed class KeyPayload { public string key = ""; }

        [Serializable]
        private sealed class StickPayload
        {
            public string stick = "left";
            public float x;
            public float y;
            public string xKey = "";
            public string yKey = "";
        }

        [Serializable]
        private sealed class TriggerPayload
        {
            public string trigger = "right";
            public float value;
            public string valueKey = "";
        }

        [Serializable]
        private sealed class GamepadButtonPayload { public string button = ""; }

        [Serializable]
        private sealed class MouseLookPayload
        {
            public float dx;
            public float dy;
            public string dxKey = "";
            public string dyKey = "";
        }

        [Serializable]
        private sealed class MouseButtonPayload
        {
            public int button;
            public bool down = true;
        }

        [Serializable]
        private sealed class TouchPayload
        {
            public int touchId = 1;
            public float x;
            public float y;
            public string xKey = "";
            public string yKey = "";
        }

        [Serializable]
        private sealed class BlackboardSetPayload
        {
            public string key = "";
            public string type = "string";
            public string stringValue = "";
            public float numberValue;
            public int intValue;
            public bool boolValue;
            public string jsonValue = "";
        }

        private static bool TryParsePayload<T>(string argsJson, out T payload, out PieBehaviorTreeActionResult errorResult) where T : new()
        {
            errorResult = null;
            if (string.IsNullOrWhiteSpace(argsJson))
            {
                payload = new T();
                return true;
            }
            string trimmed = argsJson.Trim();
            if (!trimmed.StartsWith("{", StringComparison.Ordinal) || !trimmed.EndsWith("}", StringComparison.Ordinal))
            {
                payload = default;
                errorResult = new PieBehaviorTreeActionResult { success = false, error = "INVALID_ACTION_PAYLOAD_JSON" };
                return false;
            }
            try
            {
                var parsed = JsonUtility.FromJson<T>(trimmed);
                if (parsed == null)
                {
                    payload = default;
                    errorResult = new PieBehaviorTreeActionResult { success = false, error = "INVALID_ACTION_PAYLOAD_JSON" };
                    return false;
                }
                payload = parsed;
                return true;
            }
            catch (Exception ex)
            {
                payload = default;
                errorResult = new PieBehaviorTreeActionResult { success = false, error = "INVALID_ACTION_PAYLOAD_JSON: " + ex.Message };
                return false;
            }
        }

        private sealed class KeyHoldReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.key_hold";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<KeyPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                return FromHandsJson(PieInputHands.Hold(p.key));
#else
                return err;
#endif
            }
        }

        private sealed class KeyReleaseReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.key_release";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<KeyPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                return FromHandsJson(PieInputHands.Release(p.key));
#else
                return err;
#endif
            }
        }

        private sealed class KeyPressReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.key_press";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<KeyPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                return FromHandsJson(PieInputHands.Press(p.key));
#else
                return err;
#endif
            }
        }

        private sealed class ReleaseAllReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.release_all";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                return FromHandsJson(PieInputHands.ReleaseAll());
#else
                return err;
#endif
            }
        }

        private sealed class GamepadStickReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.gamepad_stick";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<StickPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                float x = ReadFloatOrBlackboard(context, p.x, p.xKey);
                float y = ReadFloatOrBlackboard(context, p.y, p.yKey);
                return FromHandsJson(PieInputHands.GamepadStick(p.stick, x, y));
#else
                return err;
#endif
            }
        }

        private sealed class GamepadTriggerReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.gamepad_trigger";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<TriggerPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                float value = ReadFloatOrBlackboard(context, p.value, p.valueKey);
                return FromHandsJson(PieInputHands.GamepadTrigger(p.trigger, value));
#else
                return err;
#endif
            }
        }

        private enum GamepadButtonMode { Press, Hold, Release }

        private sealed class GamepadButtonReceiver : IPieBehaviorTreeActionReceiver
        {
            private readonly GamepadButtonMode _mode;
            public string ActionName { get; }
            public GamepadButtonReceiver(string actionName, GamepadButtonMode mode) { ActionName = actionName; _mode = mode; }
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<GamepadButtonPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                switch (_mode)
                {
                    case GamepadButtonMode.Hold: return FromHandsJson(PieInputHands.GamepadButtonHold(p.button));
                    case GamepadButtonMode.Release: return FromHandsJson(PieInputHands.GamepadButtonRelease(p.button));
                    default: return FromHandsJson(PieInputHands.GamepadButtonPress(p.button));
                }
#else
                return err;
#endif
            }
        }

        private sealed class MouseLookReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.mouse_look";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<MouseLookPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                float dx = ReadFloatOrBlackboard(context, p.dx, p.dxKey);
                float dy = ReadFloatOrBlackboard(context, p.dy, p.dyKey);
                return FromHandsJson(PieInputHands.MouseLook(dx, dy));
#else
                return err;
#endif
            }
        }

        private sealed class MouseButtonReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.mouse_button";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<MouseButtonPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                return FromHandsJson(PieInputHands.MouseButton(p.button, p.down));
#else
                return err;
#endif
            }
        }

        private enum TouchActionMode { Down, Move, Up, Tap }

        private sealed class TouchActionReceiver : IPieBehaviorTreeActionReceiver
        {
            private readonly TouchActionMode _mode;
            public string ActionName { get; }
            public TouchActionReceiver(string actionName, TouchActionMode mode) { ActionName = actionName; _mode = mode; }
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!CheckInputAllowed(context, out var err)) return err;
#if ENABLE_INPUT_SYSTEM
                if (!TryParsePayload<TouchPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                float x = ReadFloatOrBlackboard(context, p.x, p.xKey);
                float y = ReadFloatOrBlackboard(context, p.y, p.yKey);
                switch (_mode)
                {
                    case TouchActionMode.Move: return FromHandsJson(PieInputHands.TouchMove(p.touchId, x, y));
                    case TouchActionMode.Up: return FromHandsJson(PieInputHands.TouchUp(p.touchId));
                    case TouchActionMode.Tap: return FromHandsJson(PieInputHands.TouchTap(p.touchId, x, y));
                    default: return FromHandsJson(PieInputHands.TouchDown(p.touchId, x, y));
                }
#else
                return err;
#endif
            }
        }

        private sealed class BlackboardSetReceiver : IPieBehaviorTreeActionReceiver
        {
            public string ActionName => "game_use.blackboard_set";
            public PieBehaviorTreeActionResult Execute(PieBehaviorTreeActionContext context)
            {
                if (!TryParsePayload<BlackboardSetPayload>(context.ArgsJson, out var p, out var parseErr)) return parseErr;
                if (string.IsNullOrWhiteSpace(p.key))
                    return new PieBehaviorTreeActionResult { success = false, error = "blackboard_set requires key" };
                string normType = string.IsNullOrWhiteSpace(p.type) ? "string" : p.type.Trim().ToLowerInvariant();
                if (normType != "string" && normType != "number" && normType != "float" && normType != "int" && normType != "integer" && normType != "bool" && normType != "boolean" && normType != "json")
                {
                    return new PieBehaviorTreeActionResult { success = false, error = "blackboard_set unsupported type: " + p.type };
                }
                return new PieBehaviorTreeActionResult
                {
                    success = true,
                    resultJson = "{\"ok\":true}",
                    blackboardUpdates = new[]
                    {
                        new PieBehaviorTreeBlackboardEntry
                        {
                            key = p.key.Trim(),
                            type = normType,
                            stringValue = p.stringValue ?? "",
                            numberValue = p.numberValue,
                            intValue = p.intValue,
                            boolValue = p.boolValue,
                            jsonValue = p.jsonValue ?? "",
                        },
                    },
                };
            }
        }
    }
}
