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
