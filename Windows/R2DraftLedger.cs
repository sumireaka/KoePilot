using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace KoePilot.Windows
{
    // Raised when a multi-char Unicode type stream is interrupted mid-flight so the
    // planner never blindly re-types over a partial draft.
    internal sealed class PartialTextInterruptedException : InvalidOperationException
    {
        public readonly int DispatchedChars;
        public readonly int TotalChars;

        internal PartialTextInterruptedException(int dispatchedChars, int totalChars)
            : base("文字输入在中途被中断（已发送 " + dispatchedChars + "/" + totalChars + " 字），请先核对当前输入框草稿再决定，禁止盲目重输。")
        {
            DispatchedChars = dispatchedChars;
            TotalChars = totalChars;
        }
    }

    // Strict R2 Draft/Send Separation state machine (ported from macOS v0.6.4 Session.swift).
    // On opaque zero-AX apps (e.g. Electron/custom-rendered IM), typing into an editor MUST be
    // echo-verified inside editorBand and observed in a subsequent VLM frame before any send
    // key (Return/Enter/Ctrl+Enter) or send-button click is permitted.
    internal sealed class R2DraftState
    {
        public uint ProcessId;
        public IntPtr Window;
        public Rectangle WindowBounds;
        public Rectangle EditorBand;
        public int DraftDigest;
        public string DraftText = "";
        public HeaderVisualFingerprint HeaderFingerprint;
        public bool EchoVerified;
        public int StepTyped;
        public int? ObservedPostDraftStep;

        public bool BlocksSend
        {
            get { return !EchoVerified || !ObservedPostDraftStep.HasValue; }
        }

        public bool MatchesSurface(uint pid, IntPtr window, Rectangle windowBounds, HeaderVisualFingerprint currentHeader)
        {
            if (pid != ProcessId || window != Window) return false;
            if (!TextInputLicense.RectClose(WindowBounds, windowBounds, 4)) return false;
            // Fail closed on missing or mismatched header fingerprint.
            if (HeaderFingerprint == null || currentHeader == null) return false;
            return HeaderFingerprint.Matches(currentHeader);
        }

        public bool ObservePostDraftFrame(int currentStep, uint pid, IntPtr window, Rectangle windowBounds, HeaderVisualFingerprint currentHeader)
        {
            ObservedPostDraftStep = null;
            if (!EchoVerified || currentStep <= StepTyped) return false;
            if (!MatchesSurface(pid, window, windowBounds, currentHeader)) return false;
            ObservedPostDraftStep = currentStep;
            return true;
        }

        public bool TryReserveSend(SendAttemptLedger ledger, Guid taskId, string title)
        {
            if (BlocksSend || taskId == Guid.Empty || String.IsNullOrWhiteSpace(DraftText) ||
                ledger.HasDuplicateSend(ProcessId, title, DraftText, taskId)) return false;
            // Reserve before handing off to Windows. Loss of feedback cannot
            // establish that a send failed and is safe to repeat.
            ledger.RecordSend(ProcessId, title, DraftText, taskId);
            return true;
        }
    }

    internal sealed class ConservativeR2SendPoint
    {
        public uint ProcessId { get; set; }
        public IntPtr Window { get; set; }
        public Point Point { get; set; }
        public HeaderVisualFingerprint HeaderFingerprint { get; set; }

        public bool Matches(uint pid, IntPtr window, Point candidate, HeaderVisualFingerprint currentHeader)
        {
            if (pid != ProcessId || window != Window) return false;
            if (HeaderFingerprint == null || currentHeader == null || !HeaderFingerprint.Matches(currentHeader)) return false;
            long dx = candidate.X - Point.X, dy = candidate.Y - Point.Y;
            return dx * dx + dy * dy <= 28L * 28L;
        }
    }

    // Cross-turn duplicate send prevention ledger (ported from macOS v0.6.4 SendAttemptLedger).
    // 90s TTL, FIFO cap 32, keyed by (pid|windowTitle|text, logicalTaskId).
    internal sealed class SendAttemptLedger
    {
        internal const double TtlSeconds = 90.0;
        internal const int MaxRecords = 32;

        sealed class Record
        {
            public string ScopeKey = "";
            public DateTime SentAtUtc;
            public Guid LogicalTaskId;
        }

        readonly List<Record> records = new List<Record>();

        internal static string MakeScopeKey(uint pid, string windowTitle, string text)
        {
            return pid + "|" + (windowTitle ?? "").Trim() + "|" + (text ?? "").Trim();
        }

        public void Prune(DateTime nowUtc)
        {
            records.RemoveAll(r => (nowUtc - r.SentAtUtc).TotalSeconds > TtlSeconds);
        }

        public bool HasDuplicateSend(uint pid, string windowTitle, string text, Guid logicalTaskId, DateTime? nowUtc = null)
        {
            string trimmed = (text ?? "").Trim();
            if (trimmed.Length == 0 || logicalTaskId == Guid.Empty) return false;
            DateTime now = nowUtc ?? DateTime.UtcNow;
            Prune(now);
            string key = MakeScopeKey(pid, windowTitle, trimmed);
            return records.Any(r => r.LogicalTaskId == logicalTaskId && String.Equals(r.ScopeKey, key, StringComparison.Ordinal));
        }

        public void RecordSend(uint pid, string windowTitle, string text, Guid logicalTaskId, DateTime? nowUtc = null)
        {
            string trimmed = (text ?? "").Trim();
            if (trimmed.Length == 0 || logicalTaskId == Guid.Empty) return;
            DateTime now = nowUtc ?? DateTime.UtcNow;
            Prune(now);
            records.Add(new Record {
                ScopeKey = MakeScopeKey(pid, windowTitle, trimmed),
                SentAtUtc = now,
                LogicalTaskId = logicalTaskId
            });
            while (records.Count > MaxRecords) records.RemoveAt(0);
        }

        public void Clear() { records.Clear(); }
    }

    // Cross-turn opaque surface context (ported from macOS v0.6.4 OpaqueTaskContext).
    // 180s TTL, fail-closed HeaderVisualFingerprint, optional 5-HID idle check.
    internal sealed class OpaqueTaskContext
    {
        internal const double MaxAgeSeconds = 180.0;

        public uint ProcessId;
        public IntPtr Window;
        public Rectangle WindowBounds;
        public HeaderVisualFingerprint HeaderFingerprint;
        public Rectangle EditorBand;
        public string RecipientCue = "";
        public string PendingDraft = "";
        public string ExecutedSummary = "";
        public DateTime SavedAtUtc;
        public Guid LogicalSendTaskId;

        public bool Matches(uint pid, IntPtr window, Rectangle windowBounds, HeaderVisualFingerprint currentHeader,
            DateTime nowUtc, bool requireHidIdle, Func<DateTime, bool> hidTouchedSince)
        {
            if ((nowUtc - SavedAtUtc).TotalSeconds > MaxAgeSeconds) return false;
            if (pid != ProcessId || window != Window) return false;
            if (!TextInputLicense.RectClose(WindowBounds, windowBounds, 4)) return false;
            if (HeaderFingerprint == null || currentHeader == null || !HeaderFingerprint.Matches(currentHeader)) return false;
            if (requireHidIdle && hidTouchedSince != null && hidTouchedSince(SavedAtUtc)) return false;
            return true;
        }

        public string BuildContinuationPrompt(bool userTouchedHid)
        {
            var parts = new List<string>();
            parts.Add("【跨轮延续上下文】同一窗口延续任务");
            if (!String.IsNullOrEmpty(RecipientCue)) parts.Add("对象线索：" + Timeline.Redact(RecipientCue, 80));
            if (!String.IsNullOrEmpty(PendingDraft)) parts.Add("待核对草稿：" + Timeline.Redact(PendingDraft, 160));
            if (!String.IsNullOrEmpty(ExecutedSummary)) parts.Add("上次摘要：" + Timeline.Redact(ExecutedSummary, 160));
            if (userTouchedHid)
                parts.Add("注意：期间用户有物理键鼠操作，切勿复用旧焦点假设，请对照最新截图核实输入框焦点与收件人。");
            return String.Join("；", parts.ToArray());
        }
    }

    internal static class R2DraftRules
    {
        static readonly string[] SendLabelKeywords = {
            "发送", "send", "提交", "发布", "回复", "submit", "publish"
        };

        static readonly string[] ThoughtSendCues = {
            "点击发送", "点发送", "发送按钮", "提交按钮", "发布按钮",
            "click send", "send button", "submit button", "click submit"
        };

        static readonly string[] ThoughtNonSendInputExclusions = {
            "输入框", "搜索框", "联系人", "头像", "input", "search box"
        };

        // All 26 nonSendUIIndicators from macOS v0.6.4 Session.isPlausibleR2SendClick.
        static readonly string[] NonSendUiIndicators = {
            "contact", "sidebar", "search", "close", "cancel", "emoji", "sticker", "attach",
            "file", "screenshot", "voice", "call", "history",
            "关闭", "取消", "搜索", "表情", "文件", "截图", "语音", "电话",
            "联系人", "聊天记录", "切换", "选择好友", "好友"
        };

        static readonly string[] SameTargetContinuationCues = {
            "直接发", "直接输", "已经点", "点好了", "焦点好了", "可以发了", "可以输了",
            "继续发", "继续输", "发吧", "发出去", "发送吧", "帮我发", "你发吧", "现在发",
            "already clicked", "go ahead", "just send", "send it", "type it"
        };

        static readonly string[] RecipientSwapMarkers = {
            "换成", "改成", "换个", "改给", "发给别人", "不是这个", "不对", "算了", "取消", "别发", "不要发"
        };

        static readonly string[] MessagingGoalMarkers = {
            "发消息", "发给", "发送给", "私信", "回复", "发一条", "发个消息", "聊天",
            "send message", "reply to", "message "
        };

        static readonly string[] SearchTargetMarkers = {
            "搜索", "查找", "search", "find"
        };

        internal static bool IsReturnOrSendKey(string key)
        {
            string k = (key ?? "").Trim().ToUpperInvariant();
            if (k.Length == 0) return false;
            return k.Contains("ENTER") || k.Contains("RETURN") || k == "CTRL+SHIFT+D" || k == "CMD+SHIFT+D";
        }

        internal static bool LabelMatchesSend(string label, string ocrLabel, string thought)
        {
            string eff = ((label ?? "") + " " + (ocrLabel ?? "")).Trim().ToLowerInvariant();
            if (eff.Length > 0)
            {
                for (int i = 0; i < SendLabelKeywords.Length; i++)
                    if (eff.IndexOf(SendLabelKeywords[i], StringComparison.Ordinal) >= 0) return true;
            }
            string th = (thought ?? "").Trim().ToLowerInvariant();
            if (th.Length > 0)
            {
                for (int i = 0; i < ThoughtNonSendInputExclusions.Length; i++)
                    if (th.IndexOf(ThoughtNonSendInputExclusions[i], StringComparison.Ordinal) >= 0) return false;
                for (int i = 0; i < ThoughtSendCues.Length; i++)
                    if (th.IndexOf(ThoughtSendCues[i], StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        internal static bool IsPlausibleR2SendClick(Point clickPt, Rectangle editorBand, Rectangle windowBounds,
            string targetLabel, string ocrLabel, string thought)
        {
            if (editorBand.IsEmpty || windowBounds.IsEmpty) return false;
            if (editorBand.Contains(clickPt)) return false;
            if (clickPt.X < editorBand.Left) return false;
            if (clickPt.Y < editorBand.Top - 24) return false;
            if (clickPt.Y > Math.Min(windowBounds.Bottom, editorBand.Bottom + 120)) return false;
            if (clickPt.X > Math.Min(windowBounds.Right, editorBand.Right + 140)) return false;

            string combined = ((targetLabel ?? "") + " " + (ocrLabel ?? "") + " " + (thought ?? "")).ToLowerInvariant();
            for (int i = 0; i < NonSendUiIndicators.Length; i++)
                if (combined.IndexOf(NonSendUiIndicators[i], StringComparison.Ordinal) >= 0) return false;
            return true;
        }

        internal static Rectangle ResolvedModelEditorBounds(int[] normBounds, Rectangle windowBounds)
        {
            if (normBounds == null || normBounds.Length != 4 || windowBounds.Width < 24 || windowBounds.Height < 14)
                return Rectangle.Empty;
            int x1 = windowBounds.Left + (int)Math.Round(normBounds[0] * windowBounds.Width / 1000.0);
            int y1 = windowBounds.Top + (int)Math.Round(normBounds[1] * windowBounds.Height / 1000.0);
            int x2 = windowBounds.Left + (int)Math.Round(normBounds[2] * windowBounds.Width / 1000.0);
            int y2 = windowBounds.Top + (int)Math.Round(normBounds[3] * windowBounds.Height / 1000.0);
            Rectangle r = Rectangle.Intersect(Rectangle.FromLTRB(x1, y1, x2, y2), windowBounds);
            if (r.Width < 24 || r.Width > 760 || r.Height < 14 || r.Height > 280) return Rectangle.Empty;
            long winArea = (long)windowBounds.Width * windowBounds.Height;
            long rectArea = (long)r.Width * r.Height;
            if (winArea <= 0 || rectArea * 2L >= winArea) return Rectangle.Empty;
            return r;
        }

        internal static Rectangle BoundedComposeFallbackBand(Rectangle windowBounds)
        {
            if (windowBounds.Width <= 0 || windowBounds.Height <= 0) return Rectangle.Empty;
            int w = windowBounds.Width >= 520
                ? Math.Min(720, (int)Math.Round(windowBounds.Width * 0.70))
                : Math.Min(720, windowBounds.Width);
            int h = Math.Min(240, Math.Max(20, (int)Math.Round(windowBounds.Height * 0.26)));
            return new Rectangle(windowBounds.Right - w, windowBounds.Bottom - h, w, h);
        }

        internal static bool IsSameTargetContinuation(string goal)
        {
            string s = (goal ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return false;
            for (int i = 0; i < SameTargetContinuationCues.Length; i++)
                if (s.IndexOf(SameTargetContinuationCues[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        internal static bool ShouldDiscardOpaqueContext(string goal)
        {
            string s = (goal ?? "").Trim();
            if (s.Length == 0) return false;
            if (SkydiveVoice.IsStopCommand(s) || SpokenRevision.Changed(s)) return true;
            for (int i = 0; i < RecipientSwapMarkers.Length; i++)
                if (s.IndexOf(RecipientSwapMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        internal static bool IsMessagingInputGoal(string goal, string metadataTarget)
        {
            string mt = (metadataTarget ?? "").ToLowerInvariant();
            for (int i = 0; i < SearchTargetMarkers.Length; i++)
                if (mt.IndexOf(SearchTargetMarkers[i], StringComparison.Ordinal) >= 0) return false;
            string g = (goal ?? "").ToLowerInvariant();
            for (int i = 0; i < MessagingGoalMarkers.Length; i++)
                if (g.IndexOf(MessagingGoalMarkers[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }
    }
}
