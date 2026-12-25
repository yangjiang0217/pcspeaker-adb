package com.doubao.pcspeaker;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.Service;
import android.content.Intent;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.os.IBinder;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.net.InetSocketAddress;
import java.net.Socket;

/**
 * 从前置的 adb 隧道（本机 127.0.0.1:7000）接收 PCM16 并播放。
 * 协议：连接后先收 8 字节头（u32 采样率、u16 声道数、u16 格式=1），随后是连续的 PCM16 数据。
 */
public class PcSpeakerService extends Service {
    public static volatile String status = "正在连接电脑…";
    public static volatile String detail = "";

    private static final int PORT = 7000;

    /**
     * 单次读超时。正常流每 10 毫秒就有一块 PCM，超过这个时长还读不到数据，
     * 只可能是对端已经不推了（进程被杀、adb 反向映射失效），而 TCP 未必收到 FIN。
     * 不设超时的话读会永久阻塞，线程再也回不到重连逻辑上，界面就冻在断开那一刻。
     */
    private static final int READ_TIMEOUT_MS = 3000;

    /** 事件日志：连接、断开、排空、起播这类一次性事件。 */
    private static final int EVENT_CAPACITY = 800;
    private static final String[] EVENT_RING = new String[EVENT_CAPACITY];
    private static long eventSeq = 0;

    /** 周期统计：一行一个时间点，界面上按列展示（不再每行重复字段名）。 */
    private static final int STAT_CAPACITY = 360;          // 10 秒一条，约 1 小时
    private static final String[][] STAT_RING = new String[STAT_CAPACITY][];
    private static long statSeq = 0;

    private static final Object LOG_LOCK = new Object();
    private static final java.text.SimpleDateFormat TS =
            new java.text.SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSS", java.util.Locale.CHINA);
    private static final java.text.SimpleDateFormat HMS =
            new java.text.SimpleDateFormat("HH:mm:ss", java.util.Locale.CHINA);

    private Thread worker;
    private volatile boolean running = true;
    private AudioTrack track;

    /** 追加一条带年月日时分秒毫秒的事件日志。 */
    public static void addLog(String msg) {
        String line = "[" + TS.format(new java.util.Date()) + "] " + msg;
        synchronized (LOG_LOCK) {
            EVENT_RING[(int) (eventSeq % EVENT_CAPACITY)] = line;
            eventSeq++;
        }
        android.util.Log.i("pcspeaker", msg);
    }

    /**
     * 追加一条周期统计。字段按列拆开存，界面直接按列渲染，不必每行重复"缓冲积压""欠载"这些字样。
     * 列顺序：时间 / 已接收MB / 速率KB/s / 积压÷上限ms / 偏差ms / 欠载 / 峰值
     */
    public static void addStat(double recvMb, double kbps, double backlogMs, double bufMs,
                               double driftMs, int underrun, int peak) {
        // 偏差列：0 不显示符号，用空格占住符号位，保证整列等宽、右对齐时不错位
        String drift;
        if (driftMs > -0.5 && driftMs < 0.5) drift = " 0";
        else drift = String.format(java.util.Locale.CHINA, "%+.0f", driftMs);
        String[] row = new String[] {
                HMS.format(new java.util.Date()),
                String.format(java.util.Locale.CHINA, "%.1f", recvMb),
                String.format(java.util.Locale.CHINA, "%.0f", kbps),
                String.format(java.util.Locale.CHINA, "%.0f/%.0f", backlogMs, bufMs),
                drift,
                String.valueOf(underrun),
                String.valueOf(peak)
        };
        synchronized (LOG_LOCK) {
            STAT_RING[(int) (statSeq % STAT_CAPACITY)] = row;
            statSeq++;
        }
        android.util.Log.i("pcspeaker", "统计 " + row[0] + " 收 " + row[1] + " MB · " + row[2] + " KB/s · 积压 "
                + row[3] + " ms · 偏差 " + row[4] + " ms · 欠载 " + row[5] + " · 峰值 " + row[6]);
    }

    public static long getLogSeq() {
        synchronized (LOG_LOCK) {
            return eventSeq;
        }
    }

