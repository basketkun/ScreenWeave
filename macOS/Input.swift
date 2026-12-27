import Carbon.HIToolbox
import Cocoa
import CoreGraphics

private let signature: Int64 = 0x5357_4541_5645
private let modifierFlags: [Int: CGEventFlags] = [
  224: .maskControl, 225: .maskShift, 226: .maskAlternate, 227: .maskCommand, 228: .maskControl,
  229: .maskShift, 230: .maskAlternate, 231: .maskCommand,
]
// macOS can accept CGDisplayHideCursor from a background app yet keep
// drawing its cursor. Deskflow requests background cursor changes on its
// own WindowServer connection. Resolve these optional symbols at runtime:
// a missing symbol must never stop input or force a cursor to stay hidden.
private enum BackgroundCursor {
  private typealias Connection = @convention(c) () -> UInt32
  private typealias SetProperty = @convention(c) (UInt32, UInt32, CFString, CFTypeRef) -> Int32
  private static let available: Bool = {
    let symbols = UnsafeMutableRawPointer(bitPattern: -2) // RTLD_DEFAULT
    guard let query = dlsym(symbols, "_CGSDefaultConnection"),
      let change = dlsym(symbols, "CGSSetConnectionProperty") else { return false }
    let client = unsafeBitCast(query, to: Connection.self)()
    guard client != 0 else { return false }
    return unsafeBitCast(change, to: SetProperty.self)(
      client, client, "SetsCursorInBackground" as CFString, kCFBooleanTrue) == 0
  }()
  static func prepare() { _ = available }
}

private let hook: CGEventTapCallBack = { _, kind, e, ref in
  guard let ref else { return Unmanaged.passUnretained(e) }
  let io = Unmanaged<InputBridge>.fromOpaque(ref).takeUnretainedValue()
  if kind == .tapDisabledByTimeout || kind == .tapDisabledByUserInput {
    io.recoverTap(userDisabled: kind == .tapDisabledByUserInput)
    return Unmanaged.passUnretained(e)
  }
  return io.intercept(kind, e) ? nil : Unmanaged.passUnretained(e)
}
// Register a single system shortcut on a receiving Mac. A receiver does
// not need a filtering mouse or keyboard tap to retain its emergency exit.
private final class EmergencyShortcut {
  var fire: () -> Void = {}
  private var hotKey: EventHotKeyRef?
  private var handler: EventHandlerRef?
  @discardableResult func set(_ active: Bool) -> Bool {
    #if SW_INPUT_TEST
      return true
    #else
      if !active {
        if let hotKey { UnregisterEventHotKey(hotKey) }
        if let handler { RemoveEventHandler(handler) }
        hotKey = nil
        handler = nil
        return true
      }
      if hotKey != nil { return true }
      var type = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
      let target = GetApplicationEventTarget()
      let installed = InstallEventHandler(target, { _, event, ref in
        guard let event, let ref else { return OSStatus(eventNotHandledErr) }
        var id = EventHotKeyID()
        guard GetEventParameter(event, EventParamName(kEventParamDirectObject),
              EventParamType(typeEventHotKeyID), nil, MemoryLayout<EventHotKeyID>.size, nil, &id) == noErr,
              id.signature == 0x53574541, id.id == 1 else { return OSStatus(eventNotHandledErr) }
        Unmanaged<EmergencyShortcut>.fromOpaque(ref).takeUnretainedValue().fire()
        return noErr
      }, 1, &type, Unmanaged.passUnretained(self).toOpaque(), &handler)
      if installed == noErr && RegisterEventHotKey(UInt32(kVK_Escape), UInt32(controlKey | optionKey),
          EventHotKeyID(signature: 0x53574541, id: 1), target, 0, &hotKey) == noErr { return true }
      set(false)
      return false
    #endif
  }
  deinit { set(false) }
}

final class InputBridge {
  let h: UInt64
  weak var board: ClipboardBridge?
  private weak var windowsLogin: WindowsLogin?
  private var loginEscape = false
  private var loginHeld = Set<Int>()
  private var loginCooldown: UInt64 = 0
  func connectLogin(_ login: WindowsLogin) {
    windowsLogin = login
    login.returned = { [weak self] in
      guard let self else { return }
      self.loginHeld.removeAll()
      self.physicalMods.removeAll()
      self.loginCooldown = DispatchTime.now().uptimeNanoseconds + 220_000_000
      self.capture(false)
      self.board?.setInputProtection(self.protectedInput)
      self.updateProtectionTimer()
    }
  }

