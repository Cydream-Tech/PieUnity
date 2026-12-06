using System;
using System.Collections;
using System.Globalization;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace Pie.GameUse
{
    public readonly struct PieVisualCaptureParams
    {
        public readonly int Width;
        public readonly int Height;
        public readonly int JpegQuality;

        public PieVisualCaptureParams(int width, int height, int jpegQuality)
        {
            Width = width;
            Height = height;
            JpegQuality = jpegQuality;
        }
    }

    /// <summary>
    /// Phase 3 low-resolution async visual capture primitive for GameUse v2.
    ///
    /// Designed strictly for on-demand visual escalation (unknown entity / modal UI /
    /// stalled state), never per-frame capture:
    /// - Clamps dimensions to [64..640] x [64..360] and JPEG quality to [30..85].
    /// - Enforces single-slot concurrency and a minimum cooldown interval (default 1000ms).
    /// - Uses a low-res RenderTexture + AsyncGPUReadback on Unity so the main thread
    ///   never stalls on synchronous ReadPixels.
    /// </summary>
    public static class PieVisualCapture
    {
        public const int MinWidth = 64;
        public const int MaxWidth = 640;
        public const int DefaultWidth = 384;
        public const int MinHeight = 64;
        public const int MaxHeight = 360;
        public const int DefaultHeight = 216;
        public const int MinQuality = 30;
        public const int MaxQuality = 85;
        public const int DefaultQuality = 60;
        public const long DefaultMinIntervalMs = 1000;
        public const long MinTemporalGapMs = 100;

        private static int _busy;
        private static int _inflightGpu;
        private static long _lastCaptureMs = long.MinValue;
        private static int _generation;
        private static EndOfFrameCapturePump _pendingPump;
        private static int _pendingPumpGen;
        private static string _lastStatusJson = "{\"status\":\"idle\"}";
        private static Func<long> _clockMs = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static byte[] _prevRgba;
        private static int _prevWidth;
        private static int _prevHeight;
        private static long _prevTimestampMs = long.MinValue;
        private static int _temporalFollowUpAvailable;

        public static bool IsBusy => Volatile.Read(ref _busy) != 0;
        public static bool HasInflightGpuReadback => Volatile.Read(ref _inflightGpu) != 0;
        public static bool HasPendingEndOfFramePump => _pendingPump != null;

        /// <summary>Normalizes and clamps capture parameters to safe low-res bounds.</summary>
        public static PieVisualCaptureParams NormalizeParams(int width, int height, int jpegQuality)
        {
            int w = width <= 0 ? DefaultWidth : Math.Min(MaxWidth, Math.Max(MinWidth, width));
            int h = height <= 0 ? DefaultHeight : Math.Min(MaxHeight, Math.Max(MinHeight, height));
            int q = jpegQuality <= 0 ? DefaultQuality : Math.Min(MaxQuality, Math.Max(MinQuality, jpegQuality));
            return new PieVisualCaptureParams(w, h, q);
        }

        internal static void ResetForTests(Func<long> clockMs = null)
        {
            Interlocked.Increment(ref _generation);
            var pump = DetachPendingPump();
            if (pump != null) pump.AbortBeforeSubmit();
            Volatile.Write(ref _busy, 0);
            Volatile.Write(ref _inflightGpu, 0);
            Volatile.Write(ref _lastCaptureMs, long.MinValue);
            Volatile.Write(ref _lastStatusJson, "{\"status\":\"idle\"}");
            Volatile.Write(ref _temporalFollowUpAvailable, 0);
            _prevRgba = null;
            _prevWidth = 0;
            _prevHeight = 0;
            _prevTimestampMs = long.MinValue;
            _clockMs = clockMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        private static EndOfFrameCapturePump DetachPendingPump()
        {
            var pump = _pendingPump;
            _pendingPump = null;
            _pendingPumpGen = 0;
            return pump;
        }

        private static void ClearPendingPumpIfOwner(int gen)
        {
            if (_pendingPumpGen == gen)
            {
                _pendingPump = null;
                _pendingPumpGen = 0;
            }
        }

        internal static bool TryAcquireSlot(long minIntervalMs, out int gen, out string rejectReason)
        {
            gen = 0;
            rejectReason = null;
            if (!PieRuntimeOptions.GameUseAllowed)
            {
                rejectReason = "GameUse disabled";
                return false;
            }
            if (Volatile.Read(ref _inflightGpu) != 0 || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                rejectReason = "visual capture busy";
                return false;
            }
            long now = _clockMs();
            long last = Volatile.Read(ref _lastCaptureMs);
            long minGap = Math.Max(0, minIntervalMs);
            if (last != long.MinValue && now - last < minGap)
            {
                Volatile.Write(ref _busy, 0);
                rejectReason = "visual capture cooling down";
                return false;
            }
            gen = Interlocked.Increment(ref _generation);
            Volatile.Write(ref _lastStatusJson, "{\"status\":\"pending\"}");
            return true;
        }

        internal static void CompleteSlot(int gen, string statusJson, bool recordCooldown)
        {
            if (Volatile.Read(ref _generation) != gen) return;
            if (recordCooldown) Volatile.Write(ref _lastCaptureMs, _clockMs());
            Volatile.Write(ref _lastStatusJson, statusJson);
            Volatile.Write(ref _busy, 0);
        }

        [UnityEngine.Scripting.Preserve]
        public static string CancelCapture()
        {
            Interlocked.Increment(ref _generation);
            var pump = DetachPendingPump();
            if (pump != null) pump.AbortBeforeSubmit();
            Volatile.Write(ref _busy, 0);
            Volatile.Write(ref _temporalFollowUpAvailable, 0);
            _prevRgba = null;
            _prevWidth = 0;
            _prevHeight = 0;
            _prevTimestampMs = long.MinValue;
            Volatile.Write(ref _lastStatusJson, "{\"status\":\"cancelled\"}");
            return "{\"ok\":true}";
        }

        [UnityEngine.Scripting.Preserve]
        public static string PollSmallFrameJson()
        {
            return Volatile.Read(ref _lastStatusJson);
        }

        /// <summary>
        /// Starts one bounded async low-resolution capture from Camera.main into a
        /// temporary RenderTexture and reads it back via AsyncGPUReadback.
        /// Captures camera-rendered world and Screen-Space-Camera UI.
        /// Poll completion with PollSmallFrameJson().
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string BeginSmallFrameCapture(int width, int height, int jpegQuality, string reason)
        {
            if (!SystemInfo.supportsAsyncGPUReadback)
                return "{\"ok\":false,\"error\":\"AsyncGPUReadback unsupported\"}";
            if (!TryAcquireSlot(DefaultMinIntervalMs, out int gen, out string reject))
                return "{\"ok\":false,\"error\":\"" + Escape(reject) + "\"}";

            var p = NormalizeParams(width, height, jpegQuality);
            var camera = Camera.main;
            if (camera == null)
            {
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"Camera.main not available\"}", false);
                return "{\"ok\":false,\"error\":\"Camera.main not available\"}";
            }

            RenderTexture rt = null;
            RenderTexture prevTarget = camera.targetTexture;
            try
            {
                rt = RenderTexture.GetTemporary(p.Width, p.Height, 16, RenderTextureFormat.ARGB32);
                camera.targetTexture = rt;
                camera.Render();
                camera.targetTexture = prevTarget;

                var rtToSubmit = rt;
                rt = null;
                SubmitReadback(rtToSubmit, p, reason, gen, flipRows: false, isTemporalFollowUp: false);
                return "{\"ok\":true,\"status\":\"pending\",\"mode\":\"camera\",\"width\":" + p.Width + ",\"height\":" + p.Height + "}";
            }
            catch (Exception ex)
            {
                camera.targetTexture = prevTarget;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}", false);
                return "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}";
            }
        }

        /// <summary>
        /// Starts one bounded async low-resolution capture of the composed Game View
        /// (including Screen-Space-Overlay Canvas UI) at end of frame via
        /// ScreenCapture.CaptureScreenshotIntoRenderTexture + Graphics.Blit + AsyncGPUReadback.
        /// Requires Play Mode with non-batchmode graphics; poll completion with PollSmallFrameJson().
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string BeginGameViewSmallFrameCapture(int width, int height, int jpegQuality, string reason)
        {
            if (!SystemInfo.supportsAsyncGPUReadback)
                return "{\"ok\":false,\"error\":\"AsyncGPUReadback unsupported\"}";
            if (!Application.isPlaying || Application.isBatchMode || Screen.width <= 0 || Screen.height <= 0)
                return "{\"ok\":false,\"error\":\"composed game view unavailable\"}";
            if (!TryAcquireSlot(DefaultMinIntervalMs, out int gen, out string reject))
                return "{\"ok\":false,\"error\":\"" + Escape(reject) + "\"}";

            var p = NormalizeParams(width, height, jpegQuality);
            GameObject host = null;
            try
            {
                host = new GameObject("PieVisualCaptureEof") { hideFlags = HideFlags.HideAndDontSave };
                UnityEngine.Object.DontDestroyOnLoad(host);
                var pump = host.AddComponent<EndOfFrameCapturePump>();
                _pendingPump = pump;
                _pendingPumpGen = gen;
                pump.Begin(p, reason, gen, isTemporalFollowUp: false);
                return "{\"ok\":true,\"status\":\"pending\",\"mode\":\"game-view\",\"width\":" + p.Width + ",\"height\":" + p.Height + "}";
            }
            catch (Exception ex)
            {
                ClearPendingPumpIfOwner(gen);
                if (host != null) UnityEngine.Object.Destroy(host);
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}", false);
                return "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}";
            }
        }

        /// <summary>
        /// Starts the second half of a bounded temporal dual-frame capture pair.
        /// Permitted at most once immediately after a primary capture (with a clamped
        /// gap of [100..1000]ms), computes a spatial motion diff against the primary
        /// frame, and then restores the full 1000ms cooldown so callers cannot spam
        /// per-frame captures.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string BeginTemporalFollowUpCapture(int width, int height, int jpegQuality, string reason, bool includeOverlayUi, int minGapMs)
        {
            if (!SystemInfo.supportsAsyncGPUReadback)
                return "{\"ok\":false,\"error\":\"AsyncGPUReadback unsupported\"}";
            if (Volatile.Read(ref _temporalFollowUpAvailable) == 0)
                return "{\"ok\":false,\"error\":\"temporal follow-up requires a completed primary capture\"}";
            long gap = Math.Min(DefaultMinIntervalMs, Math.Max(MinTemporalGapMs, minGapMs <= 0 ? 150 : minGapMs));
            if (includeOverlayUi && (!Application.isPlaying || Application.isBatchMode || Screen.width <= 0 || Screen.height <= 0))
                includeOverlayUi = false;
            if (!TryAcquireSlot(gap, out int gen, out string reject))
                return "{\"ok\":false,\"error\":\"" + Escape(reject) + "\"}";
            Volatile.Write(ref _temporalFollowUpAvailable, 0);

            var p = NormalizeParams(width, height, jpegQuality);
            if (includeOverlayUi)
            {
                GameObject host = null;
                try
                {
                    host = new GameObject("PieVisualCaptureEof") { hideFlags = HideFlags.HideAndDontSave };
                    UnityEngine.Object.DontDestroyOnLoad(host);
                    var pump = host.AddComponent<EndOfFrameCapturePump>();
                    _pendingPump = pump;
                    _pendingPumpGen = gen;
                    pump.Begin(p, reason, gen, isTemporalFollowUp: true);
                    return "{\"ok\":true,\"status\":\"pending\",\"mode\":\"game-view-temporal\",\"width\":" + p.Width + ",\"height\":" + p.Height + "}";
                }
                catch (Exception ex)
                {
                    ClearPendingPumpIfOwner(gen);
                    if (host != null) UnityEngine.Object.Destroy(host);
                    CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}", false);
                    return "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}";
                }
            }

            var camera = Camera.main;
            if (camera == null)
            {
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"Camera.main not available\"}", false);
                return "{\"ok\":false,\"error\":\"Camera.main not available\"}";
            }

            RenderTexture rt = null;
            RenderTexture prevTarget = camera.targetTexture;
            try
            {
                rt = RenderTexture.GetTemporary(p.Width, p.Height, 16, RenderTextureFormat.ARGB32);
                camera.targetTexture = rt;
                camera.Render();
                camera.targetTexture = prevTarget;

                var rtToSubmit = rt;
                rt = null;
                SubmitReadback(rtToSubmit, p, reason, gen, flipRows: false, isTemporalFollowUp: true);
                return "{\"ok\":true,\"status\":\"pending\",\"mode\":\"camera-temporal\",\"width\":" + p.Width + ",\"height\":" + p.Height + "}";
            }
            catch (Exception ex)
            {
                camera.targetTexture = prevTarget;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}", false);
                return "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}";
            }
        }

        private static void SubmitReadback(RenderTexture capturedRt, PieVisualCaptureParams p, string reason, int gen, bool flipRows, bool isTemporalFollowUp)
        {
            int rtReleased = 0;
            Action releaseOnce = () =>
            {
                if (Interlocked.Exchange(ref rtReleased, 1) == 0)
                {
                    RenderTexture.ReleaseTemporary(capturedRt);
                    Volatile.Write(ref _inflightGpu, 0);
                }
            };
            Volatile.Write(ref _inflightGpu, 1);
            try
            {
                AsyncGPUReadback.Request(capturedRt, 0, TextureFormat.RGBA32, request =>
                {
                    try
                    {
                        if (Volatile.Read(ref _generation) != gen) return;
                        if (request.hasError)
                        {
                            CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"AsyncGPUReadback error\"}", false);
                            return;
                        }
                        var raw = request.GetData<byte>().ToArray();
                        if (flipRows) FlipRgbaRows(raw, p.Width, p.Height);
                        PieGameWatch.RecordVisualFrame(raw, p.Width, p.Height);
                        long nowMs = _clockMs();
                        PieVisualFrameDiff diff = default;
                        if (isTemporalFollowUp && _prevRgba != null && _prevWidth == p.Width && _prevHeight == p.Height && _prevTimestampMs != long.MinValue)
                        {
                            diff = PieVisualAnomalyTracker.ComputeFrameDiff(_prevRgba, raw, p.Width, p.Height, nowMs - _prevTimestampMs);
                        }
                        if (!isTemporalFollowUp)
                        {
                            _prevRgba = raw;
                            _prevWidth = p.Width;
                            _prevHeight = p.Height;
                            _prevTimestampMs = nowMs;
                            Volatile.Write(ref _temporalFollowUpAvailable, 1);
                        }
                        else
                        {
                            _prevRgba = null;
                            _prevWidth = 0;
                            _prevHeight = 0;
                            _prevTimestampMs = long.MinValue;
                            Volatile.Write(ref _temporalFollowUpAvailable, 0);
                        }
                        var encoded = ImageConversion.EncodeArrayToJPG(raw, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, (uint)p.Width, (uint)p.Height, 0, p.JpegQuality);
                        string b64 = Convert.ToBase64String(encoded);
                        string diffJson = diff.Valid ? FormatDiffJson(diff) : "";
                        string json = "{\"status\":\"done\",\"mimeType\":\"image/jpeg\",\"width\":" + p.Width
                            + ",\"height\":" + p.Height
                            + ",\"capturedAtMs\":" + nowMs.ToString(CultureInfo.InvariantCulture)
                            + ",\"reason\":\"" + Escape(reason ?? "") + "\""
                            + diffJson
                            + ",\"base64\":\"" + b64 + "\"}";
                        CompleteSlot(gen, json, true);
                    }
                    catch (Exception ex)
                    {
                        CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}", false);
                    }
                    finally
                    {
                        releaseOnce();
                    }
                });
            }
            catch
            {
                releaseOnce();
                throw;
            }
        }

        private static string FormatDiffJson(PieVisualFrameDiff diff)
        {
            var inv = CultureInfo.InvariantCulture;
            return ",\"temporalDiff\":{\"dtMs\":" + diff.DtMs.ToString(inv)
                + ",\"changedRatio\":" + Math.Round(diff.ChangedRatio, 4).ToString(inv)
                + ",\"meanAbsDiff\":" + Math.Round(diff.MeanAbsDiff, 2).ToString(inv)
                + ",\"centroidX\":" + Math.Round(diff.CentroidX, 4).ToString(inv)
                + ",\"centroidY\":" + Math.Round(diff.CentroidY, 4).ToString(inv)
                + ",\"leftMotion\":" + Math.Round(diff.LeftMotion, 4).ToString(inv)
                + ",\"centerMotion\":" + Math.Round(diff.CenterMotion, 4).ToString(inv)
                + ",\"rightMotion\":" + Math.Round(diff.RightMotion, 4).ToString(inv)
                + "}";
        }

        internal static void FlipRgbaRows(byte[] rgba, int width, int height)
        {
            if (rgba == null || width <= 0 || height <= 1) return;
            int stride = checked(width * 4);
            if (rgba.Length < checked(stride * height)) return;
            var scratch = new byte[stride];
            int half = height / 2;
            for (int y = 0; y < half; y++)
            {
                int top = y * stride;
                int bottom = (height - 1 - y) * stride;
                Buffer.BlockCopy(rgba, top, scratch, 0, stride);
                Buffer.BlockCopy(rgba, bottom, rgba, top, stride);
                Buffer.BlockCopy(scratch, 0, rgba, bottom, stride);
            }
        }

        private sealed class EndOfFrameCapturePump : MonoBehaviour
        {
            private PieVisualCaptureParams _params;
            private string _reason;
            private int _gen;
            private bool _isTemporalFollowUp;
            private bool _started;
            private bool _submitted;
            private bool _finished;
            private bool _destroyRequested;

            private void DestroySelfOnce()
            {
                if (_destroyRequested) return;
                _destroyRequested = true;
                if (this != null && gameObject != null) Destroy(gameObject);
            }

            internal void Begin(PieVisualCaptureParams p, string reason, int gen, bool isTemporalFollowUp)
            {
                _params = p;
                _reason = reason;
                _gen = gen;
                _isTemporalFollowUp = isTemporalFollowUp;
                _started = true;
                StartCoroutine(CaptureAtEndOfFrame());
            }

            internal void AbortBeforeSubmit()
            {
                if (_finished || _submitted) return;
                _finished = true;
                ClearPendingPumpIfOwner(_gen);
                try { StopAllCoroutines(); } catch { /* host may already be tearing down */ }
                DestroySelfOnce();
            }

            private void FinishUnsubmitted(string statusJson)
            {
                if (_finished || _submitted) return;
                _finished = true;
                ClearPendingPumpIfOwner(_gen);
                CompleteSlot(_gen, statusJson, false);
                DestroySelfOnce();
            }

            private IEnumerator CaptureAtEndOfFrame()
            {
                yield return new WaitForEndOfFrame();
                if (_finished || Volatile.Read(ref _generation) != _gen || !PieRuntimeOptions.GameUseAllowed)
                {
                    FinishUnsubmitted("{\"status\":\"cancelled\"}");
                    yield break;
                }
                if (!Application.isPlaying || Application.isBatchMode || Screen.width <= 0 || Screen.height <= 0)
                {
                    FinishUnsubmitted("{\"status\":\"failed\",\"error\":\"composed game view unavailable\"}");
                    yield break;
                }

                RenderTexture source = null;
                RenderTexture bounce = null;
                RenderTexture prevActive = RenderTexture.active;
                bool prevSrgb = GL.sRGBWrite;
                try
                {
                    int sw = Screen.width;
                    int sh = Screen.height;
                    bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
                    source = RenderTexture.GetTemporary(sw, sh, 0, RenderTextureFormat.ARGB32);
                    ScreenCapture.CaptureScreenshotIntoRenderTexture(source);
                    bounce = RenderTexture.GetTemporary(_params.Width, _params.Height, 0, RenderTextureFormat.ARGB32);
                    GL.sRGBWrite = linear;
                    Graphics.Blit(source, bounce);
                    RenderTexture.ReleaseTemporary(source);
                    source = null;

                    var bounceToSubmit = bounce;
                    bounce = null;
                    bool flipRows = SystemInfo.graphicsUVStartsAtTop;
                    _submitted = true;
                    _finished = true;
                    ClearPendingPumpIfOwner(_gen);
                    SubmitReadback(bounceToSubmit, _params, _reason, _gen, flipRows, _isTemporalFollowUp);
                }
                catch (Exception ex)
                {
                    if (source != null) RenderTexture.ReleaseTemporary(source);
                    if (bounce != null) RenderTexture.ReleaseTemporary(bounce);
                    _submitted = false;
                    _finished = false;
                    FinishUnsubmitted("{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}");
                }
                finally
                {
                    RenderTexture.active = prevActive;
                    GL.sRGBWrite = prevSrgb;
                    DestroySelfOnce();
                }
            }

            private void OnDisable()
            {
                if (_started && !_submitted && !_finished)
                {
                    FinishUnsubmitted("{\"status\":\"cancelled\"}");
                }
            }

            private void OnDestroy()
            {
                if (_started && !_submitted && !_finished)
                {
                    FinishUnsubmitted("{\"status\":\"cancelled\"}");
                }
            }
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
        }
    }
}
