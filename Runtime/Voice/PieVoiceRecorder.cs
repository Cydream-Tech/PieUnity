using System;
using System.Reflection;
using System.Runtime.ExceptionServices;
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

    /// <summary>
    /// Reflection bridge for UnityEngine.Microphone so Pie.Runtime carries no static IL
    /// dependency on UnityEngine.Microphone (which otherwise makes Unity's macOS/iOS
    /// ExtractUsedFeatures fail Player builds when Microphone Usage Description is empty,
    /// even for games that never use PieVoice).
    /// </summary>
    internal static class PieUnityMicrophone
    {
        private static readonly object ResolveLock = new object();
        private static volatile bool _resolved;
        private static Type _microphoneType;
        private static PropertyInfo _devicesProperty;
        private static FieldInfo _devicesField;
        private static MethodInfo _isRecordingMethod;
        private static MethodInfo _getPositionMethod;
        private static MethodInfo _startMethod;
        private static MethodInfo _endMethod;

        private static void EnsureResolved()
        {
            if (_resolved)
                return;

            lock (ResolveLock)
            {
                if (_resolved)
                    return;

                var type = Type.GetType("UnityEngine.Microphone, UnityEngine.AudioModule", throwOnError: false)
                    ?? Type.GetType("UnityEngine.Microphone", throwOnError: false);
                if (type == null)
                {
                    var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                    for (var i = 0; i < assemblies.Length; i++)
                    {
                        try
                        {
                            type = assemblies[i].GetType("UnityEngine.Microphone", throwOnError: false);
                            if (type != null)
                                break;
                        }
                        catch
                        {
                            // Ignore dynamic/reflection-only assemblies.
                        }
                    }
                }

                BindTypeLocked(type);
                _resolved = true;
            }
        }

        internal static void OverrideTypeForTesting(Type type)
        {
            lock (ResolveLock)
            {
                BindTypeLocked(type);
                _resolved = true;
            }
        }

        internal static void ResetForTesting()
        {
            lock (ResolveLock)
            {
                BindTypeLocked(null);
                _resolved = false;
            }
        }

        private static void BindTypeLocked(Type type)
        {
            _microphoneType = null;
            _devicesProperty = null;
            _devicesField = null;
            _isRecordingMethod = null;
            _getPositionMethod = null;
            _startMethod = null;
            _endMethod = null;

            if (type == null)
                return;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            var devicesProperty = type.GetProperty("devices", flags);
            var devicesField = devicesProperty == null ? type.GetField("devices", flags) : null;
            var isRecordingMethod = type.GetMethod("IsRecording", flags, null, new[] { typeof(string) }, null);
            var getPositionMethod = type.GetMethod("GetPosition", flags, null, new[] { typeof(string) }, null);
            var startMethod = type.GetMethod("Start", flags, null, new[] { typeof(string), typeof(bool), typeof(int), typeof(int) }, null);
            var endMethod = type.GetMethod("End", flags, null, new[] { typeof(string) }, null);

            // Require the complete Microphone contract so a partially stripped IL2CPP type
            // never reports IsAvailable=true while silently failing Devices/GetPosition.
            if ((devicesProperty == null && devicesField == null)
                || isRecordingMethod == null
                || getPositionMethod == null
                || startMethod == null
                || endMethod == null)
            {
                return;
            }

            _devicesProperty = devicesProperty;
            _devicesField = devicesField;
            _isRecordingMethod = isRecordingMethod;
            _getPositionMethod = getPositionMethod;
            _startMethod = startMethod;
            _endMethod = endMethod;
            _microphoneType = type;
        }

        internal static bool IsAvailable
        {
            get
            {
                EnsureResolved();
                return _microphoneType != null;
            }
        }

        internal static string[] Devices
        {
            get
            {
                EnsureResolved();
                if (_microphoneType == null)
                    return Array.Empty<string>();

                try
                {
                    var value = _devicesProperty != null
                        ? _devicesProperty.GetValue(null)
                        : _devicesField != null
                            ? _devicesField.GetValue(null)
                            : null;
                    return value as string[] ?? Array.Empty<string>();
                }
                catch (Exception ex)
                {
                    PieDiagnostics.Verbose($"[PieVoice] UnityEngine.Microphone.devices failed: {ex.Message}");
                    return Array.Empty<string>();
                }
            }
        }

        internal static bool IsRecording(string deviceName)
        {
            EnsureResolved();
            if (_microphoneType == null || _isRecordingMethod == null)
                return false;

            try
            {
                return _isRecordingMethod.Invoke(null, new object[] { deviceName }) is bool recording && recording;
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieVoice] UnityEngine.Microphone.IsRecording failed: {ex.Message}");
                return false;
            }
        }

        internal static int GetPosition(string deviceName)
        {
            EnsureResolved();
            if (_microphoneType == null || _getPositionMethod == null)
                return 0;

            try
            {
                return _getPositionMethod.Invoke(null, new object[] { deviceName }) is int pos ? pos : 0;
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieVoice] UnityEngine.Microphone.GetPosition failed: {ex.Message}");
                return 0;
            }
        }

        internal static AudioClip Start(string deviceName, bool loop, int lengthSec, int frequency)
        {
            EnsureResolved();
            if (_microphoneType == null || _startMethod == null)
                throw new InvalidOperationException("UnityEngine.Microphone is unavailable in this build.");

            try
            {
                return _startMethod.Invoke(null, new object[] { deviceName, loop, lengthSec, frequency }) as AudioClip;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        internal static void End(string deviceName)
        {
            EnsureResolved();
            if (_microphoneType == null || _endMethod == null)
                return;

            try
            {
                _endMethod.Invoke(null, new object[] { deviceName });
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
