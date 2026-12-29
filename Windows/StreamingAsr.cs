using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // One recognizer per unmuted interval. It receives only the filtered PCM from
    // the existing WebView2 mic graph. Neither desktop frames nor loopback enter it.
    internal sealed class StreamingAsr : IDisposable
    {
        internal const string Model = "qwen-audio-3.1-asr-flash-streaming";
        internal const int DefaultSilenceMs = 900;
        internal static readonly int[] Pauses = { 600, 900, 1200, 1500 };
        internal static int Silence(int ms) { return Array.IndexOf(Pauses, ms) < 0 ? DefaultSilenceMs : ms; }

        internal static bool Enabled(Preferences p)
        {
            return p.IndependentAsr && p.LiveReady() && Supports(p.LiveUrl, p.LiveOpenAI);
        }

        internal static bool Supports(string url, bool openAI)
        {
            Uri uri;
            return !openAI && Uri.TryCreate(url, UriKind.Absolute, out uri) &&
                (uri.Scheme == "https" || uri.Scheme == "wss") && uri.IsDefaultPort &&
                uri.UserInfo.Length == 0 && uri.Host == "dashscope.aliyuncs.com";
        }

        internal static string ModelFor(Preferences p)
        {
            if (!p.LiveReady()) return "";
            if (Enabled(p)) return Model;
            if (RealtimeProtocol.UsesDashScopeWebSocket(p.LiveUrl, p.LiveOpenAI)) return "qwen3-asr-flash-realtime";
            return p.LiveOpenAI ? "gpt-4o-mini-transcribe" : "webrtc";
        }

        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        readonly string id = Guid.NewGuid().ToString("N");
        readonly IRealtimeSocket wire;
        readonly CancellationTokenSource life = new CancellationTokenSource();
        readonly Func<float[], bool> matchOwner;
        readonly Action<string> speakerDecision;
        readonly SentenceAudio audio;
        readonly LocalPCMOnsetTracker onset = new LocalPCMOnsetTracker();
        readonly AudioInputGuardPolicy typingGuard = new AudioInputGuardPolicy();
        internal LiveTelemetry Telemetry { get; set; }
        internal event Action PendingSpeech;
        int lastBridgeOnset;
        bool started;
        volatile bool closed;
        internal Task Ready { get; private set; }

        internal StreamingAsr(IRealtimeSocket wire, Preferences prefs, Func<float[],bool> matchOwner=null, Action<string> speakerDecision=null)
        {
            if (!Enabled(prefs)) throw new ArgumentException("当前实时服务不支持独立普通话识别。");
            this.wire = wire;
            this.matchOwner = matchOwner;
            this.speakerDecision = speakerDecision;
            if (matchOwner != null) audio = new SentenceAudio();
            Ready = OpenAsync(prefs.LiveKey, Silence(prefs.LiveSilenceMs));
        }

        string Run(int silence)
        {
            return json.Serialize(new {
                header = new { action = "run-task", task_id = id, streaming = "duplex" },
                payload = new {
                    task_group = "audio", task = "asr", function = "recognition", model = Model,
                    parameters = new {
                        format = "pcm", sample_rate = 16000, language_hints = new[] { "zh" },
                        keep_dialect = false, max_sentence_silence = silence, heartbeat = true,
                        vocabulary = new Dictionary<string, int> {
                            { "KoePilot", 2 }, { "哔哩哔哩", 2 }, { "记事本", 2 }, { "浏览器", 2 }
                        }
                    },
                    input = new { }
                }
            });
        }

        async Task OpenAsync(string key, int silence)
        {
            var token = life.Token;
            life.CancelAfter(8500);
            try
            {
                await wire.ConnectAsync(new Uri("wss://dashscope.aliyuncs.com/api-ws/v1/inference"), key, token);
                await wire.SendTextAsync(Run(silence), token);
                var message = Decode(await wire.ReceiveTextAsync(token));
                if (Event(message) != "task-started") throw new InvalidOperationException();
                token.ThrowIfCancellationRequested();
                life.CancelAfter(Timeout.Infinite);
                started = true;
            }
            catch (Exception)
            {
                if (closed) throw new OperationCanceledException();
                throw new InvalidOperationException("千问 3.1 独立识别未接通。请检查百炼额度、模型权限和网络，或在实时通话设置中关闭独立识别。");
            }
        }

        internal void MarkSpeech()
        {
            lastBridgeOnset = Environment.TickCount;
            if (audio!=null) audio.MarkSpeech();
        }
        internal bool HasMicOnset { get { return audio!=null && audio.HadSpeech; } }
        int? lastPartial;
        internal bool RecognizingSpeech
        {
            get { return onset.IsSpeaking || lastPartial.HasValue && unchecked((uint)(Environment.TickCount-lastPartial.Value)) < 5000; }
        }

        internal async Task SendAsync(string pcm)
        {
            await Ready;
            if (closed) return;
            var bytes=Convert.FromBase64String(pcm);
            // Only a fallback for a missed bridge onset. A PCM peak can hold
            // actions but never grants microphone provenance or speaker approval.
            double rms = LocalPCMOnsetTracker.ComputeRmsFromPcm16(bytes,bytes.Length);
            var detected = onset.Process(rms,VoiceOnsetSceneTimeline.NowNs());
            if (detected.HasValue && (lastBridgeOnset==0 || unchecked((uint)(Environment.TickCount-lastBridgeOnset))>600) &&
                typingGuard.Evaluate(false,false,InputHook.SecondsSincePhysicalKeyDown(),InputHook.SecondsSinceSyntheticKeyDown())
                    == AudioSuppressionReason.None && PendingSpeech != null) PendingSpeech();
            if(audio!=null) audio.Append(bytes);
            await wire.SendBinaryAsync(bytes, life.Token);
            if (Telemetry != null) Telemetry.AsrPcmSent(bytes.Length);
        }

        // WebSocket frames may be fragmented. IRealtimeSocket assembles complete
        // JSON messages. Heartbeats and interim replacements are never commands.
        internal async Task ListenAsync(Action<RealtimeEvent> receive)
        {
            var token = life.Token;
            while (!closed)
            {
                var raw = await wire.ReceiveTextAsync(token);
                if (closed) return;
                var msg = Decode(raw);
                var kind = Event(msg);
                if (kind == "task-failed" || kind == "task-finished") throw new InvalidOperationException();
                if (kind != "result-generated") continue;
                var sentence = Child(Child(Child(msg, "payload"), "output"), "sentence");
                if (sentence == null || Flag(sentence, "heartbeat")) continue;
                string number = Field(sentence, "sentence_id");
                if (number.Length == 0) continue;
                bool final = Flag(sentence, "sentence_end");
                string text = RealtimeProtocol.SanitizeText(Field(sentence, "text"), 2000, true);
                if (!final && text.Length == 0) continue;
                lastPartial = final ? (int?)null : Environment.TickCount;
                // Do not surface even a partial, speech onset or an empty ASR
                // error until the exact audio for this sentence is authenticated.
                if (matchOwner != null)
                {
                    if (!final) continue;
                    int startMs,endMs;
                    bool timed = Int32.TryParse(Field(sentence,"end_time"),out endMs);
                    // An empty final ends a local speech onset without creating a
                    // transcript turn. Tell the panel so a paused task resumes.
                    if (text.Length == 0)
                    {
                        if ((!timed || !audio.HasLaterOnset(endMs)) && speakerDecision != null) speakerDecision("empty");
                        continue;
                    }
                    float[] samples=null;
                    if (timed && Int32.TryParse(Field(sentence,"begin_time"),out startMs))
                        samples=audio.Take(startMs,endMs);
                    string verdict="missing_audio";
                    if(samples!=null)
                    {
                        try {verdict=await Task.Run(()=>matchOwner(samples),token) ? "accepted" : "not_matched";}
                        catch (OperationCanceledException) {return;}
                        catch (Exception) {verdict="model_error";}
                        finally {Array.Clear(samples,0,samples.Length);}
                    }
                    if(closed || token.IsCancellationRequested) return;
                    // A second local onset may arrive during inference. Never let
                    // an older verdict reopen the gate or run a superseded action.
                    // A verified explicit stop is still binding.
                    if (timed && audio.HasLaterOnset(endMs) &&
                        !(verdict=="accepted" && (SkydiveVoice.IsStopCommand(text) ||
                          SpokenRevision.Finish(text) || AgentIntent.Pause(text) || AgentIntent.DuringTask(text)=="cancel")))
                        continue;
                    if(speakerDecision!=null) speakerDecision(verdict);
                    if(verdict!="accepted") continue;
                }
                receive(new RealtimeEvent {
                    ItemId = id + "/" + number, Text = text,
                    Kind = !final ? RealtimeEventKind.UserTranscriptReplace :
                        text.Length == 0 ? RealtimeEventKind.UserTranscriptFailed : RealtimeEventKind.UserTranscriptDone
                });
            }
        }

        Dictionary<string, object> Decode(string raw)
        {
            if (String.IsNullOrEmpty(raw)) throw new InvalidOperationException();
            return json.Deserialize<Dictionary<string, object>>(raw);
        }

        string Event(Dictionary<string, object> msg)
        {
            var header = Child(msg, "header");
            return Field(header, "task_id") == id ? Field(header, "event") : "";
        }

        static Dictionary<string, object> Child(Dictionary<string, object> obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }
        static string Field(Dictionary<string, object> obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? Convert.ToString(value) : "";
        }
        static bool Flag(Dictionary<string, object> obj, string key)
        {
            object value;
            return obj.TryGetValue(key, out value) && Object.Equals(value, true);
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            if(audio!=null) audio.Clear();
            var unused = FinishAsync();
        }

        async Task FinishAsync()
        {
            try
            {
                if (started)
                {
                    life.CancelAfter(500);
                    await wire.SendTextAsync(json.Serialize(new {
                        header = new { action = "finish-task", task_id = id, streaming = "duplex" },
                        payload = new { input = new { } }
                    }), life.Token).ConfigureAwait(false);
                }
            }
            catch (Exception) { }
            finally
            {
                life.Cancel();
                wire.Dispose();
                life.Dispose();
            }
        }
    }

    // Align provider milliseconds to the bytes actually sent (after the
    // bounded PCM queue). A separate timeline is created for each socket.
    internal sealed class SentenceAudio
    {
        const int BytesPerMs=32;
        readonly byte[] ring=new byte[45000*BytesPerMs];
        long total,used;
        readonly Queue<long> onsets=new Queue<long>();
        internal bool HasLaterOnset(int endMs)
        {
            lock (ring)
            {
                if (endMs <= 0) return false;
                long end = (long)endMs * BytesPerMs;
                foreach (long onset in onsets) if (onset >= end) return true;
                return false;
            }
        }
        internal bool HadSpeech { get; private set; }
        internal void MarkSpeech()
        {
            lock(ring)
            {
                onsets.Enqueue(total);
                if(onsets.Count>160) onsets.Dequeue();
            }
        }
        internal void Append(byte[] bytes)
        {
            lock(ring)
            {
                int offset=0;
                while(offset<bytes.Length)
                {
                    int pos=(int)(total%ring.Length);
                    int n=Math.Min(bytes.Length-offset,ring.Length-pos);
                    Buffer.BlockCopy(bytes,offset,ring,pos,n);
                    total+=n;
                    offset+=n;
                }
            }
        }
        internal float[] Take(int begin,int end)
        {
            if(begin<0 || end<=begin || end-begin>30000) return null;
            long start=(long)begin*BytesPerMs, stop=(long)end*BytesPerMs;
            lock(ring)
            {
                if(start<total-ring.Length || start<used || stop>total) return null;
                int len=(int)(stop-start), pos=(int)(start%ring.Length);
                byte[] bytes=new byte[len];
                int first=Math.Min(len,ring.Length-pos);
                Buffer.BlockCopy(ring,pos,bytes,0,first);
                if(first<len) Buffer.BlockCopy(ring,0,bytes,first,len-first);
                // Local detection can lead server VAD by a few audio blocks.
                // Consume each onset once, even if that speaker is rejected.
                HadSpeech=false;
                while(onsets.Count>0 && onsets.Peek()<stop)
                {
                    long tick=onsets.Dequeue();
                    if(tick>=start-700*BytesPerMs && tick>=used) HadSpeech=true;
                }
                used=stop;
                var samples=Voiceprint.Decode(bytes,0,len);
                Array.Clear(bytes,0,len);
                return samples;
            }
        }
        internal void Clear()
        {
            lock(ring) {Array.Clear(ring,0,ring.Length); total=used=0; onsets.Clear(); HadSpeech=false;}
        }
    }
}
