# Risks

| # | Risk | Impact | Mitigation |
|---|---|---|---|
| 1 | usbip-win2 may not handle isochronous USB audio well (needed for Virtual DualSense audio, Phase 4) | No game haptics/speaker through the virtual pad | Prototype a minimal virtual USB audio device early (end of Phase 2 / Phase 3) before building on it |
| 2 | The development PC has no Bluetooth radio that shows the DualSense to Windows (a gaming dongle hides it) | BT code can't be verified on hardware | Unit tests with reference bytes; Lab logs; recommend a BT 5.x adapter (Intel AX200/AX210, Realtek-based USB) |
| 3 | BT bandwidth / adapter quality: input 0x31 + haptics 0x32 + speaker 0x39 at once | Stutter, latency | Latency monitor (Phase 3/6), adaptive rates |
| 4 | Report 0x32 size and channel order differ between sources | Broken haptics | Record both in PROTOCOL.md, test variants in Lab |
| 5 | ~~Trigger flag bits / offsets only from community docs~~ — confirmed on USB 2026-12-19 | — | Re-check over BT |
| 6 | Anti-cheat reacts to virtual devices / HidHide | Game won't start / ban risk | Detect known anti-cheats, recommend Off mode |
| 7 | Other apps grab the device (Steam Input, DS4Windows, DSX) | Double input, no output | Conflict detector (Phase 2/6) |
| 8 | Windows Insider builds break HidHide/usbip drivers | Emulation unavailable | Driver health check + clear UI message |
| 10 | GC pauses of the UI stall the real-time (haptics) thread: measured up to 9 ms with Lab open, 0.99 ms without UI | Haptics stutter | Split Host / UI processes (decided, Phase 3) |
| 11 | No PC Bluetooth radio on the dev PC at all (Bluetooth check, 2026-12-19) | All BT work stays 🧪 | Bluetooth 5.x adapter; BT check in the app explains it |
| 9 | Opening the HID device shared with Windows/Steam on BT can cause output races | Flicker, wrong LEDs | Output only on change + keep-alive; document in Lab |
| 12 | HidHide takes one client at a time; its settings app (HidHide Configuration Client) holds it while its window is open | SenseBridge can neither hide nor show a controller then. If the PC shuts down meanwhile, the controller stays hidden until SenseBridge starts again | Busy is never taken for uninstalled: emulation does not start, a restore stays in the journal and is retried every 2 s, and the window asks to close the settings app |
| 13 | usbip-win2 and HidHide open their control devices to every user. usbip-win2's own Security Note (`drivers/ude/vhci_ioctl.cpp`, before `plugin_hardware`) says any local program can make the driver connect anywhere as SYSTEM, and lists fixes its authors consider: an admin check, impersonating the caller, refusing loopback (127.0.0.1, ::1), or an admin-only device ACL | A local program can attach its own USB/IP device or change HidHide's lists. If a new usbip-win2 refuses loopback or non-admin callers, SenseBridge's emulation stops working | SenseBridge answers only connections owned by the System process (the driver), with a random bus id and an empty device list. Before a new usbip-win2 version goes into the layout table (`UsbIpWin2.Layout`), read this note again and check emulation on hardware |
