import AppKit
import IOKit.pwr_mgt
import OSLog

/// Display idle, screen lock, fast user switching and machine sleep are
/// separate states. A wake request never carries a key, click, or password.
struct DisplaySession {
  var asleep = false, displayOff = false, locked = false, away = false
  var keep = true, wakeOnEdge = true
  var suspend: Bool { asleep || away || (!keep && (locked || displayOff)) }
  // A sleeping display advertises a wake destination even during the
  // interval before macOS locks. The first edge never delivers a click.
  var blocked: Bool { locked || away || asleep || displayOff }
  var wakeOnly: Bool { keep && wakeOnEdge && displayOff && !suspend }
  var atLockScreen: Bool { locked && !displayOff && !asleep && !away && keep }
  static func test() -> Bool {
    var d = Self()
    d.displayOff = true
    guard !d.suspend && d.blocked && d.wakeOnly else { return false }
    d.wakeOnEdge = false
    guard d.blocked && !d.wakeOnly && !d.suspend else { return false }
    d.wakeOnEdge = true
    d.away = true
    guard d.blocked && !d.wakeOnly && d.suspend else { return false }
    d.away = false
    d.locked = true
    guard d.blocked && d.wakeOnly && !d.suspend else { return false }
    d.displayOff = false
    guard d.blocked && !d.wakeOnly && d.atLockScreen else { return false }
    d.asleep = true
    guard d.blocked && d.suspend else { return false }
    d.asleep = false
    d.keep = false
    return d.suspend && !d.wakeOnly
  }
}

final class DeskPower {
  private let log = Logger(subsystem: "local.screenweave.mac", category: "display")
  private var activity: NSObjectProtocol?
  private var wakeID = IOPMAssertionID(0)
  private var lastRequest = -100.0
  private var pendingWake: DispatchWorkItem?
  #if SW_INPUT_TEST
    var wakeCount = 0
  #endif
  var policy = DisplaySession()
  init() {
    let p = UserDefaults.standard
    p.register(defaults: ["keepDisplaySession": true, "wakeDisplayAtEdge": true])
    policy.keep = p.bool(forKey: "keepDisplaySession")
    policy.wakeOnEdge = p.bool(forKey: "wakeDisplayAtEdge")
    policy.locked = Self.sessionLocked()
    policy.displayOff = CGDisplayIsAsleep(CGMainDisplayID()) != 0
  }
  static func sessionLocked() -> Bool {
    guard let info = CGSessionCopyCurrentDictionary() as? [String: Any] else { return true }
    return (info["CGSSessionScreenIsLocked"] as? Bool) == true
      || (info[kCGSessionOnConsoleKey as String] as? Bool) == false
  }
  static func signedInLockScreen() -> Bool {
    guard let info = CGSessionCopyCurrentDictionary() as? [String: Any] else { return false }
    return (info["CGSSessionScreenIsLocked"] as? Bool) == true
      && (info[kCGSessionOnConsoleKey as String] as? Bool) == true
      && (info[kCGSessionLoginDoneKey as String] as? Bool) == true
      && CGDisplayIsAsleep(CGMainDisplayID()) == 0
  }
  func update(_ state: J) {
    #if !SW_INPUT_TEST
      let need =
        policy.keep && !policy.suspend && state.b("active")
        && state.a("devices").contains { $0.b("online") }
      if need && activity == nil {
        activity = ProcessInfo.processInfo.beginActivity(
          options: [.idleSystemSleepDisabled], reason: "屏间正在与可信的局域网设备共享键鼠")
      }
      if !need { endActivity() }
    #endif
  }
  private func endActivity() {
    if let activity { ProcessInfo.processInfo.endActivity(activity) }
    activity = nil
  }
  @discardableResult func illuminate() -> Bool {
    guard policy.wakeOnly else { return false }
    let now = ProcessInfo.processInfo.systemUptime
    guard now - lastRequest >= 2 else { return false }
    lastRequest = now
    #if SW_INPUT_TEST
      wakeCount += 1
      return true
    #else
      let result = declareActivity()
      // An accepted IOKit request can coincide with a display going dark.
      // Check once, only for this request, and never type or click to wake.
      pendingWake?.cancel()
      let retry = DispatchWorkItem { [weak self] in
        guard let self, self.policy.wakeOnly, CGDisplayIsAsleep(CGMainDisplayID()) != 0
        else { return }
        self.log.notice("Display still asleep after wake request, retrying once")
        _ = self.declareActivity()
      }
      pendingWake = retry
      DispatchQueue.main.asyncAfter(deadline: .now() + 1.2, execute: retry)
      return result
    #endif
  }
  private func declareActivity() -> Bool {
    let result = IOPMAssertionDeclareUserActivity(
      "屏间 · 已配对鼠标请求点亮显示器" as CFString, kIOPMUserActiveLocal, &wakeID)
    log.notice("Paired display wake requested, IOKit result \(result, privacy: .public)")
    return result == kIOReturnSuccess
  }
  func cancelWake() {
    pendingWake?.cancel()
    pendingWake = nil
    lastRequest = -100.0
  }
  func stop() {
    cancelWake()
    endActivity()
    if wakeID != 0 {
      IOPMAssertionRelease(wakeID)
      wakeID = 0
    }
  }
  deinit { stop() }
}
