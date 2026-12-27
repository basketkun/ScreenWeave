import CoreGraphics

// Quartz may queue a move across a warp or include the warp itself in a
// later movement. The timestamp and displacement are independent signals.
struct PointerWarp {
  private let stamp: UInt64
  private let offset: CGVector?
  private let queuedOffset: CGVector?
  private let landing: CGPoint
  private var moved = false
  private var consumed = false
  private var pinnedPoint: CGPoint?
  var pinned: Bool { pinnedPoint != nil }

  init(from old: CGPoint?, queued: CGPoint? = nil, to point: CGPoint, stamp: UInt64) {
    self.stamp = stamp
    landing = point
    func distance(_ p: CGPoint) -> CGVector { CGVector(dx:point.x - p.x, dy:point.y - p.y) }
    offset = old.map(distance)
    queuedOffset = queued == old ? nil : queued.map(distance)
  }

  func expired(_ now: UInt64) -> Bool { now &- stamp > 120_000_000 }
  func predates(_ time: UInt64, now: UInt64) -> Bool {
    // Processing time can be much later than sampling time. Keep this
    // stronger signal independent of the short coordinate sanity check.
    time != 0 && time < stamp && stamp - time < 500_000_000 && now &- stamp < 500_000_000
  }

  // A warp can pin the absolute samples at the landing beyond the
  // lifetime of its relative echo. Keep the accelerated deltas while the
  // location stays pinned or advances from the stale origin. Stop as
  // soon as the native position catches up or takes an unrelated path.
  mutating func trackLanding(_ point: CGPoint, from last: CGPoint,
                             reported delta: CGVector, hardware: CGVector) {
    guard offset != nil || queuedOffset != nil else { return }
    func follows(_ origin: CGPoint) -> Bool {
      abs(point.x - origin.x - delta.dx) <= 1 && abs(point.y - origin.y - delta.dy) <= 1
    }
    if abs(point.x - landing.x) < 1 && abs(point.y - landing.y) < 1 && (pinned || hardware != .zero) {
      pinnedPoint = point
    } else if let old = pinnedPoint, follows(old) && !follows(last) {
      pinnedPoint = point
    } else {
      pinnedPoint = nil
    }
  }

  // Subtract a warp only if the remainder matches the coordinate movement.
  // A normal first flick, including one clipped to an edge, passes through.
  mutating func compensate(_ delta: CGVector, at p: CGPoint, from last: CGPoint) -> CGVector {
    guard delta != .zero, offset != nil || queuedOffset != nil else { return delta }
    // A coalesced event and a later event can report the same warp.
    // Match the complete known vector at a stationary or stale landing.
    // A real reverse carries a changed location or a different displacement.
    if (p == last || p == landing), (delta == offset || delta == queuedOffset),
       max(abs(delta.dx),abs(delta.dy)) >= 4 {
      consumed = true
      return .zero
    }
    guard !consumed else { return delta }
    let ax = p.x - last.x, ay = p.y - last.y
    // The terminating event may still be in the session tap when the
    // WindowServer reports a different position. Compare both real origins
    // with the same observed move, never subtract two offsets.
    var best = delta
    func distance(_ v: CGVector) -> CGFloat { abs(v.dx - ax) + abs(v.dy - ay) }
    if let offset { best = adjusted(delta, offset, ax, ay) }
    if let queuedOffset {
      let other = adjusted(delta, queuedOffset, ax, ay)
      if distance(other) < distance(best) { best = other }
    }
    // A real inward movement can precede the warp report. Keep the two
    // original distances until one is consumed or this warp expires. After
    // real movement, trust a matching outward sweep even when macOS clips it
    // to the edge. Only remove an echo contradicted by the actual movement.
    if moved {
      if ax * delta.dx > 0 { best.dx = delta.dx }
      if ay * delta.dy > 0 { best.dy = delta.dy }
    }
    if best != delta { consumed = true }
    else if abs(ax) > 1 || abs(ay) > 1 { moved = true }
    return best
  }

