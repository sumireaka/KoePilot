using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace KoePilot.Windows
{
    internal static class InputRecheckTests
    {
        static void Check(bool ok, string cause)
        {
            if (!ok) throw new Exception("Input recheck: " + cause);
        }

        static void Reject(Action op)
        {
            try { op(); }
            catch (FocusChanged) { return; }
            throw new Exception("Input recheck: stale target accepted");
        }

        internal static void Run()
        {
            var a = new IntPtr(21);
            var b = new IntPtr(22);
            var first = new DestructiveSnapshot { Window = a, Pid = 7, ProcessName = "chrome", Title = "first" };
            var second = new DestructiveSnapshot { Window = a, Pid = 7, ProcessName = "chrome", Title = "second" };
            Desktop.RequireCloseMatch(first, first, CloseTarget.Tab, a, true);
            Reject(() => Desktop.RequireCloseMatch(first, first, CloseTarget.Tab, b, true));
            Reject(() => Desktop.RequireCloseMatch(first, second, CloseTarget.Tab, a, true));
            Check(Desktop.DidTabChange(first, second) && !Desktop.DidTabChange(first, first), "tab title");
            second.Window = b;
            Reject(() => Desktop.RequireCloseMatch(first, second, CloseTarget.App, a, false));
            Check(!Desktop.DidTabChange(first, second) && !Desktop.DidTabChange(first, null), "other window");
            second.Window = a;
            second.Pid++;
            Reject(() => Desktop.RequireCloseMatch(first, second, CloseTarget.Window, a, true));
            Check(Desktop.MatchesCloseApp("chrome", "谷歌浏览器") && Desktop.MatchesCloseApp("msedge", "Microsoft Edge")
                && !Desktop.MatchesCloseApp("chrome", "Notepad"), "named close");

            var id = new[] { 1, 2 };
            Check(Desktop.SamePressTarget(a, id, a, new[] { 1, 2 }) &&
                Desktop.SamePressTarget(a, null, a, null), "stable hover");
            Check(!Desktop.SamePressTarget(a, id, b, id) && !Desktop.SamePressTarget(a, id, a, null) &&
                !Desktop.SamePressTarget(a, id, a, new[] { 1, 3 }), "changed hit");

            var flags = new List<uint>();
            Desktop.InputSink sink = packets => flags.AddRange(packets.Select(p => p.data.mouse.flags));
            int checks = 0;
            Reject(() => Desktop.PerformClick(false, true, CancellationToken.None, sink, () => {
                if (++checks == 2) throw new FocusChanged();
            }));
            Check(flags.SequenceEqual(new uint[] { 2, 4 }), "target changed between clicks");
            flags.Clear();
            using (var cts = new CancellationTokenSource())
            {
                try { Desktop.PerformClick(false, false, cts.Token, sink, cts.Cancel); }
                catch (OperationCanceledException) { }
                Check(flags.Count == 0, "cancelled just before down");
            }
        }
    }
}
