import AppKit
import Darwin
import Foundation
import SwiftUI

/// The QA-only target omits the production application delegate and input hook.
/// Test windows are laid out offscreen. Global desktop focus is never requested.
func usage() -> (Double, Double) {
  var ru = rusage()
  getrusage(RUSAGE_SELF, &ru)
  func secs(_ t: timeval) -> Double { Double(t.tv_sec) + Double(t.tv_usec) / 1_000_000 }
  var data = task_vm_info_data_t()
  var count = mach_msg_type_number_t(
    MemoryLayout<task_vm_info_data_t>.size / MemoryLayout<integer_t>.size)
  let result = withUnsafeMutablePointer(to: &data) { p in
    p.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
      task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &count)
    }
  }
  precondition(result == KERN_SUCCESS)
  return (secs(ru.ru_utime) + secs(ru.ru_stime), Double(data.phys_footprint) / 1048576.0)
}
func say(_ s: String) {
  print(s)
  fflush(stdout)
}
let app = NSApplication.shared
app.setActivationPolicy(.accessory)
let base = FileManager.default.temporaryDirectory.appendingPathComponent(
  "SW-idle-" + UUID().uuidString)
let result = Native.send(0, ["op": "idle_fixture", "dir": base.path])
guard let handles = result["handles"] as? [NSNumber], handles.count == 3 else {
  fatalError(result.s("error"))
}
let h = handles[0].uint64Value
let store = Store()
store.v = Native.send(h, ["op": "state"])
store.permissions = true
precondition(store.active && store.screens.count == 4)
let quick = CommandLine.arguments.contains("--quick")
let warm = quick ? 3.0 : 120.0
let interval = quick ? 1.0 : 10.0
let samples = quick ? 4 : 60
let trials = quick ? 1 : 3
let mark = ProcessInfo.processInfo.systemUptime
var started = 0.0
var beginCPU = 0.0
var beginBytes = 0.0
var peak = 0.0
var total = 0.0
var sample = 0
var trial = 1
func network() -> Double { Native.send(h, ["op": "metrics"]).n("quic_bytes") }
func finish() {
  for n in handles { _ = Native.send(n.uint64Value, ["op": "close"]) }
  try? FileManager.default.removeItem(at: base)
  say("PASS 3 isolated nodes, 4 screens, 20 settings window cycles")
  app.terminate(nil)
}
func measure() {
  let load = usage()
  let now = ProcessInfo.processInfo.systemUptime
  let bytes = network()
  if sample == 0 {
    started = now
    beginCPU = load.0
    beginBytes = bytes
    peak = load.1
    total = 0
  } else {
    peak = max(peak, load.1)
    total += load.1
    if sample == samples {
      let elapsed = now - started
      let v = Native.send(h, ["op": "state"])
      precondition(
        v.b("active") && v.a("devices").count == 2 && v.a("devices").allSatisfy { $0.b("ready") })
      say(
        String(
          format:
            "trial=%d seconds=%.2f core_pct=%.4f footprint_mean_mib=%.3f peak_mib=%.3f quic_bytes_s=%.1f",
          trial, elapsed, 100 * (load.0 - beginCPU) / elapsed, total / Double(sample), peak,
          (bytes - beginBytes) / elapsed))
      if trial == trials {
        finish()
        return
      }
      sample = 0
      trial += 1
      DispatchQueue.main.asyncAfter(deadline: .now() + warm) { measure() }
      return
    }
  }
  sample += 1
  DispatchQueue.main.asyncAfter(deadline: .now() + interval) { measure() }
}
func cycle(_ i: Int) {
  if i == 20 {
    say(String(format: "cycles=20 physical_mib_now=%.2f warmup_s=%.1f", usage().1, warm))
    DispatchQueue.main.asyncAfter(deadline: .now() + warm) { measure() }
    return
  }
  autoreleasepool {
    store.section = SectionID.allCases[i % 4]
    let box = NSRect(x: 0, y: 0, width: 946, height: 689)
    let w = NSWindow(contentRect: box, styleMask: [.borderless], backing: .buffered, defer: false)
    w.isReleasedWhenClosed = false
    let v = NSHostingView(rootView: WindowView(store: store))
    w.contentView = v
    v.frame = box
    v.layoutSubtreeIfNeeded()
    v.displayIfNeeded()
    w.contentView = nil
    w.close()
  }
  DispatchQueue.main.asyncAfter(deadline: .now() + 0.09) { cycle(i + 1) }
}
DispatchQueue.global(qos: .utility).async {
  while true {
    let event = Native.decode(sw_wait(h, 10000))
    if event.s("kind") == "changed" {
      let state = Native.send(h, ["op": "state"])
      DispatchQueue.main.async { store.v = state }
    }
  }
}
say("pid=\(getpid()) nodes=3 screens=4 hooks=false discovery=false network=loopback")
DispatchQueue.main.async { cycle(0) }
app.run()
