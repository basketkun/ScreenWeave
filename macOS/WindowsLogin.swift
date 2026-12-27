import AppKit
import CoreBluetooth
import SwiftUI

// Keep a bonded HID route separate from an ordinary online ScreenWeave peer.
// A network outage on an already connected Windows desktop must not turn
// into a new login opportunity. Require a fresh two-channel subscription.
struct LoginGate {
  private(set) var joinedDesktop = false
  private(set) var ready = false
  mutating func update(connected: Bool, online: Bool, eligible: Bool) -> Bool {
    if !connected { joinedDesktop = false }
    else if online { joinedDesktop = true }
    ready = connected && eligible && !online && !joinedDesktop
    return ready
  }
}

final class WindowsLogin: ObservableObject {
  typealias Packet = LoginReports.Packet
  private static let bindingKey = "WindowsLoginBluetooth.v1"
  private let radio = LoginHIDRadio()
  private let defaults: UserDefaults?
  private var local = "", owner = "", layoutEpoch = "", selected: UUID?
  private var allow = false, online = false, knowsPeer = false, attention = ""
  private var gate = LoginGate()
  private var timer: Timer?
  private var deadline = 0.0, lastInput = 0.0
  private var reports = LoginReports()
  private var name = ""
  private var channels = Set<UUID>()
  private var resetAfterExit = false
  private(set) var timedOut = false
  private var readySince = 0.0
  private var spare = CGVector.zero
  private var motionPending = false
  private var generation = 0
  private var retryMotion = 0
  private var now: Double { ProcessInfo.processInfo.systemUptime }
  @Published private(set) var peer = ""
  @Published private(set) var status = ""
  @Published private(set) var active = false
  @Published private(set) var candidate: UUID?
  @Published private(set) var pairing = false
  var availabilityChanged: () -> Void = {}
  var returned: () -> Void = {}
  var activityChanged: () -> Void = {}
  var armed: Bool { gate.ready && !resetAfterExit && now >= readySince }
  var observing: Bool { gate.ready }
  var connected: Bool { selected.map { channels.contains($0) } ?? false }
  var configured: Bool { selected != nil }
  #if SW_INPUT_TEST
    var fakeSend: ((Packet) -> Bool)?
    func testExpire() { deadline = now - 1; tick() }
    func testConnect(_ id: UUID, _ peerID: String, _ mac: String, _ connected: Bool) {
      selected = id; peer = peerID; owner = mac
      channels = connected ? [id] : []
      reconcile(); readySince = 0
    }
  #endif
  init() {
    #if SW_INPUT_TEST
      defaults = nil
    #else
      defaults = .standard
    #endif
    if let item = defaults?.dictionary(forKey: Self.bindingKey), let id = UUID(uuidString:item.s("central")),
      !item.s("owner").isEmpty, !item.s("peer").isEmpty {
      selected = id; owner = item.s("owner"); peer = item.s("peer")
    }
    radio.changed = { [weak self] in
      guard let self else { return }
      self.channels = self.radio.ready
      if self.radio.broadcasting { self.attention = "" }
      self.reconcile()
    }
    radio.failed = { [weak self] message in
      guard let self else { return }
      self.attention = message; self.channels.removeAll()
      self.reconcile()
    }
  }

  static func allowed(_ state: J) -> Bool {
    let layout = state.o("layout")
    return state.b("source") && state.b("active") && layout.b("mouse") && layout.b("keys")
      && !state.b("cursor_locked") && !state.b("remote") && !state.b("halted")
      && !state.b("suspended") && !state.b("screen_off") && !layout.b("paused")
  }

