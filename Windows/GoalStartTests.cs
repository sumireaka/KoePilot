using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace KoePilot.Windows
{
    // Real WPF task loop and loopback model. No real app launches, captures or input.
    internal static class GoalStartTests
    {
        const string Goal = "我想看《死亡笔记》第一集";
        const string Plan = "{\"app\":\"浏览器\",\"plan\":\"打开浏览器，搜索片名，核对第一集并播放\"}";
        const string Play = "{\"message\":\"播放第一集\",\"action\":{\"kind\":\"click\",\"x\":420,\"y\":320}}";
        const string Done = "{\"message\":\"正在播放第一集\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"第一集已选中且播放时间在增加\"}}";
        const string Verified = "{\"verdict\":\"verified\",\"evidence\":\"标题和集数匹配，播放器正在播放\",\"remaining\":\"\"}";

        static void Check(bool ok, string why)
        {
            if (!ok) throw new Exception("Goal start: " + why);
        }

        static async Task<LiveTaskCheckpoint> RunGoal(PanelController controller, string text = Goal, AsrFixture asr = null, int sentence = 1)
        {
            var previous = controller.TaskState.Current;
            if (asr == null) controller.LaunchAutoGoal(text);
            else
            {
                asr.Bridge.EmitLocalSpeech();
                asr.Say(sentence, text, false);
                await Task.Delay(90);
                Check(controller.TaskState.Current == previous, "incomplete transcript started the task");
                asr.Say(sentence, text);
                asr.Say(sentence, text);
                for (int i = 0; i < 180 && controller.TaskState.Current == previous; i++) await Task.Delay(25);
            }
            var task = controller.TaskState.Current;
            Check(task != null && task != previous, "task did not start");
            for (int i = 0; i < 600 && task.Phase == LiveTaskPhase.Running; i++) await Task.Delay(25);
            Check(task.Phase != LiveTaskPhase.Running, "timeout: " + task.Result);
            return task;
        }

        static async Task Scenarios(PanelController controller, DualBrainTests.MockChatServer server)
        {
            int launches = 0, captures = 0, clicks = 0, plans = 0, audits = 0;
            bool opened = false, textOnly = false, sawGoalOnScreen = false, auditedPlayback = false;
            var ready = PanelTests.MakeSyntheticJpeg(System.Drawing.Color.Navy);
            var playing = PanelTests.MakeSyntheticJpeg(System.Drawing.Color.Green);
            controller.NeedsGoalStart = () => !opened;
            controller.LaunchGoalApp = (app, token) => {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref launches);
                Check(app == "浏览器" && plans == 1 && captures == 0 && clicks == 0, "unexpected launch");
                opened = true;
                return Task.FromResult(true);
            };
            controller.CaptureTask = (edge, token, hwnd, goal) => {
                if (!opened) throw new FocusChanged();
                Interlocked.Increment(ref captures);
                int actionCount = Volatile.Read(ref clicks);
                var frame = DualBrainTests.MakeFrame(1 + actionCount);
                // The player opens in a new window. Its audit must not use the previous click marker.
                if (actionCount != 0) frame.Window = new IntPtr(1002);
                frame.Jpeg = actionCount == 0 ? ready : playing;
                return frame;
            };
            controller.DispatchTask = (frame, op, token, hwnd) => {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref clicks);
                Check(opened && frame.Jpeg == ready && op.Kind == "click", "action without fresh application frame");
            };
            server.Reply = body => {
                if (body.Contains("goal_start"))
                {
                    Interlocked.Increment(ref plans);
                    textOnly = body.Contains(Goal) && !body.Contains("image_url") && !body.Contains("data:image");
                    return Plan;
                }
                if (body.Contains("done_audit"))
                {
                    Interlocked.Increment(ref audits);
                    auditedPlayback = body.Contains(Convert.ToBase64String(playing));
                    return Verified;
                }
                if (clicks != 0) return Done;
                sawGoalOnScreen = body.Contains(Goal) && body.Contains(Convert.ToBase64String(ready));
                return Play;
            };
            var asr = new AsrFixture();
            var voice = asr.Session();
            controller.LiveFactory = p => voice;
            controller.ExternalMediaProbe = () => false;
            controller.ConfirmDialog = (title, body) => true;
            ((Button)controller.View.FindName("LiveToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 180 && !voice.Connected; i++) await Task.Delay(25);
            Check(voice.Connected, "loopback ASR connection");
            var result = await RunGoal(controller, Goal, asr);
            Check(result.Phase == LiveTaskPhase.Completed && result.Goal == Goal, result.Phase + ": " + result.Result);
            Check(plans == 1 && textOnly && launches == 1 && result.EffectCount == 2 && result.InAppEffectCount == 1,
                "duplicate spoken finals should open one app, then perform one in-app action");
            Check(captures >= 3 && sawGoalOnScreen && clicks == 1 && audits == 1 && auditedPlayback,
                "continue original task with fresh captures and verify playback");

            opened = false;
            launches = captures = clicks = 0;
            controller.LaunchGoalApp = (app, token) => {
                Interlocked.Increment(ref launches);
                return Task.FromResult(false);
            };
            server.Reply = body => "{\"app\":\"powershell\",\"plan\":\"打开终端\"}";
            int before = server.Calls;
            result = await RunGoal(controller);
            Check(server.Calls > before && result.Phase != LiveTaskPhase.Completed && launches == 0 && clicks == 0,
                "forbidden selector must not reach launcher or dispatcher");
            server.Reply = body => Plan;
            result = await RunGoal(controller);
            Check(result.Phase != LiveTaskPhase.Completed && launches == 1 && clicks == 0,
                "unconfirmed foreground must not cause a second launch, input or a success claim");

            launches = 0;
            server.Reply = body => "{\"app\":\"\",\"plan\":\"请说明你要找的影片名。\"}";
            result = await RunGoal(controller);
            Check(result.Phase == LiveTaskPhase.AwaitingUser && launches == 0 && clicks == 0, "request clarification without launching");

            const string travel = "帮我安排个轻松点的周末";
            server.Reply = body => "{\"app\":\"\",\"plan\":\"从哪里出发？\"}";
            result = await RunGoal(controller, travel, asr, 2);
            Check(result.Phase == LiveTaskPhase.AwaitingUser && result.Goal == travel && launches == 0, "missing origin");
            bool gotDetail = false;
            server.Reply = body => {
                gotDetail = body.Contains("从杭州出发") && body.Contains(travel) && !body.Contains("image_url");
                return "{\"app\":\"\",\"plan\":\"预算是多少？\"}";
            };
            result = await RunGoal(controller, "从杭州出发", asr, 3);
            Check(gotDetail && result.Phase == LiveTaskPhase.AwaitingUser && result.Goal.Contains(travel) && launches == 0,
                "short spoken answer must preserve the actual goal");
            var awaitingBudget = result;
            controller.OpenLauncher();
            ((TextBox)controller.View.FindName("Prompt")).Text = "预算500元以内";
            ((Button)controller.View.FindName("Start")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 120 && (controller.TaskState.Current == awaitingBudget ||
                    controller.TaskState.Current.Phase == LiveTaskPhase.Running); i++) await Task.Delay(25);
            result = controller.TaskState.Current;
            Check(result != awaitingBudget && result.Goal.Contains("从杭州出发") && result.Goal.Contains("预算500元以内") &&
                result.Goal.Contains(travel) && result.Phase == LiveTaskPhase.AwaitingUser && launches == 0, "typed budget follow-up");
            Console.WriteLine("Clarification: spoken origin and typed budget attached to the same goal; no premature launch.");

            server.Reply = body => { opened = true; return Plan; };
            result = await RunGoal(controller);
            Check(result.Phase != LiveTaskPhase.Completed && launches == 0 && clicks == 0 && captures == 0,
                "unexpected foreground during planning must not redirect the task");
            opened = false;

            // Release a stale model response only after the task has been cancelled.
            launches = 0;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var release = new ManualResetEventSlim(false))
            {
                server.Reply = body => {
                    entered.TrySetResult(true);
                    release.Wait(5000);
                    sent.TrySetResult(true);
                    return Plan;
                };
                var running = RunGoal(controller);
                try
                {
                    Check(await Task.WhenAny(entered.Task, Task.Delay(5000)) == entered.Task, "planner not reached");
                    controller.SuspendForSystem("lock_test");
                }
                finally { release.Set(); }
                result = await running;
                Check(await Task.WhenAny(sent.Task, Task.Delay(5000)) == sent.Task, "response not released");
                await Task.Delay(120);
                Check(result.Phase == LiveTaskPhase.Cancelled && launches == 0 && clicks == 0, "stale launch after lock");
            }
            Console.WriteLine("Goal start: spoken final dedupe, text-only plan, launch, visual continuation, audit, blocked app, foreground changes and cancellation passed.");
        }

        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr window, uint msg, IntPtr wParam, IntPtr lParam);

        // Opt-in local smoke test. Only the Calculator started by this fixture
        // can be closed. Real frames stay in memory on the loopback interface.
        static async Task CheckWindow(PanelController controller, DualBrainTests.MockChatServer server)
        {
            Check(!Process.GetProcesses().Any(p => GoalStart.Matches("计算器", p.ProcessName)), "close existing Calculator before this optional check");
            int plans = 0, views = 0, audits = 0;
            var started = DateTime.Now;
            Process owned = null;
            IntPtr target = IntPtr.Zero;
            try
            {
                controller.DispatchTask = (f, op, ct, hint) => { throw new Exception("native smoke must not dispatch input"); };
                server.Reply = body => {
                    if (body.Contains("goal_start"))
                    {
                        Interlocked.Increment(ref plans);
                        Check(!body.Contains("image_url"), "no image during native planning");
                        return "{\"app\":\"计算器\",\"plan\":\"打开计算器并核实窗口\"}";
                    }
                    if (body.Contains("done_audit"))
                    {
                        Interlocked.Increment(ref audits);
                        return "{\"verdict\":\"verified\",\"evidence\":\"计算器窗口可见\",\"remaining\":\"\"}";
                    }
                    if (body.Contains("data:image/jpeg;base64,")) Interlocked.Increment(ref views);
                    return "{\"message\":\"已打开计算器\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"计算器窗口可见\"}}";
                };
                controller.LaunchGoalApp = async (name, token) => {
                    Check(name == "计算器", "unexpected application in native smoke");
                    bool launched = await GoalStart.LaunchAsync(name, token);
                    if (!launched) return false;
                    target = Desktop.Foreground();
                    uint pid = Desktop.GoalProcessId(target, name, false);
                    Check(pid != 0 && Desktop.GoalProcessId(target, "浏览器", false) == 0, "native foreground ownership");
                    owned = Process.GetProcessById((int)pid);
                    return true;
                };
                Desktop.BringWindowToFront(Desktop.PanelHandle);
                await Task.Delay(160);
                Check(Desktop.IsOwnWindow(Desktop.Foreground()) && Desktop.NoApplicationForeground(), "start on test HUD");
                var cp = await RunGoal(controller, "帮我打开计算器并核对窗口");
                Check(cp.Phase == LiveTaskPhase.Completed && plans == 1 && views == 1 && audits == 1 &&
                    cp.EffectCount == 1 && cp.InAppEffectCount == 0, "native " + cp.Phase + " " + cp.Result);
                Console.WriteLine("Native HUD -> text-only plan -> Calculator -> real frame -> fresh audit passed. No input dispatched.");
            }
            finally
            {
                if (owned != null)
                {
                    if (!owned.HasExited && owned.StartTime >= started && GoalStart.Matches("计算器", owned.ProcessName) &&
                        target == Desktop.Foreground() && Desktop.GoalProcessId(target, "计算器", false) == owned.Id)
                        PostMessage(target, 0x10, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE only the verified test window
                    owned.Dispose();
                }
            }
        }

        static async Task Complex(PanelController controller, DualBrainTests.MockChatServer server, bool stillMissing)
        {
            int launches = 0, operations = 0, reviews = 0, audits = 0, changes = 0;
            bool keptEvidence = false, corrected = false, sawSource = false, sourceLeaked = false;
            var source = PanelTests.MakeSyntheticJpeg(System.Drawing.Color.Coral);
            var document = PanelTests.MakeSyntheticJpeg(System.Drawing.Color.Teal);
            var start = PanelTests.MakeSyntheticJpeg(System.Drawing.Color.Tan);
            controller.NeedsGoalStart = () => launches == 0;
            controller.LaunchGoalApp = (app, ct) => {
                Check(app == "浏览器" && launches == 0, "duplicate launch");
                Interlocked.Increment(ref launches);
                return Task.FromResult(true);
            };
            controller.CaptureTask = (edge, ct, hwnd, goal) => {
                int n = Volatile.Read(ref operations);
                var frame = DualBrainTests.MakeFrame(10 + n);
                if (n >= 2) frame.Window = new IntPtr(1002);
                frame.Jpeg = n == 0 ? start : n == 1 ? source : document;
                return frame;
            };
            controller.DispatchTask = (frame, action, ct, hint) => {
                ct.ThrowIfCancellationRequested();
                Check(action.Kind == "click" && launches == 1, "unexpected input");
                Interlocked.Increment(ref operations);
            };
            server.Reply = body => {
                int n = Volatile.Read(ref operations);
                bool director = body.Contains("\"model\":\"local-director\"");
                if (body.Contains("goal_start") && director)
                    return "{\"app\":\"浏览器\",\"plan\":\"查找适合初学者的资料并做笔记\",\"outcomes\":[\"筛选课程\",\"记录结果\"]," +
                        "\"assumptions\":\"以讲解循序渐进为标准\",\"alternative\":\"改用公开目录\"}";
                if (body.Contains("post_burst_reflection") && director)
                {
                    if (Interlocked.Increment(ref reviews) == 2 && !stillMissing)
                        return "{\"verdict\":\"progress\",\"evidence\":\"乙课时长已经补入\",\"remaining\":\"最终清单仍需核实\"}";
                    return "{\"verdict\":\"replan\",\"evidence\":\"筛选结果仍可见\",\"remaining\":\"笔记末行缺失\"}";
                }
                if (body.Contains("done_audit") && director)
                {
                    sawSource = body.Contains(Convert.ToBase64String(source)) && body.Contains("当前画面") &&
                        body.IndexOf(Convert.ToBase64String(source), StringComparison.Ordinal) < body.IndexOf("当前画面（最后", StringComparison.Ordinal);
                    if (Interlocked.Increment(ref audits) == 1)
                        return "{\"verdict\":\"incomplete\",\"evidence\":\"笔记只显示课程甲\",\"remaining\":\"缺少乙课时长\"}";
                    return "{\"verdict\":\"verified\",\"evidence\":\"两门课和时长都在笔记正文中\",\"remaining\":\"\"," +
                        "\"proofs\":[\"目录中甲乙两门均为入门课\",\"比较文件中列出甲30分钟乙60分钟\"]}";
                }
                if (director)
                {
                    if (n == 0) return DualBrainTests.Plan;
                    if (n == 1) return DualBrainTests.Advance;
                    if (n == 7 && body.Contains("笔记末行缺失"))
                    {
                        Interlocked.Increment(ref changes);
                        return "{\"verdict\":\"replan\",\"feedback\":\"改用文档内查找\",\"subgoals\":[{\"title\":\"记录结果\"," +
                            "\"instruction\":\"查找乙课并补全信息\",\"verification\":\"笔记中两门课的时长可见\"}]}";
                    }
                    if (n == 13 && audits == 0 || n == 14) return DualBrainTests.End;
                    if (n == 13) corrected = body.Contains("缺少乙课时长");
                    return "{\"verdict\":\"continue\",\"feedback\":\"核对文档内缺失的内容\"}";
                }
                if (n == 13) keptEvidence = body.Contains("课程甲30分钟") && body.Contains("循序渐进") && body.Contains("改用公开目录");
                if (n > 4 && body.Contains(Convert.ToBase64String(source))) sourceLeaked = true;
                return "{\"message\":\"核对下一项\",\"action\":{\"kind\":\"click\",\"x\":" + (100 + n * 45) + ",\"y\":320}}";
            };
            var cp = await RunGoal(controller, DualBrainTests.Job);
            if (stillMissing)
            {
                Check(cp.Phase == LiveTaskPhase.AwaitingUser && cp.AuditPending && cp.Steps == 17 &&
                    reviews == 2 && audits == 1 && corrected && operations == 14 && launches == 1, "persistent gap must prevent success");
                Console.WriteLine("Dual model expected rejection: persistent omission after correction blocked completion at turn 17.");
                return;
            }
            Check(cp.Phase == LiveTaskPhase.Completed && operations == 14 && launches == 1 && cp.Steps == 17 &&
                reviews == 2 && changes == 1 && cp.ReplanCount == 1 && audits == 2 && keptEvidence && corrected && !cp.AuditPending,
                "dual workflow " + cp.Phase + " steps=" + cp.Steps + " actions=" + operations + " changes=" + changes +
                " audits=" + audits + " continuity=" + keptEvidence + " corrected=" + corrected + " " + cp.Result);
            Check(sawSource && !sourceLeaked, "final audit needs the verified source frame, never replayed to later workers");
            Console.WriteLine("Dual model: 17 turns across 2 simulated windows, 1 replan, incomplete audit, targeted correction, verified on second audit.");
        }

        internal static int Run(bool native = false, bool complex = false)
        {
            var ui = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var path = Path.Combine(Path.GetTempPath(), "KoePilot-GoalStart-" + Guid.NewGuid().ToString("N") + ".dat");
            using (var server = new DualBrainTests.MockChatServer())
            try
            {
                new Preferences { Url = server.Url, Model = "local-goal", SecondLookEnabled = false, LiveScreen = false,
                    DualEnabled = complex, DirectorUrl = complex ? server.Url : "", DirectorModel = complex ? "local-director" : "",
                    SchemaVersion = 2, LiveUrl = "https://dashscope.aliyuncs.com", LiveKey = "test-only",
                    LiveModel = "qwen3.5-omni-flash-realtime", IndependentAsr = true }.Save(path);
                using (var controller = new PanelController(path))
                {
                    controller.ArmHardwareTakeover = false;
                    controller.View.ShowActivated = false;
                    if (!native) { controller.View.IsHitTestVisible = false; controller.View.Opacity = 0; }
                    controller.ConfirmDialog = (title, prompt) => false;
                    controller.Start();
                    ui.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        int code = 1;
                        try
                        {
                            if (native) await CheckWindow(controller, server);
                            else if (complex)
                            {
                                await Complex(controller, server, false);
                                await Complex(controller, server, true);
                            }
                            else await Scenarios(controller, server);
                            code = 0;
                        }
                        catch (Exception ex) { Console.Error.WriteLine(ex); }
                        finally { ui.Shutdown(code); }
                    }));
                    return ui.Run();
                }
            }
            finally
            {
                foreach (var ext in new[] { "", ".history", ".mem" })
                    if (File.Exists(path + ext)) File.Delete(path + ext);
            }
        }
    }
}
