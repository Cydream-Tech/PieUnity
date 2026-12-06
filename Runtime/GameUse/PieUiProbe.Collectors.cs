using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using UIElements = UnityEngine.UIElements;

namespace Pie.GameUse
{
    public static partial class PieUiProbe
    {
        private sealed class UguiReflectionCache
        {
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

        private static bool CollectUguiElements(
            PieUiProbeOptions opts,
            int screenW,
            int screenH,
            List<PieUiElementSnapshot> output,
            ref bool truncated)
        {
            Ugui.EnsureInitialized();
            var canvases = UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            if (canvases == null || canvases.Length == 0) return false;

            object eventSystem = Ugui.EventSystemCurrentProp?.GetValue(null);
            object pointerData = (eventSystem != null && Ugui.PointerEventDataCtor != null)
                ? Ugui.PointerEventDataCtor.Invoke(new[] { eventSystem })
                : null;
            IList raycastResults = (pointerData != null && Ugui.RaycastListType != null)
                ? (IList)Activator.CreateInstance(Ugui.RaycastListType)
                : null;

            bool foundAnyCanvas = false;
            var seen = new HashSet<int>();
            var clipRects = new List<PieUiRect>(4);

            for (int c = 0; c < canvases.Length && !truncated; c++)
            {
                var canvas = canvases[c];
                if (canvas == null || !canvas.isActiveAndEnabled || !canvas.gameObject.activeInHierarchy) continue;
                if (!canvas.isRootCanvas) continue;
                foundAnyCanvas = true;

                Camera cam = ResolveCanvasCamera(canvas);
                var rects = canvas.GetComponentsInChildren<RectTransform>(false);
                for (int i = 0; i < rects.Length; i++)
                {
                    var rt = rects[i];
                    if (rt == null || !rt.gameObject.activeInHierarchy) continue;
                    int id = rt.gameObject.GetInstanceID();
                    if (!seen.Add(id)) continue;

                    if (!ClassifyUguiNode(rt, opts.MaxTextLength, out string role, out bool interactable, out string text, out string value))
                    {
                        if (!opts.IncludeNonInteractive || string.IsNullOrEmpty(text)) continue;
                        role = "label";
                        interactable = false;
                    }

                    if (!CheckCanvasGroupsVisible(rt, ref interactable)) continue;

                    var screenRect = ComputeRectTransformScreenRect(rt, cam);
                    if (screenRect.IsEmpty) continue;

                    clipRects.Clear();
                    string scrollContainerRef = CollectUguiClipRects(rt, cam, clipRects);
                    var viewport = EvaluateViewport(screenRect, screenW, screenH, clipRects);
                    if (!viewport.InViewport && !opts.IncludeOffViewport) continue;

                    bool raycastAvailable = false;
                    bool hitSelf = false;
                    string topmostPath = "";
                    if (viewport.InViewport && eventSystem != null && pointerData != null && raycastResults != null && Ugui.EventSystemRaycastAllMethod != null)
                    {
                        raycastAvailable = true;
                        raycastResults.Clear();
                        Ugui.PointerPositionProp?.SetValue(pointerData, new Vector2(viewport.ClickX, viewport.ClickY));
                        Ugui.EventSystemRaycastAllMethod.Invoke(eventSystem, new object[] { pointerData, raycastResults });
                        if (raycastResults.Count > 0)
                        {
                            if (IsPanelRaycasterHit(raycastResults[0], out _))
                            {
                                hitSelf = false;
                                topmostPath = "uitk:panel";
                            }
                            else
                            {
                                var hitGo = Ugui.RaycastGameObjectProp?.GetValue(raycastResults[0]) as GameObject;
                                if (hitGo != null)
                                {
                                    bool forScroll = string.Equals(role, "scrollview", StringComparison.Ordinal);
                                    if (interactable && !TryGetUnambiguousUguiRecipient(hitGo, forScroll, out var effective, out string ambigPath))
                                    {
                                        hitSelf = false;
                                        topmostPath = ambigPath;
                                    }
                                    else if (interactable && TryGetUnambiguousUguiRecipient(hitGo, forScroll, out effective, out _) && effective != null)
                                    {
                                        hitSelf = effective == rt.gameObject;
                                        if (!hitSelf) topmostPath = BuildTransformPath(effective.transform);
                                    }
                                    else
                                    {
                                        hitSelf = hitGo == rt.gameObject
                                            || hitGo.transform.IsChildOf(rt.transform);
                                        if (!hitSelf) topmostPath = BuildTransformPath(hitGo.transform);
                                    }
                                }
                            }
                        }
                    }

                    var occ = EvaluateOcclusion(interactable, viewport.InViewport, raycastAvailable, hitSelf, topmostPath);
                    if (output.Count >= opts.MaxElements)
                    {
                        truncated = true;
                        break;
                    }

                    output.Add(new PieUiElementSnapshot
                    {
                        Ref = "ugui:" + id.ToString(CultureInfo.InvariantCulture),
                        Backend = "ugui",
                        Role = role,
                        Name = rt.gameObject.name,
                        Path = BuildTransformPath(rt),
                        Text = text,
                        Value = value,
                        Interactable = interactable,
                        InViewport = viewport.InViewport,
                        Occluded = occ.Occluded,
                        OccludedBy = occ.OccludedBy,
                        Clickable = occ.Clickable,
                        ScrollContainerRef = scrollContainerRef,
                        ScreenRect = screenRect,
                        ClickX = viewport.ClickX,
                        ClickY = viewport.ClickY,
                        NormalizedX = screenW > 0 ? viewport.ClickX / screenW : 0f,
                        NormalizedY = screenH > 0 ? viewport.ClickY / screenH : 0f,
                    });
                }
            }

            return foundAnyCanvas;
        }

