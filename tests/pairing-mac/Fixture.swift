import Foundation
import Security

// Both test hosts use a temporary keychain containing a public dummy string.
// The real service never links this file or accepts a store path from a client.
func testKeychain(remove: Bool = false) -> SecKeychain? {
  var base = Bundle.main.bundleURL
  if base.pathExtension == "xpc" {
    for _ in 0..<3 { base.deleteLastPathComponent() }
  }
  guard base.pathExtension == "app" else { return nil }
  base.deleteLastPathComponent()
  guard base.lastPathComponent.hasPrefix("ScreenWeave-Pairing."),
        base == base.resolvingSymlinksInPath() else { return nil }
  let url = base.appendingPathComponent("fixture-only.keychain")
  let password = base.lastPathComponent
  var kc: SecKeychain?
  let exists = ["","-db"].contains { FileManager.default.fileExists(atPath:url.path+$0) }
  if !exists {
    guard !remove, SecKeychainCreate(url.path,UInt32(password.utf8.count),password,false,nil,&kc)
            == errSecSuccess else { return nil }
  } else {
    guard SecKeychainOpen(url.path,&kc) == errSecSuccess else { return nil }
  }
  guard let kc, SecKeychainUnlock(kc,UInt32(password.utf8.count),password,true) == errSecSuccess else { return nil }
  if remove && SecKeychainDelete(kc) != errSecSuccess { return nil }
  return kc
}
