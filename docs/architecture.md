# 系统架构说明

Koda 基于 .NET 10 与 WPF 构建，代码分为 4 个项目，将纯协议与音频算法（`Koda.Core`）同 Windows 平台适配层（`Koda.Windows`）和桌面界面（`Koda.App`）分离。

---

## 1. 数据流总览

```mermaid
flowchart LR
    Remote["G9N9N 遥控器（BLE / 0x011B & 0x0110）"]

    subgraph VoicePath["语音链路（16 kHz ATVV）"]
        BLE["G9N9NBluetoothLink\nWinRT GATT ATVV + AtvvStreamGuard"]
        ADPCM["ImaAdpcmDecoder\n+ AtvvFrameAccumulator"]
        DSP["AudioProcessor\nButterworth 带通 + 20ms 淡入 + 增益 + 软限幅"]
        Renew["VoiceRenewalPolicy\n42-57.5s 语间停顿续期"]
        WASAPI["VbCableAudioSink\nAudioLeadInGate 首字缓冲 + WASAPI -> CABLE Input"]
        Mic["VB-CABLE Output\n（语音输入法麦克风）"]
    end

    subgraph ButtonPath["按键链路（4 ms ETW）"]
        ETW["G9N9NEtwReceiver\nBthPort Event 402（4 ms 刷新）"]
        Fast["快速语音通道\n（如 Netflix 键）"]
        Gesture["GestureEngine\n单击 / 双击 / 长按 / 连发"]
        Inject["KeyInjector\nHIDMaestro USB/IP -> Win32 SendInput"]
    end

    Remote -- "ATT Notify (AB5E0003/0004)" --> BLE
    BLE --> ADPCM --> DSP --> WASAPI --> Mic
    DSP -. "原始 RMS" .-> Renew -. "MIC_CLOSE + MIC_OPEN" .-> BLE

    Remote -- "HCI ACL HID 报告" --> ETW
    ETW --> Fast --> BLE
    ETW --> Gesture --> Inject
    BLE -- "VoiceStarted / VoiceEnded" --> Inject
```

---

## 2. 工程分层

| 项目 | 目标框架 | 职责 |
|---|---|---|
| `src/Koda.Core` | `net10.0`（跨平台纯逻辑） | ATVV / G9N9N 协议解析、`AtvvStreamGuard`、`NativeSmartToggleState`、`ImaAdpcmDecoder`、`AudioProcessor`、`AudioLeadInGate`、`VoiceRenewalPolicy`、`GainAdvisor`、`GestureEngine`、`ActionCatalog`、`ConfigStore`、`KodaStrings` 双语文本、`KodaLog` |
| `src/Koda.Windows` | `net10.0-windows10.0.19041.0` | `G9N9NBluetoothLink`（按连接生命周期、语音控制、续期与音频管线拆分的 WinRT BLE GATT）、`G9N9NEtwReceiver`（BthPort ETW 4 ms 刷新）、`VbCableAudioSink`（NAudio WASAPI 与采集端就绪感知首字缓冲）、`WasapiDictationMonitor`、`UsbKeyboardInjector`（HIDMaestro + `SendInput`）、`BleConnectionWatcher`、`VoiceKeyGuard`、`StartupRegistry` |
| `src/Koda.App` | `net10.0-windows10.0.19041.0`（WPF） | `KodaController` 编排、`MainWindow`、`RemoteCanvasControl`、`TrayIconManager` + `TrayMenuWindow`、`ThemeManager`、`ShortcutRecorder`、`UiDiagnosticsRunner`（无头 `--self-test-ui` / `--render-preview` / `--render-verify`） |
| `src/Koda.Tests` | `net10.0-windows10.0.19041.0`（xUnit） | 协议解析与 `AtvvStreamGuard`、音频 DSP、首字缓冲门控、限幅与增益建议、语间续期、手势计时、ETW 句柄绑定、配置持久化与双语切换单元测试 |

---

## 3. 音频处理与自愈链路

解码后的 16 kHz PCM 数据在 `G9N9NBluetoothLink` 的单个有界工作通道内顺序处理：

