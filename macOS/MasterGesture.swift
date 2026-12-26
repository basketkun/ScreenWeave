import Foundation
import IOKit.hid

// HID++ 2.0 REPROG_CONTROLS_V4. Use the same action IDs and movement
// threshold as Windows/LogitechPort. Emit a single action on release.
struct MasterGesture {
  enum Phase: Equatable { case began, ended(Int) }
  private var held = false
  private var x = 0, y = 0
  mutating func accept(_ bytes: UnsafeBufferPointer<UInt8>, feature: UInt8) -> Phase? {
    guard feature != 0, bytes.count == 20, bytes[0] == 0x11, bytes[1] == 0xff,
      bytes[2] == feature else { return nil }
    func value(_ i: Int) -> Int {
      Int(Int16(bitPattern: UInt16(bytes[i]) << 8 | UInt16(bytes[i+1])))
    }
    if bytes[3] == 0x10 && held {
      x = max(-32000,min(32000,x + value(4)))
      y = max(-32000,min(32000,y + value(6)))
    } else if bytes[3] == 0 {
      let down = stride(from:4, to:12, by:2).contains { value($0) == 0xc3 }
      guard held != down else { return nil }
      held = down
      if down { x = 0; y = 0; return .began }
      if max(abs(x),abs(y)) < 70 { return .ended(8) }
      return .ended(abs(x) > abs(y) ? (x < 0 ? 15 : 16) : (y < 0 ? 9 : 10))
    }
    return nil
  }
}

