import AppKit
import FinderSync

@objc(ScreenWeaveFinder)
final class ScreenWeaveFinder: FIFinderSync {
  private let channel = FinderChannel.configured(peer: "local.screenweave.mac")
  private lazy var choices = FileMenu { [weak self] pick in
    guard let channel = self?.channel else { return }
    DispatchQueue.global(qos: .userInitiated).async {
      // A missing reply is never retried. The host reports acceptance or
      // rejection in its status item, without opening the main window.
      _ = channel.deliver(pick)
    }
  }
  override init() {
    super.init()
    // No directory enumeration, badges, or background file observation.
    var roots: Set<URL> = [URL(fileURLWithPath: "/Volumes", isDirectory: true)]
    if let home = getpwuid(getuid())?.pointee.pw_dir {
      roots.insert(URL(fileURLWithPath: String(cString: home), isDirectory: true))
    }
    FIFinderSyncController.default().directoryURLs = roots
  }

  override func menu(for menuKind: FIMenuKind) -> NSMenu? {
    guard menuKind == .contextualMenuForItems, let channel,
          let urls = FIFinderSyncController.default().selectedItemURLs(), FilePick.valid(urls)
    else { return nil }
    // A stalled host must never hang Finder or show a cached recipient.
    let reply = Reply()
    DispatchQueue.global(qos: .userInitiated).async {
      reply.targets = channel.targets()
      reply.ready.signal()
    }
    guard reply.ready.wait(timeout: .now() + .milliseconds(100)) == .success,
          let menu = choices.make(reply.targets, urls, inFinder: true) else { return nil }
    for item in menu.items {
      item.target = self
      item.action = #selector(send(_:))
    }
    return menu
  }

  private final class Reply {
    let ready = DispatchSemaphore(value: 0)
    var targets: [FileTarget] = []
  }

  @objc private func send(_ sender: NSMenuItem) { choices.select(sender) }
}
