using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace KoePilot.Windows
{
    // The only capability available before the first verified frame is choosing
    // one application. A proposal is never parsed as a visual action or a batch.
    internal sealed class GoalStart
    {
        internal const string PlanningRules =
            "【通用第一性原理思维链（不要把开放任务退化成盲目关键词搜索）】" +
            "先识别用户的真实终态、硬约束与软偏好，再做因果与前置依赖推演：完成该目标首先依赖哪些决定性前提事实或当前状态？" +
            "明确区分「已知环境信息」「可从本机/当前界面/外部核实的客观前提」「只能由用户本人提供的个人前提」。" +
            "严禁跳过未解决的核心前提直接用空泛词盲搜（例如未确认位置与对应日期天气就盲搜“城市周边攻略”、未看实际系统占用就搜“为什么卡”、未看目录文件就动手）。" +
            "把模糊偏好转为结合真实前提的可核对标准（例如轻松=结合天气与气温优先舒适低体力去处、少换乘、留足休息时间与备选；省心=按维护量与售后比较）。" +
            "不虚构用户的城市、位置、预算、权限或未亲眼看到的事实。核心个人前提无法从本机合理核实且确实阻塞后续规划时，只问一个最关键的问题。" +
            "每一步都对照现实反思：若画面信息与已知事实、约束或常识矛盾（如地区不符、短剪辑、无关页面或登录墙），立刻识别偏差并调整路径，只补缺项，最后逐项核验。";

        internal const string Prompt =
            "goal_start：你是 KoePilot 的轻量规划大脑（像贾维斯一样的智能桌面助手）。当前尚未开始操控桌面应用，请先像聪明人类助手一样从第一性原理推演整件事的前置依赖，再决定最合理的一步。" +
            PlanningRules +
            "你有四种合法决策（必须返回单个 JSON 对象 {...}，严禁返回 JSON 数组 [...]，禁止输出点击/坐标/按键/路径/网址或额外字段）：\n" +
            "1) 只读核实前置信息（强烈优先！不要为了查定位、查天气、查系统负载、查目录或查公开资料就盲目打开浏览器敲搜索框）：\n" +
            "   {\"thought\":\"先核实什么前提、为什么\",\"prerequisites\":[\"未解前提\"],\"tool\":\"location_weather|web_research|system_health|list_folder\",\"query\":\"具体查询内容（location_weather留空表示自动近似定位并查实时与本周末天气，或填城市名；web_research填具体要核实的客观问题；system_health留空；list_folder填桌面/下载/文档）\",\"plan\":\"简短下一步思路\"}\n" +
            "2) 直接综合交付（仅当目标不需要打开软件、播放视频、写文件、改系统设置或整理文件，且所有关键前提与事实已核实完备时）：\n" +
            "   {\"thought\":\"基于已核实事实的推理\",\"app\":\"\",\"answer\":\"给用户的完整、具体、可执行结论与建议（最多600字）\",\"summary_points\":[\"2到6条精炼结论要点，用于浮卡展示\"],\"plan\":\"简短总结\"}\n" +
            "3) 精准追问（仅当缺少只有用户本人知道且无法通过工具/本机核实的关键个人前提时）：\n" +
            "   {\"thought\":\"缺什么关键前提\",\"app\":\"\",\"plan\":\"向用户提出的一个最关键简短问题\"}\n" +
            "4) 启动应用进入桌面执行（当目标需要播放视频、写入记事本/文档、修改系统设置、整理文件或操作软件，且前置调研已完成或需在软件内执行时）：\n" +
            "   {\"thought\":\"目标与前置推演\",\"prerequisites\":[\"仍需在软件内核实的条件，无则空数组\"],\"app\":\"候选中的原名\",\"plan\":\"从当前状态到最终交付的分步计划（最多240字）\",\"outcomes\":[\"1到6项可独立验收的最终结果\"],\"assumptions\":\"可撤销的偏好假设或空串\",\"alternative\":\"遇阻时的另一条路径\"}。" +
            "约束：JSON 中不要出现 null、未列出字段或额外说明文字，不需要的字段直接省略；禁止虚构未查证的事实；禁止跳过未解决的前置条件；涉及登录、付费、发送、删除等操作必须交由用户确认。";

        internal sealed class FormatError : InvalidOperationException
        {
            public readonly string Code;
            internal FormatError(string message, string code) : base(message) { Code = code ?? ""; }
        }

        internal string App, Plan, Assumptions, Alternative, Thought, Tool, Query, Answer;
        internal string[] Outcomes, Prerequisites, SummaryPoints;

        internal bool IsGather { get { return !String.IsNullOrEmpty(Tool); } }
        internal bool IsDirectAnswer { get { return String.IsNullOrEmpty(Tool) && String.IsNullOrEmpty(App) && !String.IsNullOrEmpty(Answer); } }

        internal static bool RequiresDesktopAction(string goal)
        {
            string s = (goal ?? "").Trim();
            if (s.Length == 0) return false;
            return Regex.IsMatch(s,
                @"记事本|文档|表格|word|excel|ppt|powerpoint|wps|保存|写入|整理到|整理成|归档|分类到|" +
                @"(?:打开|整理|分类|归档|移动|清理|新建|创建|删除|重命名).{0,16}(?:文件夹|目录|桌面|下载|文档)|" +
                @"播放|观看|收听|全屏|选集|第[零一二两三四五六七八九十百\d]+[集期话季]|(?:我想|我要|帮我)看\s*《|" +
                @"打开|启动|关掉|关闭|系统设置|系统托盘|任务栏|显示秒数|亮度|音量|壁纸|计算器|画图|微信|qq|剪映|b站|抖音|bilibili",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        internal string Context()
        {
            return "【起步规划，仅为建议，不能作为证据或增加权限】" +
                new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new {
                    推演 = Thought ?? "", 前置条件 = Prerequisites ?? new string[0],
                    计划 = Plan, 须核验 = Outcomes, 暂定偏好 = Assumptions, 受阻备选 = Alternative
                });
        }

        // Only fill an explicitly requested, low-risk slot. A short utterance
        // must never be interpreted as permission to approve an operation.
        internal static string WithDetail(LiveTaskCheckpoint task, string reply, DateTime now)
        {
            if (task == null || !task.NeedsGoalDetail || task.Phase != LiveTaskPhase.AwaitingUser ||
                !task.StoppedAtUtc.HasValue || now < task.StoppedAtUtc.Value ||
                (now - task.StoppedAtUtc.Value).TotalSeconds > 90) return "";
            string q = task.Result ?? "";
            string s = (reply ?? "").Trim().TrimEnd('。', '！', '!', '.');
            if (s.Length < 2 || s.Length > 48 || Utterance.Refusal(s) || Utterance.IsQuestion(s) ||
                SkydiveVoice.IsStopCommand(s) || DualBrain.IsProtectedGate(task.Goal, q, s) ||
                DualBrain.IsProtectedGate("", "", q) || Regex.IsMatch(s, @"打开|点击|执行|取消|同意|确认|继续|停止|退出|关掉|关闭|删|发给|购买|转账|下单|付款|允许|授权|提交|密码|账号|别|不要"))
                return "";
            bool asksLocation = Regex.IsMatch(q, "出发|起点|出行城市|所在的?城市|哪个城市|什么城市|城市|位置|从哪");
            bool asksBudget = Regex.IsMatch(q, "预算|价位|价格区间|多少钱|费用上限|花费");
            bool asksDate = Regex.IsMatch(q, "日期|哪天|什么时候|时间|周几|星期几|几天");
            bool asksPeople = Regex.IsMatch(q, "人数|几个人|几位|多少人|同行");
            if (!asksLocation && !asksBudget && !asksDate && !asksPeople) return "";

            const string number = @"[0-9一二两三四五六七八九十百千万零点]{1,8}";
            var clauses = Regex.Split(s, @"[，,、；;]+").Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();
            if (clauses.Length == 0 || clauses.Length > 3) return "";
            bool hitAsked = false;
            foreach (string c in clauses)
            {
                bool isBudget = Regex.IsMatch(c, "^(?:预算|人均|最多|不超过|大约|大概)?(?:是|为|不超过)?" + number + "(?:元|块钱?|人民币)(?:上下|左右|以内)?$") ||
                    Regex.IsMatch(c, "^(?:预算|人均)(?:是|为|不超过|最多|大约|大概)?" + number + "(?:上下|左右|以内)?$");
                bool isDate = Regex.IsMatch(c, @"^(?:时间|日期)?(?:是|为)?(?:今天|明天|后天|(?:这|下|本)?(?:周|星期)[一二三四五六日天末]|\d{1,2}月\d{1,2}[日号])(?:上午|下午|晚上)?$");
                bool isPeople = Regex.IsMatch(c, "^(?:一共|我们)?" + number + "个?(?:人|大人|成人)$");
                bool isLocation = !isBudget && !isDate && !isPeople &&
                    (Regex.IsMatch(c, @"^(?:从[\u4e00-\u9fa5]{2,10}(?:出发|走)?|[\u4e00-\u9fa5]{2,10}出发|(?:我?在|出发地|起点|所在城市|城市)是?[\u4e00-\u9fa5]{2,10})$") ||
                     (asksLocation && Regex.IsMatch(c, @"^[\u4e00-\u9fa5]{2,8}$") &&
                      !Regex.IsMatch(c, @"^(?:好的|可以|行吧|算了|随便|不知道|没有|不用|不需要|都可以|没关系)$")));
                if (!isLocation && !isBudget && !isDate && !isPeople) return "";
                if (asksLocation && isLocation || asksBudget && isBudget || asksDate && isDate || asksPeople && isPeople)
                    hitAsked = true;
            }
            string merged = task.Goal + "，补充条件：" + s;
            return hitAsked && merged.Length <= 600 ? merged : "";
        }

        internal static bool CanPlan(string goal)
        {
            if (String.IsNullOrWhiteSpace(goal) || goal.Length > 600 || Utterance.Refusal(goal) ||
                Utterance.Context(goal) || Utterance.NeedsClarification(goal) ||
                SkydiveVoice.IsLikelyMediaChatter(goal, false) || SkydiveVoice.IsDirectMediaRequest(goal) ||
                SkydiveVoice.IsStopCommand(goal) || ApiAccess.MentionsKey(goal)) return false;
            string body = Utterance.RequestBody(goal);
            if (Regex.IsMatch(body, @"当前(?:的)?(?:画面|页|网页|窗口|文档|界面|屏幕|标签|文件|应用|视频|图片|选项|表格|内容|目录|对话|聊天|搜索框)|" +
                @"[这那]个(?!周|月|季度|星期|假期|冬天|夏天)|这里|那里|刚才|这[一张份条幅页段]|上述|选中|剪贴板|屏幕上|" +
                @"^(?:点|双击|按|输入|键入|复制|粘贴|关闭|退出|滚|向[上下]|往[上下]|下一|上一|继续|暂停|返回|快进|拖|选第|看第|播放第|播放[上下]一|听你|听个|看你|讲|解释|告诉我|如何|怎么)"))
                return false;
            bool delegated = AgentIntent.Delegate(goal);
            if (Utterance.IsQuestion(goal) && !delegated) return false;
            return delegated || SkydiveVoice.IsInPageSearchRequest(goal) ||
                Regex.IsMatch(body, @"^(?:搜(?:索|一下)?|查(?:找|看|一下|下)?|找|调研|安排|整理|制作|撰写|写一|做一|生成|规划|创建|新建|打开|启动|设置|配置|播放|观看|收听|看(?!一下|看|屏|图)|听(?!一下)|(?:去|在|到|用).{1,24}(?:搜|查|找|写|做|看|播|开|整理|创建)).{1,}$|" +
                    @"^(?:search|find|watch|research|prepare|create|organize|play|open)\s+\S", RegexOptions.IgnoreCase);
        }

        const string Quoted = @"""(?>[^""\\\x00-\x1f]|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""";
        const string Field = @"""(?<key>app|plan|assumptions|alternative|outcomes|thought|prerequisites|tool|query|answer|summary_points)""\s*:\s*(?:" + Quoted +
            @"|\[\s*(?:" + Quoted + @"(?:\s*,\s*" + Quoted + @"){0,7})?\s*\])";
        static readonly Regex Shape = new Regex(@"\A\{\s*" + Field + @"(?:\s*,\s*" + Field + @"){1,10}\s*\}\z");

        static string Detail(Dictionary<string, object> map, string key, int maxLen = 320, bool allowLines = false)
        {
            if (!map.ContainsKey(key)) return "";
            object rawVal = map[key];
            if (!(rawVal is string))
                throw new FormatError("启动计划说明无效，未打开应用。", "type:" + key);
            string value = (string)rawVal;
            if (value.Length > maxLen || Vision.UnsafeDisplay(value, allowLines))
                throw new FormatError("启动计划说明无效，未打开应用。", "len_or_ctrl:" + key);
            if (!allowLines) return Timeline.Redact(value, maxLen).Trim();
            var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var clean = new List<string>(lines.Length);
            foreach (string line in lines) clean.Add(Timeline.Redact(line, maxLen));
            string joined = String.Join("\n", clean).Trim();
            return joined.Length <= maxLen ? joined : joined.Substring(0, maxLen).Trim();
        }

        internal static GoalStart Parse(string reply, string[] offered)
        {
            string raw = Vision.SanitizeJsonCommas(Vision.Content(reply, true));
            var match = Shape.Match(raw);
            if (!match.Success) throw new FormatError("启动计划格式无效，未打开应用。", "shape");
            var map = Vision.ReadObject(raw);
            if (map.Count != match.Groups["key"].Captures.Count)
                throw new FormatError("启动计划格式无效，未打开应用。", "duplicate_key");
            string tool = Detail(map, "tool", 40).ToLowerInvariant();
            string query = Detail(map, "query", 320);
            string answer = Detail(map, "answer", 2400, true);
            string thought = Timeline.Redact(Detail(map, "thought", 600, true), 600);
            object planObj;
            string planText = (map.TryGetValue("plan", out planObj) && planObj is string) ? ((string)planObj).Trim() : "";
            if (planText.Length > 600 || Vision.UnsafeDisplay(planText, true))
                throw new FormatError("启动计划格式无效，未打开应用。", "plan_invalid");
            planText = Timeline.Redact(planText, 600);

            if (tool.Length > 0)
            {
                if (!AgentTools.IsAllowed(tool))
                    throw new InvalidOperationException("规划选择了不允许的只读工具，已停止。");
                if (map.ContainsKey("app") && !String.IsNullOrWhiteSpace(Convert.ToString(map["app"])))
                    throw new FormatError("启动计划格式无效，未打开应用。", "tool_with_app");
                var prereqs = map.ContainsKey("prerequisites") ?
                    Vision.StringList(map, "prerequisites", 6, 160).Select(x => Timeline.Redact(x, 160)).ToArray() : new string[0];
                return new GoalStart {
                    App = "", Tool = tool, Query = query, Thought = thought,
                    Plan = planText.Length > 0 ? Timeline.Redact(planText, 480) : AgentTools.StatusLabel(tool),
                    Prerequisites = prereqs, Outcomes = new string[0], SummaryPoints = new string[0],
                    Assumptions = Detail(map, "assumptions"), Alternative = Detail(map, "alternative")
                };
            }

            if (answer.Length > 0)
            {
                if (map.ContainsKey("app") && !String.IsNullOrWhiteSpace(Convert.ToString(map["app"])))
                    throw new FormatError("启动计划格式无效，未打开应用。", "answer_with_app");
                var points = map.ContainsKey("summary_points") ?
                    Vision.StringList(map, "summary_points", 8, 200).Select(x => Timeline.Redact(x, 200)).ToArray() : new string[0];
                return new GoalStart {
                    App = "", Tool = "", Query = "", Answer = answer, Thought = thought,
                    Plan = planText.Length > 0 ? Timeline.Redact(planText, 480) : Timeline.Redact(answer, 240),
                    SummaryPoints = points, Outcomes = new string[0], Prerequisites = new string[0],
                    Assumptions = Detail(map, "assumptions"), Alternative = Detail(map, "alternative")
                };
            }

            object app;
            if (!map.TryGetValue("app", out app) || !(app is string) || String.IsNullOrWhiteSpace(planText))
                throw new FormatError("启动计划格式无效，未打开应用。", "missing_app_or_plan");
            string name = ((string)app).Trim();
            if (name.Length > 0 && (!offered.Contains(name) || !Programs.ContainsKey(name) || AppCatalog.IsBlockedName(name)))
                throw new InvalidOperationException("规划选择了不可用的应用，已停止启动。");
            var items = map.ContainsKey("outcomes") ?
                Vision.StringList(map, "outcomes", 6, 160).Select(x => Timeline.Redact(x, 160)).ToArray() : new string[0];
            if (items.Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
                throw new InvalidOperationException("启动计划包含重复的验收项，未打开应用。");
            var reqs = map.ContainsKey("prerequisites") ?
                Vision.StringList(map, "prerequisites", 6, 160).Select(x => Timeline.Redact(x, 160)).ToArray() : new string[0];
            return new GoalStart { App = name, Tool = "", Query = "", Answer = "", Plan = Timeline.Redact(planText, 480).Trim(),
                Outcomes = items, Prerequisites = reqs, SummaryPoints = new string[0], Thought = thought,
                Assumptions = Detail(map, "assumptions"), Alternative = Detail(map, "alternative") };
        }

        // Keep the launch surface narrower than ordinary, screen-verified open_app.
        // No model-provided path, shell argument, downloaded shortcut or fuzzy title.
        static readonly Dictionary<string, string[]> Programs = new Dictionary<string, string[]> {
            { "浏览器", new[] { "msedge", "chrome", "firefox", "brave" } },
            { "Microsoft Edge", new[] { "msedge" } }, { "Google Chrome", new[] { "chrome" } },
            { "Firefox", new[] { "firefox" } },
            { "文件资源管理器", new[] { "explorer" } }, { "记事本", new[] { "notepad" } },
            { "系统设置", new[] { "SystemSettings" } },
            { "计算器", new[] { "calc", "CalculatorApp", "Calculator" } }, { "画图", new[] { "mspaint" } },
            { "Word", new[] { "winword" } }, { "Excel", new[] { "excel" } },
            { "PowerPoint", new[] { "powerpnt" } }, { "WPS", new[] { "wps" } },
            { "网易云音乐", new[] { "cloudmusic" } }, { "微信", new[] { "Weixin", "WeChat" } },
            { "QQ", new[] { "QQ" } }, { "剪映", new[] { "JianyingPro" } }
        };

        internal static bool Matches(string app, string process)
        {
            string[] names;
            return !String.IsNullOrEmpty(app) && Programs.TryGetValue(app, out names) &&
                names.Contains(process, StringComparer.OrdinalIgnoreCase);
        }

        static string ResolveShortcutExe(string expectedExe)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return null;
                object shell = Activator.CreateInstance(shellType);
                if (shell == null) return null;
                foreach (var entry in AppCatalog.Discover())
                {
                    if (entry.IsShellApp || String.IsNullOrWhiteSpace(entry.Path)) continue;
                    string candidate = entry.Path;
                    if (candidate.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            object lnk = shellType.InvokeMember("CreateShortcut",
                                System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { candidate });
                            candidate = lnk == null ? null : Convert.ToString(lnk.GetType().InvokeMember("TargetPath",
                                System.Reflection.BindingFlags.GetProperty, null, lnk, null));
                        }
                        catch (Exception) { continue; }
                    }
                    if (String.IsNullOrWhiteSpace(candidate)) continue;
                    candidate = candidate.Trim().Trim('"');
                    if (Regex.IsMatch(candidate, @"^[A-Za-z]:\\") &&
                        String.Equals(Path.GetFileName(candidate), expectedExe, StringComparison.OrdinalIgnoreCase) &&
                        !AppCatalog.IsBlockedName(candidate) && File.Exists(candidate))
                        return candidate;
                }
            }
            catch (Exception) { }
            return null;
        }

        static string Resolve(string name)
        {
            if (name == "explorer") return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (name == "notepad" || name == "calc") return Path.Combine(Environment.SystemDirectory, name + ".exe");
            string expectedExe = name + ".exe";
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using (var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + expectedExe))
                    {
                        string path = key == null ? null : key.GetValue(null) as string;
                        if (String.IsNullOrWhiteSpace(path)) continue;
                        path = path.Trim().Trim('"');
                        if (Regex.IsMatch(path, @"^[A-Za-z]:\\") &&
                            String.Equals(Path.GetFileName(path), expectedExe, StringComparison.OrdinalIgnoreCase) &&
                            File.Exists(path)) return path;
                    }
                }
                catch (System.Security.SecurityException) { }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
                catch (ArgumentException) { }
            }
            return ResolveShortcutExe(expectedExe);
        }

        static InstalledApp SettingsEntry()
        {
            const string settings = @"shell:AppsFolder\windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
            return AppCatalog.Discover().FirstOrDefault(item => item.IsShellApp &&
                String.Equals(item.Path, settings, StringComparison.OrdinalIgnoreCase));
        }

        static string Executable(string app)
        {
            return Programs[app].Select(Resolve).FirstOrDefault(path => path != null && File.Exists(path));
        }

        internal static string[] Available()
        {
            return Programs.Keys.Where(app => app == "系统设置" ? SettingsEntry() != null : Executable(app) != null).ToArray();
        }

        internal static async Task<bool> LaunchAsync(string app, CancellationToken token)
        {
            var settings = app == "系统设置" ? SettingsEntry() : null;
            string exe = app == "系统设置" ? null : Executable(app);
            if (exe == null && settings == null) return false;
            var existing = Target.Available(true).FirstOrDefault(w => Desktop.GoalProcessId(w.Handle, app, true) != 0);
            Desktop.GuardAuto(null, token);
            if (!Desktop.NoApplicationForeground()) return false;
            bool focusedExisting = false;
            if (existing != null && Desktop.GoalProcessId(existing.Handle, app, true) != 0)
            {
                Desktop.BringWindowToFront(existing.Handle);
                focusedExisting = true;
            }
            else if (settings != null) AppCatalog.Launch(settings);
            else
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })) { }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    throw new InvalidOperationException("未能启动「" + app + "」，请检查应用是否可用。");
                }
            }
            // Launchers can return a stub process or activate an existing window.
            // Wait for the intended foreground to settle, never send blind input.
            var timer = Stopwatch.StartNew();
            IntPtr previous = IntPtr.Zero;
            bool retriedFocus = false, fallbackLaunched = false;
            while (timer.ElapsedMilliseconds < 8000)
            {
                await Task.Delay(120, token).ConfigureAwait(false);
                Desktop.GuardAuto(null, token);
                IntPtr current = Desktop.Foreground();
                if (Desktop.GoalProcessId(current, app, false) == 0)
                {
                    previous = IntPtr.Zero;
                    if (focusedExisting && !retriedFocus && timer.ElapsedMilliseconds >= 650 &&
                        Desktop.GoalProcessId(existing.Handle, app, true) != 0)
                    {
                        retriedFocus = true;
                        Desktop.BringWindowToFront(existing.Handle);
                    }
                    else if (focusedExisting && !fallbackLaunched && timer.ElapsedMilliseconds >= 1400)
                    {
                        fallbackLaunched = true;
                        try
                        {
                            if (settings != null) AppCatalog.Launch(settings);
                            else if (exe != null) using (Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })) { }
                        }
                        catch (Exception) { }
                    }
                    continue;
                }
                if (current == previous) return true;
                previous = current;
            }
            return false;
        }
    }

    internal static partial class Desktop
    {
        internal static bool NoApplicationForeground()
        {
            IntPtr hwnd = Foreground();
            if (hwnd == IntPtr.Zero || IsOwnWindow(hwnd)) return true;
            var cls = new StringBuilder(256);
            GetClassName(hwnd, cls, cls.Capacity);
            return IsShellSurface(cls.ToString());
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);

        // On Win10/11 the top-level PID of a UWP window can identify only
        // ApplicationFrameHost. Require an actual, visible CoreWindow owned
        // by the chosen program; never authorize the host on its own.
        internal static uint GoalProcessId(IntPtr hwnd, string app, bool allowMinimized)
        {
            if (hwnd == IntPtr.Zero || IsOwnWindow(hwnd) || !IsWindowVisible(hwnd) ||
                (!allowMinimized && IsIconic(hwnd))) return 0;
            string process;
            uint pid;
            try
            {
                string title = CheckForegroundNotSensitive(hwnd, out process);
                if (title.Length == 0) return 0;
                if (String.Equals(process, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    hwnd = FindWindowEx(hwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                    if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return 0;
                    CheckForegroundNotSensitive(hwnd, out process);
                }
                return GoalStart.Matches(app, process) && GetWindowThreadProcessId(hwnd, out pid) != 0 ? pid : 0;
            }
            catch (InvalidOperationException) { return 0; }
        }
    }
}
