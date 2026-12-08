# Koda — Agent & Contributor Entry Point

Start here when troubleshooting a user's Chromecast Voice Remote (`G9N9N`) setup, analyzing `koda.log`, or modifying the Koda codebase.

## Documentation Map

- [docs/index.md](docs/index.md) — Full documentation index
- [docs/hardware-and-protocol.md](docs/hardware-and-protocol.md) — Hardware identification (genuine Google G9N9N vs. Zhuhai Jieli `zhuhai_jieli` / `REV_011B`), BLE GATT UUIDs, ATVV 1.0 protocol, and firmware quirks
- [docs/architecture.md](docs/architecture.md) — Solution layout, real-time audio/ETW pipelines, DSP, input injection, and UI invariants
- [docs/troubleshooting.md](docs/troubleshooting.md) — Symptom-to-log-to-fix reference (UIPI focus, VB-CABLE, 60 s cutoff, ETW redaction, battery cache)
- [docs/development.md](docs/development.md) — Build, test, headless WPF UI self-test, screenshot rendering, and release packaging

## Runtime Locations on Windows

- **Config**: `%APPDATA%\Koda\config.json`
- **Rolling log**: `%APPDATA%\Koda\logs\koda.log` (most issues can be diagnosed directly from the last 100 lines)
- **Default install path**: `%ProgramFiles%\Koda\Koda.exe`
- **Local single-file publish**: `publish\win-x64-single\Koda.exe` (gitignored)

## Core Hardware Fingerprints

Koda targets the **Google Chromecast with Google TV Voice Remote (`G9N9N`)**, with deep workarounds for the widely sold aftermarket replacement built on **Zhuhai Jieli Technology (珠海杰理科技)** BLE silicon:

| Signal | Value |
|---|---|
| BLE Name | `Chromecast Remote` |
| PnP Hardware ID | `VID_18D1&PID_9450&REV_011B` (spoofs Google VID `0x18D1` / PID `0x9450`, revision `0x011B`) |
| GATT Manufacturer (`0x2A29`) | `zhuhai_jieli` |
| GATT Firmware (`0x2A26`) | `0.0.1` |
| ATVV Voice Service | `AB5E0001-5A21-4F05-BC7D-AF01F617B664` (`TX` `0002`, `Audio` `0003`, `Control` `0004`) |
| JieLi Vendor Service | `0000AE40-0000-1000-8000-00805F9B34FB` |
| ETW Provider | `Microsoft-Windows-Bluetooth-Bthport` (`8a1f9517-3a8c-4a9e-a018-4f17a200f277`, Event `402`) |

## Build & Verification Commands

```powershell
# 1. Unit tests (Koda.Core + Koda.Windows + Koda.App controller logic)
dotnet test Koda.slnx -c Release

# 2. Headless WPF UI self-test (run Koda.dll via dotnet to avoid UAC manifest elevation prompt)
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --self-test-ui

# 3. Regenerate EN + ZH Dark/Light screenshots for README
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --render-preview docs\images

# 4. Publish self-contained single-file executable
.\scripts\publish.ps1 -SingleFile -OutputDir publish\win-x64-single
```

## Key Invariants When Editing Code

1. **Zero UI layout shift**: The top navigation pill (`HeaderNavPill`) stays strictly centered regardless of `HeaderRecordingPill`; `GainAdviceRow` keeps a fixed height whether `BtnApplyGainAdvice` is visible or hidden; `NoticeBanner` floats at the top as an overlay (`Panel.ZIndex="50"`). All three are asserted in `--self-test-ui`.
2. **Bilingual UI parity**: Every user-visible string in `Koda.App` and `Koda.Core` must go through `KodaStrings` (`AppLanguage.ZhCn` and `AppLanguage.EnUs`). Unit tests must not depend on the host OS `CurrentUICulture`.
3. **No `DropShadowEffect` on text surfaces**: Put drop shadows on a non-hit-testable sibling `Border` so WPF ClearType text stays crisp.
4. **Uncached BLE battery reads**: Always read GATT `0x2A19` with `BluetoothCacheMode.Uncached` and keep `_batteryService` referenced for the lifetime of the connection so Windows does not serve stale cached battery percentages or GC notification handlers.
5. **Commit messages**: Use lowercase English Conventional Commits (`<type>(<scope>): <summary>`).
