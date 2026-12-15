# RGB Sync

A small Windows app that makes all the RGB lighting in a PC match: one static color across every device, or a rainbow wave that travels around the case.

It drives the hardware through [OpenRGB](https://openrgb.org), so it works with anything OpenRGB supports (motherboards, GPUs, RAM, Corsair/NZXT/other fan controllers, LED strips, keyboards, mice…).

## Download

Get **`RgbSync.exe`** from the [latest release](../../releases/latest) (under *Assets* — not the "Source code" links). No installer: put it in a folder of its own and run it. Settings are saved next to the exe.

Windows may say "Windows protected your PC" because the exe isn't code-signed: click **More info → Run anyway**.

## Requirements

- Windows 10 or 11 — nothing else. OpenRGB is built into the exe: if it isn't installed, RGB Sync unpacks its own copy to `%LOCALAPPDATA%\RgbSync` on first run and starts it in the background. An installed OpenRGB is used instead if there is one.
- Close other RGB software (Signal RGB, iCUE, Armoury Crate, Mystic Light, Polychrome…) — they fight over the same hardware and cause flicker.
- RAM lighting and some motherboards are reached over SMBus, which needs OpenRGB's kernel driver ([PawnIO](https://pawnio.eu)) installed and the app run as administrator. USB devices (fan/LED controllers, most motherboards' ARGB, keyboards, mice) and most GPUs work without it.

The first time OpenRGB's server starts, Windows Firewall may ask about network access. Choose **Cancel** — RGB Sync only connects from the same PC.

## Using it

- **Effect** — static color, rainbow wave, spectrum cycle, breathing or off, with brightness and speed.
- **Devices** — tick the devices to control. For the rainbow wave, use *Move up/down* to order them the way they sit around your case, and *Flip device* if one runs backwards.
- **LED setup…** — fan and ARGB channels can't detect what's plugged in. Set the total number of LEDs on each channel (e.g. Corsair SP Elite = 8 per fan, LL = 16, QL = 34). If red and green look swapped on a strip, set its color order to **GRB**.
- **Calibrate…** — shows white everywhere so you can tone down a channel on a device whose white looks tinted.
- **Color correction** — on by default; makes the LEDs match the colors you pick on screen.
- **Start with Windows** — launches minimized to the tray.

## Building from source

No SDK needed — it builds with the C# compiler that ships with Windows (.NET Framework 4.x):

```powershell
.\build.ps1
```

If OpenRGB is installed in `C:\Program Files\OpenRGB`, the build puts a copy of it inside the exe (use `-OpenRgbDir` to point somewhere else). Without it, the exe still builds but needs OpenRGB installed to run.

## License notes

OpenRGB is GPL-2.0 software by its authors; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Releasing a new version

1. Commit your changes.
2. Add a `## [x.y.z] - date` section to the top of `CHANGELOG.md`.
3. Run `.\release.ps1 -Version x.y.z` — it sets the version in the app, builds, commits, tags `vx.y.z`, pushes, and publishes a GitHub release with the exe attached.
