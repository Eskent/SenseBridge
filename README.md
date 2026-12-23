<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/brand/readme-banner-dark.svg">
    <img alt="SenseBridge" src="assets/brand/readme-banner-light.svg" width="720">
  </picture>
</p>

<h3 align="center">The open DualSense companion for Windows</h3>

<p align="center">
  Lighting scenes, adaptive triggers, haptics from sound, remapping, per-game profiles and controller emulation.<br>
  No account, no store. Nothing leaves your PC.
</p>

<p align="center">
  <a href="https://github.com/Eskent/SenseBridge/releases"><img alt="Latest release" src="https://img.shields.io/github/v/release/Eskent/SenseBridge?include_prereleases&label=release&color=5B8CFF"></a>
  <a href="https://github.com/Eskent/SenseBridge/actions/workflows/build.yml"><img alt="Build" src="https://img.shields.io/github/actions/workflow/status/Eskent/SenseBridge/build.yml?branch=main&label=build"></a>
  <img alt="Windows 10 and 11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-14171F">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-A66BFF">
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-3DD68C"></a>
  <img alt="Status: preview" src="https://img.shields.io/badge/status-preview-FFB547">
</p>

<p align="center">
  <a href="#lighting">Lighting</a> ·
  <a href="#features">Features</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="#how-it-works">How it works</a> ·
  <a href="#roadmap">Roadmap</a> ·
  <a href="#faq">FAQ</a> ·
  <a href="#building-from-source">Build</a>
</p>

<p align="center">
  <img src="docs/media/home.png" width="860" alt="SenseBridge Home: a live drawing of the connected DualSense with quick lighting scenes under it, and three cards: the controller and its battery, what games see, the running profile">
</p>

> [!WARNING]
> **Early preview.** Verified on a DualSense over USB: lightbar colour, player and mute LEDs, adaptive triggers, rumble, the Lab,
> and the Mute button as the PC's microphone mute.
> Not yet verified on hardware: animated lighting scenes, Bluetooth, DualSense Edge and DualShock 4.
> New and not yet verified in games: Xbox 360 and DualShock 4 emulation, remapping, macros, gyro and touchpad as a
> mouse, and per-game profiles.
> New and not yet verified by feel: HD haptics from the PC's sound on a USB cable.
> New: the controller's speaker and headset settings.
> Not built yet: haptics and the speaker over Bluetooth, and mod support.

## Why SenseBridge

- **Yours.** No account, no store, no online checks. Nothing is sent anywhere.
- **Light.** The controller lives in a small background process that does not pause for garbage collection while you play.[^perf]
- **Open.** MIT-licensed. Every protocol constant in [PROTOCOL.md](docs/PROTOCOL.md) names its source and how it was verified.

## Lighting

<p align="center">
  <img src="docs/media/lighting.webp" width="860" alt="Lighting page: scene tiles animate live; choosing Sunset and then Aurora recolours the controller drawing and the whole interface">
</p>

Fourteen scenes run on the controller itself and keep playing after you close the window: Bridge Blue, Rainbow, Neon Pulse,
Aurora, Sunset, Ocean, Vaporwave, Lava, Candle, Heartbeat, Toxic, Reactive, Battery and Off.

- **Your own scene:** nine effects (solid, breathe, rainbow, flow, heartbeat, aurora, candle, battery, reactive), up to four
  colours, speed and brightness. Colours blend in OKLab, so mixes stay vivid instead of turning grey.
- **Reactive** flashes on every press and brightens as you pull the triggers. **Battery** shifts from green to red,
  breathes while charging and blinks when low.
- **Player LEDs** show a pattern, the battery level, a scanner or a wave. The mute LED can be on, off or pulsing.
- **The interface takes the colour of the light.** Accent, logo and controls follow the scene, lightened when needed so
  text keeps its contrast.

## Features

