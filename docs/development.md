# 开发与发布指南

本文档说明 Koda 在 Windows 下的本地开发、测试、无头界面自检、截图生成与打包发布流程。

---

## 1. 环境要求

- **操作系统**：Windows 10（19041+）或 Windows 11（x64）
- **开发工具**：[.NET 10 SDK](https://dotnet.microsoft.com/)（x64）
- **可选（本地制作安装包）**：[Inno Setup 6](https://jrsoftware.org/isinfo.php)（`ISCC.exe`）

---

## 2. 构建与单元测试

```powershell
# Release 构建
dotnet build Koda.slnx -c Release

# 运行全部单元测试
dotnet test Koda.slnx -c Release
```

`src/Koda.Tests` 涵盖以下测试模块：
- `ProtocolTests.cs` — ATVV 能力协商、起停、同步帧解析、`AtvvStreamGuard` 流协调、`NativeSmartToggleState` 及 G9N9N 按键解码
- `AudioTests.cs` — IMA-ADPCM 解码、Butterworth 带通滤波与软限幅、`AudioLeadInGate` 首字缓冲门控、`VoiceRenewalPolicy` 语间续期、`GainAdvisor` 增益建议
- `MappingAndConfigTests.cs` — `GestureEngine` 单击/双击/长按/连发、`ConfigStore` 原子持久化、快捷键解析与双语切换
- `EtwAndControllerTests.cs` — ETW 句柄绑定、脱敏检测与 `KodaController` 语音编排逻辑

---

## 3. 无头 WPF 界面自检

`Koda.App` 通过独立的诊断入口（`src/Koda.App/Diagnostics/UiDiagnosticsRunner.cs`）提供自动化界面自检模式（`--self-test-ui`），会在屏幕外实例化真实的 `MainWindow`、`RemoteCanvasControl`、`TrayMenuWindow` 和 `TrayIconManager`，配合空硬件桩执行真实控件交互校验（不操作真实蓝牙、ETW 或声卡）。

> 提示：`Koda.exe` 带有管理员权限清单（UAC），在非提权终端或自动化脚本中直接运行会被系统拦截。通过 `dotnet` 直接启动 `Koda.dll` 可在普通权限下执行界面自检与截图渲染：

```powershell
$res = "$env:TEMP\koda_ui_selftest_result.txt"
if (Test-Path $res) { Remove-Item $res -Force }

dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --self-test-ui
$LASTEXITCODE
Get-Content $res
```

自检覆盖的关键断言包括：
- 中英文状态下，`HeaderRecordingPill` 显隐不会导致顶部导航栏（`HeaderNavPill`）水平偏移
- `BtnApplyGainAdvice` 显隐不会改变 `GainAdviceRow` 高度或移动下方滑块
- 顶部悬浮提示条（`NoticeBanner`）弹出与关闭不会挤压下方页面内容
- 深浅色主题切换、中英文实时切换与配置持久化
- 全部 15 颗按键切换、组合键录入、托盘菜单无模糊阴影层、固定托盘图标及关闭最小化/退出行为

---

## 4. 自动生成文档截图

一键重新渲染英文（`docs/images/`）和中文（`docs/images/zh/`）的深浅色界面与托盘截图：

```powershell
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --render-preview docs\images
```

如需在临时目录中渲染录音态顶栏、顶部悬浮提示与增益建议按钮的验收截图：

```powershell
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --render-verify "$env:TEMP\koda_verify"
```

---

## 5. 本地打包与 CI / Release 流程

使用 `scripts/publish.ps1` 构建本地发布产物：

```powershell
# 生成单文件 Release 可执行程序（固定覆盖输出到 publish\Koda.exe；旧版正在运行时自动改名为 .old 并在下次清理）
.\scripts\publish.ps1

# 同时生成单文件程序与 Inno Setup 安装包（需安装 Inno Setup 6）
.\scripts\publish.ps1 -BuildInstaller
```

### GitHub Actions 流水线

- **持续集成（`.github/workflows/ci.yml`）**：在推送到 `main` 或发起针对 `main` 的 PR 时触发，在 `windows-latest` Runner 上安装 .NET 10 SDK，依次执行 `dotnet build Koda.slnx -c Release`、`dotnet test Koda.slnx -c Release --no-build` 和无头 WPF 界面自检（`Koda.dll --self-test-ui`）。
- **版本发布（`.github/workflows/release.yml`）**：推送 `v*` 语义化标签（如 `v0.1.0`）或手动触发 `workflow_dispatch` 时运行。自动完成构建、单元测试、无头 WPF 界面自检、单文件发布、Inno Setup 安装包编译、生成 `SHA256SUMS.txt` 并创建 GitHub Release。

---

## 6. 贡献约定

- `Koda.Core` 保持不引用 Windows/WinRT/WPF 依赖，保证核心协议、DSP 与手势逻辑可独立测试与复用。
- 新增或修改用户可见文案时，同步通过 `KodaStrings.T(zh, en)` 提供中英文。
- 提交前请通过 `dotnet test Koda.slnx -c Release` 和 `dotnet ...\Koda.dll --self-test-ui`。
- Git 提交信息使用小写英文 Conventional Commits（如 `feat(ui): ...`、`fix(ble): ...`、`docs: ...`）。
