using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
#endif

namespace Pie
{
    /// <summary>
    /// Editor scene lifecycle inspection and Undo checkpoint/revert safety guardrails
    /// so external agents can bracket multi-step edits and cleanly undo on failure.
    /// </summary>
    public static class PieUnitySceneGuardrails
    {
#if UNITY_EDITOR
        private const int MaxCheckpoints = 64;
        private static readonly Dictionary<int, string> IssuedCheckpoints = new Dictionary<int, string>();
        private static readonly List<int> CheckpointOrder = new List<int>();
#endif

        [Serializable]
        private sealed class CheckpointPayload
        {
            public string label = "Pie Checkpoint";
        }

        [Serializable]
        private sealed class RevertPayload
        {
            public int group = -1;
        }

        [Serializable]
        private sealed class SceneEntry
        {
            public string name;
            public string path;
            public bool isLoaded;
            public bool isDirty;
            public int rootCount;
        }

        [Serializable]
        private sealed class BuildSceneEntry
        {
            public string path;
            public bool enabled;
        }

        [Serializable]
        private sealed class SceneListResult
        {
            public bool ok = true;
            public string activeScene;
            public SceneEntry[] openScenes;
            public BuildSceneEntry[] buildScenes;
        }

        [Serializable]
        private sealed class UndoCheckpointResult
        {
            public bool ok = true;
            public int group;
            public string label;
            public string[] dirtyScenes;
        }

        [Serializable]
        private sealed class UndoRevertResult
        {
            public bool ok;
            public int revertedToGroup;
            public int currentGroup;
            public string[] dirtyScenes;
            public string error;
        }

        public static void RegisterEditorTools()
        {
#if UNITY_EDITOR
            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_list",
                "unity.scene",
                "List open Unity scenes (dirty/loaded state) and Build Settings scenes.",
                "editor",
                true,
                false,
                null,
                new PieUnityParameterDescriptor[0],
                _ => SceneListJson(),
                capabilityKind: "inspect",
                writeScope: "none");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_undo_checkpoint",
                "unity.scene",
                "Create a named Unity Undo group checkpoint before mutating scenes or assets.",
                "editor",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "label", type = "string", required = false },
                },
                UndoCheckpointJson,
                capabilityKind: "mutate",
                writeScope: "scene");

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_scene_undo_revert",
                "unity.scene",
                "Revert all Unity Editor Undo operations back down to a recorded checkpoint group.",
                "editor",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "group", type = "integer", required = true },
                },
                UndoRevertJson,
                capabilityKind: "mutate",
                writeScope: "scene");
#endif
        }

        public static string SceneListJson()
        {
#if UNITY_EDITOR
            int count = SceneManager.sceneCount;
            var open = new List<SceneEntry>(count);
            for (int i = 0; i < count; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                open.Add(new SceneEntry
                {
                    name = s.name ?? "",
                    path = s.path ?? "",
                    isLoaded = s.isLoaded,
                    isDirty = s.isDirty,
                    rootCount = s.isLoaded ? s.rootCount : 0,
                });
            }
            var buildRaw = EditorBuildSettings.scenes ?? new EditorBuildSettingsScene[0];
            var build = new List<BuildSceneEntry>(buildRaw.Length);
            for (int i = 0; i < buildRaw.Length; i++)
            {
                build.Add(new BuildSceneEntry
                {
                    path = buildRaw[i].path ?? "",
                    enabled = buildRaw[i].enabled,
                });
            }
            var active = SceneManager.GetActiveScene();
            return JsonUtility.ToJson(new SceneListResult
            {
                ok = true,
                activeScene = active.IsValid() ? (active.path ?? active.name ?? "") : "",
                openScenes = open.ToArray(),
                buildScenes = build.ToArray(),
            });
#else
            return "{\"ok\":false,\"error\":\"unity_scene_list is only available in the Unity Editor\"}";
#endif
        }

        public static string UndoCheckpointJson(string argsJson)
        {
#if UNITY_EDITOR
            var payload = string.IsNullOrWhiteSpace(argsJson)
                ? new CheckpointPayload()
                : (JsonUtility.FromJson<CheckpointPayload>(argsJson) ?? new CheckpointPayload());
            string label = string.IsNullOrWhiteSpace(payload.label) ? "Pie Checkpoint" : payload.label.Trim();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(label);

            var dirty = new List<string>();
            int count = SceneManager.sceneCount;
            for (int i = 0; i < count; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isLoaded && s.isDirty)
                {
                    string key = string.IsNullOrEmpty(s.path) ? s.name : s.path;
                    dirty.Add(key);
                }
            }
            if (!IssuedCheckpoints.ContainsKey(group))
            {
                CheckpointOrder.Add(group);
                while (CheckpointOrder.Count > MaxCheckpoints)
                {
                    int oldest = CheckpointOrder[0];
                    CheckpointOrder.RemoveAt(0);
                    IssuedCheckpoints.Remove(oldest);
                }
            }
            IssuedCheckpoints[group] = label;
            return JsonUtility.ToJson(new UndoCheckpointResult
            {
                ok = true,
                group = group,
                label = label,
                dirtyScenes = dirty.ToArray(),
            });
#else
            return "{\"ok\":false,\"error\":\"unity_scene_undo_checkpoint is only available in the Unity Editor\"}";
#endif
        }

        public static string UndoRevertJson(string argsJson)
        {
#if UNITY_EDITOR
            var payload = string.IsNullOrWhiteSpace(argsJson)
                ? new RevertPayload()
                : (JsonUtility.FromJson<RevertPayload>(argsJson) ?? new RevertPayload());
            int currentGroup = Undo.GetCurrentGroup();
            if (payload.group < 0 || !IssuedCheckpoints.ContainsKey(payload.group) || payload.group > currentGroup)
            {
                return JsonUtility.ToJson(new UndoRevertResult
                {
                    ok = false,
                    revertedToGroup = payload.group,
                    currentGroup = currentGroup,
                    error = "INVALID_OR_EXPIRED_UNDO_GROUP: expected an active group issued by unity_scene_undo_checkpoint",
                });
            }
            // Invalidate this checkpoint and any nested/newer checkpoints at or above this group boundary.
            for (int i = CheckpointOrder.Count - 1; i >= 0; i--)
            {
                int g = CheckpointOrder[i];
                if (g >= payload.group)
                {
                    CheckpointOrder.RemoveAt(i);
                    IssuedCheckpoints.Remove(g);
                }
            }
            // Rely strictly on Unity Undo to restore scene state and dirtiness without
            // force-clearing dirtiness for mutations not covered by Undo or newly opened scenes.
            Undo.RevertAllDownToGroup(payload.group);
            var remainingDirty = new List<string>();
            int afterCount = SceneManager.sceneCount;
            for (int i = 0; i < afterCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isLoaded && s.isDirty)
                    remainingDirty.Add(string.IsNullOrEmpty(s.path) ? s.name : s.path);
            }
            return JsonUtility.ToJson(new UndoRevertResult
            {
                ok = true,
                revertedToGroup = payload.group,
                currentGroup = Undo.GetCurrentGroup(),
                dirtyScenes = remainingDirty.ToArray(),
                error = "",
            });
#else
            return "{\"ok\":false,\"error\":\"unity_scene_undo_revert is only available in the Unity Editor\"}";
#endif
        }
    }
}
