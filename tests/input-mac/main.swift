import AppKit
import CoreGraphics
import Foundation
import LocalAuthentication
import Security

// The test build intercepts posting, warp, hide and show inside InputBridge.
// No event tap, global pasteboard, real input or local device profile is used.
_ = NSApplication.shared
NSApp.setActivationPolicy(.prohibited)
let folder = FileManager.default.temporaryDirectory.appendingPathComponent(
  "SW-input-" + UUID().uuidString)
let fixture = Native.send(0, ["op": "idle_fixture", "dir": folder.path])
guard let handles = fixture["handles"] as? [NSNumber], handles.count == 3 else {
  fatalError("Missing loopback fixture")
}
let source = handles[0].uint64Value
let destination = handles[1].uint64Value
let isolated = NSPasteboard.withUniqueName()
defer {
  isolated.releaseGlobally()
  for h in handles { _ = Native.send(h.uint64Value, ["op": "close"]) }
  try? FileManager.default.removeItem(at: folder)
}
func state(_ h: UInt64) -> J { Native.send(h, ["op": "state"]) }
func check(_ ok: @autoclosure () -> Bool, _ name: String, line: UInt = #line) {
  if !ok() {
    print("FAIL input line \(line) · \(name)")
    fflush(stdout)
    exit(1)
  }
}
func run(_ seconds: Double) { RunLoop.main.run(until: Date(timeIntervalSinceNow: seconds)) }
var emergency = 0
let receiver = InputBridge(destination) { emergency += 1 }
let board = ClipboardBridge(destination, pasteboard: isolated)
receiver.board = board
receiver.testMode(receiver: true)
var changes = [Bool]()
receiver.protectionChanged = { changes.append($0) }
func button(_ code: Int, _ down: Bool) {
  receiver.apply(["action": "button", "code": code, "down": down])
}
func key(_ code: Int, _ down: Bool) {
  receiver.apply(["action": "key", "code": code, "down": down])
}
func move(_ x: Int, _ y: Int) { receiver.move(["x": x, "y": y]) }
func scroll() { receiver.apply(["action": "scroll", "dx": 2, "dy": -3]) }
func types() -> [CGEventType] { receiver.testEvents.map(\.type) }
func clear() { receiver.testEvents.removeAll() }
func clickCounts() -> [Int64] {
  receiver.testEvents.map { $0.getIntegerValueField(.mouseEventClickState) }
}
check(!receiver.testWatching, "no idle timer")
move(120, 160)
key(225, true)
check(receiver.testWatching, "held modifier is guarded")
button(1, true)
check(types() == [.mouseMoved, .flagsChanged, .leftMouseDown], "initial selection")
check(receiver.testEvents.last!.flags.contains(.maskShift), "modifier accompanies click")
clear()
receiver.testSecure = true
run(0.45)
check(changes == [true] && types() == [.flagsChanged], "release even with silent local keyboard")
check(!receiver.testEvents[0].flags.contains(.maskShift), "released modifier")
clear()
key(4, true)
key(4, false)
key(225, false)
button(4, true)
button(4, false)
check(types().isEmpty, "protected keyboard and side actions are not posted")
for (usage,allowed) in [(4,true),(227,true),(6,false)] {
  for down in [true,false] {
    receiver.apply(["action":"key","os":"Windows","code":usage,"down":down,"manual_key":allowed])
  }
}
check(types() == [.keyDown,.keyUp], "secure manual typing only, no command or shortcut")
clear()
receiver.recoverTap()
move(125, 158)
button(1, false)
button(1, false)
scroll()
button(2, true)
button(2, false)
button(3, true)
button(3, false)
check(
  types() == [
    .leftMouseDragged, .leftMouseUp, .scrollWheel, .rightMouseDown,
    .rightMouseUp, .otherMouseDown, .otherMouseUp,
  ], "secure drag, up, scroll, secondary clicks")
check(
  receiver.testEvents[0].getDoubleValueField(.mouseEventDeltaX) == 5
    && receiver.testEvents[0].getDoubleValueField(.mouseEventDeltaY) == -2, "relative motion")
check(
  receiver.testEvents[2].getIntegerValueField(.scrollWheelEventPointDeltaAxis2) != 0,
  "horizontal wheel")
check(receiver.testEvents.allSatisfy { !$0.flags.contains(.maskShift) }, "no stale modifiers")
receiver.testSecure = false
run(0.45)
check(changes == [true, false] && !receiver.testWatching, "automatic exit from protection")
clear()
key(4, false)
key(5, true)
key(5, false)
check(types() == [.keyDown, .keyUp], "no orphan release or replay")
check(emergency == 0 && state(destination).b("active"), "tap recovery preserves the receiver")
print(
  "PASS secure entry during drag, silent key release, side actions, wheel, tap recovery and exit")

receiver.release()
clear()
move(12, 13)
button(1, true)
button(1, true)
button(1, false)
receiver.testNow += NSEvent.doubleClickInterval / 2
button(1, true)
move(13, 14)
button(1, false)
check(clickCounts() == [0, 1, 1, 2, 2, 2], "double click and drag counts")
move(180, 60)
button(1, true)
button(1, false)
check(clickCounts().suffix(2) == [1, 1], "movement resets double click")
receiver.testNow += NSEvent.doubleClickInterval + 0.1
button(1, true)
button(1, false)
check(clickCounts().suffix(2) == [1, 1], "time resets double click")
button(2, true)
button(2, false)
check(clickCounts().suffix(2) == [1, 1], "different buttons do not combine")
receiver.testSecure = true
button(1, true)
receiver.release()
check(types().suffix(2) == [.leftMouseDown, .leftMouseUp], "disconnect releases protected drag")
receiver.testSecure = false
receiver.syncProtection()
for protected in [false, true] {
  receiver.testMode(receiver: true)
  button(1, true)
  key(224, true)
  clear()
  receiver.testLocked = true
  receiver.testSecure = protected
  button(1, false)
  move(90, 70)
  receiver.move(["warp": true, "x": 1, "y": 2])
  scroll()
  key(5, true)
  receiver.stop()
  check(types().isEmpty && receiver.testWarpCount == 0, "lock blocks even queued cleanup")
  check(!receiver.testWatching, "lock stops polling")
  receiver.testLocked = false
  receiver.testSecure = false
}
receiver.testMode(receiver: true)
move(90, 70)
check(types() == [.mouseMoved] && receiver.testEvents[0].flags.isEmpty, "clean unlock")
print("PASS click counts, duplicate transitions, disconnect, lock with and without secure input")

// Decode only the Bluetooth gesture control, with all other controls untouched.
do {
  var decoder = MasterGesture()
  var report: [UInt8] = [0x11,0xff,9,0] + Array(repeating:0,count:16)
  func decode() -> MasterGesture.Phase? {
    report.withUnsafeBufferPointer { decoder.accept($0,feature:9) }
  }
  report[3]=0x2d; report[5]=0xc3
  check(report.withUnsafeBufferPointer { MasterGesturePort.available($0,feature:9) }, "unclaimed gesture")
  for i in [1,2,3,5,6,7,8] {
    report[i] ^= 1
    check(!report.withUnsafeBufferPointer { MasterGesturePort.available($0,feature:9) }, "foreign or mapped thumb control")
    report[i] ^= 1
  }
  report[3]=0
  for control: UInt8 in [0x53,0x56] {
    report[5]=control
    check(decode()==nil,"never take the two small buttons")
  }
  for (dx,dy,expected) in [(2,-6,8),(-100,0,15),(100,0,16),(0,-95,9),(1,120,10)] {
    report[3]=0; report[5]=0xc3
    check(decode() == .began && decode() == nil,"one thumb down")
    report[3]=16
    for (offset,d) in [(4,dx),(6,dy)] {
      report[offset]=UInt8(truncatingIfNeeded:d >> 8)
      report[offset+1]=UInt8(truncatingIfNeeded:d)
    }
    check(decode()==nil,"no gesture while held")
    report[3]=0
    for i in 4...11 { report[i]=0 }
    check(decode() == .ended(expected) && decode() == nil,"one mapped gesture on release")
  }
  print("PASS MX 3S gesture tap, four directions, signed motion, duplicates, other buttons and existing diversions")
}
do {
  let display = CGRect(x:-1600,y:-320,width:1600,height:1000)
  let middle = CGPoint(x:-800,y:180)
  var shift = PointerWarp(from:CGPoint(x:-813,y:571),to:middle,stamp:1_000_000_000)
  check(shift.predates(999_999_999,now:1_150_000_000) && !shift.predates(0,now:1_010_000_000)
        && !shift.predates(1_000_000_000,now:1_010_000_000)
        && !shift.predates(999_999_999,now:1_500_000_001)
        && !shift.expired(1_001_000_000) && shift.expired(1_150_000_000),
        "timestamp guard has a bound and accepts unknown clocks")
  let mixed = shift.compensate(CGVector(dx:15,dy:-386),
                               at:CGPoint(x:-793,y:198),from:middle)
  check(mixed == CGVector(dx:2,dy:5), "warp with simultaneous accelerated physical movement")
  var reversal = PointerWarp(from:CGPoint(x:-813,y:571),to:middle,stamp:1_000_000_000)
  let reverse = reversal.compensate(CGVector(dx:-22,dy:101),
                                 at:CGPoint(x:-844,y:281),from:middle)
  check(reverse == CGVector(dx:-22,dy:101), "a real reversal is not the warp")
  var clipped = PointerWarp(from:CGPoint(x:-800,y:200),to:CGPoint(x:-800,y:-319),stamp:100)
  check(clipped.compensate(CGVector(dx:0,dy:-35),at:CGPoint(x:-800,y:-320),
                           from:CGPoint(x:-800,y:-319)).dy == -35,
        "actual movement beyond the last pixel remains intact")
  for direction in -1...1 {
    for vertical in -1...1 where direction != 0 || vertical != 0 {
      for speed in [0.25,0.75,1.0,1.25,2.0,4.0,6.0,8.0] {
        let dx = CGFloat(direction * 5), dy = CGFloat(vertical * 7)
        let p = CGPoint(x:middle.x+dx*speed, y:middle.y+dy*speed)
        let move = PointerStep(from:middle,to:p,reported:CGVector(dx:dx,dy:dy),
                               afterWarp:false,displays:[display])
        check(move.dx == dx*speed && move.dy == dy*speed && move.position == p,
              "all eight directions preserve the Mac movement and fractional precision")
      }
    }
  }
  print("PASS 64 fractional and accelerated vectors, simultaneous warp, clipped reverse and expiry")
  // At the end of a diagonal, one axis can reverse before the other.
  // The unchanged landing must not win over a genuine reverse or a stop.
  var tracked = 0
  for vertical in [false,true] {
    for sign: CGFloat in [-1,1] {
      for inset: CGFloat in [1,9,52] {
        let landing = vertical
          ? CGPoint(x:display.midX, y:sign > 0 ? display.minY + inset : display.maxY - 1 - inset)
          : CGPoint(x:sign > 0 ? display.minX + inset : display.maxX - 1 - inset,y:display.midY)
        var warp = PointerWarp(from:middle,to:landing,stamp:1_000_000_000)
        var last = landing
        for i in 0..<64 {
          let speed: CGFloat = i < 24 ? 8 : i < 44 ? 0 : -7
          let raw: CGFloat = speed == 0 ? 0 : speed > 0 ? 4 : -3
          let delta = vertical ? CGVector(dx:1,dy:sign*speed) : CGVector(dx:sign*speed,dy:1)
          let device = vertical ? CGVector(dx:1,dy:sign*raw) : CGVector(dx:sign*raw,dy:1)
          let now = UInt64(1_000_000_000 + i * 7_000_000)
          warp.trackLanding(landing,from:last,reported:delta,hardware:device)
          let step = PointerStep(from:last,to:landing,reported:delta,afterWarp:!warp.expired(now),
                                 displays:[display],hardware:device,pinned:warp.pinned)
          check(warp.pinned && step.position == CGPoint(x:last.x+delta.dx,y:last.y+delta.dy),
                "pinned diagonal, stop or intentional reversal lost a system delta")
          last = step.position
          tracked += 1
        }
        warp.trackLanding(last,from:last,reported:.zero,hardware:.zero)
        check(!warp.pinned,"a genuine location must exit the pinned state immediately")
      }
    }
  }
  check(tracked == 768,"all four edges and multiple landing depths")
  print("PASS 768 clipped diagonal, stop, and intentional reversal reports through coordinate recovery")

  for observed in [-1,0,1] {
    let old = CGPoint(x:-920,y:-300)
    var w = PointerWarp(from:old,to:middle,stamp:1)
    let relative = CGVector(dx:-1,dy:CGFloat(observed))
    check(w.compensate(relative,at:old,from:middle) == relative,
          "receiving the old absolute position must not invent a large movement")
  }
  // A small component of an oblique warp can be cancelled or reversed by a
  // real motion in the same event. Also test the same flick without a warp.
  for (jx,jy) in [(-419,-25),(-120,-3),(13,-391),(3,120),(419,25)] {
    for (x,y) in [(-16,16),(-16,1),(-16,0),(-12,8),(16,-1),(16,-16)] {
      for gain: CGFloat in [0.25,1,4,8] {
        let old = CGPoint(x:middle.x-CGFloat(jx),y:middle.y-CGFloat(jy))
        let moved = CGPoint(x:middle.x+CGFloat(x)*gain,y:middle.y+CGFloat(y)*gain)
        for echo in [false,true] {
          var w = PointerWarp(from:old,to:middle,stamp:1)
          let event = CGVector(dx:CGFloat(echo ? jx+x:x),dy:CGFloat(echo ? jy+y:y))
          let d = w.compensate(event,at:moved,from:middle)
          let m = PointerStep(from:middle,to:moved,reported:d,afterWarp:true,displays:[display])
          check(m.dx == CGFloat(x)*gain && m.dy == CGFloat(y)*gain,
                "diagonal motion keeps both axes with or without an overlapping warp")
        }
      }
    }
  }
  print("PASS stale point and 240 mixed diagonal movements with and without warp displacement")

  for vertical in [false,true] {
    for sign: CGFloat in [-1,1] {
      func vector(_ v: CGFloat) -> CGVector {
        vertical ? CGVector(dx:5,dy:sign*v) : CGVector(dx:sign*v,dy:5)
      }
      for offset: CGFloat in [0,-1,12,350] {
        let distance = vector(offset)
        let location = CGPoint(x:middle.x+distance.dx,y:middle.y+distance.dy)
        let incoming = vector(-380)
        let step = PointerStep(from:middle,to:location,reported:incoming,afterWarp:true,
                               displays:[display],hardware:vector(6),original:incoming)
        let expected = vector(offset == 12 ? 12 : 6)
        check(step.dx == expected.dx && step.dy == expected.dy
              && step.position == CGPoint(x:middle.x+expected.dx,y:middle.y+expected.dy),
              "no wrong-way or overshooting movement on any return edge")
      }
    }
  }
  print("PASS all four return directions keep coherent acceleration and reject stale positions")

}
let sender = InputBridge(source) { emergency += 1 }
sender.testMode(source: true)
for _ in 0..<100 {
  sender.capture(true)
  sender.capture(true)
  sender.move(["warp": true, "x": 13, "y": 14])
  sender.release()
}
check(
  sender.testHideCount == 100 && sender.testShowCount == 100
    && sender.testAssociations == 200 && sender.testWarpCount == 100, "balanced cursor transitions")
