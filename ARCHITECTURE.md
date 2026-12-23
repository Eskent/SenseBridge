# SenseBridge architecture

## Projects

```
SenseBridge.Core        (net10.0, no UI)  ← SenseBridge.Host (tray, devices, real time; one per Windows user)
                                          ← SenseBridge.App (WPF window, Hosting + DI + MVVM; talks to the Host)
                                          ← SenseBridge.Cli (sensebridge.exe)
                                          ← tests/SenseBridge.Tests (xUnit)
                                          ← tools/SenseBridge.Benchmarks (BenchmarkDotNet)
```

Packages are versioned centrally in `Directory.Packages.props`. All projects build with
`TreatWarningsAsErrors` + `AnalysisLevel=latest-recommended` + `.editorconfig`.

## Core modules (✔ = exists)

| Module | Folder | Responsibility |
|---|---|---|
| ✔ Hid | `Hid/` | `IHidDevice` + hidapi P/Invoke transport |
| ✔ Devices | `Devices/` | `DeviceManager` (sources, hotplug), `ControllerSession` (I/O threads), `ControllerCommands` (UI → Core channel), `IDeviceSource` (hidapi / simulated), `SimulatedHidDevice`, `HidArrivalNotifier` |
| ✔ Protocol | `Protocol/` | CRC32, DualSense + DS4 input/output/features, calibration |
| ✔ Triggers | `Triggers/` | All SDK + legacy trigger effects |
| ✔ Threading | `Threading/` | `StateSnapshot<T>` (seqlock), `HighResolutionTimer`, `MmcssScope`, `RealtimeTicker` |
| ✔ Settings | `Settings/` | `AppSettings` (schemaVersion), `SettingsStore` (migrations, atomic replace, 5 backups) |
| ✔ Logging | `Logging/` | `AppLog` (Serilog, 10 MB × 5), `PrivacyMasker` |
| ✔ Recovery | `Recovery/` | `CrashGuard` (crash reports, unclean-exit marker), `SystemJournal` (rollback journal) |
| ✔ Diagnostics | `Diagnostics/` | rate / latency stats, report ring, session recorder + reader, demo generator, process metrics, Bluetooth check, driver check, diagnostics zip |
| ✔ Virtual | `Virtual/` | `UsbIpServer` (USB/IP device side), `Xbox360Device`, `UsbIpWin2` (driver plug-in), `HidHideService` (+ rollback), `EmulationSession`, `XInput` (Phase 4) |
| ✔ Mapping | `Mapping/` | `DefaultMapping` (DualSense → Xbox 360); dead zones, curves, gyro, actions and macros next (Phase 4) |
| OutputTargets | | DS4 and keyboard/mouse (Phase 4), Virtual DualSense (Phases 5, 7), DSU (Phase 8) |
| ✔ Audio | `Audio/` | Windows sound devices and their USB owners, default-device guard, WASAPI render and capture (loopback) |
| ✔ Haptics | `Haptics/` | Filters and mix (`HapticsDsp`), `HapticsPlayer` (actuator channels, rumble as sound), `HapticsProbe` (latency by microphone), per-profile `HapticsSettings` (Phase 6) |
| LightingEngine, ProfileManager, ModApi | | Phases 4–9 |

Windows-only code (hotplug, timers, MMCSS, Bluetooth, registry) lives in Core for now behind small classes;
it moves to a `Platform/Windows` layer when the Linux port starts.

## Threads and data flow per controller

```
HID ──► reader thread (AboveNormal)                  writer thread (AboveNormal)
        hid_read_timeout(50 ms)                        waits on AutoResetEvent (1 s keep-alive on BT)
        parse → StateSnapshot<ControllerState>.Write   sends when the OutputState snapshot version changes
        stats: Hz, interval, seq loss, latency         ▲
        0 bytes allocated (measured)                   │ ControllerSession.SetOutput (single writer)
             │                                         │
             ▼                                  ControllerCommands pump (Channel<ControllerCommand>)
UI: CompositionTarget.Rendering, only while visible,   ▲
    reads the snapshot once per frame if its version   │
    changed; live drawing capped at 60 Hz ─────────────┘ LabViewModel commands
```

