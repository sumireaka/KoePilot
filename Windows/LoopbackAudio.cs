using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace KoePilot.Windows
{
    // One-shot bounded WASAPI system speaker loopback recorder (16 kHz mono PCM16 WAV).
    // Captures external speaker output ONLY when explicitly requested by the user ("听外放"),
    // and its transcript is strictly display-only (never routed as desktop commands).
    internal static class LoopbackAudio
    {
        const int TargetRate = 16000;
        const int MaxSeconds = 8;
        const int MaxPcmBytes = MaxSeconds * TargetRate * 2;
        const int AudclntStreamFlagsLoopback = 0x00020000;
        const int AudclntBufferFlagsSilent = 0x2;

        public static byte[] CaptureClip(ManualResetEvent finishEarly, CancellationToken token, int maxSeconds = MaxSeconds)
        {
            token.ThrowIfCancellationRequested();
            if (maxSeconds < 2) maxSeconds = 2;
            if (maxSeconds > 15) maxSeconds = 15;
            int maxSamples = maxSeconds * TargetRate;

            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr formatPtr = IntPtr.Zero;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                int hr = enumerator.GetDefaultAudioEndpoint(0, 0, out device);
                if (hr != 0 || device == null)
                    throw new InvalidOperationException("未找到可用的电脑外放输出设备。");

                Guid iidClient = typeof(IAudioClient).GUID;
                object clientObj;
                if (device.Activate(ref iidClient, 0x17, IntPtr.Zero, out clientObj) != 0 || clientObj == null)
                    throw new InvalidOperationException("无法访问电脑外放音频通道。");
                client = (IAudioClient)clientObj;

                if (client.GetMixFormat(out formatPtr) != 0 || formatPtr == IntPtr.Zero)
                    throw new InvalidOperationException("无法读取外放音频格式。");

                MixFormat fmt = ParseMixFormat(formatPtr);
                if (!fmt.Supported)
                    throw new InvalidOperationException("当前外放音频采样格式暂不支持转写。");

                // 1 second shared loopback buffer (100-ns units)
                if (client.Initialize(0, AudclntStreamFlagsLoopback, 10000000L, 0, formatPtr, IntPtr.Zero) != 0)
                    throw new InvalidOperationException("无法初始化电脑外放监听通道。");

                Guid iidCapture = typeof(IAudioCaptureClient).GUID;
                object capObj;
                if (client.GetService(ref iidCapture, out capObj) != 0 || capObj == null)
                    throw new InvalidOperationException("无法读取外放音频缓冲。");
                capture = (IAudioCaptureClient)capObj;

                if (client.Start() != 0)
                    throw new InvalidOperationException("无法开始监听电脑外放。");

                var resampler = new MonoResampler(fmt.SampleRate, TargetRate, maxSamples);
                var sw = Stopwatch.StartNew();
                long lastPacketMs = 0;
                int voicedWindows = 0;
                int quietWindowsAfterVoice = 0;
                float peak = 0f;

                while (resampler.Count < maxSamples && sw.ElapsedMilliseconds < maxSeconds * 1000L + 400L)
                {
                    token.ThrowIfCancellationRequested();
                    if (finishEarly != null && finishEarly.WaitOne(0)) break;

                    uint packetFrames;
                    if (capture.GetNextPacketSize(out packetFrames) != 0) break;
                    if (packetFrames == 0)
                    {
                        long nowMs = sw.ElapsedMilliseconds;
                        if (voicedWindows == 0 && nowMs > 3200 && peak < 0.004f)
                            break;
                        if (voicedWindows >= 6 && nowMs - lastPacketMs > 1100)
                            break;
                        if (token.WaitHandle.WaitOne(15)) token.ThrowIfCancellationRequested();
                        continue;
                    }

                    while (packetFrames > 0 && resampler.Count < maxSamples)
                    {
                        IntPtr dataPtr;
                        uint numFrames;
                        int flags;
                        ulong devPos, qpcPos;
                        if (capture.GetBuffer(out dataPtr, out numFrames, out flags, out devPos, out qpcPos) != 0)
                            break;
                        try
                        {
                            if (numFrames > 0)
                            {
                                lastPacketMs = sw.ElapsedMilliseconds;
                                bool silent = (flags & AudclntBufferFlagsSilent) != 0 || dataPtr == IntPtr.Zero;
                                float packetRms;
                                float packetPeak;
                                resampler.PushFrames(dataPtr, (int)numFrames, fmt, silent, out packetRms, out packetPeak);
                                if (packetPeak > peak) peak = packetPeak;
                                if (packetRms > 0.009f)
                                {
                                    voicedWindows++;
                                    quietWindowsAfterVoice = 0;
                                }
                                else if (voicedWindows >= 8)
                                {
                                    quietWindowsAfterVoice++;
                                }
                            }
                        }
                        finally
                        {
                            capture.ReleaseBuffer(numFrames);
                        }

                        if (voicedWindows >= 10 && quietWindowsAfterVoice >= 85)
                            break;
                        if (capture.GetNextPacketSize(out packetFrames) != 0) break;
                    }

                    if (voicedWindows >= 10 && quietWindowsAfterVoice >= 85)
                        break;
                }

                client.Stop();
                if (peak < 0.004f || resampler.Count < TargetRate / 4)
                    throw new InvalidOperationException("未检测到电脑外放声音，请确认视频或音频正在播放。");

                return BuildWav(resampler.ToPcmBytes());
            }
            finally
            {
                if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        internal struct MixFormat
        {
            public bool Supported;
            public bool IsFloat;
            public int Channels;
            public int SampleRate;
            public int BitsPerSample;
            public int BlockAlign;
        }

        internal static MixFormat ParseMixFormat(IntPtr ptr)
        {
            var res = new MixFormat();
            if (ptr == IntPtr.Zero) return res;
            ushort tag = (ushort)Marshal.ReadInt16(ptr, 0);
            ushort channels = (ushort)Marshal.ReadInt16(ptr, 2);
            int rate = Marshal.ReadInt32(ptr, 4);
            ushort blockAlign = (ushort)Marshal.ReadInt16(ptr, 12);
            ushort bits = (ushort)Marshal.ReadInt16(ptr, 14);
            ushort cbSize = (ushort)Marshal.ReadInt16(ptr, 16);

            bool isFloat = tag == 3;
            bool isPcm = tag == 1;
            if (tag == 0xFFFE && cbSize >= 22)
            {
                // WAVEFORMATEXTENSIBLE SubFormat GUID starts at offset 24
                int subTag = Marshal.ReadInt32(ptr, 24);
                isPcm = subTag == 1;
                isFloat = subTag == 3;
            }
            if (channels < 1 || channels > 16 || rate < 8000 || rate > 384000) return res;
            if (isFloat && bits != 32) return res;
            if (isPcm && bits != 16 && bits != 24 && bits != 32) return res;
            if (!isFloat && !isPcm) return res;

            res.Supported = true;
            res.IsFloat = isFloat;
            res.Channels = channels;
            res.SampleRate = rate;
            res.BitsPerSample = bits;
            res.BlockAlign = blockAlign > 0 ? blockAlign : (channels * (bits / 8));
            return res;
        }

        internal static byte[] BuildWav(byte[] pcm16Le)
        {
            if (pcm16Le == null) pcm16Le = new byte[0];
            int count = Math.Min(pcm16Le.Length, MaxPcmBytes);
            count -= count % 2;
            using (var ms = new MemoryStream(44 + count))
            {
                Voice.WriteHeader(ms, count);
                if (count > 0) ms.Write(pcm16Le, 0, count);
                return ms.ToArray();
            }
        }

        // Pure managed resampler + channel downmixer (unit-tested offline with synthetic float32/PCM16 buffers).
        internal sealed class MonoResampler
        {
            readonly double ratio;
            readonly short[] output;
            double acc;
            double sum;
            int sumCount;
            int written;

            public int Count { get { return written; } }

            public MonoResampler(int sourceRate, int targetRate, int capacitySamples)
            {
                if (sourceRate <= 0 || targetRate <= 0) throw new ArgumentOutOfRangeException("sourceRate");
                ratio = (double)sourceRate / targetRate;
                output = new short[Math.Max(1, capacitySamples)];
            }

            public void PushFloatStereoInterleaved(float[] interleaved, int channels)
            {
                if (interleaved == null || channels < 1) return;
                int frames = interleaved.Length / channels;
                for (int f = 0; f < frames && written < output.Length; f++)
                {
                    float mono = 0f;
                    int baseIdx = f * channels;
                    for (int c = 0; c < channels; c++) mono += interleaved[baseIdx + c];
                    PushMonoSample(mono / channels);
                }
            }

            public void PushFrames(IntPtr data, int frames, MixFormat fmt, bool silent, out float rms, out float peak)
            {
                rms = 0f;
                peak = 0f;
                if (frames <= 0 || written >= output.Length) return;
                if (silent || data == IntPtr.Zero)
                {
                    for (int i = 0; i < frames && written < output.Length; i++) PushMonoSample(0f);
                    return;
                }

                int totalBytes = frames * fmt.BlockAlign;
                byte[] raw = new byte[totalBytes];
                Marshal.Copy(data, raw, 0, totalBytes);
                int bytesPerSample = fmt.BitsPerSample / 8;
                double sq = 0;

                for (int f = 0; f < frames && written < output.Length; f++)
                {
                    int frameOffset = f * fmt.BlockAlign;
                    float mono = 0f;
                    for (int c = 0; c < fmt.Channels; c++)
                    {
                        int off = frameOffset + c * bytesPerSample;
                        float s = 0f;
                        if (fmt.IsFloat)
                        {
                            s = BitConverter.ToSingle(raw, off);
                            if (Single.IsNaN(s) || Single.IsInfinity(s)) s = 0f;
                        }
                        else if (fmt.BitsPerSample == 16)
                        {
                            s = BitConverter.ToInt16(raw, off) / 32768f;
                        }
                        else if (fmt.BitsPerSample == 32)
                        {
                            s = BitConverter.ToInt32(raw, off) / 2147483648f;
                        }
                        else if (fmt.BitsPerSample == 24)
                        {
                            int v = (raw[off] | (raw[off + 1] << 8) | ((sbyte)raw[off + 2] << 16));
                            s = v / 8388608f;
                        }
                        mono += s;
                    }
                    mono /= fmt.Channels;
                    float abs = Math.Abs(mono);
                    if (abs > peak) peak = abs;
                    sq += (double)mono * mono;
                    PushMonoSample(mono);
                }
                rms = (float)Math.Sqrt(sq / frames);
            }

            void PushMonoSample(float sample)
            {
                if (written >= output.Length) return;
                if (ratio <= 1.0001)
                {
                    while (acc < 1.0 && written < output.Length)
                    {
                        output[written++] = Quantize(sample);
                        acc += ratio;
                    }
                    acc -= 1.0;
                    return;
                }
                sum += sample;
                sumCount++;
                acc += 1.0;
                if (acc >= ratio)
                {
                    float avg = sumCount > 0 ? (float)(sum / sumCount) : sample;
                    output[written++] = Quantize(avg);
                    acc -= ratio;
                    sum = 0;
                    sumCount = 0;
                }
            }

            static short Quantize(float s)
            {
                if (s > 1f) s = 1f;
                else if (s < -1f) s = -1f;
                int v = (int)Math.Round(s * 32767.0);
                if (v > short.MaxValue) v = short.MaxValue;
                if (v < short.MinValue) v = short.MinValue;
                return (short)v;
            }

            public byte[] ToPcmBytes()
            {
                byte[] bytes = new byte[written * 2];
                Buffer.BlockCopy(output, 0, bytes, 0, bytes.Length);
                return bytes;
            }
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumeratorCom { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            [PreserveSig]
            int Initialize(int ShareMode, int StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
            int GetBufferSize(out uint pNumBufferFrames);
            int GetStreamLatency(out long phnsLatency);
            int GetCurrentPadding(out uint pNumPaddingFrames);
            int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig]
            int GetMixFormat(out IntPtr ppDeviceFormat);
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig]
            int Start();
            [PreserveSig]
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr eventHandle);
            [PreserveSig]
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            [PreserveSig]
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out int pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig]
            int ReleaseBuffer(uint NumFramesRead);
            [PreserveSig]
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }
    }
}