sender.capture(true)
sender.recoverTap()
run(0.08)
check(
  sender.testHideCount == sender.testShowCount && state(source).b("active") && emergency == 0,
  "source timeout releases without persistent pause")
print("PASS 100 cursor round trips, warp, balanced show/hide and source timeout")

// Put the Windows fixture immediately to the right of the source and
// exercise the real Rust router and ordered channel with fabricated events.
let desk = state(source)
sender.update(desk, needPaste:false)
let from = desk.s("id")
let to = state(destination).s("id")
let screens = desk.o("layout").a("screens")
let ordered = screens.sorted {
  func rank(_ p: J) -> Int { p.s("node") == from ? 0 : p.s("node") == to ? 1 + p.i("id") : 4 }
  return rank($0) < rank($1)
}
var nextX = 0
let row: [J] = ordered.map {
  var screen = $0
  screen["x"] = nextX
  screen["y"] = 0
  nextX += screen.i("w")
  return screen
}
func until(_ name: String, _ test: () -> Bool) {
  let limit = Date(timeIntervalSinceNow: 3)
  while Date() < limit {
    if test() { return }
    run(0.01)
  }
  check(false, name)
}
// The receiver may have the new layout before the source has processed
// its acknowledgement. Wait for actual bidirectional readiness, just as
// the app does, and keep the same bounded timeout for every layout change.
func waitForLayout(_ name: String) {
  let epoch = state(source).o("layout").s("epoch")
  until(name) {
    let target = state(destination)
    guard target.o("layout").s("epoch") == epoch && target.b("can_receive") else { return false }
    let current = state(source)
    return current.b("can_capture") && current.o("layout").s("epoch") == epoch
      && current.a("devices").contains { $0.s("id") == to && $0.b("ready") }
  }
}
func expectReturn(_ y: Double, x: Double? = nil) {
  var paired = false
  while let raw = sw_wait(source, 0) {
    let event = Native.decode(raw)
    if event.s("kind") != "capture" || event.b("enabled") { continue }
    let pair = Store.returnEvents(event) { Native.decode(sw_wait(source, 2)) }
    check(pair.1 == nil && pair.0.b("warp") && pair.0.n("y") == y
          && (x == nil || pair.0.n("x") == x),
          "return matches the final accelerated point")
    sender.move(pair.0)
    paired = true
    break
  }
  check(paired && !state(source).b("remote"), "outgoing capture ends exactly once")
  check(!deliver("release").isEmpty, "ordered leave before next entry")
}
// Two Windows displays above the Mac and Android. Preserve a partial
// overlap on the first bottom edge, just as with displays of unequal width.
do {
  let above: [J] = ordered.enumerated().map { index, value in
    var panel = value
    panel["x"] = [225, 0, 1440, 1665][index]
    panel["y"] = [960, 0, 0, 960][index]
    return panel
  }
  let set = Native.send(source, ["op":"layout","screens":above,"source":from,"mouse":true,"keys":true])
  check(set.b("ok"), "Windows above Mac")
  waitForLayout("vertical layout and keyboard/mouse ready")
  while let event = sw_wait(source, 0) { sw_free(event) }
  while let event = sw_wait(destination, 0) { sw_free(event) }
  check(sw_input(source, 0, 600, 0, 0, -70, 0, 0) != 0 && !deliver("motion").isEmpty,
        "enter Windows through Mac top")
  sender.capture(true)
  check(sampleMotion(600, 0, 0, 69) && state(source).b("remote"), "last Windows row")
  let old = DispatchTime.now().uptimeNanoseconds
  check(sampleMotion(600, 0, 0, 2) && !state(source).b("remote"), "one bottom push returns to Mac")
  var returned = false
  while let raw = sw_wait(source, 0) {
    let event = Native.decode(raw)
    if event.s("kind") != "capture" || event.b("enabled") { continue }
    let (move, extra) = Store.returnEvents(event) { Native.decode(sw_wait(source, 2)) }
    check(move.b("warp") && extra == nil && move.n("x") == 600 && move.n("y") == 1,
          "return pair preserves the aligned Mac point")
    sender.move(move)
    returned = true
    break
  }
  check(returned && sender.testHideCount == sender.testShowCount, "return reveals exactly one cursor")
  check(!deliver("release").isEmpty, "initial return reaches receiver")
  _ = sampleMotion(600, 0, 0, -1)
  usleep(7_000)
  check(sampleMotion(600, 0, 0, -28, stamp:old) && !state(source).b("remote"), "no 7 ms re-entry")
  check(!sampleMotion(600, 21, 0, 21, stamp:DispatchTime.now().uptimeNanoseconds),
        "first fresh sample moves inward immediately")
  check(sampleMotion(600, 0, 0, -48, stamp:DispatchTime.now().uptimeNanoseconds)
        && !deliver("motion").isEmpty, "first deliberate push beyond the clipped Mac top")
  sender.capture(true)
  check(sampleMotion(600, 0, -725, 0) && sampleMotion(600, 0, 0, 90)
        && state(source).b("remote"), "unconnected part of the bottom edge stays on Windows")
  check(sampleMotion(600, 0, 126, 0) && sampleMotion(600, 0, 0, 1)
        && !state(source).b("remote"), "slide to shared segment and return with one pixel")
  check(!deliver("release").isEmpty, "slide return reaches receiver")
  sender.release()
  receiver.release()
  print("PASS clipped top reverse, unconnected segment, single-pixel return on the shared edge")
  print("PASS vertical seam, single bottom push, delayed reversal at 7 ms, immediate local input")

  // Keep the real per-event system delta distinct from raw movement and
  // the absolute position, which can be stale or pinned at the source edge.
  func enterAtTop() {
    while let e = sw_wait(source, 0) { sw_free(e) }
    while let e = sw_wait(destination, 0) { sw_free(e) }
    sender.move(["warp":true,"x":600,"y":32])
    check(sampleMotion(600,0,0,-102,stamp:DispatchTime.now().uptimeNanoseconds),
          "enter after a genuine, accelerated outward push")
    let before = sender.testWarpCount
    sender.capture(true)
    sender.capture(true)
    check(sender.testWarpCount == before, "entry must not warp the hidden cursor")
    let entry = deliver("motion")
    check(entry.n("x") == 825 && entry.n("y") == 890,
          "top-edge landing is unchanged \(entry.n("x")), \(entry.n("y"))")
  }
  // Replay a lower-edge return with a new timestamp. A source can report
  // an old clipped coordinate, a large opposite delta including the warp,
  // and an unaccelerated hardware sample that is still travelling inward.
  for (whereY, reportY, rawY) in [(32.0,-441,17),(8.0,-441,17),(0.0,-441,17),
                                 (32.0,-39,17),(1.0,-39,17),(32.0,-320,17),
                                 (8.0,-395,17),(32.0,-482,17),(8.0,-482,17)] {
    enterAtTop()
    check(sampleMotion(600,403,0,78) && !state(source).b("remote"), "inward return before mixed report")
    expectReturn(8)
    if reportY == -482 { run(0.145) }
    let event = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                        mouseCursorPosition:CGPoint(x:594,y:whereY),mouseButton:.left)!
    event.timestamp = DispatchTime.now().uptimeNanoseconds
    event.setIntegerValueField(.mouseEventDeltaX,value:-6)
    event.setIntegerValueField(.mouseEventDeltaY,value:Int64(reportY))
    event.setIntegerValueField(.eventUnacceleratedPointerMovementX,value:-3)
    event.setIntegerValueField(.eventUnacceleratedPointerMovementY,value:Int64(rawY))
    check(event.getIntegerValueField(.eventUnacceleratedPointerMovementY) == rawY, "independent hardware direction")
    check(!sender.intercept(.mouseMoved,event) && !state(source).b("remote"),
          "post-return system delta contradicted an inward hardware sample")
    check(event.location.x == 594 && event.location.y > 8 && event.location.y < 60,
          "first local move preserves the diagonal instead of sticking at the edge")
    check(event.getDoubleValueField(.mouseEventDeltaY) == event.location.y - 8
          && event.getIntegerValueField(.mouseEventDeltaX) == -6,
          "local apps receive the same corrected motion on the affected axis")
    if whereY == 32 { check(event.location.y == 32, "retain accelerated position when coherent") }
    let reverse = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                          mouseCursorPosition:CGPoint(x:594,y:0),mouseButton:.left)!
    reverse.setIntegerValueField(.mouseEventDeltaY,value:-78)
    reverse.setIntegerValueField(.eventUnacceleratedPointerMovementY,value:-24)
    check(sender.intercept(.mouseMoved,reverse) && state(source).b("remote"),
          "a deliberate opposite hardware push must cross immediately")
    sender.capture(true)
    _ = deliver("motion")
    check(sampleMotion(594,110,0,90) && !state(source).b("remote"), "intentional return")
    _ = deliver("release")
    sender.release()
    receiver.release()
  }
  print("PASS inward hardware direction survives an opposite warp report and immediate deliberate reverse")

  // WindowServer can pin the absolute coordinate at the landing for longer
  // than the short warp-vector filter. Keep real accelerated motion through
  // that window, then accept a coherent position without a second landing.
  for landing in [1, 42] {
    enterAtTop()
    check(sampleMotion(600,403,0,Int64(70+landing)) && !state(source).b("remote"),
          "pinned-coordinate return")
    expectReturn(Double(landing))
    let warps = sender.testWarpCount
    var expected = landing
    for i in 0..<28 {
      if i == 15 { run(0.15) }
      let e = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                      mouseCursorPosition:CGPoint(x:600,y:landing),mouseButton:.left)!
      e.timestamp = DispatchTime.now().uptimeNanoseconds
      let real = i == 0 ? 8 : 12
      e.setIntegerValueField(.mouseEventDeltaY,value:i == 0 ? -403 : Int64(real))
      e.setIntegerValueField(.eventUnacceleratedPointerMovementY,value:8)
      expected += real
      check(!sender.intercept(.mouseMoved,e), "inward pinned report left Mac")
      check(e.location.y == CGFloat(expected),
            "pinned absolute coordinate jumped back at step \(i), expected \(expected), got \(e.location.y)")
    }
    let fresh = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                        mouseCursorPosition:CGPoint(x:604,y:expected+14),mouseButton:.left)!
    fresh.setIntegerValueField(.mouseEventDeltaX,value:4)
    fresh.setIntegerValueField(.mouseEventDeltaY,value:14)
    check(!sender.intercept(.mouseMoved,fresh) && fresh.location.y == CGFloat(expected+14),
          "resume from the first coherent coordinate without doubling the motion")
    check(sender.testWarpCount == warps, "no re-warp to chase a pinned coordinate")
    check(!state(source).b("remote"), "pinned reports stayed on the source")
    sender.release()
    receiver.release()
  }
  print("PASS sustained pinned absolute coordinates do not jump at 120 ms or lose acceleration")

  // If the first hardware sample arrives late, or when the absolute
  // stream restarts from the landing, never follow its old offset.
  for late in [false,true] {
    enterAtTop()
    check(sampleMotion(600,403,0,78) && !state(source).b("remote"), "slow first movement")
    expectReturn(8)
    if late { run(0.155) }
    for i in 0..<44 {
      if i == 18 && !late { run(0.16) }
      let coordinate = i < 19 ? 8 : i < 24 ? 8 + (i-18)*11 : 8+(i+1)*11
      let event = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                          mouseCursorPosition:CGPoint(x:600,y:coordinate),mouseButton:.left)!
      event.setIntegerValueField(.mouseEventDeltaY,value:11)
      event.setIntegerValueField(.eventUnacceleratedPointerMovementY,value:6)
      check(!sender.intercept(.mouseMoved,event) && !state(source).b("remote")
            && event.location.y == CGFloat(8+(i+1)*11),
            "a restarting absolute stream lost movement at step \(i), late=\(late), y=\(event.location.y)")
    }
    sender.release()
    receiver.release()
  }
  print("PASS late first move and a native restart from the old landing preserve continuous motion")

  // Same absolute report, different hardware intent. Never add a timer
  // or require a second push to deliberately reverse a fresh crossing.
  for pause in [false,true] {
    enterAtTop()
    check(sampleMotion(600,403,0,78) && !state(source).b("remote"), "reverse fixture return")
    expectReturn(8)
    if pause { run(0.15) }
    let back = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                       mouseCursorPosition:CGPoint(x:600,y:0),mouseButton:.left)!
    back.setIntegerValueField(.mouseEventDeltaY,value:-64)
    back.setIntegerValueField(.eventUnacceleratedPointerMovementY,value:-22)
    check(sender.intercept(.mouseMoved,back) && state(source).b("remote"),
          "aligned hardware can turn around on its first sample, even after a pause")
    sender.capture(true)
    _ = deliver("motion")
    check(sampleMotion(600,100,0,70) && !state(source).b("remote"), "turnaround return")
    expectReturn(14)
    sender.release()
    receiver.release()
  }
  print("PASS immediate and paused intentional pushes use the first hardware sample")

  // A centre warp by the old capture code added (120,480) to the next
  // physical move. With a delayed location this crossed back in one event.
  // Replay a pinned edge, a stale centre and a valid interior sample.
  for point in [CGPoint(x:600,y:0),CGPoint(x:720,y:480),CGPoint(x:720,y:471)] {
    enterAtTop()
    let physical = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                           mouseCursorPosition:point,mouseButton:.left)!
    physical.setIntegerValueField(.eventUnacceleratedPointerMovementY,value:-5)
    physical.setIntegerValueField(.mouseEventDeltaY,value:-9)
    check(sender.intercept(.mouseMoved,physical) && state(source).b("remote"),
          "entry bounced a continuing outward motion back onto Mac")
    let next = deliver("motion")
    check(next.n("x") == 825 && next.n("y") == 881, "accelerated movement remains outward")
    check(sampleMotion(600,100,0,84) && !state(source).b("remote"), "manual reverse works")
    expectReturn(5)
    sender.release()
    receiver.release()
  }
  print("PASS entry with pinned, stale and fresh position, accelerated outward motion and intentional return")

  enterAtTop()
  // At the end of a long sweep the hidden cursor can be far inside the Mac.
  // Quartz reports the programmatic jump as part of a *new* delta even
  // though the actual pointer hasn't moved away from the landing.
  check(sampleMotion(600,403,0,78) && !state(source).b("remote"), "return from first sweep")
  expectReturn(8)
  usleep(7_000)
  let settled = DispatchTime.now().uptimeNanoseconds
  _ = sampleMotion(600,8,0,-395,stamp:settled)
  check(!state(source).b("remote"), "post-warp delta bounced straight back to Windows")
  check(!sampleMotion(600,23,0,15,stamp:DispatchTime.now().uptimeNanoseconds),
        "first physical input follows warp compensation")
  check(sampleMotion(600,0,0,-44,stamp:DispatchTime.now().uptimeNanoseconds) && state(source).b("remote"),
        "immediate genuine reversal remains responsive")
  sender.capture(true)
  check(!deliver("motion").isEmpty, "new deliberate Windows entry delivered")
  check(sampleMotion(600,312,0,22) && !state(source).b("remote"), "return from deliberate entry")
  expectReturn(1)
  print("PASS post-warp displacement, fresh timestamp, immediate intentional reversal")

  enterAtTop()
  // Establish a coherent origin in the interior. The first event before a
  // native hide, an old origin, or a stationary absolute pointer must all
  // fall back to deltas, never jump across the receiver.
  check(sampleMotion(720,480,0,-1), "captured pointer baseline")
  let baseline = deliver("motion")
  check(baseline.n("x") == 825 && baseline.n("y") == 889, "no remote absolute jump")
  check(sampleMotion(722,480,2,0), "slow system movement")
  let slow = deliver("motion")
  check(slow.n("x") == 827, "small movement remains precise")
  check(sampleMotion(762,480,40,0), "fast system movement")
  let fast = deliver("motion")
  check(fast.n("x") == 867 && fast.n("y") == 889,
        "captured movement lost macOS acceleration")
  check(sampleMotion(762,480,3,0), "stationary hidden pointer still makes progress")
  check(deliver("motion").n("x") == 870, "clipped fallback does not freeze")
  check(sampleMotion(762,555,0,75) && !state(source).b("remote"),
        "one accelerated return reaches the Mac without repeated pushing")
  expectReturn(4)
  sender.release()
  receiver.release()
  print("PASS source acceleration, precise slow movement, pinned fallback and one-push return")

  // The system delta retains its acceleration even at a pinned edge.
  enterAtTop()
  check(sampleMotion(720,440,0,-40,stamp:DispatchTime.now().uptimeNanoseconds),
        "accelerated movement directly off the entry seam")
  let first = deliver("motion")
  check(first.n("x") == 825 && first.n("y") == 850, "first outward sample lost acceleration")
  check(sampleMotion(720,556,0,116) && !state(source).b("remote"), "continuous fast reverse")
  expectReturn(6)
  // The system may first send one aligned move, then a hidden coordinate.
  // It has a new timestamp and an inward relative delta, not a new push.
  check(!sampleMotion(600,9,0,3,stamp:DispatchTime.now().uptimeNanoseconds), "normal local step")
  let staleMove = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,
                          mouseCursorPosition:CGPoint(x:600,y:0),mouseButton:.left)!
  staleMove.timestamp = DispatchTime.now().uptimeNanoseconds
  staleMove.setIntegerValueField(.mouseEventDeltaY,value:1)
  check(!sender.intercept(.mouseMoved,staleMove) && !state(source).b("remote")
        && staleMove.location == CGPoint(x:600,y:10), "stale location cannot pull the visible cursor to the top")
  sender.release()
  receiver.release()
  print("PASS accelerated first outward move and already-aligned stale coordinate")

  // A position correction sent by the OS can arrive after a quiet pause.
  // A long pause cannot turn the correction into a physical push.
  enterAtTop()
  check(sampleMotion(720,480,0,0,stamp:DispatchTime.now().uptimeNanoseconds)
        && state(source).b("remote"), "a stale centre location alone cannot switch screens")
  let queuedAt = DispatchTime.now().uptimeNanoseconds
  check(sampleMotion(720,555,0,75) && !state(source).b("remote"), "continuous return after a stale centre")
  expectReturn(5)
  run(0.15)
  check(sampleMotion(600,0,0,-48,stamp:queuedAt) && !state(source).b("remote"),
        "an old timestamp remains old when the main queue is delayed")
  _ = sampleMotion(600,5,-120,-550,stamp:DispatchTime.now().uptimeNanoseconds)
  check(!state(source).b("remote"), "first movement after pause must not replay a warp")
  check(!sampleMotion(600,35,0,30,stamp:DispatchTime.now().uptimeNanoseconds),
        "movement after a delayed echo remains usable")
  sender.release()
  receiver.release()
  print("PASS pinned capture, delayed first correction and movement after pause")

  // The live WindowServer point and the final queued event can disagree.
  // Reproduce both origins, with no timing loop or system event posting.
  for liveOrigin in [true,false] {
    enterAtTop()
    sender.testLivePosition = CGPoint(x:720,y:480)
    check(sampleMotion(600,403,0,78) && !state(source).b("remote"), "return while event queue is behind")
    expectReturn(8)
    sender.testLivePosition = nil
    _ = sampleMotion(600,8,liveOrigin ? -120 : 0,liveOrigin ? -472 : -395,
                     stamp:DispatchTime.now().uptimeNanoseconds)
    check(!state(source).b("remote"), "warp must match either known origin, never bounce")
    check(!sampleMotion(600,26,0,18), "inward after queued origin")
    sender.release()
    receiver.release()
  }
  print("PASS live and queued cursor origins after a Windows return")

  // Following the bottom-edge return, a real inward move can be delivered
  // before the relative report of the warp. That report has a fresh stamp.
  // Preserve an intentional flick straight back after rejecting the echo.
  for mixed in [false,true] {
    enterAtTop()
    check(sampleMotion(600,403,0,78) && !state(source).b("remote"), "bottom edge return before late echo")
    expectReturn(8)
    check(!sampleMotion(600,14,0,6,stamp:DispatchTime.now().uptimeNanoseconds),
          "first inward motion immediately after landing")
    _ = sampleMotion(600,mixed ? 19 : 14,0,mixed ? -390 : -395,stamp:DispatchTime.now().uptimeNanoseconds)
    check(!state(source).b("remote"), "late warp following real inward motion must not re-enter Windows")
    check(sampleMotion(600,0,0,-53,stamp:DispatchTime.now().uptimeNanoseconds) && state(source).b("remote"),
          "deliberate top-edge push remains available after delayed echo")
    sender.capture(true)
    check(!deliver("motion").isEmpty, "reversal after delayed echo reached Windows")
    check(sampleMotion(600,420,0,mixed ? 40 : 45) && !state(source).b("remote"), "fresh bottom crossing returns")
    expectReturn(6)
    sender.release()
    receiver.release()
  }
  print("PASS delayed Mac warp after local motion, real rapid reversal remains available")

  // Shallow returns land just inside the shared edge. A
  // queued report can include that location after an inward sample.
  for initialY in [1,2,8] {
    for path in 0..<3 {
      enterAtTop()
      let y = CGFloat(initialY)
      check(sampleMotion(600,403,0,Int64(70+initialY)) && !state(source).b("remote"),
            "return to top row")
      expectReturn(Double(initialY))
      let jump = Int64(initialY - 403)
      if path == 0 {
        _ = sampleMotion(600,y,0,jump,stamp:DispatchTime.now().uptimeNanoseconds)
      } else {
        _ = sampleMotion(600,y+6,0,6,stamp:DispatchTime.now().uptimeNanoseconds)
      }
      if path == 2 {
        _ = sampleMotion(600,y+6,0,jump,stamp:DispatchTime.now().uptimeNanoseconds)
      } else {
        _ = sampleMotion(600,y,0,jump,stamp:DispatchTime.now().uptimeNanoseconds)
      }
      check(!state(source).b("remote"), "stale or repeated top-edge correction row \(initialY) path \(path)")
      check(!sampleMotion(600,24,0,18), "inward motion after repeated correction")
      check(sampleMotion(600,0,0,-65) && state(source).b("remote"), "intentional reverse after repeated correction")
      sender.capture(true)
      check(!deliver("motion").isEmpty, "intentional reverse reached Windows")
      check(sampleMotion(600,403,0,48) && !state(source).b("remote"), "return after repeated correction")
      expectReturn(7)
      sender.release()
      receiver.release()
    }
  }
  print("PASS shallow returns, repeated or out-of-order warp without blocking a reverse")

  enterAtTop()
  clear()
  func dragReport(_ type: CGEventType, _ y: CGFloat, _ dy: Int64) -> Bool {
    let e = CGEvent(mouseEventSource:nil,mouseType:type,
                    mouseCursorPosition:CGPoint(x:720,y:y),mouseButton:.left)!
    e.setIntegerValueField(.mouseEventDeltaY,value:dy)
    e.timestamp = DispatchTime.now().uptimeNanoseconds
    return sender.intercept(type,e)
  }
  check(dragReport(.leftMouseDown,480,0) && deliver("input").b("down"), "capture starts a drag")
  check(dragReport(.leftMouseDragged,520,40) && deliver("motion").n("y") == 930,
        "accelerated drag stays precise")
  check(dragReport(.leftMouseDragged,568,48) && state(source).b("remote"), "button holds the seam")
  check(dragReport(.leftMouseUp,568,0) && deliver("input").s("action") == "button"
        && types().filter { $0 == .leftMouseDown }.count == 1
        && types().filter { $0 == .leftMouseUp }.count == 1
        && types().contains(.leftMouseDragged), "one paired drag with no duplicate button transition")
  check(sampleMotion(720,603,0,35) && !state(source).b("remote"), "release and push once")
  expectReturn(5)
  sender.release()
  receiver.release()
  print("PASS fast drag cannot change device until the button is released")

  // Source coordinates cannot bound the distance on a larger receiver.
  // Model a full traversal with a pinned cursor, jumps to the centre and a
  // fast intentional reverse, then drain the queue for any late cursor warp.
  enterAtTop()
  let beforeReturn = sender.testWarpCount
  check(sw_mouse_captured(0) == 0 && sw_mouse_captured(source) == 1, "only a live route owns the mouse")
  for (point, dy, y) in [(0,-410,480),(480,-80,400),(0,400,800),(930,130,930)] {
    check(sampleMotion(720,Double(point),0,Int64(dy)) && deliver("motion").n("y") == Double(y),
          "long sweep follows the accelerated delta, independent of hidden location")
  }
  check(sampleMotion(720,520,0,40) && !state(source).b("remote"), "fast return after long sweep")
  check(sw_mouse_captured(source) == 0, "routing ends before native capture-off is delivered")
  var drained = false
  DispatchQueue.main.async { drained = true }
  until("main queue drained before capture off") { drained }
  check(sender.testWarpCount == beforeReturn, "zero hidden warps during a long sweep")
  expectReturn(10)
  _ = sampleMotion(600,10,-120,-510,stamp:DispatchTime.now().uptimeNanoseconds)
  check(!state(source).b("remote"), "falling back across the seam after a long sweep")
  check(sender.testWarpCount == beforeReturn + 1 && sender.testHideCount == sender.testShowCount,
        "one visible return, balanced cursor visibility")
  sender.release()
  receiver.release()
  print("PASS accelerated long sweeps and a single return warp, no hidden recenter")

  enterAtTop()
  check(sampleMotion(600,0,0,-12) && deliver("motion").n("y") == 878, "pinned outward push")
  check(sampleMotion(600,88,0,88) && !state(source).b("remote"), "single push from the bottom edge")
  expectReturn(6)
  sender.release()
  receiver.release()
  check(sender.testHideCount == sender.testShowCount, "release restores visibility")
  print("PASS uninterrupted relative movement and balanced cursor release")
}
let layout = Native.send(
  source,
  ["op": "layout", "screens": row, "source": from, "mouse": true, "keys": true])
