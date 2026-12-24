// Runtime/GameUse/PieUiProbe.Ugui.cs
// Partial of PieUiProbe: uGUI canvas element discovery, text extraction,
// viewport clipping, and raycast occlusion checks.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Pie.GameUse
{
    public static partial class PieUiProbe
    {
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
            bool canRaycast = eventSystem != null && Ugui.CanRaycast;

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
                    if (viewport.InViewport && canRaycast)
                    {
                        raycastAvailable = true;
                        if (Ugui.TryRaycastAllPooled(eventSystem, viewport.ClickX, viewport.ClickY, out IList raycastResults))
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
                                    if (interactable)
                                    {
                                        if (!TryGetUnambiguousUguiRecipient(hitGo, forScroll, out var effective, out string ambigPath))
                                        {
                                            hitSelf = false;
                                            topmostPath = ambigPath;
                                        }
                                        else if (effective != null)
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
    }
}
