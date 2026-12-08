# Koda Documentation

Koda is a dedicated Windows voice and button studio for the **Google Chromecast Voice Remote (`G9N9N`)**, engineered specifically for real-time BLE ATVV 16 kHz voice streaming and full button remapping — including the widespread **Zhuhai Jieli (`zhuhai_jieli` / `REV_011B`)** aftermarket G9N9N hardware.

## Guides

| Document | Audience | What It Covers |
|---|---|---|
| [Hardware & Protocol Reference](hardware-and-protocol.md) | Users, Diagnostics, AI Agents | Identifying genuine Google vs. Zhuhai Jieli `0x011B` remotes, BLE GATT UUIDs, ATVV 1.0 packet flow, firmware quirks, and button HID usage codes |
| [Architecture Overview](architecture.md) | Developers, AI Agents | Solution modules, concurrent BLE ATVV + WASAPI audio pipeline, 4 ms BthPort ETW button hook, DSP & GainAdvisor, input injection, and UI architecture |
| [Troubleshooting Guide](troubleshooting.md) | Users, Support, AI Agents | Diagnosing focus/UIPI blocks, VB-CABLE silent audio, 60-second cutoffs, ETW capture issues, stale battery readings, and BLE reconnect problems |
| [Development & Release Guide](development.md) | Contributors | Local build setup, unit testing, headless WPF UI self-tests, automated screenshot rendering, single-file publishing, and Inno Setup releases |

## Quick Links

- [README (English)](../README.md) · [简体中文说明](../README.zh-CN.md)
- [AGENTS.md](../AGENTS.md) — Compact entry point for AI assistants
- Runtime logs: `%APPDATA%\Koda\logs\koda.log`
- User configuration: `%APPDATA%\Koda\config.json`
