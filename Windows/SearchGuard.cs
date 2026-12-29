using System;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    // At this point input may already have been sent. Do not repeat it or
    // let another executor try a different target on the user's behalf.
    internal sealed class SearchInterrupted : InvalidOperationException
    {
        internal SearchInterrupted(string reason) : base(reason) { }
    }

    internal static class SearchGuard
    {
        internal static void RequireFocus(int[] expected, int[] current, bool ready)
        {
            if (!ready || expected == null || expected.Length == 0 || current == null || !expected.SequenceEqual(current))
                throw new SearchInterrupted("搜索框焦点已变化，已停止输入。");
        }

        // Coordinates are only meaningful for an edit control. Some providers
        // populate x/y even for a global web query or a URL (often 0,0).
        // Also, on a browser New Tab page ("新标签页" / "New Tab"), clicking the middle
        // search box redirects focus to the browser's top address bar, so general
        // non-in-page queries on a New Tab page should use scope="web" cleanly.
        internal static bool DiscardUnusedPoint(AgentAction action)
        {
            if (action == null || action.Kind != "search" || !action.HasPoint ||
                (action.Scope != "web" && action.Scope != "navigate")) return false;
            action.X = action.Y = 0;
            action.HasPoint = false;
            return true;
        }

        internal static bool IsBrowserNewTabTitle(string title)
        {
            string t = (title ?? "").Trim();
            if (t.StartsWith("屏幕 · ", StringComparison.Ordinal)) t = t.Substring(5).Trim();
            t = Regex.Replace(t, @"[\u200B-\u200F\uFEFF]", "");
            if (t.Length == 0) return false;
            return Regex.IsMatch(t,
                @"^(?:新标签页|新分頁|新建标签页|起始页|主页|New\s+Tab|Start\s+Page)" +
                @"(?:\s+(?:和另外\s*\d+\s*个页面|and\s+\d+\s+more\s+pages?))?" +
                @"(?:\s*[-—–·|]\s*[^-—–·|]{1,32})?" +
                @"(?:\s*[-—–·|]\s*(?:Microsoft\s+Edge|Edge|Google\s+Chrome|Chrome|Brave|Firefox|Mozilla\s+Firefox|Opera|Vivaldi|UC浏览器|QQ浏览器|360.*))?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        internal static bool NormalizeSearchAction(AgentAction action, string goal, string windowTitle)
        {
            if (action == null || action.Kind != "search") return false;
            bool changed = DiscardUnusedPoint(action);
            if (action.Scope == "page" && !SkydiveVoice.IsInPageSearchRequest(goal ?? "") &&
                IsBrowserNewTabTitle(windowTitle))
            {
                action.Scope = "web";
                action.Site = "";
                action.X = action.Y = 0;
                action.HasPoint = false;
                return true;
            }
            return changed;
        }

        internal static bool MatchesField(string hint, bool browser, bool address, bool inDocument, bool toolbarAddress)
        {
            if (String.IsNullOrWhiteSpace(hint) || Desktop.SensitiveControl(hint)) return false;
            if (address) return browser && toolbarAddress && !inDocument;
            if (toolbarAddress || (browser && !inDocument)) return false;
            if (Regex.IsMatch(hint, @"地址栏|網址列|地址和搜索|omnibox|urlbar|address.?bar|评论|評論|弹幕|彈幕|聊天|消息|登录|邮箱|手机号|comment|danmu|chat|message|login|email|terminal|command", RegexOptions.IgnoreCase))
                return false;
            return Regex.IsMatch(hint, @"搜索|搜尋|搜一搜|搜全|搜你|查找|查詢|检索|关键词|關鍵字|感兴趣|search|query|keyword|find", RegexOptions.IgnoreCase);
        }

        internal static void Confirm(string query, Func<SearchHelper.Reading> read, Action<string> sendKey, CancellationToken token)
        {
            // Two matching snapshots catch delayed suggestions. Only remove a
            // fully selected, unambiguous trailing suffix, at most once.
            bool stripped = false;
            int matches = 0;
            while (matches < 2)
            {
                token.ThrowIfCancellationRequested();
                var snapshot = read();
                if (snapshot == null)
                    throw new SearchInterrupted("无法回读搜索框，未按回车。请核对输入内容。");
                if (SearchHelper.QueryMatches(snapshot.Value, query))
                {
                    if (++matches == 2) break;
                }
                else
                {
                    if (stripped || !SearchHelper.InspectTrailingAutocomplete(snapshot.Value, snapshot.SelectionStart,
                        snapshot.SelectionLength, query).CanStrip)
                        throw new SearchInterrupted("搜索内容与指令不符，未按回车。请核对自动补全。");
                    token.ThrowIfCancellationRequested();
                    sendKey("backspace");
                    stripped = true;
                    matches = 0;
                }
                if (token.WaitHandle.WaitOne(matches == 0 ? 65 : 35)) token.ThrowIfCancellationRequested();
            }
            token.ThrowIfCancellationRequested();
            sendKey("enter");
        }
    }

    internal static partial class Desktop
    {
        internal static AutomationElement BindSearchField(Target window, bool browser, bool address, Point? clicked)
        {
            var field = AutomationElement.FocusedElement;
            CheckControl(field);
            CheckActionTarget(field);
            var info = field.Current;
            var area = info.BoundingRectangle;
            if ((info.ControlType != ControlType.Edit && info.ControlType != ControlType.ComboBox) ||
                !info.HasKeyboardFocus || !info.IsEnabled || info.IsOffscreen || area.IsEmpty ||
                area.Width < 32 || area.Height < 8 || area.Height > 160 ||
                (clicked.HasValue && !area.Contains(clicked.Value.X, clicked.Value.Y)))
                throw new SearchInterrupted("未能核对目标搜索框，已停止输入。");

            bool inDocument = false, inWindow = false;
            var node = field;
            for (int i = 0; i < 50 && node != null; i++, node = TreeWalker.RawViewWalker.GetParent(node))
            {
                var current = node.Current;
                if (current.ControlType == ControlType.Document) inDocument = true;
                if ((IntPtr)current.NativeWindowHandle == window.Handle) { inWindow = true; break; }
            }
            string hint = String.Join(" ", info.Name, info.AutomationId, info.ClassName, info.HelpText);
            if (!inWindow || !SearchGuard.MatchesField(hint, browser, address, inDocument,
                browser && !inDocument && BrowserToolbar(field, window)))
                throw new SearchInterrupted(address ? "未能确认浏览器地址栏，已停止搜索。" : "当前焦点不是目标搜索框，已停止输入。");
            if (SearchHelper.ReadEdit(field) == null)
                throw new SearchInterrupted("搜索框不可读写，已停止输入。");
            return field;
        }

        internal static void EnterSearch(Target window, bool browser, bool address, Point? clicked, string query,
            Action verifyWindow, CancellationToken token, InputSink send, ActionSpeed speed=ActionSpeed.Balanced)
        {
            try
            {
                if (clicked.HasValue && !address)
                {
                    EnterClickedSearch(window, browser, clicked.Value, query, verifyWindow, token, send, speed);
                    return;
                }
                var field = BindSearchField(window, browser, address, clicked);
                int[] id = field.GetRuntimeId();
                Action guard = delegate {
                    token.ThrowIfCancellationRequested();
                    var current = AutomationElement.FocusedElement;
                    CheckControl(current);
                    var info = current.Current;
                    SearchGuard.RequireFocus(id, current.GetRuntimeId(),
                        info.IsEnabled && !info.IsOffscreen && info.HasKeyboardFocus);
                    verifyWindow();
                };
                Action<string> key = chord => { guard(); DispatchKey(chord, send); };
                key("ctrl+a");
                if (token.WaitHandle.WaitOne(35)) token.ThrowIfCancellationRequested();
                SendUnicodeText(query, guard, send, ActionTempo.KeyInterval(speed));
                if (token.WaitHandle.WaitOne(95)) token.ThrowIfCancellationRequested();
                SearchGuard.Confirm(query, () => { guard(); return SearchHelper.ReadEdit(field, query); }, key, token);
            }
            catch (OperationCanceledException) { throw; }
            catch (SearchInterrupted) { throw; }
            catch (Exception) { throw new SearchInterrupted("搜索框状态变化，无法确认结果。已停止，未自动重试。"); }
        }

        // Coordinate-targeted search input: supports both standard UIA Edit controls (even when pre-filled
        // with previous text like "仙逆" or wrapped in a wider search pill) AND non-UIA / embedded CEF /
        // Electron / DirectUI search bars (such as Tencent Video PC client) after clicking the target box.
        static void EnterClickedSearch(Target window, bool realBrowser, Point clicked, string query,
            Action verifyWindow, CancellationToken token, InputSink send, ActionSpeed speed)
        {
            verifyWindow();
            AutomationElement focused = null;
            try { focused = AutomationElement.FocusedElement; }
            catch (Exception) { }

            if (focused != null)
            {
                CheckControl(focused);
                CheckActionTarget(focused);
                if (realBrowser && BrowserToolbar(focused, window))
                    throw new SearchInterrupted("当前焦点位于浏览器地址栏而非页面搜索框，已停止输入。");
            }

            AutomationElement uiaEdit = TryBindClickedEdit(focused, window, realBrowser, clicked);
            Action directGuard = delegate {
                token.ThrowIfCancellationRequested();
                verifyWindow();
                try
                {
                    var cur = AutomationElement.FocusedElement;
                    if (cur != null)
                    {
                        CheckControl(cur);
                        if (realBrowser && BrowserToolbar(cur, window))
                            throw new SearchInterrupted("搜索框焦点切入了浏览器地址栏，已停止输入。");
                    }
                }
                catch (InvalidOperationException) { throw; }
                catch (Exception) { }
            };

            if (uiaEdit != null)
            {
                int[] id = null;
                try { id = uiaEdit.GetRuntimeId(); } catch (Exception) { }
                Action editGuard = delegate {
                    directGuard();
                    if (id != null && id.Length > 0)
                    {
                        var cur = AutomationElement.FocusedElement;
                        if (cur != null)
                        {
                            var info = cur.Current;
                            // Allow focus to stay on the edit or an owned autocomplete list item inside the same window.
                            if (!info.IsEnabled || info.IsOffscreen)
                                throw new SearchInterrupted("搜索框焦点已失效，已停止输入。");
                        }
                    }
                };
                editGuard();
                DispatchKey("ctrl+a", send);
                if (token.WaitHandle.WaitOne(28)) token.ThrowIfCancellationRequested();
                editGuard();
                DispatchKey("backspace", send);
                if (token.WaitHandle.WaitOne(28)) token.ThrowIfCancellationRequested();
                SendUnicodeText(query, editGuard, send, ActionTempo.KeyInterval(speed));
                if (token.WaitHandle.WaitOne(95)) token.ThrowIfCancellationRequested();
                editGuard();
                var reading = SearchHelper.ReadEdit(uiaEdit, query);
                if (reading != null && !SearchHelper.QueryMatches(reading.Value, query))
                {
                    if (SearchHelper.InspectTrailingAutocomplete(reading.Value, reading.SelectionStart,
                        reading.SelectionLength, query).CanStrip)
                    {
                        editGuard();
                        DispatchKey("backspace", send);
                        if (token.WaitHandle.WaitOne(40)) token.ThrowIfCancellationRequested();
                    }
                }
                editGuard();
                DispatchKey("enter", send);
                return;
            }

            // Fallback for embedded CEF / DirectUI / Qt / custom search boxes where UIA does not expose Edit/ValuePattern.
            directGuard();
            DispatchKey("ctrl+a", send);
            if (token.WaitHandle.WaitOne(30)) token.ThrowIfCancellationRequested();
            directGuard();
            DispatchKey("backspace", send);
            if (token.WaitHandle.WaitOne(30)) token.ThrowIfCancellationRequested();
            SendUnicodeText(query, directGuard, send, ActionTempo.KeyInterval(speed)+1);
            if (token.WaitHandle.WaitOne(95)) token.ThrowIfCancellationRequested();
            directGuard();
            DispatchKey("enter", send);
        }

        static AutomationElement TryBindClickedEdit(AutomationElement field, Target window, bool realBrowser, Point clicked)
        {
            if (field == null) return null;
            try
            {
                var info = field.Current;
                if ((info.ControlType != ControlType.Edit && info.ControlType != ControlType.ComboBox) ||
                    !info.HasKeyboardFocus || !info.IsEnabled || info.IsOffscreen)
                    return null;
                var area = info.BoundingRectangle;
                if (area.IsEmpty || area.Width < 24 || area.Height < 8 || area.Height > 220)
                    return null;
                var inflated = area;
                inflated.Inflate(140, 56);
                bool inWindow = false;
                var node = field;
                for (int i = 0; i < 50 && node != null; i++, node = TreeWalker.RawViewWalker.GetParent(node))
                {
                    if ((IntPtr)node.Current.NativeWindowHandle == window.Handle) { inWindow = true; break; }
                }
                if (!inWindow && !inflated.Contains(clicked.X, clicked.Y)) return null;

                string hint = String.Join(" ", info.Name, info.AutomationId, info.ClassName, info.HelpText);
                if (Desktop.SensitiveControl(hint))
                    throw new SearchInterrupted("目标输入框可能涉及敏感信息，已停止输入。");
                if (Regex.IsMatch(hint, @"评论|評論|弹幕|彈幕|聊天|消息输入框|登录|邮箱|手机号|密码|comment|danmu|chat|login|password|terminal|command",
                    RegexOptions.IgnoreCase))
                    throw new SearchInterrupted("当前焦点不是搜索框（疑似评论或聊天框），已停止输入。");
                if (realBrowser && BrowserToolbar(field, window))
                    throw new SearchInterrupted("当前焦点位于浏览器地址栏，已停止站内输入。");

                return SearchHelper.ReadEdit(field) != null ? field : null;
            }
            catch (SearchInterrupted) { throw; }
            catch (Exception) { return null; }
        }
    }
}
