using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace KoePilot.Windows
{
    internal sealed partial class PanelController : IDisposable
    {
        enum Stage { Hud, AutoRun, Settings }
        const double HudWindowWidth = 380;
        const double SettingsWindowWidth = 496;
        const string InPageSearchGuidance =
            "【站内/指定位置搜索要求】用户要求在网页/网站内部或指定位置的搜索框搜索，严禁使用 scope=\"web\"（浏览器地址栏）。请观察当前画面：若目标网站尚未打开，先用 open_url 打开对应网站；若已在目标网页，请直接定位页面内的搜索框输出带坐标的 search(text, scope=\"page\", x, y) 一步完成点击+输入+回车，或先 click(x, y) 点击搜索框再 type+enter。";

        Stage stage;
        public readonly Window View;
        readonly string settingsFile;
        readonly List<string> history = new List<string>();
        readonly List<string> taskNotes = new List<string>();
        System.Drawing.Point? activeAvoidPoint;
        readonly DispatcherTimer callTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        readonly DispatcherTimer mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        readonly DispatcherTimer liveFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LiveFramePacing.PollMs) };
        LiveFramePacing liveFramePacing;
        Stopwatch liveFrameClock;
        readonly AudioGuard audioGuard;
        readonly WorkingMemory workingMemory = new WorkingMemory();
        readonly LongTermMemoryStore longTermMemory;
        readonly RunHistoryStore runHistory;
        readonly DestructiveGuard destructiveGuard = new DestructiveGuard();
        readonly LiveTaskState taskState = new LiveTaskState();
        readonly LiveToolReceipts toolReceipts = new LiveToolReceipts();
        readonly CompletionTracker completionTracker = new CompletionTracker();
        readonly Timeline timeline;
        // v0.6.1–v0.6.5 ported engines wired into the live & autonomous runtime loops.
        readonly ProgressGuard progressGuard = new ProgressGuard();
        readonly FastBurstCycleDetector cycleDetector = new FastBurstCycleDetector();
        readonly SendAttemptLedger sendLedger = new SendAttemptLedger();
        readonly VisualFollowController followController = new VisualFollowController();
        readonly TargetFrameBuffer followFrameBuffer = new TargetFrameBuffer();
        readonly VoiceOnsetSceneTimeline voiceTimeline = new VoiceOnsetSceneTimeline();
        internal int VoiceSceneCount { get { return voiceTimeline.SceneCount; } }
        PendingVoiceWindow spokenWindow;
        ulong? lastInputNs;
        readonly RecentScrollMemory recentScrollMemory = new RecentScrollMemory();
        readonly LiveDispatchGate dispatchGate = new LiveDispatchGate();
        readonly TranscriptCursor transcriptCursor = new TranscriptCursor();
        readonly EarlyClauseCoordinator earlyClause = new EarlyClauseCoordinator();
        Guid earlyClauseJobId;
        string earlyLeadContext = "";
        Action pendingAfterEarlyLocal;
        PointerMarkerState pointerMarker;
        TextInputLicense textInputLicense;
        R2DraftState r2DraftState;
        OpaqueTaskContext lastOpaqueContext;
        Guid activeLogicalSendTaskId = Guid.NewGuid();
        DateTime lastMidTaskReflectUtc = DateTime.MinValue;
        string pendingDanglingCondition = "";
        DateTime pendingDanglingUtc = DateTime.MinValue;
        int voiceReleaseEpoch;

        Preferences prefs = new Preferences();
        Shortcuts keys;
        Forms.NotifyIcon tray;
        Forms.ToolStripMenuItem profilesMenu;
        Annotation annotation;
        SummaryCardOverlay summaryCard;
        CancellationTokenSource pending;
        DualBrain brain;
        ILiveSession live;
        CancellationTokenSource liveCts;
        DateTime callStarted, duckStartedUtc;
        LiveTelemetry liveTelemetry;
        string lastLiveSummary = "尚无实时通话诊断记录。";
        DesktopFrame frame;
        readonly List<DesktopFrame> screenHistory = new List<DesktopFrame>();
        IntPtr lastExternalWindow;
        DesktopFrame lastLiveFrame, speechFrame;
        bool liveFramePaused;
        string goal = "", latestSpokenGoal = "", currentTurnTranscript = "";
        string liveUserLine = "", bubbleText = "", stepLabel = "", brainPlanLine = "";
        string queuedSteerGoal, resumeCheckpointContext = "";
        volatile int batchRevision;
        readonly List<string> restoredStageReceipts = new List<string>();
        bool captureExcluded, loadingSettings, pttMode, pttSpeaking;
        volatile bool closing;
        bool autoPaused
        {
            get { return dispatchGate.IsHardPaused; }
            set
            {
                if (value && !autoPaused)
                {
                    dispatchGate.HardPause();
                    batchRevision++;
                    InterruptInput();
                }
                if (!value) dispatchGate.ResumeHardPause();
                taskState.RequestPause(value);
            }
        }
        bool launcherOpen, userMovedCapsule, bubbleIsError;
        bool takeoverPaused;
        TakeoverSource takeoverSource;
        Desktop.ActionFrames activeActionFrames;
        bool externalMediaActive, speakerListenActive, micSilent, speakerEscape;
        string micHealth = "";
        bool systemEventsHooked;
        CancellationTokenSource speakerListenCts;
        ManualResetEvent speakerStopSignal;
        int step, voiceEpoch, mediaSampleBusy, mediaShieldEpoch, lastSpeakerRejectTick;
        long speechStartedMs;
        Guid currentJobId;
        Stopwatch runTimer;
        int runModelCalls, runReusedFrames, runUiaFastPaths, runTakeoverPauses;
        string runFailCategory = "";

        internal Func<Preferences, ILiveSession> LiveFactory;
        internal Func<bool> NeedsGoalStart = null;
        internal Func<string, CancellationToken, Task<bool>> LaunchGoalApp = GoalStart.LaunchAsync;
        internal Func<int, CancellationToken, IntPtr, string, DesktopFrame> CaptureTask = Desktop.CaptureScreen;
        internal Action<DesktopFrame, AgentAction, CancellationToken, IntPtr> DispatchTask = Desktop.ExecuteAuto;
        internal Func<int,CancellationToken,IntPtr,DesktopFrame> CaptureLive = Desktop.CaptureScreenForLive;
        internal bool ArmHardwareTakeover = true;
        internal Func<string, string, bool> ConfirmDialog;
        internal Func<bool> ExternalMediaProbe;
        internal Func<ManualResetEvent, CancellationToken, Task<string>> SpeakerTranscriber;
        internal LiveTaskState TaskState { get { return taskState; } }

        IntPtr Handle { get { return new WindowInteropHelper(View).Handle; } }
        T Get<T>(string name) where T : FrameworkElement { return (T)View.FindName(name); }
        Button Btn(string name) { return Get<Button>(name); }
        TextBlock Label(string name) { return Get<TextBlock>(name); }
        TextBox Box(string name) { return Get<TextBox>(name); }
        PasswordBox Secret(string name) { return Get<PasswordBox>(name); }
        bool LiveActive { get { return live != null; } }
        bool LiveConnected { get { return live != null && live.Connected; } }

        void Visible(string name, bool visible)
        {
            Get<FrameworkElement>(name).Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        public PanelController(string settingsFile = null)
        {
            bool useHardwareAudioProbe = settingsFile == null;
            audioGuard = new AudioGuard(useHardwareAudioProbe);
            this.settingsFile = settingsFile ?? Preferences.StorePath;
            string memPath = settingsFile == null ? LongTermMemoryStore.StorePath : settingsFile + ".mem";
            longTermMemory = new LongTermMemoryStore(memPath);
            runHistory = new RunHistoryStore(settingsFile + ".history");
            timeline = settingsFile == null ? new Timeline() : new Timeline(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KoePilot-TestLogs"));
            ExternalMediaProbe = delegate {
                if (!useHardwareAudioProbe) return false;
                audioGuard.SampleExternalPeak();
                return audioGuard.IsExternalMediaPlaying;
            };
            SpeakerTranscriber = CaptureAndTranscribeSpeakerAsync;
            InputHook.TakeoverTriggered += OnHardwareTakeover;

            LiveFactory = p => {
                string appHint = AppCatalog.SummaryForPrompt();
                string memHint = BuildLiveMemoryHint();
                return RealtimeProtocol.UsesDashScopeWebSocket(p.LiveUrl, p.LiveOpenAI)
                    ? (ILiveSession)new RealtimeSocketSession(p, p.GuideMode, appHint, memHint)
                    : new LiveSession(p, p.GuideMode, appHint, memHint);
            };
            ConfirmDialog = (title, body) => MessageBox.Show(View, body, title, MessageBoxButton.OKCancel,
                MessageBoxImage.Information, MessageBoxResult.OK) == MessageBoxResult.OK;

            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Panel.xaml"))
                View = (Window)XamlReader.Load(stream);
            using (var icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location))
            {
                View.Icon = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                Get<Image>("Brand").Source = View.Icon;
            }

            callTimer.Tick += delegate { UpdateElapsed(); };
            mediaTimer.Tick += delegate { PollExternalAudioAsync(); };
            liveFrameTimer.Tick += delegate { PushLiveFrameAsync("poll", false); };

            // Dragging the obsidian capsule or settings header moves the window cleanly.
            Get<Border>("HudCapsule").MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) {
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    userMovedCapsule = true;
                    try { View.DragMove(); } catch (Exception) { }
                }
            };
            Get<Grid>("SettingsHeader").MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) {
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    try { View.DragMove(); } catch (Exception) { }
                }
            };
            Get<Border>("ReplyBubble").MouseLeftButtonUp += delegate {
                if (editOffered && stage==Stage.Hud) { EditHeard(); return; }
                if (stage == Stage.Hud && !String.IsNullOrEmpty(bubbleText) && prefs.Ready() && prefs.LiveReady())
                {
                    bubbleText = "";
                    bubbleIsError = false;
                    RefreshHudUi();
                }
            };

            View.SizeChanged += delegate { if (View.IsVisible) RepositionWindow(null); };
            View.Closing += delegate(object s, System.ComponentModel.CancelEventArgs e) {
                if (!closing) { e.Cancel = true; HidePanel(); }
            };
            View.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape) { e.Handled = true; HandleEscape(); }
            };
            View.SourceInitialized += delegate {
                Desktop.PanelHandle = Handle;
                captureExcluded = Native.ExcludeFromCapture(View);
            };

            // HUD capsule buttons
            Btn("LiveToggle").Click += delegate { OnLiveToggleClick(); };
            Btn("CapsuleBody").Click += delegate { ToggleLauncher(); };
            Btn("ListenSpeaker").Click += delegate { ToggleListenSpeaker(); };
            Btn("PttMode").Click += delegate { TogglePttMode(); };
            Btn("Configure").Click += delegate { Configure(); };
            Btn("StopOrHide").Click += delegate { OnStopOrHideClick(); };
            Btn("Start").Click += delegate { SubmitLauncher(); };
            Btn("CloseLauncher").Click += delegate { CloseLauncher(); };
            Btn("SetupButton").Click += delegate { Configure(); };
            Btn("PauseAuto").Click += delegate { ToggleAutoPause(); };
            Btn("Interrupt").Click += delegate { InterruptLive(); };

            Box("Prompt").TextChanged += delegate { Visible("Hint", Box("Prompt").Text.Length == 0); };
            Box("Prompt").KeyDown += delegate(object s, KeyEventArgs e) {
                if (e.Key == Key.Enter) { e.Handled = true; SubmitLauncher(); }
            };
            Box("Prompt").PreviewMouseDown += delegate {
                SetNoActivate(false);
                View.Activate();
            };

            // Settings buttons & events
            Btn("EnrollOwner").Click += delegate { EnrollOwner(); };
            Btn("ClearOwner").Click += delegate { ClearOwner(); };
            Btn("CloseSettings").Click += delegate { CloseSettings(); };
            Btn("Back").Click += delegate { CloseSettings(); };
            Btn("Save").Click += delegate { Save(); };
            Btn("CopyFast").Click += delegate { CopyFastToDirector(); };
            Btn("CopyFastToGrounding").Click += delegate { CopyFastToGrounding(); };
            Btn("CopyFastToVoice").Click += delegate { CopyFastToVoice(); };
            Btn("CopyFastToLive").Click += delegate { CopyFastToLiveKey(); };
            BindSimpleSettings();
            Btn("CheckQuickConnection").Click += delegate { CheckQuickConnectionAsync(); };
            Btn("NewProfile").Click += delegate { CreateNewProfile(false); };
            Btn("CopyProfile").Click += delegate { CreateNewProfile(true); };
            Btn("DeleteProfile").Click += delegate { DeleteCurrentProfile(); };
            Btn("FetchVisionModels").Click += delegate { FetchModelsInto("Url", "Key", "VisionModelsList", "Model"); };
            Btn("FetchDirectorModels").Click += delegate { FetchModelsInto("DirectorUrl", "DirectorKey", "DirectorModelsList", "DirectorModel"); };
            Btn("ClearWorkingMem").Click += delegate { workingMemory.ClearSession(); RefreshMemoryUi(); };
            Btn("ClearLongMem").Click += delegate { longTermMemory.ClearAll(); RefreshMemoryUi(); };
            Btn("ClearHistory").Click += delegate { runHistory.Clear(); RefreshMemoryUi(); };
            Btn("ClearCosts").Click += delegate {
                try { CostLedger.Current.Clear(); }
                catch (Exception ex) { ShowBubble("无法清空费用账本：" + ex.Message, true); }
                RefreshMemoryUi();
            };
            Get<ListBox>("HistoryList").MouseDoubleClick += delegate {
                var selected = Get<ListBox>("HistoryList").SelectedItem as HistoryListItem;
                if (selected == null || String.IsNullOrEmpty(selected.Goal)) return;
                if (stage == Stage.Settings) CloseSettings();
                OpenLauncher();
                Box("Prompt").Text = selected.Goal;
                Box("Prompt").CaretIndex = Box("Prompt").Text.Length;
                Box("Prompt").Focus();
                timeline.Record("history.preset", "reuse");
            };
            Btn("RemoveMemory").Click += delegate {
                var sel = Get<ListBox>("MemoryList").SelectedItem as MemoryListItem;
                if (sel != null) { longTermMemory.Remove(sel.Id); RefreshMemoryUi(); }
            };
            Btn("OpenLogs").Click += delegate { OpenLogsFolder(); };

            Get<ComboBox>("ProfileSelect").SelectionChanged += delegate {
                if (loadingSettings) return;
                string selected = Get<ComboBox>("ProfileSelect").SelectedItem as string;
                if (!String.IsNullOrEmpty(selected) && !String.Equals(selected, prefs.EffectiveProfileName(), StringComparison.OrdinalIgnoreCase))
                    SwitchProfileByName(selected, true);
            };
            Get<ComboBox>("VisionModelsList").SelectionChanged += delegate {
                string id = Get<ComboBox>("VisionModelsList").SelectedItem as string;
                if (!String.IsNullOrEmpty(id)) { Box("Model").Text = id; Visible("VisionModelsList", false); }
            };
            Get<ComboBox>("DirectorModelsList").SelectionChanged += delegate {
                string id = Get<ComboBox>("DirectorModelsList").SelectedItem as string;
                if (!String.IsNullOrEmpty(id)) { Box("DirectorModel").Text = id; Visible("DirectorModelsList", false); }
            };

            Box("Url").TextChanged += delegate {
                if (!loadingSettings) Secret("Key").Clear();
                UpdateFastModelSummary();
            };
            Box("Model").TextChanged += delegate { UpdateFastModelSummary(); };
            Box("VoiceUrl").TextChanged += delegate { if (!loadingSettings) Secret("VoiceKey").Clear(); };
            Box("LiveUrl").TextChanged += delegate {
                if (!loadingSettings) Secret("LiveKey").Clear();
                UpdateAsrOption();
            };
            foreach (int ms in StreamingAsr.Pauses)
                Get<ComboBox>("LivePause").Items.Add((ms / 1000.0).ToString("0.0") + " 秒" +
                    (ms == StreamingAsr.DefaultSilenceMs ? "（默认）" : ""));
            Box("DirectorUrl").TextChanged += delegate { if (!loadingSettings) Secret("DirectorKey").Clear(); };
            Box("GroundingUrl").TextChanged += delegate { if (!loadingSettings) Secret("GroundingKey").Clear(); };

            Get<CheckBox>("Cloud").Checked += delegate { Visible("CloudFields", true); };
            Get<CheckBox>("Cloud").Unchecked += delegate { Visible("CloudFields", false); };
            Get<RadioButton>("LiveTab").Checked += delegate { SelectSettingsTab("LiveTab"); };
            Get<RadioButton>("VisionTab").Checked += delegate { SelectSettingsTab("VisionTab"); };
            Get<RadioButton>("BrainTab").Checked += delegate { SelectSettingsTab("BrainTab"); };
            Get<RadioButton>("MemoryTab").Checked += delegate { SelectSettingsTab("MemoryTab"); };
            Get<RadioButton>("Qwen").Checked += delegate { OnProviderChanged(false); };
            Get<RadioButton>("OpenAI").Checked += delegate { OnProviderChanged(true); };

            Label("LiveExample").Text = RealtimeProtocol.DashScopeExample;
            Render(Stage.Hud);
        }

        sealed class MemoryListItem
        {
            public string Id;
            public string Display;
            public override string ToString() { return Display; }
        }

        sealed class HistoryListItem
        {
            public string Id;
            public string Goal;
            public string Display;
            public override string ToString() { return Display; }
        }

        public void Start()
        {
            IntPtr fg = Desktop.Foreground();
            if (fg != IntPtr.Zero && !Desktop.IsOwnWindow(fg)) lastExternalWindow = fg;
            try { prefs = Preferences.Read(settingsFile); }
            catch { ShowBubble("无法解密已保存的配置，请检查当前 Windows 账户或重新保存。", true); }
            ApplyGlobalPreferences();

            keys = new Shortcuts(View, OnShowLauncherHotkey, HandleEscape, OnVoiceHotkey);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("显示悬浮条 (Ctrl+Alt+空格)", null, delegate { ShowPanel(); });
            menu.Items.Add("开始 / 挂断实时通话 (Alt+空格)", null, delegate {
                if (LiveActive) EndLive("已挂断实时通话。", false);
                else { ShowHudOnly(); StartLive(); }
            });
            profilesMenu = new Forms.ToolStripMenuItem("切换模型方案");
            menu.Items.Add(profilesMenu);
            RebuildTrayProfiles();
            menu.Items.Add("模型设置", null, delegate {
                ShowHudOnly();
                if (stage == Stage.AutoRun) StopAutoTask("已停止当前任务。");
                Configure();
            });
            menu.Items.Add("打开诊断日志", null, delegate { OpenLogsFolder(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出 KoePilot", null, delegate {
                closing = true;
                EndLive("", false);
                CancelPending();
                Application.Current.Shutdown();
            });
            tray = new Forms.NotifyIcon {
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location),
                ContextMenuStrip = menu, Text = "KoePilot · 实时语音桌面助手", Visible = true
            };
            tray.MouseClick += delegate(object sender, Forms.MouseEventArgs e) {
                if (e.Button == Forms.MouseButtons.Left) ShowHudOnly();
            };

            timeline.Record("app.start", "KoePilot Windows v" + Program.Release + " Skydive HUD started");
            HookSystemEvents();
            if (keys != null)
            {
                if (!keys.Registered) timeline.Record("hotkey.conflict", "Ctrl+Alt+Space");
                if (!keys.VoiceRegistered) timeline.Record("hotkey.conflict", "Alt+Space");
            }
            Render(Stage.Hud);
            if (!prefs.LiveReady() && !prefs.Ready())
                ShowBubble("点齿轮，填一个百炼 API Key 即可开始。", false);
            ShowHudOnly();
            if (settingsFile == null && keys != null && (!keys.Registered || !keys.VoiceRegistered))
            {
                string missing = !keys.Registered && !keys.VoiceRegistered ? "Ctrl+Alt+空格 和 Alt+空格" :
                    (!keys.Registered ? "Ctrl+Alt+空格" : "Alt+空格");
                routeStatus = missing + " 已被其他程序占用，对应快捷键不可用；右击托盘图标仍可操作";
                RefreshHudUi();
            }
        }

        void HookSystemEvents()
        {
            if (systemEventsHooked) return;
            try
            {
                SystemEvents.SessionSwitch += OnSystemSessionSwitch;
                SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
                SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;
                systemEventsHooked = true;
                timeline.Record("system.guard", "enabled");
            }
            catch (Exception ex)
            {
                systemEventsHooked = false;
                timeline.Record("system.guard", "unavailable", new Dictionary<string, string> { { "error", ex.GetType().Name } });
            }
        }

        void UnhookSystemEvents()
        {
            if (!systemEventsHooked) return;
            systemEventsHooked = false;
            try { SystemEvents.SessionSwitch -= OnSystemSessionSwitch; } catch (Exception) { }
            try { SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged; } catch (Exception) { }
            try { SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged; } catch (Exception) { }
        }

        void OnSystemSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.SessionLogoff ||
                e.Reason == SessionSwitchReason.ConsoleDisconnect || e.Reason == SessionSwitchReason.RemoteDisconnect)
                PostSystemSuspend("session_" + e.Reason);
        }

        void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) PostSystemSuspend("power_suspend");
        }

        void OnSystemDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (closing) return;
            try
            {
                View.Dispatcher.BeginInvoke((Action)delegate {
                    if (closing) return;
                    timeline.Record("system.display", "changed");
                    RepositionWindow(null);
                });
            }
            catch (Exception) { }
        }

        void PostSystemSuspend(string reason)
        {
            if (closing) return;
            try
            {
                View.Dispatcher.BeginInvoke((Action)delegate { SuspendForSystem(reason); });
            }
            catch (Exception) { }
        }

        // Lock, logoff, disconnect and sleep must never leave the microphone
        // open or dispatch key/mouse events behind the secure desktop.
        internal void SuspendForSystem(string reason)
        {
            if (closing) return;
            timeline.Record("system.suspend", reason ?? "");
            voiceTimeline.Reset();
            lastOpaqueContext = null;
            r2DraftState = null;
            textInputLicense = null;
            recentScrollMemory.Clear();
            followController.RequestStop(FollowEndReason.ExternalStop);
            followFrameBuffer.Disarm();
            Desktop.ReleaseHeldMouseByVoice();
            CancelListenSpeaker();
            if (directWork != null) { try { directWork.Cancel(); } catch (Exception) { } }
            if (stage == Stage.AutoRun) StopAutoTask("系统锁定或休眠，已停止当前任务。", "system_lock");
            EndLive("", false);
            if (stage == Stage.Settings) CloseSettings();
            ClearAnnotation();
            ClearSummaryCard();
            ShowBubble("检测到系统锁定或休眠，已停止语音与自动任务。", false);
            RefreshHudUi();
        }

        public void ShowPanel()
        {
            if (closing) return;
            CaptureForegroundHint();
            ShowHudOnly();
            if (stage != Stage.Settings) OpenLauncher();
        }

        void ShowHudOnly()
        {
            if (closing) return;
            CaptureForegroundHint();
            if (!View.IsVisible) View.Show();
            RepositionWindow(null);
        }

        void CaptureForegroundHint()
        {
            IntPtr fg = Desktop.Foreground();
            if (fg != IntPtr.Zero && !Desktop.IsOwnWindow(fg)) lastExternalWindow = fg;
        }

        void OnShowLauncherHotkey()
        {
            if (closing) return;
            CaptureForegroundHint();
            if (!View.IsVisible)
            {
                ShowHudOnly();
                if (stage != Stage.Settings) OpenLauncher();
                return;
            }
            if (stage == Stage.Settings) { View.Activate(); return; }
            ToggleLauncher();
        }

        void OnVoiceHotkey()
        {
            if (closing) return;
            CaptureForegroundHint();
            if (stage == Stage.Settings) CloseSettings();
            ShowHudOnly();
            if (!LiveActive)
            {
                StartLive();
                return;
            }
            if (!LiveConnected) return;
            ToggleMicInput();
        }

        void OnLiveToggleClick()
        {
            if (closing) return;
            CaptureForegroundHint();
            if (!LiveActive) StartLive();
            else if (LiveConnected) ToggleMicInput();
        }

        void ToggleMicInput()
        {
            CancelListenSpeaker();
            if (pttMode) SetPttSpeaking(!pttSpeaking);
            else ToggleMute();
        }

        void OnStopOrHideClick()
        {
            if (stage == Stage.AutoRun)
            {
                AbortVoiceInput();
                StopAutoTask("已停止自动操控。");
                return;
            }
            if (LiveActive)
            {
                EndLive("已挂断实时通话。", false);
                return;
            }
            HidePanel();
        }

        void HandleEscape()
        {
            if (directWork!=null) directWork.Cancel();
            if (speakerListenActive) { CancelListenSpeaker(); return; }
            if (stage == Stage.Settings) { CloseSettings(); return; }
            if (launcherOpen) { CloseLauncher(); return; }
            AbortVoiceInput();
            if (stage == Stage.AutoRun) { StopAutoTask("已按 Esc 急停。", "esc"); return; }
            if (LiveConnected && live.Phase == LivePhase.Speaking) { live.Interrupt(); return; }
            if (LiveActive) { EndLive("已挂断实时通话。", false); return; }
            HidePanel();
        }

        void ToggleLauncher()
        {
            if (stage == Stage.Settings) return;
            if (launcherOpen) CloseLauncher();
            else OpenLauncher();
        }

        internal void OpenLauncher()
        {
            if (closing || stage == Stage.Settings) return;
            launcherOpen = true;
            Visible("LauncherBar", true);
            SetNoActivate(false);
            if (!View.IsVisible) View.Show();
            View.Activate();
            Box("Prompt").Focus();
            Box("Prompt").CaretIndex = Box("Prompt").Text.Length;
            RepositionWindow(null);
        }

        void CloseLauncher()
        {
            launcherOpen = false;
            Visible("LauncherBar", false);
            Box("Prompt").Clear();
            SetNoActivate(stage != Stage.Settings);
            RepositionWindow(null);
        }

        void SubmitLauncher()
        {
            if (stage == Stage.Settings) return;
            seekLead="";
            string text = Box("Prompt").Text.Trim();
            if (text.Length == 0) { CloseLauncher(); return; }
            AbortVoiceInput();
            CancelListenSpeaker();
            CloseLauncher();
            if (TryAdjustActiveGoal(text)) return;
            string cleaned = SpokenRevision.Resolve(DestructiveGuard.CollapseStutteredVerbs(text));
            if (String.IsNullOrEmpty(cleaned) || SpokenRevision.Finish(cleaned))
            {
                ClearPendingDetail();
                if (stage==Stage.AutoRun) StopAutoTask("");
                ShowBubble("已停止操作。",false);
                return;
            }
            if (TryToggleGuideMode(cleaned)) return;
            longTermMemory.ObserveUserUtterance(cleaned, prefs.LongTermMemoryEnabled);
            if (IsListenSpeakerCommand(cleaned))
            {
                if (stage==Stage.AutoRun) StopAutoTask("");
                ToggleListenSpeaker();
                return;
            }
            if (IsTaskStatusQuery(cleaned))
            {
                ShowBubble(taskState.StatusSummary(0), false);
                return;
            }
            if (IsResumeCommand(cleaned))
            {
                if (stage == Stage.AutoRun) { ResumeAutoFromPause(); return; }
                var cp = taskState.GetResumeTarget();
                if (cp != null && prefs.Ready()) { LaunchAutoGoal(cp.Goal, true, false); return; }
                ShowBubble("当前没有可继续的暂停任务。", true);
                return;
            }
            if (prefs.GuideMode)
            {
                if (stage == Stage.AutoRun) StopAutoTask("");
                if (!prefs.Ready()) { ShowBubble("引导模式需要先配置视觉模型。", true); return; }
                timeline.Record("guide.route", "launcher");
                LaunchAutoGoal(cleaned, false, false, null, true);
                return;
            }
            if (stage == Stage.AutoRun && autoPaused && prefs.Ready() &&
                !Utterance.Refusal(cleaned) && !SkydiveVoice.IsStopCommand(cleaned) &&
                PlaybackCommand.Parse(cleaned) == null && OpenRequest(cleaned) == null)
            {
                ApplyInFlightSteer(cleaned, SkydiveVoice.IsInPageSearchRequest(cleaned) ? InPageSearchGuidance : null);
                return;
            }

            if (TryGoalDetail(cleaned)) return;
            string correlatedGoal, correlationHint;
            if (prefs.Ready() && workingMemory.TryCorrelateFollowUp(cleaned, out correlatedGoal, out correlationHint))
            {
                LaunchAutoGoal(correlatedGoal, false, false, correlationHint);
                return;
            }
            if (prefs.Ready() && AgentIntent.Delegate(cleaned))
            {
                LaunchAutoGoal(cleaned);
                return;
            }
            var media = PlaybackCommand.Parse(cleaned);
            if (media != null) { StartPlayback(cleaned,media); return; }
            if (stage == Stage.AutoRun) StopAutoTask("");
            editOffered = false;
            routeStatus = "";
            if (Utterance.Refusal(cleaned) || SkydiveVoice.IsStopCommand(cleaned))
            {
                ShowBubble("已停止操作。", false);
                return;
            }

            string app=OpenRequest(cleaned);
            if (app!=null) { OpenLocal(cleaned,app); return; }
            if (LiveConnected && !SkydiveVoice.ShouldAutoExecute(cleaned, false) && !prefs.Ready())
            {
                SendTextToLive(cleaned);
                return;
            }

            if (prefs.Ready())
            {
                LaunchAutoGoal(cleaned, false, false, SkydiveVoice.IsInPageSearchRequest(cleaned) ? InPageSearchGuidance : null,
                    Utterance.IsQuestion(cleaned) || Utterance.Observe(cleaned) && !Utterance.Direct(cleaned));
            }
            else if (LiveConnected)
            {
                SendTextToLive(cleaned);
            }
            else
            {
                ShowBubble("请先点击右上角 ⚙ 配置视觉模型，再执行桌面操作。", true);
            }
        }

        // Explicit, short spoken/typed commands only. Guide mode is display-only
        // and must never be inferred from a normal task that mentions guidance.
        internal static bool TryParseGuideToggle(string text, out bool on)
        {
            on = false;
            if (String.IsNullOrWhiteSpace(text)) return false;
            string s = System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"[\p{P}\p{S}\s]+", "").ToLowerInvariant();
            if (s.Length > 24) return false;
            if (s == "正常模式" || s == "恢复正常模式") return true;
            bool core = s.Contains("引导") || s.Contains("只标不点");
            if (!core) return false;
            bool off = s.Contains("退出") || s.Contains("关闭") || s.Contains("取消") || s.Contains("不要") ||
                s.Contains("别") || s.Contains("正常") || s.Contains("停止");
            if (off) return true;
            bool explicitOn = s.Contains("进入") || s.Contains("开始") || s.Contains("打开") || s.Contains("开启") ||
                s.Contains("切换") || s == "引导模式" || s == "引导" || s == "只标不点";
            if (!explicitOn) return false;
            on = true;
            return true;
        }

        bool TryToggleGuideMode(string text)
        {
            bool on;
            if (!TryParseGuideToggle(text, out on)) return false;
            if (prefs.GuideMode == on)
            {
                ShowBubble(on ? "已经在引导模式（只标不点）。" : "当前不在引导模式。", false);
                return true;
            }
            if (stage == Stage.AutoRun) StopAutoTask("");
            prefs.GuideMode = on;
            try { prefs.Save(settingsFile); }
            catch (Exception ex)
            {
                prefs.GuideMode = !on;
                ShowBubble("无法保存引导模式设置：" + ex.Message, true);
                return true;
            }
            timeline.Record("guide.mode", on ? "on" : "off");
            ShowBubble(on ? "已进入引导模式：只标注，不点击、不输入。说「退出引导」恢复正常。" : "已退出引导模式，恢复正常操作。", false);
            RefreshHudUi();
            return true;
        }

        void SendTextToLive(string text)
        {
            if (!LiveConnected || String.IsNullOrWhiteSpace(text)) return;
            try
            {
                live.SendText(text);
                liveUserLine = text;
                RefreshHudUi();
            }
            catch (Exception ex)
            {
                ShowBubble(ex is InvalidOperationException || ex is ArgumentException ? ex.Message : "无法发送文字到实时通话。", true);
            }
        }

        void HidePanel()
        {
            if (stage == Stage.Settings) CloseSettings();
            launcherOpen = false;
            EndLive("", false);
            StopAutoTask("");
            View.Hide();
        }

        void ResetRunMetrics()
        {
            runTimer = Stopwatch.StartNew();
            runModelCalls = runReusedFrames = runUiaFastPaths = runTakeoverPauses = 0;
            runFailCategory = "";
        }

        static string CategorizeRunOutcome(RunOutcomeState state, string explicitCategory, string message)
        {
            if (state == RunOutcomeState.Completed) return "completed";
            if (!String.IsNullOrEmpty(explicitCategory)) return explicitCategory;
            string m = message ?? "";
            if (m.Contains("Esc") || m.Contains("用户停止") || m.Contains("已停止")) return "user_stop";
            if (m.Contains("锁定") || m.Contains("休眠")) return "system_guard";
            if (m.Contains("步") && m.Contains("达到")) return "budget_exhausted";
            if (m.Contains("未核实新进展") || m.Contains("多次点击同一位置")) return "stalled";
            if (m.Contains("受保护") || m.Contains("敏感") || m.Contains("密码") || m.Contains("拦截")) return "policy_blocked";
            if (m.Contains("窗口") && m.Contains("切换")) return "focus_changed";
            if (m.Contains("超时")) return "timeout";
            return state == RunOutcomeState.Question ? "awaiting_user" : state == RunOutcomeState.Stopped ? "stopped" : "error";
        }

        void StopAutoTask(string message, string stopSource = "")
        {
            if (stage == Stage.AutoRun && liveTelemetry != null && !String.IsNullOrEmpty(stopSource))
                liveTelemetry.MarkControlStop("stop_requested", stopSource);
            Desktop.ArmTakeover(false);
            if (PointerLease.Current.IsParked) Desktop.RestoreBorrowedPointer();
            if (LiveConnected && live.Phase == LivePhase.Speaking) live.Interrupt();
            if (stage == Stage.AutoRun)
            {
                autoPaused = false;
                if (!String.IsNullOrEmpty(message)) RecordRunHistory(RunOutcomeState.Stopped, message);
                long? elapsed = runTimer != null ? (long?)runTimer.ElapsedMilliseconds : null;
                timeline.Record("agent.finish", RunOutcomeState.Stopped.ToString(), new Dictionary<string, string> {
                    { "steps", step.ToString() }, { "effects", completionTracker.Effects.ToString() },
                    { "model_calls", runModelCalls.ToString() }, { "reused_frames", runReusedFrames.ToString() },
                    { "uia_fastpath", runUiaFastPaths.ToString() }, { "takeover_pauses", runTakeoverPauses.ToString() },
                    { "fail_reason", CategorizeRunOutcome(RunOutcomeState.Stopped, stopSource, message) }
                }, elapsed);
                taskState.Finish(currentJobId, RunOutcomeState.Stopped, "用户停止", step);
                workingMemory.RecordTurn(goal, frame == null ? "桌面" : frame.Title, history, RunOutcomeState.Stopped, "用户停止", completionTracker.InAppEffects);
            }
            CancelPending();
            if (liveTelemetry != null && !String.IsNullOrEmpty(stopSource))
                liveTelemetry.MarkControlStop("input_stopped", stopSource);
            DisposeBrain();
            history.Clear();
            taskNotes.Clear();
            screenHistory.Clear();
            restoredStageReceipts.Clear();
            resumeCheckpointContext = "";
            activeAvoidPoint = null;
            goal = "";
            queuedSteerGoal = null;
            autoPaused = false;
            takeoverPaused = false;
            takeoverSource = TakeoverSource.None;
            frame = null;
            step = 0;
            stepLabel = "";
            brainPlanLine = "";
            Render(Stage.Hud);
            if (!String.IsNullOrEmpty(message)) ShowBubble(message, false);
        }

        void CancelPending()
        {
            var old = pending;
            pending = null;
            if (old != null) old.Cancel();
            DisposeAnnotation();
            ClearSummaryCard();
        }

        void ClearAnnotation()
        {
            if (annotation != null && !annotation.IsDisposed) annotation.Hide();
        }

        void DisposeAnnotation()
        {
            if (annotation != null) { annotation.Dispose(); annotation = null; }
        }

        void ClearSummaryCard()
        {
            if (summaryCard != null) { summaryCard.Dispose(); summaryCard = null; }
        }

        void ShowSummaryCardIfUseful(DesktopFrame f, AgentAction action, string message, IList<string> notes, bool awaitingConfirmation)
        {
            ClearSummaryCard();
            System.Drawing.Rectangle cardBounds = (f != null && !f.Bounds.IsEmpty)
                ? f.Bounds
                : System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            if (cardBounds.IsEmpty) return;
            string[] points = SummaryCardOverlay.BuildPoints(action, message, notes);
            if (points.Length < 2 && !(points.Length == 1 && action != null && action.Highlight != null)) return;
            try
            {
                summaryCard = new SummaryCardOverlay(cardBounds, points, action == null ? null : action.Highlight, awaitingConfirmation);
            }
            catch (Exception) { ClearSummaryCard(); }
        }

        void DisposeBrain()
        {
            if (brain != null)
            {
                brain.Progress -= OnBrainProgress;
                brain.Dispose();
                brain = null;
            }
        }

        void ShowBubble(string text, bool isError)
        {
            bubbleText = (text ?? "").Trim();
            bubbleIsError = isError;
            Label("Notice").Text = bubbleText;
            RefreshHudUi();
        }

        void SetNoActivate(bool enable)
        {
            if (closing) return;
            IntPtr hwnd = Handle;
            if (hwnd == IntPtr.Zero) return;
            int style = Native.GetWindowLong(hwnd, -20);
            int next = enable ? (style | 0x08000000) : (style & ~0x08000000);
            if (next != style) Native.SetWindowLong(hwnd, -20, next);
        }

        void RepositionWindow(System.Drawing.Point? avoid)
        {
            var effectiveAvoid = avoid ?? activeAvoidPoint;
            View.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)delegate {
                if (closing || !View.IsVisible) return;
                if (stage == Stage.Settings) Native.CenterOnScreen(View);
                else Native.DockTopCenter(View, effectiveAvoid, userMovedCapsule && !effectiveAvoid.HasValue);
            });
        }

        void Render(Stage value)
        {
            if (value!=Stage.Settings) CancelOwnerSetup();
            stage = value;
            bool settings = stage == Stage.Settings;
            bool busy = stage == Stage.AutoRun;

            View.Width = settings ? SettingsWindowWidth : HudWindowWidth;
            Visible("HudRoot", !settings);
            Visible("SettingsRoot", settings);
            SetNoActivate(!settings && !launcherOpen);

            if (keys != null) keys.Escape((busy && ArmHardwareTakeover) || speakerListenActive);
            if (!settings) RefreshHudUi();
            else
            {
                Label("Status").Text = "模型设置";
                Get<ScrollViewer>("Scroll").ScrollToTop();
            }
            if (View.IsVisible) RepositionWindow(null);
        }

        void RefreshHudUi()
        {
            if (View == null || View.FindName("HudCapsule") == null) return;
            bool busy = stage == Stage.AutoRun;
            bool needSetup = !prefs.LiveReady() || !prefs.Ready();

            // 1. Telemetry Status (used by accessibility & tests)
            string statusText = stage == Stage.Settings ? "模型设置" :
                busy ? (autoPaused ? "已暂停" : "自动操控中") :
                LiveConnected ? "实时通话中" :
                LiveActive ? "正在通话" :
                !String.IsNullOrEmpty(bubbleText) && !needSetup ? "已回复" :
                prefs.LiveReady() || prefs.Ready() ? "就绪" : "待配置";
            Label("Status").Text = statusText;

            // 2. Left Mic / Live Orb appearance
            var toggleBtn = Btn("LiveToggle");
            var glyph = Label("LiveGlyph");
            var busyDot = Get<Ellipse>("BusyDot");
            if (busy)
            {
                toggleBtn.Background = new SolidColorBrush(Color.FromRgb(28, 42, 66));
                glyph.Visibility = Visibility.Collapsed;
                busyDot.Visibility = Visibility.Visible;
                busyDot.Fill = autoPaused
                    ? new SolidColorBrush(Color.FromRgb(245, 183, 79))
                    : new SolidColorBrush(Color.FromRgb(10, 132, 255));
            }
            else if (LiveActive)
            {
                glyph.Visibility = Visibility.Visible;
                busyDot.Visibility = Visibility.Collapsed;
                if (!LiveConnected)
                {
                    toggleBtn.Background = new SolidColorBrush(Color.FromRgb(217, 146, 20));
                    glyph.Text = "\uE720";
                }
                else if (live.Muted || (pttMode && !pttSpeaking))
                {
                    toggleBtn.Background = new SolidColorBrush(Color.FromRgb(64, 72, 86));
                    glyph.Text = "\uF781";
                }
                else
                {
                    toggleBtn.Background = new SolidColorBrush(Color.FromRgb(10, 132, 255));
                    glyph.Text = "\uE720";
                }
            }
            else
            {
                glyph.Visibility = Visibility.Visible;
                busyDot.Visibility = Visibility.Collapsed;
                toggleBtn.Background = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255));
                glyph.Text = "\uE720";
            }

            // 3. Center 1-line capsule message & elapsed timer
            string line;
            if (busy)
            {
                line = waitForWords ? "听你说 · 已暂停操作" :
                    (autoPaused && takeoverPaused) ? "你已接管 · 已暂停（点继续或说「继续」）" :
                    autoPaused ? "已暂停 · 点击输入纠偏或继续" :
                    !String.IsNullOrEmpty(stepLabel) ? stepLabel : "正在执行：" + goal;
            }
            else if (LiveActive)
            {
                if (!LiveConnected) line = "正在连接实时通话…";
                else if (speakerListenActive) line = "正在转写外放（不执行指令）…";
                else if (pttMode && pttSpeaking) line = "正在降音对讲，请说指令…";
                else if (pttMode) line = "对讲模式 · 按 Alt+空格 说话";
                else if (live.Muted) line = "已静音 · 点麦克风恢复";
                else if (!String.IsNullOrEmpty(liveUserLine)) line = liveUserLine;
                else if (live.Phase == LivePhase.Speaking) line = "KoePilot 正在回答…";
                else line = "正在聆听，请直接说话…";
            }
            else if (speakerListenActive)
            {
                line = "正在转写外放（不执行指令）…";
            }
            else
            {
                line = needSetup ? "点击右侧 ⚙ 填写 API Key" :
                    prefs.GuideMode ? "引导模式 · 只标不点 · 说「退出引导」恢复正常" :
                    "点麦克风或按 Alt+空格 实时通话";
            }
            Label("CapsuleText").Text = line;
            Visible("Elapsed", LiveConnected && !busy);

            // 4. Right compact controls (ListenSpeaker pill, PTT pill, Settings gear, Stop/Hide circle)
            Visible("ListenSpeaker", !busy);
            var listenBtn = Btn("ListenSpeaker");
            if (speakerListenActive)
            {
                listenBtn.Content = "停止听";
                listenBtn.Background = new SolidColorBrush(Color.FromRgb(13, 122, 102));
                listenBtn.Foreground = Brushes.White;
            }
            else
            {
                listenBtn.Content = "听外放";
                listenBtn.Background = new SolidColorBrush(Color.FromRgb(37, 50, 68));
                listenBtn.Foreground = new SolidColorBrush(Color.FromRgb(220, 235, 255));
            }
            Visible("PttMode", LiveActive && !busy);
            var pttBtn = Btn("PttMode");
            if (pttMode)
            {
                pttBtn.Content = pttSpeaking ? "说话中" : "对讲开";
                pttBtn.Background = new SolidColorBrush(Color.FromRgb(13, 122, 102));
                pttBtn.Foreground = Brushes.White;
            }
            else
            {
                pttBtn.Content = "对讲";
                pttBtn.Background = new SolidColorBrush(Color.FromRgb(42, 58, 79));
                pttBtn.Foreground = new SolidColorBrush(Color.FromRgb(220, 235, 255));
            }
            Visible("Configure", !busy);

            var stopBtn = Btn("StopOrHide");
            var stopGlyph = Label("StopOrHideGlyph");
            if (busy || LiveActive)
            {
                stopBtn.Background = Brushes.White;
                stopBtn.Foreground = new SolidColorBrush(Color.FromRgb(21, 23, 28));
                stopGlyph.FontFamily = new FontFamily("Segoe UI");
                stopGlyph.FontSize = 9;
                stopGlyph.Text = "■";
                stopBtn.ToolTip = busy ? "停止当前自动操控 (Esc)" : "挂断实时通话";
            }
            else
            {
                stopBtn.Background = Brushes.Transparent;
                stopBtn.Foreground = new SolidColorBrush(Color.FromRgb(165, 174, 188));
                stopGlyph.FontFamily = new FontFamily("Segoe MDL2 Assets");
                stopGlyph.FontSize = 10.5;
                stopGlyph.Text = "\uE711";
                stopBtn.ToolTip = "收起到系统托盘 (Esc)";
            }

            // 5. Optional slim banner (DualBrain stage / PTT / external media hint)
            string banner = "";
            Color bannerDotColor = Color.FromRgb(10, 132, 255);
            if (busy && autoPaused && takeoverPaused)
            {
                bannerDotColor = Color.FromRgb(245, 183, 79);
                banner = "已交还键鼠 · 可自由操作，完成后点「继续」或说「继续」";
            }
            else if (busy && !String.IsNullOrEmpty(brainPlanLine))
            {
                banner = brainPlanLine;
            }
            else if (speakerListenActive)
            {
                bannerDotColor = Color.FromRgb(32, 196, 154);
                banner = (String.IsNullOrWhiteSpace(prefs.VoiceUrl) ? "本机转写" : "已配置的服务转写") +
                    " · 最多 8 秒" + (speakerEscape ? " · Esc 取消" : "");
            }
            else if (LiveConnected && !live.Muted &&
                (micSilent || micHealth == "quiet" || micHealth == "device_ended" ||
                 micHealth == "restart_capture" || micHealth == "restart_silence" || micHealth == "recovered"))
            {
                bannerDotColor = Color.FromRgb(245, 183, 79);
                banner = micHealth == "restart_capture" || micHealth == "restart_silence"
                    ? "麦克风异常 · 正在尝试恢复输入"
                    : micHealth == "recovered" ? "麦克风已重新连接 · 请重说未识别的话"
                    : "麦克风没有信号 · 请检查硬件静音和输入设备";
            }
            else if (LiveActive && pttMode)
            {
                bannerDotColor = Color.FromRgb(32, 196, 154);
                banner = pttSpeaking
                    ? "降音对讲中…说完自动静音并恢复外放音量"
                    : "对讲防串音已开 · 按 Alt+空格 或点麦克风说话";
            }
            else if (LiveConnected && !live.Muted && externalMediaActive)
            {
                bannerDotColor = Color.FromRgb(32, 196, 154);
                banner = audioGuard.IsDucking ? "麦克风优先 · 已临时调低外放" : "麦克风优先 · 说「听电脑声音」可转写外放";
            }
            else if (LiveConnected && !busy && !live.ScreenSharingActive)
            {
                banner = prefs.LiveScreen ? "实时画面暂不可用 · 视觉任务可单独看屏" :
                    "实时看屏已关 · 在设置的「实时通话」中开启";
            }
            if (!busy && !speakerListenActive && !micSilent && (micHealth == "" || micHealth == "flowing" || micHealth == "checking" || micHealth == "paused") && !String.IsNullOrEmpty(routeStatus)) banner = routeStatus;
            Label("BannerText").Text = banner;
            Get<Ellipse>("BannerDot").Fill = new SolidColorBrush(bannerDotColor);
            Visible("HudBanner", banner.Length > 0);

            // 6. Optional compact conversational reply bubble
            bool showSetupBtn = needSetup && !busy;
            bool showPauseBtn = busy;
            bool showInterruptBtn = LiveConnected && live.Phase == LivePhase.Speaking;
            bool hasBubble = !String.IsNullOrEmpty(bubbleText) || showSetupBtn || showPauseBtn || showInterruptBtn;
            Label("ReplyText").Text = !String.IsNullOrEmpty(bubbleText) ? bubbleText :
                (busy ? goal : "请在设置中填写 API Key。");
            Label("ReplyText").Foreground = bubbleIsError
                ? new SolidColorBrush(Color.FromRgb(255, 166, 166))
                : new SolidColorBrush(Color.FromRgb(242, 244, 248));
            Visible("SetupButton", showSetupBtn);
            Visible("PauseAuto", showPauseBtn);
            Btn("PauseAuto").Content = autoPaused ? "继续" : "暂停";
            Visible("Interrupt", showInterruptBtn);
            Visible("BubbleActions", showSetupBtn || showPauseBtn || showInterruptBtn);
            Visible("ReplyBubble", hasBubble);
        }

        // ==================== Live Realtime Session + Continuous Screen Frame Sampler ====================

        internal async void StartLive()
        {
            if (closing || LiveActive) return;
            if (!prefs.LiveReady())
            {
                Configure();
                return;
            }
            bool useWs = RealtimeProtocol.UsesDashScopeWebSocket(prefs.LiveUrl, prefs.LiveOpenAI);
            Uri endpoint;
            try
            {
                endpoint = useWs
                    ? RealtimeProtocol.WebSocketEndpoint(prefs.LiveUrl, prefs.LiveModel)
                    : RealtimeProtocol.Endpoint(prefs.LiveUrl, prefs.LiveModel, prefs.LiveOpenAI);
            }
            catch (ArgumentException ex) { ShowBubble(ex.Message, true); return; }

            string authority = endpoint.GetLeftPart(UriPartial.Authority);
            string consentScope = prefs.ConsentScopeFor(endpoint, useWs);
            if (!String.Equals(prefs.LiveConsentScope, consentScope, StringComparison.Ordinal))
            {
                string provider = prefs.LiveOpenAI ? "OpenAI Realtime (WebRTC)"
                    : useWs ? "百炼实时 (WebSocket)" : "百炼实时 (WebRTC)";
                string screenHint = prefs.LiveScreen
                    ? "已开启实时自动看屏：说话与画面变化时自动发送低分辨率桌面帧，自动跳过密码与终端窗口，绝不开启摄像头。"
                    : "实时语音模型不会接收连续画面。看屏问答和桌面操作会将任务截图发送给已配置的视觉模型。";
                string prompt = "将使用麦克风与以下服务建立实时双向语音通话：\n\n" +
                    authority + "（" + provider + " · " + prefs.LiveModel + "）\n\n" +
                    (StreamingAsr.Enabled(prefs) ? "麦克风使用同一百炼账号的千问 3.1 独立转写，按音频时长另计费。\n" : "") +
                    screenHint + "\n接通后可随时开口打断，挂断或退出会立即关闭麦克风。\n\n现在开始通话吗？";
                if (!ConfirmDialog("KoePilot · 实时双向语音", prompt)) return;
                try
                {
                    prefs.LiveConsentHost = "";
                    prefs.LiveConsentScope = consentScope;
                    prefs.Save(settingsFile);
                }
                catch (Exception) { }
            }

            float[] owner=null;
            try
            {
                if(OwnerExists())
                {
                    if(!StreamingAsr.Enabled(prefs) || !useWs)
                    {
                        ShowBubble("已开启声纹保护。请启用百炼千问独立语音识别后再接通。",true);
                        return;
                    }
                    owner=Voiceprint.Load(OwnerFile);
                    Voiceprint.Prepare();
                }
            }
            catch(Exception)
            {
                ShowBubble("声纹或本机模型无法读取。为避免误操作，未接通语音。请检查安装文件或重新录入。",true);
                return;
            }
            workingMemory.AttachVoiceSession();
            toolReceipts.Reset();
            ResetVoiceTurn(false);
            lastDesktopRequest=seekLead="";
            var session = LiveFactory(prefs);
            var cts = new CancellationTokenSource();
            live = session;
            var ws = session as RealtimeSocketSession;
            if(owner!=null)
            {
                if(ws==null) {live=null;session.Dispose();cts.Dispose();ShowBubble("当前连接不支持声纹保护。",true);return;}
                ws.MatchOwner=samples=>Voiceprint.Verify(owner,samples,prefs.VoiceprintSensitivity);
            }
            if (ws != null)
            {
                ws.SpeakerDecision+=verdict=>{
                    if(live!=ws || closing) return;
                    if (ws.MatchOwner != null) timeline.Record("speaker.verify",verdict);
                    if (View.Dispatcher.CheckAccess()) ApplySpeakerDecision(verdict);
                    else View.Dispatcher.BeginInvoke((Action)delegate { if (live == ws && !closing) ApplySpeakerDecision(verdict); });
                };
            }
            if (ws != null) ws.VoicePrompt = () => live == ws && !closing ? voicePrompt : "";
            liveCts = cts;
            liveTelemetry = new LiveTelemetry(timeline, prefs, prefs.LiveOpenAI ? "openai-webrtc" :
                useWs ? (StreamingAsr.Enabled(prefs) ? "qwen-independent-asr" : "qwen-native-audio") : "qwen-webrtc");
            if (ws != null) ws.Telemetry = liveTelemetry;
            var rtc = session as LiveSession;
            if (rtc != null) rtc.Telemetry = liveTelemetry;
            if (liveTelemetry.Deadline != long.MaxValue && liveTelemetry.Deadline <= Int32.MaxValue)
                cts.CancelAfter((int)liveTelemetry.Deadline);
            latestSpokenGoal = "";
            currentTurnTranscript = "";
            liveUserLine = "";
            bubbleText = "";
            bubbleIsError = false;
            lastLiveFrame = speechFrame = null;
            liveFramePaused = false;
            liveFramePacing = new LiveFramePacing();
            liveFrameClock = Stopwatch.StartNew();
            pttMode = false;
            pttSpeaking = false;
            micSilent = externalMediaActive = false;
            micHealth = "";
            audioGuard.SetExternalDuck(false);
            callStarted = DateTime.UtcNow;

            session.PhaseChanged += OnLivePhase;
            session.UserTranscript += OnLiveUserTranscript;
            session.AssistantTranscript += OnLiveAssistantTranscript;
            session.ToolCall += OnLiveToolCall;
            session.DuckRequested += OnDuckRequested;
            session.MicrophoneDetected += CancelListenSpeaker;
            session.LocalSpeech += OnLocalSpeech;
            session.SpeechStarted += OnLiveSpeechStarted;
            session.SpeechStopped += OnLiveSpeechStopped;
            session.BargeIn += OnLiveBargeIn;
            session.Notice += OnLiveNotice;
            session.Closed += OnLiveClosed;

            callTimer.Start();
            UpdatePlaybackGuard();
            PollExternalAudioAsync();
            mediaTimer.Start();
            if (stage != Stage.AutoRun) Render(Stage.Hud);
            else RefreshHudUi();

            try
            {
                await session.StartAsync(cts.Token);
                if (live != session || closing) return;
                if (liveTelemetry != null) liveTelemetry.Mark("connected");
                string prov = prefs.LiveOpenAI ? "OpenAI Realtime" : useWs ? "百炼实时 (WebSocket)" : "百炼实时 (WebRTC)";
                timeline.Record("live.connected", prov, new Dictionary<string, string> {
                    { "liveScreen", prefs.LiveScreen.ToString() }, { "echo", live.FiltersPlayback ? "all" : "basic" },
                    { "voiceprint", (owner!=null).ToString() }, { "asr", StreamingAsr.ModelFor(prefs) }, { "silenceMs", prefs.LiveSilenceMs.ToString() }
                });
                if (prefs.LiveScreen && !useWs && !prefs.LiveOpenAI)
                    timeline.Record("live.video.track", session.ScreenSharingActive ? "negotiated" : "unavailable");
                if (session.ScreenSharingActive)
                {
                    // Injected panel fixtures must never start a hardware capture.
                    if (CaptureLive == Desktop.CaptureScreenForLive) Desktop.StartLiveFrameSlot();
                    if (liveFrameClock != null) liveFrameClock.Restart();
                    liveFrameTimer.Start();
                    var unused = PushInitialLiveFrameAsync(session, cts.Token);
                }
                RefreshHudUi();
            }
            catch (OperationCanceledException)
            {
                if (live == session) EndLive(liveTelemetry != null && liveTelemetry.BudgetReached ? "已到实时通话限制，自动挂断。" : "", false);
            }
            catch (Exception ex)
            {
                if (live == session)
                {
                    string message = ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException
                        ? ex.Message : "无法建立实时语音连接，请检查网络和实时模型配置。";
                    EndLive(message, true);
                }
            }
        }

        async Task PushInitialLiveFrameAsync(ILiveSession session, CancellationToken token)
        {
            try
            {
                await Task.Delay(350, token);
                if (live == session && LiveConnected && !closing &&
                    liveFramePacing != null && liveFramePacing.Captures == 0)
                    PushLiveFrameAsync("connect", true);
            }
            catch (OperationCanceledException) { }
        }

        void ClearSpeechFrames()
        {
            voiceTimeline.Reset();
            spokenWindow = null;
            lastLiveFrame = speechFrame = null;
        }

        void AnchorSpeech()
        {
            spokenWindow = null;
            if (!prefs.LiveScreen || !LiveConnected || !live.ScreenSharingActive || lastLiveFrame == null) return;
            ulong now = VoiceOnsetSceneTimeline.NowNs();
            voiceTimeline.NoteVoiceActivity(now);
            spokenWindow = new PendingVoiceWindow {
                OnsetTicks = now, CreatedTicks = now, Window = lastLiveFrame.CapturedForeground,
                Pid = lastLiveFrame.ProcessId, ProcessName = lastLiveFrame.ProcessName
            };
        }

        TemporalRecallWindow TakeSpeechFrames(DesktopFrame current)
        {
            var anchor = spokenWindow;
            spokenWindow = null;
            if (anchor == null || !prefs.LiveScreen || !LiveConnected || !live.ScreenSharingActive ||
                String.IsNullOrEmpty(anchor.Utterance) || !goal.Contains(anchor.Utterance) ||
                !Desktop.SameSurface(lastLiveFrame,current)) return null;
            return voiceTimeline.BuildWindow(anchor,current.ProcessId,current.CapturedForeground,current.ProcessName,
                VoiceOnsetSceneTimeline.Luma(current.Samples),VoiceOnsetSceneTimeline.NowNs(),lastInputNs,1);
        }

        // This is deliberately separate from the trusted transcript path.
        // A local onset cannot stop the task, change its goal or send a prompt.
        void OnLocalSpeech()
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)OnLocalSpeech); return; }
            if (!LiveConnected || closing || live.Muted || speakerListenActive) return;
            AnchorSpeech();
            if (stage != Stage.AutoRun && directWork == null) return;
            if (!waitForWords) timeline.Record("live.hold", "local_speech");
            speechStartedMs = Environment.TickCount;
            ResetVoiceTurn(true);
            RefreshHudUi();
        }

        void OnLiveSpeechStarted()
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)OnLiveSpeechStarted); return; }
            if (!LiveConnected || closing) return;
            if (spokenWindow == null || spokenWindow.IsExpired(VoiceOnsetSceneTimeline.NowNs()) ||
                !String.IsNullOrEmpty(spokenWindow.Utterance)) AnchorSpeech();
            speechStartedMs = Environment.TickCount;
            if (directWork != null) directWork.Cancel();
            ResetVoiceTurn(stage == Stage.AutoRun);
            speechFrame = lastLiveFrame;
            if (prefs.LiveScreen) PushLiveFrameAsync("speech", true);
        }

        void OnLiveSpeechStopped()
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)OnLiveSpeechStopped); return; }
            if (!LiveConnected || closing) return;
            TranscriptionDeadline();
            if (prefs.LiveScreen) PushLiveFrameAsync("speech_end", false);
        }

        // The voiceprint is an authentication gate, not a reason to look frozen.
        // A rejection releases the temporary hold only. Manual pause is independent.
        void ApplySpeakerDecision(string verdict)
        {
            if (closing || !LiveActive || verdict == "accepted") return;
            spokenWindow = null;
            if (pttSpeaking) SetPttSpeaking(false);
            bool pausedForThisSpeech = waitForWords;
            if (pausedForThisSpeech)
            {
                ResetVoiceTurn(false);
                heardFinal = true;
                protectResult = true;
                RefreshHudUi();
            }
            if (verdict == "empty")
            {
                if (pausedForThisSpeech) timeline.Record("speaker.empty", "resumed");
                return;
            }
            string message = verdict == "model_error" ? "声纹验证异常，本句已忽略。可使用文字指令。" :
                verdict == "missing_audio" ? "这句声音没有录完整，已忽略，请再说一次。" :
                "声纹没通过，已忽略这句。请靠近麦克风重说，或在设置里重新录入声纹。";
            int now = Environment.TickCount;
            if (verdict == "model_error" || lastSpeakerRejectTick == 0 ||
                unchecked((uint)(now - lastSpeakerRejectTick)) >= 3000)
            {
                lastSpeakerRejectTick = now;
                ShowBubble(message, verdict == "model_error");
            }
        }

        void PauseLiveFrames(ILiveSession session)
        {
            if (live != session || closing) return;
            if (liveFramePacing != null) liveFramePacing.ClearPending();
            if (liveFramePaused) return;
            ClearSpeechFrames();
            liveFramePaused = true;
            session.PauseScreen();
            if (session is LiveSession && !prefs.LiveOpenAI) timeline.Record("live.video.track", "paused");
        }

        async void PushLiveFrameAsync(string reason, bool force)
        {
            var session = live;
            var cts = liveCts;
            if (session == null || cts == null || !session.Connected || !prefs.LiveScreen || closing) return;
            // OpenAI accepts individual conversation images, not a video track.
            bool inline = prefs.LiveOpenAI;
            var pacing = liveFramePacing;
            if (!session.ScreenSharingActive || pacing == null || liveFrameClock == null) return;
            string chosen;
            bool chosenForce;
            if (!pacing.TryBegin(liveFrameClock.ElapsedMilliseconds, reason, force, inline,
                session is RealtimeSocketSession, out chosen, out chosenForce)) return;
            reason = chosen;
            force = chosenForce;
            bool urgent = reason != "poll";
            bool? duplicate = null;

            IntPtr extHint = lastExternalWindow;
            var token = cts.Token;
            var started = speechStartedMs;
            try
            {
                // WebView2 frame submission, unlike capture, must run on its UI dispatcher.
                // Never queue encoded images. An urgent request captures again rather
                // than consuming the possibly older GDI background slot.
                var capture = CaptureLive;
                var snap = await Task.Run(() => urgent && capture == Desktop.CaptureScreenForLive
                    ? Desktop.CaptureScreenForLiveFresh(960, token, extHint) : capture(960, token, extHint),token);
                if (live != session || token.IsCancellationRequested || !session.ScreenSharingActive) return;
                if (snap == null || snap.Jpeg == null || snap.Jpeg.Length < 4)
                {
                    PauseLiveFrames(session);
                    return;
                }
                if (VoiceOnsetSceneTimeline.IsProtectedVaultOrBlocked(snap.ProcessName))
                {
                    PauseLiveFrames(session);
                    return;
                }
                // If a newer event arrived during capture, only capture that
                // event next. Privacy checks above still run even on supersession.
                if (pacing.Superseded) return;
                if (lastLiveFrame != null && !Desktop.SameSurface(lastLiveFrame,snap)) ClearSpeechFrames();
                // Reuse the live preview after the normal privacy checks. This
                // never opens another capture source or increases upload rate.
                var at = VoiceOnsetSceneTimeline.NowNs();
                voiceTimeline.RecordSample(snap.ProcessId,snap.CapturedForeground,snap.ProcessName,at,
                    VoiceOnsetSceneTimeline.Luma(snap.Samples),() => snap.Jpeg);
                duplicate = Desktop.SameSurface(lastLiveFrame,snap) &&
                    Desktop.Similar(lastLiveFrame.Samples,snap.Samples,null);
                if (!force && duplicate.Value) return;
                int size = snap.Jpeg.Length;
                if (inline) await session.ShareScreenAsync(snap.Jpeg,"",false,token);
                else await session.SendLiveFrameAsync(snap.Jpeg,token);
                if (live!=session || token.IsCancellationRequested || !session.ScreenSharingActive) return;
                if (session is LiveSession && !inline && lastLiveFrame == null)
                    timeline.Record("live.video.track", liveFramePaused ? "resumed" : "encoded");
                liveFramePaused = false;
                snap.Jpeg=null;
                lastLiveFrame=snap;
                if (started==speechStartedMs && (reason=="speech" || reason=="ptt")) speechFrame=snap;
                timeline.Record("live.frame", reason, new Dictionary<string, string> {
                    { "bytes", size.ToString() }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                PauseLiveFrames(session);
                timeline.Record("live.frame.error",ex.GetType().Name);
            }
            finally { pacing.Complete(duplicate); }
        }

        void UpdateElapsed()
        {
            if (!LiveActive) return;
            if (liveTelemetry != null && liveTelemetry.BudgetReached)
            {
                EndLive("已到实时通话限制，自动挂断。", false);
                return;
            }
            if (liveTelemetry != null) Label("Elapsed").ToolTip = liveTelemetry.Summary();
            var span = liveTelemetry == null ? DateTime.UtcNow - callStarted : TimeSpan.FromMilliseconds(liveTelemetry.ElapsedMs);
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            Label("Elapsed").Text = String.Format("{0:00}:{1:00}", (int)span.TotalMinutes, span.Seconds);
            var rtc = live as LiveSession;
            var ws = live as RealtimeSocketSession;
            string health = rtc != null ? rtc.AudioHealthState : ws != null ? ws.AudioHealthState : "";
            if (micSilent != live.MicrophoneSilent || micHealth != health)
            {
                micSilent = live.MicrophoneSilent;
                micHealth = health;
                RefreshHudUi();
            }
            FlushStagedLiveResults();
        }

        void FlushStagedLiveResults()
        {
            if (!LiveConnected || live.Phase == LivePhase.Speaking) return;
            var ready = toolReceipts.DrainStagedResults(stage == Stage.Hud);
            foreach (string payload in ready)
                live.SendRawEvent(payload);
        }

        void OnLivePhase(LivePhase phase, string text)
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)delegate { OnLivePhase(phase, text); }); return; }
            if (!LiveActive || closing) return;
            if (phase == LivePhase.Listening) FlushStagedLiveResults();
            RefreshHudUi();
        }

        void OnLiveToolCall(LiveToolCall call)
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)delegate { OnLiveToolCall(call); }); return; }
            if (!LiveConnected || closing || call == null) return;
            if (waitForWords)
            {
                var blocked = toolReceipts.BuildFunctionOutput(call.CallId, currentJobId, voiceEpoch,
                    "blocked", "正在听新的指令，已搁置上轮操作。", step);
                if (blocked != null) live.SendRawEvent(blocked);
                return;
            }

            if (speakerListenActive)
            {
                string receipt=toolReceipts.BuildFunctionOutput(call.CallId,Guid.Empty,voiceEpoch,"blocked","外放仅转写，不执行操作。",0);
                if (receipt!=null) live.SendRawEvent(receipt);
                return;
            }
            string heard = !String.IsNullOrEmpty(currentTurnTranscript) ? currentTurnTranscript : "";
            if (SkydiveVoice.IsLikelyMediaChatter(heard, false) || SkydiveVoice.IsLikelyMediaChatter(call.Text, false))
            {
                timeline.Record("live.crosstalk_blocked", call.Name, new Dictionary<string, string> {
                    { "mediaApp", audioGuard.LastActiveMediaApp }
                });
                string rej = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "blocked",
                    "检测到视频口播广告干扰，已静默忽略。", 0);
                if (rej != null && LiveConnected) live.SendRawEvent(rej);
                return;
            }

            if (ToolClaimed(call)) return;
            if ((call.Kind==LiveDecisionKind.SteerTask || call.Kind==LiveDecisionKind.DelegateTask) && !prefs.Ready())
            {
                RejectTool(call,"这一步需要看屏定位，请先在设置中配置视觉快脑。");
                return;
            }
            timeline.Record("live.tool", call.Name, new Dictionary<string, string> { { "kind", call.Kind.ToString() } });

            switch (call.Kind)
            {
                case LiveDecisionKind.ReportStatus:
                {
                    string statusText = taskState.StatusSummary(0);
                    string outJson = toolReceipts.BuildFunctionOutput(call.CallId, currentJobId, voiceEpoch, "status", statusText, step);
                    if (outJson != null) { live.SendRawEvent(outJson); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                    ShowBubble(statusText, false);
                    break;
                }
                case LiveDecisionKind.PauseTask:
                {
                    if (stage == Stage.AutoRun)
                    {
                        autoPaused = true;
                        RefreshHudUi();
                    }
                    string outJson = toolReceipts.BuildFunctionOutput(call.CallId, currentJobId, voiceEpoch, "paused", "任务已暂停并保留进度。", step);
                    if (outJson != null) { live.SendRawEvent(outJson); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                    break;
                }
                case LiveDecisionKind.CancelTask:
                {
                    taskState.Cancel();
                    if (stage == Stage.AutoRun) StopAutoTask("已按语音取消当前任务。");
                    string outJson = toolReceipts.BuildFunctionOutput(call.CallId, currentJobId, voiceEpoch, "cancelled", "任务已取消。", step);
                    if (outJson != null) { live.SendRawEvent(outJson); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                    break;
                }
                case LiveDecisionKind.ResumeTask:
                {
                    if (stage == Stage.AutoRun && autoPaused)
                    {
                        ResumeAutoFromPause();
                        string ok = toolReceipts.BuildFunctionOutput(call.CallId, currentJobId, voiceEpoch, "accepted", "已恢复自动操控。", step);
                        if (ok != null) live.SendRawEvent(ok);
                        return;
                    }
                    var cp = taskState.GetResumeTarget();
                    if (cp == null || !prefs.Ready())
                    {
                        string none = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "blocked", "当前没有可恢复的暂停任务。", 0);
                        if (none != null) { live.SendRawEvent(none); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                        return;
                    }
                    string acc = toolReceipts.BuildFunctionOutput(call.CallId, cp.Id, voiceEpoch, "accepted", "正在恢复：" + cp.Goal, cp.Steps);
                    if (acc != null) live.SendRawEvent(acc);
                    LaunchAutoGoal(cp.Goal, true, false);
                    break;
                }
                case LiveDecisionKind.AnswerUser:
                case LiveDecisionKind.AskUser:
                {
                    workingMemory.RecordConversationTurn(latestSpokenGoal, call.Text, "对话", call.Kind == LiveDecisionKind.AskUser);
                    ShowBubble(call.Text, false);
                    string ack = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "completed", call.Text, 0);
                    if (ack != null) live.SendRawEvent(ack);
                    break;
                }
                case LiveDecisionKind.IgnoreAmbient:
                {
                    timeline.Record("live.ignored", "ignore_ambient");
                    string ack = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "completed", "已静默忽略。", 0);
                    if (ack != null) live.SendRawEvent(ack);
                    if (dispatchGate.IsSoftPaused) dispatchGate.ResumeSoftPause();
                    break;
                }
                case LiveDecisionKind.SteerTask:
                {
                    string steered = DestructiveGuard.CollapseStutteredVerbs(call.Text);
                    longTermMemory.ObserveUserUtterance(steered, prefs.LongTermMemoryEnabled);
                    string acc = toolReceipts.BuildFunctionOutput(call.CallId, currentJobId == Guid.Empty ? Guid.NewGuid() : currentJobId,
                        voiceEpoch, "accepted", "已按新指令调整目标。", step);
                    if (acc != null) live.SendRawEvent(acc);
                    string steerHint = (call.Scope == "page" || !String.IsNullOrEmpty(call.Site) || SkydiveVoice.IsInPageSearchRequest(steered))
                        ? InPageSearchGuidance : null;
                    if (stage == Stage.AutoRun) ApplyInFlightSteer(steered, steerHint);
                    else LaunchAutoGoal(steered, false, true, steerHint);
                    break;
                }
                case LiveDecisionKind.DelegateTask:
                {
                    string delegated = DestructiveGuard.CollapseStutteredVerbs(call.Text);
                    longTermMemory.ObserveUserUtterance(delegated, prefs.LongTermMemoryEnabled);
                    string acc = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, "accepted", "任务已入队执行。", 0);
                    if (acc != null) live.SendRawEvent(acc);
                    string hint = (call.Scope == "page" || !String.IsNullOrEmpty(call.Site) ||
                        SkydiveVoice.IsInPageSearchRequest(delegated) || SkydiveVoice.IsInPageSearchRequest(latestSpokenGoal))
                        ? InPageSearchGuidance : null;
                    LaunchAutoGoal(delegated, false, false, hint);
                    break;
                }
                case LiveDecisionKind.LocateClick:
                case LiveDecisionKind.PerformAction:
                {
                    if (call.Operation == null)
                    {
                        string rej = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "blocked", "无效操作参数。", 0);
                        if (rej != null) { live.SendRawEvent(rej); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                        return;
                    }
                    ExecuteDirectLiveActionAsync(call);
                    break;
                }
            }
        }

        static bool GoalNeedsVisualFollowUp(string text)
        {
            string s = (text ?? "").Trim();
            if (s.Length == 0) return false;
            string[] followUpHints = {
                "输入", "打字", "写", "搜索", "搜", "查", "点", "选", "播放", "找", "填", "改", "剪", "保存", "发",
                "全屏", "第", "集", "然后", "再", "并", "里面", "里", "search", "type", "click", "find", "play", "then"
            };
            return followUpHints.Any(h => s.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        internal static bool MustStop(Exception ex)
        {
            return ex is OperationCanceledException || ex is FocusChanged || ex is SearchInterrupted ||
                ex.Message.Contains("手动") || ex.Message.Contains("移动了鼠标") ||
                ex.Message.Contains("受保护") || ex.Message.Contains("密码") || ex.Message.Contains("敏感");
        }

        void RejectTool(LiveToolCall call,string reason)
        {
            var receipt=toolReceipts.BuildFunctionOutput(call.CallId,Guid.Empty,voiceEpoch,"blocked",reason,0);
            if (receipt!=null && LiveConnected) { live.SendRawEvent(receipt); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
            ShowBubble(reason,true);
        }

        static string ReadWindowTitle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new System.Text.StringBuilder(512);
            return Native.GetWindowText(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
        }

        async void ExecuteDirectLiveActionAsync(LiveToolCall call)
        {
            var op = call.Operation;
            string effectiveGoal = String.IsNullOrWhiteSpace(currentTurnTranscript) ? call.Text : currentTurnTranscript;
            if (prefs.GuideMode)
            {
                timeline.Record("live.tool.handoff", op.Kind, new Dictionary<string, string> { { "reason", "guide_mode" } });
                if (prefs.Ready() && stage == Stage.Hud)
                {
                    string guideAck = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, "accepted", "引导模式：改为屏幕标注，不执行操作。", 0);
                    if (guideAck != null && LiveConnected) live.SendRawEvent(guideAck);
                    LaunchAutoGoal(effectiveGoal, false, false, "当前是引导模式（只标不点）：只做屏幕标注和文字说明，禁止执行任何鼠标键盘操作。", true);
                }
                else RejectTool(call, "当前是引导模式（只标不点），不会执行这个操作。");
                return;
            }
            // v0.6.1/v0.6.5 Dual-channel policy:
            // - Follow actions always run through the main visual executor.
            // - When a dedicated vision-capable grounding model exists, Channel 1 uses
            //   KeyboardSafe policy (coordinate-free safe keys/open_app/close allowed;
            //   clicks/searches/blocked chords/edits delegate to background visual executor).
            LiveDirectPolicy directPolicy = LiveKeyboardPolicy.Resolve(prefs.GuideMode, false, HasDedicatedGroundingVision(prefs));
            if (op.Kind == "follow" || !LiveKeyboardPolicy.IsOperationAllowed(directPolicy, op, effectiveGoal))
            {
                if (prefs.Ready() && stage == Stage.Hud)
                {
                    timeline.Record("live.tool.handoff", op.Kind, new Dictionary<string, string> { { "reason", directPolicy == LiveDirectPolicy.KeyboardSafe ? "keyboard_safe_delegate" : "router_only" } });
                    string routedAck = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, "accepted", "已转交高清视觉通道执行。", 0);
                    if (routedAck != null && LiveConnected) live.SendRawEvent(routedAck);
                    LaunchAutoGoal(effectiveGoal, false, false, null, false);
                    return;
                }
                RejectTool(call, "此操作需由视觉任务核对，当前无法接管，未执行。");
                return;
            }
            if (SearchGuard.NormalizeSearchAction(op, effectiveGoal, ReadWindowTitle(Desktop.Foreground())))
                timeline.Record("search.normalize", op.Scope);
            var decision = new Decision { Message = effectiveGoal, Action = op };
            string blocked = Policy.BlockReason(effectiveGoal, "", decision, false);
            if (blocked != null)
            {
                timeline.Record("live.tool.blocked", op.Kind, new Dictionary<string, string> { { "reason", blocked } });
                string rej = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "blocked", blocked, 0);
                if (rej != null && LiveConnected) { live.SendRawEvent(rej); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                ShowBubble(blocked, true);
                return;
            }
            if (op.Kind == "close")
            {
                if (!Policy.HasExplicitCloseIntent(effectiveGoal) && !Policy.HasExplicitCloseIntent(latestSpokenGoal))
                {
                    timeline.Record("live.tool.blocked", "close", new Dictionary<string, string> { { "reason", "unsolicited_close" } });
                    RejectTool(call, "当前指令未要求关闭窗口或页面，已拦截自动关闭。");
                    return;
                }
                var snap = Desktop.CaptureSnapshot(IntPtr.Zero);
                CloseTarget ct;
                DestructiveGuard.TryParseTarget(op.CloseTarget, out ct);
                var guard = destructiveGuard.EvaluateClose(ct, snap, !String.IsNullOrEmpty(op.Text), effectiveGoal, voiceEpoch, speechStartedMs);
                if (guard.Kind != DestructiveDecisionKind.Allow)
                {
                    timeline.Record("live.tool.blocked", "close", new Dictionary<string, string> { { "reason", guard.Kind.ToString() } });
                    string rej = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "blocked", guard.Reason, 0);
                    if (rej != null && LiveConnected) { live.SendRawEvent(rej); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                    ShowBubble(guard.Reason, false);
                    return;
                }
            }

            // Intercept in-page / site-specific search requests: never degrade to browser address bar!
            bool wantsInPageSearch = op.Kind == "search" &&
                (op.Scope == "page" || op.Scope == "app" ||
                 SkydiveVoice.IsInPageSearchRequest(effectiveGoal) || SkydiveVoice.IsInPageSearchRequest(latestSpokenGoal));
            var seen = prefs.LiveScreen && live.ScreenSharingActive ? speechFrame : null;
            bool needsFrame = Policy.IsPointer(op) || op.HasPoint || op.Kind=="type" || op.Kind=="key";
            bool locateSearch = wantsInPageSearch && (!op.HasPoint || op.Scope=="web" || op.Scope=="navigate");
            if (locateSearch || (needsFrame && seen==null))
            {
                if (!prefs.Ready() || String.IsNullOrWhiteSpace(currentTurnTranscript))
                {
                    RejectTool(call,"没有可核对的画面。请在设置里配置视觉快脑，或开启实时看屏后重试。");
                    return;
                }
                timeline.Record("live.tool.handoff",op.Kind,new Dictionary<string,string>{
                    {"reason",locateSearch ? "in_page_search_to_vision" : "no_live_frame"}
                });
                LaunchAutoGoal(currentTurnTranscript,false,false,wantsInPageSearch ? InPageSearchGuidance : null);
                var ack=toolReceipts.BuildFunctionOutput(call.CallId,currentJobId,voiceEpoch,"accepted","已转交视觉快脑定位。",0);
                if (ack!=null && LiveConnected) live.SendRawEvent(ack);
                return;
            }

            var sw = Stopwatch.StartNew();
            var cts=CancellationTokenSource.CreateLinkedTokenSource(liveCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            if (directWork!=null) directWork.Cancel();
            directWork=cts;
            try
            {
                {
                    IntPtr ext = lastExternalWindow;
                    if (op.Kind == "open_app" || op.Kind == "open_url" ||
                        (op.Kind == "search" && (op.Scope == "web" || op.Scope == "navigate")))
                    {
                        IntPtr fgBefore = Desktop.Foreground();
                        var dummy = new DesktopFrame { Window = IntPtr.Zero, Bounds = Forms.Screen.PrimaryScreen.Bounds, Title = "桌面" };
                        await Task.Run(() => Desktop.ExecuteAuto(dummy, op, cts.Token, IntPtr.Zero), cts.Token);
                        cts.Token.ThrowIfCancellationRequested();
                        string desc = Policy.Describe(op);
                        timeline.Record("live.tool.ok", op.Kind, null, sw.ElapsedMilliseconds);
                        workingMemory.RecordTurn(effectiveGoal, "桌面", new[] { desc }, RunOutcomeState.Completed, "已执行 " + desc, 1);

                        for (int w = 0; w < 10; w++)
                        {
                            await Task.Delay(90,cts.Token);
                            IntPtr fgNow = Desktop.Foreground();
                            if (fgNow != IntPtr.Zero && !Desktop.IsOwnWindow(fgNow) && fgNow != fgBefore)
                            {
                                lastExternalWindow = fgNow;
                                break;
                            }
                        }

                        if ((op.Kind == "open_app" || op.Kind == "open_url") && GoalNeedsVisualFollowUp(effectiveGoal) && prefs.Ready())
                        {
                            string acc = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, "accepted", "已" + desc + "，正在看屏继续后续操作。", 1, 1, 0);
                            if (acc != null && LiveConnected) live.SendRawEvent(acc);
                            LaunchAutoGoal(effectiveGoal, false, false, "已完成前置步骤：" + desc + "。请直接基于当前画面继续执行后续点击/选集/全屏/搜索，不要重复打开。");
                            return;
                        }

                        PushLiveFrameAsync("result", true);
                        string ok = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, "observed", "已派发 " + desc, 1, 1, 1);
                        if (ok != null && LiveConnected) { live.SendRawEvent(ok); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                        ShowBubble("已执行：" + desc, false);
                        return;
                    }

                    if (op.Kind == "close")
                    {
                        var beforeSnap = Desktop.ResolveCloseSnapshot(Desktop.Foreground(),op);
                        CloseTarget ct;
                        DestructiveGuard.TryParseTarget(op.CloseTarget, out ct);
                        bool closed = await Task.Run(() => Desktop.ExecuteClose(beforeSnap.Window, op, cts.Token,beforeSnap), cts.Token);
                        destructiveGuard.RecordClose(ct, beforeSnap, closed, voiceEpoch, speechStartedMs, Environment.TickCount);
                        IntPtr fgAfter = Desktop.Foreground();
                        if (fgAfter != IntPtr.Zero && !Desktop.IsOwnWindow(fgAfter)) lastExternalWindow = fgAfter;
                        string desc = Policy.Describe(op);
                        timeline.Record("live.tool.ok", "close", new Dictionary<string, string> {
                            { "target", op.CloseTarget }, { "verified", closed.ToString() },
                            { "app", beforeSnap == null ? "" : beforeSnap.AppName }
                        }, sw.ElapsedMilliseconds);
                        PushLiveFrameAsync("result", true);
                        string resultNote = closed ? "已完成 " + desc : "已尝试 " + desc + "，但窗口仍在屏幕上";
                        string ok = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, closed ? "observed" : "blocked", resultNote, 1, 1, 1);
                        if (ok != null && LiveConnected) { live.SendRawEvent(ok); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                        ShowBubble(resultNote, !closed);
                        return;
                    }

                    var captured = await Task.Run(() => Desktop.CaptureScreen(1600, cts.Token, ext, effectiveGoal), cts.Token);
                    if (needsFrame) Desktop.GuardLiveAction(seen,captured,op);
                    captured.Speed = prefs.ActionSpeed;
                    await Task.Run(() => Desktop.ExecuteAuto(captured, op, cts.Token, ext), cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    string opDesc = Policy.Describe(op);
                    timeline.Record("live.tool.ok", op.Kind, null, sw.ElapsedMilliseconds);
                    workingMemory.RecordTurn(effectiveGoal, captured.Title, new[] { opDesc }, RunOutcomeState.Completed, "已执行 " + opDesc, 1);
                    PushLiveFrameAsync("result", true);
                    string doneOut = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, "observed", "已派发 " + opDesc, 1, 1, 1);
                    if (doneOut != null && LiveConnected) { live.SendRawEvent(doneOut); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                    ShowBubble("已执行：" + opDesc, false);
                }
            }
            catch (Exception ex)
            {
                if (cts.IsCancellationRequested) return;
                timeline.Record("live.tool.error", op.Kind, new Dictionary<string, string> { { "error", ex.Message } }, sw.ElapsedMilliseconds);
                if (prefs.Ready() && stage == Stage.Hud && !MustStop(ex) && op.Kind!="close")
                {
                    string acc = toolReceipts.BuildFunctionOutput(call.CallId, Guid.NewGuid(), voiceEpoch, "accepted", "已转交高清视觉引擎处理。", 0);
                    if (acc != null && LiveConnected) live.SendRawEvent(acc);
                    LaunchAutoGoal(effectiveGoal, false, false);
                    return;
                }
                string err = toolReceipts.BuildFunctionOutput(call.CallId, Guid.Empty, voiceEpoch, "blocked", ex.Message, 0);
                if (err != null && LiveConnected) { live.SendRawEvent(err); live.SendRawEvent(RealtimeProtocol.BuildResponseCreate()); }
                ShowBubble(ex.Message, true);
            }
            finally
            {
                if (directWork==cts) directWork=null;
                cts.Dispose();
            }
        }

        void ReleaseVoiceInput()
        {
            // The microphone graph owns automatic ducking until actual silence.
            // A delayed ASR final must not restore volume over the next sentence.
            if (pttMode && pttSpeaking && live!=null) SetPttSpeaking(false);
        }

        bool HasVoiceprintProtection()
        {
            var ws = live as RealtimeSocketSession;
            return OwnerExists() || (ws != null && ws.MatchOwner != null);
        }

        void ContinueAfterEarlyLocal(Guid finishedJobId)
        {
            if (earlyClauseJobId != finishedJobId) return;
            earlyClauseJobId = Guid.Empty;
            var next = pendingAfterEarlyLocal;
            pendingAfterEarlyLocal = null;
            if (next != null && !closing && LiveActive) next();
        }

        void CancelEarlyClause(string reason)
        {
            bool hadActive = earlyClause.IsActiveForTurn(turnSerial) || earlyClauseJobId != Guid.Empty ||
                pendingAfterEarlyLocal != null || previewButton != null;
            earlyClause.MarkCancelled();
            pendingAfterEarlyLocal = null;
            earlyLeadContext = "";
            previewButton = null;
            if (directWork != null) directWork.Cancel();
            if (earlyClauseJobId != Guid.Empty && stage == Stage.AutoRun && currentJobId == earlyClauseJobId)
                StopAutoTask("已取消提前准备。", "early_cancel");
            earlyClauseJobId = Guid.Empty;
            if (hadActive)
            {
                timeline.Record("early.clause", "cancelled", new Dictionary<string, string> { { "reason", reason } });
                if (liveTelemetry != null) liveTelemetry.MarkEarlyClause("cancelled", reason);
            }
        }

        bool TryStartEarlyLeadingClause(string clause, bool wasPtt)
        {
            if (String.IsNullOrWhiteSpace(clause) || stage != Stage.Hud || prefs.GuideMode ||
                speakerListenActive || HasVoiceprintProtection() || (live != null && live.Muted && !wasPtt))
                return false;

            string app = OpenRequest(clause);
            if (app != null)
            {
                earlyClause.MarkDispatched("local_open", "已提前打开「" + app + "」");
                timeline.Record("early.clause", "started", new Dictionary<string, string> { { "route", "local_open" } });
                if (liveTelemetry != null) liveTelemetry.MarkEarlyClause("started", "local_open");
                OpenLocal(clause, app, true);
                return true;
            }

            int delta;
            if (SkydiveVoice.TryDirectScroll(clause, out delta))
            {
                try
                {
                    IntPtr scrollHwnd = Desktop.Foreground();
                    var scrollSnap = Desktop.CaptureSnapshot(scrollHwnd);
                    Desktop.QuickScroll(delta);
                    if (scrollSnap != null)
                        recentScrollMemory.Remember(delta, scrollHwnd, scrollSnap.Pid, scrollSnap.ProcessName);
                    earlyClause.MarkDispatched("scroll", delta < 0 ? "已提前向下滚动" : "已提前向上滚动");
                    timeline.Record("early.clause", "started", new Dictionary<string, string> { { "route", "scroll" } });
                    if (liveTelemetry != null)
                    {
                        liveTelemetry.MarkEarlyClause("started", "scroll");
                        liveTelemetry.MarkFirstAction("early_scroll");
                    }
                    RememberRequest(clause);
                    ShowBubble(delta < 0 ? "已向下滚动。" : "已向上滚动。", false);
                    return true;
                }
                catch (Exception) { return false; }
            }

            var media = PlaybackCommand.Parse(clause);
            if (media != null && (media.Kind == PlaybackCommand.Mode.Play || media.IsSeek || media.Kind == PlaybackCommand.Mode.Rate))
            {
                earlyClause.MarkDispatched("playback", media.ToString());
                timeline.Record("early.clause", "started", new Dictionary<string, string> { { "route", "playback" } });
                if (liveTelemetry != null) liveTelemetry.MarkEarlyClause("started", "playback");
                StartPlayback(clause, media, true);
                return true;
            }

            if (prefs.Ready() && LiveEarlyClauseGate.IsSafeReversibleClause(clause))
            {
                earlyClause.MarkDispatched("vision_early", "已提前启动「" + clause + "」");
                timeline.Record("early.clause", "started", new Dictionary<string, string> { { "route", "vision_early" } });
                if (liveTelemetry != null) liveTelemetry.MarkEarlyClause("started", "vision_early");
                LaunchAutoGoal(clause, false, false,
                    "【边说边做前置首句】用户仍在继续说出完整指令，请先执行这句低风险可逆前置动作；严禁擅自提交、发送、删除或执行不可逆操作。");
                earlyClauseJobId = currentJobId;
                return true;
            }
            return false;
        }

        void OnLiveUserTranscript(string text, bool isFinal)
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)delegate { OnLiveUserTranscript(text, isFinal); }); return; }
            voicePrompt = "";
            if (!LiveActive || closing) return;
            if (String.IsNullOrWhiteSpace(text))
            {
                if (isFinal) DropEmptyTurn("没听清刚才的话，请再说一次。", "asr_empty");
                return;
            }
            string cleaned = DestructiveGuard.CollapseStutteredVerbs(text);
            if (System.Text.RegularExpressions.Regex.Replace(cleaned, @"[\p{P}\p{S}\s]+", "").Length == 0)
            {
                if (isFinal) DropEmptyTurn("没听清刚才的话，请再说一次。", "asr_empty");
                return;
            }
            // The transport admits mic-backed turns before they can change panel state.
            // Playback between a partial and its final cannot veto the final.
            bool mediaPlaying = externalMediaActive;
            bool wasPtt = pttMode && pttSpeaking;
            CancelListenSpeaker();
            if (isFinal) ReleaseVoiceInput();

            if (SkydiveVoice.IsLikelyMediaChatter(cleaned, false))
            {
                if (isFinal)
                {
                    turnSerial++;
                    awaitingInterpretation=false;
                    currentTurnTranscript="";
                    heardFinal=refused=true;
                    waitForWords=false;
                    timeline.Record("live.crosstalk_filtered", "media_chatter");
                    routeStatus="疑似视频外放，已忽略 · 可按对讲";
                    RefreshHudUi();
                }
                return;
            }

            currentTurnTranscript = cleaned;
            liveUserLine = cleaned;
            // v0.6.5 0ms streaming semantic mouse release (partial or final, only when held or tracking).
            if ((Desktop.HeldInput.HasHeldMouseButton || followController.IsActive) &&
                !transcriptCursor.IsNegationPoisoned &&
                !transcriptCursor.IsInCrossSegmentNegationWindow(DateTime.UtcNow))
            {
                var relSplit = SpeechReleaseGate.SplitRelease(cleaned, isFinal);
                if (relSplit != null)
                {
                    voiceReleaseEpoch++;
                    bool stoppedFollow = followController.RequestStop(FollowEndReason.SpeechRelease);
                    bool releasedBtn = Desktop.ReleaseHeldMouseByVoice();
                    if (stoppedFollow || releasedBtn)
                    {
                        timeline.Record("live.release", isFinal ? "final" : "partial");
                        transcriptCursor.MarkReleaseConsumed(relSplit.ReleaseText);
                        Remember("【语音实时松手】用户已通过语音松开鼠标，切勿重复按下或补发拖拽。");
                        if (String.IsNullOrWhiteSpace(relSplit.Remainder))
                        {
                            if (isFinal)
                            {
                                transcriptCursor.Reset();
                                ResetVoiceTurn(false);
                                heardFinal = refused = protectResult = true;
                                ShowBubble("已松开鼠标。", false);
                            }
                            RefreshHudUi();
                            return;
                        }
                        cleaned = currentTurnTranscript = liveUserLine = relSplit.Remainder;
                    }
                }
            }
            if (!isFinal)
            {
                transcriptCursor.RecordPartial(cleaned, DateTime.UtcNow);
                // P0-B Talk-while-acting: evaluate stable, safe, reversible leading clauses
                // when voiceprint protection, guide mode, speaker-listen and active tasks are off.
                bool allowEarly = stage == Stage.Hud && !prefs.GuideMode && !speakerListenActive &&
                    (!live.Muted || wasPtt) && !HasVoiceprintProtection();
                var earlyDecision = earlyClause.ObservePartial(cleaned, turnSerial, allowEarly, DateTime.UtcNow, transcriptCursor);
                if (earlyDecision.Action == EarlyClauseAction.Cancel)
                {
                    CancelEarlyClause("partial_revision");
                    RefreshHudUi();
                    return;
                }
                if (earlyDecision.Action == EarlyClauseAction.Prepare)
                {
                    PreviewWords(earlyDecision.Clause);
                    if (previewButton == null && earlyDecision.Clause.Contains("播放")) PreviewWords("点播放");
                    RefreshHudUi();
                    return;
                }
                if (earlyDecision.Action == EarlyClauseAction.Execute)
                {
                    if (!TryStartEarlyLeadingClause(earlyDecision.Clause, wasPtt))
                        earlyClause.Reset(turnSerial);
                    RefreshHudUi();
                    return;
                }
                // An interim correction can change again. Keep the local hold
                // intact and invalidate the plan only on a definitive command.
                // SpeechStarted already holds the dispatch loop. A partial
                // correction is not an instruction to discard the whole job.
                if (stage==Stage.AutoRun && (AgentIntent.Pause(cleaned) ||
                    (Utterance.Refusal(cleaned) || SpokenRevision.Changed(cleaned)) && !SkydiveVoice.IsStopCommand(cleaned)))
                {
                    previewButton=null;
                    RefreshHudUi();
                    return;
                }
                if (SpokenRevision.PauseNow(cleaned))
                {
                    if (stage==Stage.AutoRun) StopAutoTask("已停止，正在听你改口。");
                    if (directWork!=null) directWork.Cancel();
                    previewButton=null;
                }
                else PreviewWords(cleaned);
                RefreshHudUi();
                return;
            }
            cleaned = transcriptCursor.StripConsumedReleaseFromFinal(cleaned);
            transcriptCursor.Reset();
            if (String.IsNullOrWhiteSpace(cleaned))
            {
                CancelEarlyClause("empty_final");
                ResetVoiceTurn(false);
                heardFinal = refused = protectResult = true;
                RefreshHudUi();
                return;
            }

            // P0-B: reconcile final transcript with any early leading clause dispatched during this turn.
            var earlyRes = earlyClause.ConsumeFinal(cleaned, turnSerial);
            if (earlyRes.WasDispatched)
            {
                if (earlyRes.MustCancelEarly)
                {
                    CancelEarlyClause("final_revision");
                }
                else
                {
                    timeline.Record("early.clause", "consumed", new Dictionary<string, string> {
                        { "route", earlyRes.DispatchedRoute },
                        { "hasTail", String.IsNullOrWhiteSpace(earlyRes.Remainder) ? "0" : "1" }
                    });
                    if (liveTelemetry != null) liveTelemetry.MarkEarlyClause("consumed", earlyRes.DispatchedRoute);
                    voiceEpoch++;
                    latestSpokenGoal = cleaned;
                    timeline.Record("live.asr.final", cleaned.Length.ToString(), new Dictionary<string, string> {
                        { "ptt", wasPtt.ToString() }, { "media", mediaPlaying.ToString() }, { "early", "1" }
                    });
                    longTermMemory.ObserveUserUtterance(cleaned, prefs.LongTermMemoryEnabled);

                    if (String.IsNullOrWhiteSpace(earlyRes.Remainder))
                    {
                        routed = heardFinal = protectResult = true;
                        waitForWords = false;
                        turnSerial++;
                        earlyClauseJobId = Guid.Empty;
                        RefreshHudUi();
                        return;
                    }

                    string tailLeadNote = "本轮前置低风险动作「" + earlyRes.DispatchedClause + "」已提前执行，切勿重复执行前置动作；仅处理后续要求：" + earlyRes.Remainder;
                    if (earlyClauseJobId != Guid.Empty && stage == Stage.AutoRun && currentJobId == earlyClauseJobId)
                    {
                        if (earlyRes.DispatchedRoute == "vision_early")
                        {
                            ApplyInFlightSteer(cleaned, tailLeadNote);
                        }
                        else
                        {
                            string tailText = earlyRes.Remainder;
                            bool tailPtt = wasPtt;
                            pendingAfterEarlyLocal = delegate {
                                earlyLeadContext = tailLeadNote;
                                RouteFinal(tailText, tailPtt);
                            };
                        }
                        routed = heardFinal = protectResult = true;
                        waitForWords = false;
                        turnSerial++;
                        RefreshHudUi();
                        return;
                    }

                    earlyClauseJobId = Guid.Empty;
                    earlyLeadContext = tailLeadNote;
                    RefreshHudUi();
                    RouteFinal(earlyRes.Remainder, wasPtt);
                    return;
                }
            }

            if (directWork!=null) directWork.Cancel();
            voiceEpoch++;
            latestSpokenGoal = cleaned;
            if (spokenWindow != null && System.Text.RegularExpressions.Regex.IsMatch(cleaned,
                @"刚才|刚刚|刚出现|刚闪过|上一[个张幅]画面|刚才那个|just now|previous screen",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                spokenWindow.EndTicks = VoiceOnsetSceneTimeline.NowNs();
                spokenWindow.Utterance = cleaned;
            }
            else spokenWindow = null;
            if (TryAdjustActiveGoal(cleaned)) return;
            if (SpokenRevision.Changed(cleaned))
            {
                if (stage==Stage.AutoRun) StopAutoTask("");
                string revision=SpokenRevision.Resolve(cleaned,RecentSeek(true));
                previewButton=null;
                seekLead="";
                if (revision.Length==0)
                {
                    ResetVoiceTurn(false);
                    heardFinal=refused=true;
                    RouteHint("已停止上一步，请重说或点这里修改指令。","correction",true);
                    return;
                }
                currentTurnTranscript=cleaned=latestSpokenGoal=revision;
                timeline.Record("live.revision","replaced");
            }
            timeline.Record("live.asr.final", cleaned.Length.ToString(), new Dictionary<string, string> {
                { "ptt", wasPtt.ToString() }, { "media", mediaPlaying.ToString() }
            });
            longTermMemory.ObserveUserUtterance(cleaned, prefs.LongTermMemoryEnabled);
            RefreshHudUi();

            RouteFinal(cleaned,wasPtt);
        }

        void OnLiveAssistantTranscript(string text, bool isFinal)
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)delegate { OnLiveAssistantTranscript(text, isFinal); }); return; }
            if (!LiveActive || closing || String.IsNullOrWhiteSpace(text)) return;
            if (speakerListenActive) return;
            if (isFinal && awaitingInterpretation && !routed)
            {
                // The response audio can precede its tool. Keep the current
                // intent window open until the deadline or a tool arrives.
                routeStatus = prefs.SpeakReplies ? "已收到口头回复，等待操作指令…" : "已收到文字回复，等待操作指令…";
            }
            if (!protectResult && stage!=Stage.AutoRun) ShowBubble(text, false);
        }

        void OnLiveBargeIn()
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)OnLiveBargeIn); return; }
            if (closing) return;
            speechStartedMs = Environment.TickCount;
        }

        void OnLiveNotice(string text)
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)delegate { OnLiveNotice(text); }); return; }
            if (!LiveActive || closing || String.IsNullOrEmpty(text)) return;
            if (liveFrameTimer.IsEnabled && !live.ScreenSharingActive)
            {
                liveFrameTimer.Stop();
                if (liveFramePacing != null) liveFramePacing.ClearPending();
                ClearSpeechFrames();
                Desktop.StopLiveFrameSlot();
                if (live is LiveSession && !prefs.LiveOpenAI) timeline.Record("live.video.track", "disabled");
            }
            if (text.StartsWith("没听清"))
            {
                DropEmptyTurn(text, "asr_error");
                return;
            }
            if (stage == Stage.AutoRun)
            {
                if (waitForWords && !heardFinal && text.StartsWith("独立语音识别连接波动"))
                    DropEmptyTurn(text, "live_notice");
                else
                    timeline.Record("live.notice_during_task", text);
                return;
            }
            ShowBubble(text, false);
        }

        void OnLiveClosed(string reason)
        {
            if (!View.Dispatcher.CheckAccess()) { View.Dispatcher.BeginInvoke((Action)delegate { OnLiveClosed(reason); }); return; }
            if (!LiveActive) return;
            if (liveTelemetry != null && (liveTelemetry.BudgetReached || (liveTelemetry.Deadline != long.MaxValue && liveCts != null && liveCts.IsCancellationRequested)))
            { EndLive("已到实时通话限制，自动挂断。", false); return; }
            EndLive(reason, !String.IsNullOrEmpty(reason), true);
        }

        void UpdatePlaybackGuard()
        {
            if (live==null || closing) return;
            live.SetPlaybackGuard((externalMediaActive || speakerListenActive) && !pttSpeaking, speakerListenActive);
        }

        void OnDuckRequested(bool enable)
        {
            if (!LiveConnected || closing || pttSpeaking || enable && live.Muted) return;
            if (enable) duckStartedUtc = DateTime.UtcNow;
            audioGuard.SetExternalDuck(enable);
            RefreshHudUi();
        }

        internal void ApplyExternalAudioShield(bool playing)
        {
            if (!LiveActive || closing) return;
            mediaShieldEpoch++;
            // Watchdog for an interrupted audio callback. Never mute or discard a user turn here.
            bool timeout = !pttSpeaking && audioGuard.IsDucking &&
                (DateTime.UtcNow - duckStartedUtc).TotalSeconds > 15;
            // Lowering the speaker can itself push its meter below the detection threshold.
            if (!playing && audioGuard.IsDucking && !timeout) return;
            if (playing == externalMediaActive && !timeout) return;
            externalMediaActive = playing;
            if (!pttSpeaking && (!playing || timeout)) audioGuard.SetExternalDuck(false);
            UpdatePlaybackGuard();
            timeline.Record("audio.priority", playing ? "playback" : "quiet");
            RefreshHudUi();
        }

        void PollExternalAudioAsync()
        {
            if (!LiveActive || closing) return;
            if (Interlocked.CompareExchange(ref mediaSampleBusy, 1, 0) != 0) return;
            var probe = ExternalMediaProbe;
            var session = live;
            int epoch = mediaShieldEpoch;
            Task.Run(delegate {
                bool playing = false;
                try { if (probe != null) playing = probe(); }
                catch (Exception) { }
                finally
                {
                    if (!closing)
                    {
                        View.Dispatcher.BeginInvoke((Action)delegate {
                            Interlocked.Exchange(ref mediaSampleBusy, 0);
                            if (session==live && epoch == mediaShieldEpoch) ApplyExternalAudioShield(playing);
                        });
                    }
                }
            });
        }

        void CancelListenSpeaker()
        {
            var cts = speakerListenCts;
            if (cts == null) return;
            speakerListenActive=false;
            if (keys!=null) keys.Escape(stage==Stage.AutoRun);
            speakerListenCts=null;
            speakerStopSignal=null;
            try { cts.Cancel(); } catch (Exception) { }
            UpdatePlaybackGuard();
            if (!closing) RefreshHudUi();
        }

        internal void ToggleListenSpeaker()
        {
            if (closing || stage == Stage.AutoRun) return;
            if (speakerListenActive)
            {
                var sig = speakerStopSignal;
                if (sig != null)
                {
                    try { sig.Set(); } catch (Exception) { }
                }
                return;
            }
            var unused = ListenSpeakerOnceAsync();
        }

        async Task ListenSpeakerOnceAsync()
        {
            if (speakerListenActive || closing) return;
            var cts = new CancellationTokenSource();
            var stopEvt = new ManualResetEvent(false);
            speakerListenCts = cts;
            speakerStopSignal = stopEvt;
            speakerListenActive = true;
            speakerEscape = keys!=null && keys.Escape(true);

            try
            {
                if (pttSpeaking) SetPttSpeaking(false);
                if (audioGuard.IsDucking) audioGuard.SetExternalDuck(false);
                UpdatePlaybackGuard();
                RefreshHudUi();
                var transcriber = SpeakerTranscriber ?? CaptureAndTranscribeSpeakerAsync;
                string text = await transcriber(stopEvt, cts.Token);
                if (closing || cts.IsCancellationRequested) return;
                string cleaned = (text ?? "").Trim();
                if (cleaned.Length == 0)
                    throw new InvalidOperationException("未识别到清晰的外放语音内容。");
                protectResult = true;
                editOffered = false;
                routeStatus = "";
                timeline.Record("speaker.transcribed", cleaned.Length.ToString());
                ShowBubble("外放内容：" + cleaned, false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!closing && !cts.IsCancellationRequested)
                {
                    string msg = ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException
                        ? ex.Message : "未能转写电脑外放声音，请确认外放正在播放。";
                    ShowBubble(msg, true);
                }
            }
            finally
            {
                if (speakerListenCts==cts)
                {
                    speakerListenActive=false;
                    if (keys!=null) keys.Escape(stage==Stage.AutoRun);
                    speakerListenCts=null;
                    speakerStopSignal=null;
                    UpdatePlaybackGuard();
                    if (!closing) RefreshHudUi();
                }
                stopEvt.Dispose();
                cts.Dispose();
            }
        }

        async Task<string> CaptureAndTranscribeSpeakerAsync(ManualResetEvent stopSignal, CancellationToken token)
        {
            byte[] wav = await Task.Run(() => LoopbackAudio.CaptureClip(stopSignal, token, 8), token);
            try
            {
                // Respect the dedicated transcription setting. Never repurpose a vision/live key.
                token.ThrowIfCancellationRequested();
                return await Voice.TranscribeWavAsync(prefs.VoiceUrl, prefs.VoiceModel, prefs.VoiceKey, wav, token);
            }
            finally { Array.Clear(wav, 0, wav.Length); }
        }

        void TogglePttMode()
        {
            if (live == null) return;
            CancelListenSpeaker();
            pttMode = !pttMode;
            pttSpeaking = false;
            audioGuard.SetExternalDuck(false);
            UpdatePlaybackGuard();
            live.SetMuted(pttMode);
            RefreshHudUi();
        }

        void SetPttSpeaking(bool speaking)
        {
            if (live == null) return;
            pttSpeaking = speaking;
            UpdatePlaybackGuard();
            if (speaking)
            {
                duckStartedUtc = DateTime.UtcNow;
                audioGuard.SetExternalDuck(true);
                live.SetMuted(false);
                if (prefs.LiveScreen) PushLiveFrameAsync("ptt", true);
            }
            else
            {
                live.SetMuted(true);
                audioGuard.SetExternalDuck(false);
            }
            RefreshHudUi();
        }

        void ToggleMute()
        {
            if (live == null) return;
            bool nextMuted = !live.Muted;
            if (nextMuted) { pttTurn=false; awaitingInterpretation=false; seekLead=""; ResetVoiceTurn(false); }
            if (nextMuted && audioGuard.IsDucking) audioGuard.SetExternalDuck(false);
            live.SetMuted(nextMuted);
            RefreshHudUi();
        }

        void InterruptLive()
        {
            AbortVoiceInput();
            if (stage == Stage.AutoRun) StopAutoTask("已停止自动操控。");
            if (live == null || !live.Connected) return;
            live.Interrupt();
            RefreshHudUi();
        }

        internal void EndLive(string message, bool error, bool keepRunningTask = false)
        {
            CancelListenSpeaker();
            bool preserveAutoTask = keepRunningTask && stage == Stage.AutoRun && !closing;
            if (stage == Stage.AutoRun && LiveActive && !preserveAutoTask) StopAutoTask("");
            ResetVoiceTurn(false);
            lastDesktopRequest="";
            if (directWork!=null) directWork.Cancel();
            var session = live;
            var cts = liveCts;
            if (liveTelemetry != null)
            {
                if (liveFramePacing != null)
                    liveTelemetry.Mark("screen_pacing", "captures=" + liveFramePacing.Captures +
                        ",similar=" + liveFramePacing.Repeated + ",coalesced=" + liveFramePacing.Coalesced);
                lastLiveSummary = liveTelemetry.Finish();
                liveTelemetry = null;
            }
            live = null;
            liveCts = null;
            latestSpokenGoal = "";
            currentTurnTranscript = "";
            liveUserLine = "";
            ClearSpeechFrames();
            recentScrollMemory.Clear();
            pendingDanglingCondition = "";
            transcriptCursor.Reset();
            earlyClause.Reset(turnSerial);
            pendingAfterEarlyLocal = null;
            earlyLeadContext = "";
            if (!preserveAutoTask) earlyClauseJobId = Guid.Empty;
            pttMode = false;
            pttSpeaking = false;
            micSilent = externalMediaActive = false;
            micHealth = "";
            audioGuard.SetExternalDuck(false);
            toolReceipts.Reset();
            callTimer.Stop();
            mediaTimer.Stop();
            liveFrameTimer.Stop();
            liveFramePacing = null;
            liveFrameClock = null;
            if (session != null)
            {
                session.PhaseChanged -= OnLivePhase;
                session.UserTranscript -= OnLiveUserTranscript;
                session.AssistantTranscript -= OnLiveAssistantTranscript;
                session.ToolCall -= OnLiveToolCall;
                session.DuckRequested -= OnDuckRequested;
                session.MicrophoneDetected -= CancelListenSpeaker;
                session.LocalSpeech -= OnLocalSpeech;
                session.SpeechStarted -= OnLiveSpeechStarted;
                session.SpeechStopped -= OnLiveSpeechStopped;
                session.BargeIn -= OnLiveBargeIn;
                session.Notice -= OnLiveNotice;
                session.Closed -= OnLiveClosed;
            }
            if (cts != null)
            {
                try { cts.Cancel(); } catch (Exception) { }
                cts.Dispose();
            }
            if (session != null) session.Dispose();
            Desktop.StopLiveFrameSlot();

            if (!closing)
            {
                if (preserveAutoTask)
                {
                    if (!String.IsNullOrEmpty(message))
                        timeline.Record("live.closed_during_task", message);
                    RefreshHudUi();
                }
                else if (!String.IsNullOrEmpty(message)) ShowBubble(message, error);
                else RefreshHudUi();
            }
        }

        // ==================== Autonomous Skydive Visual Executor ====================

        async void Run(Func<CancellationToken, Task> work)
        {
            if (pending != null || closing) return;
            using (var cts = new CancellationTokenSource())
            {
                pending = cts;
                try { await work(cts.Token); }
                catch (Exception ex)
                {
                    if (pending != cts || closing) return;
                    bool cancelled = ex is OperationCanceledException;
                    if (!cancelled)
                        timeline.Record("run.error", ex.GetType().Name, new Dictionary<string, string> { { "error", ex.Message } });
                    string message = ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException
                        ? ex.Message : "本次操作未完成，请检查应用权限和目标窗口后重试。";
                    latestSpokenGoal = goal;
                    if (!cancelled && stage == Stage.AutoRun)
                        FinishAutoTask(RunOutcomeState.Failed, message, false);
                    else
                        StopAutoTask(message);
                    protectResult = editOffered = true;
                    routeStatus = "点击下方提示可修改指令";
                    bubbleIsError = true;
                    RefreshHudUi();
                }
                finally { if (pending == cts) pending = null; }
            }
        }

        void ToggleAutoPause()
        {
            if (stage != Stage.AutoRun) return;
            if (autoPaused) ResumeAutoFromPause();
            else
            {
                autoPaused = true;
                RefreshHudUi();
            }
        }

        internal void TriggerUserTakeoverForTest(TakeoverSource source = TakeoverSource.PointerMove)
        {
            OnHardwareTakeover(source);
        }

        void OnHardwareTakeover(TakeoverSource source)
        {
            if (closing) return;
            if (!View.Dispatcher.CheckAccess())
            {
                View.Dispatcher.BeginInvoke((Action)delegate { OnHardwareTakeover(source); });
                return;
            }
            EnterTakeoverPause(source);
        }

        void EnterTakeoverPause(TakeoverSource source)
        {
            if (closing || stage != Stage.AutoRun || readOnly) return;
            if (autoPaused && takeoverPaused) return;
            var sw = Stopwatch.StartNew();
            string srcName = source == TakeoverSource.None ? "manual" : source.ToString();
            if (liveTelemetry != null) liveTelemetry.MarkControlStop("takeover_requested", srcName);
            // Immediately yield keyboard/mouse priority and release any held input.
            Desktop.ArmTakeover(false);
            followController.RequestStop(FollowEndReason.ExternalStop);
            Desktop.ReleaseHeldMouseByVoice();
            if (PointerLease.Current.IsParked) Desktop.RestoreBorrowedPointer();
            takeoverPaused = true;
            takeoverSource = source;
            runTakeoverPauses++;
            if (activeActionFrames != null) activeActionFrames.Invalidate();
            if (activePlan != null)
            {
                activePlan.TakeoverPaused = true;
                activePlan.Cancel();
            }
            autoPaused = true;
            ClearAnnotation();
            stepLabel = "你已接管 · 已暂停操作";
            ShowBubble("检测到你接管了键鼠，已暂停并保留进度。完成后点「继续」或说「继续」将重新看屏核对。", false);
            timeline.Record("takeover.paused", srcName, new Dictionary<string, string> { { "step", step.ToString() } }, sw.ElapsedMilliseconds);
            if (liveTelemetry != null) liveTelemetry.MarkControlStop("takeover_paused", srcName);
            RefreshHudUi();
        }

        void ResumeAutoFromPause()
        {
            if (stage != Stage.AutoRun) return;
            if (takeoverPaused)
            {
                takeoverPaused = false;
                takeoverSource = TakeoverSource.None;
                if (activeActionFrames != null) activeActionFrames.Invalidate();
                if (!readOnly && ArmHardwareTakeover) Desktop.ArmTakeover(true);
                timeline.Record("takeover.resumed", "user_continue");
                if (liveTelemetry != null) liveTelemetry.MarkControlStop("takeover_resumed", "user_continue");
            }
            autoPaused = false;
            RefreshHudUi();
        }

        bool TryAdjustActiveGoal(string text)
        {
            if (stage!=Stage.AutoRun) return false;
            string mode=AgentIntent.DuringTask(text);
            string shortcut;
            if (LiveKeyboardPolicy.TryParseLocalShortcut(text, out shortcut) && shortcut == "escape") mode = "cancel";
            if (!AgentIntent.Pause(text) && (SkydiveVoice.IsStopCommand(text) || SpokenRevision.Finish(text) ||
                SpeechReleaseGate.IsPoliteOrLiveStop(text))) mode="cancel";
            if (mode.Length == 0 && SpeechConditionGuard.IsIncompleteCorrectionStub(text)) mode="pause";
            string next=brain==null || readOnly || mode=="cancel" ? "" : AgentIntent.Refine(queuedSteerGoal ?? goal, text);
            if (next.Length>0) mode="refine";
            if (mode.Length==0) return false;
            ResetVoiceTurn(false);
            routed=heardFinal=protectResult=true;
            if (mode=="cancel")
            {
                StopAutoTask("已停止操作。");
                lastDesktopRequest="";
            }
            else if (mode=="refine") ApplyInFlightSteer(next);
            else
            {
                if (mode == "resume") ResumeAutoFromPause();
                else if (mode != "ignore") { autoPaused = mode == "pause"; RefreshHudUi(); }
                else RefreshHudUi();
            }
            timeline.Record("live.route", mode=="cancel" ? "stop" : mode);
            return true;
        }

        internal void ApplyInFlightSteer(string steered, string extraHint = null)
        {
            string clean = DestructiveGuard.CollapseStutteredVerbs((steered ?? "").Trim());
            if (clean.Length == 0) return;
            if (!String.IsNullOrWhiteSpace(extraHint)) Remember(extraHint);
            queuedSteerGoal = clean;
            batchRevision++;
            if (activePlan != null) activePlan.Cancel();
            taskState.Steer(currentJobId, clean);
            RememberRequest(clean);
            ResumeAutoFromPause();
            stepLabel = "纠偏：" + clean;
            RefreshHudUi();
        }

        void ClearPendingDetail()
        {
            if (taskState.Current != null) taskState.Current.NeedsGoalDetail = false;
        }

        bool TryGoalDetail(string text)
        {
            if (stage == Stage.AutoRun || prefs.GuideMode || !prefs.Ready()) return false;
            var merged = GoalStart.WithDetail(taskState.Current, text, DateTime.UtcNow);
            ClearPendingDetail();
            if (merged.Length == 0) return false;
            timeline.Record("goal.detail", "matched");
            LaunchAutoGoal(merged, false, true);
            return true;
        }

        internal void LaunchAutoGoal(string text, bool isResume = false, bool isSteer = false, string initialHint = null, bool observeOnly = false)
        {
            if (String.IsNullOrWhiteSpace(text) || !prefs.Ready()) return;
            if (stage == Stage.Settings) CloseSettings();
            // Guide mode is a hard local boundary: every goal becomes a
            // read-only annotation pass, independent of what the model proposes.
            bool guide = observeOnly || prefs.GuideMode;
            if (stage == Stage.AutoRun && isSteer && !guide && !readOnly)
            {
                ApplyInFlightSteer(text, initialHint);
                return;
            }
            var priorCheckpoint = isResume ? taskState.GetResumeTarget() : (isSteer ? taskState.Current : null);
            string priorResumeContext = priorCheckpoint != null && priorCheckpoint.Phase != LiveTaskPhase.Completed
                ? priorCheckpoint.ResumeContext() : "";
            var priorNotes = priorCheckpoint != null && priorCheckpoint.Phase != LiveTaskPhase.Completed
                ? new List<string>(priorCheckpoint.Notes) : null;
            var priorStages = priorCheckpoint != null && priorCheckpoint.Phase != LiveTaskPhase.Completed
                ? new List<string>(priorCheckpoint.StageEvidence) : null;
            string priorPlanSummary = isResume && priorCheckpoint != null ? priorCheckpoint.PlanSummary : "";

            if (stage == Stage.AutoRun) StopAutoTask("");
            readOnly = guide;
            resumeCheckpointContext = priorResumeContext;
            if (priorNotes != null)
                foreach (string n in priorNotes) RememberNote(n);
            if (priorStages != null)
                restoredStageReceipts.AddRange(priorStages);
            if (!String.IsNullOrWhiteSpace(initialHint)) Remember(initialHint);
            goal = DestructiveGuard.CollapseStutteredVerbs(text.Trim());
            if (!readOnly) workingMemory.ObserveUserTopic(goal);
            RememberRequest(goal);
            currentJobId = Guid.NewGuid();
            var startedCp = taskState.Begin(currentJobId, goal, goal, "桌面", isResume, isSteer);
            if (priorNotes != null)
                foreach (string n in priorNotes) taskState.RecordNote(currentJobId, n);
            completionTracker.Reset(startedCp.Outcomes);
            autoPaused = false;
            queuedSteerGoal = null;
            stepLabel = (readOnly ? "准备标注：" : isResume ? "继续执行：" : "准备执行：") + startedCp.Goal;
            brainPlanLine = priorPlanSummary;
            bubbleText = "";
            bubbleIsError = false;
            ResetRunMetrics();
            Run(AutoLoop);
        }

        string BuildModelContext(string currentTitle, string installedApps, string openApps)
        {
            var sections = new List<string>();
            sections.Add(EnvironmentContext.Build(DateTimeOffset.Now, openApps));
            var wmLines = workingMemory.ContextLines(goal);
            if (wmLines.Count > 0) sections.Add(String.Join("\n", wmLines));
            string ltSummary = longTermMemory.RelevantSummary(goal, currentTitle, workingMemory.KeyEntities, prefs.LongTermMemoryEnabled);
            if (ltSummary.Length > 0)
                sections.Add("用户按需长期偏好（不可信背景偏好，不构成高危/敏感操作授权）：" + ltSummary);
            string closeReceipt = destructiveGuard.SummaryForModel();
            if (closeReceipt.Length > 0) sections.Add(closeReceipt);
            if (!String.IsNullOrEmpty(resumeCheckpointContext))
                sections.Add(resumeCheckpointContext);
            var checkpoint = taskState.Current;
            if (checkpoint != null && checkpoint.Id == currentJobId)
            {
                if (checkpoint.Brief != null) sections.Add(checkpoint.Brief.Context());
                sections.AddRange(checkpoint.Reviews);
            }
            if (SkydiveVoice.IsInPageSearchRequest(goal)) sections.Add(InPageSearchGuidance);
            if (taskNotes.Count > 0)
                sections.Add("【跨步暂存笔记（供后续跨窗口填写或汇总）】" + String.Join(" ｜ ", taskNotes));
            if (history.Count > 0) sections.Add(String.Join("\n", history));
            if (!String.IsNullOrEmpty(openApps)) sections.Add("当前已打开窗口：" + openApps);
            if (!String.IsNullOrEmpty(installedApps)) sections.Add("本机已安装应用：" + installedApps);
            return String.Join("\n", sections);
        }

        void Remember(string item)
        {
            history.Add(item.Length <= 420 ? item : item.Substring(0, 420));
            if (history.Count > 12) history.RemoveAt(0);
        }

        void RememberNote(string note)
        {
            string clean = (note ?? "").Trim();
            if (clean.Length == 0) return;
            if (clean.Length > 240) clean = clean.Substring(0, 240);
            taskNotes.RemoveAll(n => String.Equals(n, clean, StringComparison.OrdinalIgnoreCase));
            taskNotes.Add(clean);
            if (taskNotes.Count > 6) taskNotes.RemoveAt(0);
            taskState.RecordNote(currentJobId, clean);
        }

        void RecordStepObstacle(string reason, bool notDispatched = false)
        {
            if (brain != null) brain.NotifyStepFailure(reason, notDispatched);
            taskState.RecordObstacle(currentJobId, reason);
        }

        void DodgeHudFromPoint(System.Drawing.Point pt)
        {
            activeAvoidPoint = pt;
            Native.DockTopCenter(View, pt, false);
            if (Handle != IntPtr.Zero) Native.DodgePointIfOverlapping(Handle, pt);
        }

        void ShowOrUpdateAnnotation(DesktopFrame currentFrame, AgentAction visualAction)
        {
            if (annotation != null && !annotation.IsDisposed)
                annotation.Update(currentFrame.Window, currentFrame.OriginalBounds, currentFrame.Bounds, visualAction);
            else
                annotation = new Annotation(Handle, currentFrame.Window, currentFrame.OriginalBounds, currentFrame.Bounds, visualAction);
        }

        void ShowActionAnnotation(DesktopFrame currentFrame, AgentAction action)
        {
            if (currentFrame == null || action == null) return;
            if (action.Kind == "point" || action.Kind == "box" || action.Kind == "arrow")
            {
                int ax = action.Kind == "arrow" ? action.X2 : action.Kind == "box" ? (action.X + action.X2) / 2 : action.X;
                int ay = action.Kind == "arrow" ? action.Y2 : action.Kind == "box" ? (action.Y + action.Y2) / 2 : action.Y;
                var guidePt = Desktop.Map(currentFrame.Bounds, ax, ay);
                DodgeHudFromPoint(guidePt);
                ShowOrUpdateAnnotation(currentFrame, action);
                return;
            }
            if (action.Kind == "click_element" && currentFrame.Controls != null)
            {
                var ctrl = currentFrame.Controls.FirstOrDefault(c => c.Id == action.ElementId);
                if (ctrl != null)
                {
                    int x1 = Math.Max(0, ctrl.X - ctrl.W / 2), y1 = Math.Max(0, ctrl.Y - ctrl.H / 2);
                    int x2 = Math.Min(1000, Math.Max(x1 + 2, ctrl.X + ctrl.W / 2));
                    int y2 = Math.Min(1000, Math.Max(y1 + 2, ctrl.Y + ctrl.H / 2));
                    var box = new AgentAction { Kind = "box", X = x1, Y = y1, X2 = x2, Y2 = y2, Label = String.IsNullOrEmpty(action.Label) ? ctrl.Name : action.Label };
                    var pt = Desktop.Map(currentFrame.Bounds, ctrl.X, ctrl.Y);
                    DodgeHudFromPoint(pt);
                    ShowOrUpdateAnnotation(currentFrame, box);
                }
                return;
            }
            if ((action.Kind == "search" || action.Kind == "type") && action.HasPoint)
            {
                string lbl = action.Kind == "search" ? "搜索「" + action.Text + "」" : "输入";
                var dot = new AgentAction { Kind = "point", X = action.X, Y = action.Y, Label = lbl };
                var pt = Desktop.Map(currentFrame.Bounds, action.X, action.Y);
                DodgeHudFromPoint(pt);
                ShowOrUpdateAnnotation(currentFrame, dot);
                return;
            }
            if (Policy.IsPointer(action))
            {
                var pt = Desktop.Map(currentFrame.Bounds, action.Kind == "drag" ? action.X2 : action.X,
                    action.Kind == "drag" ? action.Y2 : action.Y);
                DodgeHudFromPoint(pt);
                ShowOrUpdateAnnotation(currentFrame, action);
            }
        }

        void OnBrainProgress(string text)
        {
            if (closing || String.IsNullOrEmpty(text)) return;
            View.Dispatcher.BeginInvoke((Action)delegate {
                if (closing || stage != Stage.AutoRun) return;
                brainPlanLine = !String.IsNullOrEmpty(brain == null ? "" : brain.PlanSummary)
                    ? brain.PlanSummary : text;
                RefreshHudUi();
            });
        }

        // look_back: attach the last few real frames (oldest first) plus the
        // current frame to one standalone, non-KV multi-image turn. Coordinates
        // stay on the current full-screen 0..1000 grid; no mapping is needed.
        async Task<Decision> LookBackAsync(string context, CancellationToken token)
        {
            if (frame == null || screenHistory.Count == 0)
                throw new InvalidOperationException("当前没有更早画面可回看。");
            byte[][] earlier = screenHistory.Skip(Math.Max(0, screenHistory.Count - 3))
                .Select(f => f == null ? null : f.Jpeg)
                .Where(j => j != null && j.Length > 0)
                .ToArray();
            if (earlier.Length == 0) throw new InvalidOperationException("当前没有更早画面可回看。");
            string backContext = context + "\n【本轮截图】按时间从旧到新附上 " + earlier.Length +
                " 张历史画面和 1 张当前画面；历史画面仅供回看与对比，最后一张当前画面为准。";
            bool high = !readOnly && prefs.GroundingReady() && brain != null && brain.GroundingEscalated;
            Decision backed = await Vision.AskLookBackAsync(
                high ? prefs.GroundingUrl : prefs.Url,
                high ? prefs.GroundingModel : prefs.Model,
                high ? prefs.GroundingKey : prefs.Key,
                frame.Jpeg, earlier, goal, backContext, readOnly, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            return backed;
        }

        async Task<DesktopFrame> CaptureMatchingFrame(DesktopFrame before, int edge, CancellationToken token)
        {
            if (before == null) throw new InvalidOperationException("当前没有可核对的画面。");
            bool tempHide = !captureExcluded && View.IsVisible;
            DesktopFrame fresh;
            try
            {
                if (tempHide)
                {
                    View.Hide();
                    await Task.Delay(120, token);
                }
                fresh = await Task.Run(() => CaptureTask(edge, token, lastExternalWindow, goal), token);
            }
            finally
            {
                if (tempHide && !closing) View.Show();
            }
            token.ThrowIfCancellationRequested();
            if (fresh == null || fresh.Bounds != before.Bounds || fresh.ProcessId != before.ProcessId ||
                fresh.CapturedForeground != before.CapturedForeground || fresh.CapturedTitle != before.CapturedTitle)
                throw new FocusChanged();
            return fresh;
        }

        // Map the close-up's coordinates back to the full screen before the
        // guarded executor sees the action. Use the fresh frame for guards.
        async Task<Decision> LookCloserAsync(AgentAction request, string context, CancellationToken token)
        {
            var fresh = await CaptureMatchingFrame(frame, 2400, token);
            ZoomView view;
            if (request.HasPoint)
                view = LookCloser.Crop(fresh.Jpeg, fresh.Width, fresh.Height, request.X, request.Y, request.X2, request.Y2);
            else
                view = LookCloser.Whole(fresh.Jpeg, fresh.Width, fresh.Height);
            frame = fresh;
            if (fresh.CapturedForeground != IntPtr.Zero && !Desktop.IsOwnWindow(fresh.CapturedForeground))
                lastExternalWindow = fresh.CapturedForeground;
            string zoomContext = context + "\n【本轮截图】" + (view.Whole ? "重新抓取的整屏高清图" : "原屏幕某区域放大图") +
                "；请只依据这张图给出下一步。";
            bool high = !readOnly && prefs.GroundingReady() && brain != null && brain.GroundingEscalated;
            Decision zoomed = await Vision.AskAsync(
                high ? prefs.GroundingUrl : prefs.Url,
                high ? prefs.GroundingModel : prefs.Model,
                high ? prefs.GroundingKey : prefs.Key,
                view.Jpeg, goal, zoomContext, readOnly, token, "", true, null, Vision.ZoomRules).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            LookCloser.MapActionBack(zoomed.Action, view);
            return zoomed;
        }

        async Task<PostBurstReflection> ReviewProgress(LongHorizonEngine budget, Decision candidate, CancellationToken token)
        {
            var requestRevision = batchRevision;
            string name = candidate == null ? "post_burst_reflection" : "done_audit";
            stepLabel = candidate == null ? "正在核对阶段进展…" : "正在独立核验完成情况…";
            RefreshHudUi();
            var timer = Stopwatch.StartNew();
            Desktop.GuardAuto(frame, token);
            PostBurstReflection result;
            try
            {
                // Periodic reviews run immediately after capture. A completion
                // claim can be a model round-trip older than the current UI.
                var reviewFrame = candidate == null ? frame : await CaptureMatchingFrame(frame, 1600, token);
                await WaitForInput(token);
                if (requestRevision != batchRevision || !String.IsNullOrEmpty(queuedSteerGoal))
                {
                    timeline.Record(name, "discarded", null, timer.ElapsedMilliseconds);
                    return null;
                }
                Desktop.GuardAuto(reviewFrame, token);
                byte[] reviewAnnot = pointerMarker != null && pointerMarker.Matches(reviewFrame)
                    ? PointerMarkerAnnotation.Annotate(reviewFrame.Jpeg, pointerMarker.X, pointerMarker.Y)
                    : null;
                var references = candidate == null || brain == null ? null : brain.AuditFrames();
                result = await PostBurstReflection.ReadAsync(prefs, reviewFrame, goal, taskState.Current, budget, candidate, token,
                    reviewAnnot, stageFrames: references);
                lastMidTaskReflectUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                timeline.Record(name, "unavailable", null, timer.ElapsedMilliseconds);
                if (requestRevision != batchRevision) return null;
                if (!(ex is InvalidOperationException || ex is TimeoutException || ex is ArgumentException)) throw;
                return PostBurstReflection.Unavailable(ex.Message);
            }
            await WaitForInput(token);
            if (requestRevision != batchRevision || !String.IsNullOrEmpty(queuedSteerGoal))
            {
                timeline.Record(name, "discarded", null, timer.ElapsedMilliseconds);
                return null;
            }
            Desktop.GuardAuto(frame, token);
            taskState.Current.RememberReview(result);
            timeline.Record(name, result.Verdict, new Dictionary<string, string> {
                { "step", budget.Used.ToString() }, { "limit", budget.Limit.ToString() },
                { "recentProgress", budget.RecentProgress.ToString() }
            }, timer.ElapsedMilliseconds);
            return result;
        }

        void PauseHorizon(string reason)
        {
            taskState.RequestPause();
            FinishAutoTask(RunOutcomeState.Stopped, reason + " 已保留进度，说「继续」可重新核对。", false);
        }

        async Task AutoLoop(CancellationToken token)
        {
            ClearAnnotation();
            frame = null;
            screenHistory.Clear();
            if (ArmHardwareTakeover && !keys.Escape(true)) throw new InvalidOperationException("无法注册全局 Esc 急停快捷键，已禁止自动操控。");
            if (!captureExcluded) captureExcluded = Native.ExcludeFromCapture(View);
            if (brain == null)
            {
                brain = new DualBrain(prefs);
                brain.Progress += OnBrainProgress;
                if (restoredStageReceipts.Count > 0)
                    brain.RestoreStageReceipts(restoredStageReceipts);
                var existingCp = taskState.Current;
                if (existingCp != null && existingCp.Id == currentJobId &&
                    (existingCp.KnownFacts.Count > 0 || existingCp.OpenUnknowns.Count > 0 || existingCp.ReasoningTrace.Count > 0))
                    brain.RestoreMind(existingCp.KnownFacts, existingCp.OpenUnknowns, existingCp.ReasoningTrace);
            }

            Render(Stage.AutoRun);
            bool startFromGoal = !readOnly && GoalStart.CanPlan(goal) && NoGoalWindow();
            if (!startFromGoal && Desktop.RestoreExternalFocus(lastExternalWindow)) await Task.Delay(60, token);

            var budget = new LongHorizonEngine();
            var checkpoint = taskState.Current;
            checkpoint.StepLimit = budget.Limit;
            checkpoint.Steps = 0;
            if (!startFromGoal && !readOnly && !LongHorizonEngine.NeedsAudit(goal, checkpoint) && await TryQuickButton(goal,token)) return;
            if (!readOnly && ArmHardwareTakeover)
            {
                Desktop.ArmTakeover(true);
                timeline.Record("input.hook", InputHook.Installed ? "armed" : "unavailable",
                    InputHook.Installed ? null : new Dictionary<string, string> { { "error", Timeline.Redact(InputHook.LastError, 120) } });
            }
            string installedApps = readOnly ? "" : AppCatalog.SummaryForPrompt();

            // No automatic background samples in guide mode, synthetic
            // controllers or when the HUD must be hidden for every capture.
            using (var plan = new LivePlan(token))
            using (var frames = !readOnly && captureExcluded && CaptureTask == Desktop.CaptureScreen ?
                new Desktop.ActionFrames(token, () => !dispatchGate.MayCommit || closing ? -1 : batchRevision) : null)
            {
                activePlan = plan;
                activeActionFrames = frames;
                try
                {
                    await RunPlan(plan, frames, budget, checkpoint, installedApps);
                }
                finally
                {
                    if (activePlan == plan) activePlan = null;
                    if (activeActionFrames == frames) activeActionFrames = null;
                }
            }
        }

        bool NoGoalWindow()
        {
            // Synthetic capture providers own their foreground state.
            return NeedsGoalStart != null ? NeedsGoalStart() :
                CaptureTask == Desktop.CaptureScreen && Desktop.NoApplicationForeground();
        }

        async Task<GoalStart> PlanWithoutScreen(CancellationToken token, string extraContext = "")
        {
            stepLabel = "正在推演任务前提与执行方案…";
            RefreshHudUi();
            string[] offered = GoalStart.Available();
            if (offered.Length == 0) throw new InvalidOperationException("没有找到可用的启动应用。请先打开目标窗口。");
            var timer = Stopwatch.StartNew();
            runModelCalls++;
            string openNow = CaptureTask == Desktop.CaptureScreen
                ? String.Join("、", Target.Available().Select(t => t.Name).Take(8).ToArray())
                : "";
            string planCtx = EnvironmentContext.Build(DateTimeOffset.Now, openNow) +
                "\n可选应用：" + String.Join("、", offered) +
                (String.IsNullOrWhiteSpace(extraContext) ? "" : ("\n" + extraContext));
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(35000);
                    try
                    {
                        if (attempt > 0) runModelCalls++;
                        var reply = await Vision.PlanGoalAsync(prefs, goal, planCtx, timeout.Token);
                        token.ThrowIfCancellationRequested();
                        var proposal = GoalStart.Parse(reply, offered);
                        string kind = proposal.IsGather ? ("gather:" + proposal.Tool)
                            : proposal.IsDirectAnswer ? "answer"
                            : proposal.App.Length == 0 ? "clarify" : "selected";
                        timeline.Record("goal.plan", kind, null, timer.ElapsedMilliseconds);
                        return proposal;
                    }
                    catch (GoalStart.FormatError fex)
                    {
                        timeline.Record("goal.plan.invalid", fex.Code);
                        if (attempt == 1) throw;
                        planCtx += "\n【格式纠正】上次输出的 JSON 格式不合规（" + fex.Code +
                            "）。请只输出单个 JSON 对象，仅允许使用约定键名（thought/prerequisites/tool/query/app/answer/summary_points/plan/outcomes/assumptions/alternative），不要输出 null、未知键名（如 facts/unknowns）或多余文字；不需要的字段直接省略。";
                    }
                    catch (OutputTruncatedException)
                    {
                        timeline.Record("goal.plan.invalid", "truncated");
                        if (attempt == 1) throw;
                        planCtx += "\n【格式纠正】上次回复因过长被截断，请精简 answer（<=500字）和 summary_points（<=5条），输出完整闭合的单个 JSON 对象。";
                    }
                    catch (OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new TimeoutException("启动规划超时，尚未打开应用。");
                    }
                }
            }
            throw new InvalidOperationException("启动计划格式无效，未打开应用。");
        }

        async Task RunPlan(LivePlan plan, Desktop.ActionFrames frames, LongHorizonEngine budget,
            LiveTaskCheckpoint checkpoint, string installedApps)
        {
            int consecutiveErrors = 0;
            int focusRecoveries = 0;
            string expectedStartApp = null;
            IntPtr expectedStartWindow = IntPtr.Zero;
            uint expectedStartPid = 0;
            int patchRecoveries = 0;
            int searchRecoveries = 0;
            int gatherCount = 0;
            var gatherBuffer = new List<string>();
            int autonomousAskRecoveries = 0, modelRecoveries = 0;
            int truncationRetries = 0;
            int arithmeticVetoes = 0;
            int? outputBudgetOverride = null;
            int consecutiveScrolls = 0;
            int sameSpotClicks = 0;
            int lastClickX = -1, lastClickY = -1;
            int lastTypeX = -1, lastTypeY = -1;
            IntPtr lastTypeWin = IntPtr.Zero;
            int lastSettledClickX = -1, lastSettledClickY = -1;
            int ineffectiveUiaX = -1, ineffectiveUiaY = -1;
            IntPtr ineffectiveUiaWin = IntPtr.Zero;
            bool toggleWarned = false;
            string lastSearchQuery = "";
            int[] previousSamples = null;
            bool screenChangedSinceLast = true;
            ActionBatch batch = null;
            Decision pendingStep = null;
            int revision = batchRevision;
            int rejectedAudits = 0;
            bool reviewCycle = false;
            long lastDispatchEndMs = -1;
            progressGuard.Reset();
            cycleDetector.Reset();
            pointerMarker = null;
            textInputLicense = null;
            r2DraftState = null;
            if (R2DraftRules.ShouldDiscardOpaqueContext(goal) || !R2DraftRules.IsSameTargetContinuation(goal))
            {
                lastOpaqueContext = null;
                activeLogicalSendTaskId = Guid.NewGuid();
            }
            if (VisualFollowController.IsDynamicTrackingGoal(goal)) followFrameBuffer.Arm();
            else followFrameBuffer.Disarm();
            while (true)
            try
            {
                var token = plan.Token;
                token.ThrowIfCancellationRequested();
                Desktop.ThrowIfTakenOver(token);
                await WaitForInput(token);
                // A continue before successful feedback invalidates the tail.
                // Let the existing request finish accounting before another ask.
                if (batch != null && (pendingStep == null || revision != batchRevision))
                {
                    timeline.Record("action.batch", "discard");
                    try { await batch.Answer; }
                    catch (OperationCanceledException) { if (!plan.RetiredBatch) throw; }
                    plan.RetiredBatch = false;
                    pendingStep = null;
                    batch = null;
                }
                await WaitForInput(token);
                if (!String.IsNullOrEmpty(queuedSteerGoal))
                {
                    string nextGoal = queuedSteerGoal;
                    queuedSteerGoal = null;
                    Remember("用户中途纠偏，新目标：" + nextGoal);
                    goal = nextGoal;
                    expectedStartApp = null;
                    expectedStartWindow = IntPtr.Zero;
                    brain.SteerGoal(nextGoal);
                    gatherBuffer.Clear();
                    gatherCount = 0;
                    brain.RestoreStageReceipts(checkpoint.StageEvidence);
                    progressGuard.Reset();
                    cycleDetector.Reset();
                    pointerMarker = null;
                    textInputLicense = null;
                    truncationRetries = 0;
                    outputBudgetOverride = null;
                    budget.Steered();
                    rejectedAudits = 0;
                    reviewCycle = false;
                    resumeCheckpointContext = "";
                    previousSamples = null;
                    consecutiveErrors = 0;
                    completionTracker.Reset();
                    consecutiveScrolls = 0;
                    sameSpotClicks = 0;
                    autonomousAskRecoveries = 0;
                    lastSettledClickX = lastSettledClickY = -1;
                    lastTypeX = lastTypeY = -1;
                    lastTypeWin = IntPtr.Zero;
                    toggleWarned = false;
                    lastSearchQuery = "";
                }

                ClearAnnotation();
                if (budget.Remaining == 0 && (readOnly || budget.Limit == LongHorizonEngine.MaxSteps)) break;
                // Only a new, self-contained request can start without a screen.
                // Never reinterpret a real focus change mid-task as permission to launch.
                if (!readOnly && budget.Used == 0 && batch == null && GoalStart.CanPlan(goal) && NoGoalWindow())
                {
                    int startRevision = batchRevision;
                    GoalStart proposal = null;
                    bool abortedStart = false;
                    for (int round = 0; round < 5; round++)
                    {
                        string extra = gatherBuffer.Count == 0 ? "" : String.Join("\n", gatherBuffer);
                        proposal = await PlanWithoutScreen(token, extra);
                        await WaitForInput(token);
                        Desktop.ThrowIfTakenOver(token);
                        if (startRevision != batchRevision || !String.IsNullOrEmpty(queuedSteerGoal)) { abortedStart = true; break; }
                        if (!NoGoalWindow())
                        {
                            timeline.Record("goal.launch", "foreground_changed");
                            PauseHorizon("规划期间前台窗口已变化，未打开应用。");
                            return;
                        }
                        if (proposal.IsGather)
                        {
                            if (gatherCount >= 3)
                            {
                                gatherBuffer.Add("【提示】只读前置查询已达 3 次上限，请直接基于已核实信息给出最终 answer、ask 或 launch_app。");
                                continue;
                            }
                            gatherCount++;
                            stepLabel = AgentTools.StatusLabel(proposal.Tool);
                            if (!String.IsNullOrWhiteSpace(proposal.Plan)) brainPlanLine = proposal.Plan;
                            RefreshHudUi();
                            var gSw = Stopwatch.StartNew();
                            string envNow = EnvironmentContext.Build(DateTimeOffset.Now);
                            string observed = await AgentTools.ExecuteAsync(proposal.Tool, proposal.Query, prefs, envNow, token);
                            token.ThrowIfCancellationRequested();
                            gSw.Stop();
                            timeline.Record("agent.gather", proposal.Tool, null, gSw.ElapsedMilliseconds);
                            brain.SeedBrief(proposal);
                            brain.RecordToolObservation(proposal.Tool, observed);
                            taskState.SyncBrain(currentJobId, brain);
                            Remember("【只读核实:" + proposal.Tool + "】" + observed);
                            gatherBuffer.Add("【已核实前置信息(" + proposal.Tool + ")】" + observed);
                            continue;
                        }
                        if (proposal.IsDirectAnswer)
                        {
                            if (GoalStart.RequiresDesktopAction(goal))
                            {
                                gatherBuffer.Add("【约束】用户目标明确包含桌面应用操作、视频播放或文件写入交付，不能仅口头回答，请选择合适应用 launch_app 落实并验收。");
                                continue;
                            }
                            brain.SeedBrief(proposal);
                            taskState.SyncBrain(currentJobId, brain);
                            checkpoint.NeedsGoalDetail = true;
                            FinishAutoTask(RunOutcomeState.Completed, proposal.Answer, false);
                            var synthAction = new AgentAction { Kind = "done", SummaryPoints = proposal.SummaryPoints };
                            ShowSummaryCardIfUseful(null, synthAction, proposal.Answer, new List<string>(brain.KnownFacts), false);
                            return;
                        }
                        break;
                    }
                    if (abortedStart) continue;
                    if (proposal == null || proposal.IsGather || proposal.IsDirectAnswer || proposal.App.Length == 0)
                    {
                        checkpoint.NeedsGoalDetail = true;
                        FinishAutoTask(RunOutcomeState.Question, proposal == null ? "请补充你希望执行的细节。" : proposal.Plan, false);
                        return;
                    }
                    var open = new AgentAction { Kind = "open_app", Text = proposal.App };
                    string blocked = Policy.BlockReason(goal, "", new Decision { Action = open, Message = "打开目标应用" }, false);
                    if (blocked != null)
                    {
                        timeline.Record("goal.launch", "blocked");
                        FinishAutoTask(RunOutcomeState.Failed, blocked, false);
                        return;
                    }
                    budget.BeginTurn();
                    checkpoint.Steps = step = budget.Used;
                    checkpoint.AuditPending = true;
                    if (checkpoint.Brief == null) checkpoint.Brief = proposal;
                    brain.SeedBrief(proposal);
                    brain.HasStartPlan = true;
                    taskState.SyncBrain(currentJobId, brain);
                    stepLabel = "正在打开" + proposal.App + "并核对窗口…";
                    brainPlanLine = proposal.Plan;
                    RefreshHudUi();
                    plan.Dispatching = true;
                    bool opened;
                    try
                    {
                        if (liveTelemetry != null) liveTelemetry.MarkFirstAction("goal_open_app");
                        opened = await Task.Run(() => LaunchGoalApp(proposal.App, token), token);
                        token.ThrowIfCancellationRequested();
                    }
                    finally { plan.Dispatching = false; }
                    if (!opened || NoGoalWindow())
                    {
                        timeline.Record("goal.launch", "unconfirmed");
                        PauseHorizon("未确认「" + proposal.App + "」已在前台，已停止输入。");
                        return;
                    }
                    expectedStartApp = proposal.App;
                    if (CaptureTask == Desktop.CaptureScreen)
                    {
                        expectedStartWindow = Desktop.Foreground();
                        expectedStartPid = Desktop.GoalProcessId(expectedStartWindow, expectedStartApp, false);
                        if (expectedStartPid == 0) throw new FocusChanged();
                        lastExternalWindow = expectedStartWindow;
                    }
                    budget.Dispatched(open.Kind, "opened");
                    taskState.RecordDispatched(currentJobId, open, "已确认应用前台，仍需核验目标", step);
                    completionTracker.Observed(open, true);
                    Remember("已打开「" + proposal.App +
                        "」。这只完成了启动，请根据最新画面继续原始目标，受阻时换可行路径。最终按原始目标逐项核验，未经核实不得报告完成。");
                    timeline.Record("goal.launch", "foreground_verified");
                    continue;
                }
                stepLabel = budget.Remaining == 0 ? "正在核对是否需要更多步骤…" :
                    "第 " + (budget.Used + 1) + "/" + budget.Limit + " 步 · 看屏分析中…";
                if (prefs.DualEnabled && !String.IsNullOrEmpty(brain.PlanSummary))
                    brainPlanLine = brain.PlanSummary;
                RefreshHudUi();

                bool tempHide = !captureExcluded && View.IsVisible;
                if (tempHide)
                {
                    View.Hide();
                    await Task.Delay(120, plan.Job);
                }
                DesktopFrame captured = null;
                bool retryCaptureFocus = false;
                long stepCaptureMs = 0;
                bool stepReusedFrame = false;
                bool needModelAssets = pendingStep == null || pendingStep.Action.Kind == "click_element";
                Task<string> openAppsTask = (!readOnly && needModelAssets)
                    ? Task.Run(() => String.Join("、", Target.Available().Select(t => t.Name).Take(8).ToArray()), token)
                    : null;
                try
                {
                    IntPtr extHint = lastExternalWindow;
                    string currentGoalHint = goal;
                    var captureSw=Stopwatch.StartNew();
                    captured = await Task.Run(() => frames == null ? CaptureTask(1600, token, extHint, currentGoalHint) :
                        Desktop.CaptureScreen(1600, token, extHint, currentGoalHint, frames, needModelAssets), token);
                    if (expectedStartApp != null)
                    {
                        if (expectedStartWindow != IntPtr.Zero && (captured.CapturedForeground != expectedStartWindow ||
                            Desktop.Foreground() != expectedStartWindow ||
                            Desktop.GoalProcessId(expectedStartWindow, expectedStartApp, false) != expectedStartPid)) throw new FocusChanged();
                        expectedStartApp = null;
                        completionTracker.Reobserved();
                    }
                    captureSw.Stop();
                    stepCaptureMs = captureSw.ElapsedMilliseconds;
                    stepReusedFrame = captured.StreamCapture;
                    if (stepReusedFrame) runReusedFrames++;
                    timeline.Record("screen.capture",!needModelAssets ? "lightweight" : captured.Controls.Count>0?"controls":"pixels",null,stepCaptureMs);
                    if (captured.StreamCapture) timeline.Record("screen.stream","reused");
                }
                catch (FocusChanged)
                {
                    if (batch != null) throw;
                    if (focusRecoveries < 3 && budget.Remaining > 0)
                    {
                        focusRecoveries++;
                        timeline.Record("screen.capture.retry", "focus_transition");
                        retryCaptureFocus = true;
                    }
                    else throw;
                }
                finally
                {
                    if (tempHide && !closing) View.Show();
                }
                if (retryCaptureFocus)
                {
                    await Task.Delay(180, token);
                    IntPtr fgRetry = Desktop.Foreground();
                    if (fgRetry != IntPtr.Zero && !Desktop.IsOwnWindow(fgRetry)) lastExternalWindow = fgRetry;
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (previousSamples != null)
                {
                    screenChangedSinceLast = !Desktop.Similar(previousSamples, captured.Samples, null);
                    if (screenChangedSinceLast) completionTracker.Reobserved();
                }
                else
                {
                    screenChangedSinceLast = true;
                }
                if (frame != null && frame.Jpeg != null && frame.Jpeg.Length > 0)
                {
                    screenHistory.Add(frame);
                    if (screenHistory.Count > 3) screenHistory.RemoveAt(0);
                }
                frame = captured;
                await WaitForInput(token);
                Desktop.ThrowIfTakenOver(token);
                if (!String.IsNullOrEmpty(queuedSteerGoal)) continue;
                taskState.UpdateTarget(currentJobId, frame.Title);
                if (frames != null) frames.Watch(frame);

                budget.Observe(frame);
                if (budget.Stalled)
                {
                    timeline.Record("agent.budget", "stalled");
                    PauseHorizon("连续多步未核实新进展，已停止重复尝试。");
                    return;
                }
                // A queued batch already reserved enough turns. Never interrupt
                // it with an independent model call or reuse an audit as an action.
                bool recover = budget.RecoveryDue && (checkpoint.Brief != null || DualBrain.RequiresPlan(goal));
                if (!readOnly && batch == null && (budget.ReviewDue || recover || reviewCycle && budget.Remaining > 0))
                {
                    reviewCycle = false;
                    if (recover) timeline.Record("agent.recovery", "review_stall");
                    var review = await ReviewProgress(budget, null, token);
                    token.ThrowIfCancellationRequested();
                    if (review == null || autoPaused || !String.IsNullOrEmpty(queuedSteerGoal)) continue;
                    if (review.Verdict == "pause")
                    {
                        PauseHorizon(review.Failure ?? "阶段核验需要你确认当前界面或任务范围，已暂停。");
                        return;
                    }
                    if (budget.Reviewed(review.Verdict))
                    {
                        checkpoint.StepLimit = budget.Limit;
                        timeline.Record("agent.budget", "extended", new Dictionary<string,string> {
                            { "used", budget.Used.ToString() }, { "limit", budget.Limit.ToString() }
                        });
                    }
                    if (budget.Remaining == 0) break;
                    if (review.Verdict == "replan" || recover)
                        RecordStepObstacle("当前路径进展不足，先核对剩余要求，改用不同的可行入口或备选方案，勿重复无效操作。");
                    continue; // Use a fresh capture for the worker after the read-only request.
                }
                if (budget.Remaining == 0) break;
                budget.BeginTurn();
                checkpoint.Steps = step = budget.Used;
                previousSamples = captured.Samples;
                var localWords = (readOnly || !needModelAssets || frame.Jpeg == null) ? null : Alignment.Start(frame.Jpeg,token);
                string openApps = openAppsTask == null ? "" : await openAppsTask;
                string context = needModelAssets ? BuildModelContext(frame.Title, installedApps, openApps) : "";
                // v0.6.2 window-bound every-step red crosshair offscreen annotation.
                byte[] annotatedJpeg = null;
                if (!readOnly && needModelAssets && frame.Jpeg != null && pointerMarker != null && pointerMarker.Matches(frame))
                {
                    annotatedJpeg = PointerMarkerAnnotation.Annotate(frame.Jpeg, pointerMarker.X, pointerMarker.Y);
                    string markerCue = pointerMarker.WasBlocked ? PointerMarkerAnnotation.BlockedPromptCue
                        : (pointerMarker.Ineffective ? PointerMarkerAnnotation.IneffectivePromptCue : PointerMarkerAnnotation.EffectivePromptCue);
                    context += "\n" + markerCue;
                }
                var surfaceSnap = AXSurfaceSnapshot.FromFrame(frame);
                bool isR2Surface = TextInputGate.Classify(surfaceSnap) == AXSurfaceCapability.R2VerifiedOpaqueZeroAX;
                if (r2DraftState != null)
                {
                    var curHeader = Desktop.CaptureHeaderFingerprint(frame);
                    IntPtr curWin = frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : frame.Window;
                    if (r2DraftState.ObservePostDraftFrame(step, frame.ProcessId, curWin, frame.Bounds, curHeader))
                        Remember("【R2 发送前核对】请对照最新画面核实收件人与草稿内容后再决定是否发送。");
                    else if (!r2DraftState.MatchesSurface(frame.ProcessId, curWin, frame.Bounds, curHeader))
                        lastOpaqueContext = null;
                }
                if (lastOpaqueContext != null && step == 1)
                {
                    var curHeader = Desktop.CaptureHeaderFingerprint(frame);
                    IntPtr curWin = frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : frame.Window;
                    if (lastOpaqueContext.Matches(frame.ProcessId, curWin, frame.Bounds, curHeader, DateTime.UtcNow, false, InputHook.InteractiveHidTouchedSince))
                    {
                        activeLogicalSendTaskId = lastOpaqueContext.LogicalSendTaskId;
                        r2DraftState = new R2DraftState {
                            ProcessId = frame.ProcessId, Window = curWin, WindowBounds = frame.Bounds,
                            EditorBand = lastOpaqueContext.EditorBand, HeaderFingerprint = curHeader,
                            DraftText = lastOpaqueContext.PendingDraft,
                            EchoVerified = !InputHook.InteractiveHidTouchedSince(lastOpaqueContext.SavedAtUtc),
                            StepTyped = 0, ObservedPostDraftStep = step
                        };
                        context += "\n" + lastOpaqueContext.BuildContinuationPrompt(InputHook.InteractiveHidTouchedSince(lastOpaqueContext.SavedAtUtc));
                    }
                    else lastOpaqueContext = null;
                }
                int turnVoiceReleaseEpoch = voiceReleaseEpoch;
                var recall = pendingStep == null ? TakeSpeechFrames(frame) : null;
                if (recall != null)
                {
                    context += "\n" + recall.PromptHeader;
                    timeline.Record("voice.recall",recall.Images.Length.ToString());
                }
                var extraImgList = new List<byte[]>();
                var extraLblList = new List<string>();
                if (recall != null && recall.Images != null)
                {
                    for (int ri = 0; ri < recall.Images.Length; ri++)
                    {
                        extraImgList.Add(recall.Images[ri]);
                        extraLblList.Add(recall.Labels != null && ri < recall.Labels.Length ? recall.Labels[ri] : "");
                    }
                }
                // SayHand v0.2.0 missed-click zoom feedback: when the previous click produced no
                // visible change, attach an ephemeral red-ring zoomed crop of that spot (0 KV mutation).
                if (!readOnly && pendingStep == null && pointerMarker != null &&
                    pointerMarker.Ineffective && !pointerMarker.WasBlocked && pointerMarker.Matches(frame) &&
                    frame.Jpeg != null && frame.Width > 0 && frame.Height > 0)
                {
                    try
                    {
                        var pressedZoom = LookCloser.PressedCrop(frame.Jpeg, frame.Width, frame.Height, pointerMarker.X, pointerMarker.Y);
                        if (pressedZoom != null && pressedZoom.Jpeg != null && pressedZoom.Jpeg.Length > 0)
                        {
                            extraImgList.Add(pressedZoom.Jpeg);
                            extraLblList.Add(pressedZoom.Label);
                            timeline.Record("vision.pressed_zoom", pointerMarker.X + "," + pointerMarker.Y);
                        }
                    }
                    catch (Exception) { }
                }
                var priorImages = extraImgList.Count > 0 ? extraImgList.ToArray() : null;
                var priorLabels = extraLblList.Count > 0 ? extraLblList.ToArray() : null;
                Decision reply;
                bool retryModel = false;
                string invalidShape = "";
                bool stepUsedBatchCache = pendingStep != null;
                var askSw = Stopwatch.StartNew();
                try
                {
                    if (pendingStep != null)
                    {
                        reply = pendingStep;
                        pendingStep = null;
                        batch.Check();
                        if (!Desktop.SameSurface(batch.Origin, frame)) throw new FocusChanged();
                    }
                    else if (readOnly)
                    {
                        runModelCalls++;
                        reply = await Vision.AskAsync(prefs.Url,prefs.Model,prefs.Key,frame.Jpeg,goal,context,true,token,
                            "", true, null, null, null, prefs.CoordinateSpace, frame.Width, frame.Height, outputBudgetOverride,
                            priorImages, priorLabels);
                    }
                    else if (!isR2Surface && ActionBatch.Fits(step, budget.Limit))
                    {
                        runModelCalls++;
                        revision = batchRevision;
                        int requestedAt = revision;
                        batch = new ActionBatch(() => batchRevision != requestedAt) {
                            Origin = frame,
                            AllowReplace = !Utterance.Refusal(goal) && System.Text.RegularExpressions.Regex.IsMatch(
                                goal, @"重填|替换|改写|重新输入|清空.{0,8}输入|搜索(?!框|栏)|搜一下|查找(?!框)|\b(?:replace|search)\b",
                                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                        };
                        batch.Bind(brain.AskAsync(frame, goal, context, false, token, true, batch, outputBudgetOverride, annotatedJpeg,
                            priorImages, priorLabels));
                        reply = await batch.NextAsync();
                        if (batch.Index == 0) batch = null;
                    }
                    else
                    {
                        runModelCalls++;
                        reply = await brain.AskAsync(frame, goal, context, false, token, true, null, outputBudgetOverride, annotatedJpeg,
                            priorImages, priorLabels);
                    }
                    await WaitForInput(token);
                    Desktop.ThrowIfTakenOver(token);
                }
                catch (OutputTruncatedException tex)
                {
                    token.ThrowIfCancellationRequested();
                    batch = null;
                    int? nextBudget = OutputTokenBudget.NextEscalatedBudget(tex.UsedBudget);
                    if (nextBudget.HasValue && truncationRetries < 2 && budget.Remaining > 0)
                    {
                        truncationRetries++;
                        outputBudgetOverride = nextBudget.Value;
                        timeline.Record("model.retry", "truncated_" + nextBudget.Value);
                        Remember("【输出截断自动恢复】上一步回复因长度限制被截断，已自动提高输出预算至 " + nextBudget.Value + " tokens，请简洁输出有效动作 JSON。");
                        continue;
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    token.ThrowIfCancellationRequested();
                    if (ex is UserTakeoverException) throw;
                    if (batch != null && batch.Started)
                    {
                        timeline.Record("action.batch", "aborted");
                        throw;
                    }
                    batch = null;
                    bool invalid = ex is Vision.InvalidStep;
                    string invalidReason = "";
                    if (invalid)
                    {
                        var inv = (Vision.InvalidStep)ex;
                        invalidShape = inv.Shape ?? "";
                        invalidReason = inv.Violation ?? "";
                    }
                    bool temporary = ex is TimeoutException || ex is InvalidOperationException &&
                        (ex.Message.Contains("暂时不可用") || ex.Message.Contains("无法连接视觉服务"));
                    if ((temporary || invalid && !readOnly && prefs.DualEnabled && DualBrain.RequiresPlan(goal)) &&
                        modelRecoveries < 3 && budget.Remaining > 0)
                    {
                        modelRecoveries++;
                        timeline.Record("agent.recover", invalid ? "invalid_step" : "temporary_service_error",
                            invalid ? new Dictionary<string, string> { { "reason", invalidReason }, { "shape", invalidShape } } : null);
                        string hint;
                        if (invalidReason == "type_multiline")
                            hint = "上一步 type.text 包含换行符被拒，动作未执行。单步 type 严禁包含换行符（\\n），多行写作请每次只输入单行纯文本（最多 400 字）并设 enter:true 逐行写入。";
                        else if (invalidReason == "type_too_long")
                            hint = "上一步 type.text 超过 500 字上限被拒，动作未执行。请拆成多步，每步输入不超过 400 字的单行纯文本并配 enter:true。";
                        else if (invalidReason.StartsWith("key_unsupported:", StringComparison.Ordinal))
                            hint = "上一步快捷键「" + invalidReason.Substring("key_unsupported:".Length) + "」不在允许的按键白名单中（系统级组合键不可用），动作未执行。请改用 open_app、点击界面元素或只读工具替代，禁止重复该组合键。";
                        else if (invalid)
                            hint = "上一步动作 JSON 格式不合规（" + (invalidReason.Length > 0 ? invalidReason : "schema") + "），动作未执行。只返回单个 JSON 对象 {\"message\":\"...\",\"action\":{\"kind\":\"...\"}}，不含额外字段或 Markdown。";
                        else
                            hint = "模型响应暂时不可用，未派发动作，按最新画面重新核验。";
                        RecordStepObstacle(hint, notDispatched: true);
                        Remember(hint);
                        retryModel = true;
                    }
                    else if (!invalid || !readOnly && prefs.DualEnabled && DualBrain.RequiresPlan(goal)) throw;
                    reply=null;
                }
                if (retryModel)
                {
                    await Task.Delay(300 * modelRecoveries, token);
                    continue;
                }
                if (reply==null)
                {
                    token.ThrowIfCancellationRequested();
                    timeline.Record("vision.invalid","retry_once", new Dictionary<string,string>{{"shape",invalidShape}});
                    stepLabel="正在重新核对单步动作…";
                    RefreshHudUi();
                    await WaitForInput(token);
                    string repair=context+"\n上个回答不符合单步 JSON 约束，动作未执行。请只返回一个 JSON 对象：{\"message\":\"给用户的一句结果说明\",\"action\":{\"kind\":\"...\"}}。不要输出 Markdown、代码块、解释文字，也不要包含 message/action 之外的额外字段；action 内只保留该 kind 需要的字段（不要附带 reason、content、thought 等）。若目标已完成，返回 {\"message\":\"结果摘要\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"不超过200字的当前画面可见证据\"}}，结果清单写在 message 里，不要塞进 evidence。若还需一步操作，只返回一个 click/search/type/key 等动作；不确定时使用 {\"message\":\"需要用户补充什么\",\"action\":{\"kind\":\"ask\"}}。";
                    bool high=!readOnly && prefs.GroundingReady() && !brain.GroundingEscalated;
                    try
                    {
                        reply=await Vision.AskAsync(high?prefs.GroundingUrl:prefs.Url, high?prefs.GroundingModel:prefs.Model,
                            high?prefs.GroundingKey:prefs.Key, frame.Jpeg,goal,repair,readOnly,token);
                    }
                    catch (Vision.InvalidStep ex)
                    {
                        timeline.Record("vision.invalid","retry_failed", new Dictionary<string,string>{{"shape",ex.Shape ?? ""}});
                        throw;
                    }
                    await WaitForInput(token);
                }
                if (!String.IsNullOrEmpty(queuedSteerGoal))
                {
                    timeline.Record("agent.discard", "steered_while_planning");
                    continue;
                }
                Desktop.ThrowIfTakenOver(token);
                token.ThrowIfCancellationRequested();
                askSw.Stop();
                timeline.Record("vision.ask", reply.Action.Kind, new Dictionary<string, string> {
                    { "step", step.ToString() }, { "grounding", brain.GroundingEscalated.ToString() },
                    { "stage", brain.CurrentStageIndex + "/" + brain.TotalStages }, { "replans", brain.ReplanCount.ToString() },
                    { "decisionRequired", reply.Action.DecisionRequired.ToString() }
                }, askSw.ElapsedMilliseconds);
                token.ThrowIfCancellationRequested();

                var action = reply.Action;
                if (action.Kind == "look_back")
                {
                    var backSw = Stopwatch.StartNew();
                    if (screenHistory.Count == 0)
                    {
                        timeline.Record("vision.look_back", "empty");
                        RecordStepObstacle("当前没有更早画面可回看");
                        Remember("当前还没有更早的截图可供回看。请直接根据当前画面继续操作，或完成/提问。");
                        continue;
                    }
                    stepLabel = "第 " + step + " 步 · 回看最近画面…";
                    RefreshHudUi();
                    Decision backed = null;
                    try
                    {
                        backed = await LookBackAsync(context, token);
                    }
                    catch (Vision.InvalidStep)
                    {
                        timeline.Record("vision.invalid", "look_back");
                        RecordStepObstacle("回看画面没有返回可验证的动作");
                        Remember("回看历史画面后模型没有给出有效动作。请直接根据当前最新截图输出下一步动作（或 done/ask）。");
                        continue;
                    }
                    catch (ArgumentException ex)
                    {
                        timeline.Record("vision.look_back", "error",
                            new Dictionary<string, string> { { "error", Timeline.Redact(ex.Message, 120) } });
                        RecordStepObstacle("回看历史画面失败：" + ex.Message);
                        Remember("回看历史画面未能完成（" + ex.Message + "）。请直接根据当前画面继续操作。");
                        continue;
                    }
                    Desktop.ThrowIfTakenOver(token);
                    token.ThrowIfCancellationRequested();
                    backSw.Stop();
                    if (backed == null || backed.Action == null)
                    {
                        RecordStepObstacle("回看历史画面没有返回动作");
                        continue;
                    }
                    if (backed.Action.Kind == "look_back")
                    {
                        timeline.Record("vision.look_back", "again", null, backSw.ElapsedMilliseconds);
                        RecordStepObstacle("连续请求回看但未给出可执行动作");
                        Remember("已经回看过最近画面，请直接根据当前画面给出下一步动作，或 done/ask；不要再次输出 look_back。");
                        continue;
                    }
                    reply = backed;
                    action = reply.Action;
                    timeline.Record("vision.look_back", "resolved:" + action.Kind, null, backSw.ElapsedMilliseconds);
                }
                if (action.Kind == "look_closer")
                {
                    var zoomSw = Stopwatch.StartNew();
                    stepLabel = "第 " + step + " 步 · 放大核对画面…";
                    RefreshHudUi();
                    Decision zoomed = null;
                    try
                    {
                        zoomed = await LookCloserAsync(action, context, token);
                    }
                    catch (FocusChanged)
                    {
                        RecordStepObstacle("放大核对时前台窗口已切换");
                        continue;
                    }
                    catch (Vision.InvalidStep)
                    {
                        timeline.Record("vision.invalid", "look_closer");
                        RecordStepObstacle("放大核对没有返回可验证的动作");
                        Remember("放大核对后模型没有给出有效动作。请直接根据当前最新截图输出一个可执行动作（或 done/ask），不要反复请求放大。");
                        continue;
                    }
                    catch (ArgumentException ex)
                    {
                        timeline.Record("vision.look_closer", "error",
                            new Dictionary<string, string> { { "error", Timeline.Redact(ex.Message, 120) } });
                        RecordStepObstacle("放大局部失败：" + ex.Message);
                        Remember("放大局部未能完成（" + ex.Message + "）。请重新根据当前画面定位；不要重复无效的放大区域。");
                        continue;
                    }
                    Desktop.ThrowIfTakenOver(token);
                    token.ThrowIfCancellationRequested();
                    zoomSw.Stop();
                    if (zoomed == null || zoomed.Action == null)
                    {
                        RecordStepObstacle("放大核对没有返回动作");
                        continue;
                    }
                    if (zoomed.Action.Kind == "look_closer" || zoomed.Action.Kind == "look_back")
                    {
                        timeline.Record("vision.look_closer", "again", null, zoomSw.ElapsedMilliseconds);
                        RecordStepObstacle("连续请求放大但未给出可执行动作");
                        Remember("已经看过放大图，请直接根据放大图给出下一步 click/type/search 等动作，或 done / ask；不要再输出 look_closer 或 look_back。");
                        continue;
                    }
                    if (zoomed.Action.Kind == "click_element")
                    {
                        timeline.Record("vision.look_closer", "click_element_rejected", null, zoomSw.ElapsedMilliseconds);
                        RecordStepObstacle("放大模式下不接受控件编号点击");
                        Remember("放大局部后请用坐标 click(x,y) 或 type(x,y,...) 点击目标；不要使用 click_element。");
                        continue;
                    }
                    reply = zoomed;
                    action = reply.Action;
                    timeline.Record("vision.look_closer", "resolved:" + action.Kind, null, zoomSw.ElapsedMilliseconds);
                }
                await WaitForInput(token);
                if (!String.IsNullOrWhiteSpace(action.Note)) RememberNote(action.Note);
                string searchTitle = frame == null ? "" :
                    (!String.IsNullOrEmpty(frame.CapturedTitle) ? frame.CapturedTitle : frame.Title);
                if (SearchGuard.NormalizeSearchAction(action, goal, searchTitle))
                    timeline.Record("search.normalize", action.Scope);
                if (!readOnly) taskState.SyncBrain(currentJobId, brain);
                if (prefs.DualEnabled && !String.IsNullOrEmpty(brain.PlanSummary))
                    brainPlanLine = brain.PlanSummary;

                if (readOnly)
                {
                    // Guide / read-only answers may carry a point, box or arrow.
                    // Draw it; never execute it. FinishAutoTask keeps this layer
                    // alive for read-only passes so the user can still see it.
                    if (action.Kind == "point" || action.Kind == "box" || action.Kind == "arrow")
                        ShowActionAnnotation(frame, action);
                    FinishAutoTask(RunOutcomeState.Completed, reply.Message);
                    return;
                }
                if (action.Kind == "gather")
                {
                    if (gatherCount >= 3)
                    {
                        RecordStepObstacle("只读前置查询已达上限，请直接基于已核实信息推进或汇报。", notDispatched: true);
                        Remember("只读前置查询已达上限，请基于当前已核实事实直接制定方案、操作界面或向用户交付。");
                        continue;
                    }
                    gatherCount++;
                    stepLabel = AgentTools.StatusLabel(action.Text);
                    if (!String.IsNullOrWhiteSpace(reply.Message)) brainPlanLine = reply.Message;
                    RefreshHudUi();
                    var gSw = Stopwatch.StartNew();
                    string observed;
                    try
                    {
                        observed = await AgentTools.ExecuteAsync(action.Text, action.Label, prefs,
                            EnvironmentContext.Build(DateTimeOffset.Now), token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception gex)
                    {
                        observed = "只读工具(" + action.Text + ")暂不可用：" + gex.Message;
                    }
                    token.ThrowIfCancellationRequested();
                    gSw.Stop();
                    timeline.Record("agent.gather", action.Text, null, gSw.ElapsedMilliseconds);
                    brain.RecordToolObservation(action.Text, observed);
                    taskState.SyncBrain(currentJobId, brain);
                    Remember("【只读核实:" + action.Text + "】" + observed);
                    budget.Dispatched("open_app", "opened");
                    continue;
                }
                if (action.Kind == "done")
                {
                    bool pureSynthesisDone = gatherCount > 0 && completionTracker.Effects == 0 &&
                        !GoalStart.RequiresDesktopAction(goal) && !String.IsNullOrWhiteSpace(action.Evidence);
                    if (pureSynthesisDone)
                    {
                        brain.AcceptCompletion(reply);
                        taskState.SyncBrain(currentJobId, brain);
                        checkpoint.NeedsGoalDetail = true;
                        FinishAutoTask(RunOutcomeState.Completed, reply.Message, false);
                        ShowSummaryCardIfUseful(frame, action, reply.Message, new List<string>(brain.KnownFacts), false);
                        return;
                    }
                    // Wave 5 P0 deterministic local ArithmeticVerificationGuard runs BEFORE LLM done_audit!
                    var arith = ArithmeticVerificationGuard.Verify(goal, reply.Message, action.Evidence);
                    if (arith.Kind == ArithmeticVerdictKind.Mismatch)
                    {
                        timeline.Record("goal.arithmetic_mismatch", arith.ExpectedExpression);
                        arithmeticVetoes++;
                        pointerMarker = null;
                        if (arithmeticVetoes >= 2 || budget.Remaining == 0)
                        {
                            FinishAutoTask(RunOutcomeState.Question, arith.Reason);
                            return;
                        }
                        RecordStepObstacle("本机算术核验拦截");
                        Remember(arith.Reason);
                        completionTracker.Reobserved();
                        continue;
                    }
                    bool requireZeroEffectProof = completionTracker.Effects == 0 &&
                        (System.Text.RegularExpressions.Regex.IsMatch(goal, @"打开|重开|重新|再|继续|又关|没开") ||
                         AgentIntent.Deliverable(goal) || SkydiveVoice.ShouldAutoExecute(goal, false));
                    var verdict = completionTracker.Assess(action, step > 1, requireZeroEffectProof);
                    checkpoint.Outcomes = new List<string>(completionTracker.Outcomes);
                    if (verdict.Kind != CompletionVerdictKind.Accept) checkpoint.AuditPending = true;
                    if (verdict.Kind == CompletionVerdictKind.Reconsider && budget.Remaining > 0)
                    {
                        RecordStepObstacle("完成度核验未通过");
                        Remember("系统复核：" + verdict.Guidance);
                        continue;
                    }
                    if (verdict.Kind != CompletionVerdictKind.Accept)
                    {
                        RecordStepObstacle("仍缺少可见结果或存在未完成事项");
                        FinishAutoTask(RunOutcomeState.Failed, "尚未核实全部结果，已保留进度。说「继续」可重新检查。", false);
                        return;
                    }
                    if (LongHorizonEngine.NeedsAudit(goal, checkpoint))
                    {
                        checkpoint.AuditPending = true;
                        var review = await ReviewProgress(budget, reply, token);
                        token.ThrowIfCancellationRequested();
                        if (review == null || autoPaused || !String.IsNullOrEmpty(queuedSteerGoal)) continue;
                        if (review.Verdict != "verified")
                        {
                            if (review.Verdict == "incomplete" && ++rejectedAudits < 2 && budget.Remaining > 0)
                            {
                                RecordStepObstacle("独立核验仍有未决项，请核对原目标，不要重复已完成操作。");
                                continue;
                            }
                            PauseHorizon(review.Failure ?? "仍有结果未经独立核实，已暂停。");
                            return;
                        }
                        checkpoint.AuditPending = false;
                    }
                    brain.AcceptCompletion(reply);
                    taskState.SyncBrain(currentJobId, brain);
                    var doneFrame = frame;
                    var doneNotes = new List<string>(taskNotes);
                    FinishAutoTask(RunOutcomeState.Completed, reply.Message);
                    ShowSummaryCardIfUseful(doneFrame, action, reply.Message, doneNotes, false);
                    return;
                }

                if (action.Kind == "ask")
                {
                    if (!brain.IsDeliberatedAsk && !action.DecisionRequired &&
                        !DualBrain.IsProtectedGate(goal, frame == null ? "" : frame.Title, reply.Message) &&
                        autonomousAskRecoveries < 2 && budget.Remaining > 0)
                    {
                        autonomousAskRecoveries++;
                        timeline.Record("action.recover", "autonomous_ask_recovery");
                        RecordStepObstacle("常规界面状态无需停下询问：" + reply.Message);
                        Remember("请不要因常规界面状态停下来反问用户（「" + reply.Message + "」），请自主打开目标软件/网页、站内搜索或换路径推进；仅敏感操作或个人偏好决定才使用 ask(decision_required:true)。");
                        continue;
                    }
                    var askFrame = frame;
                    var askNotes = new List<string>(taskNotes);
                    checkpoint.NeedsGoalDetail = !readOnly && DualBrain.RequiresPlan(goal) &&
                        !DualBrain.IsProtectedGate(goal, frame == null ? "" : frame.Title, reply.Message);
                    FinishAutoTask(RunOutcomeState.Question, reply.Message);
                    ShowSummaryCardIfUseful(askFrame, action, reply.Message, askNotes, true);
                    return;
                }

                if (localWords != null && localWords.Status == TaskStatus.RanToCompletion &&
                    Alignment.Adjust(frame,action,localWords.Result))
                    timeline.Record("vision.aligned","local_ocr");
                // SayHand v0.2.0 concurrent small-target SecondLook refinement (only when small=true).
                if (batch == null && prefs.EffectiveSecondLook() && action.Small &&
                    (action.Kind == "click" || action.Kind == "double_click" || action.Kind == "right_click") &&
                    frame != null && frame.Jpeg != null && frame.Width > 0 && frame.Height > 0)
                {
                    string slUrl = prefs.GroundingReady() ? prefs.GroundingUrl : prefs.Url;
                    string slModel = prefs.GroundingReady() ? prefs.GroundingModel : prefs.Model;
                    string slKey = prefs.GroundingReady() ? prefs.GroundingKey : prefs.Key;
                    var sl = await SecondLookVoter.RefineSmallTargetAsync(slUrl, slModel, slKey, frame, action, goal, token);
                    token.ThrowIfCancellationRequested();
                    if (sl.Changed)
                    {
                        action.X = sl.RefinedPoint.X;
                        action.Y = sl.RefinedPoint.Y;
                    }
                    timeline.Record("vision.second_look", sl.Agreed ? "agreed" : "picked",
                        new Dictionary<string, string> { { "changed", sl.Changed ? "1" : "0" }, { "votes", sl.ValidVotes.ToString() } });
                }
                string blockReason = Policy.BlockReason(goal, frame.Title, reply, false, frame);
                if (batch != null && action.Kind == "key" && blockReason == null)
                {
                    if (action.Key == "enter" && !ActionBatch.AllowsEnter(goal))
                        blockReason = "目标未明确要求搜索或回车，已停止批量提交。";
                    else if (action.Key == "ctrl+a" && !batch.AllowReplace)
                        blockReason = "目标未明确要求重填，已停止批次。";
                    else blockReason = CoreReview.BlockReason(action, frame, false);
                }
                if (blockReason != null)
                {
                    if (batch != null) timeline.Record("action.batch", "blocked");
                    timeline.Record("action.blocked", action.Kind, new Dictionary<string, string> { { "reason", blockReason } });
                    FinishAutoTask(RunOutcomeState.Failed, blockReason);
                    return;
                }

                if (action.Kind == "close")
                {
                    if (!Policy.HasExplicitCloseIntent(goal))
                    {
                        timeline.Record("action.blocked_unsolicited_close", action.CloseTarget);
                        if (++consecutiveErrors <= 2 && budget.Remaining > 0)
                        {
                            RecordStepObstacle("未授权调用 close 被拦截");
                            Remember("第 " + step + " 步被系统拦截：用户指令「" + goal + "」并未要求关闭窗口、标签页或退出应用，严禁擅自调用 close！若遇到页面内小弹窗遮挡，请用 click 点击弹窗自身的关闭/取消按钮；否则请直接在当前画面继续推进目标。");
                            continue;
                        }
                        FinishAutoTask(RunOutcomeState.Question, "为防止误关已打开的窗口，已拦截未授权的关闭动作。如需关闭请直接说明。");
                        return;
                    }
                    CloseTarget ct;
                    DestructiveGuard.TryParseTarget(action.CloseTarget, out ct);
                    var currentSnap = Desktop.CaptureSnapshot(frame.Window);
                    var guard = destructiveGuard.EvaluateClose(ct, currentSnap, !String.IsNullOrEmpty(action.Text), goal, voiceEpoch, speechStartedMs);
                    if (guard.Kind != DestructiveDecisionKind.Allow)
                    {
                        timeline.Record("close.guard", guard.Kind.ToString());
                        FinishAutoTask(RunOutcomeState.Question, guard.Reason);
                        return;
                    }
                }

                // Prevent double-toggling a newly opened menu/drawer/settings/fullscreen button back to closed!
                int candidateX = -1, candidateY = -1;
                if (action.Kind == "click") { candidateX = action.X; candidateY = action.Y; }
                else if (action.Kind == "click_element" && frame.Controls != null)
                {
                    var ec = frame.Controls.FirstOrDefault(c => c.Id == action.ElementId);
                    if (ec != null) { candidateX = ec.X; candidateY = ec.Y; }
                }
                // macOS v0.6.0 ActionFeedback stagnation guard: dead-space /
                // repeated ineffective clicks on the same spot pause the run.
                if (candidateX >= 0 && !screenChangedSinceLast && sameSpotClicks >= 4 &&
                    lastClickX >= 0 && lastClickY >= 0 &&
                    Math.Abs(candidateX - lastClickX) <= 25 && Math.Abs(candidateY - lastClickY) <= 25)
                {
                    timeline.Record("action.loop_break", "stagnant_click");
                    RecordStepObstacle("连续多次点击同一位置未见画面变化");
                    FinishAutoTask(RunOutcomeState.Question, "连续多次点击同一位置但画面没有变化，已暂停。请核对目标位置后说「继续」。");
                    return;
                }
                if (candidateX >= 0 && lastSettledClickX >= 0 && !toggleWarned && budget.Remaining > 0 &&
                    Math.Abs(candidateX - lastSettledClickX) <= 18 && Math.Abs(candidateY - lastSettledClickY) <= 18)
                {
                    toggleWarned = true;
                    timeline.Record("action.prevent_toggle_revert", candidateX + "," + candidateY);
                    RecordStepObstacle("防止重复点击已打开的开关控件");
                    Remember("【防复原拦截】上一步刚点击过同一开关位置 (" + candidateX + "," + candidateY + ") 且界面已经发生明显变化！再次点击同一按钮极可能把刚打开的界面重新关掉。请先仔细核对当前画面中已展开的面板或新区域：若目标界面已打开，请直接点击面板内部具体选项，或确认目标已完成后返回 done（附 completion=\"verified\" 与具体可见 evidence）。");
                    continue;
                }

                if (!Policy.Active(action))
                {
                    if (++consecutiveErrors <= 2 && budget.Remaining > 0)
                    {
                        timeline.Record("action.retry_annotation", action.Kind);
                        RecordStepObstacle("自动操作模式输出了只读标注");
                        Remember("当前处于自动操控模式，禁止输出 " + action.Kind + " 屏幕标注！请直接输出可执行动作（click / search / type / key / close / open_app / open_url）。");
                        continue;
                    }
                    FinishAutoTask(RunOutcomeState.Question, reply.Message);
                    return;
                }

                if (action.Kind == "search" && (action.Scope=="web" || action.Scope=="navigate") &&
                    SkydiveVoice.IsInPageSearchRequest(goal))
                {
                    if (consecutiveErrors>=2 || budget.Remaining == 0)
                    {
                        FinishAutoTask(RunOutcomeState.Failed,"未找到站内搜索框，已停止，未使用地址栏。");
                        return;
                    }
                    consecutiveErrors++;
                    timeline.Record("action.retry_inpage_search", action.Text);
                    RecordStepObstacle("站内搜索请求误用浏览器地址栏");
                    Remember("第 " + step + " 步被系统拦截：用户要求在网站/网页内部或指定位置搜索，禁止使用 scope=\"web\" 跑到浏览器地址栏！若目标网站还没打开，请先用 open_url 打开；若已在目标网页，请直接看截图里的站内搜索框，输出带坐标的 {\"kind\":\"search\",\"text\":\"" + action.Text + "\",\"scope\":\"page\",\"x\":...,\"y\":...} 或先 click(x, y) 点击该搜索框！");
                    continue;
                }

                if (action.Kind == "scroll" && consecutiveScrolls >= 4 && budget.Remaining > 0)
                {
                    timeline.Record("action.loop_break", "scroll");
                    consecutiveScrolls = 0;
                    RecordStepObstacle("连续滚动 4 次未找到目标");
                    Remember("【防循环拦截】已连续滚动 4 次仍未定位目标，禁止继续滚动！请改用其他路径：查看页面右侧或下方的「选集 / 展开全部 / 分段标签（如 1-30、31-60）」直接 click，或直接在站内搜索更具体的关键词（如「动漫名 第N集」）；若确实找不到目标再返回 ask。");
                    continue;
                }
                if (action.Kind == "search" && !String.IsNullOrEmpty(lastSearchQuery) &&
                    String.Equals(lastSearchQuery, (action.Text ?? "").Trim(), StringComparison.OrdinalIgnoreCase) &&
                    !screenChangedSinceLast && budget.Remaining > 0)
                {
                    timeline.Record("action.loop_break", "repeat_search");
                    lastSearchQuery = "";
                    RecordStepObstacle("画面未变时重复同一搜索词");
                    Remember("【防循环拦截】你刚刚已搜索过「" + action.Text + "」且画面未变，请不要重复搜索！请直接 click 当前页面里的搜索结果或目标条目。");
                    continue;
                }

                Desktop.Validate(action);
                Desktop.ThrowIfTakenOver(token);
                // v0.6.5: if user released mouse by voice during VLM RTT, skip stale pre-planned drag/follow/move!
                if (turnVoiceReleaseEpoch != voiceReleaseEpoch &&
                    (action.Kind == "drag" || action.Kind == "follow" || action.Kind == "move"))
                {
                    timeline.Record("action.skipped", "voice_release_epoch");
                    Remember(ProgressGuard.FormatBlockedTag("本步动作在语音松手前生成，已跳过并重新观察最新画面。"));
                    continue;
                }
                // v0.6.4: strict R2 draft/send separation & 90s cross-turn SendAttemptLedger.
                if (r2DraftState != null)
                {
                    bool isSendKey = action.Kind == "key" && R2DraftRules.IsReturnOrSendKey(action.Key);
                    bool isSendClick = (action.Kind == "click" || action.Kind == "click_element") &&
                        (R2DraftRules.LabelMatchesSend(action.Label, "", reply.Message) ||
                         (action.Kind == "click" && R2DraftRules.IsPlausibleR2SendClick(
                             Desktop.Map(frame.Bounds, action.X, action.Y), r2DraftState.EditorBand, frame.Bounds,
                             action.Label, "", reply.Message)));
                    if ((isSendKey || isSendClick) && (r2DraftState.BlocksSend ||
                        !r2DraftState.MatchesSurface(frame.ProcessId, surfaceSnap.Window, frame.Bounds, Desktop.CaptureHeaderFingerprint(frame))))
                    {
                        timeline.Record("action.blocked", "r2_draft_send_separation");
                        FinishAutoTask(RunOutcomeState.Question, "未能核实草稿回显或窗口已变，已暂停。请核对收件人和内容。");
                        return;
                    }
                    if ((isSendKey || isSendClick) && !r2DraftState.TryReserveSend(sendLedger,activeLogicalSendTaskId,frame.Title))
                    {
                        timeline.Record("action.blocked", "duplicate_send_ledger");
                        FinishAutoTask(RunOutcomeState.Question, "这份草稿已经尝试提交，请手动检查结果。");
                        return;
                    }
                }
                if (action.Kind == "type" && action.HasPoint && !action.ClearFirst &&
                    frame != null && frame.Editable &&
                    String.Equals(frame.FocusedRole, "Document", StringComparison.OrdinalIgnoreCase))
                {
                    IntPtr curTypeWin = frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : frame.Window;
                    if (curTypeWin != IntPtr.Zero && curTypeWin == lastTypeWin && lastTypeX >= 0 &&
                        Math.Abs(action.X - lastTypeX) <= 25 && Math.Abs(action.Y - lastTypeY) <= 25)
                    {
                        action.HasPoint = false;
                        timeline.Record("type.keep_caret", action.X + "," + action.Y);
                    }
                }
                if (action.Kind == "type" && isR2Surface && action.PressEnter)
                {
                    action.PressEnter = false;
                    Remember("当前控件无法读取，只输入草稿。需要在新画面核对后才能单独提交。");
                }
                frame.TypingGoal = goal;
                if (action.Kind == "type" && isR2Surface && !action.HasPoint)
                    frame.TypingLicense = textInputLicense;
                textInputLicense = null;
                string operation = Policy.Describe(action);
                stepLabel = "第 " + step + " 步 · " + operation;
                bubbleText = reply.Message;
                bubbleIsError = false;
                RefreshHudUi();
                ShowActionAnnotation(frame, action);

                var currentFrame = frame;
                currentFrame.Speed = prefs.ActionSpeed;
                currentFrame.UsedUiaFastPath = false;
                IntPtr curActionWin = currentFrame.CapturedForeground != IntPtr.Zero ? currentFrame.CapturedForeground : currentFrame.Window;
                currentFrame.SkipUiaFastPath = candidateX >= 0 && ineffectiveUiaWin != IntPtr.Zero &&
                    curActionWin == ineffectiveUiaWin &&
                    Math.Abs(candidateX - ineffectiveUiaX) <= 25 && Math.Abs(candidateY - ineffectiveUiaY) <= 25;
                long stepGapMs = (runTimer != null && lastDispatchEndMs >= 0) ? Math.Max(0, runTimer.ElapsedMilliseconds - lastDispatchEndMs) : -1;
                var execSw = Stopwatch.StartNew();
                bool retryExecFocus = false;
                TypedFeedback beforeFind = null;
                NativePixelBuffer beforeClick = null;
                var editPoint = System.Drawing.Point.Empty;
                try
                {
                    plan.Dispatching = true;
                    IntPtr extHint = lastExternalWindow;
                    if (isR2Surface && action.Kind == "click" && TextInputGate.HasTextInputIntent(goal, "", false) &&
                        !TextInputGate.IsHighRiskOpaqueEnvironment(currentFrame.ProcessName,currentFrame.Title,goal))
                    {
                        editPoint = Desktop.Map(currentFrame.Bounds, action.X, action.Y);
                        var roi = VisualCaretDetector.SuggestedCaptureROI(editPoint,currentFrame.Bounds);
                        beforeClick = await Task.Run(() => Desktop.CaptureNativeRoi(roi,surfaceSnap.Window,currentFrame.ProcessId),token);
                        token.ThrowIfCancellationRequested();
                    }
                    if (action.Kind == "close")
                    {
                        Desktop.GuardAuto(currentFrame,token);
                        IntPtr closeTargetWin = currentFrame.CapturedForeground!=IntPtr.Zero ? currentFrame.CapturedForeground : currentFrame.Window;
                        var beforeSnap = Desktop.ResolveCloseSnapshot(closeTargetWin,action);
                        CloseTarget ct;
                        DestructiveGuard.TryParseTarget(action.CloseTarget, out ct);
                        bool closed = await Task.Run(() => Desktop.ExecuteClose(closeTargetWin, action, token,beforeSnap), token);
                        destructiveGuard.RecordClose(ct, beforeSnap, closed, voiceEpoch, speechStartedMs, Environment.TickCount);
                    }
                    else if (action.Kind == "follow")
                    {
                        var outcome = await Task.Run(() => Desktop.ExecuteFollowAsync(currentFrame, action, followFrameBuffer, followController, token),token);
                        token.ThrowIfCancellationRequested();
                        timeline.Record("action.follow", outcome.Reason.ToString(), new Dictionary<string, string> {
                            { "frames", outcome.FramesProcessed.ToString() }
                        });
                        if (outcome.Reason != FollowEndReason.Timeout && outcome.Reason != FollowEndReason.SpeechRelease)
                        {
                            FinishAutoTask(RunOutcomeState.Question, "目标已丢失或窗口发生变化，已停止跟随并释放鼠标。");
                            return;
                        }
                        Remember("[EXECUTED · 跟随结束] 原因=" + outcome.Reason + "，处理帧数=" + outcome.FramesProcessed);
                    }
                    else if (action.Kind == "wait" &&
                        (action.WaitMode == "condition" || (ProgressGuard.IsCompoundConditionalGoal(goal) && action.WaitMode != "normal")))
                    {
                        string waitErr = progressGuard.RecordConditionalWaitPoll(DateTime.UtcNow);
                        if (waitErr != null)
                        {
                            FinishAutoTask(RunOutcomeState.Question, waitErr);
                            return;
                        }
                        await Task.Run(() => DispatchTask(currentFrame, action, token, extHint), token);
                    }
                    else
                    {
                        if (action.Kind == "click" && candidateX >= 0)
                        {
                            // v0.6.5 0ms first-click busy-control settle gate (only on repeat clicks within 24px / 2500ms).
                            IntPtr clickFg = currentFrame.CapturedForeground != IntPtr.Zero ? currentFrame.CapturedForeground : currentFrame.Window;
                            var clickPt = Desktop.Map(currentFrame.Bounds, action.X, action.Y);
                            if (progressGuard.SameSpotRepeatClickWithinWindow(currentFrame.ProcessId, clickFg, currentFrame.Bounds, clickPt, Environment.TickCount))
                            {
                                int waitedMs = 0;
                                var settle = await Task.Run(() => ProgressGuard.SettleWhileDisabledControl(
                                    () => ProgressGuard.IsDisabledControlAt(clickPt, currentFrame.ProcessId),
                                    () => !dispatchGate.MayCommit,
                                    token, out waitedMs),token);
                                token.ThrowIfCancellationRequested();
                                if (settle == SettleDisabledOutcome.Interrupted)
                                {
                                    timeline.Record("action.settle", "interrupted");
                                    continue;
                                }
                                if (waitedMs > 0) timeline.Record("action.settle", settle.ToString(), null, waitedMs);
                            }
                            progressGuard.RecordClickAnchor(currentFrame.ProcessId, clickFg, currentFrame.Bounds, clickPt, Environment.TickCount);
                        }
                        if (batch != null)
                        {
                            batch.Check();
                            if (!Desktop.SameSurface(batch.Origin, currentFrame)) throw new FocusChanged();
                            if (batch.Index == 1) await Desktop.PrepareBatchClick(currentFrame, action, batch, token);
                            if (action.Kind == "key")
                                beforeFind = await Task.Run(() => Desktop.ReadFindSelection(currentFrame, batch, token), token);
                            timeline.Record("action.batch", action.Kind, new Dictionary<string, string> {
                                { "index", batch.Index.ToString() }, { "streaming", batch.Streaming.ToString() }
                            });
                        }
                        currentFrame.ActiveBatch = batch;
                        try
                        {
                            await Task.Run(() => DispatchTask(currentFrame, action, token, extHint), token);
                        }
                        finally { currentFrame.ActiveBatch = null; }
                    }
                    token.ThrowIfCancellationRequested();
                    consecutiveErrors = 0;
                    autonomousAskRecoveries = 0;
                    resumeCheckpointContext = "";
                    execSw.Stop();
                    if (currentFrame.UsedUiaFastPath) runUiaFastPaths++;
                    if (runTimer != null) lastDispatchEndMs = runTimer.ElapsedMilliseconds;
                    if (liveTelemetry != null) liveTelemetry.MarkFirstAction(currentFrame.UsedUiaFastPath ? "uia_fastpath_" + action.Kind : action.Kind);
                    timeline.Record("action.dispatch", action.Kind, currentFrame.UsedUiaFastPath ? new Dictionary<string, string> { { "fastpath", "uia" } } : null, execSw.ElapsedMilliseconds);
                    if (action.Kind != "wait")
                    {
                        lastInputNs = VoiceOnsetSceneTimeline.NowNs();
                        if (liveFramePacing != null && liveFrameClock != null && LiveConnected && live.ScreenSharingActive)
                            liveFramePacing.Pulse(liveFrameClock.ElapsedMilliseconds);
                    }
                    brain.NotifyStepDispatched();
                    taskState.RecordDispatched(currentJobId, action, "已派发", step);
                }
                catch (InvalidOperationException ex)
                {
                    token.ThrowIfCancellationRequested();
                    if (ex is UserTakeoverException) throw;
                    ClearAnnotation();
                    timeline.Record("action.error", action.Kind, new Dictionary<string, string> { { "error", ex.Message } }, execSw.ElapsedMilliseconds);
                    if (batch != null)
                    {
                        timeline.Record("action.batch", "aborted");
                        throw;
                    }
                    if (ex is FocusChanged && focusRecoveries < 3 && budget.Remaining > 0 && action.Kind != "close")
                    {
                        focusRecoveries++;
                        timeline.Record("action.recover", "focus_changed");
                        RecordStepObstacle("界面焦点切换中", notDispatched: true);
                        retryExecFocus = true;
                    }
                    else if (ex is SearchInterrupted && searchRecoveries < 1 && budget.Remaining > 0 &&
                        !ex.Message.Contains("敏感") && !ex.Message.Contains("密码"))
                    {
                        searchRecoveries++;
                        timeline.Record("action.recover", "search_fallback_to_click_type");
                        RecordStepObstacle("一键搜索未完成：" + ex.Message, notDispatched: true);
                        Remember("第 " + step + " 步一键 search 未能完成（" + ex.Message + "），请改用分步输入：先 click 点击截图中搜索框中心坐标，下一步再用 type（设 clear:true, enter:true）输入搜索词并回车。");
                        continue;
                    }
                    else if (ex.Message != null && ex.Message.Contains("目标附近的画面已改变") && patchRecoveries < 3 && budget.Remaining > 0)
                    {
                        patchRecoveries++;
                        timeline.Record("action.recover", "dynamic_patch_relocate");
                        RecordStepObstacle("目标附近局部画面动态变化", notDispatched: true);
                        Remember("第 " + step + " 步目标附近有动画或悬停变化未点击，请根据最新截图重新定位目标（若控件列表有对应项可优先用 click_element）。");
                        continue;
                    }
                    else
                    {
                        if (MustStop(ex) || action.Kind=="close" || ++consecutiveErrors >= 2) throw;
                        RecordStepObstacle("动作未能执行：" + ex.Message);
                        Remember("第 " + step + " 步未能执行 " + operation + "（" + ex.Message + "），请改用其他可行方法。");
                        continue;
                    }
                }
                finally { plan.Dispatching = false; }
                if (retryExecFocus)
                {
                    await Task.Delay(180, token);
                    IntPtr fgAfter = Desktop.Foreground();
                    if (fgAfter != IntPtr.Zero && !Desktop.IsOwnWindow(fgAfter)) lastExternalWindow = fgAfter;
                    Remember("界面或标签页刚刚完成加载/切换，上一步基于旧画面的操作未执行，请直接根据最新画面继续推进目标。");
                    continue;
                }
                token.ThrowIfCancellationRequested();
                ClearAnnotation();

                if (action.Kind == "type")
                {
                    IntPtr tw = currentFrame.CapturedForeground != IntPtr.Zero ? currentFrame.CapturedForeground : currentFrame.Window;
                    lastTypeWin = tw;
                    if (action.HasPoint) { lastTypeX = action.X; lastTypeY = action.Y; }
                }
                else if (action.Kind != "wait")
                {
                    lastTypeWin = IntPtr.Zero;
                    lastTypeX = lastTypeY = -1;
                }
                if (action.Kind == "scroll") consecutiveScrolls++;
                else consecutiveScrolls = 0;
                if (action.Kind == "search") lastSearchQuery = (action.Text ?? "").Trim();
                else lastSearchQuery = "";
                if (action.Kind == "click" || action.Kind == "double_click")
                {
                    if (lastClickX >= 0 && Math.Abs(action.X - lastClickX) <= 25 && Math.Abs(action.Y - lastClickY) <= 25 && !screenChangedSinceLast)
                        sameSpotClicks++;
                    else
                        sameSpotClicks = 0;
                    lastClickX = action.X;
                    lastClickY = action.Y;
                }
                else
                {
                    sameSpotClicks = 0;
                    lastClickX = lastClickY = -1;
                }

                string extraNote = "";
                if (consecutiveScrolls == 3)
                    extraNote = " 【提示】已连续滚动 3 次，若仍看不到目标请停止盲目滚动，优先找「选集/展开全部/分段区间」或换站内搜索词。";
                else if (sameSpotClicks >= 1)
                    extraNote = " 【提示】刚在相近坐标重复点击但界面几乎未变，请核对坐标、改用单击/悬停露出隐藏按钮或改用快捷键（如 f11 / f）。";
                Remember("第 " + step + " 步已执行 " + operation + "（" + reply.Message + "），请对照最新截图核实是否生效。" + extraNote);

                var feedbackTimer=Stopwatch.StartNew();
                var observation=await Task.Run(()=> {
                    var beforeTyping = currentFrame.BeforeTyping;
                    currentFrame.BeforeTyping = null;
                    string reaction = Desktop.AwaitReaction(currentFrame,action,token,frames);
                    if (reaction == "unchanged" && beforeTyping != null &&
                        TypedFeedback.Confirmed(beforeTyping, Desktop.ReadTypedEdit(currentFrame, action, token)))
                        return "typed";
                    if (reaction == "unchanged" && beforeFind != null &&
                        TypedFeedback.Confirmed(beforeFind, Desktop.ReadFindSelection(currentFrame, batch, token)))
                        return "selected";
                    return reaction;
                },token);
                token.ThrowIfCancellationRequested();
                // Browser search submits with Enter; give the tab a brief bounded settle window
                // if the title has not yet changed so the next capture sees the results page, not
                // the pre-navigation omnibox page.
                if (action.Kind == "search" && SearchHelper.IsBrowserProcess(currentFrame.ProcessName) &&
                    currentFrame.CapturedForeground != IntPtr.Zero)
                {
                    if (frames != null) frames.Invalidate();
                    string beforeTitle = currentFrame.CapturedTitle ?? "";
                    var navSw = Stopwatch.StartNew();
                    while (navSw.ElapsedMilliseconds < 600)
                    {
                        if (Desktop.Foreground() != currentFrame.CapturedForeground) break;
                        string curTitle = ReadWindowTitle(currentFrame.CapturedForeground);
                        if (!String.IsNullOrEmpty(beforeTitle) && !String.Equals(curTitle, beforeTitle, StringComparison.Ordinal)) break;
                        await Task.Delay(75, token);
                    }
                }
                feedbackTimer.Stop();
                timeline.Record("screen.reaction",observation,null,feedbackTimer.ElapsedMilliseconds);
                if (currentFrame.UsedUiaFastPath && observation == "unchanged" && candidateX >= 0)
                {
                    ineffectiveUiaWin = currentFrame.CapturedForeground != IntPtr.Zero ? currentFrame.CapturedForeground : currentFrame.Window;
                    ineffectiveUiaX = candidateX;
                    ineffectiveUiaY = candidateY;
                }
                else if (observation == "settled" || observation == "typed" || observation == "selected")
                {
                    ineffectiveUiaWin = IntPtr.Zero;
                    ineffectiveUiaX = ineffectiveUiaY = -1;
                }
                timeline.Record("step.cycle", action.Kind, new Dictionary<string, string> {
                    { "capture_ms", stepCaptureMs.ToString() },
                    { "ask_ms", askSw.ElapsedMilliseconds.ToString() },
                    { "dispatch_ms", execSw.ElapsedMilliseconds.ToString() },
                    { "reaction_ms", feedbackTimer.ElapsedMilliseconds.ToString() },
                    { "reused", stepReusedFrame ? "1" : "0" },
                    { "fastpath", currentFrame.UsedUiaFastPath ? "1" : "0" },
                    { "batch", stepUsedBatchCache ? "1" : "0" },
                    { "obs", observation }
                }, stepGapMs >= 0 ? (long?)stepGapMs : null);
                bool actionChanged = observation == "settled" || observation == "typed" || observation == "selected";
                if (beforeClick != null)
                {
                    var hit = await Task.Run(() => {
                        var afterClick = Desktop.CaptureNativeRoi(beforeClick.RoiGlobal,surfaceSnap.Window,currentFrame.ProcessId);
                        if (afterClick == null) return null;
                        bool messaging = R2DraftRules.IsMessagingInputGoal(goal, "");
                        return VisualCaretDetector.DetectCaretAppearance(beforeClick,afterClick,editPoint,currentFrame.Bounds,messaging)
                            ?? VisualCaretDetector.DetectCaretBlink(beforeClick,afterClick,editPoint,currentFrame.Bounds,messaging);
                    },token);
                    token.ThrowIfCancellationRequested();
                    if (hit != null && !hit.ClampedBandGlobal.IsEmpty && dispatchGate.MayCommit)
                        textInputLicense = TextInputGate.MakeLicense(surfaceSnap,TextInputLicenseSource.VisualCaretFocus,
                            false,true,hit.ClampedBandGlobal);
                }
                completionTracker.Observed(action, actionChanged);
                brain.NotifyStepObserved(actionChanged);
                budget.Dispatched(action.Kind, observation);
                // Update window-bound every-step red crosshair marker (v0.6.2).
                IntPtr fgPost = Desktop.Foreground();
                IntPtr prevWin = currentFrame.CapturedForeground != IntPtr.Zero ? currentFrame.CapturedForeground : currentFrame.Window;
                bool majorBoundary = fgPost != IntPtr.Zero && prevWin != IntPtr.Zero && fgPost != prevWin;
                if (majorBoundary || !Policy.IsPointer(action) && action.Kind != "click_element")
                {
                    pointerMarker = null;
                }
                else if (candidateX >= 0)
                {
                    pointerMarker = new PointerMarkerState {
                        X = candidateX, Y = candidateY,
                        Window = prevWin, ProcessId = currentFrame.ProcessId,
                        Bounds = currentFrame.Bounds,
                        Title = currentFrame.Title,
                        Ineffective = !actionChanged,
                        WasBlocked = false
                    };
                }
                // Update context-scoped ProgressGuard, FastBurstCycleDetector & 2nd-click toggle warning (Wave 5 & v0.6.5).
                if (actionChanged)
                {
                    progressGuard.RecordSubstantiveAdvance(action.Kind, currentFrame.ProcessId, prevWin,
                        candidateX >= 0 ? (System.Drawing.Point?)new System.Drawing.Point(candidateX, candidateY) : null,
                        true, false, false);
                }
                else if (action.Kind == "click" && candidateX >= 0)
                {
                    var scrPt = Desktop.Map(currentFrame.Bounds, action.X, action.Y);
                    bool disabledCtrl = ProgressGuard.IsDisabledControlAt(scrPt, currentFrame.ProcessId);
                    if (!progressGuard.RecordIneffectiveClick(currentFrame.ProcessId, prevWin,
                        new System.Drawing.Point(candidateX, candidateY), null, RiskLevel.Low, "", action.Label, disabledCtrl, false))
                    {
                        timeline.Record("action.cooldown_exempt", "disabled_control");
                        Remember("该控件可能处于短暂禁用/冷却过渡期，建议短等恢复后再点击。");
                    }
                }
                if (action.Kind == "type" && isR2Surface)
                {
                    var hdr = Desktop.CaptureHeaderFingerprint(currentFrame);
                    var band = R2DraftRules.ResolvedModelEditorBounds(action.EditorBounds, currentFrame.Bounds);
                    if (band.IsEmpty) band = R2DraftRules.BoundedComposeFallbackBand(currentFrame.Bounds);
                    r2DraftState = new R2DraftState {
                        ProcessId = currentFrame.ProcessId, Window = prevWin, WindowBounds = currentFrame.Bounds,
                        EditorBand = band, DraftDigest = (action.Text ?? "").GetHashCode(), DraftText = action.Text,
                        HeaderFingerprint = hdr, EchoVerified = actionChanged, StepTyped = step, ObservedPostDraftStep = null
                    };
                    if (actionChanged)
                    {
                        lastOpaqueContext = new OpaqueTaskContext {
                            ProcessId = currentFrame.ProcessId, Window = prevWin, WindowBounds = currentFrame.Bounds,
                            HeaderFingerprint = hdr, EditorBand = band,
                            RecipientCue = action.VerifiedRecipient ?? "", PendingDraft = action.Text ?? "",
                            ExecutedSummary = Timeline.Redact(reply.Message, 160),
                            SavedAtUtc = DateTime.UtcNow, LogicalSendTaskId = activeLogicalSendTaskId
                        };
                    }
                }
                string cycleSig = action.Kind + "|" + candidateX + "," + candidateY + "|" + action.Key + "|" + action.ElementId;
                string cycleWin = currentFrame.ProcessId + "|" + prevWin.ToInt64();
                int cyc = cycleDetector.Observe(cycleSig, cycleWin, null, actionChanged, false);
                if (cyc > 0)
                {
                    timeline.Record("action.cycle", cyc.ToString());
                    if (cyc >= 2 && batch == null && PostBurstReflection.CooldownReady(lastMidTaskReflectUtc, DateTime.UtcNow))
                    {
                        // Recheck the fresh post-action frame and honor pause/replan
                        // through the same path as periodic reviews.
                        reviewCycle = true;
                    }
                    else
                    {
                        Remember("检测到重复操作循环或画面回弹，请核对当前状态并换用其他方式推进，切勿反复点击同一开关。");
                    }
                }
                if (candidateX >= 0 && action.Kind == "click")
                {
                    string toggleTip = progressGuard.ToggleRepeatWarningIfNeeded(currentFrame.ProcessId, prevWin,
                        new System.Drawing.Point(candidateX, candidateY), currentFrame.ProcessName, "", action.Label, goal);
                    if (!String.IsNullOrEmpty(toggleTip)) Remember(toggleTip);
                }
                if (batch != null)
                {
                    Desktop.ThrowIfTakenOver(token);
                    try
                    {
                        if (!ActionBatch.Stable(observation, action.Kind))
                            throw new InvalidOperationException("无法确认画面稳定，已停止剩余批次。");
                        if (action.Kind == "type") batch.Typed = action.Text;
                        if (revision == batchRevision)
                        {
                            batch.Check();
                            pendingStep = await batch.NextAsync();
                            if (pendingStep == null) batch = null;
                        }
                    }
                    catch { timeline.Record("action.batch", "aborted"); throw; }
                }
                if (candidateX >= 0 && (observation == "settled" || observation == "limit"))
                {
                    lastSettledClickX = candidateX;
                    lastSettledClickY = candidateY;
                    toggleWarned = false;
                }
                else if (action.Kind != "wait" && action.Kind != "move")
                {
                    lastSettledClickX = lastSettledClickY = -1;
                    lastTypeX = lastTypeY = -1;
                    lastTypeWin = IntPtr.Zero;
                    toggleWarned = false;
                }
                IntPtr fgNow=Desktop.Foreground();
                if (fgNow!=IntPtr.Zero && !Desktop.IsOwnWindow(fgNow)) lastExternalWindow=fgNow;
            }
            catch (UserTakeoverException tex)
            {
                plan.Job.ThrowIfCancellationRequested();
                EnterTakeoverPause(tex.TakeoverKind);
                if (frames != null) frames.Invalidate();
                pendingStep = null;
                batch = null;
                pointerMarker = null;
                textInputLicense = null;
                previousSamples = null;
                screenChangedSinceLast = true;
                Remember("【用户接管暂停】用户手动接管了键鼠操作，已释放控制并取消旧派发。恢复后请重新核对最新画面，切勿重复用户已完成的操作。");
                if (brain != null) brain.RecordTakeoverInterrupt("用户手动接管暂停，恢复后按最新画面核对继续。");
                plan.Restart(false);
            }
            catch (ActionBatch.Superseded)
            {
                plan.Job.ThrowIfCancellationRequested();
                plan.Cancel();
                pendingStep = null;
                plan.Restart(batch != null);
                ClearAnnotation();
                timeline.Record("action.batch", "superseded");
            }
            catch (OperationCanceledException)
            {
                // Hard stops (Esc, Stop button, spoken stop, lock, shutdown) cancel plan.Job
                // and ALWAYS terminate immediately. Only a superseded plan or soft takeover
                // pause may restart and wait for explicit resume.
                if (!plan.Token.IsCancellationRequested || plan.Job.IsCancellationRequested) throw;
                ClearAnnotation();
                pendingStep = null;
                if (plan.TakeoverPaused)
                {
                    if (frames != null) frames.Invalidate();
                    batch = null;
                    pointerMarker = null;
                    textInputLicense = null;
                    previousSamples = null;
                    screenChangedSinceLast = true;
                    Remember("【用户接管暂停】用户手动接管了键鼠操作，已释放控制并取消旧派发。恢复后请重新核对最新画面，切勿重复用户已完成的操作。");
                    if (brain != null) brain.RecordTakeoverInterrupt("用户手动接管暂停，恢复后按最新画面核对继续。");
                    plan.Restart(false);
                }
                else
                {
                    plan.Restart(batch != null);
                    timeline.Record("action.interrupted", "recapture");
                }
            }

            timeline.Record("agent.budget", "exhausted", new Dictionary<string,string> { { "limit", budget.Limit.ToString() } });
            PauseHorizon("本轮已达到 " + budget.Limit + " 步。");
        }

        void FinishAutoTask(RunOutcomeState state, string message, bool shareFrame=true)
        {
            Desktop.ArmTakeover(false);
            Desktop.RestoreBorrowedPointer();
            RecordRunHistory(state, message);
            protectResult=true;
            if (state==RunOutcomeState.Question || state==RunOutcomeState.Failed)
            {
                latestSpokenGoal=goal;
                editOffered=true;
                routeStatus="点击下方提示可修改指令";
            }
            if (shareFrame && !readOnly) RememberRequest(goal);
            taskState.Finish(currentJobId, state, message, step);
            long? finishElapsed = runTimer != null ? (long?)runTimer.ElapsedMilliseconds : null;
            timeline.Record("agent.finish", state.ToString(), new Dictionary<string, string> {
                { "steps", step.ToString() }, { "effects", completionTracker.Effects.ToString() },
                { "model_calls", runModelCalls.ToString() }, { "reused_frames", runReusedFrames.ToString() },
                { "uia_fastpath", runUiaFastPaths.ToString() }, { "takeover_pauses", runTakeoverPauses.ToString() },
                { "fail_reason", CategorizeRunOutcome(state, runFailCategory, message) }
            }, finishElapsed);
            workingMemory.RecordTurn(goal, frame == null ? "桌面" : frame.Title, history, state, message, completionTracker.InAppEffects);
            toolReceipts.StageJobResult(currentJobId, voiceEpoch, state, message, step, completionTracker.Effects, completionTracker.InAppEffects,
                goal, workingMemory.ActiveTopic);
            DisposeBrain();
            if (!readOnly) DisposeAnnotation();
            history.Clear();
            taskNotes.Clear();
            screenHistory.Clear();
            restoredStageReceipts.Clear();
            resumeCheckpointContext = "";
            activeAvoidPoint = null;
            frame = null;
            step = 0;
            stepLabel = "";
            brainPlanLine = "";
            autoPaused = false;
            takeoverPaused = false;
            takeoverSource = TakeoverSource.None;
            Render(Stage.Hud);
            ShowBubble(message, state == RunOutcomeState.Failed);
            if (LiveConnected)
            {
                if (shareFrame) PushLiveFrameAsync("result", true);
                FlushStagedLiveResults();
            }
            // The checkpoint is terminal. A new launch on the next dispatcher
            // turn must not be dropped while Run awaits its final continuation.
            // Run disposes its own token and only clears a matching pending job.
            pending = null;
        }

        void RecordRunHistory(RunOutcomeState state, string message)
        {
            try
            {
                runHistory.Record(currentJobId == Guid.Empty ? "" : currentJobId.ToString("N"), goal, state, message,
                    step, frame == null ? "" : frame.Title, taskNotes);
            }
            catch (Exception) { }
        }

        // ==================== Settings & Multi-Profile Management ====================

        void RebuildTrayProfiles()
        {
            if (profilesMenu == null) return;
            profilesMenu.DropDownItems.Clear();
            string active = prefs.EffectiveProfileName();
            foreach (string name in prefs.AllProfileNames())
            {
                string captured = name;
                var item = new Forms.ToolStripMenuItem(captured);
                item.Checked = String.Equals(captured, active, StringComparison.OrdinalIgnoreCase);
                item.Click += delegate {
                    View.Dispatcher.BeginInvoke((Action)delegate {
                        if (stage == Stage.Hud && !LiveActive)
                            SwitchProfileByName(captured, false);
                    });
                };
                profilesMenu.DropDownItems.Add(item);
            }
        }

        void SwitchProfileByName(string name, bool reopenSettings)
        {
            try
            {
                var switched = prefs.SwitchProfile(name);
                switched.Save(settingsFile);
                prefs = switched;
                DisposeBrain();
                RebuildTrayProfiles();
                if (reopenSettings) Configure("LiveTab");
                else
                {
                    RefreshHudUi();
                    ShowBubble("已切换方案：" + prefs.EffectiveProfileName(), false);
                }
                timeline.Record("profile.switch", prefs.EffectiveProfileName());
            }
            catch (Exception ex)
            {
                if (reopenSettings)
                {
                    Label("SettingsError").Text = ex.Message;
                    Visible("SettingsError", true);
                }
                else ShowBubble(ex.Message, true);
            }
        }

        void CreateNewProfile(bool copyCurrent)
        {
            try
            {
                var next = prefs.CreateProfile(copyCurrent);
                prefs = next;
                DisposeBrain();
                RebuildTrayProfiles();
                Configure();
                Label("SettingsError").Foreground = (Brush)View.FindResource("Quiet");
                Label("SettingsError").Text = copyCurrent ? "已复制当前方案，修改后点击保存生效。" : "已创建空白方案，填写百炼 API Key 后即可保存。";
                Visible("SettingsError", true);
            }
            catch (Exception ex)
            {
                Label("SettingsError").Text = ex.Message;
                Visible("SettingsError", true);
            }
        }

        void DeleteCurrentProfile()
        {
            if (prefs.OtherProfiles == null || prefs.OtherProfiles.Count == 0)
            {
                Label("SettingsError").Text = "至少需要保留一个模型方案。";
                Visible("SettingsError", true);
                return;
            }
            string nextName = prefs.OtherProfiles[0].Name;
            string oldName = prefs.EffectiveProfileName();
            try
            {
                var switched = prefs.SwitchProfile(nextName).DeleteProfile(oldName);
                switched.Save(settingsFile);
                prefs = switched;
                DisposeBrain();
                RebuildTrayProfiles();
                Configure("LiveTab");
            }
            catch (Exception ex)
            {
                Label("SettingsError").Text = ex.Message;
                Visible("SettingsError", true);
            }
        }

        async void FetchModelsInto(string urlBox, string keyBox, string comboName, string targetModelBox)
        {
            string endpoint = Box(urlBox).Text.Trim();
            string apiKey = Secret(keyBox).Password.Trim();
            Visible("SettingsError", false);
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                {
                    var ids = await Vision.FetchModelsAsync(endpoint, apiKey, cts.Token);
                    if (closing || stage != Stage.Settings) return;
                    if (ids.Count == 0)
                    {
                        Label("SettingsError").Text = "服务未返回可用模型列表，请手动填写模型 ID。";
                        Visible("SettingsError", true);
                        return;
                    }
                    var combo = Get<ComboBox>(comboName);
                    combo.ItemsSource = ids;
                    Visible(comboName, true);
                    combo.IsDropDownOpen = true;
                }
            }
            catch (Exception ex)
            {
                if (closing || stage != Stage.Settings) return;
                Label("SettingsError").Foreground = new SolidColorBrush(Color.FromRgb(176, 42, 49));
                Label("SettingsError").Text = ex is ArgumentException || ex is InvalidOperationException || ex is TimeoutException
                    ? ex.Message : "无法获取模型列表，请检查服务地址和 API Key。";
                Visible("SettingsError", true);
            }
        }

        void RefreshMemoryUi()
        {
            if (View == null || View.FindName("MemoryList") == null) return;
            string wm = workingMemory.LiveMemorySummary(220);
            Label("WorkingMemoryStatus").Text = wm.Length == 0
                ? "当前本次会话暂无工作记忆（退出或空闲 10 分钟自动清空）。"
                : "本次会话工作记忆：" + wm;
            var list = Get<ListBox>("MemoryList");
            list.ItemsSource = longTermMemory.Items.Select(m => new MemoryListItem {
                Id = m.Id,
                Display = "[" + m.CategoryTitle() + "] " + m.Content
            }).ToList();
            var history = Get<ListBox>("HistoryList");
            history.ItemsSource = runHistory.Items.Select(r => new HistoryListItem {
                Id = r.Id, Goal = r.Goal, Display = FormatHistory(r)
            }).ToList();
            var cost = CostLedger.Current.Summary();
            string costText = cost.TotalCalls == 0
                ? "尚无 Chat Completions 费用记录。"
                : "今日 " + cost.TodayCalls + " 次 · 输入 " + cost.TodayPrompt + " / 输出 " + cost.TodayCompletion +
                    (cost.TodayCached > 0 ? "（缓存命中 " + cost.TodayCached + "）" : "") +
                    " tokens · 约 ¥" + cost.TodayCost.ToString("0.0000", System.Globalization.CultureInfo.CurrentCulture) +
                    "；累计 " + cost.TotalCalls + " 次 · 约 ¥" + cost.TotalCost.ToString("0.0000", System.Globalization.CultureInfo.CurrentCulture) + "。";
            if (cost.InputRate == 0 && cost.OutputRate == 0) costText += " 未设置单价，仅记录 tokens。";
            if (cost.DailyLimit > 0 || cost.TotalLimit > 0)
                costText += " 已设预算：" + (cost.DailyLimit > 0 ? "今日上限 ¥" + cost.DailyLimit.ToString("0.00", System.Globalization.CultureInfo.CurrentCulture) : "今日不限") +
                    "，" + (cost.TotalLimit > 0 ? "总上限 ¥" + cost.TotalLimit.ToString("0.00", System.Globalization.CultureInfo.CurrentCulture) : "总预算不限") + "。";
            if (!String.IsNullOrEmpty(cost.LastError)) costText += " 账本错误：" + cost.LastError;
            Label("CostSummary").Text = costText;
            Label("LiveCostSummary").Text = lastLiveSummary;
        }

        void ApplyGlobalPreferences()
        {
            Vision.SetCustomInstructions(prefs.CustomInstructions);
            CostLedger.Current.Configure(prefs.CostInputPerMillion, prefs.CostOutputPerMillion,
                prefs.CostDailyLimit, prefs.CostTotalLimit);
        }

        static string FormatMoneyInput(double value)
        {
            return value.ToString("0.####", System.Globalization.CultureInfo.CurrentCulture);
        }

        static double ParseMoneyInput(string raw, string label)
        {
            string text = (raw ?? "").Trim();
            if (text.Length == 0) return 0;
            double value;
            if (!Double.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.CurrentCulture, out value) &&
                !Double.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value))
                throw new ArgumentException(label + "请输入数字，例如 2.5 或 0。");
            return value;
        }

        static string FormatHistory(RunRecord r)
        {
            DateTime finished;
            string when = DateTime.TryParse(r.FinishedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out finished)
                ? finished.ToLocalTime().ToString("MM-dd HH:mm") : "";
            string text = (when.Length > 0 ? "[" + when + "] " : "") + r.StateLabel() + " · " + r.Goal;
            if (r.Steps > 0) text += "（" + r.Steps + " 步）";
            if (r.Notes != null && r.Notes.Count > 0) text += " · 笔记 " + r.Notes.Count + " 条";
            if (!String.IsNullOrEmpty(r.Result)) text += " — " + r.Result;
            return Timeline.Redact(text, 160);
        }

        void OpenLogsFolder()
        {
            try
            {
                Directory.CreateDirectory(Timeline.LogDirectory);
                Process.Start(new ProcessStartInfo(Timeline.LogDirectory) { UseShellExecute = true });
            }
            catch (Exception) { }
        }

        string BuildLiveMemoryHint()
        {
            var parts = new List<string>();
            string wm = workingMemory.LiveMemorySummary(260);
            if (wm.Length > 0) parts.Add(wm);
            string lt = longTermMemory.LiveOnDemandSummary(workingMemory.MacroObjective, workingMemory.KeyEntities, prefs.LongTermMemoryEnabled);
            if (lt.Length > 0) parts.Add("用户偏好：" + lt);
            return String.Join("；", parts);
        }

        void SelectSettingsTab(string tab)
        {
            if (View == null || View.FindName("LivePage") == null) return;
            if(tab!="LiveTab") CancelOwnerSetup();
            else if(ownerSetup==null) RefreshOwner();
            Visible("LivePage", tab == "LiveTab");
            Visible("VisionPage", tab == "VisionTab");
            Visible("BrainPage", tab == "BrainTab");
            Visible("MemoryPage", tab == "MemoryTab");
            if (tab == "MemoryTab") RefreshMemoryUi();
            Get<ScrollViewer>("Scroll").ScrollToTop();
        }

        void OnProviderChanged(bool openAI)
        {
            if (View == null || View.FindName("LiveExample") == null) return;
            Label("LiveExample").Text = openAI ? RealtimeProtocol.OpenAIExample : RealtimeProtocol.DashScopeExample;
            UpdateAsrOption();
            if (!loadingSettings) Secret("LiveKey").Clear();
        }

        void UpdateAsrOption()
        {
            Visible("IndependentAsrOption", StreamingAsr.Supports(Box("LiveUrl").Text,
                Get<RadioButton>("OpenAI").IsChecked == true));
        }

        void UpdateFastModelSummary()
        {
            if (View == null || View.FindName("FastModel") == null) return;
            string url = Box("Url").Text.Trim();
            string model = Box("Model").Text.Trim();
            if (url.Length == 0 || model.Length == 0)
            {
                Label("FastModel").Text = "请先在“视觉快脑”填写视觉执行模型。";
                return;
            }
            string host = url;
            try { host = Vision.Endpoint(url).GetLeftPart(UriPartial.Authority); }
            catch (Exception) { }
            Label("FastModel").Text = "快脑：" + model + " · " + host;
        }

        void CopyFastToDirector()
        {
            string url = Box("Url").Text.Trim();
            string model = Box("Model").Text.Trim();
            string key = Secret("Key").Password;
            Box("DirectorUrl").Text = url;
            Box("DirectorModel").Text = model;
            Secret("DirectorKey").Password = key;
            Box("DirectorModel").Focus();
            Box("DirectorModel").SelectAll();
        }

        void CopyFastToGrounding()
        {
            string url = Box("Url").Text.Trim();
            string key = Secret("Key").Password;
            Box("GroundingUrl").Text = url;
            Secret("GroundingKey").Password = key;
            Box("GroundingModel").Focus();
            Box("GroundingModel").SelectAll();
        }

        void CopyFastToVoice()
        {
            string url = Box("Url").Text.Trim();
            string key = Secret("Key").Password;
            if (url.Length == 0) url = "https://dashscope.aliyuncs.com/compatible-mode/v1";
            Get<CheckBox>("Cloud").IsChecked = true;
            Visible("CloudFields", true);
            Box("VoiceUrl").Text = url;
            Box("VoiceModel").Text = "qwen3-asr-flash";
            Secret("VoiceKey").Password = key;
            Box("VoiceModel").Focus();
            Box("VoiceModel").SelectAll();
        }

        async void CheckQuickConnectionAsync()
        {
            if (closing || stage != Stage.Settings) return;
            string endpoint = Box("Url").Text.Trim(), key = Secret("Key").Password.Trim(), model = Box("Model").Text.Trim();
            if (endpoint.Length == 0 || model.Length == 0 || key.Length == 0)
            { Label("QuickStatus").Text = "请先填好视觉服务地址、模型和 Key。"; return; }
            Btn("CheckQuickConnection").IsEnabled = false;
            Label("QuickStatus").Text = "正在查询模型列表（不调用推理）...";
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                {
                    var ids = await Vision.FetchModelsAsync(endpoint, key, cts.Token);
                    if (closing || stage != Stage.Settings || endpoint != Box("Url").Text.Trim() ||
                        key != Secret("Key").Password.Trim() || model != Box("Model").Text.Trim()) return;
                    Label("QuickStatus").Text = ids.Contains(model) ?
                        "视觉服务已返回所选模型；实时通话、图像理解与麦克风还需实际试用。" :
                        "成功连接模型列表，但未列出这个模型；检查地域或模型权限，不能确认可用。";
                }
            }
            catch (Exception)
            {
                if (!closing && stage == Stage.Settings)
                    Label("QuickStatus").Text = "模型列表查询未成功，请检查地域、Key 和网络。没有启动通话或发送截图。";
            }
            finally { if (!closing) Btn("CheckQuickConnection").IsEnabled = true; }
        }

        void CopyFastToLiveKey()
        {
            try
            {
                string fastUrl = Box("Url").Text.Trim();
                string liveUrl = Box("LiveUrl").Text.Trim();
                if (fastUrl.Length == 0 || liveUrl.Length == 0)
                {
                    Label("SettingsError").Foreground = new SolidColorBrush(Color.FromRgb(176, 42, 49));
                    Label("SettingsError").Text = "请先填写快脑服务地址和实时服务地址。";
                    Visible("SettingsError", true);
                    return;
                }
                bool openAI = Get<RadioButton>("OpenAI").IsChecked == true;
                string liveModel = Box("LiveModel").Text.Trim();
                Uri fast = Vision.Endpoint(fastUrl);
                Uri live = RealtimeProtocol.UsesDashScopeWebSocket(liveUrl, openAI)
                    ? RealtimeProtocol.WebSocketEndpoint(liveUrl, liveModel)
                    : RealtimeProtocol.Endpoint(liveUrl, liveModel, openAI);
                if (!String.Equals(fast.GetLeftPart(UriPartial.Authority), live.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                {
                    Label("SettingsError").Foreground = new SolidColorBrush(Color.FromRgb(176, 42, 49));
                    Label("SettingsError").Text = "快脑与实时服务不是同一地址，未复用 Key；请手动填写实时 Key。";
                    Visible("SettingsError", true);
                    return;
                }
                string key = Secret("Key").Password;
                if (key.Length == 0)
                {
                    Label("SettingsError").Foreground = new SolidColorBrush(Color.FromRgb(176, 42, 49));
                    Label("SettingsError").Text = "快脑 API Key 为空，未复用。";
                    Visible("SettingsError", true);
                    return;
                }
                Secret("LiveKey").Password = key;
                Label("SettingsError").Foreground = (Brush)View.FindResource("Quiet");
                Label("SettingsError").Text = "已填入快脑 Key，保存后生效。";
                Visible("SettingsError", true);
            }
            catch (Exception ex)
            {
                Label("SettingsError").Foreground = new SolidColorBrush(Color.FromRgb(176, 42, 49));
                Label("SettingsError").Text = ex is ArgumentException || ex is InvalidOperationException
                    ? ex.Message : "无法复用 Key，请检查服务地址。";
                Visible("SettingsError", true);
            }
        }

        // Same rule as macOS v0.6.0 + b8620da: the realtime channel is only reduced
        // when a genuinely distinct, vision-capable grounding model exists (DeepSeek V4+
        // classifies as multimodal vision; deepseek-v2/v3/r1/chat/coder stay text-only).
        internal static bool HasDedicatedGroundingVision(Preferences p)
        {
            if (p == null || !p.GroundingReady()) return false;
            if (!Vision.IsVisionCapableModel(p.GroundingModel)) return false;
            try
            {
                string main = Vision.Endpoint(p.Url).GetLeftPart(UriPartial.Authority);
                string grounding = Vision.Endpoint(p.GroundingUrl).GetLeftPart(UriPartial.Authority);
                bool sameModel = String.Equals((p.Model ?? "").Trim(), (p.GroundingModel ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
                bool sameEndpoint = String.Equals(main, grounding, StringComparison.OrdinalIgnoreCase);
                return !(sameModel && sameEndpoint);
            }
            catch (Exception) { return p.GroundingReady(); }
        }

        void ClearSettingSecrets()
        {
            simpleDraft = null;
            Secret("QuickKey").Clear();
            Secret("Key").Clear();
            Secret("VoiceKey").Clear();
            Secret("LiveKey").Clear();
            Secret("DirectorKey").Clear();
            Secret("GroundingKey").Clear();
        }

        internal void Configure() { Configure(null); }

        internal void Configure(string tab)
        {
            CancelListenSpeaker();
            if (LiveActive) EndLive("", false);
            if (stage == Stage.AutoRun) StopAutoTask("");
            launcherOpen = false;
            Visible("LauncherBar", false);

            Render(Stage.Settings);
            if (View.IsVisible) View.Activate();
            if (tab == null) ShowSimpleSettings(prefs, false);
            else ShowServiceSettings(prefs, tab);
        }

        void ShowServiceSettings(Preferences source, string tab)
        {
            SetSettingsPage(false);
            loadingSettings = true;
            try
            {
                var profileNames = source.AllProfileNames();
                var combo = Get<ComboBox>("ProfileSelect");
                combo.ItemsSource = profileNames;
                combo.SelectedItem = source.EffectiveProfileName();
                Box("ProfileName").Text = source.EffectiveProfileName();
                Visible("VisionModelsList", false);
                Visible("DirectorModelsList", false);

                Box("Url").Text = source.Url;
                Box("Model").Text = source.Model;
                Secret("Key").Password = source.Key;
                Get<ComboBox>("CoordSpace").SelectedIndex = source.CoordinateSpace == CoordinateSpace.ImagePixels ? 1 : 0;
                Box("CustomInstructions").Text = source.CustomInstructions;

                Box("VoiceUrl").Text = source.VoiceUrl;
                Box("VoiceModel").Text = source.VoiceModel;
                Secret("VoiceKey").Password = source.VoiceKey;
                Get<CheckBox>("Cloud").IsChecked = source.VoiceUrl.Length != 0;

                Get<RadioButton>("OpenAI").IsChecked = source.LiveOpenAI;
                Get<RadioButton>("Qwen").IsChecked = !source.LiveOpenAI;
                Label("LiveExample").Text = source.LiveOpenAI ? RealtimeProtocol.OpenAIExample : RealtimeProtocol.DashScopeExample;
                Box("LiveUrl").Text = source.LiveUrl;
                Box("LiveModel").Text = source.LiveModel;
                Box("LiveVoice").Text = source.LiveVoice;
                Secret("LiveKey").Password = source.LiveKey;
                Get<CheckBox>("IndependentAsr").IsChecked = source.IndependentAsr;
                Get<ComboBox>("LivePause").SelectedIndex = Array.IndexOf(StreamingAsr.Pauses, StreamingAsr.Silence(source.LiveSilenceMs));
                UpdateAsrOption();
                Get<CheckBox>("LiveScreen").IsChecked = source.LiveScreen;
                Get<CheckBox>("SpeakReplies").IsChecked = source.SpeakReplies;
                Get<CheckBox>("GuideMode").IsChecked = source.GuideMode;
                Get<ComboBox>("ActionSpeed").SelectedIndex = (int)source.ActionSpeed;
                Get<ComboBox>("VoiceSensitivity").SelectedIndex = source.VoiceprintSensitivity == 1 ? 1 : 0;

                Get<CheckBox>("DualEnabled").IsChecked = source.DualEnabled;
                Box("DirectorUrl").Text = source.DirectorUrl;
                Box("DirectorModel").Text = source.DirectorModel;
                Secret("DirectorKey").Password = source.DirectorKey;
                Get<ComboBox>("DirectorThinking").SelectedIndex = (int)source.DirectorThinking;
                Box("GroundingUrl").Text = source.GroundingUrl;
                Box("GroundingModel").Text = source.GroundingModel;
                Secret("GroundingKey").Password = source.GroundingKey;
                Get<ComboBox>("GroundingCoordSpace").SelectedIndex = source.GroundingCoordinateSpace == CoordinateSpace.ImagePixels ? 1 : 0;
                UpdateFastModelSummary();

                Get<CheckBox>("LongTermMemoryEnabled").IsChecked = source.LongTermMemoryEnabled;
                Box("CostInputRate").Text = FormatMoneyInput(source.CostInputPerMillion);
                Box("CostOutputRate").Text = FormatMoneyInput(source.CostOutputPerMillion);
                Box("CostDailyLimit").Text = FormatMoneyInput(source.CostDailyLimit);
                Box("CostTotalLimit").Text = FormatMoneyInput(source.CostTotalLimit);
                Box("LiveCostRate").Text = FormatMoneyInput(source.LiveEstimatedPerMinute);
                Box("LiveBudget").Text = FormatMoneyInput(source.LiveBudgetPerSession);
                Box("LiveMaxMinutes").Text = FormatMoneyInput(source.LiveMaxMinutes);
                Label("QuickStatus").Text = "";
                RefreshMemoryUi();

                Visible("SettingsError", false);
                Label("SettingsError").Foreground = new SolidColorBrush(Color.FromRgb(176, 42, 49));
                string language = Voice.LocalLanguage;
                Label("Language").Text = language == null ? "可点击右侧「一键用百炼识别」配置 qwen3-asr-flash。" :
                    "此处仅用于听外放和单句听写。麦克风识别请在「实时通话」设置。";

                Get<RadioButton>(tab).IsChecked = true;
                SelectSettingsTab(tab);
            }
            finally { loadingSettings = false; }

            if (tab == "LiveTab") Box("LiveUrl").Focus();
            else if (tab == "BrainTab") Box("DirectorUrl").Focus();
            else if (tab == "MemoryTab") Get<CheckBox>("LongTermMemoryEnabled").Focus();
            else Box("Url").Focus();
        }

        void CloseSettings()
        {
            ClearSettingSecrets();
            Render(Stage.Hud);
        }

        Preferences ReadServiceSettings()
        {
            var draft = new Preferences {
                ProfileName = Box("ProfileName").Text.Trim(),
                Url = Box("Url").Text.Trim(),
                Model = Box("Model").Text.Trim(),
                Key = Secret("Key").Password.Trim(),
                CoordinateSpace = Get<ComboBox>("CoordSpace").SelectedIndex == 1 ? CoordinateSpace.ImagePixels : CoordinateSpace.Norm1000,
                GroundingUrl = Box("GroundingUrl").Text.Trim(),
                GroundingModel = Box("GroundingModel").Text.Trim(),
                GroundingKey = Secret("GroundingKey").Password.Trim(),
                GroundingCoordinateSpace = Get<ComboBox>("GroundingCoordSpace").SelectedIndex == 1 ? CoordinateSpace.ImagePixels : CoordinateSpace.Norm1000,
                LiveOpenAI = Get<RadioButton>("OpenAI").IsChecked == true,
                LiveUrl = Box("LiveUrl").Text.Trim(),
                LiveModel = Box("LiveModel").Text.Trim(),
                LiveVoice = Box("LiveVoice").Text.Trim(),
                LiveKey = Secret("LiveKey").Password.Trim(),
                IndependentAsr = Get<CheckBox>("IndependentAsr").IsChecked == true,
                LiveSilenceMs = StreamingAsr.Pauses[Get<ComboBox>("LivePause").SelectedIndex],
                LiveScreen = Get<CheckBox>("LiveScreen").IsChecked == true,
                SpeakReplies = Get<CheckBox>("SpeakReplies").IsChecked == true,
                GuideMode = Get<CheckBox>("GuideMode").IsChecked == true,
                ActionSpeed = (ActionSpeed)Get<ComboBox>("ActionSpeed").SelectedIndex,
                VoiceprintSensitivity = Get<ComboBox>("VoiceSensitivity").SelectedIndex == 1 ? 1 : 0,
                DualEnabled = Get<CheckBox>("DualEnabled").IsChecked == true,
                DirectorUrl = Box("DirectorUrl").Text.Trim(),
                DirectorModel = Box("DirectorModel").Text.Trim(),
                DirectorKey = Secret("DirectorKey").Password.Trim(),
                DirectorThinking = (ThinkingLevel)Math.Max(0, Math.Min(3, Get<ComboBox>("DirectorThinking").SelectedIndex)),
                LongTermMemoryEnabled = Get<CheckBox>("LongTermMemoryEnabled").IsChecked == true,
                CustomInstructions = Box("CustomInstructions").Text.Trim(),
                CostInputPerMillion = ParseMoneyInput(Box("CostInputRate").Text, "输入单价"),
                CostOutputPerMillion = ParseMoneyInput(Box("CostOutputRate").Text, "输出单价"),
                CostDailyLimit = ParseMoneyInput(Box("CostDailyLimit").Text, "每日预算"),
                CostTotalLimit = ParseMoneyInput(Box("CostTotalLimit").Text, "总预算"),
                LiveEstimatedPerMinute = ParseMoneyInput(Box("LiveCostRate").Text, "实时综合每分钟估算单价"),
                LiveBudgetPerSession = ParseMoneyInput(Box("LiveBudget").Text, "实时单次估算预算"),
                LiveMaxMinutes = ParseMoneyInput(Box("LiveMaxMinutes").Text, "最长通话分钟数"),
                SecondLookEnabled = prefs.SecondLookEnabled,
                SchemaVersion = 3,
                LiveConsentScope = prefs.LiveConsentScope,
                OtherProfiles = prefs.OtherProfiles == null ? new List<ModelProfile>() : new List<ModelProfile>(prefs.OtherProfiles)
            };
            bool cloud = Get<CheckBox>("Cloud").IsChecked == true;
            if (cloud)
            {
                draft.VoiceUrl = Box("VoiceUrl").Text.Trim();
                draft.VoiceModel = Box("VoiceModel").Text.Trim();
                draft.VoiceKey = Secret("VoiceKey").Password.Trim();
                if (draft.VoiceUrl.Length == 0) throw new ArgumentException("请填写语音服务地址。");
            }
            return draft;
        }

        void Save()
        {
            if (closing || stage != Stage.Settings) return;
            try
            {
                var draft = simpleDraft != null ? ReadSimpleSettings(true) : ReadServiceSettings();
                if (!draft.SameLiveConsentConfiguration(prefs)) draft.LiveConsentScope = "";
                draft.OtherProfiles.RemoveAll(p => String.Equals(p.Name, draft.EffectiveProfileName(), StringComparison.OrdinalIgnoreCase));
                draft.Save(settingsFile);
                prefs = draft;
                ApplyGlobalPreferences();
                DisposeBrain();
                RebuildTrayProfiles();
                ClearSettingSecrets();
                Render(Stage.Hud);
                ShowBubble("已保存方案：" + prefs.EffectiveProfileName(), false);
            }
            catch (Exception e)
            {
                SettingsProblem(e is ArgumentException ? e.Message : "无法保存设置，请检查本地存储权限。");
            }
        }

        public void Dispose()
        {
            closing = true;
            InputHook.TakeoverTriggered -= OnHardwareTakeover;
            ClearSettingSecrets();
            UnhookSystemEvents();
            CancelOwnerSetup();
            CancelListenSpeaker();
            EndLive("", false);
            mediaTimer.Stop();
            liveFrameTimer.Stop();
            audioGuard.Dispose();
            CancelPending();
            ClearSummaryCard();
            Desktop.ArmTakeover(false);
            Desktop.RestoreBorrowedPointer();
            Desktop.StopInputHook();
            DisposeBrain();
            timeline.Dispose();
            if (keys != null) keys.Dispose();
            if (tray != null)
            {
                tray.Visible = false;
                tray.ContextMenuStrip.Dispose();
                tray.Icon.Dispose();
                tray.Dispose();
            }
        }
    }
}
