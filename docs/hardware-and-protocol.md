# Hardware & Protocol Reference

This document records the verified BLE GATT structure, Windows PnP identifiers, and firmware behaviors of the **Chromecast Voice Remote (`G9N9N`)**, with particular focus on the aftermarket **Zhuhai Jieli (`zhuhai_jieli` / `REV_011B`)** variant commonly sold online as a replacement Google TV remote.

---

## 1. Genuine Google G9N9N vs. Zhuhai Jieli (`0x011B`) Replacement

Outwardly, aftermarket G9N9N replacement remotes look nearly identical to the official Google Chromecast with Google TV remote and advertise the exact same Bluetooth name (`Chromecast Remote`) and Google USB/BLE Vendor & Product IDs (`VID_18D1&PID_9450`).

Internally, however, many aftermarket units are powered by a **Zhuhai Jieli Technology Co., Ltd. (珠海杰理科技)** BLE SoC running JieLi's ATVV-compatible firmware. Their firmware behaves very differently from official Google firmware when paired directly with Windows.

### Fingerprint Comparison

| Identifier | Genuine Google G9N9N | Zhuhai Jieli Aftermarket G9N9N |
|---|---|---|
| BLE Device Name | `Chromecast Remote` | `Chromecast Remote` |
| PnP Vendor / Product ID | `VID_18D1&PID_9450` (`VIDSource=2`) | `VID_18D1&PID_9450` (spoofed Google VID/PID) |
| PnP Revision (`0x2A50` ProductVersion) | Official revision (varies by batch) | **`REV_011B`** (`0x011B`) |
| GATT Manufacturer Name (`0x2A29`) | `Google` | **`zhuhai_jieli`** |
| GATT Firmware Revision (`0x2A26`) | Official multi-part version (e.g. `24.7`, `26.x`) | **`0.0.1`** |
| Proprietary BLE Service | None (`0xAE40` absent) | **`0000AE40-0000-1000-8000-00805F9B34FB`** |
| ATVV Voice Service | `AB5E0001-5A21-4F05-BC7D-AF01F617B664` | `AB5E0001-5A21-4F05-BC7D-AF01F617B664` (`ATVV 0x0100`, `frame=247B`) |
| 60 s Mic Window | Supports `MIC_EXTEND` | **Hard 60.0 s (3,750-packet) cutoff**; ignores `MIC_EXTEND` |

### How to Inspect Your Remote on Windows

Run this PowerShell snippet while the remote is paired (no extra tools required):

```powershell
Get-PnpDevice -FriendlyName "*Chromecast*" | ForEach-Object {
    [PSCustomObject]@{
        FriendlyName = $_.FriendlyName
        Status       = $_.Status
        InstanceId   = $_.InstanceId
    }
}
```

