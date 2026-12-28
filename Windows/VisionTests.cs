using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal static class VisionTests
    {
        private static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("Vision test failed: " + name);
        }

        private static void Reject(Action test, string name)
        {
            try { test(); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            throw new Exception("Vision accepted invalid input: " + name);
        }

        private static string Response(string content)
        {
            return new JavaScriptSerializer().Serialize(new { choices = new[] { new { message = new { content } } } });
        }

        private static string Wrap(string action)
        {
            return "{\"message\":\"测试\",\"action\":" + action + "}";
        }

        private static Decision Decide(string action, bool guideOnly)
        {
            return Vision.Parse(Response(Wrap(action)), guideOnly);
        }

        public static void Run()
        {
            Check(Vision.Endpoint("https://example.org").AbsolutePath == "/v1/chat/completions", "root");
            Check(Vision.Endpoint("https://example.org/custom/v1/").AbsolutePath == "/custom/v1/chat/completions", "base");
            Check(Vision.Endpoint("http://localhost:1234/v1/chat/completions").AbsolutePath == "/v1/chat/completions", "full");
            Check(Vision.TemperatureFor("kimi-k3-preview") == 0.6 && Vision.TemperatureFor("qwen3.5-flash") == 0.1,
                "provider temperature presets");
            Check(Vision.Endpoint("http://[::1]:8080/v1").Port == 8080, "IPv6");
            foreach (string url in new[] { "", "file:///test", "http://example.org", "http://localhost.example.org",
                "https://user:pass@example.org", "http://localhost@evil.example", "https://example.org/v1?key=demo",
                "https://example.org/v1#demo" })
                Reject(delegate { Vision.Endpoint(url); }, url);

            const string point = "{\"kind\":\"point\",\"x\":0,\"y\":1000,\"label\":\"目标\"}";
            Check(Vision.Parse(Response("```json\n" + Wrap(point) + "\n```"), true).Action.Label == "目标", "fence");
            Check(Decide("{\"kind\":\"box\",\"x\":0,\"y\":0,\"x2\":1000,\"y2\":900}", true).Action.Y2 == 900, "box");
            Check(Decide("{\"kind\":\"arrow\",\"x\":40,\"y\":0,\"x2\":0,\"y2\":0}", true).Action.X == 40, "arrow");
            var zoom = Decide("{\"kind\":\"look_closer\",\"x\":100,\"y\":200,\"x2\":500,\"y2\":600}", false).Action;
            Check(zoom.Kind == "look_closer" && zoom.HasPoint && zoom.X == 100 && zoom.Y == 200 && zoom.X2 == 500 && zoom.Y2 == 600,
                "look_closer region");
            Check(!Decide("{\"kind\":\"look_closer\"}", false).Action.HasPoint, "look_closer whole frame");
            Check(Decide("{\"kind\":\"look_closer\",\"x\":100,\"y\":100,\"x2\":500,\"y2\":500}", true).Action.Kind == "look_closer",
                "look_closer in guide mode");
            Check(Decide("{\"kind\":\"look_back\"}", false).Action.Kind == "look_back" &&
                Decide("{\"kind\":\"look_back\"}", true).Action.Kind == "look_back", "look_back action");
            Reject(delegate { Decide("{\"kind\":\"look_closer\",\"x\":100,\"y\":100}", false); }, "partial look_closer");
            Reject(delegate { Decide("{\"kind\":\"look_closer\",\"x\":500,\"y\":100,\"x2\":100,\"y2\":500}", false); }, "reversed look_closer");
            Reject(delegate { Decide("{\"kind\":\"look_closer\",\"x\":0,\"y\":0,\"x2\":1001,\"y2\":100}", false); }, "out of range look_closer");
            Reject(delegate { Decide("{\"kind\":\"look_closer\",\"x\":0,\"y\":0,\"x2\":100,\"y2\":100,\"extra\":1}", false); }, "extra look_closer field");
            Reject(delegate { Decide("{\"kind\":\"look_back\",\"pages\":[1]}", false); }, "look_back takes no parameters");
            Check(Decide("{\"kind\":\"ask\"}", true).Message == "测试", "ask");
            var doneReport = Decide("{\"kind\":\"done\",\"completion\":\"verified\",\"outcomes\":[\"找两门课程\",\"整理到记事本\"],\"proofs\":[\"两条课程可见\",\"记事本已显示整理内容\"]}", false);
            Check(doneReport.Action.Outcomes != null && doneReport.Action.Outcomes.Length == 2 &&
                doneReport.Action.Proofs.Length == 2 && doneReport.Action.Proofs[1].Contains("记事本"), "goal report arrays parse");
            Check(Decide("{\"kind\":\"done\",\"outcomes\":[\"a\"],\"proofs\":[\"p\",\"extra\"]}", false).Action.Proofs.Length == 2,
                "goal report arrays are validated by GoalChecklist, not discarded by the parser");
            Reject(delegate { Decide("{\"kind\":\"done\",\"outcomes\":[\"a\"],\"proofs\":[1]}", false); }, "non-string proof accepted");
            foreach (string action in new[] {
                "{\"kind\":\"type\",\"text\":\"中文\"}", "{\"kind\":\"key\",\"key\":\"Ctrl+F\"}",
                "{\"kind\":\"key\",\"key\":\"Alt+Left\"}", "{\"kind\":\"move\",\"x\":300,\"y\":400}",
                "{\"kind\":\"drag\",\"x\":100,\"y\":100,\"x2\":400,\"y2\":400}",
                "{\"kind\":\"wait\",\"ms\":500}", "{\"kind\":\"open_app\",\"text\":\"记事本\"}",
                "{\"kind\":\"click\",\"x\":200,\"y\":100}", "{\"kind\":\"right_click\",\"x\":200,\"y\":100}",
                "{\"kind\":\"double_click\",\"x\":200,\"y\":100}", "{\"kind\":\"scroll\",\"x\":200,\"y\":100,\"delta\":-2}" })
            {
                Check(Decide(action, false).Action != null, action);
                Reject(delegate { Decide(action, true); }, "guide " + action);
            }
            Reject(delegate { Decide("{\"kind\":\"open_app\",\"text\":\"cmd.exe /c dir\"}", false); }, "shell open_app");
            Reject(delegate { Decide("{\"kind\":\"wait\",\"ms\":9999}", false); }, "wait too long");
            foreach (string bad in new[] {
                "[]", "null", "{}", "{\"kind\":\"shell\"}", "{\"kind\":\"done\",\"command\":\"x\"}",
                "{\"kind\":\"key\",\"key\":\"win+r\"}", "{\"kind\":\"type\",\"text\":\"x\\ny\"}",
                "{\"kind\":\"type\",\"text\":\"x\\u202ey\"}", "{\"kind\":\"key\",\"key\":\"ctrl+v\"}",
                "{\"kind\":\"click\",\"x\":-1,\"y\":2}", "{\"kind\":\"click\",\"x\":1001,\"y\":2}",
                "{\"kind\":\"point\",\"x\":3.14,\"y\":2}", "{\"kind\":\"point\",\"x\":\"2\",\"y\":2}",
                "{\"kind\":\"scroll\",\"x\":200,\"y\":100,\"delta\":99}", "{\"kind\":\"click\",\"x\":2}",
                "{\"kind\":\"box\",\"x\":10,\"y\":0,\"x2\":10,\"y2\":20}" })
                Reject(delegate { Decide(bad, false); }, bad);
            Reject(delegate { Vision.Parse(Response("unexpected " + Wrap(point)), true); }, "free text");
            Reject(delegate { Vision.Parse("{\"choices\":[]}", false); }, "no choices");
            try
            {
                Vision.AskAsync("http://127.0.0.1/v1", "test", "", new byte[] { 1 }, "测试", "", true,
                    new CancellationToken(true)).GetAwaiter().GetResult();
                throw new Exception("Vision ignored cancellation");
            }
            catch (OperationCanceledException) { }

            var alias=Vision.Parse(Response("{\"explanation\":\"打开\",\"actions\":[{\"type\":\"click\",\"x\":330,\"y\":250}]}"), false);
            Check(alias.Action.Kind=="click" && alias.Action.X==330,"single aliased step");
            const string click = "{\"kind\":\"click\",\"x\":100,\"y\":250}";
            const string type = "{\"kind\":\"type\",\"text\":\"天气 } , { \\\"西安\\\"\"}";
            const string enter = "{\"kind\":\"key\",\"key\":\"enter\"}";
            const string wait = "{\"kind\":\"wait\",\"ms\":600}";
            Func<string,string> batch = steps => Response("{\"message\":\"搜索\",\"steps\":[" + steps + "]}");
            Check(Vision.Parse(batch(click + "," + type + "," + enter), false).Action.Kind == "click", "batch first step");
            Check(Vision.Parse(batch(click + "," + type).Replace("steps","actions"),false).Batch.Length == 2, "buffered alias");
            Reject(delegate { Vision.Parse(batch(click + "," + type), false, false); }, "single-only turn");
            Reject(delegate { Vision.Parse(Response("{\"message\":\"x\",\"steps\":[" + click + "," + type + "],\"action\":" + click + "}"),false); }, "mixed envelope");
            Reject(delegate { Vision.Parse(Response("{\"message\":\"x\",\"steps\":[" + click + "," + type + "],\"steps\":[" + click + "," + wait + "]}"),false); }, "duplicate steps");
            Check(Vision.Parse(batch("{\"kind\":\"click_element\",\"id\":2}," + wait), false).Action.ElementId == 2, "element wait");
            Reject(delegate { Vision.Parse(batch(click + "," + type), true); }, "guide batch");
            foreach (string bad in new[] { "", click, type + "," + enter, click + "," + click, click + "," + enter,
                click + "," + wait + "," + enter, click + "," + type + "," + enter + "," + wait,
                click + "," + type + ",{\"kind\":\"key\",\"key\":\"delete\"}",
                click + ",{\"kind\":\"wait\",\"ms\":601}", click + ",{\"kind\":\"close\",\"close_target\":\"tab\"}",
                click + ",{\"kind\":\"type\",\"text\":\"abc\",\"clear\":true}",
                click + ",{\"kind\":\"type\",\"text\":\"abc\",\"enter\":true}",
                click + ",{\"kind\":\"type\",\"text\":\"abc\",\"x\":100,\"y\":100}",
                click + ",{\"kind\":\"type\",\"text\":\"abc\",\"text\":\"def\"}",
                click + ",{\"kind\":\"shell\"}", click + ",{\"kind\":\"drag\",\"x\":1,\"y\":1,\"x2\":2,\"y2\":2}" })
                Reject(delegate { Vision.Parse(batch(bad),false); }, "batch " + bad);
            Reject(delegate { Vision.Parse(Response("{\"message\":\"复合\",\"actions\":[{\"kind\":\"click\",\"x\":1,\"y\":2},{\"kind\":\"done\"}]}"),false); },"multiple actions");
            Reject(delegate { Decide("{\"kind\":\"click\",\"type\":\"type\",\"x\":2,\"y\":2}",false); },"conflicting aliases");
            Reject(delegate { Vision.Parse(Response("{\"message\":\"点一下\",\"actions\":[{\"type\":\"click\",\"x\":330,\"y\":250}]}"),true); },"aliased click while guide");
            string savedCustom = Vision.CustomInstructions;
            try
            {
                var prompt = Vision.EffectivePrompt("固定规则");
                Check(prompt == "固定规则", "empty custom instructions keep prompt unchanged");
                Vision.SetCustomInstructions("回答尽量简短；优先用键盘快捷键。\r\n不要输出多余解释。");
                string customized = Vision.EffectivePrompt("固定规则");
                Check(customized.StartsWith("固定规则") &&
                    customized.IndexOf("用户补充偏好", StringComparison.Ordinal) > customized.IndexOf("固定规则", StringComparison.Ordinal) &&
                    customized.Contains("回答尽量简短") && !customized.Contains("\r"),
                    "custom instructions append below fixed rules and sanitize CR");
                var url = new Uri("https://example.org/v1/chat/completions");
                string sigA = SharedVisionKVSession.SignatureFor(url, "model-a", Vision.EffectivePrompt("base"));
                Vision.SetCustomInstructions("换一个偏好");
                string sigB = SharedVisionKVSession.SignatureFor(url, "model-a", Vision.EffectivePrompt("base"));
                Check(sigA != sigB, "custom instructions change the KV signature");
            }
            finally { Vision.SetCustomInstructions(savedCustom); }
            SharedVisionKVSessionTests();
            RoundTrip429Retry();
            RoundTrip(200);
            RoundTrip(302);
            RoundTrip(401);
            LookBackRoundTrip();
        }

        // Multi-image look-back turn: history frames are attached oldest first
        // before the current frame and remain distinct in the request.
        private static void LookBackRoundTrip()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string url = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                byte[] older1 = { 0xff, 0xd8, 0xff, 0xd9, 0x11 };
                byte[] older2 = { 0xff, 0xd8, 0xff, 0xd9, 0x22 };
                byte[] current = { 0xff, 0xd8, 0xff, 0xd9, 0x33 };
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
                {
                    var call = Vision.AskLookBackAsync(url, "test-model", "test-token", current, new[] { older1, older2 },
                        "核对刚才的数值", "历史步骤", false, timeout.Token);
                    var accept = server.AcceptTcpClientAsync();
                    Check(accept.Wait(4000), "look_back connection");
                    using (var peer = accept.Result)
                    using (var stream = peer.GetStream())
                    {
                        stream.ReadTimeout = 4000;
                        var latin1 = Encoding.GetEncoding(28591);
                        var reader = new StreamReader(stream, latin1, false, 1024, true);
                        Check(reader.ReadLine() == "POST /v1/chat/completions HTTP/1.1", "look_back request URL");
                        int length = 0;
                        string header;
                        while (!String.IsNullOrEmpty(header = reader.ReadLine()))
                            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = Int32.Parse(header.Substring(15));
                        var body = new char[length];
                        Check(reader.ReadBlock(body, 0, length) == length, "look_back request length");
                        string payload = Encoding.UTF8.GetString(latin1.GetBytes(body));
                        int imageCount = payload.Split(new[] { "data:image/jpeg;base64" }, StringSplitOptions.None).Length - 1;
                        string b1 = Convert.ToBase64String(older1), b2 = Convert.ToBase64String(older2), bc = Convert.ToBase64String(current);
                        Check(imageCount == 3 && payload.Contains(b1) && payload.Contains(b2) && payload.Contains(bc) &&
                            payload.IndexOf(b1, StringComparison.Ordinal) < payload.IndexOf(b2, StringComparison.Ordinal) &&
                            payload.IndexOf(b2, StringComparison.Ordinal) < payload.IndexOf(bc, StringComparison.Ordinal),
                            "look_back attaches history oldest first plus current");
                        Check(payload.Contains("历史画面 1") && payload.Contains("历史画面 2") &&
                            payload.Contains("当前画面") && payload.Contains("回看历史画面") &&
                            payload.Contains("核对刚才的数值") && payload.Contains("test-model") && !payload.Contains("test-token"),
                            "look_back labels and rules");
                        string response = Response(Wrap("{\"kind\":\"click\",\"x\":321,\"y\":123}"));
                        string reply = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: " +
                            Encoding.UTF8.GetByteCount(response) + "\r\n\r\n" + response;
                        byte[] bytes = Encoding.UTF8.GetBytes(reply);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    Decision d = call.GetAwaiter().GetResult();
                    Check(d.Action.Kind == "click" && d.Action.X == 321 && d.Action.Y == 123, "look_back parsed action");
                }
            }
            finally { server.Stop(); }
        }

        private static void RoundTrip429Retry()
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string url = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                byte[] sample = { 0xff, 0xd8, 0xff, 0xd9 };
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                {
                    var call = Vision.AskAsync(url, "test-model", "test-token", sample, "测试", "上下文", false, timeout.Token);
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var accept = server.AcceptTcpClientAsync();
                        Check(accept.Wait(4000), "429 retry connection");
                        using (var peer = accept.Result)
                        using (var stream = peer.GetStream())
                        {
                            stream.ReadTimeout = 4000;
                            var latin1 = Encoding.GetEncoding(28591);
                            var reader = new StreamReader(stream, latin1, false, 1024, true);
                            Check(reader.ReadLine().StartsWith("POST /v1/chat/completions "), "429 request URL");
                            int length = 0;
                            string header;
                            while (!String.IsNullOrEmpty(header = reader.ReadLine()))
                                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    length = Int32.Parse(header.Substring(15));
                            var body = new char[length];
                            Check(reader.ReadBlock(body, 0, length) == length, "429 request body");
                            string response = attempt == 0 ? "{}" : Response(Wrap("{\"kind\":\"done\"}"));
                            string status = attempt == 0 ? "429 Too Many Requests" : "200 OK";
                            string reply = "HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Type: application/json\r\n" +
                                (attempt == 0 ? "Retry-After: 0\r\n" : "") +
                                "Content-Length: " + Encoding.UTF8.GetByteCount(response) + "\r\n\r\n" + response;
                            byte[] bytes = Encoding.UTF8.GetBytes(reply);
                            stream.Write(bytes, 0, bytes.Length);
                        }
                    }
                    Decision d = call.GetAwaiter().GetResult();
                    Check(d.Action.Kind == "done", "429 retry then success");
                }
            }
            finally { server.Stop(); }
        }

        private static void SharedVisionKVSessionTests()
        {
            var session = new SharedVisionKVSession();
            var url = new Uri("https://example.org/v1/chat/completions");
            string prompt = "static system prompt";
            string sig = SharedVisionKVSession.SignatureFor(url, "model-a", prompt);
            byte[] jpeg1 = { 0xff, 0xd8, 0xff, 0xd9, 1 };
            byte[] jpeg2 = { 0xff, 0xd8, 0xff, 0xd9, 2 };
            var first = new JavaScriptSerializer().Serialize(session.BuildChatMessages(prompt, sig, "probe one", jpeg1));
            Check(first.Contains(prompt) && first.Split(new[] { "data:image/jpeg;base64" }, StringSplitOptions.None).Length - 1 == 1,
                "KV first request carries system prompt and exactly one live image");
            Check(session.Commit(sig, "turn one", "<think>hidden</think>{\"message\":\"ok\"}", "step"), "KV commit");
            string second = new JavaScriptSerializer().Serialize(session.BuildChatMessages(prompt, sig, "probe two", jpeg2));
            Check(second.Contains("turn one") && second.Contains("assistant") && second.Contains("{\\\"message\\\":\\\"ok\\\"}") &&
                !second.Contains("hidden") && second.Split(new[] { "data:image/jpeg;base64" }, StringSplitOptions.None).Length - 1 == 1,
                "KV append-only text turns with only the probe image");
            var modelB = SharedVisionKVSession.SignatureFor(url, "model-b", prompt);
            string switched = new JavaScriptSerializer().Serialize(session.BuildChatMessages(prompt, modelB, "probe", jpeg1));
            Check(session.TurnCount == 0 && !switched.Contains("turn one"), "KV signature change resets prefix");
            for (int i = 0; i < 20; i++)
            {
                string s = SharedVisionKVSession.SignatureFor(url, "model-b", prompt);
                session.BuildChatMessages(prompt, s, "probe " + i, jpeg1);
                Check(session.Commit(s, "turn " + i, "reply " + i, "step"), "KV commit loop");
            }
            Check(session.TurnCount <= 24 && session.ArchivedCount > 0 && session.PrefixEpoch > 1, "KV hysteresis compaction");
            string compacted = new JavaScriptSerializer().Serialize(session.BuildChatMessages(
                prompt, SharedVisionKVSession.SignatureFor(url, "model-b", prompt), "probe tail", jpeg1));
            Check(compacted.Contains("较早步骤压缩摘要"), "KV compaction summary visible");
        }

        // Simulated server bound only to an ephemeral local port; no keys, screen capture or external service.
        private static void RoundTrip(int status)
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string url = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                byte[] sample = { 0xff, 0xd8, 0xff, 0xd9 };
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
                {
                    var call = Vision.AskAsync(url, "test-model", "test-token", sample, "测试", "上下文", true, timeout.Token);
                    var accept = server.AcceptTcpClientAsync();
                    Check(accept.Wait(4000), "local connection");
                    using (var peer = accept.Result)
                    using (var stream = peer.GetStream())
                    {
                        stream.ReadTimeout = 4000;
                        // Latin-1 gives a 1:1 mapping from bytes, so Content-Length works for Chinese text.
                        var latin1 = Encoding.GetEncoding(28591);
                        var reader = new StreamReader(stream, latin1, false, 1024, true);
                        Check(reader.ReadLine() == "POST /v1/chat/completions HTTP/1.1", "request URL");
                        int length = 0;
                        bool bearer = false;
                        string header;
                        while (!String.IsNullOrEmpty(header = reader.ReadLine()))
                        {
                            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = Int32.Parse(header.Substring(15));
                            if (header == "Authorization: Bearer test-token") bearer = true;
                        }
                        Check(length > 0 && length < 65536 && bearer, "request headers");
                        var body = new char[length];
                        Check(reader.ReadBlock(body, 0, length) == length, "request length");
                        string payload = Encoding.UTF8.GetString(latin1.GetBytes(body));
                        Check(payload.Contains("data:image/jpeg;base64," + Convert.ToBase64String(sample)) &&
                            payload.Contains("测试") && payload.Contains("上下文") && payload.Contains("test-model") &&
                            !payload.Contains("test-token"), "request data");
                        string response = status == 200 ? Response(Wrap("{\"kind\":\"done\"}")) : "private error";
                        string reply = "HTTP/1.1 " + status + " Test\r\nConnection: close\r\nContent-Type: application/json\r\n" +
                            (status == 302 ? "Location: " + url + "/redirect\r\n" : "") +
                            "Content-Length: " + Encoding.UTF8.GetByteCount(response) + "\r\n\r\n" + response;
                        byte[] bytes = Encoding.UTF8.GetBytes(reply);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    try
                    {
                        Decision d = call.GetAwaiter().GetResult();
                        Check(status == 200 && d.Action.Kind == "done", "local response");
                    }
                    catch (InvalidOperationException ex)
                    {
                        Check(status != 200 && ex.Message.Contains("HTTP " + status) &&
                            !ex.Message.Contains("private error") && !ex.Message.Contains("test-token"), "safe error");
                    }
                }
            }
            finally { server.Stop(); }
        }
    }
}
