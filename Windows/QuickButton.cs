using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Point = System.Windows.Point;

namespace KoePilot.Windows
{
    // Local first step inspired by SayHand's quick branch. Hypotheses may
    // retrieve UI metadata; the worker never clicks, sends keys or takes images.
    internal sealed class QuickButton
    {
        internal sealed class Match
        {
            public int[] Id;
            public System.Windows.Rect Area;
            public bool Ambiguous;
        }

        static readonly SemaphoreSlim Slot=new SemaphoreSlim(1,1);
        static readonly Regex Exact=new Regex(
            @"^(?:(?:小助手|小koe|koepilot|你能不能|能不能|麻烦你?|请你?|帮我|给我|请问)[，,]*)*"+
            @"(?:点一下|点开|点击|单击|点下|按一下|按下|点)(?:一下)?(?:那个|这个)?[「“""]?"+
            @"(设置|展开|展开全部|收起|更多|返回|放大|缩小|上一页|下一页|上一集|下一集|倍速|字幕|弹幕|画质|清晰度|全屏|退出全屏|网页全屏|评论区|选集|播放|暂停)"+
            @"[」”""]?(?:这个)?(?:按钮|图标)?(?:好吗|吧|一下)?[，,。！!]*$",RegexOptions.IgnoreCase);
        internal static string Label(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length>72) return null;
            var m=Exact.Match(Regex.Replace(text,@"\s+",""));
            return m.Success ? m.Groups[1].Value : null;
        }

        internal static bool IsMedia(string text)
        {
            switch (Label(text))
            {
                case "字幕": case "弹幕": case "倍速": case "画质": case "清晰度":
                case "全屏": case "退出全屏": case "网页全屏": return true;
                default: return false;
            }
        }

        internal readonly string Name;
        internal readonly Target Window;
        internal readonly Task<Match> Lookup;
        readonly int started=Environment.TickCount;
        QuickButton(Target window,string label,CancellationToken token)
        {
            Window=window;
            Name=label;
            Lookup=Task.Run(delegate {
                try { return Locate(token); }
                catch(Exception) { return null; }
                finally { Slot.Release(); }
            });
        }

        internal static QuickButton Prepare(string text,CancellationToken token)
        {
            string label=Label(text);
            if (label==null || token.IsCancellationRequested) return null;
            var hwnd=Desktop.Foreground();
            if (hwnd==IntPtr.Zero || Desktop.IsOwnWindow(hwnd)) return null;
            var window=Target.Available().FirstOrDefault(t=>t.Handle==hwnd);
            if (window==null || !Slot.Wait(0)) return null;
            return new QuickButton(window,label,token);
        }

        internal bool Fits(string label)
        {
            return Name==label && Window.Handle==Desktop.Foreground() && unchecked((uint)(Environment.TickCount-started))<1400;
        }

        internal void CheckWindow()
        {
            var title=new System.Text.StringBuilder(512);
            if (Window.Handle!=Desktop.Foreground() || !Window.IsValid() ||
                Native.GetWindowText(Window.Handle,title,title.Capacity)==0 || title.ToString().Trim()!=Window.Name)
                throw new InvalidOperationException("窗口或页面已变化，请重新指定按钮。");
        }

