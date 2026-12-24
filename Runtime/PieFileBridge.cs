using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Threading;
using UnityEngine;

namespace Pie
{
    public static partial class PieFileBridge
    {
        private sealed class RequestState
        {
            public readonly int Id;
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public readonly CancellationToken Token;
            private int _ctsRefCount = 2;
            public volatile bool IsComplete;
            public volatile bool ResultPushed;
            public string ResultJson;
            public string Error;

            public RequestState(int id)
            {
                Id = id;
                Token = Cts.Token;
            }

            public void CancelSafely()
            {
                try { Cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            public void ReleaseCts()
            {
                if (Interlocked.Decrement(ref _ctsRefCount) == 0)
                {
                    try { Cts.Dispose(); } catch { }
                }
            }
        }

        [Serializable]
        public sealed class FindRequestResult
        {
            public string[] Results;
            public int ScannedDirectories;
            public int ScannedFiles;
            public bool LimitReached;
			public bool SearchIncomplete;
            public string Pattern;
            public string RootPath;
        }

        [Serializable]
        public sealed class GrepRequestResult
        {
            public string[] Lines;
            public int MatchCount;
            public bool MatchLimitReached;
            public bool LinesTruncated;
            public int FilesScanned;
            public int TotalMatches;
            public int TotalFilesWithMatches;
            public bool ResultLimitReached;
            public string OutputMode;
            public int Offset;
            public int Limit;
            public string Pattern;
            public string SearchPath;
            public string Glob;
            public bool Literal;
            public bool IgnoreCase;
			public bool SearchIncomplete;
			public string SafetyLimit;
        }

        [Serializable]
        public sealed class FileStatResult
        {
            public string Name;
            public bool IsDirectory;
            public bool IsFile;
            public long Size;
            public long LastWriteTicksUtc;
        }

        [Serializable]
        public sealed class DirectoryReadResult
        {
            public string[] Entries;
            public bool LimitReached;
        }

        [Serializable]
        public sealed class TextRangeReadResult
        {
            public string Content;
            public string ContentHash;
            public string SelectedContentHash;
            public int TotalLines;
            public long TotalBytes;
            public int SelectedLines;
            public long SelectedBytes;
            public long FirstLineBytes;
            public int OutputLines;
            public long OutputBytes;
            public bool Truncated;
            public string TruncatedBy;
            public bool FirstLineExceedsLimit;
            public bool SelectedBytesLookBinary;
            public bool FileBytesLookBinary;
            public long LastWriteTicksUtc;
            public long Size;
        }

        private static readonly ConcurrentDictionary<int, RequestState> _requests =
            new ConcurrentDictionary<int, RequestState>();

        private static int _nextRequestId = 1;

        private static readonly string[] _skipDirs = { ".git", "node_modules", "__pycache__", ".svn", ".hg" };
        private static readonly HashSet<string> _skipDirSet = new HashSet<string>(_skipDirs, StringComparer.OrdinalIgnoreCase);

        private static readonly string[] _binaryExtensions = {
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp",
            ".mp3", ".mp4", ".wav", ".avi", ".mov",
            ".zip", ".tar", ".gz", ".bz2", ".7z", ".rar",
            ".exe", ".dll", ".so", ".dylib", ".bin",
            ".pdf", ".doc", ".docx", ".xls", ".xlsx",
            ".woff", ".woff2", ".ttf", ".eot",
        };
        private static readonly HashSet<string> _binaryExtensionSet = new HashSet<string>(_binaryExtensions, StringComparer.OrdinalIgnoreCase);

        private const int GrepMaxLineLength = 500;
        private const int RegexTimeoutMs = 250;
        private const int MaxRegexPatternLength = 512;
        private const int MaxGlobPatternLength = 256;
        private const int MaxGlobBraceExpansions = 64;
        private const int MaxScannedDirectories = 10000;
		private const int MaxDirectoryEntries = 10000;
		private const int MaxSearchFiles = 10000;
		private const long MaxGrepFileBytes = 8L * 1024L * 1024L;
		private const long MaxGrepTotalBytes = 64L * 1024L * 1024L;
		private const int MaxGrepFileLines = 250000;
		private const int MaxGrepContextLines = 20;
		private const int MaxGrepResultLimit = 1000;

		[Serializable]
		private sealed class RegexLinesRequest
		{
			public string[] Lines;
		}

		[Serializable]
		private sealed class RegexLinesResult
		{
			public int[] MatchLines;
		}

		private sealed class CompiledGlobMatcher
		{
			private readonly Regex[] _patterns;
			private readonly Regex[] _leadingDoubleStarPatterns;
			private readonly bool _matchEntryName;

			public CompiledGlobMatcher(string normalizedPattern, Regex[] patterns, Regex[] leadingDoubleStarPatterns)
			{
				_patterns = patterns;
				_leadingDoubleStarPatterns = leadingDoubleStarPatterns;
				_matchEntryName = normalizedPattern.IndexOf('/') < 0;
			}

			public bool IsMatch(string relativePath, string entryName)
			{
				if (_matchEntryName)
					return MatchesAny(entryName, _patterns);

				var normalizedRelativePath = (relativePath ?? string.Empty).Replace("\\", "/");
				return (_leadingDoubleStarPatterns != null && MatchesAny(normalizedRelativePath, _leadingDoubleStarPatterns))
					|| MatchesAny(normalizedRelativePath, _patterns);
			}

			private static bool MatchesAny(string input, Regex[] patterns)
			{
				foreach (var pattern in patterns)
				{
					if (pattern.IsMatch(input ?? string.Empty))
						return true;
				}
				return false;
			}
		}

		private sealed class CompiledFindPattern
		{
			public readonly string NormalizedPattern;
			public readonly CompiledGlobMatcher GlobMatcher;

			public CompiledFindPattern(string normalizedPattern, CompiledGlobMatcher globMatcher)
			{
				NormalizedPattern = normalizedPattern;
				GlobMatcher = globMatcher;
			}
		}

        private static string ValidateTraversalRoot(string path)
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath) ?? string.Empty;
            var current = root;
            var relative = fullPath.Substring(root.Length);
            var parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                current = string.IsNullOrEmpty(current) ? part : Path.Combine(current, part);
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Symbolic links and junctions are not supported by the Unity filesystem sandbox: {current}");
            }
            return fullPath;
        }

