import CoreBluetooth
import Foundation

// Bluetooth SIG HID over GATT. The Report Reference descriptor carries the
// report ID. GATT values contain only the payload, unlike a USB interrupt pipe.
struct LoginReports {
  enum Kind { case keyboard, mouse }
  struct Packet: Equatable {
    let kind: Kind
    let data: Data
    init(_ kind: Kind, _ bytes: [UInt8]) { self.kind = kind; data = Data(bytes) }
  }
  static let released: [Packet] = [.init(.keyboard, Array(repeating: 0, count: 8)), .init(.mouse, [0,0,0,0])]
  static let descriptor = Data([
    0x05,0x01, 0x09,0x06, 0xA1,0x01, 0x85,0x01, // keyboard
    0x05,0x07, 0x19,0xE0, 0x29,0xE7, 0x15,0x00, 0x25,0x01,
    0x75,0x01, 0x95,0x08, 0x81,0x02, 0x95,0x01, 0x75,0x08, 0x81,0x01,
    0x95,0x05, 0x75,0x01, 0x05,0x08, 0x19,0x01, 0x29,0x05, 0x91,0x02,
    0x95,0x01, 0x75,0x03, 0x91,0x01,
    0x05,0x07, 0x19,0x00, 0x29,0x73, 0x15,0x00, 0x25,0x73, 0x75,0x08, 0x95,0x06, 0x81,0x00, 0xC0,
    0x05,0x01, 0x09,0x02, 0xA1,0x01, 0x85,0x02, 0x09,0x01, 0xA1,0x00, // mouse
    0x05,0x09, 0x19,0x01, 0x29,0x03, 0x15,0x00, 0x25,0x01,
    0x95,0x03, 0x75,0x01, 0x81,0x02, 0x95,0x01, 0x75,0x05, 0x81,0x01,
    0x05,0x01, 0x09,0x30, 0x09,0x31, 0x09,0x38,
    0x15,0x81, 0x25,0x7F, 0x75,0x08, 0x95,0x03, 0x81,0x06, 0xC0,0xC0
  ] as [UInt8])
  private var mods: UInt8 = 0, buttons: UInt8 = 0
  private var held = Set<UInt8>()
  private var wheel = 0.0
  mutating func key(_ usage: Int, down: Bool) -> Packet? {
    if (224...231).contains(usage) {
      let mask = UInt8(1 << (usage - 224))
      if down { mods |= mask } else { mods &= ~mask }
    } else {
      guard (4...115).contains(usage) else { return nil }
      let u = UInt8(usage)
      if down {
        guard held.count < 6, held.insert(u).inserted else { return nil }
      } else if held.remove(u) == nil { return nil }
    }
    return Packet(.keyboard, [mods, 0] + held.sorted() + Array(repeating:0, count:6-held.count))
  }
  mutating func button(_ code: Int, down: Bool) -> Packet? {
    guard (1...3).contains(code) else { return nil }
    let mask = UInt8(1 << (code - 1))
    if down { buttons |= mask } else { buttons &= ~mask }
    return move(0,0)
  }
  mutating func scroll(_ amount: Double) -> Packet? {
    guard amount.isFinite else { return nil }
    wheel += max(-127, min(127, amount))
    let steps = wheel.rounded(.towardZero)
    wheel -= steps
    return steps == 0 ? nil : move(0,0,steps)
  }
  func move(_ x: Double, _ y: Double, _ scroll: Double = 0) -> Packet {
    func byte(_ x: Double) -> UInt8 {
      UInt8(bitPattern: Int8(x.isFinite ? min(127,max(-127,x.rounded())) : 0))
    }
    return Packet(.mouse, [buttons,byte(x),byte(y),byte(scroll)])
  }
}

// No network, pairing secrets, or persistent input reports. Only an encrypted
// subscription to BOTH input reports is eligible for the user's confirmation.
final class LoginHIDRadio: NSObject, CBPeripheralManagerDelegate {
  typealias Packet = LoginReports.Packet
  private static func id(_ short: String) -> CBUUID {
    CBUUID(string:"0000" + short + "-0000-1000-8000-00805F9B34FB")
  }
  var changed: () -> Void = {}
  var failed: (String) -> Void = { _ in }
  private var manager: CBPeripheralManager?
  private var discovering = false
  private var adding = Set<ObjectIdentifier>()
  private var profiles = [CBMutableService]()
  private var constants = [ObjectIdentifier:Data]()
  private var subscribers = [UUID:CBCentral]()
  private var subscriptions = [UUID:Set<ObjectIdentifier>]()
  private var bootMode = Set<UUID>(), suspended = Set<UUID>()
  private var needsRelease = Set<UUID>()
  private var keyboard, mouse, bootKeys, bootMouse, output, bootOutput, control, mode: CBMutableCharacteristic!
  private var selected: UUID?
  private var pairing = false
  private var requested = false
  private(set) var broadcasting = false
  private(set) var ready = Set<UUID>()
  private var published: Bool { !profiles.isEmpty && adding.isEmpty && manager?.state == .poweredOn }

