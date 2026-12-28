using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Offline tests for CostLedger: usage parsing, pricing, budgets, JSONL
    // persistence, malformed lines, clear, write/read failures and concurrency.
    // Only temporary paths are used; nothing reads user preferences or the network.
    internal static class CostLedgerTests
    {
        static readonly string Root = Path.Combine(Path.GetTempPath(), "koepilot-cost-" + Guid.NewGuid().ToString("N"));

        static void Check(bool ok, string why)
        {
            if (!ok) throw new Exception("Cost ledger: " + why);
        }

        static void Throws<T>(Action action, string contains, string why) where T : Exception
        {
            try
            {
                action();
            }
            catch (T ex)
            {
                if (!String.IsNullOrEmpty(contains) && ex.Message.IndexOf(contains, StringComparison.Ordinal) < 0)
                    throw new Exception("Cost ledger: " + why + " (message: " + ex.Message + ")");
                return;
            }
            catch (Exception ex)
            {
                throw new Exception("Cost ledger: " + why + " (unexpected " + ex.GetType().Name + ": " + ex.Message + ")");
            }
            throw new Exception("Cost ledger: " + why + " (no exception was thrown)");
        }

        static string NewPath(string name)
        {
            return Path.Combine(Root, name + "-" + Guid.NewGuid().ToString("N") + ".jsonl");
        }

        static string ChatResponse(long prompt, long completion, long cached)
        {
            return new JavaScriptSerializer().Serialize(new {
                id = "chatcmpl-test",
                choices = new[] {
                    new {
                        index = 0,
                        message = new { role = "assistant", content = "{\"message\":\"好\",\"action\":{\"kind\":\"done\"}}" },
                        finish_reason = "stop"
                    }
                },
                usage = new {
                    prompt_tokens = prompt,
                    completion_tokens = completion,
                    total_tokens = prompt + completion,
                    prompt_tokens_details = new { cached_tokens = cached }
                }
            });
        }

        static string RawLine(DateTimeOffset at, decimal cost, long prompt, long completion, long cached)
        {
            var record = new Dictionary<string, object> {
                { "at", at.ToString("o", CultureInfo.InvariantCulture) },
                { "host", "manual.example.com" },
                { "model", "manual-model" },
                { "prompt", prompt },
                { "completion", completion },
                { "cached", cached },
                { "cost", cost },
                { "inputRate", 0m },
                { "outputRate", 0m }
            };
            return new JavaScriptSerializer().Serialize(record);
        }

        static List<Dictionary<string, object>> Lines(string path)
        {
            var result = new List<Dictionary<string, object>>();
            if (!File.Exists(path)) return result;
            foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
            {
                string text = line.Trim();
                if (text.Length == 0) continue;
                result.Add((Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(text));
            }
            return result;
        }

        static long Whole(Dictionary<string, object> record, string key)
        {
            return Convert.ToInt64(record[key], CultureInfo.InvariantCulture);
        }

        static decimal Money(Dictionary<string, object> record, string key)
        {
            return Convert.ToDecimal(record[key], CultureInfo.InvariantCulture);
        }

        static bool Parsed(string response, out long prompt, out long completion, out long cached)
        {
            return CostLedger.TryParseUsage(response, out prompt, out completion, out cached);
        }

        internal static void Run()
        {
            Directory.CreateDirectory(Root);
            try
            {
                UsageParsing();
                ConfigureValidation();
                PricingAndRecords();
                EndpointHygiene();
                BudgetBlocks();
                DayAttribution();
                PersistenceReload();
                BadLinesAndTornTail();
                ClearAndReuse();
                WriteFailureBlocksBudget();
                ReadFailureBlocksBudget();
                ConcurrentWrites();
                CurrentReplacement();
                Console.WriteLine("Cost ledger: usage parsing, pricing, daily/total budgets, JSONL reload, malformed lines, clear, write/read failure + concurrency passed.");
            }
            finally
            {
                try { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
                catch (Exception) { }
            }
        }

        static void UsageParsing()
        {
            long prompt, completion, cached;

            // Normal non-streaming Chat Completions response.
            string normal = "{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion\",\"choices\":[{\"index\":0,"
                + "\"message\":{\"role\":\"assistant\",\"content\":\"hi\"},\"finish_reason\":\"stop\"}],"
                + "\"usage\":{\"prompt_tokens\":1200,\"completion_tokens\":34,\"total_tokens\":1234,"
                + "\"prompt_tokens_details\":{\"cached_tokens\":200}}}";
            Check(Parsed(normal, out prompt, out completion, out cached) &&
                prompt == 1200 && completion == 34 && cached == 200, "normal usage");

            // cached_tokens defaults to 0 when details are absent, null or empty.
            Check(Parsed("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2}}", out prompt, out completion, out cached) &&
                prompt == 10 && completion == 2 && cached == 0, "missing prompt_tokens_details defaults cached to 0");
            Check(Parsed("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":null}}", out prompt, out completion, out cached) &&
                cached == 0, "null prompt_tokens_details defaults cached to 0");
            Check(Parsed("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":{}}}", out prompt, out completion, out cached) &&
                cached == 0, "empty prompt_tokens_details defaults cached to 0");
            Check(Parsed("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":null}}}", out prompt, out completion, out cached) &&
                cached == 0, "null cached_tokens defaults to 0");

            // JSON numbers arrive as int/long/decimal/double; integral decimals and
            // scientific notation are accepted, fractions are not.
            Check(Parsed("{\"usage\":{\"prompt_tokens\":1000.0,\"completion_tokens\":20.00,"
                + "\"prompt_tokens_details\":{\"cached_tokens\":64.0}}}", out prompt, out completion, out cached) &&
                prompt == 1000 && completion == 20 && cached == 64, "integral decimal tokens");
            Check(Parsed("{\"usage\":{\"prompt_tokens\":1e3,\"completion_tokens\":2e1}}", out prompt, out completion, out cached) &&
                prompt == 1000 && completion == 20 && cached == 0, "double/scientific tokens");
            Check(Parsed("{\"usage\":{\"prompt_tokens\":3000000000,\"completion_tokens\":1}}", out prompt, out completion, out cached) &&
                prompt == 3000000000L && completion == 1 && cached == 0, "long token count");

            // ChatStream's synthesized response has choices but no usage: safely false.
            string synthesized = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"ok\"}}]}";
            Check(!Parsed(synthesized, out prompt, out completion, out cached) &&
                prompt == 0 && completion == 0 && cached == 0, "synthesized streaming response without usage returns false");
            Check(!Parsed("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"{\\\"usage\\\":{\\\"prompt_tokens\\\":1,\\\"completion_tokens\\\":1}}\"}}]}",
                out prompt, out completion, out cached), "usage text inside content is not usage metadata");
            // (a) A final stream chunk with top-level usage and no choices is accepted.
            Check(Parsed("{\"id\":\"chunk\",\"choices\":[],\"usage\":{\"prompt_tokens\":900,\"completion_tokens\":120,"
                + "\"prompt_tokens_details\":{\"cached_tokens\":300}}}", out prompt, out completion, out cached) &&
                prompt == 900 && completion == 120 && cached == 300, "stream usage chunk without choices");
            // (b) A synthesized response that carries top-level usage is accepted too.
            Check(Parsed("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"ok\"}}],"
                + "\"usage\":{\"prompt_tokens\":900,\"completion_tokens\":120,\"prompt_tokens_details\":{\"cached_tokens\":300}}}",
                out prompt, out completion, out cached) && prompt == 900 && completion == 120 && cached == 300,
                "synthesized response with top-level usage");

            // Bad or missing data must never throw and must reset out parameters to 0.
            string stamp = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
            string[] bad = {
                null,
                "",
                "   ",
                "not json",
                "[]",
                "null",
                "42",
                "\"usage\"",
                "{}",
                "{\"error\":{\"message\":\"no usage\"}}",
                "{\"usage\":null}",
                "{\"usage\":[]}",
                "{\"usage\":\"x\"}",
                "{\"usage\":{}}",
                "{\"usage\":{\"prompt_tokens\":10}}",
                "{\"usage\":{\"completion_tokens\":2}}",
                "{\"usage\":{\"prompt_tokens\":null,\"completion_tokens\":2}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":null}}",
                "{\"usage\":{\"prompt_tokens\":\"10\",\"completion_tokens\":2}}",
                "{\"usage\":{\"prompt_tokens\":true,\"completion_tokens\":2}}",
                "{\"usage\":{\"prompt_tokens\":10.5,\"completion_tokens\":2}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":-2}}",
                "{\"usage\":{\"prompt_tokens\":-1,\"completion_tokens\":2}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":\"x\"}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":[]}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":\"5\"}}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":-1}}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":11}}}",
                "{\"usage\":{\"prompt_tokens\":1e400,\"completion_tokens\":2}}",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2}",
                "{\"choices\":[{\"message\":{\"content\":\"x\"}}],\"usage\":",
                "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2},\"at\":\"" + stamp + "\"} trailing"
            };
            foreach (string raw in bad)
            {
                long p = -1, c = -1, ca = -1;
                bool ok;
                try { ok = CostLedger.TryParseUsage(raw, out p, out c, out ca); }
                catch (Exception ex)
                {
                    throw new Exception("Cost ledger: TryParseUsage threw for [" + (raw ?? "<null>") + "]: " + ex.Message);
                }
                Check(!ok && p == 0 && c == 0 && ca == 0, "bad usage rejected: [" + (raw ?? "<null>") + "]");
            }
            // Leading BOM / whitespace around a valid response is tolerated.
            Check(Parsed("\uFEFF  {\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3}}  ", out prompt, out completion, out cached) &&
                prompt == 7 && completion == 3 && cached == 0, "BOM and whitespace around response");
        }

        static void ConfigureValidation()
        {
            var ledger = new CostLedger(NewPath("config"));
            ledger.Configure(2.0, 4.0, 0.5, 1.0);
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(-1.0, 4.0, 0.5, 1.0); }, "", "negative double input rate");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(2.0, Double.NaN, 0.5, 1.0); }, "", "NaN output rate");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(2.0, 4.0, Double.PositiveInfinity, 1.0); }, "", "infinite daily limit");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(2.0, 4.0, 0.5, -0.1); }, "", "negative double total limit");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(-1m, 4m, 0.5m, 1m); }, "", "negative decimal rate");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(2m, 4m, 0.5m, -1m); }, "", "negative decimal limit");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(2, 4, -1, 1); }, "", "negative int limit");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(Double.PositiveInfinity, 0, 0, 0); }, "", "infinite int-overload rate");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.Configure(10000000000000.0, 4.0, 0.5, 1.0); }, "", "absurd rate rejected");
            var s = ledger.Summary();
            Check(s.InputRate == 2m && s.OutputRate == 4m && s.DailyLimit == 0.5m && s.TotalLimit == 1m,
                "rejected Configure leaves the previous settings intact");

            // All three overloads are usable; repeated calls simply replace settings.
            ledger.Configure(0, 0, 0, 0);
            s = ledger.Summary();
            Check(s.InputRate == 0m && s.OutputRate == 0m && s.DailyLimit == 0m && s.TotalLimit == 0m,
                "int Configure zeroes rates and limits");
            ledger.Configure(0.1, 0.2, 3.0, 4.0);
            ledger.Configure(0.1, 0.2, 3.0, 4.0);
            s = ledger.Summary();
            Check(s.InputRate == 0.1m && s.OutputRate == 0.2m && s.DailyLimit == 3m && s.TotalLimit == 4m,
                "Configure is repeatable");
            ledger.Configure(1m, 2m, 3m, 4m);
            s = ledger.Summary();
            Check(s.InputRate == 1m && s.OutputRate == 2m && s.DailyLimit == 3m && s.TotalLimit == 4m,
                "decimal Configure overload");
            ledger.Configure(1.0, 2.0, 3.0, 4.0);
            s = ledger.Summary();
            Check(s.InputRate == 1m && s.OutputRate == 2m && s.DailyLimit == 3m && s.TotalLimit == 4m,
                "double Configure overload");
            // Zero rates/limits must never throw, even though spend is recorded.
            ledger.Configure(0.0, 0.0, 0.0, 0.0);
            ledger.CheckBudget();
        }

        static void PricingAndRecords()
        {
            string path = NewPath("pricing");
            var ledger = new CostLedger(path);
            var empty = ledger.Summary();
            Check(empty.TodayCalls == 0 && empty.TotalCalls == 0 && empty.TodayCost == 0m && empty.TotalCost == 0m &&
                empty.TodayPrompt == 0 && empty.TotalPrompt == 0 && empty.LastError == "" && empty.Path == path,
                "new ledger starts empty");
            Check(!File.Exists(path), "constructing a ledger does not create the file");

            ledger.Configure(2.0, 8.0, 0.0, 0.0);
            string endpoint = "https://user:supersecret@api.example.com:8443/private/v1/chat/completions?api_key=sk-shouldneverappear&x=1";
            Check(ledger.RecordResponse(endpoint, "qwen-vl-test", ChatResponse(1000, 500, 200)), "record response");
            var s = ledger.Summary();
            Check(s.TodayCalls == 1 && s.TotalCalls == 1, "one call counted");
            Check(s.TodayPrompt == 1000 && s.TodayCompletion == 500 && s.TodayCached == 200 &&
                s.TotalPrompt == 1000 && s.TotalCompletion == 500 && s.TotalCached == 200, "tokens counted");
            Check(s.TodayCost == 0.006m && s.TotalCost == 0.006m, "cost = prompt/1e6*input + completion/1e6*output");
            Check(s.InputRate == 2m && s.OutputRate == 8m && s.DailyLimit == 0m && s.TotalLimit == 0m, "rates and limits reported");
            Check(s.LastError == "" && s.Path == path, "summary metadata");

            var lines = Lines(path);
            Check(lines.Count == 1, "one JSONL line");
            var rec = lines[0];
            Check(rec.Count == 9, "record has exactly the nine required fields");
            foreach (string key in new[] { "at", "host", "model", "prompt", "completion", "cached", "cost", "inputRate", "outputRate" })
                Check(rec.ContainsKey(key), "record field " + key);
            Check((string)rec["host"] == "api.example.com:8443", "host records authority with explicit port");
            Check((string)rec["model"] == "qwen-vl-test", "model recorded");
            Check(Whole(rec, "prompt") == 1000 && Whole(rec, "completion") == 500 && Whole(rec, "cached") == 200, "line tokens");
            Check(Money(rec, "cost") == 0.006m && Money(rec, "inputRate") == 2m && Money(rec, "outputRate") == 8m, "line rate/cost fields");
            DateTimeOffset at;
            Check(DateTimeOffset.TryParse((string)rec["at"], CultureInfo.InvariantCulture, DateTimeStyles.None, out at), "at parses as ISO 8601");
            Check(at.Offset == DateTimeOffset.Now.Offset, "at carries the local UTC offset");
            Check(at.Date == DateTimeOffset.Now.Date, "at is the local date");
            string text = File.ReadAllText(path, Encoding.UTF8);
            foreach (string secret in new[] { "supersecret", "user:", "private/v1", "api_key", "shouldneverappear", "https://", "chat/completions" })
                Check(text.IndexOf(secret, StringComparison.OrdinalIgnoreCase) < 0, "ledger must not contain " + secret);

            // Uri overload (the shape ChatAsync uses) and cached tokens not changing the formula.
            Check(ledger.RecordResponse(new Uri("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"), "qwen3-vl",
                ChatResponse(100, 20, 5)), "Uri RecordResponse");
            s = ledger.Summary();
            Check(s.TotalCalls == 2 && s.TotalCost == 0.00636m, "second record priced independently");

            // RecordUsage for tests: large counts priced in CNY per million tokens.
            Check(ledger.RecordUsage("http://127.0.0.1:8080/v1/chat/completions", "local-model", 2000000, 500000, 1000000),
                "large RecordUsage");
            s = ledger.Summary();
            Check(s.TotalCost == 8.00636m, "million-token pricing");
            Check(ledger.RecordUsage(new Uri("https://api.example.com/v1"), "m", 1, 1), "Uri RecordUsage with default cached");
            s = ledger.Summary();
            Check(s.TodayCalls == 4 && s.TotalCalls == 4, "four calls counted");
            Check(s.TodayPrompt == 2001101 && s.TotalPrompt == 2001101, "prompt total");
            Check(s.TodayCompletion == 500521 && s.TotalCompletion == 500521, "completion total");
            Check(s.TodayCached == 1000205 && s.TotalCached == 1000205, "cached total");
            Check(s.TodayCost == 8.00637m && s.TotalCost == 8.00637m, "summed cost");
            Check(s.LastError == "", "successful writes leave LastError empty");

            lines = Lines(path);
            Check(lines.Count == 4, "four JSONL lines");
            Check((string)lines[1]["host"] == "dashscope.aliyuncs.com", "default port omitted from authority");
            Check((string)lines[2]["host"] == "127.0.0.1:8080", "loopback authority with port");
            Check((string)lines[3]["host"] == "api.example.com", "Uri authority without port");
            Check((string)lines[3]["model"] == "m", "model recorded for Uri usage");
            Check(Money(lines[2], "cost") == 8m, "large record cost");
            Check(Money(lines[3], "cost") == 0.00001m, "small record cost");

            // Missing/invalid usage is a safe false: no record, no LastError, no count.
            Check(!ledger.RecordResponse("https://api.example.com/v1", "m",
                "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"ok\"}}]}"), "response without usage returns false");
            Check(!ledger.RecordResponse(new Uri("https://api.example.com/v1"), "m", "not json"), "invalid response returns false");
            s = ledger.Summary();
            Check(s.TotalCalls == 4 && s.TotalCost == 8.00637m && s.LastError == "", "failed usage parse leaves the ledger untouched");
            Check(Lines(path).Count == 4, "failed usage parse writes no line");

            // Invalid direct token counts are rejected instead of being silently clamped.
            Throws<ArgumentOutOfRangeException>(delegate { ledger.RecordUsage("https://api.example.com/v1", "m", -1, 0); }, "", "negative prompt tokens");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.RecordUsage("https://api.example.com/v1", "m", 10, -1); }, "", "negative completion tokens");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.RecordUsage("https://api.example.com/v1", "m", 10, 0, -1); }, "", "negative cached tokens");
            Throws<ArgumentOutOfRangeException>(delegate { ledger.RecordUsage(new Uri("https://api.example.com/v1"), "m", 10, 0, 11); }, "", "cached tokens above prompt tokens");
            Check(ledger.Summary().TotalCalls == 4, "rejected RecordUsage calls are not counted");

            // Fractional rates keep exact decimal arithmetic.
            var fractional = new CostLedger(NewPath("fractional"));
            fractional.Configure(0.25, 1.5, 0.0, 0.0);
            Check(fractional.RecordUsage("https://api.example.com/v1", "m", 1, 1, 1), "fractional record");
            Check(fractional.Summary().TotalCost == 0.00000175m, "fractional cost is exact");

            // A zero rate means that side is not estimated; the other side still is.
            var partial = new CostLedger(NewPath("partial-rate"));
            partial.Configure(2.0, 0.0, 0.0, 0.0);
            Check(partial.RecordResponse("https://api.example.com/v1", "m", ChatResponse(1000, 1000, 0)), "zero output rate record");
            Check(partial.Summary().TotalCost == 0.002m, "zero output rate only prices prompt tokens");

            // All-zero rates still record tokens with zero cost and never throw.
            var unpriced = new CostLedger(NewPath("unpriced"));
            unpriced.Configure(0.0, 0.0, 0.0, 0.0);
            Check(unpriced.RecordResponse("https://api.example.com/v1", "m", ChatResponse(1000, 500, 100)), "unpriced record");
            var u = unpriced.Summary();
            Check(u.TodayCalls == 1 && u.TodayPrompt == 1000 && u.TodayCompletion == 500 && u.TodayCached == 100 &&
                u.TodayCost == 0m && u.TotalCost == 0m && u.InputRate == 0m && u.OutputRate == 0m, "unpriced usage is recorded with cost 0");
            unpriced.CheckBudget();
        }

        static void EndpointHygiene()
        {
            string path = NewPath("endpoint");
            var ledger = new CostLedger(path);
            ledger.Configure(1.0, 1.0, 0.0, 0.0);
            string response = ChatResponse(100, 10, 0);
            Check(ledger.RecordResponse("https://user:secretpass@api.example.com/private/v1/chat/completions?api_key=sk-1234567890abcdef",
                "m1", response), "endpoint with userinfo/query accepted");
            Check(ledger.RecordResponse(new Uri("https://api.example.com:9443/private/v1/chat/completions"), "m2", response), "Uri endpoint accepted");
            Check(ledger.RecordResponse("http://127.0.0.1:8080/v1/chat/completions", "m3", response), "loopback endpoint accepted");
            Check(ledger.RecordResponse("api.example.com/private/v1/chat/completions?token=SECRET", "m4", response), "scheme-less endpoint still records usage");
            Check(ledger.RecordResponse((string)null, "m5", response), "null endpoint still records usage");
            Check(ledger.RecordResponse("ftp://files.example.com/private/v1", "m6", response), "non-http endpoint still records usage");
            Check(ledger.RecordUsage(new Uri("https://usage.example.com/v1/chat/completions"), "sk-abcdefgh12345678", 10, 0, 0),
                "key-like model label accepted");
            var lines = Lines(path);
            Check(lines.Count == 7, "all hygiene records written");
            Check((string)lines[0]["host"] == "api.example.com", "userinfo stripped from authority");
            Check((string)lines[1]["host"] == "api.example.com:9443", "explicit port kept in authority");
            Check((string)lines[2]["host"] == "127.0.0.1:8080", "loopback authority kept");
            Check((string)lines[3]["host"] == "", "unparseable endpoint stores no host");
            Check((string)lines[4]["host"] == "", "null endpoint stores no host");
            Check((string)lines[5]["host"] == "", "unsupported scheme stores no host");
            Check((string)lines[6]["host"] == "usage.example.com", "usage Uri authority stored");
            Check((string)lines[6]["model"] == "[已隐藏]", "key-like model label is redacted");
            string text = File.ReadAllText(path, Encoding.UTF8);
            foreach (string secret in new[] {
                "secretpass", "user:", "sk-1234567890abcdef", "SECRET", "sk-abcdefgh12345678",
                "/private", "chat/completions", "api_key", "token=", "https://", "http://", "ftp://" })
                Check(text.IndexOf(secret, StringComparison.OrdinalIgnoreCase) < 0, "ledger leaked endpoint detail: " + secret);
        }

        static void BudgetBlocks()
        {
            var ledger = new CostLedger(NewPath("budget"));
            ledger.Configure(1m, 1m, 0.003m, 0m); // decimal overload; 0 total means unlimited
            Check(ledger.RecordResponse("https://api.example.com/v1", "m", ChatResponse(1000, 1000, 0)), "first call (0.002)");
            ledger.CheckBudget(); // below the daily limit
            Check(ledger.RecordResponse("https://api.example.com/v1", "m", ChatResponse(500, 500, 0)), "second call (0.003 total)");
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "今日", "daily budget blocks at the exact limit");
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "预算上限", "daily message states the limit explicitly");

            // A response that was already paid for is still recorded after the limit.
            Check(ledger.RecordResponse("https://api.example.com/v1", "m", ChatResponse(1000, 0, 0)), "record after reaching the daily limit");
            var s = ledger.Summary();
            Check(s.TodayCalls == 3 && s.TodayCost == 0.004m && s.TotalCost == 0.004m, "over-limit usage is still counted");
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "今日", "daily budget remains blocking");

            // Total-only budget.
            ledger.Configure(1.0, 1.0, 0.0, 0.003);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "总预算", "total budget blocks even when daily is unlimited");
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "上限", "total message states the limit explicitly");

            // Exact equality blocks for both limits.
            ledger.Configure(1.0, 1.0, 0.0, 0.004);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "总预算", "total budget blocks at the exact limit");
            ledger.Configure(1.0, 1.0, 0.004, 0.0);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "今日", "daily budget blocks at exact equality");

            // Both reached: the daily limit is reported first.
            ledger.Configure(1.0, 1.0, 0.001, 0.001);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "今日", "daily limit is checked before total");

            // Zero disables both checks.
            ledger.Configure(0, 0, 0, 0);
            ledger.CheckBudget();
            ledger.Configure(0.0, 0.0, 0.0, 0.0);
            ledger.CheckBudget();

            // Above both limits passes.
            ledger.Configure(1.0, 1.0, 0.0041, 0.0041);
            ledger.CheckBudget();
            s = ledger.Summary();
            Check(s.DailyLimit == 0.0041m && s.TotalLimit == 0.0041m && s.InputRate == 1m && s.OutputRate == 1m,
                "Summary exposes the active limits and rates");
        }

        static void DayAttribution()
        {
            string path = NewPath("days");
            DateTimeOffset now = DateTimeOffset.Now;
            DateTimeOffset yesterday = now.AddDays(-1);
            string text = RawLine(yesterday, 0.004m, 10, 5, 0) + "\n" + RawLine(now, 0.002m, 1000, 1000, 0) + "\n";
            File.WriteAllText(path, text, new UTF8Encoding(false));
            var ledger = new CostLedger(path);
            var s = ledger.Summary();
            Check(s.TotalCalls == 2 && s.TodayCalls == 1, "yesterday and today calls separated");
            Check(s.TotalPrompt == 1010 && s.TodayPrompt == 1000 && s.TotalCompletion == 1005 && s.TodayCompletion == 1000, "yesterday and today tokens separated");
            Check(s.TotalCost == 0.006m && s.TodayCost == 0.002m, "yesterday cost counts toward total only");
            Check(s.LastError == "", "day attribution loads cleanly");

            // Today 0.002 < daily 0.003, but total 0.006 >= total 0.005 -> total blocks.
            ledger.Configure(1.0, 1.0, 0.003, 0.005);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "总预算", "yesterday's spend blocks the total budget");
            // Today 0.002 >= daily 0.0015 -> daily blocks.
            ledger.Configure(1.0, 1.0, 0.0015, 0.0);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "今日", "today's budget only counts today");
            // Both limits above today's and total spend -> passes.
            ledger.Configure(1.0, 1.0, 0.0021, 0.007);
            ledger.CheckBudget();
            ledger.Configure(0, 0, 0, 0);
            ledger.CheckBudget();
        }

        static void PersistenceReload()
        {
            string path = NewPath("reload");
            var a = new CostLedger(path);
            a.Configure(1.0, 2.0, 0.0, 0.0);
            Check(a.RecordResponse("https://api.example.com/v1", "model-a", ChatResponse(1000, 100, 50)), "record 1");
            Check(a.RecordUsage("https://api.example.com/v1", "model-b", 200, 40, 10), "record 2");
            Check(Lines(path).Count == 2, "two lines persisted");

            var b = new CostLedger(path);
            var s = b.Summary();
            Check(s.TodayCalls == 2 && s.TotalCalls == 2, "reload calls");
            Check(s.TodayPrompt == 1200 && s.TotalPrompt == 1200, "reload prompt tokens");
            Check(s.TodayCompletion == 140 && s.TotalCompletion == 140, "reload completion tokens");
            Check(s.TodayCached == 60 && s.TotalCached == 60, "reload cached tokens");
            Check(s.TodayCost == 0.00148m && s.TotalCost == 0.00148m, "reload cost from recorded values");
            Check(s.InputRate == 0m && s.OutputRate == 0m && s.DailyLimit == 0m && s.TotalLimit == 0m,
                "reloaded ledger starts with unconfigured rates/limits");
            Check(s.LastError == "", "reload is clean");

            // Configure again and append: existing lines must not be overwritten.
            b.Configure(1.0, 2.0, 0.0, 0.0);
            Check(b.RecordResponse("https://api.example.com/v1", "model-a", ChatResponse(0, 10, 0)), "append after reload");
            s = b.Summary();
            Check(s.TodayCalls == 3 && s.TotalCalls == 3 && s.TodayCost == 0.0015m && s.TotalCost == 0.0015m,
                "appended record counted with loaded totals");
            Check(Lines(path).Count == 3, "append keeps earlier lines");

            var c = new CostLedger(path);
            s = c.Summary();
            Check(s.TodayCalls == 3 && s.TotalCalls == 3, "second reload calls");
            Check(s.TodayPrompt == 1200 && s.TotalPrompt == 1200 && s.TodayCompletion == 150 && s.TotalCompletion == 150 &&
                s.TodayCached == 60 && s.TotalCached == 60, "second reload tokens");
            Check(s.TodayCost == 0.0015m && s.TotalCost == 0.0015m, "second reload cost");
        }

        static void BadLinesAndTornTail()
        {
            string path = NewPath("badlines");
            DateTimeOffset now = DateTimeOffset.Now;
            string stamp = now.ToString("o", CultureInfo.InvariantCulture);
            string good1 = RawLine(now, 0.001m, 100, 10, 5);
            string good2 = RawLine(now, 0.002m, 200, 20, 10);
            string torn = "{\"at\":\"" + stamp + "\",\"cost\":0.5";
            string[] raw = {
                "\uFEFF" + good1, // BOM before the first record
                "{broken json",
                "",
                "   ",
                "[1,2,3]",
                "null",
                "42",
                "{\"at\":\"" + stamp + "\",\"cost\":\"oops\",\"prompt\":10,\"completion\":5}",
                "{\"at\":\"" + stamp + "\",\"prompt\":10}",
                "{\"cost\":0.5,\"prompt\":10}",
                "{\"at\":\"not-a-date\",\"cost\":0.5,\"prompt\":10}",
                "{\"at\":\"" + stamp + "\",\"cost\":-0.5,\"prompt\":10}",
                "{\"at\":\"" + stamp + "\",\"cost\":0.5,\"prompt\":\"10\"}",
                "{\"at\":\"" + stamp + "\",\"cost\":0.5,\"prompt\":10.5}",
                "{\"at\":\"" + stamp + "\",\"cost\":0.5,\"prompt\":10,\"cached\":11}",
                "{\"at\":\"" + stamp + "\",\"cost\":0.5,\"prompt\":10,\"cached\":-1}",
                "{\"at\":\"" + stamp + "\",\"cost\":0.5,\"prompt\":10,\"completion\":5,\"cached\":\"x\"}",
                "{\"at\":\"" + stamp + "\",\"cost\":1e400,\"prompt\":10}",
                good2,
                torn // truncated final line without a newline
            };
            File.WriteAllText(path, String.Join("\n", raw), new UTF8Encoding(false));
            var ledger = new CostLedger(path);
            var s = ledger.Summary();
            Check(s.TotalCalls == 2 && s.TodayCalls == 2, "malformed lines skipped, valid lines counted");
            Check(s.TotalPrompt == 300 && s.TodayPrompt == 300 && s.TotalCompletion == 30 && s.TodayCompletion == 30 &&
                s.TotalCached == 15 && s.TodayCached == 15, "malformed lines do not contribute tokens");
            Check(s.TotalCost == 0.003m && s.TodayCost == 0.003m, "malformed lines do not contribute cost");
            Check(s.LastError == "", "malformed lines are tolerated silently");
            ledger.Configure(1.0, 1.0, 0.001, 0.0);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "今日", "valid lines still enforce the budget");
            ledger.Configure(1.0, 1.0, 0.0, 0.0);

            // Appending after a torn line must add a separator, not glue onto the junk.
            Check(ledger.RecordUsage("https://api.example.com/v1", "after-torn", 1000, 0, 0), "append after torn tail");
            var reloaded = new CostLedger(path);
            s = reloaded.Summary();
            Check(s.TotalCalls == 3 && s.TodayCalls == 3, "record after torn tail survives reload");
            Check(s.TotalCost == 0.004m && s.TodayCost == 0.004m, "record after torn tail cost survives reload");

            // A file containing only junk behaves like an empty ledger.
            string junkPath = NewPath("junk");
            File.WriteAllText(junkPath, "not json\n{}\n[]\n", new UTF8Encoding(false));
            var junk = new CostLedger(junkPath);
            Check(junk.Summary().TotalCalls == 0 && junk.Summary().TotalCost == 0m && junk.Summary().LastError == "",
                "file with only malformed lines is an empty ledger");
            junk.Configure(1.0, 1.0, 0.001, 0.0);
            junk.CheckBudget();
        }

        static void ClearAndReuse()
        {
            string path = NewPath("clear");
            var ledger = new CostLedger(path);
            ledger.Configure(1.0, 2.0, 0.01, 0.02);
            Check(ledger.RecordUsage("https://api.example.com/v1", "m", 1000, 500, 100), "record before clear");
            Check(File.Exists(path), "ledger file exists before clear");
            Check(ledger.Summary().TotalCost == 0.002m, "cost before clear");

            ledger.Clear();
            var s = ledger.Summary();
            Check(s.TodayCalls == 0 && s.TotalCalls == 0 && s.TodayPrompt == 0 && s.TotalPrompt == 0 &&
                s.TodayCompletion == 0 && s.TotalCompletion == 0 && s.TodayCached == 0 && s.TotalCached == 0,
                "Clear resets today and total entries");
            Check(s.TodayCost == 0m && s.TotalCost == 0m, "Clear resets cost");
            Check(s.LastError == "", "Clear resets LastError");
            Check(s.InputRate == 1m && s.OutputRate == 2m && s.DailyLimit == 0.01m && s.TotalLimit == 0.02m,
                "Clear keeps configured rates and limits");
            Check(!File.Exists(path), "Clear removes the ledger file");
            ledger.CheckBudget();
            var reloaded = new CostLedger(path);
            Check(reloaded.Summary().TotalCalls == 0 && reloaded.Summary().TotalCost == 0m, "Clear persisted");

            Check(ledger.RecordUsage("https://api.example.com/v1", "m", 1000, 0, 0), "record after clear");
            s = ledger.Summary();
            Check(s.TotalCalls == 1 && s.TotalCost == 0.001m, "ledger works after clear");
            var third = new CostLedger(path);
            Check(third.Summary().TotalCalls == 1 && third.Summary().TotalCost == 0.001m, "record after clear persisted");

            // A reader holding the file without FileShare.Delete blocks deletion;
            // Clear must truncate in place rather than leave stale totals behind.
            using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                ledger.Clear();
                s = ledger.Summary();
                Check(s.TotalCalls == 0 && s.TotalCost == 0m && s.LastError == "", "Clear works while a reader holds the file");
            }
            Check(!File.Exists(path) || new FileInfo(path).Length == 0, "ledger is deleted or truncated after Clear");
            var afterFallback = new CostLedger(path);
            Check(afterFallback.Summary().TotalCalls == 0 && afterFallback.Summary().TotalCost == 0m, "clear with a reader persists");
            Check(ledger.RecordUsage("https://api.example.com/v1", "m", 1000, 0, 0), "record after clear with a reader");
            Check(new CostLedger(path).Summary().TotalCalls == 1, "record after clear with a reader persists");
        }

        static void WriteFailureBlocksBudget()
        {
            // A directory cannot be appended as a JSONL file.
            string blockedPath = Path.Combine(Root, "blocked-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(blockedPath);
            var ledger = new CostLedger(blockedPath);
            Check(ledger.Summary().TotalCalls == 0 && ledger.Summary().LastError == "", "blocked path starts clean");
            ledger.CheckBudget(); // no budgets: no-op
            Check(!ledger.RecordUsage("https://api.example.com/v1", "m", 1000, 100, 0), "write failure without budget returns false");
            var s = ledger.Summary();
            Check(s.TotalCalls == 0 && s.TotalCost == 0m && s.TodayCalls == 0, "failed write is not counted");
            Check(s.LastError.IndexOf("写入", StringComparison.Ordinal) >= 0, "write failure is described in LastError");
            ledger.CheckBudget(); // still no budgets: must stay a no-op

            ledger.Configure(1.0, 1.0, 0.001, 0.0);
            Throws<InvalidOperationException>(delegate { ledger.RecordUsage("https://api.example.com/v1", "m", 1000, 100, 0); },
                "成本账本", "write failure with a budget throws");
            Check(ledger.Summary().TotalCalls == 0 && ledger.Summary().TotalCost == 0m, "thrown write is not counted");
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "成本账本", "budgeted runs stay blocked while writes fail");
            ledger.Configure(0.0, 0.0, 0.0, 0.0);
            ledger.CheckBudget(); // budgets removed: no-op again
            ledger.Configure(1.0, 1.0, 0.001, 0.0);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "成本账本", "unresolved failure blocks budgets again");
            ledger.Clear();
            s = ledger.Summary();
            Check(s.TotalCalls == 0 && s.LastError == "", "Clear resets the write-failure state and LastError");
            ledger.CheckBudget();

            // Repairable failure: a file where the ledger's parent directory should be.
            string blocker = Path.Combine(Root, "blocker-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(blocker, "not a directory", new UTF8Encoding(false));
            string nested = Path.Combine(blocker, "costs.jsonl");
            var retry = new CostLedger(nested);
            retry.Configure(1.0, 1.0, 0.0, 0.0);
            Check(!retry.RecordUsage("https://api.example.com/v1", "m", 1000, 0, 0), "write under a file parent fails without budget");
            Check(retry.Summary().LastError.Length > 0, "parent failure sets LastError");
            Check(!File.Exists(nested), "failed write leaves no ledger file");
            File.Delete(blocker);
            Directory.CreateDirectory(blocker);
            retry.Clear(); // clears the sticky failure after the path is repaired
            Check(retry.Summary().LastError == "", "Clear resets the failure after the path is repaired");
            Check(retry.RecordUsage("https://api.example.com/v1", "m", 1000, 0, 0), "record succeeds after repair and Clear");
            var reloaded = new CostLedger(nested);
            Check(reloaded.Summary().TotalCalls == 1 && reloaded.Summary().TotalCost == 0.001m, "repaired ledger persists");
        }

        static void ReadFailureBlocksBudget()
        {
            string path = NewPath("readfail");
            File.WriteAllText(path, RawLine(DateTimeOffset.Now, 1.0m, 10, 10, 0) + "\n", new UTF8Encoding(false));
            CostLedger ledger;
            using (var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ledger = new CostLedger(path);
                var s = ledger.Summary();
                Check(s.TotalCalls == 0 && s.TotalCost == 0m, "locked ledger loads nothing");
                Check(s.LastError.IndexOf("读取", StringComparison.Ordinal) >= 0, "read failure is described in LastError");
                ledger.CheckBudget(); // no budgets: no-op
                ledger.Configure(1.0, 1.0, 0.0, 10.0);
                Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "成本账本", "a budget refuses to guess from an unreadable ledger");
                ledger.Configure(0.0, 0.0, 0.0, 0.0);
                ledger.CheckBudget(); // budgets removed: no-op
            }

            ledger.Configure(1.0, 1.0, 0.0, 10.0);
            Throws<InvalidOperationException>(delegate { ledger.CheckBudget(); }, "成本账本", "read failure stays sticky until cleared or restarted");
            ledger.Clear();
            var cleared = ledger.Summary();
            Check(cleared.TotalCalls == 0 && cleared.LastError == "", "Clear resets the read-failure state and LastError");
            ledger.CheckBudget();
            Check(ledger.RecordUsage("https://api.example.com/v1", "m", 1000, 0, 0), "write works after the read failure is cleared");
            var reloaded = new CostLedger(path);
            Check(reloaded.Summary().TotalCalls == 1 && reloaded.Summary().TotalCost == 0.001m && reloaded.Summary().LastError == "",
                "ledger is clean after the read failure is cleared");
        }

        static void ConcurrentWrites()
        {
            string path = NewPath("parallel");
            var ledger = new CostLedger(path);
            ledger.Configure(1.0, 2.0, 0.0, 0.0);
            int count = 32;
            Parallel.For(0, count, delegate(int i)
            {
                bool ok = i % 2 == 0
                    ? ledger.RecordUsage("https://api.example.com/v1", "m", 1000, 100, 20)
                    : ledger.RecordResponse(new Uri("https://api.example.com/v1"), "m", ChatResponse(1000, 100, 20));
                if (!ok) throw new Exception("Cost ledger: concurrent record " + i + " failed");
                if (i % 4 == 0) ledger.Summary();
            });
            var s = ledger.Summary();
            Check(s.TotalCalls == count && s.TodayCalls == count, "all concurrent calls counted");
            Check(s.TotalPrompt == count * 1000L && s.TotalCompletion == count * 100L && s.TotalCached == count * 20L,
                "all concurrent tokens counted");
            Check(s.TotalCost == count * 0.0012m && s.TodayCost == count * 0.0012m, "all concurrent costs summed");
            Check(s.LastError == "", "no error under concurrent writes");
            var lines = Lines(path);
            Check(lines.Count == count, "each concurrent call appended exactly one line");
            long prompt = 0, completion = 0, cached = 0;
            decimal cost = 0m;
            foreach (var line in lines)
            {
                Check((string)line["host"] == "api.example.com" && (string)line["model"] == "m", "concurrent line host/model intact");
                prompt += Whole(line, "prompt");
                completion += Whole(line, "completion");
                cached += Whole(line, "cached");
                cost += Money(line, "cost");
            }
            Check(prompt == count * 1000L && completion == count * 100L && cached == count * 20L && cost == 0.0384m,
                "concurrent JSONL lines are complete and uncorrupted");

            // Two ledger instances appending to the same file on the same day.
            string shared = NewPath("shared");
            var a = new CostLedger(shared);
            var b = new CostLedger(shared);
            a.Configure(1.0, 2.0, 0.0, 0.0);
            b.Configure(1.0, 2.0, 0.0, 0.0);
            int n = 12;
            Parallel.For(0, n, delegate(int i)
            {
                var target = i % 2 == 0 ? a : b;
                if (!target.RecordUsage("https://api.example.com/v1", "m", 1000, 100, 0))
                    throw new Exception("Cost ledger: shared record " + i + " failed");
            });
            var c = new CostLedger(shared);
            s = c.Summary();
            Check(s.TotalCalls == n && s.TotalPrompt == n * 1000L && s.TotalCompletion == n * 100L, "two instances append to one ledger");
            Check(s.TotalCost == n * 0.0012m, "two instances cost sum on reload");
            Check(Lines(shared).Count == n, "two instances write one complete line each");
            Check(s.LastError == "", "shared ledger reloads cleanly");
        }

        static void CurrentReplacement()
        {
            string path = NewPath("current");
            CostLedger original = CostLedger.Current;
            var temp = new CostLedger(path);
            try
            {
                CostLedger.Current = temp;
                Check(ReferenceEquals(CostLedger.Current, temp), "Current can be replaced for test isolation");
                temp.Configure(1.0, 2.0, 0.0, 0.0);
                Check(CostLedger.Current.RecordUsage("https://api.example.com/v1", "m", 1000, 100), "Current records usage");
                Check(CostLedger.Current.Summary().TotalCost == 0.0012m, "Current summary reflects records");
                temp.Configure(10.0, 20.0, 0.0, 0.0); // Configure can be called repeatedly
                Check(CostLedger.Current.Summary().InputRate == 10m && CostLedger.Current.Summary().OutputRate == 20m,
                    "Current reconfigured rates are visible in Summary");
                Check(CostLedger.Current.RecordUsage("https://api.example.com/v1", "m", 1000, 100), "second record at new rates");
                Check(CostLedger.Current.Summary().TotalCost == 0.0132m, "each record is priced with the rates active when recorded");
                var lines = Lines(path);
                Check(lines.Count == 2, "two records on the replaced Current");
                Check(Money(lines[0], "cost") == 0.0012m && Money(lines[1], "cost") == 0.012m, "per-record cost keeps its own rates");
                Check(Money(lines[0], "inputRate") == 1m && Money(lines[0], "outputRate") == 2m &&
                    Money(lines[1], "inputRate") == 10m && Money(lines[1], "outputRate") == 20m, "per-record rates are stored");
                temp.Configure(0, 0, 0, 0);
                var s = CostLedger.Current.Summary();
                Check(s.InputRate == 0m && s.OutputRate == 0m && s.DailyLimit == 0m && s.TotalLimit == 0m,
                    "int Configure overload zeroes Current");
                CostLedger.Current.CheckBudget();
            }
            finally
            {
                CostLedger.Current = original;
            }
            Check(ReferenceEquals(CostLedger.Current, original), "Current restored after the test");
        }

    }
}
