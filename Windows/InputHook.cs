using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace KoePilot.Windows
{
    // Low-level keyboard/mouse observer, inspired by SayHand's input_hook.rs
    // (MIT, Lenfaa/sayhand). Hooks are passive unless KoePilot is armed for an
    // automatic task or holds the pointer on loan:
    // - injected events (our own SendInput) are ignored;
    // - real clicks/wheels/keys during an armed task mean the user takes over;
    // - while the pointer is on loan, user movement is held back and added to
    //   the home point; a real click or wheel is swallowed so it can never hit
    //   the target the executor is borrowing the pointer for;
    // - clicks/keys inside KoePilot's own windows and the KoePilot push-to-talk
    //   hotkey (Alt+Space / Ctrl+Alt+Space) are never treated as takeover.
    internal static class InputHook
    {
        const int WhMouseLl = 14;
        const int WhKeyboardLl = 13;
        const int WmQuit = 0x0012;
        const int WmMouseMove = 0x0200;
        const int WmLButtonDown = 0x0201, WmLButtonUp = 0x0202;
        const int WmRButtonDown = 0x0204, WmRButtonUp = 0x0205;
        const int WmMButtonDown = 0x0207, WmMButtonUp = 0x0208;
        const int WmMouseWheel = 0x020A, WmXButtonDown = 0x020B, WmXButtonUp = 0x020C, WmMouseHWheel = 0x020E;
        const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
        const uint LlMouseInjected = 0x01, LlMouseLowerIl = 0x02;
        const uint LlKeyInjected = 0x10, LlKeyLowerIl = 0x02;

        static readonly object gate = new object();
        static readonly int OwnPid = Process.GetCurrentProcess().Id;
        static Thread hookThread;
        static uint hookThreadId;
        static IntPtr mouseHook, keyHook;
        static HookProc mouseProc, keyProc;
        static volatile bool installed;
        static volatile bool armed;
        static int takeoverNotified;
        static string lastError = "";
        internal static event Action<TakeoverSource> TakeoverTriggered;
        static int callbackErrors;
        static int hiddenButtons;
        static readonly bool[] HiddenKeys = new bool[256];
        // Timestamps for v0.6.2 AudioInputGuard (1.25s typing holdoff + synthetic correlation)
        // and v0.6.4 OpaqueTaskContext 5-HID interactive check (never counts mouse-move).
        static long lastPhysicalKeyDownUtcTicks;
        static long lastSyntheticKeyDownUtcTicks;
        static long lastInteractiveHidUtcTicks;

        internal static bool Installed { get { return installed; } }
        internal static bool Armed { get { return armed; } }
        internal static string LastError { get { return lastError; } }
        internal static int CallbackErrors { get { return callbackErrors; } }

        internal static void RecordSyntheticKeystroke()
        {
            Interlocked.Exchange(ref lastSyntheticKeyDownUtcTicks, DateTime.UtcNow.Ticks);
        }

        internal static double SecondsSincePhysicalKeyDown()
        {
            long ticks = Interlocked.Read(ref lastPhysicalKeyDownUtcTicks);
            return ticks == 0 ? -1.0 : Math.Max(0.0, (DateTime.UtcNow.Ticks - ticks) / (double)TimeSpan.TicksPerSecond);
        }

        internal static double SecondsSinceSyntheticKeyDown()
        {
            long ticks = Interlocked.Read(ref lastSyntheticKeyDownUtcTicks);
            return ticks == 0 ? -1.0 : Math.Max(0.0, (DateTime.UtcNow.Ticks - ticks) / (double)TimeSpan.TicksPerSecond);
        }

        internal static bool InteractiveHidTouchedSince(DateTime sinceUtc)
        {
            long ticks = Interlocked.Read(ref lastInteractiveHidUtcTicks);
            return ticks != 0 && ticks > sinceUtc.Ticks;
        }

        internal static bool EnsureStarted()
        {
            lock (gate)
            {
                if (installed) return true;
                if (hookThread != null && hookThread.IsAlive) return false;
                var signal = new ManualResetEventSlim(false);
                lastError = "";
                hookThread = new Thread(delegate(object state) { HookThread((ManualResetEventSlim)state); });
                hookThread.IsBackground = true;
                hookThread.Name = "KoePilot input hook";
                hookThread.Start(signal);
                if (!signal.Wait(3000))
                {
                    lastError = "键鼠钩子启动超时";
                    return false;
                }
                return installed;
            }
        }

        static void NotifyTakeover(TakeoverSource source)
        {
            if (Interlocked.CompareExchange(ref takeoverNotified, 1, 0) != 0) return;
            var handler = TakeoverTriggered;
            if (handler == null) return;
            ThreadPool.QueueUserWorkItem(delegate {
                try { handler(source); }
                catch (Exception) { }
            });
        }

        internal static void Arm(bool on)
        {
            if (on)
            {
                PointerLease.Current.ClearTakeover();
                Interlocked.Exchange(ref takeoverNotified, 0);
                armed = true;
                EnsureStarted();
            }
            else
            {
                armed = false;
                Interlocked.Exchange(ref takeoverNotified, 0);
                PointerLease.Current.ClearTakeover();
            }
        }

        internal static void Stop()
        {
            lock (gate)
            {
                armed = false;
                Thread thread = hookThread;
                if (thread == null) return;
                if (thread.IsAlive && hookThreadId != 0)
                    PostThreadMessage(hookThreadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
                if (thread.IsAlive) thread.Join(1500);
                if (!thread.IsAlive)
                {
                    hookThread = null;
                    hookThreadId = 0;
                    installed = false;
                }
            }
        }

        static void HookThread(object state)
        {
            var signal = (ManualResetEventSlim)state;
            hookThreadId = GetCurrentThreadId();
            mouseProc = MouseCallback;
            keyProc = KeyboardCallback;
            IntPtr module = GetModuleHandle(null);
            mouseHook = SetWindowsHookEx(WhMouseLl, mouseProc, module, 0);
            if (mouseHook == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                mouseHook = SetWindowsHookEx(WhMouseLl, mouseProc, IntPtr.Zero, 0);
                if (mouseHook == IntPtr.Zero)
                {
                    lastError = "无法安装鼠标钩子（错误码 " + err + " / " + Marshal.GetLastWin32Error() + "）";
                    signal.Set();
                    return;
                }
            }
            keyHook = SetWindowsHookEx(WhKeyboardLl, keyProc, module, 0);
            if (keyHook == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                keyHook = SetWindowsHookEx(WhKeyboardLl, keyProc, IntPtr.Zero, 0);
                if (keyHook == IntPtr.Zero)
                {
                    lastError = "无法安装键盘钩子（错误码 " + err + " / " + Marshal.GetLastWin32Error() + "）";
                    UnhookWindowsHookEx(mouseHook);
                    mouseHook = IntPtr.Zero;
                    signal.Set();
                    return;
                }
            }
            installed = true;
            signal.Set();
            try
            {
                MSG message;
                while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
            }
            finally
            {
                if (keyHook != IntPtr.Zero) { UnhookWindowsHookEx(keyHook); keyHook = IntPtr.Zero; }
                if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
                installed = false;
            }
        }

        static IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    if ((info.flags & (LlMouseInjected | LlMouseLowerIl)) == 0)
                    {
                        int message = wParam.ToInt32();
                        if (message == WmMouseMove)
                        {
                            if (HandleMove(info.pt)) return (IntPtr)1;
                            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                        }
                        int button;
                        bool down;
                        if (TryMouseButton(message, out button, out down))
                        {
                            if (down) Interlocked.Exchange(ref lastInteractiveHidUtcTicks, DateTime.UtcNow.Ticks);
                            if (HandleButton(info.pt, button, down)) return (IntPtr)1;
                            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                        }
                        if (message == WmMouseWheel || message == WmMouseHWheel)
                        {
                            Interlocked.Exchange(ref lastInteractiveHidUtcTicks, DateTime.UtcNow.Ticks);
                            if (HandleWheel(info.pt)) return (IntPtr)1;
                        }
                    }
                }
            }
            catch (Exception)
            {
                callbackErrors++;
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        static bool HandleMove(POINT point)
        {
            POINT current;
            if (!GetCursorPos(out current)) return false;
            int dx = point.X - current.X, dy = point.Y - current.Y;
            // SetCursorPos (used by KoePilot's smooth glide) and our own warp can
            // surface as a zero-delta move. They are not user motion.
            if (dx == 0 && dy == 0) return false;
            PointerLease lease = PointerLease.Current;
            // A parked pointer exists only to keep a hover menu open. If the
            // user heads for KoePilot's own HUD/settings, let their pointer through
            // so Pause / Stop / steering can be clicked without being hijacked.
            if (lease.IsParked && IsOwnWindowAt(point))
            {
                lease.ReleaseParked();
                return false;
            }
            bool wasPending = lease.TakeoverPending;
            PointerLease.Verdict verdict = lease.OnMove(dx, dy, PointerLease.NowMs);
            if (!wasPending && lease.TakeoverPending) NotifyTakeover(TakeoverSource.PointerMove);
            bool hide = verdict.Hide;
            if (verdict.Warp.HasValue)
            {
                SetCursorPos(verdict.Warp.Value.X, verdict.Warp.Value.Y);
                hide = true;
            }
            return hide;
        }

        static bool HandleButton(POINT point, int button, bool down)
        {
            int mask = 1 << button;
            if (!down)
            {
                if ((hiddenButtons & mask) != 0)
                {
                    hiddenButtons &= ~mask;
                    return true;
                }
                return false;
            }
            // Clicking KoePilot's own HUD, stop/pause buttons or settings must
            // keep working while an automatic task is running.
            if (IsOwnWindowAt(point)) return false;
            PointerLease lease = PointerLease.Current;
            bool keys = lease.KeysHeld;
            bool maybeArmed = armed;
            PointerLease.Verdict verdict = lease.OnPress(PointerLease.NowMs);
            bool hide = verdict.Hide || keys;
            if (hide) hiddenButtons |= mask;
            if (verdict.Hide)
            {
                // OnPress already registered the takeover for an active loan.
                NotifyTakeover(TakeoverSource.PointerClick);
            }
            else if (hide || maybeArmed)
            {
                lease.RequestTakeover(TakeoverSource.PointerClick);
                NotifyTakeover(TakeoverSource.PointerClick);
            }
            if (verdict.Warp.HasValue) SetCursorPos(verdict.Warp.Value.X, verdict.Warp.Value.Y);
            return hide;
        }

        static bool HandleWheel(POINT point)
        {
            if (IsOwnWindowAt(point)) return false;
            PointerLease lease = PointerLease.Current;
            bool keys = lease.KeysHeld;
            bool maybeArmed = armed;
            PointerLease.Verdict verdict = lease.OnPress(PointerLease.NowMs);
            bool hide = verdict.Hide || keys;
            if (!verdict.Hide && (hide || maybeArmed))
            {
                lease.RequestTakeover(TakeoverSource.PointerWheel);
                NotifyTakeover(TakeoverSource.PointerWheel);
            }
            else if (verdict.Hide)
            {
                NotifyTakeover(TakeoverSource.PointerWheel);
            }
            if (verdict.Warp.HasValue) SetCursorPos(verdict.Warp.Value.X, verdict.Warp.Value.Y);
            return hide;
        }

        static IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    if ((info.flags & (LlKeyInjected | LlKeyLowerIl)) == 0)
                    {
                        int message = wParam.ToInt32();
                        bool down = message == WmKeyDown || message == WmSysKeyDown;
                        bool up = message == WmKeyUp || message == WmSysKeyUp;
                        if (down || up)
                        {
                            if (down)
                            {
                                long nowTicks = DateTime.UtcNow.Ticks;
                                Interlocked.Exchange(ref lastPhysicalKeyDownUtcTicks, nowTicks);
                                Interlocked.Exchange(ref lastInteractiveHidUtcTicks, nowTicks);
                            }
                            int vk = (int)info.vkCode;
                            if (HandleKey(vk, down)) return (IntPtr)1;
                        }
                    }
                }
            }
            catch (Exception)
            {
                callbackErrors++;
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        static bool HandleKey(int vk, bool down)
        {
            if (vk < 0 || vk > 255) return false;
            if (!down)
            {
                if (HiddenKeys[vk])
                {
                    HiddenKeys[vk] = false;
                    return true;
                }
                return false;
            }
            if (vk == 0x1B) return false; // Escape is always a hard stop, never a soft takeover pause.
            if (IsModifierOrLock(vk)) return false;
            PointerLease lease = PointerLease.Current;
            if (lease.KeysHeld)
            {
                // The executor is holding keys down; a real key would become a
                // shortcut nobody meant. Hold it back until it is released.
                HiddenKeys[vk] = true;
                lease.RequestTakeover(TakeoverSource.Keyboard);
                NotifyTakeover(TakeoverSource.Keyboard);
                return true;
            }
            if (IsOwnForeground()) return false;
            if (IsKoePilotHotkey(vk)) return false;
            if (armed)
            {
                lease.RequestTakeover(TakeoverSource.Keyboard);
                NotifyTakeover(TakeoverSource.Keyboard);
            }
            return false;
        }

        static bool TryMouseButton(int message, out int button, out bool down)
        {
            button = 0;
            down = false;
            switch (message)
            {
                case WmLButtonDown: button = 0; down = true; return true;
                case WmLButtonUp: button = 0; down = false; return true;
                case WmRButtonDown: button = 1; down = true; return true;
                case WmRButtonUp: button = 1; down = false; return true;
                case WmMButtonDown: button = 2; down = true; return true;
                case WmMButtonUp: button = 2; down = false; return true;
                case WmXButtonDown: button = 3; down = true; return true;
                case WmXButtonUp: button = 3; down = false; return true;
                default: return false;
            }
        }

        static bool IsOwnWindowAt(POINT point)
        {
            IntPtr hwnd = WindowFromPoint(point);
            if (hwnd == IntPtr.Zero) return false;
            IntPtr root = GetAncestor(hwnd, 2);
            if (root != IntPtr.Zero) hwnd = root;
            uint pid;
            if (GetWindowThreadProcessId(hwnd, out pid) == 0) return false;
            return pid == OwnPid;
        }

        static bool IsOwnForeground()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            uint pid;
            if (GetWindowThreadProcessId(hwnd, out pid) == 0) return false;
            return pid == OwnPid;
        }

        static bool IsModifierOrLock(int vk)
        {
            // Modifiers alone start shortcuts; lock keys and media keys have
            // nothing to do with screen control. Never hide these.
            if (vk >= 0xA0 && vk <= 0xA5) return true;
            if (vk == 0x10 || vk == 0x11 || vk == 0x12 || vk == 0x5B || vk == 0x5C) return true;
            if (vk == 0x14 || vk == 0x90 || vk == 0x91 || (vk >= 0xAD && vk <= 0xB7)) return true;
            return false;
        }

        static bool IsKoePilotHotkey(int vk)
        {
            if (vk != 0x20) return false; // Space
            bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
            return alt && !shift; // Alt+Space (PTT) and Ctrl+Alt+Space (panel)
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
            public uint lPrivate;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", EntryPoint = "GetMessageW")]
        static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")]
        static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
        static extern IntPtr DispatchMessage(ref MSG lpMsg);
        [DllImport("user32.dll", EntryPoint = "PostThreadMessageW", SetLastError = true)]
        static extern bool PostThreadMessage(uint idThread, uint Msg, UIntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT lpPoint);
        [DllImport("user32.dll")]
        static extern bool SetCursorPos(int X, int Y);
        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(POINT Point);
        [DllImport("user32.dll")]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vKey);
        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr GetModuleHandle(string lpModuleName);
    }
}
