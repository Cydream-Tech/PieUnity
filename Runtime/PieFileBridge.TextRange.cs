// Runtime/PieFileBridge.TextRange.cs
// Partial of PieFileBridge: streaming text-range reader with zero-allocation
// per-character UTF-8 byte counting, FNV-1a content hashing, and binary detection.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Pie
{
    public static partial class PieFileBridge
    {
        private static int GetUtf8ByteCount(char ch)
        {
            return ch <= 0x7F ? 1 : (ch <= 0x7FF ? 2 : 3);
        }

        private static TextRangeReadResult ExecuteReadTextRange(string path, int offsetLine, int limitLines, int maxOutputLines, int maxOutputBytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            long startLine = Math.Max(0, offsetLine);
            long endLine = limitLines < 0 ? long.MaxValue : startLine + (long)Math.Max(0, limitLines);
            var outputLineLimit = maxOutputLines < 0 ? int.MaxValue : Math.Max(0, maxOutputLines);
            var outputByteLimit = maxOutputBytes < 0 ? int.MaxValue : Math.Max(0, maxOutputBytes);
            var fullHash = new FnvaTextHash();
            var selectedHash = new FnvaTextHash();
            var outputLines = new List<string>();
            var currentOutputLine = new StringBuilder();
            var buffer = new char[8192];
            bool lineStarted = false;
            bool currentLineSelected = false;
            bool currentLineCanOutput = false;
            long currentLineBytes = 0;
            long currentOutputLineBytes = 0;
            long currentOutputPrefixBytes = 0;
            int lineIndex = 0;
            int selectedLines = 0;
            long selectedBytes = 0;
            long firstLineBytes = 0;
            long outputBytes = 0;
            bool truncated = false;
            string truncatedBy = null;
            bool firstLineExceedsLimit = false;
            var fileBinaryDetector = new StreamingBinaryDetector();
            var selectedBinaryDetector = new StreamingBinaryDetector();

            void StartLine()
            {
                if (lineStarted)
                    return;

                currentLineSelected = lineIndex >= startLine && lineIndex < endLine;
                currentLineCanOutput = false;
                currentLineBytes = 0;
                currentOutputLineBytes = 0;
                currentOutputPrefixBytes = outputLines.Count > 0 ? 1 : 0;
                currentOutputLine.Length = 0;
                lineStarted = true;

                if (!currentLineSelected)
                    return;

                if (selectedLines > 0)
                {
                    selectedHash.Update('\n');
                    selectedBytes += 1;
                }

                if (!truncated && !firstLineExceedsLimit)
                {
                    if (outputLines.Count >= outputLineLimit)
                    {
                        truncated = true;
                        truncatedBy = "lines";
                    }
                    else
                    {
                        currentLineCanOutput = true;
                    }
                }
            }

            void ScanLineChar(char ch)
            {
                StartLine();
                if (!currentLineSelected)
                    return;

                selectedHash.Update(ch);
                var elementBytes = GetUtf8ByteCount(ch);
                currentLineBytes += elementBytes;
                selectedBytes += elementBytes;

                if (selectedLines == 0 && currentLineBytes > outputByteLimit)
                {
                    firstLineExceedsLimit = true;
                    truncated = true;
                    truncatedBy = "bytes";
                    currentLineCanOutput = false;
                    currentOutputLine.Length = 0;
                    currentOutputLineBytes = 0;
                    return;
                }

                if (!currentLineCanOutput)
                    return;

                var candidateBytes = outputBytes + currentOutputPrefixBytes + currentOutputLineBytes + elementBytes;
                if (candidateBytes > outputByteLimit)
                {
                    truncated = true;
                    truncatedBy = "bytes";
                    currentLineCanOutput = false;
                    currentOutputLine.Length = 0;
                    currentOutputLineBytes = 0;
                    return;
                }

                currentOutputLine.Append(ch);
                currentOutputLineBytes += elementBytes;
            }

            void ScanLineSurrogatePair(char high, char low)
            {
                StartLine();
                if (!currentLineSelected)
                    return;

                selectedHash.Update(high);
                selectedHash.Update(low);
                const int elementBytes = 4;
                currentLineBytes += elementBytes;
                selectedBytes += elementBytes;

                if (selectedLines == 0 && currentLineBytes > outputByteLimit)
                {
                    firstLineExceedsLimit = true;
                    truncated = true;
                    truncatedBy = "bytes";
                    currentLineCanOutput = false;
                    currentOutputLine.Length = 0;
                    currentOutputLineBytes = 0;
                    return;
                }

                if (!currentLineCanOutput)
                    return;

                var candidateBytes = outputBytes + currentOutputPrefixBytes + currentOutputLineBytes + elementBytes;
                if (candidateBytes > outputByteLimit)
                {
                    truncated = true;
                    truncatedBy = "bytes";
                    currentLineCanOutput = false;
                    currentOutputLine.Length = 0;
                    currentOutputLineBytes = 0;
                    return;
                }

                currentOutputLine.Append(high);
                currentOutputLine.Append(low);
                currentOutputLineBytes += elementBytes;
            }

            void FinishLine()
            {
                StartLine();
                if (currentLineSelected)
                {
                    if (selectedLines == 0)
                        firstLineBytes = currentLineBytes;
                    if (currentLineCanOutput)
                    {
                        var candidateBytes = outputBytes + currentOutputPrefixBytes + currentOutputLineBytes;
                        if (candidateBytes > outputByteLimit)
                        {
                            truncated = true;
                            truncatedBy = "bytes";
                            currentLineCanOutput = false;
                        }
                        else
                        {
                            outputLines.Add(currentOutputLine.ToString());
                            outputBytes = candidateBytes;
                        }
                    }
                    selectedLines++;
                }
                lineStarted = false;
                lineIndex++;
            }

            char? pendingHighSurrogate = null;

            void FlushPendingHighSurrogate()
            {
                if (!pendingHighSurrogate.HasValue)
                    return;

                ScanLineChar(pendingHighSurrogate.Value);
                pendingHighSurrogate = null;
            }

            void ProcessDecodedChars(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    var ch = buffer[i];
                    fullHash.Update(ch);
                    if (pendingHighSurrogate.HasValue)
                    {
                        if (char.IsLowSurrogate(ch))
                        {
                            ScanLineSurrogatePair(pendingHighSurrogate.Value, ch);
                            pendingHighSurrogate = null;
                            continue;
                        }
                        FlushPendingHighSurrogate();
                    }

                    if (ch == '\n')
                    {
                        FinishLine();
                    }
                    else if (char.IsHighSurrogate(ch))
                    {
                        pendingHighSurrogate = ch;
                    }
                    else
                    {
                        ScanLineChar(ch);
                    }
                }
            }

            long observedSize = 0;
            // Decode and classify the same open file snapshot. A second open would
            // let a replacement race pair an old binary verdict with new content.
            using (var rawStream = File.OpenRead(path))
            {
                observedSize = rawStream.Length;
                var rawBuffer = new byte[8192];
                var decoder = new UTF8Encoding(false, false).GetDecoder();
                var rawLineIndex = 0;
                int rawRead;
                while ((rawRead = rawStream.Read(rawBuffer, 0, rawBuffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    for (var rawIndex = 0; rawIndex < rawRead; rawIndex++)
                    {
                        var value = rawBuffer[rawIndex];
                        fileBinaryDetector.Update(value);
                        if (rawLineIndex >= startLine && rawLineIndex < endLine)
                            selectedBinaryDetector.Update(value);
                        if (value == 0x0a)
                            rawLineIndex++;
                    }

                    var rawOffset = 0;
                    var completed = false;
                    while (rawOffset < rawRead || !completed)
                    {
                        int bytesUsed;
                        int charsUsed;
                        decoder.Convert(rawBuffer, rawOffset, rawRead - rawOffset, buffer, 0, buffer.Length, false, out bytesUsed, out charsUsed, out completed);
                        rawOffset += bytesUsed;
                        ProcessDecodedChars(charsUsed);
                        if (bytesUsed == 0 && charsUsed == 0)
                            break;
                    }
                }
                token.ThrowIfCancellationRequested();

                var finalCompleted = false;
                while (!finalCompleted)
                {
                    int finalBytesUsed;
                    int finalCharsUsed;
                    decoder.Convert(Array.Empty<byte>(), 0, 0, buffer, 0, buffer.Length, true, out finalBytesUsed, out finalCharsUsed, out finalCompleted);
                    ProcessDecodedChars(finalCharsUsed);
                    if (finalCharsUsed == 0)
                        break;
                }
            }

            FlushPendingHighSurrogate();
            FinishLine();

            return new TextRangeReadResult
            {
                Content = string.Join("\n", outputLines),
                ContentHash = fullHash.Digest(),
                SelectedContentHash = selectedHash.Digest(),
                TotalLines = lineIndex,
                TotalBytes = observedSize,
                SelectedLines = selectedLines,
                SelectedBytes = selectedBytes,
                FirstLineBytes = firstLineBytes,
                OutputLines = outputLines.Count,
                OutputBytes = outputBytes,
                Truncated = truncated,
                TruncatedBy = truncatedBy,
                FirstLineExceedsLimit = firstLineExceedsLimit,
                SelectedBytesLookBinary = selectedBinaryDetector.LooksBinary,
                FileBytesLookBinary = fileBinaryDetector.LooksBinary,
                LastWriteTicksUtc = info.LastWriteTimeUtc.Ticks,
                Size = observedSize,
            };
        }

        private sealed class StreamingBinaryDetector
        {
            private long _bytes;
            private long _suspiciousControls;
            private int _remainingUtf8Bytes;
            private uint _codePoint;
            private uint _minimumCodePoint;
            private bool _invalidUtf8;
            private bool _hasNul;

            public void Update(byte value)
            {
                _bytes++;
                if (value == 0) _hasNul = true;
                if ((value < 0x20 && value != 0x09 && value != 0x0a && value != 0x0d) || value == 0x7f)
                    _suspiciousControls++;

                if (_invalidUtf8) return;
                if (_remainingUtf8Bytes == 0)
                {
                    if (value <= 0x7f) return;
                    if (value >= 0xc2 && value <= 0xdf)
                    {
                        _remainingUtf8Bytes = 1;
                        _codePoint = (uint)(value & 0x1f);
                        _minimumCodePoint = 0x80;
                        return;
                    }
                    if (value >= 0xe0 && value <= 0xef)
                    {
                        _remainingUtf8Bytes = 2;
                        _codePoint = (uint)(value & 0x0f);
                        _minimumCodePoint = 0x800;
                        return;
                    }
                    if (value >= 0xf0 && value <= 0xf4)
                    {
                        _remainingUtf8Bytes = 3;
                        _codePoint = (uint)(value & 0x07);
                        _minimumCodePoint = 0x10000;
                        return;
                    }
                    _invalidUtf8 = true;
                    return;
                }

                if ((value & 0xc0) != 0x80)
                {
                    _invalidUtf8 = true;
                    return;
                }
                _codePoint = (_codePoint << 6) | (uint)(value & 0x3f);
                _remainingUtf8Bytes--;
                if (_remainingUtf8Bytes == 0 && (_codePoint < _minimumCodePoint || _codePoint > 0x10ffff
                    || (_codePoint >= 0xd800 && _codePoint <= 0xdfff)))
                    _invalidUtf8 = true;
            }

            public bool LooksBinary => _invalidUtf8 || _remainingUtf8Bytes != 0 || _hasNul
                || (_bytes > 0 && (double)_suspiciousControls / _bytes > 0.02);
        }

        private struct FnvaTextHash
        {
            private uint _hash;
            private bool _initialized;

            private void EnsureInitialized()
            {
                if (!_initialized)
                {
                    _hash = 0x811c9dc5;
                    _initialized = true;
                }
            }

            public void Update(char ch)
            {
                EnsureInitialized();
                unchecked
                {
                    _hash ^= ch;
                    _hash *= 0x01000193;
                }
            }

            public void Update(string text)
            {
                EnsureInitialized();
                if (text == null)
                    return;
                for (int i = 0; i < text.Length; i++)
                {
                    unchecked
                    {
                        _hash ^= text[i];
                        _hash *= 0x01000193;
                    }
                }
            }

            public string Digest()
            {
                EnsureInitialized();
                return _hash.ToString("x8");
            }
        }
    }
}
