using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace KoePilot.Windows
{
    internal sealed partial class PanelController
    {
        const string DisabledModel = "不启用";
        Preferences simpleDraft;

        void BindSimpleSettings()
        {
            var key = Secret("QuickKey");
            key.PasswordChanged += delegate {
                Visible("KeyPlaceholder", key.Password.Length == 0);
                Visible("SettingsError", false);
            };
            key.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Enter) { e.Handled = true; Save(); }
            };
            Btn("Advanced").Click += delegate {
                ExpandModels(Get<StackPanel>("AdvancedModels").Visibility != Visibility.Visible);
            };
            Btn("MoreSettings").Click += delegate {
                try { ShowServiceSettings(ReadSimpleSettings(false), "LiveTab"); }
                catch (ArgumentException ex) { SettingsProblem(ex.Message); }
            };
            Btn("ReturnToSimple").Click += delegate {
                try {
                    var draft = ReadServiceSettings();
                    draft.Validate();
                    ShowSimpleSettings(draft, true);
                }
                catch (ArgumentException ex) { SettingsProblem(ex.Message); }
            };
        }

        void SettingsProblem(string message)
        {
            Label("SettingsError").Foreground = new SolidColorBrush(Color.FromRgb(176, 42, 49));
            Label("SettingsError").Text = message;
            Visible("SettingsError", true);
        }

        void SetSettingsPage(bool simple)
        {
            CancelOwnerSetup();
            ClearSettingSecrets();
            Visible("SettingsError", false);
            Visible("SimpleSettings", simple);
            Visible("DetailedSettings", !simple);
            Visible("Advanced", simple);
            Visible("ReturnToSimple", !simple);
            Get<ScrollViewer>("Scroll").ScrollToTop();
        }

        void ExpandModels(bool expanded)
        {
            Visible("AdvancedModels", expanded);
            Label("AdvancedTitle").Text = expanded ? "收起高级设置" : "高级设置";
            Get<System.Windows.Shapes.Path>("AdvancedArrow").RenderTransform = new RotateTransform(expanded ? 180 : 0);
        }

        void ModelChoices(string id, string selected, bool optional, params string[] suggestions)
        {
            var combo = Get<ComboBox>(id);
            var items = new List<string>();
            if (optional) items.Add(DisabledModel);
            foreach (string name in suggestions)
                if (!String.IsNullOrEmpty(name) && !items.Contains(name)) items.Add(name);
            if (optional && selected.Length == 0) selected = DisabledModel;
            if (selected.Length > 0 && !items.Contains(selected)) items.Add(selected);
            combo.ItemsSource = items;
            combo.Text = selected;
        }

        void ShowSimpleSettings(Preferences source, bool expanded)
        {
            SetSettingsPage(true);
            simpleDraft = source;
            bool shared = QwenQuickStart.CanShare(source);
            bool stored = source.Key.Length != 0 && source.LiveKey.Length != 0;
            var key = Secret("QuickKey");
            key.IsEnabled = shared;
            Label("ProviderLabel").Text = shared ? "阿里云百炼 · 北京" : "自定义服务";
            Label("KeyPlaceholder").Text = !shared ? "在更多设置中管理各服务的密钥" :
                stored ? "已保存，留空保持不变" : "粘贴百炼 API Key";
            Label("KeyHint").Text = !shared ? "现有服务与密钥保持独立，可在高级设置中更换模型。" :
                stored && source.Key != source.LiveKey ? "输入新密钥后，视觉和实时语音将改用同一个 Key。" :
                "视觉和实时语音共用此密钥，由 Windows 在本机加密保存。";
            Visible("KeyPlaceholder", true);

            string[] vision = { QwenQuickStart.VisionModel, "qwen3.5-flash", "qwen3-vl-plus" };
            ModelChoices("VisionChoice", source.Ready() || !shared ? source.Model : QwenQuickStart.VisionModel, false, vision);
            ModelChoices("LiveChoice", source.LiveReady() || !shared ? source.LiveModel : QwenQuickStart.LiveModel, false,
                source.LiveOpenAI ? new[] { "gpt-realtime" } :
                new[] { QwenQuickStart.LiveModel, "qwen3.5-omni-flash-realtime", "qwen3-omni-flash-realtime" });
            ModelChoices("DirectorChoice", source.DualEnabled ? source.DirectorModel : "", true,
                shared ? new[] { QwenQuickStart.VisionModel, "qwen3.5-plus", "qwen3.7-plus", "qwen4-max", "qwen3.5-flash", "qwen3-vl-plus" } : vision);
            ModelChoices("GroundingChoice", source.GroundingModel, true, vision);
            ModelChoices("VoiceChoice", source.VoiceModel, true, "qwen3-asr-flash");
            ExpandModels(expanded);
            if (View.IsVisible) View.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)delegate {
                if (stage != Stage.Settings || simpleDraft == null) return;
                if (key.IsEnabled) key.Focus(); else Btn("Advanced").Focus();
            });
        }

        string ModelChoice(string id)
        {
            string value = Get<ComboBox>(id).Text.Trim();
            return value == DisabledModel ? "" : value;
        }

        // Optional roles keep their own credentials. New ones can reuse only a Beijing key.
        static void OptionalService(Preferences p, bool saving, ref string url, ref string key)
        {
            if (url.Length != 0) return;
            if (!QwenQuickStart.Beijing(p.Url) || p.Key.Length == 0)
            {
                if (!saving) return;
                throw new ArgumentException("请在更多设置中填写这项服务的地址和密钥。");
            }
            url = p.Url;
            key = p.Key;
        }

        Preferences ReadSimpleSettings(bool saving)
        {
            var p = simpleDraft.Clone();
            string key = Secret("QuickKey").Password;
            string vision = ModelChoice("VisionChoice"), live = ModelChoice("LiveChoice");
            string director = ModelChoice("DirectorChoice");
            string grounding = ModelChoice("GroundingChoice"), voice = ModelChoice("VoiceChoice");
            if (key.Length > 0) QwenQuickStart.ApplyKey(p, key, OwnerExists());
            else if (!p.Ready() && !p.LiveReady())
            {
                if (saving || vision != QwenQuickStart.VisionModel || live != QwenQuickStart.LiveModel ||
                    director.Length + grounding.Length + voice.Length > 0)
                    throw new ArgumentException("请先填写百炼 API Key，已选模型会保留。");
                return p;
            }
            if (p.Ready()) p.Model = vision;
            else if (vision.Length > 0 && vision != QwenQuickStart.VisionModel)
                throw new ArgumentException("请先配置视觉服务或填写百炼 API Key。");
            if (p.LiveReady()) p.LiveModel = live;
            else if (live.Length > 0 && live != QwenQuickStart.LiveModel)
                throw new ArgumentException("请先配置实时语音服务或填写百炼 API Key。");
            p.DualEnabled = director.Length != 0;
            if (p.DualEnabled)
            {
                OptionalService(p, saving, ref p.DirectorUrl, ref p.DirectorKey);
                p.DirectorModel = director;
            }
            p.GroundingModel = grounding;
            if (p.GroundingModel.Length == 0) p.GroundingUrl = p.GroundingKey = "";
            else OptionalService(p, saving, ref p.GroundingUrl, ref p.GroundingKey);
            p.VoiceModel = voice;
            if (p.VoiceModel.Length == 0) p.VoiceUrl = p.VoiceKey = "";
            else OptionalService(p, saving, ref p.VoiceUrl, ref p.VoiceKey);
            return p;
        }
    }
}