If `InstanceId` contains `VID&0218d1_PID&9450_REV&011b` (or Koda's `koda.log` logs `mfr='zhuhai_jieli', fw='0.0.1', vid=0x18D1, pid=0x9450, ver=0x011B`), your remote is the Zhuhai Jieli `0x011B` variant. Koda supports both official Google G9N9N units and Zhuhai Jieli `0x011B` units automatically.

---

## 2. BLE GATT Service Map

Captured from a live `zhuhai_jieli` `REV_011B` unit paired on Windows 11:

| Service UUID | Name | Role in Koda |
|---|---|---|
| `00001800-0000-1000-8000-00805F9B34FB` | Generic Access (GAP) | Device name (`Chromecast Remote`) |
| `00001801-0000-1000-8000-00805F9B34FB` | Generic Attribute | GATT service change |
| `0000180A-0000-1000-8000-00805F9B34FB` | Device Information (DIS) | Reads `0x2A24` Model, `0x2A26` Firmware (`0.0.1`), `0x2A27` Hardware Rev, `0x2A29` Manufacturer (`zhuhai_jieli`), `0x2A50` PnP ID (`0x18D1 / 0x9450 / 0x011B`) |
| `0000180F-0000-1000-8000-00805F9B34FB` | Battery Service (BAS) | Reads `0x2A19` Battery Level with `BluetoothCacheMode.Uncached` + subscribes to Notify |
| `00001812-0000-1000-8000-00805F9B34FB` | HID over GATT (HOGP) | Exposes 5 Windows HID collections (`Col01` Keyboard, `Col02` Consumer Control, `Col03` Mouse, `Col04`/`Col05` Vendor-defined) |
| `AB5E0001-5A21-4F05-BC7D-AF01F617B664` | Android TV Voice (ATVV) | Primary voice transport (`TX` `AB5E0002`, `Audio` `AB5E0003`, `Control` `AB5E0004`) |
| `D343BFC0-5A21-4F05-BC7D-AF01F617B664` | Google Remote Vendor Service | Present on G9N9N profile |
| `0000AE40-0000-1000-8000-00805F9B34FB` | Zhuhai Jieli Proprietary Service | Fingerprints JieLi BLE firmware |

---

## 3. ATVV 1.0 Voice Protocol

Koda implements Android TV Voice Service (`ATVV`) directly over WinRT `GattCharacteristic`:

- **Service**: `AB5E0001-5A21-4F05-BC7D-AF01F617B664`
- **Host → Remote (`TX`)**: `AB5E0002-5A21-4F05-BC7D-AF01F617B664`
- **Remote → Host (`Audio`)**: `AB5E0003-5A21-4F05-BC7D-AF01F617B664` (Notify)
- **Remote → Host (`Control`)**: `AB5E0004-5A21-4F05-BC7D-AF01F617B664` (Notify)

### Opcodes

| Opcode | Direction | Name | Payload (ATVV 1.0) |
|---|---|---|---|
| `0x0A` | Host → Remote | `GET_CAPS` | `[0x0A, 0x01, 0x00, 0x00, 0x03, 0x03]` |
| `0x0B` | Remote → Host (Control) | `CAPS_RESP` | Version (`0x0100`), supported codecs (`0x02` = IMA-ADPCM 16 kHz), interaction flags, frame size (247 B on `0x011B`) |
| `0x0C` | Host → Remote | `MIC_OPEN` | `[0x0C, 0x00]` |
| `0x04` | Remote → Host (Control) | `AUDIO_START` | `[0x04, interaction, codec, sessionId]` |
| `0x0A` | Remote → Host (Control) | `AUDIO_SYNC` | Frame sync / IMA-ADPCM predictor & step index resynchronization |
| `0x0E` | Host → Remote | `MIC_EXTEND` | `[0x0E, sessionId]` (ignored by `0x011B`) |
| `0x0D` | Host → Remote | `MIC_CLOSE` | `[0x0D, sessionId]` |
| `0x00` | Remote → Host (Control) | `AUDIO_STOP` | `[0x00, reason]` |
| `0x08` | Remote → Host (Control) | `START_SEARCH` | Hardware Assistant button pressed |

### Audio Format

- **Codec**: IMA-ADPCM, 16 kHz, 16-bit mono PCM output (`32000` bytes/sec decoded)
- **Packet rate on `0x011B`**: `frame=247B`, ~62.5 packets/sec (~16 ms per frame)

---

## 4. Confirmed Zhuhai Jieli `0x011B` Firmware Quirks & Koda's Mitigations

Every workaround below was validated against packet captures and live session telemetry on `0x011B` hardware:

1. **~15 ms Post-HID Radio Wake Window**
   - When idle, the remote sleeps between BLE connection intervals and briefly wakes its radio when a button HID notification is sent.
   - Standard Windows HID / Raw Input / UI thread polling is too slow or misses vendor buttons (`Netflix`, `YouTube`, `Input`, `Power`).
   - **Mitigation**: Koda captures raw HCI/ACL packets via Windows `BthPort` ETW (`Event 402`), flushed on a 4 ms high-resolution waitable timer, and triggers `MIC_OPEN` directly on the ETW callback thread for pure `SmartVoice` buttons (such as **Netflix**), achieving ~16–45 ms open latency.

2. **Hard 60.0 s (3,750-Packet) Cutoff & ~1.5 s Firmware Restart Delay**
   - `0x011B` firmware ignores `MIC_EXTEND` (`0x0E`) and unconditionally terminates audio at 60.0 s (`3750` packets).
   - Closing (`MIC_CLOSE`) and immediately reopening (`MIC_OPEN`) succeeds at the GATT level quickly (`stopAck` ~15 ms, `startAck` ~46–63 ms), but the JieLi firmware takes **~1,500 ms** after `AUDIO_START` before its ADC/codec delivers the first new audio packet.
   - **Mitigation**: `VoiceRenewalPolicy` does not renew mid-sentence at a fixed timestamp. Instead, starting at **42 s**, it watches the pre-gain audio envelope against an adaptive noise floor and renews during a natural **450 ms speech pause** (tightening to **260 ms** at 52 s, with a hard fallback at **57.5 s**).

3. **Hardware Assistant Button Quirks**
   - Pressing the physical Assistant button triggers `START_SEARCH` (`0x08`) in firmware rather than acting as a generic remappable HID key, and can emit a stray keyboard `F5` scan code on Windows.
   - Rapid taps on `0x011B` can exhibit delayed release signaling.
   - **Mitigation**: `NativeSmartToggleState` tracks Assistant button press/release timing cleanly for both tap-to-talk and hold-to-talk, and Koda suppresses stray `F5` bleed while voice is opening.

4. **Windows Stale BLE Battery Cache (`DEVPKEY_Bluetooth_BatteryLevel`)**
   - Windows caches GATT Battery Level (`0x2A19`) in PnP device properties for hours or days; calling WinRT `ReadValueAsync()` with the default `BluetoothCacheMode.Cached` keeps returning the stale percentage (for example, stuck at `88%`).
   - **Mitigation**: `G9N9NBluetoothLink` retains `_batteryService` for the full connection lifetime, opens the Battery Service and reads `0x2A19` using `BluetoothCacheMode.Uncached`, subscribes to battery notifications, polls uncached every 10 minutes while idle, and refreshes on demand when clicking **Recheck**.

---

## 5. Button HID Consumer Usage Map

All 14 mappable buttons (plus the hardware Assistant button) are decoded from BLE ATT HID input reports in [G9N9NButtons.cs](../src/Koda.Core/Protocol/G9N9NButtons.cs):

| Physical Button | Consumer Usage ID | Remappable | Default Single Click |
|---|---|---|---|
| `Up` / `Down` / `Left` / `Right` | `0x0042` / `0x0043` / `0x0044` / `0x0045` | Yes | Arrow Up / Down / Left / Right (Hold-Repeat) |
| `OK` | `0x0041` | Yes | Enter |
| `Back` | `0x0224` | Yes | Escape |
| `Home` | `0x0223` | Yes | None |
| `Mute` | `0x00E2` | Yes | Mute Toggle |
| `YouTube` | `0x0077` | Yes | Previous Track (Double: Next, Long: Play/Pause) |
| `Netflix` | `0x0078` | Yes | **Smart Voice** (Zero-hop ETW fast path) |
| `Power` | `0x019E` | Yes | None |
| `Input` | `0x0189` / `0x0089` | Yes | None |
| `Volume +` / `Volume -` | `0x00E9` / `0x00EA` | Yes | Volume Up / Down (Hold-Repeat) |
| `Assistant` (Voice) | `0x0221` + ATVV `0x08` | Voice mode only | Smart Voice (Tap / Hold to Talk) |
