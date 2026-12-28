using System;
using System.Drawing;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace KoePilot.Windows
{
    internal static class CoreTests
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("Core tests: "+name);
        }

        static void Core()
        {
            string risk;
            var actions = new[] {
                new AgentAction {Kind="click",X=100,Y=200},new AgentAction {Kind="double_click"}, new AgentAction {Kind="right_click"},
                new AgentAction {Kind="drag",X2=300,Y2=400},new AgentAction {Kind="move",X=200,Y=150},
                new AgentAction {Kind="type",Text="早上好"}, new AgentAction {Kind="key",Key="ctrl+r"},
                new AgentAction {Kind="key",Key="shift+enter"},new AgentAction {Kind="scroll",Delta=-5},
                new AgentAction {Kind="open_url",Text="https://example.org/"}, new AgentAction {Kind="open_app",Text="记事本"},
                new AgentAction {Kind="wait",Delta=700},new AgentAction {Kind="search",Text="天气",Label="搜索框"},
                new AgentAction {Kind="close", CloseTarget="tab"}, new AgentAction {Kind="click_element",ElementId=1},
                new AgentAction {Kind="search",Scope="page",Site="B站",Text="天气"}
            };
            foreach (var action in actions)
            {
                string reason=CoreReview.Review(action,false,false,"","",out risk);
                Check(reason==null && risk!="high", "core mapping: " + action.Kind + " " + reason);
            }
            Check(CoreReview.Review(actions[0],true,false,"","",out risk)!=null && risk=="high", "secure input");
            if (CoreReview.Included)
            {
                Check(CoreReview.Review(actions[0],false,false,"com.bitwarden","",out risk)!=null,"credential vault");
                Check(CoreReview.Review(new AgentAction{Kind="click",X=1001},false,false,"","",out risk)!=null,"out of bounds");
                Check(CoreReview.Review(new AgentAction{Kind="type",Text="api_key=fake"},false,false,"","",out risk)!=null,"secret");
            }
            Console.WriteLine("Original Rust review: "+CoreReview.Included+", "+actions.Length+" action mappings passed.");
        }

        internal static void Run()
        {
            Core();
            var frame = new DesktopFrame { Width=1000, Height=1000 };
            var click = new AgentAction { Kind="click", Label="确定", X=310, Y=290 };
            var words = new List<Alignment.Word> { new Alignment.Word { Text="确定", Bounds=new System.Windows.Rect(300,300,32,18) } };
            Check(Alignment.Adjust(frame,click,words) && click.X == 316 && click.Y == 309, "text alignment");
            click.Y = 290;
            words.Add(words[0]);
            Check(!Alignment.Adjust(frame,click,words), "ambiguous word");
            using (var bmp = new Bitmap(600,130))
            using (var graphics = Graphics.FromImage(bmp))
            using (var font = new Font("Arial",44))
            using (var ms = new MemoryStream())
            {
                graphics.Clear(Color.White);
                graphics.DrawString("KoePilot HOME",font,Brushes.Black,40,14);
                bmp.Save(ms,System.Drawing.Imaging.ImageFormat.Jpeg);
                var data = ms.ToArray();
                var t = System.Threading.Tasks.Task.Run(() => Alignment.Read(data, CancellationToken.None));
                Check(t.Wait(8500), "OCR timeout");
                Console.WriteLine("System OCR: " + (t.Result == null ? "no language installed" : t.Result.Count + " synthetic matches"));
                if (t.Result != null) Check(t.Result.Count > 0, "system OCR");
            }
        }
    }
}