check(layout.b("ok"), "fixture layout")
waitForLayout("horizontal layout and keyboard/mouse ready")
while let e = sw_wait(destination, 0) { sw_free(e) }
func deliver(_ wanted: String, _ seconds: Double = 2) -> J {
  let limit = Date(timeIntervalSinceNow: seconds)
  while Date() < limit {
    let e = Native.decode(sw_wait(destination, 15))
    let k = e.s("kind")
    if k == "motion" { receiver.move(e) }
    if k == "release" { receiver.release() }
    if k == "input" { receiver.apply(e) }
    if k == wanted { return e }
  }
  return [:]
}
// Local gestures use the same private posting source as incoming input.
sender.testEvents.removeAll()
for (action,keycode) in [(8,126),(9,21),(10,103)] {
  sender.gesture(.began)
  sender.gesture(.ended(action))
  let downs=sender.testEvents.filter { $0.type == .keyDown }
  check(downs.count==1 && downs[0].getIntegerValueField(.keyboardEventKeycode)==Int64(keycode)
        && sender.testEvents.last?.flags.intersection([.maskControl,.maskCommand,.maskShift]) == [],
        "one local gesture on the current desktop")
  sender.testEvents.removeAll()
}
sender.gesture(.began)
sender.testSecure=true;sender.gesture(.ended(9));sender.testSecure=false
sender.gesture(.began);sender.release();sender.gesture(.ended(9))
check(sender.testEvents.isEmpty, "secure entry or revoked focus cancels thumb shortcut")
print("PASS local MX gestures, secure input, ordered modifier release and focus loss")
// Simulate an absolute position left over from the opposite screen.
// Do not post a real event or change the physical pointer in the fixture.
func sampleMotion(_ x: Double, _ y: Double, _ dx: Int64, _ dy: Int64, stamp: UInt64? = nil) -> Bool {
  let event = CGEvent(mouseEventSource: nil, mouseType: .mouseMoved,
                      mouseCursorPosition: CGPoint(x:x,y:y), mouseButton:.left)!
  event.setIntegerValueField(.mouseEventDeltaX, value:dx)
  event.setIntegerValueField(.mouseEventDeltaY, value:dy)
  if let stamp { event.timestamp = stamp }
  return sender.intercept(.mouseMoved,event)
}
// A Windows-to-Mac return can leave a movement sampled before the warp
// in Quartz's queue. Its physical delta may be large, but belongs to the
// previous screen. An aligned event must not clear the time cutoff.
let off: J = ["kind":"capture", "enabled":false]
let warp: J = ["kind":"motion","warp":true,"x":1438,"y":425]
let pair = Store.returnEvents(off) { warp }
check(pair.0.b("warp") && pair.1 == nil, "return is one native operation")
let lost = Store.returnEvents(off) { [:] }
check(lost.0.s("kind") == "capture" && lost.1 == nil, "missing warp still releases")
let revocation = Store.returnEvents(off) { ["kind":"release"] }
check(revocation.0.s("kind") == "capture" && revocation.1?.s("kind") == "release", "revocation stays ordered")
let lockPair = Store.returnEvents(off) { ["kind":"motion","warp":true,"login":true] }
check(lockPair.1?.b("login") == true, "no merging into login session")
let _ = Store.returnEvents(["kind":"motion"]) { fatalError("no lookahead on ordinary motion") }
sender.capture(true)
sender.testWarpSucceeds = false
sender.move(warp)
sender.testWarpSucceeds = true
check(sender.testShowCount == sender.testHideCount && !state(source).b("remote"),
      "a failed native warp must still reveal the local cursor")
