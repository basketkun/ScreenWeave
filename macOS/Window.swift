import AppKit
import SwiftUI

struct WindowView: View {
  @ObservedObject private var updates = SoftwareUpdates.shared
  @ObservedObject var store: Store
  var body: some View {
    HStack(spacing: 0) {
      Sidebar(store: store).frame(width: 201)
      Rectangle().fill(Ink.line).frame(width: 0.65)
      ZStack(alignment: .bottom) {
        Ink.content
        VStack(alignment: .leading, spacing: 0) {
          HStack {
            Text(store.section.rawValue).font(.system(size: 23, weight: .semibold)).tracking(-0.6)
            Spacer()
            if updates.prompt && store.section != .privacy {
              Button("有新版本") { store.section = .privacy }
              Button("稍后") { updates.deferVersion() }.buttonStyle(.plain)
            }
            Button(action: store.toggle) {
              Label(
                store.active ? "暂停共享" : "恢复共享",
                systemImage: store.active ? "pause.fill" : "play.fill")
            }.buttonStyle(SoftButton(strong: !store.active)).disabled(
              store.v.b("leader_alive") == false || (!store.lead && store.map.b("paused")))
          }.padding(.top, 29).padding(.bottom, 19).padding(.horizontal, 29)
          ScrollView {
            VStack(alignment: .leading, spacing: 18) {
              if !store.v.b("leader_alive") && !store.v.isEmpty {
                Surface {
                  Setting("主设备离线", "pause.fill", .orange, "已暂停键鼠、剪贴板和文件。可在所有剩余设备上指定同一台新主设备。") {
                    Button("由本机接任") { store.act(["op": "lead", "id": store.me]) }
                  }
                }
              }
              if !store.v.s("request").isEmpty && store.lead {
                Surface {
                  Setting("\(store.name(store.v.s("request"))) 请求接任", "rectangle.2.swap", .indigo) {
                    Button("忽略") { store.act(["op": "dismiss_request"]) }
                    Button("同意") { store.act(["op": "lead", "id": store.v.s("request")]) }
                  }
                }
              }
              if !store.startProblem.isEmpty {
                if store.confirmPairing {
                  Setting("恢复设备连接", "key.fill", .orange, store.startProblem) {
                    Button(store.checkingPairing ? "等待确认…" : "允许读取配对", action: store.allowExistingPairing)
                      .disabled(store.checkingPairing)
                  }
                } else {
                  Text(store.startProblem).foregroundStyle(.red).textSelection(.enabled)
                }
              }
              switch store.section {
              case .screens: Screens(store: store, confirm: $store.confirmReset)
              case .sharing: Sharing(store: store)
              case .clipboard: ClipboardSettings(store: store)
              case .agent: AgentSettings(store: store)
              case .transfer: TransfersView(store: store)
              case .privacy: Privacy(store: store)
              }
            }.padding(.horizontal, 29).padding(.bottom, 32)
          }
        }
        if !store.toast.isEmpty {
          Text(store.toast).font(.system(size: 12, weight: .medium)).padding(.horizontal, 15)
            .padding(.vertical, 10).background(.regularMaterial, in: Capsule()).shadow(
              color: .black.opacity(0.12), radius: 8, y: 3
            ).padding(.bottom, 15).allowsHitTesting(false)
        }
      }
    }.frame(minWidth: 835, minHeight: 610).ignoresSafeArea(.container, edges: .top)
      .tint(Ink.accent)
      .task { await updates.whenVisible() }
      .sheet(isPresented: $store.add, onDismiss: { store.pairing(false) }) {
        PairView(store: store)
      }
      .alert(
        "无法完成操作",
        isPresented: Binding(
          get: { !store.error.isEmpty && !store.add }, set: { _ in store.error = "" })
      ) {
        Button("好", role: .cancel) { store.error = "" }
      } message: {
        Text(store.error)
      }
      .alert("重新排列所有屏幕？", isPresented: $store.confirmReset) {
        Button("取消", role: .cancel) {}
        Button("按系统布局重排") {
          store.selected = ""
          store.act(["op": "reset_layout"])
        }
      } message: {
        Text("只调整屏间中的位置，各台设备原有的显示设置会保留。")
      }
  }
}
struct Sidebar: View {
  @ObservedObject var store: Store
  var body: some View {
    VStack(alignment: .leading, spacing: 0) {
      HStack(spacing: 10) {
        Image(nsImage: Bundle.main.image(forResource: "AppIcon") ?? NSApp.applicationIconImage)
          .resizable().frame(width: 40, height: 40)
        VStack(alignment: .leading, spacing: 2) {
          Text("屏间").font(.system(size: 19, weight: .semibold))
          Text("ScreenWeave").font(.system(size: 11, weight: .medium)).foregroundStyle(.secondary)
        }
      }.padding(.leading, 17).padding(.top, 46).padding(.bottom, 22)
      VStack(spacing: 3) {
        ForEach(SectionID.allCases) { section in
          let sel = section == store.section
          Button {
            store.section = section
          } label: {
            HStack(spacing: 11) {
              Image(systemName: section.icon).font(.system(size: 15, weight: .medium)).frame(
                width: 21
              ).foregroundStyle(sel ? .white : Ink.blue)
              Text(section.rawValue).font(.system(size: 13.5, weight: sel ? .medium : .regular))
              Spacer()
              if section == .transfer && !store.v.a("transfers").isEmpty {
                Text("\(store.v.a("transfers").count)").font(.caption).padding(.horizontal, 5)
                  .background(.thinMaterial, in: Capsule())
              }
            }.padding(.horizontal, 11).frame(height: 35).contentShape(Rectangle()).foregroundStyle(
              sel ? .white : Color.primary
            )
            .background(
              sel ? Ink.accent : Color.clear,
              in: RoundedRectangle(cornerRadius: 9, style: .continuous))
          }.buttonStyle(.plain)
        }
      }.padding(.horizontal, 11)
      HStack {
        Text("我的设备").font(.system(size: 11.5, weight: .medium)).foregroundStyle(.secondary)
        Spacer()
        Button {
          store.pairing(true)
        } label: {
          Image(systemName: "plus.circle").font(.system(size: 15))
        }.buttonStyle(.plain).foregroundStyle(Ink.blue).help("添加设备")
      }.padding(.horizontal, 21).padding(.top, 30).padding(.bottom, 10)
      ScrollView {
        VStack(spacing: 4) {
          ForEach(store.here, id: \.selfID) { d in
            let id = d.s("id")
            Button {
              store.section = .screens
              store.selected =
                store.screens.first { $0.s("node") == id }.map { store.renameDisplayKey($0) } ?? ""
            } label: {
              HStack(spacing: 10) {
                Image(systemName: osSymbol(d.s("os"))).font(.system(size: 17, weight: .regular))
                  .frame(width: 24)
                VStack(alignment: .leading, spacing: 3) {
                  Text(d.s("name")).lineLimit(1).font(.system(size: 12.5, weight: .medium))
                  Text(tags(d)).lineLimit(1).font(.system(size: 10.5)).foregroundStyle(.secondary)
                }
                Spacer(minLength: 1)
                Circle().fill(d.b("online") ? Color.green : Color.secondary.opacity(0.42)).frame(
                  width: 7, height: 7)
              }.contentShape(Rectangle()).padding(.horizontal, 9).frame(height: 46)
            }.buttonStyle(.plain)
          }
        }.padding(.horizontal, 12)
      }
      Spacer(minLength: 4)
      Divider().padding(.horizontal, 18)
      HStack(spacing: 7) {
        Circle().fill(
          store.needsInput ? Color.orange :
            (store.active && store.live.count > 1 ? Color.green : Color.secondary.opacity(0.65))
        ).frame(width: 7, height: 7)
        Text(store.sharingStatus).font(.system(size: 12.5, weight: .medium)).lineLimit(1)
        Spacer()
        Text("\(store.live.count) 台").font(.caption).foregroundStyle(.secondary)
      }.padding(.horizontal, 21).frame(height: 52)
    }.frame(maxHeight: .infinity).background(Ink.sidebar)
  }
  func tags(_ d: J) -> String {
    var parts = [String]()
    if d.s("id") == store.me { parts.append("本机") }
    if d.s("id") == store.map.s("lead") { parts.append("主设备") }
    if d.s("id") == store.map.s("source") && !store.map.s("source").isEmpty { parts.append("键鼠来源") }
    if let hint = store.windowsHint(d) { parts.append(hint) }
    else if !d.b("online") { parts.append("离线") }
    if parts.isEmpty { parts.append("\(d.o("info").a("displays").count) 块屏幕") }
    return parts.joined(separator: " · ")
  }
}
extension Dictionary where Key == String, Value == Any { var selfID: String { s("id") } }
struct Screens: View {
  @ObservedObject var store: Store
  @Binding var confirm: Bool
  var body: some View {
    VStack(alignment: .leading, spacing: 12) {
      HStack {
        Text("\(store.live.count) 台设备 · \(store.screens.count) 块屏幕").font(
          .system(size: 13, weight: .medium)
        ).foregroundStyle(.secondary)
        Spacer()
        if store.v.b("can_undo") {
          Button {
            store.act(["op": "undo_layout"])
          } label: {
            Label("撤销", systemImage: "arrow.uturn.backward")
          }.buttonStyle(.plain).foregroundStyle(Ink.blue)
        }
        Button {
          store.act(["op": "identify"])
        } label: {
          Label("识别", systemImage: "number.square")
        }.buttonStyle(.plain).foregroundStyle(Ink.blue).disabled(!store.lead)
        Divider().frame(height: 12).padding(.horizontal, 5)
        Button("重新排列") { confirm = true }.buttonStyle(.plain).foregroundStyle(Ink.blue).disabled(
          !store.lead)
      }.padding(.horizontal, 2)
      DeskMap(store: store).frame(height: 286)
      if let i = store.screens.firstIndex(where: { store.renameDisplayKey($0) == store.selected }) {
        let s = store.screens[i]
        let d = store.display(s)
        HStack {
          Image(systemName: "display").foregroundStyle(Ink.blue)
          Text("\(i+1)  \(d.s("name",store.name(s.s("node"))))").lineLimit(1)
          Spacer()
          Text("\(s.i("w")) × \(s.i("h"))  ·  \(Int(d.n("scale")*100))%  ·  \(d.i("rotation"))°")
            .monospacedDigit()
          if !d.strings("mirrors").isEmpty { Text("含镜像 \(d.strings("mirrors").count)") }
        }.font(.system(size: 12)).foregroundStyle(.secondary).padding(.horizontal, 3)
        if d.b("ambiguous") {
          Label("同型号屏幕，请点击识别核对位置", systemImage: "exclamationmark.circle").foregroundStyle(.orange)
        }
      } else {
        Label(
          store.lead ? "拖动每块屏幕调整位置。边缘相接处可以穿屏。" : "布局由 \(store.name(store.map.s("lead"))) 管理。",
          systemImage: "info.circle"
        ).font(.system(size: 12)).foregroundStyle(.secondary)
      }
      if !store.v.b("connected") && !store.screens.isEmpty {
        Label("有屏幕未相接，鼠标暂时无法移入。", systemImage: "exclamationmark.triangle").font(.callout)
          .foregroundColor(.orange)
      }
    }
    if !store.peers.isEmpty {
      let source = store.map.s("source")
      let name = store.name(source.isEmpty ? store.map.s("lead") : source)
      let profile = store.v.o("profiles").s("name","默认排列")
      DisclosureGroup("键鼠来源 · \(name)　屏幕方案 · \(profile)") {
        Roles(store: store).padding(.top, 8)
      }.padding(.vertical,6)
    }
    if store.peers.isEmpty {
      HStack {
        Text("在另一台设备上打开屏间，核对配对码后连接。").font(.callout).foregroundStyle(.secondary)
        Spacer()
        Button {
          store.pairing(true)
        } label: {
          Label("添加设备", systemImage: "plus")
        }.buttonStyle(SoftButton(strong: true))
      }
    } else if store.needsInput {
      HStack {
        Text(store.accessHint).foregroundStyle(.secondary)
        Spacer()
        Button(store.accessAction, action: store.repairAccess).buttonStyle(SoftButton())
      }
    }
  }
}
struct Roles: View {
  @ObservedObject var store: Store
  var body: some View {
    Surface {
      Setting("主设备", "display.2", .blue, "管理所有设备的屏幕位置") {
        Menu(store.name(store.map.s("lead"))) {
          ForEach(store.live, id: \.selfID) { d in
            Button(d.s("name")) {
              if d.s("id") != store.map.s("lead") { store.act(["op": "lead", "id": d.s("id")]) }
            }
          }
        }.fixedSize()
      }
      Separator()
      Setting("键鼠来源", "keyboard", .indigo, "实体键盘和鼠标所连接的设备") {
        Menu(store.map.s("source").isEmpty ? "跟随主设备" : store.name(store.map.s("source"))) {
          Button("跟随主设备") { store.act(["op": "layout", "source": ""]) }
          Divider()
          ForEach(store.live, id: \.selfID) { d in
            Button(d.s("name")) { store.act(["op": "layout", "source": d.s("id")]) }
          }
        }.fixedSize().disabled(!store.lead)
      }
      Separator()
      ArrangementMenu(store: store)
    }
  }
}
struct MacSideMenu: View {
  let id: Int
  @AppStorage("side4") private var back = 0
  @AppStorage("side5") private var front = 0
  private let actions = [
    "原始侧键", "复制", "粘贴", "撤销", "重做", "剪切", "全选", "禁用", "任务视图", "截取屏幕", "显示桌面", "返回", "前进", "切换应用",
    "主页", "上一台设备", "下一台设备",
  ]
  var body: some View {
    Picker("侧键", selection: id == 4 ? $back : $front) {
      ForEach(actions.indices, id: \.self) { i in Text(actions[i]).tag(i) }
    }.labelsHidden().frame(width: 135)
  }
}
private struct EdgeSettings: View {
  @ObservedObject var store: Store
  func choice(_ key: String, _ off: String, _ suffix: String, _ choices: [Int]) -> some View {
    func label(_ value: Int) -> String { value == 0 ? off : "\(value) \(suffix)" }
    return Menu(label(store.prefs.i(key))) {
      ForEach(choices, id: \.self) { value in
        Button(label(value)) { store.act(["op": "prefs", "values": [key: value]]) }
      }
    }.fixedSize()
  }
  var body: some View {
    MiniLabel("本机提供键鼠时")
    Surface {
      Setting("切屏延迟", "timer", .indigo, "在相邻边缘停留，移开即取消") {
        choice("edge_delay_ms", "立即", "毫秒", [0, 160, 320])
      }
      Separator()
      Setting("边角防误触", "rectangle.dashed", .teal, "保留屏幕四角，方便操作窗口和触发角") {
        choice("corner_size", "关闭", "像素", [0, 16, 32])
      }
      Separator()
      Setting("锁定在当前设备", "lock", .orange, "暂停跨设备移动，紧急暂停时自动解除") {
        Toggle("", isOn: Binding(get: { store.v.b("cursor_locked") }, set: { store.act(["op":"cursor_lock","enabled":$0]) }))
          .labelsHidden().disabled(!store.v.b("source") || !store.map.b("mouse"))
      }
    }.toggleStyle(.switch)
  }
}
struct WindowsLoginSetting: View {
  @ObservedObject var login: WindowsLogin
  @ObservedObject var store: Store
  var body: some View {
    let peers = store.peers.filter { $0.s("os") == "Windows" && !$0.b("temporary") }
    if !peers.isEmpty || !login.peer.isEmpty {
      let pick = peers.filter { $0.b("online") }
      Surface {
        Setting("蓝牙登录键鼠（试验）","keyboard",.secondary,
          login.peer.isEmpty && !login.timedOut ? "普通穿屏无需开启。仅用于在 Windows 登录前尝试蓝牙控制，需另行系统配对。" : login.status) {
          if login.pairing {
            HStack {
              Button("取消") { login.disable() }
              if login.candidate != nil {
                Button("确认绑定") { login.confirm() }.buttonStyle(.borderedProminent)
              }
            }
          } else if login.configured {
            Toggle("蓝牙登录键鼠",isOn:Binding(get:{login.configured},set:{ if !$0 { login.disable() } }))
              .toggleStyle(.switch).labelsHidden()
          } else if pick.count == 1 {
            Button("设置蓝牙…") { login.begin(pick[0],local:store.me) }
          } else {
            Menu(pick.isEmpty ? "等待 Windows 上线" : "选择电脑") {
              ForEach(pick,id:\.selfID) { d in Button(d.s("name")) { login.begin(d,local:store.me) } }
            }.disabled(pick.isEmpty).fixedSize()
          }
        }
      }
    }
  }
}

