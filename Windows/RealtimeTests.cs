using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Threading;

namespace KoePilot.Windows
{
    internal sealed class FakeRtcBridge : IRtcBridge
    {
        public bool SpeakReplies { get; set; }
        public bool FiltersPlayback { get; set; }
        public bool MicrophoneSilent { get; set; }
        public string Channel = "";
        public bool VideoEnabled, PcmStarted;
        public string ReceivedAnswer = "";
        public bool Muted;
        public bool Interrupted;
        public int InterruptCount, ResumeCount, FrameCount, FrameThread;
        public int VideoPauses;
        public void PauseVideo() { VideoPauses++; }
        public bool Disposed;
        public readonly List<string> Sent = new List<string>();
        public readonly List<byte[]> Frames = new List<byte[]>();
        public readonly List<string> PlayedPcm = new List<string>();
        public Action<FakeRtcBridge> OnStarted;
        public Action<FakeRtcBridge> OnPcmStarted;
        public Action<FakeRtcBridge, string> OnAnswer;
        public Action<FakeRtcBridge, string> OnSend;

        public event Action<string> Offer;
        public event Action Opened;
        public event Action<string> Message;
        public event Action<string> Failed;
        public event Action LocalSpeech;
        public event Action<bool> DuckRequested;
        public bool Guarded, Listening;
        public void SetPlaybackGuard(bool active, bool listening) { Guarded=active; Listening=listening; }
        public void EmitDuck(bool active) { if (DuckRequested!=null) DuckRequested(active); }
        public event Action<string> PcmInput;

        public Task StartAsync(string channel, bool allowVideo, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Channel = channel;
            VideoEnabled = allowVideo;
            if (OnStarted != null) OnStarted(this);
            return Task.FromResult(true);
        }

        public Task StartPcmAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            PcmStarted = true;
            if (OnPcmStarted != null) OnPcmStarted(this);
            return Task.FromResult(true);
        }

        public void Answer(string sdp)
        {
            ReceivedAnswer = sdp;
            if (OnAnswer != null) OnAnswer(this, sdp);
        }

        public void Send(string json)
        {
            Sent.Add(json);
            if (OnSend != null) OnSend(this, json);
        }

        public void PlayPcm(string base64Pcm, int sampleRate) { PlayedPcm.Add(base64Pcm); }
        public void Mute(bool muted) { Muted = muted; }
        public void Interrupt() { Interrupted = true; InterruptCount++; }
        public void Resume() { Interrupted = false; ResumeCount++; }

        public Task FrameAsync(byte[] jpeg, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            FrameThread=Thread.CurrentThread.ManagedThreadId;
            FrameCount++;
            Frames.Add(jpeg);
            return Task.FromResult(true);
        }

        public void EmitOffer(string sdp) { if (Offer != null) Offer(sdp); }
        public void EmitOpened() { if (Opened != null) Opened(); }
        public void EmitMessage(string json) { if (Message != null) Message(json); }
        public void EmitFailed(string reason) { if (Failed != null) Failed(reason); }
        public void EmitLocalSpeech() { if (LocalSpeech != null) LocalSpeech(); }
        public void EmitPcm(string base64Pcm) { if (PcmInput != null) PcmInput(base64Pcm); }

