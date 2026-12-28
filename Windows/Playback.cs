using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Windows.Foundation;
using Windows.Media.Control;

namespace KoePilot.Windows
{
    internal sealed class PlaybackResult
    {
        public bool Sent, Confirmed;
        public string Message, Route="unknown";
        internal static PlaybackResult Skip(string why,string route="unsupported") { return new PlaybackResult {Message=why,Route=route}; }
        internal PlaybackResult Via(string route) { Route=route; return this; }
        internal static PlaybackResult Applied(string message, bool verified)
        {
            return new PlaybackResult {Sent=true, Confirmed=verified, Message=message};
        }
    }

    internal static class Playback
    {
        // .NET Framework's WinRT projections expose IAsyncOperation directly.
        static async Task<T> Wait<T>(IAsyncOperation<T> op, CancellationToken token)
        {
            var info=(IAsyncInfo)op;
            try
            {
                while (info.Status==AsyncStatus.Started)
                {
                    if (token.IsCancellationRequested) { info.Cancel(); token.ThrowIfCancellationRequested(); }
                    await Task.Delay(8).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                return op.GetResults();
            }
            finally { if (info.Status!=AsyncStatus.Started) info.Close(); }
        }

        internal static async Task<int> Probe(CancellationToken token)
        {
            var manager=await Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(),token).ConfigureAwait(false);
            return manager.GetSessions().Count;
        }

        static string Compact(string name)
        {
            return Regex.Replace((name??"").ToLowerInvariant(),@"[\s\-_:|.，。()（）]","");
        }

        static bool Browser(string executable)
        {
            return Regex.IsMatch(Compact(executable),@"^(msedge|chrome|firefox|brave|opera|vivaldi|qqbrowser|360chrome|360se)$");
        }

        static bool Owner(string executable,string id)
        {
            string proc=Compact(executable), app=Compact(id);
            if (proc.Length<2 || app.Length==0) return false;
            return app==proc || app.StartsWith(proc,StringComparison.Ordinal) ||
                (proc=="msedge" && app.Contains("microsoftedge")) || (proc=="chrome" && app.Contains("googlechrome")) ||
                (proc=="firefox" && Regex.IsMatch(app,@"^[0-9a-f]{16}$")) ||
                (proc=="microsoftmediaplayer" && app.Contains("zunemusic"));
        }

        internal static bool Matches(string executable, string id, string title, string track)
        {
            if (!Owner(executable,id)) return false;
            if (!Browser(executable)) return true;
            // A browser can have many tabs. Avoid seeking a hidden unrelated video.
            string song=Compact(track), window=Compact(title);
            return song.Length>=3 && window.Contains(song);
        }

        static void Check(Target window, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!window.IsValid() || Desktop.Foreground()!=window.Handle)
                throw new InvalidOperationException("播放器已切换或失去焦点，已停止。");
            var text=new StringBuilder(512);
            Native.GetWindowText(window.Handle,text,text.Capacity);
            if (text.ToString().Trim()!=window.Name)
                throw new InvalidOperationException("窗口内容已切换，请在目标视频上重新下指令。");
        }