1. **带通滤波与平滑开麦（`AudioProcessor`）**：采用 `90 Hz` 二阶 Butterworth 高通（去除直流偏移与低频风噪）与 `4.5 kHz` 四阶 Butterworth 低通（滤除 BLE/ADC 带外高频谐波与嘶声），配合 `20 ms` 余弦淡入消除开麦瞬态爆音。
2. **数字增益与软拐点限幅**：`-6 dB` 至 `+24 dB` 增益在 `0.88` 满量程以内保持线性；超过 `0.88` 后经 `tanh` 软压缩趋近满量程，避免硬削波爆音。
3. **自动增益建议（`GainAdvisor`）**：记录最近 5 次有效录音的**增益前原始峰值（`RawSpeechPeak`）**，以 72% 峰值为目标评估当前 dB 设置，偏小（≤ 42%）或偏大（≥ 90%）时在语音页提供一键应用建议。
4. **首字缓冲与动态尾音排空（`AudioLeadInGate` + `VbCableAudioSink`）**：虚拟麦克风内置 `3 s` 环形缓冲；开麦后每 `25 ms` 探测 `CABLE Output` 是否有外部活动采集会话，在语音输入法打开麦克风前暂存开场 PCM（最多等待 `1.5 s`，已有采集端时零等待），采集就绪瞬间无损回放。停麦时若采集端仍活跃，按当前缓冲余量动态延长排空预算（`180–1800 ms`）后再释放听写快捷键，避免截断首字与尾音。
5. **无声监测与自愈**：每次开麦前校准 `CABLE Input` / `CABLE Output` 端点与音频会话音量（100% 且未静音），设备拓扑变化后自动重建 WASAPI 客户端；若开麦后 1.1–1.45 秒持续无包或纯零流，透明重启遥控器麦克风而不关闭输入法。

---

## 4. 按键监听与快捷键注入

- **4 ms ETW 按键捕获（`G9N9NEtwReceiver`）**：订阅 `Microsoft-Windows-Bluetooth-Bthport`（Event `402`），用高精度等待定时器每 4 ms 刷新一次会话；通过 GATT 标记探测绑定目标遥控器的 ACL 句柄。纯「智能语音」按键直接在 ETW 回调线程开麦，不经过 UI 线程。
- **双后端快捷键注入（`UsbKeyboardInjector`）**：优先使用 HIDMaestro 虚拟 USB/IP 键盘，不可用时自动回退 Win32 `SendInput`。
- **管理员焦点隔离感知（UIPI）**：由于 BthPort ETW 需要管理员权限，Koda 以提权身份运行；当 Koda 主窗口处于前台焦点时，Windows UIPI 会阻止普通权限输入法弹出语音条，控制器会通过顶部悬浮提示提醒用户先切回目标输入窗口。

---

## 5. 界面设计约定

- **配置持久化（`ConfigStore`）**：全部设置与自定义按键映射以原子写方式保存在 `%APPDATA%\Koda\config.json`（先写 `.tmp` 再替换），升级安装不会覆盖用户配置。
- **双语与双主题**：`KodaStrings` 与 `ThemeManager` 支持应用内无重启即时切换中英文和深浅色主题。
- **零布局抖动**：顶栏三列对称布局锁定导航居中；增益建议行固定 `30 px` 高度；提示条放在顶部覆盖层（`Panel.ZIndex="50"`）。以上约束均纳入 `--self-test-ui` 自动校验。

---

## 6. 当前架构边界与跨平台 / 多遥控器扩展说明

Koda 的纯协议与 DSP 算法已集中在跨平台的 `Koda.Core` 中，且音频输出（`IAudioSink`）、快捷键注入（`IKeyInjector`）、听写状态监测（`IDictationStateMonitor`）已通过接口解耦。但如果计划 **Fork 移植到 Linux / macOS** 或 **扩展支持其他型号遥控器**，目前存在以下耦合点需要先抽离：

1. **编排层位置与平台强依赖**：`KodaController` 当前位于 `Koda.App`，直接依赖 WPF 的 `Dispatcher` 以及 `Koda.Windows` 的具体类（`G9N9NEtwReceiver`、`BleConnectionWatcher`、`VoiceKeyGuard`、`StartupRegistry`）。跨平台移植前需将其下沉到平台无关的应用服务层，并将按键事件源抽象为 `IRemoteInputSource` 接口。
2. **遥控器模型写死为 G9N9N**：`G9N9NButton` 枚举、`IG9N9NLink`、`KodaConfig.Bindings` 与左侧向量画布 `RemoteCanvasControl` 均针对 G9N9N 的 15 颗按键硬编码。要支持多款遥控器，需要改为数据驱动的设备描述（按键 ID 字符串 / `RemoteDeviceProfile`）及可插拔协议驱动（如 `IRemoteDriver`）。
3. **桌面 UI 框架绑定 WPF**：`Koda.App` 使用 Windows 专属的 WPF + WinForms 托盘图标；跨平台桌面界面需迁移至 Avalonia 等框架，或将后台引擎拆为无头守护进程配各平台前端。
4. **操作系统蓝牙与输入机制差异**：Windows 的 BthPort ETW 属于系统特例；Linux（BlueZ D-Bus + PipeWire/PulseAudio + uinput/evdev）与 macOS（CoreBluetooth + BlackHole/CoreAudio + CGEvent）的底层权限和接口差异较大，需要各自实现 `Koda.Linux` / `Koda.MacOS` 适配层。
