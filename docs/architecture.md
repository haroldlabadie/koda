# Architecture Overview

Koda is a Windows-native .NET 10 WPF application split into four focused projects with strict separation between pure protocol/DSP logic (`Koda.Core`) and Windows platform bindings (`Koda.Windows`, `Koda.App`).

---

## 1. High-Level Data Flow

```mermaid
flowchart LR
    Remote["G9N9N Remote (BLE / 0x011B)"]

    subgraph VoicePath["Voice Pipeline (16 kHz ATVV)"]
        BLE["G9N9NBluetoothLink\nWinRT GATT ATVV"]
        ADPCM["ImaAdpcmDecoder\n+ AtvvFrameAccumulator"]
        DSP["AudioProcessor\n3-tap FIR + Gain + Soft Limiter"]
        Renew["VoiceRenewalPolicy\n42-57.5s Pause-Aware Renewal"]
        WASAPI["VbCableAudioSink\nWASAPI -> CABLE Input"]
        Mic["VB-CABLE Output\n(Dictation App Mic)"]
    end

    subgraph ButtonPath["Button Pipeline (4 ms ETW)"]
        ETW["G9N9NEtwReceiver\nBthPort Event 402 (4 ms flush)"]
        Fast["Zero-Hop SmartVoice\n(e.g. Netflix)"]
        Gesture["GestureEngine\nSingle / Double / Long / Repeat"]
        Inject["KeyInjector\nHIDMaestro USB/IP -> Win32 SendInput"]
    end

    Remote -- "ATT Notify (AB5E0003/0004)" --> BLE
    BLE --> ADPCM --> DSP --> WASAPI --> Mic
    DSP -. "raw RMS" .-> Renew -. "MIC_CLOSE + MIC_OPEN" .-> BLE

    Remote -- "HCI ACL HID Reports" --> ETW
    ETW --> Fast --> BLE
    ETW --> Gesture --> Inject
    BLE -- "VoiceStarted / VoiceEnded" --> Inject
```

---

## 2. Solution Layout

| Project | Target | Responsibilities |
|---|---|---|
| `src/Koda.Core` | `net10.0` (OS-agnostic) | ATVV & G9N9N HID protocol parsing, `ImaAdpcmDecoder`, `AudioProcessor` (FIR + soft limiter), `VoiceRenewalPolicy`, `GainAdvisor`, `GestureEngine`, `ActionCatalog`, `ConfigStore`, `KodaStrings` bilingual localization, `KodaLog` |
| `src/Koda.Windows` | `net10.0-windows10.0.19041.0` | `G9N9NBluetoothLink` (WinRT BLE GATT), `G9N9NEtwReceiver` (BthPort ETW 4 ms flush), `VbCableAudioSink` (NAudio WASAPI + endpoint unmute guard), `UsbIpKeyInjector` (`HIDMaestro.Core.dll`) + `Win32InputSender` (`SendInput`), `BthPortRegistry`, `StartupRegistry` |
| `src/Koda.App` | `net10.0-windows10.0.19041.0` (WPF) | `KodaController` orchestration, `MainWindow`, `RemoteCanvasControl` (1:1 G9N9N vector canvas), `TrayIconManager` + `TrayMenuWindow`, `ThemeManager` (Dark/Light), `ShortcutRecorder`, headless `--self-test-ui` & `--render-preview` modes |
| `src/Koda.Tests` | `net10.0-windows10.0.19041.0` (xUnit) | Deterministic unit tests for protocol decoding, DSP, soft limiter, gain advice, pause-aware renewal, gesture timing, ETW handle binding, shortcut parsing, config persistence, and bilingual localization |

---

## 3. Audio DSP & Self-Heal Pipeline

Every decoded 16 kHz IMA-ADPCM audio frame passes through a single bounded worker channel in `G9N9NBluetoothLink`:

1. **De-stepping FIR Filter (`AudioProcessor`)**:
   - Applies a 3-tap causal binomial FIR filter: `filtered = (p2 + 2*p1 + cur) >> 2` to smooth IMA-ADPCM quantization stair-stepping before amplification.