        public void Dispose() { Disposed = true; }
    }

    internal sealed class FakeRealtimeSocket : IRealtimeSocket
    {
        public Uri ConnectedUri;
        public string ConnectedKey = "";
        public readonly List<string> Sent = new List<string>();
        readonly BlockingCollection<string> incoming = new BlockingCollection<string>();
        public Action<FakeRealtimeSocket, string> OnSend;
        public bool Disposed;

        public Task ConnectAsync(Uri endpoint, string apiKey, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ConnectedUri = endpoint;
            ConnectedKey = apiKey ?? "";
            return Task.FromResult(true);
        }

        public Task SendTextAsync(string json, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Sent.Add(json);
            if (OnSend != null) OnSend(this, json);
            return Task.FromResult(true);
        }

        public readonly List<byte[]> Audio = new List<byte[]>();
        public Task SendBinaryAsync(byte[] pcm, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Audio.Add(pcm);
            return Task.FromResult(true);
        }

        public Task<string> ReceiveTextAsync(CancellationToken token)
        {
            return Task.Run(() => {
                try { return incoming.Take(token); }
                catch (InvalidOperationException) { return null; }
            }, token);
        }

        public void Push(string json) { if (!Disposed) incoming.Add(json); }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            incoming.CompleteAdding();
        }
    }

    internal static class RealtimeTests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("Realtime test failed: " + name);
        }

        static void Reject(Action action, string name)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            throw new Exception("Realtime accepted invalid input: " + name);
        }

        public static void Run()
        {
            TestEndpoints();
            TestSdpAndCapabilities();
            TestSessionPayloads();
            TestEventParsing();
            TestSdpExchangeLoopback(false, 200);
            TestSdpExchangeLoopback(true, 201);
            TestSdpExchangeLoopback(false, 302);
            TestSdpExchangeLoopback(true, 401);
            TestLiveSessionLifecycleAndBargeIn();
            TestLiveSessionOpenAIFallbackAndInlineImage();
            TestDashScopeWebSocketSession(false);
            TestDashScopeWebSocketSession(true);
        }

        static void TestEndpoints()
        {
            var d1 = RealtimeProtocol.Endpoint("https://dashscope.aliyuncs.com", "qwen3-omni-flash-realtime", false);
            Check(d1.AbsoluteUri == "https://dashscope.aliyuncs.com/api/v1/webrtc/realtime?model=qwen3-omni-flash-realtime", "dashscope root");
            var d2 = RealtimeProtocol.Endpoint("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3-omni", false);
            Check(d2.AbsoluteUri == "https://dashscope.aliyuncs.com/api/v1/webrtc/realtime?model=qwen3-omni", "dashscope compat");
            var d3 = RealtimeProtocol.Endpoint("http://127.0.0.1:9000/api/v1/webrtc/realtime", "local-omni", false);
            Check(d3.AbsoluteUri == "http://127.0.0.1:9000/api/v1/webrtc/realtime?model=local-omni", "dashscope local");
            Check(!RealtimeProtocol.UsesMultipartSignaling(d1, false), "dashscope not multipart");

            // Public DashScope auto-routes to WebSocket even if user previously pasted /api/v1/webrtc/realtime
            Check(RealtimeProtocol.UsesDashScopeWebSocket("https://dashscope.aliyuncs.com/api/v1/webrtc/realtime", false), "public dashscope uses ws");
            Check(RealtimeProtocol.UsesDashScopeWebSocket("https://dashscope-intl.aliyuncs.com", false), "intl dashscope uses ws");
            Check(!RealtimeProtocol.UsesDashScopeWebSocket("https://ws-abc.cn-beijing.maas.aliyuncs.com", false), "maas uses webrtc");
            Check(!RealtimeProtocol.UsesDashScopeWebSocket("https://dashscope.aliyuncs.com", true), "openai mode ignores dashscope ws");
            var ws1 = RealtimeProtocol.WebSocketEndpoint("https://dashscope.aliyuncs.com/api/v1/webrtc/realtime", "qwen3-omni-flash-realtime");
            Check(ws1.AbsoluteUri == "wss://dashscope.aliyuncs.com/api-ws/v1/realtime?model=qwen3-omni-flash-realtime", "dashscope ws normalized");
            var ws2 = RealtimeProtocol.WebSocketEndpoint("http://127.0.0.1:8888", "local-omni");
            Check(ws2.AbsoluteUri == "ws://127.0.0.1:8888/api-ws/v1/realtime?model=local-omni", "local ws normalized");

            var o1 = RealtimeProtocol.Endpoint("https://api.openai.com/v1", "gpt-realtime", true);
            Check(o1.AbsoluteUri == "https://api.openai.com/v1/realtime/calls", "openai v1");
            Check(RealtimeProtocol.UsesMultipartSignaling(o1, true), "openai ga multipart");
            var o2 = RealtimeProtocol.Endpoint("https://api.openai.com", "gpt-realtime", true);
            Check(o2.AbsoluteUri == "https://api.openai.com/v1/realtime/calls", "openai root");
            var o3 = RealtimeProtocol.Endpoint("https://api.openai.com/v1/realtime", "gpt-4o-realtime", true);
            Check(o3.AbsoluteUri == "https://api.openai.com/v1/realtime?model=gpt-4o-realtime", "openai legacy");
            Check(!RealtimeProtocol.UsesMultipartSignaling(o3, true), "openai legacy sdp");

            foreach (string bad in new[] { "", "http://example.org/v1", "https://user:pass@example.org/v1",
                "https://example.org/v1?model=x", "https://example.org/v1#frag", "https://example.org/../x",
                "file:///etc/hosts" })
                Reject(() => RealtimeProtocol.Endpoint(bad, "m", false), "bad url " + bad);

            foreach (string badModel in new[] { "", "bad model", "a?b=1", "a&b=2", "a/b" })
                Reject(() => RealtimeProtocol.Endpoint("https://example.org/v1", badModel, false), "bad model " + badModel);
        }

        static void TestSdpAndCapabilities()
        {
            const string withVideo = "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=recvonly\r\n";
            const string inactiveVideo = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=inactive\r\n";
            const string rejectedVideo = "v=0\r\nm=video 0 UDP/TLS/RTP/SAVPF 96\r\na=recvonly\r\n";
            const string audioOnly = "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\n";

            Check(RealtimeProtocol.ReceivesVideo(withVideo), "sdp recvonly video");
            Check(!RealtimeProtocol.ReceivesVideo(inactiveVideo), "sdp inactive video");
            Check(!RealtimeProtocol.ReceivesVideo(rejectedVideo), "sdp port 0 video");
            Check(!RealtimeProtocol.ReceivesVideo(audioOnly), "sdp audio only");

            var s1 = new Dictionary<string, object> { { "capabilities", new Dictionary<string, object> { { "vision_input", false } } } };
            var s2 = new Dictionary<string, object> { { "input_modalities", new object[] { "audio", "image" } } };
            var s3 = new Dictionary<string, object> { { "input_modalities", new object[] { "audio", "text" } } };
            Check(RealtimeProtocol.DeclaredVision(s1) == false, "vision_input false");
            Check(RealtimeProtocol.DeclaredVision(s2) == true, "input_modalities image");
            Check(RealtimeProtocol.DeclaredVision(s3) == false, "input_modalities audio only");
        }

        static void TestSessionPayloads()
        {
            string dash = RealtimeProtocol.BuildSessionUpdate(false, false, "Cherry", true, speak:true);
            Check(dash.Contains("\"modalities\":[\"text\",\"audio\"]") && dash.Contains("\"voice\":\"Cherry\"") &&
                dash.Contains("\"server_vad\""), "dashscope session update");

            string oai = RealtimeProtocol.BuildSessionUpdate(true, true, "alloy", false, speak:true);
            Check(oai.Contains("\"type\":\"realtime\"") && oai.Contains("\"output_modalities\":[\"audio\"]") &&
                oai.Contains("\"gpt-4o-mini-transcribe\"") && oai.Contains("\"voice\":\"alloy\""), "openai ga session update");

            string oaiNoTrans = RealtimeProtocol.BuildSessionUpdate(true, true, "", false, false);
            Check(!oaiNoTrans.Contains("transcription") && !oaiNoTrans.Contains("\"voice\""), "openai ga no transcription");
            string custom = RealtimeProtocol.BuildSessionUpdate(false, false, "Cherry", true, speak:true,
                customInstructions: "回答保持简短；不要输出 Markdown。");
            Check(custom.Contains("回答保持简短") && custom.Contains("用户补充偏好") &&
                custom.IndexOf("你是 KoePilot", StringComparison.Ordinal) < custom.IndexOf("用户补充偏好", StringComparison.Ordinal),
                "custom instructions append below realtime safety rules");
            string wsCustom = RealtimeProtocol.BuildDashScopeWsSessionUpdate("Cherry", true, true, true,
                customInstructions: "操作后多核对一眼。");
            Check(wsCustom.Contains("操作后多核对一眼") && wsCustom.Contains("用户补充偏好") &&
                wsCustom.IndexOf("你是 KoePilot", StringComparison.Ordinal) < wsCustom.IndexOf("用户补充偏好", StringComparison.Ordinal),
                "dashscope ws session update forwards custom instructions below safety rules");
        }

        static void TestEventParsing()
        {
            var e1 = RealtimeProtocol.ParseEvent("{\"type\":\"conversation.item.input_audio_transcription.text\",\"text\":\"打开\",\"stash\":\"设置\"}");
            Check(e1.Kind == RealtimeEventKind.UserTranscriptReplace && e1.Text == "打开设置", "dashscope stash");

            var e2 = RealtimeProtocol.ParseEvent("{\"type\":\"response.output_audio_transcript.delta\",\"response_id\":\"r1\",\"delta\":\"好的\"}");
            Check(e2.Kind == RealtimeEventKind.AssistantTextDelta && e2.ResponseId == "r1" && e2.Text == "好的", "openai ga delta");

            var e3 = RealtimeProtocol.ParseEvent("{\"type\":\"error\",\"error\":{\"code\":\"response_cancel_not_active\",\"message\":\"no active response\"}}");
            Check(e3.Kind == RealtimeEventKind.Error && e3.BenignError, "benign cancel error");

            var e4 = RealtimeProtocol.ParseEvent("{\"type\":\"error\",\"error\":{\"code\":\"invalid\",\"message\":\"bad key sk-secret1234567890\"}}");
            Check(e4.Kind == RealtimeEventKind.Error && !e4.BenignError && !e4.Text.Contains("sk-secret1234567890"), "redacted error");

            var e5 = RealtimeProtocol.ParseEvent("{\"type\":\"response.done\",\"response\":{\"id\":\"r2\",\"status\":\"failed\",\"status_details\":{\"error\":{\"code\":\"quota\",\"message\":\"exceeded\"}}}}");
            Check(e5.Kind == RealtimeEventKind.Error && e5.Text.Contains("exceeded"), "failed response.done");

            var e6 = RealtimeProtocol.ParseEvent("{\"type\":\"response.audio.delta\",\"response_id\":\"r3\",\"delta\":\"AQIDBA==\"}");
            Check(e6.Kind == RealtimeEventKind.AssistantAudioDelta && e6.AudioBase64 == "AQIDBA==" && e6.ResponseId == "r3", "audio delta");

            var e7 = RealtimeProtocol.ParseEvent("{\"code\":\"InvalidApiKey\",\"message\":\"invalid key\"}");
            Check(e7.Kind == RealtimeEventKind.Error && e7.Text.Contains("invalid key"), "top-level dashscope error");
        }

        static void TestSdpExchangeLoopback(bool openAI, int status)
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                string baseUrl = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                string offer = "v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\na=candidate:1 1 UDP 1 127.0.0.1 9 typ host\r\n";
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
                {
                    var task = RealtimeProtocol.ExchangeSdpAsync(baseUrl, "test-rt", "test-secret", openAI, offer, timeout.Token);
                    var accept = server.AcceptTcpClientAsync();
                    Check(accept.Wait(4000), "sdp accept");
                    using (var client = accept.Result)
                    using (var stream = client.GetStream())
                    {
                        stream.ReadTimeout = 4000;
                        var latin1 = Encoding.GetEncoding(28591);
                        var reader = new StreamReader(stream, latin1, false, 1024, true);
                        string reqLine = reader.ReadLine();
                        Check(openAI
                            ? reqLine == "POST /v1/realtime/calls HTTP/1.1"
                            : reqLine == "POST /v1/webrtc/realtime?model=test-rt HTTP/1.1", "sdp req line: " + reqLine);
                        int length = 0;
                        bool auth = false, ctypeOk = false;
                        string h;
                        while (!String.IsNullOrEmpty(h = reader.ReadLine()))
                        {
                            if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = Int32.Parse(h.Substring(15));
                            if (h == "Authorization: Bearer test-secret") auth = true;
                            if (h.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))
                                ctypeOk = openAI ? h.Contains("multipart/form-data") : h.Contains("application/sdp");
                        }
                        Check(length > 0 && auth && ctypeOk, "sdp headers");
                        var buf = new char[length];
                        Check(reader.ReadBlock(buf, 0, length) == length, "sdp body len");
                        string body = Encoding.UTF8.GetString(latin1.GetBytes(buf));
                        Check(body.Contains("a=candidate:") && (!openAI || (body.Contains("\"type\":\"realtime\"") && body.Contains("test-rt"))), "sdp body");

                        string answer = (status >= 200 && status < 300)
                            ? "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\n"
                            : "secret provider trace";
                        string reply = "HTTP/1.1 " + status + " Test\r\nConnection: close\r\nContent-Type: application/sdp\r\n" +
                            (status == 302 ? "Location: " + baseUrl + "/evil\r\n" : "") +
                            "Content-Length: " + Encoding.UTF8.GetByteCount(answer) + "\r\n\r\n" + answer;
                        byte[] bytes = Encoding.UTF8.GetBytes(reply);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    try
                    {
                        string got = task.GetAwaiter().GetResult();
                        Check(status >= 200 && status < 300 && got.StartsWith("v=0"), "sdp answer");
                    }
                    catch (InvalidOperationException ex)
                    {
                        Check(!(status >= 200 && status < 300) && ex.Message.Contains("HTTP " + status) &&
                            !ex.Message.Contains("secret provider trace") && !ex.Message.Contains("test-secret"), "safe sdp error");
                    }
                }
            }
            finally { server.Stop(); }
        }

        static void TestLiveSessionLifecycleAndBargeIn()
        {
            var bridge = new FakeRtcBridge();
            var prefs = new Preferences {
                LiveUrl = "http://127.0.0.1:8080/api/v1/webrtc/realtime",
                LiveModel = "qwen3-omni",
                LiveOpenAI = false,
                LiveScreen = true
            };
            const string answerWithVideo = "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=recvonly\r\n";

            bridge.OnStarted = b => b.EmitOffer("v=0\r\na=candidate:1\r\n");
            bridge.OnAnswer = (b, sdp) => {
                b.EmitOpened();
                b.EmitMessage("{\"type\":\"session.created\",\"session\":{\"id\":\"s1\"}}");
            };
            bridge.OnSend = (b, msg) => {
                if (msg.Contains("\"session.update\""))
                    b.EmitMessage("{\"type\":\"session.updated\",\"session\":{\"id\":\"s1\"}}");
            };

            string lastUser = "", lastAssistant = "";
            int bargeCount = 0;
            bool closedFired = false;

            using (var session = new LiveSession(prefs, bridge, (offer, t) => Task.FromResult(answerWithVideo)))
            {
                session.UserTranscript += (text, final) => { if (final) lastUser = text; };
                session.AssistantTranscript += (text, final) => { lastAssistant = text; };
                session.BargeIn += () => bargeCount++;
                session.Closed += reason => closedFired = true;

                session.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                Check(session.Connected && session.ScreenSharingActive && bridge.VideoEnabled, "connected with video");

                // Assistant begins speaking resp_1
                bridge.EmitMessage("{\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\"}}");
                bridge.EmitMessage("{\"type\":\"response.audio_transcript.delta\",\"response_id\":\"resp_1\",\"delta\":\"第一句\"}");
                Check(lastAssistant == "第一句" && !bridge.Interrupted, "assistant speaking");

                // Local speech onset triggers immediate barge-in!
                bridge.EmitLocalSpeech();
                Check(bridge.Interrupted && bargeCount == 1, "barge-in interrupted output");
                Check(bridge.Sent.Exists(s => s.Contains("\"response.cancel\"")), "sent response.cancel");

                // Stale delta from cancelled resp_1 must be suppressed and must NOT unmute speaker!
                bridge.EmitMessage("{\"type\":\"response.audio_transcript.delta\",\"response_id\":\"resp_1\",\"delta\":\"旧内容\"}");
                Check(lastAssistant == "第一句" && bridge.Interrupted, "stale delta suppressed");

                // User transcript completes
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.text\",\"text\":\"帮我看\",\"stash\":\"设置\"}");
                bridge.EmitMessage("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"transcript\":\"帮我看一下设置\"}");
                Check(lastUser == "帮我看一下设置" && session.LastUserUtterance == "帮我看一下设置", "user transcript");

                // New response resp_2 resumes speaker cleanly!
                bridge.EmitMessage("{\"type\":\"response.created\",\"response\":{\"id\":\"resp_2\"}}");
                bridge.EmitMessage("{\"type\":\"response.audio_transcript.delta\",\"response_id\":\"resp_2\",\"delta\":\"好的\"}");
                Check(!bridge.Interrupted && lastAssistant == "好的", "resp_2 resumed speaker");

                // Share confirmed screen frame over video track + text summary
                session.ShareScreenAsync(new byte[] { 0xff, 0xd8, 0xff, 0xd9 }, "窗口截图说明", true, CancellationToken.None).GetAwaiter().GetResult();
                Check(bridge.FrameCount == 1 && bridge.Sent.Exists(s => s.Contains("窗口截图说明")), "dashscope video frame shared");
                bridge.EmitMessage("{\"type\":\"session.updated\",\"session\":{\"capabilities\":{\"vision_input\":false}}}");
                session.SendLiveFrameAsync(MakeSampleJpeg(), CancellationToken.None).GetAwaiter().GetResult();
                Check(session.Connected && !session.ScreenSharingActive && bridge.VideoPauses == 1 &&
                    bridge.FrameCount == 1, "vision revoked: blank the video track, keep audio");
            }
            Check(closedFired && bridge.Disposed, "clean session dispose");
        }

        static void TestLiveSessionOpenAIFallbackAndInlineImage()
        {
            var bridge = new FakeRtcBridge();
            var prefs = new Preferences {
                LiveUrl = "http://127.0.0.1:8080/v1",
                LiveModel = "gpt-realtime",
                LiveOpenAI = true,
                LiveScreen = true
            };
            int updateCount = 0;
            bridge.OnStarted = b => b.EmitOffer("v=0\r\na=candidate:1\r\n");
            bridge.OnAnswer = (b, sdp) => {
                b.EmitOpened();
                b.EmitMessage("{\"type\":\"session.created\",\"session\":{\"id\":\"o1\"}}");
            };
            bridge.OnSend = (b, msg) => {
                if (msg.Contains("\"session.update\""))
                {
                    updateCount++;
                    if (updateCount == 1)
                        b.EmitMessage("{\"type\":\"error\",\"error\":{\"code\":\"invalid_param\",\"message\":\"unsupported transcription\"}}");
                    else
                        b.EmitMessage("{\"type\":\"session.updated\",\"session\":{\"id\":\"o1\"}}");
                }
            };

            using (var session = new LiveSession(prefs, bridge, (o, t) => Task.FromResult("v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\n")))
            {
                session.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                Check(session.Connected && !bridge.VideoEnabled && updateCount == 2, "openai fallback retry succeeded");

                // Send confirmed image over DataChannel as input_image
                byte[] jpeg = MakeSampleJpeg();
                session.ShareScreenAsync(jpeg, "查看按钮", true, CancellationToken.None).GetAwaiter().GetResult();
                Check(bridge.FrameCount == 0 && bridge.Sent.Exists(s => s.Contains("\"input_image\"") && s.Contains("data:image/jpeg;base64,")),
                    "openai inline image sent");

                // Interrupt on OpenAI GA sends output_audio_buffer.clear
                bridge.EmitMessage("{\"type\":\"response.created\",\"response\":{\"id\":\"r1\"}}");
                session.Interrupt();
                Check(bridge.Sent.Exists(s => s.Contains("\"output_audio_buffer.clear\"")), "openai audio clear");
            }
        }

        static void TestDashScopeWebSocketSession(bool speak)
        {
            var bridge = new FakeRtcBridge();
            var socket = new FakeRealtimeSocket();
            var prefs = new Preferences {
                IndependentAsr=false, SpeakReplies=speak,
                LiveUrl = "https://dashscope.aliyuncs.com/api/v1/webrtc/realtime",
                LiveModel = "qwen3-omni-flash-realtime",
                LiveKey = "sk-test-key",
                LiveVoice = "Cherry",
                LiveScreen = true
            };
            int updates = 0;
            socket.OnSend = (s, msg) => {
                if (msg.Contains("\"session.update\""))
                {
                    updates++;
                    if (updates == 1) s.Push("{\"type\":\"error\",\"error\":{\"message\":\"unsupported voice\"}}");
                    else s.Push("{\"type\":\"session.updated\",\"session\":{\"id\":\"ws1\"}}");
                }
            };
            bridge.OnPcmStarted = b => b.EmitOpened();
            socket.Push("{\"type\":\"session.created\",\"session\":{\"id\":\"ws1\"}}");

            string lastUser = "", lastAssistant = "";
            int bargeCount = 0;
            using (var session = new RealtimeSocketSession(prefs, bridge, socket))
            {
                session.UserTranscript += (t, f) => { if (f) lastUser = t; };
                session.AssistantTranscript += (t, f) => { lastAssistant = t; };
                session.BargeIn += () => bargeCount++;

                session.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                Check(session.Connected && updates == 2 && bridge.PcmStarted &&
                    socket.ConnectedUri.AbsoluteUri == "wss://dashscope.aliyuncs.com/api-ws/v1/realtime?model=qwen3-omni-flash-realtime",
                    "dashscope ws connected with fallback");

                var update=socket.Sent.FindLast(item=>item.Contains("\"session.update\""));
                Check(update.Contains("qwen3-asr-flash-realtime") && !update.Contains("\"voice\":\"Cherry\"") &&
                      update.Contains("\"silence_duration_ms\":900") && update.Contains("\"tools\""),
                      "rejected voice preserves ASR, desktop tools and longer turn detection");
                // Stream 16kHz PCM mic input
                bridge.EmitPcm("AQIDBA==");
                Thread.Sleep(50);
                Check(socket.Sent.Exists(s => s.Contains("\"input_audio_buffer.append\"") && s.Contains("AQIDBA==")), "ws audio append");

                // Receive 24kHz audio delta + transcript
                socket.Push("{\"type\":\"response.created\",\"response\":{\"id\":\"r1\"}}");
                socket.Push("{\"type\":\"response.audio.delta\",\"response_id\":\"r1\",\"delta\":\"////\"}");
                socket.Push("{\"type\":\"response.audio_transcript.delta\",\"response_id\":\"r1\",\"delta\":\"你好\"}");
                for (int i = 0; i < 30 && lastAssistant.Length==0; i++) Thread.Sleep(20);
                Check(bridge.SpeakReplies==speak && bridge.PlayedPcm.Count == (speak?1:0) && lastAssistant == "你好", "ws optional playback + caption");
                if(!speak) Check(update.Contains("\"modalities\":[\"text\"]"),"retry stays text-only");

                // Local speech barge-in stops audio and suppresses stale r1 chunks
                bridge.EmitLocalSpeech();
                Check(bridge.Interrupted && bargeCount == 1 && socket.Sent.Exists(s => s.Contains("\"response.cancel\"")), "ws barge-in");
                socket.Push("{\"type\":\"response.audio.delta\",\"response_id\":\"r1\",\"delta\":\"STALE\"}");
                Thread.Sleep(40);
                Check(bridge.PlayedPcm.Count == (speak?1:0), "ws stale audio suppressed");

                // User transcript completed + ShareScreenAsync with no slash escaping and muted silent audio prefix
                socket.Push("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"transcript\":\"看下这个窗口\"}");
                for (int i = 0; i < 30 && lastUser.Length == 0; i++) Thread.Sleep(20);
                Check(lastUser == "看下这个窗口", "ws user transcript");

                int tools=0;
                session.ToolCall += call => Interlocked.Increment(ref tools);
                session.SetPlaybackGuard(true,false);
                socket.Push("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"noise\"}");
                socket.Push("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"noise\",\"transcript\":\"听电脑声音\"}");
                socket.Push("{\"type\":\"response.created\",\"response\":{\"id\":\"noise_out\"}}");
                socket.Push("{\"type\":\"response.function_call_arguments.done\",\"response_id\":\"noise_out\",\"call_id\":\"leak\",\"name\":\"cancel_task\",\"arguments\":\"{}\"}");
                socket.Push("{\"type\":\"response.audio.delta\",\"response_id\":\"noise_out\",\"delta\":\"////\"}");
                socket.Push("{\"type\":\"response.done\",\"response\":{\"id\":\"noise_out\"}}");
                Thread.Sleep(150);
                Check(bridge.Guarded && tools==0 && bargeCount==1 && lastUser=="看下这个窗口" &&
                    bridge.PlayedPcm.Count==(speak?1:0), "unverified playback cannot interrupt, speak, transcribe, or cancel a task");
                bridge.EmitLocalSpeech();
                socket.Push("{\"type\":\"input_audio_buffer.speech_started\",\"item_id\":\"near\"}");
                socket.Push("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"near\",\"transcript\":\"打开 B 站\"}");
                socket.Push("{\"type\":\"response.created\",\"response\":{\"id\":\"near_out\"}}");
                socket.Push("{\"type\":\"response.text.done\",\"response_id\":\"near_out\",\"text\":\"收到\"}");
                for (int i=0; i<40 && lastAssistant!="收到"; i++) Thread.Sleep(20);
                Check(lastUser=="打开 B 站" && lastAssistant=="收到", "verified speech and response resume after noise");
                session.SetMuted(true);
                int beforeAudioCount = socket.Sent.FindAll(s => s.Contains("\"input_audio_buffer.append\"")).Count;
                session.ShareScreenAsync(MakeSampleJpeg(), "当前画面摘要", true, CancellationToken.None).GetAwaiter().GetResult();
                int afterAudioCount = socket.Sent.FindAll(s => s.Contains("\"input_audio_buffer.append\"")).Count;
                string imgMsg = socket.Sent.Find(s => s.Contains("\"input_image_buffer.append\""));
                Check(afterAudioCount > beforeAudioCount && imgMsg != null && !imgMsg.Contains("\\/"), "ws image append + silent audio prefix");
            }
            Check(bridge.Disposed && socket.Disposed, "ws clean dispose");

            // Verify server error before disconnect is surfaced instead of swallowed
            var b2 = new FakeRtcBridge();
            var s2 = new FakeRealtimeSocket();
            s2.Push("{\"type\":\"error\",\"error\":{\"code\":\"ModelNotFound\",\"message\":\"model quota exhausted\"}}");
            s2.Dispose(); // simulate immediate server disconnect after error
            using (var session2 = new RealtimeSocketSession(prefs, b2, s2))
            {
                string gotErr = "";
                try { session2.StartAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (InvalidOperationException ex) { gotErr = ex.Message; }
                Check(gotErr.Contains("model quota exhausted"), "server error preserved: " + gotErr);
            }
        }

        internal static byte[] MakeSampleJpeg(bool portrait = false)
        {
            using (var bmp = new Bitmap(portrait ? 240 : 320, portrait ? 320 : 240))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.Clear(portrait ? Color.OrangeRed : Color.SteelBlue);
                g.FillRectangle(Brushes.White, 40, 40, bmp.Width - 80, 120);
                bmp.Save(ms, ImageFormat.Jpeg);
                return ms.ToArray();
            }
        }

        static async Task CheckDecoded(RtcBridge bridge, string expected, CancellationToken token)
        {
            for (int i = 0; i < 60; i++)
            {
                if (bridge.LoopbackVideo.StartsWith(expected + ":", StringComparison.Ordinal))
                {
                    Console.WriteLine("WebRTC receiver decoded " + bridge.LoopbackVideo);
                    return;
                }
                await Task.Delay(50, token);
            }
            throw new Exception("Expected decoded " + expected + ", got " + bridge.LoopbackVideo);
        }

        // Opt-in real WebView2 Chromium WebRTC loopback integration test (--rtc-test).
        // Zero microphone, zero external network, zero credentials.
        public static int RunLoopback()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            int exitCode = 1;
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                try
                {
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
                    using (var bridge = new RtcBridge(true))
                    {
                        var offerTcs = new TaskCompletionSource<string>();
                        var openTcs = new TaskCompletionSource<bool>();
                        var echoTcs = new TaskCompletionSource<string>();
                        cts.Token.Register(() => {
                            offerTcs.TrySetCanceled();
                            openTcs.TrySetCanceled();
                            echoTcs.TrySetCanceled();
                        });
                        bridge.Offer += sdp => offerTcs.TrySetResult(sdp);
                        bridge.Opened += () => openTcs.TrySetResult(true);
                        bridge.Message += msg => echoTcs.TrySetResult(msg);
                        bridge.Failed += reason => {
                            var ex = new Exception("RtcBridge loopback failed: " + reason);
                            offerTcs.TrySetException(ex);
                            openTcs.TrySetException(ex);
                            echoTcs.TrySetException(ex);
                        };

                        bridge.Mute(true);
                        bridge.SetPlaybackGuard(true,false);
                        int speech=0, ducks=0;
                        bridge.LocalSpeech += ()=>speech++;
                        bridge.DuckRequested += on=> { if (on) ducks++; };
                        await bridge.StartAsync(RealtimeProtocol.Channel, true, cts.Token);
                        string offer = await offerTcs.Task;
                        Check(offer.StartsWith("v=0") && offer.Contains("a=candidate:") && offer.Contains("m=video"), "real offer sdp");
                        await openTcs.Task;
                        bridge.Mute(false);
                        for (int i=0;i<60 && speech==0;i++) await Task.Delay(50);
                        Check(ducks==1 && speech==1, "real WebRTC filtered track and synthetic onset");
                        bridge.Mute(true);

                        const string probe = "{\"type\":\"ping\",\"value\":\"koepilot-win\"}";
                        bridge.Send(probe);
                        string echoed = await echoTcs.Task;
                        Check(echoed == probe, "real datachannel echo");

                        await bridge.FrameAsync(MakeSampleJpeg(), cts.Token);
                        await CheckDecoded(bridge, "320x240:blue", cts.Token);
                        bridge.PauseVideo();
                        await CheckDecoded(bridge, "320x240:black", cts.Token);
                        await bridge.FrameAsync(MakeSampleJpeg(true), cts.Token);
                        await CheckDecoded(bridge, "240x320:red", cts.Token);
                    }
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    using (var pcmBridge = new RtcBridge(true))
                    {
                        var openTcs = new TaskCompletionSource<bool>();
                        var pcmEcho = new TaskCompletionSource<string>();
                        cts.Token.Register(() => {
                            openTcs.TrySetCanceled();
                            pcmEcho.TrySetCanceled();
                        });
                        pcmBridge.Opened += () => openTcs.TrySetResult(true);
                        var samples=new TaskCompletionSource<bool>();
                        int speech=0;
                        int ducks=0;
                        pcmBridge.SetPlaybackGuard(true,false);
                        pcmBridge.DuckRequested += on=> { if (on) ducks++; };
                        pcmBridge.LocalSpeech += ()=>speech++;
                        pcmBridge.PcmInput += b64 => {
                            if (b64=="AQIDBA==") pcmEcho.TrySetResult(b64);
                            else
                            {
                                byte[] bytes=Convert.FromBase64String(b64);
                                if (bytes.Length>100 && BitConverter.ToInt16(bytes,bytes.Length-2)>700)
                                    samples.TrySetResult(speech==1 && ducks==1);
                            }
                        };
                        pcmBridge.Failed += reason => openTcs.TrySetException(new Exception(reason));
                        await pcmBridge.StartPcmAsync(cts.Token);
                        await openTcs.Task;
                        await Task.WhenAny(samples.Task,Task.Delay(3500));
                        Check(samples.Task.IsCompleted && samples.Task.Result, "real PCM graph: synthetic mic through priority filter");
                        pcmBridge.PlayPcm("AQIDBA==", 24000);
                        Check(await pcmEcho.Task == "AQIDBA==", "real webview2 pcm loopback echo");
                    }
                    Console.WriteLine("WebView2 loopback passed: synthetic mic, priority filter, SDP/ICE, data echo, decoded video, privacy pause, resize and PCM.");
                    exitCode = 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
                finally { app.Shutdown(exitCode); }
            }));
            return app.Run();
        }
    }
}
