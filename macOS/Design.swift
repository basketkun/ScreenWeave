import AppKit
import SwiftUI
import UniformTypeIdentifiers

enum Ink {
  static let accent = Color(red: 0.075, green: 0.40, blue: 0.91)
  static let secondary = Color(nsColor: .secondaryLabelColor)
  static let line = Color(nsColor: .separatorColor).opacity(0.62)
  static func adaptive(_ light: NSColor, _ dark: NSColor) -> Color {
    Color(
      nsColor: NSColor(name: nil) { a in
        a.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light
      })
  }
  static let content = adaptive(NSColor(white: 0.974, alpha: 1), NSColor(white: 0.113, alpha: 1))
  static let surface = adaptive(.white, NSColor(white: 0.155, alpha: 1))
  static let dim = adaptive(NSColor(white: 0.939, alpha: 1), NSColor(white: 0.14, alpha: 1))
  static let sidebar = adaptive(
    NSColor(srgbRed: 0.927, green: 0.94, blue: 0.959, alpha: 1),
    NSColor(srgbRed: 0.13, green: 0.139, blue: 0.164, alpha: 1))
  static let blue = adaptive(
    NSColor(srgbRed: 0.02, green: 0.34, blue: 0.78, alpha: 1),
    NSColor(srgbRed: 0.33, green: 0.68, blue: 1, alpha: 1))
  static let chip = adaptive(
    NSColor(srgbRed: 0.88, green: 0.916, blue: 0.98, alpha: 1),
    NSColor(srgbRed: 0.14, green: 0.229, blue: 0.365, alpha: 1))
}
struct Surface<Content: View>: View {
  let content: Content
  init(@ViewBuilder _ content: () -> Content) { self.content = content() }
  var body: some View {
    VStack(spacing: 0) { content }
      .background(Ink.surface, in: RoundedRectangle(cornerRadius: 15, style: .continuous))
      .overlay(
        RoundedRectangle(cornerRadius: 15, style: .continuous).strokeBorder(
          Ink.line, lineWidth: 0.65))
  }
}
struct MiniIcon: View {
  var symbol: String
  var color: Color
  var body: some View {
    Image(systemName: symbol).font(.system(size: 14, weight: .medium)).foregroundStyle(.white)
      .frame(width: 27, height: 27).background(
        LinearGradient(colors: [color.opacity(0.78), color], startPoint: .top, endPoint: .bottom),
        in: RoundedRectangle(cornerRadius: 7, style: .continuous))
  }
}
struct Setting<Accessory: View>: View {
  var title: String, symbol: String, color: Color, detail: String
  let accessory: Accessory
  init(
    _ title: String, _ symbol: String, _ color: Color = .blue, _ detail: String = "",
    @ViewBuilder accessory: () -> Accessory
  ) {
    self.title = title
    self.symbol = symbol
    self.color = color
    self.detail = detail
    self.accessory = accessory()
  }
  var body: some View {
    HStack(spacing: 12) {
      MiniIcon(symbol: symbol, color: color)
      VStack(alignment: .leading, spacing: 3) {
        Text(title).font(.system(size: 13.5, weight: .medium))
        if !detail.isEmpty {
          Text(detail).font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(
            horizontal: false, vertical: true
          ).lineLimit(3)
        }
      }
      Spacer(minLength: 7)
      accessory
    }.padding(.horizontal, 17).padding(.vertical, 11).frame(minHeight: 54)
  }
}
struct Separator: View {
  var body: some View {
    Rectangle().fill(Ink.line).frame(height: 0.6).padding(.leading, 55).padding(.trailing, 16)
  }
}
struct MiniLabel: View {
  let text: String
  init(_ text: String) { self.text = text }
  var body: some View {
    Text(text).font(.system(size: 12.5, weight: .semibold)).foregroundStyle(.secondary).padding(
      .leading, 3)
  }
}
struct SoftButton: ButtonStyle {
  var strong = false
  func makeBody(configuration: Configuration) -> some View {
    configuration.label.font(.system(size: 12.5, weight: .medium)).lineLimit(1).padding(
      .horizontal, 13
    ).frame(height: 31)
      .foregroundStyle(strong ? .white : Ink.blue)
      .background(
        strong ? Ink.accent : Ink.chip, in: RoundedRectangle(cornerRadius: 9, style: .continuous)
      )
      .opacity(configuration.isPressed ? 0.66 : 1)
  }
}
struct Artwork: View {
  let os: String
  var colors: [Color] {
    switch os {
    case "Android":
      return [
        Color(red: 0.25, green: 0.63, blue: 0.64), Color(red: 0.08, green: 0.44, blue: 0.50),
        Color(red: 0.02, green: 0.22, blue: 0.32),
      ]
    case "Windows":
      return [
        Color(red: 0.45, green: 0.59, blue: 0.91), Color(red: 0.19, green: 0.31, blue: 0.69),
        Color(red: 0.12, green: 0.16, blue: 0.43),
      ]
    default:
      return [
        Color(red: 0.36, green: 0.74, blue: 0.97), Color(red: 0.09, green: 0.42, blue: 0.82),
        Color(red: 0.04, green: 0.19, blue: 0.48),
      ]
    }
  }
  var body: some View {
    GeometryReader { g in
      let w = g.size.width
      let h = g.size.height
      ZStack {
        LinearGradient(colors: colors, startPoint: .topLeading, endPoint: .bottomTrailing)
        Path { p in
          p.move(to: CGPoint(x: 0, y: h * 0.53))
          p.addCurve(
            to: CGPoint(x: w, y: h * 0.15), control1: CGPoint(x: w * 0.4, y: h * 0.88),
            control2: CGPoint(x: w * 0.74, y: h * 0.04))
          p.addLine(to: CGPoint(x: w, y: h))
          p.addLine(to: CGPoint(x: 0, y: h))
          p.closeSubpath()
        }.fill(
          LinearGradient(
            colors: [.white.opacity(0.37), .white.opacity(0.01)], startPoint: .topLeading,
            endPoint: .bottom))
        Path { p in
          p.move(to: CGPoint(x: 0, y: h * 0.82))
          p.addCurve(
            to: CGPoint(x: w, y: h * 0.4), control1: CGPoint(x: w * 0.45, y: h * 0.9),
            control2: CGPoint(x: w * 0.74, y: h * 0.32))
          p.addLine(to: CGPoint(x: w, y: h))
          p.addLine(to: CGPoint(x: 0, y: h))
          p.closeSubpath()
        }.fill(
          LinearGradient(
            colors: [colors[1].opacity(0.2), colors[2].opacity(0.8)], startPoint: .leading,
            endPoint: .trailing))
      }
    }
  }
}
struct Tile: View {
  let name: String, os: String, n: Int, selected: Bool, detail: String, primary: Bool
  var body: some View {
    GeometryReader { g in
      let w = g.size.width
      let h = g.size.height
      let small = w < 84 || h < 58
      let r = min(13, min(w, h) * 0.12)
      ZStack {
        Artwork(os: os)
        if w > 23 && h > 22 {
          VStack(spacing: 5) {
            if !small && h > 98 {
              Image(systemName: osSymbol(os)).font(.system(size: min(26, w / 7), weight: .regular))
            }
            if !small {
              Text(name).font(.system(size: w < 145 ? 12 : 14.5, weight: .semibold)).lineLimit(1)
                .minimumScaleFactor(0.75).padding(.horizontal, 6)
            }
            if w > 140 && h > 106 {
              Text(detail).font(.system(size: 11.5)).foregroundStyle(.white.opacity(0.84))
            }
            if small { Text("\(n)").font(.system(size: 13, weight: .semibold, design: .rounded)) }
          }.foregroundStyle(.white).shadow(color: .black.opacity(0.1), radius: 3, y: 1)
        }
        if !small {
          VStack {
            HStack {
              Text("\(n)").font(.system(size: 11, weight: .semibold, design: .rounded))
                .foregroundStyle(.white).frame(width: 20, height: 20).background(
                  .black.opacity(0.19), in: Circle())
              Spacer()
              if primary && h > 80 {
                Image(systemName: "star.fill").font(.system(size: 10)).foregroundColor(
                  .white.opacity(0.91))
              }
            }
            Spacer()
          }.padding(8)
        }
      }.frame(width: w, height: h).clipShape(RoundedRectangle(cornerRadius: r, style: .continuous))
        .overlay(
          RoundedRectangle(cornerRadius: r, style: .continuous).strokeBorder(
            .white.opacity(0.66), lineWidth: 1.3)
        )
        .overlay(
          RoundedRectangle(cornerRadius: r + 1, style: .continuous).strokeBorder(
            selected ? Ink.accent : .clear, lineWidth: 2.5
          ).padding(-2)
        )
        .shadow(color: .black.opacity(0.14), radius: selected ? 9 : 4, y: selected ? 5 : 2)
    }
  }
}
struct DeskMap: View {
  @ObservedObject var store: Store
  var body: some View {
    GeometryReader { g in
      let rows = store.screens
      let loX = rows.map { $0.n("x") }.min() ?? 0
      let loY = rows.map { $0.n("y") }.min() ?? 0
      let hiX = rows.map { $0.n("x") + $0.n("w") }.max() ?? 1
      let hiY = rows.map { $0.n("y") + $0.n("h") }.max() ?? 1
      let scale = max(
        0.00001,
        min((g.size.width - 74) / max(1, hiX - loX), (g.size.height - 68) / max(1, hiY - loY)))
      let ox = (g.size.width - (hiX - loX) * scale) * 0.5
      let oy = (g.size.height - (hiY - loY) * scale) * 0.5
      ZStack(alignment: .topLeading) {
        Canvas { ctx, size in
          var path = Path()
          for x in stride(from: 9.0, to: size.width, by: 19) {
            for y in stride(from: 9.0, to: size.height, by: 19) {
              path.addEllipse(in: CGRect(x: x, y: y, width: 1.7, height: 1.7))
            }
          }
          ctx.fill(path, with: .color(.secondary.opacity(0.21)))
        }.allowsHitTesting(false)
        ForEach(Array(rows.enumerated()), id: \.offset) { i, s in
          let key = store.renameDisplayKey(s)
          let d = store.display(s)
          let node = s.s("node")
          let dx = s.n("w") * scale
          let dy = s.n("h") * scale
          let selected = store.selected == key || store.hovered == key
          let size =
            "\(d.i("pixels_w")>0 ? d.i("pixels_w"):s.i("w")) × \(d.i("pixels_h")>0 ? d.i("pixels_h"):s.i("h"))"
          Tile(
            name: store.name(node), os: store.device(node).s("os"), n: i + 1, selected: selected,
            detail: size, primary: node == store.map.s("lead") && d.b("primary")
          )
          .frame(width: max(3, dx - 4), height: max(3, dy - 4))
          .contentShape(Rectangle())
          .position(
            x: ox + (s.n("x") - loX) * scale + dx / 2, y: oy + (s.n("y") - loY) * scale + dy / 2
          )
          .offset(store.dragging == key ? store.offset : .zero).zIndex(
            store.dragging == key ? 5 : 0
          )
          .onTapGesture { store.selected = key }
          .gesture(
            DragGesture(minimumDistance: 3, coordinateSpace: .named("desk")).onChanged { gesture in
              guard store.lead else { return }
              store.dragging = key
              store.selected = key
              store.offset = gesture.translation
            }.onEnded { gesture in
              defer {
                store.dragging = ""
                store.offset = .zero
              }
              guard store.lead else { return }
              store.act([
                "op": "place", "id": s.s("id"), "node": node,
                "x": s.i("x") + Int((gesture.translation.width / scale).rounded()),
                "y": s.i("y") + Int((gesture.translation.height / scale).rounded()),
                "snap": Int((15 / scale).rounded()),
              ])
            }
          )
          .accessibilityLabel("屏幕 \(i+1)，\(store.name(node))，\(size)")
        }
      }.coordinateSpace(name: "desk").frame(width: g.size.width, height: g.size.height)
        .background(Ink.surface).clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(
          RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(
            Ink.line, lineWidth: 0.65))
    }
  }
}
