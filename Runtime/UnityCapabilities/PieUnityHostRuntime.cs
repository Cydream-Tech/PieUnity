#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Pie
{
    public static class PieUnityHostRuntime
    {
        public static string QueryJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<PieUnityQueryPayload>(argsJson ?? "{}") ?? new PieUnityQueryPayload();
            var refs = QuerySceneObjects(payload);

            var result = new PieUnityQueryResult
            {
                scope = string.IsNullOrWhiteSpace(payload.scope) ? "scene_object" : payload.scope,
                summary = $"Found {refs.Length} scene object(s).",
                results = refs,
            };
            return JsonUtility.ToJson(result);
        }

        public static string InspectJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<PieUnityInspectPayload>(argsJson ?? "{}") ?? new PieUnityInspectPayload();
            var target = ResolveTarget(payload.target);
            if (target == null)
                throw new InvalidOperationException("target is required.");

            var gameObject = ResolveSceneObject(target);
            if (gameObject == null)
                throw new InvalidOperationException("Target scene object not found.");

            var componentTypes = GetComponentTypes(gameObject);
            var inspect = new PieUnityInspectResult
            {
                summary = $"Inspected {gameObject.name}.",
                target = ToRef(gameObject),
                found = true,
                activeSelf = gameObject.activeSelf,
                activeInHierarchy = gameObject.activeInHierarchy,
                childCount = gameObject.transform.childCount,
                componentTypes = componentTypes,
                position = gameObject.transform.position,
                rotation = gameObject.transform.eulerAngles,
                scale = gameObject.transform.localScale,
            };
            return JsonUtility.ToJson(inspect);
        }

        public static string ApplyJson(string argsJson)
        {
            var payload = JsonUtility.FromJson<PieUnityApplyPayload>(argsJson ?? "{}") ?? new PieUnityApplyPayload();
            var action = (payload.action ?? "").Trim();
            if (string.IsNullOrWhiteSpace(action))
                throw new InvalidOperationException("action is required.");

            if (string.Equals(action, "create_scene_object", StringComparison.OrdinalIgnoreCase))
                return CreateSceneObjectJson(payload);

            if (string.Equals(action, "set_transform", StringComparison.OrdinalIgnoreCase))
                return SetTransformJson(payload);
            if (string.Equals(action, "destroy_scene_object", StringComparison.OrdinalIgnoreCase))
                return DestroySceneObjectJson(payload);
            if (string.Equals(action, "set_active", StringComparison.OrdinalIgnoreCase))
                return SetActiveJson(payload);
            if (string.Equals(action, "set_parent", StringComparison.OrdinalIgnoreCase))
                return SetParentJson(payload);
            if (string.Equals(action, "set_name", StringComparison.OrdinalIgnoreCase))
                return SetNameJson(payload);
            if (string.Equals(action, "set_tag_layer", StringComparison.OrdinalIgnoreCase))
                return SetTagLayerJson(payload);
            if (string.Equals(action, "add_component", StringComparison.OrdinalIgnoreCase))
                return AddComponentJson(payload);
            if (string.Equals(action, "remove_component", StringComparison.OrdinalIgnoreCase))
                return RemoveComponentJson(payload);
            if (string.Equals(action, "set_component_enabled", StringComparison.OrdinalIgnoreCase))
                return SetComponentEnabledJson(payload);
            if (string.Equals(action, "set_component_property", StringComparison.OrdinalIgnoreCase))
                return SetComponentPropertyJson(payload, argsJson ?? "{}");

            // Unknown actions are almost always model guesses; list the
            // valid set so the next call can succeed without a manifest
            // round-trip.
            throw new InvalidOperationException(
                "Unsupported action: " + action + ". Valid actions: create_scene_object, destroy_scene_object, " +
                "set_transform, set_active, set_parent, set_name, set_tag_layer, add_component, remove_component, " +
                "set_component_enabled, set_component_property.");
        }

        public static string RefreshJson()
        {
#if UNITY_EDITOR
            // ForceSynchronousImport turned every refresh into a synchronous
            // import pass — hundreds of ms to seconds on the main thread, paid
            // on the exact frame the agent called the tool. A plain Refresh()
            // batches imports instead, and in Play Mode it is deferred to the
            // editor's next idle via delayCall so a running game frame never
            // hosts the import pass at all.
            if (UnityEditor.EditorApplication.isPlaying)
            {
                UnityEditor.EditorApplication.delayCall += () =>
                {
                    try
                    {
                        UnityEditor.AssetDatabase.Refresh();
                    }
                    catch (Exception ex)
                    {
                        PieDiagnostics.Warning($"[PieUnityHostRuntime] Deferred refresh failed: {ex.Message}");
                    }
                };
                return "{\"refreshed\":true,\"deferred\":true,\"summary\":\"Editor assets refresh deferred to editor idle (play mode).\"}";
            }
            UnityEditor.AssetDatabase.Refresh();
            var editorFocused = UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            var focusedJson = editorFocused ? "true" : "false";
            if (!editorFocused && !Application.isBatchMode)
            {
                return "{\"refreshed\":false,\"queued\":true,\"editorFocused\":false,\"summary\":\"Editor is unfocused; AssetDatabase.Refresh was queued but Unity may defer import until focus returns. For C# changes without focusing, call unity_recompile with explicit paths.\"}";
            }
            return "{\"refreshed\":true,\"editorFocused\":" + focusedJson + ",\"summary\":\"Editor assets refreshed.\"}";
#else
            return "{\"refreshed\":false,\"summary\":\"Refresh is a no-op in runtime mode.\"}";
#endif
        }

        private static string CreateSceneObjectJson(PieUnityApplyPayload payload)
        {
            var requestedName = (payload.name ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(requestedName))
            {
                var existingRefs = QuerySceneObjects(new PieUnityQueryPayload
                {
                    scope = "scene_object",
                    name = requestedName,
                    limit = 3,
                });

                if (existingRefs.Length > 1)
                {
                    throw new InvalidOperationException(
                        "Multiple scene objects already exist with name " + requestedName + ". Reuse or select one existing object instead of creating another duplicate.");
                }

                if (existingRefs.Length == 1)
                {
                    var existingObject = ResolveSceneObject(existingRefs[0]);
                    if (existingObject == null)
                        throw new InvalidOperationException("Existing scene object could not be resolved: " + requestedName);

                    ApplySceneObjectPlacement(existingObject, payload, createdNew: false);
                    var existingRef = ToRef(existingObject);
                    var reusedResult = new PieUnityApplyResult
                    {
                        action = "create_scene_object",
                        summary = "Reused existing scene object " + existingObject.name + ".",
                        target = existingRef,
                        createdRefs = new PieUnityRef[0],
                    };
                    return JsonUtility.ToJson(reusedResult);
                }
            }

            var gameObject = CreateSceneObject(payload);
            if (gameObject == null)
                throw new InvalidOperationException("Failed to create scene object.");

            ApplySceneObjectPlacement(gameObject, payload, createdNew: true);

#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
            {
                UnityEditor.Undo.RegisterCreatedObjectUndo(gameObject, "Create " + gameObject.name);
                UnityEditor.Selection.activeGameObject = gameObject;
                UnityEditor.EditorGUIUtility.PingObject(gameObject);
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
            }
#endif

            var targetRef = ToRef(gameObject);
            var result = new PieUnityApplyResult
            {
                action = "create_scene_object",
                summary = "Created scene object " + gameObject.name + ".",
                target = targetRef,
                createdRefs = new[] { targetRef },
            };
            return JsonUtility.ToJson(result);
        }

        private static void ApplySceneObjectPlacement(GameObject gameObject, PieUnityApplyPayload payload, bool createdNew)
        {
            if (gameObject == null)
                throw new InvalidOperationException("Scene object is required.");

            if (HasRef(payload.parentRef) || !string.IsNullOrWhiteSpace(payload.parentName))
            {
                var parentRef = ResolveTarget(payload.parentRef);
                GameObject parent = parentRef != null ? ResolveSceneObject(parentRef) : null;
                if (parent == null && !string.IsNullOrWhiteSpace(payload.parentName))
                    parent = ResolveSceneObjectByQuery(payload.parentName);
                if (parent == null)
                {
                    if (createdNew)
                    {
                        if (Application.isPlaying) UnityEngine.Object.Destroy(gameObject);
                        else UnityEngine.Object.DestroyImmediate(gameObject);
                    }
                    throw new InvalidOperationException("Parent object not found.");
                }

                gameObject.transform.SetParent(parent.transform, false);
            }

            if (!string.IsNullOrWhiteSpace(payload.name))
                gameObject.name = payload.name.Trim();
            gameObject.transform.position = new Vector3(payload.x, payload.y, payload.z);

#if UNITY_EDITOR
            if (!createdNew && !UnityEditor.EditorApplication.isPlaying)
            {
                UnityEditor.Selection.activeGameObject = gameObject;
                UnityEditor.EditorGUIUtility.PingObject(gameObject);
                UnityEditor.EditorUtility.SetDirty(gameObject);
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
            }
#endif
        }

        private static string SetTransformJson(PieUnityApplyPayload payload)
        {
            if (!payload.applyPosition && !payload.applyRotation && !payload.applyScale)
                throw new InvalidOperationException("set_transform requires at least one of applyPosition, applyRotation, or applyScale to be true.");

            var gameObject = ResolveApplyTarget(payload);
#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
                UnityEditor.Undo.RecordObject(gameObject.transform, "Pie Set Transform");
#endif

            if (payload.applyPosition)
                gameObject.transform.position = new Vector3(payload.x, payload.y, payload.z);
            if (payload.applyRotation)
                gameObject.transform.eulerAngles = new Vector3(payload.rotX, payload.rotY, payload.rotZ);
            if (payload.applyScale)
                gameObject.transform.localScale = new Vector3(payload.scaleX, payload.scaleY, payload.scaleZ);

#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif

            var result = new PieUnityApplyResult
            {
                action = "set_transform",
                summary = "Updated transform for " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            };
            return JsonUtility.ToJson(result);
        }

        private static string DestroySceneObjectJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload, requireExplicitTarget: true);
            var targetRef = ToRef(gameObject);
            var deferred = false;