  func update(_ state: J, available: Bool) {
    local = state.s("id")
    guard !peer.isEmpty else { return }
    let device = state.a("devices").first { $0.s("id") == peer && $0.s("os") == "Windows" && !$0.b("temporary") }
    guard owner == local, let device else {
      // Removing the ScreenWeave pairing also revokes the HID destination.
      disable(); return
    }
    let currentEpoch = state.o("layout").s("epoch")
    if active && currentEpoch != layoutEpoch { finish() }
    layoutEpoch = currentEpoch
    name = device.s("name","Windows")
    online = device.b("online")
    knowsPeer = true
    allow = available && Self.allowed(state)
    if pairing && (!online || !available) { disable(); return }
    if configured && !pairing && attention.isEmpty {
      #if !SW_INPUT_TEST
        if CBManager.authorization == .allowedAlways {
          radio.start(selected:selected,pairing:false,discover:allow && !online)
        } else { attention = "需允许 Mac 蓝牙。请关闭后重新设置。" }
      #endif
    }
    reconcile()
  }
  func begin(_ device: J, local: String) {
    guard !configured, !pairing, device.s("os") == "Windows", device.b("online"),
      !device.b("temporary"), !device.s("id").isEmpty, !local.isEmpty else { return }
    timedOut = false
    self.local = local; owner = local; peer = device.s("id"); name = device.s("name","Windows")
    online = true; knowsPeer = true; pairing = true; attention = ""
    deadline = now + 180
    startClock()
    #if !SW_INPUT_TEST
      radio.start(selected:nil,pairing:true,discover:true)
    #endif
    reconcile()
  }
  func confirm() {
    guard pairing, online, local == owner, let id = candidate, channels == [id], now < deadline else { return }
    selected = id; pairing = false; candidate = nil
    defaults?.set(["owner":owner,"peer":peer,"central":id.uuidString], forKey:Self.bindingKey)
    stopClock()
    #if !SW_INPUT_TEST
      radio.start(selected:id,pairing:false,discover:false)
    #endif
    reconcile()
  }
  func disable() {
    timedOut = false
    shutdown()
    owner = ""; selected = nil; peer = ""; attention = ""; name = ""
    defaults?.removeObject(forKey:Self.bindingKey)
    status = ""
  }
  func shutdown() {
    let wasReady = gate.ready
    finish()
    stopClock(); radio.stop(); channels.removeAll()
    pairing = false; candidate = nil; knowsPeer = false; gate = LoginGate()
    if wasReady { availabilityChanged() }
  }
  private func reconcile() {
    let wasReady = gate.ready
    let usable = gate.update(connected:connected,online:online,eligible:knowsPeer && allow && owner == local)
    if !usable { finish() }
    if !wasReady && usable { readySince = now + 0.8; resetAfterExit = false }
    if wasReady != usable { availabilityChanged() }
    let first = pairing && channels.count == 1 ? channels.first : nil
    if first != candidate { candidate = first }
    let message: String
    if !attention.isEmpty { message = attention }
    else if pairing {
      if channels.count > 1 { message = "检测到多台设备，请取消后仅连接目标 Windows。" }
      else if first != nil { message = "键盘和鼠标均已连接。请核对 \(name) 上刚刚配对的是这台 Mac，再确认。" }
      else if radio.broadcasting { message = "在 \(name) 的蓝牙设置中查找这台 Mac。系统可能显示为 Mac、电脑名称或 ScreenWeave。只确认你刚发起的配对。" }
      else { message = "正在准备蓝牙键鼠，请在系统提示中允许蓝牙。" }
    } else if active { message = "正在用蓝牙控制 \(name)。按 Esc 返回 Mac。" }
    else if online { message = "已绑定 \(name)。当前由局域网接管，蓝牙待机。" }
    else if !allow { message = "已暂停。请让 Mac 作为键鼠来源并同时共享键盘和鼠标。" }
    else if usable { message = "蓝牙键鼠已连接。向 \(name) 碰边，按 Esc 返回。" }
    else if connected { message = "本次已进入桌面，等待屏间重新连接。" }
    else { message = "等待 \(name) 重新连接蓝牙键鼠。" }
    if status != message { status = message }
  }
  private func tick() {
    if pairing && now >= deadline {
      disable()
      timedOut = true
      status = "配对已结束，未启用蓝牙键鼠。局域网穿屏不受影响。"
    } else if active && now - lastInput >= 30 { finish() }
  }
  private func startClock() {
    stopClock()
    let t = Timer(timeInterval:0.5,repeats:true) { [weak self] t in
      guard let self else { t.invalidate(); return }
      self.tick()
    }
    timer = t
    RunLoop.main.add(t,forMode:.common)
  }
  private func stopClock() { timer?.invalidate(); timer = nil }
  private func send(_ packet: Packet) -> Bool {
    guard let id = selected, channels.contains(id) else { return false }
    #if SW_INPUT_TEST
      return fakeSend?(packet) ?? false
    #else
      return radio.send(packet,to:id)
    #endif
  }
  private func neutral() -> Bool {
    guard let id = selected else { return false }
    #if SW_INPUT_TEST
      let keys = fakeSend?(LoginReports.released[0]) ?? false
      return (fakeSend?(LoginReports.released[1]) ?? false) && keys
    #else
      return radio.neutral(id)
    #endif
  }
  func interior() { resetAfterExit = false }
  func enter() -> Bool {
    guard armed, !active, neutral() else { return false }
    active = true; lastInput = now; reports = LoginReports()
    startClock(); reconcile(); activityChanged()
    return active
  }
  func finish() {
    guard active else { return }
    active = false
    stopClock(); generation &+= 1; motionPending = false; spare = .zero; retryMotion = 0
    reports = LoginReports()
    _ = neutral()
    resetAfterExit = true
    returned()
    reconcile(); activityChanged()
  }
  private func deliver(_ packet: Packet?) {
    guard active, let packet else { return }
    if !flushMotion() || !send(packet) { finish() }
  }
  func key(_ usage: Int, down: Bool) {
    guard active else { return }
    lastInput = now
    deliver(reports.key(usage,down:down))
  }
  func button(_ code: Int, down: Bool) {
    guard active else { return }
    lastInput = now
    guard flushMotion() else { finish(); return }
    if let packet = reports.button(code,down:down), !send(packet) { finish() }
  }
  func scroll(_ amount: Double) {
    guard active else { return }
    lastInput = now
    deliver(reports.scroll(amount))
  }
  func move(_ x: Double, _ y: Double) {
    guard active, x.isFinite, y.isFinite else { return }
    lastInput = now
    spare.dx = min(508,max(-508,spare.dx+x)); spare.dy = min(508,max(-508,spare.dy+y))
    scheduleMotion()
  }
  // Coalesce only relative motion. No clicks or keys are replayed after
  // congestion, reconnect, an emergency return or a desktop handoff.
  private func scheduleMotion() {
    guard !motionPending else { return }
    let ticket = generation
    motionPending = true
    DispatchQueue.main.asyncAfter(deadline:.now()+0.008) { [weak self] in
      guard let self, self.active, ticket == self.generation else { return }
      self.motionPending = false
      if !self.flushMotion() {
        self.retryMotion += 1
        if self.retryMotion >= 4 { self.finish(); return }
      }
      if abs(self.spare.dx) >= 0.5 || abs(self.spare.dy) >= 0.5 { self.scheduleMotion() }
    }
  }
  @discardableResult private func flushMotion() -> Bool {
    let x = min(127,max(-127,spare.dx.rounded())), y = min(127,max(-127,spare.dy.rounded()))
    if x == 0 && y == 0 { return true }
    guard send(reports.move(x,y)) else { return false }
    retryMotion = 0
    spare.dx -= x; spare.dy -= y
    return true
  }
}
