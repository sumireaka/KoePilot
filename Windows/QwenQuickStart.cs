using System;
namespace KoePilot.Windows
{
    // Public Beijing endpoints. User supplies the regional key. No API call.
    internal static class QwenQuickStart
    {
        internal const string VisionUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1";
        internal const string VisionModel = "qwen3.8-flash";
        internal const string LiveUrl = "https://dashscope.aliyuncs.com";
        internal const string LiveModel = "qwen3.8-omni-flash-realtime";

        internal static bool Beijing(string url)
        {
            Uri target;
            return Uri.TryCreate(url, UriKind.Absolute, out target) &&
                (target.Scheme == "https" || target.Scheme == "wss") && target.IsDefaultPort &&
                target.Host == "dashscope.aliyuncs.com" && target.UserInfo.Length == 0;
        }

        internal static bool CanShare(Preferences p)
        {
            return !p.LiveOpenAI && (p.Url.Length == 0 || Beijing(p.Url)) &&
                (p.LiveUrl.Length == 0 || Beijing(p.LiveUrl));
        }

        // Only rotate optional keys which were already shared on the same service.
        static bool Shared(Preferences p, string url, string key)
        {
            return Beijing(url) && key.Length > 0 && (key == p.Key || key == p.LiveKey);
        }

        internal static void ApplyKey(Preferences p, string key, bool ownerEnrolled)
        {
            if (!CanShare(p)) throw new ArgumentException("当前方案使用其他服务，请在更多设置中分别填写密钥。");
            var preset = Create(key, ownerEnrolled);
            if (Shared(p, p.DirectorUrl, p.DirectorKey)) p.DirectorKey = preset.Key;
            if (Shared(p, p.GroundingUrl, p.GroundingKey)) p.GroundingKey = preset.Key;
            if (Shared(p, p.VoiceUrl, p.VoiceKey)) p.VoiceKey = preset.Key;
            if (!p.LiveReady())
            {
                p.LiveUrl = preset.LiveUrl;
                p.LiveModel = preset.LiveModel;
                p.SpeakReplies = preset.SpeakReplies;
                p.LiveScreen = false;
                p.IndependentAsr = preset.IndependentAsr;
                if (p.LiveMaxMinutes == 0) p.LiveMaxMinutes = preset.LiveMaxMinutes;
            }
            if (!p.Ready()) { p.Url = preset.Url; p.Model = preset.Model; }
            p.Key = p.LiveKey = preset.Key;
        }

        internal static Preferences Create(string key, bool ownerEnrolled)
        {
            key = (key ?? "").Trim();
            if (key.Length == 0) throw new ArgumentException("请先填写北京地域的百炼 API Key。");
            var p = new Preferences {
                Url = VisionUrl, Model = VisionModel, Key = key,
                LiveUrl = LiveUrl, LiveModel = LiveModel, LiveKey = key,
                SpeakReplies = true, LiveScreen = false, IndependentAsr = ownerEnrolled,
                DualEnabled = false, LiveMaxMinutes = 5
            };
            p.Validate();
            return p;
        }
    }
}
