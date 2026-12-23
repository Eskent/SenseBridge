# Changelog

All notable changes to SenseBridge are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org).

## [Unreleased]

## [0.1.0-preview.4] - 2026-12-23

**A controller can no longer stay hidden from games for good.** In preview.3 it could, when HidHide's settings app was
open; now SenseBridge waits and shows the controller again as soon as that app closes. Please update.

- Every change is undone at sign-out, restart and shutdown, after a crash and after "End task" in Task Manager.
- New: start with Windows, a tray menu (what games see, profile, microphone) and notifications.
- Home answers three questions, Emulation goes step by step with a Check, the first run asks what the controller is for.
- Backup of all settings, Report a problem, an opt-in check for new versions, a two-minute controller check in Lab.
- Imported profiles do nothing outside games until you confirm them.
- Not checked on hardware yet: the undo at Windows shutdown, a long game session with emulation, how haptics from one
  app or a WAV file feel, switching Windows users, Bluetooth.

### Added

- **Start with Windows** (Settings, off by default, also offered at the end of the first run): SenseBridge starts in
  the tray without the window. A choice made in Task Manager → Startup apps is respected.
- **Tray menu:** the controller and its battery; what games see, the profile and the microphone, without the window.
- **Notifications** from the tray icon: battery at 15 % or below, emulation did not start, another gamepad program
  started. Each can be turned off; none shows during a full-screen game.
- **Backup** of every setting and profile in one file; reset by section, with Undo.
- **Report a problem** saves a diagnostics zip and opens the GitHub bug form with the version and Windows filled in.
  SenseBridge sends nothing itself.
- **Check for new versions** (off by default): once a day, it only says that a newer release is out. While it is off,
  SenseBridge makes no network requests at all.
- **Check** on the Emulation page: says whether a game sees the virtual controller and not the real one.
- **Check the controller** in Lab, in two minutes; the result file has no MAC or serial number.
- **Haptics:** one app as the source (Windows 11), WAV files, a live spectrum.
- Messages that need you stay at the top of the window until they are resolved. Controllers hidden by someone else's
  HidHide setting are pointed out, never removed by SenseBridge.
- The zip holds the command line, a `Panic restore` shortcut that works even when the window does not start, and the
  licenses of every component.
- CLI: `audio --pid`, `soak`, `emulation-check`. For developers: `--capture` and `--capture-tray` save every page and
  the tray menu as pictures.

### Changed

- **Home** answers three questions next to the controller drawing: is the controller all right, what do games see,
  which profile runs. The scenes sit under the drawing; "Needs attention" appears only when something does.
- **Emulation** goes step by step: usbip-win2 and HidHide (why, the checked version, what installing involves; an
  installed one folds to one line), what games see, Check.
