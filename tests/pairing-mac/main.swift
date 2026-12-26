import Foundation
import Security
let sample = "ScreenWeave-XPC-test-value-only"
func expect(_ ok: Bool, _ name: String) {
  if !ok { print("FAIL \(name)"); exit(1) }
  print("PASS \(name)")
}
do {
  let action = CommandLine.arguments.last
  switch action {
  case "create":
    do { _ = try PairingClient.read(); exit(2) }
    catch { expect((error as NSError).code == Int(errSecItemNotFound), "missing test item") }
    try PairingClient.create(sample)
    do { try PairingClient.create("must-never-overwrite"); exit(3) }
    catch { expect((error as NSError).code == Int(errSecDuplicateItem), "add cannot overwrite") }
    expect(try PairingClient.read() == sample, "new temporary item")
  case "read":
    expect(try PairingClient.read() == sample, "new client and service read silently")
  case "remove":
    expect(testKeychain(remove:true) != nil, "temporary keychain removed")
  case "wrong-client":
    // Send directly so this checks the service's own validation of a different
    // bundle signed with the correct test certificate, not the client's guard.
    let reply = DispatchSemaphore(value:0)
    let connection = NSXPCConnection(serviceName:PairingPeer.service)
    connection.remoteObjectInterface = NSXPCInterface(with:PairingAccess.self)
    connection.resume()
    let remote = connection.remoteObjectProxyWithErrorHandler { _ in reply.signal() } as! PairingAccess
    remote.read(false) { _,_ in exit(4) }
    expect(reply.wait(timeout:.now()+5) == .success, "service rejects a different app from the same signer")
    connection.invalidate()
  case "reject":
    do { _ = try PairingClient.read(); exit(5) }
    catch { expect((error as NSError).code == Int(errSecNotAvailable), "untrusted peer rejected") }
  default: exit(6)
  }
} catch {
  print("FAIL pairing fixture status \((error as NSError).code)")
  exit(1)
}