- Lock-free seqlock between reader and UI; the reader never waits for the UI.
- Hotplug: `CM_Register_Notification` on `GUID_DEVINTERFACE_HID` → debounced scan (150 ms); 5 s polling fallback.
- Real-time cadence (haptics, Phase 6): `RealtimeTicker` = waitable timer with `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`
  on an MMCSS "Pro Audio" thread, scheduled on absolute deadlines.

## Two processes: Host + window (decided in Phase 2, built in Phase 3)

| Measurement (six-core desktop PC, 30 s) | Max lateness of the 10.67 ms ticker | GCs (gen0/1/2) |
|---|---|---|
| CLI, no UI, simulated controller | 0.99 ms (p99 0.65) | 0 / 0 / 0 |
| App with Lab open (Release, R2R), three runs | 2.6 / 9.0 / 6.6 ms (single spikes), p99 0.6–0.8 | 9–24 / 1–6 / 0–2 |

A .NET GC suspends every managed thread of the process, including the real-time thread. The UI (WPF) allocates
continuously, so its GCs show up as multi-millisecond stalls in the haptics cadence. SPEC §7.2 sets the threshold at
1 ms. **Decision:** before the haptics engine (Phase 6), split into

- `SenseBridge.Host` — Core, device I/O, real-time threads, tray; near-zero allocation, so practically no GCs;
- `SenseBridge.App` — the window; talks to the Host over a named pipe (state snapshots out, commands in).

**Built (Phase 3, step A).** `src/SenseBridge.Host` (tray, devices, journal, recording, diagnostics, RT probe) and
`src/SenseBridge.App` (window) talk over the named pipe `SenseBridge.Host.<instance>` (`Core/Ipc`: length-prefixed binary
frames, raw structs, overlapped handles — a synchronous handle deadlocks read vs write). The window starts the host if
needed; closing the window leaves the host in the tray (setting `general.closeToTray`, on by default).

| After the split (Debug window, demo, 30 s, overlay on) | Value |
|---|---|
| RT probe in host, max lateness with the window open | 0.94 ms (p99 0.61) — was up to 9 ms |
| Host GCs / allocation | 0 / 0 / 0, 0.02 MB/s |
| Host RAM | 71–76 MB (budget 80) |
| Host → window state delay | p50 0.09 ms, p99 0.15 ms |
| Window cold start incl. host start (Release, R2R) | 1.40–1.42 s; with host already in tray 0.91 s |

Stage 2 (self-contained R2R publish, demo, window started minimised, 10 runs, private memory):

| Metric | Value (budget) |
|---|---|
| Window cold start to first frame, host started by the window | median 1.33 s, 1.33–1.47 (1.5 s); was 1.63–1.70 while the window first waited 300 ms for a host that was not there |
| Host private memory | 33 MB (50) |
| Window private memory, first screen / after every page | 82 MB (120) / at most 112 MB (130) |

## Output composition and lighting (Phase 3)

`Host/LightingService` is the only writer of every session's output. The window (and later API and mods) only
*requests* output (rumble, triggers); the service lays the lighting scene over it — lightbar, player LEDs, mute LED from
`Core/Lighting/LightingEngine` — and sends the result when it changed. Animated scenes tick at 60 Hz on one thread with
a high-resolution timer; static scenes cost nothing. The tick allocates nothing (tested). The sender thread echoes the
composed output to the window (`Output` message on change), so the drawing and the dynamic accent show what the
controller really shows. The window runs the same engine for previews, so previews match the controller exactly.
Phase 5/8 will add a priority layer above the scene for games and mods (game lights win while they are active).

`SENSEBRIDGE_HOME` (see `Core/AppPaths`) gives an instance its own data folder, pipe and mutex names: test runs and a
later portable mode never touch a normal install.

## Rollback

Every system change (HidHide entry, virtual device, audio capture) is written to `%LOCALAPPDATA%\SenseBridge\journal.json`
**before** it is applied and removed after it is reverted (`SystemJournal`). On start, `CrashGuard` detects an unclean
exit through `app.running`; leftover journal entries are reverted and the UI offers a diagnostics zip.
`sensebridge panic-restore`, `SenseBridge.Host.exe --panic-restore` (the `Panic restore` shortcut in the zip), the
tray and the window's Panic restore revert everything; leftovers are also reverted at start when another process (such
as the CLI) left them. A guard process outside the host's process tree reverts them within seconds when the host is
killed, and sign-out or shutdown reverts them before Windows closes the host. Handlers: `hidhide` (`HidHideService`:
the devices it hid, hiding switched on, its own allow-list entry) and `microphone` (`MicrophoneMute`). Virtual devices
need no entry: they vanish with the process.

