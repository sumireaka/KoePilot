using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // Local zero-latency voice intent routing, in-page search detection, and video/media crosstalk filtering.
    internal static class SkydiveVoice
    {
        static readonly Regex Punctuation = new Regex(@"[\s，,。\.！!？?、~～：:；;""'「」]+", RegexOptions.CultureInvariant);

        static readonly string[] StopExact = {
            "停", "停下", "停止", "别动", "住手", "暂停", "取消", "算了", "不用了", "不要动", "停一下", "先停",
            "stop", "cancel", "halt", "abort", "pause"
        };

        static readonly string[] FillerExact = {
            "嗯", "哦", "噢", "好", "好的", "行", "可以", "谢谢", "感谢", "喂", "你好", "您好", "在吗",
            "听得到吗", "听得见吗", "测试", "哈喽", "ok", "okay", "yes", "no", "hi", "hello", "thanks"
        };

        // Typical short-video / livestream / advertisement narration phrases that leak from speakers
        // (e.g. Douyin / Bilibili autoplay videos) and must NEVER trigger desktop actions.
        static readonly Regex MediaChatter = new Regex(
            @"家人们|老铁|宝子们|兄弟们|姐妹们|观众朋友们|大家好我是|欢迎来到|欢迎收看|本期视频|下期再见|感谢观看|" +
            @"点个赞|点点赞|一键三连|双击屏幕|点亮小红心|点个关注|别忘了关注|记得关注|记得收藏|评论区|下方链接|" +
            @"左下角|小黄车|点击头像|主页橱窗|购买同款|赶紧下单|点击购买|直播间|主播|粉丝团|上链接|拍一发|" +
            @"subscribe|like and subscribe|link in bio|leave a comment",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Explicit user-to-assistant wake/request cues required when external media (like Douyin
        // video playback) is actively sounding through speakers, preventing video narration crosstalk.
        static readonly Regex WakeUserAddress = new Regex(
            @"^(koepilot|小助手|助手|小koe|帮我|帮忙|请帮我|请帮忙|麻烦你|麻烦帮|请你|请把|给我|(?:请问)?你?(?:能不能|可不可以|可以|能否|能)\s*(?:帮我|给我|把))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Broader direct command starts used to distinguish user commands from long video monologues.
        static readonly Regex DirectUserAddress = new Regex(
            @"^(koepilot|小助手|助手|小koe|帮我|帮忙|请帮我|麻烦|请你|请把|把|打开|关掉|关闭|退出|搜索|搜一下|搜一搜|在.{1,10}(搜|查|找|点)|" +
            @"点击|输入|打字|往下|往上|向下|向上|停下|停止|暂停|继续|取消|切换到|切到|回到|" +
            @"全屏|退出全屏|取消全屏|最大化|最小化|播放|看|选|跳到|快进|快退|静音|音量)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Detects when the user specifically wants an IN-PAGE / site-internal search (e.g. inside Douyin / Bilibili)
        // rather than a browser address-bar web search.
        static readonly Regex InPageSearchIntent = new Regex(
            @"(在|到|进)(抖音|b站|哔哩哔哩|知乎|小红书|微博|淘宝|京东|百度|油管|youtube|网页|页面|网站|这里|里面|站内|当前页|搜索框)|" +
            @"(抖音|b站|哔哩哔哩|知乎|小红书|微博|淘宝|京东|网页|页面|网站|站内)(里面|里边|里|内|中|上).{0,6}(搜|查|找)|" +
            @"(指定位置|搜索框里|站内搜|页内搜)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex SiteSearchCommand = new Regex(
            @"^(?:(?:koepilot|小助手|小koe|请|你能不能|能不能|帮我|麻烦你|给我|去|在|到|打开|用))*" +
            @"(?:b站|哔哩哔哩|bilibili|抖音|小红书|知乎|微博|淘宝|京东|油管|youtube)(?:里面|里边|里|上|中|内)?" +
            @"(?:搜(?:索|一下|一搜)?|找一下|查一下)(?!索?结果|索?框|索?历史|索?记录|索?功能|索?不到).+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex ActionIntent = new Regex(
            @"我想看|我要看|我要搜|我想听|我要听|帮我查|帮我找|帮我记|帮我写|帮我整理|帮我总结|" +
            @"把.{1,30}(打开|关掉|关闭|全屏|放大|缩小|最大化|最小化|点|移|拖|拉|改|放|播|搜|查|输|写|存|切|调|清|记|整理|汇总)|" +
            @"打开|关掉|关闭|重新打开|再打开|点击|单击|双击|右键|点一下|点开|点进|点那个|点这|点那|" +
            @"全屏|退出全屏|取消全屏|最大化|最小化|还原窗口|分屏|" +
            @"搜索|搜一下|搜一搜|查一下|查询|检索|输入|打字|键入|写入|填入|写上|填上|记下来|记到|写到|整理到|" +
            @"往下|向下|往上|向上|滚动|滑动|翻页|下拉|上拉|拖动|拖拽|移动鼠标|鼠标移|" +
            @"切换|切到|回到|进入|返回|后退|前进|刷新|新建|保存|另存为|复制|全选|放大|缩小|展开|收起|下载|收藏|" +
            @"播放|暂停|继续看|继续播放|重播|选集|剧集|分集|第[0-9一二三四五六七八九十百千万两]+(集|话|期|章|部|季)|" +
            @"下一首|上一首|下一个|上一个|下一集|上一集|换一集|跳到|跳转到|快进|快退|倍速|静音|取消静音|音量|画质|清晰度|弹幕|投屏|点赞|" +
            @"找一下|找到|选中|勾选|筛选|排序|对比一下|去.{1,15}(看|搜|找|点|开|查|写)|看.{1,18}(第|视频|动漫|番剧|电影|电视剧|直播)|" +
            @"\b(click|double click|right click|open|close|search|type|enter|scroll|drag|move|switch|save|play|pause|find|select|go to|fullscreen|maximize|minimize|episode|mute|unmute|volume|watch|write|summarize|organize)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool IsConversationalFiller(string text)
        {
            string norm = Normalize(text);
            return norm.Length == 0 || FillerExact.Contains(norm);
        }

        static string Normalize(string text)
        {
            return Punctuation.Replace((text ?? "").Trim(), "").ToLowerInvariant();
        }

        public static bool IsStopCommand(string text)
        {
            string norm = Normalize(text);
            if (norm.Length == 0 || norm.Length > 12) return false;
            return StopExact.Contains(norm) ||
                norm.StartsWith("停下", StringComparison.Ordinal) ||
                norm.StartsWith("别动", StringComparison.Ordinal) ||
                norm.StartsWith("住手", StringComparison.Ordinal);
        }

        public static bool IsLikelyMediaChatter(string text, bool checkLength = true)
        {
            string raw = (text ?? "").Trim();
            if (raw.Length == 0) return false;
            if (MediaChatter.IsMatch(raw))
            {
                if ((HasWakeAddress(raw) || Regex.IsMatch(raw,@"^(?:打开|查看|展开|关闭|点开|点击|点一下|点|滚动到|滑到|看看)(?:视频的?|这个|屏幕的?)?(?:评论区|左下角)")) &&
                    !Regex.IsMatch(raw,@"家人们|记得关注|点个赞|点关注|一键三连|赶紧下单|点击购买|小黄车|上链接|subscribe",RegexOptions.IgnoreCase))
                    return false;
                return true;
            }
            // Very long monologue sentences (> 36 chars without direct user address) are typically video dialogue.
            if (checkLength && raw.Length > 36 && !HasWakeAddress(raw) && !DirectUserAddress.IsMatch(raw)) return true;
            return false;
        }

        public static bool IsInPageSearchRequest(string text)
        {
            string raw = (text ?? "").Trim();
            return raw.Length > 0 && (InPageSearchIntent.IsMatch(Normalize(raw)) || SiteSearchCommand.IsMatch(Normalize(raw)));
        }

        internal static bool IsDirectMediaRequest(string text)
        {
            return QuickButton.IsMedia(text) ||
                Regex.IsMatch(Normalize(text),@"^(?:(?:把|请)?(?:这个|当前|正在播放的)?(?:视频|播放器|网页|画面)?(?:全屏|退出全屏|取消全屏|静音|取消静音|切到全屏|放大|缩小)|(?:打开|关掉|关闭)(?:弹幕|字幕)|请?把(?:视频的?)?(?:弹幕|字幕)(?:关了|关掉|打开))$");
        }

        public static bool HasDirectUserAddress(string text)
        {
            string raw = (text ?? "").Trim();
            return raw.Length > 0 && DirectUserAddress.IsMatch(raw);
        }

        public static bool HasWakeAddress(string text)
        {
            string raw = (text ?? "").Trim();
            return raw.Length > 0 && WakeUserAddress.IsMatch(raw);
        }

        public static bool TryDirectScroll(string text, out int delta)
        {
            delta = 0;
            string norm = Normalize(text);
            if (norm.Length < 2 || norm.Length > 14 || Utterance.IsQuestion(text)) return false;
            string s = norm;
            foreach (string p in new[] { "请", "帮我", "继续", "接着", "再", "稍微" })
                if (s.StartsWith(p, StringComparison.Ordinal)) s = s.Substring(p.Length);
            // A local wheel step must consume the entire request. Leave
            // compound requests and specified distances to the visual executor.
            if (!Regex.IsMatch(s,@"^(?:(?:往|向)[上下](?:滑动?|滚动?|翻页?|拉)|[上下](?:拉|翻)|[上下]一页|scrolldown|scrollup)(?:一点点?|一下|一页|吧)?$"))
                return false;
            bool down = Regex.IsMatch(s,@"^(?:[向往]?下|scrolldown)");
            bool gentle = norm.Contains("一点") || norm.Contains("稍微");
            int mag = gentle ? 3 : 5;
            delta = down ? -mag : mag;
            return true;
        }

        public static bool ShouldAutoExecute(string text, bool externalMediaPlaying = false)
        {
            string raw = (text ?? "").Trim();
            string norm = Normalize(raw);
            if (norm.Length < 2) return false;
            if (IsStopCommand(raw) || FillerExact.Contains(norm)) return false;
            if (IsLikelyMediaChatter(raw)) return false;
            if (Utterance.Refusal(raw) || Utterance.IsQuestion(raw)) return false;
            if (PlaybackCommand.Parse(raw)!=null || QuickButton.IsMedia(raw)) return true;
            if (externalMediaPlaying && !HasWakeAddress(raw) && !IsDirectMediaRequest(raw)) return false;
            if (Utterance.Observe(raw) && !Utterance.Direct(raw)) return false;
            return ActionIntent.IsMatch(raw) || Utterance.Direct(raw) || SiteSearchCommand.IsMatch(norm);
        }
    }
}
