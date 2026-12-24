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
        private static void RunFind(RequestState state, string rootPath, string pattern, CompiledFindPattern compiledPattern, int limit)
        {
            try
            {
                var payload = ExecuteFind(rootPath, pattern, compiledPattern, limit, state.Token);
                state.ResultJson = JsonUtility.ToJson(payload);
                PieDiagnostics.Verbose($"[PieFileBridge] find_files done pattern={pattern} matches={payload.Results.Length} dirs={payload.ScannedDirectories} files={payload.ScannedFiles}");
            }
            catch (OperationCanceledException)
            {
                state.Error = "Operation aborted";
                PieDiagnostics.Warning("[PieFileBridge] find_files cancelled");
            }
            catch (RegexMatchTimeoutException ex)
            {
                state.Error = "REGEX_INVALID_OR_TIMEOUT: " + ex.Message;
                PieDiagnostics.Warning("[PieFileBridge] find_files regex timeout");
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                PieDiagnostics.Error($"[PieFileBridge] find_files error: {ex.Message}");
            }
            finally
            {
                state.IsComplete = true;
                state.ReleaseCts();
            }
        }

		private static void RunReadTextRange(RequestState state, string path, int offsetLine, int limitLines, int maxOutputLines, int maxOutputBytes)
		{
			try
			{
				var payload = ExecuteReadTextRange(path, offsetLine, limitLines, maxOutputLines, maxOutputBytes, state.Token);
				state.ResultJson = JsonUtility.ToJson(payload);
			}
			catch (OperationCanceledException)
			{
				state.Error = "Operation aborted";
			}
			catch (Exception ex)
			{
				state.Error = ex.Message;
				PieDiagnostics.Error($"[PieFileBridge] read_file range error: {ex.Message}");
			}
			finally
			{
				state.IsComplete = true;
				state.ReleaseCts();
			}
		}

		private static void RunReadDirectoryBounded(RequestState state, string path, int limit)
		{
			try
			{
				if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
				bool overflow;
				var entries = ReadDirectoryEntriesBounded(path, limit, out overflow, state.Token);
				state.ResultJson = JsonUtility.ToJson(new DirectoryReadResult
				{
					Entries = entries.Select(Path.GetFileName).ToArray(),
					LimitReached = overflow,
				});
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
		}

        private static void RunGrep(RequestState state, string searchPath, string pattern, string globPattern, CompiledGlobMatcher compiledGlob, bool ignoreCase, bool literal, int contextLines, int limit, string outputMode, int offset)
        {
            try
            {
                var payload = ExecuteGrep(searchPath, pattern, globPattern, compiledGlob, ignoreCase, literal, contextLines, limit, outputMode, offset, state.Token);
                state.ResultJson = JsonUtility.ToJson(payload);
                PieDiagnostics.Verbose($"[PieFileBridge] grep_text done pattern={pattern} matches={payload.MatchCount} files={payload.FilesScanned}");
            }
            catch (OperationCanceledException)
            {
                state.Error = "Operation aborted";
                PieDiagnostics.Warning("[PieFileBridge] grep_text cancelled");
            }
            catch (RegexMatchTimeoutException ex)
            {
                state.Error = "REGEX_INVALID_OR_TIMEOUT: " + ex.Message;
                PieDiagnostics.Warning("[PieFileBridge] grep_text regex timeout");
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                PieDiagnostics.Error($"[PieFileBridge] grep_text error: {ex.Message}");
            }
            finally
            {
                state.IsComplete = true;
                state.ReleaseCts();
            }
        }

		private static void RunRegexLines(RequestState state, string pattern, bool ignoreCase, string linesJson)
		{
			try
			{
				var request = JsonUtility.FromJson<RegexLinesRequest>(linesJson);
				var lines = request != null && request.Lines != null ? request.Lines : new string[0];
				if (lines.Length > MaxGrepFileLines)
					throw new IOException($"Regex input exceeds the {MaxGrepFileLines} line safety limit");
				var regex = BuildRegex(pattern, ignoreCase, false);
				var matches = new List<int>();
				for (int index = 0; index < lines.Length; index++)
				{
					state.Token.ThrowIfCancellationRequested();
					if (regex.IsMatch(lines[index] ?? string.Empty)) matches.Add(index);
				}
				state.ResultJson = JsonUtility.ToJson(new RegexLinesResult { MatchLines = matches.ToArray() });
			}
			catch (OperationCanceledException)
			{
				state.Error = "Operation aborted";
			}
			catch (RegexMatchTimeoutException ex)
			{
				state.Error = "REGEX_INVALID_OR_TIMEOUT: " + ex.Message;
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
		}

        private static FindRequestResult ExecuteFind(string rootPath, string pattern, CompiledFindPattern compiledPattern, int limit, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
                throw new DirectoryNotFoundException($"Path not found: {rootPath}");

            if (string.IsNullOrWhiteSpace(pattern))
                throw new ArgumentException("Pattern must not be empty");

            rootPath = ValidateTraversalRoot(rootPath);
            var results = new List<string>();
            var queue = new Queue<string>();
            queue.Enqueue(rootPath);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int scannedDirectories = 0;
            int scannedFiles = 0;
            bool limitReached = false;
			bool searchIncomplete = false;

            while (queue.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var dir = Path.GetFullPath(queue.Dequeue());
                if (!IsWithinTraversalRoot(dir, rootPath) || IsReparsePoint(dir))
                    throw new IOException($"Search directory escapes or crosses a reparse point: {dir}");
                if (!visited.Add(dir))
                    continue;
                scannedDirectories++;
                if (scannedDirectories > MaxScannedDirectories)
                {
                    searchIncomplete = true;
                    break;
                }

				string[] entries;
				try
				{
					bool directoryOverflow;
					entries = ReadDirectoryEntriesBounded(dir, MaxDirectoryEntries, out directoryOverflow, token);
					if (directoryOverflow) searchIncomplete = true;
				}
                catch
                {
					searchIncomplete = true;
                    continue;
                }

				foreach (var entryPath in entries)
                {
                    token.ThrowIfCancellationRequested();
					if (!IsWithinTraversalRoot(entryPath, rootPath) || IsReparsePoint(entryPath))
					{
						searchIncomplete = true;
						continue;
					}

					bool isDirectory;
					try
					{
						var attributes = File.GetAttributes(entryPath);
						isDirectory = (attributes & FileAttributes.Directory) != 0;
					}
					catch
					{
						searchIncomplete = true;
						continue;
					}

                    var entryName = Path.GetFileName(entryPath);
                    if (isDirectory)
                    {
                        if (_skipDirSet.Contains(entryName))
                            continue;

						if (scannedDirectories + queue.Count >= MaxScannedDirectories)
						{
							searchIncomplete = true;
							continue;
						}
						queue.Enqueue(entryPath);
                        continue;
                    }

                    if (!File.Exists(entryPath))
                        continue;

                    scannedFiles++;
					if (scannedFiles > MaxSearchFiles)
					{
						searchIncomplete = true;
						limitReached = true;
						break;
					}
                    var relativePath = MakeRelativePath(rootPath, entryPath);
                    if (MatchesFindPattern(relativePath, entryName, compiledPattern))
                    {
                        if (results.Count < limit)
                        {
                            results.Add(relativePath);
                        }
                        else
                        {
                            limitReached = true;
                            break;
                        }
                    }
                }

                if (limitReached)
                    break;
            }

            return new FindRequestResult
            {
                Results = results.ToArray(),
                ScannedDirectories = scannedDirectories,
                ScannedFiles = scannedFiles,
                LimitReached = limitReached,
				SearchIncomplete = searchIncomplete,
                Pattern = pattern,
                RootPath = rootPath,
            };
        }

        private sealed class GrepMatchRecord
        {
            public string RelativePath;
            public int LineIndex;
            public string[] Lines;
        }

        private sealed class GrepFileSummary
        {
            public string RelativePath;
            public int MatchCount;
            public long LastWriteTicksUtc;
        }

        private static GrepRequestResult ExecuteGrep(string searchPath, string pattern, string globPattern, CompiledGlobMatcher compiledGlob, bool ignoreCase, bool literal, int contextLines, int limit, string outputMode, int offset, CancellationToken token)
        {
			if (contextLines < 0 || contextLines > MaxGrepContextLines)
				throw new ArgumentOutOfRangeException(nameof(contextLines), $"context must be between 0 and {MaxGrepContextLines}");
			if (limit < 1 || limit > MaxGrepResultLimit)
				throw new ArgumentOutOfRangeException(nameof(limit), $"limit must be between 1 and {MaxGrepResultLimit}");
            if (string.IsNullOrWhiteSpace(searchPath))
                throw new ArgumentException("Search path must not be empty");

            bool isDirectory = Directory.Exists(searchPath);
            bool isFile = File.Exists(searchPath);
            if (!isDirectory && !isFile)
                throw new FileNotFoundException($"Path not found: {searchPath}");
            searchPath = ValidateTraversalRoot(searchPath);

            var regex = BuildRegex(pattern, ignoreCase, literal);
			bool searchIncomplete = false;
			string safetyLimit = null;
			string collectionSafetyLimit = null;
			var files = isDirectory
				? CollectSearchFiles(searchPath, compiledGlob, token, out searchIncomplete, out collectionSafetyLimit)
				: new List<string> { searchPath };
			if (isDirectory)
				safetyLimit = collectionSafetyLimit;
            files.Sort(StringComparer.OrdinalIgnoreCase);
            var mode = NormalizeGrepOutputMode(outputMode);
            var effectiveOffset = Math.Max(0, offset);
            var effectiveLimit = Math.Max(1, limit);

            var outputLines = new List<string>();
            var contentMatches = new List<GrepMatchRecord>();
            var fileSummaries = new List<GrepFileSummary>();
            int totalMatches = 0;
            bool matchLimitReached = false;
            bool linesTruncated = false;
            int filesScanned = 0;
			long totalBytesScanned = 0;

            foreach (var filePath in files)
            {
                token.ThrowIfCancellationRequested();

				long fileBytes;
                try
                {
					fileBytes = new FileInfo(filePath).Length;
					if (totalBytesScanned + fileBytes > MaxGrepTotalBytes)
					{
						searchIncomplete = true;
						safetyLimit = "total_bytes";
						break;
					}
					totalBytesScanned += fileBytes;
					if (fileBytes > MaxGrepFileBytes)
					{
						if (!isDirectory)
							throw new IOException($"grep_text is limited to {MaxGrepFileBytes} bytes per file");
						searchIncomplete = true;
						safetyLimit = "file_size";
						continue;
					}
                }
                catch
                {
					if (!isDirectory)
						throw;
					searchIncomplete = true;
					safetyLimit = safetyLimit ?? "io_error";
                    continue;
                }

				var lines = new List<string>();
				bool lineOverflow = false;
				try
				{
					using (var reader = new StreamReader(filePath, Encoding.UTF8, true, 4096))
					{
						while (true)
						{
							token.ThrowIfCancellationRequested();
							var line = reader.ReadLine();
							if (line == null)
								break;
							if (lines.Count >= MaxGrepFileLines)
							{
								searchIncomplete = true;
								safetyLimit = "file_size";
								lineOverflow = true;
								break;
							}
							lines.Add(line);
						}
					}
				}
				catch (OperationCanceledException) { throw; }
				catch
				{
					if (!isDirectory) throw;
					searchIncomplete = true;
					safetyLimit = "io_error";
					continue;
				}
				if (lineOverflow) continue;
                filesScanned++;
				var lineArray = lines.ToArray();
                var relativePath = isDirectory ? MakeRelativePath(searchPath, filePath) : Path.GetFileName(filePath);
                int fileMatchCount = 0;

				for (int lineIdx = 0; lineIdx < lineArray.Length; lineIdx++)
                {
					token.ThrowIfCancellationRequested();
                    if (!regex.IsMatch(lineArray[lineIdx]))
                        continue;

                    totalMatches++;
                    fileMatchCount++;
                    if (mode == "content" && totalMatches > effectiveOffset && totalMatches <= effectiveOffset + effectiveLimit)
                    {
                        contentMatches.Add(new GrepMatchRecord
                        {
                            RelativePath = relativePath,
                            LineIndex = lineIdx,
							Lines = lineArray,
                        });
                    }
                }

                if (fileMatchCount > 0)
                {
                    fileSummaries.Add(new GrepFileSummary
                    {
                        RelativePath = relativePath,
                        MatchCount = fileMatchCount,
                        LastWriteTicksUtc = File.GetLastWriteTimeUtc(filePath).Ticks,
                    });
                }
            }

            if (mode == "content")
            {
                matchLimitReached = totalMatches > effectiveOffset + effectiveLimit;
                foreach (var match in contentMatches.Take(effectiveLimit))
                {
                    int start = contextLines > 0 ? Math.Max(0, match.LineIndex - contextLines) : match.LineIndex;
                    int end = contextLines > 0 ? Math.Min(match.Lines.Length - 1, match.LineIndex + contextLines) : match.LineIndex;

                    for (int c = start; c <= end; c++)
                    {
                        string lineText = match.Lines[c];
                        if (lineText.Length > GrepMaxLineLength)
                        {
                            lineText = lineText.Substring(0, GrepMaxLineLength) + "...";
                            linesTruncated = true;
                        }

                        int currentLineNum = c + 1;
                        if (c == match.LineIndex)
                            outputLines.Add(match.RelativePath + ":" + currentLineNum + ": " + lineText);
                        else
                            outputLines.Add(match.RelativePath + "-" + currentLineNum + "- " + lineText);
                    }
                }
            }
            else
            {
                var sortedSummaries = fileSummaries
                    .OrderByDescending(summary => summary.LastWriteTicksUtc)
                    .ThenBy(summary => summary.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var page = sortedSummaries.Skip(effectiveOffset).Take(effectiveLimit).ToList();
                matchLimitReached = effectiveOffset + effectiveLimit < sortedSummaries.Count;

                if (mode == "files_with_matches")
                {
                    outputLines.AddRange(page.Select(summary => summary.RelativePath));
                }
                else
                {
                    outputLines.Add("Total matches: " + totalMatches);
                    outputLines.Add("Files with matches: " + sortedSummaries.Count);
                    outputLines.AddRange(page.Select(summary => summary.RelativePath + ": " + summary.MatchCount));
                }
            }

            return new GrepRequestResult
            {
                Lines = outputLines.ToArray(),
                MatchCount = totalMatches,
                MatchLimitReached = matchLimitReached,
                LinesTruncated = linesTruncated,
                FilesScanned = filesScanned,
                TotalMatches = totalMatches,
                TotalFilesWithMatches = fileSummaries.Count,
                ResultLimitReached = matchLimitReached,
                OutputMode = mode,
                Offset = effectiveOffset,
                Limit = effectiveLimit,
                Pattern = pattern,
                SearchPath = searchPath,
                Glob = globPattern,
                Literal = literal,
                IgnoreCase = ignoreCase,
				SearchIncomplete = searchIncomplete,
				SafetyLimit = safetyLimit,
            };
        }

        private static List<string> CollectSearchFiles(string rootPath, CompiledGlobMatcher compiledGlob, CancellationToken token, out bool searchIncomplete, out string safetyLimit)
        {
            rootPath = ValidateTraversalRoot(rootPath);
            var files = new List<string>();
            var queue = new Queue<string>();
            queue.Enqueue(rootPath);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			int scannedDirectories = 0;
			searchIncomplete = false;
			safetyLimit = null;

            while (queue.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var dir = Path.GetFullPath(queue.Dequeue());
                if (!IsWithinTraversalRoot(dir, rootPath) || IsReparsePoint(dir))
                    throw new IOException($"Search directory escapes or crosses a reparse point: {dir}");
                if (!visited.Add(dir))
                    continue;
                if (++scannedDirectories > MaxScannedDirectories)
                {
					searchIncomplete = true;
					safetyLimit = "directory_count";
                    break;
				}
				string[] entries;
				try
				{
					bool directoryOverflow;
					entries = ReadDirectoryEntriesBounded(dir, MaxDirectoryEntries, out directoryOverflow, token);
					if (directoryOverflow)
					{
						searchIncomplete = true;
						safetyLimit = "directory_entries";
					}
                }
                catch
                {
					searchIncomplete = true;
					safetyLimit = "io_error";
                    continue;
                }

                foreach (var entryPath in entries)
                {
                    token.ThrowIfCancellationRequested();
					if (!IsWithinTraversalRoot(entryPath, rootPath) || IsReparsePoint(entryPath))
					{
						searchIncomplete = true;
						safetyLimit = "io_error";
						continue;
					}

					bool isDirectory;
					try
					{
						var attributes = File.GetAttributes(entryPath);
						isDirectory = (attributes & FileAttributes.Directory) != 0;
					}
					catch
					{
						searchIncomplete = true;
						safetyLimit = "io_error";
						continue;
					}

                    var entryName = Path.GetFileName(entryPath);
                    if (isDirectory)
                    {
                        if (!_skipDirSet.Contains(entryName))
						{
							if (scannedDirectories + queue.Count >= MaxScannedDirectories)
							{
								searchIncomplete = true;
								safetyLimit = "directory_count";
							}
							else queue.Enqueue(entryPath);
						}
                        continue;
                    }

                    if (!File.Exists(entryPath))
                        continue;

                    string ext = Path.GetExtension(entryName);
                    if (_binaryExtensionSet.Contains(ext))
                        continue;

					var relativePath = MakeRelativePath(rootPath, entryPath);
					if (compiledGlob != null && !compiledGlob.IsMatch(relativePath, entryName))
                        continue;

					files.Add(entryPath);
					if (files.Count > MaxSearchFiles)
					{
						files.RemoveAt(files.Count - 1);
						searchIncomplete = true;
						safetyLimit = "file_count";
						return files;
					}
                }
            }

            return files;
        }

        private static Regex BuildRegex(string pattern, bool ignoreCase, bool literal)
        {
            if (literal)
                pattern = Regex.Escape(pattern);

            if ((pattern ?? string.Empty).Length > MaxRegexPatternLength)
                throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: regex pattern is too long");

            var options = RegexOptions.Multiline;
            if (ignoreCase)
                options |= RegexOptions.IgnoreCase;

            return new Regex(pattern, options, TimeSpan.FromMilliseconds(RegexTimeoutMs));
        }

        private static string NormalizeGrepOutputMode(string outputMode)
        {
            if (string.IsNullOrWhiteSpace(outputMode) || outputMode == "content")
                return "content";
            if (outputMode == "files_with_matches" || outputMode == "count")
                return outputMode;
            throw new ArgumentException("Invalid grep_text arguments: outputMode must be one of content, files_with_matches, or count.");
        }

        private static bool MatchesFindPattern(string relativePath, string entryName, CompiledFindPattern pattern)
        {
            var normalizedRelativePath = (relativePath ?? string.Empty).Replace("\\", "/");
            if (pattern.GlobMatcher != null)
                return pattern.GlobMatcher.IsMatch(normalizedRelativePath, entryName);

            return normalizedRelativePath.Equals(pattern.NormalizedPattern, StringComparison.OrdinalIgnoreCase)
                || normalizedRelativePath.EndsWith("/" + pattern.NormalizedPattern, StringComparison.OrdinalIgnoreCase)
                || entryName.Equals(pattern.NormalizedPattern, StringComparison.OrdinalIgnoreCase)
                || entryName.IndexOf(pattern.NormalizedPattern, StringComparison.OrdinalIgnoreCase) >= 0
                || normalizedRelativePath.IndexOf(pattern.NormalizedPattern, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasGlobChars(string pattern)
        {
            return pattern.IndexOf('*') >= 0
                || pattern.IndexOf('?') >= 0
                || pattern.IndexOf('[') >= 0
                || pattern.IndexOf('{') >= 0;
        }

        private static CompiledFindPattern ValidateFindPattern(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                throw new ArgumentException("Pattern must not be empty");
            var normalizedPattern = pattern.Trim().Replace("\\", "/");
            if (normalizedPattern.Length > MaxGlobPatternLength)
                throw new ArgumentException($"REGEX_INVALID_OR_TIMEOUT: glob pattern exceeds the {MaxGlobPatternLength} character safety limit");
            if (normalizedPattern.StartsWith("./", StringComparison.Ordinal))
                normalizedPattern = normalizedPattern.Substring(2);
            var globMatcher = HasGlobChars(normalizedPattern)
                ? CompileGlobMatcher(normalizedPattern)
                : null;
            return new CompiledFindPattern(normalizedPattern, globMatcher);
        }

        private static CompiledGlobMatcher ValidateOptionalGlobPattern(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return null;
            var normalizedPattern = pattern.Replace("\\", "/");
            if (normalizedPattern.Length > MaxGlobPatternLength)
                throw new ArgumentException($"REGEX_INVALID_OR_TIMEOUT: glob pattern exceeds the {MaxGlobPatternLength} character safety limit");
            return CompileGlobMatcher(normalizedPattern);
        }

        private static CompiledGlobMatcher CompileGlobMatcher(string normalizedPattern)
        {
            var patterns = CompileGlobRegexes(normalizedPattern);
            var leadingDoubleStarPatterns = normalizedPattern.StartsWith("**/", StringComparison.Ordinal)
                ? CompileGlobRegexes(normalizedPattern.Substring(3))
                : null;
            return new CompiledGlobMatcher(normalizedPattern, patterns, leadingDoubleStarPatterns);
        }

        private static Regex[] CompileGlobRegexes(string pattern)
        {
            return ExpandBracePatterns(pattern)
                .Select(GlobToRegex)
                .ToArray();
        }

        private static IEnumerable<string> ExpandBracePatterns(string pattern)
        {
            var pending = new Queue<string>();
            var expanded = new List<string>();
            pending.Enqueue(pattern ?? string.Empty);
            while (pending.Count > 0)
            {
                var current = pending.Dequeue();
                int open = current.IndexOf('{');
                if (open < 0)
                {
                    expanded.Add(current);
                    continue;
                }
                int close = current.IndexOf('}', open + 1);
                if (close < 0)
                    throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: unclosed glob brace");
                var choices = current.Substring(open + 1, close - open - 1).Split(',');
                if (choices.Length < 2)
                    throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: glob braces require alternatives");
                foreach (var choice in choices)
                {
                    if (expanded.Count + pending.Count >= MaxGlobBraceExpansions)
                        throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: too many glob brace expansions");
                    pending.Enqueue(current.Substring(0, open) + choice + current.Substring(close + 1));
                }
            }
            return expanded;
        }

        private static Regex GlobToRegex(string pattern)
        {
            var normalizedPattern = (pattern ?? string.Empty).Replace("\\", "/");
            if (normalizedPattern.Length > MaxGlobPatternLength)
                throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: glob pattern is too long");
			if (Regex.IsMatch(normalizedPattern, @"(?:^|[^\\])[@+?!*]\("))
				throw new ArgumentException("GLOB_UNSUPPORTED: grep_text does not support extglob; use brace alternatives such as *.{ts,js}");

            var sb = new System.Text.StringBuilder("^");

            for (int i = 0; i < normalizedPattern.Length; i++)
            {
                char c = normalizedPattern[i];

                if (c == '*')
                {
                    bool isDoubleStar = i + 1 < normalizedPattern.Length && normalizedPattern[i + 1] == '*';
                    if (isDoubleStar)
                    {
                        bool followedBySlash = i + 2 < normalizedPattern.Length && normalizedPattern[i + 2] == '/';
                        if (followedBySlash)
                        {
                            sb.Append("(?:.*/)?");
                            i += 2;
                        }
                        else
                        {
                            sb.Append(".*");
                            i += 1;
                        }
                    }
                    else
                    {
                        sb.Append("[^/]*");
                    }
                    continue;
                }

                if (c == '?')
                {
                    sb.Append("[^/]");
                    continue;
                }

                if (c == '[')
                {
                    int close = normalizedPattern.IndexOf(']', i + 1);
                    if (close < 0)
                        throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: unclosed glob character class");
                    var content = normalizedPattern.Substring(i + 1, close - i - 1);
                    if (content.Length == 0)
                        throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: empty glob character class");
                    bool negate = content[0] == '!' || content[0] == '^';
                    if (negate) content = content.Substring(1);
                    if (content.Length == 0)
                        throw new ArgumentException("REGEX_INVALID_OR_TIMEOUT: empty glob character class");
                    sb.Append("[");
                    if (negate) sb.Append("^");
                    foreach (char classChar in content)
                    {
                        if (classChar == '\\' || classChar == ']' || classChar == '^')
                            sb.Append("\\");
                        sb.Append(classChar);
                    }
                    sb.Append("]");
                    i = close;
                    continue;
                }

                if (c == '/')
                {
                    sb.Append("[/\\\\]");
                    continue;
                }

                sb.Append(Regex.Escape(c.ToString()));
            }

            sb.Append("$");
            return new Regex(sb.ToString(), RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(RegexTimeoutMs));
        }

        private static string MakeRelativePath(string rootPath, string fullPath)
        {
            string relativePath = fullPath.Substring(rootPath.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return relativePath.Replace("\\", "/");
        }
    }
}
