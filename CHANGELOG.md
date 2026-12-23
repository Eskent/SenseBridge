# Changelog

All notable changes to SenseBridge are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org).

## [Unreleased]

### Added

- **One app as the haptics source.** The actuators follow only what one program plays, by default the game that
  switched the profile on, without the music or notifications around it. Windows 11.
- **Haptics files.** The Haptics page plays a WAV file on the actuators: haptic sound made for the DualSense (four
  channels) or any sound, up to two minutes.
- **Live spectrum.** The Haptics page shows what the actuators play in eight bands from 25 to 630 Hz.
- CLI: `audio --pid N` shows the levels of one program's sound.
- **Messages that need you stay until they are resolved**, at the top of the window: a damaged settings file, profiles
  that cannot be read, a change that may be left after a damaged journal, HidHide held by its settings app.
- After a start or a Panic restore, SenseBridge points out PlayStation controllers that HidHide hides by someone else's
  setting (its own settings app, another program) and offers to show them to games. It never removes them by itself.

### Fixed

- **A controller can no longer stay hidden for good when HidHide's settings app is open.** SenseBridge took a HidHide
  held by HidHide Configuration Client for an uninstalled one and forgot what it had hidden. Now the change stays
  recorded, the window asks to close the settings app, and the controller is shown again as soon as it closes.
- Emulation no longer starts while HidHide's settings app is open, where the game would see two controllers: the window
  asks to close it and offers Try again. Without HidHide installed, emulation starts and the window says that games see
  both controllers.
- With two controllers emulated, switching one off no longer turns hiding off for the other.
- **Signing out, restarting or shutting down Windows** with emulation on now shows the real controller to games again
  and turns a microphone muted by the Mute button back on, before Windows closes SenseBridge.
- **If SenseBridge's background part stops** (a crash or "End task" in Task Manager), its changes are undone within
  seconds: by itself after a crash, or by a small helper that runs only while there is something to undo. The window
  stays open, says what happened and starts it again.
- If HidHide's settings app is open while SenseBridge exits or stops, the helper keeps trying and shows the controller
  to games as soon as the settings app closes.
- After sleep, SenseBridge no longer sends a burst of thousands of updates to the window.
- **In the tray SenseBridge now really rests.** Without its window it no longer wakes 60 times a second, and without a
  controller the lighting, haptics and tray icon wait instead of checking several times a second. It looks for new
  controllers when Windows reports one (and once a minute just in case) instead of every 5 seconds, and lets go of
  Windows' sound devices at once instead of piling them up.
- The L2/R2 percentages on the controller drawing stay readable while the fill passes through them: the text is dark
  over the fill and light beside it, split at the fill's edge.
- The window buttons sit on the same line as the profile and controller in the header.
- Triggers has its own icon in the menu instead of a second gamepad next to Mapping.
- Lighting: the mute light and the player LEDs sit under the controller drawing, beside the scenes, where the page
  was empty; "Make it yours" follows below.
- Explanations that run over a line are a size larger (13 px instead of 12) and easier to read; short labels stay small.
- Lab: the touchpad sits under the input drawing, and motion, light bar and rumble share the other column, so the
  input card no longer stretches empty.
- **A minimised window rests too:** the background part stops sending it the controller's state 60 times a second
  until it shows again, and the first run's "waiting for a controller" dot no longer keeps animating after it closes.
- **The window opens about a third of a second sooner** when SenseBridge was not running: it no longer waits for a
  background part that is not there yet before starting it.
- CLI: `soak` plugs a simulated controller in and out 100 times and checks that nothing is left behind.
- For developers: `SenseBridge.App.exe --demo --capture FOLDER` walks every page in English and Ukrainian, in several
  window sizes (and scales with `--capture-scales`), and saves each screen as a PNG without showing the window;
  `SenseBridge.Host.exe --demo --capture-tray FOLDER` does the same for the tray menu.
- **The zip now holds the command line (`sensebridge.exe`) and a `Panic restore` shortcut** that undoes every system
  change even when the window does not start, and a `licenses` folder with the license of every component inside.
- **Starting a new version while an older one runs in the tray** (or a copy unpacked into another folder): the new
  window asks the old SenseBridge to close, which undoes its changes first, and starts its own. If it does not close,
  a message says how to close it; two never run at once.
