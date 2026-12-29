using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Local, read-only temporal and workspace grounding. Never inspects
    // credentials, files or network; gives the planner basic real-world context.
    internal static class EnvironmentContext
    {
        static readonly string[] ZhWeekdays = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };

        internal static void WeekendRange(DateTimeOffset now, out DateTimeOffset saturday, out DateTimeOffset sunday)
        {
            int dow = (int)now.DayOfWeek;
            if (dow == 6)
            {
                saturday = now;
                sunday = now.AddDays(1);
            }
            else if (dow == 0)
            {
                saturday = now.AddDays(-1);
                sunday = now;
            }
            else
            {
                saturday = now.AddDays(6 - dow);
                sunday = saturday.AddDays(1);
            }
        }

        internal static string Build(DateTimeOffset now, string openApps = "")
        {
            int dow = (int)now.DayOfWeek;
            DateTimeOffset saturday, sunday;
            WeekendRange(now, out saturday, out sunday);
            TimeSpan offset = now.Offset;
            string sign = offset < TimeSpan.Zero ? "-" : "+";
            string tz = String.Format(CultureInfo.InvariantCulture, "UTC{0}{1:00}:{2:00}",
                sign, Math.Abs(offset.Hours), Math.Abs(offset.Minutes));
            string weekend = (dow == 6 || dow == 0)
                ? String.Format(CultureInfo.InvariantCulture, "本周末（含今日）：{0:MM月dd日}(周六) 至 {1:MM月dd日}(周日)", saturday, sunday)
                : String.Format(CultureInfo.InvariantCulture, "本周末：{0:MM月dd日}(周六) 至 {1:MM月dd日}(周日)", saturday, sunday);
            string baseLine = String.Format(CultureInfo.InvariantCulture,
                "【当前本机客观环境】本地时间：{0:yyyy-MM-dd} {1} {0:HH:mm}（{2}），时区：{3}，系统语言：{4}",
                now, ZhWeekdays[dow], weekend, tz, CultureInfo.CurrentUICulture.Name);
            string apps = (openApps ?? "").Trim();
            if (apps.Length > 0) baseLine += "；当前可见窗口：" + Timeline.Redact(apps, 220);
            return baseLine;
        }
    }

    // Persistent cognitive blackboard maintained by the reasoning director across
    // turns of a task. Keeps verified facts, unresolved prerequisites and recent
    // chain-of-thought summaries alive beyond rolling screenshot history.
    internal sealed class ReasoningState
    {
        const int MaxFacts = 10;
        const int MaxUnknowns = 6;
        const int MaxTrace = 5;

        readonly List<string> facts = new List<string>();
        readonly List<string> unknowns = new List<string>();
        readonly List<string> trace = new List<string>();

        internal IList<string> Facts { get { return facts.AsReadOnly(); } }
        internal IList<string> Unknowns { get { return unknowns.AsReadOnly(); } }
        internal IList<string> Trace { get { return trace.AsReadOnly(); } }

        internal void Clear()
        {
            facts.Clear();
            unknowns.Clear();
            trace.Clear();
        }

        internal void Restore(IEnumerable<string> savedFacts, IEnumerable<string> savedUnknowns, IEnumerable<string> savedTrace)
        {
            Clear();
            if (savedFacts != null)
                foreach (string f in savedFacts) AddFact(f);
            if (savedUnknowns != null)
                foreach (string u in savedUnknowns) AddUnknown(u);
            if (savedTrace != null)
                foreach (string t in savedTrace) AddTrace(t);
        }

        internal void SeedFromBrief(GoalStart brief)
        {
            if (brief == null) return;
            if (!String.IsNullOrWhiteSpace(brief.Thought))
                AddTrace("起步推演：" + brief.Thought);
            if (brief.Prerequisites != null)
            {
                foreach (string req in brief.Prerequisites) AddUnknown(req);
            }
            if (!String.IsNullOrWhiteSpace(brief.Assumptions))
                AddFact("暂定标准：" + brief.Assumptions);
        }

        internal void ApplyUpdate(string thought, IEnumerable<string> newFacts, IEnumerable<string> nextUnknowns)
        {
            if (!String.IsNullOrWhiteSpace(thought)) AddTrace(thought);
            if (newFacts != null)
            {
                foreach (string item in newFacts) AddFact(item);
            }
            if (nextUnknowns != null)
            {
                unknowns.Clear();
                foreach (string item in nextUnknowns) AddUnknown(item);
            }
        }

        void AddFact(string raw)
        {
            string clean = Timeline.Redact((raw ?? "").Trim(), 640);
            if (clean.Length == 0) return;
            facts.RemoveAll(x => String.Equals(x, clean, StringComparison.OrdinalIgnoreCase));
            facts.Add(clean);
            while (facts.Count > MaxFacts) facts.RemoveAt(0);
        }

        void AddUnknown(string raw)
        {
            string clean = Timeline.Redact((raw ?? "").Trim(), 120);
            if (clean.Length == 0) return;
            if (!unknowns.Any(x => String.Equals(x, clean, StringComparison.OrdinalIgnoreCase)) && unknowns.Count < MaxUnknowns)
                unknowns.Add(clean);
        }

        void AddTrace(string raw)
        {
            string clean = Timeline.Redact((raw ?? "").Trim(), 220);
            if (clean.Length == 0) return;
            trace.Add(clean);
            while (trace.Count > MaxTrace) trace.RemoveAt(0);
        }

        internal string FormatForDirector()
        {
            if (facts.Count == 0 && unknowns.Count == 0 && trace.Count == 0) return "";
            return "【持续思维链与认知黑板（已核实事实与前置依赖，均须对照最新画面校验）】" +
                new JavaScriptSerializer().Serialize(new {
                    已核实事实 = facts.ToArray(),
                    未解前置条件 = unknowns.ToArray(),
                    近期推演链 = trace.ToArray()
                });
        }

        internal string FormatFactsForWorker()
        {
            if (facts.Count == 0 && unknowns.Count == 0) return "";
            var parts = new List<string>();
            if (facts.Count > 0)
                parts.Add("已核实客观事实（直接复用，禁止忽略或用空泛词重搜）：" + String.Join("；", facts));
            if (unknowns.Count > 0)
                parts.Add("尚未解决的前置条件（优先核实）：" + String.Join("；", unknowns));
            return String.Join("\n", parts);
        }
    }
}
