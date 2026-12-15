# Changelog

Version numbers follow [Semantic Versioning](https://semver.org): MAJOR.MINOR.PATCH.

## [1.1.0] - 2026-12-15

- **Works on any PC with just the exe.** OpenRGB is now built into `RgbSync.exe`. If OpenRGB isn't installed, the app unpacks its own copy on first run (to `%LOCALAPPDATA%\RgbSync`) and starts it automatically. An installed OpenRGB is still used if there is one.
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
