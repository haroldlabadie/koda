# Development & Release Guide

This guide covers building, testing, visually verifying, and packaging Koda on Windows.

---

## 1. Prerequisites

- **OS**: Windows 10 (19041+) or Windows 11 (x64)
- **SDK**: [.NET 10 SDK](https://dotnet.microsoft.com/) (x64)
- **Optional (local installer builds)**: [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`ISCC.exe`)

---

## 2. Build & Unit Tests

```powershell
# Build entire solution in Release mode
dotnet build Koda.slnx -c Release

# Run full xUnit test suite
dotnet test Koda.slnx -c Release
```

The test suite (`src/Koda.Tests`) covers:
- `ProtocolTests.cs` — ATVV capability/start/stop/sync parsing and G9N9N HID button decoding
- `AudioTests.cs` — IMA-ADPCM decoding, 3-tap FIR + soft limiter, `VoiceRenewalPolicy` speech-pause scheduling, `GainAdvisor` recommendations
- `MappingAndConfigTests.cs` — `GestureEngine` single/double/long/repeat timing, `ConfigStore` atomic persistence & legacy schema migration, shortcut parsing, bilingual `KodaStrings` switching
- `EtwAndControllerTests.cs` — BthPort ETW ACL handle binding, redaction detection, `KodaController` smart-voice orchestration

---

## 3. Headless WPF UI Self-Test

`Koda.App` embeds an automated live WPF self-test (`--self-test-ui`) that instantiates the real `MainWindow`, `RemoteCanvasControl`, `TrayMenuWindow`, and `TrayIconManager` off-screen with null hardware stubs (no BLE/ETW/audio side effects).

> **Important**: `Koda.exe` carries a `requireAdministrator` UAC manifest. When running automated checks from a non-elevated terminal or CI script, invoke `Koda.dll` via `dotnet` to bypass the UAC elevation prompt:

```powershell
$res = "$env:TEMP\koda_ui_selftest_result.txt"
if (Test-Path $res) { Remove-Item $res -Force }

dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --self-test-ui
$LASTEXITCODE
Get-Content $res
```

`--self-test-ui` asserts:
- Zero horizontal shift on `HeaderNavPill` when `HeaderRecordingPill` toggles (in both Chinese and English)
- Zero vertical shift / height change on `GainAdviceRow` and `SliderHoldMs` when `BtnApplyGainAdvice` toggles
- Zero layout reflow on `ViewRemote` when the top floating `NoticeBanner` opens and dismisses
- Live Dark/Light theme switching, resource dictionary updates, and persistence
- Live Chinese/English switching, tab/dropdown/tray localization, and persistence
- Button selection across all 15 G9N9N buttons, `ShortcutRecorder` multi-modifier chords, tray menu crisp text surface (no `DropShadowEffect` on text), fixed tray icon, and close-to-tray vs. clean exit lifecycle

---

## 4. Automated Screenshot Rendering

Regenerate all README screenshots (English in `docs/images/`, Simplified Chinese in `docs/images/zh/`, both Dark and Light themes):

```powershell
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --render-preview docs\images
```

To inspect recording states, top overlay notices, and gain advice buttons in a temporary folder:

```powershell
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --render-verify "$env:TEMP\koda_verify"
```

---

## 5. Publishing & Releases

Use `scripts/publish.ps1` to produce self-contained binaries or an Inno Setup installer:

```powershell
# Self-contained single-file Release executable (output: publish\win-x64-single\Koda.exe)
.\scripts\publish.ps1 -SingleFile -OutputDir publish\win-x64-single

# Build single-file binary + Inno Setup installer locally
.\scripts\publish.ps1 -BuildInstaller
```

### CI / GitHub Releases

- `.github/workflows/ci.yml`: Runs `dotnet test Koda.slnx` on pushes and PRs to `main`.
- `.github/workflows/release.yml`: Triggered by pushing a semantic version tag (e.g. `git tag v0.2.0 && git push origin v0.2.0`). Builds the self-contained single-file binary, compiles `Koda-Setup-<version>-win-x64.exe` via Inno Setup 6, generates `SHA256SUMS.txt`, and publishes a GitHub Release automatically.

---

## 6. Contribution Conventions

- Keep `Koda.Core` free of Windows/WinRT/WPF dependencies so protocol, audio DSP, and gesture logic stay fast and cross-platform testable.
- Add bilingual strings via `KodaStrings.T(zh, en)` whenever introducing or modifying UI text.
- Run `dotnet test Koda.slnx -c Release` and `dotnet ...\Koda.dll --self-test-ui` before opening a PR.
- Use lowercase English Conventional Commits (`feat(ui): ...`, `fix(ble): ...`, `docs(protocol): ...`).