        private static bool ClassifyUguiNode(
            RectTransform rt,
            int maxTextLength,
            out string role,
            out bool interactable,
            out string text,
            out string value)
        {
            role = "element";
            interactable = false;
            text = "";
            value = "";

            Component scrollRect = Ugui.ScrollRectType != null ? rt.GetComponent(Ugui.ScrollRectType) : null;
            if (scrollRect != null && scrollRect is Behaviour sb && sb.isActiveAndEnabled)
            {
                role = "scrollview";
                interactable = true;
                if (Ugui.ScrollVerticalPosProp != null)
                {
                    object v = Ugui.ScrollVerticalPosProp.GetValue(scrollRect);
                    if (v is float f) value = Math.Round(f, 3).ToString("0.###", CultureInfo.InvariantCulture);
                }
                return true;
            }

            Component selectable = Ugui.SelectableType != null ? rt.GetComponent(Ugui.SelectableType) : null;
            if (selectable != null && selectable is Behaviour selBehaviour && selBehaviour.isActiveAndEnabled)
            {
                interactable = Ugui.IsInteractableMethod != null && (bool)Ugui.IsInteractableMethod.Invoke(selectable, null);
                if (Ugui.ButtonType != null && Ugui.ButtonType.IsInstanceOfType(selectable)) role = "button";
                else if (Ugui.ToggleType != null && Ugui.ToggleType.IsInstanceOfType(selectable))
                {
                    role = "toggle";
                    if (Ugui.ToggleIsOnProp != null) value = (bool)Ugui.ToggleIsOnProp.GetValue(selectable) ? "true" : "false";
                }
                else if (Ugui.SliderType != null && Ugui.SliderType.IsInstanceOfType(selectable))
                {
                    role = "slider";
                    if (Ugui.SliderValueProp != null) value = Convert.ToSingle(Ugui.SliderValueProp.GetValue(selectable), CultureInfo.InvariantCulture).ToString("0.###", CultureInfo.InvariantCulture);
                }
                else if ((Ugui.InputFieldType != null && Ugui.InputFieldType.IsInstanceOfType(selectable))
                    || (Ugui.TmpInputFieldType != null && Ugui.TmpInputFieldType.IsInstanceOfType(selectable)))
                {
                    role = "textfield";
                    object raw = Ugui.InputFieldType != null && Ugui.InputFieldType.IsInstanceOfType(selectable)
                        ? Ugui.InputFieldTextProp?.GetValue(selectable)
                        : Ugui.TmpInputTextProp?.GetValue(selectable);
                    value = TruncateText(raw as string, maxTextLength);
                }
                else role = "selectable";

                text = ExtractUguiText(rt, maxTextLength);
                return true;
            }

            text = ExtractDirectUguiText(rt, maxTextLength);
            return false;
        }

