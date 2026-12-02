using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace Pie
{
    internal static class PieWavEncoder
    {
        internal static byte[] Encode(float[] samples, int channels, int sampleRate)
        {
            if (samples == null)
                samples = new float[0];
            if (channels <= 0)
                channels = 1;
            if (sampleRate <= 0)
                sampleRate = 16000;

            const int bitsPerSample = 16;
            var dataLength = samples.Length * sizeof(short);
            using (var stream = new MemoryStream(44 + dataLength))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + dataLength);
                writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt "));
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)channels);
                writer.Write(sampleRate);
                writer.Write(sampleRate * channels * bitsPerSample / 8);
                writer.Write((short)(channels * bitsPerSample / 8));
                writer.Write((short)bitsPerSample);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(dataLength);

                for (var i = 0; i < samples.Length; i++)
                {
                    var clamped = Mathf.Clamp(samples[i], -1.0f, 1.0f);
                    writer.Write((short)Mathf.RoundToInt(clamped * short.MaxValue));
                }

                writer.Flush();
                return stream.ToArray();
            }
        }

        internal static bool TryDecodePcm16(byte[] wavBytes, out float[] samples, out int channels, out int sampleRate)
        {
            samples = null;
            channels = 1;
            sampleRate = 16000;
            if (wavBytes == null || wavBytes.Length < 44)
                return false;
            if (wavBytes[0] != 'R' || wavBytes[1] != 'I' || wavBytes[2] != 'F' || wavBytes[3] != 'F'
                || wavBytes[8] != 'W' || wavBytes[9] != 'A' || wavBytes[10] != 'V' || wavBytes[11] != 'E')
                return false;

            var pos = 12;
            var hasFmt = false;
            while (pos <= wavBytes.Length - 8)
            {
                var id = Encoding.ASCII.GetString(wavBytes, pos, 4);
                var size = BitConverter.ToInt32(wavBytes, pos + 4);
                pos += 8;
                // Use subtraction to avoid signed int32 overflow (e.g. size = int.MaxValue).
                if (size < 0 || size > wavBytes.Length - pos)
                    break;

                if (id == "fmt " && size >= 16)
                {
                    var audioFormat = BitConverter.ToUInt16(wavBytes, pos);
                    if (audioFormat != 1)
                        return false;
                    channels = Math.Max(1, (int)BitConverter.ToUInt16(wavBytes, pos + 2));
                    sampleRate = Math.Max(8000, BitConverter.ToInt32(wavBytes, pos + 4));
                    var bitsPerSample = BitConverter.ToUInt16(wavBytes, pos + 14);
                    if (bitsPerSample != 16)
                        return false;
                    hasFmt = true;
                }
                else if (id == "data" && hasFmt)
                {
                    var sampleCount = size / 2;
                    if (sampleCount <= 0)
                        return false;
                    samples = new float[sampleCount];
                    for (var i = 0; i < sampleCount; i++)
                    {
                        var pcm = BitConverter.ToInt16(wavBytes, pos + i * 2);
                        samples[i] = pcm / 32768.0f;
                    }
                    return true;
                }

                var pad = size & 1;
                if (pad > wavBytes.Length - pos - size)
                    break;
                pos += size + pad;
            }

            return false;
        }
    }
}