- **First run** asks what the controller is for and sets itself up for it; the drivers step shows only when needed.
- Errors say what happened and what to do, in your language. More gamepad programs are recognised (reWASD,
  DualSenseY, DSZ, Sony's firmware updater); with Steam next to a virtual controller, Home names the Steam setting to
  turn off.
- Look: readable L2/R2 percentages, window buttons in line with the header, an icon of its own for Triggers, fuller
  Lighting and Lab pages, larger explanations, readable disabled buttons. Ukrainian uses one word for each thing.
- In the tray SenseBridge rests: no wake-ups 60 times a second without a window, no polling without a controller, no
  live state and no animations for a minimised window. The window opens about a third of a second sooner.
- Texts that were no longer true are gone ("Phase N", features "on the way", ViGEmBus, Mods & API).

### Fixed

- **A controller could stay hidden for good while HidHide's settings app was open.** The change now stays recorded
  and the controller is shown again as soon as that app closes; emulation waits for it to close (games would see two
  controllers) and offers Try again. When the profile still asks for a virtual controller after a failed start, the
  Emulation page says so and can keep the real one.
- **Sign-out, restart and shutdown** with emulation on show the real controller to games again and turn the microphone
  back on before Windows closes SenseBridge.
- **A crash or "End task"** of the background part: its changes are undone within seconds and the window starts it again.
- Starting a new version while an older one runs: the old one undoes its changes and closes; two never run at once.
- Switching Windows users lets the controller go and brings it back; locking the screen changes nothing.
- A damaged or hand-edited settings or profile file no longer stops SenseBridge from starting; files are written safely
  and the list of changes to undo survives damage.
- The window always opens whole on the screen (also at 125–200 %) and remembers its size, place and monitor.
- With two controllers emulated, switching one off no longer shows the other to games.
- A controller pulled out while a game reads it can no longer crash SenseBridge.
- Emulation switched off at the very moment Windows attaches the virtual controller no longer fails halfway, which left
  the real controller hidden until SenseBridge closed. On a PC with few processor cores attaching no longer waits.
- Smaller: a burst of updates after sleep, a start that failed with "no greeting", dozens of error boxes in a row,
  quick page switching, a stutter every 5 seconds, macro recording keys, the Mapping hover, a failed emulation choice
  staying selected, the demo standing in for the real controller, "Run as administrator", raw reports cut off in a
  small window, a black light strip in Lab after coming from another page.

### Security

- **An imported profile does nothing outside games until you confirm it.** The Profiles page lists what it would do,
  risky combinations first and in red. Profile files over 1 MB are refused.
- The window, the command line and the background part talk only to each other; a program that takes their connection
  name, or a sandboxed one, is refused.
- Emulation answers only the usbip-win2 driver, at a random address; broken packets end only that connection. The
  virtual DualSense passes on only the feature reports games read.
- hidapi.dll and system libraries load only from known folders.
- Logs and diagnostics no longer show the controller's serial number, its full MAC address or your user name.
- Haptics files and diagnostics are read and written only on this PC, with size limits.

## [0.1.0-preview.3] - 2026-12-22

Controller emulation, profiles and remapping, a test Virtual DualSense, HD haptics from sound, the controller's
speaker and microphone, and a Triggers page. All of it is tested in code; on hardware so far only in part (see Known
limitations).

### Added

- **Emulation.** Games can see the controller as a wired Xbox 360 controller or a DualShock 4, chosen per controller
  on the new Virtual devices page. SenseBridge serves the virtual controller itself over USB/IP on your own PC through
  the usbip-win2 driver, and hides the real one from games with HidHide. Rumble, the player LED and the DS4 lightbar
  colour from games reach the DualSense. Off by default. Not yet verified in games.
- **Drivers card.** Shows whether usbip-win2 and HidHide are installed, with buttons to their official release pages.
  SenseBridge never installs drivers itself.
- CLI: `emulate x360|ds4 [--no-hide]` and `xinput`, which shows what games read through XInput.
- **Profiles.** Settings for each game: how games see the controller, what every control does, and the lighting. A
  game's profile turns on by itself while the game is in front and stays while it runs; when it exits, your chosen
  profile comes back. Profiles page: search, tags, last use, duplicate, import, export, reset, and installed games
  from Steam, Epic Games and GOG. The header switches profiles.
- **Mapping.** Pick a control on the drawing, in the list or by pressing it, then make it another gamepad button, a
  key or a combination, a mouse button or the wheel, or a profile switch, while held or as a toggle. Sticks get dead
  zones (round or per axis), response curves and inversion, and can drive the other stick, the mouse or the D-pad;
  triggers get dead zones. Changing profiles never leaves a key stuck.
- **Gyro and touchpad.** Turning the controller moves the pointer or a stick: always, while a button is held (aim
  with L2) or toggled, with sensitivity, acceleration and a dead zone. The touchpad can be a mouse (click: left, two
  fingers: right) or split its click into halves or corners, each with its own action.
- **Macros.** Record keys with their real timing, or add pauses, gamepad presses, clicks and keys; play once per
  press or repeat while held. Everything a macro pressed is let go at the end.
- **Virtual DualSense (test).** Games with native DualSense support see a wired DualSense with its sound device:
  their trigger effects, lights and rumble reach the real controller, and on a USB cable their haptics and speaker
  sound too. Windows' habit of making the new sound device the default is undone at once. `sensebridge emulate ds`
  and the new `tools/SenseBridge.TestGame` measure it.
- **Haptics.** On a USB cable the DualSense's actuators can follow sound: what the PC plays, one chosen sound device
  (also a microphone or a virtual cable), or the haptics a game makes for the virtual DualSense. Per profile:
  strength up to 200 %, low cut and high cut, balance, stereo or mono, a buffer from 5 to 30 ms, and how strongly
  a game's classic rumble plays on the actuators meanwhile. The Haptics page shows both actuators' levels, the
  latency while sound plays, and has a Test button. `sensebridge haptics` does the same from the command line and
  measures pulses end to end with the controller's microphone.
- **Haptics from the controller.** A click on the actuators for every button press, ticks as a trigger travels, a
  bump when a stick reaches its edge, each with its own strength; the triggers can vibrate with a game's rumble or
  with the haptics.
- **Triggers page.** L2 and R2 side by side: each effect drawn along the trigger's travel (resistance and vibration),
  a line that follows the trigger as you pull it, the modes with their parameters, and presets (light and heavy
  resistance, pistol, bow, brake, engine, machine gun, galloping). Effects belong to the profile and stay on the
  controller while no game sets its own.
- **Speaker, headset and microphone.** Choose where a wired controller's sound plays (automatic, speaker or
  headset) and how loud, play the PC's sound on the controller, and let the Mute button mute the PC's microphone
  (its light shows it; SenseBridge unmutes it again when it closes, after a crash or with Panic restore). A game's
  sound for the controller's speaker reaches the real one through the virtual DualSense.
- **Controller in the window.** Settings → Controller in the window: the D-pad or left stick moves, ✕ selects, ○
  goes back, L1/R1 switch pages, the right stick scrolls, with an optional haptic click. Keys from profiles pause
  meanwhile.

### Changed

- Hiding the controller is written to the rollback journal before it is applied, and undone on exit, at the next start
  after a crash and by Panic restore.
