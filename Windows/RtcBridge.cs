using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Forms = System.Windows.Forms;

namespace KoePilot.Windows
{
    internal interface IRtcBridge : IDisposable
    {
        bool SpeakReplies { get; set; }
        bool FiltersPlayback { get; }
        bool MicrophoneSilent { get; }
        event Action<string> Offer;
        event Action Opened;
        event Action<string> Message;
        event Action<string> Failed;
        event Action LocalSpeech;
        event Action<bool> DuckRequested;
        void SetPlaybackGuard(bool active, bool listening);
        event Action<string> PcmInput;
        Task StartAsync(string channel, bool allowVideo, CancellationToken token);
        Task StartPcmAsync(CancellationToken token);
        void Answer(string sdp);
        void Send(string json);
        void PlayPcm(string base64Pcm, int sampleRate);
        void Mute(bool muted);
        void Interrupt();
        void Resume();
        void PauseVideo();
        Task FrameAsync(byte[] jpeg, CancellationToken token);
    }

    // WebView2 provides the native WebRTC stack. Only the embedded document can load.
    // SDP signaling and API credentials remain entirely on the managed side of the bridge.
    internal sealed class RtcBridge : IRtcBridge
    {
        const string Page = "https://peer.koepilot.invalid/";
        const string Disconnected = "实时通道已断开，请重新连接。";
        const string RuntimeError = "无法启动实时通道。请安装或更新 Microsoft Edge WebView2 运行时。";
        const int MaxMessage = 1024 * 1024;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 8 };
        readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        readonly DispatcherTimer deadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(40) };
        readonly TaskCompletionSource<bool> ready = Completion();
        readonly bool loopback;
        internal string LoopbackVideo { get; private set; }
        Forms.Form host;
        CoreWebView2Controller controller;
        CoreWebView2 web;
        CancellationTokenRegistration registration;
        CancellationToken lifetime;
        bool started, disposed, opened, videoEnabled, muted, interrupted, allowMic;
        TaskCompletionSource<bool> frame;
        int frameId;

        public bool SpeakReplies { get; set; }
        public bool FiltersPlayback { get; private set; }
        public bool MicrophoneSilent { get; private set; }
        internal string AudioHealthState { get; private set; }
        internal LiveTelemetry Telemetry { get; set; }
        public event Action<string> Offer;
        public event Action Opened;
        public event Action<string> Message;
        public event Action<string> Failed;
        public event Action LocalSpeech;
        public event Action<bool> DuckRequested;
        bool guarded, listeningToSpeaker;
        public event Action<string> PcmInput;

        public RtcBridge() : this(false) { }

        // Loopback is an opt-in test mode with microphone permission denied at the host boundary.
        internal RtcBridge(bool loopback)
        {
            this.loopback = loopback;
            LoopbackVideo = "";
            deadline.Tick += delegate { Fail("实时通道连接超时，请检查网络和服务地址。"); };
        }

        static TaskCompletionSource<bool> Completion()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public async Task StartAsync(string channel, bool allowVideo, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(channel) || channel.Length > 100)
                throw new ArgumentException("无效的 WebRTC 通道名称。");
            videoEnabled = allowVideo;
            await StartHostAsync(token, () => Post(new { kind = "start", channel, video = allowVideo, muted, loopback, guarded, speak=SpeakReplies }));
        }

        public Task StartPcmAsync(CancellationToken token)
        {
            videoEnabled = false;
            return StartHostAsync(token, () => Post(new { kind = "startPcm", muted, loopback, guarded, speak=SpeakReplies }));
        }

        async Task StartHostAsync(CancellationToken token, Action launch)
        {
            dispatcher.VerifyAccess();
            token.ThrowIfCancellationRequested();
            if (started || disposed) throw new InvalidOperationException("请重新创建实时通道。");
            started = true;
            lifetime = token;
            registration = token.Register(() => dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)Dispose));
            deadline.Start();
            try
            {
                var options = new CoreWebView2EnvironmentOptions(
                    "--autoplay-policy=no-user-gesture-required --disable-background-timer-throttling");
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "KoePilot", "WebRTC");
                var env = await CoreWebView2Environment.CreateAsync(null, directory, options);
                CheckSession();
                var profile = env.CreateCoreWebView2ControllerOptions();
                profile.IsInPrivateModeEnabled = true;
                host = new Forms.Form { ShowInTaskbar = false, FormBorderStyle = Forms.FormBorderStyle.None };
                var view = await env.CreateCoreWebView2ControllerAsync(host.Handle, profile);
                if (disposed || token.IsCancellationRequested)
                {
                    view.Close();
                    throw new OperationCanceledException(token);
                }
                controller = view;
                controller.Bounds = new System.Drawing.Rectangle(0, 0, 64, 64);
                controller.IsVisible = false;
                web = controller.CoreWebView2;
                LockPage(env);
                web.Navigate(Page);
                await ready.Task;
                CheckSession();
                allowMic = !loopback;
                web.IsMuted = !SpeakReplies || interrupted || listeningToSpeaker;
                launch();
            }
            catch (OperationCanceledException) { Dispose(); throw; }
            catch (Exception)
            {
                Dispose();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException(RuntimeError);
            }
        }

        void CheckSession()
        {
            lifetime.ThrowIfCancellationRequested();
            if (disposed) throw new OperationCanceledException();
        }

        void LockPage(CoreWebView2Environment env)
        {
            var settings = web.Settings;
            settings.AreDevToolsEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsWebMessageEnabled = true;
            bool navigated = false;
            web.NavigationStarting += (s, e) => {
                e.Cancel = navigated || e.Uri != Page;
                navigated = true;
            };
            web.NewWindowRequested += (s, e) => e.Handled = true;
            web.DownloadStarting += (s, e) => e.Cancel = true;
            web.PermissionRequested += (s, e) => {
                e.SavesInProfile = false;
                e.State = !disposed && allowMic && !lifetime.IsCancellationRequested &&
                    e.Uri == Page && e.PermissionKind == CoreWebView2PermissionKind.Microphone
                    ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            };
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested += (s, e) => {
                if (e.Request.Uri != Page || e.ResourceContext != CoreWebView2WebResourceContext.Document)
                {
                    e.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", "");
                    return;
                }
                var page = Assembly.GetExecutingAssembly().GetManifestResourceStream("Peer.html");
                e.Response = env.CreateWebResourceResponse(page, 200, "OK",
                    "Content-Type: text/html; charset=UTF-8\r\nCache-Control: no-store\r\n" +
                    "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; media-src blob:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n" +
                    "Permissions-Policy: camera=(), display-capture=(), microphone=(self)");
            };
            web.NavigationCompleted += (s, e) => { if (!e.IsSuccess) Queue(() => Fail(RuntimeError)); };
            web.ProcessFailed += (s, e) => Queue(() => Fail(Disconnected));
            web.WebMessageReceived += (s, e) => {
                if (disposed || e.Source != Page) return;
                string packet = e.WebMessageAsJson;
                Queue(() => Receive(packet));
            };
        }

        // Never run a subscriber or tear down a controller inside a WebView2 callback.
        void Queue(Action callback)
        {
            dispatcher.BeginInvoke((Action)delegate {
                if (!disposed && !lifetime.IsCancellationRequested) callback();
            });
        }

        void Receive(string packet)
        {
            string type, value;
            try
            {
                var data = json.Deserialize<Dictionary<string, string>>(packet);
                type = data["kind"];
                value = data["value"];
                if (value == null || value.Length > MaxMessage) throw new FormatException();
            }
            catch (Exception) { Fail("实时通道返回了无效数据。"); return; }
            switch (type)
            {
                case "ready": ready.TrySetResult(true); break;
                case "offer": if (Offer != null) Offer(value); break;
                case "loopback": if (loopback) Answer(value); break;
                case "decoded": if (loopback) LoopbackVideo = value; break;
                case "isolation": FiltersPlayback = value == "all"; break;
                case "open":
                    if (opened) break;
                    opened = true;
                    deadline.Stop();
                    if (Opened != null) Opened();
                    break;
                case "message": if (Message != null) Message(value); break;
                case "mic-silent": MicrophoneSilent = value=="yes"; break;
                case "audio-health":
                    // Fixed categories only; no sample values, IDs or network addresses.
                    switch (value)
                    {
                        case "checking": case "flowing": case "paused": case "quiet":
                        case "device_ended": case "restart_capture": case "restart_silence":
                        case "recovered": case "capture_failed": case "transport_stall":
                            AudioHealthState = value;
                            if (Telemetry != null && opened) Telemetry.Mark("audio_health", value);
                            break;
                    }
                    break;
                case "duck":
                    if (opened && DuckRequested != null && (value=="off" || !muted && guarded))
                    {
                        DuckRequested(value=="on");
                        if (value=="on" && !disposed && !lifetime.IsCancellationRequested)
                            Post(new { kind="duck-ready" });
                    }
                    break;
                case "speech": if (!muted && opened && LocalSpeech != null) LocalSpeech(); break;
                case "speech-end": if (!muted && opened && Telemetry != null) Telemetry.Mark("local_end"); break;
                case "playback-queued": if (opened && Telemetry != null) Telemetry.Mark("playback_queued", value); break;
                case "playback-cleared": if (opened && Telemetry != null) Telemetry.Mark("playback_cleared"); break;
                case "pcm": if (!muted && opened && PcmInput != null) PcmInput(value); break;
                case "frame":
                case "frame-error":
                    if (frame != null && value == frameId.ToString()) frame.TrySetResult(type == "frame");
                    break;
                case "failure":
                    switch (value)
                    {
                        case "loopback-input": Fail("默认录音设备正在回录电脑声音，请在 Windows 声音设置里选择真实麦克风。"); break;
                        case "mic": Fail("无法使用麦克风，请检查 Windows 麦克风隐私权限和默认输入设备。"); break;
                        case "mic-recovery": Fail("麦克风自动恢复未成功，请检查默认输入设备后重新通话。"); break;
                        case "mic-stalled": Fail("麦克风采样已停止，为避免执行不完整指令，已结束通话。请检查输入设备。"); break;
                        case "audio-transport": Fail("实时音频发送无进展，已结束通话，请检查网络后重新连接。"); break;
                        case "audio": Fail("实时语音无法播放，请检查默认输出设备。"); break;
                        case "ice": Fail("无法收集 WebRTC 网络候选地址，请检查网络设置。"); break;
                        case "answer": Fail("服务端未提供有效的 WebRTC 应答，请检查模型和协商地址。"); break;
                        case "timeout": Fail("实时数据通道连接超时，请检查网络和防火墙。"); break;
                        case "unsupported": Fail(RuntimeError); break;
                        default: Fail(Disconnected); break;
                    }
                    break;
            }
        }

        void Fail(string reason)
        {
            if (disposed) return;
            Dispose();
            if (Failed != null) Failed(reason);
        }

        void Post(object payload)
        {
            dispatcher.VerifyAccess();
            CheckSession();
            if (web == null) throw new InvalidOperationException(Disconnected);
            try { web.PostWebMessageAsJson(json.Serialize(payload)); }
            catch (Exception) { throw new InvalidOperationException(Disconnected); }
        }

        public void Answer(string sdp)
        {
            if (String.IsNullOrEmpty(sdp) || sdp.Length > MaxMessage || !sdp.StartsWith("v=0", StringComparison.Ordinal))
                throw new InvalidOperationException("无效的 WebRTC 应答。");
            Post(new { kind = "answer", sdp });
        }

        public void Send(string message)
        {
            if (!opened || String.IsNullOrEmpty(message) || message.Length > MaxMessage)
                throw new InvalidOperationException("无法发送实时通道消息。");
            Post(new { kind = "send", message });
        }

        public void PlayPcm(string base64Pcm, int sampleRate)
        {
            if (listeningToSpeaker || (!SpeakReplies && !loopback) || !opened || String.IsNullOrEmpty(base64Pcm) || base64Pcm.Length > MaxMessage) return;
            Post(new { kind = "pcmOut", data = base64Pcm, rate = sampleRate });
        }

        public void Mute(bool value)
        {
            muted = value;
            if (web != null && ready.Task.Status == TaskStatus.RanToCompletion && !disposed)
                Post(new { kind = "mute", muted });
        }

        public void SetPlaybackGuard(bool active, bool listening)
        {
            if (disposed || guarded==active && listeningToSpeaker==listening) return;
            guarded=active;
            bool changeOutput=listeningToSpeaker!=listening;
            listeningToSpeaker=listening;
            if (changeOutput) SetOutput(interrupted);
            if (web!=null && !disposed && ready.Task.Status==TaskStatus.RanToCompletion)
                Post(new { kind="guard", guarded, listening });
        }

        public void Interrupt() { SetOutput(true); }
        public void Resume() { SetOutput(false); }

        void SetOutput(bool value)
        {
            interrupted = value;
            value = value || !SpeakReplies || listeningToSpeaker;
            if (web == null || disposed) return;
            try
            {
                web.IsMuted = value;
                if (ready.Task.Status == TaskStatus.RanToCompletion)
                    web.PostWebMessageAsJson(json.Serialize(new { kind = "output", muted = value }));
            }
            catch (Exception) { Fail(Disconnected); }
        }

        public void PauseVideo()
        {
            if (!opened || !videoEnabled || disposed || lifetime.IsCancellationRequested) return;
            if (frame != null) frame.TrySetCanceled();
            try { Post(new { kind = "pauseVideo" }); }
            catch (InvalidOperationException) { Fail(Disconnected); }
        }

        public async Task FrameAsync(byte[] jpeg, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!opened || !videoEnabled) throw new InvalidOperationException("当前实时通道未启用视频。");
            if (frame != null) throw new InvalidOperationException("上一张截图仍在发送。");
            if (jpeg == null || jpeg.Length < 4 || jpeg.Length > 10 * 1024 * 1024)
                throw new ArgumentException("截图为空或超过 10 MB。");
            frame = Completion();
            var request = frame;
            int id = ++frameId;
            try
            {
                Post(new { kind = "frame", id, jpeg = Convert.ToBase64String(jpeg) });
                await Task.WhenAny(request.Task, Task.Delay(4000, token));
                token.ThrowIfCancellationRequested();
                CheckSession();
                if (!request.Task.IsCompleted || !await request.Task)
                    throw new InvalidOperationException("无法确认截图已编码发送。请检查实时服务是否接受视频。");
            }
            finally
            {
                if (!disposed && !lifetime.IsCancellationRequested && (token.IsCancellationRequested || !request.Task.IsCompleted))
                    Post(new { kind = "cancelFrame", id });
                frame = null;
            }
        }

        public void Dispose()
        {
            if (!dispatcher.CheckAccess()) { dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)Dispose); return; }
            if (disposed) return;
            disposed = true;
            allowMic = false;
            opened = false;
            registration.Dispose();
            deadline.Stop();
            ready.TrySetCanceled();
            if (frame != null) frame.TrySetCanceled();
            if (web != null)
            {
                try { web.IsMuted = true; web.PostWebMessageAsJson("{\"kind\":\"stop\"}"); }
                catch (Exception) { } // Already disconnected. Controller.Close releases the document and all tracks.
            }
            if (controller != null) { try { controller.Close(); } catch (Exception) { } }
            if (host != null) host.Dispose();
            web = null;
            controller = null;
            host = null;
        }
    }
}
