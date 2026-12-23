# 手机当台式机音响（纯 ADB / USB 通道）

把安卓手机变成 Windows 台式机的外放音箱，**音频只走 USB 数据线（adb 通道）**，不依赖 WiFi，不做 USB 网络共享，不使用任何第三方音频 App。

两端都是自己写的，加起来约 700 行：

| 端 | 程序 | 职责 |
| --- | --- | --- |
| Windows | `windows/PcSpeaker.cs` → `PcSpeaker.exe` | WASAPI 环回采集默认播放设备，转 PCM16，通过 TCP 推给手机 |
| Android | `android/` → `手机当音箱.apk`（包名 `com.doubao.pcspeaker`） | 从 adb 隧道收 PCM16，用 `AudioTrack` 低延迟播放，界面显示运行日志 |

实测端到端延迟 **72–86 ms**，连续播放欠载 0 次，几十秒播放对墙钟无漂移。

## 工作原理

```
Windows 应用声音
      ↓
默认播放设备（扬声器/耳机）——WASAPI 环回（采集滞后约 2.5 ms）
      ↓
PcSpeaker.exe  →  127.0.0.1:7000（adb reverse 监听）
      ↓  USB 数据线（ADB 通道，不占网络）
手机 adbd  →  手机本地 127.0.0.1:7000
      ↓
手机 App → AudioTrack（LOW_LATENCY，缓冲 40 ms）
      ↓
手机外放 / 手机耳机
```

`adb reverse tcp:7000 tcp:7000` 把**手机侧的 127.0.0.1:7000** 反向映射到**电脑侧的 127.0.0.1:7000**，所以两端的 socket 都用回环地址，流量实际走 USB。

> **为什么不直接用现成的 Audio Share？** 它的音频走 UDP、控制走 TCP，而 `adb reverse` 只转发 TCP，UDP 一定过不去；`as-cmd` 也不接受来自 127.0.0.1 的 UDP 注册包。这条路是死路，已实测确认（服务端日志里始终没有 `fill_udp_peer`）。要纯 ADB 就只能自己定一套走 TCP 的协议。

## 切换默认播放设备

电脑上切默认输出（扬声器 ↔ 耳机、插拔耳机、接 HDMI、蓝牙耳机连上）不需要重启任何东西：

- 电脑端每 200 ms 比对一次默认渲染端点的 ID，变了就在**后台线程**重新绑定环回采集，采集主循环一直没停，期间的空档由数字静音补上，推流不断流。
- 新旧格式相同（常见：都是 48 kHz / 2 声道）→ 就地替换，手机侧无感，缓冲档位不升、欠载 0。
- 格式不同（例如切到声道数不同的虚拟声卡）→ 主动断开连接，手机 1 秒内按新协议头重连，中断 1–2 秒。
- 设备被拔掉导致 `AUDCLNT_E_DEVICE_INVALIDATED` 时同样触发重建；重建失败会每 2 秒重试，不退出进程。

日志里能看到 `默认播放设备已切换，重新绑定采集` → `采集已重新绑定：48000 Hz · 2 声道 · 32 bit`。

## 快速开始

前置条件：

- 电脑：Windows 10/11、.NET Framework 4.x（系统自带）、adb 在 PATH 里
- 手机：Android 8.0+（`minSdk 26`），已开启「USB 调试」，插上数据线并授权本机

```
双击 scripts\启动手机音箱.bat
```

脚本做五件事：找设备 → 建 `adb reverse` 隧道 → 起 `PcSpeaker.exe` → 拉起手机 App → 等连接建立。看到「链路已连通」就出声了。

停止：双击 `scripts\停止手机音箱.bat`（杀音源、停 App、清隧道）。

## 构建

电脑端：

```
pwsh -NoProfile -File windows\build.ps1
```

只调用系统自带的 `csc.exe`，不需要 Visual Studio。产物 `windows\PcSpeaker.exe`。

手机端：

```
pwsh -NoProfile -File android\build-apk.ps1
```

手工出包，不需要 Gradle。脚本按 javac → d8 → aapt2（编译 + 链接）→ 对齐 → 签名 六步走，产物 `android\手机当音箱.apk`。首次运行会自动生成签名用的 `pcspeaker.jks`（已被 `.gitignore` 排除，不入库）。

桌面图标是矢量自适应图标，不再打包多档位图：`res/mipmap-anydpi-v26/ic_launcher.xml` 引用 `res/drawable/ic_launcher_background.xml`（渐变底色）与 `ic_launcher_foreground.xml`（白色扬声器），三份 XML 合计约 2 KB，任意密度通用。清单里用 `@mipmap/ic_launcher` 引用。

