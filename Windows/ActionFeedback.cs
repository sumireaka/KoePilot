using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;

namespace KoePilot.Windows
{
    // Ported from macOS AirCue v0.6.0 ActionFeedback / AXReadout:
    // - timer-like label recognition (live clocks, media timers)
    // - settled-change classification for the 192x128 motion grid: accepts
    //   persistent, structured changes and rejects ongoing animations, caret
    //   blinks, broad flashes and single-frame noise.
    internal static class ActionFeedback
    {
        // Rejects live clocks and media playback timers ("01:23", "12:34:56",
        // "01:23 / 04:56", "-03:12", "12:34 PM", "45s", "45秒", "01m 23s")
        // while preserving normal numeric readouts and expressions.
        internal static bool LooksLikeTimer(string raw)
        {
            string s = (raw ?? "").Trim().Replace('：', ':');
            if (s.Length == 0 || s.Length > 32) return false;
            string lower = s.ToLowerInvariant();
            foreach (string prefix in new[] { "上午", "下午", "am", "pm" })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    s = s.Substring(prefix.Length).Trim();
                    break;
                }
            }
            foreach (string suffix in new[] { "上午", "下午", "am", "pm" })
            {
                if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - suffix.Length).Trim();
                    break;
                }
            }
            if (s.IndexOf('/') >= 0)
            {
                string[] halves = s.Split('/');
                if (halves.Length == 2 && IsSingleClockOrDuration(halves[0]) && IsSingleClockOrDuration(halves[1]))
                    return true;
            }
            return IsSingleClockOrDuration(s);
        }

        static bool IsSingleClockOrDuration(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) return false;
            if (s.StartsWith("-", StringComparison.Ordinal) || s.StartsWith("−", StringComparison.Ordinal))
                s = s.Substring(1).Trim();
            if (s.IndexOf(':') >= 0)
            {
                string[] parts = s.Split(':');
                if (parts.Length != 2 && parts.Length != 3) return false;
                if (!AsciiDigits(parts[0], 1, 2)) return false;
                for (int i = 1; i < parts.Length - 1; i++)
                    if (!AsciiDigits(parts[i], 2, 2)) return false;
                string last = parts[parts.Length - 1];
                string[] secParts = last.Split('.');
                if (secParts.Length != 1 && secParts.Length != 2) return false;
                if (!AsciiDigits(secParts[0], 2, 2)) return false;
                if (secParts.Length == 2 && !AsciiDigits(secParts[1], 1, 3)) return false;
                return true;
            }
            string compact = s.ToLowerInvariant().Replace(" ", "");
            if (compact.EndsWith("s", StringComparison.Ordinal) || compact.EndsWith("秒", StringComparison.Ordinal))
            {
                string body = compact.Substring(0, compact.Length - 1);
                if (AsciiDigits(body, 1, 3)) return true;
                int m = body.IndexOf('m');
                if (m > 0)
                {
                    string mins = body.Substring(0, m), secs = body.Substring(m + 1);
                    if (AsciiDigits(mins, 1, 2) && AsciiDigits(secs, 1, 2)) return true;
                }
            }
            return false;
        }

        static bool AsciiDigits(string value, int min, int max)
        {
            if (value == null || value.Length < min || value.Length > max) return false;
            foreach (char c in value) if (c < '0' || c > '9') return false;
            return true;
        }

        // Compare the initial frame (origin), the previous sample (prior) and the
        // current sample. A change counts only when it is persistent between
        // prior and current, structured (contrast/sharpness), not adjacent to a
        // still-moving tile, and not a broad flash covering the whole screen.
        internal static bool SettledChange(int[] origin, int[] prior, int[] current, bool[] masked,
            out int settledTiles, out int changedTiles, out int movingTiles)
        {
            settledTiles = changedTiles = movingTiles = 0;
            const int Tile = 8;
            int cols = Desktop.GridWidth / Tile, rows = Desktop.GridHeight / Tile, total = cols * rows;
            if (origin == null || prior == null || current == null ||
                origin.Length != Desktop.GridWidth * Desktop.GridHeight ||
                prior.Length != origin.Length || current.Length != origin.Length)
                return false;
            bool[] moving = new bool[total];
            bool[] settled = new bool[total];
            bool[] strong = new bool[total];
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    int idx = row * cols + col;
                    if (masked != null && idx < masked.Length && masked[idx]) continue;
                    int sharp01, sharp02, sharp12, contrast01, contrast02, contrast12;
                    double mean01, mean02, mean12;
                    Metrics(origin, prior, col, row, 22, out sharp01, out mean01, out contrast01);
                    Metrics(origin, current, col, row, 22, out sharp02, out mean02, out contrast02);
                    Metrics(prior, current, col, row, 16, out sharp12, out mean12, out contrast12);
                    bool isMoving = sharp12 >= 2 || mean12 >= 0.012;
                    moving[idx] = isMoving;
                    if (isMoving) movingTiles++;
                    bool changed01 = sharp01 >= 4 && mean01 >= 0.022 && contrast01 >= 28;
                    bool changed02 = sharp02 >= 4 && mean02 >= 0.022 && contrast02 >= 28;
                    if (changed02) changedTiles++;
                    if (!isMoving && changed01 && changed02)
                    {
                        settled[idx] = true;
                        strong[idx] = sharp02 >= 6 && mean02 >= 0.032 && contrast02 >= 48;
                    }
                }
            }
            if (changedTiles == 0 || changedTiles * 100 > total * 35) return false;
            int finalSettled = 0;
            bool strongSingle = false;
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    int idx = row * cols + col;
                    if (!settled[idx]) continue;
                    bool adjacentMotion = false;
                    for (int dy = -1; dy <= 1 && !adjacentMotion; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int r = row + dy, c = col + dx;
                            if (r < 0 || r >= rows || c < 0 || c >= cols) continue;
                            if (moving[r * cols + c]) { adjacentMotion = true; break; }
                        }
                    if (adjacentMotion) continue;
                    finalSettled++;
                    if (strong[idx]) strongSingle = true;
                }
            }
            settledTiles = finalSettled;
            if (finalSettled == 0 || finalSettled * 2 < changedTiles) return false;
            return finalSettled >= 2 || strongSingle;
        }

        static int Luma(int argb)
        {
            int r = (argb >> 16) & 0xFF, g = (argb >> 8) & 0xFF, b = argb & 0xFF;
            return (r * 299 + g * 587 + b * 114) / 1000;
        }

        static void Metrics(int[] a, int[] b, int col, int row, int pixelThreshold,
            out int sharp, out double meanDiff, out int maxContrast)
        {
            const int Tile = 8;
            int x0 = col * Tile, y0 = row * Tile;
            sharp = 0;
            int diffSum = 0, minA = 255, maxA = 0, minB = 255, maxB = 0;
            for (int y = y0; y < y0 + Tile; y++)
            {
                int rowStart = y * Desktop.GridWidth + x0;
                for (int x = 0; x < Tile; x++)
                {
                    int va = Luma(a[rowStart + x]), vb = Luma(b[rowStart + x]);
                    int d = Math.Abs(vb - va);
                    if (d >= pixelThreshold) sharp++;
                    diffSum += d;
                    if (va < minA) minA = va;
                    if (va > maxA) maxA = va;
                    if (vb < minB) minB = vb;
                    if (vb > maxB) maxB = vb;
                }
            }
            meanDiff = diffSum / (double)(Tile * Tile * 255);
            maxContrast = Math.Max(maxA - minA, maxB - minB);
        }

        // Build a tile mask for timer-like interactive labels when UIA exposes
        // them (some media shells expose the time as a button/link). Static-text
        // readouts are not collected by the Windows control scan.
        internal static bool[] TimerMask(DesktopFrame frame)
        {
            if (frame == null || frame.Controls == null || frame.Controls.Count == 0) return null;
            const int Tile = 8;
            int cols = Desktop.GridWidth / Tile, rows = Desktop.GridHeight / Tile;
            bool[] mask = null;
            Rectangle bounds = frame.Bounds;
            foreach (var control in frame.Controls)
            {
                if (control == null || String.IsNullOrEmpty(control.Name) || !LooksLikeTimer(control.Name)) continue;
                if (mask == null) mask = new bool[cols * rows];
                Rectangle area = Rectangle.Inflate(control.ScreenRect, 8, 8);
                for (int row = 0; row < rows; row++)
                    for (int col = 0; col < cols; col++)
                    {
                        int px = bounds.Left + (int)((col * Tile + Tile / 2.0) * bounds.Width / Desktop.GridWidth);
                        int py = bounds.Top + (int)((row * Tile + Tile / 2.0) * bounds.Height / Desktop.GridHeight);
                        if (area.Contains(px, py)) mask[row * cols + col] = true;
                    }
            }
            return mask;
        }
    }
}
