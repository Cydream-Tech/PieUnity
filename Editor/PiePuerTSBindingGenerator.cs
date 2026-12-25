using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Compilation;
using UnityEngine;

namespace Pie.Editor
{
    /// <summary>
    /// Generates PuerTS xIl2cpp static bindings for the merged [Configure]
    /// surface (pie-unity preset + any host [Configure] classes), tracks
    /// freshness with a stamp file next to the generated code, and owns the
    /// PUERTS_DISABLE_IL2CPP_OPTIMIZATION define rule:
    ///
    ///   generated bindings present  => REMOVE the disable define (optimize)
    ///   generated bindings absent   => ADD the disable define (explicit
    ///                                  reflection fallback, the historically
    ///                                  predictable mode)
    ///
    /// The rule exists because RegisterInfo_Gen.cs references legacy Wrap
    /// classes when optimization is disabled; a stale disable define plus
    /// generated code breaks project compilation (dogfood spike finding).
    ///
    /// Entry points:
    ///   menu   Tools/Pie/PuerTS Bindings/Generate (xIl2cpp, full wrapper)
    ///   menu   Tools/Pie/PuerTS Bindings/Show Status
    ///   batch  -executeMethod Pie.Editor.PiePuerTSBindingGenerator.GenerateAllBatch
    ///   code   PiePuerTSBindingGenerator.GenerateAll()
    /// </summary>
    public static partial class PiePuerTSBindingGenerator
    {
        public const string DisableOptimizationDefine = "PUERTS_DISABLE_IL2CPP_OPTIMIZATION";
        public const string InputSystemDefine = "ENABLE_INPUT_SYSTEM";
        public const string InputSystemPackageName = "com.unity.inputsystem";
        public const string StampFileName = "pie-puerts-stamp.json";
        public const string RegisterInfoFileName = "RegisterInfo_Gen.cs";

        private const string PipelineSchema = "pie-xil2cpp-fullwrapper-v2";
        private static bool _requiresCompilation;

        internal static bool IsSupportedTargetGroup(BuildTargetGroup group) =>
            group == BuildTargetGroup.Standalone || group == BuildTargetGroup.Android;

        internal static bool IsDedicatedServerSubtarget(BuildTargetGroup group, int subtarget) =>
            group == BuildTargetGroup.Standalone && subtarget == (int)StandaloneBuildSubtarget.Server;

