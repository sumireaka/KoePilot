using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using System.Windows.Threading;

namespace KoePilot.Windows
{
    // Deterministic 10-step benchmark fixture for P0-A / P0-C:
    // - --perf-bench [Balanced|Fast|Deliberate]: 100% non-intrusive (never steals focus or cursor).
    //   Benchmarks (1) 1920x1080 CPU capture/resize/JPEG pipeline and (2) 3x 10-step PanelController
    //   RunPlan loop with real ActionBatch streaming, Reaction settle checks, and loopback HTTP LLM.
    // - --perf-bench-live [Balanced|Fast|Deliberate]: idle-desktop WPF window live fixture.
    internal static class PerfBenchTests
    {
        static void Check(bool ok, string why)
        {
            if (!ok) throw new Exception("PerfBench: " + why);
        }

        static double Percentile(List<long> values, double p)
        {
            if (values == null || values.Count == 0) return 0;
            var sorted = values.OrderBy(v => v).ToList();
            if (sorted.Count == 1) return sorted[0];
            double rank = (p / 100.0) * (sorted.Count - 1);
            int lo = (int)Math.Floor(rank);
            int hi = Math.Min(sorted.Count - 1, lo + 1);
            double frac = rank - lo;
            return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
        }

        static double PercentileD(List<double> values, double p)
        {
            if (values == null || values.Count == 0) return 0;
            var sorted = values.OrderBy(v => v).ToList();
            if (sorted.Count == 1) return sorted[0];
            double rank = (p / 100.0) * (sorted.Count - 1);
            int lo = (int)Math.Floor(rank);
            int hi = Math.Min(sorted.Count - 1, lo + 1);
            double frac = rank - lo;
            return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
        }

        static Bitmap Make1080pCanvas(int seed)
        {
            var bmp = new Bitmap(1920, 1080, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.White);
                using (var b1 = new SolidBrush(System.Drawing.Color.FromArgb(40 + (seed * 37) % 180, 60 + (seed * 53) % 170, 90 + (seed * 71) % 150)))
                    g.FillRectangle(b1, 0, 0, 1920, 220);
                for (int i = 0; i < 8; i++)
                {
                    int c = ((i + seed) * 29) % 180;
                    using (var b = new SolidBrush(System.Drawing.Color.FromArgb(245 - c / 2, 235 - (c % 90), 210 + (c % 40))))
                        g.FillRectangle(b, 40, 240 + i * 96, 1840, 80);
                    g.DrawRectangle(Pens.DarkGray, 40, 240 + i * 96, 1840, 80);
                }
                using (var accent = new SolidBrush(System.Drawing.Color.FromArgb(30 + (seed * 67) % 210, 40 + (seed * 41) % 200, 60 + (seed * 89) % 180)))
                    g.FillRectangle(accent, 100 + (seed * 110) % 1100, 260 + (seed * 70) % 400, 520, 220);
            }
            return bmp;
        }

        static int[] MakeChangedGrid(int seed)
        {
            var grid = new int[Desktop.GridWidth * Desktop.GridHeight];
            int baseColor = unchecked((int)0xFF282828);
            for (int i = 0; i < grid.Length; i++) grid[i] = baseColor;
            int x0 = 24 + (seed * 16) % 112;
            int y0 = 24 + (seed * 8) % 72;
            for (int y = y0; y < y0 + 24; y++)
                for (int x = x0; x < x0 + 40; x++)
                    grid[y * Desktop.GridWidth + x] = ((x + y + seed) & 1) == 0 ? -1 : unchecked((int)0xFF707070);
            return grid;
        }

