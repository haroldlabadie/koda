<p align="center">
  <img src="src/Koda.App/Assets/koda-256.png" width="96" height="96" alt="Koda icon" />
</p>

<h1 align="center">Koda</h1>

<p align="center">
  A low-latency Windows voice &amp; button studio built exclusively for the <strong>Google Chromecast Voice Remote (G9N9N)</strong>.
</p>

<p align="center">
  <img src="docs/images/remote.png" width="405" alt="Koda dark theme" />
  <img src="docs/images/remote-light.png" width="405" alt="Koda light theme" />
</p>

---

## Why Koda

Generic Bluetooth remote utilities carry heavy multi-device abstraction and poor defaults for the Chromecast G9N9N (especially the `0x011B` Zhuhai Jieli firmware). Koda is written from scratch for one piece of hardware on Windows, focusing on sub-50 ms voice opening, silent-stream recovery, full button remapping, and a calm industrial interface.

### Key Capabilities

- **Low-Latency ATVV 16 kHz Voice Pipeline**
  - Direct WinRT BLE GATT ATVV transport with concurrent WASAPI startup.
  - 3-tap causal binomial FIR de-stepping filter, real-time dB gain, and RMS/peak metering.
  - Proactive 54 s microphone window renewal across the G9N9N `0x011B` ~60 s firmware cutoff.
  - Physical Assistant button SmartToggle with `0x011B` delayed-tap compensation and low-level F5 bleed suppression.
- **Silent-Stream Self-Heal ("Volume Too Low" Defense)**
  - Enforces unmuted 100% volume on the VB-CABLE render endpoint and audio session before every recording, rebuilding stale WASAPI clients automatically.
  - Monitors incoming packet arrival and signal peak after mic open; if audio stalls or stays silent, performs a non-disruptive microphone channel reset without closing the active dictation engine.
- **Zero-Hop 4 ms ETW Button Capture & Full Remapping**
  - Uses Windows BthPort ETW (Event 402) flushed on a 4 ms high-resolution waitable timer so press edges land inside G9N9N's ~15 ms post-HID BLE radio wake window.
  - Pure `SmartVoice` buttons (default: **Netflix**) trigger directly on the ETW callback thread with zero UI dispatcher hop: short tap toggles hands-free recording, hold acts as hold-to-talk.
  - All 14 mappable buttons support **Single Click**, **Double Click**, **Long Press**, and **Hold-Repeat**, including custom shortcuts, text snippets, media/system controls, and dictation presets (WeChat Input, Doubao Input, Windows Dictation, or Custom).
  - Hardware-level USB/IP virtual keyboard injection via HIDMaestro (`HIDMaestro.Core.dll`), with automatic Win32 `SendInput` fallback.
- **Minimalist Native Interface (Dark & Light Themes)**
  - Instant one-click **Dark** (Matte Charcoal) and **Light** (Snow & Warm Alabaster) themes with persisted preference.
  - Interactive 1:1 sculpted G9N9N hardware canvas with live button highlight and subsystem telemetry.
  - Native system tray residency with quick status and mapping controls.

<p align="center">
  <img src="docs/images/voice.png" width="405" alt="Koda voice channel view" />
  <img src="docs/images/diag.png" width="405" alt="Koda diagnostics view" />
</p>

---

## Requirements

- **OS**: Windows 10 (19041+) / Windows 11 (x64)
- **Hardware**: Google Chromecast Voice Remote (`G9N9N`, Bluetooth paired to Windows)
- **Virtual Audio Cable**: [VB-CABLE](https://vb-audio.com/Cable/) (set `CABLE Output` as your dictation tool's microphone)
- **Privileges**: Administrator (required by Windows BthPort ETW real-time packet capture; requested automatically via UAC)

## Download & Install

Grab the latest build from [GitHub Releases](https://github.com/haroldlabadie/koda/releases):

- **Installer (recommended)**: `Koda-Setup-<version>-win-x64.exe` — installs to `Program Files\Koda`, adds Start Menu / optional Desktop shortcuts, handles in-place upgrades, and registers a clean Windows uninstaller.
- **Portable**: `Koda-<version>-win-x64-portable.exe` — single self-contained executable with no installation required.

> Pre-built Release binaries are published **self-contained** — no separate .NET Runtime installation is required.

## Quick Start

1. Pair your **Chromecast Remote (G9N9N)** in Windows Bluetooth settings.
2. Install **VB-CABLE** and choose `CABLE Output (VB-Audio Virtual Cable)` as the microphone in your dictation software (WeChat Input, Doubao Input, Windows Dictation, etc.). Keep your real speakers/headphones as the Windows default playback device (do not set `CABLE Input` as default speakers).
3. Launch **Koda** (accept the UAC prompt).
4. Press the **Netflix** button (or the physical **Voice** button) to dictate:
   - **Tap once**: Tap-to-talk (tap again to stop).
   - **Hold**: Hold-to-talk (release to stop).
5. Click any button on the left G9N9N canvas to customize Single / Double / Long Press bindings.

## Building & Releasing

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/) on Windows x64:

```powershell
# Run unit tests
dotnet test Koda.slnx

# Build a self-contained single-file Release executable
.\scripts\publish.ps1 -SingleFile

# Build both single-file executable and Inno Setup installer locally (requires Inno Setup 6)
.\scripts\publish.ps1 -BuildInstaller
```

Pushing a version tag (e.g. `git tag v0.1.0 && git push origin v0.1.0`) triggers `.github/workflows/release.yml`, which automatically runs tests and publishes both `Koda-Setup-<version>-win-x64.exe` and `Koda-<version>-win-x64-portable.exe` with `SHA256SUMS.txt` to GitHub Releases.

## Project Structure

```text
src/
├── Koda.Core/      # G9N9N HID & ATVV protocol, IMA-ADPCM + FIR DSP, GestureEngine, ConfigStore
├── Koda.Windows/   # WinRT BLE ATVV link, 4ms BthPort ETW, VB-CABLE WASAPI sink, USB/IP & Win32 input
├── Koda.App/       # WPF studio interface, interactive G9N9N canvas, system tray
└── Koda.Tests/     # xUnit test suite (protocol, audio DSP, gesture timing, ETW binding, controller)
installer/
└── Koda.iss        # Inno Setup 6 Windows installer definition
scripts/
├── generate-icon.ps1
└── publish.ps1
.github/workflows/
├── ci.yml          # Automated build & unit test CI on main/PRs
└── release.yml     # Tagged GitHub Release pipeline (installer + portable exe + SHA256SUMS)
```

## Third-Party Notices

- Uses [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) (`HIDMaestro.Core.dll`) for virtual USB/IP keyboard injection when available; its license and third-party notices are bundled under `licenses/` in published output.
- Uses [NAudio](https://github.com/naudio/NAudio) for WASAPI audio output and endpoint/session control.

## License

[MIT](LICENSE)
