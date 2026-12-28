using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace KoePilot.Windows
{
    // Visual acceptance fixture for guide mode ("只标不点"). It uses a completely
    // self-owned screen: a dark backdrop, a mock "export" application window and
    // the real KoePilot HUD + annotation overlay. The screenshot therefore contains
    // no desktop content. A local fake vision server returns one box annotation;
    // the dispatch hook throws if guide mode ever tries to execute that action.
    internal static class GuideFixtureTests
    {
        public static int Run(string screenshotPath)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            int result = 1;
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(async () =>
            {
                string settingsPath = Path.Combine(Path.GetTempPath(), "KoePilot-guide-" + Guid.NewGuid().ToString("N") + ".dat");
                try
                {
                    using (var fast = new DualBrainTests.MockChatServer())
                    {
                        var screen = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                        var backdrop = new Window {
                            WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized,
                            ShowInTaskbar = false, ShowActivated = true, ResizeMode = ResizeMode.NoResize,
                            Title = "KoePilot guide fixture backdrop",
                            Background = new LinearGradientBrush(
                                System.Windows.Media.Color.FromRgb(13, 17, 26),
                                System.Windows.Media.Color.FromRgb(23, 30, 44), new Point(0, 0), new Point(1, 1))
                        };
                        var backdropGrid = new Grid();
                        backdropGrid.Children.Add(new TextBlock {
                            Text = "KoePilot · 引导模式（只标不点）验收画面",
                            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(92, 108, 134)),
                            FontSize = 20, FontWeight = FontWeights.SemiBold,
                            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                            Margin = new Thickness(34, 0, 0, 26)
                        });
                        backdrop.Content = backdropGrid;
                        backdrop.Show();

                        Border settingsButton, exportButton;
                        var target = MakeTargetWindow(out settingsButton, out exportButton);
                        target.Left = Math.Max(0, (screen.Width - target.Width) / 2);
                        target.Top = Math.Max(96, (screen.Height - target.Height) / 2 + 20);
                        target.Show();
                        target.UpdateLayout();
                        target.Activate();
                        await Task.Delay(350);

                        var hwnd = new WindowInteropHelper(target).Handle;
                        Drawing.Rectangle bounds = Native.Bounds(hwnd);
                        string targetTitle = target.Title;
                        Point settingsTopLeft = settingsButton.PointToScreen(new Point(0, 0));
                        Point settingsBottomRight = settingsButton.PointToScreen(new Point(settingsButton.ActualWidth, settingsButton.ActualHeight));
                        int x1 = Clamp((int)Math.Round((settingsTopLeft.X - bounds.Left) * 1000.0 / bounds.Width) - 14, 0, 1000);
                        int y1 = Clamp((int)Math.Round((settingsTopLeft.Y - bounds.Top) * 1000.0 / bounds.Height) - 14, 0, 1000);
                        int x2 = Clamp((int)Math.Round((settingsBottomRight.X - bounds.Left) * 1000.0 / bounds.Width) + 14, 0, 1000);
                        int y2 = Clamp((int)Math.Round((settingsBottomRight.Y - bounds.Top) * 1000.0 / bounds.Height) + 14, 0, 1000);
                        string answer = "{\"message\":\"点右上角的「设置」按钮，然后选择「导出 PDF」的保存位置。\",\"action\":{\"kind\":\"box\",\"x\":" +
                            x1 + ",\"y\":" + y1 + ",\"x2\":" + x2 + ",\"y2\":" + y2 + ",\"label\":\"① 点这里打开设置\"}}";
                        fast.Enqueue(answer);

                        new Preferences {
                            Url = fast.Url, Model = "guide-fixture-vision", GuideMode = true,
                            DualEnabled = false, LiveScreen = false, SchemaVersion = 2,
                            LiveUrl = "http://127.0.0.1:9/v1", LiveModel = "guide-fixture-live"
                        }.Save(settingsPath);
                        var jpeg = RealtimeTests.MakeSampleJpeg();

                        using (var controller = new PanelController(settingsPath))
                        {
                            controller.ConfirmDialog = (t, b) => true;
                            controller.CaptureTask = (edge, ct, window, goal) => new DesktopFrame {
                                Jpeg = jpeg, Window = hwnd, OriginalBounds = bounds, Bounds = bounds,
                                Title = targetTitle, ProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id,
                                Width = bounds.Width, Height = bounds.Height, Samples = new int[192 * 128]
                            };
                            controller.DispatchTask = (frame, action, ct, window) => {
                                throw new Exception("Guide mode executed a desktop action: " + action.Kind);
                            };
                            Annotation.CaptureVisibleForTest = true;
                            controller.Start();
                            Native.SetWindowDisplayAffinity(new WindowInteropHelper(controller.View).Handle, 0);
                            await Task.Delay(250);
                            var view = controller.View;
                            ((Button)view.FindName("CapsuleBody")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            ((TextBox)view.FindName("Prompt")).Text = "帮我看看导出 PDF 应该点哪里";
                            ((Button)view.FindName("Start")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            target.Activate();
                            for (int i = 0; i < 160 && !(((TextBlock)view.FindName("ReplyText")).Text ?? "").Contains("设置"); i++)
                                await Task.Delay(50);
                            string reply = ((TextBlock)view.FindName("ReplyText")).Text ?? "";
                            if (!reply.Contains("设置"))
                                throw new Exception("Guide answer did not reach the HUD: " + reply);
                            if (fast.Calls != 1)
                                throw new Exception("Expected one guide vision request, got " + fast.Calls);
                            // The annotation layer needs a moment to show and draw.
                            await Task.Delay(700);
                            CaptureScreen(screen, screenshotPath);
                            await Task.Delay(180);
                            Console.WriteLine("Guide fixture: read-only annotation displayed; no desktop action dispatched; screenshot=" + screenshotPath);
                            result = 0;
                        }
                        target.Close();
                        backdrop.Close();
                    }
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("Guide fixture failed: " + error);
                    result = 1;
                }
                finally
                {
                    try { if (File.Exists(settingsPath)) File.Delete(settingsPath); } catch (Exception) { }
                    app.Shutdown();
                }
            }));
            app.Run();
            return result;
        }

        static int Clamp(int value, int min, int max)
        {
            return value < min ? min : value > max ? max : value;
        }

        static Window MakeTargetWindow(out Border settingsButton, out Border exportButton)
        {
            var window = new Window {
                Title = "门店素材库 · 导出演示", Width = 960, Height = 600,
                WindowStartupLocation = WindowStartupLocation.Manual, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = true, Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 19, 27))
            };
            var root = new Grid { Margin = new Thickness(30) };
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(66) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var header = new DockPanel { LastChildFill = true };
            settingsButton = new Border {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(38, 50, 70)),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(18, 10, 18, 10),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
                Child = new TextBlock { Text = "⚙  设置", Foreground = Brushes.White, FontSize = 16, FontWeight = FontWeights.SemiBold }
            };
            DockPanel.SetDock(settingsButton, Dock.Right);
            header.Children.Add(settingsButton);
            header.Children.Add(new TextBlock {
                Text = "门店素材库", Foreground = Brushes.White, FontSize = 26,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var card = new Border {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(25, 32, 45)),
                CornerRadius = new CornerRadius(18), Padding = new Thickness(42), Margin = new Thickness(0, 10, 0, 0)
            };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock {
                Text = "2026 春季新品 · 产品主图与详情页", Foreground = Brushes.White,
                FontSize = 30, FontWeight = FontWeights.SemiBold
            });
            stack.Children.Add(new TextBlock {
                Text = "选中素材后，可在右上角的「设置」里选择导出 PDF 的位置与清晰度。",
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(168, 182, 205)),
                FontSize = 18, Margin = new Thickness(0, 18, 0, 34), TextWrapping = TextWrapping.Wrap
            });
            exportButton = new Border {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(10, 132, 255)),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(28, 14, 28, 14),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = "导出 PDF", Foreground = Brushes.White, FontSize = 19, FontWeight = FontWeights.SemiBold }
            };
            stack.Children.Add(exportButton);
            card.Child = stack;
            Grid.SetRow(card, 1);
            root.Children.Add(card);
            window.Content = root;
            return window;
        }

        static void CaptureScreen(Drawing.Rectangle screen, string path)
        {
            string directory = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using (var bitmap = new Drawing.Bitmap(screen.Width, screen.Height, Drawing.Imaging.PixelFormat.Format24bppRgb))
            using (var graphics = Drawing.Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(screen.Left, screen.Top, 0, 0, screen.Size, Drawing.CopyPixelOperation.SourceCopy);
                bitmap.Save(path, Drawing.Imaging.ImageFormat.Png);
            }
        }
    }
}
