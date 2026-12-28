using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;

namespace KoePilot.Windows
{
    // Zero-RTT local acoustic voice-onset tracker (ported from macOS v0.6.3 LocalPCMOnsetTracker).
    // Uses 2-frame impulse debounce (preserving 1st candidate frame's exact monotonic timestamp)
    // and 300ms silence reset.
    internal sealed class LocalPCMOnsetTracker
    {
        internal const double DefaultOnsetRmsThreshold = 0.012;
        internal const double DefaultSilenceRmsThreshold = 0.005;
        internal const ulong DefaultSilenceResetNs = 300000000UL; // 300 ms
        internal const int DefaultMinConsecutiveOnsetFrames = 2;

        readonly double onsetThreshold;
        readonly double silenceThreshold;
        readonly ulong silenceResetNs;
        readonly int minConsecutive;

        public bool IsSpeaking { get; private set; }
        public ulong? LastOnsetTicks { get; private set; }
        ulong? silenceStartTicks;
        int pendingOnsetFrames;
        ulong? pendingFirstOnsetTicks;

        public bool IsActiveOrPending { get { return IsSpeaking || pendingOnsetFrames > 0; } }

        internal LocalPCMOnsetTracker(
            double onsetRmsThreshold = DefaultOnsetRmsThreshold,
            double silenceRmsThreshold = DefaultSilenceRmsThreshold,
            ulong silenceResetNs = DefaultSilenceResetNs,
            int minConsecutiveOnsetFrames = DefaultMinConsecutiveOnsetFrames)
        {
            onsetThreshold = onsetRmsThreshold;
            silenceThreshold = silenceRmsThreshold;
            this.silenceResetNs = silenceResetNs;
            minConsecutive = Math.Max(1, minConsecutiveOnsetFrames);
        }

        internal static double ComputeRms(float[] samples, int count, int stride = 4)
        {
            if (samples == null || count <= 0) return 0.0;
            int n = Math.Min(count, samples.Length);
            int step = Math.Max(1, stride);
            double sum = 0.0;
            int sampled = 0;
            for (int i = 0; i < n; i += step)
            {
                float v = samples[i];
                if (Single.IsNaN(v) || Single.IsInfinity(v)) continue;
                sum += (double)v * v;
                sampled++;
            }
            return sampled == 0 ? 0.0 : Math.Sqrt(sum / sampled);
        }

        internal static double ComputeRmsFromPcm16(byte[] pcm16, int count, int stride = 4)
        {
            if (pcm16 == null || count < 2) return 0.0;
            int samples = Math.Min(count, pcm16.Length) / 2;
            int step = Math.Max(1, stride);
            double sum = 0.0;
            int sampled = 0;
            for (int i = 0; i < samples; i += step)
            {
                short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
                double v = s / 32768.0;
                sum += v * v;
                sampled++;
            }
            return sampled == 0 ? 0.0 : Math.Sqrt(sum / sampled);
        }

        internal ulong? Process(double rms, ulong uptimeNs)
        {
            if (Double.IsNaN(rms) || Double.IsInfinity(rms) || rms < 0.0) return null;
            if (!IsSpeaking)
            {
                if (rms >= onsetThreshold)
                {
                    if (pendingOnsetFrames == 0) pendingFirstOnsetTicks = uptimeNs;
                    pendingOnsetFrames++;
                    if (pendingOnsetFrames >= minConsecutive)
                    {
                        ulong onset = pendingFirstOnsetTicks.HasValue ? pendingFirstOnsetTicks.Value : uptimeNs;
                        IsSpeaking = true;
                        silenceStartTicks = null;
                        pendingOnsetFrames = 0;
                        pendingFirstOnsetTicks = null;
                        LastOnsetTicks = onset;
                        return onset;
                    }
                }
                else
                {
                    pendingOnsetFrames = 0;
                    pendingFirstOnsetTicks = null;
                }
                return null;
            }

            if (rms < silenceThreshold)
            {
                if (!silenceStartTicks.HasValue) silenceStartTicks = uptimeNs;
                else if (uptimeNs >= silenceStartTicks.Value && (uptimeNs - silenceStartTicks.Value) >= silenceResetNs)
                {
                    IsSpeaking = false;
                    silenceStartTicks = null;
                }
            }
            else
            {
                silenceStartTicks = null;
            }
            return null;
        }

