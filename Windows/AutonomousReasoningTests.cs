using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Regression suite for GPT's unfinished ApiAccess / open-ended Deliverable work +
    // SayHand v0.2.0 autonomous reasoning, PressedCrop missed-click zoom, concurrent
    // SecondLook consensus voting (including PR #14 not_here fix), SummaryCardOverlay,
    // and memory secret redaction. 100% offline & deterministic.
    internal static class AutonomousReasoningTests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("AutonomousReasoningTests failed: " + name);
        }

        static void Reject(Action action, string name)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            throw new Exception("AutonomousReasoningTests accepted invalid input: " + name);
        }

        static string WrapResp(string content)
        {
            return new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { finish_reason = "stop", message = new { content = content } } }
            });
        }

        static byte[] MakeSampleJpeg(int w, int h)
        {
            using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.Clear(Color.FromArgb(40, 44, 52));
                g.FillRectangle(Brushes.SteelBlue, w / 3, h / 3, w / 4, h / 4);
                bmp.Save(ms, ImageFormat.Jpeg);
                return ms.ToArray();
            }
        }

        internal static void Run()
        {
            Check(AgentIntent.Delegate("我想看《死亡笔记》") && AgentIntent.Delegate("我想听《春天的故事》"),
                "named playback requests without an episode should enter the goal planner");
            Check(!AgentIntent.Delegate("我不想看《死亡笔记》") && !AgentIntent.Delegate("我想看这是什么")
                && !AgentIntent.Delegate("我想听你讲故事") && !AgentIntent.Delegate("我想看第二个"),
                "negative, conversational and contextual requests must not start a fresh goal");
            foreach (string independent in new[] { "我想看死亡笔记第一集", "我想看《死亡笔记》", "帮我查一下明天北京的天气",
                "找三部评分高的动画并整理成表格", "帮我把下载目录里的发票按月份归档", "在记事本里写一份旅行清单", "B站搜猫咪",
                "帮我查一下当前上海的天气", "规划这个周末去杭州的路线", "把系统托盘时间显示秒数" })
                Check(GoalStart.CanPlan(independent), "independent outcome: " + independent);
            foreach (string bound in new[] { "点第二个", "把这个窗口最小化", "把当前页面整理成表格", "查一下这张图",
                "输入你好然后回车", "帮我往下翻两页", "我想听你讲故事", "不要打开浏览器", "我想看第二个",
                "你能做什么", "帮我创建一个 API Key", "在当前界面搜索框搜索「猫」", "播放下一集", "我想看这个视频",
                "帮我看一下屏幕上的字", "帮我把当前文档整理成表格", "帮我把当前页面收藏起来" })
                Check(!GoalStart.CanPlan(bound), "no blind launch: " + bound);
            const string goodPlan = "{\"app\":\"浏览器\",\"plan\":\"查找、核实并播放\"}";
            foreach (string request in new[] { "帮我安排个轻松点的周末", "我想挑台省心的轻薄本", "替我找点适合新手的健身动作",
                "帮我准备个不太赶的两日游方案", "给我挑几个性价比高的降噪耳机", "我想找点清淡的家常菜" })
                Check(AgentIntent.Delegate(request) && GoalStart.CanPlan(request), "soft preference must reach planner: " + request);
            foreach (string chat in new[] { "我不想挑台电脑", "你觉得轻松的周末怎么样", "帮我看看这个怎么弄", "告诉我什么叫性价比", "我想轻松一下" })
                Check(!GoalStart.CanPlan(chat), "no spontaneous goal: " + chat);
            const string extra = ",\"outcomes\":[\"核实候选名单\",\"列出可见评分\"],\"assumptions\":\"优先免费\",\"alternative\":\"改查平台目录\"}";
            Check(GoalStart.Parse(WrapResp(goodPlan.Replace("}",extra)), new[] { "浏览器" }).App == "浏览器", "structured plan");
            var now = DateTime.UtcNow;
            var waiting = new LiveTaskCheckpoint { Goal = "帮我安排个轻松点的周末", Phase = LiveTaskPhase.AwaitingUser,
                StoppedAtUtc = now, Result = "请问你从哪里出发？", NeedsGoalDetail = true };
            Check(GoalStart.WithDetail(waiting, "从北京出发", now).Contains("北京"), "matching trip detail");
            var askCity = new LiveTaskCheckpoint { Goal = "帮我安排个轻松点的周末", Phase = LiveTaskPhase.AwaitingUser,
                StoppedAtUtc = now, Result = "请问你所在的城市是哪里？我需要据此查周末天气和附近轻松去处。", NeedsGoalDetail = true };
            Check(GoalStart.WithDetail(askCity, "杭州", now).Contains("杭州") &&
                GoalStart.WithDetail(askCity, "我在杭州", now).Contains("杭州") &&
                GoalStart.WithDetail(askCity, "在杭州，预算500以内，这周六", now).Contains("预算500以内"),
                "natural Chinese city and multi-slot follow-ups must match real director wording");
            foreach (string vague in new[] { "好的", "随便", "预算500元", "杭州，顺便付款" })
                Check(GoalStart.WithDetail(askCity, vague, now) == "", "reject non-city or unsafe city reply: " + vague);
            foreach (string unrelated in new[] { "预算500元", "北京出发，顺便付款", "别去了", "继续", "同意", "删除文件", "换成成都？", "打开记事本" })
                Check(GoalStart.WithDetail(waiting, unrelated, now) == "", "unsafe or unrelated follow-up: " + unrelated);
            Check(GoalStart.WithDetail(waiting, "从北京出发", now.AddMinutes(3)) == "", "expired clarification");
            waiting.NeedsGoalDetail = false;
            Check(GoalStart.WithDetail(waiting, "从北京出发", now) == "", "unrelated question");
            var native = Vision.Endpoint(QwenQuickStart.VisionUrl);
            Check(ThinkingPolicy.PlanningLevel(ThinkingLevel.Medium, true) == ThinkingLevel.Medium &&
                ThinkingPolicy.PlanningLevel(ThinkingLevel.Medium, false) == ThinkingLevel.Low &&
                ThinkingPolicy.PlanningLevel(ThinkingLevel.High, false) == ThinkingLevel.Low &&
                ThinkingPolicy.PlanningLevel(ThinkingLevel.Off, true) == ThinkingLevel.Off,
                "planning maps deep/light calls to configured/low and honors Off");
            Check(ThinkingPolicy.ThinkingBudgetTokens(native, "qwen3.5-plus", ThinkingLevel.Medium) == 384 &&
                ThinkingPolicy.ThinkingBudgetTokens(native, "qwen3.5-plus", ThinkingLevel.Low) == 96 &&
                ThinkingPolicy.ThinkingBudgetTokens(native, "qwen3.7-plus", ThinkingLevel.Medium) == 512 &&
                ThinkingPolicy.ThinkingBudgetTokens(native, "qwen3.7-plus", ThinkingLevel.Low) == 128 &&
                ThinkingPolicy.ThinkingBudgetTokens(native, "qwen4-max", ThinkingLevel.Medium) == 768 &&
                ThinkingPolicy.ThinkingBudgetTokens(native, "qwen4-max", ThinkingLevel.Low) == 128,
                "bounded planner budgets match rc.6 deep/light tiers");
            Check(ThinkingPolicy.ThinkingBudgetTokens(native, "qwen3.5-flash", ThinkingLevel.Medium) == 0 &&
                ThinkingPolicy.ThinkingBudgetTokens(Vision.Endpoint("https://example.org/v1"), "qwen3.5-plus", ThinkingLevel.Medium) == 0,
                "planner budget cap is limited to native DashScope planner models");
            Check(ThinkingPolicy.IsBoundedPlannerModel("qwen3.5-plus") && ThinkingPolicy.IsBoundedPlannerModel("qwen3.7-plus") &&
                ThinkingPolicy.IsBoundedPlannerModel("qwen4-max") && !ThinkingPolicy.IsBoundedPlannerModel("qwen3.5-flash"),
                "bounded planner model recognition");
            var nativeChat = new Uri("https://dashscope.aliyuncs.com/compatible-mode/v1");
            Check(Vision.BoundedPlannerThinking(nativeChat, "qwen3.5-plus", ThinkingLevel.Medium) &&
                !Vision.BoundedPlannerThinking(nativeChat, "qwen3.5-plus", ThinkingLevel.Off) &&
                !Vision.BoundedPlannerThinking(nativeChat, "qwen3.5-flash", ThinkingLevel.Medium) &&
                !Vision.BoundedPlannerThinking(Vision.Endpoint("https://example.org/v1"), "qwen3.5-plus", ThinkingLevel.Medium),
                "bounded planner streaming scope controls JSON-mode omission and extended timeout");
            var options = Vision.ReadObject("{\"enable_thinking\":false,\"max_tokens\":512}");
            Check(ThinkingPolicy.ApplyParameters(options, native, "qwen3.5-plus", ThinkingLevel.Medium) &&
                (bool)options["enable_thinking"] && (int)options["thinking_budget"] == 384 &&
                Object.Equals(options["reasoning_effort"], "medium"), "unified thinking policy carries planner budget");

            // Continuous reasoning state, environment grounding, read-only AgentTools and Jarvis GoalStart schemas.
            string envLine = EnvironmentContext.Build(new DateTimeOffset(2026, 12, 29, 21, 0, 0, TimeSpan.FromHours(8)), "Chrome");
            Check(envLine.Contains("2026-12-29") && envLine.Contains("星期二") && envLine.Contains("01月02日(周六)") && envLine.Contains("Chrome"),
                "environment context grounds weekday and upcoming weekend");
            string health = AgentTools.ReadSystemHealth();
            Check(health.Contains("CPU实时占用") && health.Contains("内存占用") && health.Contains("进程总数") &&
                System.Text.RegularExpressions.Regex.IsMatch(health, @"\d+\.\d GB"), "read-only system health includes CPU and decimal GB");
            Check(AgentTools.IsAllowed("location_weather") && AgentTools.IsAllowed("web_research") &&
                AgentTools.IsAllowed("system_health") && AgentTools.IsAllowed("list_folder") &&
                !AgentTools.IsAllowed("shell") && !AgentTools.IsAllowed("powershell"), "strict read-only tool allowlist");
            Check(GoalStart.CanPlan("帮我看看下载目录里最近有哪些文件") &&
                !GoalStart.RequiresDesktopAction("帮我看看下载目录里最近有哪些文件") &&
                GoalStart.RequiresDesktopAction("把下载目录里的PDF整理到文档文件夹") &&
                GoalStart.RequiresDesktopAction("帮我查两门适合零基础的 Python 教程，对比难度、时长，整理到记事本") &&
                GoalStart.RequiresDesktopAction("我想看《死亡笔记》第一集") &&
                !GoalStart.RequiresDesktopAction("帮我安排个轻松点的周末") &&
                !GoalStart.RequiresDesktopAction("帮我看看电脑为什么这么卡"), "desktop action requirement guard");
            var gatherProposal = GoalStart.Parse(WrapResp("{\"thought\":\"先核实位置与周末天气\",\"prerequisites\":[\"当前城市\",\"本周末天气\"],\"tool\":\"location_weather\",\"query\":\"\",\"plan\":\"先查定位和天气\"}"), new[] { "浏览器" });
            Check(gatherProposal.IsGather && gatherProposal.Tool == "location_weather" && gatherProposal.Prerequisites.Length == 2,
                "GoalStart supports read-only gather step");
            Reject(() => GoalStart.Parse(WrapResp("{\"tool\":\"run_shell\",\"query\":\"dir\",\"plan\":\"非法工具\"}"), new[] { "浏览器" }), "disallowed gather tool");
            var answerProposal = GoalStart.Parse(WrapResp("{\"thought\":\"信息齐全\",\"app\":\"\",\"answer\":\"周六上午自然醒\\n下午暖室书店阅读（不泄密 sk-proj-1234567890abcd）\",\"summary_points\":[\"周六：室内暖光书店\",\"周日：午后轻散步\"],\"plan\":\"交付周末方案\",}"), new[] { "浏览器" });
            Check(answerProposal.IsDirectAnswer && answerProposal.SummaryPoints.Length == 2 &&
                answerProposal.Answer.Contains("\n") && !answerProposal.Answer.Contains("sk-proj-1234567890abcd"),
                "GoalStart supports multiline redacted answer and trailing comma sanitization");
            try
            {
                Vision.Parse(WrapResp("{\"message\":\"打开任务管理器\",\"action\":{\"kind\":\"key\",\"key\":\"ctrl+shift+esc\"}}"), false);
                throw new Exception("unsupported system hotkey must be rejected");
            }
            catch (Vision.InvalidStep ex) { Check(ex.Violation == "key_unsupported:ctrl+shift+escape", "unsupported hotkey reason tag"); }
            // Rich-AX editors (e.g. Win11 Notepad) whose tree traversal times out or exposes Document focus must never be misclassified as opaque R2.
            var timedOutNotepad = new DesktopFrame {
                Bounds = new Rectangle(0, 0, 1920, 1080), ProcessId = 42, ProcessName = "Notepad",
                CapturedTitle = "Untitled - Notepad", AxTraversalComplete = false, FocusedRole = "", Editable = false
            };
            Check(TextInputGate.Classify(AXSurfaceSnapshot.FromFrame(timedOutNotepad)) == AXSurfaceCapability.R1RichAX,
                "UIA traversal timeout must not misclassify editor as opaque R2");
            var focusedDoc = new DesktopFrame {
                Bounds = new Rectangle(0, 0, 1920, 1080), ProcessId = 42, ProcessName = "Notepad",
                CapturedTitle = "Untitled - Notepad", AxTraversalComplete = false, FocusedRole = "Document", Editable = true
            };
            Check(TextInputGate.Classify(AXSurfaceSnapshot.FromFrame(focusedDoc)) == AXSurfaceCapability.R1RichAX,
                "focused Document must classify as R1RichAX");
            var mind = new ReasoningState();
            mind.SeedFromBrief(gatherProposal);
            mind.ApplyUpdate("核实到西安周六0-8度", new[] { "城市：西安", "周六天气：晴 0~8℃" }, new string[0]);
            Check(mind.Facts.Count == 2 && mind.Unknowns.Count == 0 && mind.FormatFactsForWorker().Contains("西安"),
                "ReasoningState tracks verified facts and resolves prerequisites");
            try
            {
                Vision.Parse(WrapResp("{\"message\":\"写两行\",\"action\":{\"kind\":\"type\",\"text\":\"第一行\\n第二行\"}}"), false);
                throw new Exception("multiline type must be rejected");
            }
            catch (Vision.InvalidStep ex) { Check(ex.Violation == "type_multiline", "multiline type reason tag"); }
            try
            {
                Vision.Parse(WrapResp("{\"message\":\"写长文\",\"action\":{\"kind\":\"type\",\"text\":\"" + new string('a', 520) + "\"}}"), false);
                throw new Exception("oversized type must be rejected");
            }
            catch (Vision.InvalidStep ex) { Check(ex.Violation == "type_too_long", "oversized type reason tag"); }
            foreach (string bad in new[] { ",\"plan\":\"重复\"}", ",\"outcomes\":[\"重复项\",\"重复项\"]}",
                ",\"alternative\":{\"kind\":\"key\"}}", ",\"outcomes\":[\"一\",\"二\",\"三\",\"四\",\"五\",\"六\",\"七\"]}" })
                Reject(() => GoalStart.Parse(WrapResp(goodPlan.Replace("}",bad)), new[] { "浏览器" }), "invalid planning context");
            Check(GoalStart.Parse(WrapResp(goodPlan), new[] { "浏览器" }).App == "浏览器", "strict app choice");
            Reject(() => GoalStart.Parse(WrapResp(goodPlan), new[] { "计算器" }), "unavailable application");
            Reject(() => GoalStart.Parse(WrapResp(goodPlan.Replace("浏览器","https://example.com")), new[] { "浏览器" }), "raw URL");
            Reject(() => GoalStart.Parse(WrapResp(goodPlan.Replace("}", ",\"action\":{\"kind\":\"click\"}}")), new[] { "浏览器" }), "extra action");
            Reject(() => GoalStart.Parse(WrapResp(goodPlan.Replace("浏览器","powershell")), new[] { "powershell" }), "blocked program");
            Check(GoalStart.Matches("浏览器","msedge") && GoalStart.Matches("浏览器","chrome") &&
                GoalStart.Matches("系统设置","SystemSettings") && !GoalStart.Matches("系统设置","ApplicationFrameHost") &&
                !GoalStart.Matches("浏览器","notepad") && !GoalStart.Matches("浏览器","edge-helper") &&
                !GoalStart.Matches("文件资源管理器","") && !GoalStart.Matches("记事本","cmd"), "verify a real target process");
            TestApiAccessAndMemoryHardening();
            TestOpenEndedAutonomousIntent();
            TestVisionSmallAndSummaryCardSchema();
            TestPressedCropAndNearCrop();
            TestSecondLookConsensusAndConcurrentLoopback();
            TestSummaryCardPointsAndAutonomousRecovery();
            Console.WriteLine("Autonomous reasoning (ApiAccess/Intent/PressedCrop/SecondLook/SummaryCard/Memory) passed.");
        }

        static void TestApiAccessAndMemoryHardening()
        {
            // Positives: English, camelCase, snake_case, Chinese, raw prefixes
            Check(ApiAccess.MentionsKey("API Keys - DeepSeek"), "window title API Keys");
            Check(ApiAccess.MentionsKey("newApiKey"), "camelCase newApiKey");
            Check(ApiAccess.MentionsKey("btnCopyAPIKey"), "PascalCase btnCopyAPIKey");
            Check(ApiAccess.MentionsKey("create_api_key"), "snake_case create_api_key");
            Check(ApiAccess.MentionsKey("创建 API Key"), "zh+en 创建 API Key");
            Check(ApiAccess.MentionsKey("复制 API 密钥"), "zh API 密钥");
            Check(ApiAccess.MentionsKey("personal access token"), "PAT");
            Check(ApiAccess.MentionsKey("client_secret"), "client_secret");
            Check(ApiAccess.MentionsKey("sk-proj-1234567890ab"), "sk- prefix");

            // Negatives: ordinary UI / developer vocabulary must NOT false-positive
            Check(!ApiAccess.MentionsKey("keyboard settings"), "keyboard is not API key");
            Check(!ApiAccess.MentionsKey("hotkey F8"), "hotkey is not API key");
            Check(!ApiAccess.MentionsKey("API 文档说明"), "API docs alone not credential");
            Check(!ApiAccess.MentionsKey("primary key index"), "SQL primary key not API key");
            Check(!ApiAccess.MentionsKey("打开系统设置"), "normal Chinese UI not API key");

            // LongTermMemoryStore secret/card/mixed-token rejection
            Check(LongTermMemoryStore.Validate("workflow_style", "查资料后优先给出简短结论要点") != null, "clean preference accepted");
            Check(LongTermMemoryStore.Validate("workflow_style", "以后默认用这个 API Key 登录") == null, "API Key rejected in memory");
            Check(LongTermMemoryStore.Validate("workflow_style", "卡号 4111-1111-1111-1111 付款") == null, "card number rejected in memory");
            Check(LongTermMemoryStore.Validate("workflow_style", "记住凭据 abcd1234efgh5678ijkl9012") == null, "long mixed token rejected in memory");
        }

        static void TestOpenEndedAutonomousIntent()
        {
            string[] autonomousGoals = {
                "把系统托盘时间显示秒数",
                "帮我把任务栏时钟改成显示秒数",
                "我想去滑雪顺便泡个温泉，帮我看看天气和注意事项",
                "周末去杭州玩，帮我查下天气和攻略",
                "给我开一个DeepSeek的API Key。",
                "麻烦你给我做个下周的值班表",
                "帮我把下载目录里的发票按月份归档"
            };
            foreach (string g in autonomousGoals)
            {
                Check(!Utterance.NeedsClarification(g), "open-ended goal not fragment: " + g);
                Check(AgentIntent.Delegate(g) && DualBrain.RequiresPlan(g), "open-ended goal routed to planner: " + g);
            }
            // Questions / refusals / fragments stay out of autonomous execution
            foreach (string reject in new[] {
                "怎么把系统托盘时间显示秒数？",
                "别帮我把任务栏显示秒数",
                "给我",
                "帮我开一个"
            })
                Check(!AgentIntent.Delegate(reject), "non-delegable rejected: " + reject);
        }

        static void TestVisionSmallAndSummaryCardSchema()
        {
            var smallClick = Vision.Parse(WrapResp("{\"message\":\"点小开关\",\"action\":{\"kind\":\"click\",\"x\":740,\"y\":412,\"small\":true,\"label\":\"显示秒数\"}}"), false);
            Check(smallClick.Action.Kind == "click" && smallClick.Action.Small && smallClick.Action.X == 740 && smallClick.Action.Y == 412,
                "click small:true parsed");

            var doneCard = Vision.Parse(WrapResp(
                "{\"message\":\"已核实天气和温泉注意事项\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"天气与温泉页已核实\"," +
                "\"summary_points\":[\"雪场预报40%可能飘雪\",\"出发前核实缆车和节日价格\",\"带泳衣、拖鞋、证件及预订信用卡\",\"目前尚未预订\"]," +
                "\"highlight\":[510,220,690,460]}}"), false);
            Check(doneCard.Action.SummaryPoints != null && doneCard.Action.SummaryPoints.Length == 4 &&
                doneCard.Action.Highlight != null && doneCard.Action.Highlight[0] == 510 && doneCard.Action.Highlight[3] == 460,
                "done summary_points + highlight parsed");

            var askCard = Vision.Parse(WrapResp(
                "{\"message\":\"已准备好预订信息，请确认是否下单\",\"action\":{\"kind\":\"ask\",\"decision_required\":true," +
                "\"summary_points\":[\"价格 198 加元\",\"目前尚未预订\"]}}"), false);
            Check(askCard.Action.DecisionRequired && askCard.Action.SummaryPoints.Length == 2, "ask summary_points parsed");

            // Invalid highlight rect (x2 <= x1) rejected
            Reject(() => Vision.Parse(WrapResp("{\"message\":\"x\",\"action\":{\"kind\":\"done\",\"highlight\":[500,200,500,400]}}"), false),
                "degenerate highlight rejected");
            // Rust CoreReview strips metadata cleanly and still validates small click
            if (CoreReview.Included)
            {
                string risk;
                Check(CoreReview.ValidateAction(smallClick.Action) == null, "CoreReview validates small click");
                Check(CoreReview.Review(smallClick.Action, false, false, "SystemSettings", "", out risk) == null, "CoreReview allows small click");
            }
        }

        static void TestPressedCropAndNearCrop()
        {
            byte[] jpeg = MakeSampleJpeg(1280, 720);
            var pressed = LookCloser.PressedCrop(jpeg, 1280, 720, 620, 480);
            Check(pressed != null && pressed.Jpeg != null && pressed.Jpeg.Length > 200 &&
                pressed.Label.Contains("(620,480)") && pressed.X0 < 620 && pressed.X1 > 620 && pressed.Y0 < 480 && pressed.Y1 > 480,
                "PressedCrop produces valid zoomed red-ring JPEG and label");

            var near = LookCloser.NearCrop(jpeg, 1280, 720, 700, 350);
            Check(near != null && near.Jpeg != null && near.Jpeg.Length > 200, "NearCrop produces clean zoomed JPEG");
            // Center of NearCrop (500, 500) maps right back to ~(700, 350)!
            Point mapped = LookCloser.MapPointBack(500, 500, near);
            Check(Math.Abs(mapped.X - 700) <= 3 && Math.Abs(mapped.Y - 350) <= 3,
                "NearCrop center maps back to original point, got " + mapped.X + "," + mapped.Y);
        }

        static void TestSecondLookConsensusAndConcurrentLoopback()
        {
            // All 6 SayHand PR #14 (b1a8445) not_here anti-short-circuit / anti-fake-agreement invariants:
            // 1. Fast not_here must NOT block two later votes agreeing on the true refined point
            var s1 = new SecondLookConsensus(new Point(400, 300), 14);
            Check(!s1.Take(null) && !s1.Take(new Point(430, 310)) && s1.Take(new Point(434, 314)), "not_here then 2 agreeing votes");
            Check(s1.Agreed && s1.Pick().X == 432 && s1.Pick().Y == 312 && s1.MissedCount == 1, "consensus averages agreeing pair");

            // 2. All not_here -> no agreement, falls back to initial point
            var s2 = new SecondLookConsensus(new Point(400, 300), 14);
            Check(!s2.Take(null) && !s2.Take(null) && !s2.Take(null) && !s2.Agreed && s2.Pick() == new Point(400, 300), "all not_here fallback");

            // 3. Majority not_here (2) + 1 distant outlier -> keep initial point instead of jumping to outlier
            var s3 = new SecondLookConsensus(new Point(400, 300), 14);
            Check(!s3.Take(new Point(100, 500)) && !s3.Take(null) && !s3.Take(null) && s3.Pick() == new Point(400, 300), "majority not_here rejects outlier");

            // 4. 1 not_here + 1 vote near initial -> agrees on refined point
            var s4 = new SecondLookConsensus(new Point(400, 300), 14);
            Check(!s4.Take(null) && s4.Take(new Point(405, 296)) && s4.Agreed && s4.Pick() == new Point(405, 296), "not_here then near initial agrees");

            // 5. 1 not_here + 2 disagreeing points -> picks the one closest to initial
            var s5 = new SecondLookConsensus(new Point(400, 300), 14);
            Check(!s5.Take(null) && !s5.Take(new Point(100, 500)) && !s5.Take(new Point(440, 320)) && s5.Pick() == new Point(440, 320), "disagreeing picks closest");

            // 6. Live concurrent loopback voting: 1st vote says not_here, 2nd & 3rd agree on zoomed (600, 500)
            using (var server = new DualBrainTests.MockChatServer())
            {
                server.Enqueue("{\"not_here\":true}");
                server.Enqueue("{\"x\":600,\"y\":500}");
                server.Enqueue("{\"x\":608,\"y\":504}");
                var frame = new DesktopFrame {
                    Jpeg = MakeSampleJpeg(1000, 600), Width = 1000, Height = 600,
                    Bounds = new Rectangle(0, 0, 1000, 600), Title = "Settings"
                };
                var act = new AgentAction { Kind = "click", X = 500, Y = 300, Small = true, Label = "显示秒数开关" };
                var res = SecondLookVoter.RefineSmallTargetAsync(server.Url, "deepseek-v4.1-flash", "", frame, act, "打开显示秒数", CancellationToken.None, 3).GetAwaiter().GetResult();
                Check(res.Agreed && res.Changed && res.RefinedPoint.X > 500,
                    "concurrent SecondLook loopback refines shifted target cleanly, got " + res.RefinedPoint.X + "," + res.RefinedPoint.Y);
            }
        }

        static void TestSummaryCardPointsAndAutonomousRecovery()
        {
            // SummaryCardOverlay.BuildPoints deduplicates, redacts secrets, and enforces max 6 bullets
            var act = new AgentAction {
                Kind = "done",
                SummaryPoints = new[] {
                    "雪场预报40%可能飘雪",
                    "雪场预报40%可能飘雪",
                    "带泳衣、拖鞋、证件及预订信用卡",
                    "不要记密码 sk-proj-1234567890abcdef",
                    "目前尚未预订"
                }
            };
            string[] pts = SummaryCardOverlay.BuildPoints(act, "完成", null);
            Check(pts.Length == 4 && !pts[2].Contains("sk-proj-1234567890abcdef"), "SummaryCard deduplicates and redacts secrets");

            // Single-brain autonomous recovery on open-ended setting goal ("把系统托盘时间显示秒数")
            using (var fast = new DualBrainTests.MockChatServer())
            {
                const string goal = "把系统托盘时间显示秒数";
                fast.Enqueue("{\"message\":\"桌面未打开系统设置，需要我打开吗？\",\"action\":{\"kind\":\"ask\"}}");
                fast.Enqueue("{\"message\":\"打开系统设置进入日期和时间\",\"action\":{\"kind\":\"open_app\",\"text\":\"设置\"}}");
                var cfg = new Preferences { Url = fast.Url, Model = "fast", DualEnabled = false };
                using (var brain = new DualBrain(cfg, 3000))
                {
                    var d = brain.AskAsync(DualBrainTests.MakeFrame(1), goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d.Action.Kind == "open_app" && d.Action.Text == "设置" && !brain.IsDeliberatedAsk,
                        "single-brain autonomously opens Settings instead of timidly asking user");
                }
            }
        }
    }
}
