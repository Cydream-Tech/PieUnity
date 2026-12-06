using System;
using System.Collections.Generic;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using InputTouchPhase = UnityEngine.InputSystem.TouchPhase;
#endif

namespace Pie.GameUse
{
    /// <summary>
    /// Pure-logic virtual Gamepad &amp; multi-touch state machine (offline testable via dotnet
    /// without requiring Unity.InputSystem.dll, and used by PieInputHands under ENABLE_INPUT_SYSTEM).
    /// </summary>
    public sealed class PieVirtualGamepadState
    {
        public uint Buttons;
        public Vector2 LeftStick;
        public Vector2 RightStick;
        public float LeftTrigger;
        public float RightTrigger;
        public bool Dirty;

        public bool IsNeutral => Buttons == 0 && LeftStick.sqrMagnitude < 1e-6f && RightStick.sqrMagnitude < 1e-6f
            && LeftTrigger < 1e-4f && RightTrigger < 1e-4f;

        public void Reset()
        {
            Buttons = 0;
            LeftStick = Vector2.zero;
            RightStick = Vector2.zero;
            LeftTrigger = 0f;
            RightTrigger = 0f;
            Dirty = false;
        }

        public static bool TryParseButtonBit(string name, out int bit)
        {
            bit = -1;
            if (string.IsNullOrWhiteSpace(name)) return false;
            switch (name.Trim().ToLowerInvariant().Replace("_", "").Replace("-", ""))
            {
                case "up": case "dpadup": bit = 0; return true;
                case "down": case "dpaddown": bit = 1; return true;
                case "left": case "dpadleft": bit = 2; return true;
                case "right": case "dpadright": bit = 3; return true;
                case "north": case "y": case "triangle": case "buttonnorth": bit = 4; return true;
                case "east": case "b": case "circle": case "buttoneast": bit = 5; return true;
                case "south": case "a": case "cross": case "buttonsouth": bit = 6; return true;
                case "west": case "x": case "square": case "buttonwest": bit = 7; return true;
                case "leftstick": case "leftstickpress": case "l3": bit = 8; return true;
                case "rightstick": case "rightstickpress": case "r3": bit = 9; return true;
                case "leftshoulder": case "lb": case "l1": bit = 10; return true;
                case "rightshoulder": case "rb": case "r1": bit = 11; return true;
                case "start": case "menu": case "options": bit = 12; return true;
                case "select": case "back": case "view": case "share": bit = 13; return true;
                default: return false;
            }
        }

        public bool SetStick(string stick, float x, float y, out string error)
        {
            error = null;
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
            {
                error = "non-finite stick axis";
                return false;
            }
            var clamped = new Vector2(Mathf.Clamp(x, -1f, 1f), Mathf.Clamp(y, -1f, 1f));
            var norm = (stick ?? "").Trim().ToLowerInvariant();
            if (norm == "left" || norm == "l") { LeftStick = clamped; Dirty = true; return true; }
            if (norm == "right" || norm == "r") { RightStick = clamped; Dirty = true; return true; }
            error = "unknown stick (expected left or right)";
            return false;
        }

        public bool SetTrigger(string trigger, float value, out string error)
        {
            error = null;
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                error = "non-finite trigger value";
                return false;
            }
            var clamped = Mathf.Clamp01(value);
            var norm = (trigger ?? "").Trim().ToLowerInvariant();
            if (norm == "left" || norm == "l" || norm == "lt" || norm == "l2") { LeftTrigger = clamped; Dirty = true; return true; }
            if (norm == "right" || norm == "r" || norm == "rt" || norm == "r2") { RightTrigger = clamped; Dirty = true; return true; }
            error = "unknown trigger (expected left or right)";
            return false;
        }

