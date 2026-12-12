<p align="center">
  <img src="src/Koda.App/Assets/koda-256.png" width="96" height="96" alt="Koda 图标" />
</p>

<h1 align="center">Koda</h1>

<p align="center">
  专为 <strong>Google Chromecast 语音遥控器（G9N9N）</strong> 打造的 Windows 低延迟语音输入与按键映射工具，已在 <strong>珠海杰理（<code>zhuhai_jieli</code> / <code>REV_011B</code>）</strong> 方案硬件上完成实机验证。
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

把 **Chromecast with Google TV 语音遥控器（G9N9N）** 蓝牙连上 Windows 后，系统只能识别基础方向键。内置麦克风不会出现在 Windows 录音设备列表里（语音走 Google 专有的 BLE ATVV 通道），**Netflix、YouTube、电源、输入源** 等按键也无法通过普通改键工具自定义。

对于采用 **珠海杰理科技（Zhuhai Jieli）** BLE 芯片的替换款 G9N9N 遥控器（`zhuhai_jieli`，`VID_18D1&PID_9450&REV_011B`），还存在按键后蓝牙射频唤醒窗口短、录音满 60 秒硬件强制断麦等固件限制。

**Koda** 通过 VB-CABLE 将遥控器蓝牙麦克风直接接入 Windows 语音输入法，同时开放全部按键的自定义映射，让 G9N9N 成为无线手持语音麦克风和桌面快捷键遥控器。

---

## 硬件兼容性

| 遥控器版本 | 硬件识别特征 | 验证状态 |
|---|---|---|
| **珠海杰理方案 G9N9N（`0x011B`）** | 蓝牙名 `Chromecast Remote`，PnP ID `VID_18D1&PID_9450&REV_011B`，GATT 厂商 `zhuhai_jieli`，固件 `0.0.1`，私有服务 `0000AE40-0000-1000-8000-00805F9B34FB` | **已完成实机验证** |
| **Google 原厂 G9N9N** | 蓝牙名 `Chromecast Remote`，PnP ID `VID_18D1&PID_9450`，ATVV 服务 `AB5E0001-5A21-4F05-BC7D-AF01F617B664` | **尚未在原厂真机上实测**（按标准 ATVV 1.0 与 HID 协议实现，理论兼容，欢迎反馈实测结果） |

完整的识别命令、GATT UUID 列表与固件特性见 [硬件与协议参考](docs/hardware-and-protocol.md)。

---

## 核心功能

- **低延迟无线语音输入**
  - 通过 BLE ATVV 通道采集遥控器 16 kHz 语音，经 VB-CABLE 输出到桌面语音输入法。
  - 支持麦克风增益调节（`-6 dB` 至 `+24 dB`）与防爆音保护，并根据近期真实录音音量自动给出增益建议。
  - 针对 `0x011B` 固件 60 秒硬断麦限制，在长段录音进入 42–57.5 秒区间后捕捉自然说话停顿执行续麦，减少说话中途被打断的情况。
  - 同时支持遥控器自带**语音键**与自定义语音按键，统一支持**按一下说话**（免提开关）和**按住说话**（松手即停）。
  - 每次开麦前自动解除 VB-CABLE 静音；出现无声异常时自动重新激活麦克风，不打断当前语音输入法。
- **全按键自定义映射**
  - 全部 14 颗可映射按键均支持**单击、双击、长按、按住连发**。
  - 可绑定自定义快捷键（支持 `Ctrl+Shift+[` / `Ctrl+Shift+]` 等组合）、文本片段、网址、媒体与系统控制或语音输入。
  - 内置**微信输入法**、**豆包输入法**、**Windows 语音输入**预设，也支持自定义快捷键与唤起方式。
- **简洁的 Windows 原生界面**
  - 支持应用内即时切换 **简体中文 / English** 与 **深色 / 浅色** 外观。
  - 1:1 交互式 G9N9N 遥控器面板，实时显示按键状态与连接状态。
  - 支持驻留系统托盘，右键可快速重连或开关按键映射。

<p align="center">
  <img src="docs/images/zh/voice.png" width="405" alt="Koda 语音输入设置界面" />
  <img src="docs/images/zh/diag.png" width="405" alt="Koda 设备状态与系统设置界面" />
</p>

---

## 运行要求

- **操作系统**：Windows 10（19041+）或 Windows 11（x64）
- **硬件**：Chromecast 语音遥控器（`G9N9N`），已在 Windows 蓝牙中配对
- **虚拟麦克风**：[VB-CABLE](https://vb-audio.com/Cable/)（将 `CABLE Output` 设为语音输入法的麦克风）
- **运行权限**：管理员权限（Windows 蓝牙 ETW 按键监听必需，启动时通过 UAC 授权）

## 下载与安装

前往 [GitHub Releases](https://github.com/haroldlabadie/koda/releases) 下载 `Koda-Setup-<version>-win-x64.exe` 安装包运行即可。升级版本时直接运行新版安装包即可覆盖更新，个人配置保存在 `%APPDATA%\Koda\config.json`，升级不会丢失。

## 快速上手

1. 在 Windows 蓝牙设置中配对 **Chromecast Remote（G9N9N）**（同时按住遥控器 **返回 + 主页** 约 3 秒进入配对模式）。
2. 安装 **VB-CABLE**，在微信输入法、豆包输入法或 Windows 语音输入设置中将麦克风设为 **`CABLE Output (VB-Audio Virtual Cable)`**。系统默认播放设备保持为正常音箱或耳机即可，不要设为 `CABLE Input`。
3. 启动 **Koda** 并同意管理员权限提示。
4. 先点击你要输入文字的普通应用窗口，再按下 **Netflix 键**（出厂默认映射为**智能语音**）或遥控器自带**语音键**：
   - **按一下**：开始免提语音输入，再按一下停止。
   - **按住**：按住说话，松手停止。
5. 点击左侧遥控器面板上的任意按键即可修改单击 / 双击 / 长按映射，修改会自动保存到 `%APPDATA%\Koda\config.json`。

---

## 文档导航

- [文档总目录](docs/index.md)
- [硬件与协议参考](docs/hardware-and-protocol.md) — `zhuhai_jieli` / `REV_011B` 识别、GATT 通道、ATVV 1.0 与固件特性
- [系统架构说明](docs/architecture.md) — 音频处理、ETW 按键监听、快捷键发送与扩展边界
- [故障排查手册](docs/troubleshooting.md) — 管理员焦点隔离、无声排查、60 秒续麦、ETW 与电量说明
- [开发与发布指南](docs/development.md) — 本地构建、测试、界面自检与打包发布

---

## 从源码构建

需要 Windows x64 环境下的 [.NET 10 SDK](https://dotnet.microsoft.com/)：

```powershell
# 运行单元测试
dotnet test Koda.slnx -c Release

# 生成 Release 单文件程序
.\scripts\publish.ps1 -SingleFile

# 本地打包安装包（需安装 Inno Setup 6）
.\scripts\publish.ps1 -BuildInstaller
```

## 第三方组件声明

- [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) — 可选的虚拟 USB/IP 键盘输入后端（许可文件位于安装目录的 `licenses/` 中）。
- [NAudio](https://github.com/naudio/NAudio) — WASAPI 音频输出与音量控制。

## 许可证

[MIT](LICENSE)