sender.move(["warp":true,"x":1417,"y":425])
check(!sampleMotion(1431,425,32,0) && !state(source).b("remote"),
      "unclipped desktop movement must follow the visible pointer")
let beforeWarp = DispatchTime.now().uptimeNanoseconds
sender.capture(true)
sender.move(["warp":true,"x":1438,"y":425])
_ = sampleMotion(1439,425,1,0)
check(sampleMotion(1439,425,28,0,stamp:beforeWarp), "old motion never reaches visible cursor")
check(!state(source).b("remote"), "late pre-warp motion bounced back to Windows")
check(!sampleMotion(1423,425,-16,0,stamp:DispatchTime.now().uptimeNanoseconds)
      && !state(source).b("remote"), "first inward movement stays local")
check(!sampleMotion(1424,425,1,0,stamp:0), "unstamped device remains usable")
print("PASS delayed pre-warp reverse at a shared edge and immediate inward movement")
do {
  while let e = sw_wait(source,0) { sw_free(e) }
  while let e = sw_wait(destination,0) { sw_free(e) }
  sender.move(["warp":true,"x":1420,"y":420])
  check(sampleMotion(1439,420,84,0) && deliver("motion").n("x") == 64,
        "horizontal crossing from a clipped edge")
  sender.capture(true)
  check(sampleMotion(760,454,40,-26), "accelerated diagonal across a side edge")
  let diagonal = deliver("motion")
  check(diagonal.n("x") == 104 && diagonal.n("y") == 394, "both coordinates are scaled")
  check(sampleMotion(644,454,-116,0) && !state(source).b("remote"), "one horizontal return")
  expectReturn(394,x:1428)
  _ = sampleMotion(1428,394,784,-60)
  check(!state(source).b("remote"), "horizontal warp cannot cross the edge again")
  let p = CGPoint(x:1380,y:394)
  let inward = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,mouseCursorPosition:p,mouseButton:.left)!
  inward.setIntegerValueField(.mouseEventDeltaX,value:-6)
  check(!sender.intercept(.mouseMoved,inward) && inward.location == p, "local acceleration survives return")
  sender.release()
  receiver.release()
  print("PASS horizontal seam, diagonal travel, warp displacement and fast local return")
}
// A queued event close to the old edge is more subtle than a jump across
// the desktop. Its absolute coordinate disagrees with physical travel.
sender.move(["warp":true,"x":1427,"y":425])
check(!sampleMotion(1439,425,-2,0), "old point cannot pull against physical motion")
check(!sampleMotion(1439,425,2,0) && !state(source).b("remote"), "stale edge cannot re-arm capture")
sender.move(["warp":true,"x":1437,"y":425])
check(!sampleMotion(1439, 5, 0, 1), "stale absolute position after return")
check(sampleMotion(1439, 426, 11, 0) || sampleMotion(1439, 426, 11, 0), "cross to remote screen")
check(sampleMotion(2, 426, 3, 0), "captured delta before native hide")
check(state(source).b("remote"), "old absolute event cannot bounce during capture")
// The receiver can coalesce the first two moves or deliver them separately.
// Check the actual final position before isolating the keyboard assertions.
let entryMotion = deliver("motion")
check([8.0,11.0].contains(entryMotion.n("x")) && entryMotion.n("y") == 426,
      "remote entry is on the expected row")
