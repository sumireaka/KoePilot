using System;
using System.IO;
using System.Linq;

namespace KoePilot.Windows
{
    internal static class LiveTelemetryTests
    {
        static void Check(bool condition, string name)
        { if (!condition) throw new Exception("Live telemetry: " + name); }

        internal static void Run()
        {
            Check(LiveTelemetry.DeadlineMs(0, 0, 0) == long.MaxValue, "unlimited");
            Check(LiveTelemetry.DeadlineMs(2, 1, 5) == 30000, "estimated budget deadline");
            Check(LiveTelemetry.DeadlineMs(2, 1, 0.25) == 15000, "duration deadline wins");
            var preset = QwenQuickStart.Create("test-only-key", false);
            Check(preset.Ready() && preset.LiveReady() && preset.Key == preset.LiveKey &&
                !preset.LiveScreen && !preset.IndependentAsr && preset.SpeakReplies && preset.LiveMaxMinutes == 5,
                "one-key preset stays audio only and caps trial");
            Check(QwenQuickStart.Create("test-only-key", true).IndependentAsr, "enrolled voiceprint keeps ASR");
            bool refused = false;
            try { QwenQuickStart.Create("", false); } catch (ArgumentException) { refused = true; }
            Check(refused, "empty key rejected");
            refused = false;
            try { new Preferences { LiveBudgetPerSession = 1 }.Validate(); } catch (ArgumentException) { refused = true; }
            Check(refused, "budget without rate rejected");
            refused = false;
            try { new Preferences { LiveMaxMinutes = -1 }.Validate(); } catch (ArgumentException) { refused = true; }
            Check(refused, "negative deadline rejected");

            string folder = Path.Combine(Path.GetTempPath(), "koepilot-live-diag-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var log = new Timeline(folder))
                {
                    long now = 0;
                    preset.LiveEstimatedPerMinute = 2; preset.LiveBudgetPerSession = 1;
                    var meter = new LiveTelemetry(log, preset, "qwen-native-audio", () => now);
                    now = 900; meter.Mark("local_onset");
                    now = 950; meter.MarkEarlyClause("started", "play");
                    now = 980; meter.MarkFirstAction("early_clause");
                    now = 990; meter.MarkFirstAction("duplicate_ignored");
                    now = 1000; meter.Mark("local_end");
                    now = 1300; meter.Mark("turn_end");
                    meter.ResponseStarted();
                    now = 1500; meter.FirstOutput(false); meter.FirstOutput(false);
                    now = 1600; meter.FirstOutput(true); meter.FirstOutput(true);
                    now = 1700; meter.MarkControlStop("takeover_requested", "pointer_move");
                    now = 1706; meter.MarkControlStop("takeover_paused", "pointer_move");
                    now = 1800; meter.MarkControlStop("stop_requested", "esc");
                    now = 1805; meter.MarkControlStop("input_stopped", "esc");
                    string usage = "{\"response\":{\"id\":\"r1\",\"usage\":{\"input_tokens\":120,\"output_tokens\":30,\"input_token_details\":{\"audio_tokens\":20},\"output_token_details\":{\"audio_tokens\":10}}}}";
                    meter.RecordUsage(usage); meter.RecordUsage(usage);
                    meter.RecordUsage("{\"response\":{\"id\":\"r2\"}}");
                    meter.RecordUsage("{\"response\":{\"id\":\"r3\",\"usage\":{\"input_tokens\":\"120\",\"output_tokens\":9}}}");
                    meter.AsrPcmSent(32000);
                    Check(!meter.BudgetReached, "under budget");
                    now = 30000;
                    Check(meter.BudgetReached && Math.Abs(meter.EstimatedCost - 1) < 0.00001, "estimated cap");
                    string summary = meter.Finish();
                    Check(summary.Contains("输入 120 / 输出 30") && summary.Contains("未回报轮次 2") &&
                        summary.Contains("图像/视频入 未回报") && summary.Contains("独立 ASR 已提交 PCM"), "dedupe, optional modalities and missing usage");
                    string[] logs = File.ReadAllLines(log.CurrentLogPath);
                    Check(logs.Count(x => x.Contains("\"detail\":\"first_text\"")) == 1 &&
                        logs.Count(x => x.Contains("\"detail\":\"first_audio_packet\"")) == 1 &&
                        logs.Count(x => x.Contains("\"detail\":\"first_action_dispatched\"")) == 1 &&
                        logs.Any(x => x.Contains("\"detail\":\"early_clause_started\"")) &&
                        logs.Any(x => x.Contains("\"detail\":\"takeover_paused\"")) &&
                        logs.Any(x => x.Contains("\"detail\":\"input_stopped\"")) &&
                        logs.Any(x => x.Contains("\"detail\":\"turn_end\"") && x.Contains("1300")) &&
                        !logs.Any(x => x.Contains("test-only-key") || x.Contains("AQIDBA==")),
                        "monotonic event markers, no keys or PCM in diagnostics");
                }
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            Console.WriteLine("Live telemetry: deadline, usage dedupe, diagnostics and one-key preset passed.");
        }
    }
}