  private func adjusted(_ delta: CGVector, _ jump: CGVector, _ ax: CGFloat, _ ay: CGFloat) -> CGVector {
    guard max(abs(jump.dx),abs(jump.dy)) >= 4 else { return delta }
    let x = delta.dx - jump.dx, y = delta.dy - jump.dy
    // A diagonal warp can cancel a physical move on one axis. Prefer a
    // coherent *pair* when the event includes both components of the warp.
    func agrees(_ d: CGFloat, _ change: CGFloat) -> Bool {
      abs(d - change) <= 1 || (d * change > 0 && abs(d) <= 3 + 4 * abs(change))
    }
    let size = abs(delta.dx) + abs(delta.dy)
    if abs(x) + abs(y) < size && agrees(x,ax) && agrees(y,ay)
         && (!agrees(delta.dx,ax) || !agrees(delta.dy,ay)) {
      return CGVector(dx:x,dy:y)
    }
    // Some reports carry only one component. An old absolute position can
    // mimic the inverse warp, so never enlarge the reported movement.
    func component(_ d: CGFloat, _ corrected: CGFloat, _ change: CGFloat) -> CGFloat {
      guard abs(corrected) < abs(d), agrees(corrected,change),
            abs(corrected - change) < abs(d - change) else { return d }
      return corrected
    }
    return CGVector(dx:component(delta.dx,x,ax), dy:component(delta.dy,y,ay))
  }
}

// Local motion only. Keep the system location and recover outward pressure
// when Quartz clips the last pixel. Stale positions after a return cannot
// become the origin of another crossing.
struct PointerStep {
  let dx, dy: CGFloat
  let position: CGPoint

  init(from last: CGPoint, to p: CGPoint, reported d: CGVector, afterWarp: Bool,
       displays: [CGRect], hardware: CGVector = .zero, original: CGVector? = nil,
       pinned: Bool = false) {
    let ax = p.x - last.x, ay = p.y - last.y
    func needsBounds(_ a: CGFloat, _ r: CGFloat) -> Bool {
      abs(r) > abs(a) || (afterWarp && abs(a) > 3 + 4 * abs(r))
    }
    let bounds = (needsBounds(ax,d.dx) || needsBounds(ay,d.dy))
      ? displays.first { $0.contains(last) && $0.contains(p) } : nil
    func axis(_ a: CGFloat, _ r: CGFloat, _ raw: CGFloat, _ original: CGFloat, _ at: CGFloat,
              _ low: CGFloat?, _ high: CGFloat?) -> (CGFloat, Bool) {
      if pinned {
        // p is still the landing, not the user's position. In particular,
        // p-last is NOT a reversal when the hand changes direction.
        if raw.isFinite && raw != 0 && (r * raw <= 0 || abs(r) > 3 + 8 * abs(raw)) {
          return (raw, true)
        }
        if raw == 0 && hardware != .zero && abs(r) > 3 { return (0, true) }
        return (r, true)
      }
      // Quartz can bundle a cursor warp with physical input sampled after
      // either known origin. Trust hardware direction only for a conflict.
      // Keep accelerated travel if the coordinate corroborates the device.
      if raw.isFinite && raw != 0 && (r * raw < 0 || original * raw < 0) {
        if a * raw > 0 && abs(a) <= 3 + 8 * abs(raw) { return (a, false) }
        return (raw, true)
      }
      if a == 0 { return (r, false) }
      // Acceleration has no fixed gain. A longer, same-direction move
      // within the display is meaningful. Reject implausible jumps to the
      // screen edge or across a large part of it after a return.
      if abs(a) >= 5000 { return (r, true) }
      if afterWarp && (abs(a) > 1 || a * r < 0) {
        if a * r <= 0 { return (r, true) }
        if abs(a) > 3 + 4 * abs(r) {
          guard let low, let high, at > low, at < high - 1,
                abs(a) < (high - low) / 2 - 10 else { return (r, true) }
        }
      }
      if let low, at <= low && r < a && a < 0 { return (r, false) }
      if let high, at >= high - 1 && r > a && a > 0 { return (r, false) }
      return (a, false)
    }
    let x = axis(ax, d.dx, hardware.dx, original?.dx ?? d.dx, p.x, bounds?.minX, bounds?.maxX)
    let y = axis(ay, d.dy, hardware.dy, original?.dy ?? d.dy, p.y, bounds?.minY, bounds?.maxY)
    dx = x.0
    dy = y.0
    let adjusted = CGPoint(x:x.1 ? last.x + dx : p.x, y:y.1 ? last.y + dy : p.y)
    if (x.1 || y.1), let screen = displays.first(where: { $0.contains(last) }),
       !displays.contains(where: { $0.contains(adjusted) }) {
      position = CGPoint(x:min(max(adjusted.x,screen.minX),screen.maxX - 1),
                         y:min(max(adjusted.y,screen.minY),screen.maxY - 1))
    } else { position = adjusted }
  }
}
