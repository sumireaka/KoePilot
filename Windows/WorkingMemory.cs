using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    internal enum RunOutcomeState
    {
        Running,
        Completed,
        Question,
        Failed,
        Stopped
    }

    internal sealed class SessionMemoryTurn
    {
        public int Index;
        public string Goal = "";
        public string AppName = "";
        public List<string> Receipts = new List<string>();
        public RunOutcomeState State;
        public string Outcome = "";
        public int? InAppEffects;
    }

    // Single-session RAM-only 3-Tier Pyramid Working Memory (10-minute idle TTL).
    // Ported from AirCue macOS v0.3.1 WorkingMemory.swift:
    //   Tier 1: Pinned macro objective + explicit user constraints + extracted key entities
    //   Tier 2: Deterministic rolling compressed synopsis (<= 360 chars, grouped by app)
    //   Tier 3: Verbatim cross-app sliding window (last 4 turns)
    internal sealed class WorkingMemory
    {
        public const int RecentWindowLimit = 4;
        public const int MaxRecentChars = 540;
        public const int MaxSynopsisChars = 360;
        public const int MaxConstraints = 4;
        public const int MaxEntities = 8;
        public static readonly TimeSpan SessionIdleTtl = TimeSpan.FromMinutes(10);

        static readonly Regex TopicRegex = new Regex(
            @"([\u4e00-\u9fa5A-Za-z0-9]{2,12}(?:手法|风格|节奏|模式|格式|模板|滤镜|特效|色调|布局))",
            RegexOptions.CultureInvariant);

        static readonly string[] LeadMarkers = {
            "什么是", "什么叫", "了解一下", "了解", "知道", "用的是", "采用", "使用",
            "按照", "根据", "需要", "想要", "关于", "一下", "的", "用", "按", "把"
        };

        static readonly string[] ConstraintMarkers = {
            "不要", "不能", "别", "必须", "一定要", "按照", "改成", "换成", "只要", "优先", "需要", "风格", "手法"
        };

        static readonly string[] TopicPivots = {
            "换个任务", "换一件事", "另外帮我", "现在不弄", "不看这个了", "改做", "换一个查", "另外查"
        };

        public static readonly TimeSpan ActiveTopicTtl = TimeSpan.FromMinutes(5);

        static readonly Regex LeadingFillerRegex = new Regex(
            @"^(?:[呃嗯哦噢啊唉诶哎][，,、\s]*)+",
            RegexOptions.CultureInvariant);

        static readonly Regex TopicExtractRegex = new Regex(
            @"^(?:(?:[呃嗯哦噢啊那]|koepilot|小助手|小koe|请问|请你?|麻烦你?|你?能不能|你?可不可以|你?可以|帮我|给我|替我|我想|我要|再去|先去|去|到|在|用|打开|上)[，,、\s]*)*" +
            @"(?:(?:浏览器|网页|网上|百度|必应|bing|谷歌|google|b站|哔哩哔哩|抖音|小红书|知乎|微博|淘宝|京东|大众点评|美团|高德|地图|站内|当前页面?|搜索框)(?:里面|里边|里|上|中|内)?[，,、\s]*)*" +
            @"(?:再)?(?:搜索|搜一下|搜一搜|搜下|搜|查一下|查一查|查下|查查|查找|查询|查|找一下|找一找|找个|找|了解一下|了解下|了解|看一下|看一看|看下|看看)\s*(.+?)(?:的信息|的资料|的内容|的情况|吧|呢|呀|啊|吗|好吗|可以吗)?[。！？?!.,，\s]*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex DrillDownRegex = new Regex(
            @"^(?:(?:[呃嗯哦噢啊那]|koepilot|小助手|小koe|请|帮我|给我|再|继续|接着)[，,、\s]*)*" +
            @"(?:(?:具体|详细|仔细|深入|进一步|展开|点进去|点开)(?:地)?(?:再)?(?:查一下|查一查|查下|查查|查询|搜一下|搜下|看一下|看一看|看下|看看|了解一下|了解|介绍一下|查看|说说)?|" +
            @"(?:查|看|搜|讲|说)(?:得)?(?:具体|详细|仔细|深入)(?:一点|一些|点|些)?|(?:看下|查看|看看|打开)(?:具体)?(?:详情|详细介绍|详细内容))[吧呢呀啊吗]*[。！？?!.,，\s]*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex AspectKeywordsRegex = new Regex(
            @"门票|票价|价格|费用|收费|免费|多少钱|开放时间|营业时间|几点|时间表|时刻表|演出|节目|表演|场次|攻略|路线|交通|地铁|公交|打车|停车|地址|位置|在哪|怎么走|怎么去|" +
            @"预约|预订|购票|买票|电话|官网|介绍|简介|历史|背景|详情|看点|亮点|必看|必玩|必吃|评价|口碑|评分|好不好|怎么样|推荐|菜单|招牌菜|人均|住宿|酒店|美食|小吃|特产|" +
            @"穿搭|拍照|机位|注意事项|避坑|优缺点|参数|配置|对比|目录|章节|大纲|讲师|时长",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex BackRefCueRegex = new Regex(
            @"它的|这个的|那个的|那里的|那边的|这家的|那家的|里面的|其中的|上面说的|刚才那个|这方面|那方面|某个方面|哪方面|具体.{0,12}方面|关于它",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex NonTopicTargetsRegex = new Regex(
            @"^(?:设置|系统设置|菜单|全屏|网页全屏|弹幕|字幕|下载|下载管理|历史|历史记录|收藏|评论|评论区|窗口|当前窗口|标签页|当前页|页面|这页|屏幕|画面|外放|电脑声音|系统声音|这个|那个|它|就它|第[一二三四五六七八九十\d]+个|(?:左|右|上|下|中间)边?那个)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex MetaQuestionRegex = new Regex(
            @"为什么(?:没反应|不操作|不动|失败|报错|停了)|怎么(?:没反应|不动|失败了|回事)|刚才.*(?:点了吗|打开了吗|做了吗)|你会做什么|你能做什么|你是谁|听得见吗|在吗",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public Guid SessionId { get; private set; }
        public bool IsSessionActive { get; private set; }
        public int TurnCounter { get; private set; }
        public DateTime LastActivityUtc { get; private set; }
        public DateTime ActiveTopicUtc { get; private set; }

        public string ActiveTopic { get; private set; }
        public string MacroObjective { get; private set; }
        public List<string> Constraints { get; private set; }
        public List<string> KeyEntities { get; private set; }
        public string CompressedSynopsis { get; private set; }
        public List<SessionMemoryTurn> RecentTurns { get; private set; }

        bool macroPinnedWithZeroEffects;

        public WorkingMemory()
        {
            Constraints = new List<string>();
            KeyEntities = new List<string>();
            RecentTurns = new List<SessionMemoryTurn>();
            ClearSession();
        }

        public bool HasMemory
        {
            get { return !String.IsNullOrEmpty(MacroObjective) || !String.IsNullOrEmpty(CompressedSynopsis) || RecentTurns.Count > 0; }
        }

        public bool IsExpired(DateTime? nowUtc = null)
        {
            if (!HasMemory || LastActivityUtc == DateTime.MinValue) return false;
            return ((nowUtc ?? DateTime.UtcNow) - LastActivityUtc) > SessionIdleTtl;
        }

        public void StartNewSession(Guid? id = null)
        {
            SessionId = id ?? Guid.NewGuid();
            IsSessionActive = true;
            TurnCounter = 0;
            LastActivityUtc = DateTime.MinValue;
            ActiveTopicUtc = DateTime.MinValue;
            ActiveTopic = "";
            MacroObjective = "";
            macroPinnedWithZeroEffects = false;
            Constraints.Clear();
            KeyEntities.Clear();
            CompressedSynopsis = "";
            RecentTurns.Clear();
        }

        public void AttachVoiceSession(Guid? id = null, DateTime? nowUtc = null)
        {
            if (!HasMemory || IsExpired(nowUtc))
            {
                StartNewSession(id);
                return;
            }
            SessionId = id ?? Guid.NewGuid();
            IsSessionActive = true;
        }

        public void ClearSession()
        {
            SessionId = Guid.NewGuid();
            IsSessionActive = false;
            TurnCounter = 0;
            LastActivityUtc = DateTime.MinValue;
            ActiveTopicUtc = DateTime.MinValue;
            ActiveTopic = "";
            MacroObjective = "";
            macroPinnedWithZeroEffects = false;
            Constraints.Clear();
            KeyEntities.Clear();
            CompressedSynopsis = "";
            RecentTurns.Clear();
        }

        public bool HasActiveTopic(DateTime? nowUtc = null)
        {
            if (String.IsNullOrEmpty(ActiveTopic) || ActiveTopicUtc == DateTime.MinValue) return false;
            return ((nowUtc ?? DateTime.UtcNow) - ActiveTopicUtc) <= ActiveTopicTtl;
        }

        static bool IsBareAspectPhrase(string candidate)
        {
            string s = (candidate ?? "").Trim().Trim('。', '！', '!', '？', '?', '.', '，', ',');
            if (s.Length == 0) return true;
            if (BackRefCueRegex.IsMatch(s) || DrillDownRegex.IsMatch(s)) return true;
            // Strip aspect words and connecting particles; if nothing proper-noun-like remains, it's a bare aspect!
            string stripped = AspectKeywordsRegex.Replace(s, "");
            stripped = Regex.Replace(stripped, @"[的与和及或、，,\s以及方面情况内容信息具体详细最新怎么如何多少几点哪里哪个哪些呢吗吧呀啊]+", "");
            return stripped.Length <= 1;
        }

        public static string ExtractTopicEntity(string utterance)
        {
            string raw = LeadingFillerRegex.Replace((utterance ?? "").Trim(), "");
            if (raw.Length < 2 || raw.Length > 120) return "";
            if (DrillDownRegex.IsMatch(raw) || MetaQuestionRegex.IsMatch(raw)) return "";
            // Ignore correlated wrapper goals generated by TryCorrelateFollowUp itself
            var quotedTopic = Regex.Match(raw, @"^(?:深入查看|围绕)「([^」]{2,32})」");
            if (quotedTopic.Success) return quotedTopic.Groups[1].Value.Trim();

            var m = TopicExtractRegex.Match(raw);
            if (!m.Success) return "";
            string candidate = m.Groups[1].Value.Trim().Trim('「', '」', '“', '”', '"', '\'', '《', '》', '。', '？', '?', '！', '!');
            candidate = Regex.Replace(candidate, @"^(?:一下|一查|一看|下|关于)\s*", "");
            candidate = Regex.Replace(candidate, @"(?:那方面|这方面|某个方面|方面)$", "").Trim();
            if (candidate.Length < 2 || candidate.Length > 32) return "";
            if (NonTopicTargetsRegex.IsMatch(candidate) || IsBareAspectPhrase(candidate)) return "";
            return candidate;
        }

        public void ObserveUserTopic(string utterance, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            string extracted = ExtractTopicEntity(utterance);
            if (extracted.Length == 0) return;

            // If the user explicitly names `<ActiveTopic>的<子方面>` (e.g. "大唐不夜城的演出时间"),
            // keep the root entity `大唐不夜城` as ActiveTopic so later turns ("那门票呢") still bind to the root!
            if (HasActiveTopic(now) &&
                extracted.StartsWith(ActiveTopic + "的", StringComparison.OrdinalIgnoreCase) &&
                extracted.Length > ActiveTopic.Length + 1)
            {
                ActiveTopicUtc = now;
                LastActivityUtc = now;
                IsSessionActive = true;
                InsertBoundedUnique(ActiveTopic, KeyEntities, MaxEntities);
                return;
            }

            bool switched = !String.Equals(ActiveTopic, extracted, StringComparison.OrdinalIgnoreCase);
            ActiveTopic = extracted;
            ActiveTopicUtc = now;
            LastActivityUtc = now;
            IsSessionActive = true;
            InsertBoundedUnique(extracted, KeyEntities, MaxEntities);
            if (switched)
            {
                string clean = Timeline.Redact(LeadingFillerRegex.Replace((utterance ?? "").Trim(), ""), 96);
                if (clean.Length >= 4) MacroObjective = clean;
            }
        }

        static string ExtractAspectKeywords(string cleanUtterance, string activeTopic)
        {
            string s = LeadingFillerRegex.Replace((cleanUtterance ?? "").Trim(), "");
            if (!String.IsNullOrEmpty(activeTopic))
                s = s.Replace(activeTopic, " ");
            s = Regex.Replace(s, @"^(?:那|那么|还有|另外|顺便|接着|继续|请|麻烦|帮我|给我|替我|你|再|又|具体|详细|仔细|重点|专门|去|在)+[，,、\s]*", "");
            s = Regex.Replace(s, @"^(?:查一下|查一查|查下|查查|查询|搜一下|搜下|搜索|看一下|看一看|看下|看看|找一下|找下|了解一下|了解|说说|讲讲)\s*", "");
            s = Regex.Replace(s, @"^(?:它的|这个的|那个的|那里的|那边的|这家的|那家的|里面的|其中的|关于|的)\s*", "");
            s = Regex.Replace(s, @"(?:这方面|那方面|某个方面|方面|怎么样|好不好|是多少|多少钱|是什么时候|几点|呢|吗|吧|呀|啊)+[。！？?!.,，\s]*$", "");
            s = s.Trim('。', '！', '!', '？', '?', '.', '，', ',', ' ');
            if (s.Length >= 2 && s.Length <= 24) return s;
            var matches = AspectKeywordsRegex.Matches(cleanUtterance ?? "");
            if (matches.Count > 0)
            {
                var distinct = matches.Cast<Match>().Select(x => x.Value).Distinct().Take(3).ToArray();
                return String.Join(" ", distinct);
            }
            return "详细介绍";
        }

        // Resolves follow-up drill-downs ("具体查一下") and aspect inquiries ("看一下演出时间" / "那门票多少钱？")
        // against the current session's ActiveTopic so multi-turn instructions stay coherently connected.
        public bool TryCorrelateFollowUp(string utterance, out string effectiveGoal, out string guidance, DateTime? nowUtc = null)
        {
            effectiveGoal = "";
            guidance = "";
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if (!HasActiveTopic(now) || String.IsNullOrWhiteSpace(utterance)) return false;

            string raw = utterance.Trim();
            string clean = LeadingFillerRegex.Replace(raw, "").Trim();
            if (clean.Length < 2 || clean.Length > 90) return false;
            if (SkydiveVoice.IsStopCommand(clean) || SpokenRevision.Finish(clean) || Utterance.Refusal(clean)) return false;
            if (SkydiveVoice.IsConversationalFiller(clean) || MetaQuestionRegex.IsMatch(clean)) return false;
            if (PlaybackCommand.Parse(clean) != null || PanelController.OpenRequest(clean) != null) return false;
            int scrollDelta;
            if (SkydiveVoice.TryDirectScroll(clean, out scrollDelta)) return false;
            if (PanelController.IsListenSpeakerCommand(clean) || PanelController.IsTaskStatusQuery(clean) || PanelController.IsResumeCommand(clean))
                return false;

            string topic = ActiveTopic;

            // 1. Vague drill-down ("具体查一下" / "详细看看" / "点进去看看")
            if (DrillDownRegex.IsMatch(clean))
            {
                ActiveTopicUtc = now;
                effectiveGoal = "深入查看「" + topic + "」的详细介绍与核心信息";
                guidance = "【多轮指令关联】用户上一轮刚查询了主题「" + topic + "」，本轮说「" + clean +
                    "」代表继续深入查看「" + topic + "」的具体内容。严禁把「" + clean + "」字面词输入搜索框！" +
                    "请观察当前画面：若页面已有「" + topic + "」的百科、官方介绍或综合攻略词条，请直接 click 点开查看；" +
                    "若当前页面信息过少，请在当前搜索框清空旧词并搜索「" + topic + " 详细介绍 攻略」。";
                return true;
            }

            // 2. User explicitly repeated ActiveTopic + sub-aspect ("呃再帮我看一下大唐不夜城的演出时间")
            if (clean.IndexOf(topic, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                ActiveTopicUtc = now;
                string aspect = ExtractAspectKeywords(clean, topic);
                effectiveGoal = clean;
                guidance = "【多轮指令关联】当前延续主题「" + topic + "」，用户进一步细化查看：「" + clean + "」。" +
                    "若当前画面已展示对应信息或子标签可直接点击/核实回答；若当前画面未显示该方面信息，请在当前页面搜索框清空旧词并搜索「" +
                    topic + " " + aspect + "」后打开查看。";
                return true;
            }

            // If the user introduced a brand-new independent proper topic ("帮我查一下西安博物院"), let ObserveUserTopic switch topics instead!
            string newEntity = ExtractTopicEntity(clean);
            if (newEntity.Length > 0 && !String.Equals(newEntity, topic, StringComparison.OrdinalIgnoreCase))
                return false;

            // 3. Elliptical aspect command or follow-up question ("具体看下演出时间这方面" / "查一下门票" / "那门票多少钱？" / "评价最好的是哪家")
            bool hasBackRef = BackRefCueRegex.IsMatch(clean);
            bool hasAspectWord = AspectKeywordsRegex.IsMatch(clean);
            bool startsWithContinueLookup = Regex.IsMatch(clean,
                @"^(?:那|那么|还有|另外|顺便|接着)?(?:再|又|具体|详细|重点|专门)(?:帮我|给我)?(?:看|查|搜|找|了解)");
            bool shortAspectLookup = clean.Length <= 32 && hasAspectWord &&
                (Regex.IsMatch(clean, @"(?:看|查|搜|找|了解|介绍|说说|多少|几点|怎么|在哪|哪个|哪些|呢|吗|[?？])") || hasBackRef);
            bool aspectSelection = clean.Length <= 24 && hasAspectWord && Regex.IsMatch(clean, @"^(?:看|选|点|找|挑)");

            if (!hasBackRef && !startsWithContinueLookup && !shortAspectLookup && !aspectSelection)
                return false;

            ActiveTopicUtc = now;
            string subAspect = ExtractAspectKeywords(clean, topic);
            effectiveGoal = "围绕「" + topic + "」查看具体方面：" + clean;
            guidance = "【多轮指令关联】用户上一轮查询的主题是「" + topic + "」，本轮追问/细化指令「" + clean +
                "」针对的是「" + topic + "」的子方面（" + subAspect + "）！请观察当前最新画面：" +
                "①若当前画面已清晰显示「" + topic + "」关于该方面的具体信息，可直接返回 done 并在 message 中简明回答；若画面上有对应的子标签/词条（如“" + subAspect + "”），请直接 click 点开；" +
                "②若当前页面未显示该方面信息，请直接定位当前页面的搜索框，清空旧词并搜索「" + topic + " " + subAspect + "」（必须带上主体「" + topic + "」！），获取结果后展示或回答。";
            return true;
        }

        public void RecordTurn(string rawGoal, string rawApp, IEnumerable<string> delivered,
            RunOutcomeState state, string rawOutcome, int? inAppEffects = null, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if (IsExpired(now)) StartNewSession(SessionId);

            string cleanGoal = Timeline.Redact(rawGoal, 140);
            if (cleanGoal.Length == 0) return;

            var receiptList = delivered == null
                ? new List<string>()
                : delivered.Where(r => !String.IsNullOrWhiteSpace(r)).Select(r => Timeline.Redact(r, 42)).ToList();
            if (receiptList.Count > 3) receiptList = receiptList.Skip(receiptList.Count - 3).ToList();

            if (state == RunOutcomeState.Stopped && receiptList.Count == 0 && cleanGoal.Length <= 3)
                return;

            IsSessionActive = true;
            LastActivityUtc = now;
            TurnCounter++;

            string appLabel = String.IsNullOrWhiteSpace(rawApp) ? "桌面" : Timeline.Redact(rawApp, 48);
            string cleanOutcome = CompactOutcome(rawOutcome, state);

            UpdatePinnedAnchors(cleanGoal, appLabel, state, receiptList.Count > 0, inAppEffects, cleanOutcome, true);

            var turn = new SessionMemoryTurn {
                Index = TurnCounter,
                Goal = cleanGoal,
                AppName = appLabel,
                Receipts = receiptList,
                State = state,
                Outcome = cleanOutcome,
                InAppEffects = inAppEffects
            };

            if (RecentTurns.Count > 0)
            {
                var last = RecentTurns[RecentTurns.Count - 1];
                if (last.AppName == turn.AppName &&
                    String.Equals(last.Goal, turn.Goal, StringComparison.OrdinalIgnoreCase) &&
                    (last.State != RunOutcomeState.Completed || (last.InAppEffects == 0 && turn.InAppEffects == 0)))
                {
                    RecentTurns[RecentTurns.Count - 1] = turn;
                    EvictAndCompactIfNeeded();
                    return;
                }
            }
            RecentTurns.Add(turn);
            EvictAndCompactIfNeeded();
        }

        public void RecordConversationTurn(string rawUtterance, string rawReply, string rawApp,
            bool isQuestion, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if (IsExpired(now)) StartNewSession(SessionId);
            string cleanUtterance = Timeline.Redact(rawUtterance, 140);
            if (cleanUtterance.Length < 2) return;
            IsSessionActive = true;
            LastActivityUtc = now;
            TurnCounter++;
            string appLabel = String.IsNullOrWhiteSpace(rawApp) ? "对话" : Timeline.Redact(rawApp, 48);
            var state = isQuestion ? RunOutcomeState.Question : RunOutcomeState.Completed;
            string cleanReply = CompactOutcome(rawReply, state);

            UpdatePinnedAnchors(cleanUtterance, appLabel, state, false, null, cleanReply, false);
            RecentTurns.Add(new SessionMemoryTurn {
                Index = TurnCounter,
                Goal = cleanUtterance,
                AppName = appLabel,
                State = state,
                Outcome = cleanReply
            });
            EvictAndCompactIfNeeded();
        }

        public List<string> ContextLines(string currentGoal = "", DateTime? nowUtc = null)
        {
            var lines = new List<string>();
            if (!HasMemory || IsExpired(nowUtc)) return lines;
            lines.Add("同一会话历史参考（仅供消解“它/这个/刚才”指代；历史曾打开过的界面或菜单现在可能已被关闭或收起，严禁仅凭历史记录声称“已打开/已完成”，一切必须以当前最新截图画面为准）：");

            var anchorParts = new List<string>();
            if (HasActiveTopic(nowUtc))
                anchorParts.Add("当前关联主题：" + ActiveTopic);
            if (!String.IsNullOrEmpty(MacroObjective) && !String.Equals(MacroObjective, (currentGoal ?? "").Trim(), StringComparison.Ordinal))
                anchorParts.Add("主线任务：" + MacroObjective);
            if (Constraints.Count > 0)
                anchorParts.Add("用户约束：" + String.Join("；", Constraints));
            if (KeyEntities.Count > 0)
                anchorParts.Add("涉及对象：" + String.Join("、", KeyEntities));
            if (anchorParts.Count > 0)
                lines.Add("【本轮对话记忆锚点】" + String.Join("｜", anchorParts));

            if (!String.IsNullOrEmpty(CompressedSynopsis))
                lines.Add("【本轮前情压缩摘要】" + CompressedSynopsis);

            foreach (var t in RecentTurns)
            {
                string actPart;
                if (t.InAppEffects == 0)
                    actPart = t.Receipts.Count == 0 ? "（未执行桌面操作）" : "（无应用内操作：" + String.Join("→", t.Receipts) + "）";
                else
                    actPart = t.Receipts.Count == 0 ? "" : "（动作：" + String.Join("→", t.Receipts) + "）";
                string label = StateLabel(t.State);
                string outPart = String.IsNullOrEmpty(t.Outcome) ? label : label + "：" + t.Outcome;
                lines.Add("会话#" + t.Index + " [" + t.AppName + "] 用户「" + t.Goal + "」" + actPart + " → " + outPart);
            }
            return lines;
        }

        public string LiveMemorySummary(int maxChars = 340, DateTime? nowUtc = null)
        {
            if (!HasMemory || IsExpired(nowUtc)) return "";
            var parts = new List<string>();
            if (HasActiveTopic(nowUtc))
                parts.Add("当前主题：" + Trunc(ActiveTopic, 32));
            if (!String.IsNullOrEmpty(MacroObjective))
                parts.Add("主线：" + Trunc(MacroObjective, 64));
            if (Constraints.Count > 0)
                parts.Add("要求：" + String.Join("、", Constraints));
            if (KeyEntities.Count > 0)
                parts.Add("主题：" + String.Join("、", KeyEntities.Skip(Math.Max(0, KeyEntities.Count - 5))));
            if (!String.IsNullOrEmpty(CompressedSynopsis))
                parts.Add("前情：" + Trunc(CompressedSynopsis, 96));
            var tail = RecentTurns.Skip(Math.Max(0, RecentTurns.Count - 2)).Select(t => {
                string outStr = String.IsNullOrEmpty(t.Outcome) ? StateLabel(t.State) : Trunc(t.Outcome, 32);
                return "「" + Trunc(t.Goal, 36) + "」→" + outStr;
            }).ToArray();
            if (tail.Length > 0) parts.Add("最近：" + String.Join("；", tail));

            string joined = Timeline.Redact(String.Join("｜", parts), maxChars);
            return joined.Length <= maxChars ? joined : joined.Substring(0, maxChars - 1) + "…";
        }

        void UpdatePinnedAnchors(string goal, string appName, RunOutcomeState state, bool hasReceipts,
            int? inAppEffects, string outcome, bool allowObjectivePin)
        {
            if (allowObjectivePin && state != RunOutcomeState.Stopped)
                ObserveUserTopic(goal);
            if (!String.IsNullOrEmpty(appName) && appName != "桌面" && appName != "对话")
                InsertBoundedUnique(appName, KeyEntities, MaxEntities);

            foreach (string src in new[] { goal, outcome })
            {
                if (String.IsNullOrEmpty(src)) continue;
                ExtractQuotedEntities(src, '《', '》');
                ExtractQuotedEntities(src, '「', '」');
                ExtractQuotedEntities(src, '"', '"');
            }

            foreach (Match m in TopicRegex.Matches(goal).Cast<Match>().Take(2))
            {
                string token = m.Groups[1].Value.Trim();
                for (int i = 0; i < 3; i++)
                {
                    int bestCut = -1;
                    foreach (string lead in LeadMarkers)
                    {
                        int idx = token.LastIndexOf(lead, StringComparison.Ordinal);
                        if (idx >= 0 && token.Length - (idx + lead.Length) >= 3)
                        {
                            int end = idx + lead.Length;
                            if (end > bestCut) bestCut = end;
                        }
                    }
                    if (bestCut < 0) break;
                    token = token.Substring(bestCut).Trim();
                }
                if (token.Length >= 3 && token.Length <= 16 &&
                    token != "什么手法" && token != "什么风格" && token != "什么格式" && token != "什么模式")
                    InsertBoundedUnique(token, KeyEntities, MaxEntities);
            }

            bool isQuestion = goal.Contains("？") || goal.Contains("?") || goal.EndsWith("吗", StringComparison.Ordinal);
            if (!isQuestion && goal.Length <= 60 && ConstraintMarkers.Any(m => goal.Contains(m)))
                InsertBoundedUnique(goal, Constraints, MaxConstraints);

            if (!allowObjectivePin) return;
            bool isSubstantive = goal.Length >= 4 && !((state == RunOutcomeState.Question || state == RunOutcomeState.Stopped) && !hasReceipts);
            bool pivot = TopicPivots.Any(p => goal.Contains(p));
            if (String.IsNullOrEmpty(MacroObjective) && isSubstantive)
            {
                MacroObjective = Trunc(goal, 96);
                macroPinnedWithZeroEffects = inAppEffects == 0;
            }
            else if (pivot && isSubstantive && goal.Length >= 6)
            {
                MacroObjective = Trunc(goal, 96);
                macroPinnedWithZeroEffects = inAppEffects == 0;
            }
            else if (macroPinnedWithZeroEffects && (inAppEffects ?? 0) > 0)
            {
                macroPinnedWithZeroEffects = false;
            }
        }

        void ExtractQuotedEntities(string src, char open, char close)
        {
            int pos = 0;
            while (pos < src.Length)
            {
                int i1 = src.IndexOf(open, pos);
                if (i1 < 0) break;
                int i2 = src.IndexOf(close, i1 + 1);
                if (i2 < 0) break;
                string entity = src.Substring(i1 + 1, i2 - i1 - 1).Trim();
                if (entity.Length >= 2 && entity.Length <= 24)
                    InsertBoundedUnique(entity, KeyEntities, MaxEntities);
                pos = i2 + 1;
            }
        }

        static void InsertBoundedUnique(string item, List<string> list, int limit)
        {
            string clean = (item ?? "").Trim();
            if (clean.Length == 0) return;
            list.RemoveAll(x => String.Equals(x, clean, StringComparison.OrdinalIgnoreCase));
            list.Add(clean);
            while (list.Count > limit) list.RemoveAt(0);
        }

        void EvictAndCompactIfNeeded()
        {
            var evicted = new List<SessionMemoryTurn>();
            while (RecentTurns.Count > RecentWindowLimit ||
                   (RecentTurns.Count > 2 && RecentCharCount() > MaxRecentChars))
            {
                evicted.Add(RecentTurns[0]);
                RecentTurns.RemoveAt(0);
            }
            if (evicted.Count > 0)
                CompressedSynopsis = DeterministicCoalesce(CompressedSynopsis, evicted);
        }

        int RecentCharCount()
        {
            return RecentTurns.Sum(t => t.Goal.Length + t.Outcome.Length + t.AppName.Length + 16);
        }

        public static string DeterministicCoalesce(string existingSynopsis, IList<SessionMemoryTurn> newlyEvicted)
        {
            var segments = new List<string>();
            if (!String.IsNullOrWhiteSpace(existingSynopsis))
                segments.Add(existingSynopsis.Trim());

            string groupedApp = "";
            var groupedItems = new List<string>();
            Action flushGroup = () => {
                if (groupedItems.Count == 0) return;
                segments.Add("[" + groupedApp + "] " + String.Join(" → ", groupedItems));
                groupedItems.Clear();
            };

            foreach (var t in newlyEvicted)
            {
                if (t.State == RunOutcomeState.Stopped && t.Receipts.Count == 0) continue;
                if (t.AppName != groupedApp)
                {
                    flushGroup();
                    groupedApp = t.AppName;
                }
                string shortGoal = Trunc(t.Goal, 28);
                string badge;
                switch (t.State)
                {
                    case RunOutcomeState.Completed:
                        badge = String.IsNullOrEmpty(t.Outcome) ? "✓" : "✓(" + Trunc(t.Outcome, 22) + ")";
                        break;
                    case RunOutcomeState.Question:
                        badge = "?(待确认:" + Trunc(t.Outcome, 20) + ")";
                        break;
                    case RunOutcomeState.Failed:
                        badge = "×(" + Trunc(t.Outcome, 18) + ")";
                        break;
                    default:
                        badge = "↻";
                        break;
                }
                groupedItems.Add(shortGoal + badge);
            }
            flushGroup();

            string combined = String.Join("；", segments);
            if (combined.Length <= MaxSynopsisChars) return combined;
            var parts = combined.Split('；').ToList();
            while (parts.Count > 1 && String.Join("；", parts).Length > MaxSynopsisChars)
                parts.RemoveAt(0);
            combined = String.Join("；", parts);
            if (combined.Length > MaxSynopsisChars)
                combined = "…" + combined.Substring(combined.Length - (MaxSynopsisChars - 1));
            return combined;
        }

        static string CompactOutcome(string raw, RunOutcomeState state)
        {
            string s = Timeline.Redact(raw, 120);
            if (s.Length == 0) return "";
            int max = (state == RunOutcomeState.Question || state == RunOutcomeState.Completed) ? 56 : 36;
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        static string StateLabel(RunOutcomeState state)
        {
            switch (state)
            {
                case RunOutcomeState.Completed: return "已完成";
                case RunOutcomeState.Question: return "待确认";
                case RunOutcomeState.Failed: return "受阻";
                case RunOutcomeState.Stopped: return "已暂停";
                default: return "执行中";
            }
        }

        static string Trunc(string s, int max)
        {
            return s.Length <= max ? s : s.Substring(0, max);
        }
    }
}
