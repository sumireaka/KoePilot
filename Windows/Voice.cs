using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Both recognizers receive the same bounded, in-memory WAV. The microphone is
    // closed before recognition starts. Local dictation never falls back to HTTP.
    internal sealed class Voice : IDisposable
    {
        private readonly object gate = new object();
        private ManualResetEvent finish;
        private CancellationTokenSource active;
        private bool disposed;

        private static RecognizerInfo Recognizer()
        {
            return SpeechRecognitionEngine.InstalledRecognizers()
                .OrderByDescending(r => r.Culture.Name == "zh-CN")
                .ThenByDescending(r => r.Culture.TwoLetterISOLanguageName == "zh")
                .FirstOrDefault();
        }

        public static string LocalLanguage
        {
            get
            {
                try
                {
                    var recognizer = Recognizer();
                    return recognizer == null ? null : recognizer.Culture.Name;
                }
                catch (Exception) { return null; }
            }
        }

        public static bool UsesChatCompletionsAsr(string endpoint, string model)
        {
            string m = (model ?? "").Trim().ToLowerInvariant();
            if (m.StartsWith("qwen3-asr", StringComparison.Ordinal) ||
                m.StartsWith("qwen-audio", StringComparison.Ordinal) ||
                m.StartsWith("qwen2-audio", StringComparison.Ordinal) ||
                m.StartsWith("qwen-omni", StringComparison.Ordinal))
                return true;
            string e = (endpoint ?? "").Trim().ToLowerInvariant();
            return e.EndsWith("/chat/completions", StringComparison.Ordinal) && m.Length > 0;
        }

        public static Uri Endpoint(string endpoint)
        {
            return Endpoint(endpoint, "");
        }

        public static Uri Endpoint(string endpoint, string model)
        {
            string value = (endpoint ?? "").Trim();
            Uri address;
            if (value.Length > 2048 || value.IndexOfAny(new[] { '\\', '\r', '\n', '\t' }) != -1 ||
                !Uri.TryCreate(value, UriKind.Absolute, out address) ||
                !(address.Scheme == Uri.UriSchemeHttps ||
                  (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)) ||
                String.IsNullOrEmpty(address.Host) || address.Port <= 0 || address.UserInfo != "" ||
                address.Query != "" || address.Fragment != "")
                throw new ArgumentException("请使用 HTTPS 语音服务地址或本机 HTTP 地址，不要在地址中填写密钥。");
            string path = address.AbsolutePath.TrimEnd('/');
            if (UsesChatCompletionsAsr(value, model))
            {
                if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
                    path = path.Substring(0, path.Length - "/audio/transcriptions".Length);
                if (path.Length == 0)
                    path = address.Host.IndexOf("aliyuncs.com", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "/compatible-mode/v1" : "/v1";
                if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                    path += "/chat/completions";
                return new Uri(address.GetLeftPart(UriPartial.Authority) + path);
            }
            const string route = "/audio/transcriptions";
            if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请填写语音服务的 /v1 地址或完整的 /audio/transcriptions 地址（百炼 qwen3-asr-flash 请同时填写模型 ID）。");
            if (path.Length == 0) path = "/v1";
            if (!path.EndsWith(route, StringComparison.OrdinalIgnoreCase)) path += route;
            return new Uri(address.GetLeftPart(UriPartial.Authority) + path);
        }

        public async Task<string> ListenAsync(string endpoint, string model, string apiKey, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string cleanModel = (model ?? "").Trim();
            Uri address = String.IsNullOrWhiteSpace(endpoint) ? null : Endpoint(endpoint, cleanModel);
            if (address != null)
            {
                if (cleanModel.Length == 0 || cleanModel.Length > 256)
                    throw new ArgumentException("请先填写语音转写模型名称。");
                apiKey = (apiKey ?? "").Trim();
                if (apiKey.Any(c => c < 33 || c > 126))
                    throw new ArgumentException("请检查语音服务密钥格式。");
            }
            if (address == null && LocalLanguage == null)
                throw new InvalidOperationException("未找到本机语音识别器。请安装 Windows 语音包，或在设置中配置语音转写服务。");

            using (var stop = new ManualResetEvent(false))
            using (var source = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                lock (gate)
                {
                    if (disposed) throw new ObjectDisposedException("Voice");
                    if (active != null) throw new InvalidOperationException("正在处理上一段语音，请稍候。");
                    finish = stop;
                    active = source;
                }
                byte[] wav = null;
                try
                {
                    CancellationToken cancel = source.Token;
                    wav = await Task.Run(() => Record(stop, cancel), cancel).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    string text = await TranscribeWavAsync(endpoint, cleanModel, apiKey, wav, cancel).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    if (String.IsNullOrWhiteSpace(text))
                        throw new InvalidOperationException("没有听清，请靠近麦克风重试。");
                    return text.Trim();
                }
                finally
                {
                    if (wav != null) Array.Clear(wav, 0, wav.Length);
                    lock (gate) { finish = null; active = null; }
                }
            }
        }

        // Transcribes an already-captured 16 kHz mono PCM16 WAV buffer (mic or explicit one-shot speaker loopback).
        public static async Task<string> TranscribeWavAsync(string endpoint, string model, string apiKey, byte[] wav, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (wav == null || wav.Length <= HeaderLength)
                throw new ArgumentException("录音数据为空。");
            string cleanModel = (model ?? "").Trim();
            Uri address = String.IsNullOrWhiteSpace(endpoint) ? null : Endpoint(endpoint, cleanModel);
            if (address != null)
            {
                if (cleanModel.Length == 0 || cleanModel.Length > 256)
                    throw new ArgumentException("请先填写语音转写模型名称。");
                apiKey = (apiKey ?? "").Trim();
                if (apiKey.Any(c => c < 33 || c > 126))
                    throw new ArgumentException("请检查语音服务密钥格式。");
                return UsesChatCompletionsAsr(endpoint, cleanModel)
                    ? await TranscribeChatAudioAsync(address, cleanModel, apiKey, wav, token).ConfigureAwait(false)
                    : await Transcribe(address, cleanModel, apiKey, wav, token).ConfigureAwait(false);
            }
            if (LocalLanguage == null)
                throw new InvalidOperationException("未找到本机语音识别器。请安装 Windows 中文语音包，或在设置中配置云端语音转写（如 qwen3-asr-flash）。");
            return await Dictate(wav, token).ConfigureAwait(false);
        }

        public void Finish()
        {
            lock (gate) { if (finish != null) finish.Set(); }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                if (active != null) active.Cancel();
            }
        }

        private static async Task<string> Dictate(byte[] wav, CancellationToken token)
        {
            try
            {
                using (var input = new MemoryStream(wav, false))
                using (var engine = new SpeechRecognitionEngine(Recognizer()))
                {
                    var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    engine.LoadGrammar(new DictationGrammar());
                    engine.SetInputToWaveStream(input);
                    engine.RecognizeCompleted += (s, e) =>
                    {
                        if (e.Error != null) result.TrySetException(e.Error);
                        else result.TrySetResult(e.Cancelled || e.Result == null ? "" : e.Result.Text);
                    };
                    token.ThrowIfCancellationRequested();
                    engine.RecognizeAsync(RecognizeMode.Single);
                    if (await Task.WhenAny(result.Task, Task.Delay(30000, token)).ConfigureAwait(false) != result.Task)
                    {
                        engine.RecognizeAsyncCancel();
                        token.ThrowIfCancellationRequested();
                        throw new TimeoutException("本机语音识别超时，请重试。");
                    }
                    return await result.Task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (TimeoutException) { throw; }
            catch (Exception)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("本机语音识别失败，请检查 Windows 语音包，或配置语音转写服务。");
            }
        }

        internal static string Transcript(string json)
        {
            try
            {
                var data = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 16 }
                    .Deserialize<System.Collections.Generic.Dictionary<string, object>>(json);
                object text;
                if (data != null && data.TryGetValue("text", out text) && text is string)
                    return (string)text;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            throw new InvalidOperationException("语音服务没有返回有效的 text 字段，请检查服务地址和模型。");
        }

        internal static string TranscriptFromChat(string json)
        {
            try
            {
                var data = new JavaScriptSerializer { MaxJsonLength = 256 * 1024, RecursionLimit = 20 }
                    .DeserializeObject(json) as System.Collections.Generic.Dictionary<string, object>;
                object choicesObj;
                if (data != null && data.TryGetValue("choices", out choicesObj) && choicesObj is object[])
                {
                    var choices = (object[])choicesObj;
                    if (choices.Length > 0 && choices[0] is System.Collections.Generic.Dictionary<string, object>)
                    {
                        var first = (System.Collections.Generic.Dictionary<string, object>)choices[0];
                        object msgObj;
                        if (first.TryGetValue("message", out msgObj) && msgObj is System.Collections.Generic.Dictionary<string, object>)
                        {
                            var msg = (System.Collections.Generic.Dictionary<string, object>)msgObj;
                            object content;
                            if (msg.TryGetValue("content", out content) && content is string)
                                return ((string)content).Trim();
                            if (content is object[])
                            {
                                var sb = new StringBuilder();
                                foreach (var part in (object[])content)
                                {
                                    var pmap = part as System.Collections.Generic.Dictionary<string, object>;
                                    object t;
                                    if (pmap != null && pmap.TryGetValue("text", out t) && t is string) sb.Append((string)t);
                                }
                                return sb.ToString().Trim();
                            }
                        }
                    }
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            throw new InvalidOperationException("语音识别接口没有返回有效的文本结果，请检查语音模型配置。");
        }

        internal static async Task<string> TranscribeChatAudioAsync(Uri address, string model, string key, byte[] wav, CancellationToken token)
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = !address.IsLoopback };
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 24 };
            var payload = new System.Collections.Generic.Dictionary<string, object> {
                { "model", model },
                { "stream", false },
                { "messages", new object[] {
                    new {
                        role = "user",
                        content = new object[] {
                            new {
                                type = "input_audio",
                                input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(wav) }
                            }
                        }
                    }
                } },
                { "asr_options", new { language = "zh", enable_itn = true } }
            };
            using (var client = new HttpClient(handler))
            using (var request = new HttpRequestMessage(HttpMethod.Post, address))
            {
                client.Timeout = TimeSpan.FromSeconds(45);
                client.MaxResponseContentBufferSize = 256 * 1024;
                request.Headers.ExpectContinue = false;
                if (key.Length != 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                request.Content = new StringContent(serializer.Serialize(payload), Encoding.UTF8, "application/json");
                try
                {
                    using (var response = await client.SendAsync(request, token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException("百炼语音转写失败（HTTP " + (int)response.StatusCode + "），请检查服务地址、模型 ID（如 qwen3-asr-flash）和密钥。");
                        return TranscriptFromChat(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    }
                }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("语音服务响应超时，请重试。");
                }
                catch (HttpRequestException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("无法连接语音转写服务，请检查网络和服务地址。");
                }
            }
        }

        private static async Task<string> Transcribe(Uri address, string model, string key, byte[] wav, CancellationToken token)
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = !address.IsLoopback };
            using (var client = new HttpClient(handler))
            using (var form = new MultipartFormDataContent())
            {
                client.Timeout = TimeSpan.FromSeconds(60);
                client.MaxResponseContentBufferSize = 65536;
                client.DefaultRequestHeaders.ExpectContinue = false;
                if (key.Length != 0) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                form.Add(new StringContent(model), "model");
                var file = new ByteArrayContent(wav);
                file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(file, "file", "voice.wav");
                try
                {
                    using (var response = await client.PostAsync(address, form, token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException("语音转写失败（HTTP " + (int)response.StatusCode + "），请检查服务地址、模型和密钥。");
                        return Transcript(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    }
                }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("语音服务响应超时，请重试。");
                }
                catch (HttpRequestException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("无法连接语音转写服务，请检查网络和服务地址。");
                }
            }
        }

        private const int Rate = 16000;
        private const int BytesPerSecond = Rate * 2;
        private const int Capacity = 30 * BytesPerSecond;
        private const int HeaderLength = 44;

        internal static void WriteHeader(Stream output, int bytes)
        {
            using (var writer = new BinaryWriter(output, Encoding.ASCII, true))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(bytes + 36);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((short)1); // linear PCM
                writer.Write((short)1);
                writer.Write(Rate);
                writer.Write(BytesPerSecond);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(bytes);
            }
        }

        private static void Check(uint status)
        {
            if (status != 0)
                throw new InvalidOperationException("录音失败，请检查默认麦克风和 Windows 麦克风隐私权限（" + status + "）。");
        }

        internal static byte[] Record(WaitHandle stop, CancellationToken token, int maximumMs=30000)
        {
            // A single fixed buffer caps recording even when the calling thread is busy.
            token.ThrowIfCancellationRequested();
            var format = new WaveFormat { Format = 1, Channels = 1, Samples = Rate,
                Bytes = BytesPerSecond, Align = 2, Bits = 16 };
            int size = Marshal.SizeOf(typeof(WaveHeader));
            IntPtr device;
            Check(waveInOpen(out device, UInt32.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0));
            IntPtr block = IntPtr.Zero;
            bool prepared = false;
            try
            {
                block = Marshal.AllocHGlobal(size + Capacity);
                IntPtr data = IntPtr.Add(block, size);
                Marshal.StructureToPtr(new WaveHeader { Data = data, Length = Capacity }, block, false);
                Check(waveInPrepareHeader(device, block, size));
                prepared = true;
                Check(waveInAddBuffer(device, block, size));
                token.ThrowIfCancellationRequested();
                Check(waveInStart(device));
                WaitHandle.WaitAny(new[] { token.WaitHandle, stop }, maximumMs);
                token.ThrowIfCancellationRequested();
                Check(waveInStop(device));
                Check(waveInReset(device));
                int bytes = ((WaveHeader)Marshal.PtrToStructure(block, typeof(WaveHeader))).Recorded;
                if (bytes < BytesPerSecond / 4 || bytes > Capacity || (bytes & 1) != 0)
                    throw new InvalidOperationException("录音时间太短，请按下麦克风后说出指令，再按一次结束。");
                var wav = new byte[HeaderLength + bytes];
                using (var output = new MemoryStream(wav)) WriteHeader(output, bytes);
                Marshal.Copy(data, wav, HeaderLength, bytes);
                return wav;
            }
            finally
            {
                // Never release memory while a device driver may still own it.
                waveInReset(device);
                bool released = !prepared || waveInUnprepareHeader(device, block, size) == 0;
                if (waveInClose(device) == 0 || released) Marshal.FreeHGlobal(block);
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WaveFormat
        {
            public ushort Format, Channels;
            public uint Samples, Bytes;
            public ushort Align, Bits, Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            public IntPtr Data;
            public int Length, Recorded;
            public IntPtr User;
            public uint Flags, Loops;
            public IntPtr Next, Reserved;
        }

        [DllImport("winmm.dll")] private static extern uint waveInOpen(out IntPtr device, uint id, ref WaveFormat format, IntPtr callback, IntPtr state, uint flags);
        [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern uint waveInStart(IntPtr device);
        [DllImport("winmm.dll")] private static extern uint waveInStop(IntPtr device);
        [DllImport("winmm.dll")] private static extern uint waveInReset(IntPtr device);
        [DllImport("winmm.dll")] private static extern uint waveInClose(IntPtr device);
    }
}
