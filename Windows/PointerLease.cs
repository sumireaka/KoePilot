using System;
using System.Diagnostics;
using System.Drawing;

namespace KoePilot.Windows
{
    internal enum TakeoverSource
    {
        None,
        PointerMove,
        PointerClick,
        PointerWheel,
        Keyboard,
        ManualModifier
    }

    internal sealed class UserTakeoverException : InvalidOperationException
    {
        public readonly TakeoverSource TakeoverKind;

        internal UserTakeoverException(TakeoverSource source, string message = null)
            : base(message ?? "检测到手动键盘或鼠标输入，已交还控制权并暂停自动操控。")
        {
            TakeoverKind = source;
        }
    }

    // Port of SayHand's pointer_lease state machine (MIT, Lenfaa/sayhand).
    // The system pointer belongs to the user. The executor borrows it for a
    // single gesture; the real user's movement during that loan is accumulated
    // and applied when the pointer goes home, so no movement is lost.
    internal sealed class PointerLease
    {
        internal struct Verdict
        {
            public bool Hide;
            public Point? Warp;
        }

        enum Hold { Free, Borrowed, Parked }

        readonly object gate = new object();
        Hold hold;
        Point home;
        long? movedAtMs;
        long untilMs;
        int loanDx, loanDy;
        bool keysHeld;
        int takeoverCount;
        TakeoverSource lastTakeoverSource;
        long lastTakeoverMs;

        static readonly Stopwatch Clock = Stopwatch.StartNew();

        internal static readonly PointerLease Current = new PointerLease();

        internal static long NowMs { get { return Clock.ElapsedMilliseconds; } }

        internal bool InUse(long gapMs)
        {
            lock (gate)
                return movedAtMs.HasValue && NowMs - movedAtMs.Value < gapMs;
        }

        internal bool IsHeld { get { lock (gate) return hold != Hold.Free; } }
        internal bool IsParked { get { lock (gate) return hold == Hold.Parked; } }
        internal bool IsBorrowed { get { lock (gate) return hold == Hold.Borrowed; } }
        internal bool KeysHeld { get { lock (gate) return keysHeld; } }
        internal bool TakeoverPending { get { lock (gate) return takeoverCount > 0; } }
        internal TakeoverSource LastTakeoverSource { get { lock (gate) return lastTakeoverSource; } }
        internal long LastTakeoverMs { get { lock (gate) return lastTakeoverMs; } }

        internal void RequestTakeover(TakeoverSource source = TakeoverSource.Keyboard)
        {
            lock (gate)
            {
                takeoverCount++;
                if (source != TakeoverSource.None) lastTakeoverSource = source;
                lastTakeoverMs = NowMs;
            }
        }

        internal void ClearTakeover()
        {
            lock (gate)
            {
                takeoverCount = 0;
                lastTakeoverSource = TakeoverSource.None;
            }
        }

        internal void HoldKeys(bool down)
        {
            lock (gate) keysHeld = down;
        }

        // `cursor` is read after the hooks can hold user movement back, so no
        // movement is lost between choosing the home point and starting the loan.
        internal void Begin(Func<Point> cursor, long longestMs)
        {
            lock (gate)
            {
                if (hold != Hold.Parked)
                {
                    Point point = cursor != null ? cursor() : Point.Empty;
                    home = point;
                }
                hold = Hold.Borrowed;
                // A cursor() implementation may take a few milliseconds; compute
                // the deadline after reading it while still holding the lock.
                untilMs = NowMs + Math.Max(0, longestMs);
                loanDx = loanDy = 0;
            }
        }

        // Drags take longer than a click. Extending never revives a lost loan.
        internal void Extend(long longestMs)
        {
            lock (gate)
            {
                if (hold == Hold.Borrowed) untilMs = NowMs + Math.Max(0, longestMs);
            }
        }

        internal void Park()
        {
            lock (gate)
            {
                if (hold != Hold.Free) hold = Hold.Parked;
            }
        }

        internal Point? Home()
        {
            lock (gate) return hold != Hold.Free ? (Point?)home : null;
        }

        internal Point? End()
        {
            lock (gate)
            {
                Point? result = hold != Hold.Free ? (Point?)home : null;
                hold = Hold.Free;
                loanDx = loanDy = 0;
                return result;
            }
        }

        // The user's pointer moved onto one of KoePilot's own controls while a
        // move action was parked over the target. Drop the loan without warping:
        // their pointer is already heading to the HUD and the click must land.
        internal bool ReleaseParked()
        {
            lock (gate)
            {
                if (hold != Hold.Parked) return false;
                hold = Hold.Free;
                loanDx = loanDy = 0;
                return true;
            }
        }

        // ---- called by the low-level mouse hook for real events only ----

        internal Verdict OnMove(int dx, int dy, long nowMs)
        {
            lock (gate)
            {
                movedAtMs = nowMs;
                if (hold == Hold.Free) return new Verdict();
                home = new Point(home.X + dx, home.Y + dy);
                if (hold == Hold.Borrowed && nowMs < untilMs)
                {
                    loanDx += dx;
                    loanDy += dy;
                    // The old KoePilot glide cancelled once the real cursor
                    // deviated by more than 36 px. Hidden or not, a deliberate
                    // user movement of that size is a takeover request.
                    if (Math.Abs(loanDx) > 36 || Math.Abs(loanDy) > 36)
                    {
                        takeoverCount++;
                        lastTakeoverSource = TakeoverSource.PointerMove;
                        lastTakeoverMs = nowMs;
                    }
                    return new Verdict { Hide = true };
                }
                hold = Hold.Free;
                // A parked pointer was left over a hover target. Moving the
                // mouse is not itself a takeover (SayHand's hook behaves the
                // same way); the pointer simply goes home and the user can
                // keep moving or click, which will be treated as takeover.
                return new Verdict { Hide = true, Warp = home };
            }
        }

        internal Verdict OnPress(long nowMs)
        {
            lock (gate)
            {
                if (hold == Hold.Free) return new Verdict();
                if (hold == Hold.Borrowed && nowMs < untilMs)
                {
                    takeoverCount++;
                    lastTakeoverSource = TakeoverSource.PointerClick;
                    lastTakeoverMs = nowMs;
                    return new Verdict { Hide = true };
                }
                hold = Hold.Free;
                takeoverCount++;
                lastTakeoverSource = TakeoverSource.PointerClick;
                lastTakeoverMs = nowMs;
                return new Verdict { Hide = true, Warp = home };
            }
        }
    }
}
