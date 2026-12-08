# Troubleshooting Guide

When diagnosing any issue with Koda (or assisting a user as an AI agent), start by inspecting the rolling log file:

```powershell
Get-Content "$env:APPDATA\Koda\logs\koda.log" -Tail 120
```

Configuration is stored at `%APPDATA%\Koda\config.json`. You can also click **Settings → Recheck** inside Koda to re-probe VB-CABLE, ETW, BLE connection, and uncached battery level.

---

## Quick Symptom Index

| Symptom | Most Likely Cause | Jump To |
|---|---|---|
| Pressing Netflix / Voice starts recording in Koda, but WeChat Input / IME voice bar does not appear | Focus is on Koda's elevated window (Windows UIPI) | [1. Elevated Focus / UIPI](#1-dictation-bar-does-not-appear-when-koda-is-focused) |
| Dictation bar opens, then says "Volume too low" / no voice heard | Wrong mic selected in dictation app, muted `CABLE Input`, or stale WASAPI audio device | [2. Silent Audio / VB-CABLE](#2-volume-too-low-or-silent-audio-vb-cable) |
| Recording stops or pauses briefly around 45–60 seconds | Zhuhai Jieli `0x011B` 60 s firmware cutoff & ~1.5 s ADC restart | [3. 60-Second Cutoff & Renewal](#3-60-second-cutoff-and-pause-aware-renewal) |
| Remote connects, but Netflix / YouTube / D-Pad remapping does not respond | BthPort ETW capture not bound, redaction enabled, or not running as Administrator | [4. Button Remapping / ETW Issues](#4-buttons-do-not-respond-etw-capture) |
| Battery percentage stays frozen at one number (e.g. `88%`) | Windows PnP stale BLE cache or outdated Koda version | [5. Stuck Battery Percentage](#5-battery-percentage-looks-stuck) |
| Remote is paired in Windows but Koda stays "Disconnected" | Remote is in deep sleep or stale Windows BLE pairing bond | [6. BLE Connection & Reconnect](#6-remote-paired-but-stays-disconnected) |
| Shortcut works in Notepad but not in a specific app or game | Target app expects specific hotkey mode or blocks `SendInput` | [7. Shortcut & App Compatibility](#7-dictation-shortcut-or-app-compatibility) |

---

## 1. Dictation Bar Does Not Appear When Koda Is Focused

**Log / UI clue**:
- Top notice banner says: `Focus is on the elevated Koda window...` / `当前焦点在管理员权限的 Koda 窗口...`
- `koda.log` shows voice streaming started normally (`open=16ms`), and hotkey was sent, yet the IME UI never appeared.

**Cause**:
Windows BthPort ETW requires Administrator privileges, so Koda runs elevated. Windows **UIPI (User Interface Privilege Isolation)** blocks non-elevated input methods (such as WeChat Input) from showing their voice bar while an elevated window owns keyboard focus.

**Fix**:
1. Click inside the target text field in any normal window (browser, editor, chat app, terminal) before pressing the remote voice button.
2. In normal use, keep Koda minimized to the system tray.

---

## 2. "Volume Too Low" or Silent Audio (VB-CABLE)

**Log clues**:
- `koda.log` shows `Voice ended (..., peak=0.00, ...)` or `Silent stream detected -> healing`.
- Or `Settings → Virtual Mic (VB-CABLE)` shows an error instead of `VB-CABLE ready`.

**Fix checklist**:
1. Confirm [VB-CABLE](https://vb-audio.com/Cable/) is installed.
2. In your **dictation software** (WeChat Input, Doubao Input, Windows Sound Recording settings), select **`CABLE Output (VB-Audio Virtual Cable)`** as the microphone.
3. In Windows Sound Output settings, keep your real speakers/headphones as the default playback device — **do not** set `CABLE Input` as default system speakers (otherwise system audio leaks into your dictation mic).
4. Make sure **Voice → Auto-Recover Silent Stream** is enabled.
5. Check **Voice → Mic Gain**: after a couple of real voice sessions, Koda displays an inline recommendation (e.g. `Apply +18 dB`) targeting ~72% peak.
6. If audio broke right after plugging/unplugging a monitor or USB audio dock, click **Settings → Recheck** (or let Koda's automatic WASAPI rebuild handle the next press).

---

## 3. 60-Second Cutoff and Pause-Aware Renewal

**Log clues**:
- `koda.log` shows `Hardware info: mfr='zhuhai_jieli', fw='0.0.1', ..., ver=0x011B`.
- Around 42–57.5 s into a continuous recording, `koda.log` logs:
  `Renewing 0x011B audio window (reason=SpeechPause, pause=...ms, ...)` followed by `stopAck=16ms, startAck=47ms, postStart=1500ms`.

**What is happening**:
Zhuhai Jieli `0x011B` firmware enforces a hard 60.0 s (`3750`-packet) microphone cap and ignores ATVV `MIC_EXTEND`. When Koda reopens the mic, the remote firmware takes ~1.5 s to reinitialize its internal ADC/codec before sending the next audio packet.

**How Koda minimizes disruption**:
- Starting at **42 s**, Koda waits for a natural pause (`>= 450 ms`, dropping to `260 ms` after 52 s) and performs the 1.5 s renewal between sentences instead of cutting off mid-word.
- For best long-form dictation on `0x011B`, pause briefly (~1–2 seconds) between paragraphs when dictating for over a minute, or stop/restart between long thoughts.

---

## 4. Buttons Do Not Respond (ETW Capture)

**Log clues**:
- Bottom-left status dot **Key Hook** (`按键监听`) stays gray or yellow (`Running, waiting for remote`).
- `koda.log` mentions `RedactedPacketDetected` or fails to log `Bound G9N9N ... -> ACL 0x...`.

**Fix**:
1. Ensure Koda was launched normally with Administrator permission (accept the UAC prompt).
2. Press any remappable button (such as **Back** or **Volume +**) once after connecting so the remote transmits a HID report and Koda binds its ACL handle.
3. If `koda.log` reports Bluetooth packet payload redaction, reboot Windows once after Koda's first run (`BthPortRegistry.EnsureConfigured()` enables full HCI packet logging for BthPort ETW, which takes effect cleanly on driver reload / reboot).
4. Check that **Remote → Enable Mapping** (or Tray menu → **Button Mapping**) is toggled **On**.

---

## 5. Battery Percentage Looks Stuck

**Log clues**:
- `koda.log` logs `Battery level (uncached): XX%` on connect and during periodic 10-minute idle polls or when clicking **Settings → Recheck**.

**Cause & Verification**:
Windows caches `DEVPKEY_Bluetooth_BatteryLevel` in PnP properties for hours or days. Koda reads GATT `0x2A19` using `BluetoothCacheMode.Uncached` and holds an active Battery Service notification subscription.
- Click **Settings → Recheck** while the remote is awake (press a button once first so its BLE radio is active) to trigger an immediate uncached battery read.
- Note: Some JieLi firmwares quantize battery reporting in coarse steps (e.g., 5% or 10% increments) or update slowly on AAA alkaline discharge curves. Check `Battery level (uncached):` in `koda.log` to verify the live value directly returned by the remote firmware.

---

## 6. Remote Paired but Stays Disconnected

**Fix**:
1. Press any button on the remote to wake it from BLE deep sleep, then click **Reconnect** in Koda.
2. If the remote still fails to connect, remove `Chromecast Remote` from **Windows Settings → Bluetooth & devices**, then put the remote into pairing mode (**hold `Back` + `Home` together for ~3 seconds** until the bottom LED pulses), pair again in Windows, and click **Reconnect** in Koda.
3. Replace AAA batteries if BLE disconnects repeatedly during voice streaming (microphone streaming draws peak current and triggers brownouts on weak cells).

---

## 7. Dictation Shortcut or App Compatibility

- **WeChat Input (微信输入法)**: Default preset is `Shift+Ctrl+Win`, trigger mode **Tap to Start / Stop**. Verify the same shortcut is enabled in WeChat Input settings.
- **Doubao Input (豆包输入法)**: Default preset is `Alt+Space`, trigger mode **Hold Shortcut While Recording**.
- **Windows Voice Typing**: Default preset is `Win+H`, trigger mode **Tap to Start / Stop**.
- **Custom Shortcuts**: Click the shortcut input box, hold your desired key chord (including modifier-only chords like `Ctrl+Shift+Win`), and release to record; press `Backspace` to clear.
- **Desktop / T3 Code / IDE navigation**: Map **Up / Down** or **Left / Right** to `Custom Shortcut` (for example `Ctrl+Shift+[` / `Ctrl+Shift+]` or `Ctrl+Tab` / `Ctrl+Shift+Tab`). Bracket keys `[` and `]` are supported natively by `Win32InputSender` and `ShortcutRecorder`.