- Home shows how games see the controller; onboarding points to the Virtual devices page.
- Lighting belongs to profiles now: your current lighting becomes the default profile's.
- A crash while the window starts no longer leaves its process running without a window.
- Diagnostics show the installed package version of drivers.

### Fixed

- A service key left behind by an uninstalled driver no longer counts as an installed driver.

### Known limitations

- Builds are not code-signed, so SmartScreen may warn. No installer yet: unzip and run.
- Emulation needs the usbip-win2 driver (and HidHide to hide the real controller); you install them from their
  official pages. Emulation, profiles, remapping, gyro and touchpad are not verified in games yet.
- Haptics, the speaker and the Virtual DualSense work on a USB cable. Bluetooth is not verified on hardware.
- Virtual DualSense is a test.
- Not verified on hardware yet: animated lighting scenes, DualSense Edge and DualShock 4.
- Mod support (UDP, WebSocket, DSU) is not built yet.

## [0.1.0-preview.2] - 2026-12-20

Ukrainian, keyboard and screen reader support, Windows high contrast, and a fix for a blank page at start-up when
transparency is off.

### Added

- **Ukrainian.** The whole interface and the tray menu in Ukrainian. Settings → Language: same as Windows, English or
  Ukrainian; the switch applies at once, without a restart.
- **High contrast.** With a Windows contrast theme on, SenseBridge uses its colours: solid backgrounds, outlined cards
  and a line drawing of the controller. Switching the theme reopens the window; the controller and its lighting carry
  on.

### Changed

- Keyboard and screen readers: Tab follows the layout, the page list, scene tiles and swatches are one Tab stop each
  with arrow keys inside, and every switch, chip, card and colour slot has a name for Narrator.
- Battery numbers and rings ease to a new level instead of jumping.
- Scene tiles fill the width of their card, and longer names wrap instead of being cut off.
- Release zips carry only English and Ukrainian resources: the self-contained zip is about 6 MB smaller.

### Fixed

- With transparency off, in SenseBridge or in Windows, the window started on a blank page and wrote a crash report.

### Known limitations

- Builds are not code-signed, so SmartScreen may warn. No installer yet: unzip and run.
- Not verified on hardware yet: animated lighting scenes, Bluetooth, DualSense Edge and DualShock 4.
- HD haptics, controller emulation, Virtual DualSense and mod support are not built yet.

## [0.1.0-preview.1] - 2026-12-20

First preview. Verified on a DualSense V1 over USB; everything marked "not verified" below is implemented and tested
in code, but not yet on hardware.

### Added

- **Lighting.** 14 scenes that run on the controller and keep playing with the window closed. Custom scenes from nine
  effects (solid, breathe, rainbow, flow, heartbeat, aurora, candle, battery, reactive) with up to four colours, speed
  and brightness. Player LEDs: pattern, battery level, scanner, wave. Mute LED: off, on, pulse. Animated scenes are not
  verified on hardware yet.
- **Interface.** Navigation, Home, Lighting, Lab and Settings, a five-step first-run tour, and a live drawing of the
  controller in its real light. The accent colour follows the lightbar, lightened in OKLCH to keep contrast.
- **Controller output.** Adaptive triggers (SDK and legacy modes), classic rumble, lightbar colour, player LEDs, mute LED.
- **Lab.** Input rate and jitter, every button and stick, motion sensors, touchpad, raw input and output reports,
  session recording.
- **Background service** in the tray that owns the controller; the window talks to it over a named pipe restricted to
  the current Windows account.
- **Diagnostics.** One zip with logs, settings, driver and Windows versions and a Bluetooth check, with personal data
  masked. Bluetooth adapter check that recognises dongles that hide the controller from Windows (such as 8BitDo).
  Detection of other controller apps (DS4Windows, DSX).
- **Recovery.** Crash reports, recovery after an unexpected exit, a rollback journal and Panic restore for features that
  will change the system.
- **Demo mode** (`--demo`) and a CLI: `status`, `perf`, `bt-check`, `diag`, `led`, `trigger`, `panic-restore`.
- Bluetooth input and output, DualSense Edge and DualShock 4 support (not verified on hardware).

### Known limitations

- English only. A Ukrainian translation comes next.
- Builds are not code-signed, so SmartScreen may warn. No installer yet: unzip and run.
- HD haptics, controller emulation, Virtual DualSense and mod support are not built yet.

[Unreleased]: https://github.com/Eskent/SenseBridge/compare/v0.1.0-preview.4...HEAD
[0.1.0-preview.4]: https://github.com/Eskent/SenseBridge/compare/v0.1.0-preview.3...v0.1.0-preview.4
[0.1.0-preview.3]: https://github.com/Eskent/SenseBridge/compare/v0.1.0-preview.2...v0.1.0-preview.3
[0.1.0-preview.2]: https://github.com/Eskent/SenseBridge/compare/v0.1.0-preview.1...v0.1.0-preview.2
[0.1.0-preview.1]: https://github.com/Eskent/SenseBridge/releases/tag/v0.1.0-preview.1
