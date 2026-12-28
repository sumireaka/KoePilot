using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    // Final fallback for a visible Bilibili video with no writable media session
    // or time slider. Preserve the current BV/av/episode and part, not tracking
    // parameters. No model-provided URL, script, clipboard or browser debugging.
    internal static partial class Desktop
    {
        internal static string BiliLink(string raw,int seconds)
        {
            if (String.IsNullOrEmpty(raw) || raw.Length>4096 || seconds<0 || seconds>359999 ||
                raw.IndexOfAny(new[]{'\r','\n','\t','\\',' '})>=0) return null;
            var match=Regex.Match(raw,@"^(?:https://)?(?:www\.)?bilibili\.com/(video/(?:BV[a-zA-Z0-9]{10}|av[1-9][0-9]{0,18})|bangumi/play/ep[1-9][0-9]{0,18})/?(?:\?([^#]*))?(?:#.*)?$");
            if (!match.Success) return null;
            string part="";
            foreach (var chunk in match.Groups[2].Value.Split('&'))
            {
                string name=chunk.Split('=')[0];
                if (name.Contains("%") || name=="cid" || name=="playlist" || name=="bvid" || name=="aid") return null;
                if (name!="p") continue;
                if (part!="" || !Regex.IsMatch(chunk,@"^p=[1-9][0-9]{0,4}$")) return null;
                part=chunk+"&";
            }
            return "https://www.bilibili.com/"+match.Groups[1].Value+"/?"+part+"t="+seconds.ToString(CultureInfo.InvariantCulture);
        }

        internal static bool BrowserToolbar(AutomationElement edit,Target window)
        {
            var info=edit.Current;
            if (info.ProcessId!=window.Pid || info.IsPassword || !info.IsEnabled || info.IsOffscreen ||
                info.ControlType!=ControlType.Edit || info.BoundingRectangle.Width<100 ||
                !Regex.IsMatch(info.Name??"", @"^(?:地址和搜索栏|地址和搜索框|地址与搜索栏|地址栏|地址列|網址列|網址和搜尋列|地址與搜尋列|搜索或输入 Web 地址|搜索或输入网址|搜索或输入地址|输入网址或搜索|地址栏和搜索栏|Address and search bar|Search or enter web address|Search or enter address)$",RegexOptions.IgnoreCase))
                return false;
            var cursor=edit;
            bool toolbar=false;
            for(int i=0;i<24;i++)
            {
                cursor=TreeWalker.RawViewWalker.GetParent(cursor);
                if (cursor==null) return false;
                var c=cursor.Current;
                if (c.ControlType==ControlType.Document) return false;
                if (c.ControlType==ControlType.ToolBar || (c.ClassName??"").IndexOf("Toolbar",StringComparison.OrdinalIgnoreCase)>=0)
                    toolbar=true;
                if ((IntPtr)c.NativeWindowHandle==window.Handle) return toolbar;
            }
            return false;
        }

        static void RequireForeground(Target window,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Foreground()!=window.Handle || !window.IsValid() || Modifiers.Any(v=>GetAsyncKeyState(v)<0))
                throw new InvalidOperationException("浏览器焦点已变化或检测到手动操作，已停止跳转。");
            var title=new System.Text.StringBuilder(512);
            Native.GetWindowText(window.Handle,title,title.Capacity);
            if (title.ToString().Trim()!=window.Name) throw new InvalidOperationException("页面已更换，未继续跳转。");
        }

        internal static PlaybackResult TryBili(Target window,PlaybackCommand cmd,CancellationToken token)
        {
            if (cmd.Kind!=PlaybackCommand.Mode.Absolute) return null;
            bool named=Regex.IsMatch(window.Name,@"哔哩哔哩|bilibili|B站",RegexOptions.IgnoreCase);
            using (var owner=Process.GetProcessById((int)window.Pid))
                if (!SearchHelper.IsBrowserProcess(owner.ProcessName)) return null;
            var outcome=SubmitTimeLink(window,cmd,token,()=>DispatchKey("enter",Dispatch));
            if (outcome==null || !named && (outcome.Route=="no_toolbar" || outcome.Route=="invalid_url" || outcome.Route=="editing"))
                return null;
            return outcome;
        }

        internal static PlaybackResult SubmitTimeLink(Target window,PlaybackCommand cmd,CancellationToken token,Action confirm)
        {
            return Handoff(window,cmd,token,confirm,BiliLink);
        }

        // Browser handoff is always constrained by BiliLink in the app. The
        // private seam allows a local test file in an isolated browser profile.
        static PlaybackResult Handoff(Target window,PlaybackCommand cmd,CancellationToken token,Action confirm,Func<string,int,string> linkFor)
        {
            RequireForeground(window,token);
            var focused=AutomationElement.FocusedElement;
            if (focused!=null && (focused.Current.IsPassword || focused.Current.ControlType==ControlType.Edit))
                return PlaybackResult.Skip("正在编辑文字，未重载 B 站。请先完成输入并点回播放器。","editing");
            var root=AutomationElement.FromHandle(window.Handle);
            if (root==null) return null;
            var edits=root.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Edit));
            AutomationElement bar=null;
            ValuePattern value=null;
            string url=null;
            bool sawBar=false;
            int seconds=(int)cmd.Amount;
            foreach (AutomationElement edit in edits)
            {
                token.ThrowIfCancellationRequested();
                object pattern;
                if (!BrowserToolbar(edit,window) || !edit.TryGetCurrentPattern(ValuePattern.Pattern,out pattern)) continue;
                sawBar=true;
                var candidate=(ValuePattern)pattern;
                if (candidate.Current.IsReadOnly) continue;
                string link=linkFor(candidate.Current.Value,seconds);
                if (link==null) continue;
                if (bar!=null) return PlaybackResult.Skip("检测到多个视频地址，未重载。","ambiguous_url");
                bar=edit;
                value=candidate;
                url=link;
            }
            if (bar==null)
                return sawBar ? PlaybackResult.Skip("当前地址不是可核对的 B 站视频或分 P 链接，请打开视频详情页。","invalid_url") :
                    PlaybackResult.Skip("读不到浏览器地址栏。请先退出全屏，再说一次时间。","no_toolbar");
            int[] id=bar.GetRuntimeId();
            RequireForeground(window,token);
            if (linkFor(value.Current.Value,seconds)!=url) return PlaybackResult.Skip("视频地址或焦点已变化，未跳转。","focus_changed");
            bar.SetFocus();
            if (token.WaitHandle.WaitOne(45)) token.ThrowIfCancellationRequested();
            Func<bool> same=delegate {
                RequireForeground(window,token);
                var current=AutomationElement.FocusedElement;
                return current!=null && current.Current.HasKeyboardFocus && id.SequenceEqual(current.GetRuntimeId()) && BrowserToolbar(current,window);
            };
            if (!same() || linkFor(value.Current.Value,seconds)!=url) return PlaybackResult.Skip("视频地址或焦点已变化，未跳转。","focus_changed");
            try { value.SetValue(url); }
            catch (Exception) { return PlaybackResult.Skip("浏览器不允许修改地址，未跳转。","bar_readonly"); }
            for (int i=0;i<2;i++)
            {
                if (token.WaitHandle.WaitOne(45)) token.ThrowIfCancellationRequested();
                if (!same() || !String.Equals(value.Current.Value,url,StringComparison.Ordinal))
                    return PlaybackResult.Skip("B 站地址栏回读不一致，未按回车。","bar_mismatch");
            }
            RequireForeground(window,token);
            confirm();
            return PlaybackResult.Applied("已请求 B 站在当前分 P 从 "+PlaybackCommand.Stamp(seconds)+" 载入。请核对播放时间。",false).Via("bili_time_link");
        }
    }
}
