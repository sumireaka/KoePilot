using System;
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
    internal static class LongHorizonTests
    {
        const string Progress = "{\"verdict\":\"progress\",\"evidence\":\"已显示新页码和下一页按钮\",\"remaining\":\"还需核对末页\"}";
        const string Verified = "{\"verdict\":\"verified\",\"evidence\":\"末页可见全部核对结果\",\"remaining\":\"\"}";
        const string Done = "{\"message\":\"核对完毕\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"末页已显示核对结果\"}}";

        static string Click(int i)
        {
            return "{\"message\":\"翻到下一页\",\"action\":{\"kind\":\"click\",\"x\":" + (100 + i * 30 % 800) + ",\"y\":320}}";
        }

        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("Long horizon: " + name);
        }

        static void Reject(string json, bool done, params string[] items)
        {
            try { PostBurstReflection.Parse(json, done, items); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Untrusted review was accepted: " + json);
        }

        static void Advance(LongHorizonEngine budget, int seed, string kind = "click", string feedback = "settled")
        {
            budget.BeginTurn();
            budget.Dispatched(kind, feedback);
            budget.Observe(DualBrainTests.MakeFrame(seed));
        }

        internal static void RunUnit()
        {
            var launchBudget = new LongHorizonEngine();
            launchBudget.BeginTurn();
            launchBudget.Dispatched("open_app", "opened");
            launchBudget.Observe(DualBrainTests.MakeFrame(1));
            Check(launchBudget.RecentProgress == 1 && !launchBudget.RecoveryDue && !launchBudget.Stalled,
                "verified goal launch from no window must count as progress, not stagnant");
            launchBudget.BeginTurn();
            launchBudget.Dispatched("type", "settled");
            launchBudget.Observe(DualBrainTests.MakeFrame(1));
            Check(launchBudget.RecentProgress == 2 && !launchBudget.RecoveryDue && !launchBudget.Stalled,
                "locally settled typing must count as progress even when whole-screen thumbnail looks similar");

            var budget = new LongHorizonEngine();
            budget.Observe(DualBrainTests.MakeFrame(0));
            Check(budget.Limit == 26 && !budget.ReviewDue && budget.Used == 0, "base allowance");
            for (int i = 1; i <= 50; i++)
            {
                Advance(budget, i);
                if (i == 8 || i == 16)
                {
                    Check(budget.ReviewDue, "periodic review");
                    Check(!budget.Reviewed("progress") && !budget.ReviewDue && budget.Limit == 26, "no premature grant");
                }
                else if (i == 26 || i == 34 || i == 42)
                {
                    Check(budget.ReviewDue && budget.Reviewed("progress") && budget.Limit == i + 8, "earned eight more");
                    Check(!budget.Reviewed("progress") && budget.Limit == i + 8, "no double grant");
                }
                else Check(!budget.ReviewDue, "coalesce boundary check " + i);
            }
            Check(budget.Remaining == 0 && !budget.Reviewed("progress") && budget.Limit == 50, "hard stop");
            try { budget.BeginTurn(); throw new Exception("step 51 allowed"); }
            catch (InvalidOperationException) { }

            var idle = new LongHorizonEngine();
            idle.Observe(DualBrainTests.MakeFrame(0));
            for (int i = 1; i <= 6; i++) Advance(idle, i, i % 2 == 0 ? "move" : "wait");
            Check(idle.Stalled && idle.RecentProgress == 0, "passive movement is not progress");
            var cycle = new LongHorizonEngine();
            cycle.Observe(DualBrainTests.MakeFrame(0));
            for (int i = 1; i <= 7; i++) Advance(cycle, i % 2);
            Check(cycle.Stalled && cycle.RecentProgress == 1, "A/B loop detected");
            cycle.Steered();
            Check(cycle.Used == 7 && !cycle.Stalled && cycle.RecentProgress == 0, "steer clears evidence without refund");
            for (int i = 8; i <= 26; i++) Advance(cycle, i, "type", "typed");
            Check(cycle.ReviewDue && !cycle.Reviewed("replan") && cycle.Limit == 26, "review cannot buy time without progress verdict");
            var stale = new LongHorizonEngine();
            stale.Observe(DualBrainTests.MakeFrame(1));
            for (int i = 1; i <= 26; i++) Advance(stale, Math.Min(i, 22));
            Check(!stale.Stalled && !stale.ReviewDue && !stale.Reviewed("progress"), "stale gains cannot extend");
            var failed = new LongHorizonEngine();
            for (int i = 0; i < 6; i++) { failed.BeginTurn(); failed.Observe(DualBrainTests.MakeFrame(i)); }
            Check(failed.Stalled, "failed turns do not earn credit");

            string[] items = { "文件甲", "文件乙" };
            Check(PostBurstReflection.Parse(Progress, false, new string[0]).Verdict == "progress", "read-only progress");
            Check(PostBurstReflection.Parse(Verified, true, new string[0]).Verdict == "verified", "done audit");
            Reject(Progress, true);
            Reject(Verified, false);
            Reject(Verified, true, items);
            Reject(Verified.Replace("}", ",\"action\":{\"kind\":\"click\"}}"), true);
            Reject(Progress.Replace("}", ",\"steps\":[]}"), false);
            Reject(Progress.Replace("}", ",\"goal\":\"新目标\"}"), false);
            Reject(Progress.Replace("}", ",\"budget\":999}"), false);
            Reject(Progress.Replace("}", ",\"verdict\":\"progress\"}"), false);
            Reject(Verified.Replace("\"remaining\":\"\"", "\"remaining\":\"还有一页\""), true);
            Reject(Verified.Replace("}", ",\"proofs\":[\"证据相同\",\"证据相同\"]}"), true, items);
            Check(PostBurstReflection.Parse(Verified.Replace("}", ",\"proofs\":[\"甲已显示页数\",\"乙已显示结果\"]}"), true, items).Verdict == "verified",
                "distinct review proofs");
            Check(!LongHorizonEngine.NeedsAudit("打开设置",new LiveTaskCheckpoint()) &&
                LongHorizonEngine.NeedsAudit("打开设置后再把字号调大",new LiveTaskCheckpoint()) &&
                LongHorizonEngine.NeedsAudit("刚才没完成，请重新检查",new LiveTaskCheckpoint()) &&
                LongHorizonEngine.NeedsAudit("核对设置",new LiveTaskCheckpoint { AuditPending = true }), "audit routing");
            var checklist = new GoalChecklist();
            var state = new LiveTaskState();
            var job = state.Begin(Guid.NewGuid(), "整理清单", "整理清单");
            job.Brief = new GoalStart { Outcomes = new[] { "甲项", "乙项" } };
            job.Outcomes.Add("乙项");
            job.RememberReview(PostBurstReflection.Parse(Progress, false, new string[0]));
            state.RequestPause();
            state.Finish(job.Id, RunOutcomeState.Stopped, "暂停", 20);
            var again = state.Begin(Guid.NewGuid(), job.Goal, "继续", isResume:true);
            Check(again.AuditItems().Length == 2 && again.Reviews.Count == 1, "resume keeps all planned items, no duplicates");
            Reject(Verified.Replace("}", ",\"proofs\":[\"乙项已生效\"]}"), true, again.AuditItems());
            state.Steer(again.Id, "换成另一份清单");
            Check(again.AuditItems().Length == 0 && again.Reviews.Count == 0, "no stale contract after explicit steer");
            Check(checklist.Check(new AgentAction { Kind = "done", Outcomes = new[] { "甲", "甲" } }) != null &&
                !checklist.HasOutcomes, "invalid checklist must not partially pin a goal");
            Console.WriteLine("Horizon: progress, cycles, cap, steering, selective audits, strict read-only protocol passed.");
        }

        static async Task<LiveTaskCheckpoint> Finished(PanelController controller)
        {
            for (int i = 0; i < 1500; i++)
            {
                var cp = controller.TaskState.Current;
                if (cp != null && cp.Phase != LiveTaskPhase.Running) return cp;
                await Task.Delay(30);
            }
            throw new TimeoutException("No terminal task state");
        }

        // Exercise the real WPF controller, screenshot loop, HTTP client and
        // checkpoint transitions. Input is confined to a synthetic dispatcher.
        internal static int RunLoop(bool notepad = false, ActionSpeed speed = ActionSpeed.Balanced)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var path = Path.Combine(Path.GetTempPath(), "KoePilot-Horizon-" + Guid.NewGuid().ToString("N") + ".dat");
            using (var server = new DualBrainTests.MockChatServer())
            try
            {
                new Preferences { Url = server.Url, Model = "local-horizon", ActionSpeed = speed }.Save(path);
                using (var controller = new PanelController(path))
                {
                    var handle = notepad ? Desktop.Foreground() : IntPtr.Zero;
                    if (!notepad)
                    {
                        controller.ArmHardwareTakeover = false;
                        controller.View.ShowActivated = controller.View.IsHitTestVisible = false;
                        controller.View.Opacity = 0;
                    }
                    controller.Start();
                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        int code = 1;
                        try
                        {
                            if (notepad) await Notepad(controller, server, handle, speed);
                            else await Scenarios(controller, server);
                            code = 0;
                        }
                        catch (Exception ex) { Console.Error.WriteLine(ex); }
                        finally { app.Shutdown(code); }
                    }));
                    return app.Run();
                }
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        // This optional live test sends only Page Down, and only while the
        // clearly named, pre-opened scratch file is still in the foreground.
        static async Task Notepad(PanelController controller, DualBrainTests.MockChatServer server, IntPtr handle, ActionSpeed speed)
        {
            const string title = "KoePilot-Horizon-Test";
            var window = AutomationElement.FromHandle(handle);
            int pid = window.Current.ProcessId;
            using (var process = System.Diagnostics.Process.GetProcessById(pid))
                Check(process.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase) &&
                    window.Current.Name.Contains(title), "expected scratch file in Notepad");
            Desktop.BringWindowToFront(handle);
            await Task.Delay(250);
            var doc = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            Check(doc != null && Desktop.Foreground() == handle, "scratch editor");
            var pattern = (TextPattern)doc.GetCurrentPattern(TextPattern.Pattern);
            Check(pattern.DocumentRange.GetText(64).StartsWith(title, StringComparison.Ordinal), "fixture header");
            int[] editorId = doc.GetRuntimeId();
            var previous = pattern.GetSelection().Single().Clone();
            Check(previous.CompareEndpoints(TextPatternRangeEndpoint.Start, pattern.DocumentRange,
                TextPatternRangeEndpoint.Start)==0, "start at the first character of the fixture");
            Console.WriteLine("Real Notepad: action speed " + speed);
            int keys = 0, reviews = 0, audits = 0;
            controller.DispatchTask = (frame, op, token, hint) => {
                var focused = AutomationElement.FocusedElement;
                Check(frame.CapturedForeground == handle && frame.ProcessId == pid && Desktop.Foreground() == handle &&
                    window.Current.Name.Contains(title) && focused != null && focused.GetRuntimeId().SequenceEqual(editorId),
                    "Notepad document focus changed");
                Check(op.Kind == "key" && op.Key == "pagedown" && keys < 27, "only 27 Page Down events allowed");
                Check(frame.Speed == speed, "configured action speed should reach the real dispatcher");
                var current = pattern.GetSelection().Single();
                if (keys > 0)
                    Check(previous.CompareEndpoints(TextPatternRangeEndpoint.Start, current, TextPatternRangeEndpoint.Start) < 0,
                        "Notepad caret did not advance at " + keys);
                previous = current.Clone();
                Desktop.ExecuteAuto(frame, op, token, handle);
                Interlocked.Increment(ref keys);
            };
            server.Reply = body => {
                if (body.Contains("post_burst_reflection"))
                {
                    Console.WriteLine("Notepad: read-only reflection after Page Down " + keys);
                    Interlocked.Increment(ref reviews);
                    return Progress;
                }
                if (body.Contains("done_audit")) { Interlocked.Increment(ref audits); return Verified; }
                return keys < 27 ? "{\"message\":\"翻页\",\"action\":{\"kind\":\"key\",\"key\":\"pagedown\"}}" : Done;
            };
            controller.LaunchAutoGoal("在当前记事本测试文档中依次向下翻页27次，最后核对位置");
            var cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Completed && keys == 27 && reviews == 3 && audits == 1 &&
                cp.StepLimit == 34 && cp.Steps == 28, "Notepad at " + keys + " " + cp.Phase + " " + cp.Result);
            Check(previous.CompareEndpoints(TextPatternRangeEndpoint.Start, pattern.GetSelection().Single(),
                TextPatternRangeEndpoint.Start) < 0, "Notepad final caret");
            Console.WriteLine("Real Notepad: 27 verified Page Down movements, 26 -> 34, audited completion on turn 28.");
        }

        static async Task Scenarios(PanelController controller, DualBrainTests.MockChatServer server)
        {
            int actions = 0, reviews = 0, audits = 0;
            var initial = CostLedger.Current.Summary();
            server.IncludeUsage = true;
            var jpeg = RealtimeTests.MakeSampleJpeg();
            controller.CaptureTask = (edge, token, hwnd, goal) => {
                var frame = DualBrainTests.MakeFrame(1 + Volatile.Read(ref actions));
                frame.Jpeg = jpeg;
                return frame;
            };
            controller.DispatchTask = (frame, op, token, hint) => {
                token.ThrowIfCancellationRequested();
                Check(op.Kind == "click", "only expected synthetic clicks");
                Interlocked.Increment(ref actions);
            };
            server.Reply = body => {
                if (body.Contains("post_burst_reflection")) { Interlocked.Increment(ref reviews); return Progress; }
                if (body.Contains("done_audit")) { Interlocked.Increment(ref audits); return Verified; }
                return actions < 27 ? Click(actions) : Done;
            };
            controller.LaunchAutoGoal("依次翻页核对清单，直到末页");
            var cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Completed && actions == 27 && cp.Steps == 28 && cp.StepLimit == 34 && reviews == 3 && audits == 1,
                "progress beyond 26: phase=" + cp.Phase + " actions=" + actions + " reviews=" + reviews + " audits=" + audits + " " + cp.Result);
            var costs = CostLedger.Current.Summary();
            Check(costs.TotalCalls - initial.TotalCalls == 32 && costs.TotalPrompt - initial.TotalPrompt == 3200 &&
                costs.TotalCompletion - initial.TotalCompletion == 640, "charge all steps and reviews exactly once");
            Console.WriteLine("Horizon: extended beyond step 26, completed at 28 after an independent audit.");

            // Count the initial app launch against the same budget. No screenshot
            // may be requested until the launch has produced a usable window.
            int launches = 0, plans = 0;
            bool retainedPlan = false, sawAuditItems = false;
            actions = reviews = audits = 0;
            var capture = controller.CaptureTask;
            var launch = controller.LaunchGoalApp;
            controller.NeedsGoalStart = () => launches == 0;
            controller.LaunchGoalApp = (app, ct) => {
                Check(app == "浏览器" && plans == 1 && actions == 0, "first action must follow the text-only plan");
                Interlocked.Increment(ref launches);
                return Task.FromResult(true);
            };
            controller.CaptureTask = (edge, ct, hwnd, goal) => {
                Check(launches == 1, "premature capture or repeated launch");
                return capture(edge, ct, hwnd, goal);
            };
            try
            {
                server.Reply = body => {
                    if (body.Contains("goal_start"))
                    {
                        Interlocked.Increment(ref plans);
                        return "{\"app\":\"浏览器\",\"plan\":\"查找资料并逐页核对，一直检查到末页\"," +
                            "\"assumptions\":\"优先公开版\",\"alternative\":\"备用分页索引\",\"outcomes\":[\"目录完整性\",\"末页统计\"]}";
                    }
                    if (body.Contains("post_burst_reflection"))
                        return Interlocked.Increment(ref reviews) == 1 ? Progress.Replace("新页码", "首段编号") : Progress;
                    if (body.Contains("done_audit"))
                    {
                        sawAuditItems = body.Contains("目录完整性") && body.Contains("末页统计");
                        Interlocked.Increment(ref audits);
                        return Verified.Replace("}", ",\"proofs\":[\"目录显示共二十七页\",\"末页汇总有总计行\"]}");
                    }
                    if (actions == 26) retainedPlan = body.Contains("优先公开版") && body.Contains("备用分页索引") && body.Contains("首段编号");
                    return actions < 26 ? Click(actions) : Done;
                };
                controller.LaunchAutoGoal("帮我查找资料并依次核对每一页，直到末页");
                cp = await Finished(controller);
                Check(cp.Phase == LiveTaskPhase.Completed && cp.Steps == 28 && cp.StepLimit == 34 &&
                    cp.EffectCount == 27 && cp.InAppEffectCount == 26 && launches == 1 && actions == 26 &&
                    plans == 1 && reviews == 3 && audits == 1 && !cp.AuditPending, "no-window horizon: " + cp.Phase + " " + cp.Result);
                Check(retainedPlan && sawAuditItems, "initial criteria and first review must survive beyond rolling history");
                Console.WriteLine("Horizon from no window: 1 plan/launch + 26 simulated clicks + verified completion at step 28; 3 reviews, 2 distinct proofs in 1 audit.");
            }
            finally
            {
                controller.NeedsGoalStart = null;
                controller.LaunchGoalApp = launch;
                controller.CaptureTask = capture;
            }

            actions = reviews = audits = 0;
            bool resume = false, sawCheckpoint = false;
            server.Reply = body => {
                if (body.Contains("post_burst_reflection"))
                {
                    Interlocked.Increment(ref reviews);
                    return actions < 26 ? Progress : Progress.Replace("progress", "replan");
                }
                if (body.Contains("done_audit")) { Interlocked.Increment(ref audits); return Verified; }
                if (resume)
                {
                    sawCheckpoint = body.Contains("断点续跑状态") && body.Contains("此前已执行 26 步");
                    return Done;
                }
                return Click(actions);
            };
            controller.LaunchAutoGoal("逐个核对各页中的文字");
            cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Paused && actions == 26 && cp.Steps == 26 &&
                controller.TaskState.GetResumeTarget() == cp, "no dispatch past refused extension");
            resume = true;
            controller.OpenLauncher();
            ((TextBox)controller.View.FindName("Prompt")).Text = "继续";
            ((Button)controller.View.FindName("Start")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var resumed = await Finished(controller);
            Check(resumed.Id != cp.Id && resumed.Goal == cp.Goal && sawCheckpoint && resumed.Phase == LiveTaskPhase.Completed &&
                actions == 26 && audits == 1, "resume via launcher rechecks without replay");
            Console.WriteLine("Horizon: denied extension paused at 26, 继续 restored the same goal and checkpoint without replay.");

            actions = 0;
            int before = server.Calls;
            server.Reply = body => Done;
            controller.LaunchAutoGoal("核对设置界面");
            cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Completed && server.Calls == before + 1, "simple task has no extra review");
            int snapshots = 0;
            bool freshAudit = false;
            var changed = PanelTests.MakeSyntheticJpeg(System.Drawing.Color.Aquamarine);
            controller.CaptureTask = (edge, token, hwnd, goal) => {
                var frame = DualBrainTests.MakeFrame(1);
                frame.Jpeg = Interlocked.Increment(ref snapshots) == 1 ? jpeg : changed;
                return frame;
            };
            server.Reply = body => {
                if (!body.Contains("done_audit")) return Done;
                freshAudit = body.Contains(Convert.ToBase64String(changed)) && !body.Contains(Convert.ToBase64String(jpeg));
                return Verified;
            };
            controller.LaunchAutoGoal("依次检查两个显示项");
            cp = await Finished(controller);
            Check(freshAudit && snapshots == 2 && cp.Steps == 1 && cp.Phase == LiveTaskPhase.Completed,
                "independent completion audit needs a fresh screenshot of the same target");
            controller.CaptureTask = (edge, token, hwnd, goal) => {
                var frame = DualBrainTests.MakeFrame(1);
                frame.Jpeg = jpeg;
                return frame;
            };
            int earlyReviews = 0;
            bool changedStrategy = false;
            server.Reply = body => {
                if (body.Contains("post_burst_reflection")) {
                    Interlocked.Increment(ref earlyReviews);
                    return Progress.Replace("progress", "replan").Replace("还需核对末页", "分页未生效");
                }
                if (actions == 3) changedStrategy = body.Contains("分页未生效");
                return Click(actions);
            };
            controller.LaunchAutoGoal("依次查看各项状态");
            cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Paused && actions == 6 && cp.Steps == 6, "static UI triggers early stop");
            Check(earlyReviews == 1 && changedStrategy, "review stagnant screen once, before the fourth action");

            actions = 0;
            server.Reply = body => body.Contains("done_audit") ? Click(5) : Done;
            controller.LaunchAutoGoal("依次检查两张截图");
            cp = await Finished(controller);
            Check(cp.Resumable && actions == 0 && cp.Phase != LiveTaskPhase.Completed, "audit cannot inject an action or force success");
            Console.WriteLine("Horizon: simple fast path, stall pause and injected audit action blocked.");

            // A pinned checklist survives a pause. A reduced completion claim
            // cannot be approved by a permissive model on the resumed turn.
            const string items = "{\"message\":\"确认结果\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\"," +
                "\"outcomes\":[\"甲项\",\"乙项\"],\"proofs\":[\"甲项显示已开启\",\"乙项显示已更新\"]}}";
            const string incomplete = "{\"verdict\":\"incomplete\",\"evidence\":\"仅能看到甲项已开启\",\"remaining\":\"乙项仍需核对\"}";
            audits = 0;
            bool reconsidered = false;
            server.Reply = body => {
                if (body.Contains("done_audit")) { Interlocked.Increment(ref audits); return incomplete; }
                if (body.Contains("乙项仍需核对")) reconsidered = true;
                return items;
            };
            controller.LaunchAutoGoal("检查设置状态");
            cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Paused && cp.Outcomes.Count == 2 && cp.AuditPending && audits == 2 &&
                reconsidered && actions == 0, "incomplete audit should recheck once, then pause");
            server.Reply = body => {
                if (body.Contains("done_audit")) { Interlocked.Increment(ref audits); return Verified; }
                return Done;
            };
            controller.LaunchAutoGoal(cp.Goal, true);
            cp = await Finished(controller);
            Check(cp.Resumable && cp.Outcomes.Count == 2 && cp.AuditPending && audits == 2, "resume cannot silently drop proofs");
            Console.WriteLine("Horizon expected rejection: withheld evidence blocked an incomplete claim; checklist retained.");
            server.Reply = body => body.Contains("done_audit") ?
                Verified.Replace("}", ",\"proofs\":[\"已开启标记可见\",\"已更新日期可见\"]}") : items;
            controller.LaunchAutoGoal(cp.Goal, true);
            cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Completed && !cp.AuditPending, "resumed checklist finally verified");

            before = server.Calls;
            server.Reply = body => Done;
            controller.LaunchAutoGoal("依次核对设置和结果", false, false, null, true);
            cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Completed && server.Calls == before + 1 && actions == 0, "guide remains isolated");

            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var release = new ManualResetEventSlim())
            {
                server.Reply = body => {
                    if (body.Contains("done_audit"))
                    {
                        entered.TrySetResult(true);
                        release.Wait(3000);
                        return Verified;
                    }
                    return body.Contains("查看字体状态") ? Done.Replace("核对完毕","新目标已核对") : Done;
                };
                controller.LaunchAutoGoal("刚才没完成，请重新检查");
                Check(await Task.WhenAny(entered.Task, Task.Delay(4000)) == entered.Task, "disputed result requires audit");
                controller.ApplyInFlightSteer("查看字体状态");
                release.Set();
                cp = await Finished(controller);
                Check(cp.Phase == LiveTaskPhase.Completed && cp.Goal == "查看字体状态" && cp.Result == "新目标已核对" &&
                    actions == 0, "stale audit cannot finish a steered goal");
            }
            Console.WriteLine("Horizon: pinned checklist, bounded reconsideration, guide isolation and late audit discard passed.");

            // Tests.Main installs a disposable ledger. Reset only that ledger
            // to exercise the charge for one worker request before the audit.
            var ledger = CostLedger.Current;
            ledger.Configure(1.0, 1.0, 0.0, (double)ledger.Summary().TotalCost + 0.00010);
            before = server.Calls;
            server.Reply = body => body.Contains("done_audit") ? Verified : Done;
            controller.LaunchAutoGoal("依次核对两个页面");
            cp = await Finished(controller);
            Check(cp.Phase == LiveTaskPhase.Paused && cp.Result.Contains("预算") && server.Calls == before + 1, "budget blocks additional review");
            Console.WriteLine("Horizon: usage recorded once per model call, monetary budget stopped the next audit.");
        }
    }
}
