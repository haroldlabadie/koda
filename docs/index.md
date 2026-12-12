# Koda 文档目录

Koda 是面向 **Google Chromecast 语音遥控器（G9N9N）** 的 Windows 语音输入与按键映射工具，已在 **珠海杰理（`zhuhai_jieli` / `REV_011B`）** 方案硬件上完成实机验证。

## 文档列表

| 文档 | 适用读者 | 内容说明 |
|---|---|---|
| [硬件与协议参考](hardware-and-protocol.md) | 用户、排障、协议研究 | 珠海杰理 `0x011B` 实机指纹与原厂差异、BLE GATT 服务表、ATVV 1.0 协议、固件特性与按键键值表 |
| [系统架构说明](architecture.md) | 开发者、贡献者 | 工程分层、BLE ATVV 语音链路、4 ms BthPort ETW 按键链路、DSP 与增益建议、快捷键注入及跨平台扩展边界 |
| [故障排查手册](troubleshooting.md) | 用户、技术支持 | 管理员焦点隔离（UIPI）、无声/音量过小、60 秒续麦、ETW 监听异常、电量固定 88% 原因及蓝牙重连排查 |
| [开发与发布指南](development.md) | 贡献者 | 环境要求、构建与单元测试、无头 WPF 界面自检、截图生成、安装包制作与 GitHub Actions 流程 |

## 常用入口

- [README（英文）](../README.md) · [README（简体中文）](../README.zh-CN.md)
- [AGENTS.md](../AGENTS.md) — 开发者与 AI 助手快速入口
- 运行日志：`%APPDATA%\Koda\logs\koda.log`
- 用户配置：`%APPDATA%\Koda\config.json`