#if UNITY_EDITOR
            if (UnityEditor.EditorApplication.isPlaying)
            {
                UnityEngine.Object.Destroy(gameObject);
                deferred = true;
            }
            else
            {
                UnityEditor.Undo.DestroyObjectImmediate(gameObject);
            }
#else
            UnityEngine.Object.Destroy(gameObject);
            deferred = true;
#endif
            var result = new PieUnityApplyResult
            {
                action = "destroy_scene_object",
                summary = deferred
                    ? "Scheduled deferred destroy for scene object " + targetRef.name + " (takes effect on the next advancing Play frame)."
                    : "Destroyed scene object " + targetRef.name + ".",
                deferred = deferred,
                target = targetRef,
                createdRefs = new PieUnityRef[0],
            };
            return JsonUtility.ToJson(result);
        }

        private static string SetActiveJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
                UnityEditor.Undo.RecordObject(gameObject, "Pie Set Active");
#endif
            gameObject.SetActive(payload.active);
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_active",
                summary = "Set active for " + gameObject.name + " to " + payload.active + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetParentJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            if (!HasRef(payload.parentRef) && string.IsNullOrWhiteSpace(payload.parentName))
                throw new InvalidOperationException("parentRef or parentName is required.");

            var parentRef = ResolveTarget(payload.parentRef);
            var parent = parentRef != null ? ResolveSceneObject(parentRef) : null;
            if (parent == null && !string.IsNullOrWhiteSpace(payload.parentName))
                parent = ResolveSceneObjectByQuery(payload.parentName);
            if (parent == null)
                throw new InvalidOperationException("Parent object not found.");

