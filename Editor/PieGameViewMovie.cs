using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Pie;
using Unity.Collections;
using UnityEditor;
using UnityEditor.Media;
using UnityEngine;

namespace Pie.Editor
{
    /// <summary>Bounded capture of completed Game View frames (including screen-space UI) with optional Play Mode AudioListener AAC audio.</summary>
    internal static class PieGameViewMovie
    {
        internal const double MinDurationSeconds = 0.25;
        internal const double MaxDurationSeconds = 15.0;
        internal const int MinFrameRate = 1;
        internal const int MaxFrameRate = 30;
        internal const int MinWidth = 64;
        internal const int MaxWidth = 1920;
        internal const int MaxHeight = 1920;
        private const double DefaultDurationSeconds = 5.0;
        private const int DefaultFrameRate = 15;
        private const int DefaultMaxWidth = 1280;
        private const int MaxSourceDimension = 8192;
        private const long MaxSourcePixels = 8192L * 8192L;
        private const double CleanupGraceSeconds = 5.0;
        private const int RetainedTerminalJobs = 16;
        private const int MaxRetainedCaptureFiles = 16;

        [Serializable]
        private sealed class Request
        {
            public string action = "";
            public string recordingId = "";
            public float durationSeconds = (float)DefaultDurationSeconds;
            public int frameRate = DefaultFrameRate;
            public int maxWidth = DefaultMaxWidth;
            public bool includeAudio = true;
        }

        [Serializable]
        internal sealed class MovieStatus
        {
            public string recordingId = "";
            public string status = "";
            public string source = "game_view";
            public bool includesUI = true;
            public bool includesGameViewOverlays = false;
            public bool hasAudio = false;
            public string container = "mp4";
            public string videoCodec = "h264";
            public string audioCodec = "";
            public int audioSampleRate;
            public int audioChannels;
            public long audioSamplesEncoded;
            public string outputPath = "";
            public float requestedDurationSeconds;
            public float encodedDurationSeconds;
            public float wallDurationSeconds;
            public int frameRate;
            public int width;
            public int height;
            public int framesEncoded;
            public long fileBytes;
            public string startedUtc = "";
            public string finishedUtc = "";
            public string error = "";
        }

        private sealed class Recording
        {
            internal MovieStatus Status;
            internal MediaEncoder Encoder;
            internal RenderTexture EncoderFrame;
            internal Texture2D Readback;
            internal EndOfFramePump Pump;
            internal AudioCaptureTap AudioTap;
            internal bool IncludeAudioRequested;
            internal double StartedEditorTime;
            internal double NextFrameEditorTime;
            internal double DeadlineEditorTime;
            internal int TargetFrames;
            internal int RequestedMaxWidth;
            internal int SourceWidth;
            internal int SourceHeight;
            internal bool CaptureDue;
            internal bool Disposed;
        }

        private sealed class AudioCaptureTap : MonoBehaviour
        {
            private readonly object _lock = new object();
            private readonly Queue<float[]> _chunks = new Queue<float[]>();
            private int _bufferedFloats;
            private int _maxBufferedFloats = 48000 * 2 * 4;
            private int _targetChannels = 2;
            private volatile bool _capturing;

            internal void BeginCapture(int targetChannels, int sampleRate)
            {
                lock (_lock)
                {
                    _chunks.Clear();
                    _bufferedFloats = 0;
                    _targetChannels = Math.Max(1, targetChannels);
                    _maxBufferedFloats = Math.Max(48000, sampleRate) * _targetChannels * 4;
                    _capturing = true;
                }
            }

            internal void StopCapture()
            {
                _capturing = false;
            }

            internal int DrainInto(List<float[]> destination)
            {
                var total = 0;
                lock (_lock)
                {
                    while (_chunks.Count > 0)
                    {
                        var chunk = _chunks.Dequeue();
                        destination.Add(chunk);
                        total += chunk.Length;
                    }
                    _bufferedFloats = 0;
                }
                return total;
            }

