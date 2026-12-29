using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;

namespace KoePilot.Windows
{
    // Ported from macOS Wave 5 (8fee8fd) OutputTokenBudget & OutputTruncatedError:
    // decoupled fast/structured/thinking output budgets + bounded auto-escalation.
    internal sealed class OutputTruncatedException : Vision.InvalidStep
    {
        public readonly string Reason;
        public readonly int UsedBudget;
        public readonly string ReasoningText;
        public readonly string VisibleText;

        internal OutputTruncatedException(string reason, int usedBudget, string reasoningText = "", string visibleText = "")
            : base("模型输出因长度上限被截断（" + usedBudget + " tokens），准备扩大预算重试。")
        {
            Reason = reason ?? "length";
            UsedBudget = usedBudget;
            ReasoningText = reasoningText ?? "";
            VisibleText = visibleText ?? "";
        }
    }

    internal static class OutputTokenBudget
    {
        internal const int StandardFast = 1024;
        internal const int StructuredFast = 4096;
        internal const int ThinkingDefault = 4096;
        internal const int ThinkRescueDefault = 600;
        internal const int MaxEscalated = 8192;

        static readonly string[] StructuredContentHints = {
            "openpyxl", "pandas", "xlsx", ".csv", "excel", "电子表格", "搬到", "搬运",
            "导入表格", "导出表格", "生成表格", "批量写入", "写入表格", "整理成表",
            "python3", "写脚本", "生成脚本", "生成文件", "完整代码", "原封不动"
        };

        internal static bool IsStructuredContentInput(string input)
        {
            if (String.IsNullOrWhiteSpace(input)) return false;
            string lower = input.ToLowerInvariant();
            for (int i = 0; i < StructuredContentHints.Length; i++)
                if (lower.IndexOf(StructuredContentHints[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        internal static int Resolve(bool thinking, string input, int? overrideBudget = null)
        {
            if (overrideBudget.HasValue && overrideBudget.Value > 0)
                return Math.Min(MaxEscalated, Math.Max(StandardFast, overrideBudget.Value));
            if (thinking) return ThinkingDefault;
            return IsStructuredContentInput(input) ? StructuredFast : StandardFast;
        }

        internal static int ResolveThinkRescue(string input, int? overrideBudget = null)
        {
            if (overrideBudget.HasValue && overrideBudget.Value > 0)
                return Math.Min(MaxEscalated, Math.Max(ThinkRescueDefault, overrideBudget.Value));
            return IsStructuredContentInput(input) ? StructuredFast : ThinkRescueDefault;
        }

        internal static int? NextEscalatedBudget(int usedBudget)
        {
            if (usedBudget < StructuredFast) return StructuredFast;
            if (usedBudget < MaxEscalated) return MaxEscalated;
            return null;
        }
    }

    // Window-bound every-step red crosshair marker (ported from macOS v0.6.2
    // PointerMarkerAnnotation). Rendered offscreen onto a copy of the JPEG only
    // when the foreground window/PID/bounds still match the previous pointer action.
    internal sealed class PointerMarkerState
    {
        public int X { get; set; }
        public int Y { get; set; } // normalized 0..1000
        public IntPtr Window { get; set; }
        public uint ProcessId { get; set; }
        public Rectangle Bounds { get; set; }
        public string Title { get; set; }
        public bool Ineffective { get; set; }
        public bool WasBlocked { get; set; }

        internal bool Matches(DesktopFrame frame)
        {
            if (frame == null || Window == IntPtr.Zero || ProcessId == 0) return false;
            IntPtr fg = frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : frame.Window;
            if (!String.IsNullOrEmpty(Title) && !String.IsNullOrEmpty(frame.Title) &&
                !String.Equals(Title, frame.Title, StringComparison.Ordinal)) return false;
            return fg == Window && frame.ProcessId == ProcessId &&
                Math.Abs(frame.Bounds.X - Bounds.X) <= 2 &&
                Math.Abs(frame.Bounds.Y - Bounds.Y) <= 2 &&
                Math.Abs(frame.Bounds.Width - Bounds.Width) <= 2 &&
                Math.Abs(frame.Bounds.Height - Bounds.Height) <= 2;
        }
    }

    internal static class PointerMarkerAnnotation
    {
        internal const string IneffectivePromptCue =
            "【红十字落点自纠】图中红十字准星标出了上一步未生效动作的实际落点。请肉眼核对偏差方向，重新校准坐标或改用快捷键/其他路径，切勿重复点击完全相同坐标。";
        internal const string EffectivePromptCue =
            "【红十字落点标记】图中红十字标出了上一步鼠标实际落点，请核对是否命中预期目标，若偏离到邻近按钮或表头请按肉眼偏差修正坐标。";
        internal const string BlockedPromptCue =
            "【红十字落点标记（上步提案未执行）】图中红十字仍标出此前最近一次实际落点，上一步重复提案已被本机拦截未执行，请勿再点击同一位置。";
        internal const string ReflectorPromptCue =
            "\n注：最新画面中的红十字标记即为上一步指针实际落点，请结合该位置核实是否命中目标或点偏。";

        internal static byte[] Annotate(byte[] jpeg, int normX, int normY)
        {
            if (jpeg == null || jpeg.Length < 4 || normX < 0 || normX > 1000 || normY < 0 || normY > 1000)
                return jpeg;
            try
            {
                using (var input = new MemoryStream(jpeg, false))
                using (var source = new Bitmap(input))
                using (var canvas = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(canvas))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawImage(source, 0, 0, source.Width, source.Height);
                        float cx = (float)(normX * (source.Width - 1) / 1000.0);
                        float cy = (float)(normY * (source.Height - 1) / 1000.0);
                        const float ringRadius = 14f;
                        const float crossHalf = 21f;
                        using (var halo = new Pen(Color.FromArgb(220, 255, 255, 255), 4.5f))
                        using (var red = new Pen(Color.FromArgb(245, 232, 34, 34), 2.2f))
                        {
                            g.DrawEllipse(halo, cx - ringRadius, cy - ringRadius, ringRadius * 2f, ringRadius * 2f);
                            g.DrawLine(halo, cx - crossHalf, cy, cx + crossHalf, cy);
                            g.DrawLine(halo, cx, cy - crossHalf, cx, cy + crossHalf);
                            g.DrawEllipse(red, cx - ringRadius, cy - ringRadius, ringRadius * 2f, ringRadius * 2f);
                            g.DrawLine(red, cx - crossHalf, cy, cx + crossHalf, cy);
                            g.DrawLine(red, cx, cy - crossHalf, cx, cy + crossHalf);
                        }
                    }
                    var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                    using (var output = new MemoryStream())
                    {
                        if (codec != null)
                        {
                            using (var ep = new EncoderParameters(1))
                            {
                                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 72L);
                                canvas.Save(output, codec, ep);
                            }
                        }
                        else canvas.Save(output, ImageFormat.Jpeg);
                        return output.ToArray();
                    }
                }
            }
            catch (Exception) { return jpeg; }
        }
    }
}
