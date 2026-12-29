using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;

[assembly: AssemblyTitle("KoePilot for Windows")]
[assembly: AssemblyProduct("KoePilot")]
[assembly: AssemblyDescription("Windows 桌面实时语音与视觉自主助手")]
[assembly: AssemblyVersion("0.6.5.0")]
[assembly: AssemblyFileVersion("0.6.5.6")]
[assembly: AssemblyInformationalVersion(KoePilot.Windows.Program.Release)]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace KoePilot.Windows
{
    internal static class Program
    {
        internal const string Release = "0.6.5-rc.6";
        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int dwProcessId);

        internal static string BuildStatusJson(string settingsPath = null, string memoryPath = null)
        {
            Preferences prefs;
            bool decrypted = true;
            try { prefs = Preferences.Read(settingsPath ?? Preferences.StorePath); }
            catch (Exception) { prefs = new Preferences(); decrypted = false; }

            var mem = new LongTermMemoryStore(memoryPath ?? LongTermMemoryStore.StorePath);
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            bool webView2Sdk = File.Exists(Path.Combine(baseDir, "Microsoft.Web.WebView2.Core.dll")) &&
                File.Exists(Path.Combine(baseDir, "WebView2Loader.dll"));

            var status = new {
                version = Release,
                voiceprintEnrolled = File.Exists(Voiceprint.PathFor(settingsPath ?? Preferences.StorePath)),
                build = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Program).Assembly.Location).FileVersion,
                platform = "windows-x64",
                originalCore = CoreReview.Included,
                settingsReadable = decrypted,
                activeProfile = prefs.EffectiveProfileName(),
                profileCount = prefs.AllProfileNames().Count,
                visionConfigured = prefs.Ready(),
                visionHost = SafeHost(prefs.Url),
                visionModel = prefs.Model,
                visionKeySet = prefs.Key.Length > 0,
                groundingConfigured = prefs.GroundingReady(),
                groundingModel = prefs.GroundingModel,
                dualBrainEnabled = prefs.DualEnabled,
                directorHost = SafeHost(prefs.DirectorUrl),
                directorModel = prefs.DirectorModel,
                liveConfigured = prefs.LiveReady(),
                liveProvider = prefs.LiveOpenAI ? "openai_webrtc" :
                    (RealtimeProtocol.UsesDashScopeWebSocket(prefs.LiveUrl, false) ? "dashscope_ws" : "dashscope_webrtc"),
                liveModel = prefs.LiveModel,
                liveAsrModel = StreamingAsr.ModelFor(prefs),
                independentAsr = StreamingAsr.Enabled(prefs),
                liveSilenceMs = prefs.LiveSilenceMs,
                liveKeySet = prefs.LiveKey.Length > 0,
                liveScreenConsent = prefs.LiveScreen,
                localSpeechLanguage = Voice.LocalLanguage ?? "",
                httpAsrConfigured = prefs.VoiceUrl.Length > 0,
                webView2SdkPresent = webView2Sdk,
                longTermMemoryEnabled = prefs.LongTermMemoryEnabled,
                longTermMemoryCount = mem.Items.Count
            };
            return new JavaScriptSerializer().Serialize(status);
        }

        static string SafeHost(string raw)
        {
            Uri uri;
            if (!String.IsNullOrWhiteSpace(raw) && Uri.TryCreate(raw.Trim(), UriKind.Absolute, out uri))
                return uri.GetLeftPart(UriPartial.Authority);
            return "";
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (args != null && args.Length == 1 && args[0] == "--status")
            {
                AttachConsole(-1);
                Console.WriteLine(BuildStatusJson());
                return 0;
            }

            System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.SystemDefault;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            bool first;
            using (var single = new Mutex(true, @"Local\KoePilot.Windows.Panel", out first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KoePilot.Windows.Show"))
            {
                if (!first) { show.Set(); return 0; }
                try
                {
                    using (var panel = new PanelController())
                    {
                        app.MainWindow = panel.View;
                        panel.Start();
                        if(args!=null && args.Length==1 && args[0]=="--enroll") panel.Configure("LiveTab");
                        var registration = ThreadPool.RegisterWaitForSingleObject(show, delegate {
                            app.Dispatcher.BeginInvoke((Action)panel.ShowPanel);
                        }, null, Timeout.Infinite, false);
                        try { return app.Run(); }
                        finally { registration.Unregister(null); }
                    }
                }
                catch (Exception error)
                {
                    MessageBox.Show("KoePilot 无法继续运行，请重启应用。\n" + error.GetType().Name,
                        "KoePilot", MessageBoxButton.OK, MessageBoxImage.Error);
                    return 1;
                }
            }
        }
    }
}
