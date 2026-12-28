using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    internal static partial class Desktop
    {
        internal static PlaybackResult OfflineHandoff(Target window,string localFile,Action confirm)
        {
            return Handoff(window,PlaybackCommand.Parse("快进到第十分钟"),CancellationToken.None,confirm,(value,at) =>
            {
                return value==localFile || value==localFile.Substring(8) ? localFile+"?p=2&t="+at : null;
            });
        }
    }

    // Optional integration check. Only a unique offline Chrome instance opened by
    // this test can be targeted. No installed profile, real site, or input injection.
    internal static class BrowserFixtureTests
    {
        public static int Run()
        {
            var chrome=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"Google\Chrome\Application\chrome.exe");
            if (!File.Exists(chrome)) { Console.Error.WriteLine("Chrome x64 is required."); return 2; }
            string tag="KoePilot-"+Guid.NewGuid().ToString("N");
            string dir=Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"..","obj",tag));
            Directory.CreateDirectory(dir);
            string file=Path.Combine(dir,"player.html");
            File.WriteAllText(file,"<!doctype html><meta charset=utf-8><title>"+tag+" - 哔哩哔哩</title>"+
                "<p>KoePilot — offline / UI Automation</p><input type=range min=0 max=1200 value=93 style='width:430px' "+
                "aria-label='播放进度 01:33 / 20:00'><input type=range min=0 max=100 value=42 aria-label='音量'><br>"+
                "<button style='width:150px;height:46px' onclick='this.innerText=String(++window.count)'>设置</button>"+
                "<button>更多</button><button>更多</button><script>window.count=0</script>"+
                "<br><input type=search aria-label='站内搜索' value='中文测试' style='width:200px'>");
            var start=new ProcessStartInfo(chrome,"--user-data-dir=\""+dir+"\\data\" --no-first-run "+
                "--disable-sync --no-default-browser-check --disable-background-networking --disable-component-update "+
                "--disable-extensions --disable-default-apps --disable-background-mode --no-proxy-server "+
                "--host-resolver-rules=\"MAP * ~NOTFOUND\" --force-renderer-accessibility --window-size=820,400 \""+
                new Uri(file).AbsoluteUri+"\""){UseShellExecute=false};
            using (var process=Process.Start(start))
            {
                try
                {
                    Target target=null;
                    bool requestedFocus=false;
                    for (int i=0;i<90 && target==null;i++)
                    {
                        Thread.Sleep(110);
                        if (process.HasExited) break;
                        var candidate=Target.Available().SingleOrDefault(t=>t.Pid==process.Id &&
                            t.Name.StartsWith(tag,StringComparison.Ordinal));
                        if (candidate==null || !candidate.IsValid()) continue;
                        if (Desktop.Foreground()==candidate.Handle) target=candidate;
                        else if (!requestedFocus)
                        {
                            requestedFocus=true;
                            Desktop.BringWindowToFront(candidate.Handle);
                        }
                    }
                    if (target==null) throw new Exception("The isolated Chrome test window is not foreground.");
                    Thread.Sleep(350);
                    if (!target.IsValid() || Desktop.Foreground()!=target.Handle)
                        throw new Exception("The isolated Chrome test window lost focus.");
                    var root=AutomationElement.FromHandle(target.Handle);
                    var fields=root.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Edit));
                    bool address=false;
                    foreach (AutomationElement field in fields)
                    {
                        object pattern;
                        if (!Desktop.BrowserToolbar(field,target) || !field.TryGetCurrentPattern(ValuePattern.Pattern,out pattern)) continue;
                        var value=(ValuePattern)pattern;
                        address=!value.Current.IsReadOnly && value.Current.Value.Contains(tag);
                        if (address) break;
                    }
                    if (!address)
                        throw new Exception("Could not identify the editable address bar in the isolated browser.");
                    Console.WriteLine("Chrome: native toolbar and writable address identified outside document.");
                    var sw=Stopwatch.StartNew();
                    var result=Playback.Run(target,PlaybackCommand.Parse("把B站视频快进到第十分钟"),CancellationToken.None).GetAwaiter().GetResult();
                    if (!result.Confirmed || !result.Message.Contains("10:00")) throw new Exception(result.Message);
                    Console.WriteLine("Chrome: verified 01:33 -> 10:00 via native HTML range in "+sw.ElapsedMilliseconds+" ms.");
                    sw.Restart();
                    var button=QuickButton.Prepare("帮我点一下设置",CancellationToken.None);
                    if (button==null || !button.Lookup.Wait(1200) || button.Lookup.Result==null || button.Lookup.Result.Ambiguous)
                        throw new Exception("Unique native button missing from Chrome.");
                    long probe=sw.ElapsedMilliseconds;
                    if (root.FindFirst(TreeScope.Descendants,new PropertyCondition(AutomationElement.NameProperty,"设置"))==null)
                        throw new Exception("Preflight should not activate.");
                    sw.Restart();
                    string error=button.InvokeAsync(button.Lookup.Result,CancellationToken.None).GetAwaiter().GetResult();
                    if (error!="") throw new Exception("Button invocation failed: "+error);
                    for(int i=0;i<12;i++)
                    {
                        if(root.FindFirst(TreeScope.Descendants,new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button),
                            new PropertyCondition(AutomationElement.NameProperty,"1")))!=null) break;
                        if(i==11) throw new Exception("Button invocation was not observed.");
                        Thread.Sleep(35);
                    }
                    Console.WriteLine("Chrome: local button located in "+probe+" ms, invoked and read back in "+sw.ElapsedMilliseconds+" ms.");
                    var many=QuickButton.Prepare("点击更多",CancellationToken.None);
                    if (many==null || !many.Lookup.Wait(1200) || many.Lookup.Result==null || !many.Lookup.Result.Ambiguous)
                        throw new Exception("Duplicate labels were not detected.");
                    Console.WriteLine("Chrome: duplicate visible buttons withheld.");
                    int submissions=0;
                    var fileTest=Desktop.OfflineHandoff(target,new Uri(file).AbsoluteUri,()=>submissions++);
                    if(fileTest==null || !fileTest.Sent || submissions!=1)
                        throw new Exception("Chrome time link not verified: "+(fileTest==null ? "null" : fileTest.Route));
                    Console.WriteLine("Chrome: focus, update and double readback verified on local file. No Enter injected.");

                    // Leave this last: navigation must refuse a focused text editor.
                    var search=root.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.NameProperty,"站内搜索"));
                    if(search==null || Desktop.Foreground()!=target.Handle || !target.IsValid())
                        throw new Exception("Isolated page search field missing or no longer foreground.");
                    search.SetFocus();
                    for(int i=0;i<12 && !search.Current.HasKeyboardFocus;i++) Thread.Sleep(35);
                    var bound=Desktop.BindSearchField(target,true,false,null);
                    var text=SearchHelper.ReadEdit(bound);
                    if(!search.GetRuntimeId().SequenceEqual(bound.GetRuntimeId()) ||
                        text==null || !SearchHelper.QueryMatches(text.Value,"中文测试"))
                        throw new Exception("Could not verify Chinese text in the isolated page search field.");
                    Console.WriteLine("Chrome: page search field identified and Chinese text read back without keyboard input.");
                    return 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
                finally
                {
                    if (!process.HasExited) { process.CloseMainWindow(); process.WaitForExit(2500); }
                }
            }
        }
    }
}
