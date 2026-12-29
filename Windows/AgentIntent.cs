using System;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // Promote a delegation to a plan before any single-purpose media or
    // launcher shortcut can consume just one clause. Questions stay read-only.
    internal static class AgentIntent
    {
        static readonly Regex Outcome = new Regex(
            @"(?:找|查|搜|挑|选|筛|推荐|物色|收集|调研|调查|研究|制作|整理|归纳|整理出|写一份|做一份|生成|制定|规划).{0,60}(?:入门|合适|适合|最好|最优|靠谱|质量|评分|零基础|优先|评价|口碑|讲得|免费|最新|教程|资料|攻略|方案|候选|文档|报告|清单|表格|笔记|到桌面|记事本|几款|[两三四五六七八九\d]+(?:个|款|份|种|篇|条|家|门))|" +
            @"(?:排查|诊断|调查一下|检查一下|检查下|帮我看看|解决|修复|处理).{0,35}(?:电脑|系统|卡顿|内存|磁盘|网络|报错|原因|失败|进程|问题|异常|故障|连不上|打不开|目录|文件夹|最近.{0,8}文件)|" +
            @"(?:帮我|替我|给我|请你|我要|我想).{0,20}(?:找个|找一|挑个|选个|安排|调研|收集|整理|筛选|分析并)|" +
            @"(?:查|搜|找|读|收集|总结|比较|对比).{1,90}(?:写进|写到|记到|存到|保存|整理|选出|挑出|做成|生成|并(?:播放|打开|记录|写入))|" +
            @"\b(research|investigate|shortlist|troubleshoot|find (?:a|the) best)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        // "找一找26年的热血番 / 推荐几部电影" is an outcome goal: decide where
        // and how to look, verify concrete candidates, then report. It is not
        // permission to type the spoken sentence into the nearest search box.
        static readonly Regex Discovery = new Regex(
            @"(?:找一找|找找|找一下|找几|搜一搜|搜一下|查一查|查一下|看一看|看看|推荐|挑一挑|选一选|物色).{0,40}" +
            @"(?:番|动漫|动画|电影|电视剧|剧集|新番|歌曲|音乐|游戏|小说|书籍|教程|资料|视频|节目|纪录片|综艺|餐厅|酒店|景点|商品|产品|软件|工具|课程|作品|主播|演员|歌手)|" +
            @"(?:有哪些|有什么|哪几[部个款]|求推荐|想找|想要).{0,30}" +
            @"(?:番|动漫|动画|电影|电视剧|剧集|新番|歌曲|音乐|游戏|小说|书籍|教程|资料|视频|节目|纪录片|综艺|餐厅|酒店|景点|商品|产品|软件|工具|课程)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        // Outcome requests specify a deliverable but leave the app and steps
        // open. Keep explicit launch / media commands on their fast paths.
        internal static bool Deliverable(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length>600 || Utterance.Refusal(text) ||
                Utterance.IsQuestion(text) || Utterance.NeedsClarification(text)) return false;
            string body=Utterance.RequestBody(text);
            if (Regex.IsMatch(body, @"^(?:如果|假如|假设|告诉|解释|介绍|教|说|讲|聊|问|什么是|你觉得|比如|举例)|玩笑|自我介绍|笑话|脑筋急转弯")) return false;
            return Regex.IsMatch(body,
                @"^(?:(?:在|去|到|用).{1,25}?(?:上|里|中)?(?:帮我|给我)?)?(?:开通|申请|创建|新建|生成|筹备|制作|规划|安排|配置|搭建|设立|设计|拟定|起草|开一?[个份张]|(?:办|建|做|搞|弄|整|写|拟)一?[个份张套]).{2,}$" +
                @"|^(?:把|将|对).{2,90}(?:归档|汇总|归类|分组|合并|转成|做成|整理成|整理好|归纳|排版|转换为|提取出来)" +
                @"|^(?:create|set up|prepare|draft|organize|convert|compile)\s+\S.{2,}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));
        }

        // Open-ended system/app configuration or scenario-level planning goals
        // where the user states what outcome they want without naming the app
        // or exact click sequence (e.g. "把系统托盘时间显示秒数", "我想去滑雪顺便泡个温泉，帮我看看天气和注意事项").
        static readonly Regex AutonomousScenario = new Regex(
            @"(?:把|将|让).{1,24}(?:显示秒数?|隐藏秒数?|改成|设为|调成|切换到|打开|关闭).{0,20}(?:秒数|深色|浅色|暗黑|夜间|护眼|时区|语言|缩放|分辨率|刷新率|自动隐藏|默认浏览器|通知|省电|蓝牙|代理|开机自启)|" +
            @"(?:系统托盘|任务栏|系统设置|控制面板|日期和时间|显示设置|电源设置).{0,24}(?:显示|隐藏|开启|打开|关闭|修改|改一下|调一下|设置)|" +
            @"(?:想去|打算去|准备去|计划去|周末去|明天去|下周去).{1,40}(?:看看|查下|查一下|安排|规划|攻略|天气|注意事项|准备|预算|推荐|怎么样)|" +
            @"(?:查下|查一下|看看).{1,30}(?:适不适合|要不要带|需要注意|注意事项|开放时间|营业时间|票价|价格|天气|雪况|路况)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        // A named work can be a complete request even without an episode number.
        // Leave "下一集", "当前视频" and conversational questions to their existing routes.
        static readonly Regex NamedMedia = new Regex(
            @"^(?:我想要?|我要|帮我|请帮我|给我)(?:看|听|播放)\s*(?:《[^《》\r\n]{1,70}》|[「“][^」”\r\n]{1,70}[」”])(?:[，, ]*(?:第[零一二两三四五六七八九十百\d]+[集期话季]|全屏播放))*[。！! ]*$",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        // Require an addressed task and an object. A bare mood or preference
        // in ordinary speech must not grant desktop control.
        static readonly Regex PreferenceGoal = new Regex(
            @"^(?:请|麻烦你?)?(?:你?帮我|替我|给我|我想要?|我要)(?:挑|选|找|物色|准备|策划|安排|规划)" +
            @"(?:一?[个台件款本些份套部条家]|几[个台件款本份套部条家]|点|一趟|一次).{2,90}$",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        internal static bool OutcomeGoal(string text)
        {
            return !String.IsNullOrWhiteSpace(text) && text.Length <= 2000 &&
                (Outcome.IsMatch(text) || Discovery.IsMatch(text) || Deliverable(text) ||
                 AutonomousScenario.IsMatch(text) || NamedMedia.IsMatch(text) || PreferenceGoal.IsMatch(text));
        }

        internal static bool Pause(string text)
        {
            return Regex.IsMatch((text ?? "").Trim(), @"^(?:请|先|请先)?暂停(?:一下|任务|执行|操作)?[吧。！!]*$");
        }

        // A mention of a negative word isn't a request to cancel a job.
        internal static string DuringTask(string text)
        {
            string s=Regex.Replace((text??"").Trim(), @"^(?:(?:小助手|koepilot|请你|麻烦你|请|你)[，,\s]*)+", "", RegexOptions.IgnoreCase);
            s=Regex.Replace(s,@"[，,！!。.\s、]","");
            if (s.Length==0 || s.Length>240) return "";
            if (Regex.IsMatch(s,@"^(?:不对|我?说错了|等一下我改口|改一下|改成|改为|换成|重新说|不是这个|不是那个|不是这样)+$"))
                return "pause";
            if (Regex.IsMatch(s,@"^(?:不要|不用|别|不能)(?:再)?(?:停|停下|停止|暂停|取消|中断)(?:任务|操作|执行)?(?:了|啊|吧)?(?:(?:继续|接着)(?:找|做|搜|查|执行|操作|完成|刚才的任务)?(?:当前)?(?:任务)?)?$"))
                return "continue";
            if (Regex.IsMatch(s,@"^(?:(?:马上|立刻|立即|现在|赶紧|给我|先))?(?:取消|中止|终止|结束|停止|停掉|停下|别做了|不用了|不要了|算了|不用再?继续|不要再?继续|别再?继续|别再?做|不需要了|别再?操作|不要再?操作|不用再?做|不要再?做)(?:这个|这次|刚才的|当前的?)?(?:任务|操作|执行|工作|找|做|搜)?[了吧啊呀]*$"))
                return "cancel";
            if (Pause(text)) return "pause";
            if (!Utterance.Refusal(text) && !Regex.IsMatch(s,@"^(?:不必|别在|别用|别发|别删|别下|别买|别按|别搜)")) return "";
            if (Regex.IsMatch(s,@"^(?:先别|别在|不要|不许|别用|没让|别再|不用|别发|别删|别买|别点|别动|别去|别把|别下|别按|别搜|别开|别关|别输|别替|不是让|不准|不能再|我没说|我不想|我不要|我不需要|不需要|不必|do not|don't)|(?:不要|不用|别|不准|不能)(?:再)?(?:点击|打开|关掉|关闭|删除|保存|提交|购买|支付|操作|发送|继续|执行|输入|安装|下载)", RegexOptions.IgnoreCase))
                return "pause";
            return "ignore";
        }

        // Amend only a live delegated goal. Do not grant a new authority
        // through a preference, or reinterpret a media command as a constraint.
        internal static string Refine(string goal, string text)
        {
            string s = (text ?? "").Trim();
            if (String.IsNullOrEmpty(goal) || s.Length == 0 || s.Length > 160) return "";
            // Replace the instruction itself for an explicit, complete correction.
            // The previous goal may contain a conflicting direction or search term.
            var replacement = Regex.Match(s,
                @"^(?:(?:不对|我?说错了|口误了?|改一下|重新说)[，,、。\s]*(?:改成|改为|换成|应该是|改用)?|" +
                @"(?:改成|改为|换成)|(?:别|不要|不是)(?:(?:再)?(?:向|往)[上下](?:翻页?|滚动?)|(?:点|点击|选)第[一二两三四五六七八九十0-9]+个)了?[，,、。\s]+(?:改成|改为|换成|是)?)" +
                @"[，,、\s]*(?<command>(?:向[上下]翻|往[上下]翻|[上下]翻|翻[上下]|[上下]一页|向[上下]滚|往[上下]滚|点第|点击|选择|选第|搜索|搜一下|查找|查一下|帮我找|帮我查).*)$");
            if (replacement.Success)
            {
                string command = replacement.Groups["command"].Value.TrimEnd('。','！','!',' ');
                if (!SkydiveVoice.ShouldAutoExecute(command) && !AgentIntent.Delegate(command) ||
                    Utterance.IsQuestion(command) || Utterance.Refusal(command) || DualBrain.IsProtectedGate(command,"",command) ||
                    Regex.IsMatch(command, @"取消|停止|关闭|关掉|退出|删除|提交|执行命令|付款|清空|不对|说错了|改成|改为|换成")) return "";
                return command;
            }
            // Parse a restricted change of criterion or path. Never strip
            // arbitrary negatives and then treat their object as permission.
            string constraint = Regex.Replace(s, @"^(?:(?:不对|请|改一下)[，,\s]*)+", "").TrimEnd('。','！','!');
            if (Regex.IsMatch(constraint, @"^(?:(?:不要|不用|排除)(?:付费|收费|花钱|会员|广告)(?:的|课程|视频)?(?:[，,\s]*(?:只看|只找|只要|只选|改成|换成)免费(?:的|课程|视频)?)?|(?:(?:不要用|不用|别用|不要打开)(?:这个)?(?:客户端|软件|应用|APP)|(?:别在|不要在)地址栏搜(?:索)?)[，,\s]*(?:改用|用|去|换成|在|改在)(?:浏览器|网页|网站|站内|页面|搜索框)(?:版|里|内)?(?:搜|搜索|找|打开|查|继续)?)$",RegexOptions.IgnoreCase))
            {
                string amended=goal+"；本轮新增限制："+constraint;
                return amended.Length<=600 ? amended : "";
            }
            if (!DualBrain.RequiresPlan(goal) || Utterance.Refusal(s) || Utterance.IsQuestion(s) ||
                SkydiveVoice.IsStopCommand(s) || SpokenRevision.Finish(s) ||
                DualBrain.IsProtectedGate(s, "", "") || PlaybackCommand.Parse(s) != null) return "";
            s = Regex.Replace(s, @"^(?:(?:不对|我说错了|改一下|请你|麻烦你|帮我)[，,、\s]*)+", "");
            if (!Regex.IsMatch(s, @"^(?:(?:改成|换成|改为|只看|只选|只找|只要|只查|仅限|限定|优先|再加|加上|补充|按.{1,16}排序).+|换(?:个|一个|种|一种)(?:方法|办法|方式|思路|入口|网站|来源|路径)[。！!]*)$") ||
                Regex.IsMatch(s, @"停止|停下|取消|关闭|关掉|退出|覆盖|安装|发送|授权|执行命令")) return "";
            string next = goal + "；最新要求（优先于此前偏好）：" + s;
            return next.Length <= 600 ? next : "";
        }

        internal static bool Delegate(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || Utterance.Refusal(text) ||
                SkydiveVoice.IsLikelyMediaChatter(text, false) || !DualBrain.RequiresPlan(text)) return false;
            var s = text.Trim();
            if (Regex.IsMatch(s, @"^(?:如果|假如|假设|为什么|如何|怎么|你觉得|教我|告诉我|你会|你能做|介绍|解释|聊聊|请问|我刚才|我已经|什么是|怎样)|(?:了吗|过吗|了没)[?？。]*$")) return false;
            bool addressed = Regex.IsMatch(s, @"^(?:请|麻烦|帮我|给我|替我|能不能帮我|你帮我|我想让你|我需要你|我要你|可以帮我|你能帮我|koepilot|小助手)", RegexOptions.IgnoreCase);
            if (Utterance.IsQuestion(s) && !(addressed && OutcomeGoal(s))) return false;
            return addressed || Deliverable(s) || AutonomousScenario.IsMatch(s) || PreferenceGoal.IsMatch(s) || Utterance.Direct(s) ||
                Regex.IsMatch(s, @"^(?:去|在|从|到|先|依次|分别|搜索|搜一下|搜一搜|查一查|找一找|找找|找|查|挑|选一选|物色|推荐|选出|收集|调研|排查|对比|比较|整理|规划|制定|制作|生成|写一份|做一份|我想找|我要找|research\b|find\b|compare\b)", RegexOptions.IgnoreCase);
        }
    }
}
