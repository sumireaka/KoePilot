using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Flat snapshot for the settings UI and tests. Money is CNY and always estimated
    // from the input/output rates stored with each call. Clear() keeps the configured
    // rates and limits; only the entries and LastError are reset.
    internal sealed class CostSummary
    {
        public long TodayCalls, TodayPrompt, TodayCompletion, TodayCached;
        public decimal TodayCost;
        public long TotalCalls, TotalPrompt, TotalCompletion, TotalCached;
        public decimal TotalCost;
        public decimal DailyLimit, TotalLimit, InputRate, OutputRate;
        public string LastError = "";
        public string Path = "";
    }

    // Local, redacted JSONL ledger of Chat Completions usage and estimated cost.
    // Every line stores only the endpoint authority (never the path, query, userinfo
    // or any key): at, host, model, prompt, completion, cached, cost, inputRate,
    // outputRate. Malformed lines are skipped when reading. A failed write never
    // breaks a run without budgets; with a budget configured it stops new calls so
    // an incomplete ledger cannot silently overspend.
    internal sealed class CostLedger
    {
        public static readonly string StorePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoePilot", "costs.jsonl");

        // Token counts are far below 2^53; this keeps sums and JSON round-trips exact.
        const long MaxTokens = 9007199254740992L;
        // Rates/limits above this are treated as a typo, not as an unlimited budget.
        const decimal MaxMoney = 1000000000000m;
        const int MaxModelChars = 120, MaxHostChars = 160, MaxErrorChars = 320;

        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        static readonly Regex SecretPattern = new Regex(
            @"(sk-[a-z0-9_\-]{8,}|ark-[a-z0-9_\-]{8,}|Bearer\s+[A-Za-z0-9._\-]{8,})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly object CurrentGate = new object();
        static readonly object FileGate = new object();
        static CostLedger current;

        // Lazy default at StorePath. Tests may swap in a temporary ledger and restore
        // the previous value; setting null makes the next read rebuild the default.
        internal static CostLedger Current
        {
            get
            {
                CostLedger value = current;
                if (value != null) return value;
                lock (CurrentGate)
                {
                    if (current == null) current = new CostLedger(StorePath);
                    return current;
                }
            }
            set { lock (CurrentGate) { current = value; } }
        }

        sealed class DayTotals
        {
            public long Calls, Prompt, Completion, Cached;
            public decimal Cost;
        }

        sealed class LedgerEntry
        {
            public string DayKey = "";
            public long Prompt, Completion, Cached;
            public decimal Cost;
        }

        readonly object gate = new object();
        readonly string path;
        readonly Dictionary<string, DayTotals> days = new Dictionary<string, DayTotals>(StringComparer.Ordinal);
        long totalCalls, totalPrompt, totalCompletion, totalCached;
        decimal totalCost;
        decimal inputRate, outputRate, dailyLimit, totalLimit;
        string lastError = "";
        bool writeFailed, readFailed;

        internal CostLedger(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("成本账本路径不能为空。", "path");
            this.path = path;
            Load();
        }

        // 0 = unlimited / do not estimate. Rates and limits are rounded to 6 decimals;
        // all four values are validated before any of them is applied.
        public void Configure(double inputPerMillionCNY, double outputPerMillionCNY, double dailyLimitCNY, double totalLimitCNY)
        {
            ApplyConfigure(Rate(inputPerMillionCNY, "inputPerMillionCNY"), Rate(outputPerMillionCNY, "outputPerMillionCNY"),
                Rate(dailyLimitCNY, "dailyLimitCNY"), Rate(totalLimitCNY, "totalLimitCNY"));
        }

        public void Configure(decimal inputPerMillionCNY, decimal outputPerMillionCNY, decimal dailyLimitCNY, decimal totalLimitCNY)
        {
            ApplyConfigure(Rate(inputPerMillionCNY, "inputPerMillionCNY"), Rate(outputPerMillionCNY, "outputPerMillionCNY"),
                Rate(dailyLimitCNY, "dailyLimitCNY"), Rate(totalLimitCNY, "totalLimitCNY"));
        }

        // Integer literals such as Configure(0, 0, 0, 0) would otherwise be ambiguous
        // between the double and decimal overloads. They land here instead.
        public void Configure(int inputPerMillionCNY, int outputPerMillionCNY, int dailyLimitCNY, int totalLimitCNY)
        {
            Configure((double)inputPerMillionCNY, (double)outputPerMillionCNY, (double)dailyLimitCNY, (double)totalLimitCNY);
        }

        void ApplyConfigure(decimal input, decimal output, decimal daily, decimal total)
        {
            lock (gate)
            {
                inputRate = input;
                outputRate = output;
                dailyLimit = daily;
                totalLimit = total;
            }
        }

        // Throws before a request would exceed the daily or total budget, or while a
        // budgeted ledger cannot be read/written reliably. Without budgets this is a
        // no-op and never throws, even after an earlier local I/O failure.
        public void CheckBudget()
        {
            lock (gate)
            {
                if (!HasBudget()) return;
                if (writeFailed || readFailed)
                {
                    string what = writeFailed && readFailed ? "读写" : (readFailed ? "读取" : "写入");
                    string message = "成本账本" + what + "失败，无法确认剩余预算，为避免超额已暂停模型调用。"
                        + "请检查磁盘空间与 " + path + " 的访问权限；修复后重启 KoePilot 或清除成本账本";
                    if (lastError.Length > 0) message += "（" + lastError + "）";
                    throw new InvalidOperationException(message + "。");
                }
                DayTotals today;
                days.TryGetValue(TodayKey(), out today);
                decimal spentToday = today == null ? 0m : today.Cost;
                if (dailyLimit > 0m && spentToday >= dailyLimit)
                    throw new InvalidOperationException("今日模型费用已达预算上限：今日已用 ¥" + MoneyText(spentToday)
                        + "，每日预算 ¥" + MoneyText(dailyLimit) + "。请调高每日预算或明天再试。");
                if (totalLimit > 0m && totalCost >= totalLimit)
                    throw new InvalidOperationException("模型费用累计已达总预算上限：累计已用 ¥" + MoneyText(totalCost)
                        + "，总预算 ¥" + MoneyText(totalLimit) + "。请调高总预算或清除成本账本后继续。");
            }
        }

        public bool RecordResponse(string endpoint, string model, string response)
        {
            long prompt, completion, cached;
            if (!TryParseUsage(response, out prompt, out completion, out cached)) return false;
            return RecordTokens(HostOf(endpoint), model, prompt, completion, cached);
        }

        // ChatAsync already holds the validated Uri; its Authority is all we keep.
        public bool RecordResponse(Uri endpoint, string model, string response)
        {
            long prompt, completion, cached;
            if (!TryParseUsage(response, out prompt, out completion, out cached)) return false;
            return RecordTokens(HostOf(endpoint), model, prompt, completion, cached);
        }

        public bool RecordUsage(string endpoint, string model, long promptTokens, long completionTokens, long cachedTokens = 0)
        {
            return RecordTokens(HostOf(endpoint), model, promptTokens, completionTokens, cachedTokens);
        }

        public bool RecordUsage(Uri endpoint, string model, long promptTokens, long completionTokens, long cachedTokens = 0)
        {
            return RecordTokens(HostOf(endpoint), model, promptTokens, completionTokens, cachedTokens);
        }

        // Reads top-level usage from a Chat Completions JSON response. prompt_tokens
        // and completion_tokens are required; cached_tokens defaults to 0. Missing or
        // malformed usage returns false and never throws. Both synthesized responses
        // from ChatStream (no usage) and a final stream chunk with usage are accepted
        // as long as the top-level usage object is well-formed.
        public static bool TryParseUsage(string response, out long promptTokens, out long completionTokens, out long cachedTokens)
        {
            promptTokens = 0;
            completionTokens = 0;
            cachedTokens = 0;
            if (String.IsNullOrWhiteSpace(response)) return false;
            string text = response.Trim();
            if (text[0] == '\uFEFF') text = text.Substring(1).TrimStart();
            if (text.Length == 0) return false;
            Dictionary<string, object> root;
            try { root = ReadJson(text) as Dictionary<string, object>; }
            catch (Exception) { return false; }
            if (root == null) return false;
            object usageValue;
            if (!root.TryGetValue("usage", out usageValue)) return false;
            var usage = usageValue as Dictionary<string, object>;
            if (usage == null) return false;

            long prompt, completion;
            object value;
            if (!usage.TryGetValue("prompt_tokens", out value) || !TryToken(value, out prompt)) return false;
            if (!usage.TryGetValue("completion_tokens", out value) || !TryToken(value, out completion)) return false;
            long cached = 0;
            object detailsValue;
            if (usage.TryGetValue("prompt_tokens_details", out detailsValue) && detailsValue != null)
            {
                var details = detailsValue as Dictionary<string, object>;
                if (details == null) return false;
                object cachedValue;
                if (details.TryGetValue("cached_tokens", out cachedValue) && cachedValue != null &&
                    !TryToken(cachedValue, out cached)) return false;
            }
            if (cached > prompt) return false;
            promptTokens = prompt;
            completionTokens = completion;
            cachedTokens = cached;
            return true;
        }

        public CostSummary Summary()
        {
            lock (gate)
            {
                DayTotals today;
                days.TryGetValue(TodayKey(), out today);
                return new CostSummary {
                    TodayCalls = today == null ? 0L : today.Calls,
                    TodayPrompt = today == null ? 0L : today.Prompt,
                    TodayCompletion = today == null ? 0L : today.Completion,
                    TodayCached = today == null ? 0L : today.Cached,
                    TodayCost = today == null ? 0m : today.Cost,
                    TotalCalls = totalCalls,
                    TotalPrompt = totalPrompt,
                    TotalCompletion = totalCompletion,
                    TotalCached = totalCached,
                    TotalCost = totalCost,
                    DailyLimit = dailyLimit,
                    TotalLimit = totalLimit,
                    InputRate = inputRate,
                    OutputRate = outputRate,
                    LastError = lastError ?? "",
                    Path = path
                };
            }
        }

        // Removes the ledger file (or truncates it when deletion is blocked by a
        // reader) and resets all entries, counters and errors. Configured rates and
        // limits remain in place. If the file cannot be cleared, nothing is reset and
        // an InvalidOperationException is thrown so UI can report the real state.
        public void Clear()
        {
            lock (gate)
            {
                try
                {
                    lock (FileGate)
                    {
                        if (File.Exists(path))
                        {
                            try { File.Delete(path); }
                            catch (Exception)
                            {
                                // A reader without FileShare.Delete blocks deletion; an
                                // in-place truncate still clears the ledger contents.
                                using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                                    stream.Flush(true);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    lastError = Clip("清除成本账本失败：" + ex.Message, MaxErrorChars);
                    throw new InvalidOperationException("清除成本账本失败，费用记录未被清空。请检查是否有其他程序占用账本文件，并确认写入权限后重试。", ex);
                }
                days.Clear();
                totalCalls = 0;
                totalPrompt = 0;
                totalCompletion = 0;
                totalCached = 0;
                totalCost = 0m;
                writeFailed = false;
                readFailed = false;
                lastError = "";
            }
        }

        bool RecordTokens(string host, string model, long prompt, long completion, long cached)
        {
            if (prompt < 0 || prompt > MaxTokens) throw new ArgumentOutOfRangeException("promptTokens", "提示词 token 数必须是 0 到 9007199254740992 之间的整数。");
            if (completion < 0 || completion > MaxTokens) throw new ArgumentOutOfRangeException("completionTokens", "回复 token 数必须是 0 到 9007199254740992 之间的整数。");
            if (cached < 0 || cached > prompt) throw new ArgumentOutOfRangeException("cachedTokens", "缓存 token 数必须在 0 与提示词 token 数之间。");

            lock (gate)
            {
                DateTimeOffset now = DateTimeOffset.Now;
                string dayKey = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                decimal cost = CostFor(prompt, completion, inputRate, outputRate);
                var record = new Dictionary<string, object> {
                    { "at", now.ToString("o", CultureInfo.InvariantCulture) },
                    { "host", CleanHost(host) },
                    { "model", CleanLabel(model, MaxModelChars) },
                    { "prompt", prompt },
                    { "completion", completion },
                    { "cached", cached },
                    { "cost", cost },
                    { "inputRate", inputRate },
                    { "outputRate", outputRate }
                };
                try
                {
                    AppendLine(WriteJson(record));
                }
                catch (Exception ex)
                {
                    // The call is not counted: the memory totals keep matching the file.
                    // With budgets on, the caller and every later CheckBudget are stopped
                    // until the ledger is cleared or the app restarts.
                    writeFailed = true;
                    lastError = Clip("写入成本账本失败：" + ex.Message, MaxErrorChars);
                    if (HasBudget())
                        throw new InvalidOperationException("写入成本账本失败，且已设置费用预算，为避免超额已停止本次操作。"
                            + "请检查磁盘空间与写入权限；修复后重试或清除成本账本。", ex);
                    return false;
                }
                AddEntry(dayKey, prompt, completion, cached, cost);
                if (!writeFailed && !readFailed) lastError = "";
                return true;
            }
        }

        void Load()
        {
            lock (gate)
            {
                try
                {
                    if (!File.Exists(path)) return;
                    lock (FileGate)
                    {
                        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (var reader = new StreamReader(stream, Utf8NoBom, true))
                        {
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                LedgerEntry entry;
                                if (!TryReadEntry(line, out entry)) continue;
                                AddEntry(entry.DayKey, entry.Prompt, entry.Completion, entry.Cached, entry.Cost);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Keep whatever was read; CheckBudget refuses to guess a budget from
                    // a partial ledger until Clear() or a restart.
                    readFailed = true;
                    lastError = Clip("读取成本账本失败：" + ex.Message, MaxErrorChars);
                }
            }
        }

        void AddEntry(string dayKey, long prompt, long completion, long cached, decimal cost)
        {
            DayTotals day;
            if (!days.TryGetValue(dayKey, out day))
            {
                day = new DayTotals();
                days[dayKey] = day;
            }
            day.Calls++;
            day.Prompt += prompt;
            day.Completion += completion;
            day.Cached += cached;
            day.Cost += cost;
            totalCalls++;
            totalPrompt += prompt;
            totalCompletion += completion;
            totalCached += cached;
            totalCost += cost;
        }

        // One JSONL record per call. The host comes from the endpoint authority only.
        static bool TryReadEntry(string line, out LedgerEntry entry)
        {
            entry = null;
            if (String.IsNullOrWhiteSpace(line)) return false;
            string text = line.Trim();
            if (text[0] == '\uFEFF') text = text.Substring(1).TrimStart();
            if (text.Length == 0) return false;
            Dictionary<string, object> map;
            try { map = ReadJson(text) as Dictionary<string, object>; }
            catch (Exception) { return false; }
            if (map == null) return false;

            object value;
            decimal cost;
            if (!map.TryGetValue("cost", out value) || !TryMoney(value, out cost) || cost < 0m || cost > MaxMoney) return false;
            if (!map.TryGetValue("at", out value) || !(value is string)) return false;
            DateTimeOffset at;
            if (!DateTimeOffset.TryParse((string)value, CultureInfo.InvariantCulture, DateTimeStyles.None, out at)) return false;

            long prompt = 0, completion = 0, cached = 0;
            if (map.TryGetValue("prompt", out value) && value != null && !TryToken(value, out prompt)) return false;
            if (map.TryGetValue("completion", out value) && value != null && !TryToken(value, out completion)) return false;
            if (map.TryGetValue("cached", out value) && value != null && !TryToken(value, out cached)) return false;
            if (cached > prompt) return false;

            entry = new LedgerEntry {
                DayKey = at.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Prompt = prompt,
                Completion = completion,
                Cached = cached,
                Cost = cost
            };
            return true;
        }

        // Appends one complete line. A torn final line from a crash must not swallow the
        // next record, so a newline is inserted first when the file does not end in one.
        void AppendLine(string line)
        {
            byte[] data = Utf8NoBom.GetBytes(line + "\n");
            lock (FileGate)
            {
                string directory = Path.GetDirectoryName(path);
                if (!String.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                bool separator = false;
                if (File.Exists(path))
                {
                    using (var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (existing.Length > 0)
                        {
                            existing.Seek(-1, SeekOrigin.End);
                            separator = existing.ReadByte() != '\n';
                        }
                    }
                }
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    if (separator) stream.WriteByte((byte)'\n');
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
            }
        }

        static decimal CostFor(long prompt, long completion, decimal input, decimal output)
        {
            try
            {
                return ((decimal)prompt * input + (decimal)completion * output) / 1000000m;
            }
            catch (OverflowException)
            {
                return Decimal.MaxValue;
            }
        }

        static object ReadJson(string text)
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 32 }.DeserializeObject(text);
        }

        static string WriteJson(object value)
        {
            return new JavaScriptSerializer { MaxJsonLength = 256 * 1024, RecursionLimit = 8 }.Serialize(value);
        }

        static bool TryToken(object value, out long number)
        {
            number = 0;
            long parsed;
            if (!TryWhole(value, out parsed)) return false;
            if (parsed < 0 || parsed > MaxTokens) return false;
            number = parsed;
            return true;
        }

        // Accepts the numeric types JavaScriptSerializer produces for JSON numbers
        // (int, long, decimal, double). Integral JSON numbers written as 100.0 are
        // accepted; fractions, strings, booleans and null are rejected by callers.
        static bool TryWhole(object value, out long number)
        {
            number = 0;
            if (value is int) { number = (int)value; return true; }
            if (value is long) { number = (long)value; return true; }
            if (value is decimal)
            {
                decimal d = (decimal)value;
                if (d != Decimal.Truncate(d) || d < Int64.MinValue || d > Int64.MaxValue) return false;
                number = (long)d;
                return true;
            }
            if (value is double)
            {
                double d = (double)value;
                if (Double.IsNaN(d) || Double.IsInfinity(d) || d < -MaxTokens || d > MaxTokens || Math.Floor(d) != d) return false;
                number = (long)d;
                return true;
            }
            if (value is float)
            {
                float f = (float)value;
                if (Single.IsNaN(f) || Single.IsInfinity(f) || f < -MaxTokens || f > MaxTokens || Math.Floor(f) != f) return false;
                number = (long)f;
                return true;
            }
            return false;
        }

        static bool TryMoney(object value, out decimal amount)
        {
            amount = 0m;
            try
            {
                if (value is int) { amount = (int)value; return true; }
                if (value is long) { amount = (long)value; return true; }
                if (value is decimal) { amount = (decimal)value; return true; }
                if (value is double)
                {
                    double d = (double)value;
                    if (Double.IsNaN(d) || Double.IsInfinity(d) || d < -(double)MaxMoney || d > (double)MaxMoney) return false;
                    amount = (decimal)d;
                    return true;
                }
                if (value is float)
                {
                    float f = (float)value;
                    if (Single.IsNaN(f) || Single.IsInfinity(f) || f < -(float)MaxMoney || f > (float)MaxMoney) return false;
                    amount = (decimal)f;
                    return true;
                }
            }
            catch (OverflowException) { amount = 0m; return false; }
            return false;
        }

        // The host field is the URI authority only: no scheme, path, query, fragment,
        // userinfo or API key can reach the ledger.
        static string HostOf(string endpoint)
        {
            string value = (endpoint ?? "").Trim();
            if (value.Length == 0 || value.Length > 2048) return "";
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)) return "";
            return HostOf(uri);
        }

        static string HostOf(Uri endpoint)
        {
            if (endpoint == null || !endpoint.IsAbsoluteUri) return "";
            if (!String.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return "";
            return CleanHost(endpoint.Authority);
        }

        static string CleanHost(string authority)
        {
            string value = (authority ?? "").Trim();
            int cut = value.IndexOfAny(new[] { '/', '\\', '?', '#' });
            if (cut >= 0) value = value.Substring(0, cut);
            int at = value.LastIndexOf('@');
            if (at >= 0) value = value.Substring(at + 1);
            return CleanLabel(value.ToLowerInvariant(), MaxHostChars);
        }

        static string CleanLabel(string value, int max)
        {
            if (String.IsNullOrEmpty(value) || max <= 0) return "";
            var sb = new StringBuilder(Math.Min(value.Length, max));
            foreach (char c in value)
            {
                if (sb.Length >= max) break;
                if (Char.IsControl(c))
                {
                    if ((c == '\r' || c == '\n' || c == '\t') && sb.Length > 0) sb.Append(' ');
                    continue;
                }
                if (c == '\u2028' || c == '\u2029')
                {
                    if (sb.Length > 0) sb.Append(' ');
                    continue;
                }
                sb.Append(c);
            }
            string cleaned = sb.ToString().Trim();
            // Defensive: even a caller that puts a key in the model label cannot make
            // the ledger store it.
            if (cleaned.Length > 0 && SecretPattern.IsMatch(cleaned)) cleaned = SecretPattern.Replace(cleaned, "[已隐藏]");
            return cleaned.Length <= max ? cleaned : cleaned.Substring(0, max);
        }

        static string Clip(string value, int max)
        {
            value = (value ?? "").Trim();
            // Collapse newlines so LastError stays a single readable line in the UI.
            value = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            return value.Length <= max ? value : value.Substring(0, max);
        }

        static decimal Rate(double value, string name)
        {
            if (Double.IsNaN(value) || Double.IsInfinity(value))
                throw new ArgumentOutOfRangeException(name, "金额必须是有限的非负数；0 表示不限或不估算。");
            if (value < 0 || value > (double)MaxMoney)
                throw new ArgumentOutOfRangeException(name, "金额必须在 0 到 1000000000000 之间；0 表示不限或不估算。");
            return Decimal.Round((decimal)value, 6, MidpointRounding.AwayFromZero);
        }

        static decimal Rate(decimal value, string name)
        {
            if (value < 0m || value > MaxMoney)
                throw new ArgumentOutOfRangeException(name, "金额必须在 0 到 1000000000000 之间；0 表示不限或不估算。");
            return Decimal.Round(value, 6, MidpointRounding.AwayFromZero);
        }

        static string MoneyText(decimal value)
        {
            return value.ToString("0.######", CultureInfo.InvariantCulture);
        }

        static string TodayKey()
        {
            return DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        bool HasBudget()
        {
            return dailyLimit > 0m || totalLimit > 0m;
        }
    }
}
