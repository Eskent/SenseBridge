# SenseBridge — DualSense / DualShock 4 protocol notes

Every constant used in code must appear here with a source. Code comments reference
the section (e.g. `// PROTOCOL.md §2.3`).

## Sources

| Tag | Source | License | Use |
|---|---|---|---|
| **[LNX]** | Linux `drivers/hid/hid-playstation.c` (torvalds/linux `master`, read 2026-12-19). Cited by symbol name. | GPL-2.0 | Facts only, no code copied |
| **[NLK]** | Nielk1, gist `6d54cc2c00d2201ccb8c2720ad7538db` "TriggerEffectGenerator" | MIT | Trigger effect byte packing, ported with attribution (see THIRD_PARTY.md) |
| **[SAX]** | egormanga/SAxense `SAxense.c` | MPL-2.0 | Facts only (BT haptics report 0x32) |
| **[DSZ]** | MaximumFreak/dsz `6d60e23` (README, `crates/dsz/src/virt/usbip/*`, `crates/ds-proto/src/virtual_pad.rs`) | MIT | Speaker 0x39, architecture; Xbox 360 descriptors ported with attribution (THIRD_PARTY.md) |
| **[UIP]** | vadimgrn/usbip-win2 `include/usbip/vhci.h`, `consts.h` (clone at 0.9.8.2); Linux `Documentation/usb/usbip_protocol.rst` | BSD-2 / GPL-2.0 docs | Facts only (USB/IP wire format, plug-in IOCTL) |
| **[HHD]** | nefarius/HidHide `HidHide/src/ControlDevice.c`, `HidHideCLI` | MIT | Facts only (control device IOCTLs and access rights) |
| **[XIN]** | Microsoft xinput.h (`XINPUT_GAMEPAD_*`) | Microsoft SDK | Button bits of the Xbox 360 report |
| **[SDL]** | SDL `src/joystick/hidapi/SDL_hidapi_ps5.c` (libsdl-org/SDL), comment on the player LED byte | zlib | Facts only (bit 5 = no fade-in) |
| **[DTP]** | dogtopus DualSense HID descriptor/report gist (linked from Ohjurot/DualSense-Windows README) | — | Field names in the 27 "reserved" bytes of the output report |
| **[DTS]** | nsfm/dualsense-ts `src/hid/command.ts` | LGPL-3.0 | Facts only (audio flags, power save bits, rumble-mode note) |
| **[LAB]** | Measured on Bohdan's DualSense V1 (CFI-ZCT1) via Lab | — | Confirmation |

Status column: ✅ confirmed by two sources or by [LAB]; ⚠ single source, verify in Lab; ❓ sources disagree.

---

## 1. Device IDs

| Device | VID | PID | Source |
|---|---|---|---|
| DualSense | `054C` | `0CE6` | [LNX] `USB_DEVICE_ID_SONY_PS5_CONTROLLER` ✅ |
| DualSense Edge | `054C` | `0DF2` | [LNX] `USB_DEVICE_ID_SONY_PS5_CONTROLLER_2` ✅ |
| DualShock 4 v1 | `054C` | `05C4` | [LNX] `USB_DEVICE_ID_SONY_PS4_CONTROLLER` ✅ |
| DualShock 4 v2 | `054C` | `09CC` | [LNX] `USB_DEVICE_ID_SONY_PS4_CONTROLLER_2` ✅ |

Transport (USB / BT) is taken from hidapi `hid_device_info.bus_type` (1 = USB, 2 = Bluetooth).

## 2. CRC32 (Bluetooth)

- Standard CRC-32 (IEEE, reflected, poly `0xEDB88320`, init `0xFFFFFFFF`, final XOR `0xFFFFFFFF`).
- A one-byte **seed prefix** is fed before the report bytes [LNX] `ps_check_crc32`, `PS_*_CRC32_SEED`:

| Seed | Use |
|---|---|
| `0xA1` | input reports |
| `0xA2` | output reports |
| `0xA3` | feature reports (BT only) |

- CRC covers `seed || report[0 .. len-4)` (report ID included), stored little-endian in the last 4 bytes.
- Equivalent: CRC32 of `report[0..len-4)` with init `~crc32(seed)`. [SAX] uses `crc = ~0xEADA2D49` as the precomputed state
  after seed `0xA2` — consistent. ✅