struct Sharing: View {
  @AppStorage("mxThumbGestures") private var mxThumbGestures = true
  @ObservedObject var store: Store
  var body: some View {
    if !store.lead {
      Text("键鼠共享由 "+store.name(store.map.s("lead"))+" 管理。").font(.callout).foregroundStyle(.secondary)
    }
    Surface {
      Setting("共享鼠标", "computermouse", .blue, "沿相接的屏幕边缘移动") {
        Toggle("", isOn: store.group("mouse")).labelsHidden().disabled(!store.lead)
      }
      Separator()
      Setting("共享键盘", "keyboard", .purple, store.map.b("mouse") ? "键盘跟随鼠标所在的设备" : "单独指定键盘的输入目标") {
        Toggle("", isOn: store.group("keys")).labelsHidden().disabled(!store.lead)
      }
      if !store.map.b("mouse") && store.map.b("keys") {
        Separator()
        Setting("键盘发往", "arrow.right", .indigo) {
          let source = store.map.s("source").isEmpty ? store.map.s("lead") : store.map.s("source")
          Menu(store.map.s("target").isEmpty ? "选择目标" : store.name(store.map.s("target"))) {
            ForEach(store.live.filter { $0.s("id") != source }, id: \.selfID) { d in
              Button(d.s("name")) { store.act(["op": "layout", "target": d.s("id")]) }
            }
          }.fixedSize().disabled(!store.lead)
        }
      }
      Separator()
      Setting("适配编辑快捷键", "command", .indigo, "在这台 Mac 上适配复制、粘贴等操作，保留终端 Ctrl+C") {
        Toggle("", isOn: store.preference("adapt_keys")).labelsHidden()
      }
    }.toggleStyle(.switch)
    DisclosureGroup("更多设置 · 侧键与切屏") {
      VStack(alignment:.leading, spacing:10) {
        Surface {
          Setting("跨屏前侧键", "computermouse.fill", .blue, "鼠标接在这台 Mac 并控制其他设备时使用") {
            MacSideMenu(id: 5)
          }
          Separator()
          Setting("跨屏后侧键", "computermouse.fill", .indigo) { MacSideMenu(id: 4) }
          Separator()
          Setting("MX Master 3S 拇指托", "hand.draw.fill", .teal,
                  "蓝牙连接这台 Mac 时，单击看窗口，按住上推截图、下拉显示桌面、左右切设备。") {
            Toggle("", isOn: $mxThumbGestures).labelsHidden().toggleStyle(.switch)
              .onChange(of: mxThumbGestures) { _, _ in store.refresh() }
          }
        }
        EdgeSettings(store:store)
        WindowsLoginSetting(login:store.windowsLogin,store:store)
      }.padding(.top,8)
    }.padding(.vertical,6)
    HStack {
      Text("本机按 ⌃⌥Esc 可紧急暂停。").font(.callout).foregroundStyle(.secondary)
      Spacer()
    }
  }
}
struct ClipboardSettings: View {
  @ObservedObject var store: Store
  var body: some View {
    let prefs = store.prefs
    let modes = [prefs.b("text") ? (prefs.b("manual_text") ? "文字（手动）" : "文字") : "",
                 prefs.b("image") ? "图片" : "",prefs.b("files") ? "文件" : ""].filter{!$0.isEmpty}
    let summary = !prefs.b("clipboard") ? "已关闭。单独发文件可用「文件传输」。" : (modes.isEmpty ? "请选择同步内容" : modes.joined(separator:"、"))
    Surface {
      Setting("同步剪贴板", "doc.on.clipboard", .teal, summary) {
        Toggle("", isOn: store.preference("clipboard")).labelsHidden().toggleStyle(.switch)
      }
    }
    if prefs.b("clipboard") { SendClipboard(store:store) }
    DisclosureGroup("同步内容与输入法") {
      Surface {
        HStack(spacing: 22) {
          Toggle("文字", isOn: store.preference("text"))
          Toggle("图片", isOn: store.preference("image"))
          Toggle("文件", isOn: store.preference("files"))
          Spacer()
        }.padding(.top,13).padding(.leading, 18).padding(.bottom, 13).disabled(!store.prefs.b("clipboard"))
        if prefs.b("clipboard") && prefs.b("files") {
          ForEach(store.peers.filter { $0.b("ready") && !$0.s("file_paste_note").isEmpty }, id: \.selfID) { p in
            Text(p.s("name") + " · " + p.s("file_paste_note")).font(.callout).foregroundStyle(.secondary)
              .frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 18).padding(.bottom, 10)
          }
        }
        Separator()
        Setting("微信输入法兼容", "textformat", .green, "文字仅在手动发送时同步，图片和文件仍可独立共享") {
          Toggle("", isOn: store.preference("manual_text")).labelsHidden().toggleStyle(.switch)
        }
      }
    }
  }
}
struct SendClipboard: View {
  @ObservedObject var store: Store
  var body: some View {
    let recipients = store.peers.filter { $0.b("ready") && $0.o("info").b("clipboard") }
    Menu("手动发送剪贴板") {
      ForEach(recipients, id: \.selfID) { p in
        Button(p.s("name")) { store.act(["op": "read", "to": p.s("id")]) }
      }
    }.fixedSize().disabled(
      store.keyboardProtected || !store.prefs.b("clipboard") || !store.active || recipients.isEmpty)
  }
}
private struct TransferMeter: View {
  @ObservedObject var progress: TransferProgress
  let id: String, total: Double, initial: Double
  var body: some View {
    ProgressView(value: progress.values[id] ?? initial, total: max(total, 1))
  }
}
struct TransfersView: View {
  @ObservedObject var store: Store
  var body: some View {
    let rows = store.v.a("transfers")
    if !rows.isEmpty {
      MiniLabel(store.waitingFiles > 0 ? "待接收与当前传输" : "当前传输")
      ForEach(rows.sorted { Store.waitingForFile($0) && !Store.waitingForFile($1) }, id: \.selfID) { job in
        transfer(job)
      }
    }
    MiniLabel("文件中转")
    Surface {
      if store.peers.isEmpty {
        Setting("添加接收设备", "plus", .blue, "先配对另一台电脑，再选择文件或文件夹。") {
          Button("添加设备") { store.pairing(true) }
        }
      }
      let peers = store.peers.sorted { rank($0) > rank($1) }
      ForEach(peers, id: \.selfID) { peer in
        if peer.s("id") != peers.first?.s("id") { Separator() }
        destination(peer)
      }
    }
    MiniLabel("接收设置")
    Surface {
      Setting("自动接收文件", "arrow.down.circle.fill", .blue, "本机解锁时，自动保存长期配对设备发来的文件和文件夹。") {
        Toggle("自动接收文件", isOn: store.preference("auto_accept_files")).labelsHidden().toggleStyle(.switch)
      }
      Separator()
      Setting("接收文件夹", "folder.fill", .blue, store.prefs.s("inbox")) {
        Button("更改…") { store.chooseInbox() }
        Button("打开") { store.openInbox() }
      }
      if store.peers.contains(where: { $0.b("ready") && !$0.o("info").b("file_inbox") }) {
        Separator()
        Setting("旧版直传", "paperplane.fill", .blue, "仅用于尚不支持接收确认的设备。开启后对方可直接发送文件。") {
          Toggle("", isOn: store.preference("drop")).labelsHidden().toggleStyle(.switch)
        }
      }
    }
  }
  private func rank(_ peer: J) -> Int {
    peer.s("file_send") == "inbox" ? 2 : peer.s("file_send") == "drop" ? 1 : 0
  }
  private func destination(_ peer: J) -> some View {
    let direct = peer.s("file_send") == "drop"
    let available = rank(peer) > 0
    let epoch = store.map.s("epoch")
    let folders = peer.b("file_folders") && !direct
    let hint = direct ? "仅文件，旧版会直接保存，无需对方确认。" : !available ? peer.s("file_inbox_note") :
      folders ? "把文件或文件夹拖到这里，对方接收后开始传输。" : "可发文件。发送文件夹需更新对方的屏间。"
    return Setting(peer.s("name"), peer.s("os") == "Android" ? "ipad" : "desktopcomputer",
                   available ? .blue : .gray, hint) {
      if direct {
        Button("直接发送…") { store.pickFiles(peer) }
      } else {
        Button(folders ? "选文件或文件夹…" : "选文件…") { store.pickFiles(peer) }.buttonStyle(.borderedProminent).disabled(!available)
      }
    }
    .contentShape(Rectangle())
    .background(store.hovered == peer.s("id") ? Color.accentColor.opacity(0.13) : Color.clear)
    .dropDestination(for: URL.self) { urls, _ in
      store.sendFiles(peer, urls, epoch: epoch)
    } isTargeted: { over in
      if over && available { store.hovered = peer.s("id") }
      else if store.hovered == peer.s("id") { store.hovered = "" }
    }
  }
  private func transfer(_ job: J) -> some View {
    let incoming = job.s("direction") == "in", started = job.b("started")
    let waiting = Store.waitingForFile(job), request = job.s("type") == "inbox" && !started
    let peer = store.name(job.s("peer")), id = job.s("id")
    let preparing = job.b("preparing")
    let title = job.b("auto_accepting") ? "正在准备自动接收…" : preparing ? "正在读取文件夹…" : waiting ? "\(peer) 发来文件" : request ? "等待 \(peer) 接收" : job.s("name")
    let folders = job.i("folders"), regular = job.i("count") - folders
    let counts = folders == 0 ? "\(regular) 个文件" : regular == 0 ? "\(folders) 个文件夹" : "\(folders) 个文件夹、\(regular) 个文件"
    let size = counts + " · " + fileSize(job.i("total"))
    let detail = preparing ? "准备发往 \(peer)" : request && !job.b("auto_accepting") ? size + " · 10 分钟内有效" : (incoming ? "来自 " : "发往 ") + peer + " · " + size
    return Surface {
      Setting(title, incoming ? "arrow.down.doc.fill" : "arrow.up.doc.fill", .blue, detail) {
        if waiting {
          Button("接收文件") { store.act(["op": "accept_file", "id": id]) }.buttonStyle(.borderedProminent)
        } else if incoming && !started && job.s("type") == "files" {
          Button("粘贴到…") { store.board?.chooseFolder(id) }
        }
        Button(waiting ? "拒收" : "取消") { store.act(["op": "cancel", "id": id]) }
      }
      let files = job.a("items")
      if !files.isEmpty {
        ScrollView {
          VStack(spacing: 4) {
            ForEach(files.indices, id: \.self) { i in
              HStack {
                let folder = files[i].o("folder")
                if !folder.isEmpty { Image(systemName: "folder.fill").foregroundStyle(.blue) }
                Text(files[i].s("name")).lineLimit(1).truncationMode(.middle).help(files[i].s("name"))
                Spacer()
                if !preparing {
                  let bytes = fileSize(files[i].i("size"))
                  let empty = folder.i("files") == 0 && folder.i("folders") == 0
                  Text(folder.isEmpty ? bytes : empty ? "空文件夹" : "\(folder.i("files")) 个文件 · \(bytes)")
                    .foregroundStyle(.secondary)
                }
              }.font(.callout)
            }
          }
        }.frame(height: min(CGFloat(files.count) * 21, 105)).padding(.leading, 59)
          .padding(.trailing, 17).padding(.bottom, 11)
      }
      if started {
        TransferMeter(progress: store.fileProgress, id: id, total: job.n("total"), initial: job.n("bytes"))
          .padding(.horizontal, 16).padding(.bottom, 14)
      }
    }
  }
}
struct AgentSettings: View {
  @ObservedObject var store: Store
  private func check(_ connect: Bool = false) {
    if store.handle != 0 && store.v.b("agent_local") && !store.v.b("screen_off") {
      store.act(["op": "agent_setup", "connect": connect])
    }
  }
  private func openUv() {
    NSWorkspace.shared.open(URL(string: "https://docs.astral.sh/uv/getting-started/installation/")!)
  }
  private func copyMcp(_ format: String) {
    guard store.handle != 0 else { return }
    let result = Native.send(store.handle, ["op": "mcp_config", "format": format])
    store.needsUv = result.s("reason") == "no_uv"
    if store.needsUv { return }
    guard result.b("ok"), !result.s("text").isEmpty else {
      store.error = result.s("error").isEmpty ? "无法准备 MCP 配置" : result.s("error")
      return
    }
    guard ClipboardBridge.copyConfiguration(result.s("text")) else {
      store.error = "剪贴板正忙，请重新复制"
      return
    }
    switch format {
    case "vscode": store.present("已复制，粘贴到 VS Code 的 mcp.json")
    case "entry": store.present("已复制 screenweave 服务条目")
    default: store.present("已复制，粘贴到助手的 MCP 设置")
    }
  }
  private var codexSetup: some View {
    let card = store.v.o("codex_card")
    let need = store.v.s("codex") == "no_uv"
    let ready = store.v.s("codex") == "ready"
    return DisclosureGroup("Codex 快捷接入", isExpanded: $store.showCodex) {
      Surface {
        Setting(card.s("title"), ready ? "checkmark.circle.fill" : "bubble.left.and.text.bubble.right.fill",
                ready ? .green : .blue, card.s("note")) {
          if !card.s("action").isEmpty {
            Button(card.s("action")) { if need { openUv() } else { check(card.b("connect")) } }
          } else { ProgressView().controlSize(.small) }
          if need { Button("重新检查") { check() } }
        }
      }
    }.onChange(of: store.showCodex) { _, shown in if shown { check() } }
  }
  var body: some View {
    let peers = store.peers.filter { !$0.b("temporary") }
    let ready = peers.filter { $0.b("agent_ready") }
    let enabled = store.v.b("agent_local")
    Surface {
      if enabled {
        Setting("连接 AI 助手", "bubble.left.and.text.bubble.right.fill", .blue,
                "把配置粘贴到助手的 MCP 设置，只需一次。") {
          Button("复制 MCP 配置") { copyMcp("json") }.buttonStyle(.borderedProminent)
          Menu("其他格式") {
            Button("VS Code · mcp.json") { copyMcp("vscode") }
            Button("仅服务条目 · command 和 args") { copyMcp("entry") }
          }.fixedSize()
        }
        if store.needsUv {
          Separator()
          Setting("需要安装 uv", "info.circle.fill", .orange, "安装完成后，再点一次「复制 MCP 配置」。") {
            Button("安装指南") { openUv() }
          }
        }
      } else {
        Setting("本机接口已关闭", "lock.fill", .secondary, "开启后，本机助手可操作已授权的设备。") {
          Button("开启接口") { store.act(["op": "agent_local", "enabled": true]) }
        }
      }
      if enabled && !ready.isEmpty {
        Separator()
        let unique=ready.filter{p in peers.filter{$0.s("os")==p.s("os")}.count==1}
        let example=unique.first.map{"帮我点 "+($0.s("os")=="Android" ? "安卓":$0.s("os"))+" 上的「下一页」"} ?? "列出屏间可操作的设备"
        VStack(alignment:.leading,spacing:5){
          Text("接入后，试着对助手说").font(.caption).foregroundStyle(.secondary)
          Text(verbatim:"“"+example+"”").font(.system(size:14,weight:.medium)).textSelection(.enabled)
        }.padding(.horizontal,18).padding(.vertical,12).frame(maxWidth:.infinity,alignment:.leading)
      }
    }
    if enabled { codexSetup }
    MiniLabel("可以操作的设备 · "+String(ready.count))
    Surface {
      if peers.isEmpty {
        Setting("连接一台设备","plus",.blue,"长期配对后即可在这里查看。"){
          Button("添加设备"){store.pairing(true)}
        }
      }
      ForEach(peers,id:\.selfID){d in
        if d.s("id") != peers.first?.s("id"){Separator()}
        let allowed=d.b("agent_ready")
        Setting(d.s("name"),osSymbol(d.s("os")),.teal,allowed ? d.s("os")+" · 只操作前台普通按钮":d.s("agent_note")){
          Text(allowed ? "可操作":"暂不可用").foregroundStyle(allowed ? Color.green:Color.secondary)
        }
      }
    }
    DisclosureGroup("在屏间里查找和点击按钮"){AgentControls(store:store)}
    if !peers.isEmpty {
      MiniLabel("允许操作本机")
      Surface {
        ForEach(peers,id:\.selfID) { d in
          if d.s("id") != peers.first?.s("id"){Separator()}
          Setting(d.s("name"),osSymbol(d.s("os")),.teal,d.b("agent_allowed") ? "已允许读取并点击前台普通按钮":"未允许") {
            Toggle("",isOn:Binding(get:{d.b("agent_allowed")},set:{store.act(["op":"agent_grant","id":d.s("id"),"enabled":$0])}))
              .labelsHidden().toggleStyle(.switch).disabled(!d.b("agent_allowed") && (!store.permissions || !store.prefs.b("control")))
          }
        }
      }
    }
    DisclosureGroup("接入与新设备权限") {
      Surface {
        Setting("本机 Agent 接口","terminal",.teal,"供本机助手使用。关闭后仍可在屏间里操作其他设备。") {
          Toggle("",isOn:Binding(get:{store.v.b("agent_local")},set:{store.act(["op":"agent_local","enabled":$0])}))
            .labelsHidden().toggleStyle(.switch)
        }
        Separator()
        Setting("新配对设备允许 Agent","cursorarrow.click",.teal,"只影响以后的长期配对，已关闭的设备保持关闭。") {
          Toggle("",isOn:store.preference("agent_for_new")).labelsHidden().toggleStyle(.switch)
        }
      }
    }
    Text("锁屏或暂停共享后停止。敏感操作由你完成。").font(.caption).foregroundStyle(.secondary)
  }
}
struct Privacy: View {
  @ObservedObject var store: Store
  var body: some View {
    UpdateControls()
    MiniLabel("息屏与唤醒")
    Surface {
      Setting("屏幕熄灭后", "moon.stars.fill", .indigo, "默认保持连接，移入时自动点亮。锁屏后仍需本人解锁。") {
        let mode = store.power.policy
        Menu(!mode.keep ? "断开连接" : (mode.wakeOnEdge ? "自动唤醒" : "仅保持连接")) {
          Button("自动唤醒") { store.setSleepMode(keep:true, wake:true) }
          Button("仅保持连接") { store.setSleepMode(keep:true, wake:false) }
          Button("断开连接") { store.setSleepMode(keep:false, wake:false) }
        }.fixedSize()
      }
      Separator()
      Setting("锁屏与安全输入", "keyboard", .indigo, "仅允许指定的 Windows 手动输入，包括锁屏和钥匙串密码框。安全输入时暂停剪贴板和 Agent。") {
        let chosen = store.v.s("login_device")
        Menu(chosen.isEmpty ? "关闭" : store.name(chosen)) {
          Button("关闭") { store.act(["op":"login_device","id":""]) }
          Divider()
          ForEach(store.peers.filter { $0.s("os") == "Windows" && !$0.b("temporary") }, id: \.selfID) { p in
            Button(p.s("name")) { store.act(["op":"login_device","id":p.s("id")]) }
          }
        }.fixedSize().disabled(!store.power.policy.keep && chosen.isEmpty)
      }
    }
    MiniLabel("本机权限")
    Surface {
      Setting("允许已配对设备控制本机", "hand.raised.fill", .orange, "关闭后拒绝远程键鼠输入，不影响本机作为主设备") {
        Toggle("", isOn: store.preference("control")).toggleStyle(.switch).labelsHidden()
      }
      Separator()
      Setting(
        store.accessTitle, "lock.shield.fill", .blue,
        store.accessHint
      ) {
        if !store.permissions { Button(store.accessAction, action: store.repairAccess) }
        Button("系统设置") {
          let pane = store.captureAccess && InputBridge.permitted && !InputBridge.canListen
            ? "Privacy_ListenEvent" : "Privacy_Accessibility"
          if let u = URL(string: "x-apple.systempreferences:com.apple.preference.security?\(pane)") {
            store.prepareSettings()
            if !NSWorkspace.shared.open(u) { store.leftSettings() }
          }
        }
      }
    }
    DisclosureGroup("本机地址", isExpanded: $store.showAdvancedPrivacy) {
      Text("本机地址  \(store.v.strings("addresses").joined(separator:"    "))").textSelection(.enabled)
        .font(.callout).foregroundStyle(.secondary).frame(maxWidth:.infinity,alignment:.leading)
    }
    HStack {
      MiniLabel("受信任的设备")
      Spacer()
      Button("添加设备") { store.pairing(true) }.buttonStyle(SoftButton())
    }
    if store.peers.isEmpty { Text("在另一台设备打开“添加设备”，输入它显示的四位码。").foregroundStyle(.secondary) }
    ForEach(store.peers, id: \.selfID) { d in
      Surface {
        Setting(
          d.s("name"), osSymbol(d.s("os")), .indigo,
          "\(d.s("os"))  ·  \(d.s("detail",d.b("online") ? "已连接":"离线"))"
        ) {
          if d.b("temporary") {
            Button("结束临时连接") { store.act(["op":"end_guest","id":d.s("id")]) }
          } else {
            Button("取消配对", role: .destructive) { store.forget = d.s("id") }
          }
        }
      }
    }
      .alert(
        "取消与 \(store.name(store.forget)) 的配对？",
        isPresented: Binding(get: { !store.forget.isEmpty }, set: { _ in store.forget = "" })
      ) {
        Button("取消", role: .cancel) {}
        Button("取消配对", role: .destructive) { store.act(["op": "forget", "id": store.forget]) }
      }
  }
}
private final class PairEntry: ObservableObject {
  @Published var pin = ""
  @Published var compare = false
}
private struct PendingDevice: View {
  @ObservedObject var store: Store
  let peer: J
  @StateObject private var entry = PairEntry()
  var body: some View {
    let checking = peer.b("waiting") || peer.b("checking")
    let id = peer.s("id")
    let longCode = peer.s("code")
    Surface {
      VStack(spacing: 9) {
        Text(peer.s("name")).font(.headline)
        Text((peer.b("bluetooth") ? "蓝牙直连" : "局域网") + (peer.b("temporary") ? " · 仅本次，断开即移除" : " · 长期配对"))
          .font(.caption).foregroundStyle(.secondary)
        if peer.b("quick") && !entry.compare {
          if peer.b("outbound") {
            HStack {
              TextField("输入对方的四位码", text: $entry.pin).textFieldStyle(.roundedBorder).monospacedDigit()
                .onChange(of: entry.pin) { _, value in
                  entry.pin = String(value.filter { $0.isASCII && $0.isNumber }.prefix(4))
                }
                .onSubmit { if entry.pin.count == 4 && !checking { submit() } }
              Button(checking ? "正在验证…" : "配对") { submit() }.disabled(entry.pin.count != 4 || checking)
                .buttonStyle(SoftButton(strong: true))
            }
          } else {
            Text("等待对方输入本机配对码").foregroundStyle(.secondary)
          }
          HStack {
            Button("取消连接") { store.act(["op": "reject", "id": id]) }
            Button("改用双端核对") { entry.compare = true }.disabled(checking)
          }
        } else {
          Text("\(longCode.prefix(4))  \(longCode.suffix(4))").font(
            .system(size: 27, weight: .medium, design: .rounded)
          ).monospacedDigit()
          HStack {
            Button("拒绝") { store.act(["op": "reject", "id": id]) }
            Button(peer.b("waiting") ? "等待对方确认" : "数字一致，配对") {
              store.act(["op": "approve", "id": id, "code": longCode])
            }.buttonStyle(SoftButton(strong: true)).disabled(checking)
          }
        }
      }.frame(maxWidth: .infinity).padding(15)
    }
  }
  private func submit() {
    store.error = ""
    store.act(["op": "verify_pin", "id": peer.s("id"), "pin": entry.pin])
    entry.pin = ""
  }
}
struct PairView: View {
  @ObservedObject var store: Store
  var body: some View {
    VStack(alignment: .leading, spacing: 16) {
      HStack {
        Text("添加设备").font(.title2.bold())
        Spacer()
        Button("完成") { store.pairing(false) }
      }
      HStack {
        VStack(alignment: .leading, spacing: 3) {
          Text("仅本次配对").font(.headline)
          Text("断开或满 2 小时自动移除，已有配对保持不变。").font(.caption).foregroundStyle(.secondary)
        }
        Spacer()
        Toggle("仅本次配对",isOn:Binding(get:{store.v.b("pair_temporary")},set:{store.act(["op":"temporary","enabled":$0])})).labelsHidden().toggleStyle(.switch)
      }
      if !store.v.s("pair_hint").isEmpty && !store.v.b("pair_temporary") {
        Text(store.v.s("pair_hint")).foregroundStyle(.secondary)
      }
      if !store.v.a("pending").contains(where: { $0.b("quick") && $0.b("outbound") }) {
        let code = store.v.s("pair_pin")
        HStack {
          VStack(alignment: .leading, spacing: 4) {
            Text("本机配对码 · 90 秒内有效").foregroundStyle(.secondary)
            Text(code.isEmpty ? "已失效" : code).font(
              .system(size: 30, weight: .semibold, design: .rounded)
            ).monospacedDigit().tracking(6)
            Text("在另一台设备上选择本机，输入上方四位数字。").font(.callout).foregroundStyle(.secondary)
          }
          Spacer()
          Button("刷新") { store.act(["op": "refresh_pin"]) }.buttonStyle(SoftButton())
        }.padding(14).background(Ink.blue.opacity(0.08), in: RoundedRectangle(cornerRadius: 15))
      }
      ScrollView {
        VStack(alignment: .leading, spacing: 12) {
          ForEach(store.v.a("pending"), id: \.selfID) { p in
            PendingDevice(store: store, peer: p).id(p.s("code"))
          }
          ForEach(store.v.a("nearby"), id: \.selfID) { p in
            Surface {
              Setting(p.s("name"), osSymbol(p.s("os")), .blue, p.s("os")) {
                Button("连接") { store.act(["op": "connect", "id": p.s("id"), "addr": p.s("addr")]) }
              }
            }
          }
          if store.v.a("pending").isEmpty && store.v.a("nearby").isEmpty {
            HStack {
              Spacer()
              VStack(spacing: 9) {
                Image(systemName: "dot.radiowaves.left.and.right").font(
                  .system(size: 30, weight: .light)
                ).foregroundStyle(Ink.blue)
                Text("正在寻找附近的设备").foregroundStyle(.secondary)
              }
              Spacer()
            }.padding(.vertical, 28)
          }
        }
      }.frame(minHeight: 115, maxHeight: 186)
      LinkOptions(store: store, radio: store.bluetooth)
      Divider()
      Text("手动连接").font(.headline)
      HStack {
        TextField("对方的局域网地址", text: $store.addr).textFieldStyle(.roundedBorder)
        Button("连接") {
          store.error = ""
          store.act(["op": "connect", "addr": store.addr.cleaned])
        }.disabled(store.addr.cleaned.isEmpty)
      }
      Text("本机  " + store.v.strings("addresses").joined(separator: "    ")).textSelection(.enabled)
        .foregroundStyle(.secondary).font(.caption)
      if !store.error.isEmpty {
        Text(store.error).foregroundColor(.red)
      } else if !store.toast.isEmpty {
        Text(store.toast).foregroundColor(Ink.blue)
      }
    }.padding(22).frame(width: 500)
  }
}
