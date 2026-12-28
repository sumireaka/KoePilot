using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal sealed class AsrFixture
    {
        internal readonly FakeRealtimeSocket Omni = new FakeRealtimeSocket();
        internal readonly FakeRtcBridge Bridge = new FakeRtcBridge();
        internal FakeRealtimeSocket Asr;
        internal bool Reject;
        internal string Ticket;
        readonly JavaScriptSerializer json = new JavaScriptSerializer();

        internal AsrFixture()
        {
            Bridge.OnPcmStarted = b => b.EmitOpened();
            Omni.Push("{\"type\":\"session.created\"}");
            Omni.OnSend = (s, raw) => {
                if (raw.Contains("session.update")) s.Push("{\"type\":\"session.updated\"}");
            };
        }

        FakeRealtimeSocket Open()
        {
            Asr = new FakeRealtimeSocket();
            Asr.OnSend = (s, raw) => {
                if (!raw.Contains("run-task")) return;
                var body = json.Deserialize<Dictionary<string, object>>(raw);
                Ticket = (string)((Dictionary<string, object>)body["header"])["task_id"];
                s.Push(json.Serialize(new { header = new { task_id = Ticket,
                    @event = Reject ? "task-failed" : "task-started" } }));
            };
            return Asr;
        }

        internal RealtimeSocketSession Session(int silence = 900)
        {
            return new RealtimeSocketSession(new Preferences {
                LiveUrl = "https://dashscope.aliyuncs.com", LiveKey = "test-only",
                LiveModel = "qwen3.5-omni-flash-realtime", LiveScreen = true,
                LiveSilenceMs = silence
            }, Bridge, Omni, asrFactory: Open);
        }

        internal void Say(int sentence, string text, bool final = true, bool heartbeat = false, string ticket = null, int? begin = null, int? end = null)
        {
            Asr.Push(json.Serialize(new {
                header = new { task_id = ticket ?? Ticket, @event = "result-generated" },
                payload = new { output = new { sentence = new {
                    sentence_id = sentence, text = text, sentence_end = final, heartbeat = heartbeat, begin_time = begin, end_time = end
                } } }
            }));
        }
    }

    internal static class StreamingAsrTests
    {
        static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception("Standalone ASR: " + description);
        }

        public static void Run()
        {
            var p = new Preferences { LiveModel = "m", LiveUrl = "https://dashscope.aliyuncs.com" };
            Check(StreamingAsr.Enabled(p) && p.LiveSilenceMs == 900, "migration defaults");
            foreach (string url in new[] { "wss://dashscope.aliyuncs.com.fake.test", "wss://127.0.0.1",
                    "wss://dashscope.aliyuncs.com:9000", "ws://dashscope.aliyuncs.com", "https://dashscope-intl.aliyuncs.com" })
            {
                p.LiveUrl = url;
                Check(!StreamingAsr.Enabled(p), "must not forward another endpoint's credentials");
            }
            p.LiveSilenceMs = 1;
            p.Normalize();
            Check(p.LiveSilenceMs == 900, "invalid interval reset");
            p.LiveSilenceMs = 1500;
            p.IndependentAsr = false;
            var other = new Preferences();
            ModelProfile.FromPreferences(p).ApplyTo(other);
            Check(!other.IndependentAsr && other.LiveSilenceMs == 1500, "profile roundtrip");

            var f = new AsrFixture();
            int finals = 0, notices = 0, starts = 0, stops = 0, partials = 0;
            string partial = "", words = "";
            using (var s = f.Session(1200))
            {
                s.UserTranscript += (t, done) => {
                    if (done) { words = t; Interlocked.Increment(ref finals); }
                    else { partial = t; Interlocked.Increment(ref partials); }
                };
                s.Notice += msg => Interlocked.Increment(ref notices);
                s.SpeechStarted += () => Interlocked.Increment(ref starts);
                s.SpeechStopped += () => Interlocked.Increment(ref stops);
                s.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                string run = f.Asr.Sent.Single();
                Check(run.Contains(StreamingAsr.Model) && run.Contains("\"max_sentence_silence\":1200") &&
                      run.Contains("\"language_hints\":[\"zh\"]") && run.Contains("\"keep_dialect\":false") &&
                      f.Asr.ConnectedUri.AbsoluteUri == "wss://dashscope.aliyuncs.com/api-ws/v1/inference", "run-task");
                string update = f.Omni.Sent.Single();
                Check(update.Contains("\"turn_detection\":null") && !update.Contains("input_audio_transcription")
                      && update.Contains("\"tools\""), "manual Omni mode");
                f.Bridge.EmitPcm("AQIDBA==");
                Check(f.Asr.Audio.Count == 1 && f.Asr.Audio[0].SequenceEqual(new byte[] {1,2,3,4}) &&
                      f.Omni.Sent.Count == 1 && f.Omni.Audio.Count == 0, "exclusive binary mic path");

                s.SetPlaybackGuard(true, false);
                f.Omni.Push("{\"type\":\"conversation.item.input_audio_transcription.completed\",\"transcript\":\"听电脑声音\"}");
                f.Omni.Push("{\"type\":\"conversation.item.input_audio_transcription.failed\"}");
                f.Asr.Push("{\"header\":{\"event\":\"result-generated\"}}");
                f.Say(0, "听电脑声音");
                f.Say(99, "");
                f.Say(1, "视频对白", true, true);
                Thread.Sleep(80);
                Check(finals == 0 && notices == 0 && starts == 0, "no speaker or Omni turns");
                f.Bridge.EmitLocalSpeech();
                f.Say(2, "请高", false);
                f.Say(2, "请告诉我", false);
                Check(SpinWait.SpinUntil(() => partials == 2, 1500) && partial == "请告诉我" && finals == 0 &&
                      f.Omni.Sent.Count == 1, "partial text replaces, no partial request");
                s.SetPlaybackGuard(false, false);
                s.SetPlaybackGuard(true, false);
                s.SendLiveFrameAsync(new byte[]{255,216,255,217}, CancellationToken.None).Wait();
                f.Say(2, "请告诉我图片是什么颜色。");
                f.Say(2, "重复");
                f.Say(3, "听电脑声音");
                Check(SpinWait.SpinUntil(() => f.Omni.Sent.Count >= 6, 1500), "missing final response");
                Thread.Sleep(70);
                Check(finals == 1 && starts == 1 && stops == 1 && notices == 0 &&
                      words == "请告诉我图片是什么颜色。" && f.Omni.Sent.Count == 6 &&
                      f.Omni.Sent[1].Contains("input_audio_buffer.append") && !f.Omni.Sent[1].Contains("AQIDBA==") &&
                      f.Omni.Sent[2].Contains("input_image_buffer.append") && f.Omni.Sent[3].Contains("input_audio_buffer.commit") &&
                      f.Omni.Sent[4].Contains(words) && f.Omni.Sent[5].Contains("response.create"), "one manual image + text turn");
                f.Bridge.EmitLocalSpeech();
                f.Say(4, "听电脑声音");
                Check(SpinWait.SpinUntil(() => finals == 2, 1500) && f.Omni.Sent.Count == 6, "explicit listen stays local");
                s.SetPlaybackGuard(false, false);
                f.Say(5, "打开", false);
                Check(SpinWait.SpinUntil(() => partials == 3, 1500), "unfinished input");
                var old = f.Asr;
                var oldTicket = f.Ticket;
                s.SetMuted(true);
                f.Bridge.EmitPcm("AQIDBA==");
                Check(old.Disposed && old.Sent.Last().Contains("finish-task") && old.Audio.Count == 1, "mute closes mic task");
                s.SetMuted(false);
                Check(old != f.Asr && oldTicket != f.Ticket, "fresh task on unmute");
                s.SendLiveFrameAsync(new byte[]{255,216,255,217}, CancellationToken.None).Wait();
                s.PauseScreen();
                f.Say(5, "打开浏览器", true, false, oldTicket);
                f.Say(0, "今天怎么样");
                Check(SpinWait.SpinUntil(() => f.Omni.Sent.Count >= 8, 1500) && finals == 3 && words == "今天怎么样",
                    "old task ignored, sentence ids reusable");
                Check(f.Omni.Sent[6].Contains("今天怎么样") && f.Omni.Sent[7].Contains("response.create"),
                    "unavailable screen drops deferred JPEG before the next ASR turn");
                f.Say(1, "删除", false);
                Check(SpinWait.SpinUntil(() => partials == 4, 1500), "interim");
                f.Say(1, "");
                Check(SpinWait.SpinUntil(() => notices == 1, 1500) && finals == 3, "empty final cannot promote uncertain partial");

                // Unexpected mid-call ASR task disconnect auto-reconnects without dropping the Realtime call!
                var droppedAsr = f.Asr;
                string droppedTicket = f.Ticket;
                droppedAsr.Push("{\"header\":{\"task_id\":\"" + droppedTicket + "\",\"event\":\"task-failed\"}}");
                Check(SpinWait.SpinUntil(() => f.Asr != droppedAsr && notices >= 2, 1500) && s.Connected,
                    "mid-call ASR drop auto-reconnected cleanly");
                f.Say(0, "继续执行任务");
                Check(SpinWait.SpinUntil(() => finals == 4, 1500) && words == "继续执行任务",
                    "fresh ASR session delivers speech after auto-reconnect");
            }
            Check(f.Asr.Disposed && f.Omni.Disposed && f.Bridge.Disposed, "cleanup");
            var failure = new AsrFixture { Reject = true };
            using (var s = failure.Session())
            {
                bool rejected = false;
                try { s.StartAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (InvalidOperationException ex) { rejected = ex.Message.Contains("独立识别"); }
                Check(rejected && !failure.Bridge.PcmStarted && failure.Asr.Disposed, "permission failure before mic capture");
            }
            Console.WriteLine("Standalone Mandarin ASR: isolated PCM, gate, replacement, final, vision, mute, profiles and startup failure passed.");
        }
    }
}
