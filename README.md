<p align="center">
  <img src="src/Koda.App/Assets/koda-256.png" width="96" height="96" alt="Koda icon" />
</p>

<h1 align="center">Koda</h1>

<p align="center">
  A low-latency Windows voice dictation &amp; button remapping utility for the <strong>Google Chromecast Voice Remote (G9N9N)</strong>.
</p>

<p align="center">
  <strong>English</strong> &nbsp;|&nbsp; <a href="README.zh-CN.md">简体中文</a>
</p>

<p align="center">
  <img src="docs/images/remote.png" width="405" alt="Koda dark theme" />
  <img src="docs/images/remote-light.png" width="405" alt="Koda light theme" />
</p>

---

## Why Koda

When you pair a **Chromecast with Google TV Voice Remote (`G9N9N`)** with Windows, Bluetooth HID only exposes basic navigation keys. The built-in microphone does not appear as a Windows audio input device (audio streams over Google's BLE ATVV service), and buttons such as **Netflix**, **YouTube**, **Power**, and **Input** cannot be remapped through standard key mappers.

On third-party replacement G9N9N units built with a **Zhuhai Jieli** (`zhuhai_jieli`, `VID_18D1&PID_9450&REV_011B`) BLE chip, firmware quirks add extra hurdles: a short post-keypress radio wake window and a hard 60-second microphone cutoff.

**Koda** bridges the remote's BLE microphone directly into Windows via VB-CABLE and unlocks full remapping for every button, turning your G9N9N into a wireless handheld dictation mic and desktop shortcut remote.

---

## Hardware Compatibility

| Variant | Identification | Test Status |
|---|---|---|
| **Zhuhai Jieli G9N9N (`0x011B`)** | BLE name `Chromecast Remote`, PnP ID `VID_18D1&PID_9450&REV_011B`, GATT Manufacturer `zhuhai_jieli`, Firmware `0.0.1`, Vendor Service `0000AE40-0000-1000-8000-00805F9B34FB` | **Tested on physical hardware** |
| **Genuine Google G9N9N** | BLE name `Chromecast Remote`, PnP ID `VID_18D1&PID_9450`, ATVV Service `AB5E0001-5A21-4F05-BC7D-AF01F617B664` | **Not yet tested on physical hardware** (hardened for ATVV 1.0 stream-ID and `0x0110` control quirks; community reports welcome) |

See [Hardware & Protocol Reference](docs/hardware-and-protocol.md) (Chinese) for GATT UUID details and PowerShell identification commands.

---

## Features

- **Low-Latency Wireless Voice Dictation**
  - Streams 16 kHz audio from the remote microphone over BLE ATVV directly to VB-CABLE.
  - Adjustable microphone gain (`-6 dB` to `+24 dB`) with built-in peak limiting and automatic gain recommendations based on recent recordings.
  - Handles the `0x011B` 60-second firmware limit by renewing the microphone during natural speech pauses instead of cutting off mid-sentence.
  - Works with both the physical **Assistant** button and any remapped voice button, supporting **Tap to Talk** (hands-free toggle) and **Hold to Talk** (release to stop).
  - Capture-aware lead-in buffering holds opening PCM frames until your dictation app opens `CABLE Output` and drains buffered speech before releasing the hotkey, preventing clipped first or last syllables.
  - Automatically unmutes VB-CABLE and recovers from silent streams without interrupting your dictation app.
- **Full Button Remapping**
  - All 14 mappable buttons support **Single Click**, **Double Click**, **Long Press**, and **Hold-Repeat**.
  - Bind custom shortcuts (including combinations such as `Ctrl+Shift+[` / `Ctrl+Shift+]`), text snippets, URLs, media/system controls, or dictation triggers.
  - Built-in dictation presets for **WeChat Input**, **Doubao Input**, **Windows Voice Typing**, and **Custom**.
- **Native Windows Interface**
  - Live **English / 简体中文** language switching and **Dark / Light** theme switching.
  - Interactive 1:1 G9N9N remote canvas showing live button presses and connection status.
  - System tray integration with quick reconnect and mapping toggle.

<p align="center">
  <img src="docs/images/voice.png" width="405" alt="Koda voice settings view" />
  <img src="docs/images/diag.png" width="405" alt="Koda diagnostics and settings view" />
</p>

---

## Requirements

- **OS**: Windows 10 (19041+) or Windows 11 (x64)
- **Hardware**: Chromecast Voice Remote (`G9N9N`), paired in Windows Bluetooth settings
- **Virtual Microphone**: [VB-CABLE](https://vb-audio.com/Cable/) (select `CABLE Output` as your dictation app's microphone)
- **Privileges**: Administrator (required for Windows Bluetooth ETW button capture; prompted on launch)

## Download & Install

Download `Koda-Setup-<version>-win-x64.exe` from [GitHub Releases](https://github.com/haroldlabadie/koda/releases) and run the installer. Running a newer installer upgrades an existing installation in place while keeping your settings in `%APPDATA%\Koda\config.json`.

## Quick Start

1. Pair your **Chromecast Remote (`G9N9N`)** in Windows Bluetooth settings (hold **Back + Home** for ~3 seconds to enter pairing mode).
2. Install **VB-CABLE** and set **`CABLE Output (VB-Audio Virtual Cable)`** as the microphone in your dictation app (WeChat Input, Doubao Input, Windows Voice Typing, etc.). Keep your real speakers or headphones as the Windows default playback device.
3. Launch **Koda** and approve the UAC prompt.
4. Click into any text field in a normal app window, then press **Netflix** (mapped to **Smart Voice** by default) or the physical **Assistant** button:
   - **Tap once**: start hands-free dictation; tap again to stop.
   - **Hold**: hold to talk; release to stop.
5. Click any button on the left G9N9N canvas to customize Single / Double / Long Press actions. Changes are saved automatically to `%APPDATA%\Koda\config.json`.

---

## Documentation

Documentation under `docs/` is maintained in Simplified Chinese:

- [文档总目录](docs/index.md)
- [硬件与协议参考](docs/hardware-and-protocol.md) — `zhuhai_jieli` / `REV_011B` 识别、GATT 通道、ATVV 1.0 与固件特性
- [系统架构说明](docs/architecture.md) — 音频处理、ETW 按键监听、快捷键发送与扩展边界
- [故障排查手册](docs/troubleshooting.md) — 管理员焦点隔离、无声排查、60 秒续麦、ETW 与电量说明
- [开发与发布指南](docs/development.md) — 本地构建、测试、界面自检与打包发布

---

## Building from Source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/) on Windows x64:

```powershell
# Run unit tests
dotnet test Koda.slnx -c Release

# Build a Release executable
.\scripts\publish.ps1 -SingleFile

# Build installer locally (requires Inno Setup 6)
.\scripts\publish.ps1 -BuildInstaller
```

## Third-Party Notices

- [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) — optional virtual USB/IP keyboard input backend (license bundled under `licenses/`).
- [NAudio](https://github.com/naudio/NAudio) — WASAPI audio output and endpoint/session volume control.

## License

[MIT](LICENSE)
