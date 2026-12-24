# 屏间 · ScreenWeave

**一套键鼠，掌控桌上所有屏幕：Windows、macOS 和 Android。**

把桌上的电脑、Mac 和安卓平板连成一个整体。按屏幕的实际摆放位置排好每一块显示器，鼠标从相邻边缘轻轻一滑，键盘随之切换，剪贴板一起带过去，右键还能把文件或整个文件夹直接发到旁边那台设备。

所有连接都在局域网内由设备之间直接完成，全程加密。**无需注册账号，不经过云端，Android 免 Root，基于 Apache-2.0 免费开源。**

<p align="center">
  <a href="https://github.com/basketkun/ScreenWeave/releases/tag/v0.3.5-preview"><img alt="版本：v0.3.5-preview" src="https://img.shields.io/badge/release-v0.3.5--preview-2ea44f"></a>
  <a href="LICENSE"><img alt="许可证：Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-blue"></a>
  <img alt="平台：Windows、macOS、Android" src="https://img.shields.io/badge/platforms-Windows%20%C2%B7%20macOS%20%C2%B7%20Android-informational">
  <img alt="核心：Rust" src="https://img.shields.io/badge/core-Rust-dea584">
</p>

<p align="center">
  <b><a href="https://github.com/basketkun/ScreenWeave/releases/tag/v0.3.5-preview">⬇ 下载 0.3.5 预览版</a></b> ·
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

> **当前状态：0.3.5 预览版。** Windows 和 Android 安装包未做正式签名（Android 使用开发证书），macOS 在本预览中以源码形式提供。欢迎反馈问题。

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
- **Android 免 Root。** 安卓端使用系统无障碍服务和指针捕获，文字输入使用 Android 13 的输入连接。无需 Root，也不安装额外输入法。
- **剪贴板共享。** 首次长期配对后默认共享文字和图片，可关闭。剪贴板文件同步需单独授权。
- **发送文件和文件夹。** 在资源管理器或访达中右键文件或整个文件夹，发送到已配对设备。默认由接收方逐次确认，也可开启自动接收。保留子目录和空文件夹，发送端保留原件，重名另存。
- **加密的局域网连接。** 通过一次性四位码配对，使用 QUIC 双向 TLS 1.3 通信。未配对设备不能发送操作。
- **没有路由器也能用。** 可使用安卓本地热点，部分设备支持蓝牙直连。临时配对在断开或满两小时后解除。
- **碰边唤醒。** 移向息屏的 Mac 或 Android 设备时可以请求点亮屏幕。安全锁屏仍需本人解锁。
- **面向 AI 助手的本机 MCP 接口。** 让已接入的助手点击配对设备上的按钮。只读取可访问控件的名称，不传输截图，可逐台撤权。
- **紧急收回。** 按 **Ctrl + Alt + Esc**（Windows）或 **Control + Option + Esc**（macOS）立即收回控制。

## 平台支持

| 平台 | 要求 | 说明 |
| --- | --- | --- |
| Windows | Windows x64，[.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0) | 安装版或便携 ZIP。未做 Authenticode 签名。 |
| macOS | macOS 14 及以上，Apple Silicon | 本预览提供源码构建。接收键鼠需辅助功能权限；Mac 作为键鼠来源时需输入监控权限。 |
| Android | Android 9 及以上，ARM64 | 开启屏间无障碍服务。文字输入需要 Android 13 及以上以及兼容的输入框。 |

## 快速上手

1. **安装**　在每台设备上安装屏间（macOS 见[构建指南](docs/BUILD.md)）。
2. **配对**　设备接入同一个可信网络，两端打开“添加设备”。在有键鼠的电脑上选择另一端，输入对方显示的四位码。
3. **排列**　进入屏幕排列，拖动屏幕让相邻边缘贴齐。仅角点相接时无法穿屏。
4. **移入**　完成系统授权后，从相接的边缘移入另一台设备。

## 使用边界

- 屏间共享键鼠，不传输画面。需要能直接看到目标屏幕。
- 仅限局域网（私有、链路本地和回环 IPv4），不提供公网转发。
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