        internal static int RunOffline(ActionSpeed speed = ActionSpeed.Balanced, int iterations = 3)
        {
            // Part 1: Real 1920x1080 CPU image pipeline micro-benchmark (ReadPixels + Sample + ViT Resize + JPEG encode).
            var cpuTimes = new List<double>();
            using (var canvas = Make1080pCanvas(1))
            {
                var crop = new Rectangle(0, 0, canvas.Width, canvas.Height);
                int outW, outH;
                Desktop.AlignViTDimensions(canvas.Width, canvas.Height, 1600, out outW, out outH);
                // Warmup
                var dummy = Desktop.ProcessCapturedBitmapForBench(canvas, crop, outW, outH, true);
                Check(dummy != null && dummy.Jpeg != null && dummy.Jpeg.Length > 1000, "warmup encode failed");

                var sw = new Stopwatch();
                for (int i = 0; i < 20; i++)
                {
                    sw.Restart();
                    var f = Desktop.ProcessCapturedBitmapForBench(canvas, crop, outW, outH, true);
                    sw.Stop();
                    Check(f.Jpeg != null && f.Motion != null && f.Samples != null, "bench encode");
                    cpuTimes.Add(sw.Elapsed.TotalMilliseconds);
                }
            }
            Console.WriteLine(String.Format(CultureInfo.InvariantCulture,
                "PerfBench CPU-1080p (ReadPixels+Sample+ViTResize+JPEG, n={0}): P50={1:F2}ms P95={2:F2}ms",
                cpuTimes.Count, PercentileD(cpuTimes, 50), PercentileD(cpuTimes, 95)));

            // Part 2: Non-intrusive 3x 10-step RunPlan + ActionBatch + Reaction benchmark.
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var server = new TcpListener(IPAddress.Loopback, 0);
            var tempDir = Path.Combine(Path.GetTempPath(), "KoePilot-PerfOffline-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prefsPath = Path.Combine(tempDir, "bench.dat");
            server.Start();
            try
            {
                string fastUrl = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                new Preferences {
                    ActionSpeed = speed,
                    Url = fastUrl,
                    Model = "local-bench",
                    LiveScreen = false,
                    SchemaVersion = 2
                }.Save(prefsPath);

                int exitCode = 1;
                using (var controller = new PanelController(prefsPath))
                {
                    controller.ArmHardwareTakeover = false;
                    controller.Start();
                    var view = controller.View;
                    var status = (TextBlock)view.FindName("Status");

                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        try
                        {
                            var runTotals = new List<long>();
                            var stepGaps = new List<long>();
                            var captureTimes = new List<long>();
                            var dispatchTimes = new List<long>();
                            var reactionTimes = new List<long>();
                            int totalModelCalls = 0;
                            int totalDispatches = 0;
                            int totalSuccesses = 0;

                            // Pre-allocate 1920x1080 synthetic bitmaps for real CPU capture cost simulation.
                            var canvases = new Bitmap[12];
                            var grids = new int[12][];
                            for (int k = 0; k < canvases.Length; k++)
                            {
                                canvases[k] = Make1080pCanvas(k);
                                grids[k] = MakeChangedGrid(k);
                            }

                            try
                            {
                                for (int run = 0; run < iterations; run++)
                                {
                                    int frameSeq = 0;
                                    int runCalls = 0;
                                    long lastDispatchEnd = -1;
                                    var runWatch = Stopwatch.StartNew();

                                    controller.CaptureTask = (edge, ct, hwnd, goalHint) => {
                                        var cSw = Stopwatch.StartNew();
                                        int idx = Interlocked.Increment(ref frameSeq) % canvases.Length;
                                        var bmp = canvases[idx];
                                        int outW, outH;
                                        Desktop.AlignViTDimensions(bmp.Width, bmp.Height, edge, out outW, out outH);
                                        var snap = Desktop.ProcessCapturedBitmapForBench(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height), outW, outH, true);
                                        snap.CapturedForeground = IntPtr.Zero;
                                        snap.Window = IntPtr.Zero;
                                        snap.ProcessId = 4242;
                                        snap.ProcessName = "PerfFixture";
                                        snap.CapturedTitle = "PerfFixturePage";
                                        snap.Title = "屏幕 · PerfFixturePage";
                                        snap.Bounds = new Rectangle(0, 0, 1920, 1080);
                                        snap.OriginalBounds = snap.Bounds;
                                        snap.IsFullScreen = false;
                                        snap.Motion = null;
                                        snap.Controls = new List<UiaControl> {
                                            new UiaControl { Id = 1, Role = "Button", Name = "选项一", X = 120, Y = 140, W = 70, H = 40, ScreenRect = new Rectangle(200, 140, 120, 44) },
                                            new UiaControl { Id = 2, Role = "Button", Name = "选项二", X = 220, Y = 140, W = 70, H = 40, ScreenRect = new Rectangle(380, 140, 120, 44) },
                                            new UiaControl { Id = 3, Role = "Button", Name = "筛选", X = 320, Y = 140, W = 70, H = 40, ScreenRect = new Rectangle(560, 140, 120, 44) }
                                        };
                                        cSw.Stop();
                                        captureTimes.Add(cSw.ElapsedMilliseconds);
                                        return snap;
                                    };

                                    controller.DispatchTask = (snap, op, ct, hint) => {
                                        ct.ThrowIfCancellationRequested();
                                        if (lastDispatchEnd >= 0)
                                            stepGaps.Add(runWatch.ElapsedMilliseconds - lastDispatchEnd);
                                        var dSw = Stopwatch.StartNew();
                                        // Simulate deterministic Reaction settle time for this action kind + speed.
                                        bool nav = ActionTempo.Navigation(op);
                                        var origGrid = grids[frameSeq % grids.Length];
                                        var react = new Desktop.Reaction(op.Kind, origGrid, null, speed, nav);
                                        var nextGrid = grids[(frameSeq + 1) % grids.Length];
                                        int elapsed = 0;
                                        int stepMs = !nav ? 38 : (speed == ActionSpeed.Deliberate ? 58 : speed == ActionSpeed.Fast ? 25 : 50);
                                        while (elapsed < react.Limit)
                                        {
                                            elapsed += stepMs;
                                            if (react.Update(elapsed, nextGrid, false)) break;
                                        }
                                        reactionTimes.Add(elapsed);
                                        dSw.Stop();
                                        dispatchTimes.Add(dSw.ElapsedMilliseconds);
                                        Interlocked.Increment(ref totalDispatches);
                                        lastDispatchEnd = runWatch.ElapsedMilliseconds;
                                    };

                                    var runDone = new ManualResetEventSlim(false);
                                    var serverTask = Task.Run(() => {
                                        int stepIdx = 0;
                                        while (!runDone.IsSet)
                                        {
                                            if (!server.Pending()) { Thread.Sleep(4); continue; }
                                            ReadAndReply(server, req => {
                                                Thread.Sleep(15); // Deterministic 15ms loopback model RTT
                                                if (req.Contains("done_audit"))
                                                    return "{\"verdict\":\"verified\",\"evidence\":\"已完成10步任务\",\"remaining\":\"\"}";
                                                if (req.Contains("post_burst_reflection"))
                                                    return "{\"verdict\":\"progress\",\"evidence\":\"进展正常\",\"remaining\":\"继续剩余步骤\"}";
                                                int cur = Interlocked.Increment(ref stepIdx);
                                                Interlocked.Increment(ref runCalls);
                                                if (cur == 1) return "{\"message\":\"点击选项一\",\"action\":{\"kind\":\"click_element\",\"id\":1,\"label\":\"选项一\"}}";
                                                if (cur == 2) return "{\"message\":\"点击选项二\",\"action\":{\"kind\":\"click_element\",\"id\":2,\"label\":\"选项二\"}}";
                                                if (cur == 3) return "{\"message\":\"点击筛选\",\"action\":{\"kind\":\"click_element\",\"id\":3,\"label\":\"筛选\"}}";
                                                if (cur == 4) return "{\"message\":\"向下滚动1\",\"action\":{\"kind\":\"scroll\",\"x\":500,\"y\":600,\"delta\":-4}}";
                                                if (cur == 5) return "{\"message\":\"向下滚动2\",\"action\":{\"kind\":\"scroll\",\"x\":500,\"y\":600,\"delta\":-4}}";
                                                if (cur == 6) return "{\"message\":\"向上滚动\",\"action\":{\"kind\":\"scroll\",\"x\":500,\"y\":600,\"delta\":4}}";
                                                if (cur == 7) return "{\"message\":\"翻页1\",\"action\":{\"kind\":\"key\",\"key\":\"pagedown\"}}";
                                                if (cur == 8) return "{\"message\":\"翻页2\",\"action\":{\"kind\":\"key\",\"key\":\"pagedown\"}}";
                                                if (cur == 9) return "{\"message\":\"点击结果\",\"action\":{\"kind\":\"click\",\"x\":450,\"y\":350,\"label\":\"结果项\"}}";
                                                if (cur == 10) return "{\"message\":\"输入备注\",\"action\":{\"kind\":\"type\",\"text\":\"性能测试\"}}";
                                                return "{\"message\":\"10步任务完成\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"已完成10步导航和输入\"}}";
                                            });
                                        }
                                    });

                                    controller.LaunchAutoGoal("在测试页依次筛选并翻页记录性能测试");
                                    for (int w = 0; w < 300; w++)
                                    {
                                        var cp = controller.TaskState.Current;
                                        if (cp != null && cp.Phase != LiveTaskPhase.Running && status.Text != "自动操控中") break;
                                        await Task.Delay(30);
                                    }
                                    runWatch.Stop();
                                    runDone.Set();
                                    await serverTask;

                                    Check(controller.TaskState.Current != null &&
                                        controller.TaskState.Current.Phase == LiveTaskPhase.Completed,
                                        "offline run " + (run + 1) + " failed: " +
                                        (controller.TaskState.Current == null ? "null" : controller.TaskState.Current.Phase + " " + controller.TaskState.Current.Result));
                                    totalSuccesses++;
                                    totalModelCalls += runCalls;
                                    runTotals.Add(runWatch.ElapsedMilliseconds);
                                }

                                Console.WriteLine(String.Format(CultureInfo.InvariantCulture,
                                    "PerfBench OFFLINE [{0}] runs={1} success={2}/{1} dispatches={3} modelCalls={4}\n" +
                                    "  RunTotal    ms: P50={5:F1} P95={6:F1}\n" +
                                    "  StepGap     ms: P50={7:F1} P95={8:F1} (n={9})\n" +
                                    "  CaptureCPU  ms: P50={10:F1} P95={11:F1} (n={12})\n" +
                                    "  ReactionSim ms: P50={13:F1} P95={14:F1} (n={15})",
                                    speed, iterations, totalSuccesses, totalDispatches, totalModelCalls,
                                    Percentile(runTotals, 50), Percentile(runTotals, 95),
                                    Percentile(stepGaps, 50), Percentile(stepGaps, 95), stepGaps.Count,
                                    Percentile(captureTimes, 50), Percentile(captureTimes, 95), captureTimes.Count,
                                    Percentile(reactionTimes, 50), Percentile(reactionTimes, 95), reactionTimes.Count));
                                exitCode = 0;
                            }
                            finally
                            {
                                for (int k = 0; k < canvases.Length; k++)
                                    if (canvases[k] != null) canvases[k].Dispose();
                            }
                        }
                        catch (Exception ex) { Console.Error.WriteLine(ex); }
                        finally { app.Shutdown(exitCode); }
                    }));
                    return app.Run();
                }
            }
            finally
            {
                server.Stop();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception) { }
            }
        }

        // Idle-desktop live 10-step WPF fixture (--perf-bench-live).
        internal static int RunLive(ActionSpeed speed = ActionSpeed.Balanced, int iterations = 2)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var server = new TcpListener(IPAddress.Loopback, 0);
            var tempDir = Path.Combine(Path.GetTempPath(), "KoePilot-PerfLive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prefsPath = Path.Combine(tempDir, "bench.dat");
            server.Start();
            try
            {
                string fastUrl = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/v1";
                new Preferences {
                    ActionSpeed = speed, Url = fastUrl, Model = "qwen-local-bench", LiveScreen = false, SchemaVersion = 2
                }.Save(prefsPath);

                int buttonClicks = 0, expectedClicks = 0, misclicks = 0, searchSubmits = 0;
                var banner = new Border {
                    Height = 110, Background = WpfBrushes.DarkSlateBlue, Padding = new Thickness(24),
                    Child = new TextBlock { Text = "初始页面", FontSize = 30, Foreground = WpfBrushes.White, VerticalAlignment = VerticalAlignment.Center }
                };
                var bannerText = (TextBlock)banner.Child;
                WpfBrush[] palette = { WpfBrushes.DarkSlateBlue, WpfBrushes.Teal, WpfBrushes.DarkOliveGreen, WpfBrushes.SaddleBrown, WpfBrushes.Indigo, WpfBrushes.DarkCyan };
                int colorIdx = 0;
                Action<string> paintState = label => {
                    colorIdx = (colorIdx + 1) % palette.Length;
                    banner.Background = palette[colorIdx];
                    bannerText.Text = label + " · #" + colorIdx;
                };
                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 16, 24, 12) };
                Func<string, Button> makeBtn = name => {
                    var b = new Button { Content = name, Width = 140, Height = 46, FontSize = 18, Margin = new Thickness(0, 0, 16, 0) };
                    b.Click += delegate { buttonClicks++; paintState("已点击 " + name + " (" + buttonClicks + ")"); };
                    return b;
                };
                var btnOpt1 = makeBtn("选项一");
                var btnOpt2 = makeBtn("选项二");
                var btnFilter = makeBtn("筛选");
                var btnDanger = new Button { Content = "误触区", Width = 120, Height = 46, FontSize = 16, Background = WpfBrushes.MistyRose };
                btnDanger.Click += delegate { misclicks++; };
                btnRow.Children.Add(btnOpt1); btnRow.Children.Add(btnOpt2); btnRow.Children.Add(btnFilter); btnRow.Children.Add(btnDanger);

                var searchBox = new TextBox { Width = 360, Height = 48, FontSize = 20, Margin = new Thickness(24, 8, 24, 8), VerticalContentAlignment = VerticalAlignment.Center };
                System.Windows.Automation.AutomationProperties.SetName(searchBox, "站内搜索框");
                var searchResult = new TextBlock { FontSize = 24, Margin = new Thickness(24, 4, 24, 12), Foreground = WpfBrushes.DarkGreen, Text = "等待搜索" };
                searchBox.PreviewKeyDown += (s, ke) => {
                    if (ke.Key == System.Windows.Input.Key.Enter)
                    {
                        searchSubmits++;
                        searchResult.Text = "搜索结果：" + searchBox.Text + " (#" + searchSubmits + ")";
                        paintState("搜索完成：" + searchBox.Text);
                    }
                };
                var listPanel = new StackPanel();
                for (int r = 1; r <= 30; r++)
                    listPanel.Children.Add(new Border {
                        Height = 76, Margin = new Thickness(24, 4, 24, 4), Padding = new Thickness(16),
                        Background = r % 2 == 0 ? WpfBrushes.AliceBlue : WpfBrushes.Beige, BorderBrush = WpfBrushes.Gray, BorderThickness = new Thickness(1),
                        Child = new TextBlock { Text = "列表条目 " + r + " — 导航测试内容", FontSize = 22 }
                    });
                var scroller = new ScrollViewer { Height = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Visible, Content = listPanel, Focusable = true };
                var root = new StackPanel { Background = WpfBrushes.White };
                root.Children.Add(banner); root.Children.Add(btnRow); root.Children.Add(searchBox); root.Children.Add(searchResult); root.Children.Add(scroller);
                var win = new Window {
                    Title = "KoePilot Perf Fixture", WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized,
                    Left = 0, Top = 0, Background = WpfBrushes.White, Content = root
                };
                win.Show(); win.Activate();

                int exitCode = 1;
                using (var controller = new PanelController(prefsPath))
                {
                    var handle = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                    controller.Start();
                    var status = (TextBlock)controller.View.FindName("Status");
                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () => {
                        try
                        {
                            await Task.Delay(250);
                            win.Activate(); Desktop.BringWindowToFront(handle);
                            await Task.Delay(150);
                            var screenBounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
                            Func<FrameworkElement, System.Drawing.Point> normCenter = el => {
                                System.Windows.Point tl = el.PointToScreen(new System.Windows.Point(0, 0));
                                System.Windows.Point br = el.PointToScreen(new System.Windows.Point(el.ActualWidth, el.ActualHeight));
                                return new System.Drawing.Point(
                                    (int)Math.Round(((tl.X + br.X) / 2.0 - screenBounds.Left) * 1000.0 / (screenBounds.Width - 1)),
                                    (int)Math.Round(((tl.Y + br.Y) / 2.0 - screenBounds.Top) * 1000.0 / (screenBounds.Height - 1)));
                            };
                            var runTotals = new List<long>();
                            var stepGaps = new List<long>();
                            var dispatchTimes = new List<long>();
                            for (int run = 0; run < iterations; run++)
                            {
                                searchBox.Clear(); scroller.ScrollToTop(); paintState("实测轮次 " + (run + 1));
                                win.Activate(); Desktop.BringWindowToFront(handle); await Task.Delay(120);
                                var boxPt = normCenter(searchBox); var scrollPt = normCenter(scroller);
                                var b1Pt = normCenter(btnOpt1); var b2Pt = normCenter(btnOpt2); var b3Pt = normCenter(btnFilter);
                                expectedClicks += 3;
                                long lastEnd = -1;
                                var watch = Stopwatch.StartNew();
                                controller.DispatchTask = (frame, action, token, hint) => {
                                    if (lastEnd >= 0) stepGaps.Add(watch.ElapsedMilliseconds - lastEnd);
                                    var dsw = Stopwatch.StartNew();
                                    Desktop.ExecuteAuto(frame, action, token, handle);
                                    dsw.Stop();
                                    dispatchTimes.Add(dsw.ElapsedMilliseconds);
                                    lastEnd = watch.ElapsedMilliseconds;
                                };
                                var done = new ManualResetEventSlim(false);
                                var srv = Task.Run(() => {
                                    int sIdx = 0;
                                    while (!done.IsSet)
                                    {
                                        if (!server.Pending()) { Thread.Sleep(4); continue; }
                                        ReadAndReply(server, req => {
                                            Thread.Sleep(15);
                                            if (req.Contains("done_audit")) return "{\"verdict\":\"verified\",\"evidence\":\"已完成\",\"remaining\":\"\"}";
                                            if (req.Contains("post_burst_reflection")) return "{\"verdict\":\"progress\",\"evidence\":\"推进中\",\"remaining\":\"最后一步\"}";
                                            int cur = Interlocked.Increment(ref sIdx);
                                            if (cur == 1) return ClickElementOrPoint(req, "选项一", b1Pt);
                                            if (cur == 2) return ClickElementOrPoint(req, "选项二", b2Pt);
                                            if (cur == 3) return ClickElementOrPoint(req, "筛选", b3Pt);
                                            if (cur == 4) return "{\"message\":\"向下滚动1\",\"action\":{\"kind\":\"scroll\",\"x\":" + scrollPt.X + ",\"y\":" + scrollPt.Y + ",\"delta\":-4}}";
                                            if (cur == 5) return "{\"message\":\"向下滚动2\",\"action\":{\"kind\":\"scroll\",\"x\":" + scrollPt.X + ",\"y\":" + scrollPt.Y + ",\"delta\":-4}}";
                                            if (cur == 6) return "{\"message\":\"向上滚动\",\"action\":{\"kind\":\"scroll\",\"x\":" + scrollPt.X + ",\"y\":" + scrollPt.Y + ",\"delta\":4}}";
                                            if (cur == 7) return "{\"message\":\"输入并回车\",\"steps\":[{\"kind\":\"click\",\"x\":" + boxPt.X + ",\"y\":" + boxPt.Y + "},{\"kind\":\"type\",\"text\":\"性能测试\"},{\"kind\":\"key\",\"key\":\"enter\"}]}";
                                            if (cur == 8) return "{\"message\":\"再滚动\",\"action\":{\"kind\":\"scroll\",\"x\":" + scrollPt.X + ",\"y\":" + scrollPt.Y + ",\"delta\":-4}}";
                                            return "{\"message\":\"完成\",\"action\":{\"kind\":\"done\",\"completion\":\"verified\",\"evidence\":\"已完成\"}}";
                                        });
                                    }
                                });
                                controller.LaunchAutoGoal("在测试窗口中依次筛选并搜索性能测试");
                                for (int w = 0; w < 300; w++)
                                {
                                    var cp = controller.TaskState.Current;
                                    if (cp != null && cp.Phase != LiveTaskPhase.Running && status.Text != "自动操控中") break;
                                    await Task.Delay(50);
                                }
                                watch.Stop(); done.Set(); await srv;
                                Check(controller.TaskState.Current != null && controller.TaskState.Current.Phase == LiveTaskPhase.Completed, "live run failed");
                                runTotals.Add(watch.ElapsedMilliseconds);
                            }
                            Check(misclicks == 0 && buttonClicks == expectedClicks && searchSubmits == iterations, "live verification mismatch");
                            Console.WriteLine(String.Format(CultureInfo.InvariantCulture,
                                "PerfBench LIVE [{0}] runs={1} misclicks={2} RunTotal P50={3:F1}ms P95={4:F1}ms StepGap P50={5:F1}ms Dispatch P50={6:F1}ms",
                                speed, iterations, misclicks, Percentile(runTotals, 50), Percentile(runTotals, 95),
                                Percentile(stepGaps, 50), Percentile(dispatchTimes, 50)));
                            exitCode = 0;
                        }
                        catch (Exception ex) { Console.Error.WriteLine(ex); }
                        finally { win.Close(); app.Shutdown(exitCode); }
                    }));
                    return app.Run();
                }
            }
            finally
            {
                server.Stop();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception) { }
            }
        }

        static string ClickElementOrPoint(string requestBody, string label, System.Drawing.Point fallback)
        {
            var m = System.Text.RegularExpressions.Regex.Match(requestBody ?? "", @"#(\d+)\[Button\][“""]?" + System.Text.RegularExpressions.Regex.Escape(label));
            if (m.Success)
                return "{\"message\":\"点击" + label + "\",\"action\":{\"kind\":\"click_element\",\"id\":" + m.Groups[1].Value + ",\"label\":\"" + label + "\"}}";
            return "{\"message\":\"点击" + label + "\",\"action\":{\"kind\":\"click\",\"x\":" + fallback.X + ",\"y\":" + fallback.Y + ",\"label\":\"" + label + "\"}}";
        }

        static string ReadAndReply(TcpListener server, Func<string, string> makeContent)
        {
            using (var peer = server.AcceptTcpClient())
            using (var stream = peer.GetStream())
            {
                var reader = new StreamReader(stream, Encoding.GetEncoding(28591), false, 1024, true);
                int len = 0;
                string line;
                while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        len = Int32.Parse(line.Substring(15).Trim(), CultureInfo.InvariantCulture);
                var chars = new char[len];
                int read = 0;
                while (read < len)
                {
                    int got = reader.ReadBlock(chars, read, len - read);
                    if (got <= 0) break;
                    read += got;
                }
                string body = Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes(chars, 0, read));
                string content = makeContent(body);
                string json = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(
                    new { choices = new[] { new { finish_reason = "stop", message = new { content = content } } } });
                byte[] resp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                    Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
                stream.Write(resp, 0, resp.Length);
                return body;
            }
        }
    }
}
