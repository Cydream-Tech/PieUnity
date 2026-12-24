using System;
using System.Collections.Generic;

namespace Pie.GameUse
{
    /// <summary>
    /// Same-frame joint (ratio, lumaStdDev) observation retained on the Pareto skyline
    /// so high-ratio high-contrast frames can never mask a true uniform blackout/whiteout.
    /// </summary>
    [Serializable]
    public struct PieVisualRatioStdDevPair
    {
        public float ratio;
        public float lumaStdDev;

        public PieVisualRatioStdDevPair(float ratio, float lumaStdDev)
        {
            this.ratio = ratio;
            this.lumaStdDev = lumaStdDev;
        }
    }
    /// <summary>
    /// Compact temporal motion/diff summary between two consecutive downsampled RGBA frames.
    /// Gives a VLM/decider quantitative velocity/trajectory/region-of-change cues alongside
    /// a dual-frame visual pair.
    /// </summary>
    public readonly struct PieVisualFrameDiff
    {
        public readonly bool Valid;
        public readonly long DtMs;
        public readonly float ChangedRatio;
        public readonly float MeanAbsDiff;
        public readonly float CentroidX;
        public readonly float CentroidY;
        public readonly float LeftMotion;
        public readonly float CenterMotion;
        public readonly float RightMotion;

        public PieVisualFrameDiff(
            bool valid,
            long dtMs,
            float changedRatio,
            float meanAbsDiff,
            float centroidX,
            float centroidY,
            float leftMotion,
            float centerMotion,
            float rightMotion)
        {
            Valid = valid;
            DtMs = dtMs;
            ChangedRatio = changedRatio;
            MeanAbsDiff = meanAbsDiff;
            CentroidX = centroidX;
            CentroidY = centroidY;
            LeftMotion = leftMotion;
            CenterMotion = centerMotion;
            RightMotion = rightMotion;
        }
    }

    /// <summary>
    /// Compact single-frame pixel &amp; orientation statistics extracted from a bottom-up
    /// Unity RGBA buffer (row 0 = visual bottom, row height-1 = visual top).
    /// Enables deterministic black/white/magenta checks and cross-backend Y-flip detection
    /// (Metal / D3D11 / Vulkan / OpenGL) without extra GPU passes.
    /// </summary>
    public readonly struct PieVisualFrameStats
    {
        public readonly bool Valid;
        public readonly float MeanLuma;
        public readonly float LumaStdDev;
        public readonly float BlackRatio;
        public readonly float WhiteRatio;
        public readonly float MagentaRatio;
        public readonly float TopMeanR;
        public readonly float TopMeanG;
        public readonly float TopMeanB;
        public readonly float BottomMeanR;
        public readonly float BottomMeanG;
        public readonly float BottomMeanB;

        public PieVisualFrameStats(
            bool valid,
            float meanLuma,
            float lumaStdDev,
            float blackRatio,
            float whiteRatio,
            float magentaRatio,
            float topMeanR,
            float topMeanG,
            float topMeanB,
            float bottomMeanR,
            float bottomMeanG,
            float bottomMeanB)
        {
            Valid = valid;
            MeanLuma = meanLuma;
            LumaStdDev = lumaStdDev;
            BlackRatio = blackRatio;
            WhiteRatio = whiteRatio;
            MagentaRatio = magentaRatio;
            TopMeanR = topMeanR;
            TopMeanG = topMeanG;
            TopMeanB = topMeanB;
            BottomMeanR = bottomMeanR;
            BottomMeanG = bottomMeanG;
            BottomMeanB = bottomMeanB;
        }
    }

    /// <summary>
    /// Summary of visual health metrics extracted from one downsampled RGBA frame.
    /// Pure C# — zero Unity rendering dependencies so it runs identically in
    /// AsyncGPUReadback callbacks and offline dotnet tests.
    /// </summary>
    public readonly struct PieVisualAnomalySample
    {
        public readonly float MagentaRatio;
        public readonly float BlackRatio;
        public readonly float WhiteRatio;
        public readonly float LumaStdDev;
        public readonly float MeanAbsDiffFromPrev;
        public readonly int ConsecutiveFrozenFrames;

        public PieVisualAnomalySample(
            float magentaRatio,
            float blackRatio,
            float whiteRatio,
            float lumaStdDev,
            float meanAbsDiffFromPrev,
            int consecutiveFrozenFrames)
        {
            MagentaRatio = magentaRatio;
            BlackRatio = blackRatio;
            WhiteRatio = whiteRatio;
            LumaStdDev = lumaStdDev;
            MeanAbsDiffFromPrev = meanAbsDiffFromPrev;
            ConsecutiveFrozenFrames = consecutiveFrozenFrames;
        }
    }

