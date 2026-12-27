# 屏间 · ScreenWeave

**一套键鼠，掌控桌上所有屏幕：Windows、macOS 和 Android。**

把桌上的电脑、Mac 和安卓平板连成一个整体。按屏幕的实际摆放位置排好每一块显示器，鼠标从相邻边缘轻轻一滑，键盘随之切换，剪贴板一起带过去，右键还能把文件或整个文件夹直接发到旁边那台设备。

键鼠、剪贴板和文件在局域网内直接加密传输。**无需注册账号，不经过云端，Android 免 Root，基于 Apache-2.0 免费开源。**

<p align="center">
  <a href="https://github.com/basketkun/ScreenWeave/releases/tag/v0.3.5-preview.12"><img alt="版本：v0.3.5-preview.12" src="https://img.shields.io/badge/release-v0.3.5--preview.12-2ea44f"></a>
  <a href="LICENSE"><img alt="许可证：Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-blue"></a>
  <img alt="平台：Windows、macOS、Android" src="https://img.shields.io/badge/platforms-Windows%20%C2%B7%20macOS%20%C2%B7%20Android-informational">
  <img alt="核心：Rust" src="https://img.shields.io/badge/core-Rust-dea584">
</p>

<p align="center">
  <b><a href="https://github.com/basketkun/ScreenWeave/releases/tag/v0.3.5-preview.12">⬇ 下载 0.3.5 预览版 12</a></b> ·
  <a href="README.md">English</a> ·
  <a href="#为什么选择屏间">为什么选择屏间</a> ·
  <a href="#功能">功能</a> ·
  <a href="#快速上手">快速上手</a> ·
  <a href="docs/BUILD.md">从源码构建</a> ·
  <a href="CHANGELOG.md">更新记录</a> ·
  <a href="SECURITY.md">安全与隐私</a> ·
  <a href="LICENSE">许可证</a>
</p>

![屏间的屏幕排列：两块 Windows 屏幕分居 Mac 左右，Android 平板位于上方](docs/previews/desktop.png)

> **0.3.5 预览版 12**　在 Windows 0.3.5.34 的「键盘和鼠标」中启用「锁屏和开机登录界面」后，可用长期配对的 Mac（构建 41）操作 Windows 锁屏。登录凭据仍由 Windows 验证。冷启动后的首次登录尚待实机验证。

