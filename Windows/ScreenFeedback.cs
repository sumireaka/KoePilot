using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace KoePilot.Windows
{
    // A frame may outlive its original window while a model is responding.
    internal sealed class FocusChanged : InvalidOperationException
    {
        internal FocusChanged() : base("前台窗口或标签页已经切换，已停止旧指令。") {}
    }

    internal static partial class Desktop
    {
        static readonly SemaphoreSlim controlSlot=new SemaphoreSlim(1,1);

        // Only read controls here. A slow accessibility provider can't queue
        // actions, hold up the next screenshot or start unbounded workers.
        static Task<List<UiaControl>> BeginControls(IntPtr hwnd,Rectangle area,string goal,string procName,CancellationToken token)
        {
            if (hwnd==IntPtr.Zero || !controlSlot.Wait(0)) return null;
            return Task.Run(delegate {
                try { return CollectInteractiveControls(hwnd,area,230,token,goal,procName); }
                catch(Exception) { return new List<UiaControl>(); }
                finally { controlSlot.Release(); }
            });
        }

        static int Pick(int cell,int length,int count)
        {
            return Math.Min(length-1,(2*cell+1)*length/(count*2));
        }

        // Read entire rows once instead of thousands of GetPixel interop calls.
        // A sample grid from an unscaled image is also used for the local guard.
        internal static int[] ReadPixels(Bitmap image)
        {
            var output=new int[GridWidth*GridHeight];
            var data=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            try
            {
                int width=data.Width,height=data.Height;
                var row=new byte[width*3];
                for(int y=0;y<GridHeight;y++)
                {
                    int srcY=Pick(y,height,GridHeight);
                    Marshal.Copy(IntPtr.Add(data.Scan0,srcY*data.Stride),row,0,row.Length);
                    for(int x=0;x<GridWidth;x++)
                    {
                        int pos=Pick(x,width,GridWidth)*3;
                        output[y*GridWidth+x]=unchecked((int)0xff000000) | row[pos] | row[pos+1]<<8 | row[pos+2]<<16;
                    }
                }
                return output;
            }
            finally { image.UnlockBits(data); }
        }

        internal static void GuardAuto(DesktopFrame frame,CancellationToken token,bool title=true)
        {
            token.ThrowIfCancellationRequested();
            ThrowIfTakenOver(token);
            if (GetAsyncKeyState(27)<0) throw new OperationCanceledException();
            if (Modifiers.Any(key=>GetAsyncKeyState(key)<0))
                throw new UserTakeoverException(TakeoverSource.ManualModifier, "检测到手动按键或鼠标操作，已暂停。");
            if (frame==null || !frame.IsFullScreen || frame.CapturedForeground==IntPtr.Zero) return;
            uint pid;
            IntPtr active=Foreground();
            if (active!=frame.CapturedForeground || GetWindowThreadProcessId(active,out pid)==0 ||
                pid!=frame.ProcessId || IsIconic(active)) throw new FocusChanged();
            if (!title) return;
            if (CheckForegroundNotSensitive(active)!=frame.CapturedTitle ||
                !Screen.AllScreens.Any(screen=>screen.Bounds==frame.Bounds)) throw new FocusChanged();
        }

        internal static bool SameSurface(DesktopFrame seen,DesktopFrame current)
        {
            return seen!=null && current!=null && seen.IsFullScreen && current.IsFullScreen &&
                seen.CapturedForeground!=IntPtr.Zero && seen.CapturedForeground==current.CapturedForeground &&
                seen.ProcessId!=0 && seen.ProcessId==current.ProcessId &&
                seen.CapturedTitle==current.CapturedTitle && seen.Bounds==current.Bounds;
        }

        // Compare only the neighbourhood of each pointer target. Playback or
        // a spinner elsewhere on the display must not block unrelated clicks.
        static bool StableAt(int[] a,int[] b,int x,int y)
        {
            if (a==null || b==null || a.Length!=GridWidth*GridHeight || b.Length!=a.Length) return false;
            Point p=Map(new Rectangle(0,0,GridWidth,GridHeight),x,y);
            int changed=0,count=0;
            for(int j=Math.Max(0,p.Y-4);j<=Math.Min(GridHeight-1,p.Y+4);j++)
                for(int i=Math.Max(0,p.X-5);i<=Math.Min(GridWidth-1,p.X+5);i++)
                {
                    int k=j*GridWidth+i;
                    if(Different(a[k],b[k])) changed++;
                    count++;
                }
            return changed<=count/5;
        }

        internal static void GuardLiveAction(DesktopFrame seen,DesktopFrame now,AgentAction op)
        {
            if (!SameSurface(seen,now)) throw new FocusChanged();
            if (!Policy.IsPointer(op) && !op.HasPoint) return;
            if (!StableAt(seen.Motion,now.Motion,op.X,op.Y) ||
                op.Kind=="drag" && !StableAt(seen.Motion,now.Motion,op.X2,op.Y2))
                throw new InvalidOperationException("实时画面里的操作位置已变化，需要重新定位。");
        }

        internal static Rectangle NearPatch(Rectangle bounds,Point target)
        {
            return Rectangle.Intersect(bounds,new Rectangle(target.X-55,target.Y-39,111,79));
        }

        internal static bool SamePatch(int[] before,Rectangle bounds,Rectangle patch,Bitmap now)
        {
            if (before==null || before.Length!=GridWidth*GridHeight || now.Size!=patch.Size ||
                !bounds.Contains(patch) || patch.Width<1 || patch.Height<1) return false;
            int changed=0,count=0;
            for(int y=0;y<GridHeight;y++)
            {
                int cy=bounds.Top+Pick(y,bounds.Height,GridHeight)-patch.Top;
                if(cy<0 || cy>=patch.Height) continue;
                for(int x=0;x<GridWidth;x++)
                {
                    int cx=bounds.Left+Pick(x,bounds.Width,GridWidth)-patch.Left;
                    if(cx<0 || cx>=patch.Width) continue;
                    count++;
                    if(Different(before[y*GridWidth+x],now.GetPixel(cx,cy).ToArgb())) changed++;
                }
            }
            return count>=3 && changed<=Math.Max(1,count/5);
        }

        internal static bool SameNamedControlAt(DesktopFrame frame, Point target)
        {
            if (frame == null || frame.Controls == null || frame.Controls.Count == 0) return false;
            var expected = frame.Controls.FirstOrDefault(c => !String.IsNullOrEmpty(c.Name) && c.ScreenRect.Contains(target));
            if (expected == null) return false;
            try
            {
                var el = System.Windows.Automation.AutomationElement.FromPoint(new System.Windows.Point(target.X, target.Y));
                for (int depth = 0; el != null && depth < 4; depth++)
                {
                    var cur = el.Current;
                    if (!cur.IsPassword && cur.IsEnabled && !cur.IsOffscreen &&
                        ShortRole(cur.ControlType) == expected.Role &&
                        CleanControlLabel(cur.Name) == expected.Name)
                        return true;
                    el = System.Windows.Automation.TreeWalker.ControlViewWalker.GetParent(el);
                }
            }
            catch (Exception) { }
            return false;
        }

        internal static void GuardPoint(DesktopFrame frame,Point target,CancellationToken token)
        {
            GuardAuto(frame,token);
            if (!frame.IsFullScreen || frame.Motion==null) return;
            var patch=NearPatch(frame.Bounds,target);
            if (patch.Width<1 || patch.Height<1) throw Changed();
            using(var image=new Bitmap(patch.Width,patch.Height,PixelFormat.Format24bppRgb))
            {
                using(var g=Graphics.FromImage(image))
                    g.CopyFromScreen(patch.Location,Point.Empty,patch.Size,CopyPixelOperation.SourceCopy);
                if (!SamePatch(frame.Motion,frame.Bounds,patch,image) && !SameNamedControlAt(frame,target))
                    throw new InvalidOperationException("目标附近的画面已改变，未点击。请重新定位。");
            }
            GuardAuto(frame,token,false);
        }

        static void CheckAfterMove(DesktopFrame frame,Point expected,CancellationToken token)
        {
            ThrowIfTakenOver(token);
            GuardAuto(frame,token);
            Point actual;
            if (!GetCursorPos(out actual) || Math.Abs(actual.X-expected.X)>5 || Math.Abs(actual.Y-expected.Y)>5)
                throw new UserTakeoverException(TakeoverSource.PointerMove, "检测到手动移动了鼠标，已暂停。");
        }

        // Borrow the reaction/quiet-window idea from SayHand. Repeated motion in
        // one group of tiles (e.g. a playing video) does not stall the whole UI.
        internal sealed class Reaction
        {
            readonly int first,quiet,limit,stableFloor;
            readonly int[] origin;
            readonly bool[] masked;
            int[] prior;
            bool reacted,windowChanged;
            int last=-1, priorAt=-1;

            internal Reaction(string kind,int[] origin,bool[] masked=null,
                ActionSpeed speed=ActionSpeed.Balanced,bool navigation=false)
            {
                this.origin=origin;
                this.masked=masked;
                bool launch=kind=="open_app" || kind=="open_url";
                bool uiClick=kind=="click" || kind=="click_element" || kind=="double_click" || kind=="right_click" || kind=="key";
                bool fastUi = speed==ActionSpeed.Fast && !navigation &&
                    (kind=="click" || kind=="click_element" || kind=="double_click" || kind=="right_click" || kind=="type");
                first=launch?850:kind=="search"?380:uiClick?210:kind=="scroll"?180:145;
                quiet=launch?110:kind=="search"?95:fastUi?(kind=="type"?40:50):uiClick?85:60;
                limit=launch?1100:kind=="search"?700:uiClick?480:360;
                if (speed==ActionSpeed.Deliberate) quiet+=55;
                if (navigation)
                {
                    // Some editors do not present the next page until after
                    // 210 ms. Only extend the no-change deadline. A stable
                    // frame can still finish early and we never re-send a key.
                    if (kind=="key") first=320;
                    stableFloor=speed==ActionSpeed.Deliberate ? 225 : speed==ActionSpeed.Fast ? 65 : 110;
                }
            }
            internal int Limit {get{return limit;}}
            internal bool Reacted {get{return reacted;}}
            internal bool Update(int elapsed,int[] current,bool switched)
            {
                if (elapsed>=limit) return true;
                if (current==null || origin==null || origin.Length!=GridWidth*GridHeight || current.Length!=origin.Length)
                    return elapsed>=first;
                if (switched || windowChanged)
                {
                    if (switched) { windowChanged=reacted=true; last=elapsed; }
                    prior=current;
                    return elapsed-last>=quiet;
                }
                // Need the initial frame, one prior sample and the current sample
                // before a settled change can be confirmed (macOS v0.6.0
                // ActionFeedback uses the same before/prior/after comparison).
                if (prior==null) { prior=current; priorAt=elapsed; return false; }
                int settled, changed, moving;
                bool stable=ActionFeedback.SettledChange(origin, prior, current, masked, out settled, out changed, out moving);
                int spacing=elapsed-priorAt;
                prior=current;
                priorAt=elapsed;
                if (!stable || (stableFloor>0 && moving>Math.Max(8,settled)))
                {
                    reacted=false;
                    last=-1;
                    return elapsed>=first;
                }
                if (!reacted) { reacted=true; last=elapsed; }
                // SettledChange already rejects tiles adjacent to motion.
                // A small blink elsewhere should not delay a whole page; for
                // a small patch keep the strict quiet test.
                bool littleMotion=moving<=1 ||
                    (moving<=4 && settled>=12*moving && settled*10>=9*changed);
                if (stableFloor>0 && elapsed>=stableFloor && spacing>=16 && settled>=2 && littleMotion) return true;
                return elapsed>=stableFloor && elapsed-last>=quiet;
            }
        }

        internal static string AwaitReaction(DesktopFrame before,AgentAction action,CancellationToken token,ActionFrames frames=null)
        {
            string kind=action.Kind;
            if (kind=="wait" || kind=="close" || before.Motion==null) return "skip";
            var watch=Stopwatch.StartNew();
            bool navigation=before.ActiveBatch==null && ActionTempo.Navigation(action);
            var state=new Reaction(kind,before.Motion,ActionFeedback.TimerMask(before),before.Speed,navigation);
            bool allowStream = kind != "search" && kind != "open_app" && kind != "open_url";
            if (frames != null)
            {
                if (!allowStream) frames.Invalidate();
                else
                {
                    string feedback = frames.Observe(before, state, watch, navigation);
                    if (feedback != null) return feedback;
                    // A target transition invalidates earlier samples.
                    state = new Reaction(kind, before.Motion, ActionFeedback.TimerMask(before), before.Speed, navigation);
                }
            }
            var last=before.CapturedForeground;
            Rectangle r=before.Bounds;
            try
            {
                using(var image=new Bitmap(r.Width,r.Height,PixelFormat.Format24bppRgb))
                using(var g=Graphics.FromImage(image))
                {
                    int samples=0;
                    while (watch.ElapsedMilliseconds<state.Limit)
                    {
                        int wait=navigation && before.Speed!=ActionSpeed.Deliberate ?
                            (before.Speed==ActionSpeed.Fast ? 12 : 22) :
                            (samples++==0 ? (before.Speed==ActionSpeed.Fast ? 16 : 26) :
                             (before.Speed==ActionSpeed.Fast ? 22 : before.Speed==ActionSpeed.Deliberate ? 38 : 30));
                        if (token.WaitHandle.WaitOne(wait)) token.ThrowIfCancellationRequested();
                        IntPtr active=Foreground();
                        if(active==IntPtr.Zero || IsOwnWindow(active)) return "focus";
                        if (active!=last) CheckForegroundNotSensitive(active);
                        if (!Screen.AllScreens.Any(s=>s.Bounds==r)) return "display";
                        g.CopyFromScreen(r.Location,Point.Empty,r.Size,CopyPixelOperation.SourceCopy);
                        var grid=ReadPixels(image);
                        if (state.Update((int)watch.ElapsedMilliseconds,grid,active!=last)) break;
                        last=active;
                    }
                }
                return watch.ElapsedMilliseconds>=state.Limit ? "limit" : state.Reacted?"settled":"unchanged";
            }
            catch (ExternalException) { return "unavailable"; }
            catch (ArgumentException) { return "unavailable"; }
        }
    }
}
