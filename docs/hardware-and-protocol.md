# 硬件与协议参考

本文记录 Chromecast 语音遥控器（`G9N9N`）在 Windows 上的 BLE GATT 结构、PnP 设备标识、ATVV 1.0 语音协议与实测固件特性。

---

## 1. 硬件版本与实测状态

目前市面上存在外观几乎一致的两种 G9N9N 遥控器：Google 原厂版本，以及采用 **珠海杰理科技（Zhuhai Jieli）** BLE 芯片方案的第三方替换款。后者沿用了相同的蓝牙名称 `Chromecast Remote` 和 Google 的 PnP 标识 `VID_18D1&PID_9450`，但固件行为和 GATT 服务有明显区别。

- **珠海杰理方案（`zhuhai_jieli` / `REV_011B`）**：**已完成完整实机测试与长期日常使用验证**。
- **Google 原厂 G9N9N**：Koda 按标准 ATVV 1.0 与 HID 协议实现，理论兼容，但**尚未在原厂真机上实测**。

### 指纹对比

| 识别项 | 珠海杰理替换款（已实测） | Google 原厂 G9N9N（参考特征，未实测） |
|---|---|---|
| 蓝牙设备名 | `Chromecast Remote` | `Chromecast Remote` |
| PnP VID / PID | `VID_18D1&PID_9450` | `VID_18D1&PID_9450` |
| PnP 版本号（`0x2A50`） | **`REV_011B`**（`0x011B`） | 官方批次版本号 |
| GATT 厂商名（`0x2A29`） | **`zhuhai_jieli`** | `Google` |
| GATT 型号（`0x2A24`） | **`hid_mouse`** | 官方型号字符串 |
| GATT 固件 / 硬件版本 | `0.0.1` / `CR PVT/MP0.0.1` | 官方多段版本号（如 `24.x` / `26.x`） |
| 私有 BLE 服务 | **`0000AE40-0000-1000-8000-00805F9B34FB`** | 无 `0xAE40` 服务 |
| ATVV 语音服务 | `AB5E0001-5A21-4F05-BC7D-AF01F617B664`（`ATVV 0x0100`，`frame=247B`） | `AB5E0001-5A21-4F05-BC7D-AF01F617B664` |
| 60 秒录音限制 | 满 60.0 秒（3,750 包）硬断麦，忽略 `MIC_EXTEND` | 标准 ATVV 支持 `MIC_EXTEND` |

### 在 Windows 上快速核对硬件型号

遥控器配对后，在 PowerShell 中运行以下命令即可查看设备标识：

```powershell
Get-PnpDevice -FriendlyName "*Chromecast*" | ForEach-Object {
    [PSCustomObject]@{
        FriendlyName = $_.FriendlyName
        Status       = $_.Status
        InstanceId   = $_.InstanceId
    }
}
```

若 `InstanceId` 中包含 `VID&0218d1_PID&9450_REV&011b`，或在 `koda.log` 中看到：

```text
Hardware info: mfr='zhuhai_jieli', model='hid_mouse', fw='0.0.1', hw='CR PVT/MP0.0.1', vid=0x18D1, pid=0x9450, ver=0x011B
```

即表示该设备为珠海杰理 `0x011B` 方案。

---

## 2. BLE GATT 服务表（`zhuhai_jieli` 实机抓包）

| Service UUID | 服务名称 | 在 Koda 中的用途 |
|---|---|---|
| `00001800-0000-1000-8000-00805F9B34FB` | Generic Access（GAP） | 设备名称（`Chromecast Remote`） |
| `00001801-0000-1000-8000-00805F9B34FB` | Generic Attribute | GATT 服务变更通知 |
| `0000180A-0000-1000-8000-00805F9B34FB` | Device Information（DIS） | 读取 `0x2A24` 型号、`0x2A26` 固件、`0x2A27` 硬件、`0x2A29` 厂商、`0x2A50` PnP ID |
| `0000180F-0000-1000-8000-00805F9B34FB` | Battery Service（BAS） | 使用 `BluetoothCacheMode.Uncached` 读取 `0x2A19` 并订阅 Notify |
| `00001812-0000-1000-8000-00805F9B34FB` | HID over GATT（HOGP） | 暴露 5 个 Windows HID 集合（`Col01` 键盘、`Col02` 消费控制、`Col03` 鼠标、`Col04/Col05` 厂商自定义） |
| `AB5E0001-5A21-4F05-BC7D-AF01F617B664` | Android TV Voice（ATVV） | 语音控制与音频流通道（`TX` `AB5E0002`、`Audio` `AB5E0003`、`Control` `AB5E0004`） |
| `D343BFC0-5A21-4F05-BC7D-AF01F617B664` | Google 遥控器扩展服务 | G9N9N 配置文件自带服务 |
| `0000AE40-0000-1000-8000-00805F9B34FB` | 珠海杰理私有服务 | 识别杰理固件的特征服务 |

---

## 3. ATVV 1.0 语音协议

Koda 通过 WinRT `GattCharacteristic` 直接通信：

- **Service**：`AB5E0001-5A21-4F05-BC7D-AF01F617B664`
- **Host → Remote（`TX`）**：`AB5E0002-5A21-4F05-BC7D-AF01F617B664`
- **Remote → Host（`Audio`）**：`AB5E0003-5A21-4F05-BC7D-AF01F617B664`（Notify）
- **Remote → Host（`Control`）**：`AB5E0004-5A21-4F05-BC7D-AF01F617B664`（Notify）

### 常用控制码

