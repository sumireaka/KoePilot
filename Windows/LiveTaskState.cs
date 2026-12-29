using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal enum LiveTaskPhase
    {
        Running,
        Paused,
        AwaitingUser,
        Blocked,
        Completed,
        Cancelled
    }

    internal sealed class LiveTaskCheckpoint
    {
        public Guid Id;
        public string Goal = "";
        public string Original = "";
        public LiveTaskPhase Phase = LiveTaskPhase.Running;
        public List<string> Receipts = new List<string>();
        public List<string> StageTitles = new List<string>();
        public List<string> StageEvidence = new List<string>();
        public List<string> Outcomes = new List<string>();
        internal GoalStart Brief;
        internal bool NeedsGoalDetail;
        internal List<string> Reviews = new List<string>();
        internal List<string> KnownFacts = new List<string>();
        internal List<string> OpenUnknowns = new List<string>();
        internal List<string> ReasoningTrace = new List<string>();

        internal void RememberReview(PostBurstReflection result)
        {
            if (result == null || result.Failure != null || result.Verdict == "verified") return;
            string observation = Timeline.Redact(result.Context(), 580);
            Reviews.Remove(observation);
            Reviews.Add(observation);
            while (Reviews.Count > 3) Reviews.RemoveAt(0);
        }

        internal string[] AuditItems()
        {
            IEnumerable<string> worker = Outcomes.Count > 0 ? Outcomes :
                TotalStages > 1 ? StageTitles : Enumerable.Empty<string>();
            // Never let a later worker narrow the initial contract. The worker
            // and the independent auditor have separate evidence protocols.
            return Brief == null ? worker.ToArray() :
                Brief.Outcomes.Concat(worker).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        public bool AuditPending;
        public int StepLimit;
        public List<string> Notes = new List<string>();
        public string PlanSummary = "";
        public int StageIndex;
        public int TotalStages;
        public int ReplanCount;
        public int RecoveryCount;
        public string LastObstacle = "";
        public string Remaining = "";
        public string Result = "";
        public int Steps;
        public int EffectCount;
        public int InAppEffectCount;
        public string TargetName = "";
        public DateTime? StoppedAtUtc;

        public bool Resumable
        {
            get { return Phase == LiveTaskPhase.Paused || Phase == LiveTaskPhase.AwaitingUser || Phase == LiveTaskPhase.Blocked; }
        }

        public bool IsExpired(DateTime nowUtc)
        {
            return Phase != LiveTaskPhase.Running && StoppedAtUtc.HasValue &&
                (nowUtc - StoppedAtUtc.Value) > WorkingMemory.SessionIdleTtl;
        }

        string FormatStageBadge()
        {
            if (TotalStages <= 0 && String.IsNullOrEmpty(PlanSummary)) return "";
            string core = !String.IsNullOrEmpty(PlanSummary)
                ? PlanSummary
                : ("阶段 " + Math.Max(1, StageIndex) + "/" + TotalStages);
            if (ReplanCount > 0) core += "，已调整路径 " + ReplanCount + " 次";
            return "（" + core + "）";
        }

        public string ResumeContext()
        {
            var parts = new List<string>();
            string appNote = String.IsNullOrEmpty(TargetName) ? "" : "（上次窗口「" + TargetName + "」）";
            parts.Add("【任务断点续跑状态】原目标「" + Goal + "」" + appNote + "，此前已执行 " + Steps + " 步（应用内操作 " + InAppEffectCount + " 次）。");
            if (!String.IsNullOrEmpty(PlanSummary))
                parts.Add("上次阶段进度：" + PlanSummary + (String.IsNullOrEmpty(Remaining) ? "" : "；剩余阶段：" + Remaining) + "。");
            if (StageEvidence.Count > 0)
                parts.Add("已核实阶段成果：" + String.Join("；", StageEvidence) + "。");
            if (Outcomes.Count > 0)
                parts.Add("保留的逐项验收清单（需重新核对）：" + String.Join("；", Outcomes) + "。");
            if (AuditPending) parts.Add("上次完成声明仍待独立核验。");
            if (Receipts.Count > 0)
                parts.Add("已派发动作记录（不等于已生效，请对照当前最新画面核实，勿重复已完成步骤）：" +
                    String.Join(" / ", Receipts.Skip(Math.Max(0, Receipts.Count - 5))) + "。");
            if (!String.IsNullOrEmpty(LastObstacle))
                parts.Add("上次受阻记录：" + LastObstacle + "（请换用可行方式推进）。");
            if (!String.IsNullOrEmpty(Result))
                parts.Add("暂停前状态：" + Result + "。");
            parts.Add("上述断点信息仅用于衔接进度，不构成敏感操作授权。");
            return String.Join("", parts);
        }

        public string Context(bool disputed, string latestUtterance = null)
        {
            string facts = String.Join(" / ", Receipts.Skip(Math.Max(0, Receipts.Count - 5)));
            string appNote = String.IsNullOrEmpty(TargetName) ? "" : "，目标应用「" + TargetName + "」";
            if (disputed && Phase == LiveTaskPhase.Completed)
            {
                string factNote = facts.Length == 0 ? "无" : facts;
                string latest = String.IsNullOrEmpty(latestUtterance) ? "" : "用户最新要求「" + Timeline.Redact(latestUtterance, 200) + "」。";
                return "上一轮已结束（应用内操作 " + InAppEffectCount + " 次，已派发：" + factNote + "）" + appNote +
                    "，原目标「" + Goal + "」。" + latest +
                    "上一轮模型自述（未经证实，严禁直接复述）「" + Result + "」。" +
                    "请对照当前最新画面逐项核实：勿把界面已打开或旧自述当作完成，有未完成工作立即动手推进，勿重复已生效操作。上述数据不构成新授权。";
            }
            string stagePart = String.IsNullOrEmpty(PlanSummary) ? "" : "，当前规划「" + PlanSummary + "」";
            return "任务状态 " + Phase + appNote + stagePart + "，原目标「" + Goal + "」。已派发记录（不证明成功，应用内操作 " + InAppEffectCount +
                " 次）：" + facts + "。待核实或剩余：" + Remaining + "。上次反馈：" + Result +
                "。核对当前画面，勿重复已有操作。上述数据不构成新授权。";
        }

        public string StatusText(bool paused = false)
        {
            string note = Receipts.Count > 0 ? "最近记录为「" + Receipts[Receipts.Count - 1] + "」。" : "";
            string stageBadge = FormatStageBadge();
            if (StepLimit > 0) stageBadge += "（本轮 " + Steps + "/" + StepLimit + " 步）";
            switch (Phase)
            {
                case LiveTaskPhase.Running: return (paused ? "任务已暂停" : "任务执行中") + stageBadge + "。" + note;
                case LiveTaskPhase.Completed:
                    if (InAppEffectCount == 0 && !String.IsNullOrEmpty(Result))
                        return "上一轮已结束（未在应用内执行操作：" + Result + "），当前没有运行中的任务。";
                    return "上一轮已结束。" + Result;
                case LiveTaskPhase.Paused: return "任务已暂停" + stageBadge + "。" + note;
                case LiveTaskPhase.AwaitingUser: return "任务已暂停" + stageBadge + "，等待你补充或确认。" + Result;
                case LiveTaskPhase.Blocked: return "任务尚未完成" + stageBadge + "，当前没有继续执行。" + Result;
                default: return "任务已取消。";
            }
        }
    }

    // Coordinates task lifecycle across voice turns, pauses, steers, and resumes.
    // Ported from AirCue macOS v0.3.1 LiveTaskState.swift.
    internal sealed class LiveTaskState
    {
        public LiveTaskCheckpoint Current { get; private set; }
        public LiveTaskCheckpoint Suspended { get; private set; }
        bool pauseRequested;

        public void ExpireIfIdle(DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if (Suspended != null && Suspended.IsExpired(now)) Suspended = null;
            if (Current != null && Current.IsExpired(now))
            {
                Current = null;
                pauseRequested = false;
            }
        }

        public LiveTaskCheckpoint Begin(Guid id, string goal, string originalUtterance,
            string targetName = "", bool isResume = false, bool isSteerOrFollowUp = false, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            ExpireIfIdle(now);
            pauseRequested = false;
            LiveTaskCheckpoint resumeFrom = isResume ? GetResumeTarget(now) : (isSteerOrFollowUp ? Current : null);
            if (!isResume && !isSteerOrFollowUp && Current != null && Current.Resumable)
            {
                if (Current.Phase == LiveTaskPhase.Paused || Current.Phase == LiveTaskPhase.AwaitingUser ||
                    Suspended == null || Suspended.Phase == LiveTaskPhase.Blocked)
                    Suspended = Current;
            }
            if (resumeFrom != null && Suspended != null && resumeFrom.Id == Suspended.Id)
                Suspended = null;

            bool carryEffects = resumeFrom != null && resumeFrom.Phase != LiveTaskPhase.Completed;
            Current = new LiveTaskCheckpoint {
                Id = id,
                Goal = isResume && resumeFrom != null ? resumeFrom.Goal : Timeline.Redact(goal, 600),
                Original = resumeFrom != null
                    ? (isResume ? resumeFrom.Original : Timeline.Redact(resumeFrom.Original + " -> " + originalUtterance, 1200))
                    : Timeline.Redact(originalUtterance, 1000),
                Phase = LiveTaskPhase.Running,
                Receipts = resumeFrom != null ? new List<string>(resumeFrom.Receipts) : new List<string>(),
                StageTitles = isResume && resumeFrom != null ? new List<string>(resumeFrom.StageTitles) : new List<string>(),
                StageEvidence = carryEffects ? new List<string>(resumeFrom.StageEvidence) : new List<string>(),
                Outcomes = isResume && carryEffects ? new List<string>(resumeFrom.Outcomes) : new List<string>(),
                Brief = isResume && carryEffects ? resumeFrom.Brief : null,
                Reviews = isResume && carryEffects ? new List<string>(resumeFrom.Reviews) : new List<string>(),
                KnownFacts = carryEffects ? new List<string>(resumeFrom.KnownFacts) : new List<string>(),
                OpenUnknowns = isResume && carryEffects ? new List<string>(resumeFrom.OpenUnknowns) : new List<string>(),
                ReasoningTrace = isResume && carryEffects ? new List<string>(resumeFrom.ReasoningTrace) : new List<string>(),
                AuditPending = isResume && carryEffects && resumeFrom.AuditPending,
                Notes = carryEffects ? new List<string>(resumeFrom.Notes) : new List<string>(),
                PlanSummary = isResume && resumeFrom != null ? resumeFrom.PlanSummary : "",
                StageIndex = isResume && resumeFrom != null ? resumeFrom.StageIndex : 0,
                TotalStages = isResume && resumeFrom != null ? resumeFrom.TotalStages : 0,
                ReplanCount = isResume && resumeFrom != null ? resumeFrom.ReplanCount : 0,
                RecoveryCount = carryEffects ? resumeFrom.RecoveryCount : 0,
                LastObstacle = carryEffects ? resumeFrom.LastObstacle : "",
                Remaining = resumeFrom != null ? resumeFrom.Remaining : "",
                Result = carryEffects ? resumeFrom.Result : "",
                Steps = carryEffects ? resumeFrom.Steps : 0,
                EffectCount = carryEffects ? resumeFrom.EffectCount : 0,
                InAppEffectCount = carryEffects ? resumeFrom.InAppEffectCount : 0,
                TargetName = !String.IsNullOrEmpty(targetName) ? targetName : (resumeFrom != null ? resumeFrom.TargetName : "")
            };
            return Current;
        }

        public void UpdateTarget(Guid owner, string targetName)
        {
            if (Current == null || Current.Id != owner || Current.Phase != LiveTaskPhase.Running) return;
            if (!String.IsNullOrWhiteSpace(targetName))
                Current.TargetName = Timeline.Redact(targetName.Trim(), 120);
        }

        public void SyncBrain(Guid owner, DualBrain brain)
        {
            if (Current == null || Current.Id != owner || Current.Phase != LiveTaskPhase.Running || brain == null) return;
            Current.PlanSummary = brain.PlanSummary ?? "";
            Current.StageIndex = brain.CurrentStageIndex;
            Current.TotalStages = brain.TotalStages;
            Current.ReplanCount = brain.ReplanCount;
            Current.StageTitles = brain.StageTitles();
            Current.StageEvidence = new List<string>(brain.StageReceipts);
            Current.KnownFacts = new List<string>(brain.KnownFacts);
            Current.OpenUnknowns = new List<string>(brain.OpenUnknowns);
            Current.ReasoningTrace = new List<string>(brain.ReasoningTrace);
            if (Current.TotalStages > 0 && Current.StageIndex >= 1 && Current.StageIndex <= Current.StageTitles.Count)
            {
                var rest = Current.StageTitles.Skip(Current.StageIndex - 1).ToArray();
                Current.Remaining = String.Join(" → ", rest);
            }
        }

        public void RecordNote(Guid owner, string note)
        {
            if (Current == null || Current.Id != owner || Current.Phase != LiveTaskPhase.Running) return;
            string clean = Timeline.Redact((note ?? "").Trim(), 240);
            if (clean.Length == 0) return;
            Current.Notes.RemoveAll(n => String.Equals(n, clean, StringComparison.OrdinalIgnoreCase));
            Current.Notes.Add(clean);
            while (Current.Notes.Count > 6) Current.Notes.RemoveAt(0);
        }

        public void RecordObstacle(Guid owner, string obstacle)
        {
            if (Current == null || Current.Id != owner || Current.Phase != LiveTaskPhase.Running) return;
            string clean = Timeline.Redact((obstacle ?? "").Trim(), 200);
            if (clean.Length == 0) return;
            Current.RecoveryCount++;
            Current.LastObstacle = clean;
        }

        public void Steer(Guid owner, string nextGoal)
        {
            if (Current == null || Current.Id != owner || Current.Phase != LiveTaskPhase.Running) return;
            string clean = Timeline.Redact((nextGoal ?? "").Trim(), 600);
            if (clean.Length == 0) return;
            Current.Goal = clean;
            Current.Original = Timeline.Redact(Current.Original + " -> " + clean, 1200);
            Current.PlanSummary = "";
            Current.StageTitles.Clear();
            Current.Outcomes.Clear();
            Current.Brief = null;
            Current.Reviews.Clear();
            Current.KnownFacts.Clear();
            Current.OpenUnknowns.Clear();
            Current.ReasoningTrace.Clear();
            Current.AuditPending = false;
            Current.StageIndex = 0;
            Current.TotalStages = 0;
            Current.Remaining = "";
        }

        public void RecordDispatched(Guid owner, AgentAction action, string observed, int step)
        {
            if (Current == null || Current.Id != owner || Current.Phase != LiveTaskPhase.Running) return;
            if (action == null || !Policy.Active(action)) return;
            string note = Timeline.Redact(Policy.Describe(action) + " · " + observed, 144);
            Current.Receipts.Add(note);
            while (Current.Receipts.Count > 8) Current.Receipts.RemoveAt(0);
            Current.Steps = step;
            if (action.Kind == "wait" || action.Kind == "move") return;
            Current.EffectCount++;
            if (action.Kind != "open_app" && action.Kind != "open_url" && action.Kind != "wait")
                Current.InAppEffectCount++;
            Current.LastObstacle = "";
        }

        public void RequestPause(bool paused = true)
        {
            pauseRequested = paused && Current != null && Current.Phase == LiveTaskPhase.Running;
        }

        public void Finish(Guid owner, RunOutcomeState state, string result, int steps, DateTime? nowUtc = null)
        {
            if (Current == null || Current.Id != owner || Current.Phase != LiveTaskPhase.Running) return;
            switch (state)
            {
                case RunOutcomeState.Completed: Current.Phase = LiveTaskPhase.Completed; break;
                case RunOutcomeState.Stopped: Current.Phase = pauseRequested ? LiveTaskPhase.Paused : LiveTaskPhase.Cancelled; break;
                case RunOutcomeState.Failed: Current.Phase = LiveTaskPhase.Blocked; break;
                case RunOutcomeState.Question: Current.Phase = LiveTaskPhase.AwaitingUser; break;
                default: return;
            }
            Current.Steps = steps;
            Current.StoppedAtUtc = nowUtc ?? DateTime.UtcNow;
            Current.Result = Timeline.Redact(result, 1200);
            if (Current.Phase == LiveTaskPhase.Completed) Current.Remaining = "";
            if (Suspended != null && Suspended.Id == Current.Id) Suspended = null;
            pauseRequested = false;
        }

        public void Cancel()
        {
            if (Current != null && Current.Resumable) Current.Phase = LiveTaskPhase.Cancelled;
            Suspended = null;
            pauseRequested = false;
        }

        public LiveTaskCheckpoint GetResumeTarget(DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if (Current != null && Current.Phase == LiveTaskPhase.Running) return null;
            if (Current != null && Current.Resumable && !Current.IsExpired(now)) return Current;
            if (Suspended != null && Suspended.Resumable && !Suspended.IsExpired(now)) return Suspended;
            return null;
        }

        public string StatusSummary(int queuedCount)
        {
            string queueNote = queuedCount > 0 ? "另有 " + queuedCount + " 项任务在排队。" : "";
            if (Current != null && Current.Phase == LiveTaskPhase.Paused)
                return Current.StatusText() + queueNote;
            if ((Current == null || Current.Phase != LiveTaskPhase.Running) && Suspended != null &&
                (Suspended.Phase == LiveTaskPhase.Paused || Suspended.Phase == LiveTaskPhase.AwaitingUser))
            {
                if (Current != null && Current.Phase != LiveTaskPhase.Cancelled)
                    return Current.StatusText() + "另有已暂停任务「" + Suspended.Goal + "」。" + queueNote;
                return Suspended.StatusText() + queueNote;
            }
            if (queuedCount > 0 && (Current == null || Current.Phase != LiveTaskPhase.Running))
                return "有 " + queuedCount + " 项任务在排队，尚未开始执行。";
            return Current != null ? Current.StatusText(pauseRequested) : "当前没有运行中的任务。";
        }
    }

    internal enum CompletionVerdictKind { Accept, Reconsider, Unresolved }

    internal sealed class CompletionVerdict
    {
        public CompletionVerdictKind Kind;
        public string Guidance = "";
    }

    // Prevents premature `done` claims when remaining work exists or post-action visual evidence is inconclusive.
    // Ported from AirCue macOS v0.3.1 CompletionTracker.
    internal sealed class CompletionTracker
    {
        public int Effects { get; private set; }
        public int InAppEffects { get; private set; }
        bool lastScreenChanged;
        bool hasObservation;
        bool sawFollowUpFrame;
        bool requiresProof;
        int stalledReports;
        readonly GoalChecklist checklist = new GoalChecklist();

        internal IList<string> Outcomes { get { return checklist.Outcomes; } }

        public void Reset(IEnumerable<string> restored = null)
        {
            Effects = 0;
            InAppEffects = 0;
            lastScreenChanged = false;
            hasObservation = false;
            sawFollowUpFrame = false;
            requiresProof = false;
            stalledReports = 0;
            checklist.Reset(restored);
        }

        public void Reobserved()
        {
            sawFollowUpFrame = true;
        }

        public void Observed(AgentAction action, bool screenChanged)
        {
            if (action == null || !Policy.Active(action)) return;
            if (action.Kind == "wait" || action.Kind == "move") return;
            Effects++;
            if (action.Kind != "open_app" && action.Kind != "open_url")
                InAppEffects++;
            lastScreenChanged = screenChanged;
            hasObservation = true;
            sawFollowUpFrame = false;
        }

        public CompletionVerdict Assess(AgentAction action, bool wholeGoal)
        {
            return Assess(action, wholeGoal, false);
        }

        public CompletionVerdict Assess(AgentAction action, bool wholeGoal, bool requireZeroEffectProof)
        {
            string pending = (action.Remaining ?? "").Trim();
            string proof = (action.Evidence ?? "").Trim();
            string comp = (action.Completion ?? "").Trim().ToLowerInvariant();
            if (action.Kind == "done")
            {
                string checklistGuidance = checklist.Check(action);
                if (checklistGuidance != null)
                {
                    requiresProof = true;
                    stalledReports++;
                    if (stalledReports > 2)
                        return new CompletionVerdict { Kind = CompletionVerdictKind.Unresolved };
                    return new CompletionVerdict {
                        Kind = CompletionVerdictKind.Reconsider,
                        Guidance = checklistGuidance
                    };
                }
            }
            bool checklistVerified = checklist.HasOutcomes;
            proof = (action.Evidence ?? "").Trim();
            bool incomplete = pending.Length > 0 || comp == "progress" || comp == "replan" || comp == "unverified";
            bool explicitProof = (comp == "verified" && proof.Length > 0) ||
                (checklistVerified && (comp.Length == 0 || comp == "verified") && proof.Length > 0);

            if (requireZeroEffectProof && Effects == 0 && !explicitProof && stalledReports == 0)
            {
                requiresProof = true;
                stalledReports++;
                return new CompletionVerdict {
                    Kind = CompletionVerdictKind.Reconsider,
                    Guidance = "本轮尚未执行任何动作！历史记录中曾打开过不代表当前仍处于打开状态（可能已被关闭或收起）。请严格对照当前最新截图：若目标界面/窗口/结果并未真正显示在当前画面上，请立即执行点击或打开操作；只有当前截图中清晰可见目标界面确已存在时，才返回 done 并填写 completion=\"verified\" 与具体可见 evidence。"
                };
            }

            bool requireClaim = requiresProof || comp.Length > 0 || (wholeGoal && hasObservation);
            bool inconclusive = hasObservation && !lastScreenChanged;
            bool needsSettleFrame = (wholeGoal || requiresProof) && inconclusive && !sawFollowUpFrame;

            if (!incomplete && (!requireClaim || explicitProof) && !needsSettleFrame)
                return new CompletionVerdict { Kind = CompletionVerdictKind.Accept };

            requiresProof = true;
            stalledReports++;
            if (stalledReports > 2)
                return new CompletionVerdict { Kind = CompletionVerdictKind.Unresolved };

            string reason = incomplete ? "仍有未完成事项" : "证据不足以确认整体目标";
            return new CompletionVerdict {
                Kind = CompletionVerdictKind.Reconsider,
                Guidance = reason + "。核对最新画面与原目标：若上一步点击已打开目标面板/菜单，请勿重复点击同一开关按钮以免将其关回！能推进下一步就直接执行；确已全部完成才返回 done，并填写 completion=\"verified\" 及具体可见 evidence；缺少必要决定用 ask。"
            };
        }
    }

    internal enum LiveDecisionKind
    {
        LocateClick,
        PerformAction,
        DelegateTask,
        SteerTask,
        ResumeTask,
        PauseTask,
        CancelTask,
        ReportStatus,
        AnswerUser,
        AskUser,
        FinishTask,
        ObserveAgain,
        IgnoreAmbient
    }

    internal sealed class LiveToolCall
    {
        public string CallId = "";
        public string Name = "";
        public LiveDecisionKind Kind;
        public string Text = "";
        public string Relation = "";
        public string Strategy = "";
        public string Scope = "";
        public string Site = "";
        public string Query = "";
        public string Evidence = "";
        public string Remaining = "";
        public int X, Y;
        public AgentAction Operation;

        public bool IsDirect { get { return Kind == LiveDecisionKind.LocateClick || Kind == LiveDecisionKind.PerformAction; } }
        public bool CanAcceptJob
        {
            get
            {
                return !String.IsNullOrEmpty(CallId) &&
                    (Kind == LiveDecisionKind.DelegateTask || Kind == LiveDecisionKind.SteerTask || Kind == LiveDecisionKind.ResumeTask);
            }
        }
    }

    // Native Live Realtime function-calling tool definitions & strict decoder.
    // Ported from AirCue macOS v0.3.1 LiveDelegation.swift + LiveOperation.swift.
    internal static class LiveDelegation
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 256 * 1024, RecursionLimit = 16 };

        public static object[] BuildTools(bool guideOnly)
        {
            return BuildTools(guideOnly, true);
        }

        public static object[] BuildTools(bool guideOnly, bool allowScreen)
        {
            var tools = new List<object>();
            if (!guideOnly)
            {
                if (allowScreen)
                {
                    tools.Add(FunctionTool("locate_click", "适合当前画面上明确、低风险、可直接推进的单击。只给这一步的目标与中心坐标。",
                        new Dictionary<string, object> {
                            { "target", StrProp("当前画面上的控件文字或图标含义") },
                            { "x", IntProp(0, 1000, "整屏左至右 0 到 1000") },
                            { "y", IntProp(0, 1000, "整屏上至下 0 到 1000") }
                        }, new[] { "x", "y", "target" }));
                }

                string[] opKinds = allowScreen
                    ? new[] { "scroll", "drag", "key", "type", "search", "open_app", "open_url", "close" }
                    : new[] { "open_app", "open_url", "search", "scroll", "close" };
                string opDesc = allowScreen
                    ? "提议一个明确的单步桌面动作（scroll/drag/key/type/search/open_app/open_url/close）。在抖音/B站/网页内搜索时必须给 scope=page 及页面搜索框的 x,y 坐标，或改用 delegate_task。"
                    : "仅限无需看屏的单步动作（打开应用 open_app、打开网址 open_url、无指定网站的普通全网搜索 search[scope=web/navigate]、滚动 scroll、关闭标签/窗口/应用 close）。凡涉及在抖音/B站/网页内部或指定搜索框搜索、点击、输入或连续多步操作，必须调用 delegate_task，禁止用本工具！";
                var opProps = allowScreen
                    ? new Dictionary<string, object> {
                        { "goal", StrProp("用户的完整目标和限制") },
                        { "kind", EnumProp(opKinds, "动作类型") },
                        { "x", IntProp(0, 1000, "起点或滚轮 x") },
                        { "y", IntProp(0, 1000, "起点或滚轮 y") },
                        { "x2", IntProp(0, 1000, "拖动终点 x2") },
                        { "y2", IntProp(0, 1000, "拖动终点 y2") },
                        { "delta", IntProp(-5, 5, "滚动格数，正值向上、负值向下") },
                        { "key", StrProp("允许的快捷键，如 enter、ctrl+f、ctrl+l，禁止 alt+f4/win+r") },
                        { "text", StrProp("输入文本、应用名、网址或搜索词") },
                        { "scope", EnumProp(new[] { "app", "page", "web", "navigate" }, "search 范围") },
                        { "site", StrProp("仅 page 搜索可选站点") },
                        { "close_target", EnumProp(new[] { "tab", "window", "app" }, "close 目标类型") }
                    }
                    : new Dictionary<string, object> {
                        { "goal", StrProp("用户的完整目标和限制") },
                        { "kind", EnumProp(opKinds, "动作类型") },
                        { "delta", IntProp(-5, 5, "仅 scroll 使用：滚动格数，正值向上、负值向下") },
                        { "text", StrProp("应用名、https:// 网址、或搜索关键词") },
                        { "scope", EnumProp(new[] { "web", "navigate" }, "仅 search 使用：web=全网搜索，navigate=访问网址") },
                        { "close_target", EnumProp(new[] { "tab", "window", "app" }, "仅 close 使用：tab=关标签页，window=关窗口，app=退出应用") }
                    };
                tools.Add(FunctionTool("perform_action", opDesc, opProps, new[] { "goal", "kind" }));
            }

            tools.Add(FunctionTool("delegate_task", guideOnly ? "把需要引导的目标交给后台标注。" : "将需要看屏点击、输入文字、搜索、打开应用后再操作或多阶段完成的完整目标交给后台视觉执行器。",
                TaskProps(), new[] { "goal", "relation", "strategy" }));
            tools.Add(FunctionTool("steer_task", "后台任务仍在执行中，用户中途改口、纠偏或替换目标时立即更新。",
                TaskProps(), new[] { "goal", "relation", "strategy" }));
            tools.Add(FunctionTool("resume_task", "用户明确要求继续先前暂停或未完成的工作。", new Dictionary<string, object>(), new string[0]));
            tools.Add(FunctionTool("pause_task", "暂时暂停当前任务并保留进度，交还键鼠控制权。", new Dictionary<string, object>(), new string[0]));
            tools.Add(FunctionTool("cancel_task", "用户要求彻底停止当前任务，保持聆听。", new Dictionary<string, object>(), new string[0]));
            tools.Add(FunctionTool("report_status", "用户问任务进度、是否卡住或当前在做什么时由本机据实汇报。", new Dictionary<string, object>(), new string[0]));
            tools.Add(FunctionTool("answer_user", "直接口头答复纯问答或闲聊，不执行桌面操作。",
                new Dictionary<string, object> { { "text", StrProp("给用户的简短回答") } }, new[] { "text" }));
            tools.Add(FunctionTool("ask_user", "听不清、指代不明或涉及敏感确认时向用户提一个简短问题。",
                new Dictionary<string, object> { { "text", StrProp("需要用户确认的问题") } }, new[] { "text" }));
            tools.Add(FunctionTool("ignore_ambient", "检测到背景杂音、环境对话或非对助手说话时静默忽略，不回复也不打断当前任务。",
                new Dictionary<string, object> { { "reason", StrProp("可选忽略原因") } }, new string[0]));
            return tools.ToArray();
        }

        static Dictionary<string, object> TaskProps()
        {
            return new Dictionary<string, object> {
                { "goal", StrProp("用户要求达成的完整目标与约束") },
                { "strategy", EnumProp(new[] { "direct", "parallel" }, "明确单步用 direct，复杂多步用 parallel") },
                { "relation", EnumProp(new[] { "new", "correct", "followUp", "takeover" }, "与上一任务的关系") },
                { "scope", EnumProp(new[] { "app", "page", "web", "navigate" }, "可选搜索范围") },
                { "site", StrProp("可选站内搜索网站名") },
                { "query", StrProp("可选检索词或网址") }
            };
        }

        static Dictionary<string, object> FunctionTool(string name, string desc, Dictionary<string, object> props, string[] required)
        {
            return new Dictionary<string, object> {
                { "type", "function" },
                { "name", name },
                { "description", desc },
                { "parameters", new Dictionary<string, object> {
                    { "type", "object" },
                    { "properties", props },
                    { "required", required },
                    { "additionalProperties", false }
                } }
            };
        }

        static Dictionary<string, object> StrProp(string desc)
        {
            return new Dictionary<string, object> { { "type", "string" }, { "description", desc } };
        }

        static Dictionary<string, object> EnumProp(string[] values, string desc)
        {
            return new Dictionary<string, object> { { "type", "string" }, { "enum", values }, { "description", desc } };
        }

        static Dictionary<string, object> IntProp(int min, int max, string desc)
        {
            return new Dictionary<string, object> { { "type", "integer" }, { "minimum", min }, { "maximum", max }, { "description", desc } };
        }

        public static LiveToolCall DecodeToolCall(string callId, string name, string rawArgs)
        {
            string fn = (name ?? "").Trim().ToLowerInvariant();
            Dictionary<string, object> obj = null;
            if (!String.IsNullOrWhiteSpace(rawArgs))
            {
                try { obj = Json.DeserializeObject(rawArgs) as Dictionary<string, object>; }
                catch (Exception) { return null; }
            }
            if (obj == null) obj = new Dictionary<string, object>();

            var call = new LiveToolCall { CallId = callId ?? "", Name = fn };
            switch (fn)
            {
                case "resume_task": call.Kind = LiveDecisionKind.ResumeTask; return call;
                case "pause_task": call.Kind = LiveDecisionKind.PauseTask; return call;
                case "cancel_task": call.Kind = LiveDecisionKind.CancelTask; return call;
                case "report_status": call.Kind = LiveDecisionKind.ReportStatus; return call;
                case "observe_again": call.Kind = LiveDecisionKind.ObserveAgain; return call;
                case "ignore_ambient":
                    call.Kind = LiveDecisionKind.IgnoreAmbient;
                    call.Text = Timeline.Redact(GetStr(obj, "reason"), 200);
                    return call;
                case "answer_user":
                case "ask_user":
                {
                    string txt = GetStr(obj, "text");
                    if (txt.Length == 0) txt = GetStr(obj, "reply");
                    if (txt.Length == 0 || txt.Length > 600) return null;
                    call.Kind = fn == "answer_user" ? LiveDecisionKind.AnswerUser : LiveDecisionKind.AskUser;
                    call.Text = Timeline.Redact(txt, 600);
                    return call;
                }
                case "finish_task":
                {
                    string txt = GetStr(obj, "text");
                    if (txt.Length == 0 || txt.Length > 600) return null;
                    call.Kind = LiveDecisionKind.FinishTask;
                    call.Text = Timeline.Redact(txt, 600);
                    call.Evidence = Timeline.Redact(GetStr(obj, "evidence"), 400);
                    call.Remaining = Timeline.Redact(GetStr(obj, "remaining"), 400);
                    return call;
                }
                case "delegate_task":
                case "steer_task":
                {
                    string goal = GetStr(obj, "goal");
                    if (goal.Length == 0 || goal.Length > 1200) return null;
                    call.Kind = fn == "delegate_task" ? LiveDecisionKind.DelegateTask : LiveDecisionKind.SteerTask;
                    call.Text = Timeline.Redact(goal, 1200);
                    call.Relation = GetStr(obj, "relation");
                    call.Strategy = GetStr(obj, "strategy");
                    call.Scope = GetStr(obj, "scope").ToLowerInvariant();
                    call.Site = Timeline.Redact(GetStr(obj, "site"), 100);
                    call.Query = Timeline.Redact(GetStr(obj, "query"), 200);
                    return call;
                }
                case "locate_click":
                {
                    int x, y;
                    string target = GetStr(obj, "target");
                    if (target.Length == 0 || target.Length > 120 ||
                        !TryGetInt(obj, "x", out x) || !TryGetInt(obj, "y", out y) ||
                        x < 0 || x > 1000 || y < 0 || y > 1000) return null;
                    call.Kind = LiveDecisionKind.LocateClick;
                    call.Text = Timeline.Redact(target, 120);
                    call.X = x; call.Y = y;
                    call.Operation = new AgentAction { Kind = "click", X = x, Y = y, Label = call.Text };
                    return call;
                }
                case "perform_action":
                {
                    string goal = GetStr(obj, "goal");
                    string opKind = GetStr(obj, "kind").ToLowerInvariant();
                    if (goal.Length == 0 || opKind.Length == 0) return null;
                    var a = new AgentAction { Kind = opKind };
                    int v;
                    bool hasX = TryGetInt(obj, "x", out v);
                    if (hasX) a.X = v;
                    bool hasY = TryGetInt(obj, "y", out v);
                    if (hasY) a.Y = v;
                    if (opKind == "search" && hasX && hasY) a.HasPoint = true;
                    if (TryGetInt(obj, "x2", out v)) a.X2 = v;
                    if (TryGetInt(obj, "y2", out v)) a.Y2 = v;
                    if (TryGetInt(obj, "delta", out v)) a.Delta = v;
                    a.Key = GetStr(obj, "key").ToLowerInvariant();
                    a.Text = GetStr(obj, "text");
                    a.Scope = GetStr(obj, "scope").ToLowerInvariant();
                    if (opKind == "search" && a.Scope.Length == 0) a.Scope = a.HasPoint ? "page" : "web";
                    a.Site = GetStr(obj, "site");
                    a.CloseTarget = GetStr(obj, "close_target").ToLowerInvariant();
                    if (opKind == "close" && a.CloseTarget.Length == 0) a.CloseTarget = "window";
                    if (opKind == "open_url")
                    {
                        string u = a.Text.Length > 0 ? a.Text : GetStr(obj, "url");
                        a.Text = u;
                    }
                    if (opKind == "open_app" && a.Text.Length == 0)
                        a.Text = GetStr(obj, "app");
                    if (opKind == "close" && a.Text.Length == 0)
                        a.Text = GetStr(obj, "app");
                    if (opKind == "search" && a.Text.Length == 0)
                        a.Text = GetStr(obj, "query");
                    try { Desktop.Validate(a); }
                    catch (Exception) { return null; }
                    call.Kind = LiveDecisionKind.PerformAction;
                    call.Text = Timeline.Redact(goal, 1200);
                    call.Operation = a;
                    return call;
                }
                default:
                    return null;
            }
        }

        static string GetStr(Dictionary<string, object> map, string key)
        {
            object v;
            return map.TryGetValue(key, out v) && v is string ? ((string)v).Trim() : "";
        }

        static bool TryGetInt(Dictionary<string, object> map, string key, out int value)
        {
            value = 0;
            object v;
            if (!map.TryGetValue(key, out v) || v == null) return false;
            if (v is int) { value = (int)v; return true; }
            if (v is decimal)
            {
                decimal d = (decimal)v;
                if (d == Decimal.Truncate(d) && d >= Int32.MinValue && d <= Int32.MaxValue) { value = (int)d; return true; }
            }
            if (v is double)
            {
                double dbl = (double)v;
                if (!Double.IsNaN(dbl) && !Double.IsInfinity(dbl) && Math.Floor(dbl) == dbl &&
                    dbl >= Int32.MinValue && dbl <= Int32.MaxValue) { value = (int)dbl; return true; }
            }
            return false;
        }
    }

    // Scopes tool outputs, idempotent call_id consumption, and staged background job results
    // to a single Live session. Ported from AirCue macOS v0.3.1 LiveToolReceipts.swift.
    internal sealed class LiveToolReceipts
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 256 * 1024, RecursionLimit = 12 };

        sealed class StagedJob
        {
            public Guid JobId;
            public int Epoch;
            public string Payload;
        }

        readonly HashSet<string> consumed = new HashSet<string>(StringComparer.Ordinal);
        readonly List<StagedJob> staged = new List<StagedJob>();

        public void Reset()
        {
            consumed.Clear();
            staged.Clear();
        }

        public bool IsConsumed(string callId)
        {
            return !String.IsNullOrEmpty(callId) && consumed.Contains(callId);
        }

        public string BuildFunctionOutput(string callId, Guid jobId, int epoch, string status,
            string observedState, int steps, int? effects = null, int? inAppEffects = null)
        {
            if (String.IsNullOrEmpty(callId) || !consumed.Add(callId)) return null;
            if (consumed.Count > 128) consumed.Clear();
            var rec = BuildRecord(jobId, epoch, status, observedState, steps, false, effects, inAppEffects);
            return Json.Serialize(new Dictionary<string, object> {
                { "event_id", "evt_" + Guid.NewGuid().ToString("N") },
                { "type", "conversation.item.create" },
                { "item", new Dictionary<string, object> {
                    { "type", "function_call_output" },
                    { "call_id", callId },
                    { "output", Json.Serialize(rec) }
                } }
            });
        }

        public void StageJobResult(Guid jobId, int epoch, RunOutcomeState state, string outcome,
            int steps, int? effects = null, int? inAppEffects = null, string userGoal = null, string activeTopic = null)
        {
            string status;
            switch (state)
            {
                case RunOutcomeState.Completed: status = "completed"; break;
                case RunOutcomeState.Failed: status = "blocked"; break;
                case RunOutcomeState.Stopped: status = "stopped"; break;
                case RunOutcomeState.Question: status = "needs_user"; break;
                default: return;
            }
            var rec = BuildRecord(jobId, epoch, status, outcome, steps, true, effects, inAppEffects, userGoal, activeTopic);
            string payload = Json.Serialize(new Dictionary<string, object> {
                { "event_id", "evt_" + Guid.NewGuid().ToString("N") },
                { "type", "conversation.item.create" },
                { "item", new Dictionary<string, object> {
                    { "type", "message" },
                    { "role", "assistant" },
                    { "content", new object[] {
                        new Dictionary<string, object> { { "type", "text" }, { "text", Json.Serialize(rec) } }
                    } }
                } }
            });
            staged.RemoveAll(s => s.JobId == jobId);
            if (staged.Count >= 32) staged.RemoveAt(0);
            staged.Add(new StagedJob { JobId = jobId, Epoch = epoch, Payload = payload });
        }

        public List<string> DrainStagedResults(bool isIdle)
        {
            var ready = new List<string>();
            if (!isIdle || staged.Count == 0) return ready;
            foreach (var job in staged) ready.Add(job.Payload);
            staged.Clear();
            return ready;
        }

        static Dictionary<string, object> BuildRecord(Guid jobId, int epoch, string status,
            string observedState, int steps, bool background, int? effects, int? inAppEffects,
            string userGoal = null, string activeTopic = null)
        {
            var rec = new Dictionary<string, object> {
                { "job_id", jobId.ToString() },
                { "epoch", epoch },
                { "status", status },
                { "observed_state", Timeline.Redact(observedState, 240) },
                { "steps", Math.Max(0, steps) },
                { "needs_user_decision", status == "needs_user" }
            };
            if (!String.IsNullOrWhiteSpace(userGoal))
                rec["user_goal"] = Timeline.Redact(userGoal, 160);
            if (!String.IsNullOrWhiteSpace(activeTopic))
                rec["active_topic"] = Timeline.Redact(activeTopic, 64);
            if (effects.HasValue)
            {
                rec["effects"] = Math.Max(0, effects.Value);
                rec["in_app_effects"] = Math.Max(0, inAppEffects ?? effects.Value);
            }
            if (background) rec["type"] = "job_result";
            return rec;
        }
    }
}
