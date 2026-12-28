using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace KoePilot.Windows
{
    // Only the generated slider on this test window is ever passed to the
    // adapter. No key/mouse injection, network, microphone or audio playback.
    internal static class PlayerFixtureTests
    {
        public static int Run()
        {
            var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
            var slider=new Slider { Minimum=0,Maximum=1200,Value=93,Width=430,Height=48 };
            var volume=new Slider { Minimum=0,Maximum=100,Value=42,Width=430,Height=48 };
            AutomationProperties.SetName(slider,"播放进度");
            AutomationProperties.SetName(volume,"音量");
            AutomationProperties.SetHelpText(slider,"01:33 / 20:00");
            AutomationProperties.SetHelpText(volume,"音量 42%");
            slider.ValueChanged+=delegate{AutomationProperties.SetHelpText(slider,PlaybackCommand.Stamp(slider.Value)+" / 20:00");};
            var panel=new StackPanel {Margin=new Thickness(15)};
            panel.Children.Add(new TextBlock{Text="KoePilot • Local test timeline"});
            var bar=new ToolBar();
            var address=new TextBox{Width=315,Text="https://www.bilibili.com/video/BV1Ab4y1J7K4/?p=2&t=7"};
            AutomationProperties.SetName(address,"地址和搜索栏");
            bar.Items.Add(address);
            panel.Children.Add(bar);
            panel.Children.Add(slider);
            panel.Children.Add(volume);
            var w=new Window{Title="KoePilot fixture "+Guid.NewGuid().ToString("N"),Width=500,Height=260,Content=panel,Topmost=true};
            w.Show();
            w.Activate();
            slider.Focus();
            w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,(Action)(async delegate {
                int exit=1;
                try
                {
                    var target=new Target {Handle=new WindowInteropHelper(w).Handle,Name=w.Title,Pid=(uint)Process.GetCurrentProcess().Id};
                    // A topmost WPF window can still be inactive when the runner
                    // is launched from a background console. Request focus for
                    // our own fixture once and retain the foreground check.
                    if (Desktop.Foreground()!=target.Handle) Desktop.BringWindowToFront(target.Handle);
                    for (int i=0;i<120 && Desktop.Foreground()!=target.Handle;i++) await Task.Delay(80);
                    if (Desktop.Foreground()!=target.Handle) throw new Exception("Fixture could not acquire foreground.");
                    foreach (var example in new[] { new { Goal="快进到第十分钟", Expected=600 },
                        new {Goal="快进十秒",Expected=610}, new {Goal="快退半分钟", Expected=580} })
                    {
                        var sw=Stopwatch.StartNew();
                        var result=await Playback.Run(target,PlaybackCommand.Parse(example.Goal),CancellationToken.None);
                        if (!result.Confirmed || Math.Abs(slider.Value-example.Expected)>.1 || volume.Value!=42)
                            throw new Exception("Failed timeline: "+result.Message+" slider="+slider.Value);
                        Console.WriteLine("Verified "+example.Goal+" -> "+PlaybackCommand.Stamp(slider.Value)+" in "+sw.ElapsedMilliseconds+" ms");
                    }
                    var mismatch=await Playback.Run(target,PlaybackCommand.Parse("帮我把 B 站快进到第十分钟"),CancellationToken.None);
                    if (mismatch.Sent || Math.Abs(slider.Value-580)>.1) throw new Exception("Wrong Bili target");
                    var denied=await Playback.Run(target,PlaybackCommand.Parse("跳到第三十分钟"),CancellationToken.None);
                    if (denied.Sent || Math.Abs(slider.Value-580)>.1) throw new Exception("Out of range seek");
                    slider.Focus();
                    int confirmations=0;
                    var bili=await Task.Run(()=>Desktop.SubmitTimeLink(target,PlaybackCommand.Parse("快进到第十分钟"),
                        CancellationToken.None,()=>confirmations++));
                    if (bili==null || !bili.Sent || confirmations!=1 || address.Text!="https://www.bilibili.com/video/BV1Ab4y1J7K4/?p=2&t=600")
                        throw new Exception("Bili address handoff failed. "+(bili==null?"no toolbar":bili.Message));
                    var editing=await Task.Run(()=>Desktop.SubmitTimeLink(target,PlaybackCommand.Parse("跳到两分钟"),
                        CancellationToken.None,()=>confirmations++));
                    if (editing==null || editing.Sent || confirmations!=1) throw new Exception("Bili interrupted an edit");
                    Console.WriteLine("Bili: real UI Automation toolbar round trip, p=2&t=600, no browser navigation, editing guard passed.");
                    exit=0;
                }
                catch(Exception ex){Console.Error.WriteLine(ex);}
                finally { w.Close(); app.Shutdown(exit); }
            }));
            return app.Run();
        }
    }
}