| Opcode | 方向 | 名称 | ATVV 1.0 载荷说明 |
|---|---|---|---|
| `0x0A` | Host → Remote | `GET_CAPS` | `[0x0A, 0x01, 0x00, 0x00, 0x03, 0x03]` |
| `0x0B` | Remote → Host（Control） | `CAPS_RESP` | 返回版本（`0x0100`）、编解码器（`0x02` = IMA-ADPCM 16 kHz）、交互模式、帧长（`0x011B` 为 `247B`） |
| `0x0C` | Host → Remote | `MIC_OPEN` | `[0x0C, 0x00]` |
| `0x04` | Remote → Host（Control） | `AUDIO_START` | `[0x04, interaction, codec, sessionId]` |
| `0x0A` | Remote → Host（Control） | `AUDIO_SYNC` | 同步 IMA-ADPCM `predictor` 与 `stepIndex` |
| `0x0E` | Host → Remote | `MIC_EXTEND` | `[0x0E, sessionId]`（`0x011B` 固件忽略） |
| `0x0D` | Host → Remote | `MIC_CLOSE` | `[0x0D, sessionId]` |
| `0x00` | Remote → Host（Control） | `AUDIO_STOP` | `[0x00, reason]` |
| `0x08` | Remote → Host（Control） | `START_SEARCH` | 物理语音助手键按下时由遥控器主动上报 |

### 音频格式

- **编码**：IMA-ADPCM，解码输出 16 kHz、16-bit 单声道 PCM（32,000 B/s）
- **`0x011B` 实测速率**：`frame=247B`，约 62.5 包/秒（约 16 ms/帧）

---

## 4. 实测确认的珠海杰理 `0x011B` 固件特性与应对方式

1. **按键后约 15 ms 射频唤醒窗口**
   - 遥控器空闲时处于 BLE 休眠间隙，仅在发送 HID 按键报告后的极短窗口内保持射频活跃。
   - 普通 HID 轮询或 UI 线程转发容易错过唤醒窗口，且无法捕获厂商键（`Netflix`、`YouTube`、`Power`、`Input`）。
   - **应对**：通过 Windows `BthPort` ETW（Event `402`）配合 4 ms 高精度等待定时器捕获原始按键事件，纯「智能语音」按键直接在 ETW 回调线程发送 `MIC_OPEN`，实测开麦耗时约 16–47 ms。

2. **60.0 秒硬断麦与约 1.5 秒重开麦初始化延迟**
   - `0x011B` 忽略 `MIC_EXTEND`，录音满 60.0 秒（3,750 包）后强制停止。
   - 实测重发 `MIC_CLOSE` + `MIC_OPEN` 时，`stopAck` 仅 15–16 ms、`startAck` 仅 46–63 ms，但固件内部重新初始化 ADC/编码器需耗时约 **1,500 ms** 才会送出新音频首包。
   - **应对**：`VoiceRenewalPolicy` 在录音满 **42 秒** 后监测语间停顿，默认在 **450 ms** 静音停顿时触发续期（52 秒起放宽至 **260 ms**，57.5 秒强制兜底），尽量把 ~1.5 秒空白放在句间而不是词中。

3. **物理语音键行为与误触 `F5`**
   - 物理语音键由固件直接走 ATVV `START_SEARCH`，不能作为普通键重映射，且在 Windows 上可能伴随误发 `F5`。
   - **应对**：`NativeSmartToggleState` 专门处理物理语音键的按一下/按住判定，并在开麦阶段拦截误触 `F5`。

4. **电量特征值 `0x2A19` 长期返回 `88%`（`0x58`）**
   - 在实机上连续多日执行 `BluetoothCacheMode.Uncached` 非缓存空中 GATT 读取，每次耗时约 80–1,200 ms，固件始终返回 `0x58`（十进制 `88`），Windows 蓝牙驱动侧刷新同样得到 `88`。
   - 结合其 GATT 型号字符串为 `hid_mouse`、固件版本为 `0.0.1`，高度疑似该方案基于杰理标准 HID Demo 修改时未接入真实电池电压 ADC，或在极粗电压分档下长期上报固定值 `88`。Koda 仍按规范使用非缓存读取并如实显示遥控器返回值。

---

## 5. 按键 HID Consumer Usage 映射表

全部 14 颗可映射按键及物理语音键的解码定义见 [G9N9NButtons.cs](../src/Koda.Core/Protocol/G9N9NButtons.cs)：

| 物理按键 | Consumer Usage ID | 是否可自定义 | 出厂默认映射 |
|---|---|---|---|
| 方向键 `Up / Down / Left / Right` | `0x0042 / 0x0043 / 0x0044 / 0x0045` | 是 | 上/下/左/右方向键（长按连发） |
| 确认 `OK` | `0x0041` | 是 | 回车（长按 `Ctrl+Enter`） |
| 返回 `Back` | `0x0224` | 是 | `Esc` |
| 主页 `Home` | `0x0223` | 是 | 任务视图 |
| 静音 `Mute` | `0x00E2` | 是 | 系统静音切换 |
| `YouTube` | `0x0077` | 是 | 上一曲（双击下一曲） |
| `Netflix` | `0x0078` | 是 | **智能语音**（ETW 快速开麦） |
| 电源 `Power` | `0x019E` | 是 | 退格（长按连发） |
| 输入源 `Input` | `0x0189` / `0x0089` | 是 | 播放 / 暂停 |
| 音量 `+ / -` | `0x00E9 / 0x00EA` | 是 | 音量增 / 减（长按连发） |
| 语音助手键 `Assistant` | `0x0221` + ATVV `0x08` | 仅切换语音模式 | 智能语音（按一下说话 / 按住说话） |