    /// <summary>
    /// Lightweight per-episode visual anomaly detector (Missing Shader magenta #FF00FF,
    /// solid black/white blackout, and sustained frozen-frame detection).
    /// </summary>
    public sealed class PieVisualAnomalyTracker
    {
        private const int GridSize = 8;
        private const int GridCells = GridSize * GridSize;
        private const int GridBytes = GridCells * 3;

        private byte[] _prevGrid;
        private readonly int[] _accumR = new int[GridCells];
        private readonly int[] _accumG = new int[GridCells];
        private readonly int[] _accumB = new int[GridCells];
        private readonly int[] _accumCount = new int[GridCells];

        public int SampleCount { get; private set; }
        public float MaxMagentaRatio { get; private set; }
        public float MaxBlackRatio { get; private set; }
        public float BlackFrameLumaStdDev { get; private set; } = float.MaxValue;
        public float MaxWhiteRatio { get; private set; }
        public float WhiteFrameLumaStdDev { get; private set; } = float.MaxValue;
        public float MinLumaStdDev { get; private set; } = float.MaxValue;
        public int ConsecutiveFrozenFrames { get; private set; }
        public int MaxFrozenStreak { get; private set; }
        public bool HasDefaultBlackoutWitness { get; private set; }
        public PieVisualRatioStdDevPair DefaultBlackoutWitness { get; private set; }
        public bool HasDefaultWhiteoutWitness { get; private set; }
        public PieVisualRatioStdDevPair DefaultWhiteoutWitness { get; private set; }
        public List<PieVisualRatioStdDevPair> BlackSkyline { get; } = new List<PieVisualRatioStdDevPair>(8);
        public List<PieVisualRatioStdDevPair> WhiteSkyline { get; } = new List<PieVisualRatioStdDevPair>(8);

        private const int MaxSkylineEntries = 512;
        private const float DefaultBlackoutRatioThreshold = 0.98f;
        private const float DefaultBlackoutMaxLumaStdDev = 4.0f;

        public void Reset()
        {
            _prevGrid = null;
            SampleCount = 0;
            MaxMagentaRatio = 0f;
            MaxBlackRatio = 0f;
            BlackFrameLumaStdDev = float.MaxValue;
            MaxWhiteRatio = 0f;
            WhiteFrameLumaStdDev = float.MaxValue;
            MinLumaStdDev = float.MaxValue;
            ConsecutiveFrozenFrames = 0;
            MaxFrozenStreak = 0;
            HasDefaultBlackoutWitness = false;
            DefaultBlackoutWitness = default;
            HasDefaultWhiteoutWitness = false;
            DefaultWhiteoutWitness = default;
            BlackSkyline.Clear();
            WhiteSkyline.Clear();
        }

        private static bool IsDefaultBlackoutWitness(PieVisualRatioStdDevPair p)
            => p.ratio >= 0.90f && p.lumaStdDev <= 10f;

        private static void UpdateSkyline(List<PieVisualRatioStdDevPair> skyline, float ratio, float stdDev)
        {
            // Point A dominates B iff A.ratio >= B.ratio && A.lumaStdDev <= B.lumaStdDev.
            for (int i = 0; i < skyline.Count; i++)
            {
                var p = skyline[i];
                if (p.ratio >= ratio && p.lumaStdDev <= stdDev) return;
            }
            for (int i = skyline.Count - 1; i >= 0; i--)
            {
                var p = skyline[i];
                if (ratio >= p.ratio && stdDev <= p.lumaStdDev) skyline.RemoveAt(i);
            }
            skyline.Add(new PieVisualRatioStdDevPair(ratio, stdDev));
            if (skyline.Count > MaxSkylineEntries)
            {
                skyline.Sort((a, b) => b.ratio.CompareTo(a.ratio));
                // Prefer evicting an interior non-witness point with smallest ratio gap so
                // blackout/whiteout witness points (ratio >= 0.90, lumaStdDev <= 10) are preserved.
                int bestIdx = -1;
                float smallestGap = float.MaxValue;
                for (int i = 1; i < skyline.Count - 1; i++)
                {
                    if (IsDefaultBlackoutWitness(skyline[i])) continue;
                    float gap = skyline[i - 1].ratio - skyline[i + 1].ratio;
                    if (gap < smallestGap) { smallestGap = gap; bestIdx = i; }
                }
                if (bestIdx < 0)
                {
                    bestIdx = 1;
                    smallestGap = float.MaxValue;
                    for (int i = 1; i < skyline.Count - 1; i++)
                    {
                        float gap = skyline[i - 1].ratio - skyline[i + 1].ratio;
                        if (gap < smallestGap) { smallestGap = gap; bestIdx = i; }
                    }
                }
                skyline.RemoveAt(bestIdx);
            }
        }