## 3. DualSense input

### 3.1 Report framing

| Mode | ID | Size | Payload offset | Source |
|---|---|---|---|---|
| USB | `0x01` | 64 | 1 | [LNX] `DS_INPUT_REPORT_USB(_SIZE)` ✅ [LAB] 250 Hz on V1, interval 3.8–4.2 ms |
| BT full | `0x31` | 78 | 2 (byte 1 = BT seq/tag) | [LNX] `DS_INPUT_REPORT_BT(_SIZE)` ✅ |
| BT simple | `0x01` | 10 | 1 | ⚠ layout DS4-like, see 3.4 |

BT full mode is enabled by reading feature report `0x05` (calibration) once after connect. [LNX] comment in
`dualsense_create` + spec §6. ⚠

### 3.2 Common payload (`struct dualsense_input_report` [LNX], offsets relative to payload)

| Off | Size | Field |
|---|---|---|
| 0 | 1 | left stick X (0..255, 128 center) |
| 1 | 1 | left stick Y |
| 2 | 1 | right stick X |
| 3 | 1 | right stick Y |
| 4 | 1 | L2 analog |
| 5 | 1 | R2 analog |
| 6 | 1 | sequence number |
| 7 | 4 | buttons[0..3] (see 3.3) |
| 11 | 4 | reserved |
| 15 | 6 | gyro X,Y,Z — int16 LE (pitch, yaw, roll) |
| 21 | 6 | accel X,Y,Z — int16 LE |
| 27 | 4 | sensor timestamp, uint32 LE, units of 0.33 µs [LNX] |
| 31 | 1 | reserved |
| 32 | 8 | touch points ×2 (3.5) — [LAB] idle contact bytes `0x92`/`0x8F` (bit 7 = inactive) ✅ |
| 40 | 12 | reserved (contains trigger status, see [DTP] ⚠) |
| 52 | 3 | status[0..2] (3.6) |
| 55 | 8 | reserved |

### 3.3 Buttons [LNX] `DS_BUTTONS*`

| Byte | Bits |
|---|---|
| buttons[0] | 0-3 hat (0=N,1=NE,…,7=NW, 8=released), 4 Square, 5 Cross, 6 Circle, 7 Triangle |
| buttons[1] | 0 L1, 1 R1, 2 L2, 3 R2, 4 Create, 5 Options, 6 L3, 7 R3 |
| buttons[2] | 0 PS, 1 Touchpad click, 2 Mic mute; Edge: 4 Fn1, 5 Fn2, 6 left paddle, 7 right paddle |

### 3.4 BT simple report `0x01` (before full mode) ⚠

Assumed same as DS4 minimal (`DS4_INPUT_REPORT_BT_MINIMAL`, 10 bytes): `[1..4]` sticks, `[5..7]` buttons (DS4 bit
layout), `[8]` L2, `[9]` R2. Only shown in Lab until full mode starts. Verify on hardware.

### 3.5 Touch point (`struct dualsense_touch_point` [LNX])

| Off | Field |
|---|---|
| 0 | contact: bit 7 = **inactive**, bits 0-6 = touch id |
| 1 | x low 8 bits |
| 2 | bits 0-3: x high 4 bits; bits 4-7: y low 4 bits |
| 3 | y high 8 bits |

Range: x 0..1919, y 0..1079 [LNX] `DS_TOUCHPAD_WIDTH/HEIGHT`.

### 3.6 Status [LNX] `DS_STATUS*`

- status[0] bits 0-3: battery level 0..10 (×10 %), bits 4-7: charging state: 0 discharging, 1 charging, 2 full,
  0xA/0xB error (voltage/temperature), 0xF unknown.
- Capacity mapping [LNX] `dualsense_parse_report`: discharging → `min(level*10+5, 100)`; charging → same; full → 100.
- status[1]: bit 0 headphones, bit 1 mic, bit 2 mic-mute LED state.

### 3.7 Sensors and calibration (feature `0x05`) [LNX] `dualsense_get_calibration_data`

Resolution: accel `DS_ACC_RES_PER_G = 8192`, gyro `DS_GYRO_RES_PER_DEG_S = 1024`.

