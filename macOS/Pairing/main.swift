import Foundation
import Security

// No caller-supplied service names, paths or queries. All accesses share a
// serial queue because the legacy SecurityAgent UI policy is process-wide.
private final class Access: NSObject, PairingAccess, NSXPCListenerDelegate {
  private let queue = DispatchQueue(label:"local.screenweave.keychain")
  private let client = PairingPeer.requirement(for:PairingPeer.host)
  func listener(_ listener: NSXPCListener, shouldAcceptNewConnection connection: NSXPCConnection) -> Bool {
    // Login keychain access belongs to the same signed-in user's session.
    // An XPC service in the default, separate audit session must fail closed.
    var session = SecuritySessionId(0)
    guard let client, connection.effectiveUserIdentifier == geteuid(),
          SessionGetInfo(SecuritySessionId.max,&session,nil) == errSecSuccess,
          connection.auditSessionIdentifier == au_asid_t(bitPattern:session) else { return false }
    connection.setCodeSigningRequirement(client)
    connection.exportedInterface = NSXPCInterface(with:PairingAccess.self)
    connection.exportedObject = self
    connection.resume()
    return true
  }
  func read(_ interactive: Bool, reply: @escaping (Int32, Data?) -> Void) {
    queue.async {
      do {
        reply(errSecSuccess,try PairingItem.read(interactive:interactive))
      } catch {
        let e = error as NSError
        reply(e.domain == NSOSStatusErrorDomain ? OSStatus(e.code) : errSecDecode,nil)
      }
    }
  }
  func create(_ identity: Data, reply: @escaping (Int32) -> Void) {
    queue.async { reply(PairingItem.create(identity)) }
  }
}

private let access = Access()
let listener = NSXPCListener.service()
listener.delegate = access
listener.resume()