#if UNITY_EDITOR
            if (!UnityEditor.EditorApplication.isPlaying)
                UnityEditor.Undo.SetTransformParent(gameObject.transform, parent.transform, "Pie Set Parent");
            else
                gameObject.transform.SetParent(parent.transform, false);
#else
            gameObject.transform.SetParent(parent.transform, false);
#endif
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_parent",
                summary = "Set parent for " + gameObject.name + " to " + parent.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetNameJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var nextName = (payload.name ?? "").Trim();
            if (string.IsNullOrWhiteSpace(nextName))
                throw new InvalidOperationException("name is required.");
            gameObject.name = nextName;
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_name",
                summary = "Renamed scene object to " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetTagLayerJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var changed = false;
            if (!string.IsNullOrWhiteSpace(payload.tag))
            {
                gameObject.tag = payload.tag.Trim();
                changed = true;
            }
            if (payload.layer >= 0)
            {
                gameObject.layer = payload.layer;
                changed = true;
            }
            if (!changed)
                throw new InvalidOperationException("tag or layer is required.");
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_tag_layer",
                summary = "Updated tag/layer for " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string AddComponentJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var componentType = ResolveComponentType(payload.componentType);
            var component = gameObject.AddComponent(componentType);
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "add_component",
                summary = "Added component " + component.GetType().FullName + " to " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string RemoveComponentJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload, requireExplicitTarget: true);
            var componentType = ResolveComponentType(payload.componentType);
            if (componentType == typeof(Transform))
                throw new InvalidOperationException("Transform cannot be removed.");
            var component = gameObject.GetComponent(componentType);
            if (component == null)
                throw new InvalidOperationException("Component not found on " + gameObject.name + ": " + componentType.FullName);
