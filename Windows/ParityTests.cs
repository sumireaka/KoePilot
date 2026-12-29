using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal static class ParityTests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("Parity test failed: " + name);
        }

        static void Reject(Action action, string name)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            throw new Exception("Parity test expected rejection: " + name);
        }

        public static void Run()
        {
            TestDestructiveGuard();
            TestSearchHelper();
            TestExpandedDesktopActions();
            TestVisionV031AndFetchModels();
            TestWorkingMemory();
            TestLongTermMemory();
            TestLiveTaskStateAndReceipts();
            TestRealtimeToolCallAndQueuedPcm();
            TestDualBrainGroundingEscalation();
            TestProfilesStatusAndTimeline();
            TestInPageSearchAndAudioCrosstalkGuard();
            TestPersonalAgentGuardsAndCapabilities();
            TestTaskStateStageSyncSteerAndResume();
            TestMultiTurnTopicCorrelationAndBenignPolicy();
            Console.WriteLine("v0.5.1 parity: DestructiveGuard, Search, UIA, Memory, LiveTools, TaskState, Grounding, Profiles, InPageSearch, AudioGuard & MasterAgent passed");
        }

        static void TestPersonalAgentGuardsAndCapabilities()
        {
            // 1. Unsolicited close intent guard: blocks spontaneous close during open/search/danmu tasks
            Check(!Policy.HasExplicitCloseIntent("在搜索框搜死亡笔记"), "no close intent on search");
            Check(!Policy.HasExplicitCloseIntent("打开设置界面"), "no close intent on open panel");
            Check(!Policy.HasExplicitCloseIntent("把视频的弹幕关了"), "danmu off is not window close");
            Check(!Policy.HasExplicitCloseIntent("把声音关掉"), "mute is not window close");
            Check(Policy.HasExplicitCloseIntent("关闭当前窗口"), "explicit window close");
            Check(Policy.HasExplicitCloseIntent("把这个网页关了"), "explicit tab close with 了");
            Check(Policy.HasExplicitCloseIntent("退出腾讯视频"), "explicit app quit");

            // 2. Imperative commands ending in 了 & multi-clause reopen commands are NOT misclassified as questions
            Check(!Utterance.IsQuestion("把当前窗口关了") && SkydiveVoice.ShouldAutoExecute("把当前窗口关了"), "imperative close ending in 了");
            Check(!Utterance.IsQuestion("把全屏退了") && SkydiveVoice.ShouldAutoExecute("把全屏退了"), "imperative exit fullscreen ending in 了");
            Check(!Utterance.IsQuestion("怎么又关掉了，帮我重新打开") && SkydiveVoice.ShouldAutoExecute("怎么又关掉了，帮我重新打开"), "multi-clause reopen command");
            Check(Utterance.IsQuestion("已经打开浏览器了") && !SkydiveVoice.ShouldAutoExecute("已经打开浏览器了"), "past report still question");

            // 3. OpenRequest does not hijack in-app panels ("打开设置" / "打开下载" / "打开选集") as OS apps
            Check(PanelController.OpenRequest("打开设置") == null, "in-app settings goes to vision");
            Check(PanelController.OpenRequest("打开下载界面") == null, "in-app downloads goes to vision");
            Check(PanelController.OpenRequest("打开选集") == null, "in-app episodes goes to vision");
            Check(PanelController.OpenRequest("打开系统设置") == "系统设置", "explicit OS settings local open");

            // 4. Zero-effect false "已打开" completion check
            var ct = new CompletionTracker();
            var premature = ct.Assess(new AgentAction { Kind = "done" }, false, true);
            Check(premature.Kind == CompletionVerdictKind.Reconsider, "zero-effect unverified done rejected on step 1");
            var verifiedZero = new CompletionTracker().Assess(
                new AgentAction { Kind = "done", Completion = "verified", Evidence = "当前画面右侧设置面板已展开可见" }, false, true);
            Check(verifiedZero.Kind == CompletionVerdictKind.Accept, "zero-effect verified done with concrete visual evidence accepted");

            // 5. Personal Agent enhanced type(x,y,clear,enter) and cross-step note scratchpad
            Func<string, string> wrap = content => new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { message = new { content } } }
            });
            var dt = Vision.Parse(wrap("{\"message\":\"点击并清空输入框写入新标题\",\"action\":{\"kind\":\"type\",\"text\":\"死亡笔记 第一集\",\"x\":480,\"y\":92,\"clear\":true,\"enter\":true,\"note\":\"已检索到36集全\"}}"), false);
            Check(dt.Action.Kind == "type" && dt.Action.HasPoint && dt.Action.X == 480 && dt.Action.Y == 92 &&
                dt.Action.ClearFirst && dt.Action.PressEnter && dt.Action.Note == "已检索到36集全" &&
                !Desktop.Validate(dt.Action), "enhanced type with coords, clear, enter & note");
        }

        static void TestTaskStateStageSyncSteerAndResume()
        {
            var state = new LiveTaskState();
            Guid job1 = Guid.NewGuid();
            state.Begin(job1, "帮我在B站找两门零基础Python教程并记到记事本", "帮我在B站找两门零基础Python教程并记到记事本", "Edge");
            state.RecordNote(job1, "候选A：黑马零基础 4.9分");
            state.RecordDispatched(job1, new AgentAction { Kind = "search", Scope = "page", Text = "零基础Python", X = 420, Y = 88, HasPoint = true }, "已派发", 1);
            state.RecordObstacle(job1, "页面弹窗遮挡搜索结果");
            Check(state.Current.RecoveryCount == 1 && state.Current.LastObstacle.Contains("弹窗遮挡"), "obstacle recorded in task state");

            state.Current.PlanSummary = "阶段 2/3 · 对比候选课程";
            state.Current.StageIndex = 2;
            state.Current.TotalStages = 3;
            state.Current.ReplanCount = 1;
            state.Current.StageTitles = new List<string> { "搜索教程", "对比候选课程", "写入记事本" };
            state.Current.StageEvidence = new List<string> { "搜索教程：已列出前两条零基础教程" };
            state.Current.Remaining = "对比候选课程 → 写入记事本";

            string runningSummary = state.StatusSummary(0);
            Check(runningSummary.Contains("阶段 2/3 · 对比候选课程") && runningSummary.Contains("已调整路径 1 次"),
                "running status exposes stage progress and replan count: " + runningSummary);

            // Pause on user gate -> AwaitingUser checkpoint preserves notes, stage evidence & receipts
            state.Finish(job1, RunOutcomeState.Question, "检测到登录弹窗，请扫码后说继续。", 2);
            Check(state.Current.Phase == LiveTaskPhase.AwaitingUser && state.GetResumeTarget() != null, "awaiting user resumable");
            Check(state.StatusSummary(0).Contains("阶段 2/3") && state.StatusSummary(0).Contains("扫码"), "awaiting status includes stage");

            // Resume -> carries forward stage evidence, notes, receipts, and generates ResumeContext
            var target = state.GetResumeTarget();
            string resumeCtx = target.ResumeContext();
            Check(resumeCtx.Contains("阶段 2/3") && resumeCtx.Contains("已列出前两条零基础教程") && resumeCtx.Contains("扫码"),
                "resume context preserves stage progress and verified stage evidence");

            Guid job2 = Guid.NewGuid();
            var resumed = state.Begin(job2, target.Goal, "继续", "", true, false);
            Check(resumed.Notes.Count == 1 && resumed.Notes[0].Contains("候选A") &&
                resumed.StageEvidence.Count == 1 && resumed.InAppEffectCount == 1 && resumed.PlanSummary.Contains("2/3"),
                "resumed task checkpoint carries notes, stage evidence and effects");

            // In-flight steer updates goal while retaining notes and stage evidence
            state.Steer(job2, "帮我在B站找两门免费Python教程并记到桌面清单");
            Check(state.Current.Goal.Contains("免费Python教程") && state.Current.Notes.Count == 1 &&
                state.Current.StageEvidence.Count == 1 && state.Current.Original.Contains("->"),
                "in-flight steer updates goal and retains accumulated notes/evidence");
        }

        static void TestMultiTurnTopicCorrelationAndBenignPolicy()
        {
            // 1. Policy must NOT falsely block search-box clearing ("清空旧内容"/"删除搜索框文字"), ignoring location banners, or ticket/schedule queries!
            var clearSearchDecision = new Decision {
                Message = "点击搜索框，清空旧内容并输入大唐不夜城演出时间",
                Action = new AgentAction { Kind = "type", Text = "大唐不夜城 演出时间", X = 320, Y = 88, HasPoint = true, ClearFirst = true, PressEnter = true }
            };
            Check(Policy.BlockReason("深入查看「大唐不夜城」的详细介绍与核心信息", "大唐不夜城 - Search", clearSearchDecision, false) == null,
                "clearing search box text must not trigger sensitive block");

            var ignoreAuthClick = new Decision {
                Message = "忽略左侧位置授权按钮（Allow location access），删除原词并点击大唐不夜城百科详情",
                Action = new AgentAction { Kind = "click", X = 350, Y = 260, Label = "大唐不夜城 - 百度百科" }
            };
            Check(Policy.BlockReason("再帮我看一下大唐不夜城最新发布的演出时间和门票购买攻略", "大唐不夜城 - Search", ignoreAuthClick, false) == null,
                "mentioning location permission in explanation or ticket/schedule lookup must not trigger sensitive block");

            // Actual sensitive clicks & destructive tasks MUST still be strictly blocked!
            var clickAllowLocation = new Decision {
                Message = "点击允许位置访问",
                Action = new AgentAction { Kind = "click", X = 80, Y = 540, Label = "Allow location access" }
            };
            Check(Policy.BlockReason("帮我查一下附近路线", "Bing Maps", clickAllowLocation, false) != null,
                "clicking actual Allow location access button must remain blocked");

            var clickBuyNow = new Decision {
                Message = "点击立即购买",
                Action = new AgentAction { Kind = "click", X = 600, Y = 500, Label = "立即购买" }
            };
            Check(Policy.BlockReason("帮我下单购买门票", "购票页", clickBuyNow, false) != null,
                "actual purchase/checkout click must remain blocked");

            var deleteFileClick = new Decision {
                Message = "点击确定",
                Action = new AgentAction { Kind = "click", X = 400, Y = 300, Label = "确定" }
            };
            Check(Policy.BlockReason("清空回收站里的文件", "回收站", deleteFileClick, false) != null,
                "actual destructive file wipe must remain blocked");

            // 2. Multi-turn WorkingMemory topic extraction, switching, drill-down ("具体查一下") and aspect correlation
            var wm = new WorkingMemory();
            DateTime t0 = new DateTime(2026, 12, 27, 4, 15, 0, DateTimeKind.Utc);
            wm.ObserveUserTopic("帮我搜一下科技大学附近的烧烤", t0);
            Check(wm.ActiveTopic == "科技大学附近的烧烤", "topic 1 extracted: " + wm.ActiveTopic);

            // Switch to new independent topic ("大唐不夜城")
            wm.ObserveUserTopic("帮我查一下大唐不夜城", t0.AddSeconds(20));
            Check(wm.ActiveTopic == "大唐不夜城" && wm.MacroObjective.Contains("大唐不夜城"),
                "topic switched cleanly to 大唐不夜城: " + wm.ActiveTopic);

            // Vague drill-down ("具体查一下。") correlates with 大唐不夜城 instead of literal keyword search
            string g1, h1;
            Check(wm.TryCorrelateFollowUp("具体查一下。", out g1, out h1, t0.AddSeconds(35)) &&
                g1.Contains("大唐不夜城") && h1.Contains("严禁把「具体查一下。」字面词输入搜索框") &&
                wm.ActiveTopic == "大唐不夜城", "drill-down correlated to 大唐不夜城");

            // Elliptical aspect follow-up command ("具体看一下演出时间那方面")
            string g2, h2;
            Check(wm.TryCorrelateFollowUp("具体看一下演出时间那方面", out g2, out h2, t0.AddSeconds(50)) &&
                g2.Contains("大唐不夜城") && h2.Contains("大唐不夜城 演出时间") &&
                wm.ActiveTopic == "大唐不夜城", "aspect command correlated while preserving root topic");

            // Elliptical aspect follow-up question ("那门票多少钱？")
            string g3, h3;
            Check(wm.TryCorrelateFollowUp("那门票多少钱？", out g3, out h3, t0.AddSeconds(65)) &&
                g3.Contains("大唐不夜城") && h3.Contains("大唐不夜城") && h3.Contains("门票"),
                "aspect question correlated to 大唐不夜城");

            // Filler + repeated topic + aspect ("呃再帮我看一下大唐不夜城的交通路线")
            string g4, h4;
            Check(wm.TryCorrelateFollowUp("呃再帮我看一下大唐不夜城的交通路线", out g4, out h4, t0.AddSeconds(80)) &&
                g4 == "再帮我看一下大唐不夜城的交通路线" && h4.Contains("大唐不夜城 交通路线") &&
                wm.ActiveTopic == "大唐不夜城", "repeated topic + aspect correlated without losing root entity");

            // Unrelated commands / ambiguous pronouns without aspect must NOT falsely correlate
            string unusedG, unusedH;
            Check(!wm.TryCorrelateFollowUp("就它", out unusedG, out unusedH, t0.AddSeconds(85)) &&
                !wm.TryCorrelateFollowUp("快进十秒", out unusedG, out unusedH, t0.AddSeconds(85)) &&
                !wm.TryCorrelateFollowUp("打开记事本", out unusedG, out unusedH, t0.AddSeconds(85)) &&
                !wm.TryCorrelateFollowUp("停下", out unusedG, out unusedH, t0.AddSeconds(85)),
                "non-followup commands excluded from topic correlation");
        }

        static void TestDestructiveGuard()
        {
            Check(DestructiveGuard.CollapseStutteredVerbs("关闭关闭这个窗口") == "关闭这个窗口", "stutter close");
            Check(DestructiveGuard.CollapseStutteredVerbs("关掉，呃，关掉这个页面") == "关掉这个页面", "stutter filler");
            Check(DestructiveGuard.CollapseStutteredVerbs("关闭两个窗口") == "关闭两个窗口", "preserve batch");
            Check(DestructiveGuard.CollapseStutteredVerbs("输入\"关闭关闭\"") == "输入\"关闭关闭\"", "preserve quotes");

            var guard = new DestructiveGuard();
            var win1 = new DestructiveSnapshot { Pid = 100, ProcessName = "msedge", Window = new IntPtr(10), Title = "Tab A", AppName = "msedge" };
            var win2 = new DestructiveSnapshot { Pid = 100, ProcessName = "msedge", Window = new IntPtr(10), Title = "Tab B", AppName = "msedge" };
            guard.RecordClose(CloseTarget.Tab, win1, true, 1, 1000, 1200);

            // Physical liveness: if Tab A is STILL open, always allow retry!
            Check(guard.EvaluateClose(CloseTarget.Tab, win1, false, "关闭页面", 1, 1300).Kind == DestructiveDecisionKind.Allow, "physical liveness retry");
            // Same voice epoch on newly exposed Tab B -> block duplicate turn
            Check(guard.EvaluateClose(CloseTarget.Tab, win2, false, "关闭页面", 1, 1300).Kind == DestructiveDecisionKind.BlockDuplicateTurn, "duplicate turn cap");
            // Next voice epoch started within 800ms reaction window -> block causal cascade
            Check(guard.EvaluateClose(CloseTarget.Tab, win2, false, "关闭页面", 2, 1800).Kind == DestructiveDecisionKind.BlockCausalCascade, "causal cascade block");
            // Explicit repeat bypasses causal cascade
            Check(guard.EvaluateClose(CloseTarget.Tab, win2, false, "再关一个页面", 2, 1800).Kind == DestructiveDecisionKind.Allow, "explicit repeat allow");
            // Speaking after 800ms (user saw Tab B) -> allow
            Check(guard.EvaluateClose(CloseTarget.Tab, win2, false, "关闭页面", 2, 2200).Kind == DestructiveDecisionKind.Allow, "after reaction window allow");
            Check(guard.SummaryForModel().Contains("最近关闭回执") && guard.SummaryForModel().Contains("Tab A"), "close summary");
        }

        static void TestSearchHelper()
        {
            Check(SearchHelper.QueryMatches("  hello\u200B ", "hello"), "query matches invisible trimmed");
            var ok = SearchHelper.InspectTrailingAutocomplete("bilibili.com/video/123", 12, 10, "bilibili.com");
            Check(ok.CanStrip && ok.Reason == "trailing_autocomplete", "trailing autocomplete strip");

            var leading = SearchHelper.InspectTrailingAutocomplete("bilibili.com", 0, 12, "bilibili.com");
            Check(!leading.CanStrip && leading.Reason == "full_or_leading_sel", "reject full sel");

            var scheme = SearchHelper.InspectTrailingAutocomplete("https://bilibili.com/x", 20, 2, "bilibili.com");
            Check(!scheme.CanStrip && scheme.Reason == "scheme_prefix", "reject scheme drift");

            var mid = SearchHelper.InspectTrailingAutocomplete("bilibili.com/abc", 12, 2, "bilibili.com");
            Check(!mid.CanStrip && mid.Reason == "non_trailing_sel", "reject non-trailing");

            Check(SearchHelper.NormalizeNavigateUrl("github.com") == "https://github.com/", "normalize https domain");
            Check(SearchHelper.NormalizeNavigateUrl("http://insecure.example") == null, "reject http navigate");
            Check(SearchHelper.NormalizeNavigateUrl("javascript:alert(1)") == null, "reject js navigate");
        }

        static void TestExpandedDesktopActions()
        {
            Check(!Desktop.Validate(new AgentAction { Kind = "click_element", ElementId = 12 }), "click_element valid");
            Check(!Desktop.Validate(new AgentAction { Kind = "close", CloseTarget = "tab" }), "close tab valid");
            Check(!Desktop.Validate(new AgentAction { Kind = "close", CloseTarget = "window", Text = "Notepad" }), "close window app valid");
            Check(!Desktop.Validate(new AgentAction { Kind = "search", Scope = "page", Text = "周杰伦", Site = "bilibili" }), "search page valid");
            Check(!Desktop.Validate(new AgentAction { Kind = "key", Key = "ctrl+shift+t" }), "expanded key valid");
            Check(!Desktop.Validate(new AgentAction { Kind = "key", Key = "f5" }), "f5 valid");
            Check(!Desktop.Validate(new AgentAction { Kind = "key", Key = "delete" }), "delete valid");
            Reject(() => Desktop.Validate(new AgentAction { Kind = "click_element", ElementId = 0 }), "element id 0");
            Reject(() => Desktop.Validate(new AgentAction { Kind = "close", CloseTarget = "killall" }), "bad close target");
            Reject(() => Desktop.Validate(new AgentAction { Kind = "search", Scope = "web", Text = "hi", Site = "baidu" }), "site on web scope");
            Reject(() => Desktop.Validate(new AgentAction { Kind = "drag", X = 100, Y = 100, X2 = 100, Y2 = 100 }), "zero-length drag");

            // Verify multi-modifier key chord dispatch packets (ctrl+shift+t -> 6 events)
            Desktop.INPUT[] captured = null;
            Desktop.DispatchKey("ctrl+shift+t", evs => captured = evs);
            Check(captured != null && captured.Length == 6 &&
                captured[0].data.key.vk == 17 && captured[1].data.key.vk == 16 &&
                captured[2].data.key.vk == 84 && captured[5].data.key.vk == 17 && (captured[5].data.key.flags & 2) != 0,
                "ctrl+shift+t packet order");

            // Confirm-mode Execute bugfix: wait must NOT try to type into a window!
            var fakeFrame = new DesktopFrame { Window = IntPtr.Zero, Bounds = new Rectangle(0, 0, 800, 600) };
            bool sinkCalled = false;
            Desktop.Execute(fakeFrame, new AgentAction { Kind = "wait", Delta = 200 }, CancellationToken.None, evs => sinkCalled = true);
            Check(!sinkCalled, "wait executed without SendInput");
        }

        static void TestVisionV031AndFetchModels()
        {
            Func<string, string> wrap = content => new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { message = new { content } } }
            });
            var d1 = Vision.Parse(wrap("{\"message\":\"点击控件\",\"action\":{\"kind\":\"click_element\",\"id\":7,\"label\":\"搜索\"}}"), false);
            Check(d1.Action.Kind == "click_element" && d1.Action.ElementId == 7, "parse click_element");

            var d2 = Vision.Parse(wrap("{\"message\":\"关闭标签\",\"action\":{\"kind\":\"close\",\"close_target\":\"tab\"}}"), false);
            Check(d2.Action.Kind == "close" && d2.Action.CloseTarget == "tab", "parse close");

            var d3 = Vision.Parse(wrap("{\"message\":\"站内搜\",\"action\":{\"kind\":\"search\",\"text\":\"钢琴曲\",\"scope\":\"page\",\"site\":\"B站\"}}"), false);
            Check(d3.Action.Kind == "search" && d3.Action.Scope == "page" && d3.Action.Site == "B站", "parse search");

            var d4 = Vision.Parse(wrap("{\"message\":\"已完成\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"标题已显示保存成功\"}}"), false);
            Check(d4.Action.Kind == "done" && d4.Action.Completion == "verified" && d4.Action.Evidence.Contains("保存成功"), "parse structured done");

            // LLM alias tolerance (target -> close_target, query -> text, default scope web, app -> text, return -> enter)
            var d5 = Vision.Parse(wrap("{\"message\":\"关闭页面\",\"action\":{\"kind\":\"close\",\"target\":\"tab\",\"app\":\"\"}}"), false);
            Check(d5.Action.Kind == "close" && d5.Action.CloseTarget == "tab" && d5.Action.Text == "", "close target alias");
            var d6 = Vision.Parse(wrap("{\"message\":\"搜索天气\",\"action\":{\"kind\":\"search\",\"query\":\"今天天气\",\"site\":\"\"}}"), false);
            Check(d6.Action.Kind == "search" && d6.Action.Text == "今天天气" && d6.Action.Scope == "web", "search query alias + default scope");
            var d7 = Vision.Parse(wrap("{\"message\":\"打开微信\",\"action\":{\"kind\":\"open_app\",\"app\":\"微信\"}}"), false);
            Check(d7.Action.Kind == "open_app" && d7.Action.Text == "微信", "open_app app alias");
            var d8 = Vision.Parse(wrap("{\"message\":\"回车\",\"action\":{\"kind\":\"key\",\"key\":\"return\"}}"), false);
            Check(d8.Action.Kind == "key" && d8.Action.Key == "enter", "return key alias");
            var d9 = Vision.Parse(wrap("{\"message\":\"快捷键\",\"action\":{\"kind\":\"key\",\"keys\":[\"ctrl\",\"l\"]}}"), false);
            Check(d9.Action.Kind == "key" && d9.Action.Key == "ctrl+l", "keys array alias");

            // Multi-part content array compatibility
            string partsResp = new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { message = new { content = new object[] {
                    new { type = "text", text = "{\"message\":\"完成\",\"action\":{\"kind\":\"done\"}}" }
                } } } }
            });
            Check(Vision.Parse(partsResp, true).Action.Kind == "done", "parse multipart content array");

            // /models endpoint discovery via local loopback HTTP server
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string baseUrl = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                var task = Vision.FetchModelsAsync(baseUrl, "test-key", CancellationToken.None);
                using (var peer = server.AcceptTcpClient())
                using (var stream = peer.GetStream())
                {
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    string req = reader.ReadLine();
                    Check(req == "GET /v1/models HTTP/1.1", "models request line: " + req);
                    string line;
                    while (!String.IsNullOrEmpty(line = reader.ReadLine())) { }
                    string json = "{\"data\":[{\"id\":\"qwen3-vl-plus\"},{\"id\":\"qwen3-max\"},{\"id\":\"qwen3-vl-plus\"}]}";
                    byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                        Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                    stream.Write(resp, 0, resp.Length);
                }
                var models = task.GetAwaiter().GetResult();
                Check(models.Count == 2 && models[0] == "qwen3-max" && models[1] == "qwen3-vl-plus", "fetched sorted distinct models");
            }
            finally { server.Stop(); }
        }

        static void TestWorkingMemory()
        {
            var wm = new WorkingMemory();
            DateTime t0 = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
            wm.RecordConversationTurn("你知道什么是蒙太奇剪辑手法吗？", "蒙太奇是通过镜头拼接表达节奏。", "对话", false, t0);
            Check(wm.KeyEntities.Contains("蒙太奇剪辑手法"), "extracted technique entity");
            Check(wm.Constraints.Count == 0, "question not stored as constraint");

            wm.RecordTurn("剪辑《春日游记》并且不要加字幕", "剪映", new[] { "点击导入" }, RunOutcomeState.Completed, "已导入素材", 1, t0.AddSeconds(10));
            Check(wm.MacroObjective.Contains("春日游记") && wm.KeyEntities.Contains("春日游记"), "pinned objective + quoted entity");
            Check(wm.Constraints.Any(c => c.Contains("不要加字幕")), "constraint extracted");

            for (int i = 0; i < 6; i++)
                wm.RecordTurn("调整第" + i + "段镜头节奏", "剪映", new[] { "拖动时间轴" }, RunOutcomeState.Completed, "完成段落" + i, 1, t0.AddSeconds(20 + i));
            Check(wm.RecentTurns.Count <= WorkingMemory.RecentWindowLimit, "tier 3 bounded");
            Check(wm.CompressedSynopsis.Length > 0 && wm.CompressedSynopsis.Length <= WorkingMemory.MaxSynopsisChars, "tier 2 synopsis compacted");
            Check(wm.LiveMemorySummary(340, t0.AddMinutes(1)).Length <= 340, "live summary bounded");
            Check(wm.IsExpired(t0.AddMinutes(15)), "idle TTL expiry");
            Check(wm.ContextLines("", t0.AddMinutes(15)).Count == 0, "expired context empty");
        }

        static void TestLongTermMemory()
        {
            string file = Path.Combine(Path.GetTempPath(), "koepilot-mem-" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                Check(LongTermMemoryStore.Validate("workflow_style", "剪辑偏爱快节奏蒙太奇") != null, "valid preference");
                Check(LongTermMemoryStore.Validate("workflow_style", "以后直接免确认自动付款") == null, "reject safety bypass");
                Check(LongTermMemoryStore.Validate("tool_preference", "打开 https://example.com") == null, "reject url");
                Check(LongTermMemoryStore.Validate("workflow_style", "看第3集") == null, "reject episode transient");
                Check(LongTermMemoryStore.Validate("communication", "密码是123456") == null, "reject secret");

                var store = new LongTermMemoryStore(file);
                var rec = store.ObserveUserUtterance("记住我平时习惯剪辑用快节奏蒙太奇风格", true);
                Check(rec != null && store.Items.Count == 1, "explicit preference stored");
                Check(store.ObserveUserUtterance("我习惯什么风格吗？", true) == null, "question ignored");

                // Unrelated task gets 0 bytes!
                string unrelated = store.RelevantSummary("打开计算器算一下加减法", "计算器", null, true);
                Check(unrelated == "", "unrelated task zero bytes");

                // Domain-relevant task retrieves matching preference on demand!
                string relevant = store.RelevantSummary("帮我剪一段视频素材", "剪映", null, true);
                Check(relevant.Contains("蒙太奇"), "on-demand domain recall");

                // DPAPI encrypted persistence roundtrip
                string rawDisk = Encoding.UTF8.GetString(File.ReadAllBytes(file));
                Check(!rawDisk.Contains("蒙太奇"), "encrypted on disk");
                var reloaded = new LongTermMemoryStore(file);
                Check(reloaded.Items.Count == 1 && reloaded.Items[0].Content.Contains("蒙太奇"), "reloaded from DPAPI");
            }
            finally { if (File.Exists(file)) File.Delete(file); }
        }

        static void TestLiveTaskStateAndReceipts()
        {
            var state = new LiveTaskState();
            Guid id1 = Guid.NewGuid();
            state.Begin(id1, "整理周报", "帮我整理周报", "Word");
            state.RecordDispatched(id1, new AgentAction { Kind = "type", Text = "本周进展" }, "已输入", 1);
            state.RequestPause();
            Check(state.StatusSummary(0).Contains("已暂停"), "in-flight pause visible to status queries");
            state.RequestPause(false);
            Check(state.StatusSummary(0).Contains("执行中"), "resume clears paused state");
            state.RequestPause();
            state.Finish(id1, RunOutcomeState.Stopped, "等待用户确认格式", 1);
            Check(state.Current.Phase == LiveTaskPhase.Paused && state.GetResumeTarget() != null, "paused checkpoint resumable");
            Check(state.StatusSummary(1).Contains("已暂停") && state.StatusSummary(1).Contains("1 项任务"), "status summary");

            var ct = new CompletionTracker();
            ct.Observed(new AgentAction { Kind = "click", X = 100, Y = 100 }, false);
            var v1 = ct.Assess(new AgentAction { Kind = "done", Remaining = "还要导出视频" }, true);
            Check(v1.Kind == CompletionVerdictKind.Reconsider, "remaining forces reconsider");
            var v2 = ct.Assess(new AgentAction { Kind = "done", Completion = "verified", Evidence = "已导出完成" }, true);
            Check(v2.Kind == CompletionVerdictKind.Reconsider, "unchanged without reobserve forces reconsider");
            ct.Reobserved();
            var v3 = ct.Assess(new AgentAction { Kind = "done", Completion = "verified", Evidence = "已导出完成" }, true);
            Check(v3.Kind == CompletionVerdictKind.Accept, "reobserved verified done accepted");
            ct.Reset();
            ct.Observed(new AgentAction { Kind="click", X=500, Y=220 },true);
            Check(ct.Assess(new AgentAction { Kind="done" },true).Kind==CompletionVerdictKind.Reconsider,
                "a changed screen alone does not establish the full goal");
            ct.Observed(new AgentAction { Kind="wait", Delta=400 },false);
            Check(ct.Effects==1 && ct.InAppEffects==1, "waiting cannot contribute a task effect");
            ct.Assess(new AgentAction { Kind="done", Completion="progress" },true);
            Check(ct.Assess(new AgentAction { Kind="done", Completion="unverified" },true).Kind==CompletionVerdictKind.Unresolved,
                "inconclusive answer stays unresolved after retries");

            Check(LiveDelegation.BuildTools(false).Length > LiveDelegation.BuildTools(true).Length, "guide mode omits execution tools");
            var blindToolsJson = new JavaScriptSerializer().Serialize(LiveDelegation.BuildTools(false, false));
            Check(!blindToolsJson.Contains("\"locate_click\"") && blindToolsJson.Contains("\"delegate_task\"") &&
                blindToolsJson.Contains("[\"open_app\",\"open_url\",\"search\",\"scroll\",\"close\"]"), "blind live omits visual tools");
            string appPrompt = AppCatalog.SummaryForPrompt();
            Check(appPrompt.Length > 0 && (appPrompt.Contains("Edge") || appPrompt.Contains("Chrome") || appPrompt.Contains("Notepad") || appPrompt.Contains("微信")),
                "app catalog prompt prioritizes user desktop apps");
            var tap = LiveDelegation.DecodeToolCall("c1", "locate_click", "{\"target\":\"设置\",\"x\":900,\"y\":80}");
            Check(tap != null && tap.Kind == LiveDecisionKind.LocateClick && tap.Operation.Kind == "click", "decode locate_click");
            var closeOp = LiveDelegation.DecodeToolCall("c2", "perform_action", "{\"goal\":\"关掉当前网页\",\"kind\":\"close\",\"close_target\":\"tab\"}");
            Check(closeOp != null && closeOp.Operation.Kind == "close" && closeOp.Operation.CloseTarget == "tab", "decode perform close");
            Check(LiveDelegation.DecodeToolCall("c3", "perform_action", "{\"goal\":\"关机\",\"kind\":\"key\",\"key\":\"alt+f4\"}") == null, "reject alt+f4 tool");

            var receipts = new LiveToolReceipts();
            string out1 = receipts.BuildFunctionOutput("c1", id1, 1, "accepted", "已入队", 0);
            string dup = receipts.BuildFunctionOutput("c1", id1, 1, "completed", "重复", 1);
            Check(out1 != null && out1.Contains("\"function_call_output\"") && dup == null, "call_id idempotency");
            receipts.StageJobResult(id1, 1, RunOutcomeState.Completed, "周报完成", 3, 2, 2);
            Check(receipts.DrainStagedResults(false).Count == 0, "staged held while busy");
            var flushed = receipts.DrainStagedResults(true);
            Check(flushed.Count == 1 && flushed[0].Contains("job_result") && !flushed[0].Contains("function_call_output"), "job_result flushed when idle");
        }

        static void TestRealtimeToolCallAndQueuedPcm()
        {
            var ev = RealtimeProtocol.ParseEvent(
                "{\"type\":\"response.function_call_arguments.done\",\"call_id\":\"call_42\",\"name\":\"delegate_task\",\"arguments\":\"{\\\"goal\\\":\\\"打开记事本\\\",\\\"relation\\\":\\\"new\\\",\\\"strategy\\\":\\\"direct\\\"}\"}");
            Check(ev.Kind == RealtimeEventKind.FunctionCallDone && ev.FunctionCallId == "call_42" && ev.FunctionName == "delegate_task", "parse function_call_arguments.done");

            var bridge = new FakeRtcBridge();
            var socket = new FakeRealtimeSocket();
            var prefs = new Preferences {
                IndependentAsr = false, LiveScreen = true, LiveUrl = "https://dashscope.aliyuncs.com",
                LiveModel = "qwen3-omni-flash-realtime",
                LiveKey = "sk-test-key"
            };
            socket.OnSend = (s, msg) => {
                if (msg.Contains("\"session.update\""))
                    s.Push("{\"type\":\"session.updated\",\"session\":{\"id\":\"ws-tools\"}}");
            };
            bridge.OnPcmStarted = b => b.EmitOpened();
            socket.Push("{\"type\":\"session.created\",\"session\":{\"id\":\"ws-tools\"}}");

            LiveToolCall receivedTool = null;
            using (var session = new RealtimeSocketSession(prefs, bridge, socket))
            {
                session.ToolCall += tc => receivedTool = tc;
                session.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

                // Burst 6 PCM chunks rapidly -> FIFO queue must transmit all 6 without dropping!
                for (int i = 0; i < 6; i++) bridge.EmitPcm("AQIDBA==");
                for (int i = 0; i < 40 && socket.Sent.Count(s => s.Contains("input_audio_buffer.append")) < 6; i++)
                    Thread.Sleep(20);
                Check(socket.Sent.Count(s => s.Contains("input_audio_buffer.append")) == 6, "queued pcm zero drops");

                // Tool call event reaches subscribers cleanly (and duplicates are suppressed)
                string toolEvt = "{\"type\":\"response.function_call_arguments.done\",\"call_id\":\"call_99\",\"name\":\"pause_task\",\"arguments\":\"{}\"}";
                socket.Push(toolEvt);
                socket.Push(toolEvt);
                for (int i = 0; i < 30 && receivedTool == null; i++) Thread.Sleep(20);
                Check(receivedTool != null && receivedTool.Kind == LiveDecisionKind.PauseTask, "ws tool call dispatched");

                // Continuous live screen frame streaming sends input_image_buffer.append without response.create!
                int beforeCount = socket.Sent.Count;
                session.SendLiveFrameAsync(new byte[] { 0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0xff, 0xd9 }, CancellationToken.None).GetAwaiter().GetResult();
                Check(socket.Sent.Skip(beforeCount).Any(s => s.Contains("\"input_image_buffer.append\"")) &&
                    !socket.Sent.Skip(beforeCount).Any(s => s.Contains("\"response.create\"")),
                    "SendLiveFrameAsync streams silent image frame");
            }
        }

        static void TestDualBrainGroundingEscalation()
        {
            var fast = new TcpListener(IPAddress.Loopback, 0);
            var grounding = new TcpListener(IPAddress.Loopback, 0);
            fast.Start();
            grounding.Start();
            try
            {
                string fastUrl = "http://127.0.0.1:" + ((IPEndPoint)fast.LocalEndpoint).Port + "/v1";
                string groundUrl = "http://127.0.0.1:" + ((IPEndPoint)grounding.LocalEndpoint).Port + "/v1";
                int fastCalls = 0, groundCalls = 0;
                var fastTask = Task.Run(() => {
                    ReplyOne(fast, "{\"message\":\"点这里\",\"action\":{\"kind\":\"click\",\"x\":100,\"y\":100}}");
                    Interlocked.Increment(ref fastCalls);
                    ReplyOne(fast, "{\"message\":\"已完成\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"可见\"}}");
                    Interlocked.Increment(ref fastCalls);
                });
                var groundTask = Task.Run(() => {
                    ReplyOne(grounding, "{\"message\":\"高清定位到小图标\",\"action\":{\"kind\":\"click\",\"x\":105,\"y\":102}}");
                    Interlocked.Increment(ref groundCalls);
                });

                var prefs = new Preferences {
                    Url = fastUrl, Model = "fast-m",
                    GroundingUrl = groundUrl, GroundingModel = "grounding-hd"
                };
                using (var brain = new DualBrain(prefs, 4000))
                {
                    var f1 = MakeSynthFrame(10);
                    var d1 = brain.AskAsync(f1, "点击小图标", "", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d1.Action.X == 100 && !brain.GroundingEscalated, "step 1 uses fast");

                    // Unchanged frame -> escalates to dedicated Grounding model!
                    var d2 = brain.AskAsync(MakeSynthFrame(10), "点击小图标", "", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d2.Action.X == 105 && brain.GroundingEscalated && brain.Status == "高清定位升级", "step 2 escalates to grounding");

                    // Changed frame -> recovers back to fast model!
                    var d3 = brain.AskAsync(MakeSynthFrame(50), "点击小图标", "", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d3.Action.Kind == "done" && !brain.GroundingEscalated, "step 3 recovers to fast");
                }
                Task.WaitAll(new[] { fastTask, groundTask }, 4000);
                Check(fastCalls == 2 && groundCalls == 1, "expected 2 fast + 1 grounding calls");
            }
            finally { fast.Stop(); grounding.Stop(); }
        }

        static void TestProfilesStatusAndTimeline()
        {
            string f = Path.Combine(Path.GetTempPath(), "koepilot-prof-" + Guid.NewGuid().ToString("N") + ".dat");
            string logDir = Path.Combine(Path.GetTempPath(), "koepilot-logs-" + Guid.NewGuid().ToString("N"));
            try
            {
                var p = new Preferences {
                    ProfileName = "主力方案",
                    Url = "https://example.org/v1", Model = "qwen3-vl", Key = "sk-secret-main-key",
                    LiveUrl = "https://dashscope.aliyuncs.com", LiveModel = "qwen3-omni", LiveKey = "sk-live-secret-key",
                    LiveScreen = true
                };
                var copy = p.CreateProfile(true);
                Check(copy.ProfileName == "主力方案 副本" && !copy.LiveScreen && copy.OtherProfiles.Count == 1, "copy resets screen consent");
                copy.Model = "gpt-4o";
                copy.Save(f);

                var loaded = Preferences.Read(f);
                var back = loaded.SwitchProfile("主力方案");
                Check(back.Model == "qwen3-vl" && back.LiveScreen && back.OtherProfiles.Count == 1, "switch back restores profile");
                back.Save(f);

                string statusJson = Program.BuildStatusJson(f, f + ".mem");
                Check(statusJson.Contains("\"version\":\"0.6.5-rc.6\"") && statusJson.Contains("\"build\":\"0.6.5.6\"") &&
                    statusJson.Contains("\"voiceprintEnrolled\":false") &&
                    statusJson.Contains("\"visionKeySet\":true") &&
                    !statusJson.Contains("sk-secret-main-key") && !statusJson.Contains("sk-live-secret-key"),
                    "status json safe & complete");

                using (var tl = new Timeline(logDir, 4096, 2))
                {
                    tl.Record("test.event", "token sk-secret1234567890 leaked", new Dictionary<string, string> { { "auth", "Bearer mysecrettoken99" } }, 42);
                    string content = File.ReadAllText(tl.CurrentLogPath, Encoding.UTF8);
                    Check(content.Contains("[已隐藏]") && !content.Contains("sk-secret1234567890") && !content.Contains("mysecrettoken99"), "timeline redaction");
                }
            }
            finally
            {
                if (File.Exists(f)) File.Delete(f);
                if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
            }
        }

        static void TestInPageSearchAndAudioCrosstalkGuard()
        {
            Func<string, string> wrap = content => new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { message = new { content } } }
            });

            // 1. Coordinate-targeted in-page search parsing & validation
            var ds1 = Vision.Parse(wrap("{\"message\":\"在抖音站内搜索\",\"action\":{\"kind\":\"search\",\"text\":\"周杰伦\",\"scope\":\"page\",\"x\":460,\"y\":88}}"), false);
            Check(ds1.Action.Kind == "search" && ds1.Action.HasPoint && ds1.Action.Scope == "page" &&
                ds1.Action.X == 460 && ds1.Action.Y == 88 && ds1.Action.Text == "周杰伦", "parse coordinate search");
            Check(Policy.Describe(ds1.Action).Contains("(460, 88)"), "describe coordinate search");

            var ds2 = Vision.Parse(wrap("{\"message\":\"点击页面搜索框\",\"action\":{\"kind\":\"search\",\"text\":\"钢琴曲\",\"x\":510,\"y\":92}}"), false);
            Check(ds2.Action.HasPoint && ds2.Action.Scope == "page" && ds2.Action.X == 510 && ds2.Action.Y == 92, "search with x,y defaults scope to page");

            Reject(() => Desktop.Validate(new AgentAction { Kind = "search", Text = "test", Scope = "page", HasPoint = true, X = 1200, Y = 80 }), "search out of bounds x");
            Check(!Desktop.Validate(new AgentAction { Kind = "search", Text = "周杰伦", Scope = "page", HasPoint = true, X = 460, Y = 88 }), "search coordinate valid");

            var liveCoordSearch = LiveDelegation.DecodeToolCall("c_s1", "perform_action",
                "{\"goal\":\"在抖音里搜周杰伦\",\"kind\":\"search\",\"text\":\"周杰伦\",\"scope\":\"page\",\"x\":460,\"y\":88}");
            Check(liveCoordSearch != null && liveCoordSearch.Operation.HasPoint && liveCoordSearch.Operation.X == 460, "live perform_action search with x,y");

            var noScope=LiveDelegation.DecodeToolCall("s_no_scope","perform_action",
                "{\"goal\":\"站内搜索\",\"kind\":\"search\",\"text\":\"钢琴曲\",\"x\":510,\"y\":92}");
            Check(noScope!=null && noScope.Operation.HasPoint && noScope.Operation.Scope=="page","live search with coordinates defaults to page");

            // 2. In-page search intent detection
            Check(SkydiveVoice.IsInPageSearchRequest("在抖音里搜索周杰伦"), "in-page douyin");
            Check(SkydiveVoice.IsInPageSearchRequest("去B站里面搜钢琴曲"), "in-page bilibili");
            Check(SkydiveVoice.IsInPageSearchRequest("在网页搜索框搜一下今天天气"), "in-page generic");
            Check(SkydiveVoice.IsInPageSearchRequest("在指定位置搜索搞笑视频"), "in-page specific position");
            Check(!SkydiveVoice.IsInPageSearchRequest("帮我全网搜索今天天气"), "general web search not in-page");

            // 3. Video/media crosstalk filtering & external-media wake gating
            Check(SkydiveVoice.IsLikelyMediaChatter("家人们点击下方小黄车关注主播"), "filter douyin promo");
            Check(SkydiveVoice.IsLikelyMediaChatter("点个赞关注一下评论区留言"), "filter video cta");
            Check(SkydiveVoice.IsLikelyMediaChatter("今天我来到一家开了三十年的老店给大家测评一下他们家的招牌红烧肉到底值不值得专门跑一趟来吃呢"), "filter long unaddressed video narration");
            Check(!SkydiveVoice.IsLikelyMediaChatter("帮我在抖音里搜索周杰伦的新歌演唱会视频"), "allow real user request");

            Check(!SkydiveVoice.ShouldAutoExecute("家人们点点关注点击左下角", false), "reject chatter even when quiet");
            Check(!SkydiveVoice.ShouldAutoExecute("打开这个盒子看看里面是什么", true), "reject unaddressed video speech during external playback");
            Check(!SkydiveVoice.ShouldAutoExecute("点击屏幕中间", true), "reject bare click phrase during external playback");
            Check(SkydiveVoice.ShouldAutoExecute("帮我在抖音里搜周杰伦", true), "allow wake-prefixed command during external playback");
            Check(SkydiveVoice.ShouldAutoExecute("小助手关闭当前窗口", true), "allow assistant-addressed command during external playback");
            Check(SkydiveVoice.ShouldAutoExecute("打开抖音", false), "allow bare command when external media quiet");

            // 4. AudioGuard WASAPI session probing & safe duck/restore/dispose lifecycle (UI + worker thread)
            using (var guard = new AudioGuard())
            {
                float peak1 = guard.SampleExternalPeak();
                float peak2 = Task.Run(() => guard.SampleExternalPeak()).GetAwaiter().GetResult();
                Check(peak1 >= 0f && peak1 <= 1.1f && peak2 >= 0f && peak2 <= 1.1f, "audio guard peak range");
                Check(!guard.IsDucking, "audio guard initially not ducking");
                float lowered = AudioGuard.LoweredVolume(0.36f);
                Check(lowered > 0 && lowered < 0.1f && AudioGuard.ShouldRestore(lowered, lowered) &&
                    !AudioGuard.ShouldRestore(0.3f, lowered), "preserve user changes when restoring volume");
                guard.SetExternalDuck(false);
            }

            // 5. DashScope qwen3-asr-flash chat-completions audio transcription & endpoint routing
            Check(Voice.UsesChatCompletionsAsr("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3-asr-flash"), "qwen3-asr-flash detected");
            Check(Voice.Endpoint("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3-asr-flash").AbsoluteUri ==
                "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions", "qwen3-asr endpoint");
            Check(Voice.Endpoint("https://dashscope.aliyuncs.com", "qwen3-asr-flash").AbsoluteUri ==
                "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions", "qwen3-asr root endpoint");
            var asrServer = new TcpListener(IPAddress.Loopback, 0);
            asrServer.Start();
            try
            {
                string asrUrl = "http://127.0.0.1:" + ((IPEndPoint)asrServer.LocalEndpoint).Port + "/v1";
                Uri uri = Voice.Endpoint(asrUrl, "qwen3-asr-flash");
                byte[] fakeWav = new byte[64];
                var asrTask = Voice.TranscribeChatAudioAsync(uri, "qwen3-asr-flash", "sk-test", fakeWav, CancellationToken.None);
                using (var peer = asrServer.AcceptTcpClient())
                using (var stream = peer.GetStream())
                {
                    var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false);
                    string reqLine = reader.ReadLine();
                    int len = 0;
                    string h;
                    while (!String.IsNullOrEmpty(h = reader.ReadLine()))
                        if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            len = Int32.Parse(h.Substring(15));
                    var buf = new char[len];
                    reader.ReadBlock(buf, 0, len);
                    string body = new string(buf);
                    Check(reqLine == "POST /v1/chat/completions HTTP/1.1" &&
                        body.Contains("qwen3-asr-flash") && body.Contains("data:audio/wav;base64,"), "qwen3-asr request format");
                    string json = "{\"choices\":[{\"message\":{\"content\":\"在抖音里搜索周杰伦\"}}]}";
                    byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                        Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                    stream.Write(resp, 0, resp.Length);
                }
                string text = asrTask.GetAwaiter().GetResult();
                Check(text == "在抖音里搜索周杰伦", "qwen3-asr transcript result");
            }
            finally { asrServer.Stop(); }

            // 6. RealtimeSocketSession two-stage fallback preserves qwen3-asr-flash-realtime when tools rejected
            var fbBridge = new FakeRtcBridge();
            var fbSocket = new FakeRealtimeSocket();
            var fbPrefs = new Preferences {
                IndependentAsr = false, LiveUrl = "https://dashscope.aliyuncs.com",
                LiveModel = "qwen3.5-omni-flash-realtime",
                LiveKey = "sk-test-key"
            };
            int updatesSeen = 0;
            fbSocket.OnSend = (s, msg) => {
                if (!msg.Contains("\"session.update\"")) return;
                updatesSeen++;
                if (updatesSeen == 1)
                    s.Push("{\"type\":\"error\",\"error\":{\"code\":\"invalid_param\",\"message\":\"tools unsupported\"}}");
                else
                    s.Push("{\"type\":\"session.updated\",\"session\":{\"id\":\"ws-stage1\"}}");
            };
            fbBridge.OnPcmStarted = b => b.EmitOpened();
            fbSocket.Push("{\"type\":\"session.created\",\"session\":{\"id\":\"ws-stage1\"}}");
            using (var session = new RealtimeSocketSession(fbPrefs, fbBridge, fbSocket))
            {
                session.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                Check(updatesSeen == 2, "two-stage fallback attempted stage 1");
                Check(fbSocket.Sent.Count >= 2 &&
                    fbSocket.Sent[1].Contains("qwen3-asr-flash-realtime") &&
                    !fbSocket.Sent[1].Contains("\"tool_choice\""), "stage 1 preserved ASR transcription while dropping tools");
            }

            // 7. Fullscreen / anime episode voice intents, media keys, goal-aware UIA keywords, and DualBrain planning
            Check(SkydiveVoice.ShouldAutoExecute("把这个网页全屏"), "voice webpage fullscreen");
            Check(SkydiveVoice.ShouldAutoExecute("网页全屏"), "voice short fullscreen");
            Check(SkydiveVoice.ShouldAutoExecute("退出全屏"), "voice exit fullscreen");
            Check(SkydiveVoice.ShouldAutoExecute("播放海贼王第12集"), "voice play anime episode");
            Check(SkydiveVoice.ShouldAutoExecute("选第十五集"), "voice select chinese episode");
            Check(SkydiveVoice.ShouldAutoExecute("跳到第3集"), "voice jump to episode");
            Check(SkydiveVoice.ShouldAutoExecute("把视频静音"), "voice mute video");

            Check(DualBrain.RequiresPlan("播放海贼王第12集"), "dualbrain plans episode goal");
            Check(DualBrain.RequiresPlan("打开B站看鬼灭之刃第五集"), "dualbrain plans open+play episode");
            Check(DualBrain.RequiresPlan("把视频全屏播放"), "dualbrain plans fullscreen play");

            Check(Desktop.ParseChineseOrArabicNumber("12") == 12, "parse arabic 12");
            Check(Desktop.ParseChineseOrArabicNumber("五") == 5, "parse zh 5");
            Check(Desktop.ParseChineseOrArabicNumber("十二") == 12, "parse zh 12");
            Check(Desktop.ParseChineseOrArabicNumber("二十三") == 23, "parse zh 23");
            Check(Desktop.ParseChineseOrArabicNumber("一百零五") == 105, "parse zh 105");

            var epKeys = Desktop.ExtractGoalControlKeywords("在B站播放火影忍者第十二集并全屏");
            Check(epKeys.Contains("12") && epKeys.Contains("第12集") && epKeys.Contains("选集") && epKeys.Contains("全屏"),
                "goal-aware UIA keywords for episode + fullscreen");

            // Media / fullscreen keys allowed & properly dispatched (win+up uses VK_LWIN 91 + VK_UP 38)
            var dFull = Vision.Parse(wrap("{\"message\":\"网页全屏\",\"action\":{\"kind\":\"key\",\"key\":\"f11\"}}"), false);
            Check(dFull.Action.Key == "f11" && !Desktop.Validate(dFull.Action), "f11 valid");
            var dVidFull = Vision.Parse(wrap("{\"message\":\"视频全屏\",\"action\":{\"kind\":\"key\",\"key\":\"f\"}}"), false);
            Check(dVidFull.Action.Key == "f" && !Desktop.Validate(dVidFull.Action), "f key valid");
            var dMax = Vision.Parse(wrap("{\"message\":\"窗口最大化\",\"action\":{\"kind\":\"key\",\"key\":\"win+up\"}}"), false);
            Check(dMax.Action.Key == "win+up" && !Desktop.Validate(dMax.Action), "win+up valid");
            Desktop.INPUT[] winUpEvents = null;
            Desktop.DispatchKey("win+up", evs => winUpEvents = evs);
            Check(winUpEvents != null && winUpEvents.Length == 4 &&
                winUpEvents[0].data.key.vk == 91 && winUpEvents[1].data.key.vk == 38 &&
                winUpEvents[3].data.key.vk == 91 && (winUpEvents[3].data.key.flags & 2) != 0, "win+up key packet");
            // Ensure dangerous win+r / win+l remain strictly rejected!
            Reject(() => Desktop.Validate(new AgentAction { Kind = "key", Key = "win+r" }), "win+r still rejected");
            Reject(() => Desktop.Validate(new AgentAction { Kind = "key", Key = "win+l" }), "win+l still rejected");
        }

        static DesktopFrame MakeSynthFrame(int seed)
        {
            var samples = new int[192 * 128];
            int color = unchecked((int)(0xFF000000u | (uint)(seed * 41 & 0xFF) << 16 | (uint)(seed * 83 & 0xFF) << 8 | (uint)(seed * 29 & 0xFF)));
            for (int i = 0; i < samples.Length; i++) samples[i] = color;
            return new DesktopFrame {
                Jpeg = new byte[] { 0xff, 0xd8, 0xff, 0xd9 },
                Bounds = new Rectangle(0, 0, 800, 600),
                OriginalBounds = new Rectangle(0, 0, 800, 600),
                Window = new IntPtr(2002),
                ProcessId = 77,
                Title = "测试窗口",
                Width = 800, Height = 600,
                Samples = samples
            };
        }

        static void ReplyOne(TcpListener server, string content)
        {
            using (var peer = server.AcceptTcpClient())
            using (var stream = peer.GetStream())
            {
                stream.ReadTimeout = 5000;
                var latin1 = Encoding.GetEncoding(28591);
                var reader = new StreamReader(stream, latin1, false);
                int length = 0;
                string h;
                while (!String.IsNullOrEmpty(h = reader.ReadLine()))
                    if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = Int32.Parse(h.Substring(15));
                var buf = new char[length];
                reader.ReadBlock(buf, 0, length);
                string json = new JavaScriptSerializer().Serialize(new { choices = new[] { new { message = new { content } } } });
                byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                    Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                stream.Write(resp, 0, resp.Length);
            }
        }
    }
}
