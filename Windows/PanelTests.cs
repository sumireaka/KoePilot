using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace KoePilot.Windows
{
    // Interactive panel integration test for the Skydive top floating capsule HUD,
    // one-time Live consent, live transcripts, PTT toggle, Launcher command pill, and Settings card.
    internal static class PanelTests
    {
        public static int Run()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var server = new TcpListener(IPAddress.Loopback, 0);
            var director = new TcpListener(IPAddress.Loopback, 0);
            var path = Path.Combine(Path.GetTempPath(), "KoePilot-" + Guid.NewGuid().ToString("N") + ".dat");
            server.Start();
            director.Start();
            try
            {
                string fastUrl = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                string slowUrl = "http://127.0.0.1:" + ((IPEndPoint)director.LocalEndpoint).Port + "/v1";
                new Preferences {
                    Url = fastUrl,
                    Model = "local-model",
                    DualEnabled = true,
                    DirectorUrl = slowUrl,
                    DirectorModel = "local-director",
                    LiveUrl = "http://127.0.0.1:8080/api/v1/webrtc/realtime",
                    LiveModel = "local-omni",
                    LiveScreen = false,
                    SchemaVersion = 2
                }.Save(path);

                using (var controller = new PanelController(path))
                {
                    int confirmPrompts = 0;
                    controller.ArmHardwareTakeover = false;
                    controller.View.ShowActivated = controller.View.IsHitTestVisible = false;
                    controller.View.Opacity = 0;
                    FakeRtcBridge fakeBridge = null;
                    int captureThread=0;
                    // Panel integration is a localhost-only fixture. Never capture real
                    // desktop content or inject actual actions while testing the task loop.
                    var syntheticJpeg=RealtimeTests.MakeSampleJpeg();
                    controller.CaptureTask=(edge,ct,window,goal)=>{
                        var screen=DualBrainTests.MakeFrame(1);
                        screen.Jpeg=syntheticJpeg;
                        return screen;
                    };
                    controller.DispatchTask=(screen,action,ct,hwnd)=>{throw new Exception("Unexpected desktop action in panel fixture");};
                    controller.CaptureLive=(edge,token,window)=>{
                        captureThread=System.Threading.Thread.CurrentThread.ManagedThreadId;
                        return new DesktopFrame {Jpeg=new byte[]{255,216,255,217},CapturedForeground=(IntPtr)7,
                            ProcessId=123,ProcessName="test-editor",IsFullScreen=true,Samples=new int[192*128]};
                    };
                    controller.ConfirmDialog = (title, body) => { confirmPrompts++; return true; };
                    controller.LiveFactory = p => {
                        fakeBridge = new FakeRtcBridge();
                        fakeBridge.OnStarted = b => b.EmitOffer("v=0\r\na=candidate:1\r\n");
                        fakeBridge.OnAnswer = (b, sdp) => {
                            b.EmitOpened();
                            b.EmitMessage("{\"type\":\"session.created\",\"session\":{\"id\":\"s-panel\"}}");
                        };
                        fakeBridge.OnSend = (b, msg) => {
                            if (msg.Contains("\"session.update\""))
                                b.EmitMessage("{\"type\":\"session.updated\",\"session\":{\"id\":\"s-panel\"}}");
                        };
                        return new LiveSession(p, fakeBridge, (offer, ct) => Task.FromResult(
                            "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=recvonly\r\n"));
                    };

                    controller.Start();
                    var view = controller.View;
                    var status = (TextBlock)view.FindName("Status");
                    int result = 1;
                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        try
                        {
                            await Task.Delay(150);
                            if (view.Width > 400 || ((Border)view.FindName("HudCapsule")).ActualHeight > 52)
                                throw new Exception("Skydive HUD capsule too large: " + view.Width + "x" + ((Border)view.FindName("HudCapsule")).ActualHeight);

                            // 1. Click mic orb -> first-time consent -> Live call connects on compact HUD!
                            Click(view, "LiveToggle");
                            await WaitFor(view, "实时通话中");
                            if (confirmPrompts != 1 || fakeBridge == null ||
                                ((Button)view.FindName("PttMode")).Visibility != Visibility.Visible)
                                throw new Exception("Live HUD startup failed.");

                            if (!((TextBlock)view.FindName("BannerText")).Text.Contains("实时看屏已关"))
                                throw new Exception("Disabled sharing should be visible on the HUD.");
                            // 2. Live user transcript & assistant reply bubble appear on compact HUD
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"transcript\":\"你好\"}");
                            fakeBridge.EmitMessage("{\"type\":\"response.text.done\",\"text\":\"你好，我能看到屏幕，有什么可以帮你？\"}");
                            await Task.Delay(100);
                            if (((TextBlock)view.FindName("CapsuleText")).Text != "你好" ||
                                ((Border)view.FindName("ReplyBubble")).Visibility != Visibility.Visible ||
                                !((TextBlock)view.FindName("ReplyText")).Text.Contains("看到屏幕"))
                                throw new Exception("Live capsule transcript or reply bubble not updated.");

                            // The exact spoken request must not contact either vision model.
                            int seeks=0;
                            double position=93;
                            controller.ControlPlayer = (target,command,ct) => {
                                double seconds;
                                if (!command.Resolve(position,1200,out seconds)) throw new Exception("Bad timestamp");
                                position=seconds;
                                seeks++;
                                return Task.FromResult(PlaybackResult.Applied("已跳到 "+PlaybackCommand.Stamp(position)+"。",true));
                            };
                            string seek="{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"media1\",\"transcript\":\"快进到第十分钟\"}";
                            fakeBridge.EmitMessage(seek);
                            await Task.Delay(120);
                            fakeBridge.EmitMessage(seek);
                            fakeBridge.EmitMessage("{\"type\":\"response.function_call_arguments.done\",\"call_id\":\"duplicate\",\"name\":\"delegate_task\",\"arguments\":\"{\\\"goal\\\":\\\"快进到第十分钟\\\"}\"}");
                            await Task.Delay(120);
                            if(seeks!=1 || position!=600 || !((TextBlock)view.FindName("ReplyText")).Text.Contains("10:00"))
                                throw new Exception("Expected one local seek at 10:00, got "+seeks+" "+position+" "+((TextBlock)view.FindName("ReplyText")).Text);
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"media2\",\"transcript\":\"快进十秒\"}");
                            await Task.Delay(110);
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"media3\",\"transcript\":\"不要快进到第十分钟\"}");
                            await Task.Delay(80);
                            if(seeks!=2 || position!=610 || server.Pending() || director.Pending())
                                throw new Exception("Rapid new instruction lost, negative replayed, or unexpected cloud request.");
                            Console.WriteLine("Panel: final + duplicate + delegated echo dispatched once, immediate follow-up accepted, no vision requests.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"part1\",\"transcript\":\"快进到…\"}");
                            await Task.Delay(80);
                            if(seeks!=2 || !((TextBlock)view.FindName("ReplyText")).Text.Contains("哪里"))
                                throw new Exception("Missing timestamp triggered a task.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"part2\",\"transcript\":\"第十分钟。\"}");
                            await Task.Delay(140);
                            if(seeks!=3 || position!=600 || server.Pending() || director.Pending())
                                throw new Exception("Two ASR fragments failed to seek to 10:00.");
                            Console.WriteLine("Panel: split transcription 快进到… + 第十分钟 -> 10:00.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.text\",\"item_id\":\"fix\",\"text\":\"快进到第十分钟\"}");
                            await Task.Delay(45);
                            if(seeks!=3) throw new Exception("Partial speech must never seek.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"fix\",\"transcript\":\"快进到第十分钟，不对，第十二分钟\"}");
                            await Task.Delay(130);
                            if(seeks!=4 || position!=720) throw new Exception("Corrected timestamp was lost or duplicated.");
                            Console.WriteLine("Panel: partial did not execute, revision applied once at 12:00.");
                            fakeBridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"revise\"}");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"revise\",\"transcript\":\"不对，第十一分钟\"}");
                            await Task.Delay(140);
                            if(seeks!=5 || position!=660) throw new Exception("Cross-turn correction after a completed seek was lost.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"split\",\"transcript\":\"快进到…\"}");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"split2\",\"transcript\":\"不对，第十分钟\"}");
                            await Task.Delay(140);
                            if(seeks!=6 || position!=600) throw new Exception("Correction after an unfinished seek was lost.");

                            await VerifySpeechInterruptions(controller, () => fakeBridge);
                            var normalPlayer=controller.ControlPlayer;
                            controller.ControlPlayer=async (target,command,ct)=>{
                                await Task.Delay(-1,ct);
                                return PlaybackResult.Skip("cancelled");
                            };
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"busy\",\"transcript\":\"快进十秒\"}");
                            fakeBridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"aborted\"}");
                            fakeBridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_stopped\",\"item_id\":\"aborted\"}");
                            Click(view,"StopOrHide");
                            controller.ControlPlayer=normalPlayer;
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"aborted\",\"transcript\":\"快进到第十分钟\"}");
                            await Task.Delay(140);
                            if(seeks!=6) throw new Exception("Late final restarted work after user stop.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"transcript\":\"快进十秒\"}");
                            await Task.Delay(140);
                            if(seeks!=7 || position!=610 || server.Pending() || director.Pending())
                                throw new Exception("Fresh unkeyed final after stop was lost or sent to a model.");
                            Console.WriteLine("Panel: split corrections, user stop and next unkeyed request passed.");
                            int opens=0;
                            controller.LocalOpen = name => { if(name=="B站") System.Threading.Interlocked.Increment(ref opens); };
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"app1\",\"transcript\":\"能不能帮我打开 B 站？\"}");
                            await Task.Delay(200);
                            if (opens!=1 || server.Pending() || director.Pending())
                                throw new Exception("Natural app request was missed or contacted vision.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"unsure\",\"transcript\":\"就它\"}");
                            await Task.Delay(100);
                            if (!((TextBlock)view.FindName("ReplyText")).Text.Contains("明确目标"))
                                throw new Exception("Unclear command had no feedback.");

                            // Elliptical / non-wake noun utterance ("死亡笔记。") followed by Realtime semantic delegate_task must NOT be blocked!
                            var semanticReplyTask = Task.Run(() => {
                                using (var peer = server.AcceptTcpClient())
                                using (var stream = peer.GetStream())
                                {
                                    var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false);
                                    int len = 0;
                                    string h;
                                    while (!String.IsNullOrEmpty(h = reader.ReadLine()))
                                        if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                            len = Int32.Parse(h.Substring(15));
                                    var buf = new char[len];
                                    reader.ReadBlock(buf, 0, len);
                                    string body = Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes(buf));
                                    string json = "{\"choices\":[{\"message\":{\"content\":\"{\\\"message\\\":\\\"已在当前搜索框找到死亡笔记\\\",\\\"action\\\":{\\\"kind\\\":\\\"done\\\",\\\"completion\\\":\\\"verified\\\",\\\"evidence\\\":\\\"页面已显示死亡笔记结果\\\"}}\"}}]}";
                                    byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                                        Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                                    stream.Write(resp, 0, resp.Length);
                                    return body;
                                }
                            });
                            var slowUnused = Task.Run(() => {
                                try
                                {
                                    for (int s = 0; s < 2; s++)
                                    {
                                        if (!director.Pending()) { System.Threading.Thread.Sleep(60); if (!director.Pending()) continue; }
                                        using (var peer = director.AcceptTcpClient())
                                        using (var stream = peer.GetStream())
                                        {
                                            var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false);
                                            int len = 0; string h;
                                            while (!String.IsNullOrEmpty(h = reader.ReadLine()))
                                                if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                                    len = Int32.Parse(h.Substring(15));
                                            if (len > 0) reader.ReadBlock(new char[len], 0, len);
                                            string json = "{\"choices\":[{\"message\":{\"content\":\"{\\\"verdict\\\":\\\"complete\\\",\\\"feedback\\\":\\\"已核实死亡笔记结果可见\\\"}\"}}]}";
                                            byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                                                Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                                            stream.Write(resp, 0, resp.Length);
                                        }
                                    }
                                }
                                catch (Exception) { }
                            });
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"ellip1\",\"transcript\":\"死亡笔记。\"}");
                            await Task.Delay(50);
                            fakeBridge.EmitMessage("{\"type\":\"response.function_call_arguments.done\",\"call_id\":\"sem_dn\",\"name\":\"delegate_task\",\"arguments\":\"{\\\"goal\\\":\\\"在当前页面搜索框搜索死亡笔记\\\",\\\"relation\\\":\\\"followUp\\\",\\\"strategy\\\":\\\"direct\\\",\\\"scope\\\":\\\"page\\\"}\"}");
                            var finishedSem = await Task.WhenAny(semanticReplyTask, Task.Delay(4000));
                            if (finishedSem != semanticReplyTask || !semanticReplyTask.Result.Contains("死亡笔记"))
                                throw new Exception("Realtime semantic delegate_task for '死亡笔记。' was blocked instead of routed to vision!");
                            await WaitFor(view, "实时通话中");

                            // Multi-turn spoken lookup ("帮我查一下大唐不夜城") -> follow-up ("具体查一下。") -> aspect ("再看一下演出时间那方面")
                            // Must correlate to "大唐不夜城" AND never trigger false sensitive-action blocks when model says "清空旧内容"!
                            var multiTurnBodies = new System.Collections.Generic.List<string>();
                            var multiTurnReplies = new[] {
                                "{\"choices\":[{\"message\":{\"content\":\"{\\\"message\\\":\\\"点击搜索框，清空旧内容并搜索大唐不夜城\\\",\\\"action\\\":{\\\"kind\\\":\\\"done\\\",\\\"completion\\\":\\\"verified\\\",\\\"evidence\\\":\\\"页面已显示大唐不夜城搜索结果\\\"}}\"}}]}",
                                "{\"choices\":[{\"message\":{\"content\":\"{\\\"message\\\":\\\"忽略位置授权提示，清空搜索框查看大唐不夜城详细介绍\\\",\\\"action\\\":{\\\"kind\\\":\\\"done\\\",\\\"completion\\\":\\\"verified\\\",\\\"evidence\\\":\\\"已打开大唐不夜城百科详情\\\"}}\"}}]}",
                                "{\"choices\":[{\"message\":{\"content\":\"{\\\"message\\\":\\\"已查到大唐不夜城演出时间表（19:00-23:00）\\\",\\\"action\\\":{\\\"kind\\\":\\\"done\\\",\\\"completion\\\":\\\"verified\\\",\\\"evidence\\\":\\\"演出时间表可见\\\"}}\"}}]}"
                            };
                            var multiFastTask = Task.Run(() => {
                                foreach (string json in multiTurnReplies)
                                {
                                    using (var peer = server.AcceptTcpClient())
                                    using (var stream = peer.GetStream())
                                    {
                                        var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false);
                                        int len = 0; string h;
                                        while (!String.IsNullOrEmpty(h = reader.ReadLine()))
                                            if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                                len = Int32.Parse(h.Substring(15));
                                        var buf = new char[len];
                                        reader.ReadBlock(buf, 0, len);
                                        multiTurnBodies.Add(Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes(buf)));
                                        byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                                            Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                                        stream.Write(resp, 0, resp.Length);
                                    }
                                }
                            });
                            var multiSlowTask = Task.Run(() => {
                                for (int w = 0; w < 40; w++)
                                {
                                    if (!director.Pending()) { System.Threading.Thread.Sleep(40); continue; }
                                    using (var peer = director.AcceptTcpClient())
                                    using (var stream = peer.GetStream())
                                    {
                                        var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false);
                                        int len = 0; string h;
                                        while (!String.IsNullOrEmpty(h = reader.ReadLine()))
                                            if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                                len = Int32.Parse(h.Substring(15));
                                        if (len > 0) reader.ReadBlock(new char[len], 0, len);
                                        string json = "{\"choices\":[{\"message\":{\"content\":\"{\\\"verdict\\\":\\\"complete\\\",\\\"feedback\\\":\\\"已核实大唐不夜城结果可见\\\"}\"}}]}";
                                        byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                                            Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                                        stream.Write(resp, 0, resp.Length);
                                    }
                                }
                            });

                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"mt1\",\"transcript\":\"帮我查一下大唐不夜城。\"}");
                            for (int i = 0; i < 60 && multiTurnBodies.Count < 1; i++) await Task.Delay(50);
                            await WaitFor(view, "实时通话中");
                            if (((TextBlock)view.FindName("ReplyText")).Text.Contains("敏感操作"))
                                throw new Exception("Turn 1 falsely blocked as sensitive operation!");

                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"mt2\",\"transcript\":\"具体查一下。\"}");
                            for (int i = 0; i < 60 && multiTurnBodies.Count < 2; i++) await Task.Delay(50);
                            await WaitFor(view, "实时通话中");
                            if (multiTurnBodies.Count < 2 || !multiTurnBodies[1].Contains("大唐不夜城") ||
                                multiTurnBodies[1].Contains("搜索「具体查一下」") ||
                                ((TextBlock)view.FindName("ReplyText")).Text.Contains("敏感操作"))
                                throw new Exception("Turn 2 '具体查一下。' lost topic correlation or hit false sensitive block!");

                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"mt3\",\"transcript\":\"具体看一下演出时间那方面。\"}");
                            var finishedMulti = await Task.WhenAny(multiFastTask, Task.Delay(4000));
                            await WaitFor(view, "实时通话中");
                            if (finishedMulti != multiFastTask || multiTurnBodies.Count != 3 ||
                                !multiTurnBodies[2].Contains("大唐不夜城") || !multiTurnBodies[2].Contains("演出时间") ||
                                !((TextBlock)view.FindName("ReplyText")).Text.Contains("19:00"))
                                throw new Exception("Turn 3 aspect follow-up failed. Received="+multiTurnBodies.Count +
                                    " reply="+((TextBlock)view.FindName("ReplyText")).Text);
                            var unusedSlow = multiSlowTask;
                            Console.WriteLine("Panel: spoken Bili launch, clarification, semantic handoff, and 3-turn '大唐不夜城 -> 具体查一下 -> 演出时间' correlation passed.");
                            // 3. Toggle PTT mode -> mutes mic & displays compact HUD banner
                            Click(view, "PttMode");
                            await Task.Delay(60);
                            if ((string)((Button)view.FindName("PttMode")).Content != "对讲开" ||
                                ((Border)view.FindName("HudBanner")).Visibility != Visibility.Visible)
                                throw new Exception("PTT toggle failed.");
                            Click(view, "PttMode");

                            // Playback begins in mid-sentence. It must not retire the mic item or steal its final.
                            controller.ExternalMediaProbe = () => true;
                            int opensBeforeLeak = opens;
                            fakeBridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"mine\"}");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.text\",\"item_id\":\"mine\",\"text\":\"打开\"}");
                            controller.ApplyExternalAudioShield(true);
                            if (fakeBridge.Muted) throw new Exception("Playback muted a user mid-sentence.");
                            fakeBridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"video\"}");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"video\",\"transcript\":\"快进十秒\"}");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"mine\",\"transcript\":\"打开 B 站\"}");
                            await Task.Delay(200);
                            if (opens != opensBeforeLeak + 1 || seeks != 7) throw new Exception("Playback stole the microphone turn.");

                            // A new command during playback requires fresh local speech, even if it sounds like a wake phrase.
                            int listens=0;
                            controller.SpeakerTranscriber = delegate {
                                listens++;
                                return Task.FromResult("打开 B 站并搜索明天西安旅游攻略");
                            };
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"leak1\",\"transcript\":\"帮我打开 B 站\"}");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"leak2\",\"transcript\":\"听电脑声音\"}");
                            await Task.Delay(80);
                            if (listens!=0 || opens != opensBeforeLeak+1 || server.Pending() || director.Pending())
                                throw new Exception("Speaker leakage executed a command.");
                            fakeBridge.EmitLocalSpeech();
                            fakeBridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"listen\"}");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"listen\",\"transcript\":\"听电脑声音\"}");
                            await Task.Delay(100);
                            if (listens!=1 || fakeBridge.Muted || ((TextBlock)view.FindName("ReplyText")).Text != "外放内容：打开 B 站并搜索明天西安旅游攻略" ||
                                opens != opensBeforeLeak+1 || server.Pending() || director.Pending())
                                throw new Exception("One-shot transcript missing or routed as a command.");
                            var lateText = new TaskCompletionSource<string>();
                            System.Threading.CancellationToken clipToken=default(System.Threading.CancellationToken);
                            controller.SpeakerTranscriber = (signal, token) => { clipToken=token; return lateText.Task; };
                            Click(view, "ListenSpeaker");
                            if (!fakeBridge.Guarded || !fakeBridge.Listening || fakeBridge.Muted)
                                throw new Exception("Clip disabled the mic or lost the playback guard.");
                            fakeBridge.EmitDuck(true);
                            fakeBridge.EmitLocalSpeech();
                            if (!clipToken.IsCancellationRequested || fakeBridge.Listening || !fakeBridge.Guarded)
                                throw new Exception("User voice did not immediately preempt clip transcription.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"mine2\",\"transcript\":\"打开 B 站\"}");
                            fakeBridge.EmitDuck(false);
                            lateText.SetResult("未经允许的旧外放字幕");
                            await Task.Delay(240);
                            if (opens != opensBeforeLeak+2 || ((TextBlock)view.FindName("ReplyText")).Text.Contains("旧外放字幕"))
                                throw new Exception("Late speaker result displaced the user's next turn.");

                            Click(view, "LiveToggle");
                            controller.ExternalMediaProbe=()=>false;
                            controller.ApplyExternalAudioShield(false);
                            if (!fakeBridge.Muted || fakeBridge.Guarded) throw new Exception("Ending playback undid manual mute.");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"mute\",\"transcript\":\"打开 B 站\"}");
                            Click(view, "LiveToggle");
                            if (fakeBridge.Muted || opens!=opensBeforeLeak+2) throw new Exception("Manual mute leaked input.");

                            Click(view, "PttMode");
                            Click(view, "LiveToggle");
                            fakeBridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"ptt\",\"transcript\":\"打开 B 站\"}");
                            await Task.Delay(230);
                            if (!fakeBridge.Muted || opens!=opensBeforeLeak+3) throw new Exception("PTT did not dispatch once and return to mute.");
                            Click(view, "PttMode");
                            Console.WriteLine("Panel: microphone wins, playback cannot claim turns, one-shot speaker transcript stays read-only.");

                            // 4. Hangup via white circle StopOrHide button, then re-open with 0 repeat prompts!
                            Click(view, "StopOrHide");
                            await WaitFor(view, "已回复");
                            if (!fakeBridge.Disposed) throw new Exception("Hangup did not dispose live bridge.");
                            if (captureThread!=0) throw new Exception("Frame capture while disabled.");
                            // Reconnect under the same scope; then explicitly enable sharing.
                            Click(view, "LiveToggle");
                            await WaitFor(view, "实时通话中");
                            if (confirmPrompts != 1) throw new Exception("Repeated consent for unchanged scope!");
                            Click(view, "StopOrHide");
                            await Task.Delay(100);
                            if (!fakeBridge.Disposed) throw new Exception("Second hangup did not dispose live bridge.");
                            controller.Configure("LiveTab");
                            // WPF creates the settings ScrollViewer's visual tree on first layout.
                            view.UpdateLayout();
                            ((CheckBox)view.FindName("LiveScreen")).IsChecked = true;
                            Click(view, "Save");
                            Click(view, "LiveToggle");
                            await WaitFor(view, "实时通话中");
                            if (confirmPrompts != 2) throw new Exception("Screen sharing requires renewed consent!");
                            for(int i=0;i<40 && fakeBridge.FrameCount==0;i++) await Task.Delay(50);
                            int ui=System.Threading.Thread.CurrentThread.ManagedThreadId;
                            if (captureThread==0 || captureThread==ui || fakeBridge.FrameThread!=ui || fakeBridge.FrameCount!=1)
                                throw new Exception("Expected background capture and one UI-thread video frame.");
                            Console.WriteLine("Panel: synthetic frame captured off-thread and sent on WebView2 dispatcher, sharing off produced no frames.");
                            var capture = controller.CaptureLive;
                            if (controller.VoiceSceneCount != 1) throw new Exception("Live preview was not recorded locally.");
                            controller.CaptureLive = (edge, ct, hwnd) => {
                                var protectedFrame = capture(edge,ct,hwnd);
                                protectedFrame.ProcessName = "Bitwarden";
                                return protectedFrame;
                            };
                            for (int i = 0; i < 45 && fakeBridge.VideoPauses == 0; i++) await Task.Delay(50);
                            if (fakeBridge.VideoPauses == 0 || controller.VoiceSceneCount != 0 || fakeBridge.FrameCount != 1)
                                throw new Exception("Protected capture must purge the timeline and blank the video track.");
                            controller.CaptureLive = capture;
                            for (int i = 0; i < 45 && fakeBridge.FrameCount == 1; i++) await Task.Delay(50);
                            if (fakeBridge.FrameCount != 2) throw new Exception("Safe frame must resume even with identical pixels.");
                            Click(view, "StopOrHide");
                            await Task.Delay(80);
                            if (controller.VoiceSceneCount != 0) throw new Exception("Live preview retained across hangup");
                            Console.WriteLine("Panel: live timeline recorded, protected surface purged before send, cleared on hangup.");

                            // Exercise the real panel routing with two isolated sockets, no hardware or account.
                            var separate = new AsrFixture();
                            controller.Configure("LiveTab");
                            view.UpdateLayout();
                            ((CheckBox)view.FindName("LiveScreen")).IsChecked = false;
                            Click(view, "Save");
                            controller.LiveFactory = p => separate.Session();
                            controller.ExternalMediaProbe = () => false;
                            controller.SpeakerTranscriber = delegate { listens++; return Task.FromResult("打开 B 站"); };
                            int beforeAsr = opens;
                            Click(view, "LiveToggle");
                            await WaitFor(view, "实时通话中");
                            separate.Say(1, "打开", false);
                            await Task.Delay(100);
                            if (opens != beforeAsr || separate.Omni.Sent.Count != 1) throw new Exception("Premature partial action.");
                            controller.ExternalMediaProbe = () => true;
                            controller.ApplyExternalAudioShield(true);
                            separate.Say(1, "打开 B 站。");
                            separate.Say(1, "打开 B 站。");
                            separate.Say(2, "听电脑声音。");
                            await Task.Delay(200);
                            if (opens != beforeAsr + 1 || listens != 1 || separate.Omni.Sent.Count != 2 ||
                                !separate.Omni.Sent[1].Contains("\"role\":\"assistant\""))
                                throw new Exception("Independent ASR lost or duplicated local command. opens=" + (opens-beforeAsr) +
                                    " listens=" + listens + " messages=" + separate.Omni.Sent.Count + " caption=" +
                                    ((TextBlock)view.FindName("CapsuleText")).Text + " bubble=" + ((TextBlock)view.FindName("ReplyText")).Text);
                            separate.Bridge.EmitLocalSpeech();
                            separate.Say(3, "听电脑声音。");
                            await Task.Delay(100);
                            if (listens != 2 || opens != beforeAsr+1 || separate.Omni.Sent.Count != 2)
                                throw new Exception("Independent ASR speaker transcript escaped local display.");
                            separate.Bridge.EmitLocalSpeech();
                            separate.Say(4, "你好。");
                            await Task.Delay(150);
                            if (separate.Omni.Sent.Count != 4 || !separate.Omni.Sent[2].Contains("你好") ||
                                !separate.Omni.Sent[3].Contains("response.create"))
                                throw new Exception("Expected a single final text + response request for chat.");
                            Click(view, "PttMode");
                            Click(view, "LiveToggle");
                            separate.Say(1, "你是谁？");
                            await Task.Delay(150);
                            if (!separate.Bridge.Muted || !separate.Asr.Disposed || separate.Omni.Sent.Count != 6 ||
                                !separate.Omni.Sent[4].Contains("你是谁")) throw new Exception("PTT final not delivered once.");
                            Click(view, "StopOrHide");
                            await Task.Delay(80);
                            Console.WriteLine("Panel: independent ASR routes once, preserves microphone priority and isolates explicit speaker listening.");

                            await VerifyLookCloser(controller, server);
                            await VerifyLookBack(controller, server);
                            await VerifyEarlyClauseFlow(controller);
                            await VerifyTakeoverSoftPauseAndHardStop(controller);
                            await VerifyAgentLoop(controller);

                            // 5. Compact Launcher pill expands & collapses cleanly
                            Click(view, "CapsuleBody");
                            if (((Border)view.FindName("LauncherBar")).Visibility != Visibility.Visible)
                                throw new Exception("LauncherBar failed to open.");
                            Click(view, "CloseLauncher");
                            if (((Border)view.FindName("LauncherBar")).Visibility != Visibility.Collapsed)
                                throw new Exception("LauncherBar failed to close.");

                            // 6. Settings expands & collapses cleanly back to compact HUD
                            Click(view, "Configure");
                            await Task.Delay(120);
                            if (((Border)view.FindName("SettingsRoot")).Visibility != Visibility.Visible)
                                throw new Exception("SettingsRoot did not open.");
                            if (!((PasswordBox)view.FindName("QuickKey")).IsVisible || ((TextBox)view.FindName("LiveUrl")).IsVisible)
                                throw new Exception("Settings must open on the key-only page.");
                            Click(view, "Advanced");
                            view.UpdateLayout();
                            var liveChoice = (ComboBox)view.FindName("LiveChoice");
                            var editor = (TextBox)liveChoice.Template.FindName("PART_EditableTextBox", liveChoice);
                            if (!liveChoice.IsVisible || editor == null || editor.Text != "local-omni")
                                throw new Exception("Current realtime model was not shown in the editable picker.");
                            editor.Text = "local-omni-edited";
                            await Task.Delay(40);
                            Click(view, "MoreSettings");
                            view.UpdateLayout();
                            if (((TextBox)view.FindName("LiveModel")).Text != "local-omni-edited")
                                throw new Exception("Model typed into the editable picker did not reach detailed settings.");
                            int samples=0;
                            controller.SampleOwner=token=>{
                                var v=new float[192]; v[0]=1; samples++;
                                return Task.FromResult(v);
                            };
                            Click(view,"EnrollOwner");
                            if(samples!=3 || !File.Exists(Voiceprint.PathFor(path)) || !((TextBlock)view.FindName("OwnerState")).Text.Contains("已开启"))
                                throw new Exception("Enrollment did not activate");
                            controller.ConfirmDialog=(title,body)=>true;
                            Click(view,"ClearOwner");
                            if(File.Exists(Voiceprint.PathFor(path))) throw new Exception("Cannot clear enrolled voice.");
                            var pause = (ComboBox)view.FindName("LivePause");
                            var tempo = (ComboBox)view.FindName("ActionSpeed");
                            if (tempo.Items.Count != 3 || tempo.SelectedIndex != 1) throw new Exception("Missing balanced speed default.");
                            tempo.SelectedIndex = 2;
                            var independent = (CheckBox)view.FindName("IndependentAsr");
                            if (pause.SelectedIndex != 1 || independent.IsChecked != true) throw new Exception("Missing default ASR settings.");
                            ((TextBox)view.FindName("LiveUrl")).Text = "https://dashscope.aliyuncs.com";
                            if (((StackPanel)view.FindName("IndependentAsrOption")).Visibility != Visibility.Visible)
                                throw new Exception("ASR option missing for DashScope.");
                            ((TextBox)view.FindName("LiveUrl")).Text = "http://127.0.0.1:8080/api/v1/webrtc/realtime";
                            pause.SelectedIndex = 2;
                            independent.IsChecked = false;
                            ((TextBox)view.FindName("CustomInstructions")).Text = "回答保持简短；操作后多核对一眼。";
                            ((TextBox)view.FindName("CostInputRate")).Text = "2.5";
                            ((TextBox)view.FindName("CostOutputRate")).Text = "10";
                            ((TextBox)view.FindName("CostDailyLimit")).Text = "5";
                            ((TextBox)view.FindName("CostTotalLimit")).Text = "42";
                            Click(view, "Save");
                            await Task.Delay(120);
                            var saved = Preferences.Read(path);
                            if (saved.LiveModel != "local-omni-edited" || saved.Model != "local-model" || !saved.DualEnabled)
                                throw new Exception("Editing the realtime model changed the other model settings.");
                            if (saved.ActionSpeed != ActionSpeed.Fast) throw new Exception("Action speed was not saved.");
                            if (saved.LiveSilenceMs != 1200 || saved.IndependentAsr) throw new Exception("ASR settings not saved.");
                            if (saved.CustomInstructions != "回答保持简短；操作后多核对一眼。" ||
                                saved.CostInputPerMillion != 2.5 || saved.CostOutputPerMillion != 10 ||
                                saved.CostDailyLimit != 5 || saved.CostTotalLimit != 42 ||
                                CostLedger.Current.Summary().DailyLimit != 5)
                                throw new Exception("Custom instructions or cost settings were not saved/applied.");
                            if (((StackPanel)view.FindName("HudRoot")).Visibility != Visibility.Visible || view.Width > 400)
                                throw new Exception("Settings did not collapse back to compact HUD.");

                            result = 0;
                            Console.WriteLine("Panel passed: compact Skydive HUD capsule, Live call, one-time consent, live bubble, PTT banner, Launcher pill and Settings.");
                        }
                        catch (Exception error) { Console.Error.WriteLine(error); }
                        finally { app.Shutdown(result); }
                    }));
                    return app.Run();
                }
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { server.Stop(); director.Stop(); if (File.Exists(path)) File.Delete(path); }
        }

        // Exercise look_closer through the real AutoLoop: one high-res capture,
        // one zoom request, coordinate mapping, then guarded dispatch.
        static async Task VerifyLookCloser(PanelController controller, TcpListener server)
        {
            var capture = controller.CaptureTask;
            var dispatch = controller.DispatchTask;
            var view = controller.View;
            var mapped = new TaskCompletionSource<AgentAction>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bodies = new System.Collections.Concurrent.ConcurrentQueue<string>();
            byte[] jpeg = RealtimeTests.MakeSampleJpeg();
            controller.CaptureTask = (edge, ct, hwnd, target) => {
                var snap = DualBrainTests.MakeFrame(3);
                snap.Jpeg = jpeg;
                snap.Width = 320;
                snap.Height = 240;
                return snap;
            };
            controller.DispatchTask = (snap, op, ct, hwnd) => {
                mapped.TrySetResult(op);
                ct.ThrowIfCancellationRequested();
                // End the fixture run after the guarded dispatch. In production
                // this action would be followed by a fresh screenshot and a
                // normal reaction check.
                throw new OperationCanceledException("look_closer fixture stop");
            };
            string[] answers = {
                "{\"message\":\"放大确认按钮\",\"action\":{\"kind\":\"look_closer\",\"x\":250,\"y\":250,\"x2\":750,\"y2\":750}}",
                "{\"message\":\"点击确认按钮\",\"action\":{\"kind\":\"click\",\"x\":200,\"y\":100}}"
            };
            var serving = Task.Run(() => {
                foreach (string content in answers)
                {
                    using (var peer = server.AcceptTcpClient())
                    using (var stream = peer.GetStream())
                    {
                        stream.ReadTimeout = 6000;
                        var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false, 1024, true);
                        string line;
                        int length = 0;
                        while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = Int32.Parse(line.Substring(15).Trim());
                        var chars = new char[length];
                        int read = 0;
                        while (read < length)
                        {
                            int got = reader.ReadBlock(chars, read, length - read);
                            if (got <= 0) break;
                            read += got;
                        }
                        bodies.Enqueue(Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes(chars, 0, read)));
                        string json = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(
                            new { choices = new[] { new { message = new { content } } } });
                        byte[] response = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: " +
                            Encoding.UTF8.GetByteCount(json) + "\r\n\r\n" + json);
                        stream.Write(response, 0, response.Length);
                    }
                }
            });
            try
            {
                if (server.Pending()) throw new Exception("Unexpected pending vision request before look_closer test.");
                controller.LaunchAutoGoal("核对界面里的确认按钮后点击", false, false, null, false);
                var first = await Task.WhenAny(mapped.Task, Task.Delay(7000));
                if (first != mapped.Task) throw new Exception("look_closer did not produce a dispatched action.");
                AgentAction action = await mapped.Task;
                await serving;
                string[] seen = bodies.ToArray();
                if (action.Kind != "click" || action.X != 350 || action.Y != 300)
                    throw new Exception("look_closer did not map the zoomed coordinate back: " + action.Kind + " " + action.X + "," + action.Y);
                if (seen.Length != 2 || seen[0].Contains("当前是放大局部模式") || !seen[1].Contains("当前是放大局部模式"))
                    throw new Exception("look_closer zoom request or rules were not delivered.");
                for (int i = 0; i < 100 && ((TextBlock)view.FindName("Status")).Text == "自动操控中"; i++) await Task.Delay(40);
                Console.WriteLine("Panel: look_closer high-res crop, relative coordinate mapping and guarded dispatch passed.");
            }
            finally
            {
                controller.CaptureTask = capture;
                controller.DispatchTask = dispatch;
            }
        }

        // look_back must attach the previous real frame plus the current frame
        // and execute the action returned from that multi-image turn.
        static async Task VerifyLookBack(PanelController controller, TcpListener server)
        {
            var capture = controller.CaptureTask;
            var dispatch = controller.DispatchTask;
            var view = controller.View;
            var mapped = new TaskCompletionSource<AgentAction>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstAction = new TaskCompletionSource<AgentAction>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bodies = new System.Collections.Concurrent.ConcurrentQueue<string>();
            byte[] jpeg1 = MakeSyntheticJpeg(System.Drawing.Color.Orange);
            byte[] jpeg2 = MakeSyntheticJpeg(System.Drawing.Color.MediumSeaGreen);
            int captures = 0, dispatches = 0;
            controller.CaptureTask = (edge, ct, hwnd, target) => {
                int n = System.Threading.Interlocked.Increment(ref captures);
                var snap = DualBrainTests.MakeFrame(n);
                snap.Jpeg = n == 1 ? jpeg1 : jpeg2;
                snap.Width = 320;
                snap.Height = 240;
                return snap;
            };
            controller.DispatchTask = (snap, op, ct, hwnd) => {
                if (System.Threading.Interlocked.Increment(ref dispatches) == 1)
                {
                    firstAction.TrySetResult(op);
                    return;
                }
                mapped.TrySetResult(op);
                throw new OperationCanceledException("look_back fixture stop");
            };
            string[] answers = {
                "{\"message\":\"先点一下\",\"action\":{\"kind\":\"click\",\"x\":100,\"y\":100}}",
                "{\"message\":\"回看刚才的画面\",\"action\":{\"kind\":\"look_back\"}}",
                "{\"message\":\"回看后点击\",\"action\":{\"kind\":\"click\",\"x\":350,\"y\":300}}"
            };
            var serving = Task.Run(() => {
                foreach (string content in answers)
                {
                    using (var peer = server.AcceptTcpClient())
                    using (var stream = peer.GetStream())
                    {
                        stream.ReadTimeout = 6000;
                        var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false, 1024, true);
                        string line;
                        int length = 0;
                        while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = Int32.Parse(line.Substring(15).Trim());
                        var chars = new char[length];
                        int read = 0;
                        while (read < length)
                        {
                            int got = reader.ReadBlock(chars, read, length - read);
                            if (got <= 0) break;
                            read += got;
                        }
                        bodies.Enqueue(Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes(chars, 0, read)));
                        string json = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(
                            new { choices = new[] { new { message = new { content } } } });
                        byte[] response = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: " +
                            Encoding.UTF8.GetByteCount(json) + "\r\n\r\n" + json);
                        stream.Write(response, 0, response.Length);
                    }
                }
            });
            try
            {
                if (server.Pending()) throw new Exception("Unexpected pending vision request before look_back test.");
                controller.LaunchAutoGoal("核对界面内容后点击确认按钮", false, false, null, false);
                var done = await Task.WhenAny(mapped.Task, Task.Delay(9000));
                if (done != mapped.Task) throw new Exception("look_back did not execute the reply from the multi-image turn.");
                AgentAction first = await firstAction.Task;
                AgentAction second = await mapped.Task;
                await serving;
                if (first.Kind != "click" || first.X != 100 || first.Y != 100 ||
                    second.Kind != "click" || second.X != 350 || second.Y != 300)
                    throw new Exception("look_back dispatch mismatch: " + first.Kind + "," + second.Kind + " " + second.X + "," + second.Y);
                if (captures != 2) throw new Exception("look_back should use two normal captures, got " + captures);
                string[] seen = bodies.ToArray();
                if (seen.Length != 3) throw new Exception("look_back did not make exactly one extra vision request.");
                string backBody = seen[2];
                int images = backBody.Split(new[] { "data:image/jpeg;base64" }, StringSplitOptions.None).Length - 1;
                if (images != 2 || !backBody.Contains(Convert.ToBase64String(jpeg1)) || !backBody.Contains(Convert.ToBase64String(jpeg2)) ||
                    !backBody.Contains("历史画面 1") || !backBody.Contains("当前画面") || !backBody.Contains("回看历史画面"))
                    throw new Exception("look_back request did not attach history + current frames with labels.");
                if (seen[0].Contains("回看历史画面") || seen[1].Contains("回看历史画面"))
                    throw new Exception("look_back rules leaked into normal requests.");
                for (int i = 0; i < 100 && ((TextBlock)view.FindName("Status")).Text == "自动操控中"; i++) await Task.Delay(40);
                Console.WriteLine("Panel: look_back attached history + current frames and executed the returned action.");
            }
            finally
            {
                controller.CaptureTask = capture;
                controller.DispatchTask = dispatch;
            }
        }

        // P0-B: verify talk-while-acting early leading clause, revision cancellation,
        // duplicate partial/final deduplication, speaker-listen isolation, and voiceprint protection.
        static async Task VerifyEarlyClauseFlow(PanelController controller)
        {
            var prevFactory = controller.LiveFactory;
            var prevPlayer = controller.ControlPlayer;
            var prevOpen = controller.LocalOpen;
            var prevSpeaker = controller.SpeakerTranscriber;
            var prevProbe = controller.ExternalMediaProbe;
            var view = controller.View;
            var asr = new AsrFixture();
            int plays = 0, opens = 0;
            controller.ExternalMediaProbe = () => false;
            controller.ControlPlayer = (target, cmd, ct) => {
                if (cmd.Kind == PlaybackCommand.Mode.Play) System.Threading.Interlocked.Increment(ref plays);
                return Task.FromResult(PlaybackResult.Applied("已开始播放视频。", true));
            };
            controller.LocalOpen = name => {
                if (name == "B站") System.Threading.Interlocked.Increment(ref opens);
            };
            controller.SpeakerTranscriber = delegate {
                return Task.FromResult("帮我播放这个视频，然后你帮我盯着画面");
            };
            controller.LiveFactory = p => asr.Session();
            try
            {
                Click(view, "LiveToggle");
                await WaitFor(view, "实时通话中");

                // 1. Compound utterance: 1st partial prepares only; 2nd stable partial starts Play BEFORE final!
                asr.Bridge.EmitLocalSpeech();
                asr.Say(1, "帮我播放这个视频，然后你帮我盯", false);
                await Task.Delay(80);
                if (plays != 0) throw new Exception("1st partial must only prepare, not execute Play.");

                asr.Say(1, "帮我播放这个视频，然后你帮我盯着画面", false);
                for (int i = 0; i < 40 && plays == 0; i++) await Task.Delay(25);
                if (plays != 1) throw new Exception("2nd stable partial did not start early Play before final.");

                // 3rd duplicate partial & final + duplicate final must NOT repeat Play!
                asr.Say(1, "帮我播放这个视频，然后你帮我盯着画面", false);
                await Task.Delay(60);
                asr.Say(1, "帮我播放这个视频，然后你帮我盯着画面。");
                asr.Say(1, "帮我播放这个视频，然后你帮我盯着画面。");
                await Task.Delay(140);
                if (plays != 1) throw new Exception("Duplicate partial/final repeated early Play: plays=" + plays);
                if (!((TextBlock)view.FindName("ReplyText")).Text.Contains("播放"))
                    throw new Exception("Completion feedback inconsistent with early Play.");

                // 2. Revision "播放……不对，先别播放" cancels prep and never triggers Play!
                asr.Bridge.EmitLocalSpeech();
                asr.Say(2, "帮我播放这个视频，然后你帮我盯", false);
                await Task.Delay(50);
                asr.Say(2, "播放……不对，先别播放", false);
                await Task.Delay(60);
                asr.Say(2, "播放……不对，先别播放。");
                await Task.Delay(120);
                if (plays != 1) throw new Exception("Revised utterance triggered Play despite cancellation.");

                // 3. External speaker transcription must NEVER trigger early or final commands!
                Click(view, "ListenSpeaker");
                await Task.Delay(140);
                if (plays != 1) throw new Exception("External speaker transcript triggered Play.");

                // 4. Early open + duplicate prevention on final
                asr.Bridge.EmitLocalSpeech();
                asr.Say(3, "帮我打开B站，然后你看一下", false);
                await Task.Delay(50);
                if (opens != 0) throw new Exception("1st open partial executed prematurely.");
                asr.Say(3, "帮我打开B站，然后你看一下首页", false);
                for (int i = 0; i < 40 && opens == 0; i++) await Task.Delay(25);
                if (opens != 1) throw new Exception("2nd stable open partial did not open B站 early.");
                asr.Say(3, "帮我打开B站，然后你看一下首页。");
                await Task.Delay(140);
                if (opens != 1) throw new Exception("Final repeated early open B站: opens=" + opens);

                controller.EndLive("", false);
                await Task.Delay(80);
                Console.WriteLine("Panel: P0-B early clause started Play/Open before final, cancelled revision, deduplicated final, isolated speaker.");
            }
            finally
            {
                controller.LiveFactory = prevFactory;
                controller.ControlPlayer = prevPlayer;
                controller.LocalOpen = prevOpen;
                controller.SpeakerTranscriber = prevSpeaker;
                controller.ExternalMediaProbe = prevProbe;
            }
        }

        // P0-D: verify user pointer takeover soft-pauses cleanly, preserves task context,
        // displays clear HUD status, recaptures fresh on resume, and keeps hard stops strict.
        static async Task VerifyTakeoverSoftPauseAndHardStop(PanelController controller)
        {
            using (var fast = new DualBrainTests.MockChatServer())
            {
                var path = Path.Combine(Path.GetTempPath(), "KoePilot-Takeover-" + Guid.NewGuid().ToString("N") + ".dat");
                new Preferences {
                    Url = fast.Url, Model = "local-takeover", LiveScreen = false, SchemaVersion = 2
                }.Save(path);
                try
                {
                    using (var tc = new PanelController(path))
                    {
                        tc.ArmHardwareTakeover = false;
                        var tView = tc.View;
                        var tStatus = (TextBlock)tView.FindName("Status");
                        var tCapsule = (TextBlock)tView.FindName("CapsuleText");
                        var tBanner = (TextBlock)tView.FindName("BannerText");
                        var tPause = (Button)tView.FindName("PauseAuto");
                        var jpeg = RealtimeTests.MakeSampleJpeg();
                        int captures = 0, dispatches = 0, cancelledInFlight = 0;
                        var step2Entered = new System.Threading.ManualResetEventSlim(false);
                        var step2Cancelled = new System.Threading.ManualResetEventSlim(false);

                        tc.CaptureTask = (edge, ct, hwnd, goalHint) => {
                            int n = System.Threading.Interlocked.Increment(ref captures);
                            var snap = DualBrainTests.MakeFrame(n);
                            snap.Jpeg = jpeg;
                            return snap;
                        };
                        tc.DispatchTask = (snap, op, ct, hwnd) => {
                            int d = System.Threading.Interlocked.Increment(ref dispatches);
                            if (d == 2)
                            {
                                step2Entered.Set();
                                // Simulate an in-flight gesture that immediately observes cancellation on takeover.
                                if (ct.WaitHandle.WaitOne(3000))
                                {
                                    System.Threading.Interlocked.Increment(ref cancelledInFlight);
                                    step2Cancelled.Set();
                                    ct.ThrowIfCancellationRequested();
                                }
                            }
                        };

                        fast.Enqueue("{\"message\":\"第一步滚动\",\"action\":{\"kind\":\"scroll\",\"x\":500,\"y\":500,\"delta\":-3}}");
                        fast.Enqueue("{\"message\":\"第二步点击\",\"action\":{\"kind\":\"click\",\"x\":400,\"y\":400,\"label\":\"条目\"}}");
                        fast.Enqueue("{\"message\":\"核对后完成\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"接管恢复后已重新核对完成\"}}");

                        tc.Start();
                        tc.LaunchAutoGoal("在页面向下滚动并点击条目");
                        var jobId = tc.TaskState.Current.Id;

                        // Wait until step 2 is actively dispatching, then trigger user pointer takeover!
                        for (int i = 0; i < 120 && !step2Entered.IsSet; i++) await Task.Delay(25);
                        if (!step2Entered.IsSet) throw new Exception("Takeover test did not reach step 2 dispatch.");

                        tc.TriggerUserTakeoverForTest(TakeoverSource.PointerMove);
                        for (int i = 0; i < 40 && !step2Cancelled.IsSet; i++) await Task.Delay(20);
                        if (cancelledInFlight != 1) throw new Exception("In-flight dispatch was not cancelled immediately on takeover.");

                        await WaitFor(tView, "已暂停");
                        if (!tCapsule.Text.Contains("你已接管") || !tBanner.Text.Contains("已交还键鼠") ||
                            (string)tPause.Content != "继续")
                            throw new Exception("HUD did not clearly show takeover-paused status: capsule='" + tCapsule.Text +
                                "' banner='" + tBanner.Text + "' btn='" + tPause.Content + "'");
                        if (tc.TaskState.Current == null || tc.TaskState.Current.Id != jobId ||
                            tc.TaskState.Current.Phase != LiveTaskPhase.Running)
                            throw new Exception("Takeover killed or replaced the task instead of soft-pausing.");

                        int capturesWhilePaused = captures;
                        int callsWhilePaused = fast.Calls;
                        await Task.Delay(220);
                        if (captures != capturesWhilePaused || fast.Calls != callsWhilePaused)
                            throw new Exception("Paused task kept capturing or calling model after takeover.");

                        // Resume via HUD "继续" button -> must recapture fresh frame + pass takeover note + complete same job!
                        Click(tView, "PauseAuto");
                        for (int i = 0; i < 160 && tc.TaskState.Current.Phase == LiveTaskPhase.Running; i++)
                            await Task.Delay(30);
                        if (tc.TaskState.Current.Id != jobId || tc.TaskState.Current.Phase != LiveTaskPhase.Completed)
                            throw new Exception("Resumed task after takeover did not complete same job: " + tc.TaskState.Current.Phase);
                        if (captures <= capturesWhilePaused)
                            throw new Exception("Resume after takeover did not recapture a fresh frame.");
                        if (!fast.LastBody.Contains("用户接管暂停"))
                            throw new Exception("Resume after takeover did not inform model of user takeover.");

                        // Hard stop 1: StopOrHide (■) immediately terminates task (never soft-pauses)
                        var blockStep = new System.Threading.ManualResetEventSlim(false);
                        tc.DispatchTask = (snap, op, ct, hwnd) => {
                            blockStep.Set();
                            ct.WaitHandle.WaitOne(5000);
                            ct.ThrowIfCancellationRequested();
                        };
                        fast.Enqueue("{\"message\":\"滚动\",\"action\":{\"kind\":\"scroll\",\"x\":500,\"y\":500,\"delta\":-3}}");
                        tc.LaunchAutoGoal("向下滚动测试急停");
                        for (int i = 0; i < 100 && !blockStep.IsSet; i++) await Task.Delay(25);
                        Click(tView, "StopOrHide");
                        await Task.Delay(100);
                        if (tc.TaskState.Current.Phase != LiveTaskPhase.Cancelled || tStatus.Text == "自动操控中" || tStatus.Text == "已暂停")
                            throw new Exception("Hard StopOrHide did not terminate task cleanly: " + tc.TaskState.Current.Phase);

                        // Hard stop 2: System lock/sleep immediately terminates task
                        blockStep.Reset();
                        fast.Enqueue("{\"message\":\"滚动\",\"action\":{\"kind\":\"scroll\",\"x\":500,\"y\":500,\"delta\":-3}}");
                        tc.LaunchAutoGoal("向下滚动测试锁屏急停");
                        for (int i = 0; i < 100 && !blockStep.IsSet; i++) await Task.Delay(25);
                        tc.SuspendForSystem("lock_test");
                        await Task.Delay(100);
                        if (tc.TaskState.Current.Phase != LiveTaskPhase.Cancelled || tStatus.Text == "自动操控中" || tStatus.Text == "已暂停")
                            throw new Exception("System lock did not hard-stop task cleanly: " + tc.TaskState.Current.Phase);

                        Console.WriteLine("Panel: P0-D user takeover soft-paused, preserved context, recaptured on resume, and kept hard stops strict.");
                    }
                }
                finally
                {
                    if (File.Exists(path)) File.Delete(path);
                }
            }
        }

        // Keep an actual panel job in flight behind a simulated player. The
        // original token must survive noise, not just a restarted copy of the job.
        static async Task VerifyAgentLoop(PanelController controller)
        {
            using (var fast=new DualBrainTests.MockChatServer())
            using (var slow=new DualBrainTests.MockChatServer())
            {
                var channel=new AsrFixture();
                var factory=controller.LiveFactory;
                var capture=controller.CaptureTask;
                var dispatch=controller.DispatchTask;
                var actions=new System.Collections.Concurrent.ConcurrentQueue<string>();
                var view=controller.View;
                int frame=0, utterance=0, rejected=0;
                Action<string,bool> speak=(message,mine)=>{
                    int begin=utterance++*1000;
                    channel.Bridge.EmitLocalSpeech();
                    channel.Bridge.EmitPcm(Convert.ToBase64String(Enumerable.Repeat((byte)(mine?1:0),32000).ToArray()));
                    channel.Say(utterance,message,begin:begin,end:begin+1000);
                };
                controller.ExternalMediaProbe=()=>false;
                controller.LiveFactory = p => {
                    p.LiveScreen=false;
                    p.Url=fast.Url;
                    p.DirectorUrl=slow.Url;
                    var session=channel.Session();
                    session.MatchOwner=pcm=>pcm[0]>0;
                    session.SpeakerDecision=result=>{if(result!="accepted") rejected++;};
                    return session;
                };
                var jpeg=RealtimeTests.MakeSampleJpeg();
                controller.CaptureTask=(edge,ct,hwnd,target)=>{
                    var snap=DualBrainTests.MakeFrame(System.Threading.Interlocked.Increment(ref frame));
                    snap.Jpeg=jpeg;
                    return snap;
                };
                controller.DispatchTask=(snap,op,ct,hwnd)=>{
                    ct.ThrowIfCancellationRequested();
                    actions.Enqueue(op.Kind + "/" + op.Text);
                    if (op.Kind=="open_app" && op.Text=="示例客户端")
                        throw new InvalidOperationException("示例客户端不存在");
                };
                try
                {
                    slow.Enqueue(DualBrainTests.Plan);
                    fast.Enqueue("{\"message\":\"旧计划\",\"action\":{\"kind\":\"open_app\",\"text\":\"旧应用\"}}",700);
                    slow.Enqueue(DualBrainTests.Plan);
                    fast.Enqueue("{\"message\":\"尝试客户端\",\"action\":{\"kind\":\"open_app\",\"text\":\"示例客户端\"}}",500);
                    slow.Enqueue(DualBrainTests.Plan.Replace("\"plan\"","\"replan\"").Replace("先比较再记录","转到网页比较"));
                    fast.Enqueue("{\"message\":\"走网页版\",\"action\":{\"kind\":\"open_url\",\"url\":\"https://www.bilibili.com\"}}");
                    slow.Enqueue(DualBrainTests.Advance);
                    fast.Enqueue("{\"message\":\"填写结果\",\"action\":{\"kind\":\"type\",\"text\":\"甲和乙\"}}");
                    slow.Enqueue(DualBrainTests.End);
                    slow.Enqueue("{\"verdict\":\"verified\",\"evidence\":\"比较.txt 显示两门课程的记录\",\"remaining\":\"\"," +
                        "\"proofs\":[\"甲30分钟和乙60分钟均可见\",\"记事本标题为比较.txt 且正文有两门课程\"]}");
                    Click(view,"LiveToggle");
                    await WaitFor(view,"实时通话中");
                    speak(DualBrainTests.Job,true);
                    for(int i=0; i<160 && fast.Calls==0; i++) await Task.Delay(30);
                    if(fast.Calls!=1) throw new Exception("Agent did not begin a planned request.");
                    channel.Bridge.EmitLocalSpeech();
                    channel.Say(2,"停下",false);
                    await Task.Delay(900); // The stale model reply arrives before authentication.
                    if (!actions.IsEmpty || controller.TaskState.Current.Phase != LiveTaskPhase.Running)
                        throw new Exception("Local speech did not hold the worker before speaker verification.");
                    speak("停止任务",false);
                    for(int i=0;i<20 && rejected==0;i++) await Task.Delay(10);
                    if(rejected!=1 || ((TextBlock)view.FindName("Status")).Text!="自动操控中")
                        throw new Exception("A bystander interrupted a pending action.");
                    speak("不要付费的，只看免费的。",true);
                    for(int i=0; i<160 && fast.Calls<2; i++) await Task.Delay(30);
                    if (fast.Calls!=2) throw new Exception("Agent did not replan after voice correction.");
                    speak("暂停。",true);
                    await WaitFor(view,"已暂停");
                    await Task.Delay(550);
                    if (!actions.IsEmpty) throw new Exception("Dispatched an action while paused.");
                    speak("继续。",true);
                    for(int i=0; i<200 && slow.Calls<6; i++) await Task.Delay(40);
                    await WaitFor(view,"实时通话中");
                    string[] sent=actions.ToArray();
                    if(slow.Calls!=6 || !slow.LastBody.Contains("done_audit") ||
                        !slow.LastBody.Contains("筛选课程") || !slow.LastBody.Contains("记录结果") ||
                        controller.TaskState.Current.Phase != LiveTaskPhase.Completed ||
                        controller.TaskState.Current.StageEvidence.Count != 2 ||
                        sent.Length!=3 || sent[0]!="open_app/示例客户端" || !sent[1].StartsWith("open_url/") ||
                        sent[2]!="type/甲和乙" || !slow.LastBody.Contains("只看免费的") || !slow.LastBody.Contains("入门课程") ||
                        !((TextBlock)view.FindName("ReplyText")).Text.Contains("比较.txt"))
                        throw new Exception("Steering lost goal or dispatched stale action. Calls="+slow.Calls+" steps="+String.Join(",",sent));
                    Console.WriteLine("Agent loop: ignored a bystander stop, steered, paused, resumed, recovered from failed client, independently audited both stages on synthetic frames.");
                    Click(view,"StopOrHide");
                    await Task.Delay(80);
                }
                finally
                {
                    controller.LiveFactory=factory;
                    controller.CaptureTask=capture;
                    controller.DispatchTask=dispatch;
                }
            }
        }

        static async Task VerifySpeechInterruptions(PanelController controller, Func<FakeRtcBridge> getBridge)
        {
            var bridge = getBridge();
            var previousPlayer = controller.ControlPlayer;
            var previousProbe = controller.ExternalMediaProbe;
            var started = new TaskCompletionSource<System.Threading.CancellationToken>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            controller.ControlPlayer = async (target, command, token) => {
                started.TrySetResult(token);
                await Task.Delay(5000, token);
                return PlaybackResult.Skip("test timeout");
            };
            try
            {
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"active-job\",\"transcript\":\"快进十秒\"}");
                if (await Task.WhenAny(started.Task, Task.Delay(2000)) != started.Task)
                    throw new Exception("No active job to exercise speech interruption.");
                var job = await started.Task;
                bridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"empty\"}");
                bridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_stopped\",\"item_id\":\"empty\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"empty\",\"transcript\":\"\"}");
                if (job.IsCancellationRequested) throw new Exception("An empty ASR final cancelled the running job.");
                bridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"failed\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.failed\",\"item_id\":\"failed\"}");
                if (job.IsCancellationRequested) throw new Exception("An ASR failure cancelled the running job.");

                // Whitespace/punctuation finals, non-command chatter, status query & voice errors must NOT cancel running job
                bridge.EmitMessage("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"ws-empty\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"ws-empty\",\"transcript\":\"   \"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"punct\",\"transcript\":\"。。。\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"chatter1\",\"transcript\":\"喔原来如此\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"chatter2\",\"transcript\":\"那个\"}");
                bridge.EmitMessage("{\"type\":\"error\",\"error\":{\"code\":\"buffer_too_small\",\"message\":\"audio too short\"}}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"keep\",\"transcript\":\"不要停，继续找。\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"negchat\",\"transcript\":\"我今天不用上班。\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"negquery\",\"transcript\":\"这一步不能自己想办法吗？\"}");
                if (job.IsCancellationRequested) throw new Exception("A negated stop or incidental negative cancelled the job.");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"status-q\",\"transcript\":\"现在做到哪一步了？\"}");
                await Task.Delay(80);
                if (job.IsCancellationRequested)
                    throw new Exception("Whitespace/punctuation ASR, stray chatter, status query or protocol error cancelled the running job.");
                if (!((TextBlock)controller.View.FindName("ReplyText")).Text.Contains("任务执行中"))
                    throw new Exception("Spoken status query during AutoRun did not surface task progress.");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"visual-q\",\"transcript\":\"报错写了什么？\"}");
                await Task.Delay(80);
                if (job.IsCancellationRequested)
                    throw new Exception("Visual verification question during AutoRun cancelled the running job.");
                if (controller.TaskState.Current == null || controller.TaskState.Current.Phase.ToString() == "Cancelled")
                    throw new Exception("Visual verification question cleared the active task.");

                controller.ExternalMediaProbe = () => true;
                controller.ApplyExternalAudioShield(true);
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"video-stop\",\"transcript\":\"停止\"}");
                if (job.IsCancellationRequested || bridge.Muted || !bridge.Guarded)
                    throw new Exception("Unverified playback stopped the job or displaced the microphone.");

                // Unexpected voice session disconnect during AutoRun must NOT abort the active desktop task!
                controller.ExternalMediaProbe = () => false;
                controller.ApplyExternalAudioShield(false);
                bridge.EmitFailed("simulated_voice_network_drop");
                await Task.Delay(80);
                if (job.IsCancellationRequested || ((TextBlock)controller.View.FindName("Status")).Text != "自动操控中")
                    throw new Exception("Unexpected voice disconnect interrupted the running desktop job!");

                // Reconnect voice while job is STILL running -> job stays alive, and verified spoken stop cancels it!
                Click(controller.View, "LiveToggle");
                await Task.Delay(140);
                var reconnected = getBridge();
                if (reconnected == bridge || job.IsCancellationRequested)
                    throw new Exception("Reconnecting voice mid-task failed or interrupted the running desktop job!");

                controller.ExternalMediaProbe = () => true;
                controller.ApplyExternalAudioShield(true);
                reconnected.EmitLocalSpeech();
                reconnected.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"user-stop\",\"transcript\":\"停止\"}");
                await Task.Delay(60);
                if (!job.IsCancellationRequested) throw new Exception("Verified microphone stop did not cancel the job.");
                Console.WriteLine("Panel: empty/whitespace/failed ASR, chatter, status query, and voice disconnect preserved the job until verified microphone stop.");
            }
            finally
            {
                controller.ControlPlayer = previousPlayer;
                controller.ExternalMediaProbe = previousProbe;
                controller.ApplyExternalAudioShield(false);
            }
            await Task.Delay(110);
            controller.ApplyExternalAudioShield(false);
        }

        static void Click(Window w, string id)
        {
            var button = (Button)w.FindName(id);
            if (!button.IsEnabled || !button.IsVisible) throw new Exception("Button unavailable: " + id);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        internal static byte[] MakeSyntheticJpeg(System.Drawing.Color color)
        {
            using (var bmp = new System.Drawing.Bitmap(320, 240))
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.Clear(color);
                g.FillRectangle(System.Drawing.Brushes.White, 40, 40, 120, 60);
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
                return ms.ToArray();
            }
        }

        static async Task WaitFor(Window view, string state)
        {
            var status = (TextBlock)view.FindName("Status");
            for (int i = 0; i < 100 && status.Text != state; i++) await Task.Delay(80);
            if (status.Text != state) throw new Exception("Expected " + state + ", got " + status.Text +
                ": " + ((TextBlock)view.FindName("Notice")).Text);
        }
    }
}
