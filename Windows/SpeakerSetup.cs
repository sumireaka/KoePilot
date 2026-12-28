using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace KoePilot.Windows
{
    internal sealed partial class PanelController
    {
        string OwnerFile {get {return Voiceprint.PathFor(settingsFile);}}
        CancellationTokenSource ownerSetup;
        readonly string[] ownerPhrases={
            "今天天气不错，我想找两门适合零基础的课程。",
            "请对比课程内容和学习时间，把结果整理到记事本。",
            "如果现在找不到，可以换一个方法继续搜索。"
        };
        internal Func<CancellationToken,Task<float[]>> SampleOwner { get; set; }

        bool OwnerExists()
        {
            try {File.GetAttributes(OwnerFile);return true;}
            catch(FileNotFoundException){return false;}
            catch(DirectoryNotFoundException){return false;}
        }
        void CancelOwnerSetup()
        {
            var current=ownerSetup;
            ownerSetup=null;
            if(current!=null) current.Cancel();
        }
        void RefreshOwner(string hint="")
        {
            bool enrolled=File.Exists(OwnerFile);
            Label("OwnerState").Text=enrolled ? "只听我的声音 · 已开启" : "只听我的声音 · 未录入";
            Btn("EnrollOwner").Content=enrolled ? "重新录入" : "录入我的声纹";
            Visible("ClearOwner",enrolled);
            Visible("OwnerSentence",false);
            Visible("OwnerProgress",false);
            Label("OwnerHint").Text=hint.Length>0 ? hint : enrolled
                ? "所有方案共用本机声纹。仅接收声纹匹配的千问独立识别结果。过短或混杂的语音可能被忽略，急停可按 Esc；误拒较多时把「声纹严格度」改为宽松，或重新录入。"
                : "请独自在安静处朗读三句话，每句 6 秒。点击后开始，完成后自动开启。仅在本机加密保存声纹特征，录入音频不上传、不保存。";
        }
        void ClearOwner()
        {
            if(ownerSetup!=null || !ConfirmDialog("删除声纹","删除后，麦克风收到的其他人声也可能被当作指令。确定删除吗？")) return;
            try {File.Delete(OwnerFile);RefreshOwner();timeline.Record("speaker.profile","deleted");}
            catch(Exception) {RefreshOwner("删除失败，请检查本机文件权限。");}
        }
        static float[] RecordOwner(CancellationToken token)
        {
            using(var stop=new ManualResetEvent(false))
            {
                byte[] wav=Voice.Record(stop,token,6000);
                var pcm=Voiceprint.Decode(wav,44,wav.Length-44);
                Array.Clear(wav,0,wav.Length);
                try {token.ThrowIfCancellationRequested();return Voiceprint.Enroll(pcm);}
                finally {Array.Clear(pcm,0,pcm.Length);}
            }
        }
        async void EnrollOwner()
        {
            if(ownerSetup!=null) {CancelOwnerSetup();RefreshOwner("录入已取消，原有设置未改变。");return;}
            if(stage!=Stage.Settings || LiveActive) return;
            var cts=ownerSetup=new CancellationTokenSource();
            var token=cts.Token;
            var vectors=new float[ownerPhrases.Length][];
            string hint="";
            try
            {
                Visible("ClearOwner",false);
                Btn("EnrollOwner").Content="取消录入";
                Visible("OwnerSentence",true);
                Visible("OwnerProgress",true);
                var progress=Get<ProgressBar>("OwnerProgress");
                progress.Value=0;
                for(int i=0;i<ownerPhrases.Length;i++)
                {
                    token.ThrowIfCancellationRequested();
                    Label("OwnerState").Text="录入我的声纹 · "+(i+1)+" / "+ownerPhrases.Length;
                    Label("OwnerSentence").Text=ownerPhrases[i];
                    if(SampleOwner==null)
                    {
                        for(int j=2;j>=1;j--)
                        {
                            Label("OwnerHint").Text="请准备，"+j+" 秒后开始录音。看到「正在录音」再朗读。";
                            await Task.Delay(1000,token);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    Label("OwnerHint").Text="正在录音，请自然朗读下方句子。";
                    var capture=SampleOwner==null ? Task.Run(()=>RecordOwner(token),token) : SampleOwner(token);
                    var elapsed=System.Diagnostics.Stopwatch.StartNew();
                    while(!capture.IsCompleted)
                    {
                        await Task.WhenAny(capture, Task.Delay(100));
                        if(token.IsCancellationRequested) break;
                        progress.Value=100.0*(i+Math.Min(1,elapsed.Elapsed.TotalSeconds/6))/ownerPhrases.Length;
                    }
                    vectors[i]=await capture;
                }
                token.ThrowIfCancellationRequested();
                var vector=Voiceprint.Combine(vectors);
                Voiceprint.Save(OwnerFile,vector);
                Array.Clear(vector,0,vector.Length);
                timeline.Record("speaker.profile","enrolled");
                hint="已在本机保存并启用。关闭设置后按 Alt + 空格接通。短句可能被忽略，紧急停止请按 Esc。";
            }
            catch(OperationCanceledException) { }
            catch(InvalidOperationException ex) {hint=ex.Message;}
            catch(Exception) {hint="录入失败。请检查麦克风权限和声纹模型文件，原有设置未改变。";}
            finally
            {
                foreach(var vector in vectors) if(vector!=null) Array.Clear(vector,0,vector.Length);
                if(ownerSetup==cts) {ownerSetup=null;if(!closing) RefreshOwner(hint);}
                cts.Dispose();
            }
        }
    }
}