#if UNITY_EDITOR
            if (UnityEditor.EditorApplication.isPlaying) UnityEngine.Object.Destroy(component);
            else
            {
                UnityEngine.Object.DestroyImmediate(component);
                MarkSceneObjectChanged(gameObject);
            }
#else
            UnityEngine.Object.Destroy(component);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "remove_component",
                summary = "Removed component " + componentType.FullName + " from " + gameObject.name + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetComponentEnabledJson(PieUnityApplyPayload payload)
        {
            var gameObject = ResolveApplyTarget(payload);
            var componentType = ResolveComponentType(payload.componentType);
            var component = ResolveSingleComponent(gameObject, componentType);
            var enabledProperty = component.GetType().GetProperty(
                "enabled",
                BindingFlags.Instance | BindingFlags.Public);
            if (enabledProperty == null || !enabledProperty.CanWrite || enabledProperty.PropertyType != typeof(bool))
                throw new InvalidOperationException("Component does not expose a writable bool enabled property: " + componentType.FullName);

            enabledProperty.SetValue(component, payload.enabled, null);
#if UNITY_EDITOR
            MarkSceneObjectChanged(gameObject);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_component_enabled",
                summary = "Set enabled for " + componentType.FullName + " on " + gameObject.name + " to " + payload.enabled + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static string SetComponentPropertyJson(PieUnityApplyPayload payload, string argsJson)
        {
            var gameObject = ResolveApplyTarget(payload);
            var componentType = ResolveComponentType(payload.componentType);
            var component = ResolveSingleComponent(gameObject, componentType);
            var propertyName = (payload.propertyName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(propertyName))
                throw new InvalidOperationException("propertyName is required.");

            if (!TryExtractJsonProperty(argsJson, "value", out var rawValue))
                throw new InvalidOperationException("value is required.");

            var bindingFlags = BindingFlags.Instance | BindingFlags.Public;
            var field = component.GetType().GetField(propertyName, bindingFlags);
            if (field != null)
            {
                if (field.IsInitOnly || field.IsLiteral)
                    throw new InvalidOperationException("Component field is not writable: " + propertyName);
                var converted = ConvertJsonValue(rawValue, field.FieldType);
                field.SetValue(component, converted);
#if UNITY_EDITOR
                MarkComponentChanged(component);
#endif
                return JsonUtility.ToJson(new PieUnityApplyResult
                {
                    action = "set_component_property",
                    summary = "Set field " + propertyName + " on " + componentType.FullName + ".",
                    target = ToRef(gameObject),
                    createdRefs = new PieUnityRef[0],
                });
            }

            var property = component.GetType().GetProperty(propertyName, bindingFlags);
            if (property == null)
                throw new InvalidOperationException("Component property or field not found: " + propertyName);
            if (!property.CanWrite)
                throw new InvalidOperationException("Component property is not writable: " + propertyName);
            if (property.GetIndexParameters().Length > 0)
                throw new InvalidOperationException("Indexed component properties are not supported: " + propertyName);

            var propertyValue = ConvertJsonValue(rawValue, property.PropertyType);
            property.SetValue(component, propertyValue, null);
#if UNITY_EDITOR
            MarkComponentChanged(component);
#endif
            return JsonUtility.ToJson(new PieUnityApplyResult
            {
                action = "set_component_property",
                summary = "Set property " + propertyName + " on " + componentType.FullName + ".",
                target = ToRef(gameObject),
                createdRefs = new PieUnityRef[0],
            });
        }

        private static GameObject CreateSceneObject(PieUnityApplyPayload payload)
        {
            var primitiveType = (payload.primitiveType ?? "").Trim();
            if (string.IsNullOrWhiteSpace(primitiveType))
                return new GameObject(string.IsNullOrWhiteSpace(payload.name) ? "GameObject" : payload.name.Trim());

            switch (primitiveType.ToLowerInvariant())
            {
                case "cube": return GameObject.CreatePrimitive(PrimitiveType.Cube);
                case "sphere": return GameObject.CreatePrimitive(PrimitiveType.Sphere);
                case "capsule": return GameObject.CreatePrimitive(PrimitiveType.Capsule);
                case "cylinder": return GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                case "plane": return GameObject.CreatePrimitive(PrimitiveType.Plane);
                case "quad": return GameObject.CreatePrimitive(PrimitiveType.Quad);
                // Models guess plural/camelCase spellings constantly; list the
                // valid set so the retry succeeds without a schema round-trip.
                default: throw new InvalidOperationException(
                    "Unsupported primitiveType: " + primitiveType +
                    ". Valid values: cube, sphere, capsule, cylinder, plane, quad " +
                    "(omit primitiveType for an empty GameObject).");
            }
        }

        private static GameObject ResolveApplyTarget(PieUnityApplyPayload payload, bool requireExplicitTarget = false)
        {
            var hasExplicitTarget = HasRef(payload.target);
            var target = ResolveTarget(payload.target);
            if (target == null)
            {
                if (hasExplicitTarget)
                    throw new InvalidOperationException("Target not found.");
                throw new InvalidOperationException(requireExplicitTarget
                    ? "Explicit target is required for this destructive action."
                    : "target is required.");
            }

            var gameObject = ResolveSceneObject(target);
            if (gameObject == null)
                throw new InvalidOperationException("Target scene object not found.");
            return gameObject;
        }

        private static Component ResolveSingleComponent(GameObject gameObject, Type componentType)
        {
            if (gameObject == null)
                throw new InvalidOperationException("Scene object is required.");
            if (componentType == null)
                throw new InvalidOperationException("componentType is required.");

            var components = gameObject.GetComponents(componentType);
            if (components == null || components.Length == 0)
                throw new InvalidOperationException("Component not found on " + gameObject.name + ": " + componentType.FullName);
            if (components.Length > 1)
                throw new InvalidOperationException("Multiple components of type " + componentType.FullName + " found on " + gameObject.name + ". Multiple same-type components are not supported by this action.");
            return components[0];
        }

        private static object ConvertJsonValue(string rawValue, Type targetType)
        {
            if (targetType == null)
                throw new InvalidOperationException("Target member type is unavailable.");

            var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
                throw new InvalidOperationException("UnityEngine.Object reference values are not supported by set_component_property.");
            if (type.IsArray || (type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type)))
                throw new InvalidOperationException("Array, list, dictionary, and nested collection values are not supported by set_component_property.");

            var raw = (rawValue ?? "").Trim();
            if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase))
            {
                if (!type.IsValueType || Nullable.GetUnderlyingType(targetType) != null)
                    return null;
                throw new InvalidOperationException("null is not valid for " + type.FullName);
            }

            if (type == typeof(string))
                return ReadJsonStringOrRaw(raw);
            if (type == typeof(bool))
                return ParseJsonBool(raw);
            if (type.IsEnum)
            {
                var enumRaw = ReadJsonStringOrRaw(raw);
                try
                {
                    return Enum.Parse(type, enumRaw, true);
                }
                catch
                {
                    // Enum values are a finite set; list them so the model's
                    // next guess lands (it constantly invents case/plurals).
                    throw new InvalidOperationException(
                        "Invalid enum value '" + enumRaw + "' for " + type.FullName +
                        ". Valid values: " + string.Join(", ", Enum.GetNames(type)) + ".");
                }
            }
            if (IsNumericType(type))
                return Convert.ChangeType(ParseJsonDouble(raw), type, CultureInfo.InvariantCulture);
            if (type == typeof(Vector2))
                return new Vector2(ReadRequiredJsonFloat(raw, "x"), ReadRequiredJsonFloat(raw, "y"));
            if (type == typeof(Vector3))
                return new Vector3(ReadRequiredJsonFloat(raw, "x"), ReadRequiredJsonFloat(raw, "y"), ReadRequiredJsonFloat(raw, "z"));
            if (type == typeof(Color))
                return new Color(
                    ReadRequiredJsonFloat(raw, "r"),
                    ReadRequiredJsonFloat(raw, "g"),
                    ReadRequiredJsonFloat(raw, "b"),
                    TryReadJsonNumberMember(raw, "a", out var a) ? a : 1f);

            // List what ConvertJsonValue CAN do so the model can pick a
            // convertible representation instead of guessing again.
            throw new InvalidOperationException(
                "Unsupported component property type: " + type.FullName +
                ". Supported: string, bool, enum, numeric, Vector2, Vector3, Color.");
        }

        private static bool IsNumericType(Type type)
        {
            return type == typeof(byte)
                || type == typeof(sbyte)
                || type == typeof(short)
                || type == typeof(ushort)
                || type == typeof(int)
                || type == typeof(uint)
                || type == typeof(long)
                || type == typeof(ulong)
                || type == typeof(float)
                || type == typeof(double)
                || type == typeof(decimal);
        }

        private static bool ParseJsonBool(string raw)
        {
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
                return false;
            throw new InvalidOperationException("Expected boolean JSON value.");
        }

        private static double ParseJsonDouble(string raw)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new InvalidOperationException("Expected numeric JSON value.");
            return value;
        }

        private static float ReadRequiredJsonFloat(string raw, string memberName)
        {
            if (TryReadJsonNumberMember(raw, memberName, out var value))
                return value;
            throw new InvalidOperationException("Missing numeric JSON member: " + memberName);
        }

        private static bool TryReadJsonNumberMember(string raw, string memberName, out float value)
        {
            value = 0f;
            if (!TryExtractJsonProperty(raw, memberName, out var memberRaw))
                return false;
            if (!float.TryParse(memberRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                throw new InvalidOperationException("JSON member " + memberName + " must be numeric.");
            return true;
        }

        private static bool TryExtractJsonProperty(string json, string propertyName, out string rawValue)
        {
            rawValue = "";
            var text = json ?? "";
            var key = "\"" + propertyName + "\"";
            for (var i = 0; i < text.Length; i++)
            {
                if (!StringStartsWith(text, i, key))
                    continue;
                var cursor = i + key.Length;
                cursor = SkipWhitespace(text, cursor);
                if (cursor >= text.Length || text[cursor] != ':')
                    continue;
                cursor = SkipWhitespace(text, cursor + 1);
                var end = FindJsonValueEnd(text, cursor);
                if (end <= cursor)
                    return false;
                rawValue = text.Substring(cursor, end - cursor);
                return true;
            }
            return false;
        }

        private static int SkipWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
                index++;
            return index;
        }

        private static bool StringStartsWith(string text, int index, string value)
        {
            if (index < 0 || index + value.Length > text.Length)
                return false;
            return string.CompareOrdinal(text, index, value, 0, value.Length) == 0;
        }

        private static int FindJsonValueEnd(string text, int start)
        {
            if (start >= text.Length)
                return start;

            var first = text[start];
            if (first == '"')
            {
                var escaped = false;
                for (var i = start + 1; i < text.Length; i++)
                {
                    var ch = text[i];
                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }
                    if (ch == '\\')
                    {
                        escaped = true;
                        continue;
                    }
                    if (ch == '"')
                        return i + 1;
                }
                return text.Length;
            }

            if (first == '{' || first == '[')
            {
                var depth = 0;
                var inString = false;
                var escaped = false;
                for (var i = start; i < text.Length; i++)
                {
                    var ch = text[i];
                    if (inString)
                    {
                        if (escaped)
                        {
                            escaped = false;
                            continue;
                        }
                        if (ch == '\\')
                        {
                            escaped = true;
                            continue;
                        }
                        if (ch == '"')
                            inString = false;
                        continue;
                    }
                    if (ch == '"')
                    {
                        inString = true;
                        continue;
                    }
                    if (ch == '{' || ch == '[')
                        depth++;
                    if (ch == '}' || ch == ']')
                    {
                        depth--;
                        if (depth == 0)
                            return i + 1;
                    }
                }
                return text.Length;
            }

            for (var i = start; i < text.Length; i++)
            {
                var ch = text[i];
                if (ch == ',' || ch == '}')
                    return i;
            }
            return text.Length;
        }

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