        Match Locate(CancellationToken token)
        {
            if (!Fits(Name) || token.IsCancellationRequested) return null;
            var root=AutomationElement.FromHandle(Window.Handle);
            if (root==null) return null;
            var elements=root.FindAll(TreeScope.Descendants,new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button),
                new PropertyCondition(AutomationElement.NameProperty,Name)));
            Match found=null;
            foreach (AutomationElement item in elements)
            {
                if (token.IsCancellationRequested || !Fits(Name)) return null;
                var info=item.Current;
                var rect=info.BoundingRectangle;
                if (!info.IsEnabled || info.IsOffscreen || info.IsPassword || rect.IsEmpty || rect.Width<5 || rect.Height<5 ||
                    Desktop.SensitiveControl(info.AutomationId)) continue;
                if (found!=null) return new Match {Ambiguous=true};
                found=new Match {Id=item.GetRuntimeId(),Area=rect};
            }
            return found;
        }

        internal async Task<string> InvokeAsync(Match match,CancellationToken token)
        {
            if (match.Ambiguous) return "有多个「"+Name+"」按钮，请补充位置。";
            return await Task.Run(delegate {
                if (!Fits(Name)) throw new InvalidOperationException("窗口已变化或按钮已失效，请重新指定。");
                var rect=match.Area;
                var center=new Point(rect.Left+rect.Width/2,rect.Top+rect.Height/2);
                var el=AutomationElement.FromPoint(center);
                for(int i=0;el!=null && i<4;i++,el=TreeWalker.ControlViewWalker.GetParent(el))
                {
                    if (!el.GetRuntimeId().SequenceEqual(match.Id)) continue;
                    var info=el.Current;
                    if (info.Name!=Name || info.ControlType!=ControlType.Button || !info.IsEnabled || info.IsOffscreen ||
                        info.BoundingRectangle!=rect) break;
                    object pattern;
                    if (!el.TryGetCurrentPattern(InvokePattern.Pattern,out pattern)) return null;
                    Desktop.GuardButton(Window,el,center,token);
                    ((InvokePattern)pattern).Invoke();
                    return "";
                }
                throw new InvalidOperationException("按钮位置或遮挡状态已改变，未点击。");
            },token);
        }
    }

    internal static partial class Desktop
    {
        internal static void GuardButton(Target window,AutomationElement item,System.Windows.Point center,CancellationToken token)
        {
            CheckControl(item);
            CheckActionTarget(item);
            CheckAutoFocusSafe();
            CheckForegroundNotSensitive(window.Handle);
            var hit=WindowFromPoint(new System.Drawing.Point((int)center.X,(int)center.Y));
            if (hit==IntPtr.Zero || GetAncestor(hit,2)!=window.Handle)
                throw new InvalidOperationException("目标已被遮挡，未点击。");
            RequireForeground(window,token);
        }
    }

    internal sealed partial class PanelController
    {
        QuickButton previewButton;

        void PreviewWords(string words)
        {
            if (stage!=Stage.Hud || liveCts==null || live.Muted) return;
            if (!prefs.Ready() && !QuickButton.IsMedia(words)) return;
            string label=QuickButton.Label(words);
            if (previewButton!=null && previewButton.Fits(label)) return;
            previewButton=label==null ? null : QuickButton.Prepare(words,liveCts.Token);
        }

        // A voice-only profile can invoke a unique, verified media button.
        // A miss is not permission to guess a coordinate or ask a model to click.
        void StartLocalMediaButton(string request)
        {
            if (stage==Stage.AutoRun) StopAutoTask("");
            routed=protectResult=true;
            readOnly=autoPaused=false;
            goal=request;
            currentJobId=Guid.NewGuid();
            taskState.Begin(currentJobId,request,request,"播放器");
            completionTracker.Reset();
            stepLabel="正在查找「"+QuickButton.Label(request)+"」";
            bubbleText=brainPlanLine="";
            bubbleIsError=false;
            Render(Stage.AutoRun);
            Run(async token=>{
                if (!keys.Escape(true)) throw new InvalidOperationException("无法注册 Esc 急停。");
                if (!await TryQuickButton(request,token))
                    FinishAutoTask(RunOutcomeState.Question,"没找到可直接点击的播放器按钮。请先显示播放控件，或配置视觉模型。",false);
            });
        }

        async Task<bool> TryQuickButton(string request,CancellationToken token)
        {
            var query=previewButton;
            previewButton=null;
            string label=QuickButton.Label(request);
            if (label==null || readOnly) return false;
            if (query!=null && query.Name==label) query.CheckWindow();
            bool warm=query!=null && query.Fits(label);
            var timer=Stopwatch.StartNew();
            if (!warm) query=QuickButton.Prepare(request,token);
            if (query==null) return false;
            var ready=await Task.WhenAny(query.Lookup,Task.Delay(160,token));
            token.ThrowIfCancellationRequested();
            await WaitForInput(token);
            query.CheckWindow();
            if (ready!=query.Lookup || query.Lookup.Result==null) return false;
            var action=new AgentAction {Kind="click_element",Label=label,ElementId=1};
            var decision=new Decision {Message="按按钮名称定位",Action=action};
            var block=Policy.BlockReason(request,query.Window.Name,decision,false);
            if (block!=null) throw new InvalidOperationException(block);
            var result=await query.InvokeAsync(query.Lookup.Result,token);
            token.ThrowIfCancellationRequested();
            if (result==null) return false;
            timeline.Record("quick.button",result.Length>0?"ambiguous":warm?"prefetched":"direct",null,timer.ElapsedMilliseconds);
            if (result.Length>0) FinishAutoTask(RunOutcomeState.Question,result,false);
            else
            {
                step=1;
                taskState.RecordDispatched(currentJobId,action,"按名称触发",step);
                completionTracker.Observed(action,true);
                FinishAutoTask(RunOutcomeState.Completed,"已触发「"+label+"」按钮。",false);
            }
            return true;
        }
    }
}