| | Feature | USB | Bluetooth |
|---|---|:---:|:---:|
| 🌈 | Lighting scenes, custom effects, player LED animations | 🧪 | 🧪 |
| 💡 | Lightbar colour, player LEDs and mute LED | ✅ | 🧪 |
| 🎯 | Adaptive triggers: SDK and legacy modes, per-profile effects with presets on the Triggers page, live editor in Lab | ✅ | 🧪 |
| 📳 | Classic rumble | ✅ | 🧪 |
| 🔬 | Lab: inputs, motion sensors, touchpad, raw reports, session recording | ✅ | 🧪 |
| 🔌 | Instant hotplug, several controllers at once | 🧪 | 🧪 |
| 🩺 | Diagnostics zip with personal data masked, Bluetooth check, crash recovery | ✅ | — |
| 🎞️ | Demo mode: a recorded session, no controller needed | ✅ | — |
| 🌐 | Interface in English and Ukrainian, switched live | ✅ | — |
| ⌨️ | Keyboard navigation, names for Narrator, Windows high contrast | 🧪 | — |
| 🌊 | HD haptics from the PC's sound, a chosen sound device or a game, with game rumble played as haptics | 🧪 | 🗺 |
| 🔊 | Speaker and headset: route, volume, the PC's sound on the controller; the Mute button mutes the PC's microphone | ✅ speaker / 🧪 | 🗺 |
| 🎮 | Xbox 360 and DualShock 4 emulation, the real controller hidden from games | 🧪 | 🧪 |
| 🕹️ | Remapping: buttons to buttons, keys, mouse, macros or profiles; stick dead zones and curves | 🧪 | 🧪 |
| 🧭 | Gyro and touchpad as a mouse or a stick, touchpad click zones | 🧪 | 🧪 |
| 🛋️ | Use the controller in the SenseBridge window, with a haptic click | 🧪 | 🧪 |
| 🔁 | Virtual DualSense: native game triggers, lights, haptics and speaker sound | 🧪 | 🗺 |
| 🗂️ | Profiles that switch by game, installed games found in Steam, Epic and GOG | 🧪 | 🧪 |
| 🧩 | Mods made for DSX (UDP), WebSocket API, DSU server | 🗺 | 🗺 |

<sub>✅ works, verified on hardware · 🧪 implemented, not yet verified on hardware · 🗺 planned</sub>

Controllers: DualSense ✅ (tested: V1, CFI-ZCT1) · DualSense Edge 🧪 · DualShock 4 🧪

## Screenshots

<table>
  <tr>
    <td width="50%"><img src="docs/media/home.png" alt="Home"></td>
    <td width="50%"><img src="docs/media/lighting.png" alt="Lighting"></td>
  </tr>
  <tr>
    <td><sub><b>Home.</b> Live drawing of the controller in its real light, battery, connection, quick scenes.</sub></td>
    <td><sub><b>Lighting.</b> Scenes, your own effects and colours, player LEDs, mute LED.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/triggers.png" alt="Triggers"></td>
    <td width="50%"><img src="docs/media/haptics.png" alt="Haptics"></td>
  </tr>
  <tr>
    <td><sub><b>Triggers.</b> Resistance and vibration for L2 and R2, with presets, per profile.</sub></td>
    <td><sub><b>Haptics.</b> The PC's sound, a sound device, one app or the game as haptics; speaker and headset.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/mapping.png" alt="Mapping"></td>
    <td width="50%"><img src="docs/media/profiles.png" alt="Profiles"></td>
  </tr>
  <tr>
    <td><sub><b>Mapping.</b> Every button, stick, trigger, the gyro and the touchpad: buttons, keys, mouse, macros.</sub></td>
    <td><sub><b>Profiles.</b> One per game, switched on while the game is in front; import, export, installed games.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/emulation.png" alt="Emulation"></td>
    <td width="50%"><img src="docs/media/lab.png" alt="Lab"></td>
  </tr>
  <tr>
    <td><sub><b>Emulation.</b> Show games an Xbox 360 controller, a DualShock 4 or a DualSense; drivers and Panic restore.</sub></td>
    <td><sub><b>Lab.</b> Input rate, every button and sensor, touchpad, raw reports, triggers and rumble.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/onboarding.png" alt="First run"></td>
    <td></td>
  </tr>
  <tr>
    <td><sub><b>First run.</b> Five short steps; drivers are explained, nothing is installed.</sub></td>
    <td></td>
  </tr>
</table>

<sub>All screenshots come from demo mode in this version, so they show no real device data.</sub>

## Getting started

### Requirements

