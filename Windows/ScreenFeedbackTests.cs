using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace KoePilot.Windows
{
    internal static class ScreenFeedbackTests
    {
        static void Check(bool ok,string cause)
        {
            if (!ok) throw new Exception("Feedback: "+cause);
        }

        static int[] SlowRead(Bitmap image)
        {
            var data=new int[192*128];
            for(int y=0;y<128;y++)
                for(int x=0;x<192;x++) data[y*192+x]=image.GetPixel(x,y).ToArgb();
            return data;
        }

        internal static void Run()
        {
            var black=new int[192*128];
            var white=Enumerable.Repeat(-1,black.Length).ToArray();
            var oldFrame=new DesktopFrame { IsFullScreen=true,CapturedForeground=(IntPtr)19,ProcessId=22,
                CapturedTitle="视频",Bounds=new Rectangle(-1600,-128,1600,900),Motion=black };
            var current=new DesktopFrame { IsFullScreen=true,CapturedForeground=(IntPtr)19,ProcessId=22,
                CapturedTitle="视频",Bounds=oldFrame.Bounds,Motion=(int[])black.Clone() };
            var click=new AgentAction { Kind="click",X=500,Y=500 };
            Desktop.GuardLiveAction(oldFrame,current,click);
            current.Bounds=new Rectangle(0,0,1600,900);
            Check(!Desktop.SameSurface(oldFrame,current),"monitor changed");
            current.Bounds=oldFrame.Bounds;
            current.ProcessId++;
            Check(!Desktop.SameSurface(oldFrame,current),"handle recycled");
            current.ProcessId=oldFrame.ProcessId;
            current.CapturedTitle="另一页";
            try {Desktop.GuardLiveAction(oldFrame,current,click); throw new Exception("tab changed");}
            catch(FocusChanged ex) {Check(PanelController.MustStop(ex),"no fallback to new tab");}
            current.CapturedTitle="视频";
            Check(Desktop.ActionFrames.CanReuse(oldFrame,current,8,8,100,196), "fresh frame on pinned surface");
            Check(!Desktop.ActionFrames.CanReuse(oldFrame,current,8,9,100,112), "steered frame invalid");
            Check(!Desktop.ActionFrames.CanReuse(oldFrame,current,8,-1,100,112), "paused frame invalid");
            Check(!Desktop.ActionFrames.CanReuse(oldFrame,current,8,8,100,290), "expired frame invalid");
            Check(Desktop.ActionFrames.CanReuse(oldFrame,current,8,8,Int32.MaxValue-8,Int32.MinValue+9),
                "age across monotonic tick wrap");
            current.CapturedTitle="其他标签";
            Check(!Desktop.ActionFrames.CanReuse(oldFrame,current,8,8,100,112), "wrong surface cannot consume pixels");
            current.CapturedTitle="视频";
            Array.Copy(white,current.Motion,192*20);
            Desktop.GuardLiveAction(oldFrame,current,click);
            try
            {
                Desktop.GuardLiveAction(oldFrame,current,new AgentAction {Kind="drag",X=500,Y=500,X2=0,Y2=0});
                throw new Exception("drag destination moved");
            }
            catch(InvalidOperationException ex) {Check(!PanelController.MustStop(ex),"may re-locate on same page");}
            Check(PanelController.MustStop(new SearchInterrupted("焦点丢失")),"never retry after search interruption");
            var changedRegion=(int[])black.Clone();
            for(int y=32;y<48;y++) for(int x=64;x<96;x++)
                changedRegion[y*192+x]=((x+y)&1)==0 ? -1 : unchecked((int)0xFF808080);
            var state=new Desktop.Reaction("search",black);
            Check(!state.Update(40,black,false) && !state.Update(90,changedRegion,false) &&
                !state.Update(152,changedRegion,false) && !state.Update(200,changedRegion,false) &&
                state.Update(260,changedRegion,false) && state.Reacted,"wait until settled");
            state=new Desktop.Reaction("key",black);
            Check(!state.Update(40,changedRegion,false) && !state.Update(90,changedRegion,false) &&
                !state.Update(180,black,false) && !state.Reacted, "a reverted change must invalidate the earlier settled candidate");
            var times = new int[3];
            foreach (ActionSpeed speed in Enum.GetValues(typeof(ActionSpeed)))
            {
                var page = new Desktop.Reaction("key", black, null, speed, true);
                for (int t = 20; t <= 480; t += 20)
                    if (page.Update(t,changedRegion,false)) { times[(int)speed]=t; break; }
                Check(page.Reacted && times[(int)speed]>=60, "must observe persistent motion evidence");
                var passive = new Desktop.Reaction("key", black, null, speed, true);
                Check(!passive.Update(40,black,false) && !passive.Update(150,black,false) &&
                    passive.Update(340,black,false) && !passive.Reacted, "never claim unchanged as fast success");
                var delayed = new Desktop.Reaction("key", black, null, speed, true);
                Check(!delayed.Update(40,black,false) && !delayed.Update(230,black,false) &&
                    !delayed.Update(270,changedRegion,false) && delayed.Update(320,changedRegion,false) &&
                    delayed.Reacted, "allow late page paint without repeating the key");
                var submit = new Desktop.Reaction("key", black, null, speed, false);
                Check(!submit.Update(35,changedRegion,false) && !submit.Update(75,changedRegion,false),
                    "submission never takes navigation shortcut");
                Check(!ActionTempo.Navigation(new AgentAction {Kind="key",Key="enter"}) &&
                    ActionTempo.Navigation(new AgentAction {Kind="key",Key="pagedown"}), "fast navigation allowlist");
            }
            Check(times[0]>times[1] && times[1]>times[2] && times[1]<=160 && times[2]<=100,
                "speed tiers on stable page changes");
            // A blink in two distant tiles must not invalidate a large stable
            // viewport change. The same noise must not boost a small patch.
            var large = (int[])black.Clone();
            for(int y=24;y<64;y++) for(int x=32;x<96;x++)
                large[y*192+x]=((x+y)&1)==0 ? -1 : unchecked((int)0xFF808080);
            foreach (var original in new[] { large,changedRegion })
            {
                var blinking=(int[])original.Clone();
                for (int x=144;x<160;x++) blinking[100*192+x]=-1;
                var nav=new Desktop.Reaction("key",black,null,ActionSpeed.Fast,true);
                Check(!nav.Update(38,original,false) && nav.Update(94,blinking,false)==(original==large),
                    "bound unrelated motion by the amount of settled content");
            }
            var shifting = new Desktop.Reaction("key",black,null,ActionSpeed.Fast,true);
            Check(!shifting.Update(30,large,false) && !shifting.Update(100,changedRegion,false) &&
                !shifting.Reacted, "large moving region never qualifies as a stable navigation frame");
            Console.WriteLine("Speed: stable navigation {0}/{1}/{2} ms, rollback, unchanged and submit guards passed.", times[0],times[1],times[2]);
            state=new Desktop.Reaction("open_app",white);
            Check(!state.Update(50,white,true) && state.Update(170,white,false),"changed window");
            state=new Desktop.Reaction("scroll",white);
            Check(!state.Update(50,black,false) && !state.Update(90,white,false) &&
                !state.Update(130,black,false) && !state.Update(170,white,false) && state.Update(361,white,false),
                "ongoing motion is not progress; bounded timeout");
            state=new Desktop.Reaction("search",black);
            Check(!state.Update(180,black,false) && state.Update(390,black,false) && !state.Reacted,"no reaction");
            state=new Desktop.Reaction("search",black);
            Check(state.Update(701,white,false),"bounded");
            using(var img=new Bitmap(192,128,PixelFormat.Format24bppRgb))
            {
                using(var g=Graphics.FromImage(img))
                {
                    g.Clear(Color.DarkGray);
                    g.FillRectangle(Brushes.CornflowerBlue,new Rectangle(61,42,90,26));
                    g.FillEllipse(Brushes.YellowGreen,30,18,30,42);
                }
                var original=SlowRead(img);
                Check(original.SequenceEqual(Desktop.ReadPixels(img)),"row and color equivalence");
                var watch=Stopwatch.StartNew();
                const int N=35;
                for(int i=0;i<N;i++) SlowRead(img);
                double oldMs=watch.Elapsed.TotalMilliseconds/N;
                watch.Restart();
                for(int i=0;i<N;i++) Desktop.ReadPixels(img);
                Console.WriteLine("192 x 128 sampling (ms, mean of {0}), GetPixel {1:F3}, rows {2:F3}",N,oldMs,watch.Elapsed.TotalMilliseconds/N);
            }
            using(var full=new Bitmap(1681,961,PixelFormat.Format24bppRgb))
            {
                using(var g=Graphics.FromImage(full)){g.Clear(Color.Navy);g.FillRectangle(Brushes.Gold,757,448,144,65);}
                var before=Desktop.ReadPixels(full);
                var monitor=new Rectangle(-1681,-431,full.Width,full.Height);
                var patch=Desktop.NearPatch(monitor,new Point(-850,45));
                using(var local=full.Clone(new Rectangle(patch.Left-monitor.Left,patch.Top-monitor.Top,patch.Width,patch.Height),PixelFormat.Format24bppRgb))
                {
                    Check(Desktop.SamePatch(before,monitor,patch,local),"negative monitor origin");
                    using(var g=Graphics.FromImage(local))g.Clear(Color.DarkRed);
                    Check(!Desktop.SamePatch(before,monitor,patch,local),"displaced control");
                }
            }
            using(var cts=new CancellationTokenSource())
            {
                int sends=0;
                try
                {
                    Desktop.PerformClick(false,true,cts.Token,events=>{ sends+=events.Length;cts.Cancel(); });
                    throw new Exception("did not cancel");
                }
                catch(OperationCanceledException) {Check(sends==2,"cancel between mouse down and up");}
            }
            foreach (string timer in new[] { "01:23", "1:02:45", "12:34:56", "12:34", "12:34 PM", "下午 3:45",
                "-03:12", "01:23 / 04:56", "45s", "45秒", "01m 23s", "下午 3：45", "−01:23.456" })
                Check(ActionFeedback.LooksLikeTimer(timer), "timer-like " + timer);
            foreach (string value in new[] { "0", "1", "10", "101", "101×", "101×5", "101×50", "5050", "-42",
                "3.14159", "1,234.56", "50%", "¥128.00", "2026-12-26", "已保存", "Error" })
                Check(!ActionFeedback.LooksLikeTimer(value), "not timer " + value);
            int[] g0 = Enumerable.Repeat(unchecked((int)0xFF303030), 192 * 128).ToArray();
            int[] g1 = (int[])g0.Clone();
            for (int y = 32; y < 48; y++)
                for (int x = 64; x < 88; x++)
                    g1[y * 192 + x] = ((x + y) & 1) == 0 ? unchecked((int)0xFFF0F0F0) : unchecked((int)0xFF606060);
            int settledCount, changedCount, movingCount;
            Check(ActionFeedback.SettledChange(g0, g1, g1, null, out settledCount, out changedCount, out movingCount) &&
                settledCount >= 2, "settled readout change");
            int[] g2 = (int[])g0.Clone();
            for (int y = 32; y < 48; y++)
                for (int x = 88; x < 112; x++)
                    g2[y * 192 + x] = ((x + y) & 1) == 0 ? unchecked((int)0xFFF0F0F0) : unchecked((int)0xFF606060);
            Check(!ActionFeedback.SettledChange(g0, g1, g2, null, out settledCount, out changedCount, out movingCount),
                "ongoing motion is rejected");
            int[] flash = Enumerable.Repeat(unchecked((int)0xFFF0F0F0), 192 * 128).ToArray();
            Check(!ActionFeedback.SettledChange(g0, flash, flash, null, out settledCount, out changedCount, out movingCount),
                "uniform flash is rejected");
            int[] caret = (int[])g0.Clone();
            caret[20 * 192 + 20] = unchecked((int)0xFFFFFFFF);
            Check(!ActionFeedback.SettledChange(g0, caret, caret, null, out settledCount, out changedCount, out movingCount),
                "single-pixel caret is rejected");
            bool[] mask = new bool[(192 / 8) * (128 / 8)];
            for (int row = 4; row < 6; row++) for (int col = 8; col < 11; col++) mask[row * 24 + col] = true;
            Check(!ActionFeedback.SettledChange(g0, g1, g1, mask, out settledCount, out changedCount, out movingCount),
                "masked timer region is rejected");
            Console.WriteLine("Feedback: stable search at 190 ms, persistent motion, timeout, stale target and cancelled press passed.");
        }
    }
}
