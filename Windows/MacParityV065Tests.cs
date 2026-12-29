using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Comprehensive regression suite covering all ported macOS AirCue v0.6.1–v0.6.5 features
    // (Waves 2, 3, 4, 5, 6A, 6B, 6C). Pure offline deterministic tests, zero external network.
    internal static class MacParityV065Tests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("MacParityV065Tests failed: " + name);
        }

        static void Reject(Action action, string name)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            throw new Exception("MacParityV065Tests accepted invalid input: " + name);
        }

        static string WrapResp(string content, string finishReason = "stop")
        {
            return new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { finish_reason = finishReason, message = new { content = content } } }
            });
        }

        static byte[] MakeLuma(byte val)
        {
            var arr = new byte[100];
            for (int i = 0; i < 100; i++) arr[i] = val;
            return arr;
        }

        static NativePixelBuffer MakeSolid(Rectangle roi, byte r, byte g, byte b)
        {
            byte[] rgba = new byte[roi.Width * roi.Height * 4];
            for (int i = 0; i < roi.Width * roi.Height; i++)
            {
                rgba[i * 4] = r; rgba[i * 4 + 1] = g; rgba[i * 4 + 2] = b; rgba[i * 4 + 3] = 255;
            }
            return new NativePixelBuffer(roi.Width, roi.Height, roi, 1.0, rgba);
        }

        static void PaintRect(NativePixelBuffer buf, int x, int y, int rw, int rh, byte r, byte g, byte b)
        {
            for (int yy = y; yy < y + rh && yy < buf.Height; yy++)
                for (int xx = x; xx < x + rw && xx < buf.Width; xx++)
                {
                    int idx = yy * buf.Width + xx;
                    buf.Rgba[idx * 4] = r; buf.Rgba[idx * 4 + 1] = g; buf.Rgba[idx * 4 + 2] = b;
                    buf.Luma[idx] = (byte)((77 * r + 150 * g + 29 * b + 128) >> 8);
                }
        }

        static TrackerFrame MakeSpriteFrame(Rectangle bounds, int spriteX, int spriteY, double ts, bool hollow = false, bool duplicateAt200 = false, bool sceneCut = false)
        {
            int fw = 320, fh = 240;
            byte[] rgba = new byte[fw * fh * 4];
            byte bg = sceneCut ? (byte)230 : (byte)28;
            for (int i = 0; i < fw * fh; i++)
            {
                rgba[i * 4] = bg; rgba[i * 4 + 1] = bg; rgba[i * 4 + 2] = bg; rgba[i * 4 + 3] = 255;
            }
            if (!sceneCut)
            {
                Action<int, int> draw = (cx, cy) => {
                    for (int dy = -16; dy <= 16; dy++)
                        for (int dx = -16; dx <= 16; dx++)
                        {
                            int x = cx + dx, y = cy + dy;
                            if (x < 0 || x >= fw || y < 0 || y >= fh) continue;
                            int p = (y * fw + x) * 4;
                            bool border = Math.Abs(dx) >= 13 || Math.Abs(dy) >= 13;
                            if (border) { rgba[p] = 240; rgba[p + 1] = 190; rgba[p + 2] = 30; }
                            else if (!hollow)
                            {
                                bool cross = Math.Abs(dx) <= 3 || Math.Abs(dy) <= 3;
                                rgba[p] = cross ? (byte)40 : (byte)220;
                                rgba[p + 1] = cross ? (byte)210 : (byte)60;
                                rgba[p + 2] = cross ? (byte)240 : (byte)60;
                            }
                        }
                };
                draw(spriteX, spriteY);
                if (duplicateAt200) draw(spriteX + 80, spriteY);
            }
            return new TrackerFrame(fw, fh, bounds, ts, rgba);
        }

        internal static void Run()
        {
            TestWave2And3();
            TestWave4();
            TestWave5();
            TestWave6A();
            TestWave6BAndC();
            Console.WriteLine("macOS v0.6.1–v0.6.5 parity (ViT/CoordSpace/2Tier/KV/Timeline/TextGate/Arith/Progress/Caret/R2/SpeechFlow/Tracker) passed.");
        }

        // ==================== Wave 2 & 3 (v0.6.1 + v0.6.2) ====================
        static void TestWave2And3()
        {
            // 1. 14px ViT alignment
            int w, h;
            Desktop.AlignViTDimensions(1728, 1080, 1080, out w, out h);
            Check(w % 14 == 0 && h % 14 == 0 && w <= 1080 && h <= 1080, "ViT 14px alignment 1080: " + w + "x" + h);
            Desktop.AlignViTDimensions(2560, 1280, 1280, out w, out h);
            Check(w == 1260 && h == 630, "ViT 2:1 1280 -> 1260x630, got " + w + "x" + h);
            Desktop.AlignViTDimensions(1920, 1080, 480, out w, out h);
            Check(w % 2 == 0 && h % 2 == 0 && w <= 480, "limit < 640 even alignment");

            // 2. Universal CoordinateSpace: prefs persistence, KV signature, controls summary & pixel decoding
            string tmp = Path.Combine(Path.GetTempPath(), "koepilot-coord-" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                var p = new Preferences {
                    Url = "https://example.org/v1", Model = "m", Key = "k",
                    CoordinateSpace = CoordinateSpace.ImagePixels,
                    GroundingUrl = "https://example.org/v1", GroundingModel = "deepseek-v4.1-flash", GroundingKey = "k",
                    GroundingCoordinateSpace = CoordinateSpace.ImagePixels
                };
                p.Save(tmp);
                var loaded = Preferences.Read(tmp);
                Check(loaded.CoordinateSpace == CoordinateSpace.ImagePixels &&
                    loaded.GroundingCoordinateSpace == CoordinateSpace.ImagePixels, "CoordinateSpace DPAPI persistence");
                var copied = loaded.CreateProfile(true);
                Check(copied.CoordinateSpace == CoordinateSpace.ImagePixels &&
                    copied.OtherProfiles[0].CoordinateSpace == CoordinateSpace.ImagePixels, "CoordinateSpace ModelProfile preservation");
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }

            var uri = new Uri("https://example.org/v1/chat/completions");
            Check(SharedVisionKVSession.SignatureFor(uri, "m", "p", CoordinateSpace.Norm1000) !=
                SharedVisionKVSession.SignatureFor(uri, "m", "p", CoordinateSpace.ImagePixels), "KV signature includes CoordinateSpace");

            var frame = new DesktopFrame {
                Bounds = new Rectangle(0, 0, 1920, 1080), Width = 1260, Height = 700,
                Controls = new List<UiaControl> {
                    new UiaControl { Id = 1, Role = "Button", Name = "确定", X = 500, Y = 500, ScreenRect = new Rectangle(940, 520, 40, 40) }
                }
            };
            string pixSummary = frame.ControlsSummary(CoordinateSpace.ImagePixels);
            Check(pixSummary.Contains("(630,350)"), "pixel-mode ControlsSummary: " + pixSummary);

            var pixClick = Vision.Parse(WrapResp("{\"message\":\"点击\",\"action\":{\"kind\":\"click\",\"x\":630,\"y\":350}}"),
                false, true, CoordinateSpace.ImagePixels, 1260, 700);
            Check(pixClick.Action.X == 500 && pixClick.Action.Y == 500, "ImagePixels click normalization");
            var pixSlack = Vision.Parse(WrapResp("{\"message\":\"边缘\",\"action\":{\"kind\":\"click\",\"x\":1280,\"y\":720}}"),
                false, true, CoordinateSpace.ImagePixels, 1260, 700);
            Check(pixSlack.Action.X == 1000 && pixSlack.Action.Y == 1000, "ImagePixels +40px slack clamping");
            var qwenPt = Vision.Parse(WrapResp("{\"message\":\"点击\",\"action\":{\"kind\":\"click\",\"point\":[630,350]}}"),
                false, true, CoordinateSpace.ImagePixels, 1260, 700);
            Check(qwenPt.Action.X == 500 && qwenPt.Action.Y == 500, "Qwen [x,y] array coordinate unpacking");

            // 3. Two-tier irreversible label gating & Unicode evasion defense (C# + Rust)
            Check(Policy.IsIrreversibleLabel("确认支付方式"), "Tier 1 catches overlapping suffix 确认支付方式");
            Check(Policy.IsIrreversibleLabel("永久删除线索"), "Tier 1 catches overlapping suffix 永久删除线索");
            Check(Policy.IsIrreversibleLabel("Confirm Payment Method"), "Tier 1 catches Confirm Payment Method");
            Check(Policy.IsIrreversibleLabel("转账\n记录"), "Newline preservation prevents cross-line fusion 转账\\n记录");
            Check(Policy.IsIrreversibleLabel("转\u200B账"), "Zero-width evasion stripped");
            Check(Policy.IsIrreversibleLabel("永\uFE0F久\u3164删\u034F除"), "Variation selector & Hangul filler evasion stripped");
            Check(Policy.IsIrreversibleLabel("转账记录 | 转账"), "Decoy combo still blocked");
            Check(!Policy.IsIrreversibleLabel("付款方式"), "Safe compound 付款方式 allowed");
            Check(!Policy.IsIrreversibleLabel("转账记录"), "Safe compound 转账记录 allowed");
            Check(!Policy.IsIrreversibleLabel("最近删除"), "Safe compound 最近删除 allowed");
            Check(!Policy.IsIrreversibleLabel("删除线"), "Safe compound 删除线 allowed");
            Check(!Policy.IsIrreversibleLabel("transaction history"), "Safe compound transaction history allowed");

            // 4. ActionBatch 4-step TAB, single-click invariant & R2 ban
            string tabBatch = WrapResp("{\"message\":\"填表\",\"steps\":[{\"kind\":\"click\",\"x\":200,\"y\":200},{\"kind\":\"type\",\"text\":\"张三\"},{\"kind\":\"key\",\"key\":\"tab\"},{\"kind\":\"type\",\"text\":\"25\"}]}");
            var parsedTab = Vision.Parse(tabBatch, false, true);
            Check(parsedTab.Batch != null && parsedTab.Batch.Length == 4 && parsedTab.Batch[2].Action.Key == "tab", "4-step click+type+tab+type batch");
            Check(ActionBatch.IsBatchAllowed(parsedTab.Batch, false), "TAB batch allowed on R1");
            Check(!ActionBatch.IsBatchAllowed(parsedTab.Batch, true), "ActionBatch banned on R2 opaque surface");
            string ctrlABatch = WrapResp("{\"message\":\"重填\",\"steps\":[{\"kind\":\"click\",\"x\":200,\"y\":200},{\"kind\":\"key\",\"key\":\"ctrl+a\"},{\"kind\":\"type\",\"text\":\"新词\"},{\"kind\":\"key\",\"key\":\"enter\"}]}");
            Check(Vision.Parse(ctrlABatch, false, true).Batch.Length == 4, "4-step click+ctrl+a+type+enter batch");
            // TAB + Enter mutually exclusive & no 2nd click
            Reject(() => Vision.Parse(WrapResp("{\"message\":\"x\",\"steps\":[{\"kind\":\"click\",\"x\":100,\"y\":100},{\"kind\":\"key\",\"key\":\"tab\"},{\"kind\":\"type\",\"text\":\"a\"},{\"kind\":\"key\",\"key\":\"enter\"}]}"), false, true), "TAB+Enter rejected");
            Reject(() => Vision.Parse(WrapResp("{\"message\":\"x\",\"steps\":[{\"kind\":\"click\",\"x\":100,\"y\":100},{\"kind\":\"type\",\"text\":\"a\"},{\"kind\":\"click\",\"x\":200,\"y\":200}]}"), false, true), "2nd click in batch rejected");

            // 5. AudioInputGuardPolicy (1.25s typing holdoff + synthetic correlation + screen lock)
            var audioPol = new AudioInputGuardPolicy();
            Check(audioPol.Evaluate(true, true, 10.0) == AudioSuppressionReason.ScreenLocked, "ScreenLock suppresses even mid-speech");
            Check(audioPol.Evaluate(false, false, 0.5) == AudioSuppressionReason.PhysicalTyping, "Physical typing < 1.25s suppresses idle mic");
            Check(audioPol.Evaluate(false, true, 0.2) == AudioSuppressionReason.None, "Active speech never clipped by typing holdoff");
            Check(audioPol.Evaluate(false, false, 1.3) == AudioSuppressionReason.None, "Typing > 1.25s clears holdoff");
            Check(audioPol.Evaluate(false, false, 0.40, 0.42) == AudioSuppressionReason.None, "Synthetic keystroke within 80ms ignored");

            // 6. 15s window-scoped repeat-scroll fast-path
            var scrollMem = new RecentScrollMemory();
            DateTime t0 = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
            IntPtr winA = new IntPtr(1001), winB = new IntPtr(1002);
            scrollMem.Remember(-5, winA, 42, "chrome", t0);
            int d;
            Check(scrollMem.TryResolve("再滑一点", winA, 42, "chrome", out d, t0.AddSeconds(5)) && d == -3, "repeat scroll short");
            Check(scrollMem.TryResolve("再来一页", winA, 42, "chrome", out d, t0.AddSeconds(10)) && d == -5, "repeat scroll page");
            Check(scrollMem.TryResolve("scroll a bit more", winA, 42, "chrome", out d, t0.AddSeconds(12)) && d == -3, "EN repeat scroll short");
            Check(scrollMem.TryResolve("one more page", winA, 42, "chrome", out d, t0.AddSeconds(14)) && d == -5, "EN repeat scroll page");
            Check(!scrollMem.TryResolve("再滑一点", winB, 42, "chrome", out d, t0.AddSeconds(5)), "wrong window rejected");
            Check(!scrollMem.TryResolve("往上再滑一点", winA, 42, "chrome", out d, t0.AddSeconds(5)), "explicit direction char rejected");
            Check(!scrollMem.TryResolve("再滑一点", winA, 42, "chrome", out d, t0.AddSeconds(16)), "expired >15s rejected");

            // 7. Layer 1 shortcuts, Layer 2 KeyboardSafe, ignore_ambient, Red Crosshair, Reflection cooldown
            string lk;
            Check(LiveKeyboardPolicy.TryParseLocalShortcut("按回车", out lk) && lk == "enter", "local shortcut enter");
            Check(LiveKeyboardPolicy.TryParseLocalShortcut("下一格", out lk) && lk == "tab", "local shortcut tab");
            Check(LiveKeyboardPolicy.TryParseLocalShortcut("进入全屏", out lk) && lk == "f11", "local shortcut f11");
            Check(LiveKeyboardPolicy.Resolve(false, false, true) == LiveDirectPolicy.KeyboardSafe, "dedicated VL -> KeyboardSafe");
            Check(LiveKeyboardPolicy.Resolve(true, false, true) == LiveDirectPolicy.RouterOnly, "guide -> RouterOnly");
            Check(!LiveKeyboardPolicy.IsOperationAllowed(LiveDirectPolicy.KeyboardSafe, new AgentAction { Kind = "click", X = 100, Y = 100 }, "点这里"), "KeyboardSafe blocks click");
            Check(!LiveKeyboardPolicy.IsOperationAllowed(LiveDirectPolicy.KeyboardSafe, new AgentAction { Kind = "key", Key = "ctrl+w" }, "关标签"), "KeyboardSafe blocks ctrl+w");
            Check(!LiveKeyboardPolicy.IsOperationAllowed(LiveDirectPolicy.KeyboardSafe, new AgentAction { Kind = "key", Key = "enter" }, "不要按回车"), "KeyboardSafe blocks negated enter");
            Check(LiveKeyboardPolicy.IsOperationAllowed(LiveDirectPolicy.KeyboardSafe, new AgentAction { Kind = "key", Key = "enter" }, "按回车确认"), "KeyboardSafe allows explicit enter");
            Check(LiveKeyboardPolicy.IsOperationAllowed(LiveDirectPolicy.KeyboardSafe, new AgentAction { Kind = "key", Key = "tab" }, "下一格"), "KeyboardSafe allows tab");
            var ambCall = LiveDelegation.DecodeToolCall("c1", "ignore_ambient", "{\"reason\":\"tv\"}");
            Check(ambCall != null && ambCall.Kind == LiveDecisionKind.IgnoreAmbient, "ignore_ambient tool parse");

            using (var bmp = new Bitmap(160, 100, PixelFormat.Format24bppRgb))
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Jpeg);
                byte[] ann = PointerMarkerAnnotation.Annotate(ms.ToArray(), 500, 500);
                Check(ann != null && ann.Length > 100, "PointerMarkerAnnotation renders JPEG");
            }
            Check(!PostBurstReflection.CooldownReady(t0, t0.AddSeconds(4)), "reflection cooldown < 7s");
            Check(PostBurstReflection.CooldownReady(t0, t0.AddSeconds(7.1)), "reflection cooldown >= 7s");
        }

        // ==================== Wave 4 (v0.6.3 + b8620da) ====================
        static void TestWave4()
        {
            // 1. DeepSeek V4+ vision classification (b8620da)
            Check(Vision.IsDeepSeekV4OrNewer("deepseek-v4") &&
                Vision.IsDeepSeekV4OrNewer("deepseek-v4.1-flash") &&
                Vision.IsDeepSeekV4OrNewer("org/deepseek-v4-pro") &&
                Vision.IsVisionCapableModel("deepseek-v4.1-flash"), "DeepSeek V4+ is multimodal vision");
            Check(!Vision.IsDeepSeekV4OrNewer("deepseek-v3") &&
                !Vision.IsVisionCapableModel("deepseek-v3") &&
                !Vision.IsVisionCapableModel("deepseek-r1") &&
                !Vision.IsVisionCapableModel("deepseek-chat"), "DeepSeek V3/R1/chat stay text-only");
            Check(PanelController.HasDedicatedGroundingVision(new Preferences {
                Url = "https://example.org/v1", Model = "qwen3.5-flash",
                GroundingUrl = "https://example.org/v1", GroundingModel = "deepseek-v4.1-flash"
            }), "HasDedicatedGroundingVision accepts DeepSeek V4+");
            Check(!PanelController.HasDedicatedGroundingVision(new Preferences {
                Url = "https://example.org/v1", Model = "qwen3.5-flash",
                GroundingUrl = "https://example.org/v1", GroundingModel = "deepseek-v3"
            }), "HasDedicatedGroundingVision rejects text-only DeepSeek V3");

            // 2. LocalPCMOnsetTracker
            var tracker = new LocalPCMOnsetTracker();
            Check(tracker.Process(0.002, 100000000UL) == null, "quiet ignored");
            Check(tracker.Process(0.025, 200000000UL) == null && tracker.IsActiveOrPending, "1st loud frame pending");
            Check(tracker.Process(0.002, 240000000UL) == null && !tracker.IsActiveOrPending, "single-frame impulse rejected");
            Check(tracker.Process(0.020, 300000000UL) == null, "utterance frame 1");
            ulong? onset = tracker.Process(0.022, 340000000UL);
            Check(onset.HasValue && onset.Value == 300000000UL && tracker.IsSpeaking, "2-frame debounce preserves 1st tick");
            tracker.Process(0.001, 400000000UL);
            tracker.Process(0.001, 600000000UL);
            Check(tracker.IsSpeaking, "<300ms silence preserves speaking");
            tracker.Process(0.001, 710000000UL);
            Check(!tracker.IsSpeaking, ">=300ms silence resets speaking");
            Check(LocalPCMOnsetTracker.ComputeRms(new[] { float.NaN, 0.5f, 0.5f, 0.5f, 0.5f }, 5, 4) > 0.4, "ComputeRms skips NaN");

            // 3. VoiceOnsetSceneTimeline dedup, 2nd-frame refresh, slow-drift, 3-tier cadence, alignment & vault purge
            var tl = new VoiceOnsetSceneTimeline(maxScenes: 8);
            IntPtr win = new IntPtr(777);
            int encCalls = 0;
            Func<byte[]> enc = () => { encCalls++; return new byte[] { 0xFF, 0xD8, (byte)encCalls, 0xFF, 0xD9 }; };

            Check(tl.RecordSample(10, win, "chrome", 1000000000UL, MakeLuma(20), enc) == "new", "slice 1 new");
            Check(tl.RecordSample(10, win, "chrome", 1100000000UL, MakeLuma(21), enc) == "refreshed", "slice 1 2nd-frame refresh");
            Check(tl.RecordSample(10, win, "chrome", 1200000000UL, MakeLuma(22), enc) == "extended", "slice 1 extend only");
            Check(encCalls == 2, "extendOnly does zero JPEG encoding");
            // Frozen referenceLuma detects gradual slow drift crossing threshold!
            Check(tl.RecordSample(10, win, "chrome", 1300000000UL, MakeLuma(60), enc) == "new", "frozen refLuma detects drift");
            // 3-tier adaptive cadence
            Check(tl.RecommendedSampleIntervalMs(2000000000UL) == 110, "cadence tier 1 (110ms)");
            Check(tl.RecommendedSampleIntervalMs(8000000000UL) == 280, "cadence tier 2 (280ms)");
            Check(tl.RecommendedSampleIntervalMs(20000000000UL) == 650, "cadence tier 3 (650ms)");
            tl.NoteVoiceActivity(20000000000UL);
            Check(tl.RecommendedSampleIntervalMs(20500000000UL) == 110, "voice activity resets cadence to 110ms");

            // Multi-scene alignment & static-screen zero overhead
            var tl2 = new VoiceOnsetSceneTimeline(maxScenes: 10);
            for (int i = 0; i < 6; i++)
            {
                ulong t = (ulong)(i + 1) * 1000000000UL;
                byte v = (byte)(i * 40);
                tl2.RecordSample(10, win, "chrome", t, MakeLuma(v), enc);
                tl2.RecordSample(10, win, "chrome", t + 200000000UL, MakeLuma(v), enc);
            }
            var pending = new PendingVoiceWindow {
                OnsetTicks = 3100000000UL, EndTicks = 3500000000UL, Utterance = "点刚才那个蓝色按钮",
                CreatedTicks = 3500000000UL, Pid = 10, Window = win, ProcessName = "chrome"
            };
            var recWin = tl2.BuildWindow(pending, 10, win, "chrome", MakeLuma(240), 4000000000UL);
            Check(recWin != null && recWin.AnchorIndex == 2 && recWin.Images.Length == 5 &&
                recWin.Labels[2].Contains("★ 偏移 0"), "6-scene alignment yields [-2,-1,0,+1,+2] anchored at 2");
            // Live-frame onset (onset on dropped trailing slice identical to live)
            var livePend = new PendingVoiceWindow {
                OnsetTicks = 6100000000UL, EndTicks = 6200000000UL, Utterance = "点这个",
                CreatedTicks = 6200000000UL, Pid = 10, Window = win, ProcessName = "chrome"
            };
            var liveRec = tl2.BuildWindow(livePend, 10, win, "chrome", MakeLuma(200), 6300000000UL);
            Check(liveRec != null && liveRec.AnchorIndex == -1 && liveRec.PromptHeader.Contains("★0=当前最新画面"), "live-frame onset anchorIndex == -1");
            // Vault & screen-lock immediate RAM purge
            Check(tl2.RecordSample(10, win, "1Password", 7000000000UL, MakeLuma(10), enc) == "purged" && tl2.SceneCount == 0, "vault bundle purges RAM");
            Check(VoiceOnsetSceneTimeline.SaturatingAdd(ulong.MaxValue - 10, 100) == ulong.MaxValue, "saturating add overflow safety");

            // 4. SharedVisionKVSession ephemeral extraImageLabels without KV prefix mutation
            var kv = new SharedVisionKVSession();
            var uri = new Uri("https://example.org/v1/chat/completions");
            string sig = SharedVisionKVSession.SignatureFor(uri, "m", "sys");
            var msgs = kv.BuildChatMessages("sys", sig, "u1", new byte[] { 1, 2 },
                new[] { new byte[] { 3, 4 } }, new[] { "【时间轴回溯 · ★ 偏移 0】" }, new byte[] { 5, 6 });
            Check(msgs.Length == 2 && kv.TurnCount == 0, "ephemeral extraImageLabels attached without mutating turns");
            kv.Commit(sig, "u1", "a1");
            Check(kv.TurnCount == 2 && kv.SystemPrompt == "sys", "commit keeps Message 0 immutable & text-only");
            string inc = SharedVisionKVSession.IncrementalContext(new[] { "旧日志", "【结果核验拦截】算错了", "[BLOCKED · 未执行] 重复", "[EXECUTED · 已确认生效] 点击" });
            Check(inc.Contains("【结果核验拦截】") && inc.Contains("[BLOCKED") && inc.Contains("[EXECUTED"), "IncrementalContext retains reflection+blocked+executed");
        }

        // ==================== Wave 5 (8fee8fd) ====================
        static void TestWave5()
        {
            // 1. TextInputGate positive capability, keypad & non-escalation
            var mailSidebarCell = new AXSurfaceSnapshot {
                ProcessId = 1, Window = new IntPtr(10), ProcessName = "outlook", WindowTitle = "Mail",
                WindowBounds = new Rectangle(0, 0, 1200, 800), FocusedRole = "AXCell",
                FocusedName = "收件箱 3封邮件", FocusedIsEditable = true
            };
            Check(!TextInputGate.Evaluate(mailSidebarCell, "hi", null, false, "输入").Allowed &&
                TextInputGate.Evaluate(mailSidebarCell, "hi", null, false, "输入").DenyReason == TextInputDenyReason.NonEditableCell,
                "Mail sidebar AXCell denied even with FocusedIsEditable=true");

            var sheetCell = new AXSurfaceSnapshot {
                ProcessId = 1, Window = new IntPtr(11), ProcessName = "excel", WindowTitle = "Book1",
                WindowBounds = new Rectangle(0, 0, 1200, 800), FocusedRole = "AXCell",
                FocusedName = "B2", FocusedIsEditable = true
            };
            Check(TextInputGate.Evaluate(sheetCell, "100", null, false, "填入").Allowed, "Editable spreadsheet cell allowed");

            var checkboxSnap = new AXSurfaceSnapshot {
                ProcessId = 1, Window = new IntPtr(12), ProcessName = "app", WindowTitle = "Settings",
                WindowBounds = new Rectangle(0, 0, 800, 600), FocusedRole = "CheckBox", FocusedIsEditable = true
            };
            Check(!TextInputGate.Evaluate(checkboxSnap, "x", null, false, "输入").Allowed, "CheckBox never editable");

            var keypadSnap = new AXSurfaceSnapshot {
                ProcessId = 2, Window = new IntPtr(20), ProcessName = "example.numpad", WindowTitle = "Pad",
                WindowBounds = new Rectangle(0, 0, 400, 500), FocusedRole = "Window",
                Controls = new List<UiaControl> {
                    new UiaControl { Role = "Button", Name = "0" }, new UiaControl { Role = "Button", Name = "1" },
                    new UiaControl { Role = "Button", Name = "2" }, new UiaControl { Role = "Button", Name = "3" },
                    new UiaControl { Role = "Button", Name = "4" }, new UiaControl { Role = "Button", Name = "5" },
                    new UiaControl { Role = "Button", Name = "+" }, new UiaControl { Role = "Button", Name = "=" }
                }
            };
            Check(TextInputGate.Evaluate(keypadSnap, "363*178=", null, false, "算").Allowed, "Positive numeric keypad allows math");
            Check(TextInputGate.Evaluate(keypadSnap, "rm -rf /", null, false, "算").DenyReason == TextInputDenyReason.NumericPayloadRequired, "Keypad blocks shell payload");

            // 2. ArithmeticVerificationGuard
            Check(ArithmeticVerificationGuard.Verify("算一下 363 * 178", "结果是 64614", "计算器显示 363×178 = 64,614").Kind == ArithmeticVerdictKind.Verified, "363*178 verified");
            Check(ArithmeticVerificationGuard.Verify("算一下 363 * 178", "结果是 27648", "显示 36×768=27,648").Kind == ArithmeticVerdictKind.Mismatch, "wrong screen expr caught");
            Check(ArithmeticVerificationGuard.Verify("算一下 363 * 178", "结果是 64615", "64615").Kind == ArithmeticVerdictKind.Mismatch, "off-by-one result caught");
            Check(ArithmeticVerificationGuard.Verify("三百六十三乘以一百七十八等于多少", "答案是 64614", "64614").Kind == ArithmeticVerdictKind.Verified, "Chinese numerals verified");
            Check(ArithmeticVerificationGuard.Verify("算一下 一千零十五加上一万零十二", "结果是 11027", "11027").Kind == ArithmeticVerdictKind.Verified, "一千零十五 + 一万零十二");
            Check(ArithmeticVerificationGuard.Verify("算一下 负十二点五加上二十点五", "等于 8", "8").Kind == ArithmeticVerdictKind.Verified, "negative decimal Chinese");
            Check(ArithmeticVerificationGuard.Verify("计算 200 × 15%", "结果是 30", "30").Kind == ArithmeticVerdictKind.Verified, "percentage scaling");
            Check(ArithmeticVerificationGuard.Verify("帮我算 1,314 × 2,560", "结果是 3,363,840", "3363840").Kind == ArithmeticVerdictKind.Verified, "thousand separators");
            foreach (string nonMath in new[] {
                "搜索 iPhone 15 Plus 256G", "查看 2026-12-28 日历", "从1一直加到10", "播放第1-12集",
                "检查 v0.6.5 版本", "拨打 400-800-1234", "配置 192.168.1.0/24", "打开 https://example.com/1+2",
                "计算 3+5 然后关闭计算器" })
                Check(ArithmeticVerificationGuard.Verify(nonMath, "完成", "ok").Kind == ArithmeticVerdictKind.NotApplicable, "non-math ignored: " + nonMath);

            // 3. ProgressGuard: 10-region low-risk reuse, ping-pong lock, protected spots never auto-release
            var pg = new ProgressGuard();
            IntPtr w1 = new IntPtr(101);
            var swatch = new Point(100, 100);
            pg.RecordIneffectiveClick(1, w1, swatch, null, RiskLevel.Low, "Button", "粉色", false, false);
            Check(pg.CheckAndRecordBlockedRepeat(1, w1, swatch, RiskLevel.Low, "Button", "粉色").Kind == BlockedRepeatKind.FirstIntercept, "immediate duplicate blocked");
            // Advance context at a petal far away -> swatch unlocked!
            pg.RecordSubstantiveAdvance("click", 1, w1, new Point(400, 400), true, false, false);
            Check(pg.CheckAndRecordBlockedRepeat(1, w1, swatch, RiskLevel.Low, "Button", "粉色").Kind == BlockedRepeatKind.None, "low-risk swatch released after context advance");
            // High-risk Send button NEVER auto-releases and matches HitFrame even shifted >15px
            var sendBox = new Rectangle(700, 500, 120, 40);
            pg.RecordIneffectiveClick(1, w1, new Point(710, 520), sendBox, RiskLevel.Medium, "Button", "发送", false, false);
            pg.RecordSubstantiveAdvance("type", 1, w1, null, true, false, false);
            Check(pg.CheckAndRecordBlockedRepeat(1, w1, new Point(800, 520), RiskLevel.Medium, "Button", "发送").Kind != BlockedRepeatKind.None, "Send button stays blocked across shift & edits");

            // 4. OutputTokenBudget & truncation escalation
            Check(OutputTokenBudget.Resolve(false, "点设置") == 1024, "standard fast 1024");
            Check(OutputTokenBudget.Resolve(false, "用 openpyxl 生成表格") == 4096, "structured fast 4096");
            Check(OutputTokenBudget.NextEscalatedBudget(1024) == 4096 &&
                OutputTokenBudget.NextEscalatedBudget(4096) == 8192 &&
                OutputTokenBudget.NextEscalatedBudget(8192) == null, "escalation 1024->4096->8192->null");
            bool caughtTrunc = false;
            try { Vision.Content(WrapResp("{\"message\":\"x\"", "length"), false); }
            catch (OutputTruncatedException) { caughtTrunc = true; }
            Check(caughtTrunc, "finish_reason=length throws OutputTruncatedException");

            // 5. LiveEarlyClauseGate
            Check(LiveEarlyClauseGate.SafeLeadingClause("帮我播放这个视频，然后你帮我盯着画面") == "帮我播放这个视频", "safe leading clause extracted");
            Check(LiveEarlyClauseGate.SafeLeadingClause("帮我播放这个视频，然后算了不要") == null, "negated tail rejected");
            Check(LiveEarlyClauseGate.SafeLeadingClause("帮我发送这条消息，然后打开网页") == null, "irreversible lead rejected");
            Check(LiveEarlyClauseGate.IsAdditiveOrStatusPartial("然后你帮我盯着画面"), "additive partial accepted");
            Check(!LiveEarlyClauseGate.IsAdditiveOrStatusPartial("等下"), "bare 2-char rejected");
        }

        // ==================== Wave 6A (v0.6.4) ====================
        static void TestWave6A()
        {
            // 1. 4-tier classification & high-risk opaque guard
            var complexWeb = new AXSurfaceSnapshot {
                ProcessId = 5, Window = new IntPtr(50), ProcessName = "chrome", WindowTitle = "Docs",
                WindowBounds = new Rectangle(0, 0, 1200, 800), FocusedRole = "Edit",
                AxTraversalComplete = false, LimitedSharing = true
            };
            Check(TextInputGate.Classify(complexWeb) == AXSurfaceCapability.R1RichAX, "complex editable web stays R1");

            var cleanR2 = new AXSurfaceSnapshot {
                ProcessId = 6, Window = new IntPtr(60), ProcessName = "WeChat", WindowTitle = "微信",
                WindowBounds = new Rectangle(0, 0, 1000, 700), FocusedRole = "Window", ContentControlCount = 0
            };
            Check(TextInputGate.Classify(cleanR2) == AXSurfaceCapability.R2VerifiedOpaqueZeroAX, "clean opaque zero-AX -> R2");
            var r2Lic = TextInputGate.MakeLicense(cleanR2, TextInputLicenseSource.VisualCaretFocus, false, true, new Rectangle(300, 500, 600, 160));
            Check(TextInputGate.Evaluate(cleanR2, "你好", r2Lic, false, "发消息").Allowed, "safe R2 with caret license allowed");
            Check(TextInputGate.Evaluate(cleanR2, "你好", r2Lic, true, "发消息").DenyReason == TextInputDenyReason.ConfirmRequired, "strictMode R2 forces ConfirmRequired");
            // Ghostty / WindowsTerminal / RDP / PIN title force ConfirmRequired even with license!
            var ghostty = new AXSurfaceSnapshot {
                ProcessId = 7, Window = new IntPtr(70), ProcessName = "ghostty", WindowTitle = "shell",
                WindowBounds = new Rectangle(0, 0, 1000, 700), FocusedRole = "Window"
            };
            var gLic = TextInputGate.MakeLicense(ghostty, TextInputLicenseSource.VisualCaretFocus, false, true);
            Check(TextInputGate.Evaluate(ghostty, "ls", gLic, false, "输入").DenyReason == TextInputDenyReason.ConfirmRequired, "Ghostty R2 ConfirmRequired");
            Check(TextInputGate.IsHighRiskOpaqueEnvironment("mstsc", "Remote", "输入"), "RDP high-risk opaque");
            Check(TextInputGate.IsHighRiskOpaqueEnvironment("WeChat", "Enter PIN", "输入"), "PIN title high-risk opaque");
            // One-shot consumption: typing consumes R2 license and never upgrades!
            Check(TextInputGate.UpdatedLicense(r2Lic, new AgentAction { Kind = "type", Text = "hi" }, cleanR2, true, true, false,
                TextInputDecision.Allow(TextInputLicenseSource.VisualCaretFocus), false) == null, "one-shot R2 license consumed on type");

            // 2. VisualCaretDetector synthetic 1:1 pixel tests (light, WeChat green #07C160, blink, divider clamping, negatives)
            Rectangle winB = new Rectangle(0, 0, 1000, 700);
            Rectangle roi = new Rectangle(200, 480, 400, 160);
            Point clickPt = new Point(400, 560);

            // Positive A: WeChat green (#07C160) I-beam caret appearance on gray background (iso-luminant test)
            var pre = MakeSolid(roi, 140, 140, 140);
            var post = MakeSolid(roi, 140, 140, 140);
            PaintRect(post, 40, 30, 2, 18, 0x07, 0xC1, 0x60);
            var hit = VisualCaretDetector.DetectCaretAppearance(pre, post, clickPt, winB, true);
            Check(hit != null && hit.Kind == CaretHitKind.Appeared, "WeChat green #07C160 caret appearance detected");
            // Positive B: Blink ON->OFF detected
            var blink = VisualCaretDetector.DetectCaretBlink(post, pre, clickPt, winB, true);
            Check(blink != null && blink.Kind == CaretHitKind.Blinked, "Caret blink ON->OFF detected");
            // Negative A: Focus-loss disappearance rejected by DetectCaretAppearance
            Check(VisualCaretDetector.DetectCaretAppearance(post, pre, clickPt, winB, true) == null, "Focus-loss caret disappearance rejected");
            // Negative B: Right-edge scrollbar thumb (within 18pt of right edge) rejected
            var scrollPost = MakeSolid(roi, 245, 245, 245);
            PaintRect(scrollPost, roi.Width - 10, 30, 4, 24, 120, 120, 120);
            Check(VisualCaretDetector.DetectCaretAppearance(MakeSolid(roi, 245, 245, 245), scrollPost, clickPt, winB, true) == null, "Right-edge scrollbar thumb rejected");
            // Negative C: Selected-row accent pill with row tint rejected
            var rowPre = MakeSolid(roi, 255, 255, 255);
            var rowPost = MakeSolid(roi, 255, 255, 255);
            PaintRect(rowPost, 40, 30, 3, 20, 0, 122, 255);
            PaintRect(rowPost, 45, 30, 70, 20, 240, 246, 255); // subtle blue row tint (>2.5 shift)
            Check(VisualCaretDetector.DetectCaretAppearance(rowPre, rowPost, clickPt, winB, true) == null, "Selected-row accent pill rejected");
            // Positive C: Hollow focus ring activation
            var ringPre = MakeSolid(roi, 255, 255, 255);
            var ringPost = MakeSolid(roi, 255, 255, 255);
            PaintRect(ringPost, 40, 40, 180, 2, 10, 132, 255);
            PaintRect(ringPost, 40, 86, 180, 2, 10, 132, 255);
            PaintRect(ringPost, 40, 40, 2, 48, 10, 132, 255);
            PaintRect(ringPost, 218, 40, 2, 48, 10, 132, 255);
            var ringHit = VisualCaretDetector.DetectLocalEditStateChange(ringPre, ringPost, clickPt, winB, 0.002, true);
            Check(ringHit != null && ringHit.Kind == CaretHitKind.HollowFocusRing, "Hollow focus ring activation detected");

            // 3. HeaderVisualFingerprint, R2DraftState, SendAttemptLedger, OpaqueTaskContext, JSON comma sanitizer
            var hdrA = new HeaderVisualFingerprint(Enumerable.Repeat((byte)200, 384).ToArray());
            var hdrSame = new HeaderVisualFingerprint(Enumerable.Repeat((byte)204, 384).ToArray());
            var hdrDiff = new HeaderVisualFingerprint(Enumerable.Repeat((byte)80, 384).ToArray());
            Check(hdrA.Matches(hdrSame) && !hdrA.Matches(hdrDiff), "HeaderVisualFingerprint match/mismatch");

            var draft = new R2DraftState {
                ProcessId = 6, Window = new IntPtr(60), WindowBounds = winB,
                EditorBand = new Rectangle(300, 500, 600, 160), HeaderFingerprint = hdrA,
                EchoVerified = true, StepTyped = 2
            };
            Check(draft.BlocksSend, "R2 draft blocks send before post-draft observation");
            Check(!draft.ObservePostDraftFrame(2, 6, new IntPtr(60), winB, hdrSame), "same step cannot unlock");
            Check(!draft.ObservePostDraftFrame(3, 6, new IntPtr(60), winB, hdrDiff), "changed header cannot unlock");
            Check(draft.ObservePostDraftFrame(3, 6, new IntPtr(60), winB, hdrSame) && !draft.BlocksSend, "post-draft matched frame unlocks");
            Check(R2DraftRules.IsPlausibleR2SendClick(new Point(880, 680), draft.EditorBand, winB, "", "", ""), "bottom-right icon is plausible send click");
            Check(!R2DraftRules.IsPlausibleR2SendClick(new Point(880, 680), draft.EditorBand, winB, "表情", "", ""), "nonSendUIIndicator blocks plausible send");

            var ledger = new SendAttemptLedger();
            Guid tid1 = Guid.NewGuid(), tid2 = Guid.NewGuid();
            draft.DraftText = "测试草稿";
            Check(draft.TryReserveSend(ledger,tid1,"测试窗口") && !draft.TryReserveSend(ledger,tid1,"测试窗口"),
                "one attempt for the same draft, including lost feedback");
            Check(!draft.ObservePostDraftFrame(4,6,new IntPtr(60),winB,hdrDiff) &&
                !draft.TryReserveSend(ledger,tid2,"其他窗口"), "changed header revokes earlier draft approval");
            DateTime now = DateTime.UtcNow;
            ledger.RecordSend(6, "微信", "明天见", tid1, now);
            Check(ledger.HasDuplicateSend(6, "微信", "明天见", tid1, now.AddSeconds(30)), "duplicate blocked within 90s");
            Check(!ledger.HasDuplicateSend(6, "微信", "明天见", tid2, now.AddSeconds(30)), "rotated logicalTaskId allowed");
            Check(!ledger.HasDuplicateSend(6, "微信", "明天见", tid1, now.AddSeconds(95)), "expired >90s allowed");

            string repaired = Vision.SanitizeJsonCommas("{\"a\":1,,\"b\":\"keep,,inside\",}");
            Check(repaired == "{\"a\":1,\"b\":\"keep,,inside\"}", "SanitizeJsonCommas preserves quoted literals: " + repaired);
        }

        // ==================== Wave 6B & 6C (v0.6.5) ====================
        static void TestWave6BAndC()
        {
            // 1. Pillar 1 single keys, DOM aliases, hold_ms & follow parsing + Rust Core validation/review
            Check(Vision.Parse(WrapResp("{\"message\":\"按\",\"action\":{\"kind\":\"key\",\"key\":\"ArrowUp\",\"hold_ms\":300}}"), false).Action.Key == "up", "DOM ArrowUp + hold_ms");
            Check(Vision.Parse(WrapResp("{\"message\":\"按\",\"action\":{\"kind\":\"key\",\"key\":\"KeyW\",\"hold_ms\":120}}"), false).Action.Key == "w", "DOM KeyW single key");
            Check(Vision.Parse(WrapResp("{\"message\":\"按\",\"action\":{\"kind\":\"key\",\"key\":\"Digit5\"}}"), false).Action.Key == "5", "DOM Digit5");
            Reject(() => Vision.Parse(WrapResp("{\"message\":\"x\",\"action\":{\"kind\":\"key\",\"key\":\"w\",\"hold_ms\":10}}"), false), "hold_ms < 25 rejected");
            Reject(() => Vision.Parse(WrapResp("{\"message\":\"x\",\"action\":{\"kind\":\"key\",\"key\":\"alt+f4\"}}"), false), "alt+f4 still blocked");

            var flw = Vision.Parse(WrapResp("{\"message\":\"跟随\",\"action\":{\"kind\":\"follow_hold\",\"box\":[200,300,400,500],\"duration_ms\":5000}}"), false).Action;
            Check(flw.Kind == "follow" && flw.Hold && flw.X == 300 && flw.Y == 400 && flw.Width == 200 && flw.Height == 200 && flw.Delta == 5000, "follow_hold box unpack");
            if (CoreReview.Included)
            {
                string risk;
                Check(CoreReview.ValidateAction(flw) == null, "Rust Core validates follow");
                Check(CoreReview.Review(flw, false, false, "", "", out risk) == null && risk == "medium", "Rust Core reviews follow allow/medium");
                Check(CoreReview.Review(flw, false, false, "com.1password", "", out risk) != null && risk == "high", "Rust Core blocks follow on vault");
                Check(CoreReview.ValidateAction(new AgentAction { Kind = "key", Key = "w", HoldMs = 200 }) == null, "Rust Core validates single key hold_ms");
            }

            // 2. 0ms streaming semantic release, negation poisoning & TranscriptCursor dedup/early-split
            var r1 = SpeechReleaseGate.SplitRelease("好的，松手，点确定", false);
            Check(r1 != null && r1.Remainder == "点确定", "courtesy + release + remainder");
            Check(SpeechReleaseGate.SplitRelease("松手之前先移到右边", false) == null, "post-verb qualifier rejected");
            Check(SpeechReleaseGate.SplitRelease("不要松手", false) == null, "negated release rejected");
            Check(SpeechReleaseGate.SplitRelease("show everything", true) == null &&
                SpeechReleaseGate.SplitRelease("全部放行", true) == null, "forbidden invariants rejected");
            var cursor = new TranscriptCursor();
            DateTime t0 = DateTime.UtcNow;
            cursor.MarkReleaseConsumed("就放这");
            Check(cursor.StripConsumedReleaseFromFinal("就放这儿，然后保存") == "然后保存", "expanded final swallows consumed release prefix");
            cursor.Reset();
            Check(cursor.TryEarlySplit("打开视频，然后看评论", t0) == null, "1st repeat held");
            Check(cursor.TryEarlySplit("打开视频，然后看评论", t0.AddMilliseconds(100)) == "打开视频" &&
                cursor.LiveRemainder == "然后看评论", "2nd repeat splits lead and keeps tail");
            cursor.Reset();
            Check(cursor.TryEarlySplit("发送消息，然后打开设置", t0) == null &&
                cursor.TryEarlySplit("发送消息，然后打开设置", t0.AddMilliseconds(100)) == null, "irreversible lead never early-splits");

            // P0-B EarlyClauseCoordinator: 2-partial stability, revision cancel, dedup, voiceprint/guide block
            var ec = new EarlyClauseCoordinator();
            var d1 = ec.ObservePartial("帮我播放这个视频，然后你帮我盯", 1, true, t0, cursor);
            Check(d1.Action == EarlyClauseAction.Prepare && d1.Clause == "帮我播放这个视频", "1st stable partial prepares only");
            var d2 = ec.ObservePartial("帮我播放这个视频，然后你帮我盯着画面", 1, true, t0.AddMilliseconds(120), cursor);
            Check(d2.Action == EarlyClauseAction.Execute && d2.Clause == "帮我播放这个视频", "2nd stable partial executes once");
            var d3 = ec.ObservePartial("帮我播放这个视频，然后你帮我盯着画面吧", 1, true, t0.AddMilliseconds(220), cursor);
            Check(d3.Action == EarlyClauseAction.None, "3rd duplicate partial does not re-execute");
            var fin = ec.ConsumeFinal("帮我播放这个视频，然后你帮我盯着画面。", 1);
            Check(fin.WasDispatched && !fin.MustCancelEarly && fin.DispatchedClause == "帮我播放这个视频" &&
                fin.Remainder == "你帮我盯着画面。", "final strips consumed prefix and preserves tail: '" + fin.Remainder + "'");
            var finDup = ec.ConsumeFinal("帮我播放这个视频，然后你帮我盯着画面。", 1);
            Check(!finDup.WasDispatched, "second ConsumeFinal is inert");

            // Revision cancels prep/action and poisons turn
            var ecRev = new EarlyClauseCoordinator();
            Check(ecRev.ObservePartial("帮我播放这个视频，然后你帮我盯", 2, true, t0, cursor).Action == EarlyClauseAction.Prepare, "prep before revision");
            Check(ecRev.ObservePartial("播放……不对，先别播放", 2, true, t0.AddMilliseconds(80), cursor).Action == EarlyClauseAction.Cancel, "revision cancels prep");
            Check(ecRev.ObservePartial("帮我播放这个视频，然后你帮我盯着画面", 2, true, t0.AddMilliseconds(160), cursor).Action == EarlyClauseAction.None, "poisoned turn never revives");

            // Voiceprint/guide disabled -> never executes early; conditional/irreversible -> never executes early
            var ecGuard = new EarlyClauseCoordinator();
            Check(ecGuard.ObservePartial("帮我播放这个视频，然后你帮我盯着画面", 3, false, t0, cursor).Action == EarlyClauseAction.None &&
                ecGuard.ObservePartial("帮我播放这个视频，然后你帮我盯着画面", 3, false, t0.AddMilliseconds(80), cursor).Action == EarlyClauseAction.None,
                "voiceprint/guide guard blocks early partial execution");
            Check(ecGuard.ObservePartial("如果没登录就打开，然后看画面", 4, true, t0, cursor).Action == EarlyClauseAction.None &&
                ecGuard.ObservePartial("帮我发送消息，然后盯着画面", 5, true, t0, cursor).Action == EarlyClauseAction.None,
                "conditional and irreversible clauses never early-execute");
            Check(PlaybackCommand.Parse("帮我播放这个视频") != null &&
                PlaybackCommand.Parse("帮我播放这个视频").Kind == PlaybackCommand.Mode.Play,
                "PlaybackCommand recognizes 帮我播放这个视频 as Play");

            // 3. Soft-pause vs hard-pause LiveDispatchGate
            var gate = new LiveDispatchGate();
            int gen0 = gate.Generation;
            gate.SoftPause();
            Check(gate.IsSoftPaused && gate.Generation == gen0, "SoftPause does not bump generation");
            gate.EscalateSoftPauseToHardInvalidation();
            Check(gate.IsHardPaused && gate.Generation == gen0 + 1, "Escalate promotes to HardPaused + bumps generation");
            gate.ResumeSoftPause();
            Check(gate.IsHardPaused, "ResumeSoftPause NEVER clears HardPaused");

            // 4. Dangling conditions, pure exclamations & multi-char corrections
            Check(SpeechConditionGuard.IsPureExclamation("哎呀") && SpeechConditionGuard.IsPureExclamation("哈哈哈") &&
                !SpeechConditionGuard.IsPureExclamation("好") && !SpeechConditionGuard.IsPureExclamation("停"), "pure exclamation filter");
            Check(SpeechConditionGuard.IsDanglingCondition("当画面出现绿色按钮的时候") &&
                !SpeechConditionGuard.IsDanglingCondition("打开倒计时") &&
                !SpeechConditionGuard.IsDanglingCondition("查看实时天气") &&
                !SpeechConditionGuard.IsDanglingCondition("24小时营业"), "dangling condition vs compound 时 nouns");
            Check(SpeechConditionGuard.MergeDanglingConditionIfNeeded("等下载完", "就打开它") == "等下载完，就打开它", "0ms dangling merge");
            Check(!SpeechConditionGuard.IsCorrectionIntent("搜索重庆天气") &&
                !SpeechConditionGuard.IsCorrectionIntent("修改文档") &&
                !SpeechConditionGuard.IsCorrectionIntent("切换标签页") &&
                SpeechConditionGuard.IsCorrectionIntent("换成另一个"), "multi-char correction guard");

            // 5. Conditional wait budget, short-wait RTT, 2nd-click toggle warning, cooldown exemption & busy-control settle
            var pg2 = new ProgressGuard();
            DateTime wt = DateTime.UtcNow;
            for (int i = 0; i < 15; i++) Check(pg2.RecordConditionalWaitPoll(wt.AddSeconds(i)) == null, "conditional wait poll " + i);
            Check(pg2.RecordConditionalWaitPoll(wt.AddSeconds(16)) != null, "16th conditional wait poll exceeds budget");
            Check(ProgressGuard.RemainingShortWaitMs(800, 300, false) == 500 &&
                ProgressGuard.RemainingShortWaitMs(800, 900, false) == 0 &&
                ProgressGuard.RemainingShortWaitMs(800, 100, true) == 0, "RemainingShortWaitMs RTT subtraction");
            Check(pg2.ToggleRepeatWarningIfNeeded(1, new IntPtr(1), new Point(200, 200), "chrome", "Button", "播放", "播视频") == null, "1st click no warning");
            Check(pg2.ToggleRepeatWarningIfNeeded(1, new IntPtr(1), new Point(205, 205), "chrome", "Button", "播放", "播视频") != null, "2nd click emits one-shot toggle warning");
            Check(pg2.ToggleRepeatWarningIfNeeded(1, new IntPtr(1), new Point(205, 205), "chrome", "Button", "播放", "播视频") == null, "3rd click does not spam");
            Check(pg2.ToggleRepeatWarningIfNeeded(1, new IntPtr(1), new Point(200, 200), "Calculator", "Button", "5", "算") == null &&
                pg2.ToggleRepeatWarningIfNeeded(1, new IntPtr(1), new Point(200, 200), "Calculator", "Button", "5", "算") == null, "Calculator excluded from toggle warning");
            // 1-shot cooldown-transient exemption on disabled control
            Check(!pg2.RecordIneffectiveClick(1, new IntPtr(9), new Point(300, 300), null, RiskLevel.Low, "Button", "下一步", true, false), "1st disabled-control miss exempt");
            Check(pg2.RecordIneffectiveClick(1, new IntPtr(9), new Point(300, 300), null, RiskLevel.Low, "Button", "下一步", true, false), "2nd consecutive miss recorded");
            int polls = 0, waited;
            var sRes = ProgressGuard.SettleWhileDisabledControl(() => ++polls < 3, () => false, CancellationToken.None, out waited, 10, 15, 200);
            Check(sRes == SettleDisabledOutcome.Reenabled && waited > 0, "SettleWhileDisabledControl re-enables cleanly");

            // 6. FastBurstCycleDetector (3-step visual reversion, 5/12 ceilings, Carbon window scrub)
            var cd = new FastBurstCycleDetector();
            byte[] sA = Enumerable.Repeat((byte)30, 64).ToArray();
            byte[] sB = Enumerable.Repeat((byte)210, 64).ToArray();
            Check(cd.Observe("click|500,500", "win1", sA, true, false) == 0, "step 1");
            Check(cd.Observe("click|500,500", "win1", sB, true, false) == 0, "step 2");
            Check(cd.Observe("click|500,500", "win1", sA, true, false) == 2, "3-step Play/Pause/Play visual reversion caught");
            cd.Observe("click|100,100", "win2", sB, true, false);
            Check(cd.RetainedVisualSampleCount == 1, "Carbon security invariant scrubbed old window samples");
            var cd2 = new FastBurstCycleDetector();
            for (int i = 1; i <= 11; i++) Check(cd2.Observe("scroll|500,500", "w", null, true, false) == 0, "monotonic non-high-risk step " + i);
            Check(cd2.Observe("scroll|500,500", "w", null, true, false) == 1, "12th monotonic non-high-risk hits ceiling");
            var cd3 = new FastBurstCycleDetector();
            for (int i = 1; i <= 4; i++) Check(cd3.Observe("click|500,500", "w", null, true, true) == 0, "high-risk step " + i);
            Check(cd3.Observe("click|500,500", "w", null, true, true) == 1, "5th high-risk hits ceiling");

            // 7. VisualTargetTracker: lazy buffer, moving sprite tracking, ambiguity, scene-cut, hollow-frame, owner-fenced release
            var ring = new TargetFrameBuffer();
            Rectangle bounds = new Rectangle(0, 0, 320, 240);

            // Lazy buffer: 0 bytes when disarmed
            Check(!ring.Push(MakeSpriteFrame(bounds, 80, 120, 0.0)) && ring.ByteCount == 0, "disarmed TargetFrameBuffer uses 0 bytes");
            ring.Arm();
            Check(ring.Push(MakeSpriteFrame(bounds, 80, 120, 0.0)) && ring.Count == 1, "armed TargetFrameBuffer accepts frames");
            ring.Disarm();
            Check(ring.Count == 0 && ring.ByteCount == 0, "Disarm frees 100% memory");

            // Tracking a moving 32x32 sprite across 4 frames (err <= 4px)
            var f0 = MakeSpriteFrame(bounds, 80, 120, 0.0);
            var vt = new AdaptiveVisualTracker(f0, new PointF(80, 120), new SizeF(36, 36), true);
            Check(vt.HasSufficientTexture, "textured sprite builds features");
            for (int k = 1; k <= 4; k++)
            {
                var fk = MakeSpriteFrame(bounds, 80 + k * 14, 120 + k * 4, k * 0.05);
                var st = vt.Step(fk);
                Check(st.Status == TrackStepStatus.Tracked &&
                    Math.Abs(st.GlobalPoint.X - (80 + k * 14)) <= 4.0f &&
                    Math.Abs(st.GlobalPoint.Y - (120 + k * 4)) <= 4.0f, "moving sprite step " + k + " err");
            }
            // Scene cut fail-closed in 2 frames
            Check(vt.Step(MakeSpriteFrame(bounds, 140, 136, 0.25, sceneCut: true)).Status == TrackStepStatus.Coast, "scene cut 1st weak -> Coast");
            Check(vt.Step(MakeSpriteFrame(bounds, 140, 136, 0.30, sceneCut: true)).Status == TrackStepStatus.Lost, "scene cut 2nd weak -> Lost");

            // Repetitive duplicate target -> Ambiguous fail-closed (wide BootstrapStep sees non-overlapping clone at +80px)
            var dupF0 = MakeSpriteFrame(bounds, 80, 120, 0.0);
            var vtDup = new AdaptiveVisualTracker(dupF0, new PointF(80, 120), new SizeF(36, 36), false);
            var dupStep = vtDup.BootstrapStep(MakeSpriteFrame(bounds, 80, 120, 0.05, duplicateAt200: true));
            Check(dupStep.Status == TrackStepStatus.Ambiguous && dupStep.SecondPeakScore > 0.85,
                "duplicate sprite ambiguity detected, got " + dupStep.Status + " second=" + dupStep.SecondPeakScore);

            // Hollow frame tracking (Layer B stability: hollow target still tracks via border features)
            var vtHollow = new AdaptiveVisualTracker(MakeSpriteFrame(bounds, 80, 120, 0.0, hollow: true), new PointF(80, 120), new SizeF(36, 36), false);
            var holStep = vtHollow.Step(MakeSpriteFrame(bounds, 94, 124, 0.05, hollow: true));
            Check(holStep.Status == TrackStepStatus.Tracked && Math.Abs(holStep.GlobalPoint.X - 94) <= 4.0f, "hollow frame border tracking");

            // Wide BootstrapStep after 0.80s jump resets velocity to 0
            var vtBoot = new AdaptiveVisualTracker(MakeSpriteFrame(bounds, 80, 120, 0.0), new PointF(80, 120), new SizeF(36, 36), false);
            var bootRes = vtBoot.BootstrapStep(MakeSpriteFrame(bounds, 170, 135, 0.80));
            Check(bootRes.Status == TrackStepStatus.Tracked && Math.Abs(bootRes.GlobalPoint.X - 170) <= 4.0f, "wide BootstrapStep re-acquires after jump");

            // Owner-fenced HeldInputState & VisualFollowController 0ms external SpeechRelease abort
            var held = new HeldInputState();
            int upCount = 0;
            Guid ownerA = Guid.NewGuid(), ownerB = Guid.NewGuid();
            Check(held.AcquirePress(ownerA, "left", new Point(10, 10)) && held.OwnsPress(ownerA), "ownerA acquires press");
            Check(!held.ReleaseOwnedPress(ownerB, b => upCount++) && upCount == 0, "stale ownerB cannot release ownerA");
            Check(held.ReleaseHeldMouseButtons(b => upCount++) && upCount == 1 && !held.HasHeldMouseButton, "voice release fires exactly 1 mouseUp");
            Check(!held.ReleaseOwnedPress(ownerA, b => upCount++) && upCount == 1, "no double mouseUp after voice release");

            var ctrl = new VisualFollowController();
            var held2 = new HeldInputState();
            int downCnt = 0, upCnt = 0, probeIdx = 0;
            double simClock = 0.05;
            var outcomeTask = ctrl.RunAsync(
                MakeSpriteFrame(bounds, 80, 120, 0.0), null, new PointF(80, 120), new SizeF(36, 36), true, 5000, held2,
                () => {
                    probeIdx++;
                    simClock += 0.05;
                    if (probeIdx == 3) held2.ReleaseHeldMouseButtons(b => upCnt++); // 0ms external voice release!
                    return MakeSpriteFrame(bounds, 80 + probeIdx * 6, 120, simClock);
                },
                pt => { }, pt => { downCnt++; }, b => { upCnt++; }, () => simClock, CancellationToken.None);
            Check(outcomeTask.Wait(4000), "VisualFollowController terminates cleanly");
            var outcome = outcomeTask.Result;
            Check(outcome.Reason == FollowEndReason.SpeechRelease && downCnt == 1 && upCnt == 1,
                "0ms external voice release yields SpeechRelease with exactly 1 mouseDown & 1 mouseUp, got " + outcome.Reason + " down=" + downCnt + " up=" + upCnt);
        }
    }
}
