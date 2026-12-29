using System;
using System.Drawing;
using System.Threading;

namespace KoePilot.Windows
{
    internal static partial class Desktop
    {
        // One pointer loan around a single gesture. Borrowing hides the real
        // user's movement from the system pointer and adds it at home when the
        // pointer is returned. If anything fails before Park(), the finally
        // block still gives the pointer back to its rightful owner.
        sealed class PointerLoan : IDisposable
        {
            bool parked;
            bool ended;

            internal PointerLoan(long longestMs)
            {
                InputHook.EnsureStarted();
                PointerLease.Current.Begin(ReadCursorPoint, longestMs);
            }

            internal void Extend(long longestMs)
            {
                PointerLease.Current.Extend(longestMs);
            }

            // Leave the pointer over the target so hover menus can stay open.
            // The next real mouse movement (or click) returns it home.
            internal void Park()
            {
                if (ended) return;
                parked = true;
                PointerLease.Current.Park();
            }

            public void Dispose()
            {
                if (ended) return;
                ended = true;
                if (parked) return;
                Point? home = PointerLease.Current.End();
                if (home.HasValue)
                {
                    try { SetCursorPos(home.Value.X, home.Value.Y); } catch (Exception) { }
                }
            }
        }

        static Point ReadCursorPoint()
        {
            Point point;
            return GetCursorPos(out point) ? point : Point.Empty;
        }

        static PointerLoan BeginPointerLoan(long longestMs)
        {
            return new PointerLoan(longestMs);
        }

        internal static void ArmTakeover(bool on)
        {
            InputHook.Arm(on);
        }

        internal static void StopInputHook()
        {
            InputHook.Stop();
        }

        // Called from the auto loop's guards. A real click/wheel/key during an
        // armed task or a moving pointer loan yields control cleanly.
        internal static void ThrowIfTakenOver(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (PointerLease.Current.TakeoverPending)
                throw new UserTakeoverException(PointerLease.Current.LastTakeoverSource);
        }

        // Used when a run ends normally with the pointer still parked over a
        // hover target. A live task that is stopped mid-flight leaves the loan
        // to ExecuteAuto's finally block instead, avoiding a race with the
        // action that is still unwinding.
        internal static void RestoreBorrowedPointer()
        {
            Point? home = PointerLease.Current.End();
            if (home.HasValue)
            {
                try { SetCursorPos(home.Value.X, home.Value.Y); } catch (Exception) { }
            }
        }
    }
}
