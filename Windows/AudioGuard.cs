using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KoePilot.Windows
{
    // Monitors active Windows WASAPI audio render sessions (excluding KoePilot itself)
    // to detect when external apps (Edge/Chrome/Douyin/Bilibili/Music) are playing audio
    // through speakers, and optionally ducks their volume while the user speaks.
    internal sealed class AudioGuard : IDisposable
    {
        static readonly int OwnPid = Process.GetCurrentProcess().Id;
        static readonly Guid EmptyGuid = Guid.Empty;

        readonly object gate = new object();
        readonly bool useHardware;
        // A process can own multiple render sessions with different volumes.
        sealed class SavedVolume
        {
            internal ISimpleAudioVolume Control;
            internal float Original, Applied;
        }
        readonly Dictionary<string, SavedVolume> volumes = new Dictionary<string, SavedVolume>();
        readonly HashSet<uint> ownWebViewPids = new HashSet<uint>();
        long lastExternalActiveMs;
        long lastWebViewScanMs;
        bool ducked;
        bool disposed;

        public float LastExternalPeak { get; private set; }
        public string LastActiveMediaApp { get; private set; }
        public bool IsDucking { get { return ducked; } }

        // True while any external app is actively playing audio (with a 1500ms release hold
        // so brief pauses between sentences in a Douyin video don't drop crosstalk protection).
        public bool IsExternalMediaPlaying
        {
            get
            {
                if (lastExternalActiveMs == 0) return false;
                long now = Environment.TickCount & 0x7FFFFFFF;
                long delta = (now - lastExternalActiveMs) & 0x7FFFFFFF;
                return delta < 1500;
            }
        }

        public AudioGuard(bool useHardware = true)
        {
            this.useHardware = useHardware;
            LastActiveMediaApp = "";
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        void OnProcessExit(object sender, EventArgs e)
        {
            try { SetExternalDuck(false); }
            catch (Exception) { }
        }

        public float SampleExternalPeak()
        {
            lock (gate)
            {
                if (disposed || !useHardware) return 0f;
                RefreshOwnWebViewPidsIfNeeded();
                float maxPeak = 0f;
                string loudestApp = "";
                ForEachExternalSession((pid, appName, ctl2, meter, vol) => {
                    try
                    {
                        AudioSessionState st;
                        if (ctl2.GetState(out st) != 0 || st != AudioSessionState.Active) return;
                        if (ducked) DuckSession(ctl2, vol);
                        float peak;
                        if (meter != null && meter.GetPeakValue(out peak) == 0 && peak > maxPeak)
                        {
                            maxPeak = peak;
                            loudestApp = appName;
                        }
                    }
                    catch (Exception) { }
                });
                LastExternalPeak = maxPeak;
                if (maxPeak > 0.018f)
                {
                    lastExternalActiveMs = Environment.TickCount & 0x7FFFFFFF;
                    LastActiveMediaApp = loudestApp;
                }
                else if (!IsExternalMediaPlaying)
                {
                    LastActiveMediaApp = "";
                }
                return maxPeak;
            }
        }

        internal static float LoweredVolume(float original)
        {
            return original * 0.04f;
        }

        internal static bool ShouldRestore(float current, float applied)
        {
            // Do not undo a volume adjustment the user made while talking.
            return Math.Abs(current-applied) < 0.0001f;
        }

        void DuckSession(IAudioSessionControl2 session, ISimpleAudioVolume volume)
        {
            if (volume == null) return;
            string id;
            float original;
            bool muted;
            if (session.GetSessionInstanceIdentifier(out id) != 0 || String.IsNullOrEmpty(id) || volumes.ContainsKey(id) ||
                volume.GetMute(out muted) != 0 || muted || volume.GetMasterVolume(out original)!=0 || original<=0.01f) return;

            // Own a separate COM reference for restoration even if the default output changes.
            IntPtr unk = Marshal.GetIUnknownForObject(volume);
            ISimpleAudioVolume saved = null;
            try
            {
                saved = (ISimpleAudioVolume)Marshal.GetUniqueObjectForIUnknown(unk);
                float applied = LoweredVolume(original);
                Guid ctx = EmptyGuid;
                if (saved.SetMasterVolume(applied, ref ctx)!=0) return;
                volumes.Add(id, new SavedVolume { Control=saved, Original=original, Applied=applied });
                saved=null;
            }
            finally
            {
                Marshal.Release(unk);
                if (saved!=null) Marshal.ReleaseComObject(saved);
            }
        }

        public void SetExternalDuck(bool enable)
        {
            lock (gate)
            {
                if (disposed && enable || enable == ducked) return;
                ducked = enable;
                if (!useHardware) return;
                if (enable)
                {
                    RefreshOwnWebViewPidsIfNeeded();
                    ForEachExternalSession((pid, appName, ctl2, meter, vol) => {
                        AudioSessionState state;
                        if (ctl2.GetState(out state)==0 && state==AudioSessionState.Active) DuckSession(ctl2, vol);
                    });
                    return;
                }
                foreach (var saved in volumes.Values)
                {
                    try
                    {
                        float current;
                        Guid ctx = EmptyGuid;
                        if (saved.Control.GetMasterVolume(out current)==0 && ShouldRestore(current, saved.Applied))
                            saved.Control.SetMasterVolume(saved.Original, ref ctx);
                    }
                    catch (COMException) { } // Session may have exited.
                    finally { Marshal.ReleaseComObject(saved.Control); }
                }
                volumes.Clear();
            }
        }

        void RefreshOwnWebViewPidsIfNeeded()
        {
            long now = Environment.TickCount & 0x7FFFFFFF;
            if (lastWebViewScanMs != 0 && ((now - lastWebViewScanMs) & 0x7FFFFFFF) < 3000) return;
            lastWebViewScanMs = now;
            ownWebViewPids.Clear();
            ownWebViewPids.Add((uint)OwnPid);
            try
            {
                // Identify WebView2 child audio processes owned by KoePilot so we never treat
                // KoePilot's own TTS playback as external media!
                foreach (var p in Process.GetProcessesByName("msedgewebview2"))
                {
                    try
                    {
                        uint ppid = GetParentPid(p.Handle);
                        if (ppid == (uint)OwnPid || ownWebViewPids.Contains(ppid))
                            ownWebViewPids.Add((uint)p.Id);
                    }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }
                // Second pass for grandchild utility audio processes under our WebView2 browser process
                foreach (var p in Process.GetProcessesByName("msedgewebview2"))
                {
                    try
                    {
                        uint ppid = GetParentPid(p.Handle);
                        if (ownWebViewPids.Contains(ppid))
                            ownWebViewPids.Add((uint)p.Id);
                    }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }
            }
            catch (Exception) { }
        }

        void ForEachExternalSession(Action<uint, string, IAudioSessionControl2, IAudioMeterInformation, ISimpleAudioVolume> visitor)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioSessionManager2 manager = null;
            IAudioSessionEnumerator sessions = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device == null) return;
                Guid iidMgr = typeof(IAudioSessionManager2).GUID;
                object mgrObj;
                if (device.Activate(ref iidMgr, 0x17, IntPtr.Zero, out mgrObj) != 0 || mgrObj == null) return;
                manager = (IAudioSessionManager2)mgrObj;
                if (manager.GetSessionEnumerator(out sessions) != 0 || sessions == null) return;
                int count;
                if (sessions.GetCount(out count) != 0 || count <= 0) return;
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl ctl = null;
                    try
                    {
                        if (sessions.GetSession(i, out ctl) != 0 || ctl == null) continue;
                        var ctl2 = ctl as IAudioSessionControl2;
                        if (ctl2 == null) continue;
                        uint pid;
                        if (ctl2.GetProcessId(out pid) < 0) continue;
                        if (pid == (uint)OwnPid || ownWebViewPids.Contains(pid)) continue;
                        string procName = "System";
                        try { if (pid!=0) using (var proc = Process.GetProcessById((int)pid)) procName = proc.ProcessName ?? ""; }
                        catch (Exception) { }
                        var meter = ctl as IAudioMeterInformation;
                        var vol = ctl as ISimpleAudioVolume;
                        visitor(pid, procName, ctl2, meter, vol);
                    }
                    catch (Exception) { }
                    finally
                    {
                        if (ctl != null) Marshal.ReleaseComObject(ctl);
                    }
                }
            }
            catch (Exception) { }
            finally
            {
                if (sessions != null) Marshal.ReleaseComObject(sessions);
                if (manager != null) Marshal.ReleaseComObject(manager);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        public void Dispose()
        {
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            SetExternalDuck(false);
            lock (gate) { disposed = true; }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
            ref PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);

        static uint GetParentPid(IntPtr handle)
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            int retLen;
            if (NtQueryInformationProcess(handle, 0, ref pbi, Marshal.SizeOf(pbi), out retLen) == 0)
                return unchecked((uint)pbi.InheritedFromUniqueProcessId.ToInt64());
            return 0;
        }

        enum AudioSessionState { Inactive = 0, Active = 1, Expired = 2 }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumeratorCom { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            int GetAudioSessionControl(IntPtr AudioSessionGuid, int StreamFlags, out IntPtr SessionControl);
            int GetSimpleAudioVolume(IntPtr AudioSessionGuid, int StreamFlags, out IntPtr AudioVolume);
            [PreserveSig]
            int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
        }

        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            [PreserveSig]
            int GetCount(out int SessionCount);
            [PreserveSig]
            int GetSession(int SessionCount, out IAudioSessionControl Session);
        }

        [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl
        {
            [PreserveSig] int GetState(out AudioSessionState pRetVal);
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            int GetGroupingParam(out Guid pRetVal);
            int SetGroupingParam(ref Guid Override, ref Guid EventContext);
            int RegisterAudioSessionNotification(IntPtr NewNotifications);
            int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        }

        [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out AudioSessionState pRetVal);
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            int GetGroupingParam(out Guid pRetVal);
            int SetGroupingParam(ref Guid Override, ref Guid EventContext);
            int RegisterAudioSessionNotification(IntPtr NewNotifications);
            int UnregisterAudioSessionNotification(IntPtr NewNotifications);
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int GetProcessId(out uint pRetVal);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference(bool optOut);
        }

        [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float pfPeak);
        }

        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float fLevel, ref Guid EventContext);
            [PreserveSig] int GetMasterVolume(out float pfLevel);
            [PreserveSig] int SetMute(bool bMute, ref Guid EventContext);
            [PreserveSig] int GetMute(out bool pbMute);
        }
    }
}
