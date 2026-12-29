using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    // Consensus voter for concurrent small-target zoomed second-look verification.
    // Ported from SayHand v0.2.0 src/vision.rs::SecondLook including PR #14 fix (b1a8445):
    // `not_here` / null votes NEVER short-circuit and NEVER count as agreeing with the
    // initial coordinate; majority `not_here` falls back safely to the initial coordinate.
    internal sealed class SecondLookConsensus
    {
        internal const int DefaultAgreeTolerance = 14; // normalized 0..1000 units

        readonly Point initialAt;
        readonly int tolerance;
        readonly List<Point> validVotes = new List<Point>();

        public int MissedCount { get; private set; }
        public bool Agreed { get; private set; }
        public Point? AgreedPoint { get; private set; }
        public int ValidVoteCount { get { return validVotes.Count; } }

        internal SecondLookConsensus(Point initialAt, int agreeTolerance = DefaultAgreeTolerance)
        {
            this.initialAt = initialAt;
            tolerance = Math.Max(1, agreeTolerance);
        }

        bool NearBy(Point a, Point b)
        {
            return Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance;
        }

        // Records one second-look answer. Returns true as soon as two valid looks
        // (either initial + vote, or two zoomed votes) agree within tolerance.
        public bool Take(Point? found)
        {
            if (!found.HasValue)
            {
                MissedCount++;
                return false;
            }
            Point pt = found.Value;
            if (NearBy(pt, initialAt))
            {
                validVotes.Clear();
                validVotes.Add(pt);
                Agreed = true;
                AgreedPoint = pt;
                return true;
            }
            for (int i = 0; i < validVotes.Count; i++)
            {
                if (NearBy(validVotes[i], pt))
                {
                    Point avg = new Point((validVotes[i].X + pt.X) / 2, (validVotes[i].Y + pt.Y) / 2);
                    validVotes.Clear();
                    validVotes.Add(avg);
                    Agreed = true;
                    AgreedPoint = avg;
                    return true;
                }
            }
            validVotes.Add(pt);
            return false;
        }

        // Selects the final full-screen normalized 0..1000 coordinate.
        public Point Pick()
        {
            if (Agreed && AgreedPoint.HasValue) return AgreedPoint.Value;
            if (MissedCount > 0 && MissedCount >= validVotes.Count) return initialAt;
            if (validVotes.Count == 0) return initialAt;
            Point best = validVotes[0];
            int bestDist = Math.Abs(best.X - initialAt.X) + Math.Abs(best.Y - initialAt.Y);
            for (int i = 1; i < validVotes.Count; i++)
            {
                int d = Math.Abs(validVotes[i].X - initialAt.X) + Math.Abs(validVotes[i].Y - initialAt.Y);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = validVotes[i];
                }
            }
            return best;
        }
    }

    internal sealed class SecondLookOutcome
    {
        public Point RefinedPoint;
        public bool Changed;
        public bool Agreed;
        public int ValidVotes;
        public int MissedVotes;
    }

    // Concurrent zoomed target refinement for small/crowded UI controls (SayHand v0.2.0).
    // Fires up to `votes` concurrent zoomed probes and short-circuits immediately when two
    // valid looks reach spatial consensus, canceling any slower probes.
    internal static class SecondLookVoter
    {
        const string RefinePrompt =
            "你是精确定位复核器。图上是屏幕局部放大裁剪图，请只找出目标控件的正中心位置。" +
            "坐标按当前这张局部放大图的 0 到 1000 整数计算（左上角 0,0，右下角 1000,1000）。" +
            "只输出一个 JSON 对象，禁止额外说明：找到时返回 {\"x\":500,\"y\":500}；如果图中确实看不到目标，返回 {\"not_here\":true}。";

        internal static Point? ParseVote(string rawResponse, ZoomView nearView)
        {
            if (String.IsNullOrWhiteSpace(rawResponse)) return null;
            try
            {
                string content = Vision.Content(rawResponse, true);
                var obj = Vision.ReadObject(content);
                object notHereObj;
                if (obj.TryGetValue("not_here", out notHereObj) && notHereObj is bool && (bool)notHereObj)
                    return null;
                int lx, ly;
                if (!TryReadCoord(obj, "x", out lx) || !TryReadCoord(obj, "y", out ly))
                    return null;
                if (lx < 0 || lx > 1000 || ly < 0 || ly > 1000) return null;
                return LookCloser.MapPointBack(lx, ly, nearView);
            }
            catch (Exception) { return null; }
        }

        static bool TryReadCoord(Dictionary<string, object> obj, string key, out int value)
        {
            value = 0;
            object raw;
            if (!obj.TryGetValue(key, out raw) || raw == null) return false;
            if (raw is int) { value = (int)raw; return true; }
            if (raw is double)
            {
                double d = (double)raw;
                if (!Double.IsNaN(d) && !Double.IsInfinity(d)) { value = (int)Math.Round(d); return true; }
            }
            if (raw is decimal) { value = (int)Math.Round((decimal)raw); return true; }
            return false;
        }

        internal static async Task<SecondLookOutcome> RefineSmallTargetAsync(
            string url, string model, string key,
            DesktopFrame frame, AgentAction action, string goal,
            CancellationToken token, int votes = 3, int agreeTolerance = SecondLookConsensus.DefaultAgreeTolerance)
        {
            var initial = new Point(action == null ? 0 : action.X, action == null ? 0 : action.Y);
            var fallback = new SecondLookOutcome { RefinedPoint = initial, Changed = false };
            if (frame == null || frame.Jpeg == null || frame.Jpeg.Length == 0 || action == null ||
                String.IsNullOrWhiteSpace(url) || String.IsNullOrWhiteSpace(model))
                return fallback;

            ZoomView near;
            try { near = LookCloser.NearCrop(frame.Jpeg, frame.Width, frame.Height, action.X, action.Y); }
            catch (Exception) { return fallback; }
            if (near == null || near.Jpeg == null || near.Jpeg.Length == 0) return fallback;

            int count = Math.Max(1, Math.Min(3, votes));
            string targetDesc = !String.IsNullOrWhiteSpace(action.Label)
                ? "目标控件：「" + action.Label + "」（任务：" + Timeline.Redact(goal ?? "", 120) + "）"
                : "任务目标位置：" + Timeline.Redact(goal ?? "", 160);

            var consensus = new SecondLookConsensus(initial, agreeTolerance);
            using (var voteCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                voteCts.CancelAfter(6000);
                var pending = new List<Task<Point?>>(count);
                for (int i = 0; i < count; i++)
                {
                    pending.Add(ProbeOnceAsync(url, model, key, near, targetDesc, voteCts.Token));
                }

                while (pending.Count > 0)
                {
                    Task<Point?> done = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(done);
                    Point? vote = null;
                    try { vote = await done.ConfigureAwait(false); }
                    catch (Exception) { vote = null; }

                    if (consensus.Take(vote))
                    {
                        // Early spatial consensus reached — cancel slower concurrent probes immediately.
                        try { voteCts.Cancel(); } catch (Exception) { }
                        break;
                    }
                }
            }

            Point picked = consensus.Pick();
            return new SecondLookOutcome {
                RefinedPoint = picked,
                Changed = picked.X != initial.X || picked.Y != initial.Y,
                Agreed = consensus.Agreed,
                ValidVotes = consensus.ValidVoteCount,
                MissedVotes = consensus.MissedCount
            };
        }

        static async Task<Point?> ProbeOnceAsync(string url, string model, string key, ZoomView near,
            string targetDesc, CancellationToken token)
        {
            try
            {
                string raw = await Vision.ChatAsync(url, model, key, near.Jpeg, targetDesc, "", RefinePrompt,
                    token, ThinkingLevel.Off, null, null, null, null, 96, CoordinateSpace.Norm1000, null, false).ConfigureAwait(false);
                return ParseVote(raw, near);
            }
            catch (Exception) { return null; }
        }
    }
}
