using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    // A bounded, flat JSON grammar. Match only at the start of the envelope
    // or immediately after the last step. Never search for an object in prose.
    internal sealed class BatchReader
    {
        const string Space = @"[ \t\r\n]*";
        const string Quoted = @"""(?>[^""\\\x00-\x1f]|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""";
        static readonly Regex Header = new Regex(@"\A" + Space + @"\{" + Space + @"""message""" + Space + ":" +
            Space + "(?<message>" + Quoted + ")" + Space + "," + Space + @"""(?<name>steps|actions)""" +
            Space + ":" + Space + @"\[" + Space);
        static readonly Regex Start = new Regex(@"\G" + Space + "," + Space);
        static readonly Regex Field = new Regex(@"\G" + Space + @"""(?<key>[a-z]+)""" + Space + ":" +
            Space + "(?:" + Quoted + @"|0|[1-9][0-9]*)" + Space + "(?<end>[,}])");
        static readonly Regex End = new Regex(@"\G" + Space + @"\]" + Space + @"\}" + Space + @"\z");

        readonly StringBuilder source = new StringBuilder();
        readonly List<Decision> steps = new List<Decision>(4);
        bool quoted, escaped, complete;
        string message;
        int offset;
        internal volatile bool Rejected;
        internal bool Started { get { return message != null; } }

        internal static Decision Parse(string content)
        {
            var reader = new BatchReader();
            reader.Feed(content, null);
            if (reader.Rejected || !reader.complete) throw new Vision.InvalidStep();
            var first = reader.steps[0];
            return new Decision { Action = first.Action, Message = first.Message, Batch = reader.steps.ToArray() };
        }

        internal void Feed(string delta, Action<int, Decision> publish)
        {
            if (Rejected) return;
            try
            {
                foreach (char c in delta)
                {
                    if (source.Length >= 16384) throw new Vision.InvalidStep();
                    source.Append(c);
                    if (quoted)
                    {
                        if (escaped) escaped = false;
                        else if (c == '\\') escaped = true;
                        else if (c == '"') quoted = false;
                    }
                    else if (complete)
                    {
                        if (" \t\r\n".IndexOf(c) < 0) throw new Vision.InvalidStep();
                    }
                    else if (c == '"') quoted = true;
                    else if (c == '}') CloseObject(source.ToString(), publish);
                }
            }
            // Keep draining the SSE connection for usage. The consumer checks
            // Rejected before dispatch and the final parse must still succeed.
            catch (Vision.InvalidStep) { Rejected = true; }
        }

        static readonly HashSet<string> AllowedTailKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "enter", "ctrl+a", "tab"
        };

        void CloseObject(string json, Action<int, Decision> publish)
        {
            if (steps.Count >= 2 && End.IsMatch(json, offset))
            {
                if (!ActionBatch.IsBatchAllowed(steps.ToArray(),false)) throw new Vision.InvalidStep();
                complete = true;
                return;
            }
            if (steps.Count >= ActionBatch.MaxSteps) throw new Vision.InvalidStep();
            if (steps.Count == 0)
            {
                var header = Header.Match(json);
                if (!header.Success || publish != null && header.Groups["name"].Value != "steps") throw new Vision.InvalidStep();
                message = (string)Vision.ReadObject("{\"m\":" + header.Groups["message"].Value + "}")["m"];
                offset = header.Length;
            }
            else
            {
                var comma = Start.Match(json, offset);
                if (!comma.Success) throw new Vision.InvalidStep();
                offset += comma.Length;
            }
            int begin = offset;
            if (offset >= json.Length || json[offset++] != '{') throw new Vision.InvalidStep();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var field = Field.Match(json, offset);
                if (!field.Success || !keys.Add(field.Groups["key"].Value)) throw new Vision.InvalidStep();
                offset += field.Length;
                if (field.Groups["end"].Value == "}") break;
            }
            if (offset != json.Length) throw new Vision.InvalidStep();
            var map = Vision.ReadObject(json.Substring(begin));
            object kind;
            if (!map.TryGetValue("kind", out kind)) throw new Vision.InvalidStep();
            string kindStr = Convert.ToString(kind) ?? "";
            bool allowed = false;
            if (steps.Count == 0)
            {
                // Step 0 must be click or click_element so BatchGuard verifies the
                // focused edit before typing, ctrl+a, tab or enter.
                allowed = (kindStr == "click" && keys.IsSubsetOf(new[] { "kind","x","y","label" })) ||
                    (kindStr == "click_element" && keys.IsSubsetOf(new[] { "kind","id","label" }));
            }
            else
            {
                // Single-click invariant (v0.6.2): NEVER allow a 2nd click/click_element in tail!
                // Wait only allowed at step 1 right after click/click_element.
                bool prevIsWait = steps[steps.Count - 1].Action.Kind == "wait";
                if (prevIsWait) allowed = false;
                else if (kindStr == "wait")
                {
                    allowed = steps.Count == 1 &&
                        (steps[0].Action.Kind == "click" || steps[0].Action.Kind == "click_element") &&
                        keys.SetEquals(new[] { "kind","ms" });
                }
                else if (kindStr == "type")
                {
                    allowed = keys.SetEquals(new[] { "kind","text" });
                }
                else if (kindStr == "key" && keys.SetEquals(new[] { "kind","key" }))
                {
                    string k = (Convert.ToString(map["key"]) ?? "").Trim().ToLowerInvariant();
                    if (k == "return") k = "enter";
                    allowed = AllowedTailKeys.Contains(k);
                    if (allowed && k == "enter")
                    {
                        // Enter cannot co-exist with TAB anywhere in the batch, and must follow type (or ctrl+a+type).
                        allowed = steps[steps.Count - 1].Action.Kind == "type" && !HasKeyInSteps("tab");
                    }
                    else if (allowed && k == "tab")
                    {
                        // Max 1 TAB per batch; mutually exclusive with enter.
                        allowed = !HasKeyInSteps("tab") && !HasKeyInSteps("enter");
                    }
                }
            }
            if (!allowed) throw new Vision.InvalidStep();
            var step = Vision.ParseDecision(new Dictionary<string,object> { {"message",message}, {"action",map} }, false);
            if (step.Action.Kind == "wait" && step.Action.Delta > 600) throw new Vision.InvalidStep();
            // After TAB+type, disallow trailing enter or another TAB; check total TAB/Enter exclusivity.
            if (step.Action.Kind == "key" && step.Action.Key == "enter" && HasKeyInSteps("tab")) throw new Vision.InvalidStep();
            steps.Add(step);
            // Only early-publish simple click->type prefixes while streaming; TAB/Enter/Ctrl+A/Wait require complete validated response.
            if (publish != null && steps.Count <= 2 &&
                ((steps.Count == 1 && (step.Action.Kind == "click" || step.Action.Kind == "click_element")) ||
                 (steps.Count == 2 && step.Action.Kind == "type" && (steps[0].Action.Kind == "click" || steps[0].Action.Kind == "click_element"))))
                publish(steps.Count - 1, step);
        }

        bool HasKeyInSteps(string keyName)
        {
            for (int i = 0; i < steps.Count; i++)
                if (steps[i].Action.Kind == "key" && String.Equals(steps[i].Action.Key, keyName, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    // One producer (the SSE reader), one consumer (AutoLoop). A completed
    // answer wins races with early steps. Wait, TAB, Ctrl+A and Enter require it.
    // v0.6.1/v0.6.2: supports up to 4 steps ([click, type, tab, type] and
    // [click, ctrl+a, type, enter]), enforces single-click invariant & 5-guard TAB,
    // and v0.6.4 bans ActionBatch completely on R2 opaque zero-AX surfaces.
    internal sealed class ActionBatch
    {
        internal const int MaxSteps = 4;

        internal static bool Fits(int current, int limit)
        {
            return current > 0 && limit - current + 1 >= MaxSteps;
        }

        internal static bool IsBatchAllowed(Decision[] batchSteps, bool isR2Opaque)
        {
            if (isR2Opaque || batchSteps == null || batchSteps.Length < 2 || batchSteps.Length > MaxSteps)
                return false;
            foreach (var step in batchSteps)
                if (step == null || step.Action == null) return false;
            var click = batchSteps[0].Action;
            if (click.Kind != "click" && click.Kind != "click_element") return false;
            var second = batchSteps[1].Action;
            if (second.Kind == "wait") return batchSteps.Length == 2 && second.Delta >= 200 && second.Delta <= 600;
            if (batchSteps.Length == 2) return second.Kind == "type";
            var third = batchSteps[2].Action;
            if (second.Kind == "key" && second.Key == "ctrl+a")
                return third.Kind == "type" && (batchSteps.Length == 3 ||
                    batchSteps[3].Action.Kind == "key" && batchSteps[3].Action.Key == "enter");
            if (second.Kind != "type" || third.Kind != "key") return false;
            if (batchSteps.Length == 3) return third.Key == "enter";
            return third.Key == "tab" && batchSteps[3].Action.Kind == "type";
        }

        internal const string Rules =
            "\n【受限批次（最多 4 步）】同一前台窗口内，面向已聚焦输入框的连续表单/输入操作可按顺序输出 steps：" +
            "例如 {\"message\":\"填写搜索框\",\"steps\":[{\"kind\":\"click\",\"x\":500,\"y\":240},{\"kind\":\"type\",\"text\":\"天气\"},{\"kind\":\"key\",\"key\":\"enter\"}]}，" +
            "或跨单行表单格 [click, type, key(\"tab\"), type] / 覆盖重填 [click, key(\"ctrl+a\"), type, key(\"enter\")]，" +
            "或点击后等待 [click/click_element, wait(200..600)]。" +
            "严格限制：每批最多 1 个点击且必须在第 0 步，严禁把两个点击或把 UI 控件（工具/色板/开关/选项）点击与提交/确认/done 串在同一轮；" +
            "每批最多 1 个 tab 且 tab 严禁与 enter 同批出现；禁止拖拽、关闭、敏感操作及其他快捷键。仅在明确要求搜索或回车时加 enter。" +
            "批次只含 message 和 steps，依次输出，不与 action 混用。其余情况用原单步格式。";

        readonly BatchReader reader = new BatchReader();
        readonly TaskCompletionSource<Decision>[] early = {
            new TaskCompletionSource<Decision>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<Decision>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        readonly Func<bool> interrupted;
        internal Task<Decision> Answer { get; private set; }
        internal bool Streaming { get { return !Answer.IsCompleted; } }
        internal bool Started { get { return reader.Started || Index > 0; } }
        internal int Index { get; private set; }
        internal DesktopFrame Origin;
        internal int[] EditId;
        internal string Typed;
        internal bool AllowReplace;
        internal string OriginalValue = "";
        // 5-guard form TAB state (v0.6.1): tracks focus box before TAB and enforces
        // sticky post-TAB verification that focus moved to another single-line edit.
        internal int[] TabOriginEditId;
        internal System.Drawing.Rectangle TabOriginBounds;
        internal bool PendingPostTabCheck;

        internal static bool AllowsEnter(string goal)
        {
            string intent = goal ?? "";
            return !Regex.IsMatch(intent, @"不要|别|不必|不得|禁止|无需|不用|不按|不回车|仅输入|只输入|do\s+not|don['’]t|without", RegexOptions.IgnoreCase) &&
                Regex.IsMatch(intent, @"搜索(?!框|栏)|搜一下|搜一搜|查找(?!框|栏)|回车|\bsearch\b(?!\s+(?:field|box|bar))|\b(?:press|hit)\s+enter\b", RegexOptions.IgnoreCase);
        }

        internal static bool Stable(string observation, string kind)
        {
            return observation == "settled" || observation == "unchanged" ||
                kind == "type" && observation == "typed" || kind == "key" && observation == "selected" ||
                kind == "wait" && observation == "skip";
        }

        internal ActionBatch(Func<bool> interrupted)
        {
            this.interrupted = interrupted;
        }

        internal void Bind(Task<Decision> answer)
        {
            Answer = answer;
            // Cancellation or a policy stop can close the loop before the
            // provider sends its final usage event. Never dispatch from here.
            answer.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        internal void Feed(string delta)
        {
            reader.Feed(delta, (i, step) => early[i].TrySetResult(step));
        }

        internal sealed class Superseded : InvalidOperationException
        {
            internal Superseded() : base("操作已暂停或目标已改变，已取消剩余批次。") {}
        }

        internal void Check()
        {
            if (interrupted()) throw new Superseded();
            if (Answer.IsCanceled) throw new OperationCanceledException();
            if (Answer.IsFaulted || reader.Started && reader.Rejected)
                throw new InvalidOperationException("批次响应不完整或超出允许范围，已停止剩余动作。");
        }

        internal async Task<Decision> NextAsync()
        {
            if (Index < early.Length && !Answer.IsCompleted)
                await Task.WhenAny(Answer, early[Index].Task).ConfigureAwait(false);
            Decision next;
            if (Index >= early.Length || Answer.IsCompleted)
            {
                Decision result;
                try { result = await Answer.ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (!Started || ex is OperationCanceledException) throw;
                    throw new InvalidOperationException("批次响应未通过完整校验，已停止剩余动作。", ex);
                }
                if (result.Batch == null)
                {
                    if (Index != 0) throw new Vision.InvalidStep();
                    return result;
                }
                Check();
                if (Index == result.Batch.Length) return null;
                next = result.Batch[Index];
            }
            else
            {
                Check();
                next = await early[Index].Task.ConfigureAwait(false);
            }
            Index++;
            return next;
        }
    }
}
