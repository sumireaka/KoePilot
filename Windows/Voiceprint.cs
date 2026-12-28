using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace KoePilot.Windows
{
    // One local profile per Windows account, independent of the API profile.
    internal static class Voiceprint
    {
        const int Dim=192;
        static readonly byte[] Purpose=Encoding.UTF8.GetBytes("KoePilot:campplus-zh-16k:v1");
        internal static string PathFor(string settings)
        {
            return settings+".speaker";
        }

        internal static float[] Decode(byte[] bytes,int offset,int length)
        {
            if (offset<0 || length<0 || (length&1)!=0 || offset>bytes.Length-length)
                throw new InvalidDataException();
            var values=new float[length/2];
            for (int i=0;i<values.Length;i++) values[i]=BitConverter.ToInt16(bytes,offset+i*2)/32768f;
            return values;
        }

        static float[] Normalize(float[] v)
        {
            double norm=Math.Sqrt(v.Sum(x=>(double)x*x));
            if(v.Length!=Dim || !(norm>0.000001) || Double.IsInfinity(norm)) throw new InvalidDataException("声纹数据无效。");
            for(int i=0;i<v.Length;i++) v[i]=(float)(v[i]/norm);
            return v;
        }

        static double Similarity(float[] a,float[] b)
        {
            double score=0;
            for(int i=0;i<Dim;i++) score+=a[i]*b[i];
            return score;
        }

        // Exclude long silences at the ends but retain natural pauses.
        static float[] Trim(float[] input,int minFrames)
        {
            const int frame=320;
            int n=input.Length/frame;
            if(n<minFrames) return null;
            double[] rms=new double[n];
            for(int i=0;i<n;i++)
            {
                double sum=0;
                for(int j=i*frame;j<(i+1)*frame;j++) sum+=input[j]*input[j];
                rms[i]=Math.Sqrt(sum/frame);
            }
            double limit=Math.Max(0.0018,rms.Max()*0.055);
            if(rms.Count(x=>x>=limit)<minFrames) return null;
            int first=Math.Max(0,Array.FindIndex(rms,x=>x>=limit)-3);
            int last=Math.Min(n,Array.FindLastIndex(rms,x=>x>=limit)+4);
            var output=new float[(last-first)*frame];
            Array.Copy(input,first*frame,output,0,output.Length);
            return output;
        }

        internal static float[] Enroll(float[] samples)
        {
            float[] speech=Trim(samples,48);
            if(speech==null || speech.Length<24000) throw new InvalidOperationException("有效语音太短，请靠近麦克风，连续朗读整句。");
            return Extract(speech);
        }

        internal static float[] Combine(float[][] examples)
        {
            if(examples.Length<2) throw new InvalidOperationException("缺少声纹样本。");
            float[] result=new float[Dim];
            for(int j=0;j<examples.Length;j++)
            {
                for(int k=0;k<j;k++)
                    if(Similarity(examples[j],examples[k])<0.52)
                        throw new InvalidOperationException("各段声音差异较大，请在安静环境下由本人重新朗读。");
                for(int i=0;i<Dim;i++) result[i]+=examples[j][i];
            }
            return Normalize(result);
        }

        internal static bool Verify(float[] owner,float[] samples)
        {
            return Verify(owner, samples, 0);
        }

        internal static bool Verify(float[] owner,float[] samples,int sensitivity)
        {
            int relaxed = sensitivity >= 1 ? 1 : 0;
            float primaryMin = relaxed == 1 ? 0.47f : 0.54f;
            float windowMin = relaxed == 1 ? 0.40f : 0.46f;
            int minSamples = relaxed == 1 ? 4200 : 5600;
            int windowMinFrames = relaxed == 1 ? 15 : 20;
            float[] speech=Trim(samples,relaxed == 1 ? 9 : 12);
            if(speech==null || speech.Length<minSamples) return false;
            if(Similarity(owner,Extract(speech))<primaryMin) return false;
            // A long command can contain a second person's interjection.
            // Check overlapping windows, including the end of the utterance.
            const int width=38400;
            if(speech.Length<=width+8000) return true;
            for(int i=0;;i+=width*3/4)
            {
                int start=Math.Min(i,speech.Length-width);
                var window=new float[width];
                Array.Copy(speech,start,window,0,width);
                if(Trim(window,windowMinFrames)!=null && Similarity(owner,Extract(window))<windowMin) return false;
                if(start+width==speech.Length) return true;
            }
        }

        internal static float PrimaryThreshold(int sensitivity) { return sensitivity >= 1 ? 0.47f : 0.54f; }
        internal static float WindowThreshold(int sensitivity) { return sensitivity >= 1 ? 0.40f : 0.46f; }
        internal static int MinSpeechSamples(int sensitivity) { return sensitivity >= 1 ? 4200 : 5600; }

        internal static void Save(string path,float[] vector)
        {
            var data=new byte[Dim*4];
            Buffer.BlockCopy(vector,0,data,0,data.Length);
            string temp=path+"."+Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(temp,ProtectedData.Protect(data,Purpose,DataProtectionScope.CurrentUser));
                if(File.Exists(path)) File.Replace(temp,path,null);
                else File.Move(temp,path);
            }
            finally { Array.Clear(data,0,data.Length); if(File.Exists(temp)) File.Delete(temp); }
        }

        internal static float[] Load(string path)
        {
            var data=ProtectedData.Unprotect(File.ReadAllBytes(path),Purpose,DataProtectionScope.CurrentUser);
            try
            {
                if(data.Length!=Dim*4) throw new InvalidDataException();
                var v=new float[Dim];
                Buffer.BlockCopy(data,0,v,0,data.Length);
                return Normalize(v);
            }
            finally {Array.Clear(data,0,data.Length);}
        }

        const string Dll="sherpa-onnx-c-api.dll";
        [StructLayout(LayoutKind.Sequential)] struct Config
        {
            public IntPtr Model;
            public int Threads,Debug;
            [MarshalAs(UnmanagedType.LPStr)] public string Provider;
        }
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern IntPtr SherpaOnnxCreateSpeakerEmbeddingExtractor(ref Config c);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int SherpaOnnxSpeakerEmbeddingExtractorDim(IntPtr e);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern void SherpaOnnxDestroySpeakerEmbeddingExtractor(IntPtr e);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern IntPtr SherpaOnnxSpeakerEmbeddingExtractorCreateStream(IntPtr e);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern void SherpaOnnxDestroyOnlineStream(IntPtr s);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern void SherpaOnnxOnlineStreamAcceptWaveform(IntPtr s,int rate,float[] audio,int count);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern void SherpaOnnxOnlineStreamInputFinished(IntPtr s);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int SherpaOnnxSpeakerEmbeddingExtractorIsReady(IntPtr e,IntPtr s);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern IntPtr SherpaOnnxSpeakerEmbeddingExtractorComputeEmbedding(IntPtr e,IntPtr s);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern void SherpaOnnxSpeakerEmbeddingExtractorDestroyEmbedding(IntPtr v);

        static readonly object Gate=new object();
        static IntPtr engine;
        internal static void Prepare()
        {
            lock(Gate)
            {
                if(engine!=IntPtr.Zero) return;
                string path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"camp-zh.onnx");
                using(var sha=SHA256.Create())
                using(var stream=File.OpenRead(path))
                    if(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","")!="E6AF4D4C444F3DAB01D991BB9B7D5AF98EB979E329F6C8880A19D5553561ED25")
                        throw new InvalidDataException("声纹模型校验失败。");
                var name=Encoding.UTF8.GetBytes(path+"\0");
                IntPtr buffer=Marshal.AllocHGlobal(name.Length);
                try
                {
                    Marshal.Copy(name,0,buffer,name.Length);
                    var cfg=new Config{Model=buffer,Threads=2,Provider="cpu"};
                    var p=SherpaOnnxCreateSpeakerEmbeddingExtractor(ref cfg);
                    if(p==IntPtr.Zero) throw new InvalidDataException();
                    if(SherpaOnnxSpeakerEmbeddingExtractorDim(p)!=Dim) {
                        SherpaOnnxDestroySpeakerEmbeddingExtractor(p);
                        throw new InvalidDataException();
                    }
                    engine=p;
                    AppDomain.CurrentDomain.ProcessExit+=delegate {
                        lock(Gate) {SherpaOnnxDestroySpeakerEmbeddingExtractor(engine); engine=IntPtr.Zero;}
                    };
                }
                finally {Marshal.FreeHGlobal(buffer);}
            }
        }
        static float[] Extract(float[] speech)
        {
            lock(Gate)
            {
                Prepare();
                var s=SherpaOnnxSpeakerEmbeddingExtractorCreateStream(engine);
                if(s==IntPtr.Zero) throw new InvalidDataException();
                IntPtr vector=IntPtr.Zero;
                try
                {
                    SherpaOnnxOnlineStreamAcceptWaveform(s,16000,speech,speech.Length);
                    SherpaOnnxOnlineStreamInputFinished(s);
                    if(SherpaOnnxSpeakerEmbeddingExtractorIsReady(engine,s)==0) throw new InvalidDataException();
                    vector=SherpaOnnxSpeakerEmbeddingExtractorComputeEmbedding(engine,s);
                    if(vector==IntPtr.Zero) throw new InvalidDataException();
                    var v=new float[Dim];
                    Marshal.Copy(vector,v,0,Dim);
                    return Normalize(v);
                }
                finally
                {
                    if(vector!=IntPtr.Zero) SherpaOnnxSpeakerEmbeddingExtractorDestroyEmbedding(vector);
                    SherpaOnnxDestroyOnlineStream(s);
                }
            }
        }
    }
}
