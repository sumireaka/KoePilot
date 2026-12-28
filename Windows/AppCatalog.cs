using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace KoePilot.Windows
{
    internal sealed class InstalledApp
    {
        public string Name;
        public string Path;
        public string ProcessHint;
        public bool IsShellApp;
    }

    // Discovers real user-installed Windows applications from Start Menu shortcuts,
    // Desktop shortcuts, Windows App Paths registry keys, and shell:AppsFolder
    // (covering Win32, MSIX, and Store/UWP apps while filtering terminals and admin/vault tools).
    internal static class AppCatalog
    {
        static readonly object Gate = new object();
        static DateTime cachedAt = DateTime.MinValue;
        static List<InstalledApp> cached = new List<InstalledApp>();

        static readonly string[] BlockedKeywords = {
            "powershell", "command prompt", "cmd.exe", "terminal", "git bash", "git cmd", "wsl",
            "uninstall", "卸载", "registry", "regedit", "task manager", "任务管理器",
            "credential", "凭据", "password", "密码", "recovery", "disk cleanup",
            "event viewer", "component services", "computer management",
            "administrative", "odbc", "iscsi", "remote desktop", "mstsc",
            "debuggable", "verifier", "manuals", "documentation", "release notes", "license",
            "koepilot", "prompt for vs", "x64 native", "x86", "1password", "bitwarden", "keepass",
            "lastpass", "dashlane", "enpass", "nordpass", "anydesk", "teamviewer",
            "faq", "additional tools", "gpuview", "wpr", "wpa"
        };

        static readonly HashSet<string> BlockedExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "cmd", "run", "运行", "services", "服务", "wt"
        };

        internal static readonly Dictionary<string, string[]> AliasMap = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) {
            { "浏览器", new[] { "Microsoft Edge", "Google Chrome", "UC浏览器", "Firefox", "msedge", "chrome", "firefox" } },
            { "edge", new[] { "Microsoft Edge", "msedge" } },
            { "chrome", new[] { "Google Chrome", "chrome" } },
            { "谷歌", new[] { "Google Chrome", "chrome" } },
            { "谷歌浏览器", new[] { "Google Chrome", "chrome" } },
            { "uc", new[] { "UC浏览器", "UCBrowser" } },
            { "记事本", new[] { "Notepad", "notepad" } },
            { "notepad", new[] { "Notepad", "notepad" } },
            { "计算器", new[] { "Calculator", "calc", "CalculatorApp" } },
            { "calculator", new[] { "Calculator", "calc", "CalculatorApp" } },
            { "画图", new[] { "Paint", "mspaint" } },
            { "资源管理器", new[] { "File Explorer", "explorer" } },
            { "文件资源管理器", new[] { "File Explorer", "explorer" } },
            { "微信", new[] { "微信", "WeChat", "Weixin" } },
            { "wechat", new[] { "微信", "WeChat", "Weixin" } },
            { "qq", new[] { "QQ" } },
            { "抖音", new[] { "抖音", "Douyin" } },
            { "b站", new[] { "哔哩哔哩", "bilibili" } },
            { "哔哩哔哩", new[] { "哔哩哔哩", "bilibili" } },
            { "腾讯视频", new[] { "腾讯视频", "QQLive" } },
            { "爱奇艺", new[] { "爱奇艺", "QyClient" } },
            { "优酷", new[] { "优酷", "YoukuDesktop" } },
            { "剪映", new[] { "剪映专业版", "剪映", "JianyingPro" } },
            { "网易云音乐", new[] { "网易云音乐", "CloudMusic", "cloudmusic" } },
            { "qq音乐", new[] { "QQ音乐", "QQMusic" } },
            { "酷狗音乐", new[] { "酷狗音乐", "KuGou" } },
            { "音乐", new[] { "网易云音乐", "QQ音乐", "Apple Music", "cloudmusic", "QQMusic" } },
            { "百度网盘", new[] { "百度网盘", "baidunetdisk" } },
            { "夸克", new[] { "夸克", "Quark" } },
            { "迅雷", new[] { "迅雷", "Thunder" } },
            { "potplayer", new[] { "PotPlayer", "PotPlayerMini64" } },
            { "vscode", new[] { "Visual Studio Code", "Code" } },
            { "wps", new[] { "WPS Office", "wps" } },
            { "word", new[] { "Word", "WPS Office", "WINWORD", "wps" } },
            { "excel", new[] { "Excel", "WPS Office", "EXCEL", "et" } },
            { "ppt", new[] { "PowerPoint", "WPS Office", "POWERPNT", "wpp" } },
            { "powerpoint", new[] { "PowerPoint", "WPS Office", "POWERPNT" } },
            { "steam", new[] { "Steam", "steam" } },
            { "壁纸引擎", new[] { "Wallpaper Engine" } },
            { "豆包", new[] { "豆包", "豆包工作", "Doubao" } },
            { "飞书", new[] { "飞书", "Feishu", "Lark" } },
            { "钉钉", new[] { "钉钉", "DingTalk" } },
            { "腾讯会议", new[] { "腾讯会议", "WeMeet" } },
            { "系统设置", new[] { "Settings", "设置" } },
            { "windows设置", new[] { "Settings", "设置" } },
            { "电脑设置", new[] { "Settings", "设置" } },
            { "照片", new[] { "Photos" } },
            { "日历", new[] { "Calendar", "Outlook" } },
            { "邮件", new[] { "Mail", "Outlook" } }
        };

        static readonly Dictionary<string, string> KnownWebApps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "抖音", "https://www.douyin.com" }, { "douyin", "https://www.douyin.com" },
            { "b站", "https://www.bilibili.com" }, { "哔哩哔哩", "https://www.bilibili.com" }, { "bilibili", "https://www.bilibili.com" },
            { "百度", "https://www.baidu.com" }, { "baidu", "https://www.baidu.com" },
            { "知乎", "https://www.zhihu.com" }, { "zhihu", "https://www.zhihu.com" },
            { "小红书", "https://www.xiaohongshu.com" },
            { "微博", "https://weibo.com" },
            { "淘宝", "https://www.taobao.com" },
            { "京东", "https://www.jd.com" },
            { "youtube", "https://www.youtube.com" }, { "油管", "https://www.youtube.com" },
            { "github", "https://github.com" },
            { "google", "https://www.google.com" }, { "谷歌搜索", "https://www.google.com" },
            { "必应", "https://www.bing.com" }, { "bing", "https://www.bing.com" },
            { "豆瓣", "https://www.douban.com" },
            { "腾讯视频", "https://v.qq.com" },
            { "爱奇艺", "https://www.iqiyi.com" },
            { "优酷", "https://www.youku.com" },
            { "芒果tv", "https://www.mgtv.com" }, { "芒果", "https://www.mgtv.com" },
            { "acfun", "https://www.acfun.cn" }, { "a站", "https://www.acfun.cn" }
        };

        static readonly Dictionary<string, string> SystemExecutables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "记事本", "notepad.exe" }, { "notepad", "notepad.exe" },
            { "计算器", "calc.exe" }, { "calculator", "calc.exe" },
            { "画图", "mspaint.exe" }, { "mspaint", "mspaint.exe" },
            { "文件资源管理器", "explorer.exe" }, { "资源管理器", "explorer.exe" }, { "file explorer", "explorer.exe" }, { "explorer", "explorer.exe" },
            { "浏览器", "msedge.exe" }, { "edge", "msedge.exe" }, { "microsoft edge", "msedge.exe" }, { "msedge", "msedge.exe" }
        };

        static readonly string[] HighPriorityHints = {
            "微信", "qq", "剪映", "抖音", "豆包", "飞书", "钉钉", "wps", "网易云", "音乐", "哔哩",
            "chrome", "edge", "uc浏览器", "firefox", "notepad", "记事本", "calculator", "计算器",
            "paint", "画图", "word", "excel", "powerpoint", "explorer", "steam", "chatgpt", "gemini"
        };

        internal static bool IsBlockedName(string name)
        {
            string lower = (name ?? "").Trim().ToLowerInvariant();
            if (lower.Length == 0) return true;
            if (BlockedExact.Contains(lower)) return true;
            return BlockedKeywords.Any(k => lower.Contains(k));
        }

        public static string[] ExpandAliases(string query)
        {
            string q = (query ?? "").Trim();
            if (q.Length == 0) return new string[0];
            var result = new List<string> { q };
            string[] aliases;
            if (AliasMap.TryGetValue(q, out aliases))
            {
                foreach (string a in aliases)
                    if (!result.Contains(a, StringComparer.OrdinalIgnoreCase)) result.Add(a);
            }
            return result.ToArray();
        }

        public static List<InstalledApp> Discover(bool force = false)
        {
            lock (Gate)
            {
                if (!force && cached.Count > 0 && (DateTime.UtcNow - cachedAt).TotalSeconds < 60)
                    return new List<InstalledApp>(cached);
            }
            var found = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
            string[] roots = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive", "Desktop")
            };
            foreach (string root in roots)
            {
                if (String.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                ScanDirectory(root, 0, found);
            }
            ScanAppPathsRegistry(Registry.LocalMachine, found);
            ScanAppPathsRegistry(Registry.CurrentUser, found);
            ScanAppsFolderCom(found);

            // Rank user-facing / Chinese / common desktop apps first so prompt truncation never hides them.
            var list = found.Values
                .OrderByDescending(a => PriorityScore(a.Name))
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            lock (Gate)
            {
                cached = list;
                cachedAt = DateTime.UtcNow;
                return new List<InstalledApp>(cached);
            }
        }

        static int PriorityScore(string name)
        {
            string lower = (name ?? "").ToLowerInvariant();
            if (HighPriorityHints.Any(h => lower.Contains(h))) return 3;
            if (name != null && name.Any(c => c >= 0x4E00 && c <= 0x9FFF)) return 2;
            return 1;
        }

        static void ScanDirectory(string dir, int depth, Dictionary<string, InstalledApp> found)
        {
            if (depth > 3) return;
            try
            {
                foreach (string file in Directory.GetFiles(dir, "*.lnk"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (String.IsNullOrWhiteSpace(name) || IsBlockedName(name)) continue;
                    string clean = name.Trim();
                    if (!found.ContainsKey(clean))
                        found[clean] = new InstalledApp { Name = clean, Path = file, ProcessHint = clean };
                }
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string subName = Path.GetFileName(sub);
                    if (IsBlockedName(subName)) continue;
                    ScanDirectory(sub, depth + 1, found);
                }
            }
            catch (Exception) { }
        }

        static void ScanAppPathsRegistry(RegistryKey hive, Dictionary<string, InstalledApp> found)
        {
            try
            {
                using (var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"))
                {
                    if (key == null) return;
                    foreach (string subName in key.GetSubKeyNames())
                    {
                        string baseName = Path.GetFileNameWithoutExtension(subName);
                        if (String.IsNullOrWhiteSpace(baseName) || IsBlockedName(baseName)) continue;
                        try
                        {
                            using (var sub = key.OpenSubKey(subName))
                            {
                                string exePath = sub == null ? null : sub.GetValue(null) as string;
                                if (String.IsNullOrWhiteSpace(exePath)) continue;
                                exePath = exePath.Trim().Trim('"');
                                if (IsBlockedName(exePath) || !File.Exists(exePath)) continue;
                                string display = baseName.Trim();
                                if (!found.ContainsKey(display))
                                    found[display] = new InstalledApp { Name = display, Path = exePath, ProcessHint = baseName };
                            }
                        }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
        }

        // Fast read-only enumeration of all Start Apps (Win32, MSIX, and Store/UWP) via Shell.Application
        // without spawning PowerShell. Launches via `explorer.exe shell:AppsFolder\<AUMID>`.
        static void ScanAppsFolderCom(Dictionary<string, InstalledApp> found)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                if (shell == null) return;
                object folder = shellType.InvokeMember("NameSpace",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { "shell:AppsFolder" });
                if (folder == null) return;
                object items = folder.GetType().InvokeMember("Items",
                    System.Reflection.BindingFlags.InvokeMethod, null, folder, null);
                if (items == null) return;
                int count = Convert.ToInt32(items.GetType().InvokeMember("Count",
                    System.Reflection.BindingFlags.GetProperty, null, items, null));
                int limit = Math.Min(count, 300);
                for (int i = 0; i < limit; i++)
                {
                    try
                    {
                        object item = items.GetType().InvokeMember("Item",
                            System.Reflection.BindingFlags.InvokeMethod, null, items, new object[] { i });
                        if (item == null) continue;
                        string name = Convert.ToString(item.GetType().InvokeMember("Name",
                            System.Reflection.BindingFlags.GetProperty, null, item, null)) ?? "";
                        string aumid = Convert.ToString(item.GetType().InvokeMember("Path",
                            System.Reflection.BindingFlags.GetProperty, null, item, null)) ?? "";
                        name = name.Trim();
                        aumid = aumid.Trim();
                        if (name.Length == 0 || aumid.Length == 0 || IsBlockedName(name) || IsBlockedName(aumid)) continue;
                        if (aumid.IndexOfAny(new[] { '"', '\'', ';', '|', '&', '`', '\r', '\n' }) >= 0) continue;
                        // Skip web shortcuts, .url, .html, .cmd/.bat/.ps1 entries
                        string lowerId = aumid.ToLowerInvariant();
                        if (lowerId.StartsWith("http://", StringComparison.Ordinal) ||
                            lowerId.StartsWith("https://", StringComparison.Ordinal) ||
                            lowerId.EndsWith(".url", StringComparison.Ordinal) ||
                            lowerId.EndsWith(".html", StringComparison.Ordinal) ||
                            lowerId.EndsWith(".cmd", StringComparison.Ordinal) ||
                            lowerId.EndsWith(".bat", StringComparison.Ordinal) ||
                            lowerId.EndsWith(".ps1", StringComparison.Ordinal))
                            continue;
                        if (!found.ContainsKey(name))
                        {
                            found[name] = new InstalledApp {
                                Name = name,
                                Path = "shell:AppsFolder\\" + aumid,
                                ProcessHint = name,
                                IsShellApp = true
                            };
                        }
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        public static string SummaryForPrompt()
        {
            var names = Discover().Select(a => a.Name).Take(80).ToArray();
            return names.Length == 0 ? "" : String.Join("、", names);
        }

        public static InstalledApp FindShortcut(string query)
        {
            string q = (query ?? "").Trim();
            if (q.Length == 0 || IsBlockedName(q)) return null;
            var apps = Discover();
            var candidates = ExpandAliases(q);

            foreach (string term in candidates)
            {
                var exact = apps.FirstOrDefault(a => a.Name.Equals(term, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }
            foreach (string term in candidates)
            {
                if (term.Length < 2) continue;
                var partial = apps.FirstOrDefault(a => a.Name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
                if (partial != null) return partial;
            }
            return null;
        }

        public static string FindKnownWebUrl(string query)
        {
            string q = (query ?? "").Trim();
            string url;
            return KnownWebApps.TryGetValue(q, out url) ? url : null;
        }

        public static string FindSystemExecutable(string query)
        {
            string q = (query ?? "").Trim();
            string exe;
            return SystemExecutables.TryGetValue(q, out exe) ? exe : null;
        }

        public static Uri ValidateSafeWebUrl(string raw)
        {
            string value = (raw ?? "").Trim();
            Uri uri;
            if (value.Length == 0 || value.Length > 2048 ||
                value.IndexOfAny(new[] { '\r', '\n', '\t', ' ' }) >= 0 ||
                !Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                uri.Host.Length == 0 || uri.UserInfo.Length != 0)
                throw new InvalidOperationException("仅允许在浏览器打开安全的 HTTPS 网址。");
            return uri;
        }

        public static void OpenUrl(string raw)
        {
            Uri uri = ValidateSafeWebUrl(raw);
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException("无法启动默认浏览器打开网址：" + ex.Message);
            }
        }

        public static void Launch(InstalledApp app)
        {
            if (app == null || String.IsNullOrWhiteSpace(app.Path))
                throw new InvalidOperationException("无法启动无效的应用条目。");
            try
            {
                if (app.IsShellApp)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", app.Path) { UseShellExecute = false });
                    return;
                }
                Process.Start(new ProcessStartInfo(app.Path) { UseShellExecute = true });
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException("启动应用「" + app.Name + "」失败：" + ex.Message);
            }
        }
    }
}
