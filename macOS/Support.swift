import AppKit
import CoreGraphics
import Foundation
import Security
import SwiftUI

typealias J = [String: Any]
extension Dictionary where Key == String, Value == Any {
  func s(_ key: String, _ fallback: String = "") -> String { self[key] as? String ?? fallback }
  func b(_ key: String) -> Bool { (self[key] as? NSNumber)?.boolValue ?? false }
  func i(_ key: String) -> Int { (self[key] as? NSNumber)?.intValue ?? 0 }
  func n(_ key: String) -> Double { (self[key] as? NSNumber)?.doubleValue ?? 0 }
  func o(_ key: String) -> J { self[key] as? J ?? [:] }
  func a(_ key: String) -> [J] { self[key] as? [J] ?? [] }
  func strings(_ key: String) -> [String] { self[key] as? [String] ?? [] }
}
extension String {
  var cleaned: String { trimmingCharacters(in: .whitespacesAndNewlines) }
}
enum Native {
  static func decode(_ p: UnsafeMutablePointer<CChar>?) -> J {
    guard let p else { return [:] }
    defer { sw_free(p) }
    let bytes = Data(bytes: p, count: strlen(p))
    return (try? JSONSerialization.jsonObject(with: bytes)) as? J ?? [:]
  }
  static func send(_ h: UInt64, _ v: J) -> J {
    guard let data = try? JSONSerialization.data(withJSONObject: v) else {
      return ["error": "请求格式错误"]
    }
    return String(decoding: data, as: UTF8.self).withCString { decode(sw_call(h, $0)) }
  }
  // Repeat launches and updates are silent. Only a fresh profile may
  // create a device identity, and only the user's own action may show UI.
  enum IdentityMode { case launch, update }
  static func identity(_ mode: IdentityMode = .launch) throws -> String {
    try resolveIdentity(mode, hasProfile: FileManager.default.fileExists(
      atPath:dataFolder().appendingPathComponent("desk-v1.json").path),
      read:{ try PairingClient.read() },
      make:{ send(0, ["op":"identity"]).s("identity") },
      create:PairingClient.create)
  }
  static func resolveIdentity(_ mode: IdentityMode, hasProfile: Bool, read: () throws -> String,
                              make: () -> String, create: (String) throws -> Void) throws -> String {
    do { return try read() }
    catch let e as NSError where e.domain == NSOSStatusErrorDomain &&
        e.code == Int(errSecItemNotFound) && mode == .launch && !hasProfile {
      let id = make()
      guard !id.isEmpty else { throw NSError(domain:NSOSStatusErrorDomain,code:Int(errSecDecode)) }
      try create(id)
      return id
    }
  }
  static func confirmExistingIdentity() throws {
    _ = try PairingClient.read(interactive:true)
  }
  static func dataFolder() -> URL {
    FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
      .appendingPathComponent("ScreenWeave", isDirectory: true)
  }
  static func downloads() -> URL {
    FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0]
      .appendingPathComponent("屏间", isDirectory: true)
  }
}
enum Monitors {
  static func identifier(_ id: CGDirectDisplayID) -> String {
    if let uuid = CGDisplayCreateUUIDFromDisplayID(id)?.takeRetainedValue() {
      return CFUUIDCreateString(nil, uuid) as String
    }
    return
      "\(CGDisplayVendorNumber(id))-\(CGDisplayModelNumber(id))-\(CGDisplaySerialNumber(id))-\(id)"
  }
  static func key(_ screen: NSScreen) -> CGDirectDisplayID {
    (screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value
      ?? 0
  }
  static func snapshot() -> [J] {
    var count: UInt32 = 0
    CGGetOnlineDisplayList(0, nil, &count)
    var all = [CGDirectDisplayID](repeating: 0, count: Int(count))
    CGGetOnlineDisplayList(count, &all, &count)
    let names = Dictionary(
      uniqueKeysWithValues: NSScreen.screens.map { (key($0), $0.localizedName) })
    var result = [J]()
    let identifiers = Dictionary(grouping: all.prefix(Int(count)), by: identifier)
    for id in all.prefix(Int(count))
    where (CGDisplayIsActive(id) != 0 || names[id] != nil)
      && CGDisplayMirrorsDisplay(id) == kCGNullDirectDisplay
    {
      let r = CGDisplayBounds(id)
      let mode = CGDisplayCopyDisplayMode(id)
      let rotation = Int(CGDisplayRotation(id))
      let w = Int(r.width)
      let h = Int(r.height)
      guard w > 0 && h > 0 else { continue }
      let physW = mode?.pixelWidth ?? w
      let physH = mode?.pixelHeight ?? h
      let rotate = (physW > physH) != (w > h)
      let mirror = all.filter { CGDisplayMirrorsDisplay($0) == id }.map { names[$0] ?? "镜像显示器" }
      let tag = identifier(id)
      let collision = (identifiers[tag]?.count ?? 0) > 1
      var entry: J = [
        "id": collision ? "\(tag)-\(id)" : tag, "name": names[id] ?? "显示器 \(result.count+1)", "x": Int(r.minX),
        "y": Int(r.minY), "w": w, "h": h,
      ]
      entry["pixels_w"] = rotate ? physH : physW
      entry["pixels_h"] = rotate ? physW : physH
      entry["scale"] = Double(rotate ? physH : physW) / Double(w)
      entry["rotation"] = rotation
      entry["primary"] = CGDisplayIsMain(id) != 0
      entry["mirrors"] = mirror
      entry["ambiguous"] =
        collision || CGDisplaySerialNumber(id) == 0
        && all.filter {
          CGDisplayModelNumber($0) == CGDisplayModelNumber(id)
            && CGDisplayVendorNumber($0) == CGDisplayVendorNumber(id)
        }.count > 1
      result.append(entry)
    }
    return result.sorted { a, b in
      a.b("primary") != b.b("primary") ? a.b("primary") : a.i("x") < b.i("x")
    }
  }
  static var overlays = [NSPanel]()
  static func identify(_ state: J) {
    for p in overlays { p.close() }
    overlays.removeAll()
    for screen in NSScreen.screens {
      let native = key(screen)
      let id = identifier(native)
      guard let i = state.o("layout").a("screens").firstIndex(where: {
          $0.s("node") == state.s("id") && [$0.s("id")].contains(where: { $0 == id || $0 == "\(id)-\(native)" })
        }) else { continue }
      let p = NSPanel(
        contentRect: NSRect(x: 0, y: 0, width: 240, height: 176),
        styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
      p.isFloatingPanel = true
      p.level = .screenSaver
      p.backgroundColor = .clear
      p.isOpaque = false
      p.ignoresMouseEvents = true
      p.isReleasedWhenClosed = false
      p.contentView = NSHostingView(
        rootView: VStack(spacing: 4) {
          Text("\(i+1)").font(.system(size: 76, weight: .medium, design: .rounded))
          Text(screen.localizedName).font(.headline).lineLimit(1)
        }.padding().frame(width: 240, height: 176).foregroundColor(.white).background(
          .black.opacity(0.8), in: RoundedRectangle(cornerRadius: 26)))
      p.setFrameOrigin(NSPoint(x: screen.frame.midX - 120, y: screen.frame.midY - 88))
      p.orderFrontRegardless()
      overlays.append(p)
      DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) { [weak p] in p?.orderOut(nil) }
    }
  }
}
func osSymbol(_ os: String) -> String {
  os == "Android" ? "ipad.landscape" : os == "macOS" ? "macmini" : "display"
}
func fileSize(_ size: Int) -> String {
  ByteCountFormatter.string(fromByteCount: Int64(size), countStyle: .file)
}
