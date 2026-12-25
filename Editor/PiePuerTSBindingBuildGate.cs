using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Pie.Editor
{
    /// <summary>
    /// IL2CPP build gate for PuerTS xIl2cpp bindings.
    ///
    /// A stale/missing binding set must not silently ship: the generated code
    /// is what makes C#-&gt;JS calls fast AND is what the generated link.xml
    /// preserves from stripping. With auto-generation enabled (the default)
    /// this gate should never trigger; it exists for opted-out hosts and CI.
    ///
    /// Hosts that own their own PuerTS generation/build pipeline (for example
    /// dual-target projects managing Assets/Gen outside Pie's stamp workflow)
    /// may opt out via PieSettings.enforcePuerTSBuildGate = false, which skips
    /// IL2CPP target/policy/freshness/define enforcement (while keeping the
    /// ENABLE_INPUT_SYSTEM define-loss guard active). Setting
    /// PIE_PUERTS_GEN_STRICT=1 (or true) always overrides that opt-out so CI
    /// strictness cannot be silently disabled by project settings.
    ///
    /// Behavior when stale at build time:
    ///  - PIE_PUERTS_GEN_STRICT=1 (or true, recommended for CI): fail immediately.
    ///  - otherwise: self-heal — regenerate + fix the optimization define,
    ///    then fail THIS build with a clear "re-run the build" message,
    ///    because the new/changed scripts require a recompile that aborts the
    ///    in-flight build anyway. Explicit batch preparation must then exit 0
    ///    after compilation before another build is started.
    ///
    /// The gate only applies to IL2CPP builds; Mono editor/host workflows do
    /// not use the generated code path.
    /// </summary>
    public sealed class PiePuerTSBindingBuildGate : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;

        private static int ResolveReportSubtarget(BuildSummary summary)
        {
            // Unity 2022.3 / 6000.0 BuildSummary does not expose a `subtarget`
            // member; read it reflectively if present (future Unity or test stubs)
            // and fall back to EditorUserBuildSettings.standaloneBuildSubtarget.
            var prop = typeof(BuildSummary).GetProperty("subtarget");
            if (prop != null && prop.PropertyType == typeof(int))
                return (int)prop.GetValue(summary);
            var field = typeof(BuildSummary).GetField("subtarget");
            if (field != null && field.FieldType == typeof(int))
                return (int)field.GetValue(summary);
            return summary.platformGroup == BuildTargetGroup.Standalone
                ? (int)EditorUserBuildSettings.standaloneBuildSubtarget
                : 0;
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            var isServer = PiePuerTSBindingGenerator.IsDedicatedServerSubtarget(report.summary.platformGroup, ResolveReportSubtarget(report.summary));
            var target = isServer
                ? NamedBuildTarget.Server
                : NamedBuildTarget.FromBuildTargetGroup(report.summary.platformGroup);
            if (!isServer)
            {
                try { PiePuerTSBindingGenerator.EnsureInputSystemDefinesConsistent(); }
                catch (System.Exception ex) { throw new BuildFailedException(ex.Message); }
            }
            if (PlayerSettings.GetScriptingBackend(target) != ScriptingImplementation.IL2CPP)
                return;

            if (!PiePuerTSBindingGenerator.IsStrict() && !PiePuerTSBindingGenerator.IsBuildGateEnabled())
            {
                LogDisabledGateAdvisory(target, report.summary.platformGroup, report.summary.platform, isServer);
                return;
            }

            if (isServer)
                throw new BuildFailedException("[Pie] Standalone Dedicated Server IL2CPP builds are unsupported for PuerTS xIl2cpp bindings. Switch to Standalone Player or Android, or use Mono for Dedicated Server.");

            if (!PiePuerTSBindingGenerator.IsSupportedTargetGroup(report.summary.platformGroup)
                || report.summary.platform != EditorUserBuildSettings.activeBuildTarget)
                throw new BuildFailedException("[Pie] xIl2cpp builds require the active Standalone or Android target. Switch to the requested target, compile, explicitly generate bindings, then retry. Other platforms (including iOS/WebGL) are unsupported.");
            try { PiePuerTSBindingGenerator.EnsureSupportedPolicy(); }
            catch (System.Exception ex) { throw new BuildFailedException(ex.Message); }

            // Stale check first: a missing binding set must never flip the
            // define on (generated absent => add-define) moments before the
            // self-heal regeneration flips it back off.
            var freshness = PiePuerTSBindingGenerator.GetFreshnessStatus();
            if (freshness.stale)
            {
                PiePuerTSBindingGenerator.LogFreshness(freshness, "build-gate");
                if (PiePuerTSBindingGenerator.IsStrict())
                {
                    throw new BuildFailedException(
                        "[Pie] PuerTS bindings are stale or missing (PIE_PUERTS_GEN_STRICT=1). "
                        + "Regenerate with -executeMethod Pie.Editor.PiePuerTSBindingGenerator.GenerateAllBatch "
                        + "or the Tools/Pie/PuerTS Bindings menu, commit the result, then build. "
                        + "Freshness reason: " + freshness.reason + "; see PIE-PUERTS-STATUS for stored/live fingerprints and input differences.");
                }
                try
                {
                    PiePuerTSBindingGenerator.GenerateAll();
                }
                catch (System.Exception ex)
                {
                    throw new BuildFailedException(
                        "[Pie] PuerTS bindings are stale and in-build regeneration failed: " + ex.Message
                        + "\nRun Tools/Pie/PuerTS Bindings/Generate (xIl2cpp, full wrapper) and retry the build.");
                }
                throw new BuildFailedException(
                    "[Pie] PuerTS bindings were stale and have been regenerated. "
                    + "Scripts changed, so this build cannot continue. Re-run the build only after "
                    + "Pie.Editor.PiePuerTSBindingGenerator.GenerateAllBatch exits 0 in the same workspace "
                    + "with the same target and final build settings, allowing recompilation in a new Unity process on exit 2.");
            }

            if (PiePuerTSBindingGenerator.IsStrict()
                && PiePuerTSBindingGenerator.ContainsDefine(
                    PlayerSettings.GetScriptingDefineSymbols(target) ?? "",
                    PiePuerTSBindingGenerator.DisableOptimizationDefine))
                throw new BuildFailedException("[Pie] Strict mode forbids implicit define repair. Run GenerateAllBatch explicitly, allow recompilation, and retry until exit 0 before building.");

            if (PiePuerTSBindingGenerator.ApplyDefineRule(target))
            {
                // The define edit forces a recompile that aborts this build;
                // surface a clear instruction instead of raw CS errors.
                throw new BuildFailedException(
                    "[Pie] Fixed the PUERTS_DISABLE_IL2CPP_OPTIMIZATION define for the current target "
                    + "(generated bindings and the define were inconsistent). Re-run the build.");
            }
        }

        private const string StrictOverrideHint = "Set PIE_PUERTS_GEN_STRICT=1 (or true) to override.";

        private static void LogDisabledGateAdvisory(
            NamedBuildTarget target,
            BuildTargetGroup platformGroup,
            BuildTarget platform,
            bool isServer)
        {
            if (isServer)
            {
                Debug.LogWarning($"[Pie] PuerTS IL2CPP build gate skipped for Standalone Dedicated Server ({platform}; PieSettings.enforcePuerTSBuildGate is disabled). Standalone Dedicated Server IL2CPP is unsupported for PuerTS xIl2cpp bindings. {StrictOverrideHint}");
                return;
            }

            var targetName = target.TargetName;
            if (!PiePuerTSBindingGenerator.IsSupportedTargetGroup(platformGroup))
            {
                Debug.LogWarning($"[Pie] PuerTS IL2CPP build gate skipped for unsupported target {platform} ({targetName}; PieSettings.enforcePuerTSBuildGate is disabled). {StrictOverrideHint}");
                return;
            }

            try
            {
                var defines = PlayerSettings.GetScriptingDefineSymbols(target) ?? "";
                var hasDisableDefine = PiePuerTSBindingGenerator.ContainsDefine(
                    defines,
                    PiePuerTSBindingGenerator.DisableOptimizationDefine);

                if (PiePuerTSBindingGenerator.HasExternalNativeOutputDefine(defines))
                {
                    if (hasDisableDefine)
                    {
                        Debug.LogWarning($"[Pie] PuerTS IL2CPP build gate skipped for {targetName} (PieSettings.enforcePuerTSBuildGate is disabled; external native output define is set alongside {PiePuerTSBindingGenerator.DisableOptimizationDefine}). {StrictOverrideHint}");
                    }
                    else
                    {
                        Debug.Log($"[Pie] PuerTS IL2CPP build gate skipped for {targetName} (PieSettings.enforcePuerTSBuildGate is disabled; host uses external native output). {StrictOverrideHint}");
                    }
                    return;
                }

                var generatedPresent = PiePuerTSBindingGenerator.HasGeneratedBindings();

                if (generatedPresent && !hasDisableDefine)
                {
                    Debug.Log($"[Pie] PuerTS IL2CPP build gate skipped for {targetName} (PieSettings.enforcePuerTSBuildGate is disabled; generated bindings present). {StrictOverrideHint}");
                }
                else if (!generatedPresent && hasDisableDefine)
                {
                    Debug.Log($"[Pie] PuerTS IL2CPP build gate skipped for {targetName} (PieSettings.enforcePuerTSBuildGate is disabled; {PiePuerTSBindingGenerator.DisableOptimizationDefine} is set). {StrictOverrideHint}");
                }
                else if (generatedPresent && hasDisableDefine)
                {
                    Debug.LogWarning($"[Pie] PuerTS IL2CPP build gate skipped for {targetName} (PieSettings.enforcePuerTSBuildGate is disabled), but generated bindings coexist with {PiePuerTSBindingGenerator.DisableOptimizationDefine}. Verify host PuerTS defines before shipping. {StrictOverrideHint}");
                }
                else
                {
                    Debug.LogWarning($"[Pie] PuerTS IL2CPP build gate skipped for {targetName} (PieSettings.enforcePuerTSBuildGate is disabled), but required generated bindings are missing and {PiePuerTSBindingGenerator.DisableOptimizationDefine} is not set. Verify your host PuerTS pipeline before shipping. {StrictOverrideHint}");
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[Pie] PuerTS IL2CPP build gate skipped for {targetName} (PieSettings.enforcePuerTSBuildGate is disabled; advisory check failed: {ex.Message}). {StrictOverrideHint}");
            }
        }

    }
}
