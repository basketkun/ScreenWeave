import AppKit

// Services passes its own pasteboard. Never read the user's general clipboard.
// Fallback for Macs without the Finder extension. Show a native menu at the cursor.
final class FileService: NSObject {
  private let present: ([URL]) -> Bool
  init(_ present: @escaping ([URL]) -> Bool) { self.present = present }

  @objc(sendWithScreenWeave:userData:error:)
  func sendWithScreenWeave(_ board: NSPasteboard, userData: String?,
                           error: AutoreleasingUnsafeMutablePointer<NSString?>) {
    let urls = Self.fileURLs(board)
    guard FilePick.valid(urls) else {
      error.pointee = "请一次选择 1 至 128 个本机文件或文件夹。"
      return
    }
    if !present(urls) {
      error.pointee = "请稍后重试，或在屏间的文件传输页发送。"
    }
  }

  private static func fileURLs(_ board: NSPasteboard) -> [URL] {
    let items = board.pasteboardItems ?? []
    guard (1...128).contains(items.count) else { return [] }
    if items.contains(where: { $0.types.contains(.fileURL) }) {
      let urls = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL] ?? []
      // Never silently send a partial selection when another item was text.
      return urls.count == items.count ? urls : []
    }
    let names = NSPasteboard.PasteboardType("NSFilenamesPboardType")
    guard items.count == 1, let paths = board.propertyList(forType: names) as? [String],
          (1...128).contains(paths.count), paths.allSatisfy({ $0.hasPrefix("/") }) else { return [] }
    return paths.map { URL(fileURLWithPath: $0) }
  }
}

// A Services callback can arrive on the main dispatch queue. Running an
// NSMenu tracking loop there can starve the queue that delivers remote input.
// Keep this a normal, nonactivating window for its entire lifetime.
private final class RecipientButton: NSButton {
  private var tracking: NSTrackingArea?
  override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
  override func updateTrackingAreas() {
    super.updateTrackingAreas()
    if let tracking { removeTrackingArea(tracking) }
    let next = NSTrackingArea(rect: .zero, options: [.mouseEnteredAndExited, .activeAlways, .inVisibleRect], owner: self)
    addTrackingArea(next)
    tracking = next
  }
  override func mouseEntered(with event: NSEvent) {
    layer?.backgroundColor = NSColor.controlAccentColor.withAlphaComponent(0.15).cgColor
  }
  override func mouseExited(with event: NSEvent) { layer?.backgroundColor = nil }
}

final class RecipientPanel: NSPanel {
  override var canBecomeKey: Bool { true }
  override var canBecomeMain: Bool { false }
  private let choices: FileMenu
  private var urls: [URL] = []
  private var origin = NSPoint.zero
  private var shown: NSMenu?
  private var outside: Any?
  private var expiry: Timer?
  private var waiting = false
  private var reason: String?
  private let width: CGFloat = 268
  private let row: CGFloat = 34
  private var focusIndex = 0
  private var buttons: [NSButton] = []
  var pending: Bool { !urls.isEmpty }

