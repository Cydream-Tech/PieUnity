#if ENABLE_INPUT_SYSTEM
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace Pie.GameUse
{
    /// <summary>
    /// Game Use input hands. Synthesizes Input System device state so a game-use decider
    /// can play any game that reads Keyboard/Mouse through the Input System
    /// — no per-game adapter needed for input.
    ///
    /// The surface mirrors the field-studied Autopilot hands: press (tap),
    /// hold (leased until released), release, release_all, plus a 2D move
    /// axis for twin-stick style reads. Calls are queued and applied on the
    /// next Dynamic input update so device state never changes mid-frame from a script.
    ///
    /// Reachable from scripts as CS.Pie.GameUse.PieInputHands.* and from the
    /// dev RPC host as game_use.input.*. Compiled only when the Input System
    /// package is present (ENABLE_INPUT_SYSTEM).
    /// </summary>
    public static class PieInputHands
    {
        private static readonly HashSet<Key> Held = new HashSet<Key>();
        // One entry per Update tick: a key state change, or a frame marker
        // (null) that just advances the queue by one Update.
        private static readonly Queue<(Key? key, bool down)> Pending = new Queue<(Key?, bool)>();
        private static Vector2 _axis;
        private static bool _axisQueued;
        private static Vector2 _queuedAxis;
        private static PieInputHandsDriver _driver;
        // Episode activity guard (see Update): while a game-use episode is
        // pressing keys, a human typing on the same physical keyboard can
        // interleave their own state events and erase our down-edges (the
        // game sees a 0→1→0 within one frame and wasPressedThisFrame fires
        // for neither). When active we re-assert our full keyboard state on
        // EVERY frame, so any foreign event is overwritten by the next one
        // of ours and the game sees our intended held set continuously.
        // Foreign keys the human holds are re-released the same way; during
        // an episode that is the documented contract (the loop owns input).
        private static int _activeEpisodeFrames;
        private static double _episodeDeadline;
        // Desired state can be empty before the device has received its up-edge.
        private static bool _lastEmittedDown;
        private static bool _releaseQueued;
        private static PieInputSession _session;
        private static string _owner;
        private static string _lastReleasedOwner;
        private static string _cleanupError;
        private static bool _acquiring, _releaseRequested, _releasing;
        private static ushort _mouseButtons;
        private static Vector2 _mouseDelta;
        private static bool _mouseQueued;
        // Only legacy input writes into the current (non-owned) devices. Remember
        // where a down-edge was sent so shutdown can queue the matching up, even
        // when no more Dynamic updates arrive before the driver is disabled.
        private static Keyboard _legacyDownKeyboard;
        private static Mouse _legacyDownMouse;
        private static bool _legacyDeprecationLogged;
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static void WarnLegacyUnownedOnce(string method)
        {
            if (_session != null || _legacyDeprecationLogged) return;
            _legacyDeprecationLogged = true;
            Debug.LogWarning($"[Pie.GameUse] PieInputHands.{method} called without an owned input lease (deprecated compatibility path). Prefer BeginOwnedInput/EndOwnedInput via ctx.gameUse.playWithHarness and explicit key bindings.");
        }

        internal static bool HasOwnedInput => _session != null && !_acquiring && !_releasing && _cleanupError == null;
        private static string Disabled() => Json(false, "GameUse disabled");
        internal static string StopInput()
        {
            if (_session != null) return EndOwnedInput(_owner);
            if (_driver)
            {
                if (_legacyDownKeyboard != null && _legacyDownKeyboard.added && _legacyDownKeyboard.enabled)
                    InputSystem.QueueStateEvent(_legacyDownKeyboard, new KeyboardState());
                if (_legacyDownMouse != null && _legacyDownMouse.added && _legacyDownMouse.enabled)
                    InputSystem.QueueStateEvent(_legacyDownMouse, new MouseState { position = _legacyDownMouse.position.ReadValue() });
                ClearInputState();
                RetireDriver();
            }
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string BeginOwnedInput(string owner, double seconds)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (string.IsNullOrEmpty(owner) || double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return Json(false, "invalid owner or lease");
            if (_session != null || _cleanupError != null) return Json(false, "input occupied or restoration failed");
            if (_activeEpisodeFrames > 0 || Time.realtimeSinceStartupAsDouble < _episodeDeadline
                || Pending.Count > 0 || Held.Count > 0 || _axisQueued || _axis.sqrMagnitude > 0
                || _mouseQueued || _mouseButtons != 0 || _lastEmittedDown || _releaseQueued)
                return Json(false, "legacy input still active");
            EnsureDriver();
            _owner = owner;
            _releaseRequested = false;
            _acquiring = true;
            try
            {
                _session = new PieInputSession();
                _session.Revoked = () => EndOwnedInput(owner);
                _session.Acquire();
            }
            catch (Exception error)
            {
                _acquiring = false;
                if (_session != null) EndOwnedInput(owner);
                else { _owner = null; RetireDriver(); }
                return Json(false, error.Message);
            }
            finally { _acquiring = false; }
            if (_releaseRequested)
            {
                EndOwnedInput(owner);
                return Json(false, "input revoked during acquisition");
            }
            _activeEpisodeFrames = 0;
            _episodeDeadline = Time.realtimeSinceStartupAsDouble + seconds;
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string EndOwnedInput(string owner)
        {
            if (_session == null && _cleanupError == null && !string.IsNullOrEmpty(owner) && owner == _lastReleasedOwner)
                return Json(true, null); // Only the last completed owner's receipt; never touches a newer session.
            if (_session == null || owner != _owner) return Json(false, "owner mismatch");
            // Device callbacks can synchronously request cancellation inside AddDevice.
            // Finish constructing the rollback inventory before disposing it.
            if (_acquiring) { _releaseRequested = true; return Json(true, null); }
            if (_releasing) return Json(true, null); // Nested device callbacks share this in-progress release.
            ClearInputState();
            PieGameWatch.Stop();
            _releasing = true;
            try { _session.Dispose(); }
            catch (Exception error) { _cleanupError = error.ToString(); return Json(false, _cleanupError); }
            finally { _releasing = false; }
            // Discard anything queued by synchronous device listeners during Dispose.
            ClearInputState();
            _lastReleasedOwner = owner;
            _releaseRequested = false;
            _session = null; _owner = null; _cleanupError = null;
            RetireDriver();
            return Json(true, null);
        }

        private static void ClearInputState()
        {
            Pending.Clear(); Held.Clear();
            _axis = _queuedAxis = _mouseDelta = Vector2.zero;
            _axisQueued = _mouseQueued = _lastEmittedDown = _releaseQueued = false;
            _mouseButtons = 0;
            _activeEpisodeFrames = 0; _episodeDeadline = 0;
            _legacyDownKeyboard = null; _legacyDownMouse = null;
        }

        [Serializable]
        private sealed class InputStatus
        {
            public bool active, restored;
            public string owner, cleanupError;
            public double leaseSeconds;
            public int keyboardId, mouseId, pending, buttons;
            public Vector2 axis, delta;
            public string[] held;
        }
        [UnityEngine.Scripting.Preserve]
        public static string Status() => JsonUtility.ToJson(new InputStatus {
            active = _session != null && _cleanupError == null, restored = _session == null && _cleanupError == null,
            owner = _owner, cleanupError = _cleanupError,
            leaseSeconds = Math.Max(0, _episodeDeadline - Time.realtimeSinceStartupAsDouble),
            keyboardId = _session?.Keyboard?.deviceId ?? 0, mouseId = _session?.Mouse?.deviceId ?? 0,
            pending = Pending.Count + (_axisQueued ? 1 : 0) + (_mouseQueued ? 1 : 0),
            buttons = _mouseButtons, axis = _axis, delta = _mouseDelta,
            held = new List<Key>(Held).ConvertAll(key => key.ToString()).ToArray()
        });

        [UnityEngine.Scripting.Preserve]
        public static string MouseLook(float dx, float dy)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!Finite(dx) || !Finite(dy) || !Finite(_mouseDelta.x + dx) || !Finite(_mouseDelta.y + dy)) return Json(false, "non-finite delta");
            if (!_driver && dx == 0 && dy == 0) return Json(true, null);
            EnsureDriver(); _mouseDelta += new Vector2(dx, dy); _mouseQueued = true;
            return Json(true, null);
        }
        [UnityEngine.Scripting.Preserve]
        public static string MouseButton(int button, bool down)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (button < 0 || button > 4) return Json(false, "invalid mouse button");
            if (!down && !_driver) return Json(true, null);
            EnsureDriver();
            if (down) _mouseButtons |= (ushort)(1 << button); else _mouseButtons &= (ushort)~(1 << button);
            _mouseQueued = true;
            return Json(true, null);
        }

        /// <summary>Deprecated unowned episode guard. Prefer BeginOwnedInput/EndOwnedInput via ctx.gameUse.playWithHarness.</summary>
        [Obsolete("Use BeginOwnedInput/EndOwnedInput via ctx.gameUse.playWithHarness instead of unowned SetEpisodeActive.", false)]
        [UnityEngine.Scripting.Preserve]
        public static string SetEpisodeActive(int frames)
        {
            if (_session != null || _cleanupError != null) return Json(false, "owned input active");
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            WarnLegacyUnownedOnce(nameof(SetEpisodeActive));
            if (frames > 0) EnsureDriver();
            var n = frames <= 0 ? 0 : frames > 100000 ? 100000 : frames;
            _activeEpisodeFrames = n;
            _episodeDeadline = 0;
            return $"{{\"ok\":true,\"episodeFrames\":{n}}}";
        }

        /// <summary>Deprecated unowned episode lease. Prefer BeginOwnedInput/EndOwnedInput via ctx.gameUse.playWithHarness.</summary>
        [Obsolete("Use BeginOwnedInput/EndOwnedInput via ctx.gameUse.playWithHarness instead of unowned SetEpisodeSeconds.", false)]
        [UnityEngine.Scripting.Preserve]
        public static string SetEpisodeSeconds(float seconds)
        {
            if (_session != null || _cleanupError != null) return Json(false, "owned input active");
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            WarnLegacyUnownedOnce(nameof(SetEpisodeSeconds));
            if (seconds > 0 && Finite(seconds)) EnsureDriver();
            _activeEpisodeFrames = 0;
            _episodeDeadline = seconds > 0 && !float.IsInfinity(seconds)
                ? Time.realtimeSinceStartupAsDouble + seconds : 0;
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string Press(string keyName)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            var key = ParseKey(keyName);
            if (key == null) return Json(false, $"unknown key {keyName}");
            EnsureDriver();
            Enqueue(key.Value, true);
            Enqueue(key.Value, false, framesDelay: 2); // down now, up two frames later
            // Trailing frame boundary ensures back-to-back Press(sameKey) calls
            // observe a distinct released frame before the next rising edge.
            Pending.Enqueue((null, false));
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string Hold(
string keyName)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            var key = ParseKey(keyName);
            if (key == null) return Json(false, $"unknown key {keyName}");
            EnsureDriver();
            Enqueue(key.Value, true);
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string Release(
string keyName)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            var key = ParseKey(keyName);
            if (key == null) return Json(false, $"unknown key {keyName}");
            if (!_driver) return Json(true, null);
            Enqueue(key.Value, false);
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string ReleaseAll(
)
        {
            if (!_driver) return Json(true, null);
            Pending.Clear();
            Held.Clear();
            _mouseButtons = 0;
            _mouseDelta = Vector2.zero;
            _mouseQueued = true;
            _axis = Vector2.zero;
            _queuedAxis = Vector2.zero;
            _axisQueued = false;
            _releaseQueued = true;
            return Json(true, null);
        }

        /// <summary>Deprecated WASD-mapped 2D axis shortcut. Prefer explicit Hold/Release with game-specific key bindings inside an owned lease.</summary>
        [Obsolete("SetAxis assumes hardcoded WASD bindings; prefer explicit Hold/Release with game-specific bindings inside BeginOwnedInput.", false)]
        [UnityEngine.Scripting.Preserve]
        public static string SetAxis(float x, float y)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return Disabled();
            if (!Finite(x) || !Finite(y)) return Json(false, "non-finite axis");
            if (!_driver && x == 0 && y == 0) return Json(true, null);
            WarnLegacyUnownedOnce(nameof(SetAxis));
            EnsureDriver();
            _queuedAxis = new Vector2(Mathf.Clamp(x, -1f, 1f), Mathf.Clamp(y, -1f, 1f));
            _axisQueued = true;
            return Json(true, null);
        }

        [UnityEngine.Scripting.Preserve]
        public static string HeldKeys()
        {
            var names = new List<string>();
            foreach (var key in Held) names.Add($"\"{Escape(key.ToString())}\"");
            return $"[{string.Join(",", names)}]";
        }

        private static void Enqueue(Key key, bool down, int framesDelay = 0)
        {
            // framesDelay defers this event by that many Updates (markers
            // first, the event after) so a press spans real frames and games
            // see wasPressedThisFrame exactly once.
            for (var i = 0; i < framesDelay; i++) Pending.Enqueue((null, false));
            Pending.Enqueue((key, down));
        }

        private static Key? ParseKey(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var trimmed = name.Trim();
            // Reject numeric strings so Enum.TryParse cannot admit arbitrary
            // out-of-range integer values as Key enums.
            if (char.IsDigit(trimmed[0]) || trimmed[0] == '-' || trimmed[0] == '+') return null;
            // Accept both Input System names (W, A, Space, UpArrow) and a few
            // friendlier aliases from the field study's vocabulary.
            switch (trimmed.ToLowerInvariant())
            {
                case "space": return Key.Space;
                case "up": case "uparrow": return Key.UpArrow;
                case "down": case "downarrow": return Key.DownArrow;
                case "left": case "leftarrow": return Key.LeftArrow;
                case "right": case "rightarrow": return Key.RightArrow;
            }
            if (!Enum.TryParse<Key>(trimmed, true, out var key)) return null;
            return Enum.IsDefined(typeof(Key), key) && key != Key.None ? key : (Key?)null;
        }

        private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        private static string Json(bool ok, string error) => $"{{\"ok\":{ok.ToString().ToLowerInvariant()}{(error == null ? "" : $",\"error\":\"{Escape(error)}\"")}}}";

        /// <summary>Applies queued state before Dynamic input processing; created on first use.</summary>
        [DefaultExecutionOrder(-1000)]
        private sealed class PieInputHandsDriver : MonoBehaviour
        {
            internal bool retired;
            private void OnEnable()
            {
                InputSystem.onBeforeUpdate += BeforeInput;
                UnityEngine.SceneManagement.SceneManager.sceneUnloaded += SceneUnloaded;
#if UNITY_EDITOR
                UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Cleanup;
                UnityEditor.EditorApplication.playModeStateChanged += PlayModeChanged;
                // Runtime Update stops while Editor Play is paused. A native
                // editor tick still expires the real-time lease and restores input.
                UnityEditor.EditorApplication.update += Update;
#endif
            }
            private void Cleanup() { if (ReferenceEquals(_driver, this)) StopInput(); }
            private void SceneUnloaded(UnityEngine.SceneManagement.Scene scene) => Cleanup();
#if UNITY_EDITOR
            private void PlayModeChanged(UnityEditor.PlayModeStateChange state) { if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode) Cleanup(); }
