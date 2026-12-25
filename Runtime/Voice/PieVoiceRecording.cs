using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Pie
{
    public sealed class PieVoiceRecording
    {
        private enum RecordingState
        {
            Created,
            Recording,
            Encoding,
            Uploading,
            Completed,
            Failed,
            Cancelled,
        }

        private const int MinStreamingChunkFrames = 320;
        private const int CaptureReadScratchSamples = 4096;

        private readonly PieVoiceRequest _request;
        private readonly Action<PieVoiceResult> _callback;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private RecordingState _state = RecordingState.Created;
        private AudioClip _clip;
        private IPieVoiceAudioCaptureSession _captureSession;
        private int _captureSampleRate;
        private int _captureChannels = 1;
        private List<float> _capturedSamples;
        private int _maxCapturedSamples;
        private float[] _captureScratch;
        private string _deviceName;
        private float _startedAt;
        private int _terminal;
        private IPieVoiceTranscriber _streamingTranscriber;
        private IPieVoiceStreamingSession _streamingSession;
        private int _streamedFrameCursor;
        private string _lastPartialText = "";
        private bool _listeningPaused;
        private PieVoiceDebugDump _debugDump;

        public bool IsRecording
        {
            get { return _state == RecordingState.Recording; }
        }

        public bool IsContinuous
        {
            get { return _request != null && _request.ContinuousMode; }
        }

        public bool IsListeningPaused
        {
            get { return _listeningPaused; }
        }

        public bool IsCompleted
        {
            get
            {
                return _state == RecordingState.Completed
                    || _state == RecordingState.Failed
                    || _state == RecordingState.Cancelled;
            }
        }

        internal PieVoiceRecording(PieVoiceRequest request, Action<PieVoiceResult> callback)
        {
            _request = request ?? new PieVoiceRequest();
            _callback = callback;
        }

        internal void Begin()
        {
            PieVoiceRuntimePump.RunOnMainThread(BeginOnMainThread);
        }

        public void End()
        {
            PieVoiceRuntimePump.RunOnMainThread(EndOnMainThread);
        }

        public void Cancel()
        {
            PieVoiceRuntimePump.RunOnMainThread(CancelOnMainThread);
        }

        /// <summary>
        /// Temporarily pause/resume feeding microphone audio into the streaming recognizer
        /// (used in ContinuousMode to avoid capturing the game's own TTS audio).
        /// </summary>
        public void SetListeningPaused(bool paused)
        {
            PieVoiceRuntimePump.RunOnMainThread(() => SetListeningPausedOnMainThread(paused));
        }

        private void SetListeningPausedOnMainThread(bool paused)
        {
            if (_listeningPaused == paused)
                return;
            _listeningPaused = paused;
            _debugDump?.RecordPauseChanged(paused, PieVoiceDebugDump.TryReadOverflowFrames(_captureSession));
            if (paused)
            {
                _lastPartialText = "";
                try { _streamingSession?.ResetUtterance(); } catch { /* ignore */ }
            }
            else if (_captureSession != null)
            {
                DrainCaptureSessionOnMainThread(discard: true);
            }
            else if (_clip != null && !string.IsNullOrEmpty(_deviceName))
            {
                try
                {
                    if (PieUnityMicrophone.IsRecording(_deviceName))
                        _streamedFrameCursor = Mathf.Clamp(PieUnityMicrophone.GetPosition(_deviceName), 0, _clip.samples);
                }
                catch { /* ignore */ }
            }
        }

        internal void Tick()
        {
            if (_state != RecordingState.Recording)
                return;

            PumpAudioAndStreamingOnMainThread();

            if (_request.ContinuousMode)
                return;

            var maxSeconds = Mathf.Max(1, _request.MaxSeconds);
            if (Time.realtimeSinceStartup - _startedAt >= maxSeconds)
                EndOnMainThread();
        }

        private void BeginOnMainThread()
        {
            if (_state != RecordingState.Created)
                return;

            if (!PieVoice.ValidateOptions(_request, Complete))
            {
                _state = RecordingState.Failed;
                return;
            }

            if (!PieVoiceRuntimePump.HasMicrophonePermission())
            {
                Complete(PieVoiceResult.Failure(
                    PieVoiceErrorCode.MicrophonePermissionDenied,
                    "Microphone permission has not been granted. Call PieVoice.RequestMicrophonePermission before recording."));
                return;
            }

            if (_request.ContinuousMode)
            {
                var local = PieVoice.ResolveLocalTranscriber(_request);
                if (local == null || !local.SupportsStreaming)
                {
                    Complete(PieVoiceResult.Failure(
                        PieVoiceErrorCode.InternalError,
                        "Hands-free continuous listening requires a ready local streaming ASR provider (com.pie.voice.local)."));
                    return;
                }
            }

            var sampleRate = Mathf.Max(8000, _request.SampleRate);
            var maxSeconds = _request.ContinuousMode ? 10 : Mathf.Max(1, _request.MaxSeconds);

            var captureProvider = PieVoice.ResolveLocalAudioCapture();
            if (captureProvider != null)
            {
                string captureError = null;
                IPieVoiceAudioCaptureSession nativeSession = null;
                try
                {
                    nativeSession = captureProvider.StartCapture(_request.DeviceName, sampleRate, 1, out captureError);
                }
                catch (Exception ex)
                {
                    captureError = ex.Message;
                    nativeSession = null;
                }

                if (nativeSession != null)
                {
                    _captureSession = nativeSession;
                    _captureSampleRate = nativeSession.SampleRate > 0 ? nativeSession.SampleRate : sampleRate;
                    _captureChannels = Math.Max(1, nativeSession.Channels);
                    _deviceName = !string.IsNullOrEmpty(nativeSession.DeviceName)
                        ? nativeSession.DeviceName
                        : (_request.DeviceName ?? "");
                    _maxCapturedSamples = _request.ContinuousMode
                        ? 0
                        : Math.Max(1, maxSeconds) * _captureSampleRate * _captureChannels;
                    _capturedSamples = _request.ContinuousMode
                        ? null
                        : new List<float>(Math.Min(_maxCapturedSamples, _captureSampleRate * _captureChannels * 4));
                    _captureScratch = new float[CaptureReadScratchSamples];
                    _startedAt = Time.realtimeSinceStartup;
                    _streamedFrameCursor = 0;
                    _lastPartialText = "";
                    _listeningPaused = false;
                    TryStartStreamingSession();
                    if (_request.ContinuousMode && _streamingSession == null)
                    {
                        StopAndDisposeCaptureSession();
                        Complete(PieVoiceResult.Failure(
                            PieVoiceErrorCode.InternalError,
                            "Failed to initialize local streaming ASR session for hands-free mode."));
                        return;
                    }
                    _state = RecordingState.Recording;
                    _debugDump = PieVoiceDebugDump.TryCreate(
                        _request.ContinuousMode,
                        captureProvider.Id,
                        _deviceName,
                        _captureSampleRate,
                        _captureChannels,
                        _streamingTranscriber?.Id ?? "");
                    PieVoiceRuntimePump.Track(this);
                    PieDiagnostics.Verbose($"[PieVoice] native capture started via {captureProvider.Id}: device='{_deviceName}' rate={_captureSampleRate}Hz ch={_captureChannels}");
                    return;
                }

                PieDiagnostics.Verbose($"[PieVoice] native capture '{captureProvider.Id}' unavailable ({captureError}); falling back to UnityEngine.Microphone");
            }

            if (!PieUnityMicrophone.IsAvailable)
            {
                Complete(PieVoiceResult.Failure(
                    PieVoiceErrorCode.MicrophoneUnavailable,
                    "UnityEngine.Microphone is unavailable in this build. Set Microphone Usage Description in Player Settings (macOS/iOS), define PIE_ENABLE_UNITY_MICROPHONE in Scripting Define Symbols (Android/other), or install com.pie.voice.local to enable microphone capture."));
                return;
            }

            var devices = PieUnityMicrophone.Devices;
            if (devices == null || devices.Length == 0)
            {
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.MicrophoneUnavailable, "No microphone devices are available."));
                return;
            }

            _deviceName = string.IsNullOrWhiteSpace(_request.DeviceName) ? devices[0] : _request.DeviceName;
            if (!DeviceExists(_deviceName, devices))
            {
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.MicrophoneUnavailable, $"Microphone device not found: {_deviceName}"));
                return;
            }

            if (PieUnityMicrophone.IsRecording(_deviceName))
            {
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.RecordingAlreadyActive, $"Microphone is already recording: {_deviceName}"));
                return;
            }

            try
            {
                _clip = PieUnityMicrophone.Start(_deviceName, _request.ContinuousMode, maxSeconds, sampleRate);
            }
            catch (Exception ex)
            {
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.MicrophoneUnavailable, ex.Message));
                return;
            }

            if (_clip == null)
            {
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.MicrophoneUnavailable, "Microphone failed to start recording."));
                return;
            }

            _startedAt = Time.realtimeSinceStartup;
            _streamedFrameCursor = 0;
            _lastPartialText = "";
            _listeningPaused = false;
            TryStartStreamingSession();
            if (_request.ContinuousMode && _streamingSession == null)
            {
                try { PieUnityMicrophone.End(_deviceName); } catch { /* ignore */ }
                Complete(PieVoiceResult.Failure(
                    PieVoiceErrorCode.InternalError,
                    "Failed to initialize local streaming ASR session for hands-free mode."));
                return;
            }
            _state = RecordingState.Recording;
            _debugDump = PieVoiceDebugDump.TryCreate(
                _request.ContinuousMode,
                "unity:microphone",
                _deviceName,
                _clip.frequency,
                Math.Max(1, _clip.channels),
                _streamingTranscriber?.Id ?? "");
            PieVoiceRuntimePump.Track(this);
        }

        private void EndOnMainThread()
        {
            if (_state != RecordingState.Recording)
                return;

            if (_request.ContinuousMode)
            {
                CancelOnMainThread();
                return;
            }

            PieVoiceRuntimePump.Untrack(this);
            _state = RecordingState.Encoding;

            var elapsedSeconds = Mathf.Max(0.0f, Time.realtimeSinceStartup - _startedAt);
            if (_captureSession != null)
            {
                EndNativeCaptureOnMainThread(elapsedSeconds);
                return;
            }

            var clip = _clip;
            var frameCount = 0;
            try
            {
                if (PieUnityMicrophone.IsRecording(_deviceName))
                    frameCount = PieUnityMicrophone.GetPosition(_deviceName);
            }
            catch
            {
                frameCount = 0;
            }

            try
            {
                PieUnityMicrophone.End(_deviceName);
            }
            catch
            {
                // Some platforms report an already-ended microphone when MaxSeconds is reached.
            }

            if (clip == null)
            {
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, "Recording clip was not available."));
                return;
            }

            if (frameCount <= 0)
                frameCount = Mathf.Clamp(Mathf.CeilToInt(elapsedSeconds * clip.frequency), 0, clip.samples);
            frameCount = Mathf.Clamp(frameCount, 0, clip.samples);
            var durationSeconds = clip.frequency > 0 ? frameCount / (float)clip.frequency : elapsedSeconds;

            var samples = PieVoiceRecorder.ExtractSamples(clip, frameCount);
            _debugDump?.RecordPttAudio(samples, clip.channels, clip.frequency, durationSeconds, -1);

            if (durationSeconds < Mathf.Max(0.0f, _request.MinRecordingSeconds))
            {
                CancelAndDisposeStreamingSession();
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.RecordingTooShort, "Recording is too short.", durationSeconds));
                return;
            }

            if (samples.Length == 0)
            {
                CancelAndDisposeStreamingSession();
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.RecordingTooShort, "Recording did not contain audio samples.", durationSeconds));
                return;
            }

            if (_request.EnableSilenceGate
                && !HasStreamingPartialText()
                && PieVoiceRecorder.IsSilent(samples, clip.frequency, clip.channels, _request.SilenceRmsThreshold))
            {
                CancelAndDisposeStreamingSession();
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.SilentAudio, "Recording is silent.", durationSeconds));
                return;
            }

            var session = Interlocked.Exchange(ref _streamingSession, null);
            var transcriber = _streamingTranscriber;
            _streamingTranscriber = null;
            if (session != null)
            {
                PushRemainingSamples(session, samples, frameCount, clip.frequency, clip.channels);
                _state = RecordingState.Uploading;
                FinishStreamingSession(session, transcriber, samples, clip.channels, clip.frequency, durationSeconds);
                return;
            }

            PieDiagnostics.Verbose($"[PieVoice] captured {samples.Length} samples ({durationSeconds:F1}s), transcribing");
            _state = RecordingState.Uploading;
            PieVoice.TranscribePcm(
                _request,
                samples,
                clip.channels,
                clip.frequency,
                "recording.wav",
                durationSeconds,
                _cancellation.Token,
                Complete);
        }

        private bool HasStreamingPartialText()
        {
            if (!string.IsNullOrWhiteSpace(_lastPartialText))
                return true;
            var session = _streamingSession;
            if (session == null)
                return false;
            try
            {
                return !string.IsNullOrWhiteSpace(session.PollPartialText());
            }
            catch
            {
                return false;
            }
        }

        private void TryStartStreamingSession()
        {
            var local = PieVoice.ResolveLocalTranscriber(_request);
            if (local == null || !local.SupportsStreaming)
                return;
            try
            {
                var session = local.CreateStreamingSession(_request);
                if (session != null)
                {
                    _streamingTranscriber = local;
                    _streamingSession = session;
                    PieDiagnostics.Verbose($"[PieVoice] streaming session started -> {local.Id}");
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieVoice] failed to start streaming session: {ex.Message}");
            }
        }

        private void EndNativeCaptureOnMainThread(float elapsedSeconds)
        {
            var capture = _captureSession;
            try { capture?.Stop(); } catch { /* ignore */ }
            DrainCaptureSessionOnMainThread(discard: _listeningPaused);
            var overflowFrames = PieVoiceDebugDump.TryReadOverflowFrames(capture);
            StopAndDisposeCaptureSession();

            var channels = Math.Max(1, _captureChannels);
            var sampleRate = _captureSampleRate > 0 ? _captureSampleRate : Mathf.Max(8000, _request.SampleRate);
            var samples = _capturedSamples != null ? _capturedSamples.ToArray() : Array.Empty<float>();
            _capturedSamples = null;

            var totalFrames = samples.Length / channels;
            var durationSeconds = sampleRate > 0 && totalFrames > 0
                ? totalFrames / (float)sampleRate
                : elapsedSeconds;

            _debugDump?.RecordPttAudio(samples, channels, sampleRate, durationSeconds, overflowFrames);

            if (durationSeconds < Mathf.Max(0.0f, _request.MinRecordingSeconds))
            {
                CancelAndDisposeStreamingSession();
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.RecordingTooShort, "Recording is too short.", durationSeconds));
                return;
            }

            if (samples.Length == 0)
            {
                CancelAndDisposeStreamingSession();
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.RecordingTooShort, "Recording did not contain audio samples.", durationSeconds));
                return;
            }

            if (_request.EnableSilenceGate
                && !HasStreamingPartialText()
                && PieVoiceRecorder.IsSilent(samples, sampleRate, channels, _request.SilenceRmsThreshold))
            {
                CancelAndDisposeStreamingSession();
                Complete(PieVoiceResult.Failure(PieVoiceErrorCode.SilentAudio, "Recording is silent.", durationSeconds));
                return;
            }

            var session = Interlocked.Exchange(ref _streamingSession, null);
            var transcriber = _streamingTranscriber;
            _streamingTranscriber = null;
            if (session != null)
            {
                _state = RecordingState.Uploading;
                FinishStreamingSession(session, transcriber, samples, channels, sampleRate, durationSeconds);
                return;
            }

            PieDiagnostics.Verbose($"[PieVoice] native capture collected {samples.Length} samples ({durationSeconds:F1}s), transcribing");
            _state = RecordingState.Uploading;
            PieVoice.TranscribePcm(
                _request,
                samples,
                channels,
                sampleRate,
                "recording.wav",
                durationSeconds,
                _cancellation.Token,
                Complete);
        }

        private void DrainCaptureSessionOnMainThread(bool discard)
        {
            var capture = _captureSession;
            if (capture == null)
                return;

            if (_captureScratch == null || _captureScratch.Length < CaptureReadScratchSamples)
                _captureScratch = new float[CaptureReadScratchSamples];

            var session = _streamingSession;
            var sampleRate = _captureSampleRate > 0 ? _captureSampleRate : Mathf.Max(8000, _request.SampleRate);
            var channels = Math.Max(1, _captureChannels);

            // Bound reads per tick so an abnormal mock/driver cannot spin forever.
            for (var iter = 0; iter < 64; iter++)
            {
                int read;
                try
                {
                    read = capture.ReadSamples(_captureScratch, 0, _captureScratch.Length);
                }
                catch (Exception ex)
                {
                    PieDiagnostics.Verbose($"[PieVoice] native capture ReadSamples error: {ex.Message}");
                    break;
                }

                if (read <= 0)
                    break;

                if (_debugDump != null)
                    _debugDump.RecordChunk(_captureScratch, 0, read, discard, PieVoiceDebugDump.TryReadOverflowFrames(capture));

                if (discard)
                    continue;

                if (_capturedSamples != null && _maxCapturedSamples > 0)
                {
                    var remainingCap = _maxCapturedSamples - _capturedSamples.Count;
                    var toCopy = Math.Min(read, remainingCap);
                    for (var i = 0; i < toCopy; i++)
                        _capturedSamples.Add(_captureScratch[i]);
                }

                if (session != null)
                {
                    var chunk = new float[read];
                    Array.Copy(_captureScratch, 0, chunk, 0, read);
                    try
                    {
                        session.PushSamples(chunk, sampleRate, channels);
                    }
                    catch (Exception ex)
                    {
                        PieDiagnostics.Verbose($"[PieVoice] native capture streaming push error: {ex.Message}");
                    }
                }
            }
        }

        private void PumpAudioAndStreamingOnMainThread()
        {
            var session = _streamingSession;
            if (_captureSession != null)
            {
                DrainCaptureSessionOnMainThread(discard: _listeningPaused);
                if (session != null)
                    PollStreamingResultsOnMainThread(session);
                return;
            }

            if (session == null || _clip == null)
                return;

            try
            {
                var pos = PieUnityMicrophone.IsRecording(_deviceName) ? PieUnityMicrophone.GetPosition(_deviceName) : 0;
                var totalFrames = _clip.samples;
                if (totalFrames <= 0)
                    return;
                pos = Mathf.Clamp(pos, 0, totalFrames);

                if (_listeningPaused)
                {
                    _streamedFrameCursor = pos;
                    return;
                }

                var channels = Mathf.Max(1, _clip.channels);
                if (_request.ContinuousMode && pos < _streamedFrameCursor)
                {
                    // Looping ring buffer wrapped around from end back to 0.
                    var tailFrames = totalFrames - _streamedFrameCursor;
                    var deltaFrames = tailFrames + pos;
                    if (deltaFrames >= MinStreamingChunkFrames)
                    {
                        var chunk = new float[deltaFrames * channels];
                        if (tailFrames > 0)
                        {
                            var tailBuf = new float[tailFrames * channels];
                            _clip.GetData(tailBuf, _streamedFrameCursor);
                            Array.Copy(tailBuf, 0, chunk, 0, tailBuf.Length);
                        }
                        if (pos > 0)
                        {
                            var headBuf = new float[pos * channels];
                            _clip.GetData(headBuf, 0);
                            Array.Copy(headBuf, 0, chunk, tailFrames * channels, headBuf.Length);
                        }
                        _streamedFrameCursor = pos;
                        _debugDump?.RecordChunk(chunk, 0, chunk.Length, false, -1);
                        session.PushSamples(chunk, _clip.frequency, channels);
                    }
                }
                else
                {
                    var deltaFrames = pos - _streamedFrameCursor;
                    if (deltaFrames >= MinStreamingChunkFrames)
                    {
                        var chunk = new float[deltaFrames * channels];
                        _clip.GetData(chunk, _streamedFrameCursor);
                        _streamedFrameCursor = pos;
                        _debugDump?.RecordChunk(chunk, 0, chunk.Length, false, -1);
                        session.PushSamples(chunk, _clip.frequency, channels);
                    }
                }

                PollStreamingResultsOnMainThread(session);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieVoice] streaming tick error: {ex.Message}");
            }
        }

        private void PollStreamingResultsOnMainThread(IPieVoiceStreamingSession session)
        {
            if (session == null)
                return;

            try
            {
                if (_request.ContinuousMode)
                {
                    while (session.TryDequeueUtterance(out var utterance))
                    {
                        _lastPartialText = "";
                        _debugDump?.RecordContinuousUtterance(utterance, PieVoiceDebugDump.TryReadOverflowFrames(_captureSession));
                        var onUtterance = _request.OnUtterance;
                        if (onUtterance != null && utterance != null)
                        {
                            try { onUtterance(utterance); }
                            catch (Exception ex) { PieDiagnostics.Verbose($"[PieVoice] OnUtterance callback failed: {ex.Message}"); }
                        }
                    }
                }

                var partial = session.PollPartialText();
                if (!string.IsNullOrEmpty(partial) && !string.Equals(partial, _lastPartialText, StringComparison.Ordinal))
                {
                    _lastPartialText = partial;
                    _debugDump?.RecordPartial(partial);
                    var cb = _request.OnPartialText;
                    if (cb != null)
                    {
                        try { cb(partial); }
                        catch (Exception ex) { PieDiagnostics.Verbose($"[PieVoice] OnPartialText callback failed: {ex.Message}"); }
                    }
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieVoice] streaming poll error: {ex.Message}");
            }
        }

        private void PushRemainingSamples(
            IPieVoiceStreamingSession session,
            float[] fullSamples,
            int totalFrames,
            int sampleRate,
            int channels)
        {
            if (session == null || fullSamples == null || totalFrames <= _streamedFrameCursor)
                return;

            var safeChannels = Mathf.Max(1, channels);
            var startIndex = _streamedFrameCursor * safeChannels;
            var remainingCount = Math.Min(fullSamples.Length - startIndex, (totalFrames - _streamedFrameCursor) * safeChannels);
            if (remainingCount <= 0)
                return;

            var tail = new float[remainingCount];
            Array.Copy(fullSamples, startIndex, tail, 0, remainingCount);
            _streamedFrameCursor = totalFrames;
            try
            {
                session.PushSamples(tail, sampleRate, safeChannels);
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieVoice] streaming final chunk push error: {ex.Message}");
            }
        }

        private void FinishStreamingSession(
            IPieVoiceStreamingSession session,
            IPieVoiceTranscriber transcriber,
            float[] fallbackSamples,
            int channels,
            int sampleRate,
            float durationSeconds)
        {
            Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var result = await session.FinishAsync(_cancellation.Token).ConfigureAwait(false);
                    sw.Stop();
                    if (result != null)
                    {
                        if (result.DurationSeconds <= 0.0f)
                            result.DurationSeconds = durationSeconds;
                        if (string.IsNullOrEmpty(result.BackendUsed))
                            result.BackendUsed = transcriber?.Id ?? "local";
                        if (result.LatencyMs <= 0)
                            result.LatencyMs = (int)sw.ElapsedMilliseconds;
                    }

                    if (result != null && (result.Ok || result.ErrorCode == PieVoiceErrorCode.Cancelled))
                    {
                        Complete(result);
                        return;
                    }

                    if (_request.Backend == PieVoiceBackendPreference.Auto && PieVoice.HasCloudCredentials(_request))
                    {
                        PieDiagnostics.Verbose($"[PieVoice] streaming local transcribe failed ({result?.ErrorMessage}), falling back to cloud");
                        var wavBytes = PieWavEncoder.Encode(fallbackSamples, channels, sampleRate);
                        PieVoice.UploadBytes(_request, wavBytes, "audio/wav", "recording.wav", durationSeconds, _cancellation.Token, Complete);
                        return;
                    }

                    Complete(result ?? PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, "Local streaming transcription failed.", durationSeconds));
                }
                catch (OperationCanceledException)
                {
                    Complete(PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Voice recording was cancelled.", durationSeconds));
                }
                catch (Exception ex)
                {
                    if (_request.Backend == PieVoiceBackendPreference.Auto && PieVoice.HasCloudCredentials(_request))
                    {
                        PieDiagnostics.Verbose($"[PieVoice] streaming local transcribe threw ({ex.Message}), falling back to cloud");
                        var wavBytes = PieWavEncoder.Encode(fallbackSamples, channels, sampleRate);
                        PieVoice.UploadBytes(_request, wavBytes, "audio/wav", "recording.wav", durationSeconds, _cancellation.Token, Complete);
                        return;
                    }
                    Complete(PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, ex.Message, durationSeconds));
                }
                finally
                {
                    try { session.Dispose(); } catch { /* ignore */ }
                }
            });
        }

        private void CancelAndDisposeStreamingSession()
        {
            var session = Interlocked.Exchange(ref _streamingSession, null);
            _streamingTranscriber = null;
            if (session == null)
                return;
            try { session.Cancel(); } catch { /* ignore */ }
            try { session.Dispose(); } catch { /* ignore */ }
        }

        private void StopAndDisposeCaptureSession()
        {
            var capture = Interlocked.Exchange(ref _captureSession, null);
            if (capture == null)
                return;
            try { capture.Stop(); } catch { /* ignore */ }
            try { capture.Dispose(); } catch { /* ignore */ }
        }

        private void CancelOnMainThread()
        {
            if (IsCompleted)
                return;

            PieVoiceRuntimePump.Untrack(this);
            _cancellation.Cancel();
            CancelAndDisposeStreamingSession();
            if (_captureSession != null)
            {
                StopAndDisposeCaptureSession();
            }
            else if (_state == RecordingState.Recording && !string.IsNullOrEmpty(_deviceName))
            {
                try
                {
                    PieUnityMicrophone.End(_deviceName);
                }
                catch
                {
                    // Ignore platform-specific microphone teardown errors during cancel.
                }
            }

            Complete(PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Voice recording was cancelled."));
        }

        private void Complete(PieVoiceResult result)
        {
            if (Interlocked.Exchange(ref _terminal, 1) != 0)
                return;

            PieDiagnostics.Verbose($"[PieVoice] complete ok={result?.Ok} err={result?.ErrorCode} backend={result?.BackendUsed} ms={result?.LatencyMs} msg={result?.ErrorMessage}");

            var overflowFrames = PieVoiceDebugDump.TryReadOverflowFrames(_captureSession);
            var dump = Interlocked.Exchange(ref _debugDump, null);
            if (dump != null)
            {
                dump.RecordComplete(result, overflowFrames);
                dump.Dispose();
            }

            PieVoiceRuntimePump.Untrack(this);
            StopAndDisposeCaptureSession();
            CancelAndDisposeStreamingSession();
            if (result != null && result.Ok)
                _state = RecordingState.Completed;
            else if (result != null && result.ErrorCode == PieVoiceErrorCode.Cancelled)
                _state = RecordingState.Cancelled;
            else
                _state = RecordingState.Failed;

            PieVoice.Dispatch(_callback, result);
        }

        private static bool DeviceExists(string deviceName, string[] devices)
        {
            if (devices == null || devices.Length == 0)
                return false;
            for (var i = 0; i < devices.Length; i++)
            {
                if (string.Equals(devices[i], deviceName, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}