  func start(selected id: UUID?, pairing: Bool, discover: Bool) {
    selected = id
    self.pairing = pairing
    discovering = discover
    if manager == nil {
      manager = CBPeripheralManager(delegate:self,queue:.main,options:[CBPeripheralManagerOptionShowPowerAlertKey:false])
    } else { advertise() }
  }
  func stop() {
    manager?.delegate = nil
    if manager?.state == .poweredOn { manager?.stopAdvertising(); manager?.removeAllServices() }
    manager = nil
    reset()
  }
  private func reset() {
    profiles.removeAll(); adding.removeAll(); constants.removeAll()
    subscribers.removeAll(); subscriptions.removeAll(); bootMode.removeAll(); suspended.removeAll()
    needsRelease.removeAll(); ready.removeAll(); broadcasting = false; requested = false
  }
  private func advertise() {
    guard published, let manager else { return }
    let wanted = discovering && (pairing || selected != nil) && !ready.contains(where:{ selected == $0 })
    guard wanted != requested else { return }
    requested = wanted
    if wanted {
      manager.startAdvertising([CBAdvertisementDataLocalNameKey:"ScreenWeave",
        CBAdvertisementDataServiceUUIDsKey:[Self.id("1812")]])
    } else {
      manager.stopAdvertising()
      broadcasting = false
    }
  }
  func peripheralManagerDidUpdateState(_ peripheral: CBPeripheralManager) {
    guard peripheral === manager else { return }
    reset()
    changed()
    switch peripheral.state {
    case .poweredOn: publish(peripheral)
    case .unauthorized: failed("请在系统设置的「隐私与安全性 → 蓝牙」中允许屏间。")
    case .unsupported: failed("这台 Mac 不支持作为蓝牙键鼠。")
    case .poweredOff: failed("Mac 蓝牙已关闭。打开蓝牙后会自动重试。")
    default: break
    }
  }
  private func publish(_ peripheral: CBPeripheralManager) {
    func entry(_ id: String, _ data: Data, _ properties: CBCharacteristicProperties = .read,
               ref: [UInt8]? = nil) -> CBMutableCharacteristic {
      var permissions: CBAttributePermissions = []
      if properties.contains(.read) { permissions.insert(.readEncryptionRequired) }
      if properties.contains(.write) || properties.contains(.writeWithoutResponse) { permissions.insert(.writeEncryptionRequired) }
      let ch = CBMutableCharacteristic(type: Self.id(id),properties:properties,value:nil,permissions:permissions)
      if let ref {
        ch.descriptors = [CBMutableDescriptor(type:CBUUID(string:"2908"),value:Data(ref))]
      }
      constants[ObjectIdentifier(ch)] = data
      return ch
    }
    let notify: CBCharacteristicProperties = [.read,.notify,.notifyEncryptionRequired]
    let led: CBCharacteristicProperties = [.read,.write,.writeWithoutResponse]
    keyboard = entry("2A4D",LoginReports.released[0].data,notify,ref:[1,1])
    mouse = entry("2A4D",LoginReports.released[1].data,notify,ref:[2,1])
    output = entry("2A4D",Data([0]),led,ref:[1,2])
    bootKeys = entry("2A22",LoginReports.released[0].data,notify)
    bootMouse = entry("2A33",Data([0,0,0]),notify)
    bootOutput = entry("2A32",Data([0]),led)
    mode = entry("2A4E",Data([1]),[.read,.writeWithoutResponse])
    control = entry("2A4C",Data(),.writeWithoutResponse)
    let hid = CBMutableService(type:Self.id("1812"),primary:true)
    hid.characteristics = [entry("2A4A",Data([0x11,0x01,0,2])),entry("2A4B",LoginReports.descriptor),
      control!,mode!,keyboard!,output!,mouse!,bootKeys!,bootOutput!,bootMouse!]
    let battery = CBMutableService(type:Self.id("180F"),primary:true)
    battery.characteristics = [entry("2A19",Data([100]),notify)]
    let info = CBMutableService(type:Self.id("180A"),primary:true)
    // This is a locally paired, unassigned software device. Do not impersonate
    // a hardware vendor or publish a hardware serial number.
    info.characteristics = [entry("2A29",Data("ScreenWeave".utf8)),
      entry("2A50",Data([1,0xff,0xff,1,0,1,0]))]
    profiles = [hid,info,battery]
    adding = Set(profiles.map(ObjectIdentifier.init))
    for profile in profiles { peripheral.add(profile) }
  }
  func peripheralManager(_ peripheral: CBPeripheralManager, didAdd service: CBService, error: Error?) {
    guard peripheral === manager, adding.remove(ObjectIdentifier(service)) != nil else { return }
    if let error {
      stop(); failed("系统未能注册蓝牙键鼠（\((error as NSError).code)）。本机键鼠保持可用。")
      return
    }
    if adding.isEmpty { advertise(); changed() }
  }
  func peripheralManagerDidStartAdvertising(_ peripheral: CBPeripheralManager, error: Error?) {
    guard peripheral === manager else { return }
    if error != nil { requested = false; failed("无法广播蓝牙键鼠，请检查系统蓝牙。"); return }
    broadcasting = requested && peripheral.isAdvertising
    if !requested { peripheral.stopAdvertising() }
    changed()
  }
  private func allows(_ id: UUID) -> Bool { selected == id || (selected == nil && pairing) }
  func peripheralManager(_ peripheral: CBPeripheralManager, didReceiveRead request: CBATTRequest) {
    guard peripheral === manager else { return }
    let id = request.central.identifier
    guard allows(id), var data = constants[ObjectIdentifier(request.characteristic)] else {
      peripheral.respond(to:request,withResult:.insufficientAuthorization); return
    }
    // Reads always return a neutral report, never what the user typed.
    if request.characteristic === mode { data = Data([bootMode.contains(id) ? 0 : 1]) }
    guard request.offset <= data.count else { peripheral.respond(to:request,withResult:.invalidOffset);return }
    request.value = data.dropFirst(request.offset)
    peripheral.respond(to:request,withResult:.success)
  }
  func peripheralManager(_ peripheral: CBPeripheralManager, didReceiveWrite requests: [CBATTRequest]) {
    guard peripheral === manager, let first = requests.first else { return }
    let id = first.central.identifier
    guard allows(id), requests.allSatisfy({ r in
      guard r.central.identifier == id, r.offset == 0, let value = r.value, value.count == 1 else { return false }
      if r.characteristic === mode || r.characteristic === control { return value.first! <= 1 }
      return r.characteristic === output || r.characteristic === bootOutput
    }) else { peripheral.respond(to:first,withResult:.writeNotPermitted); return }
    for request in requests {
      if request.characteristic === mode {
        if request.value!.first == 0 { bootMode.insert(id) } else { bootMode.remove(id) }
      } else if request.characteristic === control {
        if request.value!.first == 0 { suspended.insert(id) } else { suspended.remove(id) }
      }
    }
    peripheral.respond(to:first,withResult:.success)
    updateReady(id)
  }
  func peripheralManager(_ peripheral: CBPeripheralManager, central: CBCentral, didSubscribeTo ch: CBCharacteristic) {
    let id = central.identifier
    guard peripheral === manager, allows(id),
      ch === keyboard || ch === mouse || ch === bootKeys || ch === bootMouse else { return }
    subscribers[id] = central
    subscriptions[id,default:[]].insert(ObjectIdentifier(ch))
    updateReady(id)
  }
  func peripheralManager(_ peripheral: CBPeripheralManager, central: CBCentral, didUnsubscribeFrom ch: CBCharacteristic) {
    guard peripheral === manager else { return }
    let id = central.identifier
    subscriptions[id]?.remove(ObjectIdentifier(ch))
    if subscriptions[id]?.isEmpty == true {
      subscriptions.removeValue(forKey:id); subscribers.removeValue(forKey:id)
      bootMode.remove(id); suspended.remove(id); needsRelease.remove(id)
    }
    updateReady(id)
  }
  private func updateReady(_ id: UUID) {
    let channels = subscriptions[id] ?? []
    let inputs: [CBMutableCharacteristic] = bootMode.contains(id) ? [bootKeys,bootMouse] : [keyboard,mouse]
    let both = !suspended.contains(id) && inputs.allSatisfy { channels.contains(ObjectIdentifier($0)) }
    if both && allows(id) && !ready.contains(id) {
      ready.insert(id)
      if !neutral(id) { ready.remove(id) }
    } else if !both { ready.remove(id) }
    advertise()
    changed()
  }
  func send(_ frame: Packet, to id: UUID) -> Bool {
    guard id == selected, ready.contains(id), !needsRelease.contains(id) else { return false }
    return write(frame,id)
  }
  private func write(_ frame: Packet, _ id: UUID) -> Bool {
    guard published, let central = subscribers[id], let manager else { return false }
    let boot = bootMode.contains(id)
    let c: CBMutableCharacteristic = frame.kind == .keyboard ? (boot ? bootKeys : keyboard) : (boot ? bootMouse : mouse)
    guard subscriptions[id]?.contains(ObjectIdentifier(c)) == true else { return false }
    let value = boot && frame.kind == .mouse ? Data(frame.data.prefix(3)) : frame.data
    return manager.updateValue(value, for:c, onSubscribedCentrals:[central])
  }
  @discardableResult func neutral(_ id: UUID) -> Bool {
    let keys = write(LoginReports.released[0],id), pointer = write(LoginReports.released[1],id)
    if keys && pointer { needsRelease.remove(id); return true }
    if subscribers[id] != nil { needsRelease.insert(id) }
    return false
  }
  func peripheralManagerIsReady(toUpdateSubscribers peripheral: CBPeripheralManager) {
    guard peripheral === manager else { return }
    for id in Array(needsRelease) where allows(id) && neutral(id) { updateReady(id) }
  }
}
