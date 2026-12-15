# Third-party software

## OpenRGB

Release builds of `RgbSync.exe` contain an unmodified copy of [OpenRGB](https://openrgb.org)
(the Windows build, with its Qt, hidapi and libusb libraries). It is unpacked to
`%LOCALAPPDATA%\RgbSync` and run as a separate program when OpenRGB isn't installed on the PC.

- License: GNU General Public License v2 — full text in [licenses/OpenRGB-GPL-2.0.txt](licenses/OpenRGB-GPL-2.0.txt),
  also attached to every release and placed next to the unpacked `OpenRGB.exe`.
- Source code: https://gitlab.com/CalcProgrammer1/OpenRGB (linked from https://openrgb.org).

RGB Sync itself does not include OpenRGB code; it talks to OpenRGB over its local SDK network protocol.
