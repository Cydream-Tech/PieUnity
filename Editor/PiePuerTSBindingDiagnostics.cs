using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Pie.Editor
{
    public static partial class PiePuerTSBindingGenerator
    {
        private const int DiagnosticVersion = 1;
        private const int MaxDiagnosticInputs = 32768;
        private const int MaxLoggedDifferences = 12;
        private static readonly string DomainId = Guid.NewGuid().ToString("N");
        private static string _compilationCause;

        [Serializable]
        private sealed class DiagnosticInput
        {
            public string id;
            public string hash;
        }

        [Serializable]
        private sealed class FingerprintDiagnostics
        {
            public int version;
            public string fingerprint;
            public int totalInputs;
            public bool truncated;
            public DiagnosticInput[] inputs;
        }

        [Serializable]
        private sealed class StampDiagnosticsEnvelope
        {
            public FingerprintDiagnostics diagnostics = null; // Assigned by JsonUtility.
        }

        private sealed class FingerprintSnapshot
        {
            public string fingerprint;
            public FingerprintDiagnostics diagnostics;
        }

        [Serializable]
        internal sealed class InputDifference
        {
            public string id;
            public int storedCount;
            public int currentCount;
            public string storedHash;
            public string currentHash;
        }

        [Serializable]
        internal sealed class FreshnessStatus
        {
            public int version = DiagnosticVersion;
            public bool stale = true;
            public string reason = "not-evaluated";
            public string stage = "initial";
            public string domain = DomainId;
            public bool compilationRequired;
            public string compilationCause;
            public bool compiling;
            public bool updating;
            public bool playing;
            public bool strict;
            public bool autoGenerateEnabled;
            public bool buildGateEnabled;
            public string activeTarget;
            public string selectedGroup;
            public string outputDirectory = "not-evaluated";
            public string stampPath = "not-evaluated";
            public string requiredOutputs = "not-checked";
            public string outputManifest = "not-checked";
            public string expectedSchema = PipelineSchema;
            public string storedSchema = "not-checked";
            public string storedFingerprint = "not-evaluated";
            public string currentFingerprint = "not-evaluated";
            public string detail;
            public string errorType;
            public int recordedOutputCount = -1;
            public int actualOutputCount = -1;
            public string inputDiagnostics = "not-evaluated";
            public int inputDifferenceCount;
            public int omittedInputDifferences;
            public InputDifference[] inputDifferences;
            internal Exception error;
        }

        private static void MarkCompilationRequired(string cause)
        {
            if (!_requiresCompilation) _compilationCause = cause;
            _requiresCompilation = true;
        }

        private static string HashText(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? "")))
                    .Replace("-", "").ToLowerInvariant();
        }

        // Diagnostics are a projection of the very same pre-generation inputs.
        // They are never used as authority, and never change the v2 fingerprint.
        private static FingerprintDiagnostics CaptureInputDiagnostics(string fingerprint,
            List<string> names, List<string> inputs, string playerDefines, string puertsVersion, bool disabled)
        {
            var records = new List<DiagnosticInput>();
            Action<string, string> component = (id, value) => records.Add(new DiagnosticInput { id = id, hash = HashText(value) });
            component("component:bindings", string.Join("\n", names));
            component("component:schema", PipelineSchema);
            component("component:target", EditorUserBuildSettings.activeBuildTarget.ToString());
            component("component:selected-group", EditorUserBuildSettings.selectedBuildTargetGroup.ToString());
            component("component:player-defines", playerDefines);
            component("component:unity-version", Application.unityVersion);
            component("component:puerts-version", puertsVersion);
            component("component:mode", "fullwrapper");
            component("component:disable-optimization", disabled ? "true" : "false");
            var assemblies = new List<string>();
            var files = new List<string>();
            foreach (var input in inputs)
            {
                var split = input.StartsWith("file:", StringComparison.Ordinal)
                    ? input.LastIndexOf(':') : input.IndexOf(':', "assembly:".Length);
                if (input.StartsWith("file:", StringComparison.Ordinal))
                {
                    files.Add(input);
                    records.Add(new DiagnosticInput { id = input.Substring(0, split), hash = input.Substring(split + 1) });
                }
                else
                {
                    assemblies.Add(input);
                    component(input.Substring(0, split), input.Substring(split + 1));
                }
            }
            component("component:compilation-assemblies", string.Join("\n", assemblies));
            component("component:input-files", string.Join("\n", files));
            records.Sort((a, b) => {
                var order = StringComparer.Ordinal.Compare(a.id, b.id);
                return order != 0 ? order : StringComparer.Ordinal.Compare(a.hash, b.hash);
            });
            var total = records.Count;
            if (records.Count > MaxDiagnosticInputs) records.RemoveRange(MaxDiagnosticInputs, records.Count - MaxDiagnosticInputs);
            return new FingerprintDiagnostics { version = DiagnosticVersion, fingerprint = fingerprint,
                totalInputs = total, truncated = total > records.Count, inputs = records.ToArray() };
        }

        internal static FreshnessStatus GetFreshnessStatus()
        {
            TryReadPolicyFlags(out var autoGenerateEnabled, out var buildGateEnabled);
            var status = new FreshnessStatus {
                compilationRequired = _requiresCompilation,
                compilationCause = _requiresCompilation ? _compilationCause : "none",
                compiling = EditorApplication.isCompiling, updating = EditorApplication.isUpdating,
                playing = EditorApplication.isPlayingOrWillChangePlaymode, strict = IsStrict(),
                autoGenerateEnabled = autoGenerateEnabled, buildGateEnabled = buildGateEnabled,
                activeTarget = EditorUserBuildSettings.activeBuildTarget.ToString(),
                selectedGroup = EditorUserBuildSettings.selectedBuildTargetGroup.ToString(),
            };
            try
            {
                status.stage = "compilation";
                if (_requiresCompilation) { status.reason = "compile-required"; return status; }
                status.stage = "required-outputs";
                var output = GetOutputDirectory();
                status.outputDirectory = Bounded(Path.GetFullPath(output));
                foreach (var relative in RequiredOutputs)
                {
                    var file = Path.Combine(output, relative);
                    status.detail = relative;
                    if (!File.Exists(file)) { status.requiredOutputs = "missing-or-inaccessible"; status.reason = "required-output-missing"; return status; }
                    if (new FileInfo(file).Length == 0) { status.requiredOutputs = "empty"; status.reason = "required-output-empty"; return status; }
                }
                status.detail = null;
                status.requiredOutputs = "present";
                status.stage = "stamp-read";
                var stampPath = Path.Combine(output, StampFileName);
                status.stampPath = Bounded(Path.GetFullPath(stampPath));
                if (!File.Exists(stampPath)) { status.reason = "stamp-missing-or-inaccessible"; return status; }
                var json = File.ReadAllText(stampPath);
                status.stage = "stamp-parse";
                var stamp = JsonUtility.FromJson<Stamp>(json);
                if (stamp == null) { status.reason = "stamp-null"; return status; }
                status.storedSchema = Bounded(stamp.schema);
                status.storedFingerprint = Bounded(stamp.fingerprint);
                status.stage = "schema";
                if (stamp.schema != PipelineSchema) { status.reason = "schema-mismatch"; return status; }
                status.stage = "output-manifest";
                if (stamp.outputs == null) { status.reason = "output-records-null"; status.outputManifest = "invalid"; return status; }
                var actual = CaptureOutputs(output);
                status.recordedOutputCount = stamp.outputs.Length;
                status.actualOutputCount = actual.Length;
                if (stamp.outputs.Length != actual.Length) { status.reason = "output-count-mismatch"; status.outputManifest = "mismatch"; return status; }
                for (var i = 0; i < actual.Length; i++)
                {
                    var recorded = stamp.outputs[i];
                    status.detail = "index=" + i + " recorded=" + Bounded(recorded == null ? null : recorded.path) + " actual=" + Bounded(actual[i].path);
                    if (recorded == null) { status.reason = "output-record-null"; status.outputManifest = "invalid"; return status; }
                    if (recorded.path != actual[i].path) { status.reason = "output-path-mismatch"; status.outputManifest = "mismatch"; return status; }
                    if (recorded.hash != actual[i].hash) { status.reason = "output-hash-mismatch"; status.outputManifest = "mismatch"; return status; }
                }
                status.detail = null;
                status.outputManifest = "match";
                status.stage = "fingerprint";
                var current = CaptureFingerprint();
                status.currentFingerprint = current.fingerprint;
                if (!string.Equals(stamp.fingerprint, current.fingerprint, StringComparison.Ordinal))
                {
                    status.reason = "fingerprint-mismatch";
                    // Optional metadata must never replace the actual decision.
                    try
                    {
                        var envelope = JsonUtility.FromJson<StampDiagnosticsEnvelope>(json);
                        AddInputDifferences(status, envelope == null ? null : envelope.diagnostics, current.diagnostics);
                    }
                    catch { status.inputDiagnostics = "invalid-metadata"; }
                    return status;
                }
                status.stale = false;
                status.reason = "fresh";
                return status;
            }
            catch (Exception ex)
            {
                status.reason = status.stage + "-error";
                status.errorType = ex.GetType().FullName;
                status.error = ex;
                var missing = ex as FileNotFoundException;
                if (missing != null) status.detail = Bounded(Path.GetFileName(missing.FileName));
                return status;
            }
        }

        private static SortedDictionary<string, List<string>> GroupInputs(DiagnosticInput[] inputs)
        {
            if (inputs == null || inputs.Length > MaxDiagnosticInputs) throw new InvalidOperationException("Invalid diagnostic input manifest.");
            var result = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                if (input == null || string.IsNullOrEmpty(input.id) || input.hash == null || input.hash.Length != 64)
                    throw new InvalidOperationException("Invalid diagnostic input entry.");
                foreach (var character in input.hash)
                    if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f')))
                        throw new InvalidOperationException("Invalid diagnostic digest.");
                List<string> hashes;
                if (!result.TryGetValue(input.id, out hashes)) result.Add(input.id, hashes = new List<string>());
                hashes.Add(input.hash);
            }
            foreach (var hashes in result.Values) hashes.Sort(StringComparer.Ordinal);
            return result;
        }

        private static void AddInputDifferences(FreshnessStatus status, FingerprintDiagnostics stored, FingerprintDiagnostics current)
        {
            if (stored == null) { status.inputDiagnostics = "unavailable-legacy-stamp"; return; }
            if (stored.version != DiagnosticVersion || stored.fingerprint != status.storedFingerprint)
            { status.inputDiagnostics = "unsupported-or-inconsistent-metadata"; return; }
            var before = GroupInputs(stored.inputs);
            var after = GroupInputs(current.inputs);
            var keys = new SortedSet<string>(before.Keys, StringComparer.Ordinal);
            keys.UnionWith(after.Keys);
            var differences = new List<InputDifference>();
            var count = 0;
            foreach (var key in keys)
            {
                List<string> a, b;
                if (!before.TryGetValue(key, out a)) a = new List<string>();
                if (!after.TryGetValue(key, out b)) b = new List<string>();
                var oldValue = string.Join("\n", a);
                var newValue = string.Join("\n", b);
                if (a.Count == b.Count && oldValue == newValue) continue;
                count++;
                if (differences.Count < MaxLoggedDifferences)
                    differences.Add(new InputDifference { id = Bounded(key), storedCount = a.Count, currentCount = b.Count,
                        storedHash = a.Count == 1 ? a[0] : HashText(oldValue), currentHash = b.Count == 1 ? b[0] : HashText(newValue) });
            }
            status.inputDiagnostics = stored.truncated || current.truncated ? "partial-truncated-manifest" : "available";
            status.inputDifferenceCount = count;
            status.omittedInputDifferences = count - differences.Count;
            status.inputDifferences = differences.ToArray();
        }

        private static string Bounded(string text)
        {
            if (text == null) return null;
            return text.Length <= 256 ? text : text.Substring(0, 256) + "...[truncated]";
        }

        internal static void LogFreshness(FreshnessStatus status, string caller)
        {
            // JsonUtility escapes control characters; a hostile file/assembly
            // name cannot inject another log record. Do not dump file contents,
            // define values, environment values or all manifest entries.
            try { Debug.Log("PIE-PUERTS-STATUS caller=" + caller + " " + JsonUtility.ToJson(status)); }
            catch { /* Reporting must neither mask the original failure nor grant freshness. */ }
        }

        /// <summary>Read-only diagnostic entry. Never generates, repairs defines or refreshes.</summary>
        public static void CheckFreshnessBatch()
        {
            var status = GetFreshnessStatus();
            LogFreshness(status, "batch-check");
            var busy = status.compiling || status.updating || status.playing;
            Debug.Log(status.stale || busy ? "PIE-PUERTS-CHECK-FAIL" : "PIE-PUERTS-CHECK-OK");
            EditorApplication.Exit(status.stale ? 1 : busy ? 2 : 0);
        }
    }
}
