using System;

namespace KoePilot.Windows
{
    // Per-call scheduling only. Queue reasons, never screenshots. One capture/send
    // at a time; coalesce competing urgent requests to the most recent request.
    internal sealed class LiveFramePacing
    {
        internal const int PollMs = 125, NormalMs = 700, IdleMs = 1500, BurstMs = 250, WebSocketBurstMs = 500;
        long last = 0, burstUntil = -1;
        int duplicates;
        internal int Captures { get; private set; }
        internal int Repeated { get; private set; }
        internal int Coalesced { get; private set; }
        bool busy, started;
        string pending;
        bool pendingForce;

        internal bool Superseded { get { return pending != null; } }
        internal bool TryBegin(long now, string reason, bool force, bool inline, bool websocket,
            out string selected, out bool selectedForce)
        {
            selected = null; selectedForce = false;
            if (reason != "poll")
            {
                // OpenAI's inline image path intentionally does not stream idle
                // images; preserve that protocol and only defer allowed events.
                if (inline && reason != "speech" && reason != "ptt" && reason != "result") return false;
                if (pending != null) ++Coalesced;
                pending = reason;
                pendingForce = force;
                burstUntil = now + 1800;
                duplicates = 0;
            }
            if (busy || (inline && pending == null)) return false;
            int fast = websocket ? WebSocketBurstMs : BurstMs;
            int interval = pending != null || now <= burstUntil ? fast : duplicates >= 3 ? IdleMs : NormalMs;
            if (!started && pending == null && now < NormalMs) return false;
            if (started && now - last < interval) return false;
            selected = pending ?? "poll";
            selectedForce = pending != null && pendingForce;
            pending = null;
            pendingForce = false;
            started = busy = true;
            ++Captures;
            last = now;
            return true;
        }

        internal void Pulse(long now)
        {
            burstUntil = now + 1800;
            duplicates = 0;
        }

        internal void Complete(bool? duplicate)
        {
            if (duplicate == true) ++Repeated;
            if (duplicate.HasValue) duplicates = duplicate.Value ? Math.Min(3, duplicates + 1) : 0;
            busy = false;
        }

        internal void ClearPending()
        {
            pending = null; pendingForce = false;
            duplicates = 0; burstUntil = -1;
        }
    }
}