        internal void Reset(bool clearLastOnset = false)
        {
            IsSpeaking = false;
            silenceStartTicks = null;
            pendingOnsetFrames = 0;
            pendingFirstOnsetTicks = null;
            if (clearLastOnset) LastOnsetTicks = null;
        }
    }

    internal sealed class PendingVoiceWindow
    {
        internal const ulong DefaultTtlNs = 22000000000UL; // 22 s

        public ulong OnsetTicks { get; set; }
        public ulong EndTicks { get; set; }
        public string Utterance { get; set; }
        public ulong CreatedTicks { get; set; }
        public uint Pid { get; set; }
        public IntPtr Window { get; set; }
        public string ProcessName { get; set; }

        public PendingVoiceWindow()
        {
            Utterance = "";
            ProcessName = "";
        }

        public bool IsExpired(ulong nowTicks, ulong ttlNs = DefaultTtlNs)
        {
            return nowTicks >= CreatedTicks && (nowTicks - CreatedTicks) > ttlNs;
        }
    }

    internal sealed class TemporalRecallWindow
    {
        public string PromptHeader = "";
        public string[] Labels = new string[0];
        public byte[][] Images = new byte[0][];
        public int AnchorIndex; // -1 when onset occurred on live current frame
        public int[] SceneOffsets = new int[0];
        public int MatchedSceneCount;
    }

    // Pure-RAM deduplicated keyframe ring buffer with frozen referenceLuma slow-drift
    // detection, 2nd-frame settled JPEG refresh, 3-tier adaptive sampling (110/280/650ms),
    // exact half-open & live-frame onset alignment, zero overhead on static screens,
    // and immediate RAM purge on screen lock / protected vault apps.
    // Ported from macOS v0.6.3 VoiceOnsetTimeline.swift.
    internal sealed class VoiceOnsetSceneTimeline
    {
        internal static ulong NowNs()
        {
            return (ulong)(System.Diagnostics.Stopwatch.GetTimestamp() *
                (1000000000.0 / System.Diagnostics.Stopwatch.Frequency));
        }

        internal static byte[] Luma(int[] pixels)
        {
            if (pixels == null || pixels.Length == 0) return null;
            var output = new byte[pixels.Length];
            for (int i=0; i<pixels.Length; i++)
            {
                int p = pixels[i];
                output[i] = (byte)((77*((p>>16)&255)+150*((p>>8)&255)+29*(p&255))>>8);
            }
            return output;
        }
        internal const int DefaultMaxScenes = 28;
        internal const double DefaultSceneChangeThreshold = 0.065;
        internal const int DefaultCompactMaxEdge = 640;
        internal const long DefaultCompactQuality = 55L;
        internal const ulong DefaultLookbackNs = 10000000000UL; // 10 s
        internal const ulong DefaultPostActionGraceNs = 400000000UL; // 400 ms
        internal const ulong DefaultOnsetToleranceNs = 80000000UL; // +-80 ms
        internal const ulong DefaultFallbackToleranceNs = 120000000UL; // +120 ms

        internal sealed class SceneSlice
        {
            public long Id;
            public uint Pid;
            public IntPtr Window;
            public string ProcessName = "";
            public ulong TStartTicks;
            public ulong TEndTicks;
            public byte[] ReferenceLuma;
            public byte[] LastLuma;
            public byte[] JpegData;
            public int FrameCount;

            public long EstimatedMemoryBytes
            {
                get
                {
                    return (JpegData == null ? 0 : JpegData.Length) +
                        (ReferenceLuma == null ? 0 : ReferenceLuma.Length) +
                        (LastLuma == null ? 0 : LastLuma.Length);
                }
            }
        }

        readonly object gate = new object();
        readonly int maxScenes;
        readonly double changeThreshold;
        readonly List<SceneSlice> scenes = new List<SceneSlice>();
        long nextSliceId = 1;
        long generation = 1;
        ulong lastSceneChangeTicks;
        ulong lastVoiceActivityTicks;

