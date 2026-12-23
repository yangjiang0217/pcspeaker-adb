using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace PcSpeaker
{
    /// <summary>
    /// 电脑端：WASAPI 环回采集默认输出设备，转成 PCM16 后通过 TCP 推给手机。
    /// 协议：连接后先发 8 字节头（u32 采样率、u16 声道、u16 格式=1），随后连续 PCM16。
    /// </summary>
    public static class Program
    {
        const int eRender = 0, eConsole = 0;
        const int AUDCLNT_SHAREMODE_SHARED = 0;
        const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        const long REFTIMES_PER_SEC = 10000000;

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumeratorComObject { }

        // Windows 默认定时器精度是 15.6 ms，Thread.Sleep(1) 会被放大到一整个时钟周期。
        // 提高精度后 Sleep(1) 才真的是 1 ms 量级，补静音的节奏和采集轮询才准。
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint period);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint period);

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
            int GetBufferSize(out int frames);
            int GetStreamLatency(out long latency);
            int GetCurrentPadding(out int padding);
            int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            int GetMixFormat(out IntPtr format);
            int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            int Start();
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr h);
            int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long qpcPosition);
            int ReleaseBuffer(int frames);
            int GetNextPacketSize(out int frames);
        }

        sealed class Client
        {
            public TcpClient Tcp;
            public NetworkStream Stream;
        }

        static readonly List<Client> Clients = new List<Client>();
        static readonly object ClientsLock = new object();

        // 延迟自测：音频流里注入一段 1 kHz 测试音，手机端播出后回执，据此算端到端延迟
        static readonly object ToneLock = new object();
        static volatile bool toneRequested;
        static int toneZeroLeft;
        static int toneToneLeft;
        static int toneToneTotal;
        static DateTime toneInjectedAt = DateTime.MinValue;
        static DateTime toneWriteDoneAt = DateTime.MinValue;   // 测试音第一个采样被写进 socket 的时刻
        static int toneSampleRate = 48000;
        static int toneChannels = 2;

        static void Log(string msg)
        {
            Console.WriteLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + msg);
        }

        /// <summary>把排队中的测试音混进这一段 PCM16（覆盖原采样）。先 150 ms 数字静音，再 200 ms 1 kHz 高幅音。</summary>
        static void InjectTone(byte[] pcm, int bytes)
        {
            if (toneZeroLeft <= 0 && toneToneLeft <= 0) return;
            int frames = bytes / (toneChannels * 2);
            double step = 2.0 * Math.PI * 1000.0 / toneSampleRate;
            for (int f = 0; f < frames; f++)
            {
                short v = 0;
                if (toneZeroLeft > 0)
                {
                    toneZeroLeft--;
                }
                else if (toneToneLeft > 0)
                {
                    int done = toneToneTotal - toneToneLeft;
                    v = (short)(Math.Sin(done * step) * 20000);
                    toneToneLeft--;
                }
                else
                {
                    break;
                }
                for (int c = 0; c < toneChannels; c++)
                {
                    int pos = (f * toneChannels + c) * 2;
                    pcm[pos] = (byte)(v & 0xFF);
                    pcm[pos + 1] = (byte)((v >> 8) & 0xFF);
                }
            }
        }
        public static int Main(string[] args)
        {
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
            catch (Exception) { }
            try { timeBeginPeriod(1); } catch (Exception) { }
            int port = 7000;
            if (args.Length > 0) int.TryParse(args[0], out port);
            int captureMs = 20;
            if (args.Length > 1) int.TryParse(args[1], out captureMs);
            if (captureMs < 10) captureMs = 10;
            if (captureMs > 500) captureMs = 500;

            var en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
            IMMDevice dev;
            if (en.GetDefaultAudioEndpoint(eRender, eConsole, out dev) != 0)
            {
                Log("找不到默认播放设备");
                return 1;
            }
            Guid iidClient = typeof(IAudioClient).GUID;
            object o;
            if (dev.Activate(ref iidClient, 1, IntPtr.Zero, out o) != 0)
            {
                Log("激活音频客户端失败");
                return 1;
            }
            var client = (IAudioClient)o;

            IntPtr pwfx;
            if (client.GetMixFormat(out pwfx) != 0)
            {
                Log("取设备格式失败");
                return 1;
            }
            int channels = Marshal.ReadInt16(pwfx, 2);
            int rate = Marshal.ReadInt32(pwfx, 4);
            int bits = Marshal.ReadInt16(pwfx, 14);
            Log(string.Format("采集格式：{0} 声道 · {1} Hz · {2} bit", channels, rate, bits));

            int initRet = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                    captureMs * 10000L, 0, pwfx, IntPtr.Zero);
            if (initRet != 0)
            {
                // 指定值被设备拒绝时退回 100 ms
                initRet = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                        REFTIMES_PER_SEC / 10, 0, pwfx, IntPtr.Zero);
                if (initRet != 0)
                {
                    Log("初始化环回采集失败");
                    return 1;
                }
                Log("设备不接受 " + captureMs + " ms 采集缓冲，已退回 100 ms");
            }
            else
            {
                Log("采集缓冲：" + captureMs + " ms");
            }

            long defPeriod, minPeriod, streamLatency;
            client.GetDevicePeriod(out defPeriod, out minPeriod);
            client.GetStreamLatency(out streamLatency);
            Log(string.Format("设备周期：默认 {0:N1} ms · 最小 {1:N1} ms · 流延迟 {2:N1} ms",
                defPeriod / 10000.0, minPeriod / 10000.0, streamLatency / 10000.0));

            Guid iidCap = typeof(IAudioCaptureClient).GUID;
            object ocap;
            if (client.GetService(ref iidCap, out ocap) != 0)
            {
                Log("获取采集接口失败");
                return 1;
            }
            var cap = (IAudioCaptureClient)ocap;

            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start(8);
            Log("等待手机连接 127.0.0.1:" + port);

            var acceptThread = new Thread(() =>
            {
                while (true)
                {
                    TcpClient tcp;
                    try { tcp = listener.AcceptTcpClient(); }
                    catch (Exception) { return; }
                    tcp.NoDelay = true;
                    var c = new Client { Tcp = tcp, Stream = tcp.GetStream() };
                    try
                    {
                        // 头部一律用网络字节序（大端），手机端按 DataInputStream 读
                        var header = new byte[8];
                        header[0] = (byte)(rate >> 24);
                        header[1] = (byte)(rate >> 16);
                        header[2] = (byte)(rate >> 8);
                        header[3] = (byte)rate;
                        header[4] = (byte)(channels >> 8);
                        header[5] = (byte)channels;
                        header[6] = 0;
                        header[7] = 1;   // 1 = PCM16
                        c.Stream.Write(header, 0, header.Length);
                    }
                    catch (Exception)
                    {
                        try { tcp.Close(); } catch { }
                        continue;
                    }
                    lock (ClientsLock) Clients.Add(c);
                    Log("手机已连接：" + tcp.Client.RemoteEndPoint);

                    // 同一条连接上读手机回执：收到 TONE 说明测试音已经从手机扬声器出去了
                    var ackThread = new Thread(() =>
                    {
                        var ack = new byte[4];
                        try
                        {
                            while (true)
                            {
                                int got = 0;
                                while (got < 4)
                                {
                                    int r = c.Stream.Read(ack, got, 4 - got);
                                    if (r <= 0) return;
                                    got += r;
                                }
                                var injected = toneInjectedAt;
                                double ms = injected == DateTime.MinValue ? -1
                                        : (DateTime.Now - injected).TotalMilliseconds - 150.0;   // 扣掉前导 150 ms 静音
                                if (ack[0] == 'S' && ack[1] == 'Y' && ack[2] == 'N' && ack[3] == 'C' && ms >= 0 && ms < 3000)
                                {
                                    double net = toneWriteDoneAt == DateTime.MinValue ? -1 : (DateTime.Now - toneWriteDoneAt).TotalMilliseconds;
                                    Log(string.Format("传输+检测：{0:N0} ms（注入 → 手机识别）；其中写盘 → 手机读到 {1:N0} ms", ms, net));
                                }
                                else if (ack[0] == 'T' && ack[1] == 'O' && ack[2] == 'N' && ack[3] == 'E' && ms >= 0 && ms < 3000)
                                    Log(string.Format("端到端延迟实测：{0:N0} ms（注入 → 手机播出）", ms));
                            }
                        }
                        catch (Exception) { }
                    });
                    ackThread.IsBackground = true;
                    ackThread.Start();
                }
            });
            acceptThread.IsBackground = true;
            acceptThread.Start();

            if (client.Start() != 0)
            {
                Log("启动采集失败");
                return 1;
            }
            Log("开始采集，Ctrl+C 结束");
            Log("提示：在本窗口输入 beep 回车，音频流里会注入一段测试音并报告端到端延迟");

            toneSampleRate = rate;
            toneChannels = channels;
            var stdinThread = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        string line = Console.ReadLine();
                        if (line == null) return;
                        if (line.Trim().Equals("beep", StringComparison.OrdinalIgnoreCase))
                        {
                            lock (ToneLock) { toneRequested = true; }
                            Log("已排队一段测试音，等待注入");
                        }
                    }
                }
                catch (Exception) { }
            });
            stdinThread.IsBackground = true;
            stdinThread.Start();

            // 自测模式：PcSpeaker.exe 7000 20 selftest —— 每 3 秒自动注入一次测试音并打印延迟
            if (args.Length > 2 && args[2].Equals("selftest", StringComparison.OrdinalIgnoreCase))
            {
                Log("自测模式：每 3 秒注入一次测试音，观察端到端延迟");
                var st = new Thread(() =>
                {
                    while (true)
                    {
                        Thread.Sleep(3000);
                        int online;
                        lock (ClientsLock) online = Clients.Count;
                        if (online > 0) lock (ToneLock) { toneRequested = true; }
                    }
                });
                st.IsBackground = true;
                st.Start();
            }

            byte[] pcm16 = new byte[0];
            float[] floats = new float[0];
            long totalBytes = 0;
            long lastBytes = 0;
            DateTime lastReport = DateTime.Now;
            double lagSumMs = 0, lagMaxMs = 0;
            int lagCount = 0;
            int segPeak = 0;
            byte[] silence = null;
            DateTime lastDeliver = DateTime.Now;
            var silenceClock = Stopwatch.StartNew();
            DateTime lastCaptureAt = DateTime.Now;
            long silenceSentFrames = 0;
            bool silenceActive = false;
            Action report = null;
            Action<byte[], int> deliver = null;

            // 把一段 PCM16 注入测试音后排给所有已连接的手机
            deliver = (pcm, n) =>
            {
                int online;
                lock (ClientsLock) online = Clients.Count;
                lock (ToneLock)
                {
                    if (toneRequested && online > 0 && toneZeroLeft <= 0 && toneToneLeft <= 0)
                    {
                        toneZeroLeft = toneSampleRate * 15 / 100;    // 150 ms 静音
                        toneToneTotal = toneSampleRate * 2 / 10;     // 200 ms 1 kHz
                        toneToneLeft = toneToneTotal;
                        toneRequested = false;
                        toneInjectedAt = DateTime.Now;
                        toneWriteDoneAt = DateTime.MinValue;
                        Log("注入测试音：150 ms 静音 + 200 ms 1 kHz");
                    }
                }

                InjectTone(pcm, n);

                lock (ClientsLock)
                {
                    for (int i = Clients.Count - 1; i >= 0; i--)
                    {
                        var c = Clients[i];
                        try
                        {
                            bool toneStarting = toneToneLeft > 0 && toneZeroLeft == 0 && toneWriteDoneAt == DateTime.MinValue;
                            c.Stream.Write(pcm, 0, n);
                            if (toneStarting) toneWriteDoneAt = DateTime.Now;
                            totalBytes += n;
                        }
                        catch (Exception ex)
                        {
                            try { c.Tcp.Close(); } catch { }
                            Clients.RemoveAt(i);
                            Log("手机断开：" + ex.GetType().Name + " " + ex.Message);
                        }
                    }
                }
                lastDeliver = DateTime.Now;
            };

            report = () =>
            {
                double secs = (DateTime.Now - lastReport).TotalSeconds;
                long delta = totalBytes - lastBytes;
                lastReport = DateTime.Now;
                lastBytes = totalBytes;
                int n;
                lock (ClientsLock) n = Clients.Count;
                Log(string.Format("已推送 {0:N1} MB · 本段速率 {1:N0} KB/s · 在线手机 {2} 台 · 采集峰值 {3:N0}",
                    totalBytes / 1048576.0, delta / secs / 1024.0, n, segPeak));
                segPeak = 0;
                if (lagCount > 0)
                {
                    Log(string.Format("采集滞后：平均 {0:N1} ms · 峰值 {1:N1} ms",
                        lagSumMs / lagCount, lagMaxMs));
                    lagSumMs = 0;
                    lagMaxMs = 0;
                    lagCount = 0;
                }
            };

            while (true)
            {
                int packet;
                if (cap.GetNextPacketSize(out packet) != 0) break;
                if (packet == 0)
                {
                    Thread.Sleep(1);
                    int online;
                    lock (ClientsLock) online = Clients.Count;
                    // 电脑上没有声音在放时，环回采集不给任何数据包。这时主动补等长的数字静音，
                    // 保证推流一直是实时节奏——否则手机侧会饿死，测试音也无处可注入。
                    // 用绝对时间锚点算"此刻应该已经发了多少帧"，不做逐次取整，避免累积误差。
                    // 只有"确实很久没有采集数据"才算静音。采集包之间的正常间隙不能补，
                    // 否则会和真实音频叠加，推流速率超过实时，手机端只能不停排空丢弃。
                    if (online > 0 && (DateTime.Now - lastCaptureAt).TotalMilliseconds > 100)
                    {
                        if (!silenceActive)
                        {
                            silenceClock.Restart();
                            silenceSentFrames = 0;
                            silenceActive = true;
                        }
                        long target = (long)(silenceClock.Elapsed.TotalSeconds * rate);
                        long due = target - silenceSentFrames;
                        if (due > rate / 5) due = rate / 5;      // 卡顿后最多补 200 ms
                        if (due > 0)
                        {
                            int bytes = (int)due * channels * 2;
                            if (silence == null || silence.Length < bytes) silence = new byte[bytes];
                            Array.Clear(silence, 0, bytes);
                            deliver(silence, bytes);
                            silenceSentFrames += due;
                        }
                    }
                    if ((DateTime.Now - lastReport).TotalSeconds >= 10) report();
                    continue;
                }

                while (packet > 0)
                {
                    IntPtr data;
                    int frames, flags;
                    long devPos, qpc;
                    if (cap.GetBuffer(out data, out frames, out flags, out devPos, out qpc) != 0) break;

                    int sampleCount = frames * channels;
                    int needBytes = sampleCount * 2;
                    if (pcm16.Length < needBytes) pcm16 = new byte[needBytes];

                    bool silent = (flags & 0x2) != 0 || data == IntPtr.Zero;
                    if (silent)
                    {
                        Array.Clear(pcm16, 0, needBytes);
                    }
                    else if (bits == 32)
                    {
                        if (floats.Length < sampleCount) floats = new float[sampleCount];
                        Marshal.Copy(data, floats, 0, sampleCount);
                        for (int i = 0; i < sampleCount; i++)
                        {
                            float f = floats[i];
                            if (f > 1f) f = 1f;
                            else if (f < -1f) f = -1f;
                            short v = (short)(f * 32767f);
                            pcm16[i * 2] = (byte)(v & 0xFF);
                            pcm16[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
                        }
                    }
                    else if (bits == 16)
                    {
                        Marshal.Copy(data, pcm16, 0, needBytes);
                    }
                    else
                    {
                        Array.Clear(pcm16, 0, needBytes);
                    }

                    cap.ReleaseBuffer(frames);

                    for (int i = 0; i + 1 < needBytes; i += 2)
                    {
                        int v = (short)(pcm16[i] | (pcm16[i + 1] << 8));
                        if (v < 0) v = -v;
                        if (v > segPeak) segPeak = v;
                    }

                    // qpc 是这批采样被采集到的时刻（100ns），与当前时间之差就是采集侧滞后
                    if (qpc > 0)
                    {
                        // qpc 是 QPC 计数（不是 DateTime.Ticks），必须用 Stopwatch 同一时基换算
                        double lagMs = (Stopwatch.GetTimestamp() - qpc) * 1000.0 / Stopwatch.Frequency;
                        if (lagMs >= 0 && lagMs < 5000)
                        {
                            lagSumMs += lagMs;
                            if (lagMs > lagMaxMs) lagMaxMs = lagMs;
                            lagCount++;
                        }
                    }

                    lastCaptureAt = DateTime.Now;
                    deliver(pcm16, needBytes);
                    silenceActive = false;   // 有真实音频了，静音补帧的锚点下次重新开始

                    cap.GetNextPacketSize(out packet);
                }

                if ((DateTime.Now - lastReport).TotalSeconds >= 10) report();
            }
            return 0;
        }
    }
}
