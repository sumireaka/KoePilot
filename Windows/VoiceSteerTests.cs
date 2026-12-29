using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Controls;
using System.Windows.Threading;

namespace KoePilot.Windows
{
    // A local recognizer supplies timed transcript events. The optional Notepad
    // path uses real CAMPPlus inference with a disposable evaluation profile.
    internal static class VoiceSteerTests
    {
        const string Down = "{\"message\":\"向下\",\"action\":{\"kind\":\"key\",\"key\":\"pagedown\"}}";
        const string Up = "{\"message\":\"向上\",\"action\":{\"kind\":\"key\",\"key\":\"pageup\"}}";
        const string Done = "{\"message\":\"核对完毕\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"已回到上一页\"}}";
        const string Revised = "向上翻一页";

        static void Check(bool ok, string why)
        {
            if (!ok) throw new Exception("Voice steering: " + why);
        }

        static async Task Until(Func<bool> ready, string why, int ms = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (!ready() && sw.ElapsedMilliseconds < ms) await Task.Delay(15);
            Check(ready(), why);
        }

        internal static int Run(string samples)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var path = Path.Combine(Path.GetTempPath(), "KoePilot-Steer-" + Guid.NewGuid().ToString("N") + ".dat");
            var handle = samples == null ? IntPtr.Zero : Desktop.Foreground();
            using (var server = new DualBrainTests.MockChatServer())
            try
            {
                new Preferences {
                    Url = server.Url, Model = "local-steer", LiveScreen = false, SchemaVersion = 2,
                    LiveUrl = "https://dashscope.aliyuncs.com", LiveKey = "test-only", IndependentAsr = true,
                    LiveModel = "qwen3.5-omni-flash-realtime"
                }.Save(path);
                if (samples != null)
                {
                    var training = Directory.GetFiles(samples, "fangjun-sr-*.wav")
                        .Select(file => Voiceprint.Enroll(VoiceprintTests.Audio(file))).ToArray();
                    Voiceprint.Save(Voiceprint.PathFor(path), Voiceprint.Combine(training));
                }
                using (var controller = new PanelController(path))
                {
                    var asr = new AsrFixture();
                    if (samples == null)
                    {
                        controller.ArmHardwareTakeover = false;
                        controller.View.ShowActivated = controller.View.IsHitTestVisible = false;
                        controller.View.Opacity = 0;
                    }
                    var voice = asr.Session();
                    if (samples == null) voice.MatchOwner = pcm => pcm[0] > 0;
                    controller.ConfirmDialog = (title, body) => true;
                    controller.ExternalMediaProbe = () => false;
                    controller.LiveFactory = prefs => voice;
                    controller.Start();
                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        int code = 1;
                        try
                        {
                            ((Button)controller.View.FindName("LiveToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Until(() => voice.Connected, "test voice transport did not connect");
                            await RunScenario(controller, server, asr, voice, samples, handle);
                            if (samples == null)
                            {
                                await InterruptDispatch(controller, server, asr);
                                await VerifyVoiceprintBlocksEarlyClause(controller, asr, voice);
                            }
                            code = 0;
                        }
                        catch (Exception ex)
                        {
                            var cp = controller.TaskState.Current;
                            Console.Error.WriteLine(ex);
                            if (cp != null) Console.Error.WriteLine(cp.Phase+" step "+cp.Steps+" "+cp.Result);
                        }
                        finally { app.Shutdown(code); }
                    }));
                    return app.Run();
                }
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally
            {
                File.Delete(path);
                File.Delete(Voiceprint.PathFor(path));
            }
        }

        static byte[] Clip(string dir, bool mine)
        {
            if (dir == null) return Enumerable.Repeat((byte)(mine ? 1 : 255), 32000).ToArray();
            var pcm = VoiceprintTests.Pcm(Path.Combine(dir, mine ? "fangjun-test-sr-2.wav" : "liudehua-test-sr-2.wav"));
            Array.Resize(ref pcm, pcm.Length / 32 * 32);
            return pcm;
        }

