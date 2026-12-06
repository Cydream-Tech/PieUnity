using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Pie.GameUse
{
    /// <summary>Screen-space rectangle in Unity bottom-left screen coordinates (pixels).</summary>
    public readonly struct PieUiRect
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Width;
        public readonly float Height;

        public PieUiRect(float x, float y, float width, float height)
        {
            X = x;
            Y = y;
            Width = Math.Max(0f, width);
            Height = Math.Max(0f, height);
        }

        public float Right => X + Width;
        public float Top => Y + Height;
        public float CenterX => X + Width * 0.5f;
        public float CenterY => Y + Height * 0.5f;
        public bool IsEmpty => Width <= 0.5f || Height <= 0.5f;

        public PieUiRect Intersect(PieUiRect other)
        {
            float left = Math.Max(X, other.X);
            float bottom = Math.Max(Y, other.Y);
            float right = Math.Min(Right, other.Right);
            float top = Math.Min(Top, other.Top);
            if (right <= left || top <= bottom) return new PieUiRect(left, bottom, 0f, 0f);
            return new PieUiRect(left, bottom, right - left, top - bottom);
        }
    }

    public readonly struct PieUiViewportEval
    {
        public readonly bool InViewport;
        public readonly PieUiRect VisibleRect;
        public readonly float ClickX;
        public readonly float ClickY;

        public PieUiViewportEval(bool inViewport, PieUiRect visibleRect, float clickX, float clickY)
        {
            InViewport = inViewport;
            VisibleRect = visibleRect;
            ClickX = clickX;
            ClickY = clickY;
        }
    }

    public readonly struct PieUiOcclusionEval
    {
        public readonly bool Occluded;
        public readonly string OccludedBy;
        public readonly bool Clickable;

        public PieUiOcclusionEval(bool occluded, string occludedBy, bool clickable)
        {
            Occluded = occluded;
            OccludedBy = occludedBy ?? "";
            Clickable = clickable;
        }
    }

    public sealed class PieUiProbeOptions
    {
        public const int DefaultMaxElements = 64;
        public const int MinMaxElements = 1;
        public const int MaxMaxElements = 256;
        public const int DefaultMaxTextLength = 120;
        public const int MinMaxTextLength = 16;
        public const int MaxMaxTextLength = 512;

        public int MaxElements = DefaultMaxElements;
        public int MaxTextLength = DefaultMaxTextLength;
        public bool IncludeNonInteractive;
        public bool IncludeOffViewport = true;
        public bool IncludeUgui = true;
        public bool IncludeUiToolkit = true;

        public void Normalize()
        {
            MaxElements = MaxElements <= 0
                ? DefaultMaxElements
                : Math.Min(MaxMaxElements, Math.Max(MinMaxElements, MaxElements));
            MaxTextLength = MaxTextLength <= 0
                ? DefaultMaxTextLength
                : Math.Min(MaxMaxTextLength, Math.Max(MinMaxTextLength, MaxTextLength));
        }
    }

    public sealed class PieUiElementSnapshot
    {
        public string Ref = "";
        public string Backend = "";
        public string Role = "element";
        public string Name = "";
        public string Path = "";
        public string Text = "";
        public string Value = "";
        public bool Interactable;
        public bool InViewport;
        public bool Occluded;
        public string OccludedBy = "";
        public bool Clickable;
        public string ScrollContainerRef = "";
        public PieUiRect ScreenRect;
        public float ClickX;
        public float ClickY;
        public float NormalizedX;
        public float NormalizedY;
    }

    /// <summary>
    /// Game-neutral, read-only, default-dormant UI semantic tree &amp; real occlusion probe.
    /// Supports both uGUI (via cached reflection, zero hard UPM dependency) and
    /// UI Toolkit (via built-in UnityEngine.UIElements).
    /// </summary>
    public static partial class PieUiProbe
    {
        private static int _snapshotSequence;

        /// <summary>
        /// Evaluates whether an element rect intersects the screen and optional clip rects
        /// (ScrollRect viewport / RectMask2D / UI Toolkit ScrollView viewport), computing
        /// its visible click point. Pure geometry — testable offline.
        /// </summary>
        public static PieUiViewportEval EvaluateViewport(
            PieUiRect elementRect,
            float screenWidth,
            float screenHeight,
            IReadOnlyList<PieUiRect> clipRects = null)
        {
            if (screenWidth <= 0f || screenHeight <= 0f || elementRect.IsEmpty)
                return new PieUiViewportEval(false, new PieUiRect(0f, 0f, 0f, 0f), elementRect.CenterX, elementRect.CenterY);

            var visible = elementRect.Intersect(new PieUiRect(0f, 0f, screenWidth, screenHeight));
            if (clipRects != null)
            {
                for (int i = 0; i < clipRects.Count && !visible.IsEmpty; i++)
                    visible = visible.Intersect(clipRects[i]);
            }

            if (visible.IsEmpty)
                return new PieUiViewportEval(false, visible, elementRect.CenterX, elementRect.CenterY);

            // Require at least 2px x 2px visible area so edge-grazing clipped items
            // are not mistakenly reported as comfortably in-viewport.
            bool inViewport = visible.Width >= 2f && visible.Height >= 2f;
            return new PieUiViewportEval(inViewport, visible, visible.CenterX, visible.CenterY);
        }

        /// <summary>
        /// Computes fail-closed clickability and occlusion status from real raycast/pick hits.
        /// If a foreign topmost element blocks the point (e.g. a modal overlay), Clickable is false.
        /// </summary>
        public static PieUiOcclusionEval EvaluateOcclusion(
            bool interactable,
            bool inViewport,
            bool raycastAvailable,
            bool hitMatchesTargetOrDescendant,
            string topmostHitPath)
        {
            if (!inViewport)
                return new PieUiOcclusionEval(false, "", false);
            // Fail closed: missing hit-test capability is never permission to click.
            if (!raycastAvailable)
                return new PieUiOcclusionEval(false, "raycast_unavailable", false);
            if (hitMatchesTargetOrDescendant)
                return new PieUiOcclusionEval(false, "", interactable);
            bool hasBlocker = !string.IsNullOrEmpty(topmostHitPath);
            return new PieUiOcclusionEval(hasBlocker, topmostHitPath ?? "", false);
        }

        public static string TruncateText(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var cleaned = value.Replace("\r", " ").Replace("\n", " ").Trim();
            if (cleaned.Length <= maxLength) return cleaned;
            return cleaned.Substring(0, Math.Max(0, maxLength - 1)) + "…";
        }

        [Serializable]
        private sealed class OptionsPayload
        {
            public int maxElements;
            public int maxTextLength;
            public bool includeNonInteractive;
            public bool includeOffViewport = true;
            public bool includeUgui = true;
            public bool includeUiToolkit = true;
        }

        internal static PieUiProbeOptions ParseOptions(string optionsJson)
        {
            var opts = new PieUiProbeOptions();
            if (!string.IsNullOrWhiteSpace(optionsJson))
            {
                try
                {
                    var payload = JsonUtility.FromJson<OptionsPayload>(optionsJson);
                    if (payload != null)
                    {
                        opts.MaxElements = payload.maxElements;
                        opts.MaxTextLength = payload.maxTextLength;
                        opts.IncludeNonInteractive = payload.includeNonInteractive;
                        opts.IncludeOffViewport = payload.includeOffViewport;
                        opts.IncludeUgui = payload.includeUgui;
                        opts.IncludeUiToolkit = payload.includeUiToolkit;
                    }
                }
                catch
                {
                    // Fail closed to safe bounded defaults on malformed JSON.
                }
            }
            opts.Normalize();
            return opts;
        }

        [UnityEngine.Scripting.Preserve]
        public static string SnapshotJson(string optionsJson = "{}")
        {
            if (!PieRuntimeOptions.GameUseAllowed)
                return "{\"ok\":false,\"error\":\"GameUse disabled\"}";

            var opts = ParseOptions(optionsJson);
            int seq = ++_snapshotSequence;
            int screenW = Screen.width;
            int screenH = Screen.height;
            string sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "";
            string epoch = sceneName + ":" + seq.ToString(CultureInfo.InvariantCulture) + ":" + screenW + "x" + screenH;

            var elements = new List<PieUiElementSnapshot>();
            bool truncated = false;
            var backends = new List<string>(2);

            if (opts.IncludeUgui)
            {
                if (CollectUguiElements(opts, screenW, screenH, elements, ref truncated))
                    backends.Add("ugui");
            }
            if (opts.IncludeUiToolkit && !truncated)
            {
                if (CollectUiToolkitElements(opts, screenW, screenH, elements, ref truncated))
                    backends.Add("uitoolkit");
            }

            return BuildSnapshotJson(epoch, screenW, screenH, backends, elements, truncated);
        }

        public static string BuildSnapshotJson(
            string epoch,
            int screenWidth,
            int screenHeight,
            IReadOnlyList<string> backends,
            IReadOnlyList<PieUiElementSnapshot> elements,
            bool truncated)
        {
            var sb = new StringBuilder(Math.Max(256, (elements?.Count ?? 0) * 180));
            sb.Append("{\"ok\":true,\"schema\":\"pie.ui.v1\",\"epoch\":\"").Append(Escape(epoch ?? "")).Append('"');
            sb.Append(",\"screen\":{\"width\":").Append(screenWidth).Append(",\"height\":").Append(screenHeight).Append('}');
            sb.Append(",\"backends\":[");
            if (backends != null)
            {
                for (int i = 0; i < backends.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append('"').Append(Escape(backends[i] ?? "")).Append('"');
                }
            }
            sb.Append("],\"truncated\":").Append(truncated ? "true" : "false");
            sb.Append(",\"count\":").Append(elements?.Count ?? 0);
            sb.Append(",\"elements\":[");
            if (elements != null)
            {
                for (int i = 0; i < elements.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendElementJson(sb, elements[i]);
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static void AppendElementJson(StringBuilder sb, PieUiElementSnapshot e)
        {
            sb.Append("{\"ref\":\"").Append(Escape(e.Ref))
                .Append("\",\"backend\":\"").Append(Escape(e.Backend))
                .Append("\",\"role\":\"").Append(Escape(e.Role))
                .Append("\",\"name\":\"").Append(Escape(e.Name))
                .Append("\",\"path\":\"").Append(Escape(e.Path))
                .Append("\",\"text\":\"").Append(Escape(e.Text)).Append('"');
            if (!string.IsNullOrEmpty(e.Value))
                sb.Append(",\"value\":\"").Append(Escape(e.Value)).Append('"');
            sb.Append(",\"interactable\":").Append(e.Interactable ? "true" : "false")
                .Append(",\"inViewport\":").Append(e.InViewport ? "true" : "false")
                .Append(",\"occluded\":").Append(e.Occluded ? "true" : "false");
            if (!string.IsNullOrEmpty(e.OccludedBy))
                sb.Append(",\"occludedBy\":\"").Append(Escape(e.OccludedBy)).Append('"');
            sb.Append(",\"clickable\":").Append(e.Clickable ? "true" : "false");
            if (!string.IsNullOrEmpty(e.ScrollContainerRef))
                sb.Append(",\"scrollContainerRef\":\"").Append(Escape(e.ScrollContainerRef)).Append('"');
            sb.Append(",\"screenRect\":{\"x\":").Append(F(e.ScreenRect.X))
                .Append(",\"y\":").Append(F(e.ScreenRect.Y))
                .Append(",\"w\":").Append(F(e.ScreenRect.Width))
                .Append(",\"h\":").Append(F(e.ScreenRect.Height)).Append('}');
            sb.Append(",\"clickPoint\":{\"x\":").Append(F(e.ClickX))
                .Append(",\"y\":").Append(F(e.ClickY))
                .Append(",\"nx\":").Append(F(e.NormalizedX))
                .Append(",\"ny\":").Append(F(e.NormalizedY)).Append("}}");
        }

        private static string F(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return "0";
            return Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);
        }

        internal static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
