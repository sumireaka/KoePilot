using System;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    internal static class Utterance
    {
        static readonly Regex Negative = new Regex(
            @"别再|别帮|先别|别点|别开|别动|别关|别把|别输|别快|别跳|别播放|不要|不用|不需要|不想|不准|别操作|没让|别去|别替|不许|忘记|取消操作|我没说|不是让|不要再|不可以|不能(?!否)|" +
            // Corrections addressed to the assistant must never become the
            // next search term / typed text (e.g. "没叫你搜这个", "你点错了").
            @"没(?:有)?(?:叫|让|要)(?:你|您)|不是(?:叫|让|要|说)(?:你|您)|谁(?:叫|让)(?:你|您)|" +
            @"(?:你|您)(?:点|搜|查|找|输|打|弄|搞|看|听|说|理解|识别|执行|操作)?错|" +
            @"(?:搞|弄|点|搜|查|选|输)错了|别(?:再|去|你)?(?:搜|查|找|输入|打字|发|念|管|理)|" +
            @"^不是这个|^不是那个|^不是这样|我没让你|我没叫你|\b(do not|never|don['’]?t)\b",
            RegexOptions.IgnoreCase);
        static readonly Regex Report = new Regex(@"为什么|为啥|怎么|如何|是不是|是否|哪里|在哪|几分钟了|多少分钟|能做什么|已经|刚才.*(?:了|没)|没反应|没听懂|失败了|没成功|说过|什么意思|打开了吗|点了吗|怎么回事|有没有|\b(how|why|where|whether|did you|can i|should i|what if|i just|already|i tried)\b",RegexOptions.IgnoreCase);
        static readonly Regex Courtesy = new Regex(@"^(?:(?:好的?|那个|嗯|请问|麻烦|麻烦你|请|请你|你能不能|能不能|你?可不可以|能否|能|可以|你可以|你能|帮我|帮忙|给我|小助手|小koe|koepilot)[\s,，、]*)+",RegexOptions.IgnoreCase);
        static readonly Regex Imperative = new Regex(
            @"^(?:给我|帮我|请|麻烦)?(?:把.{1,24}(?:放|拉|调|变|拖|移|删|收|删掉|转|加|缩|做|整理|换|改|设|配|翻|挪|清|播|显示|隐藏)|" +
            @"点(?:开|下|一下|第|这个|那个|上|下|左|右|中间)|选(?:择|一下|中|第|左|右|上|下|这个|那个)|" +
            @"换(?:一个|个|成|到|下|上)|去.{0,16}(?:查|找|搜|点|看|开)|[在到].{1,20}(?:查|找|搜|点|看|开|写|填|输入)|" +
            @"搜(?:下|个|索|一|[^索])|查(?:下|找|一下|个)|用.{1,15}(?:打开|查|搜|写|播放|翻译|整理)|" +
            @"全屏|退出全屏|还原窗口|切换|展开|收起|翻到|翻[上下]|拉到|跳到|跳转|拖到|快进|快退|倒回|静音|取消静音|下一集|上一集|换一集|继续播放|继续看|重新播放|重播|快一点|慢一点|调(?:大|小|高|低|快|慢|到|成)|放大|缩小|" +
            @"运行|启动|打开|关闭|关掉|点按|复制|全选|新建|创建|调整|添加|移动|把|改成|改为|改一下|切到|切回|返回|退回|设置为|设成|换成|整理|排序|筛选|导出|导入|画个|写(?:一|个|入|上)|填写|填一下|做(?:个|一)|输入|撤销|重做|清空|勾上|取消勾选|截图|截个图|" +
            @"(?:我想|我要)(?:看|听|搜|查|找|打开|播放)|(?:音乐|声音|音量|亮度|画质|倍速|清晰度|字幕|弹幕|窗口|视频|网页|播放器|这个|那个|页面|字体|字).{0,10}(?:开|关|大|小|调|高|低|设|全屏|最大化|最小化|快|慢|播放|暂停|放大|缩小|切换)|" +
            @"(?:set|change|scroll|play|switch|seek|select|click|skip|increase|decrease|mute|unmute|go back|next|previous|show|hide|turn|open|find|search|type|press|resize|move)\b)",RegexOptions.IgnoreCase);
        static readonly Regex ViewQuestion = new Regex(
            @"(?:看一下|看一看|看看|帮我看|检查|总结|解释|读一下|读出|识别|分析|翻译|描述|念一下|比较).{0,14}(?:屏|窗口|这|当前|页|画面|图|上面|下面|内容|文档|错误|报错|代码)|" +
            @"(?:这|那|上面|下面|当前|屏幕|窗口|页面|画面|视频|这里|这个).{0,18}(?:什么|怎么|哪|为啥|为什么|多少|写着|意思|报错|在说|显示|内容|能看|到几)|看屏|读屏|看得见吗|屏幕上|画面里|窗口里|这是什么|哪个按钮|接下来.{0,6}(点|按|做)|what.*(screen|window)|look at (?:the |my )?screen",RegexOptions.IgnoreCase);
        static readonly Regex Contextual = new Regex(
            @"^(?:再|就|要|换|点|选|播放|看|去|不是这个[，,]?要?)?(?:第[0-9一二两三四五六七八九十百]+(?:个|条|项|集|首|行|列|部|张|页)|(?:右边|左边|上面|下面|中间|旁边|最[上下左右]面?)(?:那|这)?(?:一?个|一?条|的)?|下一个|上一个|另一个|换一个|再大点|再小点|大一点|小一点|再来一次|继续刚才的任务|再试一次|再试试|继续|接着来|接着做|按刚才的做)$");
        static string Plain(string text)
        {
            return (text??"").Trim().TrimEnd('。','！','!','？','?','.',',','，','吧','呀','啊');
        }
        internal static bool Context(string text) { return Contextual.IsMatch(Plain(text)); }
        internal static bool Observe(string text)
        {
            return !String.IsNullOrWhiteSpace(text) && !Negative.IsMatch(text) && ViewQuestion.IsMatch(text);
        }
        internal static bool Refusal(string text)
        {
            return Negative.IsMatch((text??"").Replace("能不能","").Replace("可不可以",""));
        }
        internal static bool IsQuestion(string text)
        {
            string s=Plain(text);
            bool trailingQ = Regex.IsMatch(text ?? "", @"[?？]\s*$");
            if (!trailingQ && !Report.IsMatch(s) &&
                Regex.IsMatch(s,@"^(?:(?:请|请你|给我|帮我|麻烦你?|小助手|小koe|koepilot)[\s，,]*)*(?:把.{1,22}(?:关了|开了|打开了|退了|清了|停了|静音了|放大了|缩小了|最大化了|最小化了|全屏了)|(?:关了|退了|打开了)(?:它|这个|那个|当前窗口|当前页|弹窗|全屏))$",RegexOptions.IgnoreCase))
                return false;
            // Multi-clause speech where the user notes what went wrong and then states a direct command
            // (e.g. "怎么又关掉了，帮我重新打开" / "刚才没打开，再试一次").
            if (!trailingQ && s.IndexOfAny(new[]{',','，',';','；','。','！','!'}) >= 0)
            {
                string[] clauses = s.Split(new[]{',','，',';','；','。','！','!'}, StringSplitOptions.RemoveEmptyEntries);
                if (clauses.Length >= 2)
                {
                    string tail = Plain(clauses[clauses.Length - 1]);
                    string tailBody = Courtesy.Replace(tail, "");
                    if (tailBody.Length >= 2 && !Report.IsMatch(tail) &&
                        !Regex.IsMatch(tail, @"(?:过吗|了吗|了没|了吧|了呢)$") &&
                        (Imperative.IsMatch(tailBody) || Regex.IsMatch(tailBody, @"^(?:再|重新|继续)(?:打开|点|搜|试|来|播放|操作)")))
                        return false;
                }
            }
            if (Report.IsMatch(s) || Regex.IsMatch(s,@"^(?:你会|你能做|支持|这能|你可以做)|(?:过吗|了吗|了没|了吧|了呢|了)$")) return true;
            bool request=Courtesy.IsMatch(s) || Regex.IsMatch(s,@"^(?:can|could|would) you\b",RegexOptions.IgnoreCase);
            return !request && (Regex.IsMatch(s,@"[吗呢]$") || trailingQ && !Imperative.IsMatch(s));
        }
        internal static bool Direct(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || Refusal(text) || IsQuestion(text)) return false;
            string body=Courtesy.Replace(Plain(text),"");
            if (Regex.IsMatch(body,@"^(?:讲|说|告诉|解释|推荐|介绍|聊|回答|想一个|想个|你觉得|看看|看一下|分析|总结|翻译|读一下)")) return false;
            return Imperative.IsMatch(body) || PlaybackCommand.Parse(text)!=null;
        }
        static readonly Regex RequestLead = new Regex(
            @"^(?:(?:好的?|那个|嗯|小助手|小koe|koepilot|我想让你|我需要你|我要你|麻烦你?|请你?|你?(?:能不能|可不可以|能否|可以|能)|你?帮我|帮忙|给我|替我|我想要|我想|我要)[\s，,、]*)+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        internal static string RequestBody(string text)
        {
            return RequestLead.Replace(Plain(text),"").TrimEnd('吗','吧','呀','啊',' ');
        }

        internal static bool NeedsClarification(string text)
        {
            string plain=Plain(text);
            if (Refusal(plain) || IsQuestion(text)) return false;
            string body=RequestBody(plain);
            return body.Length==0 || Context(plain) || Regex.IsMatch(body,
                @"^(?:再来|来一个|这个|那个|就它|往前|往后|快进|快退|调到|进度条|(?:开|打开|弄|处理|搞|做|办|建|创建|新建|申请|生成|开通)(?:一下|下|一?[份个张]|这个|那个)?)$");
        }
    }
}
