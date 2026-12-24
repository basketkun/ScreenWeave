import AppKit
import IOBluetooth
import SwiftUI

private final class ArrangementEditor: ObservableObject {
  @Published var editing = false
  @Published var deleting = false
  @Published var copy = false
  @Published var draft = ""
  @Published var target = ""
  @Published var source = ""
}
struct ArrangementMenu: View {
  @ObservedObject var store:Store
  @StateObject private var editor = ArrangementEditor()
  var body: some View {
    let p = store.v.o("profiles")
    let id = p.s("active")
    let origin = p.s("origin")
    let name = p.s("name").isEmpty ? "默认排列" : p.s("name")
    let items = p.a("items")
    Setting("屏幕方案","rectangle.3.group",.teal,store.name(origin)+" 提供键鼠时自动使用") {
      Menu(name) {
        ForEach(items,id:\.selfID) { item in
          Button {
            store.act(["op":"profile_select","id":item.s("id"),"origin":origin])
          } label: {
            if id == item.s("id") { Label(item.s("name"),systemImage:"checkmark") }
            else { Text(item.s("name")) }
          }
        }
        Divider()
        Button("另存为…"){editor.source=origin;editor.target=id;editor.copy=true;editor.draft="";editor.editing=true}.disabled(items.count>=16)
        Button("重命名…"){editor.source=origin;editor.target=id;editor.copy=false;editor.draft=name;editor.editing=true}
        Button("删除当前方案…",role:.destructive){editor.source=origin;editor.target=id;editor.deleting=true}.disabled(items.count<2)
      }.frame(maxWidth:190).disabled(!store.lead)
    }
    .alert(editor.copy ? "将当前排列另存为" : "重命名屏幕方案",isPresented:$editor.editing) {
      TextField("方案名称",text:$editor.draft)
      Button("取消",role:.cancel){}
      Button("保存"){store.act(["op":editor.copy ? "profile_create":"profile_rename","name":editor.draft.cleaned,"origin":editor.source,"id":editor.target])}
        .disabled(editor.draft.cleaned.isEmpty || editor.draft.cleaned.unicodeScalars.count>32)
    }
    .alert("删除「"+name+"」并切回第一套排列？",isPresented:$editor.deleting) {
      Button("取消",role:.cancel){}
      Button("删除",role:.destructive){store.act(["op":"profile_delete","id":editor.target,"origin":editor.source])}
    }
  }
}
struct LinkOptions: View {
  @ObservedObject var store:Store
  @ObservedObject var radio:BluetoothLink
  private func settings(_ pane:String) {
    let identifier = pane == "wifi" ? "com.apple.wifi-settings-extension" : "com.apple.BluetoothSettings"
    if let url=URL(string:"x-apple.systempreferences:"+identifier) {
      NSWorkspace.shared.open(url)
    }
  }
  var body: some View {
    VStack(alignment:.leading,spacing:7) {
      HStack {
        Menu("临时热点") {
          Button("加入手机或平板的热点…"){settings("wifi")}
          Button("刷新网络地址"){store.act(["op":"network_changed"])}
        }.fixedSize()
        if radio.busy {
          Button("断开蓝牙"){radio.close()}
        } else {
          Menu("蓝牙直连"){
            Button("等待另一台设备连接"){radio.listen(store.handle)}
            Button("选择已配对的设备…"){radio.list()}
            Divider()
            Button("打开系统蓝牙设置…"){settings("Bluetooth")}
          }.fixedSize()
        }
        if !radio.peers.isEmpty {
          Menu("选择设备") {
            ForEach(radio.peers.indices,id:\.self){i in
              let device=radio.peers[i]
              Button(device.name ?? "已配对设备"){radio.connect(device,store.handle)}
            }
          }.fixedSize()
        }
      }
      if radio.status.isEmpty {
        Text("同一热点可按地址连接。蓝牙直连需先在系统中配对，无需切换 Wi-Fi。")
          .font(.caption).foregroundStyle(.secondary)
      } else {
        Text(radio.status).font(.callout).foregroundStyle(Ink.blue)
      }
    }
  }
}

