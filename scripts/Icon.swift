import AppKit
import Foundation

let folder = URL(fileURLWithPath: CommandLine.arguments[1])
try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
let rep = NSBitmapImageRep(
  bitmapDataPlanes: nil, pixelsWide: 1024, pixelsHigh: 1024, bitsPerSample: 8, samplesPerPixel: 4,
  hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
let c = NSGraphicsContext(bitmapImageRep: rep)!
NSGraphicsContext.current = c
let g = c.cgContext
g.setShouldAntialias(true)
func color(_ r: Int, _ g: Int, _ b: Int, _ a: Double = 1) -> NSColor {
  NSColor(srgbRed: CGFloat(r) / 255, green: CGFloat(g) / 255, blue: CGFloat(b) / 255, alpha: a)
}
func rect(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ radius: CGFloat) -> NSBezierPath
{
  NSBezierPath(
    roundedRect: NSRect(x: x, y: y, width: w, height: h), xRadius: radius, yRadius: radius)
}
let base = rect(92, 92, 840, 840, 195)
g.saveGState()
g.setShadow(offset: CGSize(width: 0, height: -13), blur: 33, color: color(2, 29, 80, 0.31).cgColor)
color(20, 85, 209).setFill()
base.fill()
g.restoreGState()
NSGradient(colors: [color(19, 45, 170), color(12, 101, 232), color(60, 177, 251)])!.draw(
  in: base, angle: 65)
g.saveGState()
base.addClip()
let glow = NSBezierPath(ovalIn: NSRect(x: -390, y: 471, width: 1380, height: 800))
NSGradient(colors: [color(205, 244, 255, 0.03), color(196, 236, 255, 0.28)])!.draw(
  in: glow, angle: 130)
g.restoreGState()
base.lineWidth = 5
color(255, 255, 255, 0.29).setStroke()
base.stroke()
let back = rect(204, 395, 466, 326, 55)
color(9, 48, 139, 0.39).setFill()
back.fill()
color(185, 227, 255, 0.97).setStroke()
back.lineWidth = 32
back.stroke()
let front = rect(350, 291, 469, 328, 55)
g.saveGState()
g.setShadow(offset: CGSize(width: 0, height: -9), blur: 22, color: color(5, 29, 109, 0.28).cgColor)
color(26, 94, 209).setFill()
front.fill()
g.restoreGState()
NSGradient(colors: [color(35, 100, 232), color(84, 180, 250)])!.draw(in: front, angle: 75)
color(255, 255, 255, 0.98).setStroke()
front.lineWidth = 34
front.stroke()
let cursor = NSBezierPath()
cursor.move(to: NSPoint(x: 481, y: 531))
for (x, y) in [(687, 450), (598, 423), (560, 342)] { cursor.line(to: NSPoint(x: x, y: y)) }
cursor.close()
cursor.lineJoinStyle = .round
cursor.lineWidth = 18
g.saveGState()
g.setShadow(offset: CGSize(width: 1, height: -5), blur: 11, color: color(0, 37, 113, 0.28).cgColor)
NSColor.white.setFill()
NSColor.white.setStroke()
cursor.fill()
cursor.stroke()
g.restoreGState()
NSGraphicsContext.current = nil
let png = rep.representation(using: .png, properties: [:])!
try png.write(to: folder.appendingPathComponent("icon_512x512@2x.png"))