## Virtual devices (Phase 4)

```
DualSense ─HID─► ControllerSession read thread ─► InputPipeline: MappingEngine ─► EmulationSession ─► XusbReport
                                                        │ keys, mouse (SendInput)        (by position) │ on change
usbip-win2 (UDE, kernel) ◄── TCP 127.0.0.1 ──► UsbIpServer ◄───────────────────────────────────────────┘ SubmitInput
      │ Windows binds xusb22 → XInput games   │ interrupt OUT: rumble, LED ring
                                               └─► EmulationSession ─► host output composer ─► DualSense
HidHide: the real controller is blocked for every program except SenseBridge.Host (allow list)
```

- SenseBridge **is** the USB device: it listens on a loopback port, asks the driver to attach it once
  (`PLUGIN_HARDWARE_ONCE`) and answers every URB itself. No driver of ours, no administrator rights at run time.
- Only the driver gets in: a connection whose socket is not owned by the System process (PID 4, where usbip-win2's
  kernel work item connects from) is closed at once. The bus id is random, the device list empty, the handshake has
  1 s, and a write that waits 500 ms on a driver that stopped reading closes the connection. Every URB length and
  isochronous packet is checked; a bad one ends that connection only.
- The input path runs on the controller's read thread and allocates nothing: p50 1.1 µs, p99 48 µs, max 1.2 ms over
  7449 reports (Release, USB, 30 s), 0 bytes allocated. Budget §7.1: ≤ 1 ms p99.
- A killed process takes the virtual device with it (the connection breaks); HidHide stays until the journal
  reverts it (next start or Panic restore).
- Host: `EmulationService` (one session per controller, as the active profile asks), IPC `Emulation` events.
  CLI: `sensebridge emulate x360|ds4 [--no-hide]`, `sensebridge xinput`.

## Virtual DualSense (Phase 5 prototype)

```
game ─HID 0x02─► virtual DualSense (USB/IP) ─► LightingService: triggers, lights, rumble ─► real DualSense
game ─WASAPI 4 ch 48 kHz─► Windows USB audio ─ISO OUT─► UsbIpServer clock (1 ms packets) ─► VirtualAudioStats / tap
real DualSense ─0x01─► InputPipeline (mapping) ─► real report with mapped controls ─► virtual DualSense 0x01
```

- `DualSenseDevice` answers like a wired DualSense (227-byte configuration with USB Audio Class 1 functions and HID).
  `UsbIpServer` completes isochronous URBs on a clock thread at real-time pace; OUT data goes to the device as it
  arrives, IN packets (microphone) are filled when due (silence for now).
- Windows makes a new sound device the default: `AudioDefaultsGuard` snapshots the defaults before the plug-in and
  puts back any that moved to a new device (host and CLI).
- `tools/SenseBridge.TestGame` plays a game's part: output 0x02 on a script, 4-channel sound into the controller's
  sound device, input reads; `sensebridge emulate ds` prints the sound's packet rate, gaps, channel peaks and click
  arrival times, and records it with `--wav`. Forwarding the sound to the real controller (haptics, speaker) is Phase 7.

## Profiles and mapping (Phase 4)

- **Files.** One JSON file per profile in `settings\profiles\<id>.json` (`Core/Profiles`): `schemaVersion` with
  migrations, atomic replace with a `.bak`, unreadable files skipped and never deleted. Only changed controls are
  stored. The window writes profiles; the host only reads them and writes `profiles-state.json` (the user's choice and
  last use). Lighting moved here from `settings.json`: the default profile takes it over once.
- **Mapping engine** (`Core/Mapping`). A profile compiles into immutable tables; the read thread picks up a new one
  through a single reference and maps each report into the virtual controller's state (in DualSense terms; the Xbox 360
  pad takes buttons by position) plus keys and mouse through `SendInput`. Remaps, keys, combinations, mouse buttons and
  wheel, hold or toggle, profile buttons (while held or switch), dead zones (inner, outer; round or per axis), response
  curves, inversion, sticks to the other stick, the mouse or the D-pad. Zero allocations per report (test).