let settledMotion = entryMotion.n("x") == 8 ? deliver("motion") : entryMotion
check(settledMotion.n("x") == 11 && settledMotion.n("y") == 426,
      "captured follow-up reaches its exact position before keyboard test")
sender.capture(true)
clear()
let down = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: true)!
check(sender.intercept(.keyDown, down), "normal synthetic key forwarded on loopback")
check(deliver("input").b("down") && types() == [.keyDown], "remote key held")
sender.testSecure = true
sender.syncProtection()
check(
  deliver("input").s("action") == "key" && types() == [.keyDown, .keyUp],
  "source releases a held key before protection")
check(!sender.intercept(.keyDown, down) && deliver("input", 0.1).isEmpty, "source blocks key")
receiver.testSecure = true
clear()
for i in 0..<50 {
  let event = CGEvent(
    mouseEventSource: nil, mouseType: .leftMouseDown,
    mouseCursorPosition: .zero, mouseButton: .left)!
  check(sender.intercept(.leftMouseDown, event), "captured mouse down")
  check(deliver("input").b("down"), "delivered mouse down")
  if i % 3 == 0 { receiver.recoverTap() }
  let up = CGEvent(
    mouseEventSource: nil, mouseType: .leftMouseUp,
    mouseCursorPosition: .zero, mouseButton: .left)!
  check(sender.intercept(.leftMouseUp, up), "captured mouse up")
  check(deliver("input").s("action") == "button", "delivered mouse up")
  receiver.testSecure.toggle()
}
check(
  types().filter { $0 == .leftMouseDown }.count == 50
    && types().filter { $0 == .leftMouseUp }.count == 50, "no clicks lost across protection")
check(!types().contains(.leftMouseDragged), "stationary press/release never creates a drag")
clear()
check(sw_input(source, 0, 0, 0, 19, 3, 0, 0) != 0, "immediate movement after release")
check(!deliver("motion").isEmpty && types() == [.mouseMoved], "movement after click is not a drag")

check(
  state(source).b("active") && state(destination).b("active") && emergency == 0,
  "both peers remain active")
receiver.testSecure = false
sender.testSecure = false
sender.syncProtection()
receiver.syncProtection()
check(sender.intercept(.keyDown, down), "normal keyboard resumes")
check(deliver("input").s("action") == "key" && types().last == .keyDown, "normal input received")
let up = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: false)!
check(sender.intercept(.keyUp, up) && deliver("input").s("action") == "key", "normal key up")
check(!sender.testWatching && !receiver.testWatching, "no polling after idle")
sender.stop()
receiver.stop()
print("PASS loopback delivery with 50 clicks across secure transitions, no pause, restored typing")

