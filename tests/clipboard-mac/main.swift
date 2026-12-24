import AppKit
import Carbon.HIToolbox
import Foundation

// This test uses an isolated, uniquely named pasteboard for both the read and
// write paths. No global keyboard tap, real system clipboard or preference changes.
_ = NSApplication.shared
NSApp.setActivationPolicy(.prohibited)
let folder = FileManager.default.temporaryDirectory.appendingPathComponent(
  "SW-clipboard-" + UUID().uuidString)
let fixture = Native.send(0, ["op": "idle_fixture", "dir": folder.path])
guard let handles = fixture["handles"] as? [NSNumber], handles.count == 3 else {
  fatalError("fixture")
}
let local = handles[0].uint64Value
let peer = handles[1].uint64Value
// The first-pair default now allows automatic text. Select manual mode
// explicitly on the sender for the protected-entry and manual-export tests.
precondition(Native.send(local, ["op": "prefs", "values": ["manual_text": true]]).b("ok"))
precondition(Native.send(local, ["op": "state"]).o("prefs").b("manual_text"))
let isolated = NSPasteboard.withUniqueName()
defer {
  isolated.releaseGlobally()
  for handle in handles { _ = Native.send(handle.uint64Value, ["op": "close"]) }
  try? FileManager.default.removeItem(at: folder)
}
func state(_ handle: UInt64) -> J { Native.send(handle, ["op": "state"]) }
let bridge = ClipboardBridge(local, pasteboard: isolated)
let id = state(local).s("id")
let other = state(peer).s("id")
let epoch = state(local).o("layout").s("epoch")
func event(_ handle: UInt64, _ kind: String, _ seconds: TimeInterval = 2) -> J? {
  let until = Date(timeIntervalSinceNow: seconds)
  while Date() < until {
    let e = Native.decode(sw_wait(handle, 30))
    if e.s("kind") == kind { return e }
  }
  return nil
}
func settle() { RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.29)) }
func own(_ text: String) {
  isolated.clearContents()
  precondition(isolated.setString(text, forType: .string))
}
func receive(_ text: String) {
  precondition(
    Native.send(peer, ["op": "share", "type": "text", "text": text, "to": id, "manual": true]).b(
      "ok"))
  guard let e = event(local, "clip_text") else { fatalError("incoming") }
  bridge.receive(e)
}
func send(_ manual: Bool) {
  bridge.read(["to": other, "epoch": epoch, "manual": manual, "allow": ["text", "image", "files"]])
}
if IsSecureEventInputEnabled() {
  own("isolated before lock")
  bridge.updateSession(state(local))
  own("local during lock")
  send(true)
  precondition(event(peer, "clip_text", 0.4) == nil)
  receive("remote during lock")
  settle()
  precondition(isolated.string(forType: .string) == "local during lock")
  print("PASS secure input isolation on named pasteboard. Unlocked tests deferred until the session is active.")
} else {
  bridge.updateSession(state(local))
  let config = #"{"mcpServers":{"screenweave":{}}}"#
  precondition(ClipboardBridge.copyConfiguration(config, to: isolated))
  precondition(isolated.string(forType: .string) == config)
  send(true)
  precondition(event(peer, "clip_text", 0.35) == nil)
  print("PASS local MCP configuration can be pasted here and is excluded from peer transfer")
  own("previous local")
  bridge.updateSession(state(local))
  receive("pending before secure input")
  bridge.setInputProtection(true)
  settle()
  precondition(isolated.string(forType: .string) == "previous local")
  own("copied during protected entry")
  send(true)
  precondition(event(peer, "clip_text", 0.15) == nil)
  receive("remote during protected entry")
  bridge.offerFiles(["id": "protected"])
  precondition(!bridge.hasFiles)
  bridge.setInputProtection(false)
  settle()
  precondition(isolated.string(forType: .string) == "copied during protected entry")
  send(false)
  precondition(event(peer, "clip_text", 0.15) == nil)
  print("PASS secure transition invalidates delayed writes, file offers and automatic export")
  send(false)
  precondition(event(peer, "clip_text", 0.15) == nil)
  let sample = "多行文字🟣\n  abc123 · https://example.org"
  own(sample)
  send(false)
  precondition(event(peer, "clip_text", 0.15) == nil)
  send(true)
  precondition(event(peer, "clip_text")?.s("text") == sample)
  receive("remote candidate")
  own("new local")
  settle()
  precondition(isolated.string(forType: .string) == "new local")
  receive("new local")
  let stamp = isolated.changeCount
  settle()
  precondition(stamp == isolated.changeCount)
  receive("safe remote")
  settle()
  precondition(
    isolated.string(forType: .string) == "safe remote"
      && isolated.types?.contains(ClipboardBridge.origin) == true)
  send(false)
  precondition(event(peer, "clip_text", 0.15) == nil)
  let hidden = NSPasteboardItem()
  hidden.setString("test sample only", forType: .string)
  hidden.setString("1", forType: NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType"))
  isolated.clearContents()
  precondition(isolated.writeObjects([hidden]))
  send(true)
  precondition(event(peer, "clip_text", 0.15) == nil)
  receive("protected board")
  settle()
  precondition(isolated.string(forType: .string) == "test sample only")
  // Delay completion at the UI boundary. A copy while data is in flight wins,
  // including when the image was new enough to supersede an earlier remote write.
  let png = URL(fileURLWithPath: "Android/app/src/main/res/drawable-nodpi/ic_launcher.png")
  let pngBytes = try Data(contentsOf: png)
  func download() -> J {
    let status = Native.send(
      peer, ["op": "share", "type": "image", "to": id, "manual": true, "paths": [png.path]])
    precondition(status.b("ok"), status.s("error"))
    guard let start = event(local, "clip_begin") else { fatalError("missing image offer") }
    bridge.beginImage(start)
    guard let data = event(local, "clip_image") else { fatalError("missing image data") }
    precondition(!start.s("id").isEmpty && start.s("id") == data.s("id"))
    return data
  }
  own("before download")
  let beforeCopy = download()
  own("正在用微信输入法输入的新文本")
  bridge.receive(beforeCopy)
  settle()
  precondition(isolated.string(forType: .string) == "正在用微信输入法输入的新文本")
  precondition(!FileManager.default.fileExists(atPath: beforeCopy.s("path")))
  let obsolete = download()
  receive("newer remote text")
  bridge.receive(obsolete)
  settle()
  precondition(isolated.string(forType: .string) == "newer remote text")
  precondition(!FileManager.default.fileExists(atPath: obsolete.s("path")))
  let complete = download()
  bridge.receive(complete)
  settle()
  precondition(isolated.data(forType: .png) == pngBytes)
  precondition(isolated.types?.contains(ClipboardBridge.origin) == true)
  precondition(!FileManager.default.fileExists(atPath: complete.s("path")))
  own("retain")
  receive("paused")
  _ = Native.send(local, ["op": "pause", "paused": true])
  settle()
  precondition(isolated.string(forType: .string) == "retain")
  print(
    "PASS isolated native pasteboard: manual-only, Unicode, concurrent local copy, deduplication, origin tag, concealed content, late image, image supersession, PNG round trip and pause"
  )
}