        public void SetButtonBit(int bit, bool down)
        {
            if (bit < 0 || bit > 13) return;
            uint mask = 1u << bit;
            if (down) Buttons |= mask;
            else Buttons &= ~mask;
            Dirty = true;
        }
    }

    public enum PieTouchPhaseKind
    {
        None = 0,
        Began = 1,
        Moved = 2,
        Ended = 3,
        Canceled = 4,
        Stationary = 5,
    }

    public struct PieTouchEventFrame
    {
        public int TouchId; // 0 = frame boundary marker
        public PieTouchPhaseKind Phase;
        public Vector2 Position;
        public Vector2 Delta;
        public Vector2 StartPosition;
    }

    /// <summary>
    /// Pure-logic multi-touch finger state &amp; frame queue (up to 10 concurrent touches, touchId 1..10).
    /// </summary>
    public sealed class PieVirtualTouchState
    {
        public const int MaxTouchId = 10;
        public const int MaxSwipeSteps = 60;

        public sealed class ActiveFinger
        {
            public int TouchId;
            public Vector2 Position;
            public Vector2 StartPosition;
            public double StartTime;
        }

        private readonly Dictionary<int, ActiveFinger> _active = new Dictionary<int, ActiveFinger>();
        private readonly Queue<PieTouchEventFrame> _pending = new Queue<PieTouchEventFrame>();

        public int ActiveCount => _active.Count;
        public int PendingCount => _pending.Count;
        public bool HasWork => _active.Count > 0 || _pending.Count > 0;

        public static bool ValidateTouchId(int touchId, out string error)
        {
            if (touchId < 1 || touchId > MaxTouchId)
            {
                error = "touchId out of range (expected 1..10)";
                return false;
            }
            error = null;
            return true;
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        public bool EnqueueDown(int touchId, float x, float y, out string error)
        {
            if (!ValidateTouchId(touchId, out error)) return false;
            if (!Finite(x) || !Finite(y)) { error = "non-finite touch position"; return false; }
            var pos = new Vector2(x, y);
            _pending.Enqueue(new PieTouchEventFrame
            {
                TouchId = touchId,
                Phase = PieTouchPhaseKind.Began,
                Position = pos,
                StartPosition = pos,
                Delta = Vector2.zero,
            });
            return true;
        }

        public bool EnqueueMove(int touchId, float x, float y, out string error)
        {
            if (!ValidateTouchId(touchId, out error)) return false;
            if (!Finite(x) || !Finite(y)) { error = "non-finite touch position"; return false; }
            var pos = new Vector2(x, y);
            _pending.Enqueue(new PieTouchEventFrame
            {
                TouchId = touchId,
                Phase = PieTouchPhaseKind.Moved,
                Position = pos,
            });
            return true;
        }

        public bool EnqueueUp(int touchId, out string error)
        {
            if (!ValidateTouchId(touchId, out error)) return false;
            _pending.Enqueue(new PieTouchEventFrame
            {
                TouchId = touchId,
                Phase = PieTouchPhaseKind.Ended,
            });
            return true;
        }

        public bool EnqueueTap(int touchId, float x, float y, out string error)
        {
            if (!ValidateTouchId(touchId, out error)) return false;
            if (!Finite(x) || !Finite(y)) { error = "non-finite touch position"; return false; }
            var pos = new Vector2(x, y);
            _pending.Enqueue(new PieTouchEventFrame { TouchId = touchId, Phase = PieTouchPhaseKind.Began, Position = pos, StartPosition = pos });
            _pending.Enqueue(default); // frame marker
            _pending.Enqueue(default); // hold 2 frames
            _pending.Enqueue(new PieTouchEventFrame { TouchId = touchId, Phase = PieTouchPhaseKind.Ended, Position = pos, StartPosition = pos });
            _pending.Enqueue(default);
            return true;
        }

        public bool EnqueueSwipe(int touchId, float x1, float y1, float x2, float y2, int steps, out string error)
        {
            if (!ValidateTouchId(touchId, out error)) return false;
            if (!Finite(x1) || !Finite(y1) || !Finite(x2) || !Finite(y2)) { error = "non-finite swipe coordinates"; return false; }
            int clampedSteps = steps <= 0 ? 6 : Math.Min(MaxSwipeSteps, steps);
            var start = new Vector2(x1, y1);
            var end = new Vector2(x2, y2);
            _pending.Enqueue(new PieTouchEventFrame { TouchId = touchId, Phase = PieTouchPhaseKind.Began, Position = start, StartPosition = start });
            _pending.Enqueue(default);
            for (int i = 1; i <= clampedSteps; i++)
            {
                float t = i / (float)clampedSteps;
                var pos = Vector2.Lerp(start, end, t);
                _pending.Enqueue(new PieTouchEventFrame { TouchId = touchId, Phase = PieTouchPhaseKind.Moved, Position = pos, StartPosition = start });
                _pending.Enqueue(default);
            }
            _pending.Enqueue(new PieTouchEventFrame { TouchId = touchId, Phase = PieTouchPhaseKind.Ended, Position = end, StartPosition = start });
            _pending.Enqueue(default);
            return true;
        }

        public List<PieTouchEventFrame> CancelAllAndDrain()
        {
            _pending.Clear();
            var cancelled = new List<PieTouchEventFrame>(_active.Count);
            foreach (var kv in _active)
            {
                cancelled.Add(new PieTouchEventFrame
                {
                    TouchId = kv.Key,
                    Phase = PieTouchPhaseKind.Canceled,
                    Position = kv.Value.Position,
                    StartPosition = kv.Value.StartPosition,
                    Delta = Vector2.zero,
                });
            }
            _active.Clear();
            return cancelled;
        }

        public void Reset()
        {
            _pending.Clear();
            _active.Clear();
        }

        /// <summary>
        /// Advances one input update frame, returning the touch events to emit on this tick.
        /// Multiple fingers without a frame marker between them emit in the same frame (true multi-touch).
        /// </summary>
        public List<PieTouchEventFrame> StepFrame(double nowSeconds)
        {
            var emitted = new List<PieTouchEventFrame>();
            var touchedThisFrame = new HashSet<int>();
            while (_pending.Count > 0)
            {
                var ev = _pending.Dequeue();
                if (ev.TouchId == 0) break; // frame boundary marker

                if (ev.Phase == PieTouchPhaseKind.Began)
                {
                    if (_active.TryGetValue(ev.TouchId, out var existing))
                    {
                        // Unity Touchscreen allocates a new native touch slot per Began.
                        // Convert duplicate active Began into Moved so at most one native slot exists per touchId.
                        ev.Phase = PieTouchPhaseKind.Moved;
                        ev.Delta = ev.Position - existing.Position;
                        ev.StartPosition = existing.StartPosition;
                        existing.Position = ev.Position;
                    }
                    else
                    {
                        _active[ev.TouchId] = new ActiveFinger
                        {
                            TouchId = ev.TouchId,
                            Position = ev.Position,
                            StartPosition = ev.Position,
                            StartTime = nowSeconds,
                        };
                        ev.StartPosition = ev.Position;
                        ev.Delta = Vector2.zero;
                    }
                    emitted.Add(ev);
                    touchedThisFrame.Add(ev.TouchId);
                }
                else if (ev.Phase == PieTouchPhaseKind.Moved)
                {
                    if (!_active.TryGetValue(ev.TouchId, out var finger))
                    {
                        finger = new ActiveFinger
                        {
                            TouchId = ev.TouchId,
                            Position = ev.Position,
                            StartPosition = ev.Position,
                            StartTime = nowSeconds,
                        };
                        _active[ev.TouchId] = finger;
                        ev.Phase = PieTouchPhaseKind.Began;
                        ev.Delta = Vector2.zero;
                        ev.StartPosition = ev.Position;
                    }
                    else
                    {
                        ev.Delta = ev.Position - finger.Position;
                        ev.StartPosition = finger.StartPosition;
                        finger.Position = ev.Position;
                    }
                    emitted.Add(ev);
                    touchedThisFrame.Add(ev.TouchId);
                }
                else if (ev.Phase == PieTouchPhaseKind.Ended || ev.Phase == PieTouchPhaseKind.Canceled)
                {
                    if (_active.TryGetValue(ev.TouchId, out var finger))
                    {
                        if (ev.Position == Vector2.zero && finger.Position != Vector2.zero)
                            ev.Position = finger.Position;
                        ev.Delta = ev.Position - finger.Position;
                        ev.StartPosition = finger.StartPosition;
                        _active.Remove(ev.TouchId);
                        emitted.Add(ev);
                        touchedThisFrame.Add(ev.TouchId);
                    }
                }
            }

            // Re-emit held fingers as Stationary so games polling continuous touches keep seeing them.
            foreach (var kv in _active)
            {
                if (touchedThisFrame.Contains(kv.Key)) continue;
                emitted.Add(new PieTouchEventFrame
                {
                    TouchId = kv.Key,
                    Phase = PieTouchPhaseKind.Stationary,
                    Position = kv.Value.Position,
                    StartPosition = kv.Value.StartPosition,
                    Delta = Vector2.zero,
                });
            }
            return emitted;
        }
    }

#if ENABLE_INPUT_SYSTEM
    public static partial class PieInputHands
    {
        private static readonly PieVirtualGamepadState _gamepadState = new PieVirtualGamepadState();
        private static readonly Queue<(int? bit, bool down)> PendingGamepad = new Queue<(int?, bool)>();
        private static readonly PieVirtualTouchState _touchState = new PieVirtualTouchState();
        private static bool _gamepadLastEmittedActive;
        private static bool _gamepadReleaseQueued;
        private static bool _touchCancelQueued;
        private static Gamepad _legacyDownGamepad;
        private static Touchscreen _legacyDownTouchscreen;

        private static int ExtendedPendingCount => PendingGamepad.Count + _touchState.PendingCount + (_gamepadState.Dirty ? 1 : 0);
        private static int ActiveTouchCount => _touchState.ActiveCount;
        private static bool HasPendingExtendedInput =>
            PendingGamepad.Count > 0 || _gamepadState.Dirty || !_gamepadState.IsNeutral
            || _gamepadLastEmittedActive || _gamepadReleaseQueued
            || _touchState.HasWork || _touchCancelQueued;

        private static void ClearExtendedDevicesState()
        {
            PendingGamepad.Clear();
            _gamepadState.Reset();
            _gamepadLastEmittedActive = false;
            _gamepadReleaseQueued = false;
            _touchState.Reset();
            _touchCancelQueued = false;
            _legacyDownGamepad = null;
            _legacyDownTouchscreen = null;
        }

        private static void ReleaseAllExtendedDevices()
        {
            PendingGamepad.Clear();
            _gamepadState.Reset();
            _gamepadState.Dirty = true;
            _gamepadReleaseQueued = true;
            _touchCancelQueued = true;
        }

        private static void StopLegacyExtendedDevices()
        {
            if (_legacyDownGamepad != null && _legacyDownGamepad.added && _legacyDownGamepad.enabled)
                InputSystem.QueueStateEvent(_legacyDownGamepad, new GamepadState());
            if (_legacyDownTouchscreen != null && _legacyDownTouchscreen.added && _legacyDownTouchscreen.enabled)
            {
                var cancels = _touchState.CancelAllAndDrain();
                for (int i = 0; i < cancels.Count; i++)
                    QueueTouchEvent(_legacyDownTouchscreen, cancels[i]);
            }
        }

        private static Gamepad ResolveTargetGamepad(bool acquireIfOwned)
        {
            if (_session != null)
            {
                if (!acquireIfOwned) return _session.Gamepad;
                if (_session.Gamepad != null && _session.Gamepad.added && _session.Gamepad.enabled) return _session.Gamepad;
                if (_acquiring || _releasing) throw new InvalidOperationException("input lease transition in progress");
                var owner = _owner;
                _acquiring = true;
                Gamepad pad = null;
                bool threw = false;
                try { pad = _session.EnsureGamepad(); }
                catch { threw = true; throw; }
                finally
                {
                    _acquiring = false;
                    // Run deferred revocation even when EnsureGamepad threw so physical devices are restored.
                    if (_releaseRequested) EndOwnedInput(owner);
                }
                if (!threw && (_session == null || pad == null || !pad.added || !pad.enabled))
                    throw new InvalidOperationException("input revoked during gamepad acquisition");
                return pad;
            }
            return Gamepad.current;
        }

        private static Touchscreen ResolveTargetTouchscreen(bool acquireIfOwned)
        {
            if (_session != null)
            {
                if (!acquireIfOwned) return _session.Touchscreen;
                if (_session.Touchscreen != null && _session.Touchscreen.added && _session.Touchscreen.enabled) return _session.Touchscreen;
                if (_acquiring || _releasing) throw new InvalidOperationException("input lease transition in progress");
                var owner = _owner;
                _acquiring = true;
                Touchscreen ts = null;
                bool threw = false;
                try { ts = _session.EnsureTouchscreen(); }
                catch { threw = true; throw; }
                finally
                {
                    _acquiring = false;
                    // Run deferred revocation even when EnsureTouchscreen threw so physical devices are restored.
                    if (_releaseRequested) EndOwnedInput(owner);
                }
                if (!threw && (_session == null || ts == null || !ts.added || !ts.enabled))
                    throw new InvalidOperationException("input revoked during touchscreen acquisition");
                return ts;
            }
            return Touchscreen.current;
        }

        [UnityEngine.Scripting.Preserve]
        public static string GamepadStick(string stick, float x, float y)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_gamepadState.SetStick(stick, x, y, out var err)) return Json(false, err);
            EnsureDriver();
            try { ResolveTargetGamepad(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string GamepadTrigger(string trigger, float value)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_gamepadState.SetTrigger(trigger, value, out var err)) return Json(false, err);
            EnsureDriver();
            try { ResolveTargetGamepad(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string GamepadButtonPress(string buttonName)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!PieVirtualGamepadState.TryParseButtonBit(buttonName, out int bit))
                return Json(false, $"unknown gamepad button {buttonName}");
            EnsureDriver();
            try { ResolveTargetGamepad(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            PendingGamepad.Enqueue((bit, true));
            PendingGamepad.Enqueue((null, false));
            PendingGamepad.Enqueue((null, false));
            PendingGamepad.Enqueue((bit, false));
            PendingGamepad.Enqueue((null, false));
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string GamepadButtonHold(string buttonName)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!PieVirtualGamepadState.TryParseButtonBit(buttonName, out int bit))
                return Json(false, $"unknown gamepad button {buttonName}");
            EnsureDriver();
            try { ResolveTargetGamepad(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            PendingGamepad.Enqueue((bit, true));
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string GamepadButtonRelease(string buttonName)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!PieVirtualGamepadState.TryParseButtonBit(buttonName, out int bit))
                return Json(false, $"unknown gamepad button {buttonName}");
            if (!_driver) return Json(true, null);
            PendingGamepad.Enqueue((bit, false));
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string GamepadReset()
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_driver) return Json(true, null);
            PendingGamepad.Clear();
            _gamepadState.Reset();
            _gamepadState.Dirty = true;
            _gamepadReleaseQueued = true;
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string TouchDown(int touchId, float x, float y)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_touchState.EnqueueDown(touchId, x, y, out var err)) return Json(false, err);
            EnsureDriver();
            try { ResolveTargetTouchscreen(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string TouchMove(int touchId, float x, float y)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_touchState.EnqueueMove(touchId, x, y, out var err)) return Json(false, err);
            EnsureDriver();
            try { ResolveTargetTouchscreen(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string TouchUp(int touchId)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (touchId < 1 || touchId > 10) return Json(false, $"touchId must be 1..10 (got {touchId})");
            if (!_driver) return Json(true, null);
            if (!_touchState.EnqueueUp(touchId, out var err)) return Json(false, err);
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string TouchTap(int touchId, float x, float y)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_touchState.EnqueueTap(touchId, x, y, out var err)) return Json(false, err);
            EnsureDriver();
            try { ResolveTargetTouchscreen(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string TouchSwipe(int touchId, float x1, float y1, float x2, float y2, int steps = 6)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_touchState.EnqueueSwipe(touchId, x1, y1, x2, y2, steps, out var err)) return Json(false, err);
            EnsureDriver();
            try { ResolveTargetTouchscreen(acquireIfOwned: true); }
            catch (Exception ex) { return Json(false, ex.Message); }
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string TouchCancelAll()
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!_driver) return Json(true, null);
            _touchCancelQueued = true;
            return Json(true, null);
        }

        private static void ApplyExtendedDevicesInput()
        {
            // 1. Gamepad
            while (PendingGamepad.Count > 0)
            {
                var (bit, down) = PendingGamepad.Dequeue();
                if (bit == null) break;
                _gamepadState.SetButtonBit(bit.Value, down);
            }
            var gamepad = ResolveTargetGamepad(acquireIfOwned: false);
            if (gamepad != null && (_gamepadState.Dirty || !_gamepadState.IsNeutral || _gamepadLastEmittedActive || _gamepadReleaseQueued || (_session != null && _session.Gamepad != null)))
            {
                var state = new GamepadState
                {
                    leftStick = _gamepadState.LeftStick,
                    rightStick = _gamepadState.RightStick,
                    leftTrigger = _gamepadState.LeftTrigger,
                    rightTrigger = _gamepadState.RightTrigger,
                };
                uint bits = _gamepadState.Buttons;
                if ((bits & (1u << 0)) != 0) state = state.WithButton(GamepadButton.DpadUp);
                if ((bits & (1u << 1)) != 0) state = state.WithButton(GamepadButton.DpadDown);
                if ((bits & (1u << 2)) != 0) state = state.WithButton(GamepadButton.DpadLeft);
                if ((bits & (1u << 3)) != 0) state = state.WithButton(GamepadButton.DpadRight);
                if ((bits & (1u << 4)) != 0) state = state.WithButton(GamepadButton.North);
                if ((bits & (1u << 5)) != 0) state = state.WithButton(GamepadButton.East);
                if ((bits & (1u << 6)) != 0) state = state.WithButton(GamepadButton.South);
                if ((bits & (1u << 7)) != 0) state = state.WithButton(GamepadButton.West);
                if ((bits & (1u << 8)) != 0) state = state.WithButton(GamepadButton.LeftStick);
                if ((bits & (1u << 9)) != 0) state = state.WithButton(GamepadButton.RightStick);
                if ((bits & (1u << 10)) != 0) state = state.WithButton(GamepadButton.LeftShoulder);
                if ((bits & (1u << 11)) != 0) state = state.WithButton(GamepadButton.RightShoulder);
                if ((bits & (1u << 12)) != 0) state = state.WithButton(GamepadButton.Start);
                if ((bits & (1u << 13)) != 0) state = state.WithButton(GamepadButton.Select);

                InputSystem.QueueStateEvent(gamepad, state);
                _gamepadLastEmittedActive = !_gamepadState.IsNeutral;
                if (_session == null) _legacyDownGamepad = _gamepadLastEmittedActive ? gamepad : null;
                _gamepadState.Dirty = false;
                _gamepadReleaseQueued = false;
            }
            else if (gamepad == null)
            {
                _gamepadLastEmittedActive = false;
                _gamepadReleaseQueued = false;
            }

            // 2. Touchscreen
            var touchscreen = ResolveTargetTouchscreen(acquireIfOwned: false);
            if (_touchCancelQueued)
            {
                _touchCancelQueued = false;
                var cancels = _touchState.CancelAllAndDrain();
                if (touchscreen != null)
                {
                    for (int i = 0; i < cancels.Count; i++)
                        QueueTouchEvent(touchscreen, cancels[i]);
                }
                if (_session == null) _legacyDownTouchscreen = null;
                return;
            }
            if (_touchState.HasWork)
            {
                var events = _touchState.StepFrame(Time.realtimeSinceStartupAsDouble);
                if (touchscreen != null)
                {
                    for (int i = 0; i < events.Count; i++)
                        QueueTouchEvent(touchscreen, events[i]);
                    if (_session == null)
                        _legacyDownTouchscreen = _touchState.ActiveCount > 0 ? touchscreen : null;
                }
            }
        }

        private static void QueueTouchEvent(Touchscreen touchscreen, PieTouchEventFrame frame)
        {
            var touch = new TouchState
            {
                touchId = frame.TouchId,
                position = frame.Position,
                delta = frame.Delta,
                startPosition = frame.StartPosition,
                phase = ToInputTouchPhase(frame.Phase),
                pressure = frame.Phase == PieTouchPhaseKind.Ended || frame.Phase == PieTouchPhaseKind.Canceled ? 0f : 1f,
                tapCount = frame.Phase == PieTouchPhaseKind.Began ? (byte)1 : (byte)0,
                isPrimaryTouch = frame.TouchId == 1,
            };
            InputSystem.QueueStateEvent(touchscreen, touch);
        }

        private static InputTouchPhase ToInputTouchPhase(PieTouchPhaseKind phase)
        {
            switch (phase)
            {
                case PieTouchPhaseKind.Began: return InputTouchPhase.Began;
                case PieTouchPhaseKind.Moved: return InputTouchPhase.Moved;
                case PieTouchPhaseKind.Ended: return InputTouchPhase.Ended;
                case PieTouchPhaseKind.Canceled: return InputTouchPhase.Canceled;
                case PieTouchPhaseKind.Stationary: return InputTouchPhase.Stationary;
                default: return InputTouchPhase.None;
            }
        }
    }
#endif
}