    /** 事件环形缓冲能保留的最大条数，界面据此判断自己是否落后太多。 */
    public static int getLogCapacity() {
        return EVENT_CAPACITY;
    }

    /**
     * 取序号 [from, eventSeq) 之间的事件条目。
     * 环形缓冲覆盖不到的老条目不再返回，调用方应自己清空重来。
     */
    public static java.util.List<String> getLogsSince(long from) {
        synchronized (LOG_LOCK) {
            long first = Math.max(from, eventSeq - EVENT_CAPACITY);
            if (first < 0) first = 0;
            int count = (int) (eventSeq - first);
            java.util.ArrayList<String> out = new java.util.ArrayList<>(count);
            for (long s = first; s < eventSeq; s++) out.add(EVENT_RING[(int) (s % EVENT_CAPACITY)]);
            return out;
        }
    }

    public static long getStatSeq() {
        synchronized (LOG_LOCK) {
            return statSeq;
        }
    }

    public static int getStatCapacity() {
        return STAT_CAPACITY;
    }

    /** 取序号 [from, statSeq) 之间的统计行，每行 8 个字段。 */
    public static java.util.List<String[]> getStatsSince(long from) {
        synchronized (LOG_LOCK) {
            long first = Math.max(from, statSeq - STAT_CAPACITY);
            if (first < 0) first = 0;
            java.util.ArrayList<String[]> out = new java.util.ArrayList<>((int) (statSeq - first));
            for (long s = first; s < statSeq; s++) out.add(STAT_RING[(int) (s % STAT_CAPACITY)]);
            return out;
        }
    }

    @Override
    public void onCreate() {
        super.onCreate();
        NotificationManager nm = getSystemService(NotificationManager.class);
        NotificationChannel ch = new NotificationChannel("pcspeaker", "手机当音箱", NotificationManager.IMPORTANCE_LOW);
        nm.createNotificationChannel(ch);
        Notification n = new Notification.Builder(this, "pcspeaker")
                .setContentTitle("手机当音箱")
                .setContentText("正在接收电脑音频")
                .setSmallIcon(statIcon())
                .setOngoing(true)
                .build();
        startForeground(1, n);
        addLog("服务启动，目标 127.0.0.1:" + PORT + "（需先在电脑上执行 adb reverse tcp:7000 tcp:7000）");

        worker = new Thread(this::loop, "pcm-player");
        worker.start();
    }

    /** 通知小图标：手工出包没有 R 类，按资源名查 id；查不到就退回系统播放图标。 */
    private int statIcon() {
        int id = getResources().getIdentifier("ic_stat_speaker", "drawable", getPackageName());
        return id != 0 ? id : android.R.drawable.ic_media_play;
    }

    private void setStatus(String s, String d) {
        status = s;
        detail = d == null ? "" : d;
        NotificationManager nm = getSystemService(NotificationManager.class);
        Notification n = new Notification.Builder(this, "pcspeaker")
                .setContentTitle("手机当音箱")
                .setContentText(s)
                .setSmallIcon(statIcon())
                .setOngoing(true)
                .build();
        nm.notify(1, n);
    }

    private void loop() {
        // 手机被其他重活（录屏、编码、游戏）挤占时，普通优先级线程一旦被挂起几十毫秒，
        // 播放缓冲就会被播放头追上，听感就是卡一下、带杂音。提到音频紧急优先级能明显减少这种情况。
        try {
            android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO);
        } catch (Throwable ignored) { }
        int failStreak = 0;   // 连续失败次数：链路长期不通时给重连日志降频，避免把事件表刷满
        while (running) {
            Socket s = null;
            // 链路长期不通时每秒一对"正在连接/连接中断"会在几分钟内把事件表（800 条）刷满，
            // 把真正的中断原因挤出去。前三次逐条记，之后每十次记一条。
            boolean verbose = failStreak < 3 || failStreak % 10 == 0;
            try {
                if (verbose) addLog("正在连接 127.0.0.1:" + PORT + " …");
                s = new Socket();
                s.connect(new InetSocketAddress("127.0.0.1", PORT), 3000);
                s.setTcpNoDelay(true);
                s.setSoTimeout(READ_TIMEOUT_MS);
                s.setReceiveBufferSize(512 * 1024);
                addLog("TCP 已连接：" + s.getLocalAddress().getHostAddress() + ":" + s.getLocalPort()
                        + " → " + s.getRemoteSocketAddress());
                failStreak = 0;
                DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 65536));