private final class AgentSelection: ObservableObject {
  @Published var device = ""
  @Published var panel = ""
  @Published var query = ""
  @Published var request = ""
}
struct AgentControls: View {
  @ObservedObject var store: Store
  @StateObject private var choice = AgentSelection()
  private var available: [J] {
    store.peers.filter { $0.b("agent_ready") }
  }
  private func send(_ target: String, _ action: String, _ query: String) {
    let result = Native.send(store.handle, ["op":"agent_run","id":target,"panel":choice.panel,
      "action":action,"query":query.cleaned])
    choice.request = result.s("request")
    if !result.b("ok") {store.error = result.s("error")}
    store.refresh()
  }
  var body: some View {
    let sole = available.count == 1 ? available[0].s("id") : ""
    let selected = choice.device.isEmpty ? sole : choice.device
    let peer = available.first(where:{$0.s("id")==selected}) ?? [:]
    let id = peer.s("id")
    let panels = peer.o("info").a("displays")
    let response = store.v.o("agent_result")
    let matches = response.s("id") == id && response.s("request") == choice.request && !choice.request.isEmpty
    let result = response.o("result")
    let items = result["items"] as? [[String]] ?? []
    let busy = matches && response.b("pending")
    MiniLabel("操作其他设备")
    Surface {
      if available.isEmpty {
        Text("请先连接可接收键鼠的长期配对设备。").foregroundStyle(.secondary)
      } else {
        let screen = panels.first(where:{$0.s("id")==choice.panel})?.s("name")
        let valid = !id.isEmpty && (choice.panel.isEmpty || screen != nil)
        let label = !valid ? "选择屏幕" : peer.s("name") + (screen.map{" · "+$0} ?? (panels.count>1 ? " · 当前屏幕" : ""))
        Setting("目标屏幕","cursorarrow.click",.teal) {
          if valid && available.count == 1 && panels.count <= 1 { Text(label) }
          else {
            Menu(label) {
              ForEach(available,id:\.selfID) { d in
                let displays = d.o("info").a("displays")
                Button(d.s("name")) {choice.device=d.s("id");choice.panel="";choice.request="";choice.query=""}
                if displays.count>1 {
                  ForEach(displays,id:\.selfID) { panel in
                    Button(d.s("name")+" · "+panel.s("name")) {choice.device=d.s("id");choice.panel=panel.s("id");choice.request="";choice.query=""}
                  }
                }
              }
            }.fixedSize()
          }
        }
        if !valid {
          if !choice.device.isEmpty { Text("原屏幕不可用，请重新选择。").foregroundStyle(.secondary) }
        } else {
          HStack {
            let empty = choice.query.cleaned.isEmpty
            TextField("按钮名称，例如 下一页",text:$choice.query).textFieldStyle(.roundedBorder)
              .onSubmit { if !busy {send(id,"find",choice.query)} }
            Button(empty ? "查看可点击项":"查找按钮"){send(id,"find",choice.query)}.disabled(busy)
            if !empty {Button("点击同名按钮"){send(id,"click",choice.query)}.disabled(busy)}
          }.padding(.horizontal,16).padding(.bottom,12)
          .disabled(busy)
          .onChange(of:choice.query) { _,_ in choice.request="" }
          if busy {Text("正在操作…").foregroundStyle(.secondary)}
          if matches && !busy {
            if !result.s("note").isEmpty {Text(result.s("note")).foregroundStyle(.secondary)}
            ForEach(items.indices,id:\.self){ i in
              HStack {
                Text("#"+String(i+1)).foregroundStyle(.secondary)
                Text(verbatim:items[i][1]).lineLimit(1)
                Spacer()
                Button("点击"){send(id,"click",items[i][0])}
              }
            }
            if result.b("more"){Text("还有其他控件，请输入名称缩小范围。").font(.caption)}
          }
        }
      }
    }
    .onChange(of:sole,initial:true) { _,next in if choice.device.isEmpty && !next.isEmpty { choice.device=next } }
    .onChange(of:panels.map{$0.s("id")}) { _,ids in if !choice.panel.isEmpty && !ids.contains(choice.panel){choice.request="";choice.query=""} }
    .onChange(of:id) { _,next in if next.isEmpty {choice.request="";choice.query=""} }
  }
}

