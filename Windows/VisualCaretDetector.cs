using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace KoePilot.Windows
{
    // Pure local deterministic 1:1 pixel buffer for visual caret & local edit-state detection.
    // Ported from macOS v0.6.4 VisualCaretDetector.swift.
    internal sealed class NativePixelBuffer
    {
        public readonly int Width;
        public readonly int Height;
        public readonly Rectangle RoiGlobal;
        public readonly double BackingScale;
        public readonly byte[] Rgba; // 4 bytes/pixel: R, G, B, A
        public readonly byte[] Luma; // 1 byte/pixel: (77*R + 150*G + 29*B + 128) >> 8

        internal NativePixelBuffer(int width, int height, Rectangle roiGlobal, double backingScale, byte[] rgba)
        {
            Width = width;
            Height = height;
            RoiGlobal = roiGlobal;
            BackingScale = backingScale > 0.25 ? backingScale : 1.0;
            Rgba = rgba;
            Luma = new byte[width * height];
            for (int i = 0, p = 0; i < Luma.Length; i++, p += 4)
                Luma[i] = (byte)((77 * rgba[p] + 150 * rgba[p + 1] + 29 * rgba[p + 2] + 128) >> 8);
        }

        internal static NativePixelBuffer FromBitmap(Bitmap bmp, Rectangle roiGlobal, double backingScale = 1.0)
        {
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0 || bmp.Width > 8192 || bmp.Height > 4096)
                return null;
            int w = bmp.Width, h = bmp.Height;
            byte[] rgba = new byte[w * h * 4];
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] row = new byte[w * 4];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    int dst = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int s = x * 4;
                        // Format32bppArgb in memory on little-endian Windows is B, G, R, A.
                        rgba[dst + s] = row[s + 2];
                        rgba[dst + s + 1] = row[s + 1];
                        rgba[dst + s + 2] = row[s];
                        rgba[dst + s + 3] = row[s + 3];
                    }
                }
            }
            finally { bmp.UnlockBits(data); }
            return new NativePixelBuffer(w, h, roiGlobal, backingScale, rgba);
        }
    }

    internal enum CaretHitKind { None, Appeared, Blinked, PlaceholderFade, HollowFocusRing }

    internal sealed class CaretHit
    {
        public CaretHitKind Kind;
        public Rectangle CaretRectGlobal;
        public Rectangle ClampedBandGlobal;
        public double ContrastDelta;
    }

    // 32x12 quantized luma header fingerprint (ignores left-sidebar unread badges on wide windows).
    internal sealed class HeaderVisualFingerprint
    {
        internal const int GridW = 32;
        internal const int GridH = 12;
        public readonly byte[] Cells; // length 384, quantized with (v & 0xFC)
        public readonly ulong Digest;

        internal HeaderVisualFingerprint(byte[] cells)
        {
            Cells = cells;
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < cells.Length; i++)
            {
                hash ^= (byte)(cells[i] >> 3);
                hash *= 1099511628211UL;
            }
            Digest = hash;
        }

        internal static Rectangle HeaderSampleRect(Rectangle windowBounds)
        {
            if (windowBounds.Width < 20 || windowBounds.Height < 20) return Rectangle.Empty;
            bool wide = windowBounds.Width >= 520;
            int x1 = windowBounds.Left + (int)Math.Round(windowBounds.Width * (wide ? 0.30 : 0.14));
            int x2 = windowBounds.Left + (int)Math.Round(windowBounds.Width * (wide ? 0.92 : 0.90));
            int y1 = windowBounds.Top + 4;
            int y2 = windowBounds.Top + Math.Min(56, Math.Max(14, (int)Math.Round(windowBounds.Height * 0.12)));
            if (x2 <= x1 || y2 <= y1) return Rectangle.Empty;
            return Rectangle.FromLTRB(x1, y1, x2, y2);
        }

        internal static HeaderVisualFingerprint FromBitmap(Bitmap fullWindowOrScreen, Rectangle windowBounds, Rectangle imageOriginBounds)
        {
            if (fullWindowOrScreen == null) return null;
            Rectangle sampleGlobal = HeaderSampleRect(windowBounds);
            if (sampleGlobal.IsEmpty) return null;
            Rectangle local = new Rectangle(
                sampleGlobal.Left - imageOriginBounds.Left,
                sampleGlobal.Top - imageOriginBounds.Top,
                sampleGlobal.Width, sampleGlobal.Height);
            local = Rectangle.Intersect(local, new Rectangle(0, 0, fullWindowOrScreen.Width, fullWindowOrScreen.Height));
            if (local.Width < 8 || local.Height < 4) return null;
            var cells = new byte[GridW * GridH];
            var data = fullWindowOrScreen.LockBits(local, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte[] buf = new byte[Math.Abs(data.Stride) * local.Height];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                int stride = data.Stride;
                for (int gy = 0; gy < GridH; gy++)
                {
                    int y0 = gy * local.Height / GridH;
                    int y1 = Math.Max(y0 + 1, (gy + 1) * local.Height / GridH);
                    for (int gx = 0; gx < GridW; gx++)
                    {
                        int x0 = gx * local.Width / GridW;
                        int x1 = Math.Max(x0 + 1, (gx + 1) * local.Width / GridW);
                        int sum = 0, cnt = 0;
                        for (int y = y0; y < y1; y++)
                        {
                            int row = y * stride;
                            for (int x = x0; x < x1; x++)
                            {
                                int p = row + x * 3;
                                int luma = (77 * buf[p + 2] + 150 * buf[p + 1] + 29 * buf[p] + 128) >> 8;
                                sum += luma;
                                cnt++;
                            }
                        }
                        byte avg = cnt > 0 ? (byte)(sum / cnt) : (byte)0;
                        cells[gy * GridW + gx] = (byte)(avg & 0xFC);
                    }
                }
            }
            finally { fullWindowOrScreen.UnlockBits(data); }
            return new HeaderVisualFingerprint(cells);
        }

        internal static HeaderVisualFingerprint FromNativeBuffer(NativePixelBuffer buf)
        {
            if (buf == null || buf.Width < 8 || buf.Height < 4) return null;
            var cells = new byte[GridW * GridH];
            for (int gy = 0; gy < GridH; gy++)
            {
                int y0 = gy * buf.Height / GridH;
                int y1 = Math.Max(y0 + 1, (gy + 1) * buf.Height / GridH);
                for (int gx = 0; gx < GridW; gx++)
                {
                    int x0 = gx * buf.Width / GridW;
                    int x1 = Math.Max(x0 + 1, (gx + 1) * buf.Width / GridW);
                    int sum = 0, cnt = 0;
                    for (int y = y0; y < y1; y++)
                    {
                        int row = y * buf.Width;
                        for (int x = x0; x < x1; x++) { sum += buf.Luma[row + x]; cnt++; }
                    }
                    cells[gy * GridW + gx] = (byte)((cnt > 0 ? sum / cnt : 0) & 0xFC);
                }
            }
            return new HeaderVisualFingerprint(cells);
        }

        internal bool Matches(HeaderVisualFingerprint other, double maxMeanDiff = 9.0, double maxChangedRatio = 0.14)
        {
            if (other == null || other.Cells == null || Cells == null || other.Cells.Length != Cells.Length)
                return false;
            int n = Cells.Length;
            var sortedA = (byte[])Cells.Clone();
            Array.Sort(sortedA);
            int medianA = sortedA[n / 2];
            var sortedB = (byte[])other.Cells.Clone();
            Array.Sort(sortedB);
            int medianB = sortedB[n / 2];

            double sumDiff = 0;
            int changed = 0;
            int fgCount = 0, fgChanged = 0;
            double fgDiffSum = 0;
            for (int i = 0; i < n; i++)
            {
                int d = Math.Abs(Cells[i] - other.Cells[i]);
                sumDiff += d;
                if (d >= 18) changed++;
                bool isFg = Math.Abs(Cells[i] - medianA) >= 14 || Math.Abs(other.Cells[i] - medianB) >= 14;
                if (isFg)
                {
                    fgCount++;
                    fgDiffSum += d;
                    if (d >= 18) fgChanged++;
                }
            }
            double meanDiff = sumDiff / n;
            double changedRatio = (double)changed / n;
            if (meanDiff > maxMeanDiff || changedRatio > maxChangedRatio) return false;
            if (fgCount >= 3 && fgChanged >= 3)
            {
                double fgMean = fgDiffSum / fgCount;
                double fgRatio = (double)fgChanged / fgCount;
                if (fgMean > Math.Max(12.0, maxMeanDiff * 1.4) && fgRatio > Math.Max(0.28, maxChangedRatio * 2.0))
                    return false;
            }
            return true;
        }
    }

    internal static class VisualCaretDetector
    {
        internal static Rectangle SuggestedCaptureROI(Point clickPt, Rectangle windowBounds, Rectangle? modelHintGlobal = null)
        {
            if (windowBounds.Width < 16 || windowBounds.Height < 16) return Rectangle.Empty;
            Rectangle baseRoi = Rectangle.FromLTRB(clickPt.X - 600, clickPt.Y - 130, clickPt.X + 120, clickPt.Y + 60);
            Rectangle roi = Rectangle.Intersect(baseRoi, windowBounds);
            if (modelHintGlobal.HasValue && !modelHintGlobal.Value.IsEmpty)
            {
                Rectangle clippedHint = Rectangle.Intersect(Rectangle.Inflate(modelHintGlobal.Value, 12, 12), windowBounds);
                if (!clippedHint.IsEmpty)
                {
                    Rectangle expanded = Rectangle.Inflate(clippedHint, 120, 80);
                    if (expanded.Contains(clickPt) || clippedHint.IntersectsWith(roi))
                        roi = roi.IsEmpty ? clippedHint : Rectangle.Union(roi, clippedHint);
                }
            }
            if (roi.IsEmpty) roi = Rectangle.Intersect(new Rectangle(clickPt.X - 80, clickPt.Y - 40, 160, 80), windowBounds);
            return CapRect(roi, clickPt, windowBounds, 720, 240);
        }

        static Rectangle CapRect(Rectangle r, Point anchor, Rectangle windowBounds, int maxW, int maxH)
        {
            int x1 = r.Left, x2 = r.Right, y1 = r.Top, y2 = r.Bottom;
            if (x2 - x1 > maxW)
            {
                int leftSpan = (int)Math.Round(maxW * (600.0 / 720.0));
                x1 = Math.Max(r.Left, Math.Min(anchor.X - leftSpan, r.Right - maxW));
                x1 = Math.Min(x1, anchor.X - 16);
                x1 = Math.Max(windowBounds.Left, x1);
                x2 = Math.Min(windowBounds.Right, x1 + maxW);
            }
            if (y2 - y1 > maxH)
            {
                int topSpan = (int)Math.Round(maxH * 0.65);
                y1 = Math.Max(r.Top, Math.Min(anchor.Y - topSpan, r.Bottom - maxH));
                y1 = Math.Min(y1, anchor.Y - 16);
                y1 = Math.Max(windowBounds.Top, y1);
                y2 = Math.Min(windowBounds.Bottom, y1 + maxH);
            }
            return Rectangle.Intersect(Rectangle.FromLTRB(x1, y1, x2, y2), windowBounds);
        }

        internal static bool IsSearchStripPoint(Point pt, Rectangle windowBounds)
        {
            if (pt.Y < windowBounds.Top + 68) return true;
            int sidebarMaxX = windowBounds.Left + Math.Min(260, (int)Math.Round(windowBounds.Width * 0.28));
            return pt.X < sidebarMaxX && pt.Y < windowBounds.Top + 120;
        }

        // 3-pass 1D pane divider-line clamping: isolates the clicked pane from vertical
        // sidebars and upper chat history / toolbars without needing AX metadata.
        internal static Rectangle ClampSubPaneROI(NativePixelBuffer buf, Point clickPtGlobal, Rectangle? modelHintGlobal = null)
        {
            if (buf == null || buf.Width < 12 || buf.Height < 10) return Rectangle.Empty;
            double sx = buf.Width / (double)Math.Max(1, buf.RoiGlobal.Width);
            double sy = buf.Height / (double)Math.Max(1, buf.RoiGlobal.Height);
            int cx = Math.Max(0, Math.Min(buf.Width - 1, (int)Math.Round((clickPtGlobal.X - buf.RoiGlobal.Left) * sx)));
            int cy = Math.Max(0, Math.Min(buf.Height - 1, (int)Math.Round((clickPtGlobal.Y - buf.RoiGlobal.Top) * sy)));
            int marginX = Math.Max(4, (int)Math.Round(4 * sx));
            int marginY = Math.Max(4, (int)Math.Round(4 * sy));
            int minW = Math.Max(12, (int)Math.Round(24 * sx));
            int minH = Math.Max(10, (int)Math.Round(16 * sy));
            int[] steps = Math.Min(sx, sy) >= 1.5 ? new[] { 1, 2 } : new[] { 1 };

            int leftX = 0, rightX = buf.Width - 1;
            int topY = 0, bottomY = buf.Height - 1;

            // Pass 1: Vertical dividers across full ROI height.
            int minVert1 = Math.Max((int)Math.Ceiling(0.40 * buf.Height),
                Math.Min((int)Math.Ceiling(0.72 * buf.Height), (int)Math.Round(42 * sy)));
            for (int x = cx - marginX; x >= 1; x--)
                if (IsVerticalDivider(buf, x, 0, buf.Height - 1, minVert1, steps)) { leftX = x + 1; break; }
            for (int x = cx + marginX; x < buf.Width - 1; x++)
                if (IsVerticalDivider(buf, x, 0, buf.Height - 1, minVert1, steps)) { rightX = x - 1; break; }
            if (rightX - leftX + 1 < minW) { leftX = 0; rightX = buf.Width - 1; }

            // Pass 2: Horizontal dividers across [leftX..rightX].
            int spanW = rightX - leftX + 1;
            int minHoriz = Math.Max(16, (int)Math.Ceiling(0.40 * spanW));
            for (int y = cy - marginY; y >= 1; y--)
                if (IsHorizontalDivider(buf, y, leftX, rightX, minHoriz, steps)) { topY = y + 1; break; }
            for (int y = cy + marginY; y < buf.Height - 1; y++)
                if (IsHorizontalDivider(buf, y, leftX, rightX, minHoriz, steps)) { bottomY = y - 1; break; }
            if (bottomY - topY + 1 < minH) { topY = 0; bottomY = buf.Height - 1; }

            // Pass 3: Refine vertical dividers within [topY..bottomY].
            int spanH = bottomY - topY + 1;
            if (spanH < buf.Height && spanH >= 16)
            {
                int minVert3 = Math.Max((int)Math.Ceiling(0.70 * spanH),
                    Math.Min((int)Math.Ceiling(0.80 * spanH), (int)Math.Round(42 * sy)));
                int l3 = leftX, r3 = rightX;
                for (int x = cx - marginX; x >= leftX + 1; x--)
                    if (IsVerticalDivider(buf, x, topY, bottomY, minVert3, steps)) { l3 = x + 1; break; }
                for (int x = cx + marginX; x <= rightX - 1; x++)
                    if (IsVerticalDivider(buf, x, topY, bottomY, minVert3, steps)) { r3 = x - 1; break; }
                if (r3 - l3 + 1 >= minW) { leftX = l3; rightX = r3; }
            }

            Rectangle clampedGlobal = Rectangle.FromLTRB(
                buf.RoiGlobal.Left + (int)Math.Floor(leftX / sx),
                buf.RoiGlobal.Top + (int)Math.Floor(topY / sy),
                buf.RoiGlobal.Left + (int)Math.Ceiling((rightX + 1) / sx),
                buf.RoiGlobal.Top + (int)Math.Ceiling((bottomY + 1) / sy));
            clampedGlobal = Rectangle.Intersect(clampedGlobal, buf.RoiGlobal);

            if (modelHintGlobal.HasValue && !modelHintGlobal.Value.IsEmpty)
            {
                Rectangle narrowed = Rectangle.Intersect(clampedGlobal, modelHintGlobal.Value);
                if (narrowed.Width >= 40 && narrowed.Height >= 20)
                    clampedGlobal = narrowed;
            }
            return clampedGlobal;
        }

        static bool IsVerticalDivider(NativePixelBuffer buf, int x, int y0, int y1, int minRun, int[] steps)
        {
            const int EdgeContrast = 7;
            const int MaxGap = 2;
            const int Uniformity = 8;
            foreach (int step in steps)
            {
                if (x - step < 0 || x + step >= buf.Width) continue;
                int run = 0, gap = 0, lastSign = 0, lastLuma = -1;
                for (int y = y0; y <= y1; y++)
                {
                    int row = y * buf.Width;
                    int cur = buf.Luma[row + x];
                    int dl = cur - buf.Luma[row + x - step];
                    int dr = cur - buf.Luma[row + x + step];
                    int d = Math.Abs(dl) >= Math.Abs(dr) ? dl : dr;
                    int sign = d >= EdgeContrast ? 1 : (d <= -EdgeContrast ? -1 : 0);
                    if (sign != 0 && (lastSign == 0 || sign == lastSign) && (lastLuma < 0 || Math.Abs(cur - lastLuma) <= Uniformity))
                    {
                        run++;
                        gap = 0;
                        lastSign = sign;
                        lastLuma = cur;
                        if (run >= minRun) return true;
                    }
                    else if (run > 0 && ++gap <= MaxGap)
                    {
                        continue;
                    }
                    else
                    {
                        run = sign != 0 ? 1 : 0;
                        gap = 0;
                        lastSign = sign;
                        lastLuma = sign != 0 ? cur : -1;
                    }
                }
            }
            return false;
        }

        static bool IsHorizontalDivider(NativePixelBuffer buf, int y, int x0, int x1, int minRun, int[] steps)
        {
            const int EdgeContrast = 7;
            const int MaxGap = 2;
            const int Uniformity = 8;
            foreach (int step in steps)
            {
                if (y - step < 0 || y + step >= buf.Height) continue;
                int run = 0, gap = 0, lastSign = 0, lastLuma = -1;
                int rowC = y * buf.Width, rowU = (y - step) * buf.Width, rowD = (y + step) * buf.Width;
                for (int x = x0; x <= x1; x++)
                {
                    int cur = buf.Luma[rowC + x];
                    int du = cur - buf.Luma[rowU + x];
                    int dd = cur - buf.Luma[rowD + x];
                    int d = Math.Abs(du) >= Math.Abs(dd) ? du : dd;
                    int sign = d >= EdgeContrast ? 1 : (d <= -EdgeContrast ? -1 : 0);
                    if (sign != 0 && (lastSign == 0 || sign == lastSign) && (lastLuma < 0 || Math.Abs(cur - lastLuma) <= Uniformity))
                    {
                        run++;
                        gap = 0;
                        lastSign = sign;
                        lastLuma = cur;
                        if (run >= minRun) return true;
                    }
                    else if (run > 0 && ++gap <= MaxGap) continue;
                    else
                    {
                        run = sign != 0 ? 1 : 0;
                        gap = 0;
                        lastSign = sign;
                        lastLuma = sign != 0 ? cur : -1;
                    }
                }
            }
            return false;
        }

        internal static CaretHit DetectCaretAppearance(NativePixelBuffer pre, NativePixelBuffer post,
            Point clickPtGlobal, Rectangle windowBounds, bool isMessagingGoal, Rectangle? modelHintGlobal = null)
        {
            return DetectCaretCore(pre, post, clickPtGlobal, windowBounds, isMessagingGoal, modelHintGlobal, true, false);
        }

        internal static CaretHit DetectCaretBlink(NativePixelBuffer a, NativePixelBuffer b,
            Point clickPtGlobal, Rectangle windowBounds, bool isMessagingGoal, Rectangle? modelHintGlobal = null,
            bool allowBlockCaret = false)
        {
            return DetectCaretCore(a, b, clickPtGlobal, windowBounds, isMessagingGoal, modelHintGlobal, false, allowBlockCaret);
        }

        sealed class DiffComponent
        {
            public int MinX = int.MaxValue, MinY = int.MaxValue, MaxX = int.MinValue, MaxY = int.MinValue;
            public int Count, PosCount, NegCount;
            public List<int> Pixels = new List<int>();
        }

        static void PixelDiff(NativePixelBuffer a, NativePixelBuffer b, int idx, out int mag, out int sign)
        {
            int dLuma = b.Luma[idx] - a.Luma[idx];
            int p = idx * 4;
            int dr = b.Rgba[p] - a.Rgba[p];
            int dg = b.Rgba[p + 1] - a.Rgba[p + 1];
            int db = b.Rgba[p + 2] - a.Rgba[p + 2];
            int maxRgb = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
            mag = Math.Max(Math.Abs(dLuma), maxRgb);
            if (2 * Math.Abs(dLuma) >= maxRgb) sign = dLuma >= 0 ? 1 : -1;
            else
            {
                int dom = Math.Abs(dr) >= Math.Abs(dg) && Math.Abs(dr) >= Math.Abs(db) ? dr
                    : (Math.Abs(dg) >= Math.Abs(db) ? dg : db);
                sign = dom >= 0 ? 1 : -1;
            }
        }

        static CaretHit DetectCaretCore(NativePixelBuffer a, NativePixelBuffer b, Point clickPtGlobal,
            Rectangle windowBounds, bool isMessagingGoal, Rectangle? modelHintGlobal,
            bool requireAppearanceInB, bool allowBlockCaret)
        {
            if (a == null || b == null || a.Width != b.Width || a.Height != b.Height || a.Width < 12 || a.Height < 10)
                return null;
            if (isMessagingGoal && IsSearchStripPoint(clickPtGlobal, windowBounds)) return null;

            Rectangle clampedGlobal = ClampSubPaneROI(a, clickPtGlobal, modelHintGlobal);
            if (clampedGlobal.Width < 12 || clampedGlobal.Height < 10) return null;

            double s = a.BackingScale;
            double sx = a.Width / (double)Math.Max(1, a.RoiGlobal.Width);
            double sy = a.Height / (double)Math.Max(1, a.RoiGlobal.Height);
            int bx0 = Math.Max(0, (int)Math.Floor((clampedGlobal.Left - a.RoiGlobal.Left) * sx));
            int by0 = Math.Max(0, (int)Math.Floor((clampedGlobal.Top - a.RoiGlobal.Top) * sy));
            int bx1 = Math.Min(a.Width - 1, (int)Math.Ceiling((clampedGlobal.Right - a.RoiGlobal.Left) * sx) - 1);
            int by1 = Math.Min(a.Height - 1, (int)Math.Ceiling((clampedGlobal.Bottom - a.RoiGlobal.Top) * sy) - 1);
            if (bx1 <= bx0 || by1 <= by0) return null;

            int bw = bx1 - bx0 + 1, bh = by1 - by0 + 1;
            int maxChangedCap = Math.Max(512, (int)Math.Ceiling(800 * s * s));
            byte[] mask = new byte[bw * bh];
            sbyte[] signs = new sbyte[bw * bh];
            int totalChanged = 0;

            for (int y = by0; y <= by1; y++)
            {
                int rowA = y * a.Width;
                int rowM = (y - by0) * bw;
                for (int x = bx0; x <= bx1; x++)
                {
                    int mag, sign;
                    PixelDiff(a, b, rowA + x, out mag, out sign);
                    if (mag >= 24)
                    {
                        mask[rowM + (x - bx0)] = 1;
                        signs[rowM + (x - bx0)] = (sbyte)sign;
                        if (++totalChanged > maxChangedCap) return null;
                    }
                }
            }
            if (totalChanged < 4) return null;

            var comps = ExtractComponents(mask, signs, bw, bh, bx0, by0, a.Width);
            if (comps.Count == 0 || comps.Count > 4) return null;
            comps.Sort((c1, c2) => c2.Count.CompareTo(c1.Count));
            DiffComponent primary = comps[0];

            // Guard 1a: Secondary noise pixel caps.
            int secMaxEach = Math.Max(2, (int)Math.Ceiling(s));
            int secMaxSum = Math.Max(3, (int)Math.Ceiling(1.5 * s * s));
            int secSum = 0;
            for (int i = 1; i < comps.Count; i++)
            {
                if (comps[i].Count >= secMaxEach) return null;
                secSum += comps[i].Count;
                if (secSum > secMaxSum) return null;
            }

            // Guard 1b: Uniform polarity >= 0.85.
            double uniformRatio = Math.Max(primary.PosCount, primary.NegCount) / (double)primary.Count;
            if (uniformRatio < 0.85) return null;

            // Guard 2: Physical geometry (I-beam or optional block caret).
            int cw = primary.MaxX - primary.MinX + 1;
            int ch = primary.MaxY - primary.MinY + 1;
            int minH = Math.Max(1, (int)(8 * s));
            int maxH = Math.Max(minH, (int)(38 * s));
            if (ch < minH || ch > maxH) return null;
            double fillRatio = primary.Count / (double)(cw * ch);
            int maxIBeamW = Math.Max(6, (int)Math.Ceiling(3.0 * s));
            bool isIBeam = cw >= 1 && cw <= maxIBeamW && (ch / (double)cw) >= 2.5 && fillRatio >= 0.78;
            bool isBlock = allowBlockCaret && cw >= Math.Max(5, (int)Math.Floor(5.0 * s)) &&
                cw <= (int)Math.Ceiling(14.0 * s) && fillRatio >= 0.70;
            if (!isIBeam && !isBlock) return null;

            // Guard 3: Right-edge scrollbar exclusion (>= 18pt from clampedBand.Right).
            Rectangle candGlobal = Rectangle.FromLTRB(
                a.RoiGlobal.Left + (int)Math.Floor(primary.MinX / sx),
                a.RoiGlobal.Top + (int)Math.Floor(primary.MinY / sy),
                a.RoiGlobal.Left + (int)Math.Ceiling((primary.MaxX + 1) / sx),
                a.RoiGlobal.Top + (int)Math.Ceiling((primary.MaxY + 1) / sy));
            double candMidX = (candGlobal.Left + candGlobal.Right) * 0.5;
            if (clampedGlobal.Right - candGlobal.Right < 18 || clampedGlobal.Right - candMidX < 18) return null;
            if (isMessagingGoal && IsSearchStripPoint(new Point((int)candMidX, (candGlobal.Top + candGlobal.Bottom) / 2), windowBounds))
                return null;

            // Guard 4: Background paper well & ON/OFF contrast.
            double bgR, bgG, bgB, bgCov;
            EstimateLocalBackgroundRgb(a, b, primary, bx0, by0, bx1, by1, s, out bgR, out bgG, out bgB, out bgCov);
            if (bgCov < 0.40) return null;
            double cA = MeanRgbDist(a, primary.Pixels, bgR, bgG, bgB);
            double cB = MeanRgbDist(b, primary.Pixels, bgR, bgG, bgB);
            if (requireAppearanceInB)
            {
                if (!(cB > cA + 12.0 && cA <= 20.0)) return null;
            }
            else
            {
                if (!(Math.Max(cA, cB) >= 20.0 && Math.Abs(cA - cB) >= 12.0 && Math.Min(cA, cB) <= 20.0)) return null;
            }
            NativePixelBuffer offFrame = cA <= cB ? a : b;
            double offStd = StrokeRgbStd(offFrame, primary.Pixels);
            if (offStd > 5.5)
            {
                double matchFrac = FractionMatchingRgb(offFrame, primary.Pixels, bgR, bgG, bgB, 14.0);
                if (matchFrac < 0.72) return null;
            }

            // Guard 5: Row-highlight veto (kills selected-row accent pill with subtle row tint).
            if (RowNeighborMaxRgbShift(a, b, primary, bx0, bx1, s) > 2.5) return null;

            return new CaretHit {
                Kind = requireAppearanceInB ? CaretHitKind.Appeared : CaretHitKind.Blinked,
                CaretRectGlobal = candGlobal,
                ClampedBandGlobal = clampedGlobal,
                ContrastDelta = Math.Abs(cB - cA)
            };
        }

        // Local edit-state detector: placeholder fade OR hollow focus ring activation.
        internal static CaretHit DetectLocalEditStateChange(NativePixelBuffer pre, NativePixelBuffer post,
            Point clickPtGlobal, Rectangle windowBounds, double wholeWindowChange, bool isMessagingGoal,
            Rectangle? modelHintGlobal = null)
        {
            if (pre == null || post == null || pre.Width != post.Width || pre.Height != post.Height) return null;
            if (wholeWindowChange >= 0.015) return null;
            if (isMessagingGoal && IsSearchStripPoint(clickPtGlobal, windowBounds)) return null;

            // Block focus-loss caret disappearance (reverse appearance check).
            if (DetectCaretCore(post, pre, clickPtGlobal, windowBounds, isMessagingGoal, modelHintGlobal, true, true) != null)
                return null;

            Rectangle clampedGlobal = ClampSubPaneROI(pre, clickPtGlobal, modelHintGlobal);
            if (clampedGlobal.Width < 24 || clampedGlobal.Height < 12) return null;
            Rectangle searchGlobal = clampedGlobal.Width > 40
                ? Rectangle.FromLTRB(clampedGlobal.Left, clampedGlobal.Top, clampedGlobal.Right - 18, clampedGlobal.Bottom)
                : clampedGlobal;

            double s = pre.BackingScale;
            double sx = pre.Width / (double)Math.Max(1, pre.RoiGlobal.Width);
            double sy = pre.Height / (double)Math.Max(1, pre.RoiGlobal.Height);
            int bx0 = Math.Max(0, (int)Math.Floor((searchGlobal.Left - pre.RoiGlobal.Left) * sx));
            int by0 = Math.Max(0, (int)Math.Floor((searchGlobal.Top - pre.RoiGlobal.Top) * sy));
            int bx1 = Math.Min(pre.Width - 1, (int)Math.Ceiling((searchGlobal.Right - pre.RoiGlobal.Left) * sx) - 1);
            int by1 = Math.Min(pre.Height - 1, (int)Math.Ceiling((searchGlobal.Bottom - pre.RoiGlobal.Top) * sy) - 1);
            if (bx1 <= bx0 || by1 <= by0) return null;
            int bw = bx1 - bx0 + 1, bh = by1 - by0 + 1;

            byte[] mask = new byte[bw * bh];
            sbyte[] signs = new sbyte[bw * bh];
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            int changed = 0, pos = 0, neg = 0;
            var allPixels = new List<int>();
            for (int y = by0; y <= by1; y++)
            {
                int row = y * pre.Width;
                int rowM = (y - by0) * bw;
                for (int x = bx0; x <= bx1; x++)
                {
                    int mag, sign;
                    PixelDiff(pre, post, row + x, out mag, out sign);
                    if (mag >= 18)
                    {
                        mask[rowM + (x - bx0)] = 1;
                        signs[rowM + (x - bx0)] = (sbyte)sign;
                        changed++;
                        if (sign > 0) pos++; else neg++;
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                        allPixels.Add(row + x);
                    }
                }
            }
            int minPx = Math.Max(6, (int)Math.Round(4 * s * s));
            double ratio = changed / (double)(bw * bh);
            if (changed < minPx || ratio <= 0.00012 || ratio >= 0.35) return null;

            double bboxW = (maxX - minX + 1) / sx;
            double bboxH = (maxY - minY + 1) / sy;
            double sameSignRatio = Math.Max(pos, neg) / (double)changed;

            // Veto standalone narrow vertical bar (caret / accent pill).
            if (bboxW <= 6.5 && bboxH >= 8.0 && bboxH <= 38.0) return null;
            // Veto compact square icon hover.
            double aspect = Math.Max(bboxW, bboxH) / Math.Max(1.0, Math.Min(bboxW, bboxH));
            if (bboxW <= 28.5 && bboxH <= 28.5 && aspect < 2.0) return null;
            // Veto small mixed-polarity clock / digit tick.
            if (bboxW <= 60.0 && bboxH <= 40.0 && sameSignRatio < 0.78) return null;

            var comps = ExtractComponents(mask, signs, bw, bh, bx0, by0, pre.Width);
            foreach (var c in comps)
            {
                double cwPt = (c.MaxX - c.MinX + 1) / sx;
                double chPt = (c.MaxY - c.MinY + 1) / sy;
                double fill = c.Count / (double)((c.MaxX - c.MinX + 1) * (c.MaxY - c.MinY + 1));
                double cSign = Math.Max(c.PosCount, c.NegCount) / (double)c.Count;
                // Veto sidebar accent pill.
                if (cwPt <= 6.5 && chPt >= 8.0 && chPt <= 32.5 && chPt / Math.Max(1.0, cwPt) >= 1.6 && fill >= 0.55)
                {
                    if (comps.Count <= 2 || RowNeighborMaxRgbShift(pre, post, c, bx0, bx1, s) > 2.5) return null;
                }
                // Veto component-level caret disappearance.
                if (cwPt <= 4.5 && chPt >= 8.0 && chPt <= 38.0 && chPt / Math.Max(1.0, cwPt) >= 2.2 && fill >= 0.65 && cSign >= 0.85)
                {
                    double br, bg, bb, bc;
                    EstimateLocalBackgroundRgb(pre, post, c, bx0, by0, bx1, by1, s, out br, out bg, out bb, out bc);
                    if (MeanRgbDist(pre, c.Pixels, br, bg, bb) > MeanRgbDist(post, c.Pixels, br, bg, bb) + 12.0)
                        return null;
                }
            }

            Rectangle hitGlobal = Rectangle.FromLTRB(
                pre.RoiGlobal.Left + (int)Math.Floor(minX / sx),
                pre.RoiGlobal.Top + (int)Math.Floor(minY / sy),
                pre.RoiGlobal.Left + (int)Math.Ceiling((maxX + 1) / sx),
                pre.RoiGlobal.Top + (int)Math.Ceiling((maxY + 1) / sy));

            // Pattern A: Placeholder fade.
            if (bboxW >= 24.0 && bboxH >= 5.0 && bboxH <= 28.0 && bboxW / bboxH >= 2.0 && sameSignRatio >= 0.85)
            {
                // Reject edge-accent deselected row.
                int edgePx = Math.Max(1, (int)Math.Ceiling(6.0 * sx));
                double leftS = MeanBandShift(pre, post, minX, Math.Min(maxX, minX + edgePx), minY, maxY);
                double rightS = MeanBandShift(pre, post, Math.Max(minX, maxX - edgePx), maxX, minY, maxY);
                double midS = MeanBandShift(pre, post, Math.Min(maxX, minX + edgePx), Math.Max(minX, maxX - edgePx), minY, maxY);
                bool edgeAccent = midS > 0.5 && Math.Max(leftS, rightS) >= Math.Max(45.0, midS * 2.2);
                if (!edgeAccent)
                {
                    var boxComp = new DiffComponent { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, Pixels = allPixels, Count = changed };
                    double br, bg, bb, bc;
                    EstimateLocalBackgroundRgb(pre, post, boxComp, bx0, by0, bx1, by1, s, out br, out bg, out bb, out bc);
                    if (bc >= 0.35)
                    {
                        double distA = MeanRgbDist(pre, allPixels, br, bg, bb);
                        double distB = MeanRgbDist(post, allPixels, br, bg, bb);
                        int closer = 0;
                        foreach (int idx in allPixels)
                        {
                            double da = PixelRgbDist(pre, idx, br, bg, bb);
                            double db = PixelRgbDist(post, idx, br, bg, bb);
                            if (da - db > 8.0) closer++;
                        }
                        if (distA > distB + 12.0 && closer / (double)allPixels.Count >= 0.85)
                        {
                            return new CaretHit {
                                Kind = CaretHitKind.PlaceholderFade,
                                CaretRectGlobal = hitGlobal,
                                ClampedBandGlobal = clampedGlobal,
                                ContrastDelta = distA - distB
                            };
                        }
                    }
                }
            }

            // Pattern B: Hollow focus ring activation.
            if (bboxW >= 60.0 && bboxH >= 20.0)
            {
                int boxPxW = maxX - minX + 1, boxPxH = maxY - minY + 1;
                int border = Math.Min((int)Math.Ceiling(4.5 * s), Math.Min(boxPxW, boxPxH) / 4);
                if (border >= 1)
                {
                    int intW = Math.Max(0, boxPxW - 2 * border), intH = Math.Max(0, boxPxH - 2 * border);
                    int intChanged = 0, perimChanged = 0, perimPos = 0, perimNeg = 0;
                    int topCov = 0, botCov = 0, leftCov = 0, rightCov = 0;
                    var perimPixels = new List<int>();
                    bool[] topHit = new bool[boxPxW], botHit = new bool[boxPxW];
                    bool[] leftHit = new bool[boxPxH], rightHit = new bool[boxPxH];

                    for (int y = minY; y <= maxY; y++)
                    {
                        int rowM = (y - by0) * bw;
                        int rowA = y * pre.Width;
                        bool onTop = y < minY + border;
                        bool onBot = y > maxY - border;
                        for (int x = minX; x <= maxX; x++)
                        {
                            int mi = rowM + (x - bx0);
                            if (mask[mi] == 0) continue;
                            bool onLeft = x < minX + border;
                            bool onRight = x > maxX - border;
                            if (onTop || onBot || onLeft || onRight)
                            {
                                perimChanged++;
                                if (signs[mi] > 0) perimPos++; else perimNeg++;
                                perimPixels.Add(rowA + x);
                                if (onTop && !topHit[x - minX]) { topHit[x - minX] = true; topCov++; }
                                if (onBot && !botHit[x - minX]) { botHit[x - minX] = true; botCov++; }
                                if (onLeft && !leftHit[y - minY]) { leftHit[y - minY] = true; leftCov++; }
                                if (onRight && !rightHit[y - minY]) { rightHit[y - minY] = true; rightCov++; }
                            }
                            else intChanged++;
                        }
                    }
                    double interiorDensity = (intW * intH) > 0 ? intChanged / (double)(intW * intH) : 1.0;
                    double perimShare = perimChanged / (double)changed;
                    double perimSameSign = perimChanged > 0 ? Math.Max(perimPos, perimNeg) / (double)perimChanged : 0.0;
                    int coveredEdges = (topCov * 2 >= boxPxW ? 1 : 0) + (botCov * 2 >= boxPxW ? 1 : 0) +
                        (leftCov * 2 >= boxPxH ? 1 : 0) + (rightCov * 2 >= boxPxH ? 1 : 0);
                    if (interiorDensity < 0.08 && perimShare >= 0.72 && perimSameSign >= 0.78 && coveredEdges >= 2)
                    {
                        double ir, ig, ib;
                        MeanInteriorRgb(pre, minX + border, maxX - border, minY + border, maxY - border, out ir, out ig, out ib);
                        double perimA = MeanRgbDist(pre, perimPixels, ir, ig, ib);
                        double perimB = MeanRgbDist(post, perimPixels, ir, ig, ib);
                        if (perimB > perimA + 8.0)
                        {
                            return new CaretHit {
                                Kind = CaretHitKind.HollowFocusRing,
                                CaretRectGlobal = hitGlobal,
                                ClampedBandGlobal = clampedGlobal,
                                ContrastDelta = perimB - perimA
                            };
                        }
                    }
                }
            }
            return null;
        }

        static List<DiffComponent> ExtractComponents(byte[] mask, sbyte[] signs, int bw, int bh, int bx0, int by0, int strideW)
        {
            var visited = new bool[bw * bh];
            var result = new List<DiffComponent>();
            var queue = new Queue<int>();
            for (int y = 0; y < bh; y++)
            {
                for (int x = 0; x < bw; x++)
                {
                    int start = y * bw + x;
                    if (mask[start] == 0 || visited[start]) continue;
                    var comp = new DiffComponent();
                    visited[start] = true;
                    queue.Enqueue(start);
                    while (queue.Count > 0)
                    {
                        int cur = queue.Dequeue();
                        int cy = cur / bw, cx = cur % bw;
                        int gx = bx0 + cx, gy = by0 + cy;
                        comp.Count++;
                        if (signs[cur] > 0) comp.PosCount++; else comp.NegCount++;
                        if (gx < comp.MinX) comp.MinX = gx; if (gx > comp.MaxX) comp.MaxX = gx;
                        if (gy < comp.MinY) comp.MinY = gy; if (gy > comp.MaxY) comp.MaxY = gy;
                        comp.Pixels.Add(gy * strideW + gx);
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = cy + dy;
                            if (ny < 0 || ny >= bh) continue;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int nx = cx + dx;
                                if (nx < 0 || nx >= bw) continue;
                                int ni = ny * bw + nx;
                                if (mask[ni] != 0 && !visited[ni]) { visited[ni] = true; queue.Enqueue(ni); }
                            }
                        }
                    }
                    result.Add(comp);
                }
            }
            return result;
        }

        static void EstimateLocalBackgroundRgb(NativePixelBuffer a, NativePixelBuffer b, DiffComponent comp,
            int bx0, int by0, int bx1, int by1, double s, out double r, out double g, out double bl, out double coverage)
        {
            int gap = Math.Max(1, (int)Math.Round(1.0 * s));
            int band = Math.Max(2, (int)Math.Round(4.0 * s));
            int minW = Math.Max(2, (int)Math.Round(2.0 * s));
            Rectangle[] strips = {
                Rectangle.FromLTRB(Math.Max(bx0, comp.MinX - gap - band), comp.MinY, Math.Max(bx0, comp.MinX - gap), comp.MaxY + 1),
                Rectangle.FromLTRB(Math.Min(bx1 + 1, comp.MaxX + 1 + gap), comp.MinY, Math.Min(bx1 + 1, comp.MaxX + 1 + gap + band), comp.MaxY + 1),
                Rectangle.FromLTRB(comp.MinX, Math.Max(by0, comp.MinY - gap - band), comp.MaxX + 1, Math.Max(by0, comp.MinY - gap)),
                Rectangle.FromLTRB(comp.MinX, Math.Min(by1 + 1, comp.MaxY + 1 + gap), comp.MaxX + 1, Math.Min(by1 + 1, comp.MaxY + 1 + gap + band))
            };
            double bestStd = double.MaxValue;
            r = g = bl = coverage = 0;
            foreach (var st in strips)
            {
                if (st.Width < minW || st.Height < minW) continue;
                double sr, sg, sb, maxStd;
                if (StripStats(a, st, out sr, out sg, out sb, out maxStd) && maxStd <= 4.5 && maxStd < bestStd)
                {
                    bestStd = maxStd;
                    r = sr; g = sg; bl = sb; coverage = 1.0;
                }
            }
            if (coverage >= 1.0) return;

            // Fallback: modal 5-bit/ch color in +-14pt static halo.
            int halo = Math.Max(6, (int)Math.Round(14.0 * s));
            int hx0 = Math.Max(bx0, comp.MinX - halo), hx1 = Math.Min(bx1, comp.MaxX + halo);
            int hy0 = Math.Max(by0, comp.MinY - halo), hy1 = Math.Min(by1, comp.MaxY + halo);
            var counts = new Dictionary<int, int>();
            var haloIdx = new List<int>();
            int bestKey = 0, bestCnt = 0;
            for (int y = hy0; y <= hy1; y++)
            {
                int row = y * a.Width;
                for (int x = hx0; x <= hx1; x++)
                {
                    if (x >= comp.MinX && x <= comp.MaxX && y >= comp.MinY && y <= comp.MaxY) continue;
                    int idx = row + x;
                    int mag, sign;
                    PixelDiff(a, b, idx, out mag, out sign);
                    if (mag >= 12) continue;
                    haloIdx.Add(idx);
                    int p = idx * 4;
                    int key = ((a.Rgba[p] >> 3) << 10) | ((a.Rgba[p + 1] >> 3) << 5) | (a.Rgba[p + 2] >> 3);
                    int c;
                    counts[key] = counts.TryGetValue(key, out c) ? c + 1 : 1;
                    if (counts[key] > bestCnt) { bestCnt = counts[key]; bestKey = key; }
                }
            }
            if (haloIdx.Count == 0) return;
            int kr = ((bestKey >> 10) & 31) * 8 + 4;
            int kg = ((bestKey >> 5) & 31) * 8 + 4;
            int kb = (bestKey & 31) * 8 + 4;
            double sr2 = 0, sg2 = 0, sb2 = 0;
            int near = 0;
            foreach (int idx in haloIdx)
            {
                int p = idx * 4;
                if (Math.Abs(a.Rgba[p] - kr) <= 12 && Math.Abs(a.Rgba[p + 1] - kg) <= 12 && Math.Abs(a.Rgba[p + 2] - kb) <= 12)
                {
                    sr2 += a.Rgba[p]; sg2 += a.Rgba[p + 1]; sb2 += a.Rgba[p + 2];
                    near++;
                }
            }
            if (near > 0) { r = sr2 / near; g = sg2 / near; bl = sb2 / near; coverage = near / (double)haloIdx.Count; }
        }

        static bool StripStats(NativePixelBuffer a, Rectangle st, out double r, out double g, out double b, out double maxStd)
        {
            r = g = b = 0; maxStd = 999;
            int n = st.Width * st.Height;
            if (n <= 0) return false;
            double sr = 0, sg = 0, sb = 0, sr2 = 0, sg2 = 0, sb2 = 0;
            for (int y = st.Top; y < st.Bottom; y++)
            {
                int row = y * a.Width;
                for (int x = st.Left; x < st.Right; x++)
                {
                    int p = (row + x) * 4;
                    double vr = a.Rgba[p], vg = a.Rgba[p + 1], vb = a.Rgba[p + 2];
                    sr += vr; sg += vg; sb += vb;
                    sr2 += vr * vr; sg2 += vg * vg; sb2 += vb * vb;
                }
            }
            r = sr / n; g = sg / n; b = sb / n;
            double stdR = Math.Sqrt(Math.Max(0, sr2 / n - r * r));
            double stdG = Math.Sqrt(Math.Max(0, sg2 / n - g * g));
            double stdB = Math.Sqrt(Math.Max(0, sb2 / n - b * b));
            maxStd = Math.Max(stdR, Math.Max(stdG, stdB));
            return true;
        }

        static double PixelRgbDist(NativePixelBuffer buf, int idx, double r, double g, double b)
        {
            int p = idx * 4;
            return Math.Max(Math.Abs(buf.Rgba[p] - r), Math.Max(Math.Abs(buf.Rgba[p + 1] - g), Math.Abs(buf.Rgba[p + 2] - b)));
        }

        static double MeanRgbDist(NativePixelBuffer buf, List<int> pixels, double r, double g, double b)
        {
            if (pixels.Count == 0) return 0;
            double sum = 0;
            for (int i = 0; i < pixels.Count; i++) sum += PixelRgbDist(buf, pixels[i], r, g, b);
            return sum / pixels.Count;
        }

        static double StrokeRgbStd(NativePixelBuffer buf, List<int> pixels)
        {
            if (pixels.Count <= 1) return 0;
            double sr = 0, sg = 0, sb = 0, sr2 = 0, sg2 = 0, sb2 = 0;
            for (int i = 0; i < pixels.Count; i++)
            {
                int p = pixels[i] * 4;
                double vr = buf.Rgba[p], vg = buf.Rgba[p + 1], vb = buf.Rgba[p + 2];
                sr += vr; sg += vg; sb += vb;
                sr2 += vr * vr; sg2 += vg * vg; sb2 += vb * vb;
            }
            int n = pixels.Count;
            double mr = sr / n, mg = sg / n, mb = sb / n;
            return Math.Max(Math.Sqrt(Math.Max(0, sr2 / n - mr * mr)),
                Math.Max(Math.Sqrt(Math.Max(0, sg2 / n - mg * mg)), Math.Sqrt(Math.Max(0, sb2 / n - mb * mb))));
        }

        static double FractionMatchingRgb(NativePixelBuffer buf, List<int> pixels, double r, double g, double b, double tol)
        {
            if (pixels.Count == 0) return 0;
            int hit = 0;
            for (int i = 0; i < pixels.Count; i++)
                if (PixelRgbDist(buf, pixels[i], r, g, b) <= tol) hit++;
            return hit / (double)pixels.Count;
        }

        static double RowNeighborMaxRgbShift(NativePixelBuffer a, NativePixelBuffer b, DiffComponent comp, int bx0, int bx1, double s)
        {
            int d1 = Math.Max(2, (int)Math.Round(4.0 * s));
            int d2 = Math.Max(8, (int)Math.Round(64.0 * s));
            int rx0 = comp.MaxX + d1, rx1 = Math.Min(bx1, comp.MaxX + d2);
            if (rx1 - rx0 < d1)
            {
                rx1 = comp.MinX - d1;
                rx0 = Math.Max(bx0, comp.MinX - d2);
            }
            if (rx1 <= rx0) return 0;
            return MeanBandShift(a, b, rx0, rx1, comp.MinY, comp.MaxY);
        }

        static double MeanBandShift(NativePixelBuffer a, NativePixelBuffer b, int x0, int x1, int y0, int y1)
        {
            if (x1 < x0 || y1 < y0) return 0;
            double sum = 0;
            int cnt = 0;
            for (int y = y0; y <= y1; y++)
            {
                int row = y * a.Width;
                for (int x = x0; x <= x1; x++)
                {
                    int p = (row + x) * 4;
                    int d = Math.Max(Math.Abs(b.Rgba[p] - a.Rgba[p]),
                        Math.Max(Math.Abs(b.Rgba[p + 1] - a.Rgba[p + 1]), Math.Abs(b.Rgba[p + 2] - a.Rgba[p + 2])));
                    sum += d;
                    cnt++;
                }
            }
            return cnt == 0 ? 0 : sum / cnt;
        }

        static void MeanInteriorRgb(NativePixelBuffer buf, int x0, int x1, int y0, int y1, out double r, out double g, out double b)
        {
            r = g = b = 0;
            int cnt = 0;
            for (int y = y0; y <= y1; y++)
            {
                int row = y * buf.Width;
                for (int x = x0; x <= x1; x++)
                {
                    int p = (row + x) * 4;
                    r += buf.Rgba[p]; g += buf.Rgba[p + 1]; b += buf.Rgba[p + 2];
                    cnt++;
                }
            }
            if (cnt > 0) { r /= cnt; g /= cnt; b /= cnt; }
        }
    }
}
