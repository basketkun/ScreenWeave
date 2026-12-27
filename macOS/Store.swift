import AppKit
import Security
import SwiftUI

enum SectionID: String, CaseIterable, Identifiable {
  case screens = "屏幕排列"
  case sharing = "键盘与鼠标"
  case clipboard = "剪贴板"
  case transfer = "文件传输"
  case agent = "Agent"
  case privacy = "设备与权限"
  var id: String { rawValue }
  var icon: String {
    switch self {
    case .screens: return "rectangle.on.rectangle"
    case .sharing: return "keyboard"
    case .clipboard: return "doc.on.clipboard"
    case .agent: return "cursorarrow.click"
    case .transfer: return "folder"
    case .privacy: return "lock.shield"
    }
  }
}
final class TransferProgress: ObservableObject {
  @Published var values: [String: Double] = [:]
  func update(_ id: String, _ count: Double) {
    if values[id] != nil && values[id] != count { values[id] = count }
  }
}
final class Store: ObservableObject {
  // The core writes capture-off immediately before a return warp. Deliver
  // that pair in a single main-thread turn. If the next event is anything
  // else, preserve both in order. A missing warp must still release locally.
  static func returnEvents(_ event: J, next: () -> J) -> (J, J?) {
    guard event.s("kind") == "capture", event["enabled"] as? Bool == false else {
      return (event, nil)
    }
    let follow = next()
    if follow.s("kind") == "motion" && follow.b("warp") && !follow.b("login") {
      return (follow, nil)
    }
    return (event, follow.isEmpty ? nil : follow)
  }
  let fileProgress = TransferProgress()
  let windowsLogin = WindowsLogin()
  private var preparingFiles = 0
  private let fileReader = DispatchQueue(label: "local.screenweave.send", qos: .userInitiated)
  @Published var v: J = [:]
  @Published var section: SectionID = .screens
  @Published var selected = ""
  @Published var showAdvancedPrivacy = false
  @Published var showCodex = false
  @Published var needsUv = false
  @Published var error = ""
  @Published var toast = ""
  @Published var addr = ""
  @Published var add = false
  @Published var confirmReset = false
  @Published var forget = ""
  @Published var dragging = ""
  @Published var offset = CGSize.zero
  @Published var hovered = ""
  @Published var permissions = InputBridge.permitted
  @Published private(set) var needsReopen = false
  private var probing = false
  private var accessWatch: Timer?
  private var advertised: Bool?
  private var nativeAccepted = false
  private var localHold = false
  private var localReturn: Timer?
  private var requestedAccess = false
  private var settingsOpen = false
  private var localReturnReason = "physical"
  private static func needsCapture(_ state: J) -> Bool {
    state.b("source") && (state.o("layout").b("mouse") || state.o("layout").b("keys"))
  }
  var captureAccess: Bool { Self.needsCapture(v) }
  var accessTitle: String { captureAccess ? "辅助功能与输入监控" : "辅助功能" }
  private var lastProbe = -Double.infinity
  var onReopen: () -> Void = {}
  var needsInput: Bool {
    active && !permissions && (prefs.b("control") || v.b("source"))
  }
  var sharingStatus: String {
    if localHold || settingsOpen { return "本机优先" }
    if needsInput { return needsReopen ? "键鼠待重启" : "键鼠待授权" }
    return v.s("status", "未启动")
  }
  // Only the authenticated layout knows whether this Mac actually shares
  // an available edge. Discovery and an offline PC say nothing about login.
  static func windowsHint(_ peer: J, in state: J) -> String? {
    guard peer.s("os") == "Windows", !peer.b("temporary"), state.b("source"),
      state.o("layout").b("mouse") else { return nil }
    if !peer.b("online") { return peer.b("reconnecting") ? "正在重连" : "等待屏间上线" }
    let info = peer.o("info")
    if info.b("login_input") {
      guard !info.b("halted") else { return "对方已暂停" }
      guard peer.b("ready") else { return "同步设备中" }
      if state.b("remote") && peer.s("id") == state.s("focus") { return "正在控制 Windows 登录界面" }
      guard state.b("source") else { return "Windows 登录界面" }
      guard state.o("layout").b("keys") else { return "登录需同时共享键盘和鼠标" }
      guard !state.b("cursor_locked") else { return nil }
      switch peer.s("desktop_edge") {
      case "up": return "向上穿屏输入"
      case "down": return "向下穿屏输入"
      case "left": return "向左穿屏输入"
      case "right": return "向右穿屏输入"
      default: return "碰边操作 Windows 登录界面"
      }
    }
    if info.b("locked") { return "请在 Windows 上解锁" }
    if info.b("halted") { return "对方已暂停" }
    if info.b("screen_off") { return "已连接 · 息屏" }
    guard peer.b("ready") else { return "同步设备中" }
    if info.b("pointer_blocked") { return "暂时无法接管" }
    guard info.b("control") else { return "等待接收键鼠" }
    if state.b("remote") && peer.s("id") == state.s("focus") { return "正在控制" }
    guard !state.b("remote"), !state.b("cursor_locked") else { return nil }
    switch peer.s("desktop_edge") {
    case "up": return "向上穿屏"
    case "down": return "向下穿屏"
    case "left": return "向左穿屏"
    case "right": return "向右穿屏"
    default: return nil
    }
  }
  func windowsHint(_ peer: J) -> String? {
    guard !localHold, !settingsOpen, !needsInput, !windowsLogin.active else { return nil }
    return Self.windowsHint(peer, in: v)
  }
  var accessHint: String {
    if permissions { return captureAccess ? "本机已获得所需权限" : "可以接收键鼠，本机点击会收回控制。" }
    if needsReopen { return "权限已生效，重新打开屏间即可使用键鼠。" }
    return captureAccess ? "请按提示分别允许辅助功能和输入监控。" : "接收键鼠只需允许辅助功能。请使用本机键鼠确认。"
  }
  var accessAction: String { needsReopen ? "重新打开屏间" : "允许键鼠" }
  @Published var startProblem = ""
  @Published var confirmPairing = false
  @Published var checkingPairing = false
  @Published var keyboardProtected = false
  let power = DeskPower()
  let bluetooth = BluetoothLink()
  private var powerSuspended = false
  private var blocked = false
  private var allowWake = false
  private var loginWindow = false
  private var signedIn = false
  func powerChange(_ change: (inout DisplaySession) -> Void) {
    change(&power.policy)
    let policy = power.policy
    guard handle != 0 else { return }
    if !policy.blocked { signedIn = true }
    let useLogin = signedIn && policy.atLockScreen
    if !policy.wakeOnly { power.cancelWake() }
    if policy.blocked {
      clock?.invalidate()
      if add { pairing(false) }
    }
    if policy.blocked != blocked || allowWake != policy.wakeOnly || loginWindow != useLogin {
      input?.endLogin()
      nativeAccepted = false
      if policy.blocked {
        windowsLogin.finish()
        input?.stop(allowReleaseEvents: false)
        board?.invalidate()
        keyboardProtected = false
      }
      blocked = policy.blocked
      allowWake = policy.wakeOnly
      loginWindow = useLogin
      _ = Native.send(handle, ["op": "screen_off", "enabled": blocked, "wake": allowWake, "locked": useLogin])
    }
    if powerSuspended != policy.suspend {
      powerSuspended = policy.suspend
      _ = Native.send(handle, ["op": "suspend", "enabled": powerSuspended])
    }
    if !powerSuspended && !blocked {
      _ = Native.send(handle, ["op": "network_changed"])
      screensChanged()
    }
    refresh()
  }
  func setSleepMode(keep: Bool, wake: Bool) {
    UserDefaults.standard.set(keep, forKey: "keepDisplaySession")
    UserDefaults.standard.set(wake, forKey: "wakeDisplayAtEdge")
    powerChange { mode in mode.keep = keep; mode.wakeOnEdge = wake }
  }
  private(set) var handle: UInt64 = 0
  #if SW_INPUT_TEST
    func useFixture(_ h: UInt64, _ bridge: InputBridge, _ clipboard: ClipboardBridge) {
      handle = h
      board = clipboard
      input = bridge
      input.board = clipboard
      configureInputSafety()
      power.policy = DisplaySession()
      refresh()
    }
  #endif
  var board: ClipboardBridge!
  var input: InputBridge!
  var onRefresh: () -> Void = {}
  private var done = false, lastNote = "", clock: Timer?, generation = 0
  var me: String { v.s("id") }
  var map: J { v.o("layout") }
  var prefs: J { v.o("prefs") }
  var screens: [J] { map.a("screens") }
  var peers: [J] { v.a("devices") }
  static func waitingForFile(_ job: J) -> Bool {
    job.s("type") == "inbox" && job.s("direction") == "in" && !job.b("started") && !job.b("auto_accepting")
  }
  var waitingFiles: Int { v.a("transfers").filter(Store.waitingForFile).count }
  var here: [J] {
    [
      [
        "id": me, "name": v.s("name", "这台 Mac"), "os": "macOS", "online": true,
        "info": ["displays": v.a("displays")],
      ]
    ] + peers
  }
  var live: [J] { here.filter { $0.b("online") } }
  var lead: Bool { v.b("is_leader") }
  var active: Bool { v.b("active") }
  func name(_ id: String) -> String { here.first { $0.s("id") == id }?.s("name") ?? "离线设备" }
  func device(_ id: String) -> J { here.first { $0.s("id") == id } ?? [:] }
  func display(_ s: J) -> J {
    device(s.s("node")).o("info").a("displays").first { $0.s("id") == s.s("id") } ?? [:]
  }
  func present(_ message: String) {
    guard !message.isEmpty else { return }
    generation += 1
    let g = generation
    toast = message
    DispatchQueue.main.asyncAfter(deadline: .now() + 3.3) { [weak self] in
      if self?.generation == g { self?.toast = "" }
    }
  }
  // Reopening the same profile, logging in, or updating never prompts by itself.
  // The retry is always read-only, even if the user removes the item meanwhile.
  func allowExistingPairing() {
    guard handle == 0, confirmPairing, !checkingPairing, !blocked, !powerSuspended else { return }
    checkingPairing = true
    DispatchQueue.global(qos:.userInitiated).async { [weak self] in
      let allowed = (try? Native.confirmExistingIdentity()) != nil
      DispatchQueue.main.async { [weak self] in
        guard let self else { return }
        self.checkingPairing = false
        guard allowed, self.handle == 0 else { return }
        self.start(identityMode:.update)
      }
    }
  }
  func start(identityMode: Native.IdentityMode = .launch) {
    guard handle == 0 else { return }
    confirmPairing = false
    startProblem = ""
    do {
      let key = try Native.identity(identityMode)
      // The Keychain prompt may have been open while the user granted access.
      // Use one snapshot for the app and the initial capability sent to peers.
      permissions = InputBridge.permitted
      let r = Native.send(
        0,
        [
          "op": "open", "dir": Native.dataFolder().path, "inbox": Native.downloads().path,
          "name": Host.current().localizedName ?? "我的 Mac", "os": "macOS", "identity": key,
          "receiver_ready": false, "file_inbox": true, "displays": Monitors.snapshot(),
        ])
      guard let h = (r["handle"] as? NSNumber)?.uint64Value, h != 0 else {
        startProblem = r.s("error", "无法启动后台服务")
        return
      }
      handle = h
      done = false
      board = ClipboardBridge(h)
      board.onNotice = { [weak self] msg in self?.present(msg) }
      input = InputBridge(h) { [weak self] in self?.present("已暂停共享，键鼠已回到本机") }
      input.board = board
      input.connectLogin(windowsLogin)
      windowsLogin.activityChanged = { [weak self] in
        DispatchQueue.main.async { [weak self] in self?.onRefresh() }
      }
      windowsLogin.availabilityChanged = { [weak self] in
        DispatchQueue.main.async { [weak self] in self?.refresh() }
      }
      configureInputSafety()
      input.protectionChanged = { [weak self] active in
        guard let self else { return }
        self.keyboardProtected = active
        self.onRefresh()
      }
      powerChange { _ in }
      DispatchQueue.global(qos: .userInteractive).async { [weak self] in
        while let engine = self, engine.handle == h {
          let event = Native.decode(sw_wait(h, 10000))
          if event.isEmpty { continue }
          let queued = ProcessInfo.processInfo.systemUptime
          let (first, second) = Store.returnEvents(event) { Native.decode(sw_wait(h, 2)) }
          DispatchQueue.main.sync { [weak self] in
            guard let self, self.handle == h else { return }
            self.process(first, age: ProcessInfo.processInfo.systemUptime - queued)
            if let second, self.handle == h {
              self.process(second, age: ProcessInfo.processInfo.systemUptime - queued)
            }
          }
        }
      }
    } catch {
      let failure = error as NSError
      confirmPairing = failure.domain == NSOSStatusErrorDomain &&
        [Int(errSecAuthFailed),Int(errSecInteractionNotAllowed)].contains(failure.code)
      if confirmPairing {
        startProblem = "配对仍保存在这台 Mac 的钥匙串中。请允许「屏间配对」读取，恢复与原设备的连接。"
      } else if failure.domain == NSOSStatusErrorDomain && failure.code == Int(errSecItemNotFound) {
        startProblem = "未找到这台 Mac 的原配对身份。已保留设备设置，请检查登录钥匙串。"
      } else {
        startProblem = "暂时无法读取配对。已保留设备设置，请检查登录钥匙串和应用签名。"
      }
    }
  }
  private func configureInputSafety() {
    input.permissionLost = { [weak self] in
      DispatchQueue.main.async { [weak self] in self?.refresh() }
    }
    input.localControl = { [weak self] in self?.returnToLocal() }
    input.inputUnavailable = { [weak self] in
      self?.present("系统未能注册键鼠监听或紧急快捷键，可从菜单栏暂停共享")
    }
    // Like Deskflow #9579, check a live grant even without focus changes
    // or incoming events. No helper launch, TCC request or state dump per tick.
    let watch = Timer(timeInterval: 0.75, repeats: true) { [weak self] timer in
      guard let self, self.handle != 0 else { timer.invalidate(); return }
      guard self.active else { return }
      let allowed = InputBridge.allowed(capture: self.captureAccess)
      if !allowed && self.permissions { self.input?.stop() }
      if allowed != self.permissions { self.refresh() }
    }
    watch.tolerance = 0.08
    accessWatch = watch
    RunLoop.main.add(watch, forMode: .common)
  }
  private func returnToLocal(reason: String = "physical") {
    localReturnReason = reason
    guard handle != 0 else { return }
    localHold = true
    refresh()
    localReturn?.invalidate()
    let timer = Timer(timeInterval: 1.5, repeats: false) { [weak self] _ in
      guard let self, self.handle != 0 else { return }
      self.localHold = false
      self.refresh()
    }
    localReturn = timer
    RunLoop.main.add(timer, forMode: .common)
  }
  // Detach before opening system privacy UI. Re-evaluate on return to the
  // app, never let a second copy manage permissions over a live input owner.
  func prepareSettings() {
    settingsOpen = true
    input?.stop()
    refresh()
  }
  func leftSettings() {
    guard settingsOpen else { return }
    settingsOpen = false
    refresh()
  }
  static func idleForUpdate(_ state: J) -> Bool {
    !state.s("id").isEmpty && state.b("active") && state["input_busy"] != nil
      && !state.b("input_busy") && !state.b("remote") && !state.b("cursor_locked")
      && !state.b("halted") && !state.b("suspended") && !state.b("screen_off")
      && !state.b("pairing") && state.a("pending").isEmpty && state.a("transfers").isEmpty
  }
  func canQuitForUpdate() -> Bool {
    guard handle != 0, !done, !blocked, !powerSuspended, !keyboardProtected,
      !windowsLogin.active, !windowsLogin.pairing,
      dragging.isEmpty, preparingFiles == 0, !confirmReset, !add else { return false }
    return Self.idleForUpdate(Native.send(handle, ["op": "state"]))
  }
  func stop() {
    guard handle != 0 else { return }
    done = true
    accessWatch?.invalidate()
    localReturn?.invalidate()
    power.stop()
    bluetooth.close()
    windowsLogin.shutdown()
    input?.stop()
    MasterGesturePort.finish()
    let old = handle
    handle = 0
    _ = Native.send(old, ["op": "close"])
    clock?.invalidate()
  }
  func checkAccess() {
    refresh()
    guard handle != 0, requestedAccess, !permissions, !probing, !blocked, !powerSuspended else { return }
    let now = ProcessInfo.processInfo.systemUptime
    guard now - lastProbe >= 2 else { return }
    lastProbe = now
    probing = true
    let capture = captureAccess
    DispatchQueue.global(qos: .utility).async { [weak self] in
      let fresh = InputBridge.freshPermission(capture: capture)
      DispatchQueue.main.async { [weak self] in
        guard let self else { return }
        self.checkedAccess(self.captureAccess == capture ? fresh : nil)
      }
    }
  }
  func checkedAccess(_ fresh: Bool?) {
    probing = false
    guard handle != 0 else { return }
    refresh()
    // Only this process's real permission may enable reception. A successful
    // probe is solely a recommendation to reopen, never a permission grant.
    needsReopen = !permissions && fresh == true
    onRefresh()
  }
  func repairAccess() {
    refresh()
    guard !permissions, !blocked, !powerSuspended else { return }
    if needsReopen {
      if v.a("transfers").contains(where: { $0.b("started") }) {
        present("请在文件传输完成后重新打开屏间")
        return
      }
      onReopen()
    } else {
      requestedAccess = true
      input?.stop()
      InputBridge.request(capture: captureAccess)
      lastProbe = -Double.infinity
    }
  }
  func refresh() {
    guard handle != 0 else { return }
    if permissions && !InputBridge.allowed(capture: captureAccess) { input?.stop() }
    var state = Native.send(handle, ["op": "state"])
    guard !state.s("id").isEmpty else { input?.stop(); return }
    let allowed = InputBridge.allowed(capture: Self.needsCapture(state))
    let ready = allowed && !localHold && !settingsOpen
    if !ready {
      nativeAccepted = false
      // Drop the filtering port before any network or disk work. Release
      // only our own buttons and modifiers, never simulate clicks at login.
      input?.stop()
    }
    if permissions != allowed {
      permissions = allowed
      needsReopen = false
      if allowed { requestedAccess = false }
    }
    if advertised != ready {
      let reason = settingsOpen ? "settings" : !allowed ? "permission" : localHold ? localReturnReason : ""
      let result = Native.send(handle, ["op": "receiver_ready", "enabled": ready, "native_ack": true, "reason": reason])
      if result.b("ok") {
        advertised = ready
        state = Native.send(handle, ["op": "state"])
      }
    }
    let activeFiles = state.a("transfers").filter { $0.b("started") }
    var counters: [String: Double] = [:]
    for job in activeFiles { counters[job.s("id")] = job.n("bytes") }
    if counters != fileProgress.values { fileProgress.values = counters }
    v = state
    windowsLogin.update(state,available:ready && !blocked && !powerSuspended)
    power.update(state)
    if !active || !prefs.b("control") || !state.a("devices").contains(where: { $0.b("ready") }) {
      power.cancelWake()
    }
    board?.updateSession(state)
    board?.keepOnly(
      Set(
        state.a("transfers").filter { $0.s("type") == "files" && $0.s("direction") == "in" && !$0.b("started") }.map {
          $0.s("id")
        }))
    if ready && !blocked && !powerSuspended { input?.update(state, needPaste: board?.hasFiles ?? false) }
    if state.s("message") != lastNote {
      lastNote = state.s("message")
      present(lastNote)
    }
    if !state.a("pending").isEmpty && !add { add = true }
    onRefresh()
  }
  func process(_ e: J, age: TimeInterval = 0) {
    let kind = e.s("kind")
    if kind == "native_poll" {
      if nativeAccepted && age < 0.8 && InputBridge.permitted {
        _ = Native.send(handle, ["op":"native_alive","token":e.i("token")])
      }
      return
    }
    if age > 0.45 && (kind == "input" || kind == "motion" && !e.b("warp")) {
      input.stop()
      returnToLocal(reason: "stale")
      return
    }
    if kind == "release" || kind == "native_enter" { nativeAccepted = false }
    if kind == "native_enter" {
      guard !localHold, !settingsOpen, !powerSuspended, InputBridge.permitted else {
        refresh()
        return
      }
      if e.b("login") {
        guard loginWindow, power.policy.atLockScreen, v.b("login_input") else { return }
      } else {
        guard !blocked, input.acceptsIncoming else { return }
      }
      guard map.s("epoch") == e.s("epoch") else { return }
      nativeAccepted = Native.send(handle, ["op":"native_confirm", "token":e.i("token")]).b("ok")
      return
    }
    if (kind == "input" || kind == "motion" && !e.b("warp")) && !nativeAccepted { return }
    if kind == "input", e.s("action") == "button", e.b("down"), !InputBridge.permitted {
      input.stop()
      refresh()
      return
    }
    if kind == "wake_display" {
      if power.policy.wakeOnly && prefs.b("control") && active { power.illuminate() }
      return
    }
    if (localHold || settingsOpen || !permissions)
      && ["input", "motion", "capture"].contains(kind) { return }
    if e.b("login") {
      // Never feed queued lock-screen keys into the user's unlocked desktop.
      if loginWindow && power.policy.atLockScreen && v.b("login_input")
          && map.s("epoch") == e.s("epoch") && !powerSuspended {
        input.manualLogin(e)
      }
      return
    }
    if loginWindow && kind == "release" { input.endLogin() }
    // A queued event must never be injected into a lock screen.
    if (blocked || powerSuspended)
      && !["changed", "release", "invalidate", "overrun"].contains(kind)
    {
      return
    }
    switch kind {
    case "progress": fileProgress.update(e.s("id"), e.n("bytes"))
    case "changed": refresh()
    case "agent_scan":
      if windowsLogin.active {
        _ = Native.send(handle,["op":"agent_resolve","request":e.s("request"),"protected":true,"items":[]])
      } else { AgentAccess.scan(e,handle:handle,displays:v.a("displays")) }
    case "release": input.release()
    case "capture":
      input.capture(e.b("enabled"))
    case "motion": input.move(e)
    case "input": input.apply(e)
    case "invalidate": board.invalidate(e.b("clipboard_only"))
    case "read_clipboard": board.read(e)
    case "confirm_file":
      var request: J = ["op": "confirm_file", "id": e.s("id")]
      if !board.protected { request["stamp"] = NSPasteboard.general.changeCount }
      _ = Native.send(handle, request)
    case "clip_begin": board.beginImage(e)
    case "clip_text", "clip_image": board.receive(e)
    case "clip_files":
      board.offerFiles(e)
      refresh()
    case "identify": Monitors.identify(v)
    case "received": present("已接收 \(e.strings("paths").count) 项")
    case "overrun": act(["op": "pause", "paused": true])
    default: break
    }
  }
  func act(_ data: J) {
    guard handle != 0 else { return }
    let r = Native.send(handle, data)
    if !r.s("error").isEmpty { error = r.s("error") }
    refresh()
  }
  func renameDisplayKey(_ s: J) -> String { s.s("node") + "/" + s.s("id") }
  func preference(_ k: String) -> Binding<Bool> {
    Binding(
      get: { self.prefs.b(k) },
      set: { value in
        self.act(["op": "prefs", "values": [k: value]])
        if k == "control" && value && !self.permissions { self.repairAccess() }
      })
  }
  func group(_ k: String) -> Binding<Bool> {
    Binding(get: { self.map.b(k) }, set: { self.act(["op": "layout", k: $0]) })
  }
  func chooseInbox() {
    let p = NSOpenPanel()
    p.canChooseDirectories = true
    p.canChooseFiles = false
    p.canCreateDirectories = true
    p.prompt = "设为接收文件夹"
    p.begin { [weak self] result in
      if result == .OK, let url = p.url {
        self?.act(["op": "prefs", "values": ["inbox": url.path]])
      }
    }
  }
  var fileTargets: [FileTarget] {
    v.a("file_targets").map { FileTarget(ticket: $0.s("ticket"), label: $0.s("label"), folders: $0.b("folders")) }
  }
  // File enumeration may block on a slow disk or cloud provider. All entry
  // points share one bounded reader, leaving the input/UI thread available.
  private func prepareFiles(_ command: J, completion: @escaping (String?) -> Void) -> Bool {
    guard handle != 0, !done else { completion("未发送，请重新选择文件。"); return false }
    guard preparingFiles < 4 else { completion("已有多项文件正在准备，请稍后重试。"); return false }
    let sender = handle
    preparingFiles += 1
    fileReader.async { [weak self] in
      let result = Native.send(sender, command)
      DispatchQueue.main.async { [weak self] in
        guard let self else { return }
        self.preparingFiles -= 1
        guard !self.done, self.handle == sender else { return }
        completion(result.b("ok") ? nil : result.s("error", "未能发送文件。"))
      }
    }
    return true
  }
  func sendFromMenu(_ pick: FilePick, completion: @escaping (String?) -> Void) {
    guard pick.valid else { completion("未发送，请重新选择文件。"); return }
    _ = prepareFiles(["op":"send_to", "ticket":pick.ticket, "paths":pick.paths], completion: completion)
  }
  @discardableResult
  func sendFiles(_ peer: J, _ urls: [URL], epoch: String) -> Bool {
    let mode = peer.s("file_send"), to = peer.s("id")
    guard !to.isEmpty, to != me, mode == "inbox" || mode == "drop" else {
      let reason = peer.s("file_inbox_note")
      present(reason.isEmpty ? "请选择在线的其他设备" : reason)
      return false
    }
    guard !epoch.isEmpty, epoch == map.s("epoch") else {
      present("连接已变化，请重新选择设备。")
      return false
    }
    guard FilePick.valid(urls) else {
      present("请一次选择 1 至 128 个本机文件或文件夹。")
      return false
    }
    let submitted = prepareFiles([
      "op": "share", "type": mode, "manual": true, "to": to, "epoch": epoch,
      "paths": urls.map { $0.path }
    ]) { [weak self] error in
      if let error { self?.present(error) }
    }
    if submitted { section = .transfer }
    return submitted
  }
  func pickFiles(_ peer: J) {
    let epoch = map.s("epoch")
    let p = NSOpenPanel()
    p.canChooseFiles = true
    p.canChooseDirectories = peer.b("file_folders") && peer.s("file_send") == "inbox"
    p.allowsMultipleSelection = true
    p.resolvesAliases = false
    p.message = (peer.s("file_send") == "drop" ? "直接发送到 " : "发送给 ") + peer.s("name")
    p.prompt = peer.s("file_send") == "drop" ? "直接发送" : "发送请求"
    p.begin { [weak self] r in if r == .OK { self?.sendFiles(peer, p.urls, epoch: epoch) } }
  }
  func toggle() {
    if !lead && map.b("paused") && !v.b("halted") {
      present("全局共享已暂停，请在主设备上恢复")
      return
    }
    act(["op": "pause", "paused": active])
    if active && v.b("source") && !permissions { repairAccess() }
  }
  func pairing(_ show: Bool) {
    if !show { bluetooth.dismiss(peers.contains { $0.b("bluetooth") && $0.b("online") }) }
    add = show
    act(["op": "pairing", "enabled": show])
  }
  func screensChanged() {
    clock?.invalidate()
    #if !SW_INPUT_TEST
      clock = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: false) { [weak self] _ in
        guard let self, !self.power.policy.displayOff, !self.blocked, !self.powerSuspended else {
          return
        }
        let displays = Monitors.snapshot()
        if !displays.isEmpty { self.act(["op": "displays", "displays": displays]) }
      }
    #endif
  }
  func openInbox() {
    let url = URL(fileURLWithPath: prefs.s("inbox", Native.downloads().path))
    try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
    NSWorkspace.shared.open(url)
  }
}