- **Switching Windows users** lets the controller go and undoes every change while the other user has the screen;
  back in this session, the controller and its emulation return. Locking the screen changes nothing.
- The demo (`--demo`) runs as an instance of its own and closes with its window, so it never stands in for your real
  controller in a normal start.
- Started with "Run as administrator", SenseBridge asks to be started normally. Where Windows runs every program as
  administrator (User Account Control off, the built-in Administrator), it works and says once what that means.
- The window could fail to start ("SenseBridge.Host sent no greeting") when an update overtook the greeting.
- **The window always opens whole on the screen**, also on a laptop at 125–200 % where its top used to be cut off with
  the close button, and it remembers its size, place, monitor and whether it was maximised.
- The first time the window closes to the tray, the tray icon says that SenseBridge keeps running and how to exit.
  Settings has an Exit SenseBridge button.
- An error in the window shows one message, not dozens in a row.
- Switching pages quickly (A → B → A) no longer leaves the menu and the page disagreeing.
- The check for other controller programs no longer makes the window stutter every 5 seconds, and pauses while the
  window is minimised.
- An error in one part no longer stops the logs for the rest of the run, and no longer skips the undo steps on exit.
- **Texts that were no longer true are gone:** no "Phase N", no features "on the way" that are already here, no
  ViGEmBus (SenseBridge does not use it), no Mods & API in the menu before it exists, no update switch that cannot be
  switched. The Virtual devices page is called Emulation everywhere, and Home lists only the two drivers SenseBridge
  uses.
- **Backup** (Settings): every setting and profile in one file, to keep or to take to another PC. Restoring saves the
  current setup first, and profiles that press keys or use the mouse wait for your confirmation. Each settings section
  can be reset on its own, and Undo brings back what a reset changed.
- **Report a problem** (Settings → Diagnostics) saves a diagnostics zip and opens the bug form on GitHub with the version
  and Windows filled in; you drag the zip into it. SenseBridge sends nothing itself.
- **Check for new versions** (Settings → Updates, off by default): once a day SenseBridge asks GitHub whether a newer
  release is out and offers its page. It never downloads anything; while it is off, SenseBridge makes no network
  requests at all.
- **Check** on the Emulation page: SenseBridge looks the way another program does and says whether a game sees the
  virtual controller and not the real one, or both (then HidHide is missing).
- **Check the controller** in Lab, in two minutes: press every button, move the sticks around, pull the triggers,
  touch the pad's corners, hold still and turn it, then say whether you felt the rumble and the triggers and saw the
  lights. The result file has no MAC or serial number, so it can go with a bug report.
- **Start with Windows** (Settings, off by default): SenseBridge starts in the tray, without the window. If it was
  switched off in Task Manager → Startup apps, Settings says so and leaves that choice alone. An entry left by a moved
  folder or another copy shows as off; turning it on points it at this copy.
- **Home answers three questions** next to the controller drawing: is the controller all right (battery, connection,
  a muted microphone), what games see (with the same choice as the Emulation page) and which profile runs (with the
  recent ones to switch to). A "Needs attention" block appears only when something does: another gamepad program,
  drivers missing for the emulation the profile asks for, Steam next to a virtual controller. The cards that only
  repeated the menu are gone; Diagnostics stays in Settings.
- **The Emulation page goes step by step**: usbip-win2, HidHide, what games see, Check, each with a check mark once
  done. Each driver says why it is needed, which version SenseBridge was checked with and what installing it involves
  (no restart for usbip-win2, but USB devices stop for a moment; HidHide may ask for a restart and can be left out). A
  usbip-win2 release SenseBridge does not know, or one its author calls unsafe, is named as such instead of
  "installed".
- **The tray menu** shows the controller and its battery, and switches what games see (saved in the running profile,
  like on the Emulation page), the profile and the microphone without opening the window.
- **Notifications** from the tray icon: the controller's battery is at 15 % or below, emulation did not start, or
  another gamepad program started while the window is closed. Each is said once (the battery again after charging)
  and can be turned off in Settings → Notifications. None shows during a full-screen game or Windows' quiet time.