// Switch roles. Feed the real app's Store the same messages as an actual
// Windows source. Only the final IOKit call and desktop input are stubbed.
let flip = Native.send(source, ["op": "layout", "source": to])
check(flip.b("ok"), "Windows source selected")
until("roles converge") { state(destination).b("can_capture") && state(source).b("can_receive") }
let mac = Store()
let macBoard = ClipboardBridge(source, pasteboard: isolated)
mac.useFixture(source, sender, macBoard)
func pump(_ seconds: Double) {
  let expiry = Date(timeIntervalSinceNow: seconds)
  repeat {
    let event = Native.decode(sw_wait(source, 8))
    if !event.isEmpty { mac.process(event) }
  } while Date() < expiry
}
// Exercise the real file page's sender and request actions with a named
// pasteboard and private receiver directories. Never touch either desktop.
do {
  let file = folder.appendingPathComponent("期末 笔记.txt")
  let bytes = Data("Mac 文件中转".utf8)
  try bytes.write(to: file)
  let prior = isolated.changeCount
  let epoch = mac.map.s("epoch"), peer = mac.device(to)
  check(peer.s("file_send") == "inbox", "file page offers a confirmed transfer")
  check(!mac.sendFiles(peer, [file], epoch: "old"), "stale picker rejected")
  let directory = folder.appendingPathComponent("期末材料")
  try FileManager.default.createDirectory(at: directory.appendingPathComponent("空目录"), withIntermediateDirectories:true)
  try bytes.write(to: directory.appendingPathComponent("子文件.txt"))
  let paper = folder.appendingPathComponent("系统综述 2026.pdf")
  let appendix = folder.appendingPathComponent("参考文献 & 附录 (2).pdf")
  try bytes.write(to: paper)
  try Data("第二份".utf8).write(to: appendix)
  let serviceBoard = NSPasteboard.withUniqueName()
  defer { serviceBoard.releaseGlobally() }
  var selection: [URL] = []
  let service = FileService { selection = $0; return true }
  let plist = NSDictionary(contentsOfFile: "macOS/Info.plist")!
  let registration = (plist["NSServices"] as! [J]).first!
  let selector = NSSelectorFromString(registration.s("NSMessage") + ":userData:error:")
  check(service.responds(to: selector) && registration.s("NSPortName") == plist["CFBundleName"] as? String, "Finder service selector and port")
  func invoke() -> Bool {
    var error: NSString?
    service.sendWithScreenWeave(serviceBoard, userData: nil, error: &error)
    return error == nil
  }
  check(serviceBoard.writeObjects([file as NSURL, "not a file" as NSString]), "mixed payload")
  check(!invoke() && selection.isEmpty, "reject partial service selection")
  serviceBoard.clearContents()
  check(serviceBoard.writeObjects([file as NSURL, directory as NSURL]), "Finder service data")
  check(invoke() && selection.map(\.path) == [file.path, directory.path], "Finder file list")
  serviceBoard.clearContents()
  let names = NSPasteboard.PasteboardType("NSFilenamesPboardType")
  check(serviceBoard.setPropertyList(Array(repeating:file.path,count:129), forType:names) && !invoke(), "bounded Finder selection")
  serviceBoard.clearContents()
  check(serviceBoard.setPropertyList([file.path],forType:names) && invoke(), "legacy Finder file-list payload")
  serviceBoard.clearContents()
  check(serviceBoard.writeObjects([directory as NSURL, paper as NSURL, appendix as NSURL]) && invoke(), "stage folder and papers")
  check(mac.section == .screens && selection.count == 3, "no navigation when invoking Finder")

  let real = mac.fileTargets
  guard let chosen = real.first(where: { $0.label == peer.s("name") || $0.label.hasSuffix("〔" + to.prefix(5) + "〕") }) else {
    fatalError("missing shell target")
  }
  let unsupported = FileTarget(ticket: String(repeating:"f", count:32), label:"旧版", folders:false)
  var picks = [FilePick]()
  let menu = FileMenu { picks.append($0) }
  check(menu.make([], selection, inFinder:true) == nil, "empty Finder menu omitted")
  check(menu.make([unsupported], selection, inFinder:true) == nil, "incompatible folder recipient hidden")
  let cancelled = menu.make([chosen],selection,inFinder:false)!.items[0]
  menu.cancel()
  menu.select(cancelled)
  check(picks.isEmpty, "dismissal drops old action")
  let inline = menu.make([chosen],[paper],inFinder:false)!
  check(inline.items[0].title == chosen.label, "native service shows recipients")
  let stale = inline.items[0]
  let direct = menu.make([unsupported,chosen],selection,inFinder:true)!
  check(direct.items.count == 1 && direct.items[0].title == "屏间发送到 " + chosen.label, "Finder lists direct device")
  menu.select(stale)
  check(picks.isEmpty && state(source).a("transfers").isEmpty, "no action before real click")
  direct.performActionForItem(at: 0)
  menu.select(direct.items[0])
  check(picks.count == 1 && picks[0].ticket == chosen.ticket && picks[0].paths == selection.map(\.path), "exact paths, one click once")
  // Finder can dispatch within a main-queue block. A synchronous tracking
  // loop here starves the same queue used to deliver remote key-up events.
  var panelPicks = [FilePick]()
  let panel = RecipientPanel { panelPicks.append($0) }
  var queuedRelease = false
  DispatchQueue.main.async {
    check(panel.present(selection, at: .zero, targets: [], unavailable: "请先更新对方屏间"), "nonmodal chooser opens")
    check(!panel.present([paper], at: .zero, targets:[chosen], unavailable:nil), "selection stays bound")
    panel.refresh([chosen], unavailable: nil)
    DispatchQueue.main.async { queuedRelease = true }
  }
  until("main queue remains responsive with chooser pending") { queuedRelease && panel.pending }
  func recipientButtons(_ root: NSView) -> [NSButton] {
    var result = [NSButton]()
    if let row = root as? NSButton, row.title == chosen.label { result.append(row) }
    return result + root.subviews.flatMap(recipientButtons)
  }
  let panelRows = recipientButtons(panel.contentView!)
  check(panelRows.count == 1, "connected device available without reopening")
  panelRows[0].performClick(nil)
  check(panelPicks == picks && !panel.pending, "one click delivers once then releases the selection")
  panelRows[0].performClick(nil)
  check(panelPicks.count == 1, "dismissed row cannot resubmit a transfer")
  check(panel.present(selection, at: .zero, targets: [chosen], unavailable: nil), "chooser can reopen")
  panel.cancelOperation(nil)
  check(!panel.pending && panelPicks.count == 1, "cancel does not submit")
  print("PASS nonblocking Finder chooser, queued input release, cold start, dismiss, one send")
  func submit(_ pick: FilePick) -> Bool {
    var complete = false, ok = false
    mac.sendFromMenu(pick) { error in
      check(Thread.isMainThread, "menu completion on UI thread")
      ok = error == nil
      complete = true
    }
    check(!complete && !mac.canQuitForUpdate(), "async preparation survives idle update")
    let deadline = Date().addingTimeInterval(4)
    while !complete && Date() < deadline { run(0.01) }
    check(complete, "menu completion")
    return ok
  }
  check(!submit(FilePick(ticket:unsupported.ticket,paths:[paper.path])), "stale click does not fall back")
  // All four admissions happen on the main thread before any completion
  // can run there. The fifth must fail synchronously, without reading a file.
  var rejectedJobs = 0
  let invalidated = FilePick(ticket:unsupported.ticket, paths:[paper.path])
  for _ in 0..<5 {
    mac.sendFromMenu(invalidated) { error in
      check(Thread.isMainThread && error != nil, "bounded menu rejects stale tickets")
      rejectedJobs += 1
    }
  }
  check(rejectedJobs == 1, "file preparation has a bound shared by all entries")
  check(!mac.sendFiles(peer, [paper], epoch: epoch), "drop shares the full menu queue")
  until("preparation queue drains") { rejectedJobs == 5 }
  print("PASS bounded background file preparation shared with in-app drops")
  check(state(source).a("transfers").isEmpty && state(destination).a("transfers").isEmpty, "stale click sends nothing")

  // A list query has a real payload even when no files are selected.
  // Older hosts silently close an unrecognised request. No other error,
  // empty device list or selection is a reason to try a second time.
  let list = FinderChannel.listRequest
  check(list == Data([0]) && FinderChannel.isListRequest(list)
        && FinderChannel.isListRequest(Data())
        && !FinderChannel.isListRequest(try! JSONEncoder().encode(picks[0])),
        "old and new listings are distinct from file selections")
  var requests = [Data]()
  let encoded = try JSONEncoder().encode(real)
  let compatible = FinderChannel.queryTargets { bytes in
    requests.append(bytes)
    return bytes.isEmpty ? encoded : Data()
  }
  check(compatible == real && requests == [list,Data()], "older host gets one path-free fallback")
  for reply: Data? in [nil,Data("[]".utf8),Data([1])] {
    requests.removeAll()
    let result = FinderChannel.queryTargets { requests.append($0); return reply }
    check(result.isEmpty && requests == [list], "no retries on failure or empty device list")
  }
  print("PASS explicit Finder lookup, legacy host fallback and no file resubmission")

  // Use the exact server, codec, socket credentials and menu action under test.
  // Never register or enable an extension in the current Finder session.
  var rule: SecRequirement?
  let ruleText = "identifier \"local.screenweave.tests\""
  check(SecRequirementCreateWithString(ruleText as CFString, [], &rule) == errSecSuccess, "signed test requirement")
  let socket = FileManager.default.temporaryDirectory.appendingPathComponent("sw-" + UUID().uuidString.prefix(12)).path
  let channel = FinderChannel(path:socket) { FinderChannel.verified($0,rule!) }
  var events = [FilePick]()
  let lock = NSLock()
  var server = FinderServer(channel) { action in
    lock.lock()
    events.append(action)
    lock.unlock()
  }
  check(server != nil,"local Finder socket")
  server?.update(real)
  check(channel.targets() == real, "verified socket exposes current targets")
  let rejected = FinderChannel(path:socket) { _ in false }
  check(rejected.targets().isEmpty && !rejected.deliver(picks[0]), "refuse unverified host before passing paths")
  server?.update([])
  check(channel.targets().isEmpty,"offline devices immediately gone")
  server?.update(real)
  check(!channel.deliver(FilePick(ticket:chosen.ticket,paths:["../bad"])), "local path validation")
  check(channel.deliver(picks[0]), "extension submits selected ticket")
  lock.lock()
  let delivered = events
  lock.unlock()
  check(delivered == picks, "exactly one message through authenticated channel")
  server = nil
  check(!FileManager.default.fileExists(atPath:socket) && channel.targets().isEmpty, "channel removed on quit")
  check(submit(delivered[0]) && mac.section == .screens, "send without opening file page")
  until("directory offer") { state(destination).a("transfers").contains(where: Store.waitingForFile) }
  let offer = state(destination).a("transfers").first(where: Store.waitingForFile)!
  check(offer.i("folders")==1 && offer.a("items").count == 3 && offer.a("items").first?.o("folder").i("files")==1, "directory summary")
  check(Native.send(destination,["op":"accept_file","id":offer.s("id")]).b("ok"), "accept folder")
  until("directory received") { state(source).a("transfers").isEmpty && state(destination).a("transfers").isEmpty }
  let receivedDir = URL(fileURLWithPath:state(destination).o("prefs").s("inbox")).appendingPathComponent(directory.lastPathComponent)
  check(FileManager.default.fileExists(atPath:receivedDir.appendingPathComponent("空目录").path), "empty directory preserved")
  check((try? Data(contentsOf:receivedDir.appendingPathComponent("子文件.txt"))) == bytes, "child file matches")
  for url in [paper, appendix] {
    let original = try Data(contentsOf: url)
    let received = receivedDir.deletingLastPathComponent().appendingPathComponent(url.lastPathComponent)
    check((try? Data(contentsOf: received)) == original, "loose paper matches")
  }
  check(isolated.changeCount == prior, "Finder service did not modify clipboard")
  mac.fileProgress.values = ["a":0]
  var refreshes = 0
  mac.onRefresh = { refreshes += 1 }
  for i in 1...2_000 {
    mac.process(["kind":"progress","id":"a","bytes":i])
    mac.process(["kind":"progress","id":"removed","bytes":i])
  }
  check(refreshes == 0 && mac.fileProgress.values == ["a":2000], "only the active progress bar changes")
  mac.onRefresh = {}
  mac.fileProgress.values = [:]
  print("PASS 4000 progress updates, no full refresh, late updates discarded")
  print("PASS Finder direct menu, native Service fallback, authenticated socket, stale click, two PDF names and folder, no navigation")
  check(!mac.sendFiles(peer, [URL(string:"https://example.invalid/")!], epoch: epoch), "non-file drop rejected")
  check(mac.sendFiles(peer, [file], epoch: epoch) && mac.section == .transfer, "in-app file drop accepted")
  check(!mac.canQuitForUpdate(), "in-app preparation also prevents an update")
  until("destination waits for confirmation") {
    state(destination).a("transfers").contains(where: Store.waitingForFile)
  }
  let job = state(destination).a("transfers").first(where: Store.waitingForFile)!
  check(job.a("items").first?.s("name") == file.lastPathComponent, "filename shown")
  check(Native.send(destination, ["op":"cancel","id":job.s("id")]).b("ok"), "decline request")
  until("outgoing request cleared") { state(source).a("transfers").isEmpty }
  for accept in [false, true] {
    let offer = Native.send(destination, ["op":"share","type":"inbox","manual":true,"paths":[file.path],"to":from,"epoch":epoch])
    check(offer.b("ok"), "send to file page")
    until("request appears on macOS") { mac.refresh(); return mac.waitingFiles == 1 }
    check(!macBoard.hasFiles, "request does not enable paste shortcut")
    mac.act(["op":accept ? "accept_file" : "cancel","id":offer.s("transfer")])
    until("request resolved") { state(source).a("transfers").isEmpty && state(destination).a("transfers").isEmpty }
    let received = URL(fileURLWithPath: mac.prefs.s("inbox")).appendingPathComponent(file.lastPathComponent)
    check(accept ? (try? Data(contentsOf: received)) == bytes : !FileManager.default.fileExists(atPath: received.path), "only confirmed data saved")
    check(isolated.changeCount == prior, "clipboard unchanged")
  }
  let autoReceive = mac.preference("auto_accept_files")
  check(!autoReceive.wrappedValue, "auto receive defaults off")
  let sample = file.deletingLastPathComponent().appendingPathComponent("新文献 自动接收.pdf")
  try! bytes.write(to: sample)
  let saved = URL(fileURLWithPath: mac.prefs.s("inbox")).appendingPathComponent(sample.lastPathComponent)
  autoReceive.wrappedValue = true
  until("auto receive setting") { mac.refresh(); return autoReceive.wrappedValue }
  check(Native.send(destination, ["op":"share","type":"inbox","manual":true,"paths":[sample.path],"to":from,"epoch":epoch]).b("ok"), "request with receiver opt-in")
  until("received without opening file page") {
    mac.refresh()
    check(mac.waitingFiles == 0, "automatic request has no approval badge")
    return (try? Data(contentsOf: saved)) == bytes
  }
  check(!macBoard.hasFiles && isolated.changeCount == prior, "automatic receive does not touch clipboard")
  autoReceive.wrappedValue = false
  until("back to manual") { mac.refresh(); return !autoReceive.wrappedValue }
  print("PASS Mac Store automatic receive preference, no badge or clipboard changes")
  mac.section = .screens
  print("PASS Mac Store file drop, reject, accept, unchanged pasteboard, stale picker and folder checks")
}
func edge() -> Bool { sw_input(destination, 0, 1, 200, -11, 0, 0, 0) != 0 }
func canWake() -> Bool {
  state(destination).a("devices").first { $0.s("id") == from }?.b("can_wake") == true
}
check(DisplaySession.test(), "power policy")
pump(0.08)
sender.testEvents.removeAll()
mac.powerChange { $0.displayOff = true }
until("unlocked dark display advertises wake") { canWake() }
check(mac.active && !mac.v.b("can_receive"), "keep session, block input")
for _ in 0..<12 { check(!edge(), "first edge never captures") }
pump(0.15)
check(mac.power.wakeCount == 1 && sender.testEvents.isEmpty, "one wake request, no injection")
mac.powerChange { $0.locked = true }
mac.powerChange { $0.displayOff = false }
until("illuminated lock is not a wake destination") { !canWake() }
check(!edge(), "locked Mac rejects input")
mac.process(["kind": "motion", "x": 5, "y": 6])
mac.process(["kind": "input", "action": "button", "code": 1, "down": true])
mac.process(["kind": "wake_display"])
check(mac.power.wakeCount == 1 && sender.testEvents.isEmpty, "no queued click, no repeated wake")
mac.powerChange { $0.displayOff = true }
until("locked dark display advertises wake") { canWake() }
run(2.05)
check(!edge(), "locked wake leaves pointer on Windows")
pump(0.15)
check(mac.power.wakeCount == 2 && sender.testEvents.isEmpty, "locked wake")
mac.powerChange { $0.wakeOnEdge = false }
until("wake preference off") { !canWake() }
mac.process(["kind": "wake_display"])
check(mac.power.wakeCount == 2 && !edge(), "disabled wake rejected")
mac.powerChange {
  $0.wakeOnEdge = true
  $0.displayOff = false
  $0.locked = false
}
until("unlocked control resumes") {
  state(destination).a("devices").first(where: { $0.s("id") == from })?.o("info").b("control")
    == true
}
check(edge(), "can cross after unlocking")
pump(0.2)
check(sender.testEvents.contains { $0.type == .mouseMoved }, "motion after unlocking")
print(
  "PASS Windows-to-Mac edge wake, dark unlocked and locked, wake preference, unlock and re-entry")

// No OS hooks, clipboard, real credentials or hardware. Check the same CGEvent
// builders used by the receiver, including the transition to a new session.
check(Native.send(source,["op":"login_device","id":to]).b("ok"), "enrol specific Windows console")
mac.powerChange { $0.locked = true; $0.displayOff = true }
sender.testLocked = true
sender.testSecure = true
pump(0.12)
sender.testEvents.removeAll()
until("permission does not enable dark input") { canWake() }
check(!edge(), "first touch at sleeping Mac stays local")
mac.powerChange { $0.displayOff = false }
until("trusted keyboard may reach lit lock") {
  state(destination).a("devices").first(where: { $0.s("id") == from })?.o("info")
    .s("login_session").isEmpty == false
}
pump(0.12)
check(mac.v.b("login_input") && !mac.v.b("can_receive"), "manual only")
check(edge(), "second edge on authorized Windows")
pump(0.12)
check(sender.testEvents.contains{$0.type == .mouseMoved}, "login pointer")
sender.testEvents.removeAll()
for down in [1,0] {
  _ = sw_input(destination,1,0,0,0,0,1,Int32(down))
  _ = sw_input(destination,3,0,0,0,0,4,Int32(down))
}
pump(0.15)
let loginTypes=sender.testEvents.map(\.type)
check(loginTypes.contains(.leftMouseDown) && loginTypes.contains(.leftMouseUp), "login mouse left")
check(loginTypes.contains(.keyDown) && loginTypes.contains(.keyUp), "manual login keystroke")
sender.testEvents.removeAll()
_ = sw_input(destination,6,0,0,0,0,2,1)
_ = sw_input(destination,6,0,0,0,0,2,0)
pump(0.10)
check(sender.testEvents.isEmpty, "no side-button paste in lock screen")
sender.testLocked = false
sender.testSecure = false
mac.powerChange { $0.locked = false }
pump(0.12)
sender.testEvents.removeAll()
mac.process(["kind":"input","login":true,"action":"key","code":4,"down":true,"epoch":mac.map.s("epoch")])
check(sender.testEvents.isEmpty,"late login input never delivered to desktop")
// Exercise the real Windows encoder and Mac receiver with simulated secure input.
until("desktop usable") { state(source).b("can_receive") && state(destination).b("can_capture") }
check(edge(), "re-enter desktop after lock")
pump(0.15)
sender.testSecure = true
sender.testEvents.removeAll()
func sendTestKeyAndSideButton() {
  for kind:Int32 in [3,6] {
    for down:Int32 in [1,0] {
      _ = sw_input(destination,kind,0,0,0,0,kind == 3 ? 4 : 2,down)
    }
  }
  pump(0.15)
}
sendTestKeyAndSideButton()
check(sender.testEvents.map(\.type) == [.keyDown,.keyUp], "secure typing with no side-button paste")
sender.testEvents.removeAll()
check(Native.send(source,["op":"login_device","id":""]).b("ok"), "revoke console")
print("PASS opt-in manual lock-screen event routing, side action isolation and stale-input discard (fixture)")

