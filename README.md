# ScreenWeave · 屏间

**One keyboard and mouse. All your screens. Windows, macOS and Android.**

Turn the computers, Mac and Android tablet on your desk into one seamless workspace. Arrange every display the way it physically sits, then glide the pointer across a shared edge: the keyboard follows, the clipboard comes along, and a right-click sends files or whole folders to the device next to it.

Input, clipboard and file transfers travel directly over the local network with end-to-end encryption. **No account. No cloud. No root. Free and open source under Apache-2.0.**

<p align="center">
  <a href="https://github.com/basketkun/ScreenWeave/releases/tag/v0.3.5-preview.12"><img alt="Release: v0.3.5-preview.12" src="https://img.shields.io/badge/release-v0.3.5--preview.12-2ea44f"></a>
  <a href="LICENSE"><img alt="License: Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-blue"></a>
  <img alt="Platforms: Windows, macOS, Android" src="https://img.shields.io/badge/platforms-Windows%20%C2%B7%20macOS%20%C2%B7%20Android-informational">
  <img alt="Core: Rust" src="https://img.shields.io/badge/core-Rust-dea584">
</p>

<p align="center">
  <b><a href="https://github.com/basketkun/ScreenWeave/releases/tag/v0.3.5-preview.12">⬇ Download 0.3.5 preview 12</a></b> ·
  <a href="README_zh.md">中文</a> ·
  <a href="#why-screenweave">Why ScreenWeave?</a> ·
  <a href="#features">Features</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="docs/BUILD.md">Build from source</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="SECURITY.md">Security</a> ·
  <a href="LICENSE">License</a>
</p>

![ScreenWeave screen layout: two Windows displays on either side of a Mac, with an Android tablet above](docs/previews/desktop.png)

> **0.3.5 preview 12.** A paired Mac (build 41) can control the Windows lock screen after you enable the option under Keyboard and Mouse on Windows 0.3.5.34. Windows still verifies your credentials. First sign-in after a cold boot has yet to be tested on hardware.

## Why ScreenWeave?

| | |
| --- | --- |
| 📱 **Android without root** | Use your Android phone or tablet as just another screen beside your computer. ScreenWeave relies on the system accessibility service and pointer capture, so there is no root and no extra input method to install. |
| 🖥️ **Layouts per display, not per computer** | Place each display on its own, even when two displays belong to the same PC. Put a Mac between the two monitors of one Windows PC if that is how your desk looks. Save several layout profiles and switch between them. |
| 🖱️➡️📁 **Right-click to send files and folders** | Select files or a whole folder in File Explorer or Finder, right-click, and send them to a paired device. Subfolders and empty folders are kept, and originals stay where they are. |
| 📋 **Clipboard that follows you** | Copy text or an image on one device and paste it on the next. Shared by default after the first permanent pairing, and easy to turn off. |
| 🔐 **Private by design** | Devices pair with a one-time four-digit code and talk over QUIC with mutual TLS 1.3. Nothing leaves your local network, and no account is needed. |
| 🤖 **Ready for AI assistants** | A local MCP interface lets a connected assistant click labelled controls on a paired device, with access you can revoke per device. |

## Features

- **Keyboard and mouse sharing across three platforms.** Control Windows, macOS and Android devices from one physical keyboard and mouse. The keyboard follows the pointer.
- **Per-display layouts.** Each display is placed independently, even when two displays belong to the same computer. For example, a Mac can sit between the two monitors of one Windows PC. Save several layout profiles per input source and switch between them.
- **Android without root.** Click a text field on Android and type with your computer keyboard. ScreenWeave uses Android’s input connection or an editable accessibility field. No extra keyboard app is needed.
- **Clipboard sharing.** Text and images are shared by default after the first permanent pairing (can be turned off). Clipboard file sync requires separate authorization.
- **Send files and folders.** Right-click files or a whole folder in File Explorer or Finder and send them to a paired device. The recipient confirms each transfer by default, or can enable automatic receiving. Subfolders and empty folders are preserved, originals stay on the sender, and name collisions are saved as copies.
- **Encrypted local connections.** Devices pair with a one-time four-digit code and talk over QUIC with mutual TLS 1.3. Unpaired devices cannot send input.
- **No router? No problem.** Use an Android local hotspot, or Bluetooth direct connection on supported devices. Temporary pairings expire on disconnect or after two hours.
- **Wake on approach.** Moving toward a sleeping Mac or Android device can ask it to wake the screen. Secure lock screens still require you to unlock them yourself.
- **Windows sign-in keyboard and mouse.** After a one-time confirmation on the Windows PC, a permanently paired Mac can operate the Windows lock-screen PIN and first sign-in screen over the existing LAN pairing, with no extra software. Windows still verifies the credential; clipboard, files and Agent pause during sign-in.
- **Local MCP interface for AI assistants.** Ask a connected assistant to click a button on a paired device. It works on accessible control labels, not screenshots, and access can be revoked per device.
- **Emergency stop.** Press **Ctrl + Alt + Esc** (Windows) or **Control + Option + Esc** (macOS) to take back control instantly.

## Platform support

| Platform | Requirement | Notes |
| --- | --- | --- |
| Windows | Windows x64 | Use the installer or extract the entire portable ZIP. Choose automatic startup in the installer or under Keyboard and Mouse. No separate .NET installation is needed. No Authenticode signature. |
| macOS | macOS 14 or later, Apple Silicon | Source build in this preview. Accessibility permission to receive input; Input Monitoring when the Mac provides the keyboard and mouse. |
| Android | Android 9 or later, ARM64 | Enable the ScreenWeave accessibility service. Text entry works in compatible focused editors. Restricted fields and some custom views may block it. |
| Android TV | Android 7 or later, ARMv7 or ARM64 | [One TV APK](https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Android-TV.apk) for both architectures. Set it up with the remote, then type the TV code on your computer. |

## Quick start

1. **Install** ScreenWeave on each device (see [build guide](docs/BUILD.md) for macOS).
2. **Pair.** Join the same trusted network. On Android, enable the ScreenWeave accessibility service at first launch and return to see the pairing code. On your computer, select **Add Device** and enter that code. Between two computers, open **Add Device** on both.
3. **Arrange.** Open the screen layout and drag the screens so that neighbouring edges touch. Corners that only touch at a point cannot be crossed.
4. **Move.** After granting the system permissions, move the pointer across a touching edge to switch devices.

### Updates

Install this preview manually once. Open **Devices & permissions → Software updates**, or **Software updates** on the TV home screen. By default, a foreground check runs at most once a day. Downloads and installation require confirmation. Turn on 国内加速 to try two third-party routes if GitHub is unavailable. The clients verify the signed index and SHA-256 before offering a file. See the [Chinese download table](README_zh.md) for first-time downloads.

## Limitations

- You need to see the target display because ScreenWeave only shares input and data.
- Sharing uses private, link-local or loopback IPv4. It works offline with update checks disabled.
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
