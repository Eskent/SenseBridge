# Security

## Supported versions

Only the latest release gets fixes while SenseBridge is in preview.

## Reporting a vulnerability

Please report privately through GitHub: **Security → Report a vulnerability** in this repository. Don't open a public
issue. You'll get an answer within a week, and credit in the fix's release notes if you want it.

## What is in scope

- The background process (`SenseBridge.Host`) and its named pipe. The pipe accepts only the current Windows account,
  and both ends talk only to SenseBridge's own programs (the window, the CLI) that are not sandboxed (integrity level
  Medium or higher).
- The USB/IP server that serves virtual controllers while emulation is on. It listens on a random port of 127.0.0.1
  only and answers only connections opened by the System process, which is where the usbip-win2 driver connects from.
- Imported profiles: keys, mouse, macros and switching with games stay off until the user confirms them.
- Files SenseBridge writes: settings, profiles, logs, crash reports, diagnostics zips. Personal data in them should be
  masked.
- Release zips and the build pipeline.

SenseBridge makes no network requests unless you turn on Settings → Updates; then, once a day, it asks GitHub's
public API for the list of releases and only tells you about a newer one. Apart from the loopback port above, it opens
no network ports. Planned servers
for mods and the API will listen on localhost only.

## Outside SenseBridge

The drivers emulation relies on, HidHide and usbip-win2, let every program of every account on the PC use their
control devices: any local program can change which controllers HidHide hides, or ask usbip-win2 to connect a USB/IP
device. usbip-win2's own source describes this (the Security Note in `drivers/ude/vhci_ioctl.cpp`). Report such issues
to those projects; SenseBridge tracks them in [docs/RISKS.md](docs/RISKS.md).