        public long CurrentGeneration { get { lock (gate) return generation; } }
        public int SceneCount { get { lock (gate) return scenes.Count; } }
        public long EstimatedMemoryBytes
        {
            get
            {
                lock (gate)
                {
                    long sum = 0;
                    for (int i = 0; i < scenes.Count; i++) sum += scenes[i].EstimatedMemoryBytes;
                    return sum;
                }
            }
        }

        internal VoiceOnsetSceneTimeline(int maxScenes = DefaultMaxScenes, double sceneChangeThreshold = DefaultSceneChangeThreshold)
        {
            this.maxScenes = Math.Max(4, maxScenes);
            this.changeThreshold = Math.Max(0.01, sceneChangeThreshold);
        }

        internal static bool IsProtectedVaultOrBlocked(string processName)
        {
            string p = (processName ?? "").Trim().ToLowerInvariant();
            if (p.Length == 0) return true;
            if (p == "koepilot" || p == "aircue" || p == "com.aircue.mac") return true;
            return p.Contains("1password") || p.Contains("bitwarden") || p.Contains("keepass") ||
                p.Contains("lastpass") || p.Contains("dashlane") || p.Contains("enpass") ||
                p.Contains("keychain") || p.Contains("credentialuibroker") || p.Contains("logonui");
        }

        internal static ulong SaturatingAdd(ulong a, ulong b)
        {
            return ulong.MaxValue - a < b ? ulong.MaxValue : a + b;
        }

        internal static double LumaDiff(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length == 0 || a.Length != b.Length) return 1.0;
            int changed = 0;
            for (int i = 0; i < a.Length; i++)
                if (Math.Abs(a[i] - b[i]) > 20) changed++;
            return (double)changed / a.Length;
        }

        internal static byte[] ExtractCompactLuma(Bitmap bmp, int gridW = 160, int gridH = 100)
        {
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return null;
            using (var small = new Bitmap(gridW, gridH, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.Low;
                    g.DrawImage(bmp, 0, 0, gridW, gridH);
                }
                var data = small.LockBits(new Rectangle(0, 0, gridW, gridH), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    byte[] luma = new byte[gridW * gridH];
                    byte[] row = new byte[gridW * 3];
                    for (int y = 0; y < gridH; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                        int dst = y * gridW;
                        for (int x = 0; x < gridW; x++)
                        {
                            int p = x * 3;
                            luma[dst + x] = (byte)((77 * row[p + 2] + 150 * row[p + 1] + 29 * row[p] + 128) >> 8);
                        }
                    }
                    return luma;
                }
                finally { small.UnlockBits(data); }
            }
        }

