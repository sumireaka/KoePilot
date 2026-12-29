using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Universal model-agnostic coordinate space (ported from macOS v0.6.1/v0.6.2).
    // Default is Norm1000; never auto-reset by URL/model name edits.
    internal enum CoordinateSpace
    {
        Norm1000 = 0,
        ImagePixels = 1
    }

    internal sealed class ModelProfile
    {
        public string Name = "";
        public string Url = "", Model = "", Key = "";
        public CoordinateSpace CoordinateSpace = CoordinateSpace.Norm1000;
        public string VoiceUrl = "", VoiceModel = "", VoiceKey = "";
        public string GroundingUrl = "", GroundingModel = "", GroundingKey = "";
        public CoordinateSpace GroundingCoordinateSpace = CoordinateSpace.Norm1000;
        public string DirectorUrl = "", DirectorModel = "", DirectorKey = "";
        public ThinkingLevel DirectorThinking = ThinkingLevel.Medium;
        public string LiveUrl = "", LiveModel = "", LiveKey = "", LiveVoice = "";
        public bool IndependentAsr = true;
        public int LiveSilenceMs = StreamingAsr.DefaultSilenceMs;
        public bool DualEnabled, LiveOpenAI, LiveScreen, SpeakReplies;

        public void Normalize()
        {
            LiveSilenceMs = StreamingAsr.Silence(LiveSilenceMs);
            if (!Enum.IsDefined(typeof(CoordinateSpace), CoordinateSpace)) CoordinateSpace = CoordinateSpace.Norm1000;
            if (!Enum.IsDefined(typeof(CoordinateSpace), GroundingCoordinateSpace)) GroundingCoordinateSpace = CoordinateSpace.Norm1000;
            if (!Enum.IsDefined(typeof(ThinkingLevel), DirectorThinking)) DirectorThinking = ThinkingLevel.Medium;
            Name = (Name ?? "").Trim();
            Url = (Url ?? "").Trim();
            Model = (Model ?? "").Trim();
            Key = (Key ?? "").Trim();
            VoiceUrl = (VoiceUrl ?? "").Trim();
            VoiceModel = (VoiceModel ?? "").Trim();
            VoiceKey = (VoiceKey ?? "").Trim();
            GroundingUrl = (GroundingUrl ?? "").Trim();
            GroundingModel = (GroundingModel ?? "").Trim();
            GroundingKey = (GroundingKey ?? "").Trim();
            DirectorUrl = (DirectorUrl ?? "").Trim();
            DirectorModel = (DirectorModel ?? "").Trim();
            DirectorKey = (DirectorKey ?? "").Trim();
            LiveUrl = (LiveUrl ?? "").Trim();
            LiveModel = (LiveModel ?? "").Trim();
            LiveKey = (LiveKey ?? "").Trim();
            LiveVoice = (LiveVoice ?? "").Trim();
        }

        public static ModelProfile FromPreferences(Preferences p)
        {
            return new ModelProfile {
                Name = p.EffectiveProfileName(),
                Url = p.Url, Model = p.Model, Key = p.Key, CoordinateSpace = p.CoordinateSpace,
                VoiceUrl = p.VoiceUrl, VoiceModel = p.VoiceModel, VoiceKey = p.VoiceKey,
                GroundingUrl = p.GroundingUrl, GroundingModel = p.GroundingModel, GroundingKey = p.GroundingKey,
                GroundingCoordinateSpace = p.GroundingCoordinateSpace,
                DirectorUrl = p.DirectorUrl, DirectorModel = p.DirectorModel, DirectorKey = p.DirectorKey,
                DirectorThinking = p.DirectorThinking,
                LiveUrl = p.LiveUrl, LiveModel = p.LiveModel, LiveKey = p.LiveKey, LiveVoice = p.LiveVoice,
                DualEnabled = p.DualEnabled, LiveOpenAI = p.LiveOpenAI, LiveScreen = p.LiveScreen,
                IndependentAsr = p.IndependentAsr, LiveSilenceMs = p.LiveSilenceMs,
                SpeakReplies = p.SpeakReplies
            };
        }

        public void ApplyTo(Preferences p)
        {
            Normalize();
            p.ProfileName = Name;
            p.Url = Url; p.Model = Model; p.Key = Key; p.CoordinateSpace = CoordinateSpace;
            p.VoiceUrl = VoiceUrl; p.VoiceModel = VoiceModel; p.VoiceKey = VoiceKey;
            p.GroundingUrl = GroundingUrl; p.GroundingModel = GroundingModel; p.GroundingKey = GroundingKey;
            p.GroundingCoordinateSpace = GroundingCoordinateSpace;
            p.DirectorUrl = DirectorUrl; p.DirectorModel = DirectorModel; p.DirectorKey = DirectorKey;
            p.DirectorThinking = DirectorThinking;
            p.LiveUrl = LiveUrl; p.LiveModel = LiveModel; p.LiveKey = LiveKey; p.LiveVoice = LiveVoice;
            p.DualEnabled = DualEnabled; p.LiveOpenAI = LiveOpenAI; p.LiveScreen = LiveScreen;
            p.IndependentAsr = IndependentAsr; p.LiveSilenceMs = LiveSilenceMs;
            p.SpeakReplies = SpeakReplies;
        }
    }

    internal sealed class Preferences
    {
        public string ProfileName = "";
        public string Url = "", Model = "", Key = "";
        public CoordinateSpace CoordinateSpace = CoordinateSpace.Norm1000;
        public string VoiceUrl = "", VoiceModel = "", VoiceKey = "";
        public string GroundingUrl = "", GroundingModel = "", GroundingKey = "";
        public CoordinateSpace GroundingCoordinateSpace = CoordinateSpace.Norm1000;
        public string DirectorUrl = "", DirectorModel = "", DirectorKey = "";
        public ThinkingLevel DirectorThinking = ThinkingLevel.Medium;
        public string LiveUrl = "", LiveModel = "", LiveKey = "", LiveVoice = "";
        public bool IndependentAsr = true;
        public int LiveSilenceMs = StreamingAsr.DefaultSilenceMs;
        public bool DualEnabled, LiveOpenAI;
        public bool LiveScreen = false;
        // Global display-only teaching mode. It never expands action authority.
        public bool GuideMode;
        // 0 = standard voiceprint thresholds, 1 = relaxed (fewer false rejects).
        public int VoiceprintSensitivity;
        public ActionSpeed ActionSpeed = ActionSpeed.Balanced;
        // Playback is a global user preference. An existing voice name never opts in.
        public bool SpeakReplies = false;
        public bool LongTermMemoryEnabled = true;
        // SayHand v0.2.0 concurrent small-target zoomed second-look verification.
        public bool SecondLookEnabled = true;
        // User-authored supplementary instructions. They are appended below the
        // fixed safety rules for vision planners and the live model; they can
        // never expand permissions or replace the built-in rules.
        public string CustomInstructions = "";
        // Estimated Chat Completions cost in CNY per one million tokens. Zero
        // means "do not estimate"; budgets only enforce when prices are set.
        // These three settings are global and stay with the installation when
        // the user switches model profiles.
        public double CostInputPerMillion, CostOutputPerMillion, CostDailyLimit, CostTotalLimit;
        // Live call budget is an estimate separate from Chat Completions.
        public double LiveEstimatedPerMinute, LiveBudgetPerSession, LiveMaxMinutes;
        public int SchemaVersion = 3;
        // Legacy host-only approvals do not authorize a new sharing scope.
        public string LiveConsentHost = "";
        public string LiveConsentScope = "";
        public List<ModelProfile> OtherProfiles = new List<ModelProfile>();

        public bool Ready() { return (Url ?? "").Length > 0 && (Model ?? "").Length > 0; }
        public bool EffectiveSecondLook() { return SecondLookEnabled && Ready(); }
        public bool GroundingReady() { return (GroundingUrl ?? "").Length > 0 && (GroundingModel ?? "").Length > 0; }
        public bool LiveReady() { return (LiveUrl ?? "").Length > 0 && (LiveModel ?? "").Length > 0; }

        // Include the actual destination, transport, model and data being shared.
        // Never store keys in the consent scope.
        public string ConsentScopeFor(Uri endpoint, bool useWs)
        {
            return String.Join("\n", new[] { "v1", endpoint.AbsoluteUri,
                LiveOpenAI ? "openai" : (useWs ? "dashscope-ws" : "dashscope-webrtc"),
                LiveModel ?? "", LiveScreen ? "screen" : "audio-only",
                StreamingAsr.Enabled(this) ? StreamingAsr.ModelFor(this) : "no-independent-asr" });
        }

        public bool SameLiveConsentConfiguration(Preferences other)
        {
            return other != null && LiveOpenAI == other.LiveOpenAI && LiveScreen == other.LiveScreen &&
                IndependentAsr == other.IndependentAsr &&
                String.Equals(LiveUrl, other.LiveUrl, StringComparison.Ordinal) &&
                String.Equals(LiveModel, other.LiveModel, StringComparison.Ordinal) &&
                String.Equals(LiveKey, other.LiveKey, StringComparison.Ordinal);
        }

        public string EffectiveProfileName()
        {
            string n = (ProfileName ?? "").Trim();
            if (n.Length > 0) return n;
            return LiveReady() ? "实时语音方案" : "默认方案";
        }

        public void Normalize()
        {
            LiveSilenceMs = StreamingAsr.Silence(LiveSilenceMs);
            ProfileName = (ProfileName ?? "").Trim();
            Url = (Url ?? "").Trim(); Model = (Model ?? "").Trim(); Key = (Key ?? "").Trim();
            VoiceUrl = (VoiceUrl ?? "").Trim(); VoiceModel = (VoiceModel ?? "").Trim(); VoiceKey = (VoiceKey ?? "").Trim();
            GroundingUrl = (GroundingUrl ?? "").Trim(); GroundingModel = (GroundingModel ?? "").Trim(); GroundingKey = (GroundingKey ?? "").Trim();
            DirectorUrl = (DirectorUrl ?? "").Trim(); DirectorModel = (DirectorModel ?? "").Trim(); DirectorKey = (DirectorKey ?? "").Trim();
            LiveUrl = (LiveUrl ?? "").Trim(); LiveModel = (LiveModel ?? "").Trim(); LiveKey = (LiveKey ?? "").Trim(); LiveVoice = (LiveVoice ?? "").Trim();
            LiveConsentHost = (LiveConsentHost ?? "").Trim();
            LiveConsentScope = LiveConsentScope ?? "";
            CustomInstructions = (CustomInstructions ?? "").Trim();
            if (VoiceprintSensitivity < 0 || VoiceprintSensitivity > 1) VoiceprintSensitivity = 0;
            if (!Enum.IsDefined(typeof(ActionSpeed), ActionSpeed)) ActionSpeed = ActionSpeed.Balanced;
            if (!Enum.IsDefined(typeof(CoordinateSpace), CoordinateSpace)) CoordinateSpace = CoordinateSpace.Norm1000;
            if (!Enum.IsDefined(typeof(CoordinateSpace), GroundingCoordinateSpace)) GroundingCoordinateSpace = CoordinateSpace.Norm1000;
            if (!Enum.IsDefined(typeof(ThinkingLevel), DirectorThinking)) DirectorThinking = ThinkingLevel.Medium;
            if (OtherProfiles == null) OtherProfiles = new List<ModelProfile>();
            foreach (var p in OtherProfiles) if (p != null) p.Normalize();
            OtherProfiles.RemoveAll(p => p == null || String.IsNullOrEmpty(p.Name));
        }

        internal static readonly string StorePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoePilot", "windows.dat");

        public List<string> AllProfileNames()
        {
            Normalize();
            var list = new List<string> { EffectiveProfileName() };
            foreach (var p in OtherProfiles)
                if (!list.Contains(p.Name, StringComparer.OrdinalIgnoreCase)) list.Add(p.Name);
            return list;
        }

        public Preferences SwitchProfile(string targetName)
        {
            Normalize();
            int idx = OtherProfiles.FindIndex(p => String.Equals(p.Name, targetName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new ArgumentException("找不到名为「" + targetName + "」的模型方案。");
            var clone = Clone();
            var target = clone.OtherProfiles[idx];
            clone.OtherProfiles.RemoveAt(idx);
            if (clone.Ready() || clone.LiveReady())
            {
                var currentSnap = ModelProfile.FromPreferences(clone);
                clone.OtherProfiles.RemoveAll(p => String.Equals(p.Name, currentSnap.Name, StringComparison.OrdinalIgnoreCase));
                clone.OtherProfiles.Add(currentSnap);
            }
            target.ApplyTo(clone);
            clone.LiveConsentScope = "";
            clone.Validate();
            return clone;
        }

        public Preferences CreateProfile(bool copyCurrent)
        {
            Normalize();
            var clone = Clone();
            var currentSnap = ModelProfile.FromPreferences(clone);
            if (clone.Ready() || clone.LiveReady())
            {
                clone.OtherProfiles.RemoveAll(p => String.Equals(p.Name, currentSnap.Name, StringComparison.OrdinalIgnoreCase));
                clone.OtherProfiles.Add(currentSnap);
            }
            if (!copyCurrent)
            {
                new ModelProfile().ApplyTo(clone);
            }
            else
            {
                // Screen sharing consent belongs to each profile individually.
                clone.LiveScreen = false;
            }
            string baseName = copyCurrent ? currentSnap.Name + " 副本" : "新方案";
            if (baseName.Length > 34) baseName = baseName.Substring(0, 34);
            string candidate = baseName;
            int n = 1;
            while (clone.OtherProfiles.Any(p => String.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                candidate = baseName + " " + (++n);
            clone.ProfileName = candidate;
            clone.LiveConsentScope = "";
            return clone;
        }

        public Preferences DeleteProfile(string name)
        {
            Normalize();
            var clone = Clone();
            clone.OtherProfiles.RemoveAll(p => String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            return clone;
        }

        public Preferences Clone()
        {
            Normalize();
            var ser = new JavaScriptSerializer();
            return ser.Deserialize<Preferences>(ser.Serialize(this));
        }

        public void Validate()
        {
            Normalize();
            if (ProfileName.Length > 40 || ProfileName.Any(Char.IsControl))
                throw new ArgumentException("方案名称限 40 个字符，不能包含控制字符。");
            if (Url.Length + Model.Length + Key.Length > 0)
            {
                Vision.Endpoint(Url);
                ValidateFields(Model, Key, "视觉");
            }
            if (VoiceUrl.Length + VoiceModel.Length + VoiceKey.Length > 0)
            {
                Voice.Endpoint(VoiceUrl, VoiceModel);
                ValidateFields(VoiceModel, VoiceKey, "转写");
            }
            if (GroundingUrl.Length + GroundingModel.Length + GroundingKey.Length > 0)
            {
                if (GroundingUrl.Length == 0) throw new ArgumentException("请填写高清定位服务地址。");
                Vision.Endpoint(GroundingUrl);
                ValidateFields(GroundingModel, GroundingKey, "高清定位");
            }
            if (DualEnabled && !Ready()) throw new ArgumentException("请先在“视觉与听写”填写快脑视觉模型。");
            if (DualEnabled || DirectorUrl.Length + DirectorModel.Length + DirectorKey.Length > 0)
            {
                if (DirectorUrl.Length == 0) throw new ArgumentException("请填写慢脑服务地址。");
                Vision.Endpoint(DirectorUrl);
                ValidateFields(DirectorModel, DirectorKey, "慢脑");
            }
            if (LiveUrl.Length + LiveModel.Length + LiveKey.Length + LiveVoice.Length > 0)
            {
                ValidateFields(LiveModel, LiveKey, "实时");
                if (LiveUrl.Length == 0) throw new ArgumentException("请填写实时服务地址。");
                var url = RealtimeProtocol.UsesDashScopeWebSocket(LiveUrl, LiveOpenAI)
                    ? RealtimeProtocol.WebSocketEndpoint(LiveUrl, LiveModel)
                    : RealtimeProtocol.Endpoint(LiveUrl, LiveModel, LiveOpenAI);
                if (!url.IsLoopback && LiveKey.Length == 0) throw new ArgumentException("请填写实时服务的 API Key。");
                if (LiveVoice.Length > 80 || LiveVoice.Any(Char.IsControl))
                    throw new ArgumentException("音色名称无效。");
            }
            if (CustomInstructions.Length > 1500)
                throw new ArgumentException("自定义补充指令最多 1500 个字符。");
            foreach (char c in CustomInstructions)
                if (Char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
                    throw new ArgumentException("自定义补充指令不能包含控制字符。");
            ValidateMoney(CostInputPerMillion, "输入单价", 1000000);
            ValidateMoney(CostOutputPerMillion, "输出单价", 1000000);
            ValidateMoney(CostDailyLimit, "每日预算", 1000000000);
            ValidateMoney(CostTotalLimit, "总预算", 1000000000);
            ValidateMoney(LiveEstimatedPerMinute, "实时综合每分钟估算单价", 1000000);
            ValidateMoney(LiveBudgetPerSession, "实时单次估算预算", 1000000000);
            ValidateMoney(LiveMaxMinutes, "实时最长通话分钟数", 1440);
            if (LiveBudgetPerSession > 0 && LiveEstimatedPerMinute <= 0)
                throw new ArgumentException("已设置实时估算预算，请填写综合每分钟估算单价，或只使用最长通话时间限制。");
            if ((CostDailyLimit > 0 || CostTotalLimit > 0) && CostInputPerMillion == 0 && CostOutputPerMillion == 0)
                throw new ArgumentException("已设置费用预算，但输入和输出单价均为 0，无法计算费用。请填写单价（元/百万 tokens），或把预算设为 0 仅记录 tokens。");
        }

        static void ValidateMoney(double value, string name, double max)
        {
            if (Double.IsNaN(value) || Double.IsInfinity(value) || value < 0 || value > max)
                throw new ArgumentException(name + "需为 0 到 " + max.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " 之间的数字。");
        }

        static void ValidateFields(string model, string key, string name)
        {
            if (String.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(Char.IsControl))
                throw new ArgumentException("请填写有效的" + name + "模型 ID。");
            if (key.Length > 4096 || key.Any(c => c < 33 || c > 126))
                throw new ArgumentException(name + "密钥格式有误，请检查空格和换行。");
        }

        public static Preferences Read(string path)
        {
            if (!File.Exists(path)) return new Preferences();
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var data = new JavaScriptSerializer().Deserialize<Preferences>(Encoding.UTF8.GetString(raw));
                if (data == null) return new Preferences();
                // Preserve an existing sharing choice, but require fresh consent.
                // In particular, never turn on screen sharing just by migrating settings.
                if (data.SchemaVersion < 3)
                {
                    data.SchemaVersion = 3;
                    data.LiveConsentHost = "";
                    data.LiveConsentScope = "";
                }
                data.Validate();
                return data;
            }
            finally { Array.Clear(raw, 0, raw.Length); }
        }

        public void Save(string path)
        {
            Validate();
            string scratch = path + "." + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var raw = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(this));
            try
            {
                File.WriteAllBytes(scratch, ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser));
                if (File.Exists(path)) File.Replace(scratch, path, null);
                else File.Move(scratch, path);
            }
            finally
            {
                Array.Clear(raw, 0, raw.Length);
                if (File.Exists(scratch)) File.Delete(scratch);
            }
        }
    }

    internal enum RiskLevel { Low, Medium, High }
    internal enum ReviewDecision { Allow, Confirm, Block }

    internal sealed class RiskReview
    {
        public ReviewDecision Decision;
        public RiskLevel Level;
        public string Reason = "";
    }

    // Structured local risk review aligned with Core/src/lib.rs.
    // All active operations are verified locally; sensitive actions are blocked or require manual execution.
    internal static class Policy
    {
        static readonly string[] LeakedSecrets = {
            "privatekey", "-----begin private key", "access_token=", "apikey=", "api_key=",
            "bearer ", "sk-proj-", "ghp_"
        };

        static readonly string[] DangerousSchemesAndShell = {
            "powershell", "cmd.exe", "javascript:", "file://", "ms-settings:", "data:text/", "shell:"
        };

        static readonly System.Text.RegularExpressions.Regex SafeClearControlLabel =
            new System.Text.RegularExpressions.Regex(
                @"^(?:(?:清空|清除)(?:搜索|输入|文字|内容|关键词|搜索框|输入框)?|clear(?:\s+(?:search|input|text))?)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static readonly System.Text.RegularExpressions.Regex SensitiveControlLabelPattern =
            new System.Text.RegularExpressions.Regex(
                @"密码|密钥|口令|私钥|验证码|助记词|凭据|银行卡|转账|付款|支付|立即购买|去购买|点击购买|确认购买|下单|提交订单|去结算|结账|汇款|充值|" +
                @"永久删除|删除|清空|移除|卸载|格式化|重置系统|恢复出厂|注销账号|注销账户|关机|重启|管理员|授权|允许位置|位置权限|确认发送|立即发送|发布|" +
                @"\b(?:password|passcode|credential|checkout|payment|pay\s*now|buy\s*now|place\s*order|confirm\s*order|transfer\s*funds|delete|erase|uninstall|shutdown|allow\s*location|publish)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static readonly System.Text.RegularExpressions.Regex BenignTaskPhrases =
            new System.Text.RegularExpressions.Regex(
                @"(?:清空|清除|删除|移除|重置)(?:当前)?(?:搜索框|输入框|筛选|筛选条件|旧内容|旧词|原有文字|原有内容|原来的字)|" +
                @"(?:最新|官方|刚刚|近期)?发布的?(?:时间|日期|安排|节目|演出|时间表|消息|通知|公告|文章|视频|攻略|内容|动态|信息)|" +
                @"(?:购买|买票|门票|付款|支付)(?:的)?(?:攻略|指南|须知|价格|多少钱|方式|流程|渠道|信息|说明)|" +
                @"(?:怎么|如何|哪里|是否|要不要|需不需要|能不能)(?:购买|买票|预约)|" +
                @"(?:华为|荣耀|移动|智能|车载)终端",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static readonly System.Text.RegularExpressions.Regex CredentialPattern =
            new System.Text.RegularExpressions.Regex(
                @"密码|密钥|口令|私钥|验证码|助记词|凭据|银行卡|\b(?:password|passcode|credential)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static readonly System.Text.RegularExpressions.Regex SensitiveEffectTaskPattern =
            new System.Text.RegularExpressions.Regex(
                @"转账|付款|支付|购买|下单|提交订单|结账|汇款|充值|删除|抹掉|清空|移除|卸载|格式化|重置|关机|重启|" +
                @"命令行|运行命令|终端|管理员|授权|确认发送|发布|" +
                @"\b(?:checkout|payment|paynow|pay\b|purchase|transferfunds|confirmorder|delete|erase|uninstall|shutdown)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static readonly string[] ProtectedWindowTerms = {
            "1password", "bitwarden", "keepass", "lastpass", "密码管理", "密钥管理",
            "password manager", "windows security", "windows 安全中心", "credential manager",
            "凭据管理", "用户帐户控制", "user account control", "powershell", "命令提示符"
        };

        static readonly System.Text.RegularExpressions.Regex ExplicitCloseGoalPattern =
            new System.Text.RegularExpressions.Regex(
                @"(?:关闭|关掉|关上|关一下|退出|退掉|叉掉|关窗|关页|关了)(?!\s*(?:弹幕|字幕|声音|音量|外放|静音|自动播放|倍速|画质|特效))|\b(?:close|quit|exit)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static readonly System.Text.RegularExpressions.Regex FeatureToggleOffPattern =
            new System.Text.RegularExpressions.Regex(
                @"把\s*(?:视频的?|播放器的?|当前的?)?\s*(?:弹幕|字幕|声音|音量|外放|静音|自动播放)\s*(?:关闭|关掉|关了|关上|退了)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // Ensures the vision model cannot spontaneously close an app/window/tab unless the user asked to close/quit.
        public static bool HasExplicitCloseIntent(string task)
        {
            string s = (task ?? "").Trim();
            if (s.Length == 0) return false;
            string stripped = FeatureToggleOffPattern.Replace(s, "");
            return ExplicitCloseGoalPattern.IsMatch(stripped);
        }

        // v0.6.2 two-tier irreversible label gating with Unicode variation-selector /
        // filler evasion defense and newline preservation (mirrors Core/src/lib.rs).
        static readonly string[] Tier1IrreversibleTerms = {
            "清空回收站", "清空废纸篓", "清倒废纸篓", "确认支付", "立即付款",
            "确认转账", "立即转账", "马上转账", "去转账", "抹掉",
            "格式化", "注销账户", "永久删除", "卸载",
            "empty trash", "pay now", "confirm payment", "erase all",
            "delete account", "uninstall", "format disk"
        };

        static readonly string[] SafeCompoundLabels = {
            "transaction history", "transfer history", "payment settings", "payment methods",
            "payment method", "billing details", "recently deleted", "cancel payment",
            "order details", "deleted items", "strikethrough",
            "付款方式", "支付方式", "支付设置", "取消支付", "取消付款", "取消转账",
            "订单详情", "交易记录", "账单明细", "转账记录", "转账明细", "转账详情",
            "转账设置", "转账限额", "转账说明", "最近删除", "删除线", "已删除"
        };

        internal static bool IsEvasionCodePoint(int cp)
        {
            return cp == 0x00AD || cp == 0x034F || cp == 0x061C ||
                (cp >= 0x115F && cp <= 0x1160) ||
                (cp >= 0x17B4 && cp <= 0x17B5) ||
                (cp >= 0x180B && cp <= 0x180E) ||
                (cp >= 0x200B && cp <= 0x200F) ||
                (cp >= 0x202A && cp <= 0x202E) ||
                (cp >= 0x2060 && cp <= 0x2069) ||
                cp == 0x3164 ||
                (cp >= 0xFE00 && cp <= 0xFE0F) ||
                cp == 0xFEFF || cp == 0xFFA0 ||
                (cp >= 0xE0100 && cp <= 0xE01EF);
        }

        internal static string StripEvasionChars(string raw)
        {
            if (String.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                int cp;
                if (Char.IsHighSurrogate(raw[i]) && i + 1 < raw.Length && Char.IsLowSurrogate(raw[i + 1]))
                {
                    cp = Char.ConvertToUtf32(raw[i], raw[i + 1]);
                    i++;
                    if (IsEvasionCodePoint(cp)) continue;
                    sb.Append(Char.ConvertFromUtf32(cp));
                    continue;
                }
                cp = raw[i];
                if (IsEvasionCodePoint(cp)) continue;
                sb.Append(raw[i]);
            }
            return sb.ToString();
        }

        static void NormalizeLabelLines(string raw, out string collapsed, out string compact)
        {
            string cleaned = StripEvasionChars(raw ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            string[] lines = cleaned.Split(new[] { '\r', '\n', '\u000B', '\u000C', '\u0085', '\u2028', '\u2029' });
            var collapsedLines = new List<string>();
            var compactLines = new List<string>();
            foreach (string rawLine in lines)
            {
                var cSb = new StringBuilder();
                var kSb = new StringBuilder();
                bool prevSpace = false;
                foreach (char ch in rawLine)
                {
                    if (ch == '·' || ch == '•' || Char.IsWhiteSpace(ch))
                    {
                        if (cSb.Length > 0 && !prevSpace) { cSb.Append(' '); prevSpace = true; }
                        continue;
                    }
                    cSb.Append(ch);
                    kSb.Append(ch);
                    prevSpace = false;
                }
                string colLine = cSb.ToString().Trim();
                string cmpLine = kSb.ToString();
                if (colLine.Length > 0) collapsedLines.Add(colLine);
                if (cmpLine.Length > 0) compactLines.Add(cmpLine);
            }
            collapsed = String.Join("\n", collapsedLines.ToArray());
            compact = String.Join("\n", compactLines.ToArray());
        }

        static string StripSafeCompounds(string text, bool isCompact)
        {
            string result = text;
            foreach (string term in SafeCompoundLabels)
            {
                string pat = isCompact ? term.Replace(" ", "") : term;
                if (pat.Length > 0 && result.IndexOf(pat, StringComparison.Ordinal) >= 0)
                    result = result.Replace(pat, "\n");
            }
            return result;
        }

        internal static bool IsIrreversibleLabel(string label)
        {
            string collapsed, compact;
            NormalizeLabelLines(label, out collapsed, out compact);
            if (collapsed.Length == 0) return false;
            if (SafeClearControlLabel.IsMatch(collapsed)) return false;
            // Tier 1: checked BEFORE stripping safe compounds so overlapping suffixes
            // like "确认支付方式" or "永久删除线索" cannot bypass gating.
            foreach (string term in Tier1IrreversibleTerms)
            {
                string cmpTerm = term.Replace(" ", "");
                if (collapsed.IndexOf(term, StringComparison.Ordinal) >= 0 ||
                    compact.IndexOf(cmpTerm, StringComparison.Ordinal) >= 0)
                    return true;
            }
            string colAfter = StripSafeCompounds(collapsed, false);
            string cmpAfter = StripSafeCompounds(compact, true);
            if (colAfter.IndexOf("转账", StringComparison.Ordinal) >= 0 ||
                cmpAfter.IndexOf("转账", StringComparison.Ordinal) >= 0)
                return true;
            return SensitiveControlLabelPattern.IsMatch(colAfter);
        }

        public static bool IsPointer(AgentAction a)
        {
            return a.Kind == "move" || a.Kind == "click" || a.Kind == "double_click" ||
                a.Kind == "right_click" || a.Kind == "scroll" || a.Kind == "drag" || a.Kind == "follow";
        }

        public static bool Active(AgentAction a)
        {
            return IsPointer(a) || a.Kind == "click_element" || a.Kind == "key" || a.Kind == "type" ||
                a.Kind == "wait" || a.Kind == "open_app" || a.Kind == "open_url" ||
                a.Kind == "close" || a.Kind == "search";
        }

        public static RiskReview Review(string task, string title, Decision d, bool guideOnly, string resolvedControlName = "")
        {
            var a = d.Action;
            if (!Active(a))
                return new RiskReview { Decision = ReviewDecision.Allow, Level = RiskLevel.Low, Reason = "只读" };
            if (guideOnly)
                return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "当前为引导模式，无法执行操作。" };
            if (a.Kind == "key" && (a.Key == "escape" || a.Key == "ctrl+v"))
                return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "请自行按键。Esc 用于急停，剪贴板内容不会自动粘贴。" };

            // Check window title strictly for protected security/credential/terminal titles
            string lowerTitle = (title ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            if (ApiAccess.MentionsKey(lowerTitle) || ProtectedWindowTerms.Any(t => lowerTitle.Contains(t)))
                return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "当前窗口涉及凭据、终端或系统安全，已拦截自动操作。" };

            // Controlled `close` is guarded by DestructiveGuard + protected-app checks rather than generic title words
            if (a.Kind == "close")
            {
                if (!String.IsNullOrEmpty(a.Text) && AppCatalog.IsBlockedName(a.Text))
                    return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "已拦截对受保护应用的自动关闭操作。" };
                return new RiskReview { Decision = ReviewDecision.Confirm, Level = RiskLevel.Medium, Reason = "关闭窗口或标签页" };
            }

            string normTask = (task ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            string normMsg = (d.Message ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            string normLabel = (((a.Label ?? "") + " " + (resolvedControlName ?? "")).Trim()).Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            string normText = (a.Text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();

            string allFields = normTask + "\n" + normMsg + "\n" + normLabel + "\n" + normText;
            if (LeakedSecrets.Any(t => allFields.Contains(t)))
                return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "这一步可能涉及敏感操作，已拦截。请检查后手动完成。" };

            string targetFields = normTask + "\n" + normLabel + "\n" + normText;
            string compactTargets = new string(targetFields.Where(c => !Char.IsWhiteSpace(c)).ToArray());
            if (DangerousSchemesAndShell.Any(t => targetFields.Contains(t) || compactTargets.Contains(t)))
                return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "这一步可能涉及敏感操作，已拦截。请检查后手动完成。" };

            if (ApiAccess.MentionsKey(targetFields) || CredentialPattern.IsMatch(normTask) || CredentialPattern.IsMatch(normText))
                return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "这一步可能涉及敏感操作，已拦截。请检查后手动完成。" };

            string rawLabel = ((a.Label ?? "") + "\n" + (resolvedControlName ?? "")).Trim();
            if (rawLabel.Length > 0 && IsIrreversibleLabel(rawLabel))
                return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "这一步可能涉及敏感操作，已拦截。请检查后手动完成。" };

            // Pure informational lookup/navigation (`search`, `scroll`, `move`, `wait`) does not execute transactions or delete user files.
            bool readOrQueryOnly = a.Kind == "search" || a.Kind == "scroll" || a.Kind == "move" || a.Kind == "wait";
            if (!readOrQueryOnly)
            {
                string cleanedTask = BenignTaskPhrases.Replace(normTask, " ");
                if (SensitiveEffectTaskPattern.IsMatch(cleanedTask))
                    return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "这一步可能涉及敏感操作，已拦截。请检查后手动完成。" };
                if (a.Kind == "open_app" && AppCatalog.IsBlockedName(a.Text))
                    return new RiskReview { Decision = ReviewDecision.Block, Level = RiskLevel.High, Reason = "这一步可能涉及敏感操作，已拦截。请检查后手动完成。" };
            }

            if (a.Kind == "type" || a.Kind == "key" || a.Kind == "drag")
                return new RiskReview { Decision = ReviewDecision.Allow, Level = RiskLevel.Medium, Reason = "输入或编辑操作" };
            return new RiskReview { Decision = ReviewDecision.Allow, Level = RiskLevel.Low, Reason = "常规操作" };
        }

        public static string BlockReason(string task, string title, Decision d, bool guideOnly, DesktopFrame frame = null)
        {
            string ctrlName = "";
            if (d != null && d.Action != null && d.Action.Kind == "click_element" && frame != null && frame.Controls != null)
            {
                var found = frame.Controls.FirstOrDefault(c => c.Id == d.Action.ElementId);
                if (found != null) ctrlName = found.Name ?? "";
            }
            var review = Review(task, title, d, guideOnly, ctrlName);
            if (review.Decision == ReviewDecision.Block) return review.Reason;
            if (!Active(d.Action)) return null;
            // Win32 chords have their own allow-list. Sending a Windows shortcut
            // as its macOS namesake could assign a different meaning to it.
            if (d.Action.Kind == "key")
                return Desktop.IsAllowedKey(d.Action.Key) ? null : "当前快捷键不在可执行范围内。";
            return CoreReview.BlockReason(d.Action, frame, false);
        }

        public static string Describe(AgentAction a)
        {
            string pos = "  (" + a.X + ", " + a.Y + ") / 1000";
            switch (a.Kind)
            {
                case "move": return "移动鼠标" + pos;
                case "click": return "单击" + pos;
                case "click_element": return "点击控件 #" + a.ElementId + (String.IsNullOrEmpty(a.Label) ? "" : "「" + a.Label + "」");
                case "double_click": return "双击" + pos;
                case "right_click": return "右键单击" + pos;
                case "drag": return "拖动 (" + a.X + "," + a.Y + ") → (" + a.X2 + "," + a.Y2 + ")";
                case "follow": return (a.Hold ? "按住跟随" : "悬停跟随") + pos + (a.Delta > 0 ? "（" + a.Delta + "ms）" : "");
                case "scroll": return (a.Delta > 0 ? "向上" : "向下") + "滚动 " + Math.Abs(a.Delta) + " 格" + pos;
                case "type": return "输入「" + a.Text + "」";
                case "key": return "按下 " + a.Key.ToUpperInvariant() + (a.HoldMs > 0 ? "（按住 " + a.HoldMs + "ms）" : "");
                case "wait": return "等待 " + a.Delta + " 毫秒";
                case "open_app": return "切换/打开「" + a.Text + "」";
                case "open_url": return "打开网页 " + a.Text;
                case "close":
                {
                    CloseTarget ct;
                    DestructiveGuard.TryParseTarget(a.CloseTarget, out ct);
                    return DestructiveGuard.DescribeTarget(ct) + (String.IsNullOrEmpty(a.Text) ? "" : "「" + a.Text + "」");
                }
                case "search":
                    return "搜索（" + a.Scope + "）「" + a.Text + "」" +
                        (String.IsNullOrEmpty(a.Site) ? "" : " @" + a.Site) +
                        (a.HasPoint ? "  (" + a.X + ", " + a.Y + ")" : "");
                case "look_closer":
                    return a.HasPoint ? "放大查看 (" + a.X + "," + a.Y + ") → (" + a.X2 + "," + a.Y2 + ")"
                        : "放大核对画面";
                case "look_back":
                    return "回看最近画面";
                default: return "屏幕标注";
            }
        }
    }
}
