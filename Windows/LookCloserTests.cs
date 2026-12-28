using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace KoePilot.Windows
{
    // Synthetic images in memory only: these tests never capture the desktop and
    // never write files. Run through LookCloserTests.Run().
    internal static class LookCloserTests
    {
        private static readonly Color Red = Color.FromArgb(220, 40, 40);
        private static readonly Color Green = Color.FromArgb(40, 170, 70);
        private static readonly Color Blue = Color.FromArgb(40, 70, 220);
        private static readonly Color Yellow = Color.FromArgb(240, 210, 40);
        private static readonly Color White = Color.White;
        private static readonly Color[] Palette = { Red, Green, Blue, Yellow, White };

        internal static void Run()
        {
            byte[] fullJpeg = MakeQuadrants(800, 600, true, 95L);
            Check(fullJpeg.Length > 0 && fullJpeg[0] == 0xFF && fullJpeg[1] == 0xD8, "fixture is a JPEG");

            WholeView(fullJpeg);
            CropView(fullJpeg);
            MinimumExpansion(fullJpeg);
            EdgeExpansionAndClamping(fullJpeg);
            ScalingLimits(fullJpeg);
            InvalidInput(fullJpeg);
            Mapping(fullJpeg);
        }

        private static void WholeView(byte[] fullJpeg)
        {
            ZoomView whole = LookCloser.Whole(fullJpeg, 800, 600);
            Check(whole.Whole, "whole flag");
            Check(whole.SourceWidth == 800 && whole.SourceHeight == 600, "whole source size");
            Region(whole, 0, 0, 1000, 1000, "whole region");
            Check(ReferenceEquals(whole.Jpeg, fullJpeg), "whole keeps the original JPEG bytes");
            using (Bitmap image = Decode(whole.Jpeg))
                Check(image.Width == 800 && image.Height == 600, "whole JPEG size");
        }

        private static void CropView(byte[] fullJpeg)
        {
            // 250..750 covers the four quadrants, the white center marker, and
            // maps to pixels 200..600 x 150..450 of the 800x600 fixture.
            ZoomView crop = LookCloser.Crop(fullJpeg, 800, 600, 250, 250, 750, 750);
            Check(!crop.Whole, "crop flag");
            Check(crop.SourceWidth == 800 && crop.SourceHeight == 600, "crop source size");
            Region(crop, 250, 250, 750, 750, "crop region");
            Check(crop.Jpeg != null && crop.Jpeg.Length > 0 && !ReferenceEquals(crop.Jpeg, fullJpeg), "crop has its own JPEG");
            using (Bitmap image = Decode(crop.Jpeg))
            {
                Check(image.Width == 1200 && image.Height == 900, "crop is enlarged 3x");
                Expect(image, 150, 112, Red, "crop top-left quadrant");
                Expect(image, 1050, 112, Green, "crop top-right quadrant");
                Expect(image, 150, 787, Blue, "crop bottom-left quadrant");
                Expect(image, 1050, 787, Yellow, "crop bottom-right quadrant");
                Expect(image, 600, 450, White, "crop center marker");
            }

            // Reversed corners describe the same box once put in order.
            ZoomView reversed = LookCloser.Crop(fullJpeg, 800, 600, 750, 750, 250, 250);
            Check(!reversed.Whole, "reversed crop flag");
            Region(reversed, 250, 250, 750, 750, "reversed crop region");
            using (Bitmap image = Decode(reversed.Jpeg))
                Check(image.Width == 1200 && image.Height == 900, "reversed crop size");
        }

        private static void MinimumExpansion(byte[] fullJpeg)
        {
            // 500..510 is only 8x6 source pixels. It grows to 160x120 around its
            // center (pixel 404,303) -> normalized 405..605 on both axes.
            ZoomView tiny = LookCloser.Crop(fullJpeg, 800, 600, 500, 500, 510, 510);
            Check(!tiny.Whole, "tiny crop flag");
            Region(tiny, 405, 405, 605, 605, "tiny crop expansion");
            using (Bitmap image = Decode(tiny.Jpeg))
            {
                Check(image.Width == 480 && image.Height == 360, "tiny crop is capped at 3x (160x120 -> 480x360)");
                Expect(image, 30, 30, Red, "tiny crop top-left");
                Expect(image, 450, 30, Green, "tiny crop top-right");
                Expect(image, 30, 330, Blue, "tiny crop bottom-left");
                Expect(image, 450, 330, Yellow, "tiny crop bottom-right");
                Expect(image, 240, 180, White, "tiny crop center marker");
            }

            // At the top-left edge the box cannot grow left/up, so it shifts
            // right/down to pixels 0..160 x 0..120 -> normalized 0..200 x 0..200.
            ZoomView topLeft = LookCloser.Crop(fullJpeg, 800, 600, 0, 0, 10, 10);
            Region(topLeft, 0, 0, 200, 200, "top-left edge expansion");
            using (Bitmap image = Decode(topLeft.Jpeg))
            {
                Check(image.Width == 480 && image.Height == 360, "top-left crop size");
                Expect(image, 240, 180, Red, "top-left crop stays inside the frame");
            }

            // At the bottom-right edge the 160x120 box ends exactly at 800x600.
            ZoomView bottomRight = LookCloser.Crop(fullJpeg, 800, 600, 990, 990, 1000, 1000);
            Region(bottomRight, 800, 800, 1000, 1000, "bottom-right edge expansion");
            using (Bitmap image = Decode(bottomRight.Jpeg))
            {
                Check(image.Width == 480 && image.Height == 360, "bottom-right crop size");
                Expect(image, 240, 180, Yellow, "bottom-right crop stays inside the frame");
            }

            // A frame smaller than the minimum box is never padded or enlarged
            // outside the source: the crop is the entire 120x100 frame.
            byte[] smallJpeg = MakeQuadrants(120, 100, false, 95L);
            ZoomView small = LookCloser.Crop(smallJpeg, 120, 100, 100, 100, 200, 200);
            Region(small, 0, 0, 1000, 1000, "small frame expansion");
            using (Bitmap image = Decode(small.Jpeg))
            {
                Check(image.Width == 360 && image.Height == 300, "small frame is capped at 3x");
                Expect(image, 90, 75, Red, "small frame top-left");
                Expect(image, 270, 75, Green, "small frame top-right");
                Expect(image, 90, 225, Blue, "small frame bottom-left");
                Expect(image, 270, 225, Yellow, "small frame bottom-right");
            }
        }

        private static void EdgeExpansionAndClamping(byte[] fullJpeg)
        {
            // Coordinates beyond 1000 are clamped, then the 80x60 pixel box is
            // expanded to 160x120 and slid back to the corner: 640..800 x 480..600.
            ZoomView clamped = LookCloser.Crop(fullJpeg, 800, 600, 900, 900, 1500, 1500);
            Region(clamped, 800, 800, 1000, 1000, "clamped bottom-right expansion");
            using (Bitmap image = Decode(clamped.Jpeg))
            {
                Check(image.Width == 480 && image.Height == 360, "clamped crop size");
                Expect(image, 240, 180, Yellow, "clamped crop stays inside the frame");
            }

            // Negative coordinates are clamped to the frame's top-left.
            ZoomView negative = LookCloser.Crop(fullJpeg, 800, 600, -100, -100, 200, 200);
            Region(negative, 0, 0, 200, 200, "negative coordinates clamped");
            using (Bitmap image = Decode(negative.Jpeg))
            {
                Check(image.Width == 480 && image.Height == 360, "negative crop size");
                Expect(image, 240, 180, Red, "negative crop content");
            }
        }

        private static void ScalingLimits(byte[] fullJpeg)
        {
            // maxEdge caps the longest side; a smaller cap shrinks the crop.
            ZoomView smallEdge = LookCloser.Crop(fullJpeg, 800, 600, 250, 250, 750, 750, 240);
            Region(smallEdge, 250, 250, 750, 750, "small maxEdge region");
            using (Bitmap image = Decode(smallEdge.Jpeg))
            {
                Check(image.Width == 240 && image.Height == 180, "maxEdge=240 caps the longest side");
                Expect(image, 30, 22, Red, "downscaled top-left");
                Expect(image, 210, 22, Green, "downscaled top-right");
                Expect(image, 30, 157, Blue, "downscaled bottom-left");
                Expect(image, 210, 157, Yellow, "downscaled bottom-right");
            }

            // A huge maxEdge still cannot push a crop beyond 3x source pixels.
            ZoomView hugeEdge = LookCloser.Crop(fullJpeg, 800, 600, 250, 250, 750, 750, 10000);
            using (Bitmap image = Decode(hugeEdge.Jpeg))
                Check(image.Width == 1200 && image.Height == 900, "maxEdge=10000 still capped at 3x");
            ZoomView hugeTiny = LookCloser.Crop(fullJpeg, 800, 600, 500, 500, 510, 510, 10000);
            using (Bitmap image = Decode(hugeTiny.Jpeg))
                Check(image.Width == 480 && image.Height == 360, "tiny crop still capped at 3x for huge maxEdge");

            // A region covering the whole frame is enlarged only up to maxEdge.
            ZoomView wholeFrame = LookCloser.Crop(fullJpeg, 800, 600, 0, 0, 1000, 1000);
            Check(!wholeFrame.Whole, "full-frame crop is not a Whole view");
            Region(wholeFrame, 0, 0, 1000, 1000, "full-frame crop region");
            using (Bitmap image = Decode(wholeFrame.Jpeg))
            {
                Check(image.Width == 1600 && image.Height == 1200, "full-frame crop fits maxEdge=1600");
                Expect(image, 200, 150, Red, "full-frame crop top-left");
                Expect(image, 1400, 150, Green, "full-frame crop top-right");
                Expect(image, 200, 1050, Blue, "full-frame crop bottom-left");
                Expect(image, 1400, 1050, Yellow, "full-frame crop bottom-right");
                Expect(image, 800, 600, White, "full-frame crop center marker");
            }
        }

        private static void InvalidInput(byte[] fullJpeg)
        {
            Reject(delegate { LookCloser.Crop(null, 800, 600, 0, 0, 1000, 1000); }, "null JPEG");
            Reject(delegate { LookCloser.Crop(new byte[0], 800, 600, 0, 0, 1000, 1000); }, "empty JPEG");
            Reject(delegate { LookCloser.Crop(new byte[] { 1, 2, 3, 4, 5, 6 }, 800, 600, 0, 0, 1000, 1000); }, "non-JPEG bytes");
            Reject(delegate { LookCloser.Crop(fullJpeg, 0, 600, 0, 0, 1000, 1000); }, "zero width");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 0, 0, 0, 1000, 1000); }, "zero height");
            Reject(delegate { LookCloser.Crop(fullJpeg, 801, 600, 0, 0, 1000, 1000); }, "width does not match JPEG");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 601, 0, 0, 1000, 1000); }, "height does not match JPEG");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, 0, 0, 1000, 1000, 0); }, "zero maxEdge");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, 0, 0, 1000, 1000, -10); }, "negative maxEdge");

            // Degenerate boxes are rejected, even when only clamping makes them
            // degenerate or when both axes are out of range.
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, 100, 100, 100, 200); }, "zero-width box");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, 100, 100, 200, 100); }, "zero-height box");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, -100, -100, -50, -50); }, "box clamped away at top-left");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, 1500, 1500, 1600, 1600); }, "box clamped away at bottom-right");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, 0, 500, 1000, 500); }, "zero-height after clamping");
            Reject(delegate { LookCloser.Crop(fullJpeg, 800, 600, 1200, 0, 1300, 1000); }, "zero-width after clamping");

            Reject(delegate { LookCloser.Whole(null, 800, 600); }, "whole null JPEG");
            Reject(delegate { LookCloser.Whole(new byte[0], 800, 600); }, "whole empty JPEG");
            Reject(delegate { LookCloser.Whole(new byte[] { 1, 2, 3, 4, 5, 6 }, 800, 600); }, "whole non-JPEG bytes");
            Reject(delegate { LookCloser.Whole(fullJpeg, 0, 600); }, "whole zero width");
            Reject(delegate { LookCloser.Whole(fullJpeg, 800, 0); }, "whole zero height");
            Reject(delegate { LookCloser.Whole(fullJpeg, 799, 600); }, "whole width does not match JPEG");
            Reject(delegate { LookCloser.Whole(fullJpeg, 800, 599); }, "whole height does not match JPEG");
        }

        private static void Mapping(byte[] fullJpeg)
        {
            // A generic non-whole region: x 200..600, y 100..500.
            var view = new ZoomView { X0 = 200, Y0 = 100, X1 = 600, Y1 = 500, SourceWidth = 800, SourceHeight = 600 };

            var click = new AgentAction { Kind = "click", X = 250, Y = 750 };
            Map(click, view);
            Check(click.X == 300 && click.Y == 400, "click quarter point maps back");

            click = new AgentAction { Kind = "click", X = 0, Y = 0 };
            Map(click, view);
            Check(click.X == 200 && click.Y == 100, "click top-left corner maps back");

            click = new AgentAction { Kind = "click", X = 1000, Y = 1000 };
            Map(click, view);
            Check(click.X == 600 && click.Y == 500, "click bottom-right corner maps back");

            click = new AgentAction { Kind = "click", X = 333, Y = 334 };
            Map(click, view);
            Check(click.X == 333 && click.Y == 234, "mapped coordinates round to nearest");

            // Every one-point action kind gets X and Y remapped; other fields stay.
            foreach (string kind in new[] { "move", "click", "double_click", "right_click" })
            {
                var action = new AgentAction { Kind = kind, X = 250, Y = 750, Label = "目标" };
                Map(action, view);
                Check(action.X == 300 && action.Y == 400, kind + " X/Y mapped");
                Check(action.Label == "目标", kind + " label preserved");
            }
            var scroll = new AgentAction { Kind = "scroll", X = 250, Y = 750, Delta = -3 };
            Map(scroll, view);
            Check(scroll.X == 300 && scroll.Y == 400 && scroll.Delta == -3, "scroll X/Y mapped, delta preserved");

            // Two-point actions remap both ends and keep their semantic fields.
            var drag = new AgentAction { Kind = "drag", X = 250, Y = 750, X2 = 750, Y2 = 250 };
            Map(drag, view);
            Check(drag.X == 300 && drag.Y == 400 && drag.X2 == 500 && drag.Y2 == 200, "drag remaps both endpoints");

            var typeAction = new AgentAction {
                Kind = "type", Text = "今日要点", X = 250, Y = 750, HasPoint = true, ClearFirst = true, PressEnter = true
            };
            Map(typeAction, view);
            Check(typeAction.X == 300 && typeAction.Y == 400 && typeAction.Text == "今日要点" &&
                typeAction.HasPoint && typeAction.ClearFirst && typeAction.PressEnter,
                "type with point remaps X/Y and keeps text/options");

            var search = new AgentAction { Kind = "search", Text = "死亡笔记", Scope = "page", X = 250, Y = 750, HasPoint = true };
            Map(search, view);
            Check(search.X == 300 && search.Y == 400 && search.Text == "死亡笔记" && search.Scope == "page" && search.HasPoint,
                "search with point remaps X/Y and keeps text/scope");

            // Guide annotations answered inside the enlarged view come back too.
            var point = new AgentAction { Kind = "point", X = 250, Y = 750, Label = "设置" };
            Map(point, view);
            Check(point.X == 300 && point.Y == 400, "guide point remaps");
            var box = new AgentAction { Kind = "box", X = 250, Y = 750, X2 = 750, Y2 = 250 };
            Map(box, view);
            Check(box.X == 300 && box.Y == 400 && box.X2 == 500 && box.Y2 == 200, "guide box remaps");
            var arrow = new AgentAction { Kind = "arrow", X = 250, Y = 750, X2 = 750, Y2 = 250 };
            Map(arrow, view);
            Check(arrow.X == 300 && arrow.Y == 400 && arrow.X2 == 500 && arrow.Y2 == 200, "guide arrow remaps");

            // Only a chosen point counts for type/search: no flag, no remap.
            var typeNoPoint = new AgentAction { Kind = "type", Text = "abc", X = 250, Y = 750 };
            Map(typeNoPoint, view);
            Check(typeNoPoint.X == 250 && typeNoPoint.Y == 750, "type without a point is not remapped");
            var searchNoPoint = new AgentAction { Kind = "search", Text = "q", Scope = "web", X = 250, Y = 750 };
            Map(searchNoPoint, view);
            Check(searchNoPoint.X == 250 && searchNoPoint.Y == 750, "search without a point is not remapped");

            // Actions that do not use screen coordinates stay exactly as parsed.
            foreach (string kind in new[] { "click_element", "done", "ask", "wait", "open_app", "open_url", "key", "close" })
            {
                var action = new AgentAction {
                    Kind = kind, X = 111, Y = 222, X2 = 333, Y2 = 444, HasPoint = true,
                    Text = "记事本", Key = "enter", ElementId = 7, Delta = 2, Label = "不动"
                };
                Map(action, view);
                Check(action.X == 111 && action.Y == 222 && action.X2 == 333 && action.Y2 == 444 &&
                    action.HasPoint && action.Text == "记事本" && action.Key == "enter" &&
                    action.ElementId == 7 && action.Delta == 2 && action.Label == "不动", kind + " is left untouched");
            }
            var unknown = new AgentAction { Kind = "something_new", X = 250, Y = 750, X2 = 750, Y2 = 250 };
            Map(unknown, view);
            Check(unknown.X == 250 && unknown.Y == 750 && unknown.X2 == 750 && unknown.Y2 == 250, "unknown kind is not remapped");

            // Mapping clamps only the result, so far outside points reach the border.
            var outside = new AgentAction { Kind = "click", X = 3000, Y = 3000 };
            Map(outside, view);
            Check(outside.X == 1000 && outside.Y == 1000, "mapped point clamps at 1000");
            outside = new AgentAction { Kind = "click", X = -3000, Y = -3000 };
            Map(outside, view);
            Check(outside.X == 0 && outside.Y == 0, "mapped point clamps at 0");
            var outsideDrag = new AgentAction { Kind = "drag", X = 3000, Y = -3000, X2 = -3000, Y2 = 3000 };
            Map(outsideDrag, view);
            Check(outsideDrag.X == 1000 && outsideDrag.Y == 0 && outsideDrag.X2 == 0 && outsideDrag.Y2 == 1000,
                "drag endpoints clamp after mapping");

            // Null action, null view, whole view: never change anything.
            Check(LookCloser.MapActionBack(null, view) == null, "null action is ignored");
            var untouched = new AgentAction { Kind = "click", X = 250, Y = 750 };
            Check(ReferenceEquals(LookCloser.MapActionBack(untouched, null), untouched) && untouched.X == 250 && untouched.Y == 750,
                "null view leaves the action unchanged");
            var whole = LookCloser.Whole(fullJpeg, 800, 600);
            var wholeDrag = new AgentAction { Kind = "drag", X = 0, Y = 0, X2 = 1000, Y2 = 1000 };
            Map(wholeDrag, whole);
            Check(wholeDrag.X == 0 && wholeDrag.Y == 0 && wholeDrag.X2 == 1000 && wholeDrag.Y2 == 1000,
                "whole view leaves action unchanged");
            var markedWhole = new ZoomView { Whole = true, X0 = 200, Y0 = 100, X1 = 600, Y1 = 500 };
            var wholeUntouched = new AgentAction { Kind = "click", X = 250, Y = 750 };
            Map(wholeUntouched, markedWhole);
            Check(wholeUntouched.X == 250 && wholeUntouched.Y == 750, "Whole=true short-circuits even with a region");

            // A malformed region must not turn into garbage coordinates.
            ZoomView[] badViews = {
                new ZoomView(),
                new ZoomView { X0 = 600, Y0 = 100, X1 = 200, Y1 = 500 },
                new ZoomView { X0 = 200, Y0 = 100, X1 = 1001, Y1 = 500 },
                new ZoomView { X0 = double.NaN, Y0 = 100, X1 = 600, Y1 = 500 },
                new ZoomView { X0 = 200, Y0 = 100, X1 = double.PositiveInfinity, Y1 = 500 }
            };
            foreach (ZoomView bad in badViews)
            {
                var badAction = new AgentAction { Kind = "click", X = 250, Y = 750 };
                Map(badAction, bad);
                Check(badAction.X == 250 && badAction.Y == 750, "malformed view region is ignored");
            }

            // End to end on the real crop: a point taken from the enlarged JPEG
            // lands on the same colored block in the full frame.
            ZoomView crop = LookCloser.Crop(fullJpeg, 800, 600, 250, 250, 750, 750);
            var corner = new AgentAction { Kind = "click", X = 0, Y = 0 };
            Map(corner, crop);
            Check(corner.X == 250 && corner.Y == 250, "real crop top-left maps to the requested region corner");
            corner = new AgentAction { Kind = "click", X = 1000, Y = 1000 };
            Map(corner, crop);
            Check(corner.X == 750 && corner.Y == 750, "real crop bottom-right maps to the requested region corner");
            var middle = new AgentAction { Kind = "click", X = 500, Y = 500 };
            Map(middle, crop);
            Check(middle.X == 500 && middle.Y == 500, "real crop center maps to the screen center");

            var tapped = new AgentAction { Kind = "click", X = 875, Y = 874 };
            Map(tapped, crop);
            Check(tapped.X == 688 && tapped.Y == 687, "real crop point maps back to the full frame");
            using (Bitmap fullImage = Decode(fullJpeg))
            {
                int sourceX = (int)Math.Round(tapped.X / 1000.0 * 800.0, MidpointRounding.AwayFromZero);
                int sourceY = (int)Math.Round(tapped.Y / 1000.0 * 600.0, MidpointRounding.AwayFromZero);
                Expect(fullImage, sourceX, sourceY, Yellow, "mapped click lands on the yellow block in the full frame");
            }

            // The expanded tiny crop is centered on the marker; its visual center
            // maps back onto the marker's center, not onto the requested corner.
            ZoomView tiny = LookCloser.Crop(fullJpeg, 800, 600, 500, 500, 510, 510);
            var tinyCenter = new AgentAction { Kind = "move", X = 500, Y = 500 };
            Map(tinyCenter, tiny);
            Check(tinyCenter.X == 505 && tinyCenter.Y == 505, "tiny view center maps to its expanded center");
        }

        private static AgentAction Map(AgentAction action, ZoomView view)
        {
            AgentAction result = LookCloser.MapActionBack(action, view);
            Check(ReferenceEquals(result, action), "MapActionBack returns the same action instance");
            return result;
        }

        private static void Region(ZoomView view, double x0, double y0, double x1, double y1, string name)
        {
            Near(view.X0, x0, name + " X0");
            Near(view.Y0, y0, name + " Y0");
            Near(view.X1, x1, name + " X1");
            Near(view.Y1, y1, name + " Y1");
        }

        private static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("LookCloser test failed: " + name);
        }

        private static void Near(double actual, double expected, string name)
        {
            if (Math.Abs(actual - expected) > 1e-6)
                throw new Exception("LookCloser test failed: " + name + " (expected " + expected + ", got " + actual + ")");
        }

        private static void Reject(Action test, string name)
        {
            try { test(); }
            catch (ArgumentException) { return; }
            throw new Exception("LookCloser accepted invalid input: " + name);
        }

        // 800x600 fixture: four 400x300 color quadrants plus a small white center
        // marker, so crop placement, expansion and mapping can all be checked.
        private static byte[] MakeQuadrants(int width, int height, bool marker, long quality)
        {
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(bitmap))
                {
                    int halfWidth = width / 2, halfHeight = height / 2;
                    using (var brush = new SolidBrush(Red)) g.FillRectangle(brush, 0, 0, halfWidth, halfHeight);
                    using (var brush = new SolidBrush(Green)) g.FillRectangle(brush, halfWidth, 0, width - halfWidth, halfHeight);
                    using (var brush = new SolidBrush(Blue)) g.FillRectangle(brush, 0, halfHeight, halfWidth, height - halfHeight);
                    using (var brush = new SolidBrush(Yellow)) g.FillRectangle(brush, halfWidth, halfHeight, width - halfWidth, height - halfHeight);
                    if (marker)
                    {
                        int side = Math.Max(8, Math.Min(width, height) / 10);
                        using (var brush = new SolidBrush(White))
                            g.FillRectangle(brush, width / 2 - side / 2, height / 2 - side / 2, side, side);
                    }
                }
                return EncodeJpeg(bitmap, quality);
            }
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

        // Clone through a stream so the returned bitmap owns its pixels and does
        // not depend on the MemoryStream staying alive.
        private static Bitmap Decode(byte[] jpeg)
        {
            using (var stream = new MemoryStream(jpeg))
            using (var loaded = new Bitmap(stream))
                return new Bitmap(loaded);
        }

        // Average a 5x5 patch (JPEG noise and resampling edges are not a concern)
        // and require it to clearly match the expected palette color.
        private static void Expect(Bitmap image, int x, int y, Color expected, string name)
        {
            Check(x >= 2 && y >= 2 && x < image.Width - 2 && y < image.Height - 2, name + " sample inside image");
            double r = 0, g = 0, b = 0;
            int count = 0;
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                {
                    Color pixel = image.GetPixel(x + dx, y + dy);
                    r += pixel.R; g += pixel.G; b += pixel.B; count++;
                }
            r /= count; g /= count; b /= count;
            double expectedDistance = Distance(r, g, b, expected);
            foreach (Color other in Palette)
            {
                if (other == expected) continue;
                if (Distance(r, g, b, other) <= expectedDistance + 600.0)
                    throw new Exception("LookCloser test failed: " + name + " at (" + x + "," + y + ") looks like " + other +
                        " instead of " + expected + " (rgb " + (int)r + "," + (int)g + "," + (int)b + ")");
            }
            if (expectedDistance > 60.0 * 60.0)
                throw new Exception("LookCloser test failed: " + name + " at (" + x + "," + y + ") is too far from " +
                    expected + " (rgb " + (int)r + "," + (int)g + "," + (int)b + ")");
        }

        private static double Distance(double r, double g, double b, Color color)
        {
            double dr = r - color.R, dg = g - color.G, db = b - color.B;
            return dr * dr + dg * dg + db * db;
        }
    }
}
