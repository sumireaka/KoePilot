using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace KoePilot.Windows
{
    internal static class PointerLeaseTests
    {
        static void Check(bool ok, string why)
        {
            if (!ok) throw new Exception("Pointer lease: " + why);
        }

        static Point Any()
        {
            return new Point(1, 1);
        }

        internal static void Run()
        {
            // The first four cases mirror pointer_lease.rs's own unit tests.
            var lease = new PointerLease();
            long now = PointerLease.NowMs;
            var idle = lease.OnMove(3, 3, now);
            Check(!idle.Hide && !idle.Warp.HasValue, "free movement passes through");
            Check(lease.InUse(100000) && !lease.InUse(0), "in-use window");
            lease.Begin(() => new Point(100, 200), 100000);
            Check(lease.IsBorrowed && !lease.IsParked, "borrowed state");
            var v = lease.OnMove(5, -2, now);
            Check(v.Hide && !v.Warp.HasValue, "movement during loan is held back");
            v = lease.OnMove(5, -2, now);
            Check(v.Hide && !v.Warp.HasValue, "second hidden movement");
            Check(lease.Home() == new Point(110, 196), "home includes hidden movement");
            Check(lease.End() == new Point(110, 196) && lease.End() == null && lease.Home() == null,
                "end returns home once");

            var forgotten = new PointerLease();
            forgotten.Begin(() => new Point(10, 10), 0);
            var expired = forgotten.OnMove(1, 0, PointerLease.NowMs + 5);
            Check(expired.Hide && expired.Warp == new Point(11, 10), "expired loan ends");
            Check(forgotten.Home() == null, "expired loan is free");

            var parked = new PointerLease();
            now = PointerLease.NowMs;
            parked.Begin(() => new Point(10, 10), 100000);
            parked.Park();
            parked.Begin(() => new Point(500, 500), 100000);
            Check(parked.Home() == new Point(10, 10), "a new loan does not take the parking place as home");
            parked.Park();
            var returned = parked.OnMove(2, 2, now);
            Check(returned.Hide && returned.Warp == new Point(12, 12), "moving a parked pointer returns it home");
            Check(!parked.TakeoverPending, "moving a parked pointer is not itself a takeover");
            Check(!parked.OnMove(2, 2, now).Hide, "after returning home movement is free");
            parked.Park();
            Check(parked.Home() == null, "nothing to park");

            var click = new PointerLease();
            now = PointerLease.NowMs;
            Check(!click.OnPress(now).Hide, "free click reaches the program");
            click.Begin(() => new Point(10, 10), 100000);
            var hiddenClick = click.OnPress(now);
            Check(hiddenClick.Hide && !hiddenClick.Warp.HasValue, "a user click during a loan is swallowed");
            Check(click.Home() == new Point(10, 10), "the executor still returns the pointer");
            Check(click.TakeoverPending, "a swallowed click is a takeover request");
            click.ClearTakeover();
            click.Park();
            var parkedClick = click.OnPress(now);
            Check(parkedClick.Hide && parkedClick.Warp == new Point(10, 10), "clicking a parked pointer returns it");
            Check(click.End() == null, "parked click releases the loan");

            // KoePilot-specific takeover and hold flags.
            var guard = new PointerLease();
            guard.Begin(() => new Point(50, 50), 100000);
            guard.OnMove(20, 0, PointerLease.NowMs);
            Check(!guard.TakeoverPending, "small accidental movement is absorbed");
            guard.OnMove(20, 0, PointerLease.NowMs);
            Check(guard.TakeoverPending && guard.LastTakeoverSource == TakeoverSource.PointerMove,
                "deliberate user movement requests takeover with PointerMove source");
            guard.RequestTakeover(TakeoverSource.Keyboard);
            Check(guard.LastTakeoverSource == TakeoverSource.Keyboard, "explicit keyboard takeover source");
            guard.ClearTakeover();
            Check(!guard.TakeoverPending && guard.LastTakeoverSource == TakeoverSource.None, "takeover and source can be cleared");
            var tex = new UserTakeoverException(TakeoverSource.PointerClick);
            Check(tex is InvalidOperationException && tex.TakeoverKind == TakeoverSource.PointerClick &&
                PanelController.MustStop(tex), "UserTakeoverException preserves MustStop semantics and TakeoverKind");
            guard.HoldKeys(true);
            Check(guard.KeysHeld, "keys held flag");
            guard.HoldKeys(false);
            Check(!guard.KeysHeld, "keys released flag");

            var releasing = new PointerLease();
            releasing.Begin(() => new Point(30, 30), 100000);
            releasing.Park();
            Check(releasing.ReleaseParked() && !releasing.IsHeld && !releasing.TakeoverPending,
                "parked pointer can be released for KoePilot's own HUD");
            Check(!releasing.ReleaseParked(), "release is one-shot");

            var extend = new PointerLease();
            extend.Begin(() => new Point(5, 5), 0);
            extend.Extend(100000);
            var extended = extend.OnMove(3, 0, PointerLease.NowMs);
            Check(extended.Hide && !extended.Warp.HasValue, "extend keeps a drag loan open");
            extend.End();
            Console.WriteLine("Pointer lease: home return, hidden movement, expiry, parking, click swallowing + takeover passed.");
        }

        internal static int RunProbe()
        {
            bool started = InputHook.EnsureStarted();
            Console.WriteLine("Input hook installed: " + started + " (" + InputHook.LastError + ")");
            if (!started) return 2;
            Point original;
            if (!GetCursorPos(out original)) { Console.WriteLine("Cannot read cursor."); return 3; }
            var screen = System.Windows.Forms.Screen.FromPoint(original).WorkingArea;
            var target = new Point(Math.Min(screen.Right - 2, original.X + 24), Math.Min(screen.Bottom - 2, original.Y + 24));
            try
            {
                PointerLease.Current.ClearTakeover();
                long start = PointerLease.NowMs;
                PointerLease.Current.Begin(() => { Point p; GetCursorPos(out p); return p; }, 5000);
                if (!SetCursorPos(target.X, target.Y)) throw new Exception("SetCursorPos failed");
                Thread.Sleep(120);
                bool hiddenMove = PointerLease.Current.TakeoverPending;
                Point? home = PointerLease.Current.End();
                if (!home.HasValue) throw new Exception("Lease lost its home");
                SetCursorPos(home.Value.X, home.Value.Y);
                Thread.Sleep(80);
                Point after; GetCursorPos(out after);
                Console.WriteLine("Pointer probe: target=" + target + " home=" + home.Value + " after=" + after +
                    " ownMoveTakeover=" + hiddenMove + " elapsed=" + (PointerLease.NowMs - start) + "ms");
                Check(!hiddenMove, "programmatic SetCursorPos must not look like user movement");
                Check(Math.Abs(after.X - original.X) <= 1 && Math.Abs(after.Y - original.Y) <= 1,
                    "pointer is returned to the user's home");
                Check(InputHook.Armed == false, "hook starts unarmed");
                InputHook.Arm(true);
                Check(InputHook.Armed, "hook arms");
                InputHook.Arm(false);
                Check(!InputHook.Armed, "hook disarms");
                Console.WriteLine("Input hook: installed, own SetCursorPos ignored, pointer returned, arm/disarm passed.");
                return 0;
            }
            finally
            {
                PointerLease.Current.End();
                SetCursorPos(original.X, original.Y);
                InputHook.Stop();
            }
        }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    }
}
