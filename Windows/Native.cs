using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Threading;
using RectI = System.Drawing.Rectangle;

namespace KoePilot.Windows
{
    internal sealed class Target
    {
        public IntPtr Handle;
        public string Name;
        public uint Pid;
        public override string ToString() { return Name; }

        public bool IsValid()
        {
            uint pid;
            return Handle != IntPtr.Zero && Native.GetWindowThreadProcessId(Handle, out pid) != 0 &&
                pid == Pid && Native.IsWindowVisible(Handle) && !Native.IsIconic(Handle);
        }

        internal static List<Target> Available(bool includeMinimized = false)
        {
            var result = new List<Target>();
            Native.EnumWindows(delegate(IntPtr w, IntPtr data) {
                uint pid;
                int cloaked;
                if (!Native.IsWindowVisible(w) || (!includeMinimized && Native.IsIconic(w)) ||
                    Desktop.IsOwnWindow(w) || Native.GetWindowThreadProcessId(w, out pid) == 0 ||
                    (Native.GetWindowLong(w, -20) & 0x80) != 0 ||
                    (Native.DwmGetWindowAttribute(w, 14, out cloaked, 4) == 0 && cloaked != 0))
                    return true;
                var text = new StringBuilder(512);
                if (Native.GetWindowText(w, text, text.Capacity) == 0) return true;
                string name = text.ToString().Trim();
                if (name.Length == 0) return true;
                var cls = new StringBuilder(256);
                Native.GetClassName(w, cls, cls.Capacity);
                try
                {
                    using (var process = Process.GetProcessById((int)pid))
                    {
                        if (Desktop.IsSensitive(process.ProcessName, cls.ToString(), name)) return true;
                    }
                }
                catch (Exception) { return true; } // inaccessible or already closed
                result.Add(new Target { Handle = w, Name = name, Pid = pid });
                return true;
            }, IntPtr.Zero);
            return result;
        }
    }

    internal sealed class Shortcuts : IDisposable
    {
        readonly IntPtr handle;
        readonly HwndSource source;
        readonly Action show, stop, voiceToggle;
        bool esc;
        public readonly bool Registered;
        public readonly bool VoiceRegistered;

        public Shortcuts(Window window, Action onShow, Action onStop)
            : this(window, onShow, onStop, null) { }

        public Shortcuts(Window window, Action onShow, Action onStop, Action onVoiceToggle)
        {
            handle = new WindowInteropHelper(window).EnsureHandle();
            source = HwndSource.FromHwnd(handle);
            source.AddHook(Hook);
            show = onShow;
            stop = onStop;
            voiceToggle = onVoiceToggle;
            Registered = Native.RegisterHotKey(handle, 1, 0x4003, 0x20); // Ctrl+Alt+Space, no repeat
            VoiceRegistered = onVoiceToggle != null && Native.RegisterHotKey(handle, 3, 0x4001, 0x20); // Alt+Space, no repeat
        }

        public bool Escape(bool enable)
        {
            if (enable && !esc) esc = Native.RegisterHotKey(handle, 2, 0x4000, 27);
            if (!enable && esc) { Native.UnregisterHotKey(handle, 2); esc = false; }
            return esc;
        }

        IntPtr Hook(IntPtr hwnd, int msg, IntPtr id, IntPtr keys, ref bool handled)
        {
            if (msg == 0x312)
            {
                int hotId = id.ToInt32();
                if (hotId == 1) show();
                if (hotId == 2 && esc) stop();
                if (hotId == 3 && voiceToggle != null) voiceToggle();
                handled = true;
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            Escape(false);
            if (Registered) Native.UnregisterHotKey(handle, 1);
            if (VoiceRegistered) Native.UnregisterHotKey(handle, 3);
            source.RemoveHook(Hook);
        }
    }

