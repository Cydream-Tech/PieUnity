using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Pie.Editor
{
    /// <summary>
    /// Minimal smoke player for validating the Pie runtime in a
    /// REAL player build (the only place IL2CPP stripping, TCC, and platform
    /// HTTP behavior are honest):
    ///
    ///   Unity -batchmode -projectPath &lt;yourProject&gt; -buildTarget StandaloneOSX \
    ///     -executeMethod Pie.Editor.PiePlayerSmokeBuild.PrepareSmokeBindingsBatch \
    ///     -pieSmokeBackend IL2CPP -quit
    ///   Unity -batchmode -projectPath &lt;yourProject&gt; -buildTarget StandaloneOSX \
    ///     -executeMethod Pie.Editor.PiePlayerSmokeBuild.BuildSmokePlayer \
    ///     -pieSmokeBackend IL2CPP -pieSmokeOutput /abs/path/PieSmoke.app -quit
    ///
    /// The scene is intentionally tiny (camera + PieRunner + PiePlayerSmoke)
    /// so the build is fast and any failure is attributable to the Pie
    /// runtime, not to game content. Pass -pieSmokeBackend IL2CPP (or Mono) to
    /// both PrepareSmokeBindingsBatch and BuildSmokePlayer when overriding the
    /// project's saved scripting backend so the binding fingerprint matches.
    ///
    /// After launching the app, verify it with:
    ///   node products/pie-unity/scripts/unity-player-smoke.mjs --instance &lt;id&gt;
    /// </summary>
    public static class PiePlayerSmokeBuild
    {
        private const string SmokeDir = "Assets/PiePlayerSmoke";
        private const string ScenePath = SmokeDir + "/PiePlayerSmoke.unity";
        private const string SettingsPath = SmokeDir + "/PieSettings.asset";

        private struct SmokePlayerSettingsState
        {
            public string PreviousProductName;
            public bool PreviousRunInBackground;
            public NamedBuildTarget Target;
            public ScriptingImplementation PreviousBackend;
            public bool BackendOverridden;
            public bool Applied;
        }

        internal static void ParseCommandLineArgs(string[] args, out string output, out ScriptingImplementation? requestedBackend)
        {
            output = null;
            requestedBackend = null;
            if (args == null) return;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "-pieSmokeOutput")
                {
                    if (i + 1 >= args.Length
                        || string.IsNullOrWhiteSpace(args[i + 1])
                        || args[i + 1].StartsWith("-", StringComparison.Ordinal))
                        throw new ArgumentException("Missing or invalid value for -pieSmokeOutput.");
                    output = args[++i];
                }
                else if (args[i] == "-pieSmokeBackend")
                {
                    if (i + 1 >= args.Length
                        || string.IsNullOrWhiteSpace(args[i + 1])
                        || args[i + 1].StartsWith("-", StringComparison.Ordinal))
                        throw new ArgumentException("Missing or invalid value for -pieSmokeBackend (expected IL2CPP or Mono).");
                    requestedBackend = ParseScriptingBackend(args[++i]);
                }
            }
        }

        internal static ScriptingImplementation ParseScriptingBackend(string requestedBackend)
        {
            if (string.Equals(requestedBackend, "IL2CPP", StringComparison.OrdinalIgnoreCase))
                return ScriptingImplementation.IL2CPP;
            if (string.Equals(requestedBackend, "Mono", StringComparison.OrdinalIgnoreCase))
                return ScriptingImplementation.Mono2x;
            throw new ArgumentException("Unsupported -pieSmokeBackend value: '" + requestedBackend + "' (expected IL2CPP or Mono).");
        }

        private static SmokePlayerSettingsState CaptureSmokePlayerSettingsState()
        {
            var target = NamedBuildTarget.FromBuildTargetGroup(
                BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget));
            return new SmokePlayerSettingsState
            {
                PreviousProductName = PlayerSettings.productName,
                PreviousRunInBackground = PlayerSettings.runInBackground,
                Target = target,
                PreviousBackend = PlayerSettings.GetScriptingBackend(target),
                BackendOverridden = false,
                Applied = false,
            };
        }

        private static void ApplySmokePlayerSettings(ref SmokePlayerSettingsState state, ScriptingImplementation? requestedBackend)
        {
            PlayerSettings.productName = "PieSmoke";
            PlayerSettings.runInBackground = true;
            if (requestedBackend.HasValue && requestedBackend.Value != state.PreviousBackend)
            {
                PlayerSettings.SetScriptingBackend(state.Target, requestedBackend.Value);
                state.BackendOverridden = true;
            }
            state.Applied = true;
            AssetDatabase.SaveAssets();
        }

        private static void RestoreSmokePlayerSettings(SmokePlayerSettingsState state)
        {
            if (!state.Applied) return;
            PlayerSettings.productName = state.PreviousProductName;
            PlayerSettings.runInBackground = state.PreviousRunInBackground;
            if (state.BackendOverridden)
                PlayerSettings.SetScriptingBackend(state.Target, state.PreviousBackend);
            AssetDatabase.SaveAssets();
        }

        private static bool IsEditorBusyForBindingPrep()
        {
            return EditorApplication.isCompiling
                || EditorApplication.isUpdating
                || EditorApplication.isPlayingOrWillChangePlaymode;
        }

        /// <summary>
        /// Explicit generation under the SAME identity, runInBackground, and
        /// scripting backend used by BuildSmokePlayer.
        /// Do not call GenerateAllBatch here: its Exit would bypass restoration.
        /// Exit 2 requires a fresh Unity process to compile and repeat preparation.
        /// For non-IL2CPP backends (e.g. -pieSmokeBackend Mono), exits 0 as a no-op.
        /// After smoke verification, GenerateAllBatch restores host-fresh bindings.
        /// </summary>
        public static void PrepareSmokeBindingsBatch()
        {
            var exitCode = PrepareSmokeBindingsCore(Environment.GetCommandLineArgs());
            EditorApplication.Exit(exitCode);
        }

        internal static int PrepareSmokeBindingsCore(string[] args)
        {
            ScriptingImplementation? requestedBackend;
            try
            {
                ParseCommandLineArgs(args, out _, out requestedBackend);
            }
            catch (Exception ex)
            {
                Debug.LogError("PIE-SMOKE-GEN-FAIL " + ex);
                return 1;
            }

            var settingsState = CaptureSmokePlayerSettingsState();
            var exitCode = 1;
            try
            {
                ApplySmokePlayerSettings(ref settingsState, requestedBackend);
                if (PlayerSettings.GetScriptingBackend(settingsState.Target) != ScriptingImplementation.IL2CPP)
                {
                    exitCode = 0;
                    Debug.Log("PIE-SMOKE-GEN-OK (non-IL2CPP backend does not require xIl2cpp bindings)");
                }
                else if (IsEditorBusyForBindingPrep())
                {
                    exitCode = 2;
                    Debug.LogWarning("PIE-SMOKE-GEN-NOT-READY: Editor is busy (compiling, updating, or in Play mode); reopen Unity with the same -buildTarget and -pieSmokeBackend and repeat PrepareSmokeBindingsBatch.");
                }
                else
                {
                    PiePuerTSBindingGenerator.EnsureSupportedPolicy();
                    if (PiePuerTSBindingGenerator.IsStale())
                        PiePuerTSBindingGenerator.GenerateAll();
                    if (IsEditorBusyForBindingPrep() || PiePuerTSBindingGenerator.IsStale())
                    {
                        exitCode = 2;
                        Debug.LogWarning("PIE-SMOKE-GEN-NOT-READY: reopen Unity with the same -buildTarget and -pieSmokeBackend, compile, and repeat PrepareSmokeBindingsBatch; do not build yet.");
                    }
                    else
                    {
                        exitCode = 0;
                        Debug.Log("PIE-SMOKE-GEN-OK");
                    }
                }
            }
            catch (Exception ex) when (string.Equals(ex.GetType().Name, "PreparationNotReadyException", StringComparison.Ordinal))
            {
                exitCode = 2;
                Debug.LogWarning("PIE-SMOKE-GEN-NOT-READY: " + ex.Message);
            }
            catch (Exception ex)
            {
                Debug.LogError("PIE-SMOKE-GEN-FAIL " + ex);
            }
            finally
            {
                RestoreSmokePlayerSettings(settingsState);
            }
            return exitCode;
        }

        internal static int BuildSmokePlayerCore(string[] args)
        {
            string output;
            ScriptingImplementation? requestedBackend;
            try
            {
                ParseCommandLineArgs(args, out output, out requestedBackend);
            }
            catch (Exception ex)
            {
                Debug.LogError("[PiePlayerSmoke] BUILD FAILED: " + ex);
                return 1;
            }
            if (string.IsNullOrEmpty(output))
            {
                var defaultName = EditorUserBuildSettings.activeBuildTarget == BuildTarget.StandaloneWindows64
                    || EditorUserBuildSettings.activeBuildTarget == BuildTarget.StandaloneWindows
                    ? "PieSmoke.exe"
                    : EditorUserBuildSettings.activeBuildTarget == BuildTarget.StandaloneLinux64
                        ? "PieSmoke"
                        : "PieSmoke.app";
                output = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "build", defaultName));
            }

            if (Directory.Exists(output) || File.Exists(output))
            {
                Debug.LogError("[PiePlayerSmoke] build output already exists: " + output);
                return 2;
            }

            // Give the smoke player its own product identity: sharing the
            // host project's productName would collide RPC instance ids and
            // persistentDataPath with the real game player. Restored in
            // finally: a throwing build must not rename the host project.
            var settingsState = CaptureSmokePlayerSettingsState();
            var buildFailed = false;
            try
            {
                ApplySmokePlayerSettings(ref settingsState, requestedBackend);
                if (PlayerSettings.GetScriptingBackend(settingsState.Target) == ScriptingImplementation.IL2CPP
                    && PiePuerTSBindingGenerator.IsStrict() && PiePuerTSBindingGenerator.IsStale())
                    throw new InvalidOperationException("Smoke bindings are stale or missing. Run Pie.Editor.PiePlayerSmokeBuild.PrepareSmokeBindingsBatch with the same -buildTarget and -pieSmokeBackend until exit 0, then build in a separate Unity process. Host-identity bindings are not smoke-identity bindings.");
                var settings = EnsureSettingsAsset();
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                camGo.transform.position = new Vector3(0f, 0f, -10f);
                camGo.transform.rotation = Quaternion.identity;
                var cam = camGo.AddComponent<Camera>();
                cam.orthographic = true;
                cam.orthographicSize = 5f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.08f, 0.09f, 0.11f, 1f);
                camGo.AddComponent<AudioListener>();

                BuildCalibrationTargets();
                TryBuildSmokeUguiProbeBadge();

                var runnerGo = new GameObject("PieRunner");
                var runner = runnerGo.AddComponent<PieRunner>();
                var so = new SerializedObject(runner);
                so.FindProperty("_settingsOverride").objectReferenceValue = settings;
                so.ApplyModifiedPropertiesWithoutUndo();
                runnerGo.AddComponent<PiePlayerSmoke>();

                if (!EditorSceneManager.SaveScene(scene, ScenePath))
                    throw new System.Exception("SaveScene returned false for " + ScenePath);
                AssetDatabase.SaveAssets();

                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { ScenePath },
                    locationPathName = output,
                    target = EditorUserBuildSettings.activeBuildTarget,
                    options = BuildOptions.Development,
                });

                if (report.summary.result.ToString() == "Succeeded" && report.summary.totalErrors == 0)
                {
                    Debug.Log("[PiePlayerSmoke] BUILD OK: " + output);
                }
                else
                {
                    Debug.LogError("[PiePlayerSmoke] BUILD FAILED: " + report.summary.result + " errors=" + report.summary.totalErrors);
                    buildFailed = true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("[PiePlayerSmoke] BUILD FAILED: " + ex);
                buildFailed = true;
            }
            finally
            {
                RestoreSmokePlayerSettings(settingsState);
            }
            return buildFailed ? 1 : 0;
        }

        public static void BuildSmokePlayer()
        {
            var exitCode = BuildSmokePlayerCore(Environment.GetCommandLineArgs());
            // Exit terminates the Editor immediately; doing this after BuildSmokePlayerCore
            // guarantees finally restores the host project identity before exiting.
            if (exitCode != 0) EditorApplication.Exit(exitCode);
        }

        /// <summary>
        /// Places deterministic top (cyan-green) and bottom (amber-orange) unlit quads
        /// in front of the orthographic camera so cross-backend visual checks can prove
        /// non-black rendering and detect Metal/D3D11/Vulkan/OpenGL Y-flip defects.
        /// </summary>
        private static void BuildCalibrationTargets()
        {
            var isSrp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null;
            var shader = isSrp
                ? (Shader.Find("Universal Render Pipeline/Unlit")
                    ?? Shader.Find("HDRP/Unlit")
                    ?? Shader.Find("Sprites/Default")
                    ?? Shader.Find("Unlit/Color")
                    ?? Shader.Find("UI/Default"))
                : (Shader.Find("Unlit/Color")
                    ?? Shader.Find("Universal Render Pipeline/Unlit")
                    ?? Shader.Find("Sprites/Default")
                    ?? Shader.Find("UI/Default"));

            CreateBandQuad("PieSmokeTopBand", new Vector3(0f, 2.5f, 0f), new Vector3(16f, 4.6f, 1f), new Color(0.12f, 0.90f, 0.62f, 1f), shader, SmokeDir + "/TopBand.mat");
            CreateBandQuad("PieSmokeBottomBand", new Vector3(0f, -2.5f, 0f), new Vector3(16f, 4.6f, 1f), new Color(0.96f, 0.58f, 0.12f, 1f), shader, SmokeDir + "/BottomBand.mat");
        }

        private static void CreateBandQuad(string name, Vector3 pos, Vector3 scale, Color color, Shader shader, string matPath)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = name;
            go.transform.position = pos;
            go.transform.localScale = scale;
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.DestroyImmediate(col);
            var renderer = go.GetComponent<Renderer>();
            if (renderer != null && shader != null)
            {
                Directory.CreateDirectory(SmokeDir);
                var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
                if (mat == null)
                {
                    mat = new Material(shader);
                    AssetDatabase.CreateAsset(mat, matPath);
                }
                else
                {
                    mat.shader = shader;
                }
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
                if (mat.HasProperty("_UnlitColor")) mat.SetColor("_UnlitColor", color);
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
                EditorUtility.SetDirty(mat);
                renderer.sharedMaterial = mat;
            }
        }

        /// <summary>
        /// Builds a tiny corner UGUI Canvas + Button via reflection (zero hard
        /// UnityEngine.UI assembly reference in Pie.Editor) so IL2CPP smoke runs
        /// also verify PieUiProbe UGUI reflection survival without obscuring the
        /// orientation calibration bands.
        /// </summary>
        private static void TryBuildSmokeUguiProbeBadge()
        {
            var imageType = Type.GetType("UnityEngine.UI.Image, UnityEngine.UI");
            var buttonType = Type.GetType("UnityEngine.UI.Button, UnityEngine.UI");
            var textType = Type.GetType("UnityEngine.UI.Text, UnityEngine.UI");
            var raycasterType = Type.GetType("UnityEngine.UI.GraphicRaycaster, UnityEngine.UI");
            if (imageType == null || buttonType == null) return;

            var canvasGo = new GameObject("PieSmokeCanvas");
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            if (raycasterType != null) canvasGo.AddComponent(raycasterType);

            var eventSystemType = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI");
            if (eventSystemType != null)
            {
                var esGo = new GameObject("PieSmokeEventSystem");
                esGo.AddComponent(eventSystemType);
#if ENABLE_INPUT_SYSTEM
                var inputModuleType = Type.GetType("UnityEngine.InputSystem.UI.InputSystemUIInputModule, Unity.InputSystem")
                    ?? Type.GetType("UnityEngine.EventSystems.StandaloneInputModule, UnityEngine.UI");
#else
                var inputModuleType = Type.GetType("UnityEngine.EventSystems.StandaloneInputModule, UnityEngine.UI")
                    ?? Type.GetType("UnityEngine.InputSystem.UI.InputSystemUIInputModule, Unity.InputSystem");
#endif
                if (inputModuleType != null) esGo.AddComponent(inputModuleType);
            }

            var btnGo = new GameObject("PieSmokeProbeButton");
            btnGo.transform.SetParent(canvasGo.transform, false);
            var rt = btnGo.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(12f, -12f);
            rt.sizeDelta = new Vector2(140f, 32f);

            var img = btnGo.AddComponent(imageType);
            imageType.GetProperty("color")?.SetValue(img, new Color(0.10f, 0.14f, 0.20f, 0.85f));
            var btn = btnGo.AddComponent(buttonType);
            buttonType.GetProperty("targetGraphic")?.SetValue(btn, img);

            if (textType != null)
            {
                var lblGo = new GameObject("PieSmokeProbeLabel");
                lblGo.transform.SetParent(btnGo.transform, false);
                var lrt = lblGo.AddComponent<RectTransform>();
                lrt.anchorMin = Vector2.zero;
                lrt.anchorMax = Vector2.one;
                lrt.offsetMin = Vector2.zero;
                lrt.offsetMax = Vector2.zero;
                var txt = lblGo.AddComponent(textType);
                textType.GetProperty("text")?.SetValue(txt, "PieSmoke Ready");
                textType.GetProperty("color")?.SetValue(txt, Color.white);
                textType.GetProperty("fontSize")?.SetValue(txt, 14);
                var font = TryLoadBuiltinFont();
                if (font != null) textType.GetProperty("font")?.SetValue(txt, font);
            }
        }

        private static Font TryLoadBuiltinFont()
        {
            try { var f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); if (f != null) return f; } catch { }
            try { var f = Resources.GetBuiltinResource<Font>("Arial.ttf"); if (f != null) return f; } catch { }
            return null;
        }

        private static PieSettings EnsureSettingsAsset()
        {
            var settings = AssetDatabase.LoadAssetAtPath<PieSettings>(SettingsPath);
            if (settings == null)
            {
                Directory.CreateDirectory(SmokeDir);
                settings = ScriptableObject.CreateInstance<PieSettings>();
                AssetDatabase.CreateAsset(settings, SettingsPath);
            }
            return settings;
        }
    }
}
