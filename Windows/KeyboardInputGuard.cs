using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // 4-tier accessibility surface capability (ported from macOS v0.6.4 KeyboardInputGuard.swift).
    internal enum AXSurfaceCapability
    {
        R0ProtectedOrUnavailable,
        R1RichAX,
        R2VerifiedOpaqueZeroAX,
        R3HybridWebArea
    }

    internal enum TextInputLicenseSource
    {
        EditableFocus,
        ClickedEditableControl,
        EditorFocusShortcut,
        VerifiedDirectText,
        PositiveKeypadWindow,
        VisualCaretFocus,
        OpaqueLocalEditState
    }

    internal enum TextInputDenyReason
    {
        None,
        SecureInput,
        AxUnavailable,
        NonEditableContainer,
        NonEditableCell,
        NumericPayloadRequired,
        NoVerifiedTextTarget,
        ConfirmRequired
    }

    internal sealed class AXSurfaceSnapshot
    {
        public uint ProcessId { get; set; }
        public IntPtr Window { get; set; }
        public string ProcessName { get; set; }
        public string WindowTitle { get; set; }
        public Rectangle WindowBounds { get; set; }

        public bool SecureEventInput { get; set; }
        public bool IsSecureField { get; set; }
        public bool IsFocusedProtected { get; set; }
        public bool FocusProtectionClear { get; set; }
        public bool AxReadable { get; set; }
        public bool AxTraversalComplete { get; set; }
        public bool AxFocusQueryClean { get; set; }
        public bool ElectronHydrating { get; set; }
        public bool LimitedSharing { get; set; }
        public bool HasNonShellAxNode { get; set; }
        public bool HasScrollOrTextRegions { get; set; }
        public int ContentControlCount { get; set; }

        public string FocusedRole { get; set; }
        public string FocusedName { get; set; }
        public Rectangle FocusedFrame { get; set; }
        public bool? FocusedIsEditable { get; set; }
        public bool FocusedEditableAncestor { get; set; }
        public List<UiaControl> Controls { get; set; }

        public AXSurfaceSnapshot()
        {
            ProcessName = "";
            WindowTitle = "";
            FocusProtectionClear = true;
            AxReadable = true;
            AxTraversalComplete = true;
            AxFocusQueryClean = true;
            FocusedRole = "";
            FocusedName = "";
            Controls = new List<UiaControl>();
        }

        internal static AXSurfaceSnapshot FromFrame(DesktopFrame frame, bool focusProtectionClear = true)
        {
            if (frame == null)
                return new AXSurfaceSnapshot { AxReadable = false, AxTraversalComplete = false, AxFocusQueryClean = false };
            int count = frame.Controls == null ? 0 : frame.Controls.Count;
            bool hasNonShell = count > 0;
            return new AXSurfaceSnapshot {
                ProcessId = frame.ProcessId,
                Window = frame.CapturedForeground != IntPtr.Zero ? frame.CapturedForeground : frame.Window,
                ProcessName = frame.ProcessName ?? "",
                WindowTitle = frame.CapturedTitle.Length > 0 ? frame.CapturedTitle : (frame.Title ?? ""),
                WindowBounds = frame.Bounds,
                FocusProtectionClear = focusProtectionClear,
                AxReadable = !frame.Bounds.IsEmpty,
                AxTraversalComplete = frame.AxTraversalComplete,
                AxFocusQueryClean = true,
                HasNonShellAxNode = hasNonShell,
                ContentControlCount = count,
                FocusedRole = !String.IsNullOrEmpty(frame.FocusedRole) ? frame.FocusedRole : (frame.Editable ? "Edit" : ""),
                FocusedIsEditable = frame.Editable ? (bool?)true : null,
                Controls = frame.Controls ?? new List<UiaControl>()
            };
        }
    }

    internal sealed class TextInputLicense
    {
        public uint ProcessId;
        public IntPtr Window;
        public string WindowTitle = "";
        public string FocusedRole = "";
        public Rectangle FocusedFrame;
        public bool HasFocusedFrame;
        public Rectangle WindowBounds;
        public bool HasWindowBounds;
        public Rectangle EditorBand;
        public bool HasEditorBand;
        public TextInputLicenseSource Source;
        public bool NumericOnly;
        public bool IsOneShot;

        public bool IsOpaqueR2
        {
            get
            {
                return IsOneShot ||
                    Source == TextInputLicenseSource.VisualCaretFocus ||
                    Source == TextInputLicenseSource.OpaqueLocalEditState;
            }
        }

        internal static bool RectClose(Rectangle a, Rectangle b, int tol)
        {
            return Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol &&
                Math.Abs(a.Width - b.Width) <= tol && Math.Abs(a.Height - b.Height) <= tol;
        }

        public bool Matches(AXSurfaceSnapshot snap)
        {
            if (snap == null) return false;
            if (ProcessId != snap.ProcessId || Window != snap.Window ||
                !String.Equals(WindowTitle, snap.WindowTitle ?? "", StringComparison.Ordinal))
                return false;
            if (!IsOpaqueR2 && !String.Equals(FocusedRole, snap.FocusedRole ?? "", StringComparison.OrdinalIgnoreCase))
                return false;
            if (HasWindowBounds && !snap.WindowBounds.IsEmpty && !RectClose(WindowBounds, snap.WindowBounds, 4))
                return false;
            if (HasFocusedFrame && !snap.FocusedFrame.IsEmpty && !RectClose(FocusedFrame, snap.FocusedFrame, 4))
                return false;
            return true;
        }
    }

    internal sealed class TextInputDecision
    {
        public bool Allowed;
        public TextInputLicenseSource Source;
        public bool NumericOnly;
        public TextInputDenyReason DenyReason;

        public static TextInputDecision Allow(TextInputLicenseSource source, bool numericOnly = false)
        {
            return new TextInputDecision { Allowed = true, Source = source, NumericOnly = numericOnly, DenyReason = TextInputDenyReason.None };
        }

        public static TextInputDecision Deny(TextInputDenyReason reason)
        {
            return new TextInputDecision { Allowed = false, DenyReason = reason };
        }
    }

    // Positive keyboard-first input gate (ported from macOS Wave 5 & v0.6.4 KeyboardInputGuard.swift).
    // Never trusts AXCell/DataItem or empty control lists without positive editability,
    // positive numeric keypad geometry, or a verified one-shot visual caret license.
    internal static class TextInputGate
    {
        static readonly HashSet<string> StandardEditableRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Edit", "Document", "ComboBox", "TextBox",
            "AXTextField", "AXSearchField", "AXComboBox", "AXTextArea", "AXDateField", "AXTimeField"
        };

        static readonly HashSet<string> NonEditableContainerRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "List", "Tree", "DataGrid", "Table", "ListItem", "TreeItem", "CheckBox", "RadioButton", "Slider", "Switch", "ScrollBar",
            "AXOutline", "AXBrowser", "AXList", "AXRow", "AXTable", "AXCollection",
            "AXCheckBox", "AXSwitch", "AXRadioButton", "AXSlider", "AXDisclosureTriangle", "AXScrollBar"
        };

        static readonly HashSet<string> OpaqueZeroAXRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "", "Window", "Pane", "Custom", "Group", "AXWindow", "AXGroup", "AXUnknown", "AXApplication"
        };

        static readonly string[] SidebarHints = {
            "封邮件", "收件箱", "发件箱", "草稿", "废纸篓", "垃圾邮件", "旗标",
            "inbox", "sent", "drafts", "trash", "junk", "unread"
        };

        static readonly HashSet<string> SingleDigitLabels = new HashSet<string>(StringComparer.Ordinal) {
            "0", "1", "2", "3", "4", "5", "6", "7", "8", "9"
        };

        static readonly HashSet<string> KeypadOperatorLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "+", "-", "−", "×", "*", "÷", "/", "=", ".", "%", "ac", "c", "ce",
            "加", "减", "乘", "除", "等于", "清除", "全部清除",
            "add", "plus", "subtract", "minus", "multiply", "times", "divide", "equals", "equal", "clear", "all clear"
        };

        // GPU/zero-AX terminals, remote desktop, VMs, and vaults — always ConfirmRequired in R2.
        static readonly string[] HighRiskOpaqueProcesses = {
            "cmd", "powershell", "powershell_ise", "pwsh", "conhost", "openconsole",
            "windowsterminal", "windowsterminalpreview", "wt", "wsl", "bash", "mintty",
            "wezterm-gui", "wezterm", "alacritty", "kitty", "ghostty", "hyper", "rio", "tabby", "putty", "xquartz",
            "com.mitchellh.ghostty", "org.alacritty", "com.apple.terminal", "com.googlecode.iterm2",
            "dev.warp.warp-stable", "com.github.wez.wezterm", "net.kovidgoyal.kitty", "co.zeit.hyper",
            "com.raphaelamorim.rio", "org.tabby", "org.xquartz.x11",
            "mstsc", "msrdc", "anydesk", "teamviewer", "realvnc", "vncviewer", "parsec", "rustdesk",
            "vmware", "virtualbox", "vmconnect",
            "com.apple.screensharing", "com.microsoft.rdc.macos", "com.realvnc", "com.teamviewer",
            "com.anydesk", "com.carriez.flutter_hbb", "com.parallels", "com.utmapp.utm",
            "com.vmware.fusion", "com.apple.screencontinuity", "tv.parsec"
        };

        static readonly string[] SensitiveOpaqueSubstrings = {
            "密码", "口令", "密钥", "验证码", "支付密码", "password", "passcode", "keychain", "1password", "bitwarden", "keepass"
        };

        static readonly string[] TextIntentCJK = {
            "发", "回复", "输入", "打字", "写", "填", "搜索", "搜", "改名", "重命名",
            "备注", "评论", "私信", "聊天", "消息", "提示词", "输入框", "对话框"
        };

        static readonly string[] TextIntentASCII = {
            "send", "type", "typing", "reply", "message", "search", "input", "edit", "comment", "chat"
        };

        static readonly Regex PinWordRegex = new Regex(@"(?<![a-z0-9])pin(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool LooksLikeSidebarListCell(AXSurfaceSnapshot snap)
        {
            if (snap == null) return false;
            string name = (snap.FocusedName ?? "").ToLowerInvariant();
            for (int i = 0; i < SidebarHints.Length; i++)
                if (name.IndexOf(SidebarHints[i], StringComparison.Ordinal) >= 0) return true;
            if (!snap.FocusedFrame.IsEmpty && snap.Controls != null)
            {
                Rectangle pad = Rectangle.Inflate(snap.FocusedFrame, 4, 4);
                foreach (var c in snap.Controls)
                {
                    if (c == null || String.IsNullOrEmpty(c.Name)) continue;
                    if (!c.ScreenRect.IsEmpty && !pad.IntersectsWith(c.ScreenRect)) continue;
                    string cn = c.Name.ToLowerInvariant();
                    for (int i = 0; i < SidebarHints.Length; i++)
                        if (cn.IndexOf(SidebarHints[i], StringComparison.Ordinal) >= 0) return true;
                }
            }
            return false;
        }

        internal static bool IsCellRole(string role)
        {
            return String.Equals(role, "AXCell", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(role, "DataItem", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsWebAreaRole(string role)
        {
            return String.Equals(role, "AXWebArea", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(role, "WebArea", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsEditableFocus(AXSurfaceSnapshot snap)
        {
            if (snap == null) return false;
            if (snap.SecureEventInput || snap.IsSecureField || snap.IsFocusedProtected || !snap.FocusProtectionClear)
                return false;
            string role = (snap.FocusedRole ?? "").Trim();
            if (NonEditableContainerRoles.Contains(role)) return false;
            if (IsCellRole(role))
                return snap.FocusedIsEditable == true && !LooksLikeSidebarListCell(snap);
            if (StandardEditableRoles.Contains(role))
            {
                if (snap.FocusedIsEditable == false) return false;
                return true;
            }
            if (snap.FocusedEditableAncestor &&
                (IsWebAreaRole(role) || String.Equals(role, "AXGroup", StringComparison.OrdinalIgnoreCase) ||
                 String.Equals(role, "Pane", StringComparison.OrdinalIgnoreCase) ||
                 String.Equals(role, "Group", StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        internal static bool IsAxUnavailable(AXSurfaceSnapshot snap)
        {
            if (snap == null) return true;
            return snap.WindowBounds.IsEmpty && String.IsNullOrEmpty(snap.FocusedRole) &&
                (snap.Controls == null || snap.Controls.Count == 0) && String.IsNullOrEmpty(snap.WindowTitle);
        }

        internal static AXSurfaceCapability Classify(AXSurfaceSnapshot snap)
        {
            if (snap == null) return AXSurfaceCapability.R0ProtectedOrUnavailable;
            if (snap.SecureEventInput || snap.IsSecureField || snap.IsFocusedProtected ||
                !snap.FocusProtectionClear || IsAxUnavailable(snap) || !snap.AxReadable || snap.WindowBounds.IsEmpty)
                return AXSurfaceCapability.R0ProtectedOrUnavailable;
            if (IsEditableFocus(snap))
                return AXSurfaceCapability.R1RichAX;
            if (IsWebAreaRole(snap.FocusedRole))
                return AXSurfaceCapability.R3HybridWebArea;
            if (snap.AxReadable && snap.AxTraversalComplete && snap.AxFocusQueryClean &&
                !snap.ElectronHydrating && !snap.LimitedSharing &&
                snap.ContentControlCount == 0 && !snap.HasNonShellAxNode && !snap.HasScrollOrTextRegions &&
                OpaqueZeroAXRoles.Contains((snap.FocusedRole ?? "").Trim()) && !snap.WindowBounds.IsEmpty)
                return AXSurfaceCapability.R2VerifiedOpaqueZeroAX;
            return AXSurfaceCapability.R1RichAX;
        }

        internal static bool IsHighRiskOpaqueEnvironment(string processOrBundle, string windowTitle, string goal)
        {
            string proc = (processOrBundle ?? "").Trim().ToLowerInvariant();
            if (proc.Length > 0)
            {
                for (int i = 0; i < HighRiskOpaqueProcesses.Length; i++)
                {
                    string p = HighRiskOpaqueProcesses[i];
                    if (proc == p || proc.StartsWith(p + ".", StringComparison.Ordinal)) return true;
                }
                if (proc.Contains("1password") || proc.Contains("bitwarden") || proc.Contains("keychain") || proc.Contains("keepass"))
                    return true;
            }
            string combined = ((windowTitle ?? "") + "\n" + (goal ?? "")).ToLowerInvariant();
            for (int i = 0; i < SensitiveOpaqueSubstrings.Length; i++)
                if (combined.IndexOf(SensitiveOpaqueSubstrings[i], StringComparison.Ordinal) >= 0) return true;
            if (PinWordRegex.IsMatch(combined)) return true;
            return false;
        }

        internal static bool HasTextInputIntent(string goal, string metadataTarget, bool hasEditorBoundsHint)
        {
            if (hasEditorBoundsHint) return true;
            string combined = ((goal ?? "") + " " + (metadataTarget ?? "")).Trim();
            if (combined.Length == 0) return false;
            for (int i = 0; i < TextIntentCJK.Length; i++)
                if (combined.IndexOf(TextIntentCJK[i], StringComparison.Ordinal) >= 0) return true;
            string lower = combined.ToLowerInvariant();
            for (int i = 0; i < TextIntentASCII.Length; i++)
            {
                string kw = TextIntentASCII[i];
                int idx = lower.IndexOf(kw, StringComparison.Ordinal);
                while (idx >= 0)
                {
                    bool leftOk = idx == 0 || !Char.IsLetterOrDigit(lower[idx - 1]);
                    if (leftOk) return true;
                    idx = lower.IndexOf(kw, idx + 1, StringComparison.Ordinal);
                }
            }
            return false;
        }

        // Zero app-name hardcoding: >= 6 distinct digit buttons + >= 2 distinct operator buttons,
        // zero links/outlines/browsers.
        internal static bool HasPositiveNumericKeypad(AXSurfaceSnapshot snap)
        {
            if (snap == null || snap.WindowBounds.IsEmpty || snap.IsSecureField ||
                snap.Controls == null || snap.Controls.Count == 0) return false;
            string role = (snap.FocusedRole ?? "").Trim();
            if (IsWebAreaRole(role) || NonEditableContainerRoles.Contains(role) || IsCellRole(role)) return false;
            Rectangle scope = Rectangle.Inflate(snap.WindowBounds, 4, 4);
            var digits = new HashSet<string>(StringComparer.Ordinal);
            var ops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in snap.Controls)
            {
                if (c == null) continue;
                string r = (c.Role ?? "").Trim();
                if (String.Equals(r, "Hyperlink", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(r, "Link", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(r, "AXLink", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(r, "Tree", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(r, "AXOutline", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(r, "AXBrowser", StringComparison.OrdinalIgnoreCase))
                    return false;
                bool isBtn = String.Equals(r, "Button", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(r, "AXButton", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(r, "按钮", StringComparison.Ordinal);
                if (!isBtn) continue;
                if (!c.ScreenRect.IsEmpty && !scope.IntersectsWith(c.ScreenRect)) continue;
                string label = (c.Name ?? "").Trim();
                if (label.Length < 1 || label.Length > 12) continue;
                if (SingleDigitLabels.Contains(label)) digits.Add(label);
                else if (KeypadOperatorLabels.Contains(label)) ops.Add(label.ToLowerInvariant());
            }
            return digits.Count >= 6 && ops.Count >= 2;
        }

        internal static bool IsStrictKeypadPayload(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0 || s.Length > 64) return false;
            bool hasDigit = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9') { hasDigit = true; continue; }
                if ("+-*/().%= ".IndexOf(c) >= 0) continue;
                return false;
            }
            return hasDigit;
        }

        // Exact 7-step evaluation priority (ported from macOS v0.6.4 KeyboardInputGuard.swift).
        internal static TextInputDecision Evaluate(AXSurfaceSnapshot snap, string text,
            TextInputLicense license, bool strictMode, string goal)
        {
            if (snap == null) return TextInputDecision.Deny(TextInputDenyReason.AxUnavailable);
            // 1. R0 security & AX availability
            if (snap.SecureEventInput || snap.IsSecureField || snap.IsFocusedProtected || !snap.FocusProtectionClear)
                return TextInputDecision.Deny(TextInputDenyReason.SecureInput);
            if (IsAxUnavailable(snap) || !snap.AxReadable || snap.WindowBounds.IsEmpty)
                return TextInputDecision.Deny(TextInputDenyReason.AxUnavailable);

            // 2. Non-editable containers & Cell/DataItem strict check
            string role = (snap.FocusedRole ?? "").Trim();
            if (NonEditableContainerRoles.Contains(role))
                return TextInputDecision.Deny(TextInputDenyReason.NonEditableContainer);
            if (IsCellRole(role))
            {
                if (snap.FocusedIsEditable == true && !LooksLikeSidebarListCell(snap))
                    return TextInputDecision.Allow(TextInputLicenseSource.EditableFocus, false);
                return TextInputDecision.Deny(TextInputDenyReason.NonEditableCell);
            }

            // 3. R1 positive editable focus
            if (IsEditableFocus(snap))
                return TextInputDecision.Allow(TextInputLicenseSource.EditableFocus, false);

            AXSurfaceCapability cap = Classify(snap);
            bool highRiskOpaque = IsHighRiskOpaqueEnvironment(snap.ProcessName, snap.WindowTitle, goal);

            // 4. R2 high-risk / strict mode gate BEFORE license lookup!
            if (cap == AXSurfaceCapability.R2VerifiedOpaqueZeroAX && (strictMode || highRiskOpaque))
                return TextInputDecision.Deny(TextInputDenyReason.ConfirmRequired);

            // 5. R1 positive numeric keypad
            if (HasPositiveNumericKeypad(snap))
            {
                return IsStrictKeypadPayload(text)
                    ? TextInputDecision.Allow(TextInputLicenseSource.PositiveKeypadWindow, true)
                    : TextInputDecision.Deny(TextInputDenyReason.NumericPayloadRequired);
            }

            // 6. Matching scoped license
            if (license != null && license.Matches(snap))
            {
                if (license.IsOpaqueR2)
                {
                    if (strictMode || highRiskOpaque)
                        return TextInputDecision.Deny(TextInputDenyReason.ConfirmRequired);
                    return TextInputDecision.Allow(license.Source, false);
                }
                if (license.NumericOnly)
                {
                    return IsStrictKeypadPayload(text)
                        ? TextInputDecision.Allow(license.Source, true)
                        : TextInputDecision.Deny(TextInputDenyReason.NumericPayloadRequired);
                }
                return TextInputDecision.Allow(license.Source, false);
            }

            // 7. Default fail-closed deny
            return TextInputDecision.Deny(TextInputDenyReason.NoVerifiedTextTarget);
        }

        // One-shot & non-escalation license lifecycle (ported from macOS Wave 5 & v0.6.4).
        internal static TextInputLicense UpdatedLicense(TextInputLicense existing, AgentAction action,
            AXSurfaceSnapshot after, bool feedbackChanged, bool isEditorOrFocusReady, bool isFocusEvidence,
            TextInputDecision priorDecision, bool hitEditableControl, Point? clickPoint = null)
        {
            if (after == null || after.SecureEventInput || after.IsSecureField ||
                after.IsFocusedProtected || !after.FocusProtectionClear ||
                !after.AxReadable || after.WindowBounds.IsEmpty)
                return null;
            if (action == null) return existing != null && existing.Matches(after) ? existing : null;

            AXSurfaceCapability cap = Classify(after);
            string kind = action.Kind ?? "";
            if (kind == "open_app" || kind == "open_url" || kind == "close")
                return IsEditableFocus(after) ? MakeLicense(after, TextInputLicenseSource.EditableFocus, false, false) : null;
            if (kind == "search")
                return null; // v0.6.4: never mints wildcard license!

            if (kind == "type")
            {
                // One-shot / R2 license is consumed on use and NEVER upgraded!
                if (existing != null && existing.IsOpaqueR2) return null;
                if (priorDecision == null || !priorDecision.Allowed ||
                    priorDecision.Source == TextInputLicenseSource.VisualCaretFocus ||
                    priorDecision.Source == TextInputLicenseSource.OpaqueLocalEditState)
                    return null;
                if (cap == AXSurfaceCapability.R2VerifiedOpaqueZeroAX) return null;
                if (cap == AXSurfaceCapability.R3HybridWebArea)
                {
                    if (existing != null && !existing.IsOpaqueR2 && existing.Matches(after) && feedbackChanged)
                        return MakeLicense(after, TextInputLicenseSource.VerifiedDirectText, existing.NumericOnly, false);
                    return existing != null && !existing.IsOpaqueR2 && existing.Matches(after) ? existing : null;
                }
                if (feedbackChanged)
                    return MakeLicense(after, TextInputLicenseSource.VerifiedDirectText, priorDecision.NumericOnly, false);
                return existing != null && existing.Matches(after) ? existing : null;
            }

            if (kind == "click" || kind == "click_element" || kind == "double_click" || kind == "right_click")
            {
                if (after.FocusedIsEditable == false) return null;
                if (existing != null && existing.IsOpaqueR2)
                {
                    if (existing.Matches(after) && kind == "click" && clickPoint.HasValue &&
                        existing.HasEditorBand && existing.EditorBand.Contains(clickPoint.Value))
                        return existing;
                    return null;
                }
                if (IsEditableFocus(after))
                    return MakeLicense(after, TextInputLicenseSource.EditableFocus, false, false);
                if (IsWebAreaRole(after.FocusedRole) && hitEditableControl && feedbackChanged)
                    return MakeLicense(after, TextInputLicenseSource.ClickedEditableControl, false, false);
                return null;
            }

            if (kind == "scroll" || kind == "drag" || kind == "follow")
            {
                if (existing != null && existing.IsOpaqueR2) return null;
                return existing != null && existing.Matches(after) ? existing : null;
            }

            if (kind == "key")
            {
                string k = (action.Key ?? "").Trim().ToLowerInvariant();
                if (existing != null && existing.IsOpaqueR2)
                {
                    return (k == "backspace" || k == "delete") && existing.Matches(after) ? existing : null;
                }
                if ((k == "ctrl+l" || k == "ctrl+f" || k == "ctrl+k") &&
                    (isFocusEvidence || isEditorOrFocusReady || IsEditableFocus(after)))
                    return MakeLicense(after, TextInputLicenseSource.EditorFocusShortcut, false, false);
                return existing != null && existing.Matches(after) ? existing : null;
            }

            return existing != null && existing.Matches(after) ? existing : null;
        }

        internal static TextInputLicense MakeLicense(AXSurfaceSnapshot snap, TextInputLicenseSource source,
            bool numericOnly, bool isOneShot, Rectangle? editorBand = null)
        {
            return new TextInputLicense {
                ProcessId = snap.ProcessId,
                Window = snap.Window,
                WindowTitle = snap.WindowTitle ?? "",
                FocusedRole = snap.FocusedRole ?? "",
                FocusedFrame = snap.FocusedFrame,
                HasFocusedFrame = !snap.FocusedFrame.IsEmpty,
                WindowBounds = snap.WindowBounds,
                HasWindowBounds = !snap.WindowBounds.IsEmpty,
                EditorBand = editorBand.HasValue ? editorBand.Value : Rectangle.Empty,
                HasEditorBand = editorBand.HasValue && !editorBand.Value.IsEmpty,
                Source = source,
                NumericOnly = numericOnly,
                IsOneShot = isOneShot
            };
        }
    }

    // ==================== P0 Deterministic Local Arithmetic Verification Guard ====================
    // Ported from macOS Wave 5 (8fee8fd) ArithmeticVerificationGuard:
    // Triple cross-checks goal expression vs screen evidence vs claimed numeric result
    // BEFORE LLM done_audit so calculation mistakes are deterministically caught locally.
    internal enum ArithmeticVerdictKind
    {
        NotApplicable,
        Verified,
        Mismatch
    }

    internal sealed class ArithmeticVerdict
    {
        public ArithmeticVerdictKind Kind;
        public string Reason = "";
        public string ExpectedExpression = "";
        public double ExpectedValue;
    }

    internal static class ArithmeticVerificationGuard
    {
        static readonly string[] RangeOrEllipsisExclusions = {
            "一直加到", "一直乘到", "一直减到", "以此类推", "等等", "……", "..."
        };
        static readonly string[] PostMathWorkflowExclusions = {
            "最后关闭", "关闭计算器", "填入备忘录", "发给", "发送给", "保存为", "导出为"
        };
        static readonly string[] ExplicitMathMarkers = {
            "计算", "算一下", "算一算", "帮我算", "给我算", "算得", "求值", "等于多少", "是多少",
            "乘以", "乘上", "相乘", "除以", "去除以", "加上", "减去", "×", "✕", "✖", "÷",
            "calculate", "compute", "multiplied by", "divided by"
        };
        static readonly string[] GoalFillers = {
            "请", "帮我", "给我", "用计算器", "在计算器里", "算", "一下", "等于", "？", "?", "。", "."
        };
        static readonly Regex QuantityRangeRegex = new Regex(
            @"\d+\s*[-~～]\s*\d+\s*(?:集|页|元|块|人|条|个|天|月|日|号|章|节|话|秒|分|小时|岁|kg|g|gb|mb|tb|px|cm|mm)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex TimeRangeRegex = new Regex(@"\d{1,2}:\d{2}\s*[-~～]\s*\d{1,2}:\d{2}", RegexOptions.CultureInvariant);
        static readonly Regex PhoneRegex = new Regex(@"\b\d{3,4}-\d{3,4}-\d{3,4}\b", RegexOptions.CultureInvariant);
        static readonly Regex IpCidrRegex = new Regex(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}/\d{1,2}\b", RegexOptions.CultureInvariant);
        static readonly Regex VersionTagRegex = new Regex(@"\bv\d+\.\d+(?:[-.]\d+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex UrlRegex = new Regex(@"https?://\S+|www\.\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ClockRegex = new Regex(@"\b\d{1,2}:\d{2}(?::\d{2})?\b", RegexOptions.CultureInvariant);
        static readonly Regex ThousandSepRegex = new Regex(@"(?<=\d),(?=\d{3}(?!\d))", RegexOptions.CultureInvariant);
        static readonly Regex EnglishOpRegex = new Regex(@"(?<=\d)\s+(plus|minus|times)\s+(?=\d+(?:\.\d+)?(?![A-Za-z]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        const string ChineseNumeralChars = "0123456789零〇一二两三四五六七八九十百千万亿点()%";

        enum TokKind { Number, Op, LParen, RParen, Sep }
        sealed class Tok
        {
            public TokKind Kind;
            public double Value;
            public char Op;
        }

        sealed class ParsedExpr
        {
            public string Canonical = "";
            public List<char> Ops = new List<char>();
            public List<double> Operands = new List<double>();
            public double Value;
        }

        internal static ArithmeticVerdict Verify(string goal, string summary, string evidence)
        {
            if (!HasArithmeticIntent(goal))
                return new ArithmeticVerdict { Kind = ArithmeticVerdictKind.NotApplicable };

            var goalExprs = ExtractAllExpressions(goal, true);
            if (goalExprs.Count != 1)
                return new ArithmeticVerdict { Kind = ArithmeticVerdictKind.NotApplicable };
            ParsedExpr target = goalExprs[0];

            // 1. Check screen evidence expression if present.
            if (!String.IsNullOrWhiteSpace(evidence))
            {
                var evExprs = ExtractAllExpressions(evidence, false);
                if (evExprs.Count == 1 && !SameExpression(target, evExprs[0]))
                {
                    return new ArithmeticVerdict {
                        Kind = ArithmeticVerdictKind.Mismatch,
                        ExpectedExpression = target.Canonical,
                        ExpectedValue = target.Value,
                        Reason = "【结果核验拦截】目标算式为 " + target.Canonical + " = " + FormatNum(target.Value) +
                            "，但当前画面依据中的算式不一致（" + evExprs[0].Canonical + "）。请重新核对输入并重算。"
                    };
                }
            }

            // 2. Extract claimed result from summary and evidence.
            double? summaryVal = ExtractClaimedResult(summary, target);
            double? evidenceVal = ExtractClaimedResult(evidence, target);
            if (!summaryVal.HasValue && !evidenceVal.HasValue)
            {
                return new ArithmeticVerdict {
                    Kind = ArithmeticVerdictKind.Mismatch,
                    ExpectedExpression = target.Canonical,
                    ExpectedValue = target.Value,
                    Reason = "【结果核验拦截】未能从汇报或画面依据中读取到明确的计算结果数值（应为 " + FormatNum(target.Value) + "），请先完成计算并核对显示结果。"
                };
            }
            if (summaryVal.HasValue && evidenceVal.HasValue && !ValuesMatch(summaryVal.Value, evidenceVal.Value))
            {
                return new ArithmeticVerdict {
                    Kind = ArithmeticVerdictKind.Mismatch,
                    ExpectedExpression = target.Canonical,
                    ExpectedValue = target.Value,
                    Reason = "【结果核验拦截】汇报结果（" + FormatNum(summaryVal.Value) + "）与画面证据结果（" + FormatNum(evidenceVal.Value) + "）不一致，期望值 " + FormatNum(target.Value) + "。"
                };
            }
            double claimed = summaryVal.HasValue ? summaryVal.Value : evidenceVal.Value;
            if (!ValuesMatch(claimed, target.Value))
            {
                return new ArithmeticVerdict {
                    Kind = ArithmeticVerdictKind.Mismatch,
                    ExpectedExpression = target.Canonical,
                    ExpectedValue = target.Value,
                    Reason = "【结果核验拦截】计算结果有误：算式 " + target.Canonical + " 应等于 " + FormatNum(target.Value) +
                        "，但当前汇报为 " + FormatNum(claimed) + "。请重新核对并修正。"
                };
            }
            return new ArithmeticVerdict {
                Kind = ArithmeticVerdictKind.Verified,
                ExpectedExpression = target.Canonical,
                ExpectedValue = target.Value
            };
        }

        internal static bool HasArithmeticIntent(string goal)
        {
            string trimmed = (goal ?? "").Trim();
            if (trimmed.Length < 3) return false;
            string lower = trimmed.ToLowerInvariant();
            for (int i = 0; i < RangeOrEllipsisExclusions.Length; i++)
                if (lower.IndexOf(RangeOrEllipsisExclusions[i], StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < PostMathWorkflowExclusions.Length; i++)
                if (lower.IndexOf(PostMathWorkflowExclusions[i], StringComparison.Ordinal) >= 0) return false;
            if (lower.Contains("http://") || lower.Contains("https://") || lower.Contains("www.")) return false;
            if (QuantityRangeRegex.IsMatch(trimmed) || TimeRangeRegex.IsMatch(trimmed) ||
                PhoneRegex.IsMatch(trimmed) || IpCidrRegex.IsMatch(trimmed) || VersionTagRegex.IsMatch(trimmed))
                return false;

            for (int i = 0; i < ExplicitMathMarkers.Length; i++)
                if (lower.IndexOf(ExplicitMathMarkers[i], StringComparison.Ordinal) >= 0) return true;
            if (ReplaceContextualChineseOps(trimmed) != trimmed) return true;

            string stripped = trimmed;
            for (int i = 0; i < GoalFillers.Length; i++) stripped = stripped.Replace(GoalFillers[i], "");
            stripped = Regex.Replace(stripped, @"\s+", "");
            if (stripped.Length >= 3)
            {
                int mathChars = 0;
                for (int i = 0; i < stripped.Length; i++)
                {
                    char c = stripped[i];
                    if ("0123456789.+-*/()%=×÷✕✖＋－＊／（）零〇一二两三四五六七八九十百千万亿负点,".IndexOf(c) >= 0)
                        mathChars++;
                }
                if (mathChars * 100 >= stripped.Length * 85) return true;
            }
            return false;
        }

        static string ReplaceContextualChineseOps(string text)
        {
            if (String.IsNullOrEmpty(text)) return text ?? "";
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                char op = '\0';
                if (c == '加') op = '+';
                else if (c == '减') op = '-';
                else if (c == '乘') op = '*';
                else if (c == '除') op = '/';
                if (op != '\0')
                {
                    int li = i - 1;
                    while (li >= 0 && Char.IsWhiteSpace(text[li])) li--;
                    int ri = i + 1;
                    while (ri < text.Length && Char.IsWhiteSpace(text[ri])) ri++;
                    if (li >= 0 && ri < text.Length &&
                        ChineseNumeralChars.IndexOf(text[li]) >= 0 &&
                        ChineseNumeralChars.IndexOf(text[ri]) >= 0)
                    {
                        sb.Append(' ').Append(op).Append(' ');
                        continue;
                    }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        static string NormalizeForTokenize(string raw, bool allowChineseWords)
        {
            string s = raw ?? "";
            // Strip thousand separators BEFORE normalizing full-width parentheses.
            s = ThousandSepRegex.Replace(s, "");
            s = UrlRegex.Replace(s, " ");
            s = IpCidrRegex.Replace(s, " ");
            s = PhoneRegex.Replace(s, " ");
            s = ClockRegex.Replace(s, " ");
            s = s.Replace('（', '(').Replace('）', ')')
                 .Replace('＋', '+').Replace('－', '-').Replace('−', '-').Replace('—', '-')
                 .Replace('×', '*').Replace('✕', '*').Replace('✖', '*').Replace('＊', '*')
                 .Replace('÷', '/').Replace('／', '/').Replace('＝', '=');
            s = Regex.Replace(s, "去除以", " / ");
            s = Regex.Replace(s, "除以", " / ");
            s = Regex.Replace(s, "乘以|乘上|相乘", " * ");
            s = Regex.Replace(s, "加上", " + ");
            s = Regex.Replace(s, "减去", " - ");
            s = Regex.Replace(s, "等于", " = ");
            s = Regex.Replace(s, @"\bmultiplied\s+by\b", " * ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bdivided\s+by\b", " / ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bequals\b", " = ", RegexOptions.IgnoreCase);
            s = EnglishOpRegex.Replace(s, m => {
                string w = m.Groups[1].Value.ToLowerInvariant();
                return w == "plus" ? " + " : (w == "minus" ? " - " : " * ");
            });
            if (allowChineseWords) s = ReplaceContextualChineseOps(s);
            return s;
        }

        static bool IsCjkChar(char c)
        {
            return (c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF');
        }

        static bool IsChineseNumChar(char c)
        {
            return "零〇一二两三四五六七八九十百千万亿点负".IndexOf(c) >= 0;
        }

        static double? ParseChineseNumber(string s)
        {
            if (String.IsNullOrEmpty(s)) return null;
            int idx = 0;
            bool negative = false;
            if (s[0] == '负') { negative = true; idx = 1; }
            if (idx >= s.Length) return null;
            string body = s.Substring(idx);
            string intPart = body;
            string fracPart = "";
            int dot = body.IndexOf('点');
            if (dot >= 0)
            {
                intPart = body.Substring(0, dot);
                fracPart = body.Substring(dot + 1);
                if (intPart.Length == 0 || fracPart.Length == 0) return null;
            }
            double? integerVal = ParseChineseInteger(intPart);
            if (!integerVal.HasValue) return null;
            double result = integerVal.Value;
            if (fracPart.Length > 0)
            {
                double place = 0.1;
                for (int i = 0; i < fracPart.Length; i++)
                {
                    int d = ChineseDigit(fracPart[i]);
                    if (d < 0) return null;
                    result += d * place;
                    place *= 0.1;
                }
            }
            return negative ? -result : result;
        }

        static int ChineseDigit(char c)
        {
            switch (c)
            {
                case '零': case '〇': return 0;
                case '一': return 1;
                case '二': case '两': return 2;
                case '三': return 3;
                case '四': return 4;
                case '五': return 5;
                case '六': return 6;
                case '七': return 7;
                case '八': return 8;
                case '九': return 9;
                default: return -1;
            }
        }

        static double? ParseChineseInteger(string s)
        {
            if (String.IsNullOrEmpty(s)) return null;
            // Pure digit string (e.g., 三六三 -> 363)
            bool allDigits = true;
            for (int i = 0; i < s.Length; i++) if (ChineseDigit(s[i]) < 0) { allDigits = false; break; }
            if (allDigits)
            {
                double val = 0;
                for (int i = 0; i < s.Length; i++) val = val * 10 + ChineseDigit(s[i]);
                return val;
            }
            double total = 0, section = 0;
            int? currentDigit = null;
            bool sawZero = false;
            int lastUnit = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                int d = ChineseDigit(c);
                if (d >= 0)
                {
                    if (d == 0) { sawZero = true; currentDigit = null; }
                    else currentDigit = d;
                    continue;
                }
                int unit = 0;
                if (c == '十') unit = 10;
                else if (c == '百') unit = 100;
                else if (c == '千') unit = 1000;
                else if (c == '万')
                {
                    section += currentDigit.HasValue ? currentDigit.Value : 0;
                    if (section == 0) section = 1;
                    total += section * 10000;
                    section = 0;
                    currentDigit = null;
                    lastUnit = 10000;
                    sawZero = false;
                    continue;
                }
                else if (c == '亿')
                {
                    section += currentDigit.HasValue ? currentDigit.Value : 0;
                    if (section == 0) section = 1;
                    total += section * 100000000;
                    section = 0;
                    currentDigit = null;
                    lastUnit = 100000000;
                    sawZero = false;
                    continue;
                }
                else return null;

                int mult = currentDigit.HasValue ? currentDigit.Value : (unit == 10 ? 1 : 0);
                if (mult == 0 && unit != 10) return null;
                section += mult * unit;
                currentDigit = null;
                lastUnit = unit;
                sawZero = false;
            }
            if (currentDigit.HasValue)
            {
                // Spoken shorthand: 一百五 -> 150, 两千三 -> 2300, 一万五 -> 15000
                if (!sawZero && currentDigit.Value > 0 && s.Length >= 3 && lastUnit >= 100)
                {
                    if (lastUnit == 10000) total += currentDigit.Value * 1000;
                    else if (lastUnit == 100000000) total += currentDigit.Value * 10000000;
                    else section += currentDigit.Value * (lastUnit / 10);
                }
                else section += currentDigit.Value;
            }
            return total + section;
        }

        static List<Tok> Tokenize(string raw, bool allowChineseWords)
        {
            string s = NormalizeForTokenize(raw, allowChineseWords);
            var tokens = new List<Tok>();
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (Char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '=') { tokens.Add(new Tok { Kind = TokKind.Sep }); i++; continue; }
                if (c == '(') { tokens.Add(new Tok { Kind = TokKind.LParen }); i++; continue; }
                if (c == ')') { tokens.Add(new Tok { Kind = TokKind.RParen }); i++; continue; }
                if (c == '%')
                {
                    if (tokens.Count > 0 && tokens[tokens.Count - 1].Kind == TokKind.Number)
                        tokens[tokens.Count - 1].Value /= 100.0;
                    i++;
                    continue;
                }
                if (c == '+' || c == '-' || c == '*' || c == '/')
                {
                    // Guard against ISO/calendar dates (e.g. 2026-12-28 or 2026/12/28 or 2026-12).
                    if ((c == '-' || c == '/') && tokens.Count > 0 && tokens[tokens.Count - 1].Kind == TokKind.Number)
                    {
                        double prev = tokens[tokens.Count - 1].Value;
                        if (prev >= 1900 && prev <= 2100 && Math.Floor(prev) == prev)
                        {
                            var dm = Regex.Match(s.Substring(i), @"^[-/]\d{1,2}(?:[-/]\d{1,2})?(?![\d.])");
                            if (dm.Success)
                            {
                                tokens[tokens.Count - 1] = new Tok { Kind = TokKind.Sep };
                                i += dm.Length;
                                continue;
                            }
                        }
                    }
                    // Unary minus at start or after op / '(' / separator.
                    bool unary = c == '-' && (tokens.Count == 0 || tokens[tokens.Count - 1].Kind == TokKind.Op ||
                        tokens[tokens.Count - 1].Kind == TokKind.LParen || tokens[tokens.Count - 1].Kind == TokKind.Sep);
                    if (unary && i + 1 < s.Length && (Char.IsDigit(s[i + 1]) || s[i + 1] == '.'))
                    {
                        int start = i++;
                        while (i < s.Length && (Char.IsDigit(s[i]) || s[i] == '.')) i++;
                        double v;
                        if (Double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                            tokens.Add(new Tok { Kind = TokKind.Number, Value = v });
                        continue;
                    }
                    tokens.Add(new Tok { Kind = TokKind.Op, Op = c });
                    i++;
                    continue;
                }
                if (Char.IsDigit(c))
                {
                    int start = i;
                    while (i < s.Length && (Char.IsDigit(s[i]) || s[i] == '.')) i++;
                    // Skip ASCII unit-suffixed numbers like 256G, 12px, 3.5GB.
                    if (i < s.Length && Char.IsLetter(s[i]) && s[i] < 128)
                    {
                        while (i < s.Length && Char.IsLetterOrDigit(s[i]) && s[i] < 128) i++;
                        tokens.Add(new Tok { Kind = TokKind.Sep });
                        continue;
                    }
                    double v;
                    if (Double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        tokens.Add(new Tok { Kind = TokKind.Number, Value = v });
                    continue;
                }
                if (IsChineseNumChar(c))
                {
                    int start = i;
                    while (i < s.Length && IsChineseNumChar(s[i])) i++;
                    string run = s.Substring(start, i - start);
                    bool prevCjk = start > 0 && IsCjkChar(s[start - 1]);
                    bool nextCjk = i < s.Length && IsCjkChar(s[i]);
                    bool attachedToCjk = prevCjk || nextCjk;
                    bool accept = true;
                    if (!allowChineseWords && attachedToCjk) accept = false;
                    else if (run.Length == 1 && attachedToCjk)
                    {
                        if (run == "点" || run == "负") accept = false;
                        else
                        {
                            // Allow 1-char Chinese numeral adjacent to an operator in goals (e.g. "算三加五").
                            int li = start - 1; while (li >= 0 && Char.IsWhiteSpace(s[li])) li--;
                            int ri = i; while (ri < s.Length && Char.IsWhiteSpace(s[ri])) ri++;
                            bool adjOp = (li >= 0 && "+-*/(=".IndexOf(s[li]) >= 0) || (ri < s.Length && "+-*/)= ".IndexOf(s[ri]) >= 0 && "+-*/)".IndexOf(s[ri]) >= 0);
                            accept = allowChineseWords && adjOp;
                        }
                    }
                    if (accept)
                    {
                        double? val = ParseChineseNumber(run);
                        if (val.HasValue)
                        {
                            tokens.Add(new Tok { Kind = TokKind.Number, Value = val.Value });
                            continue;
                        }
                    }
                    tokens.Add(new Tok { Kind = TokKind.Sep });
                    continue;
                }
                tokens.Add(new Tok { Kind = TokKind.Sep });
                i++;
            }
            return tokens;
        }

        static List<ParsedExpr> ExtractAllExpressions(string text, bool allowChineseWords)
        {
            var tokens = Tokenize(text, allowChineseWords);
            var results = new List<ParsedExpr>();
            int i = 0;
            while (i < tokens.Count)
            {
                if (tokens[i].Kind == TokKind.Sep) { i++; continue; }
                int start = i;
                while (i < tokens.Count && tokens[i].Kind != TokKind.Sep) i++;
                var expr = EvaluateBestSubsequence(tokens, start, i);
                if (expr != null) results.Add(expr);
            }
            return results;
        }

        static ParsedExpr EvaluateBestSubsequence(List<Tok> all, int start, int end)
        {
            ParsedExpr best = null;
            int bestLen = 0;
            for (int a = start; a < end; a++)
            {
                for (int b = end; b >= a + 3; b--)
                {
                    if (b - a <= bestLen) break;
                    var slice = all.GetRange(a, b - a);
                    int opCount = 0, numCount = 0;
                    foreach (var t in slice)
                    {
                        if (t.Kind == TokKind.Op) opCount++;
                        else if (t.Kind == TokKind.Number) numCount++;
                    }
                    if (opCount < 1 || numCount < 2) continue;
                    double val;
                    if (TryEval(slice, out val))
                    {
                        bestLen = b - a;
                        var pe = new ParsedExpr { Value = val };
                        var sb = new StringBuilder();
                        foreach (var t in slice)
                        {
                            if (t.Kind == TokKind.Number) { pe.Operands.Add(t.Value); sb.Append(FormatNum(t.Value)); }
                            else if (t.Kind == TokKind.Op) { pe.Ops.Add(t.Op); sb.Append(' ').Append(t.Op).Append(' '); }
                            else if (t.Kind == TokKind.LParen) sb.Append('(');
                            else if (t.Kind == TokKind.RParen) sb.Append(')');
                        }
                        pe.Canonical = sb.ToString();
                        best = pe;
                        break;
                    }
                }
            }
            return best;
        }

        static bool TryEval(List<Tok> slice, out double result)
        {
            result = 0;
            int pos = 0;
            if (!ParseAddSub(slice, ref pos, out result)) return false;
            return pos == slice.Count && !Double.IsNaN(result) && !Double.IsInfinity(result);
        }

        static bool ParseAddSub(List<Tok> s, ref int pos, out double val)
        {
            if (!ParseMulDiv(s, ref pos, out val)) return false;
            while (pos < s.Count && s[pos].Kind == TokKind.Op && (s[pos].Op == '+' || s[pos].Op == '-'))
            {
                char op = s[pos++].Op;
                double rhs;
                if (!ParseMulDiv(s, ref pos, out rhs)) return false;
                val = op == '+' ? val + rhs : val - rhs;
            }
            return true;
        }

        static bool ParseMulDiv(List<Tok> s, ref int pos, out double val)
        {
            if (!ParseUnary(s, ref pos, out val)) return false;
            while (pos < s.Count && s[pos].Kind == TokKind.Op && (s[pos].Op == '*' || s[pos].Op == '/'))
            {
                char op = s[pos++].Op;
                double rhs;
                if (!ParseUnary(s, ref pos, out rhs)) return false;
                if (op == '/')
                {
                    if (Math.Abs(rhs) <= 1e-12) return false;
                    val /= rhs;
                }
                else val *= rhs;
            }
            return true;
        }

        static bool ParseUnary(List<Tok> s, ref int pos, out double val)
        {
            if (pos < s.Count && s[pos].Kind == TokKind.Op && s[pos].Op == '-')
            {
                pos++;
                if (!ParseUnary(s, ref pos, out val)) return false;
                val = -val;
                return true;
            }
            return ParsePrimary(s, ref pos, out val);
        }

        static bool ParsePrimary(List<Tok> s, ref int pos, out double val)
        {
            val = 0;
            if (pos >= s.Count) return false;
            if (s[pos].Kind == TokKind.Number) { val = s[pos++].Value; return true; }
            if (s[pos].Kind == TokKind.LParen)
            {
                pos++;
                if (!ParseAddSub(s, ref pos, out val)) return false;
                if (pos >= s.Count || s[pos].Kind != TokKind.RParen) return false;
                pos++;
                return true;
            }
            return false;
        }

        static bool SameExpression(ParsedExpr a, ParsedExpr b)
        {
            if (a.Ops.Count != b.Ops.Count || a.Operands.Count != b.Operands.Count) return false;
            for (int i = 0; i < a.Ops.Count; i++) if (a.Ops[i] != b.Ops[i]) return false;
            for (int i = 0; i < a.Operands.Count; i++) if (!ValuesMatch(a.Operands[i], b.Operands[i])) return false;
            return true;
        }

        static readonly string[] ResultCueMarkers = {
            "=", "＝", "结果为", "结果是", "结果：", "结果:", "答案是", "答案为", "得数为", "得数", "等于"
        };

        static double? ExtractClaimedResult(string text, ParsedExpr target)
        {
            if (String.IsNullOrWhiteSpace(text)) return null;
            string clean = ThousandSepRegex.Replace(text, "");
            int bestIdx = -1;
            int bestLen = 0;
            for (int i = 0; i < ResultCueMarkers.Length; i++)
            {
                int idx = clean.LastIndexOf(ResultCueMarkers[i], StringComparison.OrdinalIgnoreCase);
                if (idx > bestIdx) { bestIdx = idx; bestLen = ResultCueMarkers[i].Length; }
            }
            if (bestIdx >= 0)
            {
                string tail = clean.Substring(bestIdx + bestLen);
                var tailTokens = Tokenize(tail, false);
                foreach (var t in tailTokens)
                    if (t.Kind == TokKind.Number) return t.Value;
            }
            var allNums = Tokenize(clean, false).Where(t => t.Kind == TokKind.Number).Select(t => t.Value).ToList();
            if (allNums.Count == 0) return null;
            double last = allNums[allNums.Count - 1];
            // Do not mistake echoing the goal's own operands (without a result) as the answer.
            if (allNums.Count == target.Operands.Count)
            {
                bool sameAsOperands = true;
                for (int i = 0; i < allNums.Count; i++)
                    if (!ValuesMatch(allNums[i], target.Operands[i])) { sameAsOperands = false; break; }
                if (sameAsOperands) return null;
            }
            return last;
        }

        internal static bool ValuesMatch(double a, double b)
        {
            double diff = Math.Abs(a - b);
            if (diff <= 1e-6) return true;
            double rounded = Math.Round(b);
            if (Math.Abs(b - rounded) > 1e-9)
                return diff / Math.Max(1.0, Math.Abs(b)) <= 0.005;
            return false;
        }

        static string FormatNum(double v)
        {
            return Math.Abs(v - Math.Round(v)) <= 1e-9
                ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture)
                : v.ToString("0.######", CultureInfo.InvariantCulture);
        }
    }
}
