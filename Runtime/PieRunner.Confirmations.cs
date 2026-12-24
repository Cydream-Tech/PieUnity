// Runtime/PieRunner.Confirmations.cs
// Partial of PieRunner: runtime interaction host calls (confirm/notify) and
// confirmation lifecycle/timeout cleanup.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Pie
{
    public partial class PieRunner
    {
        public enum RuntimeConfirmationPolicy { Yolo, Confirm, Deny }
        [SerializeField] private RuntimeConfirmationPolicy _confirmationPolicy = RuntimeConfirmationPolicy.Yolo;
        [SerializeField, Min(1000)] private int _confirmationTimeoutMs = 60000;
        public event Action<PieInteractionRequest> OnConfirmationRequested;
        private readonly object _confirmationLock = new object();
        private readonly Dictionary<string, PendingConfirmation> _confirmations = new Dictionary<string, PendingConfirmation>();
        private const double ResolvedConfirmationRetentionSeconds = 60.0;

        private sealed class PendingConfirmation
        {
            public PieInteractionResponse response;
            public System.Threading.Timer timer;
            public DateTime resolvedAtUtc;
        }

        public string GetRuntimePolicyJson()
        {
            if (_confirmationPolicy == RuntimeConfirmationPolicy.Yolo)
                return "{\"mode\":\"normal\",\"confirmationPolicy\":\"allow\",\"yoloMode\":true}";
            return _confirmationPolicy == RuntimeConfirmationPolicy.Deny
                ? "{\"mode\":\"normal\",\"confirmationPolicy\":\"deny\",\"yoloMode\":false}"
                : "{\"mode\":\"normal\",\"confirmationPolicy\":\"confirm\",\"yoloMode\":false}";
        }

        public bool RespondToConfirmation(string id, bool confirmed)
        {
            lock (_confirmationLock)
            {
                if (id == null || !_confirmations.TryGetValue(id, out var pending) || pending.response != null)
                    return false;
                pending.response = new PieInteractionResponse { type = "confirm", id = id, confirmed = confirmed };
                pending.resolvedAtUtc = DateTime.UtcNow;
                pending.timer?.Dispose();
                pending.timer = null;
                return true;
            }
        }

        private void CancelConfirmations(bool clearEntries = false)
        {
            lock (_confirmationLock)
            {
                var nowUtc = DateTime.UtcNow;
                foreach (var entry in _confirmations)
                {
                    entry.Value.timer?.Dispose();
                    entry.Value.timer = null;
                    // Abort also revokes an approval that JS has not consumed yet.
                    entry.Value.response = new PieInteractionResponse { type = "confirm", id = entry.Key, confirmed = false, skipped = true };
                    entry.Value.resolvedAtUtc = nowUtc;
                }
                if (clearEntries)
                    _confirmations.Clear();
            }
        }

        private void PruneResolvedConfirmationsLocked(DateTime nowUtc)
        {
            if (_confirmations.Count == 0)
                return;
            List<string> staleIds = null;
            foreach (var entry in _confirmations)
            {
                var pending = entry.Value;
                if (pending.response != null
                    && (nowUtc - pending.resolvedAtUtc).TotalSeconds >= ResolvedConfirmationRetentionSeconds)
                {
                    pending.timer?.Dispose();
                    pending.timer = null;
                    (staleIds ??= new List<string>()).Add(entry.Key);
                }
            }
            if (staleIds == null)
                return;
            for (var i = 0; i < staleIds.Count; i++)
                _confirmations.Remove(staleIds[i]);
        }

        private string HandleInteractionHostCall(string argsJson)
        {
            var request = JsonUtility.FromJson<PieInteractionRequest>(argsJson ?? "{}") ?? new PieInteractionRequest();
            if (request.type == "confirm_state")
            {
                lock (_confirmationLock)
                {
                    if (request.id == null || !_confirmations.TryGetValue(request.id, out var pending))
                        return PieInteractionResponse.Unavailable("confirm", request.id, "Confirmation is no longer available.");
                    if (pending.response == null) return "{\"pending\":true}";
                    _confirmations.Remove(request.id);
                    pending.timer?.Dispose();
                    pending.timer = null;
                    return PieInteractionResponse.ToJson(pending.response);
                }
            }
            if (request.type == "confirm")
            {
                if (!isActiveAndEnabled || _confirmationPolicy == RuntimeConfirmationPolicy.Deny || OnConfirmationRequested == null)
                    return PieInteractionResponse.ToJson(new PieInteractionResponse { type = "confirm", id = request.id, confirmed = false, skipped = true });
                if (string.IsNullOrWhiteSpace(request.id))
                    return PieInteractionResponse.Unavailable("confirm", request.id, "Confirmation id is required.");
                lock (_confirmationLock)
                {
                    PruneResolvedConfirmationsLocked(DateTime.UtcNow);
                    if (_confirmations.ContainsKey(request.id) || _confirmations.Count >= 64)
                        return PieInteractionResponse.Unavailable("confirm", request.id, "Confirmation capacity or duplicate id.");
                    var pending = new PendingConfirmation();
                    _confirmations.Add(request.id, pending);
                    var timeout = Math.Min(Math.Max(1000, _confirmationTimeoutMs), 300000);
                    if (request.timeoutMs > 0) timeout = Math.Min(timeout, request.timeoutMs);
                    pending.timer = new System.Threading.Timer(_ =>
                    {
                        // No Unity/PuerTS calls: expiry works even while the runner has no ticks.
                        lock (_confirmationLock)
                        {
                            if (pending.response == null)
                            {
                                pending.response = new PieInteractionResponse { type = "confirm", id = request.id, confirmed = false, timedOut = true };
                                pending.resolvedAtUtc = DateTime.UtcNow;
                            }
                            pending.timer?.Dispose();
                            pending.timer = null;
                        }
                    }, null, timeout, System.Threading.Timeout.Infinite);
                }
                try { OnConfirmationRequested(request); }
                catch { RespondToConfirmation(request.id, false); }
                return "{\"pending\":true}";
            }
            if (string.Equals(request.type, "notify", StringComparison.Ordinal))
            {
                var message = string.IsNullOrWhiteSpace(request.message) ? "(empty notification)" : request.message;
                switch ((request.level ?? "info").ToLowerInvariant())
                {
                    case "error":
                        Debug.LogError($"[Pie Interaction] {message}");
                        break;
                    case "warning":
                        Debug.LogWarning($"[Pie Interaction] {message}");
                        break;
                    default:
                        Debug.Log($"[Pie Interaction] {message}");
                        break;
                }

                return PieInteractionResponse.ToJson(new PieInteractionResponse
                {
                    type = "notify",
                    acknowledged = true,
                });
            }

            return PieInteractionResponse.Unavailable(
                request.type,
                request.id,
                $"Runtime host does not support interaction request: {request.type}");
        }
    }
}
