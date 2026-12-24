# ScreenWeave · 屏间

**One mouse and keyboard across Windows, macOS and Android.**

Arrange your screens the way they sit on your desk. Move the pointer across a shared edge and the keyboard follows. Devices connect directly over your local network. No account, no cloud.

[中文](README_zh.md) · [Features](#features) · [Quick start](#quick-start) · [Build from source](docs/BUILD.md) · [Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [License](LICENSE)

![ScreenWeave screen layout: two Windows displays on either side of a Mac, with an Android tablet above](docs/previews/desktop.png)

> **Status: 0.3.5 preview.** Windows and Android builds are unsigned / development-signed. The macOS app is distributed as source in this preview. Expect rough edges and please report issues.

## Features

- **Keyboard and mouse sharing across three platforms.** Control Windows, macOS and Android devices from one physical keyboard and mouse. The keyboard follows the pointer.
- **Per-display layouts.** Each display is placed independently, even when two displays belong to the same computer. For example, a Mac can sit between the two monitors of one Windows PC. Save several layout profiles per input source and switch between them.
- **Android without root.** Android uses the system's accessibility service and pointer capture, plus the Android 13 input connection for text entry. No root and no extra input method required.
- **Clipboard sharing.** Text and images are shared by default after the first permanent pairing (can be turned off). Clipboard file sync requires separate authorization.
- **Send files and folders.** Right-click files or a whole folder in File Explorer or Finder and send them to a paired device. The recipient confirms each transfer by default, or can enable automatic receiving. Subfolders and empty folders are preserved, originals stay on the sender, and name collisions are saved as copies.
- **Encrypted local connections.** Devices pair with a one-time four-digit code and talk over QUIC with mutual TLS 1.3. Unpaired devices cannot send input.
- **No router? No problem.** Use an Android local hotspot, or Bluetooth direct connection on supported devices. Temporary pairings expire on disconnect or after two hours.
- **Wake on approach.** Moving toward a sleeping Mac or Android device can ask it to wake the screen. Secure lock screens still require you to unlock them yourself.
- **Local MCP interface for AI assistants.** Ask a connected assistant to click a button on a paired device. It works on accessible control labels, not screenshots, and access can be revoked per device.
- **Emergency stop.** Press **Ctrl + Alt + Esc** (Windows) or **Control + Option + Esc** (macOS) to take back control instantly.

## Platform support

| Platform | Requirement | Notes |
| --- | --- | --- |
| Windows | Windows x64, [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) | Installer or portable ZIP. Not Authenticode-signed. |
| macOS | macOS 14 or later, Apple Silicon | Source build in this preview. Accessibility permission to receive input; Input Monitoring when the Mac provides the keyboard and mouse. |
| Android | Android 9 or later, ARM64 | Enable the ScreenWeave accessibility service. Text entry requires Android 13 or later and a compatible text field. |

## Quick start

1. **Install** ScreenWeave on each device (see [build guide](docs/BUILD.md) for macOS).
2. **Pair.** Connect the devices to the same trusted network and open **Add Device** on both. On the computer with your keyboard and mouse, select the other device and enter the four-digit code it shows.
3. **Arrange.** Open the screen layout and drag the screens so that neighbouring edges touch. Corners that only touch at a point cannot be crossed.
4. **Move.** After granting the system permissions, move the pointer across a touching edge to switch devices.

## Limitations

- ScreenWeave shares input, not video. You need to be able to see the target screen.
- Local network only (private, link-local and loopback IPv4). No internet relay.
- Power saving on some Android devices can freeze the app or network; pressing the power button may be needed.
- Protected system screens and some apps may reject injected input.
- File transfers work between ScreenWeave devices only; they are not compatible with standalone LocalSend clients.

## Project layout

| Directory | Contents |
| --- | --- |
| `core/` | Shared Rust core: pairing, screen geometry, input routing, clipboard and file transfer |
| `Windows/` · `macOS/` · `Android/` | Platform apps (C#/.NET, Swift/AppKit, Kotlin) |
| `agent/` | Local MCP adapter for AI assistants |
| `tests/` · `scripts/` | Cross-platform tests, build and packaging scripts |

## Acknowledgements

ScreenWeave builds on ideas and code from the open-source community:

- **[LocalSend](https://github.com/localsend/localsend)** (Apache-2.0): the file models, chunked streaming I/O and cross-platform filename rules in `core/src/transfer/localsend/` are reused and adapted from LocalSend, and parts of the Android file access code are adapted from LocalSend for Android. The LocalSend license is included in [`core/src/transfer/localsend/LICENSE`](core/src/transfer/localsend/LICENSE). ScreenWeave uses its own paired connections and is not interoperable with LocalSend clients.
- **[Input Leap](https://github.com/input-leap/input-leap)** (GPL-2.0): reference for macOS keyboard/mouse switching, cursor visibility and event handling, key-release ordering, Windows input-hook recovery, and edge-switch options such as edge delay and hot corners.
- **[Deskflow](https://github.com/deskflow/deskflow)**: reference for screen-switch checks while mouse buttons are held, macOS permission handling and macOS event numbering.
- **[Synergy](https://symless.com/synergy)**: reference for cursor-lock behaviour.
- **[Lan Mouse](https://github.com/feschber/lan-mouse)**, **[TwinDesk](https://github.com/InukaAsith/TwinDesk)**, **[KDE Connect](https://github.com/KDE/kdeconnect-android)**, **Mouser**, **Solaar** and **logiops**: references for edge handling, multi-display topology, background services and Logitech mouse input.

See [docs/BUILD.md](docs/BUILD.md) for the detailed list of references and [docs/NOTICES.md](docs/NOTICES.md) for third-party components and licenses.

## Contributing

Bug reports and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md). Please do not post real device names, user names, IP addresses or pairing details in public issues. Report security issues as described in [SECURITY.md](SECURITY.md).

## License

ScreenWeave is licensed under the [Apache License 2.0](LICENSE). Third-party components keep their own licenses; see [docs/NOTICES.md](docs/NOTICES.md) and [docs/THIRD-PARTY-LICENSES.txt](docs/THIRD-PARTY-LICENSES.txt).
