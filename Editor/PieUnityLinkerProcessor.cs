using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.UnityLinker;
using UnityEngine;

namespace Pie.Editor
{
    /// <summary>
    /// Supplies Pie's linker descriptor explicitly because Unity does not
    /// discover link.xml files inside UPM packages automatically.
    /// Also conditionally preserves UnityEngine.Microphone for PieVoice's
    /// reflection bridge when the target platform permits microphone access
    /// (without forcing macOS/iOS Microphone Usage Description or Android
    /// RECORD_AUDIO permissions on games that do not use voice capture).
    /// </summary>
    public sealed class PieUnityLinkerProcessor : IUnityLinkerProcessor
    {
        internal const string EnableUnityMicrophoneDefine = "PIE_ENABLE_UNITY_MICROPHONE";

        public int callbackOrder => 0;

        public string GenerateAdditionalLinkXmlFile(
            BuildReport report,
            UnityLinkerBuildPipelineData data)
        {
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(PieUnityLinkerProcessor).Assembly);
            if (packageInfo == null || string.IsNullOrEmpty(packageInfo.resolvedPath))
            {
                throw new BuildFailedException(
                    "PieUnity could not resolve its installed package path for IL2CPP preservation.");
            }

            var linkXmlPath = Path.Combine(packageInfo.resolvedPath, "Runtime", "link.xml");
            if (!File.Exists(linkXmlPath))
            {
                throw new BuildFailedException(
                    $"PieUnity IL2CPP linker descriptor is missing: {linkXmlPath}");
            }

            if (report == null)
                return linkXmlPath;

            var isDedicatedServer = report.summary.platformGroup == BuildTargetGroup.Standalone
                && ResolveReportSubtarget(report.summary) == (int)StandaloneBuildSubtarget.Server;
            var scriptingDefines = ReadScriptingDefines(report.summary.platformGroup, isDedicatedServer);
            if (!ShouldPreserveUnityMicrophone(
                    report.summary.platform,
                    isDedicatedServer,
                    PlayerSettings.macOS.microphoneUsageDescription,
                    PlayerSettings.iOS.microphoneUsageDescription,
                    scriptingDefines))
            {
                return linkXmlPath;
            }

            var baseLinkXml = File.ReadAllText(linkXmlPath, Encoding.UTF8);
            var generatedXml = BuildLinkXmlWithMicrophone(baseLinkXml);
            var generatedPath = GetGeneratedMicrophoneLinkXmlPath();
            var generatedDir = Path.GetDirectoryName(generatedPath);
            if (!string.IsNullOrEmpty(generatedDir))
                Directory.CreateDirectory(generatedDir);

            if (!File.Exists(generatedPath)
                || !string.Equals(File.ReadAllText(generatedPath, Encoding.UTF8), generatedXml, StringComparison.Ordinal))
            {
                File.WriteAllText(generatedPath, generatedXml, new UTF8Encoding(false));
            }

            return generatedPath;
        }

        internal static bool ShouldPreserveUnityMicrophone(
            BuildTarget platform,
            bool isDedicatedServer,
            string macOsMicrophoneUsageDescription,
            string iosMicrophoneUsageDescription,
            string scriptingDefines)
        {
            if (HasScriptingDefine(scriptingDefines, EnableUnityMicrophoneDefine))
                return true;

            if (isDedicatedServer)
                return false;

            switch (platform)
            {
                case BuildTarget.StandaloneOSX:
                    return !string.IsNullOrWhiteSpace(macOsMicrophoneUsageDescription);
                case BuildTarget.iOS:
                    return !string.IsNullOrWhiteSpace(iosMicrophoneUsageDescription);
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                case BuildTarget.StandaloneLinux64:
                    return true;
                default:
                    return false;
            }
        }

        internal static string BuildLinkXmlWithMicrophone(string baseLinkXml)
        {
            if (string.IsNullOrEmpty(baseLinkXml))
                throw new BuildFailedException("PieUnity IL2CPP linker descriptor is empty.");

            const string closingTag = "</linker>";
            var closingIndex = baseLinkXml.LastIndexOf(closingTag, StringComparison.OrdinalIgnoreCase);
            if (closingIndex < 0)
            {
                throw new BuildFailedException(
                    "PieUnity IL2CPP linker descriptor is missing closing </linker> tag.");
            }

            const string micBlock =
                "\n  <!--\n"
                + "    Conditionally added by PieUnityLinkerProcessor when the target build\n"
                + "    allows UnityEngine.Microphone (non-empty macOS/iOS Microphone Usage\n"
                + "    Description, Windows/Linux desktop player, or PIE_ENABLE_UNITY_MICROPHONE).\n"
                + "  -->\n"
                + "  <assembly fullname=\"UnityEngine.AudioModule\">\n"
                + "    <type fullname=\"UnityEngine.Microphone\" preserve=\"all\" />\n"
                + "  </assembly>\n";

            return baseLinkXml.Insert(closingIndex, micBlock);
        }

        private static bool HasScriptingDefine(string scriptingDefines, string targetDefine)
        {
            if (string.IsNullOrWhiteSpace(scriptingDefines) || string.IsNullOrWhiteSpace(targetDefine))
                return false;

            var parts = scriptingDefines.Split(';');
            for (var i = 0; i < parts.Length; i++)
            {
                if (string.Equals(parts[i].Trim(), targetDefine, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static string ReadScriptingDefines(BuildTargetGroup platformGroup, bool isDedicatedServer)
        {
            if (platformGroup == BuildTargetGroup.Unknown)
                return "";

            try
            {
                var namedTarget = isDedicatedServer
                    ? NamedBuildTarget.Server
                    : NamedBuildTarget.FromBuildTargetGroup(platformGroup);
                return PlayerSettings.GetScriptingDefineSymbols(namedTarget) ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static int ResolveReportSubtarget(BuildSummary summary)
        {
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

        private static string GetGeneratedMicrophoneLinkXmlPath()
        {
            var dataPath = Application.dataPath;
            if (!string.IsNullOrEmpty(dataPath))
            {
                var projectRoot = Path.GetDirectoryName(
                    dataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(projectRoot))
                    return Path.GetFullPath(Path.Combine(projectRoot, "Library", "Pie", "link-with-microphone.xml"));
            }
            return Path.GetFullPath(Path.Combine("Library", "Pie", "link-with-microphone.xml"));
        }
    }
}