        static async Task<GlobalSystemMediaTransportControlsSession> Select(Target target, CancellationToken token)
        {
            var manager=await Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(),token).ConfigureAwait(false);
            string proc;
            using (var process=Process.GetProcessById((int)target.Pid)) proc=process.ProcessName;
            GlobalSystemMediaTransportControlsSession candidate=null;
            foreach (var session in manager.GetSessions())
            {
                token.ThrowIfCancellationRequested();
                string id=session.SourceAppUserModelId;
                string title="";
                if (!Owner(proc,id)) continue;
                if (Browser(proc))
                {
                    var media=await Wait(session.TryGetMediaPropertiesAsync(),token).ConfigureAwait(false);
                    title=media.Title;
                }
                if (!Matches(proc,id,target.Name,title)) continue;
                if (candidate!=null) return null;
                candidate=session;
            }
            return candidate;
        }

        static string TooLong(PlaybackCommand command,double duration)
        {
            return command+" 超出播放范围（总时长 "+PlaybackCommand.Stamp(duration)+"），未移动进度。";
        }

        static async Task<PlaybackResult> Session(GlobalSystemMediaTransportControlsSession session, Target window,
            PlaybackCommand cmd,CancellationToken token)
        {
            var info=session.GetPlaybackInfo();
            var controls=info.Controls;
            Check(window,token);
            IAsyncOperation<bool> op;
            double seconds=0;
            string action=cmd.ToString();
            if (cmd.IsSeek)
            {
                var line=session.GetTimelineProperties();
                double duration=(line.EndTime-line.StartTime).TotalSeconds;
                double current=(line.Position-line.StartTime).TotalSeconds;
                if (duration<=0) return null;
                if (!cmd.Resolve(current,duration,out seconds)) return PlaybackResult.Skip(TooLong(cmd,duration));
                if (!controls.IsPlaybackPositionEnabled) return null;
                var target=line.StartTime+TimeSpan.FromSeconds(seconds);
                if (line.MaxSeekTime>line.MinSeekTime && (target<line.MinSeekTime || target>line.MaxSeekTime)) return null;
                action="跳到 "+PlaybackCommand.Stamp(seconds);
                Check(window,token);
                op=session.TryChangePlaybackPositionAsync(target.Ticks);
            }
            else if (cmd.Kind==PlaybackCommand.Mode.Play && controls.IsPlayEnabled) op=session.TryPlayAsync();
            else if (cmd.Kind==PlaybackCommand.Mode.Pause && controls.IsPauseEnabled) op=session.TryPauseAsync();
            else if (cmd.Kind==PlaybackCommand.Mode.Rate && controls.IsPlaybackRateEnabled) op=session.TryChangePlaybackRateAsync(cmd.Amount);
            else if (cmd.Kind==PlaybackCommand.Mode.Next && controls.IsNextEnabled) op=session.TrySkipNextAsync();
            else if (cmd.Kind==PlaybackCommand.Mode.Previous && controls.IsPreviousEnabled) op=session.TrySkipPreviousAsync();
            else return null;
            // An acknowledged or uncertain command is never replayed on a different backend.
            try
            {
                if (!await Wait(op,token).ConfigureAwait(false)) return null;
                if (cmd.IsSeek)
                {
                    for (int i=0;i<6;i++)
                    {
                        await Task.Delay(i==0?55:95,token).ConfigureAwait(false);
                        var now=session.GetTimelineProperties();
                        double actual=(now.Position-now.StartTime).TotalSeconds;
                        if (Math.Abs(actual-seconds)<=2)
                            return PlaybackResult.Applied("已跳到 "+PlaybackCommand.Stamp(actual)+"。",true);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
            return PlaybackResult.Applied("已请求"+action+"，播放器未回报结果。",false);
        }

        internal static bool Scale(string name,string hint,double min,double max,double current,out double duration)
        {
            duration=0;
            if (min!=0 || !(max>0) || Double.IsInfinity(max) || current<min || current>max ||
                !Regex.IsMatch(name,@"进度|时间轴|播放位置|进度条|seek|timeline|playback position|playback time|progress",RegexOptions.IgnoreCase) ||
                Regex.IsMatch(name,@"音量|亮度|缓存|下载|volume|brightness|download",RegexOptions.IgnoreCase)) return false;
            var times=Regex.Matches(hint??"", @"(?<!\d)\d{1,4}:[0-5]\d(?::[0-5]\d)?(?!\d)");
            int start,total;
            if (times.Count==2 && PlaybackCommand.ClockValue(times[0].Value,out start) &&
                PlaybackCommand.ClockValue(times[1].Value,out total) && total>0 && Math.Abs(current/max*total-start)<3)
                duration=total;
            else if (times.Count==1 && PlaybackCommand.ClockValue(times[0].Value,out start) && start>2 &&
                Math.Abs(start-current)<1.1 && max>100) duration=max;
            else if (Regex.IsMatch(hint??"", @"^\s*\d+(\.\d+)?\s*(seconds?|秒)\s*$",RegexOptions.IgnoreCase) && max>100)
                duration=max;
            return duration>0;
        }

        static PlaybackResult Slider(Target target, PlaybackCommand cmd,CancellationToken token)
        {
            if (!cmd.IsSeek) return null;
            Check(target,token);
            var root=AutomationElement.FromHandle(target.Handle);
            if (root==null) return null;
            var sliders=root.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Slider));
            RangeValuePattern match=null;
            AutomationElement element=null;
            double duration=0;
            foreach (AutomationElement slider in sliders)
            {
                token.ThrowIfCancellationRequested();
                var info=slider.Current;
                if (info.IsOffscreen || !info.IsEnabled || info.IsPassword || info.BoundingRectangle.Width<100) continue;
                object pattern;
                if (!slider.TryGetCurrentPattern(RangeValuePattern.Pattern,out pattern)) continue;
                var range=(RangeValuePattern)pattern;
                var data=range.Current;
                if (data.IsReadOnly) continue;
                string hint=info.HelpText;
                if (slider.TryGetCurrentPattern(ValuePattern.Pattern,out pattern))
                    hint=((ValuePattern)pattern).Current.Value+" "+hint;
                double max;
                string label=info.Name+" "+info.AutomationId+" "+info.ClassName;
                if (!Scale(label,info.Name+" "+hint,data.Minimum,data.Maximum,data.Value,out max) &&
                    !Scale(label,hint,data.Minimum,data.Maximum,data.Value,out max)) continue;
                if (match!=null) return PlaybackResult.Skip("有多个可调进度条，请先将需要的视频全屏。");
                duration=max;
                match=range;
                element=slider;
            }
            if (match==null) return null;
            var before=match.Current;
            double seconds;
            if (!cmd.Resolve(before.Value/before.Maximum*duration,duration,out seconds)) return PlaybackResult.Skip(TooLong(cmd,duration));
            if (!element.Current.IsEnabled || element.Current.IsOffscreen) return null;
            Check(target,token);
            match.SetValue(seconds/duration*before.Maximum);
            for (int i=0;i<5;i++)
            {
                if (token.WaitHandle.WaitOne(65)) token.ThrowIfCancellationRequested();
                double actual=match.Current.Value/before.Maximum*duration;
                if (Math.Abs(actual-seconds)<=2) return PlaybackResult.Applied("已跳到 "+PlaybackCommand.Stamp(actual)+"。",true);
            }
            return PlaybackResult.Applied("已请求跳到 "+PlaybackCommand.Stamp(seconds)+"，进度条未确认。",false);
        }

        static readonly SemaphoreSlim Gate=new SemaphoreSlim(1,1);
        internal static async Task<PlaybackResult> Run(Target target, PlaybackCommand command, CancellationToken token)
        {
            if (target==null || target.Handle==IntPtr.Zero) return PlaybackResult.Skip("没有找到可操作的前台窗口。请点回视频后重试。","no_window");
            bool bili=Regex.IsMatch(target.Name??"",@"哔哩哔哩|bilibili|B站",RegexOptions.IgnoreCase);
            if (command.Bilibili && !bili) return PlaybackResult.Skip("请切到 B 站视频再说一次，未调整其他播放器。","wrong_site");
            if (!await Gate.WaitAsync(350,token).ConfigureAwait(false)) return PlaybackResult.Skip("正在核对上一条播放指令，请稍后再试。","busy");
            var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
            var work=Task.Run(async delegate {
                try
                {
                    var ct=stop.Token;
                    Check(target,ct);
                    GlobalSystemMediaTransportControlsSession session=null;
                    try { session=await Select(target,ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { }
                    if (session!=null)
                    {
                        var result=await Session(session,target,command,ct).ConfigureAwait(false);
                        if (result!=null) return result.Via("system_media");
                    }
                    var slider=Slider(target,command,ct);
                    if (slider!=null) return slider.Via("slider");
                    ct.ThrowIfCancellationRequested();
                    var fallback=Desktop.TryBili(target,command,ct);
                    if (fallback!=null) return fallback;
                    if (bili && command.Kind==PlaybackCommand.Mode.Absolute)
                        return PlaybackResult.Skip("没有可用的媒体进度接口。请在浏览器里打开 B 站视频页，退出全屏后重试「"+command+"」。","browser_unavailable");
                    return PlaybackResult.Skip("听到「"+command+"」。当前窗口没有可核对的播放控件，请让播放器在前台并显示进度条。","no_timeline");
                }
                catch (OperationCanceledException) { throw; }
                catch (InvalidOperationException ex) { return PlaybackResult.Skip(ex.Message,"invalid_state"); }
                catch (Exception) { return PlaybackResult.Skip("播放器未响应「"+command+"」，请确认媒体可控制。","provider_error"); }
                finally { Gate.Release(); }
            });
            try
            {
                if (await Task.WhenAny(work,Task.Delay(2200,token)).ConfigureAwait(false)!=work)
                {
                    stop.Cancel();
                    token.ThrowIfCancellationRequested();
                    return PlaybackResult.Skip("播放器响应超时，未能确认「"+command+"」。","timeout");
                }
                token.ThrowIfCancellationRequested();
                return await work.ConfigureAwait(false);
            }
            finally { if (work.IsCompleted) stop.Dispose(); else DisposeAfter(work,stop); }
        }

        static async void DisposeAfter(Task work,CancellationTokenSource stop)
        {
            try { await work.ConfigureAwait(false); } catch (Exception) { }
            finally { stop.Dispose(); }
        }
    }
}