Feature `0x05`, 41 bytes (BT: last 4 = CRC with seed `0xA3`). int16 LE at:

| Off | Field | Off | Field |
|---|---|---|---|
| 1 | gyro pitch bias | 19 | gyro speed plus |
| 3 | gyro yaw bias | 21 | gyro speed minus |
| 5 | gyro roll bias | 23 | acc X plus |
| 7 | gyro pitch plus | 25 | acc X minus |
| 9 | gyro pitch minus | 27 | acc Y plus |
| 11 | gyro yaw plus | 29 | acc Y minus |
| 13 | gyro yaw minus | 31 | acc Z plus |
| 15 | gyro roll plus | 33 | acc Z minus |
| 17 | gyro roll minus | | |

Formulas:
- gyro axis: `bias = axis_bias`, `numer = (speed_plus + speed_minus) * 1024`, `denom = axis_plus - axis_minus`;
  calibrated (LSB @ 1024/deg/s) = `(raw - bias) * numer / denom`.
- accel axis: `range2g = plus - minus`, `bias = plus - range2g/2`, `numer = 2 * 8192`, `denom = range2g`.
- If any `denom == 0` → fall back to nominal scale and log a warning. Nominal (our assumption, ⚠): gyro ≈16 LSB per
  deg/s (±2000 deg/s full scale), accel 8192 LSB per g.
- [LAB] 2026-12-19, DualSense V1 USB: calibration parsed OK; at rest accel ≈ (0.05, 1.03, 0.1) g, gyro within ±1 deg/s. ✅

## 4. DualSense output

### 4.1 Framing

| Mode | ID | Size | Layout | Source |
|---|---|---|---|---|
| USB | `0x02` | 63 | `[0]` ID, `[1..47]` common, 15 reserved | [LNX] `dualsense_output_report_usb` ✅ |
| BT | `0x31` | 78 | `[0]` ID, `[1]` seq_tag, `[2]` tag=`0x10`, `[3..49]` common, 24 reserved, `[74..77]` CRC (seed `0xA2`) | [LNX] `dualsense_output_report_bt` ✅ |

`seq_tag`: bits 4-7 = sequence number (0..15, +1 per report), bits 0-3 = 0 [LNX] `DS_OUTPUT_SEQ_NO/SEQ_TAG`.

### 4.2 Common block, 47 bytes (`dualsense_output_report_common` [LNX])

| Off | Field |
|---|---|
| 0 | valid_flag0 |
| 1 | valid_flag1 |
| 2 | motor right (weak / high-freq), 0..255 |
| 3 | motor left (strong / low-freq), 0..255 |
| 4 | headphone volume |
| 5 | speaker volume |
| 6 | mic volume |
| 7 | audio control |
| 8 | mute button LED: 0 off, 1 on, 2 pulse — [DTP] ✅ [LAB] |
| 9 | power save control (bit 4 = mic mute) |
| 10..20 | **right trigger effect** (11 bytes) [DTP] ✅ [LAB] |
| 21..31 | **left trigger effect** (11 bytes) [DTP] ✅ [LAB] |
| 32..36 | reserved |
| 37 | audio control 2 |
| 38 | valid_flag2 |
| 39..40 | reserved |
| 41 | lightbar setup (`0x02` = light out / release) |
| 42 | LED brightness |
| 43 | player LEDs: bits 0-4 = five LEDs ✅ [LAB]; bit 5 = instant, no fade-in [SDL] ⚠ untested — set by the animated LED modes (scanner, wave, battery) |
| 44,45,46 | lightbar R, G, B |

### 4.3 Valid flags [LNX] `DS_OUTPUT_VALID_FLAG*` (+[DTP] for trigger bits)

| Flag | Bit | Meaning |
|---|---|---|
| flag0 | 0 `0x01` | compatible vibration (rumble emulation) |
| flag0 | 1 `0x02` | haptics select |
| flag0 | 2 `0x04` | right trigger effect [DTP] ✅ [LAB] |
| flag0 | 3 `0x08` | left trigger effect [DTP] ✅ [LAB] |
| flag0 | 5 `0x20` | speaker volume |
| flag0 | 6 `0x40` | mic volume |
| flag0 | 7 `0x80` | audio control |
| flag1 | 0 `0x01` | mic mute LED |
| flag1 | 1 `0x02` | power save control |
| flag1 | 2 `0x04` | lightbar color |
| flag1 | 3 `0x08` | release LEDs |
| flag1 | 4 `0x10` | player LEDs |
| flag1 | 7 `0x80` | audio control 2 |
| flag2 | 1 `0x02` | lightbar setup |
| flag2 | 2 `0x04` | compatible vibration v2 (firmware update_version ≥ 2.21, always on Edge) |

