using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace Pie
{
    /// <summary>
    /// Opt-in raw audio + telemetry dumper for diagnosing long-session voice capture
    /// and ASR drift. Completely inactive (zero allocations, zero disk I/O) unless
    /// PIE_VOICE_DUMP_DIR is set or ~/.pie/voice-dump-dir.txt points to a directory.
    /// </summary>
    internal sealed class PieVoiceDebugDump : IDisposable
    {
        private const int ContinuousRingSeconds = 15;
        private const double ChunkStatsIntervalSeconds = 2.0;

        private static readonly Stopwatch ProcessClock = Stopwatch.StartNew();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly object TraceLock = new object();
        private static readonly object RunDirLock = new object();
        private static string _cachedBaseDir;
        private static string _cachedRunDir;
        private static int _sessionCounter;
        private static int _utteranceCounter;

        private readonly object _gate = new object();
        private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
        private readonly string _runDir;
        private readonly int _sessionSeq;
        private readonly bool _continuous;
        private readonly string _captureBackend;
        private readonly string _deviceName;
        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly string _asrBackend;

        private FileStream _continuousWavStream;
        private string _continuousWavName = "";
        private long _continuousWavDataBytes;
        private float[] _ring;
        private int _ringWrite;
        private int _ringFilled;

        private long _chunkCount;
        private long _totalSamples;
        private long _discardedSamples;
        private int _minChunk = int.MaxValue;
        private int _maxChunk;

        private double _windowStartSec;
        private long _windowChunks;
        private long _windowSamples;
        private double _windowSumSq;
        private double _windowSum;
        private float _windowPeak;
        private long _windowZeroCount;
        private long _windowClippedCount;

        private int _partialCount;
        private double _firstPartialSec = -1;
        private string _lastPartial = "";

        private string _pttWavName = "";
        private AudioStats _pttStats;
        private bool _hasPttStats;
        private bool _completed;
        private bool _disposed;

        private struct AudioStats
        {
            public int Samples;
            public float Rms;
            public float RmsDb;
            public float Peak;
            public float PeakDb;
            public float DcOffset;
            public float ZeroPct;
            public int Clipped;
        }

        private PieVoiceDebugDump(
            string runDir,
            int sessionSeq,
            bool continuous,
            string captureBackend,
            string deviceName,
            int sampleRate,
            int channels,
            string asrBackend)
        {
            _runDir = runDir;
            _sessionSeq = sessionSeq;
            _continuous = continuous;
            _captureBackend = captureBackend ?? "";
            _deviceName = deviceName ?? "";
            _sampleRate = Math.Max(8000, sampleRate);
            _channels = Math.Max(1, channels);
            _asrBackend = asrBackend ?? "";

            if (_continuous)
            {
                _ring = new float[_sampleRate * _channels * ContinuousRingSeconds];
                OpenContinuousWav();
            }

            WriteEvent("session_start",
                "\"continuous\":" + (_continuous ? "true" : "false")
                + ",\"captureBackend\":" + Quote(_captureBackend)
                + ",\"deviceName\":" + Quote(_deviceName)
                + ",\"sampleRate\":" + _sampleRate
                + ",\"channels\":" + _channels
                + ",\"asrBackend\":" + Quote(_asrBackend)
                + (!string.IsNullOrEmpty(_continuousWavName) ? ",\"sessionWav\":" + Quote(_continuousWavName) : ""));
        }

        internal static PieVoiceDebugDump TryCreate(
            bool continuous,
            string captureBackend,
            string deviceName,
            int sampleRate,
            int channels,
            string asrBackend)
        {
            var baseDir = ResolveDumpBaseDir();
            if (string.IsNullOrEmpty(baseDir))
                return null;

            try
            {
                string runDir;
                lock (RunDirLock)
                {
                    if (!string.Equals(_cachedBaseDir, baseDir, StringComparison.Ordinal) || string.IsNullOrEmpty(_cachedRunDir))
                    {
                        _cachedBaseDir = baseDir;
                        _cachedRunDir = Path.Combine(baseDir, "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
                    }
                    Directory.CreateDirectory(_cachedRunDir);
                    runDir = _cachedRunDir;
                }

                var seq = Interlocked.Increment(ref _sessionCounter);
                return new PieVoiceDebugDump(runDir, seq, continuous, captureBackend, deviceName, sampleRate, channels, asrBackend);
            }
            catch
            {
                return null;
            }
        }

        internal static long TryReadOverflowFrames(IPieVoiceAudioCaptureSession session)
        {
            if (session == null)
                return -1;
            try
            {
                var prop = session.GetType().GetProperty("OverflowFrames", BindingFlags.Public | BindingFlags.Instance);
                if (prop == null)
                    return -1;
                var val = prop.GetValue(session, null);
                return val != null ? Convert.ToInt64(val, CultureInfo.InvariantCulture) : -1;
            }
            catch
            {
                return -1;
            }
        }

        internal void RecordChunk(float[] buffer, int offset, int count, bool discarded, long overflowFrames)
        {
            if (buffer == null || count <= 0)
                return;

            lock (_gate)
            {
                if (_disposed)
                    return;

                if (discarded)
                {
                    _discardedSamples += count;
                    return;
                }

                _chunkCount++;
                _totalSamples += count;
                if (count < _minChunk) _minChunk = count;
                if (count > _maxChunk) _maxChunk = count;

                var end = Math.Min(buffer.Length, offset + count);
                for (var i = offset; i < end; i++)
                {
                    var s = buffer[i];
                    var abs = Math.Abs(s);
                    _windowSumSq += (double)s * s;
                    _windowSum += s;
                    if (abs > _windowPeak) _windowPeak = abs;
                    if (abs < 1e-6f) _windowZeroCount++;
                    if (abs >= 0.999f) _windowClippedCount++;
                }
                _windowChunks++;
                _windowSamples += (end - offset);

                if (_continuous)
                {
                    AppendToRing(buffer, offset, end - offset);
                    AppendToContinuousWav(buffer, offset, end - offset);
                    var nowSec = _sessionClock.Elapsed.TotalSeconds;
                    if (nowSec - _windowStartSec >= ChunkStatsIntervalSeconds)
                    {
                        FlushWindowStatsLocked(nowSec, overflowFrames);
                    }
                }
            }
        }

        internal void RecordPauseChanged(bool paused, long overflowFrames)
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                if (paused && _continuous && _windowSamples > 0)
                {
                    FlushWindowStatsLocked(_sessionClock.Elapsed.TotalSeconds, overflowFrames);
                }
                WriteEvent(paused ? "pause_tts" : "resume_tts",
                    "\"streamedSec\":" + F3(_totalSamples / (double)(_sampleRate * _channels))
                    + ",\"discardedSec\":" + F3(_discardedSamples / (double)(_sampleRate * _channels))
                    + ",\"overflowFrames\":" + overflowFrames);
            }
        }

        internal void RecordPartial(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _partialCount++;
                if (_firstPartialSec < 0)
                    _firstPartialSec = _sessionClock.Elapsed.TotalSeconds;
                _lastPartial = text;
            }
        }

        internal void RecordContinuousUtterance(PieVoiceResult result, long overflowFrames)
        {
            lock (_gate)
            {
                if (_disposed || result == null)
                    return;

                var uttSeq = Interlocked.Increment(ref _utteranceCounter);
                var wavName = string.Format(CultureInfo.InvariantCulture, "utt-{0:D4}-s{1:D3}-continuous.wav", uttSeq, _sessionSeq);
                var wantedSec = Math.Min(ContinuousRingSeconds, Math.Max(2.0, result.DurationSeconds + 1.2));
                var slice = CopyRecentRing((int)Math.Round(wantedSec * _sampleRate * _channels));
                var stats = ComputeStats(slice);
                WriteWavFile(wavName, slice);
                FlushContinuousWavHeaderLocked();

                WriteEvent("utterance",
                    "\"uttSeq\":" + uttSeq
                    + ",\"wavFile\":" + Quote(wavName)
                    + ",\"ok\":" + (result.Ok ? "true" : "false")
                    + ",\"rawText\":" + Quote(result.RawText)
                    + ",\"backendUsed\":" + Quote(result.BackendUsed)
                    + ",\"latencyMs\":" + result.LatencyMs
                    + ",\"durationSec\":" + F3(result.DurationSeconds)
                    + ",\"overflowFrames\":" + overflowFrames
                    + ",\"partialCount\":" + _partialCount
                    + "," + FormatStatsJson(stats));

                _partialCount = 0;
                _firstPartialSec = -1;
                _lastPartial = "";
            }
        }

        internal void RecordPttAudio(float[] samples, int channels, int sampleRate, float durationSeconds, long overflowFrames)
        {
            lock (_gate)
            {
                if (_disposed || _hasPttStats)
                    return;

                var uttSeq = Interlocked.Increment(ref _utteranceCounter);
                _pttWavName = string.Format(CultureInfo.InvariantCulture, "utt-{0:D4}-s{1:D3}-ptt.wav", uttSeq, _sessionSeq);
                _pttStats = ComputeStats(samples);
                _hasPttStats = true;

                if (samples != null && samples.Length > 0)
                {
                    try
                    {
                        var wav = PieWavEncoder.Encode(samples, Math.Max(1, channels), Math.Max(8000, sampleRate));
                        File.WriteAllBytes(Path.Combine(_runDir, _pttWavName), wav);
                    }
                    catch { /* best-effort */ }
                }

                WriteEvent("ptt_audio",
                    "\"uttSeq\":" + uttSeq
                    + ",\"wavFile\":" + Quote(_pttWavName)
                    + ",\"durationSec\":" + F3(durationSeconds)
                    + ",\"chunks\":" + _chunkCount
                    + ",\"minChunk\":" + (_minChunk == int.MaxValue ? 0 : _minChunk)
                    + ",\"maxChunk\":" + _maxChunk
                    + ",\"streamedSamples\":" + _totalSamples
                    + ",\"overflowFrames\":" + overflowFrames
                    + "," + FormatStatsJson(_pttStats));
            }
        }

        internal void RecordComplete(PieVoiceResult result, long overflowFrames)
        {
            lock (_gate)
            {
                if (_disposed || _completed)
                    return;
                _completed = true;

                if (_continuous && _windowSamples > 0)
                    FlushWindowStatsLocked(_sessionClock.Elapsed.TotalSeconds, overflowFrames);

                var sb = new StringBuilder(384);
                sb.Append("\"ok\":").Append(result != null && result.Ok ? "true" : "false");
                sb.Append(",\"errorCode\":").Append(Quote(result != null ? result.ErrorCode.ToString() : ""));
                sb.Append(",\"errorMessage\":").Append(Quote(result != null ? result.ErrorMessage : ""));
                sb.Append(",\"rawText\":").Append(Quote(result != null ? result.RawText : ""));
                sb.Append(",\"backendUsed\":").Append(Quote(result != null ? result.BackendUsed : ""));
                sb.Append(",\"latencyMs\":").Append(result != null ? result.LatencyMs : 0);
                sb.Append(",\"durationSec\":").Append(F3(result != null ? result.DurationSeconds : 0));
                sb.Append(",\"chunks\":").Append(_chunkCount);
                sb.Append(",\"minChunk\":").Append(_minChunk == int.MaxValue ? 0 : _minChunk);
                sb.Append(",\"maxChunk\":").Append(_maxChunk);
                sb.Append(",\"streamedSamples\":").Append(_totalSamples);
                sb.Append(",\"discardedSamples\":").Append(_discardedSamples);
                sb.Append(",\"overflowFrames\":").Append(overflowFrames);
                sb.Append(",\"partialCount\":").Append(_partialCount);
                sb.Append(",\"firstPartialSec\":").Append(F3(_firstPartialSec));
                sb.Append(",\"lastPartial\":").Append(Quote(_lastPartial));
                if (!string.IsNullOrEmpty(_pttWavName))
                    sb.Append(",\"wavFile\":").Append(Quote(_pttWavName));
                if (!string.IsNullOrEmpty(_continuousWavName))
                    sb.Append(",\"sessionWav\":").Append(Quote(_continuousWavName));
                if (_hasPttStats)
                    sb.Append(',').Append(FormatStatsJson(_pttStats));

                WriteEvent("complete", sb.ToString());
                CloseContinuousWavLocked();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                CloseContinuousWavLocked();
            }
        }

        private void FlushWindowStatsLocked(double nowSec, long overflowFrames)
        {
            var dt = Math.Max(0.001, nowSec - _windowStartSec);
            var n = _windowSamples;
            var rms = n > 0 ? (float)Math.Sqrt(_windowSumSq / n) : 0f;
            var dc = n > 0 ? (float)(_windowSum / n) : 0f;
            var zeroPct = n > 0 ? (float)(100.0 * _windowZeroCount / n) : 0f;
            var effRate = n / (_channels * dt);

            WriteEvent("chunk_stats",
                "\"windowSec\":" + F3(dt)
                + ",\"windowChunks\":" + _windowChunks
                + ",\"windowSamples\":" + n
                + ",\"effectiveSampleRate\":" + F1(effRate)
                + ",\"rms\":" + F5(rms)
                + ",\"rmsDb\":" + F1(ToDb(rms))
                + ",\"peak\":" + F5(_windowPeak)
                + ",\"peakDb\":" + F1(ToDb(_windowPeak))
                + ",\"dcOffset\":" + F5(dc)
                + ",\"zeroPct\":" + F1(zeroPct)
                + ",\"clipped\":" + _windowClippedCount
                + ",\"overflowFrames\":" + overflowFrames);

            FlushContinuousWavHeaderLocked();
            _windowStartSec = nowSec;
            _windowChunks = 0;
            _windowSamples = 0;
            _windowSumSq = 0;
            _windowSum = 0;
            _windowPeak = 0;
            _windowZeroCount = 0;
            _windowClippedCount = 0;
        }

        private void AppendToRing(float[] src, int offset, int count)
        {
            if (_ring == null || _ring.Length == 0 || count <= 0)
                return;
            var len = _ring.Length;
            if (count >= len)
            {
                Array.Copy(src, offset + count - len, _ring, 0, len);
                _ringWrite = 0;
                _ringFilled = len;
                return;
            }
            var first = Math.Min(count, len - _ringWrite);
            Array.Copy(src, offset, _ring, _ringWrite, first);
            var rem = count - first;
            if (rem > 0)
                Array.Copy(src, offset + first, _ring, 0, rem);
            _ringWrite = (_ringWrite + count) % len;
            _ringFilled = Math.Min(len, _ringFilled + count);
        }

        private float[] CopyRecentRing(int maxSamples)
        {
            if (_ring == null || _ringFilled <= 0)
                return Array.Empty<float>();
            var n = Math.Min(_ringFilled, Math.Max(0, maxSamples));
            if (n <= 0)
                return Array.Empty<float>();
            var result = new float[n];
            var len = _ring.Length;
            var start = (_ringWrite - n + len) % len;
            var first = Math.Min(n, len - start);
            Array.Copy(_ring, start, result, 0, first);
            if (n > first)
                Array.Copy(_ring, 0, result, first, n - first);
            return result;
        }

        private void OpenContinuousWav()
        {
            try
            {
                _continuousWavName = string.Format(CultureInfo.InvariantCulture, "session-{0:D3}-continuous.wav", _sessionSeq);
                var fullPath = Path.Combine(_runDir, _continuousWavName);
                _continuousWavStream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                WriteWavHeader(_continuousWavStream, _channels, _sampleRate, 0);
                _continuousWavDataBytes = 0;
            }
            catch
            {
                _continuousWavStream = null;
                _continuousWavName = "";
            }
        }

        private void AppendToContinuousWav(float[] src, int offset, int count)
        {
            if (_continuousWavStream == null || count <= 0)
                return;
            try
            {
                var bytes = new byte[count * 2];
                for (var i = 0; i < count; i++)
                {
                    var clamped = Math.Max(-1.0f, Math.Min(1.0f, src[offset + i]));
                    var pcm = (short)Math.Round(clamped * 32767.0f);
                    bytes[i * 2] = (byte)(pcm & 0xFF);
                    bytes[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
                }
                _continuousWavStream.Write(bytes, 0, bytes.Length);
                _continuousWavDataBytes += bytes.Length;
            }
            catch { /* best-effort */ }
        }

        private void FlushContinuousWavHeaderLocked()
        {
            if (_continuousWavStream == null)
                return;
            try
            {
                var pos = _continuousWavStream.Position;
                _continuousWavStream.Seek(0, SeekOrigin.Begin);
                var dataBytes = (int)Math.Min(int.MaxValue - 44, _continuousWavDataBytes);
                WriteWavHeader(_continuousWavStream, _channels, _sampleRate, dataBytes);
                _continuousWavStream.Seek(pos, SeekOrigin.Begin);
                _continuousWavStream.Flush();
            }
            catch { /* best-effort */ }
        }

        private void CloseContinuousWavLocked()
        {
            if (_continuousWavStream == null)
                return;
            FlushContinuousWavHeaderLocked();
            try { _continuousWavStream.Dispose(); } catch { /* ignore */ }
            _continuousWavStream = null;
        }

        private void WriteWavFile(string fileName, float[] samples)
        {
            if (samples == null || samples.Length == 0)
                return;
            try
            {
                var wav = PieWavEncoder.Encode(samples, _channels, _sampleRate);
                File.WriteAllBytes(Path.Combine(_runDir, fileName), wav);
            }
            catch { /* best-effort */ }
        }

        private void WriteEvent(string type, string extraFieldsJson)
        {
            try
            {
                var line = "{\"ts\":" + Quote(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))
                    + ",\"appSec\":" + F3(ProcessClock.Elapsed.TotalSeconds)
                    + ",\"sessionSec\":" + F3(_sessionClock.Elapsed.TotalSeconds)
                    + ",\"sessionSeq\":" + _sessionSeq
                    + ",\"event\":" + Quote(type)
                    + (string.IsNullOrEmpty(extraFieldsJson) ? "" : "," + extraFieldsJson)
                    + "}\n";
                lock (TraceLock)
                {
                    File.AppendAllText(Path.Combine(_runDir, "voice-trace.jsonl"), line, Utf8NoBom);
                }
            }
            catch { /* best-effort */ }
        }

        private static string ResolveDumpBaseDir()
        {
            var env = Environment.GetEnvironmentVariable("PIE_VOICE_DUMP_DIR");
            if (!string.IsNullOrWhiteSpace(env))
                return env.Trim();

            try
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(home))
                    return "";
                var marker = Path.Combine(home, ".pie", "voice-dump-dir.txt");
                if (!File.Exists(marker))
                    return "";
                var text = File.ReadAllText(marker, Encoding.UTF8).Trim();
                var nl = text.IndexOfAny(new[] { '\r', '\n' });
                if (nl >= 0)
                    text = text.Substring(0, nl).Trim();
                return text;
            }
            catch
            {
                return "";
            }
        }

        private static AudioStats ComputeStats(float[] samples)
        {
            if (samples == null || samples.Length == 0)
                return default;
            double sumSq = 0;
            double sum = 0;
            float peak = 0;
            var zeros = 0;
            var clipped = 0;
            for (var i = 0; i < samples.Length; i++)
            {
                var s = samples[i];
                var abs = Math.Abs(s);
                sumSq += (double)s * s;
                sum += s;
                if (abs > peak) peak = abs;
                if (abs < 1e-6f) zeros++;
                if (abs >= 0.999f) clipped++;
            }
            var rms = (float)Math.Sqrt(sumSq / samples.Length);
            return new AudioStats
            {
                Samples = samples.Length,
                Rms = rms,
                RmsDb = ToDb(rms),
                Peak = peak,
                PeakDb = ToDb(peak),
                DcOffset = (float)(sum / samples.Length),
                ZeroPct = (float)(100.0 * zeros / samples.Length),
                Clipped = clipped,
            };
        }

        private static string FormatStatsJson(AudioStats s)
        {
            return "\"audioSamples\":" + s.Samples
                + ",\"rms\":" + F5(s.Rms)
                + ",\"rmsDb\":" + F1(s.RmsDb)
                + ",\"peak\":" + F5(s.Peak)
                + ",\"peakDb\":" + F1(s.PeakDb)
                + ",\"dcOffset\":" + F5(s.DcOffset)
                + ",\"zeroPct\":" + F1(s.ZeroPct)
                + ",\"clipped\":" + s.Clipped;
        }

        private static float ToDb(float amplitude)
        {
            return (float)(20.0 * Math.Log10(Math.Max(amplitude, 1e-7f)));
        }

        private static void WriteWavHeader(Stream stream, int channels, int sampleRate, int dataBytes)
        {
            using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + dataBytes);
                writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt "));
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)channels);
                writer.Write(sampleRate);
                writer.Write(sampleRate * channels * 2);
                writer.Write((short)(channels * 2));
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(dataBytes);
            }
        }

        private static string F1(double v) => v.ToString("F1", CultureInfo.InvariantCulture);
        private static string F3(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
        private static string F5(double v) => v.ToString("F5", CultureInfo.InvariantCulture);

        private static string Quote(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "\"\"";
            var sb = new StringBuilder(value.Length + 4);
            sb.Append('"');
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