    internal static class Native
    {
        internal delegate bool EnumProc(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumProc func, IntPtr data);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] internal static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] internal static extern int GetClassName(IntPtr window, StringBuilder name, int count);
        [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(IntPtr window, int attr, out int value, int size);
        [DllImport("user32.dll")] internal static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] internal static extern int SetWindowLong(IntPtr window, int index, int value);
        [DllImport("user32.dll")] internal static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int left, int top, int width, int height, int flags);
        [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr handle, int id, int modifiers, int key);
        [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr handle, int id);
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr handle, int cmd);
        [DllImport("user32.dll")] internal static extern bool SetWindowDisplayAffinity(IntPtr handle, uint affinity);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Edges rect);
        [StructLayout(LayoutKind.Sequential)]
        struct Edges { public int L, T, R, B; }

        public static bool ExcludeFromCapture(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return false;
            try { return SetWindowDisplayAffinity(hwnd, 0x00000011); } // WDA_EXCLUDEFROMCAPTURE (Win10 2004+ / Win11)
            catch (Exception) { return false; }
        }

        public static RectI Bounds(IntPtr window)
        {
            Edges e;
            return GetWindowRect(window, out e) ? RectI.FromLTRB(e.L, e.T, e.R, e.B) : RectI.Empty;
        }

        // Keep a resized panel on the same physical work area, even with mixed DPIs.
        public static void Fit(Window window, System.Drawing.Point? avoid)
        {
            if (!window.IsVisible) return;
            var hwnd = new WindowInteropHelper(window).Handle;
            var old = Bounds(hwnd);
            var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            var dpi = PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice;
            window.MaxHeight = Math.Max(240, area.Height / dpi.M22);
            int x = Math.Max(area.Left, Math.Min(old.X, area.Right - old.Width));
            int y = Math.Max(area.Top, Math.Min(old.Y, area.Bottom - old.Height));
            if (avoid.HasValue && RectI.Inflate(new RectI(x, y, old.Width, old.Height), 30, 30).Contains(avoid.Value))
            {
                x = avoid.Value.X < area.Left + area.Width / 2 ? area.Right - old.Width : area.Left;
                y = avoid.Value.Y < area.Top + area.Height / 2 ? area.Bottom - old.Height : area.Top;
            }
            if (old.X != x || old.Y != y)
                SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x15);
        }

        // Skydive-style top-center capsule placement matching macOS OverlayPlacement.swift:
        // stays docked 8px from the top edge and dodges cleanly away from any active click target.
        public static void DockTopCenter(Window window, System.Drawing.Point? avoid, bool preserveUserPos)
        {
            if (!window.IsVisible) return;
            var hwnd = new WindowInteropHelper(window).Handle;
            var old = Bounds(hwnd);
            var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            var dpi = PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice;
            window.MaxHeight = Math.Max(240, area.Height / dpi.M22);
            int w = Math.Max(120, old.Width);
            int h = Math.Max(42, old.Height);
            int x = preserveUserPos
                ? Math.Max(area.Left + 8, Math.Min(old.X, area.Right - w - 8))
                : area.Left + (area.Width - w) / 2;
            int y = preserveUserPos
                ? Math.Max(area.Top + 8, Math.Min(old.Y, area.Bottom - h - 8))
                : area.Top + 8;

            if (avoid.HasValue && RectI.Inflate(new RectI(x, y, w, h), 44, 34).Contains(avoid.Value))
            {
                var candidates = new[] {
                    new System.Drawing.Point(area.Right - w - 12, area.Top + 8),
                    new System.Drawing.Point(area.Left + 12, area.Top + 8),
                    new System.Drawing.Point(area.Left + (area.Width - w) / 2, area.Bottom - h - 12),
                    new System.Drawing.Point(area.Right - w - 12, area.Bottom - h - 12)
                };
                foreach (var c in candidates)
                {
                    if (!RectI.Inflate(new RectI(c.X, c.Y, w, h), 44, 34).Contains(avoid.Value))
                    {
                        x = c.X; y = c.Y;
                        break;
                    }
                }
            }
            if (old.X != x || old.Y != y)
                SetWindowPos(hwnd, new IntPtr(-1), x, y, 0, 0, 0x15);
        }

        // Synchronously shifts KoePilot's floating HUD window out of the way from any thread
        // before WindowFromPoint / SendInput runs, preventing top-center search-bar self-occlusion.
        public static void DodgePointIfOverlapping(IntPtr panelHwnd, System.Drawing.Point avoid)
        {
            if (panelHwnd == IntPtr.Zero || !IsWindowVisible(panelHwnd)) return;
            var old = Bounds(panelHwnd);
            if (old.IsEmpty || !RectI.Inflate(old, 48, 38).Contains(avoid)) return;
            var area = System.Windows.Forms.Screen.FromHandle(panelHwnd).WorkingArea;
            int w = Math.Max(120, old.Width);
            int h = Math.Max(42, old.Height);
            var candidates = new[] {
                new System.Drawing.Point(area.Right - w - 12, area.Top + 8),
                new System.Drawing.Point(area.Left + 12, area.Top + 8),
                new System.Drawing.Point(area.Left + (area.Width - w) / 2, area.Bottom - h - 12),
                new System.Drawing.Point(area.Right - w - 12, area.Bottom - h - 12)
            };
            foreach (var c in candidates)
            {
                if (!RectI.Inflate(new RectI(c.X, c.Y, w, h), 48, 38).Contains(avoid))
                {
                    SetWindowPos(panelHwnd, new IntPtr(-1), c.X, c.Y, 0, 0, 0x15);
                    return;
                }
            }
        }

        public static void CenterOnScreen(Window window)
        {
            if (!window.IsVisible) return;
            var hwnd = new WindowInteropHelper(window).Handle;
            var old = Bounds(hwnd);
            var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            var dpi = PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice;
            window.MaxHeight = Math.Max(320, area.Height / dpi.M22 - 32);
            int x = area.Left + Math.Max(8, (area.Width - old.Width) / 2);
            int y = area.Top + Math.Max(8, (area.Height - old.Height) / 2);
            SetWindowPos(hwnd, new IntPtr(-1), x, y, 0, 0, 0x15);
        }
    }
}
