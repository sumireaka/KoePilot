using System;
using System.Collections.Generic;
using System.Text;

namespace KoePilot.Windows
{
    internal enum ThinkingLevel
    {
        Off = 0,
        Low = 1,
        Medium = 2,
        High = 3
    }

    internal enum ThinkingParameterStyle
    {
        None = 0,
        EnableThinking = 1,
        ThinkingObject = 2,
        ReasoningEffort = 3
    }

    // Single source of truth for multi-vendor thinking/CoT wire parameters,
    // streaming <think> splitting, and Think Rescue follow-up construction.
    internal static class ThinkingPolicy
    {
        internal const int MaxReasoningChars = 65536;
        internal const int RescueReasoningTailChars = 1800;
        internal const string RescuePrompt =
            "推理已达上限，请立即停止思考，直接输出最终合法 JSON。";

        static string ModelLeaf(string rawModelId)
        {
            string m = (rawModelId ?? "").Trim().ToLowerInvariant();
            int slash = m.LastIndexOf('/');
            return slash >= 0 && slash + 1 < m.Length ? m.Substring(slash + 1) : m;
        }

        internal static ThinkingParameterStyle InferStyle(Uri url, string rawModelId)
        {
            string host = url == null ? "" : url.Host.ToLowerInvariant();
            string m = (rawModelId ?? "").Trim().ToLowerInvariant();
            string leaf = ModelLeaf(rawModelId);

            if (host.Contains("aliyuncs.com") ||
                leaf.StartsWith("qwen3", StringComparison.Ordinal) ||
                leaf.StartsWith("qwen4", StringComparison.Ordinal) ||
                leaf.StartsWith("qwen-vl", StringComparison.Ordinal) ||
                leaf.StartsWith("qwq", StringComparison.Ordinal) ||
                leaf.StartsWith("qvq", StringComparison.Ordinal))
                return ThinkingParameterStyle.EnableThinking;

            if (host.Contains("volces.com") ||
                host.Contains("bigmodel.cn") ||
                host.Contains("z.ai") ||
                host.Contains("moonshot.cn") ||
                host.Contains("moonshot.ai") ||
                m.Contains("doubao") ||
                leaf.StartsWith("glm-4.5", StringComparison.Ordinal) ||
                leaf.StartsWith("glm-4.6", StringComparison.Ordinal) ||
                leaf.StartsWith("glm-4.7", StringComparison.Ordinal) ||
                leaf.StartsWith("glm-5", StringComparison.Ordinal) ||
                leaf.StartsWith("glm-z", StringComparison.Ordinal))
                return ThinkingParameterStyle.ThinkingObject;

            if (leaf.StartsWith("gpt-5", StringComparison.Ordinal) ||
                leaf.StartsWith("o1", StringComparison.Ordinal) ||
                leaf.StartsWith("o3", StringComparison.Ordinal) ||
                leaf.StartsWith("o4", StringComparison.Ordinal) ||
                Vision.IsDeepSeekV4OrNewer(m) ||
                leaf.StartsWith("deepseek-r1", StringComparison.Ordinal) ||
                leaf.StartsWith("deepseek-reasoner", StringComparison.Ordinal) ||
                m.Contains("gemini-2.5") ||
                m.Contains("gemini-3") ||
                m.Contains("claude-sonnet-4") ||
                m.Contains("claude-opus-4") ||
                m.Contains("claude-3-7") ||
                m.Contains("claude-3.7") ||
                m.Contains("kimi-k"))
                return ThinkingParameterStyle.ReasoningEffort;

            return ThinkingParameterStyle.None;
        }

        internal static bool SupportsThinking(Uri url, string rawModelId)
        {
            return InferStyle(url, rawModelId) != ThinkingParameterStyle.None;
        }

        internal static bool SupportsThinkingDisable(Uri url, string rawModelId)
        {
            string m = (rawModelId ?? "").Trim().ToLowerInvariant();
            string leaf = ModelLeaf(rawModelId);
            if (m.Contains("minimax-m4")) return false;
            ThinkingParameterStyle style = InferStyle(url, rawModelId);
            switch (style)
            {
                case ThinkingParameterStyle.EnableThinking:
                    return true;
                case ThinkingParameterStyle.ThinkingObject:
                    return true;
                case ThinkingParameterStyle.ReasoningEffort:
                    return leaf.StartsWith("gpt-5", StringComparison.Ordinal) ||
                        Vision.IsDeepSeekV4OrNewer(m) ||
                        m.Contains("gemini-2.5") ||
                        m.Contains("gemini-3");
                default:
                    return false;
            }
        }

