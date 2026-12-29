using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal static class DualBrainTests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("DualBrain test failed: " + name);
        }

        static string ChatResponse(string content)
        {
            return new JavaScriptSerializer().Serialize(new { choices = new[] { new { message = new { content } } } });
        }

        internal static DesktopFrame MakeFrame(int colorSeed)
        {
            var samples = new int[192 * 128];
            int color = unchecked((int)(0xFF000000u | (uint)(colorSeed * 41 & 0xFF) << 16 | (uint)(colorSeed * 83 & 0xFF) << 8 | (uint)(colorSeed * 29 & 0xFF)));
            for (int i = 0; i < samples.Length; i++) samples[i] = color;
            return new DesktopFrame {
                Jpeg = new byte[] { 0xff, 0xd8, 0xff, 0xd9 },
                Bounds = new Rectangle(0, 0, 800, 600),
                OriginalBounds = new Rectangle(0, 0, 800, 600),
                Window = new IntPtr(1001),
                ProcessId = 42,
                Title = "测试文档",
                Width = 800,
                Height = 600,
                Samples = samples
            };
        }

        internal sealed class MockChatServer : IDisposable
        {
            readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            readonly Queue<Func<string, string>> handlers = new Queue<Func<string, string>>();
            readonly object gate = new object();
            readonly CancellationTokenSource stop = new CancellationTokenSource();
            public int Calls;
            public string LastBody = "";
            internal Func<string, string> Reply;
            internal bool IncludeUsage;
            public string Url { get { return "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/v1"; } }

            public MockChatServer()
            {
                listener.Start();
                Task.Run((Func<Task>)AcceptLoop);
            }

            public void Enqueue(string content, int delayMs = 0)
            {
                lock (gate)
                {
                    handlers.Enqueue(body => {
                        if (delayMs > 0) Thread.Sleep(delayMs);
                        return ChatResponse(content);
                    });
                }
            }

            async Task AcceptLoop()
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                    catch (Exception) { break; }
                    var captured = client;
                    var unused = Task.Run(() => Handle(captured));
                }
            }

            void Handle(TcpClient client)
            {
                try
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        stream.ReadTimeout = 5000;
                        var latin1 = Encoding.GetEncoding(28591);
                        var reader = new StreamReader(stream, latin1, false, 1024, true);
                        string requestLine = reader.ReadLine();
                        if (String.IsNullOrEmpty(requestLine)) return;
                        int length = 0;
                        string header;
                        while (!String.IsNullOrEmpty(header = reader.ReadLine()))
                            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = Int32.Parse(header.Substring(15));
                        var chars = new char[length];
                        reader.ReadBlock(chars, 0, length);
                        string body = Encoding.UTF8.GetString(latin1.GetBytes(chars));
                        Func<string, string> handler;
                        lock (gate)
                        {
                            Calls++;
                            LastBody = body;
                            handler = handlers.Count > 0 ? handlers.Dequeue() : (_ => ChatResponse("{\"verdict\":\"continue\",\"feedback\":\"继续\"}"));
                        }
                        string json;
                        if (Reply == null) json = handler(body);
                        else
                        {
                            string answer = Reply(body);
                            json = IncludeUsage ? new JavaScriptSerializer().Serialize(new {
                                choices = new[] { new { message = new { content = answer } } },
                                usage = new { prompt_tokens = 100, completion_tokens = 20, total_tokens = 120 }
                            }) : ChatResponse(answer);
                        }
                        byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: " +
                            Encoding.UTF8.GetByteCount(json) + "\r\n\r\n" + json);
                        stream.Write(resp, 0, resp.Length);
                    }
                }
                catch (Exception) { }
            }

            public void Dispose()
            {
                stop.Cancel();
                try { listener.Stop(); } catch (Exception) { }
                stop.Dispose();
            }
        }

        public static void Run()
        {
            foreach (string request in new[] { "给我开一个DeepSeek的API Key。", "帮我申请一个开发者账号",
                "麻烦你给我做个下周的值班表", "帮我把下载目录里的发票按月份归档", "给我弄一份读书计划" })
            {
                Check(!Utterance.NeedsClarification(request), "complete delegation mistaken for fragment: "+request);
                Check(AgentIntent.Delegate(request) && DualBrain.RequiresPlan(request), "goal must reach planner: "+request);
            }
            foreach (string stub in new[] { "给我", "帮我开一个", "请你帮我", "就它", "帮我弄一下", "能不能帮我开个" })
                Check(Utterance.NeedsClarification(stub) && !AgentIntent.Delegate(stub), "incomplete request: "+stub);
            foreach (string mention in new[] { "怎么开一个 DeepSeek 的 API Key？", "别帮我申请开发者账号", "给我讲个笑话",
                "我刚才开了一个 DeepSeek API Key", "帮我解释怎么申请开发者账号", "如果我想新建一个表格会怎样？" })
                Check(!AgentIntent.Delegate(mention), "do not turn a mention or refusal into a task: "+mention);
            Check(DualBrain.RequiresPlan("先打开设置再修改字号最后保存"), "complex zh");
            Check(Desktop.IsSensitive("chrome","Chrome_WidgetWin_1","API Keys - DeepSeek") &&
                Desktop.SensitiveControl("newApiKey") && DualBrain.IsProtectedGate("创建 API Key","","") &&
                Policy.BlockReason("复制 API Key","",new Decision {Action=new AgentAction { Kind="key", Key="ctrl+c" }},false)!=null,
                "English API keys are credentials even when not called 密钥");
            Check(!AgentIntent.Delegate("给我开个玩笑") && !AgentIntent.Delegate("给我做个自我介绍"),
                "chat should not create tasks");
            Check(DualBrain.RequiresPlan("对比这两个表格并汇总结论"), "compare zh");
            Check(DualBrain.RequiresPlan("打开菜单，选择字体，修改为14号"), "3-step ops");
            Check(!DualBrain.RequiresPlan("字号在哪里调整？"), "simple question");
            Check(!DualBrain.RequiresPlan("请输入「先打开再关闭」"), "dictation exclusion");

            Check(DualBrain.RequiresPlan("帮我在B站找个适合零基础的Python教程"), "delegated selection needs a plan");
            Check(DualBrain.RequiresPlan("帮我看看电脑为什么这么卡"), "diagnostic goal needs a plan");
            Check(DualBrain.RequiresPlan("找三款免费的录屏软件，挑一个最合适的"), "candidate selection");
            Check(!DualBrain.RequiresPlan("快进到第十分钟"), "simple seek stays local");
            Check(DualBrain.RequiresPlan("找一找26年的热血番") && DualBrain.RequiresPlan("推荐几部2026年的动画") &&
                AgentIntent.Delegate("找一找26年的热血番") && AgentIntent.Delegate("推荐几部2026年的动画"),
                "discovery goals are outcome tasks that need a plan, not a literal search query");
            Check(AgentIntent.Delegate("帮我在B站找个适合零基础的Python教程。"), "spoken high level request");
            Check(AgentIntent.Delegate("帮我看看电脑为什么这么卡"), "delegated diagnosis");
            Check(AgentIntent.Refine(Job,"不用客户端，用网页搜").Contains("用网页搜") &&
                AgentIntent.Refine(Job,"不要付费的，只看免费的").Contains("只看免费") &&
                AgentIntent.Refine(Job,"不要继续，停止任务")=="" && AgentIntent.Refine(Job,"不要筛选，直接发送给他")=="",
                "negative constraints are not cancellation or new authority");
            Check(AgentIntent.Refine("在记事本里往下翻页", "不对，改成向上翻一页。") == "向上翻一页" &&
                AgentIntent.Refine(Job,"别点第一个，点第二个") == "点第二个" &&
                AgentIntent.Refine(Job,"改成搜索杭州天气") == "搜索杭州天气" &&
                AgentIntent.Refine(Job,"不对，改成点击确认支付") == "" &&
                AgentIntent.Refine(Job,"别点第一个，改成发送给他") == "" &&
                AgentIntent.Refine(Job,"输入“改成搜索杭州天气”") == "" &&
                AgentIntent.Refine(Job,"不对，改成向上翻一页吗？") == "" &&
                AgentIntent.DuringTask("不对，我说错了。")=="pause",
                "spoken replacements must be affirmative, self-contained and safe");
            Check(!AgentIntent.Delegate("为什么要对比这些软件？") &&
                  !AgentIntent.Delegate("不要帮我找免费的软件") &&
                  !AgentIntent.Delegate("如果打开设置然后点击会怎样？"), "questions, negatives and hypotheticals");
            TestAgentGoal();
            Check(AgentIntent.DuringTask("不要停，继续找。")=="continue" && AgentIntent.DuringTask("我明天不用上班。")=="ignore" &&
                AgentIntent.DuringTask("为什么不能自己找？")=="ignore" && AgentIntent.DuringTask("请取消这个任务。")=="cancel" &&
                AgentIntent.DuringTask("请立即停止当前任务")=="cancel" && AgentIntent.DuringTask("不要停，继续执行任务。")=="continue" &&
                AgentIntent.DuringTask("别点那个按钮")=="pause" && AgentIntent.DuringTask("不要继续了")=="cancel",
                "context-aware continuation, aside, pause and stop");
            TestSupervisorBoundaries();
            TestCombinedVerification();
            TestAskRecovery();
            Check(AgentIntent.Refine(Job,"优先看评分高的。").Contains("入门课程") &&
                  AgentIntent.Refine(Job,"停止") == "" && AgentIntent.Refine(Job,"改成删除文件") == "" &&
                  AgentIntent.Refine("打开记事本","只看免费的") == "", "refinement never inherits authority for unrelated jobs");
            TestDynamicReplanOnFailureAndTimidAskRecovery();
            TestSingleBrainAutonomousRecoveryVsProtectedAsk();
            TestSteerPreservesStageEvidence();
            TestSimpleFastDirect();
            TestProtectedGatePassthrough();
            TestBackgroundPlanCarryoverAndAdvance();
            TestLatePlanCompletion();
            TestPlanSurvivesRapidSteps();
            TestUnchangedRepeatReplanAndCompleteGuard();
            TestSlowTimeoutAndBadSchemaFallback();
            TestReplanLimit();
            TestNotDispatchedFailureAndInitialReplan();
            TestObservedChangeAllowsStageAdvanceOnSimilarFullFrame();
        }

        static void TestPlanSurvivesRapidSteps()
        {
            using (var fast=new MockChatServer())
            using (var slow=new MockChatServer())
            {
                fast.Enqueue("{\"message\":\"打开设置\",\"action\":{\"kind\":\"click\",\"x\":90,\"y\":80}}");
                fast.Enqueue("{\"message\":\"选择显示\",\"action\":{\"kind\":\"click\",\"x\":360,\"y\":170}}");
                fast.Enqueue("{\"message\":\"显示选项已打开\",\"action\":{\"kind\":\"done\"}}");
                slow.Enqueue("{\"verdict\":\"plan\",\"feedback\":\"检查显示设置\",\"subgoals\":[{\"title\":\"显示选项\",\"instruction\":\"打开显示设置\",\"verification\":\"显示选项可见\"}]}",500);
                slow.Enqueue("{\"verdict\":\"complete\",\"feedback\":\"已显示相关选项\"}");
                var cfg=new Preferences {Url=fast.Url,Model="fast",DualEnabled=true,DirectorUrl=slow.Url,DirectorModel="slow"};
                using (var brain=new DualBrain(cfg,3000))
                {
                    const string goal="先打开设置再选择显示选项";
                    for (int i=1;i<=2;i++)
                    {
                        var d=brain.AskAsync(MakeFrame(i),goal,"",false,CancellationToken.None).GetAwaiter().GetResult();
                        Check(d.Action.Kind=="click" && brain.Status.Contains("后台规划"),"nonblocking action "+i);
                    }
                    Thread.Sleep(700);
                    Check(slow.Calls==1,"one slow planner over two rapid steps");
                    var final=brain.AskAsync(MakeFrame(3),goal,"",false,CancellationToken.None).GetAwaiter().GetResult();
                    Check(final.Action.Kind=="done" && brain.PlanSummary.Contains("显示选项") && slow.Calls==2,
                        "use earlier plan and verify completion against current screenshot");
                }
            }
        }

        internal const string Plan = "{\"verdict\":\"plan\",\"feedback\":\"先比较再记录\",\"subgoals\":[" +
            "{\"title\":\"筛选课程\",\"instruction\":\"选出两门候选\",\"verification\":\"两条课程的名称和时长可见\"}," +
            "{\"title\":\"记录结果\",\"instruction\":\"将结论保存到记事本\",\"verification\":\"笔记正文和文件名可见\"}]}";
        const string Candidate = "{\"message\":\"查看候选\",\"action\":{\"kind\":\"click\",\"x\":120,\"y\":90}}";
        internal const string Advance = "{\"verdict\":\"advance\",\"feedback\":\"课程甲30分钟，课程乙60分钟\"}";
        internal const string End = "{\"verdict\":\"complete\",\"feedback\":\"笔记已显示两门课程，标题为比较.txt\"}";
        internal const string Job = "找两门入门课程，对比后整理到记事本";

        static Decision Next(DualBrain b, int frame)
        {
            return b.AskAsync(MakeFrame(frame),Job,"",false,CancellationToken.None,true).GetAwaiter().GetResult();
        }

        static void TestAgentGoal()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                var p = new Preferences { Url=fast.Url, Model="fast", DualEnabled=true, DirectorUrl=slow.Url, DirectorModel="director" };
                slow.Enqueue(Plan,140);
                slow.Enqueue(Advance);
                slow.Enqueue(End);
                fast.Enqueue(Candidate);
                fast.Enqueue("{\"message\":\"写入结论\",\"action\":{\"kind\":\"type\",\"text\":\"两门课程\"}}");
                using (var brain = new DualBrain(p,1800))
                {
                    var first=Next(brain,1);
                    Check(first.Action.Kind=="click" && fast.LastBody.Contains("选出两门候选") &&
                        brain.PlanSummary.Contains("1/2"), "first action must follow accepted plan, not race it");
                    var second=Next(brain,2);
                    Check(second.Action.Kind=="type" && fast.LastBody.Contains("课程甲30分钟") &&
                        fast.LastBody.Contains("将结论保存到记事本") && brain.PlanSummary.Contains("2/2"), "carry evidence across stages");
                    var answer=Next(brain,3);
                    Check(answer.Action.Kind=="done" && answer.Action.Completion=="verified" &&
                        answer.Action.Evidence.Contains("比较.txt") && fast.Calls==2, "final verified independently");
                }
            }
        }

        static void TestSupervisorBoundaries()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                var p = new Preferences { Url=fast.Url, Model="fast", DualEnabled=true, DirectorUrl=slow.Url, DirectorModel="director" };
                slow.Enqueue("{\"verdict\":\"ask\",\"feedback\":\"没有客户端，是否改用网页版？\"}");
                slow.Enqueue(Plan);
                fast.Enqueue(Candidate);
                slow.Enqueue("{\"verdict\":\"complete\",\"feedback\":\"搜索已显示两门课程\"}");
                slow.Enqueue(Advance);
                fast.Enqueue("{\"message\":\"打开记事本\",\"action\":{\"kind\":\"open_app\",\"text\":\"记事本\"}}");
                slow.Enqueue("{\"verdict\":\"ask\",\"feedback\":\"请先登录账户\"}");
                using (var b=new DualBrain(p,2000))
                {
                    var a=Next(b,1);
                    Check(a.Action.Kind=="click" && b.TotalStages==2 && slow.Calls==2, "director should resolve ordinary UI choices");
                    var second=Next(b,2);
                    Check(second.Action.Kind=="open_app" && b.CurrentStageIndex==2 && b.StageReceipts.Count==1,
                        "early completion cannot skip unverified deliverable");
                    Check(Next(b,3).Action.Kind=="ask" && slow.Calls==5 && fast.Calls==2, "login must still reach user");
                }
                using (var b=new DualBrain(p,2000))
                {
                    slow.Enqueue("{\"verdict\":\"ask\",\"feedback\":\"两个同名文件，目标是哪一个？\",\"decision_required\":true}");
                    var a=Next(b,1);
                    Check(a.Action.Kind=="ask" && a.Action.DecisionRequired && fast.Calls==2, "real choices retain explicit decision flag");
                }
                using (var b=new DualBrain(p,2000))
                {
                    slow.Enqueue(Plan,140);
                    fast.Enqueue(Candidate);
                    var a=b.AskAsync(MakeFrame(1),"先打开文档然后对比两栏", "",false,CancellationToken.None,true).GetAwaiter().GetResult();
                    Check(a.Action.Kind=="click" && b.TotalStages==2 && fast.LastBody.Contains("选出两门候选"),
                        "multi-clause desktop goal also requires a plan before dispatch");
                }
                using (var b=new DualBrain(p,2000))
                {
                    slow.Enqueue("invalid");
                    slow.Enqueue(Plan);
                    fast.Enqueue(Candidate);
                    Check(Next(b,1).Action.Kind=="click" && b.TotalStages==2, "repair invalid plan before taking action");
                    slow.Enqueue("{\"verdict\":\"continue\",\"feedback\":\"检查当前页面\"}");
                    fast.Enqueue("{\"message\":\"换个说法\",\"action\":{\"kind\":\"click\",\"label\":\"另一项\",\"x\":120,\"y\":90}}");
                    fast.Enqueue("{\"message\":\"用查找定位\",\"action\":{\"kind\":\"key\",\"key\":\"ctrl+f\"}}");
                    Check(Next(b,1).Action.Kind=="key", "caption change cannot evade repeat protection");
                }
            }
        }

        static void TestCombinedVerification()
        {
            using(var fast=new MockChatServer())
            using(var slow=new MockChatServer())
            {
                var p=new Preferences { Url=fast.Url, Model="fast", DualEnabled=true, DirectorUrl=slow.Url, DirectorModel="director" };
                string combined="{\"verdict\":\"complete\",\"feedback\":\"比较.txt 已列出两门课\",\"checks\":["+
                    "{\"stage\":1,\"evidence\":\"课程甲 30 分钟和课程乙 60 分钟均已列出\"},"+
                    "{\"stage\":2,\"evidence\":\"已保存的比较.txt 包含课程名、时长和结论\"}]}";
                using(var b=new DualBrain(p,2000))
                {
                    slow.Enqueue(Plan);
                    fast.Enqueue(Candidate);
                    slow.Enqueue(combined.Replace("\"stage\":2","\"stage\":1"));
                    slow.Enqueue(combined);
                    Next(b,1);
                    var d=Next(b,2);
                    Check(b.StageReceipts.Count==0 && b.CurrentStageIndex==1,
                        "unverified multi-stage claim must not advance the checkpoint");
                    b.AcceptCompletion(d);
                    Check(d.Action.Kind=="done" && d.Action.Completion=="verified" && slow.Calls==3 && fast.Calls==1 &&
                        b.StageReceipts.Count==2 && b.CurrentStageIndex==2,"per-stage evidence covers multiple milestones without another click");
                }
                using(var b=new DualBrain(p,2000))
                {
                    slow.Enqueue(Plan);
                    fast.Enqueue(Candidate);
                    slow.Enqueue(Advance);
                    fast.Enqueue("{\"message\":\"文档内容已齐\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"比较.txt 已列出两条\"}}");
                    slow.Enqueue(End);
                    Next(b,1);
                    Check(Next(b,2).Action.Kind=="done" && fast.Calls==3, "already-visible final artifact must be reviewed before further actions");
                }
            }
        }

        static void TestAskRecovery()
        {
            using (var fast=new MockChatServer())
            using (var slow=new MockChatServer())
            {
                var p=new Preferences { Url=fast.Url, Model="fast", DualEnabled=true, DirectorUrl=slow.Url, DirectorModel="director" };
                using (var b=new DualBrain(p,1800))
                {
                    const string q="{\"verdict\":\"ask\",\"feedback\":\"没有结果，换个关键词吗？\"}";
                    slow.Enqueue(q);
                    slow.Enqueue(q);
                    var d=Next(b,1);
                    Check(d.Action.Kind=="ask" && !d.Action.DecisionRequired && !b.IsDeliberatedAsk,
                        "routine obstacle can retry on a fresh screenshot");
                    slow.Enqueue("{\"verdict\":\"ask\",\"feedback\":\"请授权后继续\"}");
                    d=Next(b,2);
                    Check(d.Action.DecisionRequired && b.IsDeliberatedAsk, "permission cannot be retried away");
                }
                using (var b=new DualBrain(p,1800))
                {
                    slow.Enqueue(Plan);
                    fast.Enqueue("{\"message\":\"窗口提示，是否授权访问通讯录？\",\"action\":{\"kind\":\"ask\"}}");
                    fast.Enqueue(Candidate);
                    Check(Next(b,1).Action.Kind=="ask" && b.IsDeliberatedAsk && fast.Calls==1,
                        "worker consent prompt cannot trigger an automatic click");
                }
                Check(DualBrain.IsProtectedGate(Job,"","现在要发送吗？") &&
                    DualBrain.IsProtectedGate(Job,"","是否覆盖原文件？") &&
                    !DualBrain.IsProtectedGate(Job,"","是否打开搜索结果？"), "protect consequential asks, allow routine navigation");
            }
        }

        static void TestSimpleFastDirect()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                fast.Enqueue("{\"message\":\"看右上角\",\"action\":{\"kind\":\"point\",\"x\":900,\"y\":80,\"label\":\"设置\"}}");
                var prefs = new Preferences {
                    Url = fast.Url, Model = "fast-m",
                    DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "slow-m"
                };
                using (var brain = new DualBrain(prefs, 4000))
                {
                    var d = brain.AskAsync(MakeFrame(1), "设置在哪里？", "", true, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d.Action.Kind == "point" && brain.Status == "快脑直达", "fast direct");
                    Check(slow.Calls == 0, "slow not called for simple goal");
                }
            }
        }

        static void TestProtectedGatePassthrough()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                fast.Enqueue("{\"message\":\"这里需要输入你的密码，请亲自操作。\",\"action\":{\"kind\":\"ask\"}}");
                var prefs = new Preferences {
                    Url = fast.Url, Model = "fast-m",
                    DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "slow-m"
                };
                using (var brain = new DualBrain(prefs, 4000))
                {
                    var d = brain.AskAsync(MakeFrame(1), "登录账号", "", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d.Action.Kind == "ask" && brain.Status == "等待用户确认", "protected ask passthrough");
                    Check(slow.Calls == 0, "protected ask skips slow");
                }
            }
        }

        static void TestLatePlanCompletion()
        {
            using(var fast=new MockChatServer())
            using(var slow=new MockChatServer())
            {
                var p=new Preferences{Url=fast.Url,Model="fast",DualEnabled=true,DirectorUrl=slow.Url,DirectorModel="slow"};
                const string goal="打开课程页面";
                const string done="{\"message\":\"完成\",\"action\":{\"kind\":\"done\"}}";
                using(var b=new DualBrain(p,2000))
                {
                    // A routine command acquires a multi-stage plan only after an obstacle.
                    b.NotifyStepFailure("窗口切换");
                    slow.Enqueue(Plan.Replace("\"plan\"","\"replan\""));
                    fast.Enqueue(Candidate);fast.Enqueue(Candidate);
                    b.AskAsync(MakeFrame(1),goal,"",false,CancellationToken.None,true).Wait();
                    Check(b.TotalStages==2,"late plan installed");
                    fast.Enqueue(done);
                    slow.Enqueue("{\"verdict\":\"complete\",\"feedback\":\"课程页面可见\"}");
                    slow.Enqueue(Advance);
                    fast.Enqueue("{\"message\":\"写入比较表\",\"action\":{\"kind\":\"type\",\"text\":\"两门课程\"}}");
                    var second=b.AskAsync(MakeFrame(2),goal,"",false,CancellationToken.None,true).Result;
                    Check(second.Action.Kind=="type" && b.CurrentStageIndex==2 && b.StageReceipts.Count==1,
                        "late plan must not finish with a missing deliverable");
                    fast.Enqueue(done); slow.Enqueue(End);
                    var final=b.AskAsync(MakeFrame(3),goal,"",false,CancellationToken.None,true).Result;
                    Check(b.StageReceipts.Count==1, "retain only previously confirmed stages while awaiting audit");
                    b.AcceptCompletion(final);
                    Check(final.Action.Kind=="done" && b.StageReceipts.Count==2,"last stage must also have a receipt");
                }
            }
        }

        static void TestBackgroundPlanCarryoverAndAdvance()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                // Step 1: fast returns quickly, slow finishes planning slightly later in background.
                fast.Enqueue("{\"message\":\"先点设置按钮\",\"action\":{\"kind\":\"click\",\"x\":100,\"y\":100,\"label\":\"设置\"}}");
                slow.Enqueue("<think>planning</think>{\"verdict\":\"plan\",\"feedback\":\"两步完成\",\"subgoals\":[" +
                    "{\"title\":\"打开设置\",\"instruction\":\"点击设置按钮\",\"verification\":\"设置面板出现\",\"preferShortcuts\":false}," +
                    "{\"title\":\"保存修改\",\"instruction\":\"点击保存按钮\",\"verification\":\"已保存提示可见\",\"preferShortcuts\":true}]}", 220);

                // Step 2: screen changed, slow reviews and advances to stage 2, fast re-grounds for stage 2!
                fast.Enqueue("{\"message\":\"设置已打开\",\"action\":{\"kind\":\"done\"}}");
                slow.Enqueue("{\"verdict\":\"advance\",\"feedback\":\"设置面板已经出现\"}");
                fast.Enqueue("{\"message\":\"现在点保存\",\"action\":{\"kind\":\"click\",\"x\":400,\"y\":500,\"label\":\"保存\"}}");

                // Step 3: screen changed again, fast says done, slow verifies complete!
                fast.Enqueue("{\"message\":\"已完成\",\"action\":{\"kind\":\"done\"}}");
                slow.Enqueue("{\"verdict\":\"complete\",\"feedback\":\"页面已显示保存成功\"}");

                var prefs = new Preferences {
                    Url = fast.Url, Model = "fast-m",
                    DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "slow-m"
                };
                var stagesSeen = new List<string>();
                using (var brain = new DualBrain(prefs, 5000))
                {
                    brain.Progress += s => stagesSeen.Add(s);

                    // Run step 1 with its own short-lived CTS (mimicking PanelController.Run).
                    Decision d1;
                    using (var step1Cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                        d1 = brain.AskAsync(MakeFrame(1), "先打开设置再保存", "", false, step1Cts.Token).GetAwaiter().GetResult();
                    Check(d1.Action.Kind == "click" && brain.Status == "快脑先行 · 慢脑后台规划", "step 1 fast ahead");

                    // Wait for background plan to finish before step 2.
                    Thread.Sleep(450);

                    var d2 = brain.AskAsync(MakeFrame(2), "先打开设置再保存", "已派发单击", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d2.Action.Kind == "click" && d2.Action.X == 400 && brain.Status == "慢脑已核验上一阶段", "step 2 advance + reground");
                    Check(brain.PlanSummary.Contains("阶段 2/2") && brain.PlanSummary.Contains("保存修改"), "step 2 plan summary");
                    Check(fast.LastBody.Contains("优先使用快捷键"), "preferShortcuts forwarded");

                    var d3 = brain.AskAsync(MakeFrame(3), "先打开设置再保存", "已派发保存", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d3.Action.Kind == "done" && brain.Status == "慢脑已核验总目标", "step 3 complete verified");
                    Check(stagesSeen.Count >= 3, "progress notifications fired");
                }
            }
        }

        static void TestUnchangedRepeatReplanAndCompleteGuard()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                // Step 1: fast proposes click(100,100)
                fast.Enqueue("{\"message\":\"点这里\",\"action\":{\"kind\":\"click\",\"x\":100,\"y\":100}}");
                // Step 2 (UNCHANGED frame): fast repeats click(100,100), slow replans, fast re-grounds to key!
                fast.Enqueue("{\"message\":\"再点这里\",\"action\":{\"kind\":\"click\",\"x\":100,\"y\":100}}");
                slow.Enqueue("{\"verdict\":\"replan\",\"feedback\":\"改用快捷键打开\",\"subgoals\":[{\"title\":\"快捷键\",\"instruction\":\"按 Ctrl+F\",\"verification\":\"搜索框出现\"}]}");
                fast.Enqueue("{\"message\":\"改按快捷键\",\"action\":{\"kind\":\"key\",\"key\":\"ctrl+f\"}}");

                // Step 3 (UNCHANGED frame again!): fast claims done, slow claims complete -> blocked in operate mode!
                fast.Enqueue("{\"message\":\"好了\",\"action\":{\"kind\":\"done\"}}");
                slow.Enqueue("{\"verdict\":\"complete\",\"feedback\":\"已完成\"}");

                var prefs = new Preferences {
                    Url = fast.Url, Model = "fast-m",
                    DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "slow-m"
                };
                using (var brain = new DualBrain(prefs, 4000))
                {
                    var f = MakeFrame(5);
                    var d1 = brain.AskAsync(f, "打开查找", "", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d1.Action.Kind == "click", "repeat step 1");

                    var d2 = brain.AskAsync(MakeFrame(5), "打开查找", "已派发", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d2.Action.Kind == "key" && d2.Action.Key == "ctrl+f" && brain.Status == "慢脑调整路径", "replan broke repeat loop");

                    var d3 = brain.AskAsync(MakeFrame(5), "打开查找", "已派发", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d3.Action.Kind == "ask" && brain.Status == "结果待核实", "unchanged complete guard");
                }
            }
        }

        static void TestSlowTimeoutAndBadSchemaFallback()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                // Case 1: slow returns invalid schema (contains forbidden action/coordinates!) when fast claims done
                fast.Enqueue("{\"message\":\"完成了\",\"action\":{\"kind\":\"done\"}}");
                slow.Enqueue("{\"verdict\":\"complete\",\"feedback\":\"ok\",\"action\":{\"kind\":\"click\",\"x\":1,\"y\":2}}");

                // Case 2: slow times out when fast gave a valid point on unchanged screen
                fast.Enqueue("{\"message\":\"看这里\",\"action\":{\"kind\":\"point\",\"x\":50,\"y\":50}}");
                slow.Enqueue("{\"verdict\":\"continue\",\"feedback\":\"slow\"}", 900);

                var prefs = new Preferences {
                    Url = fast.Url, Model = "fast-m",
                    DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "slow-m"
                };
                using (var brain = new DualBrain(prefs, 250))
                {
                    var d1 = brain.AskAsync(MakeFrame(7), "点击提交", "", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d1.Action.Kind == "ask" && brain.Status == "慢脑超时或响应无效", "bad schema blocks unverified done");

                    var d2 = brain.AskAsync(MakeFrame(7), "点击提交", "", false, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d2.Action.Kind == "point" && brain.Status == "慢脑不可用 · 仅快脑建议", "timeout falls back to fast suggestion");
                }
            }
        }

        static void TestReplanLimit()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                string initPlan = "{\"verdict\":\"plan\",\"feedback\":\"初始规划\",\"subgoals\":[{\"title\":\"步骤\",\"instruction\":\"试一下\",\"verification\":\"可见\"}]}";
                string replan = "{\"verdict\":\"replan\",\"feedback\":\"换路径\",\"subgoals\":[{\"title\":\"步骤\",\"instruction\":\"换方式\",\"verification\":\"可见\"}]}";
                // Step 1: fast slightly delayed so slow's initial plan completes before fast returns.
                fast.Enqueue("{\"message\":\"开始\",\"action\":{\"kind\":\"point\",\"x\":80,\"y\":80}}", 80);
                slow.Enqueue(initPlan);

                // Steps 2..6: four replans allowed, fifth blocked by MaxReplans=4.
                for (int i = 0; i < 5; i++)
                {
                    fast.Enqueue("{\"message\":\"尝试\",\"action\":{\"kind\":\"point\",\"x\":" + (100 + i * 50) + ",\"y\":100}}");
                    slow.Enqueue(replan);
                    fast.Enqueue("{\"message\":\"重定位\",\"action\":{\"kind\":\"point\",\"x\":" + (200 + i * 50) + ",\"y\":200}}");
                }
                var prefs = new Preferences {
                    Url = fast.Url, Model = "fast-m",
                    DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "slow-m"
                };
                using (var brain = new DualBrain(prefs, 4000))
                {
                    var d0 = brain.AskAsync(MakeFrame(9), "先做A再做B", "", true, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d0.Action.Kind == "point" && brain.PlanSummary.Contains("步骤"), "initial plan installed");
                    for (int r = 1; r <= 4; r++)
                    {
                        var dr = brain.AskAsync(MakeFrame(9 + r), "先做A再做B", "", true, CancellationToken.None).GetAwaiter().GetResult();
                        Check(dr.Action.Kind == "point" && brain.Status == "慢脑调整路径" && brain.ReplanCount == r, "replan " + r + " ok");
                    }
                    var d5 = brain.AskAsync(MakeFrame(14), "先做A再做B", "", true, CancellationToken.None).GetAwaiter().GetResult();
                    Check(d5.Action.Kind == "ask" && brain.Status == "暂停重规划", "replan limit enforced");
                }
            }
        }

        static void TestNotDispatchedFailureAndInitialReplan()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                const string goal = "我想看《死亡笔记》第一集";
                // Initial plan spelled "replan" when stages.Count == 0 must not consume a replan slot.
                slow.Enqueue(Plan.Replace("\"plan\"", "\"replan\""));
                fast.Enqueue("{\"message\":\"搜索\",\"action\":{\"kind\":\"search\",\"scope\":\"web\",\"text\":\"死亡笔记第一集\"}}");
                // Step 2: previous step failed BEFORE dispatch (FocusChanged). Retrying the exact same search
                // on the unchanged screen must succeed instead of falsely aborting as repeated ineffective action.
                slow.Enqueue("{\"verdict\":\"continue\",\"feedback\":\"继续在地址栏搜索\"}");
                fast.Enqueue("{\"message\":\"搜索\",\"action\":{\"kind\":\"search\",\"scope\":\"web\",\"text\":\"死亡笔记第一集\"}}");
                var cfg = new Preferences { Url = fast.Url, Model = "fast", DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "director" };
                using (var brain = new DualBrain(cfg, 3000))
                {
                    var d1 = brain.AskAsync(MakeFrame(20), goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d1.Action.Kind == "search" && brain.ReplanCount == 0 && brain.TotalStages == 2,
                        "initial visual plan spelled replan must not burn replan budget");
                    brain.NotifyStepFailure("界面焦点切换中", notDispatched: true);
                    var d2 = brain.AskAsync(MakeFrame(20), goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d2.Action.Kind == "search" && fast.Calls == 2,
                        "pre-dispatch failure must clear lastOperation so retry is not misclassified as repeat");

                    // Step 3: browser tab navigated (Title changed) while pixels are still visually similar;
                    // title change must NOT be classified as unchanged repeat.
                    slow.Enqueue("{\"verdict\":\"continue\",\"feedback\":\"继续操作新页面\"}");
                    fast.Enqueue("{\"message\":\"搜索\",\"action\":{\"kind\":\"search\",\"scope\":\"web\",\"text\":\"死亡笔记第一集\"}}");
                    var navigated = MakeFrame(20);
                    navigated.Title = "屏幕 · 《死亡笔记》全集 - Google Chrome";
                    var d3 = brain.AskAsync(navigated, goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d3.Action.Kind == "search" && fast.Calls == 3,
                        "browser title navigation must break unchanged repeat guard");
                }
            }
            // Verify Director cognitive blackboard (thought/facts/unknowns) and read-only gather verdict.
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                const string weekendGoal = "帮我安排个轻松点的周末";
                slow.Enqueue("{\"verdict\":\"gather\",\"tool\":\"location_weather\",\"query\":\"\",\"feedback\":\"先查当前位置与周末天气\",\"thought\":\"安排周末必须先明确城市与天气\",\"unknowns\":[\"所在城市\",\"本周末天气\"]}");
                slow.Enqueue("{\"verdict\":\"plan\",\"feedback\":\"结合西安0~8℃低温整理温暖低强度方案\",\"thought\":\"已核实西安低温，优先室内温暖放松\",\"facts\":[\"西安周六晴0~8℃\"],\"unknowns\":[],\"subgoals\":[{\"title\":\"核对去处\",\"instruction\":\"查看室内温暖书店开放时间\",\"verification\":\"开放时间可见\"}]}");
                fast.Enqueue("{\"message\":\"打开页面\",\"action\":{\"kind\":\"open_url\",\"url\":\"https://www.bing.com\"}}");
                var cfg = new Preferences { Url = fast.Url, Model = "fast", DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "director" };
                using (var brain = new DualBrain(cfg, 3000))
                {
                    var g1 = brain.AskAsync(MakeFrame(30), weekendGoal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(g1.Action.Kind == "gather" && g1.Action.Text == "location_weather" && fast.Calls == 0 && brain.OpenUnknowns.Count == 2,
                        "director gather bypasses fast locator and records unresolved prerequisites");
                    brain.RecordToolObservation("location_weather", "近似定位：陕西省西安市；周六晴 0~8℃");
                    var g2 = brain.AskAsync(MakeFrame(31), weekendGoal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(g2.Action.Kind == "open_url" && brain.KnownFacts.Count >= 1 && brain.OpenUnknowns.Count == 0 &&
                        fast.LastBody.Contains("西安周六晴0~8℃"),
                        "verified facts propagate continuously from director blackboard to worker");
                }
            }
        }

        static void TestDynamicReplanOnFailureAndTimidAskRecovery()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                const string goal = "帮我在B站找个适合零基础的Python教程";
                slow.Enqueue("{\"verdict\":\"plan\",\"feedback\":\"先打开B站再筛选教程\",\"subgoals\":[" +
                    "{\"title\":\"打开B站\",\"instruction\":\"打开B站进入搜索页\",\"verification\":\"B站搜索框可见\"}," +
                    "{\"title\":\"筛选教程\",\"instruction\":\"搜索并挑出零基础高赞教程\",\"verification\":\"教程详情可见\"}]}");
                // Fast brain timidly asks a non-protected UI question first -> Master Agent nudges it to act autonomously!
                fast.Enqueue("{\"message\":\"当前桌面没有打开B站，请问需要我打开吗？\",\"action\":{\"kind\":\"ask\"}}");
                fast.Enqueue("{\"message\":\"打开B站客户端\",\"action\":{\"kind\":\"open_app\",\"text\":\"B站\"}}");

                // Simulate execution failure on step 1 -> step 2 triggers dynamic replan even on a changed frame!
                slow.Enqueue("{\"verdict\":\"replan\",\"feedback\":\"客户端不可用，改用网页版\",\"subgoals\":[" +
                    "{\"title\":\"网页打开B站\",\"instruction\":\"用浏览器访问 bilibili.com\",\"verification\":\"B站首页可见\"}," +
                    "{\"title\":\"筛选教程\",\"instruction\":\"站内搜索零基础Python教程\",\"verification\":\"候选教程可见\"}]}");
                fast.Enqueue("{\"message\":\"改用网页打开B站\",\"action\":{\"kind\":\"open_url\",\"url\":\"https://www.bilibili.com\"}}");

                var cfg = new Preferences {
                    Url = fast.Url, Model = "fast",
                    DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "director"
                };
                using (var brain = new DualBrain(cfg, 3000))
                {
                    var d1 = brain.AskAsync(MakeFrame(1), goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d1.Action.Kind == "open_app" && d1.Action.Text == "B站" &&
                        brain.CurrentStageIndex == 1 && brain.TotalStages == 2 && !brain.IsDeliberatedAsk,
                        "timid non-protected ask recovered autonomously under plan");

                    brain.NotifyStepFailure("未找到本地客户端 B站");
                    Check(brain.ObstacleCount == 1, "obstacle count tracked");
                    var d2 = brain.AskAsync(MakeFrame(2), goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(slow.LastBody.Contains("未找到本地客户端 B站") &&
                        d2.Action.Kind == "open_url" && brain.ReplanCount == 1 && brain.Status == "慢脑调整路径",
                        "step execution failure triggered dynamic replan even on changed frame");
                    brain.NotifyStepDispatched();
                    Check(brain.ObstacleCount == 0, "obstacle cleared after clean dispatch");
                }
            }
        }

        static void TestSingleBrainAutonomousRecoveryVsProtectedAsk()
        {
            using (var fast = new MockChatServer())
            {
                const string goal = "帮我看看电脑为什么这么卡";
                fast.Enqueue("{\"message\":\"桌面未打开任务管理器，请问要打开查看吗？\",\"action\":{\"kind\":\"ask\"}}");
                fast.Enqueue("{\"message\":\"打开任务管理器检查占用\",\"action\":{\"kind\":\"open_app\",\"text\":\"任务管理器\"}}");
                fast.Enqueue("{\"message\":\"此处需要输入管理员密码，请亲自输入。\",\"action\":{\"kind\":\"ask\"}}");

                var cfg = new Preferences { Url = fast.Url, Model = "fast", DualEnabled = false };
                using (var brain = new DualBrain(cfg, 3000))
                {
                    var d1 = brain.AskAsync(MakeFrame(1), goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d1.Action.Kind == "open_app" && brain.Status == "自主恢复推进" && !brain.IsDeliberatedAsk,
                        "single-brain autonomous recovery from timid ask");

                    var d2 = brain.AskAsync(MakeFrame(2), goal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d2.Action.Kind == "ask" && brain.IsDeliberatedAsk && fast.Calls == 3,
                        "protected credential gate never bypassed");
                }
            }
        }

        static void TestSteerPreservesStageEvidence()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                slow.Enqueue(Plan);
                fast.Enqueue(Candidate);
                slow.Enqueue(Advance);
                fast.Enqueue("{\"message\":\"打开记事本\",\"action\":{\"kind\":\"open_app\",\"text\":\"记事本\"}}");
                slow.Enqueue("{\"verdict\":\"plan\",\"feedback\":\"按新要求写成简短清单\",\"subgoals\":[" +
                    "{\"title\":\"写入清单\",\"instruction\":\"把已选课程按清单写入记事本\",\"verification\":\"清单内容可见\"}]}");
                fast.Enqueue("{\"message\":\"写入清单\",\"action\":{\"kind\":\"type\",\"text\":\"1. 课程甲 30分钟\"}}");

                var p = new Preferences { Url = fast.Url, Model = "fast", DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "director" };
                using (var brain = new DualBrain(p, 2500))
                {
                    Next(brain, 1);
                    Next(brain, 2);
                    Check(brain.StageReceipts.Count == 1 && brain.StageReceipts[0].Contains("课程甲30分钟"), "stage 1 receipt stored");

                    const string steeredGoal = "找两门入门课程，对比后整理成简短清单写进记事本";
                    brain.SteerGoal(steeredGoal);
                    var d3 = brain.AskAsync(MakeFrame(3), steeredGoal, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d3.Action.Kind == "type" && slow.LastBody.Contains("课程甲30分钟") &&
                        fast.LastBody.Contains("课程甲30分钟") && brain.PlanSummary.Contains("1/1"),
                        "mid-task steer replanned cleanly while preserving stage evidence");
                }
            }
        }

        static void TestObservedChangeAllowsStageAdvanceOnSimilarFullFrame()
        {
            using (var fast = new MockChatServer())
            using (var slow = new MockChatServer())
            {
                slow.Enqueue(Plan);
                fast.Enqueue("{\"message\":\"写入第一段\",\"action\":{\"kind\":\"type\",\"text\":\"课程甲：免费入门\"}}");
                slow.Enqueue(Advance);
                fast.Enqueue("{\"message\":\"写入第二段\",\"action\":{\"kind\":\"type\",\"text\":\"课程乙：项目实战\"}}");

                var p = new Preferences { Url = fast.Url, Model = "fast", DualEnabled = true, DirectorUrl = slow.Url, DirectorModel = "director" };
                using (var brain = new DualBrain(p, 2500))
                {
                    var d1 = brain.AskAsync(MakeFrame(1), Job, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d1.Action.Kind == "type" && brain.CurrentStageIndex == 1, "stage 1 typed");
                    // Simulate AwaitReaction/TypedFeedback confirming local change even when coarse full-desktop Samples match.
                    brain.NotifyStepObserved(true);
                    var d2 = brain.AskAsync(MakeFrame(1), Job, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Check(d2.Action.Kind == "type" && brain.CurrentStageIndex == 2 && brain.StageReceipts.Count == 1,
                        "confirmed local observation allows Director stage advance even when whole-screen thumbnail is similar");
                }
            }
        }
    }
}
