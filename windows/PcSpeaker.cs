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

        // 方法顺序必须与 vtable 一致：Activate / OpenPropertyStore / GetId / GetState
        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            int OpenPropertyStore(int access, out IntPtr properties);
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            int GetState(out int state);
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

        // 一次绑定的采集上下文。默认播放设备被切换（耳机、HDMI、蓝牙）时整块重建，
        // 不能只换 IAudioClient——它已经绑死在旧端点上了。
        sealed class Capture
        {
            public string DeviceId;
            public IMMDevice Device;
            public IAudioClient Client;
            public IAudioCaptureClient Cap;
            public int Rate;
            public int Channels;
            public int Bits;
            public IntPtr MixFormat;
        }

        // 新连接写协议头时用；重建采集后格式可能变，所以单独放静态字段供连接线程读
        static int pushRate = 48000;
        static int pushChannels = 2;

        // 设备重建在后台线程做，主循环只负责换引用：
        // 采集主循环一旦被绑定设备的 COM 调用阻塞（实测 24~175 ms），推流就断，
        // 手机侧 40 ms 缓冲必然欠载、档位升到 120 ms，延迟白花花涨上去。
        static volatile Capture pendingCapture;
        static volatile int rebindState;   // 0 空闲 · 1 后台重建中 · 2 上次重建失败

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
            // 输出被关掉（父终端退出、管道断裂）时 Console.WriteLine 会抛 IOException。
            // 调用点散落在采集循环、接受连接这些关键线程里，一个日志异常就能把它们打死，
            // 所以这里吞掉所有异常，日志写不出去也绝不影响主流程。
            try
            {
                Console.WriteLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + msg);
            }
            catch (Exception) { }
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
        /// <summary>取当前默认播放设备的 ID。切换过程中的空窗、设备未就绪都会返回 null。</summary>
        static string DefaultDeviceId(IMMDeviceEnumerator en)
        {
            IMMDevice d = null;
            try
            {
                if (en.GetDefaultAudioEndpoint(eRender, eConsole, out d) != 0 || d == null) return null;
                string id = null;
                if (d.GetId(out id) != 0) return null;
                return id;
            }
            catch (Exception) { return null; }
            finally
            {
                if (d != null) { try { Marshal.ReleaseComObject(d); } catch (Exception) { } }
            }
        }

        /// <summary>绑定默认播放设备的环回采集并立即启动。失败返回 null，err 带原因。</summary>
        static Capture OpenCapture(IMMDeviceEnumerator en, int captureMs, out string err)
        {
            err = null;
            try
            {
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(eRender, eConsole, out dev) != 0 || dev == null)
                {
                    err = "找不到默认播放设备";
                    return null;
                }
                string devId = null;
                if (dev.GetId(out devId) != 0) devId = null;

                Guid iidClient = typeof(IAudioClient).GUID;
                object o;
                if (dev.Activate(ref iidClient, 1, IntPtr.Zero, out o) != 0 || o == null)
                {
                    err = "激活音频客户端失败";
                    return null;
                }
                var client = (IAudioClient)o;

                IntPtr pwfx;
                if (client.GetMixFormat(out pwfx) != 0)
                {
                    err = "取设备格式失败";
                    return null;
                }
                int channels = Marshal.ReadInt16(pwfx, 2);
                int rate = Marshal.ReadInt32(pwfx, 4);
                int bits = Marshal.ReadInt16(pwfx, 14);

                int initRet = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                        captureMs * 10000L, 0, pwfx, IntPtr.Zero);
                if (initRet != 0)
                {
                    // 指定值被设备拒绝时退回 100 ms
                    initRet = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                            REFTIMES_PER_SEC / 10, 0, pwfx, IntPtr.Zero);
                    if (initRet != 0)
                    {
                        err = "初始化环回采集失败，HRESULT 0x" + initRet.ToString("X8");
                        return null;
                    }
                    Log(string.Format("采集格式：{0} 声道 · {1} Hz · {2} bit · 缓冲 {3} ms（设备不接受 {4} ms，已退回）",
                        channels, rate, bits, 100, captureMs));
                }
                else
                {
                    Log(string.Format("采集格式：{0} 声道 · {1} Hz · {2} bit · 缓冲 {3} ms",
                        channels, rate, bits, captureMs));
                }

                long defPeriod, minPeriod, streamLatency;
                client.GetDevicePeriod(out defPeriod, out minPeriod);
                client.GetStreamLatency(out streamLatency);
                Log(string.Format("设备周期：默认 {0:N1} ms · 最小 {1:N1} ms · 流延迟 {2:N1} ms",
                    defPeriod / 10000.0, minPeriod / 10000.0, streamLatency / 10000.0));

                Guid iidCap = typeof(IAudioCaptureClient).GUID;
                object ocap;
                if (client.GetService(ref iidCap, out ocap) != 0 || ocap == null)
                {
                    err = "获取采集接口失败";
                    return null;
                }

                if (client.Start() != 0)
                {
                    err = "启动采集失败";
                    return null;
                }

                return new Capture
                {
                    DeviceId = devId,
                    Device = dev,
                    Client = client,
                    Cap = (IAudioCaptureClient)ocap,
                    Rate = rate,
                    Channels = channels,
                    Bits = bits,
                    MixFormat = pwfx,
                };
            }
            catch (Exception ex)
            {
                err = ex.GetType().Name + " " + ex.Message;
                return null;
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
            Capture cap = null;
            string err;
            // 开机时设备可能还没就绪，重试几次再放弃
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                cap = OpenCapture(en, captureMs, out err);
                if (cap != null) break;
                Log("绑定采集失败（第 " + attempt + " 次）：" + err);
                Thread.Sleep(200);
            }
            if (cap == null)
            {
                Log("无法绑定默认播放设备的环回采集，退出");
                return 1;
            }
            Log("已绑定默认播放设备" + (cap.DeviceId == null ? "" : "：" + cap.DeviceId));
            int rate = cap.Rate;
            int channels = cap.Channels;
            int bits = cap.Bits;
            pushRate = rate;
            pushChannels = channels;

            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start(8);
            Log("等待手机连接 127.0.0.1:" + port);

            var acceptThread = new Thread(() =>
            {
                while (true)
                {
                    TcpClient tcp;
                    try { tcp = listener.AcceptTcpClient(); }
                    catch (ObjectDisposedException) { return; }   // 监听器被释放，正常收工
                    catch (Exception ex)
                    {
                        // 监听套接字本身没坏就不能退出。一次意外错误（对端重置、adb 重连）之后
                        // 必须继续接受新连接，否则进程还活着、端口还在 Listen、连接也能三次握手，
                        // 但再没有任何人 accept，表现就是"看着在跑，实际一个字节都不出"。
                        Log("接受连接出错：" + ex.GetType().Name + " " + ex.Message + "，稍后继续");
                        try { Thread.Sleep(200); } catch (Exception) { }
                        continue;
                    }
                    tcp.NoDelay = true;
                    var c = new Client { Tcp = tcp, Stream = tcp.GetStream() };
                    try
                    {
                        // 头部一律用网络字节序（大端），手机端按 DataInputStream 读
                        // 读静态字段：重建采集后采样格式可能已经变了，新连接要用最新的
                        int hRate = Volatile.Read(ref pushRate);
                        int hChannels = Volatile.Read(ref pushChannels);
                        var header = new byte[8];
                        header[0] = (byte)(hRate >> 24);
                        header[1] = (byte)(hRate >> 16);
                        header[2] = (byte)(hRate >> 8);
                        header[3] = (byte)hRate;
                        header[4] = (byte)(hChannels >> 8);
                        header[5] = (byte)hChannels;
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
                    string who = "?";
                    try { who = tcp.Client.RemoteEndPoint.ToString(); } catch (Exception) { }
                    Log("手机已连接：" + who);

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

            Log("开始采集，Ctrl+C 结束");
            Log("提示：在本窗口输入 beep 回车，音频流里会注入一段测试音并报告端到端延迟");
            Log("提示：电脑切换默认输出设备（耳机、HDMI、蓝牙）后会自动重新绑定采集，无需重启");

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
            DateTime lastDevCheck = DateTime.Now;
            DateTime nextRebindAt = DateTime.MinValue;   // 重建失败后的退避时间点
            bool capDown = false;                        // 旧采集接口已失效，等后台重建完成
            Action report = null;
            Action<byte[], int> deliver = null;
            Action startRebind = null;
            Action applyPending = null;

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

            // 默认播放设备变了（切耳机、切 HDMI、拔插、蓝牙连上）或旧采集接口失效时整块重建。
            // 绑定 COM 的动作放后台线程，主循环在这期间继续补数字静音——推流不断，手机侧不掉档。
            startRebind = () =>
            {
                // 已在重建中、或已有一个待应用的 Capture 时不再重复绑定，免得覆盖掉泄漏 COM 对象
                if (rebindState == 1 || pendingCapture != null) return;
                rebindState = 1;
                // 立刻进入补静音状态，不等 100 ms 判据
                lastCaptureAt = DateTime.Now.AddMilliseconds(-1000);
                silenceActive = false;

                var t = new Thread(() =>
                {
                    Capture nc = null;
                    string rerr = null;
                    for (int attempt = 1; attempt <= 5; attempt++)
                    {
                        nc = OpenCapture(en, captureMs, out rerr);
                        if (nc != null) break;
                        Log("重新绑定失败（第 " + attempt + " 次）：" + rerr);
                        Thread.Sleep(200);
                    }
                    if (nc == null)
                    {
                        Log("重新绑定未成功，2 秒后再试");
                        rebindState = 2;
                        return;
                    }
                    pendingCapture = nc;
                    rebindState = 0;
                });
                t.IsBackground = true;
                t.Start();
            };

            // 换引用只在主循环线程做，rate/channels/pcm16 这些状态就只有一个写入方
            applyPending = () =>
            {
                var nc = pendingCapture;
                if (nc == null) return;
                pendingCapture = null;
                nextRebindAt = DateTime.MinValue;

                bool sameFormat = nc.Rate == rate && nc.Channels == channels;

                try { cap.Client.Stop(); } catch (Exception) { }
                try { Marshal.ReleaseComObject(cap.Cap); } catch (Exception) { }
                try { Marshal.ReleaseComObject(cap.Client); } catch (Exception) { }
                try { Marshal.ReleaseComObject(cap.Device); } catch (Exception) { }

                cap = nc;
                capDown = false;
                rate = nc.Rate;
                channels = nc.Channels;
                bits = nc.Bits;
                pushRate = rate;
                pushChannels = channels;
                toneSampleRate = rate;
                toneChannels = channels;

                // 旧缓冲按旧格式算的，长度/声道都不一定对，直接丢弃
                pcm16 = new byte[0];
                lagSumMs = 0;
                lagMaxMs = 0;
                lagCount = 0;

                if (!sameFormat)
                {
                    lock (ClientsLock)
                    {
                        for (int i = 0; i < Clients.Count; i++)
                        {
                            try { Clients[i].Tcp.Close(); } catch (Exception) { }
                        }
                        Clients.Clear();
                    }
                    Log(string.Format("采样格式已变（{0} Hz · {1} 声道），已断开手机，等待其按新格式重连", rate, channels));
                    // 格式变了补静音的帧速率也得重算，锚点全部重启
                    silence = null;
                    silenceActive = false;
                    lastCaptureAt = DateTime.Now;
                }
                else
                {
                    // 同格式：静音补帧的锚点接着上一段继续走，切换空窗被数字静音填住
                    silenceActive = false;
                    lastCaptureAt = DateTime.Now.AddMilliseconds(-500);
                }
                Log(string.Format("采集已重新绑定：{0} Hz · {1} 声道 · {2} bit", rate, channels, bits));
            };

            while (true)
            {
                applyPending();

                if (rebindState == 2)
                {
                    rebindState = 0;
                    nextRebindAt = DateTime.Now.AddSeconds(2);
                }

                // 默认播放设备被切换后，旧端点上的环回客户端再也收不到声音（还会被静音补帧伪装成"有流"），
                // 所以主动比对端点 ID，变了就整块重建。
                if (!capDown && rebindState == 0 && pendingCapture == null
                    && DateTime.Now >= nextRebindAt
                    && (DateTime.Now - lastDevCheck).TotalMilliseconds >= 200)
                {
                    lastDevCheck = DateTime.Now;
                    string curId = DefaultDeviceId(en);
                    if (curId != null && cap.DeviceId != null && curId != cap.DeviceId)
                    {
                        Log("默认播放设备已切换，重新绑定采集");
                        startRebind();
                    }
                }

                int packet = 0;
                if (!capDown)
                {
                    int gnp = cap.Cap.GetNextPacketSize(out packet);
                    if (gnp != 0)
                    {
                        // 设备被移除/失效（AUDCLNT_E_DEVICE_INVALIDATED 等），旧接口不能再碰
                        Log("采集接口已失效，HRESULT 0x" + gnp.ToString("X8") + "，重新绑定");
                        capDown = true;
                        packet = 0;
                        startRebind();
                    }
                }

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

                bool capBroken = false;
                while (packet > 0)
                {
                    IntPtr data;
                    int frames, flags;
                    long devPos, qpc;
                    int gb = cap.Cap.GetBuffer(out data, out frames, out flags, out devPos, out qpc);
                    if (gb != 0)
                    {
                        Log("取采样子缓冲失败，HRESULT 0x" + gb.ToString("X8"));
                        capBroken = true;
                        break;
                    }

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

                    cap.Cap.ReleaseBuffer(frames);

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

                    cap.Cap.GetNextPacketSize(out packet);
                }

                if (capBroken)
                {
                    capDown = true;
                    startRebind();
                    continue;
                }

                if ((DateTime.Now - lastReport).TotalSeconds >= 10) report();
            }
            return 0;
        }
    }
}
