using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    internal enum FollowEndReason
    {
        Lost,
        Ambiguous,
        Stall,
        OutOfBounds,
        Timeout,
        ExternalStop,
        SpeechStop,
        SpeechRelease,
        EscapeKey,
        GateCancelled,
        Superseded,
        GeometryChanged,
        DispatchError,
        InsufficientTexture,
        StaleReference,
        ProbeUnavailable,
        Closed
    }

    internal enum TrackStepStatus { Tracked, Coast, Lost, Ambiguous }

    // Compact RGBA8888 tracker frame (row 0 = top), downsampled to maxDim=640 or locked exactSize.
    // Ported from macOS v0.6.5 VisualTargetTracker.swift.
    internal sealed class TrackerFrame
    {
        public readonly int Width;
        public readonly int Height;
        public readonly Rectangle Bounds; // global screen bounds
        public readonly double TimestampSec;
        public readonly byte[] Rgba; // 4 bytes/pixel: R, G, B, A

        internal TrackerFrame(int width, int height, Rectangle bounds, double timestampSec, byte[] rgba)
        {
            if (width < 16 || height < 16) throw new ArgumentException("TrackerFrame requires >= 16x16.");
            Width = width;
            Height = height;
            Bounds = bounds;
            TimestampSec = timestampSec;
            Rgba = rgba;
        }

        public int ByteCount { get { return Rgba == null ? 0 : Rgba.Length; } }

        public PointF GlobalToTracker(PointF g)
        {
            float tx = (float)((g.X - Bounds.Left) * Width / (double)Math.Max(1, Bounds.Width));
            float ty = (float)((g.Y - Bounds.Top) * Height / (double)Math.Max(1, Bounds.Height));
            return new PointF(tx, ty);
        }

        public PointF TrackerToGlobal(PointF t)
        {
            float gx = (float)(Bounds.Left + t.X * Bounds.Width / (double)Math.Max(1, Width));
            float gy = (float)(Bounds.Top + t.Y * Bounds.Height / (double)Math.Max(1, Height));
            return new PointF(gx, gy);
        }

        internal static TrackerFrame FromBitmap(Bitmap source, Rectangle bounds, double timestampSec,
            int maxDim = 640, Size? exactSize = null)
        {
            if (source == null || source.Width < 16 || source.Height < 16) return null;
            int outW, outH;
            if (exactSize.HasValue && exactSize.Value.Width >= 16 && exactSize.Value.Height >= 16)
            {
                outW = exactSize.Value.Width;
                outH = exactSize.Value.Height;
            }
            else
            {
                double scale = Math.Min(1.0, maxDim / (double)Math.Max(source.Width, source.Height));
                outW = Math.Max(16, (int)Math.Round(source.Width * scale));
                outH = Math.Max(16, (int)Math.Round(source.Height * scale));
            }
            using (var scaled = new Bitmap(outW, outH, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = InterpolationMode.Low;
                    g.DrawImage(source, 0, 0, outW, outH);
                }
                byte[] rgba = new byte[outW * outH * 4];
                var data = scaled.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    byte[] row = new byte[outW * 4];
                    for (int y = 0; y < outH; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                        int dst = y * outW * 4;
                        for (int x = 0; x < outW; x++)
                        {
                            int s = x * 4;
                            rgba[dst + s] = row[s + 2];
                            rgba[dst + s + 1] = row[s + 1];
                            rgba[dst + s + 2] = row[s];
                            rgba[dst + s + 3] = row[s + 3];
                        }
                    }
                }
                finally { scaled.UnlockBits(data); }
                return new TrackerFrame(outW, outH, bounds, timestampSec, rgba);
            }
        }
    }

    // Zero-idle lazy frame ring buffer (max 60 frames, 64 MB, 4.0s max age).
    // Drops pushes while disarmed and frees 100% memory immediately on Disarm().
    internal sealed class TargetFrameBuffer
    {
        internal const int MaxFrames = 60;
        internal const long MaxBytes = 64L * 1024 * 1024;
        internal const double MaxAgeSeconds = 4.0;

        readonly object gate = new object();
        readonly List<TrackerFrame> frames = new List<TrackerFrame>();
        bool armed;
        long totalBytes;

        public bool IsArmed { get { lock (gate) return armed; } }
        public int Count { get { lock (gate) return frames.Count; } }
        public long ByteCount { get { lock (gate) return totalBytes; } }

        public void Arm() { lock (gate) { armed = true; } }

        public void Disarm()
        {
            lock (gate)
            {
                armed = false;
                frames.Clear();
                totalBytes = 0;
            }
        }

        public bool Push(TrackerFrame frame)
        {
            if (frame == null) return false;
            lock (gate)
            {
                if (!armed) return false;
                if (frames.Count > 0)
                {
                    var last = frames[frames.Count - 1];
                    if (frame.TimestampSec <= last.TimestampSec) return false;
                    if (frame.Width != last.Width || frame.Height != last.Height || frame.Bounds != last.Bounds)
                    {
                        frames.Clear();
                        totalBytes = 0;
                    }
                }
                frames.Add(frame);
                totalBytes += frame.ByteCount;
                double floor = frame.TimestampSec - MaxAgeSeconds;
                while (frames.Count > 1 && (frames.Count > MaxFrames || totalBytes > MaxBytes || frames[0].TimestampSec < floor))
                {
                    totalBytes -= frames[0].ByteCount;
                    frames.RemoveAt(0);
                }
                return true;
            }
        }

        public TrackerFrame Latest()
        {
            lock (gate) return frames.Count == 0 ? null : frames[frames.Count - 1];
        }

        public List<TrackerFrame> FramesAfter(double afterTs, double upToTs)
        {
            lock (gate)
            {
                var list = new List<TrackerFrame>();
                for (int i = 0; i < frames.Count; i++)
                {
                    var f = frames[i];
                    if (f.TimestampSec > afterTs && f.TimestampSec <= upToTs) list.Add(f);
                }
                return list;
            }
        }
    }

    // Owner-fenced held mouse input state for 0ms voice release & duplicate mouseUp prevention.
    internal sealed class HeldInputState
    {
        readonly object gate = new object();
        Guid ownerId;
        string heldButton = "";
        Point heldLocation;
        bool isHeld;

        public bool HasHeldMouseButton { get { lock (gate) return isHeld; } }
        public string PrimaryHeldButton { get { lock (gate) return isHeld ? heldButton : ""; } }
        public Point PrimaryHeldLocation { get { lock (gate) return heldLocation; } }

        public bool OwnsPress(Guid owner) { lock (gate) return isHeld && owner != Guid.Empty && ownerId == owner; }

        public bool AcquirePress(Guid owner, string button, Point location, Action dispatch = null)
        {
            lock (gate)
            {
                if (isHeld) return false;
                if (dispatch != null) dispatch();
                ownerId = owner;
                heldButton = String.IsNullOrEmpty(button) ? "left" : button;
                heldLocation = location;
                isHeld = true;
                return true;
            }
        }

        public bool AdoptPress(Guid newOwner, string expectedButton, Point location)
        {
            lock (gate)
            {
                if (!isHeld || !String.Equals(heldButton, expectedButton, StringComparison.OrdinalIgnoreCase)) return false;
                ownerId = newOwner;
                heldLocation = location;
                return true;
            }
        }

        public void UpdateLocation(Guid owner, Point location)
        {
            lock (gate) { if (isHeld && ownerId == owner) heldLocation = location; }
        }

        public bool ReleaseOwnedPress(Guid owner, Action<string> dispatchMouseUp)
        {
            string btn = null;
            lock (gate)
            {
                if (!isHeld || owner == Guid.Empty || ownerId != owner) return false;
                btn = heldButton;
                isHeld = false;
                ownerId = Guid.Empty;
                heldButton = "";
            }
            if (dispatchMouseUp != null && btn != null) dispatchMouseUp(btn);
            return true;
        }

        public bool ReleaseHeldMouseButtons(Action<string> dispatchMouseUp)
        {
            string btn = null;
            lock (gate)
            {
                if (!isHeld) return false;
                btn = heldButton;
                isHeld = false;
                ownerId = Guid.Empty;
                heldButton = "";
            }
            if (dispatchMouseUp != null && btn != null) dispatchMouseUp(btn);
            return true;
        }
    }

    internal sealed class TrackStepResult
    {
        public TrackStepStatus Status;
        public PointF TrackerPoint;
        public PointF GlobalPoint;
        public double Score;
        public double SecondPeakScore;
        public int UnoccludedCount;
    }

    // Sparse 4-tap cross-stencil Color (0.65) + Edge-Gradient (0.35) visual target tracker
    // with half-res pyramid, dynamic tool self-occlusion calibration, Layer B hollow-frame
    // identity AND-veto, wide bootstrap re-acquisition, and co-moving rigid-carrier expansion.
    // Ported from macOS v0.6.5 VisualTargetTracker.swift.
    internal sealed class AdaptiveVisualTracker
    {
        internal const int MaxFeatures = 128;
        internal const int MaxHalfFeatures = 48;
        internal const int MinRequiredSamples = 6;
        internal const double WeakScoreThreshold = 0.35;
        internal const double AmbiguityMinSecondPeak = 0.25;
        internal const double AmbiguityMargin = 0.04;
        internal const int ConsecutiveWeakLimit = 2;
        internal const double MaxSpeedPtPerSec = 2400.0;
        internal const double DefaultMaxLeadMs = 85.0;

        sealed class Feature
        {
            public float Dx, Dy; // offset from target center in tracker px
            public int Tap;
            public byte LR, LG, LB, RR, RG, RB, UR, UG, UB, DR, DG, DB;
            public float GxR, GxG, GxB, GyR, GyG, GyB, GradNorm;
            public float Weight;
            public bool IsOuterMargin;
            public bool IsInnerRim;
            public float RInf;
        }

        sealed class TrailPoint { public double Ts; public PointF Pt; }

        readonly List<Feature> features = new List<Feature>();
        readonly List<Feature> halfFeatures = new List<Feature>();
        readonly List<TrailPoint> trail = new List<TrailPoint>();
        readonly List<double> postPressCoreHistory = new List<double>();
        readonly List<double> postPressEdgeHistory = new List<double>();
        List<Feature> postPressCoreFeatures;

        TrackerFrame refFrame;
        SizeF targetBoxTracker;
        PointF currentTracker;
        PointF velocityTracker; // tracker px / sec
        double lastTimestamp;
        int consecutiveWeak;
        int postPressFrames;
        int occlusionRecalibrationCount;
        RectangleF? activeOcclusionRect; // relative to target center in tracker px
        bool isHolding;

        public PointF CurrentTrackerPoint { get { return currentTracker; } }
        public PointF CurrentGlobalPoint { get { return refFrame.TrackerToGlobal(currentTracker); } }
        public double LastTimestamp { get { return lastTimestamp; } }
        public int FeatureCount { get { return features.Count; } }
        public RectangleF? ActiveOcclusionRect { get { return activeOcclusionRect; } }
        public SizeF TargetBoxTracker { get { return targetBoxTracker; } }

        internal AdaptiveVisualTracker(TrackerFrame reference, PointF anchorGlobal, SizeF boxGlobal, bool hold)
        {
            refFrame = reference;
            isHolding = hold;
            currentTracker = reference.GlobalToTracker(anchorGlobal);
            float sx = reference.Width / (float)Math.Max(1, reference.Bounds.Width);
            float sy = reference.Height / (float)Math.Max(1, reference.Bounds.Height);
            float bw = Math.Max(16f, Math.Min(260f, (boxGlobal.Width > 0 ? boxGlobal.Width : 140f) * sx));
            float bh = Math.Max(16f, Math.Min(220f, (boxGlobal.Height > 0 ? boxGlobal.Height : 80f) * sy));
            targetBoxTracker = new SizeF(bw, bh);
            lastTimestamp = reference.TimestampSec;
            trail.Add(new TrailPoint { Ts = lastTimestamp, Pt = currentTracker });
            ExtractFeatures(reference, currentTracker, targetBoxTracker);
            RebuildHalfFeatures(reference);
        }

        public bool HasSufficientTexture { get { return features.Count >= MinRequiredSamples; } }

        void ExtractFeatures(TrackerFrame frame, PointF center, SizeF box)
        {
            features.Clear();
            int stride = Math.Max(2, Math.Min(10, (int)(Math.Min(box.Width, box.Height) / 7.0f)));
            int tap = Math.Min(box.Width, box.Height) <= 28.0f ? 1 : 2;
            int coreHalfW = Math.Max(6, (int)Math.Round(box.Width * 0.5f));
            int coreHalfH = Math.Max(6, (int)Math.Round(box.Height * 0.5f));
            int collarX = Math.Max(2, Math.Min(6, (int)Math.Round(box.Width * 0.06f)));
            int collarY = Math.Max(2, Math.Min(6, (int)Math.Round(box.Height * 0.06f)));

            var rim = new List<Feature>();
            var core = new List<Feature>();
            var outer = new List<Feature>();

            SampleGrid(frame, center, coreHalfW, coreHalfH, collarX, collarY, stride, tap, 28, true, rim, core, outer);
            if (rim.Count + core.Count < 16 || rim.Count < 8)
            {
                rim.Clear(); core.Clear(); outer.Clear();
                SampleGrid(frame, center, coreHalfW, coreHalfH, 0, 0, Math.Max(2, stride - 1), tap, 12, false, rim, core, outer);
            }

            Comparison<Feature> byWeightDesc = (a, b) => b.Weight.CompareTo(a.Weight);
            rim.Sort(byWeightDesc);
            core.Sort(byWeightDesc);
            outer.Sort(byWeightDesc);

            // Stratified quota: ~50% rim (64), ~38% core (48), <=12% collar (16).
            int rimQuota = MaxFeatures / 2;
            int coreQuota = (MaxFeatures * 38) / 100;
            int outerQuota = MaxFeatures / 8;

            var chosen = new List<Feature>(MaxFeatures);
            AddQuota(chosen, rim, rimQuota);
            AddQuota(chosen, core, coreQuota);
            AddQuota(chosen, outer, outerQuota);
            // Spillover priority: rim -> core -> outer.
            AddRemaining(chosen, rim, rimQuota, MaxFeatures);
            AddRemaining(chosen, core, coreQuota, MaxFeatures);
            AddRemaining(chosen, outer, outerQuota, MaxFeatures);
            features.AddRange(chosen);
        }

        static void AddQuota(List<Feature> dst, List<Feature> src, int quota)
        {
            int n = Math.Min(quota, src.Count);
            for (int i = 0; i < n; i++) dst.Add(src[i]);
        }

        static void AddRemaining(List<Feature> dst, List<Feature> src, int startIdx, int cap)
        {
            for (int i = startIdx; i < src.Count && dst.Count < cap; i++) dst.Add(src[i]);
        }

        static void SampleGrid(TrackerFrame frame, PointF center, int coreHalfW, int coreHalfH, int collarX, int collarY,
            int stride, int tap, int minGrad, bool includeOuter, List<Feature> rim, List<Feature> core, List<Feature> outer)
        {
            int maxX = coreHalfW + (includeOuter ? collarX : 0);
            int maxY = coreHalfH + (includeOuter ? collarY : 0);
            for (int dy = -maxY; dy <= maxY; dy += stride)
            {
                int py = (int)Math.Round(center.Y + dy);
                if (py - tap < 0 || py + tap >= frame.Height) continue;
                for (int dx = -maxX; dx <= maxX; dx += stride)
                {
                    int px = (int)Math.Round(center.X + dx);
                    if (px - tap < 0 || px + tap >= frame.Width) continue;
                    Feature f = BuildFeature(frame, px, py, dx, dy, tap, coreHalfW, coreHalfH, minGrad);
                    if (f == null) continue;
                    if (f.IsOuterMargin) outer.Add(f);
                    else if (f.IsInnerRim) rim.Add(f);
                    else core.Add(f);
                }
            }
        }

        static Feature BuildFeature(TrackerFrame frame, int px, int py, float dx, float dy, int tap,
            int coreHalfW, int coreHalfH, int minGrad)
        {
            int w = frame.Width;
            int iL = (py * w + (px - tap)) * 4;
            int iR = (py * w + (px + tap)) * 4;
            int iU = ((py - tap) * w + px) * 4;
            int iD = ((py + tap) * w + px) * 4;
            byte[] rgba = frame.Rgba;
            int gxR = rgba[iR] - rgba[iL], gxG = rgba[iR + 1] - rgba[iL + 1], gxB = rgba[iR + 2] - rgba[iL + 2];
            int gyR = rgba[iD] - rgba[iU], gyG = rgba[iD + 1] - rgba[iU + 1], gyB = rgba[iD + 2] - rgba[iU + 2];
            int gradL1 = Math.Abs(gxR) + Math.Abs(gxG) + Math.Abs(gxB) + Math.Abs(gyR) + Math.Abs(gyG) + Math.Abs(gyB);
            if (gradL1 < minGrad) return null;
            float gradNorm = (float)Math.Sqrt(gxR * gxR + gxG * gxG + gxB * gxB + gyR * gyR + gyG * gyG + gyB * gyB);
            float rx = Math.Abs(dx) / Math.Max(1f, coreHalfW);
            float ry = Math.Abs(dy) / Math.Max(1f, coreHalfH);
            float rInf = Math.Max(rx, ry);
            bool isOuter = rInf > 1.0f;
            bool isRim = !isOuter && rInf >= 0.50f;
            float normDistSq = rx * rx + ry * ry;
            float weight = Math.Min(1.0f, gradL1 / 220.0f) * (1.0f / (1.0f + 0.25f * normDistSq)) * (isOuter ? 0.45f : 1.0f);
            return new Feature {
                Dx = dx, Dy = dy, Tap = tap,
                LR = rgba[iL], LG = rgba[iL + 1], LB = rgba[iL + 2],
                RR = rgba[iR], RG = rgba[iR + 1], RB = rgba[iR + 2],
                UR = rgba[iU], UG = rgba[iU + 1], UB = rgba[iU + 2],
                DR = rgba[iD], DG = rgba[iD + 1], DB = rgba[iD + 2],
                GxR = gxR, GxG = gxG, GxB = gxB, GyR = gyR, GyG = gyG, GyB = gyB, GradNorm = gradNorm,
                Weight = weight, IsOuterMargin = isOuter, IsInnerRim = isRim, RInf = rInf
            };
        }

        static byte[] Downsample2x(TrackerFrame frame, out int hw, out int hh)
        {
            hw = frame.Width / 2;
            hh = frame.Height / 2;
            byte[] dst = new byte[hw * hh * 4];
            byte[] src = frame.Rgba;
            int w = frame.Width;
            for (int y = 0; y < hh; y++)
            {
                int sy0 = y * 2 * w, sy1 = (y * 2 + 1) * w;
                int dy = y * hw * 4;
                for (int x = 0; x < hw; x++)
                {
                    int sx0 = (sy0 + x * 2) * 4, sx1 = sx0 + 4;
                    int sx2 = (sy1 + x * 2) * 4, sx3 = sx2 + 4;
                    int d = dy + x * 4;
                    dst[d] = (byte)((src[sx0] + src[sx1] + src[sx2] + src[sx3]) >> 2);
                    dst[d + 1] = (byte)((src[sx0 + 1] + src[sx1 + 1] + src[sx2 + 1] + src[sx3 + 1]) >> 2);
                    dst[d + 2] = (byte)((src[sx0 + 2] + src[sx1 + 2] + src[sx2 + 2] + src[sx3 + 2]) >> 2);
                    dst[d + 3] = 255;
                }
            }
            return dst;
        }

        void RebuildHalfFeatures(TrackerFrame frame)
        {
            halfFeatures.Clear();
            if (Math.Min(targetBoxTracker.Width, targetBoxTracker.Height) < 24.0f || frame.Width < 64 || frame.Height < 64)
                return;
            int hw, hh;
            byte[] halfRgba = Downsample2x(frame, out hw, out hh);
            var halfFrame = new TrackerFrame(hw, hh, frame.Bounds, frame.TimestampSec, halfRgba);
            var hc = new PointF(currentTracker.X * 0.5f, currentTracker.Y * 0.5f);
            int halfW = Math.Max(4, (int)Math.Round(targetBoxTracker.Width * 0.25f));
            int halfH = Math.Max(4, (int)Math.Round(targetBoxTracker.Height * 0.25f));
            int step = Math.Max(2, Math.Min(6, (int)(Math.Min(targetBoxTracker.Width, targetBoxTracker.Height) / 6.0f)));
            var rim = new List<Feature>(); var core = new List<Feature>(); var outer = new List<Feature>();
            SampleGrid(halfFrame, hc, halfW, halfH, 0, 0, step, 1, 20, false, rim, core, outer);
            rim.AddRange(core);
            rim.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            int cap = Math.Min(MaxHalfFeatures, rim.Count);
            for (int i = 0; i < cap; i++) halfFeatures.Add(rim[i]);
        }

        static double FeatureSimilarity(byte[] rgba, int w, int h, Feature f, int cx, int cy)
        {
            int px = cx + (int)Math.Round(f.Dx);
            int py = cy + (int)Math.Round(f.Dy);
            int t = f.Tap;
            if (px - t < 0 || px + t >= w || py - t < 0 || py + t >= h) return -1.0;
            int iL = (py * w + (px - t)) * 4;
            int iR = (py * w + (px + t)) * 4;
            int iU = ((py - t) * w + px) * 4;
            int iD = ((py + t) * w + px) * 4;
            int colorErr =
                Math.Abs(rgba[iL] - f.LR) + Math.Abs(rgba[iL + 1] - f.LG) + Math.Abs(rgba[iL + 2] - f.LB) +
                Math.Abs(rgba[iR] - f.RR) + Math.Abs(rgba[iR + 1] - f.RG) + Math.Abs(rgba[iR + 2] - f.RB) +
                Math.Abs(rgba[iU] - f.UR) + Math.Abs(rgba[iU + 1] - f.UG) + Math.Abs(rgba[iU + 2] - f.UB) +
                Math.Abs(rgba[iD] - f.DR) + Math.Abs(rgba[iD + 1] - f.DG) + Math.Abs(rgba[iD + 2] - f.DB);
            double colorSim = Math.Max(0.0, 1.0 - colorErr / 360.0);
            double edgeSim = 0.0;
            if (f.GradNorm > 1.0f)
            {
                float gxR = rgba[iR] - rgba[iL], gxG = rgba[iR + 1] - rgba[iL + 1], gxB = rgba[iR + 2] - rgba[iL + 2];
                float gyR = rgba[iD] - rgba[iU], gyG = rgba[iD + 1] - rgba[iU + 1], gyB = rgba[iD + 2] - rgba[iU + 2];
                float dot = gxR * f.GxR + gxG * f.GxG + gxB * f.GxB + gyR * f.GyR + gyG * f.GyG + gyB * f.GyB;
                if (dot > 0f)
                {
                    float curNorm = (float)Math.Sqrt(gxR * gxR + gxG * gxG + gxB * gxB + gyR * gyR + gyG * gyG + gyB * gyB);
                    if (curNorm > 1.0f)
                    {
                        float cos = dot / (curNorm * f.GradNorm);
                        float magRatio = Math.Min(curNorm / f.GradNorm, f.GradNorm / curNorm);
                        edgeSim = cos * magRatio;
                    }
                }
            }
            return 0.65 * colorSim + 0.35 * edgeSim;
        }

        static double ScoreAt(byte[] rgba, int w, int h, List<Feature> list, int cx, int cy,
            RectangleF? occRect, int minReq, int featureStride, out int unoccludedCount)
        {
            unoccludedCount = 0;
            double wSum = 0.0, sSum = 0.0;
            for (int i = 0; i < list.Count; i += featureStride)
            {
                Feature f = list[i];
                if (occRect.HasValue)
                {
                    RectangleF inflated = RectangleF.Inflate(occRect.Value, f.Tap, f.Tap);
                    if (inflated.Contains(f.Dx, f.Dy)) continue;
                }
                double sim = FeatureSimilarity(rgba, w, h, f, cx, cy);
                if (sim < 0.0) continue;
                unoccludedCount++;
                wSum += f.Weight;
                sSum += f.Weight * sim;
            }
            if (unoccludedCount < minReq || wSum <= 1e-6) return 0.0;
            return sSum / wSum;
        }

        public void ResetVelocityAndTrail(double ts)
        {
            velocityTracker = PointF.Empty;
            trail.Clear();
            trail.Add(new TrailPoint { Ts = ts, Pt = currentTracker });
            lastTimestamp = ts;
        }

        // Wide one-shot bootstrap re-acquisition when initial gap is 0.35s..4.0s (v0.6.5).
        public TrackStepResult BootstrapStep(TrackerFrame frame)
        {
            int boxMax = (int)Math.Ceiling(Math.Max(targetBoxTracker.Width, targetBoxTracker.Height));
            int radius = Math.Min(Math.Max(frame.Width, frame.Height) / 2, Math.Max(140, (int)Math.Round(boxMax * 2.5)));
            var res = SearchAndRefine(frame, currentTracker, radius, 0.015, 5, 0.48, 0.06, false);
            if (res.Status == TrackStepStatus.Tracked)
            {
                currentTracker = res.TrackerPoint;
                ResetVelocityAndTrail(frame.TimestampSec);
                consecutiveWeak = 0;
            }
            return res;
        }

        public TrackStepResult Step(TrackerFrame frame)
        {
            double dt = Math.Max(0.001, frame.TimestampSec - lastTimestamp);
            PointF pred = new PointF(
                Math.Max(0f, Math.Min(frame.Width - 1f, currentTracker.X + (float)(velocityTracker.X * dt))),
                Math.Max(0f, Math.Min(frame.Height - 1f, currentTracker.Y + (float)(velocityTracker.Y * dt))));
            double speed = Math.Sqrt(velocityTracker.X * velocityTracker.X + velocityTracker.Y * velocityTracker.Y);
            double boxMax = Math.Max(targetBoxTracker.Width, targetBoxTracker.Height);
            int searchRadius = Math.Max(16, Math.Min(96, (int)Math.Round(boxMax * 0.65 + speed * dt * 1.4)));

            var res = SearchAndRefine(frame, pred, searchRadius, 0.03, 3, WeakScoreThreshold, AmbiguityMargin, true);

            // Bounded 1-time late self-occlusion recalibration if holding and score turns weak.
            if (isHolding && res.Status != TrackStepStatus.Tracked && res.Status != TrackStepStatus.Ambiguous &&
                occlusionRecalibrationCount == 0 && refFrame != null)
            {
                occlusionRecalibrationCount++;
                if (CalibrateToolOcclusion(refFrame, frame, currentTracker))
                {
                    int reUnocc;
                    double reScore = ScoreAt(frame.Rgba, frame.Width, frame.Height, features,
                        (int)Math.Round(pred.X), (int)Math.Round(pred.Y), activeOcclusionRect, 8, 1, out reUnocc);
                    if (reScore >= 0.55 && reUnocc >= 8)
                        res = SearchAndRefine(frame, pred, searchRadius, 0.03, 3, WeakScoreThreshold, AmbiguityMargin, true);
                }
            }

            // Layer B: Post-press held-state identity AND-veto (catches hollow-frame deletion in 2 frames).
            if (isHolding && !activeOcclusionRect.HasValue && res.Status == TrackStepStatus.Tracked)
            {
                postPressFrames++;
                if (!VerifyPostPressIdentity(frame, res.TrackerPoint))
                    res.Status = TrackStepStatus.Coast;
            }

            if (res.Status == TrackStepStatus.Ambiguous)
            {
                return res; // immediate fail-closed
            }
            if (res.Status == TrackStepStatus.Tracked)
            {
                consecutiveWeak = 0;
                currentTracker = res.TrackerPoint;
                UpdateVelocity(frame.TimestampSec, currentTracker);
                lastTimestamp = frame.TimestampSec;
                return res;
            }

            // Weak frame: 1st weak -> Coast with damped velocity; 2nd consecutive -> Lost.
            consecutiveWeak++;
            if (consecutiveWeak >= ConsecutiveWeakLimit)
            {
                res.Status = TrackStepStatus.Lost;
                return res;
            }
            currentTracker = pred;
            velocityTracker = new PointF(velocityTracker.X * 0.7f, velocityTracker.Y * 0.7f);
            lastTimestamp = frame.TimestampSec;
            res.Status = TrackStepStatus.Coast;
            res.TrackerPoint = currentTracker;
            res.GlobalPoint = frame.TrackerToGlobal(currentTracker);
            return res;
        }

        TrackStepResult SearchAndRefine(TrackerFrame frame, PointF pred, int searchRadius, double priorWeight,
            int maxPeaks, double minScore, double minMargin, bool useHalfPyramid)
        {
            int minReq = activeOcclusionRect.HasValue ? 8 : MinRequiredSamples;
            int cx0 = (int)Math.Round(pred.X), cy0 = (int)Math.Round(pred.Y);
            double normDenom = Math.Max(25.0, searchRadius * searchRadius * 0.6);

            var coarseCandidates = new List<Tuple<int, int, double>>();
            if (useHalfPyramid && searchRadius > 24 && halfFeatures.Count >= 8 && frame.Width >= 64 && frame.Height >= 64)
            {
                int hw, hh;
                byte[] halfRgba = Downsample2x(frame, out hw, out hh);
                int hcx = cx0 / 2, hcy = cy0 / 2;
                int hRad = Math.Max(4, searchRadius / 2);
                int hStep = hRad > 32 ? 2 : 1;
                RectangleF? halfOcc = activeOcclusionRect.HasValue
                    ? (RectangleF?)new RectangleF(activeOcclusionRect.Value.X * 0.5f, activeOcclusionRect.Value.Y * 0.5f,
                        activeOcclusionRect.Value.Width * 0.5f, activeOcclusionRect.Value.Height * 0.5f)
                    : null;
                int halfMinReq = halfOcc.HasValue ? Math.Max(4, Math.Min(6, halfFeatures.Count / 4)) : 4;
                for (int y = Math.Max(2, hcy - hRad); y <= Math.Min(hh - 3, hcy + hRad); y += hStep)
                {
                    for (int x = Math.Max(2, hcx - hRad); x <= Math.Min(hw - 3, hcx + hRad); x += hStep)
                    {
                        int u;
                        double sc = ScoreAt(halfRgba, hw, hh, halfFeatures, x, y, halfOcc, halfMinReq, 1, out u);
                        if (sc <= 0.05) continue;
                        double dx = (x * 2) - cx0, dy = (y * 2) - cy0;
                        double obj = sc - priorWeight * Math.Min(1.0, (dx * dx + dy * dy) / normDenom);
                        coarseCandidates.Add(Tuple.Create(x * 2, y * 2, obj));
                    }
                }
            }
            else
            {
                int coarseStep = searchRadius > 60 ? 4 : 2;
                int fStride = features.Count > 64 ? 2 : 1;
                int coarseMinReq = Math.Max(3, minReq / fStride);
                for (int y = Math.Max(2, cy0 - searchRadius); y <= Math.Min(frame.Height - 3, cy0 + searchRadius); y += coarseStep)
                {
                    for (int x = Math.Max(2, cx0 - searchRadius); x <= Math.Min(frame.Width - 3, cx0 + searchRadius); x += coarseStep)
                    {
                        int u;
                        double sc = ScoreAt(frame.Rgba, frame.Width, frame.Height, features, x, y, activeOcclusionRect, coarseMinReq, fStride, out u);
                        if (sc <= 0.05) continue;
                        double dx = x - cx0, dy = y - cy0;
                        double obj = sc - priorWeight * Math.Min(1.0, (dx * dx + dy * dy) / normDenom);
                        coarseCandidates.Add(Tuple.Create(x, y, obj));
                    }
                }
            }
            coarseCandidates.Sort((a, b) => b.Item3.CompareTo(a.Item3));

            int fineRad = searchRadius > 60 ? 3 : 2;
            int peakSep = Math.Max(6, fineRad * 2);
            var seeds = new List<Point> { new Point(cx0, cy0) };
            for (int i = 0; i < coarseCandidates.Count && seeds.Count < maxPeaks + 1; i++)
            {
                var c = coarseCandidates[i];
                if (seeds.All(s => (s.X - c.Item1) * (s.X - c.Item1) + (s.Y - c.Item2) * (s.Y - c.Item2) >= peakSep * peakSep))
                    seeds.Add(new Point(c.Item1, c.Item2));
            }

            double bestObj = -1.0, bestScore = 0.0;
            int bestX = cx0, bestY = cy0, bestUnocc = 0;
            foreach (var seed in seeds)
            {
                for (int y = Math.Max(1, seed.Y - fineRad); y <= Math.Min(frame.Height - 2, seed.Y + fineRad); y++)
                {
                    for (int x = Math.Max(1, seed.X - fineRad); x <= Math.Min(frame.Width - 2, seed.X + fineRad); x++)
                    {
                        int u;
                        double sc = ScoreAt(frame.Rgba, frame.Width, frame.Height, features, x, y, activeOcclusionRect, minReq, 1, out u);
                        if (sc <= 0) continue;
                        double dx = x - cx0, dy = y - cy0;
                        double obj = sc - priorWeight * Math.Min(1.0, (dx * dx + dy * dy) / normDenom);
                        if (obj > bestObj) { bestObj = obj; bestScore = sc; bestX = x; bestY = y; bestUnocc = u; }
                    }
                }
            }

            // Stage 3: 1D parabolic subpixel fit clamped to [-0.5, +0.5].
            float subX = bestX, subY = bestY;
            if (bestScore > 0 && bestX > 1 && bestX < frame.Width - 2 && bestY > 1 && bestY < frame.Height - 2)
            {
                int dummy;
                double sL = ScoreAt(frame.Rgba, frame.Width, frame.Height, features, bestX - 1, bestY, activeOcclusionRect, minReq, 1, out dummy);
                double sR = ScoreAt(frame.Rgba, frame.Width, frame.Height, features, bestX + 1, bestY, activeOcclusionRect, minReq, 1, out dummy);
                double denomX = 2.0 * (sL - 2.0 * bestScore + sR);
                if (Math.Abs(denomX) > 1e-6) subX += (float)Math.Max(-0.5, Math.Min(0.5, (sL - sR) / denomX));
                double sU = ScoreAt(frame.Rgba, frame.Width, frame.Height, features, bestX, bestY - 1, activeOcclusionRect, minReq, 1, out dummy);
                double sD = ScoreAt(frame.Rgba, frame.Width, frame.Height, features, bestX, bestY + 1, activeOcclusionRect, minReq, 1, out dummy);
                double denomY = 2.0 * (sU - 2.0 * bestScore + sD);
                if (Math.Abs(denomY) > 1e-6) subY += (float)Math.Max(-0.5, Math.Min(0.5, (sU - sD) / denomY));
            }

            // Stage 4: Runner-up ambiguity check (top 4 coarse peaks separated by >= max(6, 0.20*boxMax)).
            double minSep = Math.Max(6.0, 0.20 * Math.Max(targetBoxTracker.Width, targetBoxTracker.Height));
            double secondPeak = 0.0;
            int checkedRunners = 0;
            for (int i = 0; i < coarseCandidates.Count && checkedRunners < 4; i++)
            {
                var c = coarseCandidates[i];
                double dist = Math.Sqrt((c.Item1 - bestX) * (c.Item1 - bestX) + (c.Item2 - bestY) * (c.Item2 - bestY));
                if (dist < minSep) continue;
                checkedRunners++;
                for (int ry = Math.Max(1, c.Item2 - 2); ry <= Math.Min(frame.Height - 2, c.Item2 + 2); ry++)
                {
                    for (int rx = Math.Max(1, c.Item1 - 2); rx <= Math.Min(frame.Width - 2, c.Item1 + 2); rx++)
                    {
                        double rDist = Math.Sqrt((rx - bestX) * (rx - bestX) + (ry - bestY) * (ry - bestY));
                        if (rDist < minSep) continue;
                        int ru;
                        double rsc = ScoreAt(frame.Rgba, frame.Width, frame.Height, features, rx, ry, activeOcclusionRect, minReq, 1, out ru);
                        if (rsc > secondPeak) secondPeak = rsc;
                    }
                }
            }

            bool weak = bestScore < minScore || bestUnocc < minReq;
            bool ambiguous = !weak && secondPeak > AmbiguityMinSecondPeak && (bestScore - secondPeak) < minMargin;
            var pt = new PointF(subX, subY);
            return new TrackStepResult {
                Status = ambiguous ? TrackStepStatus.Ambiguous : (weak ? TrackStepStatus.Coast : TrackStepStatus.Tracked),
                TrackerPoint = pt,
                GlobalPoint = frame.TrackerToGlobal(pt),
                Score = bestScore,
                SecondPeakScore = secondPeak,
                UnoccludedCount = bestUnocc
            };
        }

        void UpdateVelocity(double ts, PointF pt)
        {
            trail.Add(new TrailPoint { Ts = ts, Pt = pt });
            while (trail.Count > 2 && ts - trail[0].Ts > 0.12) trail.RemoveAt(0);
            if (trail.Count >= 2)
            {
                var first = trail[0];
                double span = ts - first.Ts;
                if (span >= 0.01)
                {
                    float cvx = (float)((pt.X - first.Pt.X) / span);
                    float cvy = (float)((pt.Y - first.Pt.Y) / span);
                    float vx = 0.75f * cvx + 0.25f * velocityTracker.X;
                    float vy = 0.75f * cvy + 0.25f * velocityTracker.Y;
                    float scaleX = refFrame.Width / (float)Math.Max(1, refFrame.Bounds.Width);
                    float maxV = (float)(MaxSpeedPtPerSec * scaleX);
                    float mag = (float)Math.Sqrt(vx * vx + vy * vy);
                    if (mag > maxV && mag > 1e-5f) { vx = vx * maxV / mag; vy = vy * maxV / mag; }
                    velocityTracker = new PointF(vx, vy);
                }
            }
        }

        public PointF ProjectLeadGlobal(double nowSec, double maxLeadMs = DefaultMaxLeadMs)
        {
            double clampedLead = Math.Max(0.0, Math.Min(0.20, Math.Min(maxLeadMs / 1000.0, Math.Max(0.0, nowSec - lastTimestamp))));
            PointF proj = new PointF(
                currentTracker.X + (float)(velocityTracker.X * clampedLead),
                currentTracker.Y + (float)(velocityTracker.Y * clampedLead));
            return refFrame.TrackerToGlobal(proj);
        }

        // Dynamic pointer-centered tool self-occlusion calibration (v0.6.5) with
        // Gate 1 (scale-invariant survival) and Gate 2 (outer-annulus scene-cut veto).
        public bool CalibrateToolOcclusion(TrackerFrame before, TrackerFrame after, PointF targetCenter)
        {
            if (before == null || after == null || before.Width != after.Width || before.Height != after.Height) return false;
            int cx = (int)Math.Round(targetCenter.X), cy = (int)Math.Round(targetCenter.Y);
            int maxBox = (int)Math.Ceiling(Math.Max(targetBoxTracker.Width, targetBoxTracker.Height));
            int halfSearch = Math.Max(24, Math.Min(112, (int)Math.Round(maxBox * 0.78)));

            // Pre-align after within +-10px (excluding 14px pointer probe disk if plenty of outer features exist).
            int bestDx = 0, bestDy = 0;
            double bestAlign = -1.0;
            RectangleF? probeMask = features.Count > 24 ? (RectangleF?)new RectangleF(-14, -14, 28, 28) : null;
            for (int dy = -10; dy <= 10; dy += 2)
            {
                for (int dx = -10; dx <= 10; dx += 2)
                {
                    int u;
                    double sc = ScoreAt(after.Rgba, after.Width, after.Height, features, cx + dx, cy + dy, probeMask, 6, 1, out u);
                    double obj = sc - 0.004 * (dx * dx + dy * dy) / 100.0;
                    if (obj > bestAlign) { bestAlign = obj; bestDx = dx; bestDy = dy; }
                }
            }
            if (bestAlign < 0.08) return false;

            int gridSize = halfSearch * 2 + 1;
            byte[] changed = new byte[gridSize * gridSize];
            int acx = cx + bestDx, acy = cy + bestDy;
            for (int ry = -halfSearch; ry <= halfSearch; ry++)
            {
                int ay = acy + ry, by = cy + ry;
                if (ay < 1 || ay >= after.Height - 1 || by < 1 || by >= before.Height - 1) continue;
                for (int rx = -halfSearch; rx <= halfSearch; rx++)
                {
                    int ax = acx + rx, bx = cx + rx;
                    if (ax < 1 || ax >= after.Width - 1 || bx < 1 || bx >= before.Width - 1) continue;
                    int ap = (ay * after.Width + ax) * 4;
                    int minMaxD = 999, minSumD = 999;
                    for (int ny = -1; ny <= 1; ny++)
                        for (int nx = -1; nx <= 1; nx++)
                        {
                            int bp = ((by + ny) * before.Width + (bx + nx)) * 4;
                            int dr = Math.Abs(after.Rgba[ap] - before.Rgba[bp]);
                            int dg = Math.Abs(after.Rgba[ap + 1] - before.Rgba[bp + 1]);
                            int db = Math.Abs(after.Rgba[ap + 2] - before.Rgba[bp + 2]);
                            int mx = Math.Max(dr, Math.Max(dg, db));
                            int sm = dr + dg + db;
                            if (mx < minMaxD) minMaxD = mx;
                            if (sm < minSumD) minSumD = sm;
                        }
                    if (minMaxD > 32 && minSumD > 48)
                        changed[(ry + halfSearch) * gridSize + (rx + halfSearch)] = 1;
                }
            }

            // 8-connected flood-fill seeded from disk radius min(8, halfSearch) around pointer.
            var visited = new bool[gridSize * gridSize];
            var queue = new Queue<int>();
            int seedR = Math.Min(8, halfSearch);
            for (int ry = -seedR; ry <= seedR; ry++)
                for (int rx = -seedR; rx <= seedR; rx++)
                {
                    if (rx * rx + ry * ry > seedR * seedR) continue;
                    int idx = (ry + halfSearch) * gridSize + (rx + halfSearch);
                    if (changed[idx] != 0 && !visited[idx]) { visited[idx] = true; queue.Enqueue(idx); }
                }
            if (queue.Count == 0) return false;
            int minRx = int.MaxValue, maxRx = int.MinValue, minRy = int.MaxValue, maxRy = int.MinValue;
            int count = 0;
            bool hitL = false, hitR = false, hitT = false, hitB = false;
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                int gx = cur % gridSize, gy = cur / gridSize;
                int rx = gx - halfSearch, ry = gy - halfSearch;
                count++;
                if (rx < minRx) minRx = rx; if (rx > maxRx) maxRx = rx;
                if (ry < minRy) minRy = ry; if (ry > maxRy) maxRy = ry;
                if (gx == 0) hitL = true; if (gx == gridSize - 1) hitR = true;
                if (gy == 0) hitT = true; if (gy == gridSize - 1) hitB = true;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = gx + dx, ny = gy + dy;
                        if (nx < 0 || nx >= gridSize || ny < 0 || ny >= gridSize) continue;
                        int ni = ny * gridSize + nx;
                        if (changed[ni] != 0 && !visited[ni]) { visited[ni] = true; queue.Enqueue(ni); }
                    }
            }
            int borders = (hitL ? 1 : 0) + (hitR ? 1 : 0) + (hitT ? 1 : 0) + (hitB ? 1 : 0);
            if (count < 4 || borders >= 3) return false;

            RectangleF occ = RectangleF.FromLTRB(minRx - 2, minRy - 2, maxRx + 3, maxRy + 3);

            // Gate 1: Scale-invariant survival outside occ.Inflate(tap).
            int survCount = 0, survRim = 0, survInside = 0;
            double totalWeight = 0, survWeight = 0;
            var surviving = new List<Feature>();
            foreach (var f in features)
            {
                totalWeight += f.Weight;
                if (RectangleF.Inflate(occ, f.Tap, f.Tap).Contains(f.Dx, f.Dy)) continue;
                survCount++;
                survWeight += f.Weight;
                if (f.IsInnerRim) survRim++;
                if (!f.IsOuterMargin) survInside++;
                surviving.Add(f);
            }
            if (survCount < Math.Max(10, features.Count / 6) || survRim < 4 ||
                survWeight < 0.15 * totalWeight || survInside < 6)
                return false;

            // Gate 2: Outer-annulus scene-cut veto.
            int valid = 0, matched = 0;
            double simSum = 0;
            foreach (var f in surviving)
            {
                double sim = FeatureSimilarity(after.Rgba, after.Width, after.Height, f, acx, acy);
                if (sim < 0) continue;
                valid++;
                simSum += sim;
                if (sim >= 0.40) matched++;
            }
            if (valid == 0) return false;
            double meanSim = simSum / valid;
            if (survInside >= 8)
            {
                int needMatch = Math.Min(Math.Max(8, (int)Math.Round(0.65 * valid)), Math.Max(8, features.Count / 5));
                if (valid < 8 || meanSim < 0.55 || matched < needMatch) return false;
            }
            else
            {
                if (valid < Math.Max(6, Math.Min(8, surviving.Count)) || meanSim < 0.52 || matched < Math.Max(5, (int)Math.Round(0.75 * valid)))
                    return false;
            }

            activeOcclusionRect = occ;
            return true;
        }

        // Layer B: Post-press held-state identity AND-veto (catches hollow-frame interior deletion in 2 frames).
        bool VerifyPostPressIdentity(TrackerFrame frame, PointF center)
        {
            if (postPressFrames < 2) return true;
            if (postPressCoreFeatures == null)
            {
                postPressCoreFeatures = new List<Feature>();
                foreach (var f in features)
                    if (!f.IsOuterMargin && !f.IsInnerRim && postPressCoreFeatures.Count < 48)
                        postPressCoreFeatures.Add(f);
                if (postPressCoreFeatures.Count < 4)
                {
                    int hw = Math.Max(4, (int)Math.Round(targetBoxTracker.Width * 0.25f));
                    int hh = Math.Max(4, (int)Math.Round(targetBoxTracker.Height * 0.25f));
                    var r = new List<Feature>(); var c = new List<Feature>(); var o = new List<Feature>();
                    SampleGrid(frame, center, hw, hh, 0, 0, Math.Max(2, Math.Min(hw, hh) / 3), 1, 8, false, r, c, o);
                    c.AddRange(r);
                    for (int i = 0; i < Math.Min(48, c.Count); i++) postPressCoreFeatures.Add(c[i]);
                }
                return true;
            }
            if (postPressCoreFeatures.Count == 0) return true;
            int cx = (int)Math.Round(center.X), cy = (int)Math.Round(center.Y);
            double bestCore = 0, bestEdge = 0;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    double cSum = 0, eSum = 0;
                    int cCnt = 0, eCnt = 0;
                    foreach (var f in postPressCoreFeatures)
                    {
                        double sim = FeatureSimilarity(frame.Rgba, frame.Width, frame.Height, f, cx + dx, cy + dy);
                        if (sim < 0) continue;
                        cSum += sim; cCnt++;
                        if (f.GradNorm > 12.0f) { eSum += sim; eCnt++; }
                    }
                    double curC = cCnt > 0 ? cSum / cCnt : 0;
                    double curE = eCnt > 0 ? eSum / eCnt : curC;
                    if (curC > bestCore) { bestCore = curC; bestEdge = curE; }
                }
            }
            if (postPressCoreHistory.Count >= 4)
            {
                double baseCore = Median(postPressCoreHistory);
                double baseEdge = Median(postPressEdgeHistory);
                if ((baseCore > 0.32 && bestCore < 0.48 * baseCore) ||
                    (baseEdge > 0.28 && bestEdge < 0.38 * baseEdge) ||
                    (baseCore > 0.32 && baseEdge > 0.28 && (bestCore * bestEdge) < 0.34 * baseCore * baseEdge))
                    return false;
            }
            postPressCoreHistory.Add(bestCore);
            postPressEdgeHistory.Add(bestEdge);
            if (postPressCoreHistory.Count > 9) { postPressCoreHistory.RemoveAt(0); postPressEdgeHistory.RemoveAt(0); }
            return true;
        }

        static double Median(List<double> values)
        {
            var copy = values.ToArray();
            Array.Sort(copy);
            return copy[copy.Length / 2];
        }

        // Co-Moving Rigid-Carrier Expansion (v0.6.5): when target displaced >= 6px during catch-up,
        // recruits co-moving rigid border/card features outside the core with stationary-background veto.
        public int ExpandCoMovingRigidCarrier(TrackerFrame refBefore, TrackerFrame movedAfter, PointF oldCenter, PointF newCenter)
        {
            if (refBefore == null || movedAfter == null || refBefore.Width != movedAfter.Width || refBefore.Height != movedAfter.Height)
                return 0;
            double disp = Math.Sqrt((newCenter.X - oldCenter.X) * (newCenter.X - oldCenter.X) + (newCenter.Y - oldCenter.Y) * (newCenter.Y - oldCenter.Y));
            if (disp < 6.0) return 0;

            int maxBox = (int)Math.Ceiling(Math.Max(targetBoxTracker.Width, targetBoxTracker.Height));
            int maxRad = Math.Min((int)(0.28 * Math.Max(refBefore.Width, refBefore.Height)), Math.Max(120, (int)Math.Round(maxBox * 2.5)));
            int step = Math.Max(6, Math.Min(10, maxRad / 14));
            int coreHW = (int)Math.Round(targetBoxTracker.Width * 0.5f);
            int coreHH = (int)Math.Round(targetBoxTracker.Height * 0.5f);
            int ox = (int)Math.Round(oldCenter.X), oy = (int)Math.Round(oldCenter.Y);
            int nx = (int)Math.Round(newCenter.X), ny = (int)Math.Round(newCenter.Y);

            var candidates = new List<Feature>();
            for (int dy = -maxRad; dy <= maxRad; dy += step)
            {
                for (int dx = -maxRad; dx <= maxRad; dx += step)
                {
                    if (Math.Abs(dx) <= coreHW && Math.Abs(dy) <= coreHH) continue;
                    int px = ox + dx, py = oy + dy;
                    if (px < 2 || px >= refBefore.Width - 2 || py < 2 || py >= refBefore.Height - 2) continue;
                    Feature f = BuildFeature(refBefore, px, py, dx, dy, 1, coreHW, coreHH, 28);
                    if (f == null) continue;
                    // Stationary-background veto: feature must have moved away from old position (or differs in ref at new pos).
                    double oldSim = FeatureSimilarity(movedAfter.Rgba, movedAfter.Width, movedAfter.Height, f, ox, oy);
                    double refAtNewSim = FeatureSimilarity(refBefore.Rgba, refBefore.Width, refBefore.Height, f, nx, ny);
                    if (oldSim >= 0.45 && refAtNewSim >= 0.45) continue;
                    // Rigid co-motion match in +-1px around newCenter.
                    double bestMoved = -1;
                    for (int jy = -1; jy <= 1; jy++)
                        for (int jx = -1; jx <= 1; jx++)
                        {
                            double ms = FeatureSimilarity(movedAfter.Rgba, movedAfter.Width, movedAfter.Height, f, nx + jx, ny + jy);
                            if (ms > bestMoved) bestMoved = ms;
                        }
                    if (bestMoved >= 0.72)
                    {
                        f.IsOuterMargin = false;
                        f.IsInnerRim = true;
                        candidates.Add(f);
                    }
                }
            }
            if (candidates.Count == 0) return 0;

            // Spatial BFS connectivity from core box.
            int connectDist = Math.Max(28, step * 4);
            var connected = new List<Feature>();
            var used = new bool[candidates.Count];
            var q = new Queue<Feature>();
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                float gx = Math.Max(0, Math.Abs(c.Dx) - coreHW);
                float gy = Math.Max(0, Math.Abs(c.Dy) - coreHH);
                if (gx * gx + gy * gy <= connectDist * connectDist) { used[i] = true; q.Enqueue(c); }
            }
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                connected.Add(cur);
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (used[i]) continue;
                    float dx = candidates[i].Dx - cur.Dx, dy = candidates[i].Dy - cur.Dy;
                    if (dx * dx + dy * dy <= connectDist * connectDist) { used[i] = true; q.Enqueue(candidates[i]); }
                }
            }
            if (connected.Count == 0) return 0;

            // 4-quadrant selection capped at 64 carrier features.
            var picked = new List<Feature>();
            for (int quad = 0; quad < 4; quad++)
            {
                var qList = connected.Where(c => ((c.Dx >= 0 ? 1 : 0) + (c.Dy >= 0 ? 2 : 0)) == quad)
                    .OrderByDescending(c => c.Dx * c.Dx + c.Dy * c.Dy).Take(16).ToList();
                picked.AddRange(qList);
            }
            if (picked.Count == 0) return 0;
            int keepOrig = Math.Max(64, MaxFeatures - picked.Count);
            if (features.Count > keepOrig) features.RemoveRange(keepOrig, features.Count - keepOrig);
            int room = Math.Max(0, MaxFeatures - features.Count);
            int added = Math.Min(room, picked.Count);
            float maxAbsX = targetBoxTracker.Width * 0.5f, maxAbsY = targetBoxTracker.Height * 0.5f;
            for (int i = 0; i < added; i++)
            {
                features.Add(picked[i]);
                if (Math.Abs(picked[i].Dx) > maxAbsX) maxAbsX = Math.Abs(picked[i].Dx);
                if (Math.Abs(picked[i].Dy) > maxAbsY) maxAbsY = Math.Abs(picked[i].Dy);
            }
            targetBoxTracker = new SizeF(Math.Min(260f, maxAbsX * 2f), Math.Min(220f, maxAbsY * 2f));
            RebuildHalfFeatures(movedAfter);
            return added;
        }
    }

    internal sealed class VisualFollowOutcome
    {
        public FollowEndReason Reason;
        public PointF FinalGlobalPoint;
        public int FramesProcessed;
        public double ElapsedSec;
        public bool WasHeld;
    }

    // Temporal catch-up + 20 Hz owner-fenced visual follow controller (v0.6.5).
    internal sealed class VisualFollowController
    {
        internal const double MaxReferenceAgeSeconds = 4.0;
        internal const double MaxFrameGapSeconds = 0.35;
        internal const double DefaultStallThresholdSeconds = 0.35;
        internal const int MinDurationMs = 250;
        internal const int DefaultDurationMs = 15000;
        internal const int MaxDurationMs = 30000;
        internal const int TickMs = 50;
        internal const int WatchdogTickMs = 80;

        static readonly string[] DynamicTrackingGoalMarkers = {
            "跟着", "跟随", "追踪", "跟住", "按住移动", "移动的目标", "follow", "track"
        };

        readonly object gate = new object();
        CancellationTokenSource activeCts;
        FollowEndReason? externalStopReason;
        Guid activeOwnerId;

        internal static bool IsDynamicTrackingGoal(string goal)
        {
            string s = (goal ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return false;
            for (int i = 0; i < DynamicTrackingGoalMarkers.Length; i++)
                if (s.IndexOf(DynamicTrackingGoalMarkers[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        public bool IsActive { get { lock (gate) return activeCts != null && !activeCts.IsCancellationRequested; } }

        public bool RequestStop(FollowEndReason reason)
        {
            CancellationTokenSource cts;
            lock (gate)
            {
                if (activeCts == null) return false;
                if (!externalStopReason.HasValue) externalStopReason = reason;
                cts = activeCts;
            }
            try { cts.Cancel(); } catch (Exception) { }
            return true;
        }

        public async Task<VisualFollowOutcome> RunAsync(
            TrackerFrame referenceFrame,
            TargetFrameBuffer frameBuffer,
            PointF anchorGlobal,
            SizeF boxGlobal,
            bool hold,
            int durationMs,
            HeldInputState heldState,
            Func<TrackerFrame> captureProbe,
            Action<PointF> movePointer,
            Action<PointF> pressDown,
            Action<string> releaseUp,
            Func<double> nowSec,
            CancellationToken callerToken)
        {
            double startNow = nowSec();
            if (referenceFrame == null || !referenceFrame.Bounds.Contains((int)anchorGlobal.X, (int)anchorGlobal.Y))
                return new VisualFollowOutcome { Reason = FollowEndReason.OutOfBounds, FinalGlobalPoint = anchorGlobal };
            if (startNow - referenceFrame.TimestampSec > MaxReferenceAgeSeconds)
                return new VisualFollowOutcome { Reason = FollowEndReason.StaleReference, FinalGlobalPoint = anchorGlobal };

            var tracker = new AdaptiveVisualTracker(referenceFrame, anchorGlobal, boxGlobal, hold);
            if (!tracker.HasSufficientTexture)
                return new VisualFollowOutcome { Reason = FollowEndReason.InsufficientTexture, FinalGlobalPoint = anchorGlobal };

            int clampedDuration = Math.Max(MinDurationMs, Math.Min(MaxDurationMs, durationMs > 0 ? durationMs : DefaultDurationMs));
            Guid ownerId = Guid.NewGuid();
            var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            lock (gate)
            {
                if (activeCts != null) { try { activeCts.Cancel(); } catch (Exception) { } }
                activeCts = linked;
                externalStopReason = null;
                activeOwnerId = ownerId;
            }

            int framesProcessed = 0;
            bool pressed = false;
            FollowEndReason endReason = FollowEndReason.Timeout;
            PointF lastGlobal = anchorGlobal;
            long lastGoodFrameTick = Environment.TickCount;

            // Independent 80ms owner-fenced stall watchdog task.
            var watchdogDone = new CancellationTokenSource();
            var watchdog = Task.Run(async () => {
                while (!watchdogDone.IsCancellationRequested && !linked.IsCancellationRequested)
                {
                    try { await Task.Delay(WatchdogTickMs, watchdogDone.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    int stallMs = unchecked(Environment.TickCount - (int)Interlocked.Read(ref lastGoodFrameTick));
                    if (stallMs > (int)(DefaultStallThresholdSeconds * 1000))
                    {
                        lock (gate) { if (activeOwnerId == ownerId && !externalStopReason.HasValue) externalStopReason = FollowEndReason.Stall; }
                        if (heldState != null) heldState.ReleaseOwnedPress(ownerId, releaseUp);
                        try { linked.Cancel(); } catch (Exception) { }
                        break;
                    }
                }
            });

            try
            {
                // Phase 1: Temporal catch-up from referenceFrame -> now.
                PointF preCatchUpTracker = tracker.CurrentTrackerPoint;
                var catchUp = frameBuffer != null ? frameBuffer.FramesAfter(referenceFrame.TimestampSec, startNow) : new List<TrackerFrame>();
                TrackerFrame preProbe = captureProbe();
                if (preProbe == null) { endReason = FollowEndReason.ProbeUnavailable; goto Finish; }
                if (preProbe.Width != referenceFrame.Width || preProbe.Height != referenceFrame.Height || preProbe.Bounds != referenceFrame.Bounds)
                { endReason = FollowEndReason.GeometryChanged; goto Finish; }
                if (catchUp.Count == 0 || preProbe.TimestampSec > catchUp[catchUp.Count - 1].TimestampSec)
                    catchUp.Add(preProbe);

                double prevTs = referenceFrame.TimestampSec;
                for (int i = 0; i < catchUp.Count; i++)
                {
                    TrackerFrame f = catchUp[i];
                    if (f.Width != referenceFrame.Width || f.Height != referenceFrame.Height || f.Bounds != referenceFrame.Bounds)
                    { endReason = FollowEndReason.GeometryChanged; goto Finish; }
                    double gap = f.TimestampSec - prevTs;
                    TrackStepResult stepRes;
                    if (i == 0 && gap > MaxFrameGapSeconds && gap <= MaxReferenceAgeSeconds)
                        stepRes = tracker.BootstrapStep(f);
                    else if (gap > MaxFrameGapSeconds)
                    { endReason = FollowEndReason.Stall; goto Finish; }
                    else stepRes = tracker.Step(f);
                    framesProcessed++;
                    prevTs = f.TimestampSec;
                    Interlocked.Exchange(ref lastGoodFrameTick, Environment.TickCount);
                    if (stepRes.Status == TrackStepStatus.Ambiguous) { endReason = FollowEndReason.Ambiguous; goto Finish; }
                    if (stepRes.Status == TrackStepStatus.Lost) { endReason = FollowEndReason.Lost; goto Finish; }
                    lastGlobal = stepRes.GlobalPoint;
                }

                // Co-moving rigid-carrier expansion if target displaced >= 6px during catch-up.
                if (catchUp.Count > 0)
                    tracker.ExpandCoMovingRigidCarrier(referenceFrame, catchUp[catchUp.Count - 1], preCatchUpTracker, tracker.CurrentTrackerPoint);

                // Phase 2: Initial acquire (adopt already-held button if present, zero duplicate mouseDown).
                linked.Token.ThrowIfCancellationRequested();
                movePointer(lastGlobal);
                if (hold)
                {
                    if (heldState != null && heldState.HasHeldMouseButton && heldState.AdoptPress(ownerId, "left", Point.Round(lastGlobal)))
                    {
                        pressed = true;
                    }
                    else
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (heldState == null) pressDown(lastGlobal);
                        else if (!heldState.AcquirePress(ownerId, "left", Point.Round(lastGlobal), () => pressDown(lastGlobal)))
                        { endReason = FollowEndReason.DispatchError; goto Finish; }
                        pressed = true;
                    }
                }

                // Phase 3: 20 Hz live tracking loop.
                bool calibratedOcclusion = !hold;
                double deadline = startNow + clampedDuration / 1000.0;
                while (nowSec() < deadline)
                {
                    if (linked.IsCancellationRequested)
                    {
                        endReason = ResolveStopReason(callerToken);
                        goto Finish;
                    }
                    if (hold && heldState != null && !heldState.OwnsPress(ownerId))
                    {
                        endReason = FollowEndReason.SpeechRelease;
                        goto Finish;
                    }
                    try { await Task.Delay(TickMs, linked.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        endReason = ResolveStopReason(callerToken);
                        goto Finish;
                    }
                    if (hold && heldState != null && !heldState.OwnsPress(ownerId))
                    {
                        endReason = FollowEndReason.SpeechRelease;
                        goto Finish;
                    }

                    TrackerFrame cur = captureProbe();
                    if (cur == null) { endReason = FollowEndReason.ProbeUnavailable; goto Finish; }
                    if (cur.Width != referenceFrame.Width || cur.Height != referenceFrame.Height || cur.Bounds != referenceFrame.Bounds)
                    { endReason = FollowEndReason.GeometryChanged; goto Finish; }
                    if (cur.TimestampSec - tracker.LastTimestamp > DefaultStallThresholdSeconds)
                    { endReason = FollowEndReason.Stall; goto Finish; }

                    if (!calibratedOcclusion)
                    {
                        calibratedOcclusion = true;
                        tracker.CalibrateToolOcclusion(preProbe, cur, tracker.CurrentTrackerPoint);
                    }

                    TrackStepResult res = tracker.Step(cur);
                    framesProcessed++;
                    Interlocked.Exchange(ref lastGoodFrameTick, Environment.TickCount);
                    if (res.Status == TrackStepStatus.Ambiguous) { endReason = FollowEndReason.Ambiguous; goto Finish; }
                    if (res.Status == TrackStepStatus.Lost) { endReason = FollowEndReason.Lost; goto Finish; }

                    PointF leadPt = tracker.ProjectLeadGlobal(nowSec());
                    Rectangle padded = Rectangle.Inflate(cur.Bounds, 8, 8);
                    if (!cur.Bounds.Contains((int)Math.Round(res.GlobalPoint.X), (int)Math.Round(res.GlobalPoint.Y)) ||
                        !padded.Contains((int)Math.Round(leadPt.X), (int)Math.Round(leadPt.Y)))
                    {
                        endReason = FollowEndReason.OutOfBounds;
                        goto Finish;
                    }
                    lastGlobal = new PointF(
                        Math.Max(cur.Bounds.Left, Math.Min(cur.Bounds.Right - 1, leadPt.X)),
                        Math.Max(cur.Bounds.Top, Math.Min(cur.Bounds.Bottom - 1, leadPt.Y)));

                    // Re-check ownership right before pointer update (0ms voice release invariant).
                    if (hold && heldState != null && !heldState.OwnsPress(ownerId))
                    {
                        endReason = FollowEndReason.SpeechRelease;
                        goto Finish;
                    }
                    movePointer(lastGlobal);
                    if (heldState != null) heldState.UpdateLocation(ownerId, Point.Round(lastGlobal));
                }
                endReason = FollowEndReason.Timeout;
            }
            catch (OperationCanceledException)
            {
                endReason = ResolveStopReason(callerToken);
            }
            catch (Exception)
            {
                endReason = FollowEndReason.DispatchError;
            }
            Finish:
            watchdogDone.Cancel();
            try { await watchdog.ConfigureAwait(false); } catch (Exception) { }
            watchdogDone.Dispose();
            if (pressed)
            {
                if (heldState != null) heldState.ReleaseOwnedPress(ownerId, releaseUp);
                else if (releaseUp != null) releaseUp("left");
            }
            if (frameBuffer != null) frameBuffer.Disarm();
            lock (gate)
            {
                if (activeOwnerId == ownerId) { activeCts = null; activeOwnerId = Guid.Empty; }
            }
            linked.Dispose();
            return new VisualFollowOutcome {
                Reason = endReason,
                FinalGlobalPoint = lastGlobal,
                FramesProcessed = framesProcessed,
                ElapsedSec = Math.Max(0, nowSec() - startNow),
                WasHeld = pressed
            };
        }

        FollowEndReason ResolveStopReason(CancellationToken callerToken)
        {
            lock (gate)
            {
                if (externalStopReason.HasValue) return externalStopReason.Value;
            }
            return callerToken.IsCancellationRequested ? FollowEndReason.ExternalStop : FollowEndReason.GateCancelled;
        }
    }
}