// A shared (non-seizing) HID client for one specific Bluetooth product.
// No listening to keyboard devices, no persistent remap, and no polling.
final class MasterGesturePort {
  typealias Phase = MasterGesture.Phase
  private static let queue = DispatchQueue(label:"ScreenWeave.MXGesture",qos:.userInitiated)
  private let delivery: (Phase) -> Void
  private let status: (String) -> Void
  private var manager: IOHIDManager?
  private var device: IOHIDDevice?
  private var feature: UInt8 = 0
  private var stage = Stage.off
  private var generation = 0
  private var owned = false
  private var decoder = MasterGesture()
  private enum Stage { case off, discovering, inspecting, enabling, verifying, active }
  init(delivery:@escaping (Phase)->Void,status:@escaping (String)->Void = { _ in }) {
    self.delivery=delivery
    self.status=status
  }
  static func available(_ report: UnsafeBufferPointer<UInt8>, feature: UInt8) -> Bool {
    // Refuse another driver's diversion or an existing on-device reassignment.
    report.count == 20 && report[0] == 0x11 && report[1] == 0xff && feature != 0
      && report[2] == feature && report[3] == 0x2d && report[4] == 0 && report[5] == 0xc3
      && report[6] == 0 && report[7] == 0 && report[8] == 0
  }
  func start() { Self.queue.async { self.open() } }
  func stop() { Self.queue.async { self.close() } }
  static func finish() {
    // On termination let any outstanding temporary lease be returned.
    let done = DispatchSemaphore(value:0)
    queue.async { done.signal() }
    _ = done.wait(timeout:.now()+0.5)
  }
  private func open() {
    guard manager == nil else { return }
    let m = IOHIDManagerCreate(kCFAllocatorDefault,0)
    let match: [String: Any] = [kIOHIDVendorIDKey:0x046d,kIOHIDProductIDKey:0xb034,
      kIOHIDPrimaryUsagePageKey:1,kIOHIDPrimaryUsageKey:2]
    IOHIDManagerSetDeviceMatching(m,match as CFDictionary)
    let context = Unmanaged.passUnretained(self).toOpaque()
    IOHIDManagerRegisterDeviceMatchingCallback(m,{ ref, result, _, dev in
      guard let ref, result == kIOReturnSuccess else { return }
      Unmanaged<MasterGesturePort>.fromOpaque(ref).takeUnretainedValue().connected(dev)
    },context)
    IOHIDManagerRegisterDeviceRemovalCallback(m,{ ref, _, _, dev in
      guard let ref else { return }
      let port = Unmanaged<MasterGesturePort>.fromOpaque(ref).takeUnretainedValue()
      if port.device === dev { port.clear(); port.status("disconnected") }
    },context)
    IOHIDManagerRegisterInputReportCallback(m,{ ref, result, sender, _, id, bytes, length in
      guard id == 0x11, length == 20, result == kIOReturnSuccess, let ref, let sender else { return }
      let port = Unmanaged<MasterGesturePort>.fromOpaque(ref).takeUnretainedValue()
      guard let dev = port.device, Unmanaged.passUnretained(dev).toOpaque() == sender else { return }
      port.receive(UnsafeBufferPointer(start:bytes,count:length))
    },context)
    IOHIDManagerSetDispatchQueue(m,Self.queue)
    // Keep the raw callback context alive until IOKit finishes cancelling.
    IOHIDManagerSetCancelHandler(m){ [self] in withExtendedLifetime(self) {} }
    manager=m
    let opened = IOHIDManagerOpen(m,IOOptionBits(kIOHIDOptionsTypeNone))
    IOHIDManagerActivate(m)
    if opened != kIOReturnSuccess { close(); status("unavailable") }
  }
  private func connected(_ d:IOHIDDevice) {
    guard manager != nil,device == nil,
      (IOHIDDeviceGetProperty(d,kIOHIDTransportKey as CFString) as? String)?.hasPrefix("Bluetooth") == true
    else { return }
    device=d
    request(.discovering,0,0,[0x1b,0x04])
  }
  private func write(_ index:UInt8,_ function:UInt8,_ args:[UInt8]) -> Bool {
    guard let dev=device else { return false }
    var data:[UInt8]=[0x11,0xff,index,(function << 4) | 0x0d]
    data.append(contentsOf:args)
    data.append(contentsOf:repeatElement(0,count:20-data.count))
    return data.withUnsafeBytes { buffer in
      IOHIDDeviceSetReport(dev,kIOHIDReportTypeOutput,0x11,
        buffer.baseAddress!.assumingMemoryBound(to:UInt8.self),20) == kIOReturnSuccess
    }
  }
  private func request(_ next:Stage,_ index:UInt8,_ op:UInt8,_ args:[UInt8]) {
    stage=next
    generation &+= 1
    let ticket=generation
    guard write(index,op,args) else { release(); status("unavailable"); return }
    Self.queue.asyncAfter(deadline:.now()+0.85){ [weak self] in
      guard let self, self.generation == ticket, self.stage != .active else { return }
      self.release()
      self.status("timeout")
    }
  }
  private func receive(_ b:UnsafeBufferPointer<UInt8>) {
    guard b[0]==0x11,b[1]==0xff else { return }
    if stage == .active {
      if let event=decoder.accept(b,feature:feature) { delivery(event) }
      return
    }
    switch stage {
    case .discovering where b[2]==0 && b[3]==0x0d && b[4] != 0:
      feature=b[4]
      request(.inspecting,feature,2,[0,0xc3])
    case .inspecting where b[2]==feature && b[3]==0x2d && b[4]==0 && b[5]==0xc3:
      guard Self.available(b,feature:feature) else { clear(); status("inUse"); return }
      owned=true
      // Only transient diversion + raw XY, with their respective valid bits.
      request(.enabling,feature,3,[0,0xc3,0x33,0,0])
    case .enabling where b[2]==feature && b[3]==0x3d && b[4]==0 && b[5]==0xc3:
      request(.verifying,feature,2,[0,0xc3])
    case .verifying where b[2]==feature && b[3]==0x2d && b[4]==0 && b[5]==0xc3:
      guard b[6] & 0x11 == 0x11 else { release(); status("unavailable"); return }
      stage = .active
      status("active")
    default:break
    }
  }
  private func clear() {
    generation &+= 1
    device=nil;stage = .off;owned=false;feature=0;decoder=MasterGesture()
  }
  private func release() {
    if owned && feature != 0 { _ = write(feature,3,[0,0xc3,0x22,0,0]) }
    clear()
  }
  private func close() {
    guard let m=manager else { return }
    manager=nil
    release()
    IOHIDManagerCancel(m)
    IOHIDManagerClose(m,0)
  }
}
