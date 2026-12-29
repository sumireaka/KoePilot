using System;
using System.Threading;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    internal static class LiveHealthTests
    {
        static void Check(bool ok, string name) { if (!ok) throw new Exception("Live health: " + name); }
        internal static void Run()
        {
            var p = new LiveFramePacing();
            string reason; bool force;
            Check(!p.TryBegin(125, "poll", false, false, false, out reason, out force), "initial poll waits");
            Check(p.TryBegin(350, "connect", true, false, false, out reason, out force) && force, "first explicit frame");
            Check(!p.TryBegin(380, "speech", true, false, false, out reason, out force) &&
                p.Superseded, "busy queues only reason");
            Check(!p.TryBegin(400, "result", true, false, false, out reason, out force), "latest urgent wins");
            p.Complete(null);
            Check(!p.TryBegin(599, "poll", false, false, false, out reason, out force), "burst cadence");
            Check(p.TryBegin(600, "poll", false, false, false, out reason, out force) &&
                reason == "result" && force, "queued urgent dispatch");
            p.Complete(false);
            // After the burst, repeated unchanged observations lower capture frequency.
            for (int i = 0; i < 3; i++)
            {
                Check(p.TryBegin(3000 + i * 700, "poll", false, false, false, out reason, out force), "idle sample " + i);
                p.Complete(true);
            }
            Check(!p.TryBegin(5100, "poll", false, false, false, out reason, out force), "idle slows");
            p.Pulse(5400);
            Check(p.TryBegin(5400, "poll", false, false, false, out reason, out force) &&
                !force, "operation resumes fast capture without forced duplicate upload");
            p.Complete(true);
            Check(!p.TryBegin(5650, "speech", true, false, true, out reason, out force), "WebSocket burst cap");
            Check(p.TryBegin(5900, "poll", false, false, true, out reason, out force) && reason == "speech", "WebSocket pending");
            p.Complete(false);
            p = new LiveFramePacing();
            Check(!p.TryBegin(10000, "poll", false, true, false, out reason, out force) &&
                !p.TryBegin(10000, "connect", true, true, false, out reason, out force), "inline-only no spontaneous frames");
            Check(p.TryBegin(10100, "speech", true, true, false, out reason, out force), "inline speech frame");
            Check(!p.TryBegin(10150, "result", true, true, false, out reason, out force), "inline result queued");
            p.ClearPending(); p.Complete(null);
            Check(!p.TryBegin(11000, "poll", false, true, false, out reason, out force), "pause discards pending image request");

            RealtimeSocketSession.AwaitAudioSend(Task.FromResult(true), CancellationToken.None, 100).GetAwaiter().GetResult();
            var stalled = new TaskCompletionSource<bool>();
            bool timeout = false;
            try { RealtimeSocketSession.AwaitAudioSend(stalled.Task, CancellationToken.None, 10).GetAwaiter().GetResult(); }
            catch (TimeoutException) { timeout = true; }
            Check(timeout, "bounded provider write");
            stalled.TrySetResult(true);
            using (var stop = new CancellationTokenSource())
            {
                stop.Cancel();
                bool cancelled = false;
                try { RealtimeSocketSession.AwaitAudioSend(new TaskCompletionSource<bool>().Task, stop.Token, 100).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled, "hangup cancels blocked write");
            }
            Console.WriteLine("Live health: adaptive capture, bounded latest request, inline guard and audio send deadline passed.");
        }
    }
}
