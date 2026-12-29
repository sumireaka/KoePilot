using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // ==================== 1. AudioInputGuardPolicy (v0.6.2) ====================
    internal enum AudioSuppressionReason { None, PhysicalTyping, ScreenLocked }

    internal sealed class AudioInputGuardPolicy
    {
        internal const double DefaultTypingHoldoffSeconds = 1.25;
        internal const double SyntheticCorrelationToleranceSeconds = 0.08;

        public readonly double TypingHoldoffSeconds;

        internal AudioInputGuardPolicy(double typingHoldoffSeconds = DefaultTypingHoldoffSeconds)
        {
            TypingHoldoffSeconds = Math.Max(0.0, typingHoldoffSeconds);
        }

        internal AudioSuppressionReason Evaluate(bool isScreenLocked, bool speechActive,
            double secondsSincePhysicalKeyDown, double secondsSinceSyntheticKeyDown = -1.0)
        {
            // Rule 1: Screen lock suppresses unconditionally (even mid-speech).
            if (isScreenLocked) return AudioSuppressionReason.ScreenLocked;
            // Rule 2: Physical typing holdoff (1.25s) ONLY when speech is not already open,
            // so mid-speech barge-in ("停!") is never clipped.
            if (!speechActive && TypingHoldoffSeconds > 0 &&
                secondsSincePhysicalKeyDown >= 0.0 && secondsSincePhysicalKeyDown < TypingHoldoffSeconds)
            {
                // Defense-in-depth: ignore KoePilot's own synthetic keystrokes within 80ms tolerance.
                if (secondsSinceSyntheticKeyDown >= 0.0 &&
                    secondsSinceSyntheticKeyDown < TypingHoldoffSeconds &&
                    Math.Abs(secondsSincePhysicalKeyDown - secondsSinceSyntheticKeyDown) <= SyntheticCorrelationToleranceSeconds)
                    return AudioSuppressionReason.None;
                return AudioSuppressionReason.PhysicalTyping;
            }
            return AudioSuppressionReason.None;
        }

        internal static byte[] ZeroedSilencePcm(int byteCount)
        {
            return new byte[Math.Max(0, byteCount)];
        }
    }

    // ==================== 2. 15s Window-Scoped Repeat-Scroll Fast-Path (v0.6.2) ====================
    internal sealed class ScrollMemoryEntry
    {
        public int Delta; // negative = down, positive = up
        public bool Short;
        public IntPtr Window;
        public uint Pid;
        public string ProcessName = "";
        public DateTime RecordedUtc;
    }

    internal sealed class RecentScrollMemory
    {
        internal const double TtlSeconds = 15.0;
        ScrollMemoryEntry last;

        static readonly string[] StripFillers = {
            "你好呀", "你好啊", "您好", "你好", "嗨", "喂", "好的", "好", "嗯", "呃", "那个", "那么", "那就",
            "接下来", "然后", "现在", "麻烦你", "麻烦", "请你", "请", "你来", "能不能", "能否", "帮我", "给我", "替我"
        };
        static readonly Regex EnMore = new Regex(
            @"^(?:please\s+)?(?:scroll\s+more|scroll\s+some\s+more|scroll\s+further|scroll\s+again|keep\s+scrolling|continue\s+scrolling)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex EnShort = new Regex(
            @"^(?:please\s+)?(?:scroll\s+a\s+bit\s+more|scroll\s+a\s+little\s+more|scroll\s+a\s+little\s+bit\s+more)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex EnPage = new Regex(
            @"^(?:please\s+)?(?:scroll\s+one\s+more\s+page|scroll\s+another\s+page|one\s+more\s+page)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public bool HasActive(DateTime nowUtc)
        {
            return last != null && (nowUtc - last.RecordedUtc).TotalSeconds <= TtlSeconds;
        }

        public void Remember(int delta, IntPtr window, uint pid, string processName, DateTime? nowUtc = null)
        {
            if (delta == 0 || window == IntPtr.Zero || pid == 0 || String.IsNullOrEmpty(processName)) return;
            last = new ScrollMemoryEntry {
                Delta = delta,
                Short = Math.Abs(delta) <= 3,
                Window = window,
                Pid = pid,
                ProcessName = processName,
                RecordedUtc = nowUtc ?? DateTime.UtcNow
            };
        }

        public void Clear() { last = null; }

        public bool TryResolve(string utterance, IntPtr currentWindow, uint currentPid, string currentProcessName,
            out int delta, DateTime? nowUtc = null)
        {
            delta = 0;
            if (last == null) return false;
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if ((now - last.RecordedUtc).TotalSeconds > TtlSeconds) { last = null; return false; }
            if (currentWindow == IntPtr.Zero || currentPid == 0 ||
                currentWindow != last.Window || currentPid != last.Pid ||
                !String.Equals(currentProcessName ?? "", last.ProcessName, StringComparison.OrdinalIgnoreCase))
                return false;
            int parsed;
            if (!TryParseRepeat(utterance, last, out parsed)) return false;
            delta = parsed;
            return true;
        }

        internal static bool TryParseRepeat(string raw, ScrollMemoryEntry prev, out int delta)
        {
            delta = 0;
            if (prev == null || String.IsNullOrWhiteSpace(raw)) return false;
            int direct;
            if (SkydiveVoice.TryDirectScroll(raw, out direct)) return false;
            if (raw.IndexOfAny(new[] { '\n', '\r', '"', '\'', '“', '”', '‘', '’', '「', '」', '『', '』', '《', '》', '上', '左', '右', '顶', '底' }) >= 0)
                return false;
            string s = raw.Trim().TrimEnd('。', '！', '!', '.', '？', '?', '，', ',');
            for (int r = 0; r < 4; r++)
            {
                bool stripped = false;
                string trimmed = s.TrimStart(' ', '，', ',', '、');
                for (int i = 0; i < StripFillers.Length; i++)
                {
                    if (trimmed.StartsWith(StripFillers[i], StringComparison.OrdinalIgnoreCase))
                    {
                        s = trimmed.Substring(StripFillers[i].Length).TrimStart(' ', '，', ',', '、');
                        stripped = true;
                        break;
                    }
                }
                if (!stripped) break;
            }
            if (s.Length == 0 || Regex.IsMatch(s, @"[，,。！？!?；;、]")) return false;

            int sign = prev.Delta < 0 ? -1 : 1;
            if (EnShort.IsMatch(s)) { delta = sign * 3; return true; }
            if (EnPage.IsMatch(s)) { delta = sign * 5; return true; }
            if (EnMore.IsMatch(s)) { delta = sign * (prev.Short ? 3 : 5); return true; }

            if (s == "再来一页" || s == "再来一页吧" || s == "再来一屏" || s == "再来一屏吧")
            {
                delta = sign * 5;
                return true;
            }
            string rem = s;
            bool sawRepeat = false, sawSlight = false;
            string[] repTokens = { "继续", "接着", "再", "多", "稍微", "帮我", "给我", "请" };
            for (int step = 0; step < 5; step++)
            {
                bool matched = false;
                for (int i = 0; i < repTokens.Length; i++)
                {
                    if (rem.StartsWith(repTokens[i], StringComparison.Ordinal))
                    {
                        if (i <= 3) sawRepeat = true;
                        else if (i == 4) sawSlight = true;
                        rem = rem.Substring(repTokens[i].Length);
                        matched = true;
                        break;
                    }
                }
                if (!matched) break;
            }
            if (!sawRepeat) return false;
            string verb = null;
            foreach (string v in new[] { "滑动", "滚动", "翻页", "滑", "滚", "翻" })
                if (rem.StartsWith(v, StringComparison.Ordinal)) { verb = v; rem = rem.Substring(v.Length); break; }
            if (verb == null) return false;
            bool isShort = verb == "翻页" ? false : (sawSlight ? true : prev.Short);
            if (rem.EndsWith("吧", StringComparison.Ordinal)) rem = rem.Substring(0, rem.Length - 1);
            if (rem == "一点点" || rem == "一点" || rem == "一下") isShort = true;
            else if (rem == "一页" || rem == "一屏") isShort = false;
            else if (rem.Length != 0) return false;
            delta = sign * (isShort ? 3 : 5);
            return true;
        }
    }

    // ==================== 3. Layer 1 Local Voice Shortcut Fast-Path & Layer 2 LiveDirectPolicy (v0.6.1) ====================
    internal enum LiveDirectPolicy { Full, KeyboardSafe, RouterOnly }

    internal static class LiveKeyboardPolicy
    {
        static readonly Dictionary<string, string> LocalVoiceShortcuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "回车", "enter" }, { "按enter", "enter" }, { "按回车", "enter" }, { "按回车键", "enter" },
            { "按esc", "escape" }, { "esc", "escape" }, { "退出键", "escape" },
            { "按tab", "tab" }, { "下一格", "tab" }, { "下一个输入框", "tab" },
            { "上一格", "shift+tab" }, { "上一个输入框", "shift+tab" },
            { "下一个标签页", "ctrl+tab" }, { "后一个标签页", "ctrl+tab" },
            { "上一个标签页", "ctrl+shift+tab" }, { "前一个标签页", "ctrl+shift+tab" },
            { "进入全屏", "f11" }, { "退出全屏", "f11" }
        };

        // 15 chords blocked in Channel 1 KeyboardSafe mode (converted to background vision delegation).
        static readonly HashSet<string> BlockedKeyboardSafeChords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "alt+f4", "ctrl+q", "ctrl+w", "ctrl+shift+w",
            "ctrl+enter", "shift+enter", "ctrl+shift+enter", "ctrl+shift+d",
            "ctrl+backspace", "ctrl+delete", "ctrl+shift+backspace", "alt+backspace",
            "ctrl+alt+escape", "win+l", "backspace", "delete"
        };

        static readonly HashSet<string> SilentSafeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "ctrl+c", "ctrl+s"
        };

        static readonly string[] ReturnNegationsZh = {
            "别", "不要", "停", "不按", "不发", "不回", "不提", "不用按", "不用发",
            "不用回", "不用提", "不能", "不可", "不确定", "还没", "未", "暂不", "先不", "勿"
        };
        static readonly string[] ReturnIntentsZh = { "回车", "确认", "提交", "发送", "搜一下", "搜一搜" };
        static readonly Regex ReturnNegationsEn = new Regex(@"\b(?:don't|dont|not|never|no|stop|wait)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ReturnIntentsEn = new Regex(@"\b(?:enter|return)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static LiveDirectPolicy Resolve(bool guideMode, bool strictMode, bool hasDedicatedGroundingVl)
        {
            if (guideMode || strictMode) return LiveDirectPolicy.RouterOnly;
            return hasDedicatedGroundingVl ? LiveDirectPolicy.KeyboardSafe : LiveDirectPolicy.Full;
        }

        internal static bool IsOperationAllowed(LiveDirectPolicy policy, AgentAction op, string utterance)
        {
            if (op == null) return false;
            if (policy == LiveDirectPolicy.RouterOnly) return false;
            if (policy == LiveDirectPolicy.Full) return true;
            // KeyboardSafe: coordinate-free keyboard/activate/close only!
            if (op.Kind == "open_app" || op.Kind == "close") return true;
            if (op.Kind == "type") return !op.HasPoint && !op.PressEnter;
            if (op.Kind == "key")
            {
                string norm = Vision.NormalizeKeyName(op.Key);
                if (BlockedKeyboardSafeChords.Contains(norm)) return false;
                if (norm == "enter" && !UtteranceExplicitlyRequestsReturn(utterance)) return false;
                return Desktop.IsAllowedKey(norm);
            }
            return false;
        }

        internal static bool IsSilentSafeKey(string key)
        {
            return SilentSafeKeys.Contains(Vision.NormalizeKeyName(key));
        }

        internal static bool UtteranceExplicitlyRequestsReturn(string utterance)
        {
            string s = (utterance ?? "").Trim();
            if (s.Length == 0) return false;
            for (int i = 0; i < ReturnNegationsZh.Length; i++)
                if (s.IndexOf(ReturnNegationsZh[i], StringComparison.Ordinal) >= 0) return false;
            if (ReturnNegationsEn.IsMatch(s)) return false;
            for (int i = 0; i < ReturnIntentsZh.Length; i++)
                if (s.IndexOf(ReturnIntentsZh[i], StringComparison.Ordinal) >= 0) return true;
            return ReturnIntentsEn.IsMatch(s);
        }

        internal static bool TryParseLocalShortcut(string raw, out string normalizedKey)
        {
            normalizedKey = null;
            if (String.IsNullOrWhiteSpace(raw) || raw.Length > 20 || Utterance.Refusal(raw) || Utterance.IsQuestion(raw))
                return false;
            string norm = Regex.Replace(raw.Trim(), @"[\s，,。！？!?]+", "").ToLowerInvariant();
            foreach (string prefix in new[] { "请", "帮我", "给我", "麻烦", "你" })
                if (norm.StartsWith(prefix, StringComparison.Ordinal)) norm = norm.Substring(prefix.Length);
            if (norm.EndsWith("吧", StringComparison.Ordinal) || norm.EndsWith("一下", StringComparison.Ordinal))
                norm = norm.EndsWith("一下", StringComparison.Ordinal) ? norm.Substring(0, norm.Length - 2) : norm.Substring(0, norm.Length - 1);
            return LocalVoiceShortcuts.TryGetValue(norm, out normalizedKey);
        }
    }

    // ==================== 4. LiveEarlyClauseGate (Wave 5) ====================
    internal static class LiveEarlyClauseGate
    {
        static readonly string[] ContinuationConnectors = { "然后", "接着", "并且", "同时", "之后" };
        static readonly string[] ConditionalOrNegationMarkers = {
            "如果", "当", "等", "要是", "假如", "先别", "不要", "别", "除非", "或者", "还是",
            "不是", "不对", "错了", "算了", "取消", "停", "撤回", "一旦", "只要", "先不", "不行", "否则", "没登录"
        };
        static readonly string[] UnsafeTailMarkers = {
            "如果", "要是", "假如", "除非", "算了", "不要", "先别", "别", "不对", "错了", "取消", "不行", "没登录", "否则", "停下", "停止"
        };
        static readonly string[] IrreversibleOrSideEffectMarkers = {
            "发送", "发给", "发出去", "发消息", "回复", "评论", "删", "删除", "移到废纸篓", "清空",
            "提交", "发布", "支付", "付款", "结算", "下单", "购买", "转账", "转给", "转钱", "汇款",
            "确认", "批准", "点赞", "收藏", "关注", "拉黑", "举报", "关闭", "关掉", "退出", "卸载",
            "格式化", "输入", "打字", "写", "重命名", "改名",
            "send", "delete", "remove", "submit", "publish", "pay", "purchase", "close", "quit"
        };
        static readonly string[] ReversibleActionPrefixes = {
            "播放", "开始播放", "继续播放", "点播放", "帮我播放", "给我播放", "把视频播放", "把这个视频播放",
            "打开", "帮我打开", "切到", "切换到", "帮我切到", "帮我切换到",
            "往上滑", "往下滑", "向上滑", "向下滑", "往上滚", "往下滚", "向上滚", "向下滚",
            "翻到下一页", "翻下一页", "返回上一页"
        };
        static readonly string[] ExactPlayAllowed = { "把视频播放", "把这个视频播放", "点播放" };
        static readonly string[] CompoundLeadMarkers = { "把", "给", "再", "并", "和", "搜", "买", "付", "转", "填", "写", "输", "发", "删", "关", "改", "点" };
        static readonly string[] PolitePrefixes = { "先帮我", "你帮我", "请你", "帮我", "给我", "麻烦", "现在", "请", "你", "先" };
        static readonly string[] AdditivePrefixes = {
            "你在干嘛", "你在找什么", "做到哪了", "好了吗", "到哪了", "进度怎么样",
            "然后你帮我", "然后帮我盯", "然后盯着", "然后看到", "然后出现", "然后当出现",
            "接着帮我盯", "顺便看一下", "顺便帮我看"
        };
        static readonly string[] CorrectionMarkers = {
            "不对", "错了", "不是", "别", "不要", "换", "改", "停下", "停一下", "停止",
            "先停", "快停", "等一下", "等下", "重来", "撤销", "取消", "算了", "搞错了", "不行"
        };

        internal static bool IsSafeReversibleClause(string clause)
        {
            string s = (clause ?? "").Trim().Trim('，', ',', '。', '；', ';', '、', ' ');
            if (s.Length < 3 || s.Length > 14) return false;
            string low = s.ToLowerInvariant();
            for (int i = 0; i < ConditionalOrNegationMarkers.Length; i++)
                if (s.IndexOf(ConditionalOrNegationMarkers[i], StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < IrreversibleOrSideEffectMarkers.Length; i++)
                if (low.IndexOf(IrreversibleOrSideEffectMarkers[i], StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < ExactPlayAllowed.Length; i++)
                if (s.EndsWith(ExactPlayAllowed[i], StringComparison.Ordinal)) return true;
            string stripped = s;
            for (int r = 0; r < 3; r++)
            {
                bool cut = false;
                for (int i = 0; i < PolitePrefixes.Length; i++)
                    if (stripped.StartsWith(PolitePrefixes[i], StringComparison.Ordinal))
                    { stripped = stripped.Substring(PolitePrefixes[i].Length); cut = true; break; }
                if (!cut) break;
            }
            for (int i = 0; i < CompoundLeadMarkers.Length; i++)
                if (stripped.IndexOf(CompoundLeadMarkers[i], StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < ReversibleActionPrefixes.Length; i++)
                if (stripped.StartsWith(ReversibleActionPrefixes[i], StringComparison.Ordinal)) return true;
            return false;
        }

        internal static string SafeLeadingClause(string partial)
        {
            string trimmed = (partial ?? "").Trim();
            if (trimmed.Length < 8) return null;
            int bestIdx = int.MaxValue;
            int bestLen = 0;
            for (int i = 0; i < ContinuationConnectors.Length; i++)
            {
                int idx = trimmed.IndexOf(ContinuationConnectors[i], StringComparison.Ordinal);
                if (idx >= 0 && idx < bestIdx) { bestIdx = idx; bestLen = ContinuationConnectors[i].Length; }
            }
            if (bestIdx == int.MaxValue) return null;
            string lead = trimmed.Substring(0, bestIdx).Trim('，', ',', '。', '；', ';', '、', ' ');
            string tail = trimmed.Substring(bestIdx + bestLen).Trim('，', ',', '。', '；', ';', '、', ' ');
            if (lead.Length < 3 || lead.Length > 14 || tail.Length < 4) return null;
            for (int i = 0; i < UnsafeTailMarkers.Length; i++)
                if (tail.IndexOf(UnsafeTailMarkers[i], StringComparison.Ordinal) >= 0) return null;
            return IsSafeReversibleClause(lead) ? lead : null;
        }

        internal static bool IsAdditiveOrStatusPartial(string partial)
        {
            string clean = (partial ?? "").Trim().TrimStart('，', ',', '。', '；', ';', '、', '呃', '嗯', '啊', ' ');
            if (clean.StartsWith("那个", StringComparison.Ordinal)) clean = clean.Substring(2).TrimStart('，', ',', ' ');
            if (clean.Length < 3) return false;
            if (SkydiveVoice.IsStopCommand(clean)) return false;
            string low = clean.ToLowerInvariant();
            for (int i = 0; i < CorrectionMarkers.Length; i++)
                if (clean.IndexOf(CorrectionMarkers[i], StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < IrreversibleOrSideEffectMarkers.Length; i++)
                if (low.IndexOf(IrreversibleOrSideEffectMarkers[i], StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < AdditivePrefixes.Length; i++)
                if (clean.StartsWith(AdditivePrefixes[i], StringComparison.Ordinal)) return true;
            return false;
        }
    }

    // ==================== 5. 0ms Streaming Semantic Release, Soft-Pause Gate & ASR Early Split (v0.6.5) ====================
    internal sealed class LiveDispatchGate
    {
        readonly object gate = new object();
        bool hardPaused;
        bool softPaused;
        bool cancelled;
        int generation;

        public bool IsHardPaused { get { lock (gate) return hardPaused; } }
        public bool IsSoftPaused { get { lock (gate) return softPaused; } }
        public bool IsPaused { get { lock (gate) return hardPaused || softPaused; } }
        public bool IsCancelled { get { lock (gate) return cancelled; } }
        public int Generation { get { lock (gate) return generation; } }
        public bool MayCommit { get { lock (gate) return !cancelled && !hardPaused && !softPaused; } }

        public void SoftPause() { lock (gate) softPaused = true; }
        public void ResumeSoftPause() { lock (gate) softPaused = false; } // NEVER clears hardPaused!
        public void HardPause() { lock (gate) { hardPaused = true; generation++; } }
        public void ResumeHardPause() { lock (gate) hardPaused = false; }
        public void EscalateSoftPauseToHardInvalidation() { lock (gate) { hardPaused = true; softPaused = false; generation++; } }
        public void ResumeAll() { lock (gate) { hardPaused = false; softPaused = false; } }
        public void Invalidate() { lock (gate) generation++; }
        public void Cancel() { lock (gate) { cancelled = true; generation++; } }
        public void Reset() { lock (gate) { hardPaused = false; softPaused = false; cancelled = false; generation++; } }
    }

    internal sealed class ReleaseSplitResult
    {
        public string ReleaseText = "";
        public string Remainder = "";
    }

    internal static class SpeechReleaseGate
    {
        static readonly string[] LiveReleaseTerms = {
            "松开鼠标", "放开鼠标", "松开左键", "松开右键", "放开左键", "放开右键",
            "就放这里", "就放这儿", "放这里吧", "放这儿吧", "就放这吧",
            "放下来", "就放这", "放这里", "放这儿",
            "松手吧", "放开吧", "松开吧", "松手了", "松开了", "放开了", "放手了",
            "松手", "松开", "放手", "放开",
            "release mouse", "release now", "let it go", "let go", "drop it", "release"
        };
        static readonly string[] FinalOnlyReleaseTerms = { "放下", "drop" };
        static readonly string[] CourtesyPrefixes = {
            "好的", "好了", "可以", "现在", "帮我", "麻烦", "okay", "please", "now", "ok", "好", "请", "先"
        };
        static readonly string[] NegationsCjk = {
            "先不要", "千万别", "先别松", "先别放", "不要松", "不要放", "别松", "别放",
            "继续按", "按住", "别再", "不能", "不可以", "不要", "先别"
        };
        static readonly Regex NegationsAscii = new Regex(
            @"\b(?:don't|do\s+not|dont|never|not\s+yet|keep\s+holding|hold\s+on)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly string[] PostVerbQualifiersCjk = { "的时候", "之前", "以前", "之后", "以后", "的话", "时", "吗", "呢" };
        static readonly Regex PostVerbQualifiersAscii = new Regex(
            @"^(?:when|after|if|before|unless|notes)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly string[] PoliteStops = {
            "先停下", "帮我停下", "帮我停一下", "请停一下", "请停下", "帮我取消", "请取消", "麻烦停一下", "麻烦停下"
        };

        internal static bool IsPoliteOrLiveStop(string text)
        {
            if (SkydiveVoice.IsStopCommand(text)) return true;
            string s = Regex.Replace((text ?? "").Trim(), @"[\s，,。！？!?]+", "");
            for (int i = 0; i < PoliteStops.Length; i++)
                if (s == PoliteStops[i]) return true;
            return false;
        }

        internal static bool ContainsReleaseNegation(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            for (int i = 0; i < NegationsCjk.Length; i++)
                if (text.IndexOf(NegationsCjk[i], StringComparison.Ordinal) >= 0) return true;
            if (NegationsAscii.IsMatch(text)) return true;
            // Standalone non-benign "别" (exclude 特别/区别/个别/告别/分别/识别/性别/级别/类别 and 别人/别的).
            int idx = text.IndexOf('别');
            while (idx >= 0)
            {
                bool benignPrev = idx > 0 && "特区个告分识性级类".IndexOf(text[idx - 1]) >= 0;
                bool benignNext = idx + 1 < text.Length && "的人".IndexOf(text[idx + 1]) >= 0;
                if (!benignPrev && !benignNext) return true;
                idx = text.IndexOf('别', idx + 1);
            }
            return false;
        }

        internal static bool EndsWithDanglingNegation(string text)
        {
            string s = (text ?? "").Trim().TrimEnd('，', ',', '。', '！', '!', '、', ' ');
            if (s.Length == 0) return false;
            string[] danglingCjk = { "先不要", "千万别", "不要", "先别", "别再", "不能", "不可以", "继续按", "按住" };
            for (int i = 0; i < danglingCjk.Length; i++)
                if (s.EndsWith(danglingCjk[i], StringComparison.Ordinal)) return true;
            if (s.EndsWith("别", StringComparison.Ordinal) &&
                (s.Length == 1 || "特区个告分识性级类".IndexOf(s[s.Length - 2]) < 0))
                return true;
            return Regex.IsMatch(s, @"(?:don't|do\s+not|dont|never|not\s+yet|keep\s+holding|hold\s+on)$", RegexOptions.IgnoreCase);
        }

        internal static ReleaseSplitResult SplitRelease(string raw, bool isFinal)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) return null;
            // Explicit negative invariants (v0.6.5).
            string lowAll = s.ToLowerInvariant();
            if (lowAll.Contains("show everything") || s.Contains("全部放行")) return null;
            if (ContainsReleaseNegation(s)) return null;

            string consumed = "";
            string cur = s;
            bool matchedAny = false;
            while (true)
            {
                string stepRem;
                string stepConsumed;
                if (!TryConsumeOneReleasePrefix(cur, isFinal, out stepConsumed, out stepRem)) break;
                matchedAny = true;
                consumed = consumed.Length == 0 ? stepConsumed : (consumed + "，" + stepConsumed);
                cur = stepRem.TrimStart(' ', '，', ',', '。', '！', '!', '；', ';', '、');
                if (cur.Length == 0) break;
            }
            if (!matchedAny) return null;
            return new ReleaseSplitResult { ReleaseText = consumed, Remainder = cur };
        }

        static bool TryConsumeOneReleasePrefix(string input, bool isFinal, out string consumed, out string remainder)
        {
            consumed = ""; remainder = input;
            string cur = input.TrimStart(' ', '，', ',', '、');
            int startOffset = input.Length - cur.Length;
            // Strip up to 2 courtesy prefixes (guarding "先别"/"先不" and ASCII word boundaries).
            for (int c = 0; c < 2; c++)
            {
                bool cut = false;
                for (int i = 0; i < CourtesyPrefixes.Length; i++)
                {
                    string pref = CourtesyPrefixes[i];
                    if (!cur.StartsWith(pref, StringComparison.OrdinalIgnoreCase)) continue;
                    if (pref == "先" && (cur.StartsWith("先别", StringComparison.Ordinal) || cur.StartsWith("先不", StringComparison.Ordinal)))
                        continue;
                    bool isAscii = pref[0] < 128;
                    if (isAscii && cur.Length > pref.Length && Char.IsLetterOrDigit(cur[pref.Length])) continue;
                    string next = cur.Substring(pref.Length).TrimStart(' ', '，', ',', '、');
                    if (next.Length > 0) { cur = next; cut = true; break; }
                }
                if (!cut) break;
            }
            var candidates = isFinal ? LiveReleaseTerms.Concat(FinalOnlyReleaseTerms) : LiveReleaseTerms;
            foreach (string term in candidates)
            {
                if (!cur.StartsWith(term, StringComparison.OrdinalIgnoreCase)) continue;
                bool isAscii = term[0] < 128;
                if (isAscii && cur.Length > term.Length && Char.IsLetterOrDigit(cur[term.Length])) continue;
                string afterRaw = cur.Substring(term.Length);
                string afterTrim = afterRaw.TrimStart(' ');
                // Reject post-verb qualifiers ("松手之前", "let go when...").
                if (afterTrim.Length > 0)
                {
                    for (int q = 0; q < PostVerbQualifiersCjk.Length; q++)
                        if (afterTrim.StartsWith(PostVerbQualifiersCjk[q], StringComparison.Ordinal)) return false;
                    if (PostVerbQualifiersAscii.IsMatch(afterTrim)) return false;
                    // For short CJK verbs ("松手"/"松开"/"放手"/"放开"/"放下"), require end or punctuation/connector boundary.
                    if (!isAscii && term.Length <= 2 &&
                        " ，,。！？!?；;、然后接着再并".IndexOf(afterRaw[0]) < 0)
                        return false;
                }
                int usedLen = input.Length - afterRaw.Length;
                consumed = input.Substring(startOffset, usedLen - startOffset).Trim();
                remainder = afterRaw;
                return true;
            }
            return false;
        }
    }

    // ==================== 6. Dangling Conditions, Exclamations, Multi-Char Corrections & ASR Early Split (v0.6.5) ====================
    internal static class SpeechConditionGuard
    {
        static readonly HashSet<string> ExactExclamations = new HashSet<string>(StringComparer.Ordinal) {
            "哎呀", "啊呀", "哈哈", "哈哈哈", "呵呵", "嗯嗯", "嗯", "哦", "哦哦", "哇", "哇塞", "啧", "唉", "哎"
        };

        // 36 compound nouns ending in "时" that are NOT dangling temporal conditions.
        static readonly string[] CompoundShiNouns = {
            "倒计时", "小时", "实时", "计时", "定时", "准时", "按时", "及时", "随时", "暂时", "临时", "平时", "同时",
            "此时", "彼时", "那时", "这时", "何时", "几时", "多时", "有时", "无时", "历时", "耗时", "用时", "工时",
            "学时", "课时", "超时", "延时", "延迟时", "夏令时", "冬令时", "标准时", "格林威治时", "北京时"
        };

        static readonly string[] DanglingSuffixes = { "的时候", "之时", "之后", "以后", "之前", "以前", "的话" };
        static readonly string[] TitleOrQueryVerbLeads = { "搜索", "搜一下", "搜", "查找", "查一下", "查", "播放", "看", "打开" };
        static readonly string[] ConditionalOpenersUnconditional = { "如果", "要是", "假如", "倘若", "一旦", "每当", "等到", "直到" };
        static readonly string[] NonConditionalDangCompounds = { "当然", "当作", "当成", "当做", "当前", "当时", "当下", "当心", "当天", "当地", "当年", "当场" };
        static readonly string[] NonConditionalDengCompounds = { "等一下", "等等", "等会", "等一会", "等我", "等一", "等级", "等于", "等待时间" };
        static readonly string[] ConsequentLeadMarkers = { "就", "再", "便", "立刻", "马上", "赶紧", "立即", "然后", "帮我", "给我", "请" };
        static readonly string[] NonConsequentJiuWords = { "就快", "就是", "就算", "就要", "就会", "就能" };
        static readonly string[] NonConsequentZaiWords = { "再见", "再次", "再说" };

        static readonly HashSet<string> IncompleteCorrectionStubs = new HashSet<string>(StringComparer.Ordinal) {
            "换成", "改成", "改为", "改搜", "换个", "换一个", "换人", "换对象",
            "别发", "不要发", "先别发", "别发给", "不要发给", "先别发给"
        };

        // Multi-char correction markers ONLY (never bare single-char 换/改/重 so 重庆/修改/切换/重启 never false-trigger).
        internal static readonly string[] MultiCharCorrectionMarkers = {
            "换成", "改成", "换一个", "换个", "重来", "重新", "点别的", "点旁边", "点另一个",
            "不是这个", "不是那个", "别点", "不要点", "换人", "换对象", "发错了", "点错了"
        };

        static readonly string[] SafeAdditivePrefixes = {
            "当画面", "画面出现", "如果画面", "等画面", "然后当", "当出现", "等到", "屏幕出现",
            "在画面", "出现", "然后画面", "然后屏幕", "然后出现", "然后如果", "然后等",
            "等出现", "等下载", "等加载", "如果出现", "当屏幕", "当下载", "当加载", "一旦", "只要", "画面变", "屏幕变"
        };

        static readonly string[] ActionableConsequentVerbs = {
            "点", "点击", "打开", "关闭", "关掉", "暂停", "停止", "播放", "按", "发", "发送", "回复",
            "保存", "截屏", "截图", "提醒", "告诉", "切换", "切到", "滚动", "滑动", "输入", "搜索", "搜"
        };

        internal static bool IsPureExclamation(string raw)
        {
            string s = Regex.Replace((raw ?? "").Trim(), @"[\s，,。！？!?~～、]+", "");
            if (s.Length == 0 || s.Length > 8) return false;
            if (ExactExclamations.Contains(s)) return true;
            if (s.Length >= 2)
            {
                bool all = true;
                for (int i = 0; i < s.Length; i++)
                    if ("哈呵嗯哦啧哇哎唉".IndexOf(s[i]) < 0) { all = false; break; }
                if (all) return true;
            }
            return false;
        }

        internal static bool IsIncompleteCorrectionStub(string raw)
        {
            string s = (raw ?? "").Trim().TrimEnd('，', ',', '。', '！', '!', '、', ' ');
            for (int i = 0; i < 4; i++)
            {
                bool cut = false;
                foreach (string p in new[] { "不对", "错了", "不是", "哦", "啊", "哎", "那", "请", "帮我", "给我" })
                    if (s.StartsWith(p, StringComparison.Ordinal)) { s = s.Substring(p.Length).TrimStart('，', ',', ' '); cut = true; break; }
                if (!cut) break;
            }
            return IncompleteCorrectionStubs.Contains(s);
        }

        internal static bool IsCorrectionIntent(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return false;
            for (int i = 0; i < MultiCharCorrectionMarkers.Length; i++)
                if (raw.IndexOf(MultiCharCorrectionMarkers[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        internal static bool IsSafeAdditivePartial(string raw)
        {
            string s = (raw ?? "").Trim().TrimStart('，', ',', '。', ' ');
            if (s.Length < 2) return false;
            if (IsPureExclamation(s) || SpeechReleaseGate.IsPoliteOrLiveStop(s) || IsCorrectionIntent(s) || IsIncompleteCorrectionStub(s))
                return false;
            for (int i = 0; i < SafeAdditivePrefixes.Length; i++)
                if (s.StartsWith(SafeAdditivePrefixes[i], StringComparison.Ordinal)) return true;
            return LiveEarlyClauseGate.IsAdditiveOrStatusPartial(s);
        }

        internal static bool IsLowRiskReversibleGoal(string goal)
        {
            string s = (goal ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return false;
            string[] risky = {
                "发送", "发给", "发消息", "回复", "删", "清空", "提交", "发布", "支付", "付款", "结算", "下单", "购买",
                "转账", "确认", "批准", "点赞", "收藏", "关注", "拉黑", "举报", "关闭", "关掉", "退出", "卸载",
                "格式化", "输入", "打字", "写", "重命名", "改名", "保存", "导出", "下载", "上传", "拖",
                "send", "delete", "submit", "publish", "pay", "transfer", "close", "quit", "type", "write", "save", "drag"
            };
            for (int i = 0; i < risky.Length; i++)
                if (s.IndexOf(risky[i], StringComparison.Ordinal) >= 0) return false;
            if (LiveEarlyClauseGate.IsSafeReversibleClause(goal)) return true;
            return Regex.IsMatch(s, @"播放|暂停|快进|快退|翻页|滚动|滑动|往上|往下|向上|向下|打开|切到|切换|搜|查|看|play|scroll|open|switch|search");
        }

        static bool HasConditionalOpener(string s, out int openerLen)
        {
            openerLen = 0;
            for (int i = 0; i < ConditionalOpenersUnconditional.Length; i++)
                if (s.StartsWith(ConditionalOpenersUnconditional[i], StringComparison.Ordinal))
                { openerLen = ConditionalOpenersUnconditional[i].Length; return true; }
            if (s.StartsWith("只要", StringComparison.Ordinal) && s.Length >= 4 &&
                !s.StartsWith("只要一个", StringComparison.Ordinal) && !s.StartsWith("只要这", StringComparison.Ordinal))
            { openerLen = 2; return true; }
            if (s.StartsWith("当", StringComparison.Ordinal) && s.Length >= 3)
            {
                for (int i = 0; i < NonConditionalDangCompounds.Length; i++)
                    if (s.StartsWith(NonConditionalDangCompounds[i], StringComparison.Ordinal)) return false;
                openerLen = 1;
                return true;
            }
            if (s.StartsWith("等", StringComparison.Ordinal) && s.Length >= 3)
            {
                for (int i = 0; i < NonConditionalDengCompounds.Length; i++)
                    if (s.StartsWith(NonConditionalDengCompounds[i], StringComparison.Ordinal)) return false;
                if (Regex.IsMatch(s, @"^等[0-9一二两三四五六七八九十]+(?:秒|分钟|小时)")) return false;
                openerLen = 1;
                return true;
            }
            return false;
        }

        static bool HasConsequentClause(string rest)
        {
            if (String.IsNullOrWhiteSpace(rest)) return false;
            for (int i = 0; i < ConsequentLeadMarkers.Length; i++)
            {
                string mk = ConsequentLeadMarkers[i];
                int idx = rest.IndexOf(mk, StringComparison.Ordinal);
                while (idx >= 0)
                {
                    bool benign = false;
                    if (mk == "就")
                        for (int j = 0; j < NonConsequentJiuWords.Length; j++)
                            if (rest.Substring(idx).StartsWith(NonConsequentJiuWords[j], StringComparison.Ordinal)) { benign = true; break; }
                    if (mk == "再")
                        for (int j = 0; j < NonConsequentZaiWords.Length; j++)
                            if (rest.Substring(idx).StartsWith(NonConsequentZaiWords[j], StringComparison.Ordinal)) { benign = true; break; }
                    if (!benign)
                    {
                        string tail = rest.Substring(idx + mk.Length).TrimStart('，', ',', ' ');
                        if (tail.Length >= 2 && ActionableConsequentVerbs.Any(v => tail.IndexOf(v, StringComparison.Ordinal) >= 0))
                            return true;
                    }
                    idx = rest.IndexOf(mk, idx + 1, StringComparison.Ordinal);
                }
            }
            int comma = rest.IndexOfAny(new[] { '，', ',', '、' });
            if (comma > 0 && comma + 2 < rest.Length)
            {
                string after = rest.Substring(comma + 1).Trim();
                if (ActionableConsequentVerbs.Any(v => after.StartsWith(v, StringComparison.Ordinal))) return true;
            }
            return false;
        }

        internal static bool IsDanglingCondition(string raw)
        {
            string s = (raw ?? "").Trim().TrimEnd('，', ',', '。', '、', ' ');
            if (s.Length < 3 || s.Contains("?") || s.Contains("？") || s.Contains("什么时候") ||
                s.EndsWith("吗", StringComparison.Ordinal) || s.EndsWith("呢", StringComparison.Ordinal))
                return false;

            // Check trailing subclause after comma if outer string isn't quoted.
            if (s.IndexOfAny(new[] { '"', '“', '「' }) < 0)
            {
                int lastComma = s.LastIndexOfAny(new[] { '，', ',', '；', ';' });
                if (lastComma > 0 && lastComma + 3 <= s.Length)
                {
                    string tail = s.Substring(lastComma + 1).Trim();
                    if (IsDanglingConditionCore(tail)) return true;
                }
            }
            return IsDanglingConditionCore(s);
        }

        static bool IsDanglingConditionCore(string s)
        {
            // Pattern 1: ends with temporal/conditional suffix without consequent.
            for (int i = 0; i < DanglingSuffixes.Length; i++)
            {
                if (s.EndsWith(DanglingSuffixes[i], StringComparison.Ordinal))
                {
                    string stem = s.Substring(0, s.Length - DanglingSuffixes[i].Length).Trim();
                    if (stem.Length >= 2 && !TitleOrQueryVerbLeads.Any(v => stem.StartsWith(v, StringComparison.Ordinal)))
                        return true;
                }
            }
            if (s.EndsWith("时", StringComparison.Ordinal) && s.Length >= 3)
            {
                for (int i = 0; i < CompoundShiNouns.Length; i++)
                    if (s.EndsWith(CompoundShiNouns[i], StringComparison.Ordinal)) return false;
                if (TitleOrQueryVerbLeads.Any(v => s.StartsWith(v, StringComparison.Ordinal))) return false;
                int opLen;
                if (HasConditionalOpener(s, out opLen) || s.Contains("出现") || s.Contains("完成") || s.Contains("加载") || s.Contains("下载") || s.Contains("变"))
                    return true;
            }
            // Pattern 2: starts with conditional opener but has no consequent.
            int openLen;
            if (HasConditionalOpener(s, out openLen))
            {
                string rest = s.Substring(openLen).Trim();
                if (rest.Length >= 2 && !HasConsequentClause(rest)) return true;
            }
            return false;
        }

        internal static bool IsConditionalFollowUp(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length < 6 || IsDanglingCondition(s)) return false;
            int openLen;
            if (HasConditionalOpener(s, out openLen))
                return HasConsequentClause(s.Substring(openLen));
            if (Regex.IsMatch(s, @"(?:画面出现|屏幕出现|下载完|加载完|变绿|变红|弹出).{0,12}(?:时候|之后|以后|时|就|再|，|,)"))
                return HasConsequentClause(s);
            return false;
        }

        // 0ms local merge when a valid consequent arrives after a held dangling condition.
        internal static string MergeDanglingConditionIfNeeded(string dangling, string followUp)
        {
            string d = (dangling ?? "").Trim().TrimEnd('，', ',', '。');
            string f = (followUp ?? "").Trim();
            if (d.Length == 0 || f.Length == 0) return null;
            if (IsPureExclamation(f) || SpeechReleaseGate.IsPoliteOrLiveStop(f) || Utterance.Refusal(f) || Utterance.IsQuestion(f))
                return null;
            // Reject unrelated standalone app opens or searches without a linker ("就"/"再"/"帮我").
            bool hasLinker = f.StartsWith("就", StringComparison.Ordinal) || f.StartsWith("再", StringComparison.Ordinal) ||
                f.StartsWith("便", StringComparison.Ordinal) || f.StartsWith("立刻", StringComparison.Ordinal) ||
                f.StartsWith("马上", StringComparison.Ordinal) || f.StartsWith("帮我", StringComparison.Ordinal);
            if (!hasLinker && (PanelController.OpenRequest(f) != null || Regex.IsMatch(f, @"^(?:搜索|搜一下|查一下)")))
                return null;
            if (hasLinker || ActionableConsequentVerbs.Any(v => f.IndexOf(v, StringComparison.Ordinal) >= 0))
                return d + "，" + f;
            return null;
        }
    }

    // Streaming ASR cursor with 2-repeat early clause split, tail retention,
    // cross-segment negation window (1.5s), and release prefix deduplication (v0.6.5).
    internal sealed class TranscriptCursor
    {
        internal const double CrossSegmentNegationWindowSeconds = 1.5;

        string lastCandidate = "";
        int repeatedCount;
        string consumedPrefix = "";
        string consumedReleasePrefix = "";
        DateTime lastCommittedNegationUtc = DateTime.MinValue;
        bool negationPoisoned;

        static readonly string[] ConditionalOpeners = { "等到", "如果", "画面", "屏幕", "出现", "一旦", "只要", "当", "等" };
        static readonly string[] SplitConnectors = { "然后", "接着", "并且", "同时", "之后" };
        static readonly string[] IrreversibleCjk = {
            "发送", "发给", "发消息", "发邮件", "转发", "输入", "回复", "提交", "发布",
            "删除", "删掉", "移到废纸篓", "清空", "支付", "付款", "结算", "转账", "关闭", "关掉", "退出", "卸载", "格式化", "注销", "关机", "重启"
        };
        static readonly Regex IrreversibleAscii = new Regex(
            @"\b(?:send|delete|remove|submit|publish|pay|purchase|close|quit|uninstall|transfer)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public bool IsNegationPoisoned { get { return negationPoisoned; } }
        public string LiveRemainder { get; private set; }

        public TranscriptCursor() { LiveRemainder = ""; }

        public void Reset()
        {
            lastCandidate = "";
            repeatedCount = 0;
            consumedPrefix = "";
            consumedReleasePrefix = "";
            negationPoisoned = false;
            LiveRemainder = "";
        }

        public bool IsInCrossSegmentNegationWindow(DateTime nowUtc)
        {
            return lastCommittedNegationUtc != DateTime.MinValue &&
                (nowUtc - lastCommittedNegationUtc).TotalSeconds <= CrossSegmentNegationWindowSeconds;
        }

        public void RecordPartial(string partial, DateTime nowUtc)
        {
            if (SpeechReleaseGate.ContainsReleaseNegation(partial) || SpeechReleaseGate.EndsWithDanglingNegation(partial))
            {
                negationPoisoned = true;
                lastCommittedNegationUtc = nowUtc;
            }
        }

        public void MarkReleaseConsumed(string releasePrefix)
        {
            consumedReleasePrefix = (releasePrefix ?? "").Trim();
        }

        public string StripConsumedReleaseFromFinal(string finalText)
        {
            string s = (finalText ?? "").Trim();
            if (String.IsNullOrEmpty(consumedReleasePrefix) || s.Length == 0) return s;
            var split = SpeechReleaseGate.SplitRelease(s, true);
            if (split != null) return split.Remainder;
            if (s.StartsWith(consumedReleasePrefix, StringComparison.OrdinalIgnoreCase))
                return s.Substring(consumedReleasePrefix.Length).TrimStart(' ', '，', ',', '。', '！', '!', '了', '吧', '儿', '里');
            return s;
        }

        // Attempts 2-repeat early clause split on streaming ASR partials, keeping uncommitted tail in LiveRemainder.
        public string TryEarlySplit(string fullPartial, DateTime nowUtc)
        {
            string raw = (fullPartial ?? "").Trim();
            RecordPartial(raw, nowUtc);
            if (consumedPrefix.Length > 0 && raw.StartsWith(consumedPrefix, StringComparison.Ordinal))
                raw = raw.Substring(consumedPrefix.Length).TrimStart(' ', '，', ',', '。', '！', '!', '；', ';');
            LiveRemainder = raw;
            if (raw.Length < 6) { lastCandidate = ""; repeatedCount = 0; return null; }

            string lead = FindSafeSplitLead(raw);
            if (lead == null) { lastCandidate = ""; repeatedCount = 0; return null; }
            if (lead == lastCandidate) repeatedCount++;
            else { lastCandidate = lead; repeatedCount = 1; }
            if (repeatedCount < 2) return null;

            int cutIdx = raw.IndexOf(lead, StringComparison.Ordinal);
            if (cutIdx < 0) return null;
            string consumed = raw.Substring(0, cutIdx + lead.Length);
            consumedPrefix = consumedPrefix.Length == 0 ? consumed : (consumedPrefix + consumed);
            LiveRemainder = raw.Substring(cutIdx + lead.Length).TrimStart(' ', '，', ',', '。', '！', '!', '；', ';');
            lastCandidate = "";
            repeatedCount = 0;
            return lead;
        }

        static string FindSafeSplitLead(string text)
        {
            int puncIdx = text.IndexOfAny(new[] { '，', ',', '。', '！', '!', '？', '?', '；', ';' });
            if (puncIdx < 3 || puncIdx + 2 >= text.Length) return null;
            string piece = text.Substring(0, puncIdx).Trim();
            string following = text.Substring(puncIdx + 1).Trim();
            if (piece.Length < 3 || following.Length < 2) return null;

            // Block irreversible or dangling or correction leads.
            for (int i = 0; i < IrreversibleCjk.Length; i++)
                if (piece.IndexOf(IrreversibleCjk[i], StringComparison.Ordinal) >= 0) return null;
            if (IrreversibleAscii.IsMatch(piece)) return null;
            if (SpeechConditionGuard.IsCorrectionIntent(piece) || SpeechConditionGuard.IsDanglingCondition(piece))
                return null;

            // Check following clause is not stop/correction and starts with valid connector or guarded conditional opener.
            if (SpeechReleaseGate.IsPoliteOrLiveStop(following) || SpeechConditionGuard.IsCorrectionIntent(following))
                return null;
            foreach (string c in SplitConnectors)
                if (following.StartsWith(c, StringComparison.Ordinal)) return piece;
            foreach (string op in ConditionalOpeners)
            {
                if (!following.StartsWith(op, StringComparison.Ordinal)) continue;
                if (op == "等")
                {
                    if (following.Length < 2 || following == "等一" ||
                        following.StartsWith("等一下", StringComparison.Ordinal) ||
                        following.StartsWith("等等", StringComparison.Ordinal) ||
                        following.StartsWith("等会", StringComparison.Ordinal) ||
                        following.StartsWith("等一会", StringComparison.Ordinal) ||
                        following.StartsWith("等我", StringComparison.Ordinal))
                        return null;
                }
                else if (op == "当")
                {
                    if (following.Length < 2) return null;
                    string[] badDang = { "当然", "当作", "当成", "当做", "当前", "当时", "当下", "当心", "当天", "当地", "当年", "当场" };
                    for (int i = 0; i < badDang.Length; i++)
                        if (following.StartsWith(badDang[i], StringComparison.Ordinal)) return null;
                }
                else if (op == "如果")
                {
                    if (following.Length < 3) return null;
                    string[] badIfStart = { "如果没", "如果不", "如果别", "如果无", "如果不能", "如果不行" };
                    string[] badIfIn = { "先别", "算了", "不要", "取消", "别放", "别播" };
                    for (int i = 0; i < badIfStart.Length; i++)
                        if (following.StartsWith(badIfStart[i], StringComparison.Ordinal)) return null;
                    for (int i = 0; i < badIfIn.Length; i++)
                        if (following.IndexOf(badIfIn[i], StringComparison.Ordinal) >= 0) return null;
                }
                return piece;
            }
            return null;
        }
    }

    // ==================== 7. Production Talk-While-Acting Early Clause Coordinator (P0-B) ====================
    internal enum EarlyClauseAction { None, Prepare, Execute, Cancel }

    internal sealed class EarlyClauseDecision
    {
        public EarlyClauseAction Action;
        public string Clause = "";
    }

    internal sealed class EarlyFinalResolution
    {
        public bool WasDispatched;
        public bool MustCancelEarly;
        public string DispatchedClause = "";
        public string DispatchedRoute = "";
        public string Remainder = "";
    }

    // Tracks streaming partial stability per turnSerial so a verified, reversible
    // leading clause can start read-only prep on the 1st match and execute at most
    // once on the 2nd consecutive stable match, while any revision/negation/stop
    // cancels immediately and poisons the rest of the turn.
    internal sealed class EarlyClauseCoordinator
    {
        static readonly string[] LeadingTailConnectors = { "然后", "接着", "并且", "同时", "之后", "再", "并" };

        int turnSerial = -1;
        string candidate = "";
        int stableCount;
        bool prepared;
        bool dispatched;
        bool cancelled;
        string dispatchedClause = "";
        string dispatchedRoute = "";
        string dispatchedSummary = "";

        public bool IsActiveForTurn(int currentTurnSerial)
        {
            return turnSerial == currentTurnSerial && dispatched && !cancelled;
        }

        public string DispatchedClause { get { return dispatchedClause; } }
        public string DispatchedRoute { get { return dispatchedRoute; } }
        public string DispatchedSummary { get { return dispatchedSummary; } }

        public void Reset(int newTurnSerial)
        {
            turnSerial = newTurnSerial;
            candidate = "";
            stableCount = 0;
            prepared = false;
            dispatched = false;
            cancelled = false;
            dispatchedClause = "";
            dispatchedRoute = "";
            dispatchedSummary = "";
        }

        public void MarkDispatched(string route, string summary = "")
        {
            dispatchedRoute = route ?? "";
            dispatchedSummary = summary ?? "";
        }

        public void MarkCancelled()
        {
            cancelled = true;
            candidate = "";
            stableCount = 0;
        }

        static bool HasCancellationOrRevision(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            return SpokenRevision.PauseNow(text) ||
                SpokenRevision.Changed(text) ||
                Utterance.Refusal(text) ||
                SkydiveVoice.IsStopCommand(text) ||
                SpeechReleaseGate.IsPoliteOrLiveStop(text) ||
                SpeechReleaseGate.ContainsReleaseNegation(text) ||
                SpeechConditionGuard.IsCorrectionIntent(text) ||
                SpeechConditionGuard.IsIncompleteCorrectionStub(text);
        }

        public EarlyClauseDecision ObservePartial(string partial, int currentTurnSerial, bool allowAction,
            DateTime nowUtc, TranscriptCursor cursor = null)
        {
            if (currentTurnSerial != turnSerial) Reset(currentTurnSerial);
            string raw = (partial ?? "").Trim();
            if (raw.Length == 0) return new EarlyClauseDecision { Action = EarlyClauseAction.None };

            if (HasCancellationOrRevision(raw))
            {
                bool hadWork = prepared || dispatched;
                MarkCancelled();
                return new EarlyClauseDecision { Action = hadWork ? EarlyClauseAction.Cancel : EarlyClauseAction.None };
            }

            if (cancelled || dispatched)
                return new EarlyClauseDecision { Action = EarlyClauseAction.None };
            if (!allowAction)
                return new EarlyClauseDecision { Action = EarlyClauseAction.None };
            if (cursor != null && cursor.IsNegationPoisoned)
                return new EarlyClauseDecision { Action = EarlyClauseAction.None };

            string lead = LiveEarlyClauseGate.SafeLeadingClause(raw);
            if (lead == null || SpeechConditionGuard.IsDanglingCondition(lead))
            {
                candidate = "";
                stableCount = 0;
                return new EarlyClauseDecision { Action = EarlyClauseAction.None };
            }

            if (String.Equals(lead, candidate, StringComparison.Ordinal))
                stableCount++;
            else
            {
                candidate = lead;
                stableCount = 1;
            }

            if (stableCount == 1)
            {
                prepared = true;
                return new EarlyClauseDecision { Action = EarlyClauseAction.Prepare, Clause = lead };
            }

            dispatched = true;
            dispatchedClause = lead;
            return new EarlyClauseDecision { Action = EarlyClauseAction.Execute, Clause = lead };
        }

        public EarlyFinalResolution ConsumeFinal(string finalText, int currentTurnSerial)
        {
            var res = new EarlyFinalResolution();
            if (currentTurnSerial != turnSerial || !dispatched)
            {
                Reset(currentTurnSerial);
                return res;
            }

            res.WasDispatched = true;
            res.DispatchedClause = dispatchedClause;
            res.DispatchedRoute = dispatchedRoute;

            string raw = (finalText ?? "").Trim();
            if (cancelled || raw.Length == 0 || HasCancellationOrRevision(raw))
            {
                res.MustCancelEarly = true;
                Reset(currentTurnSerial);
                return res;
            }

            string remainder;
            if (!TryStripLeadingClause(raw, dispatchedClause, out remainder))
            {
                res.MustCancelEarly = true;
                Reset(currentTurnSerial);
                return res;
            }

            res.Remainder = remainder;
            Reset(currentTurnSerial);
            return res;
        }

        internal static bool TryStripLeadingClause(string fullText, string leadClause, out string remainder)
        {
            remainder = "";
            string full = (fullText ?? "").Trim();
            string lead = (leadClause ?? "").Trim();
            if (full.Length == 0 || lead.Length == 0) return false;

            string compactFull = Regex.Replace(full, @"[\s，,。！？!?；;、]+", "");
            string compactLead = Regex.Replace(lead, @"[\s，,。！？!?；;、]+", "");
            if (compactLead.Length == 0 || !compactFull.StartsWith(compactLead, StringComparison.OrdinalIgnoreCase))
                return false;

            // Advance through fullText matching the non-punctuation characters of leadClause.
            int matched = 0;
            int cutPos = 0;
            for (int i = 0; i < full.Length && matched < compactLead.Length; i++)
            {
                char c = full[i];
                if (" \t\r\n，,。！？!?；;、".IndexOf(c) >= 0) { cutPos = i + 1; continue; }
                if (Char.ToLowerInvariant(c) != Char.ToLowerInvariant(compactLead[matched])) return false;
                matched++;
                cutPos = i + 1;
            }
            if (matched != compactLead.Length) return false;

            string tail = full.Substring(cutPos).TrimStart(' ', '\t', '，', ',', '。', '！', '!', '；', ';', '、');
            for (int i = 0; i < LeadingTailConnectors.Length; i++)
            {
                string conn = LeadingTailConnectors[i];
                if (tail.StartsWith(conn, StringComparison.Ordinal))
                {
                    tail = tail.Substring(conn.Length).TrimStart(' ', '\t', '，', ',', '。', '！', '!', '；', ';', '、');
                    break;
                }
            }
            remainder = tail.Trim();
            return true;
        }
    }
}
