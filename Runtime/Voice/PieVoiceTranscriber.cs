using System;
using System.Threading;
using System.Threading.Tasks;

namespace Pie
{
    public enum PieVoiceBackendPreference
    {
        Auto,
        LocalOnly,
        CloudOnly,
    }

    /// <summary>
    /// Streaming local ASR session fed incrementally from Unity's microphone clip while
    /// the user is speaking. Implementations must process audio off the Unity main thread
    /// and never block PushSamples or PollPartialText.
    /// </summary>
    public interface IPieVoiceStreamingSession : IDisposable
    {
        /// <summary>Enqueue newly recorded PCM samples (interleaved float -1..1). Must be non-blocking.</summary>
        void PushSamples(float[] samples, int sampleRate, int channels);

        /// <summary>Return the latest partial transcript text if available (empty when unchanged or unavailable).</summary>
        string PollPartialText();

        /// <summary>
        /// In continuous/hands-free mode, drains the next completed utterance produced by
        /// endpoint detection (non-blocking). Returns false when no utterance is ready.
        /// </summary>
        bool TryDequeueUtterance(out PieVoiceResult utterance);

        /// <summary>
        /// Discard in-progress decoder state for the current utterance (used for echo gating
        /// during TTS playback in continuous/hands-free mode). Must be non-blocking.
        /// </summary>
        void ResetUtterance();

        /// <summary>Signal end-of-speech and await the final transcript result.</summary>
        Task<PieVoiceResult> FinishAsync(CancellationToken cancellationToken);

        /// <summary>Abort the in-flight streaming session immediately.</summary>
        void Cancel();
    }

    /// <summary>
    /// Pluggable local speech-to-text provider SPI for PieVoice.
    /// Keeps heavy native ASR runtimes and model weights strictly isolated in external
    /// packages (e.g. com.pie.voice.local) with zero native dependencies in com.pie.agent.
    /// </summary>
    public interface IPieVoiceTranscriber
    {
        /// <summary>Stable provider identifier reported on PieVoiceResult.BackendUsed (e.g. "local:sherpa-onnx").</summary>
        string Id { get; }

        /// <summary>True only when native libraries and model assets are loaded and ready for inference.</summary>
        bool IsReady { get; }

        /// <summary>Optional diagnostic reason when IsReady is false.</summary>
        string StatusMessage { get; }

        /// <summary>True when CreateStreamingSession returns a live incremental session.</summary>
        bool SupportsStreaming { get; }

        /// <summary>Create a streaming session for live microphone capture, or null to fall back to batch PCM.</summary>
        IPieVoiceStreamingSession CreateStreamingSession(PieVoiceOptions options);

        /// <summary>Transcribe a complete PCM float buffer (-1..1) on a background worker.</summary>
        Task<PieVoiceResult> TranscribePcmAsync(
            float[] samples,
            int sampleRate,
            int channels,
            PieVoiceOptions options,
            CancellationToken cancellationToken);
    }
}
