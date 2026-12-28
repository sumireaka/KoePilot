using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace KoePilot.Windows
{
    // These tests use synthetic images only, never the user's desktop or input devices.
    internal static class DesktopTests
    {
        private static void Check(bool value)
        {
            if (!value) throw new Exception("Desktop self-test failed.");
        }

        private static void Reject(AgentAction action)
        {
            try { Desktop.Validate(action); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Unsafe input passed validation.");
        }

        public static void Run()
        {
            var bounds = new Rectangle(-2000, -801, 1801, 901);
            Check(Desktop.Map(bounds, 0, 0) == new Point(-2000, -801));
            Check(Desktop.Map(bounds, 1000, 1000) == new Point(-200, 99));
            Check(Desktop.Map(bounds, 500, 500) == new Point(-1100, -351));
            Check(Desktop.Map(new Rectangle(123, 45, 1, 1), 700, 320) == new Point(123, 45));
            Check(Marshal.SizeOf(typeof(Desktop.INPUT)) == (IntPtr.Size == 8 ? 40 : 28));
            Check(Desktop.IsSensitive("PWsh", "", ""));
            Check(Desktop.IsSensitive("test", "ConsoleWindowClass", ""));
            Check(Desktop.IsSensitive("explorer", "#32770", "运行"));
            Check(Desktop.IsSensitive("msedge", "", "密码管理器"));
            Check(!Desktop.IsSensitive("notepad", "Notepad", "示例"));
            Check(Desktop.SensitiveControl("btnPayNow"));
            Check(Desktop.SensitiveControl("confirm_delete_button"));
            Check(Desktop.SensitiveControl("Send message"));
            Check(Desktop.SensitiveControl("确认发布"));
            Check(!Desktop.SensitiveControl("Display settings"));
            Check(!Desktop.SensitiveControl("Open File"));
            Check(Desktop.Validate(new AgentAction { Kind = "scroll", Delta = -5, X = 500, Y = 1000 }));
            Check(!Desktop.Validate(new AgentAction { Kind = "type", Text = "a中文\U0001F331" }));
            Check(!Desktop.Validate(new AgentAction { Kind = "key", Key = "ctrl+f" }));
            int staleDown = 0;
            try { Desktop.DispatchKeyHold("a", 40, new CancellationToken(true), events => staleDown++); }
            catch (OperationCanceledException) { }
            Check(staleDown == 0);
            Reject(new AgentAction { Kind = "click", X = -1 });
            Reject(new AgentAction { Kind = "scroll", Delta = -6 });
            Reject(new AgentAction { Kind = "scroll", Delta = 0 });
            Reject(new AgentAction { Kind = "key", Key = "win+r" });
            Reject(new AgentAction { Kind = "key", Key = "alt+f4" });
            Reject(new AgentAction { Kind = "type", Text = "ok\nmore" });
            Reject(new AgentAction { Kind = "type", Text = "ok\u2028more" });
            Reject(new AgentAction { Kind = "type", Text = "ok\uD800" });
            Reject(new AgentAction { Kind = "type", Text = new string('a', 501) });
            Reject(new AgentAction { Kind = "run" });
            using (var image = new Bitmap(384, 256))
            {
                var region = new Rectangle(Point.Empty, image.Size);
                using (var g = Graphics.FromImage(image)) g.Clear(Color.White);
                int[] before = Desktop.Sample(image, region);
                using (var g = Graphics.FromImage(image)) g.FillRectangle(Brushes.Black, 180, 120, 20, 15);
                int[] after = Desktop.Sample(image, region);
                Check(Desktop.Similar(before, after, null));
                Check(Desktop.Similar(before, after, new Point(0, 0)));
                Check(!Desktop.Similar(before, after, new Point(96, 64)));
                using (var g = Graphics.FromImage(image)) g.Clear(Color.Blue);
                Check(!Desktop.Similar(after, Desktop.Sample(image, region), null));
            }
            bool canceled = false;
            try { Desktop.Capture(IntPtr.Zero, 420, new CancellationToken(true)); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled);
            try { Desktop.Execute(null, null, new CancellationToken(true)); }
            catch (OperationCanceledException) { return; }
            throw new Exception("Desktop.Execute ignored cancellation.");
        }
    }
}
