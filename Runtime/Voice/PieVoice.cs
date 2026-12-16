using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Pie
{
    public static class PieVoice
    {
        internal static string ModelsConfigPathOverride;

        private static readonly object LocalTranscriberLock = new object();
        private static IPieVoiceTranscriber _localTranscriber;
        private static IPieVoiceSynthesizer _localSynthesizer;
        private static IPieVoiceAudioCapture _localAudioCapture;

        public static void RegisterLocalTranscriber(IPieVoiceTranscriber transcriber)
        {
            lock (LocalTranscriberLock)
            {
                _localTranscriber = transcriber;
            }
            PieDiagnostics.Verbose($"[PieVoice] local transcriber registered: {transcriber?.Id ?? "(null)"} ready={transcriber?.IsReady ?? false}");
        }

        public static void UnregisterLocalTranscriber(IPieVoiceTranscriber transcriber)
        {
            lock (LocalTranscriberLock)
            {
                if (transcriber == null || ReferenceEquals(_localTranscriber, transcriber))
                    _localTranscriber = null;
            }
        }

        public static IPieVoiceTranscriber ActiveLocalTranscriber
        {
            get
            {
                lock (LocalTranscriberLock)
                    return _localTranscriber;
            }
        }

        public static bool HasReadyLocalTranscriber
        {
            get
            {
                var local = ActiveLocalTranscriber;
                return local != null && local.IsReady;
            }
        }

        public static void RegisterLocalSynthesizer(IPieVoiceSynthesizer synthesizer)
        {
            lock (LocalTranscriberLock)
            {
                _localSynthesizer = synthesizer;
            }
            PieDiagnostics.Verbose($"[PieVoice] local synthesizer registered: {synthesizer?.Id ?? "(null)"} ready={synthesizer?.IsReady ?? false}");
        }

        public static void UnregisterLocalSynthesizer(IPieVoiceSynthesizer synthesizer)
        {
            lock (LocalTranscriberLock)
            {
                if (synthesizer == null || ReferenceEquals(_localSynthesizer, synthesizer))
                    _localSynthesizer = null;
            }
        }

        public static IPieVoiceSynthesizer ActiveLocalSynthesizer
        {
            get
            {
                lock (LocalTranscriberLock)
                    return _localSynthesizer;
            }
        }

        public static bool HasReadyLocalSynthesizer
        {
            get
            {
                var local = ActiveLocalSynthesizer;
                return local != null && local.IsReady;
            }
        }

        public static void RegisterLocalAudioCapture(IPieVoiceAudioCapture capture)
        {
            lock (LocalTranscriberLock)
            {
                _localAudioCapture = capture;
            }
            PieDiagnostics.Verbose($"[PieVoice] local audio capture registered: {capture?.Id ?? "(null)"} ready={capture?.IsReady ?? false}");
        }

        public static void UnregisterLocalAudioCapture(IPieVoiceAudioCapture capture)
        {
            lock (LocalTranscriberLock)
            {
                if (capture == null || ReferenceEquals(_localAudioCapture, capture))
                    _localAudioCapture = null;
            }
        }

        public static IPieVoiceAudioCapture ActiveLocalAudioCapture
        {
            get
            {
                lock (LocalTranscriberLock)
                    return _localAudioCapture;
            }
        }

        public static bool HasReadyLocalAudioCapture
        {
            get
            {
                var capture = ActiveLocalAudioCapture;
                return capture != null && capture.IsReady;
            }
        }

        internal static IPieVoiceAudioCapture ResolveLocalAudioCapture()
        {
            var capture = ActiveLocalAudioCapture;
            return capture != null && capture.IsReady ? capture : null;
        }

        internal static IPieVoiceTranscriber ResolveLocalTranscriber(PieVoiceOptions options)
        {
            if (options != null && options.Backend == PieVoiceBackendPreference.CloudOnly)
                return null;
            var local = ActiveLocalTranscriber;
            return local != null && local.IsReady ? local : null;
        }

        internal static bool HasCloudCredentials(PieVoiceOptions options)
        {
            return options != null
                && !string.IsNullOrWhiteSpace(options.VirtualKey)
                && PieVoiceHttpClient.TryNormalizeApiBaseUrl(options.ApiBaseUrl, out _, out _);
        }

        public static bool TryLoadConfiguredOptions(out PieVoiceOptions options)
        {
            options = new PieVoiceOptions();
            if (!TryReadVoiceConfig(out var config)
                || !PieVoiceHttpClient.TryNormalizeApiBaseUrl(config.apiBaseUrl, out _, out _))
                return false;
            ApplyVoiceConfig(options, config, applyEnumDefaults: true);
            return true;
        }

        public static PieVoiceRequest CreateRequest()
        {
            var request = new PieVoiceRequest();
            if (TryReadVoiceConfig(out var config))
                ApplyVoiceConfig(request, config, applyEnumDefaults: true);
            return request;
        }

        public static PieVoiceClipRequest CreateClipRequest(AudioClip clip = null)
        {
            var request = new PieVoiceClipRequest { Clip = clip };
            if (TryReadVoiceConfig(out var config))
                ApplyVoiceConfig(request, config, applyEnumDefaults: true);
            return request;
        }

        public static PieVoiceFileRequest CreateFileRequest(string filePath = "")
        {
            var request = new PieVoiceFileRequest { FilePath = filePath ?? "" };
            if (TryReadVoiceConfig(out var config))
                ApplyVoiceConfig(request, config, applyEnumDefaults: true);
            return request;
        }

        public static PieVoiceRecording BeginRecording(PieVoiceRequest request, Action<PieVoiceResult> callback)
        {
            PieVoiceRuntimePump.Ensure();
            var recording = new PieVoiceRecording(request ?? CreateRequest(), callback);
            recording.Begin();
            return recording;
        }

        public static void RequestMicrophonePermission(Action<bool> callback)
        {
            PieVoiceRuntimePump.RequestMicrophonePermission(callback);
        }

        public static void TranscribeAudioClip(PieVoiceClipRequest request, Action<PieVoiceResult> callback)
        {
            PieVoiceRuntimePump.Ensure();
            PieVoiceRuntimePump.RunOnMainThread(() => TranscribeAudioClipOnMainThread(request, callback));
        }

        public static void TranscribeFile(PieVoiceFileRequest request, Action<PieVoiceResult> callback)
        {
            TranscribeFile(request, callback, CancellationToken.None);
        }

        public static void TranscribeFile(PieVoiceFileRequest request, Action<PieVoiceResult> callback, CancellationToken cancellationToken)
        {
            PieVoiceRuntimePump.Ensure();
            var normalized = request ?? CreateFileRequest();
            if (!ValidateOptions(normalized, callback))
                return;

            if (string.IsNullOrWhiteSpace(normalized.FilePath) || !File.Exists(normalized.FilePath))
            {
                Dispatch(callback, PieVoiceResult.Failure(
                    PieVoiceErrorCode.MissingAudioSource,
                    "Audio file was not found."));
                return;
            }

            Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var audioBytes = File.ReadAllBytes(normalized.FilePath);
                    cancellationToken.ThrowIfCancellationRequested();

                    var local = ResolveLocalTranscriber(normalized);
                    if (local != null && PieWavEncoder.TryDecodePcm16(audioBytes, out var pcm, out var channels, out var sampleRate))
                    {
                        var durationSeconds = sampleRate > 0 && channels > 0
                            ? pcm.Length / (float)(channels * sampleRate)
                            : 0.0f;
                        var localResult = await local.TranscribePcmAsync(pcm, sampleRate, channels, normalized, cancellationToken).ConfigureAwait(false);
                        sw.Stop();
                        if (localResult != null)
                        {
                            if (localResult.DurationSeconds <= 0.0f)
                                localResult.DurationSeconds = durationSeconds;
                            if (string.IsNullOrEmpty(localResult.BackendUsed))
                                localResult.BackendUsed = local.Id ?? "local";
                            if (localResult.LatencyMs <= 0)
                                localResult.LatencyMs = (int)sw.ElapsedMilliseconds;
                        }
                        if (localResult != null && (localResult.Ok || localResult.ErrorCode == PieVoiceErrorCode.Cancelled))
                        {
                            Dispatch(callback, localResult);
                            return;
                        }
                        if (normalized.Backend == PieVoiceBackendPreference.LocalOnly || !HasCloudCredentials(normalized))
                        {
                            Dispatch(callback, localResult ?? PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, "Local voice transcription failed.", durationSeconds));
                            return;
                        }
                        PieDiagnostics.Verbose($"[PieVoice] local file transcribe failed ({localResult?.ErrorMessage}), falling back to cloud");
                        sw.Restart();
                    }
                    else if (normalized.Backend == PieVoiceBackendPreference.LocalOnly)
                    {
                        Dispatch(callback, PieVoiceResult.Failure(
                            PieVoiceErrorCode.InternalError,
                            local == null
                                ? BuildMissingLocalTranscriberMessage()
                                : "Local voice transcription only supports PCM16 WAV files."));
                        return;
                    }

                    var responseJson = await PieVoiceHttpClient.TranscribeAsync(
                        normalized,
                        audioBytes,
                        string.IsNullOrWhiteSpace(normalized.MimeType) ? "audio/wav" : normalized.MimeType,
                        string.IsNullOrWhiteSpace(normalized.SourceName) ? Path.GetFileName(normalized.FilePath) : normalized.SourceName,
                        cancellationToken);
                    sw.Stop();
                    var cloudResult = BuildResultFromResponse(responseJson, 0.0f);
                    if (cloudResult.Ok)
                    {
                        cloudResult.BackendUsed = "cloud";
                        cloudResult.LatencyMs = (int)sw.ElapsedMilliseconds;
                    }
                    Dispatch(callback, cloudResult);
                }
                catch (OperationCanceledException)
                {
                    Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "File transcription cancelled."));
                }
                catch (Exception ex)
                {
                    Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.UploadFailed, ex.Message));
                }
            });
        }

        internal static bool ValidateOptions(PieVoiceOptions options, Action<PieVoiceResult> callback)
        {
            if (options == null)
            {
                Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, "PieVoice options are required."));
                return false;
            }

            if (TryReadVoiceConfig(out var config))
                ApplyVoiceConfig(options, config, applyEnumDefaults: false);

            if (options.TimeoutSeconds <= 0)
                options.TimeoutSeconds = 120;

            var local = ResolveLocalTranscriber(options);
            if (options.Backend == PieVoiceBackendPreference.LocalOnly)
            {
                if (local == null)
                {
                    Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, BuildMissingLocalTranscriberMessage()));
                    return false;
                }
                if (PieVoiceHttpClient.TryNormalizeApiBaseUrl(options.ApiBaseUrl, out var optNormalizedUrl, out _))
                    options.ApiBaseUrl = optNormalizedUrl;
                return true;
            }

            if (options.Backend == PieVoiceBackendPreference.Auto && local != null)
            {
                if (PieVoiceHttpClient.TryNormalizeApiBaseUrl(options.ApiBaseUrl, out var optNormalizedUrl, out _))
                    options.ApiBaseUrl = optNormalizedUrl;
                return true;
            }

            if (!PieVoiceHttpClient.TryNormalizeApiBaseUrl(options.ApiBaseUrl, out var normalizedBaseUrl, out var urlError))
            {
                Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.MissingApiBaseUrl, urlError));
                return false;
            }
            options.ApiBaseUrl = normalizedBaseUrl;

            if (string.IsNullOrWhiteSpace(options.VirtualKey))
            {
                Dispatch(callback, PieVoiceResult.Failure(
                    PieVoiceErrorCode.MissingVirtualKey,
                    "Voice API key is required. Set VirtualKey or configure \"voice.apiKey\" / \"voice.apiKeyEnv\" in ~/.pie/models.json."));
                return false;
            }

            return true;
        }

        private static string BuildMissingLocalTranscriberMessage()
        {
            var registered = ActiveLocalTranscriber;
            if (registered == null)
                return "No local voice transcriber is registered. Install com.pie.voice.local via Unity Package Manager (https://github.com/Cydream-Tech/PieVoiceLocal.git) and run 'Pie / Voice / Setup Local Runtime & Models...' in the Unity Editor.";
            var status = string.IsNullOrWhiteSpace(registered.StatusMessage)
                ? "not ready"
                : registered.StatusMessage;
            return $"Local voice transcriber '{registered.Id}' is not ready: {status}";
        }

        internal static void Dispatch(Action<PieVoiceResult> callback, PieVoiceResult result)
        {
            if (callback == null)
                return;

            PieVoiceRuntimePump.PostToMainThread(() => callback(result ?? PieVoiceResult.Failure(
                PieVoiceErrorCode.InternalError,
                "Voice transcription returned no result.")));
        }

        private static string BuildUploadLogUrl(PieVoiceOptions options)
        {
            var baseUrl = string.IsNullOrWhiteSpace(options?.ApiBaseUrl) ? "" : options.ApiBaseUrl.Trim().TrimEnd('/');
            return string.IsNullOrEmpty(baseUrl) ? "(unconfigured)/voice/transcribe" : baseUrl + "/voice/transcribe";
        }

        internal static string ResolveModelsConfigPath()
        {
            if (!string.IsNullOrWhiteSpace(ModelsConfigPathOverride))
                return ModelsConfigPathOverride.Trim();

            var agentDir = Environment.GetEnvironmentVariable("PIE_CODING_AGENT_DIR");
            if (!string.IsNullOrWhiteSpace(agentDir))
            {
                var trimmed = agentDir.Trim();
                if (trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
                {
                    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    trimmed = trimmed.Length <= 1 ? home : Path.Combine(home, trimmed.Substring(2));
                }
                return Path.Combine(trimmed, "models.json");
            }

#if UNITY_ANDROID && !UNITY_EDITOR
            var persistentPath = Path.Combine(Application.persistentDataPath, ".pie", "models.json");
            if (File.Exists(persistentPath))
                return persistentPath;
#endif
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pie", "models.json");
        }

        private static bool TryReadVoiceConfig(out ModelsJsonVoiceConfig config)
        {
            config = null;
            try
            {
                var modelsPath = ResolveModelsConfigPath();
                if (string.IsNullOrWhiteSpace(modelsPath) || !File.Exists(modelsPath))
                    return false;
                var json = File.ReadAllText(modelsPath);
                if (string.IsNullOrWhiteSpace(json))
                    return false;
                var doc = JsonUtility.FromJson<ModelsJsonVoiceDocument>(json);
                if (doc == null || doc.voice == null)
                    return false;
                var v = doc.voice;
                var hasAny = !string.IsNullOrWhiteSpace(v.apiBaseUrl)
                    || !string.IsNullOrWhiteSpace(v.apiKey)
                    || !string.IsNullOrWhiteSpace(v.apiKeyEnv)
                    || !string.IsNullOrWhiteSpace(v.mode)
                    || !string.IsNullOrWhiteSpace(v.contextHint)
                    || !string.IsNullOrWhiteSpace(v.tone)
                    || !string.IsNullOrWhiteSpace(v.language)
                    || !string.IsNullOrWhiteSpace(v.targetLanguage)
                    || !string.IsNullOrWhiteSpace(v.preserveTerms)
                    || !string.IsNullOrWhiteSpace(v.asrModel)
                    || !string.IsNullOrWhiteSpace(v.llmModel)
                    || !string.IsNullOrWhiteSpace(v.backend)
                    || !string.IsNullOrWhiteSpace(v.localModelDir)
                    || v.timeoutSeconds > 0;
                if (!hasAny)
                    return false;
                config = v;
                return true;
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieVoice] Failed to read voice config from models.json: {ex.Message}");
                return false;
            }
        }

        private static void ApplyVoiceConfig(PieVoiceOptions options, ModelsJsonVoiceConfig config, bool applyEnumDefaults)
        {
            if (options == null || config == null)
                return;

            if (string.IsNullOrWhiteSpace(options.ApiBaseUrl) && !string.IsNullOrWhiteSpace(config.apiBaseUrl))
                options.ApiBaseUrl = config.apiBaseUrl;

            if (string.IsNullOrWhiteSpace(options.VirtualKey))
            {
                if (!string.IsNullOrWhiteSpace(config.apiKey))
                {
                    options.VirtualKey = config.apiKey.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(config.apiKeyEnv))
                {
                    var envValue = Environment.GetEnvironmentVariable(config.apiKeyEnv.Trim());
                    if (!string.IsNullOrWhiteSpace(envValue))
                        options.VirtualKey = envValue.Trim();
                }
            }

            if (applyEnumDefaults)
            {
                if (TryParseMode(config.mode, out var parsedMode))
                    options.Mode = parsedMode;
                if (TryParseContextHint(config.contextHint, out var parsedContextHint))
                    options.ContextHint = parsedContextHint;
                if (TryParseTone(config.tone, out var parsedTone))
                    options.Tone = parsedTone;
                if (TryParseBackend(config.backend, out var parsedBackend))
                    options.Backend = parsedBackend;
                if (!string.IsNullOrWhiteSpace(config.language))
                    options.Language = config.language.Trim();
                if (config.timeoutSeconds > 0)
                    options.TimeoutSeconds = config.timeoutSeconds;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(options.Language) && !string.IsNullOrWhiteSpace(config.language))
                    options.Language = config.language.Trim();
                if (options.TimeoutSeconds <= 0 && config.timeoutSeconds > 0)
                    options.TimeoutSeconds = config.timeoutSeconds;
            }

            if (string.IsNullOrWhiteSpace(options.TargetLanguage) && !string.IsNullOrWhiteSpace(config.targetLanguage))
                options.TargetLanguage = config.targetLanguage.Trim();
            if (string.IsNullOrWhiteSpace(options.PreserveTerms) && !string.IsNullOrWhiteSpace(config.preserveTerms))
                options.PreserveTerms = config.preserveTerms.Trim();
            if (string.IsNullOrWhiteSpace(options.AsrModel) && !string.IsNullOrWhiteSpace(config.asrModel))
                options.AsrModel = config.asrModel.Trim();
            if (string.IsNullOrWhiteSpace(options.LlmModel) && !string.IsNullOrWhiteSpace(config.llmModel))
                options.LlmModel = config.llmModel.Trim();
            if (string.IsNullOrWhiteSpace(options.LocalModelDir) && !string.IsNullOrWhiteSpace(config.localModelDir))
                options.LocalModelDir = config.localModelDir.Trim();
        }

        private static bool TryParseMode(string value, out PieVoiceMode mode)
        {
            mode = PieVoiceMode.Structure;
            if (string.IsNullOrWhiteSpace(value)) return false;
            switch (value.Trim().ToLowerInvariant())
            {
                case "clean": mode = PieVoiceMode.Clean; return true;
                case "structure": mode = PieVoiceMode.Structure; return true;
                case "compose": mode = PieVoiceMode.Compose; return true;
                case "raw": mode = PieVoiceMode.Raw; return true;
                default: return false;
            }
        }

        private static bool TryParseBackend(string value, out PieVoiceBackendPreference backend)
        {
            backend = PieVoiceBackendPreference.Auto;
            if (string.IsNullOrWhiteSpace(value)) return false;
            switch (value.Trim().ToLowerInvariant())
            {
                case "auto": backend = PieVoiceBackendPreference.Auto; return true;
                case "local":
                case "local_only":
                case "localonly":
                    backend = PieVoiceBackendPreference.LocalOnly; return true;
                case "cloud":
                case "cloud_only":
                case "cloudonly":
                    backend = PieVoiceBackendPreference.CloudOnly; return true;
                default: return false;
            }
        }

        private static bool TryParseContextHint(string value, out PieVoiceContextHint hint)
        {
            hint = PieVoiceContextHint.Task;
            if (string.IsNullOrWhiteSpace(value)) return false;
            switch (value.Trim().ToLowerInvariant())
            {
                case "chat": hint = PieVoiceContextHint.Chat; return true;
                case "email": hint = PieVoiceContextHint.Email; return true;
                case "support": hint = PieVoiceContextHint.Support; return true;
                case "note": hint = PieVoiceContextHint.Note; return true;
                case "task": hint = PieVoiceContextHint.Task; return true;
                case "code": hint = PieVoiceContextHint.Code; return true;
                case "social": hint = PieVoiceContextHint.Social; return true;
                default: return false;
            }
        }

        private static bool TryParseTone(string value, out PieVoiceTone tone)
        {
            tone = PieVoiceTone.Concise;
            if (string.IsNullOrWhiteSpace(value)) return false;
            switch (value.Trim().ToLowerInvariant())
            {
                case "neutral": tone = PieVoiceTone.Neutral; return true;
                case "casual": tone = PieVoiceTone.Casual; return true;
                case "formal": tone = PieVoiceTone.Formal; return true;
                case "polite": tone = PieVoiceTone.Polite; return true;
                case "concise": tone = PieVoiceTone.Concise; return true;
                default: return false;
            }
        }

        [Serializable]
        private sealed class ModelsJsonVoiceDocument
        {
            public ModelsJsonVoiceConfig voice;
        }

        [Serializable]
        private sealed class ModelsJsonVoiceConfig
        {
            public string apiBaseUrl;
            public string apiKey;
            public string apiKeyEnv;
            public string mode;
            public string contextHint;
            public string tone;
            public string language;
            public string targetLanguage;
            public string preserveTerms;
            public string asrModel;
            public string llmModel;
            public string backend;
            public string localModelDir;
            public int timeoutSeconds;
        }

        internal static PieVoiceResult BuildResultFromResponse(string responseJson, float durationSeconds)
        {
            try
            {
                var payload = JsonUtility.FromJson<PieVoiceTranscribePayload>(responseJson ?? "{}");
                if (payload == null)
                    return PieVoiceResult.Failure(PieVoiceErrorCode.InvalidResponse, "Voice transcription returned an empty response.", durationSeconds);

                return PieVoiceResult.Success(
                    payload.rawText,
                    payload.polishedText,
                    payload.warning,
                    payload.asrModel,
                    payload.llmModel,
                    payload.mode,
                    payload.contextHint,
                    payload.tone,
                    payload.targetLanguage,
                    durationSeconds);
            }
            catch (Exception ex)
            {
                return PieVoiceResult.Failure(PieVoiceErrorCode.InvalidResponse, $"Invalid voice transcription response: {ex.Message}", durationSeconds);
            }
        }

        private static void TranscribeAudioClipOnMainThread(PieVoiceClipRequest request, Action<PieVoiceResult> callback)
        {
            var normalized = request ?? CreateClipRequest();
            if (!ValidateOptions(normalized, callback))
                return;

            var clip = normalized.Clip;
            if (clip == null)
            {
                Dispatch(callback, PieVoiceResult.Failure(
                    PieVoiceErrorCode.MissingAudioSource,
                    "AudioClip is required."));
                return;
            }

            var durationSeconds = clip.length;
            if (normalized.MinDurationSeconds > 0.0f && durationSeconds < normalized.MinDurationSeconds)
            {
                Dispatch(callback, PieVoiceResult.Failure(
                    PieVoiceErrorCode.RecordingTooShort,
                    "AudioClip is shorter than the configured minimum duration.",
                    durationSeconds));
                return;
            }

            var samples = PieVoiceRecorder.ExtractSamples(clip, clip.samples);
            if (normalized.EnableSilenceGate && PieVoiceRecorder.IsSilent(samples, normalized.SilenceRmsThreshold))
            {
                Dispatch(callback, PieVoiceResult.Failure(
                    PieVoiceErrorCode.SilentAudio,
                    "AudioClip is silent.",
                    durationSeconds));
                return;
            }

            TranscribePcm(normalized, samples, clip.channels, clip.frequency, normalized.SourceName, durationSeconds, CancellationToken.None, callback);
        }

        internal static void TranscribePcm(
            PieVoiceOptions options,
            float[] samples,
            int channels,
            int sampleRate,
            string sourceName,
            float durationSeconds,
            CancellationToken cancellationToken,
            Action<PieVoiceResult> callback)
        {
            var local = ResolveLocalTranscriber(options);
            if (local == null)
            {
                if (options != null && options.Backend == PieVoiceBackendPreference.LocalOnly)
                {
                    Dispatch(callback, PieVoiceResult.Failure(
                        PieVoiceErrorCode.InternalError,
                        BuildMissingLocalTranscriberMessage(),
                        durationSeconds));
                    return;
                }
                var wavBytes = PieWavEncoder.Encode(samples, channels, sampleRate);
                UploadBytes(options, wavBytes, "audio/wav", sourceName, durationSeconds, cancellationToken, callback);
                return;
            }

            PieDiagnostics.Verbose($"[PieVoice] local pcm transcribe start ({samples?.Length ?? 0} samples, {durationSeconds:F1}s) -> {local.Id}");
            Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var localResult = await local.TranscribePcmAsync(samples, sampleRate, channels, options, cancellationToken).ConfigureAwait(false);
                    sw.Stop();
                    if (localResult != null)
                    {
                        if (localResult.DurationSeconds <= 0.0f)
                            localResult.DurationSeconds = durationSeconds;
                        if (string.IsNullOrEmpty(localResult.BackendUsed))
                            localResult.BackendUsed = local.Id ?? "local";
                        if (localResult.LatencyMs <= 0)
                            localResult.LatencyMs = (int)sw.ElapsedMilliseconds;
                    }
                    if (localResult != null && (localResult.Ok || localResult.ErrorCode == PieVoiceErrorCode.Cancelled))
                    {
                        Dispatch(callback, localResult);
                        return;
                    }
                    if (options.Backend == PieVoiceBackendPreference.LocalOnly || !HasCloudCredentials(options))
                    {
                        Dispatch(callback, localResult ?? PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, "Local voice transcription failed.", durationSeconds));
                        return;
                    }
                    PieDiagnostics.Verbose($"[PieVoice] local pcm transcribe failed ({localResult?.ErrorMessage}), falling back to cloud");
                    var wavBytes = PieWavEncoder.Encode(samples, channels, sampleRate);
                    UploadBytes(options, wavBytes, "audio/wav", sourceName, durationSeconds, cancellationToken, callback);
                }
                catch (OperationCanceledException)
                {
                    Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Voice transcription was cancelled.", durationSeconds));
                }
                catch (Exception ex)
                {
                    if (options.Backend == PieVoiceBackendPreference.Auto && HasCloudCredentials(options))
                    {
                        PieDiagnostics.Verbose($"[PieVoice] local pcm transcribe threw ({ex.Message}), falling back to cloud");
                        var wavBytes = PieWavEncoder.Encode(samples, channels, sampleRate);
                        UploadBytes(options, wavBytes, "audio/wav", sourceName, durationSeconds, cancellationToken, callback);
                        return;
                    }
                    Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, ex.Message, durationSeconds));
                }
            });
        }

        internal static void UploadBytes(
            PieVoiceOptions options,
            byte[] audioBytes,
            string mimeType,
            string sourceName,
            float durationSeconds,
            CancellationToken cancellationToken,
            Action<PieVoiceResult> callback)
        {
            PieDiagnostics.Verbose($"[PieVoice] upload start {audioBytes?.Length ?? 0} bytes -> {BuildUploadLogUrl(options)}");
            Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var responseJson = await PieVoiceHttpClient.TranscribeAsync(
                        options,
                        audioBytes,
                        mimeType,
                        sourceName,
                        cancellationToken);
                    sw.Stop();
                    var result = BuildResultFromResponse(responseJson, durationSeconds);
                    if (result.Ok)
                    {
                        result.BackendUsed = "cloud";
                        result.LatencyMs = (int)sw.ElapsedMilliseconds;
                    }
                    Dispatch(callback, result);
                }
                catch (OperationCanceledException)
                {
                    var cancelledByCaller = cancellationToken.IsCancellationRequested;
                    Dispatch(callback, PieVoiceResult.Failure(
                        cancelledByCaller ? PieVoiceErrorCode.Cancelled : PieVoiceErrorCode.UploadFailed,
                        cancelledByCaller ? "Voice transcription was cancelled." : "Voice transcription timed out.",
                        durationSeconds));
                }
                catch (Exception ex)
                {
                    Dispatch(callback, PieVoiceResult.Failure(PieVoiceErrorCode.UploadFailed, ex.Message, durationSeconds));
                }
            });
        }

        [Serializable]
        private sealed class PieVoiceTranscribePayload
        {
            public string rawText;
            public string polishedText;
            public string asrModel;
            public string llmModel;
            public string mode;
            public string contextHint;
            public string tone;
            public string targetLanguage;
            public string warning;
        }
    }
}
