import Foundation
import Security

enum PairingClient {
  private final class Answer: @unchecked Sendable {
    private let lock = NSLock()
    private var value: (OSStatus, Data?)?
    private let ready = DispatchSemaphore(value:0)
    func receive(_ status: OSStatus, _ data: Data?) {
      lock.lock()
      defer { lock.unlock() }
      if value == nil { value = (status,data); ready.signal() }
    }
    func wait(_ seconds: Int) -> (OSStatus, Data?) {
      guard ready.wait(timeout:.now() + .seconds(seconds)) == .success else {
        return (errSecNotAvailable,nil)
      }
      lock.lock()
      defer { lock.unlock() }
      return value ?? (errSecNotAvailable,nil)
    }
  }
  private static func request(interactive: Bool = false,
                              _ send: (PairingAccess, Answer) -> Void) throws -> Data? {
    guard Bundle.main.bundleIdentifier == PairingPeer.host,
          let rule = PairingPeer.requirement(for:PairingPeer.service) else {
      throw NSError(domain:NSOSStatusErrorDomain, code:Int(errSecNotAvailable))
    }
    let result = Answer()
    let connection = NSXPCConnection(serviceName:PairingPeer.service)
    connection.remoteObjectInterface = NSXPCInterface(with:PairingAccess.self)
    connection.setCodeSigningRequirement(rule)
    connection.resume()
    defer { connection.invalidate() }
    guard let service = connection.remoteObjectProxyWithErrorHandler({ _ in
      result.receive(errSecNotAvailable,nil)
    }) as? PairingAccess else {
      throw NSError(domain:NSOSStatusErrorDomain,code:Int(errSecNotAvailable))
    }
    send(service,result)
    let (status,bytes) = result.wait(interactive ? 165 : 6)
    guard status == errSecSuccess else {
      throw NSError(domain:NSOSStatusErrorDomain,code:Int(status))
    }
    return bytes
  }

  static func read(interactive: Bool = false) throws -> String {
    let data = try request(interactive:interactive) { service, answer in
      service.read(interactive, reply:answer.receive)
    }
    guard let data, !data.isEmpty, data.count <= 4096, let value = String(data:data,encoding:.utf8) else {
      throw NSError(domain:NSOSStatusErrorDomain,code:Int(errSecDecode))
    }
    return value
  }
  static func create(_ value: String) throws {
    _ = try request { service, answer in
      service.create(Data(value.utf8)) { answer.receive($0,nil) }
    }
  }
}
