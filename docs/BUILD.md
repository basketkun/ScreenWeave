# 实现与构建

改动上手步骤、权限或故障恢复时，先核对[交互设计与验收](交互设计.md)。[回归记录](QA.md)区分隔离测试、模拟器与实际设备。

## 参考项目与取舍

- [Input Leap 3.0.3 的 macOS 实现](https://github.com/input-leap/input-leap/blob/aac3e88/src/lib/platform/OSXScreen.mm) 提供键鼠切换、光标显隐、点击计数和监听恢复的参考。屏间用公开的 Core Graphics 接口平衡本进程的光标显隐，并在成功切换时恢复鼠标与光标的关联。
- 对照 [Input Leap 的接收端事件处理](https://github.com/input-leap/input-leap/blob/aac3e88/src/lib/platform/OSXScreen.mm#L1815-L1845) 分离捕获和接收。Mac 仅接收时没有鼠标过滤器。观察本机点击只用 AppKit 的事件副本，紧急暂停使用独立快捷键。权限变化和 macOS 27 事件编号分别参考 Deskflow 的 [权限撤销处理](https://github.com/deskflow/deskflow/pull/9579) 和 [鼠标按下与拖动配对](https://github.com/deskflow/deskflow/pull/9991)。
- [Deskflow 的 macOS 指针处理](https://github.com/deskflow/deskflow/blob/master/src/lib/platform/OSXScreen.mm) 提供了后台隐藏指针的参考。屏间动态检测当前进程的 WindowServer 属性支持，只配对自身成功的隐藏与恢复操作，始终保留本机指针关联。窗口与指针相对移动走原有输入通道。
- [Solaar 的 HID++ 控制项](https://github.com/pwr-Solaar/Solaar/blob/master/lib/logitech_receiver/hidpp20.py) 说明了临时转发与原始位移报告。Mac 客户端只匹配蓝牙直连的 MX Master 3S，先读取拇指托配置，保留已有映射，退出时关闭本次启用的临时报告。
- 对照 [Deskflow 的切屏检查](https://github.com/deskflow/deskflow/blob/addae3148a612d1dd2c0fb294e99f7c499ddbba0/src/lib/server/Server.cpp#L342-L460)，共享核心在任一鼠标键按下时阻止跨设备，不再探测文件拖动。Mac、Windows 和 Android 的原生事件循环分别确认接管。接收端等待本机确认 450 毫秒，来源等待远端确认 650 毫秒。控制期间检查界面响应，1.5 秒无应答后撤回输入。超时按周期检查，不限制用户正常长按时长。
- [Lan Mouse 的捕获接口](https://github.com/feschber/lan-mouse/blob/4819d8796f7b7b7dcb92dc9085c32e0d867bf7bb/input-capture/src/lib.rs#L52-L65) 可按方向建立边缘。屏间要在同一台设备的两块显示器之间插入其他机器，还要按屏幕标识和相交区间计算入口，因此使用独立的原生适配与几何计算。
- [TwinDesk 多屏说明](https://github.com/InukaAsith/TwinDesk/blob/100434394f6740c200fc1f88b385e0f10cad5e7e/docs/mesh.md) 用于评估设备拓扑和同机通行。
- 文件选择参考 [LocalSend 的目录遍历](https://github.com/localsend/localsend/blob/c9c3e3fc01fbf96a835838b067a30f51787344bc/app/lib/provider/selection/selected_sending_files_provider.dart#L149-L193)，交互沿用[预告、接收和取消流程](https://github.com/localsend/protocol)。直接复用和改编的模块见[第三方声明](NOTICES.md#localsend)。屏间仅在自己的已配对连接上交换请求和数据，与 LocalSend 客户端不直接互通。

- [KDE Connect Android](https://github.com/KDE/kdeconnect-android/blob/master/src/main/java/org/kde/kdeconnect/BackgroundService.kt) 与 [LocalSend Android 前台服务](https://github.com/localsend/localsend/blob/main/packages/localsend_isolates/lib/util/foreground_service.dart) 用于对照前台服务与后台连接的生命周期。系统电源策略仍可能中断网络。
- [Mouser 的 Windows 鼠标处理](https://github.com/TomBadash/Mouser/blob/7bd6737d8/core/mouse_hook_windows.py#L456-L477) 是异步合并滚动量的参考。屏间独立实现，在读取线程丢弃本机不需要的镜像报告，只合并同向且尚未处理的增量。换向、按键和控制权切换会断开合并。
- [罗技 HID++ 文档](https://github.com/Logitech/cpg-docs/blob/master/hidpp20/README.rst)、[Solaar](https://github.com/pwr-Solaar/Solaar/blob/master/lib/logitech_receiver/hidpp20.py) 和 [logiops 配置说明](https://github.com/PixlOne/logiops/wiki/Configuration) 用于核对支持的报告、滚轮和手势。屏间独立解析鼠标事件。安装包不包含它们的程序和驱动。

- 边缘停留和热角沿用 [Input Leap 的切屏选项](https://github.com/input-leap/input-leap/blob/master/src/gui/src/ServerConfig.cpp)，光标锁定参考 [Synergy 的 Scroll Lock 操作](https://support.symless.com/hc/en-us/articles/35717910345233-Locking-and-unlocking-the-cursor-in-Synergy)。沿用屏间三端共同的边缘交点、焦点确认、超时释放与紧急暂停路径。同设备的多块显示器之间不会附加延迟。Mac 没有 Scroll Lock 的键盘可使用菜单栏。
- 控件查询参考 [agent-browser 的短引用](https://github.com/vercel-labs/agent-browser/blob/main/skill-data/core/references/snapshot-refs.md) 和 [OpenClaw 的浏览器操作](https://docs.openclaw.ai/cli/browser)。入口直接使用 [官方 MCP Python SDK](https://github.com/modelcontextprotocol/python-sdk) 处理协议初始化、工具清单和标准输入输出传输。短编号只存在于当前进程，控件查找每次都向目标重新请求。适配器按同一屏幕和查询生成差量，点击时目标端重新核对窗口与原生控件。安装 uv 后使用 `python3 tests/agent_mcp.py` 运行隔离测试，测试器按发布锁文件启动适配器。三端直接使用系统原生辅助功能接口，无需安装浏览器扩展。

## 模块与边界

Rust 核心在 `core/src`。桌面与 Android 共用显示器几何、角色、心跳、剪贴板策略和文件传输。Quinn + rustls 建立双向 TLS 1.3 连接。首次连接由两端通过一次性四位码或人工比对会话数字相互确认，长期配对保存证书指纹。四位码使用 [RustCrypto SPAKE2](https://docs.rs/spake2/0.4.0/spake2/) 交换，并将确认消息绑定到本次连接和配对方向。配对码不会写入配置或发现广播。关闭配对窗口、锁屏或进入睡眠后取消未完成的新配对。未配对的设备不能发送操作。桌面配置和密钥由各端持有。局域网发现只提供候选地址，不能代替信任。当前仅限私有、链路本地和回环 IPv4，未实现跨互联网代理、扫码或公网转发。

每块屏幕使用设备 ID 与系统标识组成的键。Windows 调用 QueryDisplayConfig、GetMonitorInfo 和 DPI API，macOS 结合 Core Graphics 和 NSScreen，Android 注册 DisplayManager 的变化通知。[Windows 显示路径](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-querydisplayconfig)和 [Android 外接显示器](https://developer.android.com/develop/ui/compose/layouts/adaptive/support-connected-displays)在系统与设备之间存在差异。同型号无法确定时提示核对编号。Windows 在显示路径可用时，使用 [SetupAPI 读取显示器设备信息](https://learn.microsoft.com/en-us/windows/win32/api/setupapi/nf-setupapi-setupdiopendevregkey)，优先使用校验通过且可区分的 EDID 序列号生成标识。缺失时退回连接路径，原始序列号不进入网络消息。Mac 优先使用系统 UUID，遇到重复时另加当前屏幕编号。安卓将 [产品信息](https://developer.android.com/reference/android/view/Display#getDeviceProductInfo()) 或名称与支持的分辨率结合，同一组里重名的面板另以运行时编号区分。换接口、驱动或接入同型号设备后，仍应核对实际位置。Android 16 的 36.1 版接口起，在系统提供有效[显示拓扑](https://developer.android.com/reference/android/hardware/display/DisplayManager#getDisplayTopology())时，按鼠标可达性区分可操作的屏幕，并按拓扑与像素密度定位。较旧系统及厂商未返回有效拓扑时，外接屏先按独立屏幕排列，可以在安卓本机的共享设置中修正扩展或镜像状态。

主设备发出带版本的布局。从端也要独立确认主设备在线。来源与接收端必须互相信任。指针按相交边第一次碰撞处理，单次大位移不跳过中间设备。按键和鼠标点击走有序流。滚动、侧键、失焦释放和紧急暂停由原生层处理。安卓使用[指针捕获](https://developer.android.com/develop/ui/views/touch-and-input/gestures/movement#pointer-capture)、无障碍手势和 [Android 13 输入连接](https://developer.android.com/reference/android/accessibilityservice/InputMethod.AccessibilityInputConnection)。输入连接优先通过 `commitText` 提交字符，导航键和组合键保留按键事件。缺少输入连接时，可用 [ACTION_SET_TEXT](https://developer.android.com/reference/android/view/accessibility/AccessibilityNodeInfo#ACTION_SET_TEXT) 在本机更新当前普通编辑框。该兼容路径只在目标屏幕上依据实时光标位置编辑，需要读取该输入框的现有文本，最长 16,384 个 UTF-16 单元。原文本不会被缓存、写入日志、复制到剪贴板或发回来源电脑。锁屏、密码和敏感字段禁止使用此路径。不依赖 Root，不安装另一套系统输入法。

## 连接与控制

- `profiles.rs` 把方案按键鼠来源分组，每组保存一个当前选择。旧位置迁移到默认排列，切换来源前保存当前方案。切换主设备时在已确认的交接中传递方案，临时配对不接受方案库。
- `guest.rs` 为临时连接设置两小时上限，断开时撤销。写入配置前移除临时设备及关联的位置。已存在的长期配对不因“仅本次配对”降级。
- `bluetooth.rs` 将原有 QUIC 数据包通过带长度的帧交给系统 RFCOMM 通道。Mac 使用 IOBluetooth，Windows 使用 [Winsock RFCOMM](https://learn.microsoft.com/en-us/windows/win32/bluetooth/bluetooth-and-socket)，Android 使用 BluetoothSocket。仅本机进程通过一次性票据接入桥接端口。系统蓝牙配对与屏间配对分别验证。Android 本机热点和普通网络使用同一局域网协议。
- `assistant.rs` 让目标端保留本机控件引用，只返回筛选后可点击的短名称与编号。下一次请求会重新解析目标窗口和控件，其中按编号点击还要匹配上次查询、目标屏幕和有效期。Mac 使用 AXPress，Windows 使用 UI Automation，Android 使用 AccessibilityNodeInfo。桌面端本机接口默认开启，仅监听回环地址。关闭后不再接受请求，客户端从本机当前会话读取连接信息。查询结果仅在客户端内存中计算差量，详见[使用指南](使用指南.md)。

## Windows 的输入权限和桌面切换

[Windows 的输入完整性限制](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput)可能使普通应用无法操作管理员窗口。接收端严格核对首次落点，长会话定期复查。首次无法落点、持续无法移动或键鼠组件断开时收回当前设备的输入，短暂阻止同一次推边造成的连续重试。保留其他设备、配对和传输。恢复后不重放旧输入。

窗口切换时 [GetForegroundWindow](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getforegroundwindow) 可能短暂返回空值，[GetGUIThreadInfo](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getguithreadinfo) 也可能返回无效窗口句柄。已接管后分别处理目标变化、回执迟到、输入被拒和连接中断。前三种情况不因单次失败就交回指针。无法完成的按键和滚轮操作按顺序释放，不转投新窗口。拖动期间短暂丢失前台时只跳过无法确认的移动，继续检查桌面和窗口所有者。

一次移动未能确认后，按实际移动复查，间隔至少 40 毫秒。连续至少 3 次失败且历时至少 180 毫秒才判定为持续受阻。成功后清零，间隔超过 300 毫秒的错误分别计数。等待确认期间，管理员键鼠组件只在实际指针到达请求位置后接收新的点击和滚动。静止不触发重试。检查不会给正常移动添加等待。

[Mouse Without Borders](https://learn.microsoft.com/en-us/windows/powertoys/mouse-without-borders)提供系统服务模式。[PowerToys 的启动代码](https://github.com/microsoft/PowerToys/blob/main/src/runner/auto_start_helper.cpp)演示了按账户登记任务。屏间采用 Windows 的[交互账户安全上下文](https://learn.microsoft.com/en-us/windows/win32/taskschd/security-contexts-for-running-tasks)，只在当前用户明确选择持续允许后登记固定动作。任务没有触发器。组件由桌面程序按需请求，在当前登录会话内运行，退出即停。它不接收命令行路径或自定义命令，不保存密码，也不安装系统服务；登录界面键鼠是另一项需要单独确认的可选本地服务，见下。见[安全边界](../SECURITY.md)。

Windows 构建使用 SDK 的 C# 编译任务和系统自带的 .NET Framework 4.8 编译小型键鼠组件。组件嵌入主程序和卸载器，只在本机确认后写入受保护的 Program Files 目录。任务仅为当前账户授予读取和运行权限。未签名预览版校验绑定的路径、主程序、原生库与键鼠组件。若程序已改变，只提示在本机重新确认。普通启动、重连和恢复不会发起 UAC。

临时和持续授权共用相同的接收器。输入线程保留一个写入中的数据包和最多一个待释放指令。短暂阻塞只终止当前穿屏，不覆盖缓冲区，不重放超时点击。迟到的确认只能完成原来的请求。若连接长期失去响应，已持续允许的会话会有限次重试。桌面切换通知及每次派发检查当前用户的 Default 桌面。系统确认框、登录桌面和其他用户的窗口不在授权范围内。

### Windows 登录界面键鼠（可选本地服务）

Windows 0.3.5.34 和 Mac 构建 41 起，屏间内置可选的登录界面键鼠。它不由管理员窗口授权自动扩展，必须由用户在 Windows 桌面程序的「键盘与鼠标 → 锁屏和开机登录界面」点击启用并确认一次 UAC。

- `scripts/build-Windows.ps1` 用系统自带的 .NET Framework 4.x `csc.exe` 把 `Windows/Installer/Login*.cs` 编译成 `ScreenWeave.Login.exe`，嵌入桌面程序和卸载器；桌面主程序仍按原来的单文件方式发布，便携包仍是六个文件。`screenweave.dll` 来自同一源码树，安装时从当前桌面程序目录复制并校验导出表及登录 op 标记。
- 提升的 `--install <desktopPid> <identityFile>` 校验发起桌面路径与用户 SID，把程序放到 `Program Files\ScreenWeave.Login\<Sid>\`，把配置/身份副本放到 `ProgramData\ScreenWeave\Login\<Sid>\`，登记自动启动的 `LocalSystem` 服务 `ScreenWeave.Login.<Sid 哈希前 12 位>`。目录采用受保护的 ACL；中文或空格路径只通过规范化的固定目录拼接。`--remove`、`--check` 和卸载器走同一套清理规则；卸载时若服务存在会先请求一次提升确认。
- 服务每 500 ms 检查活动控制台会话。会话存在 `explorer.exe`（已登录，锁屏时仍保留）时，用该会话 `winlogon.exe` 的令牌创建 session 1 的 `--host --agent` 助手；无已登录用户（开机登录/注销后）时创建 `--host --console` 助手。助手只在受保护的安装目录运行，服务通过 Job 对象跟踪，停止/切换时先发 `Global\ScreenWeave.Login.Stop.<Sid>` 让注入线程释放仍按下的键鼠，再有界终止。启动 `--console` 前服务会把用户 `%LOCALAPPDATA%\ScreenWeave\desk-v1.json` 校验并原子复制为受保护 profile；用户写有 `%LOCALAPPDATA%\ScreenWeave\login-input.off` 时两种模式都不启动。
- 已登录锁屏：桌面核心继续持有原来的 QUIC 连接，本地注入层维护 `ScreenWeave.LoginInput.v1.<Sid>` 管道客户端。核心在锁屏时进入 `windows_login` 接收态，`Info.login_input` 只对当前布局来源、长期配对、非蓝牙的 macOS 设备开放；`login_session` 令牌在每次锁定时生成。桌面原生事件（`native_enter/native_poll/motion/input/release`）带 `login=true` 经本机管道交给助手，助手再用 `SendInput`（含登录桌面的 `mouse_event`/`keybd_event`/`SetCursorPos` 兼容回退）注入当前输入桌面。
- 开机登录界面：`--host --console` 自己加载同一份身份、配对与布局，打开 `login_host: true` 的 Rust 核心（不开启本机 Agent 端口），按 PMv2 DPI 枚举与桌面一致的显示器，设置 `windows_login`/`windows_login_ready` 后以 `windows_session locked=true` 进入登录接收。没有登录后的桌面进程时，这是局域网上的同一个 Windows 设备身份；用户登录后服务切换到 `--agent`，桌面程序的 Rust 核心在端口释放期间短暂重试绑定。
- 登录输入仅接受布局来源的手动移动、按键、鼠标按键和滚轮；剪贴板、文件、Agent、配对和临时设备全部保持不可用。Windows 仍验证 PIN/密码；服务不读取或记录输入内容，`service.log` 只写进程号、模式和状态。解锁、停用、移除服务、临时设备或非来源设备都会撤销登录输入令牌。`LoginProxy` 在每次 `native_enter` 读回落点，任一管道请求失败会撤回当前路由并释放按住的键鼠。
- 相关验证：`cargo test --locked` 覆盖核心登录状态机、来源/令牌/撤销/解锁与权限隔离；`tests/activation_win.py` 覆盖管道协议、输入路由与失败语义；`ScreenWeave.Login.exe --check-host` 覆盖 JSON/键位/滚轮映射、显示器枚举、管道 ACL 与纯函数自检。真实登录界面的最终验收仍需在目标实体屏观察，不能用模拟器或仅进程在线替代。

[Input Leap](https://github.com/input-leap/input-leap/blob/master/src/lib/platform/MSWindowsDesks.cpp#L251-L339) 和 [Deskflow](https://github.com/deskflow/deskflow/blob/master/src/lib/platform/MSWindowsDesks.cpp#L298-L357) 均将鼠标与键盘操作交给当前桌面的固定线程处理。屏间在进入时选定一个发送端，直到释放为止。已授权的长期配对电脑通过同一条有序连接操作同账户的普通与管理员窗口。普通移动连续发送，关键落点、点击、按键及滚轮等待本机处理结果，避免每次移动都阻塞输入线程。写入管道、Windows 接收输入、应用执行操作是三个不同的验证点。

键盘跟随前台。点击和滚动依据 [WindowFromPoint](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-windowfrompoint) 判断，拖动时用 [GUITHREADINFO](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-guithreadinfo) 判断鼠标捕获和窗口移动。发送端以最新请求坐标解析目标，接收端复查实际指针、前台和进程所有者。根据 [WM_MOUSEWHEEL](https://learn.microsoft.com/en-us/windows/win32/inputdev/wm-mousewheel) 约定，为需要整格滚动的宿主累积增量，换应用和断开时清空余量。

本地试用版可向 `scripts/update-windows-local.ps1` 额外传入 `-NextLaunch`。它会验证程序和已有快捷方式，将桌面入口和已启用的登录入口移到新版，保留当前进程。没有登录快捷方式时不会新增，也不会变更任务管理器中的禁用状态。用户主动打开桌面入口才会出现换版选择。

跨屏后仅对浅落点保留短暂的方向判断。沿新方向持续移动可立即返回。点击、按键、滚动和本机显示器内部切换会结束本次判断。Mac 回位后还会核对绝对坐标与鼠标实际位移，避免旧坐标重新触发边缘。

## 输入、唤醒和退出

- 参照 Input Leap 的[按键释放顺序](https://github.com/input-leap/input-leap/blob/master/src/lib/server/Server.cpp#L1628-L1647)和[独立鼠标按键事件](https://github.com/input-leap/input-leap/blob/master/src/lib/platform/OSXScreen.mm#L476-L541)，单击不额外合成同坐标的移动。屏间的按钮消息仍携带绝对坐标，以便在移动包丢失时校准。随后的移动携带最近按键序号，用于处理跨通道乱序。

- Windows 参照 [Input Leap](https://github.com/input-leap/input-leap/blob/master/src/lib/platform/MSWindowsScreen.cpp#L210-L221) 和 [Deskflow](https://github.com/deskflow/deskflow/blob/addae3148a612d1dd2c0fb294e99f7c499ddbba0/src/lib/platform/MSWindowsScreen.cpp#L183-L195) 随桌面状态恢复监听。原始输入仍活跃、低级监听持续沉默时才安排修复。前台变化允许再次检测，排队期间恢复则取消。修复后只收到 1 至 7 次回调又中断时，静默期过后也能重新检测。同一段持续只有原始输入的报告不会引起反复重装。
- 本机鼠标按下后丢失松开时，仅对本机监听实际见过的按键，在前台和桌面状态可读时用 [GetAsyncKeyState](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getasynckeystate) 高位做两次间隔采样。都已松开时清理本地记录，真实按住没有固定超时。不能把这个判断用于模拟远端点击。

- macOS 的[安全输入](https://developer.apple.com/library/archive/technotes/tn2150/_index.html)与屏幕锁定分别处理。进入安全输入后，释放之前按住的键、撤销待写入的剪贴板内容并停止采集本机键盘。指定的 Windows 仍可发送手动按键，排除侧键合成的快捷操作和旧协议中来源不明的按键。已解锁会话仍可接收普通鼠标事件。系统监听超时后重新启用监听，保留接收端正在进行的鼠标拖动。
- Windows 在启动、设备变化或直连中断后重新发现鼠标。Bolt 和蓝牙鼠标恢复活动时再次检测，连续失败时延长重试间隔。停止共享时取消读取。兼容软件模拟的侧键需单独启用。

- macOS 把退出当前用户、整机睡眠、显示器熄灭和锁屏分开处理。默认锁定时停止输入。用户可在解锁状态为一台长期配对的 Windows 开启亮屏后的手动输入，要求该机正在提供键盘和鼠标。接收时再次检查当前控制台、已登录状态、可见锁屏和本次会话标识。接收可信来源的点亮请求使用 [IOPMAssertionDeclareUserActivity](https://developer.apple.com/documentation/iokit/1557127-iopmassertiondeclareuseractivity)。主机保持连接的选项只在活动会话中请求保持运行。解锁切换时清理旧事件。软件不存储密码，不处理 FileVault 或开机登录。
- 升级检查从独立的应用进程运行。用 Finder 打开候选版本时保留原版，或用 `open -n -g -W --stdout /tmp/screenweave-status.txt "/path/to/屏间.app" --args --permissions-status` 读取报告。检查路径先于钥匙串、网络和系统事件监听初始化。直接通过有权限的终端运行内部二进制可能继承终端的授权状态，不能用它判断 Finder 启动的结果。
- Windows 使用标准鼠标侧键和横轮事件，并在支持的 MX Master 3S 上读取 HID++ 报告。仅使用设备类别和厂商、产品标识保存设置。不会把硬件路径与序列号写入配置。软件没有写入设备持久设置。驱动是否已对特定按键启用报告，可能影响能接收的事件。
- Android 常规模式用无障碍服务处理连续手势。可选原生模式经 [Shizuku API](https://github.com/RikkaApps/Shizuku-API) 连接独立鼠标服务，只开放鼠标操作和释放接口。每次绑定核对尝试对象，释放旧回调，拒绝迟到连接。短时失败一轮最多重试三次，失败后进入冷却，前台恢复或后续符合条件的活动可以再次启动。重试期间走触控，已开始的触控拖动保持到松开。暂停和断开取消重试。系统仍可能限制管理器运行，参见 [Shizuku 使用指南](https://shizuku.rikka.app/zh-hans/guide/setup/)。
- 息屏期间禁止原生输入，保留已有的非守护服务绑定。原因在于 [Shizuku 创建用户服务时需要联系管理器](https://github.com/RikkaApps/Shizuku/blob/master/starter/src/main/java/moe/shizuku/starter/ServiceStarter.java#L82-L110)，而[三星可能限制后台应用](https://developer.samsung.com/mobile/app-management.html)。`PointerSession` 只为同一长期来源保留连接，休眠期间不创建工作进程。亮屏后允许短暂等待重连，超时、撤权、暂停和退出均清理。恢复输入时核对权限与 Binder 状态，不启动管理器窗口。
- Android 更新只恢复上一次实际运行的长期共享。使用系统发送的 `MY_PACKAGE_REPLACED`，保留主动退出，不启动前台页面。系统对后台启动仍有[前台服务限制](https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start)。
- Android 前台服务负责会话。息屏后停止低延迟 Wi-Fi 请求，根据用户的保持连接选项与会话状态管理限时唤醒锁。主动放弃连接、断线或暂停时释放。[Android 唤醒锁指引](https://developer.android.com/develop/background-work/background-tasks/awake/wakelock/best-practices)。可选蓝牙系统关联和悬浮控制都不能替代原有配对，也无法保证系统永远不冻结应用。
- 当长期配对的 Windows 或 Mac 作为当前键鼠来源，Android 在允许保持连接和碰边唤醒时，通过[系统 NSD](https://developer.android.com/develop/connectivity/wifi/use-nsd) 订阅本次息屏的临时标记。电脑断连后碰边，复用现有 mDNS 服务发布约 3 秒的通知。应用只以匹配的通知请求恢复已有连接，忽略公告里的地址，不从中执行任何操作。在 7 秒内重新验证配对身份、当前屏幕排列、息屏标记和碰边意图均有效后才能请求点亮。冻结期间系统是否投递回调取决于设备与网络，超时后给出电源键提示。
- 桌面端只在本机为已配对安卓平板保留本次息屏的公开发现标记和到期时间，最长 12 小时。重启时用原屏幕排列恢复位置，绝不还原输入、焦点、连接或唤醒请求。换来源、暂停、关闭鼠标共享、取消配对或收到平板亮屏状态时清除标记。待机重试间隔至少 60 秒，主动碰边、网络变化和对端发起连接可立即尝试。主机实际断开旧连接后才给本次请求一次重连机会，不能用连接释放后的旧编号判定是否重连。
- 运行时，局域网发现会在当前网络发布设备显示名、系统类别、服务端口和随机生成的设备身份标识。公开包只含合成场景，不包含已经配对的设备、用户输入、文件历史或个人鼠标方案。仅在可信局域网启用共享。

- Android 通过 [Activity.setTurnScreenOn](https://developer.android.com/reference/android/app/Activity#setTurnScreenOn(boolean)) 点亮屏幕。仅指定 Windows 可在亮屏锁定时手动移动指针和操作左键。使用公开的无障碍手势接口，每次派发检查系统锁屏、屏幕和会话状态，不调用原生鼠标服务，不自动提交验证。

## 工具链

验证环境为 Apple Silicon、Swift 命令行工具、Rust 1.100、LLVM-MinGW 的 gnullvm 目标、Android NDK r27d、JDK 21、Android SDK 37.1 和 build-tools 36.0.0。Android 采用 Gradle 9.9.1、AGP 9.5.1、Kotlin 2.4.21 和 Compose。Windows 编译使用 .NET 10 SDK、Windows SDK 元数据和 Windows 自带的 .NET Framework 4.x 编译器。面向用户的安装版及便携版内置 .NET 10 桌面运行时。Android 的开发签名由 Gradle 本地生成，换电脑构建时新签名不能覆盖已安装的旧签名。

在源码根目录构建。先准备目标平台所需编译器。Mac 脚本默认查找 `.build/toolchain/mingw/bin` 和 `.build/toolchain/android-ndk-r27d`。已有 MinGW 可放入 PATH，NDK 可用 `ANDROID_NDK_HOME` 指定。首次构建需联网获取 Cargo 和 Gradle 依赖。

```sh
rustup target add aarch64-apple-darwin x86_64-pc-windows-gnullvm aarch64-linux-android armv7-linux-androideabi
cargo test --locked
bash scripts/test-input-mac.sh
bash scripts/test-clipboard-mac.sh
python3 tests/update_mac.py
cargo clippy --locked --all-targets -- -D warnings
bash scripts/build-mac.sh --test-only
python3 tests/agent_mcp.py --selectors
python3 tests/agent_mcp.py
python3 tests/agent_codex.py
bash -c 'source scripts/env.sh && cargo build --release --locked --lib --target x86_64-pc-windows-gnullvm --target aarch64-linux-android --target armv7-linux-androideabi'
cp target/x86_64-pc-windows-gnullvm/release/screenweave.dll Windows/
mkdir -p Android/app/src/main/jniLibs/{arm64-v8a,armeabi-v7a} dist
cp target/aarch64-linux-android/release/libscreenweave.so Android/app/src/main/jniLibs/arm64-v8a/
cp target/armv7-linux-androideabi/release/libscreenweave.so Android/app/src/main/jniLibs/armeabi-v7a/
(cd Android && ./gradlew :app:testDebugUnitTest :app:lintRelease :app:assembleRelease)
cp Android/app/build/outputs/apk/release/app-release.apk dist/ScreenWeave-Android-arm64.apk
(cd Android && ./gradlew -PscreenweaveTV=true :app:testDebugUnitTest :app:lintRelease :app:assembleRelease)
cp Android/app/build/outputs/apk/release/app-release.apk dist/ScreenWeave-Android-TV.apk
```

Windows 发布脚本使用微软的[自包含单文件发布](https://learn.microsoft.com/dotnet/core/deploying/single-file/overview)，目标为 `win-x64`，启用压缩，保留 WPF 所需程序集。首次启动由 .NET 提取原生库。构建脚本以隔离环境运行自检，检查宿主使用内置解析器，并在安装包解压后重新验证。受管试用版继续验证原有六个程序文件，运行时许可随版本存放。更新运行时安全补丁时使用已修补的 .NET 10 SDK 重新发布。

把 Windows 目录和脚本按原相对路径放到 Windows 构建机，在 PowerShell 中运行 `./scripts/build-Windows.ps1`。安卓也可在 Windows 端运行 `./scripts/build-Android.ps1`。若有自己的 SSH 构建机，可选用 `SW_WINDOWS_HOST=<别名> scripts/remote-build.sh Windows` 和相应的 Android 命令。它们只上传相应的项目和原生库，在构建用户的临时目录打包。源码不含开发者的 SDK、证书、设备身份和 SSH 配置。

`scripts/generate_keys.py` 统一生成三套 HID 常量，`scripts/icon.sh` 在 Mac 上生成各端图标。应用入口分别为 `macOS/main.swift`、`Windows/Program.cs` 和 Android 的 `MainActivity.kt`。调试时先看测试说明，勿在同一物理设备同时启动两套全局键鼠捕获。


## 校验与打包

在只含 `scripts/release-files.txt` 所列文件的干净副本中构建。发布用的原生库先加载 `scripts/env.sh`，再用空的 Cargo 输出目录编译。使用 Bash 时可运行 `source scripts/env.sh` 和 `export CARGO_TARGET_DIR="$(mktemp -d)"`，复制原生库时将前文的 `target/` 换成 `"$CARGO_TARGET_DIR"/`。构建过的依赖可能含有本机目录，不能靠设置新的映射参数清除旧缓存。

核对 Windows 安装版与便携版的版本、应用签名状态，以及 Android 的包名、版本、签名和对齐情况。将已核对的 `ScreenWeave-Setup.exe`、`ScreenWeave-Windows-x64.zip`、`ScreenWeave-Android-arm64.apk` 和 `ScreenWeave-Android-TV.apk` 放入副本下空的 `dist/`。0.3.5 预览只随附 macOS 源码，运行以下命令。

```sh
python3 scripts/check-public.py
python3 tests/package_preview.py
python3 scripts/package.py --mac-source-only
(cd dist && shasum -a 256 -c SHA256SUMS.txt)
```

完整的三端发行包使用 `python3 scripts/package.py`，还需要已签名的 `ScreenWeave-macOS-arm64.zip` 并通过更新身份检查。预览模式拒绝混入 Mac 应用。打包机需要安装 rustfmt，生成源码包前会运行与 CI 相同的 `cargo fmt --all -- --check`。打包脚本只接收已审查的源码文件，核验预览图、平台包结构、编译路径和安装器内含的便携包。外层校验表用于单独下载的附件，解压完整包后用其中的同名校验表核对包内文件。

## 发布预览更新

两个 APK 使用同一个包名和签名。默认 Gradle 任务构建 Android 9+ ARM64 普通版。`-PscreenweaveTV=true` 构建 Android 7+ ARMv7/ARM64 电视版。两者会写入同一输出路径，每次构建后应立即复制并改名。Windows 打包脚本会依次构建、保存、检查签名、16 KiB 对齐、最低 SDK 和电视启动入口。跨平台打包还检查 ELF 架构。

发布时只递增有改动的平台构建号。Android 使用 versionCode，Windows 使用 FileVersion 末位，Mac 使用主应用的 CFBundleVersion。访达扩展在构建时继承主应用的版本号和构建号。确认平台包和源码包均已生成，在发布机上用独立的更新签名密钥生成清单。该密钥应只允许当前用户读取，保存在源码目录之外。示例使用与客户端内置公钥匹配的密钥路径。

```sh
python3 scripts/sign-preview.py v0.3.5-preview.12 '支持从已配对的 Mac 操作 Windows 锁屏，冷启动首次登录待实机验证。' --key "$SCREENWEAVE_UPDATE_KEY"
```

将生成的 `updates/preview.json` 提交到主分支。它包含源码包的哈希，故不放进该源码压缩包。预览附件包括两份 Windows 包、两份安卓包、`ScreenWeave-Source.zip` 和只覆盖这五项的 `SHA256SUMS.txt`。确认发布附件和签名清单一致，任何文件重建后都要重新校验和签名。密钥、用户配置、设备身份与本地构建目录均不得上传。

## macOS 更新身份

本机测试使用 `bash scripts/build-mac.sh --test-only`，只写入 `.build/mac-test`，不生成更新包。发布时使用钥匙串中稳定的代码签名身份设置 `MAC_SIGN_ID`，运行 `bash scripts/build-mac.sh`。构建和打包更新时，设置 `MAC_PREVIOUS_APP` 指向上一次可信签名的应用，脚本会双向校验指定要求。第一次从临时签名迁移属于重新建立应用身份，不能宣称继承原授权。不要把构建输出目录设成正在使用的安装目录。

系统可能因权限变化、用户撤权或管理策略要求再次确认。参见 [Apple TN3127](https://developer.apple.com/documentation/technotes/tn3127-inside-code-signing-requirements/)。


### Mac 跨屏移动

Mac 本机使用系统坐标处理边缘裁剪。切到其他设备后，直接转发 Quartz 鼠标事件的 `mouseEventDeltaX/Y`，保留系统速度设置。不要把隐藏指针重新居中。系统可能把居中的位移合并到下一条真实移动中，而绝对坐标仍停留在中心或旧边缘。指针回到本机时才调用 `CGWarpMouseCursorPosition`，按事件时间和实际落点处理迟到的回位信号。回位后的首批事件若出现方向冲突，则分轴核对 [Quartz 的未加速移动字段](https://developer.apple.com/documentation/coregraphics/cgeventfield/eventunacceleratedpointermovementy)。优先保留与硬件方向一致的加速坐标。位置失真时只在受影响的轴上使用硬件位移。没有硬件数据的设备沿用时间和坐标校正。

[Input Leap 的 Mac 鼠标处理](https://github.com/input-leap/input-leap/blob/master/src/lib/platform/OSXScreen.mm#L969-L1026) 和 [SDL 的 Cocoa 相对移动处理](https://github.com/libsdl-org/SDL/blob/main/src/video/cocoa/SDL_cocoamouse.m#L816-L858) 都考虑了程序移动指针对下一次输入的影响。用 `bash scripts/test-input-mac.sh` 验证两侧边缘、快速折返、系统加速度和拖动。

### 本机固定安装

个人 Mac 可把专用代码签名证书的 40 位指纹单独写入 `~/Library/Application Support/ScreenWeave/Signing/identity.sha1`。只写证书指纹，私钥留在登录钥匙串。运行 `bash scripts/build-mac.sh --local` 后，同签名原位更新使用 `python3 scripts/install-mac-local.py --activate`。首次安装可在没有运行实例时省略 `--activate`。本机构建只写入 `.build/local-signed`，不会生成对外发布包。

从构建 32 开始，`scripts/build-pairing.sh` 在主应用签名前生成私有 XPC 服务 `local.screenweave.mac.pairing`。如果上一安装的主程序和组件均通过同证书检查，且组件源文件和配置摘要一致，构建会原样复用该组件。组件版本独立于主程序，避免指针或界面改动使钥匙串的访问者发生变化。发布构建可用 `MAC_PREVIOUS_APP` 指定可信的上一版。不要在外层签名时用 `--deep` 重新签入内层组件。

两端在恢复连接前设置[签名要求](https://developer.apple.com/documentation/foundation/nsxpcconnection/setcodesigningrequirement%28_%3A%29)。组件以 `JoinExistingSession` 加入调用者的登录会话，并核对用户及审计会话。独立会话可能无法显示登录钥匙串的交互窗口。参见 [Apple 的 XPC 服务配置](https://developer.apple.com/library/archive/documentation/MacOSX/Conceptual/BPSystemStartup/Chapters/CreatingXPCServices.html)。运行 `bash scripts/test-pairing-mac.sh --local` 可用临时钥匙串检查换版、拒绝不匹配的应用及回滚。

空闲更新先用 LaunchServices 在独立候选进程中运行 `--permissions-status --update-preflight`。它检查输入权限，并以禁止交互的方式只读现有配对身份。只返回是否可用及失败状态码。无权限、钥匙串需要确认、旧包缺少预检结果或超时都会保留原会话。启动时再做一次无交互读取，失败时等候新进程退出后还原旧包。普通的 `--permissions-status` 不访问钥匙串。登录钥匙串兼容分支只在这次读取期间关闭进程的交互，退出读取时恢复。参见 [Apple 的 Mac 钥匙串说明](https://developer.apple.com/documentation/technotes/tn3137-on-mac-keychains) 和 [LAContext](https://developer.apple.com/documentation/localauthentication/lacontext/interactionnotallowed)。

手动原位更新时，可使用 `python3 scripts/install-mac-local.py --activate --confirm-identity`。如果输入权限已具备，且系统要求确认原配对身份，安装器会请求一次 macOS 钥匙串确认。取消或两个新进程中任意一个仍无法静默读取时，保留原安装。此选项不会创建配对身份，也不启用自动确认。

安装器核对原证书、应用标识和双向签名要求，留存旧包后再更新 `~/Applications/屏间.app`。只有首次从临时签名迁移才使用 `--migrate-adhoc`。签名身份变更后，系统可能要求重新确认辅助功能或钥匙串。仅作为来源捕获输入时才请求输入监控。不要把证书、钥匙串、设备配置或本机签名包放进公共仓库。

验证权限要从正在运行的应用和相同安装路径的新进程分别检查。接收端同时需要 `AXIsProcessTrusted()` 和 `CGPreflightPostEventAccess()`。设置页的开关不能证明进程已获授权。若系统仍按旧版本的代码哈希拒绝请求，先核对应用的指定要求和旧包的签名。重置会清除已有授权，须经用户确认并限定到该应用和对应服务。安装器不会自动重置权限。参见 [Apple 的权限重置说明](https://developer.apple.com/documentation/xcode/resetting-access-to-protected-resources-in-macos)。


## 文件中转验证

Windows 安装版和受管试用版在当前用户的 [SendTo 目录](https://learn.microsoft.com/en-us/windows/win32/shell/knownfolderid#folderid_sendto) 维护设备快捷方式。仅在目标列表变化时后台合并更新。可用设备带有一次连接范围内的 `--send-to` 标识，无设备时保留通用的 `--send-files` 入口。卸载只清理匹配程序和参数的快捷方式。命名管道校验当前用户、会话和程序路径。构建时 `ExplorerProbe` 在临时目录用 Windows Shell 投递两份 PDF 和一个目录，并验证离线移除、安装及同名保护。

macOS 通过 [Finder Sync](https://developer.apple.com/library/archive/documentation/General/Conceptual/ExtensibilityPG/Finder.html) 提供设备项。构建脚本从签名读取 Apple Team ID，用团队前缀配置[共享容器](https://developer.apple.com/documentation/xcode/accessing-app-group-containers)，并签名扩展和主程序。扩展只在个人目录和挂载卷内响应右键，不扫描目录或显示文件徽标。通过本机套接字检查同一用户和对方签名，先查询候选，点击后才提交选择。查询超时则不显示过期设备。无团队标识的个人签名构建保留 [AppKit 服务](https://developer.apple.com/library/archive/documentation/Cocoa/Conceptual/SysServices/Articles/providing.html)。`--test-only` 只验证扩展构建、签名结构和隔离逻辑。

服务回调使用非模态 AppKit 面板。按 Esc、点外部或等待一分钟会关闭面板。等待选择时主队列仍可处理跨屏输入。测试主程序有单独的包标识，不注册系统服务，误启动不会读取个人身份或启用键鼠。签名构建的自检在包外运行，防止临时构建抢占访达服务。

自动接收参考 [LocalSend 的快速保存与收藏设备判断](https://github.com/localsend/localsend/blob/c9c3e3fc01fbf96a835838b067a30f51787344bc/app/lib/provider/network/server/controller/receive_controller.dart#L132-L160)。本机偏好 `auto_accept_files` 默认为关闭，只在收到新的文件中转请求时读取。配对身份、会话和亮屏解锁条件通过后，复用手动接收的读写流程。桌面在后台检查接收位置，Android 通过原有文档接口使用已选目录。接收准备与本机生成的单次标识绑定。取消、断线、关闭开关或请求替换后，延迟回调不能启动新任务。

两套入口共用可确认接收的设备列表。选择标识随会话和布局变化。核心在扫描文件前和提交请求前都检查目标。桌面文件选择器、应用内拖放和右键共用后台队列，每次只整理一批，最多保留四个准备任务。发送预读队列最多缓存一个 128 KiB 分块，接收队列最多缓存两个 64 KiB 分块，另有最多 128 KiB 写缓冲。这些上限不包含网络协议、运行时和系统缓存。按任务合并进度事件，跳过已完成的任务。

在 Mac 上运行 `bash scripts/test-input-mac.sh` 验证菜单、受限本地通信、连续提交、接收确认和进度刷新。运行 `python3 tests/transfer_cost.py target/aarch64-apple-darwin/release/libscreenweave.dylib`，指定 `--baseline 另一份动态库路径` 可比较兼容同一菜单接口的两次构建。默认每种负载每版五轮，两个临时进程在本机回环传输，分别记录进程 CPU 秒数、峰值常驻内存、总用时和接收端完整状态读取次数。文件生成和额外的内容核对均在计时区间外。系统菜单的真实位置与启动行为仍需在安装后检查。

两端通过已认证的设备信息声明接收确认和文件夹能力。请求绑定目标、会话和编号。老桌面仍能收发普通文件，未声明文件夹能力时不发送目录。接收策略仅由本机决定。文件粘贴和旧式直传都不能改变这项策略。按住任一鼠标键移动不触发跨设备交接，旧版的拖动消息只做兼容解析。

文件清单和数据按 [LocalSend 的文件模型与分块读取](https://github.com/localsend/localsend/blob/c9c3e3fc01fbf96a835838b067a30f51787344bc/packages/core/src/model/transfer.rs) 组织。双方继续使用已配对的 QUIC 连接和低优先级文件流。先发送顶层名称、数量、总大小，确认后发送各项相对路径和数据。接收端根据 [LocalSend 的写盘逻辑](https://github.com/localsend/localsend/blob/c9c3e3fc01fbf96a835838b067a30f51787344bc/packages/core/src/http/server/common/save.rs) 使用有界队列、长度检查和缓冲写入，每个文件单遍计算 SHA-256。目录项显式保留空目录。屏间在目标位置创建未完成项，校验后移入最终名称，重名不覆盖。

桌面使用 walkdir 枚举、tempfile 管理接收中的临时目录。Android 改编 [FastDocumentFile](https://github.com/localsend/localsend/blob/c9c3e3fc01fbf96a835838b067a30f51787344bc/app/android/app/src/main/kotlin/org/localsend/localsend_app/FastDocumentFile.kt) 和 [LocalSend 的系统文件描述符交接](https://github.com/localsend/localsend/blob/c9c3e3fc01fbf96a835838b067a30f51787344bc/app/android/app/src/main/kotlin/org/localsend/localsend_app/MainActivity.kt#L199-L281)。清单只持有本机 URI 映射。确认后按需打开描述符，接收时直接写入获准目录。剪贴板图片的 PNG 格式转换独立于文件传输。

- 运行 `cargo test --locked --lib transfer` 和 `cargo test --locked --test mesh -- file_ folder_ held_buttons`。检查清单、相对路径、长度、取消、同名处理和按键释放。
- 设置测试主机 `SW_WINDOWS_HOST` 和独立目录 `SW_REMOTE_DIR`，构建两端原生库后运行 `python3 tests/mac_windows.py --inbox-load`。两个方向各传 256 MiB 并模拟 100 次穿屏确认，另校验 140 个文件的目录、重复选择、空目录和修改时间。测试不安装全局监听，不使用真实桌面剪贴板。
- 设置 `SW_AVD`、`SW_ADB` 和 `SW_TEST_LIB` 指向专用模拟器、adb 和隔离的 Mac 原生库。全新安装手机或电视版后运行 `python3 tests/android_welcome.py`，检查首次授权入口、未授权返回和再次进入系统设置。测试本身不会授权。
- 在专用 Android 7/8 模拟器中启用测试无障碍服务并返回电视配对页，运行 `python3 tests/android_tv.py`。该测试通过模拟器 UDP 转发完成电脑发起的配对和穿屏，要求模拟器使用以太网接口。带模拟 Wi-Fi 的旧镜像可加 `-feature -Wifi` 启动。使用独立模拟器，勿在个人设备上运行。
- 运行 `python3 tests/android_files.py` 需要名为 SWFilesQA 的空白 Android 36 模拟器，1440 × 900、200 dpi、英文系统，安装同版 APK 后停在欢迎页。设置 `SW_AVD`、`SW_ADB` 和 `SW_TEST_LIB` 指向该模拟器、adb 和隔离的 Mac 原生库。测试只使用模拟器的 Documents 测试目录，不申请无障碍权限。

## 助手与恢复测试

- `python3 tests/agent_mcp.py --selectors` 只需要 Python 标准库。它验证按名操作、多屏、同名离线、身份替换及工具定义大小。完整的 `tests/agent_mcp.py` 在 Mac 上使用已构建的发布库和 uv，直接读取本机操作 `mcp_config` 的导出结果，验证通用、VS Code 和单服务格式、两台隔离设备间的实际协议及增量返回。此操作不向 MCP 客户端或局域网开放。
- 可选运行 `python3 tests/agent_mcp.py --claude`。预先安装 Claude Code 并用锁定的适配器准备 uv 缓存。测试使用临时 HOME、Claude 配置目录与本地项目，经 [Claude Code 的 add-json 和 get](https://code.claude.com/docs/en/mcp) 验证连接，不调用模型。通用 MCP 测试不依赖 Claude Code 或 Codex。
- 不同助手会分别启动适配器。复用 [filelock](https://py-filelock.readthedocs.io/) 协调同一桌面的前台请求，范围从准备投递到读完回复。查询最多等 1.5 秒，真正发送前重新核对会话。点击遇忙直接拒绝，禁止排队补点。列屏无需等候。锁文件不存放查询、按钮或票据。
- 安装 Codex CLI 和 uv，先用锁定脚本填充 uv 缓存，再运行 `python3 tests/agent_codex.py`。它用临时 HOME 与 CODEX_HOME 检查一键接入、重复操作和保留停用。由 Codex 自己的 app-server 加载工具并调用隔离端，不发起模型对话。
- Windows 构建的 `--self-test` 包括独立输入线程、连续监听中断、丢失本地松开和真实按住保护。跨平台检查另用 `tests/mac_windows.py` 和 `tests/three_systems.py --bench`。仅使用隔离身份和测试窗口。
- 在 Mac、隔离 Windows 测试进程和专用 AVD 上运行 `python3 tests/three_systems.py --bench --wake-recovery`。仅暂停并恢复该模拟器，用独立 Bonjour 浏览器观察碰边通知并验证恢复后的点亮和本机焦点。该用例中的恢复由测试器触发，不能代替三星长时间冻结后的实机验证。
- `python3 tests/soak.py` 默认运行 8 小时并按 30 秒间隔采样，使用三台本地隔离节点和四块模拟屏幕。可设置 `SW_SOAK_SECONDS=240` 快速回归。用不同的 `SW_SOAK_NAME` 区分记录。

### Android 助手与手势

每项测试前将专用模拟器准备到未配对、无障碍已开启的「添加设备」页面，设置 `SW_AVD`。使用适配器锁定的 SDK 环境执行 `python3 tests/android_agent.py --codex`。它先让临时 Codex 的首个工具请求直接点击，再用独立 SDK 客户端切换另一页，最后验证受保护窗口拒绝。每次都检查 AOSP 时钟真实页签的选中变化。去掉 `--codex` 可单独测 SDK 路径。

执行 `python3 tests/android_gestures.py` 验证触控。可选的 `--native-recovery` 和 `--native-sleep` 需要在专用模拟器上预先启动 Shizuku，会批准模拟器测试应用。前者停止测试鼠标子进程并检查触控拖动和恢复后的原生滚轮。后者验证三次息亮屏、解锁后实际点击和滚动、暂停与退出释放服务。不要在个人设备上运行这些操作。

### Android 升级回归

专用 1440 × 900 模拟器安装同签名的 0.3.2 构建 5，启用测试无障碍服务并停在添加设备对话框。指定 `SW_AVD` 后运行 `python3 tests/android_upgrade.py /path/to/candidate.apk`。先验证旧连接确实断开、新版从启动器恢复且旧设备没有新增授权。再分别在后台与息屏时覆盖安装，检查新进程、新连接、前台不变、亮屏后能实际接管，以及主动退出后仍不自启。脚本拒绝实体设备。

### 早于启动文件夹运行

安装版自 0.3.5.31 起在安装时按登录启动选项登记，日常使用无需执行脚本。受管理的旧版可在普通 PowerShell 中从源码目录运行以下命令。需要完整源文件和 Windows 自带的 .NET Framework 编译器。

    .\scripts\windows-login.ps1 -Mode Install
    .\scripts\windows-login.ps1 -Mode Check
    .\scripts\windows-login.ps1 -Mode Remove

三条命令分别用于安装、检查和移除，按需选择一条。安装要求屏间原有的登录启动项已开启。普通权限的可见任务 ScreenWeave Login 仅在该用户登录时运行，不保存密码，也不会更改管理员键鼠组件。它只接受由屏间创建、目标为当前用户安装目录或受管理的版本目录、参数为 \`--background\` 的快捷方式。检查 Windows 禁用状态后，若尚未运行则先启动屏间。系统稍后再次处理快捷方式时，屏间会静默退出重复实例。任务不等待网络，不修改系统其他启动项。普通便携目录仍只使用原快捷方式。安装版卸载时移除自己的登录任务。也可用 Remove 单独移除加速，保留原开关。

构建时验证临时快捷方式、安装包内的启动程序和内存中的任务定义。单独运行脚本的 Verify 模式也会执行这些检查，不登记任务。实际验证需记录登录时间、首个后台进程时间、已启动时的重复触发和接管确认。任务返回成功不能用于推断首次登录耗时或键鼠可用性。
