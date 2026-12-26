import Foundation
import Security

// Finder Sync runs sandboxed. The app group contains only a local socket, no
// manifest or paths on disk. Check the two signed peers before exchanging data.
struct FinderChannel {
  let path: String
  let authenticate: (Int32) -> Bool
  static let maximum = 256 * 1024

  static func configured(peer: String) -> FinderChannel? {
    guard let group = Bundle.main.object(forInfoDictionaryKey: "ScreenWeaveFinderGroup") as? String,
          let team = group.split(separator: ".").first, team.count == 10,
          team.utf8.allSatisfy({ (48...57).contains($0) || (65...90).contains($0) }),
          let root = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: group)
    else { return nil }
    let rule = "anchor apple generic and identifier \"\(peer)\" and certificate leaf[subject.OU] = \"\(team)\""
    var requirement: SecRequirement?
    guard SecRequirementCreateWithString(rule as CFString, [], &requirement) == errSecSuccess,
          let requirement else { return nil }
    return FinderChannel(path: root.appendingPathComponent("send.sock").path) {
      verified($0, requirement)
    }
  }

  static func verified(_ fd: Int32, _ requirement: SecRequirement) -> Bool {
    var user: uid_t = 0, group: gid_t = 0
    var token = audit_token_t(), length = socklen_t(MemoryLayout<audit_token_t>.size)
    guard getpeereid(fd, &user, &group) == 0, user == getuid(),
          getsockopt(fd, SOL_LOCAL, LOCAL_PEERTOKEN, &token, &length) == 0,
          length == MemoryLayout<audit_token_t>.size else { return false }
    let data = withUnsafeBytes(of: token) { Data($0) }
    var code: SecCode?
    let attrs = [kSecGuestAttributeAudit as String: data] as CFDictionary
    guard SecCodeCopyGuestWithAttributes(nil, attrs, [], &code) == errSecSuccess, let code else { return false }
    return SecCodeCheckValidity(code, [], requirement) == errSecSuccess
  }

  func open(server: Bool) -> Int32? {
    var addr = sockaddr_un()
    let bytes = Array(path.utf8) + [UInt8(0)]
    guard bytes.count <= MemoryLayout.size(ofValue: addr.sun_path) else { return nil }
    addr.sun_family = sa_family_t(AF_UNIX)
    addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
    withUnsafeMutableBytes(of: &addr.sun_path) { $0.copyBytes(from: bytes) }
    let fd = socket(AF_UNIX, SOCK_STREAM, 0)
    guard fd >= 0 else { return nil }
    configure(fd)
    let length = socklen_t(addr.sun_len)
    if server {
      var info = stat()
      if lstat(path, &info) == 0 {
        guard info.st_uid == getuid(), (info.st_mode & S_IFMT) == S_IFSOCK, unlink(path) == 0
        else { close(fd); return nil }
      }
    }
    let ok = withUnsafePointer(to: &addr) { ptr in
      ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) {
        server ? Darwin.bind(fd, $0, length) : Darwin.connect(fd, $0, length)
      }
    }
    guard ok == 0 else { close(fd); return nil }
    if server {
      guard chmod(path, 0o600) == 0, listen(fd, 8) == 0, fcntl(fd, F_SETFL, O_NONBLOCK) == 0
      else { close(fd); unlink(path); return nil }
    } else if !authenticate(fd) { close(fd); return nil }
    return fd
  }

  func configure(_ fd: Int32) {
    var one: Int32 = 1, limit = timeval(tv_sec: 0, tv_usec: 350000)
    _ = fcntl(fd, F_SETFD, FD_CLOEXEC)
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout.size(ofValue: one)))
    for option in [SO_RCVTIMEO, SO_SNDTIMEO] {
      setsockopt(fd, SOL_SOCKET, option, &limit, socklen_t(MemoryLayout.size(ofValue: limit)))
    }
  }

  static func write(_ fd: Int32, _ data: Data) -> Bool {
    guard data.count <= maximum else { return false }
    return data.withUnsafeBytes { raw in
      var n = 0
      while n < data.count {
        let count = Darwin.write(fd, raw.baseAddress!.advanced(by: n), data.count - n)
        guard count > 0 else { return false }
        n += count
      }
      return shutdown(fd, SHUT_WR) == 0
    }
  }

  static func read(_ fd: Int32) -> Data? {
    var result = Data(), chunk = [UInt8](repeating: 0, count: 8192)
    while result.count <= maximum {
      let n = Darwin.read(fd, &chunk, chunk.count)
      if n == 0 { return result }
      if n < 0 { break }
      result.append(chunk, count: n)
    }
    return nil
  }

  // A bare half-close can leave both ends of a local socket waiting for
  // input until their timeouts. A distinct byte wakes the reader, carries
  // no user paths, and cannot be mistaken for a JSON file selection.
  static let listRequest = Data([0])
  static func isListRequest(_ data: Data) -> Bool { data == listRequest || data.isEmpty }

  private func exchange(_ request: Data) -> Data? {
    guard let fd = open(server: false) else { return nil }
    defer { close(fd) }
    guard Self.write(fd, request) else { return nil }
    return Self.read(fd)
  }

  static func queryTargets(_ ask: (Data) -> Data?) -> [FileTarget] {
    guard let reply = ask(listRequest) else { return [] }
    // A previous host closes an unknown request without a response. Only
    // retry that read-only query, never an error, a valid [] or a file pick.
    guard let data = reply.isEmpty ? ask(Data()) : reply,
          let items = try? JSONDecoder().decode([FileTarget].self, from: data) else { return [] }
    return items
  }
  func targets() -> [FileTarget] { Self.queryTargets(exchange) }
  func deliver(_ pick: FilePick) -> Bool {
    guard pick.valid, let data = try? JSONEncoder().encode(pick) else { return false }
    return exchange(data) == Data([1])
  }
}

final class FinderServer {
  private let source: DispatchSourceRead
  private let lock = NSLock()
  private var targets: [FileTarget] = []
  private let channel: FinderChannel
  private let send: (FilePick) -> Void

  init?(_ channel: FinderChannel, send: @escaping (FilePick) -> Void) {
    guard let socket = channel.open(server: true) else { return nil }
    self.channel = channel
    self.send = send
    let queue = DispatchQueue(label: "local.screenweave.finder")
    source = DispatchSource.makeReadSource(fileDescriptor: socket, queue: queue)
    source.setEventHandler { [weak self] in
      let client = Darwin.accept(socket, nil, nil)
      guard client >= 0 else { return }
      defer { close(client) }
      _ = fcntl(client, F_SETFL, 0)
      self?.handle(client)
    }
    source.setCancelHandler { close(socket) }
    source.resume()
  }

  func update(_ items: [FileTarget]) {
    lock.lock(); defer { lock.unlock() }
    targets = items
  }

  private func handle(_ fd: Int32) {
    channel.configure(fd)
    guard channel.authenticate(fd), let data = FinderChannel.read(fd) else { return }
    lock.lock()
    let current = targets
    lock.unlock()
    if FinderChannel.isListRequest(data) {
      if let items = try? JSONEncoder().encode(current) { _ = FinderChannel.write(fd, items) }
    } else if let pick = try? JSONDecoder().decode(FilePick.self, from: data), pick.valid {
      // Send once, even if Finder closes the socket before receiving the ACK.
      send(pick)
      _ = FinderChannel.write(fd, Data([1]))
    }
  }
  deinit { source.cancel(); unlink(channel.path) }
}
