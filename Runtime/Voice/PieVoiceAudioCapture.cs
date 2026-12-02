using System;

namespace Pie
{
    /// <summary>
    /// Active microphone capture session produced by an <see cref="IPieVoiceAudioCapture"/> provider.
    /// Audio arrives from an OS-native capture callback into a lock-free ring buffer;
    /// <see cref="ReadSamples"/> drains interleaved float PCM (-1..1) without blocking.
    /// </summary>
    public interface IPieVoiceAudioCaptureSession : IDisposable
    {
        /// <summary>Actual PCM sample rate in Hz (e.g. 16000).</summary>
        int SampleRate { get; }

        /// <summary>Actual channel count (typically 1 for mono voice capture).</summary>
        int Channels { get; }

        /// <summary>Resolved OS capture device name (empty if unavailable).</summary>
        string DeviceName { get; }

        /// <summary>
        /// Non-blocking drain of newly captured float PCM samples (-1..1) into <paramref name="destination"/>.
        /// Returns the number of float samples written (0 when no audio is currently available).
        /// </summary>
        int ReadSamples(float[] destination, int offset, int maxSamples);

        /// <summary>
        /// Stop hardware capture while keeping already-buffered tail samples readable via <see cref="ReadSamples"/>
        /// until <see cref="IDisposable.Dispose"/> is called.
        /// </summary>
        void Stop();
    }

    /// <summary>
    /// Pluggable cross-platform audio capture SPI for PieVoice (e.g. miniaudio CoreAudio/WASAPI/ALSA/AAudio).
    /// Keeps native capture plugins strictly isolated in external packages (e.g. com.pie.voice.local)
    /// with zero native dependencies in com.pie.agent. When no ready provider is registered,
    /// PieVoice transparently falls back to UnityEngine.Microphone.
    /// </summary>
    public interface IPieVoiceAudioCapture
    {
        /// <summary>Stable provider identifier (e.g. "local:miniaudio").</summary>
        string Id { get; }

        /// <summary>True only when the underlying native capture backend is loaded and usable.</summary>
        bool IsReady { get; }

        /// <summary>Human-readable status or diagnostic reason when IsReady is false.</summary>
        string StatusMessage { get; }

        /// <summary>Enumerate available OS capture device names (OS default device first when available).</summary>
        string[] ListDevices();

        /// <summary>
        /// Start capturing PCM audio from <paramref name="deviceName"/> (null/empty for OS default).
        /// Returns null and sets <paramref name="error"/> if capture could not be started.
        /// </summary>
        IPieVoiceAudioCaptureSession StartCapture(
            string deviceName,
            int requestedSampleRate,
            int requestedChannels,
            out string error);
    }
}
