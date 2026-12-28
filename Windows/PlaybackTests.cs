using System;
using System.Threading;

namespace KoePilot.Windows
{
    internal static class PlaybackTests
    {
        static void Require(bool ok,string test)
        {
            if (!ok) throw new Exception("Playback: "+test);
        }

        static void Example(string phrase,double current,double expected)
        {
            var command=PlaybackCommand.Parse(phrase);
            double actual;
            Require(command!=null && command.Resolve(current,7200,out actual) && Math.Abs(actual-expected)<.01,phrase);
        }

        internal static void Run()
        {
            Example("快进到第十分钟",93,600);
            Example("你能不能帮我快进到第十分钟？",93,600);
            Example("快进到第十分钟。",0,600);
            Example("帮我把B站视频快进到第十分钟",93,600);
            Example("把浏览器里的 B 站视频快进到第十分钟",93,600);
            Example("在B站上跳到10：00",93,600);
            Example("快进到，第10分钟。",93,600);
            Require(PlaybackCommand.Parse("请把 B 站的视频快进到十分钟").Bilibili,"explicit Bili scope");
            Require(!PlaybackCommand.Parse("跳到十分钟").Bilibili,"general scope");
            const string video="www.bilibili.com/video/BV1Ab4y1J7K4/";
            Require(Desktop.BiliLink(video+"?p=3&t=52&spm_id_from=123",600)=="https://"+video+"?p=3&t=600","Bili keeps part");
            Require(Desktop.BiliLink("https://www.bilibili.com/bangumi/play/ep123456",600)=="https://www.bilibili.com/bangumi/play/ep123456/?t=600","Bili episode");
            foreach(string bad in new[]{"https://evil.example/"+video,"https://www.bilibili.com.example.com/video/BV1Ab4y1J7K4/",
                video+"?p=1&p=2",video+"?p=-1",video+"?cid=5","https://live.bilibili.com/1234","http://"+video,"https://www.bilibili.com/video/../"})
                Require(Desktop.BiliLink(bad,600)==null,"unsafe navigation");
            Example("快进到第10分钟。",183,600);
            Example("帮我把视频快进到十分钟",183,600);
            Example("请帮我跳到 10:00！",50,600);
            Example("进度条拉到第十二分三十秒",9,750);
            Example("跳转到1:02:03",1,3723);
            Example("跳到两分半",300,150);
            Example("快进十分钟",93,693);
            Example("往回退30秒",100,70);
            Example("快退十五秒",200,185);
            Example("快进半分钟",100,130);
            Example("调到百分之五十",50,3600);
            Example("从第十分钟开始播放",20,600);
            Example("快进到第十分钟零五秒",20,605);
            Require(PlaybackCommand.CompleteLead(PlaybackCommand.SeekLead("快进到…"),"第十分钟。")=="快进到第十分钟。","time in next final");
            Require(PlaybackCommand.CompleteLead("快进到","第十分钟再打开微信")==null && PlaybackCommand.SeekLead("别快进到")=="","unsafe continuation");
            double temp;
            Require(!PlaybackCommand.Parse("快进到第十分钟").Resolve(10,390,out temp),"duration");
            Require(!PlaybackCommand.Parse("后退十秒").Resolve(5,30,out temp),"negative");
            Require(PlaybackCommand.Parse("调到一点五倍速").Amount==1.5,"speed");
            foreach (string s in new[]{"不能快进到第十分钟","怎么快进到第十分钟","别快进到第十分钟","不要快进10秒","快进到第十分钟然后关闭窗口","我刚才快进了十秒","第十集","跳到第十集","跳到10:92","切到第十个窗口","十分钟","快进到第十分钟，再帮我发消息","快进到十","帮我把音量调到百分之五十"})
                Require(PlaybackCommand.Parse(s)==null,"false positive "+s);
            Require(Playback.Matches("msedge","MSEdge","演示视频 - Microsoft Edge","演示视频"),"match title");
            Require(!Playback.Matches("msedge","MSEdge","页面 B - Microsoft Edge","演示视频"),"other tab");
            Require(!Playback.Matches("foo","bar","foo","foo"),"other process");
            Require(Playback.Scale("播放进度","01:00 / 20:00",0,100,5,out temp) && temp==1200,"scale");
            Require(!Playback.Scale("音量","01:00 / 20:00",0,100,5,out temp),"volume");
            Require(!Playback.Scale("进度","",0,100,5,out temp),"unknown duration");
            Console.WriteLine("Media: absolute 10:00, relative offsets, scope, ranges and negatives passed");
        }

        internal static int Probe()
        {
            using (var cts=new CancellationTokenSource(3500))
            {
                try
                {
                    int count=Playback.Probe(cts.Token).GetAwaiter().GetResult();
                    Console.WriteLine("System media API available (read-only), session count: "+count);
                    return 0;
                }
                catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
        }
    }
}
