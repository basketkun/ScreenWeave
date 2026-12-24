# ScreenWeave · 屏间

Use one mouse and keyboard across Windows, macOS and Android on a trusted local network. Move the pointer across a shared edge and the keyboard follows. Each display can be placed independently, even when two displays belong to the same computer.

[中文介绍](README.md) · [Build guide](docs/BUILD.md) · [Release notes](CHANGELOG.md) · [Security](SECURITY.md)

![Two Windows displays with a Mac between them and an Android tablet above](docs/previews/desktop.png)

## Getting started

Version 0.3.5 is a preview. The download contains Windows and Android builds plus the source for all three platforms. Check the files against `SHA256SUMS.txt` before installing.

- **Windows x64** requires the .NET 8 Desktop Runtime.
- **macOS 14 or later on Apple Silicon** is available as [source](docs/BUILD.md) in this preview. Allow Accessibility for receiving input. Allow Input Monitoring when prompted if the Mac supplies the physical keyboard or mouse.
- **Android 9 or later on ARM64** uses an accessibility service for remote input. Text entry requires Android 13 or later and a compatible field.

Open Add Device on both devices. Initiate pairing on the computer with your keyboard and enter the code shown on the other device. Arrange the screens so their edges touch. Press **Ctrl + Alt + Esc** to take back control, or **Control + Option + Esc** on macOS.

First-time permanent pairing on fresh installations enables input, text and image sharing. The first permanently paired Windows computer can also operate the Android lock-screen pointer. Turn this off under Device Permissions. Agent access defaults to on for new permanent pairings with input enabled. Existing permissions are preserved. Clipboard file sync and Mac lock-screen input require separate authorization. Holding any mouse button keeps the pointer on the current device. Temporary pairings expire on disconnect or after two hours.

## Send files and folders

Select papers and folders in your file manager. With the Windows installer or managed trial, right-click and choose **Send to → 屏间 · device name** (under **Show more options** if needed). The portable build leaves the system menu alone. On macOS, a matching Apple team signature and enabled Finder extension provide **屏间发送到 device name** directly in Finder. With the updated app you can also use **Services → 通过屏间发送…** and choose from a panel at the pointer. The panel leaves input sharing responsive while you decide.

Clicking a device sends a request without opening the main window. Only permanently paired, available recipients that can confirm transfers are eligible. If a connection changes, reopen the menu. A stale request never goes to a different device.

You can also open **文件传输 → 文件中转** and select files or a folder beside a permanently paired device. On a desktop you can also drop items onto that row inside ScreenWeave. By default the recipient has ten minutes to review the sender, names, counts and sizes and accept or decline. Both devices must be online and unlocked. Clipboard sharing can remain off.

For automatic receiving on Windows 0.3.5.18, macOS build 24 or Android build 20, turn on **文件传输 → 接收设置 → 自动接收文件** on the receiving device. Only new requests from permanently paired devices qualify. Earlier requests still wait for a decision. The switch starts off and is independent of clipboard and legacy sharing. Saved items never open automatically.

Folder support starts with Windows 0.3.5.15, Mac build 20 and Android build 18. The sender keeps the originals. The receiver writes once, preserves subfolders and empty directories, and renames colliding roots without overwriting or merging. No archive or intermediate content cache is created by ScreenWeave. Android can use the system folder picker. Older devices with **直接发送** save regular files automatically when both sides permit legacy transfers.

The file models and streaming code are adapted from [LocalSend](https://github.com/localsend/localsend/tree/c9c3e3fc01fbf96a835838b067a30f51787344bc/packages/core/src). ScreenWeave uses its existing paired QUIC connections. Transfers require ScreenWeave on both devices. See [third-party notices](docs/NOTICES.md).

## Agent

The local Agent interface is on by default for new desktop installations. Choose **Agent → Copy MCP configuration** on the computer running your assistant. Add the `screenweave` entry to a client that supports local MCP over stdio. Choose **Other formats** for VS Code or a single server entry. Codex also has a shortcut. Existing connections and opt-outs are preserved.

Ask “Click Next on Android” or “Which buttons are available on Windows?” The adapter uses the foreground window on a uniquely identified device. Ambiguous names require clarification. Review or revoke access on the target under Agent. The manual controls work without an assistant.

[uv](https://docs.astral.sh/uv/) runs the bundled adapter with its lock file and the official Python SDK. Short references and incremental results keep tool responses small. The adapter returns accessible control labels without streaming screenshots. Check how your client handles that text before use.

## Limitations

ScreenWeave shares keyboard and mouse input. The target screen must be visible to you. Windows can request a local reconnect to a sleeping Android device. Some devices freeze the app until you press the power button. Protected system surfaces may reject input. macOS updates require a persistent signing identity. The Windows binaries are unsigned, and the Android package uses a development certificate.

No open-source license has been selected for the project. [Third-party components](docs/NOTICES.md) retain their respective licenses.
