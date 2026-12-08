<p align="center">
  <img src="src/Koda.App/Assets/koda-256.png" width="96" height="96" alt="Koda 图标" />
</p>

<h1 align="center">Koda</h1>

<p align="center">
  专为 <strong>Google Chromecast 语音遥控器（G9N9N）</strong> 打造的 Windows 低延迟语音输入与按键映射工具，深度适配市面上广泛流通的 <strong>珠海杰理（<code>zhuhai_jieli</code> / <code>REV_011B</code>）</strong> 方案遥控器。
</p>

<p align="center">
  <a href="README.md">English</a> &nbsp;|&nbsp; <strong>简体中文</strong>
</p>

<p align="center">
  <img src="docs/images/zh/remote.png" width="405" alt="Koda 深色界面" />
  <img src="docs/images/zh/remote-light.png" width="405" alt="Koda 浅色界面" />
</p>

---

## 为什么需要 Koda

把 **Chromecast with Google TV 语音遥控器（G9N9N）** 直接蓝牙连上 Windows 后，系统只能识别基础方向键：内置麦克风**不会**出现在 Windows 录音设备列表里（它走 Google 专有的 BLE ATVV GATT 通道传输 IMA-ADPCM 音频），**Netflix、YouTube、电源、输入源** 等扩展按键也无法被普通改键工具稳定捕获。

此外，电商平台大量在售的第三方/替换款 G9N9N 遥控器采用 **珠海杰理科技（Zhuhai Jieli）** BLE 芯片方案（`zhuhai_jieli`，`VID_18D1&PID_9450&REV_011B`），存在多个特殊固件行为：按键后仅 ~15 ms 的射频唤醒窗口、忽略 `MIC_EXTEND` 的 60 秒硬断麦限制、重开麦后 ~1.5 秒编解码器初始化延迟，以及 Windows 蓝牙电量缓存长期不刷新。

**Koda** 从零专为这套硬件在 Windows 上构建，让 G9N9N 开箱即可作为低延迟无线手持语音输入麦克风与桌面快捷键遥控器使用。

---

## 确认你的遥控器（硬件与固件兼容性）

Koda 同时支持**谷歌原厂 G9N9N** 与**珠海杰理（`0x011B`）方案替换款**。如果你的设备或排障日志中出现以下特征，Koda 就是为此设计的：

| 识别特征 | 实际值 |
|---|---|
| 蓝牙设备名 | `Chromecast Remote`（`G9N9N`） |
| Windows PnP 硬件 ID | `VID_18D1&PID_9450`（珠海杰理替换款版本号为 **`REV_011B`**） |
| GATT 设备信息（`0x180A`） | 厂商 **`zhuhai_jieli`**、固件 **`0.0.1`**（原厂为 `Google`） |
| ATVV 语音 GATT 服务 | `AB5E0001-5A21-4F05-BC7D-AF01F617B664`（`ATVV 0x0100`，16 kHz IMA-ADPCM） |
| 杰理私有 GATT 服务 | `0000AE40-0000-1000-8000-00805F9B34FB`（珠海杰理 `0x011B` 特有指纹） |

完整的硬件识别命令、GATT UUID 列表与固件实测细节见 [硬件与协议参考](docs/hardware-and-protocol.md)。

---

## 核心功能

- **低延迟 ATVV 16 kHz 语音链路**
  - 原生 WinRT BLE GATT ATVV 直连（`AB5E0001…`），与 WASAPI 音频输出并行启动。
  - 内置 3 抽头二项式 FIR 去阶梯滤波、可调数字增益（`-6 dB` 至 `+24 dB`）、透明 `tanh` 软拐点防爆音限幅器，并根据近期真实录音峰值自动给出增益建议与一键应用。
  - **语间停顿无感续期**：针对 `0x011B` 固件 60 秒硬断麦，在录音进入 42–57.5 秒区间后自动捕捉自然说话停顿执行续麦，避免在说话中途突然中断。
  - 完整支持物理语音助手键（按一下说话 / 按住说话），补偿 `0x011B` 松手延迟并抑制误触 `F5`。
- **无声异常自动恢复（“音量过小”防护）**
  - 每次开麦前自动解除 `CABLE Input` 端点与音频会话静音并校准至 100% 音量，显示器插拔或声卡拓扑变化后自动重建 WASAPI 客户端。
  - 开麦后实时监测首包与电平峰值，遇无包或纯零流自动重新激活遥控器麦克风，不打断当前语音输入法。