        internal static NamedBuildTarget ActiveNamedBuildTarget =>
            NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget));

        [Serializable]
        private class OutputHash
        {
            public string path;
            public string hash;
        }

        [Serializable]
        private class Stamp
        {
            public string fingerprint;
            public string unityVersion;
            public string puertsVersion;
            public string mode;
            public string generatedUtc;
            public string schema;
            public OutputHash[] outputs;
        }

        [Serializable]
        private sealed class StampWithDiagnostics : Stamp
        {
            public FingerprintDiagnostics diagnostics;
        }

        // ── generation ──────────────────────────────────────────────────

        /// <summary>
        /// Run the full-wrapper xIl2cpp generation (wrappers + extension infos
        /// + link.xml + c plugin + register info), write the freshness stamp,
        /// and apply the optimization define rule. Throws on failure.
        /// </summary>
        public static void GenerateAll()
        {
            EnsureEditorReady();
            EnsureSupportedPolicy();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = CaptureFingerprint();
            var fingerprint = snapshot.fingerprint;
            var managedBefore = CaptureManagedOutputs();
            Exception generationError = null;
            try
            {
                PuertsIl2cpp.Editor.Generator.UnityMenu.GenV2();
                WriteStamp(snapshot, "fullwrapper");
                ApplyDefineRule(ActiveNamedBuildTarget);
            }
            catch (Exception ex)
            {
                generationError = ex;
                throw;
            }
            finally
            {
                // Record managed changes before Refresh queues compilation;
                // preserve the primary error if either cleanup operation fails.
                var cleanupErrors = new List<Exception>();
                try
                {
                    if (ManagedOutputsChanged(managedBefore, CaptureManagedOutputs()))
                        MarkCompilationRequired("generated-csharp-changed");
                }
                catch (Exception ex)
                {
                    MarkCompilationRequired("managed-capture-error");
                    cleanupErrors.Add(ex);
                }
                try { AssetDatabase.Refresh(); }
                catch (Exception ex)
                {
                    MarkCompilationRequired("refresh-error");
                    cleanupErrors.Add(ex);
                }
                if (cleanupErrors.Count != 0)
                {
                    if (generationError != null) cleanupErrors.Insert(0, generationError);
                    throw new AggregateException("PuerTS generation/cleanup failed.", cleanupErrors);
                }
            }
            Debug.Log($"[Pie] PuerTS bindings generated ({sw.ElapsedMilliseconds} ms, fingerprint {fingerprint}).");
        }

        private sealed class PreparationNotReadyException : InvalidOperationException
        {
            public PreparationNotReadyException(string reason) : base(reason) { }
        }

        private static void EnsureEditorReady()
        {
            if (_requiresCompilation)
                throw new PreparationNotReadyException("Generated scripts or defines changed in this domain; reopen Unity and complete compilation before preparing again.");
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new PreparationNotReadyException("Exit Play mode and complete script compilation/asset import before preparing bindings.");
        }

        private static void ExitBatchNotReady(string reason)
        {
            Debug.LogWarning("PIE-PUERTS-GEN-NOT-READY: " + reason
                + " Reopen the same workspace, allow compilation, and retry GenerateAllBatch with the same -buildTarget and final build settings; do not build yet.");
            LogFreshness(GetFreshnessStatus(), "batch-not-ready");
            EditorApplication.Exit(2);
        }

        /// <summary>
        /// Prepare or verify a compiled binding set. Exit 2 requires a fresh
        /// compiled process; exit 0 never regenerates an already-fresh set.
        /// </summary>
        public static void GenerateAllBatch()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                EnsureEditorReady();
                EnsureSupportedPolicy();
                var initial = GetFreshnessStatus();
                if (initial.stale)
                {
                    LogFreshness(initial, "batch-initial");
                    GenerateAll();
                }
                else
                    ApplyDefineRule(ActiveNamedBuildTarget);
                if (_requiresCompilation || EditorApplication.isCompiling || EditorApplication.isUpdating || IsStale())
                {
                    ExitBatchNotReady("Bindings still require compilation or their inputs changed during preparation.");
                    return;
                }
                Debug.Log($"PIE-PUERTS-GEN-OK ms={sw.ElapsedMilliseconds}");
                EditorApplication.Exit(0);
            }
            catch (PreparationNotReadyException ex)
            {
                ExitBatchNotReady(ex.Message);
            }
            catch (Exception ex)
            {
                Debug.LogError($"PIE-PUERTS-GEN-FAIL ms={sw.ElapsedMilliseconds} {ex}");
                EditorApplication.Exit(1);
            }
        }

        [MenuItem("Tools/Pie/PuerTS Bindings/Generate (xIl2cpp, full wrapper)")]
        private static void GenerateAllMenu()
        {
            try
            {
                GenerateAll();
            }
            catch (Exception ex)
            {
                Debug.LogError("[Pie] PuerTS binding generation failed: " + ex);
            }
        }

        [MenuItem("Tools/Pie/PuerTS Bindings/Show Status")]
        private static void ShowStatusMenu()
        {
            LogFreshness(GetFreshnessStatus(), "status-menu");
        }

        // ── freshness ───────────────────────────────────────────────────

        /// <summary>
        /// True when the generated bindings are missing, the stamp is missing,
        /// or the merged [Configure] surface / PuerTS version / Unity version
        /// changed since the last generation.
        /// </summary>
        public static bool IsStale()
        {
            var status = GetFreshnessStatus();
            if (status.stale) LogFreshness(status, "is-stale");
            return status.stale;
        }

        public static bool HasGeneratedBindings() => HasGeneratedBindings(GetOutputDirectory());

        private static bool HasGeneratedBindings(string outputDirectory)
        {
            foreach (var path in RequiredOutputs)
            {
                var file = Path.Combine(outputDirectory, path);
                if (!File.Exists(file) || new FileInfo(file).Length == 0)
                    return false;
            }
            return true;
        }

        public static string GetOutputDirectory()
        {
            return Puerts.Configure.GetCodeOutputDirectory();
        }

        public static string GetStampPath()
        {
            return Path.Combine(GetOutputDirectory(), StampFileName);
        }

        /// <summary>
        /// Conservative fingerprint of compiled target/defines, assembly-qualified
        /// bindings, compilation source files, external DLL references, configuration
        /// and generator resources. Generated outputs, metas and native output are
        /// excluded to avoid feedback loops. A define transition requires a new
        /// compiled editor session before output can be considered ready.
        /// </summary>
        public static string ComputeFingerprint() => CaptureFingerprint().fingerprint;

        private static FingerprintSnapshot CaptureFingerprint()
        {
            var tags = Puerts.Configure.GetConfigureByTags(new List<string> { "Puerts.BindingAttribute" });
            var names = new List<string>();
            List<KeyValuePair<object, int>> bindings;
            if (tags.TryGetValue("Puerts.BindingAttribute", out bindings) && bindings != null)
            {
                foreach (var entry in bindings)
                {
                    var type = entry.Key as Type;
                    if (type != null)
                        names.Add(type.AssemblyQualifiedName ?? type.FullName ?? type.Name);
                }
            }
            names.Sort(StringComparer.Ordinal);

            var puertsVersion = "unknown";
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(Puerts.JsEnv).Assembly);
            if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.version))
                puertsVersion = packageInfo.version;

            var activeTarget = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget));
            var disableDefinePresent = ContainsDefine(
                PlayerSettings.GetScriptingDefineSymbols(activeTarget) ?? "", DisableOptimizationDefine);
            var inputs = CollectInputHashes();
            var playerDefines = PlayerSettings.GetScriptingDefineSymbols(activeTarget);
            var raw = string.Join("\n", names)
                + "\nschema:" + PipelineSchema
                + "\ntarget:" + EditorUserBuildSettings.activeBuildTarget
                + "\nselectedGroup:" + EditorUserBuildSettings.selectedBuildTargetGroup
                + "\ndefines:" + playerDefines
                + "\ninputs:" + string.Join("\n", inputs)
                + "\npuerts:" + puertsVersion
                + "\nunity:" + Application.unityVersion
                + "\nmode:fullwrapper"
                + "\ndisableOptimizationDefine:" + (disableDefinePresent ? "true" : "false");
            var fingerprint = HashText(raw);
            var snapshot = new FingerprintSnapshot { fingerprint = fingerprint };
            try { snapshot.diagnostics = CaptureInputDiagnostics(fingerprint, names, inputs, playerDefines, puertsVersion, disableDefinePresent); }
            catch { /* Optional explanations must not change the authoritative fingerprint. */ }
            return snapshot;
        }

        private static void WriteStamp(FingerprintSnapshot snapshot, string mode)
        {
            var stamp = new StampWithDiagnostics
            {
                fingerprint = snapshot.fingerprint,
                diagnostics = snapshot.diagnostics,
                unityVersion = Application.unityVersion,
                puertsVersion = "",
                mode = mode,
                generatedUtc = DateTime.UtcNow.ToString("o"),
                schema = PipelineSchema,
                outputs = CaptureOutputs(),
            };
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(Puerts.JsEnv).Assembly);
            if (packageInfo != null)
                stamp.puertsVersion = packageInfo.version ?? "";

            Directory.CreateDirectory(GetOutputDirectory());
            File.WriteAllText(GetStampPath(), JsonUtility.ToJson(stamp, true));
        }

        // Known outputs of the pinned GenV2 full-wrapper pipeline. Also hash every
        // non-meta output, including additional wrapper shards and native files.
        private static readonly string[] RequiredOutputs =
        {
            RegisterInfoFileName, "ExtensionMethodInfos_Gen.cs", "link.xml",
            "Plugins/puerts_il2cpp/PuertsIl2cppWrapper.cpp",
            "Plugins/puerts_il2cpp/PuertsIl2cppWrapperDef0.cpp",
            "Plugins/puerts_il2cpp/PuertsIl2cppFieldWrapper.cpp",
            "Plugins/puerts_il2cpp/PuertsIl2cppBridge.cpp",
            "Plugins/puerts_il2cpp/PuertsValueType.h",
            "Plugins/puerts_il2cpp/unityenv_for_puerts.h",
            "Plugins/puerts_il2cpp/Puerts_il2cpp.cpp",
            "Plugins/puerts_il2cpp/TDataTrans.h",
            "Plugins/puerts_il2cpp/pesapi_adpt.c",
            "Plugins/puerts_il2cpp/pesapi.h",
            "Plugins/puerts_il2cpp/pesapi_webgl.h",
            "Plugins/puerts_il2cpp/pesapi_webgl.cpp"
        };

        private static string HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static Dictionary<string, string> CaptureManagedOutputs()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var root = Path.GetFullPath(GetOutputDirectory()).TrimEnd(Path.DirectorySeparatorChar);
            if (!Directory.Exists(root))
                return result;
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    result.Add(file.Substring(root.Length + 1).Replace('\\', '/'), HashFile(file));
            return result;
        }

        private static bool ManagedOutputsChanged(Dictionary<string, string> before, Dictionary<string, string> after)
        {
            if (before.Count != after.Count)
                return true;
            foreach (var entry in before)
            {
                string hash;
                if (!after.TryGetValue(entry.Key, out hash) || entry.Value != hash)
                    return true;
            }
            return false;
        }

        private static bool IsUnder(string path, string directory)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar).StartsWith(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static OutputHash[] CaptureOutputs(string outputDirectory = null)
        {
            outputDirectory = outputDirectory ?? GetOutputDirectory();
            if (!HasGeneratedBindings(outputDirectory))
                throw new InvalidOperationException("GenV2 did not produce the required managed/link/native outputs. Check the PuerTS version and output configuration.");
            var root = Path.GetFullPath(outputDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.Ordinal);
            var outputs = new List<OutputHash>();
            var stampPath = Path.Combine(root, StampFileName);
            foreach (var file in files)
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || file == stampPath)
                    continue;
                outputs.Add(new OutputHash { path = file.Substring(root.Length + 1).Replace('\\', '/'), hash = HashFile(file) });
            }
            return outputs.ToArray();
        }

        private static string ResolveInputPath(string path)
        {
            var normalized = path.Replace('\\', '/');
            if (normalized.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(normalized);
                if (package != null)
                    return Path.GetFullPath(Path.Combine(package.resolvedPath, normalized.Substring(("Packages/" + package.name + "/").Length)));
            }
            return Path.GetFullPath(path);
        }

        private static List<string> CollectInputHashes()
        {
            var inputs = new List<string>();
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // PuerTS resolves this by scanning all loaded types; resolve once,
            // not once per source file (thousands of scans can take minutes).
            var outputDirectory = GetOutputDirectory();
            var assemblies = new List<UnityEditor.Compilation.Assembly>(CompilationPipeline.GetAssemblies(AssembliesType.Editor));
            assemblies.AddRange(CompilationPipeline.GetAssemblies(AssembliesType.Player));
            var scriptOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in assemblies)
                scriptOutputs.Add(Path.GetFileName(assembly.outputPath));
            foreach (var assembly in assemblies)
            {
                var defines = (string[])assembly.defines.Clone();
                Array.Sort(defines, StringComparer.Ordinal);
                inputs.Add("assembly:" + assembly.name + ":" + string.Join(";", defines));
                foreach (var file in assembly.sourceFiles) files.Add(ResolveInputPath(file));
                foreach (var reference in assembly.compiledAssemblyReferences)
                    if (!scriptOutputs.Contains(Path.GetFileName(reference))) files.Add(Path.GetFullPath(reference));
                var asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(assembly.name);
                if (!string.IsNullOrEmpty(asmdef)) files.Add(ResolveInputPath(asmdef));
            }
            // Bound inputs only: never recursively scan all Assets/package trees
            // (local packages can contain node_modules and rebaked scene assets).
            // Arbitrary external data read by custom Configure code requires an
            // explicit regeneration; it cannot be inferred from the compiler graph.
            foreach (var path in new[] { "Packages/manifest.json", "Packages/packages-lock.json", "ProjectSettings/ProjectSettings.asset" })
                if (File.Exists(path)) files.Add(Path.GetFullPath(path));
            foreach (var package in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
            {
                var manifest = Path.Combine(package.resolvedPath, "package.json");
                if (File.Exists(manifest)) files.Add(Path.GetFullPath(manifest));
                if (package.name != "com.tencent.puerts.core") continue;
                var resources = Path.Combine(package.resolvedPath, "Editor", "Resources");
                if (Directory.Exists(resources))
                    foreach (var template in Directory.GetFiles(resources, "*", SearchOption.AllDirectories))
                        if (!template.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                            files.Add(Path.GetFullPath(template));
            }
            foreach (var file in files)
            {
                if (IsUnder(file, outputDirectory) || file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                    || file.Replace('\\', '/').IndexOf("/Plugins/puerts_il2cpp/", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                // Content identity avoids machine-specific absolute paths in committed stamps.
                inputs.Add("file:" + Path.GetFileName(file) + ":" + HashFile(file));
            }
            inputs.Sort(StringComparer.Ordinal);
            return inputs;
        }

        public static bool IsStrict()
        {
            var value = Environment.GetEnvironmentVariable("PIE_PUERTS_GEN_STRICT");
            return string.Equals(value, "1", StringComparison.Ordinal)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        public static void EnsureSupportedPolicy()
        {
            var activeGroup = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            if (activeGroup == BuildTargetGroup.Standalone && EditorUserBuildSettings.standaloneBuildSubtarget == StandaloneBuildSubtarget.Server)
                throw new InvalidOperationException("[Pie] Standalone Dedicated Server builds are unsupported for xIl2cpp binding generation. Switch to Standalone Player or Android before generating.");
            if (!IsSupportedTargetGroup(activeGroup) || EditorUserBuildSettings.selectedBuildTargetGroup != activeGroup)
                throw new InvalidOperationException("[Pie] xIl2cpp generation requires a matching active/selected Standalone or Android target. Switch -buildTarget and let Unity compile before generating. iOS/WebGL/consoles are unsupported; no reflection fallback is guaranteed.");
            foreach (var assembly in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
                foreach (var define in assembly.defines)
                    if (define == "CPP_OUTPUT_TO_NATIVE_SRC" || define == "PUERTS_CPP_OUTPUT_TO_UPM")
                        throw new InvalidOperationException("[Pie] External native output is unsupported. Remove CPP_OUTPUT_TO_NATIVE_SRC / PUERTS_CPP_OUTPUT_TO_UPM and recompile before generation.");
            var defines = PlayerSettings.GetScriptingDefineSymbols(ActiveNamedBuildTarget) ?? "";
            if (ContainsDefine(defines, "CPP_OUTPUT_TO_NATIVE_SRC") || ContainsDefine(defines, "PUERTS_CPP_OUTPUT_TO_UPM"))
                throw new InvalidOperationException("[Pie] Remove external native-output defines and recompile before generation.");
            if (!IsUnder(GetOutputDirectory(), Application.dataPath))
                throw new InvalidOperationException("[Pie] CodeOutputDirectory must be a dedicated directory inside Assets (normally Assets/Gen), not an external directory or Assets itself.");
            EnsureInputSystemDefinesConsistent();
        }

        internal static bool TryReadActiveInputHandler(string projectSettingsPath, out int activeInputHandler)
        {
            activeInputHandler = -1;
            if (string.IsNullOrEmpty(projectSettingsPath) || !File.Exists(projectSettingsPath))
                return false;
            try
            {
                using (var reader = new StreamReader(projectSettingsPath, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        var trimmed = line.Trim();
                        const string Prefix = "activeInputHandler:";
                        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                        var raw = trimmed.Substring(Prefix.Length).Trim();
                        if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
                        {
                            activeInputHandler = parsed;
                            return true;
                        }
                        return false;
                    }
                }
            }
            catch
            {
                // Binary ProjectSettings.asset or unreadable file falls back to cross-assembly check.
            }
            return false;
        }

        internal static string GetProjectSettingsAssetPath()
        {
            var dataPath = Application.dataPath;
            if (!string.IsNullOrEmpty(dataPath))
            {
                var projectRoot = Path.GetDirectoryName(dataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(projectRoot))
                    return Path.Combine(projectRoot, "ProjectSettings", "ProjectSettings.asset");
            }
            return "ProjectSettings/ProjectSettings.asset";
        }

        private static bool TryReadActiveInputHandlerFromUnity(out int activeInputHandler)
        {
            activeInputHandler = -1;
#if UNITY_EDITOR
            try
            {
                var assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset");
                if (assets != null && assets.Length > 0 && assets[0] != null)
                {
                    var so = new SerializedObject(assets[0]);
                    var prop = so.FindProperty("activeInputHandler");
                    if (prop != null && prop.propertyType == SerializedPropertyType.Integer)
                    {
                        activeInputHandler = prop.intValue;
                        return true;
                    }
                }
            }
            catch
            {
                // Fall back to YAML reader / cross-assembly check.
            }
#endif
            return false;
        }

        internal static string[] FindMissingInputSystemDefineAssemblies()
        {
            var editorAssemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor) ?? Array.Empty<UnityEditor.Compilation.Assembly>();
            var playerAssemblies = CompilationPipeline.GetAssemblies(AssembliesType.Player) ?? Array.Empty<UnityEditor.Compilation.Assembly>();
            if (playerAssemblies.Length == 0)
                return Array.Empty<string>();

            bool packageInstalled = false;
            foreach (var package in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
            {
                if (package != null && string.Equals(package.name, InputSystemPackageName, StringComparison.Ordinal))
                {
                    packageInstalled = true;
                    break;
                }
            }

            if (!packageInstalled)
                return Array.Empty<string>();

            bool inputSystemExpected = false;
            if (TryReadActiveInputHandlerFromUnity(out int handler)
                || TryReadActiveInputHandler(GetProjectSettingsAssetPath(), out handler))
            {
                if (handler == 0)
                    return Array.Empty<string>();
                if (handler == 1 || handler == 2)
                    inputSystemExpected = true;
            }
            else
            {
                // Unreadable ProjectSettings.asset fallback (e.g. non-Unity test harness
                // or binary asset when SerializedObject is unavailable): only trust
                // assemblies known not to declare ENABLE_INPUT_SYSTEM via asmdef versionDefines.
                foreach (var asm in editorAssemblies)
                {
                    if (asm == null || string.IsNullOrEmpty(asm.name)) continue;
                    if (!AssemblyHasDefine(asm, InputSystemDefine)) continue;
                    if (string.Equals(asm.name, "Pie.Editor", StringComparison.Ordinal)
                        || string.Equals(asm.name, "Assembly-CSharp", StringComparison.Ordinal)
                        || string.Equals(asm.name, "Assembly-CSharp-Editor", StringComparison.Ordinal))
                    {
                        inputSystemExpected = true;
                        break;
                    }
                }
            }

            if (!inputSystemExpected)
                return Array.Empty<string>();

            var missing = new List<string>();
            foreach (var asm in playerAssemblies)
            {
                if (asm == null || string.IsNullOrEmpty(asm.name)) continue;
                if (!RequiresInputSystemDefine(asm)) continue;
                if (!AssemblyHasDefine(asm, InputSystemDefine))
                    missing.Add(asm.name);
            }
            missing.Sort(StringComparer.Ordinal);
            return missing.ToArray();
        }

        private static bool AssemblyHasDefine(UnityEditor.Compilation.Assembly asm, string define)
        {
            if (asm == null || asm.defines == null) return false;
            for (int i = 0; i < asm.defines.Length; i++)
                if (string.Equals(asm.defines[i], define, StringComparison.Ordinal))
                    return true;
            return false;
        }

        private static bool RequiresInputSystemDefine(UnityEditor.Compilation.Assembly asm)
        {
            if (string.Equals(asm.name, "Assembly-CSharp", StringComparison.Ordinal)
                || string.Equals(asm.name, "Pie.Runtime", StringComparison.Ordinal))
                return true;
            if (asm.assemblyReferences != null)
            {
                for (int i = 0; i < asm.assemblyReferences.Length; i++)
                {
                    var refAsm = asm.assemblyReferences[i];
                    if (refAsm != null && string.Equals(refAsm.name, "Unity.InputSystem", StringComparison.Ordinal))
                        return true;
                }
            }
            if (asm.compiledAssemblyReferences != null)
            {
                for (int i = 0; i < asm.compiledAssemblyReferences.Length; i++)
                {
                    var reference = asm.compiledAssemblyReferences[i];
                    if (!string.IsNullOrEmpty(reference)
                        && string.Equals(Path.GetFileName(reference), "Unity.InputSystem.dll", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        public static void EnsureInputSystemDefinesConsistent()
        {
            var missing = FindMissingInputSystemDefineAssemblies();
            if (missing.Length == 0) return;
            throw new InvalidOperationException(
                "[Pie] Detected ENABLE_INPUT_SYSTEM define loss in Player assemblies: "
                + string.Join(", ", missing)
                + ". Unity can drop package defines when switching between Editor and batchmode -buildTarget. "
                + "Force a clean script recompile (e.g. touch a .cs file in the affected assembly or run CompilationPipeline.RequestScriptCompilation / reopen Unity with -buildTarget) before generating bindings or building.");
        }

        // ── optimization define rule ────────────────────────────────────

        /// <summary>
        /// Apply the define rule for one build target. Returns true when the
        /// defines were modified (which implies Unity will recompile).
        /// </summary>
        public static bool ApplyDefineRule(NamedBuildTarget target)
        {
            EnsureSupportedPolicy();
            if (target != ActiveNamedBuildTarget)
                throw new InvalidOperationException("[Pie] Define management requires the active Standalone or Android target; refusing to modify another target's defines.");
            var generatedPresent = HasGeneratedBindings();
            var defines = PlayerSettings.GetScriptingDefineSymbols(target) ?? "";
            var hasDefine = ContainsDefine(defines, DisableOptimizationDefine);

            if (generatedPresent && hasDefine)
            {
                PlayerSettings.SetScriptingDefineSymbols(target,
                    RemoveDefine(defines, DisableOptimizationDefine));
                MarkCompilationRequired("define-removed");
                Debug.Log($"[Pie] Removed {DisableOptimizationDefine} for {target}: generated bindings exist, xIl2cpp optimization stays enabled.");
                return true;
            }
            if (!generatedPresent && !hasDefine)
            {
                PlayerSettings.SetScriptingDefineSymbols(target,
                    string.IsNullOrEmpty(defines) ? DisableOptimizationDefine : defines + ";" + DisableOptimizationDefine);
                MarkCompilationRequired("define-added");
                Debug.Log($"[Pie] Added {DisableOptimizationDefine} for {target}: no generated bindings, using explicit reflection fallback.");
                return true;
            }
            return false;
        }

        internal static bool ContainsDefine(string defines, string define)
        {
            if (string.IsNullOrEmpty(defines) || string.IsNullOrEmpty(define))
                return false;
            var parts = defines.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.Equals(parts[i].Trim(), define, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        internal static bool HasExternalNativeOutputDefine(string playerDefines)
        {
            if (ContainsDefine(playerDefines, "CPP_OUTPUT_TO_NATIVE_SRC")
                || ContainsDefine(playerDefines, "PUERTS_CPP_OUTPUT_TO_UPM"))
                return true;
            var editorAssemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor);
            if (editorAssemblies != null)
            {
                foreach (var assembly in editorAssemblies)
                {
                    if (assembly?.defines == null) continue;
                    foreach (var define in assembly.defines)
                    {
                        var trimmed = define?.Trim();
                        if (string.Equals(trimmed, "CPP_OUTPUT_TO_NATIVE_SRC", StringComparison.Ordinal)
                            || string.Equals(trimmed, "PUERTS_CPP_OUTPUT_TO_UPM", StringComparison.Ordinal))
                            return true;
                    }
                }
            }
            return false;
        }

        private static string RemoveDefine(string defines, string define)
        {
            if (string.IsNullOrEmpty(defines))
                return "";
            var parts = defines.Split(';');
            var kept = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                var trimmed = parts[i].Trim();
                if (trimmed.Length == 0 || string.Equals(trimmed, define, StringComparison.Ordinal))
                    continue;
                kept.Add(trimmed);
            }
            return string.Join(";", kept);
        }

        // ── PieSettings binding policy switches ─────────────────────────

        /// <summary>
        /// PieSettings.autoGeneratePuerTSBindings (default true). Missing
        /// settings asset means a fresh install, where auto-generation is the
        /// product intent, so the default is true.
        /// </summary>
        public static bool IsAutoGenerateEnabled()
        {
            var settings = LoadPieSettingsAsset();
            return settings == null || settings.AutoGeneratePuerTSBindings;
        }

        /// <summary>
        /// PieSettings.enforcePuerTSBuildGate (default true). Missing settings
        /// asset means a fresh install, where enforcing the IL2CPP binding build
        /// gate is the product intent, so the default is true.
        /// </summary>
        public static bool IsBuildGateEnabled()
        {
            var settings = LoadPieSettingsAsset();
            return settings == null || settings.EnforcePuerTSBuildGate;
        }

        /// <summary>
        /// Reads both binding policy switches in a single AssetDatabase lookup
        /// without throwing (defaults to true, true on lookup failure).
        /// </summary>
        internal static void TryReadPolicyFlags(out bool autoGenerateEnabled, out bool buildGateEnabled)
        {
            autoGenerateEnabled = true;
            buildGateEnabled = true;
            try
            {
                var settings = LoadPieSettingsAsset();
                if (settings != null)
                {
                    autoGenerateEnabled = settings.AutoGeneratePuerTSBindings;
                    buildGateEnabled = settings.EnforcePuerTSBuildGate;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Pie] Failed to read PieSettings binding policy flags; defaulting to enabled: " + ex.Message);
            }
        }

        private static bool IsExcludedSettingsFallbackPath(string normalizedPath)
        {
            return string.IsNullOrEmpty(normalizedPath)
                || string.Equals(normalizedPath, "Assets/PiePlayerSmoke/PieSettings.asset", StringComparison.OrdinalIgnoreCase)
                || normalizedPath.StartsWith("Assets/Samples/", StringComparison.OrdinalIgnoreCase);
        }

        private static PieSettings LoadPieSettingsAsset()
        {
            var defaultPath = PieProjectPaths.GetDefaultSettingsAssetPath();
            var direct = AssetDatabase.LoadAssetAtPath<PieSettings>(defaultPath);
            if (direct != null)
                return direct;
            var guids = AssetDatabase.FindAssets("t:PieSettings", new[] { "Assets" });
            if (guids == null || guids.Length == 0)
                return null;

            var candidatePaths = new List<string>(guids.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var guid in guids)
            {
                var rawPath = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(rawPath))
                    continue;
                var normalized = rawPath.Replace('\\', '/');
                if (IsExcludedSettingsFallbackPath(normalized) || !seen.Add(normalized))
                    continue;
                candidatePaths.Add(normalized);
            }

            candidatePaths.Sort(StringComparer.Ordinal);
            PieSettings selected = null;
            string selectedPath = null;
            var loadedPaths = new List<string>();
            foreach (var path in candidatePaths)
            {
                var asset = AssetDatabase.LoadAssetAtPath<PieSettings>(path);
                if (asset == null)
                    continue;
                loadedPaths.Add(path);
                if (selected == null)
                {
                    selected = asset;
                    selectedPath = path;
                }
            }

            if (loadedPaths.Count > 1)
            {
                Debug.LogWarning(
                    $"[Pie] Multiple PieSettings assets found ({string.Join(", ", loadedPaths)}); using '{selectedPath}'. "
                    + $"Place the canonical asset at {defaultPath}.");
            }

            return selected;
        }
    }
}
