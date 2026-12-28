using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;

namespace KoePilot.Windows
{
    internal static class VoiceprintTests
    {
        static void Check(bool ok,string why)
        {
            if (!ok) throw new Exception("Voiceprint: " + why);
        }

        internal static byte[] Pcm(string path)
        {
            byte[] b=File.ReadAllBytes(path);
            int i=12;
            while (i+8<b.Length && BitConverter.ToInt32(b,i)!=0x61746164)
                i+=8+BitConverter.ToInt32(b,i+4);
            return b.Skip(i+8).Take(BitConverter.ToInt32(b,i+4)).ToArray();
        }

        internal static float[] Audio(string path)
        {
            var pcm = Pcm(path);
            return Voiceprint.Decode(pcm,0,pcm.Length);
        }

        // Optional public sherpa-onnx evaluation set. Never use an installed profile.
        internal static void Evaluate(string dir)
        {
            int matched=0, denied=0;
            string[] ids={"fangjun","leijun","liudehua"};
            foreach (var id in ids)
            {
                var training=Directory.GetFiles(dir,id+"-sr-*.wav").Select(f=>Voiceprint.Enroll(Audio(f))).ToArray();
                var owner=Voiceprint.Combine(training);
                foreach (var path in Directory.GetFiles(dir,"*-test-sr-*.wav"))
                {
                    bool expected=Path.GetFileName(path).StartsWith(id+"-");
                    bool allowed=Voiceprint.Verify(owner,Audio(path));
                    Console.WriteLine("{0} / {1}: {2}",id,Path.GetFileName(path),allowed);
                    Check(expected==allowed,"verification decision");
                    if(expected) matched++; else denied++;
                }
                var other=ids.First(i=>i!=id);
                Check(!Voiceprint.Verify(owner, Audio(Path.Combine(dir,id+"-test-sr-1.wav"))
                    .Concat(Audio(Path.Combine(dir,other+"-test-sr-1.wav"))).ToArray()), "two speakers in one turn");
            }
            Check(matched==7 && denied==14,"test set incomplete");
            Console.WriteLine("Speaker: {0} genuine accepted, {1} impostors and 3 mixed turns blocked.",matched,denied);
        }

        static void CheckSession()
        {
            var f=new AsrFixture();
            int starts=0,barge=0,finals=0,rejected=0,empty=0;
            using(var s=f.Session())
            {
                s.MatchOwner=pcm=>pcm.Length==16000 && pcm[0]>0;
                s.SpeakerDecision=verdict=>{
                    if(verdict=="empty") Interlocked.Increment(ref empty);
                    else if(verdict!="accepted") Interlocked.Increment(ref rejected);
                };
                s.VoicePrompt=()=>"";
                s.SpeechStarted+=()=>Interlocked.Increment(ref starts);
                s.BargeIn+=()=>Interlocked.Increment(ref barge);
                s.UserTranscript+=(words,done)=>Interlocked.Increment(ref finals);
                s.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                f.Say(99,"");
                Check(SpinWait.SpinUntil(()=>empty>=1,2000) && finals==0 && starts==0 && barge==0,
                    "empty final ends the onset quietly without side effects");
                f.Bridge.EmitLocalSpeech();
                f.Bridge.EmitPcm(Convert.ToBase64String(Enumerable.Repeat((byte)255,32000).ToArray()));
                f.Say(1,"停止",false);
                f.Say(1,"停止",begin:0,end:1000);
                f.Say(2,"停止");
                f.Say(3,"停止",begin:1000,end:3400);
                Check(SpinWait.SpinUntil(()=>rejected>=3,2500),"reject other speaker and missing or future audio");
                Check(starts==0 && barge==0 && finals==0 && f.Omni.Sent.Count==1,"no pre-verification side effects");
                s.SetPlaybackGuard(true,false);
                f.Bridge.EmitLocalSpeech();
                f.Bridge.EmitPcm(Convert.ToBase64String(Enumerable.Repeat((byte)1,32000).ToArray()));
                f.Say(4,"继续",begin:1000,end:2000);
                Check(SpinWait.SpinUntil(()=>finals==1,2500) && starts==1 && barge==1,"only verified mic may interrupt");
                f.Say(5,"停止",begin:1000,end:2000);
                Check(SpinWait.SpinUntil(()=>rejected>=4,2000) && finals==1,"cannot reuse accepted samples");
                s.SetMuted(true);
                s.SetMuted(false);
                f.Say(6,"停止",begin:0,end:1000);
                Check(SpinWait.SpinUntil(()=>rejected>=5,2000) && finals==1,"audio windows reset after mute");
            }
        }