pump(0.12)
sendTestKeyAndSideButton()
check(sender.testEvents.isEmpty, "revocation blocks secure typing immediately")
sender.testSecure=false
sender.syncProtection()
print("PASS secure typing from designated Windows, shortcut isolation and revocation")

// Reproduce an already-authorized app whose running process still reports
// denial. A fresh process may recommend reopening, never enable input itself.
InputBridge.testPermitted = false
mac.refresh()
pump(0.08)
check(!mac.permissions && mac.needsInput && !state(source).b("receiver_ready"), "deny stale running instance")
mac.checkedAccess(nil)
check(!mac.needsReopen && mac.sharingStatus == "键鼠待授权", "no optimistic grant on probe failure")
mac.checkedAccess(false)
check(!mac.needsReopen && !state(source).b("can_receive"), "a real denial is preserved")
mac.checkedAccess(true)
check(mac.needsReopen && mac.sharingStatus == "键鼠待重启" && !state(source).b("receiver_ready"),
      "fresh authorization only offers relaunch")
var reopenRequests = 0
mac.onReopen = { reopenRequests += 1 }
mac.repairAccess()
check(reopenRequests == 1 && !mac.permissions, "one explicit relaunch, no automatic restart")
InputBridge.testPermitted = true
mac.refresh()
pump(0.08)
check(mac.permissions && !mac.needsInput && !mac.needsReopen && state(source).b("can_receive"),
      "actual process grant restores remote input")
mac.checkedAccess(false)
check(mac.permissions && !mac.needsReopen, "late probe cannot override current grant")
print("PASS running and fresh permissions, stale grant, explicit recovery and resumed receiver")
let idleUpdate: J = ["id": "fixture", "active": true, "input_busy": false]
check(Store.idleForUpdate(idleUpdate) && !Store.idleForUpdate([:]), "idle update requires valid state")
for flag in ["remote", "cursor_locked", "input_busy", "pairing", "suspended", "halted", "screen_off"] {
  var busy = idleUpdate
  busy[flag] = true
  check(!Store.idleForUpdate(busy), "defer update during \(flag)")
}
for job in ["pending", "transfers"] {
  var busy = idleUpdate
  busy[job] = [["started": false]]
  check(!Store.idleForUpdate(busy), "defer update for \(job)")
}
print("PASS idle-only update, remote input, lock, drag, pending pairing and saved file offers")

// Exercise the update-only lookup without reading or creating a real identity.
func keychainInteraction() -> Bool {
  var value: DarwinBoolean = true
  check(SecKeychainGetUserInteractionAllowed(&value) == errSecSuccess, "read keychain UI policy")
  return value.boolValue
}
let beforeProbe = keychainInteraction()
for expected in [errSecSuccess, errSecInteractionNotAllowed, errSecItemNotFound, errSecAuthFailed, errSecDecode] {
  var queried = 0
  do {
    let sample = try PairingItem.read(interactive:false) { query, output in
      queried += 1
      let fields = query as NSDictionary
      let context = fields[kSecUseAuthenticationContext] as? LAContext
      check(context?.interactionNotAllowed == true && !keychainInteraction(), "silent identity probe")
      check(fields[kSecReturnData] as? Bool == true, "read access required")
      if expected == errSecSuccess { output?.pointee = Data("test-only".utf8) as CFData }
      return expected == errSecDecode ? errSecSuccess : expected
    }
    check(expected == errSecSuccess && sample == Data("test-only".utf8), "existing identity only")
  } catch {
    check(expected != errSecSuccess && (error as NSError).code == Int(expected), "defer update on lookup failure")
  }
  check(queried == 1 && keychainInteraction() == beforeProbe, "restore keychain UI policy after lookup")
}
print("PASS noninteractive update identity read, denied, missing, malformed, and policy restoration")
for expected in [errSecSuccess, errSecUserCanceled, errSecItemNotFound, errSecDecode] {
  var calls = 0
  do {
    _ = try PairingItem.read(interactive:true) { q, output in
      calls += 1
      let query = q as NSDictionary
      check(query[kSecReturnData] as? Bool == true && query[kSecValueData] == nil, "consent only looks up an existing item")
      if expected == errSecSuccess { output?.pointee = Data("sample".utf8) as CFData }
      return expected == errSecDecode ? errSecSuccess : expected
    }
    check(expected == errSecSuccess, "requires an existing identity")
  } catch {
    check(expected != errSecSuccess && (error as NSError).code == Int(expected), "denial never creates a replacement")
  }
  check(calls == 1, "one consent request")
}
print("PASS explicit upgrade consent is read-only and cannot recreate a missing identity")

for mode in [Native.IdentityMode.update,.launch] {
  for exists in [true,false] {
    for status in [errSecSuccess,errSecItemNotFound,errSecAuthFailed,errSecUserCanceled,
                   errSecInteractionNotAllowed,errSecNotAvailable,errSecDecode] {
      var reads=0,generated=0,writes=0
      let create = mode == .launch && !exists && status == errSecItemNotFound
      do {
        let result = try Native.resolveIdentity(mode,hasProfile:exists,read:{
          reads += 1
          if status != errSecSuccess { throw NSError(domain:NSOSStatusErrorDomain,code:Int(status)) }
          return "old"
        },make:{ generated += 1; return "fresh" },create:{ _ in writes += 1 })
        check(result == (create ? "fresh" : "old") && (create || status == errSecSuccess),
              "successful identity lookup must reuse the old identity")
      } catch {
        check(!create && status != errSecSuccess && (error as NSError).code == Int(status),
              "access failure is distinct from first run")
      }
      check(reads == 1 && generated == (create ? 1 : 0) && writes == generated,
            "no repeated lookup and no regeneration on an update or existing profile")
    }
  }
}
print("PASS 28 fresh, existing and update pairing scenarios, no renewal on denial or profile loss")


// No filtering mouse tap on a receiver, even while Finder has an offer.
let rx: J = ["can_receive":true,"layout":["mouse":true,"keys":true]]
let tx: J = ["can_capture":true,"layout":["mouse":true,"keys":true]]
let keysOnly: J = ["can_capture":true,"layout":["mouse":false,"keys":true]]
let isolatedIO = InputBridge(0) {}
let allMouse = InputBridge.eventMask(mouse:true,keyboard:false,paste:false)
check(allMouse != 0, "source mask contains mouse events")
isolatedIO.update(tx,needPaste:false)
check(isolatedIO.tapMask & allMouse == allMouse, "sender can cross")
isolatedIO.capture(true)
isolatedIO.update(rx,needPaste:false)
check(isolatedIO.tapMask == 0 && isolatedIO.testShowCount == 1, "receiver detaches source and restores cursor")
isolatedIO.update(rx,needPaste:true)
check(isolatedIO.tapMask == 1 << CGEventType.keyDown.rawValue, "pending paste only sees key down")
isolatedIO.update(keysOnly,needPaste:false)
check(isolatedIO.tapMask & allMouse == 0, "keyboard-only source cannot intercept pointer")
InputBridge.testListen = false
isolatedIO.update(tx,needPaste:false)
check(isolatedIO.tapMask == 0 && !InputBridge.allowed(capture:true), "missing listen fails open")
isolatedIO.update(rx,needPaste:true)
check(isolatedIO.tapMask == 0 && isolatedIO.acceptsIncoming && InputBridge.allowed(capture:false),
      "receiving works without input monitoring")
InputBridge.testListen = true
let localMouse = CGEvent(mouseEventSource:nil,mouseType:.leftMouseDown,
                         mouseCursorPosition:CGPoint(x:3,y:4),mouseButton:.left)!
localMouse.setIntegerValueField(.eventSourceUnixProcessID,value:0)
for kind:CGEventType in [.leftMouseDown,.leftMouseUp,.mouseMoved,.rightMouseDown,.scrollWheel] {
  check(!isolatedIO.intercept(kind, localMouse), "receiver passes local mouse unchanged")
}
let localReturn = sender.testReturnSource!
check(localReturn.sourceStateID == .combinedSessionState && localReturn.localEventsSuppressionInterval == 0
      && localReturn.getLocalEventsFilterDuringSuppressionState(.eventSuppressionStateSuppressionInterval)
        .contains([.permitLocalMouseEvents,.permitLocalKeyboardEvents,.permitSystemDefinedEvents]),
      "the return warp must admit immediate local motion, independently of private input posting")
let quartz = isolatedIO.testPostingSource!
// .privateState requests a new state table. Quartz assigns it a unique ID.
check(quartz.sourceStateID != .combinedSessionState && quartz.sourceStateID != .hidSystemState
      && quartz.sourceStateID != sender.testPostingSource?.sourceStateID && localReturn !== quartz,
      "a combined-session return must never change the receiver's private event source")
check(quartz.localEventsSuppressionInterval == 0,"no local suppression interval")
for state:CGEventSuppressionState in [.eventSuppressionStateRemoteMouseDrag,.eventSuppressionStateSuppressionInterval] {
  let filter = quartz.getLocalEventsFilterDuringSuppressionState(state)
  check(filter.contains([.permitLocalMouseEvents,.permitLocalKeyboardEvents,.permitSystemDefinedEvents]),
        "all physical input passes during synthetic drag")
}
print("PASS no receiver mouse filter, role changes, keyboard-only paste and unsuppressed hardware input")

isolatedIO.apply(["action":"button","code":1,"down":true])
isolatedIO.move(["x":341,"y":20])
isolatedIO.apply(["action":"button","code":2,"down":true])
isolatedIO.move(["x":344,"y":20])
isolatedIO.apply(["action":"button","code":2,"down":false])
isolatedIO.apply(["action":"button","code":1,"down":false])
isolatedIO.apply(["action":"button","code":1,"down":true])
isolatedIO.release()
if #available(macOS 27, *) {
  let numbers = isolatedIO.testEvents.map { $0.getIntegerValueField(.mouseEventNumber) }
  check(numbers.count == 8 && numbers[0] > 0 && numbers[2] > numbers[0] && numbers[6] > numbers[2],
        "unique increasing button numbers")
  check(numbers == [numbers[0],numbers[0],numbers[2],numbers[0],numbers[2],numbers[0],numbers[6],numbers[6]],
        "macOS 27 press drag release pair, including overlap and forced release")
}
print("PASS matched native click and drag event numbers, overlapping clicks and forced release")

// Recreate a quiet network with left held while TCC changes. No refresh,
// mouse motion or window activation is required to detect a revoked grant.
pump(0.08)
sender.testEvents.removeAll()
sender.apply(["action":"button","code":1,"down":true])
sender.apply(["action":"key","code":225,"down":true])
check(sender.testPeerActive && sender.testEvents.first?.type == .leftMouseDown,"remote press held")
InputBridge.testPermitted=false
until("permission watcher withdraws stale capability") { !mac.permissions && !state(source).b("receiver_ready") }
check(!sender.testPeerActive && sender.tapMask == 0 && sender.testEvents.suffix(2).map(\.type) == [.leftMouseUp,.flagsChanged],
      "revoke detaches and balances remote button and modifier")
let afterLoss = sender.testEvents.count
sender.recoverTap()
sender.move(["x":3,"y":4])
sender.apply(["action":"button","code":1,"down":true])
check(sender.testEvents.count == afterLoss && sender.tapMask == 0, "no blind re-enable or stale drag")
InputBridge.testPermitted=true
mac.refresh()
pump(0.1)
check(!sender.testPeerActive && mac.permissions && state(source).b("can_receive"), "regrant requires new focus")
mac.prepareSettings()
check(!state(source).b("receiver_ready") && sender.tapMask == 0, "detach before privacy settings")
mac.leftSettings()
pump(0.08)
check(state(source).b("can_receive"),"leaving settings can accept a fresh handoff")
print("PASS idle permission loss during held click and modifier, late callback and privacy settings")