  init(send: @escaping (FilePick) -> Void) {
    choices = FileMenu(send: send)
    super.init(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel],
               backing: .buffered, defer: false)
    title = "屏间 · 发送到"
    isReleasedWhenClosed = false
    isOpaque = false
    backgroundColor = .clear
    hasShadow = true
    hidesOnDeactivate = false
    level = .popUpMenu
    collectionBehavior = [.transient, .moveToActiveSpace, .fullScreenAuxiliary, .ignoresCycle]
    isExcludedFromWindowsMenu = true
    animationBehavior = .none
  }

  @discardableResult
  func present(_ selection: [URL], at point: NSPoint, targets: [FileTarget], unavailable: String?) -> Bool {
    guard !pending, FilePick.valid(selection) else { return false }
    urls = selection
    origin = point
    drawOptions(targets, unavailable: unavailable)
    guard shown != nil else { dismissPicker(); return false }
    #if !SW_INPUT_TEST
      makeKeyAndOrderFront(nil)
      orderFrontRegardless()
      // Passive mouse-down notifications only. Never install an input filter
      // or listen for global keyboard events to dismiss a chooser.
      outside = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown, .otherMouseDown]) {
        [weak self] _ in self?.dismissPicker()
      }
    #endif
    let timer = Timer(timeInterval: 60, repeats: false) { [weak self] _ in self?.dismissPicker() }
    RunLoop.main.add(timer, forMode: .common)
    expiry = timer
    return true
  }
  func refresh(_ targets: [FileTarget], unavailable: String?) {
    // Allow a cold-start connection to populate an empty chooser. A selectable
    // row never changes to another recipient beneath a moving pointer.
    if pending && waiting && (!targets.isEmpty || reason != unavailable) {
      drawOptions(targets, unavailable: unavailable)
    }
  }
  private func drawOptions(_ targets: [FileTarget], unavailable: String?) {
    let menu = choices.make(targets, urls, inFinder: false, unavailable: targets.isEmpty ? unavailable : nil)
    shown = menu
    guard let menu else { return }
    waiting = targets.isEmpty
    reason = unavailable
    let area = NSScreen.screens.first { $0.frame.contains(origin) }?.visibleFrame
      ?? NSScreen.main?.visibleFrame ?? NSRect(x: 0, y: 0, width: 800, height: 600)
    let listHeight = row * CGFloat(menu.items.count)
    let height = min(listHeight, row * 7) + 43
    let bounds = NSRect(x: max(area.minX + 4, min(origin.x - 8, area.maxX - width - 4)),
                        y: max(area.minY + 4, min(origin.y - height + 5, area.maxY - height - 4)),
                        width: width, height: height)
    setFrame(bounds, display: false)
    let box = NSVisualEffectView(frame: NSRect(origin: .zero, size: bounds.size))
    box.material = .menu
    box.state = .active
    box.wantsLayer = true
    box.layer?.cornerRadius = 12
    box.layer?.masksToBounds = true
    let hint = urls.count == 1 ? urls[0].lastPathComponent : "\(urls.count) 个项目"
    let label = NSTextField(labelWithString: "发送到  ·  " + hint)
    label.font = .systemFont(ofSize: 12, weight: .medium)
    label.textColor = .secondaryLabelColor
    label.lineBreakMode = .byTruncatingMiddle
    label.frame = NSRect(x: 14, y: height - 28, width: width - 50, height: 18)
    box.addSubview(label)
    let close = NSButton(image: NSImage(systemSymbolName: "xmark.circle.fill", accessibilityDescription: "取消发送")!,
                         target: self, action: #selector(dismissPicker))
    close.frame = NSRect(x: width - 32, y: height - 30, width: 24, height: 24)
    close.isBordered = false
    close.contentTintColor = .secondaryLabelColor
    close.setAccessibilityLabel("取消发送")
    box.addSubview(close)
    let scroll = NSScrollView(frame: NSRect(x: 6, y: 6, width: width - 12, height: height - 43))
    scroll.drawsBackground = false
    scroll.hasVerticalScroller = menu.items.count > 7
    scroll.scrollerStyle = .overlay
    let list = NSView(frame: NSRect(x: 0, y: 0, width: width - 12, height: listHeight))
    buttons.removeAll()
    for (index, item) in menu.items.enumerated() {
      let button = RecipientButton(title: item.title, target: self, action: #selector(choose(_:)))
      button.frame = NSRect(x: 0, y: listHeight - row * CGFloat(index + 1), width: width - 12, height: row)
      button.isBordered = false
      button.bezelStyle = .regularSquare
      button.alignment = .left
      button.image = item.image
      button.imagePosition = .imageLeading
      button.imageHugsTitle = true
      button.contentTintColor = .controlAccentColor
      button.font = .systemFont(ofSize: item.isEnabled ? 14 : 12, weight: .medium)
      button.lineBreakMode = .byTruncatingTail
      button.toolTip = item.title
      button.setAccessibilityLabel(item.title)
      button.tag = item.tag
      button.isEnabled = item.isEnabled
      button.wantsLayer = true
      button.layer?.cornerRadius = 7
      list.addSubview(button)
      if item.isEnabled { buttons.append(button) }
    }
    scroll.documentView = list
    scroll.contentView.scroll(to: NSPoint(x: 0, y: max(0, listHeight - scroll.frame.height)))
    box.addSubview(scroll)
    contentView = box
    focusIndex = -1
  }
  override func keyDown(with event: NSEvent) {
    if event.keyCode == 53 { dismissPicker(); return }
    if !buttons.isEmpty && (event.keyCode == 125 || event.keyCode == 126) {
      let step = event.keyCode == 125 ? 1 : -1
      focusIndex = focusIndex < 0 ? (step == 1 ? 0 : buttons.count - 1)
        : (focusIndex + step + buttons.count) % buttons.count
      let button = buttons[focusIndex]
      makeFirstResponder(button)
      button.scrollToVisible(button.bounds)
      return
    }
    if event.keyCode == 36 && buttons.indices.contains(focusIndex) {
      choose(buttons[focusIndex]); return
    }
    super.keyDown(with: event)
  }
  override func cancelOperation(_ sender: Any?) { dismissPicker() }
  override func resignKey() {
    super.resignKey()
    if pending { dismissPicker() }
  }
  @objc private func choose(_ sender: NSButton) {
    guard pending, sender.isEnabled, buttons.contains(where: { $0 === sender }),
          let item = shown?.item(withTag: sender.tag) else { return }
    choices.select(item)
    dismissPicker()
  }
  @objc func dismissPicker() {
    guard pending else { return }
    urls.removeAll()
    buttons.removeAll()
    expiry?.invalidate()
    expiry = nil
    if let outside { NSEvent.removeMonitor(outside) }
    outside = nil
    choices.cancel()
    shown = nil
    orderOut(nil)
    contentView = nil
  }
}
