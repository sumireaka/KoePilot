using System;

namespace KoePilot.Windows
{
    internal static class TypedFeedbackTests
    {
        static void Check(bool ok, string cause)
        {
            if (!ok) throw new Exception("Typed feedback: " + cause);
        }

        static CompletionVerdictKind Assess(AgentAction type, bool changed, AgentAction done)
        {
            var tracker = new CompletionTracker();
            tracker.Observed(new AgentAction { Kind = "click" }, false);
            tracker.Observed(type, changed);
            return tracker.Assess(done, true).Kind;
        }

        static bool Confirmed(AgentAction action, int[] originalId, string originalValue,
            int[] finalId, string finalValue)
        {
            return TypedFeedback.Confirmed(TypedFeedback.Sample(action, originalId, originalValue),
                TypedFeedback.Sample(action, finalId, finalValue));
        }

        internal static void Run()
        {
            const string text = "你好抖音";
            var type = new AgentAction { Kind = "type", Text = text };
            var id = new[] { 7, 12 };
            var same = new[] { 7, 12 };
            bool changed = Confirmed(type, id, "", same, text);
            Check(changed, "short text visible in the same edit");
            Check(!Confirmed(type, id, text, same, text), "value already present");
            Check(!Confirmed(type, id, null, same, text), "unreadable original");
            foreach (string value in new[] { null, "", "你好", text + " ", "前缀" + text })
                Check(!Confirmed(type, id, "", same, value), "missing or inexact final value");
            foreach (var other in new[] { null, new int[0], new[] { 7 }, new[] { 7, 13 } })
                Check(!Confirmed(type, id, "", other, text) &&
                    !Confirmed(type, other, "", same, text), "missing or different edit");
            Check(!Confirmed(type, new int[0], "", new int[0], text), "two empty identities");
            Check(!Confirmed(new AgentAction { Kind = "type" }, id, text, same, ""), "empty request");
            Check(!Confirmed(new AgentAction { Kind = "type", Text = text, PressEnter = true },
                id, "", same, text), "typing alone cannot prove submission");
            Check(!Confirmed(new AgentAction { Kind = "search", Text = text },
                id, "", same, text), "typing alone cannot prove search results");

            var done = new AgentAction { Kind = "done", Completion = "verified", Evidence = "输入框显示你好抖音" };
            Check(Assess(type, false, done) == CompletionVerdictKind.Reconsider, "unchanged pixels without readback");
            Check(Assess(type, changed, done) == CompletionVerdictKind.Accept, "local change and verified evidence");
            done.Remaining = "还需提交";
            Check(Assess(type, changed, done) == CompletionVerdictKind.Reconsider, "remaining work");
            done.Remaining = "";
            done.Completion = "";
            Check(Assess(type, changed, done) == CompletionVerdictKind.Reconsider, "missing verification");
            done.Completion = "verified";
            done.Evidence = "";
            Check(Assess(type, changed, done) == CompletionVerdictKind.Reconsider, "missing evidence");
        }
    }
}
