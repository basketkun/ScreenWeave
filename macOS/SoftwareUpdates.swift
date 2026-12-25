import AppKit
import UniformTypeIdentifiers
import CryptoKit
import Foundation
import SwiftUI

/// The public Mac preview ships as source. Do not replace or re-sign the running app.
@MainActor final class SoftwareUpdates: ObservableObject {
  static let shared = SoftwareUpdates()
  @Published private(set) var release: J = [:]
  @Published private(set) var busy = false
  @Published var expanded = false
  @Published private(set) var message = ""
  @Published var fast = UserDefaults.standard.bool(forKey: "updates.fast") {
    didSet { UserDefaults.standard.set(fast, forKey: "updates.fast") }
  }
  @Published var automatic = UserDefaults.standard.object(forKey: "updates.automatic") as? Bool ?? true {
    didSet { UserDefaults.standard.set(automatic, forKey: "updates.automatic") }
  }
  @Published private var later = UserDefaults.standard.string(forKey: "updates.later") ?? ""
  private var build: Int { Int(Bundle.main.infoDictionary?["CFBundleVersion"] as? String ?? "") ?? 0 }
  var newVersion: Bool { release.b("available") }
  var prompt: Bool { newVersion && later != release.s("tag") }
  func deferVersion() {
    later = release.s("tag")
    UserDefaults.standard.set(later, forKey: "updates.later")
  }
  func whenVisible() async {
    guard !CommandLine.arguments.contains("--preview"), !CommandLine.arguments.contains("--self-test") else { return }
    do { try await Task.sleep(nanoseconds: 8_000_000_000) } catch { return }
    let age = Date().timeIntervalSince1970 - UserDefaults.standard.double(forKey: "updates.last")
    if automatic && (age < 0 || age >= 86400) && NSApp.isActive { await check(false) }
  }
  private nonisolated static func fetch(_ address: String, limit: Int) async throws -> Data {
    guard let url = URL(string: address), url.scheme == "https" else { throw URLError(.badURL) }
    let session = URLSession(configuration: .ephemeral)
    defer { session.invalidateAndCancel() }
    var request = URLRequest(url: url, timeoutInterval: limit > 16384 ? 60 : 9)
    request.setValue("ScreenWeave-Updater", forHTTPHeaderField: "User-Agent")
    let (bytes, response) = try await session.bytes(for: request)
    guard (response as? HTTPURLResponse)?.statusCode == 200, response.url?.scheme == "https",
          response.expectedContentLength <= Int64(limit) else { throw URLError(.badServerResponse) }
    var data = Data()
    for try await byte in bytes {
      guard data.count < limit else { throw URLError(.dataLengthExceedsMaximum) }
      data.append(byte)
    }
    return data
  }
  func check(_ manual: Bool) async {
    guard !busy else { return }
    busy = true
    defer { busy = false }
    UserDefaults.standard.set(Date().timeIntervalSince1970, forKey: "updates.last")
    if manual { message = "正在检查…" }
    var request: J = ["op": "update_feed", "platform": "mac", "current": build, "accelerated": fast]
    for address in Native.send(0, request).strings("urls") {
      guard let data = try? await Self.fetch(address, limit: 16384),
            let feed = String(data: data, encoding: .utf8) else { continue }
      request["feed"] = feed
      let value = Native.send(0, request)
      if value.s("tag").isEmpty { continue }
      release = value
      message = newVersion ? value.s("notes") : "已是最新版本"
      return
    }
    if manual { message = fast ? "加速线路暂不可用，请稍后再试" : "无法检查，可在更新设置中选择国内加速" }
  }
  func download() async {
    guard newVersion, !busy else { return }
    let asset = release.o("file")
    busy = true
    defer { busy = false }
    message = "正在下载并校验源码…"
    for address in release.strings("urls") {
      guard let data = try? await Self.fetch(address, limit: asset.i("size")),
            data.count == asset.i("size"),
            SHA256.hash(data: data).map({ String(format: "%02x", $0) }).joined() == asset.s("sha256") else { continue }
      let panel = NSSavePanel()
      panel.nameFieldStringValue = asset.s("name")
      panel.allowedContentTypes = [.zip]
      panel.begin { result in
        guard result == .OK, let path = panel.url else { self.message = "已取消保存"; return }
        do {
          try data.write(to: path, options: .atomic)
          self.message = "已校验。解压后按照 docs/BUILD.md 构建。"
          NSWorkspace.shared.activateFileViewerSelecting([path])
        } catch { self.message = "保存未完成，请检查下载位置" }
      }
      return
    }
    message = "下载或校验未通过，可切换线路后重试"
  }
  func changeRoute() {
    release = [:]
    Task { await check(true) }
  }
}

struct UpdateControls: View {
  @ObservedObject var updates = SoftwareUpdates.shared
  var body: some View {
    MiniLabel("软件更新")
    Surface {
      Setting(updates.newVersion ? "发现新版 " + updates.release.s("tag") : "屏间 · Mac 源码预览",
              "arrow.down.circle.fill", .blue, updates.message.isEmpty ? "下载源码自行构建，保留当前应用与配对。" : updates.message) {
        Button(updates.newVersion ? "下载源码" : "检查更新") {
          Task { if updates.newVersion { await updates.download() } else { await updates.check(true) } }
        }.disabled(updates.busy)
        Button(updates.expanded ? "收起" : "更新设置") { updates.expanded.toggle() }
      }
      if updates.expanded {
        Separator()
        Setting("国内加速", "network", .indigo, "依次尝试 gh-proxy.com 和 ghproxy.net，校验发布签名与文件。") {
          Toggle("", isOn: $updates.fast).labelsHidden().disabled(updates.busy)
            .onChange(of: updates.fast) { _, _ in updates.changeRoute() }
        }
        Separator()
        Setting("自动检查更新", "clock", .blue, "打开窗口时每天最多一次，点击后才下载。") {
          Toggle("", isOn: $updates.automatic).labelsHidden()
        }
      }
    }
  }
}