sender.testEvents.removeAll()
sender.apply(["action":"button","code":1,"down":true])
sender.localClickReceived(sender.testEvents.last)
check(sender.testPeerActive && state(source).b("can_receive"),"our own click does not trigger local takeover")
sender.localClickReceived(localMouse)
check(!sender.testPeerActive && sender.testEvents.last?.type == .leftMouseUp &&
      !state(source).b("receiver_ready"),"physical mouse priority cancels remote drag")
pump(0.1)
run(1.65)
pump(0.1)
check(mac.active && state(source).b("can_receive") && !sender.testPeerActive, "fresh entry possible without manual resume")
sender.testEvents.removeAll()
sender.apply(["action":"button","code":1,"down":true])
mac.process(["kind":"input","action":"button","code":2,"down":true],age:0.8)
check(!state(source).b("receiver_ready") &&
      sender.testEvents.map(\.type) == [.leftMouseDown,.leftMouseUp], "stalled dispatcher releases held input without replay")
mac.process(["kind":"input","action":"button","code":1,"down":true])
check(sender.testEvents.count == 2,"stale queued click ignored after release")
run(1.65)
pump(0.08)
check(mac.active && state(source).b("can_receive"), "dispatcher recovery allows a fresh handoff")
print("PASS delayed UI delivery drops stale clicks and balances the held button")
var userDisabled = 0
let testTap = InputBridge(0) { userDisabled += 1 }
testTap.update(tx, needPaste:false)
testTap.capture(true)
testTap.recoverTap(userDisabled:true)
testTap.recoverTap()
check(userDisabled == 1 && testTap.tapMask == 0 && testTap.testShowCount == 1,
      "a user-disabled filter cannot be revived by a late timeout")
sender.testEmergency()
check(!state(source).b("active") && sender.tapMask == 0 && emergency == 1, "native emergency shortcut independent of event tap")
print("PASS local click priority, self-event exclusion, release, cooldown and receiver emergency shortcut")

// A second, isolated desk models Windows disappearing at shutdown. This
// fixture has no Bluetooth manager, global hook, desktop or live key delivery.
do {
  var gate = LoginGate()
  check(!gate.update(connected:false,online:false,eligible:true),"one missing BLE channel stays local")
  check(!gate.update(connected:true,online:true,eligible:true),"desktop wins over BLE")
  check(!gate.update(connected:true,online:false,eligible:true),"network loss is not a reboot")
  check(!gate.update(connected:false,online:false,eligible:true),"physical reconnect required")
  check(!gate.update(connected:true,online:false,eligible:false),"paused source cannot use BLE")
  check(gate.update(connected:true,online:false,eligible:true),"fresh BLE before desktop")
  var reports = LoginReports()
  check(reports.key(225,down:true)?.data == Data([2,0,0,0,0,0,0,0]),"BLE shift")
  check(reports.key(4,down:true)?.data == Data([2,0,4,0,0,0,0,0]),"BLE key report omits USB report prefix")
  check(reports.key(4,down:true) == nil,"no queued OS repeats")
  _ = reports.key(225,down:false)
  check(reports.key(4,down:false) == LoginReports.released[0],"exact key release")
  for k in 4...9 { check(reports.key(k,down:true) != nil,"BLE six-key rollover") }
  check(reports.key(10,down:true) == nil,"no overflow or stuck key")
  check(reports.button(1,down:true)?.data == Data([1,0,0,0]),"BLE button")
  check(reports.move(-300,500).data == Data([1,129,127,0]),"BLE signed movement clamped")
  check(reports.scroll(0.5) == nil && reports.scroll(-1.5)?.data == Data([1,0,0,255]),"BLE high-resolution scroll")
  check(reports.button(1,down:false) == LoginReports.released[1],"BLE pointer release")
  let root = folder.appendingPathComponent("login-desk")
  let pair = Native.send(0,["op":"idle_fixture","dir":root.path])
  guard let nodes = pair["handles"] as? [NSNumber], nodes.count == 3 else { fatalError("BLE test fixture") }
  let a = nodes[0].uint64Value, w = nodes[1].uint64Value, tablet = nodes[2].uint64Value
  defer { for item in [a,tablet] { _ = Native.send(item,["op":"close"]) } }
  let win = state(w).s("id"), me = state(a).s("id"), other = state(tablet).s("id")
  let panels: [J] = state(a).o("layout").a("screens").map { panel in
    var v = panel
    let n = panel.s("node")
    v["x"] = n == me ? 225 : n == win ? (Int(panel.s("id")) ?? 0) * 1440 : 1665
    v["y"] = n == win ? 0 : 960
    return v
  }
  check(Native.send(a,["op":"layout","screens":panels,"source":me,"mouse":true,"keys":true]).b("ok"),"BLE test desk arranged")
  until("fresh BLE desk ready") { state(a).b("source") && state(a).a("devices").allSatisfy { $0.b("ready") } }
  func edge(_ id: String, _ x: Double = 600, _ y: Double = 2, _ dx: Double = 0, _ dy: Double = -5) -> Bool {
    Native.send(a,["op":"windows_login_edge","id":id,"x":x,"y":y,"dx":dx,"dy":dy]).b("hit")
  }
  let desk = state(a)
  let selected = desk.a("devices").first { $0.s("id") == win }!
  check(Store.windowsHint(selected,in:desk) == "向上穿屏","ready LAN Windows shows the actual top edge")
  // Use the actual paired desk here. A sleeping PC and a signed-in but
  // locked PC have different availability, even with two Windows panels.
  check(Native.send(w,["op":"windows_session","locked":true]).b("ok"),"lock the Windows fixture")
  until("locked Windows remains connected without advertising an edge") {
    let view = state(a)
    guard let pc = view.a("devices").first(where: { $0.s("id") == win }) else { return false }
    return pc.b("online") && pc.o("info").b("locked") && !pc.o("info").b("control")
      && Store.windowsHint(pc,in:view) == "请在 Windows 上解锁" && !view.b("remote")
  }
  check(!edge(win),"a live but locked Windows peer cannot fall back to Bluetooth")
  check(Native.send(w,["op":"windows_session","locked":false]).b("ok"),"unlock the Windows fixture")
  check(Native.send(w,["op":"receiver_ready","enabled":true]).b("ok"),"ordinary desktop confirmed")
  until("top edge returns without re-pairing or taking the local pointer") {
    let view = state(a)
    guard let pc = view.a("devices").first(where: { $0.s("id") == win }) else { return false }
    return Store.windowsHint(pc,in:view) == "向上穿屏" && !view.b("remote")
  }
  var unready = selected
  unready["ready"] = false
  check(Store.windowsHint(unready,in:desk) == "同步设备中","online alone cannot promise an input edge")
  unready["info"] = ["locked":true]
  check(Store.windowsHint(unready,in:desk) == "请在 Windows 上解锁","an explicit lock is not desktop readiness")
  unready["online"] = false
  check(Store.windowsHint(unready,in:desk) == "等待屏间上线","never infer login from absent desktop")
  var held = desk
  held["cursor_locked"] = true
  check(Store.windowsHint(selected,in:held) == nil,"no edge prompt during cursor lock")
  let login = WindowsLogin()
  var temporary = selected; temporary["temporary"] = true
  login.begin(temporary,local:me)
  check(!login.pairing,"temporary computer denied")
  login.begin(selected,local:me)
  check(login.pairing && !login.configured && !login.active,"no capture while pairing")
  login.confirm()
  check(!login.configured,"no blind confirmation")
  login.testExpire()
  login.update(desk,available:true)
  check(login.timedOut && !login.observing && !login.configured && !login.pairing
    && login.status.contains("未启用") && login.peer.isEmpty,"timeout leaves ordinary LAN alone")
  login.begin(selected,local:me)
  check(!login.timedOut && login.pairing,"only an explicit retry starts pairing")
  login.disable()
  let id = UUID()
  var packets: [LoginReports.Packet] = []
  login.fakeSend = { packets.append($0); return true }
  login.testConnect(id,win,me,true)
  login.update(desk,available:true)
  check(!login.armed && !edge(win),"online Windows takes priority")
  login.testConnect(id,win,me,false)
  _ = Native.send(w,["op":"close"])
  until("offline Windows before boot") {
    state(a).a("devices").contains { $0.s("id")==win && !$0.b("online") }
  }
  let offline = state(a)
  login.update(offline,available:true)
  check(!login.enter(),"no keyboard or mouse subscription")
  login.testConnect(id,win,me,true)
  check(login.armed && edge(win) && edge(win,1380) && !edge(other) && !edge(win,600,70) &&
        !edge(win,1438,600,40,0),"only the real shared Windows edge, both Windows screens")
  _ = Native.send(a,["op":"cursor_lock","enabled":true])
  check(!edge(win),"cursor lock blocks the BLE edge")
  _ = Native.send(a,["op":"cursor_lock","enabled":false])
  let input = InputBridge(a) {}
  let cb = ClipboardBridge(a,pasteboard:isolated)
  input.board = cb
  input.connectLogin(login)
  input.update(offline,needPaste:false)
  func cross() -> Bool {
    input.move(["warp":true,"x":600,"y":30])
    let e = CGEvent(mouseEventSource:nil,mouseType:.mouseMoved,mouseCursorPosition:CGPoint(x:600,y:0),mouseButton:.left)!
    e.setIntegerValueField(.mouseEventDeltaY,value:-60)
    return input.intercept(.mouseMoved,e)
  }
  check(cross() && login.active && input.testHideCount == 1 && cb.protected && !state(a).b("remote"),
        "login edge hides one pointer, no network owner or clipboard")
  let e = CGEvent(keyboardEventSource:nil,virtualKey:0,keyDown:true)!
  e.flags = []
  check(input.intercept(.keyDown,e) && packets.last?.data == Data([0,0,4,0,0,0,0,0]),"only selected BLE keyboard")
  login.update(desk,available:true)
  let n = packets.count
  run(0.04)
  check(!login.active && !login.armed && input.testShowCount == 1 && !cb.protected &&
        packets.count == n && Array(packets.suffix(2)) == LoginReports.released,
        "automatic handoff releases both reports and cancels stale motion")
  login.update(offline,available:true)
  check(!login.enter(),"a desktop outage must not silently rearm")
  login.testConnect(id,win,me,false)
  login.testConnect(id,win,me,true)
  run(0.24)
  check(cross() && login.active,"second cold boot")
  login.testConnect(id,win,me,false)
  check(!login.active && !cb.protected && input.testHideCount == input.testShowCount,"unplug always returns local input")
  login.testConnect(id,win,me,true)
  run(0.24)
  check(cross() && login.active,"start before Escape")
  let esc = CGEvent(keyboardEventSource:nil,virtualKey:53,keyDown:true)!
  esc.flags = []
  check(input.intercept(.keyDown,esc) && !login.active && !login.armed && !cb.protected,"Escape returns without pausing sharing")
  login.interior()
  check(login.armed,"interior motion rearms edge")
  login.fakeSend = { _ in false }
  check(!login.enter() && !login.active,"no capture when neutral report is blocked")
  login.fakeSend = { packets.append($0); return true }
  run(0.24)
  check(cross() && login.active,"start before secure input")
  input.testSecure = true
  check(input.syncProtection() && !login.active && input.testShowCount == input.testHideCount,"secure input returns control")
  input.testSecure = false; _ = input.syncProtection()
  var revoked = offline
  revoked["devices"] = offline.a("devices").filter { $0.s("id") != win }
  login.update(revoked,available:true)
  check(!login.configured && !login.active && !login.armed,"unpair revokes BLE destination")
  input.stop()
  print("PASS Windows login BLE reports, actual offline layout edge, held-key handoff, disconnect, Esc and revocation")
}