                int rate = in.readInt();
                int channels = in.readUnsignedShort();
                int fmt = in.readUnsignedShort();
                addLog("收到协议头：" + rate + " Hz · " + channels + " 声道 · 格式 " + fmt + "（1=PCM16）");
                if (rate <= 0 || channels <= 0) throw new IllegalStateException("头部无效");

                int channelMask = channels == 1 ? AudioFormat.CHANNEL_OUT_MONO : AudioFormat.CHANNEL_OUT_STEREO;
                int minBuf = AudioTrack.getMinBufferSize(rate, channelMask, AudioFormat.ENCODING_PCM_16BIT);
                // 三档抗抖动参数。第 0 档是平时用的低延迟档；一旦统计周期里出现欠载，
                // 逐级加厚"播放缓冲 + socket 保留量"来吸收调度抖动，代价是延迟变大，
                // 连续三个统计周期（约 30 秒）不再欠载就降回来。
                final int[] profBuf = { Math.max(minBuf / 2, 2048), minBuf, minBuf * 3 / 2 };
                final int[] profKeepMs = { 30, 40, 50 };
                int prof = 0;
                int bufSize = profBuf[prof];
                AudioTrack t = buildTrack(rate, channels, channelMask, bufSize);
                if (t == null) {
                    bufSize = minBuf;
                    t = buildTrack(rate, channels, channelMask, bufSize);
                }
                if (t == null) throw new IllegalStateException("AudioTrack 创建失败");
                track = t;
                addLog("AudioTrack 就绪：缓冲 " + bufSize + " 字节（设备最小 " + minBuf
                        + "，约 " + Math.round(bufSize * 1000.0 / (rate * channels * 2)) + " ms）· 保留 "
                        + profKeepMs[prof] + " ms");
                setStatus("已连接，正在播放", rate + " Hz · " + channels + " 声道 · PCM16");

