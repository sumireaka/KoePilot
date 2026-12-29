using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace KoePilot.Windows
{
    internal static class SimpleSettingsTests
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new Exception("Simple settings: " + reason);
        }

        internal static void Run()
        {
            string folder = Path.Combine(Path.GetTempPath(), "KoePilot-Key-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "windows.dat");
            try
            {
                using (var panel = new PanelController(path))
                {
                    var w = panel.View;
                    Action<string> click = id => ((Button)w.FindName(id)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Func<string, bool> visible = id => ((FrameworkElement)w.FindName(id)).Visibility == Visibility.Visible;
                    Func<string, ComboBox> picker = id => (ComboBox)w.FindName(id);
                    panel.LiveFactory = p => { throw new Exception("Unexpected call"); };
                    panel.ConfirmDialog = (title, body) => { throw new Exception("Unexpected prompt"); };
                    click("Configure");
                    var key = w.FindName("QuickKey") as PasswordBox;
                    Check(key != null && visible("SimpleSettings") && !visible("DetailedSettings") &&
                        !visible("AdvancedModels"), "open on the single key field");
                    click("Advanced");
                    picker("LiveChoice").Text = "custom-before-key";
                    click("MoreSettings");
                    Check(visible("SimpleSettings") && visible("SettingsError") &&
                        picker("LiveChoice").Text == "custom-before-key", "do not silently drop unconfigured model edits");
                    click("Back");
                    click("Configure");
                    click("Save");
                    Check(!File.Exists(path) && visible("SettingsError"), "blank key must not create a profile");
                    key.Password = "bad key";
                    click("Save");
                    Check(!File.Exists(path) && !((TextBlock)w.FindName("SettingsError")).Text.Contains("bad key"), "invalid key");
                    key.Password = "  synthetic-one  ";
                    click("Save");
                    var saved = Preferences.Read(path);
                    Check(saved.Key == "synthetic-one" && saved.LiveKey == saved.Key && saved.Ready() && saved.LiveReady() &&
                        saved.Url == QwenQuickStart.VisionUrl && saved.LiveUrl == QwenQuickStart.LiveUrl &&
                        saved.Model == QwenQuickStart.VisionModel && saved.LiveModel == QwenQuickStart.LiveModel &&
                        !saved.LiveScreen && saved.SpeakReplies && !saved.DualEnabled && saved.LiveMaxMinutes == 5 &&
                        !saved.GroundingReady() && saved.VoiceUrl == "", "one key configures safe defaults");
                    Check(key.Password == "" && !visible("SettingsRoot"), "save clears the key field");

                    click("Configure");
                    Check(key.Password == "" && !visible("AdvancedModels"), "never prefill stored keys");
                    key.Password = "   ";
                    click("Save");
                    Check(visible("SettingsError") && visible("SettingsRoot"), "whitespace is not a new key");
                    key.Clear();
                    click("Advanced");
                    Check(visible("AdvancedModels") && picker("VisionChoice").Items.Count >= 2 &&
                        picker("LiveChoice").Items.Count >= 2, "independent model pickers");
                    picker("VisionChoice").SelectedItem = "qwen3.5-flash";
                    picker("LiveChoice").SelectedItem = "qwen3.5-omni-flash-realtime";
                    picker("DirectorChoice").Text = "custom-planner";
                    picker("GroundingChoice").Text = "custom-grounding";
                    picker("VoiceChoice").Text = "qwen3-asr-flash";
                    click("Advanced");
                    click("Save");
                    saved = Preferences.Read(path);
                    Check(saved.Model == "qwen3.5-flash" && saved.LiveModel == "qwen3.5-omni-flash-realtime" &&
                        saved.DualEnabled && saved.DirectorModel == "custom-planner" && saved.GroundingModel == "custom-grounding" &&
                        saved.VoiceModel == "qwen3-asr-flash" && saved.VoiceKey == saved.Key && saved.DirectorKey == saved.Key &&
                        saved.GroundingKey == saved.Key, "independent optional model settings persist on collapse");
                    click("Configure");
                    click("Advanced");
                    picker("VisionChoice").Text = "";
                    click("Save");
                    Check(visible("SettingsError") && Preferences.Read(path).Model == saved.Model, "reject missing model");
                    click("Back");
                    click("Configure");
                    key.Password = "synthetic-two";
                    click("Advanced");
                    click("MoreSettings");
                    Check(visible("DetailedSettings") && ((PasswordBox)w.FindName("LiveKey")).Password == "synthetic-two" &&
                        ((TextBox)w.FindName("Model")).Text == saved.Model, "carry pending edits to detailed settings");
                    ((TextBox)w.FindName("LiveModel")).Text = "custom-live";
                    ((CheckBox)w.FindName("SpeakReplies")).IsChecked = false;
                    ((TextBox)w.FindName("LiveMaxMinutes")).Text = "17";
                    ((TextBox)w.FindName("GroundingUrl")).Text = "https://other.example.org/v1";
                    ((PasswordBox)w.FindName("GroundingKey")).Password = "other-credential";
                    click("ReturnToSimple");
                    Check(visible("SimpleSettings") && picker("LiveChoice").Text == "custom-live", "round trip to simple");
                    click("Save");
                    click("Configure");
                    key.Password = "synthetic-three";
                    click("Save");
                    saved = Preferences.Read(path);
                    Check(saved.Key == "synthetic-three" && saved.LiveKey == saved.Key && saved.DirectorKey == saved.Key &&
                        saved.GroundingKey == "other-credential" && !saved.SpeakReplies && saved.LiveMaxMinutes == 17 &&
                        saved.LiveModel == "custom-live" && saved.Model == "qwen3.5-flash", "rotate shared credentials without resetting choices");
                    click("Configure");
                    key.Password = "do-not-save";
                    click("CloseSettings");
                    Check(key.Password == "" && Preferences.Read(path).Key == saved.Key, "cancel discards draft");
                    click("Configure");
                    click("Advanced");
                    click("MoreSettings");
                    ((TextBox)w.FindName("Url")).Text = "https://other.example.org/v1";
                    ((PasswordBox)w.FindName("Key")).Password = "custom-key";
                    click("Save");
                    click("Configure");
                    key.Password = "never-forward";
                    click("Save");
                    Check(Preferences.Read(path).Key == "custom-key" && Preferences.Read(path).LiveKey == saved.LiveKey,
                        "shared key cannot cross providers");
                    click("Back");
                }
                var existing = QwenQuickStart.Create("synthetic-key", true);
                existing.LiveScreen = true;
                existing.LiveMaxMinutes = 2;
                existing.DirectorUrl = existing.Url;
                existing.DirectorModel = "second";
                existing.DirectorKey = "separate-key";
                existing.DualEnabled = true;
                existing.OtherProfiles.Add(new ModelProfile { Name = "second-profile" });
                QwenQuickStart.ApplyKey(existing, "rotation", true);
                Check(existing.LiveScreen && existing.IndependentAsr && existing.LiveMaxMinutes == 2 &&
                    existing.DirectorKey == "separate-key" && existing.OtherProfiles.Count == 1,
                    "rotation preserves independent credentials, consent choices, budget and profiles");
                existing.LiveUrl = "https://dashscope.aliyuncs.com.other.example.org";
                Check(!QwenQuickStart.CanShare(existing), "requires the official host");
                Console.WriteLine("Simple settings: one key, separate models, profile preservation, cancel and provider isolation passed.");
            }
            finally { Directory.Delete(folder, true); }
        }
    }
}