        private static bool IsWithinTraversalRoot(string candidate, string root)
        {
            var fullCandidate = Path.GetFullPath(candidate);
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var prefix = fullRoot + Path.DirectorySeparatorChar;
            return string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase)
                || fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsReparsePoint(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

		private static string[] ReadDirectoryEntriesBounded(string path, int limit, out bool overflow, CancellationToken token = default(CancellationToken))
		{
			if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
			// Keep one bounded lookahead entry for callers that need to distinguish
			// an exact 10k directory from overflow without materializing the rest.
			var effectiveLimit = Math.Min(limit, MaxDirectoryEntries + 1);
			var entries = new List<string>(effectiveLimit);
			overflow = false;
			using (var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator())
			{
				while (enumerator.MoveNext())
				{
					token.ThrowIfCancellationRequested();
					if (entries.Count >= effectiveLimit)
					{
						overflow = true;
						break;
					}
					entries.Add(enumerator.Current);
				}
			}
			entries.Sort(StringComparer.OrdinalIgnoreCase);
			return entries.ToArray();
		}

        public static Task<string> ReadAllTextAsync(string path)
        {
            return Task.Run(() => File.ReadAllText(path));
        }

        public static string ReadPrefixHex(string path, int maxBytes)
        {
            return ReadRangeHex(path, 0, maxBytes);
        }

        public static string ReadRangeHex(string path, int offset, int maxBytes)
        {
            var limit = Math.Max(0, Math.Min(maxBytes, 65536));
            if (limit == 0) return "";
            using (var stream = File.OpenRead(path))
            {
                var start = Math.Max(0, offset);
                if (start >= stream.Length) return "";
                stream.Seek(start, SeekOrigin.Begin);
                var buffer = new byte[(int)Math.Min(limit, stream.Length - start)];
                var read = 0;
                while (read < buffer.Length)
                {
                    var next = stream.Read(buffer, read, buffer.Length - read);
                    if (next == 0) break;
                    read += next;
                }
                return BitConverter.ToString(buffer, 0, read).Replace("-", "");
            }
        }

        public static Task<string> ReadAllBytesBase64Async(string path)
        {
            return Task.Run(() => Convert.ToBase64String(File.ReadAllBytes(path)));
        }

        // Synchronous variant: the JS-side Task conversion (puer.$promise) has
        // been observed settling empty/invalid in some runtime hosts, so binary
        // reads prefer this plain synchronous bridge call.
        public static string ReadAllBytesBase64(string path)
        {
            return Convert.ToBase64String(File.ReadAllBytes(path));
        }

        public static Task WriteAllTextAsync(string path, string content)
        {
            return Task.Run(() =>
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllText(path, content ?? string.Empty);
            });
        }

