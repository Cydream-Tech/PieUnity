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
        private readonly bool originalBackground = Application.runInBackground;
        private readonly List<InputDevice> disabled = new List<InputDevice>();
        private readonly List<(uint user, InputDevice device)> pairings = new List<(uint, InputDevice)>();
        private InputSettings settings;
        private bool acquired, retired;
        internal Keyboard Keyboard { get; private set; }
        internal Mouse Mouse { get; private set; }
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
        private void Isolate(InputDevice device)
        {
            if (retired || device == Keyboard || device == Mouse || !(device is Keyboard || device is Mouse)) return;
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
            && Mouse != null && Mouse.added && Mouse.enabled;
        private void ReassertCurrent()
        {
            if (retired || !acquired || !OwnedDevicesReady) return;
            Keyboard.MakeCurrent();
            if (retired || !OwnedDevicesReady) return;
            Mouse.MakeCurrent();
        }
        private void OnDeviceChange(InputDevice device, InputDeviceChange change)
        {
            if (retired) return; // A callback snapshot can outlive unsubscription.
            if ((device == Keyboard || device == Mouse) && (change == InputDeviceChange.Removed || change == InputDeviceChange.Disabled))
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
            foreach (var pairing in pairings) Restore(() => {
                if (!pairing.device.added) return;
                foreach (var user in InputUser.all) if (user.id == pairing.user) { InputUser.PerformPairingWithDevice(pairing.device, user); break; }
            });
            foreach (var device in disabled) Restore(() => { if (device.added) InputSystem.EnableDevice(device); });
            Restore(() => { if (originalKeyboard != null && originalKeyboard.added) originalKeyboard.MakeCurrent(); });
            Restore(() => { if (originalMouse != null && originalMouse.added) originalMouse.MakeCurrent(); });
            Restore(() => { if (ReferenceEquals(InputSystem.settings, settings)) InputSystem.settings = originalSettings; });
            Restore(() => { Application.runInBackground = originalBackground; });
            Restore(() => { if (settings != null && !ReferenceEquals(InputSystem.settings, settings)) UnityEngine.Object.Destroy(settings); });
            if (errors.Count > 0) throw new AggregateException("Input restoration failed", errors);
        }
    }
}
#endif
