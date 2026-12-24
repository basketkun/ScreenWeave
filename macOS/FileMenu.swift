import AppKit

// Both Finder Sync and the built-in Service use the same native menu. Keep a
// click bound to the exact selection and opaque ticket shown by this menu.
struct FileTarget: Codable, Equatable {
  let ticket: String
  let label: String
  let folders: Bool
}

struct FilePick: Codable, Equatable {
  let ticket: String
  let paths: [String]

  static func valid(_ urls: [URL]) -> Bool {
    (1...128).contains(urls.count) && urls.allSatisfy {
      $0.isFileURL && ($0.host == nil || $0.host == "" || $0.host == "localhost") &&
        $0.path.hasPrefix("/") && $0.path != "/" && !$0.path.contains("\0")
    }
  }

  var valid: Bool {
    ticket.utf8.count == 32 && ticket.utf8.allSatisfy { (48...57).contains($0) || (97...102).contains($0) }
      && (1...128).contains(paths.count) && paths.allSatisfy {
        $0.hasPrefix("/") && $0 != "/" && !$0.contains("\0")
      }
  }
}

final class FileMenu: NSObject {
  private var current: [Int: FilePick] = [:]
  private var nextTag = 0
  private let onSend: (FilePick) -> Void
  init(send: @escaping (FilePick) -> Void) { onSend = send }

  func make(_ targets: [FileTarget], _ urls: [URL], inFinder: Bool, unavailable: String? = nil) -> NSMenu? {
    current.removeAll()
    guard FilePick.valid(urls) else { return nil }
    let menu = NSMenu()
    menu.autoenablesItems = false
    let paths = urls.map(\.path)
    let hasDirectory = urls.contains(where: \.hasDirectoryPath) ||
      (targets.contains { !$0.folders } && Self.needsFolderSupport(urls))
    for target in targets where !hasDirectory || target.folders {
      let pick = FilePick(ticket: target.ticket, paths: paths)
      guard pick.valid, !target.label.isEmpty else { continue }
      nextTag &+= 1
      current[nextTag] = pick
      let title = inFinder ? "屏间发送到 " + target.label : target.label
      let item = NSMenuItem(title: title, action: #selector(select(_:)), keyEquivalent: "")
      item.target = self
      item.tag = nextTag
      item.image = NSImage(systemSymbolName: "paperplane", accessibilityDescription: nil)
      menu.addItem(item)
    }
    if menu.items.isEmpty {
      if inFinder { return nil }
      let message = unavailable ?? (hasDirectory ? "暂无可接收文件夹的在线设备" : "暂无可接收文件的在线设备")
      let item = menu.addItem(withTitle: message,
                              action: nil, keyEquivalent: "")
      item.isEnabled = false
    }
    return menu
  }

  // Finder Services sometimes supplies directory URLs without a trailing
  // slash. Check metadata only if a file-only recipient exists, and never
  // let a slow file provider block the menu.
  private final class Metadata {
    let ready = DispatchSemaphore(value: 0)
    var needsFolders = false
  }
  private static func needsFolderSupport(_ urls: [URL]) -> Bool {
    let result = Metadata()
    DispatchQueue.global(qos: .userInitiated).async {
      result.needsFolders = urls.contains {
        (try? $0.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) != false
      }
      result.ready.signal()
    }
    guard result.ready.wait(timeout: .now() + .milliseconds(60)) == .success else { return true }
    return result.needsFolders
  }

  func cancel() { current.removeAll() }

  @objc func select(_ sender: NSMenuItem) {
    guard let pick = current[sender.tag] else { return }
    cancel()
    onSend(pick)
  }
}
