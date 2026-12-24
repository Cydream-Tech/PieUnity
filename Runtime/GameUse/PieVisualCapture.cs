using System;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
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

    public readonly struct PieVisualCapturePlan
    {
        public readonly bool IsLinearColorSpace;
        public readonly bool IsGameView;
        public readonly GraphicsFormat SourceFormat;
        public readonly int SourceDepthBits;
        public readonly GraphicsFormat BounceFormat;
        public readonly bool SrgbWrite;
        public readonly bool FlipRows;

        public PieVisualCapturePlan(
            bool isLinearColorSpace,
            bool isGameView,
            GraphicsFormat sourceFormat,
            int sourceDepthBits,
            GraphicsFormat bounceFormat,
            bool srgbWrite,
            bool flipRows)
        {
            IsLinearColorSpace = isLinearColorSpace;
            IsGameView = isGameView;
            SourceFormat = sourceFormat;
            SourceDepthBits = sourceDepthBits;
            BounceFormat = bounceFormat;
            SrgbWrite = srgbWrite;
            FlipRows = flipRows;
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
        public const long DefaultGpuReadbackDeadlineMs = 10000;

        private sealed class InflightGpuSubmission
        {
            internal readonly int Gen;
            internal readonly long SubmittedAtMs;
            internal readonly RenderTexture Rt;
            internal AsyncGPUReadbackRequest Request;
            internal bool HasRequest;
            private int _rtReleased;
            private int _slotReleased;

            internal InflightGpuSubmission(int gen, long submittedAtMs, RenderTexture rt)
            {
                Gen = gen;
                SubmittedAtMs = submittedAtMs;
                Rt = rt;
            }

            internal void ReleaseRtOnce()
            {
                if (Interlocked.Exchange(ref _rtReleased, 1) == 0 && Rt != null)
                {
                    RenderTexture.ReleaseTemporary(Rt);
                }
            }

            internal bool TryReleaseInflightSlot()
            {
                return Interlocked.Exchange(ref _slotReleased, 1) == 0;
            }
        }

        private static int _busy;
        private static int _inflightGpu;
        private static int _gpuReadbackFaulted;
        private static InflightGpuSubmission _inflightSubmission;
        private static InflightGpuSubmission _quarantinedSubmission;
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
        public static bool IsGpuReadbackFaulted => Volatile.Read(ref _gpuReadbackFaulted) != 0;
        public static bool HasQuarantinedGpuReadback => _quarantinedSubmission != null;

        /// <summary>Normalizes and clamps capture parameters to safe low-res bounds.</summary>
        public static PieVisualCaptureParams NormalizeParams(int width, int height, int jpegQuality)
        {
            int w = width <= 0 ? DefaultWidth : Math.Min(MaxWidth, Math.Max(MinWidth, width));
            int h = height <= 0 ? DefaultHeight : Math.Min(MaxHeight, Math.Max(MinHeight, height));
            int q = jpegQuality <= 0 ? DefaultQuality : Math.Min(MaxQuality, Math.Max(MinQuality, jpegQuality));
            return new PieVisualCaptureParams(w, h, q);
        }

        /// <summary>
        /// Computes explicit RenderTexture formats, sRGB write state, and row-flip policy
        /// aligned with PieUnityScreenshotGpu:
        /// - Camera renders into linear R8G8B8A8_UNorm (24-bit depth), then blits once to
        ///   R8G8B8A8_SRGB (Linear) or R8G8B8A8_UNorm (Gamma) with GL.sRGBWrite = isLinear.
        /// - Game View captures into R8G8B8A8_SRGB/UNorm (0 depth), blits to bounce, and
        ///   applies row flip only when graphicsUVStartsAtTop is true.
        /// </summary>
        public static PieVisualCapturePlan BuildCapturePlan(bool isLinearColorSpace, bool isGameView, bool graphicsUvStartsAtTop)
        {
            var bounceFormat = isLinearColorSpace ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm;
            var sourceFormat = isGameView ? bounceFormat : GraphicsFormat.R8G8B8A8_UNorm;
            int sourceDepthBits = isGameView ? 0 : 24;
            bool flipRows = isGameView && graphicsUvStartsAtTop;
            return new PieVisualCapturePlan(
                isLinearColorSpace,
                isGameView,
                sourceFormat,
                sourceDepthBits,
                bounceFormat,
                isLinearColorSpace,
                flipRows);
        }

        internal static bool IsLinearColorSpace() => QualitySettings.activeColorSpace == ColorSpace.Linear;

        internal static bool CheckGpuReadbackSupport(out string error)
        {
            if (Volatile.Read(ref _gpuReadbackFaulted) != 0)
            {
                error = "AsyncGPUReadback faulted";
                return false;
            }
            if (!SystemInfo.supportsAsyncGPUReadback)
            {
                error = "AsyncGPUReadback unsupported";
                return false;
            }
            var targetFormat = IsLinearColorSpace()
                ? GraphicsFormat.R8G8B8A8_SRGB
                : GraphicsFormat.R8G8B8A8_UNorm;
            if (!SystemInfo.IsFormatSupported(targetFormat, FormatUsage.Render)
                || !SystemInfo.IsFormatSupported(targetFormat, FormatUsage.ReadPixels)
                || !SystemInfo.IsFormatSupported(GraphicsFormat.R8G8B8A8_UNorm, FormatUsage.Render))
            {
                error = "AsyncGPUReadback format unsupported";
                return false;
            }
            error = null;
            return true;
        }

        private static RenderTexture AllocateTemporaryRt(int width, int height, int depthBits, GraphicsFormat format)
        {
            var descriptor = new RenderTextureDescriptor(width, height, format, depthBits);
            return RenderTexture.GetTemporary(descriptor);
        }

        internal static void ResetForTests(Func<long> clockMs = null)
        {
            Interlocked.Increment(ref _generation);
            var pump = DetachPendingPump();
            if (pump != null) pump.AbortBeforeSubmit();
            Volatile.Write(ref _busy, 0);
            Volatile.Write(ref _inflightGpu, 0);
            Volatile.Write(ref _gpuReadbackFaulted, 0);
            _inflightSubmission = null;
            _quarantinedSubmission = null;
            Volatile.Write(ref _lastCaptureMs, long.MinValue);
            Volatile.Write(ref _lastStatusJson, "{\"status\":\"idle\"}");
            Volatile.Write(ref _temporalFollowUpAvailable, 0);
            _prevRgba = null;
            _prevWidth = 0;
            _prevHeight = 0;
            _prevTimestampMs = long.MinValue;
            _clockMs = clockMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        private static void FinishSubmission(InflightGpuSubmission sub)
        {
            if (sub == null) return;
            sub.ReleaseRtOnce();
            if (sub.TryReleaseInflightSlot())
            {
                if (ReferenceEquals(_inflightSubmission, sub)) _inflightSubmission = null;
                Volatile.Write(ref _inflightGpu, 0);
            }
            if (ReferenceEquals(_quarantinedSubmission, sub))
            {
                _quarantinedSubmission = null;
            }
        }

        internal static void PollGpuReadbackWatchdog()
        {
            var quarantined = _quarantinedSubmission;
            if (quarantined != null && quarantined.HasRequest)
            {
                bool qDone = false;
                try
                {
                    quarantined.Request.Update();
                    qDone = quarantined.Request.done;
                }
                catch { /* Keep quarantined if native query throws. */ }
                if (qDone)
                {
                    quarantined.ReleaseRtOnce();
                    if (ReferenceEquals(_quarantinedSubmission, quarantined))
                        _quarantinedSubmission = null;
                }
            }

            var sub = _inflightSubmission;
            if (sub == null || Volatile.Read(ref _inflightGpu) == 0) return;
            long now = _clockMs();
            if (now - sub.SubmittedAtMs < DefaultGpuReadbackDeadlineMs) return;

            bool done = false;
            if (sub.HasRequest)
            {
                try
                {
                    sub.Request.Update();
                    done = sub.Request.done;
                }
                catch { /* Unknown native state stays quarantined. */ }
            }
            if (done)
            {
                // Update() may have synchronously dispatched the completion callback.
                if (!ReferenceEquals(_inflightSubmission, sub) || Volatile.Read(ref _inflightGpu) == 0)
                    return;
                FinishSubmission(sub);
                CompleteSlot(sub.Gen, "{\"status\":\"failed\",\"error\":\"AsyncGPUReadback timed out\"}", false);
                Interlocked.CompareExchange(ref _generation, sub.Gen + 1, sub.Gen);
                return;
            }

            // The GPU still owns this RT past deadline: quarantine it instead of returning it
            // to the pool, fault future GPU readbacks so at most one stalled RT can be retained,
            // and fail the logical slot so callers never wedge forever.
            if (sub.TryReleaseInflightSlot())
            {
                if (ReferenceEquals(_inflightSubmission, sub)) _inflightSubmission = null;
                Volatile.Write(ref _inflightGpu, 0);
            }
            _quarantinedSubmission = sub;
            Volatile.Write(ref _gpuReadbackFaulted, 1);
            CompleteSlot(sub.Gen, "{\"status\":\"failed\",\"error\":\"AsyncGPUReadback timed out\"}", false);
            Interlocked.CompareExchange(ref _generation, sub.Gen + 1, sub.Gen);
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
            PollGpuReadbackWatchdog();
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
            PollGpuReadbackWatchdog();
            return "{\"ok\":true}";
        }

        [UnityEngine.Scripting.Preserve]
        public static string PollSmallFrameJson()
        {
            PollGpuReadbackWatchdog();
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
            return BeginSmallFrameCaptureInternal(width, height, jpegQuality, reason, encodePng: false);
        }

        /// <summary>
        /// Lossless PNG variant of BeginSmallFrameCapture for cross-backend visual
        /// regression baselines and triptych pixel diffing.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string BeginSmallPngFrameCapture(int width, int height, string reason)
        {
            return BeginSmallFrameCaptureInternal(width, height, DefaultQuality, reason, encodePng: true);
        }

        private static string BeginSmallFrameCaptureInternal(int width, int height, int jpegQuality, string reason, bool encodePng)
        {
            PollGpuReadbackWatchdog();
            if (!CheckGpuReadbackSupport(out string supportError))
                return "{\"ok\":false,\"error\":\"" + Escape(supportError) + "\"}";
            if (!TryAcquireSlot(DefaultMinIntervalMs, out int gen, out string reject))
                return "{\"ok\":false,\"error\":\"" + Escape(reject) + "\"}";

            var p = NormalizeParams(width, height, jpegQuality);
            return StartCameraCapture(p, reason, gen, isTemporalFollowUp: false, mode: "camera", encodePng: encodePng);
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
            return BeginGameViewSmallFrameCaptureInternal(width, height, jpegQuality, reason, encodePng: false);
        }

        /// <summary>
        /// Lossless PNG variant of BeginGameViewSmallFrameCapture for cross-backend
        /// Game View + UI Overlay visual regression baselines.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string BeginGameViewSmallPngFrameCapture(int width, int height, string reason)
        {
            return BeginGameViewSmallFrameCaptureInternal(width, height, DefaultQuality, reason, encodePng: true);
        }

        private static string BeginGameViewSmallFrameCaptureInternal(int width, int height, int jpegQuality, string reason, bool encodePng)
        {
            PollGpuReadbackWatchdog();
            if (!CheckGpuReadbackSupport(out string supportError))
                return "{\"ok\":false,\"error\":\"" + Escape(supportError) + "\"}";
            if (!Application.isPlaying || Application.isBatchMode || Screen.width <= 0 || Screen.height <= 0)
                return "{\"ok\":false,\"error\":\"composed game view unavailable\"}";
            if (!TryAcquireSlot(DefaultMinIntervalMs, out int gen, out string reject))
                return "{\"ok\":false,\"error\":\"" + Escape(reject) + "\"}";

            var p = NormalizeParams(width, height, jpegQuality);
            return StartGameViewCapture(p, reason, gen, isTemporalFollowUp: false, mode: "game-view", encodePng: encodePng);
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
            PollGpuReadbackWatchdog();
            if (!CheckGpuReadbackSupport(out string supportError))
                return "{\"ok\":false,\"error\":\"" + Escape(supportError) + "\"}";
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
                return StartGameViewCapture(p, reason, gen, isTemporalFollowUp: true, mode: "game-view-temporal", encodePng: false);
            return StartCameraCapture(p, reason, gen, isTemporalFollowUp: true, mode: "camera-temporal", encodePng: false);
        }

        private static string StartGameViewCapture(PieVisualCaptureParams p, string reason, int gen, bool isTemporalFollowUp, string mode, bool encodePng)
        {
            GameObject host = null;
            try
            {
                host = new GameObject("PieVisualCaptureEof") { hideFlags = HideFlags.HideAndDontSave };
                UnityEngine.Object.DontDestroyOnLoad(host);
                var pump = host.AddComponent<EndOfFrameCapturePump>();
                _pendingPump = pump;
                _pendingPumpGen = gen;
                pump.Begin(p, reason, gen, isTemporalFollowUp, encodePng);
                return "{\"ok\":true,\"status\":\"pending\",\"mode\":\"" + mode + "\",\"width\":" + p.Width + ",\"height\":" + p.Height + "}";
            }
            catch (Exception ex)
            {
                ClearPendingPumpIfOwner(gen);
                if (host != null) UnityEngine.Object.Destroy(host);
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}", false);
                return "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}";
            }
        }

        private static string StartCameraCapture(PieVisualCaptureParams p, string reason, int gen, bool isTemporalFollowUp, string mode, bool encodePng)
        {
            var camera = Camera.main;
            if (camera == null)
            {
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"Camera.main not available\"}", false);
                return "{\"ok\":false,\"error\":\"Camera.main not available\"}";
            }

            var plan = BuildCapturePlan(IsLinearColorSpace(), isGameView: false, graphicsUvStartsAtTop: SystemInfo.graphicsUVStartsAtTop);
            RenderTexture source = null;
            RenderTexture bounce = null;
            RenderTexture bounceToSubmit = null;
            RenderTexture prevTarget = camera.targetTexture;
            RenderTexture prevActive = RenderTexture.active;
            bool prevSrgb = GL.sRGBWrite;
            bool targetRestored = false;
            Exception captureError = null;
            try
            {
                source = AllocateTemporaryRt(p.Width, p.Height, plan.SourceDepthBits, plan.SourceFormat);
                camera.targetTexture = source;
                camera.Render();
                camera.targetTexture = prevTarget;
                targetRestored = true;

                bounce = AllocateTemporaryRt(p.Width, p.Height, 0, plan.BounceFormat);
                GL.sRGBWrite = plan.SrgbWrite;
                Graphics.Blit(source, bounce);
                RenderTexture.ReleaseTemporary(source);
                source = null;

                bounceToSubmit = bounce;
                bounce = null;
            }
            catch (Exception ex)
            {
                captureError = ex;
            }
            finally
            {
                if (!targetRestored)
                {
                    try { camera.targetTexture = prevTarget; }
                    catch (Exception ex) { captureError = captureError ?? ex; }
                }
                try { RenderTexture.active = prevActive; }
                catch (Exception ex) { captureError = captureError ?? ex; }
                try { GL.sRGBWrite = prevSrgb; }
                catch (Exception ex) { captureError = captureError ?? ex; }
                if (source != null)
                {
                    try { RenderTexture.ReleaseTemporary(source); }
                    catch (Exception ex) { captureError = captureError ?? ex; }
                }
                if (bounce != null)
                {
                    try { RenderTexture.ReleaseTemporary(bounce); }
                    catch (Exception ex) { captureError = captureError ?? ex; }
                }
            }

            if (captureError != null)
            {
                if (bounceToSubmit != null)
                {
                    try { RenderTexture.ReleaseTemporary(bounceToSubmit); } catch { }
                }
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(captureError.Message) + "\"}", false);
                return "{\"ok\":false,\"error\":\"" + Escape(captureError.Message) + "\"}";
            }

            try
            {
                SubmitReadback(bounceToSubmit, p, reason, gen, plan.FlipRows, isTemporalFollowUp, encodePng);
                return "{\"ok\":true,\"status\":\"pending\",\"mode\":\"" + mode + "\",\"width\":" + p.Width + ",\"height\":" + p.Height + "}";
            }
            catch (Exception ex)
            {
                CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}", false);
                return "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}";
            }
        }

        private static void SubmitReadback(RenderTexture capturedRt, PieVisualCaptureParams p, string reason, int gen, bool flipRows, bool isTemporalFollowUp, bool encodePng)
        {
            var submission = new InflightGpuSubmission(gen, _clockMs(), capturedRt);
            _inflightSubmission = submission;
            Volatile.Write(ref _inflightGpu, 1);
            try
            {
                var req = AsyncGPUReadback.Request(capturedRt, 0, request =>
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
                        int expectedBytes = checked(p.Width * p.Height * 4);
                        if (raw.Length != expectedBytes)
                        {
                            CompleteSlot(gen, "{\"status\":\"failed\",\"error\":\"Unexpected GPU readback byte count\"}", false);
                            return;
                        }
                        if (flipRows) FlipRgbaRows(raw, p.Width, p.Height);
                        PieGameWatch.RecordVisualFrame(raw, p.Width, p.Height);
                        var stats = PieVisualAnomalyTracker.ComputeFrameStats(raw, p.Width, p.Height);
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
                        var encoded = encodePng
                            ? ImageConversion.EncodeArrayToPNG(raw, GraphicsFormat.R8G8B8A8_UNorm, (uint)p.Width, (uint)p.Height, 0)
                            : ImageConversion.EncodeArrayToJPG(raw, GraphicsFormat.R8G8B8A8_UNorm, (uint)p.Width, (uint)p.Height, 0, p.JpegQuality);
                        string mimeType = encodePng ? "image/png" : "image/jpeg";
                        string b64 = Convert.ToBase64String(encoded);
                        string diffJson = diff.Valid ? FormatDiffJson(diff) : "";
                        string statsJson = stats.Valid ? FormatStatsJson(stats) : "";
                        string json = "{\"status\":\"done\",\"mimeType\":\"" + mimeType + "\",\"width\":" + p.Width
                            + ",\"height\":" + p.Height
                            + ",\"capturedAtMs\":" + nowMs.ToString(CultureInfo.InvariantCulture)
                            + ",\"reason\":\"" + Escape(reason ?? "") + "\""
                            + ",\"colorSpace\":\"" + Escape(QualitySettings.activeColorSpace.ToString()) + "\""
                            + ",\"uvStartsAtTop\":" + (SystemInfo.graphicsUVStartsAtTop ? "true" : "false")
                            + statsJson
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
                        FinishSubmission(submission);
                    }
                });
                submission.Request = req;
                submission.HasRequest = true;
            }
            catch
            {
                FinishSubmission(submission);
                throw;
            }
        }

        private static string FormatStatsJson(PieVisualFrameStats s)
        {
            var inv = CultureInfo.InvariantCulture;
            return ",\"frameStats\":{\"meanLuma\":" + Math.Round(s.MeanLuma, 2).ToString(inv)
                + ",\"lumaStdDev\":" + Math.Round(s.LumaStdDev, 2).ToString(inv)
                + ",\"blackRatio\":" + Math.Round(s.BlackRatio, 4).ToString(inv)
                + ",\"whiteRatio\":" + Math.Round(s.WhiteRatio, 4).ToString(inv)
                + ",\"magentaRatio\":" + Math.Round(s.MagentaRatio, 4).ToString(inv)
                + ",\"topMeanRgb\":[" + Math.Round(s.TopMeanR, 1).ToString(inv) + "," + Math.Round(s.TopMeanG, 1).ToString(inv) + "," + Math.Round(s.TopMeanB, 1).ToString(inv) + "]"
                + ",\"bottomMeanRgb\":[" + Math.Round(s.BottomMeanR, 1).ToString(inv) + "," + Math.Round(s.BottomMeanG, 1).ToString(inv) + "," + Math.Round(s.BottomMeanB, 1).ToString(inv) + "]"
                + "}";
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
            private bool _encodePng;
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

            internal void Begin(PieVisualCaptureParams p, string reason, int gen, bool isTemporalFollowUp, bool encodePng)
            {
                _params = p;
                _reason = reason;
                _gen = gen;
                _isTemporalFollowUp = isTemporalFollowUp;
                _encodePng = encodePng;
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

                var plan = BuildCapturePlan(IsLinearColorSpace(), isGameView: true, graphicsUvStartsAtTop: SystemInfo.graphicsUVStartsAtTop);
                RenderTexture source = null;
                RenderTexture bounce = null;
                RenderTexture bounceToSubmit = null;
                RenderTexture prevActive = RenderTexture.active;
                bool prevSrgb = GL.sRGBWrite;
                Exception captureError = null;
                try
                {
                    int sw = Screen.width;
                    int sh = Screen.height;
                    source = AllocateTemporaryRt(sw, sh, plan.SourceDepthBits, plan.SourceFormat);
                    ScreenCapture.CaptureScreenshotIntoRenderTexture(source);
                    bounce = AllocateTemporaryRt(_params.Width, _params.Height, 0, plan.BounceFormat);
                    GL.sRGBWrite = plan.SrgbWrite;
                    Graphics.Blit(source, bounce);
                    RenderTexture.ReleaseTemporary(source);
                    source = null;

                    bounceToSubmit = bounce;
                    bounce = null;
                }
                catch (Exception ex)
                {
                    captureError = ex;
                }
                finally
                {
                    try { RenderTexture.active = prevActive; }
                    catch (Exception ex) { captureError = captureError ?? ex; }
                    try { GL.sRGBWrite = prevSrgb; }
                    catch (Exception ex) { captureError = captureError ?? ex; }
                    if (source != null)
                    {
                        try { RenderTexture.ReleaseTemporary(source); }
                        catch (Exception ex) { captureError = captureError ?? ex; }
                    }
                    if (bounce != null)
                    {
                        try { RenderTexture.ReleaseTemporary(bounce); }
                        catch (Exception ex) { captureError = captureError ?? ex; }
                    }
                }

                if (captureError != null)
                {
                    if (bounceToSubmit != null)
                    {
                        try { RenderTexture.ReleaseTemporary(bounceToSubmit); } catch { }
                    }
                    FinishUnsubmitted("{\"status\":\"failed\",\"error\":\"" + Escape(captureError.Message) + "\"}");
                    yield break;
                }

                try
                {
                    _submitted = true;
                    _finished = true;
                    ClearPendingPumpIfOwner(_gen);
                    SubmitReadback(bounceToSubmit, _params, _reason, _gen, plan.FlipRows, _isTemporalFollowUp, _encodePng);
                }
                catch (Exception ex)
                {
                    _submitted = false;
                    _finished = false;
                    FinishUnsubmitted("{\"status\":\"failed\",\"error\":\"" + Escape(ex.Message) + "\"}");
                }
                finally
                {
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
            var sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