  private var tap: CFMachPort?, port: CFRunLoopSource?
  private let shortcut = EmergencyShortcut()
  private(set) var tapMask: CGEventMask = 0
  private var globalClick: Any?, localClick: Any?
  private var watchingPeer = false
  private var nextMouseNumber: Int64 = 0
  private var mouseNumbers = [Int: Int64]()
  // Injected events use a private state. A return warp has no event
  // argument and uses the combined session instead. As in Input Leap,
  // enable local motion before placing the cursor back on the source.
  private static func pointerSource(_ state: CGEventSourceStateID) -> CGEventSource? {
    guard let source = CGEventSource(stateID:state) else { return nil }
    if state == .privateState { source.userData = signature }
    source.localEventsSuppressionInterval = 0
    let all: CGEventFilterMask = [.permitLocalMouseEvents, .permitLocalKeyboardEvents, .permitSystemDefinedEvents]
    source.setLocalEventsFilterDuringSuppressionState(all, state: .eventSuppressionStateSuppressionInterval)
    source.setLocalEventsFilterDuringSuppressionState(all, state: .eventSuppressionStateRemoteMouseDrag)
    return source
  }
  private let posting = InputBridge.pointerSource(.privateState)
  private lazy var returnSource = InputBridge.pointerSource(.combinedSessionState)
  var permissionLost: () -> Void = {}
  var localControl: () -> Void = {}
  var inputUnavailable: () -> Void = {}
  private var localBounds = [CGRect]()
  private var previous: CGPoint?
  private var awayPoint: CGPoint?
  private var relativePending = false
  private var recentWarp: PointerWarp?
  private var hiddenDisplay: CGDirectDisplayID?
  private var gesturePort: MasterGesturePort?
  private var gestureGeneration = 0
  private var gestureOrigin: GestureOrigin?
  private struct GestureOrigin: Equatable {
    let device: String, epoch: String
    let remote: Bool
  }
  private func gestures(_ enable: Bool) {
    #if !SW_INPUT_TEST
      guard (gesturePort != nil) != enable else { return }
      gestureGeneration &+= 1
      gestureOrigin = nil
      if !enable { gesturePort?.stop(); gesturePort = nil; return }
      let generation = gestureGeneration
      let port = MasterGesturePort { [weak self] phase in
        let queued = ProcessInfo.processInfo.systemUptime
        DispatchQueue.main.async { [weak self] in
          guard let self, self.gestureGeneration == generation else { return }
          guard ProcessInfo.processInfo.systemUptime - queued < 0.45 else {
            self.gestureOrigin = nil; return
          }
          self.gesture(phase)
        }
      }
      gesturePort = port
      port.start()
    #endif
  }
  func gesture(_ event: MasterGesture.Phase) {
    let origin = gestureOrigin
    gestureOrigin = nil
    guard windowsLogin?.active != true, !locked, !secure, Self.permitted, Self.canListen, pressed.isEmpty,
      sentKeys.isEmpty, physicalMods.isEmpty, buttons.isEmpty else { return }
    #if !SW_INPUT_TEST
      guard NSEvent.pressedMouseButtons == 0,
        NSEvent.modifierFlags.intersection([.command,.shift,.control,.option]).isEmpty else { return }
    #endif
    // Do not let a gesture that started on another screen open a screenshot
    // or a task switcher here. Re-check the authoritative current focus.
    let state = Native.send(h, ["op":"state"])
    guard state.b("source"), state.o("layout").b("mouse"), !state.b("input_busy"),
      !state.b("screen_off"), !state.b("suspended"), !state.b("halted") else { return }
    let current = GestureOrigin(device:state.s("focus"), epoch:state.o("layout").s("epoch"),
                                remote:state.b("remote"))
    guard !current.device.isEmpty else { return }
    switch event {
    case .began: gestureOrigin = current
    case .ended(let action):
      guard origin == current else { return }
      if current.remote || action == 15 || action == 16 {
        // Remote actions use ScreenWeave's existing platform-aware shortcuts.
        // A refused/revoked remote action must never fall through to this Mac.
        _ = sw_input(h, 6, 0, 0, 0, 0, Int32(action), 1)
        return
      }
      let chord: [Int]
      switch action {
      case 8: chord = [224,82]              // Mission Control
      case 9: chord = [224,225,227,33]      // selected area to clipboard
      case 10: chord = [68]                 // F11, Show Desktop
      default: return
      }
      for usage in chord { key(usage,true,false) }
      for usage in chord.reversed() { key(usage,false,false) }
    }
  }
  private var protectedInput = false
  private var sentKeys = Set<Int>()
  private var protectionTimer: Timer?
  private var lastClick: (code: Int, point: CGPoint, time: TimeInterval, count: Int64)?
  private var clickCounts = [Int: Int64]()
  private var lastMotion: CGPoint?
  var protectionChanged: (Bool) -> Void = { _ in }
  #if SW_INPUT_TEST
    static var testPermitted = true
    static var testListen = true
    var testPeerActive: Bool { watchingPeer }
    var testPostingSource: CGEventSource? { posting }
    var testReturnSource: CGEventSource? { returnSource }
    func testEmergency() { shortcut.fire() }
    var testSecure = false
    var testLocked = false
    var testEvents = [CGEvent]()
    var testNow: TimeInterval = 1
    var testHideCount = 0
    var testShowCount = 0
    var testAssociations = 0
    var testWarpCount = 0
    var testWarpSucceeds = true
    var testLivePosition: CGPoint?
    var testWatching: Bool { protectionTimer != nil }
    func testMode(source: Bool = false, receiver: Bool = false) {
      enabled = source
      receiving = receiver
    }
  #endif
  private var physicalMods = Set<Int>()
  private var mappedButtons = Set<Int>()
  private var pressed = Set<Int>(), buttons = Set<Int>()
  private var adapted = Set<Int>()
  private var pointer = CGPoint.zero
  private var remote = false, enabled = false, receiving = false
  var acceptsIncoming: Bool { receiving && !enabled && !locked }
  private var loginActive = false
  private var emergency: () -> Void
  init(_ handle: UInt64, _ emergency: @escaping () -> Void) {
    h = handle
    self.emergency = emergency
    shortcut.fire = { [weak self] in self?.emergencyStop() }
  }
  deinit { stop() }
  static var permitted: Bool {
    #if SW_INPUT_TEST
      testPermitted
    #else
      AXIsProcessTrusted() && CGPreflightPostEventAccess()
    #endif
  }
  static var canListen: Bool {
    #if SW_INPUT_TEST
      testListen
    #else
      CGPreflightListenEventAccess()
    #endif
  }
  static func allowed(capture: Bool) -> Bool { permitted && (!capture || canListen) }
  // A running process can still see a denial after System Settings has granted
  // access. LaunchServices checks the exact bundle in a fresh process. This
  // entry point never starts the engine or asks for permission.
  static func freshPermission(capture: Bool) -> Bool? {
    let files = FileManager.default
    let folder = files.temporaryDirectory.appendingPathComponent(UUID().uuidString)
    let report = folder.appendingPathComponent("permissions")
    do {
      try files.createDirectory(at: folder, withIntermediateDirectories: false,
                                attributes: [.posixPermissions: 0o700])
      defer { try? files.removeItem(at: folder) }
      guard files.createFile(atPath: report.path, contents: nil) else { return nil }
      let check = Process()
      check.executableURL = URL(fileURLWithPath: "/usr/bin/open")
      check.arguments = ["-n", "-g", "-W", "--stdout", report.path,
                         Bundle.main.bundlePath, "--args", "--permissions-status"]
      let ended = DispatchSemaphore(value: 0)
      check.terminationHandler = { _ in ended.signal() }
      try check.run()
      guard ended.wait(timeout: .now() + 8) == .success else {
        if check.isRunning { check.terminate() }
        return nil
      }
      guard check.terminationStatus == 0 else { return nil }
      let line = try String(contentsOf: report, encoding: .utf8).cleaned
      let values = Set(line.split(separator: " "))
      guard values.contains("ready=true") || values.contains("ready=false") else { return nil }
      return values.contains("accessibility=true") && values.contains("post=true")
        && (!capture || values.contains("listen=true"))
    } catch { return nil }
  }
  static func request(capture: Bool) {
    let options =
      [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
    // Ask only for the next missing right, once, from the active bundle.
    if !AXIsProcessTrusted() { _ = AXIsProcessTrustedWithOptions(options); return }
    if !CGPreflightPostEventAccess() { _ = CGRequestPostEventAccess(); return }
    if capture && !CGPreflightListenEventAccess() { _ = CGRequestListenEventAccess() }
  }
  static func eventMask(mouse: Bool, keyboard: Bool, paste: Bool) -> CGEventMask {
    var mask: CGEventMask = 0
    if mouse {
      for kind: CGEventType in [
        .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged, .leftMouseDown,
        .rightMouseDown, .otherMouseDown, .leftMouseUp, .rightMouseUp, .otherMouseUp, .scrollWheel,
      ] { mask |= 1 << kind.rawValue }
    }
    if keyboard {
      for kind: CGEventType in [.keyDown, .keyUp, .flagsChanged] { mask |= 1 << kind.rawValue }
    } else if paste { mask |= 1 << CGEventType.keyDown.rawValue }
    return mask
  }
  private func removeTap() {
    if let t = tap {
      CGEvent.tapEnable(tap: t, enable: false)
      CFMachPortInvalidate(t)
    }
    if let src = port { CFRunLoopRemoveSource(CFRunLoopGetMain(), src, .commonModes) }
    tap = nil
    port = nil
    tapMask = 0
  }
  func update(_ state: J, needPaste: Bool) {
    let l = state.o("layout")
    let send = state.b("can_capture") || windowsLogin?.observing == true
    let mouse = send && l.b("mouse"), keyboard = send && l.b("keys")
    let receive = state.b("can_receive")
    let capturing = mouse || keyboard
    let thumb = state.b("source") && l.b("mouse") && Self.canListen
      && (UserDefaults.standard.object(forKey:"mxThumbGestures") as? Bool ?? true)
    guard (capturing || receive || needPaste || thumb), Self.allowed(capture: capturing) else {
      stop()
      return
    }
    if (receiving && !receive) || (enabled && !capturing) { release() }
    enabled = capturing
    localBounds = mouse ? state.a("displays").map {
      CGRect(x: $0.n("x"), y: $0.n("y"), width: $0.n("w"), height: $0.n("h"))
    } : []
    receiving = receive
    gestures(thumb)
    if !mouse && (remote || hiddenDisplay != nil) { capture(false) }
    syncProtection()
    let mask = Self.eventMask(mouse: mouse, keyboard: keyboard, paste: needPaste && Self.canListen)
    // Reserve the escape chord through Carbon when we do not capture keys.
    // A collision with another hotkey must never expand the mouse mask.
    let emergencyReady = shortcut.set((receive || capturing) && !keyboard)
    if !emergencyReady { inputUnavailable() }
    if mask != tapMask { removeTap() }
    guard mask != 0 else { return }
    #if SW_INPUT_TEST
      tapMask = mask
    #else
      if let t = tap, CFMachPortIsValid(t), CGEvent.tapIsEnabled(tap: t) { return }
      removeTap()
      guard let t = CGEvent.tapCreate(
        tap: .cgSessionEventTap, place: .headInsertEventTap, options: .defaultTap,
        eventsOfInterest: mask, callback: hook, userInfo: Unmanaged.passUnretained(self).toOpaque()),
        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, t, 0)
      else {
        if capturing { stop(); inputUnavailable() }
        return
      }
      tap = t
      port = source
      tapMask = mask
      CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
      CGEvent.tapEnable(tap: t, enable: true)
    #endif
  }
  private func emergencyStop() {
    guard enabled || receiving else { return }
    stop()
    _ = sw_input(h, 4, 0, 0, 0, 0, 0, 0)
    emergency()
  }
  func recoverTap(userDisabled: Bool = false) {
    if userDisabled {
      // Respect a user-requested disable. Only a transient timeout may
      // restart a filter, and only while the application is still authorized.
      if enabled || receiving { emergencyStop() } else { stop() }
      return
    }
    guard Self.allowed(capture: enabled), !locked else {
      stop()
      permissionLost()
      return
    }
    // A timeout concerns the local hook. Receiving mouse events does not
    // depend on this hook, so leave an incoming drag and its focus intact.
    if let t = tap, CFMachPortIsValid(t) { CGEvent.tapEnable(tap: t, enable: true) }
    syncProtection()
    guard enabled else { return }
    release()
    DispatchQueue.main.async { [weak self] in
      guard let self, self.enabled else { return }
      _ = Native.send(self.h, ["op": "release"])
    }
  }
  private var secure: Bool {
    #if SW_INPUT_TEST
      return testSecure
    #else
      return IsSecureEventInputEnabled()
    #endif
  }
  private var locked: Bool {
    #if SW_INPUT_TEST
      return testLocked
    #else
      return DeskPower.sessionLocked()
    #endif
  }
  private func releaseKeys() {
    for c in pressed.sorted() { key(c, false, false) }
    pressed.removeAll()
    adapted.removeAll()
    physicalMods.removeAll()
  }
  // macOS may stop delivering key-up completely on entry to secure input.
  // Watch only while a key is held or protection is active. No idle polling.
  private func updateProtectionTimer() {
    guard protectedInput || windowsLogin?.active == true || !pressed.isEmpty || !sentKeys.isEmpty else {
      protectionTimer?.invalidate()
      protectionTimer = nil
      return
    }
    guard protectionTimer == nil else { return }
    let timer = Timer(timeInterval: 0.2, repeats: true) { [weak self] timer in
      guard let self else {
        timer.invalidate()
        return
      }
      if self.locked {
        self.stop()
        return
      }
      self.syncProtection()
    }
    timer.tolerance = 0.04
    protectionTimer = timer
    RunLoop.main.add(timer, forMode: .common)
  }
  @discardableResult func syncProtection() -> Bool {
    let next = secure
    if next != protectedInput {
      protectedInput = next
      if next {
        windowsLogin?.finish()
        gestureOrigin = nil
        // Never capture local typing during Secure Event Input.
        releaseKeys()
        for usage in sentKeys {
          _ = sw_input(h, 3, 0, 0, 0, 0, Int32(usage), 0)
        }
        sentKeys.removeAll()
      }
      if !next { releaseKeys() }
      board?.setInputProtection(next)
      updateProtectionTimer()
      protectionChanged(next)
    }
    return next
  }
  func stop(allowReleaseEvents: Bool = true) {
    windowsLogin?.finish()
    loginEscape = false
    gestures(false)
    loginActive = false
    enabled = false
    receiving = false
    removeTap()
    shortcut.set(false)
    previous = nil
    physicalMods.removeAll()
    mappedButtons.removeAll()
    release(allowEvents: allowReleaseEvents)
    protectionTimer?.invalidate()
    protectionTimer = nil
    if protectedInput {
      protectedInput = false
      board?.setInputProtection(false)
      protectionChanged(false)
    }
  }
  func intercept(_ kind: CGEventType, _ e: CGEvent) -> Bool {
    if e.getIntegerValueField(.eventSourceUserData) == signature { return false }
    let keyboard = kind == .keyDown || kind == .keyUp || kind == .flagsChanged
    guard enabled || keyboard else { return false }
    if windowsLogin?.active == true && locked { windowsLogin?.finish(); return false }
    #if !SW_INPUT_TEST
      // App-generated clicks or keystrokes must never be sent to a bonded
      // keyboard, even if they arrive while the user is signing in.
      if windowsLogin?.active == true && e.getIntegerValueField(.eventSourceUnixProcessID) != 0 { return false }
    #endif
    if keyboard && locked { return false }
    let protecting = syncProtection()
    if protecting && (keyboard || locked) { return false }
    func send(
      _ k: Int32, _ x: Double = 0, _ y: Double = 0, _ dx: Double = 0, _ dy: Double = 0,
      _ code: Int = 0, _ down: Bool = false
    ) -> Bool {
      sw_input(h, k, x, y, dx, dy, Int32(code), down ? 1 : 0) != 0
    }
    if keyboard {
      let key = Int(e.getIntegerValueField(.keyboardEventKeycode))
      if enabled && kind == .keyDown && key == 53 && e.flags.contains([.maskControl, .maskAlternate]) {
        emergencyStop()
        return true
      }
      if key == 53 && kind == .keyUp && loginEscape { loginEscape = false; return true }
      if let login = windowsLogin, login.active {
        if key == 53 && kind == .keyDown {
          loginEscape = true; login.finish(); return true
        }
        guard let usage = macToHID[key] else { return true }
        if kind == .flagsChanged {
          if usage == 57 { login.key(usage,down:true); login.key(usage,down:false) }
          else if let flag = modifierFlags[usage] {
            let down = e.flags.contains(flag) && !loginHeld.contains(usage)
            if down { loginHeld.insert(usage) } else { loginHeld.remove(usage) }
            login.key(usage,down:down)
          }
        } else if e.getIntegerValueField(.keyboardEventAutorepeat) == 0 {
          login.key(usage,down:kind == .keyDown)
        }
        return true
      }
      if kind == .keyDown && key == 9
        && e.flags.intersection([.maskCommand, .maskAlternate, .maskControl, .maskShift])
          == .maskCommand
        && !remote && board?.pasteIfFinder() == true
      {
        return true
      }
      guard enabled, let usage = macToHID[key] else { return false }
      var down = kind == .keyDown
      if kind == .flagsChanged {
        if usage == 57 {
          _ = send(3, 0, 0, 0, 0, usage, true)
          return send(3, 0, 0, 0, 0, usage, false)
        }
        guard let flag = modifierFlags[usage] else { return false }
        down = e.flags.contains(flag) && !physicalMods.contains(usage)
        if down { physicalMods.insert(usage) } else { physicalMods.remove(usage) }
      }
      let forwarded = send(3, 0, 0, 0, 0, usage, down)
      if down && forwarded { sentKeys.insert(usage) }
      if !down { sentKeys.remove(usage) }
      updateProtectionTimer()
      return forwarded
    }
    guard enabled else { return false }
    switch kind {
    case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
      let point = e.location
      let reported = CGVector(dx:e.getDoubleValueField(.mouseEventDeltaX),
                              dy:e.getDoubleValueField(.mouseEventDeltaY))
      // Quartz already applies the system pointer speed to these fields.
      // During capture, its absolute position can be pinned, clipped or one
      // event behind. Never move the hidden pointer to manufacture travel.
      if let login = windowsLogin, login.active {
        login.move(reported.dx,reported.dy)
        return true
      }
      if remote || relativePending {
        awayPoint = point
        let consumed = send(5, 0, 0, reported.dx, reported.dy)
        if !consumed { relativePending = false }
        return consumed
      }
      let origin = previous ?? CGEvent(source: nil)?.location ?? point
      var delta = reported
      var hardware = CGVector.zero
      let wasPinned = recentWarp?.pinned == true
      if var warp = recentWarp {
        let now = DispatchTime.now().uptimeNanoseconds
        let expired = warp.expired(now)
        // A sample queued before the return belongs to the old screen.
        if warp.predates(e.timestamp,now:now) { return true }
        // Even after a pause on the landing, the first new report
        // may contain the warp. Only its directional evidence survives a
        // pause, not the short-lived absolute coordinate filter.
        hardware = CGVector(dx:e.getDoubleValueField(.eventUnacceleratedPointerMovementX),
                            dy:e.getDoubleValueField(.eventUnacceleratedPointerMovementY))
        warp.trackLanding(point, from:origin, reported:reported, hardware:hardware)
        let corrected = warp.compensate(reported, at:point, from:origin)
        recentWarp = expired && !warp.pinned ? nil : warp
        if corrected != reported && (!expired || warp.pinned || (point == origin && corrected == .zero)) {
          delta = corrected
          if delta == .zero && point == origin && hardware == .zero { return true }
        }
      }
      let motion = PointerStep(from:origin, to:point, reported:delta,
                               afterWarp:recentWarp != nil || wasPinned, displays:localBounds,
                               hardware:hardware, original:reported, pinned:recentWarp?.pinned == true)
      if loginCooldown > 0 {
        if DispatchTime.now().uptimeNanoseconds < loginCooldown { previous = point; return false }
        loginCooldown = 0
      }
      if let login = windowsLogin, login.observing, !protecting, kind == .mouseMoved,
        let local = localBounds.first(where:{ $0.contains(origin) }) {
        if local.insetBy(dx:8,dy:8).contains(origin) { login.interior() }
        if login.armed, !local.contains(CGPoint(x:origin.x + motion.dx,y:origin.y + motion.dy)),
          canStartLogin(e),
          Native.send(h,["op":"windows_login_edge","id":login.peer,"x":origin.x,"y":origin.y,
                         "dx":motion.dx,"dy":motion.dy]).b("hit"), login.enter() {
          board?.setInputProtection(true)
          gestureOrigin = nil
          capture(true)
          updateProtectionTimer()
          login.move(motion.dx,motion.dy)
          return true
        }
      }
      let consume = send(0, origin.x, origin.y, motion.dx, motion.dy)
      if consume {
        relativePending = true
        awayPoint = point
        recentWarp = nil
      } else {
        previous = motion.position
        if point != motion.position { e.location = motion.position }
        // Keep the event seen by local apps consistent with the correction,
        // leaving unrelated axes and ordinary local input untouched.
        if delta.dx != reported.dx || hardware.dx * reported.dx < 0
            || (recentWarp?.pinned == true && motion.dx != reported.dx) {
          e.setDoubleValueField(.mouseEventDeltaX, value:motion.dx)
        }
        if delta.dy != reported.dy || hardware.dy * reported.dy < 0
            || (recentWarp?.pinned == true && motion.dy != reported.dy) {
          e.setDoubleValueField(.mouseEventDeltaY, value:motion.dy)
        }
      }
      return consume
    case .scrollWheel:
      let smooth = e.getIntegerValueField(.scrollWheelEventIsContinuous) != 0
      let x = e.getDoubleValueField(
        smooth ? .scrollWheelEventPointDeltaAxis2 : .scrollWheelEventDeltaAxis2)
      let y = e.getDoubleValueField(
        smooth ? .scrollWheelEventPointDeltaAxis1 : .scrollWheelEventDeltaAxis1)
      if let login = windowsLogin, login.active { login.scroll(smooth ? y / 12 : y); return true }
      return send(2, 0, 0, smooth ? x / 12 : x, smooth ? y / 12 : y)
    case .leftMouseDown, .rightMouseDown, .otherMouseDown, .leftMouseUp, .rightMouseUp,
      .otherMouseUp:
      let code = Int(e.getIntegerValueField(.mouseEventButtonNumber)) + 1
      let down = kind == .leftMouseDown || kind == .rightMouseDown || kind == .otherMouseDown
      if let login = windowsLogin, login.active { login.button(code,down:down); return true }
      if !(1...5).contains(code) { return false }
      if code == 4 || code == 5 {
        if !down && mappedButtons.remove(code) != nil { return true }
        if protecting && down {
          if remote { mappedButtons.insert(code) }
          return remote
        }
        let action = UserDefaults.standard.integer(forKey: "side\(code)")
        if down && action != 0 && (remote || action == 15 || action == 16)
          && send(6, 0, 0, 0, 0, action, true)
        {
          mappedButtons.insert(code)
          return true
        }
      }
      let consumed = send(1, 0, 0, 0, 0, code, down)
      return consumed
    default: return false
    }
  }
  private func canStartLogin(_ e: CGEvent) -> Bool {
    guard physicalMods.isEmpty, sentKeys.isEmpty, mappedButtons.isEmpty, !locked,
      e.flags.intersection([.maskControl,.maskShift,.maskAlternate,.maskCommand]).isEmpty else { return false }
    #if SW_INPUT_TEST
      return true
    #else
      // Do not split a local drag or a key already held before crossing.
      guard NSEvent.pressedMouseButtons == 0, e.getIntegerValueField(.eventSourceUnixProcessID) == 0 else { return false }
      return !(0..<128).contains { CGEventSource.keyState(.hidSystemState,key:CGKeyCode($0)) }
    #endif
  }
  func capture(_ enabled: Bool) {
    if !enabled && windowsLogin?.active == true { windowsLogin?.finish(); return }
    if enabled && !self.enabled { return }
    let changed = remote != enabled
    if changed { gestureOrigin = nil }
    remote = enabled
    relativePending = false
    if changed || !enabled { recentWarp = nil }
    if enabled && hiddenDisplay == nil {
      let id = CGMainDisplayID()
      #if SW_INPUT_TEST
        hiddenDisplay = id
        testHideCount += 1
        testAssociations += 1
      #else
        BackgroundCursor.prepare()
        if CGDisplayHideCursor(id) == .success {
          hiddenDisplay = id
          CGAssociateMouseAndMouseCursorPosition(1)
        }
      #endif
    } else if !enabled, let id = hiddenDisplay {
      // Balance only this process's successful hide. Never adjust another
      // application's cursor count or force a cursor visible on every move.
      #if SW_INPUT_TEST
        testShowCount += 1
        testAssociations += 1
        hiddenDisplay = nil
      #else
        if CGDisplayShowCursor(id) == .success {
          hiddenDisplay = nil
          CGAssociateMouseAndMouseCursorPosition(1)
        }
      #endif
    }
    if !enabled {
      previous = nil
      awayPoint = nil
    }
  }
  // AppKit delivers copies after dispatch. These monitors never return nil,
  // modify a click or inspect keys. They exist only during a peer's control.
  private func observeLocalClicks() {
    guard !watchingPeer else { return }
    watchingPeer = true
    #if !SW_INPUT_TEST
      let mask: NSEvent.EventTypeMask = [.leftMouseDown, .rightMouseDown, .otherMouseDown]
      globalClick = NSEvent.addGlobalMonitorForEvents(matching: mask) { [weak self] event in
        self?.localClickReceived(event.cgEvent)
      }
      localClick = NSEvent.addLocalMonitorForEvents(matching: mask) { [weak self] event in
        self?.localClickReceived(event.cgEvent)
        return event
      }
    #endif
  }
  private func stopObservingClicks() {
    watchingPeer = false
    if let globalClick { NSEvent.removeMonitor(globalClick) }
    if let localClick { NSEvent.removeMonitor(localClick) }
    globalClick = nil
    localClick = nil
  }
  func localClickReceived(_ e: CGEvent?) {
    guard watchingPeer, receiving, !locked, let e,
      [.leftMouseDown, .rightMouseDown, .otherMouseDown].contains(e.type),
      e.getIntegerValueField(.eventSourceUserData) != signature,
      e.getIntegerValueField(.eventSourceUnixProcessID) != Int64(getpid()) else { return }
    pointer = e.location
    stop()
    localControl()
  }
  private func post(_ e: CGEvent?) {
    guard let e else { return }
    e.setIntegerValueField(.eventSourceUserData, value: signature)
    #if SW_INPUT_TEST
      testEvents.append(e)
    #else
      e.post(tap: .cghidEventTap)
    #endif
  }
  func move(_ v: J) {
    guard !locked else { return }
    pointer = CGPoint(x: v.n("x"), y: v.n("y"))
    if v.b("warp") {
      // Position the hidden cursor first. Releasing it before the warp can
      // reveal the old edge and admit a new crossing between two callbacks.
      let returning = remote || relativePending || hiddenDisplay != nil
      if returning { returnSource?.localEventsSuppressionInterval = 0 }
      // Use the last observed hidden point, never the old local edge.
      // Query the live cursor only for a warp, not on every motion.
      #if SW_INPUT_TEST
        let oldPoint = returning ? (testLivePosition ?? awayPoint) : nil
        testWarpCount += 1
        let moved = testWarpSucceeds
      #else
        let oldPoint = returning ? (CGEvent(source:nil)?.location ?? awayPoint) : nil
        let moved = CGWarpMouseCursorPosition(pointer) == .success
      #endif
      let stamp = DispatchTime.now().uptimeNanoseconds
      let queued = awayPoint
      if returning { capture(false) }
      previous = moved ? pointer : nil
      relativePending = false
      recentWarp = moved ? PointerWarp(from:oldPoint, queued:queued, to:pointer, stamp:stamp) : nil
      lastMotion = nil
    } else if receiving {
      observeLocalClicks()
      syncProtection()
      if remote || hiddenDisplay != nil { capture(false) }
      let type: CGEventType =
        buttons.contains(1)
        ? .leftMouseDragged
        : buttons.contains(2)
          ? .rightMouseDragged : buttons.isEmpty ? .mouseMoved : .otherMouseDragged
      let held = buttons.min() ?? 1
      let button = CGMouseButton(rawValue: UInt32(held - 1)) ?? .left
      let mouse = CGEvent(
        mouseEventSource: posting, mouseType: type, mouseCursorPosition: pointer, mouseButton: button)
      mouse?.flags = flags()
      mouse?.setIntegerValueField(.mouseEventClickState, value: clickCounts[held] ?? 0)
      if let number = mouseNumbers[held] { mouse?.setIntegerValueField(.mouseEventNumber, value: number) }
      if let last = lastMotion {
        mouse?.setDoubleValueField(.mouseEventDeltaX, value: pointer.x - last.x)
        mouse?.setDoubleValueField(.mouseEventDeltaY, value: pointer.y - last.y)
      }
      lastMotion = pointer
      post(mouse)
    }
  }
  private func flags() -> CGEventFlags {
    var f: CGEventFlags = []
    for key in pressed { if let flag = modifierFlags[key] { f.insert(flag) } }
    return f
  }
  private func key(_ code: Int, _ down: Bool, _ adapt: Bool) {
    guard let mac = hidToMac[code] else { return }
    guard down || pressed.contains(code) else { return }
    let repeatKey = pressed.contains(code) && down
    if down { pressed.insert(code) } else { pressed.remove(code) }
    var f = flags()
    if down && adapt && [4, 6, 25, 27, 28, 29].contains(code) && f.contains(.maskControl)
      && !f.contains(.maskAlternate)
    {
      let pid = NSWorkspace.shared.frontmostApplication?.bundleIdentifier?.lowercased() ?? ""
      let terminal = ["terminal", "iterm", "wezterm", "ghostty", "alacritty", "kitty"].contains {
        pid.contains($0)
      }
      if !terminal { adapted.insert(code) }
    }
    if adapted.contains(code) {
      f.remove(.maskControl)
      f.insert(.maskCommand)
    }
    if !down { adapted.remove(code) }
    if code == 25 && down && f.contains(.maskCommand) && board?.pasteIfFinder() == true { return }
    let event = CGEvent(keyboardEventSource: posting, virtualKey: CGKeyCode(mac), keyDown: down)
    event?.flags = f
    if modifierFlags[code] != nil { event?.type = .flagsChanged }
    event?.setIntegerValueField(.keyboardEventAutorepeat, value: repeatKey ? 1 : 0)
    post(event)
  }
  private func button(_ code: Int, _ down: Bool) {
    guard (1...5).contains(code), let b = CGMouseButton(rawValue: UInt32(code - 1)) else { return }
    if down {
      guard buttons.insert(code).inserted else { return }
      // Deskflow #9991: on macOS 27 a click and the associated drag need a
      // common event number. Track each button separately for overlapping holds.
      if #available(macOS 27, *) {
        let physical = [CGEventType.leftMouseDown, .rightMouseDown, .otherMouseDown]
          .reduce(Int64(0)) { $0 + Int64(CGEventSource.counterForEventType(.hidSystemState, eventType: $1)) }
        nextMouseNumber = max(nextMouseNumber, physical) + 1
        mouseNumbers[code] = nextMouseNumber
      }
      #if SW_INPUT_TEST
        let now = testNow
      #else
        let now = ProcessInfo.processInfo.systemUptime
      #endif
      var count: Int64 = 1
      if let last = lastClick, last.code == code, now >= last.time,
        now - last.time <= NSEvent.doubleClickInterval,
        abs(last.point.x - pointer.x) <= 1, abs(last.point.y - pointer.y) <= 1
      {
        count = last.count + 1
      }
      lastClick = (code, pointer, now, count)
      clickCounts[code] = count
    } else if buttons.remove(code) == nil {
      return
    }
    let t: CGEventType =
      code == 1
      ? (down ? .leftMouseDown : .leftMouseUp)
      : code == 2
        ? (down ? .rightMouseDown : .rightMouseUp) : (down ? .otherMouseDown : .otherMouseUp)
    let e = CGEvent(
      mouseEventSource: posting, mouseType: t, mouseCursorPosition: pointer, mouseButton: b)
    e?.flags = flags()
    e?.setIntegerValueField(.mouseEventButtonNumber, value: Int64(code - 1))
    e?.setIntegerValueField(.mouseEventClickState, value: clickCounts[code] ?? 1)
    if let number = mouseNumbers[code] { e?.setIntegerValueField(.mouseEventNumber, value: number) }
    if !down {
      clickCounts.removeValue(forKey: code)
      mouseNumbers.removeValue(forKey: code)
    }
    post(e)
  }
  func apply(_ v: J) {
    guard receiving, !locked else { return }
    observeLocalClicks()
    let action = v.s("action")
    if syncProtection() {
      if action == "key" && v.b("manual_key") && v.s("os") == "Windows" {
        manualKey(v)
        return
      }
      guard action == "scroll" || action == "button" else { return }
      if action == "button" && v.i("code") > 3 && v.b("down") { return }
    }
    switch action {
    case "button": button(v.i("code"), v.b("down"))
    case "key":
      key(v.i("code"), v.b("down"), v.b("adapt") && v.s("os") != "macOS")
      updateProtectionTimer()
    case "scroll":
      func signed(_ n: Double) -> Int32 { Int32(min(5000, max(-5000, (n * 12).rounded()))) }
      let e = CGEvent(
        scrollWheelEvent2Source: posting, units: .pixel, wheelCount: 2, wheel1: signed(v.n("dy")),
        wheel2: signed(v.n("dx")), wheel3: 0)
      e?.flags = flags()
      post(e)
    default: break
    }
  }
  // Input Leap uses the HID event tap to deliver events to a receiving Mac.
  // Use that same PostEventAccess path without installing a keyboard tap,
  // inspecting the password field, adapting shortcuts, or touching pasteboard.
  private func manualKey(_ event: J) {
    let code = event.i("code")
    switch code {
    case 4...56, 76, 79...82, 84...99, 225, 226, 229, 230: key(code,event.b("down"),false)
    default: break
    }
  }
  func manualLogin(_ event: J) {
    guard event.b("login"), !enabled, !receiving, Self.permitted else { return }
    #if SW_INPUT_TEST
      guard testLocked else { return }
    #else
      guard DeskPower.signedInLockScreen() else { return }
    #endif
    loginActive = true
    if event.s("kind") == "motion" && !event.b("warp") {
      pointer = CGPoint(x:event.n("x"),y:event.n("y"))
      let e = CGEvent(mouseEventSource:posting,mouseType:buttons.contains(1) ? .leftMouseDragged : .mouseMoved,
                      mouseCursorPosition:pointer,mouseButton:.left)
      e?.flags = flags()
      if let number = mouseNumbers[1] {
        e?.setIntegerValueField(.mouseEventNumber, value: number)
        e?.setIntegerValueField(.mouseEventClickState, value: clickCounts[1] ?? 1)
      }
      post(e)
    } else if event.s("kind") == "input" {
      let code = event.i("code")
      switch event.s("action") {
      case "button" where code == 1: button(code,event.b("down"))
      case "key": manualKey(event)
      default: break
      }
    }
  }
  func endLogin() {
    guard loginActive else { return }
    #if SW_INPUT_TEST
      let onLockScreen = testLocked
    #else
      let onLockScreen = DeskPower.signedInLockScreen()
    #endif
    if onLockScreen {
      if buttons.contains(1) { button(1,false) }
      releaseKeys()
    }
    loginActive = false
    release(allowEvents:false)
  }
  func release(allowEvents: Bool = true) {
    gestureOrigin = nil
    stopObservingClicks()
    if allowEvents && (!buttons.isEmpty || !pressed.isEmpty) && !locked {
      for c in buttons.sorted() { button(c, false) }
      releaseKeys()
    } else {
      pressed.removeAll()
      adapted.removeAll()
      physicalMods.removeAll()
    }
    sentKeys.removeAll()
    buttons.removeAll()
    lastClick = nil
    lastMotion = nil
    clickCounts.removeAll()
    mouseNumbers.removeAll()
    mappedButtons.removeAll()
    updateProtectionTimer()
    capture(false)
  }
}
