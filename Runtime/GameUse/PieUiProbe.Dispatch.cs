using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UIElements = UnityEngine.UIElements;

namespace Pie.GameUse
{
    public static partial class PieUiProbe
    {
        internal static bool TryGetUnambiguousUguiRecipient(
            GameObject hitGo,
            bool forScroll,
            out GameObject recipient,
            out string ambiguousBlockerPath)
        {
            recipient = null;
            ambiguousBlockerPath = "";
            if (hitGo == null) return true;
            Ugui.EnsureInitialized();
            if (Ugui.ExecuteEventsType == null) return true;
            if (forScroll)
            {
                recipient = InvokeGetEventHandler(hitGo, "scrollHandler");
                return true;
            }
            var clickHandler = InvokeGetEventHandler(hitGo, "pointerClickHandler");
            var downHandler = InvokeGetEventHandler(hitGo, "pointerDownHandler");
            // InputSystemUIInputModule dispatches pointerDown to downHandler AND independently
            // dispatches pointerClick to clickHandler. When two distinct GameObjects own those
            // handlers (e.g. a Slider inside a row Button), a click at this point would trigger
            // BOTH controls — fail closed rather than silently activating an unintended ancestor/child.
            if (downHandler != null && clickHandler != null && !ReferenceEquals(downHandler, clickHandler))
            {
                ambiguousBlockerPath = "ambiguous:" + BuildTransformPath(downHandler.transform) + "+" + BuildTransformPath(clickHandler.transform);
                return false;
            }
            recipient = clickHandler ?? downHandler;
            return true;
        }

        private static bool MatchesUguiRef(GameObject hitGo, string expectedRef, bool forScroll = false)
        {
            if (string.IsNullOrEmpty(expectedRef) || hitGo == null) return true;
            if (!expectedRef.StartsWith("ugui:", StringComparison.Ordinal)) return false;
            if (!int.TryParse(expectedRef.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out int expectedId))
                return false;
            // Recipient-aware fail-closed check: decorative descendants (Text/Image) route via
            // GetEventHandler to their owning control (matching expectedId), whereas a nested
            // interactive child control (Button or down-only Slider inside a row Button) fails closed.
            if (!TryGetUnambiguousUguiRecipient(hitGo, forScroll, out var effective, out _))
                return false;
            if (effective != null)
                return effective.GetInstanceID() == expectedId;
            var cur = hitGo.transform;
            while (cur != null)
            {
                if (cur.gameObject.GetInstanceID() == expectedId) return true;
                cur = cur.parent;
            }
            return false;
        }

        private static string BuildIndexedVisualElementRef(int docId, string docName, UIElements.VisualElement docRoot, UIElements.VisualElement ve)
            => BuildDocumentRelativeRef(docId, docName, docRoot, ve);

        private static bool IsCursorLockedForUiActions()
            => Cursor.lockState == CursorLockMode.Locked;

