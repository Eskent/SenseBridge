# Contributing

Thanks for helping. The most useful thing you can send is a bug report with a diagnostics zip
(Settings → Diagnostics → Save diagnostics). Personal data in it is masked and it is never uploaded by the app.

## Ground rules

- **Clean room.** Never decompile, patch or copy DSX or other closed tools. Code under GPL or MPL (Linux, SAxense) is a
  source of facts only; nothing from it is copied. Code ported from permissive projects is credited in
  [THIRD_PARTY.md](THIRD_PARTY.md).
- **Every protocol constant has a source.** Add new bytes and flags to [docs/PROTOCOL.md](docs/PROTOCOL.md) with a source
  and a status: ✅ confirmed, ⚠ single source, ❓ sources disagree.
- **No firmware writes, no own kernel drivers.** Only signed third-party drivers (HidHide, usbip-win2), and every system
  change goes through the rollback journal.
- **Privacy.** Never log or show MAC addresses, serial numbers, user names or profile paths unmasked. Screenshots come
  from demo mode (`--demo`).

## Build and test

```powershell
dotnet build SenseBridge.sln
dotnet test SenseBridge.sln
dotnet format SenseBridge.sln --verify-no-changes
dotnet run --project src/SenseBridge.App -- --demo
```

Set `SENSEBRIDGE_HOME` to a folder to run an isolated instance with its own settings, logs, pipe and mutexes, next to an
installed SenseBridge.

## Code

- Core has no UI dependencies. The window never opens HID devices; the host process owns them.
- Hot paths (input read, output write, lighting tick) allocate nothing. Keep it that way; tests check it.
- Comments that cite `SPEC §n` refer to the maintainer's design brief, which is not published.
- UI colours, sizes and durations come from `src/SenseBridge.App/Theme/Tokens.xaml`. Text pairs must pass WCAG AA
  (`DesignTokenTests`). Animate only opacity, transforms and colour; respect Reduce motion.
- Interface text lives in `src/SenseBridge.App/Localization/Strings.resx` (English) and `Strings.uk.resx` (Ukrainian);
  the tray's in `src/SenseBridge.Host/Localization`. XAML uses `{l:T Key}`, code uses `Loc.T("Key")`. Add every new key
  to both files; `LocalizationTests` checks keys and `{0}` placeholders. The app ships in these two languages only.
  Run with `--pseudo` to stretch every string by 40 % and find text that gets cut off.
- Colours come from tokens, never literals, so high contrast can replace them (`Theme/HighContrast.cs`). Run with
  `--high-contrast` to see the app in the system's contrast colours without changing Windows.
- [Conventional Commits](https://www.conventionalcommits.org): `feat(lighting): …`, `fix(app): …`, `docs: …`.
- One change per pull request, with tests where it makes sense and a screenshot from demo mode for UI changes.
