# Changelog

Version numbers follow [Semantic Versioning](https://semver.org): MAJOR.MINOR.PATCH.

## [1.2.0] - 2026-12-16

New lighting-console style window.

- Black console look: top status bar, dark-red selected tabs and buttons, outlined tiles.
- Big colour wheel (click or drag to pick) with a vertical brightness fader, plus a Presets tab of 16 colour tiles. Shows the R/G/B values of the current colour.
- Effect buttons with icons (Static, Rainbow, Cycle, Breathe, Off) and Speed/Rainbows faders.
- Devices are now numbered tiles in wave order, each with a strip across the top showing its LEDs live. Click a tile to select it, double-click to turn it on or off.
- Device toolbar: Earlier, Later, Flip, On/Off, Calibrate, LED setup, Rescan, Forget.

## [1.1.1] - 2026-12-15

- **Fixes the "virus detected" download warning in 1.1.0.** Windows Defender's machine-learning check (Trojan:Win32/Wacatac.B!ml) flagged 1.1.0 because it carried OpenRGB packed inside the exe. OpenRGB is no longer packed in; the exe is small again and scans clean.
- If OpenRGB isn't installed, RGB Sync now asks to install it (with winget, Windows' package manager), or opens the download page if that doesn't work. It starts OpenRGB by itself once it's installed.
- Finds OpenRGB wherever its installer put it, not only in Program Files.
- The release script checks the exe with Windows Defender before publishing.

## [1.1.0] - 2026-12-15

- OpenRGB built into the exe (withdrawn in 1.1.1: it triggered a false virus warning).
- New look: dark navy theme with a header bar, blue buttons and green confirm buttons.
- The release script no longer refuses to run when a copy of RGB Sync is open from a different folder.

## [1.0.0] - 2026-12-15

First release.

- Controls every OpenRGB-supported device from one window: motherboard, GPU, RAM, fans, LED strips and more.
- Effects: static color, rainbow wave, spectrum cycle, breathing, off.
- Rainbow wave travels through devices in the order you set, so it can go around the case. Each device can be flipped.
- Color correction (gamma) so LED colors match what you pick on screen.
- Per-device white-balance calibration.
- LED setup per zone: set LED counts for fan and ARGB channels, and the color order (RGB, GRB, …) for strips with swapped colors.
- Starts OpenRGB in the background automatically if it isn't running.
- Minimizes to the system tray, with an option to start with Windows.