        private static string ExtractDirectUguiText(Transform t, int maxTextLength)
        {
            if (Ugui.TmpTextType != null)
            {
                var tmp = t.GetComponent(Ugui.TmpTextType);
                if (tmp != null && Ugui.TmpTextProp != null)
                {
                    string s = TruncateText(Ugui.TmpTextProp.GetValue(tmp) as string, maxTextLength);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            if (Ugui.TextType != null)
            {
                var txt = t.GetComponent(Ugui.TextType);
                if (txt != null && Ugui.TextProp != null)
                {
                    string s = TruncateText(Ugui.TextProp.GetValue(txt) as string, maxTextLength);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            return "";
        }

        private static string ExtractUguiText(RectTransform root, int maxTextLength)
        {
            string direct = ExtractDirectUguiText(root, maxTextLength);
            if (!string.IsNullOrEmpty(direct)) return direct;
            if (Ugui.TmpTextType != null)
            {
                var tmp = root.GetComponentInChildren(Ugui.TmpTextType, false);
                if (tmp != null && Ugui.TmpTextProp != null)
                {
                    string s = TruncateText(Ugui.TmpTextProp.GetValue(tmp) as string, maxTextLength);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            if (Ugui.TextType != null)
            {
                var txt = root.GetComponentInChildren(Ugui.TextType, false);
                if (txt != null && Ugui.TextProp != null)
                {
                    string s = TruncateText(Ugui.TextProp.GetValue(txt) as string, maxTextLength);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            return "";
        }

        private static bool CheckCanvasGroupsVisible(Transform t, ref bool interactable)
        {
            var cur = t;
            while (cur != null)
            {
                var group = cur.GetComponent<CanvasGroup>();
                if (group != null)
                {
                    if (group.alpha <= 0.01f) return false;
                    if (!group.interactable || !group.blocksRaycasts) interactable = false;
                    if (group.ignoreParentGroups) break;
                }
                cur = cur.parent;
            }
            return true;
        }

        private static Camera ResolveCanvasCamera(Canvas canvas)
        {
            if (canvas.renderMode == RenderMode.ScreenSpaceOverlay) return null;
            return canvas.worldCamera != null ? canvas.worldCamera : Camera.main;
        }

        private static PieUiRect ComputeRectTransformScreenRect(RectTransform rt, Camera cam)
        {
            rt.GetWorldCorners(WorldCornersScratch);
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                Vector3 sp = cam != null ? cam.WorldToScreenPoint(WorldCornersScratch[i]) : WorldCornersScratch[i];
                if (cam != null && sp.z < 0f) return new PieUiRect(0f, 0f, 0f, 0f);
                if (sp.x < minX) minX = sp.x;
                if (sp.y < minY) minY = sp.y;
                if (sp.x > maxX) maxX = sp.x;
                if (sp.y > maxY) maxY = sp.y;
            }
            return new PieUiRect(minX, minY, maxX - minX, maxY - minY);
        }

        private static string CollectUguiClipRects(RectTransform rt, Camera cam, List<PieUiRect> clipRects)
        {
            string scrollContainerRef = "";
            var cur = rt.parent;
            while (cur != null)
            {
                var curRt = cur as RectTransform;
                if (curRt != null)
                {
                    if (Ugui.ScrollRectType != null)
                    {
                        var scroll = cur.GetComponent(Ugui.ScrollRectType);
                        if (scroll != null && scroll is Behaviour sb && sb.isActiveAndEnabled)
                        {
                            if (string.IsNullOrEmpty(scrollContainerRef))
                                scrollContainerRef = "ugui:" + cur.gameObject.GetInstanceID().ToString(CultureInfo.InvariantCulture);
                            var vp = Ugui.ScrollViewportProp?.GetValue(scroll) as RectTransform ?? curRt;
                            clipRects.Add(ComputeRectTransformScreenRect(vp, cam));
                        }
                    }
                    if ((Ugui.RectMask2DType != null && cur.GetComponent(Ugui.RectMask2DType) is Behaviour rm && rm.isActiveAndEnabled)
                        || (Ugui.MaskType != null && cur.GetComponent(Ugui.MaskType) is Behaviour mk && mk.isActiveAndEnabled))
                    {
                        clipRects.Add(ComputeRectTransformScreenRect(curRt, cam));
                    }
                }
                cur = cur.parent;
            }
            return scrollContainerRef;
        }

        private static string BuildTransformPath(Transform t)
        {
            if (t == null) return "";
            var parts = new List<string>(8);
            var cur = t;
            while (cur != null)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        private readonly struct ActiveUiToolkitDoc
        {
            public readonly UIElements.UIDocument Doc;
            public readonly UIElements.IPanel Panel;
            public readonly Rect PanelBound;
            public readonly float PanelOrder;
            public readonly bool HasRuntimeCreationIndex;
            public readonly int RuntimeCreationIndex;
            public readonly float DocOrder;

            public ActiveUiToolkitDoc(
                UIElements.UIDocument doc,
                UIElements.IPanel panel,
                Rect panelBound,
                float panelOrder,
                bool hasRuntimeCreationIndex,
                int runtimeCreationIndex,
                float docOrder)
            {
                Doc = doc;
                Panel = panel;
                PanelBound = panelBound;
                PanelOrder = panelOrder;
                HasRuntimeCreationIndex = hasRuntimeCreationIndex;
                RuntimeCreationIndex = runtimeCreationIndex;
                DocOrder = docOrder;
            }
        }

        private static bool TryGetRuntimePanelCreationIndex(UIElements.IPanel panel, out int creationIndex)
        {
            creationIndex = 0;
            if (panel == null) return false;
            try
            {
                var t = panel.GetType();
                while (t != null)
                {
                    var field = t.GetField("m_RuntimePanelCreationIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (field != null && field.GetValue(panel) is int idx)
                    {
                        creationIndex = idx;
                        return true;
                    }
                    t = t.BaseType;
                }
            }
            catch { /* fallback to fail-closed equal-priority check */ }
            return false;
        }

        private static List<ActiveUiToolkitDoc> GetPrimaryScreenUiToolkitDocs()
        {
            var result = new List<ActiveUiToolkitDoc>();
            var docs = UnityEngine.Object.FindObjectsByType<UIElements.UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            if (docs == null || docs.Length == 0) return result;
            for (int d = 0; d < docs.Length; d++)
            {
                var doc = docs[d];
                if (doc == null || !doc.isActiveAndEnabled || doc.rootVisualElement == null) continue;
                var ps = doc.panelSettings;
                // Exclude render-texture and non-primary-display panels whose bounds do not map to primary Screen.
                if (ps != null && (ps.targetTexture != null || ps.targetDisplay != 0)) continue;
                var panel = doc.rootVisualElement.panel;
                if (panel == null || panel.visualTree == null) continue;
                var panelBound = panel.visualTree.worldBound;
                if (panelBound.width <= 0.5f || panelBound.height <= 0.5f) continue;
                float panelOrder = ps != null ? ps.sortingOrder : 0f;
                bool hasCreationIdx = TryGetRuntimePanelCreationIndex(panel, out int creationIdx);
                result.Add(new ActiveUiToolkitDoc(doc, panel, panelBound, panelOrder, hasCreationIdx, creationIdx, doc.sortingOrder));
            }
            // Highest panel sortingOrder first; break equal-priority cross-panel ties using Unity's
            // actual m_RuntimePanelCreationIndex (higher creation index = frontmost, matching
            // UIElementsRuntimeUtility.SortPanels + DefaultEventSystem reverse traversal).
            result.Sort((a, b) =>
            {
                int cmp = b.PanelOrder.CompareTo(a.PanelOrder);
                if (cmp != 0) return cmp;
                if (!ReferenceEquals(a.Panel, b.Panel) && a.HasRuntimeCreationIndex && b.HasRuntimeCreationIndex)
                {
                    int createCmp = b.RuntimeCreationIndex.CompareTo(a.RuntimeCreationIndex);
                    if (createCmp != 0) return createCmp;
                }
                return b.DocOrder.CompareTo(a.DocOrder);
            });
            return result;
        }

        private static bool CollectUiToolkitElements(
            PieUiProbeOptions opts,
            int screenW,
            int screenH,
            List<PieUiElementSnapshot> output,
            ref bool truncated)
        {
            var sortedDocs = GetPrimaryScreenUiToolkitDocs();
            if (sortedDocs.Count == 0) return false;

            Ugui.EnsureInitialized();
            object eventSystem = Ugui.EventSystemCurrentProp?.GetValue(null);

            bool foundAny = false;
            var allDocRoots = new HashSet<UIElements.VisualElement>();
            for (int d = 0; d < sortedDocs.Count; d++)
            {
                if (sortedDocs[d].Doc != null && sortedDocs[d].Doc.rootVisualElement != null)
                    allDocRoots.Add(sortedDocs[d].Doc.rootVisualElement);
            }
            var clipRects = new List<PieUiRect>(4);
            for (int d = 0; d < sortedDocs.Count && !truncated; d++)
            {
                var entry = sortedDocs[d];
                foundAny = true;
                int docId = entry.Doc.GetInstanceID();
                TraverseVisualElement(
                    entry.Doc.rootVisualElement, entry.Doc.rootVisualElement, allDocRoots,
                    docId, 0, entry.Doc.gameObject.name, entry.Doc.gameObject.name,
                    d, sortedDocs, eventSystem, entry.Panel, entry.PanelBound,
                    screenW, screenH, opts, clipRects, "", output, ref truncated);
            }
            return foundAny;
        }

        private static bool IsPanelRaycasterHit(object raycastResult, out UIElements.IPanel hitPanel)
        {
            hitPanel = null;
            if (raycastResult == null) return false;
            object mod = Ugui.RaycastModuleField != null
                ? Ugui.RaycastModuleField.GetValue(raycastResult)
                : Ugui.RaycastModuleProp?.GetValue(raycastResult);
            if (mod == null) return false;
            bool isPanelRaycaster = (Ugui.PanelRaycasterType != null && Ugui.PanelRaycasterType.IsInstanceOfType(mod))
                || string.Equals(mod.GetType().Name, "PanelRaycaster", StringComparison.Ordinal);
            if (!isPanelRaycaster) return false;
            if (Ugui.PanelRaycasterPanelProp != null)
                hitPanel = Ugui.PanelRaycasterPanelProp.GetValue(mod) as UIElements.IPanel;
            else
                hitPanel = mod.GetType().GetProperty("panel", BindingFlags.Public | BindingFlags.Instance)?.GetValue(mod) as UIElements.IPanel;
            return true;
        }

        private static bool TryCheckGlobalToolkitBlockers(
            int docIndex,
            List<ActiveUiToolkitDoc> sortedDocs,
            object eventSystem,
            float screenX,
            float screenY,
            int screenW,
            int screenH,
            out string blockerPath)
        {
            blockerPath = "";
            var cur = sortedDocs[docIndex];
            // 1. Inspect EventSystem.RaycastAll in front-to-back order, distinguishing uGUI
            // GraphicRaycaster overlays from UI Toolkit's PanelRaycasters. When EventSystem
            // confirms our own panel is frontmost, treat that native Unity order as authoritative
            // and do NOT override it with the approximate fallback panel-order loop below.
            if (eventSystem != null && TryRaycastAllEventSystem(eventSystem, screenX, screenY, out _, out IList hits))
            {
                for (int i = 0; i < hits.Count; i++)
                {
                    object h = hits[i];
                    if (IsPanelRaycasterHit(h, out var hitPanel))
                    {
                        if (ReferenceEquals(hitPanel, cur.Panel)) return false; // Authoritative: our own panel is frontmost!
                        if (hitPanel != null)
                        {
                            blockerPath = "uitk:panel";
                            return true;
                        }
                        continue;
                    }
                    var uguiGo = Ugui.RaycastGameObjectProp?.GetValue(h) as GameObject;
                    if (uguiGo != null)
                    {
                        blockerPath = "ugui:" + BuildTransformPath(uguiGo.transform);
                        return true;
                    }
                }
            }
            // 2. Fallback when EventSystem has no raycast hit for this panel: check higher-priority panels
            // AND fail closed if an equal-priority panel overlaps without known runtime creation order.
            for (int i = 0; i < sortedDocs.Count; i++)
            {
                if (i == docIndex) continue;
                var other = sortedDocs[i];
                if (ReferenceEquals(other.Panel, cur.Panel)) continue;
                bool strictlyHigher = other.PanelOrder > cur.PanelOrder;
                bool equalOrder = Math.Abs(other.PanelOrder - cur.PanelOrder) <= 1e-4f;
                if (!strictlyHigher && !equalOrder) continue;
                bool otherIsFrontOrAmbiguous = strictlyHigher
                    || !cur.HasRuntimeCreationIndex
                    || !other.HasRuntimeCreationIndex
                    || other.RuntimeCreationIndex >= cur.RuntimeCreationIndex;
                if (!otherIsFrontOrAmbiguous) continue;
                var pt = ScreenPointToPanelPoint(screenX, screenY, other.PanelBound, screenW, screenH);
                var picked = other.Panel.Pick(pt);
                if (picked != null)
                {
                    bool ambiguousTie = equalOrder && (!cur.HasRuntimeCreationIndex || !other.HasRuntimeCreationIndex || other.RuntimeCreationIndex == cur.RuntimeCreationIndex);
                    blockerPath = ambiguousTie
                        ? "uitk:ambiguous_equal_priority_panel"
                        : ("uitk:" + BuildVisualElementPath(picked));
                    return true;
                }
            }
            return false;
        }

        private sealed class UitkElementIdentity
        {
            public readonly long Id;
            public UitkElementIdentity(long id) { Id = id; }
        }

        private static readonly ConditionalWeakTable<UIElements.VisualElement, UitkElementIdentity> UitkElementIds =
            new ConditionalWeakTable<UIElements.VisualElement, UitkElementIdentity>();
        private static long _nextUitkElementId;

        internal static long GetVisualElementInstanceId(UIElements.VisualElement ve)
        {
            if (ve == null) return 0;
            if (UitkElementIds.TryGetValue(ve, out var existing)) return existing.Id;
            long id = Interlocked.Increment(ref _nextUitkElementId);
            UitkElementIds.Add(ve, new UitkElementIdentity(id));
            return id;
        }

        internal static UIElements.VisualElement GetEffectiveUiToolkitRecipient(
            UIElements.VisualElement picked,
            UIElements.VisualElement docRoot,
            bool forScroll)
        {
            var cur = picked;
            while (cur != null)
            {
                if (forScroll)
                {
                    if (cur is UIElements.ScrollView && cur.enabledInHierarchy) return cur;
                }
                else if (!(cur is UIElements.ScrollView)
                    && ClassifyUiToolkitNode(cur, 16, out _, out bool isInt, out _, out _)
                    && isInt)
                {
                    return cur;
                }
                if (ReferenceEquals(cur, docRoot)) break;
                cur = cur.hierarchy.parent;
            }
            return picked;
        }

        private static string BuildDocumentRelativeRef(int docId, string docName, UIElements.VisualElement docRoot, UIElements.VisualElement target)
        {
            var segs = new List<string>(8);
            var cur = target;
            while (cur != null)
            {
                bool isDocRoot = ReferenceEquals(cur, docRoot);
                var parent = isDocRoot ? null : cur.hierarchy.parent;
                int idx = isDocRoot ? 0 : (parent != null ? Math.Max(0, parent.hierarchy.IndexOf(cur)) : 0);
                string seg = !string.IsNullOrEmpty(cur.name) ? cur.name : cur.GetType().Name;
                segs.Add(seg + "[" + idx.ToString(CultureInfo.InvariantCulture) + "]");
                if (isDocRoot) break;
                cur = parent;
            }
            segs.Reverse();
            string prefix = string.IsNullOrEmpty(docName) ? "" : (docName + "/");
            long instId = GetVisualElementInstanceId(target);
            return "uitk:" + docId.ToString(CultureInfo.InvariantCulture)
                + ":" + instId.ToString(CultureInfo.InvariantCulture)
                + ":" + prefix + string.Join("/", segs);
        }

        private static void TraverseVisualElement(
            UIElements.VisualElement ve,
            UIElements.VisualElement currentDocRoot,
            HashSet<UIElements.VisualElement> allDocRoots,
            int docId,
            int siblingIndex,
            string path,
            string indexedPath,
            int docIndex,
            List<ActiveUiToolkitDoc> sortedDocs,
            object eventSystem,
            UIElements.IPanel panel,
            Rect panelBound,
            int screenW,
            int screenH,
            PieUiProbeOptions opts,
            List<PieUiRect> clipRects,
            string scrollContainerRef,
            List<PieUiElementSnapshot> output,
            ref bool truncated)
        {
            if (truncated || ve == null || !ve.visible) return;
            // Stop at nested UIDocument root boundaries so every VisualElement has exactly one
            // canonical owning UIDocument (its nearest enclosing UIDocument), matching VerifyTargetAtPoint.
            if (!ReferenceEquals(ve, currentDocRoot) && allDocRoots != null && allDocRoots.Contains(ve)) return;
            var style = ve.resolvedStyle;
            if (style.display == UIElements.DisplayStyle.None || style.opacity <= 0.01f) return;

            string nodeSegment = !string.IsNullOrEmpty(ve.name) ? ve.name : ve.GetType().Name;
            string currentPath = string.IsNullOrEmpty(path) ? nodeSegment : (path + "/" + nodeSegment);
            string indexedSeg = nodeSegment + "[" + siblingIndex.ToString(CultureInfo.InvariantCulture) + "]";
            string currentIndexedPath = string.IsNullOrEmpty(indexedPath) ? indexedSeg : (indexedPath + "/" + indexedSeg);
            long instId = GetVisualElementInstanceId(ve);
            string nodeRef = "uitk:" + docId.ToString(CultureInfo.InvariantCulture)
                + ":" + instId.ToString(CultureInfo.InvariantCulture)
                + ":" + currentIndexedPath;

            bool isScrollView = ve is UIElements.ScrollView;
            bool isInteractive = ClassifyUiToolkitNode(ve, opts.MaxTextLength, out string role, out bool interactable, out string text, out string value);

            if (isInteractive || (opts.IncludeNonInteractive && !string.IsNullOrEmpty(text)))
            {
                var wb = ve.worldBound;
                var screenRect = PanelRectToScreenRect(wb, panelBound, screenW, screenH);
                if (!screenRect.IsEmpty)
                {
                    var viewport = EvaluateViewport(screenRect, screenW, screenH, clipRects);
                    var clickViewport = ResolveUiToolkitClickViewport(ve, viewport, panelBound, screenW, screenH, clipRects);
                    if (viewport.InViewport || opts.IncludeOffViewport)
                    {
                        bool hitSelf = false;
                        string topmostPath = "";
                        bool raycastAvailable = false;
                        if (clickViewport.InViewport)
                        {
                            raycastAvailable = true;
                            if (TryCheckGlobalToolkitBlockers(docIndex, sortedDocs, eventSystem, clickViewport.ClickX, clickViewport.ClickY, screenW, screenH, out string globalBlocker))
                            {
                                hitSelf = false;
                                topmostPath = globalBlocker;
                            }
                            else
                            {
                                var panelPoint = ScreenPointToPanelPoint(clickViewport.ClickX, clickViewport.ClickY, panelBound, screenW, screenH);
                                var picked = panel.Pick(panelPoint);
                                if (picked != null)
                                {
                                    var effective = interactable
                                        ? GetEffectiveUiToolkitRecipient(picked, currentDocRoot, isScrollView)
                                        : picked;
                                    hitSelf = ReferenceEquals(effective, ve)
                                        || (!interactable && IsSameOrDescendant(picked, ve));
                                    if (!hitSelf) topmostPath = BuildVisualElementPath(effective ?? picked);
                                }
                            }
                        }

                        var occ = EvaluateOcclusion(interactable, clickViewport.InViewport, raycastAvailable, hitSelf, topmostPath);
                        if (output.Count >= opts.MaxElements)
                        {
                            truncated = true;
                            return;
                        }
                        output.Add(new PieUiElementSnapshot
                        {
                            Ref = nodeRef,
                            Backend = "uitoolkit",
                            Role = role,
                            Name = nodeSegment,
                            Path = currentPath,
                            Text = text,
                            Value = value,
                            Interactable = interactable,
                            InViewport = viewport.InViewport,
                            Occluded = occ.Occluded,
                            OccludedBy = occ.OccludedBy,
                            Clickable = occ.Clickable,
                            ScrollContainerRef = isScrollView ? "" : scrollContainerRef,
                            ScreenRect = screenRect,
                            ClickX = clickViewport.ClickX,
                            ClickY = clickViewport.ClickY,
                            NormalizedX = screenW > 0 ? clickViewport.ClickX / screenW : 0f,
                            NormalizedY = screenH > 0 ? clickViewport.ClickY / screenH : 0f,
                        });
                    }
                }
            }

            bool pushedClip = false;
            string childScrollRef = scrollContainerRef;
            if (isScrollView)
            {
                var sv = (UIElements.ScrollView)ve;
                var vpEl = sv.contentViewport ?? sv;
                clipRects.Add(PanelRectToScreenRect(vpEl.worldBound, panelBound, screenW, screenH));
                pushedClip = true;
                childScrollRef = nodeRef;
            }

            int childCount = ve.hierarchy.childCount;
            for (int i = 0; i < childCount && !truncated; i++)
            {
                TraverseVisualElement(
                    ve.hierarchy[i], currentDocRoot, allDocRoots,
                    docId, i, currentPath, currentIndexedPath,
                    docIndex, sortedDocs, eventSystem, panel, panelBound,
                    screenW, screenH, opts, clipRects, childScrollRef, output, ref truncated);
            }

            if (pushedClip) clipRects.RemoveAt(clipRects.Count - 1);
        }

        private static bool ClassifyUiToolkitNode(
            UIElements.VisualElement ve,
            int maxTextLength,
            out string role,
            out bool interactable,
            out string text,
            out string value)
        {
            role = "element";
            interactable = ve.enabledInHierarchy && (ve.pickingMode == UIElements.PickingMode.Position || HasOwnedPickableDescendant(ve));
            text = "";
            value = "";

            if (ve is UIElements.Button btn)
            {
                role = "button";
                text = TruncateText(btn.text, maxTextLength);
                return true;
            }
            if (ve is UIElements.Toggle tog)
            {
                role = "toggle";
                text = TruncateText(tog.label, maxTextLength);
                value = tog.value ? "true" : "false";
                return true;
            }
            if (ve is UIElements.Slider slider)
            {
                role = "slider";
                text = TruncateText(slider.label, maxTextLength);
                value = slider.value.ToString("0.###", CultureInfo.InvariantCulture);
                return true;
            }
            if (ve is UIElements.TextField field)
            {
                role = "textfield";
                text = TruncateText(field.label, maxTextLength);
                value = TruncateText(field.value, maxTextLength);
                return true;
            }
            if (ve is UIElements.ScrollView sv)
            {
                role = "scrollview";
                value = Math.Round(sv.scrollOffset.y, 1).ToString("0.#", CultureInfo.InvariantCulture);
                return true;
            }
            if (ve is UIElements.TextElement te)
            {
                role = "label";
                interactable = false;
                text = TruncateText(te.text, maxTextLength);
                return false;
            }
            return false;
        }

        private static PieUiRect PanelRectToScreenRect(Rect wb, Rect panelBound, int screenW, int screenH)
        {
            if (wb.width <= 0.5f || wb.height <= 0.5f || panelBound.width <= 0.5f || panelBound.height <= 0.5f)
                return new PieUiRect(0f, 0f, 0f, 0f);
            float sx = screenW / panelBound.width;
            float sy = screenH / panelBound.height;
            float x = (wb.xMin - panelBound.xMin) * sx;
            float topDownY = (wb.yMax - panelBound.yMin) * sy;
            float y = screenH - topDownY;
            return new PieUiRect(x, y, wb.width * sx, wb.height * sy);
        }

        private static Vector2 ScreenPointToPanelPoint(float screenX, float screenY, Rect panelBound, int screenW, int screenH)
        {
            float px = panelBound.xMin + (screenW > 0 ? (screenX / screenW) * panelBound.width : 0f);
            float py = panelBound.yMin + (screenH > 0 ? ((screenH - screenY) / screenH) * panelBound.height : 0f);
            return new Vector2(px, py);
        }

        private static bool IsSameOrDescendant(UIElements.VisualElement candidate, UIElements.VisualElement ancestor)
        {
            var cur = candidate;
            while (cur != null)
            {
                if (ReferenceEquals(cur, ancestor)) return true;
                cur = cur.hierarchy.parent;
            }
            return false;
        }

        private static string BuildVisualElementPath(UIElements.VisualElement ve)
        {
            var parts = new List<string>(8);
            var cur = ve;
            while (cur != null)
            {
                parts.Add(!string.IsNullOrEmpty(cur.name) ? cur.name : cur.GetType().Name);
                cur = cur.hierarchy.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }
    }
}
