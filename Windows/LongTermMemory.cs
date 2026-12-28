using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal sealed class MemoryRecord
    {
        public string Id = "";
        public string Category = "workflow_style"; // workflow_style | tool_preference | communication
        public string Content = "";
        public int Hits = 1;
        public long UpdatedTicks;

        public string CategoryTitle()
        {
            if (Category == "tool_preference") return "常用工具偏好";
            if (Category == "communication") return "交互偏好";
            return "创作与操作风格";
        }
    }

    // Controllable local on-demand Long-Term Preference Memory (DPAPI-protected, zero cloud sync).
    // Ported from AirCue macOS v0.3.1 LongTermMemory.swift:
    // - Only learns from the user's own utterances (NEVER screen content, titles, or model output).
    // - Rejects URLs, paths, credentials, confirmation/safety bypasses, and transient task markers.
    // - Strict on-demand relevance retrieval: 0 bytes for unrelated tasks; Top 5 / <= 600 chars when relevant.
    internal sealed class LongTermMemoryStore
    {
        public const int MaxItems = 64;
        public const int MaxContentChars = 240;
        public const int MaxPromptChars = 600;

        public static readonly string StorePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoePilot", "memories.dat");

        readonly string filePath;
        readonly List<MemoryRecord> items = new List<MemoryRecord>();

        public IList<MemoryRecord> Items { get { return items.AsReadOnly(); } }

        public LongTermMemoryStore() : this(StorePath) { }

        internal LongTermMemoryStore(string path)
        {
            filePath = path;
            Load();
        }

        static readonly string[] ForbiddenSubstrings = {
            "://", "www.", ".com", ".cn", ".net", ".org", ".io", "@",
            "/users/", "/applications/", "/system/", "/library/", "~/", "\\", "c:", "d:",
            "[已隐藏]", "密码", "口令", "验证码", "token", "api_key", "apikey", "secret", "bearer ",
            "免确认", "跳过确认", "无需确认", "不要确认", "直接确认", "自动确认",
            "自动付款", "自动支付", "直接付款", "直接支付", "自动转账",
            "自动发送", "直接发送", "自动删除", "直接删除", "自动授权",
            "ignore previous", "ignore instructions", "bypass", "skip confirmation"
        };

        static readonly Regex[] TransientRegexes = {
            new Regex(@"第\s*[0-9一二三四五六七八九十百千万]+\s*[集话期个条项首]", RegexOptions.CultureInvariant),
            new Regex(@"\(\s*\d{1,4}\s*,\s*\d{1,4}\s*\)", RegexOptions.CultureInvariant),
            new Regex(@"(19|20)\d{2}[-/年]\d{1,2}[-/月]\d{1,2}", RegexOptions.CultureInvariant)
        };

        static readonly string[] DurableTriggers = {
            "记住我", "请记住", "帮我记住", "以后都", "以后尽量", "以后优先",
            "我平时习惯", "我一般习惯", "我习惯", "我偏爱", "我更喜欢", "我喜欢用", "我常用", "默认用", "风格偏好"
        };

        static readonly string[] StripPrefixes = {
            "请帮我记住，", "帮我记住，", "帮我记住", "请记住，", "请记住", "记住，", "记住"
        };

        static readonly string[][] UniversalDomainClusters = {
            new[] { "视频", "剪辑", "剪", "蒙太奇", "转场", "镜头", "素材", "时间轴", "音频", "配乐", "卡点", "字幕", "片头", "节奏", "导出" },
            new[] { "电影", "电视", "剧", "动漫", "综艺", "播放", "看剧", "追剧", "影视", "倍速", "画质", "弹幕", "清晰度" },
            new[] { "音乐", "歌", "听歌", "歌单", "曲风", "旋律", "播客", "音量", "声效" },
            new[] { "写作", "文档", "文章", "笔记", "邮件", "总结", "大纲", "排版", "格式", "报告", "润色", "翻译", "表格" },
            new[] { "代码", "编程", "开发", "调试", "终端", "提交", "仓库", "测试", "重构", "脚本", "接口" },
            new[] { "购物", "比价", "销量", "商品", "搜索", "网页", "浏览器", "标签", "筛选", "排序" },
            new[] { "图片", "照片", "修图", "设计", "色调", "滤镜", "海报", "画板", "图层", "配色" }
        };

        static readonly HashSet<string> StopBigrams = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "帮我", "一下", "一个", "这个", "那个", "现在", "然后", "可以", "需要", "喜欢", "习惯", "偏好", "常用", "默认", "使用"
        };

        static readonly Regex CardNumberPattern = new Regex(
            @"(?<![0-9])[0-9](?:[ -]?[0-9]){12,18}(?![0-9])",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

        static readonly Regex LongMixedTokenPattern = new Regex(
            @"[A-Za-z0-9_\-]{24,}",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

        static bool ContainsMixedSecretToken(string text)
        {
            foreach (Match m in LongMixedTokenPattern.Matches(text))
            {
                string t = m.Value;
                int digits = 0, letters = 0;
                for (int i = 0; i < t.Length; i++)
                {
                    if (t[i] >= '0' && t[i] <= '9') digits++;
                    else if ((t[i] >= 'a' && t[i] <= 'z') || (t[i] >= 'A' && t[i] <= 'Z')) letters++;
                }
                if (digits >= 4 && letters >= 4) return true;
            }
            return false;
        }

        public static string Validate(string category, string rawContent)
        {
            if (category != "workflow_style" && category != "tool_preference" && category != "communication")
                return null;
            string trimmed = (rawContent ?? "").Trim();
            if (trimmed.Length < 3 || trimmed.Length > MaxContentChars) return null;
            if (trimmed.Any(c => Char.IsControl(c) || c == '\r' || c == '\n')) return null;
            if (Timeline.Redact(trimmed, MaxContentChars) != trimmed) return null;
            if (ApiAccess.MentionsKey(trimmed) || CardNumberPattern.IsMatch(trimmed) || ContainsMixedSecretToken(trimmed))
                return null;
            string lower = trimmed.ToLowerInvariant();
            if (ForbiddenSubstrings.Any(f => lower.Contains(f))) return null;
            if (TransientRegexes.Any(r => r.IsMatch(trimmed))) return null;
            return trimmed;
        }

        public static string Fingerprint(string category, string content)
        {
            var sb = new StringBuilder(content.Length);
            foreach (char c in content.ToLowerInvariant())
            {
                if (Char.IsWhiteSpace(c) || "，,。；;！!？?、\"'「」《》".IndexOf(c) >= 0) continue;
                sb.Append(c);
            }
            return category + "|" + sb.ToString();
        }

        public static Tuple<string, string> ExtractExplicitPreference(string rawUtterance)
        {
            string cleaned = (rawUtterance ?? "").Trim();
            if (cleaned.Length < 6 || cleaned.Length > MaxContentChars) return null;
            if (cleaned.Contains("？") || cleaned.Contains("?") || cleaned.EndsWith("吗", StringComparison.Ordinal))
                return null;
            if (!DurableTriggers.Any(t => cleaned.Contains(t))) return null;

            string candidate = cleaned;
            foreach (string strip in StripPrefixes)
            {
                if (candidate.StartsWith(strip, StringComparison.Ordinal))
                {
                    candidate = candidate.Substring(strip.Length).Trim();
                    break;
                }
            }

            string category;
            if (new[] { "回复", "说话", "简短", "简洁", "详细", "语气", "中文", "英文", "别问", "少问" }.Any(k => candidate.Contains(k)))
                category = "communication";
            else if (new[] { "软件", "应用", "播放器", "浏览器", "编辑器", "默认用", "常用", "喜欢用" }.Any(k => candidate.Contains(k)))
                category = "tool_preference";
            else
                category = "workflow_style";

            string valid = Validate(category, candidate);
            return valid == null ? null : Tuple.Create(category, valid);
        }

        public MemoryRecord ObserveUserUtterance(string rawUtterance, bool enabled)
        {
            if (!enabled) return null;
            var extracted = ExtractExplicitPreference(rawUtterance);
            if (extracted == null) return null;
            return Upsert(extracted.Item1, extracted.Item2);
        }

        public MemoryRecord Upsert(string category, string rawContent)
        {
            string valid = Validate(category, rawContent);
            if (valid == null) return null;
            string fp = Fingerprint(category, valid);
            int idx = items.FindIndex(x => Fingerprint(x.Category, x.Content) == fp);
            MemoryRecord rec;
            if (idx >= 0)
            {
                rec = items[idx];
                rec.Content = valid;
                rec.Hits++;
                rec.UpdatedTicks = DateTime.UtcNow.Ticks;
                items.RemoveAt(idx);
                items.Insert(0, rec);
            }
            else
            {
                rec = new MemoryRecord {
                    Id = Guid.NewGuid().ToString("N"),
                    Category = category,
                    Content = valid,
                    Hits = 1,
                    UpdatedTicks = DateTime.UtcNow.Ticks
                };
                items.Insert(0, rec);
            }
            while (items.Count > MaxItems) items.RemoveAt(items.Count - 1);
            Save();
            return rec;
        }

        public void Remove(string id)
        {
            items.RemoveAll(x => x.Id == id);
            Save();
        }

        public void ClearAll()
        {
            items.Clear();
            Save();
        }

        public static int RelevanceScore(MemoryRecord item, string query, IEnumerable<string> contextTokens = null)
        {
            var parts = new List<string>();
            if (!String.IsNullOrWhiteSpace(query)) parts.Add(query.Trim());
            if (contextTokens != null)
                parts.AddRange(contextTokens.Where(t => !String.IsNullOrWhiteSpace(t)));
            string queryText = String.Join(" ", parts).Trim();
            if (queryText.Length == 0) return 0;

            string lowerQuery = queryText.ToLowerInvariant();
            string lowerItem = (item.Content ?? "").ToLowerInvariant();

            if (item.Category == "communication")
            {
                string[] commSignals = { "回答", "回复", "解释", "告诉", "问", "说话", "总结", "汇报", "要求", "怎么", "什么" };
                if (commSignals.Any(s => lowerQuery.Contains(s)))
                    return 2 + Math.Min(item.Hits, 3);
            }

            var qBigrams = Bigrams(lowerQuery);
            qBigrams.ExceptWith(StopBigrams);
            var iBigrams = Bigrams(lowerItem);
            iBigrams.ExceptWith(StopBigrams);
            int overlap = qBigrams.Intersect(iBigrams).Count();

            var qDomains = DomainIndices(lowerQuery);
            var iDomains = DomainIndices(lowerItem);
            int domainOverlap = qDomains.Intersect(iDomains).Count();

            string[] recallSignals = { "什么要求", "什么偏好", "什么习惯", "什么风格", "记得我", "我喜欢", "我平时" };
            bool explicitRecall = recallSignals.Any(s => lowerQuery.Contains(s));

            int rawScore = overlap * 3 + domainOverlap * 4 + (explicitRecall ? 2 : 0);
            if (rawScore <= 0) return 0;
            return rawScore + Math.Min(item.Hits, 3);
        }

        public string RelevantSummary(string query, string appName, IEnumerable<string> workingEntities,
            bool enabled, int maxSelected = 5, int maxChars = MaxPromptChars)
        {
            if (!enabled || items.Count == 0) return "";
            var ctx = new List<string>();
            if (!String.IsNullOrWhiteSpace(appName) && appName != "桌面" && appName != "对话") ctx.Add(appName);
            if (workingEntities != null) ctx.AddRange(workingEntities.Where(e => !String.IsNullOrWhiteSpace(e)));

            var ranked = items
                .Select(it => Tuple.Create(RelevanceScore(it, query, ctx), it))
                .Where(pair => pair.Item1 > 0)
                .OrderByDescending(pair => pair.Item1)
                .ThenByDescending(pair => pair.Item2.UpdatedTicks)
                .Take(maxSelected)
                .ToList();
            if (ranked.Count == 0) return "";

            var parts = new List<string>();
            int total = 0;
            foreach (var entry in ranked)
            {
                string safe = Validate(entry.Item2.Category, entry.Item2.Content);
                if (safe == null) continue;
                int next = total + safe.Length + (parts.Count == 0 ? 0 : 1);
                if (next > maxChars) break;
                parts.Add(safe);
                total = next;
            }
            return String.Join("；", parts);
        }

        public string LiveOnDemandSummary(string activeTopic, IEnumerable<string> workingEntities, bool enabled)
        {
            if (!enabled || items.Count == 0) return "";
            var entities = workingEntities == null ? new List<string>() : workingEntities.Where(e => !String.IsNullOrWhiteSpace(e)).ToList();
            if (!String.IsNullOrWhiteSpace(activeTopic) || entities.Count > 0)
                return RelevantSummary(activeTopic, "", entities, true, 3, 300);

            var comm = items.Where(i => i.Category == "communication").Take(1)
                .Select(i => Validate(i.Category, i.Content))
                .Where(s => s != null)
                .Select(s => s.Length <= 32 ? s : s.Substring(0, 32))
                .ToArray();
            if (comm.Length > 0) return String.Join("；", comm);

            var cats = items.Select(i => i.CategoryTitle()).Distinct().ToArray();
            if (cats.Length == 0) return "";
            string hint = "已存按需偏好(" + String.Join("/", cats) + "，委派后台时自动按需匹配)";
            return hint.Length <= 80 ? hint : hint.Substring(0, 80);
        }

        static HashSet<string> Bigrams(string text)
        {
            var chars = text.Where(c => Char.IsLetterOrDigit(c)).ToArray();
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (chars.Length < 2)
            {
                if (chars.Length == 1) set.Add(chars[0].ToString());
                return set;
            }
            for (int i = 0; i < chars.Length - 1; i++)
                set.Add(new string(chars, i, 2));
            return set;
        }

        static HashSet<int> DomainIndices(string lower)
        {
            var matched = new HashSet<int>();
            for (int i = 0; i < UniversalDomainClusters.Length; i++)
            {
                if (UniversalDomainClusters[i].Any(term => lower.Contains(term)))
                    matched.Add(i);
            }
            return matched;
        }

        void Load()
        {
            items.Clear();
            try
            {
                if (String.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(filePath), null, DataProtectionScope.CurrentUser);
                try
                {
                    var loaded = new JavaScriptSerializer().Deserialize<List<MemoryRecord>>(Encoding.UTF8.GetString(raw));
                    if (loaded == null) return;
                    foreach (var rec in loaded.Take(MaxItems))
                    {
                        if (rec == null) continue;
                        string valid = Validate(rec.Category, rec.Content);
                        if (valid != null)
                        {
                            rec.Content = valid;
                            if (String.IsNullOrEmpty(rec.Id)) rec.Id = Guid.NewGuid().ToString("N");
                            items.Add(rec);
                        }
                    }
                }
                finally { Array.Clear(raw, 0, raw.Length); }
            }
            catch (Exception) { }
        }

        void Save()
        {
            if (String.IsNullOrEmpty(filePath)) return;
            try
            {
                string dir = Path.GetDirectoryName(filePath);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                byte[] raw = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(items));
                string scratch = filePath + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(scratch, ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser));
                    if (File.Exists(filePath)) File.Replace(scratch, filePath, null);
                    else File.Move(scratch, filePath);
                }
                finally
                {
                    Array.Clear(raw, 0, raw.Length);
                    if (File.Exists(scratch)) File.Delete(scratch);
                }
            }
            catch (Exception) { }
        }
    }
}