- **4 ms 极速 ETW 按键监听与全键自定义映射**
  - 基于 Windows BthPort ETW（Event 402）配合 4 ms 高精度等待定时器，稳定命中 G9N9N 按键后 ~15 ms 射频唤醒窗口。
  - 设为纯「智能语音」的按键（默认 **Netflix**）直接在 ETW 线程零跳变触发：按一下开启/关闭免提录音，长按住说话松手即停。
  - 全部 14 颗可映射按键支持**单击、双击、长按、按住连发**，可绑定自定义快捷键（支持 `Ctrl+Shift+[` / `Ctrl+Shift+]` 等组合）、文本片段、网址、媒体/系统控制，并内置微信输入法、豆包输入法、Windows 语音输入预设。
  - 优先通过 HIDMaestro（`HIDMaestro.Core.dll`）USB/IP 虚拟键盘发送快捷键，不可用时自动回退 Win32 `SendInput`。
- **克制、双语的原生桌面界面**
  - 支持应用内即时切换 **简体中文 / English** 与 **深色 / 浅色** 外观，无需重启。
  - 1:1 交互式 G9N9N 遥控器面板、非缓存实时蓝牙电量读取、顶部悬浮不挤压布局的提示条，以及清晰的原生托盘菜单。

<p align="center">
  <img src="docs/images/zh/voice.png" width="405" alt="Koda 语音输入设置界面" />
  <img src="docs/images/zh/diag.png" width="405" alt="Koda 设备状态与系统设置界面" />
</p>

---

## 运行要求

- **操作系统**：Windows 10（19041+）或 Windows 11（x64）
- **硬件**：Google Chromecast 语音遥控器（`G9N9N`，原厂或珠海杰理 `0x011B`，已在 Windows 蓝牙中配对）
- **虚拟声卡**：[VB-CABLE](https://vb-audio.com/Cable/)（将 `CABLE Output` 设为语音输入法的麦克风）
- **运行权限**：管理员权限（Windows BthPort ETW 实时按键监听必需，启动时自动请求 UAC）

## 下载与安装

前往 [GitHub Releases](https://github.com/haroldlabadie/koda/releases) 下载 `Koda-Setup-<version>-win-x64.exe` 安装包运行即可。安装程序会将 Koda 安装至 `Program Files\Koda`，创建开始菜单（及可选桌面）快捷方式，支持原地覆盖升级和标准卸载。

> 安装包内嵌自包含单文件程序，无需额外安装 .NET Runtime。

## 快速上手

1. 在 Windows 蓝牙设置中配对 **Chromecast Remote（G9N9N）**（同时按住遥控器 **返回 + 主页** 约 3 秒进入配对模式）。
2. 安装 **VB-CABLE**，在微信输入法、豆包输入法或 Windows 语音输入设置中将麦克风设为 **`CABLE Output (VB-Audio Virtual Cable)`**。系统默认扬声器请保持为你正常的音箱或耳机，不要设为 `CABLE Input`。
3. 启动 **Koda**（允许 UAC 管理员授权）。
4. 先点击你要输入文字的普通应用窗口，再按下 **Netflix 键**（或遥控器自带 **语音键**）：
   - **按一下**：免提录音，再按一下停止。
   - **按住**：按住说话，松手停止。
5. 点击左侧遥控器面板上的任意按键，即可自由配置单击 / 双击 / 长按映射。

---

## 文档导航

- [文档总目录](docs/index.md)
- [硬件与协议参考](docs/hardware-and-protocol.md) — 原厂与珠海杰理 `0x011B` 识别、GATT 通道、ATVV 1.0 与固件特性
- [系统架构说明](docs/architecture.md) — 音频 DSP、4 ms ETW 按键链路、快捷键注入与 UI 约定
- [故障排查手册](docs/troubleshooting.md) — 管理员焦点隔离（UIPI）、无声/音量过小、60 秒续麦、ETW 监听、电量刷新
- [开发与发布指南](docs/development.md) — 本地构建、单元测试、`--self-test-ui`、自动截图与打包发布
- [AGENTS.md](AGENTS.md) — 供 AI 助手快速定位日志、硬件特征与构建命令的入口文档

---

## 从源码构建

需要 Windows x64 环境下的 [.NET 10 SDK](https://dotnet.microsoft.com/)：

```powershell
# 运行单元测试
dotnet test Koda.slnx -c Release

# 生成自包含单文件可执行程序
.\scripts\publish.ps1 -SingleFile

# 本地打包单文件程序 + Inno Setup 安装包（需安装 Inno Setup 6）
.\scripts\publish.ps1 -BuildInstaller
```

无头 WPF 界面自检（`--self-test-ui`）与自动化发布流程见 [开发与发布指南](docs/development.md)。

## 第三方组件声明

- 在可用环境下使用 [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro)（`HIDMaestro.Core.dll`）进行虚拟 USB/IP 键盘输入，相关许可与声明位于发布目录的 `licenses/` 中。
- 使用 [NAudio](https://github.com/naudio/NAudio) 实现 WASAPI 音频输出与端点/会话音量控制。

## 许可证

[MIT](LICENSE)
