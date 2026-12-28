using System;
using System.Text;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // A revision cancels work immediately. Only a complete final can start
    // a new command. Quoted/dictated text is content, not a cancellation cue.
    internal static class SpokenRevision
    {
        static readonly Regex Change = new Regex(@"(?:哦|啊|哎)?(?:不对(?!了|吗|劲|应|称)|我?说错了|口误了?|应该是|改口了|重新说)[、,，。！!\s]*");
        static readonly Regex Content = new Regex(@"输入|键入|写上|写入|键盘|打字|念出|搜|查找|翻译|内容|叫做|[「『“""]");
        static readonly Regex End = new Regex(@"^(?:停停+|快停|停一下|等一下|等会儿?|先等等|先停一下|停止操作|停止执行|停止任务|好了谢谢|好了|就这样|可以了|不用继续|别再操作|到此为止)[吧啊呀]*$");

        internal static bool Finish(string text)
        {
            return End.IsMatch(Regex.Replace(text??"", @"[\p{P}\s]",""));
        }

        internal static bool Changed(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length>240 || Content.IsMatch(text)) return false;
            return Change.IsMatch(text) && !Regex.IsMatch(text,@"对不对|是否正确|[?？]");
        }

        internal static bool PauseNow(string text)
        {
            return SkydiveVoice.IsStopCommand(text) || Finish(text) || Changed(text) ||
                Regex.IsMatch((text??"").Trim(),@"^(?:先别|别动|不用了|不要再|先停|取消操作|等一下|等等[,，。！\s])");
        }

        // Infer a missing verb only for two readings of the same absolute
        // timestamp. Never inherit authority to close, type or click.
        internal static string Resolve(string text,string previousSeek="")
        {
            if (!Changed(text)) return text;
            var changes=Change.Matches(text);
            var marker=changes[changes.Count-1];
            string before=text.Substring(0,changes[0].Index).Trim().TrimEnd('，',',','。','、','…');
            string after=text.Substring(marker.Index+marker.Length).Trim().TrimEnd('，',',','。','！','!');
            after=Regex.Replace(after,@"^(?:换成|应该是|是|改成|改为)[，,\s]*","");
            if (after.Length==0 || Utterance.Refusal(before) || Utterance.Refusal(after) ||
                Utterance.IsQuestion(before) || Utterance.IsQuestion(after)) return "";
            var original=PlaybackCommand.Parse(before);
            var revised=PlaybackCommand.Parse(after);
            if (revised==null)
            {
                string lead=original!=null && original.Kind==PlaybackCommand.Mode.Absolute
                    ? (original.Bilibili?"B站跳到":"跳到")
                    : before.Length==0 ? previousSeek : PlaybackCommand.SeekLead(before);
                string joined=PlaybackCommand.CompleteLead(lead,after);
                if (joined!=null) return joined;
            }
            if (revised!=null && (original!=null || before.Length==0))
                return original!=null && original.Bilibili && !revised.Bilibili ? "B站"+after : after;
            if (PanelController.OpenRequest(after)!=null || QuickButton.Label(after)!=null ||
                (AgentIntent.Delegate(after) && !DualBrain.IsProtectedGate(after, "", "")))
                return after;
            return "";
        }
    }
}
