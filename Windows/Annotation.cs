using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using RectI = System.Drawing.Rectangle;

namespace KoePilot.Windows
{
    // A separate click-through layered window, placed in physical monitor coordinates.
    internal sealed class Annotation : IDisposable
    {
        // Visual acceptance fixtures only. Production keeps the overlay out of
        // screenshots and screen recordings.
        internal static bool CaptureVisibleForTest = false;
        readonly Window layer;
        readonly DispatcherTimer timer;
        readonly Canvas canvas;
        IntPtr target;
        RectI original;
        RectI currentArea;
        readonly IntPtr panel;
        Brush ink;
        bool disposed;
        public Annotation(IntPtr panel, IntPtr target, RectI original, RectI area, AgentAction action)
        {
            this.panel = panel;
            canvas = new Canvas { IsHitTestVisible = false };
            layer = new Window {
                Width = 1, Height = 1, Left = 0, Top = 0, ShowActivated = false, Topmost = true,
                ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None,
                AllowsTransparency = true, Background = Brushes.Transparent, Content = canvas,
                IsHitTestVisible = false, Focusable = false
            };
            layer.SourceInitialized += delegate {
                var handle = new WindowInteropHelper(layer).Handle;
                int style = Native.GetWindowLong(handle, -20);
                Native.SetWindowLong(handle, -20, style | 0x20 | 0x80 | 0x08000000);
                if (!CaptureVisibleForTest) Native.SetWindowDisplayAffinity(handle, 0x00000011);
            };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            timer.Tick += Watch;
            Update(target, original, area, action);
        }

        internal bool IsDisposed { get { return disposed; } }

        internal void Update(IntPtr target, RectI original, RectI area, AgentAction action)
        {
            if (disposed) return;
            this.target = target;
            this.original = original;
            ink = new SolidColorBrush(Policy.Active(action) ? Color.FromRgb(192, 77, 5) : Color.FromRgb(6, 96, 226));
            canvas.Children.Clear();
            bool needShow = !layer.IsVisible;
            bool areaChanged = currentArea != area || needShow;
            if (needShow) layer.Show();
            var hwnd = new WindowInteropHelper(layer).Handle;
            var source = PresentationSource.FromVisual(layer);
            double sx = 1.0, sy = 1.0;
            if (source != null && source.CompositionTarget != null)
            {
                var scale = source.CompositionTarget.TransformFromDevice;
                sx = scale.M11;
                sy = scale.M22;
            }
            double w = area.Width * sx;
            double h = area.Height * sy;
            if (areaChanged)
            {
                currentArea = area;
                Native.SetWindowPos(hwnd, new IntPtr(-1), area.Left, area.Top, area.Width, area.Height, 0x10);
                layer.Width = w;
                layer.Height = h;
                Native.SetWindowPos(hwnd, new IntPtr(-1), area.Left, area.Top, area.Width, area.Height, 0x10);
            }
            Draw(canvas, w, h, action, ink);
            timer.Start();
        }

        internal void Hide()
        {
            if (disposed) return;
            timer.Stop();
            canvas.Children.Clear();
        }

        void Watch(object sender, EventArgs args)
        {
            if (target == IntPtr.Zero) return;
            IntPtr fg = Desktop.Foreground();
            if ((fg != panel && fg != target) || Native.IsIconic(target) ||
                !Native.IsWindowVisible(target) || Native.Bounds(target) != original) Dispose();
        }

