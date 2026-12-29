using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace KoePilot.Windows
{
    internal sealed class UiaControl
    {
        public int Id;
        public string Role = "";
        public string Name = "";
        public int X, Y, W, H; // normalized 0..1000 center (X, Y) and size (W, H)
        public Rectangle ScreenRect;
        public bool Editable;
        public int[] RuntimeId;
    }

    internal sealed class DesktopFrame
    {
        public byte[] Jpeg;
        public Rectangle Bounds;
        public IntPtr Window;
        public string Title;
        public int Width, Height;
        public bool IsFullScreen;
        public List<UiaControl> Controls = new List<UiaControl>();

        // Local-only information for validation immediately before dispatch.
        internal uint ProcessId, ThreadId;
        internal string ProcessName = "";
        internal IntPtr FocusHandle;
        internal int[] FocusId;
        internal bool Editable;
        internal string FocusedRole = "";
        internal bool AxTraversalComplete = true;
        internal int[] Samples, Motion;
        internal TypedFeedback BeforeTyping;
        internal ActionSpeed Speed = ActionSpeed.Balanced;
        internal bool StreamCapture;
        internal bool UsedUiaFastPath;
        internal bool SkipUiaFastPath;
        internal ActionBatch ActiveBatch;
        internal TextInputLicense TypingLicense;
        internal string TypingGoal;
        internal IntPtr CapturedForeground;
        internal string CapturedTitle = "";
        internal Rectangle OriginalBounds;

        public string ControlsSummary(int maxItems = 36)
        {
            return ControlsSummary(CoordinateSpace.Norm1000, maxItems);
        }

        public string ControlsSummary(CoordinateSpace coordSpace, int maxItems = 36)
        {
            if (Controls == null || Controls.Count == 0) return "";
            bool pixels = coordSpace == CoordinateSpace.ImagePixels && Width > 0 && Height > 0 &&
                Bounds.Width > 0 && Bounds.Height > 0;
            var sb = new StringBuilder();
            int shown = 0;
            foreach (var c in Controls)
            {
                if (shown >= maxItems) break;
                if (shown > 0) sb.Append(" | ");
                int cx = c.X, cy = c.Y;
                if (pixels && !c.ScreenRect.IsEmpty)
                {
                    double rx = (c.ScreenRect.Left + c.ScreenRect.Width * 0.5 - Bounds.Left) / (double)Bounds.Width;
                    double ry = (c.ScreenRect.Top + c.ScreenRect.Height * 0.5 - Bounds.Top) / (double)Bounds.Height;
                    cx = Math.Max(0, Math.Min(Width, (int)Math.Round(rx * Width)));
                    cy = Math.Max(0, Math.Min(Height, (int)Math.Round(ry * Height)));
                }
                sb.Append('#').Append(c.Id).Append('[').Append(c.Role).Append(']');
                if (!String.IsNullOrEmpty(c.Name)) sb.Append('“').Append(c.Name).Append('”');
                sb.Append('(').Append(cx).Append(',').Append(cy).Append(')');
                shown++;
            }
            return sb.ToString();
        }
    }

    internal static partial class Desktop
    {
        internal const int GridWidth = 192, GridHeight = 128;
        private static readonly int OwnPid = Process.GetCurrentProcess().Id;
        private static readonly SemaphoreSlim InspectLock = new SemaphoreSlim(1, 1);
        private static readonly HashSet<string> BlockedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "cmd", "powershell", "powershell_ise", "pwsh", "conhost", "OpenConsole", "WindowsTerminal",
            "WindowsTerminalPreview", "wt", "wsl", "bash", "mintty", "wezterm-gui", "alacritty", "putty",
            "KeePass", "KeePassXC", "Bitwarden", "1Password", "LastPass", "Dashlane", "Enpass", "NordPass",
            "CredentialUIBroker", "LogonUI", "consent", "winlogon", "regedit", "mmc", "Taskmgr",
            "mstsc", "msrdc", "AnyDesk", "TeamViewer"
        };

        internal static IntPtr PanelHandle;

        public static IntPtr Foreground() { return GetForegroundWindow(); }

        public static bool IsPanelWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (PanelHandle != IntPtr.Zero) return hwnd == PanelHandle;
            uint pid;
            return GetWindowThreadProcessId(hwnd, out pid) != 0 && pid == OwnPid;
        }

        public static bool IsOwnWindow(IntPtr hwnd)
        {
            return IsPanelWindow(hwnd);
        }

        public static IntPtr TopExternalWindow(IntPtr preferred)
        {
            // Always prefer the real topmost visible non-KoePilot window in current Z-order first,
            // so newly opened browsers/apps are never overshadowed by a stale window handle.
            var first = Target.Available().FirstOrDefault();
            if (first != null && first.Handle != IntPtr.Zero && !IsOwnWindow(first.Handle))
                return first.Handle;
            if (preferred != IntPtr.Zero && !IsOwnWindow(preferred) &&
                IsWindowVisible(preferred) && !IsIconic(preferred))
            {
                try
                {
                    uint pid;
                    if (GetWindowThreadProcessId(preferred, out pid) != 0 && pid != 0)
                    {
                        var cls = new StringBuilder(256);
                        var title = new StringBuilder(512);
                        GetClassName(preferred, cls, cls.Capacity);
                        GetWindowText(preferred, title, title.Capacity);
                        using (var p = Process.GetProcessById((int)pid))
                            if (!IsSensitive(p.ProcessName, cls.ToString(), title.ToString()))
                                return preferred;
                    }
                }
                catch (Exception) { }
            }
            return IntPtr.Zero;
        }

        public static bool RestoreExternalFocus(IntPtr preferred)
        {
            IntPtr fg = Foreground();
            if (fg != IntPtr.Zero && !IsOwnWindow(fg)) return false;
            IntPtr target = TopExternalWindow(preferred);
            if (target == IntPtr.Zero) return false;
            BringWindowToFront(target);
            return true;
        }

        public static bool Focus(IntPtr target)
        {
            uint pid;
            if (target == IntPtr.Zero || GetWindowThreadProcessId(target, out pid) == 0 ||
                pid == OwnPid || IsIconic(target) || !IsWindowVisible(target)) return false;
            return Foreground() == target || SetForegroundWindow(target);
        }

        public static Point Map(Rectangle bounds, int x, int y)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0 || x < 0 || y < 0 || x > 1000 || y > 1000)
                throw new ArgumentOutOfRangeException("bounds", "坐标超出窗口范围。");
            // Right and Bottom are exclusive, including on monitors to the left of the primary.
            return new Point(bounds.Left + (int)(((long)(bounds.Width - 1) * x + 500) / 1000),
                             bounds.Top + (int)(((long)(bounds.Height - 1) * y + 500) / 1000));
        }

        public static DestructiveSnapshot CaptureSnapshot(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) hwnd = Foreground();
            if (hwnd == IntPtr.Zero || IsPanelWindow(hwnd)) return null;
            uint pid;
            if (GetWindowThreadProcessId(hwnd, out pid) == 0 || pid == 0) return null;
            var title = new StringBuilder(512);
            GetWindowText(hwnd, title, title.Capacity);
            string procName = "";
            try
            {
                using (var proc = Process.GetProcessById((int)pid)) procName = proc.ProcessName ?? "";
            }
            catch (Exception) { }
            return new DestructiveSnapshot {
                Pid = pid,
                ProcessName = procName,
                Window = hwnd,
                Title = title.ToString().Trim(),
                AppName = procName.Length > 0 ? procName : title.ToString().Trim()
            };
        }

        public static DesktopFrame Capture(IntPtr target, int maxEdge)
        {
            return Capture(target, maxEdge, CancellationToken.None);
        }

        public static DesktopFrame Capture(IntPtr target, int maxEdge, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (maxEdge < 1 || maxEdge > 8192) throw new ArgumentOutOfRangeException("maxEdge");
            return Inspect(target, maxEdge, null, token);
        }

        // Full-monitor capture for Skydive autonomous mode. KoePilot's own windows are excluded
        // via WDA_EXCLUDEFROMCAPTURE so they never pollute the screenshot.
        static Screen CaptureDisplay(IntPtr window,string title)
        {
            if (window!=IntPtr.Zero && title!="桌面") return Screen.FromHandle(window);
            Point cursor;
            return GetCursorPos(out cursor) ? Screen.FromPoint(cursor) : Screen.PrimaryScreen;
        }

        static bool CaptureStillCurrent(DesktopFrame frame, IntPtr initial)
        {
            uint pid;
            var current=Foreground();
            var hwnd=frame.CapturedForeground;
            return hwnd!=IntPtr.Zero && (current==hwnd || current==initial && IsOwnWindow(current)) &&
                GetWindowThreadProcessId(hwnd,out pid)!=0 && pid==frame.ProcessId &&
                CheckForegroundNotSensitive(hwnd)==frame.CapturedTitle &&
                CaptureDisplay(hwnd,frame.CapturedTitle).Bounds==frame.Bounds;
        }

        public static DesktopFrame CaptureScreen(int maxEdge, CancellationToken token)
        {
            return CaptureScreen(maxEdge, token, IntPtr.Zero);
        }

        public static DesktopFrame CaptureScreen(int maxEdge, CancellationToken token, IntPtr preferredExternal)
        {
            return CaptureScreen(maxEdge, token, preferredExternal, null);
        }

        public static DesktopFrame CaptureScreen(int maxEdge, CancellationToken token, IntPtr preferredExternal, string goalHint)
        {
            return CaptureScreen(maxEdge, token, preferredExternal, goalHint, null);
        }

        // 14px ViT-aligned capture dimensions (ported from macOS v0.6.2 DesktopCapture.dimensions).
        // For limit >= 640 aligns width & height to multiples of 14 while keeping aspect distortion
        // <= 1.2% (falling back to best candidate within (0,14), (14,0), (14,14)). Never upscales
        // past scaleCap (1.0 on physical pixels, 2.0 on logical points).
        internal static void AlignViTDimensions(int srcWidth, int srcHeight, int limit,
            out int width, out int height, bool allowUpTo2x = false)
        {
            double safeW = Math.Max(1.0, (double)srcWidth);
            double safeH = Math.Max(1.0, (double)srcHeight);
            double cap = allowUpTo2x ? 2.0 : 1.0;
            double scale = Math.Min(cap, limit / Math.Max(safeW, safeH));
            double rawW = safeW * scale;
            double rawH = safeH * scale;
            if (limit < 640)
            {
                width = Math.Max(2, ((int)Math.Round(rawW) / 2) * 2);
                height = Math.Max(2, ((int)Math.Round(rawH) / 2) * 2);
                return;
            }
            const int Patch = 14;
            int maxEdge = Math.Max(Patch, (limit / Patch) * Patch);
            int maxW = Math.Max(Patch, Math.Min(maxEdge, (int)Math.Floor((rawW + 1e-9) / Patch) * Patch));
            int maxH = Math.Max(Patch, Math.Min(maxEdge, (int)Math.Floor((rawH + 1e-9) / Patch) * Patch));
            double targetAspect = safeW / safeH;

            int bestW, bestH;
            FitViTPair(safeW, safeH, maxW, maxH, Patch, out bestW, out bestH);
            double bestErr = Math.Abs((bestW / (double)bestH) / targetAspect - 1.0);
            if (bestErr > 0.012)
            {
                int[,] offsets = { { 0, Patch }, { Patch, 0 }, { Patch, Patch } };
                for (int i = 0; i < 3; i++)
                {
                    int cw = Math.Max(Patch, maxW - offsets[i, 0]);
                    int ch = Math.Max(Patch, maxH - offsets[i, 1]);
                    int tw, th;
                    FitViTPair(safeW, safeH, cw, ch, Patch, out tw, out th);
                    double err = Math.Abs((tw / (double)th) / targetAspect - 1.0);
                    if (err < bestErr)
                    {
                        bestErr = err;
                        bestW = tw;
                        bestH = th;
                    }
                }
            }
            width = bestW;
            height = bestH;
        }

        static void FitViTPair(double safeW, double safeH, int wCap, int hCap, int patch, out int w, out int h)
        {
            if (wCap / safeW <= hCap / safeH)
            {
                w = wCap;
                int idealH = (int)Math.Round(wCap * (safeH / safeW) / patch) * patch;
                h = Math.Max(patch, Math.Min(hCap, idealH));
            }
            else
            {
                h = hCap;
                int idealW = (int)Math.Round(hCap * (safeW / safeH) / patch) * patch;
                w = Math.Max(patch, Math.Min(wCap, idealW));
            }
        }

        internal static DesktopFrame CaptureScreen(int maxEdge, CancellationToken token, IntPtr preferredExternal, string goalHint, ActionFrames frames)
        {
            return CaptureScreen(maxEdge, token, preferredExternal, goalHint, frames, true);
        }

        internal static DesktopFrame CaptureScreen(int maxEdge, CancellationToken token, IntPtr preferredExternal, string goalHint, ActionFrames frames, bool needModelAssets)
        {
            token.ThrowIfCancellationRequested();
            if (maxEdge < 1 || maxEdge > 8192) throw new ArgumentOutOfRangeException("maxEdge");
            IntPtr fg = Foreground();
            IntPtr inspectHwnd = fg;
            if (fg == IntPtr.Zero || IsOwnWindow(fg))
                inspectHwnd = TopExternalWindow(preferredExternal);
            string fgProc;
            string fgTitle = CheckForegroundNotSensitive(inspectHwnd, out fgProc);
            Screen screen = CaptureDisplay(inspectHwnd,fgTitle);
            Rectangle bounds = screen.Bounds;
            uint fgPid = 0;
            if (inspectHwnd != IntPtr.Zero) GetWindowThreadProcessId(inspectHwnd, out fgPid);
            bool isOwn = IsOwnWindow(inspectHwnd);
            var result = new DesktopFrame {
                Window = IntPtr.Zero,
                CapturedForeground=inspectHwnd,
                CapturedTitle=fgTitle,
                ProcessId = isOwn ? 0 : fgPid,
                ProcessName = fgProc,
                Bounds = bounds,
                OriginalBounds = bounds,
                IsFullScreen = true,
                AxTraversalComplete = false,
                Title = fgTitle.Length > 0 ? "屏幕 · " + fgTitle : "主屏幕"
            };
            var controls = (isOwn || !needModelAssets) ? null : BeginControls(inspectHwnd, bounds, goalHint, fgProc, token);
            var captureTimer = Stopwatch.StartNew();
            // Only a settled post-action sample on the same surface is eligible.
            // Controls, display identity, title and the privacy gate are always fresh.
            int[] precomputedMotion = null;
            var matched = frames == null || fg != inspectHwnd ? null : frames.Take(result, out precomputedMotion);
            result.StreamCapture = matched != null;
            using (var full = matched ?? new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
            {
                if (matched == null)
                    using (var g = Graphics.FromImage(full))
                        g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                token.ThrowIfCancellationRequested();
                PopulateCapturedBitmap(result, full, new Rectangle(0, 0, bounds.Width, bounds.Height), maxEdge, needModelAssets, precomputedMotion);
            }
            int budget = (int)Math.Max(0, 185 - captureTimer.ElapsedMilliseconds);
            if (controls != null && controls.Wait(budget, token))
            {
                result.Controls = controls.Result;
                result.AxTraversalComplete = true;
            }
            if (!isOwn && fgPid != 0 && needModelAssets)
            {
                string fRole;
                bool fEdit;
                if (TryReadFocusedMeta(fgPid, out fRole, out fEdit))
                {
                    result.FocusedRole = fRole;
                    result.Editable = fEdit;
                }
            }
            token.ThrowIfCancellationRequested();
            if (!CaptureStillCurrent(result, fg)) throw new FocusChanged();
            return result;
        }

        internal static DesktopFrame ProcessCapturedBitmapForBench(Bitmap full, Rectangle crop, int outW, int outH, bool encodeJpeg, int[] precomputedMotion = null)
        {
            var result = new DesktopFrame { Width = outW, Height = outH, Bounds = crop, OriginalBounds = crop };
            PopulateCapturedBitmap(result, full, crop, Math.Max(outW, outH), encodeJpeg, precomputedMotion);
            return result;
        }

        static void PopulateCapturedBitmap(DesktopFrame result, Bitmap full, Rectangle localCrop, int maxEdge, bool encodeJpeg, int[] precomputedMotion = null)
        {
            result.Motion = (precomputedMotion != null && precomputedMotion.Length == GridWidth * GridHeight)
                ? precomputedMotion
                : ReadPixels(full);
            int outW, outH;
            AlignViTDimensions(localCrop.Width, localCrop.Height, maxEdge, out outW, out outH);
            result.Width = outW;
            result.Height = outH;
            if (encodeJpeg)
            {
                bool sameSize = localCrop.X == 0 && localCrop.Y == 0 &&
                    localCrop.Width == full.Width && localCrop.Height == full.Height &&
                    outW == full.Width && outH == full.Height;
                if (sameSize)
                {
                    result.Samples = Sample(full, localCrop);
                    result.Jpeg = EncodeJpeg(full, 78L);
                }
                else
                {
                    using (var preview = Resize(full, localCrop, result.Width, result.Height))
                    {
                        result.Samples = Sample(preview, new Rectangle(0, 0, preview.Width, preview.Height));
                        result.Jpeg = EncodeJpeg(preview, 78L);
                    }
                }
            }
            else
            {
                result.Samples = Sample(full, localCrop);
            }
        }

        // Latest-frame-wins background slot used only during a live call with
        // screen sharing. Captures are privacy-filtered exactly like the
        // on-demand path; consumers never wait for a fresh GDI copy.
        static readonly object liveSlotGate = new object();
        static DesktopFrame liveSlotFrame;
        static int liveSlotTick;
        static CancellationTokenSource liveSlotCts;
        static Task liveSlotTask;
        const int LiveSlotMaxAgeMs = 800;

        internal static void StartLiveFrameSlot()
        {
            if (TryStartWgcFrameSlot(960, WantedMonitor())) return;
            lock (liveSlotGate)
            {
                if (liveSlotTask != null && !liveSlotTask.IsCompleted) return;
                if (liveSlotCts != null) liveSlotCts.Cancel();
                liveSlotCts = new CancellationTokenSource();
                liveSlotFrame = null;
                liveSlotTick = 0;
                var token = liveSlotCts.Token;
                liveSlotTask = Task.Run(async delegate {
                    while (!token.IsCancellationRequested)
                    {
                        var started = Stopwatch.StartNew();
                        var snapshot = CaptureScreenForLiveRaw(960, token, IntPtr.Zero);
                        if (!token.IsCancellationRequested)
                        {
                            lock (liveSlotGate)
                            {
                                if (token.IsCancellationRequested) break;
                                liveSlotFrame = snapshot;
                                liveSlotTick = Environment.TickCount;
                            }
                        }
                        int wait = Math.Max(80, 520 - (int)started.ElapsedMilliseconds);
                        try { await Task.Delay(wait, token); }
                        catch (OperationCanceledException) { break; }
                    }
                });
            }
        }

        internal static void StopLiveFrameSlot()
        {
            StopWgcFrameSlot();
            CancellationTokenSource cts;
            lock (liveSlotGate)
            {
                cts = liveSlotCts;
                liveSlotCts = null;
                liveSlotTask = null;
                liveSlotFrame = null;
                liveSlotTick = 0;
            }
            if (cts != null) { try { cts.Cancel(); } catch (Exception) { } }
        }

        internal static DesktopFrame LatestLiveFrame(int maxAgeMs)
        {
            DesktopFrame frame;
            lock (liveSlotGate)
            {
                if (liveSlotFrame == null) return null;
                // Transfer ownership once. The caller clears the JPEG after sending.
                frame = liveSlotFrame;
                liveSlotFrame = null;
                int age = unchecked(Environment.TickCount - liveSlotTick);
                if (age < 0 || age > maxAgeMs) return null;
            }
            return Foreground() == frame.CapturedForeground && LiveFocusSafe() &&
                CaptureStillCurrent(frame, frame.CapturedForeground) ? frame : null;
        }

        static bool LiveFocusSafe()
        {
            var focused = AutomationElement.FocusedElement;
            return focused == null || !focused.Current.IsPassword;
        }

        // Fast, privacy-filtered live screen snapshot for streaming to Realtime Omni models.
        // Returns null silently when foreground is a sensitive/password/terminal window.
        public static DesktopFrame CaptureScreenForLive(int maxEdge, CancellationToken token, IntPtr preferredExternal)
        {
            if (token.IsCancellationRequested) return null;
            if (maxEdge == 960)
            {
                try
                {
                    var slot = LatestLiveFrame(LiveSlotMaxAgeMs);
                    if (slot != null) return slot;
                }
                catch (Exception) { return null; }
            }
            return CaptureScreenForLiveRaw(maxEdge, token, preferredExternal);
        }

        internal static DesktopFrame CaptureScreenForLiveFresh(int maxEdge, CancellationToken token, IntPtr preferredExternal)
        {
            return CaptureScreenForLiveRaw(maxEdge, token, preferredExternal);
        }

        static DesktopFrame CaptureScreenForLiveRaw(int maxEdge, CancellationToken token, IntPtr preferredExternal)
        {
            if (token.IsCancellationRequested) return null;
            try
            {
                IntPtr fg = Foreground();
                IntPtr inspectHwnd = fg;
                if (fg == IntPtr.Zero || IsOwnWindow(fg))
                    inspectHwnd = TopExternalWindow(preferredExternal);
                string fgProc;
                string fgTitle = CheckForegroundNotSensitive(inspectHwnd, out fgProc);
                if (!LiveFocusSafe()) return null;

                uint pid;
                if (inspectHwnd==IntPtr.Zero || GetWindowThreadProcessId(inspectHwnd,out pid)==0 || pid==OwnPid) return null;
                Screen screen = CaptureDisplay(inspectHwnd,fgTitle);
                Rectangle bounds = screen.Bounds;
                var result = new DesktopFrame {
                    Window = IntPtr.Zero,
                    CapturedForeground = inspectHwnd, CapturedTitle = fgTitle, ProcessId = pid,
                    ProcessName = fgProc,
                    Bounds = bounds,
                    OriginalBounds = bounds,
                    IsFullScreen = true,
                    Title = fgTitle
                };
                EnsureWgcForBounds(bounds, maxEdge);
                var wgcCopy = TakeWgcBitmap(maxEdge, bounds, inspectHwnd, fgTitle);
                if (wgcCopy != null)
                {
                    try
                    {
                        if (token.IsCancellationRequested) return null;
                        EncodeLivePreview(result, wgcCopy);
                        if (token.IsCancellationRequested || !CaptureStillCurrent(result, fg)) return null;
                        return LiveFocusSafe() ? result : null;
                    }
                    finally { wgcCopy.Dispose(); }
                }
                using (var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(full))
                        g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                    if (token.IsCancellationRequested) return null;
                    Rectangle localCrop = new Rectangle(0, 0, bounds.Width, bounds.Height);
                    result.Motion = ReadPixels(full);
                    result.Samples = Sample(full, localCrop);
                    double scale = Math.Min(1.0, maxEdge / (double)Math.Max(bounds.Width, bounds.Height));
                    result.Width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
                    result.Height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
                    using (var preview = Resize(full, localCrop, result.Width, result.Height))
                        result.Jpeg = EncodeJpeg(preview, 65L);
                }
                if (token.IsCancellationRequested || !CaptureStillCurrent(result,fg)) return null;
                return LiveFocusSafe() ? result : null;
            }
            catch (Exception) { return null; }
        }

        internal static void EncodeLivePreview(DesktopFrame result, Bitmap preview)
        {
            result.Width = preview.Width;
            result.Height = preview.Height;
            result.Motion = ReadPixels(preview);
            result.Samples = Sample(preview, new Rectangle(0, 0, preview.Width, preview.Height));
            result.Jpeg = EncodeJpeg(preview, 65L);
        }

        static readonly ImageCodecInfo JpegCodec =
            ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

        static byte[] EncodeJpeg(Bitmap bitmap, long quality)
        {
            using (var stream = new MemoryStream())
            {
                if (JpegCodec != null)
                {
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                        bitmap.Save(stream, JpegCodec, ep);
                    }
                }
                else
                {
                    bitmap.Save(stream, ImageFormat.Jpeg);
                }
                return stream.ToArray();
            }
        }

        static string CheckForegroundNotSensitive(IntPtr hwnd)
        {
            string unused;
            return CheckForegroundNotSensitive(hwnd, out unused);
        }

        static bool IsShellSurface(string name)
        {
            return name == "Progman" || name == "WorkerW" || name == "Shell_TrayWnd" || name == "Shell_SecondaryTrayWnd";
        }

        static string CheckForegroundNotSensitive(IntPtr hwnd, out string processName)
        {
            processName = "";
            if (hwnd == IntPtr.Zero || IsOwnWindow(hwnd)) return "";
            uint pid;
            if (GetWindowThreadProcessId(hwnd, out pid) == 0 || pid == 0) return "";
            var cls = new StringBuilder(256);
            var title = new StringBuilder(512);
            GetClassName(hwnd, cls, cls.Capacity);
            GetWindowText(hwnd, title, title.Capacity);
            string titleStr = title.ToString().Trim();
            string classStr = cls.ToString();
            // Desktop shell itself (Progman/WorkerW/Shell_TrayWnd) is allowed in full-screen Skydive mode.
            if (IsShellSurface(classStr))
                return "桌面";
            try
            {
                using (var proc = Process.GetProcessById((int)pid))
                {
                    processName = proc.ProcessName ?? "";
                    if (IsSensitive(processName, classStr, titleStr))
                        throw new InvalidOperationException("当前前台为受保护窗口（终端、系统管理或凭据窗口），已暂停自动操控。");
                }
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception) { }
            return titleStr;
        }

        static readonly HashSet<string> BrowserOrWebProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "iexplore", "360chrome", "qqbrowser",
            "electron", "msedgewebview2", "bilibili", "wechat", "weixin", "qq", "dingtalk", "feishu", "lark",
            "slack", "discord", "notion", "obsidian", "spotify", "code", "cursor", "teams"
        };

        internal static bool IsBrowserOrWebProcess(string processName)
        {
            if (String.IsNullOrWhiteSpace(processName)) return false;
            return BrowserOrWebProcesses.Contains(processName.Trim());
        }

        // Bounded, privacy-filtered Windows UI Automation snapshot for accurate small-target grounding
        // and click_element execution. For browsers, descends into ControlType.Document so webpage
        // search boxes, episode buttons, and player controls are discovered and prioritized by goal.
        internal static List<UiaControl> CollectInteractiveControls(IntPtr hwnd, Rectangle frameBounds, int budgetMs, CancellationToken token, string goalHint = null, string processName = null)
        {
            var results = new List<UiaControl>();
            if (hwnd == IntPtr.Zero || frameBounds.Width < 32 || frameBounds.Height < 32) return results;
            var sw = Stopwatch.StartNew();
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null) return results;

                var goalKeywords = ExtractGoalControlKeywords(goalHint);
                // Only run the expensive Descendants Document probe on browsers / WebView shells;
                // native Win32/WPF windows (Notepad, Settings, Explorer) skip straight to the cached BFS scan.
                bool mayHaveWebDoc = String.IsNullOrEmpty(processName) || IsBrowserOrWebProcess(processName);
                var doc = mayHaveWebDoc ? FindWebDocument(root) : null;
                if (doc != null && sw.ElapsedMilliseconds < budgetMs)
                    ScanSubtreeControls(doc, frameBounds, results, 20, 460, 64, budgetMs, sw, token);

                if (results.Count < 72 && sw.ElapsedMilliseconds < budgetMs)
                    ScanSubtreeControls(root, frameBounds, results, 7, 180, 72, budgetMs, sw, token);

                if (goalKeywords.Count > 0 && results.Count > 1)
                {
                    results = results
                        .OrderByDescending(c => GoalControlScore(c, goalKeywords))
                        .ThenBy(c => c.Id)
                        .Take(64)
                        .ToList();
                    for (int i = 0; i < results.Count; i++) results[i].Id = i + 1;
                }
            }
            catch (Exception) { }
            return results;
        }

        static readonly Regex EpisodeNumberPattern = new Regex(
            @"第\s*([0-9]{1,4}|[零一二两三四五六七八九十百]{1,6})\s*[集话期章季部]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static int ParseChineseOrArabicNumber(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return -1;
            string s = raw.Trim();
            int arabic;
            if (Int32.TryParse(s, out arabic)) return arabic;
            int total = 0, current = 0;
            bool any = false;
            foreach (char c in s)
            {
                int digit = -1;
                switch (c)
                {
                    case '零': digit = 0; break;
                    case '一': digit = 1; break;
                    case '二': case '两': digit = 2; break;
                    case '三': digit = 3; break;
                    case '四': digit = 4; break;
                    case '五': digit = 5; break;
                    case '六': digit = 6; break;
                    case '七': digit = 7; break;
                    case '八': digit = 8; break;
                    case '九': digit = 9; break;
                    case '十':
                        total += (current == 0 ? 1 : current) * 10;
                        current = 0; any = true; continue;
                    case '百':
                        total += (current == 0 ? 1 : current) * 100;
                        current = 0; any = true; continue;
                    default: return -1;
                }
                current = digit;
                any = true;
            }
            return any ? total + current : -1;
        }

        internal static List<string> ExtractGoalControlKeywords(string goalHint)
        {
            var keys = new List<string>();
            string g = (goalHint ?? "").Trim();
            if (g.Length == 0) return keys;

            var epMatch = EpisodeNumberPattern.Match(g);
            if (epMatch.Success)
            {
                int ep = ParseChineseOrArabicNumber(epMatch.Groups[1].Value);
                if (ep > 0)
                {
                    string num = ep.ToString();
                    keys.Add(num);
                    if (ep < 10) keys.Add("0" + num);
                    keys.Add("第" + num + "集");
                    keys.Add("第" + num + "话");
                    keys.Add(num + "集");
                }
                keys.Add("选集"); keys.Add("正片"); keys.Add("展开"); keys.Add("全部"); keys.Add("剧集");
            }
            if (g.IndexOf("全屏", StringComparison.OrdinalIgnoreCase) >= 0 ||
                g.IndexOf("fullscreen", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                keys.Add("全屏"); keys.Add("fullscreen"); keys.Add("宽屏"); keys.Add("最大化");
            }
            if (g.IndexOf("播放", StringComparison.OrdinalIgnoreCase) >= 0 ||
                g.IndexOf("看", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                keys.Add("播放"); keys.Add("正片"); keys.Add("立即观看"); keys.Add("选集");
            }
            if (g.IndexOf("搜", StringComparison.OrdinalIgnoreCase) >= 0 ||
                g.IndexOf("查", StringComparison.OrdinalIgnoreCase) >= 0 ||
                g.IndexOf("search", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                keys.Add("搜索"); keys.Add("search"); keys.Add("查找");
            }
            if (g.IndexOf("静音", StringComparison.OrdinalIgnoreCase) >= 0 ||
                g.IndexOf("音量", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                keys.Add("静音"); keys.Add("音量"); keys.Add("mute");
            }
            if (g.IndexOf("画质", StringComparison.OrdinalIgnoreCase) >= 0 ||
                g.IndexOf("清晰度", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                keys.Add("清晰度"); keys.Add("画质"); keys.Add("1080"); keys.Add("720");
            }
            if (g.IndexOf("倍速", StringComparison.OrdinalIgnoreCase) >= 0)
                keys.Add("倍速");
            return keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        static int GoalControlScore(UiaControl c, List<string> goalKeywords)
        {
            int score = 0;
            if (c.Editable) score += 25;
            string name = (c.Name ?? "").Trim();
            if (name.Length == 0) return score;
            foreach (string kw in goalKeywords)
            {
                if (name.Equals(kw, StringComparison.OrdinalIgnoreCase)) score += 120;
                else if (name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) score += 65;
            }
            return score;
        }

        static AutomationElement FindWebDocument(AutomationElement root)
        {
            try
            {
                var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);
                return root.FindFirst(TreeScope.Descendants, cond);
            }
            catch (Exception) { return null; }
        }

        static CacheRequest BuildControlCacheRequest()
        {
            var req = new CacheRequest {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.Full
            };
            req.Add(AutomationElement.ControlTypeProperty);
            req.Add(AutomationElement.NameProperty);
            req.Add(AutomationElement.HelpTextProperty);
            req.Add(AutomationElement.AutomationIdProperty);
            req.Add(AutomationElement.BoundingRectangleProperty);
            req.Add(AutomationElement.IsOffscreenProperty);
            req.Add(AutomationElement.IsEnabledProperty);
            req.Add(AutomationElement.IsPasswordProperty);
            return req;
        }

        static void ScanSubtreeControls(AutomationElement start, Rectangle frameBounds, List<UiaControl> results,
            int maxDepth, int maxVisited, int maxControls, int budgetMs, Stopwatch sw, CancellationToken token)
        {
            var cacheReq = BuildControlCacheRequest();
            var queue = new Queue<Tuple<AutomationElement, int>>();
            using (cacheReq.Activate())
            {
                try { start = start.GetUpdatedCache(cacheReq); } catch (Exception) { }
                queue.Enqueue(Tuple.Create(start, 0));
                int visited = 0;

                while (queue.Count > 0 && visited < maxVisited && results.Count < maxControls && sw.ElapsedMilliseconds < budgetMs)
                {
                    if (token.IsCancellationRequested) break;
                    var pair = queue.Dequeue();
                    var el = pair.Item1;
                    int depth = pair.Item2;
                    visited++;

                    try
                    {
                        AutomationElement.AutomationElementInformation cur;
                        try { cur = el.Cached; }
                        catch (InvalidOperationException) { cur = el.Current; }
                        if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                        string role = ShortRole(cur.ControlType);
                        if (role != null)
                        {
                            var rect = cur.BoundingRectangle;
                            if (!rect.IsEmpty && rect.Width >= 8 && rect.Height >= 8 &&
                                rect.Width <= frameBounds.Width * 0.85 && rect.Height <= frameBounds.Height * 0.45)
                            {
                                var screenRect = new Rectangle((int)Math.Round(rect.Left), (int)Math.Round(rect.Top),
                                    (int)Math.Round(rect.Width), (int)Math.Round(rect.Height));
                                var clipped = Rectangle.Intersect(screenRect, frameBounds);
                                if (clipped.Width >= 6 && clipped.Height >= 6)
                                {
                                    string name = CleanControlLabel(cur.Name);
                                    if (name.Length == 0) name = CleanControlLabel(cur.HelpText);
                                    if (!SensitiveControl(name) && !SensitiveControl(cur.AutomationId))
                                    {
                                        int cx = Math.Max(0, Math.Min(1000, (int)Math.Round(((clipped.Left + clipped.Width / 2.0) - frameBounds.Left) * 1000.0 / Math.Max(1, frameBounds.Width - 1))));
                                        int cy = Math.Max(0, Math.Min(1000, (int)Math.Round(((clipped.Top + clipped.Height / 2.0) - frameBounds.Top) * 1000.0 / Math.Max(1, frameBounds.Height - 1))));
                                        int nw = Math.Max(1, Math.Min(1000, (int)Math.Round(clipped.Width * 1000.0 / Math.Max(1, frameBounds.Width))));
                                        int nh = Math.Max(1, Math.Min(1000, (int)Math.Round(clipped.Height * 1000.0 / Math.Max(1, frameBounds.Height))));
                                        bool dup = results.Any(r => Math.Abs(r.X - cx) <= 6 && Math.Abs(r.Y - cy) <= 6 && r.Role == role);
                                        if (!dup && (name.Length > 0 || role == "Edit" || role == "ComboBox"))
                                        {
                                            int[] rid = null;
                                            if (role != "Edit" && role != "ComboBox" && name.Length > 0)
                                            {
                                                try { rid = el.GetRuntimeId(); } catch (Exception) { }
                                            }
                                            results.Add(new UiaControl {
                                                Id = results.Count + 1,
                                                Role = role,
                                                Name = name,
                                                X = cx, Y = cy, W = nw, H = nh,
                                                ScreenRect = clipped,
                                                Editable = role == "Edit" || role == "ComboBox",
                                                RuntimeId = rid
                                            });
                                        }
                                    }
                                }
                            }
                        }

                        if (depth < maxDepth)
                        {
                            var child = TreeWalker.ControlViewWalker.GetFirstChild(el);
                            int siblingCount = 0;
                            while (child != null && siblingCount < 45 && sw.ElapsedMilliseconds < budgetMs)
                            {
                                queue.Enqueue(Tuple.Create(child, depth + 1));
                                siblingCount++;
                                child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                            }
                        }
                    }
                    catch (Exception) { }
                }
            }
        }

        // Deep in-page UIA search box locator strictly scoped inside the browser's Document viewport
        // (never confuses the browser's top address bar with an in-page search box!).
        internal static Point? FindWebPageSearchBox(IntPtr hwnd, Rectangle frameBounds, CancellationToken token)
        {
            if (hwnd == IntPtr.Zero) return null;
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null) return null;
                var doc = FindWebDocument(root);
                if (doc == null) return null;
                var docWinRect = doc.Current.BoundingRectangle;
                Rectangle docBounds = docWinRect.IsEmpty
                    ? frameBounds
                    : Rectangle.Intersect(frameBounds, new Rectangle((int)docWinRect.Left, (int)docWinRect.Top, (int)docWinRect.Width, (int)docWinRect.Height));
                if (docBounds.Width < 100 || docBounds.Height < 100) docBounds = frameBounds;

                var editCond = new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
                var edits = doc.FindAll(TreeScope.Descendants, editCond);
                if (edits == null || edits.Count == 0) return null;

                Point? bestPoint = null;
                int bestScore = 0;
                int limit = Math.Min(edits.Count, 80);
                for (int i = 0; i < limit; i++)
                {
                    if (token.IsCancellationRequested) break;
                    try
                    {
                        var el = edits[i];
                        var cur = el.Current;
                        if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                        var rect = cur.BoundingRectangle;
                        if (rect.IsEmpty || rect.Width < 70 || rect.Height < 14 || rect.Height > 95) continue;
                        var box = new Rectangle((int)Math.Round(rect.Left), (int)Math.Round(rect.Top),
                            (int)Math.Round(rect.Width), (int)Math.Round(rect.Height));
                        var clipped = Rectangle.Intersect(box, docBounds);
                        if (clipped.Width < 60 || clipped.Height < 14) continue;

                        string hint = ((cur.Name ?? "") + " " + (cur.HelpText ?? "") + " " + (cur.AutomationId ?? "") + " " + (cur.ClassName ?? "")).ToLowerInvariant();
                        if (SensitiveControl(hint)) continue;
                        if (hint.Contains("地址") || hint.Contains("address") || hint.Contains("评论") ||
                            hint.Contains("comment") || hint.Contains("弹幕") || hint.Contains("danmu") ||
                            hint.Contains("登录") || hint.Contains("手机") || hint.Contains("邮箱") || hint.Contains("chat"))
                            continue;

                        int score = 0;
                        if (hint.Contains("搜索") || hint.Contains("查找") || hint.Contains("搜一搜") ||
                            hint.Contains("search") || hint.Contains("query") || hint.Contains("keyword") || hint.Contains("搜"))
                            score += 100;
                        else if (hint.Contains("输入") || hint.Contains("发现") || hint.Contains("感兴趣"))
                            score += 55;

                        // Prefer search inputs in the upper 35% header area of the webpage
                        if (clipped.Top <= docBounds.Top + (int)(docBounds.Height * 0.35))
                            score += 35;
                        else if (clipped.Top <= docBounds.Top + (int)(docBounds.Height * 0.55))
                            score += 10;

                        if (clipped.Width >= 140 && clipped.Height <= 68) score += 15;

                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestPoint = new Point(clipped.Left + clipped.Width / 2, clipped.Top + clipped.Height / 2);
                        }
                    }
                    catch (Exception) { }
                }
                return bestScore >= 45 ? bestPoint : null;
            }
            catch (Exception) { return null; }
        }

        static string ShortRole(ControlType type)
        {
            if (type == ControlType.Button) return "Button";
            if (type == ControlType.Edit) return "Edit";
            if (type == ControlType.Hyperlink) return "Link";
            if (type == ControlType.MenuItem) return "Menu";
            if (type == ControlType.TabItem) return "Tab";
            if (type == ControlType.CheckBox) return "Check";
            if (type == ControlType.RadioButton) return "Radio";
            if (type == ControlType.ComboBox) return "ComboBox";
            if (type == ControlType.ListItem) return "Item";
            return null;
        }

        static string CleanControlLabel(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(Math.Min(raw.Length, 32));
            foreach (char c in raw.Trim())
            {
                if (sb.Length >= 32) break;
                if (Char.IsControl(c)) { sb.Append(' '); continue; }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        // UI Automation providers and WM_PRINT can stall. Limit the number of outstanding
        // calls and never schedule input on this worker, even if it resumes after timeout.
        private static DesktopFrame Inspect(IntPtr target, int maxEdge, Point? point, CancellationToken token)
        {
            if (!InspectLock.Wait(0)) throw new InvalidOperationException("正在等待上一个窗口响应，请稍后重试。");
            var check = Task.Run(delegate {
                try { return InspectWindow(target, maxEdge, point, token); }
                finally { InspectLock.Release(); }
            });
            if (Task.WaitAny(new Task[] { check }, 5000, token) < 0)
                throw new TimeoutException("目标窗口未响应，已停止。请切换到支持窗口截图的应用。");
            return check.GetAwaiter().GetResult();
        }

        private static DesktopFrame InspectWindow(IntPtr target, int maxEdge, Point? point, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (target == IntPtr.Zero || Foreground() != target || !IsWindowVisible(target) ||
                IsIconic(target) || GetAncestor(target, 2) != target)
                throw new InvalidOperationException("请先切换到可见的目标窗口。");
            var result = new DesktopFrame { Window = target };
            result.ThreadId = GetWindowThreadProcessId(target, out result.ProcessId);
            if (result.ThreadId == 0 || result.ProcessId == 0 || result.ProcessId == OwnPid)
                throw new InvalidOperationException("请切换到 KoePilot 以外的应用。");

            var className = new StringBuilder(256);
            var title = new StringBuilder(1024);
            GetWindowText(target, title, title.Capacity);
            result.Title = title.ToString();
            if (GetClassName(target, className, className.Capacity) == 0)
                throw new InvalidOperationException("无法确认目标应用。");
            using (var app = Process.GetProcessById((int)result.ProcessId))
            {
                result.ProcessName = app.ProcessName ?? "";
                if (IsSensitive(result.ProcessName, className.ToString(), result.Title))
                    throw new InvalidOperationException("为保护隐私，已阻止读取终端、系统管理或凭据窗口。");
            }

            RECT raw, visible;
            if (!GetWindowRect(target, out raw)) throw Changed();
            Rectangle full = raw.Rectangle;
            if (full.Width <= 0 || full.Height <= 0 || (long)full.Width * full.Height > 40000000 ||
                full.Width > 16384 || full.Height > 16384)
                throw new InvalidOperationException("窗口尺寸异常，请调整窗口后重试。");
            result.OriginalBounds = full;
            Rectangle crop = Rectangle.Intersect(full, Screen.FromRectangle(full).Bounds);
            if (DwmGetWindowAttribute(target, 9, out visible, Marshal.SizeOf(typeof(RECT))) == 0)
                crop.Intersect(visible.Rectangle);
            if (crop.Width < 32 || crop.Height < 32)
                throw new InvalidOperationException("窗口可见区域过小，请将窗口移入屏幕。");
            result.Bounds = crop;

            var gui = ReadGui(result);
            result.FocusHandle = gui.focus;
            var focused = AutomationElement.FocusedElement;
            if (focused != null)
            {
                CheckControl(focused);
                if (maxEdge == 0 && !point.HasValue) CheckActionTarget(focused);
                result.FocusId = focused.GetRuntimeId();
                ControlType type = focused.Current.ControlType;
                result.Editable = (type == ControlType.Edit || type == ControlType.Document) &&
                    focused.Current.IsEnabled && focused.Current.HasKeyboardFocus &&
                    !object.Equals(focused.GetCurrentPropertyValue(ValuePattern.IsReadOnlyProperty, true), true);
            }
            else if (gui.focus != IntPtr.Zero)
                throw new InvalidOperationException("无法确认焦点控件是否安全。");
            if (point.HasValue)
            {
                CheckHit(target, point.Value);
                var hit = AutomationElement.FromPoint(new System.Windows.Point(point.Value.X, point.Value.Y));
                CheckControl(hit);
                CheckActionTarget(hit);
            }

            // Only ask the selected window to draw itself. No screen-copy fallback, which
            // could accidentally include unrelated apps, notifications, or the approval UI.
            token.ThrowIfCancellationRequested();
            CheckLive(result);
            using (var original = new Bitmap(full.Width, full.Height, PixelFormat.Format32bppRgb))
            {
                using (var graphics = Graphics.FromImage(original))
                {
                    IntPtr dc = graphics.GetHdc();
                    try
                    {
                        const uint PW_RENDERFULLCONTENT = 2;
                        if (!PrintWindow(target, dc, PW_RENDERFULLCONTENT))
                            throw new InvalidOperationException("此应用不支持单窗口截图。");
                    }
                    finally { graphics.ReleaseHdc(dc); }
                }
                token.ThrowIfCancellationRequested();
                crop.Offset(-full.Left, -full.Top);
                result.Samples = Sample(original, crop);
                if (result.Samples.All(color => !Different(color, result.Samples[0])))
                    throw new InvalidOperationException("窗口截图为空，可能受到系统保护。");
                if (maxEdge > 0)
                {
                    double scale = Math.Min(1.0, maxEdge / (double)Math.Max(crop.Width, crop.Height));
                    result.Width = Math.Max(1, (int)Math.Round(crop.Width * scale));
                    result.Height = Math.Max(1, (int)Math.Round(crop.Height * scale));
                    using (var preview = Resize(original, crop, result.Width, result.Height))
                    using (var stream = new MemoryStream())
                    {
                        preview.Save(stream, ImageFormat.Jpeg);
                        result.Jpeg = stream.ToArray();
                    }
                }
            }
            if (maxEdge > 0)
                result.Controls = CollectInteractiveControls(target, result.Bounds, 320, token);
            CheckLive(result);
            return result;
        }

        internal static bool IsSensitive(string app, string className, string title)
        {
            if (BlockedApps.Contains(app) || ApiAccess.MentionsKey(title)) return true;
            if (className == "#32770" && (title == "运行" || title.Equals("Run", StringComparison.OrdinalIgnoreCase)))
                return true;
            switch (className)
            {
                case "ConsoleWindowClass": case "CASCADIA_HOSTING_WINDOW_CLASS":
                case "Progman": case "WorkerW": case "Shell_TrayWnd": case "Shell_SecondaryTrayWnd":
                    return true;
            }
            string[] blocked = { "1password", "bitwarden", "keepass", "lastpass", "密码管理", "密钥管理",
                "password manager", "windows security", "windows 安全中心", "credential manager",
                "凭据管理", "用户帐户控制", "user account control", "powershell", "命令提示符" };
            return blocked.Any(name => title.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static void CheckControl(AutomationElement element)
        {
            if (element == null || element.Current.IsPassword)
                throw new InvalidOperationException("无法确认控件安全，或当前位于密码框。");
            string name = element.Current.ClassName ?? "";
            if (name.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("terminal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("xterm", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidOperationException("已阻止访问受保护的控件。");
        }

        // Use the native accessibility name, not just the description suggested by a model.
        // An icon or text node can be the hit-tested child of the actual button.
        private static void CheckActionTarget(AutomationElement target)
        {
            for (int depth = 0; target != null && depth < 4; depth++)
            {
                var info = target.Current;
                if (info.ControlType == ControlType.Window || info.ControlType == ControlType.Document ||
                    info.ControlType == ControlType.Pane) return;
                if (info.IsPassword || SensitiveControl(info.Name) || SensitiveControl(info.AutomationId))
                    throw new InvalidOperationException("此控件可能涉及敏感操作，请手动完成。");
                if (info.ControlType == ControlType.Button || info.ControlType == ControlType.MenuItem ||
                    info.ControlType == ControlType.Hyperlink || info.ControlType == ControlType.Edit) return;
                target = TreeWalker.ControlViewWalker.GetParent(target);
            }
        }

        private static readonly Regex RiskWords = new Regex(
            @"删除|清空|移除|卸载|抹除|销毁|格式化|重置|付款|支付|转账|汇款|充值|购买|下单|提交订单|结算|" +
            @"发送|发布|发帖|授权|密码|口令|密钥|助记词|验证码|关机|重启|执行命令|" +
            @"(?<![a-z0-9])(delete|remove|erase|uninstall|reset|format|empty|trash|discard|pay|payment|" +
            @"transfer|purchase|buy|checkout|order|send|publish|post|authorize|password|passcode|otp|" +
            @"shutdown|restart|reboot|run command)(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool SensitiveControl(string value)
        {
            if (String.IsNullOrEmpty(value)) return false;
            // Common automation IDs include btnPayNow, delete_item and confirm-payment.
            return ApiAccess.MentionsKey(value) || RiskWords.IsMatch(Regex.Replace(value, @"(?<=[a-z])(?=[A-Z])", " "));
        }

        private static Bitmap Resize(Bitmap source, Rectangle crop, int width, int height)
        {
            var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            try
            {
                using (var graphics = Graphics.FromImage(result))
                {
                    graphics.InterpolationMode = InterpolationMode.Bilinear;
                    graphics.CompositingQuality = CompositingQuality.HighSpeed;
                    graphics.SmoothingMode = SmoothingMode.HighSpeed;
                    graphics.PixelOffsetMode = PixelOffsetMode.Half;
                    graphics.DrawImage(source, new Rectangle(0, 0, width, height), crop, GraphicsUnit.Pixel);
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        internal static int[] Sample(Bitmap image, Rectangle crop)
        {
            using (Bitmap grid = Resize(image, crop, GridWidth, GridHeight))
                return ReadPixels(grid);
        }

        private static bool Different(int a, int b)
        {
            return Math.Abs((a & 255) - (b & 255)) > 24 ||
                   Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)) > 24 ||
                   Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255)) > 24;
        }

        internal static bool Similar(int[] before, int[] after, Point? gridPoint)
        {
            if (before == null || after == null || before.Length != GridWidth * GridHeight ||
                after.Length != before.Length) return false;
            int changed = 0, local = 0;
            for (int i = 0; i < before.Length; i++)
            {
                if (!Different(before[i], after[i])) continue;
                if (++changed > before.Length / 80) return false;
                if (gridPoint.HasValue && Math.Abs(i % GridWidth - gridPoint.Value.X) <= 5 &&
                    Math.Abs(i / GridWidth - gridPoint.Value.Y) <= 5 && ++local > 6) return false;
            }
            return true;
        }

        private static InvalidOperationException Changed()
        {
            return new InvalidOperationException("目标窗口、内容或焦点已变化，请重新看屏确认。");
        }

        private static GUIINFO ReadGui(DesktopFrame frame)
        {
            var gui = new GUIINFO { size = Marshal.SizeOf(typeof(GUIINFO)) };
            if (!GetGUIThreadInfo(frame.ThreadId, ref gui) || gui.active != frame.Window ||
                (gui.focus != IntPtr.Zero && GetAncestor(gui.focus, 2) != frame.Window)) throw Changed();
            return gui;
        }

        private static void CheckLive(DesktopFrame frame)
        {
            uint pid;
            RECT raw;
            if (frame.Window == IntPtr.Zero || Foreground() != frame.Window ||
                GetWindowThreadProcessId(frame.Window, out pid) != frame.ThreadId || pid != frame.ProcessId ||
                !GetWindowRect(frame.Window, out raw) || frame.OriginalBounds != raw.Rectangle ||
                !IsWindowVisible(frame.Window) || IsIconic(frame.Window) || !IsWindowEnabled(frame.Window))
                throw Changed();
            var gui = ReadGui(frame);
            if (gui.focus != frame.FocusHandle || gui.capture != IntPtr.Zero ||
                gui.menu != IntPtr.Zero || gui.moveSize != IntPtr.Zero) throw Changed();
        }

        private static void CheckHit(IntPtr target, Point point)
        {
            if (GetAncestor(WindowFromPoint(point), 2) != target)
                throw new InvalidOperationException("操作位置被其他窗口遮挡，已停止。");
        }

        // Comprehensive Windows keyboard shortcut whitelist (blocks dangerous OS chords like
        // Win+R, Win+L, Alt+F4, Ctrl+Alt+Del, Ctrl+Shift+Esc; controlled close uses the `close` action).
        // v0.6.5: expanded with safe single keys (a-z, 0-9, punctuation) and shift+[a-z0-9].
        private static readonly Dictionary<string, ushort> KeyMap = BuildKeyMap();

        static Dictionary<string, ushort> BuildKeyMap()
        {
            var m = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase) {
                { "enter", 13 }, { "tab", 9 }, { "shift+tab", 9 }, { "escape", 27 }, { "backspace", 8 },
                { "delete", 46 }, { "space", 32 }, { "shift+space", 32 },
                { "left", 37 }, { "up", 38 }, { "right", 39 }, { "down", 40 },
                { "shift+left", 37 }, { "shift+up", 38 }, { "shift+right", 39 }, { "shift+down", 40 },
                { "pageup", 33 }, { "pagedown", 34 }, { "end", 35 }, { "home", 36 },
                { "shift+home", 36 }, { "shift+end", 35 },
                { "f1", 112 }, { "f2", 113 }, { "f3", 114 }, { "f4", 115 }, { "f5", 116 }, { "f6", 117 },
                { "f7", 118 }, { "f8", 119 }, { "f9", 120 }, { "f10", 121 }, { "f11", 122 }, { "f12", 123 },
                { "[", 0xDB }, { "]", 0xDD }, { "-", 0xBD }, { "=", 0xBB }, { ",", 0xBC }, { ".", 0xBE },
                { "/", 0xBF }, { ";", 0xBA }, { "'", 0xDE }, { "`", 0xC0 },
                { "ctrl+a", 65 }, { "ctrl+b", 66 }, { "ctrl+c", 67 }, { "ctrl+d", 68 }, { "ctrl+e", 69 },
                { "ctrl+f", 70 }, { "ctrl+g", 71 }, { "ctrl+h", 72 }, { "ctrl+i", 73 }, { "ctrl+j", 74 },
                { "ctrl+k", 75 }, { "ctrl+l", 76 }, { "ctrl+n", 78 }, { "ctrl+o", 79 }, { "ctrl+p", 80 },
                { "ctrl+r", 82 }, { "ctrl+s", 83 }, { "ctrl+t", 84 }, { "ctrl+u", 85 }, { "ctrl+v", 86 },
                { "ctrl+w", 87 }, { "ctrl+x", 88 }, { "ctrl+y", 89 }, { "ctrl+z", 90 },
                { "ctrl+0", 48 }, { "ctrl+1", 49 }, { "ctrl+2", 50 }, { "ctrl+3", 51 }, { "ctrl+4", 52 },
                { "ctrl+5", 53 }, { "ctrl+6", 54 }, { "ctrl+7", 55 }, { "ctrl+8", 56 }, { "ctrl+9", 57 },
                { "ctrl+=", 187 }, { "ctrl+-", 189 }, { "ctrl+/", 191 }, { "ctrl+,", 188 }, { "ctrl+.", 190 },
                { "ctrl+backspace", 8 }, { "ctrl+delete", 46 },
                { "ctrl+enter", 13 }, { "shift+enter", 13 },
                { "ctrl+tab", 9 }, { "ctrl+shift+tab", 9 },
                { "ctrl+shift+f", 70 }, { "ctrl+shift+n", 78 }, { "ctrl+shift+p", 80 },
                { "ctrl+shift+r", 82 }, { "ctrl+shift+s", 83 }, { "ctrl+shift+t", 84 }, { "ctrl+shift+z", 90 },
                { "ctrl+left", 37 }, { "ctrl+right", 39 }, { "ctrl+up", 38 }, { "ctrl+down", 40 },
                { "ctrl+home", 36 }, { "ctrl+end", 35 },
                { "alt+left", 37 }, { "alt+right", 39 }, { "alt+up", 38 }, { "alt+down", 40 }, { "alt+tab", 9 },
                { "alt+enter", 13 }, { "win+up", 38 }, { "win+down", 40 }
            };
            for (char c = 'a'; c <= 'z'; c++)
            {
                ushort vk = (ushort)Char.ToUpperInvariant(c);
                m[c.ToString()] = vk;
                m["shift+" + c] = vk;
            }
            for (char d = '0'; d <= '9'; d++)
            {
                ushort vk = (ushort)d;
                m[d.ToString()] = vk;
                m["shift+" + d] = vk;
            }
            return m;
        }

        internal static bool IsAllowedKey(string key)
        {
            return key != null && KeyMap.ContainsKey(key);
        }

        // Return whether the action needs a screen coordinate point. Validate again at the input boundary.
        internal static bool Validate(AgentAction action)
        {
            if (action == null) throw new ArgumentNullException("action");
            switch (action.Kind)
            {
                case "move": case "click": case "double_click": case "right_click": case "scroll":
                    if (action.Kind == "scroll" && (action.Delta < -5 || action.Delta > 5 || action.Delta == 0))
                        break;
                    if (action.X < 0 || action.X > 1000 || action.Y < 0 || action.Y > 1000) break;
                    return true;
                case "drag":
                    if (action.X < 0 || action.X > 1000 || action.Y < 0 || action.Y > 1000 ||
                        action.X2 < 0 || action.X2 > 1000 || action.Y2 < 0 || action.Y2 > 1000 ||
                        (action.X == action.X2 && action.Y == action.Y2)) break;
                    return true;
                case "click_element":
                    if (action.ElementId < 1 || action.ElementId > 256) break;
                    return false;
                case "wait":
                    if (action.Delta < 200 || action.Delta > 3000) break;
                    return false;
                case "open_app":
                    if (String.IsNullOrWhiteSpace(action.Text) || action.Text.Length > 60 ||
                        action.Text.IndexOfAny(new[] { '\\', '/', ':', ';', '|', '&', '`', '"', '\'', '\r', '\n' }) >= 0) break;
                    return false;
                case "open_url":
                    AppCatalog.ValidateSafeWebUrl(action.Text);
                    return false;
                case "close":
                {
                    CloseTarget ct;
                    if (!DestructiveGuard.TryParseTarget(action.CloseTarget, out ct)) break;
                    if (!String.IsNullOrEmpty(action.Text) && (action.Text.Length > 60 ||
                        action.Text.IndexOfAny(new[] { '\\', '/', ':', ';', '|', '&', '`', '"', '\'', '\r', '\n' }) >= 0)) break;
                    return false;
                }
                case "search":
                {
                    if (String.IsNullOrWhiteSpace(action.Text) || action.Text.Length > 200 ||
                        Vision.UnsafeDisplay(action.Text, false)) break;
                    string scope = (action.Scope ?? "").Trim().ToLowerInvariant();
                    if (scope != "app" && scope != "page" && scope != "web" && scope != "navigate") break;
                    if (!String.IsNullOrEmpty(action.Site) && (scope != "page" || action.Site.Length > 100 || Vision.UnsafeDisplay(action.Site, false)))
                        break;
                    if (action.HasPoint && (action.X < 0 || action.X > 1000 || action.Y < 0 || action.Y > 1000))
                        break;
                    return false;
                }
                case "follow":
                    if (action.X < 0 || action.X > 1000 || action.Y < 0 || action.Y > 1000) break;
                    if (action.Width != 0 && (action.Width < 8 || action.Width > 1000)) break;
                    if (action.Height != 0 && (action.Height < 8 || action.Height > 1000)) break;
                    if (action.Delta != 0 && (action.Delta < 200 || action.Delta > 30000)) break;
                    return true;
                case "key":
                    if (action.Key != null && KeyMap.ContainsKey(action.Key) &&
                        (action.HoldMs == 0 || (action.HoldMs >= 25 && action.HoldMs <= 2500))) return false;
                    break;
                case "type":
                    string value = action.Text;
                    if (string.IsNullOrEmpty(value) || value.Length > 500) break;
                    if (action.HasPoint && (action.X < 0 || action.X > 1000 || action.Y < 0 || action.Y > 1000)) break;
                    for (int i = 0; i < value.Length; i++)
                    {
                        if (char.IsControl(value[i]) || value[i] == '\u2028' || value[i] == '\u2029' ||
                            (char.IsSurrogate(value[i]) && !char.IsSurrogatePair(value, i)))
                            throw new InvalidOperationException("仅允许输入单行纯文本。");
                        if (char.IsHighSurrogate(value[i])) i++;
                    }
                    return false;
            }
            throw new InvalidOperationException("不支持该操作、按键或参数。");
        }

        public static void Execute(DesktopFrame frame, AgentAction action, CancellationToken token)
        {
            Execute(frame, action, token, Dispatch);
        }

        // An integration test can inspect keyboard packets without sending global input.
        internal delegate void InputSink(params INPUT[] events);

        internal static void Execute(DesktopFrame frame, AgentAction action, CancellationToken token, InputSink send)
        {
            token.ThrowIfCancellationRequested();
            if (frame == null) throw new ArgumentNullException("frame");
            bool pointer = Validate(action);

            // Non-window-bound actions (wait / open_app / open_url / close) don't need text-focus staleness.
            if (action.Kind == "wait")
            {
                if (token.WaitHandle.WaitOne(action.Delta)) token.ThrowIfCancellationRequested();
                ThrowIfTakenOver(token);
                return;
            }
            if (action.Kind == "open_app")
            {
                OpenOrFocusApp(action.Text);
                return;
            }
            if (action.Kind == "open_url")
            {
                AppCatalog.OpenUrl(action.Text);
                return;
            }
            if (action.Kind == "close")
            {
                ExecuteClose(frame.Window, action, token);
                return;
            }

            Point? point = null;
            if (action.Kind == "click_element")
            {
                var ctrl = ResolveElement(frame, action.ElementId);
                point = new Point(ctrl.ScreenRect.Left + ctrl.ScreenRect.Width / 2,
                                  ctrl.ScreenRect.Top + ctrl.ScreenRect.Height / 2);
                pointer = true;
            }
            else if (pointer)
            {
                point = Map(frame.Bounds, action.X, action.Y);
            }

            Point? gridPoint = pointer ? (Point?)Map(new Rectangle(0, 0, GridWidth, GridHeight),
                                                       action.Kind == "click_element" ? ResolveElement(frame, action.ElementId).X : action.X,
                                                       action.Kind == "click_element" ? ResolveElement(frame, action.ElementId).Y : action.Y) : null;
            CheckLive(frame);
            DesktopFrame now = Inspect(frame.Window, 0, point, token);
            bool needFocusMatch = action.Kind == "type" || action.Kind == "key";
            if (now.ThreadId != frame.ThreadId || now.ProcessId != frame.ProcessId ||
                frame.Title != now.Title || frame.Bounds != now.Bounds ||
                !Similar(frame.Samples, now.Samples, gridPoint) ||
                (needFocusMatch && (frame.FocusId == null || now.FocusId == null ||
                                    !frame.FocusId.SequenceEqual(now.FocusId)))) throw Changed();
            if ((action.Kind == "type" || (action.Kind == "key" &&
                string.Equals(action.Key, "ctrl+v", StringComparison.OrdinalIgnoreCase))) &&
                (!frame.Editable || !now.Editable))
                throw new InvalidOperationException("请先选中可编辑的文本框。");
            BeforeInput(frame, token);
            if (action.Kind == "search")
            {
                ExecuteSearch(frame, action, token, send);
                return;
            }
            if (pointer)
            {
                CheckHit(frame.Window, point.Value);
                if (!SetCursorPos(point.Value.X, point.Value.Y)) throw Changed();
                if (token.WaitHandle.WaitOne(60)) token.ThrowIfCancellationRequested();
                Point cursor;
                BeforeInput(frame, token);
                if (!GetCursorPos(out cursor) || cursor != point.Value) throw Changed();
                CheckHit(frame.Window, cursor);
                if (action.Kind == "move") return;
                if (action.Kind == "scroll") send(Mouse(0x800, action.Delta * 120));
                else if (action.Kind == "drag")
                {
                    Point end = Map(frame.Bounds, action.X2, action.Y2);
                    CheckHit(frame.Window, end);
                    bool down = false;
                    try
                    {
                        send(Mouse(2u, 0));
                        down = true;
                        if (token.WaitHandle.WaitOne(40)) token.ThrowIfCancellationRequested();
                        GlideCursor(end, token, true);
                    }
                    finally
                    {
                        if (down) { try { send(Mouse(4u, 0)); } catch (Exception) { } }
                    }
                }
                else
                {
                    bool right = action.Kind == "right_click";
                    INPUT down = Mouse(right ? 8u : 2u, 0), up = Mouse(right ? 16u : 4u, 0);
                    if (action.Kind == "double_click") send(down, up, down, up);
                    else send(down, up);
                }
            }
            else if (action.Kind == "key")
            {
                DispatchKey(action.Key, send);
            }
            else if (action.Kind == "type")
            {
                SendUnicodeText(action.Text, () => BeforeInput(frame, token), send);
            }
        }

        static UiaControl ResolveElement(DesktopFrame frame, int elementId)
        {
            if (frame == null || frame.Controls == null)
                throw new InvalidOperationException("当前画面没有可用控件列表，请改用坐标点击。");
            var ctrl = frame.Controls.FirstOrDefault(c => c.Id == elementId);
            if (ctrl == null)
                throw new InvalidOperationException("未找到编号 #" + elementId + " 的控件，请重新看屏。");
            return ctrl;
        }

        static void SendUnicodeText(string text, Action guard, InputSink send, int paceMs = 0)
        {
            // v0.6.4: strictly reject newlines before posting any HID events.
            for (int k = 0; k < text.Length; k++)
                if (text[k] == '\r' || text[k] == '\n' || text[k] == '\u2028' || text[k] == '\u2029')
                    throw new InvalidOperationException("禁止在单行输入中包含换行符。");
            // Pair KEYEVENTF_UNICODE down/up in a single SendInput call. Never touch the clipboard.
            for (int i = 0; i < text.Length; i++)
            {
                if (guard != null)
                {
                    try { guard(); }
                    catch (Exception)
                    {
                        if (i > 0) throw new PartialTextInterruptedException(i, text.Length);
                        throw;
                    }
                }
                InputHook.RecordSyntheticKeystroke();
                char c = text[i];
                if (char.IsHighSurrogate(c))
                {
                    char low = text[++i];
                    send(Key(0, c, 4), Key(0, c, 6), Key(0, low, 4), Key(0, low, 6));
                }
                else send(Key(0, c, 4), Key(0, c, 6));
                // SendInput only enqueues events. Give the final Unicode
                // pair its normal delivery interval even in fast mode.
                if (paceMs > 0) Thread.Sleep(i + 1 == text.Length ? Math.Max(4, paceMs) : paceMs);
            }
        }

        internal static void PerformClick(bool right, bool dbl, CancellationToken token, InputSink send, Action beforeDown = null)
        {
            INPUT down = Mouse(right ? 8u : 2u, 0), up = Mouse(right ? 16u : 4u, 0);
            for (int i=0;i<(dbl?2:1);i++)
            {
                if (token.WaitHandle.WaitOne(i==0?18:45)) token.ThrowIfCancellationRequested();
                if (beforeDown!=null) beforeDown();
                token.ThrowIfCancellationRequested();
                send(down);
                try { if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested(); }
                finally { send(up); }
            }
        }

        // v0.6.5 performKeyHold: interruptible 12ms slice key hold (25..2500ms) with
        // guaranteed balanced keyUp unwind on cancellation/focus change/error.
        internal static void DispatchKeyHold(string keyName, int holdMs, CancellationToken token, InputSink send, Action guard = null)
        {
            token.ThrowIfCancellationRequested();
            if (holdMs <= 0) { DispatchKey(keyName, send); return; }
            int clamped = Math.Max(25, Math.Min(2500, holdMs));
            string lower = keyName.ToLowerInvariant();
            ushort vk = KeyMap[lower];
            uint flags = (vk >= 33 && vk <= 40 || vk == 46) ? 1u : 0u;
            var downEvents = new List<INPUT>();
            var upEvents = new List<INPUT>();
            bool win = lower.Contains("win+");
            bool ctrl = lower.Contains("ctrl+");
            bool shift = lower.Contains("shift+");
            bool alt = lower.Contains("alt+");
            if (win) downEvents.Add(Key(91, 0, 1));
            if (ctrl) downEvents.Add(Key(17, 0, 0));
            if (alt) downEvents.Add(Key(18, 0, 0));
            if (shift) downEvents.Add(Key(16, 0, 0));
            downEvents.Add(Key(vk, 0, flags));
            upEvents.Add(Key(vk, 0, flags | 2));
            if (shift) upEvents.Add(Key(16, 0, 2));
            if (alt) upEvents.Add(Key(18, 0, 2));
            if (ctrl) upEvents.Add(Key(17, 0, 2));
            if (win) upEvents.Add(Key(91, 0, 3));
            bool pressed = false;
            try
            {
                InputHook.RecordSyntheticKeystroke();
                send(downEvents.ToArray());
                pressed = true;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < clamped)
                {
                    if (token.WaitHandle.WaitOne(Math.Min(12, Math.Max(1, clamped - (int)sw.ElapsedMilliseconds))))
                        token.ThrowIfCancellationRequested();
                    if (guard != null) guard();
                }
            }
            finally
            {
                if (pressed)
                {
                    try { send(upEvents.ToArray()); } catch (Exception) { }
                }
            }
        }

        internal static void ExecuteVoiceShortcut(string text, string expected)
        {
            string key;
            uint pid;
            var fg = Foreground();
            if (!LiveKeyboardPolicy.TryParseLocalShortcut(text, out key) || key != expected ||
                fg == IntPtr.Zero || IsOwnWindow(fg) || GetWindowThreadProcessId(fg, out pid) == 0) throw new FocusChanged();
            string title = CheckForegroundNotSensitive(fg);
            var frame = new DesktopFrame { Window = fg, CapturedForeground = fg, ProcessId = pid,
                IsFullScreen = true, CapturedTitle = title, Title = title, Bounds = CaptureDisplay(fg,title).Bounds };
            var op = new AgentAction { Kind = "key", Key = key };
            if (key != "escape")
            {
                string blocked = Policy.BlockReason(text,title,new Decision { Message = text, Action = op },false,frame);
                if (blocked != null) throw new InvalidOperationException(blocked);
            }
            ExecuteAuto(frame,op,CancellationToken.None,fg);
        }

        internal static void DispatchKey(string keyName, InputSink send)
        {
            string lower = keyName.ToLowerInvariant();
            ushort vk = KeyMap[lower];
            uint flags = (vk >= 33 && vk <= 40 || vk == 46) ? 1u : 0u;
            var events = new List<INPUT>();
            bool win = lower.Contains("win+");
            bool ctrl = lower.Contains("ctrl+");
            bool shift = lower.Contains("shift+");
            bool alt = lower.Contains("alt+");
            if (win) events.Add(Key(91, 0, 1));
            if (ctrl) events.Add(Key(17, 0, 0));
            if (alt) events.Add(Key(18, 0, 0));
            if (shift) events.Add(Key(16, 0, 0));
            events.Add(Key(vk, 0, flags));
            events.Add(Key(vk, 0, flags | 2));
            if (shift) events.Add(Key(16, 0, 2));
            if (alt) events.Add(Key(18, 0, 2));
            if (ctrl) events.Add(Key(17, 0, 2));
            if (win) events.Add(Key(91, 0, 3));
            InputHook.RecordSyntheticKeystroke();
            send(events.ToArray());
        }

        // v0.6.5 held mouse button state + 0ms voice release helper.
        internal static readonly HeldInputState HeldInput = new HeldInputState();

        internal static bool ReleaseHeldMouseByVoice()
        {
            return HeldInput.ReleaseHeldMouseButtons(btn => {
                bool right = String.Equals(btn, "right", StringComparison.OrdinalIgnoreCase);
                try { Dispatch(Mouse(right ? 16u : 4u, 0)); } catch (Exception) { }
            });
        }

        // v0.6.4 1:1 native pixel ROI capture for VisualCaretDetector with pre/post TOCTOU surface checks.
        internal static NativePixelBuffer CaptureNativeRoi(Rectangle roiGlobal, IntPtr expectedForeground, uint expectedPid)
        {
            if (roiGlobal.Width < 8 || roiGlobal.Height < 8 || expectedForeground == IntPtr.Zero) return null;
            try
            {
                IntPtr fgBefore = Foreground();
                uint pidBefore;
                if (fgBefore != expectedForeground || GetWindowThreadProcessId(fgBefore, out pidBefore) == 0 || pidBefore != expectedPid)
                    return null;
                CheckForegroundNotSensitive(fgBefore);
                using (var bmp = new Bitmap(roiGlobal.Width, roiGlobal.Height, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                        g.CopyFromScreen(roiGlobal.Left, roiGlobal.Top, 0, 0, roiGlobal.Size, CopyPixelOperation.SourceCopy);
                    if (Foreground() != expectedForeground) return null;
                    return NativePixelBuffer.FromBitmap(bmp, roiGlobal, 1.0);
                }
            }
            catch (Exception) { return null; }
        }

        // v0.6.4 header visual fingerprint capture for fail-closed R2 draft/send & cross-turn context matching.
        internal static HeaderVisualFingerprint CaptureHeaderFingerprint(DesktopFrame frame)
        {
            if (frame == null || frame.Bounds.IsEmpty) return null;
            IntPtr fg = frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : frame.Window;
            if (fg == IntPtr.Zero || frame.ProcessId == 0) return null;
            Rectangle sample = HeaderVisualFingerprint.HeaderSampleRect(frame.Bounds);
            if (sample.IsEmpty) return null;
            var roi = CaptureNativeRoi(sample, fg, frame.ProcessId);
            return roi == null ? null : HeaderVisualFingerprint.FromNativeBuffer(roi);
        }

        // v0.6.5 exact-size tracker probe capture for VisualFollowController.
        internal static TrackerFrame CaptureTrackerProbe(Rectangle bounds, Size exactSize, double timestampSec,
            IntPtr expectedForeground, uint expectedPid)
        {
            if (bounds.Width < 16 || bounds.Height < 16) return null;
            try
            {
                if (expectedForeground != IntPtr.Zero)
                {
                    IntPtr fg = Foreground();
                    uint pid;
                    if (fg != expectedForeground || GetWindowThreadProcessId(fg, out pid) == 0 || pid != expectedPid)
                        return null;
                    CheckForegroundNotSensitive(fg);
                }
                using (var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                        g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                    if (expectedForeground != IntPtr.Zero && Foreground() != expectedForeground) return null;
                    return TrackerFrame.FromBitmap(bmp, bounds, timestampSec, 640, exactSize);
                }
            }
            catch (Exception) { return null; }
        }

        // v0.6.5 live visual target follow execution (hold or hover) with fail-closed mouseUp.
        internal static async Task<VisualFollowOutcome> ExecuteFollowAsync(DesktopFrame frame, AgentAction action,
            TargetFrameBuffer frameBuffer, VisualFollowController controller, CancellationToken token)
        {
            Validate(action);
            GuardAuto(frame, token);
            IntPtr fg = frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : frame.Window;
            Point anchor = Map(frame.Bounds, action.X, action.Y);
            if (PanelHandle != IntPtr.Zero) Native.DodgePointIfOverlapping(PanelHandle, anchor);
            CheckPointSafeForAuto(anchor);
            Size exact = new Size(Math.Max(16, Math.Min(640, frame.Width > 0 ? frame.Width : 640)),
                Math.Max(16, Math.Min(640, frame.Height > 0 ? frame.Height : 360)));
            var sw = Stopwatch.StartNew();
            TrackerFrame refFrame = CaptureTrackerProbe(frame.Bounds, exact, 0.0, fg, frame.ProcessId);
            if (refFrame == null) return new VisualFollowOutcome { Reason = FollowEndReason.ProbeUnavailable, FinalGlobalPoint = anchor };

            float boxW = action.Width > 0 ? (float)(action.Width * frame.Bounds.Width / 1000.0) : 140f;
            float boxH = action.Height > 0 ? (float)(action.Height * frame.Bounds.Height / 1000.0) : 80f;
            int dur = action.Delta > 0 ? action.Delta : VisualFollowController.DefaultDurationMs;
            using (var loan = BeginPointerLoan(dur + 2000))
            {
                return await controller.RunAsync(
                    refFrame, frameBuffer, anchor, new SizeF(boxW, boxH), action.Hold, dur, HeldInput,
                    () => CaptureTrackerProbe(frame.Bounds, exact, sw.Elapsed.TotalSeconds, fg, frame.ProcessId),
                    pt => {
                        ThrowIfTakenOver(token);
                        var point = Point.Round(pt);
                        if (GetAsyncKeyState(27)<0 || fg==IntPtr.Zero || Foreground()!=fg ||
                            !frame.Bounds.Contains(point) || GetAncestor(WindowFromPoint(point),2)!=fg ||
                            !SetCursorPos(point.X,point.Y)) throw new FocusChanged();
                    },
                    pt => {
                        var point = Point.Round(pt);
                        GuardAuto(frame,token);
                        CheckPointSafeForAuto(point);
                        if (GetAncestor(WindowFromPoint(point),2)!=fg) throw new FocusChanged();
                        token.ThrowIfCancellationRequested();
                        Dispatch(Mouse(2u, 0));
                    },
                    btn => {
                        bool right = String.Equals(btn, "right", StringComparison.OrdinalIgnoreCase);
                        try { Dispatch(Mouse(right ? 16u : 4u, 0)); } catch (Exception) { }
                    },
                    () => sw.Elapsed.TotalSeconds,
                    token).ConfigureAwait(false);
            }
        }

        static readonly Regex FastPathHighRiskLabels = new Regex(
            @"提交|确认|确定|保存|发送|发布|关闭|退出|删除|清空|支付|付款|购买|下单|结算|转账|授权|卸载|注销|重启|关机|" +
            @"\b(submit|confirm|ok|save|send|publish|close|quit|exit|delete|remove|pay|buy|checkout|order|transfer|authorize)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool IsLowRiskUiaFastPathControl(DesktopFrame frame, UiaControl ctrl)
        {
            if (frame == null || ctrl == null || frame.ActiveBatch != null || frame.SkipUiaFastPath) return false;
            if (ctrl.Editable || String.IsNullOrWhiteSpace(ctrl.Name)) return false;
            if (ctrl.Role != "Button" && ctrl.Role != "Tab" && ctrl.Role != "Link" && ctrl.Role != "Menu" && ctrl.Role != "Item")
                return false;
            if (SensitiveControl(ctrl.Name) || FastPathHighRiskLabels.IsMatch(ctrl.Name)) return false;
            if (frame.Controls != null)
            {
                int matches = 0;
                foreach (var item in frame.Controls)
                {
                    if (item != null && item.Role == ctrl.Role && String.Equals(item.Name, ctrl.Name, StringComparison.Ordinal))
                    {
                        matches++;
                        if (matches > 1) return false;
                    }
                }
            }
            return true;
        }

        // Guarded native UIA Invoke fast path for verified, unique, low-risk controls.
        // Avoids borrowing/moving the user's cursor while enforcing all target, occlusion,
        // sensitive-control, and foreground guards. Returns false to fall back seamlessly
        // to visual coordinate click if unsupported or unverifiable.
        static bool TryUiaInvokeFastPath(DesktopFrame frame, UiaControl ctrl, Point targetPt, CancellationToken token)
        {
            if (!IsLowRiskUiaFastPathControl(frame, ctrl)) return false;
            if (!frame.IsFullScreen || frame.CapturedForeground == IntPtr.Zero || frame.ProcessId == 0) return false;
            try
            {
                GuardAuto(frame, token);
                IntPtr hit = WindowFromPoint(targetPt);
                if (hit == IntPtr.Zero || GetAncestor(hit, 2) != frame.CapturedForeground) return false;

                var el = AutomationElement.FromPoint(new System.Windows.Point(targetPt.X, targetPt.Y));
                AutomationElement matched = null;
                for (int depth = 0; el != null && depth < 5; depth++)
                {
                    var cur = el.Current;
                    if (cur.ProcessId == (int)frame.ProcessId && cur.IsEnabled && !cur.IsOffscreen && !cur.IsPassword &&
                        ShortRole(cur.ControlType) == ctrl.Role && CleanControlLabel(cur.Name) == ctrl.Name)
                    {
                        var r = cur.BoundingRectangle;
                        if (!r.IsEmpty)
                        {
                            int cx = (int)Math.Round(r.Left + r.Width / 2.0);
                            int cy = (int)Math.Round(r.Top + r.Height / 2.0);
                            int expX = ctrl.ScreenRect.Left + ctrl.ScreenRect.Width / 2;
                            int expY = ctrl.ScreenRect.Top + ctrl.ScreenRect.Height / 2;
                            bool geomOk = Math.Abs(cx - expX) <= 8 && Math.Abs(cy - expY) <= 8 &&
                                Math.Abs(r.Width - ctrl.ScreenRect.Width) <= 12 &&
                                Math.Abs(r.Height - ctrl.ScreenRect.Height) <= 12;
                            bool idOk = ctrl.RuntimeId == null || ctrl.RuntimeId.Length == 0 ||
                                el.GetRuntimeId().SequenceEqual(ctrl.RuntimeId);
                            if (geomOk && idOk) { matched = el; break; }
                        }
                    }
                    el = TreeWalker.ControlViewWalker.GetParent(el);
                }
                if (matched == null) return false;
                CheckControl(matched);
                CheckActionTarget(matched);
                object rawPattern;
                if (!matched.TryGetCurrentPattern(InvokePattern.Pattern, out rawPattern)) return false;
                GuardPoint(frame, targetPt, token);
                GuardAuto(frame, token);
                ((InvokePattern)rawPattern).Invoke();
                ThrowIfTakenOver(token);
                frame.UsedUiaFastPath = true;
                return true;
            }
            catch (InvalidOperationException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return false; }
        }

        // Guarded native UIA ScrollPattern fast path. Avoids borrowing/moving the user's cursor
        // when the target container exposes ScrollPattern and confirms vertical scroll delta.
        static bool TryUiaScrollFastPath(DesktopFrame frame, Point target, int delta, CancellationToken token)
        {
            if (frame == null || delta == 0 || frame.SkipUiaFastPath ||
                !frame.IsFullScreen || frame.CapturedForeground == IntPtr.Zero || frame.ProcessId == 0)
                return false;
            try
            {
                GuardAuto(frame, token);
                CheckPointSafeForAuto(target);
                IntPtr hit = WindowFromPoint(target);
                if (hit == IntPtr.Zero || GetAncestor(hit, 2) != frame.CapturedForeground) return false;

                var el = AutomationElement.FromPoint(new System.Windows.Point(target.X, target.Y));
                for (int depth = 0; el != null && depth < 7; depth++)
                {
                    var cur = el.Current;
                    if (cur.ProcessId != (int)frame.ProcessId || cur.IsPassword) return false;
                    CheckControl(el);
                    object rawPattern;
                    if (el.TryGetCurrentPattern(ScrollPattern.Pattern, out rawPattern))
                    {
                        var sp = (ScrollPattern)rawPattern;
                        var spCur = sp.Current;
                        if (spCur.VerticallyScrollable && spCur.VerticalViewSize < 99.5)
                        {
                            double before = spCur.VerticalScrollPercent;
                            if (before < 0 || (delta < 0 && before >= 99.5) || (delta > 0 && before <= 0.5))
                                return false;
                            GuardAuto(frame, token);
                            ScrollAmount amt = Math.Abs(delta) >= 4
                                ? (delta < 0 ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement)
                                : (delta < 0 ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement);
                            sp.ScrollVertical(amt);
                            double after = sp.Current.VerticalScrollPercent;
                            if (Math.Abs(after - before) < 0.05) return false;
                            ThrowIfTakenOver(token);
                            frame.UsedUiaFastPath = true;
                            return true;
                        }
                    }
                    el = TreeWalker.ControlViewWalker.GetParent(el);
                }
            }
            catch (InvalidOperationException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
            return false;
        }

        // Smooth Skydive cursor glide & autonomous execution across the desktop/window.
        // Still enforces sensitive app/control blocks, Esc急停, and instant user mouse takeover abort.
        public static void ExecuteAuto(DesktopFrame frame, AgentAction action, CancellationToken token)
        {
            ExecuteAuto(frame, action, token, IntPtr.Zero);
        }

        public static void ExecuteAuto(DesktopFrame frame, AgentAction action, CancellationToken token, IntPtr preferredExternal)
        {
            token.ThrowIfCancellationRequested();
            // Standalone actions (for example a live tool call) do not arm the
            // whole session. Drop a stale takeover from an earlier standalone
            // gesture; the armed auto loop never takes this path.
            if (!InputHook.Armed) PointerLease.Current.ClearTakeover();
            if (frame == null) throw new ArgumentNullException("frame");
            Validate(action);
            GuardAuto(frame,token);
            if (frame.ActiveBatch != null) frame.ActiveBatch.Check();
            if (GetAsyncKeyState(27) < 0) throw new OperationCanceledException();

            if (action.Kind == "wait")
            {
                if (token.WaitHandle.WaitOne(action.Delta)) token.ThrowIfCancellationRequested();
                return;
            }
            if (action.Kind == "open_app")
            {
                OpenOrFocusApp(action.Text);
                return;
            }
            if (action.Kind == "open_url")
            {
                AppCatalog.OpenUrl(action.Text);
                return;
            }
            if (action.Kind == "close")
            {
                ExecuteClose(frame.CapturedForeground!=IntPtr.Zero ? frame.CapturedForeground :
                    frame.Window != IntPtr.Zero ? frame.Window : preferredExternal, action, token);
                return;
            }
            if (action.Kind == "search")
            {
                ExecuteSearch(frame, action, token, Dispatch, preferredExternal);
                return;
            }
            if (action.Kind == "click_element")
            {
                var ctrl = ResolveElement(frame, action.ElementId);
                Point targetPt = new Point(ctrl.ScreenRect.Left + ctrl.ScreenRect.Width / 2,
                                           ctrl.ScreenRect.Top + ctrl.ScreenRect.Height / 2);
                if (PanelHandle != IntPtr.Zero) Native.DodgePointIfOverlapping(PanelHandle, targetPt);
                if (TryUiaInvokeFastPath(frame, ctrl, targetPt, token)) return;
                var beforeDown=PressGuard(frame,targetPt,token);
                GuardPoint(frame,targetPt,token);
                using (var loan = BeginPointerLoan(3000))
                {
                    GlideCursor(targetPt, token, false, frame.Speed);
                    PerformClick(false, false, token, Dispatch, beforeDown);
                }
                return;
            }

            if (action.Kind == "move" || action.Kind == "click" || action.Kind == "double_click" ||
                action.Kind == "right_click" || action.Kind == "scroll" || action.Kind == "drag")
            {
                Point target = Map(frame.Bounds, action.X, action.Y);
                if (PanelHandle != IntPtr.Zero) Native.DodgePointIfOverlapping(PanelHandle, target);
                if (action.Kind == "scroll" && TryUiaScrollFastPath(frame, target, action.Delta, token)) return;
                Action beforeDown=null;
                if (action.Kind=="move" || action.Kind=="scroll") CheckPointSafeForAuto(target);
                else
                {
                    beforeDown=PressGuard(frame,target,token);
                    GuardPoint(frame,target,token);
                }
                using (var loan = BeginPointerLoan(action.Kind == "drag" ? 10000 : 3000))
                {
                    GlideCursor(target, token, false, frame.Speed);
                    if (beforeDown==null) CheckAfterMove(frame,target,token);
                    if (action.Kind == "move")
                    {
                        // Leave the pointer over the target for hover menus; the
                        // next real movement or click returns it to the user's home.
                        loan.Park();
                        return;
                    }
                    if (action.Kind == "scroll")
                    {
                        token.ThrowIfCancellationRequested();
                        Dispatch(Mouse(0x800, action.Delta * 120));
                        ThrowIfTakenOver(token);
                        return;
                    }
                    if (action.Kind == "drag")
                    {
                        Point end = Map(frame.Bounds, action.X2, action.Y2);
                        CheckPointSafeForAuto(end);
                        GuardPoint(frame,end,token);
                        bool down = false;
                        try
                        {
                            beforeDown();
                            token.ThrowIfCancellationRequested();
                            Dispatch(Mouse(2u, 0));
                            down = true;
                            if (token.WaitHandle.WaitOne(40)) token.ThrowIfCancellationRequested();
                            GlideCursor(end, token, true);
                        }
                        finally
                        {
                            if (down) { try { Dispatch(Mouse(4u, 0)); } catch (Exception) { } }
                        }
                        ThrowIfTakenOver(token);
                        return;
                    }
                    PerformClick(action.Kind == "right_click", action.Kind == "double_click", token, Dispatch,beforeDown);
                    return;
                }
            }

            // Keyboard actions (key / type): ensure focus is NOT trapped on KoePilot's own window!
            if (RestoreExternalFocus(frame.Window != IntPtr.Zero ? frame.Window : preferredExternal))
            {
                if (token.WaitHandle.WaitOne(120)) token.ThrowIfCancellationRequested();
            }
            IntPtr fgNow = Foreground();
            if (fgNow == IntPtr.Zero || IsOwnWindow(fgNow))
                throw new InvalidOperationException("当前没有聚焦的目标应用窗口，请先点击要输入的文本框或窗口。");
            CheckForegroundNotSensitive(fgNow);
            CheckAutoFocusSafe();
            GuardAuto(frame,token);
            if (action.Kind == "key")
            {
                if ((action.Key == "f" || action.Key == "m" || action.Key == "k") && IsFocusedControlEditable())
                    throw new InvalidOperationException("当前焦点在输入框中，按 " + action.Key + " 会输入文字而非播放器快捷键；请改用 click 点击播放器按钮、double_click 视频画面，或按 f11 全屏网页。");
                PointerLease.Current.HoldKeys(true);
                try
                {
                    if (frame.ActiveBatch != null)
                    {
                        if (action.Key == "tab")
                        {
                            VerifyBatchEdit(frame, frame.ActiveBatch.Typed, token);
                            PrepareBatchTab(frame, frame.ActiveBatch, token);
                        }
                        else if (action.Key == "ctrl+a") VerifyBatchEdit(frame, frame.ActiveBatch.OriginalValue, token);
                        else if (action.Key == "enter") VerifyBatchEdit(frame, frame.ActiveBatch.Typed, token);
                    }
                    token.ThrowIfCancellationRequested();
                    if (action.HoldMs > 0)
                        DispatchKeyHold(action.Key, action.HoldMs, token, Dispatch, () => GuardAuto(frame, token, false));
                    else
                        DispatchKey(action.Key, Dispatch);
                }
                finally { PointerLease.Current.HoldKeys(false); }
                ThrowIfTakenOver(token);
                return;
            }
            if (action.Kind == "type")
            {
                if (action.HasPoint)
                {
                    Point pt = Map(frame.Bounds, action.X, action.Y);
                    if (PanelHandle != IntPtr.Zero) Native.DodgePointIfOverlapping(PanelHandle, pt);
                    var beforeDown = PressGuard(frame, pt, token);
                    GuardPoint(frame, pt, token);
                    using (var loan = BeginPointerLoan(3000))
                    {
                        GlideCursor(pt, token, false, frame.Speed);
                        PerformClick(false, false, token, Dispatch, beforeDown);
                    }
                    if (token.WaitHandle.WaitOne(110)) token.ThrowIfCancellationRequested();
                }
                frame.BeforeTyping = ReadTypedEdit(frame, action, token);
                GuardAuto(frame, token);
                CheckAutoFocusSafe();
                if (frame.ActiveBatch != null) VerifyBatchSelection(frame, token);
                var boundEdit = BindTypingTarget(frame, action, token);
                PointerLease.Current.HoldKeys(true);
                try
                {
                    if (action.ClearFirst)
                    {
                        GuardTypingTarget(frame,boundEdit,token);
                        DispatchKey("ctrl+a", Dispatch);
                        if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
                        GuardTypingTarget(frame,boundEdit,token);
                        DispatchKey("backspace", Dispatch);
                        if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
                    }
                    SendUnicodeText(action.Text, () => {
                        GuardTypingTarget(frame,boundEdit,token);
                        if (frame.ActiveBatch != null) VerifyBatchEdit(frame, null, token);
                        token.ThrowIfCancellationRequested();
                    }, Dispatch, ActionTempo.KeyInterval(frame.Speed));
                    if (action.PressEnter)
                    {
                        if (token.WaitHandle.WaitOne(45)) token.ThrowIfCancellationRequested();
                        GuardTypingTarget(frame,boundEdit,token);
                        DispatchKey("enter", Dispatch);
                    }
                }
                finally { PointerLease.Current.HoldKeys(false); }
                ThrowIfTakenOver(token);
            }
        }

        // Bind "current" once. A later focus change must never redirect a close.
        internal static DestructiveSnapshot ResolveCloseSnapshot(IntPtr preferredWindow, AgentAction action)
        {
            if (!String.IsNullOrWhiteSpace(action.Text))
            {
                string query = action.Text.Trim();
                if (AppCatalog.IsBlockedName(query))
                    throw new InvalidOperationException("已拦截对受保护应用的自动关闭操作。");
                // A web page mentioning "Notepad" is not the Notepad application.
                foreach (var w in Target.Available())
                {
                    var snap = CaptureSnapshot(w.Handle);
                    if (snap != null && snap.Pid == w.Pid && MatchesCloseApp(snap.ProcessName, query)) return snap;
                }
                throw new InvalidOperationException("未找到已打开的「" + query + "」窗口。");
            }
            IntPtr target = preferredWindow == IntPtr.Zero ? Foreground() : preferredWindow;
            if (target == IntPtr.Zero || target != Foreground() || IsOwnWindow(target)) throw new FocusChanged();
            var before = CaptureSnapshot(target);
            if (before == null) throw new FocusChanged();
            return before;
        }

        internal static bool ExecuteClose(IntPtr preferredWindow, AgentAction action, CancellationToken token,
            DestructiveSnapshot expected = null)
        {
            token.ThrowIfCancellationRequested();
            CloseTarget ct;
            if (!DestructiveGuard.TryParseTarget(action.CloseTarget, out ct))
                throw new InvalidOperationException("无效的关闭目标类型。");
            bool named = !String.IsNullOrWhiteSpace(action.Text);
            var before = expected ?? ResolveCloseSnapshot(preferredWindow, action);
            IntPtr targetHwnd = before.Window;
            if (named ? (AppCatalog.IsBlockedName(action.Text) || !MatchesCloseApp(before.ProcessName, action.Text)) :
                (preferredWindow != IntPtr.Zero && preferredWindow != targetHwnd)) throw new FocusChanged();
            CheckCloseWindow(targetHwnd);
            GuardAuto(null, token);
            RequireCloseMatch(before, CaptureSnapshot(targetHwnd), ct, Foreground(), !named);

            if (ct == CloseTarget.Tab)
            {
                if (named && Foreground() != targetHwnd)
                {
                    BringWindowToFront(targetHwnd);
                    if (token.WaitHandle.WaitOne(140)) token.ThrowIfCancellationRequested();
                }
                GuardAuto(null, token);
                RequireCloseMatch(before, CaptureSnapshot(targetHwnd), ct, Foreground(), true);
                token.ThrowIfCancellationRequested();
                DispatchKey("ctrl+w", Dispatch);
                if (token.WaitHandle.WaitOne(360)) token.ThrowIfCancellationRequested();
                // Never escalate a tab request to SC_CLOSE if the title did not change.
                return !IsWindowVisible(targetHwnd) || DidTabChange(before, CaptureSnapshot(targetHwnd));
            }

            if (ct == CloseTarget.Window)
            {
                token.ThrowIfCancellationRequested();
                PostMessage(targetHwnd, 0x0112, (IntPtr)0xF060, IntPtr.Zero); // WM_SYSCOMMAND SC_CLOSE
                if (token.WaitHandle.WaitOne(320)) token.ThrowIfCancellationRequested();
                return !IsWindowVisible(targetHwnd);
            }

            // CloseTarget.App: gracefully close all visible non-sensitive windows of the matching process name
            var matchingWindows = Target.Available().Where(w => {
                if (w.Pid == before.Pid) return true;
                try
                {
                    using (var p = Process.GetProcessById((int)w.Pid))
                        return !String.IsNullOrEmpty(before.ProcessName) &&
                            String.Equals(p.ProcessName, before.ProcessName, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception) { return false; }
            }).ToList();

            RequireCloseMatch(before, CaptureSnapshot(targetHwnd), ct, Foreground(), !named);
            foreach (var w in matchingWindows)
            {
                GuardAuto(null, token);
                if (!w.IsValid()) continue;
                CheckCloseWindow(w.Handle);
                token.ThrowIfCancellationRequested();
                if (!w.IsValid()) continue;
                PostMessage(w.Handle, 0x0112, (IntPtr)0xF060, IntPtr.Zero);
            }
            if (token.WaitHandle.WaitOne(400)) token.ThrowIfCancellationRequested();
            return !IsWindowVisible(targetHwnd) && matchingWindows.All(w => !IsWindowVisible(w.Handle));
        }

        // Atomic search with focus handoff, address-bar / search-box focus, Unicode typing,
        // and strict UIA readback with trailing inline-autocomplete stripping before pressing Enter.
        internal static void ExecuteSearch(DesktopFrame frame, AgentAction action, CancellationToken token, InputSink send)
        {
            ExecuteSearch(frame, action, token, send, IntPtr.Zero);
        }

        internal static void ExecuteSearch(DesktopFrame frame, AgentAction action, CancellationToken token, InputSink send, IntPtr preferredExternal)
        {
            token.ThrowIfCancellationRequested();
            Validate(action);
            SearchGuard.DiscardUnusedPoint(action);
            string scope = action.Scope.Trim().ToLowerInvariant();
            string text = action.Text.Trim();
            if (scope == "navigate")
            {
                string safeUrl = SearchHelper.NormalizeNavigateUrl(text);
                if (safeUrl == null) throw new SearchInterrupted("网址无法核对，已停止跳转。");
                AppCatalog.OpenUrl(safeUrl);
                return;
            }

            if (RestoreExternalFocus(frame.Window != IntPtr.Zero ? frame.Window :
                (frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : preferredExternal)) &&
                token.WaitHandle.WaitOne(140)) token.ThrowIfCancellationRequested();

            IntPtr fg = frame.Window != IntPtr.Zero ? frame.Window :
                (frame.CapturedForeground != IntPtr.Zero && Foreground() == frame.CapturedForeground
                    ? frame.CapturedForeground : Foreground());
            uint pid;
            if (fg == IntPtr.Zero || IsOwnWindow(fg) || GetWindowThreadProcessId(fg, out pid) == 0)
                throw new SearchInterrupted("未找到可搜索的前台窗口。");
            string procName;
            string title = CheckForegroundNotSensitive(fg, out procName);
            bool realBrowser = SearchHelper.IsBrowserProcess(procName);
            bool address = scope == "web";
            bool browser = address ? realBrowser : (realBrowser || scope == "page");
            var window = new Target { Handle = fg, Pid = pid, Name = title };
            Action verifyWindow = delegate {
                GuardAuto(frame, token, address);
                CheckForegroundNotSensitive(fg);
                var caption = new StringBuilder(512);
                Native.GetWindowText(fg, caption, caption.Capacity);
                if (Foreground() != fg || (!Native.IsWindowVisible(fg) || Native.IsIconic(fg)) ||
                    (address && title != "桌面" && caption.ToString().Trim() != title))
                    throw new SearchInterrupted("搜索窗口或标签页已切换，已停止输入。");
            };
            verifyWindow();

            Point? box = null;
            if (address)
            {
                if (!realBrowser)
                {
                    AppCatalog.OpenUrl("https://www.bing.com/search?q=" + Uri.EscapeDataString(text));
                    return;
                }
                DispatchKey("ctrl+l", send);
            }
            else
            {
                if (action.HasPoint) box = Map(frame.Bounds, action.X, action.Y);
                else if (realBrowser) box = FindWebPageSearchBox(fg, frame.Bounds, token);
                else if (frame.Controls != null)
                {
                    var field = frame.Controls.FirstOrDefault(c => c.Editable &&
                        SearchGuard.MatchesField(c.Name, false, false, false, false));
                    if (field != null)
                        box = new Point(field.ScreenRect.Left + field.ScreenRect.Width / 2,
                                        field.ScreenRect.Top + field.ScreenRect.Height / 2);
                }

                verifyWindow();
                if (box.HasValue)
                {
                    Point point = box.Value;
                    if (PanelHandle != IntPtr.Zero) Native.DodgePointIfOverlapping(PanelHandle, point);
                    CheckHit(fg, point);
                    var beforeDown = PressGuard(frame, point, token);
                    GuardPoint(frame, point, token);
                    using (var loan = BeginPointerLoan(3000))
                    {
                        GlideCursor(point, token, false, frame.Speed);
                        PerformClick(false, false, token, send, delegate {
                            beforeDown();
                            CheckHit(fg, point);
                            verifyWindow();
                        });
                    }
                }
                else if (realBrowser)
                    throw new InvalidOperationException("未找到站内搜索框。请根据截图用带有搜索框坐标的 search 操作重试。");
                else if (title == "桌面")
                    throw new InvalidOperationException("请先打开目标应用，再在应用中搜索。");
                else
                    DispatchKey(String.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase) ? "ctrl+e" : "ctrl+f", send);
            }
            PointerLease.Current.HoldKeys(true);
            try
            {
                if (token.WaitHandle.WaitOne(address ? 145 : 165)) token.ThrowIfCancellationRequested();
                verifyWindow();
                EnterSearch(window, box.HasValue && !address ? realBrowser : browser, address, box, text, verifyWindow, token, send, frame.Speed);
            }
            finally { PointerLease.Current.HoldKeys(false); }
        }

        static void CheckPointSafeForAuto(Point p)
        {
            IntPtr hitHwnd = WindowFromPoint(p);
            if (hitHwnd != IntPtr.Zero)
            {
                IntPtr root = GetAncestor(hitHwnd, 2);
                if (root != IntPtr.Zero) CheckForegroundNotSensitive(root);
            }
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
                if (el != null)
                {
                    CheckControl(el);
                    CheckActionTarget(el);
                }
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception) { } // UIA timeout or non-UIA surface; window-level guard still applied.
        }

        // Check the actual focused control after any click. A model-provided
        // coordinate or a role from an earlier screenshot is not a typing license.
        static int[] BindTypingTarget(DesktopFrame frame, AgentAction action, CancellationToken token)
        {
            GuardAuto(frame,token);
            var focused = AutomationElement.FocusedElement;
            CheckControl(focused);
            CheckActionTarget(focused);
            var info = focused.Current;
            if (info.ProcessId != frame.ProcessId || !info.HasKeyboardFocus || info.IsOffscreen || !info.IsEnabled)
                throw new FocusChanged();
            var target = AXSurfaceSnapshot.FromFrame(frame);
            target.FocusedRole = info.ControlType.ProgrammaticName.Replace("ControlType.", "");
            target.FocusedIsEditable = !Object.Equals(focused.GetCurrentPropertyValue(ValuePattern.IsReadOnlyProperty, true),true)
                && (info.ControlType==ControlType.Edit || info.ControlType==ControlType.Document ||
                    info.ControlType==ControlType.ComboBox && Object.Equals(focused.GetCurrentPropertyValue(ValuePattern.IsReadOnlyProperty,true),false));
            var decision = TextInputGate.Evaluate(target, action.Text, frame.TypingLicense, false, frame.TypingGoal);
            if (!decision.Allowed || decision.NumericOnly && (action.PressEnter || action.ClearFirst))
                throw new InvalidOperationException("未能核实可编辑的输入目标（当前焦点：" +
                    (String.IsNullOrEmpty(target.FocusedRole) ? "未知" : target.FocusedRole) +
                    "），已停止输入。请先点击目标编辑区空白处聚焦。");
            if (frame.TypingLicense != null && frame.TypingLicense.IsOpaqueR2 &&
                (action.PressEnter || action.ClearFirst || action.HasPoint))
                throw new InvalidOperationException("当前只能填写已定位的草稿，不能重新定位、覆盖或直接提交。");
            var id = focused.GetRuntimeId();
            if (id==null || id.Length==0) throw new FocusChanged();
            return id;
        }

        static void GuardTypingTarget(DesktopFrame frame, int[] id, CancellationToken token)
        {
            GuardAuto(frame,token,false);
            var focused = AutomationElement.FocusedElement;
            CheckControl(focused);
            if (!id.SequenceEqual(focused.GetRuntimeId())) throw new FocusChanged();
            token.ThrowIfCancellationRequested();
        }

        static void CheckAutoFocusSafe()
        {
            try
            {
                var focused = AutomationElement.FocusedElement;
                if (focused != null) CheckControl(focused);
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception) { }
        }

        static bool TryReadFocusedMeta(uint expectedPid, out string role, out bool editable)
        {
            role = "";
            editable = false;
            try
            {
                var focused = AutomationElement.FocusedElement;
                if (focused == null) return false;
                var info = focused.Current;
                if (info.ProcessId != expectedPid || !info.HasKeyboardFocus || info.IsOffscreen || !info.IsEnabled)
                    return false;
                role = info.ControlType == null ? "" : info.ControlType.ProgrammaticName.Replace("ControlType.", "");
                bool readOnly = Object.Equals(focused.GetCurrentPropertyValue(ValuePattern.IsReadOnlyProperty, true), true);
                editable = !readOnly && (info.ControlType == ControlType.Edit || info.ControlType == ControlType.Document ||
                    info.ControlType == ControlType.ComboBox && Object.Equals(focused.GetCurrentPropertyValue(ValuePattern.IsReadOnlyProperty, true), false));
                return true;
            }
            catch (Exception) { return false; }
        }

        static bool IsFocusedControlEditable()
        {
            try
            {
                var focused = AutomationElement.FocusedElement;
                if (focused == null) return false;
                var type = focused.Current.ControlType;
                return (type == ControlType.Edit || type == ControlType.ComboBox) && focused.Current.HasKeyboardFocus;
            }
            catch (Exception) { return false; }
        }

        static void GlideCursor(Point target, CancellationToken token, bool dragging = false, ActionSpeed speed = ActionSpeed.Balanced)
        {
            Point start;
            if (!GetCursorPos(out start)) throw Changed();
            ThrowIfTakenOver(token);
            double dx = target.X - start.X, dy = target.Y - start.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            token.ThrowIfCancellationRequested();
            if (dist < 4) { if (!SetCursorPos(target.X, target.Y)) throw Changed(); return; }

            int durationMs = dragging ? Math.Max(150, Math.Min(300, (int)(100 + dist * .14))) :
                Math.Max(60, Math.Min(115, (int)(51 + dist * .055)));
            if (!dragging) durationMs = ActionTempo.Glide(durationMs, speed);
            var timer = Stopwatch.StartNew();
            Point expected = start;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ThrowIfTakenOver(token);
                if (GetAsyncKeyState(27) < 0) throw new OperationCanceledException();
                if (!dragging && (GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0))
                    throw new UserTakeoverException(TakeoverSource.PointerClick, "检测到手动鼠标操作，已暂停自动操控。");
                Point actual;
                if (GetCursorPos(out actual) &&
                    (Math.Abs(actual.X - expected.X) > 36 || Math.Abs(actual.Y - expected.Y) > 36))
                    throw new UserTakeoverException(TakeoverSource.PointerMove, "检测到你移动了鼠标，已交还控制权并暂停。");

                double u = Math.Min(1.0, (timer.ElapsedMilliseconds + 6) / (double)durationMs);
                double ease = u * u * (3.0 - 2.0 * u);
                int nx = start.X + (int)Math.Round(dx * ease);
                int ny = start.Y + (int)Math.Round(dy * ease);
                if (!SetCursorPos(nx, ny)) throw Changed();
                expected = new Point(nx, ny);
                if (u>=1) break;
                if (token.WaitHandle.WaitOne(9)) token.ThrowIfCancellationRequested();
            }
        }

        static readonly HashSet<string> CodeEditorProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Code", "Antigravity", "Cursor", "devenv", "idea64", "pycharm64", "webstorm64", "rider64"
        };

        static Target FindOpenWindow(string query)
        {
            string[] aliases = AppCatalog.ExpandAliases(query);
            var open = Target.Available(true);
            // 1. Prefer exact process name match first (including minimized windows so SW_RESTORE brings them back).
            foreach (var win in open)
            {
                try
                {
                    using (var proc = Process.GetProcessById((int)win.Pid))
                    {
                        string pname = proc.ProcessName ?? "";
                        if (aliases.Any(a => pname.Equals(a, StringComparison.OrdinalIgnoreCase)))
                            return win;
                    }
                }
                catch (Exception) { }
            }
            // 2. Fallback to window title match, skipping code editors whose open file tabs merely mention the keyword.
            foreach (var win in open)
            {
                string pname = "";
                try
                {
                    using (var proc = Process.GetProcessById((int)win.Pid)) pname = proc.ProcessName ?? "";
                }
                catch (Exception) { }
                if (CodeEditorProcesses.Contains(pname) &&
                    !aliases.Any(a => pname.Equals(a, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (aliases.Any(a => a.Length >= 2 && win.Name.IndexOf(a, StringComparison.OrdinalIgnoreCase) >= 0))
                    return win;
            }
            return null;
        }

        internal static void OpenOrFocusApp(string rawName)
        {
            string query = (rawName ?? "").Trim();
            if (query.Length == 0) throw new InvalidOperationException("未指定要切换或打开的应用。");
            if (AppCatalog.IsBlockedName(query))
                throw new InvalidOperationException("已拦截打开受保护或终端类应用。");

            // 1. Focus an already-open non-sensitive window first.
            var existing = FindOpenWindow(query);
            if (existing != null)
            {
                BringWindowToFront(existing.Handle);
                return;
            }

            // 2. Launch any safe user-installed app discovered from Start Menu / Desktop / App Paths / UWP.
            var shortcut = AppCatalog.FindShortcut(query);
            if (shortcut != null)
            {
                AppCatalog.Launch(shortcut);
                return;
            }

            // 3. Launch standard built-in Windows apps (Notepad, Calculator, Paint, Explorer, Edge).
            string exe = AppCatalog.FindSystemExecutable(query);
            if (exe != null)
            {
                try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); }
                catch (Win32Exception ex) { throw new InvalidOperationException("启动内置应用「" + query + "」失败：" + ex.Message); }
                return;
            }

            // 4. For well-known web services not installed locally, open safely in the user's browser.
            string webUrl = AppCatalog.FindKnownWebUrl(query);
            if (webUrl != null)
            {
                AppCatalog.OpenUrl(webUrl);
                return;
            }

            throw new InvalidOperationException("本机未安装「" + query + "」桌面应用。如果是网站，请直接用 open_url 打开对应 https:// 网址。");
        }

        internal static void BringWindowToFront(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            if (IsIconic(hwnd)) Native.ShowWindow(hwnd, 9); // SW_RESTORE
            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd) return;
            uint curTid = GetCurrentThreadId();
            uint fgPid, targetPid;
            uint fgTid = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out fgPid);
            uint targetTid = GetWindowThreadProcessId(hwnd, out targetPid);
            bool attachedFg = false, attachedTarget = false;
            try
            {
                AllowSetForegroundWindow(unchecked((uint)-1));
                if (fgTid != 0 && fgTid != curTid) attachedFg = AttachThreadInput(curTid, fgTid, true);
                if (targetTid != 0 && targetTid != curTid && targetTid != fgTid) attachedTarget = AttachThreadInput(curTid, targetTid, true);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                if (GetForegroundWindow() != hwnd) SwitchToThisWindow(hwnd, true);
            }
            catch (Exception) { }
            finally
            {
                if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
                if (attachedFg) AttachThreadInput(curTid, fgTid, false);
            }
        }

        public static void QuickScroll(int delta)
        {
            GuardAuto(null,CancellationToken.None);
            IntPtr active=Foreground();
            Point cursor, now;
            if (active==IntPtr.Zero || IsOwnWindow(active) || !GetCursorPos(out cursor) ||
                GetAncestor(WindowFromPoint(cursor),2)!=active)
                throw new InvalidOperationException("请把鼠标移到前台需要滚动的窗口。");
            CheckPointSafeForAuto(cursor);
            GuardAuto(null,CancellationToken.None);
            if (Foreground()!=active || !GetCursorPos(out now) || now!=cursor ||
                GetAncestor(WindowFromPoint(now),2)!=active) throw new FocusChanged();
            Dispatch(Mouse(0x800, delta * 120));
        }

        private static readonly int[] Modifiers = { 1, 2, 4, 5, 6, 16, 17, 18, 27, 91, 92 };
        private static void BeforeInput(DesktopFrame frame, CancellationToken token)
        {
            CheckLive(frame);
            ThrowIfTakenOver(token);
            if (Modifiers.Any(key => GetAsyncKeyState(key) < 0))
                throw new InvalidOperationException("检测到手动按键或鼠标操作，已停止。");
            token.ThrowIfCancellationRequested();
        }

        private static INPUT Mouse(uint flags, int data)
        {
            var result = new INPUT();
            result.data.mouse.flags = flags;
            result.data.mouse.mouseData = data;
            return result;
        }

        private static INPUT Key(ushort vk, ushort scan, uint flags)
        {
            var result = new INPUT { type = 1 };
            result.data.key.vk = vk;
            result.data.key.scan = scan;
            result.data.key.flags = flags;
            return result;
        }

        private static void Dispatch(params INPUT[] events)
        {
            int size = Marshal.SizeOf(typeof(INPUT));
            uint count = SendInput((uint)events.Length, events, size);
            if (count == events.Length) return;
            // On a partial insertion release the keys/buttons that might still be held.
            if (count > 0)
                for (int i = (int)count; i < events.Length; i++)
                {
                    INPUT next = events[i];
                    if (next.type == 1 ? (next.data.key.flags & 2) != 0 : (next.data.mouse.flags & 20) != 0)
                        SendInput(1, new[] { next }, size);
                }
            throw new InvalidOperationException("Windows 拒绝了输入，请确认目标窗口未以管理员权限运行。");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left, top, right, bottom;
            public Rectangle Rectangle { get { return Rectangle.FromLTRB(left, top, right, bottom); } }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct GUIINFO
        {
            public int size, flags;
            public IntPtr active, focus, capture, menu, moveSize, caret;
            public RECT caretRect;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT { public uint type; public Data data; }
        [StructLayout(LayoutKind.Explicit)]
        internal struct Data
        {
            [FieldOffset(0)] public MOUSEINPUT mouse;
            [FieldOffset(0)] public KEYBDINPUT key;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT { public int x, y, mouseData; public uint flags, time; public UIntPtr extra; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public UIntPtr extra; }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hwnd, bool fAltTab);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint dwProcessId);
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint tid, ref GUIINFO info);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int size);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint key, out RECT rect, int bytes);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, [In] INPUT[] data, int size);
    }
}
