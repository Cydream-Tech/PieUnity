using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Pie
{
    internal static class PieVoiceHttpClient
    {
        // Uploads go through PieSafeHttpClient (UnityWebRequest on the main
        // thread): HttpClient + multipart hangs indefinitely in IL2CPP player
        // builds (dogfood 3.0: voice uploads never completed and the 120s
        // CancelAfter never fired, while the same flow works in the editor).
        // UnityWebRequest is the supported stack on every player platform.
        internal static async Task<string> TranscribeAsync(
            PieVoiceOptions options,
            byte[] audioBytes,
            string mimeType,
            string sourceName,
            CancellationToken cancellationToken)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            if (audioBytes == null || audioBytes.Length == 0)
                throw new ArgumentException("Audio payload is empty.", nameof(audioBytes));

            var url = BuildTranscribeUrl(options.ApiBaseUrl);
            var sections = new List<IMultipartFormSection>
            {
                new MultipartFormFileSection("file", audioBytes,
                    string.IsNullOrWhiteSpace(sourceName) ? "recording.wav" : sourceName,
                    string.IsNullOrWhiteSpace(mimeType) ? "audio/wav" : mimeType),
            };
            AddSection(sections, "mode", ToApiValue(options.Mode));
            AddSection(sections, "context_hint", ToApiValue(options.ContextHint));
            AddSection(sections, "tone", ToApiValue(options.Tone));
            AddOptionalSection(sections, "language", options.Language, false);
            AddOptionalSection(sections, "target_language", options.TargetLanguage, true);
            AddOptionalSection(sections, "preserve_terms", options.PreserveTerms, false);
            AddOptionalSection(sections, "asr_model", options.AsrModel, false);
            AddOptionalSection(sections, "llm_model", options.LlmModel, false);
            var headers = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + NormalizeBearerToken(options.VirtualKey),
                ["Accept"] = "application/json",
            };
            var timeoutSeconds = Math.Max(1, options.TimeoutSeconds);

            try
            {
                return await PieSafeHttpClient
                    .UploadMultipartAsync(url, sections, headers, timeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (PieHttpException httpError)
            {
                throw new PieVoiceHttpException(httpError.StatusCode, httpError.ResponseBody);
            }
        }

        private static void AddSection(List<IMultipartFormSection> sections, string name, string value)
        {
            sections.Add(new MultipartFormDataSection(name, value ?? ""));
        }

        private static void AddOptionalSection(List<IMultipartFormSection> sections, string name, string value, bool skipNone)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            var normalized = value.Trim();
            if (skipNone && string.Equals(normalized, "none", StringComparison.OrdinalIgnoreCase))
                return;
            sections.Add(new MultipartFormDataSection(name, normalized));
        }

        internal static string ToApiValue(PieVoiceMode mode)
        {
            switch (mode)
            {
                case PieVoiceMode.Clean:
                case PieVoiceMode.Raw:
                    return "clean";
                case PieVoiceMode.Compose:
                    return "compose";
                default:
                    return "structure";
            }
        }

        internal static string ToApiValue(PieVoiceContextHint contextHint)
        {
            switch (contextHint)
            {
                case PieVoiceContextHint.Chat:
                    return "chat";
                case PieVoiceContextHint.Email:
                    return "email";
                case PieVoiceContextHint.Support:
                    return "support";
                case PieVoiceContextHint.Note:
                    return "note";
                case PieVoiceContextHint.Code:
                    return "code";
                case PieVoiceContextHint.Social:
                    return "social";
                default:
                    return "task";
            }
        }

        internal static string ToApiValue(PieVoiceTone tone)
        {
            switch (tone)
            {
                case PieVoiceTone.Neutral:
                    return "neutral";
                case PieVoiceTone.Casual:
                    return "casual";
                case PieVoiceTone.Formal:
                    return "formal";
                case PieVoiceTone.Polite:
                    return "polite";
                default:
                    return "concise";
            }
        }

        // Shared canonical HTTP(S) base URL grammar aligned with models.schema.json and CLI voice-config-validation.ts.
        // Uses \A and \z (not ^ / $) because .NET $ matches before a trailing LF.
        private const string DecOctetPattern = @"(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])";
        private const string Ipv4HostPattern = DecOctetPattern + @"(?:\." + DecOctetPattern + @"){3}";
        private const string H16Pattern = @"[0-9A-Fa-f]{1,4}";
        private const string Ls32Pattern = @"(?:" + H16Pattern + ":" + H16Pattern + "|" + Ipv4HostPattern + ")";
        private const string Ipv6HostPattern =
            @"(?:(?:" + H16Pattern + @":){6}" + Ls32Pattern
            + @"|::(?:" + H16Pattern + @":){5}" + Ls32Pattern
            + @"|(?:" + H16Pattern + @")?::(?:" + H16Pattern + @":){4}" + Ls32Pattern
            + @"|(?:(?:" + H16Pattern + @":){0,1}" + H16Pattern + @")?::(?:" + H16Pattern + @":){3}" + Ls32Pattern
            + @"|(?:(?:" + H16Pattern + @":){0,2}" + H16Pattern + @")?::(?:" + H16Pattern + @":){2}" + Ls32Pattern
            + @"|(?:(?:" + H16Pattern + @":){0,3}" + H16Pattern + @")?::" + H16Pattern + @":" + Ls32Pattern
            + @"|(?:(?:" + H16Pattern + @":){0,4}" + H16Pattern + @")?::" + Ls32Pattern
            + @"|(?:(?:" + H16Pattern + @":){0,5}" + H16Pattern + @")?::" + H16Pattern
            + @"|(?:(?:" + H16Pattern + @":){0,6}" + H16Pattern + @")?::)";
        private const string DnsLabelPattern = @"(?![xX][nN]--)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?";
        private const string DnsFinalLabelPattern = @"(?!(?:[0-9]+|0[xX][0-9A-Fa-f]*)(?:[:/]|\z))(?![xX][nN]--)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?";
        private const string DnsHostPattern = @"(?:" + DnsLabelPattern + @"\.)*" + DnsFinalLabelPattern;
        private const string PortPattern = @"(?::(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5]))?";
        private const string PathPattern = @"(?:/(?:[A-Za-z0-9._~!$&'()*+,;=:@-]|%[0-9A-Fa-f]{2})*)*";

        internal const int MaxApiBaseUrlLength = 2048;

        private static readonly Regex VoiceApiBaseUrlRegex = new Regex(
            @"\Ahttps?://(?:\[" + Ipv6HostPattern + @"\]|" + Ipv4HostPattern + "|" + DnsHostPattern + ")" + PortPattern + PathPattern + @"\z",
            RegexOptions.CultureInvariant);

        internal static bool TryNormalizeApiBaseUrl(string apiBaseUrl, out string normalizedBaseUrl, out string errorMessage)
        {
            normalizedBaseUrl = "";
            if (string.IsNullOrWhiteSpace(apiBaseUrl))
            {
                errorMessage = "Voice API base URL is required. Set ApiBaseUrl or configure \"voice.apiBaseUrl\" in ~/.pie/models.json.";
                return false;
            }
            if (apiBaseUrl.Length > MaxApiBaseUrlLength || !VoiceApiBaseUrlRegex.IsMatch(apiBaseUrl))
            {
                errorMessage = "Voice API base URL must be a canonical lowercase http(s):// URL (at most 2048 chars) without whitespace, userinfo, query, fragment, or backslashes.";
                return false;
            }
            if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var uri)
                || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                    && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
                || string.IsNullOrWhiteSpace(uri.Host)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
            {
                errorMessage = "Voice API base URL must be a canonical lowercase http(s):// URL without whitespace, userinfo, query, fragment, or backslashes.";
                return false;
            }
            normalizedBaseUrl = apiBaseUrl.TrimEnd('/');
            errorMessage = "";
            return true;
        }

        internal static string BuildTranscribeUrl(string apiBaseUrl)
        {
            if (!TryNormalizeApiBaseUrl(apiBaseUrl, out var normalizedBaseUrl, out var errorMessage))
                throw new ArgumentException(errorMessage, nameof(apiBaseUrl));
            return normalizedBaseUrl + "/voice/transcribe";
        }

        private static string NormalizeBearerToken(string virtualKey)
        {
            var token = (virtualKey ?? "").Trim();
            if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                token = token.Substring("Bearer ".Length).Trim();
            return token;
        }

    }

    internal sealed class PieVoiceHttpException : Exception
    {
        internal int StatusCode { get; private set; }
        internal string ResponseBody { get; private set; }

        internal PieVoiceHttpException(int statusCode, string responseBody)
            : base($"Voice transcription failed with HTTP {statusCode}: {TrimResponseBody(responseBody)}")
        {
            StatusCode = statusCode;
            ResponseBody = responseBody ?? "";
        }

        private static string TrimResponseBody(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return "";
            body = body.Trim();
            return body.Length <= 500 ? body : body.Substring(0, 500) + "...";
        }
    }
}