        internal static byte[] EncodeCompactJpeg(Bitmap bmp, int maxEdge = DefaultCompactMaxEdge, long quality = DefaultCompactQuality)
        {
            if (bmp == null) return null;
            int clampedEdge = Math.Max(128, maxEdge);
            long clampedQ = Math.Max(25L, Math.Min(85L, quality));
            double scale = Math.Min(1.0, clampedEdge / (double)Math.Max(bmp.Width, bmp.Height));
            int w = Math.Max(2, ((int)Math.Round(bmp.Width * scale) / 2) * 2);
            int h = Math.Max(2, ((int)Math.Round(bmp.Height * scale) / 2) * 2);
            using (var resized = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(resized))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(bmp, 0, 0, w, h);
                }
                var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using (var ms = new MemoryStream())
                {
                    if (codec != null)
                    {
                        using (var ep = new EncoderParameters(1))
                        {
                            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, clampedQ);
                            resized.Save(ms, codec, ep);
                        }
                    }
                    else resized.Save(ms, ImageFormat.Jpeg);
                    return ms.ToArray();
                }
            }
        }

        internal void Reset()
        {
            lock (gate)
            {
                scenes.Clear();
                generation++;
                lastSceneChangeTicks = 0;
            }
        }

        internal void NoteVoiceActivity(ulong nowTicks)
        {
            lock (gate) lastVoiceActivityTicks = Math.Max(lastVoiceActivityTicks, nowTicks);
        }

        // 3-tier adaptive sampling cadence: 110ms -> 280ms -> 650ms.
        internal int RecommendedSampleIntervalMs(ulong nowTicks)
        {
            lock (gate)
            {
                ulong changeAge = (lastSceneChangeTicks > 0 && nowTicks >= lastSceneChangeTicks)
                    ? (nowTicks - lastSceneChangeTicks) : ulong.MaxValue;
                ulong voiceAge = (lastVoiceActivityTicks > 0 && nowTicks >= lastVoiceActivityTicks)
                    ? (nowTicks - lastVoiceActivityTicks) : ulong.MaxValue;
                if (changeAge < 4000000000UL || voiceAge < 5000000000UL) return 110;
                if (changeAge < 15000000000UL || voiceAge < 15000000000UL) return 280;
                return 650;
            }
        }

        // Record a probe sample. Returns "new", "refreshed", "extended", "purged", or "skipped".
        internal string RecordSample(uint pid, IntPtr window, string processName, ulong ticks,
            byte[] luma, Func<byte[]> jpegEncoder, bool isScreenLocked = false, bool isSecureField = false,
            bool limitedSharing = false, bool isIsolatedUnderlay = false, long? expectedGeneration = null,
            Func<bool> isCancelled = null)
        {
            if (isScreenLocked || IsProtectedVaultOrBlocked(processName))
            {
                Reset();
                return "purged";
            }
            if (isSecureField || limitedSharing || isIsolatedUnderlay || pid == 0 || window == IntPtr.Zero ||
                luma == null || luma.Length == 0)
                return "skipped";
            if (isCancelled != null && isCancelled()) return "skipped";

            int planKind = 0; // 0=reject, 1=encodeNew, 2=refreshSecondFrame, 3=extendOnly
            long capturedGen;
            long targetSliceId = 0;

            lock (gate)
            {
                if (expectedGeneration.HasValue && expectedGeneration.Value != generation) return "skipped";
                capturedGen = generation;
                SceneSlice last = scenes.Count > 0 ? scenes[scenes.Count - 1] : null;
                bool sameSurface = last != null && last.Pid == pid && last.Window == window &&
                    String.Equals(last.ProcessName, processName, StringComparison.OrdinalIgnoreCase);
                if (sameSurface && ticks < last.TStartTicks) return "skipped";

                if (last == null || !sameSurface || LumaDiff(last.ReferenceLuma, luma) >= changeThreshold)
                    planKind = 1;
                else if (last.FrameCount == 1)
                {
                    planKind = 2;
                    targetSliceId = last.Id;
                }
                else
                {
                    // Extend only: keep ReferenceLuma FROZEN from frame 2 onward for slow-drift detection!
                    last.TEndTicks = Math.Max(last.TEndTicks, ticks);
                    last.LastLuma = luma;
                    last.FrameCount++;
                    return "extended";
                }
            }

            // Encode JPEG outside lock.
            if (isCancelled != null && isCancelled()) return "skipped";
            byte[] jpeg = jpegEncoder != null ? jpegEncoder() : null;
            if (jpeg == null || jpeg.Length == 0) return "skipped";
            if (isCancelled != null && isCancelled()) return "skipped";

            lock (gate)
            {
                if (generation != capturedGen) return "skipped";
                if (planKind == 2)
                {
                    SceneSlice last = scenes.Count > 0 ? scenes[scenes.Count - 1] : null;
                    if (last != null && last.Id == targetSliceId && last.FrameCount == 1 && ticks >= last.TStartTicks)
                    {
                        last.JpegData = jpeg;
                        last.ReferenceLuma = luma;
                        last.LastLuma = luma;
                        last.TEndTicks = Math.Max(last.TEndTicks, ticks);
                        last.FrameCount = 2;
                        return "refreshed";
                    }
                    return "skipped";
                }
                // planKind == 1: commit new slice.
                if (scenes.Count > 0)
                {
                    SceneSlice prev = scenes[scenes.Count - 1];
                    if (prev.Pid == pid && prev.Window == window &&
                        String.Equals(prev.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                        prev.TEndTicks = Math.Max(prev.TEndTicks, ticks);
                }
                scenes.Add(new SceneSlice {
                    Id = nextSliceId++,
                    Pid = pid,
                    Window = window,
                    ProcessName = processName,
                    TStartTicks = ticks,
                    TEndTicks = ticks,
                    ReferenceLuma = luma,
                    LastLuma = luma,
                    JpegData = jpeg,
                    FrameCount = 1
                });
                while (scenes.Count > maxScenes) scenes.RemoveAt(0);
                lastSceneChangeTicks = Math.Max(lastSceneChangeTicks, ticks);
                return "new";
            }
        }

        internal bool TryGetSurfaceAt(ulong ticks, out uint pid, out IntPtr window, out string processName)
        {
            pid = 0; window = IntPtr.Zero; processName = "";
            lock (gate)
            {
                for (int i = scenes.Count - 1; i >= 0; i--)
                {
                    var s = scenes[i];
                    if (ticks >= s.TStartTicks && ticks <= SaturatingAdd(s.TEndTicks, DefaultFallbackToleranceNs))
                    {
                        pid = s.Pid; window = s.Window; processName = s.ProcessName;
                        return true;
                    }
                }
                return false;
            }
        }

        internal TemporalRecallWindow BuildWindow(PendingVoiceWindow pending, uint currentPid, IntPtr currentWindow,
            string currentProcessName, byte[] currentLuma, ulong nowTicks,
            ulong? lastNonWaitActionTicks = null, int maxRadius = 2,
            bool isScreenLocked = false, bool isSecureField = false, bool limitedSharing = false, bool isIsolatedUnderlay = false)
        {
            if (isScreenLocked || IsProtectedVaultOrBlocked(currentProcessName))
            {
                Reset();
                return null;
            }
            if (pending == null || isSecureField || limitedSharing || isIsolatedUnderlay) return null;
            if (pending.IsExpired(nowTicks)) return null;
            if (currentPid == 0 || currentWindow == IntPtr.Zero || pending.Pid == 0 || pending.Window == IntPtr.Zero) return null;
            if (pending.Pid != currentPid || pending.Window != currentWindow ||
                !String.Equals(pending.ProcessName, currentProcessName, StringComparison.OrdinalIgnoreCase))
                return null;
            if (currentLuma == null || currentLuma.Length == 0) return null;

            int radius = Math.Max(0, Math.Min(3, maxRadius));
            List<SceneSlice> matching;
            lock (gate)
            {
                matching = scenes.Where(s => s.Pid == currentPid && s.Window == currentWindow &&
                    String.Equals(s.ProcessName, currentProcessName, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            if (matching.Count == 0) return null;

            // Static-screen zero overhead: pop trailing slice if identical to live current frame.
            SceneSlice droppedTail = null;
            if (LumaDiff(matching[matching.Count - 1].ReferenceLuma, currentLuma) < changeThreshold)
            {
                droppedTail = matching[matching.Count - 1];
                matching.RemoveAt(matching.Count - 1);
            }
            if (matching.Count == 0) return null;

            ulong onset = pending.OnsetTicks;
            ulong lookbackFloor = onset > DefaultLookbackNs ? onset - DefaultLookbackNs : 0UL;
            var pastScenes = new List<SceneSlice>();
            for (int i = 0; i < matching.Count; i++)
            {
                SceneSlice sl = matching[i];
                if (sl.TEndTicks < lookbackFloor) continue;
                if (lastNonWaitActionTicks.HasValue)
                {
                    ulong act = lastNonWaitActionTicks.Value;
                    if (sl.TStartTicks <= act || sl.TEndTicks <= SaturatingAdd(act, DefaultPostActionGraceNs))
                        continue;
                }
                pastScenes.Add(sl);
            }
            if (pastScenes.Count == 0) return null;

            int anchorIdx = -1;
            bool onsetOnLiveFrame = false;
            if (droppedTail != null && onset >= droppedTail.TStartTicks)
            {
                anchorIdx = pastScenes.Count;
                onsetOnLiveFrame = true;
            }
            else
            {
                // Pass 1: Exact half-open containment [tStart, tEnd) (closed on final past slice).
                for (int i = 0; i < pastScenes.Count; i++)
                {
                    var sl = pastScenes[i];
                    bool inside = i == pastScenes.Count - 1
                        ? (onset >= sl.TStartTicks && onset <= sl.TEndTicks)
                        : (onset >= sl.TStartTicks && onset < sl.TEndTicks);
                    if (inside) { anchorIdx = i; break; }
                }
                // Pass 2: +-80ms tolerance (ties break toward later slice).
                if (anchorIdx < 0)
                {
                    ulong bestDist = ulong.MaxValue;
                    for (int i = 0; i < pastScenes.Count; i++)
                    {
                        var sl = pastScenes[i];
                        ulong dist = onset < sl.TStartTicks ? (sl.TStartTicks - onset)
                            : (onset > sl.TEndTicks ? (onset - sl.TEndTicks) : 0UL);
                        if (dist <= DefaultOnsetToleranceNs && dist <= bestDist)
                        {
                            bestDist = dist;
                            anchorIdx = i;
                        }
                    }
                }
                // Pass 3: Nearest-prior fallback (+120ms tolerance).
                if (anchorIdx < 0)
                {
                    ulong ceiling = SaturatingAdd(onset, DefaultFallbackToleranceNs);
                    for (int i = pastScenes.Count - 1; i >= 0; i--)
                    {
                        if (pastScenes[i].TStartTicks <= ceiling) { anchorIdx = i; break; }
                    }
                }
            }
            if (anchorIdx < 0) return null;

            int lo = Math.Max(0, anchorIdx - radius);
            int hi = Math.Min(pastScenes.Count - 1, anchorIdx + radius);
            if (hi < lo) return null;

            var labels = new List<string>();
            var images = new List<byte[]>();
            var offsets = new List<int>();
            int resultAnchorIdx = -1;
            for (int i = lo; i <= hi; i++)
            {
                SceneSlice sl = pastScenes[i];
                int rel = i - anchorIdx;
                if (rel == 0 && !onsetOnLiveFrame) resultAnchorIdx = labels.Count;
                string relRange = FormatRelativeSpan(sl.TStartTicks, sl.TEndTicks, onset);
                string lbl;
                if (rel == 0) lbl = "【时间轴回溯 · ★ 偏移 0（用户开口瞬间，" + relRange + "）】";
                else if (rel == -1) lbl = "【时间轴回溯 · 偏移 -1（上一画面，" + relRange + "）】";
                else if (rel == 1) lbl = "【时间轴回溯 · 偏移 +1（下一画面，" + relRange + "）】";
                else lbl = "【时间轴回溯 · 偏移 " + (rel > 0 ? "+" + rel : rel.ToString()) + "（" + relRange + "）】";
                labels.Add(lbl);
                images.Add(sl.JpegData);
                offsets.Add(rel);
            }
            if (images.Count == 0) return null;

            var legendParts = new List<string>();
            for (int i = 0; i < offsets.Count; i++)
            {
                int off = offsets[i];
                legendParts.Add(off == 0 ? "★0=用户开口瞬间" : (off > 0 ? "+" + off : off.ToString()));
            }
            if (onsetOnLiveFrame) legendParts.Add("★0=当前最新画面");
            string safeUtterance = Timeline.Redact((pending.Utterance ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim(), 160);
            string header = "【开口瞬间时间轴关键帧回溯】针对用户语音「" + safeUtterance +
                "」，已按开口瞬间对齐附上最近关键帧（" + String.Join("，", legendParts.ToArray()) +
                "）。历史关键帧仅用于识别用户指代对象，所有点击坐标必须严格以最后一张当前最新画面为准。";

            return new TemporalRecallWindow {
                PromptHeader = header,
                Labels = labels.ToArray(),
                Images = images.ToArray(),
                AnchorIndex = onsetOnLiveFrame ? -1 : resultAnchorIdx,
                SceneOffsets = offsets.ToArray(),
                MatchedSceneCount = pastScenes.Count
            };
        }

        static string FormatRelativeSpan(ulong tStart, ulong tEnd, ulong onset)
        {
            return FormatRelSec(tStart, onset) + ".." + FormatRelSec(tEnd, onset);
        }

        static string FormatRelSec(ulong ticks, ulong onset)
        {
            double sec = ticks >= onset ? (ticks - onset) / 1e9 : -((onset - ticks) / 1e9);
            if (Math.Abs(sec) < 0.05) return "0.0s";
            return (sec > 0 ? "+" : "") + sec.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "s";
        }
    }
}