            private void OnAudioFilterRead(float[] data, int channels)
            {
                if (!_capturing || data == null || data.Length == 0 || channels <= 0) return;
                var targetCh = _targetChannels;
                float[] copy;
                if (channels == targetCh)
                {
                    copy = new float[data.Length];
                    Array.Copy(data, copy, data.Length);
                }
                else
                {
                    var frames = data.Length / channels;
                    if (frames <= 0) return;
                    copy = new float[frames * targetCh];
                    for (var f = 0; f < frames; f++)
                    {
                        var srcBase = f * channels;
                        var dstBase = f * targetCh;
                        if (channels == 1)
                        {
                            var s = data[srcBase];
                            for (var c = 0; c < targetCh; c++) copy[dstBase + c] = s;
                        }
                        else
                        {
                            for (var c = 0; c < targetCh; c++)
                                copy[dstBase + c] = data[srcBase + (c < channels ? c : channels - 1)];
                        }
                    }
                }
                lock (_lock)
                {
                    if (!_capturing) return;
                    _chunks.Enqueue(copy);
                    _bufferedFloats += copy.Length;
                    while (_bufferedFloats > _maxBufferedFloats && _chunks.Count > 1)
                    {
                        var dropped = _chunks.Dequeue();
                        _bufferedFloats -= dropped.Length;
                    }
                }
            }
        }

        private sealed class EndOfFramePump : MonoBehaviour
        {
            private IEnumerator Start()
            {
                var endOfFrame = new WaitForEndOfFrame();
                while (true)
                {
                    yield return endOfFrame;
                    CaptureAtEndOfFrame(this);
                }
            }
        }

        private static readonly Dictionary<string, MovieStatus> Terminal = new Dictionary<string, MovieStatus>(StringComparer.Ordinal);
        private static readonly Queue<string> TerminalOrder = new Queue<string>();
        private static Recording _active;
        private static bool _lifecycleHooksInstalled;