        public PieVisualAnomalySample AnalyzeRgba(byte[] rgba, int width, int height)
        {
            if (rgba == null || width <= 0 || height <= 0 || rgba.Length < width * height * 4)
            {
                return new PieVisualAnomalySample(0f, 0f, 0f, 0f, -1f, ConsecutiveFrozenFrames);
            }

            Array.Clear(_accumR, 0, GridCells);
            Array.Clear(_accumG, 0, GridCells);
            Array.Clear(_accumB, 0, GridCells);
            Array.Clear(_accumCount, 0, GridCells);

            // Stride sampling keeps cost tiny even if a 640x360 frame is passed.
            int stepX = Math.Max(1, width / 64);
            int stepY = Math.Max(1, height / 64);
            int sampled = 0;
            int magenta = 0;
            int black = 0;
            int white = 0;
            double lumaSum = 0.0;
            double lumaSqSum = 0.0;

            for (int y = 0; y < height; y += stepY)
            {
                int gy = Math.Min(GridSize - 1, (y * GridSize) / height);
                int rowOffset = y * width * 4;
                for (int x = 0; x < width; x += stepX)
                {
                    int idx = rowOffset + x * 4;
                    byte r = rgba[idx];
                    byte g = rgba[idx + 1];
                    byte b = rgba[idx + 2];

                    sampled++;
                    // Unity's Hidden/InternalErrorShader outputs bright pure magenta (#FF00FF).
                    if (r >= 220 && g <= 35 && b >= 220) magenta++;
                    if (r <= 10 && g <= 10 && b <= 10) black++;
                    if (r >= 247 && g >= 247 && b >= 247) white++;

                    double luma = 0.299 * r + 0.587 * g + 0.114 * b;
                    lumaSum += luma;
                    lumaSqSum += luma * luma;

                    int gx = Math.Min(GridSize - 1, (x * GridSize) / width);
                    int cell = gy * GridSize + gx;
                    _accumR[cell] += r;
                    _accumG[cell] += g;
                    _accumB[cell] += b;
                    _accumCount[cell]++;
                }
            }

            float inv = sampled > 0 ? 1f / sampled : 0f;
            float magentaRatio = magenta * inv;
            float blackRatio = black * inv;
            float whiteRatio = white * inv;
            double mean = sampled > 0 ? lumaSum / sampled : 0.0;
            double variance = sampled > 0 ? Math.Max(0.0, (lumaSqSum / sampled) - mean * mean) : 0.0;
            float lumaStdDev = (float)Math.Sqrt(variance);

            var currentGrid = new byte[GridBytes];
            for (int c = 0; c < GridCells; c++)
            {
                int count = _accumCount[c];
                if (count > 0)
                {
                    currentGrid[c * 3] = (byte)(_accumR[c] / count);
                    currentGrid[c * 3 + 1] = (byte)(_accumG[c] / count);
                    currentGrid[c * 3 + 2] = (byte)(_accumB[c] / count);
                }
            }

            float mad = -1f;
            if (_prevGrid != null)
            {
                int diffSum = 0;
                for (int i = 0; i < GridBytes; i++)
                {
                    diffSum += Math.Abs(currentGrid[i] - _prevGrid[i]);
                }
                mad = (float)diffSum / GridBytes;
                if (mad <= 0.5f) ConsecutiveFrozenFrames++;
                else ConsecutiveFrozenFrames = 0;
                if (ConsecutiveFrozenFrames > MaxFrozenStreak) MaxFrozenStreak = ConsecutiveFrozenFrames;
            }
            _prevGrid = currentGrid;

            SampleCount++;
            if (magentaRatio > MaxMagentaRatio) MaxMagentaRatio = magentaRatio;
            // Track joint per-frame blackout/whiteout evidence so extrema from different frames
            // cannot combine into a nonexistent solid-black/white frame.
            if (blackRatio > MaxBlackRatio || (blackRatio >= MaxBlackRatio - 1e-4f && lumaStdDev < BlackFrameLumaStdDev))
            {
                MaxBlackRatio = blackRatio;
                BlackFrameLumaStdDev = lumaStdDev;
            }
            if (whiteRatio > MaxWhiteRatio || (whiteRatio >= MaxWhiteRatio - 1e-4f && lumaStdDev < WhiteFrameLumaStdDev))
            {
                MaxWhiteRatio = whiteRatio;
                WhiteFrameLumaStdDev = lumaStdDev;
            }
            UpdateSkyline(BlackSkyline, blackRatio, lumaStdDev);
            UpdateSkyline(WhiteSkyline, whiteRatio, lumaStdDev);
            // Independently latch any frame qualifying under GameWatch's default blackout/whiteout
            // predicate so skyline bounding can NEVER evict a true blackout/whiteout witness.
            if (blackRatio >= DefaultBlackoutRatioThreshold && lumaStdDev <= DefaultBlackoutMaxLumaStdDev)
            {
                if (!HasDefaultBlackoutWitness || blackRatio > DefaultBlackoutWitness.ratio || lumaStdDev < DefaultBlackoutWitness.lumaStdDev)
                {
                    HasDefaultBlackoutWitness = true;
                    DefaultBlackoutWitness = new PieVisualRatioStdDevPair(blackRatio, lumaStdDev);
                }
            }
            if (whiteRatio >= DefaultBlackoutRatioThreshold && lumaStdDev <= DefaultBlackoutMaxLumaStdDev)
            {
                if (!HasDefaultWhiteoutWitness || whiteRatio > DefaultWhiteoutWitness.ratio || lumaStdDev < DefaultWhiteoutWitness.lumaStdDev)
                {
                    HasDefaultWhiteoutWitness = true;
                    DefaultWhiteoutWitness = new PieVisualRatioStdDevPair(whiteRatio, lumaStdDev);
                }
            }
            if (lumaStdDev < MinLumaStdDev) MinLumaStdDev = lumaStdDev;

            return new PieVisualAnomalySample(
                magentaRatio,
                blackRatio,
                whiteRatio,
                lumaStdDev,
                mad,
                ConsecutiveFrozenFrames);
        }