2. **Digital Gain + Transparent Soft-Knee Peak Limiter**:
   - User-configured gain (`-6 dB` to `+24 dB`) is applied linearly up to `0.88` full scale (`28836 / 32767`).
   - Above `0.88`, peaks are smoothly compressed via `tanh` toward `1.0` full scale, preserving consonant clarity without hard digital clipping.
3. **Automatic Gain Advisor (`GainAdvisor`)**:
   - Samples the **pre-gain** peak (`RawSpeechPeak`) from recent real speech sessions (`>= 1 s`, `>= 40` packets) over a rolling 5-session window.
   - Projects expected peak at the current dB slider value and targets **~72% peak** (`TooLoud >= 90%`, `TooQuiet <= 42%`), surfacing a one-click `Apply +X dB` action in the Voice tab.
4. **Silent-Stream Watchdog & Self-Heal**:
   - Before every recording, `VbCableAudioSink` ensures the `CABLE Input` render endpoint and process audio session are unmuted and at 100% volume, rebuilding stale WASAPI clients automatically (for example after docking/undocking monitors).
   - If incoming audio stays absent or pure-zero (`< 0.0005` peak) for ~1.1–1.45 s after mic open, Koda transparently cycles the remote mic without dismissing the active desktop dictation UI.

---

## 4. Button Capture & Shortcut Injection

### 4 ms ETW Button Capture (`G9N9NEtwReceiver`)

- Windows HID APIs cannot reliably read Google/JieLi vendor button collections (`Netflix`, `YouTube`, `Power`, `Input`) without race conditions or dropped presses, and polling misses the ~15 ms post-HID BLE radio wake window.
- Koda creates a real-time ETW trace session (`Koda_BthEtw_S<SessionId>`) subscribed to `Microsoft-Windows-Bluetooth-Bthport` (`8a1f9517-3a8c-4a9e-a018-4f17a200f277`, Event `402`).
- A dedicated high-resolution waitable timer flushes the ETW session every **4 ms**.
- `G9N9NBluetoothLink` probes a known GATT marker characteristic so `G9N9NEtwReceiver` locks onto the exact BLE ACL connection handle for the paired remote even when other Bluetooth devices are active.
- If a button is configured as pure `SmartVoice` (only Single Click = Smart Voice, no Double Click or Long Press), the ETW callback thread calls `StartVoiceAsync` directly with **zero UI dispatcher hop**.

### Input Injection & UIPI Awareness

- Koda prefers **HIDMaestro (`HIDMaestro.Core.dll`)** virtual USB/IP keyboard injection when available, automatically falling back to Win32 `SendInput` (`Win32InputSender`).
- Because BthPort ETW requires Administrator privileges (UAC manifest), Koda runs elevated. Windows **UIPI (User Interface Privilege Isolation)** prevents standard-privilege desktop IMEs (such as WeChat Input) from attaching or popping up their voice overlay while an elevated window owns foreground focus. `KodaController` detects when the Koda window itself is focused during a voice trigger and shows a top floating overlay notice reminding the user to focus their target app.

---

## 5. UI Architecture & Layout Invariants

- **Bilingual Live Switching (`KodaStrings`)**: Supports `ZhCn` (Simplified Chinese) and `EnUs` (English), persisted in `config.json` and initialized from Windows `CurrentUICulture` on first run. Switching language updates the main window, interactive canvas tooltips, dropdown labels, and system tray menu immediately without restarting.
- **Dual Theme (`ThemeManager`)**: Switches live between `PaletteDark.xaml` (soft graphite `#1A1D23` / `#22262E`) and `PaletteLight.xaml` (warm alabaster `#F5F5F2` / `#FFFFFF`).
- **Zero Layout Shift Rules**:
  - Top header uses symmetric `*, Auto, *` columns so `HeaderNavPill` never shifts when `HeaderRecordingPill` toggles.
  - `GainAdviceRow` uses a fixed height (`30 px`) so showing/hiding `BtnApplyGainAdvice` never moves controls below it.
  - `NoticeBanner` sits on a top overlay layer (`Panel.ZIndex="50"`) over the inspector pane with a sibling drop-shadow layer so notices never reflow page content or blur ClearType text.
  - These invariants are verified automatically by `Koda.dll --self-test-ui`.
