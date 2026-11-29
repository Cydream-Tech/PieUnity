using UnityEngine;

namespace Pie.GameUse
{
    /// <summary>Runtime knobs the game-use driver needs from script land.
    /// Kept as explicit statics: the runtime bridge exposes calls, not
    /// property writes, and engine accessors are not callable.</summary>
    public static class PieRuntimeOptions
    {
        // Main-thread, process-local admission policy. Allowing the capability is
        // not activation: changing false -> true must not touch either driver.
        public static bool GameUseAllowed { get; private set; } = true;

        [UnityEngine.Scripting.Preserve]
        public static string SetGameUseAllowed(bool allowed)
        {
            GameUseAllowed = allowed;
            if (!allowed)
            {
                PieVisualCapture.CancelCapture();
                PieGameWatch.Stop();
#if ENABLE_INPUT_SYSTEM
                return PieInputHands.StopInput();
#endif
            }
            return "{\"ok\":true}";
        }

        [UnityEngine.Scripting.Preserve]
        public static string SetRunInBackground(bool enabled)
        {
            if (!GameUseAllowed) return "{\"ok\":false,\"error\":\"GameUse disabled\"}";
            Application.runInBackground = enabled;
            return "{\"ok\":true,\"runInBackground\":" + (Application.runInBackground ? "true" : "false") + "}";
        }
    }
}
