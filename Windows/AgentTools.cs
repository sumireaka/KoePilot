using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Strictly read-only, bounded perception tools for the reasoning planner.
    // Never modifies files, never runs shell commands, never reads credentials
    // or file contents, and never stores user location to disk.
    internal static class AgentTools
    {
        internal static readonly HashSet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "location_weather", "web_research", "system_health", "list_folder"
        };

        static readonly HttpClient GeoClient = CreateGeoClient();

        static HttpClient CreateGeoClient()
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = true };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 64 * 1024 };
        }

        internal static bool IsAllowed(string tool)
        {
            return !String.IsNullOrWhiteSpace(tool) && Allowed.Contains(tool.Trim());
        }

        internal static string StatusLabel(string tool)
        {
            switch ((tool ?? "").Trim().ToLowerInvariant())
            {
                case "location_weather": return "正在核实当前位置与天气预报…";
                case "web_research": return "正在联网核实关键信息…";
                case "system_health": return "正在检查本机资源占用与磁盘状态…";
                case "list_folder": return "正在只读查看目录文件列表…";
                default: return "正在核实前置信息…";
            }
        }

        internal static async Task<string> ExecuteAsync(string tool, string query, Preferences prefs, string envContext, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string name = (tool ?? "").Trim().ToLowerInvariant();
            string q = Timeline.Redact((query ?? "").Trim(), 240);
            switch (name)
            {
                case "location_weather":
                    return await RunLocationWeatherAsync(q, prefs, envContext, token).ConfigureAwait(false);
                case "web_research":
                    if (q.Length == 0) return "调研查询为空，请提供具体核实问题。";
                    return await RunWebResearchAsync(q, prefs, envContext, token).ConfigureAwait(false);
                case "system_health":
                    return await ReadSystemHealthAsync(350, token).ConfigureAwait(false);
                case "list_folder":
                    return ListSafeFolder(q);
                default:
                    throw new InvalidOperationException("不允许的只读工具：" + name);
            }
        }

        static async Task<string> RunLocationWeatherAsync(string cityHint, Preferences prefs, string envContext, CancellationToken token)
        {
            string city = CleanCityHint(cityHint);
            bool fromIp = false;
            if (city.Length == 0)
            {
                city = await DetectApproximateCityAsync(token).ConfigureAwait(false);
                fromIp = city.Length > 0;
            }
            if (city.Length == 0)
                return "未能自动识别当前所在城市，请向用户询问所在城市后再查询天气。";

            DateTimeOffset now = DateTimeOffset.Now, sat, sun;
            EnvironmentContext.WeekendRange(now, out sat, out sun);
            string query = String.Format(CultureInfo.InvariantCulture,
                "{0} 今日({1:MM月dd日})实时天气与气温，以及本周末 {2:MM月dd日}(周六) 和 {3:MM月dd日}(周日) 的逐日天气、最高/最低温、风力与降水概率。只用纯文本按「今日」「周六」「周日」三项简述，禁止Markdown标题、表格或加粗，260字内。",
                city, now, sat, sun);
            string weather;
            try
            {
                weather = await Vision.ResearchAsync(prefs, query, envContext, token).ConfigureAwait(false);
                weather = StripMarkdownNoise(weather);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                weather = "联网天气查询暂不可用，请根据需要改用浏览器核实或提醒用户查看当地天气。";
            }
            string prefix = fromIp
                ? ("近似定位（来自网络出口，如与实际所在城市不同可提醒用户随时纠正）：" + city)
                : ("目标城市：" + city);
            return Timeline.Redact(prefix + "；天气核实：" + weather, 960);
        }

        static async Task<string> RunWebResearchAsync(string query, Preferences prefs, string envContext, CancellationToken token)
        {
            string answer = await Vision.ResearchAsync(prefs, query, envContext, token).ConfigureAwait(false);
            return Timeline.Redact("联网核实结果：" + StripMarkdownNoise(answer), 960);
        }

        static string StripMarkdownNoise(string raw)
        {
            string s = (raw ?? "").Replace("**", "").Replace("###", "").Replace("##", "").Replace("# ", "");
            return Regex.Replace(s, @"\s+", " ").Trim();
        }

        static string CleanCityHint(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0 || s.Length > 40) return "";
            if (Regex.IsMatch(s, @"当前|本地|我的位置|自动|定位|所在城市|附近|未知|unknown|auto|current", RegexOptions.IgnoreCase))
                return "";
            return s;
        }

        static async Task<string> DetectApproximateCityAsync(CancellationToken token)
        {
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    cts.CancelAfter(4500);
                    using (var req = new HttpRequestMessage(HttpMethod.Get, "https://whois.pconline.com.cn/ipJson.jsp?json=true"))
                    using (var resp = await GeoClient.SendAsync(req, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return "";
                        byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        string text;
                        try { text = Encoding.GetEncoding("GB18030").GetString(bytes); }
                        catch (Exception) { text = Encoding.UTF8.GetString(bytes); }
                        int open = text.IndexOf('{');
                        int close = text.LastIndexOf('}');
                        if (open < 0 || close <= open) return "";
                        var map = new JavaScriptSerializer().DeserializeObject(text.Substring(open, close - open + 1)) as Dictionary<string, object>;
                        if (map == null) return "";
                        string pro = map.ContainsKey("pro") ? Convert.ToString(map["pro"]).Trim() : "";
                        string city = map.ContainsKey("city") ? Convert.ToString(map["city"]).Trim() : "";
                        if (city.Length == 0 && pro.Length == 0) return "";
                        if (pro.Length > 0 && city.Length > 0 && !String.Equals(pro, city, StringComparison.OrdinalIgnoreCase))
                            return pro + city;
                        return city.Length > 0 ? city : pro;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                return "";
            }
            catch (Exception) { return ""; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FILETIME
        {
            public uint Low;
            public uint High;
            public ulong ToUInt64() { return ((ulong)High << 32) | Low; }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        internal static string ReadSystemHealth()
        {
            return ReadSystemHealthAsync(120, CancellationToken.None).GetAwaiter().GetResult();
        }

        internal static async Task<string> ReadSystemHealthAsync(int sampleMs, CancellationToken token)
        {
            var sb = new StringBuilder();
            var cpuFirst = new Dictionary<int, double>();
            FILETIME idle1 = default(FILETIME), kern1 = default(FILETIME), user1 = default(FILETIME);
            bool haveTimes1 = GetSystemTimes(out idle1, out kern1, out user1);
            var sw = Stopwatch.StartNew();
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try { cpuFirst[p.Id] = p.TotalProcessorTime.TotalMilliseconds; }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }
            }
            catch (Exception) { }

            if (sampleMs > 0)
                await Task.Delay(sampleMs, token).ConfigureAwait(false);

            double elapsedMs = Math.Max(1.0, sw.Elapsed.TotalMilliseconds);
            FILETIME idle2 = default(FILETIME), kern2 = default(FILETIME), user2 = default(FILETIME);
            bool haveTimes2 = GetSystemTimes(out idle2, out kern2, out user2);
            int totalCpuPct = -1;
            if (haveTimes1 && haveTimes2)
            {
                ulong idleDelta = idle2.ToUInt64() >= idle1.ToUInt64() ? idle2.ToUInt64() - idle1.ToUInt64() : 0;
                ulong kernDelta = kern2.ToUInt64() >= kern1.ToUInt64() ? kern2.ToUInt64() - kern1.ToUInt64() : 0;
                ulong userDelta = user2.ToUInt64() >= user1.ToUInt64() ? user2.ToUInt64() - user1.ToUInt64() : 0;
                ulong sysDelta = kernDelta + userDelta;
                if (sysDelta > 0 && sysDelta >= idleDelta)
                    totalCpuPct = Math.Max(0, Math.Min(100, (int)Math.Round((sysDelta - idleDelta) * 100.0 / sysDelta)));
            }

            var groupedMem = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var groupedCpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int totalProcs = 0;
            int cores = Math.Max(1, Environment.ProcessorCount);
            try
            {
                var all = Process.GetProcesses();
                totalProcs = all.Length;
                foreach (var p in all)
                {
                    try
                    {
                        string name = p.ProcessName;
                        if (String.IsNullOrWhiteSpace(name)) continue;
                        long ws = p.WorkingSet64;
                        long cur;
                        groupedMem.TryGetValue(name, out cur);
                        groupedMem[name] = cur + ws;
                        int cnt;
                        counts.TryGetValue(name, out cnt);
                        counts[name] = cnt + 1;

                        double prevMs;
                        if (cpuFirst.TryGetValue(p.Id, out prevMs))
                        {
                            double deltaMs = p.TotalProcessorTime.TotalMilliseconds - prevMs;
                            if (deltaMs > 0)
                            {
                                double pct = deltaMs / (elapsedMs * cores) * 100.0;
                                double curCpu;
                                groupedCpu.TryGetValue(name, out curCpu);
                                groupedCpu[name] = curCpu + pct;
                            }
                        }
                    }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }
            }
            catch (Exception) { }

            if (totalCpuPct >= 0)
            {
                var topCpu = groupedCpu.Where(kv => kv.Value >= 1.0)
                    .OrderByDescending(kv => kv.Value).Take(5)
                    .Select(kv => String.Format(CultureInfo.InvariantCulture, "{0}({1:F1}%)", kv.Key, kv.Value))
                    .ToArray();
                sb.AppendFormat(CultureInfo.InvariantCulture, "CPU实时占用：{0}%（{1}）；",
                    totalCpuPct, topCpu.Length > 0 ? ("高CPU进程：" + String.Join("、", topCpu)) : "当前无明显高CPU进程");
            }

            try
            {
                var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref mem))
                {
                    double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    double availGb = mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "内存占用：{0}%（可用 {1:F1} GB / 总计 {2:F1} GB）；",
                        mem.dwMemoryLoad, availGb, totalGb);
                }
            }
            catch (Exception) { }

            try
            {
                string sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
                var drive = new DriveInfo(sysRoot);
                if (drive.IsReady)
                {
                    double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    double totalGb = drive.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "系统盘({0})可用 {1:F1} GB / {2:F1} GB；",
                        drive.Name.TrimEnd('\\'), freeGb, totalGb);
                }
            }
            catch (Exception) { }

            if (totalProcs > 0)
            {
                var top = groupedMem.OrderByDescending(kv => kv.Value).Take(8)
                    .Select(kv => String.Format(CultureInfo.InvariantCulture, "{0}({1}个进程, {2:F0}MB)",
                        kv.Key, counts[kv.Key], kv.Value / (1024.0 * 1024.0)))
                    .ToArray();
                sb.AppendFormat(CultureInfo.InvariantCulture, "进程总数：{0}，内存占用前8：{1}",
                    totalProcs, String.Join("、", top));
            }

            return Timeline.Redact(sb.ToString(), 960);
        }

        internal static string ListSafeFolder(string target)
        {
            string q = (target ?? "").Trim().ToLowerInvariant();
            string path = null;
            string label = "";
            if (q.Contains("download") || q.Contains("下载"))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                label = "下载目录";
            }
            else if (q.Contains("desktop") || q.Contains("桌面"))
            {
                string oneDrive = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive", "Desktop");
                path = Directory.Exists(oneDrive) ? oneDrive : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                label = "桌面";
            }
            else if (q.Contains("doc") || q.Contains("文档"))
            {
                path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                label = "文档目录";
            }
            if (String.IsNullOrEmpty(path) || !Directory.Exists(path))
                return "仅支持只读查看「桌面 / 下载 / 文档」三个常见用户目录，且目标目录当前不可用。";
            try
            {
                var dirs = Directory.GetDirectories(path)
                    .Select(d => new DirectoryInfo(d))
                    .Where(d => (d.Attributes & FileAttributes.Hidden) == 0 && (d.Attributes & FileAttributes.System) == 0)
                    .OrderByDescending(d => d.LastWriteTimeUtc)
                    .Take(12)
                    .Select(d => "[文件夹]" + d.Name)
                    .ToList();
                var files = Directory.GetFiles(path)
                    .Select(f => new FileInfo(f))
                    .Where(f => (f.Attributes & FileAttributes.Hidden) == 0 && (f.Attributes & FileAttributes.System) == 0)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(30)
                    .Select(f => String.Format(CultureInfo.InvariantCulture, "{0} ({1:yyyy-MM-dd}, {2}KB)",
                        f.Name, f.LastWriteTime, Math.Max(1, f.Length / 1024)))
                    .ToList();
                string summary = label + "（按最近修改排序，仅列名称与日期，共显示 " + dirs.Count + " 个子目录、" + files.Count + " 个文件）：";
                var items = dirs.Concat(files).ToArray();
                return Timeline.Redact(summary + (items.Length == 0 ? "（空）" : String.Join("；", items)), 900);
            }
            catch (Exception)
            {
                return "读取" + label + "文件列表失败。";
            }
        }
    }
}