- Windows 10 (1903 or newer) or Windows 11, x64. Tested on Windows 11.
- A DualSense over USB. Bluetooth, DualSense Edge and DualShock 4 are implemented but not yet verified.
- For Bluetooth: your PC's own Bluetooth, 5.0 or newer recommended.
- For emulation: [usbip-win2](https://github.com/vadimgrn/usbip-win2/releases) and, to hide the real controller from
  games, [HidHide](https://github.com/nefarius/HidHide/releases). You install them from their official pages;
  SenseBridge never installs drivers itself.

> [!IMPORTANT]
> Adapters that pair the controller themselves, such as 8BitDo USB adapters, don't work: Windows never sees a DualSense
> through them. SenseBridge detects them and tells you.

### Install

1. Download a zip from [Releases](https://github.com/Eskent/SenseBridge/releases):

   | File | Size | Use it when |
   |---|---:|---|
   | `SenseBridge-<version>-win-x64.zip` | ~70 MB | Recommended. Runs on a clean Windows. |
   | `SenseBridge-<version>-win-x64-requires-dotnet10.zip` | ~6 MB | You already have the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). |

2. Unzip it into a folder of your own, such as `%LOCALAPPDATA%\Programs\SenseBridge`, and run `SenseBridge.App.exe`.
   Avoid a new folder in the root of `C:\`: every account on the PC can change files there.
3. Connect the controller. The first-run tour takes under a minute.

> [!NOTE]
> Builds aren't code-signed yet, so Windows SmartScreen may warn on first start. Each release lists SHA-256 checksums.
> With **Smart App Control** on (Windows 11), Windows blocks unsigned programs such as this one outright. It can be
> turned off in Windows Security → App & browser control, but not back on without reinstalling Windows.

Closing the window keeps SenseBridge in the tray, so lighting keeps playing, and **it undoes nothing**: emulation stays
on and the real controller stays hidden from games. Quit from the tray icon to undo everything. The tray menu also
shows the controller and its battery and switches what games see, the profile and the microphone without the window.

To remove SenseBridge, first run **Panic restore** (tray menu, Settings, or `Panic restore` in its folder) so that no
controller stays hidden, turn off **Start with Windows** in Settings if you turned it on, then quit it and delete its
folder, `%APPDATA%\SenseBridge` (settings) and
`%LOCALAPPDATA%\SenseBridge` (logs). The folder also holds `sensebridge.exe`, the command line (`sensebridge help`).

Run `SenseBridge.App.exe --demo` to try everything without a controller. <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>P</kbd>
shows frame times, CPU, memory and pipe latency.

## How it works

```mermaid
flowchart LR
  subgraph host ["SenseBridge.Host · tray"]
    io["Input · 250 Hz"]
    out["Output composer<br/>triggers · rumble · lighting · haptics"]
  end
  pad["DualSense"] <-->|"HID reports · USB or Bluetooth"| host
  host <-->|"named pipe · your Windows account only"| ui["Window · WPF"]
  host <-->|"USB/IP · 127.0.0.1 · the driver only"| virt["Virtual controller<br/>usbip-win2 · HidHide hides the real one"]
  virt <--> games["Games"]
```

SenseBridge reads and writes the controller's HID reports through [hidapi](https://github.com/libusb/hidapi) in user mode,
with no kernel driver of its own. A background process owns the controller: it reads input, composes what the
controller shows (your triggers and rumble plus the lighting scene) and keeps running in the tray. The window only draws
and sends requests over a pipe that other accounts can't open. Emulation plugs in a virtual USB controller that
SenseBridge serves itself over USB/IP on your own PC (127.0.0.1, answered only for the usbip-win2 driver); when the
process ends, Windows unplugs it. The approach and the virtual controllers' descriptors come from
[DSZ](https://github.com/MaximumFreak/dsz) (MIT).

SenseBridge changes your system only while a feature needs it: it hides the real controller from games while emulation
is on (HidHide) and mutes the PC's microphone when you press Mute. Each change is written to a journal first and undone
on exit, at sign-out or shutdown, after a crash or with Panic restore. When a virtual DualSense's sound device becomes
Windows' default, SenseBridge puts your default back. **Start with Windows** (off unless you turn it on) is one
value, `SenseBridge`, under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`; it stays until you turn it off.
Details: [ARCHITECTURE.md](ARCHITECTURE.md).

## Roadmap

- [x] HID protocol and Lab over USB
- [x] Foundations: hotplug, settings with migrations, masked logs, diagnostics, crash recovery, demo mode
- [x] New interface and lighting scenes
- [x] Ukrainian translation
- [x] Keyboard, screen reader and high-contrast pass
- [ ] Bluetooth verified on hardware
- [x] Controller emulation (Xbox 360, DualShock 4), remapping and profiles (verification in games pending)
- [x] Virtual DualSense prototype over USB/IP (go: sound arrives in real time)
- [ ] HD haptics and audio (on USB: haptics from sound, speaker, headset, microphone mute; Bluetooth next)
- [ ] Mods made for DSX, WebSocket API, DSU
- [ ] 0.1-alpha: installer and signed builds

## FAQ

<details>
<summary><b>Does it work with games that use anti-cheat?</b></summary>
<br>
With emulation off, SenseBridge only talks to your own controller, like any app that reads a gamepad. Virtual
controllers can upset some anti-cheat systems, so emulation is off by default: keep it off for those games.
</details>

<details>
<summary><b>How do I make a game see an Xbox controller?</b></summary>
<br>
Install usbip-win2 and HidHide from their official pages (Emulation → Drivers has the links), then choose
Xbox 360 on the Emulation page. Games see a wired Xbox 360 controller, and the DualSense is hidden from them, so
they don't see two controllers. Lighting and triggers keep working; rumble from the game reaches the DualSense.
Choose "As it is", or quit SenseBridge from the tray icon, to undo it. Closing the window is not enough: SenseBridge
keeps running in the tray with the controller still hidden.
</details>

<details>
<summary><b>Steam Input conflicts with SenseBridge. What do I do?</b></summary>
<br>
With PlayStation controller support on, Steam drives the lights and rumble too. Turn Steam Input off for one game in
the game's Properties → Controller, or for all games in Steam Settings → Controller.
SenseBridge shows a hint while Steam runs and warns when DS4Windows or DSX are running.
</details>

<details>
<summary><b>Why don't HD haptics work over Bluetooth on PC?</b></summary>
<br>
On USB, Windows sends haptics to the controller as audio channels 3 and 4. Over Bluetooth there is no audio device, so
the haptics have to go in a separate report that the app sends itself. That is planned; it needs a Bluetooth adapter to verify.
</details>

<details>
<summary><b>Does SenseBridge send any data anywhere?</b></summary>
<br>
No. There's no telemetry and no account. The update check is off until you turn it on (Settings → Updates); then
SenseBridge asks GitHub once a day whether a newer release is out, and downloads nothing. The diagnostics zip is only saved to a file you choose, with
MAC addresses, serial numbers, your user name and folder paths masked. The logs on your PC, and so the zip, do name
the games whose profile switched on and the programs SenseBridge found in conflict with it.
</details>

## Building from source

```powershell
git clone https://github.com/Eskent/SenseBridge.git
cd SenseBridge
dotnet build SenseBridge.sln
dotnet test SenseBridge.sln
dotnet run --project src/SenseBridge.App -- --demo
```

Requires the .NET 10 SDK. `tools/publish.ps1` builds the release zips; `tools/build-brand.ps1` rebuilds every logo,
icon and banner from code. More: [ARCHITECTURE.md](ARCHITECTURE.md), [PROTOCOL.md](docs/PROTOCOL.md), [BRAND.md](docs/BRAND.md).

## Contributing

The most useful bug report includes a diagnostics zip (Settings → Diagnostics → Save diagnostics). See
[CONTRIBUTING.md](CONTRIBUTING.md).

## Credits

[hidapi](https://github.com/libusb/hidapi) (BSD) · [WPF-UI](https://github.com/lepoco/wpfui) and Fluent System Icons (MIT) ·
[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) (MIT) · [Serilog](https://serilog.net) (Apache-2.0) ·
Cascadia Mono and Sora (OFL) · trigger effect packing by John "Nielk1" Klein (MIT) · virtual controller descriptors
and the USB/IP approach from [DSZ](https://github.com/MaximumFreak/dsz) (MIT) · [.NET](https://dotnet.microsoft.com) (MIT).
Protocol facts, no code copied: Linux `hid-playstation`, SDL, SAxense. Every license ships in the zip's `licenses`
folder; full list: [THIRD_PARTY.md](THIRD_PARTY.md).

## License

[MIT](LICENSE)

## Disclaimer

SenseBridge is an independent project. It is not affiliated with, endorsed by or sponsored by Sony Interactive
Entertainment or by the makers of DSX. "PlayStation", "DualSense" and "DualShock" are trademarks of Sony Interactive
Entertainment Inc.

[^perf]: Measured on a six-core desktop PC with Windows 11 and the 250 Hz demo recording: background process 71–76 MB RAM, zero
    garbage collections over 30 s; controller state reaches the window in 0.15 ms (p99). See [ARCHITECTURE.md](ARCHITECTURE.md).