Rumble [LNX] `dualsense_play_effect`: v1 → flag0 `0x01|0x02`; v2 → flag0 `0x02`, flag2 `0x04`.
flag0 bit 1 (haptics select) is read from every report: a report without it leaves rumble mode and the actuators
follow sound again [DTS] ✅ [LAB, §11].

At startup [LNX] `dualsense_reset_leds`: send flag2 `0x02` + lightbar_setup `0x02` to take the lightbar from the
BT-pairing blue animation.

### 4.4 Sound route and volumes [LNX] `dualsense_output_worker`, [DTS], [DSZ]

| Field | Meaning |
|---|---|
| flag0 `0x10` | headphone volume valid [DTS] [DSZ] |
| byte 4 | headphone volume `0x00..0x7F` |
| byte 5 | speaker volume, accepted `0x3D..0x64` [LNX] |
| byte 7 bits 5:4 | output path: 0 = L+R to the headset, 1 = L to the headset (mono), 2 = L headset + R speaker, 3 = R to the speaker, headset muted [LNX] [DTS] |
| byte 7 bits 0–3, 6–7 | microphone select (1 internal, 2 headset), echo / noise cancellation, mic mode [DTS] ⚠ |
| byte 9 | power save: `0x10` mute mic, `0x20` mute speaker, `0x40` mute headset, `0x80` mute haptics [DTS] ⚠ (mic mute also [LNX]) |
| byte 37 bits 2:0 | speaker preamp gain (Linux sets 2 = +6 dB) [LNX]; bit 4 beam forming [DTS] ⚠ |