| 首次下载 | 官方 | 加速一 | 加速二 |
| --- | --- | --- | --- |
| Android 电视 · 7+ | [GitHub](https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Android-TV.apk) | [gh-proxy.com](https://gh-proxy.com/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Android-TV.apk) | [ghproxy.net](https://ghproxy.net/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Android-TV.apk) |
| 安卓手机和平板 · 9+ | [GitHub](https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Android-arm64.apk) | [gh-proxy.com](https://gh-proxy.com/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Android-arm64.apk) | [ghproxy.net](https://ghproxy.net/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Android-arm64.apk) |
| Windows 安装版 | [GitHub](https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Setup.exe) | [gh-proxy.com](https://gh-proxy.com/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Setup.exe) | [ghproxy.net](https://ghproxy.net/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Setup.exe) |
| Windows 便携版 | [GitHub](https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Windows-x64.zip) | [gh-proxy.com](https://gh-proxy.com/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Windows-x64.zip) | [ghproxy.net](https://ghproxy.net/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Windows-x64.zip) |
| macOS 源码 | [GitHub](https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Source.zip) | [gh-proxy.com](https://gh-proxy.com/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Source.zip) | [ghproxy.net](https://ghproxy.net/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/ScreenWeave-Source.zip) |

旧版请先手动升级一次。以后打开「设备与权限 → 软件更新」，电视在首页选「软件更新」。默认从 GitHub 检查，有新版才提示，点击后才下载。可在更新设置中开启「国内加速」。

两个加速站均为第三方，访问情况随网络变化。应用内会校验签名和文件。首次从浏览器下载请用[官方校验表](https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.12/SHA256SUMS.txt)核对 SHA-256。

## 为什么选择屏间

| | |
| --- | --- |
| 📱 **Android 免 Root** | 让安卓手机或平板像电脑旁边的又一块屏幕一样使用。屏间借助系统无障碍服务和指针捕获实现，无需 Root，也不用安装额外输入法。 |
| 🖥️ **按显示器排列，而不是按电脑** | 每块显示器都可以单独摆放，即使两块显示器属于同一台电脑。如果桌上的 Mac 正好夹在 Windows 电脑的两块屏幕之间，就照原样摆。可保存多套排列方案并随时切换。 |
| 🖱️➡️📁 **右键发送文件和文件夹** | 在资源管理器或访达中选中文件或整个文件夹，右键即可发送到已配对设备。保留子目录和空文件夹，原件留在原地。 |
| 📋 **剪贴板随身切换** | 在一台设备上复制文字或图片，到另一台设备上直接粘贴。首次长期配对后默认开启，也可随时关闭。 |
| 🔐 **隐私优先** | 通过一次性四位码配对，使用 QUIC 双向 TLS 1.3 通信。数据不离开局域网，也不需要任何账号。 |
| 🤖 **为 AI 助手做好准备** | 本机 MCP 接口让已接入的助手点击配对设备上带名称的控件，并可逐台撤销授权。 |

## 功能

- **三平台键鼠共享。** 用一套实体键鼠控制 Windows、macOS 和 Android 设备，键盘跟随鼠标切换。
- **按显示器独立排列。** 每块显示器单独摆放，即使两块显示器属于同一台电脑。例如可以把 Mac 放在同一台 Windows 电脑的两块屏幕之间。每个键鼠来源可保存多套排列方案。
- **Android 免 Root。** 鼠标移到安卓后，点选文本框就能用电脑键盘打字。兼容模式自动生效，无需安装额外输入法。
- **剪贴板共享。** 首次长期配对后默认共享文字和图片，可关闭。剪贴板文件同步需单独授权。
- **发送文件和文件夹。** 在资源管理器或访达中右键文件或整个文件夹，发送到已配对设备。默认由接收方逐次确认，也可开启自动接收。保留子目录和空文件夹，发送端保留原件，重名另存。
- **加密的局域网连接。** 通过一次性四位码配对，使用 QUIC 双向 TLS 1.3 通信。未配对设备不能发送操作。
- **没有路由器也能用。** 可使用安卓本地热点，部分设备支持蓝牙直连。临时配对在断开或满两小时后解除。
- **碰边唤醒。** 移向息屏的 Mac 或 Android 设备时可以请求点亮屏幕。安全锁屏仍需本人解锁。
- **Windows 登录界面键鼠。** 在 Windows 本机一次性确认后，长期配对的 Mac 可以直接操作 Windows 锁屏 PIN 和开机首次登录界面，沿用原来的局域网配对，不用另装软件。密码仍由 Windows 验证，登录期间暂停剪贴板、文件和 Agent。
- **面向 AI 助手的本机 MCP 接口。** 让已接入的助手点击配对设备上的按钮。只读取可访问控件的名称，不传输截图，可逐台撤权。
- **紧急收回。** 按 **Ctrl + Alt + Esc**（Windows）或 **Control + Option + Esc**（macOS）立即收回控制。

## 平台支持

| 平台 | 要求 | 说明 |
| --- | --- | --- |
| Windows | Windows x64 | 安装时可勾选开机自启。便携 ZIP 请完整解压，在「键盘与鼠标」里开启。无需另外下载 .NET。未做 Authenticode 签名。 |
| macOS | macOS 14 及以上，Apple Silicon | 本预览提供源码构建。接收键鼠需辅助功能权限；Mac 作为键鼠来源时需输入监控权限。 |
| Android | Android 9 及以上，ARM64 | 开启屏间无障碍服务。支持可编辑的普通文本框。受保护的字段和部分自绘控件可能不接受输入。 |
| Android TV | Android 7 及以上，32 位或 64 位 ARM | 只需一个电视 APK，用遥控器完成设置。在电脑端输入电视上的四位码。 |

## 快速上手

1. **安装**　在每台设备上安装屏间（macOS 见[构建指南](docs/BUILD.md)）。
2. **配对**　连到同一个可信网络。安卓首次打开点「去开启无障碍」，开启「屏间 · 共享键鼠」后返回。在电脑上打开「添加设备」，选中对方并输入它显示的四位码。两台电脑配对时，双方都打开「添加设备」。
3. **排列**　进入屏幕排列，拖动屏幕让相邻边缘贴齐。仅角点相接时无法穿屏。
4. **移入**　完成系统授权后，从相接的边缘移入另一台设备。

## 使用边界

- 屏间只共享键鼠和数据，使用时需要能看到目标屏幕。
- 设备共享限局域网（私有、链路本地和回环 IPv4）。可关闭自动检查更新，离线仍能穿屏。
- 部分安卓设备的省电策略可能冻结应用或网络，此时可能需要按电源键。
- 系统安全界面和某些应用可能拒绝注入的输入。
- 文件传输只在屏间设备之间进行，不能与独立的 LocalSend 客户端互传。

## 目录结构

| 目录 | 内容 |
| --- | --- |
| `core/` | Rust 共享核心：配对、屏幕几何、输入路由、剪贴板和文件传输 |
| `Windows/` · `macOS/` · `Android/` | 各平台应用（C#/.NET、Swift/AppKit、Kotlin） |
| `agent/` | 面向 AI 助手的本机 MCP 适配器 |
| `tests/` · `scripts/` | 跨平台测试、构建与打包脚本 |

## 致谢

屏间借鉴了开源社区的思路和代码：

- **[LocalSend](https://github.com/localsend/localsend)**（Apache-2.0）：`core/src/transfer/localsend/` 中的文件模型、分块流式读写和跨平台文件名规则复用并改编自 LocalSend，部分 Android 文件访问代码改编自 LocalSend Android。LocalSend 许可证保存在 [`core/src/transfer/localsend/LICENSE`](core/src/transfer/localsend/LICENSE)。屏间使用自己的配对连接，与 LocalSend 客户端不互通。
- **[Input Leap](https://github.com/input-leap/input-leap)**（GPL-2.0）：参考其 macOS 键鼠切换、光标显隐和事件处理、按键释放顺序、Windows 输入监听恢复，以及边缘停留、热角等切屏选项。
- **[Deskflow](https://github.com/deskflow/deskflow)**：参考其按住鼠标键时的切屏检查、macOS 权限处理和 macOS 事件编号。
- **[Synergy](https://symless.com/synergy)**：参考其光标锁定操作。
- **[Lan Mouse](https://github.com/feschber/lan-mouse)**、**[TwinDesk](https://github.com/InukaAsith/TwinDesk)**、**[KDE Connect](https://github.com/KDE/kdeconnect-android)**、**Mouser**、**Solaar** 和 **logiops**：参考其边缘处理、多屏拓扑、后台服务和罗技鼠标输入。

详细参考列表见 [docs/BUILD.md](docs/BUILD.md)，第三方组件与许可证见 [docs/NOTICES.md](docs/NOTICES.md)。

## 参与贡献

欢迎提交问题和 Pull Request，见 [CONTRIBUTING.md](CONTRIBUTING.md)。请勿在公开 Issue 中发布真实设备名、用户名、IP 地址或配对资料。安全问题请按 [SECURITY.md](SECURITY.md) 报告。

## 许可证

屏间基于 [Apache License 2.0](LICENSE) 开源。第三方组件沿用各自的许可证，见 [docs/NOTICES.md](docs/NOTICES.md) 和 [docs/THIRD-PARTY-LICENSES.txt](docs/THIRD-PARTY-LICENSES.txt)。
