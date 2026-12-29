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
