#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Pie
{
    public static partial class PieUnityHostRuntime
    {
        private static string ReadJsonStringOrRaw(string raw)
        {
            raw = (raw ?? "").Trim();
            if (raw.Length >= 2 && raw[0] == '"' && raw[raw.Length - 1] == '"')
                return UnescapeJsonString(raw.Substring(1, raw.Length - 2));
            return raw;
        }

        private static string UnescapeJsonString(string value)
        {
            var result = new System.Text.StringBuilder();
            for (var i = 0; i < value.Length; i++)
            {
                var ch = value[i];
                if (ch != '\\' || i + 1 >= value.Length)
                {
                    result.Append(ch);
                    continue;
                }

                var escaped = value[++i];
                switch (escaped)
                {
                    case '"': result.Append('"'); break;
                    case '\\': result.Append('\\'); break;
                    case '/': result.Append('/'); break;
                    case 'b': result.Append('\b'); break;
                    case 'f': result.Append('\f'); break;
                    case 'n': result.Append('\n'); break;
                    case 'r': result.Append('\r'); break;
                    case 't': result.Append('\t'); break;
                    case 'u':
                        if (i + 4 >= value.Length)
                            throw new InvalidOperationException("Invalid JSON unicode escape.");
                        var hex = value.Substring(i + 1, 4);
                        result.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default:
                        result.Append(escaped);
                        break;
                }
            }
            return result.ToString();
        }

        private static Type ResolveComponentType(string componentTypeName)
        {
            var requested = (componentTypeName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(requested))
                throw new InvalidOperationException("componentType is required.");

            // Accept assembly-qualified forms ("Pie.PieRunner, Pie.Runtime")
            // by matching on the type-name part; models routinely emit the
            // qualified spelling even though only FullName/ShortName are
            // compared below.
            var typeNameOnly = requested;
            var asmIndex = requested.IndexOf(',');
            if (asmIndex > 0) typeNameOnly = requested.Substring(0, asmIndex).Trim();
            if (string.IsNullOrWhiteSpace(typeNameOnly))
                throw new InvalidOperationException("Component type not found: " + requested);

            var matches = new List<Type>();
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (var i = 0; i < assemblies.Length; i++)
            {
                Type[] types;
                try
                {
                    types = assemblies[i].GetTypes();
                }
                catch
                {
                    continue;
                }

                for (var j = 0; j < types.Length; j++)
                {
                    var type = types[j];
                    if (type == null || !typeof(Component).IsAssignableFrom(type) || type.IsAbstract)
                        continue;
                    if (string.Equals(type.FullName, typeNameOnly, StringComparison.Ordinal)
                        || string.Equals(type.Name, typeNameOnly, StringComparison.Ordinal))
                    {
                        matches.Add(type);
                    }
                }
            }

            if (matches.Count == 0)
                throw new InvalidOperationException("Component type not found: " + requested);
            if (matches.Count > 1)
                throw new InvalidOperationException("Component type is ambiguous: " + requested + ". Use a full type name.");
            return matches[0];
        }

#if UNITY_EDITOR
        private static void MarkSceneObjectChanged(GameObject gameObject)
        {
            if (gameObject == null || UnityEditor.EditorApplication.isPlaying)
                return;
            UnityEditor.EditorUtility.SetDirty(gameObject);
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
        }

        private static void MarkComponentChanged(Component component)
        {
            if (component == null || UnityEditor.EditorApplication.isPlaying)
                return;
            UnityEditor.EditorUtility.SetDirty(component);
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(component.gameObject.scene);
        }
#endif

        private static List<Scene> GetLoadedScenesOrdered(string sceneFilter = null)
        {
            var ordered = new List<Scene>();
            var active = SceneManager.GetActiveScene();
            var matchesFilter = new Func<Scene, bool>(s =>
                s.IsValid() && s.isLoaded && (
                    string.IsNullOrWhiteSpace(sceneFilter)
                    || string.Equals(s.path, sceneFilter, StringComparison.Ordinal)
                    || string.Equals(s.name, sceneFilter, StringComparison.Ordinal)));

            if (matchesFilter(active))
                ordered.Add(active);

            var count = SceneManager.sceneCount;
            for (var i = 0; i < count; i++)
            {
                var candidate = SceneManager.GetSceneAt(i);
                if (!matchesFilter(candidate))
                    continue;
                if (active.IsValid() && candidate == active)
                    continue;
                ordered.Add(candidate);
            }
            return ordered;
        }

        private static PieUnityRef[] QuerySceneObjects(PieUnityQueryPayload payload)
        {
            var limit = Math.Max(1, payload.limit <= 0 ? 20 : payload.limit);
            var results = new List<PieUnityRef>();
            var scenes = GetLoadedScenesOrdered();
            for (var s = 0; s < scenes.Count && results.Count < limit; s++)
            {
                var roots = scenes[s].GetRootGameObjects();
                for (var i = 0; i < roots.Length; i++)
                {
                    CollectMatches(roots[i], payload, results, limit);
                    if (results.Count >= limit)
                        break;
                }
            }

            return results.ToArray();
        }

        private static void CollectMatches(GameObject gameObject, PieUnityQueryPayload payload, List<PieUnityRef> results, int limit)
        {
            if (gameObject == null || results.Count >= limit)
                return;

            if (Matches(gameObject, payload))
                results.Add(ToRef(gameObject));

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount && results.Count < limit; i++)
                CollectMatches(transform.GetChild(i).gameObject, payload, results, limit);
        }

        // Reusable component scratch list for Matches' type filter: a type-
        // filtered scene query walks the whole hierarchy and used to allocate
        // one Component[] per visited object (O(objects × components) garbage
        // in a single synchronous query). GetComponents(List<T>) fills the
        // pooled list instead; [ThreadStatic] keeps it safe if a query is
        // ever dispatched off the main thread through PieDevRpcDispatcher.
        [ThreadStatic]
        private static List<Component> _matchComponentScratch;

        private static bool Matches(GameObject gameObject, PieUnityQueryPayload payload)
        {
            if (gameObject == null)
                return false;

            if (!string.IsNullOrWhiteSpace(payload.scope)
                && !string.Equals(payload.scope, "scene_object", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(payload.name)
                && !string.Equals(gameObject.name, payload.name, StringComparison.Ordinal))
                return false;

            if (!string.IsNullOrWhiteSpace(payload.path)
                && !string.Equals(BuildHierarchyPath(gameObject.transform), payload.path, StringComparison.Ordinal))
                return false;

            if (!string.IsNullOrWhiteSpace(payload.type))
            {
                // Name/path mismatches already short-circuited above; only now
                // pay the component scan, and reuse the scratch list so the
                // per-object array allocation is gone.
                var scratch = _matchComponentScratch ??= new List<Component>(16);
                scratch.Clear();
                gameObject.GetComponents(scratch);
                var matched = false;
                for (var i = 0; i < scratch.Count; i++)
                {
                    var component = scratch[i];
                    var typeName = component != null ? component.GetType().Name : "";
                    var fullName = component != null ? component.GetType().FullName : "";
                    if (string.Equals(typeName, payload.type, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fullName, payload.type, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                    return false;
            }

            return true;
        }

        private static PieUnityRef ResolveTarget(PieUnityRef target)
        {
            if (HasRef(target))
                return target;

            return null;
        }

        private static bool HasRef(PieUnityRef target)
        {
            if (target == null)
                return false;

            return !string.IsNullOrWhiteSpace(target.id)
                || !string.IsNullOrWhiteSpace(target.path)
                || !string.IsNullOrWhiteSpace(target.name);
        }

        private static GameObject ResolveSceneObject(PieUnityRef target)
        {
            if (target == null)
                return null;

            var scenes = GetLoadedScenesOrdered(target.scene);
            if (!string.IsNullOrWhiteSpace(target.id))
            {
                // Instance ID is authoritative when present: never silently fall
                // back to path/name when an explicit ID is stale, or a mutation
                // could destroy/edit a different same-named object.
                var searchScenes = scenes.Count > 0 ? scenes : GetLoadedScenesOrdered();
                for (var s = 0; s < searchScenes.Count; s++)
                {
                    var roots = searchScenes[s].GetRootGameObjects();
                    for (var i = 0; i < roots.Length; i++)
                    {
                        var resolved = ResolveSceneObjectByIdRecursive(roots[i], target.id);
                        if (resolved != null)
                            return resolved;
                    }
                }
                return null;
            }

            if (!string.IsNullOrWhiteSpace(target.path))
            {
                var matches = new List<GameObject>(2);
                for (var s = 0; s < scenes.Count && matches.Count < 2; s++)
                {
                    var roots = scenes[s].GetRootGameObjects();
                    for (var i = 0; i < roots.Length && matches.Count < 2; i++)
                        CollectSceneObjectsByPathRecursive(roots[i], target.path, matches);
                }
                if (matches.Count > 1)
                    throw new InvalidOperationException($"Ambiguous scene object path '{target.path}'; specify ref.id.");
                return matches.Count == 1 ? matches[0] : null;
            }

            if (!string.IsNullOrWhiteSpace(target.name))
            {
                var matches = new List<GameObject>(2);
                for (var s = 0; s < scenes.Count && matches.Count < 2; s++)
                {
                    var roots = scenes[s].GetRootGameObjects();
                    for (var i = 0; i < roots.Length && matches.Count < 2; i++)
                        CollectSceneObjectsByNameRecursive(roots[i], target.name, matches);
                }
                if (matches.Count > 1)
                    throw new InvalidOperationException($"Ambiguous scene object name '{target.name}'; specify ref.id or ref.path.");
                return matches.Count == 1 ? matches[0] : null;
            }

            return null;
        }

        private static GameObject ResolveSceneObjectByIdRecursive(GameObject gameObject, string id)
        {
            if (gameObject == null)
                return null;
            if (string.Equals(id, gameObject.GetInstanceID().ToString(), StringComparison.Ordinal))
                return gameObject;

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount; i++)
            {
                var resolved = ResolveSceneObjectByIdRecursive(transform.GetChild(i).gameObject, id);
                if (resolved != null)
                    return resolved;
            }
            return null;
        }

        private static void CollectSceneObjectsByPathRecursive(GameObject gameObject, string path, List<GameObject> matches)
        {
            if (gameObject == null || matches.Count >= 2)
                return;
            if (string.Equals(path, BuildHierarchyPath(gameObject.transform), StringComparison.Ordinal))
                matches.Add(gameObject);

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount && matches.Count < 2; i++)
                CollectSceneObjectsByPathRecursive(transform.GetChild(i).gameObject, path, matches);
        }

        private static void CollectSceneObjectsByNameRecursive(GameObject gameObject, string name, List<GameObject> matches)
        {
            if (gameObject == null || matches.Count >= 2)
                return;
            if (string.Equals(name, gameObject.name, StringComparison.Ordinal))
                matches.Add(gameObject);

            var transform = gameObject.transform;
            for (var i = 0; i < transform.childCount && matches.Count < 2; i++)
                CollectSceneObjectsByNameRecursive(transform.GetChild(i).gameObject, name, matches);
        }

        private static GameObject ResolveSceneObjectByQuery(string nameOrPath)
        {
            var payload = new PieUnityQueryPayload
            {
                scope = "scene_object",
                name = nameOrPath.IndexOf('/') >= 0 ? "" : nameOrPath,
                path = nameOrPath.IndexOf('/') >= 0 ? nameOrPath : "",
                limit = 2,
            };
            var refs = QuerySceneObjects(payload);
            if (refs.Length != 1)
                return null;
            return ResolveSceneObject(refs[0]);
        }

        private static PieUnityRef ToRef(GameObject gameObject)
        {
            return new PieUnityRef
            {
                scope = "scene_object",
                mode = PieUnityCapabilityRegistry.Mode,
                id = gameObject.GetInstanceID().ToString(),
                path = BuildHierarchyPath(gameObject.transform),
                name = gameObject.name ?? "",
                type = gameObject.GetType().FullName ?? "UnityEngine.GameObject",
                scene = gameObject.scene.path ?? gameObject.scene.name ?? "",
                parentPath = gameObject.transform.parent != null ? BuildHierarchyPath(gameObject.transform.parent) : "",
            };
        }

        private static string[] GetComponentTypes(GameObject gameObject)
        {
            var components = gameObject.GetComponents<Component>();
            var items = new List<string>();
            for (var i = 0; i < components.Length; i++)
            {
                var type = components[i] != null ? components[i].GetType().FullName : "";
                if (!string.IsNullOrWhiteSpace(type))
                    items.Add(type);
            }
            return items.ToArray();
        }

        private static string BuildHierarchyPath(Transform transform)
        {
            if (transform == null)
                return "";

            var names = new List<string>();
            var current = transform;
            while (current != null)
            {
                names.Add(current.name ?? "");
                current = current.parent;
            }
            names.Reverse();
            return string.Join("/", names.ToArray());
        }

    }
}

#endif
