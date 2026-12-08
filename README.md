<p align="center">
  <img src="src/Koda.App/Assets/koda-256.png" width="96" height="96" alt="Koda icon" />
</p>

<h1 align="center">Koda</h1>

<p align="center">
  A low-latency Windows voice &amp; button studio built exclusively for the <strong>Google Chromecast Voice Remote (G9N9N)</strong> — including the widespread <strong>Zhuhai Jieli (<code>zhuhai_jieli</code> / <code>REV_011B</code>)</strong> aftermarket hardware.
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

Pairing a **Chromecast with Google TV Voice Remote (`G9N9N`)** with Windows only exposes basic navigation keys over Bluetooth HID — the built-in microphone does **not** appear as a Windows audio device (it streams IMA-ADPCM over Google's proprietary BLE ATVV GATT service), and dedicated buttons like **Netflix**, **YouTube**, **Power**, and **Input** are inaccessible to standard remappers.

Worse, many replacement G9N9N remotes sold online use a **Zhuhai Jieli Technology (珠海杰理科技)** BLE chip (`zhuhai_jieli`, `VID_18D1&PID_9450&REV_011B`) with strict firmware quirks: a ~15 ms post-HID radio wake window, a hard 60-second microphone cutoff that ignores `MIC_EXTEND`, a ~1.5 s codec restart latency, and stale Windows BLE battery caching.

**Koda** is built from scratch for this exact hardware on Windows, turning your G9N9N into a fast, wireless handheld dictation microphone and customizable desktop remote.

---

## Is This Your Remote? (Hardware & Firmware Compatibility)

Koda supports **both** genuine Google G9N9N remotes and aftermarket **Zhuhai Jieli (`0x011B`)** replacements automatically. If you or your troubleshooting logs see any of the following fingerprints, Koda is engineered specifically for your device:

| Signal | Value |
|---|---|
| Bluetooth Name | `Chromecast Remote` (`G9N9N`) |
| Windows PnP Hardware ID | `VID_18D1&PID_9450` (aftermarket JieLi units report **`REV_011B`**) |
| GATT Device Information (`0x180A`) | Manufacturer **`zhuhai_jieli`**, Firmware **`0.0.1`** (or genuine `Google`) |
| ATVV Voice GATT Service | `AB5E0001-5A21-4F05-BC7D-AF01F617B664` (`ATVV 0x0100`, 16 kHz IMA-ADPCM) |
| JieLi Vendor GATT Service | `0000AE40-0000-1000-8000-00805F9B34FB` (present on Zhuhai Jieli `0x011B` units) |

See [Hardware & Protocol Reference](docs/hardware-and-protocol.md) for full GATT UUIDs, PowerShell identification commands, and confirmed firmware behaviors.

---

## Key Capabilities

- **Low-Latency ATVV 16 kHz Voice Pipeline**
  - Direct WinRT BLE GATT ATVV transport (`AB5E0001…`) with concurrent WASAPI playback into VB-CABLE.
  - 3-tap causal binomial FIR de-stepping filter, adjustable digital gain (`-6 dB` to `+24 dB`) with a transparent `tanh` soft-knee peak limiter, and automatic session-based gain recommendations.
  - **Speech-pause-aware window renewal**: works around the `0x011B` hard 60-second cutoff by waiting for a natural speech pause (42–57.5 s) before reopening the microphone instead of cutting mid-word.
  - Physical Assistant button support (Tap-to-Talk & Hold-to-Talk) with `0x011B` delayed-tap compensation and stray `F5` suppression.
- **Silent-Stream Self-Heal ("Volume Too Low" Defense)**
  - Enforces unmuted 100% volume on the `CABLE Input` endpoint and audio session before every recording, rebuilding stale WASAPI clients automatically after monitor/dock audio changes.
  - Detects stalled or pure-zero streams and transparently resets the remote microphone without closing the active dictation app.
- **Zero-Hop 4 ms ETW Button Capture & Full Remapping**
  - Captures raw Bluetooth HID notifications via Windows BthPort ETW (`Event 402`) flushed on a 4 ms high-resolution waitable timer so press edges hit G9N9N's ~15 ms BLE radio wake window.
  - Pure `SmartVoice` buttons (default: **Netflix**) fire directly on the ETW thread with zero UI hop: tap once for hands-free toggle, or hold to talk and release to stop.
  - All 14 mappable buttons support **Single Click**, **Double Click**, **Long Press**, and **Hold-Repeat**, including custom shortcuts (e.g. `Ctrl+Shift+[` / `Ctrl+Shift+]`), text snippets, URLs, media/system actions, and dictation presets (WeChat Input, Doubao Input, Windows Voice Typing, or Custom).
  - Virtual USB/IP keyboard injection via HIDMaestro (`HIDMaestro.Core.dll`) with automatic Win32 `SendInput` fallback.
- **Calm, Bilingual Native Interface**
  - Live **English / 简体中文** language switching and **Dark / Light** theme switching without restart.
  - Interactive 1:1 sculpted G9N9N hardware canvas, uncached live BLE battery polling, top floating overlay notices, and crisp system tray residency.

<p align="center">
  <img src="docs/images/voice.png" width="405" alt="Koda voice settings view" />
  <img src="docs/images/diag.png" width="405" alt="Koda diagnostics and settings view" />
</p>

---

## Requirements

- **OS**: Windows 10 (19041+) or Windows 11 (x64)
- **Hardware**: Google Chromecast Voice Remote (`G9N9N`, genuine or Zhuhai Jieli `0x011B`, paired via Windows Bluetooth)
- **Virtual Audio Cable**: [VB-CABLE](https://vb-audio.com/Cable/) (select `CABLE Output` as your dictation app's microphone)
- **Privileges**: Administrator (required by Windows BthPort ETW real-time capture; prompted via UAC)

## Download & Install

Download `Koda-Setup-<version>-win-x64.exe` from [GitHub Releases](https://github.com/haroldlabadie/koda/releases) and run the installer. It installs Koda to `Program Files\Koda`, creates Start Menu (and optional Desktop) shortcuts, supports in-place upgrades, and registers a standard Windows uninstaller.

> The installer bundles a self-contained single-file binary — no separate .NET Runtime is required.

## Quick Start

1. Pair your **Chromecast Remote (`G9N9N`)** in Windows Bluetooth settings (hold **Back + Home** for ~3 seconds to enter pairing mode).
2. Install **VB-CABLE** and choose **`CABLE Output (VB-Audio Virtual Cable)`** as the microphone in your dictation software (WeChat Input, Doubao Input, Windows Voice Typing, etc.). Keep your real speakers/headphones as the Windows default playback device (do not set `CABLE Input` as default speakers).
3. Launch **Koda** (accept the UAC prompt).
4. Click inside any text input box in a normal app window, then press **Netflix** (or the physical **Voice** button):
   - **Tap once**: Tap-to-talk (tap again to stop).
   - **Hold**: Hold-to-talk (release to stop).
5. Click any button on the left G9N9N canvas to customize Single / Double / Long Press bindings.

---

## Documentation

- [Documentation Index](docs/index.md)
- [Hardware & Protocol Reference](docs/hardware-and-protocol.md) — Genuine Google vs. Zhuhai Jieli `0x011B` fingerprints, GATT map, ATVV 1.0, firmware quirks
- [Architecture Overview](docs/architecture.md) — Audio DSP, 4 ms ETW pipeline, input injection, UI invariants
- [Troubleshooting Guide](docs/troubleshooting.md) — UIPI focus isolation, VB-CABLE silent audio, 60 s renewal, ETW binding, battery refresh
- [Development & Release Guide](docs/development.md) — Building, unit tests, `--self-test-ui`, screenshot generation, releases
- [AGENTS.md](AGENTS.md) — Quick reference for AI assistants working on or troubleshooting Koda

---

## Building from Source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/) on Windows x64:

```powershell
# Run unit tests
dotnet test Koda.slnx -c Release

# Build a self-contained single-file Release executable
.\scripts\publish.ps1 -SingleFile

# Build single-file executable + Inno Setup installer locally (requires Inno Setup 6)
.\scripts\publish.ps1 -BuildInstaller
```

See [Development & Release Guide](docs/development.md) for headless WPF UI self-tests (`--self-test-ui`) and GitHub Release automation.

## Third-Party Notices

- Uses [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) (`HIDMaestro.Core.dll`) for virtual USB/IP keyboard injection when available; its license and third-party notices are bundled under `licenses/` in published output.
- Uses [NAudio](https://github.com/naudio/NAudio) for WASAPI audio output and endpoint/session control.

## License

[MIT](LICENSE)