#endif
            private void OnDisable()
            {
                InputSystem.onBeforeUpdate -= BeforeInput;
                UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= SceneUnloaded;
#if UNITY_EDITOR
                UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Cleanup;
                UnityEditor.EditorApplication.playModeStateChanged -= PlayModeChanged;
                UnityEditor.EditorApplication.update -= Update;
#endif
                Cleanup();
            }
            private void OnDestroy() => Cleanup();
            private void OnApplicationQuit() => Cleanup();
            private void Update()
            {
                if (!ReferenceEquals(_driver, this)) return;
                if (_session != null) { if (Time.realtimeSinceStartupAsDouble >= _episodeDeadline) Cleanup(); return; }
                // Legacy Press/Hold/SetAxis have no lease. Drop the driver only
                // after the final queued device up/neutral event was emitted.
                if (_cleanupError == null && Pending.Count == 0 && Held.Count == 0 && !_axisQueued && Mathf.Abs(_axis.x) < 0.01f && Mathf.Abs(_axis.y) < 0.01f
                    && !_mouseQueued && _mouseButtons == 0 && !_lastEmittedDown && !_releaseQueued
                    && _activeEpisodeFrames == 0 && Time.realtimeSinceStartupAsDouble >= _episodeDeadline)
                { _axis = _queuedAxis = Vector2.zero; RetireDriver(); }
            }
            private void BeforeInput()
            {
                if (InputState.currentUpdateType != InputUpdateType.Dynamic || _acquiring || _releasing || retired) return;
                if (_session != null && Time.realtimeSinceStartupAsDouble >= _episodeDeadline) { Cleanup(); return; }
                if (_cleanupError != null) return;
                // Mouse's standard delta control resets in InputSystem's update phase;
                // queued events run afterwards, using normal action processing.
                var mouse = _session?.Mouse ?? Mouse.current;
                if (mouse != null && (_mouseQueued || _mouseButtons != 0 || _session != null))
                {
                    InputSystem.QueueStateEvent(mouse, new MouseState { position = mouse.position.ReadValue(), delta = _mouseDelta, buttons = _mouseButtons });
                    if (_session == null) _legacyDownMouse = _mouseButtons == 0 ? null : mouse;
                    _mouseDelta = Vector2.zero; _mouseQueued = false;
                }
                else if (mouse == null && _session == null && _mouseButtons == 0) { _mouseQueued = false; _mouseDelta = Vector2.zero; }
                // Drain pending changes into the held set; frame markers (null)
                // just advance the queue by one Update.
                while (Pending.Count > 0)
                {
                    var (key, down) = Pending.Dequeue();
                    if (key == null) break;
                    if (down) Held.Add(key.Value);
                    else Held.Remove(key.Value);
                }
                if (_axisQueued)
                {
                    _axis = _queuedAxis;
                    _axisQueued = false;
                }
                // One whole-keyboard state event per Update: wasPressedThisFrame
                // in games sees the delta against the previous event.
                var keyboard = _session?.Keyboard ?? Keyboard.current;
                if (keyboard == null)
                {
                    if (_activeEpisodeFrames > 0) _activeEpisodeFrames--;
                    // No device needs the pending legacy up-edge (e.g. unplug).
                    _releaseQueued = _lastEmittedDown = false;
                    return;
                }
                var idle = Held.Count == 0 && Mathf.Abs(_axis.x) < 0.01f && Mathf.Abs(_axis.y) < 0.01f;
                var episodeActive = _activeEpisodeFrames > 0 || Time.realtimeSinceStartupAsDouble < _episodeDeadline;
                if (idle && !episodeActive && !_lastEmittedDown && !_releaseQueued)
                {
                    // Nothing synthesized: stay silent so a human typing
                    // between episodes is never fought over.
                    return;
                }
                if (_activeEpisodeFrames > 0) _activeEpisodeFrames--;
                var pressed = new List<Key>(Held);
                if (_axis.y > 0.5f) pressed.Add(Key.W);
                if (_axis.y < -0.5f) pressed.Add(Key.S);
                if (_axis.x < -0.5f) pressed.Add(Key.A);
                if (_axis.x > 0.5f) pressed.Add(Key.D);
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(pressed.ToArray()));
                _lastEmittedDown = pressed.Count > 0;
                if (_session == null) _legacyDownKeyboard = _lastEmittedDown ? keyboard : null;
                _releaseQueued = false;
            }
        }

        private static void RetireDriver()
        {
            var driver = _driver;
            _driver = null;
            _legacyDownKeyboard = null; _legacyDownMouse = null;
            if (!driver) return;
            // Defer destruction as required by Play mode, but fence OnDestroy
            // and remove subscriptions now. Same-frame reacquisition is legal.
            driver.retired = true;
            driver.enabled = false;
            UnityEngine.Object.Destroy(driver.gameObject);
        }

        private static void EnsureDriver()
        {
            // A real domain reload clears the static reference but can retain the
            // DontDestroyOnLoad component. Rebind it instead of adding a second
            // input-update subscriber. Ignore prefab/assets without a live scene.
            if (_driver == null)
                foreach (var existing in Resources.FindObjectsOfTypeAll<PieInputHandsDriver>())
                    if (existing != null && !existing.retired && existing.gameObject.scene.IsValid()) { _driver = existing; break; }
            // Unity's destroyed-object null check: a driver destroyed by a
            // script-task cleanup or a scene teardown must be rebuilt, so
            // compare against null the Unity way (a dead UnityEngine.Object
            // still compares equal to null through the overloaded ==).
            if (_driver != null)
            {
                _driver.gameObject.SetActive(true);
                _driver.enabled = true;
                return;
            }
            var go = new GameObject("PieInputHands");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _driver = go.AddComponent<PieInputHandsDriver>();
        }
    }
}
#endif