        // Deep reasoning uses the configured level; routine supervision and
        // quick planning use the lightest level so every turn still reasons
        // without paying full latency. A disabled configuration stays disabled.
        internal static ThinkingLevel PlanningLevel(ThinkingLevel configured, bool deep)
        {
            if (configured == ThinkingLevel.Off) return ThinkingLevel.Off;
            return deep ? configured : ThinkingLevel.Low;
        }

        static readonly System.Text.RegularExpressions.Regex BoundedPlanner = new System.Text.RegularExpressions.Regex(
            @"^qwen(?:3\.[567]-plus|4-max)(?:-\d{4}-\d\d-\d\d)?$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        internal static bool IsBoundedPlannerModel(string rawModelId)
        {
            return BoundedPlanner.IsMatch(ModelLeaf(rawModelId));
        }

        // Hard cap on hidden reasoning tokens for the native DashScope planner
        // models. Measured: uncapped planning of qwen3.5-plus timed out at 30 s.
        internal static int ThinkingBudgetTokens(Uri url, string rawModelId, ThinkingLevel level)
        {
            if (level == ThinkingLevel.Off || url == null ||
                !url.Host.ToLowerInvariant().EndsWith("aliyuncs.com", StringComparison.Ordinal)) return 0;
            if (!IsBoundedPlannerModel(rawModelId)) return 0;
            string leaf = ModelLeaf(rawModelId);
            int tier = level == ThinkingLevel.Low ? 0 : level == ThinkingLevel.Medium ? 1 : 2;
            if (leaf.StartsWith("qwen3.5-plus", StringComparison.Ordinal)) return new[] { 96, 384, 576 }[tier];
            if (leaf.StartsWith("qwen4-max", StringComparison.Ordinal)) return new[] { 128, 768, 1024 }[tier];
            return new[] { 128, 512, 768 }[tier];
        }

        internal static string EffortValue(ThinkingLevel level)
        {
            switch (level)
            {
                case ThinkingLevel.Low: return "low";
                case ThinkingLevel.Medium: return "medium";
                case ThinkingLevel.High: return "high";
                default: return null;
            }
        }

        internal static bool ApplyParameters(Dictionary<string, object> payload, Uri url, string model,
            ThinkingLevel level, bool includeEffortWithObject = true)
        {
            if (payload == null) return false;
            ThinkingParameterStyle style = InferStyle(url, model);
            if (style == ThinkingParameterStyle.None) return false;

            if (level == ThinkingLevel.Off)
            {
                if (!SupportsThinkingDisable(url, model)) return false;
                switch (style)
                {
                    case ThinkingParameterStyle.EnableThinking:
                        payload["enable_thinking"] = false;
                        return true;
                    case ThinkingParameterStyle.ThinkingObject:
                        payload["thinking"] = new Dictionary<string, object> { { "type", "disabled" } };
                        return true;
                    case ThinkingParameterStyle.ReasoningEffort:
                        payload["reasoning_effort"] = "none";
                        return true;
                    default:
                        return false;
                }
            }

            string effort = EffortValue(level);
            switch (style)
            {
                case ThinkingParameterStyle.EnableThinking:
                    payload["enable_thinking"] = true;
                    if (!String.IsNullOrEmpty(effort)) payload["reasoning_effort"] = effort;
                    int budgetTokens = ThinkingBudgetTokens(url, model, level);
                    if (budgetTokens > 0) payload["thinking_budget"] = budgetTokens;
                    return true;
                case ThinkingParameterStyle.ThinkingObject:
                    payload["thinking"] = new Dictionary<string, object> { { "type", "enabled" } };
                    if (includeEffortWithObject && !String.IsNullOrEmpty(effort))
                        payload["reasoning_effort"] = effort;
                    return true;
                case ThinkingParameterStyle.ReasoningEffort:
                    if (!String.IsNullOrEmpty(effort))
                    {
                        payload["reasoning_effort"] = effort;
                        return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        internal static string TrimReasoningTail(string reasoningText)
        {
            string clean = (reasoningText ?? "").Trim();
            if (clean.Length == 0) return "";
            clean = clean.Replace("<think>", "").Replace("</think>", "")
                .Replace("<THINK>", "").Replace("</THINK>", "").Trim();
            if (clean.Length > RescueReasoningTailChars)
                clean = clean.Substring(clean.Length - RescueReasoningTailChars).TrimStart();
            return clean;
        }

        internal static object[] BuildThinkRescueMessages(object[] baseMessages, string reasoningText)
        {
            var list = new List<object>();
            if (baseMessages != null) list.AddRange(baseMessages);
            string tail = TrimReasoningTail(reasoningText);
            if (list.Count == 0)
            {
                list.Add(new Dictionary<string, object> {
                    { "role", "user" },
                    { "content", "请根据上下文输出最终结果。" }
                });
            }
            else if (String.Equals(MessageRole(list[list.Count - 1]), "assistant", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new Dictionary<string, object> {
                    { "role", "user" },
                    { "content", "请继续输出最终结果。" }
                });
            }
            list.Add(new Dictionary<string, object> {
                { "role", "assistant" },
                { "content", "<think>\n" + tail + "\n</think>" }
            });
            list.Add(new Dictionary<string, object> {
                { "role", "user" },
                { "content", RescuePrompt }
            });
            return list.ToArray();
        }

        static string MessageRole(object message)
        {
            if (message == null) return "";
            var dict = message as Dictionary<string, object>;
            if (dict != null)
            {
                object role;
                return dict.TryGetValue("role", out role) && role != null ? Convert.ToString(role) : "";
            }
            var prop = message.GetType().GetProperty("role");
            if (prop != null)
            {
                object role = prop.GetValue(message, null);
                return role != null ? Convert.ToString(role) : "";
            }
            return "";
        }
    }

    // Streaming/non-streaming splitter that separates inline <think>...</think>
    // tags and dedicated reasoning fields from visible JSON output.
    internal sealed class ThinkStreamSplitter
    {
        readonly StringBuilder visible = new StringBuilder();
        readonly StringBuilder reasoning = new StringBuilder();
        bool inThinkBlock;
        string tagBuffer = "";

        public int VisibleLength { get { return visible.Length; } }
        public int ReasoningLength { get { return reasoning.Length; } }
        public string VisibleText { get { return visible.ToString(); } }
        public string ReasoningText { get { return reasoning.ToString(); } }

        public string VisibleSlice(int startIndex)
        {
            if (startIndex < 0 || startIndex >= visible.Length) return "";
            return visible.ToString(startIndex, visible.Length - startIndex);
        }

        public void AppendReasoning(string delta)
        {
            if (String.IsNullOrEmpty(delta)) return;
            reasoning.Append(delta);
            TrimReasoningCap();
        }

        public void FeedContent(string delta)
        {
            if (String.IsNullOrEmpty(delta)) return;
            for (int i = 0; i < delta.Length; i++)
            {
                char ch = delta[i];
                if (!inThinkBlock)
                {
                    if (tagBuffer.Length == 0)
                    {
                        if (ch == '<') tagBuffer = "<";
                        else visible.Append(ch);
                        continue;
                    }
                    tagBuffer += ch;
                    string lower = tagBuffer.ToLowerInvariant();
                    if (lower == "<think>")
                    {
                        inThinkBlock = true;
                        tagBuffer = "";
                    }
                    else if (!"<think>".StartsWith(lower, StringComparison.Ordinal))
                    {
                        visible.Append(tagBuffer.Substring(0, tagBuffer.Length - 1));
                        if (ch == '<') tagBuffer = "<";
                        else { visible.Append(ch); tagBuffer = ""; }
                    }
                }
                else
                {
                    if (tagBuffer.Length == 0)
                    {
                        if (ch == '<') tagBuffer = "<";
                        else reasoning.Append(ch);
                        continue;
                    }
                    tagBuffer += ch;
                    string lower = tagBuffer.ToLowerInvariant();
                    if (lower == "</think>")
                    {
                        inThinkBlock = false;
                        tagBuffer = "";
                    }
                    else if (!"</think>".StartsWith(lower, StringComparison.Ordinal))
                    {
                        reasoning.Append(tagBuffer.Substring(0, tagBuffer.Length - 1));
                        if (ch == '<') tagBuffer = "<";
                        else { reasoning.Append(ch); tagBuffer = ""; }
                    }
                }
            }
            TrimReasoningCap();
        }

        public void Finish()
        {
            if (tagBuffer.Length == 0) return;
            if (inThinkBlock) reasoning.Append(tagBuffer);
            else visible.Append(tagBuffer);
            tagBuffer = "";
            TrimReasoningCap();
        }

        void TrimReasoningCap()
        {
            if (reasoning.Length > ThinkingPolicy.MaxReasoningChars)
                reasoning.Remove(0, reasoning.Length - ThinkingPolicy.MaxReasoningChars);
        }
    }
}
