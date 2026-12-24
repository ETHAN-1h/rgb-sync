# RGB Sync

A small Windows app that makes all the RGB lighting in a PC match: one static color across every device, or a rainbow wave that travels around the case.

It drives the hardware through [OpenRGB](https://openrgb.org), so it works with anything OpenRGB supports (motherboards, GPUs, RAM, Corsair/NZXT/other fan controllers, LED strips, keyboards, mice…).

## Download

Get **`RgbSync-<version>-Windows.exe`** (for example `RgbSync-1.2.1-Windows.exe`) from the [latest release](../../releases/latest), under *Assets* — not the "Source code" links. No installer: put it in a folder of its own and run it. Settings are saved next to the exe, whatever the file is called.

Windows may say "Windows protected your PC" because the exe isn't code-signed: click **More info → Run anyway**.

## Requirements

- Windows 10 or 11.
- [OpenRGB](https://openrgb.org), which does the talking to the hardware. If it isn't installed, RGB Sync offers to install it for you (through winget, Windows' package manager — or it opens the download page). After that, RGB Sync starts it in the background by itself.
- Close other RGB software (Signal RGB, iCUE, Armoury Crate, Mystic Light, Polychrome…) — they fight over the same hardware and cause flicker.
- RAM lighting and some motherboards are reached over SMBus, which needs OpenRGB's kernel driver ([PawnIO](https://pawnio.eu)) installed and the app run as administrator. USB devices (fan/LED controllers, most motherboards' ARGB, keyboards, mice) and most GPUs work without it.

The first time OpenRGB's server starts, Windows Firewall may ask about network access. Choose **Cancel** — RGB Sync only connects from the same PC.

## Using it

The window is laid out like a lighting console: colour on the left, devices on the right.

- **Colour** — pick on the **Wheel** (click or drag) or from the **Presets** tiles. The tall fader next to the wheel is brightness.
- **Effects** — Static, Rainbow, Cycle, Breathe or Off, with **Speed** and **Rainbows** faders underneath.
- **Devices** — each device is a numbered tile, and the strip across its top shows its LEDs live. The rainbow wave travels through the tiles in number order, so use **Earlier / Later** to put them in the order they sit around your case, and **Flip** if one runs backwards. Double-click a tile (or use **On / Off**) to leave a device alone.
- **One colour per device** — click a tile (Ctrl+click for several), then pick an effect or colour: only those devices change. **Select all** and pick an effect to put every device back on the same one.
- **LED setup** — fan and ARGB channels can't detect what's plugged in. Set the total number of LEDs on each channel (e.g. Corsair SP Elite = 8 per fan, LL = 16, QL = 34). If red and green look swapped on a strip, set its color order to **GRB**.
- **Calibrate** — shows white everywhere so you can tone down a channel on a device whose white looks tinted.
- **Color correction** — on by default; makes the LEDs match the colors you pick on screen.
- **Start with Windows** — launches minimized to the tray.

## Building from source

No SDK needed — it builds with the C# compiler that ships with Windows (.NET Framework 4.x):

```powershell
.\build.ps1
```
## Releasing a new version

1. Commit your changes.
2. Add a `## [x.y.z] - date` section to the top of `CHANGELOG.md`.
3. Run `.\release.ps1 -Version x.y.z` — it sets the version in the app, builds, checks the exe with Windows Defender (and stops if it's flagged), commits, tags `vx.y.z`, pushes, and publishes a GitHub release with the exe attached.
