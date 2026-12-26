import Foundation
import LocalAuthentication
import Security

// This is the original file-based login keychain item. A change to the UI,
// pointer code or a release number never migrates, exports or replaces it.
enum PairingItem {
  private static var query: [String:Any] {
    #if SW_PAIRING_FIXTURE
    let service = "local.screenweave.test-pairing.v1"
    #else
    let service = "local.screenweave.identity.v1"
    #endif
    return [kSecClass as String:kSecClassGenericPassword,
            kSecAttrAccount as String:"local",
            kSecAttrService as String:service,
            kSecAttrSynchronizable as String:false]
  }

  // The login keychain can prompt separately from LAContext. Keep this
  // process-wide policy inside the serial, short-lived pairing service.
  private static func silent(_ work: () -> OSStatus) -> OSStatus {
    var prior: DarwinBoolean = true
    guard SecKeychainGetUserInteractionAllowed(&prior) == errSecSuccess,
          SecKeychainSetUserInteractionAllowed(false) == errSecSuccess else { return errSecInteractionNotAllowed }
    defer { _ = SecKeychainSetUserInteractionAllowed(prior.boolValue) }
    return work()
  }

  static func read(interactive: Bool,
                   lookup: (CFDictionary, UnsafeMutablePointer<CFTypeRef?>?) -> OSStatus = SecItemCopyMatching
  ) throws -> Data {
    var get = query
    #if SW_PAIRING_FIXTURE
    guard let fixture = testKeychain() else {
      throw NSError(domain:NSOSStatusErrorDomain,code:Int(errSecNotAvailable))
    }
    get[kSecMatchSearchList as String] = [fixture]
    #endif
    get[kSecReturnData as String] = true
    var item: CFTypeRef?
    let status: OSStatus
    if interactive {
      status = lookup(get as CFDictionary,&item)
    } else {
      let context = LAContext()
      context.interactionNotAllowed = true
      get[kSecUseAuthenticationContext as String] = context
      status = silent { lookup(get as CFDictionary,&item) }
    }
    guard status == errSecSuccess, let data = item as? Data, !data.isEmpty, data.count <= 4096,
          String(data:data,encoding:.utf8) != nil else {
      throw NSError(domain:NSOSStatusErrorDomain,code:Int(status == errSecSuccess ? errSecDecode : status))
    }
    return data
  }

  static func create(_ identity: Data) -> OSStatus {
    guard !identity.isEmpty, identity.count <= 4096 else { return errSecParam }
    var add = query
    #if SW_PAIRING_FIXTURE
    guard let fixture = testKeychain() else { return errSecNotAvailable }
    add[kSecUseKeychain as String] = fixture
    #endif
    add[kSecValueData as String] = identity
    add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
    // Add only. Never update an existing item or widen its access.
    return silent { SecItemAdd(add as CFDictionary,nil) }
  }
}
