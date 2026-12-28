using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Local redacted JSONL diagnostic timeline (never stores screenshots, audio, or credentials).
    // Automatically rotates and caps disk usage under %LOCALAPPDATA%\KoePilot\Logs.
    internal sealed class Timeline : IDisposable
    {
        public static readonly string LogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoePilot", "Logs");

        const long DefaultMaxBytes = 200L * 1024 * 1024; // 200 MB cap
        const int DefaultMaxFiles = 40;

        static readonly Regex SecretPattern = new Regex(
            @"(sk-[a-z0-9_\-]{8,}|ark-[a-z0-9_\-]{8,}|Bearer\s+[A-Za-z0-9._\-]{8,}|ghp_[A-Za-z0-9]{10,}|(api_key|access_token|password|passwd|secret)\s*[=:]\s*\S+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly object gate = new object();
        readonly string directory;
        readonly string filePath;
        readonly long maxBytes;
        readonly int maxFiles;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 12 };
        bool disposed;

        public string CurrentLogPath { get { return filePath; } }

        public Timeline() : this(LogDirectory, DefaultMaxBytes, DefaultMaxFiles) { }

        internal Timeline(string directory, long maxBytes = DefaultMaxBytes, int maxFiles = DefaultMaxFiles)
        {
            this.directory = directory;
            this.maxBytes = Math.Max(4096, maxBytes);
            this.maxFiles = Math.Max(2, maxFiles);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
            filePath = Path.Combine(directory, "KoePilot-" + stamp + ".jsonl");
            try
            {
                Directory.CreateDirectory(directory);
                PruneOldLogs();
            }
            catch (Exception) { }
        }

        public static string Redact(string value, int maxLength = 240)
        {
            if (String.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(Math.Min(value.Length, maxLength));
            foreach (char c in value)
            {
                if (sb.Length >= maxLength) break;
                if (Char.IsControl(c))
                {
                    if (c == '\r' || c == '\n' || c == '\t') sb.Append(' ');
                    continue;
                }
                if ((c >= '\u2028' && c <= '\u202e') || (c >= '\u2066' && c <= '\u2069')) continue;
                sb.Append(c);
            }
            string cleaned = SecretPattern.Replace(sb.ToString().Trim(), "[已隐藏]");
            return cleaned.Length <= maxLength ? cleaned : cleaned.Substring(0, maxLength);
        }

        public void Record(string kind, string detail, Dictionary<string, string> fields = null, long? durationMs = null)
        {
            lock (gate)
            {
                if (disposed || String.IsNullOrWhiteSpace(kind)) return;
                try
                {
                    var entry = new Dictionary<string, object> {
                        { "ts", DateTime.UtcNow.ToString("o") },
                        { "event", Redact(kind, 64) },
                        { "detail", Redact(detail, 240) }
                    };
                    if (durationMs.HasValue && durationMs.Value >= 0) entry["ms"] = durationMs.Value;
                    if (fields != null && fields.Count > 0)
                    {
                        var safe = new Dictionary<string, string>();
                        foreach (var kv in fields)
                        {
                            string k = Redact(kv.Key, 48);
                            if (k.Length > 0) safe[k] = Redact(kv.Value, 160);
                        }
                        if (safe.Count > 0) entry["fields"] = safe;
                    }
                    string line = json.Serialize(entry) + "\n";
                    Directory.CreateDirectory(directory);
                    File.AppendAllText(filePath, line, Encoding.UTF8);
                }
                catch (Exception) { }
            }
        }

        internal void PruneOldLogs()
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                var files = new DirectoryInfo(directory)
                    .GetFiles("KoePilot-*.jsonl")
                    .OrderBy(f => f.LastWriteTimeUtc)
                    .ToList();
                long total = files.Sum(f => f.Length);
                while (files.Count > maxFiles || (files.Count > 1 && total > maxBytes))
                {
                    var oldest = files[0];
                    if (String.Equals(oldest.FullName, filePath, StringComparison.OrdinalIgnoreCase)) break;
                    long len = oldest.Length;
                    files.RemoveAt(0);
                    try { oldest.Delete(); total -= len; }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            lock (gate) { disposed = true; }
        }
    }
}
