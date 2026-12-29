using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    internal static partial class Desktop
    {
        // Per automatic run, independent of the Live/WebRTC stream. One producer,
        // one latest local bitmap. No UIA, JPEG encoding, disk or network on the
        // producer. Only a validated post-dispatch sample may leave the slot.
        internal sealed class ActionFrames : IDisposable
        {
            readonly object gate = new object();
            readonly CancellationToken token;
            readonly Func<int> revision;
            DesktopFrame target;
            int owner, epoch, stamp, interval, due;
            Bitmap latest;
            int[] latestMotion;
            int[] motion;
            bool stopped, feeding, reusable;
            Task worker;

            internal ActionFrames(CancellationToken token, Func<int> revision)
            {
                this.token = token;
                this.revision = revision;
            }

            internal static bool CanReuse(DesktopFrame bound, DesktopFrame current, int owner, int revision, int at, int now)
            {
                int age = unchecked(now - at);
                return revision >= 0 && owner == revision && age >= 0 && age <= 120 && SameSurface(bound, current);
            }

            // Invalidate even an in-flight copy. Callers hold gate throughout.
            void Clear()
            {
                epoch++;
                target = null;
                feeding = reusable = false;
                motion = null;
                latestMotion = null;
                if (latest != null) { latest.Dispose(); latest = null; }
                Monitor.PulseAll(gate);
            }

            internal void Invalidate()
            {
                lock (gate) Clear();
            }

            internal void Watch(DesktopFrame frame)
            {
                lock (gate)
                {
                    Clear();
                    owner = revision();
                    if (stopped || token.IsCancellationRequested || owner < 0 || !SameSurface(frame, frame)) return;
                    target = frame;
                    // We have just captured a complete frame. Short model
                    // calls won't need another copy until input is dispatched.
                    due = unchecked(Environment.TickCount + 160);
                    if (worker == null) worker = Task.Run((Action)Produce);
                }
            }

            internal Bitmap Take(DesktopFrame current)
            {
                int[] ignored;
                return Take(current, out ignored);
            }

            internal Bitmap Take(DesktopFrame current, out int[] precomputedMotion)
            {
                lock (gate)
                {
                    Bitmap result = null;
                    precomputedMotion = null;
                    if (reusable && !token.IsCancellationRequested &&
                        CanReuse(target, current, owner, revision(), stamp, Environment.TickCount))
                    {
                        result = latest;
                        precomputedMotion = latestMotion;
                        latest = null; // Ownership moves to CaptureScreen.
                        latestMotion = null;
                    }
                    Clear();
                    return result;
                }
            }

            bool Current(DesktopFrame expected, int expectedOwner)
            {
                return !token.IsCancellationRequested && revision() == expectedOwner &&
                    Foreground() == expected.CapturedForeground && !IsIconic(expected.CapturedForeground) &&
                    CaptureStillCurrent(expected, expected.CapturedForeground);
            }

            void Produce()
            {
                Bitmap back = null;
                try
                {
                    while (true)
                    {
                        DesktopFrame bound;
                        int version, expectedOwner;
                        lock (gate)
                        {
                            if (stopped || token.IsCancellationRequested) return;
                            if (target == null) { Monitor.Wait(gate); continue; }
                            if (revision() != owner) { Clear(); continue; }
                            int delay = unchecked(due - Environment.TickCount);
                            if (delay > 0) { Monitor.Wait(gate, Math.Min(190, delay)); continue; }
                            if (reusable) { Clear(); continue; }
                            bound = target;
                            version = epoch;
                            expectedOwner = owner;
                        }
                        int started = Environment.TickCount;
                        int[] pixels = null;
                        try
                        {
                            if (Current(bound, expectedOwner))
                            {
                                var rect = bound.Bounds;
                                if (back != null && back.Size != rect.Size) { back.Dispose(); back = null; }
                                if (back == null) back = new Bitmap(rect.Width, rect.Height, PixelFormat.Format24bppRgb);
                                using (var g = Graphics.FromImage(back))
                                    g.CopyFromScreen(rect.Location, Point.Empty, rect.Size, CopyPixelOperation.SourceCopy);
                                if (Current(bound, expectedOwner)) pixels = ReadPixels(back);
                            }
                        }
                        catch (InvalidOperationException) { }
                        catch (ExternalException) { }
                        catch (ArgumentException) { }
                        lock (gate)
                        {
                            if (version != epoch) continue;
                            if (pixels == null) { Clear(); continue; }
                            Bitmap old = latest;
                            latest = back;
                            back = old;
                            stamp = started;
                            latestMotion = pixels;
                            motion = pixels;
                            reusable = false;
                            int elapsed = unchecked(Environment.TickCount - started);
                            bool rapid = feeding && interval < 40;
                            due = unchecked(Environment.TickCount + Math.Max(rapid ? 0 : 4, (feeding ? interval : 190) - elapsed));
                            Monitor.PulseAll(gate);
                            // On slower displays the copy itself spans an entire
                            // sampling period. Wake as soon as this sample has
                            // been inspected instead of paying another timer tick.
                            if (rapid && elapsed >= interval) Monitor.Wait(gate, 18);
                        }
                    }
                }
                finally
                {
                    if (back != null) back.Dispose();
                    lock (gate) { stopped = true; Clear(); }
                }
            }

            // Never count a sample that started before input dispatch finished.
            // Missing or invalidated stream falls back to the normal guarded path.
            internal string Observe(DesktopFrame before, Reaction reaction, Stopwatch watch, bool navigation)
            {
                lock (gate)
                {
                    if (target == null || owner != revision() || !SameSurface(target, before)) return null;
                    int version = ++epoch;
                    feeding = true;
                    reusable = false;
                    motion = null;
                    interval = before.Speed == ActionSpeed.Deliberate ? 58 :
                        navigation ? (before.Speed == ActionSpeed.Fast ? 25 : 50) :
                        (before.Speed == ActionSpeed.Fast ? 26 : 40);
                    // Let the compositor present the first post-input update.
                    due = unchecked(Environment.TickCount + (navigation
                        ? (before.Speed == ActionSpeed.Fast ? 6 : 18)
                        : (before.Speed == ActionSpeed.Deliberate ? 30 : before.Speed == ActionSpeed.Fast ? 12 : 22)));
                    Monitor.PulseAll(gate);
                    try
                    {
                        while (watch.ElapsedMilliseconds < reaction.Limit)
                        {
                            token.ThrowIfCancellationRequested();
                            ThrowIfTakenOver(token);
                            if (version != epoch || owner != revision()) return null;
                            if (motion == null) { Monitor.Wait(gate, 18); continue; }
                            var grid = motion;
                            motion = null;
                            int elapsed = (int)watch.ElapsedMilliseconds;
                            if (!reaction.Update(elapsed, grid, false))
                            {
                                Monitor.PulseAll(gate);
                                continue;
                            }
                            if (elapsed >= reaction.Limit) break;
                            // Any settled post-action frame on the same verified surface is eligible
                            // for fresh reuse within 120ms; unchanged/limit/focus-shift frames are never reused.
                            reusable = reaction.Reacted;
                            return reaction.Reacted ? "settled" : "unchanged";
                        }
                        return "limit";
                    }
                    finally
                    {
                        feeding = false;
                        // Leave the exact accepted bitmap for the next capture,
                        // rather than replacing it with an unverified later frame.
                        if (reusable)
                        {
                            epoch++;
                            due = unchecked(stamp + 121);
                            Monitor.PulseAll(gate);
                        }
                    }
                }
            }

            public void Dispose()
            {
                lock (gate) { stopped = true; Clear(); }
            }
        }
    }
}
