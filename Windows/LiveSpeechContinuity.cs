using System;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    internal enum LiveSpeechRoute
    {
        Normal,
        Aside,
        Enqueue
    }

    // Port of macOS AirCue v0.6.0 LiveSpeechContinuity (speech continuity while
    // a task is running). Windows keeps its own steering/queue implementation;
    // this helper identifies fresh utterances that should go to the visual
    // arbiter (screen-inspection/verification questions) instead of being
    // swallowed as chatter or stopping the active task.
    internal static class LiveSpeechContinuity
    {
        static readonly string[] VisualVerificationMarkers = {
            "画面", "屏幕", "页面", "网页", "窗口", "图里", "上面", "里面",
            "报错", "错误", "显示", "看到", "写着", "写了", "写的",
            "对吗", "对不对", "点到", "成功了吗", "好了吗", "完了吗",
            "多少", "多少钱", "价格", "进度", "第几", "哪一集", "多长",
            "百分比", "百分之", "卡在", "右上角", "左上角", "右下角", "左下角"
        };

        static readonly Regex QuestionHint = new Regex(
            @"(?:什么|啥|多少|第几|哪一集|多长|吗|呢|对不对|对吗|成功了吗|好了吗|完了吗|多少了)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool IsVisualVerificationQuestion(string input)
        {
            string text = Clean(input);
            if (text.Length == 0) return false;
            if (Utterance.Refusal(text) || SkydiveVoice.IsStopCommand(text) || SpokenRevision.Finish(text))
                return false;
            if (!Utterance.IsQuestion(text) && !QuestionHint.IsMatch(text)) return false;
            // An explicit command that opens an app/URL is not a verification
            // question even if it contains a marker word.
            foreach (string marker in VisualVerificationMarkers)
                if (text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        internal static LiveSpeechRoute Route(string input)
        {
            string text = Clean(input);
            if (text.Length == 0) return LiveSpeechRoute.Normal;
            if (Utterance.Refusal(text) || SkydiveVoice.IsStopCommand(text) || SpokenRevision.Finish(text) ||
                AgentIntent.Pause(text) || Utterance.Context(text))
                return LiveSpeechRoute.Normal;
            if (IsVisualVerificationQuestion(text)) return LiveSpeechRoute.Normal;
            if (Utterance.Direct(text) || AgentIntent.Delegate(text) || SkydiveVoice.ShouldAutoExecute(text, false))
                return LiveSpeechRoute.Enqueue;
            if (Utterance.IsQuestion(text) || SkydiveVoice.IsConversationalFiller(text))
                return LiveSpeechRoute.Aside;
            return LiveSpeechRoute.Normal;
        }

        static string Clean(string raw)
        {
            return (raw ?? "").Trim().TrimEnd('。', '！', '!', '？', '?', '.', '，', ',');
        }
    }
}
