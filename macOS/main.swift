import AppKit
import Foundation
import SwiftUI
import Carbon.HIToolbox

final class Desktop: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate {
  private var window: NSWindow?
  private let store = Store()
  private var finderServer: FinderServer?
  private var fileNotice = 0
  private lazy var recipients = RecipientPanel { [weak self] in self?.sendFromMenu($0) }
  private var unavailable: String? {
    store.peers.first(where: { $0.b("online") && !$0.s("file_inbox_note").isEmpty })?.s("file_inbox_note")
  }
  private lazy var fileService = FileService { [weak self] urls in
    guard let self else { return false }
    return self.recipients.present(urls, at: NSEvent.mouseLocation, targets: self.store.fileTargets,
                                   unavailable: self.unavailable)
  }
  private func sendFromMenu(_ pick: FilePick) {
    store.sendFromMenu(pick) { [weak self] error in
      guard let self else { return }
      self.fileNotice += 1
      let notice = self.fileNotice
      let message = error ?? "已发送请求，等待对方接收。"
      // Keep the status item width fixed and do not activate the app.
      if error != nil { self.store.present(message) }
      self.status.button?.image = NSImage(systemSymbolName: error == nil ? "paperplane.fill" : "exclamationmark.circle",
                                        accessibilityDescription: message)
      self.status.button?.toolTip = message
      DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in
        guard let self, self.fileNotice == notice else { return }
        self.refreshMenu()
      }
    }
  }
  private var status: NSStatusItem!
  private var observers = [NSObjectProtocol]()
  func applicationDidFinishLaunching(_ notification: Notification) {
    let args = CommandLine.arguments
    if Bundle.main.bundleIdentifier == "local.screenweave.mac.qa" {
      // QA apps only render fixtures or run their self-check. Never use the
      // personal keychain/profile, services port or keyboard on normal launch.
      if args == [args[0], "--self-test"] || (args.count == 3 && args[1] == "--preview") {
        start(args)
      } else { NSApp.terminate(nil) }
      return
    }
    if let i = args.firstIndex(of: "--reopen-after"), i + 1 < args.count,
       let pid = Int32(args[i + 1]), pid != getpid(),
       let old = NSRunningApplication(processIdentifier: pid),
       old.bundleURL?.standardizedFileURL == Bundle.main.bundleURL.standardizedFileURL {
      // Let LaunchServices complete the launch so the first instance can exit
      // cleanly before we touch the keychain, profile lock or input hooks.
      waitForExit(old, until: ProcessInfo.processInfo.systemUptime + 8)
      return
    }
    // AppKit marks a launch to perform a Service as non-default.
    let ordinary = notification.userInfo?[NSApplication.launchIsDefaultUserInfoKey] as? Bool ?? true
    start(ordinary ? args : args + ["--background"])
  }
  private func waitForExit(_ old: NSRunningApplication, until deadline: Double) {
    if old.isTerminated { start([]); return }
    if ProcessInfo.processInfo.systemUptime >= deadline { NSApp.terminate(nil); return }
    DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) { [weak self] in
      self?.waitForExit(old, until: deadline)
    }
  }
  private func reopen() {
    let config = NSWorkspace.OpenConfiguration()
    config.createsNewApplicationInstance = true
    config.activates = false
    config.addsToRecentItems = false
    config.arguments = ["--reopen-after", String(getpid())]
    NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL, configuration: config) { app, _ in
      DispatchQueue.main.async {
        if let app, app.processIdentifier != getpid(), !app.isTerminated { NSApp.terminate(nil) }
        else { self.store.error = "未能重新打开屏间，请稍后重试。" }
      }
    }
  }
  private static var anotherCopyRunning: Bool {
    NSRunningApplication.runningApplications(withBundleIdentifier: "local.screenweave.mac")
      .contains { $0.processIdentifier != getpid() && !$0.isTerminated }
  }
  private func start(_ args: [String]) {
    // A one-shot probe runs in the signed candidate while the old app is
    // still serving. Never export the identity, start a peer, or prompt here.
    if args.contains("--permissions-status") && args.contains("--update-preflight") {
      let ready = InputBridge.permitted
      var identityReady = false
      if ready {
        do {
          _ = try Native.identity(.update)
          identityReady = true
        } catch {
          print("identity_status=\((error as NSError).code)")
        }
      }
      print("ready=\(ready) identity_ready=\(identityReady)")
      fflush(stdout)
      NSApp.terminate(nil)
      return
    }
    if args == [args[0], "--confirm-existing-identity"] {
      do {
        try Native.confirmExistingIdentity()
        print("identity_confirmed=true")
      } catch {
        print("identity_confirmed=false identity_status=\((error as NSError).code)")
      }
      fflush(stdout)
      NSApp.terminate(nil)
      return
    }
    // Ordinary diagnostics stop before keychain, network, or input hook setup.
    if args.contains("--permissions-status") || args.contains("--prepare-permissions") {
      if args.contains("--prepare-permissions") {
        guard !Self.anotherCopyRunning else {
          print("busy: 请从正在运行的屏间管理权限")
          fflush(stdout)
          NSApp.terminate(nil)
          return
        }
        InputBridge.request(capture: args.contains("--capture"))
      }
      print("accessibility=\(AXIsProcessTrusted()) listen=\(CGPreflightListenEventAccess()) post=\(CGPreflightPostEventAccess()) ready=\(InputBridge.permitted)")
      fflush(stdout)
      NSApp.terminate(nil)
      return
    }
    if args.contains("--displays") {
      let d = try! JSONSerialization.data(
        withJSONObject: Monitors.snapshot(), options: [.prettyPrinted, .sortedKeys])
      print(String(data: d, encoding: .utf8)!)
      NSApp.terminate(nil)
      return
    }
    if let i = args.firstIndex(of: "--preview"), args.count > i + 1 {
      renderPreview(at: URL(fileURLWithPath: args[i + 1]))
      return
    }
    if args.contains("--self-test") {
      do {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent(
          "ScreenWeaveTest-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: dir) }
        let id = Native.send(0, ["op": "identity"]).s("identity")
        let screens = Monitors.snapshot()
        let r = Native.send(
          0,
          [
            "op": "open", "dir": dir.path, "inbox": dir.appendingPathComponent("test").path,
            "addr": "127.0.0.1:0", "discover": false, "name": "macOS test", "os": "macOS",
            "displays": screens, "identity": id,
          ])
        let h = UInt64(r.i("handle"))
        let v = Native.send(h, ["op": "state"])
        guard
          DisplaySession.test() && !screens.isEmpty && h > 0 && v.b("is_leader") && !v.b("active")
            && v.o("layout").a("screens").count == screens.count
        else {
          print("FAIL \(r.s("error"))")
          exit(1)
        }
        let keymap = macToHID[8] == 6 && hidToMac[25] == 9 && hidToMac[224] == 59
        _ = Native.send(h, ["op": "close"])
        print(
          "PASS native macOS · \(screens.count) active workspace(s) · paused · keyboard map \(keymap) · manual text \(v.o("prefs").b("manual_text"))"
        )
      }
      NSApp.terminate(nil)
      return
    }
    if let other = NSRunningApplication.runningApplications(withBundleIdentifier: "local.screenweave.mac")
      .first(where: { $0.processIdentifier != getpid() && !$0.isTerminated }) {
      // A second bundle with the same identifier can have a different
      // signing requirement. Never request TCC access over a running copy.
      if !args.contains("--background") { other.activate(options: [.activateAllWindows]) }
      NSApp.terminate(nil)
      return
    }
    NSApp.servicesProvider = fileService
    status = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    status.button?.image = NSImage(
      systemSymbolName: "rectangle.on.rectangle", accessibilityDescription: "屏间")
    status.button?.image?.isTemplate = true
    let menu = NSMenu()
    menu.delegate = self
    status.menu = menu
    if let channel = FinderChannel.configured(peer: "local.screenweave.mac.finder") {
      finderServer = FinderServer(channel) { [weak self] pick in
        DispatchQueue.main.async { self?.sendFromMenu(pick) }
      }
    }
    store.onRefresh = { [weak self] in
      guard let self else { return }
      if self.finderServer != nil || self.recipients.pending {
        let targets = self.store.fileTargets
        self.finderServer?.update(targets)
        self.recipients.refresh(targets, unavailable: self.unavailable)
      }
      self.refreshMenu()
    }
    store.onReopen = { [weak self] in self?.reopen() }
    let updating = args.contains("--updated")
    store.start(identityMode: updating || args.contains("--background") ? .update : .launch)
    // An update or login can start while the privacy pane is already open.
    // No activation notification will be sent in that case.
    if NSWorkspace.shared.frontmostApplication?.bundleIdentifier == "com.apple.systempreferences",
       store.captureAccess || !store.permissions {
      store.prepareSettings()
    }
    if updating {
      guard store.handle != 0, store.startProblem.isEmpty, InputBridge.permitted else {
        print("update-failed")
        fflush(stdout)
        NSApp.terminate(nil)
        return
      }
      print("update-ready")
      fflush(stdout)
    }
    let center = NSWorkspace.shared.notificationCenter
    observers.append(center.addObserver(forName: NSWorkspace.didActivateApplicationNotification,
                                       object: nil, queue: .main) { [weak self] notification in
      guard let app = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
            let self else { return }
      // A Mac that supplies physical input must detach before TCC changes.
      // A plain receiver never installs a mouse filter in the first place.
      if app.bundleIdentifier == "com.apple.systempreferences" {
        if self.store.captureAccess || !self.store.permissions { self.store.prepareSettings() }
      } else if app.bundleIdentifier != "com.apple.SecurityAgent" {
        self.store.leftSettings()
      }
    })
    for name in [
      NSWorkspace.willSleepNotification, NSWorkspace.didWakeNotification,
      NSWorkspace.sessionDidResignActiveNotification,
      NSWorkspace.sessionDidBecomeActiveNotification,
      NSWorkspace.screensDidSleepNotification, NSWorkspace.screensDidWakeNotification,
    ] {
      observers.append(
        center.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
          self?.store.powerChange { mode in
            switch name {
            case NSWorkspace.willSleepNotification: mode.asleep = true
            case NSWorkspace.didWakeNotification:
              mode.asleep = false
              mode.displayOff = CGDisplayIsAsleep(CGMainDisplayID()) != 0
              mode.locked = DeskPower.sessionLocked()
            case NSWorkspace.sessionDidResignActiveNotification: mode.away = true
            case NSWorkspace.sessionDidBecomeActiveNotification:
              mode.away = false
              mode.locked = DeskPower.sessionLocked()
            case NSWorkspace.screensDidSleepNotification: mode.displayOff = true
            case NSWorkspace.screensDidWakeNotification:
              mode.displayOff = false
              // A display wake is not an unlock. The lock notification and
              // session state have independent delivery order on wake.
              mode.locked = mode.locked || DeskPower.sessionLocked()
            default: break
            }
          }
        })
    }
    observers.append(
      NotificationCenter.default.addObserver(
        forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main
      ) { [weak self] _ in self?.store.screensChanged() })
    observers.append(
      NotificationCenter.default.addObserver(
        forName: NSApplication.didBecomeActiveNotification, object: nil, queue: .main
      ) { [weak self] _ in self?.store.checkAccess() })
    for name in ["com.apple.screenIsLocked", "com.apple.screenIsUnlocked"] {
      observers.append(
        DistributedNotificationCenter.default().addObserver(
          forName: NSNotification.Name(name), object: nil, queue: .main
        ) { [weak self] _ in
          self?.store.powerChange { $0.locked = name == "com.apple.screenIsLocked" }
        })
    }
    appMenu()
    if !args.contains("--background") || !store.startProblem.isEmpty {
      show()
    } else {
      NSApp.setActivationPolicy(.accessory)
    }
  }
  func menuNeedsUpdate(_ menu: NSMenu) {
    menu.removeAllItems()
    func add(_ title: String, _ action: Selector?, _ key: String = "") {
      let m = NSMenuItem(title: title, action: action, keyEquivalent: key)
      m.target = self
      menu.addItem(m)
    }
    add("屏间 · \(store.sharingStatus)", nil)
    if store.windowsLogin.active { add("正在控制 Windows 登录画面 · Esc 收回", nil) }
    if store.needsInput { add(store.accessAction, #selector(repairAccess)) }
    if store.active { add("主设备  \(store.name(store.map.s("lead")))", nil) }
    let protected = IsSecureEventInputEnabled()
    if store.active && protected && !DeskPower.sessionLocked() {
      add("安全输入中 · 仅指定的新版 Windows 可手动打字，剪贴板暂停", nil)
    }
    menu.addItem(.separator())
    add("打开屏间", #selector(show), ",")
    add(store.active ? "暂停共享" : "恢复共享", #selector(toggle))
    if store.v.b("source") && store.map.b("mouse") {
      add(store.v.b("cursor_locked") ? "解除光标锁定" : "锁定在当前设备", #selector(toggleCursor))
      for peer in store.peers where peer.b("can_wake") {
        let item = NSMenuItem(title:"点亮 " + peer.s("name"), action:#selector(wakePeer(_:)), keyEquivalent:"")
        item.representedObject = peer.s("id")
        item.target = self
        menu.addItem(item)
      }
    }
    add("添加设备…", #selector(pair))
    if store.prefs.b("clipboard") && !protected {
      for p in store.peers where p.b("ready") && p.o("info").b("clipboard") {
        let m = NSMenuItem(
          title: "发送剪贴板到 \(p.s("name"))", action: #selector(share(_:)), keyEquivalent: "")
        m.target = self
        m.representedObject = p.s("id")
        menu.addItem(m)
      }
    }
    let waiting = store.waitingFiles
    add(waiting > 0 ? "查看待接收文件（\(waiting)）" : "文件传输", #selector(showFileTransfers))
    for job in store.v.a("transfers") where job.s("type") == "files" && job.s("direction") == "in" && !job.b("started") {
      let m = NSMenuItem(
        title: "粘贴 \(job.s("name")) 到…", action: #selector(pasteFiles(_:)), keyEquivalent: "")
      m.target = self
      m.representedObject = job.s("id")
      menu.addItem(m)
    }
    add("打开接收文件夹", #selector(inbox))
    menu.addItem(.separator())
    add("退出屏间", #selector(quitApp), "q")
  }
  @objc func repairAccess() { store.repairAccess() }
  @objc func toggleCursor() {
    store.act(["op":"cursor_lock","enabled":!store.v.b("cursor_locked")])
  }
  @objc func wakePeer(_ sender:NSMenuItem) {
    if let id = sender.representedObject as? String { store.act(["op":"wake_display","id":id]) }
  }
  func appMenu() {
    let main = NSMenu()
    let top = NSMenuItem()
    let app = NSMenu(title: "屏间")
    main.addItem(top)
    top.submenu = app
    app.addItem(withTitle: "关闭窗口", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
    app.addItem(withTitle: "隐藏屏间", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
    app.addItem(.separator())
    app.addItem(
      withTitle: "退出屏间", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
    let entry = NSMenuItem()
    let edit = NSMenu(title: "编辑")
    entry.submenu = edit
    main.addItem(entry)
    for (title, action, key) in [
      ("剪切", "cut:", "x"), ("复制", "copy:", "c"), ("粘贴", "paste:", "v"), ("全选", "selectAll:", "a"),
    ] { edit.addItem(withTitle: title, action: NSSelectorFromString(action), keyEquivalent: key) }
    NSApp.mainMenu = main
  }
  func refreshMenu() {
    status?.button?.toolTip = store.active && store.keyboardProtected
      ? "屏间 · 安全输入中，仅指定的新版 Windows 可手动打字，剪贴板暂停"
      : "屏间 · " + store.sharingStatus
    let icon = store.needsInput ? "exclamationmark.triangle" : store.v.b("cursor_locked") ? "lock.rectangle" : (store.active ? "rectangle.on.rectangle" : "pause.rectangle")
    let pending = store.waitingFiles
    status?.button?.image = NSImage(systemSymbolName: pending > 0 ? "tray.and.arrow.down.fill" : icon, accessibilityDescription: "屏间")
    if pending > 0 { status?.button?.toolTip = "屏间 · \(pending) 个文件请求待接收" }
    if store.windowsLogin.active {
      status?.button?.image = NSImage(systemSymbolName:"keyboard.fill",accessibilityDescription:"Windows 登录键鼠")
      status?.button?.toolTip = "Windows 登录键鼠 · 按 Esc 返回 Mac"
    }
    if store.add && window == nil { show() }
  }
  @objc func show() {
    NSApp.setActivationPolicy(.regular)
    if window == nil {
      let w = NSWindow(
        contentRect: NSRect(x: 0, y: 0, width: 944, height: 680),
        styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
        backing: .buffered, defer: false)
      w.title = "屏间"
      w.titleVisibility = .hidden
      w.titlebarAppearsTransparent = true
      w.isMovableByWindowBackground = false
      w.delegate = self
      w.isReleasedWhenClosed = false
      w.minSize = NSSize(width: 846, height: 625)
      w.contentView = NSHostingView(rootView: WindowView(store: store))
      w.center()
      w.setFrameAutosaveName("ScreenWeaveWindow")
      window = w
    }
    store.checkAccess()
    window?.makeKeyAndOrderFront(nil)
    NSApp.activate(ignoringOtherApps: true)
  }
  func windowWillClose(_ n: Notification) {
    window?.contentView = nil
    window = nil
    NSApp.setActivationPolicy(.accessory)
  }
  func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool
  {
    show()
    return true
  }
  func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
  func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
    // A normal Quit is always available. Only the installer marks its own
    // short-lived request, and only the live input owner can decide to defer.
    let marker = Native.dataFolder().appendingPathComponent("update-\(getpid()).request")
    guard let modified = try? marker.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate,
      abs(modified.timeIntervalSinceNow) < 20 else { return .terminateNow }
    return !recipients.pending && store.canQuitForUpdate() ? .terminateNow : .terminateCancel
  }
  func applicationWillTerminate(_ n: Notification) { recipients.dismissPicker(); finderServer = nil; store.stop() }
  @objc func toggle() { store.toggle() }
  @objc func pair() {
    show()
    store.pairing(true)
  }
  @objc func share(_ item: NSMenuItem) {
    if let id = item.representedObject as? String { store.act(["op": "read", "to": id]) }
  }
  @objc func pasteFiles(_ item: NSMenuItem) {
    if let id = item.representedObject as? String { store.board?.chooseFolder(id) }
  }
  @objc func showFileTransfers() { store.section = .transfer; show() }
  @objc func inbox() { store.openInbox() }
  @objc func quitApp() { NSApp.terminate(nil) }
  private func renderPreview(at dir: URL) {
    try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    let panels: [J] = [
      ["id": "a", "node": "win", "x": 0, "y": 900, "w": 1728, "h": 1080],
      ["id": "m", "node": "mac", "x": 1728, "y": 900, "w": 1920, "h": 1080],
      ["id": "b", "node": "win", "x": 3648, "y": 900, "w": 1440, "h": 1080],
      ["id": "t", "node": "tab", "x": 2030, "y": 0, "w": 1440, "h": 900],
    ]
    func displays(_ k: String) -> [J] {
      panels.filter { $0.s("node") == k }.map { p in
        var d = p
        d["scale"] = 1.0
        d["primary"] = p.s("id") != "b"
        d["name"] = k == "win" ? "Windows 显示器" : "内建显示器"
        return d
      }
    }
    store.v = [
      "id": "mac", "name": "电脑 B", "os": "macOS",
      "devices": [
        [
          "id": "win", "name": "电脑 A", "os": "Windows", "online": true, "ready": true, "agent_ready":true, "agent_allowed":true,
          "file_send":"inbox", "file_folders":true, "file_inbox_note":"",
          "info": ["file_inbox":true,"control":true,"agent":true,"clipboard":false,"drop":false,"displays": displays("win")],
        ],
        [
          "id": "tab", "name": "平板 C", "os": "Android", "online": true, "ready": true, "agent_ready":true, "agent_allowed":true,
          "file_send":"drop",
          "info": ["control":true,"agent":true,"clipboard":true,"drop":true,"displays": displays("tab")],
        ],
      ],
      "agent_local":true,"codex":"ready",
      "codex_card":["title":"已接入 Codex","note":"在 Codex 里直接说出设备和按钮。若旧对话还没看到屏间，请在 Codex 刷新 MCP 服务。","action":"重新检查"],
      "displays": displays("mac"),
      "profiles": ["origin":"win","active":"office","name":"示例方案","items":[["id":"office","name":"示例方案"]]],
      "layout": ["lead": "mac", "source": "win", "screens": panels, "mouse": true, "keys": true],
      "prefs": [
        "clipboard": true, "text": true, "image": true, "files": true, "manual_text": true,
        "drop": true, "control": true, "adapt_keys": true, "inbox": "下载 / 屏间",
      ],
      "is_leader": true, "leader_alive": true, "connected": true, "active": true, "status": "共享中",
    ]
    store.permissions = true
    for (page, filename, style) in [
      (SectionID.screens, "desktop", NSAppearance.Name.aqua), (.sharing, "sharing", .aqua),
      (.clipboard,"clipboard",.aqua),(.transfer,"files",.aqua),(.agent,"agent",.aqua),(.privacy,"devices",.aqua),
      (.screens, "dark", .darkAqua),
    ] {
      store.v["transfers"] = filename == "files" ? [[
        "peer":"win", "type":"inbox", "direction":"in", "id":"preview", "started":false,
        "count":2, "folders":1, "total":3145728, "name":"会议记录.pdf",
        "items":[["name":"会议记录.pdf","size":1048576],["name":"设计稿","folder":["files":3,"folders":1],"size":2097152]]
      ]] as [J] : []
      store.section = page
      let w = NSWindow(
        contentRect: NSRect(x: 0, y: 0, width: 946, height: 689), styleMask: [.borderless],
        backing: .buffered, defer: false)
      w.appearance = NSAppearance(named: style)
      let v = NSHostingView(rootView: WindowView(store: store))
      w.contentView = v
      v.frame = NSRect(x: 0, y: 0, width: 946, height: 689)
      v.layoutSubtreeIfNeeded()
      v.displayIfNeeded()
      guard let bitmap = v.bitmapImageRepForCachingDisplay(in: v.bounds) else { continue }
      v.cacheDisplay(in: v.bounds, to: bitmap)
      try? bitmap.representation(using: .png, properties: [:])?.write(
        to: dir.appendingPathComponent(filename + ".png"))
      w.contentView = nil
    }
    NSApp.terminate(nil)
  }
}
let app = NSApplication.shared
let delegate = Desktop()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
