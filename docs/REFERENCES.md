# Reference sources

Full sources are cloned locally into `refs/` (git-ignored) with `git clone --depth 1`. Protocol facts must come from
these files, not from web summaries (SPEC §5). Update the commit column when a reference is re-cloned.

Cloned 2026-12-19.

| Local path | Source | Commit / version | Commit date | License | Use |
|---|---|---|---|---|---|
| `refs/linux/hid-playstation.c` | torvalds/linux `drivers/hid/hid-playstation.c` (raw file) | last file commit `4dd10fbbeb9c` | 2026-10-29 | GPL-2.0 | Facts only |
| `refs/SAxense` | github.com/egormanga/SAxense | `6fd1648` | 2026-01-29 | MPL-2.0 | Facts only (BT haptics 0x32) |
| `refs/dsz` | github.com/MaximumFreak/dsz | `6d60e23` | 2026-11-27 | MIT | Architecture, 0x32 / 0x39, USB/IP |
| `refs/DualSenseY-v2` | github.com/WujekFoliarz/DualSenseY-v2 | `43622c8` | 2026-11-17 | MIT | Audio-to-haptics, DSX mod support |
| `refs/dualsense-ts` | github.com/nsfm/dualsense-ts | `2abad2a` | 2026-12-15 | LGPL — facts only | Triggers, BT haptics, audio flags (PROTOCOL.md §4.4) |
| `refs/DualSense-Windows` | github.com/Ohjurot/DualSense-Windows | `a78fbab` | 2025-03-10 | MIT | Output report field names |
| `refs/DualSenseX` | github.com/Paliverse/DualSenseX | `8741cb4` | 2026-12-07 | no license file — facts only (UDP format) | UDP mod instruction format only |
| `refs/usbip-win2` | github.com/vadimgrn/usbip-win2 | `77a781e` | 2026-11-08 | BSD-2-Clause | USB/IP client (virtual devices) |
| `refs/HidHide` | github.com/nefarius/HidHide | `5aba4b1` | 2026-11-09 | MIT | Hiding the real controller |
| `refs/ViGEmBus` | github.com/nefarius/ViGEmBus | `d986e1d` | 2023-09-08 | BSD-3-Clause | Fallback only (project retired) |
| `refs/DS5Dongle` | github.com/awalol/DS5Dongle | `3c43774` | 2026-12-17 | MIT | Hardware analogue, behaviour comparison |
| `refs/DS5_Bridge` | github.com/SundayMoments/DS5_Bridge | `d3c8b74` | 2026-12-18 | AGPL — facts only | Hardware analogue, behaviour comparison |
| `refs/nielk1-trigger-gist` | gist 6d54cc2c00d2201ccb8c2720ad7538db (Nielk1) | `f73a299` | — | MIT | Trigger effects (ported) |
| `refs/gists/dogtopus-894da226` | gist 894da226d73afb3bdd195df41b3a26aa (dogtopus) | `5b48011` | — | — | HID descriptor, interface notes |
| `refs/gists/Ryochan7-91a9759d` | gist 91a9759deb5dff3096fc5afd50ba19e2 (Ryochan7) | `aac999d` | — | — | BT input report layout |
| `refs/gists/Ryochan7-ef8fabae` | gist ef8fabae34c0d8b30e2ab057f3e6e039 (Ryochan7) | `6cb5941` | — | — | USB input report layout |

Not cloned yet: controllers.fandom.com wiki (web page, save as HTML when needed), game mods for DSX
(ForzaDSX, DualSense4GTA5, Limai's Cyberpunk mod) — needed in Phase 8.

"check before use" = read the repository's LICENSE before quoting or porting anything.

Re-clone:
```bash
cd refs && git clone --depth 1 https://github.com/<owner>/<repo>.git
```
