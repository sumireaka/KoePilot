using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    internal enum BlockedRepeatKind
    {
        None,
        FirstIntercept,
        RepeatedIntercept,
        PingPongDetected,
        Exhausted
    }

    internal sealed class BlockedRepeatVerdict
    {
        public BlockedRepeatKind Kind;
        public int ActualClicks;
        public int BlockedRepeats;
        public string Guidance = "";
    }

    internal enum SettleDisabledOutcome
    {
        NotDisabled,
        Reenabled,
        TimedOut,
        Interrupted
    }

    // Ported from macOS Wave 5 (8fee8fd) & v0.6.5 (d49bc4f):
    // - Context-scoped low-risk repeat reuse + protected high-risk/toggle stagnant spots
    // - Ping-pong pair locking & honest per-spot actual/blocked counters
    // - Tri-state EXECUTED/BLOCKED history tags
    // - Conditional wait budget (15 polls / 60s) & screenshot-anchored short-wait ready-wake
    // - 2nd-click toggle repeat warning & 1-shot cooldown-transient exemption
    // - Pre-click busy-control settle loop
    internal sealed class ProgressGuard
    {
        const int MaxStagnantSpots = 6;
        const int MaxPingPongPairs = 12;
        const int MaxToggleSpots = 12;
        const int MaxConsecutiveBlocked = 3;
        internal const int MaxConditionalWaitPolls = 15;
        internal const double MaxConditionalWaitWallSeconds = 60.0;

        sealed class StagnantSpot
        {
            public uint Pid;
            public IntPtr Window;
            public Point Point; // 0..1000 or screen pt (consistent per session)
            public Rectangle HitFrame;
            public bool HasHitFrame;
            public RiskLevel Risk;
            public bool IsHighRiskOrToggle;
            public string Role = "";
            public string Label = "";
            public int RecordedRevision;
            public Point? TriggerPoint;
            public int ActualClicks;
            public int FailedAfterNonClickCount;
        }

        sealed class PingPongPair
        {
            public uint Pid;
            public IntPtr Window;
            public Point TriggerPoint;
            public Point StagnantPoint;
        }

        sealed class ToggleClickSpot
        {
            public uint Pid;
            public IntPtr Window;
            public Point Point;
            public int Count;
            public bool Warned;
        }

        readonly List<StagnantSpot> lowRiskSpots = new List<StagnantSpot>();
        readonly List<StagnantSpot> protectedSpots = new List<StagnantSpot>();
        readonly List<PingPongPair> pingPongPairs = new List<PingPongPair>();
        readonly List<Point> pingPongLocked = new List<Point>();
        readonly List<ToggleClickSpot> toggleSpots = new List<ToggleClickSpot>();

        int interactionRevision;
        Point? lastEffectiveClickPoint;
        bool lastAdvanceWasNonClick;
        Point? lastBlockedPoint;
        int consecutiveBlockedOnSpot;
        int totalActualClicks;
        int totalBlockedRepeats;
        int repeatRescueReflectionsUsed;
        bool lastClickWasCooldownTransient;

        // Conditional wait budget state
        int conditionalWaitPolls;
        DateTime conditionalWaitStartUtc = DateTime.MinValue;
        int conditionalWaitCredits;

        // Same-spot repeat-click anchor (for 0ms first-click busy-control settle gate)
        uint lastClickPid;
        IntPtr lastClickWindow;
        Rectangle lastClickBounds;
        Point lastClickScreenPt;
        int lastClickTick;
        bool hasLastClickAnchor;

        public int InteractionRevision { get { return interactionRevision; } }
        public int ActualClickCount { get { return totalActualClicks; } }
        public int BlockedRepeatCount { get { return totalBlockedRepeats; } }
        public int RepeatRescueReflectionsUsed { get { return repeatRescueReflectionsUsed; } }
        public int ConditionalWaitPolls { get { return conditionalWaitPolls; } }
        public int ConditionalWaitCredits { get { return conditionalWaitCredits; } }
        public bool LastClickWasCooldownTransient { get { return lastClickWasCooldownTransient; } }

        static readonly string[] ProtectedSendPayTerms = {
            "发送", "提交", "发布", "删除", "移除", "清空", "卸载",
            "支付", "付款", "结算", "下单", "确认订单", "转账",
            "send", "submit", "publish", "delete", "remove", "pay", "checkout", "place order", "purchase"
        };

        static readonly string[] ToggleTerms = {
            "播放", "暂停", "静音", "取消静音", "play", "pause", "mute", "unmute", "toggle"
        };

        static readonly string[] RepeatableButtonTerms = {
            "加", "减", "放大", "缩小", "下一页", "上一页", "前进", "后退", "撤销", "重做", "音量",
            "next", "prev", "previous", "undo", "redo", "volume", "zoom", "plus", "minus", "add", "sub", "up", "down", "left", "right"
        };

        static readonly Regex MultiClickGoalRegex = new Regex(
            @"连点|点两次|点两下|点三次|点三下|多点几下|连续点|click\s+twice|double\s+tap|click\s+\d+\s+times",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex CompoundConditionalGoalRegex = new Regex(
            @"(?:如果|要是|假如|当|等到?|一旦|只要|画面出现|屏幕出现|下载完|加载完|完成后).{1,40}(?:就|再|然后|便|立刻|马上|点击|打开|暂停|停止|关闭|按|发|保存|截)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public void Reset()
        {
            lowRiskSpots.Clear();
            protectedSpots.Clear();
            pingPongPairs.Clear();
            pingPongLocked.Clear();
            toggleSpots.Clear();
            interactionRevision = 0;
            lastEffectiveClickPoint = null;
            lastAdvanceWasNonClick = false;
            lastBlockedPoint = null;
            consecutiveBlockedOnSpot = 0;
            totalActualClicks = 0;
            totalBlockedRepeats = 0;
            repeatRescueReflectionsUsed = 0;
            lastClickWasCooldownTransient = false;
            ResetConditionalWait();
            hasLastClickAnchor = false;
        }

        public void ResetForModelEscalation()
        {
            consecutiveBlockedOnSpot = 0;
            lastBlockedPoint = null;
        }

        public void MarkRescueReflectionUsed() { repeatRescueReflectionsUsed++; }

        public bool CanTriggerRescueReflection(BlockedRepeatVerdict verdict)
        {
            if (verdict == null || repeatRescueReflectionsUsed >= 1) return false;
            return verdict.Kind == BlockedRepeatKind.PingPongDetected ||
                (verdict.Kind == BlockedRepeatKind.RepeatedIntercept && verdict.BlockedRepeats == 2);
        }

        internal static bool IsCompoundConditionalGoal(string goal)
        {
            return !String.IsNullOrWhiteSpace(goal) && CompoundConditionalGoalRegex.IsMatch(goal);
        }

        internal static bool IsProtectedOrToggle(RiskLevel risk, string role, string label)
        {
            if (risk == RiskLevel.High) return true;
            string r = (role ?? "").Trim();
            if (String.Equals(r, "CheckBox", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(r, "Switch", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(r, "AXSwitch", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(r, "AXCheckBox", StringComparison.OrdinalIgnoreCase))
                return true;
            string l = (label ?? "").Trim().ToLowerInvariant();
            if (l.Length == 0) return false;
            for (int i = 0; i < ProtectedSendPayTerms.Length; i++)
                if (l.IndexOf(ProtectedSendPayTerms[i], StringComparison.Ordinal) >= 0) return true;
            if (l.Length <= 40)
                for (int i = 0; i < ToggleTerms.Length; i++)
                    if (l.IndexOf(ToggleTerms[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        static bool Near(Point a, Point b, int dist)
        {
            long dx = a.X - b.X, dy = a.Y - b.Y;
            return dx * dx + dy * dy < (long)dist * dist;
        }

        static bool MatchesSpot(StagnantSpot spot, uint pid, IntPtr window, Point pt)
        {
            if (spot.Pid != pid || spot.Window != window) return false;
            if (Near(spot.Point, pt, 15)) return true;
            if (spot.IsHighRiskOrToggle && spot.HasHitFrame && spot.HitFrame.Contains(pt)) return true;
            return false;
        }

        // Record an ineffective click on (pid, window, pt). Returns true if recorded as stagnant,
        // or false if granted a 1-shot cooldown-transient exemption (v0.6.5).
        public bool RecordIneffectiveClick(uint pid, IntPtr window, Point pt, Rectangle? hitFrame,
            RiskLevel risk, string role, string label, bool axTargetDisabled, bool isWindowChrome)
        {
            totalActualClicks++;
            bool protectedSpot = IsProtectedOrToggle(risk, role, label);
            // 1-shot cooldown-transient exemption (v0.6.5): ONLY on non-high-risk, non-protected, non-chrome, UIA-disabled target.
            if (axTargetDisabled && !protectedSpot && risk != RiskLevel.High && !isWindowChrome && !lastClickWasCooldownTransient)
            {
                lastClickWasCooldownTransient = true;
                return false;
            }
            lastClickWasCooldownTransient = false;

            if (protectedSpot)
            {
                var existing = protectedSpots.FirstOrDefault(s => MatchesSpot(s, pid, window, pt));
                if (existing != null) existing.ActualClicks++;
                else
                {
                    protectedSpots.Add(new StagnantSpot {
                        Pid = pid, Window = window, Point = pt,
                        HitFrame = hitFrame.HasValue ? hitFrame.Value : Rectangle.Empty,
                        HasHitFrame = hitFrame.HasValue && !hitFrame.Value.IsEmpty,
                        Risk = risk, IsHighRiskOrToggle = true, Role = role ?? "", Label = label ?? "",
                        RecordedRevision = interactionRevision, ActualClicks = 1
                    });
                }
                return true;
            }

            var low = lowRiskSpots.FirstOrDefault(s => MatchesSpot(s, pid, window, pt));
            if (low != null)
            {
                low.ActualClicks++;
                low.RecordedRevision = interactionRevision;
                if (lastAdvanceWasNonClick) low.FailedAfterNonClickCount++;
                else if (lastEffectiveClickPoint.HasValue)
                {
                    RecordPingPong(pid, window, lastEffectiveClickPoint.Value, pt);
                }
            }
            else
            {
                if (lowRiskSpots.Count >= MaxStagnantSpots)
                {
                    int evict = lowRiskSpots.FindIndex(s => s.RecordedRevision < interactionRevision);
                    lowRiskSpots.RemoveAt(evict >= 0 ? evict : 0);
                }
                lowRiskSpots.Add(new StagnantSpot {
                    Pid = pid, Window = window, Point = pt,
                    HitFrame = hitFrame.HasValue ? hitFrame.Value : Rectangle.Empty,
                    HasHitFrame = hitFrame.HasValue && !hitFrame.Value.IsEmpty,
                    Risk = risk, IsHighRiskOrToggle = false, Role = role ?? "", Label = label ?? "",
                    RecordedRevision = interactionRevision,
                    TriggerPoint = lastEffectiveClickPoint,
                    ActualClicks = 1,
                    FailedAfterNonClickCount = lastAdvanceWasNonClick ? 1 : 0
                });
            }
            return true;
        }

        void RecordPingPong(uint pid, IntPtr window, Point trigger, Point stagnant)
        {
            if (pingPongPairs.Any(p => p.Pid == pid && p.Window == window &&
                Near(p.TriggerPoint, trigger, 24) && Near(p.StagnantPoint, stagnant, 15)))
                return;
            if (pingPongPairs.Count >= MaxPingPongPairs) pingPongPairs.RemoveAt(0);
            pingPongPairs.Add(new PingPongPair { Pid = pid, Window = window, TriggerPoint = trigger, StagnantPoint = stagnant });
        }

        // Advance interaction state revision ONLY on substantive non-passive state changes.
        public void RecordSubstantiveAdvance(string actionKind, uint pid, IntPtr window, Point? clickPoint,
            bool changed, bool passiveBackgroundOrLoading, bool isWindowChrome)
        {
            if (changed && actionKind != "wait") ResetConditionalWait();
            lastClickWasCooldownTransient = false;
            if (!changed || passiveBackgroundOrLoading || isWindowChrome) return;
            if (actionKind == "wait" || actionKind == "move" || actionKind == "scroll") return;

            consecutiveBlockedOnSpot = 0;
            lastBlockedPoint = null;
            if (actionKind == "click" || actionKind == "click_element" || actionKind == "double_click")
            {
                totalActualClicks++;
                if (clickPoint.HasValue)
                {
                    // Effective click must be >= 24px away from all stagnant spots to advance revision.
                    bool nearStagnant = lowRiskSpots.Any(s => s.Pid == pid && s.Window == window && Near(s.Point, clickPoint.Value, 24)) ||
                        protectedSpots.Any(s => s.Pid == pid && s.Window == window && Near(s.Point, clickPoint.Value, 24));
                    if (!nearStagnant)
                    {
                        interactionRevision++;
                        lastEffectiveClickPoint = clickPoint.Value;
                        lastAdvanceWasNonClick = false;
                    }
                }
                return;
            }
            // Non-click effective action (type, key, drag, search, open_app, etc.)
            interactionRevision++;
            lastEffectiveClickPoint = null;
            lastAdvanceWasNonClick = true;
        }

        public BlockedRepeatVerdict CheckAndRecordBlockedRepeat(uint pid, IntPtr window, Point pt,
            RiskLevel risk, string role, string label)
        {
            bool currentlyProtected = IsProtectedOrToggle(risk, role, label);
            StagnantSpot hitProtected = protectedSpots.FirstOrDefault(s => MatchesSpot(s, pid, window, pt));
            if (hitProtected != null)
            {
                return EmitBlocked(pt, hitProtected.ActualClicks, false,
                    "【重复拦截】该高风险/开关控件此前点击未生效，禁止自动重复点击。请核实当前界面状态或换用安全路径。");
            }
            if (pingPongLocked.Any(p => Near(p, pt, 15)))
            {
                return EmitBlocked(pt, 1, true,
                    "【重复拦截 · 乒乓死循环锁定】检测到在两个无效位置之间反复切换点击，已锁定该落点，请改换策略。");
            }
            StagnantSpot hitLow = lowRiskSpots.FirstOrDefault(s => MatchesSpot(s, pid, window, pt));
            if (hitLow == null) return new BlockedRepeatVerdict { Kind = BlockedRepeatKind.None };

            if (currentlyProtected)
                return EmitBlocked(pt, hitLow.ActualClicks, false, "【重复拦截】当前落点对应高风险或开关控件，禁止重复点击。");

            // Non-click oscillation guard
            if (lastAdvanceWasNonClick && hitLow.FailedAfterNonClickCount >= 2)
                return EmitBlocked(pt, hitLow.ActualClicks, false, "【重复拦截】该低风险位置在多次非点击操作后仍无效，请换用其他控件或快捷键。");

            // Same revision -> immediate duplicate
            if (interactionRevision <= hitLow.RecordedRevision)
                return EmitBlocked(pt, hitLow.ActualClicks, false, "【重复拦截】界面状态未推进前禁止重复点击同一无效落点，请校准坐标或改换路径。");

            // Ping-pong check against recorded (trigger, stagnant) pair
            if (lastEffectiveClickPoint.HasValue &&
                pingPongPairs.Any(p => p.Pid == pid && p.Window == window &&
                    Near(p.TriggerPoint, lastEffectiveClickPoint.Value, 24) && Near(p.StagnantPoint, pt, 15)))
            {
                pingPongLocked.Add(pt);
                return EmitBlocked(pt, hitLow.ActualClicks, true, "【重复拦截 · 乒乓死循环】检测到重复的 A→B 往返点击循环，已锁定该落点。");
            }

            // Context genuinely advanced (e.g. 10-region coloring swatch reuse) -> release low-risk spot!
            return new BlockedRepeatVerdict { Kind = BlockedRepeatKind.None };
        }

        BlockedRepeatVerdict EmitBlocked(Point pt, int actualClicks, bool isPingPong, string guidance)
        {
            totalBlockedRepeats++;
            if (lastBlockedPoint.HasValue && Near(lastBlockedPoint.Value, pt, 15))
                consecutiveBlockedOnSpot++;
            else
            {
                lastBlockedPoint = pt;
                consecutiveBlockedOnSpot = 1;
            }
            BlockedRepeatKind kind;
            if (consecutiveBlockedOnSpot >= MaxConsecutiveBlocked) kind = BlockedRepeatKind.Exhausted;
            else if (isPingPong) kind = BlockedRepeatKind.PingPongDetected;
            else if (consecutiveBlockedOnSpot == 1) kind = BlockedRepeatKind.FirstIntercept;
            else kind = BlockedRepeatKind.RepeatedIntercept;
            return new BlockedRepeatVerdict {
                Kind = kind,
                ActualClicks = Math.Max(1, actualClicks),
                BlockedRepeats = consecutiveBlockedOnSpot,
                Guidance = guidance
            };
        }

        // Tri-state execution tags (Wave 5): never conflate blocked proposals with real clicks.
        internal static string FormatExecutedTag(string observation)
        {
            if (observation == "settled" || observation == "typed" || observation == "selected")
                return "[EXECUTED · 已确认生效]";
            if (observation == "limit")
                return "[EXECUTED · 暂时无法确认（画面仍在加载切换）]";
            if (observation == "background")
                return "[EXECUTED · 暂时无法确认（页面他处有变化，未自动判生效，请结合前后图自行核实）]";
            return "[EXECUTED · 未检测到变化（可能是点偏，也可能是目标已处于预期状态）]";
        }

        internal static string FormatBlockedTag(string reason)
        {
            return "[BLOCKED · 未执行] " + (reason ?? "");
        }

        // Conditional wait budget (v0.6.5): up to 15 polls and 60s wall-clock.
        public void ResetConditionalWait()
        {
            conditionalWaitPolls = 0;
            conditionalWaitStartUtc = DateTime.MinValue;
        }

        public string RecordConditionalWaitPoll(DateTime nowUtc)
        {
            if (conditionalWaitStartUtc == DateTime.MinValue) conditionalWaitStartUtc = nowUtc;
            conditionalWaitPolls++;
            if (conditionalWaitCredits < 30) conditionalWaitCredits++;
            double elapsed = Math.Max(0, (nowUtc - conditionalWaitStartUtc).TotalSeconds);
            if (conditionalWaitPolls > MaxConditionalWaitPolls || elapsed > MaxConditionalWaitWallSeconds)
            {
                return "已持续等待观察 " + conditionalWaitPolls + " 次（约 " + (int)Math.Round(elapsed) +
                    " 秒），目标条件仍未出现，已停止等待。";
            }
            return null;
        }

        // 2nd-click toggle repeat warning (v0.6.5): one-shot non-fatal warning on click #2 within 18px.
        public string ToggleRepeatWarningIfNeeded(uint pid, IntPtr window, Point pt, string processName,
            string role, string label, string goal)
        {
            string proc = (processName ?? "").Trim().ToLowerInvariant();
            if (proc.Contains("calc")) return null;
            if (String.Equals(role, "Spinner", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(role, "AXIncrementor", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(role, "AXStepper", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!String.IsNullOrEmpty(goal) && MultiClickGoalRegex.IsMatch(goal)) return null;
            string lbl = (label ?? "").Trim();
            if (lbl.Length == 1 && "0123456789+-*/=←→↑↓<>".IndexOf(lbl[0]) >= 0) return null;
            string lowLbl = lbl.ToLowerInvariant();
            for (int i = 0; i < RepeatableButtonTerms.Length; i++)
                if (lowLbl.IndexOf(RepeatableButtonTerms[i], StringComparison.Ordinal) >= 0) return null;

            var spot = toggleSpots.FirstOrDefault(s => s.Pid == pid && s.Window == window && Near(s.Point, pt, 19));
            if (spot == null)
            {
                if (toggleSpots.Count >= MaxToggleSpots) toggleSpots.RemoveAt(0);
                toggleSpots.Add(new ToggleClickSpot { Pid = pid, Window = window, Point = pt, Count = 1, Warned = false });
                return null;
            }
            spot.Count++;
            if (spot.Count == 2 && !spot.Warned)
            {
                spot.Warned = true;
                return "【状态核对提醒】你刚刚对同一位置 (" + pt.X + "," + pt.Y + ") 连续点击了第 2 次。若它是开关/播放/静音/折叠按钮，请先核对当前画面是否已反向切换，切勿盲目再点。";
            }
            return null;
        }

        // Screenshot-anchored short-wait RTT subtraction (v0.6.5).
        internal static int RemainingShortWaitMs(int requestedMs, int elapsedSinceShotMs, bool changedDuringRtt, int minResidualMs = 80)
        {
            if (changedDuringRtt || requestedMs <= 0) return 0;
            int rem = requestedMs - Math.Max(0, elapsedSinceShotMs);
            if (rem <= 0) return 0;
            return Math.Min(requestedMs, Math.Max(minResidualMs, rem));
        }

        // Local ROI change fraction inside a 37x25 grid window around normalized (normX, normY) (v0.6.5).
        internal static double LocalROIChange(int[] beforeGrid, int[] afterGrid, int normX, int normY, int halfW = 18, int halfH = 12)
        {
            if (beforeGrid == null || afterGrid == null ||
                beforeGrid.Length != Desktop.GridWidth * Desktop.GridHeight ||
                afterGrid.Length != beforeGrid.Length) return 0.0;
            int cx = Math.Max(0, Math.Min(Desktop.GridWidth - 1, (int)Math.Round(normX * (Desktop.GridWidth - 1) / 1000.0)));
            int cy = Math.Max(0, Math.Min(Desktop.GridHeight - 1, (int)Math.Round(normY * (Desktop.GridHeight - 1) / 1000.0)));
            int x0 = Math.Max(0, cx - halfW), x1 = Math.Min(Desktop.GridWidth - 1, cx + halfW);
            int y0 = Math.Max(0, cy - halfH), y1 = Math.Min(Desktop.GridHeight - 1, cy + halfH);
            int total = 0, changed = 0;
            for (int y = y0; y <= y1; y++)
            {
                int rowStart = y * Desktop.GridWidth;
                for (int x = x0; x <= x1; x++)
                {
                    int a = beforeGrid[rowStart + x], b = afterGrid[rowStart + x];
                    int la = (((a >> 16) & 255) * 299 + ((a >> 8) & 255) * 587 + (a & 255) * 114) / 1000;
                    int lb = (((b >> 16) & 255) * 299 + ((b >> 8) & 255) * 587 + (b & 255) * 114) / 1000;
                    if (Math.Abs(la - lb) > 20) changed++;
                    total++;
                }
            }
            return total == 0 ? 0.0 : (double)changed / total;
        }

        // 0ms first-click busy-control settle gate (v0.6.5): <= 24px and strictly < 2500ms.
        public void RecordClickAnchor(uint pid, IntPtr window, Rectangle bounds, Point screenPt, int nowTick)
        {
            lastClickPid = pid;
            lastClickWindow = window;
            lastClickBounds = bounds;
            lastClickScreenPt = screenPt;
            lastClickTick = nowTick;
            hasLastClickAnchor = true;
        }

        public bool SameSpotRepeatClickWithinWindow(uint pid, IntPtr window, Rectangle bounds, Point screenPt, int nowTick,
            int maxDistancePx = 24, int maxWindowMs = 2500)
        {
            if (!hasLastClickAnchor) return false;
            if (pid != lastClickPid || window != lastClickWindow) return false;
            if (Math.Abs(bounds.X - lastClickBounds.X) > 2 || Math.Abs(bounds.Y - lastClickBounds.Y) > 2 ||
                Math.Abs(bounds.Width - lastClickBounds.Width) > 2 || Math.Abs(bounds.Height - lastClickBounds.Height) > 2)
                return false;
            int elapsed = unchecked(nowTick - lastClickTick);
            if (elapsed < 0 || elapsed >= maxWindowMs) return false;
            long dx = screenPt.X - lastClickScreenPt.X, dy = screenPt.Y - lastClickScreenPt.Y;
            return dx * dx + dy * dy <= (long)maxDistancePx * maxDistancePx;
        }

        internal static SettleDisabledOutcome SettleWhileDisabledControl(Func<bool> isDisabled, Func<bool> isInterrupted,
            CancellationToken token, out int waitedMs, int sliceMs = 40, int pollIntervalMs = 80, int maxCapMs = 450)
        {
            waitedMs = 0;
            if (isDisabled == null) return SettleDisabledOutcome.NotDisabled;
            if (isInterrupted != null && isInterrupted()) return SettleDisabledOutcome.Interrupted;
            token.ThrowIfCancellationRequested();
            if (!isDisabled()) return SettleDisabledOutcome.NotDisabled;

            var sw = Stopwatch.StartNew();
            int sincePoll = 0;
            while (sw.ElapsedMilliseconds < maxCapMs)
            {
                int sleep = Math.Min(sliceMs, Math.Max(1, maxCapMs - (int)sw.ElapsedMilliseconds));
                if (token.WaitHandle.WaitOne(sleep)) token.ThrowIfCancellationRequested();
                waitedMs = (int)sw.ElapsedMilliseconds;
                if (isInterrupted != null && isInterrupted()) return SettleDisabledOutcome.Interrupted;
                sincePoll += sleep;
                if (sincePoll >= pollIntervalMs)
                {
                    sincePoll = 0;
                    if (!isDisabled()) return SettleDisabledOutcome.Reenabled;
                }
            }
            waitedMs = (int)sw.ElapsedMilliseconds;
            return isDisabled() ? SettleDisabledOutcome.TimedOut : SettleDisabledOutcome.Reenabled;
        }

        // Lightweight read-only UIA probe for temporarily disabled actionable controls (v0.6.5).
        internal static bool IsDisabledControlAt(Point screenPt, uint expectedPid)
        {
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(screenPt.X, screenPt.Y));
                for (int depth = 0; el != null && depth < 4; depth++)
                {
                    var cur = el.Current;
                    if (cur.ProcessId != expectedPid || cur.IsPassword || cur.IsOffscreen) return false;
                    var ct = cur.ControlType;
                    if (ct == ControlType.Window) return false;
                    if (ct == ControlType.Button || ct == ControlType.MenuItem || ct == ControlType.CheckBox ||
                        ct == ControlType.RadioButton || ct == ControlType.ComboBox || ct == ControlType.Hyperlink ||
                        ct == ControlType.TabItem)
                    {
                        return !cur.IsEnabled;
                    }
                    el = TreeWalker.ControlViewWalker.GetParent(el);
                }
            }
            catch (Exception) { }
            return false;
        }
    }

    // Ported from macOS v0.6.5 SharedKVMemory.swift FastBurstCycleDetector:
    // - Rule 1B: 3-step zero-AX visual sample reversion (catches Play/Pause/Play loops)
    // - Rule 1C: independent runaway ceiling (5 high-risk / 12 monotonic non-high-risk)
    // - Carbon Security Invariant: scrubs all retained visual samples on windowKey change!
    internal sealed class FastBurstCycleDetector
    {
        const int MaxHistory = 8;
        internal const int ProductivePeriod1Ceiling = 5;
        internal const int ProductiveNonHighRiskCeiling = 12;

        sealed class Entry
        {
            public string Signature = "";
            public string WindowKey = "";
            public byte[] VisualSample;
            public bool Progressed;
            public bool IsHighRisk;
        }

        readonly List<Entry> history = new List<Entry>();
        string currentWindowKey = "";
        string consecutiveSig = "";
        string consecutiveWindowKey = "";
        int consecutiveCount;
        bool consecutiveAnyNonProgressed;
        bool consecutiveHighRisk;

        public int RetainedVisualSampleCount
        {
            get { return history.Count(e => e.VisualSample != null); }
        }

        public void Reset()
        {
            history.Clear();
            currentWindowKey = "";
            consecutiveSig = "";
            consecutiveWindowKey = "";
            consecutiveCount = 0;
            consecutiveAnyNonProgressed = false;
            consecutiveHighRisk = false;
        }

        // Returns cycle length (>0) if a loop or runaway repeat is detected, else 0.
        public int Observe(string actionSig, string windowKey, byte[] lumaSample, bool progressed, bool isHighRisk,
            bool privacyBlocked = false)
        {
            string wk = windowKey ?? "";
            if (currentWindowKey.Length > 0 && !String.Equals(currentWindowKey, wk, StringComparison.Ordinal))
            {
                // Carbon Security Invariant: scrub all retained visual samples immediately on window switch!
                for (int i = 0; i < history.Count; i++) history[i].VisualSample = null;
            }
            currentWindowKey = wk;
            byte[] safeSample = privacyBlocked ? null : lumaSample;

            // Independent consecutive-productive counter (decoupled from MaxHistory = 8).
            if (String.Equals(consecutiveSig, actionSig, StringComparison.Ordinal) &&
                String.Equals(consecutiveWindowKey, wk, StringComparison.Ordinal))
            {
                consecutiveCount++;
                if (!progressed) consecutiveAnyNonProgressed = true;
                if (isHighRisk) consecutiveHighRisk = true;
            }
            else
            {
                consecutiveSig = actionSig ?? "";
                consecutiveWindowKey = wk;
                consecutiveCount = 1;
                consecutiveAnyNonProgressed = !progressed;
                consecutiveHighRisk = isHighRisk;
            }

            history.Add(new Entry {
                Signature = actionSig ?? "",
                WindowKey = wk,
                VisualSample = safeSample,
                Progressed = progressed,
                IsHighRisk = isHighRisk
            });
            while (history.Count > MaxHistory) history.RemoveAt(0);

            // Rule 1C: Runaway ceiling (5 for high-risk or any non-progressed; 12 for monotonic non-high-risk).
            int ceiling = (consecutiveHighRisk || consecutiveAnyNonProgressed)
                ? ProductivePeriod1Ceiling
                : ProductiveNonHighRiskCeiling;
            if (consecutiveCount >= ceiling) return 1;

            // Rule 1B: 3-step visual sample reversion (e.g. Play -> Pause -> Play toggle loop).
            if (history.Count >= 3)
            {
                var e1 = history[history.Count - 3];
                var e2 = history[history.Count - 2];
                var e3 = history[history.Count - 1];
                if (e1.WindowKey == e2.WindowKey && e2.WindowKey == e3.WindowKey &&
                    e1.Signature == e3.Signature &&
                    e1.VisualSample != null && e2.VisualSample != null && e3.VisualSample != null)
                {
                    double d13 = LumaChange(e1.VisualSample, e3.VisualSample);
                    double d12 = LumaChange(e1.VisualSample, e2.VisualSample);
                    if (d13 < 0.015 && d12 >= 0.015) return 2;
                }
            }
            return 0;
        }

        internal static double LumaChange(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length == 0 || a.Length != b.Length) return 1.0;
            int changed = 0;
            for (int i = 0; i < a.Length; i++)
                if (Math.Abs(a[i] - b[i]) > 20) changed++;
            return (double)changed / a.Length;
        }
    }
}