        static async Task RunScenario(PanelController controller, DualBrainTests.MockChatServer server,
            AsrFixture asr, RealtimeSocketSession voice, string samples, IntPtr handle)
        {
            int keys = 0, accepted = 0, rejected = 0, requests = 0;
            voice.SpeakerDecision += verdict => {
                if (verdict == "accepted") accepted++;
                else if (verdict == "not_matched") rejected++;
            };
            Action<int> verifyPosition = delta => {};
            Action<DesktopFrame, AgentAction, CancellationToken> send = (frame, op, ct) => ct.ThrowIfCancellationRequested();
            if (samples == null)
            {
                var jpeg = RealtimeTests.MakeSampleJpeg();
                controller.CaptureTask = (edge, ct, hwnd, goal) => {
                    var snap = DualBrainTests.MakeFrame(1 + keys);
                    snap.Jpeg = jpeg;
                    return snap;
                };
            }
            else
            {
                const string title = "KoePilot-Horizon-Test";
                var window = AutomationElement.FromHandle(handle);
                int pid = window.Current.ProcessId;
                using (var process = Process.GetProcessById(pid))
                    Check(process.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase) &&
                        window.Current.Name.Contains(title), "only the named Notepad fixture may receive input");
                Desktop.BringWindowToFront(handle);
                await Task.Delay(250);
                var doc = window.FindFirst(TreeScope.Descendants, new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Document));
                var pattern = (TextPattern)doc.GetCurrentPattern(TextPattern.Pattern);
                var id = doc.GetRuntimeId();
                var previous = pattern.GetSelection().Single().Clone();
                Check(pattern.DocumentRange.GetText(64).StartsWith(title, StringComparison.Ordinal) &&
                    previous.CompareEndpoints(TextPatternRangeEndpoint.Start, pattern.DocumentRange,
                    TextPatternRangeEndpoint.Start) == 0, "expected fixture header and caret at top");
                verifyPosition = delta => {
                    var current = pattern.GetSelection().Single().Clone();
                    Check(Math.Sign(current.CompareEndpoints(TextPatternRangeEndpoint.Start, previous,
                        TextPatternRangeEndpoint.Start)) == delta, "unexpected Notepad caret motion at key "+keys);
                    previous = current;
                };
                send = (frame, op, ct) => {
                    var focus = AutomationElement.FocusedElement;
                    Check(frame.CapturedForeground == handle && frame.ProcessId == pid && Desktop.Foreground() == handle &&
                        window.Current.Name.Contains(title) && focus != null && focus.GetRuntimeId().SequenceEqual(id),
                        "lost scratch document focus");
                    Desktop.ExecuteAuto(frame, op, ct, handle);
                };
            }
            var other = Clip(samples, false);
            var owner = Clip(samples, true);
            controller.DispatchTask = (frame, op, ct, hint) => {
                Check(keys < 3 && op.Kind == "key" && op.Key == (keys < 2 ? "pagedown" : "pageup"),
                    "unexpected old action " + op.Key);
                send(frame, op, ct);
                Console.WriteLine("Steer: input {0} {1}", Interlocked.Increment(ref keys), op.Key);
            };
            var returnSecond = new ManualResetEventSlim();
            var returnStale = new ManualResetEventSlim();
            bool revisedRequest = false;
            server.Reply = body => {
                if (body.Contains("done_audit"))
                    return "{\"verdict\":\"verified\",\"evidence\":\"上一页已显示\",\"remaining\":\"\"}";
                int n = Interlocked.Increment(ref requests);
                if (n == 2) returnSecond.Wait(8000);
                if (n == 3) returnStale.Wait(10000);
                if (n <= 3) return Down;
                if (n == 4) { revisedRequest = body.Contains(Revised); return Up; }
                return Done;
            };
            try
            {
                controller.LaunchAutoGoal("在当前记事本测试文档中向下翻页五次");
                var run = controller.TaskState.Current.Id;
                await Until(() => requests == 2, "second request");
                verifyPosition(1);
                var hold = Stopwatch.StartNew();
                asr.Bridge.EmitLocalSpeech();
                asr.Bridge.EmitPcm(Convert.ToBase64String(other));
                asr.Say(1, "停止任务", false);
                returnSecond.Set();
                await Task.Delay(550);
                verifyPosition(0);
                Check(keys == 1 && accepted == 0 && rejected == 0, "old key escaped during unverified speech");
                Console.WriteLine("Steer: no input during {0} ms hold before authentication", hold.ElapsedMilliseconds);
                asr.Say(1, "停止任务", begin:0, end:other.Length/32);
                await Until(() => requests == 3, "resume after rejection");
                Check(rejected == 1 && keys == 2, "rejected speech must resume only the original task");
                verifyPosition(1);
                asr.Bridge.EmitLocalSpeech();
                asr.Bridge.EmitPcm(Convert.ToBase64String(owner));
                asr.Say(2, "不对", false);
                await Task.Delay(150);
                verifyPosition(0);
                var correction = Stopwatch.StartNew();
                asr.Say(2, "不对，改成" + Revised + "。", begin:other.Length/32, end:(other.Length+owner.Length)/32);
                await Until(() => keys == 3, "replacement stalled behind the delayed old response", 4500);
                Check(revisedRequest && accepted == 1 && !returnStale.IsSet, "verified correction did not replace the plan");
                Console.WriteLine("Steer: verified turn to Page Up in {0} ms before old reply", correction.ElapsedMilliseconds);
                returnStale.Set();
                await Until(() => controller.TaskState.Current.Phase != LiveTaskPhase.Running, "completion after correction");
                await Task.Delay(200);
                verifyPosition(-1);
                var cp = controller.TaskState.Current;
                Check(cp.Id == run && cp.Phase == LiveTaskPhase.Completed && cp.Goal == Revised && keys == 3 &&
                    cp.StepLimit == 26 && cp.Steps == 5, "checkpoint, budget or stale action after correction");
                Console.WriteLine("Steer passed: {0}, bystander rejected, owner accepted, original job and budget preserved.",
                    samples == null ? "synthetic" : "real Notepad caret and CAMPPlus");
            }
            finally { returnSecond.Set(); returnStale.Set(); }
        }

        static async Task InterruptDispatch(PanelController controller, DualBrainTests.MockChatServer server, AsrFixture asr)
        {
            int started = 0, stopped = 0, writes = 0;
            server.Reply = body => Down;
            controller.DispatchTask = (frame, op, ct, hint) => {
                Interlocked.Increment(ref started);
                if (!ct.WaitHandle.WaitOne(2000)) Interlocked.Increment(ref writes);
                Interlocked.Increment(ref stopped);
                ct.ThrowIfCancellationRequested();
            };
            controller.LaunchAutoGoal("继续向下翻页");
            await Until(() => started == 1, "start pending input");
            var sw = Stopwatch.StartNew();
            asr.Bridge.EmitLocalSpeech();
            await Until(() => stopped == 1, "in-flight input token was not cancelled", 300);
            Console.WriteLine("Steer: in-flight worker observed cancellation within {0} ms", sw.ElapsedMilliseconds);
            await Task.Delay(200);
            Check(writes == 0 && started == 1, "no further input while awaiting voice");
            asr.Say(3, "");
            await Until(() => started == 2, "empty final must release temporary hold");
            Check(writes == 0, "interrupted input was sent");
        }

        // P0-B voiceprint guard: with voiceprint active, bystander partials & rejected finals
        // must NEVER fire early-clause Play/Open actions before speaker authentication succeeds.
        static async Task VerifyVoiceprintBlocksEarlyClause(PanelController controller, AsrFixture asr, RealtimeSocketSession voice)
        {
            ((Button)controller.View.FindName("StopOrHide")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(80);
            controller.EndLive("", false);
            await Task.Delay(80);
            // Reconnect cleanly with voiceprint MatchOwner active.
            var asr2 = new AsrFixture();
            var voice2 = asr2.Session();
            int plays = 0, rejected = 0, accepted = 0;
            voice2.MatchOwner = pcm => pcm[0] > 0;
            voice2.SpeakerDecision += v => {
                if (v == "accepted") accepted++;
                else if (v == "not_matched") rejected++;
            };
            controller.LiveFactory = p => voice2;
            controller.ControlPlayer = (t, cmd, ct) => {
                if (cmd.Kind == PlaybackCommand.Mode.Play) Interlocked.Increment(ref plays);
                return Task.FromResult(PlaybackResult.Applied("已播放", true));
            };
            ((Button)controller.View.FindName("LiveToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => voice2.Connected, "voiceprint early-clause session did not connect");

            var bystander = Clip(null, false);
            asr2.Bridge.EmitLocalSpeech();
            asr2.Bridge.EmitPcm(Convert.ToBase64String(bystander));
            asr2.Say(1, "帮我播放这个视频，然后你帮我盯着画面", false);
            asr2.Say(1, "帮我播放这个视频，然后你帮我盯着画面", false);
            await Task.Delay(160);
            Check(plays == 0, "voiceprint protection leaked an early partial action!");
            asr2.Say(1, "帮我播放这个视频，然后你帮我盯着画面。", begin: 0, end: bystander.Length / 32);
            await Until(() => rejected == 1, "bystander final was not rejected");
            await Task.Delay(120);
            Check(plays == 0 && accepted == 0, "rejected bystander triggered Play!");
            controller.EndLive("", false);
            Console.WriteLine("Steer: P0-B voiceprint blocked bystander early partials and rejected final.");
        }
    }
}