前景内容要收在中心约 52×42 的范围内：自适应图标会被系统按主题形状裁剪，图形贴到画布边缘就会被切掉一角。`android\icon\ic_launcher_1024.png` 只是原始设计稿，留着参考，不进 APK。

需要准备的本地路径（脚本顶部可改）：

- Android SDK：`D:\AndroidSdk`，用到 `build-tools\35.0.0` 与 `platforms\android-34\android.jar`
- JDK：`javac`/`keytool`/`jar` 在 PATH 里（JDK 17 可用）

安装：

```
adb install -r android\手机当音箱.apk
```

## 协议

一条 TCP 连接，服务端（电脑）先发 8 字节头，随后是连续 PCM16 裸流，无帧头、无序号、无心跳。

| 偏移 | 长度 | 类型 | 含义 |
| --- | --- | --- | --- |
| 0 | 4 | u32 大端 | 采样率（通常 48000） |
| 4 | 2 | u16 大端 | 声道数（1 或 2） |
| 6 | 2 | u16 大端 | 格式，`1` = PCM16 |

头部之后：PCM16 小端、交错声道、无任何分隔。数据本身是**实时速率**（48 kHz × 2 声道 × 16 bit ≈ 187 KB/s）。

反方向（手机 → 电脑）只有 4 字节回执，仅用于延迟自测：

- `SYNC`：手机刚识别出测试音起音
- `TONE`：测试音真正从手机扬声器播出去了

> 字节序踩过的坑：电脑用 `BitConverter.GetBytes` 写小端、手机用 `DataInputStream.readInt()` 读大端，头被判非法，每秒重连循环。现在头部统一网络字节序（大端），PCM 数据保持小端。

## 延迟怎么压下来的

最初实测 175–190 ms，现在是 72–86 ms。逐段拆开量出来的账：

| 环节 | 实测 | 说明 |
| --- | --- | --- |
| WASAPI 采集滞后 | 2.5 ms（峰值 6 ms） | 用 `IAudioCaptureClient` 的 `qpcPosition` 与 `Stopwatch.GetTimestamp()` 同基准换算 |
| 电脑写入 socket → 手机读到 | 117–124 ms → **约 35 ms** | 问题全在这里 |
| 手机读到 → 真正出声 | 20 ms | 由 `AudioTrack` 缓冲上限决定 |

关键结论：**这块延迟不是"缓冲太小/太大"造成的，是队列积压永不自愈。**

采集端按实时速率发、播放端按实时速率放，两边速率完全相等，于是启动瞬间积起来的 100 ms 会一直保持下去——把采集缓冲从 200 ms 调到 20 ms 也毫无变化，正是因为它根本不在那 100 ms 里。

解决办法是手机端加**自适应排空**：每轮循环看 `InputStream.available()`，socket 里超过 45 ms 就把多余部分直接丢掉、只保留 30 ms。丢一点音频换延迟有界。配套的改动：

- 播放缓冲取设备最小缓冲的一半（约 40 ms），扛住排空瞬间的抖动——试过 20 ms，会抖到 270 ms 且欠载 18 次
- 读块从 16 KB（≈170 ms 才扫一遍）改成 1920 字节（10 ms）
- `setPerformanceMode(PERFORMANCE_MODE_LOW_LATENCY)`、`setTcpNoDelay(true)`
- 先灌满缓冲再 `play()`，消除启动欠载的爆音

详细的测量方法、注入信号设计和排查过程见 [`docs/延迟剖析.md`](docs/延迟剖析.md)。

## 内建延迟自测

基准思路：电脑在音频流里注入一段可识别的信号，手机播出后回执，电脑用**自己的时钟**算差值，两端不需要对时。

注入信号 = 150 ms 数字静音 + 200 ms 1 kHz 正弦（幅度 20000）。手机端只有在"先有一段够长的数字静音、紧接着出现高幅音"时才认作测试音，所以正在放的音乐不会误触发。

电脑上没在放声音时，WASAPI 环回不给任何数据包，此时采集端会按实时节奏主动补等长数字静音（用 `timeBeginPeriod(1)` 提高定时器精度、按绝对时间锚点补帧，实测 188 KB/s、欠载 0 次）。所以静音场景下推流不会断，自测也能正常注入。

