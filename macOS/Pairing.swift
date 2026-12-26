import Foundation
import Security
import CryptoKit

// Private to the app bundle. No Mach service, login item or network port.
// The service only accepts requests from this app, signed by its own signer.
@objc(SWPairingAccess) protocol PairingAccess {
  func read(_ interactive: Bool, reply: @escaping (Int32, Data?) -> Void)
  func create(_ identity: Data, reply: @escaping (Int32) -> Void)
}

enum PairingPeer {
  #if SW_PAIRING_FIXTURE
  static let host = "local.screenweave.pairing-test"
  #else
  static let host = "local.screenweave.mac"
  #endif
  static let service = host + ".pairing"

  // Bind both ends before resuming. A bundle identifier or a PID alone
  // cannot authenticate either the client or the service. Security's code
  // requirement language takes a certificate's SHA-1 fingerprint here.
  static func requirement(for peer: String) -> String? {
    var code: SecCode?
    var raw: CFDictionary?
    var binary: SecStaticCode?
    var parsed: SecRequirement?
    guard SecCodeCopySelf([], &code) == errSecSuccess, let code,
          SecCodeCopyStaticCode(code, [], &binary) == errSecSuccess, let binary,
          SecCodeCopySigningInformation(binary, SecCSFlags(rawValue:kSecCSSigningInformation), &raw) == errSecSuccess,
          let info = raw as? [String:Any],
          let certs = info[kSecCodeInfoCertificates as String] as? [SecCertificate],
          let leaf = certs.first else { return nil }
    let pin = Insecure.SHA1.hash(data:SecCertificateCopyData(leaf) as Data)
      .map { String(format:"%02x",$0) }.joined()
    let rule = "identifier \"\(peer)\" and certificate leaf = H\"\(pin)\""
      + " and !(entitlement[\"com.apple.security.get-task-allow\"] exists)"
    guard SecRequirementCreateWithString(rule as CFString, [], &parsed) == errSecSuccess else { return nil }
    return rule
  }
}
