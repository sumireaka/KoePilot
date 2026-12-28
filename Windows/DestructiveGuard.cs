using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace KoePilot.Windows
{
    internal enum CloseTarget
    {
        Tab,
        Window,
        App
    }

    internal sealed class DestructiveSnapshot
    {
        public uint Pid;
        public string ProcessName = "";
        public IntPtr Window;
        public string Title = "";
        public string AppName = "";

        public bool SameTarget(DestructiveSnapshot other, CloseTarget target)
        {
            if (other == null || Pid == 0 || Pid != other.Pid) return false;
            if (!String.Equals(ProcessName, other.ProcessName, StringComparison.OrdinalIgnoreCase)) return false;
            switch (target)
            {
                case CloseTarget.App:
                    return true;
                case CloseTarget.Window:
                    return Window != IntPtr.Zero && Window == other.Window;
                case CloseTarget.Tab:
                    return Window != IntPtr.Zero && Window == other.Window &&
                        !String.IsNullOrEmpty(Title) && String.Equals(Title, other.Title, StringComparison.Ordinal);
                default:
                    return Window == other.Window;
            }
        }
    }

    internal sealed class DestructiveRecord
    {
        public CloseTarget Target;
        public DestructiveSnapshot Before;
        public bool Verified;
        public int? VoiceEpoch;
        public long SpeechStartedMs;
        public long CompletedMs;
        public DateTime CompletedAt;
    }

    internal enum DestructiveDecisionKind
    {
        Allow,
        BlockDuplicateTurn,
        BlockCausalCascade
    }

    internal sealed class DestructiveDecision
    {
        public DestructiveDecisionKind Kind;
        public string Reason = "";
    }

    // Causal idempotency guard shared by Live, voice, and autonomous loops for close/quit actions.
    // Ported from AirCue macOS v0.3.1 DestructiveGuard.swift.
    internal sealed class DestructiveGuard
    {
        public const long CausalReactionWindowMs = 800;

        public DestructiveRecord LastClose { get; private set; }

        public void Reset()
        {
            LastClose = null;
        }

        public void RecordClose(CloseTarget target, DestructiveSnapshot before, bool verified,
            int? voiceEpoch, long speechStartedMs, long completedMs, DateTime? completedAt = null)
        {
            LastClose = new DestructiveRecord {
                Target = target,
                Before = before,
                Verified = verified,
                VoiceEpoch = voiceEpoch,
                SpeechStartedMs = speechStartedMs,
                CompletedMs = completedMs,
                CompletedAt = completedAt ?? DateTime.UtcNow
            };
        }

        public DestructiveDecision EvaluateClose(CloseTarget target, DestructiveSnapshot currentTarget,
            bool named, string utterance, int? voiceEpoch, long speechStartedMs,
            long reactionWindowMs = CausalReactionWindowMs)
        {
            if (LastClose == null || !LastClose.Verified)
                return new DestructiveDecision { Kind = DestructiveDecisionKind.Allow };

            // Physical liveness first: if the exact previous target is still alive/open, never block a retry.
            if (currentTarget != null && currentTarget.SameTarget(LastClose.Before, LastClose.Target))
                return new DestructiveDecision { Kind = DestructiveDecisionKind.Allow };

            // Hard cap = 1 verified close per single speech turn unless explicit batch / multi-app progression.
            if (voiceEpoch.HasValue && LastClose.VoiceEpoch == voiceEpoch && !IsBatchDestructive(utterance))
            {
                bool explicitDifferentApp = named && currentTarget != null &&
                    !String.Equals(currentTarget.ProcessName, LastClose.Before.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                    HasExplicitRepeatOrBatch(utterance);
                if (!explicitDifferentApp)
                {
                    return new DestructiveDecision {
                        Kind = DestructiveDecisionKind.BlockDuplicateTurn,
                        Reason = "本轮语音已关闭目标窗口或页面，已拦截重复关闭。"
                    };
                }
            }

            if (HasExplicitRepeatOrBatch(utterance))
                return new DestructiveDecision { Kind = DestructiveDecisionKind.Allow };

            // Causal cascade guard: block accidental close of newly exposed window/tab if user began
            // speaking before visually perceiving that the prior close had finished.
            bool sameAppOrGeneric = !named || currentTarget == null ||
                String.Equals(currentTarget.ProcessName, LastClose.Before.ProcessName, StringComparison.OrdinalIgnoreCase);
            if (sameAppOrGeneric && speechStartedMs <= LastClose.CompletedMs + reactionWindowMs)
            {
                string exposed = currentTarget != null && !String.IsNullOrEmpty(currentTarget.AppName)
                    ? currentTarget.AppName : "当前窗口";
                return new DestructiveDecision {
                    Kind = DestructiveDecisionKind.BlockCausalCascade,
                    Reason = "刚才的窗口或页面已经关闭，当前新露出的「" + exposed + "」已保留；如也要关闭它请再说一次。"
                };
            }

            return new DestructiveDecision { Kind = DestructiveDecisionKind.Allow };
        }

        public string SummaryForModel(DateTime? nowUtc = null)
        {
            if (LastClose == null || LastClose.Before == null) return "";
            double age = ((nowUtc ?? DateTime.UtcNow) - LastClose.CompletedAt).TotalSeconds;
            if (age < 0 || age > 20) return "";
            string ageText = age.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            string title = (LastClose.Before.Title ?? "").Trim();
            if (title.Length > 36) title = title.Substring(0, 36);
            string titlePart = title.Length == 0 ? "" : "「" + title + "」";
            string targetDesc = DescribeTarget(LastClose.Target);
            if (LastClose.Verified)
            {
                return "最近关闭回执：" + ageText + "秒前已核实完成" + targetDesc + "（" + LastClose.Before.AppName + titlePart +
                    "）；若原目标已不在屏幕上且用户只是催促上一句，切勿误关新露出的页面/窗口；若用户看到新画面后要求关闭新页面，则正常调用 close。";
            }
            return "最近关闭回执：" + ageText + "秒前尝试" + targetDesc + "（" + LastClose.Before.AppName + titlePart +
                "）未确认关闭；若原窗口仍在屏幕上且用户重说关闭，请立即重试 close。";
        }

        public static string DescribeTarget(CloseTarget target)
        {
            switch (target)
            {
                case CloseTarget.Tab: return "关闭标签页";
                case CloseTarget.App: return "退出应用";
                default: return "关闭窗口";
            }
        }

        public static bool TryParseTarget(string raw, out CloseTarget target)
        {
            string norm = (raw ?? "").Trim().ToLowerInvariant();
            if (norm == "tab") { target = CloseTarget.Tab; return true; }
            if (norm == "window") { target = CloseTarget.Window; return true; }
            if (norm == "app") { target = CloseTarget.App; return true; }
            target = CloseTarget.Window;
            return false;
        }

        static readonly string[] RepeatOrBatchMarkers = {
            "再关", "再退", "再删", "又关", "继续关", "继续删",
            "下一个", "另一个", "再一个", "再关一个", "再删一个",
            "全部", "所有", "全都", "一起", "依次", "批量",
            "两个", "三个", "四个", "五个", "2个", "3个", "两页", "三页", "几个", "多个", "多关"
        };

        static readonly string[] BatchMarkers = {
            "全部", "所有", "全都", "批量", "依次",
            "两个", "三个", "四个", "五个", "2个", "3个", "两页", "三页", "几个", "多个"
        };

        public static bool HasExplicitRepeatOrBatch(string text)
        {
            string stripped = StripQuotedSegments(text ?? "");
            return RepeatOrBatchMarkers.Any(m => stripped.Contains(m));
        }

        public static bool IsBatchDestructive(string text)
        {
            string stripped = StripQuotedSegments(text ?? "");
            return BatchMarkers.Any(m => stripped.Contains(m));
        }

        public static string CollapseStutteredVerbs(string raw)
        {
            if (String.IsNullOrEmpty(raw) || ContainsQuote(raw) || IsBatchDestructive(raw)) return raw ?? "";
            string[][] groups = {
                new[] { "关闭", "关掉", "关了", "关上", "关一下" },
                new[] { "退出", "退出一下" },
                new[] { "删除", "删掉", "删了", "删一下" }
            };
            string[] fillers = { "呃", "嗯", "那个", "就是" };
            string text = raw;
            for (int pass = 0; pass < 6; pass++)
            {
                bool changed = false;
                foreach (var group in groups)
                {
                    foreach (var first in group)
                    {
                        int searchStart = 0;
                        while (searchStart < text.Length)
                        {
                            int r1 = text.IndexOf(first, searchStart, StringComparison.Ordinal);
                            if (r1 < 0) break;
                            int cursor = r1 + first.Length;
                            while (cursor < text.Length)
                            {
                                char ch = text[cursor];
                                if (Char.IsWhiteSpace(ch) || ch == '，' || ch == ',' || ch == '、' || ch == '…')
                                {
                                    cursor++;
                                    continue;
                                }
                                string matchedFiller = fillers.FirstOrDefault(f => StartsWithAt(text, cursor, f));
                                if (matchedFiller != null)
                                {
                                    cursor += matchedFiller.Length;
                                    continue;
                                }
                                break;
                            }
                            string second = group.FirstOrDefault(g => StartsWithAt(text, cursor, g));
                            if (second != null)
                            {
                                text = text.Substring(0, r1) + second + text.Substring(cursor + second.Length);
                                changed = true;
                                break;
                            }
                            searchStart = r1 + first.Length;
                        }
                        if (changed) break;
                    }
                    if (changed) break;
                }
                if (!changed) break;
            }
            return text;
        }

        static bool StartsWithAt(string text, int index, string prefix)
        {
            if (index + prefix.Length > text.Length) return false;
            return String.Compare(text, index, prefix, 0, prefix.Length, StringComparison.Ordinal) == 0;
        }

        static bool ContainsQuote(string text)
        {
            return text.IndexOfAny(new[] { '"', '\'', '“', '”', '‘', '’', '「', '」' }) >= 0;
        }

        static string StripQuotedSegments(string text)
        {
            if (!ContainsQuote(text)) return text;
            var sb = new StringBuilder(text.Length);
            char close = '\0';
            foreach (char ch in text)
            {
                if (close != '\0')
                {
                    if (ch == close) close = '\0';
                    continue;
                }
                if (ch == '"') close = '"';
                else if (ch == '\'') close = '\'';
                else if (ch == '“') close = '”';
                else if (ch == '‘') close = '’';
                else if (ch == '「') close = '」';
                else sb.Append(ch);
            }
            return sb.ToString();
        }
    }
}