        static void CheckCompetingTurns()
        {
            var f = new AsrFixture();
            using (var verifying = new ManualResetEventSlim())
            using (var finish = new ManualResetEventSlim())
            using (var s = f.Session())
            {
                int onsets = 0, finals = 0, verdicts = 0;
                string last = "";
                s.LocalSpeech += () => Interlocked.Increment(ref onsets);
                s.MatchOwner = pcm => { verifying.Set(); return finish.Wait(2500); };
                s.SpeakerDecision = result => Interlocked.Increment(ref verdicts);
                s.UserTranscript += (text, done) => { if (done) { last = text; Interlocked.Increment(ref finals); } };
                s.VoicePrompt = () => "";
                s.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                string clip = Convert.ToBase64String(Enumerable.Repeat((byte)1,32000).ToArray());
                f.Bridge.EmitLocalSpeech();
                f.Bridge.EmitPcm(clip);
                f.Say(1,"向下翻页",begin:0,end:1000);
                Check(onsets == 1 && verifying.Wait(2000), "local onset before verification");
                f.Bridge.EmitLocalSpeech();
                f.Bridge.EmitPcm(clip);
                f.Say(2,"向上翻页",begin:1000,end:2000);
                finish.Set();
                Check(SpinWait.SpinUntil(() => last == "向上翻页" && finals > 0, 2500) &&
                    onsets == 2 && verdicts == 1 && finals == 1, "a late verification released a newer voice hold");
            }
        }

        internal static void Run()
        {
            Check(Voiceprint.PrimaryThreshold(0) == 0.54f && Voiceprint.PrimaryThreshold(1) == 0.47f &&
                Voiceprint.WindowThreshold(0) == 0.46f && Voiceprint.WindowThreshold(1) == 0.40f &&
                Voiceprint.MinSpeechSamples(0) == 5600 && Voiceprint.MinSpeechSamples(1) == 4200,
                "standard and relaxed sensitivity thresholds");
            var windows=new SentenceAudio();
            windows.Append(new byte[40*32000]);
            windows.MarkSpeech();
            windows.Append(new byte[7*32000]);
            Check(windows.Take(39500,46500).Length==112000 && windows.HadSpeech,
                "playback preserves a long owner turn over the ring boundary");
            windows.Append(new byte[32000]);
            Check(windows.Take(47000,48000)!=null && !windows.HadSpeech, "one onset cannot admit another sentence");
            CheckSession();
            CheckCompetingTurns();
            string file=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".spk");
            try
            {
                float[] a=new float[192], b=new float[192];
                a[0]=1; b[1]=1;
                Voiceprint.Save(file,a);
                Check(Voiceprint.Load(file).SequenceEqual(a),"encrypted roundtrip");
                Check(!Voiceprint.Verify(a,new float[48000]),"silence");
                bool blocked=false;
                try { Voiceprint.Combine(new[]{a,b,a}); } catch(InvalidOperationException){blocked=true;}
                Check(blocked,"different enrollment speakers");
                File.WriteAllBytes(file,new byte[32]);
                blocked=false;
                try {Voiceprint.Load(file);} catch(Exception){blocked=true;}
                Check(blocked,"corrupt profile must fail closed");
            }
            finally {if(File.Exists(file)) File.Delete(file);}
        }
    }
}