        public static Task CreateDirectoryAsync(string path)
        {
            return Task.Run(() => Directory.CreateDirectory(path));
        }

        public static Task<string[]> ReadDirectoryAsync(string path)
        {
            return Task.Run(() =>
            {
                var files = Directory.GetFiles(path).Select(Path.GetFileName);
                var dirs = Directory.GetDirectories(path).Select(Path.GetFileName);
                return files.Concat(dirs).ToArray();
            });
        }

        public static Task<DirectoryReadResult> ReadDirectoryBoundedAsync(string path, int limit)
        {
			return Task.Run(() =>
			{
				var result = ReadDirectoryBounded(path, limit);
				result.Entries = result.Entries.Select(Path.GetFileName).ToArray();
				return result;
			});
        }

		public static DirectoryReadResult ReadDirectoryBounded(string path, int limit)
		{
			if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
			bool overflow;
			var entries = ReadDirectoryEntriesBounded(path, limit, out overflow);
			return new DirectoryReadResult { Entries = entries, LimitReached = overflow };
		}

        public static Task<bool> ExistsAsync(string path)
        {
            return Task.Run(() => File.Exists(path) || Directory.Exists(path));
        }

        public static Task<FileStatResult> StatAsync(string path)
        {
            return Task.Run(() =>
            {
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    return new FileStatResult
                    {
                        Name = info.Name,
                        IsDirectory = false,
                        IsFile = true,
                        Size = info.Length,
                        LastWriteTicksUtc = info.LastWriteTimeUtc.Ticks,
                    };
                }

                if (Directory.Exists(path))
                {
                    var info = new DirectoryInfo(path);
                    return new FileStatResult
                    {
                        Name = info.Name,
                        IsDirectory = true,
                        IsFile = false,
                        Size = 0,
                        LastWriteTicksUtc = info.LastWriteTimeUtc.Ticks,
                    };
                }

                throw new FileNotFoundException($"ENOENT: no such file or directory, stat '{path}'");
            });
        }

        public static Task DeleteFileAsync(string path)
        {
            return Task.Run(() => File.Delete(path));
        }

        public static Task<string> FindAsync(string rootPath, string pattern, int limit)
        {
            var compiledPattern = ValidateFindPattern(pattern);
            return Task.Run(() =>
            {
                try
                {
                    var payload = ExecuteFind(rootPath, pattern, compiledPattern, limit, CancellationToken.None);
                    return JsonUtility.ToJson(payload);
                }
                catch (RegexMatchTimeoutException ex)
                {
                    throw new TimeoutException("REGEX_INVALID_OR_TIMEOUT: regex matching timed out", ex);
                }
            });
        }

        public static Task<string> GrepAsync(string searchPath, string pattern, string globPattern, bool ignoreCase, bool literal, int contextLines, int limit, string outputMode, int offset)
        {
            var compiledGlob = ValidateOptionalGlobPattern(globPattern);
            return Task.Run(() =>
            {
                try
                {
                    var payload = ExecuteGrep(searchPath, pattern, globPattern, compiledGlob, ignoreCase, literal, contextLines, limit, outputMode, offset, CancellationToken.None);
                    return JsonUtility.ToJson(payload);
                }
                catch (RegexMatchTimeoutException ex)
                {
                    throw new TimeoutException("REGEX_INVALID_OR_TIMEOUT: regex matching timed out", ex);
                }
            });
        }

        public static int StartFind(string rootPath, string pattern, int limit)
        {
            var compiledPattern = ValidateFindPattern(pattern);
            int id = Interlocked.Increment(ref _nextRequestId);
            var state = new RequestState(id);
            _requests[id] = state;

            PieDiagnostics.Verbose($"[PieFileBridge] find_files start path={rootPath} pattern={pattern} limit={limit}");
            Task.Run(() => RunFind(state, rootPath, pattern, compiledPattern, limit));
            return id;
        }

		public static int StartReadTextRange(string path, int offsetLine, int limitLines, int maxOutputLines, int maxOutputBytes)
		{
			int id = Interlocked.Increment(ref _nextRequestId);
			var state = new RequestState(id);
			_requests[id] = state;
			Task.Run(() => RunReadTextRange(state, path, offsetLine, limitLines, maxOutputLines, maxOutputBytes));
			return id;
		}

		public static int StartReadDirectoryBounded(string path, int limit)
		{
			int id = Interlocked.Increment(ref _nextRequestId);
			var state = new RequestState(id);
			_requests[id] = state;
			Task.Run(() => RunReadDirectoryBounded(state, path, limit));
			return id;
		}

		/// <summary>
		/// Cooperative yield for sliced main-thread work: completes on a background
		/// timer and is delivered through the same per-frame push channel as file
		/// reads, so awaiting it in the PuerTS environment resumes the caller on a
		/// later JsEnv.Tick instead of the current one. Used by product-layer
		/// slicing (session rebuilds, long sync builds) to spread one long frame
		/// over several. Delay <= 0 completes immediately.
		/// </summary>
		public static int StartDelay(int delayMs)
		{
			int id = Interlocked.Increment(ref _nextRequestId);
			var state = new RequestState(id);
			_requests[id] = state;
			Task.Run(async () =>
			{
				try
				{
					if (delayMs > 0) await Task.Delay(delayMs, state.Token);
					state.ResultJson = "null";
				}
				catch (OperationCanceledException)
				{
					state.Error = "Operation aborted";
				}
				catch (Exception ex)
				{
					state.Error = ex.Message;
				}
				finally
				{
					state.IsComplete = true;
					state.ReleaseCts();
				}
			});
			return id;
		}

        public static int StartGrep(string searchPath, string pattern, string globPattern, bool ignoreCase, bool literal, int contextLines, int limit, string outputMode, int offset)
        {
            var compiledGlob = ValidateOptionalGlobPattern(globPattern);
            int id = Interlocked.Increment(ref _nextRequestId);
            var state = new RequestState(id);
            _requests[id] = state;

            PieDiagnostics.Verbose($"[PieFileBridge] grep_text start path={searchPath} pattern={pattern} glob={globPattern} limit={limit}");
            Task.Run(() => RunGrep(state, searchPath, pattern, globPattern, compiledGlob, ignoreCase, literal, contextLines, limit, outputMode, offset));
            return id;
        }

		public static int StartRegexLines(string pattern, bool ignoreCase, string linesJson)
		{
			int id = Interlocked.Increment(ref _nextRequestId);
			var state = new RequestState(id);
			_requests[id] = state;
			Task.Run(() => RunRegexLines(state, pattern, ignoreCase, linesJson));
			return id;
		}

        public static bool IsRequestComplete(int requestId)
        {
            return _requests.TryGetValue(requestId, out var state) && state.IsComplete;
        }

        public static IEnumerable<int> GetActiveRequestIds()
        {
            return _requests.Keys;
        }

        public static bool IsResultPushed(int requestId)
        {
            return _requests.TryGetValue(requestId, out var state) && state.ResultPushed;
        }

        public static void MarkResultPushed(int requestId)
        {
            if (_requests.TryGetValue(requestId, out var state))
                state.ResultPushed = true;
        }

        public static string GetRequestResultJson(int requestId)
        {
            return _requests.TryGetValue(requestId, out var state) ? state.ResultJson : null;
        }

        public static string GetRequestError(int requestId)
        {
            return _requests.TryGetValue(requestId, out var state) ? state.Error : null;
        }

        public static void CancelRequest(int requestId)
        {
            if (_requests.TryGetValue(requestId, out var state))
                state.CancelSafely();
        }

        public static void CancelAllRequests()
        {
            foreach (var requestId in _requests.Keys)
            {
                if (_requests.TryRemove(requestId, out var state))
                {
                    state.CancelSafely();
                    state.ReleaseCts();
                }
            }
        }

        public static void ReleaseRequest(int requestId)
        {
            if (_requests.TryRemove(requestId, out var state))
                state.ReleaseCts();
        }
    }
}