        private static bool HasOwnedPickableDescendant(UIElements.VisualElement root)
        {
            if (root == null) return false;
            var stack = new Stack<UIElements.VisualElement>();
            int n = root.hierarchy.childCount;
            for (int i = 0; i < n; i++) stack.Push(root.hierarchy[i]);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == null || !cur.visible || !cur.enabledInHierarchy) continue;
                var st = cur.resolvedStyle;
                if (st.display == UIElements.DisplayStyle.None || st.opacity <= 0.01f) continue;
                if (cur is UIElements.Button || cur is UIElements.Toggle || cur is UIElements.Slider
                    || cur is UIElements.TextField || cur is UIElements.ScrollView)
                    continue;
                if (cur.pickingMode == UIElements.PickingMode.Position) return true;
                int c = cur.hierarchy.childCount;
                for (int i = 0; i < c; i++) stack.Push(cur.hierarchy[i]);
            }
            return false;
        }

        private static PieUiViewportEval ResolveUiToolkitClickViewport(
            UIElements.VisualElement ve,
            PieUiViewportEval fallbackViewport,
            Rect panelBound,
            int screenW,
            int screenH,
            List<PieUiRect> clipRects)
        {
            if (ve is UIElements.Slider && ve.pickingMode == UIElements.PickingMode.Ignore)
            {
                var dragContainer = UIElements.UQueryExtensions.Q(ve, null, UIElements.Slider.dragContainerUssClassName);
                if (dragContainer != null && dragContainer.visible && dragContainer.enabledInHierarchy)
                {
                    var dragRect = PanelRectToScreenRect(dragContainer.worldBound, panelBound, screenW, screenH);
                    if (!dragRect.IsEmpty)
                        return EvaluateViewport(dragRect, screenW, screenH, clipRects);
                }
            }
            return fallbackViewport;
        }

        private static bool GetSendPointerHoverToParent(object eventSystem)
        {
            if (eventSystem == null) return true;
            var module = Ugui.EventSystemCurrentInputModuleProp?.GetValue(eventSystem);
            if (module == null) return true;
            if (Ugui.SendPointerHoverToParentProp != null && Ugui.SendPointerHoverToParentProp.DeclaringType != null
                && Ugui.SendPointerHoverToParentProp.DeclaringType.IsInstanceOfType(module))
            {
                var val = Ugui.SendPointerHoverToParentProp.GetValue(module);
                if (val is bool b) return b;
            }
            if (Ugui.SendPointerHoverToParentField != null && Ugui.SendPointerHoverToParentField.DeclaringType != null
                && Ugui.SendPointerHoverToParentField.DeclaringType.IsInstanceOfType(module))
            {
                var val = Ugui.SendPointerHoverToParentField.GetValue(module);
                if (val is bool b) return b;
            }
            return true;
        }

        private static List<GameObject> EnterUguiHoverChain(
            GameObject hitGo,
            object pointerData,
            bool sendHoverToParent,
            out IList hoveredList)
        {
            var enteredChain = new List<GameObject>(8);
            hoveredList = Ugui.PointerHoveredField?.GetValue(pointerData) as IList;
            Ugui.PointerEnterProp?.SetValue(pointerData, hitGo);
            if (hitGo == null) return enteredChain;

            Transform t = hitGo.transform;
            while (t != null)
            {
                var go = t.gameObject;
                Transform fallbackNext = t.parent;
                bool executedEnter = InvokeExecute(go, pointerData, "pointerEnterHandler");
                InvokeExecute(go, pointerData, "pointerMoveHandler");
                hoveredList?.Add(go);
                enteredChain.Add(go);
                if (!sendHoverToParent && executedEnter) break;
                t = t != null ? t.parent : fallbackNext;
            }
            return enteredChain;
        }

        private static void ExitUguiHoverChain(List<GameObject> enteredChain, object pointerData, IList hoveredList)
        {
            if (enteredChain != null)
            {
                for (int i = 0; i < enteredChain.Count; i++)
                {
                    var go = enteredChain[i];
                    if (go == null) continue;
                    try
                    {
                        InvokeExecute(go, pointerData, "pointerMoveHandler");
                        InvokeExecute(go, pointerData, "pointerExitHandler");
                    }
                    catch
                    {
                        // Best-effort exit balance during cleanup.
                    }
                    try { hoveredList?.Remove(go); } catch { }
                }
                enteredChain.Clear();
            }
            try { Ugui.PointerEnterProp?.SetValue(pointerData, null); } catch { }
        }

        private static bool TryResolveVerifiedUiToolkitTarget(
            string expectedRef,
            float x,
            float y,
            bool forScroll,
            out UIElements.VisualElement effective,
            out UIElements.VisualElement pickedTarget,
            out Vector2 panelPoint,
            out string errorCode,
            out string blockerHit)
        {
            effective = null;
            pickedTarget = null;
            panelPoint = Vector2.zero;
            errorCode = "no_raycast_hit";
            blockerHit = "";

            if (IsCursorLockedForUiActions())
            {
                errorCode = "cursor_locked";
                return false;
            }
            Ugui.EnsureInitialized();
            object eventSystem = Ugui.EventSystemCurrentProp?.GetValue(null);
            int screenW = Screen.width, screenH = Screen.height;
            var sortedDocs = GetPrimaryScreenUiToolkitDocs();
            if (sortedDocs.Count == 0) return false;

            UIElements.IPanel authoritativePanel = null;
            if (eventSystem != null && TryRaycastAllEventSystem(eventSystem, x, y, out _, out IList esHits))
            {
                for (int i = 0; i < esHits.Count; i++)
                {
                    object h = esHits[i];
                    if (IsPanelRaycasterHit(h, out var hitPanel))
                    {
                        if (hitPanel != null)
                        {
                            authoritativePanel = hitPanel;
                            break;
                        }
                        continue;
                    }
                    var uguiGo = Ugui.RaycastGameObjectProp?.GetValue(h) as GameObject;
                    if (uguiGo != null)
                    {
                        errorCode = "target_changed_or_occluded";
                        blockerHit = "ugui:" + BuildTransformPath(uguiGo.transform);
                        return false;
                    }
                }
            }

            for (int d = 0; d < sortedDocs.Count; d++)
            {
                var docEntry = sortedDocs[d];
                if (authoritativePanel != null && !ReferenceEquals(docEntry.Panel, authoritativePanel))
                    continue;
                var pt = ScreenPointToPanelPoint(x, y, docEntry.PanelBound, screenW, screenH);
                var picked = docEntry.Panel.Pick(pt);
                if (picked == null) continue;
                int ownerIdx = -1;
                var walk = picked;
                while (walk != null && ownerIdx < 0)
                {
                    for (int k = 0; k < sortedDocs.Count; k++)
                    {
                        if (ReferenceEquals(sortedDocs[k].Panel, docEntry.Panel)
                            && ReferenceEquals(walk, sortedDocs[k].Doc.rootVisualElement))
                        {
                            ownerIdx = k;
                            break;
                        }
                    }
                    walk = walk.hierarchy.parent;
                }
                if (ownerIdx < 0) continue;
                var owner = sortedDocs[ownerIdx];
                if (authoritativePanel == null
                    && TryCheckGlobalToolkitBlockers(ownerIdx, sortedDocs, eventSystem, x, y, screenW, screenH, out string blocker))
                {
                    errorCode = "target_changed_or_occluded";
                    blockerHit = blocker;
                    return false;
                }
                int docId = owner.Doc.GetInstanceID();
                var docRoot = owner.Doc.rootVisualElement;
                var resolved = GetEffectiveUiToolkitRecipient(picked, docRoot, forScroll);
                if (resolved != null
                    && string.Equals(BuildIndexedVisualElementRef(docId, owner.Doc.gameObject.name, docRoot, resolved), expectedRef, StringComparison.Ordinal))
                {
                    effective = resolved;
                    pickedTarget = picked;
                    panelPoint = pt;
                    errorCode = "";
                    return true;
                }
                errorCode = "target_changed_or_occluded";
                blockerHit = "uitk:" + BuildVisualElementPath(resolved ?? picked);
                return false;
            }
            return false;
        }

        /// <summary>
        /// Action-time target verification: confirms that the live topmost UI hit at (x, y)
        /// still belongs to expectedRef (preventing stale-snapshot clicks onto modals/overlays).
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string VerifyTargetAtPoint(string expectedRef, float x, float y, bool forScroll = false)
        {
            if (!PieRuntimeOptions.GameUseAllowed) return "{\"ok\":false,\"error\":\"GameUse disabled\"}";
            if (string.IsNullOrWhiteSpace(expectedRef)) return "{\"ok\":false,\"error\":\"expectedRef is required\"}";
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
                return "{\"ok\":false,\"error\":\"non-finite position\"}";
            if (IsCursorLockedForUiActions())
                return "{\"ok\":false,\"error\":\"cursor_locked\"}";

            Ugui.EnsureInitialized();
            object eventSystem = Ugui.EventSystemCurrentProp?.GetValue(null);
            if (expectedRef.StartsWith("ugui:", StringComparison.Ordinal))
            {
                if (eventSystem == null) return "{\"ok\":false,\"error\":\"raycast_unavailable\"}";
                if (!TryRaycastAllEventSystem(eventSystem, x, y, out _, out IList hits) || hits.Count == 0)
                    return "{\"ok\":false,\"error\":\"no_raycast_hit\"}";
                object top = hits[0];
                if (IsPanelRaycasterHit(top, out _))
                    return "{\"ok\":false,\"error\":\"target_changed_or_occluded\",\"hit\":\"uitk:panel\"}";
                var hitGo = Ugui.RaycastGameObjectProp?.GetValue(top) as GameObject;
                if (hitGo == null) return "{\"ok\":false,\"error\":\"no_raycast_hit\"}";
                if (!MatchesUguiRef(hitGo, expectedRef, forScroll))
                    return "{\"ok\":false,\"error\":\"target_changed_or_occluded\",\"hit\":\"" + Escape(BuildTransformPath(hitGo.transform)) + "\"}";
                return "{\"ok\":true}";
            }
            if (expectedRef.StartsWith("uitk:", StringComparison.Ordinal))
            {
                if (TryResolveVerifiedUiToolkitTarget(expectedRef, x, y, forScroll, out _, out _, out _, out string err, out string blocker))
                    return "{\"ok\":true}";
                if (!string.IsNullOrEmpty(blocker))
                    return "{\"ok\":false,\"error\":\"" + Escape(err) + "\",\"hit\":\"" + Escape(blocker) + "\"}";
                return "{\"ok\":false,\"error\":\"" + Escape(err) + "\"}";
            }
            return "{\"ok\":false,\"error\":\"unsupported_ref_prefix\"}";
        }

        /// <summary>
        /// Synchronous main-thread verified UI click dispatch for both uGUI (regardless of
        /// StandaloneInputModule vs InputSystemUIInputModule) and UI Toolkit. Eliminates the
        /// onBeforeUpdate -> MonoBehaviour.Update -> EventSystem.Update TOCTOU window and
        /// locked-cursor coordinate substitution by verifying live recipients right before
        /// hover, press, and click execution.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string DispatchUiClick(float x, float y, int button = 0, string expectedRef = "")
        {
            if (!PieRuntimeOptions.GameUseAllowed) return "{\"ok\":false,\"error\":\"GameUse disabled\"}";
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
                return "{\"ok\":false,\"error\":\"non-finite position\"}";
            if (IsCursorLockedForUiActions())
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"cursor_locked\"}";
            if (button < 0 || button > 2)
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"invalid_button\"}";

            if (!string.IsNullOrEmpty(expectedRef) && expectedRef.StartsWith("uitk:", StringComparison.Ordinal))
            {
                return DispatchUiToolkitClick(x, y, button, expectedRef);
            }

            if (!TryGetUguiDispatchEventSystem(out object eventSystem))
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"event_system_unavailable\"}";
            if (!TryRaycastTopmostUgui(eventSystem, x, y, out object pointerData, out object firstHit, out GameObject hitGo))
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"no_raycast_hit\"}";

            string hitPath = BuildTransformPath(hitGo.transform);
            if (!string.IsNullOrEmpty(expectedRef) && !MatchesUguiRef(hitGo, expectedRef))
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"target_changed_or_occluded\",\"hit\":\"" + Escape(hitPath) + "\"}";

            List<GameObject> enteredChain = null;
            IList hoveredList = null;
            try
            {
                Ugui.PointerCurrentRaycastProp?.SetValue(pointerData, firstHit);
                Ugui.PointerPressRaycastProp?.SetValue(pointerData, firstHit);
                Ugui.PointerPressPositionProp?.SetValue(pointerData, new Vector2(x, y));
                Ugui.PointerClickCountProp?.SetValue(pointerData, 1);
                Ugui.PointerEligibleForClickProp?.SetValue(pointerData, true);
                if (Ugui.PointerButtonProp != null && Ugui.PointerInputButtonType != null)
                    Ugui.PointerButtonProp.SetValue(pointerData, Enum.ToObject(Ugui.PointerInputButtonType, button));

                // Walk the module-appropriate hover chain (default sendPointerHoverToParent=true) so
                // ancestor IPointerEnterHandler gates (modals, cursor locks) fire before press/click.
                bool sendHoverToParent = GetSendPointerHoverToParent(eventSystem);
                enteredChain = EnterUguiHoverChain(hitGo, pointerData, sendHoverToParent, out hoveredList);
                if (IsCursorLockedForUiActions())
                    return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"cursor_locked\"}";
                // Re-raycast after synthetic hover: if OnPointerEnter opened a modal/overlay covering (x, y),
                // exit cleanly in finally and fail closed WITHOUT invoking pointerDown or pointerClick.
                if (!TryRaycastTopmostUgui(eventSystem, x, y, out _, out object postHoverHit, out GameObject postHoverGo)
                    || (!string.IsNullOrEmpty(expectedRef) && !MatchesUguiRef(postHoverGo, expectedRef)))
                {
                    string blocker = postHoverGo != null ? BuildTransformPath(postHoverGo.transform) : "no_raycast_hit";
                    return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"target_changed_or_occluded\",\"hit\":\"" + Escape(blocker) + "\"}";
                }
                Ugui.PointerCurrentRaycastProp?.SetValue(pointerData, postHoverHit);
                Ugui.PointerPressRaycastProp?.SetValue(pointerData, postHoverHit);
                var downRecipient = InvokeExecuteHierarchy(postHoverGo, pointerData, "pointerDownHandler");
                var pressClickRecipient = InvokeGetEventHandler(postHoverGo, "pointerClickHandler");
                var newPressed = downRecipient != null ? downRecipient : pressClickRecipient;
                Ugui.PointerPressProp?.SetValue(pointerData, newPressed);
                Ugui.RawPointerPressProp?.SetValue(pointerData, postHoverGo);
                Ugui.PointerClickProp?.SetValue(pointerData, pressClickRecipient);
                if (newPressed != null)
                    InvokeExecute(newPressed, pointerData, "pointerUpHandler");
                bool lockedBeforeClick = IsCursorLockedForUiActions();
                // Re-raycast live target at release time so an overlay opened by OnPointerDown/Up suppresses click.
                GameObject releaseHitGo = null;
                bool releaseHitOk = !lockedBeforeClick && TryRaycastTopmostUgui(eventSystem, x, y, out _, out _, out releaseHitGo);
                var releaseClickRecipient = releaseHitOk ? InvokeGetEventHandler(releaseHitGo, "pointerClickHandler") : null;
                // Re-read pointerData.pointerClick after pointerUpHandler so OnPointerUp can cancel click
                // by clearing eventData.pointerClick = null (matching StandaloneInputModule.ReleaseMouse).
                var currentClickRecipient = Ugui.PointerClickProp != null
                    ? Ugui.PointerClickProp.GetValue(pointerData) as GameObject
                    : pressClickRecipient;
                bool eligible = Ugui.PointerEligibleForClickProp != null
                    && Ugui.PointerEligibleForClickProp.GetValue(pointerData) is bool b && b;
                bool recipientMatchesExpected = string.IsNullOrEmpty(expectedRef)
                    || (releaseHitOk && MatchesUguiRef(releaseHitGo, expectedRef) && currentClickRecipient != null && MatchesUguiRef(currentClickRecipient, expectedRef));
                bool clickExecuted = false;
                if (releaseHitOk && currentClickRecipient != null && ReferenceEquals(currentClickRecipient, releaseClickRecipient) && eligible && recipientMatchesExpected)
                {
                    clickExecuted = InvokeExecute(currentClickRecipient, pointerData, "pointerClickHandler");
                }
                Ugui.PointerEligibleForClickProp?.SetValue(pointerData, false);
                Ugui.PointerPressProp?.SetValue(pointerData, null);
                Ugui.RawPointerPressProp?.SetValue(pointerData, null);
                Ugui.PointerClickProp?.SetValue(pointerData, null);
                if (newPressed == null && pressClickRecipient == null)
                    return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"no_click_handler\",\"hit\":\"" + Escape(hitPath) + "\"}";
                if (lockedBeforeClick && pressClickRecipient != null)
                    return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"cursor_locked\",\"hit\":\"" + Escape(hitPath) + "\"}";
                // Down-only controls (e.g. standalone uGUI Slider) have no IPointerClickHandler and already
                // activated during pointerDownHandler; only report clicked:false when a click handler was suppressed.
                if (pressClickRecipient == null && downRecipient != null)
                    return "{\"ok\":true,\"mode\":\"ugui_direct\",\"activated\":true,\"hit\":\"" + Escape(hitPath) + "\"}";
                return "{\"ok\":true,\"mode\":\"ugui_direct\",\"clicked\":" + (clickExecuted ? "true" : "false") + ",\"hit\":\"" + Escape(hitPath) + "\"}";
            }
            catch (Exception ex)
            {
                var root = ex.InnerException ?? ex;
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"" + Escape(root.Message) + "\"}";
            }
            finally
            {
                ExitUguiHoverChain(enteredChain, pointerData, hoveredList);
            }
        }

        private static string DispatchUiToolkitClick(float x, float y, int button, string expectedRef)
        {
            // UIElements ClickDetector, Clickable (Button/Toggle), and ClampedDragger (Slider)
            // only activate on primary button 0; fail closed rather than claiming clicked:true for button 1/2.
            if (button != 0)
                return "{\"ok\":false,\"mode\":\"uitk_direct\",\"error\":\"unsupported_click_button\"}";

            if (!TryResolveVerifiedUiToolkitTarget(expectedRef, x, y, false, out var effective, out var pickedTarget, out var panelPt, out string err, out string blocker))
                return "{\"ok\":false,\"mode\":\"uitk_direct\",\"error\":\"" + Escape(err) + "\"" + (string.IsNullOrEmpty(blocker) ? "" : (",\"hit\":\"" + Escape(blocker) + "\"")) + "}";

            string hitPath = "uitk:" + BuildVisualElementPath(effective);
            var enteredUitk = new List<UIElements.VisualElement>(8);
            UIElements.VisualElement downTarget = null;
            bool buttonPressed = false;
            bool buttonReleased = false;
            try
            {
                // Walk root -> pickedTarget for PointerEnterEvent (matching PointerEventsHelper.SendEnterLeave)
                // so ancestor hover gates (modals, cursor locks) fire before pointer down.
                var hoverChain = new List<UIElements.VisualElement>(8);
                for (var cur = pickedTarget; cur != null; cur = cur.hierarchy.parent)
                    hoverChain.Add(cur);
                for (int i = hoverChain.Count - 1; i >= 0; i--)
                {
                    var el = hoverChain[i];
                    if (el == null || el.panel == null) continue;
                    using (var enterEvt = UIElements.PointerEnterEvent.GetPooled(new Event { type = EventType.MouseMove, mousePosition = panelPt }))
                    {
                        enterEvt.target = el;
                        el.SendEvent(enterEvt);
                    }
                    enteredUitk.Add(el);
                }

                if (!TryResolveVerifiedUiToolkitTarget(expectedRef, x, y, false, out var postHover, out var postHoverPicked, out panelPt, out err, out blocker)
                    || !ReferenceEquals(postHover, effective))
                {
                    string failErr = !string.IsNullOrEmpty(err) ? err : "target_changed_or_occluded";
                    return "{\"ok\":false,\"mode\":\"uitk_direct\",\"error\":\"" + Escape(failErr) + "\",\"hit\":\"" + Escape(string.IsNullOrEmpty(blocker) ? hitPath : blocker) + "\"}";
                }

                downTarget = postHoverPicked ?? effective;
                using (var downEvt = UIElements.PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, button = button, clickCount = 1, mousePosition = panelPt }))
                {
                    buttonPressed = true;
                    downEvt.target = downTarget;
                    downTarget.SendEvent(downEvt);
                }

                bool stillSameAfterDown = TryResolveVerifiedUiToolkitTarget(expectedRef, x, y, false, out var postDown, out var postDownPicked, out panelPt, out string postDownErr, out _)
                    && ReferenceEquals(postDown, effective);
                var capturingEl = downTarget.panel != null
                    ? UIElements.PointerCaptureHelper.GetCapturingElement(downTarget.panel, UIElements.PointerId.mousePointerId) as UIElements.VisualElement
                    : null;
                if (!stillSameAfterDown)
                {
                    var cancelTarget = (capturingEl != null && capturingEl.panel != null && IsSameOrDescendant(capturingEl, effective))
                        ? capturingEl
                        : downTarget;
                    // Use EventType.MouseUp so PointerEventBase.GetPooled retains full mouse metadata/position
                    // and invokes PointerDeviceState.ReleaseButton without emitting a ClickEvent.
                    using (var cancelEvt = UIElements.PointerCancelEvent.GetPooled(new Event { type = EventType.MouseUp, button = button, clickCount = 1, mousePosition = panelPt }))
                    {
                        buttonReleased = true;
                        if (cancelTarget != null && cancelTarget.panel != null)
                        {
                            cancelEvt.target = cancelTarget;
                            cancelTarget.SendEvent(cancelEvt);
                        }
                    }
                    if (string.Equals(postDownErr, "cursor_locked", StringComparison.Ordinal))
                        return "{\"ok\":false,\"mode\":\"uitk_direct\",\"error\":\"cursor_locked\",\"hit\":\"" + Escape(hitPath) + "\"}";
                    return "{\"ok\":true,\"mode\":\"uitk_direct\",\"clicked\":false,\"hit\":\"" + Escape(hitPath) + "\"}";
                }

                var upTarget = (capturingEl != null && capturingEl.panel != null && IsSameOrDescendant(capturingEl, effective))
                    ? capturingEl
                    : (postDownPicked ?? downTarget);
                // PointerUpEvent.PostDispatch natively runs the panel's ClickDetector and dispatches
                // ClickEvent once for button 0; do NOT manually send a second ClickEvent afterward.
                using (var upEvt = UIElements.PointerUpEvent.GetPooled(new Event { type = EventType.MouseUp, button = button, clickCount = 1, mousePosition = panelPt }))
                {
                    buttonReleased = true;
                    upEvt.target = upTarget;
                    upTarget.SendEvent(upEvt);
                }
                return "{\"ok\":true,\"mode\":\"uitk_direct\",\"clicked\":true,\"hit\":\"" + Escape(hitPath) + "\"}";
            }
            catch (Exception ex)
            {
                var root = ex.InnerException ?? ex;
                return "{\"ok\":false,\"mode\":\"uitk_direct\",\"error\":\"" + Escape(root.Message) + "\"}";
            }
            finally
            {
                if (buttonPressed && !buttonReleased)
                {
                    try
                    {
                        using (var cancelEvt = UIElements.PointerCancelEvent.GetPooled(new Event { type = EventType.MouseUp, button = button, clickCount = 1, mousePosition = panelPt }))
                        {
                            buttonReleased = true;
                            var cap = downTarget?.panel != null
                                ? UIElements.PointerCaptureHelper.GetCapturingElement(downTarget.panel, UIElements.PointerId.mousePointerId) as UIElements.VisualElement
                                : null;
                            var cancelTarget = (cap != null && cap.panel != null && IsSameOrDescendant(cap, effective)) ? cap : downTarget;
                            if (cancelTarget != null && cancelTarget.panel != null)
                            {
                                cancelEvt.target = cancelTarget;
                                cancelTarget.SendEvent(cancelEvt);
                            }
                        }
                    }
                    catch
                    {
                        // Best-effort pointer state balance.
                    }
                }
                for (int i = enteredUitk.Count - 1; i >= 0; i--)
                {
                    var el = enteredUitk[i];
                    if (el == null || el.panel == null) continue;
                    try
                    {
                        using (var leaveEvt = UIElements.PointerLeaveEvent.GetPooled(new Event { type = EventType.MouseLeaveWindow, mousePosition = panelPt }))
                        {
                            leaveEvt.target = el;
                            el.SendEvent(leaveEvt);
                        }
                    }
                    catch
                    {
                        // Best-effort leave balance.
                    }
                }
            }
        }

        /// <summary>
        /// Synchronous main-thread verified UI scroll dispatch for both uGUI and UI Toolkit.
        /// Eliminates the onBeforeUpdate -> EventSystem.Update TOCTOU window and locked-cursor redirection.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public static string DispatchUiScroll(float x, float y, float dx, float dy, string expectedRef = "")
        {
            if (!PieRuntimeOptions.GameUseAllowed)
                return "{\"ok\":false,\"error\":\"GameUse disabled\"}";
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)
                || float.IsNaN(dx) || float.IsInfinity(dx) || float.IsNaN(dy) || float.IsInfinity(dy))
                return "{\"ok\":false,\"error\":\"non-finite scroll\"}";
            if (IsCursorLockedForUiActions())
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"cursor_locked\"}";

            if (!string.IsNullOrEmpty(expectedRef) && expectedRef.StartsWith("uitk:", StringComparison.Ordinal))
            {
                if (!TryResolveVerifiedUiToolkitTarget(expectedRef, x, y, true, out var effective, out var pickedScrollTarget, out var panelPt, out string err, out string blocker))
                    return "{\"ok\":false,\"mode\":\"uitk_direct\",\"error\":\"" + Escape(err) + "\"" + (string.IsNullOrEmpty(blocker) ? "" : (",\"hit\":\"" + Escape(blocker) + "\"")) + "}";
                try
                {
                    var wheelTarget = pickedScrollTarget ?? effective;
                    using (var wheelEvt = UIElements.WheelEvent.GetPooled(new Event { type = EventType.ScrollWheel, delta = new Vector2(dx, -dy), mousePosition = panelPt }))
                    {
                        wheelEvt.target = wheelTarget;
                        wheelTarget.SendEvent(wheelEvt);
                    }
                    return "{\"ok\":true,\"mode\":\"uitk_direct\",\"hit\":\"uitk:" + Escape(BuildVisualElementPath(effective)) + "\"}";
                }
                catch (Exception ex)
                {
                    var root = ex.InnerException ?? ex;
                    return "{\"ok\":false,\"mode\":\"uitk_direct\",\"error\":\"" + Escape(root.Message) + "\"}";
                }
            }

            if (!TryGetUguiDispatchEventSystem(out object eventSystem))
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"event_system_unavailable\"}";

            if (!TryRaycastTopmostUgui(eventSystem, x, y, out object pointerData, out object firstHit, out GameObject hitGo))
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"no_raycast_hit\"}";

            string hitPath = BuildTransformPath(hitGo.transform);
            if (!string.IsNullOrEmpty(expectedRef) && !MatchesUguiRef(hitGo, expectedRef, forScroll: true))
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"target_changed_or_occluded\",\"hit\":\"" + Escape(hitPath) + "\"}";

            try
            {
                Ugui.PointerCurrentRaycastProp?.SetValue(pointerData, firstHit);
                Ugui.PointerScrollDeltaProp?.SetValue(pointerData, new Vector2(dx, dy));
                var scrolled = InvokeExecuteHierarchy(hitGo, pointerData, "scrollHandler");
                if (scrolled == null)
                    return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"no_scroll_handler\",\"hit\":\"" + Escape(hitPath) + "\"}";
                return "{\"ok\":true,\"mode\":\"ugui_direct\",\"hit\":\"" + Escape(hitPath) + "\"}";
            }
            catch (Exception ex)
            {
                var root = ex.InnerException ?? ex;
                return "{\"ok\":false,\"mode\":\"ugui_direct\",\"error\":\"" + Escape(root.Message) + "\"}";
            }
        }

        private static bool TryGetUguiDispatchEventSystem(out object eventSystem)
        {
            Ugui.EnsureInitialized();
            eventSystem = Ugui.EventSystemCurrentProp?.GetValue(null);
            return eventSystem != null && Ugui.ExecuteEventsType != null;
        }

        private static bool TryRaycastAllEventSystem(object eventSystem, float x, float y, out object pointerData, out IList results)
        {
            pointerData = null;
            results = null;
            if (Ugui.PointerEventDataCtor == null || Ugui.RaycastListType == null || Ugui.EventSystemRaycastAllMethod == null)
                return false;
            pointerData = Ugui.PointerEventDataCtor.Invoke(new[] { eventSystem });
            Ugui.PointerPositionProp?.SetValue(pointerData, new Vector2(x, y));
            results = (IList)Activator.CreateInstance(Ugui.RaycastListType);
            Ugui.EventSystemRaycastAllMethod.Invoke(eventSystem, new object[] { pointerData, results });
            return results.Count > 0;
        }

        private static bool TryRaycastTopmostUgui(
            object eventSystem,
            float x,
            float y,
            out object pointerData,
            out object firstHit,
            out GameObject hitGo)
        {
            firstHit = null;
            hitGo = null;
            if (!TryRaycastAllEventSystem(eventSystem, x, y, out pointerData, out IList results))
                return false;
            firstHit = results[0];
            if (IsPanelRaycasterHit(firstHit, out _)) return false;
            hitGo = Ugui.RaycastGameObjectProp?.GetValue(firstHit) as GameObject;
            return hitGo != null;
        }

        private static GameObject InvokeExecuteHierarchy(GameObject target, object pointerData, string handlerPropertyName)
        {
            var handlerProp = Ugui.ExecuteEventsType.GetProperty(handlerPropertyName, BindingFlags.Public | BindingFlags.Static);
            if (handlerProp == null) return null;
            object handlerDelegate = handlerProp.GetValue(null);
            if (handlerDelegate == null) return null;
            var handlerInterfaceType = handlerDelegate.GetType().GetGenericArguments()[0];
            var methods = Ugui.ExecuteEventsType.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (m.Name != "ExecuteHierarchy" || !m.IsGenericMethodDefinition) continue;
                if (m.GetParameters().Length != 3) continue;
                return m.MakeGenericMethod(handlerInterfaceType).Invoke(null, new[] { target, pointerData, handlerDelegate }) as GameObject;
            }
            return null;
        }

        private static bool InvokeExecute(GameObject target, object pointerData, string handlerPropertyName)
        {
            if (target == null) return false;
            var handlerProp = Ugui.ExecuteEventsType.GetProperty(handlerPropertyName, BindingFlags.Public | BindingFlags.Static);
            if (handlerProp == null) return false;
            object handlerDelegate = handlerProp.GetValue(null);
            if (handlerDelegate == null) return false;
            var handlerInterfaceType = handlerDelegate.GetType().GetGenericArguments()[0];
            var methods = Ugui.ExecuteEventsType.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (m.Name != "Execute" || !m.IsGenericMethodDefinition) continue;
                if (m.GetParameters().Length != 3) continue;
                var res = m.MakeGenericMethod(handlerInterfaceType).Invoke(null, new[] { target, pointerData, handlerDelegate });
                return res is bool executed && executed;
            }
            return false;
        }

        private static GameObject InvokeGetEventHandler(GameObject target, string handlerPropertyName)
        {
            if (target == null) return null;
            var handlerProp = Ugui.ExecuteEventsType.GetProperty(handlerPropertyName, BindingFlags.Public | BindingFlags.Static);
            if (handlerProp == null) return null;
            object handlerDelegate = handlerProp.GetValue(null);
            if (handlerDelegate == null) return null;
            var handlerInterfaceType = handlerDelegate.GetType().GetGenericArguments()[0];
            var methods = Ugui.ExecuteEventsType.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (m.Name != "GetEventHandler" || !m.IsGenericMethodDefinition) continue;
                if (m.GetParameters().Length != 1) continue;
                return m.MakeGenericMethod(handlerInterfaceType).Invoke(null, new object[] { target }) as GameObject;
            }
            return null;
        }
    }
}
