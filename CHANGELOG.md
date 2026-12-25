# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/) and the project uses [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.2.1] – 2026-12-25

### Added
- Lighting for Logitech mice with a single-colour logo light (HID++ feature 0x1300, tried on a G402): off, steady or breathing, with brightness and speed.

### Changed
- Keyboards are no longer listed on the Lighting page unless you choose "Show it anyway", and a device that is not listed is not touched.

## [0.2.0] – 2026-12-25

### Added
- **Lighting** page: finds devices with controllable lights (HID LampArray), draws every light where it sits on the device and sends colours directly to the device, also while another window has the focus.
- Effects: one colour, breathing, colour cycle, rainbow wave, two-colour wave, sparkle, and rings that react to clicks and key presses; speed and brightness; colours by preset, hue slider or hex value.
- Lighting profiles per device, stored in `lighting.json`. Devices are left alone until an effect is chosen and get their own lighting back on exit.

### Changed
- The app is now called **mouse-mapper** (was mouse-detector): new exe name, repository and settings folder (`%APPDATA%\mouse-mapper`). Settings from 0.1.0 are not moved automatically; copy the files from `%APPDATA%\mouse-detector` if you want to keep them.

## [0.1.0] – 2026-12-25

### Added
- Mouse discovery through the Raw Input device list and HID strings: name, manufacturer, vendor/product id, connection type, reported button count and every channel of the device.
- Keyboards that only report a mouse to Windows are recognised and left out of the list, with a per-device "It is a mouse – show it" override and a manual Hide.
- Live view: the mouse in use is marked, and the row of a pressed button lights up.
- "Map mouse": press buttons to add the ones that are not listed yet, including buttons that send keyboard keys and buttons that report over a vendor or consumer-control channel.
- Button functions: another mouse button, a key or shortcut, media and special keys, scrolling, or disabled.
- Per-mouse profiles stored as JSON; own names for mice and buttons.
- Remapping engine that matches a button to its device (Raw Input) before replacing it (low-level hooks), with a fallback when Windows does not report the device.
- Emergency pause with Ctrl + Alt + Shift + F12 and from the tray icon.
- Light and dark theme, tray icon, start with Windows, portable mode.
- Diagnostics report with device paths hidden by default.
