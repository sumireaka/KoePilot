using System;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    internal interface ILiveSession : IDisposable
    {
        bool Connected { get; }
        bool Muted { get; }
        bool FiltersPlayback { get; }
        bool MicrophoneSilent { get; }
        bool ScreenSharingActive { get; }
        string LastUserUtterance { get; }
        LivePhase Phase { get; }
        event Action<LivePhase, string> PhaseChanged;
        event Action<string, bool> UserTranscript;
        event Action<string, bool> AssistantTranscript;
        event Action<LiveToolCall> ToolCall;
        event Action SpeechStarted;
        event Action SpeechStopped;
        event Action BargeIn;
        event Action<string> Notice;
        event Action<string> Closed;
        Task StartAsync(CancellationToken token);
        void SetMuted(bool muted);
        void SetPlaybackGuard(bool active, bool listening);
        event Action<bool> DuckRequested;
        event Action MicrophoneDetected;
        // Local voice activity can suspend input, but cannot authorize a command.
        event Action LocalSpeech;
        void AbandonInput();
        void Interrupt();
        void SendText(string text);
        void SendRawEvent(string json);
        void PauseScreen();
        Task SendLiveFrameAsync(byte[] jpeg, CancellationToken token);
        Task ShareScreenAsync(byte[] jpeg, string summary, bool requestReply, CancellationToken token);
        void ShareContext(string summary, bool requestReply);
    }

    internal interface IRealtimeSocket : IDisposable
    {
        Task ConnectAsync(Uri endpoint, string apiKey, CancellationToken token);
        Task SendTextAsync(string json, CancellationToken token);
        Task SendBinaryAsync(byte[] pcm, CancellationToken token);
        Task<string> ReceiveTextAsync(CancellationToken token);
    }

    internal sealed class ManagedRealtimeSocket : IRealtimeSocket
    {
        const int MaxFrameBytes = 4 * 1024 * 1024;
        readonly ClientWebSocket socket = new ClientWebSocket();
        readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);

        public async Task ConnectAsync(Uri endpoint, string apiKey, CancellationToken token)
        {
            socket.Options.Proxy = endpoint.IsLoopback ? null : WebRequest.DefaultWebProxy;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            string key = (apiKey ?? "").Trim();
            if (key.Length > 0)
                socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
            try
            {
                await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
            }
            catch (WebSocketException ex)
            {
                string msg = ex.Message ?? "";
                if (msg.Contains("401") || msg.Contains("403"))
                    throw new InvalidOperationException("实时语音鉴权失败（HTTP 401/403），请检查 API Key 和模型开通权限。");
                if (msg.Contains("404"))
                    throw new InvalidOperationException("未找到实时语音接口（HTTP 404），请检查服务地址与模型 ID。");
                if (msg.Contains("429"))
                    throw new InvalidOperationException("实时语音请求过于频繁或额度不足（HTTP 429），请稍后重试。");
                string inner = ex.InnerException != null ? RealtimeProtocol.RedactError(ex.InnerException.Message) : "";
                string detail = inner.Length > 0 ? inner : RealtimeProtocol.RedactError(ex.Message);
                throw new InvalidOperationException("无法建立实时语音 WebSocket 连接（" + ex.WebSocketErrorCode +
                    (detail.Length > 0 ? "：" + detail : "") + "）。");
            }
        }

        public Task SendTextAsync(string json, CancellationToken token)
        {
            return SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, token);
        }

        public Task SendBinaryAsync(byte[] pcm, CancellationToken token)
        {
            return SendAsync(pcm, WebSocketMessageType.Binary, token);
        }

        async Task SendAsync(byte[] bytes, WebSocketMessageType type, CancellationToken token)
        {
            await sendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes), type, true, token).ConfigureAwait(false);
            }
            finally { sendLock.Release(); }
        }

        public async Task<string> ReceiveTextAsync(CancellationToken token)
        {
            var buffer = new byte[16384];
            using (var ms = new MemoryStream())
            {
                try
                {
                    while (true)
                    {
                        WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            string desc = RealtimeProtocol.RedactError(result.CloseStatusDescription ?? socket.CloseStatusDescription ?? "");
                            string code = result.CloseStatus.HasValue ? ((int)result.CloseStatus.Value).ToString() : "";
                            string detail = code.Length > 0 || desc.Length > 0
                                ? "（" + code + (code.Length > 0 && desc.Length > 0 ? "：" : "") + desc + "）"
                                : "";
                            throw new InvalidOperationException("百炼实时服务端关闭了连接" + detail + "。");
                        }
                        if (ms.Length + result.Count > MaxFrameBytes)
                            throw new InvalidOperationException("实时语音消息过大，已断开连接。");
                        ms.Write(buffer, 0, result.Count);
                        if (result.EndOfMessage)
                            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    }
                }
                catch (WebSocketException ex)
                {
                    string desc = RealtimeProtocol.RedactError(socket.CloseStatusDescription ?? "");
                    string inner = ex.InnerException != null ? RealtimeProtocol.RedactError(ex.InnerException.Message) : "";
                    string msg = RealtimeProtocol.RedactError(ex.Message);
                    string detail = desc.Length > 0 ? desc : (inner.Length > 0 ? inner : msg);
                    if (detail.Length > 0)
                        throw new InvalidOperationException("百炼实时语音连接中断（" + ex.WebSocketErrorCode + "：" + detail + "）。");
                    throw new InvalidOperationException("百炼实时语音连接中断（" + ex.WebSocketErrorCode + "）。");
                }
            }
        }

        public void Dispose()
        {
            try
            {
                if (socket.State == WebSocketState.Open) socket.Abort();
            }
            catch (Exception) { }
            socket.Dispose();
            sendLock.Dispose();
        }
    }

    // Full-duplex DashScope Qwen-Omni-Realtime WebSocket session (`wss://{host}/api-ws/v1/realtime?model=...`).
    // Uses sandboxed WebView2 PCM mode for Chromium AEC/NS/AGC mic capture (16kHz PCM16),
    // low-latency 24kHz PCM16 playback, and instant barge-in audio cutoff.
    internal sealed class RealtimeSocketSession : ILiveSession
    {
        static readonly string SilentAudioChunk = Convert.ToBase64String(new byte[8000]);

        readonly Preferences prefs;
        readonly IRtcBridge bridge;
        readonly IRealtimeSocket socket;
        readonly Func<IRealtimeSocket> asrFactory;
        readonly bool independent;
        StreamingAsr recognizer;
        internal Func<string> VoicePrompt;
        internal Func<float[],bool> MatchOwner;
        internal Action<string> SpeakerDecision;
        byte[] pendingFrame;
        int frameTick;
        int inputSerial;
        int asrReconnectAttempts;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly TranscriptGate transcriptGate=new TranscriptGate();
        public void AbandonInput()
        {
            inputSerial++;
            transcriptGate.Abandon();
            if (independent && Connected && !Muted) RestartRecognizer();
        }
        public void SetPlaybackGuard(bool active, bool listening)
        {
            transcriptGate.GuardPlayback(active);
            bridge.SetPlaybackGuard(active, listening);
        }
        public event Action<bool> DuckRequested
        {
            add { bridge.DuckRequested += value; }
            remove { bridge.DuckRequested -= value; }
        }
        public event Action MicrophoneDetected;
        public event Action LocalSpeech;
        internal bool RecognizingSpeech { get { return recognizer != null && recognizer.RecognizingSpeech; } }
        readonly StringBuilder assistantBuffer = new StringBuilder();
        readonly System.Collections.Generic.HashSet<string> handledToolCalls = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        readonly object pcmGate = new object();
        readonly System.Collections.Generic.Queue<string> pcmQueue = new System.Collections.Generic.Queue<string>();
        const int MaxQueuedPcmChunks = 24;
        readonly bool guideOnly;
        readonly string appSummary;
        readonly string memorySummary;

        TaskCompletionSource<bool> sessionCreatedTcs;
        TaskCompletionSource<bool> sessionUpdatedTcs;
        TaskCompletionSource<bool> bridgeOpenTcs;
        CancellationTokenRegistration callerReg;

        int lastLocalBargeTick;
        bool pcmPumping;
        bool started, disposed, closedRaised, sentSessionUpdate, configured, retriedNoTools, retriedDefaultAudio, retriedSpeakModality, retriedMinimal, responseActive, suppressing, sentAnyAudio;
        string activeResponseId = "";
        string suppressedResponseId;
        string lastServerError = "";

        internal LiveTelemetry Telemetry { get; set; }
        public bool Connected { get; private set; }
        public bool Muted { get; private set; }
        public bool FiltersPlayback { get { return bridge.FiltersPlayback; } }
        public bool MicrophoneSilent { get { return bridge.MicrophoneSilent; } }
        internal string AudioHealthState { get { var rtc = bridge as RtcBridge; return rtc == null ? "" : rtc.AudioHealthState ?? ""; } }
        public bool ScreenSharingActive { get { return Connected && prefs.LiveScreen; } }
        public string LastUserUtterance { get; private set; }
        public LivePhase Phase { get; private set; }

        public event Action<LivePhase, string> PhaseChanged;
        public event Action<string, bool> UserTranscript;
        public event Action<string, bool> AssistantTranscript;
        public event Action<LiveToolCall> ToolCall;
        public event Action SpeechStarted;
        public event Action SpeechStopped;
        public event Action BargeIn;
        public event Action<string> Notice;
        public event Action<string> Closed;

        public RealtimeSocketSession(Preferences prefs, bool guideOnly = false, string appSummary = "", string memorySummary = "")
            : this(prefs, new RtcBridge(), new ManagedRealtimeSocket(), guideOnly, appSummary, memorySummary) { }

        internal RealtimeSocketSession(Preferences prefs, IRtcBridge bridge, IRealtimeSocket socket,
            bool guideOnly = false, string appSummary = "", string memorySummary = "",
            Func<IRealtimeSocket> asrFactory = null)
        {
            if (prefs == null) throw new ArgumentNullException("prefs");
            if (bridge == null) throw new ArgumentNullException("bridge");
            if (socket == null) throw new ArgumentNullException("socket");
            this.prefs = prefs;
            this.bridge = bridge;
            bridge.SpeakReplies = prefs.SpeakReplies;
            this.socket = socket;
            this.asrFactory = asrFactory ?? (() => new ManagedRealtimeSocket());
            independent = StreamingAsr.Enabled(prefs);
            this.guideOnly = guideOnly;
            this.appSummary = appSummary ?? "";
            this.memorySummary = memorySummary ?? "";
            LastUserUtterance = "";
            Phase = LivePhase.Connecting;
        }

        static TaskCompletionSource<bool> Completion()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public async Task StartAsync(CancellationToken token)
        {
            var realBridge = bridge as RtcBridge;
            if (realBridge != null) realBridge.Telemetry = Telemetry;
            token.ThrowIfCancellationRequested();
            if (started || disposed) throw new InvalidOperationException("请重新发起实时通话。");
            if (!prefs.LiveReady()) throw new InvalidOperationException("请先在模型设置中填写实时通话服务和模型 ID。");

            Uri endpoint = RealtimeProtocol.WebSocketEndpoint(prefs.LiveUrl, prefs.LiveModel);
            if (!endpoint.IsLoopback && String.IsNullOrEmpty(prefs.LiveKey))
                throw new InvalidOperationException("请先填写实时服务的 API Key。");

            started = true;
            CancellationToken life = lifetime.Token;
            sessionCreatedTcs = Completion();
            sessionUpdatedTcs = Completion();
            bridgeOpenTcs = Completion();
            callerReg = token.Register(Dispose);

            bridge.Opened += OnBridgeOpened;
            bridge.Failed += OnBridgeFailed;
            bridge.LocalSpeech += OnLocalSpeech;
            bridge.PcmInput += OnPcmInput;

            SetPhase(LivePhase.Connecting, "正在连接百炼实时通道…");
            try
            {
                await socket.ConnectAsync(endpoint, prefs.LiveKey, life);
                if (disposed || life.IsCancellationRequested) throw new OperationCanceledException();

                var receiveLoop = RunReceiveLoopAsync(life);
                await Task.WhenAny(sessionCreatedTcs.Task, Task.Delay(1200, life));
                if (sessionCreatedTcs.Task.IsFaulted) await sessionCreatedTcs.Task;
                if (disposed || life.IsCancellationRequested) throw new OperationCanceledException();

                SetPhase(LivePhase.Connecting, "正在配置实时会话…");
                sentSessionUpdate = true;
                await socket.SendTextAsync(
                    RealtimeProtocol.BuildDashScopeWsSessionUpdate(prefs.LiveVoice, prefs.LiveScreen, true, true, guideOnly, appSummary, memorySummary, false, prefs.SpeakReplies, independent, prefs.LiveSilenceMs, prefs.CustomInstructions),
                    life);

                var updated = await Task.WhenAny(sessionUpdatedTcs.Task, Task.Delay(8000, life));
                if (sessionUpdatedTcs.Task.IsFaulted) await sessionUpdatedTcs.Task;
                if (disposed || life.IsCancellationRequested) throw new OperationCanceledException();
                if (updated != sessionUpdatedTcs.Task)
                    throw new TimeoutException("等待实时会话配置确认超时，请核对模型是否支持实时语音。");
                await sessionUpdatedTcs.Task;
                configured = true;
                lastServerError = "";
                if (independent)
                {
                    SetPhase(LivePhase.Connecting, "正在连接千问 3.1 普通话识别…");
                    await StartRecognizerAsync();
                    life.ThrowIfCancellationRequested();
                }

                SetPhase(LivePhase.Connecting, "正在启动麦克风与音频通道…");
                await bridge.StartPcmAsync(life);
                var openDone = await Task.WhenAny(bridgeOpenTcs.Task, Task.Delay(12000, life));
                if (bridgeOpenTcs.Task.IsFaulted) await bridgeOpenTcs.Task;
                if (disposed || life.IsCancellationRequested) throw new OperationCanceledException();
                if (openDone != bridgeOpenTcs.Task)
                    throw new TimeoutException("启动本机音频通道超时，请检查麦克风权限与 WebView2 运行时。");
                await bridgeOpenTcs.Task;

                Connected = true;
                SetPhase(LivePhase.Listening, Muted ? "已静音" : "通话中 · 可随时打断");
                if (!independent && retriedMinimal) EmitNotice("服务未接受语音转写配置。未收到字幕时无法语音操控，可按 Ctrl+Alt+空格输入文字。");
                var unused = receiveLoop;
            }
            catch (OperationCanceledException)
            {
                Dispose();
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException("已取消实时通话。");
            }
            catch (Exception ex)
            {
                string message = lastServerError.Length > 0
                    ? "百炼实时服务返回错误：" + lastServerError
                    : (ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException
                        ? ex.Message : "无法连接百炼实时语音，请检查 API Key、模型 ID 和网络。");
                Fail(message);
                throw new InvalidOperationException(message);
            }
        }

        async Task StartRecognizerAsync()
        {
            StreamingAsr current = null;
            current = new StreamingAsr(asrFactory(), prefs, MatchOwner, verdict => {
                if (current == recognizer && !disposed && !Muted && SpeakerDecision != null)
                    SpeakerDecision(verdict);
            });
            current.PendingSpeech += () => {
                if (current == recognizer && !disposed && Connected && !Muted && LocalSpeech != null) LocalSpeech();
            };
            current.Telemetry = Telemetry;
            recognizer = current;
            await current.Ready;
            if (current == recognizer && !disposed)
            {
                var unused = WatchRecognizerAsync(current);
            }
        }

        async Task WatchRecognizerAsync(StreamingAsr current)
        {
            bool dropped = false;
            try
            {
                await current.ListenAsync(ev => {
                    if (disposed || !Connected || current!=recognizer || Muted) return;
                    if (current.HasMicOnset) transcriptGate.MicrophoneDetected();
                    ReceiveVoice(ev);
                });
            }
            catch (Exception)
            {
                dropped = true;
            }
            if (!dropped || disposed || current != recognizer || Muted) return;
            transcriptGate.Abandon();
            if (Connected && asrReconnectAttempts < 1)
            {
                asrReconnectAttempts++;
                StopRecognizer();
                try
                {
                    await StartRecognizerAsync();
                    if (!disposed && Connected && !Muted)
                        EmitNotice("独立语音识别连接波动，已自动重连。");
                    return;
                }
                catch (Exception) { }
            }
            if ((!disposed && current == recognizer) || (!disposed && recognizer == null))
                Fail("独立语音识别已断开。请重新接通，刚才未说完的指令已丢弃。");
        }

        void StopRecognizer()
        {
            var previous = recognizer;
            recognizer = null;
            lock (pcmGate) pcmQueue.Clear();
            if (previous != null) previous.Dispose();
        }

        async void RestartRecognizer()
        {
            StopRecognizer();
            try { await StartRecognizerAsync(); }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!disposed && !Muted) Fail("无法重新接通千问 3.1 独立语音识别。"); }
        }

        void ReceiveVoice(RealtimeEvent ev)
        {
            // Silence/noise can produce an empty final without a single word.
            // Do not create a turn, interrupt playback or request a screen frame.
            if (ev.Kind == RealtimeEventKind.UserTranscriptFailed && !transcriptGate.HasPartial(ev.ItemId))
            {
                if (SpeakerDecision != null) SpeakerDecision("empty");
                return;
            }
            // The standalone service has sentence IDs but no speech_started.
            // Admit a new sentence once, even if it arrives as a final only.
            if (transcriptGate.Start(ev.ItemId))
            {
                if (MatchOwner!=null && MicrophoneDetected!=null) MicrophoneDetected();
                inputSerial++;
                if (responseActive) InterruptPlayback();
                SetPhase(LivePhase.Listening, "正在倾听");
                EmitSpeechStarted();
                EmitBargeIn();
            }
            bool began;
            string words;
            if (!transcriptGate.Receive(ev, out began, out words)) return;
            asrReconnectAttempts = 0;
            if (ev.Kind == RealtimeEventKind.UserTranscriptReplace)
            {
                if (words.Length > 0) EmitUser(words, false);
                return;
            }
            EmitSpeechStopped();
            if (ev.Kind == RealtimeEventKind.UserTranscriptFailed || words.Length == 0)
            {
                EmitNotice("没听清刚才的话，请再说一次。");
                return;
            }
            if (Telemetry != null) Telemetry.Mark("turn_end");
            LastUserUtterance = words;
            EmitUser(words, true);
            // Route synchronously first. Local actions, corrections and explicit
            // speaker listening must not also cause an Omni response/tool call.
            if (disposed || PanelController.IsListenSpeakerCommand(words)) return;
            string prompt = VoicePrompt == null ? words : VoicePrompt();
            if (!String.IsNullOrWhiteSpace(prompt)) SendPrompt(prompt);
        }

        void OnBridgeOpened()
        {
            if (bridgeOpenTcs != null) bridgeOpenTcs.TrySetResult(true);
        }

        void OnBridgeFailed(string reason)
        {
            Fail(String.IsNullOrEmpty(reason) ? "本机音频通道已断开。" : reason);
        }

        void OnLocalSpeech()
        {
            if (disposed || !Connected || Muted) return;
            if (Telemetry != null) Telemetry.Mark("local_onset");
            if (LocalSpeech != null) LocalSpeech();
            if (recognizer != null) recognizer.MarkSpeech();
            if (MatchOwner!=null)
            {
                return;
            }
            transcriptGate.MicrophoneDetected();
            if (independent) inputSerial++;
            if (MicrophoneDetected != null) MicrophoneDetected();
            int now = Environment.TickCount;
            if (unchecked((uint)(now - lastLocalBargeTick)) < 200) return;
            lastLocalBargeTick = now;

            if (responseActive)
            {
                InterruptPlayback();
                SetPhase(LivePhase.Interrupted, "已打断 · 正在倾听");
            }
            EmitBargeIn();
        }

        // Bounded FIFO audio pump prevents chopping speech frames during transient network jitter
        // while still capping queued latency to ~1.2 seconds.
        void OnPcmInput(string base64Pcm)
        {
            if (disposed || !Connected || Muted || String.IsNullOrEmpty(base64Pcm)) return;
            bool startPump = false;
            lock (pcmGate)
            {
                if (pcmQueue.Count >= MaxQueuedPcmChunks) pcmQueue.Dequeue();
                pcmQueue.Enqueue(base64Pcm);
                if (!pcmPumping)
                {
                    pcmPumping = true;
                    startPump = true;
                }
            }
            if (startPump)
            {
                var unused = PumpAudioQueueAsync();
            }
        }

        // A local PCM chunk can be posted while the actual websocket send is
        // stuck. Bound that wait separately from the mic's sample-clock check.
        // No automatic replay or new provider session after an uncertain send.
        internal static async Task AwaitAudioSend(Task sending, CancellationToken token, int timeoutMs = 6000)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var timer = Task.Delay(timeoutMs, deadline.Token);
                var first = await Task.WhenAny(sending, timer).ConfigureAwait(false);
                if (first != sending)
                {
                    // The caller closes the socket; observe an eventual async fault.
                    var observed = sending.ContinueWith(t => { var error = t.Exception; },
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("实时音频发送超时。");
                }
                deadline.Cancel();
                await sending.ConfigureAwait(false);
            }
        }

        async Task PumpAudioQueueAsync()
        {
            try
            {
                while (!disposed && !lifetime.IsCancellationRequested)
                {
                    string chunk = null;
                    lock (pcmGate)
                    {
                        if (pcmQueue.Count == 0 || Muted)
                        {
                            if (Muted) pcmQueue.Clear();
                            pcmPumping = false;
                            return;
                        }
                        chunk = pcmQueue.Dequeue();
                    }
                    if (independent)
                    {
                        var current = recognizer;
                        if (current == null) continue;
                        try { await AwaitAudioSend(current.SendAsync(chunk), lifetime.Token); }
                        catch (TimeoutException)
                        {
                            if (current == recognizer && !disposed)
                            {
                                if (Telemetry != null) Telemetry.Mark("audio_health", "asr_send_stall");
                                Fail("独立识别服务音频发送超时，请重新接通。");
                            }
                        }
                        catch (Exception)
                        {
                            if (current == recognizer && !disposed)
                                Fail("发送麦克风音频到独立识别服务失败，请重新接通。");
                        }
                    }
                    else
                    {
                        sentAnyAudio = true;
                        await AwaitAudioSend(socket.SendTextAsync(RealtimeProtocol.BuildAudioAppend(chunk), lifetime.Token), lifetime.Token);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException)
            {
                if (!disposed)
                {
                    if (Telemetry != null) Telemetry.Mark("audio_health", "ws_send_stall");
                    Fail("实时音频发送超时，已断开，请检查网络后重新连接。");
                }
            }
            catch (Exception ex)
            {
                if (!disposed)
                {
                    string reason = lastServerError.Length > 0
                        ? "百炼实时服务拒绝了会话：" + lastServerError
                        : (ex is InvalidOperationException ? ex.Message : "百炼实时语音发送失败（" + ex.GetType().Name + "）。");
                    Fail(reason);
                }
            }
            finally
            {
                lock (pcmGate) { pcmPumping = false; }
            }
        }

        async Task RunReceiveLoopAsync(CancellationToken life)
        {
            try
            {
                while (!disposed && !life.IsCancellationRequested)
                {
                    string raw = await socket.ReceiveTextAsync(life);
                    if (disposed || life.IsCancellationRequested) return;
                    if (raw == null)
                    {
                        Fail(lastServerError.Length > 0 ? "百炼实时服务返回错误：" + lastServerError : "百炼实时语音会话已关闭，请重新连接。");
                        return;
                    }
                    OnMessage(raw);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!disposed)
                {
                    string reason = lastServerError.Length > 0
                        ? "百炼实时服务返回错误：" + lastServerError
                        : (ex is InvalidOperationException ? ex.Message : "百炼实时语音连接中断（" + ex.GetType().Name + "：" + RealtimeProtocol.RedactError(ex.Message) + "）。");
                    Fail(reason);
                }
            }
        }

        void OnMessage(string raw)
        {
            if (disposed) return;
            RealtimeEvent ev = RealtimeProtocol.ParseEvent(raw);
            if (Telemetry != null && ev.Kind == RealtimeEventKind.ResponseDone) Telemetry.RecordUsage(raw);
            // A synthetic silence prefix for vision can generate an empty
            // Omni transcription. Never admit that as a second microphone.
            if (independent && ev.Kind >= RealtimeEventKind.SpeechStarted &&
                ev.Kind <= RealtimeEventKind.UserTranscriptFailed) return;
            if (!independent && transcriptGate.RejectOutput(ev, activeResponseId))
            {
                if (ev.Kind==RealtimeEventKind.ResponseCreated && !responseActive) bridge.Interrupt();
                return;
            }
            switch (ev.Kind)
            {
                case RealtimeEventKind.SessionCreated:
                    if (sessionCreatedTcs != null) sessionCreatedTcs.TrySetResult(true);
                    break;

                case RealtimeEventKind.SessionUpdated:
                    if (sessionUpdatedTcs != null) sessionUpdatedTcs.TrySetResult(true);
                    break;

                case RealtimeEventKind.SpeechStarted:
                    if (Muted || !transcriptGate.Start(ev.ItemId)) break;
                    bool wasSpeaking = responseActive;
                    if (wasSpeaking) InterruptPlayback();
                    SetPhase(wasSpeaking ? LivePhase.Interrupted : LivePhase.Listening,
                        wasSpeaking ? "已打断 · 正在倾听" : "正在倾听");
                    EmitSpeechStarted();
                    EmitBargeIn();
                    break;

                case RealtimeEventKind.SpeechStopped:
                case RealtimeEventKind.UserTranscriptReplace:
                case RealtimeEventKind.UserTranscriptDelta:
                case RealtimeEventKind.UserTranscriptDone:
                case RealtimeEventKind.UserTranscriptFailed:
                {
                    bool began;
                    string words;
                    if (Muted || !transcriptGate.Receive(ev,out began,out words)) break;
                    if (began) EmitSpeechStarted();
                    if (ev.Kind==RealtimeEventKind.SpeechStopped)
                    {
                        if (Connected && !responseActive && !Muted)
                            SetPhase(LivePhase.Listening, "正在思考…");
                        if (Telemetry != null) Telemetry.Mark("turn_end");
                        EmitSpeechStopped();
                    }
                    else if (ev.Kind==RealtimeEventKind.UserTranscriptFailed ||
                        ev.Kind==RealtimeEventKind.UserTranscriptDone && words.Length==0)
                        EmitNotice("没听清刚才的话，请再说一次。");
                    else if (words.Length>0)
                    {
                        bool done=ev.Kind==RealtimeEventKind.UserTranscriptDone;
                        if (done) LastUserUtterance=words;
                        EmitUser(words,done);
                    }
                    break;
                }

                case RealtimeEventKind.ResponseCreated:
                    suppressing = false;
                    suppressedResponseId = null;
                    responseActive = true;
                    activeResponseId = ev.ResponseId ?? "";
                    assistantBuffer.Clear();
                    if (Telemetry != null) Telemetry.ResponseStarted();
                    bridge.Resume();
                    SetPhase(LivePhase.Speaking, Muted ? "正在回复（已静音）" : "正在回复");
                    break;

                case RealtimeEventKind.AssistantAudioDelta:
                    if (!prefs.SpeakReplies || IsSuppressed(ev.ResponseId)) break;
                    if (Telemetry != null && ev.AudioBase64.Length > 0) Telemetry.FirstOutput(true);
                    if (!responseActive)
                    {
                        responseActive = true;
                        activeResponseId = ev.ResponseId ?? "";
                        bridge.Resume();
                        SetPhase(LivePhase.Speaking, Muted ? "正在回复（已静音）" : "正在回复");
                    }
                    bridge.PlayPcm(ev.AudioBase64, 24000);
                    break;

                case RealtimeEventKind.AssistantTextDelta:
                    if (IsSuppressed(ev.ResponseId)) break;
                    if (Telemetry != null && ev.Text.Length > 0) Telemetry.FirstOutput(false);
                    if (!responseActive)
                    {
                        responseActive = true;
                        activeResponseId = ev.ResponseId ?? "";
                        bridge.Resume();
                        SetPhase(LivePhase.Speaking, Muted ? "正在回复（已静音）" : "正在回复");
                    }
                    if (assistantBuffer.Length < 2000)
                    {
                        assistantBuffer.Append(ev.Text);
                        EmitAssistant(assistantBuffer.ToString().Trim(), false);
                    }
                    break;

                case RealtimeEventKind.AssistantTextDone:
                    if (IsSuppressed(ev.ResponseId)) break;
                    if (Telemetry != null && ev.Text.Length > 0) Telemetry.FirstOutput(false);
                    if (ev.Text.Length > 0)
                    {
                        assistantBuffer.Clear();
                        assistantBuffer.Append(ev.Text);
                    }
                    string finalReply = assistantBuffer.ToString().Trim();
                    if (finalReply.Length > 0) EmitAssistant(finalReply, true);
                    break;

                case RealtimeEventKind.FunctionCallDone:
                    if (IsSuppressed(ev.ResponseId)) break;
                    if (!String.IsNullOrEmpty(ev.FunctionCallId) && handledToolCalls.Add(ev.FunctionCallId))
                    {
                        if (handledToolCalls.Count > 128) handledToolCalls.Clear();
                        var decoded = LiveDelegation.DecodeToolCall(ev.FunctionCallId, ev.FunctionName, ev.FunctionArguments);
                        if (decoded != null) EmitToolCall(decoded);
                    }
                    break;

                case RealtimeEventKind.ResponseDone:
                    if (suppressing && (String.IsNullOrEmpty(ev.ResponseId) ||
                        ev.ResponseId == suppressedResponseId || String.IsNullOrEmpty(suppressedResponseId)))
                    {
                        responseActive = false;
                        activeResponseId = "";
                        suppressedResponseId = null;
                        break;
                    }
                    responseActive = false;
                    activeResponseId = "";
                    if (Connected) SetPhase(LivePhase.Listening, Muted ? "已静音" : "通话中 · 可随时打断");
                    break;

                case RealtimeEventKind.Error:
                    HandleProtocolError(ev);
                    break;
            }
        }

        async void HandleProtocolError(RealtimeEvent ev)
        {
            if (ev.BenignError) return;
            if (!String.IsNullOrEmpty(ev.Text)) lastServerError = ev.Text;
            if (!configured && sessionUpdatedTcs != null && !sessionUpdatedTcs.Task.IsCompleted)
            {
                string lower = (ev.ErrorCode + " " + ev.Text).ToLowerInvariant();
                bool maybeParam = sentSessionUpdate &&
                    (lower.Contains("voice") || lower.Contains("audio_format") ||
                     lower.Contains("transcription") || lower.Contains("qwen3-asr") ||
                     lower.Contains("tool") || lower.Contains("function") ||
                     lower.Contains("modalit") ||
                     lower.Contains("invalid_param") || lower.Contains("unsupported"));
                if (maybeParam && !prefs.SpeakReplies && !retriedSpeakModality && lower.Contains("modalit"))
                {
                    retriedSpeakModality = true;
                    try
                    {
                        await socket.SendTextAsync(
                            RealtimeProtocol.BuildDashScopeWsSessionUpdate(retriedDefaultAudio ? "" : prefs.LiveVoice,
                                prefs.LiveScreen, true, !retriedNoTools, guideOnly, appSummary, memorySummary, retriedDefaultAudio, true, independent, prefs.LiveSilenceMs, prefs.CustomInstructions),
                            lifetime.Token);
                        return;
                    }
                    catch (Exception) { }
                }
                bool wireSpeak = prefs.SpeakReplies || retriedSpeakModality;
                // Fall back by feature. A rejected voice or sample format
                // should not silently disable ASR (and thus desktop commands).
                bool audioRejected=lower.Contains("voice") || lower.Contains("audio_format");
                if (maybeParam && !retriedNoTools && (!audioRejected || retriedDefaultAudio))
                {
                    retriedNoTools = true;
                    try
                    {
                        await socket.SendTextAsync(
                            RealtimeProtocol.BuildDashScopeWsSessionUpdate(retriedDefaultAudio ? "" : prefs.LiveVoice,
                                prefs.LiveScreen, true, false, guideOnly, appSummary, memorySummary, retriedDefaultAudio, wireSpeak, independent, prefs.LiveSilenceMs, prefs.CustomInstructions),
                            lifetime.Token);
                        return;
                    }
                    catch (Exception) { }
                }
                if (maybeParam && !retriedDefaultAudio)
                {
                    retriedDefaultAudio = true;
                    try
                    {
                        await socket.SendTextAsync(
                            RealtimeProtocol.BuildDashScopeWsSessionUpdate("", prefs.LiveScreen, true, !retriedNoTools,
                                guideOnly, appSummary, memorySummary, true, wireSpeak, independent, prefs.LiveSilenceMs, prefs.CustomInstructions),lifetime.Token);
                        return;
                    }
                    catch (Exception) { }
                }
                // Last resort, let the user know voice control may be unavailable.
                if (maybeParam && !retriedMinimal)
                {
                    retriedMinimal = true;
                    try
                    {
                        await socket.SendTextAsync(
                            RealtimeProtocol.BuildDashScopeWsSessionUpdate("", prefs.LiveScreen, false, false, guideOnly, appSummary, memorySummary, false, wireSpeak, independent, prefs.LiveSilenceMs, prefs.CustomInstructions),
                            lifetime.Token);
                        return;
                    }
                    catch (Exception) { }
                }
                Fail("百炼实时服务返回错误：" + ev.Text);
                return;
            }
            responseActive = false;
            EmitNotice("实时服务提示：" + ev.Text);
        }

        bool IsSuppressed(string responseId)
        {
            if (!suppressing) return false;
            if (String.IsNullOrEmpty(suppressedResponseId) || String.IsNullOrEmpty(responseId)) return true;
            return responseId == suppressedResponseId;
        }

        public void SetMuted(bool muted)
        {
            if (disposed) return;
            if (muted) transcriptGate.Abandon();
            bool changed = Muted != muted;
            Muted = muted;
            if (muted) StopRecognizer();
            else if (changed && independent && Connected) RestartRecognizer();
            bridge.Mute(muted);
            if (Connected)
            {
                if (responseActive) SetPhase(LivePhase.Speaking, muted ? "正在回复（已静音）" : "正在回复");
                else SetPhase(LivePhase.Listening, muted ? "已静音" : "通话中 · 可随时打断");
            }
        }

        public void Interrupt()
        {
            if (disposed || !Connected) return;
            InterruptPlayback();
            SetPhase(LivePhase.Interrupted, Muted ? "已打断（已静音）" : "已打断 · 正在倾听");
            EmitBargeIn();
        }

        void InterruptPlayback()
        {
            if (Telemetry != null && responseActive) Telemetry.Mark("interrupt_requested");
            bridge.Interrupt();
            suppressing = true;
            suppressedResponseId = activeResponseId;
            bool hadResponse = responseActive;
            responseActive = false;
            activeResponseId = "";
            if (disposed) return;
            if (hadResponse || !String.IsNullOrEmpty(suppressedResponseId))
                SendBestEffort(RealtimeProtocol.BuildResponseCancel());
        }

        async void SendBestEffort(string json)
        {
            try { await socket.SendTextAsync(json, lifetime.Token).ConfigureAwait(false); }
            catch (Exception) { }
        }

        public void SendText(string text)
        {
            if (disposed || !Connected) throw new InvalidOperationException("实时通话尚未接通。");
            string clean = RealtimeProtocol.SanitizeText(text, 2000, true);
            if (clean.Length == 0) throw new ArgumentException("请输入要发送的内容。");
            transcriptGate.TypedInput();
            if (responseActive) InterruptPlayback();
            LastUserUtterance = clean;
            EmitUser(clean, true);
            inputSerial++;
            SendPrompt(clean);
        }

        async void SendPrompt(string clean)
        {
            if (disposed || !Connected) return;
            int serial = inputSerial;
            SetPhase(LivePhase.Listening, "正在等待回复…");
            try
            {
                if (independent && pendingFrame != null)
                {
                    var frame = pendingFrame;
                    pendingFrame = null;
                    if (unchecked((uint)(Environment.TickCount - frameTick)) < 15000)
                        await CommitFrameAsync(frame, lifetime.Token);
                }
                if (disposed || serial != inputSerial) return;
                await socket.SendTextAsync(RealtimeProtocol.BuildUserText(clean), lifetime.Token);
                if (!disposed && serial == inputSerial)
                {
                    await socket.SendTextAsync(RealtimeProtocol.BuildResponseCreate(), lifetime.Token);
                    if (Telemetry != null) Telemetry.Mark("response_requested");
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { Fail("发送文字到百炼实时语音失败，连接已断开。"); }
        }

        async Task CommitFrameAsync(byte[] jpeg, CancellationToken token)
        {
            // In manual mode Omni only accepts an image with an audio buffer.
            // Commit generated silence, never genuine mic or loopback samples.
            await socket.SendTextAsync(RealtimeProtocol.BuildAudioAppend(SilentAudioChunk), token);
            await socket.SendTextAsync(RealtimeProtocol.BuildImageAppend(jpeg), token);
            await socket.SendTextAsync("{\"type\":\"input_audio_buffer.commit\"}", token);
        }

        public void PauseScreen()
        {
            // Independent ASR defers JPEG submission until the next utterance.
            pendingFrame = null;
        }

        public async Task SendLiveFrameAsync(byte[] jpeg, CancellationToken token)
        {
            if (disposed || !Connected || !prefs.LiveScreen || jpeg == null || jpeg.Length < 4) return;
            if (independent)
            {
                token.ThrowIfCancellationRequested();
                // Don't accumulate uncommitted frames while the user is silent.
                pendingFrame = jpeg;
                frameTick = Environment.TickCount;
                return;
            }
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token))
            {
                // DashScope Omni Realtime requires audio in the buffer before appending an image frame.
                if (!sentAnyAudio)
                {
                    sentAnyAudio = true;
                    await socket.SendTextAsync(RealtimeProtocol.BuildAudioAppend(SilentAudioChunk), linked.Token).ConfigureAwait(false);
                }
                await socket.SendTextAsync(RealtimeProtocol.BuildImageAppend(jpeg), linked.Token).ConfigureAwait(false);
            }
        }

        public async Task ShareScreenAsync(byte[] jpeg, string summary, bool requestReply, CancellationToken token)
        {
            if (disposed || !Connected || !prefs.LiveScreen) return;
            string clean = RealtimeProtocol.SanitizeText(summary, 1600, true);
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token))
            {
                if (independent && jpeg != null && jpeg.Length >= 4)
                {
                    pendingFrame = null;
                    await CommitFrameAsync(jpeg, linked.Token);
                }
                else if (jpeg != null && jpeg.Length >= 4)
                {
                    // DashScope Omni Realtime requires audio in the buffer before appending an image frame.
                    if (!sentAnyAudio || Muted)
                    {
                        sentAnyAudio = true;
                        await socket.SendTextAsync(RealtimeProtocol.BuildAudioAppend(SilentAudioChunk), linked.Token);
                    }
                    await socket.SendTextAsync(RealtimeProtocol.BuildImageAppend(jpeg), linked.Token);
                }
                if (clean.Length > 0)
                    await socket.SendTextAsync(RealtimeProtocol.BuildUserText(clean), linked.Token);
                if (requestReply && !disposed && !linked.Token.IsCancellationRequested)
                {
                    if (responseActive) InterruptPlayback();
                    await socket.SendTextAsync(RealtimeProtocol.BuildResponseCreate(), linked.Token);
                }
            }
        }

        public async void ShareContext(string summary, bool requestReply)
        {
            if (disposed || !Connected || !prefs.LiveScreen) return;
            string clean = RealtimeProtocol.SanitizeText(summary, 1600, true);
            if (clean.Length == 0) return;
            try
            {
                await socket.SendTextAsync(RealtimeProtocol.BuildUserText(clean), lifetime.Token);
                if (requestReply)
                {
                    if (responseActive) InterruptPlayback();
                    await socket.SendTextAsync(RealtimeProtocol.BuildResponseCreate(), lifetime.Token);
                }
            }
            catch (Exception) { }
        }

        public void SendRawEvent(string json)
        {
            if (disposed || !Connected || String.IsNullOrEmpty(json)) return;
            SendBestEffort(json);
        }

        void SetPhase(LivePhase phase, string label)
        {
            Phase = phase;
            var handler = PhaseChanged;
            if (handler != null && !disposed) handler(phase, label);
        }

        void EmitToolCall(LiveToolCall call)
        {
            var handler = ToolCall;
            if (handler != null && !disposed) handler(call);
        }

        void EmitUser(string text, bool isFinal)
        {
            var handler = UserTranscript;
            if (handler != null && !disposed) handler(text, isFinal);
        }

        void EmitAssistant(string text, bool isFinal)
        {
            var handler = AssistantTranscript;
            if (handler != null && !disposed) handler(text, isFinal);
        }

        void EmitBargeIn()
        {
            var handler = BargeIn;
            if (handler != null && !disposed) handler();
        }

        void EmitSpeechStarted()
        {
            var handler = SpeechStarted;
            if (handler != null && !disposed) handler();
        }

        void EmitSpeechStopped()
        {
            var handler = SpeechStopped;
            if (handler != null && !disposed) handler();
        }

        void EmitNotice(string text)
        {
            var handler = Notice;
            if (handler != null && !disposed) handler(text);
        }

        void Fail(string reason)
        {
            if (disposed) return;
            if (sessionCreatedTcs != null) sessionCreatedTcs.TrySetException(new InvalidOperationException(reason));
            if (sessionUpdatedTcs != null) sessionUpdatedTcs.TrySetException(new InvalidOperationException(reason));
            if (bridgeOpenTcs != null) bridgeOpenTcs.TrySetException(new InvalidOperationException(reason));
            Shutdown(reason);
        }

        void Shutdown(string reason)
        {
            if (disposed) return;
            disposed = true;
            Connected = false;
            responseActive = false;
            Phase = LivePhase.Closed;

            callerReg.Dispose();
            bridge.Opened -= OnBridgeOpened;
            bridge.Failed -= OnBridgeFailed;
            bridge.LocalSpeech -= OnLocalSpeech;
            bridge.PcmInput -= OnPcmInput;
            pendingFrame = null;
            StopRecognizer();

            try { lifetime.Cancel(); } catch (Exception) { }
            if (sessionCreatedTcs != null) sessionCreatedTcs.TrySetCanceled();
            if (sessionUpdatedTcs != null) sessionUpdatedTcs.TrySetCanceled();
            if (bridgeOpenTcs != null) bridgeOpenTcs.TrySetCanceled();
            socket.Dispose();
            bridge.Dispose();
            lifetime.Dispose();

            if (!closedRaised)
            {
                closedRaised = true;
                var handler = Closed;
                if (handler != null) handler(reason ?? "");
            }
        }

        public void Dispose() { Shutdown(""); }
    }
}
