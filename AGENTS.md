# Koda — 开发者与 AI 助手入口

排查 Chromecast 语音遥控器（`G9N9N`）问题、分析 `koda.log` 或修改 Koda 代码前，请先阅读本文件与 `docs/` 目录。

## 文档导航

- [docs/index.md](docs/index.md) — 文档总目录
- [docs/hardware-and-protocol.md](docs/hardware-and-protocol.md) — 硬件识别（珠海杰理 `zhuhai_jieli` / `REV_011B` 实测数据与 Google 原厂对比）、BLE GATT UUID、ATVV 1.0 协议与固件特性
- [docs/architecture.md](docs/architecture.md) — 项目分层、实时语音与 ETW 按键链路、DSP 处理、快捷键注入、界面约定及跨平台扩展边界
- [docs/troubleshooting.md](docs/troubleshooting.md) — 常见故障、日志特征与排查步骤
- [docs/development.md](docs/development.md) — 本地构建、单元测试、无头 WPF 界面自检、截图生成与发布打包

## Windows 运行时路径

- **用户配置**：`%APPDATA%\Koda\config.json`
- **运行日志**：`%APPDATA%\Koda\logs\koda.log`（多数连接、录音与按键问题可直接通过末尾 100 行日志定位）
- **默认安装目录**：`%ProgramFiles%\Koda\Koda.exe`
- **本地唯一单文件输出**：`publish\Koda.exe`（不纳入 Git 跟踪；由 `scripts\publish.ps1` 固定覆盖该文件，禁止新建 `publish\win-x64-v*`、`latest`、`single` 等临时版本子目录）

## 实测硬件指纹（珠海杰理 `0x011B`）

当前已在采用 **珠海杰理科技（Zhuhai Jieli）** BLE 芯片的替换款 G9N9N 遥控器上完成实机验证（Google 原厂 G9N9N 遵循同一套 ATVV 1.0 / HID 协议，但尚未在原厂真机上实测）：

| 特征项 | 实测值 |
|---|---|
| 蓝牙设备名 | `Chromecast Remote` |
| PnP 硬件 ID | `VID_18D1&PID_9450&REV_011B` |
| GATT 厂商名（`0x2A29`） | `zhuhai_jieli` |
| GATT 型号 / 固件 / 硬件版本 | `model='hid_mouse'`、`fw='0.0.1'`、`hw='CR PVT/MP0.0.1'` |
| ATVV 语音服务 | `AB5E0001-5A21-4F05-BC7D-AF01F617B664`（`TX` `0002`、`Audio` `0003`、`Control` `0004`） |
| 杰理私有服务 | `0000AE40-0000-1000-8000-00805F9B34FB` |
| ETW 提供程序 | `Microsoft-Windows-Bluetooth-Bthport`（`8a1f9517-3a8c-4a9e-a018-4f17a200f277`，Event `402`） |

## 常用构建与验证命令

```powershell
# 1. 运行单元测试
dotnet test Koda.slnx -c Release

# 2. 无头 WPF 界面自检（通过 dotnet 启动 Koda.dll，避免触发 Koda.exe 的 UAC 提权弹窗）
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --self-test-ui

# 3. 重新生成中英文深浅色界面截图
dotnet src\Koda.App\bin\Release\net10.0-windows10.0.19041.0\Koda.dll --render-preview docs\images

# 4. 本地打包单文件可执行程序（固定覆盖 publish\Koda.exe）
.\scripts\publish.ps1
```

## 代码修改约束

1. **界面零布局抖动**：顶部导航胶囊（`HeaderNavPill`）不因 `HeaderRecordingPill` 显隐偏移；`GainAdviceRow` 保持固定高度，不因建议按钮显隐挤压下方控件；`NoticeBanner` 位于顶部覆盖层（`Panel.ZIndex="50"`）。以上三项均在 `--self-test-ui` 中自动断言。
2. **双语界面一致**：用户可见文本统一通过 `KodaStrings` 提供中英文；单元测试不得依赖宿主机系统语言。
3. **文字层不直接挂 `DropShadowEffect`**：阴影放在不响应命中的兄弟 `Border` 上，避免 WPF 栅格化导致文字发虚。
4. **文档与提交规范**：`docs/` 下的文档统一使用中文；Git 提交信息使用小写英文 Conventional Commits（`<type>(<scope>): <summary>`）。
