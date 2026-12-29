using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace KoePilot.Windows
{
    // Option A append-only shared vision KV session (ported from macOS AirCue
    // v0.6.0 SharedVisionKVSession):
    // - Message 0 (system prompt) is immutable for a signature.
    // - Committed history turns are compact text-only increments; only the
    //   trailing user probe carries the live frame.
    // - Turn count is compacted block-wise with a compact archived summary.
    internal sealed class SharedVisionKVSession
    {
        internal sealed class Turn
        {
            public string Role = "";
            public string Text = "";
            public string StepTag = "";
        }

        const int MaxTurnsBeforeCompaction = 24;
        const int KeepTailTurnsAfterCompaction = 12;
        const int MaxArchivedSnippets = 40;
        const int MaxSnippetChars = 180;
        const int MaxUserChars = 1200;
        const int MaxAssistantChars = 4000;

        readonly object gate = new object();
        readonly List<Turn> turns = new List<Turn>();
        readonly List<string> archived = new List<string>();
        string signature = "", systemPrompt = "";
        int prefixEpoch;

        internal int TurnCount { get { lock (gate) return turns.Count; } }
        internal int ArchivedCount { get { lock (gate) return archived.Count; } }
        internal int PrefixEpoch { get { lock (gate) return prefixEpoch; } }
        internal string SystemPrompt { get { lock (gate) return systemPrompt; } }

        internal static string SignatureFor(Uri url, string model, string prompt, CoordinateSpace coordSpace = CoordinateSpace.Norm1000)
        {
            return (url == null ? "" : url.AbsoluteUri) + "|" + (model ?? "") + "|" +
                ((int)coordSpace) + "|" + (prompt ?? "").Length + "|" + StableHash(prompt ?? "");
        }

        static string StableHash(string text)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in text)
                {
                    hash ^= c;
                    hash *= 16777619;
                }
                return hash.ToString("x8");
            }
        }

        internal void Reset()
        {
            lock (gate)
            {
                turns.Clear();
                archived.Clear();
                signature = "";
                systemPrompt = "";
                prefixEpoch++;
            }
        }

        void EnsurePromptLocked(string prompt, string sig)
        {
            if (signature == sig && systemPrompt == prompt && systemPrompt.Length > 0) return;
            signature = sig;
            systemPrompt = prompt ?? "";
            turns.Clear();
            archived.Clear();
            prefixEpoch++;
        }

        // Build append-only Chat Completions messages.
        // Message 0 (system prompt) is byte-identical across turns. Ephemeral extraImages
        // (e.g. voice-onset temporal keyframes with custom labels) and previousImage are
        // attached ONLY to the trailing user probe and never committed into history turns.
        internal object[] BuildChatMessages(string prompt, string sig, string userText, byte[] jpeg,
            byte[][] extraImages = null, string[] extraImageLabels = null, byte[] previousImage = null)
        {
            lock (gate)
            {
                EnsurePromptLocked(prompt, sig);
                var list = new List<object>();
                list.Add(new { role = "system", content = systemPrompt });
                foreach (var turn in turns)
                    list.Add(new { role = turn.Role, content = turn.Text });
                if (turns.Count > 0 && turns[turns.Count - 1].Role == "user")
                    list.Add(new { role = "assistant", content = "(interrupted before reply)" });
                bool hasExtra = extraImages != null && extraImages.Length > 0;
                bool hasPrev = previousImage != null && previousImage.Length > 0;
                if (!hasExtra && !hasPrev)
                {
                    list.Add(new {
                        role = "user",
                        content = new object[] {
                            new { type = "text", text = userText ?? "" },
                            new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) } }
                        }
                    });
                }
                else
                {
                    var parts = new List<object>();
                    parts.Add(new { type = "text", text = userText ?? "" });
                    if (hasExtra)
                    {
                        for (int i = 0; i < extraImages.Length; i++)
                        {
                            string lbl = (extraImageLabels != null && i < extraImageLabels.Length && !String.IsNullOrWhiteSpace(extraImageLabels[i]))
                                ? extraImageLabels[i].Trim()
                                : ("【回顾历史参考帧 #" + (i + 1) + "】");
                            parts.Add(new { type = "text", text = lbl });
                            parts.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(extraImages[i]) } });
                        }
                    }
                    if (hasPrev)
                    {
                        parts.Add(new { type = "text", text = "【上一步参考画面】" });
                        parts.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(previousImage) } });
                    }
                    parts.Add(new { type = "text", text = "【当前最新画面（请以此帧坐标为准）】" });
                    parts.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) } });
                    list.Add(new { role = "user", content = parts.ToArray() });
                }
                return list.ToArray();
            }
        }

        // Ported from macOS v0.6.2/Wave 5/v0.6.5 ModelClient.incrementalKVContext:
        // preserves trailing execution records AND contiguous preceding reflection,
        // blocked-repeat, dead-zone, arithmetic veto, and toggle-warning directives.
        static readonly string[] ExecutionPrefixes = {
            "第", "执行前", "控件", "上次", "已执行", "已提交", "[EXECUTED"
        };
        static readonly string[] ReflectionPrefixes = {
            "【阶段质检", "【停滞破局", "【命令连败破局质检", "【质检建议", "【逐项清单",
            "【无效落点禁区", "【重复拦截", "【结果核验", "[BLOCKED", "【状态核对提醒",
            "【红十字落点", "【输出截断自动恢复", "【R2 发送前核对", "【跨轮延续上下文",
            "【开口瞬间时间轴关键帧回溯", "【语音实时松手"
        };

        internal static string IncrementalContext(IList<string> historyLines)
        {
            if (historyLines == null || historyLines.Count == 0) return "";
            int anchor = -1;
            for (int i = historyLines.Count - 1; i >= 0; i--)
            {
                string line = (historyLines[i] ?? "").Trim();
                if (StartsWithAny(line, ExecutionPrefixes)) { anchor = i; break; }
            }
            if (anchor < 0)
            {
                for (int i = historyLines.Count - 1; i >= 0; i--)
                {
                    string line = (historyLines[i] ?? "").Trim();
                    if (StartsWithAny(line, ReflectionPrefixes)) { anchor = i; break; }
                }
            }
            if (anchor < 0) return String.Join("\n", historyLines.Skip(Math.Max(0, historyLines.Count - 4)).ToArray());
            int start = anchor;
            while (start > 0 && StartsWithAny((historyLines[start - 1] ?? "").Trim(), ReflectionPrefixes))
                start--;
            var slice = new List<string>();
            for (int i = start; i < historyLines.Count; i++)
                if (!String.IsNullOrWhiteSpace(historyLines[i])) slice.Add(historyLines[i]);
            return String.Join("\n", slice.ToArray());
        }

        static bool StartsWithAny(string line, string[] prefixes)
        {
            for (int i = 0; i < prefixes.Length; i++)
                if (line.StartsWith(prefixes[i], StringComparison.Ordinal)) return true;
            return false;
        }

        internal bool Commit(string sig, string userText, string assistantReply, string stepTag = "")
        {
            lock (gate)
            {
                if (signature != sig) return false;
                if (turns.Count > 0 && turns[turns.Count - 1].Role == "user")
                    turns.Add(new Turn { Role = "assistant", Text = "(interrupted before reply)", StepTag = "interrupted" });
                turns.Add(new Turn { Role = "user", Text = Limit(userText ?? "", MaxUserChars), StepTag = stepTag ?? "" });
                string clean = StripThinkingBlocks(assistantReply);
                turns.Add(new Turn {
                    Role = "assistant",
                    Text = Limit(clean.Length == 0 ? "(no reply)" : clean, MaxAssistantChars),
                    StepTag = stepTag ?? ""
                });
                CompactIfNeededLocked();
                return true;
            }
        }

        internal bool RecordLosslessInterrupt(string note)
        {
            lock (gate)
            {
                if (String.IsNullOrEmpty(signature)) return false;
                return RecordLosslessInterrupt(note, signature);
            }
        }

        // Keep strict user/assistant alternation if a job is interrupted before
        // the model answered, without discarding the already-dispatched history.
        internal bool RecordLosslessInterrupt(string note, string sig)
        {
            lock (gate)
            {
                if (signature != sig) return false;
                string clean = (note ?? "").Trim();
                if (clean.Length == 0) return false;
                if (turns.Count > 0 && turns[turns.Count - 1].Role == "user")
                    turns.Add(new Turn { Role = "assistant", Text = "# interrupted: " + Limit(clean, 300), StepTag = "interrupted" });
                else
                {
                    turns.Add(new Turn { Role = "user", Text = "[实时打断] " + Limit(clean, 300), StepTag = "interrupted" });
                    turns.Add(new Turn { Role = "assistant", Text = "已收到打断，停止未派发动作，不重复已生效操作。", StepTag = "interrupted_ack" });
                }
                return true;
            }
        }

        void CompactIfNeededLocked()
        {
            if (turns.Count <= MaxTurnsBeforeCompaction) return;
            bool hasSummary = turns.Count >= 2 &&
                turns[0].StepTag == "compaction_summary_user" &&
                turns[1].StepTag == "compaction_summary_assistant";
            int effectiveCount = turns.Count - (hasSummary ? 2 : 0);
            int actualDrop = ((effectiveCount - KeepTailTurnsAfterCompaction) / 2) * 2;
            if (actualDrop < 2 || actualDrop >= effectiveCount) return;
            if (hasSummary) turns.RemoveRange(0, 2);
            var evicted = turns.GetRange(0, actualDrop);
            turns.RemoveRange(0, actualDrop);
            foreach (var turn in evicted)
            {
                string compactLine = StripThinkingBlocks(turn.Text).Replace('\n', ' ').Replace('\r', ' ').Trim();
                archived.Add(Limit("(" + turn.Role + "): " + compactLine, MaxSnippetChars));
            }
            if (archived.Count > MaxArchivedSnippets)
                archived.RemoveRange(0, archived.Count - MaxArchivedSnippets);
            string summaryText = "[较早步骤压缩摘要]\n" + String.Join("\n", archived.ToArray());
            turns.Insert(0, new Turn { Role = "assistant", Text = "已了解较早步骤摘要，继续基于最新画面推进。", StepTag = "compaction_summary_assistant" });
            turns.Insert(0, new Turn { Role = "user", Text = summaryText, StepTag = "compaction_summary_user" });
            prefixEpoch++;
        }

        static string Limit(string value, int max)
        {
            if (value == null) return "";
            return value.Length <= max ? value : value.Substring(0, max);
        }

        internal static string StripThinkingBlocks(string raw)
        {
            string text = raw ?? "";
            while (true)
            {
                int start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                if (start < 0) break;
                int end = text.IndexOf("</think>", start + 7, StringComparison.OrdinalIgnoreCase);
                if (end < 0) { text = text.Substring(0, start); break; }
                text = text.Remove(start, end + 8 - start);
            }
            return text.Trim();
        }
    }
}