        /// <summary>
        /// Computes spatial motion metrics between two same-dimension RGBA frames
        /// (changed pixel ratio, mean abs diff, normalized motion centroid, and
        /// left/center/right 3-band motion intensity).
        /// </summary>
        public static PieVisualFrameDiff ComputeFrameDiff(byte[] prevRgba, byte[] currRgba, int width, int height, long dtMs)
        {
            int expectedBytes = width > 0 && height > 0 ? width * height * 4 : 0;
            if (prevRgba == null || currRgba == null || expectedBytes <= 0
                || prevRgba.Length < expectedBytes || currRgba.Length < expectedBytes)
            {
                return default;
            }

            int stepX = Math.Max(1, width / 64);
            int stepY = Math.Max(1, height / 64);
            int sampled = 0;
            int changed = 0;
            double diffSum = 0.0;
            double weightSum = 0.0;
            double sumX = 0.0;
            double sumY = 0.0;
            int leftCount = 0, centerCount = 0, rightCount = 0;
            int leftChanged = 0, centerChanged = 0, rightChanged = 0;

            for (int y = 0; y < height; y += stepY)
            {
                int rowOffset = y * width * 4;
                float ny = height > 1 ? (float)y / (height - 1) : 0.5f;
                for (int x = 0; x < width; x += stepX)
                {
                    int idx = rowOffset + x * 4;
                    int dr = Math.Abs(currRgba[idx] - prevRgba[idx]);
                    int dg = Math.Abs(currRgba[idx + 1] - prevRgba[idx + 1]);
                    int db = Math.Abs(currRgba[idx + 2] - prevRgba[idx + 2]);
                    float pxDiff = (dr + dg + db) / 3f;

                    sampled++;
                    diffSum += pxDiff;

                    int band = (x * 3) / width;
                    if (band <= 0) leftCount++;
                    else if (band == 1) centerCount++;
                    else rightCount++;

                    if (pxDiff >= 18f)
                    {
                        changed++;
                        float nx = width > 1 ? (float)x / (width - 1) : 0.5f;
                        sumX += nx * pxDiff;
                        sumY += ny * pxDiff;
                        weightSum += pxDiff;
                        if (band <= 0) leftChanged++;
                        else if (band == 1) centerChanged++;
                        else rightChanged++;
                    }
                }
            }

            if (sampled == 0) return default;
            float changedRatio = (float)changed / sampled;
            float meanAbsDiff = (float)(diffSum / sampled);
            float cx = weightSum > 0.0 ? (float)(sumX / weightSum) : 0.5f;
            float cy = weightSum > 0.0 ? (float)(sumY / weightSum) : 0.5f;
            float leftM = leftCount > 0 ? (float)leftChanged / leftCount : 0f;
            float centerM = centerCount > 0 ? (float)centerChanged / centerCount : 0f;
            float rightM = rightCount > 0 ? (float)rightChanged / rightCount : 0f;

            return new PieVisualFrameDiff(
                true,
                Math.Max(0, dtMs),
                changedRatio,
                meanAbsDiff,
                cx,
                cy,
                leftM,
                centerM,
                rightM);
        }