```
:: 手动触发一次
PcSpeaker.exe 7000 20
:: 在窗口里输入 beep 回车

:: 自动每 3 秒触发一次
PcSpeaker.exe 7000 20 selftest
```

输出示例：

```
[2026-12-23 16:24:45.529] 端到端延迟实测：74 ms（注入 → 手机播出）
```

手机 App 界面分两块：

**传输统计表**（每 10 秒一行，字段固定成列，表头不滚动）

| 时间 | 收MB | KB/s | 积压/上限 | 偏差 | 欠载 | 峰值 |
| --- | --- | --- | --- | --- | --- | --- |
| 17:37:16 | 9.2 | 188 | 38/40 | +1 | 0 | 0 |

- 保留 360 行（约 1 小时），固定 7 行高度，多了在框内滚动，永远跟到最新；
- 欠载一列只要比上一行涨了就标红；
- 长按任意行复制成 `时间=… 收MB=… 欠载=…` 形式，方便贴到别处比对。

**事件日志**（连接、断开、排空、起播这类一次性事件，保留 800 条）

```
[2026-12-23 17:36:26.156] 缓冲已灌满 7764 字节，开始出声
```

- 时间戳精确到毫秒，异常行标红、需留意行标橙；
- 停在底部才自动跟随，往上翻看历史不会被拽回去；长按单行复制。

两块列表都只按序号拉取**新增**条目，已有行不重新绑定，列表再长也不卡。

## 命令行参数

```
PcSpeaker.exe [port] [captureMs] [selftest]
```

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `port` | 7000 | 监听端口，需与 `adb reverse` 一致 |
| `captureMs` | 20 | WASAPI 采集缓冲（10–500 ms），对端到端延迟几乎无影响 |
| `selftest` | 关 | 填 `selftest` 则每 3 秒自动注入测试音 |

## 已知限制

- **只支持 Windows 10/11**：用了 WASAPI（`IAudioClient` + 环回）、COM 互操作，没有跨平台实现。
- **采的是"默认播放设备"**：电脑切了输出设备（扬声器 ↔ 耳机 ↔ 虚拟声卡），采到的就是那个设备正在放的声音；端点切换会被自动检测并重新绑定（见上文「切换默认播放设备」）。如果切到一个没在放东西的端点，推过去的自然是静音。
- **格式变化会短暂断连**：新端点的采样率或声道数与旧的不同时，只能断开手机按新协议头重连，约 1–2 秒无声。
- **单个客户端设计**：代码里 `Clients` 是列表、支持多手机同时连，但排空策略与延迟目标按单机调；多机同时连会按最慢的那个拖累整体。
- **排空会丢音频**：上游一旦突发（比如 adb 通道抖动），为了让延迟有界，会丢掉积压的几十毫秒，听感上是一下轻微跳音。这是刻意取舍。
- **未做后台保活优化**：锁屏/息屏后能否长时间连续播放还没系统验证过，前台服务已开、通知渠道 `pcspeaker`，建议把 App 加入电池优化白名单。
- 采样率跟随电脑端混音格式（一般 48000 Hz）；手机 `AudioTrack` 会做必要的重采样。

## 目录结构

```
pcspeaker-adb/
├─ windows/
│  ├─ PcSpeaker.cs      # WASAPI 环回采集 + TCP 广播 + 测试音注入/回执 + 日志
│  └─ build.ps1         # 用系统 csc.exe 编译
├─ android/
│  ├─ src/com/doubao/pcspeaker/
│  │  ├─ MainActivity.java    # 标题 + 状态 + 运行日志面板
│  │  └─ PcSpeakerService.java# 前台服务 + TCP 收流 + AudioTrack + 排空 + 遥测
│  ├─ AndroidManifest.xml
│  ├─ res/drawable/      # 图标矢量：底色渐变 + 扬声器前景
│  ├─ res/mipmap-anydpi-v26/ # 自适应图标声明
│  ├─ icon/              # 图标原稿 1024×1024（仅参考，不进包）
│  ├─ pcspeaker.jks      # 签名密钥（不入库）
│  └─ build-apk.ps1     # 手工出包（无 Gradle）
├─ scripts/
│  ├─ 启动手机音箱.bat   # GBK 编码，CRLF
│  └─ 停止手机音箱.bat
└─ docs/
   ├─ 延迟剖析.md
   └─ 排障.md
```

> bat 脚本必须存成 **GBK（cp936）** 且用 `ping -n` 而不是 `timeout /t`：非交互 stdin 下 `timeout` 会报 "Input redirection is not supported"。改这些脚本时注意保持编码。
