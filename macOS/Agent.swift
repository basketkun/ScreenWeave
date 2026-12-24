import AppKit
import ApplicationServices
import Carbon
import Foundation

/// Scan only the focused window. AX objects and window identifiers stay local.
enum AgentAccess {
  private static let worker = DispatchQueue(label: "local.screenweave.agent", qos: .userInitiated)
  private static func value(_ el:AXUIElement,_ key:String)->CFTypeRef? {
    var object:CFTypeRef?
    guard AXUIElementCopyAttributeValue(el,key as CFString,&object) == .success else {return nil}
    return object
  }
  private static func string(_ el:AXUIElement,_ key:String)->String {
    (value(el,key) as? String)?.cleaned ?? ""
  }
  private static func element(_ el:AXUIElement,_ key:String)->AXUIElement? {
    guard let found = value(el,key),CFGetTypeID(found)==AXUIElementGetTypeID() else {return nil}
    return (found as! AXUIElement)
  }
  private static func label(_ el:AXUIElement)->String {
    let s=string(el,kAXTitleAttribute)
    return s.isEmpty ? string(el,kAXDescriptionAttribute):s
  }
  private static func frame(_ el:AXUIElement)->CGRect? {
    guard let pos=value(el,kAXPositionAttribute),CFGetTypeID(pos)==AXValueGetTypeID(),
      let sz=value(el,kAXSizeAttribute),CFGetTypeID(sz)==AXValueGetTypeID() else {return nil}
    var origin=CGPoint.zero
    var size=CGSize.zero
    guard AXValueGetValue(pos as! AXValue,.cgPoint,&origin),AXValueGetValue(sz as! AXValue,.cgSize,&size),
      origin.x.isFinite,origin.y.isFinite,size.width>0,size.height>0,size.width.isFinite,size.height.isFinite else {return nil}
    return CGRect(origin:origin,size:size)
  }
  private static func front(_ pid:pid_t)->Bool {
    NSWorkspace.shared.frontmostApplication?.processIdentifier==pid && !DeskPower.sessionLocked()
      && !IsSecureEventInputEnabled() && AXIsProcessTrusted()
  }
  static func scan(_ event:J,handle:UInt64,displays:[J]){
    let request=event.s("request"), panel=event.s("panel")
    let current=NSWorkspace.shared.frontmostApplication
    let selected=displays.first{$0.s("id")==panel}
    let area=selected.map{CGRect(x:$0.i("x"),y:$0.i("y"),width:$0.i("w"),height:$0.i("h"))}
    worker.async {
      func deny() {
        _ = Native.send(handle,["op":"agent_resolve","request":request,"protected":true,"items":[]])
      }
      guard let app=current,let bundle=app.bundleIdentifier?.lowercased(),
        app.processIdentifier != ProcessInfo.processInfo.processIdentifier,
        panel.isEmpty || area != nil, front(app.processIdentifier),
        !["loginwindow","securityagent","systemsettings","systempreferences","keychain","password","wallet","bank","authenticator","terminal","iterm","systemuiserver","authorization","installer","screenweave"].contains(where:bundle.contains)
      else {deny();return}
      let pid=app.processIdentifier
      let application=AXUIElementCreateApplication(pid)
      AXUIElementSetMessagingTimeout(application,0.2)
      guard let window=element(application,kAXFocusedWindowAttribute),
        let windowBounds=frame(window),
        string(window,kAXSubroleAttribute) != "AXSystemDialog"
      else{deny();return}
      let title=string(window,kAXTitleAttribute)
      let began=ProcessInfo.processInfo.systemUptime
      var queue:[(AXUIElement,String)]=[(window,"r")]
      var nodes:[AXUIElement]=[]
      var frames:[CGRect]=[]
      var items:[J]=[]
      var index=0
      let roles:Set<String>=["AXButton","AXCheckBox","AXRadioButton","AXLink","AXPopUpButton","AXMenuButton","AXTab","AXDisclosureTriangle","AXMenuItem"]
      var limited=false
      while index < queue.count && nodes.count < 160 {
        if ProcessInfo.processInfo.systemUptime-began>2.0 {limited=true;break}
        let (node,path)=queue[index];index+=1
        let role=string(node,kAXRoleAttribute)
        if role=="AXTextField" && string(node,kAXSubroleAttribute)=="AXSecureTextField" {deny();return}
        if roles.contains(role), (value(node,kAXEnabledAttribute) as? Bool) != false, let bounds=frame(node),
          windowBounds.intersects(bounds), area?.contains(CGPoint(x:bounds.midX,y:bounds.midY)) ?? true {
          let text=label(node)
          if !text.isEmpty && text.utf8.count<=224 {
            let key="\(pid)/\(CFHash(window))/\(CFHash(node))/\(path)/\(bounds.integral)"
            items.append(["label":text,"key":key])
            nodes.append(node)
            frames.append(bounds.integral)
          }
        }
        if queue.count>=550 || path.count>99 {limited=true;continue}
        var arr:CFArray?
        if AXUIElementCopyAttributeValues(node,kAXChildrenAttribute as CFString,0,min(64,550-queue.count),&arr) == .success,
          let children=arr as? [AXUIElement] {
          for (j,child) in children.enumerated(){queue.append((child,path+"."+String(j)))}
          if children.count>=64{limited=true}
        }
      }
      guard front(pid), element(application,kAXFocusedWindowAttribute).map({CFEqual($0,window)}) == true,
        string(window,kAXTitleAttribute)==title else {deny();return}
      let result=Native.send(handle,["op":"agent_resolve","request":request,"protected":false,
        "context":String(title.prefix(240)),"items":items,"more":limited || index<queue.count])
      let i=result.i("index")
      guard result.b("ok"),nodes.indices.contains(i) else{return}
      let el=nodes[i]
      let valid=front(pid) && element(application,kAXFocusedWindowAttribute).map{CFEqual($0,window)} == true &&
        string(window,kAXTitleAttribute)==title && label(el)==items[i].s("label") && frame(el)?.integral==frames[i]
        && (value(el,kAXEnabledAttribute) as? Bool) != false
      let success=valid && AXUIElementPerformAction(el,kAXPressAction as CFString) == .success
      _ = Native.send(handle,["op":"agent_done","request":request,"success":success])
    }
  }
}