        internal static void RegisterCapability()
        {
            InstallLifecycleHooks();
            PieUnityCapabilityRegistry.RegisterTool(
                "unity_game_view_movie",
                "unity.capture",
                "Operate a bounded MP4 recording sourced only from completed Play Mode Game View frames, including rendered screen-space UI (not Editor chrome or overlays) and optional Play Mode AudioListener AAC audio (includeAudio defaults to true). start returns immediately; status and stop require the recordingId returned by start.",
                "editor", false, false, null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "action", type = "string", required = true },
                    new PieUnityParameterDescriptor { name = "recordingId", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "durationSeconds", type = "number", required = false },
                    new PieUnityParameterDescriptor { name = "frameRate", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "maxWidth", type = "integer", required = false },
                    new PieUnityParameterDescriptor { name = "includeAudio", type = "boolean", required = false },
                },
                OperateJson,
                capabilityKind: "capture",
                writeScope: "Library/Pie/Captures",
                returns: "Honest status. outputPath is empty while recording or on failure, and is an owned absolute MP4 path only after successful finalization. hasAudio is true only when an AAC audio track was actually attached and encoded.",
                recommendedWorkflow: "Start once, retain recordingId, poll status with that id until terminal, or stop with that id to finalize early.",
                examples: new[]
                {
                    "{\"action\":\"start\",\"durationSeconds\":5,\"frameRate\":15,\"maxWidth\":1280,\"includeAudio\":true}",
                    "{\"action\":\"status\",\"recordingId\":\"<id>\"}",
                    "{\"action\":\"stop\",\"recordingId\":\"<id>\"}",
                },
                errorCodes: new[] { "NOT_PLAYING", "ALREADY_RECORDING", "NOT_FOUND", "INVALID_ARGUMENT", "CAPTURE_FAILED", "CAPTURE_TIMEOUT" });
        }

        internal static string OperateJson(string argsJson)
        {
            var request = new Request();
            try { JsonUtility.FromJsonOverwrite(argsJson ?? "{}", request); }
            catch (Exception ex) { throw new InvalidOperationException("INVALID_ARGUMENT: request must be valid JSON: " + ex.Message); }
            var action = (request.action ?? "").Trim().ToLowerInvariant();
            switch (action)
            {
                case "start": return JsonUtility.ToJson(Start(request), true);
                case "status": return JsonUtility.ToJson(FindStatus(RequireId(request.recordingId)), true);
                case "stop": return JsonUtility.ToJson(Stop(RequireId(request.recordingId)), true);
                default: throw new InvalidOperationException("INVALID_ARGUMENT: action is required. Valid actions: start, status, stop.");
            }
        }

        private static MovieStatus Start(Request request)
        {
            if (!EditorApplication.isPlaying || EditorApplication.isPaused)
                throw new InvalidOperationException("NOT_PLAYING: Game View movie capture requires active, unpaused Play Mode.");
            if (_active != null)
                throw new InvalidOperationException("ALREADY_RECORDING: recording " + _active.Status.recordingId + " is still active.");

            var duration = request.durationSeconds;
            var frameRate = request.frameRate;
            var maxWidth = request.maxWidth;
            ValidateRange("durationSeconds", duration, MinDurationSeconds, MaxDurationSeconds);
            ValidateRange("frameRate", frameRate, MinFrameRate, MaxFrameRate);
            ValidateRange("maxWidth", maxWidth, MinWidth, MaxWidth);

            var id = Guid.NewGuid().ToString("N");
            var directory = Path.GetFullPath(Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Library", "Pie", "Captures"));
            Directory.CreateDirectory(directory);
            var pendingOutputPath = NormalizePath(Path.Combine(directory, "game-view-" + id + ".mp4"));
            var now = EditorApplication.timeSinceStartup;
            var status = new MovieStatus
            {
                recordingId = id, status = "recording", outputPath = "",
                requestedDurationSeconds = (float)duration, frameRate = frameRate,
                width = 0, height = 0, startedUtc = DateTime.UtcNow.ToString("o"), error = "",
            };
            var recording = new Recording
            {
                Status = status, IncludeAudioRequested = request.includeAudio,
                StartedEditorTime = now, NextFrameEditorTime = now,
                DeadlineEditorTime = now + duration + CleanupGraceSeconds,
                TargetFrames = Math.Max(1, (int)Math.Ceiling(duration * frameRate)),
                RequestedMaxWidth = maxWidth,
            };

            try
            {
                var pumpObject = new GameObject("Pie Game View Movie End-Of-Frame Pump");
                pumpObject.hideFlags = HideFlags.HideAndDontSave;
                recording.Pump = pumpObject.AddComponent<EndOfFramePump>();
                if (recording.IncludeAudioRequested)
                {
                    var listener = FindActiveAudioListener();
                    if (listener != null)
                    {
                        var tap = listener.gameObject.AddComponent<AudioCaptureTap>();
                        tap.hideFlags = HideFlags.HideAndDontSave;
                        recording.AudioTap = tap;
                    }
                }
                recording.Status.outputPath = pendingOutputPath; // private until the returned snapshot below is sanitized
                _active = recording;
                var result = Clone(status);
                result.outputPath = "";
                return result;
            }
            catch (Exception ex)
            {
                DisposeResources(recording);
                DeletePartial(pendingOutputPath);
                throw new InvalidOperationException("CAPTURE_FAILED: Could not initialize Unity MediaEncoder: " + ex.Message, ex);
            }
        }

        private static void Tick()
        {
            var recording = _active;
            if (recording == null) return;
            var now = EditorApplication.timeSinceStartup;
            if (now >= recording.DeadlineEditorTime) { Finish(recording, "failed", "CAPTURE_TIMEOUT: recording exceeded its bounded cleanup deadline.", true); return; }
            if (!EditorApplication.isPlaying || EditorApplication.isPaused) { Finish(recording, "failed", "CAPTURE_FAILED: Play Mode ended or paused during recording.", true); return; }
            try { DrainAudioSamples(recording); }
            catch (Exception ex) { Finish(recording, "failed", "CAPTURE_FAILED: " + ex.Message, true); return; }
            if (recording.Status.framesEncoded >= recording.TargetFrames ||
                (now - recording.StartedEditorTime >= recording.Status.requestedDurationSeconds && !recording.CaptureDue))
            { Finish(recording, "completed", "", false); return; }
            if (!recording.CaptureDue && now + 0.0001 >= recording.NextFrameEditorTime)
            {
                recording.CaptureDue = true;
                recording.NextFrameEditorTime = Math.Max(recording.NextFrameEditorTime + 1.0 / recording.Status.frameRate, now + 1.0 / recording.Status.frameRate);
            }
        }

        private static void CaptureAtEndOfFrame(EndOfFramePump pump)
        {
            var recording = _active;
            if (recording == null || recording.Pump != pump || !recording.CaptureDue) return;
            recording.CaptureDue = false;
            try { CaptureGameViewFrame(recording); }
            catch (Exception ex) { Finish(recording, "failed", "CAPTURE_FAILED: " + ex.Message, true); }
        }

        private static void CaptureGameViewFrame(Recording recording)
        {
            Texture2D screenshot = null;
            var previous = RenderTexture.active;
            try
            {
                // Ask Unity for the completed backbuffer itself. Its native texture dimensions are
                // authoritative (not Screen.width or a Retina points/pixels heuristic).
                screenshot = ScreenCapture.CaptureScreenshotAsTexture();
                if (screenshot == null) throw new InvalidOperationException("Unity returned no Game View screenshot texture.");
                ValidateSourceDimensions(screenshot.width, screenshot.height);
                if (recording.Encoder == null) InitializeEncoder(recording, screenshot.width, screenshot.height);
                if (screenshot.width != recording.SourceWidth || screenshot.height != recording.SourceHeight)
                    throw new InvalidOperationException("Game View dimensions changed during recording.");

                Graphics.Blit(screenshot, recording.EncoderFrame);
                RenderTexture.active = recording.EncoderFrame;
                recording.Readback.ReadPixels(new Rect(0, 0, recording.Status.width, recording.Status.height), 0, 0, false);
                recording.Readback.Apply(false, false);
                if (!recording.Encoder.AddFrame(recording.Readback))
                    throw new InvalidOperationException("Unity MediaEncoder rejected a Game View frame.");
                DrainAudioSamples(recording);
                recording.Status.framesEncoded++;
                recording.Status.encodedDurationSeconds = recording.Status.framesEncoded / (float)recording.Status.frameRate;
                recording.Status.wallDurationSeconds = (float)(EditorApplication.timeSinceStartup - recording.StartedEditorTime);
            }
            finally
            {
                RenderTexture.active = previous;
                if (screenshot != null) UnityEngine.Object.DestroyImmediate(screenshot);
            }
        }

        private static void InitializeEncoder(Recording recording, int sourceWidth, int sourceHeight)
        {
            int width;
            int height;
            FitOutputDimensions(sourceWidth, sourceHeight, recording.RequestedMaxWidth, out width, out height);
#if UNITY_6000_0_OR_NEWER
            var h264 = new H264EncoderAttributes
            {
                gopSize = (uint)Math.Max(1, recording.Status.frameRate * 2),
                numConsecutiveBFrames = 0,
                profile = VideoEncodingProfile.H264Main,
            };
            var attributes = new VideoTrackEncoderAttributes(h264)
            {
                frameRate = new MediaRational(recording.Status.frameRate), width = (uint)width,
                height = (uint)height, includeAlpha = false,
                targetBitRate = (uint)Math.Max(500000L, (long)width * height * recording.Status.frameRate),
            };
#else
            var attributes = new VideoTrackAttributes
            {
                frameRate = new MediaRational(recording.Status.frameRate), width = (uint)width,
                height = (uint)height, includeAlpha = false,
            };
#endif
            PieDiagnostics.Info("[PieGameViewMovie] Initializing native " + sourceWidth + "x" + sourceHeight + " to " + width + "x" + height + " @ " + recording.Status.frameRate + "fps (audio=" + (recording.AudioTap != null) + "): " + recording.Status.outputPath);
            if (recording.AudioTap != null)
            {
                var sampleRate = Math.Max(8000, AudioSettings.outputSampleRate);
                const int channelCount = 2;
                var audioAttributes = new AudioTrackAttributes
                {
                    sampleRate = new MediaRational(sampleRate),
                    channelCount = (ushort)channelCount,
                    language = "",
                };
                recording.Encoder = new MediaEncoder(recording.Status.outputPath, attributes, audioAttributes);
                recording.Status.hasAudio = true;
                recording.Status.audioCodec = "aac";
                recording.Status.audioSampleRate = sampleRate;
                recording.Status.audioChannels = channelCount;
                recording.AudioTap.BeginCapture(channelCount, sampleRate);
            }
            else
            {
                recording.Encoder = new MediaEncoder(recording.Status.outputPath, attributes);
                recording.Status.hasAudio = false;
                recording.Status.audioCodec = "";
            }
            recording.SourceWidth = sourceWidth;
            recording.SourceHeight = sourceHeight;
            recording.EncoderFrame = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32);
            recording.Readback = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            recording.Status.width = width;
            recording.Status.height = height;
        }

        private static AudioListener FindActiveAudioListener()
        {
#if UNITY_6000_0_OR_NEWER
            var listeners = UnityEngine.Object.FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
#else
            var listeners = UnityEngine.Object.FindObjectsOfType<AudioListener>();
#endif
            if (listeners == null) return null;
            for (var i = 0; i < listeners.Length; i++)
            {
                if (listeners[i] != null && listeners[i].enabled && listeners[i].gameObject.activeInHierarchy)
                    return listeners[i];
            }
            return null;
        }

        private static void DrainAudioSamples(Recording recording)
        {
            if (recording == null || recording.Encoder == null || recording.AudioTap == null || !recording.Status.hasAudio)
                return;
            var chunks = new List<float[]>();
            var totalFloats = recording.AudioTap.DrainInto(chunks);
            if (totalFloats <= 0) return;
            var native = new NativeArray<float>(totalFloats, Allocator.Temp);
            try
            {
                var offset = 0;
                for (var i = 0; i < chunks.Count; i++)
                {
                    var chunk = chunks[i];
                    NativeArray<float>.Copy(chunk, 0, native, offset, chunk.Length);
                    offset += chunk.Length;
                }
                if (!recording.Encoder.AddSamples(native))
                    throw new InvalidOperationException("Unity MediaEncoder rejected audio samples.");
                recording.Status.audioSamplesEncoded += totalFloats / Math.Max(1, recording.Status.audioChannels);
            }
            finally
            {
                native.Dispose();
            }
        }

        private static void FitOutputDimensions(int sourceWidth, int sourceHeight, int requestedMaxWidth, out int width, out int height)
        {
            // Preserve the native aspect ratio, never upscale, and fit both the requested width
            // and the encoder's fixed height ceiling. MakeEven rounds any codec-unsafe odd result down.
            var scale = Math.Min(1.0, Math.Min(requestedMaxWidth / (double)sourceWidth, MaxHeight / (double)sourceHeight));
            width = MakeEven((int)Math.Round(sourceWidth * scale));
            height = MakeEven((int)Math.Round(sourceHeight * scale));
            if (width < 2 || height < 2)
                throw new InvalidOperationException("Game View aspect ratio cannot fit within the encoding bounds at an even pixel size.");
        }

        private static void ValidateSourceDimensions(int width, int height)
        {
            var hardwareLimit = Math.Max(2, SystemInfo.maxTextureSize);
            if (width < 2 || height < 2 || width > MaxSourceDimension || height > MaxSourceDimension ||
                width > hardwareLimit || height > hardwareLimit || (long)width * height > MaxSourcePixels)
                throw new InvalidOperationException("Game View screenshot dimensions are invalid or exceed capture limits: " + width + "x" + height + ".");
        }

        private static MovieStatus Stop(string recordingId)
        {
            var recording = RequireActive(recordingId);
            if (recording.Status.framesEncoded == 0)
                Finish(recording, "failed", "CAPTURE_FAILED: recording stopped before any Game View frame was encoded.", true);
            else Finish(recording, "stopped", "", false);
            return PublicSnapshot(recording.Status);
        }

        private static MovieStatus FindStatus(string id)
        {
            if (_active != null && string.Equals(id, _active.Status.recordingId, StringComparison.Ordinal)) return Snapshot(_active);
            MovieStatus terminal;
            if (Terminal.TryGetValue(id, out terminal)) return PublicSnapshot(terminal);
            throw new InvalidOperationException("NOT_FOUND: recordingId was not found; pass the id returned by start.");
        }

        private static Recording RequireActive(string id)
        {
            if (_active == null || !string.Equals(id, _active.Status.recordingId, StringComparison.Ordinal))
                throw new InvalidOperationException("NOT_FOUND: no active recording matches recordingId.");
            return _active;
        }

        private static string RequireId(string value)
        {
            var id = (value ?? "").Trim();
            if (id.Length == 0) throw new InvalidOperationException("INVALID_ARGUMENT: recordingId is required for status and stop.");
            return id;
        }

        private static MovieStatus Snapshot(Recording recording)
        {
            recording.Status.wallDurationSeconds = (float)(EditorApplication.timeSinceStartup - recording.StartedEditorTime);
            return PublicSnapshot(recording.Status);
        }

        private static MovieStatus PublicSnapshot(MovieStatus status)
        {
            var snapshot = Clone(status);
            if (snapshot.status == "recording" || snapshot.status == "failed" || snapshot.framesEncoded == 0 || snapshot.fileBytes == 0)
                snapshot.outputPath = "";
            return snapshot;
        }

        private static void Finish(Recording recording, string state, string error, bool deleteOutput)
        {
            if (recording == null || recording.Disposed) return;
            recording.Status.status = state;
            recording.Status.error = error ?? "";
            if ((state == "completed" || state == "stopped") && recording.Status.framesEncoded == 0)
            {
                recording.Status.status = "failed";
                recording.Status.error = "CAPTURE_FAILED: recording completed before any Game View frame was encoded.";
                deleteOutput = true;
            }
            recording.Status.wallDurationSeconds = (float)Math.Max(0, EditorApplication.timeSinceStartup - recording.StartedEditorTime);
            recording.Status.encodedDurationSeconds = recording.Status.framesEncoded / (float)Math.Max(1, recording.Status.frameRate);
            recording.Status.finishedUtc = DateTime.UtcNow.ToString("o");
            if (!deleteOutput && recording.AudioTap != null)
            {
                recording.AudioTap.StopCapture();
                try { DrainAudioSamples(recording); }
                catch (Exception ex)
                {
                    PieDiagnostics.Warning("[PieGameViewMovie] Final audio sample flush failed: " + ex.Message);
                }
            }
            var disposeError = DisposeResources(recording);
            if (disposeError != null)
            {
                recording.Status.status = "failed";
                recording.Status.error = "CAPTURE_FAILED: MediaEncoder finalization failed: " + disposeError.Message;
                deleteOutput = true;
            }
            if (deleteOutput) DeletePartial(recording.Status.outputPath);
            UpdateFileSize(recording.Status);
            if (recording.Status.fileBytes == 0)
            {
                recording.Status.status = "failed";
                if (string.IsNullOrEmpty(recording.Status.error)) recording.Status.error = "CAPTURE_FAILED: encoder produced an empty output file.";
                recording.Status.outputPath = "";
            }
            if (_active == recording) _active = null;
            Retain(recording.Status);
            if (!deleteOutput && !string.IsNullOrEmpty(recording.Status.outputPath))
            {
                var captureDir = Path.GetDirectoryName(recording.Status.outputPath);
                if (!string.IsNullOrEmpty(captureDir)) PruneOldCaptures(captureDir, recording.Status.outputPath);
            }
        }

        private static Exception DisposeResources(Recording recording)
        {
            if (recording == null || recording.Disposed) return null;
            recording.Disposed = true;
            Exception failure = null;
            try
            {
                if (recording.AudioTap != null)
                {
                    recording.AudioTap.StopCapture();
                    UnityEngine.Object.DestroyImmediate(recording.AudioTap);
                }
            }
            catch (Exception ex) { failure = ex; }
            recording.AudioTap = null;
            try { if (recording.Pump != null) UnityEngine.Object.DestroyImmediate(recording.Pump.gameObject); } catch (Exception ex) { failure = failure ?? ex; }
            recording.Pump = null;
            try { if (recording.Encoder != null) recording.Encoder.Dispose(); } catch (Exception ex) { failure = failure ?? ex; }
            recording.Encoder = null;
            try { if (recording.Readback != null) UnityEngine.Object.DestroyImmediate(recording.Readback); } catch (Exception ex) { failure = failure ?? ex; }
            recording.Readback = null;
            try { if (recording.EncoderFrame != null) UnityEngine.Object.DestroyImmediate(recording.EncoderFrame); } catch (Exception ex) { failure = failure ?? ex; }
            recording.EncoderFrame = null;
            return failure;
        }

        private static void Retain(MovieStatus status)
        {
            var snapshot = Clone(status);
            Terminal[snapshot.recordingId] = snapshot;
            TerminalOrder.Enqueue(snapshot.recordingId);
            while (TerminalOrder.Count > RetainedTerminalJobs) Terminal.Remove(TerminalOrder.Dequeue());
        }

        private static void InstallLifecycleHooks()
        {
            if (_lifecycleHooksInstalled) return;
            _lifecycleHooksInstalled = true;
            EditorApplication.update += Tick;
            EditorApplication.quitting += AbortForEditorShutdown;
            AssemblyReloadEvents.beforeAssemblyReload += AbortForDomainReload;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        private static void AbortForEditorShutdown() { AbortLifecycle("CAPTURE_FAILED: Editor quit during recording."); }
        private static void AbortForDomainReload() { AbortLifecycle("CAPTURE_FAILED: Domain reload interrupted recording."); }
        private static void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode || change == PlayModeStateChange.ExitingEditMode)
                AbortLifecycle("CAPTURE_FAILED: Play Mode transition interrupted recording.");
        }
        private static void AbortLifecycle(string reason) { if (_active != null) Finish(_active, "failed", reason, true); }
        private static int MakeEven(int value) { return value & ~1; }
        private static void ValidateRange(string name, double value, double min, double max)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < min || value > max)
                throw new InvalidOperationException("INVALID_ARGUMENT: " + name + " must be between " + min + " and " + max + ".");
        }
        private static void UpdateFileSize(MovieStatus status)
        {
            try { status.fileBytes = !string.IsNullOrEmpty(status.outputPath) && File.Exists(status.outputPath) ? new FileInfo(status.outputPath).Length : 0; }
            catch { status.fileBytes = 0; }
        }
        private static void DeletePartial(string path)
        {
            try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { PieDiagnostics.Warning("[PieGameViewMovie] Failed to delete partial output: " + ex.Message); }
        }
        private static bool IsOwnedCaptureFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) || !fileName.StartsWith("game-view-", StringComparison.OrdinalIgnoreCase) || !fileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                return false;
            // Start() generates exact Guid("N") names: "game-view-" (10) + 32 hex + ".mp4" (4) = 46 chars.
            if (fileName.Length != 46) return false;
            for (var i = 10; i < 42; i++)
            {
                var c = fileName[i];
                var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }
        private static void PruneOldCaptures(string directory, string keepPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
                var hasKeep = !string.IsNullOrWhiteSpace(keepPath);
                var normalizedKeep = hasKeep ? NormalizePath(Path.GetFullPath(keepPath)) : "";
                var keepExists = hasKeep && File.Exists(keepPath);
                var files = new List<FileInfo>();
                foreach (var candidate in Directory.GetFiles(directory, "game-view-*.mp4", SearchOption.TopDirectoryOnly))
                {
                    if (!IsOwnedCaptureFileName(Path.GetFileName(candidate))) continue;
                    var normalizedCandidate = NormalizePath(Path.GetFullPath(candidate));
                    if (hasKeep && string.Equals(normalizedCandidate, normalizedKeep, StringComparison.OrdinalIgnoreCase)) continue;
                    files.Add(new FileInfo(candidate));
                }
                var maxOtherFiles = keepExists ? MaxRetainedCaptureFiles - 1 : MaxRetainedCaptureFiles;
                if (files.Count <= maxOtherFiles) return;
                files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (var i = maxOtherFiles; i < files.Count; i++)
                {
                    try { files[i].Delete(); }
                    catch (Exception ex) { PieDiagnostics.Warning("[PieGameViewMovie] Failed to prune old capture: " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning("[PieGameViewMovie] Failed to scan capture directory for pruning: " + ex.Message);
            }
        }
        private static string NormalizePath(string path) { return (path ?? "").Replace("\\", "/"); }
        private static MovieStatus Clone(MovieStatus status) { return JsonUtility.FromJson<MovieStatus>(JsonUtility.ToJson(status)); }
    }
}
