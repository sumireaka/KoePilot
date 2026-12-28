using System;
using System.IO;
using System.Text;
using System.Threading;

namespace KoePilot.Windows
{
    // These tests never open a microphone, contact a service, or require a language pack.
    internal static class VoiceTests
    {
        private static void Require(bool condition, string name)
        {
            if (!condition) throw new Exception("Voice: " + name);
        }

        private static void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception("Voice: expected " + typeof(T).Name);
        }

        public static void Run()
        {
            const string route = "/v1/audio/transcriptions";
            Require(Voice.Endpoint("https://example.org").AbsolutePath == route, "base");
            Require(Voice.Endpoint("https://example.org/custom/v1/").AbsolutePath == "/custom" + route, "prefix");
            Require(Voice.Endpoint("https://example.org" + route + "/").AbsolutePath == route, "full URL");
            Require(Voice.Endpoint("http://127.0.0.1:1234/v1").AbsolutePath == route, "loopback");
            Require(Voice.Endpoint("http://[::1]/v1").AbsolutePath == route, "IPv6");
            foreach (string url in new[] { "", "http://example.org", "http://localhost.example.org",
                "https://name:pass@example.org", "https://example.org?key=x", "https://example.org#x",
                "file:///tmp", "https://example.org/v1/chat/completions", "https://example.org/\nx" })
                Reject<ArgumentException>(() => Voice.Endpoint(url));

            Require(Voice.Transcript("{\"text\":\"打开设置\"}") == "打开设置", "response");
            Reject<InvalidOperationException>(() => Voice.Transcript("{\"text\":12}"));
            Reject<InvalidOperationException>(() => Voice.Transcript("{\"error\":\"invalid\"}"));
            Reject<InvalidOperationException>(() => Voice.Transcript("not JSON"));

            using (var output = new MemoryStream())
            {
                Voice.WriteHeader(output, 32000);
                byte[] header = output.ToArray();
                Require(header.Length == 44 && Encoding.ASCII.GetString(header, 0, 4) == "RIFF" &&
                    BitConverter.ToInt32(header, 4) == 32036 && BitConverter.ToInt32(header, 24) == 16000 &&
                    BitConverter.ToInt16(header, 34) == 16 && BitConverter.ToInt32(header, 40) == 32000, "WAV header");
            }

            using (var voice = new Voice())
            {
                voice.Finish();
                Reject<OperationCanceledException>(() => voice.ListenAsync("", "", "", new CancellationToken(true)).GetAwaiter().GetResult());
                Reject<ArgumentException>(() => voice.ListenAsync("https://example.org", "", "", CancellationToken.None).GetAwaiter().GetResult());
                Reject<ArgumentException>(() => voice.ListenAsync("https://example.org", "model", "x\ny", CancellationToken.None).GetAwaiter().GetResult());
            }
        }
    }
}
