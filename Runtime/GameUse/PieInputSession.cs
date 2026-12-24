#if ENABLE_INPUT_SYSTEM
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Users;

namespace Pie.GameUse
{
    // Scoped Unity input isolation. Never changes OS focus or cursor state.
    internal sealed class PieInputSession : IDisposable
    {
        private readonly InputSettings originalSettings = InputSystem.settings;
        private readonly Keyboard originalKeyboard = UnityEngine.InputSystem.Keyboard.current;
        private readonly Mouse originalMouse = UnityEngine.InputSystem.Mouse.current;
        private Gamepad originalGamepad;
        private Touchscreen originalTouchscreen;
        private readonly bool originalBackground = Application.runInBackground;
        private readonly List<InputDevice> disabled = new List<InputDevice>();
        private readonly List<(uint user, InputDevice device)> pairings = new List<(uint, InputDevice)>();
        private InputSettings settings;
        private bool acquired, retired, ensuringGamepad, ensuringTouchscreen;
        internal Keyboard Keyboard { get; private set; }
        internal Mouse Mouse { get; private set; }
        internal Gamepad Gamepad { get; private set; }
        internal Touchscreen Touchscreen { get; private set; }
        internal Action Revoked;
        internal void Acquire()
        {
            settings = UnityEngine.Object.Instantiate(originalSettings);
            settings.hideFlags = HideFlags.HideAndDontSave;
            settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
#if UNITY_EDITOR
            settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
#endif
            settings.updateMode = InputSettings.UpdateMode.ProcessEventsInDynamicUpdate;
            // InputSystem destroys its auto-default on replacement if these exact
            // flags remain set. Preserve the original object identity and flags.
            var flags = originalSettings.hideFlags;
            if (flags == HideFlags.HideAndDontSave) originalSettings.hideFlags = flags & ~HideFlags.NotEditable;
            try { InputSystem.settings = settings; }
            finally { originalSettings.hideFlags = flags; }
            Application.runInBackground = true;
            Keyboard = InputSystem.AddDevice<Keyboard>("Pie Game Use Keyboard");
            Mouse = InputSystem.AddDevice<Mouse>("Pie Game Use Mouse");
            var users = new List<InputUser>();
            foreach (var user in InputUser.all) users.Add(user);
            foreach (var user in users)
            {
                var devices = new List<InputDevice>();
                foreach (var device in user.pairedDevices) devices.Add(device);
                foreach (var device in devices)
                {
                    var replacement = device == originalKeyboard ? (InputDevice)Keyboard : device == originalMouse ? Mouse : null;
                    if (replacement == null) continue;
                    pairings.Add((user.id, device));
                    user.UnpairDevice(device);
                    InputUser.PerformPairingWithDevice(replacement, user);
                }
            }
            InputSystem.onDeviceChange += OnDeviceChange;
            var snapshot = new List<InputDevice>();
            foreach (var device in InputSystem.devices) snapshot.Add(device);
            foreach (var device in snapshot) Isolate(device);
            // AddDevice and pairing notify synchronously, before our device listener
            // is installed. A still-added but disabled device cannot own input.
            if (retired || !OwnedDevicesReady) throw new InvalidOperationException("Owned input device removed or disabled during acquisition");
            acquired = true;
            ReassertCurrent();
        }
        internal Gamepad EnsureGamepad()
        {
            if (retired || !acquired) return null;
            if (Gamepad != null && Gamepad.added && Gamepad.enabled) return Gamepad;
            if (ensuringGamepad) throw new InvalidOperationException("Re-entrant EnsureGamepad call");
            ensuringGamepad = true;
            Gamepad added = null;
            int prevPairings = pairings.Count;
            int prevDisabled = disabled.Count;
            try
            {
                originalGamepad = UnityEngine.InputSystem.Gamepad.current;
                added = InputSystem.AddDevice<Gamepad>("Pie Game Use Gamepad");
                if (retired)
                    throw new InvalidOperationException("Session retired during gamepad acquisition");
                Gamepad = added;
                PairDeviceWithUsers(originalGamepad, Gamepad);
                if (retired)
                    throw new InvalidOperationException("Session retired during gamepad pairing");
                var snapshot = new List<InputDevice>();
                foreach (var device in InputSystem.devices) snapshot.Add(device);
                foreach (var device in snapshot) Isolate(device);
                if (retired || Gamepad == null || !Gamepad.added || !Gamepad.enabled)
                    throw new InvalidOperationException("Owned gamepad device removed or disabled during acquisition");
                ReassertCurrent();
                return Gamepad;
            }
            catch
            {
                if (added != null)
                {
                    if (ReferenceEquals(Gamepad, added)) Gamepad = null;
                    if (added.added) { try { InputSystem.RemoveDevice(added); } catch { /* best-effort rollback */ } }
                }
                if (!retired)
                {
                    RollbackSideEffects(prevPairings, prevDisabled, originalGamepad);
                }
                throw;
            }
            finally
            {
                ensuringGamepad = false;
            }
        }
        internal Touchscreen EnsureTouchscreen()
        {
            if (retired || !acquired) return null;
            if (Touchscreen != null && Touchscreen.added && Touchscreen.enabled) return Touchscreen;
            if (ensuringTouchscreen) throw new InvalidOperationException("Re-entrant EnsureTouchscreen call");
            ensuringTouchscreen = true;
            Touchscreen added = null;
            int prevPairings = pairings.Count;
            int prevDisabled = disabled.Count;
            try
            {
                originalTouchscreen = UnityEngine.InputSystem.Touchscreen.current;
                added = InputSystem.AddDevice<Touchscreen>("Pie Game Use Touchscreen");
                if (retired)
                    throw new InvalidOperationException("Session retired during touchscreen acquisition");
                Touchscreen = added;
                PairDeviceWithUsers(originalTouchscreen, Touchscreen);
                if (retired)
                    throw new InvalidOperationException("Session retired during touchscreen pairing");
                var snapshot = new List<InputDevice>();
                foreach (var device in InputSystem.devices) snapshot.Add(device);
                foreach (var device in snapshot) Isolate(device);
                if (retired || Touchscreen == null || !Touchscreen.added || !Touchscreen.enabled)
                    throw new InvalidOperationException("Owned touchscreen device removed or disabled during acquisition");
                ReassertCurrent();
                return Touchscreen;
            }
            catch
            {
                if (added != null)
                {
                    if (ReferenceEquals(Touchscreen, added)) Touchscreen = null;
                    if (added.added) { try { InputSystem.RemoveDevice(added); } catch { /* best-effort rollback */ } }
                }
                if (!retired)
                {
                    RollbackSideEffects(prevPairings, prevDisabled, originalTouchscreen);
                }
                throw;
            }
            finally
            {
                ensuringTouchscreen = false;
            }
        }
        private void RollbackSideEffects(int prevPairings, int prevDisabled, InputDevice originalDevice)
        {
            for (int i = pairings.Count - 1; i >= prevPairings; i--)
            {
                var pairing = pairings[i];
                pairings.RemoveAt(i);
                try
                {
                    if (!pairing.device.added) continue;
                    foreach (var user in InputUser.all)
                    {
                        if (user.id == pairing.user)
                        {
                            InputUser.PerformPairingWithDevice(pairing.device, user);
                            break;
                        }
                    }
                }
                catch { /* best-effort rollback */ }
            }
            for (int i = disabled.Count - 1; i >= prevDisabled; i--)
            {
                var device = disabled[i];
                disabled.RemoveAt(i);
                try { if (device.added) InputSystem.EnableDevice(device); }
                catch { /* best-effort rollback */ }
            }
            if (originalDevice != null && originalDevice.added && originalDevice.enabled)
            {
                try { originalDevice.MakeCurrent(); } catch { /* best-effort rollback */ }
            }
        }
        private void PairDeviceWithUsers(InputDevice originalDevice, InputDevice replacement)
        {
            if (retired || originalDevice == null || replacement == null) return;
            var users = new List<InputUser>();
            foreach (var user in InputUser.all) users.Add(user);
            foreach (var user in users)
            {
                if (retired) return;
                var devices = new List<InputDevice>();
                foreach (var device in user.pairedDevices) devices.Add(device);
                foreach (var device in devices)
                {
                    if (retired) return;
                    if (device != originalDevice) continue;
                    pairings.Add((user.id, device));
                    user.UnpairDevice(device);
                    if (retired) return;
                    InputUser.PerformPairingWithDevice(replacement, user);
                }
            }
        }
        private void Isolate(InputDevice device)
        {
            bool matchKeyboardOrMouse = device is Keyboard || device is Mouse;
            bool matchGamepad = Gamepad != null && device is Gamepad;
            bool matchTouchscreen = Touchscreen != null && device is Touchscreen;
            if (retired || device == Keyboard || device == Mouse || device == Gamepad || device == Touchscreen
                || !(matchKeyboardOrMouse || matchGamepad || matchTouchscreen)) return;
            if (device.enabled)
            {
                if (!disabled.Contains(device)) disabled.Add(device);
                InputSystem.DisableDevice(device);
            }
            // Software hot-add makes the foreign device current before Added.
            // Disable callbacks may synchronously dispose this session (and even
            // acquire another); never reclaim current after returning from release.
            ReassertCurrent();
        }
        private bool OwnedDevicesReady => Keyboard != null && Keyboard.added && Keyboard.enabled
            && Mouse != null && Mouse.added && Mouse.enabled
            && (Gamepad == null || (Gamepad.added && Gamepad.enabled))
            && (Touchscreen == null || (Touchscreen.added && Touchscreen.enabled));
        private void ReassertCurrent()
        {
            if (retired || !acquired || !OwnedDevicesReady) return;
            Keyboard.MakeCurrent();
            if (retired || !OwnedDevicesReady) return;
            Mouse.MakeCurrent();
            if (Gamepad != null && !retired && OwnedDevicesReady) Gamepad.MakeCurrent();
            if (Touchscreen != null && !retired && OwnedDevicesReady) Touchscreen.MakeCurrent();
        }
        private void OnDeviceChange(InputDevice device, InputDeviceChange change)
        {
            if (retired) return; // A callback snapshot can outlive unsubscription.
            if ((device == Keyboard || device == Mouse || (Gamepad != null && device == Gamepad) || (Touchscreen != null && device == Touchscreen))
                && (change == InputDeviceChange.Removed || change == InputDeviceChange.Disabled))
            { Revoked?.Invoke(); return; }
            if (change == InputDeviceChange.Added || change == InputDeviceChange.Enabled || change == InputDeviceChange.Reconnected) Isolate(device);
        }
        public void Dispose()
        {
            // Fence in-flight callbacks before any restoration callback can run.
            // Keep restoration retryable if an individual operation throws.
            retired = true;
            acquired = false;
            InputSystem.onDeviceChange -= OnDeviceChange;
            var errors = new List<Exception>();
            void Restore(Action action) { try { action(); } catch (Exception error) { errors.Add(error); } }
            Restore(() => { if (Keyboard != null && Keyboard.added) InputSystem.RemoveDevice(Keyboard); });
            Restore(() => { if (Mouse != null && Mouse.added) InputSystem.RemoveDevice(Mouse); });
            Restore(() => { if (Gamepad != null && Gamepad.added) InputSystem.RemoveDevice(Gamepad); });
            Restore(() => { if (Touchscreen != null && Touchscreen.added) InputSystem.RemoveDevice(Touchscreen); });
            foreach (var pairing in pairings) Restore(() => {
                if (!pairing.device.added) return;
                foreach (var user in InputUser.all) if (user.id == pairing.user) { InputUser.PerformPairingWithDevice(pairing.device, user); break; }
            });
            foreach (var device in disabled) Restore(() => { if (device.added) InputSystem.EnableDevice(device); });
            Restore(() => { if (originalKeyboard != null && originalKeyboard.added) originalKeyboard.MakeCurrent(); });
            Restore(() => { if (originalMouse != null && originalMouse.added) originalMouse.MakeCurrent(); });
            Restore(() => { if (originalGamepad != null && originalGamepad.added) originalGamepad.MakeCurrent(); });
            Restore(() => { if (originalTouchscreen != null && originalTouchscreen.added) originalTouchscreen.MakeCurrent(); });
            Restore(() => { if (ReferenceEquals(InputSystem.settings, settings)) InputSystem.settings = originalSettings; });
            Restore(() => { Application.runInBackground = originalBackground; });
            Restore(() => { if (settings != null && !ReferenceEquals(InputSystem.settings, settings)) UnityEngine.Object.Destroy(settings); });
            if (errors.Count > 0) throw new AggregateException("Input restoration failed", errors);
        }
    }
}
#endif
