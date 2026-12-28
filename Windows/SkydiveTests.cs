using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    internal static class SkydiveTests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("Skydive test failed: " + name);
        }

        public static void RunUnit()
        {
            foreach (string phrase in new[]{"帮我把这个网页全屏","帮我打开B站好吗？","请问能不能帮我点右边那个？","查找","快进到第十分钟","把页面往下翻一点","在B站里搜周杰伦","音乐声音调低一点","选第二个","把这个窗口最大化","帮我整理桌面图标","请帮我换成两倍速"})
                Check(SkydiveVoice.ShouldAutoExecute(phrase), "natural command "+phrase);
            foreach (string phrase in new[]{"不要快进到第十分钟","怎么打开B站","你知道怎么全屏吗","已经打开浏览器了","不用滚动","别点那个","帮我讲个笑话","能听见吗","为什么没反应","谢谢"})
                Check(!SkydiveVoice.ShouldAutoExecute(phrase), "no action "+phrase);
            foreach (string text in new[]{"B 站搜猫咪","帮我在 B 站搜钢琴曲","哔哩哔哩找一下教程","小红书搜一下杭州攻略"})
                Check(SkydiveVoice.IsInPageSearchRequest(text) && SkydiveVoice.ShouldAutoExecute(text),"site search "+text);
            Check(!SkydiveVoice.IsInPageSearchRequest("B站搜索结果怎么样") && !SkydiveVoice.ShouldAutoExecute("B站搜过了"),"reported search");
            Check(SkydiveVoice.ShouldAutoExecute("帮我把弹幕关了",true) && SkydiveVoice.ShouldAutoExecute("把字幕关了",true) &&
                !SkydiveVoice.ShouldAutoExecute("我已经把弹幕关了") && !SkydiveVoice.ShouldAutoExecute("把字幕关了？"),"media command vs report");
            Check(Utterance.Observe("这页写的什么？") && Utterance.Observe("解释下这个报错"),"visual questions");
            Check(PanelController.OpenRequest("帮我打开B站。")=="B站" && PanelController.OpenRequest("打开B站搜天气")==null,"exact local open");
            Check(PanelController.OpenRequest("能不能帮我打开 B 站？")=="B站" && PanelController.OpenRequest("刚才打开B站了吗？")==null,"spoken local open");
            Check(SkydiveVoice.ShouldAutoExecute("帮我点左下角",true) && SkydiveVoice.ShouldAutoExecute("打开评论区"),"intentional navigation");
            Check(SkydiveVoice.ShouldAutoExecute("视频全屏",true) && !SkydiveVoice.ShouldAutoExecute("点击购买",true),"media guard");
            foreach (string command in new[]{"点一下全屏","点击字幕","点一下倍速按钮","点弹幕","点击网页全屏","点一下清晰度"})
                Check(SkydiveVoice.IsDirectMediaRequest(command) && SkydiveVoice.ShouldAutoExecute(command,true),"external player "+command);
            foreach (string command in new[]{"点一下设置","点一下全屏然后购买","别点字幕","怎么点全屏","家人们点一下全屏"})
                Check(!SkydiveVoice.IsDirectMediaRequest(command) && !SkydiveVoice.ShouldAutoExecute(command,true),"external guard "+command);
            Check(SpokenRevision.Resolve("快进到第十分钟，哦不对，改成第十二分钟")=="跳到第十二分钟","revise absolute seek");
            Check(SpokenRevision.Resolve("不对，第十二分钟","快进到")=="快进到第十二分钟" &&
                SpokenRevision.Resolve("不对，是第十二分钟","B站跳到")=="B站跳到第十二分钟","revise split timestamp");
            Check(SpokenRevision.Resolve("不对，第十二分钟")=="" &&
                SpokenRevision.Resolve("不对，别跳了","跳到")=="" &&
                SpokenRevision.Resolve("不对，第十二分钟然后点设置","跳到")=="","never infer an unrelated seek");
            Check(SpokenRevision.Resolve("快进到第十分钟，不对，打开记事本")=="打开记事本","switch away from seek");
            Check(SpokenRevision.Resolve("帮我打开B站，不对，打开记事本")=="打开记事本","replace app");
            Check(SpokenRevision.Resolve("快进到第十分钟，不对，别跳了")=="","retracted seek");
            Check(SpokenRevision.Resolve("打开B站，不对，删除文件")=="","no expanded authority");
            Check(!SpokenRevision.PauseNow("帮我搜索不对称") && !SpokenRevision.PauseNow("输入「不对」"),"dictation is data");
            Check(SpokenRevision.PauseNow("停停停！") && SpokenRevision.Finish("好了，谢谢！") && !SpokenRevision.Finish("好了再打开浏览器"),"spoken end");
            Check(QuickButton.Label("帮我点一下「设置」按钮")=="设置" && QuickButton.Label("点一下设置然后发送")==null &&
                QuickButton.Label("点一下删除")==null && QuickButton.Label("怎么点设置")==null,"exact local button only");
            var gate = new TranscriptGate();
            gate.Start("1");
            Check(gate.Accept("1",false) && gate.Accept("1",true) && !gate.Accept("1",true),"final once");
            gate.Start("2");
            gate.Start("3");
            Check(!gate.Accept("2",true) && gate.Accept("3",true),"discard superseded transcript");
            Check(!gate.Start("2") && gate.Start("") && gate.Accept("",true,"快进十秒") &&
                !gate.Accept("",true,"快进十秒") && gate.Accept("",true,"快退三秒") && gate.Start("") &&
                gate.Accept("",true,"快退三秒"),"no-id replay, distinct instruction and intentional repeat");
            string heard;
            bool began;
            gate.Start("cancel");
            gate.Abandon();
            Check(!gate.Accept("cancel",true,"快进到第十分钟") && gate.Accept("next",true,"快进十秒"),"skip late final after stop");
            gate.Abandon();
            Check(gate.Accept("",true,"快退三秒"),"stop after final does not eat next unkeyed request");
            Check(gate.Receive(new RealtimeEvent {Kind=RealtimeEventKind.SpeechStopped,ItemId="late"},out began,out heard) &&
                began,"stop without onset arms timeout");
            gate.Abandon();
            Check(gate.Accept("fresh",true,"下一首") && !gate.Accept("late",true,"快进十秒"),"different ID without onset after deadline");
            Check(gate.Receive(new RealtimeEvent {Kind=RealtimeEventKind.UserTranscriptDelta,Text="快进到"},out began,out heard)
                && began && heard=="快进到","implicit turn from first partial");
            gate.Abandon();
            Check(!gate.Accept("",true,"快进到第十分钟") && gate.Accept("",true,"快退三秒"),"unkeyed abandoned final and recovery");
            gate.Start("");
            gate.Abandon();
            Check(gate.Start("") && gate.Accept("",true,"快退三秒"),"new onset after anonymous stop");
            gate.Start("now");
            Check(!gate.Receive(new RealtimeEvent {Kind=RealtimeEventKind.SpeechStopped,ItemId="late"},out began,out heard) &&
                gate.Accept("now",true,"快进到第十分钟"),"stale speech stop ignored");
            var apps = AppCatalog.Discover(true);
            Check(apps.Count > 0, "discovered installed apps");
            Check(!apps.Any(a => a.Name.IndexOf("PowerShell", StringComparison.OrdinalIgnoreCase) >= 0), "blocked powershell");
            Check(AppCatalog.FindKnownWebUrl("抖音") == "https://www.douyin.com", "douyin web fallback");
            Check(AppCatalog.FindKnownWebUrl("B站") == "https://www.bilibili.com", "bilibili web fallback");
            Check(AppCatalog.ValidateSafeWebUrl("https://www.douyin.com").Host == "www.douyin.com", "safe https url");
            foreach (string bad in new[] { "http://www.douyin.com", "javascript:alert(1)", "file:///c:/windows/win.ini", "ms-settings:display" })
            {
                bool rejected = false;
                try { AppCatalog.ValidateSafeWebUrl(bad); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "rejected bad url: " + bad);
            }

            // Tolerant Vision.Parse checks (thinking tags, whole floats, null label, open_url)
            string thinkJson = new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { message = new { content =
                    "<think>opening douyin</think>{\"message\":\"打开抖音网页\",\"action\":{\"kind\":\"open_url\",\"url\":\"https://www.douyin.com\",\"label\":null}}" } } }
            });
            var d1 = Vision.Parse(thinkJson, false);
            Check(d1.Action.Kind == "open_url" && d1.Action.Text == "https://www.douyin.com/", "think + open_url + null label");

            string wholeFloatJson = new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { message = new { content =
                    "{\"message\":\"点按钮\",\"action\":{\"kind\":\"click\",\"x\":500.0,\"y\":300.0}}" } } }
            });
            var d2 = Vision.Parse(wholeFloatJson, false);
            Check(d2.Action.Kind == "click" && d2.Action.X == 500 && d2.Action.Y == 300, "whole-number float coords");

            Check(SkydiveVoice.ShouldAutoExecute("打开抖音"), "voice auto open douyin");
            Check(SkydiveVoice.ShouldAutoExecute("帮我搜一下今天的天气"), "voice auto search");
        }

        // Real end-to-end Windows 11 Skydive integration test (--skydive-test):
        // Uses a dedicated local test window + loopback LLM to verify real CaptureScreen,
        // AppCatalog prompt injection, self-recovery from missing app, real smooth cursor glide,
        // real click, real Chinese SendInput typing into the test textbox, and live voice echo immunity + spoken stop.
        public static int RunEndToEnd(ActionSpeed speed)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var server = new TcpListener(IPAddress.Loopback, 0);
            var path = Path.Combine(Path.GetTempPath(), "KoePilot-Skydive-" + Guid.NewGuid().ToString("N") + ".dat");
            server.Start();
            try
            {
                string fastUrl = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                Console.WriteLine("Skydive E2E: " + speed);
                new Preferences {
                    ActionSpeed = speed,
                    Url = fastUrl,
                    Model = "qwen-local-fast",
                    LiveUrl = "http://127.0.0.1:8080/api/v1/webrtc/realtime",
                    LiveModel = "local-omni"
                }.Save(path);

                var box = new TextBox {
                    Width = 360, Height = 56, FontSize = 12, Margin = new Thickness(0, 180, 0, 24),
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                var other = new TextBox { Width = 240, Height = 42 };
                // Keep unrelated desktop motion out of the completion signal. The
                // search fixture renders a result only after the actual Enter.
                var result = new TextBlock {
                    FontSize = 36, TextAlignment = TextAlignment.Center, Foreground = Brushes.White,
                    Padding = new Thickness(40), Background = Brushes.DarkSlateBlue, Visibility = Visibility.Collapsed
                };
                var targetWin = new Window {
                    Title = "KoePilot Skydive 实测窗口",
                    WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized, Left = 0, Top = 0,
                    Background = Brushes.White,
                    Content = new StackPanel { Children = { box, other, result } }
                };
                targetWin.Show();
                targetWin.Activate();

                int exitCode = 1;
                using (var controller = new PanelController(path))
                {
                    var targetHandle = new System.Windows.Interop.WindowInteropHelper(targetWin).Handle;
                    var clicked = new ManualResetEventSlim();
                    var typed = new ManualResetEventSlim();
                    int batchMode = 0, enterAllowed = 0, dispatched = 0;
                    controller.DispatchTask = (frame, action, token, hint) => {
                        Check(frame.CapturedForeground == targetHandle && Desktop.Foreground() == targetHandle,
                            "input target must be the fixture window");
                        Check(frame.Speed == speed, "speed should reach desktop input");
                        if (Volatile.Read(ref batchMode) != 0 && action.Kind == "key" && action.Key == "enter")
                            Check(Volatile.Read(ref enterAllowed) == 1, "early Enter before final usage");
                        Desktop.ExecuteAuto(frame, action, token, targetHandle);
                        if (Volatile.Read(ref batchMode) == 0) return;
                        Interlocked.Increment(ref dispatched);
                        if (action.Kind == "click") clicked.Set();
                        if (action.Kind == "type") typed.Set();
                        int mode = Volatile.Read(ref batchMode);
                        if (mode == 2 && action.Kind == "click") box.Dispatcher.Invoke(() => other.Focus());
                        if (mode == 3 && action.Kind == "type") box.Dispatcher.Invoke(() => {
                            Check(box.Text == "1111", "all characters must arrive before the simulated edit");
                            box.Text = "已被修改";
                        });
                    };
                    FakeRtcBridge fakeBridge = null;
                    controller.ConfirmDialog = (t, b) => true;
                    controller.LiveFactory = p => {
                        fakeBridge = new FakeRtcBridge();
                        fakeBridge.OnStarted = b => b.EmitOffer("v=0\r\na=candidate:1\r\n");
                        fakeBridge.OnAnswer = (b, sdp) => {
                            b.EmitOpened();
                            b.EmitMessage("{\"type\":\"session.created\",\"session\":{\"id\":\"s-sky\"}}");
                        };
                        fakeBridge.OnSend = (b, msg) => {
                            if (msg.Contains("\"session.update\""))
                                b.EmitMessage("{\"type\":\"session.updated\",\"session\":{\"id\":\"s-sky\"}}");
                        };
                        return new LiveSession(p, fakeBridge, (o, ct) => Task.FromResult("v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\n"));
                    };

                    controller.Start();
                    var view = controller.View;
                    var status = (TextBlock)view.FindName("Status");

                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        try
                        {
                            await Task.Delay(300);
                            targetWin.Activate();
                            Desktop.BringWindowToFront(targetHandle);
                            await Task.Delay(150);
                            Check(Desktop.Foreground() == targetHandle, "input fixture focus");
                            var pointerHome = System.Windows.Forms.Cursor.Position;

                            // Compute normalized 0..1000 screen coordinates of the center of our test TextBox
                            var screenBounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                            Point tl = box.PointToScreen(new Point(0, 0));
                            Point br = box.PointToScreen(new Point(box.ActualWidth, box.ActualHeight));
                            int cx = (int)Math.Round(((tl.X + br.X) / 2.0 - screenBounds.Left) * 1000.0 / (screenBounds.Width - 1));
                            int cy = (int)Math.Round(((tl.Y + br.Y) / 2.0 - screenBounds.Top) * 1000.0 / (screenBounds.Height - 1));

                            controller.OpenLauncher();
                            ((TextBox)view.FindName("Prompt")).Text = "在测试框输入你好抖音";

                            var bodies = new List<string>();
                            var script = new[] {
                                // Step 1: intentionally fail open_app on non-existent app to prove self-recovery!
                                "{\"message\":\"尝试打开应用\",\"action\":{\"kind\":\"open_app\",\"text\":\"不存在测试应用XYZ\"}}",
                                // Step 2: real smooth mouse glide + click on test TextBox!
                                "{\"message\":\"点击输入框\",\"action\":{\"kind\":\"click\",\"x\":" + cx + ",\"y\":" + cy + ",\"label\":\"输入框\"}}",
                                // Step 3: real Chinese Unicode SendInput typing!
                                "{\"message\":\"输入测试文字\",\"action\":{\"kind\":\"type\",\"text\":\"你好抖音\"}}",
                                // Step 4: finish cleanly with current-screen proof (done without evidence is now rejected when actions ran)!
                                "{\"message\":\"已完成输入\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"测试输入框已显示你好抖音\"}}"
                            };
                            var serverTask = Task.Run(() => {
                                foreach (string content in script) bodies.Add(Reply(server, content));
                            });

                            var startBtn = (Button)view.FindName("Start");
                            startBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                            for (int i = 0; i < 150 && status.Text != "已回复"; i++) await Task.Delay(100);
                            Check(status.Text == "已回复", "expected 已回复, got " + status.Text + " / " + ((TextBlock)view.FindName("Notice")).Text);
                            await serverTask;
                            Check(bodies.Count == 4 && bodies[0].Contains("本机已安装应用："), "app catalog sent to model");
                            Check(bodies[1].Contains("未能执行"), "self-recovery fed back error to step 2");
                            Check(box.Text == "你好抖音", "real click + Chinese type failed, box.Text='" + box.Text + "'");
                            var pointerAfter = System.Windows.Forms.Cursor.Position;
                            Check(Math.Abs(pointerAfter.X - pointerHome.X) <= 2 && Math.Abs(pointerAfter.Y - pointerHome.Y) <= 2,
                                "pointer was not returned to the user's home position (home=" + pointerHome + ", now=" + pointerAfter + ")");

                            // Regression E2E: pre-filled search box ("仙逆" -> "死亡笔记") without UIA "搜索" name + unsolicited close block!
                            box.Text = "仙逆";
                            bool enterSubmitted = false;
                            box.PreviewKeyDown += (s, ke) => {
                                if (ke.Key != System.Windows.Input.Key.Enter) return;
                                enterSubmitted = true;
                                result.Text = "已提交搜索  " + box.Text;
                                result.Visibility = Visibility.Visible;
                            };
                            targetWin.Activate();
                            await Task.Delay(120);

                            controller.OpenLauncher();
                            ((TextBox)view.FindName("Prompt")).Text = "在当前界面搜索死亡笔记";
                            var searchBodies = new List<string>();
                            var searchScript = new[] {
                                // Step 1: rogue close attempt during search task -> must be intercepted without closing targetWin!
                                "{\"message\":\"尝试关窗排障\",\"action\":{\"kind\":\"close\",\"close_target\":\"window\"}}",
                                // Step 2: coordinate-targeted search replaces "仙逆" with "死亡笔记" and presses Enter!
                                "{\"message\":\"在搜索框搜索死亡笔记\",\"action\":{\"kind\":\"search\",\"text\":\"死亡笔记\",\"scope\":\"page\",\"x\":" + cx + ",\"y\":" + cy + "}}",
                                // The title contains 笔记, so OutcomeGoal requests
                                // a separate screenshot and audit after the claim.
                                "{\"message\":\"已完成搜索死亡笔记\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"搜索框已输入死亡笔记并提交\"}}",
                                "{\"verdict\":\"verified\",\"evidence\":\"界面显示已提交搜索死亡笔记\",\"remaining\":\"\"}"
                            };
                            var searchServerTask = Task.Run(() => {
                                foreach (string content in searchScript) searchBodies.Add(Reply(server, content));
                            });
                            ((Button)view.FindName("Start")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            for (int i = 0; i < 150 && status.Text != "已回复"; i++) await Task.Delay(100);
                            Check(status.Text == "已回复", "search E2E expected 已回复, got " + status.Text + " / " + ((TextBlock)view.FindName("Notice")).Text);
                            await searchServerTask;
                            Check(targetWin.IsVisible, "unsolicited close was NOT blocked — targetWin got closed!");
                            Check(searchBodies.Count == 4 && searchBodies[1].Contains("并未要求关闭窗口"), "unsolicited close interception feedback sent to model");
                            Check(searchBodies[3].Contains("done_audit") && searchBodies[3].Contains("死亡笔记") &&
                                controller.TaskState.Current.Phase == LiveTaskPhase.Completed, "search completion must pass independent audit");
                            Check(box.Text == "死亡笔记" && enterSubmitted && result.Text == "已提交搜索  死亡笔记",
                                "coordinate search must submit the replaced query with Enter");

                            // The server will not send the next step until real input has reached
                            // this window. Buffering the whole batch would deadlock the fixture.
                            box.Clear();
                            result.Visibility = Visibility.Collapsed;
                            enterSubmitted = false;
                            Volatile.Write(ref batchMode, 1);
                            targetWin.Activate();
                            Desktop.BringWindowToFront(targetHandle);
                            await Task.Delay(120);
                            controller.OpenLauncher();
                            ((TextBox)view.FindName("Prompt")).Text = "在当前窗口搜索杭州天气";
                            var usageBefore = CostLedger.Current.Summary();
                            var batchServer = Task.Run(() => {
                                string request = Reply(server, null, 0, stream => {
                                    WriteWire(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
                                    SendDelta(stream,"{\"message\":\"输入搜索词\",\"steps\":[{\"kind\":\"click\",\"x\":" + cx);
                                    SendDelta(stream,",\"y\":" + cy + "}");
                                    Check(clicked.Wait(5500), "click must precede type delta");
                                    SendDelta(stream,",{\"kind\":\"type\",\"text\":\"杭州");
                                    SendDelta(stream,"天气\"}");
                                    Check(typed.Wait(5500), "type must precede key delta");
                                    SendDelta(stream,",{\"kind\":\"key\",\"key\":\"enter\"}]}");
                                    Thread.Sleep(420);
                                    WriteWire(stream,"data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
                                    Thread.Sleep(90);
                                    Volatile.Write(ref enterAllowed, 1);
                                    WriteWire(stream,"data: {\"choices\":[],\"usage\":{\"prompt_tokens\":123,\"completion_tokens\":17,\"total_tokens\":140}}\n\ndata: [DONE]\n\n");
                                });
                                Check(request.Contains("受限批次") && request.Contains("include_usage"), "batch prompt and stream options");
                                Reply(server, "{\"message\":\"完成搜索\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"窗口显示已提交搜索杭州天气\"}}");
                            });
                            startBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            for (int i = 0; i < 170 && status.Text != "已回复" && !batchServer.IsFaulted; i++) await Task.Delay(100);
                            if (batchServer.IsFaulted) await batchServer;
                            Check(status.Text == "已回复", "batch E2E got " + status.Text + " / " + ((TextBlock)view.FindName("Notice")).Text);
                            await batchServer;
                            var usageAfter = CostLedger.Current.Summary();
                            Check(usageAfter.TotalPrompt == usageBefore.TotalPrompt + 123 &&
                                usageAfter.TotalCompletion == usageBefore.TotalCompletion + 17 &&
                                usageAfter.TotalCalls == usageBefore.TotalCalls + 1, "one usage record per batch");
                            Check(dispatched == 3 && box.Text == "杭州天气" && enterSubmitted && result.Text == "已提交搜索  杭州天气",
                                "three real steps exactly once");
                            Volatile.Write(ref batchMode, 0);
                            Console.WriteLine("ActionBatch E2E passed: real early click + type, final Enter, usage once.");

                            // Buffered providers and the streaming path must use the same
                            // guards. Move focus inside one HWND, then change the value.
                            for (int test = 2; test <= 3; test++)
                            {
                                box.Clear();
                                result.Visibility = Visibility.Collapsed;
                                enterSubmitted = false;
                                Volatile.Write(ref dispatched, 0);
                                Volatile.Write(ref batchMode, test);
                                targetWin.Activate();
                                Desktop.BringWindowToFront(targetHandle);
                                await Task.Delay(120);
                                controller.OpenLauncher();
                                ((TextBox)view.FindName("Prompt")).Text = "在当前窗口搜索1111";
                                var blocked = Task.Run(() => Reply(server, "{\"message\":\"搜索数字\",\"steps\":[" +
                                    "{\"kind\":\"click\",\"x\":" + cx + ",\"y\":" + cy + "}," +
                                    "{\"kind\":\"type\",\"text\":\"1111\"},{\"kind\":\"key\",\"key\":\"enter\"}]}"));
                                startBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                for (int i = 0; i < 80 && status.Text != "已回复"; i++) await Task.Delay(100);
                                await blocked;
                                Check(status.Text == "已回复" && dispatched == test - 1 && !enterSubmitted && other.Text == "" &&
                                    (test == 2 ? box.Text == "" : box.Text == "已被修改"), "discard batch on edit change " + test +
                                    ", status=" + status.Text + ", dispatched=" + dispatched + ", submitted=" + enterSubmitted +
                                    ", other length=" + other.Text.Length + ", field length=" + box.Text.Length +
                                    ", trailing input=" + box.Text.EndsWith("1"));
                            }
                            Volatile.Write(ref batchMode, 0);
                            Console.WriteLine("ActionBatch guards passed: switched control before type, changed text before Enter.");

                            for (int variant = 0; variant < 2; variant++)
                            {
                                bool tab = variant == 0;
                                result.Visibility = Visibility.Collapsed;
                                box.Text = tab ? "" : "old";
                                other.Clear();
                                enterSubmitted = false;
                                targetWin.Activate();
                                Desktop.BringWindowToFront(targetHandle);
                                await Task.Delay(120);
                                Volatile.Write(ref dispatched, 0);
                                Volatile.Write(ref batchMode, 4);
                                string tail = tab ?
                                    "{\"kind\":\"type\",\"text\":\"one\"},{\"kind\":\"key\",\"key\":\"tab\"},{\"kind\":\"type\",\"text\":\"two\"}" :
                                    "{\"kind\":\"key\",\"key\":\"ctrl+a\"},{\"kind\":\"type\",\"text\":\"new\"},{\"kind\":\"key\",\"key\":\"enter\"}";
                                var form = Task.Run(() => {
                                    Reply(server, "{\"message\":\"填写\",\"steps\":[{\"kind\":\"click\",\"x\":" + cx +
                                        ",\"y\":" + cy + "}," + tail + "]}");
                                    Reply(server, "{\"message\":\"填写完毕\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"文本框显示新内容\"}}");
                                });
                                controller.LaunchAutoGoal(tab ? "在两个输入框填入 one 和 two" : "在当前窗口重填搜索词 new 并回车");
                                for (int i=0; i<120 && status.Text!="已回复"; i++) await Task.Delay(80);
                                Check(form.IsCompleted && status.Text=="已回复" && dispatched==4 &&
                                    (tab ? box.Text=="one" && other.Text=="two" && !enterSubmitted :
                                        box.Text=="new" && other.Text=="" && enterSubmitted),
                                    "real form " + (tab ? "TAB" : "replace") + " steps=" + dispatched +
                                    " result=" + controller.TaskState.Current.Result);
                                await form;
                            }
                            Volatile.Write(ref batchMode, 0);
                            Console.WriteLine("Real form passed: verified Tab to a second field and Ctrl+A replacement with one Enter.");

                            // Start Live directly from compact Skydive capsule mic button & verify voice auto-execution + echo immunity + spoken stop!
                            ((Button)view.FindName("LiveToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            for (int i = 0; i < 80 && status.Text != "实时通话中"; i++) await Task.Delay(80);
                            Check(status.Text == "实时通话中", "live call ready, got " + status.Text + " / " + ((TextBlock)view.FindName("Notice")).Text);
                            int escapes = 0;
                            targetWin.PreviewKeyDown += (sender, ke) => {
                                if (ke.Key == System.Windows.Input.Key.Escape) escapes++;
                            };
                            targetWin.Activate();
                            Desktop.BringWindowToFront(targetHandle);
                            box.Focus();
                            await Task.Delay(120);
                            Check(Desktop.Foreground()==targetHandle && box.IsKeyboardFocused, "safe escape target");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"sky-esc\",\"transcript\":\"按ESC\"}");
                            await Task.Delay(250);
                            Check(escapes == 1, "local voice Escape must deliver one real key");
                            Console.WriteLine("Voice: one explicit Escape delivered to the idle fixture.");

                            // Start slow mock reply for step 1 so we can test echo immunity & spoken stop mid-AutoRun
                            var slowReply = Task.Run(() => Reply(server, "{\"message\":\"等待\",\"action\":{\"kind\":\"wait\",\"ms\":1500}}", 600));
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"transcript\":\"打开抖音并搜索天气\"}");
                            for (int i = 0; i < 60 && status.Text != "自动操控中"; i++) await Task.Delay(50);
                            Check(status.Text == "自动操控中", "voice command auto-launched Skydive AutoRun");

                            // Raw echo / LocalSpeech blip must NOT kill AutoRun!
                            fakeBridge.EmitLocalSpeech();
                            await Task.Delay(120);
                            Check(status.Text == "自动操控中", "raw echo blip killed AutoRun!");

                            // Explicit spoken stop MUST immediately stop AutoRun!
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.text\",\"text\":\"停下\",\"stash\":\"\"}");
                            for (int i = 0; i < 40 && status.Text == "自动操控中"; i++) await Task.Delay(50);
                            Check(status.Text != "自动操控中", "spoken 停下 did not stop AutoRun");
                            await Task.WhenAny(slowReply, Task.Delay(1500));

                            ((Button)view.FindName("StopOrHide")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                            // Verify real Desktop.ExecuteClose closes the active foreground window!
                            var closeTestWin = new Window {
                                Title = "KoePilot Close 实测窗口",
                                Width = 320, Height = 140, Left = 200, Top = 200,
                                Background = Brushes.White
                            };
                            closeTestWin.Show();
                            closeTestWin.Activate();
                            await Task.Delay(200);
                            var closeHandle = new System.Windows.Interop.WindowInteropHelper(closeTestWin).Handle;
                            Check(closeHandle != IntPtr.Zero && Desktop.Foreground() == closeHandle, "close fixture focus");
                            bool closed = await Task.Run(() => Desktop.ExecuteClose(closeHandle,
                                new AgentAction { Kind = "close", CloseTarget = "window" }, System.Threading.CancellationToken.None));
                            await Task.Delay(120);
                            Check(closed && !closeTestWin.IsVisible, "real ExecuteClose did not close foreground window");

                            Console.WriteLine("Skydive E2E passed: real CaptureScreen, AppCatalog, self-recovery, smooth mouse glide, real click, real Chinese typing ('你好抖音'), voice auto-launch, echo immunity, spoken stop, and real ExecuteClose verified!");
                            exitCode = 0;
                        }
                        catch (Exception ex) { Console.Error.WriteLine(ex); }
                        finally { targetWin.Close(); app.Shutdown(exitCode); }
                    }));
                    return app.Run();
                }
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally { server.Stop(); if (File.Exists(path)) File.Delete(path); }
        }

        // Opt-in, real desktop integration. Only a scratch tab containing the
        // exact fixture text and a visible, empty Notepad Find box qualify.
        public static int RunNotepadBatch()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var server = new TcpListener(IPAddress.Loopback, 0);
            string path = Path.Combine(Path.GetTempPath(), "KoePilot-Notepad-" + Guid.NewGuid().ToString("N") + ".dat");
            server.Start();
            try
            {
                var handle = Desktop.Foreground();
                var window = AutomationElement.FromHandle(handle);
                int pid = window.Current.ProcessId;
                using (var process = System.Diagnostics.Process.GetProcessById(pid))
                    Check(process.ProcessName.Equals("notepad",StringComparison.OrdinalIgnoreCase), "Notepad must be foreground");
                Check(window.Current.Name.Contains("KoePilot 1111"), "expected scratch tab");
                var doc = window.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                Check(doc != null && ((ValuePattern)doc.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.TrimEnd('\r','\n') == "KoePilot 1111",
                    "expected scratch document without other content");
                var find = window.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "TextBox"),
                    new OrCondition(new PropertyCondition(AutomationElement.NameProperty,"Find"),
                        new PropertyCondition(AutomationElement.NameProperty,"查找"))));
                Check(find != null && !find.Current.IsOffscreen &&
                    String.IsNullOrEmpty(((ValuePattern)find.GetCurrentPattern(ValuePattern.Pattern)).Current.Value), "empty Find box");
                var rect = find.Current.BoundingRectangle;
                var screen = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
                int cx = (int)Math.Round((rect.Left + rect.Width * 0.45 - screen.Left) * 1000 / (screen.Width - 1));
                int cy = (int)Math.Round((rect.Top + rect.Height / 2 - screen.Top) * 1000 / (screen.Height - 1));
                var active = AutomationElement.FocusedElement;
                Check(active != null && find.Current.HasKeyboardFocus && active.GetRuntimeId().SequenceEqual(find.GetRuntimeId()),
                    "focus the empty Find field first");
                new Preferences {
                    Url = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1", Model = "qwen-local-fast",
                    LiveUrl = "http://127.0.0.1:8080/api/v1/webrtc/realtime", LiveModel = "local-omni"
                }.Save(path);
                using (var controller = new PanelController(path))
                using (var clicked = new ManualResetEventSlim())
                using (var typed = new ManualResetEventSlim())
                {
                    int code = 1, count = 0, finished = 0;
                    controller.DispatchTask = (frame, action, token, hint) => {
                        int index = Interlocked.Increment(ref count);
                        Check(frame.CapturedForeground == handle && frame.ProcessId == pid && Desktop.Foreground() == handle &&
                            frame.ActiveBatch != null && frame.ActiveBatch.EditId != null &&
                            frame.ActiveBatch.EditId.SequenceEqual(find.GetRuntimeId()), "bound Notepad Find target");
                        Check(index == 1 && action.Kind == "click" && action.X == cx && action.Y == cy ||
                            index == 2 && action.Kind == "type" && action.Text == "1111" ||
                            index == 3 && action.Kind == "key" && action.Key == "enter" && Volatile.Read(ref finished) == 1,
                            "expected three steps in order");
                        Desktop.ExecuteAuto(frame, action, token, handle);
                        Console.WriteLine("Notepad dispatch {0}: {1}, streaming={2}",index,action.Kind,frame.ActiveBatch.Streaming);
                        if (index == 1) clicked.Set();
                        if (index == 2) typed.Set();
                    };
                    controller.Start();
                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        try
                        {
                            Desktop.BringWindowToFront(handle);
                            await Task.Delay(300);
                            Check(Desktop.Foreground() == handle, "Notepad focus");
                            controller.OpenLauncher();
                            var view = controller.View;
                            ((TextBox)view.FindName("Prompt")).Text = "在记事本当前查找框中搜索1111并按回车";
                            var serve = Task.Run(() => {
                                Reply(server, null, 0, stream => {
                                    WriteWire(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
                                    SendDelta(stream,"{\"message\":\"查找测试数字\",\"steps\":[{\"kind\":\"click\",\"x\":" + cx + ",\"y\":" + cy + "}");
                                    Check(clicked.Wait(5000), "Notepad early click");
                                    SendDelta(stream,",{\"kind\":\"type\",\"text\":\"1111\"}");
                                    Check(typed.Wait(5000), "Notepad early type");
                                    SendDelta(stream,",{\"kind\":\"key\",\"key\":\"enter\"}]}");
                                    Volatile.Write(ref finished, 1);
                                    WriteWire(stream,"data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                                });
                                Reply(server,"{\"message\":\"已查找\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"查找框和正文显示1111\"}}");
                            });
                            ((Button)view.FindName("Start")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var status = (TextBlock)view.FindName("Status");
                            for (int i = 0; i < 155 && status.Text != "已回复" && !serve.IsFaulted; i++) await Task.Delay(100);
                            Check(count == 3 && status.Text == "已回复", "Notepad batch stopped after " + count + " steps, " +
                                status.Text + " / " + ((TextBlock)view.FindName("Notice")).Text);
                            await serve;
                            var selection = ((TextPattern)doc.GetCurrentPattern(TextPattern.Pattern)).GetSelection();
                            Check(selection.Length == 1 && selection[0].GetText(16) == "1111", "Notepad selected match");
                            Check(((ValuePattern)doc.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.TrimEnd('\r','\n') == "KoePilot 1111",
                                "unchanged document");
                            Console.WriteLine("Real Notepad passed: selected 1111, scratch document unchanged.");
                            code = 0;
                        }
                        catch (Exception ex) { Console.Error.WriteLine(ex); }
                        finally { app.Shutdown(code); }
                    }));
                    return app.Run();
                }
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally { server.Stop(); if (File.Exists(path)) File.Delete(path); }
        }

        static void WriteWire(Stream stream, string payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        static void SendDelta(Stream stream, string chunk)
        {
            WriteWire(stream, "data: " + new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { index = 0, delta = new { content = chunk } } }
            }) + "\n\n");
        }

        static string Reply(TcpListener server, string content, int delayMs = 0, Action<Stream> sendStream = null)
        {
            var accept = server.AcceptTcpClientAsync();
            if (!accept.Wait(12000)) throw new TimeoutException("Mock vision server timed out waiting for request.");
            using (var peer = accept.Result)
            using (var stream = peer.GetStream())
            {
                stream.ReadTimeout = 8000;
                var latin1 = Encoding.GetEncoding(28591);
                var reader = new StreamReader(stream, latin1, false);
                string line;
                int length = 0;
                while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = Int32.Parse(line.Substring("Content-Length:".Length));
                var buf = new char[length];
                reader.ReadBlock(buf, 0, length);
                string body = Encoding.UTF8.GetString(latin1.GetBytes(buf));
                if (sendStream != null) { sendStream(stream); return body; }
                if (delayMs > 0) System.Threading.Thread.Sleep(delayMs);
                string json = new JavaScriptSerializer()
                    .Serialize(new { choices = new[] { new { message = new { content } } } });
                byte[] response = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                    Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                stream.Write(response, 0, response.Length);
                return body;
            }
        }
    }
}
