import AppKit
import IOBluetooth
import Network
import SwiftUI

/// RFCOMM is opened only from the pair sheet. An established channel survives
/// sheet dismissal, but pending listeners and SDP requests do not.
final class BluetoothLink: NSObject, ObservableObject, IOBluetoothRFCOMMChannelDelegate {
  @Published private(set) var status = ""
  @Published private(set) var peers: [IOBluetoothDevice] = []
  @Published private(set) var busy = false
  private var handle: UInt64 = 0
  private var service: IOBluetoothSDPServiceRecord?
  private var notification: IOBluetoothUserNotification?
  private var pending: IOBluetoothDevice?
  private var channel: IOBluetoothRFCOMMChannel?
  private var pipe: NWConnection?
  private var connected = false
  private var generation = 0
  private var instance = ""
  private var received = Data()
  private var queued = 0
  private var writing: NSData?
  private var uuid: IOBluetoothSDPUUID {
    var bytes = UUID(uuidString:"128C5D96-21D2-482F-8762-6B3D121DB713")!.uuid
    return withUnsafePointer(to:&bytes){IOBluetoothSDPUUID(bytes:$0,length:16)}
  }
  func list() {
    peers = (IOBluetoothDevice.pairedDevices() as? [IOBluetoothDevice] ?? []).filter{$0.isPaired()}
    status = peers.isEmpty ? "请先在系统蓝牙设置中配对两台设备。" : "请在另一台设备选择等待连接。"
  }
  func dismiss(_ online:Bool) {
    peers.removeAll()
    if !online {close()}
  }
  private func unpublish() {
    notification?.unregister()
    notification = nil
    _ = service?.remove()
    service = nil
  }
  func close(_ message:String = "") {
    generation += 1
    pending = nil
    unpublish()
    let old = channel
    channel = nil
    _ = old?.setDelegate(nil)
    _ = old?.close()
    pipe?.cancel()
    pipe = nil
    if !instance.isEmpty {
      _ = Native.send(handle,["op":"bt_close","instance":instance])
      instance = ""
    }
    received.removeAll()
    writing = nil
    connected = false
    queued = 0
    busy = false
    status = message
    peers.removeAll()
  }
  private func begin(_ h:UInt64, _ message:String, _ timeout:Double) {
    close()
    handle = h
    busy = true
    status = message
    let n = generation
    DispatchQueue.main.asyncAfter(deadline:.now()+timeout) { [weak self] in
      if let self, self.generation == n, !self.connected {self.close("连接超时，请在对方打开蓝牙直连。")}
    }
  }
  func listen(_ h:UInt64) {
    begin(h,"等待另一台设备连接 · 90 秒",90)
    let attributes:[String:Any] = [
      "0001 - ServiceClassIDList":[uuid],
      "0004 - ProtocolDescriptorList":[
        [IOBluetoothSDPUUID(uuid16:0x0100)!] as [Any],
        // A plain NSNumber is published as uint32. RFCOMM requires uint8.
        [IOBluetoothSDPUUID(uuid16:0x0003)!,
         ["DataElementType":1,"DataElementSize":1,"DataElementValue":3]] as [Any]
      ],
      "0005 - BrowseGroupList":[IOBluetoothSDPUUID(uuid16:0x1002)!],
      "0100 - ServiceName":"ScreenWeave",
      "LocalAttributes":["Persistent":false]
    ]
    var id:BluetoothRFCOMMChannelID = 0
    guard let record = IOBluetoothSDPServiceRecord.publishedServiceRecord(with:attributes),
      record.getRFCOMMChannelID(&id) == kIOReturnSuccess, id > 0 else {
      close("无法发布蓝牙服务，请检查蓝牙开关和屏间的蓝牙权限。");return
    }
    service = record
    notification = IOBluetoothRFCOMMChannel.register(forChannelOpenNotifications:self,
      selector:#selector(incoming(_:channel:)),withChannelID:id,
      direction:kIOBluetoothUserNotificationChannelDirectionIncoming)
    if notification == nil {close("系统未允许等待蓝牙连接。")}
  }
  @objc private func incoming(_ sender:IOBluetoothUserNotification,channel incoming:IOBluetoothRFCOMMChannel) {
    guard sender === notification, channel == nil, incoming.getDevice()?.isPaired() == true else {
      _ = incoming.close();return
    }
    unpublish()
    channel = incoming
    guard incoming.setDelegate(self) == kIOReturnSuccess else {close("蓝牙接收失败");return}
    attach(false)
  }
  func connect(_ device:IOBluetoothDevice,_ h:UInt64) {
    begin(h,"正在连接…",22)
    pending = device
    guard device.isPaired(), device.performSDPQuery(self,uuids:[uuid]) == kIOReturnSuccess else {
      close("请先在系统蓝牙中配对，并在对方选择等待连接。");return
    }
  }
  @objc func sdpQueryComplete(_ device:IOBluetoothDevice,status result:IOReturn) {
    guard pending === device else { return }
    var id:BluetoothRFCOMMChannelID = 0
    guard result == kIOReturnSuccess, let record = device.getServiceRecord(for:uuid),
      record.getRFCOMMChannelID(&id) == kIOReturnSuccess, id > 0 else {
      close("未找到屏间服务，请检查对方是否正在等待连接。");return
    }
    pending = nil
    var remote:IOBluetoothRFCOMMChannel?
    let error = device.openRFCOMMChannelAsync(&remote,withChannelID:id,delegate:self)
    guard error == kIOReturnSuccess, let remote else {close("连接蓝牙失败，请重试。");return}
    channel = remote
  }
  func rfcommChannelOpenComplete(_ rfcommChannel:IOBluetoothRFCOMMChannel!,status error:IOReturn) {
    guard rfcommChannel === channel else {return}
    if error == kIOReturnSuccess {attach(true)} else {close("蓝牙连接已取消")}
  }
  func rfcommChannelClosed(_ rfcommChannel:IOBluetoothRFCOMMChannel!) {
    if rfcommChannel === channel {close("蓝牙已断开")}
  }
  private func attach(_ dial:Bool) {
    guard pipe == nil else {return}
    let info = Native.send(handle,["op":"bt_open","dial":dial])
    guard info.b("ok"),let port=NWEndpoint.Port(rawValue:UInt16(info.i("port"))) else {
      close(info.s("error","本机通道不可用"));return
    }
    instance = info.s("instance")
    let tcp = NWProtocolTCP.Options()
    tcp.noDelay = true
    let socket = NWConnection(host:"127.0.0.1",port:port,using:NWParameters(tls:nil,tcp:tcp))
    pipe = socket
    socket.stateUpdateHandler = { [weak self,weak socket] state in
      guard let self,let socket,self.pipe === socket else {return}
      switch state {
      case .ready:
        self.send(Data(info.s("ticket").utf8))
        self.connected = true
        self.status = "蓝牙通道已连接"
        if !self.received.isEmpty {self.send(self.received);self.received.removeAll()}
        self.read()
      case .failed, .cancelled:self.close("本机通道已关闭")
      default:break
      }
    }
    socket.start(queue:.main)
  }
  func rfcommChannelData(_ rfcommChannel:IOBluetoothRFCOMMChannel!,data pointer:UnsafeMutableRawPointer!,length n:Int) {
    guard channel === rfcommChannel, n > 0, let pointer else {return}
    guard n + queued + received.count <= 256*1024 else {close("蓝牙响应过慢，已断开");return}
    let data = Data(bytes:pointer,count:n)
    if connected {send(data)} else {received.append(data)}
  }
  private func send(_ data:Data) {
    guard let pipe else {return}
    queued += data.count
    let n = generation
    pipe.send(content:data,completion:.contentProcessed{[weak self] error in
      guard let self, n == self.generation else {return}
      self.queued -= data.count
      if error != nil {self.close("蓝牙连接中断")}
    })
  }
  private func read() {
    guard let pipe,let channel,writing == nil else {return}
    let size = max(1,min(Int(channel.getMTU()),2048))
    pipe.receive(minimumIncompleteLength:1,maximumLength:size){ [weak self,weak pipe] data,_,_,error in
      guard let self,let pipe,self.pipe === pipe else {return}
      guard error == nil,let data,!data.isEmpty else {self.close("蓝牙连接已结束");return}
      let bytes = data as NSData
      self.writing = bytes
      if channel.writeAsync(UnsafeMutableRawPointer(mutating:bytes.bytes),length:UInt16(bytes.length),refcon:nil) != kIOReturnSuccess {self.close("蓝牙发送中断")}
    }
  }
  func rfcommChannelWriteComplete(_ rfcommChannel:IOBluetoothRFCOMMChannel!,refcon:UnsafeMutableRawPointer!,status error:IOReturn) {
    guard channel === rfcommChannel else {return}
    writing = nil
    if error == kIOReturnSuccess {read()} else {close("蓝牙发送失败")}
  }
}
