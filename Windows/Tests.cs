using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoePilot.Windows
{
    internal static class Tests
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // Unit and panel tests exercise the real Vision client through local
            // loopback servers. Never let synthetic test usage reach the user's
            // real cost ledger.
            string testCostPath = Path.Combine(Path.GetTempPath(), "koepilot-test-costs-" + Guid.NewGuid().ToString("N") + ".jsonl");
            CostLedger.Current = new CostLedger(testCostPath);
            AppDomain.CurrentDomain.ProcessExit += delegate {
                try { if (File.Exists(testCostPath)) File.Delete(testCostPath); } catch (Exception) { }
            };
            if (args.Length > 0 && args[0] == "--fixture-test") return FixtureTests.Run(args);
            if (args.Length == 1 && args[0] == "--browser-test") return BrowserFixtureTests.Run();
            if (args.Length == 1 && args[0] == "--player-test") return PlayerFixtureTests.Run();
            if (args.Length == 1 && args[0] == "--panel-test") return PanelTests.Run();
            if (args.Length == 1 && args[0] == "--settings-test")
            {
                var ui = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                try { SimpleSettingsTests.Run(); return 0; }
                catch (Exception error) { Console.Error.WriteLine(error); return 1; }
                finally { ui.Shutdown(); }
            }
            if (args.Length == 1 && args[0] == "--horizon-test") return LongHorizonTests.RunLoop();
            if (args.Length == 1 && args[0] == "--goal-start-test") return GoalStartTests.Run();
            if (args.Length == 1 && args[0] == "--goal-complex-test") return GoalStartTests.Run(complex:true);
            if (args.Length == 1 && args[0] == "--goal-window-test") return GoalStartTests.Run(true);
            if (args.Length == 1 && args[0] == "--steer-test") return VoiceSteerTests.Run(null);
            if (args.Length == 2 && args[0] == "--notepad-steer-test") return VoiceSteerTests.Run(args[1]);
            if (args.Length >= 1 && (args[0] == "--notepad-horizon-test" || args[0] == "--skydive-test"))
            {
                ActionSpeed speed = ActionSpeed.Balanced;
                if (args.Length > 2 || args.Length == 2 && (!Enum.TryParse(args[1], true, out speed) ||
                    !Enum.IsDefined(typeof(ActionSpeed), speed))) return 2;
                return args[0] == "--skydive-test" ? SkydiveTests.RunEndToEnd(speed) : LongHorizonTests.RunLoop(true, speed);
            }
            if (args.Length == 1 && args[0] == "--rtc-test") return RealtimeTests.RunLoopback();
            if (args.Length == 1 && args[0] == "--notepad-batch-test") return SkydiveTests.RunNotepadBatch();
            if (args.Length == 2 && args[0] == "--guide-fixture") return GuideFixtureTests.Run(args[1]);
            if (args.Length == 1 && args[0] == "--wgc-probe") return WgcProbeTests.Run();
            if (args.Length == 1 && args[0] == "--pointer-probe") return PointerLeaseTests.RunProbe();
            if (args.Length >= 1 && (args[0] == "--perf-bench" || args[0] == "--perf-bench-live"))
            {
                ActionSpeed benchSpeed = ActionSpeed.Balanced;
                if (args.Length >= 2 && (!Enum.TryParse(args[1], true, out benchSpeed) || !Enum.IsDefined(typeof(ActionSpeed), benchSpeed))) return 2;
                return args[0] == "--perf-bench-live" ? PerfBenchTests.RunLive(benchSpeed) : PerfBenchTests.RunOffline(benchSpeed);
            }
            try
            {
                if (args.Length==2 && args[0]=="--speaker-test") { VoiceprintTests.Evaluate(args[1]); return 0; }
                VoiceprintTests.Run();
                PlaybackTests.Run();
                if (args.Length == 1 && args[0] == "--media-probe") return PlaybackTests.Probe();
                CoreTests.Run();
                VisionTests.Run();
                ThinkingPolicyTests.Run();
                ChatStreamTests.Run();
                LongHorizonTests.RunUnit();
                CostLedgerTests.Run();
                LiveTelemetryTests.Run();
                LiveHealthTests.Run();
                Console.WriteLine("Vision: local HTTP + validation passed");
                VoiceTests.Run();
                Console.WriteLine("Voice: ASR configuration + WAV + cancellation passed");
                ScreenFeedbackTests.Run();
                TypedFeedbackTests.Run();
                InputRecheckTests.Run();
                PointerLeaseTests.Run();
                LookCloserTests.Run();
                SearchGuardTests.Run();
                DesktopTests.Run();
                Console.WriteLine("Desktop: guard, mapping, similarity + action checks passed");
                DualBrainTests.Run();
                Console.WriteLine("DualBrain: routing, background plan, stage advance, replan + guards passed");
                RealtimeTests.Run();
                StreamingAsrTests.Run();
                Console.WriteLine("Realtime: endpoints, SDP exchange, event parsing + LiveSession barge-in passed");
                Protection();
                Console.WriteLine("Preferences + policy passed");
                Check(SkydiveVoice.IsStopCommand("停下！"), "voice stop zh");
                Check(SkydiveVoice.IsStopCommand("stop"), "voice stop en");
                int scrollDelta;
                Check(SkydiveVoice.TryDirectScroll("往下滑一点", out scrollDelta) && scrollDelta == -3, "voice scroll down");
                Check(SkydiveVoice.TryDirectScroll("向上滚动", out scrollDelta) && scrollDelta == 5, "voice scroll up");
                Check(SkydiveVoice.TryDirectScroll("向上滑一下",out scrollDelta) && scrollDelta==5, "scroll up once");
                Check(!SkydiveVoice.TryDirectScroll("往下滑然后点第二个",out scrollDelta) &&
                    !SkydiveVoice.TryDirectScroll("往下翻三页",out scrollDelta) &&
                    !SkydiveVoice.TryDirectScroll("往下滑可以吗",out scrollDelta), "preserve compound commands");
                Check(SkydiveVoice.ShouldAutoExecute("帮我打开浏览器搜索天气"), "voice auto action");
                Check(!SkydiveVoice.ShouldAutoExecute("好的谢谢"), "voice ignore filler");
                Check(!SkydiveVoice.ShouldAutoExecute("停下"), "voice ignore stop");
                Check(PanelController.IsListenSpeakerCommand("听外放") &&
                    PanelController.IsListenSpeakerCommand("帮我听一下电脑外放吧") &&
                    PanelController.IsListenSpeakerCommand("听电脑声音") &&
                    PanelController.IsListenSpeakerCommand("小助手，听一下电脑的声音。") &&
                    PanelController.IsListenSpeakerCommand("帮我听听电脑里播放的声音") &&
                    PanelController.IsListenSpeakerCommand("听系统声音") &&
                    PanelController.IsListenSpeakerCommand("听一听 电脑里 在放的 声音") &&
                    !PanelController.IsListenSpeakerCommand("我叫你听电脑声音你才能听") &&
                    !PanelController.IsListenSpeakerCommand("你在听电脑声音吗？") &&
                    !PanelController.IsListenSpeakerCommand("听电脑声音然后打开 B 站") &&
                    !PanelController.IsListenSpeakerCommand("输入听电脑声音") &&
                    !PanelController.IsListenSpeakerCommand("别听电脑声音") &&
                    !PanelController.IsListenSpeakerCommand("不要听外放") &&
                    !PanelController.IsListenSpeakerCommand("打开抖音"), "listen speaker command detection");
                bool guideOn;
                Check(PanelController.TryParseGuideToggle("只标不点", out guideOn) && guideOn &&
                    PanelController.TryParseGuideToggle("进入引导模式", out guideOn) && guideOn &&
                    PanelController.TryParseGuideToggle("退出引导", out guideOn) && !guideOn &&
                    PanelController.TryParseGuideToggle("不要只标不点", out guideOn) && !guideOn &&
                    !PanelController.TryParseGuideToggle("帮我查一下安装引导教程", out guideOn) &&
                    !PanelController.TryParseGuideToggle("打开设置", out guideOn), "guide mode command detection");
                Check(Utterance.Refusal("没叫你搜这个") && Utterance.Refusal("我没叫你搜这个") &&
                    Utterance.Refusal("我没有让你搜这个") && Utterance.Refusal("谁让你搜的") &&
                    Utterance.Refusal("你点错了") && Utterance.Refusal("不是这个") &&
                    !Utterance.Refusal("死亡笔记") && !Utterance.Refusal("你把这个错别字改一下") &&
                    !SkydiveVoice.ShouldAutoExecute("没叫你搜这个", false) &&
                    !SkydiveVoice.ShouldAutoExecute("你点错了", false),
                    "assistant correction must not become a search term");
                Check(DualBrain.RequiresPlan("找一找26年的热血番") && AgentIntent.Delegate("找一找26年的热血番") &&
                    DualBrain.RequiresPlan("推荐几部2026年的动画") &&
                    !DualBrain.RequiresPlan("快进到第十分钟"),
                    "find/recommend outcome goals must use the planner instead of typing the literal phrase");
                Check(PanelController.HasDedicatedGroundingVision(new Preferences {
                        Url = "https://example.org/v1", Model = "fast", GroundingUrl = "https://example.org/v1", GroundingModel = "ground"
                    }) &&
                    !PanelController.HasDedicatedGroundingVision(new Preferences {
                        Url = "https://example.org/v1", Model = "fast", GroundingUrl = "https://example.org/v1", GroundingModel = "fast"
                    }) &&
                    !PanelController.HasDedicatedGroundingVision(new Preferences {
                        Url = "https://example.org/v1", Model = "fast"
                    }),
                    "router-only mode requires a distinct dedicated grounding vision model");
                Check(LiveSpeechContinuity.IsVisualVerificationQuestion("报错写了什么？") &&
                    LiveSpeechContinuity.IsVisualVerificationQuestion("左边那个对吗？") &&
                    LiveSpeechContinuity.IsVisualVerificationQuestion("导出到多少了？") &&
                    LiveSpeechContinuity.IsVisualVerificationQuestion("现在是第几集？") &&
                    !LiveSpeechContinuity.IsVisualVerificationQuestion("你能帮我打开云画吗？") &&
                    !LiveSpeechContinuity.IsVisualVerificationQuestion("没叫你搜这个") &&
                    LiveSpeechContinuity.Route("报错写了什么？") == LiveSpeechRoute.Normal &&
                    LiveSpeechContinuity.Route("打开设置") == LiveSpeechRoute.Enqueue &&
                    LiveSpeechContinuity.Route("今天天气怎么样？") == LiveSpeechRoute.Aside &&
                    LiveSpeechContinuity.Route("停止") == LiveSpeechRoute.Normal,
                    "live speech continuity: verification questions vs instructions vs aside");
                var goalChecklist = new GoalChecklist();
                var doneAll = new AgentAction {
                    Kind = "done", Completion = "verified",
                    Outcomes = new[] { "找两门课程", "整理到记事本" },
                    Proofs = new[] { "两条课程名称可见", "记事本显示整理内容" }
                };
                Check(goalChecklist.Check(doneAll) == null && doneAll.Evidence.Contains("记事本"), "goal checklist complete");
                Check(goalChecklist.Check(new AgentAction {
                    Kind = "done", Outcomes = new[] { "只找一门课" }, Proofs = new[] { "一条可见" }
                }) != null, "goal checklist pinned outcomes");
                Check(goalChecklist.Check(new AgentAction {
                    Kind = "done", Proofs = new[] { "只有一条证据" }
                }) != null, "goal checklist requires one proof per outcome");
                Check(goalChecklist.Check(new AgentAction {
                    Kind = "done", Proofs = new[] { "相同证据", "相同证据" }
                }) != null, "goal checklist rejects duplicate proofs");
                Check(goalChecklist.Check(new AgentAction {
                    Kind = "done", Remaining = "还没写记事本", Proofs = new[] { "两条可见", "记事本可见" }
                }) != null, "goal checklist rejects remaining work");
                var completion = new CompletionTracker();
                Check(completion.Assess(new AgentAction {
                    Kind = "done", Outcomes = new[] { "A", "B" }, Proofs = new[] { "proofA", "proofB" }
                }, true).Kind == CompletionVerdictKind.Accept, "completion tracker uses goal checklist proofs");

                var resampler = new LoopbackAudio.MonoResampler(48000, 16000, 16000);
                var stereo48 = new float[48000 * 2];
                for (int i = 0; i < 48000; i++)
                {
                    float s = (float)(0.5 * Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0));
                    stereo48[i * 2] = s;
                    stereo48[i * 2 + 1] = s;
                }
                resampler.PushFloatStereoInterleaved(stereo48, 2);
                Check(resampler.Count == 16000, "loopback 48k->16k resampler count");
                byte[] loopWav = LoopbackAudio.BuildWav(resampler.ToPcmBytes());
                Check(loopWav.Length == 44 + 32000 &&
                    Encoding.ASCII.GetString(loopWav, 0, 4) == "RIFF" &&
                    Encoding.ASCII.GetString(loopWav, 8, 4) == "WAVE", "loopback WAV header");
                Console.WriteLine("Skydive voice routing + LoopbackAudio resampler passed");
                SkydiveTests.RunUnit();
                Console.WriteLine("Skydive AppCatalog + tolerant Vision + open_url passed");
                ParityTests.Run();
                MacParityV065Tests.Run();
                AutonomousReasoningTests.Run();

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                SimpleSettingsTests.Run();
                using (var controller = new PanelController())
                {
                    var view = controller.View;
                    Check(view.FindName("HudCapsule") != null && view.FindName("LiveToggle") != null, "Skydive HUD capsule missing");
                    Check(view.FindName("ListenSpeaker") != null && view.FindName("SpeakReplies") != null, "ListenSpeaker or SpeakReplies missing");
                    Check(view.FindName("LauncherBar") != null && view.FindName("ReplyBubble") != null, "LauncherBar or ReplyBubble missing");
                    Check(view.FindName("PttMode") != null && view.FindName("HudBanner") != null, "PttMode or HudBanner missing");
                    Check(((StackPanel)view.FindName("HudRoot")).Visibility == Visibility.Visible, "HudRoot should be visible by default");
                    Check(((Border)view.FindName("SettingsRoot")).Visibility == Visibility.Collapsed, "SettingsRoot should be collapsed by default");
                    bool render = args.Length == 1 && args[0] == "--render";
                    Render(view, render ? "HudIdle" : null);

                    // Toggle compact Skydive launcher pill
                    ((Button)view.FindName("CapsuleBody")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(((Border)view.FindName("LauncherBar")).Visibility == Visibility.Visible, "LauncherBar did not expand");
                    ((TextBlock)view.FindName("ReplyText")).Text = "好，正在帮你把当前网页切到全屏并继续播放第 12 集。";
                    ((Border)view.FindName("ReplyBubble")).Visibility = Visibility.Visible;
                    Render(view, render ? "HudActive" : null);
                    ((Button)view.FindName("CloseLauncher")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(((Border)view.FindName("LauncherBar")).Visibility == Visibility.Collapsed, "LauncherBar did not collapse");

                    // A single key is enough. Full service settings stay reachable.
                    controller.Configure();
                    Render(view, render ? "SettingsSimple" : null);
                    ((Button)view.FindName("Advanced")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Render(view, render ? "SettingsModels" : null);
                    ((Button)view.FindName("MoreSettings")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(view.FindName("EnrollOwner") is Button && view.FindName("ClearOwner") is Button &&
                        !String.IsNullOrWhiteSpace(((TextBlock)view.FindName("OwnerState")).Text), "voiceprint management UI");
                    Check(((Border)view.FindName("SettingsRoot")).Visibility == Visibility.Visible, "SettingsRoot hidden");
                    Check(((StackPanel)view.FindName("LivePage")).Visibility == Visibility.Visible, "LivePage should open in detailed settings");
                    Check(((CheckBox)view.FindName("LiveScreen")).IsChecked == false, "LiveScreen should default to false");
                    Check(((CheckBox)view.FindName("SpeakReplies")).IsChecked == false, "SpeakReplies should default to false (text-only replies)");
                    Check(((CheckBox)view.FindName("GuideMode")).IsChecked == false, "GuideMode should default to false");
                    Check(view.FindName("VoiceSensitivity") is ComboBox, "voiceprint sensitivity control missing");
                    var pace = view.FindName("ActionSpeed") as ComboBox;
                    Check(pace != null && pace.Items.Count == 3, "missing three action speeds");
                    Check(view.FindName("CopyFastToLive") is Button, "live key reuse button missing");
                    Check(view.FindName("QuickKey") is PasswordBox && view.FindName("CheckQuickConnection") is Button &&
                        view.FindName("LiveBudget") is TextBox && view.FindName("LiveMaxMinutes") is TextBox, "live onboarding and budget controls missing");
                    Check(view.FindName("HistoryList") is ListBox && view.FindName("ClearHistory") is Button,
                        "Run history workbench controls are missing");
                    Check(view.FindName("CoordSpace") is ComboBox && view.FindName("GroundingCoordSpace") is ComboBox,
                        "CoordinateSpace pickers are missing");

                    var liveSecret = (PasswordBox)view.FindName("LiveKey");
                    liveSecret.Password = "live-secret";
                    ((TextBox)view.FindName("LiveUrl")).Text = "https://dashscope.aliyuncs.com";
                    Check(liveSecret.Password == "", "LiveUrl change kept secret.");
                    liveSecret.Password = "live-secret";
                    ((RadioButton)view.FindName("OpenAI")).IsChecked = true;
                    Check(liveSecret.Password == "", "Provider change kept secret.");
                    Check(((TextBlock)view.FindName("LiveExample")).Text.Contains("openai.com"), "OpenAI example missing");
                    Render(view, render ? "SettingsLive" : null);

                    // Vision tab + CopyFastToVoice + secret wiping on URL change
                    ((RadioButton)view.FindName("VisionTab")).IsChecked = true;
                    Check(((StackPanel)view.FindName("VisionPage")).Visibility == Visibility.Visible, "VisionPage hidden");
                    ((CheckBox)view.FindName("Cloud")).IsChecked = true;
                    var secret = (PasswordBox)view.FindName("Key");
                    secret.Password = "fake-test-value";
                    ((TextBox)view.FindName("Url")).Text = "http://localhost:8000/v1";
                    Check(secret.Password == "", "URL change kept a secret.");
                    ((TextBox)view.FindName("Model")).Text = "fast-vision";
                    secret.Password = "fast-key";
                    ((Button)view.FindName("CopyFastToVoice")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(((TextBox)view.FindName("VoiceModel")).Text == "qwen3-asr-flash" &&
                        ((PasswordBox)view.FindName("VoiceKey")).Password == "fast-key", "CopyFastToVoice failed");
                    Render(view, render ? "Settings" : null);

                    // Brain tab + CopyFast + secret wiping on DirectorUrl change
                    ((RadioButton)view.FindName("BrainTab")).IsChecked = true;
                    Check(((StackPanel)view.FindName("BrainPage")).Visibility == Visibility.Visible, "BrainPage hidden");
                    var dirThink = view.FindName("DirectorThinking") as ComboBox;
                    Check(dirThink != null && dirThink.Items.Count == 4 && dirThink.SelectedIndex == (int)ThinkingLevel.Medium,
                        "DirectorThinking picker missing or wrong default");
                    ((Button)view.FindName("CopyFast")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(((TextBox)view.FindName("DirectorUrl")).Text == "http://localhost:8000/v1", "CopyFast URL failed");
                    Check(((TextBox)view.FindName("DirectorModel")).Text == "fast-vision", "CopyFast model failed");
                    Check(((PasswordBox)view.FindName("DirectorKey")).Password == "fast-key", "CopyFast key failed");
                    ((TextBox)view.FindName("DirectorUrl")).Text = "https://example.org/v1";
                    Check(((PasswordBox)view.FindName("DirectorKey")).Password == "", "DirectorUrl change kept secret.");
                    Render(view, render ? "SettingsBrain" : null);

                    // Memory tab & profile selector
                    ((RadioButton)view.FindName("MemoryTab")).IsChecked = true;
                    Check(((StackPanel)view.FindName("MemoryPage")).Visibility == Visibility.Visible, "MemoryPage hidden");
                    Check(view.FindName("ProfileSelect") != null, "ProfileSelect missing");
                    Check(view.FindName("CustomInstructions") is TextBox &&
                        view.FindName("CostSummary") is TextBlock &&
                        view.FindName("CostInputRate") is TextBox &&
                        view.FindName("CostOutputRate") is TextBox &&
                        view.FindName("CostDailyLimit") is TextBox &&
                        view.FindName("CostTotalLimit") is TextBox &&
                        view.FindName("ClearCosts") is Button,
                        "custom prompt or cost ledger controls missing");
                    Render(view, render ? "SettingsMemory" : null);

                    // Close settings -> collapses back to compact Skydive HUD capsule & clears secrets
                    ((Button)view.FindName("Back")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(((StackPanel)view.FindName("HudRoot")).Visibility == Visibility.Visible &&
                        ((Border)view.FindName("SettingsRoot")).Visibility == Visibility.Collapsed, "Back did not restore HUD");
                    Check(liveSecret.Password == "" && ((PasswordBox)view.FindName("DirectorKey")).Password == "" &&
                        ((PasswordBox)view.FindName("GroundingKey")).Password == "", "Back left secrets");
                    controller.SuspendForSystem("unit_test");
                    Check(((TextBlock)view.FindName("ReplyText")).Text.Contains("系统锁定或休眠"),
                        "system lock/sleep guard must stop voice and tasks visibly");
                    Console.WriteLine("WPF Skydive capsule HUD + settings (Live, Vision, DualBrain, Memory & Profiles) passed");
                }
                app.Shutdown();
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }

        static void Check(bool pass, string fail)
        {
            if (!pass) throw new Exception(fail);
        }

        static void Reject(Action action, string name)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            throw new Exception("Preferences accepted invalid config: " + name);
        }

        static void Protection()
        {
            string f = Path.Combine(Path.GetTempPath(), "koepilot-" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                var demo = new Preferences {
                    Url = "https://example.org/v1", Model = "test-vision", Key = "fake-vision-secret",
                    DualEnabled = true, DirectorUrl = "https://example.org/v1", DirectorModel = "test-director", DirectorKey = "fake-director-secret",
                    LiveUrl = "https://dashscope.aliyuncs.com", LiveModel = "qwen3-omni", LiveKey = "fake-live-secret", LiveVoice = "Cherry",
                    LiveOpenAI = false, LiveScreen = true
                };
                demo.Save(f);
                string raw = Encoding.UTF8.GetString(File.ReadAllBytes(f));
                Check(!raw.Contains(demo.Key) && !raw.Contains(demo.DirectorKey) && !raw.Contains(demo.LiveKey), "Plaintext secret");
                var loaded = Preferences.Read(f);
                Check(loaded.Key == demo.Key && loaded.DirectorKey == demo.DirectorKey &&
                    loaded.LiveKey == demo.LiveKey && loaded.DualEnabled && loaded.LiveScreen &&
                    loaded.LiveVoice == "Cherry", "DPAPI roundtrip v0.2");
                demo.Key = "";
                demo.DirectorKey = "";
                demo.Save(f);
                Check(Preferences.Read(f).Key == "" && Preferences.Read(f).DirectorKey == "", "Keys not cleared");

                // Legacy settings preserve the sharing choice and discard host-only consent.
                var legacy = new Preferences {
                    Url = "https://example.org/v1", Model = "m", Key = "k",
                    LiveUrl = "https://dashscope.aliyuncs.com", LiveModel = "qwen3-omni", LiveKey = "lk",
                    LiveScreen = false, SchemaVersion = 0, LiveConsentHost = "https://dashscope.aliyuncs.com"
                };
                legacy.Save(f);
                var migrated = Preferences.Read(f);
                Check(migrated.SchemaVersion == 3 && !migrated.LiveScreen && migrated.LiveConsentHost == "" && migrated.LiveConsentScope == "",
                    "legacy migration must not enable screen sharing or reuse host-only consent");
                migrated.LiveScreen = false;
                migrated.Save(f);
                Check(!Preferences.Read(f).LiveScreen, "explicit LiveScreen=false preserved");
                Check(!new Preferences().LiveScreen, "fresh profile defaults to audio only");
                var endpoint = RealtimeProtocol.WebSocketEndpoint(migrated.LiveUrl, migrated.LiveModel);
                string originalConsent = migrated.ConsentScopeFor(endpoint, true);
                var changed = migrated.Clone();
                changed.LiveScreen = true;
                Check(changed.ConsentScopeFor(endpoint, true) != originalConsent && !changed.SameLiveConsentConfiguration(migrated),
                    "switching on screen sharing requires new consent");
                changed = migrated.Clone();
                changed.LiveModel = "another-model";
                Check(changed.ConsentScopeFor(endpoint, true) != originalConsent && !changed.SameLiveConsentConfiguration(migrated),
                    "model changes require new consent");
                changed = migrated.Clone();
                changed.LiveKey = "test-another-key";
                Check(!changed.SameLiveConsentConfiguration(migrated) && !originalConsent.Contains(migrated.LiveKey + "\n"),
                    "credential changes require consent without including keys in its scope");
                migrated.LiveConsentScope = originalConsent;
                migrated.Save(f);
                Check(Preferences.Read(f).LiveConsentScope == originalConsent, "consent scope DPAPI roundtrip");
                Check(migrated.CreateProfile(true).LiveConsentScope == "", "copied profiles must not inherit consent");
                Check(!new Preferences().SpeakReplies && !migrated.SpeakReplies, "SpeakReplies defaults to false");
                migrated.SpeakReplies = true;
                Check(!new Preferences().GuideMode, "GuideMode defaults to false");
                Check(new Preferences().ActionSpeed == ActionSpeed.Balanced, "default speed is balanced");
                migrated.ActionSpeed = (ActionSpeed)99;
                migrated.Save(f);
                Check(Preferences.Read(f).ActionSpeed == ActionSpeed.Balanced, "invalid speed normalized");
                migrated.ActionSpeed = ActionSpeed.Deliberate;
                migrated.Save(f);
                Check(Preferences.Read(f).Clone().ActionSpeed == ActionSpeed.Deliberate, "speed persistence");
                migrated.GuideMode = true;
                migrated.VoiceprintSensitivity = 1;
                migrated.Save(f);
                Check(Preferences.Read(f).GuideMode && Preferences.Read(f).VoiceprintSensitivity == 1,
                    "GuideMode / VoiceprintSensitivity DPAPI roundtrip");
                var copyProf = migrated.CreateProfile(true);
                Check(copyProf.SpeakReplies && copyProf.OtherProfiles.Count == 1 && copyProf.OtherProfiles[0].SpeakReplies,
                    "SpeakReplies preserved across ModelProfile");
                migrated.CustomInstructions = "回答尽量简短，操作后多核对一眼。";
                migrated.CostInputPerMillion = 2.5;
                migrated.CostOutputPerMillion = 10;
                migrated.CostDailyLimit = 8.5;
                migrated.CostTotalLimit = 100;
                migrated.Save(f);
                var costPrefs = Preferences.Read(f);
                Check(costPrefs.CustomInstructions == migrated.CustomInstructions &&
                    costPrefs.CostInputPerMillion == 2.5 && costPrefs.CostOutputPerMillion == 10 &&
                    costPrefs.CostDailyLimit == 8.5 && costPrefs.CostTotalLimit == 100,
                    "custom instructions and cost settings DPAPI roundtrip");
                var copyCost = costPrefs.CreateProfile(true);
                Check(copyCost.CostDailyLimit == 8.5 && copyCost.CustomInstructions.Contains("核对"),
                    "global custom instructions and cost settings survive model profile changes");
            }
            finally { if (File.Exists(f)) File.Delete(f); }

            new Preferences().Validate(); // blank default Preferences must validate cleanly
            Reject(() => new Preferences { CostDailyLimit = 5 }.Validate(), "daily budget without token prices");
            Reject(() => new Preferences { CostInputPerMillion = -1 }.Validate(), "negative token price");
            Reject(() => new Preferences { CostTotalLimit = Double.NaN }.Validate(), "NaN budget");
            new Preferences { CostInputPerMillion = 2, CostOutputPerMillion = 8, CostDailyLimit = 5 }.Validate();
            Reject(() => new Preferences { DualEnabled = true, DirectorUrl = "https://example.org/v1", DirectorModel = "m" }.Validate(), "dual without fast");
            Reject(() => new Preferences { LiveUrl = "https://api.openai.com/v1", LiveModel = "gpt-realtime", LiveOpenAI = true }.Validate(), "remote live without key");
            new Preferences { LiveUrl = "http://127.0.0.1:8080/v1", LiveModel = "local-rt", LiveOpenAI = true }.Validate();

            var d = new Decision { Message = "test", Action = new AgentAction { Kind = "click", Label = "查找" } };
            Check(Policy.BlockReason("查找", "", d, false) == null, "Safe click");
            Check(Policy.BlockReason("查找", "", d, true) != null, "Guide mode");
            Check(Policy.BlockReason("删除文件", "", d, false) != null, "Destructive click");
            d.Action = new AgentAction { Kind = "key", Key = "ctrl+v" };
            Check(Policy.BlockReason("paste", "", d, false) != null, "Clipboard");

            string historyFile = Path.Combine(Path.GetTempPath(), "koepilot-history-" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                var history = new RunHistoryStore(historyFile);
                for (int i = 0; i < RunHistoryStore.MaxItems + 5; i++)
                    history.Record("run-" + i, "目标" + i, RunOutcomeState.Completed, "完成" + i, i, "窗口", new[] { "候选A" });
                Check(history.Items.Count == RunHistoryStore.MaxItems && history.Items[0].Goal == "目标" + (RunHistoryStore.MaxItems + 4),
                    "history cap and newest-first order");
                string cipher = Encoding.UTF8.GetString(File.ReadAllBytes(historyFile));
                Check(!cipher.Contains("目标") && !cipher.Contains("候选A"), "history must be encrypted at rest");
                var reloaded = new RunHistoryStore(historyFile);
                Check(reloaded.Items.Count == RunHistoryStore.MaxItems && reloaded.Items[0].Notes.Count == 1 &&
                    reloaded.Items[0].Steps == RunHistoryStore.MaxItems + 4, "history reload");
                reloaded.Record("secret", "Bearer sk-1234567890abcdef", RunOutcomeState.Stopped, "停止", 1, "", null);
                Check(!reloaded.Items[0].Goal.Contains("sk-1234567890abcdef"), "history must redact secrets");
                reloaded.Clear();
                Check(new RunHistoryStore(historyFile).Items.Count == 0, "history clear");
            }
            finally { if (File.Exists(historyFile)) File.Delete(historyFile); }
        }

        // Render only the in-memory view, populated with fictitious state.
        static void Render(Window view, string name)
        {
            var root = (FrameworkElement)view.Content;
            root.Measure(new Size(view.Width, view.MaxHeight));
            root.Arrange(new Rect(0, 0, view.Width, root.DesiredSize.Height));
            root.UpdateLayout();
            root.Arrange(new Rect(0, 0, view.Width, root.DesiredSize.Height));
            root.UpdateLayout();
            Check(root.ActualHeight > 40, "View failed layout.");
            if (name == null) return;
            var result = new RenderTargetBitmap((int)Math.Ceiling(view.Width * 1.5),
                (int)Math.Ceiling(root.DesiredSize.Height * 1.5), 144, 144, PixelFormats.Pbgra32);
            result.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(result));
            using (var output = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name + ".png"))) encoder.Save(output);
        }
    }
}