- **Gyro, touchpad, macros.** Gyro (Y yaw, X pitch, deg/s) moves the pointer or adds to a stick; the touchpad moves
  the pointer or splits its click into zones, which are bindings on spare source bits; macros are compiled into at
  most 64 steps and timed by the reports (4 ms on USB), keeping a bit per step still held so their end lets go of
  everything.
- **No stuck keys.** On a profile change, a disconnect or exit the engine lets go of everything it holds, and every
  control still held is ignored until it is released. A demo session never types or clicks.
- **Controller in the window** (SPEC §8.10). `GamepadNavigator` in the window reads the selected controller once per
  frame while the window is active: up and down move focus in Tab order, left, right, ✕ (Space or Enter) and ○
  (Escape) go through WPF's own keyboard input (`InputManager.ProcessInput`), L1/R1 switch pages. The host pauses
  the profile's keys and mouse while `SenseBridge.App.exe` is in front (foreground hook) and releases what they held.
- **Auto-profile** (`ProfileService` in the host). `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` on its own thread tells
  which program is in front; a profile lists exe names, exe paths or install folders (the most specific entry wins). A
  game's profile stays while the game runs, so switching to a browser mid-game does not unplug its virtual controller;
  when the game exits, the chosen profile comes back. Installed games come from what the stores keep: Steam's
  `libraryfolders.vdf` and app manifests, Epic's launcher manifests, GOG's registry keys.
- **IPC** (since version 4; the protocol is at 6, `IpcProtocol.Version`): `Profile` (chosen, active, game) to the window; `SetProfile` and `ReloadProfiles` (optionally
  retrying emulation) to the host. A reload recompiles the mapping only when it changed, so saving lighting never
  releases held keys.

## Files on disk

| Path | Content |
|---|---|
| `%APPDATA%\SenseBridge\settings.json` (+ `.bak1…5`) | Settings |
| `%APPDATA%\SenseBridge\profiles\` (+ `.bak`) | Profiles, one JSON file each (Phase 4) |
| `%APPDATA%\SenseBridge\profiles-state.json` | The chosen profile and when each was last used (written by the host) |
| `%LOCALAPPDATA%\SenseBridge\logs\{app,host,cli,panic}.log` | Masked logs, 10 MB × 5 |
| `%LOCALAPPDATA%\SenseBridge\crashes\` | Crash reports (masked) |
| `%LOCALAPPDATA%\SenseBridge\sessions\` | Recorded session logs |
| `%LOCALAPPDATA%\SenseBridge\journal.json` | Pending system changes |

## Haptics from sound (Phase 6)

```
PC sound ─WASAPI loopback─┐
a sound device ───────────┼─► HapticsPlayer: mix → high-pass → low-pass → gain, balance ─► ring (drift) ─┐
virtual DualSense ch 3–4 ─┘                         classic rumble → tones ─┐                            ▼
                                                                            └──► controller's sound device ch 3–4
HapticsService: "sounding?" ─► LightingService: motor fields unmarked, rumble handed to the player
```

- `Host/HapticsService` owns one `HapticsPlayer` per wired DualSense, on the controller's own sound device (found
  through the USB tree), and the source the active profile asks for. One worker thread opens and closes devices and
  retries while Windows sets the sound device up; the sound runs on the capture and render threads and allocates
  nothing (tested).
- The output composer (`LightingService`) leaves the motor fields unmarked while the player's sound is sounding and
  for a second after (PROTOCOL.md §11), and hands the composed rumble to the player as tones meanwhile.
- The window gets a status per controller and, ten times a second, levels and the latency.
- Channels 1–2 carry speaker or headset sound on a second ring of the same player: a game's speaker channels from the
  virtual DualSense, and the PC's sound when Settings → sound asks for it. One capture per sound device feeds haptics,
  the speaker or both. The composer adds the sound route and volumes (PROTOCOL.md §4.4) to every report of a wired
  DualSense, following a headset plugged into it when set to automatic (checked four times a second).
- `Host/MicService`: the Mute button (when the profile gives it no other job) mutes the PC's default recording devices
  through `Core/Audio/MicrophoneMute`, journaled before it happens (kind `mic-mute`), and every mute light shows it.

## Data path to the real controller (Phase 7 target)

```
game ⇄ virtual wired DualSense (USB/IP, usbip-win2) ⇄ SenseBridge ⇄ real DualSense (USB 0x02 / BT 0x31, 0x32, 0x39)
```
