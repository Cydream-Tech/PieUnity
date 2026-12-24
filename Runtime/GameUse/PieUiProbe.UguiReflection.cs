// Runtime/GameUse/PieUiProbe.UguiReflection.cs
// Partial of PieUiProbe: cached reflection metadata for UnityEngine.UI / EventSystems / TMPro,
// cached ExecuteEvents generic handlers, and pooled raycast scratch buffers.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Pie.GameUse
{
    public static partial class PieUiProbe
    {
        private sealed class UguiReflectionCache
        {
            public sealed class ExecuteEventEntry
            {
                public object HandlerDelegate;
                public MethodInfo ExecuteMethod;
                public MethodInfo ExecuteHierarchyMethod;
                public MethodInfo GetEventHandlerMethod;
            }

            public bool Initialized;
            public Type EventSystemType;
            public PropertyInfo EventSystemCurrentProp;
            public PropertyInfo EventSystemCurrentInputModuleProp;
            public MethodInfo EventSystemRaycastAllMethod;
            public Type StandaloneInputModuleType;
            public Type PointerEventDataType;
            public ConstructorInfo PointerEventDataCtor;
            public PropertyInfo PointerPositionProp;
            public PropertyInfo PointerButtonProp;
            public PropertyInfo PointerClickCountProp;
            public PropertyInfo PointerCurrentRaycastProp;
            public PropertyInfo PointerPressRaycastProp;
            public PropertyInfo PointerScrollDeltaProp;
            public PropertyInfo PointerPressProp;
            public PropertyInfo RawPointerPressProp;
            public PropertyInfo PointerClickProp;
            public PropertyInfo PointerPressPositionProp;
            public PropertyInfo PointerEligibleForClickProp;
            public PropertyInfo PointerEnterProp;
            public FieldInfo PointerHoveredField;
            public PropertyInfo SendPointerHoverToParentProp;
            public FieldInfo SendPointerHoverToParentField;
            public Type PointerInputButtonType;
            public Type ExecuteEventsType;
            public Type BaseEventDataType;
            public Type RaycastResultType;
            public PropertyInfo RaycastGameObjectProp;
            public FieldInfo RaycastModuleField;
            public PropertyInfo RaycastModuleProp;
            public Type PanelRaycasterType;
            public PropertyInfo PanelRaycasterPanelProp;
            public Type RaycastListType;

            public Type SelectableType;
            public MethodInfo IsInteractableMethod;
            public Type ButtonType;
            public Type ToggleType;
            public PropertyInfo ToggleIsOnProp;
            public Type SliderType;
            public PropertyInfo SliderValueProp;
            public Type ScrollRectType;
            public PropertyInfo ScrollViewportProp;
            public PropertyInfo ScrollVerticalPosProp;
            public Type InputFieldType;
            public PropertyInfo InputFieldTextProp;
            public Type TextType;
            public PropertyInfo TextProp;
            public Type RectMask2DType;
            public Type MaskType;

            public Type TmpTextType;
            public PropertyInfo TmpTextProp;
            public Type TmpInputFieldType;
            public PropertyInfo TmpInputTextProp;

            private MethodInfo _executeGenericDef;
            private MethodInfo _executeHierarchyGenericDef;
            private MethodInfo _getEventHandlerGenericDef;
            private readonly Dictionary<string, ExecuteEventEntry> _executeEventEntries =
                new Dictionary<string, ExecuteEventEntry>(StringComparer.Ordinal);

            private object _pooledEventSystem;
            private object _pooledPointerData;
            private IList _pooledRaycastResults;
            private readonly object[] _pooledRaycastArgs = new object[2];

            public bool CanRaycast => PointerEventDataCtor != null && RaycastListType != null && EventSystemRaycastAllMethod != null;

            public void EnsureInitialized()
            {
                if (Initialized) return;
                Initialized = true;
                EventSystemType = FindType("UnityEngine.EventSystems.EventSystem");
                StandaloneInputModuleType = FindType("UnityEngine.EventSystems.StandaloneInputModule");
                PointerEventDataType = FindType("UnityEngine.EventSystems.PointerEventData");
                PointerInputButtonType = FindType("UnityEngine.EventSystems.PointerEventData+InputButton");
                ExecuteEventsType = FindType("UnityEngine.EventSystems.ExecuteEvents");
                BaseEventDataType = FindType("UnityEngine.EventSystems.BaseEventData");
                RaycastResultType = FindType("UnityEngine.EventSystems.RaycastResult");
                SelectableType = FindType("UnityEngine.UI.Selectable");
                ButtonType = FindType("UnityEngine.UI.Button");
                ToggleType = FindType("UnityEngine.UI.Toggle");
                SliderType = FindType("UnityEngine.UI.Slider");
                ScrollRectType = FindType("UnityEngine.UI.ScrollRect");
                InputFieldType = FindType("UnityEngine.UI.InputField");
                TextType = FindType("UnityEngine.UI.Text");
                RectMask2DType = FindType("UnityEngine.UI.RectMask2D");
                MaskType = FindType("UnityEngine.UI.Mask");
                TmpTextType = FindType("TMPro.TMP_Text");
                TmpInputFieldType = FindType("TMPro.TMP_InputField");

                if (EventSystemType != null && PointerEventDataType != null && RaycastResultType != null)
                {
                    EventSystemCurrentProp = EventSystemType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    EventSystemCurrentInputModuleProp = EventSystemType.GetProperty("currentInputModule", BindingFlags.Public | BindingFlags.Instance);
                    RaycastListType = typeof(List<>).MakeGenericType(RaycastResultType);
                    EventSystemRaycastAllMethod = EventSystemType.GetMethod("RaycastAll", new[] { PointerEventDataType, RaycastListType });
                    PointerEventDataCtor = PointerEventDataType.GetConstructor(new[] { EventSystemType });
                    PointerPositionProp = PointerEventDataType.GetProperty("position", BindingFlags.Public | BindingFlags.Instance);
                    PointerButtonProp = PointerEventDataType.GetProperty("button", BindingFlags.Public | BindingFlags.Instance);
                    PointerClickCountProp = PointerEventDataType.GetProperty("clickCount", BindingFlags.Public | BindingFlags.Instance);
                    PointerCurrentRaycastProp = PointerEventDataType.GetProperty("pointerCurrentRaycast", BindingFlags.Public | BindingFlags.Instance);
                    PointerPressRaycastProp = PointerEventDataType.GetProperty("pointerPressRaycast", BindingFlags.Public | BindingFlags.Instance);
                    PointerScrollDeltaProp = PointerEventDataType.GetProperty("scrollDelta", BindingFlags.Public | BindingFlags.Instance);
                    PointerPressProp = PointerEventDataType.GetProperty("pointerPress", BindingFlags.Public | BindingFlags.Instance);
                    RawPointerPressProp = PointerEventDataType.GetProperty("rawPointerPress", BindingFlags.Public | BindingFlags.Instance);
                    PointerClickProp = PointerEventDataType.GetProperty("pointerClick", BindingFlags.Public | BindingFlags.Instance);
                    PointerPressPositionProp = PointerEventDataType.GetProperty("pressPosition", BindingFlags.Public | BindingFlags.Instance);
                    PointerEligibleForClickProp = PointerEventDataType.GetProperty("eligibleForClick", BindingFlags.Public | BindingFlags.Instance);
                    PointerEnterProp = PointerEventDataType.GetProperty("pointerEnter", BindingFlags.Public | BindingFlags.Instance);
                    PointerHoveredField = PointerEventDataType.GetField("hovered", BindingFlags.Public | BindingFlags.Instance);
                    var baseInputModuleType = FindType("UnityEngine.EventSystems.BaseInputModule");
                    SendPointerHoverToParentProp = baseInputModuleType?.GetProperty("sendPointerHoverToParent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    SendPointerHoverToParentField = baseInputModuleType?.GetField("m_SendPointerHoverToParent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    RaycastGameObjectProp = RaycastResultType.GetProperty("gameObject", BindingFlags.Public | BindingFlags.Instance);
                    RaycastModuleField = RaycastResultType.GetField("module", BindingFlags.Public | BindingFlags.Instance);
                    RaycastModuleProp = RaycastResultType.GetProperty("module", BindingFlags.Public | BindingFlags.Instance);
                    PanelRaycasterType = FindType("UnityEngine.UIElements.PanelRaycaster");
                    PanelRaycasterPanelProp = PanelRaycasterType?.GetProperty("panel", BindingFlags.Public | BindingFlags.Instance);
                }

                if (ExecuteEventsType != null)
                {
                    var methods = ExecuteEventsType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        var m = methods[i];
                        if (!m.IsGenericMethodDefinition) continue;
                        var paramCount = m.GetParameters().Length;
                        if (m.Name == "Execute" && paramCount == 3)
                            _executeGenericDef = m;
                        else if (m.Name == "ExecuteHierarchy" && paramCount == 3)
                            _executeHierarchyGenericDef = m;
                        else if (m.Name == "GetEventHandler" && paramCount == 1)
                            _getEventHandlerGenericDef = m;
                    }
                }

                IsInteractableMethod = SelectableType?.GetMethod("IsInteractable", BindingFlags.Public | BindingFlags.Instance);
                ToggleIsOnProp = ToggleType?.GetProperty("isOn", BindingFlags.Public | BindingFlags.Instance);
                SliderValueProp = SliderType?.GetProperty("value", BindingFlags.Public | BindingFlags.Instance);
                ScrollViewportProp = ScrollRectType?.GetProperty("viewport", BindingFlags.Public | BindingFlags.Instance);
                ScrollVerticalPosProp = ScrollRectType?.GetProperty("verticalNormalizedPosition", BindingFlags.Public | BindingFlags.Instance);
                InputFieldTextProp = InputFieldType?.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                TextProp = TextType?.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                TmpTextProp = TmpTextType?.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                TmpInputTextProp = TmpInputFieldType?.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
            }

            public ExecuteEventEntry GetExecuteEventEntry(string handlerPropertyName)
            {
                if (ExecuteEventsType == null || string.IsNullOrEmpty(handlerPropertyName))
                    return null;
                if (_executeEventEntries.TryGetValue(handlerPropertyName, out var cached))
                    return cached;

                ExecuteEventEntry entry = null;
                var handlerProp = ExecuteEventsType.GetProperty(handlerPropertyName, BindingFlags.Public | BindingFlags.Static);
                var handlerDelegate = handlerProp?.GetValue(null);
                if (handlerDelegate != null)
                {
                    var genericArgs = handlerDelegate.GetType().GetGenericArguments();
                    if (genericArgs.Length > 0)
                    {
                        var handlerInterfaceType = genericArgs[0];
                        entry = new ExecuteEventEntry
                        {
                            HandlerDelegate = handlerDelegate,
                            ExecuteMethod = _executeGenericDef?.MakeGenericMethod(handlerInterfaceType),
                            ExecuteHierarchyMethod = _executeHierarchyGenericDef?.MakeGenericMethod(handlerInterfaceType),
                            GetEventHandlerMethod = _getEventHandlerGenericDef?.MakeGenericMethod(handlerInterfaceType),
                        };
                    }
                }

                _executeEventEntries[handlerPropertyName] = entry;
                return entry;
            }

            public bool TryRaycastAllPooled(object eventSystem, float x, float y, out IList results)
            {
                results = null;
                if (eventSystem == null || !CanRaycast)
                    return false;

                if (!ReferenceEquals(_pooledEventSystem, eventSystem) || _pooledPointerData == null)
                {
                    _pooledEventSystem = eventSystem;
                    _pooledPointerData = PointerEventDataCtor.Invoke(new[] { eventSystem });
                }
                if (_pooledRaycastResults == null)
                    _pooledRaycastResults = (IList)Activator.CreateInstance(RaycastListType);

                _pooledRaycastResults.Clear();
                PointerPositionProp?.SetValue(_pooledPointerData, new Vector2(x, y));
                _pooledRaycastArgs[0] = _pooledPointerData;
                _pooledRaycastArgs[1] = _pooledRaycastResults;
                EventSystemRaycastAllMethod.Invoke(eventSystem, _pooledRaycastArgs);
                results = _pooledRaycastResults;
                return results.Count > 0;
            }

            private static Type FindType(string fullName)
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    var t = assemblies[i].GetType(fullName, false);
                    if (t != null) return t;
                }
                return null;
            }
        }

        private static readonly UguiReflectionCache Ugui = new UguiReflectionCache();
        private static readonly Vector3[] WorldCornersScratch = new Vector3[4];
    }
}
