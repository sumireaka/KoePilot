using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    internal enum LivePhase
    {
        Connecting,
        Listening,
        Speaking,
        Interrupted,
        Closed
    }

    // Coordinates one WebRTC realtime voice call over IRtcBridge.
    // Runs on the caller's SynchronizationContext (WPF Dispatcher in production) so all
    // IRtcBridge calls remain UI-thread affine while HTTP signaling runs asynchronously.
    internal sealed class LiveSession : ILiveSession
    {
        readonly Preferences prefs;
        readonly IRtcBridge bridge;
        readonly Func<string, CancellationToken, Task<string>> exchangeSdp;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly TranscriptGate transcriptGate=new TranscriptGate();
        public void AbandonInput() { transcriptGate.Abandon(); }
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
        readonly StringBuilder assistantBuffer = new StringBuilder();
        readonly System.Collections.Generic.HashSet<string> handledToolCalls = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        readonly bool guideOnly;
        readonly string appSummary;
        readonly string memorySummary;

        TaskCompletionSource<bool> readyTcs;
        TaskCompletionSource<bool> sessionCreatedTcs;
        TaskCompletionSource<bool> sessionUpdatedTcs;
        CancellationTokenRegistration callerReg;

        bool started, disposed, closedRaised, channelOpen, configured, gaOpenAI, wantVideoTrack;
        bool videoAccepted, responseActive, suppressing, retriedFallback, retriedMinimal;
        string activeResponseId = "";
        string suppressedResponseId;
        int lastLocalBargeTick;

        internal LiveTelemetry Telemetry { get; set; }
        public bool Connected { get; private set; }
        public bool Muted { get; private set; }
        public bool FiltersPlayback { get { return bridge.FiltersPlayback; } }
        public bool MicrophoneSilent { get { return bridge.MicrophoneSilent; } }
        internal string AudioHealthState { get { var rtc = bridge as RtcBridge; return rtc == null ? "" : rtc.AudioHealthState ?? ""; } }
        public bool ScreenSharingActive { get { return Connected && prefs.LiveScreen && (prefs.LiveOpenAI || videoAccepted); } }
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

        public LiveSession(Preferences prefs, bool guideOnly = false, string appSummary = "", string memorySummary = "")
            : this(prefs, new RtcBridge(), null, guideOnly, appSummary, memorySummary) { }

        internal LiveSession(Preferences prefs, IRtcBridge bridge,
            Func<string, CancellationToken, Task<string>> exchangeSdp,
            bool guideOnly = false, string appSummary = "", string memorySummary = "")
        {
            if (prefs == null) throw new ArgumentNullException("prefs");
            if (bridge == null) throw new ArgumentNullException("bridge");
            this.prefs = prefs;
            this.bridge = bridge;
            bridge.SpeakReplies = prefs.SpeakReplies;
            this.exchangeSdp = exchangeSdp ?? DefaultExchange;
            this.guideOnly = guideOnly;
            this.appSummary = appSummary ?? "";
            this.memorySummary = memorySummary ?? "";
            LastUserUtterance = "";
            Phase = LivePhase.Connecting;
        }

        Task<string> DefaultExchange(string offerSdp, CancellationToken token)
        {
            return RealtimeProtocol.ExchangeSdpAsync(prefs.LiveUrl, prefs.LiveModel, prefs.LiveKey,
                prefs.LiveOpenAI, offerSdp, token);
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

            Uri endpoint = RealtimeProtocol.Endpoint(prefs.LiveUrl, prefs.LiveModel, prefs.LiveOpenAI);
            if (!endpoint.IsLoopback && String.IsNullOrEmpty(prefs.LiveKey))
                throw new InvalidOperationException("请先填写实时服务的 API Key。");

            started = true;
            gaOpenAI = RealtimeProtocol.UsesMultipartSignaling(endpoint, prefs.LiveOpenAI);
            wantVideoTrack = prefs.LiveScreen && !prefs.LiveOpenAI;
            readyTcs = Completion();
            sessionCreatedTcs = Completion();
            sessionUpdatedTcs = Completion();

            callerReg = token.Register(Dispose);
            bridge.Offer += OnOffer;
            bridge.Opened += OnOpened;
            bridge.Message += OnMessage;
            bridge.Failed += OnBridgeFailed;
            bridge.LocalSpeech += OnLocalSpeech;

            SetPhase(LivePhase.Connecting, "正在启动实时通道…");
            try
            {
                await bridge.StartAsync(RealtimeProtocol.Channel, wantVideoTrack, lifetime.Token);
                await readyTcs.Task;
            }
            catch (OperationCanceledException)
            {
                Dispose();
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException("已取消实时通话。");
            }
            catch (Exception ex)
            {
                string message = ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException
                    ? ex.Message : "无法建立实时通话连接，请检查网络和实时模型设置。";
                Fail(message);
                throw new InvalidOperationException(message);
            }
        }

        async void OnOffer(string offerSdp)
        {
            if (disposed) return;
            SetPhase(LivePhase.Connecting, "正在交换信令…");
            try
            {
                string answer = await exchangeSdp(offerSdp, lifetime.Token);
                if (disposed || lifetime.IsCancellationRequested) return;
                videoAccepted = wantVideoTrack && RealtimeProtocol.ReceivesVideo(answer);
                bridge.Answer(answer);
                SetPhase(LivePhase.Connecting, "正在建立音频通道…");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                string message = ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException
                    ? ex.Message : "实时信令协商失败，请检查服务地址和密钥。";
                Fail(message);
            }
        }

        async void OnOpened()
        {
            if (disposed || channelOpen) return;
            channelOpen = true;
            SetPhase(LivePhase.Connecting, "正在配置实时会话…");
            try
            {
                await Task.WhenAny(sessionCreatedTcs.Task, Task.Delay(800, lifetime.Token));
                if (disposed || lifetime.IsCancellationRequested) return;
                await SendSessionUpdateAsync(true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                string message = ex is InvalidOperationException || ex is TimeoutException
                    ? ex.Message : "实时会话初始化失败，请检查模型配置。";
                Fail(message);
            }
        }

        async Task SendSessionUpdateAsync(bool includeTranscription)
        {
            sessionUpdatedTcs = Completion();
            string payload = RealtimeProtocol.BuildSessionUpdate(prefs.LiveOpenAI, gaOpenAI,
                prefs.LiveVoice, prefs.LiveScreen, includeTranscription, true, guideOnly, appSummary, memorySummary, prefs.SpeakReplies, prefs.LiveSilenceMs, prefs.CustomInstructions);
            bridge.Send(payload);

            var done = await Task.WhenAny(sessionUpdatedTcs.Task, Task.Delay(6000, lifetime.Token));
            if (disposed || lifetime.IsCancellationRequested) return;
            if (done != sessionUpdatedTcs.Task)
                throw new TimeoutException("等待实时会话配置确认超时，请核对模型是否支持实时语音。");
            await sessionUpdatedTcs.Task;
            if (disposed || lifetime.IsCancellationRequested) return;

            configured = true;
            Connected = true;
            SetPhase(LivePhase.Listening, Muted ? "已静音" : "通话中 · 可随时打断");
            if (prefs.LiveOpenAI && retriedMinimal) EmitNotice("实时服务未接受转写配置。没有字幕时可按 Ctrl+Alt+空格输入文字指令。");
            if (prefs.LiveScreen && !prefs.LiveOpenAI && !videoAccepted)
                EmitNotice("当前实时通道未协商视频轨，看屏后将只同步文字摘要。");
            if (readyTcs != null) readyTcs.TrySetResult(true);
        }

        void OnBridgeFailed(string reason)
        {
            Fail(String.IsNullOrEmpty(reason) ? "实时通道已断开，请重新连接。" : reason);
        }

        void OnLocalSpeech()
        {
            if (disposed || !Connected || Muted) return;
            if (Telemetry != null) Telemetry.Mark("local_onset");
            if (LocalSpeech != null) LocalSpeech();
            transcriptGate.MicrophoneDetected();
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

        void OnMessage(string raw)
        {
            if (disposed) return;
            RealtimeEvent ev = RealtimeProtocol.ParseEvent(raw);
            if (Telemetry != null && ev.Kind == RealtimeEventKind.ResponseDone) Telemetry.RecordUsage(raw);
            if (transcriptGate.RejectOutput(ev, activeResponseId))
            {
                if (ev.Kind==RealtimeEventKind.ResponseCreated && !responseActive) bridge.Interrupt();
                return;
            }
            switch (ev.Kind)
            {
                case RealtimeEventKind.SessionCreated:
                    if (ev.DeclaredVision == false) DisableVideo();
                    if (sessionCreatedTcs != null) sessionCreatedTcs.TrySetResult(true);
                    break;

                case RealtimeEventKind.SessionUpdated:
                    if (ev.DeclaredVision == false) DisableVideo();
                    if (sessionUpdatedTcs != null) sessionUpdatedTcs.TrySetResult(true);
                    break;

                case RealtimeEventKind.SpeechStarted:
                    if (Muted || !transcriptGate.Start(ev.ItemId)) break;
                    bool wasSpeaking = responseActive;
                    if (wasSpeaking) InterruptPlayback();
                    SetPhase(wasSpeaking ? LivePhase.Interrupted : LivePhase.Listening,
                        wasSpeaking ? "已打断 · 正在倾听" : "正在倾听");
                    if (SpeechStarted != null && !disposed) SpeechStarted();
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
                    if (began && SpeechStarted!=null && !disposed) SpeechStarted();
                    if (ev.Kind==RealtimeEventKind.SpeechStopped)
                    {
                        if (Connected && !responseActive && !Muted)
                            SetPhase(LivePhase.Listening, "正在思考…");
                        if (Telemetry != null) Telemetry.Mark("turn_end");
                        if (SpeechStopped!=null && !disposed) SpeechStopped();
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

        void HandleProtocolError(RealtimeEvent ev)
        {
            if (ev.BenignError) return;
            if (!configured && sessionUpdatedTcs != null && !sessionUpdatedTcs.Task.IsCompleted)
            {
                if (!retriedMinimal)
                {
                    retriedMinimal = retriedFallback || ((ev.ErrorCode ?? "")+" "+ev.Text).IndexOf("transcri", StringComparison.OrdinalIgnoreCase)>=0;
                    retriedFallback = true;
                    try
                    {
                        bridge.Send(RealtimeProtocol.BuildSessionUpdate(prefs.LiveOpenAI, gaOpenAI,
                            "", prefs.LiveScreen, !retriedMinimal, false, guideOnly, appSummary, memorySummary, prefs.SpeakReplies, prefs.LiveSilenceMs, prefs.CustomInstructions));
                        return;
                    }
                    catch (Exception) { }
                }
                sessionUpdatedTcs.TrySetException(new InvalidOperationException("实时服务拒绝了会话配置：" + ev.Text));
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
            Muted = muted;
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
            if (!channelOpen || disposed) return;
            try
            {
                if (hadResponse || !String.IsNullOrEmpty(suppressedResponseId))
                    bridge.Send(RealtimeProtocol.BuildResponseCancel());
                if (prefs.LiveOpenAI && gaOpenAI)
                    bridge.Send(RealtimeProtocol.BuildAudioClear());
            }
            catch (Exception) { } // Best-effort interrupt over DataChannel.
        }

        public void SendText(string text)
        {
            if (disposed || !Connected) throw new InvalidOperationException("实时通话尚未接通。");
            string clean = RealtimeProtocol.SanitizeText(text, 2000, true);
            if (clean.Length == 0) throw new ArgumentException("请输入要发送的内容。");
            transcriptGate.TypedInput();
            if (responseActive) InterruptPlayback();
            bridge.Send(RealtimeProtocol.BuildUserText(clean));
            bridge.Send(RealtimeProtocol.BuildResponseCreate());
            LastUserUtterance = clean;
            EmitUser(clean, true);
            SetPhase(LivePhase.Listening, "正在等待回复…");
        }

        public void PauseScreen()
        {
            if (!disposed && videoAccepted) bridge.PauseVideo();
        }

        void DisableVideo()
        {
            if (disposed || !videoAccepted) return;
            videoAccepted = false;
            bridge.PauseVideo();
            if (Connected) EmitNotice("实时视频轨不可用，已停止看屏，仅同步文字结果。");
        }

        public async Task SendLiveFrameAsync(byte[] jpeg, CancellationToken token)
        {
            if (disposed || !Connected || !prefs.LiveScreen || jpeg == null || jpeg.Length < 4) return;
            if (prefs.LiveOpenAI || !videoAccepted) return;
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token))
            {
                try { await bridge.FrameAsync(jpeg, linked.Token); }
                catch (OperationCanceledException) { }
                catch (Exception) { DisableVideo(); }
            }
        }

        // Only called with a screenshot or step result explicitly confirmed by the user.
        public async Task ShareScreenAsync(byte[] jpeg, string summary, bool requestReply, CancellationToken token)
        {
            if (disposed || !Connected || !prefs.LiveScreen) return;
            string clean = RealtimeProtocol.SanitizeText(summary, 1600, true);
            if (clean.Length == 0 && (jpeg == null || jpeg.Length < 4)) return;
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token))
            {
                if (prefs.LiveOpenAI && jpeg != null && jpeg.Length >= 4)
                {
                    bridge.Send(RealtimeProtocol.BuildUserImageAndText(jpeg, clean));
                }
                else
                {
                    if (!prefs.LiveOpenAI && videoAccepted && jpeg != null && jpeg.Length >= 4)
                    {
                        try { await bridge.FrameAsync(jpeg, linked.Token); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception)
                        {
                            if (disposed) return;
                            DisableVideo();
                        }
                    }
                    if (disposed || linked.Token.IsCancellationRequested) return;
                    if (clean.Length > 0) bridge.Send(RealtimeProtocol.BuildUserText(clean));
                }
                if (requestReply && !disposed && !linked.Token.IsCancellationRequested)
                {
                    if (responseActive) InterruptPlayback();
                    bridge.Send(RealtimeProtocol.BuildResponseCreate());
                }
            }
        }

        public void ShareContext(string summary, bool requestReply)
        {
            if (disposed || !Connected || !prefs.LiveScreen) return;
            string clean = RealtimeProtocol.SanitizeText(summary, 1600, true);
            if (clean.Length == 0) return;
            try
            {
                bridge.Send(RealtimeProtocol.BuildUserText(clean));
                if (requestReply)
                {
                    if (responseActive) InterruptPlayback();
                    bridge.Send(RealtimeProtocol.BuildResponseCreate());
                }
            }
            catch (Exception) { }
        }

        public void SendRawEvent(string json)
        {
            if (disposed || !Connected || !channelOpen || String.IsNullOrEmpty(json)) return;
            try { bridge.Send(json); }
            catch (Exception) { }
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

        void EmitNotice(string text)
        {
            var handler = Notice;
            if (handler != null && !disposed) handler(text);
        }

        void Fail(string reason)
        {
            if (disposed) return;
            if (readyTcs != null) readyTcs.TrySetException(new InvalidOperationException(reason));
            if (sessionUpdatedTcs != null) sessionUpdatedTcs.TrySetException(new InvalidOperationException(reason));
            Shutdown(reason);
        }

        void Shutdown(string reason)
        {
            if (disposed) return;
            disposed = true;
            Connected = false;
            channelOpen = false;
            responseActive = false;
            Phase = LivePhase.Closed;

            callerReg.Dispose();
            bridge.Offer -= OnOffer;
            bridge.Opened -= OnOpened;
            bridge.Message -= OnMessage;
            bridge.Failed -= OnBridgeFailed;
            bridge.LocalSpeech -= OnLocalSpeech;

            try { lifetime.Cancel(); } catch (Exception) { }
            if (readyTcs != null) readyTcs.TrySetCanceled();
            if (sessionCreatedTcs != null) sessionCreatedTcs.TrySetCanceled();
            if (sessionUpdatedTcs != null) sessionUpdatedTcs.TrySetCanceled();
            bridge.Dispose();
            lifetime.Dispose();

            if (!closedRaised)
            {
                closedRaised = true;
                var handler = Closed;
                if (handler != null) handler(reason ?? "");
            }
        }

        public void Dispose()
        {
            Shutdown("");
        }
    }
}
