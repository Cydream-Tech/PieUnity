using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pie
{
    /// <summary>
    /// Output waveform returned by a pluggable local text-to-speech provider.
    /// </summary>
    public sealed class PieVoiceTtsResult
    {
        public bool Ok;
        public string ErrorMessage = "";
        public float[] Samples;
        public int SampleRate;
        public int Channels = 1;
        public float DurationSeconds;
        public int LatencyMs;
        public string BackendUsed = "";
        public string VoiceModel = "";

        public static PieVoiceTtsResult Success(
            float[] samples,
            int sampleRate,
            int channels,
            int latencyMs,
            string backendUsed = "",
            string voiceModel = "")
        {
            var safeRate = sampleRate > 0 ? sampleRate : 16000;
            var safeChannels = channels > 0 ? channels : 1;
            var dur = samples != null && samples.Length > 0
                ? samples.Length / (float)(safeRate * safeChannels)
                : 0.0f;
            return new PieVoiceTtsResult
            {
                Ok = true,
                Samples = samples ?? Array.Empty<float>(),
                SampleRate = safeRate,
                Channels = safeChannels,
                DurationSeconds = dur,
                LatencyMs = latencyMs,
                BackendUsed = backendUsed ?? "",
                VoiceModel = voiceModel ?? "",
            };
        }

        public static PieVoiceTtsResult Failure(string errorMessage, string backendUsed = "")
        {
            return new PieVoiceTtsResult
            {
                Ok = false,
                ErrorMessage = errorMessage ?? "Local TTS synthesis failed.",
                BackendUsed = backendUsed ?? "",
            };
        }
    }

    /// <summary>
    /// Pluggable local offline text-to-speech SPI for PieVoice.
    /// Keeps native TTS runtimes and model weights strictly isolated in external
    /// packages (e.g. com.pie.voice.local) with zero native dependencies in com.pie.agent.
    /// </summary>
    public interface IPieVoiceSynthesizer
    {
        string Id { get; }
        bool IsReady { get; }
        string StatusMessage { get; }
        int NumSpeakers { get; }
        int SampleRate { get; }

        Task<PieVoiceTtsResult> SynthesizeAsync(
            string text,
            int speakerId,
            float speed,
            CancellationToken cancellationToken);
    }
}