                // 小读块：既能压低传输侧排队，也让测试音起音检测的粒度足够细（1920 字节 = 10 ms）
                byte[] buf = new byte[1920];
                long total = 0;
                long lastReportBytes = 0;
                long lastReportMs = System.currentTimeMillis();
                boolean first = true;
                boolean started = false;
                long fed = 0;         // 当前这个 AudioTrack 建好之后喂进去的字节
                long headBase = 0;    // 当前 AudioTrack 起点对应的 total，换档后播放头会归零
                long lastOnsetMs = 0;
                int segPeak = 0;
                int zeroRun = 0;   // 跨读块累计的数字静音长度，注入的 150 ms 静音会跨多个块
                final java.io.OutputStream ackOut = s.getOutputStream();
                long dropped = 0;
                long lastDropLogMs = 0;
                int lastUc = 0;
                int stableStats = 0;
                int wantProf = 0;     // 要切到的档位
                while (running) {
                    // 换档：先把新 track 建出来，建成功再释放旧的，避免中途没声音
                    if (wantProf != prof) {
                        AudioTrack nt = buildTrack(rate, channels, channelMask, profBuf[wantProf]);
                        if (nt != null) {
                            AudioTrack old = track;
                            track = nt;
                            t = nt;
                            prof = wantProf;
                            bufSize = profBuf[prof];
                            started = false;
                            fed = 0;
                            headBase = total;
                            lastUc = 0;
                            stableStats = 0;
                            if (old != null) {
                                try { old.stop(); } catch (Exception ignored) { }
                                try { old.release(); } catch (Exception ignored) { }
                            }
                            addLog(String.format(java.util.Locale.CHINA,
                                    "抗抖动档位切到 %d：播放缓冲 %d 字节（约 %.0f ms）· 保留 %d ms",
                                    prof, bufSize, bufSize * 1000.0 / (rate * channels * 2), profKeepMs[prof]));
                        } else {
                            wantProf = prof;
                        }
                    }
                    final int keepBytes = rate * channels * 2 * profKeepMs[prof] / 1000;
                    // 自适应排空：采集和播放都是实时速率，队列一旦积压就不会自己消失，
                    // 于是把 socket 里超出 keepBytes 的部分直接丢掉，让端到端延迟有界。
                    // 阈值给到保留量的两倍，突发一下不至于立刻丢数据。
                    int avail = in.available();
                    if (avail > keepBytes * 2) {
                        int drop = avail - keepBytes;
                        drop -= drop % (channels * 2);
                        while (drop > 0) {
                            int r = in.read(buf, 0, Math.min(drop, buf.length));
                            if (r <= 0) break;
                            drop -= r;
                            dropped += r;
                        }
                        long tnow = System.currentTimeMillis();
                        if (tnow - lastDropLogMs > 3000) {
                            lastDropLogMs = tnow;
                            addLog(String.format(java.util.Locale.CHINA,
                                    "排空积压 %.0f ms（累计丢弃 %.1f MB）",
                                    (avail - keepBytes) * 1000.0 / (rate * channels * 2), dropped / 1048576.0));
                        }
                    }
                    int n = in.read(buf);
                    if (n <= 0) { addLog("对端关闭连接（读到 0 字节）"); break; }

                    // 延迟自测：只有"先一段数字静音、紧接着高幅 1 kHz"才认作电脑注入的测试音，
                    // 这样音乐里的正常声响不会误触发
                    int onsetIdx = -1;
                    if (System.currentTimeMillis() - lastOnsetMs > 2000) {
                        int armedUntil = -1;
                        int winBytes = rate * channels * 2 / 50;   // 20 ms 待命窗口
                        for (int i = 0; i + 1 < n; i += 2) {
                            int v = (short) ((buf[i] & 0xFF) | ((buf[i + 1] & 0xFF) << 8));
                            int av = v < 0 ? -v : v;
                            if (av > segPeak) segPeak = av;
                            if (av < 60) {
                                zeroRun++;
                            } else {
                                // 一段够长的数字静音刚结束：接下来 20 ms 里出现高幅音就认定是测试音
                                if (zeroRun >= rate * 6 / 100) armedUntil = i + winBytes;
                                zeroRun = 0;
                                if (i <= armedUntil && av > 15000) { onsetIdx = i; break; }
                            }
                        }
                    }
                    long onsetByteOffset = total + (onsetIdx > 0 ? onsetIdx : 0);

                    track.write(buf, 0, n);
                    total += n;
                    fed += n;
                    if (first) {
                        addLog("收到首批音频数据 " + n + " 字节");
                        first = false;
                    }
                    // 先把缓冲填满再开播，避免启动瞬间欠载出现一声爆音
                    if (!started && fed >= bufSize) {
                        track.play();
                        started = true;
                        addLog("缓冲已灌满 " + total + " 字节，开始出声");
                    }
                    if (onsetIdx >= 0 && started) {
                        lastOnsetMs = System.currentTimeMillis();
                        try {
                            ackOut.write("SYNC".getBytes());
                            ackOut.flush();
                        } catch (Exception ignored) { }
                        scheduleAck(ackOut, onsetByteOffset, rate, channels, track);
                    }
                    long now = System.currentTimeMillis();
                    if (now - lastReportMs >= 10000) {
                        double secs = (now - lastReportMs) / 1000.0;
                        double bytesPerSec = rate * channels * 2.0;
                        // 播放头位置：真正已经从扬声器出去的帧数
                        int head = track.getPlaybackHeadPosition();
                        double playedSec = head / (double) rate;
                        double recvSec = (total - headBase) / bytesPerSec;
                        double backlogMs = (recvSec - playedSec) * 1000.0;
                        double bufMs = bufSize * 1000.0 / bytesPerSec;
                        double underrun = total - lastReportBytes - secs * bytesPerSec;
                        int uc = track.getUnderrunCount();
                        // 一行一个时间点，字段分列，界面直接按表头对齐显示
                        addStat(total / 1048576.0,
                                (total - lastReportBytes) / secs / 1024.0,
                                backlogMs, bufMs,
                                underrun / bytesPerSec * 1000.0,
                                uc,
                                segPeak);
                        lastReportBytes = total;
                        lastReportMs = now;
                        segPeak = 0;
                        // 欠载还在增加就加厚缓冲；连续三个周期不欠载就降回低延迟档
                        if (uc > lastUc) {
                            stableStats = 0;
                            if (prof < profBuf.length - 1) wantProf = prof + 1;
                        } else {
                            stableStats++;
                            if (stableStats >= 3 && prof > 0) {
                                wantProf = prof - 1;
                                stableStats = 0;
                            }
                        }
                        lastUc = uc;
                    }
                }
            } catch (java.net.SocketTimeoutException e) {
                // 对端还挂着连接但不再推数据（电脑端进程被杀、adb 反向映射失效都会这样）：
                // 主动断开重连，别把线程钉死在这个读上
                if (verbose) addLog("连接中断 —— 读超时（" + (READ_TIMEOUT_MS / 1000) + " 秒无数据），判定断流");
                setStatus("未连接电脑", "读超时，正在重连");
            } catch (Exception e) {
                String msg = e.getClass().getSimpleName() + ": " + e.getMessage();
                if (verbose) addLog("连接中断 —— " + msg);
                setStatus("未连接电脑", msg);
            } finally {
                releaseTrack();
                if (s != null) {
                    try { s.close(); } catch (Exception ignored) { }
                }
            }
            if (!running) break;
            failStreak++;
            // 前三次逐次记录，之后每十次记一条，链路长期不通也不会把事件表刷成一屏重连
            if (failStreak <= 3 || failStreak % 10 == 0) {
                addLog("1 秒后重连…" + (failStreak > 1 ? "（连续第 " + failStreak + " 次）" : ""));
            }
            try { Thread.sleep(1000); } catch (InterruptedException ignored) { }
        }
        addLog("服务已停止");
        releaseTrack();
    }

    /**
     * 等到测试音真正从扬声器走出去的那一刻，再给电脑回一个 TONE 回执。
     * 电脑用自己的时钟算差值，就是端到端延迟，不需要两端对时。
     */
    private void scheduleAck(final java.io.OutputStream out, final long onsetByteOffset,
                             final int rate, final int channels, final AudioTrack t) {
        new Thread(new Runnable() {
            @Override
            public void run() {
                try {
                    long bytesPerFrame = channels * 2L;
                    long targetFrame = onsetByteOffset / bytesPerFrame;
                    int head = t.getPlaybackHeadPosition();
                    long remaining = targetFrame - head;
                    if (remaining > 0) Thread.sleep(remaining * 1000L / rate);
                    out.write("TONE".getBytes());
                    out.flush();
                    addLog("测试音已播出，已回执给电脑");
                } catch (Exception e) {
                    addLog("回执失败：" + e.getMessage());
                }
            }
        }, "tone-ack").start();
    }

    private AudioTrack buildTrack(int rate, int channels, int channelMask, int bufBytes) {
        try {
            return new AudioTrack.Builder()
                    .setAudioAttributes(new AudioAttributes.Builder()
                            .setUsage(AudioAttributes.USAGE_MEDIA)
                            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                            .build())
                    .setAudioFormat(new AudioFormat.Builder()
                            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                            .setSampleRate(rate)
                            .setChannelMask(channelMask)
                            .build())
                    .setBufferSizeInBytes(bufBytes)
                    .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                    .setTransferMode(AudioTrack.MODE_STREAM)
                    .build();
        } catch (Exception e) {
            addLog("按 " + bufBytes + " 字节建 AudioTrack 失败：" + e.getMessage());
            return null;
        }
    }

    private void releaseTrack() {
        AudioTrack t = track;
        track = null;
        if (t != null) {
            try { t.stop(); } catch (Exception ignored) { }
            try { t.release(); } catch (Exception ignored) { }
        }
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        return START_STICKY;
    }

    @Override
    public void onDestroy() {
        running = false;
        releaseTrack();
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }
}
