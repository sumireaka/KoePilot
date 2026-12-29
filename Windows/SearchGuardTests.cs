using System;
using System.Collections.Generic;
using System.Threading;

namespace KoePilot.Windows
{
    internal static class SearchGuardTests
    {
        static void Check(bool success, string reason)
        {
            if (!success) throw new Exception("Search guard: " + reason);
        }

        static SearchHelper.Reading Read(string value, int? selection = null)
        {
            return new SearchHelper.Reading { Value=value, SelectionStart=selection,
                SelectionLength=selection.HasValue ? value.Length - selection.Value : (int?)null };
        }

        static void Script(string expected, params SearchHelper.Reading[] reads)
        {
            var keys = new List<string>();
            int i = 0;
            bool sent = false;
            try
            {
                SearchGuard.Confirm("周杰伦", () => reads[i++], key => keys.Add(key), CancellationToken.None);
                sent = true;
            }
            catch (SearchInterrupted) { }
            Check(sent == expected.EndsWith("enter") && String.Join(",", keys) == expected && i == reads.Length,
                "unexpected submission or duplicate key");
        }

        internal static void Run()
        {
            var web=Vision.Parse("{\"choices\":[{\"message\":{\"content\":\"{\\\"message\\\":\\\"查天气\\\",\\\"action\\\":{\\\"kind\\\":\\\"search\\\",\\\"scope\\\":\\\"web\\\",\\\"text\\\":\\\"明天西安天气\\\",\\\"x\\\":400,\\\"y\\\":225}}\"}}]}",false);
            Check(SearchGuard.DiscardUnusedPoint(web.Action) && !web.Action.HasPoint &&
                web.Action.X==0 && web.Action.Text=="明天西安天气" && web.Action.Scope=="web" &&
                !SkydiveVoice.IsInPageSearchRequest("帮我查一下明天西安附近的天气"),"web request with redundant coordinates");
            var site=new AgentAction {Kind="search",Scope="page",HasPoint=true,X=400,Y=225,Text="猫咪"};
            Check(!SearchGuard.DiscardUnusedPoint(site) && site.HasPoint && site.X==400 &&
                SkydiveVoice.IsInPageSearchRequest("在 B 站搜猫咪"),"keep site targets");
            var newTabSearch = new AgentAction { Kind = "search", Scope = "page", HasPoint = true, X = 510, Y = 380, Text = "明天西安附近好玩的地方" };
            Check(SearchGuard.NormalizeSearchAction(newTabSearch, "帮我查一下明天西安附近好玩的地方", "新标签页 - Microsoft Edge") &&
                newTabSearch.Scope == "web" && !newTabSearch.HasPoint, "new tab general search promotes to address bar");
            var edgeMultiTab = new AgentAction { Kind = "search", Scope = "page", HasPoint = true, X = 510, Y = 380, Text = "死亡笔记 第一集" };
            Check(SearchGuard.NormalizeSearchAction(edgeMultiTab, "我想看《死亡笔记》第一集", "屏幕 · 新建标签页 和另外 4 个页面 - 个人 - Microsoft\u200B Edge") &&
                edgeMultiTab.Scope == "web" && !edgeMultiTab.HasPoint, "screen-prefixed Edge multi-tab with zero-width space promotes to web");
            var chromeScreenNewTab = new AgentAction { Kind = "search", Scope = "page", HasPoint = true, X = 510, Y = 380, Text = "零基础 Python 教程" };
            Check(SearchGuard.NormalizeSearchAction(chromeScreenNewTab, "帮我查两门适合零基础的 Python 教程", "屏幕 · 新标签页 - Google Chrome") &&
                chromeScreenNewTab.Scope == "web" && !chromeScreenNewTab.HasPoint, "screen-prefixed Chrome new tab promotes to web");
            var normalSiteTab = new AgentAction { Kind = "search", Scope = "page", HasPoint = true, X = 510, Y = 88, Text = "死亡笔记" };
            Check(!SearchGuard.NormalizeSearchAction(normalSiteTab, "我想看《死亡笔记》第一集", "屏幕 · 哔哩哔哩 - Microsoft Edge") &&
                normalSiteTab.Scope == "page" && normalSiteTab.HasPoint, "real site page keeps in-page search");
            var explicitInPageOnNewTab = new AgentAction { Kind = "search", Scope = "page", HasPoint = true, X = 510, Y = 380, Text = "死亡笔记" };
            Check(!SearchGuard.NormalizeSearchAction(explicitInPageOnNewTab, "在抖音里面搜死亡笔记", "新标签页 - Microsoft Edge") &&
                explicitInPageOnNewTab.Scope == "page" && explicitInPageOnNewTab.HasPoint, "explicit in-page search stays in page");
            Check(SearchGuard.MatchesField("搜你感兴趣的视频 nav-search-input",true,false,true,false), "Bili page");
            Check(SearchGuard.MatchesField("查找",false,false,false,false), "native app");
            Check(SearchGuard.MatchesField("地址和搜索栏",true,true,false,true), "browser address");
            Check(!SearchGuard.MatchesField("地址和搜索栏",true,false,false,true), "page routed to address bar");
            Check(!SearchGuard.MatchesField("地址和搜索栏",true,true,true,true), "fake page toolbar");
            Check(!SearchGuard.MatchesField("search",true,false,false,false), "outside document");
            Check(!SearchGuard.MatchesField("搜索 消息输入框",true,false,true,false), "chat");
            Check(!SearchGuard.MatchesField("搜索 密码",true,false,true,false), "password");

            var exact = Read("周杰伦");
            var suffix = Read("周杰伦演唱会",3);
            Script("enter", exact, exact);
            Script("backspace,enter", suffix, exact, exact);
            Script("backspace,enter", exact, suffix, exact, exact);
            Script("backspace", suffix, suffix);
            Script("backspace", suffix, exact, Read("周杰伦现场"));
            Script("backspace", suffix, null);
            Script("", Read("周杰伦现场"));
            Script("", Read("周杰伦现场", 2));
            Script("", exact, null);
            Script("", (SearchHelper.Reading)null);

            int presses = 0;
            var original = new[] { 7, 42 };
            SearchGuard.RequireFocus(original, new[] { 7, 42 }, true);
            try
            {
                SearchGuard.Confirm("周杰伦", () => exact,
                    key => { SearchGuard.RequireFocus(original, new[] { 7, 43 }, true); presses++; }, CancellationToken.None);
                throw new Exception("unexpected completion");
            }
            catch (SearchInterrupted) { Check(presses == 0, "wrong recipient"); }
            try
            {
                SearchGuard.RequireFocus(original, original, false);
                throw new Exception("inactive field");
            }
            catch (SearchInterrupted) { }
            using (var cancel = new CancellationTokenSource())
            {
                try
                {
                    SearchGuard.Confirm("周杰伦", () => { cancel.Cancel(); return suffix; }, key => presses++, cancel.Token);
                    throw new Exception("unexpected completion");
                }
                catch (OperationCanceledException) { Check(presses == 0, "key after cancellation"); }
            }
            Console.WriteLine("Search: scope, focus loss, Chinese text, late autocomplete, failed readback and cancellation passed.");
        }
    }
}