        /// <summary>
        /// Computes single-frame luminance, anomaly ratios, and top-half vs bottom-half
        /// mean RGB on a bottom-up Unity RGBA buffer (y=0 is visual bottom, y=height-1 is
        /// visual top — matching ImageConversion.EncodeArrayToPNG/JPG row order).
        /// </summary>
        public static PieVisualFrameStats ComputeFrameStats(byte[] rgba, int width, int height)
        {
            if (rgba == null || width <= 0 || height <= 0) return default;
            int maxPixels = rgba.Length / 4;
            if (width > maxPixels || height > maxPixels || (long)width * height > maxPixels) return default;

            int stepX = Math.Max(1, width / 64);
            int stepY = Math.Max(1, height / 64);
            int midY = height / 2;
            int sampled = 0;
            int black = 0, white = 0, magenta = 0;
            double lumaSum = 0.0, lumaSqSum = 0.0;
            double topR = 0.0, topG = 0.0, topB = 0.0;
            double botR = 0.0, botG = 0.0, botB = 0.0;
            int topCount = 0, botCount = 0;

            for (int y = 0; y < height; y += stepY)
            {
                int rowOffset = y * width * 4;
                // Unity bottom-up layout: high y = visual top, low y = visual bottom.
                bool isVisualTop = y >= midY;
                for (int x = 0; x < width; x += stepX)
                {
                    int idx = rowOffset + x * 4;
                    byte r = rgba[idx];
                    byte g = rgba[idx + 1];
                    byte b = rgba[idx + 2];
                    double luma = 0.299 * r + 0.587 * g + 0.114 * b;
                    lumaSum += luma;
                    lumaSqSum += luma * luma;
                    sampled++;

                    if (r <= 10 && g <= 10 && b <= 10) black++;
                    if (r >= 247 && g >= 247 && b >= 247) white++;
                    if (r >= 220 && g <= 35 && b >= 220) magenta++;

                    if (isVisualTop)
                    {
                        topR += r; topG += g; topB += b; topCount++;
                    }
                    else
                    {
                        botR += r; botG += g; botB += b; botCount++;
                    }
                }
            }

            if (sampled == 0) return default;
            double mean = lumaSum / sampled;
            double variance = Math.Max(0.0, (lumaSqSum / sampled) - (mean * mean));
            float stdDev = (float)Math.Sqrt(variance);
            float tInv = topCount > 0 ? 1f / topCount : 0f;
            float bInv = botCount > 0 ? 1f / botCount : 0f;

            return new PieVisualFrameStats(
                true,
                (float)mean,
                stdDev,
                (float)black / sampled,
                (float)white / sampled,
                (float)magenta / sampled,
                (float)(topR * tInv),
                (float)(topG * tInv),
                (float)(topB * tInv),
                (float)(botR * bInv),
                (float)(botG * bInv),
                (float)(botB * bInv));
        }
    }
}
