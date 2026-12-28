using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace KoePilot.Windows
{
    // A picture as the vision model sees it: the whole frame or an enlarged
    // region of it. X0..Y1 are that region in the full frame's 0..1000 screen
    // coordinates, so an action answered on Jpeg can be mapped back exactly.
    internal sealed class ZoomView
    {
        public byte[] Jpeg;
        public int SourceWidth, SourceHeight;
        public double X0, Y0, X1, Y1;
        public bool Whole;
        public string Label = "";
    }

    // Pure image and coordinate helpers for SayHand's look_closer: enlarge a
    // part of the screenshot without changing the coordinate language of the
    // next model reply. Only the next reply on the enlarged image is remapped;
    // every other action and every whole-frame view stays untouched.
    internal static class LookCloser
    {
        internal const int MinCropWidth = 160;
        internal const int MinCropHeight = 120;
        internal const double MaxZoom = 3.0;
        internal const long JpegQuality = 88L;
        internal const int OutputEdgeCeiling = 4096;

        // Cuts the requested region out of the full JPEG and enlarges it so small
        // targets stay readable. x/y/x2/y2 are full-frame screen coordinates in
        // 0..1000: they are clamped, reversed axes are put in order, and a region
        // that would be empty after clamping is rejected. The returned view
        // reports the pixel-aligned region that was really cut out (after the
        // minimum-pixel expansion), not the requested corners, so mapping the
        // next answer back cannot drift.
        internal static ZoomView Crop(byte[] fullJpeg, int fullWidth, int fullHeight, int x, int y, int x2, int y2, int maxEdge = 1600)
        {
            if (maxEdge < 1) throw new ArgumentException("maxEdge 必须大于 0。", "maxEdge");
            if (fullJpeg == null || fullJpeg.Length == 0) throw new ArgumentException("完整截图为空。", "fullJpeg");
            if (fullWidth <= 0) throw new ArgumentException("截图宽度必须大于 0。", "fullWidth");
            if (fullHeight <= 0) throw new ArgumentException("截图高度必须大于 0。", "fullHeight");

            int left = ClampCoordinate(x), right = ClampCoordinate(x2);
            int top = ClampCoordinate(y), bottom = ClampCoordinate(y2);
            if (left > right) { int swap = left; left = right; right = swap; }
            if (top > bottom) { int swap = top; top = bottom; bottom = swap; }
            if (left == right || top == bottom)
                throw new ArgumentException("放大区域无效：坐标需在 0..1000 内，且 x 小于 x2、y 小于 y2。");

            int px0 = PixelBound(fullWidth, left), px1 = PixelBound(fullWidth, right);
            int py0 = PixelBound(fullHeight, top), py1 = PixelBound(fullHeight, bottom);
            // A valid normalized region can still collapse to zero source pixels
            // on a very small frame. Keep at least one pixel; expansion below
            // then grows it to the minimum crop.
            if (px1 <= px0) { if (px0 >= fullWidth) px0 = fullWidth - 1; px1 = px0 + 1; }
            if (py1 <= py0) { if (py0 >= fullHeight) py0 = fullHeight - 1; py1 = py0 + 1; }

            // Without some context around it a tiny region cannot be recognized.
            // Grow around its center, then slide the box back inside the frame;
            // never exceed the original image, even on small screens.
            int minWidth = Math.Min(MinCropWidth, fullWidth);
            int minHeight = Math.Min(MinCropHeight, fullHeight);
            if (px1 - px0 < minWidth) Expand(ref px0, ref px1, minWidth, fullWidth);
            if (py1 - py0 < minHeight) Expand(ref py0, ref py1, minHeight, fullHeight);

            int cropWidth = px1 - px0, cropHeight = py1 - py0;
            int edge = Math.Min(maxEdge, OutputEdgeCeiling);
            // Upscale towards maxEdge, but never more than 3x: beyond that it is
            // only blur. If the crop is already larger than maxEdge, shrink it.
            double zoom = Math.Min(MaxZoom, edge / (double)Math.Max(cropWidth, cropHeight));
            int outWidth = Math.Max(1, (int)Math.Round(cropWidth * zoom, MidpointRounding.AwayFromZero));
            int outHeight = Math.Max(1, (int)Math.Round(cropHeight * zoom, MidpointRounding.AwayFromZero));
            if (outWidth > edge) outWidth = edge;
            if (outHeight > edge) outHeight = edge;

            byte[] jpeg;
            using (var stream = new MemoryStream(fullJpeg))
            using (var source = Decode(stream, fullWidth, fullHeight))
            using (var output = new Bitmap(outWidth, outHeight, PixelFormat.Format24bppRgb))
            {
                using (var graphics = Graphics.FromImage(output))
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.Half;
                    graphics.CompositingQuality = CompositingQuality.HighQuality;
                    graphics.DrawImage(source, new Rectangle(0, 0, outWidth, outHeight),
                        new Rectangle(px0, py0, cropWidth, cropHeight), GraphicsUnit.Pixel);
                }
                jpeg = EncodeJpeg(output, JpegQuality);
            }
            if (jpeg == null || jpeg.Length == 0) throw new InvalidOperationException("放大截图编码失败。");

            return new ZoomView {
                Jpeg = jpeg,
                SourceWidth = fullWidth,
                SourceHeight = fullHeight,
                X0 = px0 * 1000.0 / fullWidth,
                Y0 = py0 * 1000.0 / fullHeight,
                X1 = px1 * 1000.0 / fullWidth,
                Y1 = py1 * 1000.0 / fullHeight,
                Whole = false
            };
        }

        // Cuts a zoomed context window centered on a missed click point (normX, normY in 0..1000)
        // and draws a clear red ring + white halo + 4 radial pointers leaving the center pixel
        // unobstructed (ported from SayHand v0.2.0 crops.rs::pressed).
        internal static ZoomView PressedCrop(byte[] fullJpeg, int fullWidth, int fullHeight, int normX, int normY, int maxEdge = 960)
        {
            if (fullJpeg == null || fullJpeg.Length == 0 || fullWidth <= 0 || fullHeight <= 0) return null;
            int cx = PixelBound(fullWidth, ClampCoordinate(normX));
            int cy = PixelBound(fullHeight, ClampCoordinate(normY));
            int cropW = Math.Min(fullWidth, Math.Max(MinCropWidth, Math.Min(480, (int)Math.Round(fullWidth * 0.36))));
            int cropH = Math.Min(fullHeight, Math.Max(MinCropHeight, Math.Min(320, (int)Math.Round(fullHeight * 0.36))));
            int px0 = Math.Max(0, Math.Min(fullWidth - cropW, cx - cropW / 2));
            int py0 = Math.Max(0, Math.Min(fullHeight - cropH, cy - cropH / 2));
            int px1 = px0 + cropW, py1 = py0 + cropH;

            double zoom = Math.Min(2.5, Math.Min(maxEdge, OutputEdgeCeiling) / (double)Math.Max(cropW, cropH));
            int outW = Math.Max(1, (int)Math.Round(cropW * zoom, MidpointRounding.AwayFromZero));
            int outH = Math.Max(1, (int)Math.Round(cropH * zoom, MidpointRounding.AwayFromZero));

            byte[] jpeg;
            using (var stream = new MemoryStream(fullJpeg))
            using (var source = Decode(stream, fullWidth, fullHeight))
            using (var output = new Bitmap(outW, outH, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(output))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawImage(source, new Rectangle(0, 0, outW, outH),
                        new Rectangle(px0, py0, cropW, cropH), GraphicsUnit.Pixel);

                    float rx = (float)((cx - px0 + 0.5) * outW / (double)cropW);
                    float ry = (float)((cy - py0 + 0.5) * outH / (double)cropH);
                    float radius = Math.Max(14f, Math.Min(24f, Math.Min(outW, outH) * 0.055f));
                    float tick = radius * 0.65f;
                    using (var whitePen = new Pen(Color.White, 5f))
                    using (var redPen = new Pen(Color.FromArgb(230, 20, 20), 2.5f))
                    {
                        g.DrawEllipse(whitePen, rx - radius, ry - radius, radius * 2f, radius * 2f);
                        g.DrawLine(whitePen, rx - radius - tick, ry, rx - radius, ry);
                        g.DrawLine(whitePen, rx + radius, ry, rx + radius + tick, ry);
                        g.DrawLine(whitePen, rx, ry - radius - tick, rx, ry - radius);
                        g.DrawLine(whitePen, rx, ry + radius, rx, ry + radius + tick);

                        g.DrawEllipse(redPen, rx - radius, ry - radius, radius * 2f, radius * 2f);
                        g.DrawLine(redPen, rx - radius - tick, ry, rx - radius, ry);
                        g.DrawLine(redPen, rx + radius, ry, rx + radius + tick, ry);
                        g.DrawLine(redPen, rx, ry - radius - tick, rx, ry - radius);
                        g.DrawLine(redPen, rx, ry + radius, rx, ry + radius + tick);
                    }
                }
                jpeg = EncodeJpeg(output, JpegQuality);
            }
            if (jpeg == null || jpeg.Length == 0) return null;
            int clampedX = ClampCoordinate(normX), clampedY = ClampCoordinate(normY);
            return new ZoomView {
                Jpeg = jpeg,
                SourceWidth = fullWidth,
                SourceHeight = fullHeight,
                X0 = px0 * 1000.0 / fullWidth,
                Y0 = py0 * 1000.0 / fullHeight,
                X1 = px1 * 1000.0 / fullWidth,
                Y1 = py1 * 1000.0 / fullHeight,
                Whole = false,
                Label = "【上次点击局部放大】红圈正中心是你刚才点击的位置 (" + clampedX + "," + clampedY + ")，未检测到预期界面变化。请看清落点是否偏移再修正坐标或改用键盘/其他入口（输出坐标仍按完整当前屏幕 0..1000）。"
            };
        }

        // Cuts a clean unmarked neighborhood around (normX, normY) for small-target SecondLook
        // verification (ported from SayHand v0.2.0 crops.rs::near).
        internal static ZoomView NearCrop(byte[] fullJpeg, int fullWidth, int fullHeight, int normX, int normY, int maxEdge = 960)
        {
            if (fullJpeg == null || fullJpeg.Length == 0 || fullWidth <= 0 || fullHeight <= 0) return null;
            int cx = PixelBound(fullWidth, ClampCoordinate(normX));
            int cy = PixelBound(fullHeight, ClampCoordinate(normY));
            int cropW = Math.Min(fullWidth, Math.Max(MinCropWidth, Math.Min(480, (int)Math.Round(fullWidth * 0.34))));
            int cropH = Math.Min(fullHeight, Math.Max(MinCropHeight, Math.Min(270, (int)Math.Round(fullHeight * 0.32))));
            int px0 = Math.Max(0, Math.Min(fullWidth - cropW, cx - cropW / 2));
            int py0 = Math.Max(0, Math.Min(fullHeight - cropH, cy - cropH / 2));
            int px1 = px0 + cropW, py1 = py0 + cropH;

            double zoom = Math.Min(2.0, Math.Min(maxEdge, OutputEdgeCeiling) / (double)Math.Max(cropW, cropH));
            int outW = Math.Max(1, (int)Math.Round(cropW * zoom, MidpointRounding.AwayFromZero));
            int outH = Math.Max(1, (int)Math.Round(cropH * zoom, MidpointRounding.AwayFromZero));

            byte[] jpeg;
            using (var stream = new MemoryStream(fullJpeg))
            using (var source = Decode(stream, fullWidth, fullHeight))
            using (var output = new Bitmap(outW, outH, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(output))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(source, new Rectangle(0, 0, outW, outH),
                        new Rectangle(px0, py0, cropW, cropH), GraphicsUnit.Pixel);
                }
                jpeg = EncodeJpeg(output, JpegQuality);
            }
            if (jpeg == null || jpeg.Length == 0) return null;
            return new ZoomView {
                Jpeg = jpeg,
                SourceWidth = fullWidth,
                SourceHeight = fullHeight,
                X0 = px0 * 1000.0 / fullWidth,
                Y0 = py0 * 1000.0 / fullHeight,
                X1 = px1 * 1000.0 / fullWidth,
                Y1 = py1 * 1000.0 / fullHeight,
                Whole = false
            };
        }

        internal static Point MapPointBack(int localX, int localY, ZoomView view)
        {
            if (view == null || view.Whole || !UsableRegion(view))
                return new Point(ClampCoordinate(localX), ClampCoordinate(localY));
            return new Point(
                MapCoordinate(ClampCoordinate(localX), view.X0, view.X1),
                MapCoordinate(ClampCoordinate(localY), view.Y0, view.Y1));
        }

        // The whole frame again after a look_closer round. The original JPEG bytes
        // are kept as-is (no re-encode); readability and dimensions are checked.
        internal static ZoomView Whole(byte[] fullJpeg, int fullWidth, int fullHeight)
        {
            if (fullJpeg == null || fullJpeg.Length == 0) throw new ArgumentException("完整截图为空。", "fullJpeg");
            if (fullWidth <= 0) throw new ArgumentException("截图宽度必须大于 0。", "fullWidth");
            if (fullHeight <= 0) throw new ArgumentException("截图高度必须大于 0。", "fullHeight");
            using (var stream = new MemoryStream(fullJpeg))
            using (var image = Decode(stream, fullWidth, fullHeight)) { }
            return new ZoomView {
                Jpeg = fullJpeg,
                SourceWidth = fullWidth,
                SourceHeight = fullHeight,
                X0 = 0, Y0 = 0, X1 = 1000, Y1 = 1000,
                Whole = true
            };
        }

        // Translate an action answered on an enlarged view from that view's own
        // 0..1000 grid back to the full frame's 0..1000 grid. Call it once per
        // action. Move/click family, scroll, drag, and guide marks are mapped;
        // type/search only when the model also chose a point. click_element, done,
        // ask, wait, open_app, open_url, key, close and unknown kinds are never
        // touched. Null actions/views, whole views and malformed view regions are
        // returned unchanged. The same instance is returned after in-place edits.
        internal static AgentAction MapActionBack(AgentAction action, ZoomView view)
        {
            if (action == null || view == null || view.Whole || !UsableRegion(view)) return action;
            string kind = (action.Kind ?? "").Trim().ToLowerInvariant();
            switch (kind)
            {
                case "move": case "click": case "double_click": case "right_click":
                case "scroll": case "drag": case "point": case "box": case "arrow":
                    action.X = MapCoordinate(action.X, view.X0, view.X1);
                    action.Y = MapCoordinate(action.Y, view.Y0, view.Y1);
                    if (kind == "drag" || kind == "box" || kind == "arrow")
                    {
                        action.X2 = MapCoordinate(action.X2, view.X0, view.X1);
                        action.Y2 = MapCoordinate(action.Y2, view.Y0, view.Y1);
                    }
                    break;
                case "type": case "search":
                    if (action.HasPoint)
                    {
                        action.X = MapCoordinate(action.X, view.X0, view.X1);
                        action.Y = MapCoordinate(action.Y, view.Y0, view.Y1);
                    }
                    break;
            }
            return action;
        }

        private static int ClampCoordinate(int value)
        {
            if (value < 0) return 0;
            if (value > 1000) return 1000;
            return value;
        }

        private static int PixelBound(int extent, int coordinate)
        {
            int value = (int)Math.Round(extent * (coordinate / 1000.0), MidpointRounding.AwayFromZero);
            if (value < 0) return 0;
            if (value > extent) return extent;
            return value;
        }

        private static void Expand(ref int start, ref int end, int minimum, int limit)
        {
            if (end - start >= minimum) return;
            int first = (start + end) / 2 - minimum / 2;
            if (first < 0) first = 0;
            if (first > limit - minimum) first = limit - minimum;
            start = first;
            end = first + minimum;
        }

        private static Bitmap Decode(Stream stream, int width, int height)
        {
            Bitmap image;
            try { image = new Bitmap(stream); }
            catch (Exception error)
            {
                // GDI+ reports corrupt or non-image data with several exception
                // types (often OutOfMemoryException). Present one clear contract.
                if (error is ArgumentException || error is OutOfMemoryException || error is ExternalException ||
                    error is IOException || error is NotSupportedException)
                    throw new ArgumentException("无法解码完整截图 JPEG。", "fullJpeg", error);
                throw;
            }
            if (image.Width != width || image.Height != height)
            {
                int actualWidth = image.Width, actualHeight = image.Height;
                image.Dispose();
                throw new ArgumentException("fullWidth/fullHeight 与截图实际尺寸 " + actualWidth + "x" + actualHeight + " 不一致。", "fullWidth");
            }
            return image;
        }

        private static byte[] EncodeJpeg(Bitmap bitmap, long quality)
        {
            using (var stream = new MemoryStream())
            {
                ImageCodecInfo codec = null;
                foreach (ImageCodecInfo candidate in ImageCodecInfo.GetImageEncoders())
                    if (candidate.FormatID == ImageFormat.Jpeg.Guid) { codec = candidate; break; }
                if (codec != null)
                {
                    using (var parameters = new EncoderParameters(1))
                    {
                        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                        bitmap.Save(stream, codec, parameters);
                    }
                }
                else bitmap.Save(stream, ImageFormat.Jpeg);
                return stream.ToArray();
            }
        }

        private static bool UsableRegion(ZoomView view)
        {
            return Finite(view.X0) && Finite(view.Y0) && Finite(view.X1) && Finite(view.Y1) &&
                view.X0 >= 0 && view.Y0 >= 0 && view.X1 <= 1000 && view.Y1 <= 1000 &&
                view.X0 < view.X1 && view.Y0 < view.Y1;
        }

        private static bool Finite(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value);
        }

        // Map on the view's continuous grid, then round and clamp only the result.
        private static int MapCoordinate(int value, double from, double to)
        {
            double mapped = from + (value / 1000.0) * (to - from);
            if (mapped <= 0) return 0;
            if (mapped >= 1000) return 1000;
            return (int)Math.Round(mapped, MidpointRounding.AwayFromZero);
        }
    }
}
