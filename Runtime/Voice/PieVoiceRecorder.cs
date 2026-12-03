using UnityEngine;

namespace Pie
{
    internal static class PieVoiceRecorder
    {
        internal static float[] ExtractSamples(AudioClip clip, int frameCount)
        {
            if (clip == null || frameCount <= 0)
                return new float[0];

            var clampedFrames = Mathf.Clamp(frameCount, 0, clip.samples);
            var samples = new float[clampedFrames * clip.channels];
            if (samples.Length == 0)
                return samples;

            clip.GetData(samples, 0);
            return samples;
        }

        internal static bool IsSilent(float[] samples, float rmsThreshold)
        {
            return IsSilent(samples, 16000, 1, rmsThreshold);
        }

        internal static bool IsSilent(float[] samples, int sampleRate, int channels, float rmsThreshold)
        {
            var threshold = Mathf.Max(0.0f, rmsThreshold);
            if (threshold <= 0.0f)
                return false;
            var safeRate = sampleRate > 0 ? sampleRate : 16000;
            var safeChannels = channels > 0 ? channels : 1;
            // Measure peak 100ms speech-window RMS so normal PTT lead-in/lead-out silence
            // does not dilute quiet real-player utterances below the silence gate.
            var windowSamples = Mathf.Clamp((safeRate / 10) * safeChannels, 256, 16000);
            return CalculatePeakWindowRms(samples, windowSamples) < threshold;
        }

        internal static float CalculatePeakWindowRms(float[] samples, int windowSamples)
        {
            if (samples == null || samples.Length == 0)
                return 0.0f;

            var win = windowSamples > 0 ? windowSamples : 1600;
            if (samples.Length <= win)
                return CalculateRms(samples);

            var hop = win / 2;
            if (hop < 1)
                hop = 1;

            double bestSumSq = 0.0;
            var lastStart = samples.Length - win;
            for (var start = 0; start <= lastStart; start += hop)
            {
                double sumSq = 0.0;
                var end = start + win;
                for (var i = start; i < end; i++)
                {
                    var s = samples[i];
                    sumSq += s * s;
                }
                if (sumSq > bestSumSq)
                    bestSumSq = sumSq;
            }

            // Always inspect the trailing window so speech right at key-release is covered.
            if (lastStart % hop != 0)
            {
                double tailSumSq = 0.0;
                for (var i = lastStart; i < samples.Length; i++)
                {
                    var s = samples[i];
                    tailSumSq += s * s;
                }
                if (tailSumSq > bestSumSq)
                    bestSumSq = tailSumSq;
            }

            return Mathf.Sqrt((float)(bestSumSq / win));
        }

        internal static float CalculateRms(float[] samples)
        {
            if (samples == null || samples.Length == 0)
                return 0.0f;

            double sum = 0.0;
            for (var i = 0; i < samples.Length; i++)
            {
                var sample = samples[i];
                sum += sample * sample;
            }

            return Mathf.Sqrt((float)(sum / samples.Length));
        }
    }
}