- **The first run asks what the controller is for**: games that support the DualSense, games that know only Xbox
  controllers, music and films, or lights and checking the controller. That sets what games see by default (for
  DualSense games a virtual DualSense only over Bluetooth; over the cable games see the real one), shows the drivers
  step only when emulation needs them, opens the fitting page at the end and offers to start with Windows (off unless
  you turn it on).
- **Errors say what happened and what to do**, in your language, instead of Windows' own English message: a driver
  that did not answer in time, refused the virtual controller or is blocked; another program holding the controller's
  sound; microphone access turned off. Emulation errors offer Try again.
- The check for other gamepad programs also finds reWASD, DualSenseY, DSZ and Sony's firmware updater, and says in
  your language what to do about each. While Steam runs, Home says which Steam setting to turn off.
- On the Emulation page, the chosen way games see the controller no longer stays selected after it failed to start.
- Macro recording stops with Esc (not recorded), and letting go of Enter after New macro is no longer recorded.
- The Mapping list no longer turns white under the mouse, and on the Haptics page the title no longer runs under the
  File and Test buttons in a narrow window.
- A controller that is pulled out while a game reads it through the virtual DualSense can no longer crash SenseBridge:
  the controller closes only after everything using it has let go. A controller that stops answering holds up exit
  for at most a fraction of a second.

- **A damaged or hand-edited settings or profile file no longer stops SenseBridge from starting.** A broken
  `settings.json` is kept as a copy and the newest good backup is used; empty sections get their defaults; a broken
  profile is skipped and left as it is.
- A settings file that another program (antivirus, cloud sync) holds for a moment is read again instead of being taken
  for a broken one. A settings file from a newer SenseBridge is read as far as possible and never overwritten.
- Settings, profiles and the list of system changes to undo are now really flushed to the disk before they replace the
  old file, so a power cut cannot leave a half-written file.
- **The list of system changes to undo survives more.** If it is damaged, SenseBridge reads its previous copy and shows
  hidden controllers to games again at once; a muted microphone and HidHide's own switch wait for your answer.
- Two SenseBridge programs (the app and the command line) no longer undo each other's changes while both run.
- `sensebridge panic-restore` asks the running SenseBridge to undo its changes instead of pulling them away under it.

### Security

- **An imported profile does nothing outside games until you confirm it.** Its keys, mouse, macros and switching on
  with a game stay off; the Profiles page lists what it would do, risky combinations (the Windows key, Alt + F4, a
  macro that types a command) first and in red, and Turn them on enables them. Profile files over 1 MB are refused.
- SenseBridge's window and command line talk only to its own background part, and it answers only them. A program that
  takes SenseBridge's connection name is refused, and the tray icon says so. So is a sandboxed (low integrity)
  program, even one named like SenseBridge.
- A malformed message to the background part ends only that connection, never SenseBridge.
- SenseBridge loads hidapi.dll only from its own folder by full path, and other system libraries and Explorer only
  from Windows' own folders, so a file of the same name placed elsewhere is never run.
- Logs and diagnostics no longer show the connected controller's serial number or full MAC address, nor your user name
  in paths like `\Device\HarddiskVolume3\Users\…`.
- **Emulation answers only the usbip-win2 driver.** Other programs on the PC can no longer connect to the virtual
  controller to read its input, send it rumble or sound, or read the real controller's feature reports. Its address is
  random and is never listed.
- Broken audio packets or a driver that stops reading end only the virtual controller's connection: they can no longer
  stop SenseBridge, freeze the controller's input or hold up exit.
- The virtual DualSense passes on only the feature reports games read (calibration, pairing, firmware).
- A haptics file is opened only if it is a .wav on this PC, up to 64 MB and 8 channels; a broken or odd file shows a
  message instead of stopping SenseBridge. Diagnostics are saved only as a .zip on this PC, and a failed save says so.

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

[Unreleased]: https://github.com/Eskent/SenseBridge/compare/v0.1.0-preview.3...HEAD
[0.1.0-preview.3]: https://github.com/Eskent/SenseBridge/compare/v0.1.0-preview.2...v0.1.0-preview.3
[0.1.0-preview.2]: https://github.com/Eskent/SenseBridge/compare/v0.1.0-preview.1...v0.1.0-preview.2
[0.1.0-preview.1]: https://github.com/Eskent/SenseBridge/releases/tag/v0.1.0-preview.1