        internal static void Draw(Canvas c, double width, double height, AgentAction a, Brush accent)
        {
            double x = a.X * (width - 1) / 1000, y = a.Y * (height - 1) / 1000;
            double x2 = a.X2 * (width - 1) / 1000, y2 = a.Y2 * (height - 1) / 1000;
            double labelX = x, labelY = y + 26;
            Geometry g;
            if (a.Kind == "box")
            {
                g = new RectangleGeometry(new Rect(new Point(x,y), new Point(x2,y2)), 8, 8);
                labelX = (x + x2) / 2;
                labelY = Math.Max(y, y2) + 9;
            }
            else if (a.Kind == "arrow" || a.Kind == "drag")
            {
                double angle = Math.Atan2(y2 - y, x2 - x);
                var group = new GeometryGroup();
                group.Children.Add(new LineGeometry(new Point(x,y), new Point(x2,y2)));
                foreach (double a1 in new[] { angle - 0.54, angle + 0.54 })
                    group.Children.Add(new LineGeometry(new Point(x2,y2),
                        new Point(x2 - 16 * Math.Cos(a1), y2 - 16 * Math.Sin(a1))));
                g = group;
            }
            else g = new EllipseGeometry(new Point(x,y), 17, 17);
            c.Children.Add(new Path { Data = g, Stroke = Brushes.White, StrokeThickness = 6, StrokeLineJoin = PenLineJoin.Round });
            c.Children.Add(new Path { Data = g, Stroke = accent, StrokeThickness = 3, StrokeLineJoin = PenLineJoin.Round });
            // Click ripple around real pointer actions. It is purely visual and
            // click-through; the real system pointer still performs the input.
            if (a.Kind == "click" || a.Kind == "double_click" || a.Kind == "right_click")
            {
                for (int ringIndex = 0; ringIndex < 2; ringIndex++)
                {
                    var ring = new Ellipse {
                        Width = 34, Height = 34, Stroke = accent, StrokeThickness = 2.5,
                        Opacity = 0, IsHitTestVisible = false, RenderTransformOrigin = new Point(0.5, 0.5),
                        RenderTransform = new ScaleTransform(0.6, 0.6)
                    };
                    Canvas.SetLeft(ring, x - 17);
                    Canvas.SetTop(ring, y - 17);
                    c.Children.Add(ring);
                    var scale = (ScaleTransform)ring.RenderTransform;
                    var growX = new DoubleAnimation(0.6, 2.3, TimeSpan.FromMilliseconds(540)) {
                        BeginTime = TimeSpan.FromMilliseconds(170 * ringIndex),
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    };
                    var growY = new DoubleAnimation(0.6, 2.3, TimeSpan.FromMilliseconds(540)) {
                        BeginTime = TimeSpan.FromMilliseconds(170 * ringIndex),
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    };
                    var fade = new DoubleAnimation(0.7, 0.0, TimeSpan.FromMilliseconds(540)) {
                        BeginTime = TimeSpan.FromMilliseconds(170 * ringIndex)
                    };
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, growX);
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, growY);
                    ring.BeginAnimation(UIElement.OpacityProperty, fade);
                }
            }
            string text = a.Label;
            if (String.IsNullOrWhiteSpace(text)) text = Policy.Active(a) ? "待确认" : "看这里";
            var tag = new Border {
                Background = accent, CornerRadius = new CornerRadius(8), Padding = new Thickness(11,6,11,6),
                Child = new TextBlock { Text = text, Foreground = Brushes.White, FontFamily = new FontFamily("Microsoft YaHei UI"),
                    FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = Math.Max(20, Math.Min(280, width - 32)) }
            };
            tag.Measure(new Size(Double.PositiveInfinity, Double.PositiveInfinity));
            if (labelY + tag.DesiredSize.Height > height) labelY = y - tag.DesiredSize.Height - 22;
            Canvas.SetLeft(tag, Math.Max(3, Math.Min(width - tag.DesiredSize.Width - 3, labelX - tag.DesiredSize.Width / 2)));
            Canvas.SetTop(tag, Math.Max(2, labelY));
            c.Children.Add(tag);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            canvas.Children.Clear();
            try { layer.Close(); } catch (Exception) { }
        }
    }

    // Floating translucent checklist/summary card + optional screen highlight box
    // (inspired by SayHand v0.2.0 autonomous research overlay). Shown in the top-right
    // corner without stealing keyboard focus; click '×' or wait for auto-hide.
    internal sealed class SummaryCardOverlay : IDisposable
    {
        readonly Window cardWindow;
        readonly Window highlightWindow;
        readonly DispatcherTimer autoHide;
        bool disposed;

        internal static string[] BuildPoints(AgentAction action, string message, IList<string> notes)
        {
            var raw = new System.Collections.Generic.List<string>();
            if (action != null && action.SummaryPoints != null && action.SummaryPoints.Length > 0)
            {
                raw.AddRange(action.SummaryPoints);
            }
            else if (action != null && action.Proofs != null && action.Proofs.Length >= 2)
            {
                raw.AddRange(action.Proofs);
            }
            else if (action != null && action.Outcomes != null && action.Outcomes.Length >= 2)
            {
                raw.AddRange(action.Outcomes);
            }
            else if (notes != null && notes.Count >= 2)
            {
                raw.AddRange(notes);
            }
            else if (action != null && action.Highlight != null && !String.IsNullOrWhiteSpace(message))
            {
                raw.Add(message);
            }

            var clean = new System.Collections.Generic.List<string>();
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < raw.Count && clean.Count < 6; i++)
            {
                string line = Timeline.Redact((raw[i] ?? "").Trim(), 120);
                if (line.Length == 0 || Vision.UnsafeDisplay(line, false)) continue;
                if (seen.Add(line)) clean.Add(line);
            }
            return clean.ToArray();
        }

        internal SummaryCardOverlay(RectI monitorBounds, string[] points, int[] highlightNorm, bool awaitingConfirmation, int autoHideSeconds = 25)
        {
            if (points == null || points.Length == 0)
                throw new ArgumentException("points cannot be empty", "points");

            // Optional click-through yellow highlight box around referenced screen evidence.
            if (highlightNorm != null && highlightNorm.Length == 4 &&
                highlightNorm[2] > highlightNorm[0] && highlightNorm[3] > highlightNorm[1])
            {
                var hCanvas = new Canvas { IsHitTestVisible = false };
                highlightWindow = new Window {
                    Width = 1, Height = 1, Left = 0, Top = 0, ShowActivated = false, Topmost = true,
                    ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None,
                    AllowsTransparency = true, Background = Brushes.Transparent, Content = hCanvas,
                    IsHitTestVisible = false, Focusable = false
                };
                highlightWindow.SourceInitialized += delegate {
                    var handle = new WindowInteropHelper(highlightWindow).Handle;
                    int style = Native.GetWindowLong(handle, -20);
                    Native.SetWindowLong(handle, -20, style | 0x20 | 0x80 | 0x08000000);
                    if (!Annotation.CaptureVisibleForTest) Native.SetWindowDisplayAffinity(handle, 0x00000011);
                };
                highlightWindow.Show();
                var hwndH = new WindowInteropHelper(highlightWindow).Handle;
                Native.SetWindowPos(hwndH, new IntPtr(-1), monitorBounds.Left, monitorBounds.Top, monitorBounds.Width, monitorBounds.Height, 0x10);
                var scaleH = PresentationSource.FromVisual(highlightWindow).CompositionTarget.TransformFromDevice;
                double wH = monitorBounds.Width * scaleH.M11;
                double hH = monitorBounds.Height * scaleH.M22;
                highlightWindow.Width = wH;
                highlightWindow.Height = hH;
                Native.SetWindowPos(hwndH, new IntPtr(-1), monitorBounds.Left, monitorBounds.Top, monitorBounds.Width, monitorBounds.Height, 0x10);
                double x1 = highlightNorm[0] * (wH - 1) / 1000.0;
                double y1 = highlightNorm[1] * (hH - 1) / 1000.0;
                double x2 = highlightNorm[2] * (wH - 1) / 1000.0;
                double y2 = highlightNorm[3] * (hH - 1) / 1000.0;
                var rectGeom = new RectangleGeometry(new Rect(new Point(x1, y1), new Point(x2, y2)), 8, 8);
                hCanvas.Children.Add(new Path { Data = rectGeom, Stroke = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), StrokeThickness = 5 });
                hCanvas.Children.Add(new Path { Data = rectGeom, Stroke = new SolidColorBrush(Color.FromRgb(250, 204, 21)), StrokeThickness = 3 });
            }

            // Floating dark checklist card (top-right corner, non-activating, click '×' to close).
            var stack = new StackPanel { Orientation = Orientation.Vertical };
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var closeBtn = new Button {
                Content = "×", Width = 22, Height = 22, FontSize = 14, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand, Focusable = false
            };
            closeBtn.Click += delegate { Dispose(); };
            DockPanel.SetDock(closeBtn, Dock.Right);
            header.Children.Add(closeBtn);

            var statusDot = new Ellipse {
                Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0),
                Fill = new SolidColorBrush(awaitingConfirmation ? Color.FromRgb(245, 158, 11) : Color.FromRgb(52, 211, 153))
            };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(statusDot);
            titleRow.Children.Add(new TextBlock {
                Text = awaitingConfirmation ? "已核实要点 · 待你确认" : "KoePilot 核实要点",
                Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                FontFamily = new FontFamily("Microsoft YaHei UI"), FontWeight = FontWeights.SemiBold, FontSize = 13
            });
            header.Children.Add(titleRow);
            stack.Children.Add(header);

            foreach (string pt in points)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2.5, 0, 2.5) };
                var bullet = new TextBlock {
                    Text = "•", Margin = new Thickness(0, 0, 7, 0),
                    Foreground = new SolidColorBrush(awaitingConfirmation ? Color.FromRgb(251, 191, 36) : Color.FromRgb(96, 165, 250)),
                    FontFamily = new FontFamily("Microsoft YaHei UI"), FontWeight = FontWeights.Bold, FontSize = 13
                };
                DockPanel.SetDock(bullet, Dock.Left);
                row.Children.Add(bullet);
                row.Children.Add(new TextBlock {
                    Text = pt, TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
                    FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 13, LineHeight = 19
                });
                stack.Children.Add(row);
            }

            var border = new Border {
                Background = new SolidColorBrush(Color.FromArgb(232, 22, 24, 30)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 11, 12, 12),
                MaxWidth = 340,
                Child = stack
            };

            cardWindow = new Window {
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowActivated = false, Topmost = true, ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None,
                AllowsTransparency = true, Background = Brushes.Transparent,
                Content = border, Focusable = false
            };
            cardWindow.SourceInitialized += delegate {
                var handle = new WindowInteropHelper(cardWindow).Handle;
                int style = Native.GetWindowLong(handle, -20);
                Native.SetWindowLong(handle, -20, style | 0x80 | 0x08000000);
                if (!Annotation.CaptureVisibleForTest) Native.SetWindowDisplayAffinity(handle, 0x00000011);
            };
            cardWindow.Show();
            cardWindow.UpdateLayout();
            var scale = PresentationSource.FromVisual(cardWindow).CompositionTarget.TransformFromDevice;
            double monLeft = monitorBounds.Left * scale.M11;
            double monTop = monitorBounds.Top * scale.M22;
            double monRight = monitorBounds.Right * scale.M11;
            double left = Math.Max(monLeft + 16, monRight - cardWindow.ActualWidth - 24);
            double top = monTop + 64;
            cardWindow.Left = left;
            cardWindow.Top = top;

            autoHide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(5, autoHideSeconds)) };
            autoHide.Tick += delegate { Dispose(); };
            autoHide.Start();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { autoHide.Stop(); } catch (Exception) { }
            try { if (cardWindow != null && cardWindow.IsVisible) cardWindow.Close(); } catch (Exception) { }
            try { if (highlightWindow != null && highlightWindow.IsVisible) highlightWindow.Close(); } catch (Exception) { }
        }
    }
}
