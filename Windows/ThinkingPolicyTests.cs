using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal static class ThinkingPolicyTests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("ThinkingPolicy test failed: " + name);
        }

        static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        }

        internal static void Run()
        {
            TestVendorParameterInference();
            TestThinkStreamSplitter();
            TestThinkRescueMessages();
            TestStreamReasoningCaptureAndThinkRescue();
            TestNonStreamReasoningThinkRescue();
            TestNonReasoningTruncationSkipsRescue();
            TestNonDashScopeOffFallback();
            TestThinkingObjectEffortFallback();
            TestDirectorThinkingAndFallback();
            TestPostBurstReflectionThinkingObjectAndRescue();
            TestPlanGoalThinking();
            TestPreferencesDirectorThinkingPersistence();
            Console.WriteLine("ThinkingPolicy: multi-vendor params, stream CoT capture, Think Rescue, Director CoT + fallbacks passed.");
        }

        static void TestVendorParameterInference()
        {
            var dash = new Uri("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions");
            var volc = new Uri("https://ark.cn-beijing.volces.com/api/v3/chat/completions");
            var zhipu = new Uri("https://open.bigmodel.cn/api/paas/v4/chat/completions");
            var openai = new Uri("https://api.openai.com/v1/chat/completions");
            var deepseek = new Uri("https://api.deepseek.com/v1/chat/completions");
            var local = new Uri("http://127.0.0.1:8080/v1/chat/completions");

            Check(ThinkingPolicy.InferStyle(dash, "qwen3.8-flash") == ThinkingParameterStyle.EnableThinking, "dashscope qwen3 style");
            Check(ThinkingPolicy.InferStyle(local, "qwen4-35b-a3b") == ThinkingParameterStyle.EnableThinking, "qwen4 style");
            Check(ThinkingPolicy.InferStyle(volc, "doubao-seed-1-6-vision") == ThinkingParameterStyle.ThinkingObject, "volces doubao style");
            Check(ThinkingPolicy.InferStyle(zhipu, "glm-4.5v") == ThinkingParameterStyle.ThinkingObject, "zhipu glm-4.5 style");
            Check(ThinkingPolicy.InferStyle(local, "glm-5-vision") == ThinkingParameterStyle.ThinkingObject, "glm-5 style");
            Check(ThinkingPolicy.InferStyle(openai, "gpt-5-mini") == ThinkingParameterStyle.ReasoningEffort, "gpt-5 style");
            Check(ThinkingPolicy.InferStyle(deepseek, "deepseek-v4.1-flash") == ThinkingParameterStyle.ReasoningEffort, "deepseek-v4 style");
            Check(ThinkingPolicy.InferStyle(openai, "o3-mini") == ThinkingParameterStyle.ReasoningEffort, "o3 style");
            Check(ThinkingPolicy.InferStyle(local, "test-model") == ThinkingParameterStyle.None, "generic local model none");

            // Off mode per vendor
            var pDashOff = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pDashOff, dash, "qwen3.8-flash", ThinkingLevel.Off), "dash off attached");
            Check(Object.Equals(pDashOff["enable_thinking"], false) && !pDashOff.ContainsKey("reasoning_effort"), "dash off payload");

            var pVolcOff = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pVolcOff, volc, "doubao-seed-1-6-vision", ThinkingLevel.Off), "volc off attached");
            var volcObj = pVolcOff["thinking"] as Dictionary<string, object>;
            Check(volcObj != null && Object.Equals(volcObj["type"], "disabled") && !pVolcOff.ContainsKey("enable_thinking"), "volc off payload");

            var pGlmOff = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pGlmOff, zhipu, "glm-4.5v", ThinkingLevel.Off), "glm off attached");
            var glmObj = pGlmOff["thinking"] as Dictionary<string, object>;
            Check(glmObj != null && Object.Equals(glmObj["type"], "disabled"), "glm off payload");

            var pDsOff = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pDsOff, deepseek, "deepseek-v4.1-flash", ThinkingLevel.Off), "deepseek-v4 off attached");
            Check(Object.Equals(pDsOff["reasoning_effort"], "none"), "deepseek-v4 off uses reasoning_effort=none");

            var pGpt5Off = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pGpt5Off, openai, "gpt-5-mini", ThinkingLevel.Off), "gpt-5 off attached");
            Check(Object.Equals(pGpt5Off["reasoning_effort"], "none"), "gpt-5 off uses reasoning_effort=none");

            var pO3Off = new Dictionary<string, object>();
            Check(!ThinkingPolicy.ApplyParameters(pO3Off, openai, "o3", ThinkingLevel.Off) && pO3Off.Count == 0,
                "o3 must not receive invalid reasoning_effort=none");

            var pR1Off = new Dictionary<string, object>();
            Check(!ThinkingPolicy.ApplyParameters(pR1Off, deepseek, "deepseek-r1", ThinkingLevel.Off) && pR1Off.Count == 0,
                "deepseek-r1 must not receive invalid reasoning_effort=none");

            // Enabled mode per vendor
            var pDashMed = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pDashMed, dash, "qwen3.8-flash", ThinkingLevel.Medium), "dash medium");
            Check(Object.Equals(pDashMed["enable_thinking"], true) && Object.Equals(pDashMed["reasoning_effort"], "medium"), "dash medium payload");

            var pVolcHigh = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pVolcHigh, volc, "doubao-seed-1-6-vision", ThinkingLevel.High, true), "volc high");
            var volcHighObj = pVolcHigh["thinking"] as Dictionary<string, object>;
            Check(volcHighObj != null && Object.Equals(volcHighObj["type"], "enabled") && Object.Equals(pVolcHigh["reasoning_effort"], "high"), "volc high payload");

            var pVolcNoEffort = new Dictionary<string, object>();
            Check(ThinkingPolicy.ApplyParameters(pVolcNoEffort, volc, "doubao-seed-1-6-vision", ThinkingLevel.High, false), "volc no effort");
            Check(!pVolcNoEffort.ContainsKey("reasoning_effort"), "volc effort omitted on retry");
        }

        static void TestThinkStreamSplitter()
        {
            var s = new ThinkStreamSplitter();
            string chunked = "<thi" + "nk>step 1: compare a < b</th" + "ink>\n{\"message\":\"a < b\",\"action\":{\"kind\":\"done\"}}";
            for (int i = 0; i < chunked.Length; i++) s.FeedContent(chunked.Substring(i, 1));
            s.Finish();
            Check(s.ReasoningText == "step 1: compare a < b", "split inline think across single chars");
            Check(s.VisibleText.Trim() == "{\"message\":\"a < b\",\"action\":{\"kind\":\"done\"}}", "preserve < outside think");

            // Unclosed think block routes entirely to reasoning
            var u = new ThinkStreamSplitter();
            u.AppendReasoning("prefix ");
            u.FeedContent("<think>still thinking without end");
            u.Finish();
            Check(u.VisibleText.Length == 0 && u.ReasoningText == "prefix still thinking without end", "unclosed think captured");

            // ActionBatch must only see visible JSON, never <think> text
            var batch = new ActionBatch(() => false);
            batch.Bind(new TaskCompletionSource<Decision>().Task);
            var bs = new ThinkStreamSplitter();
            string rawBatch = "<think>let me plan {\"kind\":\"click\",\"x\":999,\"y\":999}</think>" +
                "{\"message\":\"填表\",\"steps\":[{\"kind\":\"click_element\",\"id\":7},{\"kind\":\"type\",\"text\":\"ok\"}]}";
            for (int i = 0; i < rawBatch.Length; i += 3)
            {
                int startVis = bs.VisibleLength;
                bs.FeedContent(rawBatch.Substring(i, Math.Min(3, rawBatch.Length - i)));
                if (bs.VisibleLength > startVis) batch.Feed(bs.VisibleSlice(startVis));
            }
            var first = batch.NextAsync();
            Check(first.Wait(500) && first.Result.Action.Kind == "click_element" && first.Result.Action.ElementId == 7,
                "ActionBatch ignores JSON inside <think>");
        }

        static void TestThinkRescueMessages()
        {
            var baseMsgs = new object[] {
                new { role = "system", content = "sys" },
                new { role = "user", content = "goal" }
            };
            string longCoT = new string('A', 2200) + "TAIL_MARKER_123</think>";
            var rescued = ThinkingPolicy.BuildThinkRescueMessages(baseMsgs, longCoT);
            Check(rescued.Length == 4, "rescue appends assistant think + user prompt");
            var serialized = Json().Serialize(rescued);
            Check(serialized.Contains("TAIL_MARKER_123") && serialized.Contains(ThinkingPolicy.RescuePrompt), "rescue carries tail and prompt");
            string tail = ThinkingPolicy.TrimReasoningTail(longCoT);
            Check(tail.Length <= ThinkingPolicy.RescueReasoningTailChars && !tail.Contains("</think>"), "tail capped and tag-balanced");
        }

        static string ReadHttpBody(Stream stream)
        {
            stream.ReadTimeout = 4000;
            var latin1 = Encoding.GetEncoding(28591);
            var reader = new StreamReader(stream, latin1, false, 1024, true);
            string reqLine = reader.ReadLine();
            Check(!String.IsNullOrEmpty(reqLine), "request line");
            int length = 0;
            string header;
            while (!String.IsNullOrEmpty(header = reader.ReadLine()))
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = Int32.Parse(header.Substring(15));
            var chars = new char[length];
            int read = 0;
            while (read < length)
            {
                int n = reader.ReadBlock(chars, read, length - read);
                if (n <= 0) break;
                read += n;
            }
            return Encoding.UTF8.GetString(latin1.GetBytes(chars, 0, read));
        }

        static void WriteHttp(Stream stream, string status, string contentType, string body)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            string head = "HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Type: " + contentType +
                "\r\nContent-Length: " + payload.Length + "\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(payload, 0, payload.Length);
        }

        static void TestStreamReasoningCaptureAndThinkRescue()
        {
            // Case 1: SSE stream emits reasoning_content deltas then finish_reason="length" -> Think Rescue fires!
            RunStreamRescueCase("length");
            // Case 2: SSE stream emits reasoning_content then finish_reason="stop" with empty content -> Think Rescue fires!
            RunStreamRescueCase("stop");
        }

        static void RunStreamRescueCase(string firstFinishReason)
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string endpoint = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                var bodies = new List<string>();
                using (var cts = new CancellationTokenSource(6000))
                {
                    var task = Vision.ChatAsync(endpoint, "qwen3-vl-test", "", new byte[] { 255, 216, 255, 217 },
                        "帮我点右上角设置", "历史", "system prompt", cts.Token, ThinkingLevel.Medium, null, null, null, null, 1024);
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var accept = server.AcceptTcpClientAsync();
                        Check(accept.Wait(3000), "stream rescue connect " + attempt);
                        using (var peer = accept.Result)
                        using (var stream = peer.GetStream())
                        {
                            bodies.Add(ReadHttpBody(stream));
                            if (attempt == 0)
                            {
                                string sse =
                                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"先找右上角齿轮，坐标约(920,60)。\"}}]}\n\n" +
                                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"确认无遮挡，可以点击。\"}}]}\n\n" +
                                    "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"" + firstFinishReason + "\"}]}\n\n";
                                WriteHttp(stream, "200 OK", "text/event-stream; charset=utf-8", sse);
                            }
                            else
                            {
                                string okJson = Json().Serialize(new {
                                    choices = new[] { new { finish_reason = "stop", message = new {
                                        content = "{\"message\":\"点击设置\",\"action\":{\"kind\":\"click\",\"x\":920,\"y\":60}}"
                                    } } }
                                });
                                WriteHttp(stream, "200 OK", "application/json", okJson);
                            }
                        }
                    }
                    string raw = task.GetAwaiter().GetResult();
                    var decision = Vision.Parse(raw, false);
                    Check(decision.Action.Kind == "click" && decision.Action.X == 920 && decision.Action.Y == 60,
                        "stream rescue returned valid decision (" + firstFinishReason + ")");
                    Check(bodies[0].Contains("\"enable_thinking\":true") && bodies[0].Contains("\"reasoning_effort\":\"medium\"") &&
                        bodies[0].Contains("\"stream\":true"), "attempt 0 sent streaming thinking");
                    Check(bodies[1].Contains("\"enable_thinking\":false") && bodies[1].Contains("\"stream\":false") &&
                        bodies[1].Contains("\"max_tokens\":600") && bodies[1].Contains("坐标约(920,60)") &&
                        bodies[1].Contains(ThinkingPolicy.RescuePrompt),
                        "attempt 1 sent non-thinking Think Rescue with captured reasoning_content");
                }
            }
            finally { server.Stop(); }
        }

        static void TestNonStreamReasoningThinkRescue()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string endpoint = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                var bodies = new List<string>();
                using (var cts = new CancellationTokenSource(6000))
                {
                    var task = Vision.ChatAsync(endpoint, "deepseek-v4.1-flash", "", new byte[] { 255, 216, 255, 217 },
                        "点保存按钮", "", "sys", cts.Token, ThinkingLevel.Medium, null, null, null, null, 1024);
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var accept = server.AcceptTcpClientAsync();
                        Check(accept.Wait(3000), "non-stream rescue connect " + attempt);
                        using (var peer = accept.Result)
                        using (var stream = peer.GetStream())
                        {
                            bodies.Add(ReadHttpBody(stream));
                            if (attempt == 0)
                            {
                                string trunc = Json().Serialize(new {
                                    choices = new[] { new { finish_reason = "length", message = new {
                                        content = "",
                                        reasoning_content = "保存按钮在左上角(80,45)，应该点击那里。"
                                    } } }
                                });
                                WriteHttp(stream, "200 OK", "application/json", trunc);
                            }
                            else
                            {
                                string ok = Json().Serialize(new {
                                    choices = new[] { new { finish_reason = "stop", message = new {
                                        content = "{\"message\":\"点保存\",\"action\":{\"kind\":\"click\",\"x\":80,\"y\":45}}"
                                    } } }
                                });
                                WriteHttp(stream, "200 OK", "application/json", ok);
                            }
                        }
                    }
                    var decision = Vision.Parse(task.GetAwaiter().GetResult(), false);
                    Check(decision.Action.Kind == "click" && decision.Action.X == 80 && decision.Action.Y == 45, "non-stream rescue succeeded");
                    Check(bodies[0].Contains("\"reasoning_effort\":\"medium\""), "non-stream deepseek medium");
                    Check(bodies[1].Contains("\"reasoning_effort\":\"none\"") && bodies[1].Contains("左上角(80,45)"),
                        "non-stream rescue switched to reasoning_effort=none with tail");
                }
            }
            finally { server.Stop(); }
        }

        static void TestNonReasoningTruncationSkipsRescue()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string endpoint = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                using (var cts = new CancellationTokenSource(4000))
                {
                    var task = Vision.ChatAsync(endpoint, "test-model", "", new byte[] { 255, 216, 255, 217 },
                        "写很长的表格", "", "sys", cts.Token, ThinkingLevel.Off, null, null, null, null, 1024);
                    var accept = server.AcceptTcpClientAsync();
                    Check(accept.Wait(3000), "plain trunc connect");
                    using (var peer = accept.Result)
                    using (var stream = peer.GetStream())
                    {
                        ReadHttpBody(stream);
                        string trunc = Json().Serialize(new {
                            choices = new[] { new { finish_reason = "length", message = new { content = "{\"message\":\"partial" } } }
                        });
                        WriteHttp(stream, "200 OK", "application/json", trunc);
                    }
                    bool threw = false;
                    try { task.GetAwaiter().GetResult(); }
                    catch (OutputTruncatedException ex)
                    {
                        threw = ex.UsedBudget == 1024 && ex.ReasoningText.Length == 0 && ex.VisibleText.Contains("partial");
                    }
                    Check(threw, "truncation without reasoning propagates with actual UsedBudget for token escalation");
                }
            }
            finally { server.Stop(); }
        }

        static void TestNonDashScopeOffFallback()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string endpoint = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                var bodies = new List<string>();
                using (var cts = new CancellationTokenSource(5000))
                {
                    var task = Vision.AskAsync(endpoint, "doubao-seed-1-6-vision", "", new byte[] { 255, 216, 255, 217 },
                        "点确定", "", false, cts.Token);
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var accept = server.AcceptTcpClientAsync();
                        Check(accept.Wait(3000), "off fallback connect " + attempt);
                        using (var peer = accept.Result)
                        using (var stream = peer.GetStream())
                        {
                            bodies.Add(ReadHttpBody(stream));
                            if (attempt == 0) WriteHttp(stream, "400 Bad Request", "application/json", "{\"error\":\"unknown thinking\"}");
                            else WriteHttp(stream, "200 OK", "application/json", Json().Serialize(new {
                                choices = new[] { new { finish_reason = "stop", message = new {
                                    content = "{\"message\":\"确定\",\"action\":{\"kind\":\"done\"}}"
                                } } }
                            }));
                        }
                    }
                    Check(task.GetAwaiter().GetResult().Action.Kind == "done", "off fallback recovered");
                    Check(bodies[0].Contains("\"thinking\":{\"type\":\"disabled\"}"), "attempt 0 sent thinking disabled for doubao");
                    Check(!bodies[1].Contains("\"thinking\""), "attempt 1 omitted rejected thinking param");
                }
            }
            finally { server.Stop(); }
        }

        static void TestThinkingObjectEffortFallback()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string endpoint = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                var bodies = new List<string>();
                using (var cts = new CancellationTokenSource(5000))
                {
                    var task = Vision.ChatAsync(endpoint, "glm-4.5v", "", new byte[] { 255, 216, 255, 217 },
                        "规划一下", "", "sys", cts.Token, ThinkingLevel.High, null, null, null, null, 4096);
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var accept = server.AcceptTcpClientAsync();
                        Check(accept.Wait(3000), "glm effort fallback connect " + attempt);
                        using (var peer = accept.Result)
                        using (var stream = peer.GetStream())
                        {
                            bodies.Add(ReadHttpBody(stream));
                            if (attempt == 0) WriteHttp(stream, "400 Bad Request", "application/json", "{\"error\":\"no reasoning_effort\"}");
                            else WriteHttp(stream, "200 OK", "application/json", Json().Serialize(new {
                                choices = new[] { new { finish_reason = "stop", message = new {
                                    content = "{\"verdict\":\"continue\",\"feedback\":\"ok\"}"
                                } } }
                            }));
                        }
                    }
                    Check(task.GetAwaiter().GetResult().Contains("continue"), "glm thinking object fallback recovered");
                    Check(bodies[0].Contains("\"thinking\":{\"type\":\"enabled\"}") && bodies[0].Contains("\"reasoning_effort\":\"high\""),
                        "attempt 0 sent thinking enabled + effort");
                    Check(bodies[1].Contains("\"thinking\":{\"type\":\"enabled\"}") && !bodies[1].Contains("\"reasoning_effort\""),
                        "attempt 1 kept thinking enabled without reasoning_effort");
                }
            }
            finally { server.Stop(); }
        }

        static void TestDirectorThinkingAndFallback()
        {
            // 1. Default DirectorThinking=Medium sends real thinking params + 4096 budget, and rescues CoT truncation!
            using (var fast = new DualBrainTests.MockChatServer())
            {
                var slowServer = new TcpListener(IPAddress.Loopback, 0);
                slowServer.Start();
                try
                {
                    string slowUrl = "http://127.0.0.1:" + ((IPEndPoint)slowServer.LocalEndpoint).Port + "/v1";
                    fast.Enqueue("{\"message\":\"先打开设置\",\"action\":{\"kind\":\"click\",\"x\":100,\"y\":100}}");
                    var cfg = new Preferences {
                        Url = fast.Url, Model = "fast-m", DualEnabled = true,
                        DirectorUrl = slowUrl, DirectorModel = "deepseek-v4.1-flash"
                    };
                    Check(cfg.DirectorThinking == ThinkingLevel.Medium, "default DirectorThinking is Medium");
                    var slowBodies = new List<string>();
                    var serverTask = Task.Run(() => {
                        for (int i = 0; i < 2; i++)
                        {
                            using (var peer = slowServer.AcceptTcpClient())
                            using (var stream = peer.GetStream())
                            {
                                slowBodies.Add(ReadHttpBody(stream));
                                if (i == 0)
                                {
                                    WriteHttp(stream, "200 OK", "application/json", Json().Serialize(new {
                                        choices = new[] { new { finish_reason = "length", message = new {
                                            content = "",
                                            reasoning_content = "阶段1打开设置，阶段2保存修改。"
                                        } } }
                                    }));
                                }
                                else
                                {
                                    WriteHttp(stream, "200 OK", "application/json", Json().Serialize(new {
                                        choices = new[] { new { finish_reason = "stop", message = new {
                                            content = DualBrainTests.Plan
                                        } } }
                                    }));
                                }
                            }
                        }
                    });
                    using (var brain = new DualBrain(cfg, 4000))
                    {
                        var d = brain.AskAsync(DualBrainTests.MakeFrame(1), DualBrainTests.Job, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                        Check(d.Action.Kind == "click" && brain.TotalStages == 2, "director planned with thinking + rescue");
                    }
                    Check(serverTask.Wait(3000) && slowBodies.Count == 2, "director rescue roundtrip completed");
                    Check(slowBodies[0].Contains("\"reasoning_effort\":\"medium\"") && slowBodies[0].Contains("\"max_tokens\":4096"),
                        "director sent medium thinking and 4096 budget");
                    Check(slowBodies[1].Contains("\"reasoning_effort\":\"none\"") && slowBodies[1].Contains("阶段1打开设置"),
                        "director rescue passed reasoning tail");
                }
                finally { slowServer.Stop(); }
            }

            // 2. Director HTTP 422 on thinking params gracefully falls back to ThinkingLevel.Off!
            using (var fast = new DualBrainTests.MockChatServer())
            {
                var slowServer = new TcpListener(IPAddress.Loopback, 0);
                slowServer.Start();
                try
                {
                    string slowUrl = "http://127.0.0.1:" + ((IPEndPoint)slowServer.LocalEndpoint).Port + "/v1";
                    fast.Enqueue("{\"message\":\"选候选\",\"action\":{\"kind\":\"click\",\"x\":120,\"y\":90}}");
                    var cfg = new Preferences {
                        Url = fast.Url, Model = "fast-m", DualEnabled = true,
                        DirectorUrl = slowUrl, DirectorModel = "qwen3-vl-plus",
                        DirectorThinking = ThinkingLevel.High
                    };
                    var slowBodies = new List<string>();
                    var serverTask = Task.Run(() => {
                        for (int i = 0; i < 2; i++)
                        {
                            using (var peer = slowServer.AcceptTcpClient())
                            using (var stream = peer.GetStream())
                            {
                                slowBodies.Add(ReadHttpBody(stream));
                                if (i == 0) WriteHttp(stream, "422 Unprocessable Entity", "application/json", "{\"error\":\"no thinking\"}");
                                else WriteHttp(stream, "200 OK", "application/json", Json().Serialize(new {
                                    choices = new[] { new { finish_reason = "stop", message = new { content = DualBrainTests.Plan } } }
                                }));
                            }
                        }
                    });
                    using (var brain = new DualBrain(cfg, 4000))
                    {
                        var d = brain.AskAsync(DualBrainTests.MakeFrame(1), DualBrainTests.Job, "", false, CancellationToken.None, true).GetAwaiter().GetResult();
                        Check(d.Action.Kind == "click" && brain.TotalStages == 2, "director 422 fallback planned");
                    }
                    Check(serverTask.Wait(3000) && slowBodies.Count == 2, "director 422 fallback completed");
                    Check(slowBodies[0].Contains("\"enable_thinking\":true") && slowBodies[0].Contains("\"reasoning_effort\":\"high\""),
                        "director first tried High thinking");
                    Check(slowBodies[1].Contains("\"enable_thinking\":false") && !slowBodies[1].Contains("\"reasoning_effort\""),
                        "director downgraded cleanly to Off");
                }
                finally { slowServer.Stop(); }
            }
        }

        static void TestPostBurstReflectionThinkingObjectAndRescue()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string endpoint = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                var prefs = new Preferences { Url = endpoint, Model = "doubao-seed-1-6-vision" };
                var frame = DualBrainTests.MakeFrame(1);
                var budget = new LongHorizonEngine();
                budget.Observe(frame);
                var cp = new LiveTaskCheckpoint();
                var bodies = new List<string>();

                var serverTask = Task.Run(() => {
                    for (int i = 0; i < 2; i++)
                    {
                        using (var peer = server.AcceptTcpClient())
                        using (var stream = peer.GetStream())
                        {
                            bodies.Add(ReadHttpBody(stream));
                            if (i == 0)
                            {
                                WriteHttp(stream, "200 OK", "application/json", Json().Serialize(new {
                                    choices = new[] { new { finish_reason = "length", message = new {
                                        content = "<think>当前画面已经显示第二页，但末页还没核对"
                                    } } }
                                }));
                            }
                            else
                            {
                                WriteHttp(stream, "200 OK", "application/json", Json().Serialize(new {
                                    choices = new[] { new { finish_reason = "stop", message = new {
                                        content = "{\"verdict\":\"progress\",\"evidence\":\"画面已显示第二页\",\"remaining\":\"末页待核实\"}"
                                    } } }
                                }));
                            }
                        }
                    }
                });

                var result = PostBurstReflection.ReadAsync(prefs, frame, "核对分页", cp, budget, null, CancellationToken.None).GetAwaiter().GetResult();
                Check(serverTask.Wait(3000) && result.Verdict == "progress" && result.Evidence.Contains("第二页"),
                    "reflection rescued truncated inline think");
                Check(bodies[0].Contains("\"thinking\":{\"type\":\"enabled\"}") && bodies[0].Contains("\"reasoning_effort\":\"low\""),
                    "reflection sent ThinkingObject + low for doubao");
                Check(bodies[1].Contains("\"thinking\":{\"type\":\"disabled\"}") && bodies[1].Contains("已经显示第二页"),
                    "reflection rescue sent ThinkingObject disabled + tail");
            }
            finally { server.Stop(); }
        }

        static void TestPlanGoalThinking()
        {
            using (var server = new DualBrainTests.MockChatServer())
            {
                var prefs = new Preferences { Url = server.Url, Model = "qwen3.5-plus", Key = "k", DualEnabled = false };
                server.Enqueue("{\"app\":\"浏览器\",\"plan\":\"先查天气再安排\"}");
                string deep = Vision.PlanGoalAsync(prefs, DualBrainTests.Job, "可用应用：浏览器", CancellationToken.None).GetAwaiter().GetResult();
                Check(deep.Contains("先查天气") && server.Calls == 1 &&
                    server.LastBody.Contains("\"enable_thinking\":true") &&
                    server.LastBody.Contains("\"reasoning_effort\":\"medium\""),
                    "single-brain planner keeps configured deep thinking");

                server.Enqueue("你好");
                string light = Vision.PlanGoalAsync(prefs, "你好", "可用应用：浏览器", CancellationToken.None).GetAwaiter().GetResult();
                Check(light.Contains("你好") && server.Calls == 2 &&
                    server.LastBody.Contains("\"enable_thinking\":true") &&
                    server.LastBody.Contains("\"reasoning_effort\":\"low\""),
                    "single-brain planner uses light thinking for simple goals");
            }
        }

        static void TestPreferencesDirectorThinkingPersistence()
        {
            // Legacy JSON without DirectorThinking must default to Medium, not Off!
            var legacy = Json().Deserialize<Preferences>("{\"Url\":\"https://example.org/v1\",\"Model\":\"m\"}");
            Check(legacy.DirectorThinking == ThinkingLevel.Medium, "legacy JSON defaults DirectorThinking to Medium");

            string tmp = Path.Combine(Path.GetTempPath(), "koepilot-think-" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                var p = new Preferences {
                    Url = "https://example.org/v1", Model = "m", Key = "k",
                    DualEnabled = true, DirectorUrl = "https://example.org/v1", DirectorModel = "d", DirectorKey = "k",
                    DirectorThinking = ThinkingLevel.High
                };
                p.Save(tmp);
                var loaded = Preferences.Read(tmp);
                Check(loaded.DirectorThinking == ThinkingLevel.High, "DPAPI roundtrip preserves DirectorThinking=High");
                var copied = loaded.CreateProfile(true);
                Check(copied.DirectorThinking == ThinkingLevel.High &&
                    copied.OtherProfiles[0].DirectorThinking == ThinkingLevel.High, "ModelProfile preserves DirectorThinking");
                loaded.DirectorThinking = (ThinkingLevel)99;
                loaded.Normalize();
                Check(loaded.DirectorThinking == ThinkingLevel.Medium, "invalid DirectorThinking normalizes to Medium");
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
    }
}