SenseBridge sends, for a wired DualSense, either nothing (*don't change*), the speaker (flag0 `0x20|0x80`, flag1
`0x80`, path 3, preamp 2) or the headset (flag0 `0x10|0x20|0x80`, speaker volume 0, path 0), in every report while
set. After power-on the path is 0: without this the speaker stays silent ✅ [LAB: the PC's sound copied to channels
1–2 with path 3 is heard by the controller's own microphone at 0.4–0.7 peak; without the route, nothing].

## 5. Trigger effects (11 bytes per trigger) [NLK]

[LAB] 2026-12-19, DualSense V1 over USB (Bohdan): Weapon, Feedback, Vibration felt as expected; lightbar,
player LEDs, mute LED (on / pulse) and rumble work. Bluetooth output still unverified on hardware.

Byte 0 = mode. Zones: 10 positions (0..9). "Force/amplitude zones" are packed 3 bits per zone into a uint32 LE,
"active zones" are a uint16 LE bitmask.

| Effect | Mode | Params | Bytes |
|---|---|---|---|
| Off | `0x05` | — | [0]=0x05, rest 0 |
| Feedback | `0x21` | pos 0-9, strength 0-8 | [1-2] active zones (pos..9), [3-6] force zones ((s-1)&7 per active zone) |
| Weapon | `0x25` | start 2-7, end start+1..8, strength 0-8 | [1-2] `(1<<start)|(1<<end)`, [3] strength-1 |
| Vibration | `0x26` | pos 0-9, amplitude 0-8, freq 0-255 | as Feedback with amplitude, [9] freq |
| Slope Feedback | → `0x21` | start 0-8, end start+1..9, startStr 1-8, endStr 1-8 | linear strengths → Multi-Position Feedback |
| Multi-Position Feedback | `0x21` | strength[10] 0-8 | per-zone force, zone active if >0 |
| Multi-Position Vibration | `0x26` | freq, amplitude[10] 0-8 | per-zone amplitude, [9] freq |
| Bow | `0x22` | start 0-8, end start+1..8, strength 0-8, snap 0-8 | [1-2] zones, [3-4] uint16 `(s-1)&7 | ((snap-1)&7)<<3` |
| Galloping | `0x23` | start 0-8, end start+1..9, firstFoot 0-6, secondFoot ff+1..7, freq | [1-2] zones, [3] `(second&7)|((first&7)<<3)`, [4] freq |
| Machine | `0x27` | start 0-8, end start+1..9, ampA 0-7, ampB 0-7, freq, period | [1-2] zones, [3] `(A&7)|((B&7)<<3)`, [4] freq, [5] period |
| Simple Feedback ("Rigid") | `0x01` | pos, strength | [1] pos, [2] strength |
| Simple Weapon | `0x02` | start, end, strength | [1] start, [2] end, [3] strength |
| Simple Vibration ("Pulse") | `0x06` | pos, amp, freq | [1] freq, [2] amp, [3] pos |
| Limited Feedback | `0x11` | pos, strength 0-10 | [1] pos, [2] strength |
| Limited Weapon | `0x12` | start ≥0x10, end ≤start+100, strength 0-10 | [1] start, [2] end, [3] strength |

Strength / amplitude 0 (or frequency 0 for vibrating effects) → Off. Invalid params → the factory returns `false`.

## 6. Feature reports

| ID | Size | Content | Source |
|---|---|---|---|
| `0x05` | 41 | calibration (§3.7) | [LNX] ✅ |
| `0x09` | 20 | pairing info: `[1..6]` controller MAC, little-endian (reverse for display) | [LNX] `dualsense_get_mac_address` ✅ [LAB] |
| `0x20` | 64 | firmware info: `[0x18]` uint32 hardware version, `[0x1C]` uint32 firmware version, `[0x2C]` uint16 update version | [LNX] `dualsense_get_firmware_info` ✅ [LAB]: hw `0x00000513`, fw `0x0110002A`, update `0x0630` |

Update version is compared as a raw uint16 (Linux: `DS_FEATURE_VERSION(2, 21)` = `0x0215`); we display it in hex.

Read-only. **We never send firmware-update feature reports** (rule 3).

## 7. DualShock 4

| Mode | ID | Size | Payload offset | Source |
|---|---|---|---|---|
| USB in | `0x01` | 64 | 1 | [LNX] ✅ |
| BT in (full) | `0x11` | 78 | 3 | [LNX] ✅ |
| BT in (minimal) | `0x01` | 10 | 1 | [LNX] ✅ |
| USB out | `0x05` | 32 | 1 | [LNX] ✅ |
| BT out | `0x11` | 78 | 3 (`[1]` hw_control `0xC0` + poll interval, `[2]` audio ctrl), CRC `0xA2` | [LNX] ✅ |
| feature calib USB | `0x02` | 37 | | [LNX] |
| feature calib BT | `0x05` | 41 | reading it enables full BT mode | [LNX] |
| feature pairing | `0x12` | 16 | `[1..6]` MAC | [LNX] |
| feature firmware | `0xA3` | 49 | | [LNX] |

Input common (`dualshock4_input_report_common`): 0-3 sticks, 4-6 buttons[3], 7 L2, 8 R2, 9-10 timestamp,
11 temperature, 12-17 gyro, 18-23 accel, 24-28 reserved, 29-30 status, 31 reserved.
Buttons: [0] hat + Square/Cross/Circle/Triangle (as DS), [1] L1 R1 L2 R2 Share Options L3 R3, [2] bit0 PS, bit1 touchpad.
Status[0]: bits 0-3 battery, bit 4 cable. Touch: after common, byte `num_touch_reports`, then 9-byte reports
(timestamp + 2 points as §3.5); touchpad 1920×942.

Output common (10 bytes): flag0 (`0x01` motor, `0x02` LED, `0x04` blink), flag1, reserved, motor right, motor left,
R, G, B, blink on, blink off.

DS4 sensor calibration: **not used in Phase 1** (raw values / nominal resolution) — layout differs USB vs BT. TODO Phase 2.

## 8. BT haptics — report `0x32` [SAX] ❓

- u8 PCM, 3000 Hz, 2 channels (L/R actuators), 64 bytes of samples per report = 32 stereo frames → 10.67 ms.
- Layout: `[0]` `0x32`, `[1]` tag/seq nibbles, then sub-packets with header `(pid, flags/size)`:
  `0x11` (7 bytes `FE 00 00 00 00 FF <counter>`), `0x12` (64 bytes samples). CRC32 seed `0xA2`, last 4 bytes.
- ❓ Size: the spec says 141 bytes + CRC; struct reading gives 1 + 1 + 137 + 4 = 143. Verify in Lab (Phase 3).

## 9. BT speaker — report `0x39` [DSZ] ⚠

Opus, 32 kHz, 160 kbit/s CBR, 2 frames per report (~21.3 ms per report), 3 silent packets of cushion at start.
Headset: stereo Opus sub-packet `0x16`. Details in Phase 3.

## 10. Windows Bluetooth radio check (Phase 2) — Windows SDK 10.0.26100 headers [SDK]

- Radios: `BluetoothFindFirstRadio` / `BluetoothGetRadioInfo` (`BLUETOOTH_RADIO_INFO`: dwSize@0, address@8,
  szName WCHAR[248]@16, ulClassofDevice@512, lmpSubversion@516, manufacturer@518, size 520).
- Version: `IOCTL_BTH_GET_LOCAL_INFO` = `CTL_CODE(FILE_DEVICE_BLUETOOTH 0x41, 0, METHOD_BUFFERED, FILE_ANY_ACCESS)` = `0x00410000`
  → `BTH_LOCAL_RADIO_INFO` (size 296): hciRevision@276, hciVersion@278, radioInfo.mfg@288, lmpSubversion@290, lmpVersion@292.
  Natural alignment, no `#pragma pack`. 🧪 (no radio on the dev PC to confirm).
- HCI/LMP version numbers: 6 = 4.0, 7 = 4.1, 8 = 4.2, 9 = 5.0, 10 = 5.1, 11 = 5.2, 12 = 5.3, 13 = 5.4, 14 = 6.0 (Bluetooth Core assigned numbers).
- Gaming dongles that hide the controller: 8BitDo VID `0x2DC8` ✅ [LAB] (`USB\VID_2DC8&PID_6013`, "8BitDo Ultimate 2").

## 11. USB audio (Phases 3, 6)

- A wired DualSense is also a USB Audio Class 1 sound device: four output channels at 48 kHz — 1–2 speaker or
  headset, 3–4 left and right actuator — and a microphone ✅ [DSZ] [LAB: Windows mixes it as 4 ch 48 kHz float;
  pulses written to channels 3–4 are heard by the controller's own microphone].
- **Motor fields off while sound drives the actuators** ✅ [DSZ] [LAB]: output reports must leave flag0 bit 0
  (compatible vibration), flag0 bit 1 (haptics select) and flag2 bit 2 (vibration v2) unmarked. One report that marks
  them, even with both motors at zero, puts the firmware into rumble emulation and the actuators ignore the sound
  (LAB: the same pulses with the fields marked were not heard at all, loudest sample 0.002 against 0.06). Unmarking
  them again hands the actuators back to the sound. SenseBridge keeps them unmarked while its sound is sounding and
  for one second after, and plays a game's classic rumble as sound meanwhile.
- The controller's sound device is found through the USB tree: its HID interface
  `HID\VID_054C&PID_0CE6&MI_03\…` → `USB\…&MI_03\…` → composite `USB\VID_054C&PID_0CE6\…`, the same composite
  that owns the sound endpoints (`SWD\MMDEVAPI\<id>` → `…&MI_00\…`) ✅ [LAB].
- Timing ✅ [LAB, DualSense V1 on USB, Debug build]: with a 22 ms shared-mode buffer the device's clock
  (`IAudioClock`) plays what we write 33–41 ms later. WASAPI loopback stamps each packet with the moment the PC's
  device plays it, about 19.5 ms after we receive it on a USB headset, so *PC sound heard → sound at the
  controller's device* is about 23 ms; the controller's own time comes on top. Pulses are heard by the controller's
  microphone 214–225 ms after they are written, which includes the microphone's own path (not yet measured:
  `sensebridge haptics measure --via button` times button clicks for that) ⚠.
- Rumble as sound (our design, after DSZ's approach): the heavy motor is a 36–52 Hz tone on the left at up to 0.8 of
  full scale, the light motor a 90–120 Hz tone on the right at up to 0.4; pitch rises with the level, attack 10 ms,
  release 60 ms, weak levels lifted to the mean of the level and its square root.

## 12. Virtual controllers (Phase 4)

### 12.1 USB/IP wire format [UIP] [DSZ] ✅ [LAB]
- Everything big-endian. Handshake: `op_common` = version `0x0111`, code (u16), status (u32). `OP_REQ_IMPORT` `0x8003`
  + bus id[32] → `OP_REP_IMPORT` `0x0003` + `usbip_usb_device` (312 bytes: path[256], busid[32], busnum, devnum, speed,
  idVendor, idProduct, bcdDevice, class/subclass/protocol, bConfigurationValue, bNumConfigurations, bNumInterfaces).
  Status 2 = busy, 4 = no such device. Speed 2 = full, 3 = high.
- URBs: 48-byte header. `CMD_SUBMIT` 1: seqnum@4, devid@8, direction@12 (0 out, 1 in), ep@16, transfer_flags@20,
  length@24, start_frame@28, number_of_packets@32, interval@36, setup[8]@40; OUT data follows.
  `RET_SUBMIT` 3: seqnum@4, status@20, actual_length@24, number_of_packets@32 (−1 when not isochronous); IN data
  follows. `CMD_UNLINK` 2: victim seqnum@20 → `RET_UNLINK` 4: status@20 (−104 ECONNRESET when cancelled, 0 when
  already done). Stall = status −32 (EPIPE).

### 12.2 usbip-win2 plug-in [UIP] [DSZ] ✅ [LAB 0.9.8.1]
- Interface `GUID_DEVINTERFACE_USBIP_VHCI` = `{B4030C06-DC5F-4FCC-87EB-E5515A0935C0}`. Device ACL
  `SDDL_DEVOBJ_SYS_ALL_ADM_RWX_WORLD_RW_RES_R` (`drivers/ude/vhci.cpp`): no administrator rights needed.
- `PLUGIN_HARDWARE_ONCE` = `CTL_CODE(0x22, 0x806, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)`;
  `PLUGOUT_HARDWARE` = function `0x801` (request: size u32 = 8, port i32).
- Request `plugin_hardware` by release (the size is checked first; the answer's port is at offset 4):
  0.9.7.0–0.9.7.7 1100 bytes, bus id @8 · 0.9.7.8 refused (corrupts kernel memory, per its author [DSZ]) ·
  0.9.8.0 1120, @8 · **0.9.8.1 1124, @12** ✅ [LAB]. The next release (`vhci.h` on master: size, port,
  location_hash, busid[32], service[32], host[1025], serial[16], bool → 1118, aligned to 1120, @12 ⚠) is not in the
  table until it is published and checked on hardware.
  `service` = the server's port as text, `host` = `127.0.0.1`. Unknown releases are refused, never guessed: two
  layouts share 1120 bytes with different offsets.
- The driver waits for the import reply without a timeout and takes no other attach meanwhile [DSZ]: a second import
  is refused at once. When our socket closes, the device goes away ✅ [LAB].

### 12.3 Xbox 360 wired controller (`xusb22`) [DSZ] [XIN] ✅ [LAB]
- Device 045E:028E, bcdDevice 0x0114, full speed, class FF/FF/FF, EP0 8 bytes; interface FF/5D/01 with the
  17-byte vendor descriptor (type 0x21) the driver reads; EP 0x81 interrupt IN 32 bytes / 1 ms, EP 0x01 OUT 32 / 8 ms.
- Capability requests: `C1 01 wValue 0000` → `00 08 00 FF FF 00 00 00` (both motors); `C1 01 wValue 0100` → input
  mask `00 14 FF F7 FF FF` + `C0 FF` ×4 + zeros (20 bytes). Other vendor IN requests: zeros of the requested length.
- Input (20 bytes): `00 14`, buttons u16 LE (`XINPUT_GAMEPAD_*` + Guide 0x0400), LT, RT, LX, LY, RX, RY (i16 LE,
  up positive), 6 zero bytes. Sent only when it changes, like a real pad.
- Output: rumble `00 08 00 large small …`; LED ring `01 03 pattern` (2–5 flash, 6–9 lit: player = pattern − 2 / − 6).
- Windows lists it as "Xbox 360 Controller for Windows" (`USB\VID_045E&PID_028E\<serial>`), XInput slot 1 ✅ [LAB].

### 12.4 HidHide control device [HHD] [DSZ] ✅ [LAB 1.5.230]
- `\\.\HidHide`, ACL `SDDL_DEVOBJ_SYS_ALL_ADM_RWX_WORLD_RWX_RES_RWX` (no admin). One handle at a time.
- `CTL_CODE(32769, f, METHOD_BUFFERED, FILE_READ_DATA)`: 2048 get / 2049 set allow list, 2050 get / 2051 set block
  list, 2052 get / 2053 set active, 2054 get inverse. Lists are UTF-16 multi-strings; a query without a buffer
  returns the size.
- Block list: device instance ids (`HID\VID_054C&PID_0CE6&MI_03\…`). Allow list: image paths in device form
  (`\Device\HarddiskVolumeN\…`, from `QueryDosDevice`); HidHideCLI shows them as drive paths.

### 12.5 Isochronous transfers over USB/IP [UIP] [DSZ] ✅ [LAB]
- `CMD_SUBMIT` with `number_of_packets` > 0: the OUT data, then one 16-byte descriptor per packet (offset, length,
  actual_length, status; big-endian). `RET_SUBMIT`: actual_length = sum, start_frame, number_of_packets, then IN data
  **packed without gaps**, then the descriptors with the host's original offsets and the actual lengths [DSZ].
- Windows' USB audio driver sends render URBs of 10 one-millisecond packets about every 10 ms ✅ [LAB]. The device
  must complete them at real-time pace (window after window, 1 ms per packet), or the audio engine drifts; a queue
  that ran dry for less than 250 ms is made up instead of losing sound [DSZ]. Measured with our clock: 1000–1020
  packets/s, longest gap between arrivals 12.6 ms, no clock restarts in 60 s ✅ [LAB].

### 12.6 Virtual DualSense (Phase 5 prototype) [DSZ] [DTP] ✅ [LAB]
- 054C:0CE6, high speed, configuration of **227 bytes** like a real controller: interface 0 audio control (input
  terminal 1 USB stream 4 ch → feature unit 2 mute + volume → output terminal 3 speaker; input terminal 4 headset
  mic 2 ch → feature unit 5 → output terminal 6 USB stream), 1 render streaming (alt 1: 4 ch, 16-bit, 48 kHz,
  ISO OUT 0x01 adaptive, 392 bytes), 2 capture streaming (alt 1: 2 ch, ISO IN 0x82 async, 196 bytes), 3 HID
  (report descriptor 273 bytes [DTP], interrupt IN 0x84 / OUT 0x03, 64 bytes, bInterval 4).
- Audio class: feature unit 2 speaker volume range 0xC400..0 step 0x0100, unit 5 mic 0..0x3000 step 0x7A;
  sampling frequency on an endpoint answers 48000. Channels 1–2 speaker, 3–4 haptic actuators ✅ [LAB: TestGame's
  tone, clicks and sweep arrive in the expected channels].
- Windows names the sound devices "Speakers (Wireless Controller)" and "Headset Microphone (Wireless Controller)"
  and **makes them the default devices** when they appear ✅ [LAB]: SenseBridge puts the previous defaults back
  (`AudioDefaultsGuard`, via `IPolicyConfig.SetDefaultEndpoint`).
- Our serial `SBV<n>` marks the virtual pad: its sound devices' USB parent is `USB\VID_054C&PID_0CE6\SBV<n>`
  (endpoint devnode `SWD\MMDEVAPI\<endpoint id>` → parent `…&MI_00\…` → composite device) ✅ [LAB].
- Input report 0x01 = the real controller's own report with the mapped sticks, triggers and buttons written over it.
  Feature reports 0x05, 0x09 and 0x20 (the ones games and Steam read) come from the real controller; any other id
  stalls. Feature writes are acknowledged and never forwarded.
- Measured (Debug build, USB DualSense, TestGame with a 20 ms WASAPI buffer) ✅ [LAB]: game writes sound → our
  device receives it in 29–31 ms (median 30; ≈ 10 ms of that is the driver's URB batching); output report 0x02
  reaches us within the game's `WriteFile` (< 1 ms); input report → virtual pad p99 36 µs.
