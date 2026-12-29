using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Local diagnostic timestamps and estimates. Never retain raw audio, text,
    // screenshots, credentials or server payloads. Usage is not a bill.
    internal sealed class LiveTelemetry
    {
        readonly object gate = new object();
        readonly Timeline timeline;
        readonly Func<long> elapsed;
        readonly string session = Guid.NewGuid().ToString("N");
        readonly string mode, model;
        readonly double rate;
        readonly HashSet<string> responses = new HashSet<string>(StringComparer.Ordinal);
        long input, output, audioInput, videoInput, audioOutput, asrBytes;
        int metered, missing;
        bool firstText, firstAudio, firstAction, finished, gotAudioIn, gotVisualIn, gotAudioOut;

        internal LiveTelemetry(Timeline timeline, Preferences prefs, string mode, Func<long> clock = null)
        {
            this.timeline = timeline;
            var watch = Stopwatch.StartNew();
            elapsed = clock ?? (() => watch.ElapsedMilliseconds);
            this.mode = mode;
            model = prefs.LiveModel;
            rate = prefs.LiveEstimatedPerMinute;
            Deadline = DeadlineMs(rate, prefs.LiveBudgetPerSession, prefs.LiveMaxMinutes);
            Mark("session_start");
        }

        internal static long DeadlineMs(double rate, double budget, double minutes)
        {
            double ms = Double.PositiveInfinity;
            if (minutes > 0) ms = minutes * 60000.0;
            if (rate > 0 && budget > 0) ms = Math.Min(ms, budget / rate * 60000.0);
            if (Double.IsInfinity(ms) || ms >= long.MaxValue) return long.MaxValue;
            return Math.Max(1, (long)Math.Floor(ms));
        }

        internal long ElapsedMs { get { return Math.Max(0L, elapsed()); } }
        internal long Deadline { get; private set; }
        internal bool BudgetReached { get { return Deadline != long.MaxValue && ElapsedMs >= Deadline; } }
        internal double EstimatedCost { get { return rate * ElapsedMs / 60000.0; } }

        internal void Mark(string stage, string value = "")
        {
            lock (gate)
            {
                if (finished || timeline == null) return;
                if (stage == "local_onset") firstAction = false;
                var fields = new Dictionary<string, string> {
                    { "session", session }, { "mode", mode }, { "model", model },
                    { "since_start_ms", ElapsedMs.ToString(CultureInfo.InvariantCulture) }
                };
                if (!String.IsNullOrEmpty(value)) fields["value"] = value;
                timeline.Record("live.metric", stage, fields);
            }
        }

        internal void MarkFirstAction(string route)
        {
            lock (gate)
            {
                if (finished || firstAction) return;
                firstAction = true;
                Mark("first_action_dispatched", route ?? "");
            }
        }

        internal void ResetTurnAction()
        {
            lock (gate) { firstAction = false; }
        }

        internal void MarkEarlyClause(string state, string kind = "")
        {
            if (String.IsNullOrEmpty(state)) return;
            Mark("early_clause_" + state, kind ?? "");
        }

        internal void MarkControlStop(string stage, string source = "")
        {
            if (String.IsNullOrEmpty(stage)) return;
            Mark(stage, source ?? "");
        }

        internal void ResponseStarted()
        {
            lock (gate) { firstAudio = firstText = false; Mark("response_created"); }
        }

        internal void FirstOutput(bool audio)
        {
            lock (gate)
            {
                if (audio ? firstAudio : firstText) return;
                if (audio) firstAudio = true; else firstText = true;
                Mark(audio ? "first_audio_packet" : "first_text");
            }
        }

        internal void AsrPcmSent(int bytes)
        {
            // PCM16 mono 16kHz input, including silence; no raw samples retained.
            lock (gate) { if (!finished) asrBytes += Math.Max(0, bytes); }
        }

        static Dictionary<string, object> Child(Dictionary<string, object> parent, string key)
        {
            object value;
            return parent != null && parent.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }

        static bool Count(Dictionary<string, object> parent, string key, out long n)
        {
            n = 0; object value;
            if (parent == null || !parent.TryGetValue(key, out value) || value == null ||
                value is string || value is bool) return false;
            try
            {
                decimal d = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (d < 0 || d > Int32.MaxValue || d != Decimal.Truncate(d)) return false;
                n = (long)d; return true;
            }
            catch (Exception) { return false; }
        }

        internal void RecordUsage(string raw)
        {
            lock (gate)
            {
                if (finished) return;
                try
                {
                    if (String.IsNullOrEmpty(raw) || raw.Length > 2 * 1024 * 1024) { missing++; return; }
                    var root = new JavaScriptSerializer { MaxJsonLength = 2 * 1024 * 1024, RecursionLimit = 24 }
                        .DeserializeObject(raw) as Dictionary<string, object>;
                    var response = Child(root, "response");
                    object idValue;
                    string id = response != null && response.TryGetValue("id", out idValue) ? idValue as string : null;
                    if (String.IsNullOrEmpty(id) || id.Length > 256) { missing++; Mark("usage_unavailable"); return; }
                    if (responses.Count >= 10000) { missing++; return; }
                    if (!responses.Add(id)) return;
                    var usage = Child(response, "usage");
                    long i, o;
                    if (!Count(usage, "input_tokens", out i) || !Count(usage, "output_tokens", out o))
                    { missing++; Mark("usage_unavailable"); return; }
                    input += i; output += o; metered++;
                    var inputDetails = Child(usage, "input_token_details") ?? Child(usage, "input_tokens_details");
                    var outputDetails = Child(usage, "output_token_details") ?? Child(usage, "output_tokens_details");
                    long n;
                    if (Count(inputDetails, "audio_tokens", out n)) { audioInput += n; gotAudioIn = true; }
                    if (Count(inputDetails, "video_tokens", out n)) { videoInput += n; gotVisualIn = true; }
                    if (Count(inputDetails, "image_tokens", out n)) { videoInput += n; gotVisualIn = true; }
                    if (Count(outputDetails, "audio_tokens", out n)) { audioOutput += n; gotAudioOut = true; }
                    Mark("usage_received", "input=" + i + ";output=" + o);
                }
                catch (Exception) { missing++; Mark("usage_unavailable"); }
            }
        }

        internal string Summary()
        {
            lock (gate)
            {
                string cost = rate > 0 ? "估算 ¥" + EstimatedCost.ToString("0.0000", CultureInfo.CurrentCulture) +
                    "（自填每分钟综合单价）" : "未设置综合单价，费用未知";
                string usage = metered > 0 ? "服务回报 tokens：输入 " + input + " / 输出 " + output +
                    "（音频入/出 " + (gotAudioIn ? audioInput.ToString() : "未回报") + "/" +
                    (gotAudioOut ? audioOutput.ToString() : "未回报") + "、图像/视频入 " +
                    (gotVisualIn ? videoInput.ToString() : "未回报") + "）"
                    : "暂无服务端 token 回报";
                return mode + " · " + (ElapsedMs / 1000.0).ToString("0.0", CultureInfo.CurrentCulture) +
                    " 秒 · " + cost + "；" + usage + "；未回报轮次 " + missing +
                    "；独立 ASR 已提交 PCM " + (asrBytes / 32000.0).ToString("0.0", CultureInfo.CurrentCulture) + " 秒。";
            }
        }

        internal string Finish()
        {
            lock (gate)
            {
                string summary = Summary();
                if (!finished) { Mark("session_end", summary); finished = true; }
                return summary;
            }
        }
    }
}
