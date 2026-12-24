// Run only on manually reviewed PNGs from ScreenWeave's synthetic --preview mode.
// Keep the encoded pixel stream intact. Discard ancillary text, profiles and EXIF.
import Foundation
enum ReviewError: Error { case invalidPNG, invalidArguments }
func publicPNG(_ input: Data) throws -> Data {
  let header=Data([137,80,78,71,13,10,26,10])
  guard input.starts(with:header) else {throw ReviewError.invalidPNG}
  var out=header, i=8, pixels=false
  while i+12<=input.count {
    let size=input[i..<i+4].reduce(0){($0<<8)+Int($1)}
    let end=i+size+12
    guard end<=input.count,let kind=String(data:input[i+4..<i+8],encoding:.ascii) else {throw ReviewError.invalidPNG}
    if ["IHDR","PLTE","tRNS","sRGB","gAMA","IDAT","IEND"].contains(kind){out.append(input[i..<end])}
    if kind=="IDAT" {pixels=true}
    if kind=="IEND" && pixels && end==input.count {return out}
    i=end
  }
  throw ReviewError.invalidPNG
}
guard CommandLine.arguments.count==2 else {throw ReviewError.invalidArguments}
let source=URL(fileURLWithPath:CommandLine.arguments[1],isDirectory:true)
for name in ["desktop.png","agent.png","windows-0.png","windows-6.png"] {
  let data=try Data(contentsOf:source.appendingPathComponent(name))
  try publicPNG(data).write(to:URL(fileURLWithPath:"docs/previews/"+name),options:.atomic)
}
