using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // Speech and the text launcher share a parser. Only a whole user request
    // qualifies. A model-provided timestamp never becomes a local seek.
    internal sealed class PlaybackCommand
    {
        internal enum Mode { Absolute, Relative, Percent, Play, Pause, Rate, Next, Previous }
        internal Mode Kind;
        internal double Amount;
        internal bool Bilibili;
        internal bool IsSeek { get { return Kind == Mode.Absolute || Kind == Mode.Relative || Kind == Mode.Percent; } }

        const string N = @"[0-9零〇一二两兩三四五六七八九十百千]+";
        static readonly Regex TimeParts = new Regex(@"^(?:(?<h>" + N + @")(?:个?小时|时))?(?:(?<m>" + N +
            @")(?:分(?:钟)?))?(?:(?<s>" + N + @")(?:秒(?:钟)?)?)?$");
        static readonly Regex Prefix = new Regex(@"^(?:(?:那个|嗯|诶|好|好的|koepilot|小助手|小koe|请问|你能不能|能不能|能否|你能|你可以|能帮我|可以|麻烦你|麻烦|请你|请|帮忙|帮我|给我|帮我把|把|将|让|这个|这段|这条|现在的|正在看的|当前|这部|这首|正在播放的|(?:在|浏览器里(?:的)?|网页上(?:的)?)?(?:b站|哔哩哔哩|bilibili)(?:里|上)?的?|视频|电影|音频|音乐|播放器|播放进度条?|进度条|进度|时间轴|画面|一下子|直接|再|先)[，,、]*)+");
        static readonly Regex Seek = new Regex(@"^(?<verb>快进|快退|向前跳|往前跳|向后跳|往后跳|向后退|往回退|倒回|回退|后退|退回|前进|跳转|跳过|跳|调|拉|拖动|拖|定位|切换|切|回|播放|播|移动|移|转|从|到)(?:一下)?(?<to>至|到|去)?[,，]?(?<ordinal>第)?(?<value>.+?)(?:处|的位置|那里|开始播放|开始播|开始|继续播放|播放)?$");

        static int Number(string text)
        {
            if (text.Length==0) return 0;
            if (text.Length>7) return -1;
            int value;
            if (Int32.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out value)) return value;
            string s=text.Replace('两','二').Replace('兩','二').Replace('〇','零');
            int total=0, pending=-1, prior=10000;
            foreach (char c in s)
            {
                int digit="零一二三四五六七八九".IndexOf(c);
                if (digit>=0)
                {
                    if (pending>0 && prior!=10000) return -1;
                    pending=Math.Max(0,pending)*10+digit;
                    continue;
                }
                int unit=c=='十'?10:c=='百'?100:c=='千'?1000:0;
                if (unit==0 || unit>=prior || pending==0 || pending>9 || (pending<0 && (total!=0 || unit!=10))) return -1;
                total+=(pending<0?1:pending)*unit;
                prior=unit;
                pending=-1;
            }
            return total+Math.Max(0,pending);
        }

        internal static bool ClockValue(string value, out int seconds)
        {
            seconds=0;
            if (!Regex.IsMatch(value,@"^\d{1,4}:[0-5]\d(?::[0-5]\d)?$")) return false;
            foreach (var p in value.Split(':')) seconds=seconds*60+Int32.Parse(p,CultureInfo.InvariantCulture);
            return true;
        }

        static bool Seconds(string raw,out int seconds)
        {
            if (ClockValue(raw,out seconds)) return true;
            string s=raw.Replace("半个小时","三十分钟").Replace("半小时","三十分钟")
                .Replace("半分钟","三十秒").Replace("分钟半","分三十秒").Replace("分半","分三十秒");
            if (!Regex.IsMatch(s,@"时|分|秒")) return false;
            var m=TimeParts.Match(s);
            if (!m.Success) return false;
            int hours=Number(m.Groups["h"].Value), mins=Number(m.Groups["m"].Value), secs=Number(m.Groups["s"].Value);
            if (hours<0 || hours>99 || mins<0 || mins>5999 || secs<0 || secs>359999 ||
                (m.Groups["h"].Success && mins>=60) || ((m.Groups["h"].Success || m.Groups["m"].Success) && secs>=60)) return false;
            seconds=hours*3600+mins*60+secs;
            return true;
        }

        static PlaybackCommand New(Mode mode,double amount=0) { return new PlaybackCommand {Kind=mode,Amount=amount}; }

        // A pause can split 快进到 / 第十分钟. Only join a complete
        // media verb to a time, never stitch arbitrary utterances into actions.
        internal static string SeekLead(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw) || raw.Length>70) return "";
            string head=raw.Trim().TrimEnd('。','，',',','…','.','！','!');
            if (!Regex.IsMatch(head,@"(?:快进|快退|跳转到|跳到|拖到|拉到|定位到|后退|快进到|快退到|调到)(?:第)?$")) return "";
            return Parse(head+"一秒")==null ? "" : head;
        }

        internal static string CompleteLead(string lead,string words)
        {
            if (String.IsNullOrEmpty(lead) || String.IsNullOrWhiteSpace(words)) return null;
            string tail=words.Trim().TrimStart('，',',','…');
            if (!Regex.IsMatch(tail,@"^第?(?:\d|[零〇一二两兩三四五六七八九十百千万半])")) return null;
            if (lead.EndsWith("第") && tail.StartsWith("第")) tail=tail.Substring(1);
            string full=lead+tail;
            var parsed=Parse(full);
            return parsed!=null && parsed.IsSeek ? full:null;
        }

        internal static PlaybackCommand Parse(string raw)
        {
            var cmd=ParseCore(raw);
            if (cmd!=null)
                cmd.Bilibili=Regex.IsMatch(raw.Normalize(NormalizationForm.FormKC),@"b\s*站|哔哩哔哩|bilibili",RegexOptions.IgnoreCase);
            return cmd;
        }

        static PlaybackCommand ParseCore(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw) || raw.Length>120) return null;
            string text=Regex.Replace(raw.Normalize(NormalizationForm.FormKC).ToLowerInvariant(),@"\s+","").Trim('。','.',',','，','!','?','、');
            if (Regex.IsMatch(text.Replace("能不能","").Replace("可不可以",""),@"不要|不用|别|不是|不能|怎么|如何|为什么|刚才|已经|在哪|第.+集|能否解释|还没|没让|不想|不需要")) return null;
            string s=Regex.Replace(Prefix.Replace(text.Replace("可不可以","可以"),""),@"(可以吗|好吗|行吗|好不好|一下吧|一下|吧|吗|呀|啊|啦)$","");
            if (s=="暂停播放" || s=="暂停视频" || s=="暂停音乐" || s=="暂停一下视频" || (s=="暂停" && text.Contains("视频"))) return New(Mode.Pause);
            if (s=="继续播放" || s=="恢复播放" || s=="继续播" || s=="继续播放视频" || s=="开始播放" || s=="播放视频" ||
                s=="播放这个视频" || s=="播放这段视频" || s=="播放当前视频" || s=="播放一下视频" ||
                ((s=="播放" || s=="播放这个") && (text.Contains("视频") || text.Contains("电影") || text.Contains("音频") || text.Contains("音乐"))))
                return New(Mode.Play);
            if (s=="下一首" || s=="切歌") return New(Mode.Next);
            if (s=="上一首") return New(Mode.Previous);
            if (s=="从头播放" || s=="从头开始" || s=="重新播放" || s=="跳到开头" || s=="回到开头" || s=="从头再来") return New(Mode.Absolute);
            var speed=Regex.Match(s,@"^(?:调到|调成|切换到|切到|设置成|用|开|恢复)?(正常|原|零点五|一|一点二五|一点五|两|二|0\.5|1|1\.25|1\.5|1\.75|2|2\.0)(?:倍速|倍|速度|速)(?:播放)?$");
            if (speed.Success)
            {
                string number=speed.Groups[1].Value;
                double rate;
                if (!Double.TryParse(number,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out rate))
                    rate=number=="零点五"?.5:number=="一点五"?1.5:number=="一点二五"?1.25:number=="两"||number=="二"?2:1;
                return New(Mode.Rate,rate);
            }
            var match=Seek.Match(s);
            if (!match.Success) return null;
            string verb=match.Groups["verb"].Value, value=match.Groups["value"].Value.TrimStart(',', '，', ':');
            bool absolute=match.Groups["to"].Success || match.Groups["ordinal"].Success || verb=="从" || verb=="到" || value.Contains(":");
            if (value=="一半" || value=="中间") return absolute ? New(Mode.Percent,50) : null;
            var pct=Regex.Match(value,@"^(?:百分之("+N+@")|("+N+@")%)$");
            if (pct.Success)
            {
                int ratio=Number(pct.Groups[1].Value+pct.Groups[2].Value);
                return absolute && ratio>=0 && ratio<=100 ? New(Mode.Percent,ratio) : null;
            }
            int seconds;
            if (!Seconds(value,out seconds)) return null;
            if (absolute) return New(Mode.Absolute,seconds);
            if (seconds==0) return null;
            if (Regex.IsMatch(verb,@"^(快退|后退|退回|倒回|回退|往回退|向后退)$")) return New(Mode.Relative,-seconds);
            return Regex.IsMatch(verb,@"^(快进|前进|跳过)$") ? New(Mode.Relative,seconds) : null;
        }

        internal bool Resolve(double current,double duration,out double target)
        {
            target=Kind==Mode.Absolute ? Amount : Kind==Mode.Percent ? duration*Amount/100 : current+Amount;
            return IsSeek && duration>0 && !Double.IsInfinity(duration) && target>=0 && target<=duration;
        }

        internal static string Stamp(double seconds)
        {
            int n=(int)Math.Round(Math.Max(0,seconds));
            return (n>=3600 ? (n/3600).ToString()+":" : "")+((n/60)%60).ToString("00")+":"+(n%60).ToString("00");
        }

        public override string ToString()
        {
            switch(Kind)
            {
                case Mode.Absolute: return "跳到 "+Stamp(Amount);
                case Mode.Relative: return (Amount<0?"后退 ":"快进 ")+Stamp(Math.Abs(Amount));
                case Mode.Percent: return "跳到 "+Amount+"%";
                case Mode.Pause: return "暂停播放";
                case Mode.Play: return "继续播放";
                case Mode.Next: return "下一首";
                case Mode.Previous: return "上一首";
                default: return Amount+" 倍速";
            }
        }
    }
}
