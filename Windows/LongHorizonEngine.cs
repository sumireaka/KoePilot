using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // Per automatic run. Model replies can veto an extension, but cannot set
    // its size, grant credit or refund a turn. An explicit resume starts a new run.
    internal sealed class LongHorizonEngine
    {
        internal const int BaseSteps = 26, MaxSteps = 50, Extension = 8;
        const int Window = 8, StallLimit = 6;
        readonly Queue<int[]> screens = new Queue<int[]>();
        readonly Queue<int> gains = new Queue<int>();
        int nextReview = Window, stagnant;
        bool awaiting, effective, confirmed, reviewedStall;

        internal int Used { get; private set; }
        internal int Limit { get; private set; }
        internal int Remaining { get { return Limit - Used; } }
        internal int RecentProgress { get { return gains.Count; } }
        internal bool Stalled { get { return stagnant >= StallLimit; } }
        internal bool RecoveryDue
        {
            get { return !awaiting && !reviewedStall && stagnant >= 3 && !Stalled && Remaining > 0; }
        }
        internal bool ReviewDue
        {
            get
            {
                if (awaiting || Stalled || Used >= MaxSteps) return false;
                if (Remaining == 0) return RecentProgress >= 2 && stagnant <= 2;
                // Fold a review near the edge into the boundary review.
                return Used >= nextReview && Remaining >= ActionBatch.MaxSteps;
            }
        }

        internal LongHorizonEngine() { Limit = BaseSteps; }

        internal void Steered()
        {
            screens.Clear();
            gains.Clear();
            stagnant = 0;
            reviewedStall = awaiting = effective = confirmed = false;
            nextReview = Used + Window;
        }

        internal void BeginTurn()
        {
            if (Remaining <= 0 || awaiting || Stalled)
                throw new InvalidOperationException("当前任务需要先核对进展，已停止执行。");
            Used++;
            awaiting = true;
            effective = confirmed = false;
        }

        internal void Dispatched(string kind, string reaction)
        {
            effective = kind != "wait" && kind != "move" && reaction != "focus" &&
                reaction != "display" && reaction != "limit" && reaction != "unavailable";
            confirmed = (kind == "type" && (reaction == "typed" || reaction == "settled")) ||
                (kind == "key" && reaction == "selected") ||
                (kind == "open_app" && reaction == "opened");
        }

        // Observe exactly once per charged turn, including unsuccessful turns.
        // Ignore passive screen motion, a single dispatch receipt and A/B loops.
        internal void Observe(DesktopFrame current)
        {
            var pixels = current.Samples;
            bool sampled = pixels != null && pixels.Length == Desktop.GridWidth * Desktop.GridHeight;
            if (awaiting)
            {
                bool novel = sampled && screens.Count > 0 && !screens.Any(old => Desktop.Similar(old, pixels, null));
                if (confirmed || effective && novel)
                {
                    gains.Enqueue(Used);
                    reviewedStall = false;
                    stagnant = 0;
                }
                else stagnant++;
                while (gains.Count > 0 && gains.Peek() <= Used - Window) gains.Dequeue();
                awaiting = false;
            }
            if (!sampled) screens.Clear();
            else
            {
                screens.Enqueue(pixels);
                if (screens.Count > Window) screens.Dequeue();
            }
        }

        internal bool Reviewed(string verdict)
        {
            if (RecoveryDue) reviewedStall = true;
            if (!ReviewDue) return false;
            nextReview = Used + Window;
            if (Remaining != 0 || verdict != "progress") return false;
            Limit = Math.Min(MaxSteps, Limit + Extension);
            return true;
        }

        internal static bool NeedsAudit(string goal, LiveTaskCheckpoint task)
        {
            return task.AuditPending || task.Outcomes.Count > 0 || task.TotalStages > 1 ||
                DualBrain.RequiresPlan(goal) ||
                Regex.IsMatch(goal ?? "", @"没(?:有)?(?:完成|成功|做完|生效|打开|保存|执行)|尚未完成|结果不对|上次.{0,10}有误|重新核实|再核对|not (?:done|finished)|didn['’]t work",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
